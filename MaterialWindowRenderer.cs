using System;
using System.Collections.Generic;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    /// <summary>
    /// Cairo rendering for the #mat material window. The window texture leaves
    /// the preview viewport transparent so the live 3D texture can sit behind it.
    /// </summary>
    internal static class MaterialWindowRenderer
    {
        public const int StageW = 405, StageH = 365;

        private static void Fill(Context ctx, double x, double y, double w, double h,
            int r, int g, int b, double a = 1.0)
        {
            ctx.SetSourceRGBA(r / 255.0, g / 255.0, b / 255.0, a);
            ctx.Rectangle(x, y, w, h);
            ctx.Fill();
        }

        private static void Fill(Context ctx, MaterialRect r, int red, int green, int blue, double a = 1.0)
            => Fill(ctx, r.X, r.Y, r.W, r.H, red, green, blue, a);

        private static void Frame(Context ctx, MaterialRect r, double w, int red, int green, int blue, double a = 1.0)
        {
            ctx.SetSourceRGBA(red / 255.0, green / 255.0, blue / 255.0, a);
            ctx.LineWidth = w;
            ctx.Rectangle(r.X, r.Y, r.W, r.H);
            ctx.Stroke();
        }

        private static void SetFont(Context ctx, double size, bool bold, bool mono)
        {
            UiFonts.Select(ctx, mono, bold ? FontWeight.Bold : FontWeight.Normal);
            ctx.SetFontSize(size);
        }

        public static double TextWidth(Context ctx, string text, double size, bool bold, bool mono = false)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            SetFont(ctx, size, bold, mono);
            return ctx.TextExtents(text).Width;
        }

        public static string FitText(Context ctx, string text, double maxWidth, double size, bool bold, bool mono = false)
        {
            if (string.IsNullOrEmpty(text) || maxWidth <= 2) return "";
            if (TextWidth(ctx, text, size, bold, mono) <= maxWidth) return text;
            string ell = "…";
            int lo = 0, hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (TextWidth(ctx, text.Substring(0, mid) + ell, size, bold, mono) <= maxWidth) lo = mid;
                else hi = mid - 1;
            }
            return lo <= 0 ? ell : text.Substring(0, lo) + ell;
        }

        private static void DrawText(Context ctx, string text, double x, double centerY,
            double size, bool bold, int red, int green, int blue, bool mono = false, double a = 1.0)
        {
            if (string.IsNullOrEmpty(text)) return;
            SetFont(ctx, size, bold, mono);
            var ext = ctx.TextExtents(text);
            ctx.SetSourceRGBA(red / 255.0, green / 255.0, blue / 255.0, a);
            // Center the glyph ink box, not the baseline, so buttons and labels sit exactly centered.
            double baseline = centerY - ext.Height * 0.5 - ext.YBearing;
            ctx.MoveTo(x - ext.XBearing, baseline);
            ctx.ShowText(text);
        }

        private static void DrawTextRight(Context ctx, string text, double right, double centerY,
            double size, bool bold, int red, int green, int blue, bool mono = false, double a = 1.0)
        {
            double w = TextWidth(ctx, text, size, bold, mono);
            DrawText(ctx, text, right - w, centerY, size, bold, red, green, blue, mono, a);
        }

        private static void DrawButton(Context ctx, MaterialRect r, string text, string icon,
            double fontSize, bool bold, bool active, bool hover, bool disabled, bool primary,
            bool iconRight = false)
        {
            int bgR, bgG, bgB, brR, brG, brB, txtR, txtG, txtB, iconR, iconG, iconB;
            if (primary)
            {
                bgR = 216; bgG = 144; bgB = 72;
                brR = 18; brG = 30; brB = 33;
                txtR = 37; txtG = 25; txtB = 15;
                iconR = 54; iconG = 37; iconB = 26;
            }
            else if (active)
            {
                bgR = 40; bgG = 84; bgB = 79;
                brR = 119; brG = 211; brB = 178;
                txtR = 176; txtG = 255; txtB = 223;
                iconR = 176; iconG = 255; iconB = 223;
            }
            else
            {
                bgR = hover ? 58 : 56; bgG = hover ? 78 : 75; bgB = hover ? 80 : 79;
                brR = hover ? 134 : 18; brG = hover ? 211 : 30; brB = hover ? 188 : 33;
                txtR = 253; txtG = 240; txtB = 205;
                iconR = 150; iconG = 235; iconB = 205;
            }
            Fill(ctx, r, bgR, bgG, bgB);
            // inset highlights / lower shade
            if (primary)
            {
                Fill(ctx, r.X + 2, r.Y + 2, Math.Max(0, r.W - 4), 3, 255, 209, 151, 0.5);
                Fill(ctx, r.X + 2, r.Bottom - 7, Math.Max(0, r.W - 4), 5, 148, 86, 37, 0.75);
                Fill(ctx, r.X, r.Bottom + 1, r.W, 2, 16, 33, 35, 0.75);
            }
            else
            {
                Fill(ctx, r.X + 2, r.Y + 2, Math.Max(0, r.W - 4), 3, 255, 255, 255, active ? 0.08 : 0.12);
                Fill(ctx, r.X + 2, r.Bottom - 6, Math.Max(0, r.W - 4), 4, 0, 0, 0, 0.2);
                if (!active) Fill(ctx, r.X, r.Bottom + 1, r.W, 2, 16, 25, 28, 0.9);
                else Fill(ctx, r.X + 2, r.Bottom - 4, Math.Max(0, r.W - 4), 4, 20, 44, 43, 0.95);
            }
            Frame(ctx, new MaterialRect(r.X + 1, r.Y + 1, Math.Max(0, r.W - 2), Math.Max(0, r.H - 2)),
                2, brR, brG, brB);

            double requestedIcon = string.IsNullOrEmpty(icon) ? 0 : Math.Min(20, Math.Max(8, r.H - 12));
            var fit = SharedUi.FitButton(text, icon, r.W, r.H, fontSize, requestedIcon,
                9, 9, 4, (t, px) => TextWidth(ctx, t, px, bold));
            bool knownIcon = fit.HasIcon && VoxelIcons.IsKnown(icon);
            double iconDrawSize = knownIcon ? fit.IconPx * 0.85 : 0;
            double visualIconW = !fit.HasIcon ? 0
                : knownIcon ? iconDrawSize : TextWidth(ctx, icon, fit.FontPx, true);
            double insetShift = fit.HasIcon ? (fit.IconPx - visualIconW) * 0.25 : 0;
            double iconCx = r.X + fit.X0 + fit.IconPx * 0.5 - (iconRight ? 0 : insetShift);
            double tx = r.X + fit.TextX - (iconRight ? 0 : insetShift);
            if (fit.HasIcon && fit.HasText && iconRight)
            {
                tx = r.X + fit.X0 + insetShift;
                iconCx = tx + fit.TextWidth + fit.Gap + fit.IconPx * 0.5;
            }
            if (knownIcon)
                VoxelIcons.Draw(ctx, icon, iconCx, r.CenterY, iconDrawSize, iconR, iconG, iconB, 1.0);
            else if (fit.HasIcon && fit.IconPx > 0)
                DrawText(ctx, icon, iconCx - visualIconW * 0.5, r.CenterY, fit.FontPx, true, iconR, iconG, iconB);
            if (fit.HasText)
                SharedUi.DrawCompressedText(ctx, fit, tx, r.CenterY,
                    (dx, dy) => DrawText(ctx, text, dx, dy, fit.FontPx, bold, txtR, txtG, txtB));
            if (disabled)
                Fill(ctx, r, 36, 53, 57, 0.58);
        }

        private static double Clamp255(double v) => Math.Max(0, Math.Min(255, v));

        public static void DrawChip(Context ctx, MaterialRect r, byte[] rgb, bool outline = true)
        {
            rgb = rgb ?? new byte[] { 120, 130, 125 };
            Fill(ctx, r, rgb[0], rgb[1], rgb[2]);
            ctx.Save();
            ctx.Rectangle(r.X, r.Y, r.W, r.H);
            ctx.Clip();
            Fill(ctx, r.X, r.Y, r.W, 3, 255, 255, 255, 0x42 / 255.0);
            Fill(ctx, r.Right - 4, r.Y, 4, r.H, 0, 0, 0, 0.2);
            Fill(ctx, r.X, r.Bottom - 4, r.W, 4, 0, 0, 0, 0.2);
            ctx.Restore();
            if (outline) Frame(ctx, new MaterialRect(r.X - 1, r.Y - 1, r.W + 2, r.H + 2), 2, 16, 24, 25);
        }

        public static void DrawCube(Context ctx, MaterialRect r, byte[] rgb)
        {
            if (rgb == null)
            {
                DrawText(ctx, "—", r.X + r.W * 0.5 - 6, r.CenterY, 17, false, 178, 200, 192);
                return;
            }
            double sx = r.W / 32.0, sy = r.H / 36.0;
            void Poly(double[] pts, double factor)
            {
                ctx.NewPath();
                for (int i = 0; i < pts.Length; i += 2)
                {
                    double px = r.X + pts[i] * sx, py = r.Y + pts[i + 1] * sy;
                    if (i == 0) ctx.MoveTo(px, py); else ctx.LineTo(px, py);
                }
                ctx.ClosePath();
                ctx.SetSourceRGB(Clamp255(rgb[0] * factor) / 255.0,
                    Clamp255(rgb[1] * factor) / 255.0, Clamp255(rgb[2] * factor) / 255.0);
                ctx.Fill();
            }
            Poly(new double[] { 1, 9, 16, 1, 31, 9, 16, 17 }, 1.2);
            Poly(new double[] { 1, 9, 16, 17, 16, 35, 1, 27 }, 1.0);
            Poly(new double[] { 31, 9, 16, 17, 16, 35, 31, 27 }, 0.72);
            // highlights / lower shade matching the SVG cube
            Fill(ctx, r.X + 3 * sx, r.Y + 13 * sy, 5 * sx, 3 * sy, 255, 255, 255, 0.13);
            Fill(ctx, r.X + 9 * sx, r.Y + 23 * sy, 5 * sx, 3 * sy, 255, 255, 255, 0.13);
            Fill(ctx, r.X + 20 * sx, r.Y + 6 * sy, 5 * sx, 3 * sy, 255, 255, 255, 0.13);
            Fill(ctx, r.X + 18 * sx, r.Y + 22 * sy, 6 * sx, 3 * sy, 0, 0, 0, 0.13);
            Fill(ctx, r.X + 9 * sx, r.Y + 17 * sy, 5 * sx, 3 * sy, 0, 0, 0, 0.13);
        }

        private static void DrawChevronDown(Context ctx, MaterialRect r, int red, int green, int blue)
        {
            double cx = r.CenterX, cy = r.CenterY;
            ctx.NewPath();
            ctx.MoveTo(cx - 5, cy - 3);
            ctx.LineTo(cx + 5, cy - 3);
            ctx.LineTo(cx, cy + 4);
            ctx.ClosePath();
            ctx.SetSourceRGB(red / 255.0, green / 255.0, blue / 255.0);
            ctx.Fill();
        }

        public static void DrawStage(Context ctx, int w, int h)
        {
            using (var bg = new LinearGradient(w * 0.5, 0, w * 0.5, h))
            {
                bg.AddColorStop(0, new Color(0x34 / 255.0, 0x4c / 255.0, 0x4b / 255.0));
                bg.AddColorStop(0.55, new Color(0x24 / 255.0, 0x3a / 255.0, 0x39 / 255.0));
                bg.AddColorStop(1, new Color(0x12 / 255.0, 0x20 / 255.0, 0x23 / 255.0));
                ctx.SetSource(bg);
                ctx.Rectangle(0, 0, w, h);
                ctx.Fill();
            }
            // soft center glow
            using (var glow = new RadialGradient(w * 0.5, h * 0.46, 10, w * 0.5, h * 0.46, Math.Max(w, h) * 0.62))
            {
                glow.AddColorStop(0, new Color(0x7e / 255.0, 0xca / 255.0, 0xb8 / 255.0, 0.13));
                glow.AddColorStop(1, new Color(0x7e / 255.0, 0xca / 255.0, 0xb8 / 255.0, 0.0));
                ctx.SetSource(glow);
                ctx.Rectangle(0, 0, w, h);
                ctx.Fill();
            }
            ctx.SetSourceRGBA(0x7e / 255.0, 0xca / 255.0, 0xb8 / 255.0, 0x09 / 255.0);
            ctx.LineWidth = 1;
            for (double x = 0; x <= w; x += 24)
            {
                ctx.MoveTo(Math.Floor(x) + 0.5, 0);
                ctx.LineTo(Math.Floor(x) + 0.5, h);
            }
            for (double y = 0; y <= h; y += 24)
            {
                ctx.MoveTo(0, Math.Floor(y) + 0.5);
                ctx.LineTo(w, Math.Floor(y) + 0.5);
            }
            ctx.Stroke();
        }

        private static void DrawScrollbar(Context ctx, MaterialRect track, MaterialRect thumb)
        {
            SharedUi.DrawCairoThinScrollbar(ctx, track.CenterX, track.Y, track.H,
                thumb.Y, thumb.H, 4);
        }

        private static void DrawCornerMarks(Context ctx, double w, double h)
        {
            double s = 24;
            double[] poly = { 0, 0, 100, 0, 100, 20, 40, 20, 40, 40, 20, 40, 20, 100, 0, 100 };
            // top-left (native), top-right (mirrored), bottom-right (rotated), bottom-left (rotated/mirrored)
            ctx.Save();
            ctx.Translate(12, 12);
            ctx.NewPath();
            for (int i = 0; i < poly.Length; i += 2)
            {
                double px = (poly[i] / 100.0 - 0.5) * s, py = (poly[i + 1] / 100.0 - 0.5) * s;
                if (i == 0) ctx.MoveTo(px, py); else ctx.LineTo(px, py);
            }
            ctx.ClosePath();
            ctx.SetSourceRGB(0x96 / 255.0, 0xc9 / 255.0, 0xb5 / 255.0);
            ctx.Fill();
            ctx.Restore();
            ctx.Save();
            ctx.Translate(w - 12, 12);
            ctx.Scale(-1, 1);
            ctx.NewPath();
            for (int i = 0; i < poly.Length; i += 2)
            {
                double px = (poly[i] / 100.0 - 0.5) * s, py = (poly[i + 1] / 100.0 - 0.5) * s;
                if (i == 0) ctx.MoveTo(px, py); else ctx.LineTo(px, py);
            }
            ctx.ClosePath();
            ctx.SetSourceRGB(0x96 / 255.0, 0xc9 / 255.0, 0xb5 / 255.0);
            ctx.Fill();
            ctx.Restore();
            ctx.Save();
            ctx.Translate(w - 12, h - 12);
            ctx.Rotate(Math.PI);
            ctx.NewPath();
            for (int i = 0; i < poly.Length; i += 2)
            {
                double px = (poly[i] / 100.0 - 0.5) * s, py = (poly[i + 1] / 100.0 - 0.5) * s;
                if (i == 0) ctx.MoveTo(px, py); else ctx.LineTo(px, py);
            }
            ctx.ClosePath();
            ctx.SetSourceRGB(0x96 / 255.0, 0xc9 / 255.0, 0xb5 / 255.0);
            ctx.Fill();
            ctx.Restore();
            ctx.Save();
            ctx.Translate(12, h - 12);
            ctx.Rotate(-Math.PI / 2);
            ctx.Scale(-1, 1);
            ctx.NewPath();
            for (int i = 0; i < poly.Length; i += 2)
            {
                double px = (poly[i] / 100.0 - 0.5) * s, py = (poly[i + 1] / 100.0 - 0.5) * s;
                if (i == 0) ctx.MoveTo(px, py); else ctx.LineTo(px, py);
            }
            ctx.ClosePath();
            ctx.SetSourceRGB(0x96 / 255.0, 0xc9 / 255.0, 0xb5 / 255.0);
            ctx.Fill();
            ctx.Restore();
        }

        public static void DrawWindow(Context ctx, MaterialWindowController c, MaterialWindowLayout l,
            int blockCount)
        {
            var s = c.Strings;
            if (l.Embedded)
            {
                // Page sits inside the browser shell: flat panel fill, compact row with Back.
                Fill(ctx, l.Window, 0x24, 0x35, 0x39);
                bool hoverBack = l.BackButton.Contains(c.MouseX, c.MouseY);
                DrawButton(ctx, l.BackButton, s.Back, "‹", 13, true, false, hoverBack, false, false);
                double titleY = l.Header.CenterY;
                double titleX = l.BackButton.Right + 12;
                DrawText(ctx, s.Title, titleX, titleY, 18, true, 253, 240, 205);
                double titleW = TextWidth(ctx, s.Title, 18, true);
                double lineX = titleX + titleW + 10;
                Fill(ctx, lineX, titleY - 10, 2, 20, 0x52, 0x70, 0x6e);
                string file = string.IsNullOrWhiteSpace(c.ModelName)
                    ? $"{blockCount} " + (s.Russian ? "бл." : "blk.")
                    : $"{c.ModelName}  ·  {s.FileBlocks(blockCount)}";
                double fileX = lineX + 12;
                double fileMax = l.Header.Right - fileX;
                if (fileMax > 2)
                {
                    string fitFile = TextWidth(ctx, file, 15, false, true) <= fileMax
                        ? file : FitText(ctx, file, fileMax, 15, false, true);
                    DrawText(ctx, fitFile, fileX, titleY, 15, false, 212, 228, 220, true);
                }
            }
            else
            {
                // shell + header
                Fill(ctx, l.Window, 0x24, 0x35, 0x39);
                Frame(ctx, new MaterialRect(2, 2, l.PageW - 4, l.PageH - 4), 4, 0x10, 0x16, 0x19);
                Fill(ctx, 4, 4, l.PageW - 8, 4, 0x54, 0x64, 0x63);
                Fill(ctx, 4, l.PageH - 9, l.PageW - 8, 5, 0x17, 0x23, 0x28);
                DrawCornerMarks(ctx, l.PageW, l.PageH);

                // header: real mod logo is drawn over this texture; no fallback backdrop
                double titleY = l.Header.Y + 2 + 66 * 0.5;
                double titleX = l.Logo.Right + 9;
                DrawText(ctx, s.Title, titleX, titleY, 24, true, 253, 240, 205);
                double titleW = TextWidth(ctx, s.Title, 24, true);
                double lineX = titleX + titleW + 10;
                Fill(ctx, lineX, titleY - 12, 2, 24, 0x52, 0x70, 0x6e);
                string file = string.IsNullOrWhiteSpace(c.ModelName)
                    ? $"{blockCount} " + (s.Russian ? "бл." : "blk.")
                    : $"{c.ModelName}  ·  {s.FileBlocks(blockCount)}";
                double fileX = lineX + 2 + 17;
                double fileMax = l.CloseButton.X - 12 - fileX;
                if (fileMax > 2)
                {
                    string fitFile = TextWidth(ctx, file, 17, false, true) <= fileMax
                        ? file : FitText(ctx, file, fileMax, 17, false, true);
                    DrawText(ctx, fitFile, fileX, titleY, 17, false, 212, 228, 220, true);
                }
                bool hoverClose = l.CloseButton.Contains(c.MouseX, c.MouseY);
                DrawButton(ctx, l.CloseButton, "", "x", 16, true, false, hoverClose, false, false);
            }

            // autopick toolbar
            Fill(ctx, l.Toolbar, 0x1a, 0x2a, 0x2d);
            Frame(ctx, new MaterialRect(l.Toolbar.X + 1, l.Toolbar.Y + 1, l.Toolbar.W - 2, l.Toolbar.H - 2), 2, 0x11, 0x1c, 0x1f);
            Fill(ctx, l.Toolbar.X + 2, l.Toolbar.Bottom - 1, l.Toolbar.W - 4, 1, 0x46, 0x5b, 0x5c);
            DrawText(ctx, s.AutoPick, l.Toolbar.X + 14, l.Toolbar.CenterY, 16, true, 255, 233, 187);
            DrawButton(ctx, l.AutoInvButton, s.FromInventory, "blocks", 15, true, c.Source == "inventory",
                l.AutoInvButton.Contains(c.MouseX, c.MouseY), false, false);
            DrawButton(ctx, l.AutoAllButton, s.FromAllBlocks, "cube", 15, true, c.Source == "all",
                l.AutoAllButton.Contains(c.MouseX, c.MouseY), false, false);
            bool complete = c.IsComplete;
            string status = s.Assigned(c.CompleteCount, c.Count);
            double statRight = l.Toolbar.Right - 14;
            if (complete)
            {
                double statusX = statRight - TextWidth(ctx, status, 14, false);
                VoxelIcons.Draw(ctx, "check", statusX - 13, l.Toolbar.CenterY, 15, 150, 235, 205, 1.0);
            }
            DrawTextRight(ctx, status, statRight, l.Toolbar.CenterY, 14, false,
                complete ? 150 : 255, complete ? 235 : 193, complete ? 205 : 115);

            bool popup = c.EditRow >= 0;
            if (!popup) DrawTable(ctx, c, l);

            // Preview panel is a transparent hole in this texture; stage + model render behind.
            DrawPreviewChrome(ctx, c, l);

            DrawNeeds(ctx, c, l);
            DrawFooter(ctx, c, l);

            if (popup) DrawPopup(ctx, c, l);
        }

        private static void DrawTable(Context ctx, MaterialWindowController c, MaterialWindowLayout l)
        {
            // headings
            double reserve = l.RowOverflow ? 12 : 0;
            double innerX = l.Table.X + 12, innerW = l.Table.W - 24 - reserve;
            double hy = l.RowViewport.Y - 9;
            if (l.Compact)
            {
                double maxW = Math.Max(30, innerW * 0.42);
                string colorH = FitText(ctx, l.Strings.ColorHeading, maxW, 13, false);
                string blockH = FitText(ctx, l.Strings.BlockHeading,
                    Math.Max(30, innerX + 10 + innerW - 6 - (innerX + maxW + 8)), 13, false);
                DrawText(ctx, colorH, innerX + 10, hy, 13, false, 197, 216, 210);
                DrawText(ctx, blockH, innerX + maxW + 18, hy, 13, false, 197, 216, 210);
            }
            else
            {
                var cols = MaterialWindowLayout.BindingColumns(l.BindingRect(0, 0));
                DrawText(ctx, FitText(ctx, l.Strings.ColorHeading, cols.Color.W, 14, false),
                    cols.Color.X, hy, 14, false, 197, 216, 210);
                DrawText(ctx, FitText(ctx, l.Strings.BlockHeading, cols.Pick.W, 14, false),
                    cols.Pick.X, hy, 14, false, 197, 216, 210);
                string need = FitText(ctx, l.Strings.NeedHeading, cols.Qty.W, 14, false);
                double nw = TextWidth(ctx, need, 14, false);
                DrawText(ctx, need, cols.Qty.X + (cols.Qty.W - nw) * 0.5, hy, 14, false, 197, 216, 210);
            }

            int rows = c.Count;
            if (rows == 0)
                DrawText(ctx, l.Strings.NothingFound, l.RowViewport.X + 12, l.RowViewport.Y + 18,
                    14, false, 178, 200, 192);
            ctx.Save();
            ctx.Rectangle(l.RowViewport.X, l.RowViewport.Y, l.RowViewport.W, l.RowViewport.H);
            ctx.Clip();
            for (int row = 0; row < rows; row++)
            {
                var b = l.BindingRect(row, c.RowScroll);
                if (b.Bottom < l.RowViewport.Y || b.Y > l.RowViewport.Bottom) continue;
                DrawBinding(ctx, c, l, row, b);
            }
            ctx.Restore();
            if (l.RowOverflow)
            {
                var thumb = MaterialWindowLayout.Thumb(l.RowScrollbar, c.RowScroll, l.MaxRowScroll,
                    l.RowContentH, l.RowViewport.H);
                DrawScrollbar(ctx, l.RowScrollbar, thumb);
            }
        }

        private static void DrawBinding(Context ctx, MaterialWindowController c, MaterialWindowLayout l,
            int row, MaterialRect b)
        {
            bool hover = c.HoverRow == row;
            Fill(ctx, b, hover ? 0x37 : 0x2e, hover ? 0x4e : 0x41, hover ? 0x50 : 0x45);
            Fill(ctx, b.X + 2, b.Y + 2, Math.Max(0, b.W - 4), 2, 0x43, 0x56, 0x5b);
            Frame(ctx, new MaterialRect(b.X + 1, b.Y + 1, Math.Max(0, b.W - 2), Math.Max(0, b.H - 2)), 2, 0x11, 0x1f, 0x22);
            Fill(ctx, b.X + 1, b.Bottom + 1, Math.Max(0, b.W - 2), 1, 0x45, 0x5c, 0x5b);
            var cols = MaterialWindowLayout.BindingColumns(b);
            byte[] rgb = c.PaletteColor(row);
            byte pIdx = c.UsedIndices[row];

            DrawChip(ctx, cols.Swatch, rgb);
            string hex = FitText(ctx, MaterialWindowController.Hex(rgb), cols.Hex.W, 16, true, true);
            DrawText(ctx, hex, cols.Hex.X, cols.Hex.CenterY, 16, true, 255, 234, 190, true);
            string colorLabel = FitText(ctx, l.Strings.ColorNumber(row + 1), cols.ColorLabel.W, 13, false);
            DrawText(ctx, colorLabel, cols.ColorLabel.X, cols.ColorLabel.CenterY, 13, false, 178, 200, 192);

            string code = c.DraftCodes[row];
            bool pickHover = hover && c.HoverPick;
            var pick = cols.Pick;
            Fill(ctx, pick, 0x18, 0x27, 0x2a);
            Fill(ctx, pick.X + 2, pick.Y + 2, Math.Max(0, pick.W - 4), 3, 0x10, 0x19, 0x1c);
            Frame(ctx, new MaterialRect(pick.X + 1, pick.Y + 1, Math.Max(0, pick.W - 2), Math.Max(0, pick.H - 2)),
                2, pickHover ? 0x86 : 0x12, pickHover ? 0xd3 : 0x1e, pickHover ? 0xbc : 0x21);
            Fill(ctx, pick.X + 1, pick.Bottom + 1, Math.Max(0, pick.W - 2), 2, 0x51, 0x64, 0x63);
            DrawCube(ctx, cols.Cube, string.IsNullOrEmpty(code) ? null : c.ColorForCode(code));
            string label = string.IsNullOrEmpty(code) ? l.Strings.PickBlock : c.ResolveName(code);
            double textX = cols.Cube.Right + 9;
            double textMax = Math.Max(10, cols.Arrow.X - 6 - textX);
            label = FitText(ctx, label, textMax, 14, false);
            DrawText(ctx, label, textX, pick.CenterY, 14, false,
                string.IsNullOrEmpty(code) ? 255 : 241, string.IsNullOrEmpty(code) ? 193 : 236,
                string.IsNullOrEmpty(code) ? 115 : 225);
            DrawChevronDown(ctx, cols.Arrow, 150, 235, 205);

            int qty = c.ColorBlockCounts.TryGetValue(pIdx, out int q) ? q : 0;
            double qtyPx = cols.QtyText.W < 50 ? 15 : 18;
            string qtyText = FitText(ctx, "×" + qty, cols.QtyText.W, qtyPx, true, true);
            double qw = TextWidth(ctx, qtyText, qtyPx, true, true);
            DrawText(ctx, qtyText, cols.QtyText.CenterX - qw * 0.5, cols.QtyText.CenterY, qtyPx, true,
                241, 236, 225, true);

            DrawButton(ctx, cols.ClearButton, "", "x", 14, true, false,
                c.MouseX >= cols.ClearButton.X && c.MouseX <= cols.ClearButton.Right &&
                c.MouseY >= cols.ClearButton.Y && c.MouseY <= cols.ClearButton.Bottom, false, false);
        }

        private static void DrawPreviewChrome(Context ctx, MaterialWindowController c, MaterialWindowLayout l)
        {
            // Punch the transparent viewport, keeping the inset border and all overlays.
            ctx.Save();
            ctx.Operator = Operator.Clear;
            ctx.Rectangle(l.PreviewInner.X, l.PreviewInner.Y, l.PreviewInner.W, l.PreviewInner.H);
            ctx.Fill();
            ctx.Restore();

            var p = l.Preview;
            Frame(ctx, new MaterialRect(p.X + 1, p.Y + 1, p.W - 2, p.H - 2), 2, 0x10, 0x18, 0x1b);
            Fill(ctx, p.X + 2, p.Bottom - 1, p.W - 4, 2, 0x50, 0x61, 0x60);
            // inner inset shadow
            Fill(ctx, l.PreviewInner.X, l.PreviewInner.Y, l.PreviewInner.W, 3, 0, 0, 0, 0.2);
            Fill(ctx, l.PreviewInner.X, l.PreviewInner.Bottom - 3, l.PreviewInner.W, 3, 0, 0, 0, 0.16);

            DrawText(ctx, c.Strings.Preview, p.X + 15, p.Y + 15 + 9, 16, true, 255, 234, 189);
            bool hovSpin = l.AutoSpinButton.Contains(c.MouseX, c.MouseY);
            bool hovHome = l.HomeButton.Contains(c.MouseX, c.MouseY);
            DrawButton(ctx, l.AutoSpinButton, "", "rotate", 14, true, c.AutoSpin, hovSpin, false, false);
            DrawButton(ctx, l.HomeButton, "", "home", 14, true, false, hovHome, false, false);

            if (!string.IsNullOrEmpty(c.TrialCode) && c.EditRow >= 0 && c.EditRow < c.Count)
            {
                string compare = c.Strings.Compare(c.ResolveName(c.TrialCode));
                compare = FitText(ctx, compare, Math.Max(80, p.W - 48), 14, false);
                double tw = TextWidth(ctx, compare, 14, false);
                double boxW = tw + 20, boxH = 28;
                var box = new MaterialRect(p.CenterX - boxW * 0.5, p.Bottom - 49 - boxH, boxW, boxH);
                Fill(ctx, box, 0x10, 0x21, 0x23, 0xed / 255.0);
                DrawText(ctx, compare, box.X + 10, box.CenterY, 14, false, 155, 236, 205);
            }

            // bottom row
            if (VoxelIcons.IsKnown("mouse"))
                VoxelIcons.Draw(ctx, "mouse", l.MouseHint.X + 10, l.MouseHint.CenterY, 17, 178, 200, 192);
            string rotate = FitText(ctx, c.Strings.RotateMouse, Math.Max(20, l.MouseHint.W - 26), 14, false);
            DrawText(ctx, rotate, l.MouseHint.X + 26, l.MouseHint.CenterY, 14, false, 178, 200, 192);
            DrawButton(ctx, l.ZoomMinus, "−", null, 17, true, false,
                l.ZoomMinus.Contains(c.MouseX, c.MouseY), false, false);
            DrawButton(ctx, l.RulerButton, "", "ruler", 13, true, c.StageView.Ruler,
                l.RulerButton.Contains(c.MouseX, c.MouseY), false, false);
            SharedUi.DrawZoomPercent(ctx, l.ZoomMag.CenterX, l.ZoomMag.CenterY,
                (int)Math.Round(c.EffectivePreviewScale(l.PreviewSquare.W) * 100), 1.0);
            DrawButton(ctx, l.ZoomPlus, "+", null, 17, true, false,
                l.ZoomPlus.Contains(c.MouseX, c.MouseY), false, false);
        }

        private static void DrawNeeds(Context ctx, MaterialWindowController c, MaterialWindowLayout l)
        {
            var n = l.Needs;
            Fill(ctx, n, 0x17, 0x23, 0x26);
            Fill(ctx, n.X + 2, n.Y + 2, n.W - 4, 3, 0, 0, 0, 0.2);
            Frame(ctx, new MaterialRect(n.X + 1, n.Y + 1, n.W - 2, n.H - 2), 2, 0x10, 0x18, 0x1b);
            Fill(ctx, n.X + 1, n.Bottom + 1, n.W - 2, 2, 0x50, 0x61, 0x60);
            double innerX = n.X + 15;
            double innerW = n.W - 30;
            double headerY = n.Y + 2 + 10 + 9.5;
            DrawText(ctx, c.Strings.Needs, innerX, headerY, 16, true, 255, 231, 181);
            double strongW = TextWidth(ctx, c.Strings.Needs, 16, true);
            int total = 0;
            foreach (var e in l.Supplies) total += e.Need;
            string totalText = c.Strings.MaterialsUnit(total);
            string needHave = c.Strings.NeedHave;
            double needHaveW = TextWidth(ctx, needHave, 14, false);
            double totalMax = Math.Max(20, innerX + innerW - needHaveW - 12 - (innerX + strongW + 10));
            string totalFit = FitText(ctx, totalText, totalMax, 14, false);
            DrawText(ctx, totalFit, innerX + strongW + 10, headerY, 14, false, 150, 235, 205);
            DrawTextRight(ctx, needHave, innerX + innerW, headerY, 14, false, 178, 200, 192);

            double supplyY = l.SupplyViewport.Y + 2;
            if (l.Supplies.Count == 0)
            {
                DrawText(ctx, c.Strings.PickMaterials, innerX, supplyY + 10, 14, false, 178, 200, 192);
                return;
            }
            const double itemW = MaterialWindowLayout.SupplyItemW;
            const double itemGap = MaterialWindowLayout.SupplyGap;
            ctx.Save();
            ctx.Rectangle(l.SupplyViewport.X, l.SupplyViewport.Y, l.SupplyViewport.W, l.SupplyViewport.H);
            ctx.Clip();
            for (int i = 0; i < l.Supplies.Count; i++)
            {
                var e = l.Supplies[i];
                double x = l.SupplyViewport.X + i * (itemW + itemGap) - c.SupplyScroll;
                if (x + itemW < l.SupplyViewport.X - 1 || x > l.SupplyViewport.Right + 1) continue;
                var cube = new MaterialRect(x, supplyY - 2, 32, 36);
                DrawCube(ctx, cube, e.Color);
                double tx = cube.Right + 10;
                double maxW = Math.Max(8, x + itemW - tx);
                string name = FitText(ctx, e.Name, maxW, 15, false);
                DrawText(ctx, name, tx, supplyY + 8, 15, false, 241, 236, 225);
                bool enough = e.Have >= e.Need;
                string haveText = $"{e.Need} / {e.Have}" + (enough ? "" : $"  −{e.Need - e.Have}");
                double iconReserve = enough ? 18 : 0;
                haveText = FitText(ctx, haveText, Math.Max(8, maxW - iconReserve), 14, false);
                DrawText(ctx, haveText, tx, supplyY + 26, 14, false,
                    enough ? 150 : 255, enough ? 235 : 193, enough ? 205 : 115);
                if (enough)
                {
                    double hw = TextWidth(ctx, haveText, 14, false);
                    VoxelIcons.Draw(ctx, "check", tx + hw + 9, supplyY + 26, 13, 150, 235, 205, 1.0);
                }
                if (i < l.Supplies.Count - 1 && x + itemW + itemGap * 0.5 <= l.SupplyViewport.Right)
                    Fill(ctx, x + itemW + itemGap * 0.5, supplyY, 1, 38, 0x3b, 0x55, 0x58);
            }
            ctx.Restore();
            if (!l.SupplyOverflow) return;
            bool canLeft = c.SupplyScroll > 0.01;
            bool canRight = c.SupplyScroll < l.MaxSupplyScroll - 0.01;
            DrawButton(ctx, l.SupplyLeftButton, "‹", null, 19, true, false,
                l.SupplyLeftButton.Contains(c.MouseX, c.MouseY), !canLeft, false);
            DrawButton(ctx, l.SupplyRightButton, "›", null, 19, true, false,
                l.SupplyRightButton.Contains(c.MouseX, c.MouseY), !canRight, false);
            var thumb = MaterialWindowLayout.HorizontalThumb(l.SupplyScrollbar, c.SupplyScroll,
                l.MaxSupplyScroll, l.MaxSupplyScroll + l.SupplyViewport.W, l.SupplyViewport.W);
            DrawHorizontalScrollbar(ctx, l.SupplyScrollbar, thumb.X, thumb.W);
        }

        private static void DrawHorizontalScrollbar(Context ctx, MaterialRect track, double thumbX, double thumbW)
        {
            if (track.W <= 1 || track.H <= 1) return;
            ctx.Save();
            ctx.Translate(track.X, track.CenterY);
            ctx.Rotate(-Math.PI / 2);
            SharedUi.DrawCairoThinScrollbar(ctx, 0, 0, track.W, thumbX - track.X, thumbW, track.H);
            ctx.Restore();
        }

        private static void DrawFooter(Context ctx, MaterialWindowController c, MaterialWindowLayout l)
        {
            var s = c.Strings;
            bool canApply = c.IsComplete;
            DrawButton(ctx, l.GuideButton, s.Guide, null, 18, true, false,
                l.GuideButton.Contains(c.MouseX, c.MouseY), false, false);
            DrawButton(ctx, l.ApplyButton, s.Apply, "cube", 18, true, false,
                l.ApplyButton.Contains(c.MouseX, c.MouseY), !canApply, true, true);

            int lack = 0;
            foreach (var e in l.Supplies) lack += Math.Max(0, e.Need - e.Have);
            string note;
            bool warn;
            if (!c.IsComplete) { note = s.NoteIncomplete; warn = true; }
            else if (lack > 0) { note = s.NoteLack(lack); warn = true; }
            else { note = s.NoteAllAvailable; warn = false; }
            double noteX = l.Note.X;
            if (!warn)
            {
                VoxelIcons.Draw(ctx, "check", noteX + 7, l.Footer.CenterY, 14, 150, 235, 205, 1.0);
                noteX += 18;
            }
            string fit = FitText(ctx, note, Math.Max(0, l.Note.Right - noteX), 14, false);
            DrawText(ctx, fit, noteX, l.Footer.CenterY, 14, false,
                warn ? 255 : 150, warn ? 193 : 235, warn ? 115 : 205);
        }

        private static void DrawSearchField(Context ctx, MaterialWindowController c, MaterialRect r)
        {
            bool focused = c.SearchOpen && c.BlockSearchFocused;
            Fill(ctx, r, 0x13, 0x1e, 0x21);
            Fill(ctx, r.X + 2, r.Y + 2, Math.Max(0, r.W - 4), 2, 0, 0, 0, 0.25);
            Frame(ctx, new MaterialRect(r.X + 1, r.Y + 1, Math.Max(0, r.W - 2), Math.Max(0, r.H - 2)),
                focused ? 2 : 1, focused ? 0x96 : 0x1a, focused ? 0xc9 : 0x2e, focused ? 0xb5 : 0x31);
            string query = c.SearchText ?? "";
            double textX = r.X + 10;
            double textMax = Math.Max(4, r.W - 20 - (focused ? 6 : 0));
            if (query.Length == 0)
            {
                string hint = FitText(ctx, c.Strings.SearchPlaceholder ?? "", textMax, 14, false);
                DrawText(ctx, hint, textX, r.CenterY, 14, false, 150, 171, 166);
                if (focused)
                {
                    double emptyCaretX = Math.Min(r.Right - 8, textX + 2);
                    Fill(ctx, emptyCaretX, r.Y + 9, 2, Math.Max(2, r.H - 18), 0x96, 0xc9, 0xb5);
                }
                return;
            }
            string text = FitText(ctx, query, textMax, 15, false);
            DrawText(ctx, text, textX, r.CenterY, 15, false, 241, 236, 225);
            if (!focused) return;
            double caretX = Math.Min(r.Right - 8, textX + TextWidth(ctx, text, 15, false) + 2);
            Fill(ctx, caretX, r.Y + 9, 2, Math.Max(2, r.H - 18), 0x96, 0xc9, 0xb5);
        }

        private static void DrawPopup(Context ctx, MaterialWindowController c, MaterialWindowLayout l)
        {
            var p = l.Popup;
            Fill(ctx, p, 0x19, 0x2a, 0x2d);
            Fill(ctx, p.X + 2, p.Y + 2, p.W - 4, 2, 0x57, 0x70, 0x71);
            Frame(ctx, new MaterialRect(p.X + 1, p.Y + 1, p.W - 2, p.H - 2), 2, 0x10, 0x1a, 0x1c);

            byte[] rgb = c.PaletteColor(c.EditRow);
            var chip = new MaterialRect(l.PopupInner.X, l.PopupInner.Y, 38, 38);
            DrawChip(ctx, chip, rgb);
            double titleY = l.PopupInner.Y + 19;
            string hex = MaterialWindowController.Hex(rgb);
            DrawText(ctx, c.Strings.BlockFor(hex), chip.Right + 10, titleY, 16, true, 253, 240, 205);
            DrawButton(ctx, l.PopupClose, "", "x", 14, true, false,
                l.PopupClose.Contains(c.MouseX, c.MouseY), false, false);
            DrawButton(ctx, l.PopupFavButton, "", c.BlockFilter.OnlyFavorites ? "starfill" : "star",
                14, true, c.BlockFilter.OnlyFavorites,
                l.PopupFavButton.Contains(c.MouseX, c.MouseY), false, false);
            DrawButton(ctx, l.PopupSortButton, "", "sort", 14, true, c.BlockFilter.SortDescending,
                l.PopupSortButton.Contains(c.MouseX, c.MouseY), false, false);
            DrawSearchField(ctx, c, l.PopupSearch);

            var filtered = c.FilteredChoices();
            if (filtered.Count == 0)
            {
                DrawText(ctx, c.Strings.NothingFound, l.Choices.X, l.Choices.Y + 10, 14, false, 178, 200, 192);
                return;
            }
            ctx.Save();
            ctx.Rectangle(l.Choices.X, l.Choices.Y, l.Choices.W, l.Choices.H);
            ctx.Clip();
            string selected = c.DraftCodes[c.EditRow];
            for (int i = 0; i < filtered.Count; i++)
            {
                var rect = l.ChoiceRect(i, c.ChoiceScroll);
                if (rect.Bottom < l.Choices.Y || rect.Y > l.Choices.Bottom) continue;
                var choice = filtered[i];
                bool active = string.Equals(choice.Code, selected, StringComparison.OrdinalIgnoreCase);
                bool hover = i == c.HoverChoice;
                int bgR = active ? 0x28 : (hover ? 0x42 : 0x38);
                int bgG = active ? 0x54 : (hover ? 0x5d : 0x4b);
                int bgB = active ? 0x4f : (hover ? 0x5d : 0x4f);
                Fill(ctx, rect, bgR, bgG, bgB);
                Fill(ctx, rect.X + 2, rect.Y + 2, Math.Max(0, rect.W - 4), 3, 255, 255, 255, active ? 0.08 : 0.12);
                Fill(ctx, rect.X + 2, rect.Bottom - 6, Math.Max(0, rect.W - 4), 4, 0, 0, 0, 0.2);
                if (!active) Fill(ctx, rect.X, rect.Bottom + 1, rect.W, 2, 16, 25, 28, 0.9);
                int brR = active ? 0x77 : (hover ? 0x86 : 0x12);
                int brG = active ? 0xd3 : (hover ? 0xd3 : 0x1e);
                int brB = active ? 0xb2 : (hover ? 0xbc : 0x21);
                Frame(ctx, new MaterialRect(rect.X + 1, rect.Y + 1, rect.W - 2, rect.H - 2), 2, brR, brG, brB);
                bool narrowChoice = rect.W < 180;
                double cubeW = narrowChoice ? 24 : 32, cubeH = narrowChoice ? 28 : 36;
                var cube = new MaterialRect(rect.X + (narrowChoice ? 7 : 9),
                    rect.CenterY - cubeH * 0.5, cubeW, cubeH);
                DrawCube(ctx, cube, c.ColorForCode(choice.Code));
                double tx = cube.Right + (narrowChoice ? 7 : 9);
                var star = MaterialWindowLayout.ChoiceStarRect(rect);
                double tw = Math.Max(8, star.X - 4 - tx);
                string name = FitText(ctx, choice.Name, tw, 15, false);
                DrawText(ctx, name, tx, rect.CenterY - 9, 15, false,
                    active ? 176 : 241, active ? 255 : 236, active ? 223 : 225);
                string sub = choice.Have > 0 ? c.Strings.InStock(choice.Have) : c.Strings.NotInStock;
                sub = FitText(ctx, sub, tw, 13, false);
                DrawText(ctx, sub, tx, rect.CenterY + 10, 13, false, 178, 200, 192);
                bool favorite = c.IsBlockFavorite(choice.Code);
                DrawButton(ctx, star, "", favorite ? "starfill" : "star", 12, true, favorite,
                    star.Contains(c.MouseX, c.MouseY), false, false);
            }
            ctx.Restore();
            if (l.ChoiceOverflow)
            {
                var thumb = MaterialWindowLayout.Thumb(l.ChoiceScrollbar, c.ChoiceScroll, l.MaxChoiceScroll,
                    l.ChoiceContentH, l.Choices.H);
                DrawScrollbar(ctx, l.ChoiceScrollbar, thumb);
            }
        }
    }

    internal sealed class MaterialBlockSearchInput : GuiElementTextInput
    {
        public string Placeholder;
        public bool Hidden;
        private readonly Action<bool> focusChanged;

        public MaterialBlockSearchInput(ICoreClientAPI capi, ElementBounds bounds,
            Action<string> onChanged, CairoFont font, Action<bool> focusChanged = null)
            : base(capi, bounds, onChanged, font) { this.focusChanged = focusChanged; }

        public override double DrawOrder => 300.0;

        public override void OnFocusGained()
        {
            base.OnFocusGained();
            if (!Hidden) focusChanged?.Invoke(true);
        }

        public override void OnFocusLost()
        {
            base.OnFocusLost();
            focusChanged?.Invoke(false);
        }

        public override void RenderInteractiveElements(float deltaTime)
        {
            if (Hidden) return;
            base.RenderInteractiveElements(deltaTime);
        }

        public override void OnMouseDown(ICoreClientAPI api, MouseEvent args)
        {
            if (Hidden) return;
            base.OnMouseDown(api, args);
        }
    }

    /// <summary>Hosts the shared GuiElementTextInput for the per-color block picker.</summary>
    internal static class MaterialWindowBlockSearch
    {
        public const string Key = "materialSearch";

        public static MaterialBlockSearchInput Add(GuiComposer comp, ICoreClientAPI capi,
            MaterialWindowController controller, double yOffset = 0)
        {
            if (comp == null || capi == null || controller == null) return null;
            var rect = controller.PopupSearchRect;
            var bounds = ElementBounds.Fixed(rect.X, yOffset + rect.Y,
                Math.Max(1, rect.W), Math.Max(1, rect.H));
            var input = new MaterialBlockSearchInput(capi, bounds, controller.OnSearchChanged,
                UiFonts.Apply(CairoFont.TextInput()), controller.SetBlockSearchFocused);
            comp.AddInteractiveElement(input, Key);
            input.Hidden = !controller.SearchOpen;
            controller.BlockSearchComposer = comp;
            return input;
        }

        public static bool IsFocused(GuiComposer comp)
        {
            var input = comp?.GetTextInput(Key) as MaterialBlockSearchInput;
            return input != null && input.HasFocus && !input.Hidden;
        }

        public static void Sync(GuiComposer comp, MaterialWindowController controller, double yOffset = 0)
        {
            if (comp == null || controller == null) return;
            var input = comp.GetTextInput(Key) as MaterialBlockSearchInput;
            if (input == null) return;
            bool hidden = !controller.SearchOpen;
            input.Hidden = hidden;
            if (hidden)
            {
                if (input.HasFocus) comp.UnfocusOwnElements();
                controller.SetBlockSearchFocused(false);
                return;
            }
            controller.BlockSearchComposer = comp;
            var rect = controller.PopupSearchRect;
            double x = rect.X, y = yOffset + rect.Y;
            double w = Math.Max(1, rect.W), h = Math.Max(1, rect.H);
            var b = input.Bounds;
            if (Math.Abs(b.fixedX - x) > 0.01 || Math.Abs(b.fixedY - y) > 0.01 ||
                Math.Abs(b.fixedWidth - w) > 0.01 || Math.Abs(b.fixedHeight - h) > 0.01)
            {
                b.fixedX = x;
                b.fixedY = y;
                b.fixedWidth = w;
                b.fixedHeight = h;
                b.CalcWorldBounds();
            }
            string placeholder = controller.Strings.SearchPlaceholder ?? "";
            if (!string.Equals(input.Placeholder, placeholder, StringComparison.Ordinal))
            {
                input.Placeholder = placeholder;
                input.SetPlaceHolderText(placeholder);
            }
            string query = controller.SearchText ?? "";
            if (!string.Equals(input.GetText() ?? "", query, StringComparison.Ordinal))
                input.SetValue(query);
            controller.SetBlockSearchFocused(input.HasFocus);
        }
    }

    internal sealed class MaterialWindowElement : GuiElement
    {
        private readonly ICoreClientAPI capi;
        private readonly MaterialWindowController controller;
        private LoadedTexture windowTexture, stageTexture, rulerTexture;
        private int builtRevision = -1;
        private int stageW, stageH;
        private double stageYaw = double.NaN, stagePitch = double.NaN, stageZoom = double.NaN;
        private bool stageLoaded, stageRuler;
        private int rulerW, rulerH;
        private double rulerYaw = double.NaN, rulerPitch = double.NaN, rulerZoom = double.NaN;
        private bool rulerLoaded;
        private double rulerSquare;
        private int scrollDrag; // 1 = rows, 2 = choices
        private double scrollDragOffset;
        private MaterialWindowLayout layout;

        public MaterialWindowController Controller => controller;

        public MaterialWindowElement(ICoreClientAPI capi, MaterialWindowController controller, ElementBounds bounds)
            : base(capi, bounds)
        {
            this.capi = capi;
            this.controller = controller;
        }

        public override double DrawOrder => 100.0;
        public override bool Focusable => true;
        public override string MouseOverCursor =>
            !controller.Closed && controller.PaneSplitter.ActiveCursor ? "move" : null;

        public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
        {
            Bounds.CalcWorldBounds();
            BuildStageTexture();
            EnsureWindowTexture();
            BuildRulerTexture();
        }

        private StageSceneParams SceneParams(MaterialWindowLayout l, int w, int h)
        {
            bool loaded = controller.Storage != null;
            return new StageSceneParams
            {
                Bounds = loaded ? SceneBounds.FromStorage(controller.Storage) : default,
                Yaw = controller.PreviewYaw, Pitch = controller.PreviewPitch,
                Zoom = controller.EffectivePreviewScale(l.PreviewSquare.W), SquareSize = l.PreviewSquare.W,
                Ground = StageGroundMode.Grid, Ruler = controller.StageView.Ruler, Loaded = loaded
            };
        }

        private void BuildStageTexture()
        {
            var l = Layout();
            int w = Math.Max(1, (int)Math.Round(l.PreviewInner.W));
            int h = Math.Max(1, (int)Math.Round(l.PreviewInner.H));
            double yaw = controller.PreviewYaw, pitch = controller.PreviewPitch;
            double zoom = controller.EffectivePreviewScale(l.PreviewSquare.W);
            bool loaded = controller.Storage != null;
            bool ruler = loaded && controller.StageView.Ruler;
            if (stageTexture != null && stageW == w && stageH == h &&
                stageYaw.Equals(yaw) && stagePitch.Equals(pitch) &&
                stageZoom.Equals(zoom) && stageLoaded == loaded && stageRuler == ruler) return;
            var scene = SceneParams(l, w, h);
            var old = stageTexture;
            var tex = new LoadedTexture(capi);
            using (var surface = new ImageSurface(Format.ARGB32, w, h))
            using (var ctx = new Context(surface))
            {
                StageSceneRenderer.DrawBackdrop(capi, ctx, 0, 0, w, h, scene);
                if (ruler) StageSceneRenderer.DrawRulerGuides(ctx, 0, 0, w, h, scene);
                capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref tex);
            }
            stageTexture = tex;
            stageW = w;
            stageH = h;
            stageYaw = yaw;
            stagePitch = pitch;
            stageZoom = zoom;
            stageLoaded = loaded;
            stageRuler = ruler;
            try { old?.Dispose(); } catch { }
        }

        private void BuildRulerTexture()
        {
            var l = Layout();
            bool loaded = controller.Storage != null;
            bool visible = loaded && controller.StageView.Ruler;
            if (!visible)
            {
                if (rulerTexture != null)
                {
                    var oldHidden = rulerTexture;
                    rulerTexture = null;
                    try { oldHidden.Dispose(); } catch { }
                }
                return;
            }
            int w = Math.Max(1, (int)Math.Round(l.PreviewInner.W));
            int h = Math.Max(1, (int)Math.Round(l.PreviewInner.H));
            double yaw = controller.PreviewYaw, pitch = controller.PreviewPitch;
            double square = l.PreviewSquare.W;
            double zoom = controller.EffectivePreviewScale(l.PreviewSquare.W);
            if (rulerTexture != null && rulerW == w && rulerH == h &&
                rulerYaw.Equals(yaw) && rulerPitch.Equals(pitch) &&
                rulerZoom.Equals(zoom) && rulerLoaded == loaded && rulerSquare.Equals(square)) return;
            var scene = SceneParams(l, w, h);
            var old = rulerTexture;
            var tex = new LoadedTexture(capi);
            using (var surface = new ImageSurface(Format.ARGB32, w, h))
            using (var ctx = new Context(surface))
            {
                StageSceneRenderer.DrawRulerLabels(ctx, 0, 0, w, h, scene);
                capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref tex);
            }
            rulerTexture = tex;
            rulerW = w;
            rulerH = h;
            rulerYaw = yaw;
            rulerPitch = pitch;
            rulerZoom = zoom;
            rulerLoaded = loaded;
            rulerSquare = square;
            try { old?.Dispose(); } catch { }
        }

        private void EnsureWindowTexture()
        {
            if (windowTexture != null && builtRevision == controller.Revision) return;
            layout = controller.ComputeLayout();
            var old = windowTexture;
            var tex = new LoadedTexture(capi);
            using (var surface = new ImageSurface(Format.ARGB32, (int)Math.Round(layout.PageW), (int)Math.Round(layout.PageH)))
            using (var ctx = new Context(surface))
            {
                int blocks = 0;
                try { blocks = controller.Storage?.GetBlockCount() ?? 0; } catch { }
                MaterialWindowRenderer.DrawWindow(ctx, controller, layout, blocks);
                capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref tex);
            }
            windowTexture = tex;
            builtRevision = controller.Revision;
            try { old?.Dispose(); } catch { }
        }

        private MaterialWindowLayout Layout()
        {
            if (layout == null || builtRevision != controller.Revision)
                layout = controller.ComputeLayout();
            return layout;
        }

        private void ToLogical(double screenX, double screenY, out double x, out double y)
        {
            var l = Layout();
            double rw = Bounds.OuterWidth > 0 ? Bounds.OuterWidth : l.PageW;
            double rh = Bounds.OuterHeight > 0 ? Bounds.OuterHeight : l.PageH;
            x = (screenX - Bounds.renderX) * l.PageW / rw;
            y = (screenY - Bounds.renderY) * l.PageH / rh;
        }

        private void FromLocal(double x, double y, out float screenX, out float screenY, out float sx, out float sy)
        {
            var l = Layout();
            double rw = Bounds.OuterWidth > 0 ? Bounds.OuterWidth : l.PageW;
            double rh = Bounds.OuterHeight > 0 ? Bounds.OuterHeight : l.PageH;
            sx = (float)(rw / l.PageW);
            sy = (float)(rh / l.PageH);
            screenX = (float)(Bounds.renderX + x * sx);
            screenY = (float)(Bounds.renderY + y * sy);
        }

        public override void RenderInteractiveElements(float deltaTime)
        {
            if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1) return;
            controller.Tick(deltaTime);
            BuildStageTexture();
            EnsureWindowTexture();
            BuildRulerTexture();
            if (layout == null) layout = controller.ComputeLayout();

            float stageX, stageY, sx, sy;
            FromLocal(layout.PreviewInner.X, layout.PreviewInner.Y, out stageX, out stageY, out sx, out sy);
            if (stageTexture != null && stageTexture.TextureId != 0)
                capi.Render.Render2DTexturePremultipliedAlpha(stageTexture.TextureId,
                    stageX, stageY, (float)layout.PreviewInner.W * sx, (float)layout.PreviewInner.H * sy, 50f);

            if (GpuModelPreview.NeedsCpuFallback(controller.PreviewTexture))
                controller.RefreshPreview();
            var preview = controller.PreviewTexture;
            if (preview != null && preview.TextureId != 0)
            {
                double modelSize = layout.PreviewSquare.W * controller.EffectivePreviewScale(layout.PreviewSquare.W);
                FromLocal(layout.PreviewSquare.CenterX - modelSize * 0.5,
                    layout.PreviewSquare.CenterY - modelSize * 0.5, out float px, out float py, out sx, out sy);
                FromLocal(layout.PreviewInner.X, layout.PreviewInner.Y, out float ix, out float iy, out sx, out sy);
                capi.Render.GlScissor((int)Math.Floor(ix),
                    (int)Math.Floor(capi.Render.FrameHeight - iy - layout.PreviewInner.H * sy),
                    (int)Math.Ceiling(layout.PreviewInner.W * sx),
                    (int)Math.Ceiling(layout.PreviewInner.H * sy));
                capi.Render.GlScissorFlag(true);
                capi.Render.Render2DTexturePremultipliedAlpha(preview.TextureId,
                    px, py, (float)(modelSize * sx), (float)(modelSize * sy), 51f);
                capi.Render.GlScissorFlag(false);
            }
            if (rulerTexture != null && rulerTexture.TextureId != 0)
            {
                FromLocal(layout.PreviewInner.X, layout.PreviewInner.Y, out float rx, out float ry, out sx, out sy);
                capi.Render.Render2DTexturePremultipliedAlpha(rulerTexture.TextureId,
                    rx, ry, (float)layout.PreviewInner.W * sx, (float)layout.PreviewInner.H * sy, 51.5f);
            }

            if (windowTexture != null && windowTexture.TextureId != 0)
                capi.Render.Render2DTexturePremultipliedAlpha(windowTexture.TextureId,
                    (float)Bounds.renderX, (float)Bounds.renderY,
                    (float)Bounds.OuterWidth, (float)Bounds.OuterHeight, 52f);

            try
            {
                if (!layout.Embedded)
                {
                    var logo = VoxelTheme.GetLogoTexture(capi, 53);
                    if (logo != null && logo.TextureId != 0)
                    {
                        FromLocal(layout.Logo.X, layout.Logo.Y, out float lx, out float ly, out sx, out sy);
                        capi.Render.Render2DTexturePremultipliedAlpha(logo.TextureId,
                            lx, ly, (float)layout.Logo.W * sx, (float)layout.Logo.H * sy, 53f);
                    }
                }
            }
            catch { }
            var splitter = controller.PaneSplitter;
            if ((splitter.Hovered || splitter.Dragging) && !controller.Closed)
            {
                FromLocal(layout.InsetX + splitter.EffectiveLeft + MaterialWindowLayout.SplitterGap * 0.5,
                    layout.Table.Y, out float gx, out float gy, out sx, out sy);
                PaneSplitterElement.DrawSplitterAccent(capi, gx, gy, layout.Table.H * sy, Math.Max(0.5f, sx),
                    splitter.Dragging);
            }
        }

        private double ChoiceThumbTop()
        {
            var l = Layout();
            var thumb = MaterialWindowLayout.Thumb(l.ChoiceScrollbar, controller.ChoiceScroll,
                l.MaxChoiceScroll, l.ChoiceContentH, l.Choices.H);
            return thumb.Y;
        }

        private double RowThumbTop()
        {
            var l = Layout();
            var thumb = MaterialWindowLayout.Thumb(l.RowScrollbar, controller.RowScroll,
                l.MaxRowScroll, l.RowContentH, l.RowViewport.H);
            return thumb.Y;
        }

        private void ScrollChoicesToThumb(double y)
        {
            var l = Layout();
            if (l.MaxChoiceScroll <= 0 || !l.ChoiceOverflow) return;
            var thumb = MaterialWindowLayout.Thumb(l.ChoiceScrollbar, controller.ChoiceScroll,
                l.MaxChoiceScroll, l.ChoiceContentH, l.Choices.H);
            double range = Math.Max(1, l.ChoiceScrollbar.H - thumb.H);
            double top = Math.Clamp(y - scrollDragOffset, l.ChoiceScrollbar.Y, l.ChoiceScrollbar.Y + range);
            controller.ChoiceScroll = Math.Clamp((top - l.ChoiceScrollbar.Y) / range * l.MaxChoiceScroll,
                0, l.MaxChoiceScroll);
            controller.Touch();
            SyncPopupHover(l, controller.MouseX, controller.MouseY);
        }

        private void SyncPopupHover(MaterialWindowLayout l, double lx, double ly)
        {
            if (controller.EditRow < 0) return;
            var filtered = controller.FilteredChoices();
            int idx = l.HitChoice(filtered.Count, lx, ly, controller.ChoiceScroll);
            if (idx != controller.HoverChoice)
            {
                controller.HoverChoice = idx;
                controller.Touch();
            }
            string code = idx >= 0 ? filtered[idx].Code : null;
            if (!string.Equals(controller.TrialCode, code, StringComparison.OrdinalIgnoreCase))
                controller.SetTrial(code);
        }

        private void ScrollRowsToThumb(double y)
        {
            var l = Layout();
            if (l.MaxRowScroll <= 0 || !l.RowOverflow) return;
            var thumb = MaterialWindowLayout.Thumb(l.RowScrollbar, controller.RowScroll,
                l.MaxRowScroll, l.RowContentH, l.RowViewport.H);
            double range = Math.Max(1, l.RowScrollbar.H - thumb.H);
            double top = Math.Clamp(y - scrollDragOffset, l.RowScrollbar.Y, l.RowScrollbar.Y + range);
            controller.RowScroll = Math.Clamp((top - l.RowScrollbar.Y) / range * l.MaxRowScroll,
                0, l.MaxRowScroll);
            controller.Touch();
        }

        public override void OnMouseDown(ICoreClientAPI api, MouseEvent args)
        {
            if (controller.Closed) return;
            double lx, ly;
            ToLogical(args.X, args.Y, out lx, out ly);
            var l = Layout();
            if (!l.Window.Contains(lx, ly)) return;
            if (controller.EditRow >= 0 && l.PopupSearch.Contains(lx, ly)) return;
            args.Handled = true;
            controller.MouseX = lx; controller.MouseY = ly;
            if (args.Button != EnumMouseButton.Left)
            {
                if (controller.EditRow >= 0) controller.ClosePopup();
                return;
            }
            if (controller.Embedded && l.BackButton.Contains(lx, ly)) { controller.Back(); return; }
            if (controller.EditRow >= 0)
            {
                if (l.Popup.Contains(lx, ly)) { HandlePopupClick(lx, ly, l); return; }
                if (controller.Embedded) { controller.ClosePopup(); return; }
            }
            if (l.GuideButton.Contains(lx, ly)) { controller.RequestGuide(); return; }
            if (!controller.Embedded && l.CloseButton.Contains(lx, ly)) { controller.Cancel(); return; }
            if (l.AutoInvButton.Contains(lx, ly)) { controller.AutoPickInventory(); return; }
            if (l.AutoAllButton.Contains(lx, ly)) { controller.AutoPickAllBlocks(); return; }
            if (l.AutoSpinButton.Contains(lx, ly)) { controller.ToggleAutoSpin(); return; }
            if (l.HomeButton.Contains(lx, ly)) { controller.HomeCamera(); return; }
            if (l.ZoomMinus.Contains(lx, ly)) { controller.ZoomBy(-0.12); return; }
            if (l.ZoomPlus.Contains(lx, ly)) { controller.ZoomBy(0.12); return; }
            if (l.RulerButton.Contains(lx, ly)) { controller.ToggleRuler(); return; }
            if (l.Splitter.Contains(lx, ly) && controller.PaneSplitter.TryBegin(lx - l.InsetX))
                return;
            if (l.PreviewInner.Contains(lx, ly))
            {
                controller.StartDrag(lx, ly);
                return;
            }
            if (l.SupplyOverflow && l.SupplyLeftButton.Contains(lx, ly))
            {
                controller.SetSupplyScroll(controller.SupplyScroll - l.SupplyScrollStep, l);
                return;
            }
            if (l.SupplyOverflow && l.SupplyRightButton.Contains(lx, ly))
            {
                controller.SetSupplyScroll(controller.SupplyScroll + l.SupplyScrollStep, l);
                return;
            }
            if (l.SupplyOverflow && l.SupplyScrollbar.Contains(lx, ly))
            {
                var thumb = MaterialWindowLayout.HorizontalThumb(l.SupplyScrollbar, controller.SupplyScroll,
                    l.MaxSupplyScroll, l.MaxSupplyScroll + l.SupplyViewport.W, l.SupplyViewport.W);
                scrollDrag = 3;
                if (lx >= thumb.X && lx <= thumb.Right) scrollDragOffset = lx - thumb.X;
                else
                {
                    scrollDragOffset = thumb.W * 0.5;
                    ScrollSuppliesToThumb(lx);
                }
                return;
            }
            if (l.RowOverflow && l.RowScrollbar.Contains(lx, ly))
            {
                var thumb = MaterialWindowLayout.Thumb(l.RowScrollbar, controller.RowScroll,
                    l.MaxRowScroll, l.RowContentH, l.RowViewport.H);
                scrollDrag = 1;
                if (ly >= thumb.Y && ly <= thumb.Bottom) scrollDragOffset = ly - thumb.Y;
                else
                {
                    scrollDragOffset = thumb.H * 0.5;
                    ScrollRowsToThumb(ly);
                }
                return;
            }
            for (int row = 0; row < controller.Count; row++)
            {
                if (!l.HitRow(row, lx, ly, controller.RowScroll)) continue;
                var b = l.BindingRect(row, controller.RowScroll);
                var cols = MaterialWindowLayout.BindingColumns(b);
                if (cols.ClearButton.Contains(lx, ly)) { controller.ClearRow(row); return; }
                if (cols.Pick.Contains(lx, ly)) { controller.PickRow(row); return; }
            }
            if (l.ApplyButton.Contains(lx, ly)) { if (controller.IsComplete) controller.Apply(); return; }
        }

        private void HandlePopupClick(double lx, double ly, MaterialWindowLayout l)
        {
            if (l.PopupSearch.Contains(lx, ly)) return;
            if (l.PopupClose.Contains(lx, ly)) { controller.ClosePopup(); return; }
            if (l.PopupFavButton.Contains(lx, ly)) { controller.ToggleBlockFavoritesOnly(); return; }
            if (l.PopupSortButton.Contains(lx, ly)) { controller.ToggleBlockSort(); return; }
            if (!l.Popup.Contains(lx, ly)) { controller.ClosePopup(); return; }
            var filtered = controller.FilteredChoices();
            if (l.ChoiceOverflow && l.ChoiceScrollbar.Contains(lx, ly))
            {
                var thumb = MaterialWindowLayout.Thumb(l.ChoiceScrollbar, controller.ChoiceScroll,
                    l.MaxChoiceScroll, l.ChoiceContentH, l.Choices.H);
                scrollDrag = 2;
                if (ly >= thumb.Y && ly <= thumb.Bottom) scrollDragOffset = ly - thumb.Y;
                else
                {
                    scrollDragOffset = thumb.H * 0.5;
                    ScrollChoicesToThumb(ly);
                }
                return;
            }
            int idx = l.HitChoice(filtered.Count, lx, ly, controller.ChoiceScroll);
            if (idx >= 0)
            {
                var rect = l.ChoiceRect(idx, controller.ChoiceScroll);
                if (MaterialWindowLayout.ChoiceStarRect(rect).Contains(lx, ly))
                {
                    controller.ToggleBlockFavorite(filtered[idx].Code);
                    return;
                }
                controller.SetDraftRow(controller.EditRow, filtered[idx].Code);
                return;
            }
        }

        private void ScrollSuppliesToThumb(double x)
        {
            var l = Layout();
            if (l.MaxSupplyScroll <= 0 || !l.SupplyOverflow) return;
            var thumb = MaterialWindowLayout.HorizontalThumb(l.SupplyScrollbar, controller.SupplyScroll,
                l.MaxSupplyScroll, l.MaxSupplyScroll + l.SupplyViewport.W, l.SupplyViewport.W);
            double range = Math.Max(1, l.SupplyScrollbar.W - thumb.W);
            double left = Math.Clamp(x - scrollDragOffset, l.SupplyScrollbar.X, l.SupplyScrollbar.X + range);
            controller.SetSupplyScroll((left - l.SupplyScrollbar.X) / range * l.MaxSupplyScroll, l);
        }

        public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
        {
            if (controller.Closed) return;
            double lx, ly;
            ToLogical(args.X, args.Y, out lx, out ly);
            controller.MouseX = lx; controller.MouseY = ly;
            var l = Layout();
            var splitter = controller.PaneSplitter;
            if (splitter.Dragging)
            {
                double before = splitter.EffectiveLeft;
                splitter.DragTo(lx - l.InsetX);
                if (Math.Abs(splitter.EffectiveLeft - before) > 0.01) controller.Touch();
                args.Handled = true;
                return;
            }
            bool splitterHover = controller.EditRow < 0 && l.Splitter.Contains(lx, ly) && l.Window.Contains(lx, ly);
            if (splitterHover) { splitter.Hovered = true; }
            else splitter.ClearHover();
            if (scrollDrag == 1) { ScrollRowsToThumb(args.Y < 0 ? ly : ly); args.Handled = true; return; }
            if (scrollDrag == 2) { ScrollChoicesToThumb(ly); args.Handled = true; return; }
            if (scrollDrag == 3) { ScrollSuppliesToThumb(lx); args.Handled = true; return; }
            if (controller.Dragging)
            {
                controller.DragTo(lx, ly);
                args.Handled = true;
                return;
            }
            if (controller.EditRow >= 0 && l.Popup.Contains(lx, ly))
            {
                var filtered = controller.FilteredChoices();
                int idx = l.HitChoice(filtered.Count, lx, ly, controller.ChoiceScroll);
                if (idx != controller.HoverChoice)
                {
                    controller.HoverChoice = idx;
                    controller.Touch();
                }
                string code = idx >= 0 ? filtered[idx].Code : null;
                if (!string.Equals(controller.TrialCode, code, StringComparison.OrdinalIgnoreCase))
                    controller.SetTrial(code);
                args.Handled = true;
                return;
            }
            if (controller.EditRow >= 0 && (controller.HoverChoice >= 0 || controller.TrialCode != null))
            {
                controller.HoverChoice = -1;
                if (controller.TrialCode != null) controller.SetTrial(null);
                else controller.Touch();
            }
            int hoverRow = -1; bool hoverPick = false;
            if (l.Window.Contains(lx, ly))
            {
                for (int row = 0; row < controller.Count; row++)
                {
                    if (!l.HitRow(row, lx, ly, controller.RowScroll)) continue;
                    hoverRow = row;
                    var cols = MaterialWindowLayout.BindingColumns(l.BindingRect(row, controller.RowScroll));
                    hoverPick = cols.Pick.Contains(lx, ly);
                    break;
                }
            }
            if (hoverRow != controller.HoverRow || hoverPick != controller.HoverPick)
            {
                controller.HoverRow = hoverRow;
                controller.HoverPick = hoverPick;
                controller.Touch();
            }
            if (l.Window.Contains(lx, ly)) args.Handled = true;
        }

        public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
        {
            if (controller.PaneSplitter.Dragging)
            {
                bool commit = args.Button == EnumMouseButton.Left;
                double liveWidth = controller.PaneSplitter.EffectiveLeft;
                controller.PaneSplitter.End(commit, _ => controller.Touch());
                if (commit) SharedUi.SavePaneRatio(api, controller.PaneSplitter.LeftWidth);
                else if (Math.Abs(liveWidth - controller.PaneSplitter.LeftWidth) > 0.01) controller.Touch();
                args.Handled = true;
                return;
            }
            if (scrollDrag != 0)
            {
                scrollDrag = 0;
                args.Handled = true;
            }
            if (controller.Dragging)
            {
                controller.EndDrag();
                args.Handled = true;
            }
        }

        public override void OnMouseWheel(ICoreClientAPI api, MouseWheelEventArgs args)
        {
            if (controller.Closed || args.delta == 0) return;
            double lx, ly;
            ToLogical(api.Input.MouseX, api.Input.MouseY, out lx, out ly);
            var l = Layout();
            if (!l.Window.Contains(lx, ly)) return;
            if (l.SupplyOverflow && l.Needs.Contains(lx, ly))
            {
                double step = args.delta < 0 ? l.SupplyScrollStep : -l.SupplyScrollStep;
                if (controller.SetSupplyScroll(controller.SupplyScroll + step, l)) args.SetHandled(true);
                return;
            }
            if (controller.EditRow >= 0 && l.Popup.Contains(lx, ly))
            {
                controller.MouseX = lx; controller.MouseY = ly;
                if (l.MaxChoiceScroll > 0)
                {
                    double step = args.delta < 0 ? MaterialWindowLayout.ChoiceScrollStep : -MaterialWindowLayout.ChoiceScrollStep;
                    controller.ChoiceScroll = Math.Clamp(controller.ChoiceScroll + step, 0, l.MaxChoiceScroll);
                    controller.Touch();
                    SyncPopupHover(l, lx, ly);
                }
                args.SetHandled(true);
                return;
            }
            if (l.PreviewInner.Contains(lx, ly))
            {
                controller.ZoomBy(args.delta > 0 ? 0.12 : -0.12);
                args.SetHandled(true);
                return;
            }
            if (l.Table.Contains(lx, ly) && l.RowOverflow)
            {
                double step = args.delta < 0 ? MaterialWindowLayout.RowScrollStep : -MaterialWindowLayout.RowScrollStep;
                controller.RowScroll = Math.Clamp(controller.RowScroll + step, 0, l.MaxRowScroll);
                controller.Touch();
                args.SetHandled(true);
            }
        }

        public bool HandleKeyDown(ICoreClientAPI api, KeyEvent args)
        {
            if (controller.Closed) return false;
            if (args.KeyCode == (int)GlKeys.Escape)
            {
                if (controller.PaneSplitter.Dragging)
                {
                    controller.PaneSplitter.Cancel();
                    controller.Touch();
                }
                else
                    controller.HandleEscape();
                args.Handled = true;
                return true;
            }
            if (args.KeyCode == (int)GlKeys.Enter || args.KeyCode == (int)GlKeys.KeypadEnter)
            {
                if (controller.EditRow >= 0)
                {
                    controller.HandleEnter();
                    args.Handled = true;
                    return true;
                }
            }
            return false;
        }

        public override void OnKeyDown(ICoreClientAPI api, KeyEvent args)
        {
            HandleKeyDown(api, args);
        }

        public bool HandleKeyPress(ICoreClientAPI api, KeyEvent args) => false;

        public override void OnKeyPress(ICoreClientAPI api, KeyEvent args) { }

        public override void Dispose()
        {
            try { controller.PaneSplitter.Cancel(); } catch { }
            try { windowTexture?.Dispose(); } catch { }
            windowTexture = null;
            try { stageTexture?.Dispose(); } catch { }
            stageTexture = null;
            try { rulerTexture?.Dispose(); } catch { }
            rulerTexture = null;
            base.Dispose();
        }
    }
}
