using FSO.Common;
using FSO.Server.Utils;
using System;
using System.Linq;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Trait("Level", "Unit")]
    public class SoloNpcSeederTests
    {
        private static readonly ulong[] TestFemaleHeads = [0x10100000001UL, 0x10200000001UL];
        private static readonly ulong[] TestFemaleBodies = [0x20100000001UL, 0x20200000001UL];
        private static readonly ulong[] TestMaleHeads = [0x30100000001UL, 0x30200000001UL];
        private static readonly ulong[] TestMaleBodies = [0x40100000001UL, 0x40200000001UL];

        private static ArchiveConfiguration CreateSoloConfig(int catalogSize)
        {
            return new ArchiveConfiguration
            {
                Flags = ArchiveConfigFlags.Offline | ArchiveConfigFlags.SoloOffline,
                SoloOffline = new SoloOfflineConfig
                {
                    Enabled = true,
                    EnableNpcNeighbors = true,
                    NpcCatalogSize = catalogSize
                }
            };
        }

        [Theory]
        [InlineData(-1, 0)]
        [InlineData(0, 0)]
        [InlineData(1, 28)]
        [InlineData(8, 28)]
        [InlineData(16, 28)]
        [InlineData(28, 28)]
        [InlineData(35, 35)]
        [InlineData(99, 40)]
        public void ResolveCatalogTarget_EnforcesFloor28AndCap40(int configured, int expected)
        {
            Assert.Equal(expected, SoloNpcSeeder.ResolveCatalogTarget(configured));
        }

        [Fact]
        public void EnsureSeeded_IsIdempotentAcrossRepeatedRuns()
        {
            using var db = new TestSqliteDbHelper("fso_seeder_idemp_");
            var cfg = CreateSoloConfig(catalogSize: 8);

            uint? userId1 = SoloNpcSeeder.EnsureSeededWithOutfitPools(
                db.DaFactory, TestFemaleHeads, TestFemaleBodies, TestMaleHeads, TestMaleBodies, 1, cfg);
            uint? userId2 = SoloNpcSeeder.EnsureSeededWithOutfitPools(
                db.DaFactory, TestFemaleHeads, TestFemaleBodies, TestMaleHeads, TestMaleBodies, 1, cfg);
            uint? userId3 = SoloNpcSeeder.EnsureSeededWithOutfitPools(
                db.DaFactory, TestFemaleHeads, TestFemaleBodies, TestMaleHeads, TestMaleBodies, 1, cfg);

            Assert.NotNull(userId1);
            Assert.True(userId1.Value > 1);
            Assert.Equal(userId1, userId2);
            Assert.Equal(userId1, userId3);

            using var da = db.DaFactory.Get();
            var avatars = da.Avatars.GetByUserId(userId1.Value);
            Assert.Equal(28, avatars.Count);
            Assert.Equal(28, avatars.Select(a => a.name).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            foreach (var ava in avatars)
            {
                Assert.True(ava.budget >= SoloNpcSeeder.MIN_NPC_BUDGET);
                Assert.NotNull(ava.motive_data);
                Assert.Equal(32, ava.motive_data.Length);
                Assert.True(ava.motive_data.Any(b => b != 0), $"NPC '{ava.name}' motive_data must not be all zeros.");
                int skillSum = ava.skill_cooking + ava.skill_charisma + ava.skill_creativity
                    + ava.skill_logic + ava.skill_mechanical + ava.skill_body;
                Assert.True(skillSum > 0, $"NPC '{ava.name}' skills must be populated.");

                var outfits = da.Outfits.GetByAvatarId(ava.avatar_id);
                Assert.Equal(3, outfits.Count);
            }

            // Exactly 4 musicians with Creativity >= 800 for Serenades.
            var musicians = avatars.Where(a => a.skill_creativity >= 800).Select(a => a.name).ToList();
            Assert.Equal(4, musicians.Count);
            Assert.Contains("Lucia Herrera", musicians);
            Assert.Contains("Renata Fuentes", musicians);
            Assert.Contains("Kofi Mensah", musicians);
            Assert.Contains("Leo Marquez", musicians);
        }

        [Fact]
        public void EnsureSeeded_Migrates8To28_PreservingOriginalsRelationshipsAndUniqueFixedOutfits()
        {
            using var db = new TestSqliteDbHelper("fso_seeder_migrate_");
            const uint sysUserId = 2;
            const uint humanId = 100;
            db.Execute(
                "INSERT INTO fso_users (user_id, username, display_name, email, user_state, register_date, is_admin, is_moderator, is_banned, is_verified, shared_user) " +
                "VALUES (2, @hash, 'Solo Offline Neighbors', 'npc@solo.local', 'valid', 1000, 0, 0, 0, 1, 0);",
                ("@hash", SoloNpcSeeder.SYSTEM_USER_CLIENT_HASH));

            db.Execute(
                "INSERT INTO fso_avatars (avatar_id, shard_id, user_id, name, gender, budget, head, body, motive_data, skill_cooking) " +
                "VALUES (@id, 1, 1, 'PlayerSim', 'male', 20000, 111, 222, @m, 100);",
                ("@id", humanId), ("@m", Enumerable.Repeat((byte)50, 32).ToArray()));

            var originalNames = SoloNpcSeeder.Presets.Take(8).Select(p => p.Name).ToList();
            byte[] customMotives = Enumerable.Repeat((byte)0x33, 32).ToArray();
            for (int i = 0; i < 8; i++)
            {
                var p = SoloNpcSeeder.Presets[i];
                uint avaId = (uint)(200 + i);
                db.Execute(
                    "INSERT INTO fso_avatars (avatar_id, shard_id, user_id, name, gender, skin_tone, head, body, body_current, budget, description, motive_data, skill_cooking, skill_charisma, skill_creativity, skill_logic, skill_mechanical, skill_body) " +
                    "VALUES (@id, 1, @uid, @name, @gender, @skin, @head, @body, @body, @budget, 'CUSTOM_DESC', @m, @ck, @ch, @cr, @lo, @me, @bd);",
                    ("@id", avaId), ("@uid", sysUserId), ("@name", p.Name),
                    ("@gender", p.Gender.ToString()), ("@skin", p.SkinTone),
                    ("@head", 9000UL + (ulong)i), ("@body", 8000UL + (ulong)i),
                    ("@budget", 12345 + i), ("@m", customMotives),
                    ("@ck", p.Cooking), ("@ch", p.Charisma), ("@cr", p.Creativity),
                    ("@lo", p.Logic), ("@me", p.Mechanical), ("@bd", p.Body));
            }

            // Existing relationship on original #1 (Elena Vega, id=200) must stay intact.
            db.Execute(
                "INSERT INTO fso_relationships (from_id, to_id, value, \"index\", date) VALUES (@h, 200, 77, 0, 1000);",
                ("@h", humanId));

            // Simulate archiveConfig.json still holding legacy npcCatalogSize: 8.
            var cfg = CreateSoloConfig(catalogSize: 8);
            uint? returnedUser = SoloNpcSeeder.EnsureSeededWithOutfitPools(
                db.DaFactory, TestFemaleHeads, TestFemaleBodies, TestMaleHeads, TestMaleBodies, 1, cfg);
            Assert.Equal(sysUserId, returnedUser);

            // Re-run migration to confirm idempotency.
            Assert.Equal(sysUserId, SoloNpcSeeder.EnsureSeededWithOutfitPools(
                db.DaFactory, TestFemaleHeads, TestFemaleBodies, TestMaleHeads, TestMaleBodies, 1, cfg));

            using var da = db.DaFactory.Get();
            var allNpcs = da.Avatars.GetByUserId(sysUserId);
            Assert.Equal(28, allNpcs.Count);

            for (int i = 0; i < 8; i++)
            {
                var orig = allNpcs.Single(a => a.name == originalNames[i]);
                Assert.Equal((uint)(200 + i), orig.avatar_id);
                Assert.Equal(9000UL + (ulong)i, orig.head);
                Assert.Equal(8000UL + (ulong)i, orig.body);
                Assert.Equal(12345 + i, orig.budget);
                Assert.Equal("CUSTOM_DESC", orig.description);
                Assert.Equal(customMotives, orig.motive_data);
            }

            int relVal = db.Scalar<int>("SELECT value FROM fso_relationships WHERE from_id = @h AND to_id = 200 AND \"index\" = 0;", ("@h", humanId));
            Assert.Equal(77, relVal);

            var newNpcs = allNpcs.Where(a => !originalNames.Contains(a.name)).ToList();
            Assert.Equal(20, newNpcs.Count);
            Assert.Equal(20, newNpcs.Select(a => a.head).Distinct().Count());
            Assert.Equal(20, newNpcs.Select(a => a.body).Distinct().Count());
            Assert.All(newNpcs, a =>
            {
                Assert.True(a.budget >= SoloNpcSeeder.MIN_NPC_BUDGET);
                Assert.DoesNotContain(a.head, TestFemaleHeads);
                Assert.DoesNotContain(a.head, TestMaleHeads);
                Assert.DoesNotContain(a.body, TestFemaleBodies);
                Assert.DoesNotContain(a.body, TestMaleBodies);
            });
        }

        [Fact]
        public void EnsureSeeded_RepairsHalfCreatedAvatarWithoutDuplicating()
        {
            using var db = new TestSqliteDbHelper("fso_seeder_repair_");
            db.Execute(
                "INSERT INTO fso_users (user_id, username, display_name, email, user_state, register_date, is_admin, is_moderator, is_banned, is_verified, shared_user) " +
                "VALUES (2, @hash, 'Solo Offline Neighbors', 'npc@solo.local', 'valid', 1000, 0, 0, 0, 1, 0);",
                ("@hash", SoloNpcSeeder.SYSTEM_USER_CLIENT_HASH));

            // Insert Lucia Herrera with zeroed motives and zero skills (simulating interrupted seed).
            db.Execute(
                "INSERT INTO fso_avatars (avatar_id, shard_id, user_id, name, gender, skin_tone, head, body, body_current, budget, motive_data) " +
                "VALUES (300, 1, 2, 'Lucia Herrera', 'female', 1, @h, @b, @b, 36000, @zeros);",
                ("@h", 0x18F0000000DUL), ("@b", 0x270000000DUL), ("@zeros", new byte[32]));

            var cfg = CreateSoloConfig(catalogSize: 28);
            uint? sysUserId = SoloNpcSeeder.EnsureSeededWithOutfitPools(
                db.DaFactory, TestFemaleHeads, TestFemaleBodies, TestMaleHeads, TestMaleBodies, 1, cfg);
            Assert.Equal(2u, sysUserId);

            using var da = db.DaFactory.Get();
            var allNpcs = da.Avatars.GetByUserId(2);
            Assert.Equal(28, allNpcs.Count);

            var lucia = allNpcs.Single(a => a.name == "Lucia Herrera");
            Assert.Equal(300u, lucia.avatar_id);
            Assert.True(lucia.motive_data.Any(b => b != 0));
            Assert.Equal(850, lucia.skill_creativity);
            Assert.Equal(3, da.Outfits.GetByAvatarId(300).Count);
        }

        [Fact]
        public void EnsureSeeded_ResolvesNameCollisionsCleanly()
        {
            using var db = new TestSqliteDbHelper("fso_seeder_collide_");
            // Pre-insert "Elena Vega" under user_id = 1 (shared Archive user).
            db.Execute(
                "INSERT INTO fso_avatars (shard_id, user_id, name, gender, budget) VALUES (1, 1, @name, 'female', 20000);",
                ("@name", "Elena Vega"));

            var cfg = CreateSoloConfig(catalogSize: 28);
            uint? sysUserId = SoloNpcSeeder.EnsureSeededWithOutfitPools(
                db.DaFactory, TestFemaleHeads, TestFemaleBodies, TestMaleHeads, TestMaleBodies, 1, cfg);

            Assert.NotNull(sysUserId);
            Assert.True(sysUserId.Value > 1);

            using var da = db.DaFactory.Get();
            var npcAvatars = da.Avatars.GetByUserId(sysUserId.Value);
            Assert.Equal(28, npcAvatars.Count);
            Assert.Contains(npcAvatars, a => a.name == "Elena Vega II");

            var allNames = da.Avatars.All(1).Select(a => a.name).ToList();
            Assert.Equal(29, allNames.Count);
            Assert.Equal(29, allNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
    }
}
