using System;
using System.Collections.Generic;
using Cairo;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    public enum ChiselHudState
    {
        Hidden,
        ModelLoaded,  // model loaded, waiting for position/start
        Chiseling,    // actively chiseling
        Paused,       // paused
        Incomplete    // stopped without confirming completion (no numeric progress)
    }

    public class ProgressHud : HudElement
    {
        private float progress = 0f;
        private int remainingSeconds = -1;
        private long lastUpdateMs = 0;
        private ChiselHudState state = ChiselHudState.Hidden;

        // Multiple sources can set a status badge ("out of reach", "take chisel",
        // "hologram placed", ...) — only the highest-priority active one is shown
        // to avoid stacking. Sources clear by calling SetWarning(source, null).
        private struct WarnEntry { public string Text; public int Priority; }
        private readonly Dictionary<string, WarnEntry> warnings = new Dictionary<string, WarnEntry>();
        private string warningText = null;

        public Action OnStartClicked;
        public Action OnPauseClicked;
        public Action OnStopClicked;
        // Toggles "centre model inside block envelope" while the model is in the
        // placement phase (ChiselHudState.ModelLoaded). The HUD itself doesn't
        // own the model — it just emits the click; ModelingMod flips the flag
        // on the active VoxelsStorage and rebuilds the highlight grid.
        public Action OnCenterToggleClicked;
        // Toggles "carve mode" — when ON, the conveyor leaves envelope blocks
        // that hold no model voxels untouched, instead of breaking them.
        public Action OnCarveToggleClicked;
        // Fired after every state transition so the placement HUD can mirror
        // whether the model is in a placeable phase.
        public Action<ChiselHudState> OnStateChanged;
        // Mirrored from the storage so the button can render the right label.
        // Caller updates this via SetCenterEnabled(...) after each toggle.
        private bool centerEnabled = false;
        private bool carveEnabled = false;

        /// <summary>
        /// Registers / clears a status badge from the given source. Higher priority
        /// wins when multiple are active. Pass null/empty text to clear that source.
        /// </summary>
        public void SetWarning(string source, string text, int priority = 0)
        {
            if (string.IsNullOrEmpty(source)) return;
            bool changed;
            if (string.IsNullOrEmpty(text))
            {
                changed = warnings.Remove(source);
            }
            else
            {
                changed = !warnings.TryGetValue(source, out var prev)
                       || prev.Text != text || prev.Priority != priority;
                warnings[source] = new WarnEntry { Text = text, Priority = priority };
            }
            if (!changed) return;

            // Pick the highest-priority surviving entry
            string newActive = null;
            int bestPrio = int.MinValue;
            foreach (var w in warnings.Values)
                if (w.Priority > bestPrio) { bestPrio = w.Priority; newActive = w.Text; }

            if (newActive == warningText) return;
            warningText = newActive;
            if (state == ChiselHudState.Hidden) return;
            if (mouseHeld) { deferredRecompose = true; return; }
            ComposeHud();
        }

        /// <summary>
        /// Convenience wrapper for transient info messages ("Hologram placed",
        /// "Position confirmed", ...). Auto-clears the same source after the
        /// given duration so the badge doesn't linger.
        /// </summary>
        public void SetTransientMessage(string source, string text, int priority, int durationMs = 4000)
        {
            SetWarning(source, text, priority);
            if (string.IsNullOrEmpty(text)) return;
            string capturedSource = source;
            string capturedText = text;
            capi.World.RegisterCallback(_ =>
            {
                if (warnings.TryGetValue(capturedSource, out var w) && w.Text == capturedText)
                    SetWarning(capturedSource, null);
            }, durationMs);
        }

        /// <summary>Wipes every status badge. Used when chiseling stops / model unloads.</summary>
        public void ClearAllWarnings()
        {
            if (warnings.Count == 0 && warningText == null) return;
            warnings.Clear();
            warningText = null;
            if (state == ChiselHudState.Hidden) return;
            if (mouseHeld) { deferredRecompose = true; return; }
            ComposeHud();
        }

        public override string ToggleKeyCombinationCode => null;
        public override bool Focusable => false;

        public ProgressHud(ICoreClientAPI capi) : base(capi) { }

        public void ShowModelLoaded()
        {
            progress = 0f;
            remainingSeconds = -1;
            state = ChiselHudState.ModelLoaded;
            ComposeHud();
            TryOpen();
            OnStateChanged?.Invoke(state);
        }

        /// <summary>
        /// Shows an honest incomplete state: the run stopped without confirming
        /// completion, so no numeric percentage is shown.
        /// </summary>
        public void ShowIncomplete()
        {
            progress = 0f;
            remainingSeconds = -1;
            state = ChiselHudState.Incomplete;
            ComposeHud();
            lastUpdateMs = capi.ElapsedMilliseconds;
            if (!IsOpened()) TryOpen();
            OnStateChanged?.Invoke(state);
        }

        /// <summary>Clears the incomplete state on a new Start attempt.</summary>
        public void ClearIncomplete()
        {
            if (state != ChiselHudState.Incomplete) return;
            progress = 0f;
            remainingSeconds = -1;
            state = ChiselHudState.ModelLoaded;
            ComposeHud();
            OnStateChanged?.Invoke(state);
        }

        /// <summary>
        /// Tells the HUD what the current "centre in block envelope" state is so
        /// the toggle button label can be redrawn. Calling this is cheap — only
        /// recomposes if the value actually changed.
        /// </summary>
        public void SetCenterEnabled(bool on)
        {
            if (centerEnabled == on) return;
            centerEnabled = on;
            if (state == ChiselHudState.Hidden) return;
            if (mouseHeld) { deferredRecompose = true; return; }
            ComposeHud();
        }

        public void SetCarveEnabled(bool on)
        {
            if (carveEnabled == on) return;
            carveEnabled = on;
            if (state == ChiselHudState.Hidden) return;
            if (mouseHeld) { deferredRecompose = true; return; }
            ComposeHud();
        }

        public void ShowChiseling()
        {
            // Only reset progress when we're entering Chiseling state FRESH.
            // Calling ShowChiseling() to resume from Paused (or to re-arm after
            // a reach pause) used to wipe the bar to 0%, even though the
            // conveyor's internal CompletedOperations was still at the paused
            // value. The HUD then stayed at 0 until int(progress) changed,
            // because ReportProgress dedupes on the rounded value.
            if (state != ChiselHudState.Chiseling && state != ChiselHudState.Paused)
                progress = 0f;
            state = ChiselHudState.Chiseling;
            ComposeHud();
            lastUpdateMs = capi.ElapsedMilliseconds;
            if (!IsOpened()) TryOpen();
            OnStateChanged?.Invoke(state);
        }

        public void ShowPaused()
        {
            state = ChiselHudState.Paused;
            ComposeHud();
            lastUpdateMs = capi.ElapsedMilliseconds;
            OnStateChanged?.Invoke(state);
        }

        public void Hide()
        {
            state = ChiselHudState.Hidden;
            progress = 0f;
            remainingSeconds = -1;
            lastUpdateMs = 0;
            TryClose();
            OnStateChanged?.Invoke(state);
        }

        // Set while the user is holding down a mouse button anywhere over the
        // HUD. Used to defer the periodic ComposeHud() — recomposing between
        // mousedown and mouseup tears down the buttons and drops the click,
        // which is what made Start/Pause/Stop "not always" register.
        private bool mouseHeld = false;
        private bool deferredRecompose = false;

        public override void OnMouseDown(MouseEvent args)
        {
            mouseHeld = true;
            base.OnMouseDown(args);
        }

        public override void OnMouseUp(MouseEvent args)
        {
            base.OnMouseUp(args);
            mouseHeld = false;
            if (deferredRecompose)
            {
                deferredRecompose = false;
                ComposeHud();
            }
        }

        public void UpdateProgress(float percent, int remainingSec = -1)
        {
            // Incomplete is a non-numeric state; ignore stale conveyor updates.
            if (state == ChiselHudState.Incomplete) return;
            progress = Math.Clamp(percent, 0f, 100f);
            remainingSeconds = remainingSec;

            // Redraw at ~4Hz; always force the final 100% redraw so the bar
            // doesn't get stuck visibly short of full just before completion.
            long now = capi.ElapsedMilliseconds;
            if (now - lastUpdateMs < 250 && progress < 100f) return;
            lastUpdateMs = now;

            // While a mouse button is held, defer the recompose: rebuilding
            // buttons mid-click loses the press. The latest progress/ETA is
            // already stored above, so the deferred call on mouseup will
            // render the current values.
            if (mouseHeld) { deferredRecompose = true; return; }

            ComposeHud();
        }

        private static string FormatTime(int seconds)
        {
            if (seconds < 0) return null;
            if (seconds < 60)   return $"{seconds}s";
            if (seconds < 3600) return $"{seconds / 60}m {seconds % 60:D2}s";
            int h = seconds / 3600, m = (seconds % 3600) / 60;
            return m > 0 ? $"{h}h {m:D2}m" : $"{h}h";
        }

        private string BuildEtaText()
        {
            switch (state)
            {
                case ChiselHudState.Paused:    return Lang.T("PAUSED");
                case ChiselHudState.Chiseling: return FormatTime(remainingSeconds) ?? "...";
                case ChiselHudState.ModelLoaded: return Lang.T("Ready");
                case ChiselHudState.Incomplete: return Lang.T("Incomplete");
                default: return "";
            }
        }

        private void ComposeHud()
        {
            if (state == ChiselHudState.Hidden) return;

            try
            {
                // --- Layout (single row): [ETA] [progress bar] [Start/Pause] [Stop] ---
                // Optional CENTER toggle is inserted between the bar and the action
                // buttons in the placement states (ModelLoaded / Incomplete). It's the
                // only state where centering makes sense to flip; once chiseling
                // starts the bbox is already locked in.
                const double H        = 28;
                const double ETA_W    = 88; // fits localized Incomplete label
                const double BAR_W    = 250;
                const double BTN1_W   = 64;
                const double BTN_GAP  = 6;
                const double BTN2_W   = 54;
                const double CENTER_W = 110; // "Center: ON" / "Центр: ВЫКЛ" — Russian is the longest
                const double CARVE_W  = 110; // "Carve: ON" / "В блок: ВЫКЛ"
                const double GAP      = 10;
                const double PAD      = 12;   // symmetric padding on ALL four sides

                bool showPlacementBtns = state == ChiselHudState.ModelLoaded
                    || state == ChiselHudState.Incomplete;

                // Compact left label: no reserved blank column, so the visible
                // controls and the padded panel share one centered group.
                double etaX  = 0;
                double barX  = etaX + ETA_W + GAP;
                double centerX = barX  + BAR_W  + GAP;
                double carveX  = centerX + CENTER_W + BTN_GAP;
                double btn1X = showPlacementBtns ? carveX + CARVE_W + BTN_GAP : barX + BAR_W + GAP;
                double btn2X = btn1X + BTN1_W + BTN_GAP;

                var dialogBounds = ElementStdBounds.AutosizedMainDialog
                    .WithAlignment(EnumDialogArea.CenterTop)
                    .WithFixedOffset(0, 60);

                // Warning row sits above the main row when warningText is set.
                // Total layout (with warning):
                //   y=0     warning text (centred over the whole HUD)
                //   y=WARN  the standard [eta][bar][btn1][btn2] row
                bool hasWarning = !string.IsNullOrEmpty(warningText);
                const double WARN_H = 22;
                const double WARN_GAP = 4;
                double rowY = hasWarning ? WARN_H + WARN_GAP : 0;

                var etaBounds  = ElementBounds.Fixed(etaX,  rowY, ETA_W, H);
                var barBounds  = ElementBounds.Fixed(barX,  rowY, BAR_W,  H);
                var centerBounds = ElementBounds.Fixed(centerX, rowY, CENTER_W, H);
                var carveBounds  = ElementBounds.Fixed(carveX,  rowY, CARVE_W,  H);
                var btn1Bounds = ElementBounds.Fixed(btn1X, rowY, BTN1_W, H);
                var btn2Bounds = ElementBounds.Fixed(btn2X, rowY, BTN2_W, H);

                // Warning badge spans the FULL row width — the actual pill self-sizes
                // to its text inside this area (centred), so even long messages like
                // "Hologram placed — arrows to rotate, LMB to confirm" don't get clipped.
                double rowFullW = btn2X + BTN2_W;
                var warnBounds = ElementBounds.Fixed(0, 0, rowFullW, WARN_H);

                var bgBounds = ElementBounds.Fill.WithFixedPadding(PAD);
                bgBounds.BothSizing = ElementSizing.FitToChildren;
                if (showPlacementBtns)
                {
                    if (hasWarning)
                        bgBounds.WithChildren(warnBounds, etaBounds, barBounds, centerBounds, carveBounds, btn1Bounds, btn2Bounds);
                    else
                        bgBounds.WithChildren(etaBounds, barBounds, centerBounds, carveBounds, btn1Bounds, btn2Bounds);
                }
                else
                {
                    if (hasWarning)
                        bgBounds.WithChildren(warnBounds, etaBounds, barBounds, btn1Bounds, btn2Bounds);
                    else
                        bgBounds.WithChildren(etaBounds, barBounds, btn1Bounds, btn2Bounds);
                }

                string btnText = (state == ChiselHudState.Chiseling) ? Lang.T("Pause") : Lang.T("Start");
                string centerText = centerEnabled ? Lang.T("Center: ON") : Lang.T("Center: OFF");
                string carveText  = carveEnabled ? Lang.T("Carve: ON") : Lang.T("Carve: OFF");

                // Voxel panel backdrop is drawn first, behind ETA, progress and buttons;
                // bgBounds drives FitToChildren layout so the row stays centred.
                var compo = capi.Gui
                    .CreateCompo("autochisel_hud", dialogBounds)
                    .AddStaticCustomDraw(bgBounds, DrawVoxelPanelBg)
                    .BeginChildElements(bgBounds);

                if (hasWarning)
                    compo.AddStaticCustomDraw(warnBounds, DrawWarning);

                compo = compo
                    .AddStaticCustomDraw(etaBounds, DrawEtaText)
                    .AddStaticCustomDraw(barBounds, DrawProgressBar);

                if (showPlacementBtns)
                {
                    compo = compo.AddVoxelButton(capi, centerText, OnCenterBtn, centerBounds,
                        "btnCenter", VoxelButtonStyle.Normal, 12f, centerEnabled);
                    compo = compo.AddVoxelButton(capi, carveText, OnCarveBtn, carveBounds,
                        "btnCarve", VoxelButtonStyle.Normal, 12f, carveEnabled);
                }

                Composers["autochisel_hud"] = compo
                    .AddVoxelButton(capi, btnText, OnStartPauseBtn, btn1Bounds, "btnStartPause",
                        VoxelButtonStyle.Primary, 12f)
                    .AddVoxelButton(capi, Lang.T("Stop"), OnStopBtn, btn2Bounds, "btnStop",
                        VoxelButtonStyle.Normal, 12f)
                    .EndChildElements()
                    .Compose();
            }
            catch (Exception e)
            {
                capi.Logger?.Warning("[AutoChisel] HUD compose failed: " + e);
            }
        }

        private void DrawVoxelPanelBg(Context ctx, ImageSurface surface, ElementBounds bounds)
        {
            VoxelTheme.DrawChrome(capi, ctx, bounds.bgDrawX, bounds.bgDrawY, bounds.OuterWidth, bounds.OuterHeight,
                "", false, 0, false, false);
        }

        private void DrawEtaText(Context ctx, ImageSurface surface, ElementBounds bounds)
        {
            string text = BuildEtaText();
            if (string.IsNullOrEmpty(text)) return;

            UiFonts.SelectMono(ctx, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(13));

            var ext = ctx.TextExtents(text);
            double tx = bounds.drawX + (bounds.InnerWidth - ext.Width) / 2 - ext.XBearing;
            double ty = bounds.drawY + (bounds.InnerHeight - ext.Height) / 2 - ext.YBearing;

            VoxelTheme.SetColor(ctx, 17, 31, 32, 0.95);
            ctx.MoveTo(tx, ty + GuiElement.scaled(2));
            ctx.ShowText(text);
            VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
            ctx.MoveTo(tx, ty);
            ctx.ShowText(text);
        }

        private void DrawWarning(Context ctx, ImageSurface surface, ElementBounds bounds)
        {
            if (string.IsNullOrEmpty(warningText)) return;

            // Measure first so we can size the pill to fit (no clipping for long text).
            UiFonts.SelectMono(ctx, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(12));
            var ext = ctx.TextExtents(warningText);

            double padX = GuiElement.scaled(12);
            double pillH = bounds.InnerHeight;
            double pillW = ext.Width + padX * 2;
            if (pillW > bounds.InnerWidth) pillW = bounds.InnerWidth;
            double pillX = bounds.drawX + (bounds.InnerWidth - pillW) / 2;
            double pillY = bounds.drawY;

            VoxelTheme.FillBox(ctx, pillX, pillY, pillW, pillH, 23, 35, 38, 0.95);
            VoxelTheme.FillBox(ctx, pillX, pillY, pillW, GuiElement.scaled(2), 255, 203, 131, 0.65);
            VoxelTheme.SetColor(ctx, 255, 203, 131, 0.85);
            ctx.LineWidth = Math.Max(1, GuiElement.scaled(1));
            ctx.Rectangle(pillX + 0.5, pillY + 0.5, pillW - 1, pillH - 1);
            ctx.Stroke();

            double tx = pillX + (pillW - ext.Width) / 2 - ext.XBearing;
            double ty = pillY + (pillH - ext.Height) / 2 - ext.YBearing;
            VoxelTheme.SetColor(ctx, 17, 31, 32, 0.95);
            ctx.MoveTo(tx, ty + GuiElement.scaled(1));
            ctx.ShowText(warningText);
            VoxelTheme.SetColor(ctx, 255, 203, 131, 1);
            ctx.MoveTo(tx, ty);
            ctx.ShowText(warningText);
        }

        private void DrawProgressBar(Context ctx, ImageSurface surface, ElementBounds bounds)
        {
            double x = bounds.drawX;
            double y = bounds.drawY;
            double w = bounds.InnerWidth;
            double h = bounds.InnerHeight;
            bool incomplete = state == ChiselHudState.Incomplete;
            double pct = Math.Clamp(progress / 100.0, 0.0, 1.0);
            double s = GuiElement.scaled(1);
            double bh = Math.Min(h, 14 * s);
            double by = y + (h - bh) / 2;

            // Inset track (#172326, border #10181b).
            VoxelTheme.DrawInset(ctx, x + 2 * s, by, w - 4 * s, bh, 1.0);

            // Incomplete has no trustworthy numeric progress: draw no segments.
            if (!incomplete)
            {
                // 36 real-progress segments, lit if i < floor(p * 36).
                const int Segments = 36;
                int lit = (int)Math.Floor(pct * Segments);
                double gap = Math.Max(1, 1.5 * s);
                double innerPad = 3 * s;
                double segW = (w - 4 * s - innerPad * 2 - gap * (Segments - 1)) / Segments;
                if (segW < 1) segW = 1;
                double segH = Math.Max(2, bh - innerPad * 2);
                for (int i = 0; i < Segments; i++)
                {
                    double sx = x + 2 * s + innerPad + i * (segW + gap);
                    bool on = i < lit;
                    if (on)
                        VoxelTheme.FillBox(ctx, sx, by + innerPad, segW, segH, 139, 228, 197, 1.0);
                    else
                        VoxelTheme.FillBox(ctx, sx, by + innerPad, segW, segH, 29, 43, 46, 0.9);
                }
            }

            UiFonts.SelectMono(ctx, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(12));
            string label = BuildProgressLabel();
            var ext = ctx.TextExtents(label);
            double tx = x + (w - ext.Width) / 2 - ext.XBearing;
            double ty = y + (h - ext.Height) / 2 - ext.YBearing;
            VoxelTheme.SetColor(ctx, 17, 31, 32, 0.95);
            ctx.MoveTo(tx, ty + GuiElement.scaled(2));
            ctx.ShowText(label);
            VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
            ctx.MoveTo(tx, ty);
            ctx.ShowText(label);
        }

        private string BuildProgressLabel()
        {
            return state == ChiselHudState.Incomplete ? "—" : $"{(int)progress}%";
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

        private bool OnStartPauseBtn()
        {
            if (state == ChiselHudState.Chiseling)
                OnPauseClicked?.Invoke();
            else
                OnStartClicked?.Invoke();
            return true;
        }

        private bool OnStopBtn()
        {
            OnStopClicked?.Invoke();
            return true;
        }

        private bool OnCenterBtn()
        {
            OnCenterToggleClicked?.Invoke();
            return true;
        }

        private bool OnCarveBtn()
        {
            OnCarveToggleClicked?.Invoke();
            return true;
        }

        public override void OnRenderGUI(float deltaTime)
        {
            if (state == ChiselHudState.Hidden) return;
            base.OnRenderGUI(deltaTime);
        }

        public override bool ShouldReceiveMouseEvents() => state != ChiselHudState.Hidden;
        public override bool ShouldReceiveKeyboardEvents() => false;
    }
}
