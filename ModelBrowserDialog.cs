using System;
using System.Collections.Generic;
using System.Linq;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using SysPath = System.IO.Path;
using SysIO = System.IO;

namespace AutomaticChiselling
{
    public class ModelInfo
    {
        public string FileName;
        public long FileSize;
        public bool StatsLoaded;
        public bool LoadFailed;     // true if .vox missing / unreadable / 0 blocks
        public int TotalVoxels;
        public int BlockCount;
        public int ChiselOps;
        public float ChiselsNeeded;
        public int SizeX, SizeY, SizeZ;
        public int InteriorFilled;
        public string TimeEstimateSP;
        public LoadedTexture PreviewTexture;

        // Palette info (for colored models)
        public bool IsColored;
        public List<byte> UsedPaletteIndices = new List<byte>();
        public byte[][] Palette;
        public MaterialMapping MaterialMapping = new MaterialMapping();
    }

    public class ModelBrowserDialog : GuiDialog
    {
        private const int CHISEL_DURABILITY = 6000;
        private const float OPS_PER_SEC_SP = 120f;

        private const int DLG_W = 820;
        private const int INSET_H = 550;
        private const int ROW_H = 140;
        private const int TAB_H = 30;

        private List<ModelInfo> models = new List<ModelInfo>();
        private Action<string, MaterialMapping> onModelSelected;
        private Action<VoxelsStorage> onGeneratedModel;
        private int nextStatsIndex = 0;
        private long bgTickId = 0;
        private bool needsRecompose = false;
        private long lastRecomposeMs = 0;
        private const long RECOMPOSE_THROTTLE_MS = 400;
        private ElementBounds insetClipBounds;

        // Vertical offset of first model row (above which lives the loading banner, if any)
        private double rowsStartYOffset = 0;

        // Generators tab inset (used for positioning the preview texture in OnRenderGUI)
        private ElementBounds genInsetBounds;

        // Preview box bounds for Generators tab — properly parented to insetBounds
        // so the texture renders exactly inside the dark frame.
        private ElementBounds genPreviewBoxBounds;

        // Persisted material mappings keyed by model filename. Loaded from disk at
        // construction and re-saved whenever the user edits a mapping. Survives across
        // repeated Z presses AND game restarts.
        private Dictionary<string, MaterialMapping> sessionMaterialMappings
            = new Dictionary<string, MaterialMapping>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Loads persisted mappings from disk into sessionMaterialMappings.</summary>
        private void LoadPersistedMappings()
        {
            try
            {
                string path = ModPaths.MappingsFile;
                if (!SysIO.File.Exists(path)) return;
                string json = SysIO.File.ReadAllText(path);
                var loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<
                    Dictionary<string, MaterialMapping>>(json);
                if (loaded == null) return;
                sessionMaterialMappings.Clear();
                foreach (var kv in loaded)
                    if (kv.Value != null)
                        sessionMaterialMappings[kv.Key] = kv.Value;
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[AutoChisel] Failed to load material mappings: " + e.Message);
            }
        }

        /// <summary>Serializes sessionMaterialMappings to disk.</summary>
        private void SavePersistedMappings()
        {
            try
            {
                string path = ModPaths.MappingsFile;
                SysIO.Directory.CreateDirectory(SysPath.GetDirectoryName(path));
                string json = Newtonsoft.Json.JsonConvert.SerializeObject(
                    sessionMaterialMappings, Newtonsoft.Json.Formatting.Indented);
                SysIO.File.WriteAllText(path, json);
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[AutoChisel] Failed to save material mappings: " + e.Message);
            }
        }

        // Current tab: 0 = Models, 1 = Generators, 2 = Import, 3 = Settings, 4 = Copy
        private int currentTab = 0;

        // Copy mode: external callback to start the in-world flow.
        // Argument is the desired filename (without extension or timestamp).
        public Action<string> OnStartCopyMode;
        private string copyFilenameInput = "copy";

        // Import tab state
        private List<string> importObjFiles = new List<string>();
        private int importSelectedIdx = -1;
        private readonly VoxelizeSettings importSettings = new VoxelizeSettings
        {
            Resolution = 64, FillInterior = true, FlipY = false, SwapYZ = false
        };
        private GeneratedShape importPreviewShape;
        private LoadedTexture importPreviewTexture;
        private string importStatus = "";
        private bool importSaveAsVox = true;
        private ElementBounds importPreviewBoxBounds;
        private ElementBounds importInsetBounds;
        private string importLastBuiltFor = ""; // "path|res|fill|flipY|swapYZ" — skip voxelization if unchanged

        // 3D preview camera (yaw/pitch in radians). Default to a three-quarter iso view.
        private double importPreviewYaw = 30 * Math.PI / 180.0;
        private double importPreviewPitch = 20 * Math.PI / 180.0;
        private string importTextureKey = ""; // cache: textures depend on voxelized shape AND camera angles

        // Mouse-drag rotation state (Import tab only)
        private bool importDragging = false;
        private double importDragStartX, importDragStartY;
        private double importDragStartYaw, importDragStartPitch;
        private long importLastDragRebuildMs = 0;

        // Palette picks for the import preview — same idea as genPickedMapping in
        // the Generators tab. When non-empty, the OBJ preview re-renders with the
        // chosen blocks' atlas colours, and saving the .vox writes a sidecar
        // mapping so the Models tab loads it pre-assigned. Cleared automatically
        // whenever the voxelization signature changes (palette IDs would shift).
        private MaterialMapping importPickedMapping;
        private VoxelsStorage cachedImportStorage; // last storage built for the preview

        // 3D preview camera for Generators tab (same iso defaults as Import).
        private double genPreviewYaw = 30 * Math.PI / 180.0;
        private double genPreviewPitch = 20 * Math.PI / 180.0;
        private VoxelsStorage cachedGeneratorStorage; // last generated storage, used for camera-only re-renders
        private bool genDragging = false;
        private double genDragStartX, genDragStartY;
        private double genDragStartYaw, genDragStartPitch;
        private long genLastDragRebuildMs = 0;

        // Generator state.
        // selectedGenerator = -1 → "More online" landing page (no generator UI,
        // no preview, just a callout with the gallery link). Real generators
        // start at 0.
        private List<IShapeGenerator> generators = new List<IShapeGenerator>();
        private int selectedGenerator = -1;
        private Dictionary<string, object> generatorParams = new Dictionary<string, object>();
        private LoadedTexture generatorPreview;
        private bool saveGeneratedToVox = false;

        // Built-in pixel-art generator shown on its own "Pixel Art" tab (tab 5).
        // It reuses the whole Generators-tab machinery (params, preview, color
        // picker, save) via CurrentGen, so there's no duplicated UI code.
        private readonly PixelArtGenerator pixelArtGen = new PixelArtGenerator();
        public const int TAB_PIXELART = 5;

        /// <summary>The generator currently being edited: the built-in Pixel Art
        /// generator on its dedicated tab, otherwise the selected carousel script.
        /// Null on the generators gallery landing page.</summary>
        private IShapeGenerator CurrentGen =>
            currentTab == TAB_PIXELART ? pixelArtGen
            : (selectedGenerator >= 0 && selectedGenerator < generators.Count ? generators[selectedGenerator] : null);

        /// <summary>True on any tab that uses the generator rendering pipeline.</summary>
        private bool IsGeneratorTab => currentTab == 1 || currentTab == TAB_PIXELART;

        // Color-picker state for the Generators tab. Populated by the "Pick"
        // buttons on generators that opt in via SupportsColorPicker. The mapping
        // is rebuilt fresh whenever generator params change (the palette changes
        // with them, so old picks would point at stale slots). Saved alongside
        // the .vox as a sidecar mapping on Generate so the model loads with
        // colors pre-assigned.
        private MaterialMapping genPickedMapping;
        private string genPickedSignature; // params snapshot — clear picks if signature drifts

        // Tracks the currently-open MaterialAssignmentDialog so the in-dialog
        // "Load" shortcut can dismiss itself before invoking onModelSelected.
        private MaterialAssignmentDialog openMaterialDialog;

        // Pre-computed stats for current generator settings
        private class GenStats
        {
            public int TotalVoxels, BlockCount, ChiselOps;
            public float ChiselsNeeded;
            public int SizeX, SizeY, SizeZ;
            public string TimeEstimate;
        }
        private GenStats genStats;

        public override string ToggleKeyCombinationCode => "autochisel_browser";

        public ModelBrowserDialog(ICoreClientAPI capi, Action<string, MaterialMapping> onSelected,
            Action<VoxelsStorage> onGenerated) : base(capi)
        {
            onModelSelected = onSelected;
            onGeneratedModel = onGenerated;
            LoadGenerators();
            LoadPersistedMappings();
        }

        private void LoadGenerators()
        {
            generators.Clear();
            // No built-ins anymore — every generator is a user script in autochisel/scripts/.
            // See examples/generators/ in the mod source for ready-to-drop reference shapes.
            generators.AddRange(ScriptLoader.LoadUserGenerators(capi));
            ResetGeneratorParams();
        }

        private void ResetGeneratorParams()
        {
            generatorParams.Clear();
            var gen = CurrentGen;
            if (gen != null)
            {
                foreach (var p in gen.Parameters)
                    generatorParams[p.Id] = p.Default;
            }
        }

        /// <summary>Safely reads an int param (for UI rendering of sliders).</summary>
        private int ParamInt(string id, int fallback)
        {
            if (!generatorParams.TryGetValue(id, out var v) || v == null) return fallback;
            if (v is int i) return i;
            if (v is bool b) return b ? 1 : 0;
            int.TryParse(v.ToString(), out int parsed);
            return parsed;
        }

        private bool ParamBool(string id, bool fallback)
        {
            if (!generatorParams.TryGetValue(id, out var v) || v == null) return fallback;
            if (v is bool b) return b;
            if (v is int i) return i != 0;
            bool.TryParse(v.ToString(), out bool parsed);
            return parsed;
        }

        private string ParamString(string id, string fallback)
        {
            if (!generatorParams.TryGetValue(id, out var v) || v == null) return fallback;
            return v.ToString();
        }

        // ================================================================
        // Model scanning + background stats (same as before)
        // ================================================================

        private void ScanFileList()
        {
            foreach (var m in models) m.PreviewTexture?.Dispose();
            models.Clear();
            nextStatsIndex = 0;
            foreach (var file in ModPaths.GetAllVoxFiles())
            {
                try
                {
                    models.Add(new ModelInfo
                    {
                        FileName = SysPath.GetFileNameWithoutExtension(file),
                        FileSize = new SysIO.FileInfo(file).Length,
                        StatsLoaded = false, TimeEstimateSP = "..."
                    });
                }
                catch { }
            }
        }

        private void BackgroundComputeTick(float dt)
        {
            if (nextStatsIndex >= models.Count)
            {
                capi.World.UnregisterGameTickListener(bgTickId);
                bgTickId = 0;
                return;
            }
            var m = models[nextStatsIndex];
            try
            {
                var storage = new VoxelsStorage(m.FileName);
                if (storage.GetBlockCount() > 0)
                {
                    // Apply any saved color assignments BEFORE counting ops — coloring
                    // adds REMOVE+ADD per colored voxel which can dwarf the raw carving
                    // count (and the resulting time estimate). Without this the listed
                    // time was carving-only, badly underestimating large colored models.
                    if (sessionMaterialMappings.TryGetValue(m.FileName, out var cached))
                    {
                        m.MaterialMapping = cached.Clone();
                        storage.MaterialMapping = cached.Clone();
                    }

                    int ops = ChiselConveyor.CountChiselOperations(storage);
                    var dims = storage.GetModelDimensions();
                    m.TotalVoxels = storage.GetTotalVoxelCount();
                    m.BlockCount = storage.OriginalBlockCount;
                    m.ChiselOps = ops;
                    m.ChiselsNeeded = (float)Math.Ceiling(ops / (double)CHISEL_DURABILITY * 10) / 10f;
                    m.SizeX = dims.X; m.SizeY = dims.Y; m.SizeZ = dims.Z;
                    m.InteriorFilled = storage.InteriorVoxelsFilled;
                    m.TimeEstimateSP = FormatTime(ChiselConveyor.EstimateSeconds(capi, ops));
                    m.PreviewTexture = ModelPreview.CreatePreviewTexture(capi, storage);
                    m.IsColored = storage.IsColored;
                    m.UsedPaletteIndices = new List<byte>(storage.UsedPaletteIndices);
                    m.Palette = storage.Palette;
                }
                else
                {
                    // File parsed but contains no usable voxel data — treat as broken.
                    m.LoadFailed = true;
                }
            }
            catch { m.LoadFailed = true; }
            // Mark stats "loaded" in BOTH the success and failure paths so the row
            // stops saying "Loading stats..." forever; AddModelRow then chooses
            // between normal stats and a "Failed to load" message based on LoadFailed.
            m.StatsLoaded = true;
            nextStatsIndex++;
            needsRecompose = true;
        }

        static string FormatTime(int s)
        {
            if (s < 60) return $"~{Math.Max(1, s)} sec";
            if (s < 3600) return $"~{s / 60} min";
            int h = s / 3600, m2 = (s % 3600) / 60;
            return m2 > 0 ? $"~{h}h {m2}m" : $"~{h}h";
        }

        // ================================================================
        // GUI Setup — tabs + content
        // ================================================================

        private void SetupDialog()
        {
            var dialogBounds = ElementStdBounds.AutosizedMainDialog
                .WithAlignment(EnumDialogArea.CenterMiddle);

            // Tab buttons above inset
            var tabBounds = ElementBounds.Fixed(0, GuiStyle.TitleBarHeight, DLG_W, TAB_H);
            double contentTop = GuiStyle.TitleBarHeight + TAB_H + 5;

            // Inset area for content
            var insetBounds = ElementBounds.Fixed(0, contentTop, DLG_W, INSET_H);
            var scrollbarBounds = insetBounds.RightCopy().WithFixedWidth(20);

            insetClipBounds = insetBounds.ForkContainingChild(
                GuiStyle.HalfPadding, GuiStyle.HalfPadding,
                GuiStyle.HalfPadding, GuiStyle.HalfPadding);
            var containerBounds = insetBounds.ForkContainingChild(
                GuiStyle.HalfPadding, GuiStyle.HalfPadding,
                GuiStyle.HalfPadding, GuiStyle.HalfPadding);

            // Open Folder button at bottom
            var folderBtnBounds = ElementBounds.Fixed(0, contentTop + INSET_H + 8, 140, 25);

            var bgBounds = ElementBounds.Fill
                .WithFixedPadding(GuiStyle.ElementToDialogPadding)
                .WithSizing(ElementSizing.FitToChildren)
                .WithChildren(tabBounds, insetBounds, scrollbarBounds, folderBtnBounds);

            var comp = capi.Gui.CreateCompo("modelbrowser", dialogBounds)
                .AddShadedDialogBG(bgBounds)
                .AddDialogTitleBar("AutoChisel Browser", () => TryClose())
                .BeginChildElements();

            // Tab buttons (6 tabs @ 120 wide, step 125, starting at x=5).
            const int TW = 120, TS = 125;
            double ty = GuiStyle.TitleBarHeight + 2;
            var tbModels   = ElementBounds.Fixed(5 + 0 * TS, ty, TW, TAB_H - 4);
            var tbGen      = ElementBounds.Fixed(5 + 1 * TS, ty, TW, TAB_H - 4);
            var tbImport   = ElementBounds.Fixed(5 + 2 * TS, ty, TW, TAB_H - 4);
            var tbPixel    = ElementBounds.Fixed(5 + 3 * TS, ty, TW, TAB_H - 4);
            var tbCopy     = ElementBounds.Fixed(5 + 4 * TS, ty, TW, TAB_H - 4);
            var tbSettings = ElementBounds.Fixed(5 + 5 * TS, ty, TW, TAB_H - 4);
            comp.AddSmallButton(Lang.T("Models"), () => { SwitchTab(0); return true; },
                tbModels, currentTab == 0 ? EnumButtonStyle.Normal : EnumButtonStyle.Small, "tabModels");
            comp.AddSmallButton(Lang.T("Generators"), () => { SwitchTab(1); return true; },
                tbGen, currentTab == 1 ? EnumButtonStyle.Normal : EnumButtonStyle.Small, "tabGenerators");
            comp.AddSmallButton(Lang.T("Import Mesh"), () => { SwitchTab(2); return true; },
                tbImport, currentTab == 2 ? EnumButtonStyle.Normal : EnumButtonStyle.Small, "tabImport");
            comp.AddSmallButton(Lang.T("Pixel Art"), () => { SwitchTab(TAB_PIXELART); return true; },
                tbPixel, currentTab == TAB_PIXELART ? EnumButtonStyle.Normal : EnumButtonStyle.Small, "tabPixel");
            comp.AddSmallButton(Lang.T("Copy"), () => { SwitchTab(4); return true; },
                tbCopy, currentTab == 4 ? EnumButtonStyle.Normal : EnumButtonStyle.Small, "tabCopy");
            comp.AddSmallButton(Lang.T("Settings"), () => { SwitchTab(3); return true; },
                tbSettings, currentTab == 3 ? EnumButtonStyle.Normal : EnumButtonStyle.Small, "tabSettings");

            // Content
            comp.AddInset(insetBounds, 3);

            // Open Folder button — on both tabs
            comp.AddSmallButton(Lang.T("Open Folder"), OnOpenFolder,
                folderBtnBounds, EnumButtonStyle.Small, "btnOpenFolder");

            if (currentTab == 0)
            {
                // --- MODELS TAB ---
                int loadedCount = 0;
                foreach (var mm in models) if (mm.StatsLoaded) loadedCount++;
                bool showBanner = models.Count > 0 && loadedCount < models.Count;
                const int BANNER_H = 40;

                float scrollTotalH = Math.Max(models.Count, 1) * ROW_H + (showBanner ? BANNER_H : 0);

                comp.BeginClip(insetClipBounds)
                    .AddContainer(containerBounds, "scroll-content")
                    .EndClip()
                    .AddVerticalScrollbar(OnNewScrollbarValue, scrollbarBounds, "scrollbar")
                    .EndChildElements();

                // Add rows to container BEFORE Compose (VS DemoScrollingGui pattern)
                var scrollArea = comp.GetContainer("scroll-content");
                double rowStartY = 0;
                rowsStartYOffset = 0;

                if (models.Count == 0)
                {
                    var emptyBounds = ElementBounds.Fixed(0, 0, DLG_W - 25, ROW_H);
                    scrollArea.Add(new GuiElementStaticText(capi,
                        "No .vox models found.", EnumTextOrientation.Center,
                        emptyBounds, CairoFont.WhiteSmallText()));
                }
                else
                {
                    // Loading banner at the top — visible while background stats are loading
                    if (showBanner)
                    {
                        var bannerBounds = ElementBounds.Fixed(0, 0, DLG_W - 25, BANNER_H - 4);
                        float progressPct = loadedCount / (float)models.Count;
                        int capturedLoaded = loadedCount;
                        int capturedTotal = models.Count;
                        scrollArea.Add(new GuiElementCustomDraw(capi, bannerBounds, (ctx, surface, b) =>
                        {
                            // Background
                            ctx.SetSourceRGBA(0.22, 0.2, 0.14, 0.9);
                            RoundRect(ctx, b.drawX + 2, b.drawY + 2, b.InnerWidth - 4, b.InnerHeight - 4, 4);
                            ctx.Fill();
                            ctx.SetSourceRGBA(0.5, 0.42, 0.22, 0.5);
                            RoundRect(ctx, b.drawX + 2, b.drawY + 2, b.InnerWidth - 4, b.InnerHeight - 4, 4);
                            ctx.LineWidth = 1; ctx.Stroke();
                            // Progress bar
                            double barY = b.drawY + b.InnerHeight - 8;
                            double barMaxW = b.InnerWidth - 12;
                            ctx.SetSourceRGBA(0.3, 0.3, 0.3, 0.6);
                            RoundRect(ctx, b.drawX + 6, barY, barMaxW, 4, 2); ctx.Fill();
                            ctx.SetSourceRGBA(0.55, 0.85, 0.55, 0.95);
                            RoundRect(ctx, b.drawX + 6, barY, barMaxW * progressPct, 4, 2); ctx.Fill();
                            // Text
                            ctx.SetSourceRGBA(0.95, 0.88, 0.7, 1);
                            ctx.SelectFontFace("Sans", FontSlant.Normal, FontWeight.Bold);
                            ctx.SetFontSize(GuiElement.scaled(13));
                            string label = $"Loading model stats...  {capturedLoaded} / {capturedTotal}";
                            var ext = ctx.TextExtents(label);
                            ctx.MoveTo(b.drawX + (b.InnerWidth - ext.Width) / 2, b.drawY + 18);
                            ctx.ShowText(label);
                        }));
                        rowStartY = BANNER_H;
                        rowsStartYOffset = BANNER_H;
                    }

                    var rowBounds = ElementBounds.Fixed(0, rowStartY, DLG_W - 25, ROW_H);
                    for (int i = 0; i < models.Count; i++)
                        AddModelRow(scrollArea, models[i], i, ref rowBounds);
                }

                // Single Compose
                SingleComposer = comp.Compose();
                SingleComposer.GetScrollbar("scrollbar")?.SetHeights((float)INSET_H, scrollTotalH);
                OnNewScrollbarValue(0);
            }
            else if (currentTab == 3)
            {
                // --- SETTINGS TAB ---
                // Wrap in clip + container + scrollbar so the language picker +
                // SP/MP rows + reach + footnotes fit without being clipped, even
                // when Russian text reflows the description blocks taller.
                comp.BeginClip(insetClipBounds)
                    .AddContainer(containerBounds, "settings-content")
                    .EndClip()
                    .AddVerticalScrollbar(OnSettingsScrollChanged, scrollbarBounds, "settings-scrollbar");
                comp.EndChildElements();
                int settingsContentH = BuildSettingsTab(comp, insetBounds);
                SingleComposer = comp.Compose();
                SingleComposer.GetScrollbar("settings-scrollbar")?.SetHeights((float)INSET_H, settingsContentH);
                OnSettingsScrollChanged(0);
            }
            else if (currentTab == 2)
            {
                // --- IMPORT TAB (OBJ → voxel) ---
                // Mirrors the Generators tab: clip + full-width scroll container
                // + scrollbar at the right edge of the inset. The preview box is
                // drawn at composer level (NOT inside the scrolling container),
                // so it stays fixed in place while only the controls scroll.
                comp.BeginClip(insetClipBounds)
                    .AddContainer(containerBounds, "import-scroll")
                    .EndClip()
                    .AddVerticalScrollbar(OnImportScrollChanged, scrollbarBounds, "import-scrollbar");
                comp.EndChildElements();
                int importContentH = BuildImportTab(comp, insetBounds);
                SingleComposer = comp.Compose();
                SingleComposer.GetScrollbar("import-scrollbar")?.SetHeights((float)INSET_H, importContentH);
                OnImportScrollChanged(0);
            }
            else if (currentTab == 4)
            {
                // --- COPY TAB (sample world chisel blocks → .vox) ---
                BuildCopyTab(comp, insetBounds);
                SingleComposer = comp.Compose();
            }
            else
            {
                // --- GENERATORS TAB ---
                // Same structure as Models tab: clip + container + scrollbar — consistent UX.
                comp.BeginClip(insetClipBounds)
                    .AddContainer(containerBounds, "gen-content")
                    .EndClip()
                    .AddVerticalScrollbar(OnGenScrollChanged, scrollbarBounds, "gen-scrollbar");

                // Preview box — only on real generator pages. Gallery page
                // (selectedGenerator == -1) is a full-width landing card and
                // shouldn't have an empty preview frame next to it. The Pixel
                // Art tab always shows the preview (it has no gallery page).
                if (currentTab == TAB_PIXELART || selectedGenerator >= 0)
                {
                    const int PV_SIZE = 330;
                    int rightMargin = 20;
                    int topMargin = 10;
                    int leftMargin = DLG_W - PV_SIZE - rightMargin;
                    int bottomMargin = INSET_H - topMargin - PV_SIZE;
                    genPreviewBoxBounds = insetBounds.ForkContainingChild(
                        leftMargin, topMargin, rightMargin, bottomMargin);

                    comp.AddStaticCustomDraw(genPreviewBoxBounds, (ctx, s, b) =>
                    {
                        ctx.SetSourceRGBA(0.08, 0.08, 0.1, 0.85);
                        RoundRect(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight, 4);
                        ctx.Fill();
                        ctx.SetSourceRGBA(0.3, 0.32, 0.35, 0.4);
                        RoundRect(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight, 4);
                        ctx.LineWidth = 1; ctx.Stroke();
                    });
                }
                else
                {
                    // Clear stale bounds so OnRenderGUI doesn't try to paint into
                    // them on the gallery page.
                    genPreviewBoxBounds = null;
                }

                comp.EndChildElements();

                UpdateGeneratorPreview();
                genInsetBounds = insetBounds;

                var genArea = comp.GetContainer("gen-content");
                int contentH = BuildGeneratorUI(genArea);

                SingleComposer = comp.Compose();
                ApplyPendingTextInputValues();

                SingleComposer.GetScrollbar("gen-scrollbar")?.SetHeights((float)INSET_H, contentH);
                OnGenScrollChanged(0);
            }
        }

        private void OnGenScrollChanged(float value)
        {
            var container = SingleComposer?.GetContainer("gen-content");
            if (container == null) return;
            container.Bounds.fixedY = 3 - value;
            container.Bounds.CalcWorldBounds();
        }

        private void OnSettingsScrollChanged(float value)
        {
            var container = SingleComposer?.GetContainer("settings-content");
            if (container == null) return;
            container.Bounds.fixedY = 3 - value;
            container.Bounds.CalcWorldBounds();
        }

        private void OnImportScrollChanged(float value)
        {
            var container = SingleComposer?.GetContainer("import-scroll");
            if (container == null) return;
            container.Bounds.fixedY = 3 - value;
            container.Bounds.CalcWorldBounds();
        }

        // ================================================================
        // Models tab — row builder (same pattern as before)
        // ================================================================

        private void AddModelRow(GuiElementContainer scrollArea, ModelInfo m, int idx, ref ElementBounds rowBounds)
        {
            var cardBounds = rowBounds.FlatCopy();
            var previewTex = m.PreviewTexture;
            scrollArea.Add(new GuiElementCustomDraw(capi, cardBounds, (ctx, surface, b) =>
            {
                ctx.SetSourceRGBA(0.18, 0.18, 0.2, 0.7);
                RoundRect(ctx, b.drawX + 2, b.drawY + 1, b.InnerWidth - 4, b.InnerHeight - 3, 3);
                ctx.Fill();
                ctx.SetSourceRGBA(0.4, 0.42, 0.45, 0.4);
                RoundRect(ctx, b.drawX + 2, b.drawY + 1, b.InnerWidth - 4, b.InnerHeight - 3, 3);
                ctx.LineWidth = 1; ctx.Stroke();

                double pvX = b.drawX + 6, pvY = b.drawY + 6, pvS = b.InnerHeight - 12;
                ctx.SetSourceRGBA(0.1, 0.1, 0.12, 0.9);
                RoundRect(ctx, pvX, pvY, pvS, pvS, 3); ctx.Fill();
                if (previewTex == null || previewTex.TextureId == 0)
                {
                    ctx.SetSourceRGBA(0.35, 0.35, 0.4, 0.7);
                    ctx.SelectFontFace("Sans", FontSlant.Normal, FontWeight.Bold);
                    ctx.SetFontSize(GuiElement.scaled(10));
                    var ext = ctx.TextExtents(".vox");
                    ctx.MoveTo(pvX + (pvS - ext.Width) / 2, pvY + (pvS + ext.Height) / 2);
                    ctx.ShowText(".vox");
                }
            }));

            // Layout (symmetric gaps). Card width is DLG_W-25 (scrollbar takes 25px on right).
            //   preview  [128]  ←26→  text  ←26→  buttons  [110]  ←20→ card edge
            //   x=6..134       160..639           665..775             775..795
            // Buttons live at x=DLG_W-155 (=665), 110 wide, ending at DLG_W-45 (=775).
            // Width 110 (was 85) so longer translations like RU "Загрузить" fit.
            double tx = 160, tw = DLG_W - tx - 181;

            // Line 1 — filename (bold, white). Truncated so timestamp-style
            // file names don't run under the Load button.
            scrollArea.Add(new GuiElementStaticText(capi, $"{TruncateName(m.FileName)}.vox",
                EnumTextOrientation.Left, ElementBounds.Fixed(tx, rowBounds.fixedY + 10, tw, 22),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));

            if (m.StatsLoaded && m.LoadFailed)
            {
                // Single red message instead of fake zero-stats — users were seeing
                // "0 ops · 0 voxels · ..." for unreadable .vox files which looked
                // like a real "tiny model" rather than a load failure.
                scrollArea.Add(new GuiElementStaticText(capi,
                    "Failed to load (.vox is missing, corrupted, or empty)",
                    EnumTextOrientation.Left,
                    ElementBounds.Fixed(tx, rowBounds.fixedY + 50, tw, 16),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.95, 0.45, 0.45, 1 })));
            }
            else if (m.StatsLoaded)
            {
                // Line 2 — dimensions (blue)
                scrollArea.Add(new GuiElementStaticText(capi,
                    $"{m.SizeX} × {m.SizeZ} × {m.SizeY}  voxels",
                    EnumTextOrientation.Left, ElementBounds.Fixed(tx, rowBounds.fixedY + 36, tw, 16),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.55, 0.78, 0.98, 1 })));

                // Line 3 — chisel-steel + blocks (gold)
                scrollArea.Add(new GuiElementStaticText(capi,
                    $"{m.ChiselsNeeded:F1} chisel-steel   ·   {m.BlockCount:N0} blocks",
                    EnumTextOrientation.Left, ElementBounds.Fixed(tx, rowBounds.fixedY + 58, tw, 16),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.97, 0.85, 0.45, 1 })));

                // Line 4 — time + ops (green)
                string opsLine = $"{m.TimeEstimateSP}   ·   {m.ChiselOps:N0} ops   ·   {m.TotalVoxels:N0} voxels";
                if (m.InteriorFilled > 0) opsLine += $"   (−{m.InteriorFilled:N0} interior)";
                scrollArea.Add(new GuiElementStaticText(capi, opsLine,
                    EnumTextOrientation.Left, ElementBounds.Fixed(tx, rowBounds.fixedY + 80, tw, 16),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.55, 0.9, 0.55, 1 })));

                // Line 5 — palette swatches + counter (only for colored models)
                if (m.IsColored && m.UsedPaletteIndices != null && m.UsedPaletteIndices.Count > 0)
                {
                    int assigned = m.MaterialMapping?.AssignedCount ?? 0;
                    int total = m.UsedPaletteIndices.Count;

                    var paletteCopy = m.Palette;
                    var usedCopy = new List<byte>(m.UsedPaletteIndices);

                    // Swatches on the left
                    int swatchCount = Math.Min(usedCopy.Count, 16);
                    double swatchSize = 14;
                    double gap = 3;
                    double swatchesWidth = swatchCount * (swatchSize + gap);

                    var paletteBounds = ElementBounds.Fixed(tx, rowBounds.fixedY + 108, swatchesWidth, swatchSize);
                    scrollArea.Add(new GuiElementCustomDraw(capi, paletteBounds, (ctx, surface, b) =>
                    {
                        for (int i = 0; i < swatchCount; i++)
                        {
                            byte pIdx = usedCopy[i];
                            double sx = b.drawX + i * (swatchSize + gap);
                            double sy = b.drawY;
                            if (paletteCopy != null && pIdx < paletteCopy.Length && paletteCopy[pIdx] != null)
                            {
                                var c = paletteCopy[pIdx];
                                ctx.SetSourceRGBA(c[0] / 255.0, c[1] / 255.0, c[2] / 255.0, 1);
                            }
                            else ctx.SetSourceRGBA(0.5, 0.5, 0.5, 1);
                            RoundRect(ctx, sx, sy, swatchSize, swatchSize, 2);
                            ctx.Fill();
                            ctx.SetSourceRGBA(0.0, 0.0, 0.0, 0.9);
                            RoundRect(ctx, sx, sy, swatchSize, swatchSize, 2);
                            ctx.LineWidth = 1; ctx.Stroke();
                        }
                    }));

                    // Counter label to the right of swatches
                    double labelX = tx + swatchesWidth + 10;
                    string counter = $"{assigned} / {total} assigned";
                    var counterColor = assigned == total && total > 0
                        ? new double[] { 0.55, 0.9, 0.65, 1 }   // green if all assigned
                        : new double[] { 0.75, 0.72, 0.85, 1 }; // muted purple otherwise
                    scrollArea.Add(new GuiElementStaticText(capi, counter,
                        EnumTextOrientation.Left, ElementBounds.Fixed(labelX, rowBounds.fixedY + 108, 200, 16),
                        CairoFont.WhiteDetailText().WithColor(counterColor)));
                }
            }
            else
            {
                scrollArea.Add(new GuiElementStaticText(capi,
                    $"Loading stats… ({m.FileSize / 1024} KB)", EnumTextOrientation.Left,
                    ElementBounds.Fixed(tx, rowBounds.fixedY + 50, tw, 16),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.5, 0.5, 0.5, 1 })));
            }

            // Right-side buttons — sit inside the card with a 25px margin from card edge.
            // For colored models: Load (top) + Colors (bottom), centered as a pair.
            // For mono-color models: only Load, vertically centered in the card.
            // While stats are loading, no buttons are shown — prevents clicking on rows whose
            // data isn't ready, and avoids the jitter from repeated recomposes.
            int capturedIdx = idx;
            // Width 110 (was 85) so longer translations like RU "Загрузить" /
            // "Цвета" / "Просмотр" fit without being truncated.
            double btnW = 110, btnH = 32;
            double btnX = DLG_W - 25 - 20 - btnW;

            if (m.StatsLoaded && m.LoadFailed)
            {
                // No buttons for broken models — clicking either would crash on
                // re-loading the unreadable .vox.
                double centerY = (ROW_H - 20) / 2.0;
                scrollArea.Add(new GuiElementStaticText(capi, "—", EnumTextOrientation.Center,
                    ElementBounds.Fixed(btnX, rowBounds.fixedY + centerY, btnW, 20),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.6, 0.35, 0.35, 0.9 })));
            }
            else if (m.StatsLoaded)
            {
                if (m.IsColored)
                {
                    // Two buttons stacked, centered vertically (ROW_H=140, total height 32+12+32=76 → top at y=32)
                    double topY = (ROW_H - (btnH * 2 + 12)) / 2.0;
                    scrollArea.Add(new GuiElementTextButton(capi, Lang.T("Load"), CairoFont.ButtonText(),
                        CairoFont.ButtonPressedText(), () => { OnSelectModel(capturedIdx); return true; },
                        ElementBounds.Fixed(btnX, rowBounds.fixedY + topY, btnW, btnH), EnumButtonStyle.Small));
                    scrollArea.Add(new GuiElementTextButton(capi, Lang.T("Colors"), CairoFont.ButtonText(),
                        CairoFont.ButtonPressedText(), () => { OpenMaterialAssignment(capturedIdx); return true; },
                        ElementBounds.Fixed(btnX, rowBounds.fixedY + topY + btnH + 12, btnW, btnH), EnumButtonStyle.Small));
                }
                else
                {
                    // Mono-color: Load + Preview stacked (no palette to assign).
                    double topY = (ROW_H - (btnH * 2 + 12)) / 2.0;
                    scrollArea.Add(new GuiElementTextButton(capi, Lang.T("Load"), CairoFont.ButtonText(),
                        CairoFont.ButtonPressedText(), () => { OnSelectModel(capturedIdx); return true; },
                        ElementBounds.Fixed(btnX, rowBounds.fixedY + topY, btnW, btnH), EnumButtonStyle.Small));
                    scrollArea.Add(new GuiElementTextButton(capi, Lang.T("Preview"), CairoFont.ButtonText(),
                        CairoFont.ButtonPressedText(), () => { OpenModelPreview(capturedIdx); return true; },
                        ElementBounds.Fixed(btnX, rowBounds.fixedY + topY + btnH + 12, btnW, btnH), EnumButtonStyle.Small));
                }
            }
            else
            {
                // Subtle "pending" label where Load button would go — keeps the column alignment
                double centerY = (ROW_H - 20) / 2.0;
                scrollArea.Add(new GuiElementStaticText(capi, "—", EnumTextOrientation.Center,
                    ElementBounds.Fixed(btnX, rowBounds.fixedY + centerY, btnW, 20),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.4, 0.4, 0.45, 0.8 })));
            }

            rowBounds = rowBounds.BelowCopy(fixedDeltaY: 0);
        }

        // ================================================================
        // Generators tab — UI builder
        // ================================================================

        // TextInput references — SetValue must run after Compose.
        private readonly List<(GuiElementTextInput input, string value)> pendingTextInputValues
            = new List<(GuiElementTextInput, string)>();

        /// <summary>
        /// Populate the generator UI inside a scroll container. Returns the total pixel height
        /// of the content (for scrollbar SetHeights).
        /// </summary>
        private int BuildGeneratorUI(GuiElementContainer area)
        {
            // Page navigation has gallery at index -1 plus N real generators
            // (0..N-1). Use modular arithmetic via PageCount = N + 1.
            int pageCount = generators.Count + 1; // gallery + real generators
            // Wrap maps any int to the valid page range [-1 .. N-1]. C#'s %
            // returns the sign of the dividend, so a plain `(v + 1) % count`
            // gives -1 for v=-2 (instead of N-1). The `(x % n + n) % n` trick
            // forces a positive remainder — needed for the left-arrow press
            // on the gallery page (v=-2) to wrap to the LAST generator.
            int Wrap(int v) => (((v + 1) % pageCount) + pageCount) % pageCount - 1;

            // Layout matches the Import OBJ tab (L=15, ROW=38, labelW=170, ctrlX=L+labelW+10).
            const double L = 15;
            const double R = 440;
            const double pvW = 340;
            const double ROW = 38;
            const double labelW = 170;
            const double ctrlX = L + labelW + 10; // = 195, same as OBJ tab
            double y = 15;

            pendingTextInputValues.Clear();

            // Gallery page = -1 → render only the "More generators online" card
            // and skip the parameter / preview UI entirely. (Carousel tab only —
            // the Pixel Art tab has a single fixed generator and no gallery.)
            if (currentTab != TAB_PIXELART && selectedGenerator < 0)
            {
                BuildGalleryPage(area, L, ref y, Wrap);
                return (int)(y + 10);
            }

            var gen = CurrentGen;
            if (gen == null) return (int)(y + 10);

            // ---- Title row ----
            if (currentTab == TAB_PIXELART)
            {
                // Single fixed generator: just a centered title, no < > carousel.
                area.Add(new GuiElementStaticText(capi, gen.Name,
                    EnumTextOrientation.Center, ElementBounds.Fixed(L, y + 5, 304, 22),
                    CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            }
            else
            {
                // ---- Shape: < Name > ----
                // Wider name slot (220) so titles like "Image (pixel art)" don't wrap.
                area.Add(new GuiElementTextButton(capi, "<",
                    CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                    () => { selectedGenerator = Wrap(selectedGenerator - 1); ResetGeneratorParams(); SetupDialog(); return true; },
                    ElementBounds.Fixed(L, y, 32, 28), EnumButtonStyle.Small));

                area.Add(new GuiElementStaticText(capi, gen.Name,
                    EnumTextOrientation.Center, ElementBounds.Fixed(L + 42, y + 5, 220, 22),
                    CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));

                area.Add(new GuiElementTextButton(capi, ">",
                    CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                    () => { selectedGenerator = Wrap(selectedGenerator + 1); ResetGeneratorParams(); SetupDialog(); return true; },
                    ElementBounds.Fixed(L + 272, y, 32, 28), EnumButtonStyle.Small));
            }
            y += 40;

            // ---- Description ----
            // 96px height, then +102 — matches OBJ tab so 4-5 wrapped lines fit
            // even for verbose descriptions without bleeding into parameter rows.
            area.Add(new GuiElementStaticText(capi, gen.Description,
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y, 400, 96),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.6, 0.7, 0.8, 0.8 })));
            y += 102;

            // ---- Parameters ----
            // Layout matches the OBJ tab — labels on the left at L (width labelW),
            // controls start at ctrlX. Dropdowns are wide enough for filenames.
            foreach (var param in gen.Parameters)
            {
                string pId = param.Id;

                area.Add(new GuiElementStaticText(capi, param.Label,
                    EnumTextOrientation.Left, ElementBounds.Fixed(L, y + 6, labelW, 20),
                    CairoFont.WhiteSmallishText()));

                if (param.Type == ParameterType.Checkbox)
                {
                    bool val = ParamBool(pId, param.Default is bool bd && bd);
                    area.Add(new GuiElementTextButton(capi, val ? "ON" : "OFF",
                        CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                        () => { generatorParams[pId] = !ParamBool(pId, false); SetupDialog(); return true; },
                        ElementBounds.Fixed(ctrlX, y, 55, 28), EnumButtonStyle.Small));
                }
                else if (param.Type == ParameterType.Dropdown)
                {
                    string cur = ParamString(pId, "");
                    string[] vals = param.DropdownValues ?? new[] { "(none)" };
                    int idx = Array.IndexOf(vals, cur);
                    if (idx < 0) { idx = 0; if (vals.Length > 0) generatorParams[pId] = vals[0]; }

                    int ic = idx, lc = vals.Length;
                    string[] vc = vals;
                    // Same arrangement as OBJ's File row: [<] [text 170] [>]
                    area.Add(new GuiElementTextButton(capi, "<",
                        CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                        () => { generatorParams[pId] = vc[(ic - 1 + lc) % lc]; SetupDialog(); return true; },
                        ElementBounds.Fixed(ctrlX, y, 32, 28), EnumButtonStyle.Small));
                    // Aggressive filename truncation. The visible bounds is
                    // 170×20 in base GUI units; bold text wraps to a second
                    // line if it can't fit horizontally, so we have to be
                    // strict here. 12 chars + ellipsis is the safe budget
                    // across the GUI scale range users actually run at.
                    string display = vals[idx] ?? "";
                    if (display.Length > 12) display = display.Substring(0, 11) + "…";
                    area.Add(new GuiElementStaticText(capi, display,
                        EnumTextOrientation.Center, ElementBounds.Fixed(ctrlX + 36, y + 6, 170, 20),
                        CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
                    area.Add(new GuiElementTextButton(capi, ">",
                        CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                        () => { generatorParams[pId] = vc[(ic + 1) % lc]; SetupDialog(); return true; },
                        ElementBounds.Fixed(ctrlX + 210, y, 32, 28), EnumButtonStyle.Small));
                }
                else if (param.Type == ParameterType.TextInput)
                {
                    string current = ParamString(pId, param.Default as string ?? "");
                    string display = current;
                    if (string.IsNullOrEmpty(display)) display = "(click to edit)";
                    // 18 chars max so the button text never overlaps the preview box
                    // on the right (button width 235, ~13 px/char bold text).
                    if (display.Length > 18) display = display.Substring(0, 17) + "…";

                    string capturedPId = pId;
                    string capturedLabel = param.Label;
                    area.Add(new GuiElementTextButton(capi, display,
                        CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                        () => { OpenTextInputPopup(capturedPId, capturedLabel); return true; },
                        ElementBounds.Fixed(ctrlX, y, 235, 28), EnumButtonStyle.Small));
                }
                else // Slider
                {
                    int val = ParamInt(pId, param.Default is int di ? di : param.Min);
                    int pMin = param.Min, pMax = param.Max;
                    area.Add(new GuiElementTextButton(capi, "-",
                        CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                        () => { generatorParams[pId] = Math.Max(pMin, ParamInt(pId, pMin) - 1); SetupDialog(); return true; },
                        ElementBounds.Fixed(ctrlX, y, 32, 28), EnumButtonStyle.Small));
                    area.Add(new GuiElementStaticText(capi, val.ToString(),
                        EnumTextOrientation.Center, ElementBounds.Fixed(ctrlX + 36, y + 6, 48, 20),
                        CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
                    area.Add(new GuiElementTextButton(capi, "+",
                        CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                        () => { generatorParams[pId] = Math.Min(pMax, ParamInt(pId, pMin) + 1); SetupDialog(); return true; },
                        ElementBounds.Fixed(ctrlX + 88, y, 32, 28), EnumButtonStyle.Small));
                }
                y += ROW;
            }

            // ---- Separator before action area ----
            y += 8;
            area.Add(new GuiElementCustomDraw(capi, ElementBounds.Fixed(L, y, 400, 1), (ctx, s, b) =>
            {
                ctx.SetSourceRGBA(0.4, 0.4, 0.45, 0.35);
                ctx.MoveTo(b.drawX, b.drawY); ctx.LineTo(b.drawX + b.InnerWidth, b.drawY);
                ctx.LineWidth = 1; ctx.Stroke();
            }));
            y += 10;

            // ---- Color picker row (only for generators that opt in) ----
            // Short labels + generous widths matching the working dialogs in
            // the mod (MaterialAssignmentDialog uses ~10 px/char for buttons).
            // Layout: [Inventory 130] gap [All blocks 130] gap [Reset 80]
            if (gen.SupportsColorPicker)
            {
                // Bilingual hint above the trio so first-time users know what
                // these buttons actually do — auto-pick blocks closest in colour
                // to the model's palette, sourced from either the player's
                // inventory or the full game registry.
                area.Add(new GuiElementStaticText(capi,
                    Lang.T("Auto-pick blocks closest to the model's colours:"),
                    EnumTextOrientation.Left, ElementBounds.Fixed(L, y, 400, 18),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.65, 0.75, 0.88, 0.9 })));
                y += 22;

                bool hasPicks = genPickedMapping != null && !genPickedMapping.IsEmpty;
                area.Add(new GuiElementTextButton(capi, Lang.T("Inventory"),
                    CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                    () => { GenPickFromInventory(); return true; },
                    ElementBounds.Fixed(L, y, 130, 32), EnumButtonStyle.Normal));
                area.Add(new GuiElementTextButton(capi, Lang.T("All blocks"),
                    CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                    () => { GenPickFromAllBlocks(); return true; },
                    ElementBounds.Fixed(L + 140, y, 130, 32), EnumButtonStyle.Normal));
                area.Add(new GuiElementTextButton(capi, Lang.T("Reset"),
                    CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                    () => { GenResetPick(); return true; },
                    ElementBounds.Fixed(L + 280, y, 80, 32),
                    hasPicks ? EnumButtonStyle.Normal : EnumButtonStyle.Small));
                y += 42;
            }

            // ---- Generate button — script picks Save vs Save+Load via gen.Action ----
            string actionLabel = gen.Action == GeneratorAction.SaveAndLoad
                ? Lang.T("Generate · Save · Load")
                : Lang.T("Generate · Save");
            area.Add(new GuiElementTextButton(capi, actionLabel,
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { OnGenerate(); return true; },
                ElementBounds.Fixed(L, y, 240, 34), EnumButtonStyle.Normal));
            y += 50;

            // ---- Separator line ----
            area.Add(new GuiElementCustomDraw(capi, ElementBounds.Fixed(L, y, 400, 1), (ctx, s, b) =>
            {
                ctx.SetSourceRGBA(0.4, 0.4, 0.45, 0.4);
                ctx.MoveTo(b.drawX, b.drawY); ctx.LineTo(b.drawX + b.InnerWidth, b.drawY);
                ctx.LineWidth = 1; ctx.Stroke();
            }));
            y += 12;

            // ---- Stats ----
            if (genStats != null)
            {
                area.Add(new GuiElementStaticText(capi,
                    $"{genStats.SizeX} x {genStats.SizeZ} x {genStats.SizeY}  voxels",
                    EnumTextOrientation.Left, ElementBounds.Fixed(L, y, 400, 18),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.6, 0.78, 0.95, 1 })));
                y += 22;
                area.Add(new GuiElementStaticText(capi,
                    $"{genStats.ChiselsNeeded:F1} chisel-steel          {genStats.BlockCount} blocks",
                    EnumTextOrientation.Left, ElementBounds.Fixed(L, y, 400, 18),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.95, 0.87, 0.5, 1 })));
                y += 22;
                area.Add(new GuiElementStaticText(capi,
                    $"{genStats.TimeEstimate}          {genStats.ChiselOps:N0} ops",
                    EnumTextOrientation.Left, ElementBounds.Fixed(L, y, 400, 18),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.5, 0.88, 0.5, 1 })));
                y += 22;
                area.Add(new GuiElementStaticText(capi,
                    $"{genStats.TotalVoxels:N0} voxels total",
                    EnumTextOrientation.Left, ElementBounds.Fixed(L, y, 400, 16),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.5, 0.55, 0.6, 0.8 })));
                y += 22;
            }
            else
            {
                area.Add(new GuiElementStaticText(capi, "Computing stats...",
                    EnumTextOrientation.Left, ElementBounds.Fixed(L, y, 400, 18),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.5, 0.5, 0.5, 0.7 })));
                y += 22;
            }

            // Preview box is added at composer level in SetupDialog (stays fixed when scrolling).

            return (int)(y + 10);
        }

        /// <summary>
        /// Renders the Generators tab's "More online" landing page (selectedGenerator == -1).
        /// Just navigation arrows + a centred card with description and link button.
        /// No preview, no parameter rows.
        /// </summary>
        private void BuildGalleryPage(GuiElementContainer area, double L, ref double y, Func<int, int> wrap)
        {
            // Page is centred horizontally inside the inset's content width.
            // INNER_W = inset width minus left/right padding the inset itself
            // applies. The earlier hard-coded "L + 10" anchor pinned the card
            // to the left and looked off-balance; this pinning to the inset
            // centre matches what the user expects from a hero/landing card.
            const double INNER_W = DLG_W - 20; // approximate usable width inside inset

            // < title > nav header — sits ABOVE the card, centred. Width 220
            // keeps it visually narrow so the < > arrows hug the title.
            const double NAV_W = 240;
            double navX = (INNER_W - NAV_W) / 2;
            area.Add(new GuiElementTextButton(capi, "<",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { selectedGenerator = wrap(selectedGenerator - 1); genPromptCopied = false; ResetGeneratorParams(); SetupDialog(); return true; },
                ElementBounds.Fixed(navX, y, 32, 28), EnumButtonStyle.Small));
            area.Add(new GuiElementStaticText(capi, Lang.T("More online"),
                EnumTextOrientation.Center, ElementBounds.Fixed(navX + 36, y + 5, NAV_W - 72, 22),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            area.Add(new GuiElementTextButton(capi, ">",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { selectedGenerator = wrap(selectedGenerator + 1); genPromptCopied = false; ResetGeneratorParams(); SetupDialog(); return true; },
                ElementBounds.Fixed(navX + NAV_W - 32, y, 32, 28), EnumButtonStyle.Small));
            y += 56;

            // Hero card — 480 wide so the wrapped description has comfortable
            // measure (the old 380 forced 4-5 narrow lines). Centred in the
            // inset by computing cardX from INNER_W.
            const double CARD_W = 520;
            const double CARD_H = 220;
            double cardX = (INNER_W - CARD_W) / 2;
            area.Add(new GuiElementCustomDraw(capi, ElementBounds.Fixed(cardX, y, CARD_W, CARD_H), (ctx, s, b) =>
            {
                ctx.SetSourceRGBA(0.10, 0.12, 0.18, 0.55);
                RoundRect(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight, 8);
                ctx.Fill();
                ctx.SetSourceRGBA(0.35, 0.45, 0.65, 0.45);
                RoundRect(ctx, b.drawX + 0.5, b.drawY + 0.5, b.InnerWidth - 1, b.InnerHeight - 1, 8);
                ctx.LineWidth = 1; ctx.Stroke();
            }));

            // Title — bold, slightly larger
            area.Add(new GuiElementStaticText(capi, Lang.T("More generators online"),
                EnumTextOrientation.Center,
                ElementBounds.Fixed(cardX, y + 22, CARD_W, 26),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)
                    .WithColor(new double[] { 0.85, 0.92, 1.0, 1.0 })));

            // Description — wraps within the card
            area.Add(new GuiElementStaticText(capi,
                Lang.T("Browse community-made generator scripts: image filters, QR codes, fonts, custom shapes. Drop the downloaded .cs file into autochisel/scripts/ — it appears in this tab next time you open the browser."),
                EnumTextOrientation.Center,
                ElementBounds.Fixed(cardX + 24, y + 60, CARD_W - 48, 100),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.65, 0.75, 0.88, 0.9 })));

            // Centred button at the bottom of the card. Use a real arrow glyph
            // (»→ pair) instead of the box-rendered "↗", which falls back to a
            // placeholder square on the dialog font.
            const double BTN_W = 240, BTN_H = 32;
            area.Add(new GuiElementTextButton(capi, Lang.T("Browse online »"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { OpenGeneratorGallery(); return true; },
                ElementBounds.Fixed(cardX + (CARD_W - BTN_W) / 2, y + CARD_H - BTN_H - 18, BTN_W, BTN_H),
                EnumButtonStyle.Normal));

            y += CARD_H + 14;

            // ---- "Generate one with AI" card ----------------------------------
            // For players who can't find a ready-made script: a step-by-step
            // guide to have Claude / ChatGPT / Gemini write the generator from
            // our README, with one-click "open the scripts folder" and "copy the
            // prompt" buttons so there's nothing to type by hand.
            const double AICARD_H = 300;
            area.Add(new GuiElementCustomDraw(capi, ElementBounds.Fixed(cardX, y, CARD_W, AICARD_H), (ctx, s, b) =>
            {
                ctx.SetSourceRGBA(0.10, 0.16, 0.13, 0.55);
                RoundRect(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight, 8);
                ctx.Fill();
                ctx.SetSourceRGBA(0.40, 0.62, 0.48, 0.45);
                RoundRect(ctx, b.drawX + 0.5, b.drawY + 0.5, b.InnerWidth - 1, b.InnerHeight - 1, 8);
                ctx.LineWidth = 1; ctx.Stroke();
            }));

            area.Add(new GuiElementStaticText(capi, Lang.T("No script? Generate one with AI"),
                EnumTextOrientation.Center,
                ElementBounds.Fixed(cardX, y + 18, CARD_W, 26),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)
                    .WithColor(new double[] { 0.85, 1.0, 0.90, 1.0 })));

            area.Add(new GuiElementStaticText(capi,
                Lang.T("No coding needed — let an AI write the generator for you:\n1. Click \"Open scripts folder\" and attach README.txt to a chat with Claude, ChatGPT or Gemini.\n2. Click \"Copy AI prompt\", paste it into the chat, and describe the shape you want.\n3. Save the .cs file the AI returns into the scripts folder — it shows up here next time you open this window."),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(cardX + 24, y + 50, CARD_W - 48, 150),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.70, 0.85, 0.76, 0.92 })));

            // Buttons stacked vertically, full card width — the localized labels
            // (esp. Russian) are too long to sit side-by-side without overlapping.
            const double AIBTN_W = CARD_W - 48;
            double aiBtn2Y = y + AICARD_H - BTN_H - 16;   // bottom: copy prompt
            double aiBtn1Y = aiBtn2Y - BTN_H - 8;          // above: open folder
            area.Add(new GuiElementTextButton(capi, Lang.T("Open scripts folder"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { OpenScriptsFolder(); return true; },
                ElementBounds.Fixed(cardX + 24, aiBtn1Y, AIBTN_W, BTN_H),
                EnumButtonStyle.Normal));
            area.Add(new GuiElementTextButton(capi,
                genPromptCopied ? Lang.T("Copied!") : Lang.T("Copy AI prompt"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { CopyGeneratorPrompt(); return true; },
                ElementBounds.Fixed(cardX + 24, aiBtn2Y, AIBTN_W, BTN_H),
                EnumButtonStyle.Normal));

            y += AICARD_H + 14;
        }

        /// <summary>URL where players can browse community-made generator scripts.</summary>
        private const string GENERATOR_GALLERY_URL =
            "https://github.com/Metalismaticus/Generators-for-Automatic-chiselling-REBORN";

        private void OpenGeneratorGallery()
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = GENERATOR_GALLERY_URL,
                    UseShellExecute = true
                });
            }
            catch (Exception e)
            {
                capi.ShowChatMessage($"[AutoChisel] Couldn't open browser: {e.Message}");
            }
        }

        /// <summary>True after the AI prompt was copied this session — flips the
        /// "Copy AI prompt" button label to "Copied!". Reset on navigation.</summary>
        private bool genPromptCopied;

        /// <summary>Opens autochisel/scripts/ in the OS file browser so the player
        /// can grab README.txt to attach to an AI chat (and drop new .cs scripts).</summary>
        private void OpenScriptsFolder()
        {
            try { System.Diagnostics.Process.Start("explorer.exe", ModPaths.Scripts); }
            catch (Exception e) { capi.ShowChatMessage($"[AutoChisel] Couldn't open folder: {e.Message}"); }
        }

        /// <summary>Copies the ready-made AI prompt to the clipboard so the player
        /// can paste it straight into Claude / ChatGPT / Gemini alongside README.txt.</summary>
        private void CopyGeneratorPrompt()
        {
            try
            {
                capi.Forms.SetClipboardText(Lang.T("I'm using the \"Automatic Chiselling REBORN\" mod for Vintage Story and need a custom shape generator: a single self-contained C# file with a class implementing IShapeGenerator. I've attached README.txt, which documents the IShapeGenerator interface, ShapeParameter, GeneratedShape, the coordinate system (X=width, Y=up, Z=depth) and full working examples. Please follow it exactly and return ONE .cs file with no extra dependencies. The generator should do the following: [DESCRIBE THE SHAPE YOU WANT HERE]."));
                genPromptCopied = true;
                SetupDialog(); // re-render so the button reads "Copied!"
            }
            catch (Exception e)
            {
                capi.ShowChatMessage($"[AutoChisel] Copy failed: {e.Message}");
            }
        }


        /// <summary>
        /// Opens a modal popup for editing a long string parameter. The popup
        /// has its own composer with a proper interactive TextInput, so keyboard
        /// focus / paste / edit work reliably even though our main dialog has a
        /// scroll container that normally swallows keyboard events.
        /// </summary>
        private void OpenTextInputPopup(string paramId, string label)
        {
            string current = ParamString(paramId, "");
            var popup = new TextInputPopup(capi, label, current);
            popup.OnSave = text =>
            {
                generatorParams[paramId] = text ?? "";
                UpdateGeneratorPreview();
                needsRecompose = true;
            };
            popup.TryOpen();
        }

        /// <summary>
        /// After SingleComposer.Compose() runs, set initial values on TextInputs.
        /// </summary>
        private void ApplyPendingTextInputValues()
        {
            foreach (var (input, value) in pendingTextInputValues)
            {
                try { input.SetValue(value); } catch { }
            }
            pendingTextInputValues.Clear();
        }

        // ================================================================
        // Actions
        // ================================================================

        private void SwitchTab(int tab)
        {
            // If the active generator changes (e.g. carousel ↔ Pixel Art tab),
            // re-seed the shared param dict with the new generator's defaults.
            // Same-generator tab hops (e.g. Generators → Copy → Generators) keep
            // the player's in-progress params untouched.
            var prevGen = CurrentGen;
            currentTab = tab;
            genPromptCopied = false;
            if (CurrentGen != prevGen) ResetGeneratorParams();
            SetupDialog();
        }

        /// <summary>
        /// Renders the Settings tab — separate SP / MP speed caps + adaptive toggle.
        /// Uses a child container placed inside the inset so layout is consistent
        /// with how Generators tab builds its UI.
        /// </summary>
        /// <summary>
        /// Renders the Import tab — scan mesh_imports/ folder, pick a mesh, tune
        /// voxelization params, preview the result, then generate & load like any
        /// other model. Kd diffuse colors drive the palette; textures are ignored
        /// in v1 for cross-platform compatibility (no System.Drawing.Common).
        /// </summary>
        private int BuildImportTab(GuiComposer comp, ElementBounds insetBounds)
        {
            importInsetBounds = insetBounds;
            RescanObjFolder();

            // --- Preview box on the RIGHT side of the inset (like Generators tab) ---
            // Anchored to the inset (NOT the scrolling import-scroll container)
            // so the picture doesn't scroll with the controls. Drawn at composer
            // level to match the Generators tab convention.
            const int PV_SIZE = 330;
            int rightMargin = 20;
            int topMargin = 10;
            int leftMargin = DLG_W - PV_SIZE - rightMargin;
            int bottomMargin = INSET_H - topMargin - PV_SIZE;
            importPreviewBoxBounds = insetBounds.ForkContainingChild(
                leftMargin, topMargin, rightMargin, bottomMargin);

            comp.AddStaticCustomDraw(importPreviewBoxBounds, (ctx, s, b) =>
            {
                ctx.SetSourceRGBA(0.08, 0.08, 0.1, 0.85);
                RoundRect(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight, 4);
                ctx.Fill();
                ctx.SetSourceRGBA(0.3, 0.32, 0.35, 0.4);
                RoundRect(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight, 4);
                ctx.LineWidth = 1; ctx.Stroke();
            });

            // --- Controls container reuses the scrolling "import-scroll"
            //     container created in SetupDialog so the controls scroll while
            //     the preview stays anchored. ---
            var area = comp.GetContainer("import-scroll");

            // Clamp file selection BEFORE firing the preview rebuild — otherwise
            // on the first tab open selectedIdx == -1 and the rebuild is a no-op,
            // so the preview box sits empty until the user toggles something.
            if (importObjFiles.Count > 0 &&
                (importSelectedIdx < 0 || importSelectedIdx >= importObjFiles.Count))
            {
                importSelectedIdx = 0;
            }

            // Eagerly rebuild the preview so it appears as soon as the tab opens or
            // a settings toggle is flipped. Voxelization at res≈64 on modest meshes
            // is sub-second; the key-signature check below skips redundant work.
            RebuildImportPreviewIfNeeded();

            // Layout mirrors the Generators tab (L=15 margin, labelW=170) so rows
            // end well before the preview column and nothing wraps onto the picture.
            const double L = 15;
            const double ROW = 38;
            const double labelW = 170;
            const double ctrlX = L + labelW + 10; // same offset Generators uses
            // Max width of multi-line text (description, status) in the left column.
            const double CTRL_W = 400;
            double y = 0;

            // --- Header ---
            area.Add(new GuiElementStaticText(capi, Lang.T("Import mesh → voxel"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y, 400, 22),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            y += 26;

            area.Add(new GuiElementStaticText(capi,
                Lang.T("Drop .obj/.stl/.ply/.gltf/.glb into autochisel/mesh_imports/ (.obj also takes .mtl + textures). Colors come from OBJ/glTF materials & textures (any format SkiaSharp decodes) or PLY/glTF per-vertex colors, sampled and quantized to the palette via median-cut. STL is colorless (gray)."),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y, CTRL_W, 90),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.65, 0.75, 0.85, 0.85 })));
            y += 96;

            // --- File selector ---
            if (importObjFiles.Count == 0)
            {
                area.Add(new GuiElementStaticText(capi,
                    Lang.T("No .obj/.stl/.ply/.gltf/.glb files found in autochisel/mesh_imports/."),
                    EnumTextOrientation.Left, ElementBounds.Fixed(L, y, CTRL_W, 20),
                    CairoFont.WhiteSmallishText().WithColor(new double[] { 1.0, 0.75, 0.5, 1.0 })));
                y += 28;
                area.Add(new GuiElementTextButton(capi, Lang.T("Open Folder"),
                    CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                    () => { OpenObjFolder(); return true; },
                    ElementBounds.Fixed(L, y, 140, 28), EnumButtonStyle.Small));
                return (int)(y + 40);
            }

            if (importSelectedIdx < 0 || importSelectedIdx >= importObjFiles.Count)
                importSelectedIdx = 0;
            string selName = System.IO.Path.GetFileName(importObjFiles[importSelectedIdx]);

            area.Add(new GuiElementStaticText(capi, Lang.T("File"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            // Filename row: ["<"] [centered name, truncated if long] [">"]
            // Strip the extension then suffix-truncate to keep the row from
            // wrapping into the next field. The 170-wide bounds comfortably fits
            // the 20-char + "..." form at every GUI scale.
            string displayName = System.IO.Path.GetFileNameWithoutExtension(selName);
            displayName = TruncateName(displayName);

            area.Add(new GuiElementTextButton(capi, "<",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importSelectedIdx = (importSelectedIdx - 1 + importObjFiles.Count) % importObjFiles.Count;
                    InvalidateImportPreview(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX, y, 32, 28), EnumButtonStyle.Small));
            area.Add(new GuiElementStaticText(capi, displayName ?? "",
                EnumTextOrientation.Center, ElementBounds.Fixed(ctrlX + 36, y + 6, 170, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, ">",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importSelectedIdx = (importSelectedIdx + 1) % importObjFiles.Count;
                    InvalidateImportPreview(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX + 210, y, 32, 28), EnumButtonStyle.Small));
            y += ROW;

            // --- Resolution slider ---
            area.Add(new GuiElementStaticText(capi, Lang.T("Resolution (voxels)"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, "-",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importSettings.Resolution = Math.Max(8, importSettings.Resolution - 8);
                    InvalidateImportPreview(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX, y, 32, 28), EnumButtonStyle.Small));
            area.Add(new GuiElementStaticText(capi, importSettings.Resolution.ToString(),
                EnumTextOrientation.Center, ElementBounds.Fixed(ctrlX + 36, y + 6, 48, 20),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            area.Add(new GuiElementTextButton(capi, "+",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importSettings.Resolution = Math.Min(256, importSettings.Resolution + 8);
                    InvalidateImportPreview(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX + 88, y, 32, 28), EnumButtonStyle.Small));
            y += ROW;

            // --- Palette colors stepper (median-cut quantization target) ---
            // Discrete steps so each click visibly changes the result and the
            // user doesn't have to micro-tune. 254 = full palette (no merging),
            // small values = posterized look / fewer chisel materials needed.
            area.Add(new GuiElementStaticText(capi, Lang.T("Palette colors"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, "-",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importSettings.MaxPaletteColors = StepPaletteColors(importSettings.MaxPaletteColors, -1);
                    InvalidateImportPreview(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX, y, 32, 28), EnumButtonStyle.Small));
            area.Add(new GuiElementStaticText(capi, importSettings.MaxPaletteColors.ToString(),
                EnumTextOrientation.Center, ElementBounds.Fixed(ctrlX + 36, y + 6, 48, 20),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            area.Add(new GuiElementTextButton(capi, "+",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importSettings.MaxPaletteColors = StepPaletteColors(importSettings.MaxPaletteColors, +1);
                    InvalidateImportPreview(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX + 88, y, 32, 28), EnumButtonStyle.Small));
            y += ROW;

            // --- Fill interior toggle ---
            area.Add(new GuiElementStaticText(capi, Lang.T("Fill interior"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, importSettings.FillInterior ? Lang.T("ON") : Lang.T("OFF"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importSettings.FillInterior = !importSettings.FillInterior;
                    InvalidateImportPreview(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX, y, 55, 28), EnumButtonStyle.Small));
            y += ROW;

            // --- Flip Y toggle ---
            area.Add(new GuiElementStaticText(capi, Lang.T("Flip Y axis"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, importSettings.FlipY ? Lang.T("ON") : Lang.T("OFF"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importSettings.FlipY = !importSettings.FlipY;
                    InvalidateImportPreview(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX, y, 55, 28), EnumButtonStyle.Small));
            y += ROW;

            // --- Swap Y/Z toggle ---
            area.Add(new GuiElementStaticText(capi, Lang.T("Swap Y ↔ Z axes"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, importSettings.SwapYZ ? Lang.T("ON") : Lang.T("OFF"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importSettings.SwapYZ = !importSettings.SwapYZ;
                    InvalidateImportPreview(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX, y, 55, 28), EnumButtonStyle.Small));
            y += ROW;

            // --- Center in block toggle ---
            // OFF (default): model pinned to the (0,0,0) corner of its first chisel block.
            // ON: grid is padded up to a 16-voxel multiple on each axis, model centered inside.
            area.Add(new GuiElementStaticText(capi, Lang.T("Center in block"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, importSettings.CenterInBlock ? Lang.T("ON") : Lang.T("OFF"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importSettings.CenterInBlock = !importSettings.CenterInBlock;
                    InvalidateImportPreview(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX, y, 55, 28), EnumButtonStyle.Small));
            y += ROW + 4;

            // --- View angle hint + reset button ---
            // The user rotates the 3D preview by dragging INSIDE the preview box
            // (handled in OnMouseDown/Move/Up below). Button just snaps back to iso.
            area.Add(new GuiElementStaticText(capi, Lang.T("View angle"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, Lang.T("Reset angle"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    importPreviewYaw = 30 * Math.PI / 180.0;
                    importPreviewPitch = 20 * Math.PI / 180.0;
                    RebuildImportTextureOnly(); SetupDialog(); return true;
                },
                ElementBounds.Fixed(ctrlX, y, 120, 28), EnumButtonStyle.Small));
            y += ROW;

            area.Add(new GuiElementStaticText(capi, Lang.T("Drag inside the preview → rotate camera."),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y, CTRL_W, 18),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.6, 0.7, 0.85, 0.8 })));
            y += 22;

            // --- Status / last voxelization result ---
            // Two-line height so the multi-line "Voxelized (textured): ... mesh N tris / M mtl"
            // status doesn't get clipped by, or overlap with, the action button below.
            if (!string.IsNullOrEmpty(importStatus))
            {
                area.Add(new GuiElementStaticText(capi, importStatus,
                    EnumTextOrientation.Left, ElementBounds.Fixed(L, y, CTRL_W, 40),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.8, 0.9, 0.6, 0.9 })));
                y += 46;
            }

            // --- Color picker row (mirrors Generators tab) ---
            // Same Inventory / All blocks / Reset trio used by SupportsColorPicker
            // generators. Picks update the live preview (recoloured with chosen
            // atlas colours) and, on Voxelize · Save, persist as a sidecar so the
            // Models tab loads the .vox with materials already assigned.
            if (cachedImportStorage != null && cachedImportStorage.GetBlockCount() > 0)
            {
                // Bilingual hint — same wording as the Generators tab.
                area.Add(new GuiElementStaticText(capi,
                    Lang.T("Auto-pick blocks closest to the model's colours:"),
                    EnumTextOrientation.Left, ElementBounds.Fixed(L, y, 400, 18),
                    CairoFont.WhiteDetailText().WithColor(new double[] { 0.65, 0.75, 0.88, 0.9 })));
                y += 22;

                bool hasPicks = importPickedMapping != null && !importPickedMapping.IsEmpty;
                area.Add(new GuiElementTextButton(capi, Lang.T("Inventory"),
                    CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                    () => { ImportPickFromInventory(); return true; },
                    ElementBounds.Fixed(L, y, 130, 32), EnumButtonStyle.Normal));
                area.Add(new GuiElementTextButton(capi, Lang.T("All blocks"),
                    CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                    () => { ImportPickFromAllBlocks(); return true; },
                    ElementBounds.Fixed(L + 140, y, 130, 32), EnumButtonStyle.Normal));
                area.Add(new GuiElementTextButton(capi, Lang.T("Reset"),
                    CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                    () => { ImportResetPick(); return true; },
                    ElementBounds.Fixed(L + 280, y, 80, 32),
                    hasPicks ? EnumButtonStyle.Normal : EnumButtonStyle.Small));
                y += 42;
            }

            // --- Action button ---
            // Voxelize and save to autochisel/models/. The Models tab is the place
            // to actually load a saved model into the chisel flow.
            area.Add(new GuiElementTextButton(capi, Lang.T("Voxelize · Save"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { OnImportGenerate(); return true; },
                ElementBounds.Fixed(L, y, 260, 32), EnumButtonStyle.Normal));
            y += 40;
            return (int)y;
        }

        /// <summary>Scans autochisel/mesh_imports/ for importable meshes
        /// (.obj/.stl/.ply, flat, no recursion).</summary>
        private void RescanObjFolder()
        {
            importObjFiles.Clear();
            try
            {
                if (SysIO.Directory.Exists(ModPaths.MeshImports))
                {
                    var files = new System.Collections.Generic.List<string>();
                    foreach (var ext in MeshImporter.SupportedExtensions)
                        files.AddRange(SysIO.Directory.GetFiles(ModPaths.MeshImports, "*" + ext));
                    files.Sort(StringComparer.OrdinalIgnoreCase);
                    importObjFiles.AddRange(files);
                }
            }
            catch { }
        }

        private void InvalidateImportPreview()
        {
            importPreviewShape = null;
            importPreviewTexture?.Dispose();
            importPreviewTexture = null;
            cachedImportStorage = null;
            importStatus = "";
            // Voxelization is about to rebuild — palette indices will likely
            // shift, so any picks held against the OLD index space are stale.
            importPickedMapping = null;
            // NOTE: we deliberately do NOT reset importLastBuiltFor here — the
            // RebuildImportPreviewIfNeeded caller manages that (it needs to
            // compare keys before calling us, and overwrite the key after).
        }

        /// <summary>
        /// Voxelizes (or re-voxelizes) the currently-selected .obj with the current
        /// import settings, IF the last-built signature differs. Cache key covers
        /// path + all settings so we don't redo work on every SetupDialog() tick.
        /// </summary>
        private void RebuildImportPreviewIfNeeded()
        {
            if (importSelectedIdx < 0 || importSelectedIdx >= importObjFiles.Count)
            {
                InvalidateImportPreview();
                importLastBuiltFor = "";
                return;
            }

            string path = importObjFiles[importSelectedIdx];
            string key = $"{path}|{importSettings.Resolution}|{importSettings.FillInterior}|{importSettings.FlipY}|{importSettings.SwapYZ}";
            if (key == importLastBuiltFor && importPreviewTexture != null) return;

            InvalidateImportPreview();
            importLastBuiltFor = key;

            // OBJ parsing and voxelizer per-material progress goes to the
            // client log only — the previous chat spam was noisy and not
            // actionable for normal users. Errors / important status still
            // flow through importStatus and the on-screen status line.
            Action<string> log = msg => capi.Logger?.Notification("[AutoChisel] " + msg);

            var mesh = MeshImporter.Parse(path, out string err, log);
            if (mesh == null) { importStatus = Lang.T("Mesh parse failed: ") + err; return; }

            var shape = Voxelizer.Voxelize(mesh, importSettings, out string voxelStatus, log);
            if (shape == null)
            {
                importStatus = (voxelStatus ?? Lang.T("Voxelization failed."))
                    + $"  ({Lang.T("mesh")}: {mesh.Triangles.Count:N0} tris)";
                return;
            }

            importPreviewShape = shape;
            importStatus = voxelStatus + $"  ·  mesh {mesh.Triangles.Count:N0} tris / {mesh.Materials.Count} mtl";

            // Build a VoxelsStorage and render a 3D preview with current yaw/pitch.
            RebuildImportTextureOnly();
        }

        /// <summary>
        /// Re-renders just the 3D preview texture from the already-voxelized
        /// importPreviewShape, using the current yaw/pitch. Cheap compared to
        /// a full voxelize — used when only the camera angle changed.
        /// </summary>
        private void RebuildImportTextureOnly()
        {
            importPreviewTexture?.Dispose();
            importPreviewTexture = null;
            cachedImportStorage = null;
            if (importPreviewShape == null) return;

            string baseName = importSelectedIdx >= 0 && importSelectedIdx < importObjFiles.Count
                ? System.IO.Path.GetFileNameWithoutExtension(importObjFiles[importSelectedIdx])
                : "preview";
            var storage = VoxelArrayConverter.FromShape(importPreviewShape, baseName);
            if (storage != null && storage.GetBlockCount() > 0)
            {
                cachedImportStorage = storage;
                // If the player auto-picked colours, re-render with the picked
                // atlas colours instead of the .vox palette so the preview is a
                // realistic render of the final chiselled model.
                byte[][] paletteOverride = null;
                if (importPickedMapping != null && !importPickedMapping.IsEmpty)
                {
                    paletteOverride = BlockColorPicker.BuildPaletteOverride(
                        capi, importPickedMapping, storage.UsedPaletteIndices);
                }
                importPreviewTexture = ModelPreview.CreatePreviewTexture3D(
                    capi, storage, 300, importPreviewYaw, importPreviewPitch, paletteOverride);
            }
        }

        // --- Import tab: color picker handlers ---

        private void ImportPickFromInventory()
        {
            if (cachedImportStorage == null) return;
            if (importPickedMapping == null) importPickedMapping = new MaterialMapping();
            BlockColorPicker.AutoPick(capi, importPickedMapping,
                cachedImportStorage.UsedPaletteIndices,
                cachedImportStorage.Palette,
                BlockColorPicker.InventoryBlocks(capi));
            RebuildImportTextureOnly();
            SetupDialog();
        }

        private void ImportPickFromAllBlocks()
        {
            if (cachedImportStorage == null) return;
            if (importPickedMapping == null) importPickedMapping = new MaterialMapping();
            BlockColorPicker.AutoPick(capi, importPickedMapping,
                cachedImportStorage.UsedPaletteIndices,
                cachedImportStorage.Palette,
                BlockColorPicker.AllGameBlocks(capi));
            RebuildImportTextureOnly();
            SetupDialog();
        }

        private void ImportResetPick()
        {
            importPickedMapping = null;
            RebuildImportTextureOnly();
            SetupDialog();
        }

        private void OnImportGenerate()
        {
            if (importSelectedIdx < 0 || importSelectedIdx >= importObjFiles.Count) return;

            if (importPreviewShape == null)
            {
                RebuildImportPreviewIfNeeded();
                if (importPreviewShape == null) { SetupDialog(); return; }
            }

            string path = importObjFiles[importSelectedIdx];
            string baseName = System.IO.Path.GetFileNameWithoutExtension(path);
            var storage = VoxelArrayConverter.FromShape(importPreviewShape, baseName,
                "obj_import", new Dictionary<string, object>
                {
                    { "source",       System.IO.Path.GetFileName(path) },
                    { "resolution",   importSettings.Resolution },
                    { "fillInterior", importSettings.FillInterior },
                    { "flipY",        importSettings.FlipY },
                    { "swapYZ",       importSettings.SwapYZ }
                });
            if (storage == null || storage.GetBlockCount() == 0)
            {
                importStatus = "Generated shape is empty.";
                SetupDialog();
                return;
            }

            try
            {
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string fname = $"{SanitizeFilename(baseName)}-{stamp}.vox";
                string outPath = SysPath.Combine(ModPaths.Models, fname);
                VoxFileWriter.Write(outPath, importPreviewShape);

                // Persist the picked palette as a sidecar — same flow Generators
                // and Copy mode use, so the Models tab loads the .vox without
                // making the player redo the colour assignment.
                if (importPickedMapping != null && !importPickedMapping.IsEmpty)
                {
                    string keyNoExt = fname.EndsWith(".vox", StringComparison.OrdinalIgnoreCase)
                        ? fname.Substring(0, fname.Length - 4) : fname;
                    RegisterMappingForFile(keyNoExt, importPickedMapping);
                    importStatus = $"Saved: {fname} (with {importPickedMapping.AssignedCount} pre-mapped materials). Open the Models tab to load it.";
                    capi.ShowChatMessage($"[AutoChisel] Saved model: {fname} (with {importPickedMapping.AssignedCount} pre-mapped materials)");
                }
                else
                {
                    importStatus = $"Saved: {fname}. Open the Models tab to load it.";
                    capi.ShowChatMessage($"[AutoChisel] Saved model: {fname}");
                }

                // Refresh the Models tab list immediately so the freshly-saved file
                // shows up without having to reopen the browser. Same flow as OnGuiOpened.
                ScanFileList();
                if (bgTickId != 0) capi.World.UnregisterGameTickListener(bgTickId);
                bgTickId = capi.World.RegisterGameTickListener(BackgroundComputeTick, 50);
            }
            catch (Exception e)
            {
                importStatus = $"Save failed: {e.Message}";
                capi.ShowChatMessage($"[AutoChisel] Save failed: {e.Message}");
            }

            SetupDialog();
        }

        private void OpenObjFolder()
        {
            try { System.Diagnostics.Process.Start("explorer.exe", ModPaths.MeshImports); }
            catch { }
        }

        // ================================================================
        // Copy tab — sample world chisel blocks into a new .vox file
        // ================================================================

        private void BuildCopyTab(GuiComposer comp, ElementBounds insetBounds)
        {
            var area2 = insetBounds.ForkContainingChild(20, 12, 20, 12);
            comp.AddContainer(area2, "copy-content");
            comp.EndChildElements();
            var area = comp.GetContainer("copy-content");

            const double L = 15;
            const double labelW = 170;
            const double ctrlX = L + labelW + 10;
            const double CTRL_W = 600;
            double y = 0;

            area.Add(new GuiElementStaticText(capi, Lang.T("Copy world → voxel"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y, CTRL_W, 22),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            y += 26;

            area.Add(new GuiElementStaticText(capi,
                Lang.T("Select two world corners with empty hand: 1st RMB = corner A, 2nd RMB = corner B. While the cube is shown, RMB again resets to a new corner A. LMB anywhere on land (or the Save button on the top bar) confirms and saves to autochisel/models/. Only chisel blocks contribute voxels — stairs/slabs/regular blocks become empty space."),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y, CTRL_W, 100),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.65, 0.75, 0.85, 0.85 })));
            y += 110;

            // Filename input
            area.Add(new GuiElementStaticText(capi, Lang.T("Filename"),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));

            // Same modal-popup pattern Generators tab uses — embedded TextInputs don't
            // play well with our scroll containers, but click-to-edit popups do.
            string display = string.IsNullOrEmpty(copyFilenameInput) ? Lang.T("(click to edit)") : copyFilenameInput;
            area.Add(new GuiElementTextButton(capi, display,
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    var popup = new TextInputPopup(capi, Lang.T("Filename (without extension)"), copyFilenameInput);
                    popup.OnSave = text => {
                        copyFilenameInput = string.IsNullOrWhiteSpace(text) ? "copy" : text.Trim();
                        SetupDialog();
                    };
                    popup.TryOpen();
                    return true;
                },
                ElementBounds.Fixed(ctrlX, y, 280, 28), EnumButtonStyle.Small));
            y += 44;

            // Action
            area.Add(new GuiElementTextButton(capi, Lang.T("Start copy mode"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { OnCopyStart(); return true; },
                ElementBounds.Fixed(L, y, 260, 32), EnumButtonStyle.Normal));
            y += 38;

            area.Add(new GuiElementStaticText(capi,
                Lang.T("Closes this window and arms the in-world selector. A floating bar will appear on top."),
                EnumTextOrientation.Left, ElementBounds.Fixed(L, y, CTRL_W, 18),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.55, 0.65, 0.8, 0.8 })));
        }

        private void OnCopyStart()
        {
            TryClose();
            OnStartCopyMode?.Invoke(copyFilenameInput);
        }

        /// <summary>
        /// Refresh the Models list so a freshly-saved .vox (e.g. from Copy mode or
        /// Import OBJ) shows up without reopening the browser. Safe to call when
        /// the dialog is closed — it just primes the data for the next open.
        /// </summary>
        public void NotifyModelSaved()
        {
            ScanFileList();
            if (bgTickId != 0) capi.World.UnregisterGameTickListener(bgTickId);
            bgTickId = capi.World.RegisterGameTickListener(BackgroundComputeTick, 50);
        }

        /// <summary>
        /// Persist a pre-built MaterialMapping for the given .vox file. Used by
        /// Copy mode: we already know the block-per-palette-index from the world
        /// chisel data, so callers can hand us the mapping and skip the manual
        /// assignment dialog when this model is loaded later.
        /// </summary>
        public void RegisterMappingForFile(string voxFileNameNoExt, MaterialMapping mapping)
        {
            if (string.IsNullOrEmpty(voxFileNameNoExt) || mapping == null || mapping.IsEmpty) return;
            sessionMaterialMappings[voxFileNameNoExt] = mapping.Clone();
            SavePersistedMappings();
        }

        private int BuildSettingsTab(GuiComposer comp, ElementBounds insetBounds)
        {
            var s = ModSettings.Instance;
            bool isSP = capi.IsSinglePlayer;

            // The "settings-content" GuiElementContainer was created by the
            // BeginClip/AddContainer/EndClip wrapper in SetupDialog so the page
            // can scroll. Reuse it instead of adding a new (un-clipped) one.
            var area = comp.GetContainer("settings-content");

            const double ROW = 38;
            // Wide labelW so Russian translations like "Начальных операций
            // за тик" (~25 chars) fit on a single line at the default GUI
            // scale. The narrower 220px version wrapped to two lines and
            // collided visually with the row below.
            const double labelW = 260;
            const double numX = labelW;
            const double valX = numX + 36;
            const double plusX = valX + 52;
            double y = 0;

            // === Language picker (always at the very top so the rest of the page
            //     uses the freshly-selected language on next recompose) ===
            area.Add(new GuiElementStaticText(capi, Lang.T("Language"),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            string langLabel = s.Language == Lang.Language.Russian
                ? Lang.T("Russian") : Lang.T("English");
            area.Add(new GuiElementTextButton(capi, langLabel,
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    s.Language = s.Language == Lang.Language.Russian
                        ? Lang.Language.English : Lang.Language.Russian;
                    s.Save(capi);
                    SetupDialog();
                    return true;
                },
                ElementBounds.Fixed(numX, y, 140, 28), EnumButtonStyle.Small));
            // Extra breathing room before the next section. Without it the
            // RU translations of the Speed-section headers butt right against
            // the language toggle and the page reads as a wall of text.
            y += ROW + 20;

            // === Header ===
            area.Add(new GuiElementStaticText(capi, Lang.T("Chisel speed"),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, 420, 22),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            y += 24;

            area.Add(new GuiElementStaticText(capi,
                isSP
                    ? Lang.T("Running in SINGLEPLAYER. Editing values for the SP track below.")
                    : Lang.T("Running in MULTIPLAYER. Editing values for the MP track below."),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, 560, 18),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.75, 0.85, 1.0, 0.9 })));
            y += 22;

            area.Add(new GuiElementStaticText(capi,
                Lang.T("Ops per tick = how many chisel packets the mod sends per tick. Higher = faster, but can lag or desync on a busy server."),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, 560, 36),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.65, 0.75, 0.85, 0.85 })));
            y += 40;

            // === SP row ===
            DrawSpeedRow(area, ref y, labelW, numX, valX, plusX, ROW, Lang.T("Singleplayer"),
                () => s.MaxOpsPerTickSP,
                v => {
                    s.MaxOpsPerTickSP = Math.Max(1, Math.Min(64, v));
                    if (s.InitialOpsPerTickSP > s.MaxOpsPerTickSP) s.InitialOpsPerTickSP = s.MaxOpsPerTickSP;
                },
                () => s.InitialOpsPerTickSP,
                v => s.InitialOpsPerTickSP = Math.Max(1, Math.Min(s.MaxOpsPerTickSP, v)),
                highlight: isSP);

            y += 6;

            // === MP row ===
            DrawSpeedRow(area, ref y, labelW, numX, valX, plusX, ROW, Lang.T("Multiplayer"),
                () => s.MaxOpsPerTickMP,
                v => {
                    s.MaxOpsPerTickMP = Math.Max(1, Math.Min(64, v));
                    if (s.InitialOpsPerTickMP > s.MaxOpsPerTickMP) s.InitialOpsPerTickMP = s.MaxOpsPerTickMP;
                },
                () => s.InitialOpsPerTickMP,
                v => s.InitialOpsPerTickMP = Math.Max(1, Math.Min(s.MaxOpsPerTickMP, v)),
                highlight: !isSP);

            y += 10;

            // === Adaptive speed toggle ===
            area.Add(new GuiElementStaticText(capi, Lang.T("Adaptive speed"),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, s.AdaptiveSpeed ? Lang.T("ON") : Lang.T("OFF"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    s.AdaptiveSpeed = !s.AdaptiveSpeed;
                    s.Save(capi); SetupDialog(); return true;
                },
                ElementBounds.Fixed(numX, y, 55, 28), EnumButtonStyle.Small));
            y += ROW;

            // === Explanation / footnote ===
            area.Add(new GuiElementStaticText(capi,
                s.AdaptiveSpeed
                    ? Lang.T("• Adaptive ON: speed starts at \"Initial\" and ramps up by 1 every 20 successful ticks until it reaches Max. MP lag halves the rate.")
                    : Lang.T("• Adaptive OFF: speed stays locked at \"Initial\". Use this for slow servers or when you need a predictable rate."),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, 560, 50),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.6, 0.7, 0.85, 0.85 })));
            y += 56;

            // === Reach distance ===
            area.Add(new GuiElementStaticText(capi, Lang.T("Reach distance"),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, 420, 22),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            y += 24;

            area.Add(new GuiElementStaticText(capi,
                Lang.T("Max distance (in blocks) from the player to a target chisel block. The conveyor pauses if you walk farther; vanilla picking range is 4.5. Ignored in Creative."),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, 560, 36),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.65, 0.75, 0.85, 0.85 })));
            y += 40;

            area.Add(new GuiElementStaticText(capi, Lang.T("Max blocks"),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, "-",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    s.ReachDistance = Math.Max(1f, (float)Math.Round(s.ReachDistance - 0.5f, 1));
                    s.Save(capi); SetupDialog(); return true;
                },
                ElementBounds.Fixed(numX, y, 32, 28), EnumButtonStyle.Small));
            area.Add(new GuiElementStaticText(capi, s.ReachDistance.ToString("0.0"),
                EnumTextOrientation.Center,
                ElementBounds.Fixed(numX + 36, y + 6, 48, 20),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            area.Add(new GuiElementTextButton(capi, "+",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    s.ReachDistance = Math.Min(64f, (float)Math.Round(s.ReachDistance + 0.5f, 1));
                    s.Save(capi); SetupDialog(); return true;
                },
                ElementBounds.Fixed(numX + 88, y, 32, 28), EnumButtonStyle.Small));
            y += ROW + 14;

            // === Carve mode auto-throttle ===
            area.Add(new GuiElementStaticText(capi, Lang.T("Carve mode throttle"),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, 420, 22),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            y += 24;
            area.Add(new GuiElementStaticText(capi,
                Lang.T("\"Carve into block\" mode sends 2× the packets per voxel and is sensitive to drops. Auto-throttle halves the speed to keep results clean. Turn off if your server can handle the full rate."),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, 560, 50),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.65, 0.75, 0.85, 0.85 })));
            y += 54;
            area.Add(new GuiElementStaticText(capi, Lang.T("Auto-throttle carve mode"),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, s.CarveAutoThrottle ? Lang.T("ON") : Lang.T("OFF"),
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => {
                    s.CarveAutoThrottle = !s.CarveAutoThrottle;
                    s.Save(capi); SetupDialog(); return true;
                },
                ElementBounds.Fixed(numX, y, 55, 28), EnumButtonStyle.Small));
            y += ROW + 14;

            // === Apply hint ===
            area.Add(new GuiElementStaticText(capi,
                Lang.T("Changes apply on the next Start / Resume. Current run keeps its speed."),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, 560, 20),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.75, 0.75, 0.55, 0.85 })));
            y += 24;
            return (int)y;
        }

        /// <summary>
        /// Renders one pair of [- Max +] / [- Initial +] controls for either the
        /// SP or MP speed track. highlight=true means this track is the one
        /// currently active (used for a subtle visual hint).
        /// </summary>
        private void DrawSpeedRow(GuiElementContainer area, ref double y,
            double labelW, double numX, double valX, double plusX, double ROW,
            string trackName,
            Func<int> getMax, Action<int> setMax,
            Func<int> getInitial, Action<int> setInitial,
            bool highlight)
        {
            // Track label
            var font = CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold);
            if (highlight) font = font.WithColor(new double[] { 0.85, 1.0, 0.75, 1.0 });
            area.Add(new GuiElementStaticText(capi, trackName + (highlight ? Lang.T("  ← active") : ""),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, 300, 20),
                font));
            y += 22;

            // Max ops
            area.Add(new GuiElementStaticText(capi, Lang.T("  Max ops per tick"),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, "-",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { setMax(getMax() - 1); ModSettings.Instance.Save(capi); SetupDialog(); return true; },
                ElementBounds.Fixed(numX, y, 32, 28), EnumButtonStyle.Small));
            area.Add(new GuiElementStaticText(capi, getMax().ToString(),
                EnumTextOrientation.Center,
                ElementBounds.Fixed(valX - 4, y + 6, 48, 20),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            area.Add(new GuiElementTextButton(capi, "+",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { setMax(getMax() + 1); ModSettings.Instance.Save(capi); SetupDialog(); return true; },
                ElementBounds.Fixed(plusX, y, 32, 28), EnumButtonStyle.Small));
            y += ROW;

            // Initial ops
            area.Add(new GuiElementStaticText(capi, Lang.T("  Initial ops per tick"),
                EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y + 6, labelW, 20),
                CairoFont.WhiteSmallishText()));
            area.Add(new GuiElementTextButton(capi, "-",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { setInitial(getInitial() - 1); ModSettings.Instance.Save(capi); SetupDialog(); return true; },
                ElementBounds.Fixed(numX, y, 32, 28), EnumButtonStyle.Small));
            area.Add(new GuiElementStaticText(capi, getInitial().ToString(),
                EnumTextOrientation.Center,
                ElementBounds.Fixed(valX - 4, y + 6, 48, 20),
                CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)));
            area.Add(new GuiElementTextButton(capi, "+",
                CairoFont.ButtonText(), CairoFont.ButtonPressedText(),
                () => { setInitial(getInitial() + 1); ModSettings.Instance.Save(capi); SetupDialog(); return true; },
                ElementBounds.Fixed(plusX, y, 32, 28), EnumButtonStyle.Small));
            // Trailing breathing room — Russian labels can wrap onto a second
            // visual line at certain GUI scales, and the next section's
            // header would otherwise butt right against the wrapped text.
            y += ROW + 8;
        }

        private bool OnOpenFolder()
        {
            // Pixel Art tab → jump straight to the images drop folder; other tabs
            // open the autochisel root.
            string target = currentTab == TAB_PIXELART
                ? GeneratorAssets.FolderPath("images")
                : ModPaths.Root;
            try { System.Diagnostics.Process.Start("explorer.exe", target); }
            catch { }
            return true;
        }

        private void UpdateGeneratorPreview()
        {
            generatorPreview?.Dispose();
            generatorPreview = null;
            genStats = null;
            cachedGeneratorStorage = null;

            var gen = CurrentGen;
            if (gen == null) return;

            // Param signature — drop stale color picks if anything that affects
            // the palette changed (a new image, different palette size, ...).
            string sig = gen.Name + "|" + string.Join(",",
                generatorParams.Select(kv => kv.Key + "=" + (kv.Value?.ToString() ?? "")));
            if (genPickedSignature != sig)
            {
                genPickedSignature = sig;
                genPickedMapping = null;
            }

            try
            {
                var shape = gen.Generate(generatorParams);
                if (shape == null || shape.Voxels == null) return;
                var storage = VoxelArrayConverter.FromShape(shape, gen.Name);
                if (storage == null || storage.GetBlockCount() == 0) return;

                cachedGeneratorStorage = storage;
                generatorPreview = ModelPreview.CreatePreviewTexture3D(
                    capi, storage, 280, genPreviewYaw, genPreviewPitch,
                    BuildGenPaletteOverride(storage));

                int ops = ChiselConveyor.CountChiselOperations(storage);
                var dims = storage.GetModelDimensions();
                genStats = new GenStats
                {
                    TotalVoxels = storage.GetTotalVoxelCount(),
                    BlockCount = storage.OriginalBlockCount,
                    ChiselOps = ops,
                    ChiselsNeeded = (float)Math.Ceiling(ops / (double)CHISEL_DURABILITY * 10) / 10f,
                    SizeX = dims.X, SizeY = dims.Y, SizeZ = dims.Z,
                    TimeEstimate = FormatTime(ChiselConveyor.EstimateSeconds(capi, ops))
                };
            }
            catch { }
        }

        /// <summary>
        /// Builds the palette override for the Generators preview from the
        /// current color picks (if any). Returns null when nothing's picked,
        /// which makes ModelPreview fall back to the .vox palette colors.
        /// </summary>
        private byte[][] BuildGenPaletteOverride(VoxelsStorage storage)
        {
            if (genPickedMapping == null || genPickedMapping.IsEmpty) return null;
            return BlockColorPicker.BuildPaletteOverride(
                capi, genPickedMapping, storage.UsedPaletteIndices);
        }

        /// <summary>
        /// Re-renders the Generators preview texture from the cached storage with
        /// the current yaw/pitch. Does NOT regenerate the shape — used while the
        /// user drags inside the preview box so rotation stays buttery.
        /// </summary>
        private void RebuildGeneratorTextureOnly()
        {
            if (cachedGeneratorStorage == null) return;
            generatorPreview?.Dispose();
            generatorPreview = ModelPreview.CreatePreviewTexture3D(
                capi, cachedGeneratorStorage, 280, genPreviewYaw, genPreviewPitch,
                BuildGenPaletteOverride(cachedGeneratorStorage));
        }

        // --- Generators tab: color picker handlers ---

        private void GenPickFromInventory()
        {
            if (cachedGeneratorStorage == null) return;
            if (genPickedMapping == null) genPickedMapping = new MaterialMapping();
            BlockColorPicker.AutoPick(capi, genPickedMapping,
                cachedGeneratorStorage.UsedPaletteIndices,
                cachedGeneratorStorage.Palette,
                BlockColorPicker.InventoryBlocks(capi));
            RebuildGeneratorTextureOnly();
            SetupDialog();
        }

        private void GenPickFromAllBlocks()
        {
            if (cachedGeneratorStorage == null) return;
            if (genPickedMapping == null) genPickedMapping = new MaterialMapping();
            BlockColorPicker.AutoPick(capi, genPickedMapping,
                cachedGeneratorStorage.UsedPaletteIndices,
                cachedGeneratorStorage.Palette,
                BlockColorPicker.AllGameBlocks(capi));
            RebuildGeneratorTextureOnly();
            SetupDialog();
        }

        private void GenResetPick()
        {
            genPickedMapping = null;
            RebuildGeneratorTextureOnly();
            SetupDialog();
        }

        private void OnGenerate()
        {
            var gen = CurrentGen;
            if (gen == null) return;

            try
            {
                var shape = gen.Generate(generatorParams);
                if (shape == null || shape.Voxels == null)
                {
                    capi.ShowChatMessage("Generator returned empty result.");
                    return;
                }

                // Always save the .vox so it's persistent. Refresh the Models tab
                // listing so the new file appears next time it opens.
                string savedFname = null;
                try
                {
                    string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    savedFname = $"{SanitizeFilename(gen.Name)}-{stamp}.vox";
                    string path = SysPath.Combine(ModPaths.Models, savedFname);
                    VoxFileWriter.Write(path, shape);

                    // If the player auto-picked colors via the Generators tab buttons,
                    // persist that mapping as a sidecar — same flow Copy mode uses.
                    // Loading the model from Models tab later skips the manual
                    // assignment dialog: colors arrive pre-mapped.
                    if (gen.SupportsColorPicker
                        && genPickedMapping != null && !genPickedMapping.IsEmpty)
                    {
                        string keyNoExt = savedFname.EndsWith(".vox", StringComparison.OrdinalIgnoreCase)
                            ? savedFname.Substring(0, savedFname.Length - 4) : savedFname;
                        RegisterMappingForFile(keyNoExt, genPickedMapping);
                        capi.ShowChatMessage(
                            $"[AutoChisel] Saved model: {savedFname} (with {genPickedMapping.AssignedCount} pre-mapped materials)");
                    }
                    else
                    {
                        capi.ShowChatMessage($"[AutoChisel] Saved model: {savedFname}");
                    }
                    NotifyModelSaved();
                }
                catch (Exception e)
                {
                    capi.ShowChatMessage($"[AutoChisel] Save failed: {e.Message}");
                    return;
                }

                // SaveAndLoad: also hand the storage to the chisel flow and close
                // the browser. Default Save just leaves the dialog open.
                if (gen.Action == GeneratorAction.SaveAndLoad)
                {
                    var storage = VoxelArrayConverter.FromShape(shape, gen.Name, gen.Name, generatorParams);
                    if (storage == null || storage.GetBlockCount() == 0)
                    {
                        capi.ShowChatMessage("Generated shape is empty.");
                        return;
                    }
                    TryClose();
                    onGeneratedModel?.Invoke(storage);
                }
            }
            catch (Exception e)
            {
                capi.ShowChatMessage($"Generator error: {e.Message}");
            }
        }

        private static string SanitizeFilename(string s)
        {
            if (string.IsNullOrEmpty(s)) return "generated";
            var invalid = SysIO.Path.GetInvalidFileNameChars();
            var arr = s.ToCharArray();
            for (int i = 0; i < arr.Length; i++)
                if (Array.IndexOf(invalid, arr[i]) >= 0 || arr[i] == ' ')
                    arr[i] = '_';
            return new string(arr);
        }

        private void OnNewScrollbarValue(float value)
        {
            var container = SingleComposer?.GetContainer("scroll-content");
            if (container == null) return;
            container.Bounds.fixedY = 3 - value;
            container.Bounds.CalcWorldBounds();
        }

        private bool OnSelectModel(int index)
        {
            if (index < 0 || index >= models.Count) return false;
            var mi = models[index];
            TryClose();
            onModelSelected?.Invoke(mi.FileName, mi.MaterialMapping);
            return true;
        }

        /// <summary>
        /// Opens a read-only 3D preview window for the selected model. Used for
        /// mono-color models that have no palette to assign — players still want
        /// to inspect the shape before loading.
        /// </summary>
        private void OpenModelPreview(int index)
        {
            if (index < 0 || index >= models.Count) return;
            var mi = models[index];
            if (mi.LoadFailed) return;

            VoxelsStorage previewStorage = null;
            try
            {
                var s = new VoxelsStorage(mi.FileName);
                if (s.GetBlockCount() > 0) previewStorage = s;
            }
            catch { }
            if (previewStorage == null) return;

            // Capture the model info so the in-preview Load button hands the
            // right (filename, mapping) pair to the mod even after the user
            // browses away from this row.
            var captured = mi;
            ModelPreviewDialog[] dlgRef = new ModelPreviewDialog[1];
            var dlg = new ModelPreviewDialog(capi, mi.FileName, previewStorage,
                onLoadRequested: () =>
                {
                    dlgRef[0]?.TryClose();
                    TryClose();
                    onModelSelected?.Invoke(captured.FileName, captured.MaterialMapping);
                });
            dlgRef[0] = dlg;
            dlg.TryOpen();
        }

        private void OpenMaterialAssignment(int index)
        {
            if (index < 0 || index >= models.Count) return;
            var mi = models[index];
            if (!mi.IsColored || mi.UsedPaletteIndices == null || mi.Palette == null) return;

            // Build a fresh VoxelsStorage for the dialog's 3D preview. Load failures
            // are non-fatal — the dialog still works without the preview panel.
            VoxelsStorage previewStorage = null;
            try
            {
                var s = new VoxelsStorage(mi.FileName);
                if (s.GetBlockCount() > 0) previewStorage = s;
            }
            catch { }

            // Captured locally so the load shortcut below can read the latest
            // mapping after the user clicks any of the auto-pick / dropdown rows.
            var captured = mi;
            var dlg = new MaterialAssignmentDialog(capi, mi.FileName, mi.UsedPaletteIndices,
                mi.Palette, mi.MaterialMapping, updated =>
                {
                    mi.MaterialMapping = updated;
                    // Persist across sessions — written to autochisel/material_mappings.json.
                    sessionMaterialMappings[mi.FileName] = updated.Clone();
                    SavePersistedMappings();

                    // Recompute ops/time/chisel-steel — coloring REMOVE+ADD ops change
                    // with the mapping, so the stats line must reflect the new totals.
                    try
                    {
                        var s = new VoxelsStorage(mi.FileName);
                        if (s.GetBlockCount() > 0)
                        {
                            s.MaterialMapping = updated.Clone();
                            int newOps = ChiselConveyor.CountChiselOperations(s);
                            mi.ChiselOps = newOps;
                            mi.ChiselsNeeded = (float)Math.Ceiling(newOps / (double)CHISEL_DURABILITY * 10) / 10f;
                            mi.TimeEstimateSP = FormatTime(ChiselConveyor.EstimateSeconds(capi, newOps));
                        }
                    }
                    catch { }

                    needsRecompose = true; // refresh count in label
                }, previewStorage,
                onLoadRequested: () =>
                {
                    // Mirror the Models-tab "Load" button: close everything and
                    // hand the (possibly freshly-mapped) MaterialMapping to the
                    // mod's selection handler.
                    var dlgRef = openMaterialDialog;
                    openMaterialDialog = null;
                    dlgRef?.TryClose();
                    TryClose();
                    onModelSelected?.Invoke(captured.FileName, captured.MaterialMapping);
                });
            openMaterialDialog = dlg;
            dlg.TryOpen();
        }

        // ================================================================
        // Render (preview textures for Models tab)
        // ================================================================

        public override void OnRenderGUI(float deltaTime)
        {
            // Throttle recompose — every stats-load triggers a full rebuild, which
            // transiently drops click handlers. Coalesce into one recompose per ~400ms.
            // Exception: recompose immediately when the background pass has finished
            // so the final "fully loaded" state appears right away.
            if (needsRecompose)
            {
                long now = capi.ElapsedMilliseconds;
                bool allLoaded = (bgTickId == 0); // ticker unregisters when done
                if (allLoaded || now - lastRecomposeMs >= RECOMPOSE_THROTTLE_MS)
                {
                    needsRecompose = false;
                    lastRecomposeMs = now;
                    SetupDialog();
                }
            }
            base.OnRenderGUI(deltaTime);

            // Render generator preview on Generators tab.
            // Anchor to genInsetBounds (NOT the scrolling gen-content container) so the
            // texture stays fixed when user scrolls the parameter list below it.
            if (IsGeneratorTab && generatorPreview != null && generatorPreview.TextureId != 0
                && genPreviewBoxBounds != null)
            {
                // Anchor directly to the preview box bounds so texture stays inside frame
                // regardless of dialog size / GUI scale.
                double inset = GuiElement.scaled(5);
                double pvX = genPreviewBoxBounds.absX + inset;
                double pvY = genPreviewBoxBounds.absY + inset;
                double pvW = genPreviewBoxBounds.OuterWidth - inset * 2;
                double pvH = genPreviewBoxBounds.OuterHeight - inset * 2;
                capi.Render.Render2DTexturePremultipliedAlpha(
                    generatorPreview.TextureId,
                    (float)pvX, (float)pvY,
                    (float)pvW, (float)pvH, 50f);
            }

            // Render Import-tab preview texture inside its dark frame.
            if (currentTab == 2 && importPreviewTexture != null && importPreviewTexture.TextureId != 0
                && importPreviewBoxBounds != null)
            {
                double inset = GuiElement.scaled(5);
                double pvX = importPreviewBoxBounds.absX + inset;
                double pvY = importPreviewBoxBounds.absY + inset;
                double pvW = importPreviewBoxBounds.OuterWidth - inset * 2;
                double pvH = importPreviewBoxBounds.OuterHeight - inset * 2;
                capi.Render.Render2DTexturePremultipliedAlpha(
                    importPreviewTexture.TextureId,
                    (float)pvX, (float)pvY,
                    (float)pvW, (float)pvH, 50f);
            }

            if (currentTab != 0 || !IsOpened() || SingleComposer == null) return;

            var scrollContent = SingleComposer.GetContainer("scroll-content");
            if (scrollContent == null || insetClipBounds == null) return;

            double clipX = insetClipBounds.absX, clipY = insetClipBounds.absY;
            double clipW = insetClipBounds.OuterWidth, clipH = insetClipBounds.OuterHeight;

            capi.Render.GlScissor((int)clipX, (int)(capi.Render.FrameHeight - clipY - clipH),
                (int)clipW, (int)clipH);
            capi.Render.GlScissorFlag(true);

            for (int i = 0; i < models.Count; i++)
            {
                var m = models[i];
                if (m.PreviewTexture == null || m.PreviewTexture.TextureId == 0) continue;
                // Account for the banner offset (loading indicator sits above rows)
                double rowY = scrollContent.Bounds.absY
                              + GuiElement.scaled(rowsStartYOffset)
                              + i * GuiElement.scaled(ROW_H);
                double pvSize = GuiElement.scaled(ROW_H - 14);
                double pvX = scrollContent.Bounds.absX + GuiElement.scaled(7);
                double pvY = rowY + GuiElement.scaled(7);
                if (pvY + pvSize < clipY || pvY > clipY + clipH) continue;
                capi.Render.Render2DTexturePremultipliedAlpha(
                    m.PreviewTexture.TextureId, (float)pvX, (float)pvY,
                    (float)pvSize, (float)pvSize, 50f);
            }

            capi.Render.GlScissorFlag(false);
        }

        // ================================================================
        // Lifecycle
        // ================================================================

        public override void OnGuiOpened()
        {
            base.OnGuiOpened();
            // Rescan scripts folder on every open so newly-added generator .cs files show up
            // without restarting the game.
            LoadGenerators();
            ScanFileList();
            SetupDialog();
            if (bgTickId != 0) capi.World.UnregisterGameTickListener(bgTickId);
            bgTickId = capi.World.RegisterGameTickListener(BackgroundComputeTick, 50);
        }

        public override void OnGuiClosed()
        {
            base.OnGuiClosed();
            if (bgTickId != 0)
            {
                capi.World.UnregisterGameTickListener(bgTickId);
                bgTickId = 0;
            }
        }


        // ================================================================
        // Mouse interaction — drag inside the Import preview box rotates the
        // camera around the voxelized shape. Only regenerates the texture
        // (cheap) not the whole voxelization (expensive).
        // ================================================================

        public override void OnMouseDown(MouseEvent args)
        {
            if (currentTab == 2 && importPreviewBoxBounds != null && IsInside(importPreviewBoxBounds, args.X, args.Y))
            {
                importDragging = true;
                importDragStartX = args.X;
                importDragStartY = args.Y;
                importDragStartYaw = importPreviewYaw;
                importDragStartPitch = importPreviewPitch;
                args.Handled = true;
                return;
            }
            if (IsGeneratorTab && genPreviewBoxBounds != null && IsInside(genPreviewBoxBounds, args.X, args.Y))
            {
                genDragging = true;
                genDragStartX = args.X;
                genDragStartY = args.Y;
                genDragStartYaw = genPreviewYaw;
                genDragStartPitch = genPreviewPitch;
                args.Handled = true;
                return;
            }
            base.OnMouseDown(args);
        }

        public override void OnMouseMove(MouseEvent args)
        {
            if (importDragging)
            {
                double dx = args.X - importDragStartX;
                double dy = args.Y - importDragStartY;
                // ~0.6° per pixel feels natural — a full spin is ~600px of drag.
                importPreviewYaw   = importDragStartYaw   + dx * (Math.PI / 300.0);
                importPreviewPitch = importDragStartPitch - dy * (Math.PI / 300.0);
                ClampPitch(ref importPreviewPitch);

                // Throttle texture rebuild to ~30 fps so heavy meshes don't lag the UI.
                long now = capi.ElapsedMilliseconds;
                if (now - importLastDragRebuildMs >= 33)
                {
                    importLastDragRebuildMs = now;
                    RebuildImportTextureOnly();
                }
                args.Handled = true;
                return;
            }
            if (genDragging)
            {
                double dx = args.X - genDragStartX;
                double dy = args.Y - genDragStartY;
                genPreviewYaw   = genDragStartYaw   + dx * (Math.PI / 300.0);
                genPreviewPitch = genDragStartPitch - dy * (Math.PI / 300.0);
                ClampPitch(ref genPreviewPitch);

                long now = capi.ElapsedMilliseconds;
                if (now - genLastDragRebuildMs >= 33)
                {
                    genLastDragRebuildMs = now;
                    RebuildGeneratorTextureOnly();
                }
                args.Handled = true;
                return;
            }
            base.OnMouseMove(args);
        }

        public override void OnMouseUp(MouseEvent args)
        {
            if (importDragging)
            {
                importDragging = false;
                RebuildImportTextureOnly();
                args.Handled = true;
                return;
            }
            if (genDragging)
            {
                genDragging = false;
                RebuildGeneratorTextureOnly();
                args.Handled = true;
                return;
            }

            // Hit-test the 2D model preview thumbnails BEFORE base.OnMouseUp:
            // the scroll container otherwise marks the click as handled and
            // our test never fires. Same coords as the OnRenderGUI render path.
            if (currentTab == 0 && IsOpened() && SingleComposer != null
                && insetClipBounds != null)
            {
                var sc = SingleComposer.GetContainer("scroll-content");
                if (sc != null)
                {
                    double clipY  = insetClipBounds.absY;
                    double clipH  = insetClipBounds.OuterHeight;
                    double pvSize = GuiElement.scaled(ROW_H - 14);
                    double pvX    = sc.Bounds.absX + GuiElement.scaled(7);

                    for (int i = 0; i < models.Count; i++)
                    {
                        // Mirror button gating: skip still-loading and broken rows
                        if (!models[i].StatsLoaded || models[i].LoadFailed) continue;

                        double rowY = sc.Bounds.absY
                                      + GuiElement.scaled(rowsStartYOffset)
                                      + i * GuiElement.scaled(ROW_H);
                        double pvY = rowY + GuiElement.scaled(7);
                        if (pvY + pvSize < clipY || pvY > clipY + clipH) continue;

                        if (args.X >= pvX && args.X < pvX + pvSize
                            && args.Y >= pvY && args.Y < pvY + pvSize)
                        {
                            OpenMaterialAssignment(i);
                            args.Handled = true;
                            return;
                        }
                    }
                }
            }

            base.OnMouseUp(args);
        }

        private static void ClampPitch(ref double p)
        {
            if (p >  Math.PI / 2 - 0.05) p =  Math.PI / 2 - 0.05;
            if (p < -Math.PI / 2 + 0.05) p = -Math.PI / 2 + 0.05;
        }

        private static bool IsInside(ElementBounds b, double x, double y)
        {
            return x >= b.absX && x < b.absX + b.OuterWidth
                && y >= b.absY && y < b.absY + b.OuterHeight;
        }

        // Discrete steps for the Palette-colors stepper. Mostly powers of two —
        // each step makes a clearly visible difference. 254 caps the .vox palette
        // (slot 255 reserved for default gray, slot 0 for empty).
        private static readonly int[] PALETTE_STEPS =
            { 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 254 };

        private static int StepPaletteColors(int current, int dir)
        {
            // Find current's index, or the nearest step if current came from
            // outside the table (e.g. saved settings from an older version).
            int idx = 0;
            int bestDelta = Math.Abs(PALETTE_STEPS[0] - current);
            for (int i = 1; i < PALETTE_STEPS.Length; i++)
            {
                int d = Math.Abs(PALETTE_STEPS[i] - current);
                if (d < bestDelta) { bestDelta = d; idx = i; }
            }
            int next = Math.Clamp(idx + dir, 0, PALETTE_STEPS.Length - 1);
            return PALETTE_STEPS[next];
        }

        /// <summary>
        /// Trim long file names so they don't overflow their text bounds and
        /// run under adjacent buttons. Keeps the first <paramref name="maxChars"/>
        /// characters and appends "...".
        /// </summary>
        private static string TruncateName(string name, int maxChars = 12)
        {
            if (string.IsNullOrEmpty(name) || name.Length <= maxChars) return name;
            if (maxChars <= 3) return new string('.', maxChars);
            return name.Substring(0, maxChars) + "...";
        }

        private static void RoundRect(Context ctx, double x, double y, double w, double h, double r)
        {
            ctx.NewPath();
            ctx.Arc(x + w - r, y + r, r, -Math.PI / 2, 0);
            ctx.Arc(x + w - r, y + h - r, r, 0, Math.PI / 2);
            ctx.Arc(x + r, y + h - r, r, Math.PI / 2, Math.PI);
            ctx.Arc(x + r, y + r, r, Math.PI, 3 * Math.PI / 2);
            ctx.ClosePath();
        }

        public override void Dispose()
        {
            if (bgTickId != 0) capi.World.UnregisterGameTickListener(bgTickId);
            foreach (var m in models) m.PreviewTexture?.Dispose();
            generatorPreview?.Dispose();
            base.Dispose();
        }
    }
}
