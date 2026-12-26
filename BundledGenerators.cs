using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    /// <summary>
    /// Installs the bundled generator packages into autochisel/scripts/ once.
    /// Packages are read from embedded assembly resources compiled from
    /// assets/chiselreborn/generators, never from mod assets (which other mods can override).
    /// Existing user files are never overwritten and later deletion is respected.
    /// </summary>
    internal static class BundledGenerators
    {
        internal const string BundleVersion = "r15";
        internal const string ResourcePrefix = "AutoChisel.BundledGenerators.";
        internal const string MarkerFileName = "bundled-generators-r15.installed";

        internal sealed class Entry
        {
            public string FileName;
            public string Sha256;
            public string[] GeneratorTypes;
        }

        internal static readonly Entry[] Entries =
        {
            new Entry { FileName = "Arch.zip", Sha256 = "05D0210E00CE66DED7B99AF42F9E93F63997A4DE511C5BE5035C37D9CB59DBE1", GeneratorTypes = new[] { "ArchGenerator" } },
            new Entry { FileName = "Column.zip", Sha256 = "4642642C3262C6881A7579C946267C1A1E0354D261822948ED176D0A7E4CBDB9", GeneratorTypes = new[] { "Column" } },
            new Entry { FileName = "Cone.zip", Sha256 = "5424B7359B1699689F91970ACC939BC18D3BD4B89708B015CF92DF5AE7DF4967", GeneratorTypes = new[] { "ConeGenerator" } },
            new Entry { FileName = "Cube.zip", Sha256 = "218B1B5416757952B225A97B7DB8EA76B93A1D6D81F0D9230A13ECAEB2CAAA50", GeneratorTypes = new[] { "CubeGenerator" } },
            new Entry { FileName = "Cylinder.zip", Sha256 = "DCECD9A1AD09D4F5EBFD22E7C1417BF4AC7E31970C0A577D11E8BA8D4DA0A8F0", GeneratorTypes = new[] { "CylinderGenerator" } },
            new Entry { FileName = "Dome.zip", Sha256 = "6A85F2086146839C93D168B499EC78E22233B898487B172A54F3398FD2EE389E", GeneratorTypes = new[] { "DomeGenerator" } },
            new Entry { FileName = "QRGenerator.zip", Sha256 = "253206CB0D2A0634E8BBA1F9B2EE1177B84AF2748E905BB31FF05C932A635077", GeneratorTypes = new[] { "QRGenerator" } },
            new Entry { FileName = "Roof.zip", Sha256 = "D47BE02C941C4684C93B6CF32E23B33018CB0102F4D344C7DC282A976B720983", GeneratorTypes = new[] { "RoofGenerator" } },
            new Entry { FileName = "Sphere.zip", Sha256 = "7430221DD1BED77B5BB653CA9AFD248D00D21CDD5C44A7A8562AB14315682AD5", GeneratorTypes = new[] { "SphereGenerator" } },
            new Entry { FileName = "TextGenerator.zip", Sha256 = "3E57ABF1354B997C61456D18082A6CDAAEDF0CD5D4754F2112C5BCE0CF580E5F", GeneratorTypes = new[] { "TextGenerator" } },
            new Entry { FileName = "Tunnel.zip", Sha256 = "6001B1532059615BED6428309DD53B1B8A784C210B1E84F4E653121799B99F68", GeneratorTypes = new[] { "TunnelGenerator" } },
            new Entry { FileName = "Wall.zip", Sha256 = "9DC25EE4C5F8EA49BE8C765E5F4D882A59F565DC703842D902EDAAC3C9E26DEC", GeneratorTypes = new[] { "WallGenerator" } }
        };

        private static readonly Regex TypeDeclRegex =
            new Regex(@"\b(?:class|struct|record|interface)\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);

        public static void EnsureInstalled(ICoreClientAPI capi)
        {
            try
            {
                EnsureInstalled(capi, ModPaths.Root, ModPaths.Scripts, Assembly.GetExecutingAssembly());
            }
            catch (Exception e)
            {
                try { capi?.Logger?.Warning($"[AutoChisel] Bundled generators install failed: {e.Message}"); }
                catch { }
            }
        }

        internal static bool EnsureInstalled(ICoreClientAPI capi, string root, string scripts, Assembly assembly)
        {
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(scripts) || assembly == null) return false;
            string marker = Path.Combine(root, MarkerFileName);
            if (File.Exists(marker)) return false;

            Directory.CreateDirectory(root);
            Directory.CreateDirectory(scripts);

            var report = new List<string>();
            int installed = 0, skipped = 0, failed = 0;
            foreach (var entry in Entries)
            {
                string conflict = FindConflict(scripts, entry);
                if (conflict != null)
                {
                    skipped++;
                    report.Add("skipped " + entry.FileName + ": " + conflict);
                    continue;
                }
                if (!TryReadResource(assembly, entry, out byte[] bytes, out string readError))
                {
                    failed++;
                    report.Add("failed " + entry.FileName + ": " + readError);
                    Warn(capi, $"[AutoChisel] Bundled generator '{entry.FileName}' was not installed: {readError}");
                    continue;
                }
                if (!string.Equals(HashBytes(bytes), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    failed++;
                    report.Add("failed " + entry.FileName + ": hash mismatch");
                    Warn(capi, $"[AutoChisel] Bundled generator '{entry.FileName}' was not installed: hash mismatch");
                    continue;
                }
                if (!TryWriteNew(scripts, entry.FileName, bytes, out string writeError))
                {
                    failed++;
                    report.Add("failed " + entry.FileName + ": " + writeError);
                    Warn(capi, $"[AutoChisel] Bundled generator '{entry.FileName}' was not installed: {writeError}");
                    continue;
                }
                installed++;
                report.Add("installed " + entry.FileName + " " + entry.Sha256);
            }

            if (installed > 0)
            {
                try
                {
                    capi?.Logger?.Notification(
                        $"[AutoChisel] Installed bundled generators {BundleVersion}: {installed} added, {skipped} skipped.");
                }
                catch { }
            }
            if (failed > 0) return false;

            try
            {
                string temp = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllLines(temp, new[] { "bundle " + BundleVersion }.Concat(report));
                File.Move(temp, marker, overwrite: true);
            }
            catch (Exception e)
            {
                Warn(capi, $"[AutoChisel] Could not record bundled generator install: {e.Message}");
                return false;
            }
            return true;
        }

        private static void Warn(ICoreClientAPI capi, string message)
        {
            try { capi?.Logger?.Warning(message); }
            catch { }
        }

        private static string HashBytes(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(bytes));
        }

        private static bool TryReadResource(Assembly assembly, Entry entry, out byte[] bytes, out string error)
        {
            bytes = null;
            error = null;
            string name = ResourcePrefix + entry.FileName;
            using Stream stream = assembly.GetManifestResourceStream(name);
            if (stream == null)
            {
                error = "missing resource " + name;
                return false;
            }
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (ms.Length + read > ScriptLoader.MaxPackageFileBytes)
                {
                    error = "resource is too large";
                    return false;
                }
                ms.Write(buffer, 0, read);
            }
            bytes = ms.ToArray();
            return true;
        }

        private static bool TryWriteNew(string scripts, string fileName, byte[] bytes, out string error)
        {
            error = null;
            string dest = Path.Combine(scripts, fileName);
            string temp = Path.Combine(scripts, "." + fileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, dest, overwrite: false);
                return true;
            }
            catch (IOException e)
            {
                error = e.Message;
                return false;
            }
            catch (UnauthorizedAccessException e)
            {
                error = e.Message;
                return false;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        private static string FindConflict(string scripts, Entry entry)
        {
            string stem = Path.GetFileNameWithoutExtension(entry.FileName);
            foreach (string file in Directory.GetFiles(scripts))
            {
                string name = Path.GetFileName(file);
                if (string.Equals(name, entry.FileName, StringComparison.OrdinalIgnoreCase))
                    return "destination already exists";
                string ext = Path.GetExtension(name);
                bool isCs = string.Equals(ext, ".cs", StringComparison.OrdinalIgnoreCase);
                bool isZip = string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase);
                if (!isCs && !isZip) continue;
                string fileStem = Path.GetFileNameWithoutExtension(name);
                if (string.Equals(fileStem, stem, StringComparison.OrdinalIgnoreCase) ||
                    fileStem.StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase))
                    return "existing " + name;
                if (isCs)
                {
                    string code = ReadBoundedText(file);
                    if (code != null && DeclaresConflictingType(code, entry.GeneratorTypes))
                        return "existing " + name;
                }
                else
                {
                    var package = ScriptLoader.TryReadGeneratorPackage(file, out _);
                    if (package != null && DeclaresConflictingType(package.Code, entry.GeneratorTypes))
                        return "existing " + name;
                }
            }
            return null;
        }

        private static string ReadBoundedText(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > ScriptLoader.MaxPackageCodeBytes) return null;
                return File.ReadAllText(path);
            }
            catch { return null; }
        }

        private static bool DeclaresConflictingType(string code, string[] generatorTypes)
        {
            if (string.IsNullOrEmpty(code) || generatorTypes == null) return false;
            foreach (Match match in TypeDeclRegex.Matches(code))
            {
                string typeName = match.Groups[1].Value;
                foreach (string bundled in generatorTypes)
                {
                    if (string.Equals(typeName, bundled, StringComparison.Ordinal) ||
                        typeName.StartsWith(bundled + "_", StringComparison.Ordinal))
                        return true;
                }
            }
            return false;
        }
    }
}
