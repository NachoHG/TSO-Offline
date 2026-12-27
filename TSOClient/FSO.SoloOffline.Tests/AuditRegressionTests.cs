using FSO.Common;
using FSO.Common.Enum;
using FSO.LotView.Model;
using FSO.Server.Database.DA.Lots;
using FSO.Server.Database.DA.Relationships;
using FSO.Server.Protocol.Gluon.Model;
using FSO.Server.Servers.Lot;
using FSO.Server.Servers.Lot.Domain;
using FSO.SimAntics;
using FSO.SimAntics.Engine;
using FSO.SimAntics.Engine.TSOTransaction;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Drivers;
using FSO.SimAntics.NetPlay.EODs.Handlers;
using FSO.SimAntics.NetPlay.Model;
using FSO.SimAntics.NetPlay.Model.Commands;
using FSO.SimAntics.Primitives;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    /// <summary>
    /// Regression tests for the SoloOffline audit. They run on a real VM with a %TEMP% database.
    /// </summary>
    [Collection("HeadlessVM")]
    [Trait("Level", "Headless")]
    public class AuditRegressionTests
    {
        private const uint HUMAN = HeadlessVmFixture.HUMAN_VISITOR_ID;
        private const uint OWNER = HeadlessVmFixture.OWNER_ID;
        private const uint GUID_EASEL = 0x9FB223CE;
        private const uint GUID_FRIDGE = 0x675C18AF;
        private const uint GUID_MAZE = 0x6A245660;

        private readonly HeadlessVmFixture _fixture;
        private readonly HeadlessVmIntegrationTests _helpers;

        public AuditRegressionTests(HeadlessVmFixture fixture)
        {
            _fixture = fixture;
            fixture.EnsureReady();
            _helpers = new HeadlessVmIntegrationTests(fixture);
        }

        private static FieldInfo Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new MissingFieldException(target.GetType().Name, name);
        internal static T Get<T>(object target, string name) => (T)Field(target, name).GetValue(target);
        private static void Set(object target, string name, object value) => Field(target, name).SetValue(target, value);

        private static List<VMQueuedAction> BusyActions(VMAvatar avatar) => avatar.Thread.Queue
            .Where(q => q != null && q.Mode != VMQueueMode.Idle && q.Priority > (short)VMQueuePriority.Idle).ToList();

        private static bool IsNpcAvatar(VMAvatar avatar) =>
            avatar.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc);

        private static VMNetAvatarPersistState HumanState(TestSqliteDbHelper db, uint id)
        {
            using var da = db.DaFactory.Get();
            var avatar = da.Avatars.Get(id);
            return HeadlessVmFixture.BuildAvatarState(avatar, da.Users.GetById(avatar.user_id), [], [], [], []);
        }

        private static VMEntity Place(VM vm, uint guid)
        {
            var created = vm.Context.CreateObjectInstance(guid, LotTilePos.FromBigTile(32, 32, 1), Direction.NORTH);
            Assert.NotNull(created);
            vm.Context.Architecture.SignalAllDirty();
            for (int t = 0; t < 30; t++) vm.Tick();
            return created.BaseObject.MultitileGroup?.GetInteractionGroupLeader(created.BaseObject) ?? created.BaseObject;
        }

        /// <summary>A LotContainer with only the members its save and NPC paths need: no sessions, no disk.</summary>
        private static LotContainer CreateContainer(VM vm, TestSqliteDbHelper db, LotNpcManager npcManager, bool jobLot)
        {
            var container = (LotContainer)RuntimeHelpers.GetUninitializedObject(typeof(LotContainer));
            Set(container, "DAFactory", db.DaFactory);
            Set(container, "Host", new StubLotHost());
            Set(container, "Context", new LotContext { DbId = HeadlessVmFixture.LOT_ID });
            Set(container, "NpcManager", npcManager);
            Set(container, "RelationshipsToSave", new List<DbRelationship>());
            Set(container, "JobLot", jobLot);
            Set(container, "Lot", vm);
            Set(container, "ClientCount", 1);
            return container;
        }

        private static LotNpcManager LoadNightclub(TestSqliteDbHelper db, Queue<Action> actions, out VM vm, out VMAvatar human, out VMAvatar partner)
        {
            HeadlessVmIntegrationTests.SeedTempNpcPool(db);
            VM.UseWorld = false;
            vm = new VM(new VMContext(null), new VMServerDriver(new VMTSOGlobalLinkStub()) { TicksPerPacket = 1 }, new VMNullHeadlineProvider());
            vm.Init();
            vm.SendCommand(new VMBlueprintRestoreCmd
            {
                JobLevel = 0,
                XMLData = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Content", "Blueprints", "nightclub00_01.xml")),
                FloorClipX = 8, FloorClipY = 8, FloorClipWidth = 48, FloorClipHeight = 48,
                OffsetX = 7, OffsetY = 14, TargetSize = 77
            });
            vm.Tick();
            vm.TSOState.Name = "{job:2:0}";
            vm.TSOState.PropertyCategory = (byte)LotCategory.money;
            vm.TSOState.Flags |= VMTSOLotStateFlags.SoloOffline;
            vm.MyUID = uint.MaxValue - 1;
            for (int t = 0; t < 20; t++) vm.Tick();

            var state = HumanState(db, HUMAN);
            state.OnlineJobID = NightclubBotHelper.JOB_ID_NIGHTCLUB_DJ;
            state.OnlineJobInfo ??= new Dictionary<short, VMTSOJobInfo>();
            state.OnlineJobInfo[NightclubBotHelper.JOB_ID_NIGHTCLUB_DJ] = new VMTSOJobInfo { StatusFlags = 1 };
            vm.ForwardCommand(new VMNetSimJoinCmd { ActorUID = HUMAN, AvatarState = state });
            for (int t = 0; t < 30; t++) vm.Tick();
            human = vm.GetAvatarByPersist(HUMAN);
            Assert.NotNull(human);

            var config = new LotServerConfiguration
            {
                Archive = new ArchiveConfiguration
                {
                    Flags = ArchiveConfigFlags.Offline | ArchiveConfigFlags.SoloOffline,
                    SoloOffline = new SoloOfflineConfig { Enabled = true, EnableNpcNeighbors = true, EnableCoopBots = true }
                }
            };
            var lotPersist = new DbLot { lot_id = 0x221, shard_id = 1, location = 0x221, category = LotCategory.money, name = "{job:2:0}", admit_mode = 4 };
            var context = new LotContext { Id = 0x221, DbId = 0x221, ShardId = 1, Action = ClaimAction.LOT_HOST };
            var npcManager = new LotNpcManager(db.DaFactory, new StubLotHost(), config, context, lotPersist,
                isJobLot: true, isTransientLot: false, isUnownedLot: false,
                HeadlessVmFixture.BuildAvatarState, (_, _) => { }, action => actions.Enqueue(action));

            partner = null;
            for (int t = 0; t < 300 && partner == null; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                partner = vm.Context.ObjectQueries.AvatarsByPersist.Values.FirstOrDefault(IsNpcAvatar);
            }
            Assert.NotNull(partner);
            return npcManager;
        }

        /// <summary>Makes the coordinator see the bot as standing still for 15 s on its way to the station, as when something blocks it.</summary>
        private static void StallRoute(CoopBotCoordinator coordinator, uint botId)
        {
            var claims = Get<System.Collections.IDictionary>(coordinator, "_enRouteClaims");
            if (!claims.Contains(botId)) return;
            object claim = claims[botId];
            Set(claim, "LastMovedTick", Get<long>(claim, "LastMovedTick") - CoopBotCoordinator.ROUTE_STALL_NO_MOVE_TICKS);
            claims[botId] = claim;
        }

        [Fact]
        public void Headless_NpcManagerException_DoesNotReachTheLotThread_AndDisablesNpcs()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            _helpers.LoadEmptyLotVm(out var vm, LotCategory.residence);

            // A manager without any of its fields: every call into it throws.
            var broken = (LotNpcManager)RuntimeHelpers.GetUninitializedObject(typeof(LotNpcManager));
            Assert.ThrowsAny<Exception>(() => broken.Tick(vm, 1, false, 1));
            var container = CreateContainer(vm, db, broken, jobLot: false);
            var tick = typeof(LotContainer).GetMethod("TickNpcManager", BindingFlags.Instance | BindingFlags.NonPublic).CreateDelegate<Action<int>>(container);

            for (int i = 0; i < 4; i++) tick(1);
            Assert.False(Get<bool>(container, "_npcManagerDisabled"));

            // One good tick forgives isolated failures.
            Set(container, "NpcManager", HeadlessVmFixture.CreateNpcManager(db, lotPersist, new Queue<Action>()));
            tick(1);
            Assert.Equal(0, Get<int>(container, "_npcManagerFailures"));

            // Five in a row switch the NPCs off, and the lot is still able to run.
            Set(container, "NpcManager", broken);
            for (int i = 0; i < 20; i++) { vm.Tick(); tick(1); }
            Assert.True(Get<bool>(container, "_npcManagerDisabled"));
            Assert.Equal(5, Get<int>(container, "_npcManagerFailures"));
        }

        [Fact]
        public void Headless_NightclubPartner_IsNeverWrittenToTheDatabase()
        {
            using var db = _fixture.CreateSeededLotDb(out _);
            var npcManager = LoadNightclub(db, new Queue<Action>(), out var vm, out _, out var partner);
            var container = CreateContainer(vm, db, npcManager, jobLot: true);

            // Periodic autosave, then the save made while an avatar is leaving.
            container.SaveAvatars(vm.Context.ObjectQueries.Avatars.Cast<VMAvatar>(), false);
            container.SaveAvatars(new[] { partner }, true);

            using var da = db.DaFactory.Get();
            Assert.Equal(0, da.Avatars.Get(partner.PersistID).current_job);
            Assert.Empty(da.Avatars.GetJobLevels(partner.PersistID));
            // The player's own job is still saved.
            Assert.Equal((int)NightclubBotHelper.JOB_ID_NIGHTCLUB_DJ, (int)da.Avatars.Get(HUMAN).current_job);
            Assert.NotEmpty(da.Avatars.GetJobLevels(HUMAN));
        }

        [Fact]
        public void Headless_ReturningAsAResident_IsNotTreatedAsNpc()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            _fixture.LoadFreshTempLotVm(out var vm, out _);
            HeadlessVmFixture.JoinHumanVisitor(vm, db);
            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions);

            for (int t = 0; t < 900 && vm.GetAvatarByPersist(OWNER) == null; t++)
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 200);
            Assert.True(npcManager.IsNpc(OWNER));
            Assert.True(npcManager.TryGetResidentOutfitSnapshot(OWNER, out _));

            // The player leaves, and so does the NPC owner while the lot is still in its 20 s grace period.
            vm.ForwardCommand(new VMNetSimLeaveCmd { ActorUID = HUMAN });
            npcManager.OnHumanCountChanged(vm, 0);
            for (int t = 0; t < 590 && vm.GetAvatarByPersist(OWNER) != null; t++)
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1, clientCount: 0);
            Assert.Null(vm.GetAvatarByPersist(OWNER));

            // The player comes back as that owner.
            npcManager.OnHumanCountChanged(vm, 1, OWNER);
            vm.ForwardCommand(new VMNetSimJoinCmd { ActorUID = OWNER, AvatarState = HumanState(db, OWNER) });
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 300);

            var human = vm.GetAvatarByPersist(OWNER);
            Assert.NotNull(human);
            Assert.False(npcManager.IsNpc(OWNER));
            Assert.False(npcManager.TryGetResidentOutfitSnapshot(OWNER, out _));
            Assert.Equal(OWNER, Get<uint>(npcManager, "_humanAvatarId"));

            // Their dialogs wait for them.
            human.Thread.BlockingState = new VMDialogResult { HasDisplayed = true };
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 120);
            Assert.False(human.Thread.BlockingState is VMDialogResult { Responded: true });

            npcManager.DespawnAllForShutdown(vm);
        }

        [Fact]
        public void Headless_PlayerFreeWill_OnlyAdoptsTheExactOrderItSent()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            _helpers.LoadEmptyLotVm(out var vm, LotCategory.residence);
            HeadlessVmFixture.JoinHumanVisitor(vm, db);
            for (int t = 0; t < 40; t++) vm.Tick();
            var human = vm.GetAvatarByPersist(HUMAN);
            var easel = Place(vm, GUID_EASEL);

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, maxCommunityNpcs: 0, maxResidentialNpcs: 0, playerFreeWill: true);
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 5);

            Assert.True(HeadlessVmIntegrationTests.DispatchFirstValidStationJoin(vm, human, easel, out string diag), diag);
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 2);
            var manual = Assert.Single(BusyActions(human));
            Assert.Equal(0, Get<ushort>(npcManager, "_activeFreeWillActionUid"));

            // Free will is still waiting for an order the VM rejected, on the same object the player is now using.
            ushort AdoptedWhenWaitingFor(int interaction, short param0)
            {
                Set(npcManager, "_activeFreeWillActionUid", (ushort)0);
                Set(npcManager, "_pendingFreeWillCalleeId", manual.Callee.ObjectID);
                Set(npcManager, "_pendingFreeWillLeaderId", manual.Callee.ObjectID);
                Set(npcManager, "_pendingFreeWillInteraction", interaction);
                Set(npcManager, "_pendingFreeWillParam0", param0);
                Set(npcManager, "_pendingFreeWillUntilSimTick", Get<long>(npcManager, "_simTicksElapsed") + 45);
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                Assert.Same(manual, Assert.Single(BusyActions(human)));
                return Get<ushort>(npcManager, "_activeFreeWillActionUid");
            }

            short manualParam0 = manual.Args?[0] ?? 0;
            Assert.Equal(0, AdoptedWhenWaitingFor(manual.InteractionNumber + 1, manualParam0));
            Assert.Equal(0, AdoptedWhenWaitingFor(manual.InteractionNumber, (short)(manualParam0 + 1)));
            Assert.Equal(manual.UID, AdoptedWhenWaitingFor(manual.InteractionNumber, manualParam0));

            npcManager.DespawnAllForShutdown(vm);
        }

        [Fact]
        public void Headless_PlayerFreeWill_CooksAtTheRealFridge_AndTracksItsOwnOrder()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            _helpers.LoadEmptyLotVm(out var vm, LotCategory.residence);
            // Fridges are for roommates, so the player is the owner here.
            var ownerState = HumanState(db, OWNER);
            ownerState.Permissions = VMTSOAvatarPermissions.Owner;
            vm.ForwardCommand(new VMNetSimJoinCmd { ActorUID = OWNER, AvatarState = ownerState });
            for (int t = 0; t < 50; t++) vm.Tick();
            var human = vm.GetAvatarByPersist(OWNER);
            Place(vm, GUID_FRIDGE);
            human.SetMotiveData(VMMotive.Hunger, -60);

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, maxCommunityNpcs: 0, maxResidentialNpcs: 0, playerFreeWill: true);
            Set(npcManager, "_lastPlayerFreeWillDecisionSimTick", -10000L);

            VMQueuedAction cooking = null;
            for (int t = 0; t < 1500 && cooking == null; t++)
            {
                // Skip the 4 real seconds of idling; the simulated ones still have to pass.
                if (Get<long>(npcManager, "_humanIdleSinceRealTs") > 1) Set(npcManager, "_humanIdleSinceRealTs", 1L);
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                cooking = BusyActions(human).FirstOrDefault(a => NpcAutonomyBrain.IsCookingOrFoodObject(a.Callee));
            }

            Assert.True(cooking != null, "A hungry Sim with free will never used the fridge.");
            Assert.Equal(cooking.UID, Get<ushort>(npcManager, "_activeFreeWillActionUid"));

            npcManager.DespawnAllForShutdown(vm);
        }

        [Fact]
        public void Headless_CoopBotThatCannotReachItsStation_IsReplaced()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            HeadlessVmIntegrationTests.SeedTempNpcPool(db);
            _helpers.LoadEmptyLotVm(out var vm, LotCategory.skills);
            HeadlessVmFixture.JoinHumanVisitor(vm, db);
            for (int t = 0; t < 60; t++) vm.Tick();
            var human = vm.GetAvatarByPersist(HUMAN);
            human.SetPersonData(VMPersonDataVariable.LogicSkill, 300);
            human.SetPersonData(VMPersonDataVariable.CharismaSkill, 300);
            var maze = Place(vm, GUID_MAZE);
            Assert.True(HeadlessVmIntegrationTests.DispatchFirstValidStationJoin(vm, human, maze, out string diag), diag);

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, maxCommunityNpcs: 0, maxResidentialNpcs: 0);
            var coordinator = Get<CoopBotCoordinator>(npcManager, "_coopCoordinator");
            var assigned = Get<HashSet<uint>>(coordinator, "_assignedBots");

            uint stuckId = 0;
            VMEODTwoPersonJobObjectMazePlugin plugin = null;
            for (int t = 0; t < 3000; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                if (stuckId == 0 && assigned.Count > 0)
                {
                    stuckId = assigned.First();
                    // Far enough not to arrive before it gets stuck.
                    Assert.Equal(VMPlacementError.Success, vm.GetAvatarByPersist(stuckId)
                        .SetPosition(LotTilePos.FromBigTile(20, 20, 1), Direction.NORTH, vm.Context).Status);
                }
                StallRoute(coordinator, stuckId);

                plugin ??= vm.EODHost?.GetFirstHandler<VMEODTwoPersonJobObjectMazePlugin>();
                if (plugin?.CurrentState == VMEODTwoPersonJobObjectMazePluginStates.Solving) break;
            }

            Assert.NotEqual(0u, stuckId);
            Assert.NotNull(plugin);
            Assert.True(plugin.CurrentState == VMEODTwoPersonJobObjectMazePluginStates.Solving, "The stuck bot was never replaced, so the game never started.");
            Assert.DoesNotContain(stuckId, assigned);

            npcManager.DespawnAllForShutdown(vm);
        }

        [Fact]
        public void Headless_NightclubPartnerThatCannotReachItsStation_WaitsBetweenAttempts()
        {
            using var db = _fixture.CreateSeededLotDb(out _);
            var actions = new Queue<Action>();
            var npcManager = LoadNightclub(db, actions, out var vm, out var human, out var partner);
            var djStation = vm.Entities.OfType<VMGameObject>().First(e => !e.Dead && e.Position != LotTilePos.OUT_OF_WORLD
                && (e.MasterDefinition ?? e.Object?.OBJ)?.GUID == CoopBotCoordinator.GUID_NC_DJ_STATION);
            var djLeader = djStation.MultitileGroup?.GetInteractionGroupLeader(djStation) ?? djStation;
            Assert.True(HeadlessVmIntegrationTests.DispatchFirstValidStationJoin(vm, human, djLeader, out string diag), diag);

            var coordinator = Get<CoopBotCoordinator>(npcManager, "_coopCoordinator");
            var attemptTicks = new List<int>();
            var seen = new HashSet<ushort>();
            for (int t = 0; t < 2500 && (attemptTicks.Count == 0 || t - attemptTicks[0] < 800); t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                StallRoute(coordinator, partner.PersistID);
                foreach (var action in BusyActions(partner))
                {
                    uint guid = ((action.Callee as VMGameObject)?.MasterDefinition ?? action.Callee?.Object?.OBJ)?.GUID ?? 0;
                    if ((guid == CoopBotCoordinator.GUID_NC_DANCE_RETRO || guid == CoopBotCoordinator.GUID_NC_DANCE_MODERN) && seen.Add(action.UID))
                        attemptTicks.Add(t);
                }
            }

            // Three attempts, then a 900 tick rest. It used to start over forever because each stall reset the count.
            Assert.True(attemptTicks.Count == 3, $"Attempts at ticks: {string.Join(", ", attemptTicks)}");
            // The shift keeps its only partner.
            Assert.True(npcManager.IsNpc(partner.PersistID));
            Assert.Single(vm.Context.ObjectQueries.AvatarsByPersist.Values, IsNpcAvatar);

            npcManager.DespawnAllForShutdown(vm);
        }
    }
}
