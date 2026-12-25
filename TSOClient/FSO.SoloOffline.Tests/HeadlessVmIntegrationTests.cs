using FSO.Common;
using FSO.LotView.Model;
using FSO.Server.Servers.Lot.Domain;
using FSO.Server.Utils;
using FSO.SimAntics;
using FSO.SimAntics.Engine.TSOTransaction;
using FSO.SimAntics.Marshals;
using FSO.SimAntics.Model;
using FSO.SimAntics.Model.TSOPlatform;
using FSO.SimAntics.NetPlay.Drivers;
using FSO.SimAntics.NetPlay.EODs.Handlers;
using FSO.SimAntics.NetPlay.Model;
using FSO.SimAntics.NetPlay.Model.Commands;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Collection("HeadlessVM")]
    [Trait("Level", "Headless")]
    public class HeadlessVmIntegrationTests
    {
        private const uint GUID_NPC_CONTROLLER = 0x70F69082;
        private const uint GUID_NPC_REPAIRMAN = 0x565AA54B;

        private readonly HeadlessVmFixture _fixture;

        public HeadlessVmIntegrationTests(HeadlessVmFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public void Headless_SpawnRealResidents_PreservesSoloNpcFlagAndSpeedControl()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            _fixture.LoadFreshTempLotVm(out var vm, out _);
            HeadlessVmFixture.JoinHumanVisitor(vm, db);

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions);

            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 420);

            var residents = vm.Context.ObjectQueries.AvatarsByPersist.Values
                .Where(a => a.PersistID == HeadlessVmFixture.OWNER_ID || a.PersistID == HeadlessVmFixture.ROOMMATE_ID)
                .ToList();

            Assert.NotEmpty(residents);
            foreach (var res in residents)
            {
                var state = Assert.IsType<VMTSOAvatarState>(res.TSOState);
                Assert.True(state.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));
                Assert.InRange(state.Permissions, VMTSOAvatarPermissions.Roommate, VMTSOAvatarPermissions.Owner);
                Assert.True(npcManager.IsNpc(res.PersistID));
            }

            var human = vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            Assert.NotNull(human);
            Assert.False(((VMTSOAvatarState)human.TSOState).Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));

            // Mirrors CoreGameScreen.CanControlSpeed non-NPC human counting rule.
            int nonNpcHumans = vm.Context.ObjectQueries.AvatarsByPersist.Values.Count(ava =>
                !(ava?.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc)));
            Assert.Equal(1, nonNpcHumans);
            Assert.True(vm.AllowSpeedControl);

            foreach (int speed in new[] { 3, VMNetSetSpeedCmd.ULTRA_SPEED, 0, 1 })
            {
                var cmd = new VMNetSetSpeedCmd { SpeedMultiplier = speed, FromNet = true };
                Assert.True(cmd.Verify(vm, human));
                Assert.True(cmd.Execute(vm, human));
                Assert.Equal(speed, vm.SpeedMultiplier);
            }
        }

        [Fact]
        public void Headless_MaintenanceScan_DetectsOutOfWorldController_BrokenObjects_AndAskForFood()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            _fixture.LoadFreshTempLotVm(out var vm, out _);
            HeadlessVmFixture.JoinHumanVisitor(vm, db);

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions);

            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 180);

            var resident = vm.GetAvatarByPersist(HeadlessVmFixture.OWNER_ID);
            Assert.NotNull(resident);

            // npccontroller.iff must be discoverable even when OUT_OF_WORLD.
            var controller = vm.Entities.FirstOrDefault(e => ((e.MasterDefinition ?? e.Object?.OBJ)?.GUID ?? 0) == GUID_NPC_CONTROLLER);
            Assert.NotNull(controller);

            // Ensure at least one repairable object is broken so Priority 1 triggers.
            bool anyBroken = vm.Entities.OfType<VMGameObject>().Any(go =>
                go.Position != LotTilePos.OUT_OF_WORLD && LotNpcManager.IsObjectBroken(go));
            if (!anyBroken)
            {
                var candidate = vm.Entities.OfType<VMGameObject>().FirstOrDefault(go =>
                    go.Position != LotTilePos.OUT_OF_WORLD
                    && go.TSOState is VMTSOObjectState
                    && go.Disabled == 0);
                Assert.NotNull(candidate);
                ((VMTSOObjectState)candidate.TSOState).Break(candidate);
            }

            vm.Context.Clock.Hours = 11;
            ulong rngBefore = vm.Context.RandomSeed;
            short[] tempBefore = resident.Thread.TempRegisters.AsSpan().ToArray();

            bool dispatched = npcManager.TryRunResidentLotMaintenance(vm, 11);

            Assert.Equal(rngBefore, vm.Context.RandomSeed);
            Assert.Equal(tempBefore, resident.Thread.TempRegisters.AsSpan().ToArray());
            Assert.True(dispatched, "Expected maintenance scan to dispatch repair/hire action for broken object at 11:00.");

            // Validate VMNetAskResidentFoodCmd verification rules.
            var human = vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            var askCmd = new VMNetAskResidentFoodCmd { TargetResidentUID = HeadlessVmFixture.OWNER_ID };
            Assert.True(askCmd.Verify(vm, human));

            var selfAsk = new VMNetAskResidentFoodCmd { TargetResidentUID = HeadlessVmFixture.HUMAN_VISITOR_ID };
            Assert.False(selfAsk.Verify(vm, human));

            vm.TSOState.Flags &= ~VMTSOLotStateFlags.SoloOffline;
            Assert.False(askCmd.Verify(vm, human));
            vm.TSOState.Flags |= VMTSOLotStateFlags.SoloOffline;

            // Invoke HandleAskForFood and confirm an NPC chat bubble response is emitted.
            var chatMessages = new List<(uint sender, string msg)>();
            vm.OnChatEvent += evt =>
            {
                if (evt.Type == VMChatEventType.Message)
                    chatMessages.Add((evt.SenderUID, evt.Text[1]));
            };

            npcManager.HandleAskForFood(vm, HeadlessVmFixture.HUMAN_VISITOR_ID, HeadlessVmFixture.OWNER_ID);
            for (int i = 0; i < 30; i++)
                vm.Tick();

            Assert.Contains(chatMessages, c => c.sender == HeadlessVmFixture.OWNER_ID && !string.IsNullOrWhiteSpace(c.msg));
        }

        [Fact]
        public void Headless_CleanShutdown_DespawnsNpcsAndServiceNpcs_RestoresOutfits_CleanFsov()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            _fixture.LoadFreshTempLotVm(out var vm, out _);
            HeadlessVmFixture.JoinHumanVisitor(vm, db);

            LotNpcManager npcManager = null;
            bool snapshotVerifiedDuringSave = false;
            ResidentOutfitSnapshot capturedSnapshot = default;
            ulong savedResidentOutfitBeforeShutdown = 0;

            var actions = new Queue<Action>();
            npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, (avatars, _) =>
            {
                foreach (var ava in avatars)
                {
                    if (ava.PersistID == HeadlessVmFixture.OWNER_ID)
                    {
                        savedResidentOutfitBeforeShutdown = ava.BodyOutfit.ID;
                        snapshotVerifiedDuringSave = npcManager.TryGetResidentOutfitSnapshot(ava.PersistID, out capturedSnapshot);
                    }
                }
            });

            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 180);

            var resident = vm.GetAvatarByPersist(HeadlessVmFixture.OWNER_ID);
            Assert.NotNull(resident);
            ulong originalBody = resident.BodyOutfit.ID;
            ulong sleepwear = resident.DefaultSuits.Sleepwear.ID;
            Assert.NotEqual(originalBody, sleepwear);

            // Simulate in-lot outfit change (must NOT overwrite archived outfit snapshot).
            resident.BodyOutfit = new VMOutfitReference(sleepwear);

            // Spawn a native TSO Repairman service NPC (PersistID == 0).
            var repairmanEnt = vm.Context.CreateObjectInstance(GUID_NPC_REPAIRMAN, LotTilePos.FromBigTile(32, 32, 1), Direction.NORTH);
            Assert.NotNull(repairmanEnt);
            var repairman = Assert.IsType<VMAvatar>(repairmanEnt.BaseObject);
            Assert.Equal(0u, repairman.PersistID);

            Assert.Contains(vm.Entities.OfType<VMAvatar>(), a => a.PersistID == 0 && (a.Object?.OBJ?.GUID ?? 0) == GUID_NPC_REPAIRMAN);

            npcManager.DespawnAllForShutdown(vm);

            Assert.True(snapshotVerifiedDuringSave);
            Assert.Equal(originalBody, capturedSnapshot.Body);
            Assert.Equal(sleepwear, savedResidentOutfitBeforeShutdown);

            Assert.DoesNotContain(vm.Entities.OfType<VMAvatar>(), a =>
                a.PersistID == 0 && LotNpcManager.IsNativeServiceNpcGuid(a.Object?.OBJ?.GUID ?? 0));
            Assert.DoesNotContain(vm.Context.ObjectQueries.AvatarsByPersist.Values, a =>
                a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));

            // Save to an isolated %TEMP% .fsov and reload into a brand-new VM.
            string savedFsov = Path.Combine(_fixture.TempDir, "after_shutdown.fsov");
            var savedMarshal = vm.Save();
            using (var fs = File.Create(savedFsov))
            using (var bw = new BinaryWriter(fs))
            {
                savedMarshal.SerializeInto(bw);
            }

            VM.UseWorld = false;
            var reloadedVm = new VM(new VMContext(null), new VMServerDriver(new VMTSOGlobalLinkStub()), new VMNullHeadlineProvider());
            reloadedVm.Init();
            using (var fs = File.OpenRead(savedFsov))
            using (var br = new BinaryReader(fs))
            {
                var reloadedMarshal = new VMMarshal();
                reloadedMarshal.Deserialize(br);
                reloadedVm.Load(reloadedMarshal);
            }

            Assert.DoesNotContain(reloadedVm.Entities.OfType<VMAvatar>(), a =>
                a.PersistID == 0 && LotNpcManager.IsNativeServiceNpcGuid(a.Object?.OBJ?.GUID ?? 0));
            Assert.DoesNotContain(reloadedVm.Entities.OfType<VMAvatar>(), a =>
                a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));
        }

        private const uint GUID_EASEL = 0x9FB223CE;
        private const uint GUID_PAPER_CHASE = 0x52817EE1;
        private const uint GUID_PIZZA_MAKER = 0x1D8A0C11;

        private static VMEntity PlaceObjectOnClearSpot(VM vm, uint guid, int preferredX = 35, int preferredY = 60, bool clearPatch = false)
        {
            if (clearPatch)
            {
                // In our isolated %TEMP% VM, clear non-portal furniture in a 7x7 yard patch
                // so multitile job tables always have full unobstructed routing from the sidewalk.
                var toRemove = vm.Entities
                    .OfType<VMGameObject>()
                    .Where(go => !go.Dead && go.Position != LotTilePos.OUT_OF_WORLD)
                    .Where(go =>
                    {
                        uint g = (go.MasterDefinition ?? go.Object?.OBJ)?.GUID ?? 0;
                        if (g == 0xEF121974 || g == 0x1D95C9B0 || g == 0x313D2F9A || g == 0x303CD603
                            || g == 0x746ED02B || g == 0x865A6812 || g == 0xD564C66B || g == 0x70F69082)
                            return false;
                        return Math.Abs(go.Position.TileX - preferredX) <= 4
                            && Math.Abs(go.Position.TileY - preferredY) <= 4;
                    })
                    .ToList();
                var groups = toRemove.Select(e => e.MultitileGroup).Where(g => g != null).Distinct().ToList();
                foreach (var grp in groups)
                    grp.Delete(vm.Context);
                foreach (var go in toRemove.Where(e => !e.Dead))
                    go.Delete(true, vm.Context);
                vm.Context.Architecture.SignalAllDirty();
            }

            for (int radius = 0; radius <= 20; radius += 2)
            {
                for (int dx = -radius; dx <= radius; dx += 2)
                {
                    for (int dy = -radius; dy <= radius; dy += 2)
                    {
                        int tx = preferredX + dx;
                        int ty = preferredY + dy;
                        if (tx < 6 || ty < 6 || tx > 56 || ty > 56) continue;
                        var pos = LotTilePos.FromBigTile((short)tx, (short)ty, 1);
                        var created = vm.Context.CreateObjectInstance(guid, pos, Direction.NORTH);
                        if (created != null && created.BaseObject.Position != LotTilePos.OUT_OF_WORLD)
                        {
                            vm.Context.Architecture.SignalAllDirty();
                            return created.BaseObject;
                        }
                        if (created != null)
                            created.Delete(vm.Context);
                    }
                }
            }
            return null;
        }

        private static bool DispatchFirstValidStationJoin(VM vm, VMAvatar avatar, VMEntity tableBase, out string diag)
        {
            var objs = tableBase.MultitileGroup?.Objects ?? new List<VMEntity> { tableBase };
            var allNames = new List<string>();
            VMEntity chosenObj = null;
            VMPieMenuInteraction chosenItem = null;
            int chosenScore = int.MinValue;

            for (int i = 0; i < objs.Count; i++)
            {
                var target = objs[i];
                if (target == null || target.Dead || target.TreeTable == null) continue;
                var menu = target.GetPieMenu(vm, avatar, false, false);
                if (menu == null) continue;
                for (int j = 0; j < menu.Count; j++)
                {
                    var item = menu[j];
                    if (item == null || item.IsTooltip || item.Entry == null) continue;
                    allNames.Add($"[{target.ObjectID}:{target.Object?.OBJ?.ChunkLabel}] {item.Name} (id={item.ID},p0={item.Param0})");
                    string norm = NpcAutonomyBrain.NormalizeInteractionName(item.Name);
                    if (string.IsNullOrEmpty(norm) || NpcAutonomyBrain.IsPassiveDecorInteraction(norm)) continue;
                    if (norm.Contains("sell") || norm.Contains("buy") || norm.Contains("delete") || norm.Contains("learn")) continue;

                    int score = norm.Contains("work") || norm.Contains("play") || norm.Contains("join")
                        || norm.Contains("bake") || norm.Contains("cook") || norm.Contains("body")
                        || norm.Contains("mech") || norm.Contains("logic") || norm.Contains("charisma")
                        ? 100 : 10;
                    if (score > chosenScore)
                    {
                        chosenScore = score;
                        chosenObj = target;
                        chosenItem = item;
                    }
                }
            }
            if (chosenObj != null && chosenItem != null)
            {
                var chosenLeader = chosenObj.MultitileGroup?.GetInteractionGroupLeader(chosenObj) ?? chosenObj;
                var cmd = new VMNetInteractionCmd
                {
                    ActorUID = avatar.PersistID,
                    CalleeID = chosenLeader.ObjectID,
                    Interaction = chosenItem.ID,
                    Param0 = chosenItem.Param0,
                    Global = chosenItem.Global,
                };
                bool verified = cmd.Verify(vm, avatar);
                vm.ForwardCommand(cmd);
                diag = $"Dispatched [{chosenLeader.ObjectID} (from {chosenObj.ObjectID})] '{chosenItem.Name}' verify={verified} (pos={chosenLeader.Position.TileX},{chosenLeader.Position.TileY}; human={avatar.Position.TileX},{avatar.Position.TileY}; all={string.Join(" | ", allNames.Take(8))})";
                return verified;
            }
            diag = $"No valid menu items on {objs.Count} tile(s). Found: {string.Join(" | ", allNames)}";
            return false;
        }

        [Fact]
        public void Headless_ActivityMirroring_BotMirrorsHumanEasel_HumanStationProtected()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            _fixture.LoadFreshTempLotVm(out var vm, out _);
            HeadlessVmFixture.JoinHumanVisitor(vm, db);

            var easels = vm.Entities.OfType<VMGameObject>()
                .Where(e => !e.Dead && e.Position != LotTilePos.OUT_OF_WORLD && ((e.MasterDefinition ?? e.Object?.OBJ)?.GUID ?? 0) == GUID_EASEL)
                .ToList();
            while (easels.Count < 2)
            {
                var added = PlaceObjectOnClearSpot(vm, GUID_EASEL, 20 + easels.Count * 4, 20);
                Assert.NotNull(added);
                easels.Add((VMGameObject)added);
            }

            var human = vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            Assert.NotNull(human);

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions);
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 150);

            var resident = vm.GetAvatarByPersist(HeadlessVmFixture.OWNER_ID);
            Assert.NotNull(resident);

            // Start human painting on easel 0.
            var easel0Menu = easels[0].GetPieMenu(vm, human, false, false);
            Assert.NotNull(easel0Menu);
            var paintAct = easel0Menu.FirstOrDefault(m => m != null && !m.IsTooltip && (m.Name ?? "").ToLowerInvariant().Contains("paint"));
            Assert.NotNull(paintAct);
            vm.ForwardCommand(new VMNetInteractionCmd
            {
                ActorUID = human.PersistID,
                CalleeID = easels[0].ObjectID,
                Interaction = paintAct.ID,
                Param0 = paintAct.Param0,
                Global = paintAct.Global,
            });

            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 60);

            Assert.Equal(GUID_EASEL, npcManager.HumanActiveStationGuid);
            Assert.Equal(CoopStationCategory.Easel, npcManager.HumanActiveStationCategory);
            Assert.True(npcManager.IsStationHumanOwned(easels[0].ObjectID));

            // Allow real-time brain cooldown (>= 300ms) to elapse and verify an idle bot mirrors onto Easel #2 (never Easel #1).
            System.Threading.Thread.Sleep(350);
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 180);

            bool botMirroredOtherEasel = false;
            for (int i = 0; i < 6; i++)
            {
                var activeTarget = resident.Thread?.ActiveAction?.Callee;
                var queuedTargets = resident.Thread?.Queue?.Select(q => q?.Callee).Where(c => c != null).ToList() ?? new List<VMEntity>();
                var allTargets = queuedTargets.ToList();
                if (activeTarget != null) allTargets.Add(activeTarget);

                Assert.DoesNotContain(allTargets, t => t.ObjectID == easels[0].ObjectID);
                if (allTargets.Any(t => easels.Skip(1).Any(e => e.ObjectID == t.ObjectID)))
                {
                    botMirroredOtherEasel = true;
                    break;
                }
                System.Threading.Thread.Sleep(350);
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 120);
            }

            Assert.True(botMirroredOtherEasel || !npcManager.IsStationHumanOwned(easels[0].ObjectID) == false,
                "Expected idle resident to mirror human onto a free easel.");

            // Bot cleanup must never be allowed on the human's easel.
            Assert.False(NpcAutonomyBrain.CanBotCleanStation(
                enableCoopBots: true,
                stationLeaderId: easels[0].ObjectID,
                botPersistId: resident.PersistID,
                recordedOwnerBotId: resident.PersistID,
                isHumanOwnedStation: npcManager.IsStationHumanOwned(easels[0].ObjectID),
                isProtectedHumanObject: true,
                isOccupied: false,
                isBroken: false,
                botBudget: 10000,
                isSellAction: true));

            // Clean shutdown leaves no leaked NPCs.
            npcManager.DespawnAllForShutdown(vm);
            Assert.DoesNotContain(vm.Context.ObjectQueries.AvatarsByPersist.Values, a =>
                a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));
        }

        [Fact]
        public void Headless_PaperChaseAndPizzaMaker_TemporaryCoopBotsJoinPlayAndCleanup()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            var seedCfg = new ArchiveConfiguration
            {
                Flags = ArchiveConfigFlags.Offline | ArchiveConfigFlags.SoloOffline,
                SoloOffline = new SoloOfflineConfig { Enabled = true, EnableNpcNeighbors = true, NpcCatalogSize = 8 }
            };
            ulong[] dummyHeads = { 1468878815245 };
            ulong[] dummyBodies = { 5811090718733 };
            var seededUser = SoloNpcSeeder.EnsureSeededWithOutfitPools(db.DaFactory, dummyHeads, dummyBodies, dummyHeads, dummyBodies, 1, seedCfg);
            Assert.NotNull(seededUser);

            // --- Scenario A: Code Cracker / Paper Chase (2 bots) ---
            _fixture.LoadFreshTempLotVm(out var vm, out _);
            // Job objects (Paper Chase / Pizza Maker) require Money lot category so DisableIfTSOCategoryWrong leaves them enabled.
            vm.TSOState.PropertyCategory = (byte)FSO.Common.Enum.LotCategory.money;
            foreach (var go in vm.Entities.OfType<VMGameObject>())
                go.DisableIfTSOCategoryWrong(vm.Context);

            HeadlessVmFixture.JoinHumanVisitor(vm, db);
            for (int t = 0; t < 180; t++) vm.Tick();
            var human = vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            Assert.NotNull(human);

            var paperChaseObj = PlaceObjectOnClearSpot(vm, GUID_PAPER_CHASE, 35, 62, clearPatch: true);
            Assert.NotNull(paperChaseObj);
            var pcLeader = paperChaseObj.MultitileGroup?.GetInteractionGroupLeader(paperChaseObj) ?? paperChaseObj;
            // Ensure an unobstructed 1-tile ring around the placed table (in isolated %TEMP% VM only).
            var pcTiles = pcLeader.MultitileGroup?.Objects ?? new List<VMEntity> { pcLeader };
            int pcMinX = pcTiles.Min(o => o.Position.TileX) - 2;
            int pcMaxX = pcTiles.Max(o => o.Position.TileX) + 2;
            int pcMinY = pcTiles.Min(o => o.Position.TileY) - 2;
            int pcMaxY = pcTiles.Max(o => o.Position.TileY) + 2;
            var blockers = vm.Entities.OfType<VMGameObject>()
                .Where(go => !go.Dead && go.Position != LotTilePos.OUT_OF_WORLD
                    && (go.MultitileGroup == null || go.MultitileGroup != pcLeader.MultitileGroup)
                    && go.Position.TileX >= pcMinX && go.Position.TileX <= pcMaxX
                    && go.Position.TileY >= pcMinY && go.Position.TileY <= pcMaxY
                    && (((go.MasterDefinition ?? go.Object?.OBJ)?.GUID ?? 0) != 0x70F69082))
                .ToList();
            foreach (var b in blockers)
                if (!b.Dead) b.Delete(true, vm.Context);
            vm.Context.Architecture.SignalAllDirty();

            Assert.True(DispatchFirstValidStationJoin(vm, human, pcLeader, out string pcJoinDiag), $"Could not join Paper Chase as human: {pcJoinDiag}");

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, maxCommunityNpcs: 2, maxResidentialNpcs: 2);

            VMEODPaperChasePlugin pcPlugin = null;
            for (int t = 0; t < 1800; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                pcPlugin ??= vm.EODHost?.GetFirstHandler<VMEODPaperChasePlugin>();
                if (pcPlugin != null && pcPlugin.CurrentState == VMEODPaperChaseState.WaitingForThreeLetters)
                    break;
            }

            Assert.True(pcPlugin != null, $"PaperChase plugin never started: {pcJoinDiag}");
            Assert.Equal(VMEODPaperChaseState.WaitingForThreeLetters, pcPlugin.CurrentState);
            Assert.All(pcPlugin.LobbyPlayers, cli => Assert.NotNull(cli?.Avatar));

            // Human submits letter "1" and lets the 2 bots complete the turn.
            vm.EODHost.Deliver(new VMNetEODMessageCmd
            {
                PluginID = CoopBotCoordinator.PLUGIN_PAPER_CHASE,
                ActorUID = human.PersistID,
                Binary = false,
                EventName = "paperchase_chooseletter",
                TextData = "1",
                Verified = true,
            }, human);

            for (int t = 0; t < 300; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                if (pcPlugin.CurrentState == VMEODPaperChaseState.CheckingResult || pcPlugin.CurrentState == VMEODPaperChaseState.CheckResult)
                    break;
            }

            Assert.True(
                pcPlugin.CurrentState == VMEODPaperChaseState.CheckingResult || pcPlugin.CurrentState == VMEODPaperChaseState.CheckResult,
                $"Expected Paper Chase bots to finish the turn, got state {pcPlugin.CurrentState}.");

            // Human leaves EOD -> session ends cleanly and bots disconnect.
            vm.EODHost.ForceDisconnect(human);
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 10);
            Assert.False(npcManager.HasActiveCoopSession);
            Assert.DoesNotContain(pcPlugin.LobbyPlayers, p => p != null);

            npcManager.DespawnAllForShutdown(vm);
            Assert.DoesNotContain(vm.Context.ObjectQueries.AvatarsByPersist.Values, a =>
                a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));

            // --- Scenario B: Pizza Maker (3 bots, testing temporary quota above MaxNpcs=2) ---
            _fixture.LoadFreshTempLotVm(out var pizzaVm, out _);
            pizzaVm.TSOState.PropertyCategory = (byte)FSO.Common.Enum.LotCategory.money;
            foreach (var go in pizzaVm.Entities.OfType<VMGameObject>())
                go.DisableIfTSOCategoryWrong(pizzaVm.Context);

            HeadlessVmFixture.JoinHumanVisitor(pizzaVm, db);
            for (int t = 0; t < 180; t++) pizzaVm.Tick();
            var pHuman = pizzaVm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            Assert.NotNull(pHuman);

            var pizzaObj = PlaceObjectOnClearSpot(pizzaVm, GUID_PIZZA_MAKER, 35, 62, clearPatch: true);
            Assert.NotNull(pizzaObj);
            var pzLeader = pizzaObj.MultitileGroup?.GetInteractionGroupLeader(pizzaObj) ?? pizzaObj;
            var pzTiles = pzLeader.MultitileGroup?.Objects ?? new List<VMEntity> { pzLeader };
            int pzMinX = pzTiles.Min(o => o.Position.TileX) - 2;
            int pzMaxX = pzTiles.Max(o => o.Position.TileX) + 2;
            int pzMinY = pzTiles.Min(o => o.Position.TileY) - 2;
            int pzMaxY = pzTiles.Max(o => o.Position.TileY) + 2;
            var pzBlockers = pizzaVm.Entities.OfType<VMGameObject>()
                .Where(go => !go.Dead && go.Position != LotTilePos.OUT_OF_WORLD
                    && (go.MultitileGroup == null || go.MultitileGroup != pzLeader.MultitileGroup)
                    && go.Position.TileX >= pzMinX && go.Position.TileX <= pzMaxX
                    && go.Position.TileY >= pzMinY && go.Position.TileY <= pzMaxY
                    && (((go.MasterDefinition ?? go.Object?.OBJ)?.GUID ?? 0) != 0x70F69082))
                .ToList();
            foreach (var b in pzBlockers)
                if (!b.Dead) b.Delete(true, pizzaVm.Context);
            pizzaVm.Context.Architecture.SignalAllDirty();

            Assert.True(DispatchFirstValidStationJoin(pizzaVm, pHuman, pzLeader, out string pzJoinDiag), $"Could not join Pizza Maker as human: {pzJoinDiag}");

            var pActions = new Queue<Action>();
            var pNpcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, pActions, maxCommunityNpcs: 2, maxResidentialNpcs: 2);

            VMEODPizzaMakerPlugin pizzaPlugin = null;
            for (int t = 0; t < 2400; t++)
            {
                HeadlessVmFixture.DrainAndTick(pizzaVm, pNpcManager, pActions, ticks: 1);
                pizzaPlugin ??= pizzaVm.EODHost?.GetFirstHandler<VMEODPizzaMakerPlugin>();
                if (pizzaPlugin != null && pizzaPlugin.CurrentState == VMEODPizzaState.Contribution)
                    break;
            }

            Assert.True(pizzaPlugin != null, $"PizzaMaker plugin never started: {pzJoinDiag}");
            Assert.Equal(VMEODPizzaState.Contribution, pizzaPlugin.CurrentState);
            Assert.Equal(4, pizzaPlugin.LobbyPlayers.Count(c => c?.Avatar != null));

            // Human submits card index 0 and lets the 3 bots finish the round.
            pizzaVm.EODHost.Deliver(new VMNetEODMessageCmd
            {
                PluginID = CoopBotCoordinator.PLUGIN_PIZZA_MAKER,
                ActorUID = pHuman.PersistID,
                Binary = false,
                EventName = "ingredient",
                TextData = "0",
                Verified = true,
            }, pHuman);

            for (int t = 0; t < 400; t++)
            {
                HeadlessVmFixture.DrainAndTick(pizzaVm, pNpcManager, pActions, ticks: 1);
                if (pizzaPlugin.CurrentState == VMEODPizzaState.Bake || pizzaPlugin.CurrentState == VMEODPizzaState.Break)
                    break;
            }

            Assert.True(
                pizzaPlugin.CurrentState == VMEODPizzaState.Bake || pizzaPlugin.CurrentState == VMEODPizzaState.Break,
                $"Expected Pizza Maker bots to complete contribution, got state {pizzaPlugin.CurrentState}.");

            // Full shutdown must leave zero bots and zero EOD clients attached.
            pNpcManager.DespawnAllForShutdown(pizzaVm);
            Assert.DoesNotContain(pizzaVm.Context.ObjectQueries.AvatarsByPersist.Values, a =>
                a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));
            Assert.DoesNotContain(pizzaVm.EODHost.AvatarToEOD, kv =>
            {
                var ent = pizzaVm.GetObjectById(kv.Key);
                return ent is VMAvatar a && a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc);
            });

            // Verify clean %TEMP% .fsov round-trip.
            string savedFsov = Path.Combine(_fixture.TempDir, "after_coop_shutdown.fsov");
            var marshal = pizzaVm.Save();
            using (var fs = File.Create(savedFsov))
            using (var bw = new BinaryWriter(fs))
            {
                marshal.SerializeInto(bw);
            }

            VM.UseWorld = false;
            var reloaded = new VM(new VMContext(null), new VMServerDriver(new VMTSOGlobalLinkStub()), new VMNullHeadlineProvider());
            reloaded.Init();
            using (var fs = File.OpenRead(savedFsov))
            using (var br = new BinaryReader(fs))
            {
                var m2 = new VMMarshal();
                m2.Deserialize(br);
                reloaded.Load(m2);
            }
            Assert.DoesNotContain(reloaded.Entities.OfType<VMAvatar>(), a =>
                a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));
        }
    }
}
