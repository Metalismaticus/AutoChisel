using System;
using System.Collections.Generic;
using System.IO;
using SkiaSharp;

namespace AutomaticChiselling
{
    /// <summary>
    /// Settings that drive <see cref="Voxelizer.Voxelize"/>.
    /// </summary>
    public class VoxelizeSettings
    {
        /// <summary>Max voxels along the longest bbox axis. Other axes scale proportionally.</summary>
        public int Resolution = 64;

        /// <summary>If true, flood-fill the interior of the shell. If the mesh isn't watertight, fill may leak.</summary>
        public bool FillInterior = true;

        /// <summary>If true, flip the Y axis of input vertices. Useful for OBJ exports where +Y is down.</summary>
        public bool FlipY = false;

        /// <summary>If true, swap Y and Z of input vertices. Many OBJ exports use Y-up while our target is Z-up-like.</summary>
        public bool SwapYZ = false;

        /// <summary>How many samples per unit voxel edge when rasterizing a triangle's surface.</summary>
        public int SurfaceSamplesPerVoxel = 3;

        /// <summary>
        /// Upper bound on palette entries when sampling textures via map_Kd.
        /// Lower values force median-cut to merge similar shades — useful for
        /// stylized / poster look or to fit a model's colors into a small set
        /// of distinct chisel materials. Range 4..254. Ignored on the Kd-only
        /// path (there one slot per material is used regardless).
        /// </summary>
        public int MaxPaletteColors = 254;

        /// <summary>
        /// If true, pad the voxel grid up to the next multiple of 16 along each
        /// axis and shift the model so it sits centered inside that envelope.
        /// Useful when you want the model centered within the chisel-block grid
        /// instead of pinned to the (0,0,0) corner of the first block.
        /// </summary>
        public bool CenterInBlock = false;
    }

    /// <summary>
    /// Voxelizes a triangle mesh into a GeneratedShape (colored voxel grid + palette).
    /// Pipeline: bbox → per-triangle surface sampling → optional flood-fill interior.
    /// Color source priority per triangle:
    ///   1) map_Kd texture sampled at interpolated UV (when material has a loadable
    ///      PNG/JPG/BMP/WebP on disk) — palette is then built via median-cut over
    ///      all sampled RGBs (≤254 entries).
    ///   2) Material Kd flat color (one palette slot per material).
    ///   3) Default gray for triangles with no material.
    /// </summary>
    public static class Voxelizer
    {
        // Cached decoded textures keyed by absolute path. Avoids re-decoding the
        // same .png across multiple materials and across re-voxelization runs
        // when the user tweaks resolution / interior fill in the Import tab.
        private static readonly Dictionary<string, TextureData> textureCache
            = new Dictionary<string, TextureData>(StringComparer.OrdinalIgnoreCase);

        private class TextureData
        {
            public int W, H;
            public byte[] Pixels; // RGBA8888, row-major, top-down
        }

        private static TextureData LoadTexture(string path, Action<string> log = null)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (!File.Exists(path)) return null;
            if (textureCache.TryGetValue(path, out var cached)) return cached;

            SKBitmap bmp = null;
            try
            {
                bmp = SKBitmap.Decode(path);
                if (bmp == null)
                {
                    log?.Invoke($"[obj-import] SkiaSharp.Decode returned null for '{Path.GetFileName(path)}' (corrupt file or unsupported format).");
                    return null;
                }
                int w = bmp.Width, h = bmp.Height;
                if (w <= 0 || h <= 0)
                {
                    log?.Invoke($"[obj-import] '{Path.GetFileName(path)}' decoded with invalid size {w}x{h}.");
                    return null;
                }

                // Read via GetPixel — slower than a memcpy from bmp.Bytes / GetPixels
                // but format-agnostic: returns identical R/G/B/A regardless of the
                // decoded ColorType (Bgra vs Rgba, premultiplied vs straight alpha).
                // This was the actual bug — bmp.Bytes returned BGRA on JPGs and
                // we read it as RGBA, which is why textures appeared as wrong
                // colors or, with SkiaSharp builds where Bytes is empty, gray.
                var pixels = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                {
                    int rowOff = y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        var c = bmp.GetPixel(x, y);
                        int idx = rowOff + x * 4;
                        pixels[idx]     = c.Red;
                        pixels[idx + 1] = c.Green;
                        pixels[idx + 2] = c.Blue;
                        pixels[idx + 3] = c.Alpha;
                    }
                }

                var data = new TextureData { W = w, H = h, Pixels = pixels };
                textureCache[path] = data;
                return data;
            }
            catch (Exception e)
            {
                log?.Invoke($"[obj-import] decode threw {e.GetType().Name} for '{Path.GetFileName(path)}': {e.Message}");
                return null;
            }
            finally
            {
                bmp?.Dispose();
            }
        }

        public static GeneratedShape Voxelize(ObjMesh mesh, VoxelizeSettings settings,
            out string status, Action<string> log = null)
        {
            status = null;
            if (mesh == null || mesh.Triangles.Count == 0 || mesh.Positions.Count == 0)
            {
                status = "Empty mesh.";
                return null;
            }

            // --- 1. Transform vertices (axis flips/swaps) into working coord system ---
            var verts = new ObjVec3[mesh.Positions.Count];
            for (int i = 0; i < verts.Length; i++)
            {
                var p = mesh.Positions[i];
                if (settings.FlipY) p.Y = -p.Y;
                if (settings.SwapYZ)
                {
                    float t = p.Y; p.Y = p.Z; p.Z = t;
                }
                verts[i] = p;
            }

            // --- 2. Bounding box of the mesh ---
            float minX = verts[0].X, maxX = minX;
            float minY = verts[0].Y, maxY = minY;
            float minZ = verts[0].Z, maxZ = minZ;
            for (int i = 1; i < verts.Length; i++)
            {
                var v = verts[i];
                if (v.X < minX) minX = v.X; if (v.X > maxX) maxX = v.X;
                if (v.Y < minY) minY = v.Y; if (v.Y > maxY) maxY = v.Y;
                if (v.Z < minZ) minZ = v.Z; if (v.Z > maxZ) maxZ = v.Z;
            }

            float extentX = maxX - minX, extentY = maxY - minY, extentZ = maxZ - minZ;
            float maxExtent = Math.Max(extentX, Math.Max(extentY, extentZ));
            if (maxExtent <= 0f)
            {
                status = "Mesh bbox is degenerate (all vertices coincident).";
                return null;
            }

            // --- 3. Grid sizing: longest axis gets `Resolution` voxels, others scale ---
            int res = Math.Max(4, Math.Min(512, settings.Resolution));
            float voxelSize = maxExtent / res;
            int sizeX = Math.Max(1, (int)Math.Ceiling(extentX / voxelSize));
            int sizeY = Math.Max(1, (int)Math.Ceiling(extentY / voxelSize));
            int sizeZ = Math.Max(1, (int)Math.Ceiling(extentZ / voxelSize));

            // Safety cap — prevents accidental 500×500×500 = 125M voxel grids
            long totalCells = (long)sizeX * sizeY * sizeZ;
            if (totalCells > 20_000_000)
            {
                status = $"Grid too large ({sizeX}×{sizeY}×{sizeZ}). Lower the resolution.";
                return null;
            }

            var shape = new GeneratedShape
            {
                Voxels = new byte[sizeX, sizeY, sizeZ],
                Palette = new byte[256][]
            };
            for (int i = 0; i < 256; i++)
                shape.Palette[i] = new byte[] { 180, 180, 180, 255 };

            // --- 4. Pre-load textures + decide whether we need the textured path ---
            // matTextures[i] = decoded texture for materials[i], or null if material
            // has no map_Kd / file missing / decode failed. Log each attempt so the
            // user can see which textures resolved and which didn't (the #1 source
            // of "why is my model still gray" — exporter wrote a stale path into .mtl).
            var matTextures = new TextureData[mesh.Materials.Count];
            int texturedMaterialCount = 0;
            if (mesh.Materials.Count == 0)
            {
                log?.Invoke("[obj-import] No materials in .mtl — using default gray.");
            }
            for (int i = 0; i < mesh.Materials.Count; i++)
            {
                var m = mesh.Materials[i];
                if (string.IsNullOrEmpty(m.MapKdPath))
                {
                    log?.Invoke($"[obj-import] '{m.Name}': no map_Kd in .mtl — using flat Kd ({m.KdR:F2},{m.KdG:F2},{m.KdB:F2}).");
                    continue;
                }
                if (!File.Exists(m.MapKdPath))
                {
                    log?.Invoke($"[obj-import] '{m.Name}': texture NOT FOUND at '{m.MapKdPath}' — falling back to flat Kd.");
                    continue;
                }
                var t = LoadTexture(m.MapKdPath, log);
                if (t != null)
                {
                    matTextures[i] = t;
                    texturedMaterialCount++;
                    log?.Invoke($"[obj-import] '{m.Name}': loaded {Path.GetFileName(m.MapKdPath)} ({t.W}x{t.H}).");
                }
                else
                {
                    // LoadTexture already logged the specific reason
                    log?.Invoke($"[obj-import] '{m.Name}': falling back to flat Kd ({m.KdR:F2},{m.KdG:F2},{m.KdB:F2}).");
                }
            }

            // The quantized path also handles meshes that carry per-vertex colours
            // (e.g. PLY) even with no textures — colour comes from interpolating
            // the vertex RGB across each triangle instead of sampling a texture.
            if (texturedMaterialCount > 0 || mesh.HasVertexColors)
            {
                return VoxelizeTextured(mesh, settings, verts, matTextures,
                    minX, minY, minZ, voxelSize, sizeX, sizeY, sizeZ, shape, out status);
            }

            // --- 4b. (Kd-only path) Build palette from materials, 1 slot per material ---
            byte defaultIdx = 255;
            shape.Palette[defaultIdx] = new byte[] { 200, 200, 200, 255 };

            byte nextIdx = 1;
            byte[] matToPalette = new byte[mesh.Materials.Count];
            for (int i = 0; i < mesh.Materials.Count && nextIdx < defaultIdx; i++)
            {
                var m = mesh.Materials[i];
                matToPalette[i] = nextIdx;
                shape.Palette[nextIdx] = new byte[]
                {
                    (byte)Math.Clamp((int)(m.KdR * 255f), 0, 255),
                    (byte)Math.Clamp((int)(m.KdG * 255f), 0, 255),
                    (byte)Math.Clamp((int)(m.KdB * 255f), 0, 255),
                    255
                };
                nextIdx++;
            }

            // --- 5. Surface rasterization (Kd-only) ---
            int shellCount = 0;
            foreach (var tri in mesh.Triangles)
            {
                // Skip triangles whose material is essentially invisible (d/Tr ~ 0).
                if (tri.MaterialIdx >= 0 && tri.MaterialIdx < mesh.Materials.Count
                    && mesh.Materials[tri.MaterialIdx].Dissolve < 0.1f) continue;

                var a = verts[tri.P0];
                var b = verts[tri.P1];
                var c = verts[tri.P2];

                float ab = Distance(a, b);
                float ac = Distance(a, c);
                float bc = Distance(b, c);
                float maxEdge = Math.Max(ab, Math.Max(ac, bc));
                int steps = Math.Max(2, (int)Math.Ceiling(maxEdge / voxelSize * settings.SurfaceSamplesPerVoxel));

                byte colorIdx = tri.MaterialIdx >= 0 && tri.MaterialIdx < matToPalette.Length
                    ? matToPalette[tri.MaterialIdx]
                    : defaultIdx;

                for (int u = 0; u <= steps; u++)
                {
                    float fu = (float)u / steps;
                    for (int v = 0; v <= steps - u; v++)
                    {
                        float fv = (float)v / steps;
                        float fw = 1f - fu - fv;

                        float px = a.X * fw + b.X * fu + c.X * fv;
                        float py = a.Y * fw + b.Y * fu + c.Y * fv;
                        float pz = a.Z * fw + b.Z * fu + c.Z * fv;

                        int ix = (int)((px - minX) / voxelSize);
                        int iy = (int)((py - minY) / voxelSize);
                        int iz = (int)((pz - minZ) / voxelSize);
                        if (ix < 0) ix = 0; else if (ix >= sizeX) ix = sizeX - 1;
                        if (iy < 0) iy = 0; else if (iy >= sizeY) iy = sizeY - 1;
                        if (iz < 0) iz = 0; else if (iz >= sizeZ) iz = sizeZ - 1;

                        if (shape.Voxels[ix, iy, iz] == 0)
                        {
                            shape.Voxels[ix, iy, iz] = colorIdx;
                            shellCount++;
                        }
                    }
                }
            }

            if (shellCount == 0)
            {
                status = "No voxels were marked (grid too coarse?). Increase resolution.";
                return null;
            }

            // Interior → reserved slot 255 = base block (see textured path comment).
            int interiorFilledKd = 0;
            if (settings.FillInterior)
                interiorFilledKd = FillInterior(shape, sizeX, sizeY, sizeZ, defaultIdx);
            string noteKd = WatertightNote(settings.FillInterior, interiorFilledKd, sizeX, sizeY, sizeZ);

            if (settings.CenterInBlock)
                CenterInBlockEnvelope(shape, ref sizeX, ref sizeY, ref sizeZ);

            int total = 0;
            for (int x = 0; x < sizeX; x++)
                for (int y = 0; y < sizeY; y++)
                    for (int z = 0; z < sizeZ; z++)
                        if (shape.Voxels[x, y, z] != 0) total++;

            status = $"Voxelized: {sizeX}×{sizeY}×{sizeZ}, {total:N0} solid voxels, {nextIdx - 1} materials.{noteKd}";
            return shape;
        }

        // ----------------------------------------------------------------------
        // Textured path: surface sampling reads RGB from map_Kd at interpolated
        // UV; final palette is median-cut quantized over the actual sampled
        // colors so we get the closest 254-entry approximation of the texture.
        // ----------------------------------------------------------------------
        private static GeneratedShape VoxelizeTextured(
            ObjMesh mesh, VoxelizeSettings settings, ObjVec3[] verts,
            TextureData[] matTextures, float minX, float minY, float minZ,
            float voxelSize, int sizeX, int sizeY, int sizeZ,
            GeneratedShape shape, out string status)
        {
            // surfaceAccum[(x,y,z)] = running RGB sum + sample count for that voxel.
            // We AVERAGE every sample that lands in a voxel instead of keeping the
            // first one. Because surface rasterization oversamples (SurfaceSamples-
            // PerVoxel = 3), a voxel straddling a colour seam or a high-frequency
            // texture region collects several texels and averages them → built-in
            // anti-aliasing, and the result is order-independent (no "whichever
            // triangle hit first wins" speckle).
            // Dictionary instead of a sizeX*sizeY*sizeZ grid → only pays for
            // surface voxels (typically 5-15% of bbox).
            var surfaceAccum = new Dictionary<long, (long R, long G, long B, int N)>(64 * 1024);
            long PackKey(int x, int y, int z) =>
                ((long)x << 40) | ((long)y << 20) | (long)z;

            // Texels with alpha below this are treated as "not there" — lets
            // alpha-cutout textures (foliage, grates, fences) voxelize to their
            // actual silhouette instead of a solid slab.
            const byte ALPHA_CUTOUT = 128;

            // Default gray for triangles whose material has no usable color (no
            // texture AND no Kd > 0 AND no map_Kd loaded). Reserved as palette
            // slot 255 after quantization.
            int defaultRgb = (200 << 16) | (200 << 8) | 200;

            int shellCount = 0;
            foreach (var tri in mesh.Triangles)
            {
                // Skip triangles whose material is essentially invisible (d/Tr ~ 0)
                // — a transparent helper material shouldn't become solid voxels.
                if (tri.MaterialIdx >= 0 && tri.MaterialIdx < mesh.Materials.Count
                    && mesh.Materials[tri.MaterialIdx].Dissolve < 0.1f) continue;

                var a = verts[tri.P0];
                var b = verts[tri.P1];
                var c = verts[tri.P2];

                float ab = Distance(a, b);
                float ac = Distance(a, c);
                float bc = Distance(b, c);
                float maxEdge = Math.Max(ab, Math.Max(ac, bc));
                int steps = Math.Max(2, (int)Math.Ceiling(maxEdge / voxelSize * settings.SurfaceSamplesPerVoxel));

                // Decide source for this triangle: texture, flat Kd, or default.
                TextureData tex = null;
                int flatRgb = defaultRgb;
                bool hasUV = tri.UV0 >= 0 && tri.UV1 >= 0 && tri.UV2 >= 0
                             && tri.UV0 < mesh.UVs.Count
                             && tri.UV1 < mesh.UVs.Count
                             && tri.UV2 < mesh.UVs.Count;
                if (tri.MaterialIdx >= 0 && tri.MaterialIdx < matTextures.Length)
                {
                    if (hasUV) tex = matTextures[tri.MaterialIdx];
                    if (tex == null)
                    {
                        var m = mesh.Materials[tri.MaterialIdx];
                        flatRgb = (Math.Clamp((int)(m.KdR * 255f), 0, 255) << 16)
                                | (Math.Clamp((int)(m.KdG * 255f), 0, 255) << 8)
                                |  Math.Clamp((int)(m.KdB * 255f), 0, 255);
                    }
                }

                ObjVec2 uvA = default, uvB = default, uvC = default;
                if (tex != null)
                {
                    uvA = mesh.UVs[tri.UV0];
                    uvB = mesh.UVs[tri.UV1];
                    uvC = mesh.UVs[tri.UV2];
                }

                // Per-vertex colour source (PLY etc.) when this triangle has no
                // texture. Colours are interpolated barycentrically per sample.
                bool useVtxCol = tex == null && mesh.HasVertexColors;
                ObjVec3 cA = default, cB = default, cC = default;
                if (useVtxCol)
                {
                    cA = mesh.VertexColors[tri.P0];
                    cB = mesh.VertexColors[tri.P1];
                    cC = mesh.VertexColors[tri.P2];
                }

                for (int u = 0; u <= steps; u++)
                {
                    float fu = (float)u / steps;
                    for (int v = 0; v <= steps - u; v++)
                    {
                        float fv = (float)v / steps;
                        float fw = 1f - fu - fv;

                        float px = a.X * fw + b.X * fu + c.X * fv;
                        float py = a.Y * fw + b.Y * fu + c.Y * fv;
                        float pz = a.Z * fw + b.Z * fu + c.Z * fv;

                        int ix = (int)((px - minX) / voxelSize);
                        int iy = (int)((py - minY) / voxelSize);
                        int iz = (int)((pz - minZ) / voxelSize);
                        if (ix < 0) ix = 0; else if (ix >= sizeX) ix = sizeX - 1;
                        if (iy < 0) iy = 0; else if (iy >= sizeY) iy = sizeY - 1;
                        if (iz < 0) iz = 0; else if (iz >= sizeZ) iz = sizeZ - 1;

                        int rgb;
                        if (tex != null)
                        {
                            float tu = uvA.X * fw + uvB.X * fu + uvC.X * fv;
                            float tv = uvA.Y * fw + uvB.Y * fu + uvC.Y * fv;
                            rgb = SampleTextureRGB(tex, tu, tv, out byte alpha);
                            // Alpha cutout — a transparent texel contributes nothing,
                            // so this voxel only becomes solid if an opaque texel hits it.
                            if (alpha < ALPHA_CUTOUT) continue;
                        }
                        else if (useVtxCol)
                        {
                            int r = Math.Clamp((int)((cA.X * fw + cB.X * fu + cC.X * fv) * 255f), 0, 255);
                            int g = Math.Clamp((int)((cA.Y * fw + cB.Y * fu + cC.Y * fv) * 255f), 0, 255);
                            int bcol = Math.Clamp((int)((cA.Z * fw + cB.Z * fu + cC.Z * fv) * 255f), 0, 255);
                            rgb = (r << 16) | (g << 8) | bcol;
                        }
                        else rgb = flatRgb;

                        long key = PackKey(ix, iy, iz);
                        int sr = (rgb >> 16) & 0xFF, sg = (rgb >> 8) & 0xFF, sb = rgb & 0xFF;
                        if (surfaceAccum.TryGetValue(key, out var acc))
                        {
                            surfaceAccum[key] = (acc.R + sr, acc.G + sg, acc.B + sb, acc.N + 1);
                        }
                        else
                        {
                            surfaceAccum[key] = (sr, sg, sb, 1);
                            shellCount++;
                        }
                    }
                }
            }

            if (shellCount == 0)
            {
                status = "No voxels were marked (grid too coarse?). Increase resolution.";
                return null;
            }

            // Collapse each voxel's accumulated samples to a single averaged RGB.
            var surfaceRgb = new Dictionary<long, int>(surfaceAccum.Count);
            foreach (var kvp in surfaceAccum)
            {
                var acc = kvp.Value;
                int r = (int)(acc.R / acc.N);
                int g = (int)(acc.G / acc.N);
                int b = (int)(acc.B / acc.N);
                surfaceRgb[kvp.Key] = (r << 16) | (g << 8) | b;
            }

            // --- Median-cut quantization over all sampled RGBs ---
            // Slot 0 = empty, slot 255 = default gray (interior fill / fallback).
            // User can shrink the palette via VoxelizeSettings.MaxPaletteColors
            // to merge similar shades (poster-style or to stay within a few
            // distinct chisel materials).
            int maxColors = Math.Clamp(settings.MaxPaletteColors, 4, 254);
            var allColors = new List<int>(surfaceRgb.Count);
            foreach (var v in surfaceRgb.Values) allColors.Add(v);
            byte[][] palette = MedianCutPalette(allColors, maxColors, defaultRgb);
            shape.Palette = palette;

            // Build a quick lookup cache: raw 24-bit RGB → palette idx.
            // Most surfaces have ≤ a few thousand distinct colors after sampling,
            // so the cache stays small and the per-voxel nearest-neighbour search
            // (linear over 254 entries) only runs once per unique colour.
            var rgbToIdx = new Dictionary<int, byte>();
            byte NearestIdx(int rgb)
            {
                if (rgbToIdx.TryGetValue(rgb, out var c)) return c;
                int r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
                byte best = 1;
                int bestD = int.MaxValue;
                for (int i = 1; i <= maxColors; i++)
                {
                    var p = palette[i];
                    if (p == null) continue;
                    int dr = p[0] - r, dg = p[1] - g, db = p[2] - b;
                    int d = dr * dr + dg * dg + db * db;
                    if (d < bestD) { bestD = d; best = (byte)i; }
                }
                rgbToIdx[rgb] = best;
                return best;
            }

            // --- Apply palette indices to the voxel grid ---
            foreach (var kvp in surfaceRgb)
            {
                long key = kvp.Key;
                int z = (int)(key & 0xFFFFF);
                int y = (int)((key >> 20) & 0xFFFFF);
                int x = (int)((key >> 40) & 0xFFFFF);
                shape.Voxels[x, y, z] = NearestIdx(kvp.Value);
            }

            // Interior cavities go into reserved slot 255. VoxelsStorage's
            // ComputeUsedPaletteIndices excludes 255 from the per-material list
            // entirely (it's the "base block" sentinel) so the user doesn't have
            // to assign a material for "interior gray", and at chisel time those
            // ops fall through to MaterialIds[0] = whatever block the player put
            // in the world. No extra palette entry, no extra material slot eaten.
            byte interiorIdx = 255;
            int interiorFilled = 0;
            if (settings.FillInterior)
                interiorFilled = FillInterior(shape, sizeX, sizeY, sizeZ, interiorIdx);
            string note = WatertightNote(settings.FillInterior, interiorFilled, sizeX, sizeY, sizeZ);

            if (settings.CenterInBlock)
                CenterInBlockEnvelope(shape, ref sizeX, ref sizeY, ref sizeZ);

            int total = 0;
            for (int x = 0; x < sizeX; x++)
                for (int y = 0; y < sizeY; y++)
                    for (int z = 0; z < sizeZ; z++)
                        if (shape.Voxels[x, y, z] != 0) total++;

            int paletteUsed = 0;
            for (int i = 1; i <= maxColors; i++) if (palette[i] != null) paletteUsed++;
            status = $"Voxelized (textured): {sizeX}×{sizeY}×{sizeZ}, {total:N0} solid voxels, {paletteUsed}/{maxColors} colors (median-cut).{note}";
            return shape;
        }

        /// <summary>
        /// Pads the voxel grid up to the next multiple of 16 along every axis and
        /// shifts the model so it sits centered inside that envelope. The added
        /// border cells stay 0 (empty) so they don't become voxels at chisel time.
        /// Updates sizeX/Y/Z to the new padded dimensions.
        /// </summary>
        private static void CenterInBlockEnvelope(GeneratedShape shape, ref int sizeX, ref int sizeY, ref int sizeZ)
        {
            int padX = (16 - sizeX % 16) % 16;
            int padY = (16 - sizeY % 16) % 16;
            int padZ = (16 - sizeZ % 16) % 16;
            if (padX == 0 && padY == 0 && padZ == 0) return;

            int newX = sizeX + padX;
            int newY = sizeY + padY;
            int newZ = sizeZ + padZ;
            int offX = padX / 2;
            int offY = padY / 2;
            int offZ = padZ / 2;

            var newVoxels = new byte[newX, newY, newZ];
            for (int x = 0; x < sizeX; x++)
                for (int y = 0; y < sizeY; y++)
                    for (int z = 0; z < sizeZ; z++)
                    {
                        byte v = shape.Voxels[x, y, z];
                        if (v != 0) newVoxels[x + offX, y + offY, z + offZ] = v;
                    }

            shape.Voxels = newVoxels;
            sizeX = newX; sizeY = newY; sizeZ = newZ;
        }

        private static int SampleTextureRGB(TextureData tex, float u, float v, out byte alpha)
        {
            // Wrap repeats (typical OBJ behaviour). Negative u/v handled by floor.
            u = u - (float)Math.Floor(u);
            v = v - (float)Math.Floor(v);
            // OBJ V is bottom-up, image rows are top-down → flip vertically.
            int x = (int)(u * tex.W);
            int y = (int)((1f - v) * tex.H);
            if (x < 0) x = 0; else if (x >= tex.W) x = tex.W - 1;
            if (y < 0) y = 0; else if (y >= tex.H) y = tex.H - 1;
            int idx = (y * tex.W + x) * 4;
            alpha = tex.Pixels[idx + 3];
            return (tex.Pixels[idx] << 16)         // R
                 | (tex.Pixels[idx + 1] << 8)      // G
                 |  tex.Pixels[idx + 2];           // B
        }

        // ----------------------------------------------------------------------
        // Median-cut palette generation. Iteratively splits the RGB cube along
        // its longest axis until <maxColors> buckets exist; each bucket's mean
        // becomes a palette entry. Standard Heckbert (1982) algorithm.
        // Slots 1..maxColors get the quantized colors; slot 255 gets defaultRgb
        // (used by interior flood-fill); slot 0 is "empty"; the rest stay
        // pre-seeded gray so a stray write to those indices never crashes.
        // ----------------------------------------------------------------------
        private static byte[][] MedianCutPalette(List<int> allColors, int maxColors, int defaultRgb)
        {
            var palette = new byte[256][];
            for (int i = 0; i < 256; i++)
                palette[i] = new byte[] { 180, 180, 180, 255 };
            palette[255] = new byte[]
            {
                (byte)((defaultRgb >> 16) & 0xFF),
                (byte)((defaultRgb >>  8) & 0xFF),
                (byte) (defaultRgb        & 0xFF),
                255
            };

            if (allColors.Count == 0) return palette;

            // Each bucket is a list of 24-bit packed RGBs.
            var buckets = new List<List<int>> { allColors };

            while (buckets.Count < maxColors)
            {
                int bestIdx = -1;
                int bestExtent = 0;
                int bestAxis = 0; // 0=R, 1=G, 2=B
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
                    if (e > bestExtent)
                    {
                        bestExtent = e; bestIdx = i; bestAxis = candAxis;
                    }
                }
                if (bestIdx < 0) break; // every remaining bucket is uniform

                var bucket = buckets[bestIdx];
                int splitAxis = bestAxis;
                bucket.Sort((x, y) =>
                {
                    int va = (x >> (16 - splitAxis * 8)) & 0xFF;
                    int vb = (y >> (16 - splitAxis * 8)) & 0xFF;
                    return va.CompareTo(vb);
                });
                int mid = bucket.Count / 2;
                var left  = bucket.GetRange(0, mid);
                var right = bucket.GetRange(mid, bucket.Count - mid);
                buckets[bestIdx] = left;
                buckets.Add(right);
            }

            // Average each bucket → palette entry. Skip slot 255 (reserved).
            int slot = 1;
            foreach (var bk in buckets)
            {
                if (slot >= 255) break;
                if (bk.Count == 0) continue;
                long rSum = 0, gSum = 0, bSum = 0;
                foreach (var col in bk)
                {
                    rSum += (col >> 16) & 0xFF;
                    gSum += (col >>  8) & 0xFF;
                    bSum +=  col        & 0xFF;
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
            // Mark unused slots null so NearestIdx skips them.
            for (int i = slot; i < 255; i++) palette[i] = null;
            return palette;
        }

        /// <summary>
        /// Flood-fills "outside" from the 6 faces of the grid, then marks every
        /// unvisited empty cell as interior (painted with <paramref name="interiorColor"/>).
        /// If the shell has holes, outside leaks in — the result is then just the shell,
        /// which is fine for non-watertight meshes.
        /// </summary>
        private static int FillInterior(GeneratedShape shape, int sx, int sy, int sz, byte interiorColor)
        {
            // outside[x,y,z] = true if reachable from any border empty cell.
            var outside = new bool[sx, sy, sz];
            var stack = new Stack<(int x, int y, int z)>();

            void Seed(int x, int y, int z)
            {
                if (x < 0 || x >= sx || y < 0 || y >= sy || z < 0 || z >= sz) return;
                if (shape.Voxels[x, y, z] != 0) return;
                if (outside[x, y, z]) return;
                outside[x, y, z] = true;
                stack.Push((x, y, z));
            }

            for (int x = 0; x < sx; x++)
                for (int y = 0; y < sy; y++) { Seed(x, y, 0); Seed(x, y, sz - 1); }
            for (int x = 0; x < sx; x++)
                for (int z = 0; z < sz; z++) { Seed(x, 0, z); Seed(x, sy - 1, z); }
            for (int y = 0; y < sy; y++)
                for (int z = 0; z < sz; z++) { Seed(0, y, z); Seed(sx - 1, y, z); }

            while (stack.Count > 0)
            {
                var (x, y, z) = stack.Pop();
                Seed(x + 1, y, z); Seed(x - 1, y, z);
                Seed(x, y + 1, z); Seed(x, y - 1, z);
                Seed(x, y, z + 1); Seed(x, y, z - 1);
            }

            int filled = 0;
            for (int x = 0; x < sx; x++)
                for (int y = 0; y < sy; y++)
                    for (int z = 0; z < sz; z++)
                        if (shape.Voxels[x, y, z] == 0 && !outside[x, y, z])
                        {
                            shape.Voxels[x, y, z] = interiorColor;
                            filled++;
                        }
            return filled;
        }

        private static float Distance(ObjVec3 a, ObjVec3 b)
        {
            float dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>
        /// Soft warning appended to the status line. When interior fill was
        /// requested but enclosed nothing on a model that's a genuine 3D volume
        /// (every axis ≥ 3 voxels), the shell most likely has holes and the
        /// flood-fill leaked all the way through — so the model came out hollow.
        /// Helps explain the common "why is my imported model just a shell?".
        /// </summary>
        private static string WatertightNote(bool fillRequested, int interiorFilled, int sx, int sy, int sz)
        {
            if (fillRequested && interiorFilled == 0
                && Math.Min(sx, Math.Min(sy, sz)) >= 3)
                return "  ⚠ interior not filled — mesh may not be watertight (result is shell-only).";
            return "";
        }
    }
}
