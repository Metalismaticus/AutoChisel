using System;
using System.Collections.Generic;
using System.Numerics;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    /// <summary>
    /// Native GPU preview path: a custom shader and an offscreen framebuffer per
    /// preview thumbnail. CPU only prepares a face-culled mesh and a 8-corner fit;
    /// pixels are rasterized on the GPU and updated at most once per frame.
    /// </summary>
    public static class GpuModelPreview
    {
        public const string ShaderKey = "autochisel-preview";

        public const string VertexCode = @"
#version 330 core
layout(location = 0) in vec3 vertexPositionIn;
layout(location = 1) in vec2 uvIn;
layout(location = 2) in vec4 colorIn;

uniform mat4 projectionMatrix;
uniform mat4 modelMatrix;

out vec4 color;
out vec3 localPos;

void main()
{
    color = colorIn;
    localPos = vertexPositionIn;
    gl_Position = projectionMatrix * modelMatrix * vec4(vertexPositionIn, 1.0);
}
";

        public const string FragmentCode = @"
#version 330 core
in vec4 color;
in vec3 localPos;
out vec4 fragColor;

void main()
{
    vec3 dx = dFdx(localPos);
    vec3 dy = dFdy(localPos);
    vec3 normal = normalize(cross(dx, dy));
    float brightness;
    if (abs(normal.y) > 0.5)
        brightness = normal.y > 0.0 ? 1.25 : 0.75;
    else if (abs(normal.x) > abs(normal.z))
        brightness = 0.90;
    else
        brightness = 1.05;
    fragColor = vec4(color.rgb * brightness, 1.0);
}
";

        private static IShaderProgram shader;
        private static bool shaderAttempted;
        private static PreviewFrameRenderer renderer;
        private static readonly List<GpuPreviewTexture> dirty = new List<GpuPreviewTexture>();
        private static readonly HashSet<GpuPreviewTexture> live = new HashSet<GpuPreviewTexture>();
        private static readonly object queueLock = new object();
        private static volatile bool renderFailed;

        internal static bool NeedsCpuFallback(LoadedTexture texture)
            => texture is GpuPreviewTexture gpu && gpu.RenderFailed;

        internal static void MarkRenderFailed(GpuPreviewTexture tex)
        {
            renderFailed = true;
            lock (queueLock)
            {
                foreach (var liveTex in live) liveTex?.MarkRenderFailed();
            }
            tex?.MarkRenderFailed();
        }

        public static bool GpuAvailable => shader != null && renderer != null;
        public static bool LastAttemptUsedGpu { get; private set; }

        public static IShaderProgram RegisterShader(ICoreClientAPI capi)
        {
            shaderAttempted = true;
            try
            {
                var program = capi.Shader.NewShaderProgram();
                program.VertexShader = capi.Shader.NewShader(EnumShaderType.VertexShader);
                program.FragmentShader = capi.Shader.NewShader(EnumShaderType.FragmentShader);
                program.VertexShader.Code = VertexCode;
                program.FragmentShader.Code = FragmentCode;
                capi.Shader.RegisterMemoryShaderProgram(ShaderKey, program);
                if (!program.Compile())
                {
                    capi.Logger?.Warning("[AutoChisel] Preview shader failed to compile; CPU preview fallback is used");
                    shader = null;
                    return null;
                }
                shader = program;
                return program;
            }
            catch (Exception e)
            {
                capi.Logger?.Warning("[AutoChisel] Preview shader registration failed: " + e.Message);
                shader = null;
                return null;
            }
        }

        private static bool EnsureShader(ICoreClientAPI capi)
        {
            if (shader != null) return true;
            if (shaderAttempted) return false;
            return RegisterShader(capi) != null;
        }

        private static void EnsureRenderer(ICoreClientAPI capi)
        {
            if (renderer != null) return;
            renderer = new PreviewFrameRenderer(capi);
            capi.Event.RegisterRenderer(renderer, EnumRenderStage.Opaque);
        }

        internal static void Enqueue(GpuPreviewTexture tex)
        {
            lock (queueLock)
            {
                if (!dirty.Contains(tex)) dirty.Add(tex);
            }
        }

        internal static void Track(GpuPreviewTexture tex)
        {
            lock (queueLock) live.Add(tex);
        }

        internal static void Remove(GpuPreviewTexture tex)
        {
            lock (queueLock) { dirty.Remove(tex); live.Remove(tex); }
        }

        internal static List<GpuPreviewTexture> SnapshotQueue()
        {
            lock (queueLock)
            {
                if (dirty.Count == 0) return null;
                var copy = new List<GpuPreviewTexture>(dirty);
                dirty.Clear();
                return copy;
            }
        }

        internal static void Requeue(GpuPreviewTexture tex)
        {
            lock (queueLock) if (!dirty.Contains(tex)) dirty.Add(tex);
        }

        public static void Dispose(ICoreClientAPI capi)
        {
            try { capi?.Event.UnregisterRenderer(renderer, EnumRenderStage.Opaque); } catch { }
            renderer = null;
            List<GpuPreviewTexture> toDispose;
            lock (queueLock)
            {
                dirty.Clear();
                toDispose = new List<GpuPreviewTexture>(live);
            }
            foreach (var tex in toDispose)
            {
                try { tex.Dispose(); } catch { }
            }
            lock (queueLock) { dirty.Clear(); live.Clear(); }
            try { shader?.Dispose(); } catch { }
            shader = null;
            shaderAttempted = false;
            renderFailed = false;
            LastAttemptUsedGpu = false;
        }

        internal static bool TryCreate(ICoreClientAPI capi, VoxelsStorage storage, int texSize,
            double yaw, double pitch, byte[][] paletteOverride, bool frontView, out LoadedTexture result)
        {
            result = null;
            LastAttemptUsedGpu = false;
            if (capi == null || capi.Render == null || capi.Gui == null) return false;
            if (renderFailed) return false;
            if (!EnsureShader(capi)) return false;

            FrameBufferRef fbo = null;
            MeshRef meshRef = null;
            try
            {
                var cache = ModelPreview.GetSurfaceInternal(storage);
                if (cache.Count == 0) return false;

                var builder = new PreviewMeshBuilder(capi);
                builder.Build(cache, storage.Palette, paletteOverride, frontView);
                if (builder.Faces == 0) return false;

                int size = Math.Max(16, texSize);
                var attrs = new FramebufferAttrs("autochisel-preview-fbo", size, size)
                {
                    Attachments = new[]
                    {
                        new FramebufferAttrsAttachment
                        {
                            AttachmentType = EnumFramebufferAttachment.ColorAttachment0,
                            Texture = new RawTexture
                            {
                                Width = size, Height = size, TextureId = 0,
                                PixelInternalFormat = EnumTextureInternalFormat.Rgba8,
                                PixelFormat = EnumTexturePixelFormat.Rgba,
                                MinFilter = EnumTextureFilter.Linear,
                                MagFilter = EnumTextureFilter.Linear,
                                WrapS = EnumTextureWrap.ClampToEdge,
                                WrapT = EnumTextureWrap.ClampToEdge
                            }
                        },
                        new FramebufferAttrsAttachment
                        {
                            AttachmentType = EnumFramebufferAttachment.DepthAttachment,
                            Texture = new RawTexture
                            {
                                Width = size, Height = size, TextureId = 0,
                                PixelInternalFormat = EnumTextureInternalFormat.DepthComponent32,
                                PixelFormat = EnumTexturePixelFormat.DepthComponent,
                                MinFilter = EnumTextureFilter.Nearest,
                                MagFilter = EnumTextureFilter.Nearest,
                                WrapS = EnumTextureWrap.ClampToEdge,
                                WrapT = EnumTextureWrap.ClampToEdge
                            }
                        }
                    }
                };

                fbo = capi.Render.CreateFrameBuffer(attrs);
                if (fbo == null || fbo.ColorTextureIds == null || fbo.ColorTextureIds.Length == 0)
                {
                    DisposePartial(capi, ref fbo, ref meshRef);
                    return false;
                }

                MeshData meshData = builder.ToMeshData();
                meshRef = capi.Render.UploadMesh(meshData);
                if (meshRef == null)
                {
                    DisposePartial(capi, ref fbo, ref meshRef);
                    return false;
                }

                EnsureRenderer(capi);
                var tex = new GpuPreviewTexture(capi, fbo, meshRef, builder, size, yaw, pitch, frontView);
                result = tex;
                LastAttemptUsedGpu = true;
                Enqueue(tex);
                fbo = null;
                meshRef = null;
                return true;
            }
            catch (Exception e)
            {
                DisposePartial(capi, ref fbo, ref meshRef);
                LastAttemptUsedGpu = false;
                renderFailed = true;
                capi.Logger?.Warning("[AutoChisel] GPU preview unavailable, using CPU fallback: " + e.Message);
                result = null;
                return false;
            }
        }

        private static void DisposePartial(ICoreClientAPI capi, ref FrameBufferRef fbo, ref MeshRef meshRef)
        {
            try { meshRef?.Dispose(); } catch { }
            meshRef = null;
            try
            {
                if (fbo != null)
                {
                    capi.Render.DestroyFrameBuffer(fbo);
                    DeleteAttachmentTextures(capi, fbo);
                }
            }
            catch { }
            fbo = null;
        }

        internal static void DeleteAttachmentTextures(ICoreClientAPI capi, FrameBufferRef fbo)
        {
            if (fbo == null) return;
            try
            {
                if (fbo.ColorTextureIds != null)
                    for (int i = 0; i < fbo.ColorTextureIds.Length; i++)
                        if (fbo.ColorTextureIds[i] != 0) capi.Render.GLDeleteTexture(fbo.ColorTextureIds[i]);
                if (fbo.DepthTextureId != 0) capi.Render.GLDeleteTexture(fbo.DepthTextureId);
            }
            catch { }
        }

        internal sealed class PreviewFrameRenderer : IRenderer
        {
            private readonly ICoreClientAPI capi;
            public double RenderOrder => 0.45;
            public int RenderRange => 0;

            public PreviewFrameRenderer(ICoreClientAPI capi) { this.capi = capi; }

            public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
            {
                var pending = SnapshotQueue();
                if (pending == null || pending.Count == 0) return;
                for (int i = 0; i < pending.Count; i++)
                {
                    var tex = pending[i];
                    if (tex == null || tex.Disposed || tex.RenderFailed) continue;
                    try { tex.Render(capi, shader); }
                    catch (Exception e)
                    {
                        MarkRenderFailed(tex);
                        try { tex.Dispose(); } catch { }
                        capi.Logger?.Warning("[AutoChisel] GPU preview render failed: " + e.Message);
                    }
                }
            }

            public void Dispose() { }
        }
    }

    public sealed class GpuPreviewTexture : LoadedTexture
    {
        private readonly FrameBufferRef fbo;
        private readonly MeshRef meshRef;
        private readonly ICoreClientAPI texApi;
        private readonly int size;
        private readonly float[] center = new float[3];
        private readonly float[] extents = new float[3];
        private double yaw;
        private double pitch;
        private readonly bool frontView;
        private float[] modelMat;
        private float[] projMat;
        public int FaceCount { get; }
        public string Backend => "GPU";
        private volatile bool renderFailed;
        public bool RenderFailed => renderFailed;
        internal void MarkRenderFailed() { renderFailed = true; }

        internal GpuPreviewTexture(ICoreClientAPI capi, FrameBufferRef fbo, MeshRef meshRef,
            PreviewMeshBuilder builder, int size, double yaw, double pitch, bool frontView)
            : base(capi, fbo.ColorTextureIds[0], size, size)
        {
            this.texApi = capi;
            this.fbo = fbo;
            this.meshRef = meshRef;
            this.size = size;
            this.yaw = yaw;
            this.pitch = pitch;
            this.frontView = frontView;
            builder.Center.CopyTo(center, 0);
            builder.Extents.CopyTo(extents, 0);
            FaceCount = builder.Faces;
            UpdateMatrices();
            GpuModelPreview.Track(this);
        }

        public void SetView(double newYaw, double newPitch)
        {
            if (Math.Abs(yaw - newYaw) < 1e-5 && Math.Abs(pitch - newPitch) < 1e-5) return;
            yaw = newYaw;
            pitch = newPitch;
            UpdateMatrices();
            GpuModelPreview.Enqueue(this);
        }

        private void UpdateMatrices()
        {
            ComputeMatrices(center, extents, yaw, pitch, frontView, out modelMat, out projMat);
        }

        internal static void ComputeMatrices(float[] center, float[] extents, double yaw, double pitch,
            bool frontView, out float[] modelMat, out float[] projMat)
        {
            // Shared projection with the CPU preview and the stage backdrop.
            // Front view ignores yaw/pitch for both rotation and framing.
            double cx = center[0], cyv = center[1], cz = center[2];
            var projection = SceneProjection.Create(cx, cyv, cz,
                extents[0], extents[1], extents[2], yaw, pitch, frontView);
            double fit = projection.Fit;
            double depthScale = projection.DepthScale;

            // CPU preview rotates around the voxel-mesh center: Rx(pitch)*Ry(-yaw)*(v-center).
            // Matrixf post-multiplies, so rotate first and translate the centered point last.
            var m = new Matrixf().Identity();
            if (!frontView)
            {
                m.RotateX((float)pitch);
                m.RotateY((float)-yaw);
            }
            m.Translate((float)-cx, (float)-cyv, (float)-cz);
            modelMat = (float[])m.Values.Clone();

            // FBO textures are drawn with v=0 at the top, so flip Y here to land upright on screen.
            // Positive depth keeps smaller CPU Z nearer (GL_LESS); flipped Y keeps dFdx x dFdy outward.
            var p = new float[16];
            p[0] = (float)fit;
            p[5] = (float)-fit;
            p[10] = (float)depthScale;
            p[15] = 1f;
            projMat = p;
        }

        internal void Render(ICoreClientAPI api, IShaderProgram program)
        {
            if (Disposed || RenderFailed || program == null || meshRef == null) return;
            IRenderAPI rpi = texApi.Render;
            FrameBufferRef prev = rpi.CurrentFrameBuffer;
            int prevW = rpi.FrameWidth;
            int prevH = rpi.FrameHeight;
            bool shaderStarted = false;
            try
            {
                rpi.CurrentFrameBuffer = fbo;
                rpi.GlViewport(0, 0, size, size);
                rpi.ClearFrameBuffer(fbo, new float[] { 0f, 0f, 0f, 0f }, true, true);
                rpi.GlDisableCullFace();
                rpi.GLEnableDepthTest();
                rpi.GLDepthMask(true);
                rpi.GlToggleBlend(false);
                rpi.BindTexture2d(0);

                program.Use();
                shaderStarted = true;
                program.UniformMatrix("projectionMatrix", projMat);
                program.UniformMatrix("modelMatrix", modelMat);
                rpi.RenderMesh(meshRef);
            }
            finally
            {
                try { if (shaderStarted) program.Stop(); } catch { }
                try
                {
                    rpi.CurrentFrameBuffer = prev;
                    rpi.GlViewport(0, 0, Math.Max(1, prevW), Math.Max(1, prevH));
                    rpi.GlEnableCullFace();
                    rpi.GLEnableDepthTest();
                    rpi.GLDepthMask(true);
                    rpi.GlToggleBlend(true);
                    rpi.BindTexture2d(0);
                }
                catch { }
            }
        }

        public override void Dispose()
        {
            if (disposed) return;
            GpuModelPreview.Remove(this);
            try { meshRef?.Dispose(); } catch { }
            try { if (fbo != null && !fbo.Disposed) texApi.Render.DestroyFrameBuffer(fbo); } catch { }
            try
            {
                if (fbo != null && fbo.DepthTextureId != 0)
                {
                    texApi.Render.GLDeleteTexture(fbo.DepthTextureId);
                    fbo.DepthTextureId = 0;
                }
            }
            catch { }
            base.Dispose();
        }
    }

    /// <summary>CPU-side face builder shared by the GPU preview textures.</summary>
    internal sealed class PreviewMeshBuilder
    {
        private static readonly float[] FaceCorners =
        {
            0,0,0, 0,1,0, 1,1,0, 1,0,0, // z-
            1,0,0, 1,1,0, 1,1,1, 1,0,1, // x+
            1,0,1, 1,1,1, 0,1,1, 0,0,1, // z+
            0,0,1, 0,1,1, 0,1,0, 0,0,0, // x-
            1,1,1, 1,1,0, 0,1,0, 0,1,1, // y+
            0,0,1, 0,0,0, 1,0,0, 1,0,1  // y-
        };
        private static readonly int[] QuadIndices = { 0, 1, 2, 0, 2, 3 };
        private readonly ICoreClientAPI capi;
        private float[] xyz = new float[1024 * 4 * 3];
        private byte[] rgba = new byte[1024 * 4 * 4];
        private float[] uv = new float[1024 * 4 * 2];
        private int[] indices = new int[1024 * 6];
        private int capacity = 1024;
        public int Faces;
        public readonly float[] Center = new float[3];
        public readonly float[] Extents = new float[3];

        public PreviewMeshBuilder(ICoreClientAPI capi) { this.capi = capi; }

        public void Build(ModelPreview.SurfaceCache cache, byte[][] palette, byte[][] paletteOverride, bool frontView)
        {
            Faces = 0;
            Center[0] = (cache.MinX + cache.MaxX + 1) * 0.5f;
            Center[1] = (cache.MinY + cache.MaxY + 1) * 0.5f;
            Center[2] = (cache.MinZ + cache.MaxZ + 1) * 0.5f;
            Extents[0] = (cache.MaxX - cache.MinX + 1) * 0.5f;
            Extents[1] = (cache.MaxY - cache.MinY + 1) * 0.5f;
            Extents[2] = (cache.MaxZ - cache.MinZ + 1) * 0.5f;
            void ResolveColor(byte colorIndex, out byte r, out byte g, out byte b)
            {
                byte[] entry = null;
                if (paletteOverride != null && colorIndex < paletteOverride.Length)
                    entry = paletteOverride[colorIndex];
                if (entry == null && palette != null && colorIndex < palette.Length)
                    entry = palette[colorIndex];
                r = 153; g = 153; b = 153;
                if (entry != null && entry.Length >= 3) { r = entry[0]; g = entry[1]; b = entry[2]; }
            }

            if (cache.Quads != null && cache.Quads.Length > 0)
            {
                var quads = cache.Quads;
                EnsureCapacity(quads.Length);
                for (int i = 0; i < quads.Length; i++)
                {
                    var q = quads[i];
                    ResolveColor(q.ColorIndex, out byte r, out byte g, out byte b);
                    AddFace(q.Face, q.X, q.Y, q.Z, q.SizeX, q.SizeY, q.SizeZ, r, g, b);
                }
                return;
            }

            var voxels = cache.Voxels;
            int count = cache.Count;
            int totalFaces = 0;
            for (int i = 0; i < count; i++) totalFaces += BitOperations.PopCount(voxels[i].Faces);
            EnsureCapacity(totalFaces);
            for (int i = 0; i < count; i++)
            {
                var v = voxels[i];
                ResolveColor(v.ColorIndex, out byte r, out byte g, out byte b);
                int mask = v.Faces;
                if ((mask & 1) != 0) AddFace(1, v.X, v.Y, v.Z, 1, 1, 1, r, g, b);
                if ((mask & 2) != 0) AddFace(3, v.X, v.Y, v.Z, 1, 1, 1, r, g, b);
                if ((mask & 4) != 0) AddFace(4, v.X, v.Y, v.Z, 1, 1, 1, r, g, b);
                if ((mask & 8) != 0) AddFace(5, v.X, v.Y, v.Z, 1, 1, 1, r, g, b);
                if ((mask & 16) != 0) AddFace(2, v.X, v.Y, v.Z, 1, 1, 1, r, g, b);
                if ((mask & 32) != 0) AddFace(0, v.X, v.Y, v.Z, 1, 1, 1, r, g, b);
            }
        }

        private void AddFace(int face, int x, int y, int z, int sx, int sy, int sz,
            byte r, byte g, byte b)
        {
            if (Faces == capacity) Grow();
            int fi = Faces++;
            int vBase = fi * 4;
            int cBase = face * 12;
            int xyzOff = vBase * 3;
            int rgbaOff = vBase * 4;
            int uvOff = vBase * 2;
            for (int k = 0; k < 4; k++)
            {
                int ci = cBase + k * 3;
                xyz[xyzOff + k * 3 + 0] = x + FaceCorners[ci + 0] * sx;
                xyz[xyzOff + k * 3 + 1] = y + FaceCorners[ci + 1] * sy;
                xyz[xyzOff + k * 3 + 2] = z + FaceCorners[ci + 2] * sz;
                int ro = rgbaOff + k * 4;
                rgba[ro] = r; rgba[ro + 1] = g; rgba[ro + 2] = b; rgba[ro + 3] = 255;
                uv[uvOff + k * 2] = 0;
                uv[uvOff + k * 2 + 1] = 0;
            }
            int io = fi * 6;
            for (int k = 0; k < 6; k++) indices[io + k] = vBase + QuadIndices[k];
        }

        private void EnsureCapacity(int faces)
        {
            if (faces <= capacity) return;
            capacity = faces;
            xyz = new float[capacity * 4 * 3];
            rgba = new byte[capacity * 4 * 4];
            uv = new float[capacity * 4 * 2];
            indices = new int[capacity * 6];
        }

        private void Grow()
        {
            capacity = Math.Max(1024, capacity * 2);
            Array.Resize(ref xyz, capacity * 4 * 3);
            Array.Resize(ref rgba, capacity * 4 * 4);
            Array.Resize(ref uv, capacity * 4 * 2);
            Array.Resize(ref indices, capacity * 6);
        }

        public MeshData ToMeshData()
        {
            int verts = Faces * 4;
            int idx = Faces * 6;
            Array.Resize(ref xyz, verts * 3);
            Array.Resize(ref rgba, verts * 4);
            Array.Resize(ref uv, verts * 2);
            Array.Resize(ref indices, idx);
            capacity = Faces;
            var mesh = new MeshData(verts, idx).WithColorMaps().WithRenderpasses().WithXyzFaces();
            mesh.xyz = xyz;
            mesh.Rgba = rgba;
            mesh.Uv = uv;
            mesh.Indices = indices;
            mesh.VerticesCount = verts;
            mesh.IndicesCount = idx;
            return mesh;
        }
    }
}
