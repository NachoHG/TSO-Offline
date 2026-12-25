using FSO.Client.UI.Controls;
using FSO.Client.UI.Framework;
using FSO.Common;
using Microsoft.Xna.Framework;
using System;

namespace FSO.Client.UI.Panels
{
    /// <summary>
    /// Compact real-time toggles dialog for Solo Offline mode.
    /// Changes apply immediately to the embedded server config and persist to archiveConfig.json.
    /// </summary>
    public class UISoloOfflineOptionsDialog : UIDialog
    {
        private readonly UIButton FreeWillCheck;
        private readonly UIButton NpcNeighborsCheck;
        private readonly UIButton NpcSocialInitCheck;
        private readonly UIButton AutoPauseCheck;
        private readonly UIButton LotOwnerNpcsCheck;
        private readonly UIButton ResidentMaintenanceCheck;
        private readonly UIButton CoopBotsCheck;
        private readonly UIButton UnifiedClockCheck;
        private readonly UIButton RemoveSoloSkillPenaltyCheck;
        private readonly UIButton FriendshipSpeedButton;
        private readonly UIButton SkillSpeedButton;
        private readonly UILabel NpcSocialInitLabel;
        private readonly UILabel LotOwnerNpcsLabel;
        private readonly UILabel ResidentMaintenanceLabel;
        private readonly UILabel CoopBotsLabel;

        public UISoloOfflineOptionsDialog() : base(UIDialogStyle.OK, true)
        {
            var events = FSOFacade.Controller?.ActiveServerConfig?.Events;
            string eventsNote = BuildEventsNote(events);
            bool hasEventsNote = !string.IsNullOrEmpty(eventsNote);

            SetSize(470, hasEventsNote ? 532 : 488);
            Caption = "Opciones de Solo Offline";

            var subtitle = new UILabel
            {
                Caption = "Se aplican al instante y se guardan automáticamente.",
                Position = new Vector2(26, 44),
            };
            subtitle.CaptionStyle = subtitle.CaptionStyle.Clone();
            subtitle.CaptionStyle.Size = 10;
            Add(subtitle);

            var checkboxTex = GetTexture(0x0000083600000001);

            (FreeWillCheck, _) = AddToggleRow(
                checkboxTex,
                72,
                "Libre albedrío de mi Sim",
                "Tu Sim elegirá acciones automáticamente tras ~19 s inactivo (sin interrumpir órdenes manuales).",
                () => ApplyToggle(c => c.EnablePlayerFreeWill = !c.EnablePlayerFreeWill));

            (NpcNeighborsCheck, _) = AddToggleRow(
                checkboxTex,
                102,
                "Vecinos NPC autónomos",
                "Activa visitas de vecinos NPC. Si se desactiva dentro de un solar, los presentes se despiden y salen.",
                () => ApplyToggle(c => c.EnableNpcNeighbors = !c.EnableNpcNeighbors));

            (NpcSocialInitCheck, NpcSocialInitLabel) = AddToggleRow(
                checkboxTex,
                132,
                "Iniciativa social de NPCs",
                "Permite que los vecinos NPC inicien saludos y charlas amistosas por su cuenta.",
                () => ApplyToggle(c => c.NpcAllowSocialInit = !c.NpcAllowSocialInit));

            (AutoPauseCheck, _) = AddToggleRow(
                checkboxTex,
                162,
                "Auto-pausa en Comprar/Construir",
                "Pausa el tiempo automáticamente al abrir Comprar/Construir y lo reanuda al volver a Vivir.",
                () => ApplyToggle(c => c.AutoPauseInBuyBuild = !c.AutoPauseInBuyBuild));

            (LotOwnerNpcsCheck, LotOwnerNpcsLabel) = AddToggleRow(
                checkboxTex,
                192,
                "Residentes reales en casas ajenas",
                "Al visitar solares de otros propietarios, hace aparecer al dueño y compañeros de piso reales como residentes NPC.",
                () => ApplyToggle(c => c.EnableLotOwnerNpcs = !c.EnableLotOwnerNpcs));

            (ResidentMaintenanceCheck, ResidentMaintenanceLabel) = AddToggleRow(
                checkboxTex,
                222,
                "Mantenimiento automático de residentes",
                "Permite que dueños/roommates NPC llamen al técnico, asistenta o jardinero (o reparen/limpien/rieguen directamente si no hay teléfono).",
                () => ApplyToggle(c => c.EnableResidentLotMaintenance = !c.EnableResidentLotMaintenance));

            (CoopBotsCheck, CoopBotsLabel) = AddToggleRow(
                checkboxTex,
                252,
                "Bots cooperativos (habilidad y mesas)",
                "Hace que los NPCs te acompañen en estaciones de habilidad/dinero y completen mesas cooperativas (Code Cracker y Pizzería).",
                () => ApplyToggle(c => c.EnableCoopBots = !c.EnableCoopBots));

            (UnifiedClockCheck, _) = AddToggleRow(
                checkboxTex,
                282,
                "Reloj offline unificado",
                "Sincroniza la hora entre solares, mapa de la ciudad y reinicios del juego. Se pausa en el mapa y al cerrar.",
                () => ApplyToggle(c => c.EnableUnifiedOfflineClock = !c.EnableUnifiedOfflineClock));

            (RemoveSoloSkillPenaltyCheck, _) = AddToggleRow(
                checkboxTex,
                312,
                "Quitar penalización de habilidad en solitario",
                "Aplica el bono de compañeros al subir habilidades en solitario (sin alterar los pagos de dinero ni events.json).",
                () => ApplyToggle(c => c.RemoveSoloSkillPenalty = !c.RemoveSoloSkillPenalty));

            FriendshipSpeedButton = AddCycleRow(
                350,
                "Velocidad de amistades",
                "Multiplica solo las ganancias positivas de STR/LTR entre avatares (1x original TSO, 2x estilo Sims 1, 3x rápido).",
                () => ApplyToggle(c => c.FriendshipGainMultiplier = (c.FriendshipGainMultiplier % 3) + 1));

            SkillSpeedButton = AddCycleRow(
                386,
                "Velocidad de habilidades",
                "Acelera el ritmo de aprendizaje vía DynamicTuning sin alterar los pagos de dinero (1x original, 2x estilo Sims 1, 3x rápido)."
                    + (hasEventsNote ? " Se combina con la base de events.json." : ""),
                () => ApplyToggle(c => c.SkillGainMultiplier = (c.SkillGainMultiplier % 3) + 1));

            if (hasEventsNote)
            {
                var noteLabel = new UILabel
                {
                    Caption = eventsNote,
                    Position = new Vector2(26, 426),
                    Size = new Vector2(418, 34),
                    Wrapped = true,
                };
                noteLabel.CaptionStyle = noteLabel.CaptionStyle.Clone();
                noteLabel.CaptionStyle.Size = 9;
                Add(noteLabel);
            }

            OKButton.OnButtonClick += (btn) =>
            {
                UIScreen.RemoveDialog(this);
            };

            RefreshState();
        }

        private static string BuildEventsNote(EventConfig? events)
        {
            if (!events.HasValue) return null;
            var ev = events.Value;
            bool hasSkillSpeed = (ev.skillSpeed ?? 1f) > 1.01f;
            bool hasNoPenalty = (ev.singleplayerPenalty ?? 1f) < 0.99f;
            if (!hasSkillSpeed && !hasNoPenalty) return null;

            if (hasSkillSpeed && hasNoPenalty)
                return $"Nota: events.json ya aplica una base de habilidades de {ev.skillSpeed.Value:0.#}x y sin penalización solo.";
            if (hasSkillSpeed)
                return $"Nota: events.json ya aplica una base de habilidades de {ev.skillSpeed.Value:0.#}x.";
            return "Nota: events.json ya reduce o elimina la penalización de habilidad en solitario.";
        }

        private (UIButton check, UILabel label) AddToggleRow(
            Microsoft.Xna.Framework.Graphics.Texture2D checkboxTex,
            int rowY,
            string caption,
            string tooltip,
            Action onToggle)
        {
            var check = new UIButton(checkboxTex)
            {
                Position = new Vector2(28, rowY),
                Tooltip = tooltip,
            };
            check.OnButtonClick += (btn) => onToggle();
            Add(check);

            var label = new UILabel
            {
                Caption = caption,
                Position = new Vector2(56, rowY + 1),
                Tooltip = tooltip,
            };
            Add(label);

            return (check, label);
        }

        private UIButton AddCycleRow(
            int rowY,
            string caption,
            string tooltip,
            Action onCycle)
        {
            var label = new UILabel
            {
                Caption = caption,
                Position = new Vector2(28, rowY + 3),
                Tooltip = tooltip,
            };
            Add(label);

            var button = new UIButton()
            {
                Position = new Vector2(370, rowY - 2),
                Width = 68,
                Tooltip = tooltip,
            };
            button.OnButtonClick += (btn) => onCycle();
            Add(button);

            return button;
        }

        private static SoloOfflineConfig GetActiveSoloConfig()
        {
            var serverCfg = FSOFacade.Controller?.ActiveServerConfig;
            if (serverCfg != null)
            {
                serverCfg.SoloOffline ??= (ClientArchiveConfiguration.Default.SoloOffline ?? new SoloOfflineConfig()).Clone();
                return serverCfg.SoloOffline;
            }

            ClientArchiveConfiguration.Default.SoloOffline ??= new SoloOfflineConfig();
            return ClientArchiveConfiguration.Default.SoloOffline;
        }

        private void ApplyToggle(Action<SoloOfflineConfig> mutate)
        {
            ClientArchiveConfiguration.Default.SoloOffline ??= new SoloOfflineConfig();
            mutate(ClientArchiveConfiguration.Default.SoloOffline);

            var serverCfg = FSOFacade.Controller?.ActiveServerConfig;
            if (serverCfg != null)
            {
                serverCfg.SoloOffline ??= ClientArchiveConfiguration.Default.SoloOffline.Clone();
                mutate(serverCfg.SoloOffline);
            }

            ClientArchiveConfiguration.Default.Save();
            RefreshState();
        }

        private void RefreshState()
        {
            var cfg = GetActiveSoloConfig();
            FreeWillCheck.Selected = cfg.EnablePlayerFreeWill;
            NpcNeighborsCheck.Selected = cfg.EnableNpcNeighbors;
            NpcSocialInitCheck.Selected = cfg.NpcAllowSocialInit;
            AutoPauseCheck.Selected = cfg.AutoPauseInBuyBuild;
            LotOwnerNpcsCheck.Selected = cfg.EnableLotOwnerNpcs;
            ResidentMaintenanceCheck.Selected = cfg.EnableResidentLotMaintenance;
            CoopBotsCheck.Selected = cfg.EnableCoopBots;
            UnifiedClockCheck.Selected = cfg.EnableUnifiedOfflineClock;
            RemoveSoloSkillPenaltyCheck.Selected = cfg.RemoveSoloSkillPenalty;
            FriendshipSpeedButton.Caption = $"{SoloOfflineConfig.ClampPacingMultiplier(cfg.FriendshipGainMultiplier)}x";
            SkillSpeedButton.Caption = $"{SoloOfflineConfig.ClampPacingMultiplier(cfg.SkillGainMultiplier)}x";

            float subNpcOpacity = cfg.EnableNpcNeighbors ? 1.0f : 0.55f;
            float maintOpacity = (cfg.EnableNpcNeighbors && cfg.EnableLotOwnerNpcs) ? 1.0f : 0.55f;
            NpcSocialInitCheck.Opacity = subNpcOpacity;
            NpcSocialInitLabel.Opacity = subNpcOpacity;
            LotOwnerNpcsCheck.Opacity = subNpcOpacity;
            LotOwnerNpcsLabel.Opacity = subNpcOpacity;
            ResidentMaintenanceCheck.Opacity = maintOpacity;
            ResidentMaintenanceLabel.Opacity = maintOpacity;
            CoopBotsCheck.Opacity = subNpcOpacity;
            CoopBotsLabel.Opacity = subNpcOpacity;
            Invalidate();
        }
    }
}
