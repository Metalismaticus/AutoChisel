using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace AutomaticChiselling
{
    /// <summary>
    /// Minimal Wavefront OBJ + MTL parser. Supports the subset we need for
    /// voxelization: vertices, UVs, triangulated faces, materials with Kd
    /// diffuse color and map_Kd diffuse texture.
    ///
    /// Unsupported (intentional, safe to ignore): smoothing groups, vertex
    /// normals (we compute per-face normals on the fly), object/group names
    /// beyond usemtl boundaries, free-form curves, per-vertex colors.
    /// </summary>
    public class ObjMesh
    {
        public List<ObjVec3> Positions = new List<ObjVec3>();
        public List<ObjVec2> UVs = new List<ObjVec2>();
        public List<ObjTriangle> Triangles = new List<ObjTriangle>();
        public List<ObjMaterial> Materials = new List<ObjMaterial>();

        /// <summary>
        /// Optional per-vertex colours, parallel to <see cref="Positions"/>
        /// (each is RGB in 0..1). Empty for formats that don't carry them (OBJ,
        /// STL). PLY fills this so the voxelizer can colour without any texture.
        /// </summary>
        public List<ObjVec3> VertexColors = new List<ObjVec3>();

        /// <summary>True when every position has a matching vertex colour.</summary>
        public bool HasVertexColors =>
            VertexColors.Count == Positions.Count && Positions.Count > 0;

        /// <summary>Lookup material by name (case-insensitive).</summary>
        public ObjMaterial GetMaterial(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            foreach (var m in Materials)
                if (string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                    return m;
            return null;
        }
    }

    public struct ObjVec3
    {
        public float X, Y, Z;
        public ObjVec3(float x, float y, float z) { X = x; Y = y; Z = z; }
    }

    public struct ObjVec2
    {
        public float X, Y;
        public ObjVec2(float x, float y) { X = x; Y = y; }
    }

    /// <summary>
    /// Triangle indices into ObjMesh.Positions / ObjMesh.UVs, plus which material
    /// was active at the time of the face declaration.
    /// </summary>
    public class ObjTriangle
    {
        public int P0, P1, P2;          // position indices (0-based)
        public int UV0, UV1, UV2;       // UV indices (0-based, -1 if no UV)
        public int MaterialIdx;         // index into ObjMesh.Materials (-1 = none)
    }

    public class ObjMaterial
    {
        public string Name;
        public float KdR = 0.7f, KdG = 0.7f, KdB = 0.7f;  // diffuse color
        public string MapKdPath;                           // absolute path to diffuse texture (if any)

        /// <summary>
        /// Opacity from the .mtl: 1 = fully opaque, 0 = fully transparent.
        /// Sourced from "d" (dissolve) or "Tr" (transparency, = 1-d). Materials
        /// that are essentially invisible are skipped during voxelization so a
        /// transparent helper material doesn't become a solid voxel slab.
        /// </summary>
        public float Dissolve = 1f;
    }

    public static class ObjParser
    {
        /// <summary>
        /// Parses an .obj file (and any referenced .mtl) into an ObjMesh.
        /// All indices in ObjTriangle are 0-based.
        /// Throws IOException if the file is missing; returns null on parse error
        /// with a non-empty <paramref name="error"/> string.
        /// </summary>
        public static ObjMesh Parse(string objPath, out string error, Action<string> log = null)
        {
            error = null;
            if (!File.Exists(objPath))
            {
                error = "File not found: " + objPath;
                return null;
            }

            var mesh = new ObjMesh();
            int currentMaterialIdx = -1;
            string objDir = Path.GetDirectoryName(objPath) ?? ".";

            try
            {
                using var reader = new StreamReader(objPath);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;

                    var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) continue;

                    switch (parts[0])
                    {
                        case "v":
                            if (parts.Length >= 4)
                            {
                                mesh.Positions.Add(new ObjVec3(
                                    ParseFloat(parts[1]),
                                    ParseFloat(parts[2]),
                                    ParseFloat(parts[3])));
                            }
                            break;

                        case "vt":
                            if (parts.Length >= 3)
                            {
                                mesh.UVs.Add(new ObjVec2(
                                    ParseFloat(parts[1]),
                                    ParseFloat(parts[2])));
                            }
                            break;

                        case "f":
                            // Face — may be n-gon; triangulate as a fan around vertex 1.
                            // Format of each part: v | v/vt | v//vn | v/vt/vn
                            if (parts.Length < 4) break;
                            int fanCount = parts.Length - 3;
                            for (int k = 0; k < fanCount; k++)
                            {
                                var t = new ObjTriangle
                                {
                                    MaterialIdx = currentMaterialIdx,
                                    UV0 = -1, UV1 = -1, UV2 = -1
                                };
                                ParseFaceVertex(parts[1],      mesh, out t.P0, out t.UV0);
                                ParseFaceVertex(parts[2 + k],  mesh, out t.P1, out t.UV1);
                                ParseFaceVertex(parts[3 + k],  mesh, out t.P2, out t.UV2);
                                mesh.Triangles.Add(t);
                            }
                            break;

                        case "mtllib":
                            if (parts.Length >= 2)
                            {
                                string mtlRef = string.Join(" ", parts, 1, parts.Length - 1);
                                string mtlPath = ResolveMtlPath(mtlRef, objDir, log);
                                if (mtlPath != null)
                                    LoadMtl(mtlPath, mesh);
                                else
                                    log?.Invoke($"[obj-import] mtllib '{mtlRef}' not found and no .mtl alternatives in folder.");
                            }
                            break;

                        case "usemtl":
                            if (parts.Length >= 2)
                            {
                                string name = parts[1];
                                currentMaterialIdx = -1;
                                for (int i = 0; i < mesh.Materials.Count; i++)
                                    if (string.Equals(mesh.Materials[i].Name, name, StringComparison.OrdinalIgnoreCase))
                                    {
                                        currentMaterialIdx = i;
                                        break;
                                    }
                            }
                            break;

                        // All other directives (o, g, s, vn, l, …) are silently skipped.
                    }
                }
            }
            catch (Exception e)
            {
                error = "Parse error: " + e.Message;
                return null;
            }

            return mesh;
        }

        private static void ParseFaceVertex(string token, ObjMesh mesh, out int posIdx, out int uvIdx)
        {
            posIdx = 0;
            uvIdx = -1;
            // Token is like "10", "10/3", "10//5", "10/3/5". Split on '/' and take
            // up to first two meaningful entries.
            var segs = token.Split('/');
            if (segs.Length >= 1 && segs[0].Length > 0)
                posIdx = NormalizeIndex(int.Parse(segs[0], CultureInfo.InvariantCulture), mesh.Positions.Count);
            if (segs.Length >= 2 && segs[1].Length > 0)
                uvIdx = NormalizeIndex(int.Parse(segs[1], CultureInfo.InvariantCulture), mesh.UVs.Count);
        }

        /// <summary>
        /// OBJ indices are 1-based and can be negative (relative-from-end).
        /// Convert to 0-based.
        /// </summary>
        private static int NormalizeIndex(int raw, int count)
        {
            if (raw > 0) return raw - 1;
            if (raw < 0) return count + raw; // e.g. -1 → last
            return 0;
        }

        private static float ParseFloat(string s)
        {
            // OBJ always uses '.' as decimal. Don't let system locale change this.
            return float.Parse(s, CultureInfo.InvariantCulture);
        }

        private static void LoadMtl(string mtlPath, ObjMesh mesh)
        {
            string mtlDir = Path.GetDirectoryName(mtlPath) ?? ".";
            ObjMaterial current = null;

            using var reader = new StreamReader(mtlPath);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;

                switch (parts[0])
                {
                    case "newmtl":
                        current = new ObjMaterial { Name = parts.Length >= 2 ? parts[1] : "" };
                        mesh.Materials.Add(current);
                        break;

                    case "Kd":
                        if (current != null && parts.Length >= 4)
                        {
                            current.KdR = ParseFloat(parts[1]);
                            current.KdG = ParseFloat(parts[2]);
                            current.KdB = ParseFloat(parts[3]);
                        }
                        break;

                    case "map_Kd":
                        if (current != null && parts.Length >= 2)
                        {
                            // Last token is the file path. `-s 1 1 1 file.jpg` style
                            // option flags before the path are skipped this way.
                            string texPath = parts[parts.Length - 1];
                            current.MapKdPath = ResolveTexturePath(texPath, mtlDir, current.Name);
                        }
                        break;

                    case "d":
                        // Dissolve: 1 = opaque, 0 = transparent.
                        if (current != null && parts.Length >= 2)
                            current.Dissolve = Math.Clamp(ParseFloat(parts[1]), 0f, 1f);
                        break;

                    case "Tr":
                        // Transparency: inverse of dissolve (1 = fully transparent).
                        if (current != null && parts.Length >= 2)
                            current.Dissolve = Math.Clamp(1f - ParseFloat(parts[1]), 0f, 1f);
                        break;

                    // Ns, Ka, Ks, Ke, Ni, illum, map_Bump, map_Ks, … — ignored.
                }
            }
        }

        /// <summary>
        /// Resolves a `mtllib` reference from a .obj file to an actual on-disk
        /// .mtl path. Real-world bug case: download services (CGTrader, Sketchfab,
        /// etc.) often add prefixes like "uploads_files_3997284_" to all files
        /// in the zip — but the `mtllib` line inside .obj keeps the OLD name.
        /// Strategy:
        ///   1) try the path as-given (relative to .obj or absolute)
        ///   2) try just the filename in .obj's directory
        ///   3) if there's exactly one .mtl in .obj's directory, use that
        ///   4) fuzzy: any .mtl whose name contains the .obj basename
        /// Returns null if nothing matches; caller logs.
        /// </summary>
        private static string ResolveMtlPath(string raw, string objDir, Action<string> log)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string norm = raw.Replace('\\', Path.DirectorySeparatorChar)
                             .Replace('/',  Path.DirectorySeparatorChar);

            if (Path.IsPathRooted(norm) && File.Exists(norm)) return norm;

            string c2 = Path.Combine(objDir, norm);
            if (File.Exists(c2)) return c2;

            string nameOnly = Path.GetFileName(norm);
            string c3 = Path.Combine(objDir, nameOnly);
            if (File.Exists(c3)) return c3;

            string[] mtls;
            try { mtls = Directory.GetFiles(objDir, "*.mtl"); }
            catch { return null; }

            if (mtls.Length == 1)
            {
                log?.Invoke($"[obj-import] mtllib '{raw}' missing — using only .mtl in folder: '{Path.GetFileName(mtls[0])}'.");
                return mtls[0];
            }

            string objBase = Path.GetFileNameWithoutExtension(nameOnly).ToLowerInvariant();
            if (objBase.Length >= 3)
            {
                foreach (var m in mtls)
                {
                    if (Path.GetFileName(m).ToLowerInvariant().Contains(objBase))
                    {
                        log?.Invoke($"[obj-import] mtllib '{raw}' missing — fuzzy match: '{Path.GetFileName(m)}'.");
                        return m;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Resolves a texture reference from a .mtl file to an actual on-disk path.
        /// Real-world OBJ exports get this wrong constantly: paths are sometimes
        /// absolute from the original machine, sometimes use Windows backslashes
        /// on Linux, sometimes the .mtl was written with .png but the user only
        /// has the .jpg version in the folder. This method tries several
        /// progressively looser strategies so most real downloads "just work".
        /// </summary>
        private static string ResolveTexturePath(string raw, string mtlDir, string materialName)
        {
            if (string.IsNullOrWhiteSpace(raw)) return raw;
            // Normalize separators so paths copied from Windows work on Linux/Mac and vice versa
            string norm = raw.Replace('\\', Path.DirectorySeparatorChar)
                             .Replace('/',  Path.DirectorySeparatorChar);

            // 1. Path as-given, if absolute and exists → use it.
            if (Path.IsPathRooted(norm) && File.Exists(norm)) return norm;

            // 2. Relative to the .mtl directory (most common, correct case).
            string c2 = Path.Combine(mtlDir, norm);
            if (File.Exists(c2)) return c2;

            // 3. Just the filename, in the .mtl directory (drops any leftover
            //    absolute prefix from the original exporter machine).
            string fileNameOnly = Path.GetFileName(norm);
            string c3 = Path.Combine(mtlDir, fileNameOnly);
            if (File.Exists(c3)) return c3;

            // 4. Try common texture subfolders.
            foreach (var sub in new[] { "textures", "tex", "maps", "Textures", "Maps" })
            {
                string c = Path.Combine(mtlDir, sub, fileNameOnly);
                if (File.Exists(c)) return c;
            }

            // 5. Fuzzy: same basename, any image extension. Handles the very common
            //    "exporter wrote .png but I only have .jpg" mismatch.
            string baseName = Path.GetFileNameWithoutExtension(fileNameOnly);
            if (!string.IsNullOrEmpty(baseName))
            {
                foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".webp",
                                            ".tga", ".tif", ".tiff", ".gif" })
                {
                    string c = Path.Combine(mtlDir, baseName + ext);
                    if (File.Exists(c)) return c;
                    foreach (var sub in new[] { "textures", "tex", "maps" })
                    {
                        string s = Path.Combine(mtlDir, sub, baseName + ext);
                        if (File.Exists(s)) return s;
                    }
                }
            }

            // 6. Last resort: scan the .mtl directory for an image whose name
            //    contains the material name OR contains "basecolor"/"diffuse"/"albedo".
            //    This catches downloads where .mtl says "01_Default.png" but on disk
            //    it's "Strawberry_basecolor.jpg".
            try
            {
                var files = Directory.GetFiles(mtlDir);
                string[] hints = new[]
                {
                    materialName?.ToLowerInvariant(),
                    "basecolor", "base_color", "diffuse", "albedo", "color", "_col"
                };
                foreach (var f in files)
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext != ".png" && ext != ".jpg" && ext != ".jpeg"
                        && ext != ".bmp" && ext != ".webp" && ext != ".gif"
                        && ext != ".tga" && ext != ".tif" && ext != ".tiff") continue;
                    string fname = Path.GetFileName(f).ToLowerInvariant();
                    foreach (var hint in hints)
                    {
                        if (string.IsNullOrEmpty(hint) || hint.Length < 3) continue;
                        if (fname.Contains(hint)) return f;
                    }
                }
            }
            catch { /* directory unreadable — fall through */ }

            // No match — return the raw path so the caller can log it for diagnostics.
            return raw;
        }
    }
}
