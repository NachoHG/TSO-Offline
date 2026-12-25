using FSO.LotView.Model;
using FSO.Server.Servers.Lot.Domain;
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
    }
}
