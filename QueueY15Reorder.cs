using System;
using System.Collections.Generic;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    /// <summary>
    /// Single-player queue order: inside one 16^3 block, schedule REMOVE ops
    /// touching layer y=15 before ordinary ops and ADD ops touching y=15
    /// last, while keeping cell-writer, source, critical observation and
    /// cleanup dependencies. Port of the validated SnowQueueBench variant.
    /// Unsupported blocks keep their original order.
    /// </summary>
    internal sealed class QueueY15Reorderer
    {
        private const int CellCount = 4096;

        private readonly List<int>[] writers = new List<int>[CellCount];
        private readonly List<int> touchedCells = new List<int>();
        private readonly int[] cellSeen = new int[CellCount];
        private int cellToken;

        private readonly HashSet<long> edges = new HashSet<long>();
        private List<int>[] adj = new List<int>[64];
        private int[] indeg = new int[64];
        private int[] seq = new int[64];
        private int[] pos = new int[64];
        private byte[] cls = new byte[64];
        private bool[] used = new bool[64];
        private readonly List<ChiselOperation> ops = new List<ChiselOperation>();

        private int curEdges;

        public QueueY15Reorderer()
        {
            for (int i = 0; i < adj.Length; i++) adj[i] = new List<int>();
        }

        public int Blocks { get; private set; }
        public int Ops { get; private set; }
        public int MovedBlocks { get; private set; }
        public int Moved { get; private set; }
        public int Edges { get; private set; }
        public int FallbackDeferred { get; private set; }
        public int FallbackInvalid { get; private set; }
        public int FallbackCycle { get; private set; }
        public int SkipMaterialRemove { get; private set; }
        public int SkipMixed { get; private set; }
        public int SkipNonRebuild { get; private set; }

        private static int CellIdx(int x, int y, int z) => (x << 8) | (y << 4) | z;

        private static bool IsCleanup(ChiselOperation o)
            => o.IsRemove && (o.RebuildCleanup || o.IsSupportCleanup);

        private static bool IsValidOp(ChiselOperation o, BlockPos block)
        {
            if (o.Block == null || block == null
                || o.Block.X != block.X || o.Block.Y != block.Y || o.Block.Z != block.Z)
                return false;
            int b = o.BrushSize;
            if (b != 1 && b != 2 && b != 4 && b != 8) return false;
            return o.X >= 0 && o.Y >= 0 && o.Z >= 0
                && o.X + b <= 16 && o.Y + b <= 16 && o.Z + b <= 16;
        }

        public void NoteDeferredBlock() => FallbackDeferred++;

        public void ReorderBlock(List<ChiselOperation> queue, int start, int end, BlockPos block)
        {
            int len = end - start;
            if (len <= 0) return;
            Blocks++;
            Ops += len;
            ops.Clear();
            bool hasMaterialRemove = false;
            bool anyRebuild = false;
            bool allRebuild = true;
            for (int i = 0; i < len; i++)
            {
                var o = queue[start + i];
                if (!IsValidOp(o, block))
                {
                    FallbackInvalid++;
                    return;
                }
                if (o.MaterialRemove) hasMaterialRemove = true;
                if (o.IsRebuild) anyRebuild = true; else allRebuild = false;
                ops.Add(o);
            }
            // Only homogeneous IsRebuild slices are safe to reorder.
            // MaterialRemove slices pair REMOVE/ADD across dispatch state
            // (pending swap cap, grouped downgrade adjacency); non-rebuild
            // slices use the legacy build/diff path and keep original order.
            if (hasMaterialRemove)
            {
                SkipMaterialRemove++;
                return;
            }
            if (!anyRebuild)
            {
                SkipNonRebuild++;
                return;
            }
            if (!allRebuild)
            {
                SkipMixed++;
                return;
            }

            EnsureCapacity(len);
            bool cycle = false;
            curEdges = 0;
            try
            {
                // Cell writers in original op order.
                for (int i = 0; i < len; i++)
                {
                    var o = ops[i];
                    int x1 = o.X + o.BrushSize, y1 = o.Y + o.BrushSize, z1 = o.Z + o.BrushSize;
                    for (int x = o.X; x < x1; x++)
                        for (int y = o.Y; y < y1; y++)
                            for (int z = o.Z; z < z1; z++)
                            {
                                int c = CellIdx(x, y, z);
                                var list = writers[c];
                                if (list == null) { list = new List<int>(); writers[c] = list; }
                                if (list.Count == 0) touchedCells.Add(c);
                                list.Add(i);
                            }
                }

                Array.Clear(indeg, 0, len);
                Array.Clear(used, 0, len);
                for (int i = 0; i < len; i++) adj[i].Clear();
                edges.Clear();

                // Consecutive writers of the same cell keep their order.
                foreach (int c in touchedCells)
                {
                    var list = writers[c];
                    for (int k = 0; k + 1 < list.Count; k++) AddEdge(list[k], list[k + 1]);
                }

                for (int i = 0; i < len; i++)
                {
                    var o = ops[i];
                    int token = NextCellToken();
                    int x1 = o.X + o.BrushSize, y1 = o.Y + o.BrushSize, z1 = o.Z + o.BrushSize;
                    for (int x = o.X; x < x1; x++)
                        for (int y = o.Y; y < y1; y++)
                            for (int z = o.Z; z < z1; z++)
                                Observe(CellIdx(x, y, z), i, token);
                    if (!o.IsRemove && o.SourceX >= 0 && o.SourceX <= 15
                        && o.SourceY >= 0 && o.SourceY <= 15
                        && o.SourceZ >= 0 && o.SourceZ <= 15)
                        Observe(CellIdx(o.SourceX, o.SourceY, o.SourceZ), i, token);
                    if (o.IsRemove && o.RebuildExpectedColored != null)
                    {
                        foreach (int packed in o.RebuildExpectedColored)
                        {
                            int idx = packed >> 8;
                            Observe(CellIdx((idx >> 8) & 15, (idx >> 4) & 15, idx & 15), i, token);
                        }
                    }
                    if (IsCleanup(o))
                    {
                        for (int k = 0; k < len; k++)
                        {
                            if (k == i) continue;
                            if (k < i) AddEdge(k, i); else AddEdge(i, k);
                        }
                    }
                }

                // Stable Kahn order: priority 0 = remove touching y15,
                // 1 = ordinary op, 2 = add touching y15; ties by original index.
                for (int i = 0; i < len; i++)
                {
                    var o = ops[i];
                    cls[i] = (o.Y <= 15 && o.Y + o.BrushSize > 15)
                        ? (byte)(o.IsRemove ? 0 : 2) : (byte)1;
                }
                for (int step = 0; step < len; step++)
                {
                    int best = -1;
                    for (int i = 0; i < len; i++)
                    {
                        if (used[i] || indeg[i] != 0) continue;
                        if (best < 0) { best = i; continue; }
                        if (cls[i] < cls[best] || (cls[i] == cls[best] && i < best)) best = i;
                    }
                    if (best < 0) { cycle = true; break; }
                    used[best] = true;
                    seq[step] = best;
                    foreach (int v in adj[best]) indeg[v]--;
                }
            }
            finally
            {
                foreach (int c in touchedCells) writers[c].Clear();
                touchedCells.Clear();
            }

            if (cycle)
            {
                FallbackCycle++;
                return;
            }

            Edges += curEdges;
            for (int p = 0; p < len; p++) pos[seq[p]] = p;
            int moved = 0;
            for (int i = 0; i < len; i++) if (pos[i] != i) moved++;
            if (moved == 0) return;
            Moved += moved;
            MovedBlocks++;
            for (int p = 0; p < len; p++) queue[start + p] = ops[seq[p]];
        }

        private int NextCellToken()
        {
            if (++cellToken == 0)
            {
                Array.Clear(cellSeen, 0, CellCount);
                cellToken = 1;
            }
            return cellToken;
        }

        private void Observe(int cell, int i, int token)
        {
            if (cellSeen[cell] == token) return;
            cellSeen[cell] = token;
            var list = writers[cell];
            if (list == null) return;
            foreach (int w in list)
            {
                if (w == i) continue;
                if (w < i) AddEdge(w, i); else AddEdge(i, w);
            }
        }

        private void AddEdge(int u, int v)
        {
            if (u == v) return;
            long key = ((long)(uint)u << 32) | (uint)v;
            if (!edges.Add(key)) return;
            adj[u].Add(v);
            indeg[v]++;
            curEdges++;
        }

        private void EnsureCapacity(int len)
        {
            if (len <= adj.Length) return;
            int cap = adj.Length;
            while (cap < len) cap *= 2;
            var oldAdj = adj;
            adj = new List<int>[cap];
            for (int i = 0; i < cap; i++)
                adj[i] = i < oldAdj.Length ? oldAdj[i] : new List<int>();
            Array.Resize(ref indeg, cap);
            Array.Resize(ref seq, cap);
            Array.Resize(ref pos, cap);
            Array.Resize(ref cls, cap);
            Array.Resize(ref used, cap);
        }
    }
}
