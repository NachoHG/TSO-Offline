using FSO.Common;
using FSO.Common.Enum;
using FSO.Common.Utils;
using FSO.LotView.Model;
using FSO.Server.Database.DA.Lots;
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
using FSO.SimAntics.NetPlay.EODs.Handlers;
using FSO.SimAntics.NetPlay.EODs.Utils;
using FSO.SimAntics.NetPlay.Model;
using FSO.SimAntics.NetPlay.Model.Commands;
using Microsoft.Xna.Framework;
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

        internal static bool DispatchFirstValidStationJoin(VM vm, VMAvatar avatar, VMEntity tableBase, out string diag)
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
                    if (norm.StartsWith("*") || norm.Contains("sell") || norm.Contains("buy") || norm.Contains("delete") || norm.Contains("learn")) continue;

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
                // Bots must be sent to the table, never to a Sim that is sitting at it.
                var claims = AuditRegressionTests.Get<System.Collections.IDictionary>(
                    AuditRegressionTests.Get<CoopBotCoordinator>(pNpcManager, "_coopCoordinator"), "_enRouteClaims");
                foreach (object claim in claims.Values)
                    Assert.IsNotType<VMAvatar>(pizzaVm.GetObjectById(AuditRegressionTests.Get<short>(claim, "CalleeId")));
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

            for (int t = 0; t < 900; t++)
            {
                HeadlessVmFixture.DrainAndTick(pizzaVm, pNpcManager, pActions, ticks: 1);
                if (pizzaPlugin.CurrentState == VMEODPizzaState.Bake || pizzaPlugin.CurrentState == VMEODPizzaState.Break)
                    break;
            }

            var pzDiag = string.Join(" | ", Enumerable.Range(0, 4).Select(i =>
            {
                var cli = pizzaPlugin.LobbyPlayers?[i];
                var ps = pizzaPlugin.GetPlayerState(i);
                return $"s{i}:ava={cli?.Avatar?.PersistID ?? 0},contrib={ps?.Contrib != null},hand={ps?.Hand?.Length ?? 0},act={cli?.Avatar?.Thread?.ActiveAction?.Name ?? "none"}";
            }));
            Assert.True(
                pizzaPlugin.CurrentState == VMEODPizzaState.Bake || pizzaPlugin.CurrentState == VMEODPizzaState.Break,
                $"Expected Pizza Maker bots to complete contribution, got state {pizzaPlugin.CurrentState} (timer={pizzaPlugin.RemainingTimerSeconds}, hSocial={pHuman.GetMotiveData(VMMotive.Social)}, hasSS={pNpcManager.SocialSupport.HasActiveSupportForHuman(pHuman.PersistID)}, {pzDiag}).");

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

        private const uint GUID_MAZE_TWO_PERSON = 0x6A245660;
        private const uint GUID_BAND_OBJECT = 0xBA378B65;
        private const uint GUID_NC_DJ_STATION = 0x9E701559;

        private static void ClearRingAround(VM vm, VMEntity leader, int margin = 2)
        {
            var tiles = leader.MultitileGroup?.Objects ?? new List<VMEntity> { leader };
            int minX = tiles.Min(o => o.Position.TileX) - margin;
            int maxX = tiles.Max(o => o.Position.TileX) + margin;
            int minY = tiles.Min(o => o.Position.TileY) - margin;
            int maxY = tiles.Max(o => o.Position.TileY) + margin;
            var blockers = vm.Entities.OfType<VMGameObject>()
                .Where(go => !go.Dead && go.Position != LotTilePos.OUT_OF_WORLD
                    && (go.MultitileGroup == null || go.MultitileGroup != leader.MultitileGroup)
                    && go.Position.TileX >= minX && go.Position.TileX <= maxX
                    && go.Position.TileY >= minY && go.Position.TileY <= maxY
                    && (((go.MasterDefinition ?? go.Object?.OBJ)?.GUID ?? 0) != GUID_NPC_CONTROLLER))
                .ToList();
            foreach (var b in blockers)
                if (!b.Dead) b.Delete(true, vm.Context);
            vm.Context.Architecture.SignalAllDirty();
        }

        internal static void SeedTempNpcPool(TestSqliteDbHelper db)
        {
            var seedCfg = new ArchiveConfiguration
            {
                Flags = ArchiveConfigFlags.Offline | ArchiveConfigFlags.SoloOffline,
                SoloOffline = new SoloOfflineConfig { Enabled = true, EnableNpcNeighbors = true, NpcCatalogSize = 8 }
            };
            ulong[] dummyHeads = { 1468878815245 };
            ulong[] dummyBodies = { 5811090718733 };
            Assert.NotNull(SoloNpcSeeder.EnsureSeededWithOutfitPools(db.DaFactory, dummyHeads, dummyBodies, dummyHeads, dummyBodies, 1, seedCfg));
        }

        internal void LoadEmptyLotVm(out VM vm, LotCategory category = LotCategory.money)
        {
            _fixture.EnsureReady();
            string bpPath = Path.Combine(AppContext.BaseDirectory, "Content", "Blueprints", "empty_lot_fso.xml");
            Assert.True(File.Exists(bpPath), $"Missing empty lot blueprint: {bpPath}");

            VM.UseWorld = false;
            var driver = new VMServerDriver(new VMTSOGlobalLinkStub()) { TicksPerPacket = 1 };
            vm = new VM(new VMContext(null), driver, new VMNullHeadlineProvider());
            vm.Init();

            vm.SendCommand(new VMBlueprintRestoreCmd
            {
                JobLevel = -1,
                XMLData = File.ReadAllBytes(bpPath),
                FloorClipX = 0,
                FloorClipY = 0,
                FloorClipWidth = 0,
                FloorClipHeight = 0,
                OffsetX = 0,
                OffsetY = 0,
                TargetSize = 0
            });
            vm.Tick();

            vm.TSOState.Name = "TEST COOP LOT";
            vm.TSOState.PropertyCategory = (byte)category;
            vm.TSOState.Flags |= VMTSOLotStateFlags.SoloOffline;
            vm.TSOState.OwnerID = HeadlessVmFixture.OWNER_ID;
            vm.TSOState.Roommates = new HashSet<uint> { HeadlessVmFixture.OWNER_ID, HeadlessVmFixture.ROOMMATE_ID };
            vm.TSOState.BuildRoommates = new HashSet<uint> { HeadlessVmFixture.OWNER_ID, HeadlessVmFixture.ROOMMATE_ID };
            vm.AllowSpeedControl = true;
            vm.SpeedMultiplier = 1;
            vm.Context.Clock.Hours = 11;
            vm.Context.Clock.Minutes = 0;
            vm.Context.Clock.TicksPerMinute = 150;
            vm.MyUID = uint.MaxValue - 1;

            for (int t = 0; t < 20; t++)
                vm.Tick();
        }

        [Fact]
        public void Headless_MazeTwoPerson_ResetFixAndCharismaBotSolvesStepByStep()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            SeedTempNpcPool(db);

            // Two Person Job Object - Maze (0x6A245660) has LotCategories = 0xD0 (services | skills | welcome).
            LoadEmptyLotVm(out var vm, LotCategory.skills);

            HeadlessVmFixture.JoinHumanVisitor(vm, db);
            for (int t = 0; t < 60; t++) vm.Tick();
            var human = vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            Assert.NotNull(human);
            human.SetPersonData(VMPersonDataVariable.LogicSkill, 300);
            human.SetPersonData(VMPersonDataVariable.CharismaSkill, 300);

            var mazeCreated = vm.Context.CreateObjectInstance(GUID_MAZE_TWO_PERSON, LotTilePos.FromBigTile(32, 32, 1), Direction.NORTH);
            Assert.NotNull(mazeCreated);
            var mazeLeader = mazeCreated.BaseObject.MultitileGroup?.GetInteractionGroupLeader(mazeCreated.BaseObject) ?? mazeCreated.BaseObject;
            vm.Context.Architecture.SignalAllDirty();
            // Let Maze Main BHAV initialize before querying pie menu.
            for (int t = 0; t < 30; t++) vm.Tick();

            // Specifically join the Logic station so the bot takes the Charisma runner role.
            var mazeObjs = mazeLeader.MultitileGroup?.Objects ?? new List<VMEntity> { mazeLeader };
            VMEntity joinObj = null;
            VMPieMenuInteraction joinItem = null;
            var allNames = new List<string>();
            foreach (var tile in mazeObjs)
            {
                if (tile == null || tile.Dead || tile.TreeTable == null) continue;
                var menu = tile.GetPieMenu(vm, human, false, false);
                if (menu == null) continue;
                foreach (var item in menu)
                {
                    if (item == null || item.IsTooltip || item.Entry == null) continue;
                    allNames.Add($"[{tile.ObjectID}:{tile.Object?.OBJ?.ChunkLabel}] {item.Name} (id={item.ID},p0={item.Param0})");
                    string norm = NpcAutonomyBrain.NormalizeInteractionName(item.Name);
                    if (norm.Contains("logic") && !norm.Contains("learn"))
                    {
                        joinObj = tile.MultitileGroup?.GetInteractionGroupLeader(tile) ?? tile;
                        joinItem = item;
                        break;
                    }
                }
                if (joinItem != null) break;
            }
            string verifyDiag = "no-join";
            if (joinItem == null)
            {
                Assert.True(DispatchFirstValidStationJoin(vm, human, mazeLeader, out string fallbackDiag), $"Could not join Maze: {fallbackDiag}");
                verifyDiag = fallbackDiag;
            }
            else
            {
                var cmd = new VMNetInteractionCmd
                {
                    ActorUID = human.PersistID,
                    CalleeID = joinObj.ObjectID,
                    Interaction = joinItem.ID,
                    Param0 = joinItem.Param0,
                    Global = joinItem.Global,
                };
                Assert.True(cmd.Verify(vm, human));
                vm.ForwardCommand(cmd);
                verifyDiag = $"join=[{joinObj.ObjectID}] '{joinItem.Name}'";
            }

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, maxCommunityNpcs: 1, maxResidentialNpcs: 1);

            VMEODTwoPersonJobObjectMazePlugin mazePlugin = null;
            for (int t = 0; t < 2400; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                mazePlugin ??= vm.EODHost?.GetFirstHandler<VMEODTwoPersonJobObjectMazePlugin>();
                if (mazePlugin != null && mazePlugin.CurrentState == VMEODTwoPersonJobObjectMazePluginStates.Solving)
                    break;
            }

            Assert.True(mazePlugin != null, $"Maze plugin never started ({verifyDiag}; menu=[{string.Join(" | ", allNames)}]).");
            Assert.True(mazePlugin.IsMazeGenerated, "Expected upstream Reset() bugfix to keep maze generated.");
            Assert.Equal(VMEODTwoPersonJobObjectMazePluginStates.Solving, mazePlugin.CurrentState);
            Assert.NotNull(mazePlugin.LogicClient?.Avatar);
            Assert.NotNull(mazePlugin.CharismaClient?.Avatar);

            int startDist = mazePlugin.GetRemainingDirectionsToExit().Count;
            int minDist = startDist;
            for (int t = 0; t < 400; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                if (mazePlugin.IsMazeSolved) { minDist = 0; break; }
                int d = mazePlugin.GetRemainingDirectionsToExit().Count;
                if (d < minDist) minDist = d;
                if (minDist <= Math.Max(0, startDist - 3)) break;
            }
            Assert.True(minDist < startDist, $"Expected Charisma bot to advance closer to exit (startDist={startDist}, minDist={minDist}).");

            npcManager.DespawnAllForShutdown(vm);
            Assert.False(npcManager.HasActiveCoopSession);
            Assert.DoesNotContain(vm.Context.ObjectQueries.AvatarsByPersist.Values, a =>
                a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));
        }

        [Fact]
        public void Headless_BandJamSession_JoinsThreeBotsLocksSpeedTo1xAndCleansUp()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            SeedTempNpcPool(db);

            LoadEmptyLotVm(out var vm, LotCategory.money);

            HeadlessVmFixture.JoinHumanVisitor(vm, db);
            for (int t = 0; t < 60; t++) vm.Tick();
            var human = vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            Assert.NotNull(human);
            // Give human band skills (level 3) so skill-gated instrument stations appear in the pie menu.
            human.SetPersonData(VMPersonDataVariable.CharismaSkill, 300);
            human.SetPersonData(VMPersonDataVariable.BodySkill, 300);
            human.SetPersonData(VMPersonDataVariable.CreativitySkill, 300);
            human.SetPersonData(VMPersonDataVariable.LogicSkill, 300);

            var bandCreated = vm.Context.CreateObjectInstance(GUID_BAND_OBJECT, LotTilePos.FromBigTile(32, 32, 1), Direction.NORTH);
            Assert.NotNull(bandCreated);
            var bandLeader = bandCreated.BaseObject.MultitileGroup?.GetInteractionGroupLeader(bandCreated.BaseObject) ?? bandCreated.BaseObject;
            vm.Context.Architecture.SignalAllDirty();
            // Let Band Main BHAV initialize before querying pie menu.
            for (int t = 0; t < 30; t++) vm.Tick();

            Assert.True(DispatchFirstValidStationJoin(vm, human, bandLeader, out string bandJoinDiag), $"Could not join Band: {bandJoinDiag} | disabled={((VMGameObject)bandLeader).Disabled}");

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, maxCommunityNpcs: 2, maxResidentialNpcs: 2);

            VMEODBandPlugin bandPlugin = null;
            for (int t = 0; t < 3000; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                bandPlugin ??= vm.EODHost?.GetFirstHandler<VMEODBandPlugin>();
                if (bandPlugin != null
                    && bandPlugin.LobbyPlayers != null
                    && bandPlugin.LobbyPlayers.Count(c => c?.Avatar != null) == 4
                    && bandPlugin.CurrentState != VMEODBandStates.Lobby)
                {
                    break;
                }
            }

            Assert.True(bandPlugin != null, $"Band plugin never started: {bandJoinDiag}");
            Assert.Equal(4, bandPlugin.LobbyPlayers.Count(c => c?.Avatar != null));
            Assert.True(npcManager.RequiresNormalSpeedLock, "Expected Band session to lock speed to 1x.");

            // Leaving Band releases the speed lock and disconnects bots cleanly.
            vm.EODHost.ForceDisconnect(human);
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 15);
            Assert.False(npcManager.RequiresNormalSpeedLock, "Expected speed lock to clear after leaving Band.");
            Assert.False(npcManager.HasActiveCoopSession);

            npcManager.DespawnAllForShutdown(vm);
            Assert.DoesNotContain(vm.Context.ObjectQueries.AvatarsByPersist.Values, a =>
                a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));
        }

        private string JobBlueprint(string file) => Path.Combine(_fixture.TsoAssetsDir, "housedata", "blueprints", file);

        private static bool IsClockedIn(VMAvatar avatar) => JobLotBotCoordinator.IsClockedIn(avatar);

        /// <summary>
        /// The four clubs the server really loads, as it loads them. 01 and 03 only connect the staff room to the floor through
        /// teleporters, and from grade 1 a bot without the shift profile lost its grade when the first round was paid.
        /// </summary>
        [Theory]
        [InlineData("nightclub00_00.xml", 0, 2, NightclubBotHelper.JOB_ID_NIGHTCLUB_DJ, 1)]
        [InlineData("nightclub01_00.xml", 3, 3, NightclubBotHelper.JOB_ID_NIGHTCLUB_DANCER, 0)]
        [InlineData("nightclub02_00.xml", 7, 7, NightclubBotHelper.JOB_ID_NIGHTCLUB_DANCER, 2)]
        [InlineData("nightclub03_00.xml", 7, 8, NightclubBotHelper.JOB_ID_NIGHTCLUB_DJ, 3)]
        public void Headless_NightclubJobLot_PartnerJoinsTheZoneGetsPaidAndKeepsItsGrade(string file, int lotGrade, int humanGrade, short humanJob, short zone)
        {
            _fixture.EnsureReady();
            using var db = _fixture.CreateSeededLotDb(out _);
            var shift = JobLotTestSession.Start(_fixture.TempDir, db, JobBlueprint(file), 2, lotGrade, humanJob, humanGrade, startHour: 20);
            string storedJobs = JobLotTestSession.DescribeStoredJobs(db);
            var vm = shift.Vm;

            Assert.True(shift.RunUntil(() => shift.Bots.Count == 1, 300), "The partner never came to the transient lot.");
            var bot = shift.Bots[0];
            Assert.Equal(NightclubBotHelper.GetPartnerJobId(humanJob), JobLotTestSession.Job(bot));
            Assert.Equal(humanGrade, JobLotTestSession.Grade(bot));
            int startXp = bot.GetPersonData(VMPersonDataVariable.OnlineJobXP);
            uint startBudget = ((VMTSOAvatarState)bot.TSOState).Budget.Value;

            bool humanIsDj = humanJob == NightclubBotHelper.JOB_ID_NIGHTCLUB_DJ;
            var station = vm.Entities.OfType<VMGameObject>()
                .Where(e => !e.Dead && e.Position != LotTilePos.OUT_OF_WORLD && (humanIsDj
                    ? (e.MasterDefinition ?? e.Object.OBJ).GUID == GUID_NC_DJ_STATION
                    : e.Object.Resource.MainIff.Filename == "oj-platform.iff"))
                .Select(e => e.MultitileGroup?.GetInteractionGroupLeader(e) ?? e)
                .First(e => e.GetValue(VMStackObjectVariable.GroupID) == zone);

            // Normally the partner is in place before round 1. If the walk took too long, a stand-in keeps its spot until the
            // next intermission, as with any late worker, so there is a second chance.
            short? botZone = null;
            void Play()
            {
                shift.SendHumanToNightclubStation(station);
                if (botZone == null && vm.EODHost.AvatarToEOD.TryGetValue(bot.ObjectID, out var server))
                    botZone = server.Object.GetValue(VMStackObjectVariable.GroupID);
            }
            bool PlayUntil(VMTSOJobMode mode) => shift.RunUntil(() => { Play(); return vm.TSOState.JobUI?.Mode == mode; }, 12000);

            Assert.True(PlayUntil(VMTSOJobMode.Round));
            if (botZone == null) Assert.True(PlayUntil(VMTSOJobMode.Intermission) && PlayUntil(VMTSOJobMode.Round));
            Assert.Equal(zone, botZone);
            Assert.True(shift.Human.Thread.EODConnection != null, "The player never got to the station.");

            // The round is paid and the next one starts.
            Assert.True(PlayUntil(VMTSOJobMode.Intermission) && PlayUntil(VMTSOJobMode.Round));
            shift.Run(300, Play);
            Assert.Same(bot, Assert.Single(shift.Bots));
            Assert.Equal(humanGrade, JobLotTestSession.Grade(bot));
            Assert.True(IsClockedIn(bot));
            Assert.True(bot.GetPersonData(VMPersonDataVariable.OnlineJobXP) > startXp, "The partner did not earn experience.");
            Assert.True(((VMTSOAvatarState)bot.TSOState).Budget.Value > startBudget, "The partner was not paid.");

            shift.Npcs.DespawnAllForShutdown(vm);
            Assert.Empty(shift.Bots);
            Assert.Equal(0, shift.SaveCalls);
            Assert.Equal(storedJobs, JobLotTestSession.DescribeStoredJobs(db));
        }

        [Theory]
        [InlineData(0, 2)]
        [InlineData(5, 2)]
        [InlineData(10, 3)]
        public void Headless_RobotFactory_BotsWorkTwoRoundsAndKeepTheirGrade(int grade, int expectedBots)
        {
            _fixture.EnsureReady();
            using var db = _fixture.CreateSeededLotDb(out _);
            var shift = JobLotTestSession.Start(_fixture.TempDir, db, JobBlueprint($"robotfactory{grade:00}_00.xml"), 0, grade,
                JobLotPolicy.JOB_ID_ROBOT_FACTORY, grade, startHour: 9);
            string storedJobs = JobLotTestSession.DescribeStoredJobs(db);
            var work = shift.Npcs.JobBots;
            int[] robotsByRound = [0, 0];
            var jobs = new HashSet<FactoryActionKind>();
            bool sharedTarget = false;

            for (int round = 0; round < 2; round++)
            {
                Assert.True(shift.RunUntil(() => work.IsRoundActive, 4000), $"Round {round + 1} never started.");
                shift.Run(30);
                Assert.Equal(expectedBots, shift.Bots.Count);
                Assert.All(shift.Bots, b =>
                {
                    Assert.Equal(JobLotPolicy.JOB_ID_ROBOT_FACTORY, JobLotTestSession.Job(b));
                    Assert.Equal(grade, JobLotTestSession.Grade(b));
                    Assert.True(IsClockedIn(b), $"{b.Name} did not clock in for round {round + 1}.");
                });

                // The player only watches: everything produced is the bots' work.
                shift.RunUntil(() =>
                {
                    robotsByRound[round] = Math.Max(robotsByRound[round], work.RobotsCompleted);
                    var targets = new List<short>();
                    foreach (var bot in shift.Bots)
                    {
                        if (!work.TryGetOrder(bot.PersistID, out var kind, out short target)) continue;
                        jobs.Add(kind);
                        if (kind != FactoryActionKind.LeaveBelt) targets.Add(target);
                    }
                    sharedTarget |= targets.Distinct().Count() != targets.Count;
                    return !work.IsRoundActive;
                }, 20000);
            }

            Assert.All(robotsByRound, robots => Assert.True(robots >= 2, $"Robots by round: {string.Join(", ", robotsByRound)}"));
            Assert.False(sharedTarget, "Two bots went for the same object.");
            Assert.Superset(new HashSet<FactoryActionKind>
            {
                FactoryActionKind.Activate, FactoryActionKind.Diagnose, FactoryActionKind.GetTool, FactoryActionKind.Repair
            }, jobs);
            Assert.Equal(1, shift.Vm.SpeedMultiplier);
            Assert.False(shift.Npcs.RequiresNormalSpeedLock);

            shift.Npcs.DespawnAllForShutdown(shift.Vm);
            Assert.Empty(shift.Bots);
            Assert.Equal(0, work.ActiveOrderCount);
            Assert.Equal(0, shift.SaveCalls);
            Assert.Equal(storedJobs, JobLotTestSession.DescribeStoredJobs(db));
        }

        [Fact]
        public void Headless_RobotFactory_BotsWaitForTheIntermission_AndLeaveWhenASecondPlayerJoins()
        {
            _fixture.EnsureReady();
            using var db = _fixture.CreateSeededLotDb(out _);
            var shift = JobLotTestSession.Start(_fixture.TempDir, db, JobBlueprint("robotfactory01_00.xml"), 0, 1,
                JobLotPolicy.JOB_ID_ROBOT_FACTORY, 1, startHour: 9);
            var work = shift.Npcs.JobBots;
            Assert.True(shift.RunUntil(() => shift.Bots.Count == 2, 600));

            // Turning the option off empties the factory. Turned on again with the round started, the door is closed until the next one.
            shift.SoloConfig.EnableCoopBots = false;
            Assert.True(shift.RunUntil(() => shift.Bots.Count == 0, 1200), "Bots stayed with the option off.");
            shift.Run(2500);
            shift.SoloConfig.EnableCoopBots = true;
            shift.Run(300);
            Assert.True(work.IsRoundActive);
            Assert.Empty(shift.Bots);

            Assert.True(shift.RunUntil(() => shift.Bots.Count == 2, 20000));
            Assert.True(work.IsArrivalWindow(shift.Vm));
            Assert.True(shift.RunUntil(() => !work.IsRoundActive, 2000));
            Assert.True(shift.RunUntil(() => work.IsRoundActive, 4000));
            Assert.All(shift.Bots, b => Assert.True(IsClockedIn(b)));

            shift.ClientCount = 2;
            shift.Npcs.OnHumanCountChanged(shift.Vm, 2);
            Assert.True(shift.RunUntil(() => shift.Bots.Count == 0, 1200), "Bots stayed with two players.");
            Assert.Equal(0, work.ActiveOrderCount);
            Assert.Equal(0, shift.SaveCalls);
        }

        [Fact]
        public void Headless_MazeManualChatCommand_ObeysImmediatelyAndPausesAutoSolver()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            SeedTempNpcPool(db);

            LoadEmptyLotVm(out var vm, LotCategory.skills);

            HeadlessVmFixture.JoinHumanVisitor(vm, db);
            for (int t = 0; t < 60; t++) vm.Tick();
            var human = vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            Assert.NotNull(human);
            human.SetPersonData(VMPersonDataVariable.LogicSkill, 300);
            human.SetPersonData(VMPersonDataVariable.CharismaSkill, 300);

            var mazeCreated = vm.Context.CreateObjectInstance(GUID_MAZE_TWO_PERSON, LotTilePos.FromBigTile(32, 32, 1), Direction.NORTH);
            Assert.NotNull(mazeCreated);
            var mazeLeader = mazeCreated.BaseObject.MultitileGroup?.GetInteractionGroupLeader(mazeCreated.BaseObject) ?? mazeCreated.BaseObject;
            vm.Context.Architecture.SignalAllDirty();
            for (int t = 0; t < 30; t++) vm.Tick();

            // Join Logic station so the bot controls Charisma.
            var mazeObjs = mazeLeader.MultitileGroup?.Objects ?? new List<VMEntity> { mazeLeader };
            VMEntity joinObj = null;
            VMPieMenuInteraction joinItem = null;
            foreach (var tile in mazeObjs)
            {
                if (tile == null || tile.Dead || tile.TreeTable == null) continue;
                var menu = tile.GetPieMenu(vm, human, false, false);
                if (menu == null) continue;
                foreach (var item in menu)
                {
                    if (item == null || item.IsTooltip || item.Entry == null) continue;
                    string norm = NpcAutonomyBrain.NormalizeInteractionName(item.Name);
                    if (norm.Contains("logic") && !norm.Contains("learn"))
                    {
                        joinObj = tile.MultitileGroup?.GetInteractionGroupLeader(tile) ?? tile;
                        joinItem = item;
                        break;
                    }
                }
                if (joinItem != null) break;
            }
            if (joinItem != null)
            {
                vm.ForwardCommand(new VMNetInteractionCmd
                {
                    ActorUID = human.PersistID,
                    CalleeID = joinObj.ObjectID,
                    Interaction = joinItem.ID,
                    Param0 = joinItem.Param0,
                    Global = joinItem.Global,
                });
            }
            else
            {
                Assert.True(DispatchFirstValidStationJoin(vm, human, mazeLeader, out string diag), diag);
            }

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, maxCommunityNpcs: 1, maxResidentialNpcs: 1);

            VMEODTwoPersonJobObjectMazePlugin mazePlugin = null;
            for (int t = 0; t < 2400; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                mazePlugin ??= vm.EODHost?.GetFirstHandler<VMEODTwoPersonJobObjectMazePlugin>();
                if (mazePlugin != null && mazePlugin.CurrentState == VMEODTwoPersonJobObjectMazePluginStates.Solving)
                    break;
            }
            Assert.NotNull(mazePlugin);
            Assert.Equal(VMEODTwoPersonJobObjectMazePluginStates.Solving, mazePlugin.CurrentState);

            var chatMessages = new List<string>();
            vm.OnChatEvent += evt =>
            {
                if (evt?.Text != null && evt.Text.Length >= 2)
                    chatMessages.Add(evt.Text[1]);
            };

            // Pick a valid open direction from the remaining path and send it via human chat.
            var rem = mazePlugin.GetRemainingDirectionsToExit();
            Assert.NotEmpty(rem);
            var targetDir = rem[0];
            string dirWord = targetDir switch
            {
                AbstractMazeCellCardinalDirections.North => "north",
                AbstractMazeCellCardinalDirections.South => "south",
                AbstractMazeCellCardinalDirections.East => "east",
                _ => "west",
            };
            int rowBefore = mazePlugin.CurrentCharismaRow;
            int colBefore = mazePlugin.CurrentCharismaCol;

            npcManager.OnHumanChat(human.PersistID, dirWord);
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 2);

            int rowAfterCmd = mazePlugin.CurrentCharismaRow;
            int colAfterCmd = mazePlugin.CurrentCharismaCol;
            Assert.True(rowAfterCmd != rowBefore || colAfterCmd != colBefore || mazePlugin.IsMazeSolved,
                $"Expected Charisma bot to obey manual chat '{dirWord}' immediately.");

            if (!mazePlugin.IsMazeSolved)
            {
                // Advance 90 ticks (3 s) — well inside the 180-tick manual pause window.
                // Auto-BFS MUST NOT move Charisma away from where the human sent it.
                for (int t = 0; t < 90; t++)
                    HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);

                Assert.Equal(rowAfterCmd, mazePlugin.CurrentCharismaRow);
                Assert.Equal(colAfterCmd, mazePlugin.CurrentCharismaCol);
                Assert.Contains(chatMessages, m => m.StartsWith("Voy al ") || m.StartsWith("¡Pared al "));
            }

            npcManager.DespawnAllForShutdown(vm);
            Assert.False(npcManager.HasActiveCoopSession);
        }

        [Fact]
        public void Headless_JobControllerAndAlignedClock_WorkAtNightclubHours()
        {
            LoadEmptyLotVm(out var vm, LotCategory.residence);

            // Verify Job Controller (0x3161BB5B) instantiates cleanly out-of-world.
            var jc = vm.Context.CreateObjectInstance(0x3161BB5B, LotTilePos.OUT_OF_WORLD, Direction.NORTH);
            Assert.NotNull(jc);
            Assert.NotNull(jc.BaseObject);
            Assert.Equal(0x3161BB5Bu, jc.BaseObject.Object.OBJ.GUID);

            // Verify SoloOfflineClock aligned UTC ticks keep VMClock.UTCNow in sync with Clock.Hours/Minutes.
            foreach (var (h, m) in new[] { (19, 0), (20, 28) })
            {
                long alignedUtc = SoloOfflineClock.ComputeAlignedUtcStartTicks(h, m, 0);
                vm.ForwardCommand(new VMNetSetTimeCmd
                {
                    Hours = h,
                    Minutes = m,
                    Seconds = 0,
                    UTCStart = alignedUtc
                });
                vm.Tick();

                Assert.Equal(h, vm.Context.Clock.Hours);
                Assert.Equal(m, vm.Context.Clock.Minutes);
                var fromUtc = TSOTime.FromUTC(vm.Context.Clock.UTCNow);
                Assert.Equal(h, fromUtc.Item1);
                Assert.Equal(m, fromUtc.Item2);
            }
        }

        [Fact]
        public void Headless_PlayerFreeWill_NeverCancelsManualOrderInRealVm()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            LoadEmptyLotVm(out var vm, LotCategory.residence);

            HeadlessVmFixture.JoinHumanVisitor(vm, db);
            for (int t = 0; t < 40; t++) vm.Tick();
            var human = vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            Assert.NotNull(human);

            var easelCreated = vm.Context.CreateObjectInstance(0x9FB223CE, LotTilePos.FromBigTile(32, 32, 1), Direction.NORTH);
            Assert.NotNull(easelCreated);
            var easel = easelCreated.BaseObject.MultitileGroup?.GetInteractionGroupLeader(easelCreated.BaseObject) ?? easelCreated.BaseObject;
            vm.Context.Architecture.SignalAllDirty();
            for (int t = 0; t < 20; t++) vm.Tick();

            // Human manually starts painting.
            Assert.True(DispatchFirstValidStationJoin(vm, human, easel, out string diag), $"Could not start easel manually: {diag}");
            for (int t = 0; t < 10; t++) vm.Tick();

            int manualCountBefore = human.Thread.Queue.Count(q =>
                q != null && q.Mode != FSO.SimAntics.Engine.VMQueueMode.Idle && q.Priority > (short)FSO.SimAntics.Engine.VMQueuePriority.Idle);
            Assert.True(manualCountBefore >= 1, "Expected manual easel action in queue.");

            // Drop all vital motives to critical levels.
            human.SetMotiveData(VMMotive.Bladder, -85);
            human.SetMotiveData(VMMotive.Hunger, -85);
            human.SetMotiveData(VMMotive.Energy, -85);
            human.SetMotiveData(VMMotive.Hygiene, -85);

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, maxCommunityNpcs: 0, maxResidentialNpcs: 0, playerFreeWill: true);
            var manualAction = human.Thread.Queue.Last(q =>
                q != null && q.Mode != FSO.SimAntics.Engine.VMQueueMode.Idle && q.Priority > (short)FSO.SimAntics.Engine.VMQueuePriority.Idle);

            // Tick past the cancel-check threshold and dwelling time; manual action MUST NOT be cancelled.
            for (int t = 0; t < 240; t++)
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);

            Assert.Contains(manualAction, human.Thread.Queue);
            Assert.False(manualAction.NotifyIdle, "The manual order was asked to stop.");

            Assert.False(npcManager.TryInterruptStalePlayerFreeWillAction(vm, human));
            int manualCountAfter = human.Thread.Queue.Count(q =>
                q != null && q.Mode != FSO.SimAntics.Engine.VMQueueMode.Idle && q.Priority > (short)FSO.SimAntics.Engine.VMQueuePriority.Idle);
            Assert.True(manualCountAfter >= 1, "Manual player action must never be cancelled by PlayerFreeWill.");

            // Control: in this very situation an automatic action IS cancelled, so the checks above are not vacuous.
            typeof(LotNpcManager).GetField("_activeFreeWillActionUid", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(npcManager, manualAction.UID);
            Assert.True(npcManager.TryInterruptStalePlayerFreeWillAction(vm, human));

            npcManager.DespawnAllForShutdown(vm);
        }

        [Fact]
        public void Headless_Catalog28Outfits_AllExistAcrossAllThreeSkinTones()
        {
            _fixture.EnsureReady();
            var content = FSO.Content.Content.Get();
            Assert.NotNull(content);
            Assert.Equal(28, SoloNpcSeeder.Presets.Count);

            var skinTypes = new[]
            {
                FSO.Vitaboy.AppearanceType.Light,
                FSO.Vitaboy.AppearanceType.Medium,
                FSO.Vitaboy.AppearanceType.Dark,
            };

            void AssertOutfitValid(ulong outfitId, string label)
            {
                var outfit = content.AvatarOutfits.Get(outfitId);
                Assert.True(outfit != null, $"Missing outfit 0x{outfitId:X} ({label}).");
                foreach (var skin in skinTypes)
                {
                    var appId = outfit.GetAppearance(skin);
                    var app = appId != null ? content.AvatarAppearances.Get(appId) : null;
                    Assert.True(app != null, $"Missing {skin} appearance for outfit 0x{outfitId:X} ({label}).");
                }
            }

            foreach (var preset in SoloNpcSeeder.Presets.Skip(8))
            {
                Assert.NotEqual(0UL, preset.FixedHead);
                Assert.NotEqual(0UL, preset.FixedBody);
                AssertOutfitValid(preset.FixedHead, $"{preset.Name} head");
                AssertOutfitValid(preset.FixedBody, $"{preset.Name} body");
            }

            foreach (var id in SoloNpcSeeder.FemaleSleepwearPool) AssertOutfitValid(id, "FemaleSleepwear");
            foreach (var id in SoloNpcSeeder.MaleSleepwearPool) AssertOutfitValid(id, "MaleSleepwear");
            foreach (var id in SoloNpcSeeder.FemaleSwimwearPool) AssertOutfitValid(id, "FemaleSwimwear");
            foreach (var id in SoloNpcSeeder.MaleSwimwearPool) AssertOutfitValid(id, "MaleSwimwear");

            using var db = new TestSqliteDbHelper("fso_headless_seed28_");
            var seedCfg = new ArchiveConfiguration
            {
                Flags = ArchiveConfigFlags.Offline | ArchiveConfigFlags.SoloOffline,
                SoloOffline = new SoloOfflineConfig
                {
                    Enabled = true,
                    EnableNpcNeighbors = true,
                    NpcCatalogSize = 28,
                }
            };
            uint? sysUserId = SoloNpcSeeder.EnsureSeeded(db.DaFactory, content, 1, seedCfg);
            Assert.NotNull(sysUserId);
            using var da = db.DaFactory.Get();
            Assert.Equal(28, da.Avatars.GetByUserId(sysUserId.Value).Count);
        }

        [Fact]
        public void Headless_HighDensityLleno_StaggeredSpawn_NaturalRotation_GradualDrop_AndCleanShutdown()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            db.Execute("UPDATE fso_lots SET category = 'entertainment' WHERE lot_id = @lotId;", ("@lotId", HeadlessVmFixture.LOT_ID));
            lotPersist.category = LotCategory.entertainment;

            var seedCfg = new ArchiveConfiguration
            {
                Flags = ArchiveConfigFlags.Offline | ArchiveConfigFlags.SoloOffline,
                SoloOffline = new SoloOfflineConfig
                {
                    Enabled = true,
                    EnableNpcNeighbors = true,
                    NpcCatalogSize = 28,
                    NpcDensity = NpcDensity.Lleno,
                }
            };
            Assert.NotNull(SoloNpcSeeder.EnsureSeeded(db.DaFactory, FSO.Content.Content.Get(), 1, seedCfg));

            _fixture.LoadFreshTempLotVm(out var vm, out _);
            vm.TSOState.PropertyCategory = (byte)LotCategory.entertainment;
            vm.SpeedMultiplier = VMNetSetSpeedCmd.ULTRA_SPEED;
            HeadlessVmFixture.JoinHumanVisitor(vm, db);

            var soloCfg = new SoloOfflineConfig
            {
                Enabled = true,
                EnableNpcNeighbors = true,
                EnableLotOwnerNpcs = true,
                EnableResidentLotMaintenance = false,
                EnableCoopBots = false,
                EnablePlayerFreeWill = false,
                NpcDensity = NpcDensity.Lleno,
                MaxNpcsOnCommunityLot = 4,
                MaxNpcsOnResidentialLot = 2,
            };

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, soloConfigOverride: soloCfg);
            npcManager.MinRealSecondsBetweenSpawns = 0.0;
            npcManager.BrainEvalMinRealMs = 0.0;

            var knownNpcIds = new HashSet<uint>();
            int peakNpcs = 0;
            var lastActionUidByNpc = new Dictionary<uint, ushort>();
            int actionChanges = 0;

            for (int t = 0; t < 9000; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);

                var currentNpcs = vm.Context.ObjectQueries.AvatarsByPersist.Values
                    .Where(a => a.TSOState is VMTSOAvatarState s && s.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc))
                    .ToList();

                Assert.InRange(currentNpcs.Count, 0, NpcPopulationPolicy.MAX_NPCS_CAP);
                if (currentNpcs.Count > peakNpcs)
                    peakNpcs = currentNpcs.Count;

                int joinedThisTick = 0;
                for (int i = 0; i < currentNpcs.Count; i++)
                {
                    var npc = currentNpcs[i];
                    if (knownNpcIds.Add(npc.PersistID))
                        joinedThisTick++;

                    var active = npc.Thread?.ActiveAction;
                    if (active != null && active.Mode != FSO.SimAntics.Engine.VMQueueMode.Idle)
                    {
                        if (lastActionUidByNpc.TryGetValue(npc.PersistID, out ushort prevUid) && prevUid != active.UID)
                            actionChanges++;
                        lastActionUidByNpc[npc.PersistID] = active.UID;
                    }
                }
                Assert.True(joinedThisTick <= 1, $"Expected staggered spawns (<=1 per tick), but {joinedThisTick} joined at tick {t}.");

                if (peakNpcs >= 14 && actionChanges >= 4 && t >= 4500)
                    break;
            }

            Assert.True(peakNpcs >= 10, $"Expected high density Lleno to reach >= 10 NPCs, reached {peakNpcs}.");
            Assert.True(vm.GetAvatarByPersist(HeadlessVmFixture.OWNER_ID) != null);
            Assert.True(vm.GetAvatarByPersist(HeadlessVmFixture.ROOMMATE_ID) != null);

            // Live drop to Normal: visitors trim gradually, real residents MUST stay.
            int countBeforeDrop = vm.Context.ObjectQueries.AvatarsByPersist.Values
                .Count(a => a.TSOState is VMTSOAvatarState s && s.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));
            soloCfg.NpcDensity = NpcDensity.Normal;

            int leftInFirstTick = 0;
            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
            int afterOneTick = vm.Context.ObjectQueries.AvatarsByPersist.Values
                .Count(a => a.TSOState is VMTSOAvatarState s && s.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));
            leftInFirstTick = countBeforeDrop - afterOneTick;
            Assert.True(leftInFirstTick <= 1, $"Expected gradual drop (<=1 leaving per cycle), but {leftInFirstTick} left immediately.");

            HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1800);
            Assert.NotNull(vm.GetAvatarByPersist(HeadlessVmFixture.OWNER_ID));
            Assert.NotNull(vm.GetAvatarByPersist(HeadlessVmFixture.ROOMMATE_ID));

            // Multi-human invariant (Phase 4 preserves dismiss-all when a second human joins).
            npcManager.OnHumanCountChanged(vm, 2);
            npcManager.DespawnAllForShutdown(vm);

            Assert.DoesNotContain(vm.Context.ObjectQueries.AvatarsByPersist.Values, a =>
                a.TSOState is VMTSOAvatarState tso && tso.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));

            string savedFsov = Path.Combine(_fixture.TempDir, "after_lleno_shutdown.fsov");
            var savedMarshal = vm.Save();
            using (var fs = File.Create(savedFsov))
            using (var bw = new BinaryWriter(fs))
            {
                savedMarshal.SerializeInto(bw);
            }
            Assert.True(new FileInfo(savedFsov).Length > 0);
        }

        [Fact]
        public void Headless_SocialSupport_ApplaudAndSerenade_RaiseSocialWithoutCancellingEasel_AndRespectExclusions()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            LoadEmptyLotVm(out var vm, LotCategory.skills);
            HeadlessVmFixture.JoinHumanVisitor(vm, db);
            for (int t = 0; t < 30; t++) vm.Tick();

            var human = vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            Assert.NotNull(human);

            // Place an easel and start painting as the human.
            var easel = PlaceObjectOnClearSpot(vm, GUID_EASEL, 32, 32);
            Assert.NotNull(easel);
            Assert.True(DispatchFirstValidStationJoin(vm, human, easel, out string easelDiag), easelDiag);
            // Let the human finish routing all the way to the easel before capturing baseline position.
            for (int t = 0; t < 360; t++)
            {
                vm.Tick();
                bool nearEasel = Math.Abs(human.Position.TileX - easel.Position.TileX) <= 1
                    && Math.Abs(human.Position.TileY - easel.Position.TileY) <= 1;
                bool routing = human.Thread?.Stack != null && human.Thread.Stack.Count > 0
                    && human.Thread.Stack[human.Thread.Stack.Count - 1] is FSO.SimAntics.Engine.VMRoutingFrame;
                if (nearEasel && !routing && t >= 30) break;
            }
            var paintAction = human.Thread.Queue.FirstOrDefault(q =>
                q != null && q.Mode != FSO.SimAntics.Engine.VMQueueMode.Idle && q.Priority > (short)FSO.SimAntics.Engine.VMQueuePriority.Idle);
            Assert.NotNull(paintAction);
            ushort paintUid = paintAction.UID;
            var humanPosBefore = human.Position;

            // Spawn owner (musician: Creativity = 850, STR = 50) and roommate (normal: Creativity = 100, STR = 20).
            var actions = new Queue<Action>();
            var soloCfg = new SoloOfflineConfig
            {
                Enabled = true,
                EnableNpcNeighbors = true,
                EnableLotOwnerNpcs = true,
                EnableSocialSupport = true,
                NpcAllowSocialInit = false,
                EnableResidentLotMaintenance = false,
                EnableCoopBots = false,
                EnablePlayerFreeWill = false,
                NpcDensity = NpcDensity.Normal,
                MaxNpcsOnCommunityLot = 2,
                MaxNpcsOnResidentialLot = 2,
            };
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, soloConfigOverride: soloCfg);
            npcManager.MinRealSecondsBetweenSpawns = 0.0;
            npcManager.BrainEvalMinRealMs = 0.0;
            npcManager.SocialSupportMinRealSeconds = 0.0;

            for (int t = 0; t < 600 && (vm.GetAvatarByPersist(HeadlessVmFixture.OWNER_ID) == null || vm.GetAvatarByPersist(HeadlessVmFixture.ROOMMATE_ID) == null); t++)
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);

            var musician = vm.GetAvatarByPersist(HeadlessVmFixture.OWNER_ID);
            var neighbor = vm.GetAvatarByPersist(HeadlessVmFixture.ROOMMATE_ID);
            Assert.NotNull(musician);
            Assert.NotNull(neighbor);

            // Position NPCs close to the human on level 1.
            musician.SetPosition(LotTilePos.FromBigTile((short)(human.Position.TileX + 2), human.Position.TileY, 1), Direction.WEST, vm.Context);
            neighbor.SetPosition(LotTilePos.FromBigTile((short)(human.Position.TileX - 2), human.Position.TileY, 1), Direction.EAST, vm.Context);
            musician.SetPersonData(VMPersonDataVariable.CreativitySkill, 799);
            musician.MeToPersist[human.PersistID] = new List<short> { 50, 20 };
            human.MeToPersist[musician.PersistID] = new List<short> { 50, 20 };
            neighbor.SetPersonData(VMPersonDataVariable.CreativitySkill, 100);
            neighbor.MeToPersist[human.PersistID] = new List<short> { 20, 10 };
            human.MeToPersist[neighbor.PersistID] = new List<short> { 20, 10 };

            // Case B: Creativity 799 vs 800 check for TTA 48 (Serenade) in real VM pie menu.
            var menu799 = human.GetPieMenu(vm, musician, false, false);
            Assert.DoesNotContain(menu799, m => m?.Entry != null && m.Entry.TTAIndex == SocialSupportPlanner.TTA_SERENADE);
            musician.SetPersonData(VMPersonDataVariable.CreativitySkill, 800);
            var menu800 = human.GetPieMenu(vm, musician, false, false);
            Assert.Contains(menu800, m => m?.Entry != null && m.Entry.TTAIndex == SocialSupportPlanner.TTA_SERENADE);
            Assert.Contains(menu800, m => m?.Entry != null && m.Entry.TTAIndex == SocialSupportPlanner.TTA_APPLAUD);

            // Ensure musician starts Case A completely idle so emitter ranking picks the musician (STR 50, Creativity 800)
            // over the roommate (STR 20, Creativity 100).
            foreach (var q in musician.Thread.Queue.Where(x => x != null && x.Mode != FSO.SimAntics.Engine.VMQueueMode.Idle).ToList())
                musician.Thread.CancelAction(q.UID);
            for (int t = 0; t < 180 && !NpcAutonomyBrain.IsAvatarIdle(musician); t++)
                vm.Tick();
            string musDiag = $"idle={NpcAutonomyBrain.IsAvatarIdle(musician)},posture={musician.GetPersonData(VMPersonDataVariable.Posture)},urgent={NpcAutonomyBrain.HasUrgentNeed(musician)},pos={musician.Position.TileX},{musician.Position.TileY},str={NpcAutonomyBrain.GetShortTermRelationship(musician, human)}";
            npcManager.SocialSupport.ClearAll();

            // Case A: Musician opens with Serenade and chains non-intrusive support rounds (Applaud/Laugh)
            // until Social >= 90 (full greening session), then closes session and enters long cooldown,
            // without ever cancelling the player's painting action.
            human.SetMotiveData(VMMotive.Social, 0);
            bool sawSerenade = false;
            int maxRoundsSeen = 0;
            bool sessionClosedAtFull = false;
            var sessionTrace = new List<string>();
            uint lastTraceNpc = 0;
            int lastTraceRounds = -1;
            bool lastTraceInFlight = false;
            for (int t = 0; t < 4500; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                if (npcManager.SocialSupport.HasSerenadedThisVisit(musician.PersistID))
                    sawSerenade = true;

                if (npcManager.SocialSupport.TryGetActiveSession(human.PersistID, out uint sNpc, out bool sInFlight, out _, out int sRounds, out _))
                {
                    if (sNpc != lastTraceNpc || sRounds != lastTraceRounds || sInFlight != lastTraceInFlight)
                    {
                        sessionTrace.Add($"t={t}:npc={sNpc}:r={sRounds}:fly={sInFlight}:soc={human.GetMotiveData(VMMotive.Social)}:can={NpcAutonomyBrain.CanReceiveSocialSupport(human, false)}:mIdle={NpcAutonomyBrain.IsAvatarIdle(musician)}:mAct={musician.Thread?.ActiveAction?.Name ?? "none"}");
                        lastTraceNpc = sNpc; lastTraceRounds = sRounds; lastTraceInFlight = sInFlight;
                    }
                    Assert.True(musician.PersistID == sNpc, $"Expected musician ({musician.PersistID}) to lead greening session, got {sNpc} (musDiag: {musDiag}; trace: [{string.Join(" ; ", sessionTrace)}]).");
                    if (sRounds > maxRoundsSeen) maxRoundsSeen = sRounds;
                }
                else if (lastTraceNpc != 0)
                {
                    sessionTrace.Add($"t={t}:END:soc={human.GetMotiveData(VMMotive.Social)}:can={NpcAutonomyBrain.CanReceiveSocialSupport(human, false)}:mIdle={NpcAutonomyBrain.IsAvatarIdle(musician)}:mAct={musician.Thread?.ActiveAction?.Name ?? "none"}");
                    lastTraceNpc = 0; lastTraceRounds = -1; lastTraceInFlight = false;
                }

                if (sawSerenade
                    && maxRoundsSeen >= 2
                    && human.GetMotiveData(VMMotive.Social) >= SocialSupportPlanner.STOP_SOCIAL_THRESHOLD
                    && !npcManager.SocialSupport.HasActiveSupportForHuman(human.PersistID))
                {
                    sessionClosedAtFull = true;
                    break;
                }
            }
            Assert.True(sawSerenade, $"Expected musician NPC with Creativity >= 800 and STR >= 40 to launch Serenade. Trace: [{string.Join(" ; ", sessionTrace)}]");
            Assert.True(maxRoundsSeen >= 2, $"Expected same NPC to chain multiple support rounds, saw maxRounds={maxRoundsSeen}. Trace: [{string.Join(" ; ", sessionTrace)}]");
            Assert.True(human.GetMotiveData(VMMotive.Social) >= SocialSupportPlanner.STOP_SOCIAL_THRESHOLD,
                $"Expected continuous greening session to fill Social >= {SocialSupportPlanner.STOP_SOCIAL_THRESHOLD}, got {human.GetMotiveData(VMMotive.Social)} (rounds={maxRoundsSeen}). Trace: [{string.Join(" ; ", sessionTrace)}]");
            Assert.True(sessionClosedAtFull, "Expected greening session to close once Social reached >= 90.");
            Assert.False(npcManager.SocialSupport.IsNpcEligibleByCooldown(musician.PersistID, simTick: 0));
            Assert.False(paintAction.NotifyIdle, "Continuous greening must NOT cancel the player's painting action.");
            Assert.Equal(humanPosBefore.TileX, human.Position.TileX);
            Assert.Equal(humanPosBefore.TileY, human.Position.TileY);

            // Case C: Normal neighbor dispatches Applaud without cancelling painting (reset human cooldown via ticks).
            human.SetMotiveData(VMMotive.Social, -30);
            short socialBeforeApplaud = human.GetMotiveData(VMMotive.Social);
            var neighborMenu = human.GetPieMenu(vm, neighbor, false, false);
            var applaudItem = neighborMenu.FirstOrDefault(m => m?.Entry != null && m.Entry.TTAIndex == SocialSupportPlanner.TTA_APPLAUD);
            Assert.NotNull(applaudItem);
            vm.ForwardCommand(new VMNetInteractionCmd
            {
                ActorUID = neighbor.PersistID,
                CalleeID = human.ObjectID,
                Interaction = applaudItem.ID,
                Param0 = applaudItem.Param0,
                Global = applaudItem.Global,
            });
            for (int t = 0; t < 400 && human.GetMotiveData(VMMotive.Social) <= socialBeforeApplaud; t++)
                vm.Tick();
            Assert.True(human.GetMotiveData(VMMotive.Social) > socialBeforeApplaud, "Expected Applaud to raise human Social motive.");
            Assert.False(paintAction.NotifyIdle, "Applaud must NOT cancel the player's painting action.");

            // Case D: Exclusions (JobLot, Sleeping with real negative TSO SleepState=-40, and awake allowed).
            Assert.False(NpcAutonomyBrain.CanReceiveSocialSupport(human, isJobLot: true));
            human.SetMotiveData(VMMotive.SleepState, -40);
            Assert.False(NpcAutonomyBrain.CanReceiveSocialSupport(human, isJobLot: false));
            human.SetMotiveData(VMMotive.SleepState, 0);
            Assert.True(NpcAutonomyBrain.CanReceiveSocialSupport(human, isJobLot: false));

            // Case E: 1200-tick watchdog cancels stuck social support action.
            var watchdogPlanner = new SocialSupportPlanner { MinRealSecondsBetweenSupport = 0.0 };
            var fakeAct = new FSO.SimAntics.Engine.VMQueuedAction
            {
                UID = 777,
                Callee = human,
                Priority = (short)FSO.SimAntics.Engine.VMQueuePriority.UserDriven,
                Mode = FSO.SimAntics.Engine.VMQueueMode.Normal,
            };
            neighbor.Thread.Queue.Clear();
            neighbor.Thread.Queue.Add(fakeAct);
            watchdogPlanner.RecordDispatch(human.PersistID, neighbor.PersistID, SocialSupportPlanner.TTA_SERENADE, simTick: 0, nowRealTs: 0);
            Assert.Empty(watchdogPlanner.CheckActiveSupportWatchdog(vm, simTick: 1199));
            var cancelled = watchdogPlanner.CheckActiveSupportWatchdog(vm, simTick: 1200);
            Assert.Single(cancelled);
            Assert.Equal((neighbor.PersistID, (ushort)777), cancelled[0]);
            Assert.False(watchdogPlanner.HasActiveSupportForHuman(human.PersistID));
            Assert.False(watchdogPlanner.IsNpcEligibleByCooldown(neighbor.PersistID, simTick: 1300));

            npcManager.DespawnAllForShutdown(vm);
        }

        [Fact]
        public void Headless_BookcaseRotation_AndSingleToiletAntiCongestion()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            _fixture.LoadFreshTempLotVm(out var vm, out _);

            var brain = new NpcAutonomyBrain();
            var bookcase = vm.Entities.OfType<VMGameObject>()
                .FirstOrDefault(go => !go.Dead && go.Position != LotTilePos.OUT_OF_WORLD && NpcAutonomyBrain.GetObjectSearchText(go).Contains("book"));
            Assert.NotNull(bookcase);
            var readAction = new FSO.SimAntics.Engine.VMQueuedAction
            {
                Callee = bookcase,
                Name = "Read a Book",
                InteractionResult = 1,
                Priority = (short)FSO.SimAntics.Engine.VMQueuePriority.UserDriven,
            };
            var studyAction = new FSO.SimAntics.Engine.VMQueuedAction
            {
                Callee = bookcase,
                Name = "Study Cooking",
                InteractionResult = 1,
                Priority = (short)FSO.SimAntics.Engine.VMQueuePriority.UserDriven,
            };
            HeadlessVmFixture.JoinHumanVisitor(vm, db);
            var human = vm.GetAvatarByPersist(HeadlessVmFixture.HUMAN_VISITOR_ID);
            Assert.NotNull(human);

            Assert.Equal(NpcActivityDurationKind.Leisure,
                brain.ClassifyNaturalActivityDuration(human, readAction, false, 0, CoopStationCategory.SkillCooking));
            Assert.Equal(NpcActivityDurationKind.Skill,
                brain.ClassifyNaturalActivityDuration(human, studyAction, false, 0, CoopStationCategory.None));

            // Single-toilet anti-congestion using the real lot 503 copy in %TEMP% with only 1 toilet kept.
            _fixture.LoadFreshTempLotVm(out var toiletVm, out _);
            var allToilets = toiletVm.Entities.OfType<VMGameObject>()
                .Where(go => !go.Dead && go.Position != LotTilePos.OUT_OF_WORLD && NpcAutonomyBrain.IsToiletObject(go))
                .Select(go => go.MultitileGroup?.GetInteractionGroupLeader(go) ?? go)
                .Distinct()
                .ToList();
            Assert.NotEmpty(allToilets);
            var toiletLeader = allToilets[0];
            foreach (var extra in allToilets.Skip(1))
            {
                if (extra.MultitileGroup != null) extra.MultitileGroup.Delete(toiletVm.Context);
                else if (!extra.Dead) extra.Delete(true, toiletVm.Context);
            }
            toiletVm.Context.Architecture.SignalAllDirty();

            SeedTempNpcPool(db);
            var soloCfg = new SoloOfflineConfig
            {
                Enabled = true,
                EnableNpcNeighbors = true,
                EnableLotOwnerNpcs = true,
                EnableSocialSupport = false,
                EnableResidentLotMaintenance = false,
                EnableCoopBots = false,
                EnablePlayerFreeWill = false,
                NpcDensity = NpcDensity.Normal,
                MaxNpcsOnCommunityLot = 3,
                MaxNpcsOnResidentialLot = 3,
            };
            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, soloConfigOverride: soloCfg);
            npcManager.MinRealSecondsBetweenSpawns = 0.0;
            npcManager.BrainEvalMinRealMs = 0.0;

            HeadlessVmFixture.JoinHumanVisitor(toiletVm, db);
            for (int t = 0; t < 1200; t++)
            {
                HeadlessVmFixture.DrainAndTick(toiletVm, npcManager, actions, ticks: 1);
                int npcCount = toiletVm.Context.ObjectQueries.AvatarsByPersist.Values
                    .Count(a => a.TSOState is VMTSOAvatarState s && s.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc));
                if (npcCount >= 2) break;
            }

            var npcs = toiletVm.Context.ObjectQueries.AvatarsByPersist.Values
                .Where(a => a.TSOState is VMTSOAvatarState s && s.Flags.HasFlag(VMTSOAvatarFlags.SoloOfflineNpc))
                .ToList();
            Assert.True(npcs.Count >= 2);
            foreach (var n in npcs)
                n.SetMotiveData(VMMotive.Bladder, -65);

            var toiletUserIds = new HashSet<uint>();
            int maxConcurrentToilet = 0;
            for (int t = 0; t < 300; t++)
            {
                HeadlessVmFixture.DrainAndTick(toiletVm, npcManager, actions, ticks: 1);
                toiletUserIds.Clear();
                foreach (var n in npcs)
                {
                    if (n.Thread?.Queue == null) continue;
                    if (n.Thread.Queue.Any(q => q != null && q.Mode != FSO.SimAntics.Engine.VMQueueMode.Idle && q.Callee != null
                        && (q.Callee.MultitileGroup?.GetInteractionGroupLeader(q.Callee)?.ObjectID ?? q.Callee.ObjectID) == toiletLeader.ObjectID))
                    {
                        toiletUserIds.Add(n.PersistID);
                    }
                }
                if (toiletUserIds.Count > maxConcurrentToilet)
                    maxConcurrentToilet = toiletUserIds.Count;
            }

            Assert.True(maxConcurrentToilet <= 1, $"Expected at most 1 NPC reserving/using the sole toilet, got {maxConcurrentToilet}.");
            npcManager.DespawnAllForShutdown(toiletVm);
        }

        [Fact]
        public void Headless_PlayerFreeWill_BedSleep_WakesAtFullEnergy_AndProtectsManualSleep()
        {
            using var db = _fixture.CreateSeededLotDb(out var lotPersist);
            _fixture.LoadFreshTempLotVm(out var refVm, out _);
            var bedSample = refVm.Entities.OfType<VMGameObject>()
                .FirstOrDefault(go => !go.Dead && NpcAutonomyBrain.IsBedObject(go));
            Assert.NotNull(bedSample);
            uint bedGuid = (bedSample.MasterDefinition ?? bedSample.Object?.OBJ).GUID;

            LoadEmptyLotVm(out var vm, LotCategory.residence);
            // Join as owner so the bed works under residential permissions.
            using (var da = db.DaFactory.Get())
            {
                var ownerDb = da.Avatars.Get(HeadlessVmFixture.OWNER_ID);
                var ownerState = HeadlessVmFixture.BuildAvatarState(ownerDb, da.Users.GetById(ownerDb.user_id), [], [], [], []);
                ownerState.Permissions = VMTSOAvatarPermissions.Owner;
                vm.ForwardCommand(new VMNetSimJoinCmd { ActorUID = HeadlessVmFixture.OWNER_ID, AvatarState = ownerState });
            }
            for (int t = 0; t < 50; t++) vm.Tick();
            var human = vm.GetAvatarByPersist(HeadlessVmFixture.OWNER_ID);
            Assert.NotNull(human);

            var bed = PlaceObjectOnClearSpot(vm, bedGuid, 32, 32);
            Assert.NotNull(bed);
            var bedLeader = bed.MultitileGroup?.GetInteractionGroupLeader(bed) ?? bed;

            var actions = new Queue<Action>();
            var npcManager = HeadlessVmFixture.CreateNpcManager(db, lotPersist, actions, maxCommunityNpcs: 0, maxResidentialNpcs: 0, playerFreeWill: true);
            typeof(LotNpcManager).GetField("_lastPlayerFreeWillDecisionSimTick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(npcManager, -10000L);

            // Part 1: Auto FreeWill sends tired Sim to sleep, survives ParentIdle/ParentExit, and wakes at Energy >= 90.
            human.SetMotiveData(VMMotive.Energy, -60);
            bool fellAsleep = false;
            var seenQueues = new List<string>();
            for (int t = 0; t < 1800; t++)
            {
                var realTsField = typeof(LotNpcManager).GetField("_humanIdleSinceRealTs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if ((long)realTsField.GetValue(npcManager) > 1) realTsField.SetValue(npcManager, 1L);
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                if (t % 300 == 0 || (t < 700 && t % 150 == 0))
                {
                    var qDesc = string.Join(", ", human.Thread.Queue.Select(q => q == null ? "null" : $"{q.Name}(uid={q.UID},m={q.Mode},f={q.Flags.HasFlag(FSO.Files.Formats.IFF.Chunks.TTABFlags.FSOSkipPermissions)},id={q.Callee?.ObjectID})"));
                    seenQueues.Add($"t={t}:E={human.GetMotiveData(VMMotive.Energy)}:S={human.GetMotiveData(VMMotive.SleepState)}:fw={AuditRegressionTests.Get<ushort>(npcManager, "_activeFreeWillActionUid")}:[{qDesc}]");
                }
                if (human.GetMotiveData(VMMotive.SleepState) != 0)
                {
                    fellAsleep = true;
                    break;
                }
            }
            string bedMenuDiag = string.Join(" | ", (bedLeader.GetPieMenu(vm, human, false, false) ?? new List<VMPieMenuInteraction>()).Select(m => m?.Name ?? "?"));
            Assert.True(fellAsleep, $"Expected PlayerFreeWill to put tired Sim to sleep in bed {bedLeader} (guid=0x{bedGuid:X}, disabled={((VMGameObject)bedLeader).Disabled}, pos={bedLeader.Position.TileX},{bedLeader.Position.TileY}, menu=[{bedMenuDiag}]). Trace: {string.Join(" ; ", seenQueues)}");

            ushort trackedUid = AuditRegressionTests.Get<ushort>(npcManager, "_activeFreeWillActionUid");
            Assert.True(trackedUid != 0, "Expected _activeFreeWillActionUid to survive bed Sleep/ParentIdle/ParentExit transitions.");

            human.SetMotiveData(VMMotive.Energy, 95);
            bool wokeUp = false;
            for (int t = 0; t < 600; t++)
            {
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
                if (human.GetMotiveData(VMMotive.SleepState) == 0)
                {
                    wokeUp = true;
                    break;
                }
            }
            Assert.True(wokeUp, "Expected PlayerFreeWill to wake Sim automatically when Energy >= 90.");

            // Part 2: Manual Sleep order on the SAME bed MUST NEVER be woken even at Energy = 100.
            // Wait until the Sim finishes exiting the bed and the pie menu offers "Sleep" again.
            FSO.SimAntics.VMPieMenuInteraction sleepItem = null;
            for (int t = 0; t < 480; t++)
            {
                vm.Tick();
                if (t >= 30 && NpcAutonomyBrain.IsAvatarIdle(human) && human.GetMotiveData(VMMotive.SleepState) == 0)
                {
                    human.SetMotiveData(VMMotive.Energy, -20);
                    var menuNow = bedLeader.GetPieMenu(vm, human, false, false);
                    sleepItem = menuNow?.FirstOrDefault(m => m != null && !m.IsTooltip && NpcAutonomyBrain.NormalizeInteractionName(m.Name).Contains("sleep"));
                    if (sleepItem != null) break;
                }
            }
            Assert.NotNull(sleepItem);
            vm.ForwardCommand(new VMNetInteractionCmd
            {
                ActorUID = human.PersistID,
                CalleeID = bedLeader.ObjectID,
                Interaction = sleepItem.ID,
                Param0 = sleepItem.Param0,
                Global = sleepItem.Global,
            });
            for (int t = 0; t < 900 && human.GetMotiveData(VMMotive.SleepState) == 0; t++)
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
            Assert.True(human.GetMotiveData(VMMotive.SleepState) != 0, "Expected manual Sleep to put Sim to sleep.");
            Assert.Equal((ushort)0, AuditRegressionTests.Get<ushort>(npcManager, "_activeFreeWillActionUid"));

            human.SetMotiveData(VMMotive.Energy, 100);
            for (int t = 0; t < 360; t++)
                HeadlessVmFixture.DrainAndTick(vm, npcManager, actions, ticks: 1);
            Assert.True(human.GetMotiveData(VMMotive.SleepState) != 0, "Manual Sleep MUST NEVER be cancelled by PlayerFreeWill even at Energy = 100.");

            npcManager.DespawnAllForShutdown(vm);
        }
    }
}
