# Automatic Chiselling (AutoChisel)

**Version:** 3.1.0 &nbsp;•&nbsp; **Side:** Client &nbsp;•&nbsp; **Game:** Vintage Story 1.22+

A client-side Vintage Story mod that **automatically chisels 3D voxel models** from `.vox` files, imported 3D meshes (`.obj/.stl/.ply/.gltf/.glb`), plain images (pixel art), built-in / scripted shape generators, or chisel work copied straight out of the world. Pick a model, aim at the world, and the mod drives your chisel for you — breaking blocks that are in the way, placing the material blocks, and carving voxel-by-voxel until the model matches what you saw in the hologram preview.

---

## Differences from the original mod

The original Automatic Chiselling mod was a minimal, command-driven tool: it could load a single `.vox` from the `worldedit` folder and run a mono-color chisel sequence against it, with start position picked by looking at a block. Everything was done through `.vox load`, `.vox selpos`, `.vox start`, etc.

Version 2.0 is a full rewrite around a GUI-first workflow. Key differences:

| Area | Original | v2.0 (this mod) |
|---|---|---|
| **UI** | Chat commands only (`.vox load`, `.vox start`, …) | Model Browser dialog opened with **Z**; all commands removed |
| **Model source** | `worldedit/*.vox` | Dedicated `autochisel/models/*.vox` folder + built-in generators + user C# scripts |
| **Colors** | Mono only — the chisel block was whatever you were holding | Full **multi-color chisel**: map each palette index to any block; runtime assigns materials on the chisel block via the vanilla AddMaterial flow |
| **Color persistence** | None | Per-model palette mappings saved to `autochisel/material_mappings.json` and restored across game restarts |
| **Preview** | Block-grid highlights in the world | Translucent 3D **hologram** with custom animated gradient shader; optional block-grid mode |
| **Progress** | Start-over on stop | Progress is saved to `autochisel/progress/` and survives game restarts; **auto-resumes** after world load if an unfinished run is found |
| **HUD** | Chat messages only | Progress HUD with bar, ETA, pause/stop buttons |
| **Mesh import** | None | **Import Mesh** tab voxelizes `.obj`, `.stl`, `.ply`, `.gltf` and `.glb` with live 3D preview (resolution, interior fill, axis flips), colors from materials/textures or per-vertex RGB |
| **Pixel art** | None | Built-in **Pixel Art** tab turns any `.png/.jpg/.bmp/.gif/.webp` into a colored chisel slab (palette size, thickness, silhouette backing, alignment) |
| **Copy from world** | None | **Copy** tab samples existing chisel blocks between two corners into a reusable `.vox` (colors preserved) |
| **Generators** | None | Dedicated **Generators** tab for user C# scripts, an online gallery link, and an AI-prompt helper |
| **User scripts** | None | Drop a `.cs` file into `autochisel/scripts/` — compiled live via Roslyn, appears in the Generators tab on next dialog open |
| **AI scripting** | None | One-click prompt + README export so Claude / ChatGPT / Gemini can write a generator for you |
| **Rotation** | None | Rotate model around **Y** (arrow ←/→), tilt around **X** (↑/↓), roll around **Z** (Shift+←/→) |
| **Material inventory** | Player must hold correct block | Mod auto-detects and switches to any mapped block in hotbar/backpack; prompts in chat if a block is missing |
| **Throughput** | Fixed pace | Adaptive: speeds up after sustained success, backs off when server lag is detected; uses hierarchical brush sizes (8→4→2→1) |
| **Reliability** | Re-chiseled from scratch on stop | Goal-aimed ops that land first try, plus a sync-then-verify pass that re-checks only touched blocks and corrects only genuine misses (won't re-flood the server) |
| **File structure** | `worldedit/` (shared with Worldedit mod) | Private `autochisel/{models,scripts,progress,images,mesh_imports}/` root, clean separation |

---

## Usage guide

### Quick start (mono-color)

1. Put any `.vox` file into `autochisel/models/`.
2. In-game, press **Z** to open the **AutoChisel Browser**.
3. Click a model in the list — the dialog closes and a translucent hologram of the model appears in the world anchored to wherever you aim.
4. Aim where you want the **south-west / bottom corner** of the model to be and **left-click** to confirm the position.
5. Hold a Chisel in the active hotbar slot and hold the base block (e.g. Granite Bricks) to be carved.
6. Click **Start** on the HUD (or right-click the hologram). The mod begins:
   - Phase 1 — break any blocks sitting where the model needs to be.
   - Phase 2 — place chisel blocks and carve the voxels.

The HUD shows progress %, remaining-time estimate, and **Pause** / **Stop** buttons.

### Multi-color models

1. Open the browser (Z). A `.vox` model with more than one palette colour has a **palette strip** below its card and an **Assign Materials** button.
2. Click **Assign Materials** — a dialog lists each used colour swatch. For each, choose which in-game block should represent it (Granite, Andesite, Oak Planks, …).
3. Unassigned colours fall through to the base block you're holding when the chisel starts.
4. Assignments are saved immediately to `material_mappings.json` and restored automatically the next time you open this model (even after a game restart).
5. Start chiseling as normal. The mod will:
   - Pick up each mapped block from your inventory once per chisel block.
   - Call the vanilla `AddMaterial` flow so the block entity has the correct `MaterialIds`.
   - Send per-voxel chisel packets with the right `materialIdx`.
   - Prompt you in chat if any required block is missing.

### Import Mesh tab (3D models → voxels)

1. Drop a 3D model into `autochisel/mesh_imports/`. Supported: `.obj` (+ `.mtl` + textures), `.stl`, `.ply`, `.gltf` and `.glb`.
2. Press Z, open the **Import Mesh** tab, pick the file.
3. Tweak resolution, interior fill, and axis flips — the 3D preview updates live (drag inside it to orbit).
4. Save as a `.vox` into `autochisel/models/`, then chisel it like any other model.

Color sources by format:
- **OBJ / glTF / GLB** — material diffuse color (`Kd` / `baseColorFactor`) and textures (`map_Kd` / `baseColorTexture`, any format SkiaSharp decodes), sampled per UV and quantized to the palette via median-cut.
- **PLY / glTF** — per-vertex RGB when present (no texture needed).
- **STL** — colorless; the whole model chisels as whatever base block you hold.

### Pixel Art tab (image → colored slab)

1. Drop a `.png/.jpg/.bmp/.gif/.webp` into `autochisel/images/` (the **Open Folder** button jumps there).
2. Press Z, open the **Pixel Art** tab, pick the image.
3. Set max size, max colors, alpha cutoff, image thickness, backing thickness, and front/center/back alignment.
4. Optionally auto-match the palette to in-game blocks (**Inventory** / **All blocks**), then **Generate · Save**.

Transparent pixels become empty space; an optional backing layer follows the picture's silhouette so logos on transparent PNGs keep their shape.

### Copy tab (world → voxel)

1. Press Z, open the **Copy** tab, set a filename, click **Start copy mode** (the dialog closes).
2. With an empty hand, right-click two opposite corners of the region to capture; a cube preview shows the selection.
3. Left-click on land (or the Save button on the floating bar) to write the capture to `autochisel/models/`.
4. Only chisel blocks contribute voxels (with their colors) — stairs/slabs/regular blocks become empty space. Re-stamp the captured sculpture anywhere via the Models tab.

### Hologram preview

- Right-clicking with an **empty hand** when a model is loaded toggles the hologram.
- The hologram uses a custom GLSL shader with an animated cyan↔violet vertical gradient to make the preview unmistakable.
- If the shader fails to compile on your GPU, the mod automatically falls back to the standard Vintage Story shader path.

### Rotations

While a model is loaded and chiseling is **not** active:

| Key | Action |
|---|---|
| **→** | Rotate 90° CW around Y (horizontal spin, right) |
| **←** | Rotate 90° CCW around Y (horizontal spin, left) |
| **↑** | Tilt 90° forward around X |
| **↓** | Tilt 90° back around X |
| **Shift + →** | Roll 90° CW around Z |
| **Shift + ←** | Roll 90° CCW around Z |

The chat shows current angles: `Model: Y=90° X=0° Z=0°`. Rotations are cumulative and wrap at 360°. All three axes are independent; the mod applies them in Y → X → Z order when baking the voxel grid.

All six hotkeys can be rebound from Vintage Story's **Controls → GUI or other controls** settings (search for "AutoChisel").

### Pause / resume / auto-restore

- **Pause** stops the conveyor without losing state; progress is flushed to disk.
- **Stop** cancels the run entirely and deletes the progress file.
- If you log out mid-run, the progress file stays. The next time you load the world, the mod scans `autochisel/progress/` and offers to auto-resume if one is found.

### Generators tab

1. Press Z, click the **Generators** tab.
2. Browse the carousel of installed user scripts with the **< / >** arrows (the landing page links the online generator gallery and the AI helper).
3. Adjust parameters (sliders, checkboxes, text input, dropdowns — depending on the generator).
4. The preview renders live as you tweak; generators that opt in also offer **Inventory / All blocks** color auto-pick.
5. Click **Generate · Save** — the shape is written to `autochisel/models/` and appears in the Models tab. Generators that opt into load-on-generate also hand it straight to the chisel flow.

**No script for the shape you want?** The gallery landing page has a **"No script? Generate one with AI"** card: click **Open scripts folder** to grab `README.txt`, click **Copy AI prompt**, then paste both into Claude / ChatGPT / Gemini — it writes a generator you drop back into `autochisel/scripts/`.

Click **Open Folder** at the bottom of the dialog to jump to the relevant folder (the `images` folder on the Pixel Art tab, otherwise the `autochisel/` root).

### User shape generators (C# scripts)

- Drop any `.cs` file into `autochisel/scripts/`. Files are compiled together into one assembly via Roslyn, so you can split code across multiple files.
- Re-open the browser (Z → close → Z) to recompile. No game restart needed.
- Compile errors land in `client-main.log`.
- See `autochisel/scripts/README.txt` — it's written by the mod on every launch and documents `IShapeGenerator`, `ShapeParameter`, `GeneratedShape`, parameter helpers, and contains three full example generators (mono cube, checkbox+dropdown, multi-color flag).

Skeleton:

```csharp
using System.Collections.Generic;
using AutomaticChiselling;

public class MyShape : IShapeGenerator
{
    public string Name => "My Shape";
    public string Description => "A custom shape";
    public ShapeParameter[] Parameters => new[] {
        new ShapeParameter { Id = "size", Label = "Size", Default = 16, Min = 4, Max = 128 }
    };

    public GeneratedShape Generate(Dictionary<string, object> p)
    {
        int s = p.GetInt("size", 16);
        var v = new bool[s, s, s];
        for (int x = 0; x < s; x++)
            for (int y = 0; y < s; y++)
                for (int z = 0; z < s; z++)
                    v[x, y, z] = true;
        return GeneratedShape.Mono(v);
    }
}
```

---

## Controls cheat sheet

| Input | Context | Action |
|---|---|---|
| **Z** | Anytime | Open / close Model Browser |
| **Left-click** | Hologram showing | Confirm start position |
| **Right-click empty hand** | Model loaded | Toggle hologram / grid preview |
| **→ / ←** | Model loaded | Rotate around Y |
| **↑ / ↓** | Model loaded | Tilt around X |
| **Shift + → / ←** | Model loaded | Roll around Z |

HUD buttons (bottom-right): **Start** • **Pause** • **Stop**.

---

## Folder layout reference

```
{VintageStoryData}/
  Mods/
    autochisel.dll          ← the mod binary
  autochisel/
    models/
      my_model.vox
      dragon.vox
    mesh_imports/           ← drop .obj/.stl/.ply/.gltf/.glb here to import
      figurine.obj
    images/                 ← drop images here for the Pixel Art tab
      logo.png
    scripts/
      README.txt            ← auto-regenerated on every launch
      MyGenerator.cs        ← your custom generator
    progress/
      my_model.progress.json  ← in-progress save, deleted on Stop/Completion
    material_mappings.json  ← persistent palette → block mappings
```

> Upgrading from an older version? The old `obj_imports/` folder is automatically migrated to `mesh_imports/` on first launch.

---

## Known limits & tips

- **Chisel block limit:** vanilla allows max 16 distinct materials per chisel block. If a block region needs more colors, the mod keeps the most-used 15 and remaps the rest to the nearest match — no holes.
- **Inventory requirements:** the mod can only carve if the required blocks are actually in your hotbar or backpack. Keep a stack of each mapped block on you.
- **Server latency:** the adaptive throttle detects lag and slows down automatically. On multiplayer you may see lower throughput than singleplayer.
- **Big models / verification:** after the main pass the mod waits for the server to finish applying before verifying, then corrects only genuine misses — so even large models finish cleanly without re-flooding the (even integrated singleplayer) server.
- **Model size:** very large models (> 1 M voxels) work but preview and generation are slower; prefer breaking big builds into several `.vox` files.
- **Overlapping model footprint:** if the model lands on top of existing chisel blocks, Phase 1 may break them. Pick an empty area or use the hologram to check placement.
- **STL is colorless:** STL carries no color, so an imported STL chisels entirely as the base block you hold.

---

## Credits

- Original Automatic Chiselling — **Skif_97**
- v2.x GUI, multi-color, generators & scripting, hologram, persistence, rotations, mesh import (OBJ/STL/PLY/glTF/GLB), Pixel Art tab, world-copy, AI script helper, server-safe verification — Community contributions


Licensed as a standalone VS mod; see repository for exact terms.
