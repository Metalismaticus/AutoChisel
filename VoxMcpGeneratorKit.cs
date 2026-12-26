using System;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AutomaticChiselling;

/// <summary>
/// Read-only content returned by get_generator_kit. Kept as one structured document so the
/// server, tests and connected clients agree on the package rules and visual style.
/// </summary>
internal static class VoxMcpGeneratorKit
{
    static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    static readonly string ExampleCode = """
using System;
using System.Collections.Generic;
using AutomaticChiselling;

public class RockGenerator : IShapeGenerator
{
    public string Name => "Rock Generator";
    public string Description => "Generates an irregular rock with optional moss.";

    public ShapeParameter[] Parameters => new[]
    {
        new ShapeParameter { Id = "size", Label = "Footprint size", Type = ParameterType.Slider, Default = 9, Min = 4, Max = 16 },
        new ShapeParameter { Id = "height", Label = "Height", Type = ParameterType.Slider, Default = 7, Min = 3, Max = 14 },
        new ShapeParameter { Id = "roughness", Label = "Roughness", Type = ParameterType.Slider, Default = 45, Min = 0, Max = 100 },
        new ShapeParameter { Id = "moss", Label = "Moss on top", Type = ParameterType.Checkbox, Default = true },
        new ShapeParameter { Id = "seed", Label = "Seed", Type = ParameterType.Slider, Default = 17, Min = 1, Max = 9999 }
    };

    public GeneratedShape Generate(Dictionary<string, object> p)
    {
        int size = Math.Max(4, Math.Min(16, p.GetInt("size", 9)));
        int height = Math.Max(3, Math.Min(14, p.GetInt("height", 7)));
        int roughness = Math.Max(0, Math.Min(100, p.GetInt("roughness", 45)));
        bool moss = p.GetBool("moss", true);
        int seed = Math.Max(1, p.GetInt("seed", 17));

        int sx = size + 2;
        int sy = height + 2;
        int sz = size + 2;
        GeneratedShape shape = GeneratedShape.Empty(sx, sy, sz);
        shape.Palette[1] = new byte[] { 106, 115, 121, 255 }; // stone
        shape.Palette[2] = new byte[] { 83, 98, 109, 255 };   // dark stone
        shape.Palette[3] = new byte[] { 151, 165, 173, 255 }; // light stone
        shape.Palette[4] = new byte[] { 78, 130, 84, 255 };   // moss

        float cx = (sx - 1) * 0.5f;
        float cy = (sy - 1) * 0.5f;
        float cz = (sz - 1) * 0.5f;
        float rx = sx * 0.46f;
        float ry = sy * 0.5f;
        float rz = sz * 0.46f;

        for (int x = 0; x < sx; x++)
            for (int y = 0; y < sy; y++)
                for (int z = 0; z < sz; z++)
                {
                    float dx = (x - cx) / rx;
                    float dy = (y - cy) / ry;
                    float dz = (z - cz) / rz;
                    float distance = dx * dx + dy * dy + dz * dz;
                    int noise = Hash(x, y, z, seed) % 101;
                    float edge = 1f + (noise - 50) * (roughness / 100f) * 0.0022f;
                    if (distance > edge) continue;

                    byte material = 1;
                    if (moss && y >= sy - 2 && noise > 35) material = 4;
                    else if (noise < 30) material = 2;
                    else if (noise > 75) material = 3;
                    shape.Voxels[x, y, z] = material;
                }
        return shape;
    }

    static int Hash(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + z * 2147483647 + seed * 1274126177);
            h = (h ^ (h >> 13)) * 1274126177u;
            return (int)((h ^ (h >> 16)) & 0x7fffffff);
        }
    }
}
""";

    static readonly string GuideRuTemplate = """
# <Название генератора>

Автор: <имя автора>

<Одно-два предложения о том, что генерирует инструмент и для чего он нужен.>

## Параметры
- **<Параметр>** — <что меняет и какой диапазон.>

## Как пользоваться
1. Откройте вкладку Generators, выберите инструмент и настройте параметры.
2. Нажмите кнопку сохранения; модель появится в Models.

![Демонстрация работы](guide.gif)

<Подпись к анимации: какие параметры показаны и как меняется модель.>
""";

    static readonly string GuideEnTemplate = """
# <Generator name>

Author: <author name>

<One or two sentences about what the tool generates and why.>

## Parameters
- **<Parameter>** — <what it changes and its range.>

## How to use
1. Open the Generators tab, pick the tool and adjust the parameters.
2. Press the save button; the model appears in Models.

![Animated demo](guide.gif)

<Caption: which parameters are shown and how the model changes.>
""";

    static readonly string JsonText = JsonSerializer.Serialize(new
    {
        format = "autochisel-generator-kit-v1",
        serverVersion = VoxMcpContract.ServerVersion,
        purpose = "Build a custom reusable AutoChisel generator package (ZIP) for the Generators tab instead of a model DSL. This tool only returns this guide; it does not read files, write files, execute code, install packages or change the opt-in/DSL flow.",
        workflow = new[]
        {
            "Ask the user first, before writing code or assets: what should the generator create, and which variations should the user be able to adjust? Example: 'A rock generator — should it vary size, shape, roughness, moss, color, or something else? Which parameters do you want on the panel?' Do not invent a generator or parameters when the user has not answered.",
            "Turn the answers into a small custom reusable generator: one public IShapeGenerator class in generator.cs, a clear Name and Description, and only the parameters the user asked for (or a few obvious ones if the user wants you to decide).",
            "Keep the package self-contained in the flat ZIP layout below. generator.cs is the only required file, but a complete kit also includes logo.png, guide.ru.md, guide.en.md and guide.gif in the mod's visual style.",
            "If the client's local file tools can create files and a ZIP archive, ask where to save it, write the files, create the archive there and validate structure and limits (see validation). If local file tools cannot create or validate files, say so honestly and return the file contents plus exact ZIP instructions instead; never claim an archive was created, validated, installed or tested when it was not.",
            "Never install the package, extract it into the game, execute the generator or any user script, edit live game files, worlds or settings, read arbitrary files, download anything, or call external services. The player installs the ZIP manually under autochisel/scripts/ and tests it in the game."
        },
        archive = new
        {
            installPath = "autochisel/scripts/<your-generator>.zip",
            placement = "The archive is read in memory by the game; nothing is extracted to disk.",
            rootLayout = "Flat root only. No wrapping folder. Nested entries (a/folder/file) are ignored.",
            files = new object[]
            {
                new { name = "generator.cs", required = true, notes = "Exactly one root .cs file is accepted under any name; zero or more than one root .cs rejects the package. Multiple generator classes in one package load but are ambiguous and cannot be deleted individually. No manifest; put author credit in both guide files." },
                new { name = "logo.png", required = false, notes = "Valid PNG (max 1024x1024, 2 MB) shown on the generator card. A logo.png entry larger than 2 MB rejects the whole package like other package limit violations. A missing logo, or one within the limit that is invalid/undecodable or larger than 1024x1024 in dimensions only, falls back to the built-in icon; a complete kit should include a valid one." },
                new { name = "guide.ru.md", required = false, notes = "Russian Markdown guide. Missing requested language falls back to the other guide, then to the built-in guide." },
                new { name = "guide.en.md", required = false, notes = "English Markdown guide." },
                new { name = "guide.gif", required = false, notes = "Optional animated demo shown inside Markdown via a standalone ![alt](guide.gif) line; exact local target guide.gif only. Other paths or URLs stay literal text and are never loaded or fetched. A missing or malformed GIF falls back to the built-in animation without rejecting the package; a GIF over the size limit rejects the package." }
            },
            duplicateRules = "Duplicate known root names are rejected. Unknown extra root files are ignored; do not rely on them."
        },
        limits = new
        {
            archiveBytes = 8 * 1024 * 1024,
            entries = 64,
            codeBytes = 1024 * 1024,
            logoBytes = 2 * 1024 * 1024,
            logoFormat = "PNG, max 1024x1024",
            eachGuideBytes = 256 * 1024,
            gifBytes = 1024 * 1024,
            gifFormat = "GIF, max 320x180, 2-32 frames, opaque (no transparency needed)",
            totalUncompressedBytes = 4 * 1024 * 1024,
            failureBehavior = "Invalid ZIP, a limit violation or a C# compile failure makes the client log a warning and skip the package while other generators keep loading."
        },
        generatorApi = new
        {
            rules = new[]
            {
                "Top-level C# in generator.cs. Include using System; using System.Collections.Generic; using AutomaticChiselling; (or fully qualify the names).",
                "Exactly one public class implementing IShapeGenerator is the safe convention; avoid extra public generator classes.",
                "Use only the .NET base class library and AutomaticChiselling types available in this document. There are no NuGet packages, no external assemblies and no network access.",
                "The code is compiled and runs inside the Vintage Story client process with the player's permissions; it is trusted user code, not sandboxed. Keep it small, deterministic and side-effect free.",
                "Do not write files, start processes, open sockets, read arbitrary paths or execute scripts from Generate. Exception: generator asset helpers below are intended for optional user-supplied files under autochisel/.",
                "An exception in Generate is swallowed by the preview, which visibly shows an empty model. Avoid exceptions; clamp parameters and return GeneratedShape.Empty(1,1,1) on invalid input rather than throwing.",
                "Keep generated shapes under about 1,000,000 voxels: larger shapes lag the preview and chiselling. Clamp slider ranges and text lengths."
            },
            ishapeGenerator = new
            {
                required = new[]
                {
                    "string Name { get; } — display name on the generator card.",
                    "string Description { get; } — one-line tooltip/description.",
                    "ShapeParameter[] Parameters { get; } — controls shown on the panel; return an empty array for no controls.",
                    "GeneratedShape Generate(Dictionary<string, object> parameters) — creates the voxel shape."
                },
                optional = new[]
                {
                    "string AssetFolderName => null; — subfolder name under autochisel/, auto-created on load; return null when unused.",
                    "string Icon => null; — fallback vector icon when there is no logo.png: cube, hammer, image, blocks, folder, star, copy, palette, grid, import, mouse, time, gear, rotate, home, sort.",
                    "GeneratorAction Action => GeneratorAction.Save; — Save keeps the dialog open; SaveAndLoad also closes it and opens the chisel flow.",
                    "bool SupportsColorPicker => false; — true adds material-picker buttons for RGB palettes; false is best for simple shapes."
                }
            },
            shapeParameter = new
            {
                fields = new[]
                {
                    "string Id — unique key used in Generate.",
                    "string Label — visible label.",
                    "ParameterType Type — Slider (default), Checkbox, Dropdown or TextInput.",
                    "object Default — int for Slider, bool for Checkbox, string for Dropdown, string for TextInput.",
                    "int Min = 1; int Max = 256; — Slider inclusive range.",
                    "int MaxLength = 256; string Placeholder = \"\"; — TextInput.",
                    "string[] DropdownValues; — Dropdown options; Default must match one of them."
                },
                types = new[]
                {
                    "Slider: integer control with - value + buttons. Read p.GetInt(\"id\", fallback).",
                    "Checkbox: on/off toggle. Read p.GetBool(\"id\", fallback).",
                    "Dropdown: cycles through DropdownValues. Read the selected string with p.GetString(\"id\", fallback).",
                    "TextInput: free text. Read p.GetString(\"id\", fallback); clamp with parameter MaxLength or in code.",
                    "ParamExtensions also provides GetInt/GetBool/GetString with fallback values; always clamp what you read into your intended range."
                }
            },
            geometry = new
            {
                coordinates = "X is width/east-west, Y is up/height, Z is depth/north-south. Voxels[x, y, z] for x in [0,sx), y in [0,sy), z in [0,sz). y = 0 is the bottom layer.",
                voxels = "Voxels[x,y,z] = 0 means empty; 1..255 is a palette index.",
                palette = "Palette[i] is byte[4] = { R, G, B, A } for palette index i. Entries 0 and unused entries may be null. Set every index you use.",
                helpers = new[]
                {
                    "GeneratedShape.Empty(sx, sy, sz) — blank byte[sx,sy,sz] voxels plus a 256-entry Palette; fill Voxels and set Palette entries manually.",
                    "GeneratedShape.Mono(bool[,,] voxels, byte r = 180, byte g = 180, byte b = 180) — mono-color shape, palette index 1.",
                    "Parameters arrive as object values; use the ParamExtensions helpers instead of raw casts so missing values use fallbacks."
                },
                previewCaveats = new[]
                {
                    "The Generators panel shows a live preview; a model with more than about a million voxels lags preview and chiselling.",
                    "Reopen the Model Browser (hotkey Z) after editing or replacing a package to reload its generators and guides.",
                    "Models save to autochisel/models/ as .vox; the generator does not change worlds directly."
                }
            },
            assets = new
            {
                description = "Optional helpers for generators that read player-supplied files under autochisel/.",
                methods = new[]
                {
                    "GeneratorAssets.FolderPath(name) — absolute path to autochisel/{sanitized name}/, created if needed.",
                    "GeneratorAssets.ListFiles(name, pattern = \"*\") — files in that folder.",
                    "GeneratorAssets.ListImages() — supported raster images (.png/.jpg/.jpeg/.bmp/.gif/.webp) in autochisel/images/, sorted."
                },
                note = "Most generators need no folder; leave AssetFolderName at its null default and avoid file access."
            },
            example = new
            {
                filename = "generator.cs",
                className = "RockGenerator",
                language = "csharp",
                code = ExampleCode,
                notes = new[]
                {
                    "This example is compile-ready with the public IShapeGenerator API documented above; it uses only System, System.Collections.Generic and AutomaticChiselling.",
                    "It demonstrates Slider, Checkbox and ParamExtensions (GetInt/GetBool), generated geometry and a four-color palette. Adapt the shape and parameters to the user's answers.",
                    "With default parameters it produces a small rock (at most 18x16x18 = 5184 voxels), well under the 1,000,000 voxel guidance."
                }
            }
        },
        designRecipe = new
        {
            styleSummary = "Match the bundled AutoChisel pixel-art look: chunky pixel-art isometric icons on transparent backgrounds (like assets/chiselreborn/logos/pixhull.png and aivox.png) and dark teal split-panel guide animations with mint sliders, a cream pixel pointer and a live isometric model (like assets/chiselreborn/guides/generators.gif). Use crisp hard-edged pixels, a small limited palette, dark outlines and no smooth gradients or anti-aliased text.",
            logo = new
            {
                file = "logo.png",
                canvas = "384x384 PNG with a transparent background (the package accepts up to 1024x1024 and 2 MB; 384x384 matches the built-in icons). Keep the subject centered with a small transparent margin.",
                builtInReferences = new[]
                {
                    "pixhull.png: chunky pixel-art isometric teal/mint block letter 'P' with gold/yellow sparkles, deep purple outline (~#28012c), bright teal faces (#02dec6, #1ef3fd), shaded blue faces.",
                    "aivox.png: pixel-art isometric voxel fox head in orange/red (#fc7c0f, #e84c0a, #fdb419) with cream highlights (#fceacc), dark maroon/black outline (#320615, #1e0510) and small gold cubes/sparkles at upper right."
                },
                customSubject = "Draw one bold pixel-art isometric object that represents the generator (for example a 2x2 voxel rock or tower), using the same chunky pixel scale: 2-4 px dark outline (#101c20 or a matching dark ink), a limited 6-10 color palette anchored in teal/mint (#1b2b30, #294648, #86ddc6) with cream (#fff1cc) and gold (#ffd26d, #e4ac59), or warm orange accents for a character-like subject. Add 2-4 small sparkle cubes. No smooth vector shapes, gradients, photos, UI screenshots, tiny text or baked drop shadows.",
                notes = "A valid PNG up to 1024x1024 and 2 MB is recommended for the card. A logo.png entry larger than 2 MB rejects the whole package; a missing logo, or one within the 2 MB limit that is invalid/undecodable or over 1024x1024 in dimensions, falls back to a built-in icon. Author name and credit belong in the guides, not baked into the logo."
            },
            guideGif = new
            {
                file = "guide.gif",
                packageLimits = "Package guide.gif must be a GIF of at most 320x180 px, 2-32 frames, at most 1 MB, opaque. The bundled reference generators.gif is 640x360 and 52 frames, so author the package variant at 320x180 with a reduced frame count (for example 8-24 frames) by scaling all reference geometry and palette blocks by 0.5. Exceeding 1 MB rejects the whole package; a malformed GIF falls back to the built-in animation.",
                reference = new
                {
                    size = "640x360 reference (use 320x180 for the package: divide every x/y/width/height below by 2; use 1 px borders and 3 px tracks at half scale).",
                    background = "#23363b (35,54,59)",
                    panels = new[]
                    {
                        "Split layout with 12 px outer margin and a 10 px gap between panels.",
                        "Left panel: x=12..237, y=12..347 (226x336), 2 px border #101c20, inner fill #1b2b30.",
                        "Right panel: x=248..627, y=12..347 (380x336), 2 px border #101c20, inner fill #17292d.",
                        "Right panel corner brackets: 18 px L-shapes in #466367 at the four corners of the stage (~x263..281/y29..46 and x593..611 at top; ~y311..329 at bottom).",
                        "Left preview inset: x=29..220, y=29..137, 2 px border #101c20, fill #293e43; displays a miniature live isometric preview of the same model."
                    },
                    sliders = new[]
                    {
                        "Two sliders on the left panel, below the preview; the current numeric value is drawn in cream #fff1cc above the track (around x=122..128: top y=172..182, bottom y=259..269 in the reference).",
                        "Track geometry: x=46..203, height 6 px; filled portion mint #86ddc6, unfilled portion #101c20. Knob is about 16x18 px with 2 px #101c20 outline and cream #fff1cc fill (reference fill x=80..92, outlined x=78..94 at value 3). Minus glyph #fff1cc at x=27..35 and plus glyph #fff1cc at x=214..222, vertically centered on the track.",
                        "Top slider (height, y track 209..214): range 1-9, default 3 at knob fill x=80..92 (mint fill x=46..77). During the demo it is dragged right through values 4, 5, 6, 7 to the final value 8 (knob fill x=174..186, mint fill x=46..171); the displayed value changes 3 -> 4 -> 5 -> 6 -> 7 -> 8 and the model grows one level per step.",
                        "Bottom slider (secondary variation parameter, y track 296..302, i.e. top track +87 px): range 1-5, default and only value 3 at knob fill x=118..130 (mint fill x=46..115), centered on the track. It does not move during the demo."
                    },
                    pointer = "Cream #fff1cc pixel-art arrow cursor with a 1-2 px #101c20 outline. The demo starts with the cursor over the left preview, moves to the top slider knob, shows a circular click ring on the knob, drags the knob right from value 3 to value 8, then moves away toward the bottom-right of the stage and remains visible at the end. No real desktop cursor or UI text is captured.",
                    model = new
                    {
                        subject = "Isometric 2x2 voxel tower/rock on a floor grid, centered in the right stage (reference bbox about x=366..510, y=138..280, roughly 145x143 px). At the start its height is 3 levels; it grows to 8 levels as the top slider reaches 8, with the miniature in the left preview updating on the same frames.",
                        colors = new[]
                        {
                            "Gold top layer: #ffd26d, shade #e4ac59, dark gold #a0783e.",
                            "Stone body bands: #535e6d, #6a7379, #778c9c, #97a5ad, #7d807a, #b2b7ae, #d9dfd4 (checker/banded stone blocks, alternating light and dark faces).",
                            "Floor grid/isometric tiles: #294648 on the right panel fill #17292d; floor shadow and model outline: #101c20 / #102024.",
                            "Keep the palette identical to the reference style and reuse the left panel UI colors: #101c20 borders, #86ddc6 mint, #fff1cc cream."
                        },
                        style = "Hard-edged pixel art: every edge is axis-aligned or a clean 2:1 isometric diagonal, no anti-aliasing, no blur, no gradients. Each voxel level is a distinct band; the top layer is warm gold, the body is banded stone."
                    },
                    frameSequence = new[]
                    {
                        "Frames 1-6: hold height 3; show the pointer near the preview.",
                        "Frames 7-12: pointer moves to the top slider knob and a click ring appears; value stays 3.",
                        "Frames 13-30: drag the knob right in six clear steps showing values 4, 5, 6, 7 and finally 8; the tower grows to match each displayed value and the inset preview follows.",
                        "Frames 31-end: hold the final state (height 8, top value 8, bottom value 3) and let the pointer settle toward the bottom-right. For the 320x180 package GIF keep the same sequence within 2-32 total frames and <=1 MB, with a short frame delay (roughly 80-140 ms)."
                    }
                }
            },
            guideMarkdown = new
            {
                files = new[] { "guide.ru.md", "guide.en.md" },
                limits = "Each guide is UTF-8 Markdown up to 256 KB. Write both Russian and English versions when producing a complete kit; missing requested language falls back to the other guide, then to the built-in guide.",
                animationLine = "Put the animation on its own standalone line using the exact local target: ![Демонстрация работы](guide.gif) in guide.ru.md and ![Animated demo](guide.gif) in guide.en.md. The line renders as a caption under the animation; any other path or URL is shown as literal text and never loaded or fetched.",
                content = "Include the generator name, author credit, one short explanation, parameter list with ranges/defaults, and a short how-to. Keep Markdown simple (headings, paragraphs, lists, fenced code, inline emphasis).",
                templates = new
                {
                    ru = GuideRuTemplate,
                    en = GuideEnTemplate
                }
            }
        },
        validation = new
        {
            when = "Perform this validation only with the client's local file tools when available and with the user's chosen output path. This MCP tool itself performs no file access.",
            checks = new[]
            {
                "ZIP exists at the chosen path and opens; top-level entries are exactly generator.cs (required), logo.png, guide.ru.md, guide.en.md and guide.gif (as applicable), with no wrapping folder and no nested paths.",
                "Archive <= 8 MB, <= 64 entries, total uncompressed <= 4 MB.",
                "generator.cs is UTF-8 and <= 1 MB, has exactly one root .cs file, declares one public class implementing IShapeGenerator, and has no missing using directives or unsupported dependencies. If a C# compiler is available and the user permits it, compile-check the file against the game's generator types; otherwise say that it was not compiled.",
                "logo.png is a valid PNG, <= 2 MB and <= 1024x1024 (recommended 384x384 pixel art).",
                "guide.ru.md and guide.en.md are each <= 256 KB and contain the standalone guide.gif image line; each mentions the author.",
                "guide.gif is a valid GIF, <= 1 MB, <= 320x180, 2-32 frames, opaque.",
                "No generator code was executed, no package was installed into the game, and no live game files, worlds or settings were changed."
            },
            failureToReport = "If local file tools are unavailable or cannot produce/validate a ZIP, do not pretend: tell the user which files you are providing, that the archive was not created or validated by you, and give the exact flat layout and limits so they can zip them manually."
        }
    }, JsonOptions);

    public static string Json
    {
        get { return JsonText; }
    }

    /// <summary>Kit JSON plus the latest explicit player generator request, if any.</summary>
    public static string JsonWithGeneratorTask(string prompt)
    {
        if (string.IsNullOrEmpty(prompt)) return JsonText;
        string prefix = JsonText.Substring(0, JsonText.Length - 1).TrimEnd('\r', '\n');
        return prefix
            + ",\n  \"generatorTask\": {\n"
            + "    \"prompt\": " + JsonSerializer.Serialize(prompt, JsonOptions) + ",\n"
            + "    \"instruction\": \"Latest explicit player request for a custom generator package. If the current chat has a newer explicit generator task, follow that one instead. Ask the ask-first workflow questions whenever details are missing or the prompt asks for them; do not skip them because this task is published. Never install or execute the package.\"\n"
            + "  }\n"
            + "}";
    }

    /// <summary>
    /// Complete standalone brief for attaching to an AI without MCP. Derived from the same kit JSON
    /// so the spec, limits, example and visual style stay in one source.
    /// </summary>
    public static string BuildAttachment()
    {
        using JsonDocument doc = JsonDocument.Parse(JsonText);
        JsonElement root = doc.RootElement;
        var sb = new StringBuilder();

        Line(sb, "# AutoChisel custom generator package - standalone brief");
        Line(sb);
        Line(sb, "Paste or attach this whole text to an AI assistant when no AutoChisel MCP tools are available. It is self-contained; no tool calls are required. The goal is a custom reusable generator ZIP for the Generators tab in Vintage Story.");
        Line(sb);
        Line(sb, "Purpose: " + root.GetProperty("purpose").GetString());
        Line(sb);

        Line(sb, "## Workflow");
        AppendNumbered(sb, root.GetProperty("workflow"));
        Line(sb);

        JsonElement archive = root.GetProperty("archive");
        Line(sb, "## Flat ZIP layout");
        Line(sb, "- Install path: " + archive.GetProperty("installPath").GetString());
        Line(sb, "- Placement: " + archive.GetProperty("placement").GetString());
        Line(sb, "- Layout: " + archive.GetProperty("rootLayout").GetString());
        Line(sb, "- Files:");
        foreach (JsonElement file in archive.GetProperty("files").EnumerateArray())
        {
            string required = file.GetProperty("required").GetBoolean() ? "required" : "optional";
            Line(sb, "  - " + file.GetProperty("name").GetString() + " (" + required + "): " + file.GetProperty("notes").GetString());
        }
        Line(sb, "- Duplicates: " + archive.GetProperty("duplicateRules").GetString());
        Line(sb);

        Line(sb, "## Package limits");
        foreach (JsonProperty limit in root.GetProperty("limits").EnumerateObject())
        {
            string value = limit.Value.ValueKind == JsonValueKind.String
                ? limit.Value.GetString()
                : limit.Value.GetRawText();
            Line(sb, "- " + limit.Name + ": " + value);
        }
        Line(sb);

        JsonElement api = root.GetProperty("generatorApi");
        Line(sb, "## IShapeGenerator API");
        Line(sb, "Rules:");
        AppendNumbered(sb, api.GetProperty("rules"));
        Line(sb);
        JsonElement shape = api.GetProperty("ishapeGenerator");
        Line(sb, "Required members:");
        AppendBullets(sb, shape.GetProperty("required"));
        Line(sb, "Optional members:");
        AppendBullets(sb, shape.GetProperty("optional"));
        Line(sb);
        JsonElement parameter = api.GetProperty("shapeParameter");
        Line(sb, "ShapeParameter fields:");
        AppendBullets(sb, parameter.GetProperty("fields"));
        Line(sb, "ShapeParameter types:");
        AppendBullets(sb, parameter.GetProperty("types"));
        Line(sb);
        JsonElement geometry = api.GetProperty("geometry");
        Line(sb, "Geometry:");
        Line(sb, "- Coordinates: " + geometry.GetProperty("coordinates").GetString());
        Line(sb, "- Voxels: " + geometry.GetProperty("voxels").GetString());
        Line(sb, "- Palette: " + geometry.GetProperty("palette").GetString());
        Line(sb, "- Helpers:");
        AppendIndentedBullets(sb, geometry.GetProperty("helpers"), "  ");
        Line(sb, "- Preview caveats:");
        AppendIndentedBullets(sb, geometry.GetProperty("previewCaveats"), "  ");
        Line(sb);
        JsonElement assets = api.GetProperty("assets");
        Line(sb, "Optional asset helpers:");
        Line(sb, "- " + assets.GetProperty("description").GetString());
        AppendIndentedBullets(sb, assets.GetProperty("methods"), "  ");
        Line(sb, "- Note: " + assets.GetProperty("note").GetString());
        Line(sb);

        JsonElement example = api.GetProperty("example");
        Line(sb, "## Compile-ready example");
        Line(sb, "File: " + example.GetProperty("filename").GetString()
            + " (class " + example.GetProperty("className").GetString()
            + ", " + example.GetProperty("language").GetString() + ")");
        Line(sb);
        Line(sb, "```" + example.GetProperty("language").GetString());
        Line(sb, example.GetProperty("code").GetString());
        Line(sb, "```");
        Line(sb, "Notes:");
        AppendBullets(sb, example.GetProperty("notes"));
        Line(sb);

        JsonElement recipe = root.GetProperty("designRecipe");
        Line(sb, "## Visual style (AutoChisel bundle look)");
        Line(sb, recipe.GetProperty("styleSummary").GetString());
        Line(sb);
        Line(sb, "### logo.png");
        AppendNode(sb, null, recipe.GetProperty("logo"), 0);
        Line(sb);
        Line(sb, "### guide.gif");
        JsonElement gif = recipe.GetProperty("guideGif");
        Line(sb, "- File: " + gif.GetProperty("file").GetString());
        Line(sb, "- Package limits: " + gif.GetProperty("packageLimits").GetString());
        Line(sb, "- Reference recipe:");
        AppendNode(sb, null, gif.GetProperty("reference"), 1);
        Line(sb);
        Line(sb, "### Guide Markdown");
        JsonElement markdown = recipe.GetProperty("guideMarkdown");
        Line(sb, "- Files: " + string.Join(", ", GetStrings(markdown.GetProperty("files"))));
        Line(sb, "- Limits: " + markdown.GetProperty("limits").GetString());
        Line(sb, "- Animation line: " + markdown.GetProperty("animationLine").GetString());
        Line(sb, "- Content: " + markdown.GetProperty("content").GetString());
        JsonElement templates = markdown.GetProperty("templates");
        foreach (JsonProperty template in templates.EnumerateObject())
        {
            Line(sb);
            Line(sb, "Template " + template.Name + ":");
            Line(sb, "```markdown");
            Line(sb, template.Value.GetString());
            Line(sb, "```");
        }
        Line(sb);

        JsonElement validation = root.GetProperty("validation");
        Line(sb, "## Validation checklist");
        Line(sb, validation.GetProperty("when").GetString());
        AppendBullets(sb, validation.GetProperty("checks"));
        Line(sb, "Failure reporting: " + validation.GetProperty("failureToReport").GetString());
        Line(sb);

        Line(sb, "## Trust and safety");
        Line(sb, "- generator.cs is compiled and executed inside the Vintage Story client process with the player's permissions. It is trusted user code, not sandboxed; keep it small, deterministic and side-effect free.");
        Line(sb, "- logo.png, guide.ru.md, guide.en.md and guide.gif are inert data (images and Markdown). Guides are not fetched from the network; only a standalone ![alt](guide.gif) line loads the local guide.gif.");
        Line(sb, "- Never install the package, extract it into the game, execute the generator or any script, edit live game files, worlds or settings, read arbitrary files, download anything or call external services.");
        Line(sb, "- The player installs the ZIP manually under autochisel/scripts/ and tests it in the game.");
        Line(sb, "- If local file tools are unavailable or cannot produce or validate the ZIP, say so honestly and return the file contents plus exact ZIP instructions. Never claim an archive was created, validated, installed or tested when it was not.");
        Line(sb);

        return sb.ToString();
    }

    static void Line(StringBuilder sb, string text = "")
    {
        sb.Append(text).Append('\n');
    }

    static void AppendNumbered(StringBuilder sb, JsonElement items)
    {
        int index = 1;
        foreach (JsonElement item in items.EnumerateArray())
            Line(sb, index++.ToString(CultureInfo.InvariantCulture) + ". " + item.GetString());
    }

    static void AppendBullets(StringBuilder sb, JsonElement items)
    {
        AppendIndentedBullets(sb, items, "");
    }

    static void AppendIndentedBullets(StringBuilder sb, JsonElement items, string indent)
    {
        foreach (JsonElement item in items.EnumerateArray())
            Line(sb, indent + "- " + item.GetString());
    }

    static string[] GetStrings(JsonElement items)
    {
        int count = items.GetArrayLength();
        var result = new string[count];
        int i = 0;
        foreach (JsonElement item in items.EnumerateArray())
            result[i++] = item.GetString();
        return result;
    }

    static void AppendNode(StringBuilder sb, string label, JsonElement element, int depth)
    {
        string pad = new string(' ', depth * 2);
        if (element.ValueKind == JsonValueKind.String)
        {
            Line(sb, pad + "- " + (label != null ? label + ": " : "") + element.GetString());
            return;
        }
        int childDepth = depth;
        if (label != null)
        {
            Line(sb, pad + "- " + label + ":");
            childDepth = depth + 1;
        }
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
                AppendNode(sb, null, item, childDepth);
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
                AppendNode(sb, property.Name, property.Value, childDepth);
        }
    }
}
