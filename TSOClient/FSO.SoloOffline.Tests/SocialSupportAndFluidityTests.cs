using FSO.Server.Servers.Lot.Domain;
using System.Collections.Generic;
using System.Diagnostics;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Trait("Level", "Unit")]
    public class SocialSupportAndFluidityTests
    {
        [Theory]
        [InlineData(SocialSupportPlanner.TTA_SERENADE, true)]
        [InlineData(SocialSupportPlanner.TTA_APPLAUD, true)]
        [InlineData(SocialSupportPlanner.TTA_LAUGH, true)]
        [InlineData(SocialSupportPlanner.TTA_TALK_TO_SOLO, true)]
        [InlineData(49, false)]   // Cheer Up (2-Sim, interrupts)
        [InlineData(50, false)]   // Compliment (2-Sim, interrupts)
        [InlineData(60, false)]   // Handshake (2-Sim, interrupts)
        [InlineData(61, false)]   // Hug (2-Sim, interrupts)
        [InlineData(155, false)]  // Talk To 2-Sim (interrupts)
        [InlineData(156, false)]  // Whisper 2-Sim (interrupts)
        [InlineData(46, false)]   // Blow a Kiss (excluded by tone)
        [InlineData(177, false)]  // Whisper 1-Sim (excluded by tone)
        [InlineData(128, false)]  // Worship (not shown in menu)
        public void SocialSupportWhitelist_AcceptsOnlyVerifiedNonIntrusiveTtas(ushort ttaId, bool expected)
        {
            Assert.Equal(expected, SocialSupportPlanner.IsWhitelistedSocialSupportTta(ttaId));
        }

        [Fact]
        public void SocialSupportHysteresis_TriggersAt10AndStopsAt90()
        {
            var planner = new SocialSupportPlanner();
            const uint humanId = 4;

            Assert.False(planner.UpdateAndCheckNeedsSupport(humanId, 11));
            Assert.True(planner.UpdateAndCheckNeedsSupport(humanId, 10));
            Assert.True(planner.UpdateAndCheckNeedsSupport(humanId, 50));
            Assert.True(planner.UpdateAndCheckNeedsSupport(humanId, 89));
            Assert.False(planner.UpdateAndCheckNeedsSupport(humanId, 90));
            Assert.False(planner.UpdateAndCheckNeedsSupport(humanId, 35));
            Assert.True(planner.UpdateAndCheckNeedsSupport(humanId, -5));
        }

        [Fact]
        public void SocialSupportCooldowns_ApplyOnlyAfterSessionEnds_AndEnforceAllLimits()
        {
            var planner = new SocialSupportPlanner { MinRealSecondsBetweenSupport = 20.0 };
            const uint humanId = 4;
            const uint npcId = 100;
            long freq = Stopwatch.Frequency;
            long t0 = freq * 100;

            Assert.True(planner.IsHumanCooldownReady(humanId, 0, simTick: 0, nowRealTs: t0));
            Assert.True(planner.IsNpcEligibleByCooldown(npcId, simTick: 0));
            Assert.False(planner.HasActiveSupportForHuman(humanId));

            planner.RecordDispatch(humanId, npcId, SocialSupportPlanner.TTA_APPLAUD, simTick: 100, nowRealTs: t0);

            // While the session is active, long cooldowns are NOT applied yet.
            Assert.True(planner.HasActiveSupportForHuman(humanId));
            Assert.True(planner.IsNpcInActiveSession(npcId));
            Assert.True(planner.IsNpcEligibleByCooldown(npcId, simTick: 100));
            Assert.True(planner.IsHumanCooldownReady(humanId, 0, simTick: 100, nowRealTs: t0));

            // Once the session ends, long cooldowns apply for both human and NPC.
            planner.EndSession(humanId, simTick: 500, nowRealTs: t0);

            Assert.False(planner.HasActiveSupportForHuman(humanId));
            Assert.False(planner.IsNpcInActiveSession(npcId));
            Assert.False(planner.IsNpcEligibleByCooldown(npcId, simTick: 500 + 3599));
            Assert.True(planner.IsNpcEligibleByCooldown(npcId, simTick: 500 + 3600));

            // Normal cooldown: 1800 sim ticks + 20 real seconds.
            Assert.False(planner.IsHumanCooldownReady(humanId, 0, simTick: 500 + 1799, nowRealTs: t0 + 30 * freq));
            Assert.False(planner.IsHumanCooldownReady(humanId, 0, simTick: 500 + 1800, nowRealTs: t0 + 19 * freq));
            Assert.True(planner.IsHumanCooldownReady(humanId, 0, simTick: 500 + 1800, nowRealTs: t0 + 20 * freq));

            // Urgent cooldown (Social <= -40): 900 sim ticks + 20 real seconds.
            Assert.False(planner.IsHumanCooldownReady(humanId, -40, simTick: 500 + 899, nowRealTs: t0 + 25 * freq));
            Assert.True(planner.IsHumanCooldownReady(humanId, -40, simTick: 500 + 900, nowRealTs: t0 + 20 * freq));
        }

        [Fact]
        public void SocialSupportSession_ContinuesWithSameNpcUntilSocialReaches90_ThenAppliesLongCooldowns()
        {
            var planner = new SocialSupportPlanner { MinRealSecondsBetweenSupport = 20.0 };
            var available = new List<ushort> { SocialSupportPlanner.TTA_SERENADE, SocialSupportPlanner.TTA_APPLAUD, SocialSupportPlanner.TTA_LAUGH };
            var musician = new SocialSupportPlanner.EmitterCandidate(10, true, str: 50, creativity: 850, distSq: 4);
            long t0 = Stopwatch.Frequency * 100;

            // Round 1: Musician opens with Serenade.
            Assert.Equal(SocialSupportPlanner.TTA_SERENADE, planner.ChooseSupportTta(musician, true, available, 4, 0.1));
            planner.RecordDispatch(4, musician.NpcId, SocialSupportPlanner.TTA_SERENADE, simTick: 100, nowRealTs: t0);
            Assert.True(planner.HasSerenadedThisVisit(musician.NpcId));

            // Round 1 finishes with Social still low (20 < 90) -> session continues with short pause (45..90 ticks).
            Assert.True(planner.OnRoundCompleted(4, humanSocialNow: 20, simTick: 400, nowRealTs: t0, randomUnit01: 0.5));
            Assert.True(planner.TryGetActiveSession(4, out uint activeNpc, out bool inFlight, out long nextTick, out int rounds, out _));
            Assert.Equal(musician.NpcId, activeNpc);
            Assert.False(inFlight);
            Assert.Equal(1, rounds);
            Assert.InRange(nextTick, 400 + SocialSupportPlanner.SESSION_ROUND_PAUSE_MIN_TICKS, 400 + SocialSupportPlanner.SESSION_ROUND_PAUSE_MAX_TICKS);

            // Round 2: Same musician cannot repeat Serenade, so chooses Applaud.
            Assert.Equal(SocialSupportPlanner.TTA_APPLAUD, planner.ChooseSupportTta(musician, true, available, 4, 0.1));
            planner.RecordDispatch(4, musician.NpcId, SocialSupportPlanner.TTA_APPLAUD, simTick: nextTick, nowRealTs: t0);
            Assert.True(planner.TryGetActiveSession(4, out activeNpc, out inFlight, out _, out rounds, out _));
            Assert.Equal(musician.NpcId, activeNpc);
            Assert.True(inFlight);
            Assert.Equal(2, rounds);

            // Still below 90 (89) -> continues.
            Assert.True(planner.OnRoundCompleted(4, humanSocialNow: 89, simTick: 700, nowRealTs: t0, randomUnit01: 0.0));

            // Final round reaches 90 -> closes session and applies long cooldowns.
            planner.RecordDispatch(4, musician.NpcId, SocialSupportPlanner.TTA_APPLAUD, simTick: 750, nowRealTs: t0);
            Assert.False(planner.OnRoundCompleted(4, humanSocialNow: 90, simTick: 950, nowRealTs: t0));
            Assert.False(planner.HasActiveSupportForHuman(4));
            Assert.False(planner.IsNpcEligibleByCooldown(musician.NpcId, simTick: 950 + 100));
            Assert.False(planner.IsHumanCooldownReady(4, 0, simTick: 950 + 100, nowRealTs: t0 + 30 * Stopwatch.Frequency));
        }

        [Fact]
        public void SocialSupportSession_StopsAtMaxRoundsCap_AndAppliesLongCooldowns()
        {
            var planner = new SocialSupportPlanner { MinRealSecondsBetweenSupport = 0.0 };
            long t0 = Stopwatch.Frequency * 100;

            for (int r = 1; r <= SocialSupportPlanner.SESSION_MAX_ROUNDS; r++)
            {
                planner.RecordDispatch(4, 20, SocialSupportPlanner.TTA_APPLAUD, simTick: r * 100, nowRealTs: t0);
                bool continues = planner.OnRoundCompleted(4, humanSocialNow: 40, simTick: r * 100 + 50, nowRealTs: t0);
                if (r < SocialSupportPlanner.SESSION_MAX_ROUNDS)
                    Assert.True(continues);
                else
                    Assert.False(continues);
            }

            Assert.False(planner.HasActiveSupportForHuman(4));
            Assert.False(planner.IsNpcEligibleByCooldown(20, simTick: 1000));
        }

        [Fact]
        public void SocialSupportSession_AbortsCleanlyOnCriticalNpcNeedOrReclaim()
        {
            Assert.False(SocialSupportPlanner.HasCriticalNpcNeed(-50, -50, -50, -50));
            Assert.True(SocialSupportPlanner.HasCriticalNpcNeed(-51, 50, 50, 50));
            Assert.True(SocialSupportPlanner.HasCriticalNpcNeed(50, -51, 50, 50));
            Assert.True(SocialSupportPlanner.HasCriticalNpcNeed(50, 50, -51, 50));
            Assert.True(SocialSupportPlanner.HasCriticalNpcNeed(50, 50, 50, -51));

            var planner = new SocialSupportPlanner { MinRealSecondsBetweenSupport = 20.0 };
            long t0 = Stopwatch.Frequency * 100;
            planner.RecordDispatch(4, 30, SocialSupportPlanner.TTA_APPLAUD, simTick: 100, nowRealTs: t0);
            Assert.True(planner.IsNpcInActiveSession(30));

            planner.AbortSessionForNpc(30, simTick: 250, nowRealTs: t0);

            Assert.False(planner.IsNpcInActiveSession(30));
            Assert.False(planner.HasActiveSupportForHuman(4));
            Assert.False(planner.IsNpcEligibleByCooldown(30, simTick: 250 + 100));
            Assert.False(planner.IsHumanCooldownReady(4, 0, simTick: 250 + 100, nowRealTs: t0 + 30 * Stopwatch.Frequency));
        }

        [Fact]
        public void RankEmitters_PrioritizesResidentFriendThenVisitorFriendThenResidentThenVisitor()
        {
            var candidates = new[]
            {
                new SocialSupportPlanner.EmitterCandidate(1, isLotResident: false, str: 10, creativity: 100, distSq: 1),
                new SocialSupportPlanner.EmitterCandidate(2, isLotResident: true, str: 10, creativity: 100, distSq: 4),
                new SocialSupportPlanner.EmitterCandidate(3, isLotResident: false, str: 50, creativity: 100, distSq: 9),
                new SocialSupportPlanner.EmitterCandidate(4, isLotResident: true, str: 50, creativity: 100, distSq: 16),
                new SocialSupportPlanner.EmitterCandidate(5, isLotResident: true, str: -1, creativity: 900, distSq: 1),
                new SocialSupportPlanner.EmitterCandidate(6, isLotResident: true, str: 90, creativity: 900, distSq: 145),
            };

            var ranked = SocialSupportPlanner.RankEmitters(candidates);
            Assert.Equal(4, ranked.Count);
            Assert.Equal(4u, ranked[0].NpcId);
            Assert.Equal(3u, ranked[1].NpcId);
            Assert.Equal(2u, ranked[2].NpcId);
            Assert.Equal(1u, ranked[3].NpcId);
        }

        [Fact]
        public void ChooseSupportTta_EnforcesMusicianCreativityStrAndOneSerenadePerVisit()
        {
            var planner = new SocialSupportPlanner();
            var available = new List<ushort>
            {
                SocialSupportPlanner.TTA_SERENADE,
                SocialSupportPlanner.TTA_APPLAUD,
                SocialSupportPlanner.TTA_LAUGH,
                49, 50, 60, 61, 155, 156,
            };

            var musician = new SocialSupportPlanner.EmitterCandidate(10, true, str: 40, creativity: 800, distSq: 4);
            var lowCreativity = new SocialSupportPlanner.EmitterCandidate(11, true, str: 60, creativity: 799, distSq: 4);
            var lowStr = new SocialSupportPlanner.EmitterCandidate(12, true, str: 39, creativity: 900, distSq: 4);

            // Below Creativity 800 or STR 40 -> never Serenade.
            Assert.Equal(SocialSupportPlanner.TTA_APPLAUD, planner.ChooseSupportTta(lowCreativity, false, available, 4, 0.1));
            Assert.Equal(SocialSupportPlanner.TTA_APPLAUD, planner.ChooseSupportTta(lowStr, false, available, 4, 0.1));

            // Musician picks Serenade once per visit, then falls back to Applaud.
            Assert.Equal(SocialSupportPlanner.TTA_SERENADE, planner.ChooseSupportTta(musician, false, available, 4, 0.5));
            planner.RecordDispatch(4, musician.NpcId, SocialSupportPlanner.TTA_SERENADE, simTick: 100, nowRealTs: Stopwatch.GetTimestamp());
            Assert.True(planner.HasSerenadedThisVisit(musician.NpcId));
            Assert.Equal(SocialSupportPlanner.TTA_APPLAUD, planner.ChooseSupportTta(musician, false, available, 4, 0.1));

            // Non-whitelisted only -> returns 0.
            Assert.Equal(0, planner.ChooseSupportTta(musician, false, new ushort[] { 49, 50, 60, 61, 155 }, 4, 0.1));
        }

        [Theory]
        [InlineData("read a book", true)]
        [InlineData("read", true)]
        [InlineData("study cooking", false)]
        [InlineData("study mechanical", false)]
        [InlineData("play piano", false)]
        [InlineData("", false)]
        public void IsLeisureReadingInteraction_DistinguishesLeisureFromStudy(string normName, bool expected)
        {
            Assert.Equal(expected, NpcAutonomyBrain.IsLeisureReadingInteraction(normName));
        }

        [Fact]
        public void GroupDiversityAndProximity_DampenReadingAndCrowdsButSpareVitals()
        {
            float vital = NpcAutonomyBrain.ComputeGroupActivityDiversityMultiplier("toilet", recentLotCount: 5, activeConcurrentCount: 5);
            Assert.Equal(1.0f, vital);

            float fresh = NpcAutonomyBrain.ComputeGroupActivityDiversityMultiplier("piano", recentLotCount: 0, activeConcurrentCount: 0);
            float busy = NpcAutonomyBrain.ComputeGroupActivityDiversityMultiplier("piano", recentLotCount: 2, activeConcurrentCount: 1);
            Assert.True(busy < fresh);

            float read0 = NpcAutonomyBrain.ComputeGroupActivityDiversityMultiplier("read_book", 0, 0);
            float read1 = NpcAutonomyBrain.ComputeGroupActivityDiversityMultiplier("read_book", 0, 1);
            float read2 = NpcAutonomyBrain.ComputeGroupActivityDiversityMultiplier("read_book", 0, 2);
            Assert.True(read1 < read0 * 0.5f);
            Assert.True(read2 < read1 * 0.3f);

            Assert.Equal(1.0f, NpcAutonomyBrain.ComputeProximityCrowdMultiplier(nearbyNpcCount: 4, isUrgentVitalNeed: true));
            Assert.Equal(1.0f, NpcAutonomyBrain.ComputeProximityCrowdMultiplier(nearbyNpcCount: 0, isUrgentVitalNeed: false));
            Assert.True(NpcAutonomyBrain.ComputeProximityCrowdMultiplier(nearbyNpcCount: 3, isUrgentVitalNeed: false) < 0.6f);
        }

        [Fact]
        public void ShouldYieldSoleResourceToHuman_ProtectsSingleFreeToiletAndFridge()
        {
            Assert.True(NpcAutonomyBrain.ShouldYieldSoleResourceToHuman(
                isPlayerFreeWill: false, isToilet: true, isFridge: false,
                freeToiletCount: 1, freeFridgeCount: 2, bladder: 0, hunger: 50, hasHumanOnLot: true));
            Assert.False(NpcAutonomyBrain.ShouldYieldSoleResourceToHuman(
                isPlayerFreeWill: false, isToilet: true, isFridge: false,
                freeToiletCount: 1, freeFridgeCount: 2, bladder: -30, hunger: 50, hasHumanOnLot: true));
            Assert.False(NpcAutonomyBrain.ShouldYieldSoleResourceToHuman(
                isPlayerFreeWill: false, isToilet: true, isFridge: false,
                freeToiletCount: 2, freeFridgeCount: 2, bladder: 0, hunger: 50, hasHumanOnLot: true));
            Assert.True(NpcAutonomyBrain.ShouldYieldSoleResourceToHuman(
                isPlayerFreeWill: false, isToilet: false, isFridge: true,
                freeToiletCount: 2, freeFridgeCount: 1, bladder: 50, hunger: 10, hasHumanOnLot: true));
            Assert.False(NpcAutonomyBrain.ShouldYieldSoleResourceToHuman(
                isPlayerFreeWill: true, isToilet: true, isFridge: false,
                freeToiletCount: 1, freeFridgeCount: 1, bladder: 50, hunger: 50, hasHumanOnLot: true));
        }

        [Fact]
        public void AdaptiveBrainEvalIntervalMs_ScalesWithWaitingCrowd()
        {
            Assert.Equal(0.0, LotNpcManager.GetAdaptiveBrainEvalIntervalMs(12, 0.0));
            Assert.Equal(300.0, LotNpcManager.GetAdaptiveBrainEvalIntervalMs(1, 300.0));
            Assert.Equal(300.0, LotNpcManager.GetAdaptiveBrainEvalIntervalMs(4, 300.0));
            Assert.Equal(150.0, LotNpcManager.GetAdaptiveBrainEvalIntervalMs(5, 300.0));
            Assert.Equal(150.0, LotNpcManager.GetAdaptiveBrainEvalIntervalMs(9, 300.0));
            Assert.Equal(100.0, LotNpcManager.GetAdaptiveBrainEvalIntervalMs(10, 300.0));
            Assert.Equal(100.0, LotNpcManager.GetAdaptiveBrainEvalIntervalMs(14, 300.0));
        }

        [Fact]
        public void PlayerFreeWill_BedWakeup_ThresholdIs90AndProtectsManualSleep()
        {
            Assert.False(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 400, isLeisureOrSkillAction: false,
                bladder: 40, hunger: 40, energy: 85, hygiene: 40, fun: 40,
                currentlyAddressingUrgentNeed: true, out _,
                isSleepingOrBedAction: true));

            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 400, isLeisureOrSkillAction: false,
                bladder: 40, hunger: 40, energy: 90, hygiene: 40, fun: 40,
                currentlyAddressingUrgentNeed: true, out string reason90,
                isSleepingOrBedAction: true));
            Assert.Equal("energy_full", reason90);

            Assert.True(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: true, elapsedSimTicks: 400, isLeisureOrSkillAction: false,
                bladder: 40, hunger: 40, energy: 95, hygiene: 40, fun: 40,
                currentlyAddressingUrgentNeed: true, out string reason95,
                isSleepingOrBedAction: true));
            Assert.Equal("energy_full", reason95);

            Assert.False(NpcAutonomyBrain.ShouldCancelPlayerFreeWillAction(
                isAutoAction: false, elapsedSimTicks: 5000, isLeisureOrSkillAction: false,
                bladder: 40, hunger: 40, energy: 100, hygiene: 40, fun: 40,
                currentlyAddressingUrgentNeed: true, out _,
                isSleepingOrBedAction: true));
        }
    }
}
