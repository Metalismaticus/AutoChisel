using System;
using System.IO;

namespace AutomaticChiselling
{
    /// <summary>
    /// Front door for triangle-mesh imports. Picks the right parser by file
    /// extension and returns a unified <see cref="ObjMesh"/> that the voxelizer
    /// consumes regardless of source format.
    /// </summary>
    public static class MeshImporter
    {
        /// <summary>Extensions (lowercase, with dot) we know how to import.</summary>
        public static readonly string[] SupportedExtensions = { ".obj", ".stl", ".ply", ".gltf", ".glb" };

        public static bool IsSupported(string path)
        {
            string ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return false;
            ext = ext.ToLowerInvariant();
            foreach (var e in SupportedExtensions)
                if (ext == e) return true;
            return false;
        }

        public static ObjMesh Parse(string path, out string error, Action<string> log = null)
        {
            error = null;
            string ext = Path.GetExtension(path)?.ToLowerInvariant() ?? "";
            switch (ext)
            {
                case ".obj": return ObjParser.Parse(path, out error, log);
                case ".stl": return StlParser.Parse(path, out error, log);
                case ".ply": return PlyParser.Parse(path, out error, log);
                case ".gltf":
                case ".glb": return GltfParser.Parse(path, out error, log);
                default:
                    error = "Unsupported mesh format: " + ext;
                    return null;
            }
        }
    }
}
