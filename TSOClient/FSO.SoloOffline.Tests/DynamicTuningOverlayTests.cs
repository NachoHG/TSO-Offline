using FSO.Common;
using FSO.Common.Model;
using FSO.Server.Servers.Lot.Domain;
using System.Collections.Generic;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Trait("Level", "Unit")]
    public class DynamicTuningOverlayTests
    {
        [Fact]
        public void BuildEffectiveTuning_AppliesSkillFriendshipAndSoloPenalty_WithoutMutatingBaseOrIncome()
        {
            var baseEntries = new List<DynTuningEntry>
            {
                new() { tuning_type = "skillobjects.iff", tuning_table = 4, tuning_index = 0, value = 100 },
                new() { tuning_type = "income_mul", tuning_table = 0, tuning_index = 0, value = 100 },
            };

            var soloCfg = new SoloOfflineConfig
            {
                FriendshipGainMultiplier = 3,
                SkillGainMultiplier = 2,
                RemoveSoloSkillPenalty = true
            };

            var effective = LotContainer.BuildEffectiveTuning(
                baseEntries,
                isSoloOffline: true,
                clientCount: 1,
                jobLot: false,
                soloCfg: soloCfg,
                skillObjectsGlobal: null,
                out bool soloActive,
                out int friendMul,
                out int skillMul,
                out bool removeSoloPenalty);

            Assert.True(soloActive);
            Assert.Equal(3, friendMul);
            Assert.Equal(2, skillMul);
            Assert.True(removeSoloPenalty);

            // BaseTuningEntries must remain untouched.
            Assert.Equal(2, baseEntries.Count);
            Assert.Equal(100, baseEntries[0].value);
            Assert.Equal(100, baseEntries[1].value);

            // Friendship gain multiplier overlay.
            Assert.Equal(3f, effective.GetTuning(
                SoloOfflineConfig.TUNING_TYPE_SOLO_OFFLINE,
                SoloOfflineConfig.TUNING_TABLE_PACING,
                SoloOfflineConfig.TUNING_INDEX_FRIENDSHIP_MUL));

            // Skill timings scaled by 1/2 (400 -> 200, 7800 -> 3900; global above-10 800 -> 400).
            Assert.Equal(200f, effective.GetTuning("skillobjects.iff", 8, 0));
            Assert.Equal(3900f, effective.GetTuning("skillobjects.iff", 8, 10));
            Assert.Equal(400f, effective.GetTuning("global.iff", 29, 1));

            // Solo skill pal penalty moved into slot 0 (0+12+12+22+22+7 = 75).
            Assert.Equal(75f, effective.GetTuning("skillobjects.iff", 6, 0));
            for (int i = 1; i < 6; i++)
            {
                Assert.Equal(0f, effective.GetTuning("skillobjects.iff", 6, i));
            }

            // Money payout tables must remain completely untouched.
            Assert.Equal(100f, effective.GetTuning("skillobjects.iff", 4, 0));
            Assert.Equal(100f, effective.GetTuning("income_mul", 0, 0));
        }

        [Fact]
        public void BuildEffectiveTuning_RespectsExistingEventsJsonSoloSlot0()
        {
            var baseEntries = new List<DynTuningEntry>
            {
                new() { tuning_type = "skillobjects.iff", tuning_table = 6, tuning_index = 0, value = 90 }
            };

            var soloCfg = new SoloOfflineConfig
            {
                FriendshipGainMultiplier = 2,
                SkillGainMultiplier = 2,
                RemoveSoloSkillPenalty = true
            };

            var effective = LotContainer.BuildEffectiveTuning(
                baseEntries,
                isSoloOffline: true,
                clientCount: 1,
                jobLot: false,
                soloCfg: soloCfg,
                skillObjectsGlobal: null,
                out _,
                out _,
                out _,
                out _);

            Assert.Equal(90f, effective.GetTuning("skillobjects.iff", 6, 0));
            Assert.Equal(90, baseEntries[0].value);
        }

        [Theory]
        [InlineData(true, 2)]
        [InlineData(false, 1)]
        public void BuildEffectiveTuning_DisabledWhenMultiplayerOrNotSoloOffline(bool isSoloOffline, int clientCount)
        {
            var baseEntries = new List<DynTuningEntry>
            {
                new() { tuning_type = "income_mul", tuning_table = 0, tuning_index = 0, value = 100 }
            };

            var soloCfg = new SoloOfflineConfig
            {
                FriendshipGainMultiplier = 3,
                SkillGainMultiplier = 3,
                RemoveSoloSkillPenalty = true
            };

            var effective = LotContainer.BuildEffectiveTuning(
                baseEntries,
                isSoloOffline: isSoloOffline,
                clientCount: clientCount,
                jobLot: false,
                soloCfg: soloCfg,
                skillObjectsGlobal: null,
                out bool soloActive,
                out int friendMul,
                out int skillMul,
                out bool removeSoloPenalty);

            Assert.False(soloActive);
            Assert.Equal(1, friendMul);
            Assert.Equal(1, skillMul);
            Assert.False(removeSoloPenalty);
            Assert.Null(effective.GetTuning(
                SoloOfflineConfig.TUNING_TYPE_SOLO_OFFLINE,
                SoloOfflineConfig.TUNING_TABLE_PACING,
                SoloOfflineConfig.TUNING_INDEX_FRIENDSHIP_MUL));
            Assert.Null(effective.GetTuning("skillobjects.iff", 8, 0));
            Assert.Null(effective.GetTuning("skillobjects.iff", 6, 0));
            Assert.Equal(100f, effective.GetTuning("income_mul", 0, 0));
        }

        [Fact]
        public void BuildEffectiveTuning_JobLotSkipsSkillOverrides()
        {
            var baseEntries = new List<DynTuningEntry>();
            var soloCfg = new SoloOfflineConfig
            {
                FriendshipGainMultiplier = 2,
                SkillGainMultiplier = 3,
                RemoveSoloSkillPenalty = true
            };

            var effective = LotContainer.BuildEffectiveTuning(
                baseEntries,
                isSoloOffline: true,
                clientCount: 1,
                jobLot: true,
                soloCfg: soloCfg,
                skillObjectsGlobal: null,
                out bool soloActive,
                out int friendMul,
                out int skillMul,
                out _);

            Assert.True(soloActive);
            Assert.Equal(2, friendMul);
            Assert.Equal(3, skillMul);
            Assert.Equal(2f, effective.GetTuning(
                SoloOfflineConfig.TUNING_TYPE_SOLO_OFFLINE,
                SoloOfflineConfig.TUNING_TABLE_PACING,
                SoloOfflineConfig.TUNING_INDEX_FRIENDSHIP_MUL));
            Assert.Null(effective.GetTuning("skillobjects.iff", 8, 0));
            Assert.Null(effective.GetTuning("skillobjects.iff", 6, 0));
        }
    }
}
