using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    /// <summary>
    /// Flat voxel data for a single 16x16x16 block.
    /// </summary>
    public class VoxelBlockData
    {
        public bool[,,] Voxels = new bool[16, 16, 16];
        public byte[,,] MaterialIndex = new byte[16, 16, 16];
        public int VoxelCount;
        // Compact occupied list for sparse blocks; null when dense (scan Voxels).
        internal List<int> OccupiedIndices;

        public VoxelBlockData Clone()
        {
            var clone = new VoxelBlockData();
            clone.VoxelCount = VoxelCount;
            Array.Copy(Voxels, clone.Voxels, Voxels.Length);
            Array.Copy(MaterialIndex, clone.MaterialIndex, MaterialIndex.Length);
            if (OccupiedIndices != null) clone.OccupiedIndices = new List<int>(OccupiedIndices);
            return clone;
        }
    }

    /// <summary>
    /// Raw voxel with position and color index.
    /// </summary>
    public struct RawVoxel
    {
        public Vec3i Position;
        public byte ColorIndex;

        public RawVoxel(Vec3i pos, byte colorIndex)
        {
            Position = pos;
            ColorIndex = colorIndex;
        }
    }

    public class VoxelsStorage
    {
        private Dictionary<BlockPos, VoxelBlockData> voxelBlocks = new Dictionary<BlockPos, VoxelBlockData>();

        private Vec3i VoxelsOffset = new Vec3i(0, 0, 0);
        private Vec3i BlocksOffset = new Vec3i(0, 0, 0);
        private Vec3i MinPos = new Vec3i(0, 0, 0);
        private Vec3i MaxPos = new Vec3i(0, 0, 0);
        private ModelAllign Allign = ModelAllign.Center;
        private Vec3i BlockCorrection = new Vec3i(0, 0, 0);
        // When true, after envelope normalization the voxels are shifted so the
        // model sits in the geometric centre of its block envelope on X/Z. This
        // is a TOGGLEABLE behaviour — exposed in the placement HUD — and is OFF
        // by default so thin sticker-style models stay flush against a face,
        // matching the post-2024 default. Y axis is left alone (most models
        // have a meaningful "ground" face that should stay on the floor).
        private bool CenterInBlockEnvelope = false;
        private int rotationY = 0;
        private int rotationX = 0;
        private int rotationZ = 0;

        private string voxFileName = "";
        private int modelVersion;
        internal IReadOnlyDictionary<BlockPos, VoxelBlockData> BlocksReadOnly => voxelBlocks;
        internal int ModelVersion => modelVersion;
        private bool isBlockAligned;
        // Compact raw voxels (position + color) kept as the pre-transform source
        // for rebuilds. Working copies are transient and released after a build.
        private struct RawVoxelData
        {
            public int X, Y, Z;
            public byte Color;
        }
        private RawVoxelData[] baseRawVoxels = Array.Empty<RawVoxelData>();
        private RawVoxelData[] rawVoxels;
        private int dimX, dimY, dimZ;

        private readonly struct BlockKey : IEquatable<BlockKey>
        {
            public readonly int X, Y, Z;
            public BlockKey(int x, int y, int z) { X = x; Y = y; Z = z; }
            public bool Equals(BlockKey other) => X == other.X && Y == other.Y && Z == other.Z;
            public override bool Equals(object obj) => obj is BlockKey other && Equals(other);
            public override int GetHashCode() => (X * 73856093) ^ (Y * 19349663) ^ (Z * 83492791);
        }

        // Color palette from .vox file (up to 256 colors)
        public byte[][] Palette { get; private set; } = new byte[256][];

        /// <summary>
        /// Canonical palette indices actually used by this model's voxels (after RGB dedup).
        /// Colors with the same RGB are merged to the first occurring index. Size 1 → mono, >1 → colored.
        /// </summary>
        public List<byte> UsedPaletteIndices { get; private set; } = new List<byte>();

        /// <summary>True if the model uses more than one distinct RGB color.</summary>
        public bool IsColored => UsedPaletteIndices.Count > 1;

        /// <summary>Material mapping (palette idx → block AssetLocation). Null if unassigned.</summary>
        public MaterialMapping MaterialMapping { get; set; }

        /// <summary>
        /// VS BlockEntityChisel limit — max distinct materials PER BLOCK (not per model).
        /// Checked at chisel time per 16x16x16 block, not at load time.
        /// </summary>
        public const int MaxMaterialsPerBlock = 16;

        /// <summary>
        /// Number of interior (unreachable from outside) voxels filled by optimization.
        /// </summary>
        public int InteriorVoxelsFilled { get; private set; } = 0;

        /// <summary>
        /// Original block count before interior fill (matches highlighted blocks).
        /// </summary>
        public int OriginalBlockCount { get; private set; } = 0;

        /// <summary>
        /// For generated models: generator name + params so we can re-create this storage.
        /// Null for models loaded from .vox files.
        /// </summary>
        public string GeneratorName { get; private set; }
        public Dictionary<string, object> GeneratorParams { get; private set; }

        public VoxelsStorage(string filename)
        {
            if (!LoadFromFile(filename, out var file))
            {
                return;
            }
            voxFileName = filename;
            LoadRawVoxels(file);
            UpdateModel();
        }

        /// <summary>
        /// Creates a VoxelsStorage from a list of raw voxels (for generated shapes).
        /// Optional palette gives per-color RGBA; if null a default gray is used.
        /// </summary>
        public static VoxelsStorage FromRawVoxels(List<RawVoxel> voxels, string name,
            string generatorName = null, Dictionary<string, object> generatorParams = null,
            byte[][] palette = null)
        {
            var storage = new VoxelsStorage();
            storage.voxFileName = name;
            storage.GeneratorName = generatorName;
            storage.GeneratorParams = generatorParams != null
                ? new Dictionary<string, object>(generatorParams) : null;

            int count = voxels?.Count ?? 0;
            var data = new RawVoxelData[count];
            int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
            for (int i = 0; i < count; i++)
            {
                var rv = voxels[i];
                var p = rv.Position;
                data[i] = new RawVoxelData { X = p.X, Y = p.Y, Z = p.Z, Color = rv.ColorIndex };
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Z < minZ) minZ = p.Z;
            }
            // Normalize once so generator output behaves the same as a loaded .vox —
            // bbox min at (0,0,0). baseRawVoxels is the post-normalization source.
            if (count > 0) NormalizeRawVoxelsToOrigin(data, minX, minY, minZ);
            storage.baseRawVoxels = data;
            storage.isBlockAligned = false;

            storage.Palette = new byte[256][];
            for (int i = 0; i < 256; i++)
            {
                if (palette != null && i < palette.Length && palette[i] != null)
                    storage.Palette[i] = palette[i];
                else
                    storage.Palette[i] = new byte[] { 180, 180, 180, 255 };
            }

            storage.UpdateModelFromRawVoxels();
            return storage;
        }

        // Private constructor for FromRawVoxels
        private VoxelsStorage() { }

        private bool LoadFromFile(string filename, out VoxFile file)
        {
            file = null;
            string basePath = Path.Combine(ModPaths.Models, filename) + ".vox";
            if (!File.Exists(basePath))
                return false;

            try
            {
                file = VoxFile.Read(basePath);
            }
            catch (Exception)
            {
                return false;
            }
            return true;
        }

        private void LoadRawVoxels(VoxFile file)
        {
            // Extract palette
            if (file.Palette != null)
            {
                Palette = new byte[256][];
                for (int i = 0; i < 256; i++)
                {
                    var c = file.Palette[i];
                    Palette[i] = new byte[] { c.R, c.G, c.B, c.A };
                }
            }
            else
            {
                // No palette in file — fill with white so Palette[idx] never crashes
                Palette = new byte[256][];
                for (int i = 0; i < 256; i++)
                    Palette[i] = new byte[] { 255, 255, 255, 255 };
            }

            long totalVoxels = 0;
            foreach (var model in file.Models) totalVoxels += model.Voxels.Count;
            if (totalVoxels > int.MaxValue)
                throw new InvalidDataException("Too many voxels in model");
            var data = new RawVoxelData[(int)totalVoxels];
            int index = 0;
            int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;

            foreach (var model in file.Models)
            {
                if (file.IsBlockAligned)
                {
                    // AutoChisel Block-Aligned (copy mode etc.): voxel positions
                    // were stored AS-IS in chisel-block-local coords by the
                    // writer. The MV→VS axis flip on Z must still be undone
                    // (writer applied vox_y = (sizeY-1)-vs_z), but no halfsize
                    // centering — that would re-introduce the offset loss we
                    // wrote this chunk to avoid.
                    int sizeY = model.SizeY;
                    int offX = checked(model.OffsetBlocksX * 16);
                    int offY = checked(model.OffsetBlocksY * 16);
                    int offZ = checked(model.OffsetBlocksZ * 16);
                    foreach (var v in model.Voxels)
                    {
                        data[index++] = new RawVoxelData
                        {
                            X = v.X + offX,
                            Y = v.Z + offY,
                            Z = (sizeY - 1) - v.Y + offZ,
                            Color = v.ColorIndex
                        };
                    }
                }
                else
                {
                    // Standard MagicaVoxel: scene-graph _t translation targets
                    // the BBOX CENTER of each model. Local voxel coords are
                    // 0..size-1, so world voxel = local − floor(size/2) + translation.
                    // Files with no scene graph leave WorldX/Y/Z = 0 and we still
                    // subtract halfsize, but NormalizeRawVoxelsToOrigin below
                    // shifts the resulting cloud's min back to (0,0,0).
                    int halfX = model.SizeX / 2;
                    int halfY = model.SizeY / 2;
                    int halfZ = model.SizeZ / 2;
                    foreach (var v in model.Voxels)
                    {
                        int mvX = v.X - halfX + model.WorldX;
                        int mvY = v.Y - halfY + model.WorldY;
                        int mvZ = v.Z - halfZ + model.WorldZ;
                        // MagicaVoxel: Y-up. VS: Y-up but with Z flipped relative to MV's Y.
                        // Convert: (X, Z, -Y).
                        int x = mvX, y = mvZ, z = -mvY;
                        data[index++] = new RawVoxelData { X = x, Y = y, Z = z, Color = v.ColorIndex };
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (z < minZ) minZ = z;
                    }
                }
            }

            // MagicaVoxel→VS conversion produces negative Z (from −Y). Normalize
            // the bbox min to (0,0,0) ONCE here at load so downstream rotation
            // works on origin-aligned voxels. ApplyAlignModel no longer performs
            // this shift — it only shifts by the block-aligned envelope origin
            // so rotated models can preserve their face position within a block.
            //
            // Block-aligned files SKIP normalization on purpose: the file's
            // voxel positions ARE the desired sub-block offsets, normalizing
            // would collapse the model back to the (0,0,0) corner of its
            // envelope and lose what we just took the trouble to preserve.
            if (!file.IsBlockAligned && index > 0)
                NormalizeRawVoxelsToOrigin(data, minX, minY, minZ);
            baseRawVoxels = data;
            isBlockAligned = file.IsBlockAligned;
        }

        /// <summary>
        /// Shifts raw voxels so their bbox min sits at (0,0,0). Called once per
        /// model load (.vox file or generator init) so subsequent rotations
        /// operate on a canonical origin, and ApplyAlignModel can safely
        /// preserve model-within-envelope offsets produced by rotation.
        /// </summary>
        private static void NormalizeRawVoxelsToOrigin(RawVoxelData[] voxels, int minX, int minY, int minZ)
        {
            if (voxels == null || voxels.Length == 0) return;
            if (minX == 0 && minY == 0 && minZ == 0) return;
            for (int i = 0; i < voxels.Length; i++)
            {
                voxels[i].X -= minX;
                voxels[i].Y -= minY;
                voxels[i].Z -= minZ;
            }
        }

        private void ApplyAlignModel()
        {
            if (rawVoxels == null || rawVoxels.Length == 0)
            {
                return;
            }

            int minX = rawVoxels[0].X;
            int minY = rawVoxels[0].Y;
            int minZ = rawVoxels[0].Z;
            int maxX = minX, maxY = minY, maxZ = minZ;

            for (int i = 1; i < rawVoxels.Length; i++)
            {
                var p = rawVoxels[i];
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Z < minZ) minZ = p.Z;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
                if (p.Z > maxZ) maxZ = p.Z;
            }

            // Snap the envelope (block-aligned container) to start at (0,0,0) without
            // re-pinning the model to the (0,0,0) corner. Shift only by the envelope
            // origin, NOT by the bbox min — so if rotation placed the model at the
            // "back face" of its envelope (e.g. z=15), it stays at the back face.
            int envMinX = (int)Math.Floor(minX / 16f) * 16;
            int envMinY = (int)Math.Floor(minY / 16f) * 16;
            int envMinZ = (int)Math.Floor(minZ / 16f) * 16;
            if (envMinX != 0 || envMinY != 0 || envMinZ != 0)
            {
                for (int i = 0; i < rawVoxels.Length; i++)
                {
                    rawVoxels[i].X -= envMinX;
                    rawVoxels[i].Y -= envMinY;
                    rawVoxels[i].Z -= envMinZ;
                }
                maxX -= envMinX; minX -= envMinX;
                maxY -= envMinY; minY -= envMinY;
                maxZ -= envMinZ; minZ -= envMinZ;
            }

            // Block envelope dimensions are computed from the MAX side (bbox max + 1),
            // because the model's position inside the envelope is now meaningful.
            int blockSizeX = (int)Math.Ceiling((maxX + 1) / 16f);
            int blockSizeY = (int)Math.Ceiling((maxY + 1) / 16f);
            int blockSizeZ = (int)Math.Ceiling((maxZ + 1) / 16f);

            // Optional: centre the model inside its block envelope on X/Z. The
            // envelope is rounded up to a 16-voxel multiple, so a 22-wide model
            // sits in a 32-wide envelope — shifting so the bbox sits in the
            // middle of the envelope puts the picture in the middle of the
            // chisel block. Toggled at runtime from the placement HUD; OFF by
            // default so flush-mounted designs (decals, signs) stay against
            // the (0,0,0) corner.
            //
            // IMPORTANT: rotated/translated models often have minX > 0 (the
            // envelope-snap step earlier shifts in 16-voxel chunks, leaving
            // the bbox somewhere inside the envelope). The previous formula
            // dx = (envW - (maxX+1))/2 assumed minX==0 and produced an
            // ASYMMETRIC result when that wasn't the case (the picture would
            // sit off-centre, with one edge poking out and the other padded).
            // The corrected math computes the desired left padding from the
            // bbox WIDTH, then shifts to reach it — works for any minX.
            if (CenterInBlockEnvelope)
            {
                int envW = blockSizeX * 16;
                int envD = blockSizeZ * 16;
                int contentW = maxX - minX + 1;
                int contentD = maxZ - minZ + 1;
                int desiredLeftPadX = (envW - contentW) / 2;
                int desiredLeftPadZ = (envD - contentD) / 2;
                int dx = desiredLeftPadX - minX;
                int dz = desiredLeftPadZ - minZ;
                if (dx != 0 || dz != 0)
                {
                    for (int i = 0; i < rawVoxels.Length; i++)
                    {
                        rawVoxels[i].X += dx;
                        rawVoxels[i].Z += dz;
                    }
                    minX += dx; maxX += dx;
                    minZ += dz; maxZ += dz;
                }
            }

            // Voxels stay pinned to the (0,0,0) corner of their block envelope.
            // Previously we also centered them within the envelope on all three axes,
            // but that shifted thin models (e.g. decal/sticker slabs) into the middle
            // of a chisel block instead of flush against a face. Removing the voxel-
            // level centering lets generators produce shapes that sit at a known edge;
            // block-level placement is still controlled by Allign below.
            //
            // BlockCorrection: how many blocks to shift for alignment relative to anchor
            switch (Allign)
            {
                case ModelAllign.Southeast:
                    BlockCorrection = new Vec3i(0, 0, 0);
                    break;

                case ModelAllign.Northeast:
                    BlockCorrection = new Vec3i(blockSizeX, 0, 0);
                    break;

                case ModelAllign.Southwest:
                    BlockCorrection = new Vec3i(0, 0, blockSizeZ);
                    break;

                case ModelAllign.Northwest:
                    BlockCorrection = new Vec3i(blockSizeX, 0, blockSizeZ);
                    break;

                default: // Center
                    BlockCorrection = new Vec3i(blockSizeX / 2, 0, blockSizeZ / 2);
                    break;
            }
        }

        private void ApplyVoxelsOffset()
        {
            if (VoxelsOffset.X == 0 && VoxelsOffset.Y == 0 && VoxelsOffset.Z == 0)
                return;

            for (int i = 0; i < rawVoxels.Length; i++)
            {
                rawVoxels[i].X += VoxelsOffset.X;
                rawVoxels[i].Y += VoxelsOffset.Y;
                rawVoxels[i].Z += VoxelsOffset.Z;
            }
        }

        private void ConvertToBlockData()
        {
            voxelBlocks = new Dictionary<BlockPos, VoxelBlockData>();
            dimX = dimY = dimZ = 0;

            if (rawVoxels == null || rawVoxels.Length == 0)
                return;

            var pending = new Dictionary<BlockKey, VoxelBlockData>();
            BlockKey lastKey = default;
            VoxelBlockData lastBlock = null;
            int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
            int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;

            for (int i = 0; i < rawVoxels.Length; i++)
            {
                var rv = rawVoxels[i];

                // Handle negative coordinates correctly with floor division
                int blockX = (rv.X >> 4) - BlockCorrection.X + BlocksOffset.X;
                int blockY = (rv.Y >> 4) - BlockCorrection.Y + BlocksOffset.Y;
                int blockZ = (rv.Z >> 4) - BlockCorrection.Z + BlocksOffset.Z;

                int localX = rv.X & 15;
                int localY = rv.Y & 15;
                int localZ = rv.Z & 15;

                var key = new BlockKey(blockX, blockY, blockZ);
                VoxelBlockData blockData;
                if (lastBlock != null && key.Equals(lastKey))
                {
                    blockData = lastBlock;
                }
                else
                {
                    if (!pending.TryGetValue(key, out blockData))
                    {
                        blockData = new VoxelBlockData();
                        pending[key] = blockData;
                    }
                    lastKey = key;
                    lastBlock = blockData;
                }

                if (!blockData.Voxels[localX, localY, localZ])
                {
                    blockData.Voxels[localX, localY, localZ] = true;
                    blockData.MaterialIndex[localX, localY, localZ] = rv.Color;
                    blockData.VoxelCount++;
                    if (blockData.OccupiedIndices == null && blockData.VoxelCount == 1)
                        blockData.OccupiedIndices = new List<int>();
                    if (blockData.OccupiedIndices != null)
                    {
                        blockData.OccupiedIndices.Add((localX << 8) | (localY << 4) | localZ);
                        if (blockData.OccupiedIndices.Count > 1024)
                            blockData.OccupiedIndices = null;
                    }
                }

                if (rv.X < minX) minX = rv.X; if (rv.X > maxX) maxX = rv.X;
                if (rv.Y < minY) minY = rv.Y; if (rv.Y > maxY) maxY = rv.Y;
                if (rv.Z < minZ) minZ = rv.Z; if (rv.Z > maxZ) maxZ = rv.Z;
            }

            voxelBlocks = new Dictionary<BlockPos, VoxelBlockData>(pending.Count);
            foreach (var kvp in pending)
                voxelBlocks[new BlockPos(kvp.Key.X, kvp.Key.Y, kvp.Key.Z, 0)] = kvp.Value;

            dimX = maxX - minX + 1;
            dimY = maxY - minY + 1;
            dimZ = maxZ - minZ + 1;
        }

        private void FindMinMaxPos()
        {
            if (voxelBlocks == null || voxelBlocks.Count == 0)
            {
                MinPos = new Vec3i(0, 0, 0);
                MaxPos = new Vec3i(0, 0, 0);
                return;
            }

            var first = voxelBlocks.Keys.First();
            int minX = first.X, minY = first.Y, minZ = first.Z;
            int maxX = first.X, maxY = first.Y, maxZ = first.Z;

            foreach (var key in voxelBlocks.Keys)
            {
                if (key.X < minX) minX = key.X;
                if (key.Y < minY) minY = key.Y;
                if (key.Z < minZ) minZ = key.Z;
                if (key.X > maxX) maxX = key.X;
                if (key.Y > maxY) maxY = key.Y;
                if (key.Z > maxZ) maxZ = key.Z;
            }

            MinPos = new Vec3i(minX, minY, minZ);
            MaxPos = new Vec3i(maxX, maxY, maxZ);
        }

        public void SetBlockVoxelsOffsetAndAllign(Vec3i offsetBlocks, Vec3i offsetVoxels, ModelAllign allign)
        {
            BlocksOffset = offsetBlocks;
            VoxelsOffset = offsetVoxels;
            Allign = allign;
            UpdateModel();
        }

        /// <summary>Toggles X/Z centering inside the block envelope. Caller must rebuild after.</summary>
        public void SetCenterInBlockEnvelope(bool on)
        {
            CenterInBlockEnvelope = on;
            UpdateModel();
        }
        public bool GetCenterInBlockEnvelope() => CenterInBlockEnvelope;

        // --- Y axis rotation (horizontal, Left/Right arrows) ---

        /// <summary>
        /// These only set the angle. Call SetBlockVoxelsOffsetAndAllign() after to rebuild.
        /// </summary>
        public void RotateY_CW()  { rotationY = (rotationY + 90) % 360; }
        public void RotateY_CCW() { rotationY = (rotationY + 270) % 360; }
        public void RotateX_CW()  { rotationX = (rotationX + 90) % 360; }
        public void RotateX_CCW() { rotationX = (rotationX + 270) % 360; }
        public void RotateZ_CW()  { rotationZ = (rotationZ + 90) % 360; }
        public void RotateZ_CCW() { rotationZ = (rotationZ + 270) % 360; }

        public int GetRotationY() => rotationY;
        public int GetRotationX() => rotationX;
        public int GetRotationZ() => rotationZ;

        /// <summary>Restores saved rotation angles. Caller rebuilds with SetBlockVoxelsOffsetAndAllign.</summary>
        public void SetRotation(int x, int y, int z)
        {
            rotationX = SanitizeAngle(x);
            rotationY = SanitizeAngle(y);
            rotationZ = SanitizeAngle(z);
        }

        private static int SanitizeAngle(int a)
        {
            a %= 360;
            if (a < 0) a += 360;
            return (a / 90 * 90) % 360;
        }

        private void ApplyRotation()
        {
            if (rawVoxels == null || rawVoxels.Length == 0)
                return;
            if (rotationY == 0 && rotationX == 0 && rotationZ == 0)
                return;

            // Compute the pre-rotation bbox. Rotation pivot is the bbox CENTER
            // — i.e. the model's own middle, not the chisel-block envelope's
            // middle. Earlier builds rotated around the envelope centre, which
            // had a side effect of "flipping" thin slabs to the opposite face
            // of their containing block on every 180° spin. That looked weird
            // for offset / centered-OFF models: rotating an asymmetric model
            // would suddenly shift it across the chisel block. The user's
            // intuition is "rotate the object in place" — rotating around the
            // bbox centre keeps the model in the same relative spot.
            int minX = rawVoxels[0].X, maxX = minX;
            int minY = rawVoxels[0].Y, maxY = minY;
            int minZ = rawVoxels[0].Z, maxZ = minZ;
            for (int i = 1; i < rawVoxels.Length; i++)
            {
                var p = rawVoxels[i];
                if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
                if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
            }

            // Centre in 2x-integer units. (min + max) is always integer so
            // (min + max) without -1 gives the doubled centre when the bbox
            // size is odd, or doubled half-integer when it's even — both are
            // exact halves of an integer. The +cx2 step at the bottom halves
            // it back; result is integer because 2*pos - cx2 is the same
            // parity as cx2 (both even or both odd).
            int cx2 = minX + maxX;
            int cy2 = minY + maxY;
            int cz2 = minZ + maxZ;

            int stepsY = rotationY / 90;
            int stepsX = rotationX / 90;
            int stepsZ = rotationZ / 90;

            for (int i = 0; i < rawVoxels.Length; i++)
            {
                var rv = rawVoxels[i];
                int x = 2 * rv.X - cx2;
                int y = 2 * rv.Y - cy2;
                int z = 2 * rv.Z - cz2;

                // Y first (horizontal spin, looking down)
                for (int s = 0; s < stepsY; s++)
                {
                    int tmp = x; x = z; z = -tmp;
                }
                // Then X (forward/back tilt)
                for (int s = 0; s < stepsX; s++)
                {
                    int tmp = y; y = z; z = -tmp;
                }
                // Then Z (roll)
                for (int s = 0; s < stepsZ; s++)
                {
                    int tmp = x; x = y; y = -tmp;
                }

                // Use FLOOR division, not C#'s default truncate-toward-zero,
                // when halving (x+cx2). For values that straddle zero, default
                // integer division would fold adjacent voxels onto the same
                // final coord — e.g. (-1)/2 = 0 and (+1)/2 = 0 both collapse
                // to 0, while the correct floor result is -1 and 0 (distinct).
                // ConvertToBlockData later silently drops duplicates ("if
                // already set, skip"), so a single collision produces a
                // permanent hole in the rotated model.
                rawVoxels[i].X = FloorDiv2(x + cx2);
                rawVoxels[i].Y = FloorDiv2(y + cy2);
                rawVoxels[i].Z = FloorDiv2(z + cz2);
            }
        }

        /// <summary>
        /// Integer division by 2 with FLOOR semantics. Unlike C#'s built-in
        /// integer division (truncates toward zero), this rounds DOWN even
        /// for negative inputs: FloorDiv2(-1) = -1, FloorDiv2(-3) = -2.
        /// </summary>
        private static int FloorDiv2(int a) => a >= 0 ? a / 2 : (a - 1) / 2;

        private void UpdateModel()
        {
            // Restore base voxels fresh (transforms mutate the working copy in place).
            if (baseRawVoxels != null && baseRawVoxels.Length > 0)
            {
                rawVoxels = new RawVoxelData[baseRawVoxels.Length];
                Array.Copy(baseRawVoxels, rawVoxels, rawVoxels.Length);
            }
            else
            {
                rawVoxels = null;
            }
            UpdateModelFromRawVoxels();
        }

        private void UpdateModelFromRawVoxels()
        {
            if (rawVoxels == null && baseRawVoxels != null && baseRawVoxels.Length > 0)
            {
                rawVoxels = new RawVoxelData[baseRawVoxels.Length];
                Array.Copy(baseRawVoxels, rawVoxels, rawVoxels.Length);
            }
            ApplyRotation();
            ApplyAlignModel();
            ApplyVoxelsOffset();
            ConvertToBlockData();
            FindMinMaxPos();
            OriginalBlockCount = voxelBlocks?.Count ?? 0;
            FillUnreachableInterior();
            ComputeUsedPaletteIndices();
            // GetModelDimensions uses the cached result; release the transient buffer.
            rawVoxels = null;
            modelVersion++;
        }

        /// <summary>
        /// Find distinct palette indices used by voxels, then merge duplicates by RGB
        /// (multiple palette slots with the same color → first occurrence wins).
        /// Rewrites voxelBlocks MaterialIndex in-place to use canonical indices.
        /// </summary>
        // Slot 255 is reserved as the "base block" sentinel: voxels carrying it
        // (e.g. interior fill from Voxelizer / FillInterior) must NOT show up in
        // UsedPaletteIndices, otherwise the Color dialog asks the user to assign
        // a material for "interior gray". They naturally fall through to
        // MaterialIds[0] = whatever block the player placed in the world via
        // ChiselConveyor's existing TryGetValue fallback.
        private const byte BASE_BLOCK_PALETTE_IDX = 255;

        private void ComputeUsedPaletteIndices()
        {
            var used = new bool[256];
            if (rawVoxels != null)
                for (int i = 0; i < rawVoxels.Length; i++)
                {
                    byte color = rawVoxels[i].Color;
                    // ACBA block-aligned files carry exact material slots (1..255),
                    // including 255 and distinct block IDs that share an RGB color.
                    if (isBlockAligned || color != BASE_BLOCK_PALETTE_IDX)
                        used[color] = true;
                }

            if (isBlockAligned)
            {
                var slots = new List<byte>();
                for (int i = 0; i < 256; i++)
                    if (used[i]) slots.Add((byte)i);
                UsedPaletteIndices = slots;
                return;
            }

            // Build RGB → canonical (first index with that RGB)
            var rgbToCanonical = new Dictionary<int, byte>();
            var remap = new byte[256];
            bool anyRemapped = false;
            for (int idx = 0; idx < 256; idx++)
            {
                if (!used[idx]) continue;
                byte b = (byte)idx;
                if (Palette == null || idx >= Palette.Length || Palette[idx] == null)
                {
                    remap[idx] = b;
                    continue;
                }
                var c = Palette[idx];
                int key = (c[0] << 16) | (c[1] << 8) | c[2];
                if (!rgbToCanonical.TryGetValue(key, out byte canonical))
                {
                    rgbToCanonical[key] = b;
                    remap[idx] = b;
                }
                else
                {
                    remap[idx] = canonical;
                    anyRemapped = true;
                }
            }

            // Rewrite voxelBlocks MaterialIndex to canonical form
            if (anyRemapped && voxelBlocks != null)
            {
                foreach (var bd in voxelBlocks.Values)
                {
                    if (bd.OccupiedIndices != null)
                    {
                        foreach (int li in bd.OccupiedIndices)
                        {
                            int x = li >> 8, y = (li >> 4) & 15, z = li & 15;
                            byte orig = bd.MaterialIndex[x, y, z];
                            if (used[orig] && remap[orig] != orig)
                                bd.MaterialIndex[x, y, z] = remap[orig];
                        }
                        continue;
                    }
                    for (int x = 0; x < 16; x++)
                        for (int y = 0; y < 16; y++)
                            for (int z = 0; z < 16; z++)
                                if (bd.Voxels[x, y, z])
                                {
                                    byte orig = bd.MaterialIndex[x, y, z];
                                    if (used[orig] && remap[orig] != orig)
                                        bd.MaterialIndex[x, y, z] = remap[orig];
                                }
                }
            }

            // Final canonical list: sorted unique values from remap
            var canonUsed = new bool[256];
            for (int idx = 0; idx < 256; idx++)
                if (used[idx]) canonUsed[remap[idx]] = true;
            var canonList = new List<byte>();
            for (int i = 0; i < 256; i++)
                if (canonUsed[i]) canonList.Add((byte)i);
            UsedPaletteIndices = canonList;
        }

        /// <summary>
        /// Flood-fill from the exterior of the model's bounding box to find all air voxels
        /// reachable from outside. Any air voxel NOT reachable is an interior cavity —
        /// fill it as solid to avoid wasting chisel operations on invisible geometry.
        /// Also adds fully-interior empty blocks as full solid blocks.
        /// </summary>
        private void FillUnreachableInterior()
        {
            InteriorVoxelsFilled = 0;
            if (voxelBlocks == null || voxelBlocks.Count == 0) return;

            int spanX = MaxPos.X - MinPos.X + 1;
            int spanY = MaxPos.Y - MinPos.Y + 1;
            int spanZ = MaxPos.Z - MinPos.Z + 1;

            // Fully solid envelope: nothing to fill, skip allocating the flood grid.
            if (voxelBlocks.Count == (long)spanX * spanY * spanZ)
            {
                bool allFull = true;
                foreach (var bd in voxelBlocks.Values)
                    if (bd.VoxelCount != 4096) { allFull = false; break; }
                if (allFull) return;
            }

            int gx = spanX * 16 + 2; // +2 for 1-voxel air padding on each side
            int gy = spanY * 16 + 2;
            int gz = spanZ * 16 + 2;

            // Safety: skip optimization for very large models (>20M voxels)
            long totalCells = (long)gx * gy * gz;
            if (totalCells > 20_000_000) return;
            int cells = (int)totalCells;
            int strideX = gy * gz;
            int strideY = gz;

            // 0 = unreachable air, 1 = solid (model voxel), 2 = exterior-reachable air
            byte[] state = new byte[cells];

            foreach (var kvp in voxelBlocks)
            {
                var bp = kvp.Key;
                var bd = kvp.Value;
                if (bd.VoxelCount == 0) continue;
                int baseX = (bp.X - MinPos.X) * 16 + 1;
                int baseY = (bp.Y - MinPos.Y) * 16 + 1;
                int baseZ = (bp.Z - MinPos.Z) * 16 + 1;
                int baseIdx = baseX * strideX + baseY * strideY + baseZ;

                if (bd.OccupiedIndices != null && bd.OccupiedIndices.Count == bd.VoxelCount)
                {
                    foreach (int li in bd.OccupiedIndices)
                    {
                        int x = li >> 8, y = (li >> 4) & 15, z = li & 15;
                        if (bd.Voxels[x, y, z])
                            state[baseIdx + x * strideX + y * strideY + z] = 1;
                    }
                }
                else
                {
                    for (int x = 0; x < 16; x++)
                    {
                        int xIdx = baseIdx + x * strideX;
                        for (int y = 0; y < 16; y++)
                        {
                            int rowIdx = xIdx + y * strideY;
                            for (int z = 0; z < 16; z++)
                                if (bd.Voxels[x, y, z])
                                    state[rowIdx + z] = 1;
                        }
                    }
                }
            }

            // Flood-fill from corner (0,0,0) — padding guarantees it's air and connected to exterior
            var queue = new Queue<int>();
            queue.Enqueue(0);
            state[0] = 2;

            void Visit(int ni)
            {
                if (state[ni] == 0)
                {
                    state[ni] = 2;
                    queue.Enqueue(ni);
                }
            }

            while (queue.Count > 0)
            {
                int idx = queue.Dequeue();
                int cx = idx / strideX;
                int rem = idx - cx * strideX;
                int cy = rem / strideY;
                int cz = rem - cy * strideY;
                if (cx > 0) Visit(idx - strideX);
                if (cx + 1 < gx) Visit(idx + strideX);
                if (cy > 0) Visit(idx - strideY);
                if (cy + 1 < gy) Visit(idx + strideY);
                if (cz > 0) Visit(idx - 1);
                if (cz + 1 < gz) Visit(idx + 1);
            }

            // Fill unreachable air in existing model blocks
            foreach (var kvp in voxelBlocks)
            {
                var bp = kvp.Key;
                var bd = kvp.Value;
                if (bd.VoxelCount == 4096) continue;
                int baseX = (bp.X - MinPos.X) * 16 + 1;
                int baseY = (bp.Y - MinPos.Y) * 16 + 1;
                int baseZ = (bp.Z - MinPos.Z) * 16 + 1;
                int baseIdx = baseX * strideX + baseY * strideY + baseZ;

                for (int x = 0; x < 16; x++)
                {
                    int xIdx = baseIdx + x * strideX;
                    for (int y = 0; y < 16; y++)
                    {
                        int rowIdx = xIdx + y * strideY;
                        for (int z = 0; z < 16; z++)
                        {
                            if (!bd.Voxels[x, y, z] && state[rowIdx + z] != 2)
                            {
                                bd.Voxels[x, y, z] = true;
                                bd.VoxelCount++;
                                InteriorVoxelsFilled++;
                                if (bd.OccupiedIndices != null)
                                {
                                    bd.OccupiedIndices.Add((x << 8) | (y << 4) | z);
                                    if (bd.OccupiedIndices.Count > 1024)
                                        bd.OccupiedIndices = null;
                                }
                            }
                        }
                    }
                }
            }

            // Check for entirely interior empty blocks (not in voxelBlocks but fully unreachable)
            for (int bx = MinPos.X; bx <= MaxPos.X; bx++)
                for (int by = MinPos.Y; by <= MaxPos.Y; by++)
                    for (int bz = MinPos.Z; bz <= MaxPos.Z; bz++)
                    {
                        var bp = new BlockPos(bx, by, bz, 0);
                        if (voxelBlocks.ContainsKey(bp)) continue;

                        int baseX = (bx - MinPos.X) * 16 + 1;
                        int baseY = (by - MinPos.Y) * 16 + 1;
                        int baseZ = (bz - MinPos.Z) * 16 + 1;
                        int baseIdx = baseX * strideX + baseY * strideY + baseZ;

                        // Check if ANY voxel in this block is reachable from outside
                        bool anyReachable = false;
                        for (int x = 0; x < 16 && !anyReachable; x++)
                        {
                            int xIdx = baseIdx + x * strideX;
                            for (int y = 0; y < 16 && !anyReachable; y++)
                            {
                                int rowIdx = xIdx + y * strideY;
                                for (int z = 0; z < 16; z++)
                                    if (state[rowIdx + z] == 2)
                                    {
                                        anyReachable = true;
                                        break;
                                    }
                            }
                        }

                        if (!anyReachable)
                        {
                            // Entire block is interior — add as full solid block
                            var bd = new VoxelBlockData();
                            for (int x = 0; x < 16; x++)
                                for (int y = 0; y < 16; y++)
                                    for (int z = 0; z < 16; z++)
                                        bd.Voxels[x, y, z] = true;
                            bd.VoxelCount = 4096;
                            voxelBlocks[bp] = bd;
                            InteriorVoxelsFilled += 4096;
                        }
                    }
        }

        public Dictionary<BlockPos, VoxelBlockData> GetVoxelBlocks()
        {
            // Return a deep clone
            var clone = new Dictionary<BlockPos, VoxelBlockData>();
            foreach (var kvp in voxelBlocks)
            {
                clone[kvp.Key] = kvp.Value.Clone();
            }
            return clone;
        }

        // Read-only lookup without cloning the whole model.
        public bool TryGetVoxelBlock(BlockPos pos, out VoxelBlockData data)
            => voxelBlocks.TryGetValue(pos, out data);

        public List<BlockPos> GetDimensionsBlocksList()
        {
            if (voxelBlocks == null || voxelBlocks.Count == 0)
                return new List<BlockPos>();

            var list = new List<BlockPos>();
            for (int x = MinPos.X; x <= MaxPos.X; x++)
            {
                for (int y = MinPos.Y; y <= MaxPos.Y; y++)
                {
                    for (int z = MinPos.Z; z <= MaxPos.Z; z++)
                    {
                        list.Add(new BlockPos(x, y, z, 0));
                    }
                }
            }
            return list;
        }

        public List<BlockPos> GetModelHighlightList()
        {
            return new List<BlockPos>(voxelBlocks.Keys);
        }

        public List<BlockPos> GetDimensionsHighlightList()
        {
            if (MinPos == null || MaxPos == null)
                return new List<BlockPos>();

            var list = new List<BlockPos>();
            list.Add(new BlockPos(MinPos, 0));
            list.Add(new BlockPos(MaxPos.Clone().Add(1, 1, 1), 0));
            return list;
        }

        public string GetFileName()
        {
            return voxFileName;
        }

        internal void SetFileName(string name) => voxFileName = name ?? "";

        public Vec3i GetBlocksOffset() => BlocksOffset;
        public Vec3i GetVoxelsOffset() => VoxelsOffset;
        public ModelAllign GetAlignment() => Allign;

        public int GetTotalVoxelCount()
        {
            if (voxelBlocks == null) return 0;
            int count = 0;
            foreach (var bd in voxelBlocks.Values)
                count += bd.VoxelCount;
            return count;
        }

        public int GetBlockCount()
        {
            return voxelBlocks?.Count ?? 0;
        }

        /// <summary>
        /// Returns current model dimensions in voxels: (width, height, depth).
        /// Cached from the last transform; the transient working voxel buffer is
        /// released after each build.
        /// </summary>
        public Vec3i GetModelDimensions()
        {
            return new Vec3i(dimX, dimY, dimZ);
        }

        /// <summary>
        /// Returns the number of blocks in the model's bounding box.
        /// </summary>
        public int GetBoundingBoxBlockCount()
        {
            if (voxelBlocks == null || voxelBlocks.Count == 0) return 0;
            int spanX = MaxPos.X - MinPos.X + 1;
            int spanY = MaxPos.Y - MinPos.Y + 1;
            int spanZ = MaxPos.Z - MinPos.Z + 1;
            return spanX * spanY * spanZ;
        }
    }
}
