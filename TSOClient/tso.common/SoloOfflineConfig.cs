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
        public const string TUNING_TYPE_SOLO_OFFLINE = "solo_offline";
        public const int TUNING_TABLE_PACING = 0;
        public const int TUNING_INDEX_FRIENDSHIP_MUL = 0;

        public static int ClampPacingMultiplier(int value)
        {
            if (value <= 1) return 1;
            if (value >= 3) return 3;
            return 2;
        }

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
        private volatile bool _enableResidentLotMaintenance = true;
        private volatile bool _enableCoopBots = true;
        private volatile bool _enableUnifiedOfflineClock = true;
        private volatile int _friendshipGainMultiplier = 2;
        private volatile int _skillGainMultiplier = 2;
        private volatile bool _removeSoloSkillPenalty = true;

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

        [JsonProperty("enableResidentLotMaintenance")]
        public bool EnableResidentLotMaintenance
        {
            get => _enableResidentLotMaintenance;
            set => _enableResidentLotMaintenance = value;
        }

        [JsonProperty("enableCoopBots")]
        public bool EnableCoopBots
        {
            get => _enableCoopBots;
            set => _enableCoopBots = value;
        }

        [JsonProperty("enableUnifiedOfflineClock")]
        public bool EnableUnifiedOfflineClock
        {
            get => _enableUnifiedOfflineClock;
            set => _enableUnifiedOfflineClock = value;
        }

        [JsonProperty("friendshipGainMultiplier")]
        public int FriendshipGainMultiplier
        {
            get => _friendshipGainMultiplier;
            set => _friendshipGainMultiplier = ClampPacingMultiplier(value);
        }

        [JsonProperty("skillGainMultiplier")]
        public int SkillGainMultiplier
        {
            get => _skillGainMultiplier;
            set => _skillGainMultiplier = ClampPacingMultiplier(value);
        }

        [JsonProperty("removeSoloSkillPenalty")]
        public bool RemoveSoloSkillPenalty
        {
            get => _removeSoloSkillPenalty;
            set => _removeSoloSkillPenalty = value;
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
                EnableResidentLotMaintenance = EnableResidentLotMaintenance,
                EnableCoopBots = EnableCoopBots,
                EnableUnifiedOfflineClock = EnableUnifiedOfflineClock,
                FriendshipGainMultiplier = FriendshipGainMultiplier,
                SkillGainMultiplier = SkillGainMultiplier,
                RemoveSoloSkillPenalty = RemoveSoloSkillPenalty,
            };
        }
    }
}
