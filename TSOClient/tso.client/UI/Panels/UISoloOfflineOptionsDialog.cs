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
        private readonly UILabel NpcSocialInitLabel;
        private readonly UILabel LotOwnerNpcsLabel;

        public UISoloOfflineOptionsDialog() : base(UIDialogStyle.OK, true)
        {
            SetSize(440, 282);
            Caption = "Opciones de Solo Offline";

            var subtitle = new UILabel
            {
                Caption = "Se aplican al instante y se guardan automáticamente.",
                Position = new Vector2(26, 46),
            };
            subtitle.CaptionStyle = subtitle.CaptionStyle.Clone();
            subtitle.CaptionStyle.Size = 10;
            Add(subtitle);

            var checkboxTex = GetTexture(0x0000083600000001);

            (FreeWillCheck, _) = AddToggleRow(
                checkboxTex,
                76,
                "Libre albedrío de mi Sim",
                "Tu Sim elegirá acciones automáticamente tras ~19 s inactivo (sin interrumpir órdenes manuales).",
                () => ApplyToggle(c => c.EnablePlayerFreeWill = !c.EnablePlayerFreeWill));

            (NpcNeighborsCheck, _) = AddToggleRow(
                checkboxTex,
                108,
                "Vecinos NPC autónomos",
                "Activa visitas de vecinos NPC. Si se desactiva dentro de un solar, los presentes se despiden y salen.",
                () => ApplyToggle(c => c.EnableNpcNeighbors = !c.EnableNpcNeighbors));

            (NpcSocialInitCheck, NpcSocialInitLabel) = AddToggleRow(
                checkboxTex,
                140,
                "Iniciativa social de NPCs",
                "Permite que los vecinos NPC inicien saludos y charlas amistosas por su cuenta.",
                () => ApplyToggle(c => c.NpcAllowSocialInit = !c.NpcAllowSocialInit));

            (AutoPauseCheck, _) = AddToggleRow(
                checkboxTex,
                172,
                "Auto-pausa en Comprar/Construir",
                "Pausa el tiempo automáticamente al abrir Comprar/Construir y lo reanuda al volver a Vivir.",
                () => ApplyToggle(c => c.AutoPauseInBuyBuild = !c.AutoPauseInBuyBuild));

            (LotOwnerNpcsCheck, LotOwnerNpcsLabel) = AddToggleRow(
                checkboxTex,
                204,
                "Residentes reales en casas ajenas",
                "Al visitar solares de otros propietarios, hace aparecer al dueño y compañeros de piso reales como residentes NPC.",
                () => ApplyToggle(c => c.EnableLotOwnerNpcs = !c.EnableLotOwnerNpcs));

            OKButton.OnButtonClick += (btn) =>
            {
                UIScreen.RemoveDialog(this);
            };

            RefreshState();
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

            float subNpcOpacity = cfg.EnableNpcNeighbors ? 1.0f : 0.55f;
            NpcSocialInitCheck.Opacity = subNpcOpacity;
            NpcSocialInitLabel.Opacity = subNpcOpacity;
            LotOwnerNpcsCheck.Opacity = subNpcOpacity;
            LotOwnerNpcsLabel.Opacity = subNpcOpacity;
            Invalidate();
        }
    }
}
