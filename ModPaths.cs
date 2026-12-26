using System;
using System.IO;
using Vintagestory.API.Config;

namespace AutomaticChiselling
{
    /// <summary>
    /// Centralized paths for the mod. Creates folders on first access.
    /// All model/progress/script files go under {DataPath}/autochisel/
    /// </summary>
    public static class ModPaths
    {
        private static string _root;

        public static string Root
        {
            get
            {
                if (_root == null)
                {
                    _root = Path.Combine(GamePaths.DataPath, "autochisel");
                    EnsureDirectories();
                }
                return _root;
            }
        }

        public static string Models => Path.Combine(Root, "models");
        public static string Scripts => Path.Combine(Root, "scripts");
        public static string Progress => Path.Combine(Root, "progress");
        /// <summary>Restorable trash outside the scanned models/scripts/progress folders.</summary>
        public static string Trash => Path.Combine(Root, "trash");

        /// <summary>Folder where players drop mesh files (.obj/.stl/.ply/.gltf/.glb,
        /// plus .mtl + textures for OBJ) to import.</summary>
        public static string MeshImports => Path.Combine(Root, "mesh_imports");

        /// <summary>Old name of <see cref="MeshImports"/>, kept only for one-time migration.</summary>
        private static string LegacyObjImports => Path.Combine(Root, "obj_imports");

        /// <summary>File where per-model palette→block mappings are persisted across sessions.</summary>
        public static string MappingsFile => Path.Combine(Root, "material_mappings.json");

        /// <summary>Browser model favorite names, persisted between sessions.</summary>
        public static string FavoritesFile => Path.Combine(Root, "favorites.json");

        /// <summary>Per-scope favorites for Generators / Import / Pixel Art; Models keeps favorites.json.</summary>
        public static string StudioFavoritesFile(string scope) =>
            Path.Combine(Root, "favorites-" + scope + ".json");

        /// <summary>
        /// For backward compatibility: also scan worldedit folder for .vox files.
        /// </summary>
        public static string LegacyWorldEdit => Path.Combine(GamePaths.DataPath, "worldedit");

        /// <summary>Returns a fresh .vox path in models/ with a timestamped, collision-free name.</summary>
        public static string UniqueModelPath(string baseName, out string fileName)
        {
            // Root caches on first access, so EnsureDirectories won't rerun if
            // models/ is removed or moved later (e.g. between saves).
            Directory.CreateDirectory(Models);
            string stem = $"{baseName}-{DateTime.Now:yyyyMMdd-HHmmss}";
            fileName = stem + ".vox";
            for (int i = 2; File.Exists(Path.Combine(Models, fileName)); i++)
                fileName = $"{stem}-{i}.vox";
            return Path.Combine(Models, fileName);
        }

        public static string StripVoxExtension(string fileName)
            => fileName.EndsWith(".vox", StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - 4) : fileName;

        private static void EnsureDirectories()
        {
            Directory.CreateDirectory(Models);
            Directory.CreateDirectory(Scripts);
            Directory.CreateDirectory(Progress);

            // One-time migration: the import folder used to be "obj_imports" back
            // when only OBJ was supported. Rename it in place so players keep their
            // dropped files. Best-effort — if the move fails we just create fresh.
            try
            {
                if (Directory.Exists(LegacyObjImports) && !Directory.Exists(MeshImports))
                    Directory.Move(LegacyObjImports, MeshImports);
            }
            catch { /* fall through to CreateDirectory below */ }
            Directory.CreateDirectory(MeshImports);

        }

        /// <summary>
        /// Returns all .vox files from autochisel/models/.
        /// </summary>
        public static string[] GetAllVoxFiles()
        {
            var files = new System.Collections.Generic.List<string>();

            if (Directory.Exists(Models))
                files.AddRange(Directory.GetFiles(Models, "*.vox"));

            files.Sort();
            return files.ToArray();
        }
    }
}
