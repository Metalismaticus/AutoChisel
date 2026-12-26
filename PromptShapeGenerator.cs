using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AutomaticChiselling
{
    /// <summary>One validation message tied to a source line (1-based, 0 = whole program).</summary>
    public class PromptIssue
    {
        public int Line;
        public string Message;

        public PromptIssue(int line, string message)
        {
            Line = line;
            Message = message;
        }
    }

    /// <summary>Per-palette-color voxel count after a successful build.</summary>
    public class PromptColorUsage
    {
        public string Name;
        public byte R, G, B;
        public int Voxels;
    }

    public class PromptStats
    {
        public int SizeX, SizeY, SizeZ;
        public int FilledVoxels;
        public bool HasBounds;
        public int MinX, MinY, MinZ, MaxX, MaxY, MaxZ;
        public int DeclaredColors;
        public int UsedColors;
        public int Commands;
        public int AddCommands;
        public int SubtractCommands;
        public int MirrorCommands;
        public long Work;
        public long WorkLimit;
        public int ExposedFaces;
        public List<PromptColorUsage> ColorUsage = new List<PromptColorUsage>();
    }

    public class PromptBuildResult
    {
        public GeneratedShape Shape;
        public List<PromptIssue> Errors = new List<PromptIssue>();
        public List<PromptIssue> Warnings = new List<PromptIssue>();
        public PromptStats Stats = new PromptStats();

        public bool Ok { get { return Errors.Count == 0 && Shape != null; } }
    }

    /// <summary>
    /// Safe interpreter for compact voxel geometry commands. It never executes
    /// user code: a strict line parser validates tokens, grid bounds, palette
    /// references and work/volume budgets, then rasterizes primitives into a
    /// regular GeneratedShape (Voxels[x,y,z], Y up, 0 = empty, 1..255 = palette).
    ///
    /// Grammar (one command per line, keywords case-insensitive, // comments):
    ///   size X Y Z                         (must be first, once)
    ///   color NAME #RRGGBB                 (declared before use)
    ///   +box X0 Y0 Z0 X1 Y1 Z1 COLOR       inclusive bounds
    ///   +shell X0 Y0 Z0 X1 Y1 Z1 T COLOR   hollow box, wall thickness T
    ///   +sphere CX CY CZ R COLOR
    ///   +ellipsoid CX CY CZ RX RY RZ COLOR
    ///   +cylinder X Y0 Z R H COLOR         vertical, Y0..Y0+H-1
    ///   +capsule X0 Y0 Z0 X1 Y1 Z1 R COLOR segment + radius
    ///   +cone X Y0 Z R0 R1 H COLOR         vertical frustum, R0 at base
    ///   mirror X|Y|Z PLANE                 copies current voxels across plane
    /// Any "+" primitive may be written as "-" (same args, no COLOR) to carve.
    /// </summary>
    public static class PromptShapeGenerator
    {
        public const int MaxDimension = 96;
        public const int MaxGridVolume = 400000;
        public const int MaxSourceChars = 64000;
        public const int MaxLines = 600;
        public const int MaxCommands = 500;
        public const int MaxColors = 96;
        public const long MaxWork = 8000000;

        private const int MaxReportedErrors = 24;
        private static readonly string[] Axes = { "x", "y", "z" };

        private sealed class RawStatement
        {
            public int Line;
            public string Kind; // size, color, op
            public string Primitive;
            public bool Subtract;
            public string ColorName;
            public int[] Ints = new int[0];
            public bool AxisX, AxisY, AxisZ;
            public string Name;
            public byte R, G, B;
        }

        private sealed class ResolvedOp
        {
            public int Line;
            public string Primitive;
            public bool Subtract;
            public int ColorIndex;
            public int[] I; // parsed ints in command order
            public int Bx0, Bx1, By0, By1, Bz0, Bz1; // clipped bbox for rasterization
        }

        public static PromptBuildResult Build(string source)
        {
            var result = new PromptBuildResult();
            if (string.IsNullOrWhiteSpace(source))
            {
                result.Errors.Add(new PromptIssue(0, "Пустая программа: добавьте size, цвета и фигуры."));
                return result;
            }
            if (source.Length > MaxSourceChars)
            {
                result.Errors.Add(new PromptIssue(0, "Программа слишком длинная (лимит " + MaxSourceChars + " символов)."));
                return result;
            }

            List<RawStatement> statements;
            if (!Parse(source, result, out statements))
                return result;

            int sizeX = 0, sizeY = 0, sizeZ = 0;
            var palette = new byte[256][];
            var paletteNames = new List<string>();
            var colorLine = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var colorIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var ops = new List<ResolvedOp>();
            long work = 0;
            bool workExceeded = false;
            int commandCount = 0;
            bool commandExceeded = false;
            bool colorExceeded = false;

            if (statements.Count == 0)
            {
                result.Errors.Add(new PromptIssue(0, "Пустая программа: добавьте size, цвета и фигуры."));
                return result;
            }

            // Size must be the first statement and appear once.
            if (statements[0].Kind != "size")
            {
                result.Errors.Add(new PromptIssue(statements[0].Line, "Первой командой должна быть size X Y Z."));
                return result;
            }
            RawStatement sizeStmt = statements[0];
            bool sizeOk = true;
            sizeX = sizeStmt.Ints[0]; sizeY = sizeStmt.Ints[1]; sizeZ = sizeStmt.Ints[2];
            if (sizeX < 1 || sizeX > MaxDimension || sizeY < 1 || sizeY > MaxDimension || sizeZ < 1 || sizeZ > MaxDimension)
            {
                result.Errors.Add(new PromptIssue(sizeStmt.Line,
                    "Размеры сетки должны быть от 1 до " + MaxDimension + " (получено " + sizeX + " " + sizeY + " " + sizeZ + ")."));
                sizeOk = false;
            }
            if (sizeOk && (long)sizeX * sizeY * sizeZ > MaxGridVolume)
            {
                result.Errors.Add(new PromptIssue(sizeStmt.Line,
                    "Объём сетки " + ((long)sizeX * sizeY * sizeZ) + " превышает лимит " + MaxGridVolume + " вокселей."));
                sizeOk = false;
            }
            if (!sizeOk) return result;

            for (int si = 1; si < statements.Count; si++)
            {
                RawStatement st = statements[si];
                if (st.Kind == "size")
                {
                    result.Errors.Add(new PromptIssue(st.Line, "size можно указать только один раз, первой строкой."));
                    continue;
                }
                if (st.Kind == "color")
                {
                    if (colorExceeded) continue;
                    if (colorLine.ContainsKey(st.Name))
                    {
                        result.Errors.Add(new PromptIssue(st.Line, "Цвет '" + st.Name + "' уже объявлен в строке " + colorLine[st.Name] + "."));
                        continue;
                    }
                    if (paletteNames.Count >= MaxColors)
                    {
                        result.Errors.Add(new PromptIssue(st.Line, "Превышен лимит палитры: не более " + MaxColors + " цветов."));
                        colorExceeded = true;
                        continue;
                    }
                    int idx = paletteNames.Count + 1;
                    palette[idx] = new byte[] { st.R, st.G, st.B, 255 };
                    paletteNames.Add(st.Name.ToLowerInvariant());
                    colorLine[st.Name] = st.Line;
                    colorIndex[st.Name] = idx;
                    continue;
                }

                // Operation statement
                if (!commandExceeded)
                {
                    commandCount++;
                    if (commandCount > MaxCommands)
                    {
                        result.Errors.Add(new PromptIssue(st.Line, "Превышен лимит операций: не более " + MaxCommands + " фигур и зеркал."));
                        commandExceeded = true;
                        continue;
                    }
                }
                if (commandExceeded) continue;

                if (st.Primitive == "mirror")
                {
                    int axis = st.AxisX ? 0 : (st.AxisY ? 1 : 2);
                    int plane = st.Ints[0];
                    int dim = axis == 0 ? sizeX : (axis == 1 ? sizeY : sizeZ);
                    if (plane < 0 || plane >= dim)
                    {
                        result.Errors.Add(new PromptIssue(st.Line,
                            "mirror: плоскость " + (axis == 0 ? "X" : (axis == 1 ? "Y" : "Z")) + "=" + plane + " вне сетки 0.." + (dim - 1) + "."));
                        continue;
                    }
                    long inc = (long)sizeX * sizeY * sizeZ;
                    if (!workExceeded && work + inc > MaxWork)
                    {
                        result.Errors.Add(new PromptIssue(st.Line, "Превышен лимит работы (" + MaxWork + " проверяемых ячеек). Уменьшите сетку или число крупных фигур."));
                        workExceeded = true;
                        continue;
                    }
                    work += inc;
                    ops.Add(new ResolvedOp { Line = st.Line, Primitive = "mirror", I = new[] { axis, plane } });
                    continue;
                }

                int colorIdx = 0;
                if (!st.Subtract)
                {
                    if (!colorIndex.TryGetValue(st.ColorName, out colorIdx))
                    {
                        result.Errors.Add(new PromptIssue(st.Line, "Неизвестный цвет '" + st.ColorName + "': объявите его строкой color " + st.ColorName + " #RRGGBB."));
                        continue;
                    }
                }

                long opWork;
                ResolvedOp op;
                string err = ValidateAndPrepareOp(st, sizeX, sizeY, sizeZ, out op, out opWork);
                if (err != null)
                {
                    result.Errors.Add(new PromptIssue(st.Line, err));
                    continue;
                }
                op.ColorIndex = colorIdx;
                if (!workExceeded && work + opWork > MaxWork)
                {
                    result.Errors.Add(new PromptIssue(st.Line, "Превышен лимит работы (" + MaxWork + " проверяемых ячеек). Уменьшите сетку или число крупных фигур."));
                    workExceeded = true;
                    continue;
                }
                work += opWork;
                ops.Add(op);
            }

            if (result.Errors.Count > 0)
                return FinishErrors(result);

            if (ops.Count == 0)
            {
                result.Errors.Add(new PromptIssue(0, "В программе нет ни одной фигуры (+ или -)."));
                return FinishErrors(result);
            }

            // Apply operations in order.
            var voxels = new byte[sizeX, sizeY, sizeZ];
            foreach (ResolvedOp op in ops)
                Apply(op, voxels, sizeX, sizeY, sizeZ);

            // Statistics and bounds.
            var stats = new PromptStats
            {
                SizeX = sizeX, SizeY = sizeY, SizeZ = sizeZ,
                DeclaredColors = paletteNames.Count,
                Commands = ops.Count,
                Work = work,
                WorkLimit = MaxWork
            };
            var usage = new int[256];
            int filled = 0;
            int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
            int maxX = -1, maxY = -1, maxZ = -1;
            int faces = 0;
            for (int x = 0; x < sizeX; x++)
                for (int y = 0; y < sizeY; y++)
                    for (int z = 0; z < sizeZ; z++)
                    {
                        byte c = voxels[x, y, z];
                        if (c == 0) continue;
                        filled++;
                        usage[c]++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                        if (z < minZ) minZ = z;
                        if (z > maxZ) maxZ = z;
                        if (x == 0 || voxels[x - 1, y, z] == 0) faces++;
                        if (x == sizeX - 1 || voxels[x + 1, y, z] == 0) faces++;
                        if (y == 0 || voxels[x, y - 1, z] == 0) faces++;
                        if (y == sizeY - 1 || voxels[x, y + 1, z] == 0) faces++;
                        if (z == 0 || voxels[x, y, z - 1] == 0) faces++;
                        if (z == sizeZ - 1 || voxels[x, y, z + 1] == 0) faces++;
                    }

            foreach (ResolvedOp op in ops)
            {
                if (op.Primitive == "mirror") { stats.MirrorCommands++; continue; }
                if (op.Subtract) stats.SubtractCommands++; else stats.AddCommands++;
            }

            if (filled == 0)
            {
                result.Errors.Add(new PromptIssue(ops[ops.Count - 1].Line, "Модель пуста: после вычитаний не осталось ни одного вокселя."));
                return FinishErrors(result);
            }

            stats.FilledVoxels = filled;
            stats.HasBounds = true;
            stats.MinX = minX; stats.MinY = minY; stats.MinZ = minZ;
            stats.MaxX = maxX; stats.MaxY = maxY; stats.MaxZ = maxZ;
            stats.ExposedFaces = faces;
            for (int i = 0; i < paletteNames.Count; i++)
            {
                int idx = i + 1;
                if (usage[idx] == 0)
                {
                    result.Warnings.Add(new PromptIssue(colorLine[paletteNames[i]], "Цвет '" + paletteNames[i] + "' объявлен, но не использован."));
                }
                else
                {
                    byte[] c = palette[idx];
                    stats.ColorUsage.Add(new PromptColorUsage { Name = paletteNames[i], R = c[0], G = c[1], B = c[2], Voxels = usage[idx] });
                }
            }
            stats.UsedColors = stats.ColorUsage.Count;
            result.Stats = stats;

            // Compact palette: keep original indices (voxels already reference them).
            var shape = new GeneratedShape { Voxels = voxels, Palette = palette };
            result.Shape = shape;
            return result;
        }

        private static PromptBuildResult FinishErrors(PromptBuildResult result)
        {
            if (result.Errors.Count > MaxReportedErrors)
            {
                int extra = result.Errors.Count - MaxReportedErrors;
                result.Errors.RemoveRange(MaxReportedErrors, extra);
                result.Errors.Add(new PromptIssue(0, "…и ещё " + extra + " ошибок."));
            }
            return result;
        }

        private static bool Parse(string source, PromptBuildResult result, out List<RawStatement> statements)
        {
            statements = new List<RawStatement>();
            string[] lines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (lines.Length > MaxLines)
            {
                result.Errors.Add(new PromptIssue(0, "Слишком много строк: лимит " + MaxLines + "."));
                return false;
            }
            int syntaxErrors = 0;
            for (int li = 0; li < lines.Length; li++)
            {
                int lineNo = li + 1;
                string text = lines[li];
                int comment = text.IndexOf("//", StringComparison.Ordinal);
                if (comment >= 0) text = text.Substring(0, comment);
                text = text.Trim();
                if (text.Length == 0) continue;
                string[] tok = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                string head = tok[0];
                string lowerHead = head.ToLowerInvariant();

                if (lowerHead == "size")
                {
                    int[] nums;
                    string err = ExpectInts(tok, 1, 3, "size", out nums);
                    if (err != null) { AddSyntax(result, lineNo, err, ref syntaxErrors); continue; }
                    statements.Add(new RawStatement { Line = lineNo, Kind = "size", Ints = nums });
                    continue;
                }
                if (lowerHead == "color")
                {
                    if (tok.Length != 3)
                    {
                        AddSyntax(result, lineNo, "color: ожидается 'color NAME #RRGGBB'.", ref syntaxErrors);
                        continue;
                    }
                    string name = tok[1];
                    if (!IsIdentifier(name))
                    {
                        AddSyntax(result, lineNo, "color: имя должно начинаться с латинской буквы или '_' и содержать только латинские буквы, цифры, '_' и '-' (до 32 символов).", ref syntaxErrors);
                        continue;
                    }
                    byte r, g, b;
                    if (!TryParseHexColor(tok[2], out r, out g, out b))
                    {
                        AddSyntax(result, lineNo, "color: цвет должен быть в формате #RRGGBB (шесть hex-цифр).", ref syntaxErrors);
                        continue;
                    }
                    string lowerName = name.ToLowerInvariant();
                    if (!IsIdentifier(lowerName)) { AddSyntax(result, lineNo, "color: недопустимое имя цвета.", ref syntaxErrors); continue; }
                    statements.Add(new RawStatement { Line = lineNo, Kind = "color", Name = lowerName, R = r, G = g, B = b });
                    continue;
                }
                if (lowerHead == "mirror")
                {
                    if (tok.Length != 3)
                    {
                        AddSyntax(result, lineNo, "mirror: ожидается 'mirror X|Y|Z PLANE'.", ref syntaxErrors);
                        continue;
                    }
                    string axis = tok[1].ToLowerInvariant();
                    if (axis != "x" && axis != "y" && axis != "z")
                    {
                        AddSyntax(result, lineNo, "mirror: ось должна быть x, y или z.", ref syntaxErrors);
                        continue;
                    }
                    int plane;
                    if (!TryParseInt(tok[2], out plane))
                    {
                        AddSyntax(result, lineNo, "mirror: плоскость должна быть целым числом.", ref syntaxErrors);
                        continue;
                    }
                    statements.Add(new RawStatement
                    {
                        Line = lineNo, Kind = "op", Primitive = "mirror",
                        AxisX = axis == "x", AxisY = axis == "y", AxisZ = axis == "z",
                        Ints = new[] { plane }
                    });
                    continue;
                }

                if (head.Length >= 2 && (head[0] == '+' || head[0] == '-') || head == "+" || head == "-")
                {
                    bool subtract = head[0] == '-';
                    int ti = 1;
                    string prim;
                    if (head.Length == 1)
                    {
                        if (tok.Length < 2)
                        {
                            AddSyntax(result, lineNo, "После знака '" + head + "' укажите примитив, например +box.", ref syntaxErrors);
                            continue;
                        }
                        prim = tok[1].ToLowerInvariant();
                        ti = 2;
                    }
                    else
                    {
                        prim = head.Substring(1).ToLowerInvariant();
                    }
                    if (prim != "box" && prim != "shell" && prim != "sphere" && prim != "ellipsoid"
                        && prim != "cylinder" && prim != "capsule" && prim != "cone")
                    {
                        AddSyntax(result, lineNo, "Неизвестный примитив '" + Clip(prim) + "'. Доступны: box, shell, sphere, ellipsoid, cylinder, capsule, cone.", ref syntaxErrors);
                        continue;
                    }
                    string pattern = ArgPattern(prim, subtract);
                    int argCount = pattern.Length;
                    if (tok.Length - ti != argCount)
                    {
                        string usage = (subtract ? "-" : "+") + prim + ArgsUsage(prim, subtract);
                        AddSyntax(result, lineNo, "Неверное число аргументов для " + (subtract ? "-" : "+") + prim + ": ожидается " + argCount + ", получено " + (tok.Length - ti) + ". Формат: " + usage + ".", ref syntaxErrors);
                        continue;
                    }
                    var ints = new List<int>();
                    string colorName = null;
                    bool bad = false;
                    for (int a = 0; a < argCount; a++)
                    {
                        string t = tok[ti + a];
                        if (pattern[a] == 'I')
                        {
                            int v;
                            if (!TryParseInt(t, out v))
                            {
                                AddSyntax(result, lineNo, "Ожидается целое число, получено '" + Clip(t) + "' (" + (subtract ? "-" : "+") + prim + ").", ref syntaxErrors);
                                bad = true;
                                break;
                            }
                            ints.Add(v);
                        }
                        else
                        {
                            if (!IsIdentifier(t))
                            {
                                AddSyntax(result, lineNo, "Недопустимое имя цвета '" + Clip(t) + "' (" + (subtract ? "-" : "+") + prim + ").", ref syntaxErrors);
                                bad = true;
                                break;
                            }
                            colorName = t.ToLowerInvariant();
                        }
                    }
                    if (bad) continue;
                    statements.Add(new RawStatement
                    {
                        Line = lineNo, Kind = "op", Primitive = prim, Subtract = subtract,
                        ColorName = colorName, Ints = ints.ToArray()
                    });
                    continue;
                }

                AddSyntax(result, lineNo, "Неизвестная команда '" + Clip(head) + "'. Доступны: size, color, mirror, +box/-box, +shell, +sphere, +ellipsoid, +cylinder, +capsule, +cone.", ref syntaxErrors);
            }
            return result.Errors.Count == 0;
        }

        private static void AddSyntax(PromptBuildResult result, int line, string msg, ref int count)
        {
            if (count < MaxReportedErrors)
                result.Errors.Add(new PromptIssue(line, msg));
            count++;
        }

        private static string ArgPattern(string prim, bool subtract)
        {
            switch (prim)
            {
                case "box": return subtract ? "IIIIII" : "IIIIIIc";
                case "shell": return subtract ? "IIIIIII" : "IIIIIIIc";
                case "sphere": return subtract ? "IIII" : "IIIIc";
                case "ellipsoid": return subtract ? "IIIIII" : "IIIIIIc";
                case "cylinder": return subtract ? "IIIII" : "IIIIIc";
                case "capsule": return subtract ? "IIIIIII" : "IIIIIIIc";
                case "cone": return subtract ? "IIIIII" : "IIIIIIc";
                default: return "";
            }
        }

        private static string ArgsUsage(string prim, bool subtract)
        {
            string c = subtract ? "" : " COLOR";
            switch (prim)
            {
                case "box": return " X0 Y0 Z0 X1 Y1 Z1" + c;
                case "shell": return " X0 Y0 Z0 X1 Y1 Z1 T" + c;
                case "sphere": return " CX CY CZ R" + c;
                case "ellipsoid": return " CX CY CZ RX RY RZ" + c;
                case "cylinder": return " X Y0 Z R H" + c;
                case "capsule": return " X0 Y0 Z0 X1 Y1 Z1 R" + c;
                case "cone": return " X Y0 Z R0 R1 H" + c;
                default: return "";
            }
        }

        private static string ValidateAndPrepareOp(RawStatement st, int sx, int sy, int sz, out ResolvedOp op, out long work)
        {
            op = new ResolvedOp { Line = st.Line, Primitive = st.Primitive, Subtract = st.Subtract, I = st.Ints };
            work = 0;
            int[] a = st.Ints;
            switch (st.Primitive)
            {
                case "box":
                case "shell":
                {
                    int x0 = a[0], y0 = a[1], z0 = a[2], x1 = a[3], y1 = a[4], z1 = a[5];
                    string e = CheckCoord(x0, "X0", sx, st.Primitive) ?? CheckCoord(y0, "Y0", sy, st.Primitive)
                        ?? CheckCoord(z0, "Z0", sz, st.Primitive) ?? CheckCoord(x1, "X1", sx, st.Primitive)
                        ?? CheckCoord(y1, "Y1", sy, st.Primitive) ?? CheckCoord(z1, "Z1", sz, st.Primitive);
                    if (e != null) return e;
                    if (x0 > x1 || y0 > y1 || z0 > z1)
                        return st.Primitive + ": требуется X0<=X1, Y0<=Y1, Z0<=Z1.";
                    if (st.Primitive == "shell")
                    {
                        int t = a[6];
                        if (t < 1 || t > MaxDimension)
                            return "shell: толщина T должна быть от 1 до " + MaxDimension + ".";
                    }
                    op.Bx0 = x0; op.Bx1 = x1; op.By0 = y0; op.By1 = y1; op.Bz0 = z0; op.Bz1 = z1;
                    work = RangeVolume(x0, x1, y0, y1, z0, z1);
                    return null;
                }
                case "sphere":
                {
                    int cx = a[0], cy = a[1], cz = a[2], r = a[3];
                    string e = CheckCoord(cx, "CX", sx, "sphere") ?? CheckCoord(cy, "CY", sy, "sphere") ?? CheckCoord(cz, "CZ", sz, "sphere");
                    if (e != null) return e;
                    if (r < 1 || r > MaxDimension) return "sphere: радиус R должен быть от 1 до " + MaxDimension + ".";
                    op.Bx0 = Math.Max(0, cx - r); op.Bx1 = Math.Min(sx - 1, cx + r);
                    op.By0 = Math.Max(0, cy - r); op.By1 = Math.Min(sy - 1, cy + r);
                    op.Bz0 = Math.Max(0, cz - r); op.Bz1 = Math.Min(sz - 1, cz + r);
                    work = RangeVolume(op.Bx0, op.Bx1, op.By0, op.By1, op.Bz0, op.Bz1);
                    return null;
                }
                case "ellipsoid":
                {
                    int cx = a[0], cy = a[1], cz = a[2], rx = a[3], ry = a[4], rz = a[5];
                    string e = CheckCoord(cx, "CX", sx, "ellipsoid") ?? CheckCoord(cy, "CY", sy, "ellipsoid") ?? CheckCoord(cz, "CZ", sz, "ellipsoid");
                    if (e != null) return e;
                    if (rx < 1 || rx > MaxDimension || ry < 1 || ry > MaxDimension || rz < 1 || rz > MaxDimension)
                        return "ellipsoid: радиусы RX, RY, RZ должны быть от 1 до " + MaxDimension + ".";
                    op.Bx0 = Math.Max(0, cx - rx); op.Bx1 = Math.Min(sx - 1, cx + rx);
                    op.By0 = Math.Max(0, cy - ry); op.By1 = Math.Min(sy - 1, cy + ry);
                    op.Bz0 = Math.Max(0, cz - rz); op.Bz1 = Math.Min(sz - 1, cz + rz);
                    work = RangeVolume(op.Bx0, op.Bx1, op.By0, op.By1, op.Bz0, op.Bz1);
                    return null;
                }
                case "cylinder":
                {
                    int x = a[0], y0 = a[1], z = a[2], r = a[3], h = a[4];
                    string e = CheckCoord(x, "X", sx, "cylinder") ?? CheckCoord(y0, "Y0", sy, "cylinder") ?? CheckCoord(z, "Z", sz, "cylinder");
                    if (e != null) return e;
                    if (r < 1 || r > MaxDimension) return "cylinder: радиус R должен быть от 1 до " + MaxDimension + ".";
                    if (h < 1) return "cylinder: высота H должна быть не меньше 1.";
                    if ((long)y0 + h - 1 >= sy)
                        return "cylinder: верх цилиндра (Y0 + H - 1 = " + ((long)y0 + h - 1) + ") выходит за сетку по Y (0.." + (sy - 1) + ").";
                    op.Bx0 = Math.Max(0, x - r); op.Bx1 = Math.Min(sx - 1, x + r);
                    op.By0 = y0; op.By1 = y0 + h - 1;
                    op.Bz0 = Math.Max(0, z - r); op.Bz1 = Math.Min(sz - 1, z + r);
                    work = RangeVolume(op.Bx0, op.Bx1, op.By0, op.By1, op.Bz0, op.Bz1);
                    return null;
                }
                case "capsule":
                {
                    int x0 = a[0], y0 = a[1], z0 = a[2], x1 = a[3], y1 = a[4], z1 = a[5], r = a[6];
                    string e = CheckCoord(x0, "X0", sx, "capsule") ?? CheckCoord(y0, "Y0", sy, "capsule") ?? CheckCoord(z0, "Z0", sz, "capsule")
                        ?? CheckCoord(x1, "X1", sx, "capsule") ?? CheckCoord(y1, "Y1", sy, "capsule") ?? CheckCoord(z1, "Z1", sz, "capsule");
                    if (e != null) return e;
                    if (r < 1 || r > MaxDimension) return "capsule: радиус R должен быть от 1 до " + MaxDimension + ".";
                    op.Bx0 = Math.Max(0, Math.Min(x0, x1) - r); op.Bx1 = Math.Min(sx - 1, Math.Max(x0, x1) + r);
                    op.By0 = Math.Max(0, Math.Min(y0, y1) - r); op.By1 = Math.Min(sy - 1, Math.Max(y0, y1) + r);
                    op.Bz0 = Math.Max(0, Math.Min(z0, z1) - r); op.Bz1 = Math.Min(sz - 1, Math.Max(z0, z1) + r);
                    work = RangeVolume(op.Bx0, op.Bx1, op.By0, op.By1, op.Bz0, op.Bz1);
                    return null;
                }
                case "cone":
                {
                    int x = a[0], y0 = a[1], z = a[2], r0 = a[3], r1 = a[4], h = a[5];
                    string e = CheckCoord(x, "X", sx, "cone") ?? CheckCoord(y0, "Y0", sy, "cone") ?? CheckCoord(z, "Z", sz, "cone");
                    if (e != null) return e;
                    if (r0 < 0 || r0 > MaxDimension || r1 < 0 || r1 > MaxDimension || (r0 == 0 && r1 == 0))
                        return "cone: радиусы R0 и R1 должны быть от 0 до " + MaxDimension + ", хотя бы один больше 0.";
                    if (h < 1) return "cone: высота H должна быть не меньше 1.";
                    if ((long)y0 + h - 1 >= sy)
                        return "cone: верх конуса (Y0 + H - 1 = " + ((long)y0 + h - 1) + ") выходит за сетку по Y (0.." + (sy - 1) + ").";
                    int rmax = Math.Max(r0, r1);
                    op.Bx0 = Math.Max(0, x - rmax); op.Bx1 = Math.Min(sx - 1, x + rmax);
                    op.By0 = y0; op.By1 = y0 + h - 1;
                    op.Bz0 = Math.Max(0, z - rmax); op.Bz1 = Math.Min(sz - 1, z + rmax);
                    work = RangeVolume(op.Bx0, op.Bx1, op.By0, op.By1, op.Bz0, op.Bz1);
                    return null;
                }
            }
            return "Внутренняя ошибка примитива.";
        }

        private static string CheckCoord(int value, string name, int dim, string prim)
        {
            if (value < 0 || value >= dim)
                return prim + ": координата " + name + "=" + value + " вне сетки 0.." + (dim - 1) + ".";
            return null;
        }

        private static long RangeVolume(int x0, int x1, int y0, int y1, int z0, int z1)
        {
            return (long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1);
        }

        private static void Apply(ResolvedOp op, byte[,,] v, int sx, int sy, int sz)
        {
            byte value = op.Subtract ? (byte)0 : (byte)op.ColorIndex;
            int[] a = op.I;
            switch (op.Primitive)
            {
                case "box":
                    FillBox(v, op.Bx0, op.Bx1, op.By0, op.By1, op.Bz0, op.Bz1, value);
                    return;
                case "shell":
                {
                    int x0 = a[0], y0 = a[1], z0 = a[2], x1 = a[3], y1 = a[4], z1 = a[5], t = a[6];
                    int ix0 = x0 + t, ix1 = x1 - t, iy0 = y0 + t, iy1 = y1 - t, iz0 = z0 + t, iz1 = z1 - t;
                    bool hasInner = ix0 <= ix1 && iy0 <= iy1 && iz0 <= iz1;
                    for (int x = x0; x <= x1; x++)
                        for (int y = y0; y <= y1; y++)
                            for (int z = z0; z <= z1; z++)
                                if (!hasInner || x < ix0 || x > ix1 || y < iy0 || y > iy1 || z < iz0 || z > iz1)
                                    v[x, y, z] = value;
                    return;
                }
                case "sphere":
                {
                    int cx = a[0], cy = a[1], cz = a[2], r = a[3];
                    long rr = (long)r * r;
                    for (int x = op.Bx0; x <= op.Bx1; x++)
                    {
                        long dx = x - cx;
                        for (int y = op.By0; y <= op.By1; y++)
                        {
                            long dy = y - cy;
                            for (int z = op.Bz0; z <= op.Bz1; z++)
                            {
                                long dz = z - cz;
                                if (dx * dx + dy * dy + dz * dz <= rr) v[x, y, z] = value;
                            }
                        }
                    }
                    return;
                }
                case "ellipsoid":
                {
                    int cx = a[0], cy = a[1], cz = a[2], rx = a[3], ry = a[4], rz = a[5];
                    long rx2 = (long)rx * rx, ry2 = (long)ry * ry, rz2 = (long)rz * rz;
                    long limit = rx2 * ry2 * rz2;
                    for (int x = op.Bx0; x <= op.Bx1; x++)
                    {
                        long dx = x - cx, dx2 = dx * dx;
                        for (int y = op.By0; y <= op.By1; y++)
                        {
                            long dy = y - cy, dy2 = dy * dy;
                            for (int z = op.Bz0; z <= op.Bz1; z++)
                            {
                                long dz = z - cz, dz2 = dz * dz;
                                if (dx2 * ry2 * rz2 + dy2 * rx2 * rz2 + dz2 * rx2 * ry2 <= limit)
                                    v[x, y, z] = value;
                            }
                        }
                    }
                    return;
                }
                case "cylinder":
                {
                    int cx = a[0], y0 = a[1], cz = a[2], r = a[3], h = a[4];
                    long rr = (long)r * r;
                    for (int x = op.Bx0; x <= op.Bx1; x++)
                    {
                        long dx = x - cx;
                        for (int y = y0; y < y0 + h; y++)
                            for (int z = op.Bz0; z <= op.Bz1; z++)
                            {
                                long dz = z - cz;
                                if (dx * dx + dz * dz <= rr) v[x, y, z] = value;
                            }
                    }
                    return;
                }
                case "capsule":
                {
                    int x0 = a[0], y0 = a[1], z0 = a[2], x1 = a[3], y1 = a[4], z1 = a[5], r = a[6];
                    double vx = x1 - x0, vy = y1 - y0, vz = z1 - z0;
                    double len2 = vx * vx + vy * vy + vz * vz;
                    double r2 = (double)r * r + 1e-9;
                    for (int x = op.Bx0; x <= op.Bx1; x++)
                    {
                        double px = x - x0;
                        for (int y = op.By0; y <= op.By1; y++)
                        {
                            double py = y - y0;
                            for (int z = op.Bz0; z <= op.Bz1; z++)
                            {
                                double pz = z - z0;
                                double t = len2 == 0 ? 0 : (px * vx + py * vy + pz * vz) / len2;
                                if (t < 0) t = 0; else if (t > 1) t = 1;
                                double qx = px - t * vx, qy = py - t * vy, qz = pz - t * vz;
                                if (qx * qx + qy * qy + qz * qz <= r2) v[x, y, z] = value;
                            }
                        }
                    }
                    return;
                }
                case "cone":
                {
                    int cx = a[0], y0 = a[1], cz = a[2], r0 = a[3], r1 = a[4], h = a[5];
                    for (int iy = 0; iy < h; iy++)
                    {
                        double rr = h == 1 ? r0 : r0 + (r1 - r0) * iy / (double)(h - 1);
                        double r2 = rr * rr + 1e-9;
                        int y = y0 + iy;
                        for (int x = op.Bx0; x <= op.Bx1; x++)
                        {
                            double dx = x - cx;
                            for (int z = op.Bz0; z <= op.Bz1; z++)
                            {
                                double dz = z - cz;
                                if (dx * dx + dz * dz <= r2) v[x, y, z] = value;
                            }
                        }
                    }
                    return;
                }
                case "mirror":
                {
                    int axis = a[0], plane = a[1];
                    var snap = new byte[sx, sy, sz];
                    Array.Copy(v, snap, v.Length);
                    for (int x = 0; x < sx; x++)
                        for (int y = 0; y < sy; y++)
                            for (int z = 0; z < sz; z++)
                            {
                                byte c = snap[x, y, z];
                                if (c == 0) continue;
                                int tx = x, ty = y, tz = z;
                                if (axis == 0) tx = 2 * plane - x;
                                else if (axis == 1) ty = 2 * plane - y;
                                else tz = 2 * plane - z;
                                if (tx >= 0 && tx < sx && ty >= 0 && ty < sy && tz >= 0 && tz < sz)
                                    v[tx, ty, tz] = c;
                            }
                    return;
                }
            }
        }

        private static void FillBox(byte[,,] v, int x0, int x1, int y0, int y1, int z0, int z1, byte value)
        {
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                        v[x, y, z] = value;
        }

        private static string ExpectInts(string[] tok, int start, int count, string label, out int[] nums)
        {
            nums = null;
            if (tok.Length != start + count)
                return label + ": неверное число аргументов.";
            var list = new int[count];
            for (int i = 0; i < count; i++)
            {
                if (!TryParseInt(tok[start + i], out list[i]))
                    return label + ": ожидается целое число, получено '" + Clip(tok[start + i]) + "'.";
            }
            nums = list;
            return null;
        }

        private static bool TryParseInt(string token, out int value)
        {
            value = 0;
            if (token == null || token.Length == 0 || token.Length > 7) return false;
            int start = 0;
            if (token[0] == '-') { if (token.Length == 1) return false; start = 1; }
            for (int i = start; i < token.Length; i++)
                if (token[i] < '0' || token[i] > '9') return false;
            return int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseHexColor(string token, out byte r, out byte g, out byte b)
        {
            r = g = b = 0;
            if (token == null || token.Length != 7 || token[0] != '#') return false;
            for (int i = 1; i < 7; i++)
            {
                char c = token[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            r = byte.Parse(token.Substring(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            g = byte.Parse(token.Substring(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            b = byte.Parse(token.Substring(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return true;
        }

        private static bool IsIdentifier(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length > 32) return false;
            char c0 = token[0];
            if (!((c0 >= 'a' && c0 <= 'z') || (c0 >= 'A' && c0 <= 'Z') || c0 == '_')) return false;
            for (int i = 1; i < token.Length; i++)
            {
                char c = token[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        private static string Clip(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder();
            foreach (char c in s)
            {
                if (sb.Length >= 24) { sb.Append('…'); break; }
                if (char.IsControl(c)) sb.Append('?'); else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
