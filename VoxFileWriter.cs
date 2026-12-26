using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    /// <summary>
    /// Writes a GeneratedShape to a MagicaVoxel .vox file (version 150).
    /// Chunk layout: MAIN { SIZE, XYZI, RGBA }.
    /// Model axis convention matches VoxFile reader: the .vox stores (X, Y=-Z, Z=Y)
    /// so round-tripping through the reader yields the same geometry.
    /// </summary>
    public static class VoxFileWriter
    {
        private const int VERSION = 150;

        /// <summary>
        /// Writes a GeneratedShape to a .vox. When <paramref name="blockAligned"/>
        /// is true, an extra "ACBA" (AutoChisel Block-Aligned) chunk is added
        /// to the MAIN block. The mod's reader picks up that marker and loads
        /// the file WITHOUT the standard MagicaVoxel halfsize-centering or
        /// bbox normalization, so a model copied from the world keeps its
        /// original sub-block voxel offsets when reloaded. Files written
        /// without the flag stay 100% MagicaVoxel-compatible.
        /// </summary>
        public static void Write(string filePath, GeneratedShape shape, bool blockAligned = false)
        {
            if (shape == null || shape.Voxels == null)
                throw new ArgumentException("Shape is null or empty");

            int sizeX = shape.Voxels.GetLength(0);
            int sizeY = shape.Voxels.GetLength(1);
            int sizeZ = shape.Voxels.GetLength(2);

            // Collect non-empty voxels.
            // VS voxel convention (what VoxelArrayConverter creates):  (X, Y, Z) with Y = up.
            // MagicaVoxel .vox convention:                              (X, Y, Z) with Z = up.
            // VoxFile.Read converts .vox (X, Y, Z) → VS (X, Z, -Y).
            // To round-trip, we must write .vox (X, Y_vs=-Z_vox, Z_vs=Y_vox) → inverse:
            //   vox_x = vs_x,   vox_y = -vs_z + (sizeZ-1),   vox_z = vs_y
            // Bump vox_y to non-negative by adding (sizeZ-1).
            var entries = new List<byte[]>();
            for (int x = 0; x < sizeX; x++)
                for (int y = 0; y < sizeY; y++)
                    for (int z = 0; z < sizeZ; z++)
                    {
                        byte idx = shape.Voxels[x, y, z];
                        if (idx == 0) continue;
                        int voxX = x;
                        int voxY = (sizeZ - 1) - z;
                        int voxZ = y;
                        entries.Add(new byte[]
                        {
                            (byte)voxX, (byte)voxY, (byte)voxZ, idx
                        });
                    }

            // Write header + MAIN chunk with SIZE + XYZI + RGBA sub-chunks
            using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs, Encoding.ASCII))
            {
                // File magic + version
                bw.Write(Encoding.ASCII.GetBytes("VOX "));
                bw.Write(VERSION);

                // Build child chunks into a buffer so we can compute MAIN's child size.
                using (var childMs = new MemoryStream())
                using (var cw = new BinaryWriter(childMs))
                {
                    // SIZE chunk
                    WriteChunk(cw, "SIZE", sw =>
                    {
                        // .vox SIZE is (x, y, z) with z = up. We swap: voxSizeX=sizeX, voxSizeY=sizeZ, voxSizeZ=sizeY
                        sw.Write(sizeX);
                        sw.Write(sizeZ);
                        sw.Write(sizeY);
                    });

                    // XYZI chunk
                    WriteChunk(cw, "XYZI", sw =>
                    {
                        sw.Write(entries.Count);
                        foreach (var e in entries) sw.Write(e);
                    });

                    // RGBA chunk — always 256 entries, 4 bytes each (R, G, B, A)
                    // Spec: palette[i] corresponds to voxel color index i+1 (shifted).
                    // To keep our colorIdx bytes (1..255) mapping correctly on read,
                    // we write palette[i] at slot i (0-based) with A=255, and leave slot 255 zero.
                    WriteChunk(cw, "RGBA", sw =>
                    {
                        for (int i = 0; i < 256; i++)
                        {
                            byte[] c = null;
                            // Our palette slots are 1..255 (0 = empty). Shift to 0..254 here.
                            if (shape.Palette != null && i + 1 < shape.Palette.Length)
                                c = shape.Palette[i + 1];
                            if (c == null) c = new byte[] { 0, 0, 0, 0 };
                            sw.Write(c[0]);
                            sw.Write(c[1]);
                            sw.Write(c[2]);
                            sw.Write(c.Length >= 4 ? c[3] : (byte)255);
                        }
                    });

                    // AutoChisel Block-Aligned marker — see Write() docstring.
                    // Tiny chunk (single version int) so the file stays small;
                    // other voxel editors will ignore the unknown chunk.
                    if (blockAligned)
                    {
                        WriteChunk(cw, "ACBA", sw => sw.Write(1));
                    }

                    cw.Flush();
                    var childBytes = childMs.ToArray();

                    // MAIN chunk header
                    bw.Write(Encoding.ASCII.GetBytes("MAIN"));
                    bw.Write(0);                 // content bytes
                    bw.Write(childBytes.Length); // child bytes
                    bw.Write(childBytes);
                }
            }
        }

        private static void WriteChunk(BinaryWriter bw, string id, Action<BinaryWriter> writeContent)
        {
            if (id.Length != 4) throw new ArgumentException("Chunk ID must be 4 chars");
            using (var ms = new MemoryStream())
            using (var inner = new BinaryWriter(ms))
            {
                writeContent(inner);
                inner.Flush();
                var bytes = ms.ToArray();
                bw.Write(Encoding.ASCII.GetBytes(id));
                bw.Write(bytes.Length); // content bytes
                bw.Write(0);            // child bytes (none for leaf chunks)
                bw.Write(bytes);
            }
        }

        /// <summary>
        /// Streams a block-aligned selection larger than one .vox model (256³)
        /// as multiple XYZI models, each carrying block offsets in ACBA v2.
        /// Tiles are written one at a time so memory stays bounded by the tile
        /// shape rather than the whole selection. Dispose before Finish removes
        /// the partial file.
        /// </summary>
        public sealed class BlockAlignedTileWriter : IDisposable
        {
            private readonly string path;
            private readonly FileStream fs;
            private readonly BinaryWriter bw;
            private readonly byte[][] palette;
            private readonly int blocksX, blocksY, blocksZ, tileBlocks;
            private readonly int tilesX, tilesY, tilesZ, modelCount;
            private readonly long childStart;
            private int written;
            private bool finished;
            private bool disposed;
            private byte[,,] tileVoxels;
            private int tileSizeX, tileSizeY, tileSizeZ;
            private int tileVoxelCount, tileWrittenVoxels;
            private int tileCursorX, tileCursorY, tileCursorZ;
            private bool tileActive;

            public BlockAlignedTileWriter(string filePath, int blocksX, int blocksY, int blocksZ,
                int tileBlocks, byte[][] palette)
            {
                if (blocksX <= 0 || blocksY <= 0 || blocksZ <= 0)
                    throw new ArgumentException("Selection bounds must be positive");
                if (tileBlocks <= 0 || tileBlocks > 16)
                    throw new ArgumentException("Tile size must be 1..16 blocks (256 voxels max)");
                this.blocksX = blocksX;
                this.blocksY = blocksY;
                this.blocksZ = blocksZ;
                this.tileBlocks = tileBlocks;
                this.palette = palette;
                path = filePath;
                tilesX = (int)(((long)blocksX + tileBlocks - 1) / tileBlocks);
                tilesY = (int)(((long)blocksY + tileBlocks - 1) / tileBlocks);
                tilesZ = (int)(((long)blocksZ + tileBlocks - 1) / tileBlocks);
                long models = (long)tilesX * tilesY * tilesZ;
                if (models <= 0 || models > int.MaxValue)
                    throw new InvalidOperationException("Selection is too large for a .vox file");
                modelCount = (int)models;

                fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
                bw = new BinaryWriter(fs, Encoding.ASCII);
                bw.Write(Encoding.ASCII.GetBytes("VOX "));
                bw.Write(VERSION);
                bw.Write(Encoding.ASCII.GetBytes("MAIN"));
                bw.Write(0); // content bytes
                bw.Write(0); // child bytes, patched by Finish
                childStart = fs.Position;
            }

            public int ModelCount => modelCount;

            public void AddTile(int tileIndex, GeneratedShape tile)
            {
                if (disposed) throw new ObjectDisposedException(nameof(BlockAlignedTileWriter));
                if (finished) throw new InvalidOperationException("Writer already finished");
                if (tileIndex != written)
                    throw new InvalidOperationException($"Expected tile {written}, got {tileIndex}");
                if (tile?.Voxels == null)
                    throw new ArgumentException("Tile is null or empty");

                var voxels = tile.Voxels;
                int count = 0;
                for (int x = 0; x < voxels.GetLength(0); x++)
                    for (int y = 0; y < voxels.GetLength(1); y++)
                        for (int z = 0; z < voxels.GetLength(2); z++)
                            if (voxels[x, y, z] != 0) count++;

                BeginTile(tileIndex, tile, count);
                while (!WriteTileBatch(int.MaxValue)) { }
                EndTile();
            }

            public void BeginTile(int tileIndex, GeneratedShape tile, int voxelCount)
            {
                if (disposed) throw new ObjectDisposedException(nameof(BlockAlignedTileWriter));
                if (finished) throw new InvalidOperationException("Writer already finished");
                if (tileActive) throw new InvalidOperationException("A tile is already being written");
                if (tileIndex != written)
                    throw new InvalidOperationException($"Expected tile {written}, got {tileIndex}");
                if (tile?.Voxels == null)
                    throw new ArgumentException("Tile is null or empty");

                int tx, ty, tz;
                GetTileCoord(tileIndex, out tx, out ty, out tz);
                int expectX = Math.Min(tileBlocks, blocksX - tx * tileBlocks) * 16;
                int expectY = Math.Min(tileBlocks, blocksY - ty * tileBlocks) * 16;
                int expectZ = Math.Min(tileBlocks, blocksZ - tz * tileBlocks) * 16;
                int sizeX = tile.Voxels.GetLength(0);
                int sizeY = tile.Voxels.GetLength(1);
                int sizeZ = tile.Voxels.GetLength(2);
                if (sizeX != expectX || sizeY != expectY || sizeZ != expectZ)
                    throw new ArgumentException(
                        $"Tile dimensions {sizeX}x{sizeY}x{sizeZ} do not match expected {expectX}x{expectY}x{expectZ}");
                if (sizeX > 256 || sizeY > 256 || sizeZ > 256)
                    throw new InvalidOperationException("Tile exceeds the .vox 256-voxel model limit");
                if (voxelCount < 0 || voxelCount > sizeX * sizeY * sizeZ)
                    throw new ArgumentOutOfRangeException(nameof(voxelCount));

                long contentSize = 4L + 4L * voxelCount;
                if (contentSize > int.MaxValue)
                    throw new InvalidOperationException("Tile has too many voxels for a .vox chunk");

                tileVoxels = tile.Voxels;
                tileSizeX = sizeX;
                tileSizeY = sizeY;
                tileSizeZ = sizeZ;
                tileVoxelCount = voxelCount;
                tileWrittenVoxels = 0;
                tileCursorX = tileCursorY = tileCursorZ = 0;
                if (voxelCount == 0) tileCursorX = sizeX;

                // SIZE: (x, z-up, y) to match the existing writer convention.
                bw.Write(Encoding.ASCII.GetBytes("SIZE"));
                bw.Write(12);
                bw.Write(0);
                bw.Write(sizeX);
                bw.Write(sizeZ);
                bw.Write(sizeY);

                bw.Write(Encoding.ASCII.GetBytes("XYZI"));
                bw.Write((int)contentSize);
                bw.Write(0);
                bw.Write(voxelCount);
                tileActive = true;
            }

            public bool WriteTileBatch(int maxCells)
            {
                if (disposed) throw new ObjectDisposedException(nameof(BlockAlignedTileWriter));
                if (finished) throw new InvalidOperationException("Writer already finished");
                if (!tileActive) throw new InvalidOperationException("No tile is being written");
                if (maxCells <= 0) return tileCursorX >= tileSizeX;

                int processed = 0;
                while (processed < maxCells && tileCursorX < tileSizeX)
                {
                    byte idx = tileVoxels[tileCursorX, tileCursorY, tileCursorZ];
                    if (idx != 0)
                    {
                        bw.Write((byte)tileCursorX);
                        bw.Write((byte)((tileSizeZ - 1) - tileCursorZ));
                        bw.Write((byte)tileCursorY);
                        bw.Write(idx);
                        tileWrittenVoxels++;
                    }
                    processed++;
                    tileCursorZ++;
                    if (tileCursorZ >= tileSizeZ)
                    {
                        tileCursorZ = 0;
                        tileCursorY++;
                        if (tileCursorY >= tileSizeY)
                        {
                            tileCursorY = 0;
                            tileCursorX++;
                        }
                    }
                }
                return tileCursorX >= tileSizeX;
            }

            public void EndTile()
            {
                if (disposed) throw new ObjectDisposedException(nameof(BlockAlignedTileWriter));
                if (finished) throw new InvalidOperationException("Writer already finished");
                if (!tileActive) throw new InvalidOperationException("No tile is being written");
                if (tileWrittenVoxels != tileVoxelCount)
                    throw new InvalidOperationException(
                        $"Tile voxel count mismatch: expected {tileVoxelCount}, wrote {tileWrittenVoxels}");
                tileActive = false;
                tileVoxels = null;
                written++;
            }

            public void Finish()
            {
                if (disposed) throw new ObjectDisposedException(nameof(BlockAlignedTileWriter));
                if (finished) return;
                if (written != modelCount)
                    throw new InvalidOperationException(
                        $"Expected {modelCount} tiles, wrote {written}");

                // RGBA: same shifted-palette convention as Write().
                bw.Write(Encoding.ASCII.GetBytes("RGBA"));
                bw.Write(1024);
                bw.Write(0);
                for (int i = 0; i < 256; i++)
                {
                    byte[] c = null;
                    if (palette != null && i + 1 < palette.Length) c = palette[i + 1];
                    if (c == null) c = new byte[] { 0, 0, 0, 0 };
                    bw.Write(c[0]);
                    bw.Write(c[1]);
                    bw.Write(c[2]);
                    bw.Write(c.Length >= 4 ? c[3] : (byte)255);
                }

                // ACBA v2: version, model count, then signed block offsets per model.
                long acbaSize = 8L + 12L * modelCount;
                if (acbaSize > int.MaxValue)
                    throw new InvalidOperationException("Too many model tiles for ACBA offsets");
                bw.Write(Encoding.ASCII.GetBytes("ACBA"));
                bw.Write((int)acbaSize);
                bw.Write(0);
                bw.Write(2);
                bw.Write(modelCount);
                for (int i = 0; i < modelCount; i++)
                {
                    int tx, ty, tz;
                    GetTileCoord(i, out tx, out ty, out tz);
                    bw.Write(checked(tx * tileBlocks));
                    bw.Write(checked(ty * tileBlocks));
                    bw.Write(checked(tz * tileBlocks));
                }

                long childBytes = fs.Position - childStart;
                if (childBytes > int.MaxValue)
                    throw new InvalidOperationException(".vox file exceeds 2 GiB MAIN chunk limit");
                long end = fs.Position;
                fs.Position = childStart - 4; // MAIN childrenSize field
                bw.Write((int)childBytes);
                bw.Flush();
                fs.Position = end;
                fs.Flush();
                finished = true;
            }

            private void GetTileCoord(int index, out int tx, out int ty, out int tz)
            {
                int perX = tilesY * tilesZ;
                tx = index / perX;
                int rem = index % perX;
                ty = rem / tilesZ;
                tz = rem % tilesZ;
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                try { bw.Dispose(); } finally { fs.Dispose(); }
                if (!finished)
                {
                    try { if (File.Exists(path)) File.Delete(path); } catch { }
                }
            }
        }
    }
}
