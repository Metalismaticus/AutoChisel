using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Path = System.IO.Path;
using System.Runtime.InteropServices;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace AutomaticChiselling
{
    /// <summary>
    /// Loads the bundled Golos Text faces (Regular / SemiBold / Bold) from the mod
    /// package (folder or ZIP) into a private temp folder and registers them as
    /// process-private GDI fonts. Windows system fonts, registry and the rest of the
    /// game are untouched. If anything fails, callers keep the old Arial / monospace
    /// fallback names.
    /// </summary>
    public static class UiFonts
    {
        public const string Family = "Golos Text";
        public const string SemiBoldFamily = "Golos Text SemiBold";
        public const string ModId = "chiselreborn";

        private const string FallbackFamily = "Arial";
        private const string FallbackMonoFamily = "monospace";

        // Mod assets are not a Vintage Story AssetCategory (fonts is ignored by the
        // real AssetManager), so they are read from the mod's own folder or ZIP.
        private static readonly string[] FontAssets =
        {
            "assets/chiselreborn/fonts/GolosText-Regular.ttf",
            "assets/chiselreborn/fonts/GolosText-SemiBold.ttf",
            "assets/chiselreborn/fonts/GolosText-Bold.ttf"
        };

        private const uint PrivateFontFlag = 0x10;
        private const int MaxFontBytes = 4 * 1024 * 1024;

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int AddFontResourceExW(string file, uint flags, IntPtr reserved);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool RemoveFontResourceExW(string file, uint flags, IntPtr reserved);

        private static readonly object Gate = new object();
        private static readonly List<string> registeredPaths = new List<string>();
        private static string tempDir;
        private static volatile bool ready;

        /// <summary>True when all bundled faces are registered for this process.</summary>
        public static bool IsReady => ready;

        /// <summary>Registers the bundled faces from the running mod's folder or ZIP.</summary>
        public static bool Install(ICoreClientAPI capi)
        {
            if (capi == null) return false;
            Mod mod = null;
            try
            {
                mod = capi.ModLoader?.GetMod(ModId);
            }
            catch
            {
                return false;
            }
            if (mod == null || string.IsNullOrEmpty(mod.SourcePath)) return false;
            bool isZip = mod.SourceType == EnumModSourceType.ZIP ||
                (File.Exists(mod.SourcePath) && mod.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
            return Install(mod.SourcePath, isZip);
        }

        internal static bool Install(string sourcePath, bool isZip)
        {
            lock (Gate)
            {
                if (ready) return true;
                if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(sourcePath)) return false;

                string dir = null;
                var added = new List<string>();
                try
                {
                    dir = Directory.CreateTempSubdirectory("autochisel-fonts-").FullName;
                    foreach (string relativePath in FontAssets)
                    {
                        byte[] bytes = ReadAsset(sourcePath, isZip, relativePath);
                        if (!LooksLikeFont(bytes))
                        {
                            Cleanup(dir, added);
                            return false;
                        }
                        string path = Path.Combine(dir, Path.GetFileName(relativePath));
                        File.WriteAllBytes(path, bytes);
                        if (AddFontResourceExW(path, PrivateFontFlag, IntPtr.Zero) == 0)
                        {
                            Cleanup(dir, added);
                            return false;
                        }
                        added.Add(path);
                    }
                    tempDir = dir;
                    registeredPaths.Clear();
                    registeredPaths.AddRange(added);
                    ready = true;
                    return true;
                }
                catch
                {
                    Cleanup(dir, added);
                    return false;
                }
            }
        }

        /// <summary>Removes only the faces and temp folder registered by Install.</summary>
        public static void Uninstall()
        {
            lock (Gate)
            {
                ready = false;
                if (tempDir == null && registeredPaths.Count == 0) return;
                Cleanup(tempDir, registeredPaths);
                registeredPaths.Clear();
                tempDir = null;
            }
        }

        /// <summary>Arial-styled text sites: Golos Text when ready, Arial otherwise.</summary>
        public static void Select(Context ctx, FontWeight weight = FontWeight.Normal,
            FontSlant slant = FontSlant.Normal)
        {
            Select(ctx, false, weight, slant);
        }

        /// <summary>Monospace-styled text sites: Golos Text when ready, monospace otherwise.</summary>
        public static void SelectMono(Context ctx, FontWeight weight = FontWeight.Normal)
        {
            Select(ctx, true, weight, FontSlant.Normal);
        }

        /// <summary>Callers that used to choose between Arial and monospace.</summary>
        public static void Select(Context ctx, bool mono, FontWeight weight = FontWeight.Normal,
            FontSlant slant = FontSlant.Normal)
        {
            if (ctx == null) return;
            if (ready)
                ctx.SelectFontFace(Family, slant, weight);
            else
                ctx.SelectFontFace(mono ? FallbackMonoFamily : FallbackFamily, slant, weight);
        }

        /// <summary>SemiBold face for callers that need the middle weight.</summary>
        public static void SelectSemiBold(Context ctx)
        {
            if (ctx == null) return;
            if (ready) ctx.SelectFontFace(SemiBoldFamily, FontSlant.Normal, FontWeight.Normal);
            else ctx.SelectFontFace(FallbackFamily, FontSlant.Normal, FontWeight.Bold);
        }

        /// <summary>Points an existing CairoFont (incl. CairoFont helper defaults) at Golos Text.</summary>
        public static CairoFont Apply(CairoFont font)
        {
            if (font != null && ready) font.Fontname = Family;
            return font;
        }

        public static CairoFont ApplySemiBold(CairoFont font)
        {
            if (font != null && ready)
            {
                font.Fontname = SemiBoldFamily;
                font.FontWeight = FontWeight.Normal;
            }
            return font;
        }

        private static byte[] ReadAsset(string sourcePath, bool isZip, string relativePath)
        {
            if (isZip)
            {
                using var zip = ZipFile.OpenRead(sourcePath);
                var entry = zip.GetEntry(relativePath);
                if (entry == null || entry.Length <= 0 || entry.Length > MaxFontBytes) return null;
                using var stream = entry.Open();
                using var buffer = new MemoryStream((int)entry.Length);
                byte[] chunk = new byte[8192];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (buffer.Length + read > MaxFontBytes) return null;
                    buffer.Write(chunk, 0, read);
                }
                return buffer.ToArray();
            }

            string root = Path.GetFullPath(sourcePath);
            if (!Directory.Exists(root)) return null;
            string full = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            string prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? root : root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
            var info = new FileInfo(full);
            if (info.Length <= 0 || info.Length > MaxFontBytes) return null;
            return File.ReadAllBytes(full);
        }

        private static bool LooksLikeFont(byte[] data)
        {
            if (data == null || data.Length <= 12) return false;
            return (data[0] == 0x00 && data[1] == 0x01 && data[2] == 0x00 && data[3] == 0x00) ||
                   (data[0] == (byte)'t' && data[1] == (byte)'r' && data[2] == (byte)'u' && data[3] == (byte)'e') ||
                   (data[0] == (byte)'O' && data[1] == (byte)'T' && data[2] == (byte)'T' && data[3] == (byte)'O');
        }

        private static void Cleanup(string dir, List<string> paths)
        {
            foreach (string path in paths)
            {
                try { RemoveFontResourceExW(path, PrivateFontFlag, IntPtr.Zero); }
                catch { /* process-private registration is dropped on exit anyway */ }
            }
            if (string.IsNullOrEmpty(dir)) return;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch { /* leftover temp folder is harmless */ }
        }
    }
}
