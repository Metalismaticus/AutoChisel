using System;
using System.Collections.Generic;
using System.Linq;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    /// <summary>
    /// Assign a game block to each palette color via inline dropdowns.
    /// Rows live inside a scrollable inset (same pattern as ModelBrowserDialog).
    /// </summary>
    public class MaterialAssignmentDialog : GuiDialog
    {
        private const int DLG_W = 1040;
        private const int ROW_H = 54;
        // title bar + hint + auto-pick button row (one extra 32-px row vs. before)
        private const int HEADER_H = 108;
        // Max visible rows before the scrollbar kicks in. Capped tighter
        // than the old 8-row limit so the scrollbar handle has noticeable
        // travel — with 8 visible and only 9-10 total rows the handle was
        // nearly full-bar and dragging it felt jerky (one pixel of bar
        // movement = ~5 px of content), which read as "broken scrolling".
        private const int MAX_INSET_H = 6 * ROW_H;
        private const int FOOTER_H = 10;
        private const int PV_SIZE = 300;   // edge of the square 3D preview box (right column)
        private const int PV_MARGIN = 20;  // gap between row inset and preview box

        private readonly string modelName;
        private readonly List<byte> usedIndices;
        private readonly byte[][] palette;
        private readonly MaterialMapping mapping;
        private readonly Action<MaterialMapping> onUpdated;
        private readonly Action onLoadRequested;  // optional — adds a "Load" shortcut so the player doesn't have to close & re-find the row
        private readonly VoxelsStorage storage;  // may be null if caller couldn't build one

        private List<InventoryBlock> candidates = new List<InventoryBlock>();

        // Live dropdown elements (one per row). Tracked so OnMouseWheel can detect
        // an open list and stop the outer rows-scrollbar from scrolling at the
        // same time (the two used to fight over the wheel).
        private readonly List<GuiElementDropDown> dropDowns = new List<GuiElementDropDown>();

        // palette idx → number of distinct chisel-blocks that use that color.
        // Depends only on the voxel data, so computed once at construction.
        private Dictionary<byte, int> colorBlockCounts = new Dictionary<byte, int>();

        // Summary-panel layout
        private const int SUMMARY_COLS = 3;
        private const int SUMMARY_CAPTION_H = 22;
        private const int SUMMARY_ENTRY_H = 20;
        private const int SUMMARY_Y = 102;   // just below the auto-pick toolbar

        private struct SummaryEntry { public double[] Color; public string Text; }

        // --- 3D preview state (same camera conventions as ModelBrowserDialog) ---
        private ElementBounds previewBoxBounds;
        private LoadedTexture previewTexture;
        private double previewYaw = 30 * Math.PI / 180.0;
        private double previewPitch = 20 * Math.PI / 180.0;
        private bool dragging = false;
        private double dragStartX, dragStartY, dragStartYaw, dragStartPitch;
        private long lastDragRebuildMs = 0;

        public override string ToggleKeyCombinationCode => "autochisel_materials";

        private class InventoryBlock
        {
            public string Code;
            public string Name;
            public Block Block;
        }

        public MaterialAssignmentDialog(ICoreClientAPI capi, string modelName,
            List<byte> usedIndices, byte[][] palette,
            MaterialMapping mapping, Action<MaterialMapping> onUpdated,
            VoxelsStorage storage = null,
            Action onLoadRequested = null) : base(capi)
        {
            this.modelName = modelName;
            this.usedIndices = new List<byte>(usedIndices);
            this.palette = palette;
            this.mapping = mapping ?? new MaterialMapping();
            this.onUpdated = onUpdated;
            this.onLoadRequested = onLoadRequested;
            this.storage = storage;
            this.colorBlockCounts = ComputeColorBlockCounts();
            ScanInventory();
            SetupDialog();
            RebuildPreviewTexture();
        }

        /// <summary>
        /// Re-renders the 3D preview texture at the current yaw/pitch. Cheap
        /// (~20-50ms for typical models) so we can call it freely during drag.
        /// Per-slot palette override from the current mapping → preview shows
        /// the actual COLORS OF THE ASSIGNED BLOCKS, not the .vox palette.
        /// </summary>
        private void RebuildPreviewTexture()
        {
            previewTexture?.Dispose();
            previewTexture = null;
            if (storage == null || storage.GetBlockCount() == 0) return;
            var overrideP = BlockColorPicker.BuildPaletteOverride(capi, mapping, usedIndices);
            previewTexture = ModelPreview.CreatePreviewTexture3D(
                capi, storage, PV_SIZE - 10, previewYaw, previewPitch, overrideP);
        }

        /// <summary>Auto-pick every used palette color from the player's real inventory.</summary>
        private void AutoPickFromInventory()
        {
            var pool = BlockColorPicker.InventoryBlocks(capi);
            if (pool.Count == 0) return;
            BlockColorPicker.AutoPick(capi, mapping, usedIndices, palette, pool);
            FinishAutoPick();
        }

        /// <summary>Auto-pick from every chisellable block in the game.</summary>
        private void AutoPickFromAllBlocks()
        {
            BlockColorPicker.AutoPick(capi, mapping, usedIndices, palette,
                BlockColorPicker.AllGameBlocks(capi));
            FinishAutoPick();
        }

        private void FinishAutoPick()
        {
            // Refresh dropdown candidates so newly-picked blocks appear as
            // selectable options (ScanInventory augments with mapping entries).
            ScanInventory();
            onUpdated?.Invoke(mapping);
            SetupDialog();
            RebuildPreviewTexture();
        }

        /// <summary>
        /// Builds the dropdown candidates list: real inventory blocks PLUS any
        /// blocks already present in the mapping (so previously-assigned picks,
        /// including "auto from all blocks" results, stay visible in the dropdown).
        /// AutoPickFromInventory does not read this list — it uses
        /// <see cref="ScanInventoryBlocks"/> directly to avoid pollution.
        /// </summary>
        private void ScanInventory()
        {
            candidates.Clear();
            var seen = new HashSet<int>();
            foreach (var b in ScanInventoryBlocks())
            {
                if (!seen.Add(b.BlockId)) continue;
                candidates.Add(new InventoryBlock
                {
                    Code = b.Code.ToString(),
                    Name = SafeName(b),
                    Block = b
                });
            }
            // Preserve current assignments in the dropdown — including blocks not
            // physically in the inventory — so the player can see and re-select them.
            foreach (var kvp in mapping.Assignments)
            {
                var loc = new AssetLocation(kvp.Value);
                var block = capi.World.GetBlock(loc);
                if (block == null || block.BlockId == 0) continue;
                if (!seen.Add(block.BlockId)) continue;
                candidates.Add(new InventoryBlock
                {
                    Code = kvp.Value,
                    Name = SafeName(block),
                    Block = block
                });
            }
            candidates.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Raw inventory scan — distinct, chisellable, non-liquid blocks the
        /// player has on them right now. Used ONLY by AutoPickFromInventory so
        /// "from inventory" never drifts onto picks from a previous "auto from
        /// all blocks" run.
        /// </summary>
        private List<Block> ScanInventoryBlocks()
        {
            var result = new List<Block>();
            var seen = new HashSet<int>();
            var invMgr = capi.World.Player.InventoryManager;

            void Consider(ItemStack stack)
            {
                if (stack == null || stack.Class != EnumItemClass.Block) return;
                var b = stack.Block;
                if (b == null || b.Code == null || b.BlockId == 0) return;
                try { if (b.IsLiquid()) return; } catch { return; }
                if (seen.Add(b.BlockId)) result.Add(b);
            }

            var hotbar = invMgr.GetOwnInventory(GlobalConstants.hotBarInvClassName);
            if (hotbar != null) foreach (var slot in hotbar) Consider(slot?.Itemstack);
            var backpack = invMgr.GetOwnInventory(GlobalConstants.backpackInvClassName);
            if (backpack != null) foreach (var slot in backpack) Consider(slot?.Itemstack);
            return result;
        }

        private string SafeName(Block block)
        {
            try
            {
                string n = block.GetPlacedBlockName(capi.World, null);
                if (!string.IsNullOrWhiteSpace(n)) return n;
            }
            catch { }
            return block.Code?.ToString() ?? "unknown";
        }

        // ================================================================
        // Needed-blocks calculator
        // ================================================================

        /// <summary>
        /// For each palette color, how many distinct 16³ chisel-blocks contain at
        /// least one voxel of it. This is the per-color "used in N blocks" figure.
        /// </summary>
        private Dictionary<byte, int> ComputeColorBlockCounts()
        {
            var counts = new Dictionary<byte, int>();
            if (storage == null) return counts;
            foreach (var bd in storage.GetVoxelBlocks().Values)
            {
                var seen = new HashSet<byte>();
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 16; y++)
                        for (int z = 0; z < 16; z++)
                            if (bd.Voxels[x, y, z]) seen.Add(bd.MaterialIndex[x, y, z]);
                foreach (var m in seen)
                    counts[m] = counts.TryGetValue(m, out var c) ? c + 1 : 1;
            }
            return counts;
        }

        /// <summary>
        /// Per assigned material (block code), how many distinct chisel-blocks need
        /// that material — i.e. blocks containing ≥1 voxel of ANY color mapped to it.
        /// A block is counted once per material even if several of its colors map to
        /// the same block, which matches how chisel material slots are consumed.
        /// </summary>
        private Dictionary<string, int> ComputeMaterialBlockCounts()
        {
            var result = new Dictionary<string, int>();
            if (storage == null) return result;
            foreach (var bd in storage.GetVoxelBlocks().Values)
            {
                var matsInBlock = new HashSet<string>();
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 16; y++)
                        for (int z = 0; z < 16; z++)
                        {
                            if (!bd.Voxels[x, y, z]) continue;
                            if (mapping.TryGet(bd.MaterialIndex[x, y, z], out AssetLocation loc))
                                matsInBlock.Add(loc.ToString());
                        }
                foreach (var code in matsInBlock)
                    result[code] = result.TryGetValue(code, out var c) ? c + 1 : 1;
            }
            return result;
        }

        private string ResolveBlockNameByCode(string code)
        {
            foreach (var c in candidates)
                if (c.Code == code) return c.Name;
            var b = capi.World.GetBlock(new AssetLocation(code));
            return b != null ? SafeName(b) : code;
        }

        /// <summary>
        /// One summary row per assigned material (swatch = avg palette color of the
        /// colors mapped to it, text = block name × total blocks needed), plus a
        /// trailing "⚠ N unassigned" entry when some colors still lack a material.
        /// </summary>
        private List<SummaryEntry> BuildSummaryEntries()
        {
            var list = new List<SummaryEntry>();
            if (storage == null) return list;

            var matBlockCounts = ComputeMaterialBlockCounts();
            var byMaterial = new Dictionary<string, List<byte>>();
            foreach (var pIdx in usedIndices)
                if (mapping.TryGet(pIdx, out AssetLocation loc))
                {
                    string code = loc.ToString();
                    if (!byMaterial.TryGetValue(code, out var l)) { l = new List<byte>(); byMaterial[code] = l; }
                    l.Add(pIdx);
                }

            foreach (var kv in byMaterial)
            {
                int cnt = matBlockCounts.TryGetValue(kv.Key, out var c) ? c : 0;
                double r = 0, g = 0, bl = 0; int n = 0;
                foreach (var pIdx in kv.Value)
                    if (palette != null && pIdx < palette.Length && palette[pIdx] != null)
                    { r += palette[pIdx][0]; g += palette[pIdx][1]; bl += palette[pIdx][2]; n++; }
                if (n > 0) { r /= n * 255.0; g /= n * 255.0; bl /= n * 255.0; }
                else { r = g = bl = 0.7; }
                // Truncate long block names so each entry stays on ONE line —
                // a wrapped name would spill into the row below and overlap it.
                string name = ResolveBlockNameByCode(kv.Key);
                const int NAME_MAX = 28;
                if (name.Length > NAME_MAX) name = name.Substring(0, NAME_MAX - 1) + "…";
                list.Add(new SummaryEntry
                {
                    Color = new[] { r, g, bl, 1.0 },
                    Text = $"{name}  ×{cnt}"
                });
            }

            list.Sort((a, b) => string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase));

            int unassigned = usedIndices.Count(i => !mapping.Assignments.ContainsKey(i));
            if (unassigned > 0)
                list.Add(new SummaryEntry
                {
                    Color = new[] { 0.5, 0.5, 0.5, 1.0 },
                    Text = $"⚠ {unassigned} {Lang.T("unassigned")}"
                });

            return list;
        }

        private void SetupDialog()
        {
            dropDowns.Clear();

            int totalRows = Math.Max(1, usedIndices.Count);
            int contentH = totalRows * ROW_H;
            int insetH = Math.Min(contentH, MAX_INSET_H);

            // Needed-blocks summary sits between the toolbar and the row inset.
            // Its height (and thus where the inset starts) depends on how many
            // distinct materials the model needs, so compute it up front.
            var summaryEntries = BuildSummaryEntries();
            int summaryRows = (summaryEntries.Count + SUMMARY_COLS - 1) / SUMMARY_COLS;
            int summaryH = summaryEntries.Count == 0
                ? 0
                : SUMMARY_CAPTION_H + summaryRows * SUMMARY_ENTRY_H + 8;

            int insetY = summaryH == 0 ? HEADER_H : SUMMARY_Y + summaryH + 6;

            // The right-hand preview column needs room for the picture, the
            // "drag to rotate" hint, and (if wired) the Load shortcut button
            // sitting underneath. Without the extra reserve the Load button
            // hangs below the dialog frame when the row inset is short
            // (e.g. only 4–6 palette colours).
            int previewColumnH = PV_SIZE + 24;                   // picture + hint
            if (onLoadRequested != null) previewColumnH += 44;   // Load button + gap
            // Dialog height must accommodate the taller of: row inset or preview column.
            int bodyH = Math.Max(insetH, previewColumnH);
            int dlgH = insetY + bodyH + FOOTER_H;

            var dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
            var bgBounds = ElementBounds.Fixed(0, 0, DLG_W, dlgH);

            string[] values = new string[candidates.Count + 1];
            string[] names = new string[candidates.Count + 1];
            values[0] = "";
            names[0] = Lang.T("— not assigned —");
            for (int j = 0; j < candidates.Count; j++)
            {
                values[j + 1] = candidates[j].Code;
                names[j + 1] = candidates[j].Name;
            }

            int assigned = 0;
            foreach (var b in usedIndices)
                if (mapping.Assignments.ContainsKey(b)) assigned++;

            // Truncate aggressively so the title bar fits the close + menu icons
            // even when the locale is Russian (translated prefix is ~20 chars
            // before the model name, so 22 chars + "…" is the safe budget).
            string shortName = modelName;
            const int MAX_TITLE_CHARS = 22;
            if (shortName.Length > MAX_TITLE_CHARS)
                shortName = shortName.Substring(0, MAX_TITLE_CHARS) + "…";

            string hint = candidates.Count == 0
                ? "⚠  No blocks detected in hotbar/backpack. Move some chisellable blocks to inventory and reopen."
                : $"{candidates.Count} block(s) available · {assigned}/{usedIndices.Count} colors assigned";

            // --- Layout ---
            // [ rows inset .............. | preview box ] with PV_MARGIN between them.
            // Reserve the right column for the 3D preview; rows get the rest.
            // insetY was computed above (accounts for the needed-blocks summary).
            int previewX = DLG_W - 20 - PV_SIZE;     // 20 right-margin
            int insetW = previewX - PV_MARGIN - 10;  // 10 left-margin + gap before preview
            var insetBounds = ElementBounds.Fixed(10, insetY, insetW, insetH);
            var scrollbarBounds = insetBounds.RightCopy().WithFixedWidth(20);
            var clipBounds = insetBounds.ForkContainingChild(2, 2, 2, 2);
            var containerBounds = insetBounds.ForkContainingChild(2, 2, 2, 2);

            previewBoxBounds = ElementBounds.Fixed(previewX, insetY, PV_SIZE, PV_SIZE);

            var compo = capi.Gui.CreateCompo("autochisel_materials", dialogBounds)
                .AddShadedDialogBG(bgBounds, true)
                .AddDialogTitleBar($"{Lang.T("Assign Materials")} — {shortName}", () => TryClose())
                .AddStaticText(hint,
                    CairoFont.WhiteDetailText().WithColor(
                        candidates.Count == 0
                            ? new double[] { 0.95, 0.6, 0.4, 1 }
                            : new double[] { 0.75, 0.82, 0.9, 1 }),
                    ElementBounds.Fixed(12, 36, DLG_W - 24, 28));

            // Auto-pick toolbar — picks the closest-matching block per palette
            // color either from the player's inventory or from the full game
            // registry. Result is shown in the preview immediately.
            compo.AddSmallButton(Lang.T("Auto: from inventory"),
                    () => { AutoPickFromInventory(); return true; },
                    ElementBounds.Fixed(12, 70, 200, 28),
                    candidates.Count == 0 ? EnumButtonStyle.Small : EnumButtonStyle.Normal,
                    "btnAutoInv");
            compo.AddSmallButton(Lang.T("Auto: from all blocks"),
                    () => { AutoPickFromAllBlocks(); return true; },
                    ElementBounds.Fixed(220, 70, 200, 28), EnumButtonStyle.Normal, "btnAutoAll");
            compo.AddStaticText(Lang.T("Closest atlas-color match per palette slot."),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.55, 0.65, 0.8, 0.85 }),
                ElementBounds.Fixed(430, 76, DLG_W - 442, 18));

            // --- Needed-blocks summary panel ---
            // Background + swatches are painted first (one custom-draw), then the
            // caption and per-material text labels go on top of it.
            if (summaryEntries.Count > 0)
            {
                int totalBlocks = storage?.GetBlockCount() ?? 0;
                int colW = (DLG_W - 24) / SUMMARY_COLS;
                int gridY = SUMMARY_Y + SUMMARY_CAPTION_H;
                int panelX = 10;
                int panelY = SUMMARY_Y - 2;
                int panelH = summaryH;

                // Capture swatch rectangles relative to the panel origin so the
                // custom-draw can place them regardless of GUI scale.
                var swatches = new List<(double[] col, double rx, double ry)>();
                var labels = new List<(string text, ElementBounds bounds)>();
                for (int i = 0; i < summaryEntries.Count; i++)
                {
                    int col = i % SUMMARY_COLS, row = i / SUMMARY_COLS;
                    int ex = 12 + col * colW;
                    int ey = gridY + row * SUMMARY_ENTRY_H;
                    swatches.Add((summaryEntries[i].Color, ex - panelX, (ey + 1) - panelY));
                    labels.Add((summaryEntries[i].Text,
                        ElementBounds.Fixed(ex + 22, ey, colW - 26, 16)));
                }

                compo.AddStaticCustomDraw(
                    ElementBounds.Fixed(panelX, panelY, DLG_W - 20, panelH), (ctx, s, b) =>
                {
                    ctx.SetSourceRGBA(0.10, 0.12, 0.16, 0.55);
                    ctx.Rectangle(b.drawX, b.drawY, b.InnerWidth, b.InnerHeight);
                    ctx.Fill();
                    ctx.SetSourceRGBA(0.30, 0.34, 0.40, 0.4);
                    ctx.Rectangle(b.drawX, b.drawY, b.InnerWidth, b.InnerHeight);
                    ctx.LineWidth = 1; ctx.Stroke();
                    foreach (var sw in swatches)
                    {
                        double sx = b.drawX + GuiElement.scaled(sw.rx);
                        double sy = b.drawY + GuiElement.scaled(sw.ry);
                        double ss = GuiElement.scaled(14);
                        ctx.SetSourceRGBA(sw.col[0], sw.col[1], sw.col[2], 1);
                        ctx.Rectangle(sx, sy, ss, ss); ctx.Fill();
                        ctx.SetSourceRGBA(0, 0, 0, 0.8);
                        ctx.Rectangle(sx, sy, ss, ss); ctx.LineWidth = 1; ctx.Stroke();
                    }
                });

                compo.AddStaticText(
                    $"{Lang.T("Materials needed")} — {totalBlocks} {Lang.T("blocks total")}",
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.85, 0.9, 1.0, 1 }),
                    ElementBounds.Fixed(14, SUMMARY_Y, DLG_W - 28, 18));

                foreach (var lbl in labels)
                    compo.AddStaticText(lbl.text,
                        CairoFont.WhiteDetailText().WithColor(new double[] { 0.82, 0.86, 0.92, 1 }),
                        lbl.bounds);
            }

            // Inset + clip + container + scrollbar
            compo.AddInset(insetBounds, 3)
                 .BeginClip(clipBounds)
                 .AddContainer(containerBounds, "rows-content")
                 .EndClip();

            // --- 3D preview frame on the right ---
            compo.AddStaticCustomDraw(previewBoxBounds, (ctx, s, b) =>
            {
                ctx.SetSourceRGBA(0.08, 0.08, 0.1, 0.85);
                ctx.Rectangle(b.drawX, b.drawY, b.InnerWidth, b.InnerHeight);
                ctx.Fill();
                ctx.SetSourceRGBA(0.3, 0.32, 0.35, 0.4);
                ctx.Rectangle(b.drawX, b.drawY, b.InnerWidth, b.InnerHeight);
                ctx.LineWidth = 1; ctx.Stroke();
            });
            // Hint below the preview — centred horizontally inside the preview
            // box's column. The `AddStaticText` overload doesn't accept a text
            // orientation, so we use the underlying GuiElementStaticText with
            // EnumTextOrientation.Center to pin the label to the column centre.
            compo.AddInteractiveElement(new GuiElementStaticText(capi,
                Lang.T("Drag to rotate · preview"),
                EnumTextOrientation.Center,
                ElementBounds.Fixed(previewX, insetY + PV_SIZE + 2, PV_SIZE, 18),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.55, 0.65, 0.8, 0.85 })));

            // "Load" shortcut button — centred under the preview so it's
            // visually anchored to the model image. Caller decides whether to
            // wire it (browser passes a closure; other call-sites skip it).
            if (onLoadRequested != null)
            {
                const int LOAD_BTN_W = 160;
                const int LOAD_BTN_H = 32;
                int loadBtnX = previewX + (PV_SIZE - LOAD_BTN_W) / 2;
                int loadBtnY = insetY + PV_SIZE + 24; // 24px below the preview, leaving room for hint above
                compo.AddSmallButton(Lang.T("Load"),
                    () => { onLoadRequested.Invoke(); return true; },
                    ElementBounds.Fixed(loadBtnX, loadBtnY, LOAD_BTN_W, LOAD_BTN_H),
                    EnumButtonStyle.Normal, "btnLoadFromMaterials");
            }

            if (contentH > insetH)
            {
                compo.AddVerticalScrollbar(OnScrollChanged, scrollbarBounds, "rows-scrollbar");
            }

            // Row content width = container width minus scrollbar gutter (so rows don't sit under scrollbar)
            int rowW = insetW - 4 - (contentH > insetH ? 22 : 0);

            // Add rows to container as raw GuiElements (VS DemoScrollingGui pattern)
            var rowsArea = compo.GetContainer("rows-content");
            for (int i = 0; i < usedIndices.Count; i++)
            {
                AddRow(rowsArea, i, values, names, rowW);
            }

            SingleComposer = compo.Compose();

            // Configure scrollbar
            if (contentH > insetH)
            {
                SingleComposer.GetScrollbar("rows-scrollbar")?.SetHeights(insetH, contentH);
                OnScrollChanged(0);
            }
        }

        private void OnScrollChanged(float value)
        {
            var container = SingleComposer?.GetContainer("rows-content");
            if (container == null) return;
            // 2 = the same top-pad clipBounds was forked with. Container's
            // initial fixedY is 2; scroll subtracts the bar value to slide
            // content up. CalcWorldBounds re-projects all children inside
            // the container so the rendered Y matches the new bounds.
            container.Bounds.fixedY = 2 - value;
            container.Bounds.CalcWorldBounds();
        }

        /// <summary>
        /// Builds one row directly inside the scroll container using raw GuiElement constructors.
        /// Row layout (rowW = ~696 without scrollbar, ~674 with):
        ///   swatch[42] · RGB/idx[150] · arrow · dropdown · Clear[60]
        /// </summary>
        private void AddRow(GuiElementContainer rowsArea, int rowIndex,
            string[] values, string[] names, int rowW)
        {
            byte pIdx = usedIndices[rowIndex];
            double rowY = rowIndex * ROW_H;

            byte r = 180, g = 180, b = 180;
            if (palette != null && pIdx < palette.Length && palette[pIdx] != null)
            { r = palette[pIdx][0]; g = palette[pIdx][1]; b = palette[pIdx][2]; }
            double cr = r / 255.0, cg = g / 255.0, cb = b / 255.0;

            // Row card background
            var cardBounds = ElementBounds.Fixed(0, rowY, rowW, ROW_H - 4);
            rowsArea.Add(new GuiElementCustomDraw(capi, cardBounds, (ctx, surface, bb) =>
            {
                ctx.SetSourceRGBA(0.12, 0.13, 0.15, 0.7);
                ctx.Rectangle(bb.drawX, bb.drawY, bb.InnerWidth, bb.InnerHeight);
                ctx.Fill();
            }));

            // Color swatch
            var swatchBounds = ElementBounds.Fixed(8, rowY + 6, 42, 42);
            rowsArea.Add(new GuiElementCustomDraw(capi, swatchBounds, (ctx, surface, bb) =>
            {
                ctx.SetSourceRGBA(cr, cg, cb, 1);
                ctx.Rectangle(bb.drawX, bb.drawY, bb.InnerWidth, bb.InnerHeight);
                ctx.Fill();
                ctx.SetSourceRGBA(0.0, 0.0, 0.0, 1);
                ctx.Rectangle(bb.drawX, bb.drawY, bb.InnerWidth, bb.InnerHeight);
                ctx.LineWidth = 1.5; ctx.Stroke();
            }));

            // RGB + idx
            rowsArea.Add(new GuiElementStaticText(capi, $"RGB {r},{g},{b}",
                EnumTextOrientation.Left, ElementBounds.Fixed(60, rowY + 7, 150, 16),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.9, 0.9, 0.95, 1 })));
            string idxLabel = $"idx {pIdx}";
            if (colorBlockCounts.TryGetValue(pIdx, out int blkCount) && blkCount > 0)
                idxLabel += $" · {blkCount} {Lang.T("blk")}";
            rowsArea.Add(new GuiElementStaticText(capi, idxLabel,
                EnumTextOrientation.Left, ElementBounds.Fixed(60, rowY + 26, 150, 14),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.55, 0.6, 0.65, 1 })));

            // Arrow
            rowsArea.Add(new GuiElementStaticText(capi, "→",
                EnumTextOrientation.Left, ElementBounds.Fixed(215, rowY + 17, 20, 20),
                CairoFont.WhiteSmallishText().WithColor(new double[] { 0.7, 0.75, 0.8, 1 })));

            // Dropdown
            string currentValue = "";
            if (mapping.TryGet(pIdx, out AssetLocation curLoc))
                currentValue = curLoc.ToString();
            int selectedIdx = Array.IndexOf(values, currentValue);
            if (selectedIdx < 0) selectedIdx = 0;

            // Right-side layout: Clear button sits 20px from row edge, dropdown fills space up to it.
            //   dropdown [dropX .. clearX - 8]  ·  Clear [110]  ·  20px right margin
            // Width 110 — "Очистить" (8 chars, taller-than-Latin glyphs)
            // plus button bevel padding needs more room than the previous 90px,
            // which was clipping the final "ь" inside the button frame.
            double clearW = 110;
            double rightMargin = 20;
            double clearX = rowW - rightMargin - clearW;
            double dropX = 240;
            double dropW = clearX - 8 - dropX;

            // Dropdown & Clear share the same visual baseline. The button has a
            // little more intrinsic height for its bevel, so we nudge it 3px up
            // so the "Clear" label sits at the same Y as the dropdown text.
            var dropBounds = ElementBounds.Fixed(dropX, rowY + 15, dropW, 28);
            int capturedIdx = rowIndex;
            var dd = new GuiElementDropDown(capi, values, names, selectedIdx,
                (code, selected) => OnAssignmentChanged(capturedIdx, code),
                dropBounds, CairoFont.WhiteSmallishText(), false);
            rowsArea.Add(dd);
            dropDowns.Add(dd);

            var clearBounds = ElementBounds.Fixed(clearX, rowY + 12, clearW, 28);
            rowsArea.Add(new GuiElementTextButton(capi, Lang.T("Clear"), CairoFont.ButtonText(),
                CairoFont.ButtonPressedText(),
                () => { ClearAssignment(capturedIdx); return true; },
                clearBounds, EnumButtonStyle.Small));
        }

        private void OnAssignmentChanged(int rowIndex, string code)
        {
            if (rowIndex < 0 || rowIndex >= usedIndices.Count) return;
            byte pIdx = usedIndices[rowIndex];
            if (string.IsNullOrEmpty(code))
                mapping.Unassign(pIdx);
            else
                mapping.Assign(pIdx, new AssetLocation(code));
            onUpdated?.Invoke(mapping);
            SetupDialog();
            // Manual dropdown change should also update the preview's atlas colors.
            RebuildPreviewTexture();
        }

        private void ClearAssignment(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= usedIndices.Count) return;
            byte pIdx = usedIndices[rowIndex];
            mapping.Unassign(pIdx);
            onUpdated?.Invoke(mapping);
            SetupDialog();
            RebuildPreviewTexture();
        }

        // ================================================================
        // 3D preview rendering + drag-to-rotate
        // ================================================================

        public override void OnRenderGUI(float deltaTime)
        {
            base.OnRenderGUI(deltaTime);
            if (previewTexture != null && previewTexture.TextureId != 0 && previewBoxBounds != null)
            {
                double inset = GuiElement.scaled(5);
                double x = previewBoxBounds.absX + inset;
                double y = previewBoxBounds.absY + inset;
                double w = previewBoxBounds.OuterWidth - inset * 2;
                double h = previewBoxBounds.OuterHeight - inset * 2;
                capi.Render.Render2DTexturePremultipliedAlpha(
                    previewTexture.TextureId, (float)x, (float)y, (float)w, (float)h, 50f);
            }
        }

        public override void OnMouseWheel(MouseWheelEventArgs args)
        {
            // While a material dropdown's list is open, send the wheel ONLY to it.
            // Otherwise the outer rows-scrollbar also reacts and the list slides
            // out from under the cursor — the "scroll fights scroll" bug.
            foreach (var dd in dropDowns)
            {
                if (dd?.listMenu != null && dd.listMenu.IsOpened)
                {
                    dd.OnMouseWheel(capi, args);
                    args.SetHandled(true);
                    return;
                }
            }
            base.OnMouseWheel(args);
        }

        public override void OnMouseDown(MouseEvent args)
        {
            if (previewBoxBounds != null && IsInside(previewBoxBounds, args.X, args.Y))
            {
                dragging = true;
                dragStartX = args.X; dragStartY = args.Y;
                dragStartYaw = previewYaw; dragStartPitch = previewPitch;
                args.Handled = true;
                return;
            }
            base.OnMouseDown(args);
        }

        public override void OnMouseMove(MouseEvent args)
        {
            if (dragging)
            {
                double dx = args.X - dragStartX;
                double dy = args.Y - dragStartY;
                previewYaw   = dragStartYaw   + dx * (Math.PI / 300.0);
                previewPitch = dragStartPitch - dy * (Math.PI / 300.0);
                if (previewPitch >  Math.PI / 2 - 0.05) previewPitch =  Math.PI / 2 - 0.05;
                if (previewPitch < -Math.PI / 2 + 0.05) previewPitch = -Math.PI / 2 + 0.05;

                long now = capi.ElapsedMilliseconds;
                if (now - lastDragRebuildMs >= 33)
                {
                    lastDragRebuildMs = now;
                    RebuildPreviewTexture();
                }
                args.Handled = true;
                return;
            }
            base.OnMouseMove(args);
        }

        public override void OnMouseUp(MouseEvent args)
        {
            if (dragging)
            {
                dragging = false;
                RebuildPreviewTexture();
                args.Handled = true;
                return;
            }
            base.OnMouseUp(args);
        }

        public override void Dispose()
        {
            previewTexture?.Dispose();
            base.Dispose();
        }

        private static bool IsInside(ElementBounds b, double x, double y)
        {
            return x >= b.absX && x < b.absX + b.OuterWidth
                && y >= b.absY && y < b.absY + b.OuterHeight;
        }
    }
}
