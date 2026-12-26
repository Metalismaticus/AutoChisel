using System;
using Vintagestory.API.Common;

namespace AutomaticChiselling
{
    /// <summary>Occupied voxel extents shared by the preview textures and the stage backdrop.
    /// Max* is inclusive; the model box spans [Min, Max + 1] in voxel units.</summary>
    internal struct SceneBounds
    {
        public int MinX, MaxX, MinY, MaxY, MinZ, MaxZ;

        public bool Valid => MaxX >= MinX && MaxY >= MinY && MaxZ >= MinZ;
        public int SizeX => Valid ? MaxX - MinX + 1 : 0;
        public int SizeY => Valid ? MaxY - MinY + 1 : 0;
        public int SizeZ => Valid ? MaxZ - MinZ + 1 : 0;

        // Voxel cell v occupies [v, v + 1]; the box is centered on the cell-boundary box.
        public double CenterX => (MinX + MaxX + 1) * 0.5;
        public double CenterY => (MinY + MaxY + 1) * 0.5;
        public double CenterZ => (MinZ + MaxZ + 1) * 0.5;
        public double HalfX => (MaxX - MinX + 1) * 0.5;
        public double HalfY => (MaxY - MinY + 1) * 0.5;
        public double HalfZ => (MaxZ - MinZ + 1) * 0.5;

        public static SceneBounds FromDimensions(int sizeX, int sizeY, int sizeZ)
        {
            if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0) return default;
            return new SceneBounds { MinX = 0, MaxX = sizeX - 1, MinY = 0, MaxY = sizeY - 1, MinZ = 0, MaxZ = sizeZ - 1 };
        }

        public static SceneBounds FromStorage(VoxelsStorage storage)
        {
            if (storage == null) return default;
            return FromCache(ModelPreview.GetSurfaceInternal(storage));
        }

        internal static SceneBounds FromCache(ModelPreview.SurfaceCache cache)
        {
            if (cache == null || cache.Count <= 0 || cache.MaxX < cache.MinX) return default;
            return new SceneBounds
            {
                MinX = cache.MinX, MaxX = cache.MaxX,
                MinY = cache.MinY, MaxY = cache.MaxY,
                MinZ = cache.MinZ, MaxZ = cache.MaxZ
            };
        }
    }

    internal enum StageGroundMode
    {
        None,
        Grid,
        GameTexture
    }

    internal sealed class StageSceneParams
    {
        public SceneBounds Bounds;
        public double Yaw;
        public double Pitch;
        public double Zoom = 1.0;
        // Unscaled square side; 0 derives an aspect-aware fitted square. Still multiplied by Zoom.
        public double SquareSize;
        public StageGroundMode Ground = StageGroundMode.Grid;
        public bool Ruler;
        public bool Loaded = true;
    }

    /// <summary>Single orthographic projection used by CPU previews, the GPU preview matrices
    /// and the Cairo stage backdrop/ruler. All model coordinates are voxel-box coordinates.</summary>
    internal struct SceneProjection
    {
        // Positive pitch puts the camera below looking up: the +Y face projects farther
        // than -Y, so the underside wins depth. Defaults look down from above.
        public const double DefaultPreviewYaw = 30 * Math.PI / 180.0;
        public const double DefaultPreviewPitch = -20 * Math.PI / 180.0;
        public const double DefaultStageYaw = 0.58;
        public const double DefaultStagePitch = -0.29;

        public bool Valid;
        public double Yaw, Pitch;
        public double Fit;
        public double DepthScale;
        public double MinDepth, MaxDepth;
        public double CenterX, CenterY, CenterZ;
        public double HalfX, HalfY, HalfZ;

        private double cyR, syR, cpR, spR;

        public static SceneProjection Create(SceneBounds bounds, double yaw, double pitch, bool frontView = false)
        {
            if (!bounds.Valid) return default;
            return Create(bounds.CenterX, bounds.CenterY, bounds.CenterZ,
                bounds.HalfX, bounds.HalfY, bounds.HalfZ, yaw, pitch, frontView);
        }

        public static SceneProjection Create(double centerX, double centerY, double centerZ,
            double halfX, double halfY, double halfZ, double yaw, double pitch, bool frontView = false)
        {
            if (frontView) { yaw = 0; pitch = 0; }
            double cy = Math.Cos(yaw), sy = Math.Sin(yaw);
            double cp = Math.Cos(pitch), sp = Math.Sin(pitch);
            double maxX = 0, maxY = 0, maxZ = 0;
            double minDepth = double.MaxValue, maxDepth = double.MinValue;
            for (int ix = -1; ix <= 1; ix += 2)
                for (int iy = -1; iy <= 1; iy += 2)
                    for (int iz = -1; iz <= 1; iz += 2)
                    {
                        double x = ix * halfX, y = iy * halfY, z = iz * halfZ;
                        double x1 = x * cy - z * sy;
                        double z1 = x * sy + z * cy;
                        double y2 = y * cp - z1 * sp;
                        double z2 = y * sp + z1 * cp;
                        if (Math.Abs(x1) > maxX) maxX = Math.Abs(x1);
                        if (Math.Abs(y2) > maxY) maxY = Math.Abs(y2);
                        if (Math.Abs(z2) > maxZ) maxZ = Math.Abs(z2);
                        if (z2 < minDepth) minDepth = z2;
                        if (z2 > maxDepth) maxDepth = z2;
                    }

            return new SceneProjection
            {
                Valid = true,
                Yaw = yaw,
                Pitch = pitch,
                Fit = 0.88 / Math.Max(0.01, Math.Max(maxX, maxY)),
                DepthScale = 0.95 / Math.Max(0.01, maxZ),
                MinDepth = minDepth,
                MaxDepth = maxDepth,
                CenterX = centerX, CenterY = centerY, CenterZ = centerZ,
                HalfX = halfX, HalfY = halfY, HalfZ = halfZ,
                cyR = cy, syR = sy, cpR = cp, spR = sp
            };
        }

        public void RotateVector(double x, double y, double z, out double x1, out double y2, out double z2)
        {
            double z1 = x * syR + z * cyR;
            x1 = x * cyR - z * syR;
            y2 = y * cpR - z1 * spR;
            z2 = y * spR + z1 * cpR;
        }

        public void RotatePoint(double vx, double vy, double vz, out double x1, out double y2, out double z2)
        {
            RotateVector(vx - CenterX, vy - CenterY, vz - CenterZ, out x1, out y2, out z2);
        }

        public void Project(double vx, double vy, double vz, out double ndcX, out double ndcY, out double depth)
        {
            RotatePoint(vx, vy, vz, out double x1, out double y2, out depth);
            ndcX = x1 * Fit;
            ndcY = y2 * Fit;
        }

        /// <summary>Texture pixel coordinates (top-left origin) matching GPU FBO sampling.</summary>
        public void ProjectToPixels(double vx, double vy, double vz, double texSize, out double px, out double py, out double depth)
        {
            Project(vx, vy, vz, out double ndcX, out double ndcY, out depth);
            px = texSize * 0.5 + ndcX * texSize * 0.5;
            py = texSize * 0.5 - ndcY * texSize * 0.5;
        }
    }
}
