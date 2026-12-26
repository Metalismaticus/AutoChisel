using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    /// <summary>
    /// Renders a translucent 3D hologram of a .vox model in the world using a
    /// face-culled mesh uploaded once to the GPU. Preparation scans a bounded
    /// number of cells/blocks; shader animation pulses the model opacity.
    /// </summary>
    public class HologramRenderer : IRenderer, IDisposable
    {
        private const int MAX_SCAN_BLOCKS = 5859; // ~24M dense voxel cells
        private const int MAX_FACES = 120000;
        private const int PINNED_FACE_RESERVE = 36; // six extreme voxels, six faces each

        private ICoreClientAPI capi;
        private MeshRef meshRef;
        private Matrixf modelMat = new Matrixf();
        private bool visible = false;
        private int textureId;

        private double originX, originY, originZ;
        private float modelHeightBlocks = 1f;
        private IShaderProgram hologramShader;
        private float elapsedSec = 0f;

        public double RenderOrder => 0.5;
        public int RenderRange => 200;

        public HologramRenderer(ICoreClientAPI capi)
        {
            this.capi = capi;
            capi.Event.RegisterRenderer(this, EnumRenderStage.AfterOIT);
            textureId = 0;
        }

        public void SetShader(IShaderProgram program)
        {
            hologramShader = program;
        }

        private void EnsureTextureId()
        {
            if (textureId != 0) return;
            try
            {
                var atlas = capi?.BlockTextureAtlas;
                var tex = atlas?.AtlasTextures;
                if (tex != null && tex.Count > 0 && tex[0] != null)
                    textureId = tex[0].TextureId;
            }
            catch { /* atlas still not ready — try again next frame */ }
        }

        public void SetVisible(bool v) => visible = v;

        /// <summary>Moves the rendered hologram without rebuilding its mesh (pure translation).</summary>
        public void ShiftOrigin(float dxBlocks, float dyBlocks, float dzBlocks)
        {
            originX += dxBlocks;
            originY += dyBlocks;
            originZ += dzBlocks;
        }

        // Face templates copied from CubeMeshUtil.GetCube face order:
        // 0:z- 1:x+ 2:z+ 3:x- 4:y+ 5:y-.
        private static readonly float[] FaceCorners =
        {
            0,0,0, 0,1,0, 1,1,0, 1,0,0,
            1,0,0, 1,1,0, 1,1,1, 1,0,1,
            1,0,1, 1,1,1, 0,1,1, 0,0,1,
            0,0,1, 0,1,1, 0,1,0, 0,0,0,
            1,1,1, 1,1,0, 0,1,0, 0,1,1,
            0,0,1, 0,0,0, 1,0,0, 1,0,1
        };
        private static readonly float[] FaceUvs = { 0.0625f, 0f, 0.0625f, 0.0625f, 0f, 0.0625f, 0f, 0f };
        private static readonly int[] QuadIndices = { 0, 1, 2, 0, 2, 3 };

        private sealed class MeshBuilder
        {
            public float[] Xyz;
            public byte[] Rgba;
            public float[] Uv;
            public int[] Indices;
            public byte[] FaceDirs;
            public int Faces;
            public bool Truncated;
            private int capacity;
            private readonly long[] dirSeen = new long[6];
            private long faceStride = 1;

            public MeshBuilder(int initialCapacity)
            {
                capacity = initialCapacity;
                Xyz = new float[capacity * 4 * 3];
                Rgba = new byte[capacity * 4 * 4];
                Uv = new float[capacity * 4 * 2];
                Indices = new int[capacity * 6];
                FaceDirs = new byte[capacity];
            }

            private void Decimate()
            {
                int w = 0;
                var dirPos = new int[6];
                for (int i = 0; i < Faces; i++)
                {
                    int dir = FaceDirs[i];
                    if ((dirPos[dir]++ & 1) != 0) continue;
                    int sv = i * 4, dv = w * 4;
                    Array.Copy(Xyz, sv * 3, Xyz, dv * 3, 12);
                    Array.Copy(Rgba, sv * 4, Rgba, dv * 4, 16);
                    Array.Copy(Uv, sv * 2, Uv, dv * 2, 8);
                    int si = i * 6, di = w * 6;
                    for (int k = 0; k < 6; k++) Indices[di + k] = Indices[si + k] - sv + dv;
                    FaceDirs[w] = (byte)dir;
                    w++;
                }
                Faces = w;
                Truncated = true;
                if (faceStride < (1L << 30)) faceStride *= 2;
                Array.Clear(dirSeen, 0, dirSeen.Length);
            }

            public void AddFace(int face, int lx, int ly, int lz, byte r, byte g, byte b)
            {
                if (Faces >= MAX_FACES - PINNED_FACE_RESERVE) Decimate();
                if (faceStride > 1 && (dirSeen[face]++ % faceStride) != 0) return;
                AppendFace(face, lx, ly, lz, r, g, b);
            }

            public void AddPinnedFace(int face, int lx, int ly, int lz, byte r, byte g, byte b)
            {
                if (Faces >= MAX_FACES || ContainsFace(face, lx, ly, lz)) return;
                AppendFace(face, lx, ly, lz, r, g, b);
            }

            public void AddCoverageQuad(int face, int lx, int ly, int lz, int sx, int sy, int sz,
                byte r, byte g, byte b)
            {
                if (Faces >= MAX_FACES) return;
                AppendFace(face, lx, ly, lz, r, g, b, sx, sy, sz);
            }

            private bool ContainsFace(int face, int lx, int ly, int lz)
            {
                int cBase = face * 12;
                float x0 = (lx + FaceCorners[cBase]) * 0.0625f;
                float y0 = (ly + FaceCorners[cBase + 1]) * 0.0625f;
                float z0 = (lz + FaceCorners[cBase + 2]) * 0.0625f;
                for (int fi = 0; fi < Faces; fi++)
                {
                    int off = fi * 12;
                    if (Xyz[off] != x0 || Xyz[off + 1] != y0 || Xyz[off + 2] != z0) continue;
                    bool same = true;
                    for (int k = 1; k < 4 && same; k++)
                    {
                        int ci = cBase + k * 3;
                        int p = off + k * 3;
                        same = Xyz[p] == (lx + FaceCorners[ci]) * 0.0625f
                            && Xyz[p + 1] == (ly + FaceCorners[ci + 1]) * 0.0625f
                            && Xyz[p + 2] == (lz + FaceCorners[ci + 2]) * 0.0625f;
                    }
                    if (same) return true;
                }
                return false;
            }

            private void AppendFace(int face, int lx, int ly, int lz, byte r, byte g, byte b,
                int sx = 1, int sy = 1, int sz = 1)
            {
                if (Faces == capacity) Grow();
                int fi = Faces++;
                FaceDirs[fi] = (byte)face;
                int vBase = fi * 4;
                int cBase = face * 12;
                int xyzOff = vBase * 3;
                int rgbaOff = vBase * 4;
                int uvOff = vBase * 2;
                for (int k = 0; k < 4; k++)
                {
                    int ci = cBase + k * 3;
                    Xyz[xyzOff + k * 3 + 0] = (lx + FaceCorners[ci + 0] * sx) * 0.0625f;
                    Xyz[xyzOff + k * 3 + 1] = (ly + FaceCorners[ci + 1] * sy) * 0.0625f;
                    Xyz[xyzOff + k * 3 + 2] = (lz + FaceCorners[ci + 2] * sz) * 0.0625f;
                    int ro = rgbaOff + k * 4;
                    Rgba[ro] = r; Rgba[ro + 1] = g; Rgba[ro + 2] = b; Rgba[ro + 3] = 128;
                    Uv[uvOff + k * 2] = FaceUvs[k * 2];
                    Uv[uvOff + k * 2 + 1] = FaceUvs[k * 2 + 1];
                }
                int io = fi * 6;
                for (int k = 0; k < 6; k++) Indices[io + k] = vBase + QuadIndices[k];
            }

            private void Grow()
            {
                capacity = Math.Min(MAX_FACES, capacity * 2);
                Array.Resize(ref Xyz, capacity * 4 * 3);
                Array.Resize(ref Rgba, capacity * 4 * 4);
                Array.Resize(ref Uv, capacity * 4 * 2);
                Array.Resize(ref Indices, capacity * 6);
                Array.Resize(ref FaceDirs, capacity);
            }

            public MeshData ToMeshData()
            {
                int verts = Faces * 4;
                int idx = Faces * 6;
                Array.Resize(ref Xyz, verts * 3);
                Array.Resize(ref Rgba, verts * 4);
                Array.Resize(ref Uv, verts * 2);
                Array.Resize(ref Indices, idx);
                var mesh = new MeshData(verts, idx).WithColorMaps().WithRenderpasses().WithXyzFaces();
                mesh.xyz = Xyz;
                mesh.Rgba = Rgba;
                mesh.Uv = Uv;
                mesh.Indices = Indices;
                mesh.VerticesCount = verts;
                mesh.IndicesCount = idx;
                return mesh;
            }
        }

        private struct PinnedVoxel
        {
            public int X, Y, Z;
            public byte R, G, B, Mask;
            public bool Set;
        }

        private static int CeilDiv(int a, int b) => (a + b - 1) / b;
        private static int FloorMod(int a, int b) { int m = a % b; return m < 0 ? m + b : m; }

        public void SetModel(VoxelsStorage storage)
        {
            meshRef?.Dispose();
            meshRef = null;

            try
            {
                var data = BuildMeshData(storage);
                if (data != null)
                    meshRef = capi.Render.UploadMesh(data);
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[Hologram] SetModel error: " + e);
            }
        }

        internal MeshData BuildMeshData(VoxelsStorage storage)
        {
            {
                var voxelBlocks = storage.BlocksReadOnly;
                if (voxelBlocks == null || voxelBlocks.Count == 0) return null;

                var palette = storage.Palette;
                int minBX = int.MaxValue, minBY = int.MaxValue, minBZ = int.MaxValue;
                int maxBX = int.MinValue, maxBY = int.MinValue, maxBZ = int.MinValue;
                long totalVoxels = 0;
                foreach (var kvp in voxelBlocks)
                {
                    var bp = kvp.Key;
                    if (bp.X < minBX) minBX = bp.X; if (bp.X > maxBX) maxBX = bp.X;
                    if (bp.Y < minBY) minBY = bp.Y; if (bp.Y > maxBY) maxBY = bp.Y;
                    if (bp.Z < minBZ) minBZ = bp.Z; if (bp.Z > maxBZ) maxBZ = bp.Z;
                    totalVoxels += kvp.Value.VoxelCount;
                }
                originX = minBX; originY = minBY; originZ = minBZ;
                modelHeightBlocks = Math.Max(1f, maxBY - minBY + 1);

                bool sampleBlocks = voxelBlocks.Count > MAX_SCAN_BLOCKS;
                var coverage = ModelPreview.GetSurfaceInternal(storage).Quads;
                if (coverage != null && coverage.Length > 0 && coverage.Length <= MAX_FACES)
                {
                    int offX = minBX * 16, offY = minBY * 16, offZ = minBZ * 16;
                    var coverageBuilder = new MeshBuilder(coverage.Length);
                    for (int i = 0; i < coverage.Length; i++)
                    {
                        var q = coverage[i];
                        byte r = 80, g = 180, b = 255;
                        if (palette != null && q.ColorIndex < palette.Length && palette[q.ColorIndex] != null)
                        { r = palette[q.ColorIndex][0]; g = palette[q.ColorIndex][1]; b = palette[q.ColorIndex][2]; }
                        coverageBuilder.AddCoverageQuad(q.Face, q.X - offX, q.Y - offY, q.Z - offZ,
                            q.SizeX, q.SizeY, q.SizeZ, r, g, b);
                    }
                    return coverageBuilder.ToMeshData();
                }
                var selectedBlocks = sampleBlocks ? ModelPreview.SelectOccupiedBlocks(voxelBlocks, MAX_SCAN_BLOCKS) : null;

                int initialCapacity = (int)Math.Min(MAX_FACES, Math.Max(1024L, totalVoxels * 6L));
                var builder = new MeshBuilder(initialCapacity);
                var probe = new BlockPos(0, 0, 0, 0);
                VoxelBlockData bd = null, px = null, nxB = null, py = null, nyB = null, pz = null, nzB = null;
                int baseLX = 0, baseLY = 0, baseLZ = 0;
                PinnedVoxel pinMinX = default, pinMaxX = default, pinMinY = default, pinMaxY = default, pinMinZ = default, pinMaxZ = default;

                void Consider(int lx, int ly, int lz)
                {
                    bool emptyPX, emptyNX, emptyPY, emptyNY, emptyPZ, emptyNZ;
                    if (bd.VoxelCount == 4096)
                    {
                        // Full block: non-boundary neighbours are always occupied.
                        emptyPX = lx == 15 && (sampleBlocks || px == null || !px.Voxels[0, ly, lz]);
                        emptyNX = lx == 0 && (sampleBlocks || nxB == null || !nxB.Voxels[15, ly, lz]);
                        emptyPY = ly == 15 && (sampleBlocks || py == null || !py.Voxels[lx, 0, lz]);
                        emptyNY = ly == 0 && (sampleBlocks || nyB == null || !nyB.Voxels[lx, 15, lz]);
                        emptyPZ = lz == 15 && (sampleBlocks || pz == null || !pz.Voxels[lx, ly, 0]);
                        emptyNZ = lz == 0 && (sampleBlocks || nzB == null || !nzB.Voxels[lx, ly, 15]);
                    }
                    else
                    {
                        emptyPX = lx < 15 ? !bd.Voxels[lx + 1, ly, lz]
                            : sampleBlocks || px == null || !px.Voxels[0, ly, lz];
                        emptyNX = lx > 0 ? !bd.Voxels[lx - 1, ly, lz]
                            : sampleBlocks || nxB == null || !nxB.Voxels[15, ly, lz];
                        emptyPY = ly < 15 ? !bd.Voxels[lx, ly + 1, lz]
                            : sampleBlocks || py == null || !py.Voxels[lx, 0, lz];
                        emptyNY = ly > 0 ? !bd.Voxels[lx, ly - 1, lz]
                            : sampleBlocks || nyB == null || !nyB.Voxels[lx, 15, lz];
                        emptyPZ = lz < 15 ? !bd.Voxels[lx, ly, lz + 1]
                            : sampleBlocks || pz == null || !pz.Voxels[lx, ly, 0];
                        emptyNZ = lz > 0 ? !bd.Voxels[lx, ly, lz - 1]
                            : sampleBlocks || nzB == null || !nzB.Voxels[lx, ly, 15];
                    }
                    if (!emptyPX && !emptyNX && !emptyPY && !emptyNY && !emptyPZ && !emptyNZ) return;

                    byte ci = bd.MaterialIndex[lx, ly, lz];
                    byte r = 80, g = 180, b = 255;
                    if (palette != null && ci < palette.Length && palette[ci] != null)
                    { r = palette[ci][0]; g = palette[ci][1]; b = palette[ci][2]; }
                    int glx = baseLX + lx, gly = baseLY + ly, glz = baseLZ + lz;
                    byte mask = 0;
                    if (emptyPX) mask |= 1 << 1;
                    if (emptyNX) mask |= 1 << 3;
                    if (emptyPY) mask |= 1 << 4;
                    if (emptyNY) mask |= 1 << 5;
                    if (emptyPZ) mask |= 1 << 2;
                    if (emptyNZ) mask |= 1 << 0;
                    if (!pinMinX.Set || glx < pinMinX.X)
                        pinMinX = new PinnedVoxel { X = glx, Y = gly, Z = glz, R = r, G = g, B = b, Mask = mask, Set = true };
                    if (!pinMaxX.Set || glx > pinMaxX.X)
                        pinMaxX = new PinnedVoxel { X = glx, Y = gly, Z = glz, R = r, G = g, B = b, Mask = mask, Set = true };
                    if (!pinMinY.Set || gly < pinMinY.Y)
                        pinMinY = new PinnedVoxel { X = glx, Y = gly, Z = glz, R = r, G = g, B = b, Mask = mask, Set = true };
                    if (!pinMaxY.Set || gly > pinMaxY.Y)
                        pinMaxY = new PinnedVoxel { X = glx, Y = gly, Z = glz, R = r, G = g, B = b, Mask = mask, Set = true };
                    if (!pinMinZ.Set || glz < pinMinZ.Z)
                        pinMinZ = new PinnedVoxel { X = glx, Y = gly, Z = glz, R = r, G = g, B = b, Mask = mask, Set = true };
                    if (!pinMaxZ.Set || glz > pinMaxZ.Z)
                        pinMaxZ = new PinnedVoxel { X = glx, Y = gly, Z = glz, R = r, G = g, B = b, Mask = mask, Set = true };

                    if (emptyPX) builder.AddFace(1, glx, gly, glz, r, g, b);
                    if (emptyNX) builder.AddFace(3, glx, gly, glz, r, g, b);
                    if (emptyPY) builder.AddFace(4, glx, gly, glz, r, g, b);
                    if (emptyNY) builder.AddFace(5, glx, gly, glz, r, g, b);
                    if (emptyPZ) builder.AddFace(2, glx, gly, glz, r, g, b);
                    if (emptyNZ) builder.AddFace(0, glx, gly, glz, r, g, b);
                }

                foreach (var kvp in voxelBlocks)
                {
                    var bp = kvp.Key;
                    if (sampleBlocks && !selectedBlocks.Contains(bp)) continue;
                    bd = kvp.Value;
                    px = nxB = py = nyB = pz = nzB = null;
                    if (!sampleBlocks)
                    {
                        probe.X = bp.X + 1; probe.Y = bp.Y; probe.Z = bp.Z; storage.TryGetVoxelBlock(probe, out px);
                        probe.X = bp.X - 1; storage.TryGetVoxelBlock(probe, out nxB);
                        probe.X = bp.X; probe.Y = bp.Y + 1; storage.TryGetVoxelBlock(probe, out py);
                        probe.Y = bp.Y - 1; storage.TryGetVoxelBlock(probe, out nyB);
                        probe.Y = bp.Y; probe.Z = bp.Z + 1; storage.TryGetVoxelBlock(probe, out pz);
                        probe.Z = bp.Z - 1; storage.TryGetVoxelBlock(probe, out nzB);
                    }
                    baseLX = (bp.X - minBX) * 16;
                    baseLY = (bp.Y - minBY) * 16;
                    baseLZ = (bp.Z - minBZ) * 16;

                    if (bd.OccupiedIndices != null)
                    {
                        foreach (int li in bd.OccupiedIndices)
                            Consider((li >> 8) & 15, (li >> 4) & 15, li & 15);
                    }
                    else if (bd.VoxelCount == 4096)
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
                                    if (bd.Voxels[x, y, z]) Consider(x, y, z);
                    }
                }

                if (builder.Truncated)
                {
                    var pins = new List<PinnedVoxel>(6);
                    foreach (var p in new[] { pinMinX, pinMaxX, pinMinY, pinMaxY, pinMinZ, pinMaxZ })
                    {
                        if (!p.Set) continue;
                        bool duplicate = false;
                        for (int i = 0; i < pins.Count; i++)
                        {
                            if (pins[i].X == p.X && pins[i].Y == p.Y && pins[i].Z == p.Z) { duplicate = true; break; }
                        }
                        if (!duplicate) pins.Add(p);
                    }
                    foreach (var p in pins)
                    {
                        if ((p.Mask & (1 << 1)) != 0) builder.AddPinnedFace(1, p.X, p.Y, p.Z, p.R, p.G, p.B);
                        if ((p.Mask & (1 << 3)) != 0) builder.AddPinnedFace(3, p.X, p.Y, p.Z, p.R, p.G, p.B);
                        if ((p.Mask & (1 << 4)) != 0) builder.AddPinnedFace(4, p.X, p.Y, p.Z, p.R, p.G, p.B);
                        if ((p.Mask & (1 << 5)) != 0) builder.AddPinnedFace(5, p.X, p.Y, p.Z, p.R, p.G, p.B);
                        if ((p.Mask & (1 << 2)) != 0) builder.AddPinnedFace(2, p.X, p.Y, p.Z, p.R, p.G, p.B);
                        if ((p.Mask & (1 << 0)) != 0) builder.AddPinnedFace(0, p.X, p.Y, p.Z, p.R, p.G, p.B);
                    }
                }

                return builder.Faces > 0 ? builder.ToMeshData() : null;
            }
        }

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            if (!visible || meshRef == null) return;

            EnsureTextureId();
            if (textureId == 0) return;

            elapsedSec += deltaTime;

            IRenderAPI rpi = capi.Render;
            Vec3d camPos = capi.World.Player.Entity.CameraPos;

            rpi.GlToggleBlend(true, EnumBlendMode.Standard);
            rpi.GLEnableDepthTest();
            rpi.GLDepthMask(false);

            var modelMatrix = modelMat
                .Identity()
                .Translate(
                    (float)(originX - camPos.X),
                    (float)(originY - camPos.Y),
                    (float)(originZ - camPos.Z))
                .Values;

            if (hologramShader != null)
            {
                hologramShader.Use();
                hologramShader.UniformMatrix("projectionMatrix", rpi.CurrentProjectionMatrix);
                hologramShader.UniformMatrix("viewMatrix", rpi.CameraMatrixOriginf);
                hologramShader.UniformMatrix("modelMatrix", modelMatrix);
                hologramShader.Uniform("uChunkWorldPos",
                    new Vec3f((float)originX, (float)originY, (float)originZ));
                hologramShader.Uniform("uMinY", (float)originY);
                hologramShader.Uniform("uHeight", modelHeightBlocks);
                hologramShader.Uniform("uTime", elapsedSec);
                hologramShader.Uniform("uColorA", new Vec3f(0.30f, 0.85f, 1.00f));
                hologramShader.Uniform("uColorB", new Vec3f(0.75f, 0.30f, 1.00f));
                hologramShader.Uniform("uSpeedBlocksPerSec", 2.0f);

                rpi.BindTexture2d(textureId);
                rpi.RenderMesh(meshRef);
                hologramShader.Stop();
            }
            else
            {
                IStandardShaderProgram prog = rpi.PreparedStandardShader(
                    (int)camPos.X, (int)camPos.Y, (int)camPos.Z);
                prog.ExtraGlow = (int)(45f + 15f * (float)Math.Sin(elapsedSec * 4.0));
                prog.ModelMatrix = modelMatrix;
                prog.ViewMatrix = rpi.CameraMatrixOriginf;
                prog.ProjectionMatrix = rpi.CurrentProjectionMatrix;
                rpi.BindTexture2d(textureId);
                rpi.RenderMesh(meshRef);
                prog.Stop();
            }
            rpi.GLDepthMask(true);
        }

        public void Dispose()
        {
            meshRef?.Dispose();
            capi.Event.UnregisterRenderer(this, EnumRenderStage.AfterOIT);
        }
    }
}
