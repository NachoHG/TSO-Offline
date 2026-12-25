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

        private volatile bool _autoPauseInBuyBuild = true;
        private volatile bool _enableNpcNeighbors = true;
        private volatile bool _npcAllowSocialInit = true;
        private volatile bool _enablePlayerFreeWill = false;
        private volatile bool _enableLotOwnerNpcs = true;

        [JsonProperty("autoPauseInBuyBuild")]
        public bool AutoPauseInBuyBuild
        {
            get => _autoPauseInBuyBuild;
            set => _autoPauseInBuyBuild = value;
        }

        [JsonProperty("enableNpcNeighbors")]
        public bool EnableNpcNeighbors
        {
            get => _enableNpcNeighbors;
            set => _enableNpcNeighbors = value;
        }

        [JsonProperty("npcCatalogSize")]
        public int NpcCatalogSize { get; set; } = 8;

        [JsonProperty("maxNpcsOnResidentialLot")]
        public int MaxNpcsOnResidentialLot { get; set; } = 2;

        [JsonProperty("maxNpcsOnCommunityLot")]
        public int MaxNpcsOnCommunityLot { get; set; } = 4;

        [JsonProperty("npcVisitDurationMinutes")]
        public int NpcVisitDurationMinutes { get; set; } = 240;

        [JsonProperty("npcAllowSocialInit")]
        public bool NpcAllowSocialInit
        {
            get => _npcAllowSocialInit;
            set => _npcAllowSocialInit = value;
        }

        [JsonProperty("enablePlayerFreeWill")]
        public bool EnablePlayerFreeWill
        {
            get => _enablePlayerFreeWill;
            set => _enablePlayerFreeWill = value;
        }

        [JsonProperty("enableLotOwnerNpcs")]
        public bool EnableLotOwnerNpcs
        {
            get => _enableLotOwnerNpcs;
            set => _enableLotOwnerNpcs = value;
        }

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
                EnableLotOwnerNpcs = EnableLotOwnerNpcs,
            };
        }
    }
}
