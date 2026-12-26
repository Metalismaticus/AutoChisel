using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Path = System.IO.Path;
using Cairo;
using SkiaSharp;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    /// <summary>Bundled VOX Studio card logos loaded once per built card, alpha preserved.</summary>
    internal static class StudioLogos
    {
        private const string ModId = "chiselreborn";
        private const long MaxAssetBytes = 2 * 1024 * 1024;
        private const int MaxDimension = 1024;

        internal static string KeyForPayload(string payload) =>
            payload == "vox-ai" ? "aivox" : payload == "vox-pixhull" ? "pixhull" : null;

        internal static string KeyFor(ModelBrowserDialog.StudioCatalogItem item) =>
            item == null ? null : KeyForPayload(item.Payload);

        private static string AssetPath(string key) =>
            key is "aivox" or "pixhull" ? "assets/chiselreborn/logos/" + key + ".png" : null;

        internal static string SourcePath(ICoreClientAPI capi)
        {
            try { return capi?.ModLoader?.GetMod(ModId)?.SourcePath; }
            catch { return null; }
        }

        /// <summary>Reads the logo from the running mod folder or ZIP; null when absent or invalid.</summary>
        internal static byte[] ReadAsset(string sourcePath, string key)
        {
            string relative = AssetPath(key);
            if (string.IsNullOrEmpty(sourcePath) || relative == null) return null;
            try
            {
                if (Directory.Exists(sourcePath))
                {
                    string root = Path.GetFullPath(sourcePath);
                    string full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
                    string prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                        ? root : root + Path.DirectorySeparatorChar;
                    if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
                    var info = new FileInfo(full);
                    return info.Length is > 0 and <= MaxAssetBytes ? File.ReadAllBytes(full) : null;
                }
                if (!File.Exists(sourcePath)) return null;
                using var zip = ZipFile.OpenRead(sourcePath);
                var entry = zip.GetEntry(relative);
                if (entry == null || entry.Length is <= 0 or > MaxAssetBytes) return null;
                using var stream = entry.Open();
                var bytes = new byte[entry.Length];
                stream.ReadExactly(bytes);
                return bytes;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        /// <summary>Decodes a PNG logo into premultiplied BGRA for correct alpha edges.</summary>
        internal static SKBitmap Decode(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxAssetBytes) return null;
            try
            {
                using var data = SKData.CreateCopy(bytes);
                using var codec = SKCodec.Create(data);
                if (codec == null || codec.EncodedFormat != SKEncodedImageFormat.Png) return null;
                int w = codec.Info.Width, h = codec.Info.Height;
                if (w <= 0 || h <= 0 || w > MaxDimension || h > MaxDimension) return null;
                var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
                var bmp = new SKBitmap(info);
                if (codec.GetPixels(info, bmp.GetPixels()) != SKCodecResult.Success)
                {
                    bmp.Dispose();
                    return null;
                }
                return bmp;
            }
            catch { return null; }
        }

        /// <summary>Draws the logo letterboxed inside the box with area-averaged alpha scaling.</summary>
        internal static bool Draw(Context ctx, string sourcePath, string key, double x, double y,
            double boxW, double boxH)
        {
            if (ctx == null || string.IsNullOrEmpty(sourcePath)) return false;
            int bw = (int)Math.Floor(boxW), bh = (int)Math.Floor(boxH);
            if (bw < 1 || bh < 1) return false;
            try
            {
                byte[] bytes = ReadAsset(sourcePath, key);
                if (bytes == null) return false;
                using var bmp = Decode(bytes);
                if (bmp == null) return false;
                DrawBitmap(ctx, bmp, x, y, bw, bh);
                return true;
            }
            catch { return false; }
        }

        /// <summary>Stable content fingerprint for a package logo, computed once per catalog item.</summary>
        internal static string Fingerprint(byte[] png)
        {
            if (png == null || png.Length == 0) return "";
            uint hash = 2166136261;
            for (int i = 0; i < png.Length; i++)
            {
                hash ^= png[i];
                hash *= 16777619;
            }
            return png.Length + ":" + hash.ToString("x8");
        }

        /// <summary>Draws raw PNG bytes from a generator package with the same bounds, decode and scaling rules.</summary>
        internal static bool DrawPng(Context ctx, byte[] png, double x, double y, double boxW, double boxH)
        {
            if (ctx == null || png == null || png.Length == 0 || png.Length > MaxAssetBytes) return false;
            int bw = (int)Math.Floor(boxW), bh = (int)Math.Floor(boxH);
            if (bw < 1 || bh < 1) return false;
            try
            {
                using var bmp = Decode(png);
                if (bmp == null) return false;
                DrawBitmap(ctx, bmp, x, y, bw, bh);
                return true;
            }
            catch { return false; }
        }

        /// <summary>Bundled VOX logo first, then a generator package logo; false falls back to the icon.</summary>
        internal static bool DrawItem(Context ctx, ModelBrowserDialog.StudioCatalogItem item,
            string sourcePath, double x, double y, double boxW, double boxH)
        {
            if (ctx == null || item == null) return false;
            string key = KeyFor(item);
            if (key != null && Draw(ctx, sourcePath, key, x, y, boxW, boxH)) return true;
            return DrawPng(ctx, item.LogoPng, x, y, boxW, boxH);
        }

        private static void DrawBitmap(Context ctx, SKBitmap bmp, double x, double y, int bw, int bh)
        {
            int sw = bmp.Width, sh = bmp.Height;
            double scale = Math.Min(bw / (double)sw, bh / (double)sh);
            int dw = Math.Max(1, (int)Math.Round(sw * scale));
            int dh = Math.Max(1, (int)Math.Round(sh * scale));
            byte[] pixels = ResizePremultiplied(bmp.GetPixelSpan(), sw, sh, dw, dh);
            using var surface = new ImageSurface(Format.ARGB32, dw, dh);
            Marshal.Copy(pixels, 0, surface.DataPtr, pixels.Length);
            surface.MarkDirty();
            int dx = (int)Math.Round(x + (bw - dw) / 2.0);
            int dy = (int)Math.Round(y + (bh - dh) / 2.0);
            ctx.Save();
            ctx.SetSourceSurface(surface, dx, dy);
            ctx.Rectangle(dx, dy, dw, dh);
            ctx.Fill();
            ctx.Restore();
        }

        /// <summary>Box-averaged downscale (bilinear upscale) of premultiplied BGRA pixels.</summary>
        internal static byte[] ResizePremultiplied(ReadOnlySpan<byte> src, int sw, int sh, int dw, int dh)
        {
            var xw = BuildWeights(sw, dw);
            var yw = BuildWeights(sh, dh);
            var tmp = new float[dw * sh * 4];
            for (int sy = 0; sy < sh; sy++)
            {
                int sRow = sy * sw * 4;
                int tRow = sy * dw * 4;
                for (int dx = 0; dx < dw; dx++)
                {
                    float b = 0, g = 0, r = 0, a = 0;
                    foreach (var (sx, w) in xw[dx])
                    {
                        int o = sRow + sx * 4;
                        float fw = (float)w;
                        b += src[o] * fw;
                        g += src[o + 1] * fw;
                        r += src[o + 2] * fw;
                        a += src[o + 3] * fw;
                    }
                    int t = tRow + dx * 4;
                    tmp[t] = b;
                    tmp[t + 1] = g;
                    tmp[t + 2] = r;
                    tmp[t + 3] = a;
                }
            }
            var dst = new byte[dw * dh * 4];
            var row = new float[dw * 4];
            for (int dy = 0; dy < dh; dy++)
            {
                Array.Clear(row, 0, row.Length);
                foreach (var (sy, w) in yw[dy])
                {
                    int tRow = sy * dw * 4;
                    float fw = (float)w;
                    for (int i = 0; i < row.Length; i++) row[i] += tmp[tRow + i] * fw;
                }
                int dRow = dy * dw * 4;
                for (int i = 0; i < row.Length; i++)
                    dst[dRow + i] = (byte)Math.Clamp((int)Math.Round(row[i]), 0, 255);
            }
            return dst;
        }

        private static (int index, double weight)[][] BuildWeights(int srcLen, int dstLen)
        {
            var result = new (int index, double weight)[dstLen][];
            if (dstLen <= srcLen)
            {
                double ratio = srcLen / (double)dstLen;
                for (int d = 0; d < dstLen; d++)
                {
                    double start = d * ratio, end = (d + 1) * ratio;
                    int first = (int)Math.Floor(start);
                    int last = Math.Min(srcLen - 1, (int)Math.Ceiling(end) - 1);
                    var list = new List<(int, double)>(Math.Max(0, last - first + 1));
                    for (int s = first; s <= last; s++)
                    {
                        double overlap = Math.Min(end, s + 1) - Math.Max(start, s);
                        if (overlap > 0) list.Add((s, overlap / ratio));
                    }
                    result[d] = list.ToArray();
                }
            }
            else
            {
                double ratio = srcLen / (double)dstLen;
                for (int d = 0; d < dstLen; d++)
                {
                    double center = (d + 0.5) * ratio - 0.5;
                    int s0 = (int)Math.Floor(center);
                    double frac = center - s0;
                    if (s0 < 0) result[d] = new[] { (0, 1.0) };
                    else if (s0 >= srcLen - 1) result[d] = new[] { (srcLen - 1, 1.0) };
                    else result[d] = new[] { (s0, 1.0 - frac), (s0 + 1, frac) };
                }
            }
            return result;
        }
    }
}
