using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace AutomaticChiselling
{
    /// <summary>
    /// glTF 2.0 / GLB parser → <see cref="ObjMesh"/>. Handles both the text
    /// ".gltf" form (with external or data-URI buffers) and the binary ".glb"
    /// container (JSON chunk + BIN chunk). Reads POSITION, TEXCOORD_0 and
    /// COLOR_0 vertex attributes, indexed or non-indexed primitives, and the
    /// PBR base colour (baseColorFactor → flat Kd, baseColorTexture → MapKdPath).
    /// Node transforms are applied so multi-part scenes voxelize in their
    /// assembled pose. Embedded textures (data URI or bufferView image) are
    /// written to a temp file so the SkiaSharp-based voxelizer can decode them by
    /// path like every other format.
    /// </summary>
    public static class GltfParser
    {
        // glTF component types.
        private const int CT_BYTE = 5120;
        private const int CT_UBYTE = 5121;
        private const int CT_SHORT = 5122;
        private const int CT_USHORT = 5123;
        private const int CT_UINT = 5125;
        private const int CT_FLOAT = 5126;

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
                byte[] fileBytes = File.ReadAllBytes(path);
                bool isGlb = fileBytes.Length >= 4
                    && fileBytes[0] == (byte)'g' && fileBytes[1] == (byte)'l'
                    && fileBytes[2] == (byte)'T' && fileBytes[3] == (byte)'F';

                string json;
                byte[] glbBin = null;
                if (isGlb)
                {
                    if (!ReadGlb(fileBytes, out json, out glbBin, out error)) return null;
                }
                else
                {
                    json = Encoding.UTF8.GetString(fileBytes);
                }

                var root = JObject.Parse(json);
                string baseDir = Path.GetDirectoryName(path) ?? ".";

                // --- Load all buffers into memory (GLB chunk, data URIs, files). ---
                var buffers = LoadBuffers(root, baseDir, glbBin, out error);
                if (buffers == null) return null;

                var bufferViews = (JArray)root["bufferViews"] ?? new JArray();
                var accessors = (JArray)root["accessors"] ?? new JArray();

                var mesh = new ObjMesh();

                // --- Materials (must be built before primitives reference them). ---
                BuildMaterials(root, baseDir, buffers, bufferViews, mesh, path, log);

                // --- Walk the scene graph applying node transforms. ---
                var nodes = (JArray)root["nodes"] ?? new JArray();
                var meshesJson = (JArray)root["meshes"] ?? new JArray();
                var sceneNodes = GetSceneRootNodes(root, nodes);

                bool anyVertexColor = false;
                var vcols = new List<ObjVec3>(); // parallel to mesh.Positions

                foreach (int rootNode in sceneNodes)
                    WalkNode(rootNode, Mat4.Identity, nodes, meshesJson, accessors,
                             bufferViews, buffers, mesh, vcols, ref anyVertexColor, log);

                if (mesh.Triangles.Count == 0)
                {
                    error = "glTF has no triangle geometry (only points/lines or empty scene).";
                    return null;
                }

                if (anyVertexColor && vcols.Count == mesh.Positions.Count)
                    mesh.VertexColors.AddRange(vcols);

                log?.Invoke($"[gltf-import] '{Path.GetFileName(path)}': {(isGlb ? "GLB" : "glTF")}, "
                    + $"{mesh.Positions.Count:N0} verts, {mesh.Triangles.Count:N0} tris, "
                    + $"{mesh.Materials.Count} material(s), "
                    + $"vertex colours: {(mesh.HasVertexColors ? "yes" : "no")}.");
                return mesh;
            }
            catch (Exception e)
            {
                error = "glTF parse error: " + e.Message;
                return null;
            }
        }

        // ---------------------------------------------------------------- GLB

        private static bool ReadGlb(byte[] b, out string json, out byte[] bin, out string error)
        {
            json = null; bin = null; error = null;
            if (b.Length < 12)
            {
                error = "GLB too small (no header).";
                return false;
            }
            uint version = BitConverter.ToUInt32(b, 4);
            if (version != 2)
            {
                error = "Unsupported GLB version " + version + " (only glTF 2.0 is supported).";
                return false;
            }

            int pos = 12;
            while (pos + 8 <= b.Length)
            {
                uint chunkLen = BitConverter.ToUInt32(b, pos);
                uint chunkType = BitConverter.ToUInt32(b, pos + 4);
                pos += 8;
                if (pos + chunkLen > b.Length) break;

                if (chunkType == 0x4E4F534A) // "JSON"
                    json = Encoding.UTF8.GetString(b, pos, (int)chunkLen);
                else if (chunkType == 0x004E4942) // "BIN\0"
                {
                    bin = new byte[chunkLen];
                    Array.Copy(b, pos, bin, 0, (int)chunkLen);
                }
                pos += (int)chunkLen;
                // chunks are 4-byte aligned, but padding is included in chunkLen.
            }

            if (json == null)
            {
                error = "GLB has no JSON chunk.";
                return false;
            }
            return true;
        }

        // ------------------------------------------------------------ buffers

        private static byte[][] LoadBuffers(JObject root, string baseDir, byte[] glbBin, out string error)
        {
            error = null;
            var arr = (JArray)root["buffers"] ?? new JArray();
            var result = new byte[arr.Count][];
            for (int i = 0; i < arr.Count; i++)
            {
                string uri = (string)arr[i]["uri"];
                if (string.IsNullOrEmpty(uri))
                {
                    // GLB binary chunk (only buffer 0 may omit uri).
                    if (glbBin == null)
                    {
                        error = $"Buffer {i} has no uri and there is no GLB binary chunk.";
                        return null;
                    }
                    result[i] = glbBin;
                }
                else if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    result[i] = DecodeDataUri(uri);
                    if (result[i] == null)
                    {
                        error = $"Buffer {i} has an unreadable data URI.";
                        return null;
                    }
                }
                else
                {
                    string file = Path.Combine(baseDir, Uri.UnescapeDataString(uri));
                    if (!File.Exists(file))
                    {
                        error = $"External buffer not found: {uri}";
                        return null;
                    }
                    result[i] = File.ReadAllBytes(file);
                }
            }
            return result;
        }

        private static byte[] DecodeDataUri(string uri)
        {
            int comma = uri.IndexOf(',');
            if (comma < 0) return null;
            string meta = uri.Substring(5, comma - 5); // between "data:" and ","
            string payload = uri.Substring(comma + 1);
            if (meta.EndsWith("base64", StringComparison.OrdinalIgnoreCase))
            {
                try { return Convert.FromBase64String(payload); }
                catch { return null; }
            }
            return Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
        }

        // ---------------------------------------------------------- accessors

        /// <summary>Reads an accessor as a flat float array (count × components).</summary>
        private static float[] ReadAccessorFloats(int accessorIdx, JArray accessors,
            JArray bufferViews, byte[][] buffers, out int components, out int count)
        {
            components = 0; count = 0;
            if (accessorIdx < 0 || accessorIdx >= accessors.Count) return null;
            var acc = accessors[accessorIdx];

            int compType = (int)acc["componentType"];
            count = (int)acc["count"];
            string type = (string)acc["type"];
            bool normalized = acc["normalized"] != null && (bool)acc["normalized"];
            components = ComponentCount(type);

            int accByteOffset = acc["byteOffset"] != null ? (int)acc["byteOffset"] : 0;
            if (acc["bufferView"] == null)
            {
                // Sparse-only or zero-initialized accessor — return zeros.
                return new float[count * components];
            }

            int bvIdx = (int)acc["bufferView"];
            var bv = bufferViews[bvIdx];
            int buffer = (int)bv["buffer"];
            int bvByteOffset = bv["byteOffset"] != null ? (int)bv["byteOffset"] : 0;
            int stride = bv["byteStride"] != null ? (int)bv["byteStride"] : 0;

            byte[] data = buffers[buffer];
            int compSize = ComponentSize(compType);
            int elemSize = compSize * components;
            if (stride == 0) stride = elemSize;

            var outArr = new float[count * components];
            int basePos = bvByteOffset + accByteOffset;
            for (int e = 0; e < count; e++)
            {
                int p = basePos + e * stride;
                for (int c = 0; c < components; c++)
                {
                    int o = p + c * compSize;
                    outArr[e * components + c] = ReadComponentFloat(data, o, compType, normalized);
                }
            }
            return outArr;
        }

        /// <summary>Reads an index accessor as an int array.</summary>
        private static int[] ReadIndices(int accessorIdx, JArray accessors,
            JArray bufferViews, byte[][] buffers)
        {
            if (accessorIdx < 0 || accessorIdx >= accessors.Count) return null;
            var acc = accessors[accessorIdx];
            int compType = (int)acc["componentType"];
            int count = (int)acc["count"];
            int accByteOffset = acc["byteOffset"] != null ? (int)acc["byteOffset"] : 0;
            int bvIdx = (int)acc["bufferView"];
            var bv = bufferViews[bvIdx];
            int buffer = (int)bv["buffer"];
            int bvByteOffset = bv["byteOffset"] != null ? (int)bv["byteOffset"] : 0;
            byte[] data = buffers[buffer];
            int compSize = ComponentSize(compType);
            int basePos = bvByteOffset + accByteOffset;

            var outArr = new int[count];
            for (int e = 0; e < count; e++)
            {
                int o = basePos + e * compSize;
                switch (compType)
                {
                    case CT_UBYTE: outArr[e] = data[o]; break;
                    case CT_USHORT: outArr[e] = BitConverter.ToUInt16(data, o); break;
                    case CT_UINT: outArr[e] = (int)BitConverter.ToUInt32(data, o); break;
                    default: outArr[e] = data[o]; break;
                }
            }
            return outArr;
        }

        private static float ReadComponentFloat(byte[] data, int o, int compType, bool normalized)
        {
            switch (compType)
            {
                case CT_FLOAT: return BitConverter.ToSingle(data, o);
                case CT_UBYTE: return normalized ? data[o] / 255f : data[o];
                case CT_BYTE: { sbyte v = (sbyte)data[o]; return normalized ? Math.Max(v / 127f, -1f) : v; }
                case CT_USHORT: { ushort v = BitConverter.ToUInt16(data, o); return normalized ? v / 65535f : v; }
                case CT_SHORT: { short v = BitConverter.ToInt16(data, o); return normalized ? Math.Max(v / 32767f, -1f) : v; }
                case CT_UINT: return BitConverter.ToUInt32(data, o);
                default: return 0f;
            }
        }

        private static int ComponentCount(string type)
        {
            switch (type)
            {
                case "SCALAR": return 1;
                case "VEC2": return 2;
                case "VEC3": return 3;
                case "VEC4": return 4;
                case "MAT2": return 4;
                case "MAT3": return 9;
                case "MAT4": return 16;
                default: return 1;
            }
        }

        private static int ComponentSize(int compType)
        {
            switch (compType)
            {
                case CT_BYTE: case CT_UBYTE: return 1;
                case CT_SHORT: case CT_USHORT: return 2;
                case CT_UINT: case CT_FLOAT: return 4;
                default: return 1;
            }
        }

        // --------------------------------------------------------- materials

        private static void BuildMaterials(JObject root, string baseDir, byte[][] buffers,
            JArray bufferViews, ObjMesh mesh, string gltfPath, Action<string> log)
        {
            var materials = (JArray)root["materials"];
            if (materials == null) return;

            var images = (JArray)root["images"] ?? new JArray();
            var textures = (JArray)root["textures"] ?? new JArray();

            foreach (var mat in materials)
            {
                var om = new ObjMaterial { Name = (string)mat["name"] ?? "material" };
                var pbr = mat["pbrMetallicRoughness"];
                if (pbr != null)
                {
                    var bcf = (JArray)pbr["baseColorFactor"];
                    if (bcf != null && bcf.Count >= 3)
                    {
                        om.KdR = (float)bcf[0];
                        om.KdG = (float)bcf[1];
                        om.KdB = (float)bcf[2];
                        if (bcf.Count >= 4) om.Dissolve = Math.Clamp((float)bcf[3], 0f, 1f);
                    }

                    var bct = pbr["baseColorTexture"];
                    if (bct != null && bct["index"] != null)
                    {
                        int texIdx = (int)bct["index"];
                        if (texIdx >= 0 && texIdx < textures.Count && textures[texIdx]["source"] != null)
                        {
                            int imgIdx = (int)textures[texIdx]["source"];
                            om.MapKdPath = ResolveImage(imgIdx, images, baseDir, buffers,
                                                        bufferViews, gltfPath, log);
                        }
                    }
                }

                // alphaMode MASK/BLEND with low base alpha → treat as transparent helper.
                string alphaMode = (string)mat["alphaMode"];
                if (alphaMode == "BLEND" && om.Dissolve < 0.1f)
                {
                    // already low; voxelizer skips it
                }

                mesh.Materials.Add(om);
            }
        }

        /// <summary>
        /// Returns an on-disk path for a glTF image. External-file images resolve
        /// relative to the glTF; embedded images (data URI or bufferView) are
        /// written to a temp file so the texture decoder can read them by path.
        /// </summary>
        private static string ResolveImage(int imgIdx, JArray images, string baseDir,
            byte[][] buffers, JArray bufferViews, string gltfPath, Action<string> log)
        {
            if (imgIdx < 0 || imgIdx >= images.Count) return null;
            var img = images[imgIdx];

            string uri = (string)img["uri"];
            if (!string.IsNullOrEmpty(uri))
            {
                if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] bytes = DecodeDataUri(uri);
                    string ext = uri.Contains("image/jpeg") ? ".jpg" : ".png";
                    return WriteTempTexture(bytes, gltfPath, imgIdx, ext, log);
                }
                string file = Path.Combine(baseDir, Uri.UnescapeDataString(uri));
                if (File.Exists(file)) return file;
                log?.Invoke($"[gltf-import] image {imgIdx} '{uri}' not found on disk.");
                return null;
            }

            // Embedded via bufferView (typical for GLB).
            if (img["bufferView"] != null)
            {
                int bvIdx = (int)img["bufferView"];
                var bv = bufferViews[bvIdx];
                int buffer = (int)bv["buffer"];
                int off = bv["byteOffset"] != null ? (int)bv["byteOffset"] : 0;
                int len = (int)bv["byteLength"];
                var bytes = new byte[len];
                Array.Copy(buffers[buffer], off, bytes, 0, len);
                string mime = (string)img["mimeType"] ?? "";
                string ext = mime.Contains("jpeg") ? ".jpg" : ".png";
                return WriteTempTexture(bytes, gltfPath, imgIdx, ext, log);
            }
            return null;
        }

        private static string WriteTempTexture(byte[] bytes, string gltfPath, int imgIdx,
            string ext, Action<string> log)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "autochisel_gltf_tex");
                Directory.CreateDirectory(dir);
                // Key by source file name + image index so re-imports reuse the file
                // and different models don't collide.
                string stem = Path.GetFileNameWithoutExtension(gltfPath);
                string outPath = Path.Combine(dir, $"{stem}_img{imgIdx}{ext}");
                File.WriteAllBytes(outPath, bytes);
                return outPath;
            }
            catch (Exception e)
            {
                log?.Invoke($"[gltf-import] failed to write embedded texture {imgIdx}: {e.Message}");
                return null;
            }
        }

        // --------------------------------------------------------- scene walk

        private static List<int> GetSceneRootNodes(JObject root, JArray nodes)
        {
            var scenes = (JArray)root["scenes"];
            int sceneIdx = root["scene"] != null ? (int)root["scene"] : 0;
            var result = new List<int>();
            if (scenes != null && sceneIdx >= 0 && sceneIdx < scenes.Count)
            {
                var sn = (JArray)scenes[sceneIdx]["nodes"];
                if (sn != null)
                    foreach (var n in sn) result.Add((int)n);
            }
            // No scenes block — fall back to walking every node as a root.
            if (result.Count == 0)
                for (int i = 0; i < nodes.Count; i++) result.Add(i);
            return result;
        }

        private static void WalkNode(int nodeIdx, Mat4 parent, JArray nodes, JArray meshesJson,
            JArray accessors, JArray bufferViews, byte[][] buffers, ObjMesh mesh,
            List<ObjVec3> vcols, ref bool anyVertexColor, Action<string> log)
        {
            if (nodeIdx < 0 || nodeIdx >= nodes.Count) return;
            var node = nodes[nodeIdx];

            Mat4 local = NodeLocalMatrix(node);
            Mat4 world = Mat4.Multiply(parent, local);

            if (node["mesh"] != null)
            {
                int meshIdx = (int)node["mesh"];
                if (meshIdx >= 0 && meshIdx < meshesJson.Count)
                    AppendMesh(meshesJson[meshIdx], world, accessors, bufferViews, buffers,
                               mesh, vcols, ref anyVertexColor);
            }

            var children = (JArray)node["children"];
            if (children != null)
                foreach (var c in children)
                    WalkNode((int)c, world, nodes, meshesJson, accessors, bufferViews,
                             buffers, mesh, vcols, ref anyVertexColor, log);
        }

        private static void AppendMesh(JToken meshJson, Mat4 world, JArray accessors,
            JArray bufferViews, byte[][] buffers, ObjMesh mesh, List<ObjVec3> vcols,
            ref bool anyVertexColor)
        {
            var primitives = (JArray)meshJson["primitives"];
            if (primitives == null) return;

            foreach (var prim in primitives)
            {
                // mode 4 == TRIANGLES (default). Skip points/lines/strips/fans we
                // can't trivially triangulate.
                int mode = prim["mode"] != null ? (int)prim["mode"] : 4;
                if (mode != 4) continue;

                var attribs = prim["attributes"];
                if (attribs == null || attribs["POSITION"] == null) continue;

                int posAcc = (int)attribs["POSITION"];
                float[] pos = ReadAccessorFloats(posAcc, accessors, bufferViews, buffers,
                                                 out int posComp, out int vcount);
                if (pos == null || posComp < 3) continue;

                float[] uv = null;
                if (attribs["TEXCOORD_0"] != null)
                    uv = ReadAccessorFloats((int)attribs["TEXCOORD_0"], accessors,
                                            bufferViews, buffers, out _, out _);

                float[] col = null;
                int colComp = 0;
                if (attribs["COLOR_0"] != null)
                    col = ReadAccessorFloats((int)attribs["COLOR_0"], accessors,
                                             bufferViews, buffers, out colComp, out _);

                int matIdx = prim["material"] != null ? (int)prim["material"] : -1;

                // Base offsets into the unified mesh.
                int basePos = mesh.Positions.Count;
                int baseUv = mesh.UVs.Count;

                // Append transformed positions + UVs + colours (lockstep with pos).
                for (int v = 0; v < vcount; v++)
                {
                    float x = pos[v * posComp];
                    float y = pos[v * posComp + 1];
                    float z = pos[v * posComp + 2];
                    Mat4.TransformPoint(world, ref x, ref y, ref z);
                    mesh.Positions.Add(new ObjVec3(x, y, z));

                    if (uv != null)
                        // glTF V is top-down; the voxelizer's sampler flips V (OBJ
                        // convention), so pre-flip here to cancel that out.
                        mesh.UVs.Add(new ObjVec2(uv[v * 2], 1f - uv[v * 2 + 1]));

                    if (col != null && colComp >= 3)
                    {
                        vcols.Add(new ObjVec3(col[v * colComp], col[v * colComp + 1], col[v * colComp + 2]));
                        anyVertexColor = true;
                    }
                    else vcols.Add(new ObjVec3(1f, 1f, 1f)); // keep parallel to Positions
                }

                // Indices (or implicit 0,1,2,…).
                int[] indices;
                if (prim["indices"] != null)
                    indices = ReadIndices((int)prim["indices"], accessors, bufferViews, buffers);
                else
                {
                    indices = new int[vcount];
                    for (int i = 0; i < vcount; i++) indices[i] = i;
                }

                bool hasUv = uv != null;
                for (int t = 0; t + 2 < indices.Length; t += 3)
                {
                    int a = indices[t], b = indices[t + 1], c = indices[t + 2];
                    mesh.Triangles.Add(new ObjTriangle
                    {
                        P0 = basePos + a, P1 = basePos + b, P2 = basePos + c,
                        UV0 = hasUv ? baseUv + a : -1,
                        UV1 = hasUv ? baseUv + b : -1,
                        UV2 = hasUv ? baseUv + c : -1,
                        MaterialIdx = matIdx
                    });
                }
            }
        }

        // ------------------------------------------------------------ matrix

        private static Mat4 NodeLocalMatrix(JToken node)
        {
            var m = (JArray)node["matrix"];
            if (m != null && m.Count == 16)
            {
                var e = new float[16];
                for (int i = 0; i < 16; i++) e[i] = (float)m[i];
                return new Mat4(e); // glTF matrices are column-major
            }

            Mat4 result = Mat4.Identity;
            var t = (JArray)node["translation"];
            var r = (JArray)node["rotation"];
            var s = (JArray)node["scale"];

            // T * R * S
            if (s != null && s.Count == 3)
                result = Mat4.Multiply(result, Mat4.Scale((float)s[0], (float)s[1], (float)s[2]));
            if (r != null && r.Count == 4)
                result = Mat4.Multiply(Mat4.FromQuaternion(
                    (float)r[0], (float)r[1], (float)r[2], (float)r[3]), result);
            if (t != null && t.Count == 3)
                result = Mat4.Multiply(Mat4.Translate(
                    (float)t[0], (float)t[1], (float)t[2]), result);
            return result;
        }

        /// <summary>Column-major 4×4 matrix (glTF convention).</summary>
        private struct Mat4
        {
            // m[col*4 + row]
            public float[] M;
            public Mat4(float[] m) { M = m; }

            public static Mat4 Identity => new Mat4(new float[]
                { 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1 });

            public static Mat4 Translate(float x, float y, float z) => new Mat4(new float[]
                { 1,0,0,0, 0,1,0,0, 0,0,1,0, x,y,z,1 });

            public static Mat4 Scale(float x, float y, float z) => new Mat4(new float[]
                { x,0,0,0, 0,y,0,0, 0,0,z,0, 0,0,0,1 });

            public static Mat4 FromQuaternion(float x, float y, float z, float w)
            {
                float n = (float)Math.Sqrt(x * x + y * y + z * z + w * w);
                if (n > 1e-8f) { x /= n; y /= n; z /= n; w /= n; }
                float xx = x * x, yy = y * y, zz = z * z;
                float xy = x * y, xz = x * z, yz = y * z;
                float wx = w * x, wy = w * y, wz = w * z;
                return new Mat4(new float[]
                {
                    1 - 2*(yy+zz), 2*(xy+wz),     2*(xz-wy),     0,
                    2*(xy-wz),     1 - 2*(xx+zz), 2*(yz+wx),     0,
                    2*(xz+wy),     2*(yz-wx),     1 - 2*(xx+yy), 0,
                    0,             0,             0,             1
                });
            }

            public static Mat4 Multiply(Mat4 a, Mat4 b)
            {
                var r = new float[16];
                for (int col = 0; col < 4; col++)
                    for (int row = 0; row < 4; row++)
                    {
                        float sum = 0;
                        for (int k = 0; k < 4; k++)
                            sum += a.M[k * 4 + row] * b.M[col * 4 + k];
                        r[col * 4 + row] = sum;
                    }
                return new Mat4(r);
            }

            public static void TransformPoint(Mat4 m, ref float x, ref float y, ref float z)
            {
                float nx = m.M[0] * x + m.M[4] * y + m.M[8] * z + m.M[12];
                float ny = m.M[1] * x + m.M[5] * y + m.M[9] * z + m.M[13];
                float nz = m.M[2] * x + m.M[6] * y + m.M[10] * z + m.M[14];
                x = nx; y = ny; z = nz;
            }
        }
    }
}
