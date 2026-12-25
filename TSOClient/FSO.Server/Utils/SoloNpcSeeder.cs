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

        private const ulong MALE_SWIMWEAR = 0x5470000000D;
        private const ulong MALE_SLEEPWEAR = 0x5440000000D;
        private const ulong FEMALE_SWIMWEAR = 0x620000000D;
        private const ulong FEMALE_SLEEPWEAR = 0x5150000000D;

        private readonly struct NpcPreset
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
                ushort body)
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
            }
        }

        private static readonly NpcPreset[] BasePresets =
        [
            new("Elena Vega", DbAvatarGender.female, 1, "Friendly neighbor who loves cooking and lively chats.", 32000, 300, 250, 200, 100, 100, 150),
            new("Mateo Solis", DbAvatarGender.male, 1, "Easygoing tinkerer always ready to visit friends.", 28000, 150, 200, 150, 200, 350, 200),
            new("Clara Navarro", DbAvatarGender.female, 0, "Creative painter looking for cozy afternoons around town.", 40000, 100, 300, 400, 150, 100, 100),
            new("Lucas Romero", DbAvatarGender.male, 0, "Curious chess fan who enjoys quiet conversation.", 35000, 150, 200, 100, 380, 150, 180),
            new("Sofia Mendoza", DbAvatarGender.female, 2, "Warm host who appreciates good music and good company.", 45000, 250, 360, 240, 120, 100, 200),
            new("Diego Castro", DbAvatarGender.male, 2, "Energetic runner with a big smile and plenty of stories.", 26000, 120, 280, 120, 150, 180, 400),
            new("Valeria Ortiz", DbAvatarGender.female, 1, "Bookish neighbor interested in science and gardening.", 38000, 200, 180, 260, 340, 160, 120),
            new("Hugo Morales", DbAvatarGender.male, 0, "Cheerful musician who enjoys hanging out with locals.", 50000, 220, 320, 350, 100, 140, 150),
        ];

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

            int targetCount = Math.Clamp(archiveConfig.SoloOffline?.NpcCatalogSize ?? 8, 0, 16);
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

            int targetCount = Math.Clamp(archiveConfig.SoloOffline?.NpcCatalogSize ?? 8, 0, 16);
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
            if (existing.Count >= targetCount)
            {
                return sysUser.user_id;
            }

            if (femaleHeads == null || femaleBodies == null || maleHeads == null || maleBodies == null
                || femaleHeads.Count == 0 || femaleBodies.Count == 0 || maleHeads.Count == 0 || maleBodies.Count == 0)
            {
                LOG.Warn("SoloNpcSeeder found empty avatar outfit collections; skipping NPC creation.");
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
                NpcPreset preset = BuildPreset(existing.Count + i, existingNames);
                string finalName = ResolveUniqueName(da, shardId, preset.Name, existingNames);

                bool isFemale = preset.Gender == DbAvatarGender.female;
                var headPool = isFemale ? femaleHeads : maleHeads;
                var bodyPool = isFemale ? femaleBodies : maleBodies;

                ulong headOutfit = headPool[(existing.Count + i * 3 + rng.Next(headPool.Count)) % headPool.Count];
                ulong bodyOutfit = bodyPool[(existing.Count + i * 5 + rng.Next(bodyPool.Count)) % bodyPool.Count];
                ulong swimwear = isFemale ? FEMALE_SWIMWEAR : MALE_SWIMWEAR;
                ulong sleepwear = isFemale ? FEMALE_SLEEPWEAR : MALE_SLEEPWEAR;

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
                    budget = preset.Budget,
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

        private static NpcPreset BuildPreset(int index, HashSet<string> existingNames)
        {
            if (index < BasePresets.Length && !HasPresetNameOrVariant(existingNames, BasePresets[index].Name))
            {
                return BasePresets[index];
            }

            foreach (var preset in BasePresets)
            {
                if (!HasPresetNameOrVariant(existingNames, preset.Name))
                    return preset;
            }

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
