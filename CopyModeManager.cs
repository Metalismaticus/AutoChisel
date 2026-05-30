using System;
using System.Collections.Generic;
using System.IO;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace AutomaticChiselling
{
    public enum CopyModeState
    {
        Inactive,        // not in copy mode
        WaitingFirst,    // armed; need first corner
        WaitingSecond,   // first corner set; need second
        Selected         // both corners set; awaiting LMB to confirm save
    }

    /// <summary>
    /// Drives the "Copy mode": user selects two world-space corners with RMB,
    /// the cube between them is sampled (chisel-blocks → voxels, everything else
    /// → empty), and the result is saved as a .vox in autochisel/models/.
    /// </summary>
    public class CopyModeManager
    {
        private readonly ICoreClientAPI capi;
        private static int hCopySelectionID = 510;

        public CopyModeState State { get; private set; } = CopyModeState.Inactive;
        public BlockPos CornerA { get; private set; }
        public BlockPos CornerB { get; private set; }
        public string PendingFilename { get; set; } = "copy";

        public event Action OnStateChanged;

        public CopyModeManager(ICoreClientAPI capi) { this.capi = capi; }

        /// <summary>Number of chisel-blocks-aligned blocks (X*Y*Z) inside the current selection.</summary>
        public int SelectionBlockCount
        {
            get
            {
                if (State != CopyModeState.Selected && State != CopyModeState.WaitingSecond) return 0;
                if (CornerA == null) return 0;
                BlockPos b = (State == CopyModeState.Selected || CornerB != null)
                    ? CornerB : CornerA;
                if (b == null) return 0;
                int dx = Math.Abs(b.X - CornerA.X) + 1;
                int dy = Math.Abs(b.Y - CornerA.Y) + 1;
                int dz = Math.Abs(b.Z - CornerA.Z) + 1;
                return dx * dy * dz;
            }
        }

        /// <summary>(min, max) inclusive of the current selection, or null if none.</summary>
        public (BlockPos min, BlockPos max)? GetSelectionBounds()
        {
            if (CornerA == null) return null;
            BlockPos b = CornerB ?? CornerA;
            int x0 = Math.Min(CornerA.X, b.X), x1 = Math.Max(CornerA.X, b.X);
            int y0 = Math.Min(CornerA.Y, b.Y), y1 = Math.Max(CornerA.Y, b.Y);
            int z0 = Math.Min(CornerA.Z, b.Z), z1 = Math.Max(CornerA.Z, b.Z);
            return (new BlockPos(x0, y0, z0, 0), new BlockPos(x1, y1, z1, 0));
        }

        public void Arm()
        {
            State = CopyModeState.WaitingFirst;
            CornerA = null;
            CornerB = null;
            ClearHighlight();
            OnStateChanged?.Invoke();
        }

        public void Cancel()
        {
            State = CopyModeState.Inactive;
            CornerA = null;
            CornerB = null;
            ClearHighlight();
            OnStateChanged?.Invoke();
        }

        /// <summary>RMB was pressed in copy mode — set/replace corners.</summary>
        public void OnRightClick(BlockPos pos)
        {
            if (pos == null) return;

            switch (State)
            {
                case CopyModeState.WaitingFirst:
                    CornerA = pos.Copy();
                    State = CopyModeState.WaitingSecond;
                    break;
                case CopyModeState.WaitingSecond:
                    CornerB = pos.Copy();
                    State = CopyModeState.Selected;
                    break;
                case CopyModeState.Selected:
                    // Reset and start over: this RMB becomes the new first corner
                    CornerA = pos.Copy();
                    CornerB = null;
                    State = CopyModeState.WaitingSecond;
                    break;
            }
            UpdateHighlight();
            OnStateChanged?.Invoke();
        }

        /// <summary>
        /// Saves the current selection as a .vox file in autochisel/models/.
        /// Returns the saved filename (without path), or null on failure.
        /// On success also fills <paramref name="mapping"/> with palette idx →
        /// block AssetLocation pairs so the caller can pre-populate the model's
        /// MaterialMapping (no manual block-picking dialog needed on load).
        /// </summary>
        public string SaveSelection(out string error, out MaterialMapping mapping)
        {
            error = null;
            mapping = null;
            if (State != CopyModeState.Selected || CornerA == null || CornerB == null)
            {
                error = "No selection to save.";
                return null;
            }

            try
            {
                var shape = ExtractShape(out int chiselBlocksFound, out var paletteToBlock);
                if (shape == null || chiselBlocksFound == 0)
                {
                    error = "No chisel blocks in selection.";
                    return null;
                }

                string baseName = SanitizeFilename(string.IsNullOrWhiteSpace(PendingFilename) ? "copy" : PendingFilename);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string fname = $"{baseName}-{stamp}.vox";

                string dir = ModPaths.Models;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string outPath = Path.Combine(dir, fname);
                // Block-aligned: keep each voxel at its original sub-block
                // offset inside the selection's chisel blocks. Without this
                // the loader normalises the bbox min to (0,0,0) and the
                // pasted model snaps to the corner of its envelope, losing
                // whatever centred / offset placement the original had.
                VoxFileWriter.Write(outPath, shape, blockAligned: true);

                // Build a MaterialMapping from the per-palette block codes we collected.
                // Caller persists this so the model loads pre-mapped, skipping the
                // assignment dialog entirely.
                if (paletteToBlock != null && paletteToBlock.Count > 0)
                {
                    mapping = new MaterialMapping();
                    foreach (var kv in paletteToBlock)
                        mapping.Assign(kv.Key, kv.Value);
                }

                Cancel();
                return fname;
            }
            catch (Exception e)
            {
                error = e.Message;
                return null;
            }
        }

        /// <summary>
        /// Walks every block in the selection bounds. For each chisel block,
        /// reads its 16x16x16 voxel grid + per-voxel material indices and pastes
        /// them into a global voxel grid spanning the whole selection.
        /// Empty / non-chisel blocks contribute no voxels.
        /// </summary>
        private GeneratedShape ExtractShape(out int chiselBlocksFound,
            out Dictionary<byte, AssetLocation> paletteToBlock)
        {
            chiselBlocksFound = 0;
            paletteToBlock = new Dictionary<byte, AssetLocation>();
            var bounds = GetSelectionBounds();
            if (bounds == null) return null;
            var (min, max) = bounds.Value;

            int blocksX = max.X - min.X + 1;
            int blocksY = max.Y - min.Y + 1;
            int blocksZ = max.Z - min.Z + 1;

            const int MAX_AXIS_BLOCKS = 16;
            if (blocksX > MAX_AXIS_BLOCKS || blocksY > MAX_AXIS_BLOCKS || blocksZ > MAX_AXIS_BLOCKS)
                throw new InvalidOperationException(
                    $"Selection too large: {blocksX}×{blocksY}×{blocksZ} blocks. Max {MAX_AXIS_BLOCKS} per axis (.vox limit 256 voxels).");

            int sizeX = blocksX * 16;
            int sizeY = blocksY * 16;
            int sizeZ = blocksZ * 16;

            var voxels = new byte[sizeX, sizeY, sizeZ];

            // blockId → palette index. Palette idx 1..254 (255 reserved as sentinel,
            // 0 = empty). VoxelArrayConverter / VoxelsStorage uses the same convention.
            var blockIdToPalette = new Dictionary<int, byte>();
            byte nextPaletteIdx = 1;

            var palette = new byte[256][];
            for (int i = 0; i < 256; i++) palette[i] = new byte[] { 180, 180, 180, 255 };

            for (int bx = 0; bx < blocksX; bx++)
                for (int by = 0; by < blocksY; by++)
                    for (int bz = 0; bz < blocksZ; bz++)
                    {
                        var worldPos = new BlockPos(min.X + bx, min.Y + by, min.Z + bz, 0);
                        var be = capi.World.BlockAccessor.GetBlockEntity(worldPos);
                        if (!(be is BlockEntityMicroBlock micro)) continue;

                        chiselBlocksFound++;
                        micro.ConvertToVoxels(out BoolArray16x16x16 vox, out byte[,,] materials);
                        if (vox == null || materials == null) continue;
                        int[] blockIds = micro.BlockIds;
                        if (blockIds == null) continue;

                        for (int vx = 0; vx < 16; vx++)
                            for (int vy = 0; vy < 16; vy++)
                                for (int vz = 0; vz < 16; vz++)
                                {
                                    if (!vox[vx, vy, vz]) continue;
                                    byte matIdx = materials[vx, vy, vz];
                                    if (matIdx >= blockIds.Length) continue;
                                    int blockId = blockIds[matIdx];
                                    if (blockId == 0) continue;

                                    if (!blockIdToPalette.TryGetValue(blockId, out byte pIdx))
                                    {
                                        if (nextPaletteIdx >= 255)
                                        {
                                            // Out of palette slots — bucket extras into the last used slot
                                            pIdx = (byte)(nextPaletteIdx - 1);
                                        }
                                        else
                                        {
                                            pIdx = nextPaletteIdx++;
                                            var block = capi.World.GetBlock(blockId);
                                            palette[pIdx] = SampleBlockColor(block, worldPos);
                                            blockIdToPalette[blockId] = pIdx;
                                            // Record the source block so callers can build a
                                            // pre-populated MaterialMapping for the saved .vox.
                                            if (block?.Code != null)
                                                paletteToBlock[pIdx] = block.Code.Clone();
                                        }
                                    }

                                    voxels[bx * 16 + vx, by * 16 + vy, bz * 16 + vz] = pIdx;
                                }
                    }

            if (chiselBlocksFound == 0) return null;

            return new GeneratedShape { Voxels = voxels, Palette = palette };
        }

        private byte[] SampleBlockColor(Block block, BlockPos pos)
        {
            try
            {
                if (block != null)
                {
                    int c = block.GetColorWithoutTint(capi, pos);
                    // GetColorWithoutTint → BlockTextureAtlas.GetAverageColor → AvgColor,
                    // which is stored ABGR (R/B reversed via ColorUtil.ReverseColorBytes
                    // when computed at atlas time). So unpack ABGR, not ARGB:
                    //   bits 24-31=A, 16-23=B, 8-15=G, 0-7=R
                    byte r = (byte)( c        & 0xFF);
                    byte g = (byte)((c >> 8)  & 0xFF);
                    byte b = (byte)((c >> 16) & 0xFF);
                    byte a = (byte)((c >> 24) & 0xFF);
                    if (a == 0) a = 255;
                    return new byte[] { r, g, b, a };
                }
            }
            catch { }
            return new byte[] { 180, 180, 180, 255 };
        }

        // --- Highlight rendering ---

        public void UpdateHighlight()
        {
            if (CornerA == null) { ClearHighlight(); return; }

            BlockPos b = CornerB ?? CornerA;
            int x0 = Math.Min(CornerA.X, b.X), x1 = Math.Max(CornerA.X, b.X);
            int y0 = Math.Min(CornerA.Y, b.Y), y1 = Math.Max(CornerA.Y, b.Y);
            int z0 = Math.Min(CornerA.Z, b.Z), z1 = Math.Max(CornerA.Z, b.Z);

            // Two-corner cube: pass min and max+1 with EnumHighlightShape.Cube — same
            // pattern HiLightModelDimension uses for the model's bounding box.
            var list = new List<BlockPos>
            {
                new BlockPos(x0, y0, z0, 0),
                new BlockPos(x1 + 1, y1 + 1, z1 + 1, 0)
            };
            var color = State == CopyModeState.Selected
                ? new List<int> { ColorUtil.ToRgba(120, 120, 220, 60) }   // green when ready to save
                : new List<int> { ColorUtil.ToRgba(120, 60, 220, 220) };  // amber while editing
            capi.World.HighlightBlocks(capi.World.Player, hCopySelectionID, list, color,
                EnumHighlightBlocksMode.Absolute, EnumHighlightShape.Cube);
        }

        public void ClearHighlight()
        {
            capi.World.HighlightBlocks(capi.World.Player, hCopySelectionID, new List<BlockPos>(),
                EnumHighlightBlocksMode.Absolute, EnumHighlightShape.Cube);
        }

        private static string SanitizeFilename(string name)
        {
            if (string.IsNullOrEmpty(name)) return "copy";
            var sb = new System.Text.StringBuilder();
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
                else sb.Append('_');
            }
            string s = sb.ToString().Trim('_');
            return string.IsNullOrEmpty(s) ? "copy" : s;
        }
    }
}
