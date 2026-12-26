using System;
using System.Collections.Generic;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    internal readonly struct ButtonFit
    {
        public readonly double FontPx;
        public readonly double IconPx;
        public readonly double Gap;
        public readonly double X0;
        public readonly double TextX;
        public readonly double TextWidth;
        public readonly double TextMeasured;
        public readonly bool HasIcon, HasText;
        public readonly string DisplayText, PrefixText;
        public readonly double PrefixWidth;
        public readonly bool Ellipsized;

        public ButtonFit(double fontPx, double iconPx, double gap, double x0, double textX,
            double textWidth, double textMeasured, bool hasIcon, bool hasText,
            string displayText = null, string prefixText = null, double prefixWidth = 0, bool ellipsized = false)
        {
            FontPx = fontPx; IconPx = iconPx; Gap = gap; X0 = x0; TextX = textX;
            TextWidth = textWidth; TextMeasured = textMeasured; HasIcon = hasIcon; HasText = hasText;
            DisplayText = displayText; PrefixText = prefixText;
            PrefixWidth = prefixWidth; Ellipsized = ellipsized;
        }
    }

    /// <summary>
    /// Shared geometry and widgets for the voxel dialogs. Catalog, preview,
    /// splitter and button layout must stay identical across every tab.
    /// </summary>
    internal static class SharedUi
    {
        public const double DialogW = 978, ContentH = 666;
        public const double MainTop = 120, MainH = 457, StageH = 357;
        public const double FooterTop = 590, FooterH = 76;
        public const double PaneGap = 13;
        public const double MinLeftPane = 302;
        public static double MaxLeftPane => (DialogW - PaneGap) * 0.5;
        public static double ClampLeftPane(double w) => Math.Clamp(w, MinLeftPane, MaxLeftPane);
        public static double RightX(double leftPane) => ClampLeftPane(leftPane) + PaneGap;
        public static double RightW(double leftPane) => DialogW - RightX(leftPane);
        public static double DefaultPaneRatio => MinLeftPane / DialogW;
        public static double MaxPaneRatio => MaxLeftPane / DialogW;
        public static double LeftWidthForRatio(double ratio) => ClampLeftPane(ratio * DialogW);
        public static double RatioForLeftWidth(double leftWidth) => ClampLeftPane(leftWidth) / DialogW;
        public static double SavedPaneLeftWidth
        {
            get
            {
                try { return LeftWidthForRatio(ModSettings.Instance.PaneSplitRatio); }
                catch { return MinLeftPane; }
            }
        }
        public static void SavePaneRatio(ICoreClientAPI capi, double leftWidth)
        {
            try
            {
                ModSettings.Instance.PaneSplitRatio = (float)RatioForLeftWidth(leftWidth);
                ModSettings.Instance.Save(capi);
            }
            catch { }
        }

        public static ButtonFit FitButton(string text, string icon, double w, double h,
            double requestedFontPx, double requestedIconPx, double minFontPx, double gapPx, double padPx,
            System.Func<string, double, double> measure)
        {
            bool hasText = !string.IsNullOrEmpty(text);
            bool hasIcon = !string.IsNullOrEmpty(icon);
            double fontPx = Math.Max(1, requestedFontPx);
            double iconPx = hasIcon ? Math.Max(0, requestedIconPx) : 0;
            double gap = hasIcon && hasText ? Math.Max(0, gapPx) : 0;
            double available = Math.Max(1, w - Math.Max(0, padPx) * 2);
            double MeasureText() => hasText ? Math.Max(0, measure(text, fontPx)) : 0;
            double Total() => (hasIcon ? iconPx + gap : 0) + MeasureText();
            while (Total() > available && hasText && fontPx > minFontPx)
            {
                fontPx = Math.Max(minFontPx, fontPx - 0.5);
            }
            double floorIcon = Math.Min(iconPx, Math.Max(8, h * 0.28));
            while (Total() > available && hasIcon)
            {
                double over = Total() - available;
                if (iconPx > floorIcon)
                {
                    double take = Math.Min(over, iconPx - floorIcon);
                    iconPx -= take;
                }
                else if (gap > 2)
                {
                    gap = Math.Max(2, gap - Math.Min(Total() - available, gap - 2));
                }
                else
                {
                    break;
                }
            }
            double measured = MeasureText();
            double fixedPart = hasIcon ? iconPx + gap : 0;
            double drawWidth = measured;
            string displayText = hasText ? text : "";
            string prefixText = displayText;
            double prefixWidth = measured;
            bool ellipsized = false;
            if (hasText && measured > 0 && fixedPart + measured > available + 0.001)
            {
                double maxText = Math.Max(1, available - fixedPart);
                const string ellipsis = "…";
                double ellipsisWidth = Math.Max(0, measure(ellipsis, fontPx));
                ellipsized = true;
                if (ellipsisWidth > maxText)
                {
                    displayText = prefixText = "";
                    prefixWidth = drawWidth = 0;
                }
                else
                {
                    string cut = text;
                    string best = ellipsis;
                    double bestW = ellipsisWidth;
                    while (cut.Length > 0)
                    {
                        string candidate = cut + ellipsis;
                        double candidateW = Math.Max(0, measure(candidate, fontPx));
                        if (candidateW <= maxText)
                        {
                            best = candidate;
                            bestW = candidateW;
                            break;
                        }
                        cut = cut.Substring(0, cut.Length - 1);
                    }
                    displayText = best;
                    prefixText = cut;
                    prefixWidth = cut.Length > 0 ? Math.Max(0, measure(cut, fontPx)) : 0;
                    drawWidth = Math.Min(bestW, measured);
                }
            }
            double total = fixedPart + drawWidth;
            double x0 = (w - total) / 2.0;
            return new ButtonFit(fontPx, iconPx, gap, x0, x0 + fixedPart,
                drawWidth, measured, hasIcon, hasText, displayText, prefixText, prefixWidth, ellipsized);
        }

        public static void DrawCompressedText(Context ctx, ButtonFit fit, double x, double y,
            Action<double, double> drawText)
        {
            if (!fit.Ellipsized)
            {
                drawText(x, y);
                return;
            }
            if (!string.IsNullOrEmpty(fit.PrefixText) && fit.PrefixWidth > 0)
            {
                ctx.Save();
                ctx.Rectangle(x - 512, y - 256, fit.PrefixWidth + 512 + 0.75, 512);
                ctx.Clip();
                drawText(x, y);
                ctx.Restore();
            }
            if (!string.IsNullOrEmpty(fit.DisplayText))
            {
                ctx.Save();
                ctx.MoveTo(x + fit.PrefixWidth, y);
                ctx.ShowText("…");
                ctx.Restore();
            }
        }

        public static double ZoomFontPx(double s) => GuiElement.scaled(13) * Math.Max(0.0001, s);
        public static void DrawZoomPercent(Context ctx, double centerX, double centerY, int percent, double s)
        {
            UiFonts.SelectMono(ctx, FontWeight.Bold);
            ctx.SetFontSize(13 * s);
            string text = Math.Max(0, percent) + "%";
            var ext = ctx.TextExtents(text);
            VoxelTheme.SetColor(ctx, 178, 200, 192, 0.95);
            ctx.MoveTo(centerX - ext.Width / 2.0 - ext.XBearing, centerY - ext.Height / 2.0 - ext.YBearing);
            ctx.ShowText(text);
        }
        public static void DrawZoomPercent(Context ctx, double centerX, double centerY, string text, double s)
        {
            UiFonts.SelectMono(ctx, FontWeight.Bold);
            ctx.SetFontSize(13 * s);
            if (string.IsNullOrEmpty(text)) text = "100%";
            var ext = ctx.TextExtents(text);
            VoxelTheme.SetColor(ctx, 178, 200, 192, 0.95);
            ctx.MoveTo(centerX - ext.Width / 2.0 - ext.XBearing, centerY - ext.Height / 2.0 - ext.YBearing);
            ctx.ShowText(text);
        }

        public static string FitEllipsis(Context ctx, string text, double maxWidth)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (ctx.TextExtents(text).Width <= maxWidth) return text;
            string cut = text;
            while (cut.Length > 1 && ctx.TextExtents(cut + "…").Width > maxWidth)
                cut = cut.Substring(0, cut.Length - 1);
            return cut + "…";
        }

        public static string FormatScalePercent(double scale01) => ((int)Math.Round(scale01 * 100)) + "%";

        public const double PreviewDragRadiansPerPixel = Math.PI / 300.0;
        public const long PreviewRebuildIntervalMs = 33;

        public static void ClampPreviewPitch(ref double pitch)
        {
            if (pitch > Math.PI / 2 - 0.05) pitch = Math.PI / 2 - 0.05;
            if (pitch < -Math.PI / 2 + 0.05) pitch = -Math.PI / 2 + 0.05;
        }

        public static void ApplyPreviewDrag(ref double yaw, ref double pitch,
            double startYaw, double startPitch, double dx, double dy)
        {
            yaw = startYaw + dx * PreviewDragRadiansPerPixel;
            pitch = startPitch - dy * PreviewDragRadiansPerPixel;
            ClampPreviewPitch(ref pitch);
        }

        public static bool ShouldRebuildPreviewDrag(long nowMs, long lastMs) =>
            nowMs - lastMs >= PreviewRebuildIntervalMs;

        public static bool Contains(ElementBounds b, double x, double y) =>
            b != null && x >= b.absX && x < b.absX + b.OuterWidth &&
            y >= b.absY && y < b.absY + b.OuterHeight;

        public const double ScrollbarWidth = 4;
        public static readonly int ScrollTrackArgb = VoxelTheme.Argb(16, 28, 30, 120);
        public static readonly int ScrollThumbArgb = VoxelTheme.Argb(89, 143, 129, 235);

        /// <summary>Shared thin mint scrollbar for Cairo-drawn panels.</summary>
        public static void DrawCairoThinScrollbar(Context ctx, double centerX, double top, double height,
            double thumbY, double thumbH, double barW = ScrollbarWidth)
        {
            double w = Math.Max(2, barW);
            double x = centerX - w * 0.5;
            double inset = Math.Min(3, height * 0.25);
            double trackH = Math.Max(1, height - inset * 2);
            ctx.SetSourceRGBA(16 / 255.0, 28 / 255.0, 30 / 255.0, 120 / 255.0);
            ctx.Rectangle(x, top + inset, w, trackH);
            ctx.Fill();
            double ty = Math.Max(top + inset, Math.Min(top + inset + trackH - 1, thumbY));
            double th = Math.Max(1, Math.Min(trackH - (ty - top - inset), thumbH));
            ctx.SetSourceRGBA(89 / 255.0, 143 / 255.0, 129 / 255.0, 235 / 255.0);
            ctx.Rectangle(x, ty, w, th);
            ctx.Fill();
        }

        public static int Argb(int r, int g, int b, int a) => VoxelTheme.Argb(r, g, b, a);
    }

    internal struct PreviewControlsLayout
    {
        public double ToolsX, ToolsY, ZoomY, MinusX, LabelX, LabelW, PlusX;
        public double ToolWidth, ToolHeight, ToolStride, ZoomButtonWidth, ZoomHeight;
        public const double ToolSize = 34, ToolH = 33, ToolStep = 39;
        public const double ZoomLabelW = 50, ZoomLabelH = 33;

        public double ToolX(int index) => ToolsX + Math.Max(0, index) * ToolStride;

        public static PreviewControlsLayout ForStage(double stageX, double stageY, double stageW, double stageH,
            double rightMargin = 13, double topMargin = 13, double bottomMargin = 12,
            double toolWidth = ToolSize, double toolHeight = ToolH, double toolGap = 5, int toolCount = 4,
            double zoomRightMargin = 13, double zoomButtonWidth = ToolSize, double zoomGap = 4,
            double zoomLabelWidth = ZoomLabelW, double zoomHeight = ZoomLabelH)
        {
            double toolStride = toolWidth + toolGap;
            double toolsSpan = toolCount > 0 ? toolCount * toolWidth + (toolCount - 1) * toolGap : 0;
            return new PreviewControlsLayout
            {
                ToolsX = stageX + stageW - rightMargin - toolsSpan,
                ToolsY = stageY + topMargin,
                ZoomY = stageY + stageH - bottomMargin - zoomHeight,
                MinusX = stageX + stageW - zoomRightMargin - zoomButtonWidth - zoomGap - zoomLabelWidth - zoomGap - zoomButtonWidth,
                LabelX = stageX + stageW - zoomRightMargin - zoomButtonWidth - zoomGap - zoomLabelWidth,
                LabelW = zoomLabelWidth,
                PlusX = stageX + stageW - zoomRightMargin - zoomButtonWidth,
                ToolWidth = toolWidth,
                ToolHeight = toolHeight,
                ToolStride = toolStride,
                ZoomButtonWidth = zoomButtonWidth,
                ZoomHeight = zoomHeight
            };
        }

        public bool IsControlPointIn(double localX, double localY, double stageW, double stageH)
        {
            if (localY >= 13 && localY <= 46 && localX >= stageW - 164 && localX <= stageW - 13)
                return true;
            if (localY >= stageH - 45 && localY <= stageH - 12)
            {
                if (localX >= stageW - 139 && localX <= stageW - 105) return true;
                if (localX >= stageW - 47 && localX <= stageW - 13) return true;
            }
            return false;
        }
    }

    internal sealed class PaneSplitterState
    {
        public readonly double DefaultWidth, MinWidth, MaxWidth, Gap;
        public double LeftWidth;
        public bool Hovered, Dragging, Hidden;
        public double TargetLeft;
        private double dragOffset;
        public double EffectiveLeft => Dragging ? TargetLeft : LeftWidth;
        public bool ActiveCursor => Hovered || Dragging;

        public PaneSplitterState()
            : this(SharedUi.MinLeftPane, SharedUi.MinLeftPane, SharedUi.MaxLeftPane, SharedUi.PaneGap) { }
        public PaneSplitterState(double defaultWidth, double minWidth, double maxWidth, double gap)
        {
            MinWidth = minWidth; MaxWidth = Math.Max(minWidth, maxWidth); Gap = gap;
            DefaultWidth = Clamp(defaultWidth);
            LeftWidth = DefaultWidth; TargetLeft = DefaultWidth;
        }
        public double Clamp(double w) => Math.Clamp(w, MinWidth, MaxWidth);
        public void ResetWidth() { LeftWidth = DefaultWidth; TargetLeft = LeftWidth; Dragging = false; Hovered = false; }
        public void ClearHover() { Hovered = false; if (!Dragging) TargetLeft = LeftWidth; }
        public void Cancel() { Dragging = false; Hovered = false; TargetLeft = LeftWidth; }
        public bool TryBegin(double localX)
        {
            if (localX < LeftWidth || localX > LeftWidth + Gap) return false;
            Dragging = true; Hovered = true; dragOffset = localX - LeftWidth; TargetLeft = LeftWidth;
            return true;
        }
        public void DragTo(double localX)
        {
            if (!Dragging) return;
            TargetLeft = Clamp(localX - dragOffset);
        }
        public bool End(bool commit, Action<double> apply)
        {
            if (!Dragging) return false;
            Dragging = false;
            Hovered = false;
            if (commit)
            {
                LeftWidth = Clamp(TargetLeft);
                TargetLeft = LeftWidth;
                apply?.Invoke(LeftWidth);
            }
            else TargetLeft = LeftWidth;
            return true;
        }
    }

    /// <summary>
    /// Interactive gap separator shared by every browser tab. It overrides the
    /// cursor only while the pointer is on the gap or dragging; leave/release/
    /// close clears both hover and drag state.
    /// </summary>
    internal sealed class PaneSplitterElement : GuiElement
    {
        private readonly ICoreClientAPI capi;
        public readonly PaneSplitterState State;
        public Action<double> OnCommit;

        public PaneSplitterElement(ICoreClientAPI capi, PaneSplitterState state, ElementBounds bounds)
            : base(capi, bounds)
        {
            this.capi = capi;
            State = state;
        }

        public override double DrawOrder => 500.0;

        public override string MouseOverCursor => State.ActiveCursor && !State.Hidden ? "move" : null;

        public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
        {
            Bounds.CalcWorldBounds();
        }

        public override bool IsPositionInside(int posX, int posY) =>
            State.Dragging || HitScreen(posX, posY);

        public bool HitScreen(double screenX, double screenY)
        {
            if (State.Hidden || Bounds == null) return false;
            double s = GuiElement.scaled(1);
            double lx = (screenX - Bounds.renderX) / Math.Max(0.0001, s);
            double localY = (screenY - Bounds.renderY) / Math.Max(0.0001, s);
            if (localY < 0 || localY > Bounds.fixedHeight) return false;
            return lx >= State.LeftWidth && lx <= State.LeftWidth + State.Gap;
        }

        public void UpdateHover(double screenX, double screenY)
        {
            if (State.Dragging)
            {
                if (State.Hidden) { State.Cancel(); return; }
                double s = GuiElement.scaled(1);
                double lx = (screenX - Bounds.renderX) / Math.Max(0.0001, s);
                State.DragTo(lx);
                return;
            }
            State.Hovered = HitScreen(screenX, screenY);
            if (!State.Hovered) State.ClearHover();
        }

        public bool BeginDrag(double screenX, double screenY)
        {
            if (!HitScreen(screenX, screenY)) return false;
            double s = GuiElement.scaled(1);
            double lx = (screenX - Bounds.renderX) / Math.Max(0.0001, s);
            return State.TryBegin(lx);
        }

        public void DragToScreen(double screenX)
        {
            if (!State.Dragging || Bounds == null) return;
            double s = GuiElement.scaled(1);
            State.DragTo((screenX - Bounds.renderX) / Math.Max(0.0001, s));
        }

        public bool EndDrag(bool commit)
        {
            return State.End(commit, v => OnCommit?.Invoke(v));
        }

        public override void OnMouseDownOnElement(ICoreClientAPI api, MouseEvent args)
        {
            if (args.Button != EnumMouseButton.Left) return;
            if (BeginDrag(args.X, args.Y)) args.Handled = true;
        }

        public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
        {
            UpdateHover(args.X, args.Y);
        }

        public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
        {
            if (EndDrag(args.Button == EnumMouseButton.Left)) args.Handled = true;
        }

        public override void RenderInteractiveElements(float deltaTime)
        {
            if (State.Hidden || Bounds.OuterWidth <= 1) return;
            double s = GuiElement.scaled(1);
            if (!State.Hovered && !State.Dragging) return;
            double gapCenter = Bounds.renderX + (State.EffectiveLeft + State.Gap * 0.5) * s;
            DrawSplitterAccent(capi, gapCenter, Bounds.renderY, Bounds.OuterHeight, s, State.Dragging);
        }

        public static void DrawSplitterAccent(ICoreClientAPI capi, double gapCenter, double top,
            double height, double s, bool dragging)
        {
            float w = (float)Math.Max(2, 2 * s);
            int alpha = dragging ? 235 : 130;
            VoxelTheme.FillRect(capi, (float)(gapCenter - w / 2.0), (float)top,
                w, (float)height, VoxelTheme.Argb(119, 211, 178, alpha), 54f);
            // small horizontal grip bars make the drag affordance readable
            double gripW = 7 * s, gripH = Math.Max(1, s);
            for (int i = -1; i <= 1; i++)
            {
                VoxelTheme.FillRect(capi, (float)(gapCenter - gripW / 2.0),
                    (float)(top + height * 0.5 + i * 4 * s - gripH / 2.0),
                    (float)gripW, (float)gripH, VoxelTheme.Argb(119, 211, 178, alpha), 54.1f);
            }
        }

        public override void Dispose()
        {
            State.Cancel();
            base.Dispose();
        }
    }

    /// <summary>
    /// Shared thin slider used beside every numeric stepper (Settings, generator and
    /// import parameters). Dragging updates live through onValue; onCommit fires once
    /// on release, or on each click/keyboard step.
    /// </summary>
    internal sealed class VoxelSliderElement : GuiElement
    {
        private readonly ICoreClientAPI client;
        private readonly double min, max, step;
        private readonly Action<double> onValue;
        private readonly Action<double> onCommit;
        private bool dragging;
        private double value;

        public double Value => value;
        public bool Dragging => dragging;

        public VoxelSliderElement(ICoreClientAPI capi, ElementBounds bounds, double min, double max,
            double step, double value, Action<double> onValue, Action<double> onCommit) : base(capi, bounds)
        {
            client = capi;
            this.min = min;
            this.max = Math.Max(min, max);
            this.step = step > 0 ? step : 1;
            this.value = Snap(value);
            this.onValue = onValue;
            this.onCommit = onCommit;
        }

        private double Snap(double v)
        {
            if (double.IsNaN(v)) v = min;
            double snapped = min + Math.Round((v - min) / step) * step;
            return Math.Max(min, Math.Min(max, snapped));
        }

        public void SetValue(double v)
        {
            value = Snap(v);
            dragging = false;
        }

        private double ValueForScreenX(double screenX)
        {
            double w = Math.Max(1, Bounds.OuterWidth);
            double t = Math.Max(0, Math.Min(1, (screenX - Bounds.renderX) / w));
            return Snap(min + t * (max - min));
        }

        public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
        {
            Bounds.CalcWorldBounds();
        }

        private void Apply(double next)
        {
            if (Math.Abs(next - value) < 1e-9) return;
            value = next;
            onValue?.Invoke(value);
        }

        public override void OnMouseDown(ICoreClientAPI api, MouseEvent args)
        {
            if (args.Button != 0 || !IsPositionInside(args.X, args.Y)) return;
            dragging = true;
            Apply(ValueForScreenX(args.X));
            args.Handled = true;
        }

        public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
        {
            if (!dragging) return;
            Apply(ValueForScreenX(args.X));
            args.Handled = true;
        }

        public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
        {
            if (!dragging) return;
            dragging = false;
            Apply(ValueForScreenX(args.X));
            if (args.Button == 0) onCommit?.Invoke(value);
            args.Handled = true;
        }

        public override void RenderInteractiveElements(float deltaTime)
        {
            if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1) return;
            double s = GuiElement.scaled(1);
            double x = Bounds.renderX, y = Bounds.renderY, w = Bounds.OuterWidth, h = Bounds.OuterHeight;
            double trackH = Math.Max(2, 4 * s);
            double trackY = y + (h - trackH) / 2.0;
            double range = Math.Max(1e-9, max - min);
            double t = Math.Max(0, Math.Min(1, (value - min) / range));
            double fillW = Math.Max(0, w * t);
            VoxelTheme.FillRect(client, (float)x, (float)trackY, (float)w, (float)trackH,
                VoxelTheme.Argb(22, 36, 39, 235), 60f);
            if (fillW > 0.5)
                VoxelTheme.FillRect(client, (float)x, (float)trackY, (float)fillW, (float)trackH,
                    VoxelTheme.Argb(119, 211, 178, 235), 60.1f);
            double knobW = Math.Max(6, 10 * s), knobH = Math.Max(10, 18 * s);
            double knobX = x + fillW - knobW / 2.0;
            knobX = Math.Max(x - knobW / 2.0, Math.Min(x + w - knobW / 2.0, knobX));
            double knobY = y + (h - knobH) / 2.0;
            VoxelTheme.FillRect(client, (float)knobX, (float)knobY, (float)knobW, (float)knobH,
                VoxelTheme.Argb(dragging ? 253 : 200, dragging ? 240 : 224, dragging ? 205 : 196, 255), 60.2f);
            VoxelTheme.FillRect(client, (float)(knobX + knobW / 2.0 - 1 * s), (float)(knobY + 3 * s),
                (float)Math.Max(1, 2 * s), (float)Math.Max(1, knobH - 6 * s),
                VoxelTheme.Argb(26, 40, 43, 235), 60.3f);
        }
    }

    /// <summary>
    /// Single thin scrollbar shared by every scrollable studio/settings panel.
    /// It renders nothing unless the content actually overflows its viewport.
    /// </summary>
    internal sealed class ThinScrollbarElement : GuiElement
    {
        private readonly ICoreClientAPI client;
        private readonly Action<double> onScrollChanged;
        private double viewportH = 1, contentH, scrollPx;
        private bool dragging;
        private double dragOffset;

        public ThinScrollbarElement(ICoreClientAPI capi, ElementBounds bounds, Action<double> onScrollChanged)
            : base(capi, bounds)
        {
            client = capi;
            this.onScrollChanged = onScrollChanged;
        }

        public bool HasOverflow => contentH > viewportH + 0.5;
        public double ContentHeight => contentH;
        public double ViewportHeight => viewportH;
        public double ScrollPx => scrollPx;

        private double Sc => GuiElement.scaled(1);

        private void Clamp()
        {
            scrollPx = Math.Clamp(scrollPx, 0, Math.Max(0, contentH - viewportH));
        }

        public void SetHeights(double vh, double ch)
        {
            viewportH = Math.Max(1, vh);
            contentH = Math.Max(0, ch);
            Clamp();
        }

        public void SetScroll(double value)
        {
            scrollPx = value;
            Clamp();
        }

        public void ScrollBy(double deltaPx)
        {
            if (!HasOverflow) return;
            double old = scrollPx;
            scrollPx = old + deltaPx;
            Clamp();
            if (scrollPx != old) onScrollChanged?.Invoke(scrollPx);
        }

        private double ThumbGeometry(out double trackTop, out double trackH, out double thumbH)
        {
            double s = Sc;
            trackTop = Bounds.renderY + 3 * s;
            trackH = Math.Max(1, Bounds.OuterHeight - 6 * s);
            thumbH = Math.Max(24 * s, Math.Min(trackH, trackH * viewportH / Math.Max(1, contentH)));
            return trackTop + (trackH - thumbH) * Math.Clamp(scrollPx / Math.Max(1, contentH - viewportH), 0, 1);
        }

        public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
        {
            Bounds.CalcWorldBounds();
        }

        public override void OnMouseDown(ICoreClientAPI api, MouseEvent args)
        {
            if (!HasOverflow || args.Button != 0 || !Bounds.PointInside(args.X, args.Y)) return;
            double thumbY = ThumbGeometry(out _, out _, out double thumbH);
            if (args.Y >= thumbY && args.Y <= thumbY + thumbH) dragOffset = args.Y - thumbY;
            else
            {
                dragOffset = thumbH / 2.0;
                DragTo(args.Y);
            }
            dragging = true;
            args.Handled = true;
        }

        private void DragTo(double screenY)
        {
            double thumbY = ThumbGeometry(out double trackTop, out double trackH, out double thumbH);
            double span = Math.Max(1, trackH - thumbH);
            double t = Math.Clamp((screenY - dragOffset - trackTop) / span, 0, 1);
            scrollPx = t * Math.Max(0, contentH - viewportH);
            Clamp();
            onScrollChanged?.Invoke(scrollPx);
        }

        public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
        {
            if (!dragging) return;
            DragTo(args.Y);
            args.Handled = true;
        }

        public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
        {
            if (!dragging) return;
            dragging = false;
            args.Handled = true;
        }

        public override void OnMouseWheel(ICoreClientAPI api, MouseWheelEventArgs args)
        {
            if (args.IsHandled || !HasOverflow) return;
            if (!Bounds.PointInside(api.Input.MouseX, api.Input.MouseY)) return;
            ScrollBy(-Math.Sign(args.delta) * 60 * Sc);
            args.SetHandled(true);
        }

        public override void RenderInteractiveElements(float deltaTime)
        {
            if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1 || !HasOverflow) return;
            double s = Sc;
            double rightEdge = Bounds.renderX + (Bounds.OuterWidth + SharedUi.ScrollbarWidth * s) / 2.0;
            CatalogGrid.DrawThinScrollbar(client, rightEdge, Bounds.renderY, Bounds.OuterHeight,
                contentH, viewportH, scrollPx, s, 52f, 53f, 0);
        }
    }

    /// <summary>
    /// Shared scene ground/ruler toggle state for Models, Studio and embedded Materials previews.
    /// </summary>
    internal sealed class StageViewState
    {
        public StageGroundMode Ground = StageGroundMode.Grid;
        public bool Ruler = true;

        public void ToggleGround()
        {
            Ground = Ground == StageGroundMode.Grid ? StageGroundMode.GameTexture : StageGroundMode.Grid;
        }

        public void ToggleRuler()
        {
            Ruler = !Ruler;
        }
    }
}
