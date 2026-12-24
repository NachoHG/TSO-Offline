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

        public SoloOfflineConfig Clone()
        {
            return new SoloOfflineConfig
            {
                Enabled = Enabled,
                EnableSpeedControls = EnableSpeedControls,
                DisableMultiplayerTimeouts = DisableMultiplayerTimeouts,
                AutoPauseInBuyBuild = AutoPauseInBuyBuild,
            };
        }
    }
}
