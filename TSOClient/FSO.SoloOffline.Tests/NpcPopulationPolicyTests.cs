using FSO.Common;
using FSO.Common.Enum;
using FSO.Server.Servers.Lot.Domain;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Trait("Level", "Unit")]
    public class NpcPopulationPolicyTests
    {
        [Theory]
        [InlineData(LotCategory.residence, NpcDensity.Normal, 2)]
        [InlineData(LotCategory.residence, NpcDensity.Animado, 4)]
        [InlineData(LotCategory.residence, NpcDensity.Lleno, 6)]
        [InlineData(LotCategory.none, NpcDensity.Normal, 2)]
        [InlineData(LotCategory.money, NpcDensity.Normal, 4)]
        [InlineData(LotCategory.money, NpcDensity.Animado, 7)]
        [InlineData(LotCategory.money, NpcDensity.Lleno, 11)]
        [InlineData(LotCategory.skills, NpcDensity.Normal, 4)]
        [InlineData(LotCategory.skills, NpcDensity.Animado, 7)]
        [InlineData(LotCategory.skills, NpcDensity.Lleno, 11)]
        [InlineData(LotCategory.entertainment, NpcDensity.Normal, 4)]
        [InlineData(LotCategory.entertainment, NpcDensity.Animado, 9)]
        [InlineData(LotCategory.entertainment, NpcDensity.Lleno, 14)]
        [InlineData(LotCategory.welcome, NpcDensity.Lleno, 14)]
        [InlineData(LotCategory.games, NpcDensity.Lleno, 14)]
        [InlineData(LotCategory.community, NpcDensity.Lleno, 14)]
        [InlineData(LotCategory.romance, NpcDensity.Normal, 4)]
        [InlineData(LotCategory.romance, NpcDensity.Animado, 7)]
        [InlineData(LotCategory.romance, NpcDensity.Lleno, 10)]
        [InlineData(LotCategory.services, NpcDensity.Lleno, 10)]
        [InlineData(LotCategory.shopping, NpcDensity.Lleno, 10)]
        [InlineData(LotCategory.offbeat, NpcDensity.Lleno, 10)]
        public void ComputeEffectiveNpcSlots_OneHuman_MatchesDesignTable(
            LotCategory category,
            NpcDensity density,
            int expected)
        {
            int actual = NpcPopulationPolicy.ComputeEffectiveNpcSlots(category, density, humanCount: 1, currentHour: 12);
            Assert.Equal(expected, actual);
        }

        [Theory]
        [InlineData(LotCategory.entertainment, NpcDensity.Lleno, 0, 0)]
        [InlineData(LotCategory.entertainment, NpcDensity.Lleno, 1, 14)]
        [InlineData(LotCategory.entertainment, NpcDensity.Lleno, 2, 13)]
        [InlineData(LotCategory.entertainment, NpcDensity.Lleno, 6, 9)]
        [InlineData(LotCategory.entertainment, NpcDensity.Lleno, 15, 0)]
        [InlineData(LotCategory.entertainment, NpcDensity.Lleno, 24, 0)]
        [InlineData(LotCategory.residence, NpcDensity.Animado, 2, 3)]
        [InlineData(LotCategory.residence, NpcDensity.Animado, 6, 0)]
        [InlineData(LotCategory.skills, NpcDensity.Animado, 2, 6)]
        [InlineData(LotCategory.skills, NpcDensity.Animado, 8, 0)]
        public void ComputeNpcSlots_AdaptsToMultipleHumans_AndNeverExceedsBounds(
            LotCategory category,
            NpcDensity density,
            int humanCount,
            int expected)
        {
            int target = NpcPopulationPolicy.GetTargetOccupancy(category, density);
            int slots = NpcPopulationPolicy.ComputeNpcSlots(target, humanCount);
            Assert.InRange(slots, 0, NpcPopulationPolicy.MAX_NPCS_CAP);
            Assert.Equal(expected, slots);
        }

        [Theory]
        [InlineData(LotCategory.entertainment, NpcDensity.Normal, 3, 2)]
        [InlineData(LotCategory.entertainment, NpcDensity.Animado, 3, 5)]
        [InlineData(LotCategory.entertainment, NpcDensity.Lleno, 3, 7)]
        [InlineData(LotCategory.skills, NpcDensity.Animado, 4, 4)]
        [InlineData(LotCategory.skills, NpcDensity.Lleno, 5, 6)]
        public void ComputeEffectiveNpcSlots_CommunityLateNight_HalvesRoundedUp(
            LotCategory category,
            NpcDensity density,
            int hour,
            int expected)
        {
            Assert.Equal(expected, NpcPopulationPolicy.ComputeEffectiveNpcSlots(category, density, 1, hour));
        }

        [Fact]
        public void ComputeEffectiveNpcSlots_RespectsObjectCapacityAndManualLegacyCaps()
        {
            // Very sparse entertainment lot (4 usable objects) floors at Normal (4), never 14.
            Assert.Equal(4, NpcPopulationPolicy.ComputeEffectiveNpcSlots(
                LotCategory.entertainment, NpcDensity.Lleno, humanCount: 1, currentHour: 12, usableObjectCount: 4));

            // 16 usable objects -> cap 8.
            Assert.Equal(8, NpcPopulationPolicy.ComputeEffectiveNpcSlots(
                LotCategory.entertainment, NpcDensity.Lleno, humanCount: 1, currentHour: 12, usableObjectCount: 16));

            // Legacy default 4 does not override Animado/Lleno.
            Assert.Equal(14, NpcPopulationPolicy.ComputeEffectiveNpcSlots(
                LotCategory.entertainment, NpcDensity.Lleno, humanCount: 1, currentHour: 12, configuredCommunityCap: 4));

            // Custom manual override (e.g. 0 or 3) is respected.
            Assert.Equal(0, NpcPopulationPolicy.ComputeEffectiveNpcSlots(
                LotCategory.entertainment, NpcDensity.Lleno, humanCount: 1, currentHour: 12, configuredCommunityCap: 0));
            Assert.Equal(3, NpcPopulationPolicy.ComputeEffectiveNpcSlots(
                LotCategory.entertainment, NpcDensity.Lleno, humanCount: 1, currentHour: 12, configuredCommunityCap: 3));
            Assert.Equal(1, NpcPopulationPolicy.ComputeEffectiveNpcSlots(
                LotCategory.residence, NpcDensity.Animado, humanCount: 1, currentHour: 12, configuredResidentialCap: 1));
        }

        [Fact]
        public void GetMaxResidentSlots_ReservesAtLeastOneVisitorSlotInAnimadoAndLleno()
        {
            Assert.Equal(0, NpcPopulationPolicy.GetMaxResidentSlots(0, NpcDensity.Animado));
            Assert.Equal(1, NpcPopulationPolicy.GetMaxResidentSlots(1, NpcDensity.Animado));
            Assert.Equal(4, NpcPopulationPolicy.GetMaxResidentSlots(4, NpcDensity.Normal));
            Assert.Equal(3, NpcPopulationPolicy.GetMaxResidentSlots(4, NpcDensity.Animado));
            Assert.Equal(13, NpcPopulationPolicy.GetMaxResidentSlots(14, NpcDensity.Lleno));
        }

        [Fact]
        public void StaggeredIntervalsAndVisitDuration_MatchDesignRanges()
        {
            Assert.Equal((150, 300), NpcPopulationPolicy.GetNextVisitorSpawnIntervalTicks(0, 14));
            Assert.Equal((150, 300), NpcPopulationPolicy.GetNextVisitorSpawnIntervalTicks(6, 14));
            Assert.Equal((450, 900), NpcPopulationPolicy.GetNextVisitorSpawnIntervalTicks(7, 14));
            Assert.Equal((450, 900), NpcPopulationPolicy.GetNextVisitorSpawnIntervalTicks(13, 14));

            long minVisit = NpcPopulationPolicy.ComputeVisitDurationTicks(240, 150, 0.0);
            long maxVisit = NpcPopulationPolicy.ComputeVisitDurationTicks(240, 150, 1.0);
            Assert.Equal(144 * 150, minVisit);
            Assert.Equal(336 * 150, maxVisit);
        }

        [Fact]
        public void VisitorWeighting_FavorsFriendsAndDownweightsRecent()
        {
            double bestFriend = NpcPopulationPolicy.ComputeVisitorWeight(80, wasRecentlyOnLot: false);
            double friend = NpcPopulationPolicy.ComputeVisitorWeight(25, wasRecentlyOnLot: false);
            double neutral = NpcPopulationPolicy.ComputeVisitorWeight(0, wasRecentlyOnLot: false);
            double enemy = NpcPopulationPolicy.ComputeVisitorWeight(-40, wasRecentlyOnLot: false);
            double recentNeutral = NpcPopulationPolicy.ComputeVisitorWeight(0, wasRecentlyOnLot: true);

            Assert.True(bestFriend > friend);
            Assert.True(friend > neutral);
            Assert.True(neutral > enemy);
            Assert.True(recentNeutral < neutral);

            Assert.Equal(0, NpcPopulationPolicy.SelectWeightedIndex([1.0, 3.0], 0.0));
            Assert.Equal(1, NpcPopulationPolicy.SelectWeightedIndex([1.0, 3.0], 0.5));
        }

        [Fact]
        public void NaturalActivityDuration_ProtectsCoopMirroringAndMaintenance()
        {
            Assert.Equal((1200, 3000), NpcAutonomyBrain.GetNaturalDurationRangeTicks(NpcActivityDurationKind.Leisure));
            Assert.Equal((2700, 5400), NpcAutonomyBrain.GetNaturalDurationRangeTicks(NpcActivityDurationKind.Skill));
            Assert.Equal((0, 0), NpcAutonomyBrain.GetNaturalDurationRangeTicks(NpcActivityDurationKind.None));

            Assert.False(NpcAutonomyBrain.ShouldEndNaturalActivity(NpcActivityDurationKind.Leisure, 5000, 1500, isCoopBot: true, false, false));
            Assert.False(NpcAutonomyBrain.ShouldEndNaturalActivity(NpcActivityDurationKind.Skill, 5000, 3000, false, isMirroringHuman: true, false));
            Assert.False(NpcAutonomyBrain.ShouldEndNaturalActivity(NpcActivityDurationKind.Leisure, 5000, 1500, false, false, isMaintenanceOrAskFood: true));
            Assert.False(NpcAutonomyBrain.ShouldEndNaturalActivity(NpcActivityDurationKind.None, 5000, 1500, false, false, false));
            Assert.False(NpcAutonomyBrain.ShouldEndNaturalActivity(NpcActivityDurationKind.Leisure, 1499, 1500, false, false, false));
            Assert.True(NpcAutonomyBrain.ShouldEndNaturalActivity(NpcActivityDurationKind.Leisure, 1500, 1500, false, false, false));
            Assert.True(NpcAutonomyBrain.ShouldEndNaturalActivity(NpcActivityDurationKind.Skill, 3000, 3000, false, false, false));
        }
    }
}
