using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cairo;
using SkiaSharp;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    public partial class ModelBrowserDialog
    {
        internal sealed class StudioCatalogItem
        {
            public string Key;
            public string Title;
            public string Subtitle;
            public string Icon;
            public byte[] LogoPng;
            public string LogoFingerprint;
            public string ThumbnailPath;
            public byte[] ThumbnailPixels;
            public int ThumbnailW, ThumbnailH, ThumbnailVersion;
            public string Payload;
            public string SourcePath;
            public string FavoriteKey;
            public int Index;
            public bool Selected;
        }

        /// <summary>
        /// Full-size studio catalog shown in the left pane like the Models tab
        /// (same CatalogGrid card metrics and thin scrollbar). Search, favorites
        /// and sort live in the real composer controls beside it.
        /// </summary>
        internal sealed class StudioCatalogElement : GuiElement
        {
            private const double CardH = 137;
            private const double Gap = 7;
            private const int MaxCache = 24;

            private sealed class CacheEntry
            {
                public LoadedTexture Card;
                public LoadedTexture Thumb;
                public string Fingerprint;
                public long LastUsed;
            }

            private readonly ICoreClientAPI capi;
            private readonly ModelBrowserDialog owner;
            private readonly string emptyMessage;
            private readonly string scrollKey;
            private readonly string scope;
            private readonly CatalogFilterState filter;
            private readonly List<StudioCatalogItem> items;
            private readonly List<StudioCatalogItem> visible = new List<StudioCatalogItem>();
            private readonly Dictionary<string, CacheEntry> cache = new Dictionary<string, CacheEntry>();
            private LoadedTexture emptyTex;
            private double scrollPx;
            private int hoverIndex = -1;
            private int pressedIndex = -1;
            private bool pressedStar;
            private bool pressedTrash;
            private double pressScrollPx;

            public StudioCatalogElement(ICoreClientAPI capi, ModelBrowserDialog owner, ElementBounds bounds,
                List<StudioCatalogItem> items, string scrollKey, string emptyMessage) : base(capi, bounds)
            {
                this.capi = capi;
                this.owner = owner;
                this.items = items ?? new List<StudioCatalogItem>();
                this.scrollKey = scrollKey;
                this.scope = CatalogScopeFor(scrollKey);
                this.filter = owner != null ? owner.GetCatalogFilter(scope) : new CatalogFilterState();
                this.emptyMessage = emptyMessage ?? "";
                scrollPx = owner != null ? owner.GetStudioScrollOffset(scrollKey) : 0;
                RefreshFiltering(false);
                PreloadVisibleThumbnails();
            }

            internal void PreloadVisibleThumbnails()
            {
                if (owner == null || visible.Count == 0) return;
                double s = Sc;
                double w = Bounds.OuterWidth > 1 ? Bounds.OuterWidth : Bounds.fixedWidth;
                double h = Bounds.OuterHeight > 1 ? Bounds.OuterHeight : Bounds.fixedHeight;
                if (w <= 1 || h <= 1) return;
                var m = CatalogGrid.Measure(w, visible.Count, s, 0, 0, 0, Math.Max(1, h));
                double rowH = Math.Max(1, m.CardH + m.Gap);
                double scroll = CatalogGrid.ClampScroll(scrollPx, m.ContentH, Math.Max(1, h));
                int firstRow = Math.Max(0, (int)Math.Floor(scroll / rowH));
                int lastRow = Math.Min((visible.Count + 1) / 2 - 1, (int)Math.Floor((scroll + h) / rowH));
                for (int row = firstRow; row <= lastRow; row++)
                {
                    for (int col = 0; col < 2; col++)
                    {
                        int idx = row * 2 + col;
                        if (idx >= visible.Count) break;
                        owner.EnsureCatalogThumbnail(visible[idx]);
                    }
                }
            }

            internal static string CatalogScopeFor(string key)
            {
                if (key == "vox-catalog") return "voxstudio";
                if (key == "pixel-catalog") return "pixelart";
                if (key == "import-catalog") return "import";
                return "generators";
            }

            private double Sc => GuiElement.scaled(1);
            private double ViewportH => Math.Max(1, Bounds.OuterHeight);
            private double CardWidth() => CatalogGrid.Measure(Bounds.OuterWidth, visible.Count, Sc,
                0, 0, 0, Math.Max(1, Bounds.OuterHeight)).CardW;
            private double ContentHeight() => CatalogGrid.Measure(Bounds.OuterWidth, visible.Count, Sc,
                0, 0, 0, Math.Max(1, Bounds.OuterHeight)).ContentH;

            private void ClampScroll()
            {
                scrollPx = CatalogGrid.ClampScroll(scrollPx, ContentHeight(), ViewportH);
                if (owner != null) owner.SetStudioScrollOffset(scrollKey, scrollPx);
            }

            private string FavoriteKeyOf(StudioCatalogItem it) =>
                !string.IsNullOrEmpty(it.FavoriteKey) ? it.FavoriteKey
                : (!string.IsNullOrEmpty(it.SourcePath) ? it.SourcePath : it.Key);

            public bool IsFavorite(StudioCatalogItem it) =>
                owner != null && owner.IsStudioFavorite(scope, FavoriteKeyOf(it));

            public bool SearchFocused => false;
            public void ClearSearchFocus() { }
            public void HandleSearchKeyDown(ICoreClientAPI api, KeyEvent args) { }
            public void HandleSearchKeyPress(ICoreClientAPI api, KeyEvent args) { }
            public int VisibleCount => visible.Count;
            public int TotalCount => items.Count;

            public void RefreshFiltering(bool rebuildPanel = true)
            {
                visible.Clear();
                if (filter == null)
                    visible.AddRange(items);
                else
                    visible.AddRange(CatalogFilters.FilterAndSort(items, filter.Query, filter.OnlyFavorites,
                        IsFavorite, filter.SortDescending, it => it.Title, it => it.Subtitle,
                        it => it.Payload == "gen-more" ? -1 : 0));
                ClampScroll();
                if (rebuildPanel) DisposeEmpty();
            }

            public void ScrollBy(double deltaPx)
            {
                scrollPx += deltaPx;
                ClampScroll();
            }

            public void ScrollByWheel(double wheelDelta)
            {
                ScrollBy(-Math.Sign(wheelDelta) * 60 * Sc);
            }

            public void ResetScroll()
            {
                scrollPx = 0;
                ClampScroll();
            }

            public bool IsMouseOver() => Bounds.PointInside(capi.Input.MouseX, capi.Input.MouseY);

            public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
            {
                Bounds.CalcWorldBounds();
                ClampScroll();
            }

            private string Fingerprint(StudioCatalogItem it)
            {
                string extra = "";
                if (!string.IsNullOrEmpty(it.ThumbnailPath))
                {
                    try
                    {
                        var fi = new FileInfo(it.ThumbnailPath);
                        if (fi.Exists) extra = fi.Length + ":" + fi.LastWriteTimeUtc.Ticks;
                    }
                    catch { }
                }
                if (it.ThumbnailPixels != null)
                    extra += "|px:" + it.ThumbnailW + "x" + it.ThumbnailH + ":" + it.ThumbnailVersion;
                return (it.Title ?? "") + "|" + (it.Subtitle ?? "") + "|" + (it.Icon ?? "") + "|" +
                    (StudioLogos.KeyFor(it) ?? "") + "|" + (it.LogoFingerprint ?? "") + "|" +
                    (it.ThumbnailPath ?? "") + "|" + (it.Selected ? "1" : "0") + "|" +
                    (IsFavorite(it) ? "fav" : "no") + "|" + extra;
            }

            private void Invalidate(string key)
            {
                if (!cache.TryGetValue(key, out var e)) return;
                try { e.Card?.Dispose(); e.Thumb?.Dispose(); } catch { }
                cache.Remove(key);
            }

            private void DisposeEmpty()
            {
                try { emptyTex?.Dispose(); } catch { }
                emptyTex = null;
            }

            public void DisposeCache()
            {
                foreach (var e in cache.Values)
                {
                    try { e.Card?.Dispose(); e.Thumb?.Dispose(); } catch { }
                }
                cache.Clear();
                DisposeEmpty();
            }

            public override void Dispose()
            {
                DisposeCache();
                base.Dispose();
            }

            /// <summary>Fitted thumbnail from RGBA pixels or an image path, letterboxed on the panel colour.</summary>
            internal static LoadedTexture BuildThumbTexture(ICoreClientAPI capi, string path,
                byte[] px, int sw, int sh, int maxW, int maxH, double s, double inset = 0)
            {
                try
                {
                    int tw = Math.Max(1, (int)Math.Ceiling(maxW * s));
                    int th = Math.Max(1, (int)Math.Ceiling(maxH * s));
                    byte[] pixels = new byte[tw * th * 4];
                    const int bgR = 30, bgG = 44, bgB = 47;
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        pixels[i] = bgB;
                        pixels[i + 1] = bgG;
                        pixels[i + 2] = bgR;
                        pixels[i + 3] = 255;
                    }
                    if (px != null && sw > 0 && sh > 0 && px.Length >= sw * sh * 4)
                    {
                        double scale = Math.Min((tw - inset * s) / (double)sw, (th - inset * s) / (double)sh);
                        int dw = Math.Max(1, (int)Math.Round(sw * scale));
                        int dh = Math.Max(1, (int)Math.Round(sh * scale));
                        int ox = (tw - dw) / 2, oy = (th - dh) / 2;
                        for (int y = 0; y < dh; y++)
                        {
                            int sy = Math.Clamp((int)((y + 0.5) * sh / dh), 0, sh - 1);
                            for (int x = 0; x < dw; x++)
                            {
                                int sx = Math.Clamp((int)((x + 0.5) * sw / dw), 0, sw - 1);
                                int si = (sy * sw + sx) * 4;
                                int b = px[si], g = px[si + 1], r = px[si + 2], a = px[si + 3];
                                int rr = (r * a + bgR * (255 - a)) / 255;
                                int gg = (g * a + bgG * (255 - a)) / 255;
                                int bb = (b * a + bgB * (255 - a)) / 255;
                                int o = ((oy + y) * tw + (ox + x)) * 4;
                                pixels[o] = (byte)bb;
                                pixels[o + 1] = (byte)gg;
                                pixels[o + 2] = (byte)rr;
                                pixels[o + 3] = 255;
                            }
                        }
                    }
                    else if (!string.IsNullOrEmpty(path))
                    {
                        if (!ModelBrowserDialog.TryReadVoxPixImageBitmap(path, out SKBitmap bmp, out _) || bmp == null)
                            return null;
                        using (bmp)
                        {
                            double scale = Math.Min(tw / (double)bmp.Width, th / (double)bmp.Height);
                            int dw = Math.Max(1, (int)Math.Round(bmp.Width * scale));
                            int dh = Math.Max(1, (int)Math.Round(bmp.Height * scale));
                            int ox = (tw - dw) / 2, oy = (th - dh) / 2;
                            for (int y = 0; y < dh; y++)
                            {
                                int sy = Math.Clamp((int)((y + 0.5) * bmp.Height / dh), 0, bmp.Height - 1);
                                for (int x = 0; x < dw; x++)
                                {
                                    int sx = Math.Clamp((int)((x + 0.5) * bmp.Width / dw), 0, bmp.Width - 1);
                                    var c = bmp.GetPixel(sx, sy);
                                    int a = c.Alpha;
                                    int rr = (c.Red * a + bgR * (255 - a)) / 255;
                                    int gg = (c.Green * a + bgG * (255 - a)) / 255;
                                    int bb = (c.Blue * a + bgB * (255 - a)) / 255;
                                    int o = ((oy + y) * tw + (ox + x)) * 4;
                                    pixels[o] = (byte)bb;
                                    pixels[o + 1] = (byte)gg;
                                    pixels[o + 2] = (byte)rr;
                                    pixels[o + 3] = 255;
                                }
                            }
                        }
                    }
                    else return null;
                    using var surface = new ImageSurface(pixels, Format.ARGB32, tw, th, tw * 4);
                    var tex = new LoadedTexture(capi);
                    capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref tex);
                    return tex;
                }
                catch { return null; }
            }

            private CacheEntry EnsureEntry(StudioCatalogItem item, int cw, int ch)
            {
                owner?.EnsureCatalogThumbnail(item);
                string fp = Fingerprint(item) + "|" + cw + "x" + ch;
                if (cache.TryGetValue(item.Key, out var e) && e.Fingerprint == fp && e.Card != null)
                {
                    e.LastUsed = capi.ElapsedMilliseconds;
                    return e;
                }
                Invalidate(item.Key);
                e = new CacheEntry { Fingerprint = fp, LastUsed = capi.ElapsedMilliseconds };
                double s = Sc;
                if (item.ThumbnailPixels != null)
                    e.Thumb = BuildThumbTexture(capi, null, item.ThumbnailPixels, item.ThumbnailW,
                        item.ThumbnailH, 79, 77, s, 6);
                else if (!string.IsNullOrEmpty(item.ThumbnailPath))
                    e.Thumb = BuildThumbTexture(capi, item.ThumbnailPath, null, 0, 0, 79, 77, s);
                using (var surface = new ImageSurface(Format.ARGB32, cw, ch))
                using (var ctx = new Context(surface))
                {
                    ComposeCard(ctx, cw, ch, s, item, item.Selected, IsFavorite(item), e.Thumb != null,
                        StudioLogos.SourcePath(capi), CanTrash(item));
                    e.Card = new LoadedTexture(capi);
                    capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref e.Card);
                }
                cache[item.Key] = e;
                return e;
            }

            /// <summary>Draws card chrome, logo/icon, title, subtitle and star; cached as one texture.</summary>
            internal static void ComposeCard(Context ctx, double cardW, double cardH, double s,
                StudioCatalogItem item, bool selected, bool favorite, bool hasThumb, string modSourcePath,
                bool showTrash = false)
            {
                CatalogGrid.DrawCardChrome(ctx, cardW, cardH, s,
                    selected ? 49 : 44, selected ? 68 : 61, selected ? 71 : 64);
                if (!hasThumb)
                {
                    double inset = 2 * s;
                    if (!StudioLogos.DrawItem(ctx, item, modSourcePath,
                            (cardW - 79 * s) / 2.0 + inset, 8 * s + inset,
                            79 * s - 2 * inset, 77 * s - 2 * inset))
                    {
                        string icon = string.IsNullOrEmpty(item.Icon) ? "cube" : item.Icon;
                        VoxelIcons.Draw(ctx, icon, cardW / 2.0, 8 * s + 38 * s, 38 * s, 139, 228, 197, 0.96);
                    }
                }
                CatalogGrid.DrawCardTitle(ctx, item.Title, cardW, s);
                UiFonts.SelectMono(ctx);
                ctx.SetFontSize(GuiElement.scaled(11));
                string sub = SharedUi.FitEllipsis(ctx, item.Subtitle ?? "", cardW - 10 * s);
                VoxelTheme.SetColor(ctx, 178, 200, 192, 0.95);
                CatalogGrid.DrawCenteredTop(ctx, sub, cardW, 107 * s);
                CatalogGrid.DrawStar(ctx, cardW, s, favorite);
                if (showTrash) CatalogGrid.DrawTrash(ctx, cardW, cardH, s);
            }

            private bool CanTrash(StudioCatalogItem item) =>
                item != null &&
                ((scope == "generators" && item.Payload == "generator") ||
                 (scope == "pixelart" && item.Payload == "pixel") ||
                 (scope == "import" && item.Payload == "import"));

            private void PruneCache(HashSet<string> active)
            {
                if (cache.Count <= MaxCache) return;
                foreach (var k in cache.OrderBy(kv => kv.Value.LastUsed).Select(kv => kv.Key).ToList())
                {
                    if (cache.Count <= MaxCache) break;
                    if (active.Contains(k)) continue;
                    Invalidate(k);
                }
            }

            private bool HitCard(double mouseX, double mouseY, out int itemIndex, out bool star)
                => HitCard(mouseX, mouseY, out itemIndex, out star, out _);

            private bool HitCard(double mouseX, double mouseY, out int itemIndex, out bool star, out bool trash)
            {
                itemIndex = -1; star = false; trash = false;
                if (!CatalogGrid.HitCard(mouseX, mouseY, Bounds.renderX, Bounds.renderY,
                    Bounds.OuterWidth, Bounds.OuterHeight, scrollPx, visible.Count, Sc, 0, 0,
                    out int idx, out star, out trash, out _) || idx < 0 || idx >= visible.Count)
                    return false;
                itemIndex = idx;
                if (trash && !CanTrash(visible[idx])) trash = false;
                return true;
            }

            public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
            {
                hoverIndex = HitCard(api.Input.MouseX, api.Input.MouseY, out int idx, out _) ? idx : -1;
            }

            public override void OnMouseDownOnElement(ICoreClientAPI api, MouseEvent args)
            {
                if (args.Button == 0 && HitCard(args.X, args.Y, out int idx, out bool star, out bool trash))
                {
                    pressedIndex = idx;
                    pressedStar = star;
                    pressedTrash = trash;
                    pressScrollPx = scrollPx;
                }
                else
                {
                    pressedIndex = -1;
                    pressedStar = false;
                    pressedTrash = false;
                }
                if (Bounds.PointInside(args.X, args.Y)) args.Handled = true;
            }

            public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
            {
                if (args.Button == 0 && pressedIndex >= 0 &&
                    HitCard(args.X, args.Y, out int idx, out bool star, out bool trash) && idx == pressedIndex &&
                    star == pressedStar && trash == pressedTrash && Math.Abs(scrollPx - pressScrollPx) < 0.5)
                {
                    var item = visible[idx];
                    pressedIndex = -1;
                    pressedStar = false;
                    pressedTrash = false;
                    if (trash) owner?.RequestRemoveStudioItem(item);
                    else if (star) owner?.ToggleStudioFavorite(scope, FavoriteKeyOf(item));
                    else owner?.PickStudioCatalogItem(item);
                    args.Handled = true;
                    return;
                }
                pressedIndex = -1;
                pressedStar = false;
                pressedTrash = false;
                base.OnMouseUp(api, args);
            }

            private LoadedTexture EnsureEmpty(int w, int h)
            {
                if (emptyTex != null) return emptyTex;
                try
                {
                    using var surface = new ImageSurface(Format.ARGB32, w, h);
                    using (var ctx = new Context(surface))
                    {
                        string text = items.Count == 0 && !string.IsNullOrEmpty(emptyMessage)
                            ? emptyMessage
                            : Lang.T("No models match your search");
                        UiFonts.Select(ctx, FontWeight.Normal);
                        ctx.SetFontSize(GuiElement.scaled(13));
                        VoxelTheme.SetColor(ctx, 206, 222, 176, 0.9);
                        var ext = ctx.TextExtents(text);
                        ctx.MoveTo((w - ext.Width) / 2.0 - ext.XBearing, Math.Max(20, h / 2.0 - ext.Height) - ext.YBearing);
                        ctx.ShowText(text);
                    }
                    surface.Flush();
                    emptyTex = new LoadedTexture(capi);
                    capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref emptyTex);
                }
                catch { }
                return emptyTex;
            }

            public override void RenderInteractiveElements(float deltaTime)
            {
                ClampScroll();
                double s = Sc;
                double rx = Bounds.renderX, ry = Bounds.renderY, w = Bounds.OuterWidth, h = Bounds.OuterHeight;
                if (w <= 1 || h <= 1) return;
                if (visible.Count == 0)
                {
                    var et = EnsureEmpty(Math.Max(1, (int)Math.Ceiling(w)), Math.Max(1, (int)Math.Ceiling(h)));
                    if (et != null && et.TextureId != 0)
                        capi.Render.Render2DTexturePremultipliedAlpha(et.TextureId, (float)rx, (float)ry, (float)w, (float)h, 50f);
                    return;
                }
                double cardW = CardWidth(), cardH = CardH * s, gap = Gap * s, rowH = cardH + gap;
                int cw = Math.Max(1, (int)Math.Ceiling(cardW));
                int ch = Math.Max(1, (int)Math.Ceiling(cardH));

                capi.Render.GlScissor((int)rx, (int)(capi.Render.FrameHeight - ry - h), (int)Math.Ceiling(w), (int)Math.Ceiling(h));
                capi.Render.GlScissorFlag(true);
                var active = new HashSet<string>();
                int firstRow = Math.Max(0, (int)Math.Floor(scrollPx / rowH));
                int lastRow = Math.Min((visible.Count + 1) / 2 - 1, (int)Math.Floor((scrollPx + h) / rowH));
                for (int row = firstRow; row <= lastRow; row++)
                {
                    for (int col = 0; col < 2; col++)
                    {
                        int listIdx = row * 2 + col;
                        if (listIdx >= visible.Count) break;
                        var item = visible[listIdx];
                        active.Add(item.Key);
                        var e = EnsureEntry(item, cw, ch);
                        if (e.Card == null || e.Card.TextureId == 0) continue;
                        double x = rx + col * (cardW + gap);
                        double y = ry - scrollPx + row * rowH;
                        bool hover = hoverIndex == listIdx;
                        bool pressed = pressedIndex == listIdx;
                        float b = pressed ? 1.08f : (hover ? 1.12f : 1f);
                        capi.Render.Render2DTexturePremultipliedAlpha(e.Card.TextureId,
                            (float)x, (float)y, (float)cardW, (float)cardH, 50f, new Vec4f(b, b, b, 1f));
                        if (e.Thumb != null && e.Thumb.TextureId != 0)
                        {
                            double tw = 79 * s, th = 77 * s;
                            capi.Render.Render2DTexturePremultipliedAlpha(e.Thumb.TextureId,
                                (float)(x + (cardW - tw) / 2.0), (float)(y + 8 * s), (float)tw, (float)th, 50.5f);
                        }
                        if (item.Selected)
                        {
                            int bc = VoxelTheme.Argb(119, 211, 178, 255);
                            float bw = (float)(2 * s);
                            VoxelTheme.FillRect(capi, (float)x, (float)y, (float)cardW, bw, bc, 51f);
                            VoxelTheme.FillRect(capi, (float)x, (float)(y + cardH - bw), (float)cardW, bw, bc, 51f);
                            VoxelTheme.FillRect(capi, (float)x, (float)y, bw, (float)cardH, bc, 51f);
                            VoxelTheme.FillRect(capi, (float)(x + cardW - bw), (float)y, bw, (float)cardH, bc, 51f);
                        }
                    }
                }
                capi.Render.GlScissorFlag(false);
                CatalogGrid.DrawThinScrollbar(capi, rx + w, ry, h, ContentHeight(), h, scrollPx, s, 52f, 53f, 1);
                PruneCache(active);
            }
        }

        /// <summary>
        /// Vertical thumbnail strip shown beside the settings once a studio
        /// catalog item is selected. Top button returns to the full-size catalog.
        /// </summary>
        internal sealed class StudioRailElement : GuiElement
        {
            public const double AllH = 52, RowH = 54, Gap = 6, Pad = 8;
            private const int MaxCache = 40;

            private sealed class ThumbEntry
            {
                public LoadedTexture Tex;
                public string Fingerprint;
                public long LastUsed;
            }

            private readonly ICoreClientAPI capi;
            private readonly ModelBrowserDialog owner;
            private readonly List<StudioCatalogItem> items;
            private readonly string scrollKey;
            private readonly Dictionary<string, ThumbEntry> cache = new Dictionary<string, ThumbEntry>();
            private LoadedTexture panelTex;
            private double scrollPx;
            private int hoverIndex = -1;
            private int pressedIndex = -1;
            private double pressScrollPx;

            public StudioRailElement(ICoreClientAPI capi, ModelBrowserDialog owner, ElementBounds bounds,
                List<StudioCatalogItem> items, string scrollKey) : base(capi, bounds)
            {
                this.capi = capi;
                this.owner = owner;
                this.items = items ?? new List<StudioCatalogItem>();
                this.scrollKey = scrollKey;
                scrollPx = owner != null ? owner.GetStudioScrollOffset(scrollKey + "-rail") : 0;
            }

            private double Sc => GuiElement.scaled(1);
            private double ViewportH => Math.Max(1, Bounds.OuterHeight - AllH * Sc);
            private double ContentH => items.Count == 0 ? 0 : items.Count * (RowH + Gap) * Sc + Pad * Sc;
            private double RowX => Bounds.renderX + 8 * Sc;
            private double RowY(int i) => Bounds.renderY + AllH * Sc + Pad * Sc + i * (RowH + Gap) * Sc - scrollPx;
            private double RowW => Bounds.OuterWidth - 20 * Sc;
            private double ThumbSize => Math.Min(42 * Sc, RowW);

            private void ClampScroll()
            {
                scrollPx = Math.Max(0, Math.Min(Math.Max(0, ContentH - ViewportH), scrollPx));
                owner?.SetStudioScrollOffset(scrollKey + "-rail", scrollPx);
            }

            public void ScrollByWheel(double wheelDelta)
            {
                scrollPx += -Math.Sign(wheelDelta) * 60 * Sc;
                ClampScroll();
            }

            public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
            {
                Bounds.CalcWorldBounds();
                BuildPanel();
                ClampScroll();
            }

            private void BuildPanel()
            {
                try { panelTex?.Dispose(); } catch { }
                panelTex = null;
                int pw = Math.Max(1, (int)Math.Ceiling(Bounds.OuterWidth));
                int ph = Math.Max(1, (int)Math.Ceiling(Bounds.OuterHeight));
                using var surface = new ImageSurface(Format.ARGB32, pw, ph);
                using var ctx = new Context(surface);
                VoxelTheme.DrawInset(ctx, 0, 0, pw, ph);
                double s = Sc;
                // "All" button block at the top of the rail.
                double bx = 8 * s, by = 8 * s, bw = pw - 16 * s, bh = (AllH - 14) * s;
                VoxelTheme.FillBox(ctx, bx, by, bw, bh, 26, 40, 43, 1);
                ctx.SetSourceRGBA(119 / 255.0, 211 / 255.0, 178 / 255.0, 0.9);
                ctx.LineWidth = Math.Max(1, s);
                ctx.Rectangle(bx + s, by + s, bw - 2 * s, bh - 2 * s);
                ctx.Stroke();
                // four-tile catalog icon
                double ic = Math.Min(bw * 0.42, bh * 0.42);
                double ix = bx + (bw - ic) / 2.0, iy = by + 4 * s;
                double cell = Math.Max(1, ic / 2.0 - 1.5 * s);
                for (int r = 0; r < 2; r++)
                    for (int c = 0; c < 2; c++)
                        VoxelTheme.FillBox(ctx, ix + c * (cell + 3 * s), iy + r * (cell + 3 * s),
                            cell, cell, 139, 228, 197, 0.95);
                UiFonts.Select(ctx, FontWeight.Bold);
                ctx.SetFontSize(GuiElement.scaled(10));
                string label = Lang.T("All");
                var ext = ctx.TextExtents(label);
                VoxelTheme.SetColor(ctx, 220, 232, 225, 0.95);
                ctx.MoveTo(bx + (bw - ext.Width) / 2.0 - ext.XBearing, by + bh - 4 * s - ext.Height - ext.YBearing);
                ctx.ShowText(label);
                surface.Flush();
                panelTex = new LoadedTexture(capi);
                capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref panelTex);
            }

            private string Fingerprint(StudioCatalogItem it)
            {
                string extra = "";
                if (!string.IsNullOrEmpty(it.ThumbnailPath))
                {
                    try
                    {
                        var fi = new FileInfo(it.ThumbnailPath);
                        if (fi.Exists) extra = fi.Length + ":" + fi.LastWriteTimeUtc.Ticks;
                    }
                    catch { }
                }
                if (it.ThumbnailPixels != null)
                    extra += "|px:" + it.ThumbnailW + "x" + it.ThumbnailH + ":" + it.ThumbnailVersion;
                return (it.Icon ?? "") + "|" + (StudioLogos.KeyFor(it) ?? "") + "|" +
                    (it.LogoFingerprint ?? "") + "|" +
                    (it.ThumbnailPath ?? "") + "|" + (it.Selected ? "1" : "0") + "|" + extra;
            }

            private void Invalidate(string key)
            {
                if (!cache.TryGetValue(key, out var e)) return;
                try { e.Tex?.Dispose(); } catch { }
                cache.Remove(key);
            }

            public void DisposeCache()
            {
                foreach (var e in cache.Values)
                {
                    try { e.Tex?.Dispose(); } catch { }
                }
                cache.Clear();
                try { panelTex?.Dispose(); } catch { }
                panelTex = null;
            }

            public override void Dispose()
            {
                DisposeCache();
                base.Dispose();
            }

            private void PruneCache(HashSet<string> active)
            {
                if (cache.Count <= MaxCache) return;
                foreach (var k in cache.OrderBy(kv => kv.Value.LastUsed).Select(kv => kv.Key).ToList())
                {
                    if (cache.Count <= MaxCache) break;
                    if (active.Contains(k)) continue;
                    Invalidate(k);
                }
            }

            private int HitIndex(double mx, double my)
            {
                if (mx < RowX || mx >= RowX + RowW || my < Bounds.renderY + AllH * Sc) return -1;
                int idx = (int)Math.Floor((my - (Bounds.renderY + AllH * Sc + Pad * Sc) + scrollPx) / ((RowH + Gap) * Sc));
                if (idx < 0 || idx >= items.Count) return -1;
                double top = RowY(idx);
                if (my < top || my >= top + RowH * Sc) return -1;
                return idx;
            }

            private bool HitAll(double mx, double my) =>
                mx >= Bounds.renderX && mx < Bounds.renderX + Bounds.OuterWidth &&
                my >= Bounds.renderY && my < Bounds.renderY + AllH * Sc;

            public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
            {
                hoverIndex = HitIndex(api.Input.MouseX, api.Input.MouseY);
            }

            public override void OnMouseDownOnElement(ICoreClientAPI api, MouseEvent args)
            {
                pressedIndex = -1;
                if (args.Button == 0)
                {
                    int idx = HitIndex(args.X, args.Y);
                    if (idx >= 0)
                    {
                        pressedIndex = idx;
                        pressScrollPx = scrollPx;
                    }
                }
                if (Bounds.PointInside(args.X, args.Y)) args.Handled = true;
            }

            public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
            {
                if (args.Button != 0) return;
                if (HitAll(args.X, args.Y))
                {
                    pressedIndex = -1;
                    owner?.ShowStudioCatalogAll();
                    args.Handled = true;
                    return;
                }
                if (pressedIndex < 0) return;
                int pressed = pressedIndex;
                pressedIndex = -1;
                int idx = HitIndex(args.X, args.Y);
                if (idx == pressed && Math.Abs(scrollPx - pressScrollPx) < 0.5 && idx >= 0 && idx < items.Count)
                {
                    owner?.PickStudioCatalogItem(items[idx]);
                    args.Handled = true;
                }
            }

            public override void OnMouseWheel(ICoreClientAPI api, MouseWheelEventArgs args)
            {
                if (args.IsHandled) return;
                if (!Bounds.PointInside(api.Input.MouseX, api.Input.MouseY)) return;
                ScrollByWheel(args.delta);
                args.SetHandled(true);
            }

            public string TooltipAt(double mx, double my)
            {
                if (HitAll(mx, my)) return Lang.T("All");
                int idx = HitIndex(mx, my);
                return idx >= 0 && idx < items.Count ? items[idx].Title : null;
            }

            private ThumbEntry EnsureThumb(StudioCatalogItem it)
            {
                owner?.EnsureCatalogThumbnail(it);
                string fp = Fingerprint(it);
                if (cache.TryGetValue(it.Key, out var e) && e.Fingerprint == fp && e.Tex != null)
                {
                    e.LastUsed = capi.ElapsedMilliseconds;
                    return e;
                }
                Invalidate(it.Key);
                e = new ThumbEntry { Fingerprint = fp, LastUsed = capi.ElapsedMilliseconds };
                if (it.ThumbnailPixels != null)
                    e.Tex = StudioCatalogElement.BuildThumbTexture(capi, null, it.ThumbnailPixels,
                        it.ThumbnailW, it.ThumbnailH, 42, 42, Sc, 4);
                if (e.Tex == null && !string.IsNullOrEmpty(it.ThumbnailPath))
                    e.Tex = StudioCatalogElement.BuildThumbTexture(capi, it.ThumbnailPath, null, 0, 0, 42, 42, Sc);
                if (e.Tex == null)
                {
                    try
                    {
                        int tw = Math.Max(1, (int)Math.Ceiling(ThumbSize));
                        using var surface = new ImageSurface(Format.ARGB32, tw, tw);
                        using (var ctx = new Context(surface))
                            ComposeRailThumb(ctx, tw, Sc, it, StudioLogos.SourcePath(capi));
                        surface.Flush();
                        e.Tex = new LoadedTexture(capi);
                        capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref e.Tex);
                    }
                    catch { }
                }
                cache[it.Key] = e;
                return e;
            }

            /// <summary>Rail fallback square: bundled or package logo, otherwise the item icon.</summary>
            internal static void ComposeRailThumb(Context ctx, int tw, double s, StudioCatalogItem it,
                string modSourcePath)
            {
                VoxelTheme.FillBox(ctx, 0, 0, tw, tw, 30, 44, 47, 1);
                double inset = 2 * s;
                if (!StudioLogos.DrawItem(ctx, it, modSourcePath, inset, inset, tw - 2 * inset, tw - 2 * inset))
                {
                    string icon = string.IsNullOrEmpty(it.Icon) ? "cube" : it.Icon;
                    VoxelIcons.Draw(ctx, icon, tw / 2.0, tw / 2.0, tw * 0.6, 139, 228, 197, 0.95);
                }
            }

            public override void RenderInteractiveElements(float deltaTime)
            {
                ClampScroll();
                double s = Sc;
                double rx = Bounds.renderX, ry = Bounds.renderY, w = Bounds.OuterWidth, h = Bounds.OuterHeight;
                if (w <= 1 || h <= 1) return;
                if (panelTex != null && panelTex.TextureId != 0)
                    capi.Render.Render2DTexturePremultipliedAlpha(panelTex.TextureId, (float)rx, (float)ry, (float)w, (float)h, 50.4f);

                double listTop = ry + AllH * s, listH = h - AllH * s;
                double thumb = ThumbSize;
                capi.Render.GlScissor((int)rx, (int)(capi.Render.FrameHeight - ry - h), (int)Math.Ceiling(w), (int)Math.Ceiling(h));
                capi.Render.GlScissorFlag(true);
                var active = new HashSet<string>();
                for (int i = 0; i < items.Count; i++)
                {
                    double top = RowY(i);
                    if (top + RowH * s < listTop || top > ry + h) continue;
                    var it = items[i];
                    active.Add(it.Key);
                    var te = EnsureThumb(it);
                    double x = RowX, txx = RowX + 2 * s, ty = top + ((RowH - 42) * s) / 2.0;
                    if (hoverIndex == i || pressedIndex == i)
                        VoxelTheme.FillRect(capi, (float)x, (float)(top + 2 * s), (float)RowW, (float)((RowH - 4) * s),
                            VoxelTheme.Argb(36, 53, 57, pressedIndex == i ? 235 : 180), 50.6f);
                    if (te.Tex != null && te.Tex.TextureId != 0)
                        capi.Render.Render2DTexturePremultipliedAlpha(te.Tex.TextureId,
                            (float)txx, (float)ty, (float)thumb, (float)thumb, 50.7f);
                    if (it.Selected)
                    {
                        int bc = VoxelTheme.Argb(119, 211, 178, 255);
                        float bw = (float)(2 * s);
                        VoxelTheme.FillRect(capi, (float)txx, (float)ty, (float)thumb, bw, bc, 51f);
                        VoxelTheme.FillRect(capi, (float)txx, (float)(ty + thumb - bw), (float)thumb, bw, bc, 51f);
                        VoxelTheme.FillRect(capi, (float)txx, (float)ty, bw, (float)thumb, bc, 51f);
                        VoxelTheme.FillRect(capi, (float)(txx + thumb - bw), (float)ty, bw, (float)thumb, bc, 51f);
                    }
                }
                capi.Render.GlScissorFlag(false);
                CatalogGrid.DrawThinScrollbar(capi, rx + w, listTop, listH, ContentH, listH, scrollPx, s, 52f, 53f, 0);
                PruneCache(active);
            }
        }
    }
}
