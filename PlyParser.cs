using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AutomaticChiselling
{
    /// <summary>
    /// Stanford PLY parser → <see cref="ObjMesh"/>. Supports ascii,
    /// binary_little_endian and binary_big_endian formats. Reads vertex
    /// positions (x/y/z) and, when present, per-vertex colour (red/green/blue),
    /// which flows into <see cref="ObjMesh.VertexColors"/> so the voxelizer can
    /// colour the model with no texture at all — the common case for
    /// photogrammetry scans and sculpt/voxel exports.
    /// Faces are fan-triangulated. No UVs / materials (PLY rarely carries them).
    /// </summary>
    public static class PlyParser
    {
        private enum PlyType { Int8, UInt8, Int16, UInt16, Int32, UInt32, Float32, Float64 }

        private class PlyProp
        {
            public string Name;
            public bool IsList;
            public PlyType CountType;
            public PlyType ValueType;
        }

        private class PlyElement
        {
            public string Name;
            public int Count;
            public List<PlyProp> Props = new List<PlyProp>();
        }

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

                // --- Parse the ASCII header (always text, even in binary files) ---
                int pos = 0;
                string ReadHeaderLine()
                {
                    int start = pos;
                    while (pos < bytes.Length && bytes[pos] != (byte)'\n') pos++;
                    int len = pos - start;
                    if (pos < bytes.Length) pos++; // consume '\n'
                    if (len > 0 && bytes[start + len - 1] == (byte)'\r') len--;
                    return Encoding.ASCII.GetString(bytes, start, len);
                }

                if (ReadHeaderLine().Trim() != "ply")
                {
                    error = "Not a PLY file (missing 'ply' magic).";
                    return null;
                }

                string format = "ascii";
                var elements = new List<PlyElement>();
                PlyElement cur = null;
                bool headerDone = false;

                while (pos < bytes.Length)
                {
                    var line = ReadHeaderLine().Trim();
                    if (line.Length == 0) continue;
                    var t = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    switch (t[0])
                    {
                        case "comment":
                        case "obj_info":
                            break;
                        case "format":
                            if (t.Length >= 2) format = t[1];
                            break;
                        case "element":
                            if (t.Length >= 3)
                            {
                                cur = new PlyElement { Name = t[1], Count = ParseIntSafe(t[2]) };
                                elements.Add(cur);
                            }
                            break;
                        case "property":
                            if (cur != null)
                            {
                                if (t[1] == "list" && t.Length >= 5)
                                    cur.Props.Add(new PlyProp
                                    {
                                        Name = t[4], IsList = true,
                                        CountType = MapType(t[2]), ValueType = MapType(t[3])
                                    });
                                else if (t.Length >= 3)
                                    cur.Props.Add(new PlyProp
                                    {
                                        Name = t[2], IsList = false, ValueType = MapType(t[1])
                                    });
                            }
                            break;
                        case "end_header":
                            headerDone = true;
                            break;
                    }
                    if (headerDone) break;
                }

                if (!headerDone)
                {
                    error = "PLY header not terminated (no end_header).";
                    return null;
                }

                bool ascii = format.StartsWith("ascii", StringComparison.OrdinalIgnoreCase);
                bool big = format.StartsWith("binary_big", StringComparison.OrdinalIgnoreCase);

                // --- Body reader (ascii tokens OR binary stream) ---
                string[] tokens = null;
                int ti = 0;
                int bp = pos;
                if (ascii)
                    tokens = Encoding.ASCII.GetString(bytes, pos, bytes.Length - pos)
                        .Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

                double Read(PlyType ty)
                {
                    if (ascii)
                        return double.Parse(tokens[ti++], CultureInfo.InvariantCulture);
                    return ReadBinary(bytes, ref bp, ty, big);
                }

                var mesh = new ObjMesh();

                foreach (var el in elements)
                {
                    if (el.Count < 0) continue;

                    if (el.Name == "vertex")
                    {
                        int xi = PropIndex(el, "x"), yi = PropIndex(el, "y"), zi = PropIndex(el, "z");
                        int ri = PropIndex(el, "red"), gi = PropIndex(el, "green"), bi = PropIndex(el, "blue");
                        bool hasCol = ri >= 0 && gi >= 0 && bi >= 0;
                        var vals = new double[el.Props.Count];

                        for (int n = 0; n < el.Count; n++)
                        {
                            for (int pi = 0; pi < el.Props.Count; pi++)
                            {
                                var pr = el.Props[pi];
                                if (pr.IsList)
                                {
                                    int c = (int)Read(pr.CountType);
                                    for (int k = 0; k < c; k++) Read(pr.ValueType);
                                    vals[pi] = 0;
                                }
                                else vals[pi] = Read(pr.ValueType);
                            }

                            mesh.Positions.Add(new ObjVec3(
                                xi >= 0 ? (float)vals[xi] : 0f,
                                yi >= 0 ? (float)vals[yi] : 0f,
                                zi >= 0 ? (float)vals[zi] : 0f));

                            if (hasCol)
                                mesh.VertexColors.Add(new ObjVec3(
                                    NormColor(vals[ri], el.Props[ri].ValueType),
                                    NormColor(vals[gi], el.Props[gi].ValueType),
                                    NormColor(vals[bi], el.Props[bi].ValueType)));
                        }
                    }
                    else if (el.Name == "face")
                    {
                        for (int n = 0; n < el.Count; n++)
                        {
                            int[] face = null;
                            foreach (var pr in el.Props)
                            {
                                if (pr.IsList)
                                {
                                    int c = (int)Read(pr.CountType);
                                    var idx = new int[c];
                                    for (int k = 0; k < c; k++) idx[k] = (int)Read(pr.ValueType);
                                    if (face == null) face = idx; // first list = vertex indices
                                }
                                else Read(pr.ValueType);
                            }

                            if (face != null && face.Length >= 3)
                                for (int k = 1; k + 1 < face.Length; k++)
                                    mesh.Triangles.Add(new ObjTriangle
                                    {
                                        P0 = face[0], P1 = face[k], P2 = face[k + 1],
                                        UV0 = -1, UV1 = -1, UV2 = -1, MaterialIdx = -1
                                    });
                        }
                    }
                    else
                    {
                        // Unknown element (edge, material, …) — consume to stay aligned.
                        for (int n = 0; n < el.Count; n++)
                            foreach (var pr in el.Props)
                            {
                                if (pr.IsList)
                                {
                                    int c = (int)Read(pr.CountType);
                                    for (int k = 0; k < c; k++) Read(pr.ValueType);
                                }
                                else Read(pr.ValueType);
                            }
                    }
                }

                if (mesh.Triangles.Count == 0)
                {
                    error = "PLY has no faces (point clouds aren't supported — need a surface mesh).";
                    return null;
                }

                log?.Invoke($"[ply-import] '{Path.GetFileName(path)}': {format}, "
                    + $"{mesh.Positions.Count:N0} verts, {mesh.Triangles.Count:N0} tris, "
                    + $"vertex colours: {(mesh.HasVertexColors ? "yes" : "no")}.");
                return mesh;
            }
            catch (Exception e)
            {
                error = "PLY parse error: " + e.Message;
                return null;
            }
        }

        private static float NormColor(double v, PlyType ty)
        {
            // Float colour channels are already 0..1; integer channels are 0..255.
            if (ty == PlyType.Float32 || ty == PlyType.Float64)
                return (float)Math.Clamp(v, 0.0, 1.0);
            return (float)Math.Clamp(v / 255.0, 0.0, 1.0);
        }

        private static int PropIndex(PlyElement el, string name)
        {
            for (int i = 0; i < el.Props.Count; i++)
                if (el.Props[i].Name == name) return i;
            return -1;
        }

        private static int ParseIntSafe(string s)
            => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;

        private static PlyType MapType(string s)
        {
            switch (s)
            {
                case "char": case "int8": return PlyType.Int8;
                case "uchar": case "uint8": return PlyType.UInt8;
                case "short": case "int16": return PlyType.Int16;
                case "ushort": case "uint16": return PlyType.UInt16;
                case "int": case "int32": return PlyType.Int32;
                case "uint": case "uint32": return PlyType.UInt32;
                case "float": case "float32": return PlyType.Float32;
                case "double": case "float64": return PlyType.Float64;
                default: return PlyType.Float32;
            }
        }

        private static double ReadBinary(byte[] b, ref int p, PlyType ty, bool big)
        {
            switch (ty)
            {
                case PlyType.Int8:    { sbyte v = (sbyte)b[p]; p += 1; return v; }
                case PlyType.UInt8:   { byte v = b[p];         p += 1; return v; }
                case PlyType.Int16:   { var s = Slice(b, p, 2, big); p += 2; return BitConverter.ToInt16(s, 0); }
                case PlyType.UInt16:  { var s = Slice(b, p, 2, big); p += 2; return BitConverter.ToUInt16(s, 0); }
                case PlyType.Int32:   { var s = Slice(b, p, 4, big); p += 4; return BitConverter.ToInt32(s, 0); }
                case PlyType.UInt32:  { var s = Slice(b, p, 4, big); p += 4; return BitConverter.ToUInt32(s, 0); }
                case PlyType.Float32: { var s = Slice(b, p, 4, big); p += 4; return BitConverter.ToSingle(s, 0); }
                case PlyType.Float64: { var s = Slice(b, p, 8, big); p += 8; return BitConverter.ToDouble(s, 0); }
                default: throw new InvalidDataException("Unknown PLY property type.");
            }
        }

        // Copy n bytes; reverse for big-endian so BitConverter (little-endian on
        // every platform we run on) reads them correctly.
        private static byte[] Slice(byte[] b, int p, int n, bool big)
        {
            var s = new byte[n];
            Array.Copy(b, p, s, 0, n);
            if (big) Array.Reverse(s);
            return s;
        }
    }
}
