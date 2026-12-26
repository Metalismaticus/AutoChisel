using System;
using System.Collections.Generic;
using System.IO;
using Path = System.IO.Path;
using System.Linq;
using Cairo;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    internal sealed class CatalogFilterState
    {
        public string Query = "";
        public bool OnlyFavorites;
        public bool SortDescending;
        public bool SearchFocused;
    }

    /// <summary>Shared favorites persistence and filter/sort rules for Models and Studio catalogs.</summary>
    internal static class CatalogFilters
    {
        public static HashSet<string> LoadFavorites(string path, Action<string> warn)
        {
            var set = new HashSet<string>();
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return set;
                var list = Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(path));
                if (list == null) return set;
                foreach (var name in list)
                    if (!string.IsNullOrEmpty(name)) set.Add(name);
            }
            catch (Exception e) { warn?.Invoke(e.Message); }
            return set;
        }

        public static void SaveFavorites(string path, IEnumerable<string> favorites, Action<string> warn)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var list = (favorites ?? Enumerable.Empty<string>())
                    .Where(n => !string.IsNullOrEmpty(n))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                File.WriteAllText(path, Newtonsoft.Json.JsonConvert.SerializeObject(list,
                    Newtonsoft.Json.Formatting.Indented));
            }
            catch (Exception e) { warn?.Invoke(e.Message); }
        }

        public static bool Matches(string title, string subtitle, string query)
        {
            string q = (query ?? "").Trim();
            if (q.Length == 0) return true;
            if (title != null && title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return subtitle != null && subtitle.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static List<T> FilterAndSort<T>(IEnumerable<T> source, string query, bool onlyFavorites,
            Func<T, bool> isFavorite, bool descending, Func<T, string> title, Func<T, string> subtitle = null,
            Func<T, int> priority = null)
        {
            var list = new List<T>();
            foreach (var item in source ?? Enumerable.Empty<T>())
            {
                if (onlyFavorites && (isFavorite == null || !isFavorite(item))) continue;
                if (!Matches(title?.Invoke(item), subtitle?.Invoke(item), query)) continue;
                list.Add(item);
            }
            list.Sort((a, b) =>
            {
                int pa = priority?.Invoke(a) ?? 0, pb = priority?.Invoke(b) ?? 0;
                int byP = pa.CompareTo(pb);
                if (byP != 0) return byP;
                return string.Compare(title?.Invoke(a) ?? "", title?.Invoke(b) ?? "",
                    StringComparison.OrdinalIgnoreCase);
            });
            if (descending) list.Reverse();
            if (priority != null && descending)
            {
                // Pinned rows keep priority order regardless of direction.
                list = list.OrderBy(x => priority(x) < 0 ? 0 : 1).ToList();
            }
            return list;
        }
    }

    /// <summary>Shared card-grid geometry, hit testing, drawing primitives and thin scrollbar.</summary>
    internal static class CatalogGrid
    {
        public const double CardH = 137, Gap = 7, ScrollBarW = 10, ListPad = 8, ListTop = 38, BottomPad = 10;

        public struct Metrics
        {
            public double S, GridW, CardW, CardH, Gap, RowH, ViewportH, ContentH;
            public int Rows;
        }

        public static Metrics Measure(double boundsW, int count, double s, double listPad = ListPad,
            double listTop = ListTop, double bottomPad = BottomPad, double viewportH = 0)
        {
            double gridW = Math.Max(16, boundsW - 2 * listPad * s - ScrollBarW * s);
            double gap = Gap * s, cardH = CardH * s;
            viewportH = Math.Max(1, viewportH);
            int rows = (Math.Max(0, count) + 1) / 2;
            double contentH = Math.Max(0, rows * (cardH + gap) - gap);
            return new Metrics
            {
                S = s, GridW = gridW, CardW = Math.Max(32, (gridW - gap) / 2.0),
                CardH = cardH, Gap = gap, RowH = cardH + gap,
                ViewportH = viewportH, ContentH = contentH, Rows = rows
            };
        }

        public static double ClampScroll(double scroll, double contentH, double viewportH)
            => Math.Clamp(scroll, 0, Math.Max(0, contentH - viewportH));

        public static void DrawCardChrome(Context ctx, double cardW, double cardH, double s,
            int bgR, int bgG, int bgB)
        {
            VoxelTheme.FillBox(ctx, 0, 0, cardW, cardH, bgR, bgG, bgB, 1);
            VoxelTheme.FillBox(ctx, 0, 0, cardW, Math.Min(cardH, 2 * s), 82, 104, 104, 0.35);
            VoxelTheme.FillBox(ctx, 0, cardH - Math.Min(cardH, 2 * s), cardW, Math.Min(cardH, 2 * s),
                20, 32, 34, 0.55);
        }

        public static void DrawStar(Context ctx, double cardW, double s, bool favorite)
        {
            VoxelIcons.Draw(ctx, favorite ? "starfill" : "star", cardW - 14 * s, 13 * s, 15 * s,
                favorite ? 255 : 178, favorite ? 207 : 146, favorite ? 116 : 101, favorite ? 1 : 0.9);
        }

        // Mirrors DrawStar to the bottom-left corner, same 15*s glyph size and stroke style.
        public static void DrawTrash(Context ctx, double cardW, double cardH, double s)
        {
            double size = 15 * s;
            if (size <= 0) return;
            ctx.Save();
            ctx.Translate(14 * s, cardH - 13 * s);
            double sc = size / 24.0;
            ctx.Scale(sc, sc);
            ctx.Translate(-12, -12);
            VoxelTheme.SetColor(ctx, 232, 91, 82, 0.92);
            ctx.LineWidth = 1.9;
            ctx.LineCap = LineCap.Round;
            ctx.LineJoin = LineJoin.Round;
            ctx.NewPath();
            ctx.MoveTo(3, 6); ctx.LineTo(21, 6);
            ctx.MoveTo(9, 6); ctx.LineTo(9, 3); ctx.LineTo(15, 3); ctx.LineTo(15, 6);
            ctx.MoveTo(5, 6); ctx.LineTo(6.5, 21); ctx.LineTo(17.5, 21); ctx.LineTo(19, 6);
            ctx.MoveTo(10, 10); ctx.LineTo(10.7, 17);
            ctx.MoveTo(14, 10); ctx.LineTo(13.3, 17);
            ctx.Stroke();
            ctx.Restore();
        }

        public static void DrawCenteredTop(Context ctx, string text, double cardW, double top)
        {
            var ext = ctx.TextExtents(text);
            ctx.MoveTo((cardW - ext.Width) / 2.0 - ext.XBearing, top - ext.YBearing);
            ctx.ShowText(text);
        }

        public static void DrawCardTitle(Context ctx, string title, double cardW, double s)
        {
            UiFonts.Select(ctx, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(13));
            string name = SharedUi.FitEllipsis(ctx, title ?? "", cardW - 12 * s);
            VoxelTheme.SetColor(ctx, 255, 242, 214, 1);
            DrawCenteredTop(ctx, name, cardW, 87 * s);
        }

        public static void DrawThinScrollbar(ICoreClientAPI capi, double rightEdge, double top,
            double height, double contentH, double viewportH, double scroll, double s,
            float zTrack, float zThumb, double rightMargin = 1)
        {
            if (contentH <= viewportH + 0.5 || height <= 7 * s) return;
            double barW = SharedUi.ScrollbarWidth * s;
            double bx = rightEdge - rightMargin * s - barW;
            double trackY = top + 3 * s;
            double trackH = height - 6 * s;
            double thumbH = Math.Max(24 * s, Math.Min(trackH, trackH * viewportH / contentH));
            double maxScroll = Math.Max(1, contentH - viewportH);
            double thumbY = trackY + (trackH - thumbH) * Math.Clamp(scroll / maxScroll, 0, 1);
            VoxelTheme.FillRect(capi, (float)bx, (float)trackY, (float)barW, (float)trackH,
                SharedUi.ScrollTrackArgb, zTrack);
            VoxelTheme.FillRect(capi, (float)bx, (float)thumbY, (float)barW, (float)thumbH,
                SharedUi.ScrollThumbArgb, zThumb);
        }

        public static bool HitCard(double mouseX, double mouseY, double originX, double originY,
            double width, double height, double scroll, int count, double s,
            double listPad, double listTop, out int index, out bool star, out double cardW)
            => HitCard(mouseX, mouseY, originX, originY, width, height, scroll, count, s,
                listPad, listTop, out index, out star, out _, out cardW);

        public static bool HitCard(double mouseX, double mouseY, double originX, double originY,
            double width, double height, double scroll, int count, double s,
            double listPad, double listTop, out int index, out bool star, out bool trash, out double cardW)
        {
            index = -1; star = false; trash = false;
            double gridW = Math.Max(16, width - 2 * listPad * s - ScrollBarW * s);
            var m = Measure(width, count, s, listPad, listTop, 0);
            cardW = m.CardW;
            double viewportH = Math.Max(1, height - listTop * s - BottomPad * s);
            double lx = originX + listPad * s;
            double ly = originY + listTop * s;
            double mx = mouseX - lx, my = mouseY - ly;
            if (mx < 0 || mx >= gridW || my < 0 || my >= viewportH) return false;
            double contentY = my + scroll;
            int row = (int)Math.Floor(contentY / m.RowH);
            double inRow = contentY - row * m.RowH;
            if (inRow < 0 || inRow > m.CardH) return false;
            int col = mx < m.CardW ? 0 : (mx >= m.CardW + m.Gap && mx <= m.CardW * 2 + m.Gap ? 1 : -1);
            if (col < 0) return false;
            double cx = col == 1 ? mx - (m.CardW + m.Gap) : mx;
            if (cx > m.CardW) return false;
            int idx = row * 2 + col;
            if (idx < 0 || idx >= count) return false;
            index = idx;
            star = cx >= m.CardW - 26 * s && inRow <= 28 * s;
            trash = !star && cx <= 26 * s && inRow >= m.CardH - 28 * s;
            return true;
        }
    }
}
