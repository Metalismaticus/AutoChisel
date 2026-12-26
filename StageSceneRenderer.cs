using System;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    /// <summary>Shared stage scene for every preview: backdrop, ground (grid or game
    /// ground texture), shadow, border and the block ruler overlay. Uses the same
    /// SceneProjection as the CPU/GPU model textures so the ground stays anchored to
    /// the occupied model bounds during rotate, zoom, Home and auto-spin.</summary>
    internal static class StageSceneRenderer
    {
        public const int RulerBlockVoxels = 16;
        public const double BaseStageMaxZoom = 2.4;
        public const double BaseMaterialMaxZoom = 2.2;
        public const double MaxAdaptiveZoom = 96.0;
        public const double ZoomTargetBlockPx = 32.0;
        public const double GridBaseStep = 4.0;
        public const double GridMinSpacing = 14.0;
        public const double GridFootprintMargin = 1.25;
        public const int MaxGridSegments = 512;

        private static readonly int[] RulerFaceCorners =
        {
            0,0,0, 0,1,0, 1,1,0, 1,0,0, // -Z
            1,0,0, 1,1,0, 1,1,1, 1,0,1, // +X
            0,0,1, 1,0,1, 1,1,1, 0,1,1, // +Z
            0,0,0, 0,0,1, 0,1,1, 0,1,0, // -X
            0,1,0, 0,1,1, 1,1,1, 1,1,0, // +Y
            0,0,0, 1,0,0, 1,0,1, 0,0,1  // -Y
        };
        private static readonly int[] RulerFaceNormals =
        {
            0, 0, -1,
            1, 0, 0,
            0, 0, 1,
            -1, 0, 0,
            0, 1, 0,
            0, -1, 0
        };
        private static readonly int[] RulerFillColors =
        {
            255, 190, 90,   // X / width: amber
            120, 224, 170,  // Y / height: mint
            110, 175, 255   // Z / depth: blue
        };

        private static ICoreClientAPI groundCapi;
        private static bool groundAttempted, groundOk;
        private static long groundRetryAt;
        private static byte[] groundPixels;
        private static int groundW, groundH;

        private static readonly object stageBackgroundLock = new object();
        private static ImageSurface stageBackground;
        private static int stageBackgroundW, stageBackgroundH;
        private static double stageBackgroundScale;
        private static bool stageBackgroundGrid;

        public static double SquareSize(double w, double h, double zoom)
        {
            double s = GuiElement.scaled(1);
            return Math.Max(0, (Math.Min(w, h) - 18 * s) * Math.Max(0, zoom));
        }

        public static double BaseViewSquare(SceneBounds bounds, double yaw, double pitch, double w, double h)
        {
            double s = GuiElement.scaled(1);
            double availW = w - 18 * s, availH = h - 18 * s;
            if (!bounds.Valid || availW <= 0 || availH <= 0) return 0;
            var proj = SceneProjection.Create(bounds, yaw, pitch);
            if (!proj.Valid) return 0;
            double ndcX = 0, ndcY = 0;
            for (int ix = 0; ix < 2; ix++)
            {
                int vx = ix == 0 ? bounds.MinX : bounds.MaxX + 1;
                for (int iy = 0; iy < 2; iy++)
                {
                    int vy = iy == 0 ? bounds.MinY : bounds.MaxY + 1;
                    for (int iz = 0; iz < 2; iz++)
                    {
                        int vz = iz == 0 ? bounds.MinZ : bounds.MaxZ + 1;
                        proj.Project(vx, vy, vz, out double px, out double py, out _);
                        if (Math.Abs(px) > ndcX) ndcX = Math.Abs(px);
                        if (Math.Abs(py) > ndcY) ndcY = Math.Abs(py);
                    }
                }
            }
            double sx = ndcX > 1e-9 ? availW * 0.88 / ndcX : double.MaxValue;
            double sy = ndcY > 1e-9 ? availH * 0.88 / ndcY : double.MaxValue;
            double legacy = Math.Min(availW, availH);
            double aspect = Math.Min(sx, sy);
            if (double.IsInfinity(aspect) || double.IsNaN(aspect)) return Math.Max(0, legacy);
            // Small models already show a 16-voxel block at 32px in the legacy square; blend into
            // the aspect-aware fit only once the model is too large for that detail density.
            double fullPpv = ZoomTargetBlockPx / RulerBlockVoxels;
            double legacyPpv = Math.Abs(proj.Fit) * legacy;
            double t = Math.Clamp((fullPpv - legacyPpv) / (0.75 * fullPpv), 0.0, 1.0);
            t = t * t * (3.0 - 2.0 * t);
            return Math.Max(0, legacy + (aspect - legacy) * t);
        }

        public static double SceneSquare(StageSceneParams scene, double w, double h)
        {
            double zoom = scene != null ? Math.Max(0, scene.Zoom) : 1.0;
            if (scene != null && scene.SquareSize > 0)
                return Math.Max(0, scene.SquareSize * zoom);
            if (scene != null && scene.Loaded && scene.Bounds.Valid)
                return Math.Max(0, BaseViewSquare(scene.Bounds, scene.Yaw, scene.Pitch, w, h) * zoom);
            return SquareSize(w, h, zoom);
        }

        public static double GridStep(SceneProjection proj, double squarePx, double guiScale = 1.0)
        {
            double pxPerVoxel = Math.Abs(proj.Fit) * Math.Max(0, squarePx) * 0.5;
            double minSpacing = GridMinSpacing * Math.Max(0.25, guiScale);
            double step = GridBaseStep;
            if (pxPerVoxel <= 1e-12) return step;
            for (int i = 0; i < 40 && step * pxPerVoxel < minSpacing; i++) step *= 2.0;
            return step;
        }

        public static double GridHalfExtent(SceneBounds bounds, SceneProjection proj, double squarePx,
            double stageW, double stageH, double step, double guiScale = 1.0)
        {
            step = Math.Max(GridBaseStep, step);
            if (!bounds.Valid) return Math.Max(step, 60.0);
            double footprint = GridFootprintMargin * Math.Max(bounds.HalfX, bounds.HalfZ);
            double desired = footprint;
            double ppv = Math.Abs(proj.Fit) * Math.Max(0, squarePx) * 0.5;
            if (ppv > 1e-12 && stageW > 0 && stageH > 0)
            {
                double halfDiagPx = 0.5 * Math.Sqrt(stageW * stageW + stageH * stageH);
                // Floor plane sits HalfY below the model center; cover the stage and that offset.
                double floorOffset = Math.Abs(bounds.HalfY * Math.Cos(proj.Pitch));
                double visible = halfDiagPx / ppv + floorOffset + 2.0 * GridBaseStep;
                if (visible > desired) desired = visible;
            }
            return Math.Max(step, Math.Ceiling(desired / step) * step);
        }

        public static double GridDrawStep(SceneBounds bounds, SceneProjection proj, double squarePx,
            double stageW, double stageH, double guiScale = 1.0)
        {
            double step = GridStep(proj, squarePx, guiScale);
            for (int i = 0; i < 24; i++)
            {
                double half = GridHalfExtent(bounds, proj, squarePx, stageW, stageH, step, guiScale);
                double segments = 2.0 * (2.0 * Math.Floor(half / step + 1e-9) + 1.0);
                if (segments <= MaxGridSegments) break;
                step *= 2.0;
            }
            return step;
        }

        public static double MaxZoom(SceneBounds bounds, double baseSquarePx, double guiScale = 1.0,
            double baseMax = BaseStageMaxZoom)
        {
            if (!bounds.Valid || baseSquarePx <= 0) return baseMax;
            double diag = Math.Sqrt((double)bounds.SizeX * bounds.SizeX +
                (double)bounds.SizeY * bounds.SizeY + (double)bounds.SizeZ * bounds.SizeZ);
            if (diag <= 0) return baseMax;
            double minPxPerVoxel = 0.88 * baseSquarePx / diag;
            double needed = ZoomTargetBlockPx * Math.Max(0.25, guiScale) /
                Math.Max(1e-9, minPxPerVoxel * RulerBlockVoxels);
            return Math.Clamp(Math.Max(baseMax, needed), baseMax, MaxAdaptiveZoom);
        }

        public static double NextZoom(double current, double delta, double minZoom, double maxZoom, double baseMax)
        {
            maxZoom = Math.Max(minZoom, maxZoom);
            current = Math.Clamp(current, minZoom, maxZoom);
            double scale = Math.Max(1.0, current / Math.Max(0.01, baseMax));
            return Math.Clamp(current + delta * scale, minZoom, maxZoom);
        }

        public static void DrawBackdrop(ICoreClientAPI capi, Context ctx,
            double x, double y, double w, double h, StageSceneParams scene)
        {
            if (ctx == null || w <= 1 || h <= 1) return;
            double s = GuiElement.scaled(1);
            StageGroundMode ground = scene != null ? scene.Ground : StageGroundMode.Grid;
            bool loaded = scene != null && scene.Loaded && scene.Bounds.Valid;
            double square = loaded ? SceneSquare(scene, w, h) : 0;

            ctx.Save();
            ctx.Rectangle(x, y, w, h);
            ctx.Clip();

            DrawStageBackground(ctx, x, y, w, h, s, ground == StageGroundMode.Grid);

            if (loaded && square > 1)
            {
                var proj = SceneProjection.Create(scene.Bounds, scene.Yaw, scene.Pitch);
                double floorY = scene.Bounds.MinY;
                double fx = scene.Bounds.CenterX;
                double fz = scene.Bounds.CenterZ;
                double step = GridDrawStep(scene.Bounds, proj, square, w, h, s);
                double half = GridHalfExtent(scene.Bounds, proj, square, w, h, step, s);

                if (ground == StageGroundMode.GameTexture)
                {
                    if (!TryDrawGroundTexture(capi, ctx, proj, scene.Bounds, x, y, w, h, square, fx, fz, half))
                        DrawFloorGrid(ctx, proj, x, y, w, h, square, fx, floorY, fz, half, step, s);
                }
                else if (ground == StageGroundMode.Grid)
                {
                    DrawFloorGrid(ctx, proj, x, y, w, h, square, fx, floorY, fz, half, step, s);
                }

                DrawShadow(ctx, proj, scene.Bounds, x, y, w, h, square, fx, floorY, fz);
            }

            VoxelTheme.FillBox(ctx, x, y, w, Math.Min(h, 6 * s), 0, 0, 0, 0.16);
            VoxelTheme.FillBox(ctx, x, y + h - Math.Min(h, 3 * s), w, Math.Min(h, 3 * s), 255, 255, 255, 0.04);
            VoxelTheme.SetColor(ctx, 16, 24, 27, 1);
            ctx.LineWidth = Math.Max(1, 2 * s);
            ctx.Rectangle(x + s, y + s, w - 2 * s, h - 2 * s);
            ctx.Stroke();
            ctx.Restore();
        }

        private static void DrawStageBackground(Context ctx, double x, double y,
            double w, double h, double s, bool grid)
        {
            if (w != Math.Truncate(w) || h != Math.Truncate(h) || w <= 0 || h <= 0 || w > 4096 || h > 4096)
            {
                VoxelTheme.DrawStage(ctx, x, y, w, h, 1, grid);
                return;
            }
            int iw = (int)w, ih = (int)h;
            lock (stageBackgroundLock)
            {
                if (stageBackground == null || stageBackgroundW != iw || stageBackgroundH != ih
                    || stageBackgroundScale != s || stageBackgroundGrid != grid)
                {
                    try { stageBackground?.Dispose(); } catch { }
                    stageBackground = new ImageSurface(Format.ARGB32, iw, ih);
                    using (var backgroundContext = new Context(stageBackground))
                    {
                        VoxelTheme.DrawStage(backgroundContext, 0, 0, w, h, 1, grid);
                    }
                    stageBackground.Flush();
                    stageBackgroundW = iw; stageBackgroundH = ih;
                    stageBackgroundScale = s; stageBackgroundGrid = grid;
                }
                ctx.Save();
                ctx.Translate(x, y);
                ctx.SetSourceSurface(stageBackground, 0, 0);
                ctx.Paint();
                ctx.Restore();
            }
        }

        private static void DrawFloorGrid(Context ctx, SceneProjection proj,
            double x, double y, double w, double h, double square,
            double fx, double floorY, double fz, double half, double step, double s)
        {
            double gx = x + w * 0.5, gy = y + h * 0.81;
            using var grad = new RadialGradient(gx, gy, 0, gx, gy, Math.Max(w, h) * 0.48);
            grad.AddColorStop(0, new Color(134 / 255.0, 255 / 255.0, 218 / 255.0, 0x88 / 255.0));
            grad.AddColorStop(1, new Color(134 / 255.0, 255 / 255.0, 218 / 255.0, 0));
            ctx.SetSource(grad);
            ctx.LineWidth = Math.Max(1, 1.4 * s);
            // Fast antialias keeps long floor grids cheap on large models.
            Antialias previousAntialias = ctx.Antialias;
            ctx.Antialias = Antialias.Fast;
            int gridSteps = (int)Math.Floor(half / step + 1e-9);
            for (int gi = -gridSteps; gi <= gridSteps; gi++)
            {
                double d = gi * step;
                ProjectScreen(proj, x, y, w, h, square, fx + d, floorY, fz - half, out double ax, out double ay);
                ProjectScreen(proj, x, y, w, h, square, fx + d, floorY, fz + half, out double bx, out double by);
                ctx.MoveTo(ax, ay);
                ctx.LineTo(bx, by);
                ProjectScreen(proj, x, y, w, h, square, fx - half, floorY, fz + d, out ax, out ay);
                ProjectScreen(proj, x, y, w, h, square, fx + half, floorY, fz + d, out bx, out by);
                ctx.MoveTo(ax, ay);
                ctx.LineTo(bx, by);
            }
            ctx.Stroke();
            ctx.Antialias = previousAntialias;
        }

        private static void DrawShadow(Context ctx, SceneProjection proj, SceneBounds bounds,
            double x, double y, double w, double h, double square,
            double fx, double floorY, double fz)
        {
            ProjectScreen(proj, x, y, w, h, square, fx, floorY, fz, out double sx, out double sy);
            double footprintPx = Math.Max(bounds.SizeX, bounds.SizeZ) * proj.Fit * square * 0.5;
            double radius = Math.Max(1, footprintPx * 0.86);
            ctx.Save();
            ctx.Translate(sx, sy);
            ctx.Scale(1, 0.24);
            using var shadow = new RadialGradient(0, 0, 0, 0, 0, radius);
            shadow.AddColorStop(0, new Color(14 / 255.0, 9 / 255.0, 7 / 255.0, 0xaa / 255.0));
            shadow.AddColorStop(1, new Color(18 / 255.0, 11 / 255.0, 9 / 255.0, 0));
            ctx.SetSource(shadow);
            ctx.Rectangle(-radius, -radius, 2 * radius, 2 * radius);
            ctx.Fill();
            ctx.Restore();
        }

        private static bool TryDrawGroundTexture(ICoreClientAPI capi, Context ctx, SceneProjection proj,
            SceneBounds bounds, double x, double y, double w, double h, double square,
            double fx, double fz, double half)
        {
            if (!TryGetGroundTexture(capi, out byte[] bgra, out int texW, out int texH)) return false;
            double floorY = bounds.MinY;
            double x0 = fx - half, x1 = fx + half, z0 = fz - half, z1 = fz + half;
            bool saved = false;
            try
            {
                // Pattern origin at the model's bottom corner keeps the texture glued to the model.
                double ox = bounds.MinX, oz = bounds.MinZ;
                ProjectScreen(proj, x, y, w, h, square, ox, floorY, oz, out double s0x, out double s0y);
                ProjectScreen(proj, x, y, w, h, square, ox + 1, floorY, oz, out double s1x, out double s1y);
                ProjectScreen(proj, x, y, w, h, square, ox, floorY, oz + 1, out double s2x, out double s2y);
                double ux = s1x - s0x, uy = s1y - s0y;
                double vx = s2x - s0x, vy = s2y - s0y;
                double det = ux * vy - vx * uy;
                if (Math.Abs(det) < 1e-9) return false; // floor seen edge-on: grid fallback

                // Cairo maps user space to pattern space; invert the voxel->screen
                // axes so one 16-voxel game block spans one texture tile, anchored at
                // the occupied bounds minimum corner.
                double texelPerBlockX = texW / (double)RulerBlockVoxels;
                double texelPerBlockY = texH / (double)RulerBlockVoxels;
                double mxx = texelPerBlockX * vy / det;
                double mxy = -texelPerBlockX * vx / det;
                double myx = -texelPerBlockY * uy / det;
                double myy = texelPerBlockY * ux / det;

                ctx.Save();
                saved = true;
                ProjectScreen(proj, x, y, w, h, square, x0, floorY, z0, out double ax, out double ay);
                ProjectScreen(proj, x, y, w, h, square, x1, floorY, z0, out double bx, out double by);
                ProjectScreen(proj, x, y, w, h, square, x1, floorY, z1, out double cx, out double cy);
                ProjectScreen(proj, x, y, w, h, square, x0, floorY, z1, out double dx, out double dy);
                ctx.MoveTo(ax, ay);
                ctx.LineTo(bx, by);
                ctx.LineTo(cx, cy);
                ctx.LineTo(dx, dy);
                ctx.ClosePath();
                ctx.Clip();

                using (var surface = new ImageSurface(Format.Argb32, texW, texH))
                {
                    System.Runtime.InteropServices.Marshal.Copy(bgra, 0, surface.DataPtr, bgra.Length);
                    surface.MarkDirty();
                    using (var pattern = new SurfacePattern(surface))
                    {
                        pattern.Extend = Extend.Repeat;
                        pattern.Filter = Filter.Bilinear;
                        pattern.Matrix = new Matrix
                        {
                            Xx = mxx,
                            Xy = mxy,
                            Yx = myx,
                            Yy = myy,
                            X0 = -(mxx * s0x + mxy * s0y),
                            Y0 = -(myx * s0x + myy * s0y)
                        };
                        ctx.SetSource(pattern);
                        ctx.PaintWithAlpha(0.86);
                    }
                }
                ctx.SetSourceRGBA(0, 0, 0, 1);
                ctx.Restore();
                saved = false;
                return true;
            }
            catch
            {
                if (saved) { try { ctx.Restore(); } catch { } }
                return false;
            }
        }

        private static bool TryGetGroundTexture(ICoreClientAPI capi, out byte[] bgra, out int texW, out int texH)
        {
            bgra = null;
            texW = texH = 0;
            if (capi == null) return false;
            if (!ReferenceEquals(capi, groundCapi))
            {
                groundCapi = capi;
                groundAttempted = false;
                groundOk = false;
                groundPixels = null;
                groundW = groundH = 0;
            }
            if (groundOk)
            {
                bgra = groundPixels;
                texW = groundW;
                texH = groundH;
                return true;
            }
            long now = 0;
            try { now = capi.ElapsedMilliseconds; } catch { }
            if (groundAttempted && now < groundRetryAt) return false;
            groundAttempted = true;
            groundRetryAt = now + 4000;

            try
            {
                var assets = capi.Assets;
                if (assets == null) return false;
                string[] candidates =
                {
                    "survival:textures/block/soil/fertmedium.png",
                    "game:textures/block/soil/fertmedium.png",
                    "survival:textures/block/soil/fertlow.png",
                    "game:textures/block/soil/fertlow.png"
                };
                foreach (string raw in candidates)
                {
                    try
                    {
                        int colon = raw.IndexOf(':');
                        if (colon <= 0) continue;
                        var loc = new AssetLocation(raw.Substring(0, colon), raw.Substring(colon + 1));
                        var asset = assets.TryGet(loc, true);
                        if (asset == null) continue;
                        var bmp = asset.ToBitmap(capi);
                        if (bmp == null) continue;
                        try
                        {
                            int bw = bmp.Width, bh = bmp.Height;
                            if (bw <= 0 || bh <= 0) continue;
                            byte[] pixels = new byte[bw * bh * 4];
                            for (int yy = 0; yy < bh; yy++)
                            {
                                int o = yy * bw * 4;
                                for (int xx = 0; xx < bw; xx++, o += 4)
                                {
                                    var c = bmp.GetPixel(xx, yy);
                                    pixels[o] = c.Blue;
                                    pixels[o + 1] = c.Green;
                                    pixels[o + 2] = c.Red;
                                    pixels[o + 3] = 255;
                                }
                            }
                            groundPixels = pixels;
                            groundW = bw;
                            groundH = bh;
                            groundOk = true;
                            bgra = groundPixels;
                            texW = bw;
                            texH = bh;
                            return true;
                        }
                        finally
                        {
                            try { bmp.Dispose(); } catch { }
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        /// <summary>Block ruler overlay: semi-transparent game-block cubes (16 voxels, last
        /// block truncated) along +X, +Y, +Z from the bottom minimum corner, plus
        /// width/height/depth labels with both block count and exact voxel count.</summary>
        /// <summary>Full ruler overlay (guides and labels) for standalone surfaces and tests.
        /// Stage previews draw guides behind the opaque model and labels in front.</summary>
        public static void DrawRuler(Context ctx, double x, double y, double w, double h, StageSceneParams scene)
        {
            DrawRulerLayer(ctx, x, y, w, h, scene, true, true);
        }

        /// <summary>Block guide cubes along +X/+Y/+Z. Draw before the model texture so
        /// opaque model pixels occlude the guides instead of letting them show through.</summary>
        public static void DrawRulerGuides(Context ctx, double x, double y, double w, double h, StageSceneParams scene)
        {
            DrawRulerLayer(ctx, x, y, w, h, scene, true, false);
        }

        /// <summary>Dimension labels and panels. Draw after the model texture so useful
        /// block/voxel measurements stay readable in front of the model.</summary>
        public static void DrawRulerLabels(Context ctx, double x, double y, double w, double h, StageSceneParams scene)
        {
            DrawRulerLayer(ctx, x, y, w, h, scene, false, true);
        }

        private static void DrawRulerLayer(Context ctx, double x, double y, double w, double h,
            StageSceneParams scene, bool guides, bool labels)
        {
            if (ctx == null || scene == null || !scene.Loaded || !scene.Ruler || w <= 1 || h <= 1) return;
            var bounds = scene.Bounds;
            if (!bounds.Valid) return;
            double square = SceneSquare(scene, w, h);
            if (square <= 1) return;
            double s = GuiElement.scaled(1);
            var proj = SceneProjection.Create(bounds, scene.Yaw, scene.Pitch);
            bool ru = IsRussianLanguage();
            int sx = bounds.SizeX, sy = bounds.SizeY, sz = bounds.SizeZ;
            double ox = bounds.MinX, oy = bounds.MinY, oz = bounds.MinZ;
            int crossX = Math.Min(RulerBlockVoxels, sx);
            int crossY = Math.Min(RulerBlockVoxels, sy);
            int crossZ = Math.Min(RulerBlockVoxels, sz);

            ctx.Save();
            ctx.Rectangle(x, y, w, h);
            ctx.Clip();

            if (guides)
            {
                int[] lengthsX = RulerSegments(sx);
                for (int i = 0; i < lengthsX.Length; i++)
                    DrawRulerBox(ctx, proj, x, y, w, h, square, s,
                        ox + i * RulerBlockVoxels, oy, oz,
                        lengthsX[i], crossY, crossZ,
                        RulerFillColors[0], RulerFillColors[1], RulerFillColors[2]);

                int[] lengthsY = RulerSegments(sy);
                for (int i = 0; i < lengthsY.Length; i++)
                    DrawRulerBox(ctx, proj, x, y, w, h, square, s,
                        ox, oy + i * RulerBlockVoxels, oz,
                        crossX, lengthsY[i], crossZ,
                        RulerFillColors[3], RulerFillColors[4], RulerFillColors[5]);

                int[] lengthsZ = RulerSegments(sz);
                for (int i = 0; i < lengthsZ.Length; i++)
                    DrawRulerBox(ctx, proj, x, y, w, h, square, s,
                        ox, oy, oz + i * RulerBlockVoxels,
                        crossX, crossY, lengthsZ[i],
                        RulerFillColors[6], RulerFillColors[7], RulerFillColors[8]);
            }

            if (labels)
            {
                var boxes = LayoutRulerLabels(ctx, proj, bounds, square, x, y, w, h, ru);
                for (int i = 0; i < boxes.Length; i++)
                    DrawRulerLabel(ctx, boxes[i], s);
            }

            ctx.Restore();
        }

        internal static int RulerBlockCount(int voxels) => voxels <= 0 ? 0 : (voxels + RulerBlockVoxels - 1) / RulerBlockVoxels;

        internal static int[] RulerSegments(int voxels)
        {
            if (voxels <= 0) return Array.Empty<int>();
            int blocks = RulerBlockCount(voxels);
            int[] lengths = new int[blocks];
            for (int i = 0; i < blocks; i++)
                lengths[i] = Math.Min(RulerBlockVoxels, voxels - i * RulerBlockVoxels);
            return lengths;
        }

        internal static string FormatRulerLabel(string axisName, int voxels, bool russian)
        {
            int blocks = RulerBlockCount(voxels);
            return russian
                ? $"{axisName}: {blocks} бл. ({voxels} вокс.)"
                : $"{axisName}: {blocks} blk ({voxels} vox)";
        }

        private static bool IsRussianLanguage()
        {
            try { return ModSettings.Instance != null && ModSettings.Instance.Language == Lang.Language.Russian; }
            catch { return false; }
        }

        private static void DrawRulerBox(Context ctx, SceneProjection proj,
            double x, double y, double w, double h, double square, double s,
            double bx, double by, double bz, double sx, double sy, double sz,
            int cr, int cg, int cb)
        {
            for (int f = 0; f < 6; f++)
            {
                proj.RotateVector(RulerFaceNormals[f * 3], RulerFaceNormals[f * 3 + 1], RulerFaceNormals[f * 3 + 2],
                    out _, out _, out double normalDepth);
                if (normalDepth >= -1e-6) continue; // back-facing (larger depth is farther)

                int cBase = f * 12;
                for (int k = 0; k < 4; k++)
                {
                    int ci = cBase + k * 3;
                    double vx = bx + RulerFaceCorners[ci] * sx;
                    double vy = by + RulerFaceCorners[ci + 1] * sy;
                    double vz = bz + RulerFaceCorners[ci + 2] * sz;
                    ProjectScreen(proj, x, y, w, h, square, vx, vy, vz, out double px, out double py);
                    if (k == 0) ctx.MoveTo(px, py);
                    else ctx.LineTo(px, py);
                }
                ctx.ClosePath();
                double shade = f == 4 ? 1.12 : f == 5 ? 0.78 : (f == 1 || f == 3) ? 0.96 : 0.86;
                ctx.SetSourceRGBA(Math.Min(255, cr * shade) / 255.0,
                    Math.Min(255, cg * shade) / 255.0, Math.Min(255, cb * shade) / 255.0, 0.24);
                ctx.FillPreserve();
                ctx.SetSourceRGBA(Math.Min(255, cr * shade + 35) / 255.0,
                    Math.Min(255, cg * shade + 35) / 255.0, Math.Min(255, cb * shade + 35) / 255.0, 0.9);
                ctx.LineWidth = Math.Max(1, 1.1 * s);
                ctx.Stroke();
            }
        }

        internal struct RulerLabelBox
        {
            public string Text;
            public double OriginX, OriginY, EndX, EndY;
            public double CenterX, CenterY, Width, Height, FontSize;
            public TextExtents Extents;
            public int R, G, B;
        }

        // Layouts keep the three labels apart when projected axes coincide and shrink
        // the font only when the preview is too narrow/short for the stacked boxes.
        internal static RulerLabelBox[] LayoutRulerLabels(Context ctx, SceneProjection proj,
            SceneBounds bounds, double square, double x, double y, double w, double h, bool ru)
        {
            double s = Math.Max(1.0, GuiElement.scaled(1));
            string[] names = ru
                ? new[] { "Ширина", "Высота", "Глубина" }
                : new[] { "Width", "Height", "Depth" };
            int[] sizes = { bounds.SizeX, bounds.SizeY, bounds.SizeZ };
            double ox = bounds.MinX, oy = bounds.MinY, oz = bounds.MinZ;
            ProjectScreen(proj, x, y, w, h, square, ox, oy, oz, out double originX, out double originY);
            var boxes = new RulerLabelBox[3];
            for (int i = 0; i < 3; i++)
            {
                double ex = ox + (i == 0 ? bounds.SizeX : 0);
                double ey = oy + (i == 1 ? bounds.SizeY : 0);
                double ez = oz + (i == 2 ? bounds.SizeZ : 0);
                ProjectScreen(proj, x, y, w, h, square, ex, ey, ez, out double endX, out double endY);
                boxes[i] = new RulerLabelBox
                {
                    Text = FormatRulerLabel(names[i], sizes[i], ru),
                    OriginX = originX, OriginY = originY, EndX = endX, EndY = endY,
                    R = RulerFillColors[i * 3], G = RulerFillColors[i * 3 + 1], B = RulerFillColors[i * 3 + 2]
                };
            }

            UiFonts.SelectMono(ctx, FontWeight.Bold);
            double margin = Math.Min(6 * s, Math.Min(w, h) * 0.08);
            double left = x + margin, right = x + w - margin;
            double top = y + margin, bottom = y + h - margin;
            double innerW = Math.Max(1, right - left);
            double innerH = Math.Max(1, bottom - top);
            double baseFont = Math.Max(9, 11 * s);
            MeasureRulerBoxes(ctx, boxes, baseFont, s, out double maxBoxW, out double totalH);
            double fontSize = baseFont;
            if (maxBoxW > innerW || totalH > innerH)
            {
                double lo = 1.0, hi = baseFont;
                MeasureRulerBoxes(ctx, boxes, lo, s, out maxBoxW, out totalH);
                if (maxBoxW <= innerW && totalH <= innerH)
                {
                    for (int iter = 0; iter < 20; iter++)
                    {
                        double mid = (lo + hi) * 0.5;
                        MeasureRulerBoxes(ctx, boxes, mid, s, out maxBoxW, out totalH);
                        if (maxBoxW <= innerW && totalH <= innerH) lo = mid; else hi = mid;
                    }
                    fontSize = lo;
                }
                else fontSize = lo;
                MeasureRulerBoxes(ctx, boxes, fontSize, s, out maxBoxW, out totalH);
            }

            double gap = RulerLabelGap(fontSize, s);
            for (int i = 0; i < boxes.Length; i++)
            {
                var b = boxes[i];
                double dx = b.EndX - b.OriginX, dy = b.EndY - b.OriginY;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-3) { dx = 0; dy = 1; len = 1; }
                dx /= len;
                dy /= len;
                double pad = 8 * s + (Math.Abs(dx) * b.Extents.Width + Math.Abs(dy) * b.Extents.Height) * 0.5;
                double cx = b.EndX + dx * pad;
                double cy = b.EndY + dy * pad;
                double minX = left + b.Width * 0.5, maxX = right - b.Width * 0.5;
                if (maxX < minX) { minX = maxX = (left + right) * 0.5; }
                double minY = top + b.Height * 0.5, maxY = bottom - b.Height * 0.5;
                if (maxY < minY) { minY = maxY = (top + bottom) * 0.5; }
                b.CenterX = Math.Clamp(cx, minX, maxX);
                b.CenterY = Math.Clamp(cy, minY, maxY);
                boxes[i] = b;
            }

            bool overlap = false;
            for (int i = 0; i < boxes.Length && !overlap; i++)
                for (int j = i + 1; j < boxes.Length; j++)
                    if (RulerBoxesOverlap(boxes[i], boxes[j], gap)) { overlap = true; break; }
            if (overlap)
            {
                int[] order = { 0, 1, 2 };
                Array.Sort(order, (a, b) =>
                {
                    int c = boxes[a].CenterY.CompareTo(boxes[b].CenterY);
                    return c != 0 ? c : a.CompareTo(b);
                });
                double meanY = (boxes[0].CenterY + boxes[1].CenterY + boxes[2].CenterY) / 3.0;
                double maxTop = bottom - totalH;
                if (maxTop < top) maxTop = top;
                double cursor = Math.Clamp(meanY - totalH * 0.5, top, maxTop);
                for (int k = 0; k < order.Length; k++)
                {
                    int i = order[k];
                    boxes[i].CenterY = cursor + boxes[i].Height * 0.5;
                    cursor += boxes[i].Height + gap;
                }
            }
            return boxes;
        }

        private static double RulerLabelGap(double fontSize, double s)
            => Math.Max(1.0, Math.Min(3 * s, fontSize * 0.3));

        private static void MeasureRulerBoxes(Context ctx, RulerLabelBox[] boxes, double fontSize,
            double s, out double maxBoxW, out double totalH)
        {
            ctx.SetFontSize(fontSize);
            maxBoxW = 0;
            totalH = 0;
            for (int i = 0; i < boxes.Length; i++)
            {
                var b = boxes[i];
                b.Extents = ctx.TextExtents(b.Text);
                b.FontSize = fontSize;
                b.Width = b.Extents.Width + 8 * s;
                b.Height = b.Extents.Height + 4 * s;
                boxes[i] = b;
                maxBoxW = Math.Max(maxBoxW, b.Width);
                totalH += b.Height;
            }
            totalH += RulerLabelGap(fontSize, s) * (boxes.Length - 1);
        }

        private static bool RulerBoxesOverlap(RulerLabelBox a, RulerLabelBox b, double gap)
        {
            return a.CenterX - a.Width * 0.5 < b.CenterX + b.Width * 0.5 + gap
                && b.CenterX - b.Width * 0.5 < a.CenterX + a.Width * 0.5 + gap
                && a.CenterY - a.Height * 0.5 < b.CenterY + b.Height * 0.5 + gap
                && b.CenterY - b.Height * 0.5 < a.CenterY + a.Height * 0.5 + gap;
        }

        private static void DrawRulerLabel(Context ctx, RulerLabelBox label, double s)
        {
            double cx = label.CenterX, cy = label.CenterY;
            double boxX = cx - label.Width * 0.5;
            double boxY = cy - label.Height * 0.5;
            ctx.SetSourceRGBA(10 / 255.0, 18 / 255.0, 20 / 255.0, 0.78);
            ctx.Rectangle(boxX, boxY, label.Width, label.Height);
            ctx.Fill();
            ctx.SetSourceRGBA(label.R / 255.0, label.G / 255.0, label.B / 255.0, 0.9);
            ctx.LineWidth = Math.Max(1, 1 * s);
            ctx.Rectangle(boxX, boxY, label.Width, label.Height);
            ctx.Stroke();
            ctx.SetSourceRGBA(238 / 255.0, 248 / 255.0, 244 / 255.0, 1);
            ctx.SetFontSize(label.FontSize);
            double baseline = cy - label.Extents.Height * 0.5 - label.Extents.YBearing;
            ctx.MoveTo(cx - label.Extents.Width * 0.5 - label.Extents.XBearing, baseline);
            ctx.ShowText(label.Text);
        }

        private static void ProjectScreen(SceneProjection proj, double x, double y, double w, double h,
            double square, double vx, double vy, double vz, out double sx, out double sy)
        {
            proj.Project(vx, vy, vz, out double ndcX, out double ndcY, out _);
            sx = x + w * 0.5 + ndcX * square * 0.5;
            sy = y + h * 0.5 - ndcY * square * 0.5;
        }

    }
}
