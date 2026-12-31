using FSO.Common;
using FSO.Common.Enum;
using FSO.Server.Database.DA.Lots;
using FSO.Server.Protocol.Gluon.Model;
using FSO.Server.Servers.Lot;
using FSO.Server.Servers.Lot.Domain;
using FSO.SimAntics;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Drivers;
using FSO.SimAntics.NetPlay.Model;
using FSO.SimAntics.NetPlay.Model.Commands;
using FSO.SimAntics.Primitives;
using FSO.SimAntics.Engine.TSOTransaction;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FSO.SoloOffline.Tests
{
    /// <summary>
    /// A real JobLot set up as the server does it: transient lot, shard 0, id with the job bit, no database row, and tuning
    /// always sent. Earlier tests passed isTransientLot: false and hid that no bot ever appeared in the game.
    /// </summary>
    internal sealed class JobLotTestSession
    {
        public const uint HUMAN = HeadlessVmFixture.HUMAN_VISITOR_ID;

        public VM Vm { get; private init; }
        public LotNpcManager Npcs { get; private init; }
        public VMAvatar Human => Vm.GetAvatarByPersist(HUMAN);
        public SoloOfflineConfig SoloConfig { get; private init; }
        public int SaveCalls { get; private set; }
        public int ClientCount { get; set; } = 1;
        private readonly Queue<Action> _lotActions = new();
        private readonly Random _humanRng = new(1);
        private long _humanOrderTicks;

        public IReadOnlyList<VMAvatar> Bots => Vm.Context.ObjectQueries.AvatarsByPersist.Values
            .Where(a => a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc))
            .ToList();

        /// <param name="jobType">Number in the lot name: 0 = Robot Factory, 2 = Nightclub.</param>
        public static JobLotTestSession Start(
            string tempDir,
            TestSqliteDbHelper db,
            string blueprintPath,
            int jobType,
            int lotGrade,
            short humanJobId,
            int humanGrade,
            int startHour)
        {
            HeadlessVmIntegrationTests.SeedTempNpcPool(db);

            // Work on a copy: the original assets are read-only for the tests.
            string xml = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".xml");
            File.Copy(blueprintPath, xml);

            VM.UseWorld = false;
            var vm = new VM(new VMContext(null), new VMServerDriver(new VMTSOGlobalLinkStub()) { TicksPerPacket = 1 }, new VMNullHeadlineProvider());
            vm.Init();
            vm.SendCommand(new VMBlueprintRestoreCmd
            {
                JobLevel = (short)lotGrade,
                XMLData = File.ReadAllBytes(xml),
                FloorClipX = 8,
                FloorClipY = 8,
                FloorClipWidth = 48,
                FloorClipHeight = 48,
                OffsetX = 7,
                OffsetY = 14,
                TargetSize = 77
            });
            vm.Tick();

            string name = $"{{job:{jobType}:{lotGrade}}}";
            vm.TSOState.Name = name;
            vm.TSOState.PropertyCategory = (byte)LotCategory.money;
            vm.TSOState.Flags |= VMTSOLotStateFlags.SoloOffline;
            vm.AllowSpeedControl = true;
            vm.SpeedMultiplier = 1;
            vm.MyUID = uint.MaxValue - 1;
            vm.Context.Clock.Hours = startHour;
            vm.Context.Clock.Minutes = 0;
            vm.Context.Clock.TicksPerMinute = 150;

            var soloConfig = new SoloOfflineConfig { Enabled = true, EnableNpcNeighbors = true, EnableCoopBots = true, EnableLotOwnerNpcs = true };
            var tuning = LotContainer.BuildEffectiveTuning([], isSoloOffline: true, clientCount: 1, jobLot: true, soloConfig, null, out _, out _, out _, out _);
            vm.ForwardCommand(new VMNetTuningCmd { Tuning = tuning });
            vm.Tick();
            RunLoadTrees(vm);

            vm.ForwardCommand(new VMNetSimJoinCmd { ActorUID = HUMAN, AvatarState = BuildHumanState(db, humanJobId, humanGrade) });
            for (int i = 0; i < 30; i++) vm.Tick();

            int dbId = 0x201 + jobType * 0x10 + lotGrade;
            var lotPersist = new DbLot
            {
                lot_id = dbId,
                shard_id = 0,
                location = (uint)dbId,
                category = LotCategory.money,
                name = name,
                admit_mode = 4
            };
            var config = new LotServerConfiguration
            {
                Archive = new ArchiveConfiguration
                {
                    Flags = ArchiveConfigFlags.Offline | ArchiveConfigFlags.SoloOffline,
                    SoloOffline = soloConfig,
                }
            };
            var context = new LotContext { Id = 0x40000000u | (uint)dbId, DbId = dbId, ShardId = 0, Action = ClaimAction.LOT_HOST };

            JobLotTestSession session = null;
            var actions = new Queue<Action>();
            var npcs = new LotNpcManager(
                db.DaFactory,
                new StubLotHost(),
                config,
                context,
                lotPersist,
                isJobLot: true,
                isTransientLot: true,
                isUnownedLot: false,
                HeadlessVmFixture.BuildAvatarState,
                (_, _) => session.SaveCalls++,
                actions.Enqueue);
            session = new JobLotTestSession(actions) { Vm = vm, Npcs = npcs, SoloConfig = soloConfig };
            return session;
        }

        private JobLotTestSession(Queue<Action> lotActions)
        {
            _lotActions = lotActions;
        }

        private static VMNetAvatarPersistState BuildHumanState(TestSqliteDbHelper db, short jobId, int grade)
        {
            using var da = db.DaFactory.Get();
            var avatar = da.Avatars.Get(HUMAN);
            var state = HeadlessVmFixture.BuildAvatarState(avatar, da.Users.GetById(avatar.user_id), [], [], [], []);
            state.AvatarFlags &= ~VMTSOAvatarFlags.SoloOfflineNpc;
            // A player who deserves the grade, with friends that are not on the lot.
            JobLotPolicy.ApplyShiftProfile(state, jobId, grade, [], Enumerable.Range(5000, 20).Select(i => (uint)i));
            return state;
        }

        public void Run(int ticks, Action onTick = null)
        {
            for (int i = 0; i < ticks; i++)
            {
                HeadlessVmFixture.DrainAndTick(Vm, Npcs, _lotActions, ticks: 1, clientCount: ClientCount);
                onTick?.Invoke();
            }
        }

        /// <summary>
        /// Plays the nightclub worker: clock in at the staff door, teleport if the club needs it and take the station.
        /// Call it on every tick; it only orders something when the player is idle.
        /// </summary>
        public void SendHumanToNightclubStation(VMEntity station)
        {
            var human = Human;
            if (++_humanOrderTicks % 90 != 0 || human?.Thread == null || human.Thread.EODConnection != null || !NpcAutonomyBrain.IsAvatarIdle(human)) return;
            if (NightclubStaffRoute.NeedsClockIn(Vm, human))
            {
                if (NightclubStaffRoute.TryGetClockInStep(Vm, human, _humanRng, out var clockIn)) Vm.ForwardCommand(clockIn);
            }
            else if (NightclubStaffRoute.TryGetTeleportStep(Vm, human, station, out var teleport))
            {
                Vm.ForwardCommand(teleport);
            }
            else
            {
                HeadlessVmIntegrationTests.DispatchFirstValidStationJoin(Vm, human, station, out _);
            }
        }

        public bool RunUntil(Func<bool> condition, int maxTicks)
        {
            for (int i = 0; i < maxTicks; i++)
            {
                if (condition()) return true;
                Run(1);
            }
            return condition();
        }

        public static short Job(VMAvatar avatar) => avatar.GetPersonData(VMPersonDataVariable.OnlineJobID);
        public static short Grade(VMAvatar avatar) => avatar.GetPersonData(VMPersonDataVariable.OnlineJobGrade);

        /// <summary>
        /// LotContainer.RefreshLotState runs the load tree of every object when it opens a lot. Some objects depend on it:
        /// nightclub teleporters only take the color that pairs them from their GroupID there.
        /// </summary>
        private static void RunLoadTrees(VM vm)
        {
            foreach (var obj in vm.Entities.OfType<VMGameObject>().ToList())
            {
                obj.Disabled &= ~VMGameObjectDisableFlags.TransactionIncomplete;
                obj.DisableIfTSOCategoryWrong(vm.Context);
                obj.ExecuteEntryPoint(2, vm.Context, true);
            }
        }

        /// <summary>Every job value stored for the bots of the pool. It must be identical before and after a shift.</summary>
        public static string DescribeStoredJobs(TestSqliteDbHelper db)
        {
            using var da = db.DaFactory.Get();
            uint? poolUser = FSO.Server.Utils.SoloNpcSeeder.GetSystemUserId(da);
            return string.Join("\n", da.Avatars.GetByUserId(poolUser.Value).OrderBy(a => a.avatar_id).Select(a =>
                $"{a.avatar_id}:{a.current_job}:{a.skill_logic}:{a.skill_mechanical}:{a.skill_creativity}:{a.skill_body}:{a.skill_charisma}:"
                + string.Join(",", da.Avatars.GetJobLevels(a.avatar_id).Select(j => $"{j.job_type}/{j.job_level}/{j.job_experience}"))
                + ":" + da.Relationships.GetOutgoing(a.avatar_id).Count));
        }
    }
}
