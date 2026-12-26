using System.Collections.Generic;

namespace AutomaticChiselling
{
    public enum ParameterType
    {
        Slider,
        Checkbox,
        Dropdown,
        TextInput
    }

    public class ShapeParameter
    {
        public string Id;
        public string Label;
        public ParameterType Type = ParameterType.Slider;

        // Default value: int for Slider, bool (or int 0/1) for Checkbox, string for TextInput,
        // string/int for Dropdown (index into DropdownValues).
        public object Default;

        // Slider range
        public int Min = 1;
        public int Max = 256;

        // TextInput constraints
        public int MaxLength = 256;
        public string Placeholder = "";

        // Dropdown options
        public string[] DropdownValues;
    }

    /// <summary>
    /// Result of a shape generation.
    /// Voxels[x,y,z]: 0 = empty, 1..255 = palette index.
    /// Palette[i]: RGBA bytes for that index (entries 0 and unused may be null).
    /// </summary>
    public class GeneratedShape
    {
        public byte[,,] Voxels;
        public byte[][] Palette;

        /// <summary>
        /// Build a mono-color shape from a boolean voxel array. All filled voxels
        /// get palette index 1 with the given RGB color (default gray).
        /// </summary>
        public static GeneratedShape Mono(bool[,,] voxels, byte r = 180, byte g = 180, byte b = 180)
        {
            if (voxels == null) return null;
            int sx = voxels.GetLength(0);
            int sy = voxels.GetLength(1);
            int sz = voxels.GetLength(2);

            var shape = new GeneratedShape
            {
                Voxels = new byte[sx, sy, sz],
                Palette = new byte[256][]
            };
            shape.Palette[1] = new byte[] { r, g, b, 255 };

            for (int x = 0; x < sx; x++)
                for (int y = 0; y < sy; y++)
                    for (int z = 0; z < sz; z++)
                        if (voxels[x, y, z]) shape.Voxels[x, y, z] = 1;

            return shape;
        }

        /// <summary>
        /// Build an empty shape of given dimensions. Helpful as a starting canvas.
        /// </summary>
        public static GeneratedShape Empty(int sx, int sy, int sz)
        {
            return new GeneratedShape
            {
                Voxels = new byte[sx, sy, sz],
                Palette = new byte[256][]
            };
        }
    }

    /// <summary>
    /// What the action button on the Generators tab does. Save is the default
    /// — produces a .vox in autochisel/models/, dialog stays open. SaveAndLoad
    /// also closes the dialog and hands the result straight to the chisel flow.
    /// </summary>
    public enum GeneratorAction { Save, SaveAndLoad }

    /// <summary>
    /// Interface for shape generators. Implement this to create custom generators.
    /// </summary>
    public interface IShapeGenerator
    {
        string Name { get; }
        string Description { get; }
        ShapeParameter[] Parameters { get; }

        /// <summary>
        /// Optional: name of a subfolder under autochisel/ that this generator
        /// uses for its own assets (e.g. an image-to-voxel generator might use
        /// "images" so players can drop PNGs in autochisel/images/).
        /// The folder is auto-created when the generator is loaded.
        /// Return null (default) to skip — most generators need no folder.
        /// Use <see cref="GeneratorAssets.FolderPath"/> to read the absolute path.
        /// </summary>
        string AssetFolderName => null;

        /// <summary>
        /// Optional icon name from the built-in vector icon set (for example
        /// "cube", "hammer", "image", "blocks", "folder", "star", "copy",
        /// "palette", "grid", "import", "mouse", "time", "gear", "rotate",
        /// "home", "sort"). Return null or an unknown name to use the default
        /// generator icon.
        /// </summary>
        string Icon => null;

        /// <summary>
        /// Picks the action button on the Generators tab. Default is Save —
        /// just persist the .vox and let the player load it from Models tab
        /// when they're ready. Override to SaveAndLoad if your generator should
        /// also auto-load (closes the browser, opens HUD).
        /// </summary>
        GeneratorAction Action => GeneratorAction.Save;

        /// <summary>
        /// If true, the Generators tab shows three extra buttons next to the
        /// action button: "Pick: inventory", "Pick: all blocks", "Reset". They
        /// auto-match each used palette color to the closest block (atlas-color
        /// distance) and update the live preview to show the picked colors. The
        /// resulting MaterialMapping is saved as a sidecar alongside the .vox so
        /// loading the model later skips the manual color-assignment dialog.
        ///
        /// Best for generators that produce real RGB palettes from arbitrary
        /// data (image importer, copy-style). Set to false (default) for shape
        /// generators that emit a single colour or generic gradients.
        /// </summary>
        bool SupportsColorPicker => false;

        /// <summary>
        /// Generate a shape. Parameters are passed as object values — cast them
        /// based on their declared ParameterType:
        ///   Slider   → (int)p["id"]
        ///   Checkbox → (bool)p["id"]      (true = on, false = off)
        ///   Dropdown → (string)p["id"]    (selected value)
        ///   TextInput → (string)p["id"]
        /// </summary>
        GeneratedShape Generate(Dictionary<string, object> parameters);
    }

    /// <summary>
    /// Helpers for generator scripts that need their own asset folder under
    /// autochisel/. Use FolderPath to get the absolute path, ListFiles to scan
    /// it. The folder is auto-created (also by ScriptLoader on load when the
    /// generator declares AssetFolderName).
    /// </summary>
    public static class GeneratorAssets
    {
        /// <summary>Returns the absolute path to autochisel/{name}/, creating it if needed.</summary>
        public static string FolderPath(string name)
        {
            string safe = SanitizeFolderName(name);
            if (string.IsNullOrEmpty(safe)) return ModPaths.Root;
            string path = System.IO.Path.Combine(ModPaths.Root, safe);
            System.IO.Directory.CreateDirectory(path);
            return path;
        }

        /// <summary>Lists files in autochisel/{name}/ matching the pattern (e.g. "*.png").</summary>
        public static string[] ListFiles(string name, string searchPattern = "*")
        {
            string folder = FolderPath(name);
            if (!System.IO.Directory.Exists(folder)) return new string[0];
            return System.IO.Directory.GetFiles(folder, searchPattern);
        }

        private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };

        /// <summary>True for supported raster image extensions (.png/.jpg/.jpeg/.bmp/.gif/.webp).</summary>
        internal static bool IsSupportedImagePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string ext = System.IO.Path.GetExtension(path);
            for (int i = 0; i < ImageExtensions.Length; i++)
                if (string.Equals(ext, ImageExtensions[i], System.StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Lists supported image files in autochisel/images/, sorted by path.</summary>
        public static string[] ListImages()
        {
            return ListImagesInFolder(FolderPath("images"));
        }

        /// <summary>Lists supported image files directly in a folder (no symlinks), sorted ignoring case.</summary>
        internal static string[] ListImagesInFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return new string[0];
            try
            {
                if (!System.IO.Directory.Exists(folder)) return new string[0];
                var images = new List<string>();
                foreach (string path in System.IO.Directory.GetFiles(folder))
                {
                    if (!IsSupportedImagePath(path)) continue;
                    try
                    {
                        if ((System.IO.File.GetAttributes(path) & System.IO.FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch { continue; }
                    images.Add(path);
                }
                images.Sort(System.StringComparer.OrdinalIgnoreCase);
                return images.ToArray();
            }
            catch { return new string[0]; }
        }

        private static string SanitizeFolderName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var sb = new System.Text.StringBuilder();
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
                else sb.Append('_');
            }
            return sb.ToString().Trim('_');
        }
    }

    /// <summary>
    /// Helper extensions for safe parameter access from user-written generators.
    /// </summary>
    public static class ParamExtensions
    {
        public static int GetInt(this Dictionary<string, object> p, string id, int def = 0)
        {
            if (!p.TryGetValue(id, out var v) || v == null) return def;
            if (v is int i) return i;
            if (v is long l) return (int)l;
            if (v is bool b) return b ? 1 : 0;
            int.TryParse(v.ToString(), out int parsed);
            return parsed;
        }

        public static bool GetBool(this Dictionary<string, object> p, string id, bool def = false)
        {
            if (!p.TryGetValue(id, out var v) || v == null) return def;
            if (v is bool b) return b;
            if (v is int i) return i != 0;
            bool.TryParse(v.ToString(), out bool parsed);
            return parsed;
        }

        public static string GetString(this Dictionary<string, object> p, string id, string def = "")
        {
            if (!p.TryGetValue(id, out var v) || v == null) return def;
            return v.ToString();
        }
    }
}
