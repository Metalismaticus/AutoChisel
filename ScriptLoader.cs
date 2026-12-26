using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    /// <summary>
    /// Compiles all *.cs files in autochisel/scripts/ into a SINGLE assembly using
    /// Roslyn. Multiple files can reference each other (helper classes, embedded
    /// libraries, etc.). Each public class implementing IShapeGenerator becomes
    /// an available generator.
    /// </summary>
    public static class ScriptLoader
    {
        private static readonly ConditionalWeakTable<IShapeGenerator, string> userGenerators =
            new ConditionalWeakTable<IShapeGenerator, string>();

        private static readonly ConditionalWeakTable<IShapeGenerator, GeneratorSourceRecord> userGeneratorSources =
            new ConditionalWeakTable<IShapeGenerator, GeneratorSourceRecord>();

        internal sealed class GeneratorSourceRecord
        {
            public string SourcePath;
            public string SourceHash;
            public bool CanRemove;
            public string BlockReason;
            public byte[] PackageLogo;
            public string PackageGuideRu;
            public string PackageGuideEn;
            public byte[] PackageGif;
        }

        internal sealed class GeneratorPackage
        {
            public string SourcePath;
            public string SourceHash;
            public string Code;
            public byte[] Logo;
            public string GuideRu;
            public string GuideEn;
            public byte[] Gif;
        }

        internal const string SourceNoFileReason = "This generator has no removable source file.";
        internal const string SourceAmbiguousReason =
            "Its source file contains multiple generators or could not be identified uniquely.";
        internal const string SourceMissingReason = "Its source file is missing.";
        internal const string SourceChangedReason =
            "Its source file was changed after loading. Reopen the browser first.";
        internal const string SourceOutsideReason = "Its source file is outside the scripts folder.";

        internal const int MaxPackageFileBytes = 8 * 1024 * 1024;
        internal const int MaxPackageEntries = 64;
        internal const int MaxPackageCodeBytes = 1024 * 1024;
        internal const int MaxPackageLogoBytes = 2 * 1024 * 1024;
        internal const int MaxPackageGuideBytes = 256 * 1024;
        internal const int MaxPackageGifBytes = 1024 * 1024;
        internal const int MaxPackageUncompressedBytes = 4 * 1024 * 1024;

        internal static string GetUserGeneratorKey(IShapeGenerator generator) =>
            generator != null && userGenerators.TryGetValue(generator, out string key) ? key : null;

        internal static GeneratorSourceRecord GetUserGeneratorSource(IShapeGenerator generator) =>
            generator != null && userGeneratorSources.TryGetValue(generator, out var record) ? record : null;

        internal static byte[] GetGeneratorLogo(IShapeGenerator generator) =>
            GetUserGeneratorSource(generator)?.PackageLogo;

        internal static byte[] GetGeneratorGif(IShapeGenerator generator) =>
            GetUserGeneratorSource(generator)?.PackageGif;

        internal static string GetGeneratorGuide(IShapeGenerator generator, bool russian)
        {
            var rec = GetUserGeneratorSource(generator);
            if (rec == null) return null;
            bool hasRu = !string.IsNullOrWhiteSpace(rec.PackageGuideRu);
            bool hasEn = !string.IsNullOrWhiteSpace(rec.PackageGuideEn);
            if (russian) return hasRu ? rec.PackageGuideRu : (hasEn ? rec.PackageGuideEn : null);
            return hasEn ? rec.PackageGuideEn : (hasRu ? rec.PackageGuideRu : null);
        }

        private static string ComputeFileHash(string path)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(sha.ComputeHash(stream));
        }

        private static string HashBytes(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(bytes));
        }

        private static bool TryReadEntryBytes(ZipArchiveEntry entry, int maxBytes, ref int remaining,
            out byte[] data, out string error)
        {
            data = null;
            error = null;
            int cap = Math.Min(maxBytes, remaining);
            try
            {
                if (entry.Length > cap)
                {
                    error = "entry is too large";
                    return false;
                }
                using var input = entry.Open();
                using var output = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > cap)
                    {
                        error = "entry is too large";
                        return false;
                    }
                    output.Write(buffer, 0, read);
                }
                data = output.ToArray();
                remaining -= data.Length;
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        internal static GeneratorPackage TryReadGeneratorPackage(string path, out string error)
        {
            error = null;
            try
            {
                string fullPath = Path.GetFullPath(path);
                if (new FileInfo(fullPath).Length > MaxPackageFileBytes)
                {
                    error = "archive is too large";
                    return null;
                }
                byte[] bytes = File.ReadAllBytes(fullPath);
                if (bytes.Length > MaxPackageFileBytes)
                {
                    error = "archive is too large";
                    return null;
                }
                using var zipStream = new MemoryStream(bytes, writable: false);
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false);
                var entries = archive.Entries;
                if (entries.Count > MaxPackageEntries)
                {
                    error = "archive has too many entries";
                    return null;
                }

                ZipArchiveEntry codeEntry = null;
                int codeCount = 0;
                var logoEntries = new List<ZipArchiveEntry>();
                var guideRuEntries = new List<ZipArchiveEntry>();
                var guideEnEntries = new List<ZipArchiveEntry>();
                var guideGifEntries = new List<ZipArchiveEntry>();
                foreach (var entry in entries)
                {
                    string name = (entry.FullName ?? "").Replace('\\', '/');
                    if (name.Length == 0 || name.EndsWith("/", StringComparison.Ordinal)) continue;
                    if (name.IndexOf('/') >= 0) continue;
                    if (string.Equals(Path.GetExtension(name), ".cs", StringComparison.OrdinalIgnoreCase))
                    {
                        codeCount++;
                        if (codeCount > 1)
                        {
                            error = "archive has more than one root .cs file";
                            return null;
                        }
                        codeEntry = entry;
                    }
                    else if (string.Equals(name, "logo.png", StringComparison.OrdinalIgnoreCase))
                        logoEntries.Add(entry);
                    else if (string.Equals(name, "guide.ru.md", StringComparison.OrdinalIgnoreCase))
                        guideRuEntries.Add(entry);
                    else if (string.Equals(name, "guide.en.md", StringComparison.OrdinalIgnoreCase))
                        guideEnEntries.Add(entry);
                    else if (string.Equals(name, "guide.gif", StringComparison.OrdinalIgnoreCase))
                        guideGifEntries.Add(entry);
                }
                if (codeEntry == null)
                {
                    error = "archive has no root generator.cs (or single .cs file)";
                    return null;
                }
                if (logoEntries.Count > 1 || guideRuEntries.Count > 1 || guideEnEntries.Count > 1 ||
                    guideGifEntries.Count > 1)
                {
                    error = "archive has duplicate package entries";
                    return null;
                }

                var package = new GeneratorPackage
                {
                    SourcePath = fullPath,
                    SourceHash = HashBytes(bytes)
                };
                int remaining = MaxPackageUncompressedBytes;
                if (!TryReadEntryBytes(codeEntry, MaxPackageCodeBytes, ref remaining, out byte[] codeBytes, out error))
                    return null;
                package.Code = Encoding.UTF8.GetString(codeBytes).TrimStart('\uFEFF');
                if (string.IsNullOrWhiteSpace(package.Code))
                {
                    error = "generator code is empty";
                    return null;
                }
                if (logoEntries.Count == 1)
                {
                    if (!TryReadEntryBytes(logoEntries[0], MaxPackageLogoBytes, ref remaining, out byte[] logo, out error))
                        return null;
                    package.Logo = logo;
                }
                if (guideRuEntries.Count == 1)
                {
                    if (!TryReadEntryBytes(guideRuEntries[0], MaxPackageGuideBytes, ref remaining, out byte[] ru, out error))
                        return null;
                    package.GuideRu = Encoding.UTF8.GetString(ru).TrimStart('\uFEFF');
                }
                if (guideEnEntries.Count == 1)
                {
                    if (!TryReadEntryBytes(guideEnEntries[0], MaxPackageGuideBytes, ref remaining, out byte[] en, out error))
                        return null;
                    package.GuideEn = Encoding.UTF8.GetString(en).TrimStart('\uFEFF');
                }
                if (guideGifEntries.Count == 1)
                {
                    if (!TryReadEntryBytes(guideGifEntries[0], MaxPackageGifBytes, ref remaining, out byte[] gif, out error))
                        return null;
                    package.Gif = gif;
                }
                return package;
            }
            catch (Exception e)
            {
                error = e.Message;
                return null;
            }
        }

        private static string MetadataName(INamedTypeSymbol symbol)
        {
            var parts = new List<string>();
            for (var t = symbol; t != null; t = t.ContainingType) parts.Add(t.MetadataName);
            parts.Reverse();
            string nested = string.Join("+", parts);
            var ns = symbol.ContainingNamespace;
            return ns == null || ns.IsGlobalNamespace ? nested : ns.ToDisplayString() + "." + nested;
        }

        private static bool ImplementsShapeGenerator(INamedTypeSymbol symbol)
        {
            string full = typeof(IShapeGenerator).FullName;
            foreach (var iface in symbol.AllInterfaces)
                if (iface.ToDisplayString() == full) return true;
            return false;
        }

        private static void BuildSourceMap(Compilation compilation, List<SyntaxTree> trees,
            out Dictionary<string, List<string>> declaredIn,
            out Dictionary<string, HashSet<string>> typesPerFile)
        {
            declaredIn = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            typesPerFile = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var tree in trees)
            {
                if (tree == null) continue;
                string path = string.IsNullOrEmpty(tree.FilePath) ? "" : Path.GetFullPath(tree.FilePath);
                try
                {
                    var model = compilation.GetSemanticModel(tree);
                    var root = tree.GetRoot();
                    foreach (var decl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
                    {
                        var symbol = model.GetDeclaredSymbol(decl) as INamedTypeSymbol;
                        if (symbol == null || symbol.IsAbstract || !ImplementsShapeGenerator(symbol)) continue;
                        string typeName = MetadataName(symbol);
                        if (!declaredIn.TryGetValue(typeName, out var paths))
                        {
                            paths = new List<string>();
                            declaredIn[typeName] = paths;
                        }
                        if (!paths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
                            paths.Add(path);
                        if (path.Length > 0)
                        {
                            if (!typesPerFile.TryGetValue(path, out var set))
                            {
                                set = new HashSet<string>(StringComparer.Ordinal);
                                typesPerFile[path] = set;
                            }
                            set.Add(typeName);
                        }
                    }
                }
                catch { }
            }
        }

        private static GeneratorSourceRecord BuildSourceRecord(Type type,
            Dictionary<string, List<string>> declaredIn,
            Dictionary<string, HashSet<string>> typesPerFile,
            Dictionary<string, string> fileHashes)
        {
            var record = new GeneratorSourceRecord();
            string typeName = type.FullName ?? type.Name;
            if (declaredIn.TryGetValue(typeName, out var paths) && paths.Count > 0)
            {
                record.SourcePath = paths[0];
                if (paths.Count != 1)
                {
                    record.CanRemove = false;
                    record.BlockReason = SourceAmbiguousReason;
                    return record;
                }
                string path = paths[0];
                if (path.Length == 0 ||
                    (typesPerFile.TryGetValue(path, out var typesInFile) && typesInFile.Count > 1))
                {
                    record.CanRemove = false;
                    record.BlockReason = SourceAmbiguousReason;
                    return record;
                }
                if (fileHashes.TryGetValue(path, out string hash) && !string.IsNullOrEmpty(hash))
                {
                    record.SourceHash = hash;
                    record.CanRemove = true;
                    return record;
                }
            }
            record.CanRemove = false;
            record.BlockReason = SourceNoFileReason;
            return record;
        }

        private static void MarkSharedSourceGenerators(List<IShapeGenerator> generators)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var gen in generators)
            {
                var rec = GetUserGeneratorSource(gen);
                if (rec == null || string.IsNullOrEmpty(rec.SourcePath)) continue;
                counts.TryGetValue(rec.SourcePath, out int count);
                counts[rec.SourcePath] = count + 1;
            }
            foreach (var gen in generators)
            {
                var rec = GetUserGeneratorSource(gen);
                if (rec == null || string.IsNullOrEmpty(rec.SourcePath)) continue;
                if (counts[rec.SourcePath] > 1)
                {
                    rec.CanRemove = false;
                    rec.BlockReason = SourceAmbiguousReason;
                }
            }
        }

        internal static bool TryGetRemovableSource(IShapeGenerator generator, out string sourcePath, out string reason)
        {
            sourcePath = null;
            reason = null;
            var rec = GetUserGeneratorSource(generator);
            if (rec == null || string.IsNullOrEmpty(rec.SourcePath))
            {
                reason = SourceNoFileReason;
                return false;
            }
            if (!rec.CanRemove)
            {
                reason = rec.BlockReason ?? SourceAmbiguousReason;
                return false;
            }
            string full;
            try { full = Path.GetFullPath(rec.SourcePath); }
            catch { reason = SourceNoFileReason; return false; }
            string scriptsDir = Path.GetFullPath(ModPaths.Scripts)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(full) ?? "";
            string extension = Path.GetExtension(full);
            if (!string.Equals(parent, scriptsDir, StringComparison.OrdinalIgnoreCase) ||
                (!string.Equals(extension, ".cs", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase)))
            {
                reason = SourceOutsideReason;
                return false;
            }
            if (!File.Exists(full))
            {
                reason = SourceMissingReason;
                return false;
            }
            string hash;
            try { hash = ComputeFileHash(full); }
            catch { reason = SourceMissingReason; return false; }
            if (string.IsNullOrEmpty(rec.SourceHash) ||
                !string.Equals(hash, rec.SourceHash, StringComparison.OrdinalIgnoreCase))
            {
                reason = SourceChangedReason;
                return false;
            }
            sourcePath = full;
            return true;
        }

        private static string SourceFingerprint(IEnumerable<SyntaxTree> trees)
        {
            using var sha = SHA256.Create();
            foreach (var tree in trees.OrderBy(t => t.FilePath, StringComparer.Ordinal))
            {
                string name = Path.GetFileName(tree.FilePath ?? "");
                byte[] nameBytes = Encoding.UTF8.GetBytes(name);
                byte[] codeBytes = Encoding.UTF8.GetBytes(tree.GetText().ToString());
                byte[] len = BitConverter.GetBytes(nameBytes.Length);
                sha.TransformBlock(len, 0, len.Length, null, 0);
                sha.TransformBlock(nameBytes, 0, nameBytes.Length, null, 0);
                len = BitConverter.GetBytes(codeBytes.Length);
                sha.TransformBlock(len, 0, len.Length, null, 0);
                sha.TransformBlock(codeBytes, 0, codeBytes.Length, null, 0);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(sha.Hash);
        }

        public static List<IShapeGenerator> LoadUserGenerators(ICoreClientAPI capi)
        {
            var generators = new List<IShapeGenerator>();
            if (!Directory.Exists(ModPaths.Scripts)) return generators;

            // Collect metadata references from currently loaded assemblies
            var references = new List<MetadataReference>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (asm.IsDynamic) continue;
                    if (string.IsNullOrEmpty(asm.Location)) continue;
                    references.Add(MetadataReference.CreateFromFile(asm.Location));
                }
                catch { }
            }

            var loadedTypeNames = new HashSet<string>(StringComparer.Ordinal);

            // r12 generator packages (*.zip): each archive compiles in isolation so a bad
            // package cannot hide the others. Packages win over loose scripts declaring
            // the same generator class, avoiding duplicate cards during migration.
            var zipFiles = Directory.GetFiles(ModPaths.Scripts, "*.zip")
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase);
            foreach (string zip in zipFiles)
            {
                var package = TryReadGeneratorPackage(zip, out string packageError);
                if (package == null)
                {
                    capi.Logger.Warning($"[AutoChisel] Skipping generator package '{Path.GetFileName(zip)}': {packageError}");
                    continue;
                }
                var packageTrees = new List<SyntaxTree>
                {
                    CSharpSyntaxTree.ParseText(package.Code, path: package.SourcePath)
                };
                var packageHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [package.SourcePath] = package.SourceHash
                };
                if (!TryCompileAndLoad(capi, packageTrees, references, packageHashes, generators,
                        package, loadedTypeNames, out string err))
                {
                    capi.Logger.Warning($"[AutoChisel] Skipping generator package '{Path.GetFileName(zip)}': {err}");
                }
            }

            var csFiles = Directory.GetFiles(ModPaths.Scripts, "*.cs");
            if (csFiles.Length == 0)
            {
                MarkSharedSourceGenerators(generators);
                return generators;
            }

            // Parse all loose files as syntax trees
            var trees = new List<SyntaxTree>();
            var fileNames = new List<string>();
            var fileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in csFiles)
            {
                try
                {
                    string fullPath = Path.GetFullPath(file);
                    string code = File.ReadAllText(fullPath);
                    fileHashes[fullPath] = ComputeFileHash(fullPath);
                    trees.Add(CSharpSyntaxTree.ParseText(code, path: fullPath));
                    fileNames.Add(Path.GetFileName(fullPath));
                }
                catch (Exception e)
                {
                    capi.Logger.Warning($"[AutoChisel] Failed to read script '{Path.GetFileName(file)}': {e.Message}");
                }
            }

            if (trees.Count == 0)
            {
                MarkSharedSourceGenerators(generators);
                return generators;
            }

            // Strategy 1: compile all files as ONE assembly (allows cross-file references).
            if (TryCompileAndLoad(capi, trees, references, fileHashes, generators, null, loadedTypeNames, out _))
            {
                MarkSharedSourceGenerators(generators);
                return generators;
            }

            // Strategy 2: fall back to per-file compilation — one broken file doesn't kill
            // the others. This matters when user has a mix of old-API scripts and new ones.
            capi.Logger.Warning("[AutoChisel] Bulk compile failed — falling back to per-file mode.");
            for (int i = 0; i < trees.Count; i++)
            {
                var singleList = new List<SyntaxTree> { trees[i] };
                if (!TryCompileAndLoad(capi, singleList, references, fileHashes, generators,
                        null, loadedTypeNames, out string err))
                {
                    capi.Logger.Warning($"[AutoChisel] Skipping '{fileNames[i]}': {err}");
                }
            }
            MarkSharedSourceGenerators(generators);

            return generators;
        }

        /// <summary>
        /// Compiles a set of syntax trees into a single assembly and loads any
        /// IShapeGenerator-implementing public types from it.
        /// Returns false with a short error on compile failure.
        /// </summary>
        private static bool TryCompileAndLoad(ICoreClientAPI capi, List<SyntaxTree> trees,
            List<MetadataReference> references, Dictionary<string, string> fileHashes,
            List<IShapeGenerator> generators, GeneratorPackage package,
            HashSet<string> loadedTypeNames, out string error)
        {
            error = null;
            string assemblyName = "UserGen_" + Guid.NewGuid().ToString("N");
            var compilation = CSharpCompilation.Create(
                assemblyName: assemblyName,
                syntaxTrees: trees,
                references: references,
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            using (var ms = new MemoryStream())
            {
                var result = compilation.Emit(ms);
                if (!result.Success)
                {
                    var errors = result.Diagnostics
                        .Where(d => d.Severity == DiagnosticSeverity.Error)
                        .Take(5)
                        .Select(d => d.ToString())
                        .ToList();
                    error = string.Join(" | ", errors);
                    // Only log top-level errors on bulk attempt — per-file attempts log elsewhere.
                    if (trees.Count > 1)
                    {
                        capi.Logger.Warning($"[AutoChisel] Bulk compile errors ({errors.Count}):");
                        foreach (var e in errors) capi.Logger.Warning("  " + e);
                    }
                    return false;
                }

                ms.Seek(0, SeekOrigin.Begin);
                var assembly = Assembly.Load(ms.ToArray());
                string sourceFingerprint = SourceFingerprint(trees);
                BuildSourceMap(compilation, trees, out var declaredIn, out var typesPerFile);

                foreach (var type in assembly.GetTypes())
                {
                    if (!typeof(IShapeGenerator).IsAssignableFrom(type)) continue;
                    if (type.IsAbstract || type.IsInterface) continue;

                    string typeKey = type.FullName ?? type.Name;
                    if (loadedTypeNames != null && loadedTypeNames.Contains(typeKey))
                    {
                        capi.Logger.Warning(
                            $"[AutoChisel] Skipping duplicate generator '{typeKey}' from '{Path.GetFileName(trees[0].FilePath ?? "")}'.");
                        continue;
                    }
                    try
                    {
                        var gen = (IShapeGenerator)Activator.CreateInstance(type);
                        loadedTypeNames?.Add(typeKey);
                        userGenerators.Add(gen,
                            typeKey + "|" + (package != null ? package.SourceHash : sourceFingerprint));
                        var record = BuildSourceRecord(type, declaredIn, typesPerFile, fileHashes);
                        if (package != null)
                        {
                            record.PackageLogo = package.Logo;
                            record.PackageGuideRu = package.GuideRu;
                            record.PackageGuideEn = package.GuideEn;
                            record.PackageGif = package.Gif;
                        }
                        userGeneratorSources.Add(gen, record);
                        // Generators may declare a dedicated assets folder (e.g. "images"
                        // for an image-to-voxel converter). Create it on load so the
                        // player sees the folder right away and can drop files in.
                        string folder = gen.AssetFolderName;
                        if (!string.IsNullOrEmpty(folder))
                        {
                            try { GeneratorAssets.FolderPath(folder); }
                            catch (Exception fe)
                            {
                                capi.Logger.Warning($"[AutoChisel] Could not create asset folder '{folder}' for {gen.Name}: {fe.Message}");
                            }
                        }
                        generators.Add(gen);
                        capi.Logger.Notification($"[AutoChisel] Loaded user generator: {gen.Name}");
                    }
                    catch (Exception e)
                    {
                        capi.Logger.Warning($"[AutoChisel] Cannot instantiate {type.Name}: {e.Message}");
                    }
                }
            }
            return true;
        }
    }
}
