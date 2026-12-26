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
        private CopySaveJob activeSaveJob;
        private string activeSaveTmpPath;
        private string activeSaveOutPath;
        private string activeSaveFileName;

        public bool IsSaving => activeSaveJob != null;
        public int SaveProcessedBlocks => activeSaveJob == null ? 0
            : (int)Math.Min(int.MaxValue, activeSaveJob.ProcessedBlocks);
        public int SaveTotalBlocks => activeSaveJob == null ? 0
            : (int)Math.Min(int.MaxValue, activeSaveJob.TotalBlocks);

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
            CancelSave();
            State = CopyModeState.WaitingFirst;
            CornerA = null;
            CornerB = null;
            ClearHighlight();
            OnStateChanged?.Invoke();
        }

        public void Cancel()
        {
            CancelSave();
            State = CopyModeState.Inactive;
            CornerA = null;
            CornerB = null;
            ClearHighlight();
            OnStateChanged?.Invoke();
        }

        /// <summary>RMB was pressed in copy mode — set/replace corners.</summary>
        public void OnRightClick(BlockPos pos)
        {
            if (pos == null || IsSaving) return;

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
            mapping = null;
            if (!StartSave(out error)) return null;
            string fname = null;
            while (!PumpSave(60000, out fname, out error, out mapping)) { }
            return fname;
        }

        /// <summary>Starts a time-budgeted save; call PumpSave from the game tick.</summary>
        public bool StartSave(out string error)
        {
            error = null;
            if (activeSaveJob != null)
            {
                error = "A copy save is already in progress.";
                return false;
            }
            if (State != CopyModeState.Selected || CornerA == null || CornerB == null)
            {
                error = "No selection to save.";
                return false;
            }

            string tmpPath = null;
            try
            {
                var bounds = GetSelectionBounds();
                if (bounds == null) throw new InvalidOperationException("No selection to save.");
                var (min, max) = bounds.Value;
                int blocksX = checked(max.X - min.X + 1);
                int blocksY = checked(max.Y - min.Y + 1);
                int blocksZ = checked(max.Z - min.Z + 1);

                string baseName = SanitizeFilename(string.IsNullOrWhiteSpace(PendingFilename) ? "copy" : PendingFilename);
                string outPath = ModPaths.UniqueModelPath(baseName, out string fname);
                tmpPath = outPath + ".tmp";
                var job = new CopySaveJob(this, capi, min, max, blocksX, blocksY, blocksZ, tmpPath);
                activeSaveJob = job;
                activeSaveTmpPath = tmpPath;
                activeSaveOutPath = outPath;
                activeSaveFileName = fname;
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                TryDelete(tmpPath);
                return false;
            }
        }

        /// <summary>
        /// Advances the active save by at most <paramref name="budgetMs"/> (always at
        /// least one block). Returns true once the job finished, succeeded or failed;
        /// otherwise false with <paramref name="fname"/> null.
        /// </summary>
        public bool PumpSave(int budgetMs, out string fname, out string error, out MaterialMapping mapping)
        {
            fname = null;
            error = null;
            mapping = null;
            var job = activeSaveJob;
            if (job == null)
            {
                error = "No copy save in progress.";
                return true;
            }

            string tmpPath = activeSaveTmpPath;
            try
            {
                if (!job.Run(budgetMs)) return false;

                activeSaveJob = null;
                string outPath = activeSaveOutPath;
                string fileName = activeSaveFileName;
                activeSaveTmpPath = activeSaveOutPath = activeSaveFileName = null;
                job.Dispose();

                if (job.ChiselBlocksFound == 0)
                {
                    TryDelete(tmpPath);
                    error = "No chisel blocks in selection.";
                    return true;
                }

                // Publish only a complete file so a failed save never leaves a
                // half-written model the browser would try to load.
                File.Move(tmpPath, outPath);

                // Build a MaterialMapping from the per-palette block codes we collected.
                if (job.PaletteToBlock != null && job.PaletteToBlock.Count > 0)
                {
                    mapping = new MaterialMapping();
                    foreach (var kv in job.PaletteToBlock)
                        mapping.Assign(kv.Key, kv.Value);
                }

                Cancel();
                fname = fileName;
                return true;
            }
            catch (Exception e)
            {
                activeSaveJob = null;
                activeSaveTmpPath = activeSaveOutPath = activeSaveFileName = null;
                try { job.Dispose(); } catch { }
                TryDelete(tmpPath);
                error = e.Message;
                fname = null;
                mapping = null;
                return true;
            }
        }

        public void CancelSave()
        {
            var job = activeSaveJob;
            string tmp = activeSaveTmpPath;
            activeSaveJob = null;
            activeSaveTmpPath = activeSaveOutPath = activeSaveFileName = null;
            if (job != null)
            {
                try { job.Dispose(); } catch { }
            }
            TryDelete(tmp);
        }

        private static void TryDelete(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        /// <summary>
        /// Walks every block in the selection bounds one bounded tile (8³ blocks)
        /// at a time. Each tile becomes one 128³ or smaller .vox model; ACBA v2
        /// records its block offset so selections larger than the 256-voxel
        /// single-model limit still round-trip. Empty / non-chisel blocks
        /// contribute no voxels.
        /// </summary>
        private const int COPY_TILE_BLOCKS = 8;
        private const int COPY_TILE_WRITE_BATCH_CELLS = 8192;

        private sealed class CopySaveJob : IDisposable
        {
            private readonly CopyModeManager owner;
            private readonly ICoreClientAPI capi;
            private readonly BlockPos min;
            private readonly int blocksX, blocksY, blocksZ;
            private readonly VoxFileWriter.BlockAlignedTileWriter writer;
            private readonly byte[][] palette = new byte[256][];
            private readonly Dictionary<int, byte> blockIdToPalette = new Dictionary<int, byte>();
            public readonly Dictionary<byte, AssetLocation> PaletteToBlock = new Dictionary<byte, AssetLocation>();
            private int nextPaletteIdx = 1;
            private int tileIndex, tileX, tileY, tileZ;
            private int tileBXSize, tileBYSize, tileBZSize;
            private int bx, by, bz;
            private byte[,,] voxels;
            private int tileVoxelCount;
            private bool writingTile;
            private bool disposed;
            public long ProcessedBlocks { get; private set; }
            public readonly long TotalBlocks;
            public int ChiselBlocksFound { get; private set; }

            public CopySaveJob(CopyModeManager owner, ICoreClientAPI capi, BlockPos min, BlockPos max,
                int blocksX, int blocksY, int blocksZ, string tmpPath)
            {
                this.owner = owner;
                this.capi = capi;
                this.min = min;
                this.blocksX = blocksX;
                this.blocksY = blocksY;
                this.blocksZ = blocksZ;
                TotalBlocks = (long)blocksX * blocksY * blocksZ;
                for (int i = 0; i < palette.Length; i++) palette[i] = new byte[] { 180, 180, 180, 255 };
                writer = new VoxFileWriter.BlockAlignedTileWriter(
                    tmpPath, blocksX, blocksY, blocksZ, COPY_TILE_BLOCKS, palette);
            }

            public bool Run(int budgetMs)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    if (writingTile)
                    {
                        if (writer.WriteTileBatch(COPY_TILE_WRITE_BATCH_CELLS))
                        {
                            writer.EndTile();
                            tileIndex++;
                            writingTile = false;
                            voxels = null;
                            if (AdvanceTile())
                            {
                                writer.Finish();
                                return true;
                            }
                        }
                        if (budgetMs <= 0 || sw.ElapsedMilliseconds >= budgetMs) return false;
                        continue;
                    }

                    if (voxels == null) PrepareTile();
                    ProcessBlock();
                    ProcessedBlocks++;
                    if (AdvanceBlock())
                    {
                        writer.BeginTile(tileIndex, new GeneratedShape { Voxels = voxels, Palette = palette }, tileVoxelCount);
                        writingTile = true;
                    }
                    if (budgetMs <= 0 || sw.ElapsedMilliseconds >= budgetMs) return false;
                }
            }

            private void PrepareTile()
            {
                tileBXSize = Math.Min(COPY_TILE_BLOCKS, blocksX - tileX);
                tileBYSize = Math.Min(COPY_TILE_BLOCKS, blocksY - tileY);
                tileBZSize = Math.Min(COPY_TILE_BLOCKS, blocksZ - tileZ);
                voxels = new byte[tileBXSize * 16, tileBYSize * 16, tileBZSize * 16];
                bx = by = bz = 0;
                tileVoxelCount = 0;
            }

            private void ProcessBlock()
            {
                var worldPos = new BlockPos(min.X + tileX + bx, min.Y + tileY + by, min.Z + tileZ + bz, 0);
                if (capi.World.BlockAccessor.GetChunkAtBlockPos(worldPos) == null)
                    throw new InvalidOperationException($"Selection contains an unloaded chunk at {worldPos}; copy aborted.");
                var be = capi.World.BlockAccessor.GetBlockEntity(worldPos);
                if (!(be is BlockEntityMicroBlock micro)) return;

                ChiselBlocksFound++;
                BoolArray16x16x16 vox;
                byte[,,] materials;
                try
                {
                    micro.ConvertToVoxels(out vox, out materials);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Chisel block at {worldPos} has unreadable voxel data; copy aborted.", ex);
                }
                if (vox == null || materials == null
                    || materials.GetLength(0) != 16 || materials.GetLength(1) != 16 || materials.GetLength(2) != 16)
                    throw new InvalidOperationException($"Chisel block at {worldPos} has unreadable voxel data; copy aborted.");
                int[] blockIds = micro.BlockIds;
                if (blockIds == null || blockIds.Length == 0)
                    throw new InvalidOperationException($"Chisel block at {worldPos} has no material IDs; copy aborted.");

                for (int vx = 0; vx < 16; vx++)
                    for (int vy = 0; vy < 16; vy++)
                        for (int vz = 0; vz < 16; vz++)
                        {
                            if (!vox[vx, vy, vz]) continue;
                            byte matIdx = materials[vx, vy, vz];
                            if (matIdx >= blockIds.Length)
                                throw new InvalidOperationException(
                                    $"Chisel block at {worldPos} has invalid material index {matIdx}; copy aborted.");
                            int blockId = blockIds[matIdx];
                            if (blockId <= 0)
                                throw new InvalidOperationException(
                                    $"Chisel block at {worldPos} has invalid block ID {blockId}; copy aborted.");

                            if (!blockIdToPalette.TryGetValue(blockId, out byte pIdx))
                            {
                                if (nextPaletteIdx > 255)
                                    throw new InvalidOperationException("Selection uses more than 255 distinct block types; copy aborted to preserve materials.");
                                var block = capi.World.GetBlock(blockId);
                                if (block == null || block.BlockId != blockId || block.Code == null
                                    || string.IsNullOrEmpty(block.Code.Path))
                                    throw new InvalidOperationException(
                                        $"Chisel block at {worldPos} references invalid block {blockId}; copy aborted.");
                                pIdx = (byte)nextPaletteIdx++;
                                palette[pIdx] = owner.SampleBlockColor(block, worldPos);
                                blockIdToPalette[blockId] = pIdx;
                                PaletteToBlock[pIdx] = block.Code.Clone();
                            }

                            voxels[bx * 16 + vx, by * 16 + vy, bz * 16 + vz] = pIdx;
                            tileVoxelCount++;
                        }
            }

            private bool AdvanceBlock()
            {
                bz++;
                if (bz < tileBZSize) return false;
                bz = 0; by++;
                if (by < tileBYSize) return false;
                by = 0; bx++;
                return bx >= tileBXSize;
            }

            private bool AdvanceTile()
            {
                tileZ += COPY_TILE_BLOCKS;
                if (tileZ < blocksZ) return false;
                tileZ = 0; tileY += COPY_TILE_BLOCKS;
                if (tileY < blocksY) return false;
                tileY = 0; tileX += COPY_TILE_BLOCKS;
                return tileX >= blocksX;
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                try { writer.Dispose(); } catch { }
            }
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
