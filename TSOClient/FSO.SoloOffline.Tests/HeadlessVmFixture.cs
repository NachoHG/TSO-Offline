using FSO.Common;
using FSO.Common.Enum;
using FSO.Common.Utils;
using FSO.Content;
using FSO.LotView.Model;
using FSO.Server.Database.DA;
using FSO.Server.Database.DA.Avatars;
using FSO.Server.Database.DA.Lots;
using FSO.Server.Database.DA.LotVisitors;
using FSO.Server.Database.DA.Relationships;
using FSO.Server.Database.DA.Roommates;
using FSO.Server.Database.DA.Users;
using FSO.Server.Framework.Voltron;
using FSO.Server.Protocol.Gluon.Model;
using FSO.Server.Servers.Lot;
using FSO.Server.Servers.Lot.Domain;
using FSO.Server.Utils;
using FSO.SimAntics;
using FSO.SimAntics.Engine.TSOTransaction;
using FSO.SimAntics.Marshals;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Drivers;
using FSO.SimAntics.NetPlay.Model;
using FSO.SimAntics.NetPlay.Model.Commands;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [CollectionDefinition("HeadlessVM", DisableParallelization = true)]
    public class HeadlessVmCollection : ICollectionFixture<HeadlessVmFixture> { }

    public sealed class StubLotHost : ILotHost
    {
        public void Send(uint avatarID, params object[] messages) { }
        public void Broadcast(HashSet<uint> clientIDs, params object[] messages) { }
        public void DropClient(uint avatarID) { }
        public void InBackground(Callback cb) => cb?.Invoke();
        public void ReleaseDbAvatarClaim(IVoltronSession session) { }
        public void ReleaseDbAvatarClaim(uint avatarID) { }
        public void ReleaseAvatarClaim(IVoltronSession session) { }
        public void ReleaseAvatarClaim(uint avatarID) { }
        public void Shutdown() { }
        public void SetOnline(bool online) { }
        public void SetSpotlight(bool on) { }
        public void SyncRoommates() { }
        public void RecordStartVisit(IVoltronSession session, DbLotVisitorType visitorType) { }
        public void UpdateActiveVisitRecords() { }
    }

    public sealed class HeadlessVmFixture : IDisposable
    {
        public const int LOT_ID = 503;
        public const uint OWNER_ID = 1663;
        public const uint ROOMMATE_ID = 2232;
        public const uint HUMAN_VISITOR_ID = 4;

        public string TempDir { get; }
        public string TempSourceFsovPath { get; }
        public string TsoAssetsDir { get; }
        public bool Initialized { get; }
        public string InitFailureReason { get; }

        public HeadlessVmFixture()
        {
            TempDir = Path.Combine(Path.GetTempPath(), "fso_headless_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(TempDir);

            TsoAssetsDir = FindTsoAssetsDirectory();
            string srcFsov = FindSourceLotFsov();

            if (string.IsNullOrEmpty(TsoAssetsDir))
            {
                InitFailureReason = "Archivos-Juego/TSOClient not found.";
                return;
            }
            if (string.IsNullOrEmpty(srcFsov))
            {
                InitFailureReason = "No source state_*.fsov found for lot 503 (000001f7).";
                return;
            }

            // Copy source .fsov ONCE into isolated %TEMP%; never touch the original file again.
            TempSourceFsovPath = Path.Combine(TempDir, "lot503_source_copy.fsov");
            File.Copy(srcFsov, TempSourceFsovPath, overwrite: true);

            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                Environment.CurrentDirectory = AppContext.BaseDirectory;
                FSOEnvironment.ContentDir = Path.Combine(AppContext.BaseDirectory, "Content");
                FSO.Content.Model.AbstractTextureRef.ImageFetchFunction = CoreImageLoader.SoftImageFetch;
                VM.UseWorld = false;
                VMContext.InitVMConfig(false);
                FSO.Content.Content.Init(
                    Path.TrimEndingDirectorySeparator(TsoAssetsDir) + Path.DirectorySeparatorChar,
                    ContentMode.SERVER);
                Initialized = FSO.Content.Content.Get() != null;
            }
            catch (Exception ex)
            {
                InitFailureReason = ex.ToString();
                Initialized = false;
            }
        }

        private static string FindTsoAssetsDirectory()
        {
            string env = Environment.GetEnvironmentVariable("FSO_TSO_ASSETS");
            if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
                return env;

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "Archivos-Juego", "TSOClient");
                if (Directory.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
            return null;
        }

        private static string FindSourceLotFsov()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string lotDir = Path.Combine(
                    dir.FullName,
                    "FreeSO",
                    "TSOClient",
                    "FSO.Windows",
                    "bin",
                    "Release",
                    "net9.0-windows",
                    "Content",
                    "ArchiveCities",
                    "FreeSO Archive",
                    "data",
                    "Lots",
                    "000001f7");

                if (Directory.Exists(lotDir))
                {
                    string preferred = Path.Combine(lotDir, "state_1.fsov");
                    if (File.Exists(preferred))
                        return preferred;

                    var fallback = Directory.GetFiles(lotDir, "state_*.fsov")
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                    if (fallback != null)
                        return fallback;
                }

                // In case BaseDirectory is already inside FreeSO.
                string altLotDir = Path.Combine(
                    dir.FullName,
                    "TSOClient",
                    "FSO.Windows",
                    "bin",
                    "Release",
                    "net9.0-windows",
                    "Content",
                    "ArchiveCities",
                    "FreeSO Archive",
                    "data",
                    "Lots",
                    "000001f7");
                if (Directory.Exists(altLotDir))
                {
                    string preferred = Path.Combine(altLotDir, "state_1.fsov");
                    if (File.Exists(preferred))
                        return preferred;
                }

                dir = dir.Parent;
            }
            return null;
        }

        public void EnsureReady()
        {
            Assert.True(Initialized, $"Headless VM failed to initialize: {InitFailureReason}");
        }

        public void LoadFreshTempLotVm(out VM vm, out VMServerDriver driver)
        {
            EnsureReady();
            VM.UseWorld = false;

            driver = new VMServerDriver(new VMTSOGlobalLinkStub())
            {
                TicksPerPacket = 1
            };

            vm = new VM(new VMContext(null), driver, new VMNullHeadlineProvider());
            vm.Init();

            using (var fs = File.OpenRead(TempSourceFsovPath))
            using (var br = new BinaryReader(fs))
            {
                var marshal = new VMMarshal();
                marshal.Deserialize(br);
                vm.Load(marshal);
            }

            CleanLoadedLot(vm);
            vm.Reset();

            vm.TSOState.Name = "WILL TO SKILL";
            vm.TSOState.PropertyCategory = (byte)LotCategory.skills;
            // Archived matches what LotContainer sets on archive lots. Without it the object limit disables ~530 objects of lot 503.
            vm.TSOState.Flags |= VMTSOLotStateFlags.SoloOffline | VMTSOLotStateFlags.Archived;
            vm.TSOState.OwnerID = OWNER_ID;
            vm.TSOState.Roommates = new HashSet<uint> { OWNER_ID, ROOMMATE_ID };
            vm.TSOState.BuildRoommates = new HashSet<uint> { OWNER_ID, ROOMMATE_ID };
            vm.AllowSpeedControl = true;
            vm.SpeedMultiplier = 1;
            vm.Context.Clock.Hours = 11;
            vm.Context.Clock.Minutes = 0;
            vm.Context.Clock.TicksPerMinute = 150;
            vm.MyUID = uint.MaxValue - 1;

            for (int i = 0; i < 10; i++)
                vm.Tick();
        }

        public static void CleanLoadedLot(VM vm)
        {
            var avatars = vm.Entities.OfType<VMAvatar>().Where(a => a.PersistID != 0 || !a.IsPet).ToList();
            foreach (var ava in avatars)
            {
                try { vm.EODHost?.ForceDisconnect(ava); } catch { }
                uint pid = ava.PersistID;
                ava.Delete(true, vm.Context);
                if (pid != 0)
                    vm.Context.ObjectQueries.RemoveAvatarPersist(pid);
            }

            foreach (var pid in vm.Context.ObjectQueries.AvatarsByPersist.Keys.ToList())
                vm.Context.ObjectQueries.RemoveAvatarPersist(pid);

            var helpers = vm.Entities
                .Where(e => e.Object?.OBJ?.GUID == 0x000007C4 || e.Object?.OBJ?.GUID == 0x3929AADC)
                .ToList();
            foreach (var h in helpers)
                h.Delete(true, vm.Context);
        }

        public TestSqliteDbHelper CreateSeededLotDb(out DbLot lotPersist)
        {
            var db = new TestSqliteDbHelper("fso_headless_db_");
            const uint now = 1_700_000_000;

            db.Execute(
                """
                INSERT INTO fso_avatars (avatar_id, shard_id, user_id, name, gender, date, skin_tone, head, body, body_swimwear, body_sleepwear, body_current, description, budget, motive_data)
                VALUES
                    (@owner, 1, 1, 'Chris Banks', 'male', @date, 1, 1468878815245, 5811090718733, 5802500784141, 5789615882253, 5811090718733, 'Lot owner', 50000, @motives),
                    (@roomie, 1, 1, 'Ralph Wigum', 'male', @date, 0, 1468878815245, 5811090718733, 5802500784141, 5789615882253, 5811090718733, 'Roommate', 25000, @motives),
                    (@visitor, 1, 1, 'TestPlayer', 'male', @date, 1, 1468878815245, 5811090718733, 5802500784141, 5789615882253, 5811090718733, 'Human test visitor', 30000, @motives);

                INSERT INTO fso_lots (lot_id, shard_id, name, description, owner_id, location, neighborhood_id, created_date, category_change_date, category, buildable_area, ring_backup_num, admit_mode, move_flags, skill_mode, archive_flags)
                VALUES (@lotId, 1, 'WILL TO SKILL', 'Test skill lot', @owner, 1000, 1, @date, @date, 'skills', 1, 1, 0, 0, 0, 0);

                INSERT INTO fso_roommates (avatar_id, lot_id, permissions_level, is_pending)
                VALUES
                    (@owner, @lotId, 2, 0),
                    (@roomie, @lotId, 1, 0);
                """,
                ("@owner", OWNER_ID),
                ("@roomie", ROOMMATE_ID),
                ("@visitor", HUMAN_VISITOR_ID),
                ("@lotId", LOT_ID),
                ("@date", now),
                ("@motives", BuildHealthyMotives()));

            using var da = db.DaFactory.Get();
            lotPersist = da.Lots.Get(LOT_ID);
            return db;
        }

        public static VMNetAvatarPersistState BuildAvatarState(
            DbAvatar avatar,
            User user,
            List<DbRelationship> rels,
            List<DbJobLevel> jobs,
            List<DbRoommate> roomieLots,
            List<uint> ignored)
        {
            var state = new VMNetAvatarPersistState
            {
                Name = avatar.name,
                PersistID = avatar.avatar_id,
                DefaultSuits = new VMAvatarDefaultSuits(avatar.gender == DbAvatarGender.female),
                HeadOutfit = avatar.head,
                Gender = (short)avatar.gender,
                Budget = (uint)Math.Max(0, avatar.budget),
                SkinTone = avatar.skin_tone,
                Permissions = VMTSOAvatarPermissions.Visitor,
                BodySkill = (short)avatar.skill_body,
                CharismaSkill = (short)avatar.skill_charisma,
                CookingSkill = (short)avatar.skill_cooking,
                CreativitySkill = (short)avatar.skill_creativity,
                LogicSkill = (short)avatar.skill_logic,
                MechanicalSkill = (short)avatar.skill_mechanical,
                IgnoredAvatars = new HashSet<uint>(ignored ?? []),
                MotiveData = DecodeMotives(avatar.motive_data),
                SkillLock = 20,
            };
            state.DefaultSuits.Daywear.ID = avatar.body;
            state.DefaultSuits.Swimwear.ID = avatar.body_swimwear;
            state.DefaultSuits.Sleepwear.ID = avatar.body_sleepwear;
            state.BodyOutfit = avatar.body_current == 0 ? avatar.body : avatar.body_current;
            return state;
        }

        public static void JoinHumanVisitor(VM vm, TestSqliteDbHelper db, uint avatarId = HUMAN_VISITOR_ID)
        {
            using var da = db.DaFactory.Get();
            var ava = da.Avatars.Get(avatarId);
            var user = da.Users.GetById(ava.user_id);
            var state = BuildAvatarState(ava, user, [], [], [], []);
            state.Permissions = VMTSOAvatarPermissions.Visitor;
            state.AvatarFlags &= ~VMTSOAvatarFlags.SoloOfflineNpc;

            vm.ForwardCommand(new VMNetSimJoinCmd
            {
                ActorUID = avatarId,
                AvatarState = state
            });
            for (int i = 0; i < 10; i++)
                vm.Tick();
        }

        public static LotNpcManager CreateNpcManager(
            TestSqliteDbHelper db,
            DbLot lotPersist,
            Queue<Action> lotThreadActions,
            Action<IEnumerable<VMAvatar>, bool> saveAvatars = null,
            int maxCommunityNpcs = 4,
            int maxResidentialNpcs = 2,
            bool playerFreeWill = false,
            NpcDensity density = NpcDensity.Animado,
            SoloOfflineConfig soloConfigOverride = null)
        {
            var soloCfg = soloConfigOverride ?? new SoloOfflineConfig
            {
                Enabled = true,
                EnableNpcNeighbors = true,
                EnableLotOwnerNpcs = true,
                EnableResidentLotMaintenance = true,
                EnableCoopBots = true,
                EnablePlayerFreeWill = playerFreeWill,
                NpcDensity = density,
                MaxNpcsOnCommunityLot = maxCommunityNpcs,
                MaxNpcsOnResidentialLot = maxResidentialNpcs,
            };

            var config = new LotServerConfiguration
            {
                Archive = new ArchiveConfiguration
                {
                    Flags = ArchiveConfigFlags.Offline | ArchiveConfigFlags.SoloOffline,
                    SoloOffline = soloCfg,
                }
            };

            var context = new LotContext
            {
                Id = (uint)lotPersist.lot_id,
                DbId = lotPersist.lot_id,
                ShardId = lotPersist.shard_id,
                Action = ClaimAction.LOT_HOST
            };

            return new LotNpcManager(
                db.DaFactory,
                new StubLotHost(),
                config,
                context,
                lotPersist,
                isJobLot: false,
                isTransientLot: false,
                isUnownedLot: false,
                BuildAvatarState,
                saveAvatars ?? ((_, _) => { }),
                action => lotThreadActions.Enqueue(action));
        }

        public static void DrainAndTick(VM vm, LotNpcManager npcManager, Queue<Action> actions, int ticks, int clientCount = 1)
        {
            for (int i = 0; i < ticks; i++)
            {
                vm.Tick();
                npcManager.Tick(vm, clientCount, isSpectatorMode: false, simTicksAdvanced: 1);
                while (actions.Count > 0)
                    actions.Dequeue().Invoke();
            }
        }

        public static byte[] BuildHealthyMotives()
        {
            var bytes = new byte[32];
            for (int i = 0; i < 16; i++)
            {
                short val = (i == (int)VMMotive.SleepState) ? (short)0 : (short)75;
                bytes[i * 2] = (byte)(val >> 8);
                bytes[i * 2 + 1] = (byte)val;
            }
            return bytes;
        }

        private static short[] DecodeMotives(byte[] data)
        {
            var result = new short[16];
            if (data != null && data.Length >= 32)
            {
                for (int i = 0; i < 16; i++)
                    result[i] = (short)((data[i * 2] << 8) | data[i * 2 + 1]);
            }
            return result;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(TempDir))
                    Directory.Delete(TempDir, true);
            }
            catch { }
        }
    }
}
