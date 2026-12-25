using Newtonsoft.Json;

namespace FSO.Common
{
    /// <summary>
    /// Feature toggles for the single-player Solo Offline experience.
    /// All options are ignored when ArchiveConfigFlags.Offline or
    /// ArchiveConfigFlags.SoloOffline is not active (e.g. private multiplayer).
    /// </summary>
    public class SoloOfflineConfig
    {
        [JsonProperty("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonProperty("enableSpeedControls")]
        public bool EnableSpeedControls { get; set; } = true;

        [JsonProperty("disableMultiplayerTimeouts")]
        public bool DisableMultiplayerTimeouts { get; set; } = true;

        [JsonProperty("autoPauseInBuyBuild")]
        public bool AutoPauseInBuyBuild { get; set; } = true;

        [JsonProperty("enableNpcNeighbors")]
        public bool EnableNpcNeighbors { get; set; } = true;

        [JsonProperty("npcCatalogSize")]
        public int NpcCatalogSize { get; set; } = 8;

        [JsonProperty("maxNpcsOnResidentialLot")]
        public int MaxNpcsOnResidentialLot { get; set; } = 2;

        [JsonProperty("maxNpcsOnCommunityLot")]
        public int MaxNpcsOnCommunityLot { get; set; } = 4;

        [JsonProperty("npcVisitDurationMinutes")]
        public int NpcVisitDurationMinutes { get; set; } = 240;

        [JsonProperty("npcAllowSocialInit")]
        public bool NpcAllowSocialInit { get; set; } = true;

        [JsonProperty("enablePlayerFreeWill")]
        public bool EnablePlayerFreeWill { get; set; } = true;

        public SoloOfflineConfig Clone()
        {
            return new SoloOfflineConfig
            {
                Enabled = Enabled,
                EnableSpeedControls = EnableSpeedControls,
                DisableMultiplayerTimeouts = DisableMultiplayerTimeouts,
                AutoPauseInBuyBuild = AutoPauseInBuyBuild,
                EnableNpcNeighbors = EnableNpcNeighbors,
                NpcCatalogSize = NpcCatalogSize,
                MaxNpcsOnResidentialLot = MaxNpcsOnResidentialLot,
                MaxNpcsOnCommunityLot = MaxNpcsOnCommunityLot,
                NpcVisitDurationMinutes = NpcVisitDurationMinutes,
                NpcAllowSocialInit = NpcAllowSocialInit,
                EnablePlayerFreeWill = EnablePlayerFreeWill,
            };
        }
    }
}
