using FSO.Common;
using Newtonsoft.Json;
using Xunit;

namespace FSO.SoloOffline.Tests
{
    [Trait("Level", "Unit")]
    public class SoloOfflineConfigTests
    {
        [Fact]
        public void Defaults_MatchExpectedSoloOfflineSettings()
        {
            var cfg = new SoloOfflineConfig();

            Assert.True(cfg.Enabled);
            Assert.True(cfg.EnableSpeedControls);
            Assert.True(cfg.DisableMultiplayerTimeouts);
            Assert.True(cfg.AutoPauseInBuyBuild);
            Assert.True(cfg.EnableNpcNeighbors);
            Assert.Equal(28, cfg.NpcCatalogSize);
            Assert.Equal(NpcDensity.Animado, cfg.NpcDensity);
            Assert.True(cfg.NpcAllowSocialInit);
            Assert.True(cfg.EnableSocialSupport);
            Assert.False(cfg.EnablePlayerFreeWill);
            Assert.True(cfg.EnableLotOwnerNpcs);
            Assert.True(cfg.EnableResidentLotMaintenance);
            Assert.True(cfg.EnableCoopBots);
            Assert.True(cfg.EnableUnifiedOfflineClock);
            Assert.Equal(2, cfg.FriendshipGainMultiplier);
            Assert.Equal(2, cfg.SkillGainMultiplier);
            Assert.True(cfg.RemoveSoloSkillPenalty);
        }

        [Theory]
        [InlineData(-10, 1)]
        [InlineData(0, 1)]
        [InlineData(1, 1)]
        [InlineData(2, 2)]
        [InlineData(3, 3)]
        [InlineData(4, 3)]
        [InlineData(99, 3)]
        public void PacingMultipliers_ClampTo1Through3(int input, int expected)
        {
            Assert.Equal(expected, SoloOfflineConfig.ClampPacingMultiplier(input));

            var cfg = new SoloOfflineConfig
            {
                FriendshipGainMultiplier = input,
                SkillGainMultiplier = input
            };
            Assert.Equal(expected, cfg.FriendshipGainMultiplier);
            Assert.Equal(expected, cfg.SkillGainMultiplier);
        }

        [Theory]
        [InlineData(-5, NpcDensity.Normal)]
        [InlineData(0, NpcDensity.Normal)]
        [InlineData(1, NpcDensity.Normal)]
        [InlineData(2, NpcDensity.Normal)]
        public void NpcDensity_ClampHandlesInvalidValues_Normal(int _, NpcDensity expected)
        {
            Assert.Equal(expected, SoloOfflineConfig.ClampNpcDensity((NpcDensity)(-5)));
            Assert.Equal(NpcDensity.Normal, SoloOfflineConfig.ClampNpcDensity(NpcDensity.Normal));
            Assert.Equal(NpcDensity.Animado, SoloOfflineConfig.ClampNpcDensity(NpcDensity.Animado));
            Assert.Equal(NpcDensity.Lleno, SoloOfflineConfig.ClampNpcDensity(NpcDensity.Lleno));
            Assert.Equal(NpcDensity.Lleno, SoloOfflineConfig.ClampNpcDensity((NpcDensity)99));
        }

        [Fact]
        public void JsonSerialization_RoundTripAndClamping()
        {
            const string outOfRangeJson = """
                {
                  "enabled": true,
                  "enableSpeedControls": false,
                  "autoPauseInBuyBuild": false,
                  "enableNpcNeighbors": true,
                  "npcDensity": 99,
                  "enableSocialSupport": false,
                  "enableResidentLotMaintenance": false,
                  "enableCoopBots": false,
                  "enableUnifiedOfflineClock": true,
                  "friendshipGainMultiplier": 0,
                  "skillGainMultiplier": 5,
                  "removeSoloSkillPenalty": false
                }
                """;

            var parsed = JsonConvert.DeserializeObject<SoloOfflineConfig>(outOfRangeJson);
            Assert.NotNull(parsed);
            Assert.False(parsed.EnableSpeedControls);
            Assert.False(parsed.AutoPauseInBuyBuild);
            Assert.Equal(NpcDensity.Lleno, parsed.NpcDensity);
            Assert.False(parsed.EnableSocialSupport);
            Assert.False(parsed.EnableResidentLotMaintenance);
            Assert.False(parsed.EnableCoopBots);
            Assert.Equal(1, parsed.FriendshipGainMultiplier);
            Assert.Equal(3, parsed.SkillGainMultiplier);
            Assert.False(parsed.RemoveSoloSkillPenalty);

            string reserialized = JsonConvert.SerializeObject(parsed);
            var roundTrip = JsonConvert.DeserializeObject<SoloOfflineConfig>(reserialized);
            Assert.NotNull(roundTrip);
            Assert.Equal(parsed.EnableSpeedControls, roundTrip.EnableSpeedControls);
            Assert.Equal(parsed.NpcDensity, roundTrip.NpcDensity);
            Assert.Equal(parsed.EnableSocialSupport, roundTrip.EnableSocialSupport);
            Assert.Equal(parsed.EnableResidentLotMaintenance, roundTrip.EnableResidentLotMaintenance);
            Assert.Equal(parsed.EnableCoopBots, roundTrip.EnableCoopBots);
            Assert.Equal(parsed.FriendshipGainMultiplier, roundTrip.FriendshipGainMultiplier);
            Assert.Equal(parsed.SkillGainMultiplier, roundTrip.SkillGainMultiplier);
            Assert.Equal(parsed.RemoveSoloSkillPenalty, roundTrip.RemoveSoloSkillPenalty);
        }

        [Fact]
        public void Clone_ProducesIndependentDeepCopy()
        {
            var original = new SoloOfflineConfig();
            var clone = original.Clone();

            clone.Enabled = false;
            clone.EnableSpeedControls = false;
            clone.DisableMultiplayerTimeouts = false;
            clone.AutoPauseInBuyBuild = false;
            clone.EnableNpcNeighbors = false;
            clone.NpcCatalogSize = 35;
            clone.NpcDensity = NpcDensity.Lleno;
            clone.MaxNpcsOnResidentialLot = 5;
            clone.MaxNpcsOnCommunityLot = 7;
            clone.NpcVisitDurationMinutes = 60;
            clone.NpcAllowSocialInit = false;
            clone.EnableSocialSupport = false;
            clone.EnablePlayerFreeWill = true;
            clone.EnableLotOwnerNpcs = false;
            clone.EnableResidentLotMaintenance = false;
            clone.EnableCoopBots = false;
            clone.EnableUnifiedOfflineClock = false;
            clone.FriendshipGainMultiplier = 3;
            clone.SkillGainMultiplier = 1;
            clone.RemoveSoloSkillPenalty = false;

            Assert.True(original.Enabled);
            Assert.True(original.EnableSpeedControls);
            Assert.True(original.DisableMultiplayerTimeouts);
            Assert.True(original.AutoPauseInBuyBuild);
            Assert.True(original.EnableNpcNeighbors);
            Assert.Equal(28, original.NpcCatalogSize);
            Assert.Equal(NpcDensity.Animado, original.NpcDensity);
            Assert.Equal(2, original.MaxNpcsOnResidentialLot);
            Assert.Equal(4, original.MaxNpcsOnCommunityLot);
            Assert.Equal(240, original.NpcVisitDurationMinutes);
            Assert.True(original.NpcAllowSocialInit);
            Assert.True(original.EnableSocialSupport);
            Assert.False(original.EnablePlayerFreeWill);
            Assert.True(original.EnableLotOwnerNpcs);
            Assert.True(original.EnableResidentLotMaintenance);
            Assert.True(original.EnableCoopBots);
            Assert.True(original.EnableUnifiedOfflineClock);
            Assert.Equal(2, original.FriendshipGainMultiplier);
            Assert.Equal(2, original.SkillGainMultiplier);
            Assert.True(original.RemoveSoloSkillPenalty);
        }
    }
}
