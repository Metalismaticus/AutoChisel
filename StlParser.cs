using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace AutomaticChiselling
{
    /// <summary>
    /// Minimal STL parser → <see cref="ObjMesh"/>. Supports both binary and ASCII
    /// STL. STL is a flat triangle soup with no UVs, no materials and (in the
    /// standard) no colour, so the resulting mesh voxelizes via the Kd-only gray
    /// path. Vertices are not shared between triangles in STL; we just append all
    /// three per face (voxelization doesn't need shared topology).
    /// </summary>
    public static class StlParser
    {
        public static ObjMesh Parse(string path, out string error, Action<string> log = null)
        {
            error = null;
            if (!File.Exists(path))
            {
                error = "File not found: " + path;
                return null;
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length < 15)
                {
                    error = "STL file too small to be valid.";
                    return null;
                }

                bool binary = IsBinary(bytes);
                log?.Invoke($"[stl-import] '{Path.GetFileName(path)}' detected as {(binary ? "binary" : "ASCII")} STL.");
                var mesh = binary ? ParseBinary(bytes) : ParseAscii(bytes);

                if (mesh == null || mesh.Triangles.Count == 0)
                {
                    error = "No triangles found in STL.";
                    return null;
                }
                return mesh;
            }
            catch (Exception e)
            {
                error = "STL parse error: " + e.Message;
                return null;
            }
        }

        /// <summary>
        /// Binary STL has an exact layout: 80-byte header + uint32 count + 50 bytes
        /// per triangle. We use that size formula as the detector because some
        /// binary files (wrongly) start with the ASCII keyword "solid".
        /// </summary>
        private static bool IsBinary(byte[] bytes)
        {
            if (bytes.Length < 84) return false;
            uint triCount = BitConverter.ToUInt32(bytes, 80);
            long expected = 84L + 50L * triCount;
            if (expected == bytes.Length) return true;

            // Fallback: if it doesn't start with "solid" it can't be ASCII.
            string head = Encoding.ASCII.GetString(bytes, 0, Math.Min(5, bytes.Length));
            return !head.Equals("solid", StringComparison.OrdinalIgnoreCase);
        }

        private static ObjMesh ParseBinary(byte[] bytes)
        {
            var mesh = new ObjMesh();
            uint triCount = BitConverter.ToUInt32(bytes, 80);
            int pos = 84;
            for (uint i = 0; i < triCount; i++)
            {
                if (pos + 50 > bytes.Length) break;
                // Skip the 3-float normal (offset 0..11), read 3 vertices.
                int vbase = pos + 12;
                int i0 = mesh.Positions.Count;
                for (int v = 0; v < 3; v++)
                {
                    int o = vbase + v * 12;
                    mesh.Positions.Add(new ObjVec3(
                        BitConverter.ToSingle(bytes, o),
                        BitConverter.ToSingle(bytes, o + 4),
                        BitConverter.ToSingle(bytes, o + 8)));
                }
                mesh.Triangles.Add(new ObjTriangle
                {
                    P0 = i0, P1 = i0 + 1, P2 = i0 + 2,
                    UV0 = -1, UV1 = -1, UV2 = -1,
                    MaterialIdx = -1
                });
                pos += 50; // 12 normal + 36 verts + 2 attribute bytes
            }
            return mesh;
        }

        private static ObjMesh ParseAscii(byte[] bytes)
        {
            var mesh = new ObjMesh();
            string text = Encoding.UTF8.GetString(bytes);
            var tmp = new float[9];
            int vcount = 0;

            foreach (var rawLine in text.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                // Only "vertex x y z" lines carry geometry; everything else
                // (solid/facet/outer loop/endloop/endfacet/endsolid) is ignored.
                if (!line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase)) continue;

                var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4) continue;
                tmp[vcount * 3]     = ParseFloat(parts[1]);
                tmp[vcount * 3 + 1] = ParseFloat(parts[2]);
                tmp[vcount * 3 + 2] = ParseFloat(parts[3]);
                vcount++;

                if (vcount == 3)
                {
                    int i0 = mesh.Positions.Count;
                    mesh.Positions.Add(new ObjVec3(tmp[0], tmp[1], tmp[2]));
                    mesh.Positions.Add(new ObjVec3(tmp[3], tmp[4], tmp[5]));
                    mesh.Positions.Add(new ObjVec3(tmp[6], tmp[7], tmp[8]));
                    mesh.Triangles.Add(new ObjTriangle
                    {
                        P0 = i0, P1 = i0 + 1, P2 = i0 + 2,
                        UV0 = -1, UV1 = -1, UV2 = -1,
                        MaterialIdx = -1
                    });
                    vcount = 0;
                }
            }
            return mesh;
        }

        private static float ParseFloat(string s)
            => float.Parse(s, CultureInfo.InvariantCulture);
    }
}
