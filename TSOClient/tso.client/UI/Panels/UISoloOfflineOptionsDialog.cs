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
        private const int DIALOG_WIDTH = 470;
        private const int CHECKBOX_START_Y = 70;
        private const int CHECKBOX_STEP_Y = 28;
        private const int CYCLE_GAP_AFTER_CHECKS = 10;
        private const int CYCLE_STEP_Y = 34;
        private const int NOTE_GAP_AFTER_CYCLES = 8;
        private const int NOTE_HEIGHT = 34;
        private const int BOTTOM_MARGIN_NO_NOTE = 72;
        private const int BOTTOM_MARGIN_WITH_NOTE = 68;

        private readonly UIButton FreeWillCheck;
        private readonly UIButton NpcNeighborsCheck;
        private readonly UIButton NpcSocialInitCheck;
        private readonly UIButton SocialSupportCheck;
        private readonly UIButton AutoPauseCheck;
        private readonly UIButton LotOwnerNpcsCheck;
        private readonly UIButton ResidentMaintenanceCheck;
        private readonly UIButton CoopBotsCheck;
        private readonly UIButton UnifiedClockCheck;
        private readonly UIButton RemoveSoloSkillPenaltyCheck;
        private readonly UIButton NpcDensityButton;
        private readonly UIButton FriendshipSpeedButton;
        private readonly UIButton SkillSpeedButton;
        private readonly UILabel NpcSocialInitLabel;
        private readonly UILabel SocialSupportLabel;
        private readonly UILabel LotOwnerNpcsLabel;
        private readonly UILabel ResidentMaintenanceLabel;
        private readonly UILabel CoopBotsLabel;
        private readonly UILabel NpcDensityLabel;

        public UISoloOfflineOptionsDialog() : base(UIDialogStyle.OK, true)
        {
            var events = FSOFacade.Controller?.ActiveServerConfig?.Events;
            string eventsNote = BuildEventsNote(events);
            bool hasEventsNote = !string.IsNullOrEmpty(eventsNote);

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
            int y = CHECKBOX_START_Y;

            (FreeWillCheck, _) = AddToggleRow(
                checkboxTex,
                y,
                "Libre albedrío de mi Sim",
                "Tu Sim elegirá acciones automáticamente tras ~19 s inactivo (sin interrumpir órdenes manuales).",
                () => ApplyToggle(c => c.EnablePlayerFreeWill = !c.EnablePlayerFreeWill));
            y += CHECKBOX_STEP_Y;

            (NpcNeighborsCheck, _) = AddToggleRow(
                checkboxTex,
                y,
                "Vecinos NPC autónomos",
                "Activa visitas de vecinos NPC. Si se desactiva dentro de un solar, los presentes se despiden y salen.",
                () => ApplyToggle(c => c.EnableNpcNeighbors = !c.EnableNpcNeighbors));
            y += CHECKBOX_STEP_Y;

            (NpcSocialInitCheck, NpcSocialInitLabel) = AddToggleRow(
                checkboxTex,
                y,
                "Iniciativa social de NPCs",
                "Permite que los vecinos NPC inicien saludos y charlas amistosas por su cuenta.",
                () => ApplyToggle(c => c.NpcAllowSocialInit = !c.NpcAllowSocialInit));
            y += CHECKBOX_STEP_Y;

            (SocialSupportCheck, SocialSupportLabel) = AddToggleRow(
                checkboxTex,
                y,
                "Apoyo social (aplausos y serenatas)",
                "Vecinos cercanos animan a tu Sim con aplausos o serenatas cuando baja Social, sin interrumpir su acción actual.",
                () => ApplyToggle(c => c.EnableSocialSupport = !c.EnableSocialSupport));
            y += CHECKBOX_STEP_Y;

            (AutoPauseCheck, _) = AddToggleRow(
                checkboxTex,
                y,
                "Auto-pausa en Comprar/Construir",
                "Pausa el tiempo automáticamente al abrir Comprar/Construir y lo reanuda al volver a Vivir.",
                () => ApplyToggle(c => c.AutoPauseInBuyBuild = !c.AutoPauseInBuyBuild));
            y += CHECKBOX_STEP_Y;

            (LotOwnerNpcsCheck, LotOwnerNpcsLabel) = AddToggleRow(
                checkboxTex,
                y,
                "Residentes reales en casas ajenas",
                "Al visitar solares de otros propietarios, hace aparecer al dueño y compañeros de piso reales como residentes NPC.",
                () => ApplyToggle(c => c.EnableLotOwnerNpcs = !c.EnableLotOwnerNpcs));
            y += CHECKBOX_STEP_Y;

            (ResidentMaintenanceCheck, ResidentMaintenanceLabel) = AddToggleRow(
                checkboxTex,
                y,
                "Mantenimiento automático de residentes",
                "Permite que dueños/roommates NPC llamen al técnico, asistenta o jardinero (o reparen/limpien/rieguen directamente si no hay teléfono).",
                () => ApplyToggle(c => c.EnableResidentLotMaintenance = !c.EnableResidentLotMaintenance));
            y += CHECKBOX_STEP_Y;

            (CoopBotsCheck, CoopBotsLabel) = AddToggleRow(
                checkboxTex,
                y,
                "Bots cooperativos (habilidad y mesas)",
                "Acompaña en estaciones de habilidad/dinero y completa Code Cracker, Pizzería, Laberinto 2P, Banda, Club Nocturno y Fábrica de Robots.",
                () => ApplyToggle(c => c.EnableCoopBots = !c.EnableCoopBots));
            y += CHECKBOX_STEP_Y;

            (UnifiedClockCheck, _) = AddToggleRow(
                checkboxTex,
                y,
                "Reloj offline unificado",
                "Sincroniza la hora entre solares, mapa de la ciudad y reinicios del juego. Se pausa en el mapa y al cerrar.",
                () => ApplyToggle(c => c.EnableUnifiedOfflineClock = !c.EnableUnifiedOfflineClock));
            y += CHECKBOX_STEP_Y;

            (RemoveSoloSkillPenaltyCheck, _) = AddToggleRow(
                checkboxTex,
                y,
                "Quitar penalización de habilidad en solitario",
                "Aplica el bono de compañeros al subir habilidades en solitario (sin alterar los pagos de dinero ni events.json).",
                () => ApplyToggle(c => c.RemoveSoloSkillPenalty = !c.RemoveSoloSkillPenalty));
            y += CHECKBOX_STEP_Y + CYCLE_GAP_AFTER_CHECKS;

            (NpcDensityButton, NpcDensityLabel) = AddCycleRow(
                y,
                "Densidad de vecinos NPC",
                "Controla cuántos vecinos NPC pueden visitar el solar según su categoría (Normal: clásico, Animado: recomendado, Lleno: hasta 14 NPCs).",
                () => ApplyToggle(c => c.NpcDensity = (NpcDensity)(((int)SoloOfflineConfig.ClampNpcDensity(c.NpcDensity) + 1) % 3)),
                buttonWidth: 96);
            y += CYCLE_STEP_Y;

            (FriendshipSpeedButton, _) = AddCycleRow(
                y,
                "Velocidad de amistades",
                "Multiplica solo las ganancias positivas de STR/LTR entre avatares (1x original TSO, 2x estilo Sims 1, 3x rápido).",
                () => ApplyToggle(c => c.FriendshipGainMultiplier = (c.FriendshipGainMultiplier % 3) + 1));
            y += CYCLE_STEP_Y;

            (SkillSpeedButton, _) = AddCycleRow(
                y,
                "Velocidad de habilidades",
                "Acelera el ritmo de aprendizaje vía DynamicTuning sin alterar los pagos de dinero (1x original, 2x estilo Sims 1, 3x rápido)."
                    + (hasEventsNote ? " Se combina con la base de events.json." : ""),
                () => ApplyToggle(c => c.SkillGainMultiplier = (c.SkillGainMultiplier % 3) + 1));
            y += CYCLE_STEP_Y;

            int totalHeight;
            if (hasEventsNote)
            {
                int noteY = y + NOTE_GAP_AFTER_CYCLES;
                var noteLabel = new UILabel
                {
                    Caption = eventsNote,
                    Position = new Vector2(26, noteY),
                    Size = new Vector2(418, NOTE_HEIGHT),
                    Wrapped = true,
                };
                noteLabel.CaptionStyle = noteLabel.CaptionStyle.Clone();
                noteLabel.CaptionStyle.Size = 9;
                Add(noteLabel);
                totalHeight = noteY + NOTE_HEIGHT + BOTTOM_MARGIN_WITH_NOTE;
            }
            else
            {
                totalHeight = y + BOTTOM_MARGIN_NO_NOTE;
            }

            SetSize(DIALOG_WIDTH, totalHeight);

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

        private (UIButton button, UILabel label) AddCycleRow(
            int rowY,
            string caption,
            string tooltip,
            Action onCycle,
            int buttonWidth = 68)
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
                Position = new Vector2(438 - buttonWidth, rowY - 2),
                Width = buttonWidth,
                Tooltip = tooltip,
            };
            button.OnButtonClick += (btn) => onCycle();
            Add(button);

            return (button, label);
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
            SocialSupportCheck.Selected = cfg.EnableSocialSupport;
            AutoPauseCheck.Selected = cfg.AutoPauseInBuyBuild;
            LotOwnerNpcsCheck.Selected = cfg.EnableLotOwnerNpcs;
            ResidentMaintenanceCheck.Selected = cfg.EnableResidentLotMaintenance;
            CoopBotsCheck.Selected = cfg.EnableCoopBots;
            UnifiedClockCheck.Selected = cfg.EnableUnifiedOfflineClock;
            RemoveSoloSkillPenaltyCheck.Selected = cfg.RemoveSoloSkillPenalty;
            NpcDensityButton.Caption = SoloOfflineConfig.ClampNpcDensity(cfg.NpcDensity) switch
            {
                NpcDensity.Normal => "Normal",
                NpcDensity.Lleno => "Lleno",
                _ => "Animado",
            };
            FriendshipSpeedButton.Caption = $"{SoloOfflineConfig.ClampPacingMultiplier(cfg.FriendshipGainMultiplier)}x";
            SkillSpeedButton.Caption = $"{SoloOfflineConfig.ClampPacingMultiplier(cfg.SkillGainMultiplier)}x";

            float subNpcOpacity = cfg.EnableNpcNeighbors ? 1.0f : 0.55f;
            float maintOpacity = (cfg.EnableNpcNeighbors && cfg.EnableLotOwnerNpcs) ? 1.0f : 0.55f;
            NpcSocialInitCheck.Opacity = subNpcOpacity;
            NpcSocialInitLabel.Opacity = subNpcOpacity;
            SocialSupportCheck.Opacity = subNpcOpacity;
            SocialSupportLabel.Opacity = subNpcOpacity;
            LotOwnerNpcsCheck.Opacity = subNpcOpacity;
            LotOwnerNpcsLabel.Opacity = subNpcOpacity;
            ResidentMaintenanceCheck.Opacity = maintOpacity;
            ResidentMaintenanceLabel.Opacity = maintOpacity;
            CoopBotsCheck.Opacity = subNpcOpacity;
            CoopBotsLabel.Opacity = subNpcOpacity;
            NpcDensityButton.Opacity = subNpcOpacity;
            NpcDensityLabel.Opacity = subNpcOpacity;
            Invalidate();
        }
    }
}
