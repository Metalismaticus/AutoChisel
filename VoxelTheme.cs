using System;
using System.Collections.Generic;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    public enum VoxelButtonStyle
    {
        Normal,
        Primary,
        Tool
    }

    /// <summary>
    /// Voxel theme primitives taken from the supplied HTML mock-up: palette,
    /// stepped corners, inset panels, stage grid, buttons with 120 ms states.
    /// Effects are bounded arrays; they never scale with model voxel count.
    /// </summary>
    public static class VoxelTheme
    {
        public const int ChromeDurationMs = 240;
        public const int RevealDurationMs = 350;
        public const int ButtonDurationMs = 120;
        public const double LogoSize = 28;

        private static readonly Dictionary<ICoreClientAPI, LoadedTexture> logoCache =
            new Dictionary<ICoreClientAPI, LoadedTexture>();
        private static readonly Dictionary<ICoreClientAPI, int> whiteTexCache =
            new Dictionary<ICoreClientAPI, int>();

        public static void SetColor(Context ctx, int r, int g, int b, double a = 1.0)
        {
            ctx.SetSourceRGBA(r / 255.0, g / 255.0, b / 255.0, a);
        }

        public static void FillBox(Context ctx, double x, double y, double w, double h,
            int r, int g, int b, double alpha = 1.0)
        {
            if (w <= 0 || h <= 0) return;
            SetColor(ctx, r, g, b, alpha);
            ctx.Rectangle(x, y, w, h);
            ctx.Fill();
        }

        public static void DrawVoxelPanel(Context ctx, ElementBounds b, bool primary = false,
            bool on = false, bool disabled = false, double alpha = 1.0, bool shadow = true)
        {
            DrawVoxelPanel(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight, primary, on, disabled, alpha, shadow);
        }

        public static void DrawVoxelPanel(Context ctx, double x, double y, double w, double h,
            bool primary = false, bool on = false, bool disabled = false, double alpha = 1.0, bool shadow = true)
        {
            if (w <= 0 || h <= 0) return;
            double s = GuiElement.scaled(1);
            double border = Math.Max(1, 2 * s);
            if (shadow)
            {
                if (primary)
                    FillBox(ctx, x, y + 2 * s, w, h, 16, 33, 35, alpha);
                else
                {
                    FillBox(ctx, x, y + 2 * s, w, h, 16, 25, 28, 0.9 * alpha);
                    FillBox(ctx, x + 2 * s, y + 5 * s, w - 4 * s, h, 0, 0, 0, 0.18 * alpha);
                }
            }

            int r, g, bl;
            if (disabled) { r = 54; g = 68; bl = 71; }
            else if (primary) { r = 216; g = 144; bl = 72; }
            else if (on) { r = 40; g = 84; bl = 79; }
            else { r = 56; g = 75; bl = 79; }
            if (disabled) alpha *= 0.65;

            FillBox(ctx, x, y, w, h, 18, 30, 33, alpha);
            FillBox(ctx, x + border, y + border, w - 2 * border, h - 2 * border, r, g, bl, alpha);

            if (primary)
            {
                FillBox(ctx, x + border, y + border, w - 2 * border, Math.Min(h - 2 * border, 3 * s), 255, 209, 151, alpha);
                double bh = Math.Min(h - 2 * border, 5 * s);
                FillBox(ctx, x + border, y + h - border - bh, w - 2 * border, bh, 148, 86, 37, alpha);
                if (on || disabled)
                    FillBox(ctx, x + border, y + border, w - 2 * border, h - 2 * border, 0, 0, 0, disabled ? 0.25 * alpha : 0.12 * alpha);
            }
            else if (on)
            {
                // Raised active key: mint-tinted fill and border, light top edge,
                // #142c2b bottom inset. No dark top strip (that reads as sunken).
                FillBox(ctx, x + border, y + border, w - 2 * border, Math.Min(h - 2 * border, 3 * s), 139, 228, 197, 0.2 * alpha);
                double bh = Math.Min(h - 2 * border, 4 * s);
                FillBox(ctx, x + border, y + h - border - bh, w - 2 * border, bh, 20, 44, 43, alpha);
            }
            else
            {
                FillBox(ctx, x + border, y + border, w - 2 * border, Math.Min(h - 2 * border, 3 * s), 255, 255, 255, 0.12 * alpha);
                double bh = Math.Min(h - 2 * border, 4 * s);
                FillBox(ctx, x + border, y + h - border - bh, w - 2 * border, bh, 0, 0, 0, Math.Min(1, 0.2 + (disabled ? 0.2 : 0)) * alpha);
            }

            // Border (#121e21 / #77d3b2 for the toggled state).
            int br = on ? 119 : 18;
            int bg = on ? 211 : 30;
            int bb = on ? 178 : 33;
            SetColor(ctx, br, bg, bb, alpha);
            ctx.LineWidth = border;
            ctx.Rectangle(x + border / 2, y + border / 2, w - border, h - border);
            ctx.Stroke();
        }

        public static void DrawToolButton(Context ctx, double x, double y, double w, double h,
            bool on, bool disabled, double alpha = 1.0)
        {
            // Toolbar keys use the same .voxel button look (#384b4f, 2px #121e21, 0 2px #10191c).
            DrawVoxelPanel(ctx, x, y, w, h, false, on, disabled, alpha, true);
        }

        public static void DrawInset(Context ctx, double x, double y, double w, double h, double alpha = 1.0)
        {
            if (w <= 0 || h <= 0) return;
            double s = GuiElement.scaled(1);
            FillBox(ctx, x, y, w, h, 16, 24, 27, alpha);
            FillBox(ctx, x, y, w, h, 23, 35, 38, alpha);
            FillBox(ctx, x + 2 * s, y + 2 * s, w - 4 * s, Math.Min(h - 4 * s, 3 * s), 0, 0, 0, 0.19 * alpha);
            FillBox(ctx, x + 2 * s, y + h - 2 * s - 2 * s, w - 4 * s, 2 * s, 80, 97, 96, 0.55 * alpha);
            SetColor(ctx, 16, 24, 27, alpha);
            ctx.LineWidth = Math.Max(1, 2 * s);
            ctx.Rectangle(x + s, y + s, w - 2 * s, h - 2 * s);
            ctx.Stroke();
            SetColor(ctx, 16, 24, 27, alpha);
        }

        public static void DrawStage(Context ctx, double x, double y, double w, double h, double alpha = 1.0, bool grid = true)
        {
            if (w <= 0 || h <= 0) return;
            double s = GuiElement.scaled(1);
            ctx.Save();
            ctx.Rectangle(x, y, w, h);
            ctx.Clip();
            // radial-gradient(ellipse, #344c4b, #122023 80%)
            var grad = new RadialGradient(x + w * 0.5, y + h * 0.43, 0, x + w * 0.5, y + h * 0.43, Math.Max(w, h) * 0.58);
            grad.AddColorStop(0, new Color(52 / 255.0, 76 / 255.0, 75 / 255.0, alpha));
            grad.AddColorStop(0.8, new Color(18 / 255.0, 32 / 255.0, 35 / 255.0, alpha));
            grad.AddColorStop(1, new Color(18 / 255.0, 32 / 255.0, 35 / 255.0, alpha));
            ctx.SetSource(grad);
            ctx.Rectangle(x, y, w, h);
            ctx.Fill();
            grad.Dispose();

            // linear-gradient grid 24px (#7ecab808)
            if (grid)
            {
            double step = Math.Max(8, 24 * s);
            SetColor(ctx, 126, 202, 184, (8 / 255.0) * alpha);
            ctx.LineWidth = Math.Max(1, s);
            for (double gx = x; gx <= x + w; gx += step)
            {
                ctx.MoveTo(Math.Floor(gx) + 0.5, y);
                ctx.LineTo(Math.Floor(gx) + 0.5, y + h);
            }
            for (double gy = y; gy <= y + h; gy += step)
            {
                ctx.MoveTo(x, Math.Floor(gy) + 0.5);
                ctx.LineTo(x + w, Math.Floor(gy) + 0.5);
            }
            ctx.Stroke();
            }
            ctx.Restore();
        }

        public static double EaseOut(double t)
        {
            t = Math.Clamp(t, 0, 1);
            return 1 - (1 - t) * (1 - t);
        }

        private static double Deterministic(int seed, int x)
        {
            double v = Math.Sin(seed * 12.9898 + x * 78.233) * 43758.5453;
            return v - Math.Floor(v);
        }

        public static void DrawChrome(ICoreClientAPI capi, Context ctx, double drawX, double drawY,
            double width, double height, string title, bool showLogo, long startMs, bool reveal, bool pop)
        {
            if (width <= 0 || height <= 0) return;
            double s = GuiElement.scaled(1);
            long now = capi?.ElapsedMilliseconds ?? 0;
            // Composer static draws are baked once per Compose in 1.22.x; live
            // timing is handled by the per-frame overlay, not this cached draw.
            double popT = 1.0;
            double alpha = 1.0;

            double revealT = 1.0;
            bool clipped = false;
            if (clipped)
            {
                int frame = Math.Min(18, (int)Math.Floor(revealT * 19));
                if (frame < 18)
                {
                    ctx.Save();
                    var pts = new List<(double X, double Y)>();
                    for (int x = 0; x < 100; x += 4)
                    {
                        double r = Deterministic(frame * 37 + 11, x);
                        double y = Math.Min(50.0, frame * 4.0 - (frame == 18 ? 0 : r * 10.0));
                        double top = 50.0 - y;
                        pts.Add((x / 100.0, top / 100.0));
                        pts.Add(((x + 4) / 100.0, top / 100.0));
                    }
                    int n = pts.Count;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        double y = Math.Min(50.0, frame * 4.0 - 0);
                        double top = 50.0 - y;
                        pts.Add((pts[i].X, 1.0 - top / 100.0));
                    }
                    ctx.NewPath();
                    for (int i = 0; i < pts.Count; i++)
                    {
                        double px = drawX + pts[i].X * width;
                        double py = drawY + pts[i].Y * height;
                        if (i == 0) ctx.MoveTo(px, py); else ctx.LineTo(px, py);
                    }
                    ctx.ClosePath();
                    ctx.Clip();
                }
            }

            double border = Math.Max(2, 4 * s);
            // Drop shadow: 0 7 #0e1618, 0 20 50 #0009 (approx soft stacked strip).
            FillBox(ctx, drawX + 2 * s, drawY + 20 * s, width - 4 * s, height, 0, 0, 0, 0.22 * alpha);
            FillBox(ctx, drawX, drawY + 7 * s, width, height, 14, 22, 24, 0.88 * alpha);
            // Panel #243539, border #101619, inset top #546463, inset bottom #172328.
            FillBox(ctx, drawX, drawY, width, height, 16, 22, 25, alpha);
            FillBox(ctx, drawX + border, drawY + border, width - 2 * border, height - 2 * border, 36, 53, 57, alpha);
            FillBox(ctx, drawX + border, drawY + border, width - 2 * border, Math.Min(height - 2 * border, 4 * s), 84, 100, 99, alpha);
            double bottomH = Math.Min(height - 2 * border, 5 * s);
            FillBox(ctx, drawX + border, drawY + height - border - bottomH, width - 2 * border, bottomH, 23, 35, 40, alpha);

            // Stepped corners 24x24 (#96c9b5).
            double cs = Math.Min(height * 0.5, 24 * s);
            double[] poly = { 0, 0, 100, 0, 100, 20, 40, 20, 40, 40, 20, 40, 20, 100, 0, 100 };
            for (int i = 0; i < 4; i++)
            {
                bool right = (i % 2) != 0;
                bool bottom = i > 1;
                double ox = right ? drawX + width - cs : drawX;
                double oy = bottom ? drawY + height - cs : drawY;
                SetColor(ctx, 150, 201, 181, alpha);
                ctx.NewPath();
                for (int k = 0; k < poly.Length; k += 2)
                {
                    double px = poly[k] / 100.0 * cs;
                    double py = poly[k + 1] / 100.0 * cs;
                    if (right) px = cs - px;
                    if (bottom) py = cs - py;
                    if (k == 0) ctx.MoveTo(ox + px, oy + py); else ctx.LineTo(ox + px, oy + py);
                }
                ctx.ClosePath();
                ctx.Fill();
            }

            if (!string.IsNullOrEmpty(title))
            {
                double titleX = drawX + border + 12 * s + (showLogo ? (LogoSize + 8) * s : 0);
                UiFonts.SelectMono(ctx, FontWeight.Bold);
                ctx.SetFontSize(GuiElement.scaled(16));
                double titleY = drawY + border + 5 * s + ctx.FontExtents.Ascent;
                SetColor(ctx, 17, 31, 32, 0.95 * alpha);
                ctx.MoveTo(titleX, titleY + 3 * s);
                ctx.ShowText(title);
                SetColor(ctx, 253, 240, 205, alpha);
                ctx.MoveTo(titleX, titleY);
                ctx.ShowText(title);
            }

            if (clipped) ctx.Restore();
        }

        public static void DrawLogoFallback(Context ctx, double x, double y, double size)
        {
            FillBox(ctx, x, y, size, size, 16, 26, 28, 1);
            FillBox(ctx, x + size * 0.16, y + size * 0.16, size * 0.68, size * 0.68, 139, 228, 197, 1);
            FillBox(ctx, x + size * 0.32, y + size * 0.32, size * 0.36, size * 0.36, 36, 53, 57, 1);
        }

        public static void DrawLogo(ICoreClientAPI capi, ElementBounds bgBounds)
        {
            if (capi == null || bgBounds == null) return;
            var tex = GetLogoTexture(capi, 64);
            double s = GuiElement.scaled(1);
            double x = bgBounds.renderX + 10 * s;
            double y = bgBounds.renderY + 4 * s;
            double size = LogoSize * s;
            if (tex != null && tex.TextureId != 0)
            {
                capi.Render.Render2DTexturePremultipliedAlpha(tex.TextureId, x, y, size, size, 60f);
            }
            else
            {
                FillRect(capi, (float)x, (float)y, (float)size, (float)size,
                    Argb(139, 228, 197, 255), 60f);
            }
        }

        public static LoadedTexture GetLogoTexture(ICoreClientAPI capi, int size)
        {
            if (capi == null) return null;
            if (logoCache.TryGetValue(capi, out var existing) && existing != null && existing.TextureId != 0)
                return existing;
            try
            {
                Mod mod = capi.ModLoader?.GetMod("chiselreborn");
                var icon = mod?.Icon;
                if (icon == null) return null;
                byte[] pixels = new byte[size * size * 4];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        int sx = (int)((x + 0.5) / size * icon.Width);
                        int sy = (int)((y + 0.5) / size * icon.Height);
                        var c = icon.GetPixel(sx, sy);
                        int a = c.Alpha;
                        int o = (y * size + x) * 4;
                        pixels[o] = (byte)(c.Blue * a / 255);
                        pixels[o + 1] = (byte)(c.Green * a / 255);
                        pixels[o + 2] = (byte)(c.Red * a / 255);
                        pixels[o + 3] = (byte)a;
                    }
                }
                using var surface = new ImageSurface(pixels, Format.ARGB32, size, size, size * 4);
                var tex = new LoadedTexture(capi);
                capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref tex);
                logoCache[capi] = tex;
                return tex;
            }
            catch
            {
                return null;
            }
        }

        public static void Dispose(ICoreClientAPI capi)
        {
            if (capi != null && logoCache.TryGetValue(capi, out var tex))
            {
                try { tex?.Dispose(); } catch { }
                logoCache.Remove(capi);
            }
            if (capi != null && whiteTexCache.TryGetValue(capi, out int whiteTex))
            {
                try { if (whiteTex != 0) capi.Gui.DeleteTexture(whiteTex); } catch { }
                whiteTexCache.Remove(capi);
            }
            VoxelFxOverlay.DisposeFor(capi);
        }

        public static GuiComposer AddVoxelChrome(this GuiComposer compo, ICoreClientAPI capi, ElementBounds bgBounds,
            string title, bool showLogo, long startMs, bool reveal = false, bool pop = true)
        {
            compo.AddStaticCustomDraw(bgBounds, (ctx, surface, b) =>
            {
                DrawChrome(capi, ctx, b.bgDrawX, b.bgDrawY, b.OuterWidth, b.OuterHeight, title, showLogo, startMs, reveal, pop);
            });
            return compo;
        }

        public static GuiComposer AddVoxelButton(this GuiComposer compo, ICoreClientAPI capi, string text,
            Func<bool> onClick, ElementBounds bounds, string key,
            VoxelButtonStyle style = VoxelButtonStyle.Normal, float fontSize = 13f, bool on = false, bool isEnabled = true,
            string icon = null, float iconSize = 0f)
        {
            compo.AddInteractiveElement(new VoxelButton(capi, text, onClick, bounds, style, fontSize, on, isEnabled, icon, iconSize), key);
            return compo;
        }

        public static GuiComposer AddVoxelCloseButton(this GuiComposer compo, ICoreClientAPI capi, ElementBounds bgBounds,
            Func<bool> onClose, string key = "btnVoxelClose", double parentWidth = 0)
        {
            double s = GuiElement.scaled(1);
            var b = ElementBounds.Fixed(0, 0, 26, 24);
            b.ParentBounds = bgBounds;
            double width = parentWidth > 0 ? parentWidth : bgBounds.fixedWidth;
            b.fixedX = width - 34 * s;
            b.fixedY = 7 * s;
            compo.AddInteractiveElement(new VoxelButton(capi, "x", onClose, b, VoxelButtonStyle.Normal, 13f), key);
            return compo;
        }

        public static GuiComposer AddVoxelScrollbar(this GuiComposer compo, ICoreClientAPI capi,
            Action<float> onScroll, ElementBounds bounds, string key = "scrollbar")
        {
            var bar = new VoxelScrollbar(capi, onScroll, bounds);
            compo.AddInteractiveElement(bar, key);
            return compo;
        }

        public static void AnimateComposer(ICoreClientAPI capi, GuiComposer composer, long startMs, int durationMs)
        {
            // 1.22.x keeps composer.recomposeOnRender internal and bakes static
            // draws once, so per-frame composer rebuilds would recreate every
            // element texture. Opening reveal is drawn by DrawRevealMask instead.
            if (composer != null && composer.Color != null) composer.Color = null;
        }

        /// <summary>
        /// Per-frame opening reveal mask. Call after the dialog has rendered its
        /// content so the baked composer is revealed through a bounded stepped slit.
        /// Cost is a fixed set of screen rectangles independent of model size.
        /// </summary>
        public static void DrawRevealMask(ICoreClientAPI capi, ElementBounds bounds, long startMs,
            int durationMs = RevealDurationMs, bool pop = true)
        {
            if (capi == null || bounds == null) return;
            long now = capi.ElapsedMilliseconds;
            double raw = Math.Clamp((now - startMs) / (double)Math.Max(1, durationMs), 0, 1);
            if (raw >= 1.0) return;
            double t = EaseOut(raw);
            double x = bounds.renderX, y = bounds.renderY;
            double w = bounds.OuterWidth, h = bounds.OuterHeight;
            if (w <= 1 || h <= 1) return;
            int frame = Math.Min(18, (int)Math.Floor(raw * 19));
            double opened = t * 50.0;
            int colColor = Argb(14, 22, 24, (int)(235 * (1.0 - raw * 0.35)));
            double band = Math.Max(2, Math.Min(w, 4 * GuiElement.scaled(1)));
            for (int i = 0; i < 25; i++)
            {
                double u0 = i / 25.0, u1 = (i + 1) / 25.0;
                double jag = Deterministic(frame * 37 + 11, i * 4) * 10.0;
                double halfTop = Math.Max(0.0, opened - jag);
                double topY = (50.0 - halfTop) / 100.0 * h;
                double botY = (50.0 + halfTop) / 100.0 * h;
                if (topY > 0)
                    FillRect(capi, (float)(x + u0 * w), (float)y,
                        (float)((u1 - u0) * w + 1), (float)topY, colColor);
                if (botY < h)
                    FillRect(capi, (float)(x + u0 * w), (float)(y + botY),
                        (float)((u1 - u0) * w + 1), (float)(h - botY), colColor);
            }
            if (raw < 0.7)
            {
                double scanY = y + (0.5 - t * 0.5) * h;
                double scanY2 = y + (0.5 + t * 0.5) * h;
                int glow = Argb(182, 255, 223, (int)(170 * (1.0 - raw)));
                FillRect(capi, (float)x, (float)scanY, (float)w, (float)band, glow);
                FillRect(capi, (float)x, (float)scanY2, (float)w, (float)band, glow);
            }
            if (pop)
            {
                double border = Math.Max(2, 4 * GuiElement.scaled(1));
                int edge = Argb(150, 201, 181, (int)(210 * (1.0 - raw)));
                FillRect(capi, (float)x, (float)y, (float)w, (float)border, edge);
                FillRect(capi, (float)x, (float)(y + h - border), (float)w, (float)border, edge);
            }
        }

        /// <summary>
        /// Filled rectangle. IRenderAPI.RenderRectangle draws only a 1 px outline
        /// (LineMeshUtil.GetRectangle is a line loop), so solid bodies are drawn as a
        /// textured quad over a 1x1 opaque white texel with premultiplied color.
        /// </summary>
        public static void FillRect(ICoreClientAPI capi, float x, float y, float w, float h,
            int argb, float z = 0f)
        {
            if (capi == null || w <= 0f || h <= 0f) return;
            int a = (argb >> 24) & 255;
            if (a == 0) return;
            int tex = GetWhiteTexture(capi);
            if (tex == 0) return;
            float af = a / 255f;
            var color = new Vec4f(
                ((argb >> 16) & 255) / 255f * af,
                ((argb >> 8) & 255) / 255f * af,
                (argb & 255) / 255f * af,
                af);
            capi.Render.Render2DTexturePremultipliedAlpha(tex, x, y, w, h, z, color);
        }

        private static int GetWhiteTexture(ICoreClientAPI capi)
        {
            if (whiteTexCache.TryGetValue(capi, out int tex) && tex != 0) return tex;
            try
            {
                using var surface = new ImageSurface(Format.ARGB32, 1, 1);
                using (var ctx = new Context(surface))
                {
                    ctx.SetSourceRGBA(1, 1, 1, 1);
                    ctx.Paint();
                }
                tex = capi.Gui.LoadCairoTexture(surface, false);
                if (tex != 0) whiteTexCache[capi] = tex;
                return tex;
            }
            catch
            {
                return 0;
            }
        }

        public static int Argb(int r, int g, int b, int a) => (a << 24) | (r << 16) | (g << 8) | b;
    }

    /// <summary>24x24 stroke pictograms matching the mock-up's SVG paths.</summary>
    public static class VoxelIcons
    {
        public static bool IsKnown(string name)
        {
            switch (name)
            {
                case "cube": case "x": case "gear": case "hammer": case "grid":
                case "rotate": case "home": case "sort": case "palette": case "mouse":
                case "time": case "image": case "copy": case "import": case "blocks":
                case "folder": case "star": case "starfill": case "check":
                case "ruler": case "ground":
                    return true;
                default:
                    return false;
            }
        }

        public static void Draw(Context ctx, string name, double cx, double cy, double size,
            int r, int g, int b, double alpha = 1.0)
        {
            if (string.IsNullOrEmpty(name) || size <= 0) return;
            ctx.Save();
            ctx.Translate(cx, cy);
            double sc = size / 24.0;
            ctx.Scale(sc, sc);
            ctx.Translate(-12, -12);
            Set(ctx, r, g, b, alpha);
            ctx.LineWidth = 1.9;
            ctx.LineCap = LineCap.Round;
            ctx.LineJoin = LineJoin.Round;
            switch (name)
            {
                case "cube":
                    Poly(ctx, true, 3, 7, 12, 2, 21, 7, 21, 17, 12, 22, 3, 17);
                    Poly(ctx, false, 3, 7, 12, 12, 21, 7);
                    Line(ctx, 12, 12, 12, 22);
                    break;
                case "x":
                    Line(ctx, 5, 5, 19, 19);
                    Line(ctx, 5, 19, 19, 5);
                    break;
                case "gear":
                    Circle(ctx, 12, 12, 6.2); ctx.Stroke();
                    Circle(ctx, 12, 12, 2.3); ctx.Stroke();
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4;
                        Line(ctx, 12 + Math.Cos(a) * 7.2, 12 + Math.Sin(a) * 7.2,
                                  12 + Math.Cos(a) * 10.2, 12 + Math.Sin(a) * 10.2);
                    }
                    break;
                case "hammer":
                    Poly(ctx, true, 3, 20, 14, 9, 16, 11, 5, 22);
                    Poly(ctx, true, 9, 5, 14, 2, 22, 10, 18, 14);
                    break;
                case "grid":
                    Poly(ctx, true, 2, 12, 12, 5, 22, 12, 12, 19);
                    Line(ctx, 7, 9, 17, 16);
                    Line(ctx, 7, 16, 17, 9);
                    break;
                case "rotate":
                    // HTML path M3 11a9 7 0 1 1 4 7M3 5v7h7: ellipse rx=9 ry=7, large clockwise arc.
                    EllipseArc(ctx, 11.883979609043882, 12.120352727737917, 9, 7,
                        -2.9808509531079515, 5.125253247057445);
                    ctx.Stroke();
                    Poly(ctx, false, 3, 5, 3, 12, 10, 12);
                    break;
                case "home":
                    Poly(ctx, false, 2, 11, 12, 3, 22, 11);
                    Poly(ctx, false, 5, 9, 5, 21, 19, 21, 19, 9);
                    Poly(ctx, false, 10, 21, 10, 14, 14, 14, 14, 21);
                    break;
                case "sort":
                    Line(ctx, 3, 5, 15, 5);
                    Line(ctx, 3, 11, 12, 11);
                    Line(ctx, 3, 17, 9, 17);
                    Poly(ctx, false, 18, 4, 18, 20, 14, 16);
                    Poly(ctx, false, 18, 20, 22, 16);
                    break;
                case "palette":
                    Arc(ctx, 12, 12, 9.5, 0, Math.PI * 2); ctx.Stroke();
                    Dot(ctx, 7.5, 10); Dot(ctx, 11.5, 6.5); Dot(ctx, 16, 8.5); Dot(ctx, 6.5, 15);
                    break;
                case "mouse":
                    RoundedRect(ctx, 5, 3, 14, 18, 7); ctx.Stroke();
                    Line(ctx, 12, 3, 12, 9);
                    Line(ctx, 5, 10, 19, 10);
                    break;
                case "time":
                    Circle(ctx, 12, 12, 9.5); ctx.Stroke();
                    Line(ctx, 12, 6.5, 12, 12.5);
                    Line(ctx, 12, 12.5, 15.5, 14.5);
                    break;
                case "image":
                    Poly(ctx, true, 2, 4, 22, 4, 22, 20, 2, 20);
                    Poly(ctx, false, 2, 17, 8, 11, 12, 15, 16, 10, 22, 17);
                    Dot(ctx, 7, 8);
                    break;
                case "copy":
                    Poly(ctx, false, 3, 16, 3, 3, 16, 3, 16, 7);
                    Poly(ctx, true, 8, 8, 21, 8, 21, 21, 8, 21);
                    break;
                case "import":
                    Line(ctx, 12, 2, 12, 15);
                    Poly(ctx, false, 12, 15, 6, 9);
                    Line(ctx, 12, 15, 18, 9);
                    Poly(ctx, false, 3, 15, 3, 21, 21, 21, 21, 15);
                    break;
                case "blocks":
                    Poly(ctx, true, 2, 13, 11, 13, 11, 21, 2, 21);
                    Poly(ctx, true, 13, 13, 22, 13, 22, 21, 13, 21);
                    Poly(ctx, true, 8, 3, 16, 3, 16, 11, 8, 11);
                    break;
                case "folder":
                    Poly(ctx, true, 2, 6, 9, 6, 11, 8, 22, 8, 22, 20, 2, 20);
                    break;
                case "star":
                    Star(ctx, 12, 12, 9.5, 4.2); ctx.Stroke();
                    break;
                case "starfill":
                    Star(ctx, 12, 12, 9.5, 4.2); ctx.Fill();
                    break;
                case "check":
                    Poly(ctx, false, 4, 12, 9, 17, 20, 6);
                    break;
                case "ruler":
                    Poly(ctx, true, 2, 8, 22, 8, 22, 16, 2, 16);
                    Line(ctx, 6, 8, 6, 12);
                    Line(ctx, 10, 8, 10, 13);
                    Line(ctx, 14, 8, 14, 12);
                    Line(ctx, 18, 8, 18, 13);
                    break;
                case "ground":
                    Poly(ctx, true, 2, 14, 12, 9, 22, 14, 12, 19);
                    Line(ctx, 2, 14, 2, 17);
                    Line(ctx, 22, 14, 22, 17);
                    Line(ctx, 12, 19, 12, 22);
                    Line(ctx, 7, 12, 12, 15);
                    break;
            }
            ctx.Restore();
        }

        private static void Set(Context ctx, int r, int g, int b, double a)
        {
            ctx.SetSourceRGBA(r / 255.0, g / 255.0, b / 255.0, a);
        }
        private static void Poly(Context ctx, bool close, params double[] p)
        {
            ctx.NewPath();
            ctx.MoveTo(p[0], p[1]);
            for (int i = 2; i + 1 < p.Length; i += 2) ctx.LineTo(p[i], p[i + 1]);
            if (close) ctx.ClosePath();
            ctx.Stroke();
        }
        private static void Line(Context ctx, double x1, double y1, double x2, double y2)
        {
            ctx.NewPath(); ctx.MoveTo(x1, y1); ctx.LineTo(x2, y2); ctx.Stroke();
        }
        private static void Circle(Context ctx, double x, double y, double r)
        {
            ctx.NewPath(); ctx.Arc(x, y, r, 0, Math.PI * 2);
        }
        private static void Arc(Context ctx, double x, double y, double r, double a0, double a1)
        {
            ctx.NewPath(); ctx.Arc(x, y, r, a0, a1);
        }
        private static void EllipseArc(Context ctx, double cx, double cy, double rx, double ry,
            double a0, double sweep)
        {
            const int steps = 48;
            ctx.NewPath();
            for (int i = 0; i <= steps; i++)
            {
                double a = a0 + sweep * i / steps;
                double x = cx + rx * Math.Cos(a), y = cy + ry * Math.Sin(a);
                if (i == 0) ctx.MoveTo(x, y); else ctx.LineTo(x, y);
            }
        }
        private static void Dot(Context ctx, double x, double y)
        {
            ctx.NewPath(); ctx.Arc(x, y, 1.25, 0, Math.PI * 2);
            double old = ctx.LineWidth; ctx.LineWidth = 2.4; ctx.Stroke(); ctx.LineWidth = old;
        }
        private static void RoundedRect(Context ctx, double x, double y, double w, double h, double r)
        {
            ctx.NewPath();
            ctx.Arc(x + w - r, y + r, r, -Math.PI / 2, 0);
            ctx.Arc(x + w - r, y + h - r, r, 0, Math.PI / 2);
            ctx.Arc(x + r, y + h - r, r, Math.PI / 2, Math.PI);
            ctx.Arc(x + r, y + r, r, Math.PI, 3 * Math.PI / 2);
            ctx.ClosePath();
        }
        public static void Star(Context ctx, double cx, double cy, double outer, double inner)
        {
            ctx.NewPath();
            for (int i = 0; i < 10; i++)
            {
                double a = -Math.PI / 2 + i * Math.PI / 5;
                double rr = (i % 2 == 0) ? outer : inner;
                double x = cx + Math.Cos(a) * rr, y = cy + Math.Sin(a) * rr;
                if (i == 0) ctx.MoveTo(x, y); else ctx.LineTo(x, y);
            }
            ctx.ClosePath();
        }
    }

    public sealed class VoxelButton : GuiElementControl
    {
        private readonly ICoreClientAPI capi;
        private readonly string text;
        private readonly Func<bool> onClick;
        private readonly VoxelButtonStyle style;
        private readonly float fontSize;
        private readonly string icon;
        private readonly float iconSize;
        private LoadedTexture normalTex;
        private LoadedTexture onTex;
        private LoadedTexture disabledTex;
        private bool isOver;
        private bool down;
        private bool active;
        private bool visible = true;
        private bool playSound = true;

        public static bool IsActivationButton(EnumMouseButton button) => button == EnumMouseButton.Left;

        private double fromBrightness = 1, toBrightness = 1, currentBrightness = 1;
        private double fromShift = 0, toShift = 0, currentShift = 0;
        private long transitionStart;
        private bool hasTransition;

        public bool PlaySound { get => playSound; set => playSound = value; }
        public bool Visible { get => visible; set { visible = value; if (!visible) { isOver = false; down = false; UpdateTarget(true); } } }
        public override bool Focusable => enabled;

        public VoxelButton(ICoreClientAPI capi, string text, Func<bool> onClick, ElementBounds bounds,
            VoxelButtonStyle style = VoxelButtonStyle.Normal, float fontSize = 13f, bool on = false, bool isEnabled = true,
            string icon = null, float iconSize = 0f)
            : base(capi, bounds)
        {
            this.capi = capi;
            this.text = text ?? "";
            this.onClick = onClick;
            this.style = style;
            this.fontSize = fontSize;
            this.active = on;
            this.enabled = isEnabled;
            this.icon = icon;
            this.iconSize = iconSize;
        }

        public void SetActive(bool value)
        {
            if (active == value) return;
            active = value;
            UpdateTarget(true);
        }

        public bool IsActive => active;

        public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
        {
            Bounds.CalcWorldBounds();
            int w = Math.Max(1, (int)Math.Ceiling(Bounds.OuterWidth));
            int h = Math.Max(1, (int)Math.Ceiling(Bounds.OuterHeight));
            ReleaseTextures();
            normalTex = ComposeState(w, h, false, false);
            onTex = ComposeState(w, h, true, false);
            disabledTex = ComposeState(w, h, false, true);
        }

        private void ReleaseTextures()
        {
            normalTex?.Dispose();
            normalTex = null;
            onTex?.Dispose();
            onTex = null;
            disabledTex?.Dispose();
            disabledTex = null;
        }

        internal static ButtonFit MeasureButtonFit(Context ctx, string text, string icon, int w, int h,
            float fontSize, float iconSize)
        {
            UiFonts.SelectMono(ctx, FontWeight.Bold);
            double padPx = GuiElement.scaled(4);
            double requestedFontPx = Math.Max(9, Math.Min(h * 0.62, GuiElement.scaled(fontSize)));
            double requestedIconPx = iconSize > 0f ? GuiElement.scaled(iconSize)
                : Math.Max(10, Math.Min(h - GuiElement.scaled(8), 20 * GuiElement.scaled(1)));
            return SharedUi.FitButton(text, icon, w, h, requestedFontPx, requestedIconPx,
                9, GuiElement.scaled(8), padPx, (s, px) =>
                {
                    ctx.SetFontSize(px);
                    return ctx.TextExtents(s).Width;
                });
        }

        internal static double TextBaselineY(Context ctx, double h)
        {
            var fe = ctx.FontExtents;
            return (h - fe.Height) / 2 + fe.Ascent;
        }

        private LoadedTexture ComposeState(int w, int h, bool isOn, bool isDisabled)
        {
            var tex = new LoadedTexture(capi);
            using var surface = new ImageSurface(Format.ARGB32, w, h);
            using var ctx = new Context(surface);
            if (style == VoxelButtonStyle.Tool)
                VoxelTheme.DrawToolButton(ctx, 0, 0, w, h, isOn, isDisabled, 1.0);
            else
                VoxelTheme.DrawVoxelPanel(ctx, 0, 0, w, h, style == VoxelButtonStyle.Primary, isOn, isDisabled, 1.0, true);

            var fit = MeasureButtonFit(ctx, text, icon, w, h, fontSize, iconSize);
            ctx.SetFontSize(fit.FontPx);
            if (fit.HasIcon)
            {
                int ir, ig, ib;
                double alpha = 1.0;
                if (isDisabled) { ir = 236; ig = 242; ib = 238; alpha = 0.95; }
                else if (style == VoxelButtonStyle.Primary) { ir = 54; ig = 37; ib = 26; }
                else { ir = 139; ig = 228; ib = 197; }
                VoxelIcons.Draw(ctx, isOn && icon == "star" ? "starfill" : icon,
                    fit.X0 + fit.IconPx / 2, h / 2, fit.IconPx, ir, ig, ib, alpha);
            }
            if (fit.HasText)
            {
                var ext = ctx.TextExtents(text);
                double ty = TextBaselineY(ctx, h);
                double tx = fit.TextX - ext.XBearing;
                SharedUi.DrawCompressedText(ctx, fit, tx, ty,
                    (dx, dy) => DrawText(ctx, dx, dy, isOn, isDisabled));
            }
            generateTexture(surface, ref tex, true);
            return tex;
        }

        private void DrawText(Context ctx, double x, double y, bool isOn, bool isDisabled)
        {
            if (isDisabled)
            {
                VoxelTheme.SetColor(ctx, 236, 242, 238, 1.0);
                ctx.MoveTo(x, y);
                ctx.ShowText(text);
                return;
            }
            if (style == VoxelButtonStyle.Primary)
            {
                VoxelTheme.SetColor(ctx, 37, 25, 15, 1.0);
                ctx.MoveTo(x, y);
                ctx.ShowText(text);
            }
            else
            {
                VoxelTheme.SetColor(ctx, 17, 31, 32, 0.92);
                ctx.MoveTo(x, y + GuiElement.scaled(2));
                ctx.ShowText(text);
                if (isOn) VoxelTheme.SetColor(ctx, 176, 255, 223, 1.0);
                else VoxelTheme.SetColor(ctx, 253, 240, 205, 1.0);
                ctx.MoveTo(x, y);
                ctx.ShowText(text);
            }
        }

        private void UpdateTarget(bool instant = false)
        {
            // HTML: hover brightness(1.25) translateY(-1px); active brightness(.85) translateY(1px).
            double s = GuiElement.scaled(1);
            double targetBrightness = !enabled ? 0.55 : (down ? 0.85 : (isOver ? 1.25 : 1.0));
            double targetShift = !enabled ? 0 : (down ? s : (isOver ? -s : 0));
            if (instant)
            {
                fromBrightness = toBrightness = currentBrightness = targetBrightness;
                fromShift = toShift = currentShift = targetShift;
                hasTransition = false;
                return;
            }
            if (Math.Abs(targetBrightness - toBrightness) < 1e-4 && Math.Abs(targetShift - toShift) < 1e-5)
                return;
            fromBrightness = currentBrightness;
            fromShift = currentShift;
            toBrightness = targetBrightness;
            toShift = targetShift;
            transitionStart = capi?.ElapsedMilliseconds ?? 0;
            hasTransition = true;
        }

        private void StepTransition()
        {
            if (!hasTransition) return;
            long now = capi?.ElapsedMilliseconds ?? 0;
            double t = Math.Clamp((now - transitionStart) / (double)VoxelTheme.ButtonDurationMs, 0, 1);
            double e = t * t * (3 - 2 * t);
            currentBrightness = fromBrightness + (toBrightness - fromBrightness) * e;
            currentShift = fromShift + (toShift - fromShift) * e;
            if (t >= 1) hasTransition = false;
        }

        public override void RenderInteractiveElements(float deltaTime)
        {
            if (!visible) return;
            StepTransition();
            var tex = !enabled ? disabledTex : (active ? onTex : normalTex);
            if (tex == null || tex.TextureId == 0) return;
            float b = (float)Math.Clamp(currentBrightness, 0.4, 1.3);
            var color = new Vec4f(b, b, b, 1f);
            capi.Render.Render2DTexturePremultipliedAlpha(tex.TextureId,
                Bounds.renderX, Bounds.renderY + currentShift,
                Bounds.OuterWidth, Bounds.OuterHeight, 50f, color);
        }

        private void SetOver()
        {
            isOver = visible && enabled && Bounds.PointInside(capi.Input.MouseX, capi.Input.MouseY);
        }

        public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
        {
            bool was = isOver;
            SetOver();
            if (!was && isOver && playSound)
            {
                try { api.Gui.PlaySound("menubutton"); } catch { }
            }
            UpdateTarget();
        }

        public override void OnMouseDownOnElement(ICoreClientAPI api, MouseEvent args)
        {
            if (!visible || !enabled || !IsActivationButton(args.Button)) return;
            base.OnMouseDownOnElement(api, args);
            down = true;
            if (playSound)
            {
                try { api.Gui.PlaySound("menubutton_down"); } catch { }
            }
            SetOver();
            UpdateTarget();
        }

        public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
        {
            if (!visible) return;
            if (down && !Bounds.PointInside(args.X, args.Y) && !active && playSound)
            {
                try { api.Gui.PlaySound("menubutton_up"); } catch { }
            }
            base.OnMouseUp(api, args);
            down = false;
            UpdateTarget();
        }

        public override void OnMouseUpOnElement(ICoreClientAPI api, MouseEvent args)
        {
            if (enabled && down && Bounds.PointInside(args.X, args.Y) &&
                IsActivationButton(args.Button))
            {
                args.Handled = onClick != null && onClick();
            }
            down = false;
            UpdateTarget();
        }

        public override void OnKeyDown(ICoreClientAPI api, KeyEvent args)
        {
            if (!visible || !HasFocus || args.KeyCode != 49) return;
            args.Handled = true;
            if (enabled && onClick != null)
            {
                if (playSound)
                {
                    try { api.Gui.PlaySound("menubutton_press"); } catch { }
                }
                args.Handled = onClick();
            }
        }

        public override void Dispose()
        {
            base.Dispose();
            ReleaseTextures();
        }
    }

    public sealed class VoxelScrollbar : GuiElementScrollbar
    {
        public VoxelScrollbar(ICoreClientAPI capi, Action<float> onNewScrollbarValue, ElementBounds bounds)
            : base(capi, onNewScrollbarValue, bounds)
        {
        }

        public override void ComposeElements(Context ctxStatic, ImageSurface surface)
        {
            Bounds.CalcWorldBounds();
            // Thin shared scrollbar look: the logical 10px hit area stays interactive,
            // but only the centered 4px thumb is painted (same as catalog grids).
            RecomposeHandle();
        }

        public override void RecomposeHandle()
        {
            Bounds.CalcWorldBounds();
            int w = Math.Max(1, (int)Bounds.InnerWidth);
            int h = Math.Max(4, (int)currentHandleHeight);
            using var surface = new ImageSurface(Format.ARGB32, w, h);
            using var ctx = new Context(surface);
            double s = GuiElement.scaled(1);
            int barW = Math.Max(1, (int)Math.Round(4 * s));
            int bx = Math.Max(0, (w - barW) / 2);
            VoxelTheme.FillBox(ctx, bx, 0, barW, h, 89, 143, 129, 1);
            generateTexture(surface, ref handleTexture, true);
        }
    }

    /// <summary>
    /// Bounded particle overlay for close scatter and selection chips. Total
    /// particles are fixed (<= 3400), independent of model size or file count.
    /// </summary>
    public sealed class VoxelFxOverlay : HudElement
    {
        private const int MaxParticles = 3400;
        private const int MaxQuads = MaxParticles * 2;
        private const int PaletteBaseColors = 6;
        private const int PaletteShadeSlots = 14;
        private const int PaletteHighlightTexel = 255;
        private const int PaletteWidth = 256;
        private static readonly int[,] PaletteBases =
        {
            // closeBox scatter: slate, basalt, malachite
            { 84, 86, 92 }, { 48, 39, 39 }, { 72, 152, 130 },
            // carve/selection chips: warm, orange, mint
            { 255, 203, 131 }, { 216, 144, 72 }, { 126, 202, 184 }
        };

        private struct Particle
        {
            public float X, Y, Vx, B, Start, K, Size;
            public int ColorR, ColorG, ColorB;
            public byte PaletteBase;
            public bool Carve;
            public bool Active;
        }

        private readonly Particle[] particles = new Particle[MaxParticles];
        private readonly ICoreClientAPI fxApi;
        private static VoxelFxOverlay instance;
        // Full framebuffer rectangle the batch is projected to and clipped
        // against; shards are never clipped to the source window bounds.
        private double screenX, screenY, screenW, screenH;
        private double scatterFall = 1800.0;
        private bool hasLayer;
        private MeshRef batchMesh;
        private MeshData batchData;
        private int paletteTex;

        private VoxelFxOverlay(ICoreClientAPI capi) : base(capi)
        {
            fxApi = capi;
        }

        public override bool ShouldReceiveMouseEvents() => false;
        public override bool ShouldReceiveKeyboardEvents() => false;
        public override bool ShouldReceiveRenderEvents() => true;

        private static VoxelFxOverlay Ensure(ICoreClientAPI capi)
        {
            if (capi == null) return null;
            if (instance == null || instance.fxApi != capi)
            {
                try
                {
                    instance = new VoxelFxOverlay(capi);
                    instance.TryOpen();
                }
                catch { instance = null; }
            }
            return instance;
        }

        public static void Clear(ICoreClientAPI capi)
        {
            if (instance == null || (capi != null && instance.fxApi != capi)) return;
            for (int i = 0; i < MaxParticles; i++) instance.particles[i].Active = false;
        }

        private static bool TryGetScreenRect(ICoreClientAPI capi, out double x, out double y, out double w, out double h)
        {
            x = 0;
            y = 0;
            w = 0;
            h = 0;
            try
            {
                w = capi.Render.FrameWidth;
                h = capi.Render.FrameHeight;
            }
            catch { }
            return w > 0 && h > 0;
        }

        public static void PlayScatter(ICoreClientAPI capi, ElementBounds bounds)
        {
            var fx = Ensure(capi);
            if (fx == null || bounds == null) return;
            try
            {
                if (!TryGetScreenRect(capi, out double screenX, out double screenY, out double screenW, out double screenH)) return;
                bounds.CalcWorldBounds();
                double x = bounds.renderX, y = bounds.renderY;
                double w = Math.Max(1, bounds.OuterWidth), h = Math.Max(1, bounds.OuterHeight);
                fx.screenX = screenX; fx.screenY = screenY; fx.screenW = screenW; fx.screenH = screenH;
                fx.hasLayer = true;
                long now = capi.ElapsedMilliseconds;
                double s = GuiElement.scaled(1);
                double cell = Math.Max(6, 16 * s);
                int cols = Math.Max(1, (int)Math.Ceiling(w / cell));
                int rows = Math.Max(1, (int)Math.Ceiling(h / cell));
                while ((long)cols * rows > MaxParticles)
                {
                    cell *= 1.06;
                    cols = Math.Max(1, (int)Math.Ceiling(w / cell));
                    rows = Math.Max(1, (int)Math.Ceiling(h / cell));
                }
                double sx = w / cols, sy = h / rows;
                // Top-left aligned grid; slight overlap closes seams at t=0 so the
                // panel is fully covered before shards separate.
                double size = Math.Max(2.0, Math.Max(sx, sy) + 0.5);
                double fall = 1800.0 * (screenH / 698.0);
                fx.scatterFall = fall;
                double centerX = x + w * 0.5, centerY = y + h * 0.5;
                double halfW = Math.Max(1, w * 0.5), halfH = Math.Max(1, h * 0.5);
                var rnd = new Random((int)(now & 0x7fffffff));
                int n = cols * rows;
                for (int i = 0; i < MaxParticles; i++) fx.particles[i].Active = false;
                for (int i = 0; i < n; i++)
                {
                    int cx = i % cols, cy = i / cols;
                    double px = x + cx * sx;
                    double py = y + cy * sy;
                    // Voxel closeBox palette: slate, basalt, malachite, slate.
                    int ci = rnd.Next(4);
                    int baseIdx, cr, cg, cb;
                    if (ci == 0 || ci == 3) { baseIdx = 0; cr = 84; cg = 86; cb = 92; }
                    else if (ci == 1) { baseIdx = 1; cr = 48; cg = 39; cb = 39; }
                    else { baseIdx = 2; cr = 72; cg = 152; cb = 130; }
                    double rx = (px - centerX) / halfW, ry = (py - centerY) / halfH;
                    double r = Math.Sqrt(rx * rx + ry * ry);
                    double angle = r > 1e-3 ? Math.Atan2(ry, rx) : rnd.NextDouble() * Math.PI * 2.0;
                    angle += (rnd.NextDouble() - 0.5) * 1.1;
                    double speedX = screenW * (0.50 + rnd.NextDouble() * 0.45);
                    double speedY = screenH * (0.55 + rnd.NextDouble() * 1.25);
                    double vx = Math.Cos(angle) * speedX;
                    double vy = Math.Sin(angle) * speedY;
                    fx.particles[i] = new Particle
                    {
                        X = (float)px, Y = (float)py,
                        Vx = (float)vx,
                        // Positive B launches upward; negative launches down.
                        B = (float)(-vy),
                        Start = now + (float)rnd.NextDouble() * 110,
                        K = (float)rnd.NextDouble(),
                        Size = (float)size,
                        ColorR = cr, ColorG = cg, ColorB = cb,
                        PaletteBase = (byte)baseIdx,
                        Carve = false, Active = true
                    };
                }
            }
            catch { }
        }

        public static void PlayCarve(ICoreClientAPI capi, ElementBounds bounds)
        {
            var fx = Ensure(capi);
            if (fx == null || bounds == null) return;
            try
            {
                if (!TryGetScreenRect(capi, out double screenX, out double screenY, out double screenW, out double screenH)) return;
                bounds.CalcWorldBounds();
                double x = bounds.renderX, y = bounds.renderY;
                double w = Math.Max(1, bounds.OuterWidth), h = Math.Max(1, bounds.OuterHeight);
                fx.screenX = screenX; fx.screenY = screenY; fx.screenW = screenW; fx.screenH = screenH;
                fx.hasLayer = true;
                long now = capi.ElapsedMilliseconds;
                int count = Math.Min(72, MaxParticles);
                var rnd = new Random((int)((now >> 1) & 0x7fffffff));
                for (int i = 0; i < MaxParticles; i++) fx.particles[i].Active = false;
                for (int i = 0; i < count; i++)
                {
                    int ci = rnd.Next(3);
                    int cr = ci == 0 ? 255 : ci == 1 ? 216 : 126;
                    int cg = ci == 0 ? 203 : ci == 1 ? 144 : 202;
                    int cb = ci == 0 ? 131 : ci == 1 ? 72 : 184;
                    fx.particles[i] = new Particle
                    {
                        X = (float)(x + rnd.NextDouble() * w),
                        Y = (float)(y + rnd.NextDouble() * h),
                        Vx = (float)((rnd.NextDouble() - 0.5) * 180 * (h / 300.0)),
                        B = (float)(rnd.NextDouble() * 110 * (h / 300.0)),
                        Start = now + (float)rnd.NextDouble() * 90,
                        K = (float)rnd.NextDouble(),
                        Size = (float)Math.Max(3, 10 * (h / 320.0)),
                        ColorR = cr, ColorG = cg, ColorB = cb,
                        PaletteBase = (byte)(3 + ci),
                        Carve = true, Active = true
                    };
                }
            }
            catch { }
        }

        public static void DisposeFor(ICoreClientAPI capi)
        {
            if (instance != null && (capi == null || instance.fxApi == capi))
            {
                try { instance.TryClose(); instance.Dispose(); } catch { }
                instance = null;
            }
        }

        public override void Dispose()
        {
            ReleaseBatch();
            base.Dispose();
        }

        private void ReleaseBatch()
        {
            if (batchMesh != null)
            {
                var mesh = batchMesh;
                batchMesh = null;
                try { fxApi?.Render?.DeleteMesh(mesh); } catch { }
            }
            batchData = null;
            if (paletteTex != 0)
            {
                int tex = paletteTex;
                paletteTex = 0;
                try { fxApi?.Gui?.DeleteTexture(tex); } catch { }
            }
        }

        private int EnsurePalette()
        {
            if (paletteTex != 0) return paletteTex;
            try
            {
                using var surface = new ImageSurface(Format.ARGB32, PaletteWidth, 1);
                using (var ctx = new Context(surface))
                {
                    for (int b = 0; b < PaletteBaseColors; b++)
                    {
                        for (int si = 0; si < PaletteShadeSlots; si++)
                        {
                            int sh = 15 + si;
                            int cr = Math.Min(255, PaletteBases[b, 0] * sh / 24);
                            int cg = Math.Min(255, PaletteBases[b, 1] * sh / 24);
                            int cb = Math.Min(255, PaletteBases[b, 2] * sh / 24);
                            ctx.SetSourceRGBA(cr / 255.0, cg / 255.0, cb / 255.0, 1.0);
                            ctx.Rectangle(b * PaletteShadeSlots + si, 0, 1, 1);
                            ctx.Fill();
                        }
                    }
                    ctx.SetSourceRGBA(1.0, 220 / 255.0, 156 / 255.0, 0x55 / 255.0);
                    ctx.Rectangle(PaletteHighlightTexel, 0, 1, 1);
                    ctx.Fill();
                }
                surface.Flush();
                paletteTex = fxApi.Gui.LoadCairoTexture(surface, false);
            }
            catch { paletteTex = 0; }
            return paletteTex;
        }

        private bool EnsureBatch()
        {
            if (batchMesh != null) return true;
            if (batchData == null)
                batchData = new MeshData(MaxQuads * 4, MaxQuads * 6, false, true, false, false);
            // Upload once at the maximum capacity so per-frame UpdateMesh never
            // needs to reallocate the VAO regardless of particle count.
            batchData.VerticesCount = MaxQuads * 4;
            batchData.IndicesCount = MaxQuads * 6;
            batchMesh = fxApi.Render.UploadMesh(batchData);
            batchData.VerticesCount = 0;
            batchData.IndicesCount = 0;
            return batchMesh != null;
        }

        private void AppendClippedQuad(double px, double py, double pw, double ph, int texel)
        {
            double x0 = Math.Max(px, screenX), y0 = Math.Max(py, screenY);
            double x1 = Math.Min(px + pw, screenX + screenW), y1 = Math.Min(py + ph, screenY + screenH);
            if (x1 <= x0 || y1 <= y0) return;
            float nx0 = (float)(((x0 - screenX) / screenW) * 2.0 - 1.0);
            float nx1 = (float)(((x1 - screenX) / screenW) * 2.0 - 1.0);
            float ny0 = (float)(((y0 - screenY) / screenH) * 2.0 - 1.0);
            float ny1 = (float)(((y1 - screenY) / screenH) * 2.0 - 1.0);
            float u = (texel + 0.5f) / PaletteWidth;
            int v = batchData.VerticesCount;
            batchData.AddVertex(nx0, ny0, 0f, u, 0.5f);
            batchData.AddVertex(nx1, ny0, 0f, u, 0.5f);
            batchData.AddVertex(nx1, ny1, 0f, u, 0.5f);
            batchData.AddVertex(nx0, ny1, 0f, u, 0.5f);
            batchData.AddIndex(v);
            batchData.AddIndex(v + 1);
            batchData.AddIndex(v + 2);
            batchData.AddIndex(v);
            batchData.AddIndex(v + 2);
            batchData.AddIndex(v + 3);
        }

        public override void OnRenderGUI(float deltaTime)
        {
            long now = fxApi.ElapsedMilliseconds;
            if (!hasLayer || screenW <= 0 || screenH <= 0) return;
            bool any = false;
            for (int i = 0; i < MaxParticles; i++)
            {
                if (particles[i].Active) { any = true; break; }
            }
            if (!any) return;
            if (!EnsureBatch()) return;
            int palette = EnsurePalette();
            if (palette == 0) return;

            batchData.VerticesCount = 0;
            batchData.IndicesCount = 0;
            double hi = Math.Max(1.0, 2.0 * GuiElement.scaled(1));
            for (int i = 0; i < MaxParticles; i++)
            {
                if (!particles[i].Active) continue;
                var p = particles[i];
                double t = (now - p.Start) / 1000.0;
                if (p.Carve)
                {
                    if (t < 0) continue;
                    double life = 0.55;
                    if (t > life) { particles[i].Active = false; continue; }
                    double px = p.X + p.Vx * t;
                    double py = p.Y - p.B * t + 420.0 * t * t;
                    int size = (int)Math.Max(2, p.Size * (1.0 - t / life * p.K));
                    // Shade slot 9 is sh=24, i.e. the full un-darkened carve colour.
                    AppendClippedQuad(px, py, size, size,
                        p.PaletteBase * PaletteShadeSlots + 9);
                    AppendClippedQuad(px, py, size, hi, PaletteHighlightTexel);
                }
                else
                {
                    // Delayed shards remain at their original opaque cell until
                    // their start time; this keeps the whole panel covered.
                    if (t < 0) t = 0;
                    if (t > 0.78) { particles[i].Active = false; continue; }
                    double size = Math.Max(1.0, p.Size * (1.0 - t * p.K));
                    double px = p.X + p.Vx * t;
                    double py = p.Y + scatterFall * t * t - p.B * t;
                    // Opaque body until it disappears (no alpha fade); shade
                    // matches HTML shade(id, .65 + k*.55).
                    int sh = (int)Math.Floor((0.65 + p.K * 0.55) * 24.0);
                    if (sh < 15) sh = 15;
                    else if (sh > 28) sh = 28;
                    AppendClippedQuad(px, py, size, size,
                        p.PaletteBase * PaletteShadeSlots + (sh - 15));
                    AppendClippedQuad(px, py, size, hi, PaletteHighlightTexel);
                }
            }
            if (batchData.IndicesCount == 0) return;

            fxApi.Render.UpdateMesh(batchMesh, batchData);
            fxApi.Render.GlToggleBlend(true, EnumBlendMode.PremultipliedAlpha);
            // Disable any inherited GUI scissor so the batch can cover the full
            // framebuffer; PopScissor restores the caller's clip state.
            fxApi.Render.PushScissor(null);
            try
            {
                fxApi.Render.Render2DTexture(batchMesh, palette,
                    (float)screenX, (float)screenY, (float)screenW, (float)screenH, -220f);
            }
            finally
            {
                fxApi.Render.PopScissor();
                fxApi.Render.GlToggleBlend(true, EnumBlendMode.Standard);
            }
        }
    }
}
