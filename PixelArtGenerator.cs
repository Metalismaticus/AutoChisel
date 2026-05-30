using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SkiaSharp;

namespace AutomaticChiselling
{
    /// <summary>
    /// Built-in pixel-art generator, surfaced as its own "Pixel Art" tab in the
    /// browser (not a user script). Drop a PNG/JPG/BMP/GIF/WebP into
    /// autochisel/images/, pick it, and get a chisel slab with the picture's
    /// pixels quantised to a chosen palette size (same median-cut the mesh
    /// importer uses). All player-facing text is bilingual via <see cref="Lang"/>.
    /// </summary>
    public class PixelArtGenerator : IShapeGenerator
    {
        public string Name => Lang.T("Pixel art image");
        public string Description => Lang.T(
            "Drop a PNG / JPG / BMP / GIF / WebP into autochisel/images/, pick it below, " +
            "set thickness / backing / alignment, then Generate. Pixels are quantised to " +
            "the chosen number of colours; transparent pixels become empty space. Use the " +
            "color-pick buttons to auto-match the palette to in-game blocks before saving.");

        public string AssetFolderName => "images";
        public GeneratorAction Action => GeneratorAction.Save;
        public bool SupportsColorPicker => true;

        // Alignment options as stable internal tokens; displayed localized.
        private static string[] AlignDisplay => new[]
            { Lang.T("Front"), Lang.T("Center"), Lang.T("Back") };

        public ShapeParameter[] Parameters
        {
            get
            {
                string[] paths = GeneratorAssets.ListFiles("images");
                var supported = new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };
                var names = paths
                    .Where(p => supported.Contains(Path.GetExtension(p).ToLowerInvariant()))
                    .Select(Path.GetFileName)
                    .OrderBy(n => n)
                    .ToArray();

                string[] dropdownVals;
                string defaultVal;
                if (names.Length == 0)
                {
                    dropdownVals = new[] { Lang.T("(no images — drop one into autochisel/images/)") };
                    defaultVal = dropdownVals[0];
                }
                else
                {
                    dropdownVals = names;
                    defaultVal = names[0];
                }

                return new[]
                {
                    new ShapeParameter {
                        Id = "file", Label = Lang.T("Image"),
                        Type = ParameterType.Dropdown,
                        Default = defaultVal, DropdownValues = dropdownVals
                    },
                    new ShapeParameter {
                        Id = "max_size", Label = Lang.T("Max size"),
                        Default = 64, Min = 8, Max = 256
                    },
                    new ShapeParameter {
                        Id = "palette", Label = Lang.T("Max colors"),
                        Default = 32, Min = 2, Max = 253
                    },
                    new ShapeParameter {
                        Id = "alpha_cutoff", Label = Lang.T("Alpha cutoff"),
                        Default = 32, Min = 0, Max = 255
                    },
                    new ShapeParameter {
                        Id = "image_depth", Label = Lang.T("Thickness"),
                        Default = 1, Min = 1, Max = 16
                    },
                    new ShapeParameter {
                        Id = "backing", Label = Lang.T("Backing"),
                        Default = 0, Min = 0, Max = 15
                    },
                    new ShapeParameter {
                        Id = "alignment", Label = Lang.T("Alignment"),
                        Type = ParameterType.Dropdown,
                        Default = AlignDisplay[0], DropdownValues = AlignDisplay
                    }
                };
            }
        }

        public GeneratedShape Generate(Dictionary<string, object> p)
        {
            string fileName = p.GetString("file", "");
            int maxSize     = Math.Max(8,  Math.Min(256, p.GetInt("max_size", 64)));
            int maxColors   = Math.Max(2,  Math.Min(253, p.GetInt("palette", 32)));
            int alphaCut    = Math.Max(0,  Math.Min(255, p.GetInt("alpha_cutoff", 32)));
            int imageDepth  = Math.Max(1,  Math.Min(16,  p.GetInt("image_depth", 1)));
            int backing     = Math.Max(0,  Math.Min(15,  p.GetInt("backing", 0)));

            // Alignment by index against the localized display set (0=Front, 1=Center, 2=Back).
            var aligns = AlignDisplay;
            int alignIdx = Array.IndexOf(aligns, p.GetString("alignment", aligns[0]));
            if (alignIdx < 0) alignIdx = 0;

            if (imageDepth + backing > 16) backing = Math.Max(0, 16 - imageDepth);

            string folder = GeneratorAssets.FolderPath("images");
            string path = Path.Combine(folder, fileName ?? "");
            if (string.IsNullOrEmpty(fileName) || !File.Exists(path))
                return GeneratedShape.Empty(1, 1, 1);

            SKBitmap bmp = null;
            try { bmp = SKBitmap.Decode(path); }
            catch { return GeneratedShape.Empty(1, 1, 1); }
            if (bmp == null) return GeneratedShape.Empty(1, 1, 1);

            try
            {
                int srcW = bmp.Width, srcH = bmp.Height;
                if (srcW <= 0 || srcH <= 0) return GeneratedShape.Empty(1, 1, 1);

                int dstW, dstH;
                if (srcW >= srcH)
                {
                    dstW = maxSize;
                    dstH = Math.Max(1, (int)Math.Round(srcH * (double)maxSize / srcW));
                }
                else
                {
                    dstH = maxSize;
                    dstW = Math.Max(1, (int)Math.Round(srcW * (double)maxSize / srcH));
                }

                int[] argb = new int[dstW * dstH];
                byte[] alpha = new byte[dstW * dstH];
                for (int y = 0; y < dstH; y++)
                {
                    int sy = (int)((y + 0.5) * srcH / dstH);
                    if (sy < 0) sy = 0; else if (sy >= srcH) sy = srcH - 1;
                    for (int x = 0; x < dstW; x++)
                    {
                        int sx = (int)((x + 0.5) * srcW / dstW);
                        if (sx < 0) sx = 0; else if (sx >= srcW) sx = srcW - 1;
                        var c = bmp.GetPixel(sx, sy);
                        argb[y * dstW + x] = (c.Red << 16) | (c.Green << 8) | c.Blue;
                        alpha[y * dstW + x] = c.Alpha;
                    }
                }

                var visibleColors = new List<int>(dstW * dstH);
                for (int i = 0; i < argb.Length; i++)
                    if (alpha[i] >= alphaCut) visibleColors.Add(argb[i]);
                if (visibleColors.Count == 0) return GeneratedShape.Empty(1, 1, 1);

                byte[][] palette = MedianCutPalette(visibleColors, maxColors);

                byte backingIdx = 0;
                if (backing > 0)
                {
                    for (int slot = 1; slot < 255; slot++)
                    {
                        var pe = palette[slot];
                        bool empty = pe == null || (pe[0] == 180 && pe[1] == 180 && pe[2] == 180);
                        if (empty)
                        {
                            palette[slot] = new byte[] { 90, 90, 90, 255 };
                            backingIdx = (byte)slot;
                            break;
                        }
                    }
                }

                var nearestCache = new Dictionary<int, byte>();
                byte NearestIdx(int rgb)
                {
                    if (nearestCache.TryGetValue(rgb, out var cached)) return cached;
                    int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
                    byte best = 1;
                    int bestD = int.MaxValue;
                    for (int i = 1; i <= maxColors; i++)
                    {
                        var pe = palette[i];
                        if (pe == null) continue;
                        int dr = pe[0] - r, dg = pe[1] - g, db = pe[2] - b;
                        int d = dr * dr + dg * dg + db * db;
                        if (d < bestD) { bestD = d; best = (byte)i; }
                    }
                    nearestCache[rgb] = best;
                    return best;
                }

                int totalDepth = imageDepth + backing;
                const int slabDepth = 16;
                int z0;
                switch (alignIdx)
                {
                    case 1: z0 = (slabDepth - totalDepth) / 2; break; // Center
                    case 2: z0 = slabDepth - totalDepth; break;       // Back
                    default: z0 = 0; break;                            // Front
                }
                if (z0 < 0) z0 = 0;
                int imgZ0 = z0;
                int backZ0 = z0 + imageDepth;

                var shape = new GeneratedShape
                {
                    Voxels = new byte[dstW, dstH, slabDepth],
                    Palette = palette
                };

                for (int y = 0; y < dstH; y++)
                    for (int x = 0; x < dstW; x++)
                    {
                        int idx = y * dstW + x;
                        if (alpha[idx] < alphaCut) continue;

                        byte pIdx = NearestIdx(argb[idx]);
                        int outY = dstH - 1 - y; // flip rows top→down into voxel Y bottom→up

                        for (int dz = 0; dz < imageDepth; dz++)
                            shape.Voxels[x, outY, imgZ0 + dz] = pIdx;

                        if (backing > 0 && backingIdx > 0)
                            for (int dz = 0; dz < backing; dz++)
                                shape.Voxels[x, outY, backZ0 + dz] = backingIdx;
                    }

                return shape;
            }
            finally { bmp.Dispose(); }
        }

        // Median-cut palette (Heckbert) — same as the mesh importer uses.
        private static byte[][] MedianCutPalette(List<int> allColors, int maxColors)
        {
            var palette = new byte[256][];
            for (int i = 0; i < 256; i++)
                palette[i] = new byte[] { 180, 180, 180, 255 };
            if (allColors.Count == 0) return palette;

            var buckets = new List<List<int>> { allColors };
            while (buckets.Count < maxColors)
            {
                int bestIdx = -1, bestExtent = 0, bestAxis = 0;
                for (int i = 0; i < buckets.Count; i++)
                {
                    var bk = buckets[i];
                    if (bk.Count <= 1) continue;
                    int rMin = 255, rMax = 0, gMin = 255, gMax = 0, bMin = 255, bMax = 0;
                    foreach (var col in bk)
                    {
                        int r = (col >> 16) & 0xFF, g = (col >> 8) & 0xFF, b = col & 0xFF;
                        if (r < rMin) rMin = r; if (r > rMax) rMax = r;
                        if (g < gMin) gMin = g; if (g > gMax) gMax = g;
                        if (b < bMin) bMin = b; if (b > bMax) bMax = b;
                    }
                    int rE = rMax - rMin, gE = gMax - gMin, bE = bMax - bMin;
                    int e = rE; int candAxis = 0;
                    if (gE > e) { e = gE; candAxis = 1; }
                    if (bE > e) { e = bE; candAxis = 2; }
                    if (e > bestExtent) { bestExtent = e; bestIdx = i; bestAxis = candAxis; }
                }
                if (bestIdx < 0) break;

                var bucket = buckets[bestIdx];
                int splitAxis = bestAxis;
                bucket.Sort((x, y) =>
                {
                    int va = (x >> (16 - splitAxis * 8)) & 0xFF;
                    int vb = (y >> (16 - splitAxis * 8)) & 0xFF;
                    return va.CompareTo(vb);
                });
                int mid = bucket.Count / 2;
                var left = bucket.GetRange(0, mid);
                var right = bucket.GetRange(mid, bucket.Count - mid);
                buckets[bestIdx] = left;
                buckets.Add(right);
            }

            int slot = 1;
            foreach (var bk in buckets)
            {
                if (slot >= 255) break;
                if (bk.Count == 0) continue;
                long rSum = 0, gSum = 0, bSum = 0;
                foreach (var col in bk)
                {
                    rSum += (col >> 16) & 0xFF;
                    gSum += (col >> 8) & 0xFF;
                    bSum += col & 0xFF;
                }
                palette[slot] = new byte[]
                {
                    (byte)(rSum / bk.Count),
                    (byte)(gSum / bk.Count),
                    (byte)(bSum / bk.Count),
                    255
                };
                slot++;
            }
            for (int i = slot; i < 255; i++) palette[i] = null;
            return palette;
        }
    }
}
