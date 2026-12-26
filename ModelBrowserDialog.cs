using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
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
        public byte[] PreviewPixels;
        public int Index;
        private int previewVersion;
        internal int PreviewVersion { get => previewVersion; set => previewVersion = value; }
        internal void InvalidatePreview() { previewVersion++; }

        // Palette info (for colored models)
        public bool IsColored;
        public List<byte> UsedPaletteIndices = new List<byte>();
        public byte[][] Palette;
        public int[] PaletteColorCounts;
        public MaterialMapping MaterialMapping = new MaterialMapping();
        internal int MappingRevision;
        internal DateTime LastWriteUtc;
        internal int PlacementVersion = -1;
        internal IEnumerator<int> PendingEstimate;
    }

    public partial class ModelBrowserDialog : GuiDialog
    {
        private const int CHISEL_DURABILITY = 6000;
        private const float OPS_PER_SEC_SP = 120f;

        private const int DLG_W = 978;
        private const int INSET_H = 457;
        private const int ROW_H = 137;
        private const int TAB_H = 42;
        private const int CONTENT_H = 666;
        private const int MAIN_TOP = 120;
        private const int MAIN_H = 457;
        private const int MAIN_RIGHT_X = 315;
        private const int MAIN_RIGHT_W = 663;
        private const int STAGE_H = 357;
        private const int FOOTER_TOP = 590;
        private const int FOOTER_H = 76;

        private List<ModelInfo> models = new List<ModelInfo>();
        private Action<string, MaterialMapping, VoxelsStorage> onModelSelected;
        private Action<VoxelsStorage> onGeneratedModel;
        private int nextStatsIndex = 0;
        private long bgTickId = 0;
        private bool needsRecompose = false;
        private bool pointerDown = false;
        private long lastRecomposeMs = 0;
        private const long RECOMPOSE_THROTTLE_MS = 400;
        private ElementBounds insetClipBounds;
        private ElementBounds bgBounds;
        private long openStartMs;
        private long listStartMs;
        private bool closingPlayed;

        // --- Voxel browser redesign state ---
        private readonly HashSet<string> favorites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool favoritesLoaded;
        private string searchQuery = "";
        private bool onlyFavorites = false;
        private bool sortDescending = false;
        private readonly PaneSplitterState splitterState = new PaneSplitterState(
            SharedUi.SavedPaneLeftWidth, SharedUi.MinLeftPane, SharedUi.MaxLeftPane, SharedUi.PaneGap);
        private PaneSplitterElement splitterElement;
        private readonly List<(ElementBounds Bounds, Func<double, double> X, Func<double, double> W)>
            livePaneBounds = new List<(ElementBounds, Func<double, double>, Func<double, double>)>();
        private Dictionary<GuiElementContainer, Func<double, double>> liveScrollPanes;
        private Dictionary<GuiElementContainer, Func<double, double>> LiveScrollPanes =>
            liveScrollPanes ?? (liveScrollPanes = new Dictionary<GuiElementContainer, Func<double, double>>());
        private readonly Dictionary<string, CatalogFilterState> studioFilterStates
            = new Dictionary<string, CatalogFilterState>(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> studioFavorites
            = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        private readonly HashSet<string> studioFavoritesLoaded = new HashSet<string>(StringComparer.Ordinal);
        internal double PaneLeftWidth => SharedUi.ClampLeftPane(splitterState.EffectiveLeft);
        internal double PaneRightX => SharedUi.RightX(PaneLeftWidth);
        internal double PaneRightW => SharedUi.RightW(PaneLeftWidth);
        private int selectedModelIndex = -1;
        private List<ModelInfo> visibleModels = new List<ModelInfo>();
        private ModelGalleryElement gallery;
        private double modelsGalleryScroll;
        private StagePreviewElement stageElement;
        private SwatchStripElement swatchStrip;
        private VoxelButton favFilterBtn;
        private VoxelButton sortBtn;
        private VoxelButton studioFavFilterBtn;
        private VoxelButton studioSortBtn;
        private VoxelButton stageSpinBtn;
        private VoxelButton stageRulerBtn;
        private GuiElementStaticText countLabel;
        private readonly GuiElementStaticText[] statValueTexts = new GuiElementStaticText[4];
        private ElementBounds stageBounds;
        private ElementBounds statsBounds;
        private ElementBounds asideBounds;
        private double stageYaw = SceneProjection.DefaultStageYaw, stagePitch = SceneProjection.DefaultStagePitch, stageZoom = 1.0;
        // Shared with Studio and the embedded Materials preview so ground/ruler toggles match.
        private readonly StageViewState stageView = new StageViewState();
        private bool stageAutoSpin = false, stageDragging = false;
        private double stageDragStartX, stageDragStartY, stageDragStartYaw, stageDragStartPitch;
        private long stageLastCpuRebuildMs = 0;
        private LoadedTexture stageTexture;
        private bool stageLoading = false;
        private bool stageLoadFailed = false;
        private StageLoadCoordinator stageLoader;

        internal sealed class StatsResult
        {
            public int Generation, Index;
            public bool Failed;
            public bool PreserveSurroundings;
            public int MappingRevision;
            public int Ops, TotalVoxels, BlockCount, SizeX, SizeY, SizeZ, InteriorFilled;
            public float ChiselsNeeded;
            public byte[] Pixels;
            public bool IsColored;
            public List<byte> UsedIndices;
            public byte[][] Palette;
            public int[] PaletteColorCounts;
            public MaterialMapping Mapping;
        }
        private readonly ConcurrentQueue<(int Generation, StatsResult Result)> statsQueue
            = new ConcurrentQueue<(int Generation, StatsResult Result)>();
        private CancellationTokenSource statsCts;
        private int statsGeneration = 0;
        private bool carveMode = false;
        private int generatorPreviewLifecycle;
        private bool generatorPreviewValid;
        private int generatorPreviewLifecycleAt;
        private IShapeGenerator generatorPreviewSource;
        private string generatorPreviewParamSignature;

        /// <summary>Updates cached stats and active previews when the conveyor switches
        /// between normal and carve (preserve-surroundings) operation counting.</summary>
        internal void SetCarveMode(bool enabled)
        {
            if (carveMode == enabled) return;
            carveMode = enabled;
            foreach (var m in models)
            {
                m.StatsLoaded = false;
                m.InvalidatePreview();
            }
            gallery?.InvalidateAll();
            // Restarting bumps the generation and discards queued results from the old mode.
            if (models.Count > 0) StartStatsWorker();
            else CancelStatsWorker();
            RefreshCachedPreviewStatsForMode();
            UpdateSelectedDetailsUI();
        }

        // Last scroll offset per scroll container, restored after SetupDialog recompose.
        private readonly Dictionary<string, float> scrollOffsets = new Dictionary<string, float>();
        // Initial layout offset and viewport height per scroll container.
        private readonly Dictionary<string, float> scrollViewportH = new Dictionary<string, float>();
        private readonly Dictionary<string, float> scrollContentH = new Dictionary<string, float>();
        private readonly List<(string containerKey, string barKey, float contentH)> pendingScrollRestores
            = new List<(string, string, float)>();

        // Studio catalog page (full catalog when open, thumbnail rail + detail when closed).
        private StudioCatalogElement studioCatalog;
        private StudioRailElement studioRail;
        private readonly Dictionary<string, ThinScrollbarElement> thinScrollbars
            = new Dictionary<string, ThinScrollbarElement>();
        private GuiElementStaticText studioCountLabel;
        private ElementBounds settingsPageBounds;
        private ElementBounds studioDetailBounds;
        private ElementBounds studioSearchBounds;
        private MaterialWindowController pendingMaterialDispose;
        private bool studioCatalogOpen = true;

        private enum BrowserPage { Tabs, Materials, Copy }
        private BrowserPage browserPage = BrowserPage.Tabs;
        private int materialReturnTab;
        private MaterialWindowController materialController;
        private MaterialWindowElement materialElement;
        private bool materialGuideOpen;

        private void ResetStudioCatalogState()
        {
            studioCatalogOpen = true;
        }

        internal void SetStudioCatalogOpen(bool open)
        {
            studioCatalogOpen = open;
        }

        internal virtual void ShowStudioCatalogAll()
        {
            SetStudioCatalogOpen(true);
            SetupDialog();
        }

        private double GetStudioScrollOffset(string key) =>
            scrollOffsets != null && scrollOffsets.TryGetValue(key, out float v) ? v : 0;

        private void SetStudioScrollOffset(string key, double value)
        {
            if (scrollOffsets == null) return;
            scrollOffsets[key] = (float)Math.Max(0, value);
        }

        private string StudioCatalogTitle()
        {
            if (currentTab == 4) return Lang.T("VOX Studio");
            if (currentTab == TAB_PIXELART) return Lang.T("Pixel Art");
            if (currentTab == 2) return Lang.T("Import Mesh");
            return Lang.T("Generators");
        }

        internal static string CatalogScopeFor(string scrollKey)
        {
            if (scrollKey == "pixel-catalog") return "pixelart";
            if (scrollKey == "import-catalog") return "import";
            if (scrollKey == "vox-catalog") return "voxstudio";
            return "generators";
        }

        internal CatalogFilterState GetCatalogFilter(string scope)
        {
            if (!studioFilterStates.TryGetValue(scope, out var state))
            {
                state = new CatalogFilterState();
                studioFilterStates[scope] = state;
            }
            return state;
        }

        internal HashSet<string> GetStudioFavorites(string scope)
        {
            if (!studioFavorites.TryGetValue(scope, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                studioFavorites[scope] = set;
            }
            if (studioFavoritesLoaded.Add(scope))
            {
                string path = ModPaths.StudioFavoritesFile(scope);
                foreach (var key in CatalogFilters.LoadFavorites(path,
                    err => capi?.Logger?.Warning("[AutoChisel] Failed to load favorites: " + err)))
                    set.Add(key);
            }
            return set;
        }

        internal bool IsStudioFavorite(string scope, string key) =>
            !string.IsNullOrEmpty(key) && GetStudioFavorites(scope).Contains(key);

        internal bool ToggleStudioFavorite(string scope, string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            var set = GetStudioFavorites(scope);
            bool nowFavorite;
            if (set.Remove(key)) nowFavorite = false;
            else { set.Add(key); nowFavorite = true; }
            CatalogFilters.SaveFavorites(ModPaths.StudioFavoritesFile(scope), set,
                err => capi?.Logger?.Warning("[AutoChisel] Failed to save favorites: " + err));
            studioCatalog?.RefreshFiltering();
            return nowFavorite;
        }

        internal static bool ShouldHidePaneSplitter(int tab, bool guideOpen) =>
            guideOpen || tab == 3;

        private void AddPaneSplitter(GuiComposer comp, bool hidden = false)
        {
            splitterState.Hidden = hidden;
            splitterElement = new PaneSplitterElement(capi, splitterState,
                ElementBounds.Fixed(0, MAIN_TOP, DLG_W, MAIN_H));
            splitterElement.OnCommit = OnPaneSplitterCommit;
            comp.AddInteractiveElement(splitterElement, "paneSplitter");
        }

        internal virtual void RebuildForPaneWidth() { SetupDialog(); }

        private void OnPaneSplitterCommit(double leftWidth)
        {
            splitterState.LeftWidth = SharedUi.ClampLeftPane(leftWidth);
            ApplyLivePaneLayout();
            SharedUi.SavePaneRatio(capi, splitterState.LeftWidth);
            // Rebuild only once after release: running drags never recompose thumbnails.
            RebuildForPaneWidth();
        }

        private void TrackPane(ElementBounds bounds, Func<double, double> x, Func<double, double> w)
        {
            if (bounds == null) return;
            livePaneBounds.Add((bounds, x, w));
        }

        private void TrackRightPanel(ElementBounds bounds) =>
            TrackPane(bounds, SharedUi.RightX, SharedUi.RightW);

        private void TrackDetailPanel(ElementBounds bounds) =>
            TrackPane(bounds, l => STUDIO_DETAIL_X, l => Math.Max(150, l - STUDIO_DETAIL_X));

        private const double StudioScrollInsetX = 8;
        private const double StudioScrollInsetY = 38;
        private const double StudioScrollRightPad = 28;
        private const double StudioScrollBottomPad = 10;

        private static double StudioScrollContentWidth(double paneWidth) =>
            Math.Max(1, paneWidth - StudioScrollInsetX - StudioScrollRightPad);

        private void TrackStudioContentWidth(GuiElementContainer area, ElementBounds bounds,
            Func<double, double> x, Func<double, double> w)
        {
            var panes = liveScrollPanes;
            if (area == null || bounds == null || panes == null ||
                !panes.TryGetValue(area, out Func<double, double> paneW)) return;
            TrackPane(bounds,
                l => x(StudioScrollContentWidth(paneW(l))),
                l => w(StudioScrollContentWidth(paneW(l))));
        }

        private double StudioContentWidthNow(GuiElementContainer area)
        {
            var panes = liveScrollPanes;
            if (area == null || panes == null ||
                !panes.TryGetValue(area, out Func<double, double> paneW)) return 0;
            return StudioScrollContentWidth(paneW(PaneLeftWidth));
        }

        private void ApplyLivePaneLayout()
        {
            // While dragging, TargetLeft comes from the move event; re-reading Input would override it.
            if (!splitterState.Dragging)
                splitterElement?.UpdateHover(capi.Input.MouseX, capi.Input.MouseY);
            double left = PaneLeftWidth;
            foreach (var e in livePaneBounds)
            {
                if (e.Bounds == null) continue;
                e.Bounds.fixedX = e.X(left);
                e.Bounds.fixedWidth = Math.Max(1, e.W(left));
            }
            // Update parent world bounds before descendants so hit/render boxes see the new width.
            foreach (var e in livePaneBounds)
                e.Bounds?.CalcWorldBounds();
        }

        private string StudioCatalogCountText()
        {
            int shown = studioCatalog?.VisibleCount ?? 0;
            int total = studioCatalog?.TotalCount ?? 0;
            return string.Format(Lang.T("Shown {0} of {1}"), shown, total);
        }

        private void UpdateStudioCatalogCountLabel()
        {
            if (studioCountLabel != null) SetLabelText(studioCountLabel, StudioCatalogCountText());
        }

        private bool OnToggleStudioFavoritesFilter(string scope)
        {
            var filter = GetCatalogFilter(scope);
            filter.OnlyFavorites = !filter.OnlyFavorites;
            studioFavFilterBtn?.SetActive(filter.OnlyFavorites);
            studioCatalog?.RefreshFiltering();
            UpdateStudioCatalogCountLabel();
            return true;
        }

        private bool OnToggleStudioSort(string scope)
        {
            var filter = GetCatalogFilter(scope);
            filter.SortDescending = !filter.SortDescending;
            studioSortBtn?.SetActive(filter.SortDescending);
            studioCatalog?.RefreshFiltering();
            UpdateStudioCatalogCountLabel();
            return true;
        }

        private void AddStudioRail(GuiComposer comp, List<StudioCatalogItem> items, string scrollKey)
        {
            var bounds = ElementBounds.Fixed(0, MAIN_TOP, STUDIO_RAIL_W, STUDIO_H);
            studioRail = new StudioRailElement(capi, this, bounds, items, scrollKey);
            comp.AddInteractiveElement(studioRail, "studioRail");
            TrackPane(bounds, l => 0, l => STUDIO_RAIL_W);
        }

        private void AddStudioCatalog(GuiComposer comp, List<StudioCatalogItem> items, string scrollKey,
            string emptyMessage)
        {
            double leftW = PaneLeftWidth;
            string scope = StudioCatalogElement.CatalogScopeFor(scrollKey);
            var filter = GetCatalogFilter(scope);
            var aside = ElementBounds.Fixed(0, MAIN_TOP, leftW, STUDIO_H);
            comp.AddStaticCustomDraw(aside, (ctx, s, b) =>
                VoxelTheme.DrawInset(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight));
            TrackPane(aside, l => 0, l => l);

            double sortX = Math.Max(10, leftW - 16 - 38);
            double favX = Math.Max(10, sortX - 5 - 38);
            double searchW = Math.Max(60, favX - 5 - 10);
            var searchBounds = ElementBounds.Fixed(10, MAIN_TOP + 10, searchW, 38);
            studioSearchBounds = searchBounds;
            comp.AddTextInput(searchBounds, OnModelSearchChanged, UiFonts.Apply(CairoFont.TextInput()), "modelSearch");
            TrackPane(searchBounds,
                l => 10,
                l => Math.Max(60, Math.Max(10, Math.Max(10, l - 16 - 38) - 5 - 38) - 15));

            var favBounds = ElementBounds.Fixed(favX, MAIN_TOP + 10, 38, 38);
            studioFavFilterBtn = new VoxelButton(capi, "", () => OnToggleStudioFavoritesFilter(scope), favBounds,
                VoxelButtonStyle.Normal, 13f, filter.OnlyFavorites, true, "star", 20f);
            comp.AddInteractiveElement(studioFavFilterBtn, "studioFavFilter");
            RegisterTooltip(favBounds, () => Lang.T("Favorites"));
            TrackPane(favBounds, l => Math.Max(10, Math.Max(10, l - 16 - 38) - 5 - 38), l => 38);

            var sortBounds = ElementBounds.Fixed(sortX, MAIN_TOP + 10, 38, 38);
            studioSortBtn = new VoxelButton(capi, "", () => OnToggleStudioSort(scope), sortBounds,
                VoxelButtonStyle.Normal, 13f, filter.SortDescending, true, "sort", 20f);
            comp.AddInteractiveElement(studioSortBtn, "studioSort");
            RegisterTooltip(sortBounds, () => Lang.T("Sort"));
            TrackPane(sortBounds, l => Math.Max(10, l - 16 - 38), l => 38);

            var catalogBounds = ElementBounds.Fixed(10, MAIN_TOP + 57, Math.Max(80, leftW - 20), 365);
            studioCatalog = new StudioCatalogElement(capi, this, catalogBounds, items, scrollKey, emptyMessage);
            comp.AddInteractiveElement(studioCatalog, "studioCatalog");
            TrackPane(catalogBounds, l => 10, l => Math.Max(80, l - 20));

            var countBounds = ElementBounds.Fixed(10, MAIN_TOP + 428, Math.Max(80, leftW - 20), 18);
            studioCountLabel = new DynamicLabelElement(capi, StudioCatalogCountText(), EnumTextOrientation.Center, countBounds,
                UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(new double[] { 0.698, 0.784, 0.753, 0.95 })));
            comp.AddInteractiveElement(studioCountLabel, "studioCatalogCount");
            TrackPane(countBounds, l => 10, l => Math.Max(80, l - 20));
        }

        private List<StudioCatalogItem> BuildGeneratorCatalogItems(bool isPixelArt)
        {
            var items = new List<StudioCatalogItem>();
            if (isPixelArt)
            {
                var files = GeneratorAssets.ListImages()
                    .OrderBy(SysPath.GetFileName)
                    .ToArray();
                var pstore = EnsurePixelArtParams();
                string selectedFile = pstore.GetString("file", "");
                if (files.Length > 0 && Array.IndexOf(files.Select(SysPath.GetFileName).ToArray(), selectedFile) < 0)
                {
                    selectedFile = SysPath.GetFileName(files[0]);
                    pstore["file"] = selectedFile;
                }
                for (int i = 0; i < files.Length; i++)
                {
                    string name = SysPath.GetFileName(files[i]);
                    items.Add(new StudioCatalogItem
                    {
                        Key = "pixel:" + name,
                        Title = name,
                        Subtitle = Lang.T("Image"),
                        Icon = "image",
                        FavoriteKey = name,
                        ThumbnailPath = files[i],
                        Payload = "pixel",
                        SourcePath = files[i],
                        Index = i,
                        Selected = string.Equals(name, selectedFile, StringComparison.OrdinalIgnoreCase)
                    });
                }
                return items;
            }

            items.Add(new StudioCatalogItem
            {
                Key = "gen:more",
                Title = Lang.T("Create a generator"),
                Subtitle = Lang.T("Build your own tool"),
                Icon = "star",
                FavoriteKey = "gen-more",
                Payload = "gen-more",
                Index = -1,
                Selected = selectedGenerator < 0
            });
            for (int i = 0; i < generators.Count; i++)
            {
                var g = generators[i];
                string desc = g?.Description ?? "";
                int nl = desc.IndexOf('\n');
                if (nl >= 0) desc = desc.Substring(0, nl);
                byte[] logo = SafeGeneratorLogo(g);
                items.Add(new StudioCatalogItem
                {
                    Key = "gen:" + i,
                    Title = g?.Name ?? "",
                    Subtitle = desc,
                    Icon = ResolveGeneratorIcon(g),
                    LogoPng = logo,
                    LogoFingerprint = StudioLogos.Fingerprint(logo),
                    FavoriteKey = "generator:" + (g?.Name ?? ("#" + i)),
                    Payload = "generator",
                    Index = i,
                    Selected = selectedGenerator == i
                });
            }
            return items;
        }

        private List<StudioCatalogItem> BuildImportCatalogItems()
        {
            var items = new List<StudioCatalogItem>();
            for (int i = 0; i < importObjFiles.Count; i++)
            {
                string path = importObjFiles[i];
                string name = SysPath.GetFileName(path);
                var item = new StudioCatalogItem
                {
                    Key = "import:" + path,
                    Title = name,
                    Subtitle = ImportFileInfo(path),
                    Icon = "import",
                    FavoriteKey = path,
                    Payload = "import",
                    Index = i,
                    SourcePath = path,
                    Selected = SameImportPath(importSelectedPath, path)
                };
                items.Add(item);
            }
            return items;
        }

        private static string FormatFileSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024) + " KB";
            return (bytes / (1024 * 1024)) + " MB";
        }

        private static string ImportFileInfo(string path)
        {
            try
            {
                var fi = new SysIO.FileInfo(path);
                if (fi.Exists) return FormatFileSize(fi.Length);
            }
            catch { }
            return "";
        }

        internal void EnsureCatalogThumbnail(StudioCatalogItem item)
        {
            if (item == null || item.ThumbnailPixels != null) return;
            try
            {
                if (item.Payload == "import") PopulateImportThumbnail(item, item.SourcePath);
            }
            catch { }
        }

        private static void ApplyImportThumb(StudioCatalogItem item,
            (byte[] pixels, int w, int h, int version, string info, long used) entry)
        {
            if (!string.IsNullOrEmpty(entry.info)) item.Subtitle = entry.info;
            if (entry.pixels == null) return;
            item.ThumbnailPixels = entry.pixels;
            item.ThumbnailW = entry.w;
            item.ThumbnailH = entry.h;
            item.ThumbnailVersion = entry.version;
        }

        private void PopulateImportThumbnail(StudioCatalogItem item, string path)
        {
            if (item == null || string.IsNullOrEmpty(path)) return;
            try
            {
                var fi = new SysIO.FileInfo(path);
                if (!fi.Exists) return;
                long ticks = fi.LastWriteTimeUtc.Ticks;
                string key = path + "|" + fi.Length + "|" + ticks;
                if (importThumbCache == null)
                    importThumbCache = new Dictionary<string, (byte[] pixels, int w, int h, int version, string info, long used)>();
                long now = ++importThumbClock;
                if (importThumbCache.TryGetValue(key, out var cached))
                {
                    cached.used = now;
                    importThumbCache[key] = cached;
                    ApplyImportThumb(item, cached);
                    return;
                }
                byte[] px = null;
                int w = 0, h = 0;
                string info = null;
                try
                {
                    var settings = new VoxelizeSettings
                    {
                        Resolution = 24, FillInterior = true, FlipY = false, SwapYZ = false,
                        MaxPaletteColors = 64, SurfaceSamplesPerVoxel = 1
                    };
                    var mesh = MeshImporter.Parse(path, out string _, null);
                    if (mesh != null)
                    {
                        var shape = Voxelizer.Voxelize(mesh, settings, out string _, null);
                        if (shape != null)
                        {
                            var storage = VoxelArrayConverter.FromShape(shape, "thumb");
                            if (storage != null && storage.GetBlockCount() > 0)
                            {
                                px = ModelPreview.CreatePreviewPixels(storage, 77);
                                if (px != null)
                                {
                                    w = 77; h = 77;
                                    var dims = storage.GetModelDimensions();
                                    if (dims != null && dims.X > 0 && dims.Y > 0 && dims.Z > 0)
                                        info = dims.X + " × " + dims.Y + " × " + dims.Z;
                                }
                            }
                        }
                    }
                }
                catch { px = null; }
                int version = (int)(ticks ^ (fi.Length * 397));
                if (version == 0) version = 1;
                var entry = (px, w, h, version, info, now);
                if (importThumbCache.Count >= MaxImportThumbs)
                {
                    string oldest = null;
                    long oldestUsed = long.MaxValue;
                    foreach (var kv in importThumbCache)
                    {
                        if (kv.Value.used >= oldestUsed) continue;
                        oldestUsed = kv.Value.used;
                        oldest = kv.Key;
                    }
                    if (oldest != null) importThumbCache.Remove(oldest);
                }
                importThumbCache[key] = entry;
                ApplyImportThumb(item, entry);
            }
            catch { }
        }

        internal bool ApplyStudioCatalogItem(StudioCatalogItem item)
        {
            if (item == null) return false;
            switch (item.Payload)
            {
                case "gen-more":
                {
                    bool changed = selectedGenerator != -1;
                    selectedGenerator = -1;
                    genActionStatus = "";
                    genActionError = "";
                    if (changed) ResetGeneratorParams();
                    SetStudioCatalogOpen(false);
                    return true;
                }
                case "generator":
                {
                    if (item.Index < 0 || item.Index >= generators.Count) return false;
                    bool changed = selectedGenerator != item.Index;
                    selectedGenerator = item.Index;
                    genActionStatus = "";
                    genActionError = "";
                    if (changed) ResetGeneratorParams();
                    SetStudioCatalogOpen(false);
                    return true;
                }
                case "pixel":
                {
                    var pg = pixelArtGen;
                    if (pg == null) return false;
                    var param = pg.Parameters.FirstOrDefault(p => p.Id == "file");
                    string fileName = item.Title;
                    if (param?.DropdownValues == null || string.IsNullOrEmpty(fileName) ||
                        Array.IndexOf(param.DropdownValues, fileName) < 0) return false;
                    var pstore = EnsurePixelArtParams();
                    if (!string.Equals(pstore.GetString("file", ""), fileName, StringComparison.Ordinal))
                        pstore["file"] = fileName;
                    SetStudioCatalogOpen(false);
                    return true;
                }
                case "vox-ai":
                case "vox-pixhull":
                {
                    SwitchVoxMode(item.Payload == "vox-pixhull" ? VOX_MODE_PIXHULL : VOX_MODE_AI);
                    SetStudioCatalogOpen(false);
                    return true;
                }
                case "import":
                {
                    string path = item.SourcePath;
                    if (string.IsNullOrEmpty(path) && item.Index >= 0 && item.Index < importObjFiles.Count)
                        path = importObjFiles[item.Index];
                    if (string.IsNullOrEmpty(path)) return false;
                    RescanObjFolder();
                    int idx = FindImportFileIndex(path);
                    bool changed = !SameImportPath(importSelectedPath, path) || idx < 0;
                    importSelectedPath = idx >= 0 ? importObjFiles[idx] : path;
                    importSelectedIdx = idx;
                    if (changed)
                    {
                        importPickedMapping = null;
                        importPickedSignature = null;
                        InvalidateImportPreview();
                        importLastBuiltFor = "";
                        if (idx < 0) importStatus = MissingImportMessage(path);
                    }
                    SetStudioCatalogOpen(false);
                    return true;
                }
            }
            return false;
        }

        internal virtual void PickStudioCatalogItem(StudioCatalogItem item)
        {
            if (!ApplyStudioCatalogItem(item)) return;
            SetupDialog();
        }

        private void SelectGeneratorPage(int newSel)
        {
            if (newSel == selectedGenerator) return;
            selectedGenerator = newSel;
            genActionStatus = "";
                    genActionError = "";
            ResetGeneratorParams();
            SetStudioCatalogOpen(false);
            SetupDialog();
        }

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
        private string importSelectedPath = "";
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
        private double importPreviewYaw = SceneProjection.DefaultPreviewYaw;
        private double importPreviewPitch = SceneProjection.DefaultPreviewPitch;
        private string importTextureKey = ""; // cache: textures depend on voxelized shape AND camera angles

        // Mouse-drag rotation state (Import tab only)
        private bool importDragging = false;
        private double importDragStartX, importDragStartY;
        private double importDragStartYaw, importDragStartPitch;
        private long importLastDragRebuildMs = 0;

        // Palette picks for the import preview — same lifecycle as genPickedMapping.
        // Preserved across angle/parameter changes; cleared when the palette or the
        // selected mesh changes. Saving the .vox writes a sidecar mapping.
        private MaterialMapping importPickedMapping;
        private string importPickedSignature;
        private VoxelsStorage cachedImportStorage; // last storage built for the preview
        private GenStats importStats;
        private const int MaxImportThumbs = 128;
        private long importThumbClock;
        private Dictionary<string, (byte[] pixels, int w, int h, int version, string info, long used)> importThumbCache;

        // 3D preview camera for Generators tab (same iso defaults as Import).
        private double genPreviewYaw = SceneProjection.DefaultPreviewYaw;
        private double genPreviewPitch = SceneProjection.DefaultPreviewPitch;
        private VoxelsStorage cachedGeneratorStorage; // last generated storage, used for camera-only re-renders
        private bool genDragging = false;
        private double genDragStartX, genDragStartY;
        private double genDragStartYaw, genDragStartPitch;
        private long genLastDragRebuildMs = 0;

        // Shared preview controls for the three Studio pages (Generators,
        // Pixel Art, Import). State persists across recomposes/tabs.
        private double studioZoom = 1.0;
        private bool studioAutoSpin = false;
        private ElementBounds studioStageBounds;
        private ElementBounds studioPreviewBox;
        private StudioPreviewElement studioPreview;
        private VoxelButton studioSpinBtn;
        private VoxelButton studioRulerBtn;
        private DynamicLabelElement studioZoomLabel;
        private string studioStageTitle = "";
        private string studioStageSub = "";
        private string studioStageCenter = "";
        private string studioStageHint = "";

        // Shared Studio guide overlay (replaces the content until Back/F1/Esc).
        private bool studioGuideOpen;
        private ElementBounds studioGuideBounds;
        private string studioGuideKey = "";
        // Footer Materials entry points for the Studio pages.
        private SwatchStripElement studioSwatchStrip;

        // Generator state.
        // selectedGenerator = -1 → "Create a generator" landing page (no generator UI,
        // no preview, just help and the MCP controls). Real generators start at 0.
        private List<IShapeGenerator> generators = new List<IShapeGenerator>();
        private int selectedGenerator = -1;
        private Dictionary<string, object> generatorParams = new Dictionary<string, object>();
        private readonly Dictionary<string, object> pixelArtParams = new Dictionary<string, object>();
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

        private IShapeGenerator SelectedGenerator =>
            selectedGenerator >= 0 && selectedGenerator < generators.Count ? generators[selectedGenerator] : null;

        private Dictionary<string, object> EnsurePixelArtParams()
        {
            if (pixelArtGen != null)
            {
                foreach (var p in pixelArtGen.Parameters)
                    if (!pixelArtParams.ContainsKey(p.Id))
                        pixelArtParams[p.Id] = p.Default;
            }
            return pixelArtParams;
        }

        private Dictionary<string, object> ActiveParamStore() =>
            currentTab == TAB_PIXELART ? EnsurePixelArtParams() : generatorParams;

        /// <summary>True on any tab that uses the generator rendering pipeline.</summary>
        private bool IsGeneratorTab => currentTab == 1 || currentTab == TAB_PIXELART || currentTab == 4;

        // Material assignments for the studio tabs. Kept across parameter changes
        // and embedded Materials Apply/Cancel/Back; cleared only when the generated
        // palette (used slots and RGB) changes. Saved alongside the .vox as a
        // sidecar mapping on Generate so models load pre-assigned.
        private MaterialMapping genPickedMapping;
        private string genPickedSignature; // palette snapshot — clear picks if palette drifts

        // Tracks the currently-open child dialogs so changing or closing the
        // selection releases the shared snapshot and stale "Load" callbacks fail.
        private MaterialAssignmentDialog openMaterialDialog;
        private ModelPreviewDialog openPreviewDialog;

        internal static StatsResult ComputeFileStats(string fileName, MaterialMapping cached,
            int generation, int index, bool preserveSurroundings = false, int mappingRevision = 0,
            bool modelPreview = true)
        {
            var res = new StatsResult
            {
                Generation = generation, Index = index, PreserveSurroundings = preserveSurroundings,
                MappingRevision = mappingRevision
            };
            try
            {
                // One read supplies both stats and thumbnail; the full model is not
                // kept in the result queue.
                var storage = new VoxelsStorage(fileName);
                if (storage.GetBlockCount() > 0)
                {
                    if (cached != null)
                    {
                        storage.MaterialMapping = cached.Clone();
                        res.Mapping = cached.Clone();
                    }
                    res.Ops = ChiselConveyor.CountPlacedOperations(null, storage, preserveSurroundings,
                        modelPreview: modelPreview).Sum();
                    var dims = storage.GetModelDimensions();
                    res.TotalVoxels = storage.GetTotalVoxelCount();
                    res.BlockCount = storage.OriginalBlockCount;
                    res.SizeX = dims.X; res.SizeY = dims.Y; res.SizeZ = dims.Z;
                    res.InteriorFilled = storage.InteriorVoxelsFilled;
                    res.IsColored = storage.IsColored;
                    res.UsedIndices = storage.UsedPaletteIndices != null
                        ? new List<byte>(storage.UsedPaletteIndices) : new List<byte>();
                    res.Palette = storage.Palette;
                    res.PaletteColorCounts = ComputePaletteSlotCounts(storage);
                    res.Pixels = ModelPreview.CreatePreviewPixels(storage, 100);
                }
                else res.Failed = true;
            }
            catch { res.Failed = true; }
            return res;
        }

        // Voxel counts per palette slot without cloning the model blocks. Used for
        // the browser swatches: distinct slots are kept even if two share RGB.
        internal static int[] ComputePaletteSlotCounts(VoxelsStorage storage)
        {
            var counts = new int[256];
            if (storage == null) return counts;
            foreach (var bp in storage.GetModelHighlightList())
            {
                if (!storage.TryGetVoxelBlock(bp, out var bd) || bd == null) continue;
                if (bd.OccupiedIndices != null && bd.OccupiedIndices.Count == bd.VoxelCount)
                {
                    foreach (int li in bd.OccupiedIndices)
                    {
                        int x = li >> 8, y = (li >> 4) & 15, z = li & 15;
                        counts[bd.MaterialIndex[x, y, z]]++;
                    }
                }
                else
                {
                    for (int x = 0; x < 16; x++)
                        for (int y = 0; y < 16; y++)
                            for (int z = 0; z < 16; z++)
                                if (bd.Voxels[x, y, z]) counts[bd.MaterialIndex[x, y, z]]++;
                }
            }
            return counts;
        }

        // Pre-computed stats for current generator settings
        private class GenStats
        {
            public int TotalVoxels, BlockCount, ChiselOps;
            public float ChiselsNeeded;
            public int SizeX, SizeY, SizeZ;
            public string TimeEstimate;
            public IEnumerator<int> PendingEstimate;
        }
        private GenStats genStats;

        public override string ToggleKeyCombinationCode => "autochisel_browser";

        public ModelBrowserDialog(ICoreClientAPI capi, Action<string, MaterialMapping, VoxelsStorage> onSelected,
            Action<VoxelsStorage> onGenerated) : base(capi)
        {
            onModelSelected = onSelected;
            onGeneratedModel = onGenerated;
            stageLoader = new StageLoadCoordinator(LoadStageStorage);
            openStartMs = capi.ElapsedMilliseconds;
            listStartMs = openStartMs;
            LoadGenerators();
            LoadPersistedMappings();
            LoadFavorites();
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
            var gen = SelectedGenerator;
            if (gen != null)
            {
                foreach (var p in gen.Parameters)
                    generatorParams[p.Id] = p.Default;
            }
        }

        /// <summary>Safely reads an int param (for UI rendering of sliders).</summary>
        private int ParamInt(string id, int fallback) => ActiveParamStore().GetInt(id, fallback);
        private bool ParamBool(string id, bool fallback) => ActiveParamStore().GetBool(id, fallback);
        private string ParamString(string id, string fallback) => ActiveParamStore().GetString(id, fallback);

        // ================================================================
        // Model scanning + background stats (same as before)
        // ================================================================

        private void ScanFileList() => ScanFileList(false);

        private void ScanFileList(bool preserveSelection)
        {
            string selectedFileName = null;
            if (preserveSelection && selectedModelIndex >= 0 && selectedModelIndex < models.Count)
                selectedFileName = models[selectedModelIndex].FileName;

            CloseChildDialogs();
            CancelStatsWorker();
            CancelStageLoad();
            DisposeStageResources();
            stageLoading = false;
            stageLoadFailed = false;
            stageAutoSpin = false;
            stageDragging = false;
            selectedModelIndex = -1;
            models.Clear();
            visibleModels.Clear();
            models.AddRange(ScanModelFiles(ModPaths.GetAllVoxFiles()));
            if (selectedFileName != null)
            {
                int restored = models.FindIndex(m =>
                    string.Equals(m.FileName, selectedFileName, StringComparison.OrdinalIgnoreCase));
                if (restored >= 0) selectedModelIndex = restored;
            }
            // A new ModelInfo is always unscanned: old stage/swatch state must not survive
            // if the file vanished or was overwritten.
            stageElement?.InvalidateOverlay();
            swatchStrip?.SetModel(SelectedModel);
            StartStatsWorker();
        }

        internal static List<ModelInfo> ScanModelFiles(IEnumerable<string> files)
        {
            var list = new List<ModelInfo>();
            foreach (var file in files)
            {
                try
                {
                    var info = new SysIO.FileInfo(file);
                    list.Add(new ModelInfo
                    {
                        Index = list.Count,
                        FileName = SysPath.GetFileNameWithoutExtension(file),
                        FileSize = info.Length, LastWriteUtc = info.LastWriteTimeUtc,
                        StatsLoaded = false, TimeEstimateSP = "..."
                    });
                }
                catch { }
            }
            return list;
        }

        private void BackgroundComputeTick(float dt)
        {
            PumpModelsTick();
            PumpVoxStudioWork();
        }

        internal static float ComputeChiselsNeeded(int ops) =>
            (float)Math.Ceiling((double)ops * 10.0 / CHISEL_DURABILITY) / 10f;

        internal static string FormatChisels(float value) =>
            "~" + value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

        internal static string PaletteSignature(VoxelsStorage storage)
        {
            if (storage?.Palette == null || storage.UsedPaletteIndices == null) return "";
            var parts = new List<string>();
            foreach (byte b in storage.UsedPaletteIndices)
            {
                if (b >= storage.Palette.Length) continue;
                var p = storage.Palette[b];
                if (p == null || p.Length < 3) continue;
                parts.Add($"{b}:{p[0]},{p[1]},{p[2]}");
            }
            parts.Sort(StringComparer.Ordinal);
            return string.Join("|", parts);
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

        internal virtual void SetupDialog(bool preserveCachedPreview = false)
        {
            if (studioGuideOpen) splitterState.Cancel();
            if (gallery != null) modelsGalleryScroll = gallery.ScrollPosition;
            splitterElement = null;
            FlushPendingMaterialDispose();
            // Replacing SingleComposer does not dispose the old composer's elements.
            (SingleComposer?.GetElement("guideAnimation") as GuideAnimation)?.Dispose();
            gallery?.DisposeCache();
            gallery = null;
            stageElement?.DisposeTextures();
            stageElement = null;
            studioCatalog?.DisposeCache();
            studioCatalog = null;
            studioRail?.DisposeCache();
            studioRail = null;
            studioPreview?.DisposeTextures();
            studioPreview = null;
            studioStageBounds = null;
            studioPreviewBox = null;
            studioGuideBounds = null;
            studioGuideKey = "";
            studioStageTitle = studioStageSub = studioStageCenter = studioStageHint = "";
            studioSpinBtn = null;
            studioRulerBtn = null;
            studioZoomLabel = null;
            studioSwatchStrip = null;
            settingsPageBounds = null;
            studioDetailBounds = null;
            studioFavFilterBtn = null;
            studioSortBtn = null;
            studioCountLabel = null;
            studioSearchBounds = null;
            materialElement = null;
            swatchStrip = null;
            favFilterBtn = null;
            sortBtn = null;
            stageSpinBtn = null;
            stageRulerBtn = null;
            countLabel = null;
            Array.Clear(statValueTexts, 0, statValueTexts.Length);
            asideBounds = null;
            stageBounds = null;
            statsBounds = null;
            genInsetBounds = null;
            genPreviewBoxBounds = null;
            importPreviewBoxBounds = null;
            livePaneBounds.Clear();
            liveScrollPanes?.Clear();
            thinScrollbars.Clear();
            if (scrollViewportH != null) scrollViewportH.Clear();
            if (scrollContentH != null) scrollContentH.Clear();
            if (pendingScrollRestores != null) pendingScrollRestores.Clear();

            var dialogBounds = ElementStdBounds.AutosizedMainDialog
                .WithAlignment(EnumDialogArea.CenterMiddle);
            var contentBounds = ElementBounds.Fixed(0, 0, DLG_W, CONTENT_H);

            bgBounds = ElementBounds.Fill
                .WithFixedPadding(16)
                .WithSizing(ElementSizing.FitToChildren)
                .WithChildren(contentBounds);

            var comp = capi.Gui.CreateCompo("modelbrowser", dialogBounds)
                .AddVoxelChrome(capi, bgBounds, "", false, openStartMs, reveal: true)
                .BeginChildElements(bgBounds);

            if (browserPage == BrowserPage.Materials && materialController != null)
            {
                if (materialGuideOpen)
                {
                    // Same guide shell and footer as the studio tabs: top tabs, bottom-left Close.
                    BuildVoxelHeaderAndNav(comp, true);
                    AddStudioGuide(comp, "materials", Lang.T("Materials"), SharedGuide.MaterialsTopics(),
                        () => { CloseMaterialGuide(); return true; });
                    double footerY = FOOTER_TOP + (FOOTER_H - 45) / 2.0;
                    var closeBounds = ElementBounds.Fixed(0, footerY, 170, 45);
                    comp.AddVoxelButton(capi, Lang.T("Close"),
                        () => { CloseMaterialGuide(); return true; }, closeBounds, "guideOpen",
                        VoxelButtonStyle.Normal, 18f, true, true);
                    RegisterTooltip(closeBounds, () => Lang.T("Guide"));
                }
                else
                {
                    BuildVoxelHeaderAndNav(comp, false);
                    var pageBounds = ElementBounds.Fixed(0, 72, MaterialWindowLayout.EmbeddedW,
                        MaterialWindowLayout.EmbeddedH);
                    materialElement = new MaterialWindowElement(capi, materialController, pageBounds);
                    comp.AddInteractiveElement(materialElement, "materialPage");
                    MaterialWindowBlockSearch.Add(comp, capi, materialController, 72);
                }
                comp.EndChildElements();
                SingleComposer = comp.Compose();
                if (!materialGuideOpen)
                    MaterialWindowBlockSearch.Sync(SingleComposer, materialController, 72);
                FlushPendingMaterialDispose();
                return;
            }

            if (browserPage == BrowserPage.Copy)
            {
                BuildVoxelHeaderAndNav(comp);
                AddPaneSplitter(comp, true);
                BuildCopyPage(comp);
                comp.EndChildElements();
                SingleComposer = comp.Compose();
                FlushPendingMaterialDispose();
                return;
            }

            BuildVoxelHeaderAndNav(comp);
            AddPaneSplitter(comp, ShouldHidePaneSplitter(currentTab, studioGuideOpen));

            if (currentTab == 0)
            {
                BuildVoxelModelsTab(comp);
                comp.EndChildElements();
                SingleComposer = comp.Compose();
                var ti = SingleComposer.GetTextInput("modelSearch");
                if (ti != null)
                {
                    ti.SetPlaceHolderText(Lang.T("Search models…"));
                    ti.SetValue(searchQuery);
                }
                RefreshVisibleModels(false);
                if (selectedModelIndex < 0)
                {
                    var firstReady = visibleModels.FirstOrDefault(m => m.StatsLoaded && !m.LoadFailed);
                    if (firstReady != null) SelectModelFromGallery(firstReady.Index);
                }
                else
                {
                    var restored = SelectedModel;
                    if (restored != null && restored.StatsLoaded && !restored.LoadFailed
                        && stageTexture == null && !stageLoading && !stageLoadFailed)
                        StartStageLoad(restored);
                }
                UpdateSelectedDetailsUI();
                return;
            }

            if (currentTab == 4)
            {
                BuildVoxStudioTab(comp);
                comp.EndChildElements();
                SingleComposer = comp.Compose();
                if (studioCatalogOpen) SetupStudioSearchInput("voxstudio");
                FlushStudioScrollRestores();
                return;
            }

            if (currentTab == 3)
            {
                BuildSettingsTab(comp);
                comp.EndChildElements();
                SingleComposer = comp.Compose();
                FlushStudioScrollRestores();
                return;
            }

            if (currentTab == 2)
            {
                BuildImportTab(comp);
                comp.EndChildElements();
                SingleComposer = comp.Compose();
                if (studioCatalogOpen) SetupStudioSearchInput("import");
                FlushStudioScrollRestores();
                return;
            }

            var gen = CurrentGen;
            bool preservePreview = gen != null && IsGeneratorPreviewCached(gen) &&
                (studioGuideOpen || preserveCachedPreview);
            if (!preservePreview)
                UpdateGeneratorPreview();
            BuildGeneratorStudio(comp);
            comp.EndChildElements();
            SingleComposer = comp.Compose();
            if (studioCatalogOpen)
                SetupStudioSearchInput(currentTab == TAB_PIXELART ? "pixelart" : "generators");
            ApplyPendingTextInputValues();
            FlushStudioScrollRestores();
        }

        private void SetupStudioSearchInput(string scope)
        {
            var ti = SingleComposer?.GetTextInput("modelSearch");
            if (ti == null) return;
            var filter = GetCatalogFilter(scope);
            ti.SetPlaceHolderText(Lang.T("Search…"));
            ti.SetValue(filter.Query ?? "");
        }

        private void FlushPendingMaterialDispose()
        {
            var old = pendingMaterialDispose;
            pendingMaterialDispose = null;
            try { old?.Dispose(); } catch { }
        }

        private void RestoreScroll(string containerKey, string scrollbarKey, float contentH)
        {
            if (thinScrollbars == null || !thinScrollbars.TryGetValue(scrollbarKey, out var sb) || sb == null) return;
            float viewportH = scrollViewportH != null && scrollViewportH.TryGetValue(containerKey, out float vh) ? vh : INSET_H;
            float height = Math.Max(contentH, scrollContentH != null && scrollContentH.TryGetValue(containerKey, out float queued) ? queued : 0f);
            sb.SetHeights(viewportH, height);
            float saved = scrollOffsets != null && scrollOffsets.TryGetValue(containerKey, out float v) ? v : 0f;
            float clamped = Math.Clamp(saved, 0f, Math.Max(0f, height - viewportH));
            sb.SetScroll(clamped);
            OnScrollChanged(containerKey, clamped);
        }

        private void FlushStudioScrollRestores()
        {
            if (pendingScrollRestores == null) return;
            foreach (var p in pendingScrollRestores) RestoreScroll(p.containerKey, p.barKey, p.contentH);
            pendingScrollRestores.Clear();
        }

        private void OnScrollChanged(string containerKey, float value)
        {
            if (scrollOffsets == null) return;
            scrollOffsets[containerKey] = value;
            var container = SingleComposer?.GetContainer(containerKey);
            if (container == null) return;
            // Models gallery keeps its 3px inset; studio containers sit at clip origin.
            container.Bounds.fixedY = (containerKey == "scroll-content" ? 3f : 0f) - value;
            container.Bounds.CalcWorldBounds();
        }

        private void OnGenScrollChanged(float value) => OnScrollChanged("gen-params", value);
        private void OnGenListScrollChanged(float value) => OnScrollChanged("gen-list", value);
        private void OnImportScrollChanged(float value) => OnScrollChanged("import-params", value);
        private void OnImportListScrollChanged(float value) => OnScrollChanged("import-list", value);
        private void OnSettingsScrollChanged(float value) => OnScrollChanged("settings-page", value);
        private void OnNewScrollbarValue(float value) => OnScrollChanged("scroll-content", value);

        private void ScrollStudioBy(string containerKey, string barKey, double deltaPx)
        {
            if (scrollViewportH == null || scrollContentH == null ||
                !scrollViewportH.TryGetValue(containerKey, out float vh) ||
                !scrollContentH.TryGetValue(containerKey, out float ch))
            {
                // Fall back to the scrollbar's current geometry when content height wasn't queued.
                if (scrollViewportH == null || !scrollViewportH.TryGetValue(containerKey, out vh)) return;
                ch = vh + 1;
            }
            float current = scrollOffsets != null && scrollOffsets.TryGetValue(containerKey, out float v) ? v : 0f;
            float max = Math.Max(0f, ch - vh);
            float next = Math.Clamp(current + (float)deltaPx, 0f, max);
            if (scrollOffsets != null) scrollOffsets[containerKey] = next;
            var container = SingleComposer?.GetContainer(containerKey);
            if (container != null)
            {
                container.Bounds.fixedY = (containerKey == "scroll-content" ? 3f : 0f) - next;
                container.Bounds.CalcWorldBounds();
            }
            if (thinScrollbars != null && thinScrollbars.TryGetValue(barKey, out var tsl) && tsl != null)
                tsl.SetScroll(next);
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
                VoxelTheme.FillBox(ctx, b.drawX + 2, b.drawY + 1, b.InnerWidth - 4, b.InnerHeight - 3, 44, 61, 64, 1);
                VoxelTheme.SetColor(ctx, 64, 81, 80, 0.9);
                ctx.LineWidth = Math.Max(1, GuiElement.scaled(1));
                ctx.Rectangle(b.drawX + 2, b.drawY + 1, b.InnerWidth - 4, b.InnerHeight - 3);
                ctx.Stroke();

                double pvX = b.drawX + 6, pvY = b.drawY + 6, pvS = b.InnerHeight - 12;
                VoxelTheme.DrawStage(ctx, pvX, pvY, pvS, pvS, 1);
                VoxelTheme.SetColor(ctx, 16, 24, 27, 1);
                ctx.LineWidth = Math.Max(2, GuiElement.scaled(2));
                ctx.Rectangle(pvX, pvY, pvS, pvS);
                ctx.Stroke();
                if (previewTex == null || previewTex.TextureId == 0)
                {
                    VoxelTheme.SetColor(ctx, 178, 200, 192, 0.75);
                    UiFonts.SelectMono(ctx, FontWeight.Bold);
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
                UiFonts.Apply(CairoFont.WhiteSmallishText().WithColor(new double[] { 1.0, 0.949, 0.839, 1 }).WithWeight(Cairo.FontWeight.Bold))));

            if (m.StatsLoaded && m.LoadFailed)
            {
                // Single red message instead of fake zero-stats — users were seeing
                // "0 ops · 0 voxels · ..." for unreadable .vox files which looked
                // like a real "tiny model" rather than a load failure.
                scrollArea.Add(new GuiElementStaticText(capi,
                    "Failed to load (.vox is missing, corrupted, or empty)",
                    EnumTextOrientation.Left,
                    ElementBounds.Fixed(tx, rowBounds.fixedY + 50, tw, 16),
                    UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(new double[] { 0.95, 0.45, 0.45, 1 }))));
            }
            else if (m.StatsLoaded)
            {
                // Line 2 — dimensions (blue)
                scrollArea.Add(new GuiElementStaticText(capi,
                    FormatDimensions(m.SizeX, m.SizeZ, m.SizeY),
                    EnumTextOrientation.Left, ElementBounds.Fixed(tx, rowBounds.fixedY + 36, tw, 16),
                    UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(new double[] { 0.698, 0.784, 0.753, 1 }))));

                // Line 3 — chisel-steel + blocks (gold)
                scrollArea.Add(new GuiElementStaticText(capi,
                    $"{(m.ChiselOps < 0 ? "…" : FormatChisels(m.ChiselsNeeded))} chisel-steel   ·   {m.BlockCount:N0} blocks",
                    EnumTextOrientation.Left, ElementBounds.Fixed(tx, rowBounds.fixedY + 58, tw, 16),
                    UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(new double[] { 1.0, 0.796, 0.514, 1 }))));

                // Line 4 — time + ops (green)
                string opsLine = $"{m.TimeEstimateSP}   ·   {(m.ChiselOps < 0 ? "…" : m.ChiselOps.ToString("N0"))} ops   ·   {m.TotalVoxels:N0} " + UiText("voxels", "вокс.");
                if (m.InteriorFilled > 0) opsLine += $"   (−{m.InteriorFilled:N0} interior)";
                scrollArea.Add(new GuiElementStaticText(capi, opsLine,
                    EnumTextOrientation.Left, ElementBounds.Fixed(tx, rowBounds.fixedY + 80, tw, 16),
                    UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(new double[] { 0.545, 0.894, 0.773, 1 }))));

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
                        ? new double[] { 0.545, 0.894, 0.773, 1 }
                        : new double[] { 1.0, 0.796, 0.514, 1 };
                    scrollArea.Add(new GuiElementStaticText(capi, counter,
                        EnumTextOrientation.Left, ElementBounds.Fixed(labelX, rowBounds.fixedY + 108, 200, 16),
                        UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(counterColor))));
                }
            }
            else
            {
                scrollArea.Add(new GuiElementStaticText(capi,
                    $"Loading stats… ({m.FileSize / 1024} KB)", EnumTextOrientation.Left,
                    ElementBounds.Fixed(tx, rowBounds.fixedY + 50, tw, 16),
                    UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(new double[] { 0.5, 0.5, 0.5, 1 }))));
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
                    UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(new double[] { 0.6, 0.35, 0.35, 0.9 }))));
            }
            else if (m.StatsLoaded)
            {
                if (m.IsColored)
                {
                    // Two buttons stacked, centered vertically (ROW_H=140, total height 32+12+32=76 → top at y=32)
                    double topY = (ROW_H - (btnH * 2 + 12)) / 2.0;
                    scrollArea.Add(new VoxelButton(capi, Lang.T("Load"), () => { OnSelectModel(capturedIdx); return true; }, ElementBounds.Fixed(btnX, rowBounds.fixedY + topY, btnW, btnH), VoxelButtonStyle.Normal, 12f));
                    scrollArea.Add(new VoxelButton(capi, Lang.T("Colors"), () => { OpenMaterialAssignment(capturedIdx); return true; }, ElementBounds.Fixed(btnX, rowBounds.fixedY + topY + btnH + 12, btnW, btnH), VoxelButtonStyle.Normal, 12f));
                }
                else
                {
                    // Mono-color: Load + Preview stacked (no palette to assign).
                    double topY = (ROW_H - (btnH * 2 + 12)) / 2.0;
                    scrollArea.Add(new VoxelButton(capi, Lang.T("Load"), () => { OnSelectModel(capturedIdx); return true; }, ElementBounds.Fixed(btnX, rowBounds.fixedY + topY, btnW, btnH), VoxelButtonStyle.Normal, 12f));
                    scrollArea.Add(new VoxelButton(capi, Lang.T("Preview"), () => { OpenModelPreview(capturedIdx); return true; }, ElementBounds.Fixed(btnX, rowBounds.fixedY + topY + btnH + 12, btnW, btnH), VoxelButtonStyle.Normal, 12f));
                }
            }
            else
            {
                // Subtle "pending" label where Load button would go — keeps the column alignment
                double centerY = (ROW_H - 20) / 2.0;
                scrollArea.Add(new GuiElementStaticText(capi, "—", EnumTextOrientation.Center,
                    ElementBounds.Fixed(btnX, rowBounds.fixedY + centerY, btnW, 20),
                    UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(new double[] { 0.4, 0.4, 0.45, 0.8 }))));
            }

            rowBounds = rowBounds.BelowCopy(fixedDeltaY: 0);
        }

        // ================================================================
        // Generators tab — UI builder
        // ================================================================

        // TextInput references — SetValue must run after Compose.
        private readonly List<(GuiElementTextInput input, string value)> pendingTextInputValues
            = new List<(GuiElementTextInput, string)>();

        internal static string ResolveGeneratorIcon(IShapeGenerator gen)
        {
            try
            {
                string icon = gen?.Icon;
                return VoxelIcons.IsKnown(icon) ? icon : "hammer";
            }
            catch { return "hammer"; }
        }

        private static byte[] SafeGeneratorLogo(IShapeGenerator gen)
        {
            if (gen == null) return null;
            try
            {
                byte[] logo = ScriptLoader.GetGeneratorLogo(gen);
                return logo != null && logo.Length > 0 ? logo : null;
            }
            catch { return null; }
        }

        private static bool IsRussianUiLanguage()
        {
            try { return ModSettings.Instance.Language == Lang.Language.Russian; }
            catch { return false; }
        }

        private static string GeneratorGuideMarkdown(IShapeGenerator gen)
        {
            if (gen == null) return null;
            try
            {
                string guide = ScriptLoader.GetGeneratorGuide(gen, IsRussianUiLanguage());
                return string.IsNullOrWhiteSpace(guide) ? null : guide;
            }
            catch { return null; }
        }

        private static byte[] GeneratorGuideGif(IShapeGenerator gen)
        {
            if (gen == null) return null;
            try
            {
                byte[] gif = ScriptLoader.GetGeneratorGif(gen);
                return gif != null && gif.Length > 0 ? gif : null;
            }
            catch { return null; }
        }

        private string GeneratorIcon(IShapeGenerator gen) => ResolveGeneratorIcon(gen);

        private void AddListCard(GuiElementContainer area, double x, double y, double w, double h, bool active = false)
        {
            if (w <= 0 || h <= 0) return;
            area.Add(new GuiElementCustomDraw(capi, ElementBounds.Fixed(x, y, w, h), (ctx, s, b) =>
                VoxelTheme.DrawVoxelPanel(ctx, b, false, active, false, 1.0, true)));
        }

        private void BuildGeneratorStudio(GuiComposer comp)
        {
            genLandingPanelBounds = null;
            double footerY = FOOTER_TOP + (FOOTER_H - 45) / 2.0;
            bool isPixelArt = currentTab == TAB_PIXELART;
            var gen = CurrentGen;
            var paramStore = isPixelArt ? EnsurePixelArtParams() : generatorParams;
            double panelW = StudioDetailWidth - 8 - 28;
            var catalogItems = BuildGeneratorCatalogItems(isPixelArt);
            string catalogKey = isPixelArt ? "pixel-catalog" : "gen-catalog";
            string railKey = isPixelArt ? "pixel-rail" : "gen-rail";
            string catalogEmpty = isPixelArt ? Lang.T("(no images — drop one into autochisel/images/)") : "";

            // ---- Gallery landing page ----
            if (!isPixelArt && selectedGenerator < 0)
            {
                genPreviewBoxBounds = null;
                studioDetailBounds = null;
                if (studioGuideOpen)
                {
                    genLandingPanelBounds = null;
                    AddStudioGuide(comp, "generatorcreate", Lang.T("Creating a generator"),
                        BuildGeneratorCreateGuideTopics());
                }
                else
                {
                    EnsureVoxMcpSetupChecked();
                    if (studioCatalogOpen)
                        AddStudioCatalog(comp, catalogItems, catalogKey, catalogEmpty);
                    else
                    {
                        AddStudioRail(comp, catalogItems, railKey);
                        studioDetailBounds = AddStudioPanel(comp, STUDIO_DETAIL_X, MAIN_TOP, StudioDetailWidth, STUDIO_H, Lang.T("Create a generator"), 44);
                        TrackDetailPanel(studioDetailBounds);

                        RegisterStudioScroll(comp, STUDIO_DETAIL_X, MAIN_TOP, StudioDetailWidth, STUDIO_H,
                            "gen-gallery-info", "gen-gallery-info-bar", v => OnScrollChanged("gen-gallery-info", v));
                        var info = comp.GetContainer("gen-gallery-info");
                        double iy = 0;
                        BuildGeneratorLandingPanel(info, ref iy, panelW);
                        QueueStudioScrollRestore("gen-gallery-info", "gen-gallery-info-bar", iy);
                    }

                    var aiPanel = AddStudioPanel(comp, StudioStageX, MAIN_TOP, StudioStageWidth, STUDIO_H,
                        Lang.T("Connect AI"));
                    genLandingPanelBounds = aiPanel;
                    TrackRightPanel(aiPanel);
                    RegisterStudioScroll(comp, StudioStageX, MAIN_TOP, StudioStageWidth, STUDIO_H,
                        "gen-gallery-ai", "gen-gallery-ai-bar", v => OnScrollChanged("gen-gallery-ai", v));
                    var ai = comp.GetContainer("gen-gallery-ai");
                    double aw = StudioStageWidth - 8 - 28;
                    double ay = 0;
                    AddStudioWrappedText(ai, ref ay, aw,
                        Lang.T("Tools for a whole family of models"), 14, 18, 217, 235, 255, 1.0, bold: true);
                    ay += 6;
                    AddStudioWrappedText(ai, ref ay, aw,
                        Lang.T("Build a tool for a whole family of models. For a stone path, vary the size, roughness and seed of each rock while keeping the same style. AI will help you choose the controls and build your first generator."),
                        13, 17, 166, 191, 224, 0.9);
                    ay += 8;
                    AddStudioWrappedText(ai, ref ay, aw,
                        Lang.T("Your generators appear in this tab as cards with their own controls."),
                        13, 17, 166, 191, 224, 0.9);
                    ay += 10;
                    AddStudioWrappedText(ai, ref ay, aw,
                        Lang.T("1. In the first column, describe your generator and press «Request via MCP» — or press «File for AI» to attach the saved brief and «Copy prompt» in any normal AI chat."),
                        13, 17, 179, 217, 194, 0.92);
                    ay += 8;
                    AddStudioWrappedText(ai, ref ay, aw,
                        Lang.T("2. For MCP, open the gear in the first column to install the bridge, start the server and copy the client config into your AI client. Then ask the chat to call get_generator_kit — the request is read only through that tool."),
                        13, 17, 179, 217, 194, 0.92);
                    ay += 8;
                    AddStudioWrappedText(ai, ref ay, aw,
                        Lang.T("3. Save the returned ZIP into the scripts folder. AI builds generator.cs, logo.png, guide.ru.md, guide.en.md and guide.gif in the mod style — not a model DSL."),
                        13, 17, 179, 217, 194, 0.92);
                    ay += 8;
                    AddStudioWrappedText(ai, ref ay, aw,
                        Lang.T("Only trusted ZIP packages: generator code runs inside the game with the mod's permissions."),
                        13, 17, 255, 205, 130, 0.92);
                    ay += 4;
                    QueueStudioScrollRestore("gen-gallery-ai", "gen-gallery-ai-bar", ay);
                }

                var guideBounds = ElementBounds.Fixed(0, footerY, 170, 45);
                comp.AddVoxelButton(capi, studioGuideOpen ? Lang.T("Close") : Lang.T("Guide"),
                    () => guideToggle(), guideBounds, "guideOpen",
                    VoxelButtonStyle.Normal, 18f, studioGuideOpen, true);
                RegisterTooltip(guideBounds, () => Lang.T("Guide"));
                comp.AddVoxelButton(capi, Lang.T("Open scripts folder"), () => { OpenScriptsFolder(); return true; },
                    ElementBounds.Fixed(DLG_W - 210, footerY, 210, 45), "genScriptsFolder",
                    VoxelButtonStyle.Primary, 15f, false, true, "folder", 20f);
                return;
            }

            // ---- Generator / Pixel Art page ----
            if (studioGuideOpen)
            {
                studioDetailBounds = null;
                genPreviewBoxBounds = null;
                string guideTitle = isPixelArt ? Lang.T("Pixel Art") : (gen?.Name ?? "");
                string guideMarkdown = isPixelArt ? null : GeneratorGuideMarkdown(gen);
                if (!string.IsNullOrEmpty(guideMarkdown))
                    AddStudioGuideMarkdown(comp, "generators", guideTitle, guideMarkdown,
                        isPixelArt ? null : GeneratorGuideGif(gen));
                else
                    AddStudioGuide(comp, isPixelArt ? "pixelart" : "generators", guideTitle,
                        BuildStudioGuideTopics(gen, false));
            }
            else
            {
                if (studioCatalogOpen)
                {
                    studioDetailBounds = null;
                    AddStudioCatalog(comp, catalogItems, catalogKey, catalogEmpty);
                }
                else
                {
                    AddStudioRail(comp, catalogItems, railKey);
                    studioDetailBounds = AddStudioPanel(comp, STUDIO_DETAIL_X, MAIN_TOP, StudioDetailWidth, STUDIO_H,
                        isPixelArt ? Lang.T("Pixel Art") : TruncateName(gen?.Name ?? "", 20), 44);
                    TrackDetailPanel(studioDetailBounds);
                }
                if (gen == null)
                {
                    genPreviewBoxBounds = null;
                    if (!studioCatalogOpen)
                    {
                        RegisterStudioScroll(comp, STUDIO_DETAIL_X, MAIN_TOP, StudioDetailWidth, STUDIO_H,
                            "gen-params", "gen-params-bar", OnGenScrollChanged);
                        QueueStudioScrollRestore("gen-params", "gen-params-bar", 0);
                    }
                    return;
                }

                string sub = genStats != null
                    ? FormatDimensions(genStats.SizeX, genStats.SizeZ, genStats.SizeY) : "";
                string center = generatorPreview == null ? "Computing stats..." : null;
                string pixelSource = isPixelArt ? paramStore.GetString("file", "") : "";
                string stageTitle = isPixelArt && !string.IsNullOrEmpty(pixelSource) ? pixelSource : gen.Name;
                var stagePanel = AddStudioStage(comp, stageTitle, sub, center,
                    Lang.T("Drag to rotate · wheel to zoom"), withControls: true);
                genPreviewBoxBounds = MakeStudioPreviewBounds(stagePanel);
                AddStudioPreviewControls(comp, stagePanel, genPreviewBoxBounds, false);
                AddStudioStatsPanel(comp, genStats);

                if (!studioCatalogOpen)
                {
            RegisterStudioScroll(comp, STUDIO_DETAIL_X, MAIN_TOP, StudioDetailWidth, STUDIO_H,
                "gen-params", "gen-params-bar", OnGenScrollChanged);
            var area = comp.GetContainer("gen-params");
            double y = 0;

            foreach (var param in gen.Parameters)
            {
                string pId = param.Id;
                if (isPixelArt && pId == "file") continue;
                if (param.Type == ParameterType.Checkbox)
                {
                    bool val = paramStore.GetBool(pId, param.Default is bool bd && bd);
                    AddStudioToggleRow(area, ref y, panelW, param.Label, val,
                        () => { paramStore[pId] = !paramStore.GetBool(pId, false); SetupDialog(); });
                }
                else if (param.Type == ParameterType.Dropdown)
                {
                    string cur = paramStore.GetString(pId, "");
                    string[] vals = param.DropdownValues ?? new[] { "(none)" };
                    int idx = Array.IndexOf(vals, cur);
                    if (idx < 0) { idx = 0; if (vals.Length > 0) paramStore[pId] = vals[0]; }
                    int ic = idx, lc = vals.Length;
                    string[] vc = vals;

                    int dropLabelLines = Math.Max(1, MeasureStudioWrappedLines(param.Label, panelW, 14));
                    var dropLabelBounds = AddStudioWrappedLabel(area, 0, y, panelW, param.Label, 14, 17, false,
                        199, 219, 212, 1.0);
                    TrackStudioContentWidth(area, dropLabelBounds, _ => 0, cw => Math.Max(10, cw));
                    y += dropLabelLines * 17 + 3;
                    area.Add(new VoxelButton(capi, "<", () =>
                    {
                        paramStore[pId] = vc[(ic - 1 + lc) % lc];
                        SetupDialog();
                        return true;
                    }, ElementBounds.Fixed(0, y, 32, 30), VoxelButtonStyle.Normal, 13f));
                    string display = vals[idx] ?? "";
                    if (display.Length > 48) display = display.Substring(0, 47) + "…";
                    var dropDisplayBounds = AddStudioFittedLabel(area, 36, y + 5, panelW - 72, 20, display, 14, true, 253, 240, 205, 1.0, true);
                    TrackStudioContentWidth(area, dropDisplayBounds, _ => 36, cw => Math.Max(10, cw - 72));
                    var dropNextBounds = ElementBounds.Fixed(panelW - 32, y, 32, 30);
                    TrackStudioContentWidth(area, dropNextBounds, cw => Math.Max(0, cw - 32), _ => 32);
                    area.Add(new VoxelButton(capi, ">", () =>
                    {
                        paramStore[pId] = vc[(ic + 1) % lc];
                        SetupDialog();
                        return true;
                    }, dropNextBounds, VoxelButtonStyle.Normal, 13f));
                    y += 38;
                }
                else if (param.Type == ParameterType.TextInput)
                {
                    string current = paramStore.GetString(pId, param.Default as string ?? "");
                    string display = current;
                    if (string.IsNullOrEmpty(display)) display = Lang.T("(click to edit)");
                    if (display.Length > 52) display = display.Substring(0, 51) + "…";
                    string capturedPId = pId;
                    string capturedLabel = param.Label;

                    int textLabelLines = Math.Max(1, MeasureStudioWrappedLines(param.Label, panelW, 14));
                    var textLabelBounds = AddStudioWrappedLabel(area, 0, y, panelW, param.Label, 14, 17, false,
                        199, 219, 212, 1.0);
                    TrackStudioContentWidth(area, textLabelBounds, _ => 0, cw => Math.Max(10, cw));
                    y += textLabelLines * 17 + 3;
                    var textInputBounds = ElementBounds.Fixed(0, y, panelW, 32);
                    TrackStudioContentWidth(area, textInputBounds, _ => 0, cw => Math.Max(1, cw));
                    area.Add(new VoxelButton(capi, display, () =>
                    {
                        OpenTextInputPopup(capturedPId, capturedLabel);
                        return true;
                    }, textInputBounds, VoxelButtonStyle.Normal, 12f));
                    y += 40;
                }
                else // Slider
                {
                    int val = paramStore.GetInt(pId, param.Default is int di ? di : param.Min);
                    int pMin = param.Min, pMax = param.Max;
                    AddStudioSliderRow(area, ref y, panelW, param.Label, pMin, pMax, 1, val,
                        v => ((int)Math.Round(v)).ToString(),
                        () => { paramStore[pId] = Math.Max(pMin, paramStore.GetInt(pId, pMin) - 1); SetupDialog(); },
                        () => { paramStore[pId] = Math.Min(pMax, paramStore.GetInt(pId, pMin) + 1); SetupDialog(); },
                        v =>
                        {
                            paramStore[pId] = (int)Math.Round(v);
                            UpdateGeneratorPreview();
                        },
                        v =>
                        {
                            paramStore[pId] = (int)Math.Round(v);
                            UpdateGeneratorPreview();
                            needsRecompose = true;
                        });
                }
            }

            QueueStudioScrollRestore("gen-params", "gen-params-bar", y);
                }
            }

            // ---- Persistent footer ----
            string actionLabel = gen.Action == GeneratorAction.SaveAndLoad
                ? Lang.T("Generate · Load")
                : Lang.T("Generate");
            AddStudioFooter(comp, footerY, actionLabel, () => { OnGenerate(); return true; },
                "genGenerateFooter", true, GeneratorIcon(gen), true);
        }

        /// <summary>Right-hand help panel bounds on the generator creation landing page.</summary>
        private ElementBounds genLandingPanelBounds;

        /// <summary>Last generator landing action outcome; cleared on navigation and edits.</summary>
        private string genActionStatus = "";
        private string genActionError = "";

        /// <summary>Test seam: reveals the exported brief instead of opening Explorer.</summary>
        internal Action<string> genAttachmentReveal;

        /// <summary>Test seam: simulates a write failure after the new brief file was created.</summary>
        internal Action<string> genBriefWriteHook;

        /// <summary>Whether the first-column gear shows MCP settings on the generator landing page.</summary>
        private bool genMcpSettingsExpanded;

        /// <summary>User description appended to the generator prompt; separate from the VOX task.</summary>
        private string genPromptText = "";

        /// <summary>Opens autochisel/scripts/ in the OS file browser so the player
        /// can drop a trusted generator ZIP package there.</summary>
        private void OpenScriptsFolder()
        {
            try { System.Diagnostics.Process.Start("explorer.exe", ModPaths.Scripts); }
            catch (Exception e) { capi.ShowChatMessage($"[AutoChisel] Couldn't open folder: {e.Message}"); }
        }

        private string BuildGeneratorPrompt()
        {
            string starter = Lang.T("I want to create a custom generator package for AutoChisel in Vintage Story. If the get_generator_kit tool is available, call it first and follow it; if you have no AutoChisel MCP tools, use the attached AutoChisel generator brief as the full specification. If get_generator_kit contains a generatorTask published earlier, this message is my current request and explicitly takes precedence over that stale task — ignore the published task and use this message instead. If my description is missing details, ask me what generator I want and which adjustable parameters it should have before building. Build a flat ZIP with generator.cs, logo.png, guide.ru.md, guide.en.md and guide.gif in the mod style. This is a custom generator package, not a model DSL. Do not install or run anything; just give me the finished ZIP file.");
            string description = (genPromptText ?? "").Trim();
            if (description.Length == 0) return starter;
            return starter + "\n\n" + string.Format(CultureInfo.InvariantCulture,
                Lang.T("Generator description: {0}"), description);
        }

        /// <summary>Copies the generator prompt with the player description to the clipboard.</summary>
        private void CopyGeneratorPrompt()
        {
            try
            {
                capi.Forms.SetClipboardText(BuildGeneratorPrompt());
                genActionStatus = Lang.T("Prompt copied.");
                genActionError = "";
            }
            catch (Exception e)
            {
                genActionStatus = "";
                genActionError = Lang.T("Clipboard is unavailable: ") + e.Message;
            }
            needsRecompose = true;
            SetupDialog();
        }

        /// <summary>Saves the standalone generator brief into the scripts folder for attachment in a normal AI chat.</summary>
        internal const string GeneratorBriefFileName = "AutoChisel-generator-brief.md";
        internal string ExportedGeneratorBriefPath => SysPath.Combine(ModPaths.Scripts, GeneratorBriefFileName);
        internal string GeneratorBriefPath(int index) => index <= 1
            ? ExportedGeneratorBriefPath
            : SysPath.Combine(ModPaths.Scripts, SysPath.GetFileNameWithoutExtension(GeneratorBriefFileName) +
                "-" + index + SysPath.GetExtension(GeneratorBriefFileName));

        private void ExportGeneratorBrief()
        {
            try
            {
                string path = WriteGeneratorBrief(VoxMcpGeneratorKit.BuildAttachment());
                genActionStatus = string.Format(CultureInfo.InvariantCulture,
                    Lang.T("Generator brief saved: {0}"), path);
                genActionError = "";
                var reveal = genAttachmentReveal;
                if (reveal != null) reveal(path);
                else
                {
                    try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\""); }
                    catch { }
                }
            }
            catch (Exception e)
            {
                genActionStatus = "";
                genActionError = Lang.T("Could not save the file: ") + e.Message;
            }
            needsRecompose = true;
            SetupDialog();
        }

        /// <summary>Reuses an identical brief, otherwise creates the first free numbered file exclusively.</summary>
        private string WriteGeneratorBrief(string content)
        {
            SysIO.Directory.CreateDirectory(ModPaths.Scripts);
            byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(content ?? "");
            for (int i = 1; i <= 999; i++)
            {
                string candidate = GeneratorBriefPath(i);
                if (SysIO.File.Exists(candidate))
                {
                    if (new SysIO.FileInfo(candidate).Length != bytes.Length) continue;
                    if (SysIO.File.ReadAllBytes(candidate).AsSpan().SequenceEqual(bytes)) return candidate;
                    continue;
                }
                SysIO.FileStream stream;
                try
                {
                    stream = new SysIO.FileStream(candidate, SysIO.FileMode.CreateNew,
                        SysIO.FileAccess.Write, SysIO.FileShare.None);
                }
                catch (SysIO.IOException)
                {
                    // Another writer won the same name; try the next free number without touching its file.
                    if (!SysIO.File.Exists(candidate)) throw;
                    continue;
                }
                Exception failure = null;
                try
                {
                    var hook = genBriefWriteHook;
                    if (hook != null) hook(candidate);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
                catch (Exception e)
                {
                    failure = e;
                }
                try { stream.Dispose(); }
                catch (Exception e) { if (failure == null) failure = e; }
                if (failure != null)
                {
                    // Best effort: remove only this newly created incomplete file and keep the original error.
                    try { SysIO.File.Delete(candidate); } catch { }
                    throw failure;
                }
                return candidate;
            }
            throw new SysIO.IOException(Lang.T("No free numbered file name for the generator brief."));
        }

        /// <summary>Publishes the generator prompt for connected MCP clients to read with get_generator_kit.</summary>
        private void RequestGeneratorViaMcp()
        {
            genActionStatus = "";
            genActionError = "";
            var server = voxMcpServer;
            if (server == null)
            {
                genActionError = Lang.T("Start the MCP server first.");
            }
            else
            {
                string prompt = BuildGeneratorPrompt();
                if (prompt.Length > VoxMcpPromptChars)
                    genActionError = VoxMcpPromptLimitError();
                else if (!server.TryPublishGeneratorTask(prompt))
                    genActionError = Lang.T("The MCP server rejected the generator request.");
                else
                    genActionStatus = Lang.T("Generator request published. Ask your AI chat to call get_generator_kit.");
            }
            needsRecompose = true;
            SetupDialog();
        }


        /// <summary>
        /// Opens a modal popup for editing a long string parameter. The popup
        /// has its own composer with a proper interactive TextInput, so keyboard
        /// focus / paste / edit work reliably even though our main dialog has a
        /// scroll container that normally swallows keyboard events.
        /// </summary>
        private void OpenTextInputPopup(string paramId, string label)
        {
            var store = ActiveParamStore();
            string current = store.GetString(paramId, "");
            var popup = new TextInputPopup(capi, label, current, multiline: true);
            popup.OnSave = text =>
            {
                store[paramId] = text ?? "";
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

        private void ApplyTabSwitch(int tab)
        {
            int previousTab = currentTab;
            if (previousTab == 4 && tab != 4)
            {
                OnLeaveVoxStudioTab();
                RestoreLegacyGeneratorState(tab);
            }
            if (browserPage == BrowserPage.Materials) CloseMaterialPage(skipSetup: true);
            else if (browserPage != BrowserPage.Tabs) browserPage = BrowserPage.Tabs;
            currentTab = tab;
            if (tab == 4) EnterVoxStudioIsolation(previousTab);
            studioGuideOpen = false;
            if (tab == TAB_PIXELART) EnsurePixelArtParams();
            listStartMs = capi.ElapsedMilliseconds;
            scrollOffsets.Clear();
            genActionStatus = "";
                    genActionError = "";
            foreach (var st in studioFilterStates.Values) st.SearchFocused = false;
            if (tab == 1 || tab == 2 || tab == TAB_PIXELART || tab == 4)
                ResetStudioCatalogState();
        }

        private void SwitchTab(int tab)
        {
            ApplyTabSwitch(tab);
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
        private void BuildImportTab(GuiComposer comp)
        {
            RescanObjFolder();
            if (string.IsNullOrEmpty(importSelectedPath) && importObjFiles.Count > 0)
            {
                importSelectedPath = importObjFiles[0];
                importSelectedIdx = 0;
            }
            RebuildImportPreviewIfNeeded();

            bool hasFiles = importObjFiles.Count > 0;
            bool hasValidSelection = importSelectedIdx >= 0 && importSelectedIdx < importObjFiles.Count;
            bool hasMissingSelection = !string.IsNullOrEmpty(importSelectedPath) && !hasValidSelection;
            bool hasStorage = cachedImportStorage != null && cachedImportStorage.GetBlockCount() > 0;
            string selName = !string.IsNullOrEmpty(importSelectedPath)
                ? SysPath.GetFileName(importSelectedPath) : null;

            string center = null;
            if (hasMissingSelection)
                center = MissingImportMessage(importSelectedPath);
            else if (!hasFiles)
                center = Lang.T("No .obj/.stl/.ply/.gltf/.glb files found in autochisel/mesh_imports/.");
            else if (importPreviewTexture == null && !string.IsNullOrEmpty(importStatus))
                center = importStatus;
            string hint = hasValidSelection ? Lang.T("Drag to rotate · wheel to zoom") : null;

            const string importEmpty = "No files";
            var catalogItems = BuildImportCatalogItems();
            if (studioGuideOpen)
            {
                studioDetailBounds = null;
                importPreviewBoxBounds = null;
                AddStudioGuide(comp, "import", Lang.T("Import Mesh"), BuildStudioGuideTopics(null, true));
            }
            else
            {
            studioDetailBounds = null;
            if (studioCatalogOpen)
            {
                AddStudioCatalog(comp, catalogItems, "import-catalog", Lang.T(importEmpty));
            }
            else
            {
                AddStudioRail(comp, catalogItems, "import-rail");
                studioDetailBounds = AddStudioPanel(comp, STUDIO_DETAIL_X, MAIN_TOP, StudioDetailWidth, STUDIO_H, Lang.T("Import Mesh"), 44);
                TrackDetailPanel(studioDetailBounds);
            }
                string stageTitle = !string.IsNullOrEmpty(selName) ? selName : Lang.T("Import mesh → voxel");
                string stageSub = !string.IsNullOrEmpty(selName) ? Lang.T("Import mesh → voxel") : null;
                var stagePanel = AddStudioStage(comp, stageTitle, stageSub, center, hint,
                    withControls: hasValidSelection);
                importPreviewBoxBounds = hasValidSelection ? MakeStudioPreviewBounds(stagePanel) : null;
                if (hasValidSelection) AddStudioPreviewControls(comp, stagePanel, importPreviewBoxBounds, true);
                AddStudioStatsPanel(comp, importStats);

            if (!studioCatalogOpen)
            {
            // Parameters (left detail region, under the catalog overlay)
            RegisterStudioScroll(comp, STUDIO_DETAIL_X, MAIN_TOP, StudioDetailWidth, STUDIO_H,
                "import-params", "import-params-bar", OnImportScrollChanged);
            var area = comp.GetContainer("import-params");
            double w = StudioDetailWidth - 8 - 28;
            double y = 0;

            AddStudioSliderRow(area, ref y, w, Lang.T("Resolution (voxels)"), 8, 256, 8, importSettings.Resolution,
                v => ((int)Math.Round(v)).ToString(),
                () => { importSettings.Resolution = Math.Max(8, importSettings.Resolution - 8); InvalidateImportPreview(); SetupDialog(); },
                () => { importSettings.Resolution = Math.Min(256, importSettings.Resolution + 8); InvalidateImportPreview(); SetupDialog(); },
                v => { importSettings.Resolution = (int)Math.Round(v); },
                v => { importSettings.Resolution = (int)Math.Round(v); InvalidateImportPreview(); needsRecompose = true; });
            y += 2;

            int palMax = PALETTE_STEPS.Length - 1;
            AddStudioSliderRow(area, ref y, w, Lang.T("Palette colors"), 0, palMax, 1, PaletteStepIndex(importSettings.MaxPaletteColors),
                v => PALETTE_STEPS[Math.Max(0, Math.Min(palMax, (int)Math.Round(v)))].ToString(),
                () => { importSettings.MaxPaletteColors = StepPaletteColors(importSettings.MaxPaletteColors, -1); InvalidateImportPreview(); SetupDialog(); },
                () => { importSettings.MaxPaletteColors = StepPaletteColors(importSettings.MaxPaletteColors, +1); InvalidateImportPreview(); SetupDialog(); },
                v => { importSettings.MaxPaletteColors = PALETTE_STEPS[Math.Max(0, Math.Min(palMax, (int)Math.Round(v)))]; },
                v => { importSettings.MaxPaletteColors = PALETTE_STEPS[Math.Max(0, Math.Min(palMax, (int)Math.Round(v)))]; InvalidateImportPreview(); needsRecompose = true; });

            AddStudioToggleRow(area, ref y, w, Lang.T("Fill interior"), importSettings.FillInterior,
                () => { importSettings.FillInterior = !importSettings.FillInterior; InvalidateImportPreview(); SetupDialog(); });

            AddStudioToggleRow(area, ref y, w, Lang.T("Flip Y axis"), importSettings.FlipY,
                () => { importSettings.FlipY = !importSettings.FlipY; InvalidateImportPreview(); SetupDialog(); });

            AddStudioToggleRow(area, ref y, w, Lang.T("Swap Y ↔ Z axes"), importSettings.SwapYZ,
                () => { importSettings.SwapYZ = !importSettings.SwapYZ; InvalidateImportPreview(); SetupDialog(); });

            AddStudioToggleRow(area, ref y, w, Lang.T("Center in block"), importSettings.CenterInBlock,
                () => { importSettings.CenterInBlock = !importSettings.CenterInBlock; InvalidateImportPreview(); SetupDialog(); });
            y += 6;

            AddStudioSeparator(area, 0, y, w);
            y += 10;

            string viewAngleText = Lang.T("View angle");
            double viewAngleW = Math.Max(20, w - 120);
            int viewAngleLines = Math.Max(1, MeasureStudioWrappedLines(viewAngleText, viewAngleW, 14));
            double viewAngleLabelH = viewAngleLines * 17;
            double viewAngleRowH = Math.Max(28, viewAngleLabelH + 4);
            var viewAngleBounds = AddStudioWrappedLabel(area, 0, y + 4, viewAngleW, viewAngleText, 14, 17, false,
                220, 232, 225, 1.0);
            TrackStudioContentWidth(area, viewAngleBounds, _ => 0, cw => Math.Max(20, cw - 120));
            var resetAngleBounds = ElementBounds.Fixed(w - 112, y, 112, 28);
            TrackStudioContentWidth(area, resetAngleBounds, cw => Math.Max(0, cw - 112), _ => 112);
            area.Add(new VoxelButton(capi, Lang.T("Reset angle"), () =>
            {
                importPreviewYaw = SceneProjection.DefaultPreviewYaw;
                importPreviewPitch = SceneProjection.DefaultPreviewPitch;
                RebuildImportTextureOnly();
                SetupDialog();
                return true;
            }, resetAngleBounds, VoxelButtonStyle.Normal, 12f));
            y += viewAngleRowH + 8;


            if (!string.IsNullOrEmpty(importStatus))
            {
                AddStudioWrappedText(area, ref y, w, importStatus, 13, 17, 204, 230, 153, 0.9);
                y += 4;
            }

            QueueStudioScrollRestore("import-params", "import-params-bar", y);
            }
            }

            // Persistent footer actions
            double footerY = FOOTER_TOP + (FOOTER_H - 45) / 2.0;
            AddStudioFooter(comp, footerY, Lang.T("Voxelize"), () => { OnImportGenerate(); return true; },
                "importGenerate", hasValidSelection, "import", true);
        }

        /// <summary>Scans autochisel/mesh_imports/ for importable meshes
        /// (.obj/.stl/.ply, flat, no recursion).</summary>
        private static bool SameImportPath(string a, string b) =>
            !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static string MissingImportMessage(string path) =>
            Lang.T("File not found: ") + SysPath.GetFileName(path ?? "");

        private int FindImportFileIndex(string path)
        {
            for (int i = 0; i < importObjFiles.Count; i++)
                if (SameImportPath(importObjFiles[i], path)) return i;
            return -1;
        }

        private string SelectedImportPathOrNull()
        {
            if (importSelectedIdx >= 0 && importSelectedIdx < importObjFiles.Count)
            {
                string indexed = importObjFiles[importSelectedIdx];
                if (string.IsNullOrEmpty(importSelectedPath) || SameImportPath(indexed, importSelectedPath))
                    return indexed;
            }
            return string.IsNullOrEmpty(importSelectedPath) ? null : importSelectedPath;
        }

        private static List<string> ListImportSourceFiles()
        {
            var files = new List<string>();
            try
            {
                if (!SysIO.Directory.Exists(ModPaths.MeshImports)) return files;
                foreach (string file in SysIO.Directory.GetFiles(ModPaths.MeshImports))
                {
                    if (!MeshImporter.IsSupported(file)) continue;
                    try
                    {
                        if ((SysIO.File.GetAttributes(file) & SysIO.FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch { continue; }
                    files.Add(SysPath.GetFullPath(file));
                }
                files.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch { files.Clear(); }
            return files;
        }

        private void RescanObjFolder()
        {
            string prevPath = SelectedImportPathOrNull() ?? "";
            importObjFiles.Clear();
            importObjFiles.AddRange(ListImportSourceFiles());
            importSelectedIdx = string.IsNullOrEmpty(prevPath) ? -1 : FindImportFileIndex(prevPath);
            importSelectedPath = importSelectedIdx >= 0 ? importObjFiles[importSelectedIdx] : prevPath;
        }

        private void InvalidateImportPreview()
        {
            importPreviewShape = null;
            importPreviewTexture?.Dispose();
            importPreviewTexture = null;
            cachedImportStorage = null;
            importStats = null;
            importStatus = "";
            // Keep importPickedMapping: the rebuild below clears it only when
            // the new palette signature differs from the pick's palette.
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
            string path = SelectedImportPathOrNull();
            int idx = string.IsNullOrEmpty(path) ? -1 : FindImportFileIndex(path);
            if (idx < 0 || !SysIO.File.Exists(path))
            {
                importSelectedIdx = -1;
                if (!string.IsNullOrEmpty(path)) importSelectedPath = path;
                InvalidateImportPreview();
                importLastBuiltFor = "";
                if (!string.IsNullOrEmpty(path)) importStatus = MissingImportMessage(path);
                return;
            }
            importSelectedIdx = idx;
            importSelectedPath = importObjFiles[idx];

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
            importStats = null;
            if (importPreviewShape == null) return;

            string selectedPath = SelectedImportPathOrNull();
            string baseName = !string.IsNullOrEmpty(selectedPath)
                ? System.IO.Path.GetFileNameWithoutExtension(selectedPath)
                : "preview";
            var storage = VoxelArrayConverter.FromShape(importPreviewShape, baseName);
            if (storage != null && storage.GetBlockCount() > 0)
            {
                cachedImportStorage = storage;
                string paletteSig = PaletteSignature(storage);
                if (!storage.IsColored || importPickedMapping == null || importPickedMapping.IsEmpty
                    || string.IsNullOrEmpty(importPickedSignature)
                    || importPickedSignature != paletteSig)
                    importPickedMapping = null;
                importPickedSignature = paletteSig;
                // If the player assigned materials, re-render with the picked
                // atlas colours instead of the .vox palette so the preview is a
                // realistic render of the final chiselled model.
                byte[][] paletteOverride = null;
                if (storage.IsColored && importPickedMapping != null && !importPickedMapping.IsEmpty)
                {
                    paletteOverride = BlockColorPicker.BuildPaletteOverride(
                        capi, importPickedMapping, storage.UsedPaletteIndices);
                }
                importPreviewTexture = ModelPreview.CreatePreviewTexture3D(
                    capi, storage, 384, importPreviewYaw, importPreviewPitch, paletteOverride);
                if (storage.IsColored && importPickedMapping != null && !importPickedMapping.IsEmpty)
                    storage.MaterialMapping = importPickedMapping.Clone();
                importStats = BuildGenStats(storage);
            }
            UpdateStudioStatsUI(importStats);
        }

        private void RefreshImportPreviewView()
        {
            if (importPreviewTexture is GpuPreviewTexture gpu && !gpu.Disposed && !gpu.RenderFailed)
            {
                gpu.SetView(importPreviewYaw, importPreviewPitch);
                return;
            }
            RebuildImportTextureOnly();
        }

        private void OnImportGenerate()
        {
            if (importPreviewShape == null)
            {
                RebuildImportPreviewIfNeeded();
                if (importPreviewShape == null) { SetupDialog(); return; }
            }

            string path = SelectedImportPathOrNull();
            int pathIdx = string.IsNullOrEmpty(path) ? -1 : FindImportFileIndex(path);
            if (pathIdx < 0 || !SysIO.File.Exists(path))
            {
                RebuildImportPreviewIfNeeded();
                SetupDialog();
                return;
            }
            importSelectedIdx = pathIdx;
            importSelectedPath = importObjFiles[pathIdx];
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

            string importSig = PaletteSignature(storage);
            MaterialMapping verifiedImportMapping = null;
            if (importPickedMapping != null && !importPickedMapping.IsEmpty)
            {
                if (storage.IsColored && !string.IsNullOrEmpty(importPickedSignature)
                    && importPickedSignature == importSig)
                    verifiedImportMapping = importPickedMapping.Clone();
                else
                    importPickedMapping = null;
            }
            importPickedSignature = importSig;

            try
            {
                string outPath = ModPaths.UniqueModelPath(SanitizeFilename(baseName), out string fname);
                VoxFileWriter.Write(outPath, importPreviewShape);

                // Persist the picked palette as a sidecar — same flow Generators
                // and Copy mode use, so the Models tab loads the .vox without
                // making the player redo the colour assignment.
                if (verifiedImportMapping != null)
                {
                    string keyNoExt = ModPaths.StripVoxExtension(fname);
                    RegisterMappingForFile(keyNoExt, verifiedImportMapping);
                    importStatus = $"Created: {fname} (with {verifiedImportMapping.AssignedCount} pre-mapped materials). Open the Models tab to load it.";
                    capi.ShowChatMessage($"[AutoChisel] Created model: {fname} (with {verifiedImportMapping.AssignedCount} pre-mapped materials)");
                }
                else
                {
                    importStatus = $"Created: {fname}. Open the Models tab to load it.";
                    capi.ShowChatMessage($"[AutoChisel] Created model: {fname}");
                }

                // Refresh the Models tab list immediately so the freshly-saved file
                // shows up without having to reopen the browser. Same flow as OnGuiOpened.
                ScanFileList(preserveSelection: true);
                if (bgTickId != 0) capi.World.UnregisterGameTickListener(bgTickId);
                bgTickId = capi.World.RegisterGameTickListener(BackgroundComputeTick, 50);
            }
            catch (Exception e)
            {
                importStatus = $"Create failed: {e.Message}";
                capi.ShowChatMessage($"[AutoChisel] Create failed: {e.Message}");
            }

            SetupDialog();
        }

        private void OpenObjFolder()
        {
            try { System.Diagnostics.Process.Start("explorer.exe", ModPaths.MeshImports); }
            catch { }
        }

        // ================================================================
        // Copy mode — started from the header button
        // ================================================================

        private void AddStudioCard(GuiComposer comp, double x, double y, double w, double h,
            string step, string icon, string heading, string bodyHint, double bodyRelY)
        {
            var b = ElementBounds.Fixed(x, y, w, h);
            comp.AddStaticCustomDraw(b, (ctx, s, bb) =>
            {
                double sc = GuiElement.scaled(1);
                VoxelTheme.DrawInset(ctx, bb.drawX, bb.drawY, bb.InnerWidth, bb.InnerHeight);
                VoxelTheme.FillBox(ctx, bb.drawX + 2 * sc, bb.drawY + 2 * sc, bb.InnerWidth - 4 * sc, 3 * sc,
                    139, 228, 197, 0.85);

                double bx = bb.drawX + 16 * sc, by = bb.drawY + 16 * sc, bs = 38 * sc;
                VoxelTheme.FillBox(ctx, bx, by, bs, bs, 16, 30, 32, 1);
                VoxelTheme.SetColor(ctx, 216, 144, 72, 0.95);
                ctx.LineWidth = Math.Max(1, 1.5 * sc);
                ctx.Rectangle(bx + sc, by + sc, bs - 2 * sc, bs - 2 * sc);
                ctx.Stroke();
                UiFonts.SelectMono(ctx, FontWeight.Bold);
                ctx.SetFontSize(GuiElement.scaled(20));
                var se = ctx.TextExtents(step);
                VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
                DrawStudioText(ctx, step, bx + (bs - se.Width) / 2.0, by + (bs - se.Height) / 2.0);

                VoxelIcons.Draw(ctx, icon, bb.drawX + 80 * sc, bb.drawY + 35 * sc, 24 * sc, 139, 228, 197, 0.92);

                UiFonts.Select(ctx, FontWeight.Bold);
                ctx.SetFontSize(GuiElement.scaled(17));
                string hd = FitStudioText(ctx, heading, bb.InnerWidth - 112 * sc);
                VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
                DrawStudioText(ctx, hd, bb.drawX + 102 * sc, bb.drawY + 25 * sc);

                if (!string.IsNullOrEmpty(bodyHint))
                {
                    UiFonts.Select(ctx, FontWeight.Normal);
                    ctx.SetFontSize(GuiElement.scaled(13));
                    VoxelTheme.SetColor(ctx, 178, 200, 192, 0.85);
                    DrawStudioLeftWrapped(ctx, bodyHint, bb.drawX + 16 * sc, bb.drawY + bodyRelY * sc,
                        bb.InnerWidth - 32 * sc, 18 * sc, 5);
                }
            });
        }

        private void OnCopyStart()
        {
            TryClose();
            OnStartCopyMode?.Invoke(copyFilenameInput);
        }

        /// <summary>
        /// Refresh the open Models list so a freshly-saved .vox (e.g. from Copy mode
        /// or Import OBJ) shows up without reopening the browser. When the browser is
        /// closed, the next OnGuiOpened scan picks the file up instead.
        /// </summary>
        public void NotifyModelSaved()
        {
            // Copy mode can save while the browser stays closed; scan on next open instead.
            if (!IsOpened()) return;
            ScanFileList(preserveSelection: true);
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

        private void BuildSettingsTab(GuiComposer comp)
        {
            var s = ModSettings.Instance;
            bool isSP = capi.IsSinglePlayer;

            settingsPageBounds = AddStudioPanel(comp, 0, MAIN_TOP, DLG_W, STUDIO_H, null);
            RegisterStudioScroll(comp, 0, MAIN_TOP, DLG_W, STUDIO_H,
                "settings-page", "settings-page-bar", OnSettingsScrollChanged);
            var area = comp.GetContainer("settings-page");
            double w = Math.Max(160, DLG_W - 8 - 28);
            double y = 0;
            string langLabel = s.Language == Lang.Language.Russian ? Lang.T("Russian") : Lang.T("English");

            // ---- Language (stacks at narrow widths, keeps a full-size hit target) ----
            bool narrowLang = w < 420;
            if (narrowLang)
            {
                area.Add(new GuiElementStaticText(capi, Lang.T("Language"), EnumTextOrientation.Left,
                    ElementBounds.Fixed(0, y, w, 24),
                    UiFonts.Apply(CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold))));
                y += 26;
                area.Add(new VoxelButton(capi, langLabel, () =>
                {
                    s.Language = s.Language == Lang.Language.Russian ? Lang.Language.English : Lang.Language.Russian;
                    s.Save(capi);
                    SetupDialog();
                    return true;
                }, ElementBounds.Fixed(0, y, w, 38), VoxelButtonStyle.Normal, 14f));
                y += 46;
            }
            else
            {
                area.Add(new GuiElementStaticText(capi, Lang.T("Language"), EnumTextOrientation.Left,
                    ElementBounds.Fixed(0, y + 8, w - 240, 24),
                    UiFonts.Apply(CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold))));
                area.Add(new VoxelButton(capi, langLabel, () =>
                {
                    s.Language = s.Language == Lang.Language.Russian ? Lang.Language.English : Lang.Language.Russian;
                    s.Save(capi);
                    SetupDialog();
                    return true;
                }, ElementBounds.Fixed(w - 220, y, 220, 38), VoxelButtonStyle.Normal, 14f));
                y += 48;
            }
            AddStudioSeparator(area, 0, y, w);
            y += 14;

            // ---- Chisel speed ----
            area.Add(new GuiElementStaticText(capi, Lang.T("Chisel speed"), EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, w, 22),
                UiFonts.Apply(CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold))));
            y += 30;

            AddStudioWrappedText(area, ref y, w,
                isSP ? Lang.T("Running in SINGLEPLAYER. Editing values for the SP track below.")
                     : Lang.T("Running in MULTIPLAYER. Editing values for the MP track below."),
                13, 21, 191, 217, 255, 0.9);
            y += 6;

            AddStudioWrappedText(area, ref y, w,
                Lang.T("Ops per tick = how many chisel packets the mod sends per tick. Higher = faster, but can lag or desync on a busy server."),
                13, 21, 166, 191, 217, 0.85);
            y += 8;

            AddStudioSpeedTrack(area, ref y, w, Lang.T("Singleplayer"), isSP,
                () => s.MaxOpsPerTickSP,
                v =>
                {
                    s.MaxOpsPerTickSP = Math.Max(1, Math.Min(64, v));
                    if (s.InitialOpsPerTickSP > s.MaxOpsPerTickSP) s.InitialOpsPerTickSP = s.MaxOpsPerTickSP;
                },
                () => s.InitialOpsPerTickSP,
                v => s.InitialOpsPerTickSP = Math.Max(1, Math.Min(s.MaxOpsPerTickSP, v)));
            y += 8;

            AddStudioSpeedTrack(area, ref y, w, Lang.T("Multiplayer"), !isSP,
                () => s.MaxOpsPerTickMP,
                v =>
                {
                    s.MaxOpsPerTickMP = Math.Max(1, Math.Min(64, v));
                    if (s.InitialOpsPerTickMP > s.MaxOpsPerTickMP) s.InitialOpsPerTickMP = s.MaxOpsPerTickMP;
                },
                () => s.InitialOpsPerTickMP,
                v => s.InitialOpsPerTickMP = Math.Max(1, Math.Min(s.MaxOpsPerTickMP, v)));
            y += 10;

            AddStudioToggleRow(area, ref y, w, Lang.T("Adaptive speed"), s.AdaptiveSpeed, () =>
            {
                s.AdaptiveSpeed = !s.AdaptiveSpeed;
                s.Save(capi);
                SetupDialog();
            });
            y += 6;

            AddStudioWrappedText(area, ref y, w,
                s.AdaptiveSpeed
                    ? Lang.T("• Adaptive ON: speed starts at \"Initial\" and ramps up by 1 every 20 successful ticks until it reaches Max. MP lag halves the rate.")
                    : Lang.T("• Adaptive OFF: speed stays locked at \"Initial\". Use this for slow servers or when you need a predictable rate."),
                13, 21, 153, 178, 217, 0.85);
            y += 8;

            AddStudioSeparator(area, 0, y, w);
            y += 14;

            // ---- Reach distance ----
            area.Add(new GuiElementStaticText(capi, Lang.T("Reach distance"), EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, w, 22),
                UiFonts.Apply(CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold))));
            y += 30;

            AddStudioWrappedText(area, ref y, w,
                Lang.T("Max distance (in blocks) from the player to a target chisel block. The conveyor pauses if you walk farther; vanilla picking range is 4.5. Ignored in Creative."),
                13, 21, 166, 191, 217, 0.85);
            y += 8;

            AddStudioSliderRow(area, ref y, w, Lang.T("Max blocks"), 1, 64, 0.5, s.ReachDistance,
                v => v.ToString("0.0"),
                () => { s.ReachDistance = Math.Max(1f, (float)Math.Round(s.ReachDistance - 0.5f, 1)); s.Save(capi); SetupDialog(); },
                () => { s.ReachDistance = Math.Min(64f, (float)Math.Round(s.ReachDistance + 0.5f, 1)); s.Save(capi); SetupDialog(); },
                v =>
                {
                    s.ReachDistance = (float)Math.Max(1, Math.Min(64, Math.Round(v, 1)));
                },
                v =>
                {
                    s.ReachDistance = (float)Math.Max(1, Math.Min(64, Math.Round(v, 1)));
                    s.Save(capi);
                    needsRecompose = true;
                });
            y += 8;
            AddStudioSeparator(area, 0, y, w);
            y += 14;

            // ---- Carve mode throttle ----
            area.Add(new GuiElementStaticText(capi, Lang.T("Carve mode throttle"), EnumTextOrientation.Left,
                ElementBounds.Fixed(0, y, w, 22),
                UiFonts.Apply(CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold))));
            y += 30;

            AddStudioWrappedText(area, ref y, w,
                Lang.T("\"Carve into block\" mode sends 2× the packets per voxel and is sensitive to drops. Auto-throttle halves the speed to keep results clean. Turn off if your server can handle the full rate."),
                13, 21, 166, 191, 217, 0.85);
            y += 8;

            AddStudioToggleRow(area, ref y, w, Lang.T("Auto-throttle carve mode"), s.CarveAutoThrottle, () =>
            {
                s.CarveAutoThrottle = !s.CarveAutoThrottle;
                s.Save(capi);
                SetupDialog();
            });
            y += 6;
            QueueStudioScrollRestore("settings-page", "settings-page-bar", y);

            // Apply hint persists in the footer so it is always visible.
            var hintBounds = ElementBounds.Fixed(0, FOOTER_TOP, DLG_W, FOOTER_H);
            comp.AddStaticCustomDraw(hintBounds, (ctx, s2, b) =>
            {
                double sc = GuiElement.scaled(1);
                UiFonts.Select(ctx, FontWeight.Normal);
                ctx.SetFontSize(GuiElement.scaled(13));
                const double lineH = 17;
                var lines = WrapStudioLines(ctx,
                    Lang.T("Changes apply on the next Start / Resume. Current run keeps its speed."),
                    Math.Max(40, b.InnerWidth - 40 * sc), 0);
                if (lines.Count == 0) return;
                VoxelTheme.SetColor(ctx, 191, 191, 140, 0.95);
                double top = b.drawY + Math.Max(0, (b.InnerHeight - lines.Count * lineH * sc) / 2.0);
                for (int i = 0; i < lines.Count; i++)
                {
                    var ext = ctx.TextExtents(lines[i]);
                    DrawStudioText(ctx, lines[i], b.drawX + (b.InnerWidth - ext.Width) / 2.0, top + i * lineH * sc);
                }
            });
        }

        private static int MeasureStudioWrappedLines(string text, double maxWidth, double fontPx, bool bold = false)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            try
            {
                using var surface = new ImageSurface(Format.ARGB32, 1, 1);
                using var ctx = new Context(surface);
                double sc = GuiElement.scaled(1);
                UiFonts.Select(ctx, bold ? FontWeight.Bold : FontWeight.Normal);
                ctx.SetFontSize(fontPx * sc);
                return WrapStudioLines(ctx, text, Math.Max(20, maxWidth) * sc, 0).Count;
            }
            catch { return Math.Max(1, text.Length / Math.Max(1, (int)(maxWidth / 7)) + 1); }
        }

        private void AddStudioWrappedText(GuiElementContainer area, ref double y, double w, string text,
            double fontPx, double lineH, int r, int g, int b, double a, bool bold = false)
        {
            int lines = Math.Max(1, MeasureStudioWrappedLines(text, w, fontPx, bold));
            double h = lines * lineH + 2;
            string captured = text ?? "";
            double contentNow = StudioContentWidthNow(area);
            double widthOffset = contentNow > 0 ? w - contentNow : 0;
            var bounds = ElementBounds.Fixed(0, y, Math.Max(40, w), h);
            TrackStudioContentWidth(area, bounds, _ => 0, cw => Math.Max(40, cw + widthOffset));
            area.Add(new GuiElementCustomDraw(capi, bounds, (ctx, s, bb) =>
            {
                double sc = GuiElement.scaled(1);
                UiFonts.Select(ctx, bold ? FontWeight.Bold : FontWeight.Normal);
                ctx.SetFontSize(GuiElement.scaled(fontPx));
                VoxelTheme.SetColor(ctx, r, g, b, a);
                DrawStudioLeftWrapped(ctx, captured, bb.drawX, bb.drawY + sc, bb.InnerWidth, lineH * sc, 0);
            }));
            y += h + 2;
        }

        private ElementBounds AddStudioWrappedLabel(GuiElementContainer area, double x, double y, double w,
            string text, double fontPx, double lineH, bool bold, int r, int g, int b, double a = 1.0,
            bool centered = false, int maxLines = 0)
        {
            string captured = text ?? "";
            int lines = string.IsNullOrEmpty(captured) ? 1
                : Math.Max(1, MeasureStudioWrappedLines(captured, w, fontPx, bold));
            if (maxLines > 0) lines = Math.Min(lines, maxLines);
            double h = lines * lineH;
            var bounds = ElementBounds.Fixed(x, y, Math.Max(10, w), Math.Max(10, h));
            area.Add(new GuiElementCustomDraw(capi, bounds, (ctx, s, bb) =>
            {
                double sc = GuiElement.scaled(1);
                UiFonts.Select(ctx, bold ? FontWeight.Bold : FontWeight.Normal);
                ctx.SetFontSize(GuiElement.scaled(fontPx));
                VoxelTheme.SetColor(ctx, r, g, b, a);
                if (centered)
                    DrawStudioCenteredWrapped(ctx, captured, bb.drawX + bb.InnerWidth / 2.0, bb.drawY,
                        bb.InnerWidth, lineH * sc, maxLines);
                else
                    DrawStudioLeftWrapped(ctx, captured, bb.drawX, bb.drawY, bb.InnerWidth, lineH * sc, maxLines);
            }));
            return bounds;
        }

        private ElementBounds AddStudioFittedLabel(GuiElementContainer area, double x, double y, double w, double h,
            string text, double fontPx, bool bold, int r, int g, int b, double a = 1.0, bool centered = false)
        {
            string captured = text ?? "";
            var bounds = ElementBounds.Fixed(x, y, Math.Max(10, w), Math.Max(10, h));
            area.Add(new GuiElementCustomDraw(capi, bounds, (ctx, s, bb) =>
            {
                double sc = GuiElement.scaled(1);
                void SetFont(double px)
                {
                    UiFonts.Select(ctx, bold ? FontWeight.Bold : FontWeight.Normal);
                    ctx.SetFontSize(px);
                }
                var fit = SharedUi.FitButton(captured, "", bb.InnerWidth, bb.InnerHeight,
                    fontPx * sc, 0, Math.Min(fontPx * sc, 11 * sc), 0, 0, (txt, px) =>
                    {
                        SetFont(px);
                        return ctx.TextExtents(txt).Width;
                    });
                SetFont(fit.FontPx);
                var ext = ctx.TextExtents(captured);
                double top = bb.drawY + Math.Max(0, (bb.InnerHeight - ext.Height) * 0.5);
                double tx = centered
                    ? bb.drawX + Math.Max(0, (bb.InnerWidth - fit.TextWidth) * 0.5)
                    : bb.drawX + fit.TextX - fit.X0;
                VoxelTheme.SetColor(ctx, r, g, b, a);
                SharedUi.DrawCompressedText(ctx, fit, tx, top, (dx, dy) =>
                {
                    SetFont(fit.FontPx);
                    DrawStudioText(ctx, captured, dx, dy);
                });
            }));
            return bounds;
        }

        private void AddStudioSpeedTrack(GuiElementContainer area, ref double y, double w, string trackName, bool highlight,
            Func<int> getMax, Action<int> setMax, Func<int> getInitial, Action<int> setInitial)
        {
            double top = y;
            string trackTitle = trackName + (highlight ? Lang.T("  ← active") : "");
            int titleLines = Math.Max(1, MeasureStudioWrappedLines(trackTitle, Math.Max(20, w - 20), 14, true));
            double titleH = titleLines * 21;
            double rowY = top + 5 + titleH + 6;
            double trackH = Math.Max(150, (rowY - top) + 2 * 58 + 8 + 5);
            double contentNow = StudioContentWidthNow(area);
            double widthOffset = contentNow > 0 ? w - contentNow : 0;
            Func<double, double> liveW = cw => Math.Max(1, cw + widthOffset);
            var card = ElementBounds.Fixed(0, top, w, trackH);
            TrackStudioContentWidth(area, card, _ => 0, liveW);
            area.Add(new GuiElementCustomDraw(capi, card, (ctx, s, b) =>
            {
                double sc = GuiElement.scaled(1);
                VoxelTheme.FillBox(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight,
                    26, 40, 43, 1);
                VoxelTheme.SetColor(ctx, highlight ? 119 : 60, highlight ? 211 : 78, highlight ? 178 : 80,
                    highlight ? 0.9 : 0.8);
                ctx.LineWidth = Math.Max(1, sc);
                ctx.Rectangle(b.drawX + sc, b.drawY + sc, b.InnerWidth - 2 * sc, b.InnerHeight - 2 * sc);
                ctx.Stroke();
            }));

            var titleBounds = AddStudioWrappedLabel(area, 10, top + 5, Math.Max(20, w - 20), trackTitle, 14, 21, true,
                highlight ? 217 : 253, highlight ? 255 : 240, highlight ? 191 : 205, 1.0);
            TrackStudioContentWidth(area, titleBounds, _ => 10, cw => Math.Max(10, liveW(cw) - 20));

            double innerW = w - 20;
            AddStudioSliderRow(area, ref rowY, innerW, Lang.T("  Max ops per tick"), 1, 64, 1, getMax(),
                v => ((int)Math.Round(v)).ToString(),
                () => { setMax(getMax() - 1); ModSettings.Instance.Save(capi); SetupDialog(); },
                () => { setMax(getMax() + 1); ModSettings.Instance.Save(capi); SetupDialog(); },
                v => { setMax((int)Math.Round(v)); },
                v => { setMax((int)Math.Round(v)); ModSettings.Instance.Save(capi); needsRecompose = true; }, 10);
            rowY += 8;
            AddStudioSliderRow(area, ref rowY, innerW, Lang.T("  Initial ops per tick"), 1, Math.Max(1, getMax()), 1, getInitial(),
                v => ((int)Math.Round(v)).ToString(),
                () => { setInitial(getInitial() - 1); ModSettings.Instance.Save(capi); SetupDialog(); },
                () => { setInitial(getInitial() + 1); ModSettings.Instance.Save(capi); SetupDialog(); },
                v => { setInitial((int)Math.Round(v)); },
                v => { setInitial((int)Math.Round(v)); ModSettings.Instance.Save(capi); needsRecompose = true; }, 10);

            y = top + trackH;
        }

        // ================================================================
        // Studio layout — shared by Import, Generators, Pixel Art, Copy, Settings
        // ================================================================

        private const double STUDIO_H = 457;
        private const double STUDIO_RAIL_W = 64;
        private const double STUDIO_DETAIL_X = STUDIO_RAIL_W;
        private double StudioDetailWidth => Math.Max(150, PaneLeftWidth - STUDIO_DETAIL_X);
        private double StudioStageX => PaneRightX;
        private double StudioStageWidth => PaneRightW;
        private const double STUDIO_STAGE_H = STAGE_H;

        private static void DrawStudioText(Context ctx, string text, double x, double top)
        {
            if (string.IsNullOrEmpty(text)) return;
            var ext = ctx.TextExtents(text);
            ctx.MoveTo(x - ext.XBearing, top - ext.YBearing);
            ctx.ShowText(text);
        }

        private static string FitStudioText(Context ctx, string text, double maxWidth)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (ctx.TextExtents(text).Width <= maxWidth) return text;
            string cut = text;
            while (cut.Length > 1 && ctx.TextExtents(cut + "…").Width > maxWidth)
                cut = cut.Substring(0, cut.Length - 1);
            return cut + "…";
        }

        private static List<string> WrapStudioLines(Context ctx, string text, double maxWidth, int maxLines)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(text)) return lines;
            foreach (var raw in text.Split('\n'))
            {
                string line = "";
                foreach (var word in raw.Split(' '))
                {
                    if (line.Length > 0)
                    {
                        string cand = line + " " + word;
                        if (ctx.TextExtents(cand).Width <= maxWidth)
                        {
                            line = cand;
                            continue;
                        }
                        lines.Add(line);
                        line = "";
                    }
                    if (ctx.TextExtents(word).Width <= maxWidth)
                    {
                        line = word;
                        continue;
                    }
                    foreach (char ch in word)
                    {
                        string part = line + ch;
                        if (line.Length > 0 && ctx.TextExtents(part).Width > maxWidth)
                        {
                            lines.Add(line);
                            line = ch.ToString();
                        }
                        else line = part;
                    }
                }
                if (line.Length > 0) lines.Add(line);
            }
            if (maxLines > 0 && lines.Count > maxLines)
            {
                lines = lines.GetRange(0, maxLines);
                lines[maxLines - 1] = FitStudioText(ctx, lines[maxLines - 1] + "…", maxWidth);
            }
            return lines;
        }

        private static void DrawStudioCenteredWrapped(Context ctx, string text, double cx, double top,
            double maxWidth, double lineH, int maxLines = 4)
        {
            var lines = WrapStudioLines(ctx, text, maxWidth, maxLines);
            for (int i = 0; i < lines.Count; i++)
            {
                var ext = ctx.TextExtents(lines[i]);
                DrawStudioText(ctx, lines[i], cx - ext.Width / 2.0, top + i * lineH);
            }
        }

        private static void DrawStudioLeftWrapped(Context ctx, string text, double x, double top,
            double maxWidth, double lineH, int maxLines = 4)
        {
            var lines = WrapStudioLines(ctx, text, maxWidth, maxLines);
            for (int i = 0; i < lines.Count; i++)
                DrawStudioText(ctx, lines[i], x, top + i * lineH);
        }

        private void RegisterStudioScroll(GuiComposer comp, double px, double py, double pw, double ph,
            string containerKey, string barKey, Action<float> onScroll)
        {
            double vw = StudioScrollContentWidth(pw);
            double vh = ph - StudioScrollInsetY - StudioScrollBottomPad;
            var clip = ElementBounds.Fixed(px + StudioScrollInsetX, py + StudioScrollInsetY, vw, vh);
            var content = ElementBounds.Fixed(0, 0, vw, vh);
            comp.BeginClip(clip).AddContainer(content, containerKey).EndClip();
            var bar = ElementBounds.Fixed(px + StudioScrollInsetX + vw + 6, py + StudioScrollInsetY, 10, vh);
            Func<double, double> paneX, paneW;
            if (px == 0 && Math.Abs(pw - SharedUi.DialogW) < 0.5)
            { paneX = _ => 0; paneW = _ => pw; }
            else if (px == 0) { paneX = l => 0; paneW = l => l; }
            else if (px == STUDIO_DETAIL_X) { paneX = l => STUDIO_DETAIL_X; paneW = l => Math.Max(150, l - STUDIO_DETAIL_X); }
            else { paneX = SharedUi.RightX; paneW = SharedUi.RightW; }
            var area = comp.GetContainer(containerKey);
            if (area != null) LiveScrollPanes[area] = paneW;
            TrackPane(clip, l => paneX(l) + StudioScrollInsetX, l => StudioScrollContentWidth(paneW(l)));
            TrackPane(content, l => 0, l => StudioScrollContentWidth(paneW(l)));
            TrackPane(bar, l => paneX(l) + paneW(l) - StudioScrollRightPad + 6, l => 10);
            var sb = new ThinScrollbarElement(capi, bar, v => onScroll((float)v));
            comp.AddInteractiveElement(sb, barKey);
            if (thinScrollbars != null) thinScrollbars[barKey] = sb;
            if (scrollContentH != null && scrollContentH.TryGetValue(containerKey, out float prev))
                sb.SetHeights(vh, prev);
            if (scrollViewportH != null) scrollViewportH[containerKey] = (float)vh;
        }

        private void QueueStudioScrollRestore(string containerKey, string barKey, double contentH)
        {
            float h = (float)Math.Max(0, contentH);
            if (scrollContentH != null) scrollContentH[containerKey] = h;
            pendingScrollRestores?.Add((containerKey, barKey, h));
        }

        private ElementBounds AddStudioPanel(GuiComposer comp, double x, double y, double w, double h, string title,
            double titleRightPad = 0)
        {
            var b = ElementBounds.Fixed(x, y, w, h);
            comp.AddStaticCustomDraw(b, (ctx, s, bb) =>
            {
                VoxelTheme.DrawInset(ctx, bb.drawX, bb.drawY, bb.InnerWidth, bb.InnerHeight);
                if (string.IsNullOrEmpty(title)) return;
                double sc = GuiElement.scaled(1);
                UiFonts.SelectMono(ctx, FontWeight.Bold);
                ctx.SetFontSize(GuiElement.scaled(13));
                string t = FitStudioText(ctx, title, Math.Max(20, bb.InnerWidth - 24 * sc - titleRightPad * sc));
                VoxelTheme.SetColor(ctx, 139, 228, 197, 0.95);
                DrawStudioText(ctx, t, bb.drawX + 12 * sc, bb.drawY + 10 * sc);
            });
            return b;
        }

        private ElementBounds AddStudioStage(GuiComposer comp, string title, string sub, string centerText, string hint,
            string hintIcon = "mouse", bool withControls = false)
        {
            studioStageTitle = title ?? "";
            studioStageSub = sub ?? "";
            studioStageCenter = centerText ?? "";
            studioStageHint = hint ?? "";
            var b = ElementBounds.Fixed(StudioStageX, MAIN_TOP, StudioStageWidth, STUDIO_STAGE_H);
            TrackRightPanel(b);
            if (!withControls)
            {
                comp.AddStaticCustomDraw(b, (ctx, s2, bb) =>
                    DrawStudioStageStatic(capi, ctx, bb, studioStageTitle, studioStageSub, studioStageCenter,
                        studioStageHint, stageView.Ground));
            }
            return b;
        }

        private static void DrawStudioStageStatic(ICoreClientAPI capi, Context ctx, ElementBounds bb,
            string title, string sub, string centerText, string hint, StageGroundMode ground)
        {
            double sc = GuiElement.scaled(1);
            StageSceneRenderer.DrawBackdrop(capi, ctx, bb.drawX, bb.drawY, bb.InnerWidth, bb.InnerHeight,
                new StageSceneParams { Ground = ground, Loaded = false });
            DrawStudioStageTexts(ctx, bb.drawX, bb.drawY, bb.InnerWidth, bb.InnerHeight, title, sub, centerText, hint);
        }

        private static double DrawStudioStageTexts(Context ctx, double x, double y, double w, double h,
            string title, string sub, string centerText, string hint)
        {
            double sc = GuiElement.scaled(1);
            double titleHitW = 0;
            if (!string.IsNullOrEmpty(title))
            {
                UiFonts.SelectMono(ctx, FontWeight.Bold);
                ctx.SetFontSize(GuiElement.scaled(22));
                string t = FitStudioText(ctx, title, Math.Max(20, w - 190 * sc));
                titleHitW = ctx.TextExtents(t).Width + 10 * sc;
                VoxelTheme.SetColor(ctx, 17, 31, 32, 0.9);
                DrawStudioText(ctx, t, x + 19 * sc, y + 17 * sc + 3 * sc);
                VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
                DrawStudioText(ctx, t, x + 19 * sc, y + 17 * sc);
            }
            if (!string.IsNullOrEmpty(sub))
            {
                UiFonts.SelectMono(ctx, FontWeight.Normal);
                ctx.SetFontSize(GuiElement.scaled(12));
                VoxelTheme.SetColor(ctx, 178, 200, 192, 0.95);
                DrawStudioText(ctx, FitStudioText(ctx, sub, Math.Max(20, w - 190 * sc)),
                    x + 19 * sc, y + 47 * sc);
            }
            if (!string.IsNullOrEmpty(centerText))
            {
                UiFonts.Select(ctx, FontWeight.Normal);
                ctx.SetFontSize(GuiElement.scaled(15));
                VoxelTheme.SetColor(ctx, 178, 200, 192, 0.88);
                DrawStudioCenteredWrapped(ctx, centerText, x + w / 2.0,
                    y + 74 * sc, w - 72 * sc, 19 * sc, 4);
            }
            if (!string.IsNullOrEmpty(hint))
            {
                UiFonts.Select(ctx, FontWeight.Normal);
                ctx.SetFontSize(GuiElement.scaled(13));
                // Reserve the bottom-right zoom controls so the hint never sits under them.
                double textX = x + 41 * sc;
                double availW = Math.Max(30 * sc, w - 191 * sc);
                var lines = WrapStudioLines(ctx, hint, availW, 0);
                if (lines.Count == 0) lines.Add(hint);
                double lineH = 16 * sc;
                double blockH = lines.Count * lineH;
                double top = y + h - 11 * sc - blockH;
                double maxW = 0;
                foreach (string line in lines) maxW = Math.Max(maxW, ctx.TextExtents(line).Width);
                VoxelTheme.FillBox(ctx, x + 10 * sc, top - 4 * sc, maxW + 38 * sc, blockH + 8 * sc,
                    17, 31, 32, 0.72);
                VoxelIcons.Draw(ctx, "mouse", x + 22 * sc, top + blockH / 2.0, 16 * sc,
                    178, 200, 192, 0.9);
                VoxelTheme.SetColor(ctx, 178, 200, 192, 0.94);
                for (int i = 0; i < lines.Count; i++)
                    DrawStudioText(ctx, lines[i], textX, top + i * lineH);
            }
            return titleHitW;
        }

        private ElementBounds MakeStudioPreviewBounds(ElementBounds stageBounds)
        {
            return ElementBounds.Fixed(StudioStageX, MAIN_TOP, StudioStageWidth, STUDIO_STAGE_H);
        }

        private VoxelsStorage CurrentStudioStorage() =>
            currentTab == 2 ? cachedImportStorage : cachedGeneratorStorage;

        private bool StudioMaterialsAvailable()
        {
            var storage = CurrentStudioStorage();
            return storage != null && storage.GetBlockCount() > 0 &&
                storage.Palette != null && storage.UsedPaletteIndices != null && storage.IsColored;
        }

        private bool IsStudioGuideAvailable()
        {
            if (browserPage != BrowserPage.Tabs) return false;
            if (currentTab == 4) return true;
            if (currentTab == 0 || currentTab == 2) return true;
            if (currentTab == 1) return selectedGenerator < 0 || CurrentGen != null;
            if (currentTab == TAB_PIXELART) return CurrentGen != null;
            return false;
        }

        private string CurrentGuideKey()
        {
            if (currentTab == 0) return "models";
            if (currentTab == 2) return "import";
            if (currentTab == 4) return voxMode == VOX_MODE_AI ? "voxai" : "voxstudio";
            if (currentTab == TAB_PIXELART) return "pixelart";
            if (currentTab == 1 && selectedGenerator < 0) return "generatorcreate";
            return "generators";
        }

        private bool HasFocusedStudioTextInput()
        {
            if (SingleComposer == null) return false;
            return SingleComposer.GetTextInput("modelSearch")?.HasFocus == true ||
                SingleComposer.GetTextInput("materialSearch")?.HasFocus == true;
        }

        private bool guideToggle()
        {
            if (!IsStudioGuideAvailable()) return false;
            studioGuideOpen = !studioGuideOpen;
            if (studioGuideOpen)
            {
                genDragging = false;
                importDragging = false;
                stageDragging = false;
                splitterState.Cancel();
            }
            SetupDialog(preserveCachedPreview: !studioGuideOpen);
            return true;
        }

        private bool guideBack()
        {
            if (!studioGuideOpen) return false;
            studioGuideOpen = false;
            SetupDialog(preserveCachedPreview: true);
            return true;
        }

        private void AddStudioFooter(GuiComposer comp, double footerY, string actionLabel,
            Func<bool> onClick, string actionKey, bool actionEnabled, string actionIcon, bool showGuide)
        {
            if (showGuide)
            {
                var guideBounds = ElementBounds.Fixed(0, footerY, 170, 45);
                comp.AddVoxelButton(capi,
                    studioGuideOpen ? Lang.T("Close") : Lang.T("Guide"),
                    () => guideToggle(), guideBounds, "guideOpen",
                    VoxelButtonStyle.Normal, 18f, studioGuideOpen, true);
                RegisterTooltip(guideBounds, () => Lang.T("Guide"));
            }
            if (StudioMaterialsAvailable())
            {
                var materialsBounds = ElementBounds.Fixed(183, footerY, 170, 45);
                comp.AddVoxelButton(capi, Lang.T("Materials"), () => OnStudioMaterialsPressed(),
                    materialsBounds, "btnMaterials", VoxelButtonStyle.Normal, 18f, false, true,
                    "palette", 22f);
                RegisterTooltip(materialsBounds, () => Lang.T("Materials"));
                var swatchBounds = ElementBounds.Fixed(366, FOOTER_TOP + (FOOTER_H - 29) / 2.0, 170, 29);
                studioSwatchStrip = new SwatchStripElement(capi, this, swatchBounds);
                studioSwatchStrip.SetStorage(CurrentStudioStorage());
                comp.AddInteractiveElement(studioSwatchStrip, "studioSwatches");
            }
            var actionBounds = ElementBounds.Fixed(DLG_W - 210, footerY, 210, 45);
            comp.AddVoxelButton(capi, actionLabel, onClick, actionBounds, actionKey,
                VoxelButtonStyle.Primary, 15f, false, actionEnabled, actionIcon, 20f);
        }

        private bool OnStudioMaterialsPressed()
        {
            if (!StudioMaterialsAvailable()) return false;
            OpenStudioMaterialPage();
            return true;
        }

        private void OpenStudioMaterialPage()
        {
            var storage = CurrentStudioStorage();
            if (storage == null) return;
            int returnTab = currentTab;
            string modelName = returnTab == 2
                ? SysPath.GetFileName(SelectedImportPathOrNull() ?? "import")
                : returnTab == 4
                    ? (string.IsNullOrWhiteSpace(voxModelName) ? "vox_model" : voxModelName)
                    : (CurrentGen?.Name ?? "generator");
            var initial = (returnTab == 2 ? importPickedMapping : genPickedMapping)?.Clone();
            if (browserPage == BrowserPage.Materials) CloseMaterialPage(skipSetup: true);
            studioGuideOpen = false;
            materialGuideOpen = false;
            materialReturnTab = returnTab;
            materialController = new MaterialWindowController(capi, modelName,
                new List<byte>(storage.UsedPaletteIndices), storage.Palette, initial,
                updated => ApplyStudioMapping(returnTab, updated, storage), storage,
                onLoadRequested: null,
                onBack: () => CloseMaterialPage(),
                stageView: stageView);
            materialController.OnGuideRequested = OpenMaterialGuide;
            materialController.RefreshPreview();
            browserPage = BrowserPage.Materials;
            SetupDialog();
        }

        private void ApplyStudioMapping(int tab, MaterialMapping updated, VoxelsStorage origin = null)
        {
            var storage = tab == 2 ? cachedImportStorage : cachedGeneratorStorage;
            if (storage == null || !storage.IsColored) return;
            // A pending AI/PixHull result may replace the storage while the Materials page is open.
            if (origin != null && !ReferenceEquals(storage, origin)) return;
            string signature = PaletteSignature(storage);
            var copy = updated != null ? updated.Clone() : new MaterialMapping();
            if (tab == 2)
            {
                importPickedMapping = copy;
                importPickedSignature = signature;
                RebuildImportTextureOnly();
            }
            else if (tab == 4)
            {
                genPickedMapping = copy;
                genPickedSignature = signature;
                storage.MaterialMapping = copy.Clone();
                genStats = BuildGenStats(storage);
                UpdateStudioStatsUI(genStats);
                UpdateActiveVoxHistoryMapping(genPickedMapping, genPickedSignature);
                SyncVoxSavedStateAfterMapping();
                RebuildVoxPreviewTexture();
            }
            else
            {
                genPickedMapping = copy;
                genPickedSignature = signature;
                if (storage.IsColored && !copy.IsEmpty)
                    storage.MaterialMapping = copy.Clone();
                else
                    storage.MaterialMapping = new MaterialMapping();
                RebuildGeneratorTextureOnly();
            }
        }

        private readonly List<(string Heading, string Body)> studioGuideTopics =
            new List<(string Heading, string Body)>();
        private string studioGuideTitle = "";
        private string studioGuideMarkdown = "";

        private List<(string Heading, string Body)> BuildStudioGuideTopics(IShapeGenerator gen, bool import)
        {
            var topics = new List<(string Heading, string Body)>();
            if (import)
            {
                topics.Add((Lang.T("Source file"),
                    Lang.T("Place OBJ, STL, PLY, GLTF or GLB into autochisel/mesh_imports/. OBJ also takes MTL and textures.")));
                topics.Add((Lang.T("Resolution"),
                    Lang.T("Increasing the size keeps more fine details but requires more blocks.")));
                topics.Add((Lang.T("Fill"),
                    Lang.T("Choose whether the model is hollow or solid. Check axis orientation in the preview.")));
                topics.Add((Lang.T("Materials"),
                    Lang.T("Assign palette colours to in-game blocks with the Materials button in the footer.")));
                topics.Add((Lang.T("Export"),
                    Lang.T("Press «Voxelize» to create the .vox model and open it from the Models tab.")));
                return topics;
            }
            if (currentTab == 4)
                return BuildVoxGuideTopics();
            if (gen == pixelArtGen)
            {
                topics.Add((Lang.T("Add an image"),
                    Lang.T("Place PNG, JPG, BMP, GIF or WebP into autochisel/images/ and pick it in the gallery or rail.")));
                topics.Add((Lang.T("Size and colours"),
                    Lang.T("Size sets the long side in voxels. Fewer colours make materials easier to assign.")));
                topics.Add((Lang.T("Transparency"),
                    Lang.T("Pixels with alpha below the threshold disappear. Raise the threshold to remove semi-transparent fringes.")));
                topics.Add((Lang.T("Thickness and backing"),
                    Lang.T("Thickness sets image depth. Backing adds a layer behind; on a square base the image can also be shifted.")));
                topics.Add((Lang.T("Model file"),
                    Lang.T("Press «Generate» to create the .vox model, check it in Models, then use Materials in the footer to assign in-game blocks to the palette.")));
            }
            else
            {
                topics.Add((Lang.T("Choose a shape"),
                    Lang.T("Pick a generator in the catalog.")));
                topics.Add((Lang.T("Sizes"),
                    Lang.T("One block per axis is 16 voxels. The slider changes the size; − and + fine-tune it.")));
                topics.Add((Lang.T("Shape"),
                    gen?.Description ?? Lang.T("Drag in the preview to rotate and wheel to zoom.")));
                topics.Add((Lang.T("Model file"),
                    Lang.T("Press «Generate» to create the .vox model, then use Materials in the footer to assign in-game blocks to the palette.")));
            }
            return topics;
        }

        private void AddStudioGuide(GuiComposer comp, string key, string title,
            List<(string Heading, string Body)> topics, Func<bool> onClose = null)
        {
            studioStageBounds = null;
            studioDetailBounds = null;
            studioGuideKey = key ?? "";
            studioGuideTitle = title ?? "";
            studioGuideTopics.Clear();
            studioGuideMarkdown = "";
            if (topics != null) studioGuideTopics.AddRange(topics);
            studioGuideBounds = ElementBounds.Fixed(0, MAIN_TOP, DLG_W, STUDIO_H);
            var copyTitle = studioGuideTitle;
            var copyTopics = new List<(string Heading, string Body)>(studioGuideTopics);
            SharedGuide.Add(comp, capi, studioGuideBounds, studioGuideKey, copyTitle, copyTopics,
                onClose != null ? (Action)(() => onClose()) : () => { guideBack(); });
        }

        private void AddStudioGuideMarkdown(GuiComposer comp, string key, string title, string markdown,
            byte[] guideGif = null)
        {
            studioStageBounds = null;
            studioDetailBounds = null;
            studioGuideKey = key ?? "";
            studioGuideTitle = title ?? "";
            studioGuideTopics.Clear();
            studioGuideMarkdown = markdown ?? "";
            studioGuideBounds = ElementBounds.Fixed(0, MAIN_TOP, DLG_W, STUDIO_H);
            var copyTitle = studioGuideTitle;
            var copyMarkdown = studioGuideMarkdown;
            SharedGuide.AddMarkdown(comp, capi, studioGuideBounds, studioGuideKey, copyTitle, copyMarkdown,
                () => { guideBack(); }, guideGif);
        }

        private void OpenMaterialGuide()
        {
            if (browserPage != BrowserPage.Materials || materialController == null || materialGuideOpen) return;
            materialGuideOpen = true;
            SetupDialog();
        }

        private void CloseMaterialGuide()
        {
            if (!materialGuideOpen) return;
            materialGuideOpen = false;
            SetupDialog();
        }

        private bool MaterialGuideToggle()
        {
            if (browserPage != BrowserPage.Materials || materialController == null) return false;
            if (materialGuideOpen)
            {
                CloseMaterialGuide();
                return true;
            }
            return materialController.RequestGuide();
        }

        private sealed class StudioPreviewElement : GuiElement
        {
            private readonly ICoreClientAPI capi;
            private readonly ModelBrowserDialog owner;
            private readonly bool import;
            private LoadedTexture sceneTex, overlayTex;
            private bool sceneDirty = true, overlayDirty = true;
            private int sceneW, sceneH, overlayW, overlayH;
            private bool sceneLoaded, sceneRuler;
            private StageGroundMode sceneGround;
            private SceneBounds sceneBounds;
            private double sceneZoom = double.NaN, sceneYaw = double.NaN, scenePitch = double.NaN;
            private VoxelsStorage sceneStorage;
            private StageSceneParams sceneParams;
            private double titleHitW;
            private long lastSpinMs, lastSpinBuildMs;

            public StudioPreviewElement(ICoreClientAPI capi, ModelBrowserDialog owner, ElementBounds bounds,
                bool import) : base(capi, bounds)
            {
                this.capi = capi;
                this.owner = owner;
                this.import = import;
            }

            public void InvalidateScene()
            {
                sceneDirty = true;
                overlayDirty = true;
            }

            public void DisposeTextures()
            {
                try { sceneTex?.Dispose(); overlayTex?.Dispose(); } catch { }
                sceneTex = overlayTex = null;
                sceneDirty = overlayDirty = true;
                sceneStorage = null;
                titleHitW = 0;
            }

            internal bool IsTitleHit(double screenX, double screenY)
            {
                if (owner == null || titleHitW <= 0) return false;
                if (owner.currentTab != (import ? 2 : TAB_PIXELART)) return false;
                if (owner.SelectedStudioSourceKeyForTitle() == null) return false;
                double s = GuiElement.scaled(1);
                double lx = screenX - Bounds.renderX;
                double ly = screenY - Bounds.renderY;
                return lx >= 12 * s && lx <= 19 * s + titleHitW && ly >= 10 * s && ly <= 45 * s;
            }

            private VoxelsStorage SceneStorage => import ? owner.cachedImportStorage : owner.cachedGeneratorStorage;
            private double SceneYaw => import ? owner.importPreviewYaw : owner.genPreviewYaw;
            private double ScenePitch => import ? owner.importPreviewPitch : owner.genPreviewPitch;

            private static bool SameBounds(SceneBounds a, SceneBounds b) =>
                a.MinX == b.MinX && a.MaxX == b.MaxX && a.MinY == b.MinY && a.MaxY == b.MaxY
                && a.MinZ == b.MinZ && a.MaxZ == b.MaxZ;

            public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
            {
                Bounds.CalcWorldBounds();
                sceneDirty = true;
                overlayDirty = true;
            }

            public override void OnMouseDown(ICoreClientAPI api, MouseEvent args) { }
            public override void OnMouseUp(ICoreClientAPI api, MouseEvent args) { }

            private void EnsureScene(int w, int h)
            {
                var storage = SceneStorage;
                bool loaded = storage != null && storage.GetBlockCount() > 0;
                SceneBounds bounds = loaded ? SceneBounds.FromStorage(storage) : default;
                if (!bounds.Valid) loaded = false;
                double yaw = SceneYaw, pitch = ScenePitch, zoom = owner.studioZoom;
                if (loaded)
                {
                    double baseSquare = StageSceneRenderer.BaseViewSquare(bounds, yaw, pitch, w, h);
                    if (baseSquare > 0)
                    {
                        double maxZoom = StageSceneRenderer.MaxZoom(bounds, baseSquare, GuiElement.scaled(1),
                            StageSceneRenderer.BaseStageMaxZoom);
                        if (zoom > maxZoom + 1e-9)
                        {
                            owner.SetStudioZoom(maxZoom);
                            zoom = owner.studioZoom;
                        }
                    }
                }
                var ground = owner.stageView.Ground;
                bool ruler = owner.stageView.Ruler;
                var scene = new StageSceneParams
                {
                    Bounds = bounds, Yaw = yaw, Pitch = pitch, Zoom = zoom,
                    Ground = ground, Ruler = ruler, Loaded = loaded
                };
                sceneParams = scene;
                if (!sceneDirty && sceneTex != null && sceneW == w && sceneH == h
                    && sceneStorage == storage && sceneLoaded == loaded
                    && SameBounds(sceneBounds, bounds)
                    && sceneGround == ground && sceneRuler == ruler
                    && sceneZoom == zoom && sceneYaw == yaw && scenePitch == pitch)
                    return;
                using var surface = new ImageSurface(Format.ARGB32, w, h);
                using (var ctx = new Context(surface))
                {
                    StageSceneRenderer.DrawBackdrop(capi, ctx, 0, 0, w, h, scene);
                    if (scene.Loaded && scene.Ruler)
                        StageSceneRenderer.DrawRulerGuides(ctx, 0, 0, w, h, scene);
                }
                surface.Flush();
                if (sceneTex == null) sceneTex = new LoadedTexture(capi);
                capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref sceneTex);
                sceneW = w; sceneH = h;
                sceneStorage = storage; sceneLoaded = loaded;
                sceneBounds = bounds; sceneGround = ground; sceneRuler = ruler;
                sceneZoom = zoom; sceneYaw = yaw; scenePitch = pitch;
                sceneDirty = false;
                overlayDirty = true;
            }

            private void ComposeOverlay(int w, int h)
            {
                using var surface = new ImageSurface(Format.ARGB32, w, h);
                using (var ctx = new Context(surface))
                {
                    if (sceneParams != null && sceneParams.Loaded && sceneParams.Ruler)
                        StageSceneRenderer.DrawRulerLabels(ctx, 0, 0, w, h, sceneParams);
                    titleHitW = DrawStudioStageTexts(ctx, 0, 0, w, h, owner.studioStageTitle, owner.studioStageSub,
                        owner.studioStageCenter, owner.studioStageHint);
                }
                surface.Flush();
                if (overlayTex == null) overlayTex = new LoadedTexture(capi);
                capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref overlayTex);
                overlayW = w; overlayH = h; overlayDirty = false;
            }

            public override void RenderInteractiveElements(float deltaTime)
            {
                if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1) return;
                long now = capi.ElapsedMilliseconds;
                var tex = import ? owner.importPreviewTexture : owner.generatorPreview;
                bool dragging = import ? owner.importDragging : owner.genDragging;
                if (owner.studioAutoSpin && !dragging && tex != null && tex.TextureId != 0)
                {
                    if (lastSpinMs > 0)
                    {
                        double dt = Math.Min(0.1, Math.Max(0, (now - lastSpinMs) / 1000.0));
                        if (import) owner.importPreviewYaw += dt * 0.45;
                        else owner.genPreviewYaw += dt * 0.45;
                    }
                    lastSpinMs = now;
                    bool gpu = tex is GpuPreviewTexture gp && !gp.Disposed && !gp.RenderFailed;
                    if (gpu || lastSpinBuildMs == 0 || now - lastSpinBuildMs >= SharedUi.PreviewRebuildIntervalMs)
                    {
                        lastSpinBuildMs = now;
                        if (import) owner.RefreshImportPreviewView();
                        else owner.RefreshGeneratorPreviewView();
                        tex = import ? owner.importPreviewTexture : owner.generatorPreview;
                    }
                }
                else
                {
                    lastSpinMs = 0;
                    lastSpinBuildMs = 0;
                }

                double rx = Bounds.renderX, ry = Bounds.renderY, w = Bounds.OuterWidth, h = Bounds.OuterHeight;
                int iw = Math.Max(1, (int)Math.Ceiling(w));
                int ih = Math.Max(1, (int)Math.Ceiling(h));
                EnsureScene(iw, ih);
                if (sceneTex != null && sceneTex.TextureId != 0)
                    capi.Render.Render2DTexturePremultipliedAlpha(sceneTex.TextureId,
                        (float)rx, (float)ry, (float)w, (float)h, 50f);

                if (tex != null && tex.TextureId != 0)
                {
                    double size = StageSceneRenderer.SceneSquare(sceneParams, w, h);
                    double cx = rx + w / 2.0, cy = ry + h / 2.0;
                    capi.Render.GlScissor((int)Math.Floor(rx), (int)Math.Floor(capi.Render.FrameHeight - ry - h),
                        (int)Math.Ceiling(w), (int)Math.Ceiling(h));
                    capi.Render.GlScissorFlag(true);
                    capi.Render.Render2DTexturePremultipliedAlpha(tex.TextureId,
                        (float)(cx - size / 2.0), (float)(cy - size / 2.0), (float)size, (float)size, 50f);
                    capi.Render.GlScissorFlag(false);
                }

                if (overlayDirty || overlayTex == null || overlayW != iw || overlayH != ih)
                    ComposeOverlay(iw, ih);
                if (overlayTex != null && overlayTex.TextureId != 0)
                    capi.Render.Render2DTexturePremultipliedAlpha(overlayTex.TextureId,
                        (float)rx, (float)ry, (float)w, (float)h, 51f);
            }
        }

        private bool OnStudioSpinClick()
        {
            studioAutoSpin = !studioAutoSpin;
            studioSpinBtn?.SetActive(studioAutoSpin);
            return true;
        }

        private bool OnStudioRulerClick()
        {
            stageView.ToggleRuler();
            studioRulerBtn?.SetActive(stageView.Ruler);
            studioPreview?.InvalidateScene();
            return true;
        }

        private double StudioMaxZoom()
        {
            bool importTab = currentTab == 2;
            var storage = importTab ? cachedImportStorage : cachedGeneratorStorage;
            if (storage == null || storage.GetBlockCount() == 0) return StageSceneRenderer.BaseStageMaxZoom;
            var bounds = SceneBounds.FromStorage(storage);
            if (!bounds.Valid) return StageSceneRenderer.BaseStageMaxZoom;
            double yaw = importTab ? importPreviewYaw : genPreviewYaw;
            double pitch = importTab ? importPreviewPitch : genPreviewPitch;
            double s = GuiElement.scaled(1);
            double w = Math.Ceiling(StudioStageWidth * s), h = Math.Ceiling(STUDIO_STAGE_H * s);
            double baseSquare = StageSceneRenderer.BaseViewSquare(bounds, yaw, pitch, w, h);
            if (baseSquare <= 0) baseSquare = StageSceneRenderer.SquareSize(w, h, 1.0);
            return StageSceneRenderer.MaxZoom(bounds, baseSquare, s, StageSceneRenderer.BaseStageMaxZoom);
        }

        private void SetStudioZoom(double value)
        {
            studioZoom = Math.Clamp(value, 0.5, StudioMaxZoom());
            studioZoomLabel?.SetText(SharedUi.FormatScalePercent(studioZoom));
        }

        private void ZoomStudio(double delta) =>
            SetStudioZoom(StageSceneRenderer.NextZoom(studioZoom, delta, 0.5, StudioMaxZoom(),
                StageSceneRenderer.BaseStageMaxZoom));

        private bool TryThrottlePreviewDrag(ref long lastMs)
        {
            long now = capi.ElapsedMilliseconds;
            if (!SharedUi.ShouldRebuildPreviewDrag(now, lastMs)) return false;
            lastMs = now;
            return true;
        }

        private void OnStudioHome()
        {
            genDragging = false;
            importDragging = false;
            if (currentTab == 2)
            {
                importPreviewYaw = SceneProjection.DefaultPreviewYaw;
                importPreviewPitch = SceneProjection.DefaultPreviewPitch;
                RefreshImportPreviewView();
            }
            else if (IsGeneratorTab)
            {
                genPreviewYaw = SceneProjection.DefaultPreviewYaw;
                genPreviewPitch = SceneProjection.DefaultPreviewPitch;
                RefreshGeneratorPreviewView();
            }
            studioAutoSpin = false;
            studioSpinBtn?.SetActive(false);
            SetStudioZoom(1.0);
        }

        private static bool IsStageControlPointIn(ElementBounds sb, double x, double y, double stageW, double stageH)
        {
            if (sb == null) return false;
            double sw = sb.OuterWidth, sh = sb.OuterHeight;
            if (sw <= 1 || sh <= 1) return false;
            double ux = (x - sb.absX) / sw * stageW;
            double uy = (y - sb.absY) / sh * stageH;
            return PreviewControlsLayout.ForStage(0, 0, stageW, stageH)
                .IsControlPointIn(ux, uy, stageW, stageH);
        }

        private bool IsStudioControlPoint(double x, double y) =>
            IsStageControlPointIn(studioStageBounds, x, y, StudioStageWidth, STUDIO_STAGE_H);

        private void AddStudioPreviewControls(GuiComposer comp, ElementBounds stagePanel,
            ElementBounds previewBox, bool isImport)
        {
            studioStageBounds = previewBox;
            studioPreviewBox = previewBox;
            TrackRightPanel(previewBox);
            studioPreview = new StudioPreviewElement(capi, this, previewBox, isImport);
            comp.AddInteractiveElement(studioPreview, isImport ? "importPreviewStage" : "genPreviewStage");

            double stageX = StudioStageX, stageY = MAIN_TOP;
            var layout = PreviewControlsLayout.ForStage(stageX, stageY, StudioStageWidth, STUDIO_STAGE_H);
            double toolsX = layout.ToolsX + 39;
            double toolsY = layout.ToolsY;
            Func<double, double> toolsXAt = l => PreviewControlsLayout.ForStage(
                SharedUi.RightX(l), MAIN_TOP, SharedUi.RightW(l), STUDIO_STAGE_H).ToolsX + 39;
            var rulerBounds = ElementBounds.Fixed(toolsX, toolsY, 34, 33);
            studioRulerBtn = new VoxelButton(capi, "", OnStudioRulerClick,
                rulerBounds, VoxelButtonStyle.Tool, 13f, stageView.Ruler, true, "ruler", 19f);
            comp.AddInteractiveElement(studioRulerBtn, "studioRuler");
            RegisterTooltip(rulerBounds, () => Lang.T("Ruler"));
            TrackPane(rulerBounds, l => toolsXAt(l), l => 34);
            // TrackPane tracks the absolute X; the button X is already layout.ToolsX for
            // the initial pane width and shifts with the rest of the stage controls.

            var spinBounds = ElementBounds.Fixed(toolsX + 39, toolsY, 34, 33);
            studioSpinBtn = new VoxelButton(capi, "", OnStudioSpinClick, spinBounds,
                VoxelButtonStyle.Tool, 13f, studioAutoSpin, true, "rotate", 19f);
            comp.AddInteractiveElement(studioSpinBtn, "studioSpin");
            RegisterTooltip(spinBounds, () => Lang.T("Auto-spin"));
            TrackPane(spinBounds, l => toolsXAt(l) + 39, l => 34);

            var homeBounds = ElementBounds.Fixed(toolsX + 78, toolsY, 34, 33);
            comp.AddVoxelButton(capi, "", () => { OnStudioHome(); return true; }, homeBounds,
                "studioHome", VoxelButtonStyle.Tool, 13f, false, true, "home", 19f);
            RegisterTooltip(homeBounds, () => Lang.T("Reset view"));
            TrackPane(homeBounds, l => toolsXAt(l) + 78, l => 34);

            double zoomY = layout.ZoomY;
            double minusX = layout.MinusX;
            var minusBounds = ElementBounds.Fixed(minusX, zoomY, 34, 33);
            comp.AddVoxelButton(capi, "-", () => { ZoomStudio(-0.1); return true; }, minusBounds,
                "studioZoomMinus", VoxelButtonStyle.Tool, 18f, false, true);
            RegisterTooltip(minusBounds, () => UiText("Zoom out", "Отдалить"));
            TrackPane(minusBounds, l => PreviewControlsLayout.ForStage(SharedUi.RightX(l), MAIN_TOP,
                SharedUi.RightW(l), STUDIO_STAGE_H).MinusX, l => 34);

            var plusBounds = ElementBounds.Fixed(layout.PlusX, zoomY, 34, 33);
            comp.AddVoxelButton(capi, "+", () => { ZoomStudio(0.1); return true; }, plusBounds,
                "studioZoomPlus", VoxelButtonStyle.Tool, 18f, false, true);
            RegisterTooltip(plusBounds, () => UiText("Zoom in", "Приблизить"));
            TrackPane(plusBounds, l => PreviewControlsLayout.ForStage(SharedUi.RightX(l), MAIN_TOP,
                SharedUi.RightW(l), STUDIO_STAGE_H).PlusX, l => 34);

            var zoomLabelBounds = ElementBounds.Fixed(layout.LabelX, zoomY, 50, 33);
            studioZoomLabel = new DynamicLabelElement(capi,
                $"{(int)Math.Round(studioZoom * 100)}%", EnumTextOrientation.Center, zoomLabelBounds,
                UiFonts.Apply(CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)
                    .WithColor(new double[] { 0.698, 0.784, 0.753, 0.95 })), true);
            comp.AddInteractiveElement(studioZoomLabel, "studioZoomLabel");
            TrackPane(zoomLabelBounds, l => PreviewControlsLayout.ForStage(SharedUi.RightX(l), MAIN_TOP,
                SharedUi.RightW(l), STUDIO_STAGE_H).LabelX, l => 50);
        }

        private void AddStudioStatsPanel(GuiComposer comp, GenStats stats)
        {
            statsBounds = ElementBounds.Fixed(StudioStageX, MAIN_TOP + STAGE_H + 10, StudioStageWidth, 90);
            TrackRightPanel(statsBounds);
            comp.AddStaticCustomDraw(statsBounds, (ctx, s, b) => DrawStatsPanel(ctx, b));
            for (int i = 0; i < 4; i++)
            {
                double colW = StudioStageWidth / 4.0;
                int col = i;
                var vb = ElementBounds.Fixed(StudioStageX + i * colW, MAIN_TOP + STAGE_H + 10 + 42, colW, 28);
                TrackPane(vb, l => SharedUi.RightX(l) + col * SharedUi.RightW(l) / 4.0,
                    l => SharedUi.RightW(l) / 4.0);
                var vt = new DynamicLabelElement(capi, "—", EnumTextOrientation.Center, vb,
                    UiFonts.Apply(CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)
                        .WithColor(new double[] { 1.0, 0.796, 0.514, 1 })));
                if (statValueTexts != null) statValueTexts[i] = vt;
                comp.AddInteractiveElement(vt, "statVal" + i);
            }
            UpdateStudioStatsUI(stats);
        }

        private void UpdateStudioStatsUI(GenStats stats)
        {
            string[] values = new string[4];
            if (stats == null)
            {
                for (int i = 0; i < 4; i++) values[i] = "—";
            }
            else
            {
                values[0] = stats.TotalVoxels.ToString("N0");
                values[1] = stats.BlockCount.ToString("N0");
                values[2] = stats.ChiselOps < 0 ? "…" : FormatChisels(stats.ChiselsNeeded);
                values[3] = stats.TimeEstimate ?? "—";
            }
            if (statValueTexts == null) return;
            for (int i = 0; i < statValueTexts.Length && i < values.Length; i++)
            {
                try { SetLabelText(statValueTexts[i], values[i]); } catch { }
            }
        }

        internal Func<VoxelsStorage> PlacedModelProvider;
        private DateTime loadedFileWriteUtc;

        internal void RememberLoadedFile(VoxelsStorage storage)
        {
            loadedFileWriteUtc = default;
            if (string.IsNullOrEmpty(storage?.GetFileName())) return;
            try { loadedFileWriteUtc = SysIO.File.GetLastWriteTimeUtc(SysPath.Combine(ModPaths.Models, storage.GetFileName() + ".vox")); }
            catch (Exception ex) { capi.Logger.Warning("[AutoChisel] Cannot identify loaded file: " + ex.Message); }
        }

        // Yield only between blocks: the planner and world accessor stay on the client thread.
        private static IEnumerator<int> EstimateSlices(IEnumerable<int> blocks, int remaining, Action<int> finish)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int ops = 0;
            foreach (int count in blocks)
            {
                ops = checked(ops + count);
                if (--remaining == 0 || clock.ElapsedMilliseconds < 2) continue;
                yield return ops;
                clock.Restart();
            }
            finish(ops);
        }

        private bool AdvanceEstimate(ref IEnumerator<int> estimate)
        {
            if (estimate == null) return false;
            try { if (estimate.MoveNext()) return false; }
            catch (Exception ex) { capi.Logger.Warning("[AutoChisel] Estimate failed: " + ex.Message); }
            estimate.Dispose();
            estimate = null;
            return true;
        }

        private void StartModelEstimate(ModelInfo m, VoxelsStorage source, bool placed)
        {
            m.PendingEstimate?.Dispose();
            m.PlacementVersion = placed ? source.ModelVersion : -1;
            m.ChiselOps = -1;
            m.TimeEstimateSP = "…";
            var counts = placed ? ChiselConveyor.CountPlacedOperations(capi, source, carveMode,
                resume: ChiselConveyor.LoadProgress(source.GetFileName()) != null)
                                : ChiselConveyor.CountPlacedOperations(null, source, carveMode, modelPreview: true);
            m.PendingEstimate = EstimateSlices(counts, source.GetBlockCount(), ops =>
            {
                m.ChiselOps = ops;
                m.ChiselsNeeded = ComputeChiselsNeeded(ops);
                m.TimeEstimateSP = FormatTime(ChiselConveyor.EstimateSeconds(capi, ops));
            });
        }

        private void PumpEstimates()
        {
            if (browserPage != BrowserPage.Tabs || studioGuideOpen) return;
            if (currentTab == 0)
            {
                var m = SelectedModel;
                if (m == null || !m.StatsLoaded || m.LoadFailed) return;
                var placed = PlacedModelProvider?.Invoke();
                if (placed != null && m.PlacementVersion != placed.ModelVersion && m.LastWriteUtc == loadedFileWriteUtc &&
                    string.Equals(m.FileName, placed.GetFileName(), StringComparison.OrdinalIgnoreCase))
                {
                    var mapping = placed.MaterialMapping;
                    if (!placed.IsColored || ((mapping?.AssignedCount ?? 0) == m.MaterialMapping.AssignedCount &&
                        m.MaterialMapping.Assignments.All(pair => mapping.Assignments.TryGetValue(pair.Key, out var code) && code == pair.Value)))
                    {
                        StartModelEstimate(m, placed, true);
                        stageElement?.InvalidateOverlay();
                        UpdateStatsUI();
                    }
                }
                if (AdvanceEstimate(ref m.PendingEstimate)) UpdateStatsUI();
            }
            else if (currentTab == 2 || IsGeneratorTab)
            {
                var stats = currentTab == 2 ? importStats : genStats;
                if (stats != null && AdvanceEstimate(ref stats.PendingEstimate)) UpdateStudioStatsUI(stats);
            }
        }

        private GenStats BuildGenStats(VoxelsStorage storage)
        {
            var dims = storage.GetModelDimensions();
            var stats = new GenStats
            {
                TotalVoxels = storage.GetTotalVoxelCount(),
                BlockCount = storage.OriginalBlockCount,
                SizeX = dims.X, SizeY = dims.Y, SizeZ = dims.Z,
                ChiselOps = -1, TimeEstimate = "…"
            };
            stats.PendingEstimate = EstimateSlices(ChiselConveyor.CountOfflineOperations(storage, carveMode), storage.GetBlockCount(), ops =>
            {
                stats.ChiselOps = ops;
                stats.ChiselsNeeded = ComputeChiselsNeeded(ops);
                stats.TimeEstimate = FormatTime(ChiselConveyor.EstimateSeconds(capi, ops));
            });
            AdvanceEstimate(ref stats.PendingEstimate);
            return stats;
        }

        private void RefreshCachedPreviewStatsForMode()
        {
            if (cachedGeneratorStorage != null && cachedGeneratorStorage.GetBlockCount() > 0)
                genStats = BuildGenStats(cachedGeneratorStorage);
            if (cachedImportStorage != null && cachedImportStorage.GetBlockCount() > 0)
                importStats = BuildGenStats(cachedImportStorage);
            if (currentTab == 2) UpdateStudioStatsUI(importStats);
            else if (currentTab == 1 || currentTab == TAB_PIXELART || currentTab == 4) UpdateStudioStatsUI(genStats);
        }

        private void AddStudioToggleRow(GuiElementContainer area, double y, double w, string label, bool value, Action onToggle)
        {
            // Legacy fixed-stride overload: keep up to two readable lines within the 34px stride.
            AddStudioToggleRowAt(area, y, w, label, value, onToggle, 13, 15, 2);
        }

        private void AddStudioToggleRow(GuiElementContainer area, ref double y, double w, string label, bool value,
            Action onToggle)
        {
            double rowH = AddStudioToggleRowAt(area, y, w, label, value, onToggle, 14, 17, 0);
            y += rowH + 6;
        }

        private double AddStudioToggleRowAt(GuiElementContainer area, double y, double w, string label, bool value,
            Action onToggle, double fontPx, double lineH, int maxLines)
        {
            double contentNow = StudioContentWidthNow(area);
            double widthOffset = contentNow > 0 ? w - contentNow : 0;
            Func<double, double> liveW = cw => Math.Max(1, cw + widthOffset);
            double labelW = Math.Max(20, w - 70);
            int lines = Math.Max(1, MeasureStudioWrappedLines(label, labelW, fontPx));
            if (maxLines > 0) lines = Math.Min(lines, maxLines);
            double labelH = lines * lineH;
            double rowH = Math.Max(28, labelH + (maxLines > 0 ? 2 : 4));
            double labelTop = y + Math.Max(0, (rowH - labelH) / 2.0);
            var labelBounds = AddStudioWrappedLabel(area, 0, labelTop, labelW, label, fontPx, lineH, false,
                199, 219, 212, 1.0, false, maxLines);
            TrackStudioContentWidth(area, labelBounds, _ => 0, cw => Math.Max(20, liveW(cw) - 70));
            var buttonBounds = ElementBounds.Fixed(w - 64, y, 64, 28);
            TrackStudioContentWidth(area, buttonBounds, cw => Math.Max(0, liveW(cw) - 64), _ => 64);
            area.Add(new VoxelButton(capi, value ? Lang.T("ON") : Lang.T("OFF"),
                () => { onToggle(); return true; },
                buttonBounds, VoxelButtonStyle.Normal, 12f, value));
            return rowH;
        }

        /// <summary>Numeric stepper (label, -/value/+, drag slider). Live drag updates the
        /// value label and calls onLive without saving or recomposing; commit (mouse up)
        /// runs onCommit once.</summary>
        private void AddStudioSliderRow(GuiElementContainer area, ref double y, double w, string label,
            double min, double max, double step, double value, Func<double, string> format,
            Action onMinus, Action onPlus, Action<double> onLive, Action<double> onCommit, double x = 0)
        {
            const double ctrlW = 29, valW = 48, gap = 4;
            double contentNow = StudioContentWidthNow(area);
            double widthOffset = contentNow > 0 ? w - contentNow : 0;
            Func<double, double> liveRowW = cw => Math.Max(1, cw + widthOffset);
            Func<double, double> liveLabelW = cw =>
                Math.Max(20, liveRowW(cw) - (ctrlW * 2 + valW + gap * 4));
            double labelW = Math.Max(20, w - (ctrlW * 2 + valW + gap * 4));
            double minusX = x + labelW + gap;
            double valX = minusX + ctrlW + gap;
            double plusX = valX + valW + gap;
            const double labelLineH = 17;
            int labelLines = Math.Max(1, MeasureStudioWrappedLines(label, labelW, 14));
            double labelH = labelLines * labelLineH;
            double rowH = Math.Max(28, labelH + 4);
            var labelBounds = AddStudioWrappedLabel(area, x, y + 4, labelW, label, 14, labelLineH, false,
                199, 219, 212, 1.0);
            TrackStudioContentWidth(area, labelBounds, _ => x, liveLabelW);
            var minusBounds = ElementBounds.Fixed(minusX, y, ctrlW, 28);
            TrackStudioContentWidth(area, minusBounds, cw => x + liveLabelW(cw) + gap, _ => ctrlW);
            area.Add(new VoxelButton(capi, "-", () => { onMinus(); return true; },
                minusBounds, VoxelButtonStyle.Normal, 15f));
            var valueBounds = ElementBounds.Fixed(valX, y + 4, valW, 20);
            TrackStudioContentWidth(area, valueBounds,
                cw => x + liveLabelW(cw) + gap + ctrlW + gap, _ => valW);
            var valueLabel = new DynamicLabelElement(capi, format(value), EnumTextOrientation.Center,
                valueBounds,
                UiFonts.Apply(CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)
                    .WithColor(new double[] { 1.0, 0.824, 0.6, 1 })));
            area.Add(valueLabel);
            var plusBounds = ElementBounds.Fixed(plusX, y, ctrlW, 28);
            TrackStudioContentWidth(area, plusBounds,
                cw => x + liveLabelW(cw) + gap + ctrlW + gap + valW + gap, _ => ctrlW);
            area.Add(new VoxelButton(capi, "+", () => { onPlus(); return true; },
                plusBounds, VoxelButtonStyle.Normal, 15f));
            y += rowH + 4;
            var sliderBounds = ElementBounds.Fixed(x, y, w, 20);
            TrackStudioContentWidth(area, sliderBounds, _ => x, liveRowW);
            area.Add(new VoxelSliderElement(capi, sliderBounds,
                min, max, step, value,
                v => { try { SetLabelText(valueLabel, format(v)); } catch { } onLive?.Invoke(v); },
                onCommit));
            y += 26;
        }

        private static void DrawStudioChip(Context ctx, ElementBounds b, string text)
        {
            double sc = GuiElement.scaled(1);
            VoxelTheme.FillBox(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight, 29, 48, 51, 0.95);
            VoxelTheme.SetColor(ctx, 92, 150, 136, 0.9);
            ctx.LineWidth = Math.Max(1, sc);
            ctx.Rectangle(b.drawX + sc, b.drawY + sc, b.InnerWidth - 2 * sc, b.InnerHeight - 2 * sc);
            ctx.Stroke();
            UiFonts.Select(ctx, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(13));
            string t = FitStudioText(ctx, text, b.InnerWidth - 20 * sc);
            var ext = ctx.TextExtents(t);
            VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
            DrawStudioText(ctx, t, b.drawX + 10 * sc, b.drawY + (b.InnerHeight - ext.Height) / 2.0);
        }

        private void AddStudioRootChip(GuiComposer comp, double x, double y, double w, double h, string text)
        {
            var b = ElementBounds.Fixed(x, y, w, h);
            comp.AddStaticCustomDraw(b, (ctx, s, bb) => DrawStudioChip(ctx, bb, text));
        }

        private void AddStudioSeparator(GuiElementContainer area, double x, double y, double w)
        {
            double contentNow = StudioContentWidthNow(area);
            double widthOffset = contentNow > 0 ? w - contentNow : 0;
            var bounds = ElementBounds.Fixed(x, y, w, 1);
            TrackStudioContentWidth(area, bounds, _ => x, cw => Math.Max(1, cw + widthOffset));
            area.Add(new GuiElementCustomDraw(capi, bounds, (ctx, s, b) =>
            {
                double sc = GuiElement.scaled(1);
                VoxelTheme.SetColor(ctx, 64, 81, 80, 0.9);
                ctx.LineWidth = Math.Max(1, sc);
                ctx.MoveTo(b.drawX, b.drawY + 0.5 * sc);
                ctx.LineTo(b.drawX + b.InnerWidth, b.drawY + 0.5 * sc);
                ctx.Stroke();
            }));
        }

        private bool OnOpenFolder()
        {
            string target = FolderTargetForTab(currentTab);
            try { System.Diagnostics.Process.Start("explorer.exe", target); }
            catch { }
            return true;
        }

        internal string FolderTargetForTab(int tab)
        {
            if (tab == 0) return ModPaths.Models;
            if (tab == 1) return ModPaths.Scripts;
            if (tab == 2) return ModPaths.MeshImports;
            if (tab == TAB_PIXELART || tab == 4) return GeneratorAssets.FolderPath("images");
            return ModPaths.Root;
        }

        private Dictionary<string, object> GeneratorParamStore(IShapeGenerator gen) =>
            ReferenceEquals(gen, pixelArtGen) ? EnsurePixelArtParams() : generatorParams;

        private static string GeneratorParamValueKey(object value)
        {
            if (value == null) return "null";
            if (value is string s) return "s" + s.Length.ToString(CultureInfo.InvariantCulture) + ":" + s;
            if (value is IFormattable formattable)
                return value.GetType().Name + ":" + formattable.ToString(null, CultureInfo.InvariantCulture);
            return value.GetType().Name + ":" + value;
        }

        private static string GeneratorParamSignature(IShapeGenerator gen, Dictionary<string, object> store)
        {
            var parts = new List<string>();
            var parameters = gen.Parameters ?? Array.Empty<ShapeParameter>();
            foreach (var p in parameters)
            {
                if (p == null) continue;
                object value = null;
                store?.TryGetValue(p.Id, out value);
                string id = p.Id ?? "";
                parts.Add(id.Length.ToString(CultureInfo.InvariantCulture) + ":" + id + "=" +
                    GeneratorParamValueKey(value));
            }
            return string.Join("|", parts);
        }

        private bool IsGeneratorPreviewCached(IShapeGenerator gen)
        {
            if (!generatorPreviewValid || !ReferenceEquals(generatorPreviewSource, gen) ||
                generatorPreviewLifecycleAt != generatorPreviewLifecycle) return false;
            var store = GeneratorParamStore(gen);
            return generatorPreviewParamSignature == GeneratorParamSignature(gen, store);
        }

        private void ResetGeneratorPreviewCacheOwner()
        {
            generatorPreviewValid = false;
            generatorPreviewSource = null;
            generatorPreviewParamSignature = null;
        }

        private void AdvanceGeneratorPreviewLifecycle()
        {
            generatorPreviewLifecycle++;
            ResetGeneratorPreviewCacheOwner();
        }

        private bool TryBuildGeneratedPreview(GeneratedShape shape, string modelName,
            out VoxelsStorage storage, out GenStats stats, out LoadedTexture preview, out string error,
            Func<VoxelsStorage, LoadedTexture> previewFactory = null, int maxFilledVoxels = 0,
            bool clearPaletteMapping = false)
        {
            storage = null;
            stats = null;
            preview = null;
            error = "";
            if (shape == null || shape.Voxels == null)
            {
                bool emptyLimit = maxFilledVoxels > 0;
                error = emptyLimit ? Lang.T("Generated shape is empty.") : "";
                return false;
            }
            if (maxFilledVoxels > 0)
            {
                int filled = 0;
                foreach (byte v in shape.Voxels)
                {
                    if (v == 0) continue;
                    if (++filled > maxFilledVoxels)
                    {
                        error = string.Format(CultureInfo.InvariantCulture,
                            Lang.T("The model has too many filled voxels; the VOX limit is {0}."),
                            maxFilledVoxels);
                        return false;
                    }
                }
                if (filled == 0)
                {
                    error = Lang.T("Generated shape is empty.");
                    return false;
                }
            }
            try
            {
                var built = VoxelArrayConverter.FromShape(shape, modelName ?? "vox_model");
                if (built == null || built.GetBlockCount() == 0)
                {
                    error = Lang.T("Generated shape is empty.");
                    return false;
                }
                if (clearPaletteMapping) built.MaterialMapping = new MaterialMapping();
                var builtPreview = previewFactory != null
                    ? previewFactory(built)
                    : ModelPreview.CreatePreviewTexture3D(capi, built, 384, genPreviewYaw,
                        genPreviewPitch, BuildGenPaletteOverride(built));
                if (builtPreview == null)
                {
                    error = Lang.T("The preview texture is empty.");
                    return false;
                }
                var builtStats = BuildGenStats(built);
                storage = built;
                stats = builtStats;
                preview = builtPreview;
                return true;
            }
            catch (Exception ex)
            {
                error = Lang.T("Could not build the preview: ") + Lang.T(ex.Message ?? "");
                return false;
            }
        }

        private void UpdateGeneratorPreview()
        {
            var gen = CurrentGen;
            if (gen == null)
            {
                generatorPreview?.Dispose();
                generatorPreview = null;
                genStats = null;
                cachedGeneratorStorage = null;
                ResetGeneratorPreviewCacheOwner();
                return;
            }
            var paramStore = GeneratorParamStore(gen);
            generatorPreviewSource = gen;
            generatorPreviewParamSignature = GeneratorParamSignature(gen, paramStore);
            generatorPreviewLifecycleAt = generatorPreviewLifecycle;
            generatorPreviewValid = true;

            string paletteSig = null;
            MaterialMapping newMapping = null;
            bool built = false;
            try
            {
                var shape = gen.Generate(paramStore);
                built = TryBuildGeneratedPreview(shape, gen.Name, out var newStorage,
                    out var newStats, out var newPreview, out _, storage =>
                    {
                        paletteSig = PaletteSignature(storage);
                        newMapping = storage.IsColored && genPickedMapping != null &&
                            !genPickedMapping.IsEmpty && !string.IsNullOrEmpty(genPickedSignature) &&
                            genPickedSignature == paletteSig
                            ? genPickedMapping : null;
                        if (storage.IsColored && newMapping != null)
                            storage.MaterialMapping = newMapping.Clone();
                        byte[][] paletteOverride = newMapping != null
                            ? BlockColorPicker.BuildPaletteOverride(capi, newMapping, storage.UsedPaletteIndices)
                            : null;
                        return ModelPreview.CreatePreviewTexture3D(capi, storage, 384,
                            genPreviewYaw, genPreviewPitch, paletteOverride);
                    });
                if (built)
                {
                    var oldPreview = generatorPreview;
                    generatorPreview = newPreview;
                    cachedGeneratorStorage = newStorage;
                    genPickedMapping = newMapping;
                    genPickedSignature = paletteSig;
                    genStats = newStats;
                    try { oldPreview?.Dispose(); } catch { }
                }
            }
            catch { built = false; }
            if (!built)
            {
                generatorPreview?.Dispose();
                generatorPreview = null;
                genStats = null;
                cachedGeneratorStorage = null;
            }
            UpdateStudioStatsUI(genStats);
        }

        /// <summary>
        /// Builds the palette override for the Generators preview from the
        /// current color picks (if any). Returns null when nothing's picked,
        /// which makes ModelPreview fall back to the .vox palette colors.
        /// </summary>
        private byte[][] BuildGenPaletteOverride(VoxelsStorage storage)
        {
            if (storage == null || !storage.IsColored ||
                genPickedMapping == null || genPickedMapping.IsEmpty)
                return null;
            string signature = PaletteSignature(storage);
            if (string.IsNullOrEmpty(genPickedSignature) || genPickedSignature != signature)
                return null;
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
            if (IsVoxStudioTab)
            {
                RebuildVoxPreviewTexture();
                return;
            }
            if (cachedGeneratorStorage == null) return;
            generatorPreview?.Dispose();
            generatorPreview = ModelPreview.CreatePreviewTexture3D(
                capi, cachedGeneratorStorage, 384, genPreviewYaw, genPreviewPitch,
                BuildGenPaletteOverride(cachedGeneratorStorage));
        }

        private void RefreshGeneratorPreviewView()
        {
            if (generatorPreview is GpuPreviewTexture gpu && !gpu.Disposed && !gpu.RenderFailed)
            {
                gpu.SetView(genPreviewYaw, genPreviewPitch);
                return;
            }
            RebuildGeneratorTextureOnly();
        }

        private void OnGenerate()
        {
            var gen = CurrentGen;
            if (gen == null) return;
            var paramStore = ReferenceEquals(gen, pixelArtGen) ? EnsurePixelArtParams() : generatorParams;

            try
            {
                var shape = gen.Generate(paramStore);
                if (shape == null || shape.Voxels == null)
                {
                    capi.ShowChatMessage("Generator returned empty result.");
                    return;
                }

                var storage = VoxelArrayConverter.FromShape(shape, gen.Name, gen.Name, paramStore);
                string paletteSig = PaletteSignature(storage);
                MaterialMapping verifiedMapping = null;
                if (genPickedMapping != null && !genPickedMapping.IsEmpty)
                {
                    if (storage != null && storage.GetBlockCount() > 0 && storage.IsColored
                        && !string.IsNullOrEmpty(genPickedSignature)
                        && genPickedSignature == paletteSig)
                        verifiedMapping = genPickedMapping.Clone();
                    else
                        genPickedMapping = null;
                }
                genPickedSignature = paletteSig;

                // Always save the .vox so it's persistent. Refresh the Models tab
                // listing so the new file appears next time it opens.
                string savedFname = null;
                try
                {
                    string path = ModPaths.UniqueModelPath(SanitizeFilename(gen.Name), out savedFname);
                    VoxFileWriter.Write(path, shape);
                    // Progress and autorestore key generated models by their actual saved .vox stem,
                    // while GeneratorName keeps the generator identity separate.
                    storage.SetFileName(ModPaths.StripVoxExtension(savedFname));

                    // Persist the verified mapping as a sidecar — same flow Copy mode uses.
                    // Loading the model from Models tab later skips the manual
                    // assignment dialog: colors arrive pre-mapped.
                    if (verifiedMapping != null)
                    {
                        string keyNoExt = ModPaths.StripVoxExtension(savedFname);
                        RegisterMappingForFile(keyNoExt, verifiedMapping);
                        capi.ShowChatMessage(
                            $"[AutoChisel] Created model: {savedFname} (with {verifiedMapping.AssignedCount} pre-mapped materials)");
                    }
                    else
                    {
                        capi.ShowChatMessage($"[AutoChisel] Created model: {savedFname}");
                    }
                    NotifyModelSaved();
                }
                catch (Exception e)
                {
                    capi.ShowChatMessage($"[AutoChisel] Create failed: {e.Message}");
                    return;
                }

                // SaveAndLoad: also hand the storage to the chisel flow and close
                // the browser. Default Save just leaves the dialog open.
                if (gen.Action == GeneratorAction.SaveAndLoad)
                {
                    if (storage == null || storage.GetBlockCount() == 0)
                    {
                        capi.ShowChatMessage("Generated shape is empty.");
                        return;
                    }
                    storage.MaterialMapping = verifiedMapping?.Clone() ?? new MaterialMapping();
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

        private bool TryGetSelectedSnapshot(int index, out string fileName, out int token,
            out VoxelsStorage storage)
        {
            fileName = null;
            token = 0;
            storage = null;
            if (index < 0 || index >= models.Count || index != selectedModelIndex) return false;
            var mi = models[index];
            if (mi.LoadFailed || stageLoader == null) return false;
            if (!stageLoader.TryGetReadySnapshot(mi.FileName, out token, out storage) || storage == null) return false;
            fileName = mi.FileName;
            return true;
        }

        private bool HasSelectedSnapshot(int index) =>
            TryGetSelectedSnapshot(index, out _, out _, out _);

        private bool TryTakeSnapshot(string fileName, int token, out VoxelsStorage ready)
        {
            ready = null;
            return stageLoader != null && stageLoader.TryTakeSnapshot(fileName, token, out ready)
                && ready != null;
        }

        private void DeliverSelectedModel(string fileName, MaterialMapping mapping, VoxelsStorage ready)
        {
            VoxelFxOverlay.PlayCarve(capi, bgBounds);
            TryClose();
            onModelSelected?.Invoke(fileName, mapping, ready);
        }

        private void CloseChildDialogs()
        {
            var material = openMaterialDialog;
            openMaterialDialog = null;
            var preview = openPreviewDialog;
            openPreviewDialog = null;
            try { material?.TryClose(); } catch { }
            try { preview?.TryClose(); } catch { }
            try { material?.ReleaseStorage(); } catch { }
            try { preview?.ReleaseStorage(); } catch { }
        }

        private bool OnSelectModel(int index)
        {
            if (!TryGetSelectedSnapshot(index, out var fileName, out var token, out _)) return false;
            if (!TryTakeSnapshot(fileName, token, out var ready)) return false;
            var mi = models[index];
            DeliverSelectedModel(fileName, mi.MaterialMapping, ready);
            return true;
        }

        /// <summary>
        /// Opens a read-only 3D preview window for the selected model. Used for
        /// mono-color models that have no palette to assign — players still want
        /// to inspect the shape before loading.
        /// </summary>
        private void OpenModelPreview(int index)
        {
            if (!TryGetSelectedSnapshot(index, out var fileName, out var token, out var previewStorage)) return;
            if (previewStorage.GetBlockCount() == 0) return;
            var mi = models[index];
            CloseChildDialogs();
            VoxelFxOverlay.PlayCarve(capi, bgBounds);

            ModelPreviewDialog dlg = null;
            dlg = new ModelPreviewDialog(capi, fileName, previewStorage,
                onLoadRequested: () =>
                {
                    bool taken = TryTakeSnapshot(fileName, token, out var ready);
                    if (ReferenceEquals(openPreviewDialog, dlg)) openPreviewDialog = null;
                    dlg?.TryClose();
                    dlg?.ReleaseStorage();
                    if (taken) DeliverSelectedModel(fileName, mi.MaterialMapping, ready);
                });
            openPreviewDialog = dlg;
            dlg.TryOpen();
        }

        private void ApplyModelMapping(int index, ModelInfo mi, VoxelsStorage snapshot, MaterialMapping updated, int token)
        {
            mi.MaterialMapping = updated;
            sessionMaterialMappings[mi.FileName] = updated.Clone();
            SavePersistedMappings();
            mi.MappingRevision++;
            mi.StatsLoaded = true;
            mi.LoadFailed = false;
            snapshot.MaterialMapping = updated.Clone();
            StartModelEstimate(mi, snapshot, false);
            AdvanceEstimate(ref mi.PendingEstimate);
            RefreshStageTexture(token, mi.FileName);
            mi.InvalidatePreview();
            gallery?.Invalidate(index);
            UpdateSelectedDetailsUI();
        }

        private void OpenMaterialAssignment(int index)
        {
            if (!TryGetSelectedSnapshot(index, out var fileName, out var token, out var previewStorage)) return;
            var mi = models[index];
            if (!mi.IsColored || mi.UsedPaletteIndices == null || mi.Palette == null) return;

            CloseChildDialogs();
            VoxelFxOverlay.PlayCarve(capi, bgBounds);
            MaterialAssignmentDialog dlg = null;
            dlg = new MaterialAssignmentDialog(capi, fileName, mi.UsedPaletteIndices,
                mi.Palette, mi.MaterialMapping, updated =>
                {
                    if (stageLoader == null
                        || !stageLoader.TryGetReadySnapshot(token, fileName, out var s) || s == null)
                        return;
                    ApplyModelMapping(index, mi, s, updated, token);
                }, previewStorage,
                onLoadRequested: () =>
                {
                    bool taken = TryTakeSnapshot(fileName, token, out var ready);
                    if (ReferenceEquals(openMaterialDialog, dlg)) openMaterialDialog = null;
                    dlg?.TryClose();
                    dlg?.ReleaseStorage();
                    if (taken) DeliverSelectedModel(fileName, mi.MaterialMapping, ready);
                });
            openMaterialDialog = dlg;
            dlg.TryOpen();
        }

        private void OpenMaterialPage(int index)
        {
            if (!TryGetSelectedSnapshot(index, out var fileName, out var token, out var previewStorage)) return;
            var mi = models[index];
            if (!mi.IsColored || mi.UsedPaletteIndices == null || mi.Palette == null || mi.UsedPaletteIndices.Count == 0)
            {
                OpenModelPreview(index);
                return;
            }

            CloseChildDialogs();
            if (browserPage == BrowserPage.Materials) CloseMaterialPage(skipSetup: true);
            studioGuideOpen = false;
            materialGuideOpen = false;
            materialReturnTab = currentTab;
            materialController = new MaterialWindowController(capi, fileName, mi.UsedPaletteIndices,
                mi.Palette, mi.MaterialMapping, updated =>
                {
                    if (stageLoader == null
                        || !stageLoader.TryGetReadySnapshot(token, fileName, out var s) || s == null)
                        return;
                    ApplyModelMapping(index, mi, s, updated, token);
                }, previewStorage,
                onLoadRequested: () =>
                {
                    bool taken = TryTakeSnapshot(fileName, token, out var ready);
                    CloseMaterialPage(skipSetup: true);
                    if (taken) DeliverSelectedModel(fileName, mi.MaterialMapping, ready);
                },
                onBack: () => CloseMaterialPage(),
                stageView: stageView);
            materialController.OnGuideRequested = OpenMaterialGuide;
            materialController.RefreshPreview();
            browserPage = BrowserPage.Materials;
            SetupDialog();
        }

        private void CloseMaterialPage(bool skipSetup = false)
        {
            if (browserPage != BrowserPage.Materials) return;
            materialGuideOpen = false;
            var c = materialController;
            if (c != null)
            {
                // Keep the shared pane width when returning on Apply, Cancel or Back.
                double width = splitterState.Clamp(c.PaneSplitter.LeftWidth);
                splitterState.LeftWidth = width;
                splitterState.TargetLeft = width;
                SharedUi.SavePaneRatio(capi, width);
            }
            materialController = null;
            materialElement = null;
            if (c != null)
            {
                if (pendingMaterialDispose != null && !ReferenceEquals(pendingMaterialDispose, c))
                    FlushPendingMaterialDispose();
                pendingMaterialDispose = c;
            }
            browserPage = BrowserPage.Tabs;
            currentTab = materialReturnTab;
            if (!skipSetup) SetupDialog();
        }

        private void OnCopyPage()
        {
            if (browserPage == BrowserPage.Materials) CloseMaterialPage(skipSetup: true);
            browserPage = BrowserPage.Copy;
            SetupDialog();
        }

        private void CloseCopyPage()
        {
            if (browserPage != BrowserPage.Copy) return;
            browserPage = BrowserPage.Tabs;
            SetupDialog();
        }

        private void OpenCopyFilenamePopup()
        {
            var popup = new TextInputPopup(capi, Lang.T("Filename (without extension)"), copyFilenameInput);
            popup.OnSave = text =>
            {
                copyFilenameInput = string.IsNullOrWhiteSpace(text) ? "copy" : text.Trim();
                SetupDialog();
            };
            popup.TryOpen();
        }

        private void BuildCopyPage(GuiComposer comp)
        {
            // Header card with the full instruction, wrapped instead of a long sheet.
            var header = ElementBounds.Fixed(0, MAIN_TOP, DLG_W, 112);
            comp.AddStaticCustomDraw(header, (ctx, s, b) =>
            {
                double sc = GuiElement.scaled(1);
                VoxelTheme.DrawInset(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight);
                VoxelTheme.FillBox(ctx, b.drawX + 2 * sc, b.drawY + 2 * sc, 3 * sc, b.InnerHeight - 4 * sc,
                    139, 228, 197, 0.85);
                UiFonts.SelectMono(ctx, FontWeight.Bold);
                ctx.SetFontSize(GuiElement.scaled(20));
                VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
                DrawStudioText(ctx, Lang.T("Copy world → voxel"), b.drawX + 18 * sc, b.drawY + 12 * sc);

                UiFonts.Select(ctx, FontWeight.Normal);
                ctx.SetFontSize(GuiElement.scaled(13));
                VoxelTheme.SetColor(ctx, 178, 200, 192, 0.9);
                DrawStudioLeftWrapped(ctx,
                    Lang.T("Select two world corners with empty hand: 1st RMB = corner A, 2nd RMB = corner B. While the cube is shown, RMB again resets to a new corner A. LMB anywhere on land (or the Done button on the top bar) confirms and stores the model in autochisel/models/. Only chisel blocks contribute voxels — stairs/slabs/regular blocks become empty space."),
                    b.drawX + 18 * sc, b.drawY + 44 * sc, b.InnerWidth - 36 * sc, 16 * sc, 4);
            });

            const double cardY = MAIN_TOP + 124;
            const double cardW = 312, cardH = 333, cardGap = 21;

            AddStudioCard(comp, 0, cardY, cardW, cardH, "1", "mouse", Lang.T("Copy"), null, 0);
            AddStudioRootChip(comp, 16, cardY + 84, cardW - 32, 48, Lang.T("RMB: corner 1"));
            AddStudioRootChip(comp, 16, cardY + 140, cardW - 32, 48, Lang.T("RMB: corner 2"));

            AddStudioCard(comp, cardW + cardGap, cardY, cardW, cardH, "2", "copy", Lang.T("Filename"),
                Lang.T("Filename (without extension)"), 152);
            string fileName = string.IsNullOrEmpty(copyFilenameInput) ? Lang.T("(click to edit)") : copyFilenameInput;
            if (fileName.Length > 24) fileName = fileName.Substring(0, 23) + "…";
            comp.AddVoxelButton(capi, fileName, () => { OpenCopyFilenamePopup(); return true; },
                ElementBounds.Fixed(cardW + cardGap + 16, cardY + 84, cardW - 32, 52),
                "copyName", VoxelButtonStyle.Normal, 15f, false, true, "copy", 20f);

            AddStudioCard(comp, 2 * (cardW + cardGap), cardY, cardW, cardH, "3", "cube",
                Lang.T("Start copy mode"),
                Lang.T("Closes this window and arms the in-world selector. A floating bar will appear on top."), 84);

            double footerY = FOOTER_TOP + (FOOTER_H - 45) / 2.0;
            string footerName = string.IsNullOrEmpty(copyFilenameInput) ? Lang.T("(click to edit)") : copyFilenameInput;
            if (footerName.Length > 24) footerName = footerName.Substring(0, 23) + "…";
            comp.AddVoxelButton(capi, Lang.T("Filename") + ": " + footerName,
                () => { OpenCopyFilenamePopup(); return true; },
                ElementBounds.Fixed(0, footerY, 330, 45), "copyFileFooter",
                VoxelButtonStyle.Normal, 14f, false, true, "copy", 20f);
            comp.AddVoxelButton(capi, Lang.T("Start copy mode"), () => { OnCopyStart(); return true; },
                ElementBounds.Fixed(DLG_W - 270, footerY, 270, 45), "copyStart",
                VoxelButtonStyle.Primary, 15f, false, true, "copy", 21f);
        }

        // ================================================================
        // Render (preview textures for Models tab)
        // ================================================================

        // Transparent margins and visible center of modicon.png (1024²).
        private const double LOGO_VISIBLE_LEFT = 84.0 / 1024.0;
        private const double LOGO_VISIBLE_TOP = 112.0 / 1024.0;
        private const double LOGO_VISIBLE_WIDTH = 794.0 / 1024.0;
        private const double LOGO_VISIBLE_HEIGHT = 781.0 / 1024.0;
        private const double LOGO_VISIBLE_CENTER_X = 481.0 / 1024.0;
        private const double LOGO_VISIBLE_CENTER_Y = 502.5 / 1024.0;

        internal readonly struct StudioLogoGeometry
        {
            public readonly double X, Y, Size;
            public StudioLogoGeometry(double x, double y, double size) { X = x; Y = y; Size = size; }
            public double VisibleX => X + LOGO_VISIBLE_CENTER_X * Size - LOGO_VISIBLE_WIDTH * Size / 2.0;
            public double VisibleY => Y + LOGO_VISIBLE_CENTER_Y * Size - LOGO_VISIBLE_HEIGHT * Size / 2.0;
            public double VisibleWidth => LOGO_VISIBLE_WIDTH * Size;
            public double VisibleHeight => LOGO_VISIBLE_HEIGHT * Size;
            public double VisibleCenterX => VisibleX + VisibleWidth / 2.0;
            public double VisibleCenterY => VisibleY + VisibleHeight / 2.0;
        }

        // Header title starts at drawX + 62*s and is centered at drawY + 31.5*s.
        // Keep the visible mark centered in the 62*s slot with a 60*s texture box,
        // giving a ~46.5×45.8 px visible mark at 100% GUI scale.
        internal static StudioLogoGeometry ComputeStudioLogoGeometry(double headerX, double headerY, double scale)
        {
            double box = 60.0 * scale;
            double x = headerX + 31.0 * scale - LOGO_VISIBLE_CENTER_X * box;
            double y = headerY + 31.5 * scale - LOGO_VISIBLE_CENTER_Y * box;
            return new StudioLogoGeometry(x, y, box);
        }

        public override void OnRenderGUI(float deltaTime)
        {
            PumpVoxMcpSetupWork();
            if (IsOpened()) PumpEstimates();
            EnsurePreviewFallbacks();
            if (needsRecompose && !pointerDown)
            {
                long n = capi.ElapsedMilliseconds;
                if (n - lastRecomposeMs >= RECOMPOSE_THROTTLE_MS)
                {
                    needsRecompose = false;
                    lastRecomposeMs = n;
                    SetupDialog();
                }
            }
            VoxelTheme.AnimateComposer(capi, SingleComposer, openStartMs, VoxelTheme.ChromeDurationMs);
            if (IsOpened() && browserPage == BrowserPage.Materials && materialController != null && !materialGuideOpen)
                MaterialWindowBlockSearch.Sync(SingleComposer, materialController, 72);
            base.OnRenderGUI(deltaTime);

            if (IsOpened() && bgBounds != null)
            {
                var logo = ComputeStudioLogoGeometry(
                    bgBounds.renderX + bgBounds.absPaddingX,
                    bgBounds.renderY + bgBounds.absPaddingY,
                    GuiElement.scaled(1));
                var logoTex = VoxelTheme.GetLogoTexture(capi, 64);
                if (logoTex != null && logoTex.TextureId != 0)
                {
                    capi.Render.Render2DTexturePremultipliedAlpha(logoTex.TextureId,
                        (float)logo.X, (float)logo.Y, (float)logo.Size, (float)logo.Size, 60f);
                }
                else
                {
                    double vx = logo.VisibleX, vy = logo.VisibleY;
                    double vw = logo.VisibleWidth, vh = logo.VisibleHeight;
                    capi.Render.RenderRectangle((float)vx, (float)vy, 60f, (float)vw, (float)vh,
                        VoxelTheme.Argb(16, 26, 28, 255));
                    capi.Render.RenderRectangle((float)(vx + vw * 0.16), (float)(vy + vh * 0.16), 61f,
                        (float)(vw * 0.68), (float)(vh * 0.68), VoxelTheme.Argb(139, 228, 197, 255));
                    capi.Render.RenderRectangle((float)(vx + vw * 0.32), (float)(vy + vh * 0.32), 62f,
                        (float)(vw * 0.36), (float)(vh * 0.36), VoxelTheme.Argb(36, 53, 57, 255));
                }
            }

            VoxelTheme.DrawRevealMask(capi, bgBounds, openStartMs);
        }

        // ================================================================
        // Lifecycle
        // ================================================================

        public override void OnGuiOpened()
        {
            base.OnGuiOpened();
            pointerDown = false;
            closingPlayed = false;
            openStartMs = capi.ElapsedMilliseconds;
            listStartMs = openStartMs;
            VoxelFxOverlay.Clear(capi);
            LoadFavorites();
            double savedPane = splitterState.Clamp(SharedUi.SavedPaneLeftWidth);
            splitterState.LeftWidth = savedPane;
            splitterState.TargetLeft = savedPane;
            LoadGenerators();
            studioGuideOpen = false;
            AdvanceGeneratorPreviewLifecycle();
            scrollOffsets.Clear();
            ResetStudioCatalogState();
            ScanFileList();
            SetupDialog();
            if (bgTickId != 0) capi.World.UnregisterGameTickListener(bgTickId);
            bgTickId = capi.World.RegisterGameTickListener(BackgroundComputeTick, 50);
        }

        public override bool TryClose()
        {
            if (!closingPlayed)
            {
                closingPlayed = true;
                VoxelFxOverlay.PlayScatter(capi, bgBounds);
            }
            return base.TryClose();
        }

        public override void OnGuiClosed()
        {
            pointerDown = false;
            CleanupVoxStudio(false);
            splitterState.Cancel();
            splitterElement = null;
            base.OnGuiClosed();
            if (bgTickId != 0)
            {
                capi.World.UnregisterGameTickListener(bgTickId);
                bgTickId = 0;
            }
            CloseChildDialogs();
            CancelStatsWorker();
            CancelStageLoad();
            DisposeStageResources();
            gallery?.DisposeCache();
            stageElement?.DisposeTextures();
            gallery = null;
            stageElement = null;
            studioCatalog?.DisposeCache();
            studioCatalog = null;
            studioRail?.DisposeCache();
            studioRail = null;
            ResetMaterialPageState();
            thinScrollbars.Clear();
            livePaneBounds.Clear();
            liveScrollPanes?.Clear();
            stageLoading = false;
            stageLoadFailed = false;
            generatorPreview?.Dispose();
            generatorPreview = null;
            importPreviewTexture?.Dispose();
            importPreviewTexture = null;
            cachedGeneratorStorage = null;
            genStats = null;
            cachedImportStorage = null;
            importStats = null;
            studioGuideOpen = false;
            AdvanceGeneratorPreviewLifecycle();
        }

        private void ResetMaterialPageState()
        {
            var c = materialController;
            materialController = null;
            materialElement = null;
            materialGuideOpen = false;
            if (c != null)
            {
                if (pendingMaterialDispose != null && !ReferenceEquals(pendingMaterialDispose, c))
                    FlushPendingMaterialDispose();
                pendingMaterialDispose = c;
            }
            FlushPendingMaterialDispose();
            if (browserPage == BrowserPage.Materials)
            {
                browserPage = BrowserPage.Tabs;
                currentTab = materialReturnTab;
            }
            else if (browserPage == BrowserPage.Copy)
            {
                browserPage = BrowserPage.Tabs;
            }
        }

        // ================================================================
        // Mouse interaction — drag inside the Import preview box rotates the
        // camera around the voxelized shape. Only regenerates the texture
        // (cheap) not the whole voxelization (expensive).
        // ================================================================

        public override void OnMouseDown(MouseEvent args)
        {
            if (args.Button == 0) pointerDown = true;
            if (IsOpened() && args.Button == 0 && splitterState.Dragging)
            {
                splitterState.Cancel();
                ApplyLivePaneLayout();
            }
            if (IsOpened() && args.Button == 0 && splitterElement != null &&
                splitterElement.BeginDrag(args.X, args.Y))
            {
                args.Handled = true;
                return;
            }
            if (currentTab == 0 && IsOpened() && args.Button == 0 && stageElement != null)
            {
                bool titleHit = stageElement.IsTitleHit(args.X, args.Y);
                if (TryHandleStageTitleClick(args.X, args.Y, titleHit, capi.ElapsedMilliseconds))
                {
                    args.Handled = true;
                    return;
                }
            }
            if ((currentTab == 2 || currentTab == TAB_PIXELART) && IsOpened() && args.Button == 0)
            {
                bool titleHit = studioPreview != null && studioPreview.IsTitleHit(args.X, args.Y);
                if (TryHandleStudioStageTitleClick(args.X, args.Y, titleHit, capi.ElapsedMilliseconds))
                {
                    args.Handled = true;
                    return;
                }
            }
            if (currentTab == 0 && IsOpened() && args.Button == 0 && stageBounds != null
                && IsInside(stageBounds, args.X, args.Y) && !IsStageControlPoint(args.X, args.Y))
            {
                stageDragging = true;
                stageDragStartX = args.X;
                stageDragStartY = args.Y;
                stageDragStartYaw = stageYaw;
                stageDragStartPitch = stagePitch;
                stageAutoSpin = false;
                stageSpinBtn?.SetActive(false);
                args.Handled = true;
                return;
            }
            if (currentTab == 2 && importPreviewBoxBounds != null && IsInside(importPreviewBoxBounds, args.X, args.Y)
                && !IsStudioControlPoint(args.X, args.Y))
            {
                importDragging = true;
                importDragStartX = args.X;
                importDragStartY = args.Y;
                importDragStartYaw = importPreviewYaw;
                importDragStartPitch = importPreviewPitch;
                args.Handled = true;
                return;
            }
            if (IsGeneratorTab && genPreviewBoxBounds != null && IsInside(genPreviewBoxBounds, args.X, args.Y)
                && !IsStudioControlPoint(args.X, args.Y))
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
            if (splitterState.Dragging)
            {
                splitterElement?.DragToScreen(args.X);
                ApplyLivePaneLayout();
                args.Handled = true;
                return;
            }
            splitterElement?.UpdateHover(args.X, args.Y);
            if (stageDragging)
            {
                double dx = args.X - stageDragStartX;
                double dy = args.Y - stageDragStartY;
                stageYaw = stageDragStartYaw + dx * 0.012;
                stagePitch = Math.Clamp(stageDragStartPitch + dy * 0.01, -1.48, 1.48);
                UpdateStageView(false);
                args.Handled = true;
                return;
            }
            if (importDragging)
            {
                SharedUi.ApplyPreviewDrag(ref importPreviewYaw, ref importPreviewPitch,
                    importDragStartYaw, importDragStartPitch,
                    args.X - importDragStartX, args.Y - importDragStartY);

                // Throttle texture rebuild to ~30 fps so heavy meshes don't lag the UI.
                if (TryThrottlePreviewDrag(ref importLastDragRebuildMs))
                    RefreshImportPreviewView();
                args.Handled = true;
                return;
            }
            if (genDragging)
            {
                SharedUi.ApplyPreviewDrag(ref genPreviewYaw, ref genPreviewPitch,
                    genDragStartYaw, genDragStartPitch,
                    args.X - genDragStartX, args.Y - genDragStartY);

                if (TryThrottlePreviewDrag(ref genLastDragRebuildMs))
                    RefreshGeneratorPreviewView();
                args.Handled = true;
                return;
            }
            base.OnMouseMove(args);
        }

        public override void OnMouseUp(MouseEvent args)
        {
            if (args.Button == 0) pointerDown = false;
            if (splitterState.Dragging)
            {
                splitterElement?.EndDrag(args.Button == 0);
                if (!splitterState.Dragging) ApplyLivePaneLayout();
                args.Handled = true;
                return;
            }
            if (stageDragging)
            {
                stageDragging = false;
                UpdateStageView(true);
                args.Handled = true;
                return;
            }
            if (importDragging)
            {
                importDragging = false;
                RefreshImportPreviewView();
                args.Handled = true;
                return;
            }
            if (genDragging)
            {
                genDragging = false;
                RefreshGeneratorPreviewView();
                args.Handled = true;
                return;
            }

            base.OnMouseUp(args);
        }

        public override bool CaptureAllInputs() =>
            IsOpened() && (splitterState.Dragging || browserPage != BrowserPage.Tabs ||
                SingleComposer?.GetTextInput("modelSearch")?.HasFocus == true ||
                MaterialWindowBlockSearch.IsFocused(SingleComposer));

        private bool HandleMaterialEscape()
        {
            if (materialController == null) return false;
            if (materialController.PaneSplitter.Dragging)
            {
                materialController.PaneSplitter.Cancel();
                materialController.Touch();
                return true;
            }
            if (MaterialWindowBlockSearch.IsFocused(SingleComposer))
            {
                SingleComposer?.UnfocusOwnElements();
                return true;
            }
            if (materialGuideOpen)
            {
                CloseMaterialGuide();
                return true;
            }
            materialController.HandleEscape();
            return true;
        }

        public override bool OnEscapePressed()
        {
            if (!IsOpened()) return base.OnEscapePressed();
            if (splitterState.Dragging)
            {
                splitterState.Cancel();
                ApplyLivePaneLayout();
                return true;
            }
            if (browserPage == BrowserPage.Materials && materialController != null)
                return HandleMaterialEscape();
            if (browserPage == BrowserPage.Copy)
            {
                CloseCopyPage();
                return true;
            }
            var focused = HasFocusedStudioTextInput();
            if (focused)
            {
                SingleComposer?.UnfocusOwnElements();
                return true;
            }
            if (studioGuideOpen && IsStudioGuideAvailable())
            {
                studioGuideOpen = false;
                SetupDialog(preserveCachedPreview: true);
                return true;
            }
            return base.OnEscapePressed();
        }

        public override void OnKeyDown(KeyEvent args)
        {
            if (IsOpened() && args.KeyCode == (int)GlKeys.F1)
            {
                if (browserPage == BrowserPage.Materials && materialController != null)
                {
                    if (MaterialGuideToggle())
                    {
                        args.Handled = true;
                        return;
                    }
                }
                else if (browserPage == BrowserPage.Tabs && IsStudioGuideAvailable() &&
                    !splitterState.Dragging && !HasFocusedStudioTextInput())
                {
                    guideToggle();
                    args.Handled = true;
                    return;
                }
            }
            if (IsOpened() && args.KeyCode == (int)GlKeys.Escape)
            {
                if (splitterState.Dragging)
                {
                    splitterState.Cancel();
                    ApplyLivePaneLayout();
                    args.Handled = true;
                    return;
                }
                if (browserPage == BrowserPage.Materials && materialController != null)
                {
                    HandleMaterialEscape();
                    args.Handled = true;
                    return;
                }
                if (browserPage == BrowserPage.Copy)
                {
                    CloseCopyPage();
                    args.Handled = true;
                    return;
                }
                var focused = HasFocusedStudioTextInput();
                if (focused)
                {
                    SingleComposer?.UnfocusOwnElements();
                    args.Handled = true;
                    return;
                }
                if (studioGuideOpen && IsStudioGuideAvailable())
                {
                    studioGuideOpen = false;
                    SetupDialog(preserveCachedPreview: true);
                    args.Handled = true;
                    return;
                }
            }
            if (IsOpened() && browserPage == BrowserPage.Materials && materialElement != null &&
                !MaterialWindowBlockSearch.IsFocused(SingleComposer))
            {
                materialElement.HandleKeyDown(capi, args);
                if (args.Handled) return;
            }
            base.OnKeyDown(args);
        }

        public override void OnKeyPress(KeyEvent args)
        {
            if (IsOpened() && browserPage == BrowserPage.Materials && materialController != null)
            {
                if (MaterialWindowBlockSearch.IsFocused(SingleComposer))
                {
                    base.OnKeyPress(args);
                    return;
                }
                if (materialElement != null && materialElement.HandleKeyPress(capi, args))
                    return;
            }
            base.OnKeyPress(args);
        }

        public override void OnMouseWheel(MouseWheelEventArgs args)
        {
            if (IsOpened() && browserPage != BrowserPage.Tabs)
            {
                if (browserPage == BrowserPage.Materials && materialGuideOpen && materialController != null &&
                    SharedGuide.ScrollAt("materials", capi.Input.MouseX, capi.Input.MouseY, args))
                    return;
                base.OnMouseWheel(args);
                return;
            }
            if (IsOpened())
            {
                double mx = capi.Input.MouseX, my = capi.Input.MouseY;
                if (studioGuideOpen && IsStudioGuideAvailable() &&
                    SharedGuide.ScrollAt(CurrentGuideKey(), mx, my, args))
                    return;
                if (studioRail != null && IsInside(studioRail.Bounds, mx, my))
                {
                    studioRail.ScrollByWheel(args.delta);
                    args.SetHandled(true);
                    return;
                }
                if (studioCatalog != null && studioCatalog.IsPositionInside((int)Math.Floor(mx), (int)Math.Floor(my)))
                {
                    studioCatalog.ScrollByWheel(args.delta);
                    args.SetHandled(true);
                    return;
                }
                double step = -Math.Sign(args.delta) * 60 * GuiElement.scaled(1);
                bool inStudioDetail = studioDetailBounds != null && IsInside(studioDetailBounds, mx, my);
                if (currentTab == 2 && inStudioDetail)
                {
                    ScrollStudioBy("import-params", "import-params-bar", step);
                    args.SetHandled(true);
                    return;
                }
                if (currentTab == 4 && inStudioDetail)
                {
                    ScrollStudioBy("vox-params", "vox-params-bar", step);
                    args.SetHandled(true);
                    return;
                }
                if (IsGeneratorTab && inStudioDetail)
                {
                    if (!(currentTab != TAB_PIXELART && selectedGenerator < 0))
                        ScrollStudioBy("gen-params", "gen-params-bar", step);
                    else
                        ScrollStudioBy("gen-gallery-info", "gen-gallery-info-bar", step);
                    args.SetHandled(true);
                    return;
                }
                if (IsGeneratorTab && currentTab != TAB_PIXELART && selectedGenerator < 0 &&
                    genLandingPanelBounds != null && IsInside(genLandingPanelBounds, mx, my))
                {
                    ScrollStudioBy("gen-gallery-ai", "gen-gallery-ai-bar", step);
                    args.SetHandled(true);
                    return;
                }
                if (currentTab == 3 && settingsPageBounds != null && IsInside(settingsPageBounds, mx, my))
                {
                    ScrollStudioBy("settings-page", "settings-page-bar", step);
                    args.SetHandled(true);
                    return;
                }
                if ((IsGeneratorTab || currentTab == 2) && studioStageBounds != null
                    && IsInside(studioStageBounds, mx, my) && !IsStudioControlPoint(mx, my))
                {
                    ZoomStudio(args.delta > 0 ? 0.1 : -0.1);
                    args.SetHandled(true);
                    return;
                }
                if (currentTab == 0)
                {
                    if (gallery != null && gallery.IsMouseOver())
                    {
                        gallery.ScrollBy(step);
                        args.SetHandled(true);
                        return;
                    }
                    if (stageBounds != null && IsInside(stageBounds, mx, my)
                        && !IsStageControlPoint(mx, my))
                    {
                        ZoomStage(args.delta > 0 ? 0.1 : -0.1);
                        args.SetHandled(true);
                        return;
                    }
                }
            }
            base.OnMouseWheel(args);
        }

        private bool IsStageControlPoint(double x, double y) =>
            IsStageControlPointIn(stageBounds, x, y, PaneRightW, STAGE_H);

        private static void ClampPitch(ref double p)
        {
            if (p >  Math.PI / 2 - 0.05) p =  Math.PI / 2 - 0.05;
            if (p < -Math.PI / 2 + 0.05) p = -Math.PI / 2 + 0.05;
        }

        private static bool IsInside(ElementBounds b, double x, double y) => SharedUi.Contains(b, x, y);

        // Discrete steps for the Palette-colors stepper. Mostly powers of two —
        // each step makes a clearly visible difference. 254 caps the .vox palette
        // (slot 255 reserved for default gray, slot 0 for empty).
        private static readonly int[] PALETTE_STEPS =
            { 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 254 };

        private static int PaletteStepIndex(int current)
        {
            int idx = 0;
            int bestDelta = Math.Abs(PALETTE_STEPS[0] - current);
            for (int i = 1; i < PALETTE_STEPS.Length; i++)
            {
                int d = Math.Abs(PALETTE_STEPS[i] - current);
                if (d < bestDelta) { bestDelta = d; idx = i; }
            }
            return idx;
        }

        private static int StepPaletteColors(int current, int dir)
        {
            // Find current's index, or the nearest step if current came from
            // outside the table (e.g. saved settings from an older version).
            int idx = PaletteStepIndex(current);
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
            CleanupVoxStudio(false);
            splitterState.Cancel();
            splitterElement = null;
            if (bgTickId != 0) capi.World.UnregisterGameTickListener(bgTickId);
            CloseChildDialogs();
            CancelStatsWorker();
            stageLoader?.Close();
            CancelStageLoad();
            DisposeStageResources();
            gallery?.DisposeCache();
            stageElement?.DisposeTextures();
            gallery = null;
            stageElement = null;
            studioCatalog?.DisposeCache();
            studioCatalog = null;
            studioRail?.DisposeCache();
            studioRail = null;
            ResetMaterialPageState();
            thinScrollbars.Clear();
            livePaneBounds.Clear();
            liveScrollPanes?.Clear();
            foreach (var m in models) m.PreviewTexture?.Dispose();
            generatorPreview?.Dispose();
            generatorPreview = null;
            importPreviewTexture?.Dispose();
            importPreviewTexture = null;
            base.Dispose();
        }
    }
}
