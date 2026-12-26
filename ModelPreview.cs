using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    /// <summary>
    /// Generates 2D and 3D projections of a .vox model for GUI preview.
    /// The voxel surface is cached per storage version; preview rasterization
    /// writes a bounded pixel buffer instead of issuing one Cairo fill per voxel.
    /// </summary>
    public static class ModelPreview
    {
        // Dense blocks scanned before block striding kicks in (~24M cells).
        private const int MAX_SCAN_BLOCKS = 5859;
        private const int MAX_SURFACE = 100000;
        private const int MAX_COVERAGE_SURFACE = 500000;
        private const int MAX_COVERAGE_FACE_CELLS = 1000000;

        internal struct SurfaceVoxel
        {
            public int X, Y, Z;
            public byte ColorIndex, Faces;
        }

        internal struct SurfaceQuad
        {
            public int X, Y, Z;
            public int SizeX, SizeY, SizeZ;
            public byte ColorIndex, Face;
        }

        private static readonly float[] SurfaceFaceCorners =
        {
            0,0,0, 0,1,0, 1,1,0, 1,0,0,
            1,0,0, 1,1,0, 1,1,1, 1,0,1,
            1,0,1, 1,1,1, 0,1,1, 0,0,1,
            0,0,1, 0,1,1, 0,1,0, 0,0,0,
            1,1,1, 1,1,0, 0,1,0, 0,1,1,
            0,0,1, 0,0,0, 1,0,0, 1,0,1
        };

        internal sealed class SurfaceCache
        {
            public int Version = -1;
            public SurfaceVoxel[] Voxels = Array.Empty<SurfaceVoxel>();
            public SurfaceQuad[] Quads = Array.Empty<SurfaceQuad>();
            public int Count;
            public int MinX, MaxX, MinY, MaxY, MinZ, MaxZ;
            public float[] ProjX, ProjY, ProjZ;
            public float MinDepth, MaxDepth;
            // Reused by the main-thread CPU preview rasterizers to avoid LOH churn
            // while dragging; each call fully clears or refills the buffer.
            public byte[] PreviewPixels;
            public float[] PreviewDepth;
        }

        internal static SurfaceCache GetSurfaceInternal(VoxelsStorage storage) => GetSurface(storage);

        private static readonly ConditionalWeakTable<VoxelsStorage, SurfaceCache> caches =
            new ConditionalWeakTable<VoxelsStorage, SurfaceCache>();

        private static SurfaceCache GetSurface(VoxelsStorage storage)
        {
            var cache = caches.GetValue(storage, _ => new SurfaceCache());
            if (cache.Version == storage.ModelVersion && cache.Count > 0)
                return cache;

            cache.Version = storage.ModelVersion;
            cache.Count = 0;
            cache.Voxels = Array.Empty<SurfaceVoxel>();
            cache.Quads = Array.Empty<SurfaceQuad>();
            var blocks = storage.BlocksReadOnly;
            if (blocks == null || blocks.Count == 0) return cache;

            int minBX = int.MaxValue, minBY = int.MaxValue, minBZ = int.MaxValue;
            int maxBX = int.MinValue, maxBY = int.MinValue, maxBZ = int.MinValue;
            long totalVoxels = 0;
            foreach (var kvp in blocks)
            {
                var bp = kvp.Key;
                if (bp.X < minBX) minBX = bp.X; if (bp.X > maxBX) maxBX = bp.X;
                if (bp.Y < minBY) minBY = bp.Y; if (bp.Y > maxBY) maxBY = bp.Y;
                if (bp.Z < minBZ) minBZ = bp.Z; if (bp.Z > maxBZ) maxBZ = bp.Z;
                totalVoxels += kvp.Value.VoxelCount;
            }

            bool sampleBlocks = blocks.Count > MAX_SCAN_BLOCKS;
            HashSet<BlockPos> selected = sampleBlocks ? SelectOccupiedBlocks(blocks, MAX_SCAN_BLOCKS) : null;

            int initialCapacity = (int)Math.Min(MAX_SURFACE, Math.Max(4096L, totalVoxels));
            var list = new List<SurfaceVoxel>(initialCapacity);
            var probe = new BlockPos(0, 0, 0, 0);
            int seen = 0;
            int sampleStride = 1;
            bool downsampled = false;
            bool collectCoverage = !sampleBlocks;
            int seenFaceCells = 0;
            List<SurfaceVoxel> fullSurface = null;
            VoxelBlockData curBd = null, curPx = null, curNx = null;
            VoxelBlockData curPy = null, curNy = null, curPz = null, curNz = null;
            int baseX = 0, baseY = 0, baseZ = 0;
            SurfaceVoxel exMinX = default, exMaxX = default, exMinY = default, exMaxY = default, exMinZ = default, exMaxZ = default;
            bool hasExMinX = false, hasExMaxX = false, hasExMinY = false, hasExMaxY = false, hasExMinZ = false, hasExMaxZ = false;

            void Consider(int lx, int ly, int lz)
            {
                byte faces = 0;
                if (curBd.VoxelCount == 4096)
                {
                    // Full block: non-boundary neighbours are always occupied.
                    if (lx == 15 && (sampleBlocks || curPx == null || !curPx.Voxels[0, ly, lz])) faces |= 1;
                    if (lx == 0 && (sampleBlocks || curNx == null || !curNx.Voxels[15, ly, lz])) faces |= 2;
                    if (ly == 15 && (sampleBlocks || curPy == null || !curPy.Voxels[lx, 0, lz])) faces |= 4;
                    if (ly == 0 && (sampleBlocks || curNy == null || !curNy.Voxels[lx, 15, lz])) faces |= 8;
                    if (lz == 15 && (sampleBlocks || curPz == null || !curPz.Voxels[lx, ly, 0])) faces |= 16;
                    if (lz == 0 && (sampleBlocks || curNz == null || !curNz.Voxels[lx, ly, 15])) faces |= 32;
                }
                else
                {
                    if (lx < 15 ? !curBd.Voxels[lx + 1, ly, lz]
                                : sampleBlocks || curPx == null || !curPx.Voxels[0, ly, lz]) faces |= 1;
                    if (lx > 0 ? !curBd.Voxels[lx - 1, ly, lz]
                               : sampleBlocks || curNx == null || !curNx.Voxels[15, ly, lz]) faces |= 2;
                    if (ly < 15 ? !curBd.Voxels[lx, ly + 1, lz]
                                : sampleBlocks || curPy == null || !curPy.Voxels[lx, 0, lz]) faces |= 4;
                    if (ly > 0 ? !curBd.Voxels[lx, ly - 1, lz]
                               : sampleBlocks || curNy == null || !curNy.Voxels[lx, 15, lz]) faces |= 8;
                    if (lz < 15 ? !curBd.Voxels[lx, ly, lz + 1]
                                : sampleBlocks || curPz == null || !curPz.Voxels[lx, ly, 0]) faces |= 16;
                    if (lz > 0 ? !curBd.Voxels[lx, ly, lz - 1]
                               : sampleBlocks || curNz == null || !curNz.Voxels[lx, ly, 15]) faces |= 32;
                }
                if (faces == 0) return;

                var sv = new SurfaceVoxel
                {
                    X = baseX + lx, Y = baseY + ly, Z = baseZ + lz,
                    ColorIndex = curBd.MaterialIndex[lx, ly, lz],
                    Faces = faces
                };
                if (!hasExMinX || sv.X < exMinX.X) { exMinX = sv; hasExMinX = true; }
                if (!hasExMaxX || sv.X > exMaxX.X) { exMaxX = sv; hasExMaxX = true; }
                if (!hasExMinY || sv.Y < exMinY.Y) { exMinY = sv; hasExMinY = true; }
                if (!hasExMaxY || sv.Y > exMaxY.Y) { exMaxY = sv; hasExMaxY = true; }
                if (!hasExMinZ || sv.Z < exMinZ.Z) { exMinZ = sv; hasExMinZ = true; }
                if (!hasExMaxZ || sv.Z > exMaxZ.Z) { exMaxZ = sv; hasExMaxZ = true; }

                seen++;
                if (collectCoverage) seenFaceCells += BitOperations.PopCount(faces);
                if (downsampled && collectCoverage && fullSurface != null)
                {
                    if (fullSurface.Count >= MAX_COVERAGE_SURFACE || seenFaceCells > MAX_COVERAGE_FACE_CELLS)
                    {
                        fullSurface = null;
                    }
                    else fullSurface.Add(sv);
                }
                if (sampleStride > 1 && (seen % sampleStride) != 0) return;
                list.Add(sv);
                if (list.Count >= MAX_SURFACE)
                {
                    if (!downsampled)
                    {
                        if (collectCoverage && list.Count <= MAX_COVERAGE_SURFACE
                            && seenFaceCells <= MAX_COVERAGE_FACE_CELLS)
                            fullSurface = new List<SurfaceVoxel>(list);
                    }
                    downsampled = true;
                    int w = 0;
                    for (int i = 0; i < list.Count; i += 2) list[w++] = list[i];
                    if (w < list.Count) list.RemoveRange(w, list.Count - w);
                    sampleStride = checked(sampleStride * 2);
                }
            }

            foreach (var kvp in blocks)
            {
                var bp = kvp.Key;
                if (sampleBlocks && !selected.Contains(bp)) continue;

                curBd = kvp.Value;
                curPx = curNx = curPy = curNy = curPz = curNz = null;
                if (!sampleBlocks)
                {
                    probe.X = bp.X + 1; probe.Y = bp.Y; probe.Z = bp.Z; storage.TryGetVoxelBlock(probe, out curPx);
                    probe.X = bp.X - 1; storage.TryGetVoxelBlock(probe, out curNx);
                    probe.X = bp.X; probe.Y = bp.Y + 1; storage.TryGetVoxelBlock(probe, out curPy);
                    probe.Y = bp.Y - 1; storage.TryGetVoxelBlock(probe, out curNy);
                    probe.Y = bp.Y; probe.Z = bp.Z + 1; storage.TryGetVoxelBlock(probe, out curPz);
                    probe.Z = bp.Z - 1; storage.TryGetVoxelBlock(probe, out curNz);
                }
                baseX = bp.X * 16; baseY = bp.Y * 16; baseZ = bp.Z * 16;

                if (curBd.OccupiedIndices != null)
                {
                    foreach (int li in curBd.OccupiedIndices)
                        Consider((li >> 8) & 15, (li >> 4) & 15, li & 15);
                }
                else if (curBd.VoxelCount == 4096)
                {
                    // Skip full-block interior cells; traversal order matches the dense scan.
                    for (int x = 0; x < 16; x++)
                    {
                        bool xEdge = x == 0 || x == 15;
                        for (int y = 0; y < 16; y++)
                        {
                            if (xEdge || y == 0 || y == 15)
                            {
                                for (int z = 0; z < 16; z++) Consider(x, y, z);
                            }
                            else
                            {
                                Consider(x, y, 0);
                                Consider(x, y, 15);
                            }
                        }
                    }
                }
                else
                {
                    for (int x = 0; x < 16; x++)
                        for (int y = 0; y < 16; y++)
                            for (int z = 0; z < 16; z++)
                                if (curBd.Voxels[x, y, z]) Consider(x, y, z);
                }
            }

            if (downsampled && hasExMinX)
            {
                var pins = new List<SurfaceVoxel>(6);
                void AddPin(SurfaceVoxel v)
                {
                    for (int i = 0; i < pins.Count; i++)
                        if (pins[i].X == v.X && pins[i].Y == v.Y && pins[i].Z == v.Z) return;
                    pins.Add(v);
                }
                AddPin(exMinX); AddPin(exMaxX);
                AddPin(exMinY); AddPin(exMaxY);
                AddPin(exMinZ); AddPin(exMaxZ);

                var missing = new List<SurfaceVoxel>(pins.Count);
                foreach (var p in pins)
                {
                    bool present = false;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var v = list[i];
                        if (v.X == p.X && v.Y == p.Y && v.Z == p.Z) { present = true; break; }
                    }
                    if (!present) missing.Add(p);
                }
                if (missing.Count > 0)
                {
                    int excess = list.Count + missing.Count - MAX_SURFACE;
                    for (int i = list.Count - 1; i >= 0 && excess > 0; i--)
                    {
                        var v = list[i];
                        bool pinned = false;
                        for (int k = 0; k < pins.Count; k++)
                        {
                            if (pins[k].X == v.X && pins[k].Y == v.Y && pins[k].Z == v.Z) { pinned = true; break; }
                        }
                        if (pinned) continue;
                        list.RemoveAt(i);
                        excess--;
                    }
                    list.AddRange(missing);
                }
            }

            if (downsampled)
            {
                SurfaceQuad[] quads = null;
                if (fullSurface != null)
                {
                    var exact = BuildCoverageQuads(fullSurface, MAX_SURFACE, true);
                    if (exact != null && exact.Length > 0)
                    {
                        quads = exact;
                    }
                    else
                    {
                        var geometry = BuildCoverageQuads(fullSurface, MAX_SURFACE, false);
                        if (geometry != null && geometry.Length > 0)
                            quads = BuildColorLod(storage, blocks, geometry, MAX_SURFACE);
                    }
                }
                else
                {
                    var exact = BuildStreamingCoverage(storage, blocks, MAX_SURFACE, out var geometry);
                    if (exact != null && exact.Length > 0) quads = exact;
                    else if (geometry != null && geometry.Length > 0)
                        quads = BuildColorLod(storage, blocks, geometry, MAX_SURFACE);
                }
                if (quads == null || quads.Length == 0)
                    quads = BuildCoarseCoverage(blocks, minBX, maxBX, minBY, maxBY, minBZ, maxBZ, MAX_SURFACE);
                if (quads.Length > 0) cache.Quads = quads;
            }

            if (list.Count == 0) return cache;
            cache.Voxels = list.ToArray();
            cache.Count = cache.Voxels.Length;
            cache.ProjX = new float[cache.Count];
            cache.ProjY = new float[cache.Count];
            cache.ProjZ = new float[cache.Count];
            if (sampleBlocks || downsampled)
            {
                // LOD keeps the whole stored silhouette's extents even when the
                // displayed subset does not include extreme voxels.
                cache.MinX = minBX * 16; cache.MaxX = maxBX * 16 + 15;
                cache.MinY = minBY * 16; cache.MaxY = maxBY * 16 + 15;
                cache.MinZ = minBZ * 16; cache.MaxZ = maxBZ * 16 + 15;
            }
            else
            {
                var first = cache.Voxels[0];
                cache.MinX = cache.MaxX = first.X;
                cache.MinY = cache.MaxY = first.Y;
                cache.MinZ = cache.MaxZ = first.Z;
                for (int i = 1; i < cache.Count; i++)
                {
                    var v = cache.Voxels[i];
                    if (v.X < cache.MinX) cache.MinX = v.X; if (v.X > cache.MaxX) cache.MaxX = v.X;
                    if (v.Y < cache.MinY) cache.MinY = v.Y; if (v.Y > cache.MaxY) cache.MaxY = v.Y;
                    if (v.Z < cache.MinZ) cache.MinZ = v.Z; if (v.Z > cache.MaxZ) cache.MaxZ = v.Z;
                }
            }
            return cache;
        }

        private struct CoverageFace
        {
            public int Plane, U, V;
            public byte Color;
        }

        private static readonly byte[] CoverageFaceBits = { 1, 2, 4, 8, 16, 32 };
        // Face order in both mesh builders: 0:z- 1:x+ 2:z+ 3:x- 4:y+ 5:y-.
        private static readonly byte[] CoverageFaceIds = { 1, 3, 4, 5, 2, 0 };
        private static readonly byte[] CoverageFaceDirs = { 5, 0, 4, 1, 2, 3 };
        private const int CoverageTileColors = 8;

        private static long PackCell(int u, int v) => ((long)(uint)u << 32) | (uint)v;

        private struct CoverageCell
        {
            public int U;
            public byte Color;
        }

        private struct CoverageRun
        {
            public int U0, U1;
            public byte Color;
        }

        private struct CoverageRange
        {
            public int U0, U1;
        }

        private struct CoverageRect
        {
            public int U0, U1, V0, V1;
            public byte Color;
        }

        private sealed class CoverageBlock
        {
            public VoxelBlockData Data, Neighbor;
            public int N, U, V;
            public int MinN, MaxN, MinU, MaxU, MinV, MaxV;
        }

        private readonly struct CoverageTileKey : IEquatable<CoverageTileKey>
        {
            public readonly int Direction, Plane, U, V;
            public CoverageTileKey(int direction, int plane, int u, int v)
            {
                Direction = direction; Plane = plane; U = u; V = v;
            }
            public bool Equals(CoverageTileKey other) => Direction == other.Direction && Plane == other.Plane
                && U == other.U && V == other.V;
            public override bool Equals(object obj) => obj is CoverageTileKey other && Equals(other);
            public override int GetHashCode() =>
                ((Direction * 486187739 + Plane) * 73856093) ^ (U * 19349663) ^ (V * 83492791);
        }

        private static int FloorDiv(int a, int b)
        {
            int q = a / b;
            return a % b < 0 ? q - 1 : q;
        }

        private static SurfaceQuad MakeCoverageQuad(int d, int face, int plane, int u, int v,
            int width, int height, byte color)
        {
            var q = new SurfaceQuad { ColorIndex = color, Face = (byte)face };
            if (d < 2)
            {
                q.X = plane; q.Y = u; q.Z = v;
                q.SizeX = 1; q.SizeY = width; q.SizeZ = height;
            }
            else if (d < 4)
            {
                q.X = u; q.Y = plane; q.Z = v;
                q.SizeX = width; q.SizeY = 1; q.SizeZ = height;
            }
            else
            {
                q.X = u; q.Y = v; q.Z = plane;
                q.SizeX = width; q.SizeY = height; q.SizeZ = 1;
            }
            return q;
        }

        private static void GetCoverageQuadBounds(SurfaceQuad q, out int d, out int plane,
            out int u0, out int u1, out int v0, out int v1)
        {
            d = CoverageFaceDirs[q.Face];
            if (d < 2)
            {
                plane = q.X; u0 = q.Y; u1 = u0 + q.SizeY; v0 = q.Z; v1 = v0 + q.SizeZ;
            }
            else if (d < 4)
            {
                plane = q.Y; u0 = q.X; u1 = u0 + q.SizeX; v0 = q.Z; v1 = v0 + q.SizeZ;
            }
            else
            {
                plane = q.Z; u0 = q.X; u1 = u0 + q.SizeX; v0 = q.Y; v1 = v0 + q.SizeY;
            }
        }

        private sealed class CoverageQuadBuilder
        {
            private readonly bool preserveColor;
            private readonly int maxQuads;
            private readonly List<SurfaceQuad> quads;
            private readonly List<CoverageRect> active = new List<CoverageRect>();
            private readonly List<CoverageRect> extended = new List<CoverageRect>();
            private readonly List<CoverageRect> fresh = new List<CoverageRect>();
            private readonly List<CoverageRun> runs = new List<CoverageRun>();
            private readonly List<CoverageRange> covered = new List<CoverageRange>();
            private int direction, face, plane, lastV;
            private bool hasPlane;
            public bool Overflow;

            public CoverageQuadBuilder(int maxQuads, bool preserveColor)
            {
                this.maxQuads = maxQuads;
                this.preserveColor = preserveColor;
                quads = new List<SurfaceQuad>(Math.Min(maxQuads, 1024));
            }

            public List<SurfaceQuad> Quads => quads;

            public void BeginDirection(int d, int faceId)
            {
                active.Clear();
                direction = d;
                face = faceId;
                hasPlane = false;
                lastV = int.MinValue;
            }

            public void EndDirection()
            {
                if (!Overflow) FlushActive();
                active.Clear();
                hasPlane = false;
            }

            public void AddRow(int rowPlane, int v, List<CoverageCell> cells)
            {
                if (Overflow) return;
                if (!hasPlane || rowPlane != plane)
                {
                    FlushActive();
                    if (Overflow) return;
                    plane = rowPlane;
                    hasPlane = true;
                    lastV = int.MinValue;
                }
                if (lastV != int.MinValue && v != lastV + 1)
                {
                    FlushActive();
                    if (Overflow) return;
                }
                lastV = v;
                runs.Clear();
                for (int i = 0; i < cells.Count; i++)
                {
                    var c = cells[i];
                    byte color = preserveColor ? c.Color : (byte)0;
                    if (runs.Count > 0 && runs[runs.Count - 1].U1 == c.U
                        && (!preserveColor || runs[runs.Count - 1].Color == color))
                    {
                        var run = runs[runs.Count - 1];
                        run.U1 = c.U + 1;
                        runs[runs.Count - 1] = run;
                    }
                    else
                    {
                        runs.Add(new CoverageRun { U0 = c.U, U1 = c.U + 1, Color = color });
                    }
                }
                if (runs.Count == 0)
                {
                    FlushActive();
                    return;
                }

                extended.Clear();
                covered.Clear();
                int ri = 0;
                for (int ai = 0; ai < active.Count; ai++)
                {
                    var rect = active[ai];
                    while (ri < runs.Count && runs[ri].U1 <= rect.U0) ri++;
                    bool extends = false;
                    if (ri < runs.Count)
                    {
                        var run = runs[ri];
                        extends = run.U0 <= rect.U0 && run.U1 >= rect.U1
                            && (!preserveColor || run.Color == rect.Color);
                    }
                    if (extends)
                    {
                        rect.V1 = v + 1;
                        extended.Add(rect);
                        covered.Add(new CoverageRange { U0 = rect.U0, U1 = rect.U1 });
                    }
                    else
                    {
                        Emit(rect);
                        if (Overflow) { active.Clear(); return; }
                    }
                }

                fresh.Clear();
                int covPtr = 0;
                for (int r = 0; r < runs.Count; r++)
                {
                    var run = runs[r];
                    int cursor = run.U0;
                    int k = covPtr;
                    while (cursor < run.U1)
                    {
                        while (k < covered.Count && covered[k].U1 <= cursor) k++;
                        if (k >= covered.Count || covered[k].U0 >= run.U1)
                        {
                            if (cursor < run.U1)
                                fresh.Add(new CoverageRect
                                {
                                    U0 = cursor, U1 = run.U1, V0 = v, V1 = v + 1, Color = run.Color
                                });
                            cursor = run.U1;
                            break;
                        }
                        var cov = covered[k];
                        if (cov.U0 > cursor)
                        {
                            int end = Math.Min(cov.U0, run.U1);
                            if (end > cursor)
                                fresh.Add(new CoverageRect
                                {
                                    U0 = cursor, U1 = end, V0 = v, V1 = v + 1, Color = run.Color
                                });
                            cursor = end;
                            if (cursor >= run.U1) break;
                        }
                        else
                        {
                            if (cov.U1 > cursor) cursor = cov.U1;
                            k++;
                        }
                    }
                    covPtr = k;
                }

                active.Clear();
                int ei = 0, fi = 0;
                while (ei < extended.Count || fi < fresh.Count)
                {
                    CoverageRect next;
                    if (fi >= fresh.Count
                        || (ei < extended.Count && extended[ei].U0 <= fresh[fi].U0))
                        next = extended[ei++];
                    else next = fresh[fi++];
                    if (active.Count > 0)
                    {
                        var prev = active[active.Count - 1];
                        if (prev.U1 == next.U0 && prev.V0 == next.V0 && prev.V1 == next.V1
                            && (!preserveColor || prev.Color == next.Color))
                        {
                            prev.U1 = next.U1;
                            active[active.Count - 1] = prev;
                            continue;
                        }
                    }
                    active.Add(next);
                }
            }

            private void FlushActive()
            {
                if (Overflow) { active.Clear(); return; }
                for (int i = 0; i < active.Count && !Overflow; i++) Emit(active[i]);
                active.Clear();
            }

            private void Emit(CoverageRect rect)
            {
                if (Overflow) return;
                if (quads.Count >= maxQuads) { Overflow = true; return; }
                quads.Add(MakeCoverageQuad(direction, face, plane, rect.U0, rect.V0,
                    rect.U1 - rect.U0, rect.V1 - rect.V0,
                    preserveColor ? rect.Color : (byte)0));
            }
        }

        private static SurfaceQuad[] BuildCoverageQuads(List<SurfaceVoxel> voxels, int maxQuads, bool preserveColor)
        {
            var faces = new List<CoverageFace>[6];
            for (int d = 0; d < 6; d++) faces[d] = new List<CoverageFace>();
            for (int i = 0; i < voxels.Count; i++)
            {
                var sv = voxels[i];
                for (int d = 0; d < 6; d++)
                {
                    if ((sv.Faces & CoverageFaceBits[d]) == 0) continue;
                    int plane, u, v;
                    if (d < 2) { plane = sv.X; u = sv.Y; v = sv.Z; }
                    else if (d < 4) { plane = sv.Y; u = sv.X; v = sv.Z; }
                    else { plane = sv.Z; u = sv.X; v = sv.Y; }
                    faces[d].Add(new CoverageFace { Plane = plane, U = u, V = v, Color = sv.ColorIndex });
                }
            }

            Comparison<CoverageFace> compare = preserveColor
                ? (CoverageFace a, CoverageFace b) =>
                {
                    int c = a.Plane.CompareTo(b.Plane);
                    if (c != 0) return c;
                    c = a.Color.CompareTo(b.Color);
                    if (c != 0) return c;
                    c = a.V.CompareTo(b.V);
                    return c != 0 ? c : a.U.CompareTo(b.U);
                }
                : (CoverageFace a, CoverageFace b) =>
                {
                    int c = a.Plane.CompareTo(b.Plane);
                    if (c != 0) return c;
                    c = a.V.CompareTo(b.V);
                    return c != 0 ? c : a.U.CompareTo(b.U);
                };

            var quads = new List<SurfaceQuad>(Math.Min(maxQuads, 4096));
            var remaining = new HashSet<long>();
            for (int d = 0; d < 6; d++)
            {
                var list = faces[d];
                if (list.Count == 0) continue;
                list.Sort(compare);
                int spanStart = 0;
                while (spanStart < list.Count)
                {
                    int plane = list[spanStart].Plane;
                    int spanEnd = spanStart + 1;
                    while (spanEnd < list.Count && list[spanEnd].Plane == plane
                        && (!preserveColor || list[spanEnd].Color == list[spanStart].Color)) spanEnd++;

                    remaining.Clear();
                    for (int i = spanStart; i < spanEnd; i++)
                        remaining.Add(PackCell(list[i].U, list[i].V));

                    for (int i = spanStart; i < spanEnd; i++)
                    {
                        int u0 = list[i].U, v0 = list[i].V;
                        if (!remaining.Contains(PackCell(u0, v0))) continue;
                        int width = 1;
                        while (remaining.Contains(PackCell(u0 + width, v0))) width++;
                        int height = 1;
                        while (true)
                        {
                            bool fullRow = true;
                            for (int x = 0; x < width; x++)
                            {
                                if (!remaining.Contains(PackCell(u0 + x, v0 + height)))
                                {
                                    fullRow = false;
                                    break;
                                }
                            }
                            if (!fullRow) break;
                            height++;
                        }
                        for (int y = 0; y < height; y++)
                            for (int x = 0; x < width; x++)
                                remaining.Remove(PackCell(u0 + x, v0 + y));

                        var q = new SurfaceQuad { ColorIndex = list[i].Color, Face = CoverageFaceIds[d] };
                        if (d < 2)
                        {
                            q.X = plane; q.Y = u0; q.Z = v0;
                            q.SizeX = 1; q.SizeY = width; q.SizeZ = height;
                        }
                        else if (d < 4)
                        {
                            q.X = u0; q.Y = plane; q.Z = v0;
                            q.SizeX = width; q.SizeY = 1; q.SizeZ = height;
                        }
                        else
                        {
                            q.X = u0; q.Y = v0; q.Z = plane;
                            q.SizeX = width; q.SizeY = height; q.SizeZ = 1;
                        }
                        quads.Add(q);
                        if (quads.Count > maxQuads) return null;
                    }
                    spanStart = spanEnd;
                }
            }
            return quads.ToArray();
        }

        private static SurfaceQuad[] BuildStreamingCoverage(VoxelsStorage storage,
            IReadOnlyDictionary<BlockPos, VoxelBlockData> blocks, int maxQuads,
            out SurfaceQuad[] geometryQuads)
        {
            geometryQuads = Array.Empty<SurfaceQuad>();
            var geometry = new CoverageQuadBuilder(maxQuads, false);
            var exact = new CoverageQuadBuilder(maxQuads, true);
            bool exactOverflow = false;
            bool aborted = false;
            for (int d = 0; d < 6 && !aborted; d++)
            {
                geometry.BeginDirection(d, CoverageFaceIds[d]);
                if (!exactOverflow) exact.BeginDirection(d, CoverageFaceIds[d]);
                ForEachCoverageRow(storage, blocks, d, (plane, v, row) =>
                {
                    geometry.AddRow(plane, v, row);
                    if (geometry.Overflow) { aborted = true; return false; }
                    if (!exactOverflow)
                    {
                        exact.AddRow(plane, v, row);
                        if (exact.Overflow) exactOverflow = true;
                    }
                    return true;
                });
                geometry.EndDirection();
                if (geometry.Overflow) { aborted = true; break; }
                if (!exactOverflow)
                {
                    exact.EndDirection();
                    if (exact.Overflow) exactOverflow = true;
                }
            }
            if (aborted || geometry.Overflow || geometry.Quads.Count == 0)
            {
                // Outer fallback builds coarse occupancy LOD; empty keeps the old decimated path.
                return Array.Empty<SurfaceQuad>();
            }
            if (exactOverflow || exact.Overflow)
            {
                geometryQuads = geometry.Quads.ToArray();
                return null;
            }
            return exact.Quads.ToArray();
        }

        private static SurfaceQuad[] BuildColorLod(VoxelsStorage storage,
            IReadOnlyDictionary<BlockPos, VoxelBlockData> blocks, SurfaceQuad[] geometry, int maxQuads)
        {
            if (geometry == null || geometry.Length == 0) return Array.Empty<SurfaceQuad>();
            int stride = 1;
            while (CountLodPieces(geometry, stride) > maxQuads)
            {
                if (stride >= (1 << 28)) return Array.Empty<SurfaceQuad>();
                stride *= 2;
            }
            long pieceCount = CountLodPieces(geometry, stride);
            if (pieceCount <= 0 || pieceCount > maxQuads) return Array.Empty<SurfaceQuad>();

            int capacity = (int)pieceCount;
            var tiles = new Dictionary<CoverageTileKey, int>(capacity);
            var tileU = new List<int>(capacity);
            var tileV = new List<int>(capacity);
            for (int i = 0; i < geometry.Length; i++)
            {
                var q = geometry[i];
                GetCoverageQuadBounds(q, out int geometryDirection, out int plane, out int u0, out int u1, out int v0, out int v1);
                int tu0 = FloorDiv(u0, stride), tu1 = FloorDiv(u1 - 1, stride);
                int tv0 = FloorDiv(v0, stride), tv1 = FloorDiv(v1 - 1, stride);
                for (int tv = tv0; tv <= tv1; tv++)
                    for (int tu = tu0; tu <= tu1; tu++)
                    {
                        var key = new CoverageTileKey(geometryDirection, plane, tu, tv);
                        if (tiles.ContainsKey(key)) continue;
                        tiles.Add(key, tiles.Count);
                        tileU.Add(tu);
                        tileV.Add(tv);
                    }
            }

            int tileCount = tiles.Count;
            // shortcut: each LOD tile tracks at most 8 colors and picks the majority;
            // upgrade if a single tile needs accurate counts beyond 8 materials.
            var histColor = new byte[tileCount * CoverageTileColors];
            var histCount = new int[tileCount * CoverageTileColors];
            for (int d = 0; d < 6; d++)
            {
                bool complete = ForEachCoverageRow(storage, blocks, d, (plane, v, row) =>
                {
                    int tv = FloorDiv(v, stride);
                    for (int i = 0; i < row.Count; i++)
                    {
                        var cell = row[i];
                        var key = new CoverageTileKey(d, plane, FloorDiv(cell.U, stride), tv);
                        if (!tiles.TryGetValue(key, out int id)) continue;
                        int baseIdx = id * CoverageTileColors;
                        int slot = -1, empty = -1;
                        for (int s = 0; s < CoverageTileColors; s++)
                        {
                            int idx = baseIdx + s;
                            if (histCount[idx] == 0)
                            {
                                if (empty < 0) empty = s;
                            }
                            else if (histColor[idx] == cell.Color)
                            {
                                histCount[idx]++;
                                slot = s;
                                break;
                            }
                        }
                        if (slot < 0 && empty >= 0)
                        {
                            histColor[baseIdx + empty] = cell.Color;
                            histCount[baseIdx + empty] = 1;
                        }
                    }
                    return true;
                });
                if (!complete) break;
            }

            var result = new List<SurfaceQuad>(capacity);
            for (int i = 0; i < geometry.Length; i++)
            {
                var q = geometry[i];
                GetCoverageQuadBounds(q, out int d, out int plane, out int u0, out int u1, out int v0, out int v1);
                int tu0 = FloorDiv(u0, stride), tu1 = FloorDiv(u1 - 1, stride);
                int tv0 = FloorDiv(v0, stride), tv1 = FloorDiv(v1 - 1, stride);
                for (int tv = tv0; tv <= tv1; tv++)
                {
                    int pv0 = Math.Max(v0, tv * stride);
                    int pv1 = Math.Min(v1, (tv + 1) * stride);
                    if (pv0 >= pv1) continue;
                    for (int tu = tu0; tu <= tu1; tu++)
                    {
                        int pu0 = Math.Max(u0, tu * stride);
                        int pu1 = Math.Min(u1, (tu + 1) * stride);
                        if (pu0 >= pu1) continue;
                        var key = new CoverageTileKey(d, plane, tu, tv);
                        byte color = tiles.TryGetValue(key, out int id)
                            ? PickTileColor(id, tileU, tileV, histColor, histCount)
                            : q.ColorIndex;
                        result.Add(MakeCoverageQuad(d, q.Face, plane, pu0, pv0, pu1 - pu0, pv1 - pv0, color));
                    }
                }
            }
            return result.ToArray();
        }

        // shortcut: coarse LOD aggregates any occupied voxel into power-of-two cells
        // aligned to the block grid (max factor 16, max 4M cells) and keeps one color per cell;
        // upgrade if relief beyond the 100k quad budget needs finer shape or multi-color detail.
        private const int MAX_COARSE_CELLS = 4000000;

        private static SurfaceQuad[] BuildCoarseCoverage(
            IReadOnlyDictionary<BlockPos, VoxelBlockData> blocks,
            int minBX, int maxBX, int minBY, int maxBY, int minBZ, int maxBZ, int maxQuads)
        {
            int spanX = (maxBX - minBX + 1) * 16;
            int spanY = (maxBY - minBY + 1) * 16;
            int spanZ = (maxBZ - minBZ + 1) * 16;
            long totalVoxels = 0;
            foreach (var kv in blocks)
                if (kv.Value != null) totalVoxels += kv.Value.VoxelCount;
            for (int scale = 2; scale <= 16; scale *= 2)
            {
                int dimX = spanX / scale, dimY = spanY / scale, dimZ = spanZ / scale;
                long cells = (long)dimX * dimY * dimZ;
                if (cells <= 0 || cells > MAX_COARSE_CELLS) continue;
                int count = (int)cells;
                var occupied = new byte[count];
                var cellColor = new byte[count];
                foreach (var kv in blocks)
                {
                    var bp = kv.Key;
                    var bd = kv.Value;
                    if (bd == null || bd.VoxelCount <= 0) continue;
                    int baseCX = (bp.X - minBX) * 16 / scale;
                    int baseCY = (bp.Y - minBY) * 16 / scale;
                    int baseCZ = (bp.Z - minBZ) * 16 / scale;
                    if (bd.VoxelCount == 4096)
                    {
                        for (int lx = 0; lx < 16; lx++)
                            for (int ly = 0; ly < 16; ly++)
                                for (int lz = 0; lz < 16; lz++)
                                    MarkCoarseCell(occupied, cellColor, dimX, dimY,
                                        baseCX + lx / scale, baseCY + ly / scale, baseCZ + lz / scale,
                                        bd.MaterialIndex[lx, ly, lz]);
                    }
                    else if (bd.OccupiedIndices != null)
                    {
                        foreach (int packed in bd.OccupiedIndices)
                        {
                            int lx = packed >> 8, ly = (packed >> 4) & 15, lz = packed & 15;
                            if (!bd.Voxels[lx, ly, lz]) continue;
                            MarkCoarseCell(occupied, cellColor, dimX, dimY,
                                baseCX + lx / scale, baseCY + ly / scale, baseCZ + lz / scale,
                                bd.MaterialIndex[lx, ly, lz]);
                        }
                    }
                    else
                    {
                        for (int lx = 0; lx < 16; lx++)
                            for (int ly = 0; ly < 16; ly++)
                                for (int lz = 0; lz < 16; lz++)
                                    if (bd.Voxels[lx, ly, lz])
                                        MarkCoarseCell(occupied, cellColor, dimX, dimY,
                                            baseCX + lx / scale, baseCY + ly / scale, baseCZ + lz / scale,
                                            bd.MaterialIndex[lx, ly, lz]);
                    }
                }

                int occupiedCells = 0;
                for (int i = 0; i < count; i++) if (occupied[i] != 0) occupiedCells++;
                // Keep the legacy sparse-voxel fallback for lattices that would only
                // be inflated into solid blocks by any-voxel aggregation.
                if (occupiedCells == 0
                    || totalVoxels * 4 < (long)occupiedCells * scale * scale * scale)
                    continue;
                int originCX = minBX * 16 / scale;
                int originCY = minBY * 16 / scale;
                int originCZ = minBZ * 16 / scale;
                var builder = new CoverageQuadBuilder(maxQuads, true);
                var row = new List<CoverageCell>(64);
                for (int d = 0; d < 6 && !builder.Overflow; d++)
                {
                    builder.BeginDirection(d, CoverageFaceIds[d]);
                    bool positive = (d & 1) == 0;
                    int nAxis = d >> 1;
                    int dimN = nAxis == 0 ? dimX : nAxis == 1 ? dimY : dimZ;
                    int dimU = nAxis == 0 ? dimY : dimX;
                    int dimV = nAxis == 0 ? dimZ : nAxis == 1 ? dimZ : dimY;
                    int originN = nAxis == 0 ? originCX : nAxis == 1 ? originCY : originCZ;
                    int originU = nAxis == 0 ? originCY : originCX;
                    int originV = nAxis == 2 ? originCY : originCZ;
                    int strideN = nAxis == 0 ? 1 : nAxis == 1 ? dimX : dimX * dimY;
                    for (int n = 0; n < dimN && !builder.Overflow; n++)
                    {
                        for (int v = 0; v < dimV && !builder.Overflow; v++)
                        {
                            row.Clear();
                            for (int u = 0; u < dimU; u++)
                            {
                                int idx;
                                if (nAxis == 0) idx = n + u * dimX + v * dimX * dimY;
                                else if (nAxis == 1) idx = u + n * dimX + v * dimX * dimY;
                                else idx = u + v * dimX + n * dimX * dimY;
                                if (occupied[idx] == 0) continue;
                                if (positive ? (n + 1 < dimN && occupied[idx + strideN] != 0)
                                             : (n > 0 && occupied[idx - strideN] != 0))
                                    continue;
                                row.Add(new CoverageCell { U = originU + u, Color = cellColor[idx] });
                            }
                            if (row.Count > 0) builder.AddRow(originN + n, originV + v, row);
                        }
                    }
                    builder.EndDirection();
                }
                if (builder.Overflow || builder.Quads.Count == 0) continue;
                var coarse = builder.Quads;
                var result = new SurfaceQuad[coarse.Count];
                for (int i = 0; i < coarse.Count; i++)
                {
                    var q = coarse[i];
                    GetCoverageQuadBounds(q, out int d, out int plane, out int u0, out int u1,
                        out int v0, out int v1);
                    int normal = (d & 1) == 0 ? (plane + 1) * scale - 1 : plane * scale;
                    result[i] = MakeCoverageQuad(d, q.Face, normal, u0 * scale, v0 * scale,
                        (u1 - u0) * scale, (v1 - v0) * scale, q.ColorIndex);
                }
                return result;
            }
            return Array.Empty<SurfaceQuad>();
        }

        private static void MarkCoarseCell(byte[] occupied, byte[] cellColor,
            int dimX, int dimY, int x, int y, int z, byte color)
        {
            int idx = (z * dimY + y) * dimX + x;
            if (occupied[idx] != 0) return;
            occupied[idx] = 1;
            cellColor[idx] = color;
        }

        private static long CountLodPieces(SurfaceQuad[] geometry, int stride)
        {
            long total = 0;
            for (int i = 0; i < geometry.Length; i++)
            {
                GetCoverageQuadBounds(geometry[i], out _, out _, out int u0, out int u1,
                    out int v0, out int v1);
                long uw = FloorDiv(u1 - 1, stride) - FloorDiv(u0, stride) + 1L;
                long vh = FloorDiv(v1 - 1, stride) - FloorDiv(v0, stride) + 1L;
                total += uw * vh;
                if (total > int.MaxValue) return total;
            }
            return total;
        }

        private static byte PickTileColor(int id, List<int> tileU, List<int> tileV,
            byte[] histColor, int[] histCount)
        {
            int baseIdx = id * CoverageTileColors;
            int max = 0, ties = 0;
            for (int s = 0; s < CoverageTileColors; s++)
            {
                int count = histCount[baseIdx + s];
                if (count > max) { max = count; ties = 1; }
                else if (count == max && count > 0) ties++;
            }
            if (max == 0) return 0;
            int pick = 0;
            if (ties > 1)
            {
                long sum = (long)tileU[id] + tileV[id];
                long mod = sum % ties;
                if (mod < 0) mod += ties;
                pick = (int)mod;
            }
            for (int s = 0; s < CoverageTileColors; s++)
            {
                if (histCount[baseIdx + s] != max) continue;
                if (pick == 0) return histColor[baseIdx + s];
                pick--;
            }
            return 0;
        }

        private static bool ForEachCoverageRow(VoxelsStorage storage,
            IReadOnlyDictionary<BlockPos, VoxelBlockData> blocks, int d,
            Func<int, int, List<CoverageCell>, bool> onRow)
        {
            int nAxis = d >> 1;
            bool positive = (d & 1) == 0;
            var entries = new List<CoverageBlock>(blocks.Count);
            var probe = new BlockPos(0, 0, 0, 0);
            foreach (var kv in blocks)
            {
                var bp = kv.Key;
                var bd = kv.Value;
                if (!TryGetLocalBounds(bd, out int lminX, out int lmaxX,
                    out int lminY, out int lmaxY, out int lminZ, out int lmaxZ))
                    continue;
                var entry = new CoverageBlock { Data = bd };
                if (nAxis == 0)
                {
                    entry.N = bp.X; entry.U = bp.Y; entry.V = bp.Z;
                    entry.MinN = lminX; entry.MaxN = lmaxX;
                    entry.MinU = lminY; entry.MaxU = lmaxY;
                    entry.MinV = lminZ; entry.MaxV = lmaxZ;
                }
                else if (nAxis == 1)
                {
                    entry.N = bp.Y; entry.U = bp.X; entry.V = bp.Z;
                    entry.MinN = lminY; entry.MaxN = lmaxY;
                    entry.MinU = lminX; entry.MaxU = lmaxX;
                    entry.MinV = lminZ; entry.MaxV = lmaxZ;
                }
                else
                {
                    entry.N = bp.Z; entry.U = bp.X; entry.V = bp.Y;
                    entry.MinN = lminZ; entry.MaxN = lmaxZ;
                    entry.MinU = lminX; entry.MaxU = lmaxX;
                    entry.MinV = lminY; entry.MaxV = lmaxY;
                }
                probe.X = bp.X; probe.Y = bp.Y; probe.Z = bp.Z;
                if (nAxis == 0) probe.X += positive ? 1 : -1;
                else if (nAxis == 1) probe.Y += positive ? 1 : -1;
                else probe.Z += positive ? 1 : -1;
                storage.TryGetVoxelBlock(probe, out entry.Neighbor);
                entries.Add(entry);
            }
            if (entries.Count == 0) return true;
            entries.Sort((a, b) =>
            {
                int c = a.N.CompareTo(b.N);
                if (c != 0) return c;
                c = a.V.CompareTo(b.V);
                return c != 0 ? c : a.U.CompareTo(b.U);
            });

            var row = new List<CoverageCell>(32);
            int idx = 0;
            while (idx < entries.Count)
            {
                int nBlock = entries[idx].N;
                int layerEnd = idx + 1;
                while (layerEnd < entries.Count && entries[layerEnd].N == nBlock) layerEnd++;
                for (int ln = 0; ln < 16; ln++)
                {
                    int plane = nBlock * 16 + ln;
                    int g = idx;
                    while (g < layerEnd)
                    {
                        int vBlock = entries[g].V;
                        int vEnd = g + 1;
                        while (vEnd < layerEnd && entries[vEnd].V == vBlock) vEnd++;
                        for (int lv = 0; lv < 16; lv++)
                        {
                            row.Clear();
                            int globalV = vBlock * 16 + lv;
                            for (int bi = g; bi < vEnd; bi++)
                            {
                                var entry = entries[bi];
                                if (ln < entry.MinN || ln > entry.MaxN
                                    || lv < entry.MinV || lv > entry.MaxV) continue;
                                AppendCoverageBlockRow(entry, positive, nAxis, ln, lv, row);
                            }
                            if (!onRow(plane, globalV, row)) return false;
                        }
                        g = vEnd;
                    }
                }
                idx = layerEnd;
            }
            return true;
        }

        private static void AppendCoverageBlockRow(CoverageBlock entry, bool positive, int nAxis,
            int ln, int lv, List<CoverageCell> row)
        {
            var bd = entry.Data;
            var nb = entry.Neighbor;
            bool full = bd.VoxelCount == 4096;
            bool neighborFull = nb != null && nb.VoxelCount == 4096;
            bool internalNormal = positive ? ln < 15 : ln > 0;
            if (full && internalNormal) return;
            if (!internalNormal && neighborFull) return;
            int uBase = entry.U * 16;
            int luMin = entry.MinU, luMax = entry.MaxU;
            if (nAxis == 0)
            {
                if (internalNormal)
                {
                    int n1 = positive ? ln + 1 : ln - 1;
                    for (int lu = luMin; lu <= luMax; lu++)
                    {
                        if (!bd.Voxels[ln, lu, lv] || bd.Voxels[n1, lu, lv]) continue;
                        row.Add(new CoverageCell { U = uBase + lu, Color = bd.MaterialIndex[ln, lu, lv] });
                    }
                }
                else
                {
                    int n1 = positive ? 0 : 15;
                    for (int lu = luMin; lu <= luMax; lu++)
                    {
                        if (!full && !bd.Voxels[ln, lu, lv]) continue;
                        if (nb != null && nb.Voxels[n1, lu, lv]) continue;
                        row.Add(new CoverageCell { U = uBase + lu, Color = bd.MaterialIndex[ln, lu, lv] });
                    }
                }
            }
            else if (nAxis == 1)
            {
                if (internalNormal)
                {
                    int n1 = positive ? ln + 1 : ln - 1;
                    for (int lu = luMin; lu <= luMax; lu++)
                    {
                        if (!bd.Voxels[lu, ln, lv] || bd.Voxels[lu, n1, lv]) continue;
                        row.Add(new CoverageCell { U = uBase + lu, Color = bd.MaterialIndex[lu, ln, lv] });
                    }
                }
                else
                {
                    int n1 = positive ? 0 : 15;
                    for (int lu = luMin; lu <= luMax; lu++)
                    {
                        if (!full && !bd.Voxels[lu, ln, lv]) continue;
                        if (nb != null && nb.Voxels[lu, n1, lv]) continue;
                        row.Add(new CoverageCell { U = uBase + lu, Color = bd.MaterialIndex[lu, ln, lv] });
                    }
                }
            }
            else
            {
                if (internalNormal)
                {
                    int n1 = positive ? ln + 1 : ln - 1;
                    for (int lu = luMin; lu <= luMax; lu++)
                    {
                        if (!bd.Voxels[lu, lv, ln] || bd.Voxels[lu, lv, n1]) continue;
                        row.Add(new CoverageCell { U = uBase + lu, Color = bd.MaterialIndex[lu, lv, ln] });
                    }
                }
                else
                {
                    int n1 = positive ? 0 : 15;
                    for (int lu = luMin; lu <= luMax; lu++)
                    {
                        if (!full && !bd.Voxels[lu, lv, ln]) continue;
                        if (nb != null && nb.Voxels[lu, lv, n1]) continue;
                        row.Add(new CoverageCell { U = uBase + lu, Color = bd.MaterialIndex[lu, lv, ln] });
                    }
                }
            }
        }

        internal static HashSet<BlockPos> SelectOccupiedBlocks(IReadOnlyDictionary<BlockPos, VoxelBlockData> blocks, int maxCount)
        {
            // Sample actual occupied blocks across the whole model (never by
            // insertion cutoff), reserving the extents so the silhouette is
            // represented even for sparse checkerboards.
            var selected = new HashSet<BlockPos>();
            BlockPos first = default, last = default, exMinX = default, exMaxX = default;
            BlockPos exMinY = default, exMaxY = default, exMinZ = default, exMaxZ = default;
            bool haveFirst = false;
            int total = 0;
            foreach (var k in blocks.Keys)
            {
                if (!haveFirst) { first = k; exMinX = exMaxX = exMinY = exMaxY = exMinZ = exMaxZ = k; haveFirst = true; }
                last = k;
                if (k.X < exMinX.X) exMinX = k; if (k.X > exMaxX.X) exMaxX = k;
                if (k.Y < exMinY.Y) exMinY = k; if (k.Y > exMaxY.Y) exMaxY = k;
                if (k.Z < exMinZ.Z) exMinZ = k; if (k.Z > exMaxZ.Z) exMaxZ = k;
                total++;
            }

            // A block-coordinate extremum can be a plane of many blocks with
            // different local coordinates. Inspect only those six boundary
            // planes (never the whole volume) until each real voxel extreme is
            // represented by a block that actually contains it.
            BlockPos minXBlock = exMinX, maxXBlock = exMaxX;
            BlockPos minYBlock = exMinY, maxYBlock = exMaxY;
            BlockPos minZBlock = exMinZ, maxZBlock = exMaxZ;
            int bestMinX = int.MaxValue, bestMaxX = int.MinValue;
            int bestMinY = int.MaxValue, bestMaxY = int.MinValue;
            int bestMinZ = int.MaxValue, bestMaxZ = int.MinValue;
            foreach (var kvp in blocks)
            {
                var k = kvp.Key;
                if (!((k.X == exMinX.X && bestMinX > 0) || (k.X == exMaxX.X && bestMaxX < 15)
                    || (k.Y == exMinY.Y && bestMinY > 0) || (k.Y == exMaxY.Y && bestMaxY < 15)
                    || (k.Z == exMinZ.Z && bestMinZ > 0) || (k.Z == exMaxZ.Z && bestMaxZ < 15)))
                    continue;
                if (!TryGetLocalBounds(kvp.Value, out int lminX, out int lmaxX, out int lminY, out int lmaxY, out int lminZ, out int lmaxZ))
                    continue;
                if (k.X == exMinX.X && lminX < bestMinX) { bestMinX = lminX; minXBlock = k; }
                if (k.X == exMaxX.X && lmaxX > bestMaxX) { bestMaxX = lmaxX; maxXBlock = k; }
                if (k.Y == exMinY.Y && lminY < bestMinY) { bestMinY = lminY; minYBlock = k; }
                if (k.Y == exMaxY.Y && lmaxY > bestMaxY) { bestMaxY = lmaxY; maxYBlock = k; }
                if (k.Z == exMinZ.Z && lminZ < bestMinZ) { bestMinZ = lminZ; minZBlock = k; }
                if (k.Z == exMaxZ.Z && lmaxZ > bestMaxZ) { bestMaxZ = lmaxZ; maxZBlock = k; }
            }

            selected.Add(first); selected.Add(last);
            selected.Add(minXBlock); selected.Add(maxXBlock);
            selected.Add(minYBlock); selected.Add(maxYBlock);
            selected.Add(minZBlock); selected.Add(maxZBlock);
            int stride = Math.Max(1, (int)Math.Ceiling(total / (double)Math.Max(1, maxCount - selected.Count)));
            int idx = 0;
            foreach (var k in blocks.Keys)
            {
                if ((idx++ % stride) == 0) selected.Add(k);
                if (selected.Count >= maxCount) break;
            }
            return selected;
        }

        private static bool TryGetLocalBounds(VoxelBlockData bd,
            out int minX, out int maxX, out int minY, out int maxY, out int minZ, out int maxZ)
        {
            minX = minY = minZ = 16;
            maxX = maxY = maxZ = -1;
            if (bd == null || bd.VoxelCount == 0) return false;
            if (bd.VoxelCount == 4096)
            {
                minX = minY = minZ = 0;
                maxX = maxY = maxZ = 15;
                return true;
            }
            if (bd.OccupiedIndices != null)
            {
                foreach (int li in bd.OccupiedIndices)
                {
                    int x = (li >> 8) & 15, y = (li >> 4) & 15, z = li & 15;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                    if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
                }
            }
            else
            {
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 16; y++)
                        for (int z = 0; z < 16; z++)
                            if (bd.Voxels[x, y, z])
                            {
                                if (x < minX) minX = x; if (x > maxX) maxX = x;
                                if (y < minY) minY = y; if (y > maxY) maxY = y;
                                if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
                            }
            }
            return maxX >= 0;
        }

        private static int CeilDiv(int a, int b) => (a + b - 1) / b;
        private static int FloorMod(int a, int b) { int m = a % b; return m < 0 ? m + b : m; }

        private static byte[] GetPreviewPixels(SurfaceCache cache, int texSize)
        {
            int length = texSize * texSize * 4;
            byte[] pixels = cache.PreviewPixels;
            if (pixels == null || pixels.Length != length)
            {
                pixels = new byte[length];
                cache.PreviewPixels = pixels;
            }
            else
            {
                Array.Clear(pixels, 0, length);
            }
            return pixels;
        }

        private static float[] GetPreviewDepth(SurfaceCache cache, int texSize)
        {
            int length = texSize * texSize;
            float[] depth = cache.PreviewDepth;
            if (depth == null || depth.Length != length)
            {
                depth = new float[length];
                cache.PreviewDepth = depth;
            }
            Array.Fill(depth, float.MaxValue);
            return depth;
        }

        private static LoadedTexture UploadPixels(ICoreClientAPI capi, byte[] pixels, int texSize)
        {
            var surface = new ImageSurface(pixels, Format.ARGB32, texSize, texSize, texSize * 4);
            var tex = new LoadedTexture(capi);
            capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref tex);
            surface.Dispose();
            return tex;
        }

        public static LoadedTexture CreatePreviewTexture(ICoreClientAPI capi, VoxelsStorage storage, int texSize = 100)
        {
            try
            {
                if (GpuModelPreview.TryCreate(capi, storage, texSize, 0, 0, null, true, out var gpuTex))
                    return gpuTex;
                byte[] pixels = CreatePreviewPixels(storage, texSize);
                if (pixels == null) return null;
                return UploadPixels(capi, pixels, texSize);
            }
            catch
            {
                return null;
            }
        }

        public static LoadedTexture UploadPreviewPixels(ICoreClientAPI capi, byte[] pixels, int texSize = 100)
        {
            if (capi == null || pixels == null || pixels.Length < texSize * texSize * 4) return null;
            try { return UploadPixels(capi, pixels, texSize); }
            catch { return null; }
        }

        // Thread-safe CPU overview raster (apart from the shared surface cache keyed
        // weakly by storage). Used by background stat/thumbnail workers.
        public static byte[] CreatePreviewPixels(VoxelsStorage storage, int texSize = 100)
        {
            try
            {
                var cache = GetSurface(storage);
                if (cache.Count == 0) return null;

                int minX = cache.MinX, maxX = cache.MaxX;
                int minY = cache.MinY, maxY = cache.MaxY;
                int minZ = cache.MinZ, maxZ = cache.MaxZ;
                int sizeX = maxX - minX + 1;
                int sizeY = maxY - minY + 1;
                int sizeZ = maxZ - minZ + 1;
                var palette = storage.Palette;
                byte[] pixels = new byte[texSize * texSize * 4];

                float scale = (float)texSize / sizeX;
                float sy = (float)texSize / sizeY;
                if (sy < scale) scale = sy;
                scale *= 0.9f;
                float offsetX = (texSize - sizeX * scale) / 2f;
                float offsetY = (texSize - sizeY * scale) / 2f;

                long area = (long)sizeX * sizeY;
                bool useQuads = cache.Quads != null && cache.Quads.Length > 0;
                if (area <= 2000000)
                {
                    int[] depth = new int[area];
                    byte[] colorMap = new byte[area];
                    for (int i = 0; i < depth.Length; i++) depth[i] = sizeZ;

                    if (useQuads)
                    {
                        foreach (var q in cache.Quads)
                        {
                            if (q.Face != 0) continue; // -Z faces are the front projection.
                            int qx0 = Math.Max(q.X, minX), qx1 = Math.Min(q.X + q.SizeX, maxX + 1);
                            int qy0 = Math.Max(q.Y, minY), qy1 = Math.Min(q.Y + q.SizeY, maxY + 1);
                            int lz = q.Z - minZ;
                            if (qx0 >= qx1 || qy0 >= qy1 || lz >= sizeZ) continue;
                            for (int y = qy0; y < qy1; y++)
                            {
                                int idx = (y - minY) * sizeX + (qx0 - minX);
                                for (int x = qx0; x < qx1; x++, idx++)
                                {
                                    if (lz < depth[idx]) { depth[idx] = lz; colorMap[idx] = q.ColorIndex; }
                                }
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < cache.Count; i++)
                        {
                            var v = cache.Voxels[i];
                            int idx = (v.Y - minY) * sizeX + (v.X - minX);
                            int lz = v.Z - minZ;
                            if (lz < depth[idx]) { depth[idx] = lz; colorMap[idx] = v.ColorIndex; }
                        }
                    }

                    for (int x = 0; x < sizeX; x++)
                    {
                        for (int y = 0; y < sizeY; y++)
                        {
                            int idx = y * sizeX + x;
                            int d = depth[idx];
                            if (d >= sizeZ) continue;
                            GetShadedColor(palette, colorMap[idx], d, sizeZ, out long rgb);
                            // Ambient occlusion darkens edges.
                            int neighbors = 0;
                            if (x > 0 && depth[idx - 1] < sizeZ) neighbors++;
                            if (x < sizeX - 1 && depth[idx + 1] < sizeZ) neighbors++;
                            if (y > 0 && depth[idx - sizeX] < sizeZ) neighbors++;
                            if (y < sizeY - 1 && depth[idx + sizeX] < sizeZ) neighbors++;
                            if (neighbors < 4) rgb = ScaleRgb(rgb, 0.85 + 0.15 * (neighbors / 4.0));

                            float px = offsetX + x * scale;
                            float py = offsetY + (sizeY - 1 - y) * scale;
                            FillPixelRect(pixels, texSize, px, py, Math.Max(scale, 1f), Math.Max(scale, 1f), rgb);
                        }
                    }
                }
                else
                {
                    // Fallback for extreme extents: project into screen-pixel buckets.
                    int[] depth = new int[texSize * texSize];
                    byte[] colorMap = new byte[texSize * texSize];
                    for (int i = 0; i < depth.Length; i++) depth[i] = int.MaxValue;
                    if (useQuads)
                    {
                        foreach (var q in cache.Quads)
                        {
                            if (q.Face != 0) continue;
                            int qx0 = Math.Max(q.X, minX), qx1 = Math.Min(q.X + q.SizeX - 1, maxX);
                            int qy0 = Math.Max(q.Y, minY), qy1 = Math.Min(q.Y + q.SizeY - 1, maxY);
                            if (qx0 > qx1 || qy0 > qy1) continue;
                            int px0 = (int)(offsetX + (qx0 - minX) * scale);
                            int px1 = (int)(offsetX + (qx1 - minX) * scale);
                            int py0 = (int)(offsetY + (maxY - qy1) * scale);
                            int py1 = (int)(offsetY + (maxY - qy0) * scale);
                            if (px0 < 0) px0 = 0; if (py0 < 0) py0 = 0;
                            if (px1 >= texSize) px1 = texSize - 1; if (py1 >= texSize) py1 = texSize - 1;
                            if (px0 > px1 || py0 > py1) continue;
                            for (int py = py0; py <= py1; py++)
                            {
                                int idx = py * texSize + px0;
                                for (int px = px0; px <= px1; px++, idx++)
                                {
                                    if (q.Z < depth[idx]) { depth[idx] = q.Z; colorMap[idx] = q.ColorIndex; }
                                }
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < cache.Count; i++)
                        {
                            var v = cache.Voxels[i];
                            int px = (int)(offsetX + (v.X - minX) * scale);
                            int py = (int)(offsetY + (maxY - v.Y) * scale);
                            if (px < 0 || py < 0 || px >= texSize || py >= texSize) continue;
                            int idx = py * texSize + px;
                            if (v.Z < depth[idx]) { depth[idx] = v.Z; colorMap[idx] = v.ColorIndex; }
                        }
                    }
                    for (int i = 0; i < depth.Length; i++)
                    {
                        if (depth[i] == int.MaxValue) continue;
                        GetShadedColor(palette, colorMap[i], depth[i] - minZ, sizeZ, out long rgb);
                        int o = i * 4;
                        pixels[o] = (byte)(rgb & 255);
                        pixels[o + 1] = (byte)((rgb >> 8) & 255);
                        pixels[o + 2] = (byte)((rgb >> 16) & 255);
                        pixels[o + 3] = 255;
                    }
                }

                return pixels;
            }
            catch
            {
                return null;
            }
        }

        private static void GetShadedColor(byte[][] palette, byte ci, int depth, int sizeZ, out long rgb)
        {
            double r = 0.6, g = 0.6, b = 0.6;
            if (palette != null && ci < palette.Length && palette[ci] != null)
            {
                r = palette[ci][0] / 255.0;
                g = palette[ci][1] / 255.0;
                b = palette[ci][2] / 255.0;
            }
            double depthFactor = 1.0 - (double)depth / Math.Max(1, sizeZ) * 0.5;
            r = Clamp01(r * depthFactor);
            g = Clamp01(g * depthFactor);
            b = Clamp01(b * depthFactor);
            rgb = ((long)(int)(r * 255) << 16) | ((long)(int)(g * 255) << 8) | (long)(int)(b * 255);
        }

        private static long ScaleRgb(long rgb, double factor)
        {
            int r = (int)Clamp01(((rgb >> 16) & 255) / 255.0 * factor * 255);
            int g = (int)Clamp01(((rgb >> 8) & 255) / 255.0 * factor * 255);
            int b = (int)Clamp01((rgb & 255) / 255.0 * factor * 255);
            return ((long)r << 16) | ((long)g << 8) | (long)b;
        }

        private static double Clamp01(double v) => v < 0 ? 0 : (v > 1 ? 1 : v);

        private static void FillPixelRect(byte[] pixels, int texSize, float fx, float fy, float fw, float fh, long rgb)
        {
            int x0 = (int)Math.Floor(fx);
            int y0 = (int)Math.Floor(fy);
            int x1 = (int)Math.Ceiling(fx + fw);
            int y1 = (int)Math.Ceiling(fy + fh);
            if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0;
            if (x1 > texSize) x1 = texSize; if (y1 > texSize) y1 = texSize;
            byte bb = (byte)(rgb & 255), bg = (byte)((rgb >> 8) & 255), br = (byte)((rgb >> 16) & 255);
            for (int y = y0; y < y1; y++)
            {
                int o = (y * texSize + x0) * 4;
                for (int x = x0; x < x1; x++, o += 4)
                {
                    pixels[o] = bb; pixels[o + 1] = bg; pixels[o + 2] = br; pixels[o + 3] = 255;
                }
            }
        }

        public static LoadedTexture CreatePreviewTexture3D(ICoreClientAPI capi, VoxelsStorage storage,
            int texSize, double yaw, double pitch, byte[][] paletteOverride)
        {
            return CreatePreviewTexture3DInternal(capi, storage, texSize, yaw, pitch, paletteOverride);
        }

        public static LoadedTexture CreatePreviewTexture3D(ICoreClientAPI capi, VoxelsStorage storage,
            int texSize, double yaw, double pitch)
        {
            return CreatePreviewTexture3DInternal(capi, storage, texSize, yaw, pitch, null);
        }

        private static LoadedTexture CreatePreviewTexture3DInternal(ICoreClientAPI capi, VoxelsStorage storage,
            int texSize, double yaw, double pitch, byte[][] paletteOverride)
        {
            try
            {
                if (GpuModelPreview.TryCreate(capi, storage, texSize, yaw, pitch, paletteOverride, false, out var gpuTex))
                    return gpuTex;
                var cache = GetSurface(storage);
                int count = cache.Count;
                if (count == 0) return null;
                if (cache.Quads != null && cache.Quads.Length > 0)
                    return CreatePreviewTexture3DFromQuads(capi, cache, storage.Palette, texSize, yaw, pitch, paletteOverride);

                // Shared projection with GPU preview and stage backdrop; voxels are full
                // unit cells [v, v + 1], centered on the occupied-bounds box center.
                var projection = SceneProjection.Create(SceneBounds.FromCache(cache), yaw, pitch);
                double cyR = Math.Cos(yaw), syR = Math.Sin(yaw);
                double cpR = Math.Cos(pitch), spR = Math.Sin(pitch);
                var projX = cache.ProjX; var projY = cache.ProjY; var projZ = cache.ProjZ;
                for (int i = 0; i < count; i++)
                {
                    var v = cache.Voxels[i];
                    projection.RotatePoint(v.X + 0.5, v.Y + 0.5, v.Z + 0.5,
                        out double x1, out double y2, out double z2);
                    projX[i] = (float)x1;
                    projY[i] = (float)(-y2);
                    projZ[i] = (float)z2;
                }
                double scale = Math.Max(1e-6, projection.Fit * texSize * 0.5);
                double voxSize = scale;
                double centerX = texSize * 0.5;
                double centerY = texSize * 0.5;
                double depthRange = Math.Max(1e-6, projection.MaxDepth - projection.MinDepth);

                double[] faceCamDot = new double[6];
                faceCamDot[0] =  cyR * spR;
                faceCamDot[1] = -cyR * spR;
                faceCamDot[2] =  cpR;
                faceCamDot[3] = -cpR;
                faceCamDot[4] =  syR * spR + cyR * cpR;
                faceCamDot[5] = -(syR * spR + cyR * cpR);
                const double topBrightness = 1.25;
                const double frontBrightness = 1.05;
                const double sideBrightness = 0.90;
                const double backBrightness = 0.75;

                var palette = storage.Palette;
                byte[] pixels = GetPreviewPixels(cache, texSize);
                float[] depthBuf = GetPreviewDepth(cache, texSize);

                for (int i = 0; i < count; i++)
                {
                    var v = cache.Voxels[i];
                    double r = 0.6, g = 0.6, b = 0.6;
                    byte[] entry = null;
                    if (paletteOverride != null && v.ColorIndex < paletteOverride.Length)
                        entry = paletteOverride[v.ColorIndex];
                    if (entry == null && palette != null && v.ColorIndex < palette.Length)
                        entry = palette[v.ColorIndex];
                    if (entry != null)
                    {
                        r = entry[0] / 255.0;
                        g = entry[1] / 255.0;
                        b = entry[2] / 255.0;
                    }

                    double brightness;
                    if ((v.Faces & 4) != 0 && faceCamDot[2] > 0.15)
                        brightness = topBrightness;
                    else if ((v.Faces & 16) != 0 && faceCamDot[4] > 0.2 ||
                             (v.Faces & 32) != 0 && faceCamDot[5] > 0.2)
                        brightness = frontBrightness;
                    else if ((v.Faces & 1) != 0 || (v.Faces & 2) != 0)
                        brightness = sideBrightness;
                    else
                        brightness = backBrightness;

                    float depth = projZ[i];
                    double depthT = (depth - projection.MinDepth) / depthRange;
                    brightness *= 1.0 - depthT * 0.25;
                    r = Math.Min(1, r * brightness);
                    g = Math.Min(1, g * brightness);
                    b = Math.Min(1, b * brightness);
                    byte br = (byte)(r * 255), bg = (byte)(g * 255), bb = (byte)(b * 255);

                    double px = centerX + projX[i] * scale - voxSize * 0.5;
                    double py = centerY + projY[i] * scale - voxSize * 0.5;
                    int x0 = (int)Math.Floor(px);
                    int y0 = (int)Math.Floor(py);
                    int x1 = (int)Math.Ceiling(px + voxSize + 1.1);
                    int y1 = (int)Math.Ceiling(py + voxSize + 1.1);
                    if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0;
                    if (x1 > texSize) x1 = texSize; if (y1 > texSize) y1 = texSize;
                    for (int y = y0; y < y1; y++)
                    {
                        int pi = y * texSize + x0;
                        int o = pi * 4;
                        for (int x = x0; x < x1; x++, pi++, o += 4)
                        {
                            if (depth < depthBuf[pi])
                            {
                                depthBuf[pi] = depth;
                                pixels[o] = bb; pixels[o + 1] = bg; pixels[o + 2] = br; pixels[o + 3] = 255;
                            }
                        }
                    }
                }

                return UploadPixels(capi, pixels, texSize);
            }
            catch
            {
                return null;
            }
        }

        private static LoadedTexture CreatePreviewTexture3DFromQuads(ICoreClientAPI capi, SurfaceCache cache,
            byte[][] palette, int texSize, double yaw, double pitch, byte[][] paletteOverride)
        {
            byte[] pixels = GetPreviewPixels(cache, texSize);
            float[] depthBuf = GetPreviewDepth(cache, texSize);
            CreatePreviewPixels3DFromQuads(cache, palette, texSize, yaw, pitch, paletteOverride, pixels, depthBuf);
            return UploadPixels(capi, pixels, texSize);
        }

        internal static byte[] CreatePreviewPixels3DFromQuads(SurfaceCache cache,
            byte[][] palette, int texSize, double yaw, double pitch, byte[][] paletteOverride)
        {
            byte[] pixels = new byte[texSize * texSize * 4];
            float[] depthBuf = new float[texSize * texSize];
            Array.Fill(depthBuf, float.MaxValue);
            CreatePreviewPixels3DFromQuads(cache, palette, texSize, yaw, pitch, paletteOverride, pixels, depthBuf);
            return pixels;
        }

        private static void CreatePreviewPixels3DFromQuads(SurfaceCache cache,
            byte[][] palette, int texSize, double yaw, double pitch, byte[][] paletteOverride,
            byte[] pixels, float[] depthBuf)
        {
            var projection = SceneProjection.Create(SceneBounds.FromCache(cache), yaw, pitch);
            double cyR = Math.Cos(yaw), syR = Math.Sin(yaw);
            double cpR = Math.Cos(pitch), spR = Math.Sin(pitch);
            double centerX = texSize * 0.5;
            double centerY = texSize * 0.5;
            double depthRange = Math.Max(1e-6, projection.MaxDepth - projection.MinDepth);

            double[] faceCamDot = new double[6];
            faceCamDot[0] =  cyR * spR;
            faceCamDot[1] = -cyR * spR;
            faceCamDot[2] =  cpR;
            faceCamDot[3] = -cpR;
            faceCamDot[4] =  syR * spR + cyR * cpR;
            faceCamDot[5] = -(syR * spR + cyR * cpR);
            const double topBrightness = 1.25;
            const double frontBrightness = 1.05;
            const double sideBrightness = 0.90;
            const double backBrightness = 0.75;

            double[] px = new double[4], py = new double[4], pz = new double[4];
            var quads = cache.Quads;

            for (int qi = 0; qi < quads.Length; qi++)
            {
                var q = quads[qi];
                double r = 0.6, g = 0.6, b = 0.6;
                byte[] entry = null;
                if (paletteOverride != null && q.ColorIndex < paletteOverride.Length)
                    entry = paletteOverride[q.ColorIndex];
                if (entry == null && palette != null && q.ColorIndex < palette.Length)
                    entry = palette[q.ColorIndex];
                if (entry != null)
                {
                    r = entry[0] / 255.0;
                    g = entry[1] / 255.0;
                    b = entry[2] / 255.0;
                }

                double brightness;
                switch (q.Face)
                {
                    case 4: brightness = faceCamDot[2] > 0.15 ? topBrightness : backBrightness; break;
                    case 2: brightness = faceCamDot[4] > 0.2 ? frontBrightness : backBrightness; break;
                    case 0: brightness = faceCamDot[5] > 0.2 ? frontBrightness : backBrightness; break;
                    case 1:
                    case 3: brightness = sideBrightness; break;
                    default: brightness = backBrightness; break;
                }

                int cBase = q.Face * 12;
                for (int k = 0; k < 4; k++)
                {
                    int ci = cBase + k * 3;
                    double vx = q.X + SurfaceFaceCorners[ci + 0] * q.SizeX;
                    double vy = q.Y + SurfaceFaceCorners[ci + 1] * q.SizeY;
                    double vz = q.Z + SurfaceFaceCorners[ci + 2] * q.SizeZ;
                    projection.Project(vx, vy, vz, out double ndcX, out double ndcY, out double psz);
                    px[k] = centerX + ndcX * texSize * 0.5;
                    py[k] = centerY - ndcY * texSize * 0.5;
                    pz[k] = psz;
                }

                double avgDepth = (pz[0] + pz[1] + pz[2] + pz[3]) * 0.25;
                double depthT = (avgDepth - projection.MinDepth) / depthRange;
                brightness *= 1.0 - depthT * 0.25;
                byte br = (byte)(Math.Min(1, r * brightness) * 255);
                byte bg = (byte)(Math.Min(1, g * brightness) * 255);
                byte bb = (byte)(Math.Min(1, b * brightness) * 255);

                double e1x = px[1] - px[0], e1y = py[1] - py[0];
                double e2x = px[3] - px[0], e2y = py[3] - py[0];
                double det = e1x * e2y - e1y * e2x;
                if (Math.Abs(det) < 1e-9) continue;

                double minPx = Math.Min(Math.Min(px[0], px[1]), Math.Min(px[2], px[3]));
                double maxPx = Math.Max(Math.Max(px[0], px[1]), Math.Max(px[2], px[3]));
                double minPy = Math.Min(Math.Min(py[0], py[1]), Math.Min(py[2], py[3]));
                double maxPy = Math.Max(Math.Max(py[0], py[1]), Math.Max(py[2], py[3]));
                int x0 = Math.Max(0, (int)Math.Floor(minPx));
                int y0 = Math.Max(0, (int)Math.Floor(minPy));
                int x1 = Math.Min(texSize - 1, (int)Math.Floor(maxPx));
                int y1 = Math.Min(texSize - 1, (int)Math.Floor(maxPy));
                if (x0 > x1 || y0 > y1) continue;

                for (int y = y0; y <= y1; y++)
                {
                    double sy = y + 0.5 - py[0];
                    int pi = y * texSize + x0;
                    int o = pi * 4;
                    for (int x = x0; x <= x1; x++, pi++, o += 4)
                    {
                        double sx = x + 0.5 - px[0];
                        double u = (sx * e2y - sy * e2x) / det;
                        if (u < -1e-6 || u > 1.000001) continue;
                        double v = (e1x * sy - e1y * sx) / det;
                        if (v < -1e-6 || v > 1.000001) continue;
                        double depth = pz[0] + u * (pz[1] - pz[0]) + v * (pz[3] - pz[0]);
                        if (depth < depthBuf[pi])
                        {
                            depthBuf[pi] = (float)depth;
                            pixels[o] = bb; pixels[o + 1] = bg; pixels[o + 2] = br; pixels[o + 3] = 255;
                        }
                    }
                }
            }
        }
    }
}
