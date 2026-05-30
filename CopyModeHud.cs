using System;
using Cairo;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    /// <summary>
    /// HUD shown during copy mode. Top-of-screen bar in the same visual style as
    /// ProgressHud, but the centre slot displays the current selection block-count
    /// (instead of % progress) and the action button is "Save" (instead of Pause).
    /// </summary>
    public class CopyModeHud : HudElement
    {
        private CopyModeState state = CopyModeState.Inactive;
        private int blockCount;

        public Action OnSaveClicked;
        public Action OnCancelClicked;

        public override string ToggleKeyCombinationCode => null;
        public override bool Focusable => false;

        public CopyModeHud(ICoreClientAPI capi) : base(capi) { }

        public void Show(CopyModeState state, int blockCount)
        {
            this.state = state;
            this.blockCount = blockCount;
            ComposeHud();
            if (!IsOpened()) TryOpen();
        }

        public void Update(CopyModeState state, int blockCount)
        {
            this.state = state;
            this.blockCount = blockCount;
            if (mouseHeld) { deferredRecompose = true; return; }
            ComposeHud();
        }

        public void Hide()
        {
            state = CopyModeState.Inactive;
            blockCount = 0;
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
                // Layout mirrors ProgressHud exactly: [hint] [count panel] [Save] [Cancel]
                // Button widths sized for the longest Russian translations
                // ("Сохранить" / "Отмена") plus the gap is wider so the two
                // buttons don't visually touch each other (the previous 6px
                // BTN_GAP collapsed to almost nothing when the localised text
                // pushed both buttons to their full width).
                const double H        = 28;
                const double BAR_W    = 250;
                const double BTN1_W   = 100;
                const double BTN_GAP  = 12;
                const double BTN2_W   = 90;
                const double GAP      = 10;
                const double PAD      = 12;

                const double SIDE_W = BTN1_W + BTN_GAP + BTN2_W;

                double hintX = 0;
                double barX  = hintX + SIDE_W + GAP;
                double btn1X = barX  + BAR_W  + GAP;
                double btn2X = btn1X + BTN1_W + BTN_GAP;

                var dialogBounds = ElementStdBounds.AutosizedMainDialog
                    .WithAlignment(EnumDialogArea.CenterTop)
                    .WithFixedOffset(0, 60);

                var hintBounds = ElementBounds.Fixed(hintX, 0, SIDE_W, H);
                var barBounds  = ElementBounds.Fixed(barX,  0, BAR_W,  H);
                var btn1Bounds = ElementBounds.Fixed(btn1X, 0, BTN1_W, H);
                var btn2Bounds = ElementBounds.Fixed(btn2X, 0, BTN2_W, H);

                var bgBounds = ElementBounds.Fill.WithFixedPadding(PAD);
                bgBounds.BothSizing = ElementSizing.FitToChildren;
                bgBounds.WithChildren(hintBounds, barBounds, btn1Bounds, btn2Bounds);

                bool canSave = state == CopyModeState.Selected && blockCount > 0;

                Composers["autochisel_copyhud"] = capi.Gui
                    .CreateCompo("autochisel_copyhud", dialogBounds)
                    .BeginChildElements(bgBounds)
                    .AddStaticCustomDraw(hintBounds, DrawHintText)
                    .AddStaticCustomDraw(barBounds, DrawCountPanel)
                    .AddSmallButton(Lang.T("Save"),   OnSaveBtn,   btn1Bounds,
                        canSave ? EnumButtonStyle.Normal : EnumButtonStyle.Small, "btnSave")
                    .AddSmallButton(Lang.T("Cancel"), OnCancelBtn, btn2Bounds, EnumButtonStyle.Small, "btnCancel")
                    .EndChildElements()
                    .Compose();
            }
            catch (Exception e)
            {
                capi.Logger?.Warning("[AutoChisel] Copy HUD compose failed: " + e);
            }
        }

        private string BuildHint()
        {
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
            ctx.SelectFontFace("Sans", FontSlant.Normal, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(14));
            var ext = ctx.TextExtents(text);
            const double RIGHT_GAP = 4;
            double tx = bounds.drawX + bounds.InnerWidth - ext.Width - ext.XBearing - RIGHT_GAP;
            double ty = bounds.drawY + (bounds.InnerHeight - ext.Height) / 2 - ext.YBearing;
            ctx.SetSourceRGBA(0, 0, 0, 0.55); ctx.MoveTo(tx + 1, ty + 1); ctx.ShowText(text);
            ctx.SetSourceRGBA(1, 1, 1, 0.92); ctx.MoveTo(tx,     ty);     ctx.ShowText(text);
        }

        private void DrawCountPanel(Context ctx, ImageSurface surface, ElementBounds bounds)
        {
            double x = bounds.drawX, y = bounds.drawY;
            double w = bounds.InnerWidth, h = bounds.InnerHeight;
            double r = Math.Min(4, h / 2);

            // Track (same charcoal as ProgressHud)
            ctx.SetSourceRGBA(0.07, 0.07, 0.09, 0.90);
            RoundRect(ctx, x, y, w, h, r);
            ctx.Fill();

            // Outline
            ctx.SetSourceRGBA(0.55, 0.55, 0.60, 0.55);
            RoundRect(ctx, x + 0.5, y + 0.5, w - 1, h - 1, r);
            ctx.LineWidth = 1; ctx.Stroke();

            // Label: "N blocks selected" or "—"
            string label;
            if (state == CopyModeState.WaitingFirst) label = Lang.T("no selection yet");
            else if (blockCount == 0)                label = "—";
            else                                     label = string.Format(Lang.T("{0} block(s) selected"), blockCount);

            ctx.SelectFontFace("Sans", FontSlant.Normal, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(13));
            var ext = ctx.TextExtents(label);
            double tx = x + (w - ext.Width) / 2 - ext.XBearing;
            double ty = y + (h - ext.Height) / 2 - ext.YBearing;
            ctx.SetSourceRGBA(0, 0, 0, 0.55); ctx.MoveTo(tx + 1, ty + 1); ctx.ShowText(label);
            ctx.SetSourceRGBA(1, 1, 1, 0.95); ctx.MoveTo(tx,     ty);     ctx.ShowText(label);
        }

        private static void RoundRect(Context ctx, double x, double y, double w, double h, double r)
        {
            if (w < 2 * r) r = w / 2;
            if (h < 2 * r) r = h / 2;
            ctx.NewPath();
            ctx.Arc(x + w - r, y + r,     r, -Math.PI / 2, 0);
            ctx.Arc(x + w - r, y + h - r, r, 0, Math.PI / 2);
            ctx.Arc(x + r,     y + h - r, r, Math.PI / 2, Math.PI);
            ctx.Arc(x + r,     y + r,     r, Math.PI, 3 * Math.PI / 2);
            ctx.ClosePath();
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
