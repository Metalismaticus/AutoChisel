using System;
using Cairo;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    /// <summary>
    /// HUD shown during copy mode. Top-of-screen bar in the same visual style as
    /// ProgressHud, but the centre slot displays the current selection block-count
    /// (instead of % progress) and the action button is "Done" (instead of Pause).
    /// </summary>
    public class CopyModeHud : HudElement
    {
        private CopyModeState state = CopyModeState.Inactive;
        private int blockCount;
        private bool saving;
        private int savePercent;

        public Action OnSaveClicked;
        public Action OnCancelClicked;

        public override string ToggleKeyCombinationCode => null;
        public override bool Focusable => false;

        public CopyModeHud(ICoreClientAPI capi) : base(capi) { }

        public void Show(CopyModeState state, int blockCount)
        {
            this.state = state;
            this.blockCount = blockCount;
            saving = false;
            savePercent = 0;
            ComposeHud();
            if (!IsOpened()) TryOpen();
        }

        public void Update(CopyModeState state, int blockCount)
        {
            this.state = state;
            this.blockCount = blockCount;
            saving = false;
            savePercent = 0;
            if (mouseHeld) { deferredRecompose = true; return; }
            ComposeHud();
        }

        public void ShowSaving(int processed, int total)
        {
            int pct = total > 0 ? (int)Math.Min(100L, (long)processed * 100L / total) : 0;
            if (saving && pct == savePercent) return;
            saving = true;
            savePercent = pct;
            if (mouseHeld) { deferredRecompose = true; return; }
            ComposeHud();
        }

        public void Hide()
        {
            state = CopyModeState.Inactive;
            blockCount = 0;
            saving = false;
            savePercent = 0;
            TryClose();
        }

        // Same mouse-held deferral pattern as ProgressHud — recomposing while a
        // button is held drops the click.
        private bool mouseHeld = false;
        private bool deferredRecompose = false;

        public override void OnMouseDown(MouseEvent args) { mouseHeld = true; base.OnMouseDown(args); }
        public override void OnMouseUp(MouseEvent args)
        {
            base.OnMouseUp(args);
            mouseHeld = false;
            if (deferredRecompose) { deferredRecompose = false; ComposeHud(); }
        }

        private void ComposeHud()
        {
            if (state == CopyModeState.Inactive) return;

            try
            {
                // Layout mirrors ProgressHud exactly: [hint] [count panel] [Done] [Cancel]
                // Button widths sized for the longest Russian translations
                // ("Готово" / "Отмена") plus the gap is wider so the two
                // buttons don't visually touch each other (the previous 6px
                // BTN_GAP collapsed to almost nothing when the localised text
                // pushed both buttons to their full width).
                const double H        = 28;
                const double HINT_W   = 176;
                const double BAR_W    = 250;
                const double BTN1_W   = 100;
                const double BTN_GAP  = 12;
                const double BTN2_W   = 90;
                const double GAP      = 10;
                const double PAD      = 12;

                double hintX = 0;
                double barX  = hintX + HINT_W + GAP;
                double btn1X = barX  + BAR_W  + GAP;
                double btn2X = btn1X + BTN1_W + BTN_GAP;

                var dialogBounds = ElementStdBounds.AutosizedMainDialog
                    .WithAlignment(EnumDialogArea.CenterTop)
                    .WithFixedOffset(0, 60);

                var hintBounds = ElementBounds.Fixed(hintX, 0, HINT_W, H);
                var barBounds  = ElementBounds.Fixed(barX,  0, BAR_W,  H);
                var btn1Bounds = ElementBounds.Fixed(btn1X, 0, BTN1_W, H);
                var btn2Bounds = ElementBounds.Fixed(btn2X, 0, BTN2_W, H);

                var bgBounds = ElementBounds.Fill.WithFixedPadding(PAD);
                bgBounds.BothSizing = ElementSizing.FitToChildren;
                bgBounds.WithChildren(hintBounds, barBounds, btn1Bounds, btn2Bounds);

                bool canSave = !saving && state == CopyModeState.Selected && blockCount > 0;

                var compo = capi.Gui
                    .CreateCompo("autochisel_copyhud", dialogBounds)
                    .AddStaticCustomDraw(bgBounds, DrawVoxelPanelBg)
                    .BeginChildElements(bgBounds);
                Composers["autochisel_copyhud"] = compo
                    .AddStaticCustomDraw(hintBounds, DrawHintText)
                    .AddStaticCustomDraw(barBounds, DrawCountPanel)
                    .AddVoxelButton(capi, Lang.T("Done"), OnSaveBtn, btn1Bounds, "btnSave",
                        VoxelButtonStyle.Primary, 13f, false, canSave)
                    .AddVoxelButton(capi, Lang.T("Cancel"), OnCancelBtn, btn2Bounds, "btnCancel",
                        VoxelButtonStyle.Normal, 13f)
                    .EndChildElements()
                    .Compose();
            }
            catch (Exception e)
            {
                capi.Logger?.Warning("[AutoChisel] Copy HUD compose failed: " + e);
            }
        }

        private void DrawVoxelPanelBg(Context ctx, ImageSurface surface, ElementBounds bounds)
        {
            VoxelTheme.DrawChrome(capi, ctx, bounds.bgDrawX, bounds.bgDrawY, bounds.OuterWidth, bounds.OuterHeight,
                "", false, 0, false, false);
        }

        private string BuildHint()
        {
            if (saving) return Lang.T("Working…");
            switch (state)
            {
                case CopyModeState.WaitingFirst:  return Lang.T("RMB: corner 1");
                case CopyModeState.WaitingSecond: return Lang.T("RMB: corner 2");
                case CopyModeState.Selected:      return Lang.T("Ready");
                default: return "";
            }
        }

        private void DrawHintText(Context ctx, ImageSurface surface, ElementBounds bounds)
        {
            string text = BuildHint();
            if (string.IsNullOrEmpty(text)) return;
            UiFonts.SelectMono(ctx, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(13));
            var ext = ctx.TextExtents(text);
            double tx = bounds.drawX + (bounds.InnerWidth - ext.Width) / 2 - ext.XBearing;
            double ty = bounds.drawY + (bounds.InnerHeight - ext.Height) / 2 - ext.YBearing;
            VoxelTheme.SetColor(ctx, 17, 31, 32, 0.95); ctx.MoveTo(tx, ty + GuiElement.scaled(2)); ctx.ShowText(text);
            VoxelTheme.SetColor(ctx, 253, 240, 205, 1); ctx.MoveTo(tx, ty); ctx.ShowText(text);
        }

        private void DrawCountPanel(Context ctx, ImageSurface surface, ElementBounds bounds)
        {
            double x = bounds.drawX, y = bounds.drawY;
            double w = bounds.InnerWidth, h = bounds.InnerHeight;
            VoxelTheme.DrawInset(ctx, x + 2, y + 2, w - 4, h - 4);

            string label;
            if (saving) label = savePercent + "%";
            else if (state == CopyModeState.WaitingFirst) label = Lang.T("no selection yet");
            else if (blockCount == 0)                label = "—";
            else                                     label = string.Format(Lang.T("{0} block(s) selected"), blockCount);

            UiFonts.SelectMono(ctx, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(12));
            var ext = ctx.TextExtents(label);
            double tx = x + (w - ext.Width) / 2 - ext.XBearing;
            double ty = y + (h - ext.Height) / 2 - ext.YBearing;
            VoxelTheme.SetColor(ctx, 17, 31, 32, 0.95); ctx.MoveTo(tx, ty + GuiElement.scaled(2)); ctx.ShowText(label);
            VoxelTheme.SetColor(ctx, 253, 240, 205, 1); ctx.MoveTo(tx, ty); ctx.ShowText(label);
        }

        private bool OnSaveBtn()   { OnSaveClicked?.Invoke();   return true; }
        private bool OnCancelBtn() { OnCancelClicked?.Invoke(); return true; }

        public override void OnRenderGUI(float deltaTime)
        {
            if (state == CopyModeState.Inactive) return;
            base.OnRenderGUI(deltaTime);
        }

        public override bool ShouldReceiveMouseEvents() => state != CopyModeState.Inactive;
        public override bool ShouldReceiveKeyboardEvents() => false;
    }
}
