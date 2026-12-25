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

        [Fact]
        public void EnsureSeeded_IsIdempotentAcrossRepeatedRuns()
        {
            using var db = new TestSqliteDbHelper("fso_seeder_idemp_");
            var cfg = CreateSoloConfig(catalogSize: 6);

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
            Assert.Equal(6, avatars.Count);
            Assert.Equal(6, avatars.Select(a => a.name).Distinct(StringComparer.OrdinalIgnoreCase).Count());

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
        }

        [Fact]
        public void EnsureSeeded_ResolvesNameCollisionsCleanly()
        {
            using var db = new TestSqliteDbHelper("fso_seeder_collide_");
            // Pre-insert "Elena Vega" under user_id = 1 (shared Archive user).
            db.Execute(
                "INSERT INTO fso_avatars (shard_id, user_id, name, gender, budget) VALUES (1, 1, @name, 'female', 20000);",
                ("@name", "Elena Vega"));

            var cfg = CreateSoloConfig(catalogSize: 4);
            uint? sysUserId = SoloNpcSeeder.EnsureSeededWithOutfitPools(
                db.DaFactory, TestFemaleHeads, TestFemaleBodies, TestMaleHeads, TestMaleBodies, 1, cfg);

            Assert.NotNull(sysUserId);
            Assert.True(sysUserId.Value > 1);

            using var da = db.DaFactory.Get();
            var npcAvatars = da.Avatars.GetByUserId(sysUserId.Value);
            Assert.Equal(4, npcAvatars.Count);
            Assert.Contains(npcAvatars, a => a.name == "Elena Vega II");

            var allNames = da.Avatars.All(1).Select(a => a.name).ToList();
            Assert.Equal(5, allNames.Count);
            Assert.Equal(5, allNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
    }
}
