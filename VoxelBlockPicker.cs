using System;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    public readonly struct VoxelBlockPickerRect
    {
        public readonly double X, Y, W, H;

        public VoxelBlockPickerRect(double x, double y, double w, double h)
        {
            X = x; Y = y; W = w; H = h;
        }

        public double Right => X + W;
        public double Bottom => Y + H;

        public bool Contains(double x, double y)
            => x >= X && x < X + W && y >= Y && y < Y + H;
    }

    public readonly struct VoxelBlockPickerPlacement
    {
        public readonly double X, Y, W, H;
        public readonly double RowHeight;
        public readonly double Padding;
        public readonly double Scale;
        public readonly int VisibleRows;
        public readonly bool OpenedAbove;
        public readonly double ScrollbarWidth;
        public readonly double ScrollbarGap;
        public readonly bool HasScrollbar;

        public VoxelBlockPickerPlacement(double x, double y, double w, double h,
            double rowHeight, double padding, double scale, int visibleRows,
            bool openedAbove, double scrollbarWidth, double scrollbarGap, bool hasScrollbar)
        {
            X = x; Y = y; W = w; H = h;
            RowHeight = rowHeight;
            Padding = padding;
            Scale = scale;
            VisibleRows = visibleRows;
            OpenedAbove = openedAbove;
            ScrollbarWidth = scrollbarWidth;
            ScrollbarGap = scrollbarGap;
            HasScrollbar = hasScrollbar;
        }

        public VoxelBlockPickerRect Bounds => new VoxelBlockPickerRect(X, Y, W, H);
        public double RowX => X + Padding;
        public double RowRight => RowX + Math.Max(0, W - 2 * Padding - (HasScrollbar ? ScrollbarWidth + ScrollbarGap : 0));
        public double ScrollbarX => X + W - Padding - ScrollbarWidth;
        public double TrackY => Y + Padding;
        public double TrackH => Math.Max(0, H - 2 * Padding);
    }

    // shortcut: intermediate single-column list without search/two-column/hover preview; upgrade with the full material picker redesign
    public static class VoxelBlockPickerLayout
    {
        public const int MaxVisibleRows = 8;
        public const double BaseRowHeight = 30;
        public const double BasePadding = 6;
        public const double BaseGap = 4;
        public const double BaseMargin = 8;
        public const double BaseMinWidth = 220;
        public const double BaseScrollbarWidth = 8;
        public const double BaseScrollbarGap = 8;
        public const double BaseMinThumbHeight = 20;
        public const int WheelRows = 3;

        public static VoxelBlockPickerPlacement ComputePlacement(
            double anchorX, double anchorY, double anchorW, double anchorH,
            double dialogX, double dialogY, double dialogW, double dialogH,
            int itemCount, double s = 1)
        {
            s = Math.Max(0.0001, s);
            double rowHeight = BaseRowHeight * s;
            double padding = BasePadding * s;
            double gap = BaseGap * s;
            double margin = BaseMargin * s;
            double scrollbarWidth = BaseScrollbarWidth * s;
            double scrollbarGap = BaseScrollbarGap * s;

            double minX = dialogX + margin;
            double maxX = dialogX + dialogW - margin;
            if (maxX < minX) { minX = dialogX; maxX = dialogX + dialogW; }
            double availableW = Math.Max(1, maxX - minX);
            double wantedW = Math.Max(anchorW, BaseMinWidth * s);
            double w = Math.Min(wantedW, availableW);
            double x = Math.Clamp(anchorX, minX, Math.Max(minX, maxX - w));

            int rowSlots = Math.Max(1, Math.Min(MaxVisibleRows, Math.Max(1, itemCount)));
            double naturalH = 2 * padding + rowSlots * rowHeight;

            double minY = dialogY + margin;
            double maxY = dialogY + dialogH - margin;
            if (maxY < minY) { minY = dialogY; maxY = dialogY + dialogH; }
            double belowTop = anchorY + anchorH + gap;
            double aboveBottom = anchorY - gap;
            double belowSpace = Math.Max(0, maxY - belowTop);
            double aboveSpace = Math.Max(0, aboveBottom - minY);

            bool above;
            double space;
            if (naturalH <= belowSpace + 0.001) { above = false; space = belowSpace; }
            else if (naturalH <= aboveSpace + 0.001) { above = true; space = aboveSpace; }
            else if (belowSpace >= aboveSpace) { above = false; space = belowSpace; }
            else { above = true; space = aboveSpace; }

            double h = Math.Min(naturalH, space);
            int visibleRows = (int)Math.Floor((h - 2 * padding + 0.001) / rowHeight);
            visibleRows = Math.Clamp(visibleRows, 0, rowSlots);
            if (visibleRows > 0) h = 2 * padding + visibleRows * rowHeight;
            else h = Math.Max(0, h);
            double y = above ? aboveBottom - h : belowTop;

            return new VoxelBlockPickerPlacement(x, y, w, h, rowHeight, padding, s,
                visibleRows, above, scrollbarWidth, scrollbarGap, itemCount > visibleRows);
        }

        public static int ClampScroll(int scrollRow, int visibleRows, int totalRows)
        {
            int maxScroll = Math.Max(0, totalRows - Math.Max(1, visibleRows));
            return Math.Clamp(scrollRow, 0, maxScroll);
        }

        public static int ScrollToVisible(int scrollRow, int visibleRows, int index)
        {
            if (visibleRows <= 0 || index < 0) return scrollRow;
            if (index < scrollRow) return index;
            if (index >= scrollRow + visibleRows) return index - visibleRows + 1;
            return scrollRow;
        }

        public static int HitRow(double x, double y, VoxelBlockPickerPlacement p,
            int scrollRow, int totalRows)
        {
            if (totalRows <= 0 || p.VisibleRows <= 0) return -1;
            if (x < p.RowX || x >= p.RowRight) return -1;
            double local = y - (p.Y + p.Padding);
            if (local < 0) return -1;
            int slot = (int)Math.Floor(local / p.RowHeight);
            if (slot < 0 || slot >= p.VisibleRows) return -1;
            int index = scrollRow + slot;
            return index >= 0 && index < totalRows ? index : -1;
        }

        public static VoxelBlockPickerRect GetThumb(double trackX, double trackY,
            double trackW, double trackH, int scrollRow, int visibleRows, int totalRows,
            double minThumbHeight)
        {
            if (trackH <= 0 || totalRows <= 0 || visibleRows <= 0)
                return new VoxelBlockPickerRect(trackX, trackY, trackW, 0);
            double thumbH = trackH * Math.Min(visibleRows, totalRows) / totalRows;
            double minH = Math.Min(Math.Max(0, minThumbHeight), trackH);
            thumbH = Math.Clamp(thumbH, minH, trackH);
            int maxScroll = Math.Max(0, totalRows - visibleRows);
            double frac = maxScroll == 0 ? 0 : Math.Clamp(scrollRow / (double)maxScroll, 0, 1);
            double thumbY = trackY + (trackH - thumbH) * frac;
            return new VoxelBlockPickerRect(trackX, thumbY, trackW, thumbH);
        }

        public static int ScrollFromThumbTop(double thumbTop, double trackY, double trackH,
            double thumbH, int visibleRows, int totalRows)
        {
            int maxScroll = Math.Max(0, totalRows - visibleRows);
            double span = trackH - thumbH;
            if (maxScroll == 0 || span <= 0.0001) return 0;
            double frac = Math.Clamp((thumbTop - trackY) / span, 0, 1);
            return (int)Math.Round(frac * maxScroll, MidpointRounding.AwayFromZero);
        }
    }

    public enum VoxelBlockPickerVisualState
    {
        Normal,
        Hover,
        Open
    }

    public static class VoxelBlockPickerStyle
    {
        public static string FitText(Context ctx, string text, double maxWidth)
        {
            if (string.IsNullOrEmpty(text) || maxWidth <= 0) return "";
            if (ctx.TextExtents(text).Width <= maxWidth) return text;
            const string suffix = "…";
            if (ctx.TextExtents(suffix).Width > maxWidth) return "";
            int lo = 0, hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (ctx.TextExtents(text.Substring(0, mid) + suffix).Width <= maxWidth) lo = mid;
                else hi = mid - 1;
            }
            if (lo > 0 && char.IsHighSurrogate(text[lo - 1])) lo--;
            return text.Substring(0, lo) + suffix;
        }

        public static void DrawField(Context ctx, double w, double h, string label,
            VoxelBlockPickerVisualState state, bool muted = false, double s = 1)
        {
            if (w <= 0 || h <= 0) return;
            s = Math.Max(0.0001, s);
            double border = Math.Max(1, 2 * s);
            bool hover = state == VoxelBlockPickerVisualState.Hover;
            bool open = state == VoxelBlockPickerVisualState.Open;
            bool lit = hover || open;

            VoxelTheme.FillBox(ctx, 0, 2 * s, w, h, 16, 25, 28, 0.9);
            VoxelTheme.FillBox(ctx, 0, 0, w, h,
                lit ? 119 : 18, lit ? 211 : 30, lit ? 178 : 33, 1);
            VoxelTheme.FillBox(ctx, border, border, w - 2 * border, h - 2 * border,
                open ? 40 : hover ? 52 : 56,
                open ? 84 : hover ? 79 : 75,
                open ? 79 : hover ? 80 : 79, 1);
            if (open)
            {
                VoxelTheme.FillBox(ctx, border, border, w - 2 * border,
                    Math.Min(h - 2 * border, 3 * s), 139, 228, 197, 0.20);
                double bottomH = Math.Min(h - 2 * border, 4 * s);
                VoxelTheme.FillBox(ctx, border, h - border - bottomH,
                    w - 2 * border, bottomH, 20, 44, 43, 1);
            }
            else if (hover)
            {
                VoxelTheme.FillBox(ctx, border, border, w - 2 * border,
                    Math.Min(h - 2 * border, 3 * s), 139, 228, 197, 0.14);
                double bottomH = Math.Min(h - 2 * border, 4 * s);
                VoxelTheme.FillBox(ctx, border, h - border - bottomH,
                    w - 2 * border, bottomH, 0, 0, 0, 0.18);
            }
            else
            {
                VoxelTheme.FillBox(ctx, border, border, w - 2 * border,
                    Math.Min(h - 2 * border, 3 * s), 255, 255, 255, 0.12);
                double bottomH = Math.Min(h - 2 * border, 4 * s);
                VoxelTheme.FillBox(ctx, border, h - border - bottomH,
                    w - 2 * border, bottomH, 0, 0, 0, 0.2);
            }

            double arrowW = Math.Min(w * 0.4, 32 * s);
            double sepX = w - arrowW;
            VoxelTheme.SetColor(ctx, lit ? 119 : 80, lit ? 211 : 102, lit ? 178 : 101, lit ? 0.55 : 0.45);
            ctx.LineWidth = Math.Max(1, s);
            ctx.MoveTo(sepX, 5 * s);
            ctx.LineTo(sepX, h - 5 * s);
            ctx.Stroke();

            double cx = sepX + arrowW / 2;
            double cy = h / 2;
            DrawChevron(ctx, cx, cy, s, open,
                open ? 176 : hover ? 139 : 119,
                open ? 255 : hover ? 228 : 211,
                open ? 223 : hover ? 197 : 178, 1);

            double left = 10 * s;
            double textMaxW = Math.Max(0, sepX - left - 8 * s);
            UiFonts.Select(ctx, FontWeight.Normal);
            ctx.SetFontSize(Math.Max(9, 13 * s));
            string shown = FitText(ctx, label ?? "", textMaxW);
            if (shown.Length == 0) return;
            if (muted) VoxelTheme.SetColor(ctx, 178, 200, 192, 1);
            else if (open) VoxelTheme.SetColor(ctx, 176, 255, 223, 1);
            else if (hover) VoxelTheme.SetColor(ctx, 200, 255, 234, 1);
            else VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
            var ext = ctx.TextExtents(shown);
            ctx.MoveTo(left - ext.XBearing, (h - ext.Height) / 2 - ext.YBearing);
            ctx.ShowText(shown);
        }

        public static void DrawPopup(Context ctx, double w, double h, string[] names,
            int selectedIndex, int hoveredIndex, int scrollRow, int visibleRows,
            bool hasScrollbar, bool scrollbarActive, double s = 1)
        {
            if (w <= 0 || h <= 0) return;
            s = Math.Max(0.0001, s);
            double border = Math.Max(1, 2 * s);
            VoxelTheme.FillBox(ctx, 0, 0, w, h, 12, 21, 23, 1);
            VoxelTheme.FillBox(ctx, border, border, w - 2 * border, h - 2 * border, 23, 35, 38, 1);
            VoxelTheme.FillBox(ctx, border, border, w - 2 * border,
                Math.Min(2 * s, h - 2 * border), 119, 211, 178, 0.10);
            VoxelTheme.SetColor(ctx, 119, 211, 178, 1);
            ctx.LineWidth = border;
            ctx.Rectangle(border / 2, border / 2, w - border, h - border);
            ctx.Stroke();

            int total = names?.Length ?? 0;
            if (total == 0 || visibleRows <= 0) return;

            double padding = VoxelBlockPickerLayout.BasePadding * s;
            double rowH = VoxelBlockPickerLayout.BaseRowHeight * s;
            double sw = VoxelBlockPickerLayout.BaseScrollbarWidth * s;
            double sgap = VoxelBlockPickerLayout.BaseScrollbarGap * s;
            double rowX = padding;
            double rowW = Math.Max(0, w - 2 * padding - (hasScrollbar ? sw + sgap : 0));
            double checkCol = 24 * s;

            ctx.Save();
            ctx.Rectangle(border, border, w - 2 * border, h - 2 * border);
            ctx.Clip();

            for (int slot = 0; slot < visibleRows; slot++)
            {
                int index = scrollRow + slot;
                if (index < 0 || index >= total) break;
                double rowTop = padding + slot * rowH;
                double ry = rowTop + 1 * s;
                double rh = Math.Max(1, rowH - 2 * s);
                bool selected = index == selectedIndex;
                bool hovered = index == hoveredIndex;
                if (selected)
                {
                    VoxelTheme.FillBox(ctx, rowX, ry, rowW, rh, 40, 84, 79, 1);
                    VoxelTheme.FillBox(ctx, rowX, ry, rowW, Math.Min(2 * s, rh), 139, 228, 197, 0.20);
                    VoxelTheme.FillBox(ctx, rowX, ry, Math.Min(2 * s, rowW), rh, 119, 211, 178, 1);
                    VoxelTheme.SetColor(ctx, 119, 211, 178, 0.55);
                    ctx.LineWidth = Math.Max(1, s);
                    ctx.Rectangle(rowX + 0.5 * s, ry + 0.5 * s,
                        Math.Max(0, rowW - s), Math.Max(0, rh - s));
                    ctx.Stroke();
                }
                else if (hovered)
                {
                    VoxelTheme.FillBox(ctx, rowX, ry, rowW, rh, 35, 66, 62, 1);
                    VoxelTheme.FillBox(ctx, rowX, ry, Math.Min(2 * s, rowW), rh, 119, 211, 178, 1);
                    VoxelTheme.SetColor(ctx, 119, 211, 178, 0.35);
                    ctx.LineWidth = Math.Max(1, s);
                    ctx.Rectangle(rowX + 0.5 * s, ry + 0.5 * s,
                        Math.Max(0, rowW - s), Math.Max(0, rh - s));
                    ctx.Stroke();
                }

                double cy = ry + rh / 2;
                if (selected)
                    DrawCheck(ctx, rowX + checkCol / 2, cy, s, 176, 255, 223, 1);

                double textX = rowX + checkCol;
                double textMaxW = Math.Max(0, rowX + rowW - textX - 8 * s);
                bool bold = selected || hovered;
                UiFonts.Select(ctx, bold ? FontWeight.Bold : FontWeight.Normal);
                ctx.SetFontSize(Math.Max(9, 13 * s));
                string shown = FitText(ctx, names[index] ?? "", textMaxW);
                if (shown.Length == 0) continue;
                if (selected) VoxelTheme.SetColor(ctx, 176, 255, 223, 1);
                else if (hovered) VoxelTheme.SetColor(ctx, 200, 255, 234, 1);
                else if (index == 0) VoxelTheme.SetColor(ctx, 178, 200, 192, 1);
                else VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
                var ext = ctx.TextExtents(shown);
                ctx.MoveTo(textX - ext.XBearing, cy - ext.Height / 2 - ext.YBearing);
                ctx.ShowText(shown);
            }

            if (hasScrollbar)
            {
                double trackX = w - padding - sw;
                double trackY = padding;
                double trackH = Math.Max(0, h - 2 * padding);
                VoxelTheme.FillBox(ctx, trackX, trackY, sw, trackH, 16, 24, 27, 1);
                VoxelTheme.SetColor(ctx, 80, 97, 96, 0.55);
                ctx.LineWidth = Math.Max(1, s);
                ctx.Rectangle(trackX + 0.5 * s, trackY + 0.5 * s,
                    Math.Max(0, sw - s), Math.Max(0, trackH - s));
                ctx.Stroke();
                var thumb = VoxelBlockPickerLayout.GetThumb(trackX, trackY, sw, trackH,
                    scrollRow, visibleRows, total, VoxelBlockPickerLayout.BaseMinThumbHeight * s);
                if (thumb.H > 0)
                {
                    VoxelTheme.FillBox(ctx, thumb.X, thumb.Y, thumb.W, thumb.H,
                        scrollbarActive ? 119 : 89, scrollbarActive ? 211 : 143, scrollbarActive ? 178 : 129, 1);
                    VoxelTheme.FillBox(ctx, thumb.X, thumb.Y, thumb.W, Math.Min(2 * s, thumb.H),
                        scrollbarActive ? 176 : 119, scrollbarActive ? 255 : 211, scrollbarActive ? 223 : 178, 1);
                    double bottomH = Math.Min(2 * s, thumb.H);
                    VoxelTheme.FillBox(ctx, thumb.X, thumb.Y + thumb.H - bottomH, thumb.W, bottomH,
                        scrollbarActive ? 64 : 45, scrollbarActive ? 112 : 75, scrollbarActive ? 101 : 70, 1);
                }
            }

            ctx.Restore();
        }

        private static void DrawChevron(Context ctx, double cx, double cy, double s,
            bool up, int r, int g, int b, double alpha)
        {
            double halfW = 5 * s;
            double halfH = 2.5 * s;
            ctx.Save();
            ctx.LineCap = LineCap.Round;
            ctx.LineJoin = LineJoin.Round;
            VoxelTheme.SetColor(ctx, r, g, b, alpha);
            ctx.LineWidth = Math.Max(1.2, 1.8 * s);
            if (up)
            {
                ctx.MoveTo(cx - halfW, cy + halfH);
                ctx.LineTo(cx, cy - halfH);
                ctx.LineTo(cx + halfW, cy + halfH);
            }
            else
            {
                ctx.MoveTo(cx - halfW, cy - halfH);
                ctx.LineTo(cx, cy + halfH);
                ctx.LineTo(cx + halfW, cy - halfH);
            }
            ctx.Stroke();
            ctx.Restore();
        }

        private static void DrawCheck(Context ctx, double cx, double cy, double s,
            int r, int g, int b, double alpha)
        {
            ctx.Save();
            ctx.LineCap = LineCap.Round;
            ctx.LineJoin = LineJoin.Round;
            VoxelTheme.SetColor(ctx, r, g, b, alpha);
            ctx.LineWidth = Math.Max(1.5, 2 * s);
            ctx.MoveTo(cx - 5 * s, cy);
            ctx.LineTo(cx - 1.5 * s, cy + 3.5 * s);
            ctx.LineTo(cx + 5.5 * s, cy - 4 * s);
            ctx.Stroke();
            ctx.Restore();
        }
    }

    /// <summary>
    /// Closed Voxel-styled block selector; opens the shared root overlay.
    /// </summary>
    public sealed class VoxelBlockPickerField : GuiElement
    {
        private readonly ICoreClientAPI capi;
        private readonly VoxelBlockPickerOverlay overlay;
        private readonly int rowIndex;
        private readonly string[] names;
        private readonly int selectedIndex;
        private readonly Action<int, string> onSelected;
        private LoadedTexture normalTex;
        private LoadedTexture hoverTex;
        private LoadedTexture openTex;
        private bool isOver;

        public VoxelBlockPickerField(ICoreClientAPI capi, VoxelBlockPickerOverlay overlay,
            int rowIndex, string[] names, int selectedIndex,
            Action<int, string> onSelected, ElementBounds bounds) : base(capi, bounds)
        {
            this.capi = capi;
            this.overlay = overlay;
            this.rowIndex = rowIndex;
            this.names = names ?? Array.Empty<string>();
            this.selectedIndex = selectedIndex;
            this.onSelected = onSelected;
        }

        public override bool Focusable => false;

        public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
        {
            Bounds.CalcWorldBounds();
            int w = Math.Max(1, (int)Math.Ceiling(Bounds.OuterWidth));
            int h = Math.Max(1, (int)Math.Ceiling(Bounds.OuterHeight));
            ReleaseTextures();
            normalTex = ComposeState(w, h, VoxelBlockPickerVisualState.Normal);
            hoverTex = ComposeState(w, h, VoxelBlockPickerVisualState.Hover);
            openTex = ComposeState(w, h, VoxelBlockPickerVisualState.Open);
        }

        private LoadedTexture ComposeState(int w, int h, VoxelBlockPickerVisualState state)
        {
            var tex = new LoadedTexture(capi);
            using var surface = new ImageSurface(Format.ARGB32, w, h);
            using var ctx = new Context(surface);
            string label = selectedIndex >= 0 && selectedIndex < names.Length
                ? names[selectedIndex] : "";
            VoxelBlockPickerStyle.DrawField(ctx, w, h, label, state,
                selectedIndex <= 0, GuiElement.scaled(1));
            capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref tex);
            return tex;
        }

        private void ReleaseTextures()
        {
            try { normalTex?.Dispose(); } catch { }
            normalTex = null;
            try { hoverTex?.Dispose(); } catch { }
            hoverTex = null;
            try { openTex?.Dispose(); } catch { }
            openTex = null;
        }

        public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
        {
            isOver = Bounds.PointInside(api.Input.MouseX, api.Input.MouseY);
        }

        public override void OnMouseDownOnElement(ICoreClientAPI api, MouseEvent args)
        {
            if (args.Button != EnumMouseButton.Left) return;
            if (overlay == null || overlay.IsOpen) return;
            base.OnMouseDownOnElement(api, args);
            try { api.Gui.PlaySound("menubutton"); } catch { }
            overlay.Open(rowIndex, Bounds, selectedIndex, onSelected);
        }

        public override void RenderInteractiveElements(float deltaTime)
        {
            if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1) return;
            bool open = overlay != null && overlay.IsOpen && overlay.OpenRow == rowIndex;
            var tex = open ? openTex : (isOver ? hoverTex : normalTex);
            if (tex == null || tex.TextureId == 0) return;
            capi.Render.Render2DTexturePremultipliedAlpha(tex.TextureId,
                (float)Bounds.renderX, (float)Bounds.renderY,
                (float)Bounds.OuterWidth, (float)Bounds.OuterHeight, 50f);
        }

        public override void Dispose()
        {
            ReleaseTextures();
            base.Dispose();
        }
    }

    /// <summary>
    /// Root-level popup overlay. Registered before every other interactive
    /// element and rendered above them so an open list owns clicks, wheel and
    /// keyboard without passing events to rows, buttons or the preview.
    /// </summary>
    public sealed class VoxelBlockPickerOverlay : GuiElement
    {
        private readonly ICoreClientAPI capi;
        private readonly string[] values;
        private readonly string[] names;
        private VoxelBlockPickerPlacement placement;
        private VoxelBlockPickerRect anchorRect;
        private Action<int, string> onSelected;
        private int activeRow = -1;
        private int selectedIndex;
        private int hoveredIndex = -1;
        private int scrollRow;
        private bool open;
        private bool dirty = true;
        private bool draggingScrollbar;
        private bool scrollbarHover;
        private bool swallowMouseUp;
        private double dragOffset;
        private LoadedTexture popupTex;

        public VoxelBlockPickerOverlay(ICoreClientAPI capi, string[] values, string[] names,
            ElementBounds bounds) : base(capi, bounds)
        {
            this.capi = capi;
            this.values = values ?? Array.Empty<string>();
            this.names = names ?? Array.Empty<string>();
        }

        public override double DrawOrder => 250.0;
        public override bool Focusable => false;
        public bool IsOpen => open;
        internal int OpenRow => activeRow;
        internal VoxelBlockPickerPlacement Placement => placement;
        internal int SelectedIndex => selectedIndex;
        internal int HoverIndex => hoveredIndex;
        internal int ScrollRow => scrollRow;

        public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
        {
            Bounds.CalcWorldBounds();
        }

        public void Open(int row, ElementBounds anchor, int selectedIndex,
            Action<int, string> onSelected)
        {
            if (anchor != null && (anchor.OuterWidth <= 0 || anchor.OuterHeight <= 0))
                anchor.CalcWorldBounds();
            if (Bounds.OuterWidth <= 0 || Bounds.OuterHeight <= 0)
                Bounds.CalcWorldBounds();
            OpenAt(row, anchor, Bounds, selectedIndex, onSelected);
        }

        internal void OpenAt(int row, ElementBounds anchor, ElementBounds dialog,
            int selectedIndex, Action<int, string> onSelected)
        {
            if (anchor == null || dialog == null) return;
            if (anchor.OuterWidth <= 0 || anchor.OuterHeight <= 0) anchor.CalcWorldBounds();
            if (dialog.OuterWidth <= 0 || dialog.OuterHeight <= 0) dialog.CalcWorldBounds();
            double s = GuiElement.scaled(1);
            placement = VoxelBlockPickerLayout.ComputePlacement(
                anchor.renderX, anchor.renderY, anchor.OuterWidth, anchor.OuterHeight,
                dialog.renderX, dialog.renderY, dialog.OuterWidth, dialog.OuterHeight,
                values.Length, s);
            anchorRect = new VoxelBlockPickerRect(anchor.renderX, anchor.renderY,
                anchor.OuterWidth, anchor.OuterHeight);
            activeRow = row;
            this.selectedIndex = values.Length == 0 ? 0 : Math.Clamp(selectedIndex, 0, values.Length - 1);
            hoveredIndex = this.selectedIndex;
            this.onSelected = onSelected;
            scrollRow = 0;
            int visible = Math.Max(1, placement.VisibleRows);
            scrollRow = VoxelBlockPickerLayout.ScrollToVisible(0, visible, this.selectedIndex);
            scrollRow = VoxelBlockPickerLayout.ClampScroll(scrollRow, visible, values.Length);
            draggingScrollbar = false;
            scrollbarHover = false;
            swallowMouseUp = false;
            open = true;
            dirty = true;
            ReleasePopupTexture();
        }

        public void Close()
        {
            open = false;
            draggingScrollbar = false;
            scrollbarHover = false;
            hoveredIndex = -1;
            activeRow = -1;
            onSelected = null;
            scrollRow = 0;
            dirty = true;
            ReleasePopupTexture();
        }

        public override bool IsPositionInside(int posX, int posY)
        {
            return open || base.IsPositionInside(posX, posY);
        }

        private void ReleasePopupTexture()
        {
            try { popupTex?.Dispose(); } catch { }
            popupTex = null;
        }

        private int HitRowAt(double x, double y)
        {
            return VoxelBlockPickerLayout.HitRow(x, y, placement, scrollRow, values.Length);
        }

        private bool IsOnScrollbar(double x, double y)
        {
            if (!placement.HasScrollbar) return false;
            double s = placement.Scale;
            double laneX = placement.ScrollbarX - 2 * s;
            double laneRight = placement.ScrollbarX + placement.ScrollbarWidth + 2 * s;
            return x >= laneX && x <= laneRight &&
                y >= placement.TrackY && y <= placement.TrackY + placement.TrackH;
        }

        private VoxelBlockPickerRect CurrentThumb()
        {
            return VoxelBlockPickerLayout.GetThumb(placement.ScrollbarX, placement.TrackY,
                placement.ScrollbarWidth, placement.TrackH, scrollRow,
                Math.Max(1, placement.VisibleRows), values.Length,
                VoxelBlockPickerLayout.BaseMinThumbHeight * placement.Scale);
        }

        private void BeginScrollbarDrag(double y)
        {
            var thumb = CurrentThumb();
            if (y >= thumb.Y && y <= thumb.Bottom)
            {
                dragOffset = y - thumb.Y;
            }
            else
            {
                dragOffset = thumb.H / 2;
                double maxTop = Math.Max(placement.TrackY, placement.TrackY + placement.TrackH - thumb.H);
                double top = Math.Clamp(y - dragOffset, placement.TrackY, maxTop);
                SetScroll(VoxelBlockPickerLayout.ScrollFromThumbTop(top, placement.TrackY,
                    placement.TrackH, thumb.H, Math.Max(1, placement.VisibleRows), values.Length));
            }
            draggingScrollbar = true;
            hoveredIndex = -1;
            dirty = true;
        }

        private void UpdateScrollbarDrag(double y)
        {
            var thumb = CurrentThumb();
            double maxTop = Math.Max(placement.TrackY, placement.TrackY + placement.TrackH - thumb.H);
            double top = Math.Clamp(y - dragOffset, placement.TrackY, maxTop);
            SetScroll(VoxelBlockPickerLayout.ScrollFromThumbTop(top, placement.TrackY,
                placement.TrackH, thumb.H, Math.Max(1, placement.VisibleRows), values.Length));
        }

        private void SetScroll(int next)
        {
            next = VoxelBlockPickerLayout.ClampScroll(next,
                Math.Max(1, placement.VisibleRows), values.Length);
            if (next == scrollRow) return;
            scrollRow = next;
            dirty = true;
        }

        private void EnsureHoverVisible()
        {
            int visible = Math.Max(1, placement.VisibleRows);
            scrollRow = VoxelBlockPickerLayout.ScrollToVisible(scrollRow, visible, hoveredIndex);
            scrollRow = VoxelBlockPickerLayout.ClampScroll(scrollRow, visible, values.Length);
        }

        private void Select(int index)
        {
            if (index < 0 || index >= values.Length) return;
            selectedIndex = index;
            int row = activeRow;
            string value = values[index];
            var callback = onSelected;
            Close();
            try { capi.Gui.PlaySound("toggleswitch"); } catch { }
            callback?.Invoke(row, value);
        }

        public override void OnMouseDown(ICoreClientAPI api, MouseEvent args)
        {
            if (!open) return;
            swallowMouseUp = true;
            args.Handled = true;
            if (args.Button != EnumMouseButton.Left)
            {
                Close();
                return;
            }
            if (anchorRect.Contains(args.X, args.Y))
            {
                Close();
                return;
            }
            if (IsOnScrollbar(args.X, args.Y))
            {
                BeginScrollbarDrag(args.Y);
                return;
            }
            int hit = HitRowAt(args.X, args.Y);
            if (hit >= 0)
            {
                Select(hit);
                return;
            }
            if (!placement.Bounds.Contains(args.X, args.Y))
                Close();
        }

        public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
        {
            if (!open) return;
            args.Handled = true;
            bool overScroll = IsOnScrollbar(args.X, args.Y);
            if (overScroll != scrollbarHover)
            {
                scrollbarHover = overScroll;
                dirty = true;
            }
            if (draggingScrollbar)
            {
                UpdateScrollbarDrag(args.Y);
                return;
            }
            int hit = HitRowAt(args.X, args.Y);
            if (hit != hoveredIndex)
            {
                hoveredIndex = hit;
                dirty = true;
            }
        }

        public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
        {
            bool consume = swallowMouseUp || open || draggingScrollbar;
            draggingScrollbar = false;
            swallowMouseUp = false;
            if (consume) args.Handled = true;
        }

        public override void OnMouseWheel(ICoreClientAPI api, MouseWheelEventArgs args)
        {
            if (!open) return;
            if (args.delta != 0 && placement.Bounds.Contains(api.Input.MouseX, api.Input.MouseY))
            {
                int step = args.delta < 0
                    ? VoxelBlockPickerLayout.WheelRows
                    : -VoxelBlockPickerLayout.WheelRows;
                SetScroll(scrollRow + step);
                hoveredIndex = HitRowAt(api.Input.MouseX, api.Input.MouseY);
                dirty = true;
            }
            args.SetHandled(true);
        }

        public override void OnKeyDown(ICoreClientAPI api, KeyEvent args)
        {
            if (!open) return;
            int total = values.Length;
            if (total == 0)
            {
                if (args.KeyCode == (int)GlKeys.Escape) { Close(); args.Handled = true; }
                return;
            }
            switch (args.KeyCode)
            {
                case (int)GlKeys.Escape:
                    Close();
                    args.Handled = true;
                    return;
                case (int)GlKeys.Tab:
                    Close();
                    return;
                case (int)GlKeys.Up:
                    hoveredIndex = hoveredIndex < 0
                        ? Math.Clamp(scrollRow + Math.Max(1, placement.VisibleRows) - 1, 0, total - 1)
                        : GameMath.Mod(hoveredIndex - 1, total);
                    break;
                case (int)GlKeys.Down:
                    hoveredIndex = hoveredIndex < 0
                        ? Math.Clamp(scrollRow, 0, total - 1)
                        : GameMath.Mod(hoveredIndex + 1, total);
                    break;
                case (int)GlKeys.PageUp:
                    hoveredIndex = Math.Max(0,
                        (hoveredIndex < 0 ? scrollRow : hoveredIndex) - Math.Max(1, placement.VisibleRows));
                    break;
                case (int)GlKeys.PageDown:
                    hoveredIndex = Math.Min(total - 1,
                        (hoveredIndex < 0 ? scrollRow : hoveredIndex) + Math.Max(1, placement.VisibleRows));
                    break;
                case (int)GlKeys.Home:
                    hoveredIndex = 0;
                    break;
                case (int)GlKeys.End:
                    hoveredIndex = total - 1;
                    break;
                case (int)GlKeys.Enter:
                case 82: // keypad enter
                case (int)GlKeys.Space:
                    if (hoveredIndex >= 0 && hoveredIndex < total)
                    {
                        args.Handled = true;
                        Select(hoveredIndex);
                    }
                    return;
                default:
                    return;
            }
            EnsureHoverVisible();
            dirty = true;
            args.Handled = true;
        }

        private void EnsurePopupTexture()
        {
            if (!dirty && popupTex != null && popupTex.TextureId != 0) return;
            dirty = false;
            int w = Math.Max(1, (int)Math.Ceiling(placement.W));
            int h = Math.Max(1, (int)Math.Ceiling(placement.H));
            using var surface = new ImageSurface(Format.ARGB32, w, h);
            using (var ctx = new Context(surface))
            {
                VoxelBlockPickerStyle.DrawPopup(ctx, w, h, names, selectedIndex,
                    hoveredIndex, scrollRow, placement.VisibleRows, placement.HasScrollbar,
                    draggingScrollbar || scrollbarHover, placement.Scale);
            }
            popupTex ??= new LoadedTexture(capi);
            capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref popupTex);
        }

        public override void RenderInteractiveElements(float deltaTime)
        {
            if (!open || placement.W <= 1 || placement.H <= 1) return;
            EnsurePopupTexture();
            if (popupTex == null || popupTex.TextureId == 0) return;
            capi.Render.Render2DTexturePremultipliedAlpha(popupTex.TextureId,
                (float)placement.X, (float)placement.Y,
                (float)placement.W, (float)placement.H, 310f,
                new Vec4f(1f, 1f, 1f, 1f));
        }

        public override void Dispose()
        {
            ReleasePopupTexture();
            onSelected = null;
            base.Dispose();
        }
    }
}
