using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using SkiaSharp;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    internal sealed class GuideAnimation : GuiElement
    {
        private const int BuiltinWidth = 640, BuiltinHeight = 360;
        private readonly ICoreClientAPI capi;
        private Clip clip;
        private LoadedTexture texture;
        private long started;
        private string fallbackKey;

        internal static GuideAnimation Add(GuiComposer comp, ICoreClientAPI capi, ElementBounds bounds, string key,
            byte[] packageGif = null)
        {
            var clip = packageGif != null ? Clip.OpenPackage(packageGif) : null;
            bool packageClip = clip != null;
            clip ??= Clip.Open(capi.ModLoader.GetMod("chiselreborn")?.SourcePath, key);
            if (clip == null) return null;
            var element = new GuideAnimation(capi, bounds, clip);
            if (packageClip) element.fallbackKey = key;
            comp.AddInteractiveElement(element, "guideAnimation");
            return element;
        }

        private GuideAnimation(ICoreClientAPI capi, ElementBounds bounds, Clip clip) : base(capi, bounds)
        {
            this.capi = capi;
            this.clip = clip;
        }

        public override bool Focusable => false;
        public override void ComposeElements(Cairo.Context ctx, Cairo.ImageSurface surface) => Bounds.CalcWorldBounds();

        public override void RenderInteractiveElements(float deltaTime)
        {
            if (clip == null) return;
            if (texture == null)
            {
                texture = new LoadedTexture(capi, 0, clip.Width, clip.Height);
                started = Environment.TickCount64;
            }
            try
            {
                if (clip.Update(Environment.TickCount64 - started))
                {
                    capi.Render.LoadOrUpdateTextureFromBgra(clip.Pixels, true, 0, ref texture);
                    // The first upload generates mipmaps; frame updates only replace mip level 0.
                    capi.Render.GlGenerateTex2DMipmaps();
                }
            }
            catch (InvalidDataException)
            {
                Release();
                if (fallbackKey != null)
                {
                    string key = fallbackKey;
                    fallbackKey = null;
                    clip = Clip.Open(capi.ModLoader.GetMod("chiselreborn")?.SourcePath, key);
                }
                return;
            }
            bool hasOuter = Bounds.OuterWidth > 0 && Bounds.OuterHeight > 0;
            double bw = hasOuter ? Bounds.OuterWidth : Bounds.fixedWidth;
            double bh = hasOuter ? Bounds.OuterHeight : Bounds.fixedHeight;
            if (bw <= 0 || bh <= 0) return;
            double bx = hasOuter ? Bounds.renderX : Bounds.fixedX;
            double by = hasOuter ? Bounds.renderY : Bounds.fixedY;
            double scale = Math.Min(bw / clip.Width, bh / clip.Height);
            double w = clip.Width * scale, h = clip.Height * scale;
            double x = bx + (bw - w) * 0.5;
            double y = by + (bh - h) * 0.5;
            capi.Render.GlScissor((int)Math.Floor(x), (int)Math.Floor(capi.Render.FrameHeight - y - h),
                (int)Math.Ceiling(w), (int)Math.Ceiling(h));
            capi.Render.GlScissorFlag(true);
            capi.Render.Render2DTexturePremultipliedAlpha(texture.TextureId, (float)x,
                (float)y, (float)w, (float)h, 50f);
            capi.Render.GlScissorFlag(false);
        }

        private void Release()
        {
            clip?.Dispose();
            clip = null;
            texture?.Dispose();
            texture = null;
        }

        public override void Dispose()
        {
            Release();
            base.Dispose();
        }

        internal sealed class Clip : IDisposable
        {
            internal const int PackageMaxWidth = 320, PackageMaxHeight = 180, PackageMaxFrames = 32;
            internal const int PackageMaxBytes = 1024 * 1024;
            private readonly SKCodec codec;
            private readonly SKCodecFrameInfo[] frames;
            private readonly int duration;
            private int current = -1;
            internal readonly int Width, Height;
            internal readonly int[] Pixels;

            private Clip(SKCodec codec, int width, int height)
            {
                this.codec = codec;
                Width = width;
                Height = height;
                Pixels = GC.AllocateArray<int>(width * height, pinned: true);
                frames = codec.FrameInfo;
                foreach (var frame in frames) duration += Math.Max(10, frame.Duration);
            }

            internal static Clip Open(string source, string key)
            {
                if (string.IsNullOrEmpty(source) || key is not ("models" or "generators" or "import" or "pixelart" or "materials" or "voxstudio" or "voxai" or "generatorcreate")) return null;
                string path = $"assets/chiselreborn/guides/{key}.gif";
                try
                {
                    using var zip = Directory.Exists(source) ? null : ZipFile.OpenRead(source);
                    var entry = zip?.GetEntry(path);
                    if (zip != null && entry == null) return null;
                    using var stream = entry?.Open() ?? File.OpenRead(Path.Combine(source, path));
                    long size = entry?.Length ?? stream.Length;
                    if (size is <= 0 or > 4194304) return null;
                    // DeflateStream may return a short read even when the entry is complete.
                    var bytes = new byte[size];
                    stream.ReadExactly(bytes);
                    return FromBytes(bytes, BuiltinWidth, BuiltinHeight, 2, 120, exactSize: true);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
                return null;
            }

            internal static Clip OpenPackage(byte[] bytes)
            {
                if (bytes == null || bytes.Length == 0 || bytes.Length > PackageMaxBytes) return null;
                return FromBytes(bytes, PackageMaxWidth, PackageMaxHeight, 2, PackageMaxFrames, exactSize: false);
            }

            private static Clip FromBytes(byte[] bytes, int maxWidth, int maxHeight, int minFrames, int maxFrames,
                bool exactSize)
            {
                try
                {
                    using var data = SKData.CreateCopy(bytes);
                    var codec = SKCodec.Create(data);
                    if (codec == null) return null;
                    var info = codec.Info;
                    // Check dimensions before touching FrameInfo so untrusted GIFs cannot allocate unbounded state.
                    if (codec.EncodedFormat != SKEncodedImageFormat.Gif || info.Width <= 0 || info.Height <= 0 ||
                        info.Width > maxWidth || info.Height > maxHeight ||
                        (exactSize && (info.Width != maxWidth || info.Height != maxHeight)) ||
                        codec.FrameCount < minFrames || codec.FrameCount > maxFrames)
                    {
                        codec.Dispose();
                        return null;
                    }
                    return new Clip(codec, info.Width, info.Height);
                }
                catch (Exception) { return null; }
            }

            internal bool Update(long elapsedMs)
            {
                int time = (int)(elapsedMs % duration);
                int next = 0;
                while (time >= Math.Max(10, frames[next].Duration)) time -= Math.Max(10, frames[next++].Duration);
                if (next == current) return false;
                // Reuse the previous canvas for delta frames; Skia reconstructs skipped frames on a seek.
                int prior = next == current + 1 && frames[next].RequiredFrame >= 0 ? current : -1;
                var info = new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                var result = codec.GetPixels(info, Marshal.UnsafeAddrOfPinnedArrayElement(Pixels, 0), new SKCodecOptions(next, prior));
                if (result != SKCodecResult.Success) throw new InvalidDataException($"Guide frame {next}: {result}");
                current = next;
                return true;
            }

            public void Dispose() => codec.Dispose();
        }
    }
}
