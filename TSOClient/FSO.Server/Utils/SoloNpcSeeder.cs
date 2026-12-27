using FSO.Common;
using FSO.Server.Common;
using FSO.Server.Database.DA;
using FSO.Server.Database.DA.ArchiveUsers;
using FSO.Server.Database.DA.Avatars;
using FSO.Server.Database.DA.Outfits;
using FSO.Server.Database.DA.Users;
using FSO.SimAntics.Engine.Scopes;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FSO.Server.Utils
{
    public static class SoloNpcSeeder
    {
        private static readonly Logger LOG = LogManager.GetCurrentClassLogger();
        private static readonly object SeedLock = new();

        public const string SYSTEM_USER_CLIENT_HASH = "__solo_npc_neighbors";
        public const string SYSTEM_USER_DISPLAY_NAME = "Solo Offline Neighbors";
        public const string SYSTEM_USER_EMAIL = "npc@solo.local";
        public const int MIN_NPC_BUDGET = 5000;
        public const int TOPUP_NPC_BUDGET = 35000;
        public const int MIN_CATALOG_SIZE = 28;
        public const int MAX_CATALOG_SIZE = 40;

        public static int ResolveCatalogTarget(int configuredSize)
        {
            if (configuredSize <= 0) return 0;
            return Math.Clamp(Math.Max(MIN_CATALOG_SIZE, configuredSize), MIN_CATALOG_SIZE, MAX_CATALOG_SIZE);
        }

        internal static readonly ulong[] FemaleSleepwearPool =
        [
            0x5150000000DUL, 0x2E0000000DUL, 0x5190000000DUL,
            0x51D0000000DUL, 0xB70000000DUL, 0x5260000000DUL,
        ];
        internal static readonly ulong[] MaleSleepwearPool =
        [
            0x5440000000DUL, 0x54D0000000DUL, 0x5510000000DUL,
            0x5560000000DUL, 0x5590000000DUL, 0x55E0000000DUL,
        ];
        internal static readonly ulong[] FemaleSwimwearPool =
        [
            0x620000000DUL, 0x1550000000DUL, 0x15A0000000DUL, 0x5350000000DUL,
        ];
        internal static readonly ulong[] MaleSwimwearPool =
        [
            0x5470000000DUL, 0x2FE0000000DUL, 0x3710000000DUL, 0x3760000000DUL,
        ];

        internal readonly struct NpcPreset
        {
            public readonly string Name;
            public readonly DbAvatarGender Gender;
            public readonly byte SkinTone;
            public readonly string Description;
            public readonly int Budget;
            public readonly ushort Cooking;
            public readonly ushort Charisma;
            public readonly ushort Creativity;
            public readonly ushort Logic;
            public readonly ushort Mechanical;
            public readonly ushort Body;
            public readonly ulong FixedHead;
            public readonly ulong FixedBody;

            public NpcPreset(
                string name,
                DbAvatarGender gender,
                byte skinTone,
                string description,
                int budget,
                ushort cooking,
                ushort charisma,
                ushort creativity,
                ushort logic,
                ushort mechanical,
                ushort body,
                ulong fixedHead = 0UL,
                ulong fixedBody = 0UL)
            {
                Name = name;
                Gender = gender;
                SkinTone = skinTone;
                Description = description;
                Budget = budget;
                Cooking = cooking;
                Charisma = charisma;
                Creativity = creativity;
                Logic = logic;
                Mechanical = mechanical;
                Body = body;
                FixedHead = fixedHead;
                FixedBody = fixedBody;
            }
        }

        private static readonly NpcPreset[] BasePresets =
        [
            // Original 8 neighbors (preserved untouched for existing archives).
            new("Elena Vega", DbAvatarGender.female, 1, "Friendly neighbor who loves cooking and lively chats.", 32000, 300, 250, 200, 100, 100, 150),
            new("Mateo Solis", DbAvatarGender.male, 1, "Easygoing tinkerer always ready to visit friends.", 28000, 150, 200, 150, 200, 350, 200),
            new("Clara Navarro", DbAvatarGender.female, 0, "Creative painter looking for cozy afternoons around town.", 40000, 100, 300, 400, 150, 100, 100),
            new("Lucas Romero", DbAvatarGender.male, 0, "Curious chess fan who enjoys quiet conversation.", 35000, 150, 200, 100, 380, 150, 180),
            new("Sofia Mendoza", DbAvatarGender.female, 2, "Warm host who appreciates good music and good company.", 45000, 250, 360, 240, 120, 100, 200),
            new("Diego Castro", DbAvatarGender.male, 2, "Energetic runner with a big smile and plenty of stories.", 26000, 120, 280, 120, 150, 180, 400),
            new("Valeria Ortiz", DbAvatarGender.female, 1, "Bookish neighbor interested in science and gardening.", 38000, 200, 180, 260, 340, 160, 120),
            new("Hugo Morales", DbAvatarGender.male, 0, "Cheerful musician who enjoys hanging out with locals.", 50000, 220, 320, 350, 100, 140, 150),

            // Phase 4A: 20 new neighbors with verified fixed appearances (including 4 musicians with Creativity >= 800).
            new("Carmen Ibarra", DbAvatarGender.female, 0, "Veteran cook who always brings a warm dish to share.", 34000, 700, 300, 200, 150, 100, 100, 0x1B20000000DUL, 0x340000000DUL),
            new("Lucia Herrera", DbAvatarGender.female, 1, "Passionate guitarist ready to serenade friendly neighbors.", 36000, 150, 350, 850, 150, 100, 150, 0x18F0000000DUL, 0x270000000DUL),
            new("Ines Duarte", DbAvatarGender.female, 0, "Reserved researcher who loves chess and quiet corners.", 42000, 150, 150, 250, 650, 250, 100, 0x1E80000000DUL, 0x300000000DUL),
            new("Amara Okoye", DbAvatarGender.female, 2, "Graceful dancer bringing energy to every neighborhood venue.", 31000, 150, 400, 300, 100, 100, 600, 0x2200000000DUL, 0x4AE0000000DUL),
            new("Nuria Campos", DbAvatarGender.female, 1, "Patient furniture restorer handy with every tool.", 29000, 100, 200, 150, 300, 550, 200, 0x4830000000DUL, 0xE0000000DUL),
            new("Renata Fuentes", DbAvatarGender.female, 1, "Expressive singer who lights up any gathering.", 44000, 100, 450, 820, 100, 100, 200, 0x2180000000DUL, 0x4B20000000DUL),
            new("Teresa Aguilar", DbAvatarGender.female, 0, "Kind neighborhood grandmother full of stories and advice.", 48000, 400, 600, 200, 250, 100, 100, 0x4C60000000DUL, 0x4A50000000DUL),
            new("Mei Tanaka", DbAvatarGender.female, 0, "Clever game designer curious about puzzles and art.", 39000, 200, 250, 350, 500, 200, 150, 0x4CE0000000DUL, 0xC20000000DUL),
            new("Olivia Prado", DbAvatarGender.female, 1, "Dedicated gardener who enjoys baking after tending plants.", 33000, 450, 200, 150, 150, 350, 300, 0x2350000000DUL, 0x70000000DUL),
            new("Paula Rios", DbAvatarGender.female, 2, "Upbeat fitness trainer always encouraging everyone nearby.", 27000, 200, 300, 100, 150, 150, 550, 0x2090000000DUL, 0x4BB0000000DUL),
            new("Tomas Herrero", DbAvatarGender.male, 0, "Retired professor fond of deep logic games and tea.", 47000, 200, 300, 150, 700, 200, 100, 0x3CE0000000DUL, 0x4F60000000DUL),
            new("Ramiro Salas", DbAvatarGender.male, 1, "Talkative merchant who knows everyone in town.", 46000, 150, 650, 200, 250, 100, 150, 0x3BA0000000DUL, 0x2590000000DUL),
            new("Kofi Mensah", DbAvatarGender.male, 2, "Soulful jazz musician with an unforgettable melody.", 41000, 200, 400, 880, 150, 100, 150, 0x3D60000000DUL, 0x28C0000000DUL),
            new("Bruno Leal", DbAvatarGender.male, 1, "Reliable handyman who loves fixing things around the house.", 28000, 100, 150, 200, 250, 600, 250, 0x4620000000DUL, 0x4E50000000DUL),
            new("Oscar Nielsen", DbAvatarGender.male, 0, "Backyard grill master who loves hosting weekend feasts.", 37000, 650, 250, 150, 100, 250, 200, 0x3A90000000DUL, 0x4EC0000000DUL),
            new("Ernesto Vidal", DbAvatarGender.male, 1, "Calm host who enjoys thoughtful conversations over coffee.", 43000, 250, 500, 150, 400, 100, 100, 0x3E10000000DUL, 0x2830000000DUL),
            new("Samir Haddad", DbAvatarGender.male, 2, "Welcoming innkeeper who makes every visitor feel at home.", 49000, 500, 450, 200, 200, 150, 150, 0x3F50000000DUL, 0x2600000000DUL),
            new("Leo Marquez", DbAvatarGender.male, 0, "Energetic rocker always ready to jam or play a ballad.", 30000, 100, 300, 840, 100, 250, 200, 0x4080000000DUL, 0x2560000000DUL),
            new("Gael Torres", DbAvatarGender.male, 1, "Focused mechanic fascinated by gadgets and engines.", 32000, 100, 150, 100, 300, 700, 250, 0x3EE0000000DUL, 0x4E10000000DUL),
            new("Adrian Costa", DbAvatarGender.male, 2, "Competitive athlete who stays active from morning to night.", 26000, 200, 300, 100, 100, 150, 700, 0x4FD0000000DUL, 0x4F30000000DUL),
        ];

        internal static IReadOnlyList<NpcPreset> Presets => BasePresets;

        private static readonly string[] FallbackFirstNamesFemale = ["Alicia", "Beatriz", "Camila", "Daniela", "Irene", "Julia", "Marina", "Nadia"];
        private static readonly string[] FallbackFirstNamesMale = ["Adrian", "Bruno", "Carlos", "David", "Gabriel", "Ivan", "Marco", "Sergio"];
        private static readonly string[] FallbackLastNames = ["Silva", "Reyes", "Molina", "Pardo", "Campos", "Rivas", "Flores", "Santos"];
        private static readonly string[] NameSuffixes = ["II", "III", "IV", "B", "C", "D", "E", "F", "G", "H"];

        public static uint? GetSystemUserId(IDA da)
        {
            if (da == null) return null;
            var user = da.ArchiveUsers.GetByClientHash(SYSTEM_USER_CLIENT_HASH);
            if (user == null || user.user_id <= 1) return null;
            return user.user_id;
        }

        public static uint? EnsureSeeded(IDAFactory daFactory, Content.Content content, int shardId, ArchiveConfiguration archiveConfig)
        {
            if (daFactory == null || content == null || archiveConfig == null)
                return null;

            if (!archiveConfig.IsSoloOffline || !(archiveConfig.SoloOffline?.EnableNpcNeighbors ?? true))
                return null;

            int targetCount = ResolveCatalogTarget(archiveConfig.SoloOffline?.NpcCatalogSize ?? MIN_CATALOG_SIZE);
            if (targetCount <= 0)
                return null;

            var femaleHeads = LoadCollectionOutfitIds(content, "ea_female_heads.col");
            var femaleBodies = LoadCollectionOutfitIds(content, "ea_female.col");
            var maleHeads = LoadCollectionOutfitIds(content, "ea_male_heads.col");
            var maleBodies = LoadCollectionOutfitIds(content, "ea_male.col");

            return EnsureSeededWithOutfitPools(daFactory, femaleHeads, femaleBodies, maleHeads, maleBodies, shardId, archiveConfig);
        }

        internal static uint? EnsureSeededWithOutfitPools(
            IDAFactory daFactory,
            IReadOnlyList<ulong> femaleHeads,
            IReadOnlyList<ulong> femaleBodies,
            IReadOnlyList<ulong> maleHeads,
            IReadOnlyList<ulong> maleBodies,
            int shardId,
            ArchiveConfiguration archiveConfig)
        {
            if (daFactory == null || archiveConfig == null)
                return null;

            if (!archiveConfig.IsSoloOffline || !(archiveConfig.SoloOffline?.EnableNpcNeighbors ?? true))
                return null;

            int targetCount = ResolveCatalogTarget(archiveConfig.SoloOffline?.NpcCatalogSize ?? MIN_CATALOG_SIZE);
            if (targetCount <= 0)
                return null;

            lock (SeedLock)
            {
            using var da = daFactory.Get();
            var sysUser = da.ArchiveUsers.GetByClientHash(SYSTEM_USER_CLIENT_HASH);
            if (sysUser == null)
            {
                uint now = Epoch.Now;
                uint registerDate = now > (86400u * 30u) ? now - (86400u * 30u) : now;

                da.ArchiveUsers.Create(new ArchiveUser
                {
                    username = SYSTEM_USER_CLIENT_HASH,
                    display_name = SYSTEM_USER_DISPLAY_NAME,
                    email = SYSTEM_USER_EMAIL,
                    user_state = UserState.valid,
                    register_date = registerDate,
                    register_ip = "127.0.0.1",
                    last_ip = "127.0.0.1",
                    is_admin = false,
                    is_moderator = false,
                    is_banned = false,
                    is_verified = true,
                    shared_user = false,
                });

                sysUser = da.ArchiveUsers.GetByClientHash(SYSTEM_USER_CLIENT_HASH);
            }

            // Never touch user_id 1 (Archive shared avatars shown at login).
            if (sysUser == null || sysUser.user_id <= 1)
            {
                LOG.Warn("SoloNpcSeeder could not obtain a dedicated system user (user_id > 1). Skipping NPC seeding.");
                return null;
            }

            var existing = da.Avatars.GetByUserId(sysUser.user_id)
                .Where(x => x.shard_id == shardId)
                .ToList();

            // Repair only avatars left half-created by an interrupted seed (never touch healthy existing neighbors).
            RepairIncompleteAvatars(da, existing);

            if (existing.Count >= targetCount)
            {
                return sysUser.user_id;
            }

            var existingNames = new HashSet<string>(
                existing.Where(x => !string.IsNullOrEmpty(x.name)).Select(x => x.name),
                StringComparer.OrdinalIgnoreCase);

            var rng = new Random();
            int created = 0;
            int totalNeeded = targetCount - existing.Count;

            for (int i = 0; i < totalNeeded; i++)
            {
                int slotIndex = existing.Count + i;
                NpcPreset preset = BuildPreset(slotIndex, existingNames, out int presetIndex);
                string finalName = ResolveUniqueName(da, shardId, preset.Name, existingNames);

                bool isFemale = preset.Gender == DbAvatarGender.female;
                ulong headOutfit = preset.FixedHead;
                ulong bodyOutfit = preset.FixedBody;

                if (headOutfit == 0)
                {
                    var headPool = isFemale ? femaleHeads : maleHeads;
                    if (headPool == null || headPool.Count == 0)
                    {
                        LOG.Warn("SoloNpcSeeder skipped NPC '{0}': missing head outfit collection.", finalName);
                        continue;
                    }
                    headOutfit = headPool[(slotIndex * 3 + rng.Next(headPool.Count)) % headPool.Count];
                }

                if (bodyOutfit == 0)
                {
                    var bodyPool = isFemale ? femaleBodies : maleBodies;
                    if (bodyPool == null || bodyPool.Count == 0)
                    {
                        LOG.Warn("SoloNpcSeeder skipped NPC '{0}': missing body outfit collection.", finalName);
                        continue;
                    }
                    bodyOutfit = bodyPool[(slotIndex * 5 + rng.Next(bodyPool.Count)) % bodyPool.Count];
                }

                var swimwearPool = isFemale ? FemaleSwimwearPool : MaleSwimwearPool;
                var sleepwearPool = isFemale ? FemaleSleepwearPool : MaleSleepwearPool;
                ulong swimwear = swimwearPool[Math.Abs(presetIndex) % swimwearPool.Length];
                ulong sleepwear = sleepwearPool[Math.Abs(presetIndex) % sleepwearPool.Length];

                uint now = Epoch.Now;
                uint createdDate = now > (86400u * 14u) ? now - (86400u * 14u) : now;

                var avatar = new DbAvatar
                {
                    shard_id = shardId,
                    user_id = sysUser.user_id,
                    name = finalName,
                    gender = preset.Gender,
                    date = createdDate,
                    skin_tone = preset.SkinTone,
                    head = headOutfit,
                    body = bodyOutfit,
                    body_swimwear = swimwear,
                    body_sleepwear = sleepwear,
                    body_current = bodyOutfit,
                    description = preset.Description,
                    budget = Math.Max(MIN_NPC_BUDGET, preset.Budget),
                    moderation_level = 0,
                    skilllock = 20,
                    skill_cooking = preset.Cooking,
                    skill_charisma = preset.Charisma,
                    skill_creativity = preset.Creativity,
                    skill_logic = preset.Logic,
                    skill_mechanical = preset.Mechanical,
                    skill_body = preset.Body,
                    motive_data = BuildHealthyMotiveBytes(),
                };

                uint newId;
                try
                {
                    newId = da.Avatars.Create(avatar);
                }
                catch (Exception ex)
                {
                    LOG.Warn(ex, "SoloNpcSeeder failed to create NPC avatar '{0}'.", finalName);
                    continue;
                }

                // SqlAvatars.Create inserts zeroed motive_data and omits skills/skilllock.
                try
                {
                    da.Avatars.UpdateAvatarLotSave(newId, avatar);
                }
                catch (Exception ex)
                {
                    LOG.Warn(ex, "SoloNpcSeeder failed to apply initial motives/skills for NPC '{0}' (id={1}).", finalName, newId);
                }

                try
                {
                    da.Outfits.Create(new DbOutfit
                    {
                        avatar_owner = newId,
                        asset_id = avatar.body,
                        purchase_price = 0,
                        sale_price = 0,
                        outfit_type = (byte)VMPersonSuits.DefaultDaywear,
                        outfit_source = DbOutfitSource.cas,
                    });
                    da.Outfits.Create(new DbOutfit
                    {
                        avatar_owner = newId,
                        asset_id = avatar.body_sleepwear,
                        purchase_price = 0,
                        sale_price = 0,
                        outfit_type = (byte)VMPersonSuits.DefaultSleepwear,
                        outfit_source = DbOutfitSource.cas,
                    });
                    da.Outfits.Create(new DbOutfit
                    {
                        avatar_owner = newId,
                        asset_id = avatar.body_swimwear,
                        purchase_price = 0,
                        sale_price = 0,
                        outfit_type = (byte)VMPersonSuits.DefaultSwimwear,
                        outfit_source = DbOutfitSource.cas,
                    });
                }
                catch (Exception ex)
                {
                    LOG.Warn(ex, "SoloNpcSeeder failed to seed default outfits for NPC '{0}' (id={1}).", finalName, newId);
                }

                existingNames.Add(finalName);
                created++;
            }

            if (created > 0)
            {
                LOG.Info("SoloNpcSeeder created {0} NPC neighbor avatar(s) under system user '{1}' (user_id={2}).",
                    created, SYSTEM_USER_CLIENT_HASH, sysUser.user_id);
            }

            return sysUser.user_id;
            }
        }

        private static List<ulong> LoadCollectionOutfitIds(Content.Content content, string collectionName)
        {
            var result = new List<ulong>();
            try
            {
                var collection = content.AvatarCollections.Get(collectionName);
                if (collection == null) return result;

                foreach (var entry in collection)
                {
                    var purchasable = content.AvatarPurchasables.Get(entry.PurchasableOutfitId);
                    if (purchasable != null && purchasable.OutfitID != 0 && !result.Contains(purchasable.OutfitID))
                    {
                        result.Add(purchasable.OutfitID);
                    }
                }
            }
            catch (Exception ex)
            {
                LOG.Warn(ex, "SoloNpcSeeder failed reading avatar collection '{0}'.", collectionName);
            }
            return result;
        }

        private static bool HasPresetNameOrVariant(HashSet<string> existingNames, string presetName)
        {
            if (existingNames.Contains(presetName))
                return true;

            string prefix = presetName + " ";
            foreach (var name in existingNames)
            {
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static void RepairIncompleteAvatars(IDA da, List<DbAvatar> existing)
        {
            for (int i = 0; i < existing.Count; i++)
            {
                var ava = existing[i];
                bool motivesAllZero = ava.motive_data == null || ava.motive_data.Length < 32 || ava.motive_data.All(b => b == 0);
                int skillSum = ava.skill_cooking + ava.skill_charisma + ava.skill_creativity
                    + ava.skill_logic + ava.skill_mechanical + ava.skill_body;

                if (!motivesAllZero || skillSum > 0)
                    continue;

                NpcPreset matched = FindPresetByNameOrVariant(ava.name, out int presetIndex);
                if (presetIndex < 0)
                    matched = BuildPreset(i, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out _);

                ava.motive_data = BuildHealthyMotiveBytes();
                ava.skilllock = 20;
                ava.skill_cooking = matched.Cooking;
                ava.skill_charisma = matched.Charisma;
                ava.skill_creativity = matched.Creativity;
                ava.skill_logic = matched.Logic;
                ava.skill_mechanical = matched.Mechanical;
                ava.skill_body = matched.Body;
                if (ava.budget < MIN_NPC_BUDGET)
                    ava.budget = Math.Max(MIN_NPC_BUDGET, matched.Budget);

                try
                {
                    da.Avatars.UpdateAvatarLotSave(ava.avatar_id, ava);
                    LOG.Info("SoloNpcSeeder repaired incomplete NPC avatar '{0}' (id={1}).", ava.name, ava.avatar_id);
                }
                catch (Exception ex)
                {
                    LOG.Warn(ex, "SoloNpcSeeder failed to repair incomplete NPC '{0}' (id={1}).", ava.name, ava.avatar_id);
                    continue;
                }

                try
                {
                    var outfits = da.Outfits.GetByAvatarId(ava.avatar_id);
                    if (outfits == null || outfits.Count == 0)
                    {
                        bool isFemale = ava.gender == DbAvatarGender.female;
                        ulong sleep = ava.body_sleepwear != 0 ? ava.body_sleepwear : (isFemale ? FemaleSleepwearPool[0] : MaleSleepwearPool[0]);
                        ulong swim = ava.body_swimwear != 0 ? ava.body_swimwear : (isFemale ? FemaleSwimwearPool[0] : MaleSwimwearPool[0]);
                        da.Outfits.Create(new DbOutfit
                        {
                            avatar_owner = ava.avatar_id,
                            asset_id = ava.body,
                            purchase_price = 0,
                            sale_price = 0,
                            outfit_type = (byte)VMPersonSuits.DefaultDaywear,
                            outfit_source = DbOutfitSource.cas,
                        });
                        da.Outfits.Create(new DbOutfit
                        {
                            avatar_owner = ava.avatar_id,
                            asset_id = sleep,
                            purchase_price = 0,
                            sale_price = 0,
                            outfit_type = (byte)VMPersonSuits.DefaultSleepwear,
                            outfit_source = DbOutfitSource.cas,
                        });
                        da.Outfits.Create(new DbOutfit
                        {
                            avatar_owner = ava.avatar_id,
                            asset_id = swim,
                            purchase_price = 0,
                            sale_price = 0,
                            outfit_type = (byte)VMPersonSuits.DefaultSwimwear,
                            outfit_source = DbOutfitSource.cas,
                        });
                    }
                }
                catch (Exception ex)
                {
                    LOG.Warn(ex, "SoloNpcSeeder failed to restore default outfits for NPC '{0}' (id={1}).", ava.name, ava.avatar_id);
                }
            }
        }

        private static NpcPreset FindPresetByNameOrVariant(string avatarName, out int matchedIndex)
        {
            matchedIndex = -1;
            if (string.IsNullOrEmpty(avatarName))
                return default;

            for (int i = 0; i < BasePresets.Length; i++)
            {
                string presetName = BasePresets[i].Name;
                if (avatarName.Equals(presetName, StringComparison.OrdinalIgnoreCase)
                    || avatarName.StartsWith(presetName + " ", StringComparison.OrdinalIgnoreCase))
                {
                    matchedIndex = i;
                    return BasePresets[i];
                }
            }
            return default;
        }

        private static NpcPreset BuildPreset(int index, HashSet<string> existingNames, out int presetIndex)
        {
            if (index >= 0 && index < BasePresets.Length && !HasPresetNameOrVariant(existingNames, BasePresets[index].Name))
            {
                presetIndex = index;
                return BasePresets[index];
            }

            for (int i = 0; i < BasePresets.Length; i++)
            {
                if (!HasPresetNameOrVariant(existingNames, BasePresets[i].Name))
                {
                    presetIndex = i;
                    return BasePresets[i];
                }
            }

            presetIndex = index;
            bool isFemale = (index % 2) == 0;
            var firstPool = isFemale ? FallbackFirstNamesFemale : FallbackFirstNamesMale;
            string first = firstPool[(index / 2) % firstPool.Length];
            string last = FallbackLastNames[index % FallbackLastNames.Length];
            byte skin = (byte)(index % 3);
            int budget = 25000 + ((index * 3500) % 25001);

            return new NpcPreset(
                $"{first} {last}",
                isFemale ? DbAvatarGender.female : DbAvatarGender.male,
                skin,
                "Friendly local neighbor visiting the neighborhood.",
                budget,
                (ushort)(100 + ((index * 50) % 250)),
                (ushort)(150 + ((index * 70) % 250)),
                (ushort)(100 + ((index * 60) % 250)),
                (ushort)(100 + ((index * 40) % 250)),
                (ushort)(100 + ((index * 55) % 250)),
                (ushort)(100 + ((index * 45) % 250)));
        }

        private static string ResolveUniqueName(IDA da, int shardId, string baseName, HashSet<string> existingNames)
        {
            string candidate = baseName.Length > 24 ? baseName.Substring(0, 24).Trim() : baseName;
            if (!existingNames.Contains(candidate) && da.Avatars.SearchExact(shardId, candidate, 1).Count == 0)
            {
                return candidate;
            }

            foreach (var suffix in NameSuffixes)
            {
                int maxBaseLen = 24 - suffix.Length - 1;
                string trimmedBase = baseName.Length > maxBaseLen ? baseName.Substring(0, maxBaseLen).Trim() : baseName;
                string alt = $"{trimmedBase} {suffix}";
                if (!existingNames.Contains(alt) && da.Avatars.SearchExact(shardId, alt, 1).Count == 0)
                {
                    return alt;
                }
            }

            return candidate;
        }

        private static byte[] BuildHealthyMotiveBytes()
        {
            var motives = new short[16];
            for (int i = 0; i < 16; i++)
            {
                motives[i] = 80;
            }
            motives[11] = 0; // VMMotive.SleepState

            var bytes = new byte[32];
            for (int i = 0; i < 16; i++)
            {
                int twoi = i + i;
                bytes[twoi] = (byte)(motives[i] >> 8);
                bytes[twoi + 1] = (byte)motives[i];
            }
            return bytes;
        }
    }
}
