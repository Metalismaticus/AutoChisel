using System;
using System.Collections.Generic;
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
    /// <summary>Owns the single snapshot of the current gallery selection and runs at
    /// most one load at a time. New requests release the previous snapshot and cancel
    /// stale work so only the latest selection can be displayed or handed off.</summary>
    internal sealed class StageLoadCoordinator
    {
        internal sealed class Result
        {
            public int Token;
            public string FileName;
            public bool Failed;
        }

        private sealed class PendingRequest
        {
            public int Generation;
            public string FileName;
            public MaterialMapping Mapping;
            public CancellationTokenSource Cts;
        }

        private readonly Func<string, MaterialMapping, VoxelsStorage> loader;
        private readonly Func<VoxelsStorage, bool> surfacePreparer;
        private readonly object gate = new object();
        private PendingRequest pending;
        private CancellationTokenSource currentCts;
        private Result completed;
        private VoxelsStorage snapshot;
        private string snapshotFileName;
        private int snapshotToken;
        private int generation;
        private bool workerRunning;
        private bool closed;

        public StageLoadCoordinator(Func<string, MaterialMapping, VoxelsStorage> loader,
            Func<VoxelsStorage, bool> surfacePreparer = null)
        {
            this.loader = loader ?? throw new ArgumentNullException(nameof(loader));
            this.surfacePreparer = surfacePreparer ?? ModelBrowserDialog.PrepareStageSurface;
        }

        public int Request(string fileName, MaterialMapping mapping)
        {
            lock (gate)
            {
                if (closed) return 0;
                CancelLocked();
                var req = new PendingRequest
                {
                    Generation = generation,
                    FileName = fileName,
                    Mapping = mapping,
                    Cts = new CancellationTokenSource()
                };
                pending = req;
                currentCts = req.Cts;
                if (!workerRunning)
                {
                    workerRunning = true;
                    Task.Run(WorkerLoop);
                }
                return req.Generation;
            }
        }

        public Result Poll()
        {
            lock (gate)
            {
                var result = completed;
                completed = null;
                return result;
            }
        }

        public bool TryGetReadySnapshot(string expectedFileName, out int token, out VoxelsStorage storage)
        {
            lock (gate)
            {
                token = 0;
                storage = null;
                if (snapshot == null || snapshotToken == 0) return false;
                if (!string.Equals(snapshotFileName, expectedFileName, StringComparison.OrdinalIgnoreCase)) return false;
                token = snapshotToken;
                storage = snapshot;
                return true;
            }
        }

        public bool TryGetReadySnapshot(int expectedToken, string expectedFileName, out VoxelsStorage storage)
        {
            lock (gate)
            {
                storage = null;
                if (snapshot == null || snapshotToken != expectedToken) return false;
                if (!string.Equals(snapshotFileName, expectedFileName, StringComparison.OrdinalIgnoreCase)) return false;
                storage = snapshot;
                return true;
            }
        }

        public bool TryGetReadySnapshot(out VoxelsStorage storage)
        {
            lock (gate)
            {
                storage = snapshot;
                return snapshot != null;
            }
        }

        public bool TryTakeSnapshot(string expectedFileName, int expectedToken, out VoxelsStorage storage)
        {
            lock (gate)
            {
                storage = null;
                if (closed || snapshot == null || snapshotToken != expectedToken) return false;
                if (!string.Equals(snapshotFileName, expectedFileName, StringComparison.OrdinalIgnoreCase)) return false;
                storage = snapshot;
                snapshot = null;
                snapshotFileName = null;
                snapshotToken = 0;
                completed = null;
                generation++;
                return true;
            }
        }

        public void Cancel()
        {
            lock (gate) CancelLocked();
        }

        public void Close()
        {
            lock (gate)
            {
                closed = true;
                CancelLocked();
            }
        }

        private void CancelLocked()
        {
            generation++;
            completed = null;
            snapshot = null;
            snapshotFileName = null;
            snapshotToken = 0;
            if (pending != null)
            {
                var cts = pending.Cts;
                pending = null;
                if (ReferenceEquals(currentCts, cts)) currentCts = null;
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }
            if (currentCts != null)
            {
                try { currentCts.Cancel(); } catch { }
                currentCts = null;
            }
        }

        private void WorkerLoop()
        {
            while (true)
            {
                PendingRequest req;
                lock (gate)
                {
                    if (closed || pending == null)
                    {
                        workerRunning = false;
                        return;
                    }
                    req = pending;
                    pending = null;
                }

                bool failed = false;
                VoxelsStorage storage = null;
                try
                {
                    if (!req.Cts.IsCancellationRequested)
                    {
                        storage = loader(req.FileName, req.Mapping);
                        if (storage == null || storage.GetBlockCount() <= 0)
                        {
                            storage = null;
                            failed = true;
                        }
                        else if (!req.Cts.IsCancellationRequested)
                        {
                            // Warm the pure CPU surface for this exact snapshot before publishing it;
                            // GPU preview resources stay on the client thread.
                            if (!surfacePreparer(storage))
                            {
                                storage = null;
                                failed = true;
                            }
                        }
                        else failed = true;
                    }
                    else failed = true;
                }
                catch
                {
                    storage = null;
                    failed = true;
                }

                lock (gate)
                {
                    if (!closed && req.Generation == generation && !req.Cts.IsCancellationRequested)
                    {
                        if (failed || storage == null)
                        {
                            snapshot = null;
                            snapshotFileName = null;
                            snapshotToken = 0;
                            completed = new Result { Token = req.Generation, FileName = req.FileName, Failed = true };
                        }
                        else
                        {
                            snapshot = storage;
                            snapshotFileName = req.FileName;
                            snapshotToken = req.Generation;
                            completed = new Result { Token = req.Generation, FileName = req.FileName, Failed = false };
                        }
                    }
                    if (ReferenceEquals(currentCts, req.Cts)) currentCts = null;
                    try { req.Cts.Dispose(); } catch { }
                }
            }
        }
    }

    public partial class ModelBrowserDialog
    {
        private static readonly string[] STAT_ICONS = { "cube", "blocks", "hammer", "time" };
        private TooltipLayerElement tooltipLayer;

        internal sealed class PaletteSwatchInfo
        {
            public int Slot;
            public int Count;
            public byte[] Rgba;
            public string Material;
        }

        // shortcut: missing unit/tooltip keys in Lang.cs (owned elsewhere); move to Lang table when free.
        private static bool IsRussianUi()
        {
            try { return Lang.T("Voxels") != "Voxels"; }
            catch { return false; }
        }

        private static string UiText(string english, string russian) => IsRussianUi() ? russian : english;

        internal static string FormatDimensions(int sx, int sz, int sy) =>
            $"{sx} × {sz} × {sy} " + (IsRussianUi() ? "вокс." : "voxels");

        private static void SetLabelText(GuiElementStaticText label, string value)
        {
            if (label is DynamicLabelElement dynamicLabel) dynamicLabel.SetText(value);
            else label?.SetValue(value ?? "");
        }

        private sealed class DynamicLabelElement : GuiElementStaticText
        {
            private readonly ICoreClientAPI capi;
            private readonly EnumTextOrientation orientation;
            private readonly bool singleLineZoom;
            private LoadedTexture tex;
            private bool dirty = true;
            private int texW, texH;

            public DynamicLabelElement(ICoreClientAPI capi, string text, EnumTextOrientation orientation,
                ElementBounds bounds, CairoFont font, bool singleLineZoom = false)
                : base(capi, text ?? "", orientation, bounds, font)
            {
                this.capi = capi;
                this.orientation = orientation;
                this.singleLineZoom = singleLineZoom;
            }

            public void SetText(string value)
            {
                value ??= "";
                if (text == value) return;
                text = value;
                dirty = true;
            }

            // Static text elements are baked once by GuiComposer; draw live text here instead.
            public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
            {
                Bounds.CalcWorldBounds();
            }

            public override void RenderInteractiveElements(float deltaTime)
            {
                if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1) return;
                int w = Math.Max(1, (int)Math.Ceiling(Bounds.OuterWidth));
                int h = Math.Max(1, (int)Math.Ceiling(Bounds.OuterHeight));
                if (tex == null || dirty || texW != w || texH != h)
                {
                    using var surface = new ImageSurface(Format.ARGB32, w, h);
                    using (var ctx = new Context(surface))
                    {
                        if (singleLineZoom)
                            SharedUi.DrawZoomPercent(ctx, w / 2.0, h / 2.0, text, GuiElement.scaled(1));
                        else
                        {
                            Font.SetupContext(ctx);
                            textUtil.AutobreakAndDrawMultilineTextAt(ctx, Font, text, 0, 0,
                                Math.Max(1, Bounds.InnerWidth), orientation);
                        }
                    }
                    surface.Flush();
                    if (tex == null) tex = new LoadedTexture(capi);
                    capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref tex);
                    texW = w; texH = h; dirty = false;
                }
                if (tex != null && tex.TextureId != 0)
                    capi.Render.Render2DTexturePremultipliedAlpha(tex.TextureId,
                        (float)Bounds.renderX, (float)Bounds.renderY,
                        (float)Bounds.OuterWidth, (float)Bounds.OuterHeight, 50f);
            }

            public override void Dispose()
            {
                try { tex?.Dispose(); } catch { }
                tex = null;
                base.Dispose();
            }
        }

        private ModelInfo SelectedModel
        {
            get
            {
                if (selectedModelIndex < 0 || selectedModelIndex >= models.Count) return null;
                return models[selectedModelIndex];
            }
        }

        public bool ConsumesHotkeyInput =>
            IsOpened() && (splitterState.Dragging || browserPage != BrowserPage.Tabs ||
                SingleComposer?.GetTextInput("modelSearch")?.HasFocus == true ||
                SingleComposer?.GetTextInput("materialSearch")?.HasFocus == true);

        private void LoadFavorites()
        {
            if (favoritesLoaded) return;
            favoritesLoaded = true;
            foreach (var name in CatalogFilters.LoadFavorites(ModPaths.FavoritesFile,
                err => capi.Logger.Warning("[AutoChisel] Failed to load favorites: " + err)))
                favorites.Add(name);
        }

        private void SaveFavorites()
        {
            // Save the persisted set plus names that exist in the scanned list,
            // so removing a model from disk does not silently erase its favorite.
            CatalogFilters.SaveFavorites(ModPaths.FavoritesFile, favorites,
                err => capi.Logger.Warning("[AutoChisel] Failed to save favorites: " + err));
        }

        private void ToggleFavorite(int modelIndex)
        {
            if (modelIndex < 0 || modelIndex >= models.Count) return;
            var m = models[modelIndex];
            if (!favorites.Remove(m.FileName)) favorites.Add(m.FileName);
            SaveFavorites();
            m.InvalidatePreview();
            gallery?.Invalidate(modelIndex);
            if (onlyFavorites) RefreshVisibleModels(false);
        }

        private void RefreshVisibleModels(bool resetScroll)
        {
            visibleModels = CatalogFilters.FilterAndSort(models, searchQuery, onlyFavorites,
                m => favorites.Contains(m.FileName), sortDescending, m => m.FileName);

            if (resetScroll) gallery?.ResetScroll();
            gallery?.InvalidateMissing(visibleModels);
            UpdateCountLabel();

            if (selectedModelIndex >= 0 && !visibleModels.Any(m => m.Index == selectedModelIndex))
                ClearSelection();
            swatchStrip?.SetModel(SelectedModel);
        }

        private void UpdateCountLabel()
        {
            if (countLabel == null) return;
            try
            {
                string fmt = Lang.T("Shown {0} of {1}");
                SetLabelText(countLabel, string.Format(fmt, visibleModels.Count, models.Count));
            }
            catch { }
        }

        private void OnModelSearchChanged(string value)
        {
            string next = value ?? "";
            if (currentTab == 0)
            {
                if (next == searchQuery) return;
                searchQuery = next;
                RefreshVisibleModels(true);
                return;
            }
            if (browserPage == BrowserPage.Tabs && (currentTab == 1 || currentTab == 2 || currentTab == TAB_PIXELART || currentTab == 4))
            {
                string scope = CatalogScopeForTab(currentTab);
                var filter = GetCatalogFilter(scope);
                if ((filter.Query ?? "") == next) return;
                filter.Query = next;
                studioCatalog?.RefreshFiltering();
                UpdateStudioCatalogCountLabel();
            }
        }

        private string CatalogScopeForTab(int tab)
        {
            if (tab == TAB_PIXELART) return "pixelart";
            if (tab == 2) return "import";
            if (tab == 4) return "voxstudio";
            return "generators";
        }

        private bool OnToggleFavoritesFilter()
        {
            onlyFavorites = !onlyFavorites;
            favFilterBtn?.SetActive(onlyFavorites);
            RefreshVisibleModels(true);
            return true;
        }

        private void OnToggleSort()
        {
            sortDescending = !sortDescending;
            sortBtn?.SetActive(sortDescending);
            RefreshVisibleModels(true);
        }

        private void SelectModelFromGallery(int modelIndex)
        {
            if (modelIndex < 0 || modelIndex >= models.Count) return;
            var m = models[modelIndex];
            if (m.LoadFailed) return;
            if (modelIndex == selectedModelIndex && !stageLoadFailed) return;
            selectedModelIndex = modelIndex;
            CloseChildDialogs();
            stageAutoSpin = false;
            stageSpinBtn?.SetActive(false);
            stageDragging = false;
            stageYaw = SceneProjection.DefaultStageYaw; stagePitch = SceneProjection.DefaultStagePitch; stageZoom = 1.0;
            StartStageLoad(m);
            UpdateSelectedDetailsUI();
            stageElement?.InvalidateOverlay();
        }

        private void ClearSelection()
        {
            CloseChildDialogs();
            selectedModelIndex = -1;
            CancelStageLoad();
            DisposeStageResources();
            stageLoading = false;
            stageLoadFailed = false;
            stageAutoSpin = false;
            stageSpinBtn?.SetActive(false);
            stageDragging = false;
            stageYaw = SceneProjection.DefaultStageYaw; stagePitch = SceneProjection.DefaultStagePitch; stageZoom = 1.0;
            UpdateSelectedDetailsUI();
            stageElement?.InvalidateOverlay();
        }

        private void UpdateSelectedDetailsUI()
        {
            UpdateStatsUI();
            swatchStrip?.SetModel(SelectedModel);
            stageElement?.InvalidateOverlay();
        }

        private void UpdateStatsUI()
        {
            if (browserPage != BrowserPage.Tabs || currentTab != 0 || studioGuideOpen) return;
            var m = SelectedModel;
            string[] values = new string[4];
            if (m == null || m.LoadFailed || !m.StatsLoaded)
            {
                string dash = m != null && m.LoadFailed ? Lang.T("Failed to load") : (m != null ? Lang.T("Loading…") : "—");
                for (int i = 0; i < 4; i++) values[i] = i == 0 ? dash : "—";
            }
            else
            {
                values[0] = m.TotalVoxels.ToString("N0");
                values[1] = m.BlockCount.ToString("N0");
                values[2] = m.ChiselOps < 0 ? "…" : ModelBrowserDialog.FormatChisels(m.ChiselsNeeded);
                values[3] = m.TimeEstimateSP ?? "—";
            }
            for (int i = 0; i < statValueTexts.Length; i++)
            {
                try { SetLabelText(statValueTexts[i], values[i]); } catch { }
            }
        }

        // Distinct material slots are preserved even when two slots share RGB;
        // interior fill is excluded from the visible voxel count of slot 0.
        internal static List<PaletteSwatchInfo> SelectPaletteSwatches(ModelInfo m)
        {
            if (m == null) return new List<PaletteSwatchInfo>();
            return SelectSwatches(m.UsedPaletteIndices, m.Palette, m.PaletteColorCounts,
                m.InteriorFilled, m.MaterialMapping);
        }

        internal static List<PaletteSwatchInfo> SelectStorageSwatches(VoxelsStorage storage)
        {
            if (storage == null) return new List<PaletteSwatchInfo>();
            return SelectSwatches(storage.UsedPaletteIndices, storage.Palette,
                ModelBrowserDialog.ComputePaletteSlotCounts(storage),
                storage.InteriorVoxelsFilled, storage.MaterialMapping);
        }

        private static List<PaletteSwatchInfo> SelectSwatches(IEnumerable<byte> usedIndices,
            byte[][] palette, int[] counts, int interiorFilled, MaterialMapping mapping)
        {
            var result = new List<PaletteSwatchInfo>();
            if (palette == null || usedIndices == null) return result;
            var seen = new HashSet<int>();
            foreach (byte b in usedIndices)
            {
                int slot = b;
                if (!seen.Add(slot)) continue;
                if (slot >= palette.Length) continue;
                byte[] p = palette[slot];
                if (p == null || p.Length < 3) continue;
                int count = counts != null && slot < counts.Length ? counts[slot] : 0;
                if (slot == 0 && interiorFilled > 0 && count > 0)
                    count = Math.Max(0, count - interiorFilled);
                string material = null;
                mapping?.Assignments?.TryGetValue((byte)slot, out material);
                result.Add(new PaletteSwatchInfo { Slot = slot, Count = count, Rgba = p, Material = material });
            }
            result.Sort((a, b) =>
            {
                int byCount = b.Count.CompareTo(a.Count);
                return byCount != 0 ? byCount : a.Slot.CompareTo(b.Slot);
            });
            if (result.Count > 5) result.RemoveRange(5, result.Count - 5);
            return result;
        }

        private bool OnPlaceInWorld()
        {
            var m = SelectedModel;
            if (m == null || m.LoadFailed || !m.StatsLoaded || !HasSelectedSnapshot(selectedModelIndex)) return false;
            return OnSelectModel(selectedModelIndex);
        }

        private bool OnMaterialsPressed()
        {
            var m = SelectedModel;
            if (m == null || m.LoadFailed || !m.StatsLoaded || !HasSelectedSnapshot(selectedModelIndex)) return false;
            if (m.IsColored && m.Palette != null && m.UsedPaletteIndices != null && m.UsedPaletteIndices.Count > 0)
            {
                OpenMaterialPage(selectedModelIndex);
                return true;
            }
            OpenModelPreview(selectedModelIndex);
            return true;
        }

        private void OnStageHome()
        {
            stageDragging = false;
            stageYaw = SceneProjection.DefaultStageYaw; stagePitch = SceneProjection.DefaultStagePitch; stageZoom = 1.0;
            UpdateStageView(true);
            stageElement?.InvalidateOverlay();
        }

        private bool OnStageSpinClick()
        {
            stageAutoSpin = !stageAutoSpin;
            stageSpinBtn?.SetActive(stageAutoSpin);
            return true;
        }

        private bool OnStageRulerClick()
        {
            stageView.ToggleRuler();
            stageRulerBtn?.SetActive(stageView.Ruler);
            stageElement?.InvalidateOverlay();
            return true;
        }

        private SceneBounds StageBounds()
        {
            var m = SelectedModel;
            if (m != null && m.StatsLoaded && !m.LoadFailed)
                return SceneBounds.FromDimensions(m.SizeX, m.SizeY, m.SizeZ);
            return default;
        }

        private double StageMaxZoomFor(double w, double h)
        {
            var bounds = StageBounds();
            if (!bounds.Valid || w <= 0 || h <= 0) return StageSceneRenderer.BaseStageMaxZoom;
            double baseSquare = StageSceneRenderer.BaseViewSquare(bounds, stageYaw, stagePitch, w, h);
            if (baseSquare <= 0) baseSquare = StageSceneRenderer.SquareSize(w, h, 1.0);
            return StageSceneRenderer.MaxZoom(bounds, baseSquare, GuiElement.scaled(1),
                StageSceneRenderer.BaseStageMaxZoom);
        }

        private double StageMaxZoom()
        {
            double s = GuiElement.scaled(1);
            return StageMaxZoomFor(PaneRightW * s, STAGE_H * s);
        }

        private void ReconcileStageZoom(double physicalW, double physicalH)
        {
            double maxZoom = StageMaxZoomFor(physicalW, physicalH);
            double zoom = Math.Clamp(stageZoom, 0.5, maxZoom);
            if (Math.Abs(zoom - stageZoom) <= 1e-9) return;
            stageZoom = zoom;
            stageElement?.InvalidateOverlay();
        }

        private void ZoomStage(double delta)
        {
            stageZoom = StageSceneRenderer.NextZoom(stageZoom, delta, 0.5, StageMaxZoom(),
                StageSceneRenderer.BaseStageMaxZoom);
            stageElement?.InvalidateOverlay();
        }

        private byte[][] stageColors;

        private void UpdateStageView(bool force = false)
        {
            if (stageTexture == null) return;
            if (stageTexture is GpuPreviewTexture gpu)
            {
                if (!gpu.RenderFailed && !gpu.Disposed)
                {
                    gpu.SetView(stageYaw, stagePitch);
                    return;
                }
                stageTexture = null;
                gpu.Dispose();
                force = true;
            }
            if (stageLoader == null || !stageLoader.TryGetReadySnapshot(out var snapshot)) return;
            long now = capi.ElapsedMilliseconds;
            if (!force && now - stageLastCpuRebuildMs < SharedUi.PreviewRebuildIntervalMs) return;
            stageLastCpuRebuildMs = now;
            var tex = ModelPreview.CreatePreviewTexture3D(capi, snapshot, 384, stageYaw, stagePitch, stageColors);
            if (tex == null) return;
            var old = stageTexture;
            stageTexture = tex;
            old?.Dispose();
        }

        private void CancelStageLoad()
        {
            stageLoader?.Cancel();
        }

        internal static VoxelsStorage LoadStageStorage(string fileName, MaterialMapping mapping)
        {
            var s = new VoxelsStorage(fileName);
            if (s.GetBlockCount() <= 0) return null;
            if (mapping != null && !mapping.IsEmpty)
                s.MaterialMapping = mapping.Clone();
            return s;
        }

        internal static bool PrepareStageSurface(VoxelsStorage storage)
        {
            if (storage == null) return false;
            var cache = ModelPreview.GetSurfaceInternal(storage);
            return cache != null && (cache.Count > 0 || (cache.Quads != null && cache.Quads.Length > 0));
        }

        private void StartStageLoad(ModelInfo m)
        {
            CancelStageLoad();
            DisposeStageResources();
            stageLoading = true;
            stageLoadFailed = false;
            MaterialMapping mapping = null;
            if (sessionMaterialMappings.TryGetValue(m.FileName, out var cached) && cached != null)
                mapping = cached.Clone();
            else if (m.MaterialMapping != null && !m.MaterialMapping.IsEmpty)
                mapping = m.MaterialMapping.Clone();
            stageLoader?.Request(m.FileName, mapping);
        }

        private void DisposeStageResources()
        {
            try { stageTexture?.Dispose(); } catch { }
            stageTexture = null;
            stageColors = null;
        }

        internal static LoadedTexture BuildStagePreviewTexture(ICoreClientAPI capi,
            StageLoadCoordinator coordinator, int token, string fileName, double yaw, double pitch)
            => BuildStagePreviewTexture(capi, coordinator, token, fileName, yaw, pitch, out _);

        private static LoadedTexture BuildStagePreviewTexture(ICoreClientAPI capi,
            StageLoadCoordinator coordinator, int token, string fileName, double yaw, double pitch, out byte[][] colors)
        {
            colors = null;
            if (coordinator == null
                || !coordinator.TryGetReadySnapshot(token, fileName, out var snapshot)
                || snapshot == null)
                return null;
            if (snapshot.MaterialMapping?.IsEmpty == false)
                colors = BlockColorPicker.BuildPaletteOverride(capi, snapshot.MaterialMapping, snapshot.UsedPaletteIndices);
            return ModelPreview.CreatePreviewTexture3D(capi, snapshot, 512, (float)yaw, (float)pitch, colors);
        }

        private void PumpStageQueue()
        {
            var latest = stageLoader?.Poll();
            if (latest == null) return;
            if (latest.Failed)
            {
                stageLoading = false;
                stageLoadFailed = true;
                stageElement?.InvalidateOverlay();
                return;
            }
            RefreshStageTexture(latest.Token, latest.FileName);
        }

        private void RefreshStageTexture(int token, string fileName)
        {
            try
            {
                var tex = BuildStagePreviewTexture(capi, stageLoader, token,
                    fileName, stageYaw, stagePitch, out stageColors);
                if (tex == null)
                {
                    stageLoading = false;
                    stageLoadFailed = true;
                }
                else
                {
                    stageTexture?.Dispose();
                    stageTexture = tex;
                    stageLoading = false;
                    stageLoadFailed = false;
                }
            }
            catch
            {
                stageLoading = false;
                stageLoadFailed = true;
            }
            stageElement?.InvalidateOverlay();
        }

        private void CancelStatsWorker()
        {
            foreach (var m in models)
            {
                m.PendingEstimate?.Dispose();
                m.PendingEstimate = null;
                m.PlacementVersion = -1;
            }
            try { statsCts?.Cancel(); } catch { }
            try { statsCts?.Dispose(); } catch { }
            statsCts = null;
            statsGeneration++;
            while (statsQueue.TryDequeue(out _)) { }
        }

        private void StartStatsWorker()
        {
            CancelStatsWorker();
            if (models.Count == 0) return;
            int gen = statsGeneration;
            bool snapshotCarve = carveMode;
            var cts = new CancellationTokenSource();
            statsCts = cts;
            var snapshot = new Dictionary<string, MaterialMapping>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in sessionMaterialMappings)
                if (kv.Value != null) snapshot[kv.Key] = kv.Value.Clone();
            var snapshotList = models.ToList();
            var snapshotRevisions = new int[snapshotList.Count];
            for (int i = 0; i < snapshotList.Count; i++)
                snapshotRevisions[i] = snapshotList[i].MappingRevision;
            Task.Run(() =>
            {
                for (int i = 0; i < snapshotList.Count; i++)
                {
                    if (cts.IsCancellationRequested) break;
                    var m = snapshotList[i];
                    snapshot.TryGetValue(m.FileName, out var cached);
                    var res = ComputeFileStats(m.FileName, cached, gen, m.Index, snapshotCarve, snapshotRevisions[i]);
                    if (cts.IsCancellationRequested) break;
                    statsQueue.Enqueue((gen, res));
                }
            });
        }

        private void DrainStatsResults()
        {
            int applied = 0;
            while (applied < 16 && statsQueue.TryDequeue(out var item))
            {
                if (item.Generation != statsGeneration) continue;
                var res = item.Result;
                if (res.PreserveSurroundings != carveMode) continue;
                if (res.Index < 0 || res.Index >= models.Count) continue;
                var m = models[res.Index];
                if (res.MappingRevision != m.MappingRevision) continue;
                m.StatsLoaded = true;
                m.LoadFailed = res.Failed;
                if (!res.Failed)
                {
                    m.TotalVoxels = res.TotalVoxels;
                    m.BlockCount = res.BlockCount;
                    m.ChiselOps = res.Ops;
                    m.ChiselsNeeded = ComputeChiselsNeeded(res.Ops);
                    m.SizeX = res.SizeX; m.SizeY = res.SizeY; m.SizeZ = res.SizeZ;
                    m.InteriorFilled = res.InteriorFilled;
                    try { m.TimeEstimateSP = FormatTime(ChiselConveyor.EstimateSeconds(capi, res.Ops)); }
                    catch { m.TimeEstimateSP = "…"; }
                    m.IsColored = res.IsColored;
                    m.UsedPaletteIndices = res.UsedIndices ?? new List<byte>();
                    m.Palette = res.Palette;
                    m.PaletteColorCounts = res.PaletteColorCounts;
                    if (res.Mapping != null && (m.MaterialMapping == null || m.MaterialMapping.IsEmpty))
                        m.MaterialMapping = res.Mapping;
                    m.PreviewPixels = res.Pixels;
                }
                m.InvalidatePreview();
                gallery?.Invalidate(res.Index);
                if (selectedModelIndex == res.Index)
                {
                    if (browserPage == BrowserPage.Tabs && currentTab == 0 && !studioGuideOpen
                        && !res.Failed && stageTexture == null && !stageLoading && !stageLoadFailed)
                        StartStageLoad(m);
                    UpdateSelectedDetailsUI();
                }
                else if (selectedModelIndex < 0 && currentTab == 0 && !res.Failed &&
                         visibleModels.Any(v => v.Index == res.Index))
                {
                    SelectModelFromGallery(res.Index);
                }
                applied++;
            }
        }

        private void PumpModelsTick()
        {
            DrainStatsResults();
            PumpStageQueue();
        }

        private void EnsurePreviewFallbacks()
        {
            if (GpuModelPreview.NeedsCpuFallback(stageTexture))
                UpdateStageView(true);
            if (GpuModelPreview.NeedsCpuFallback(generatorPreview))
                RebuildGeneratorTextureOnly();
            if (GpuModelPreview.NeedsCpuFallback(importPreviewTexture))
                RebuildImportTextureOnly();
            if (models == null) return;
            for (int i = 0; i < models.Count; i++)
            {
                var m = models[i];
                if (GpuModelPreview.NeedsCpuFallback(m.PreviewTexture))
                {
                    try { m.PreviewTexture.Dispose(); } catch { }
                    m.PreviewTexture = null;
                    if (m.PreviewPixels != null)
                        m.PreviewTexture = ModelPreview.UploadPreviewPixels(capi, m.PreviewPixels, 100);
                    m.InvalidatePreview();
                    gallery?.Invalidate(m.Index);
                }
            }
        }

        // ------------------------------------------------------------
        // Models tab layout
        // ------------------------------------------------------------

        private void RegisterTooltip(ElementBounds bounds, Func<string> text)
        {
            tooltipLayer?.AddTarget(bounds, text);
        }

        private void RegisterTooltip(ElementBounds bounds, Func<double, double, string> text)
        {
            tooltipLayer?.AddTarget(bounds, text);
        }

        private void BuildVoxelHeaderAndNav(GuiComposer comp, bool withNav = true)
        {
            var headerBounds = ElementBounds.Fixed(0, 0, DLG_W, 65);
            comp.AddStaticCustomDraw(headerBounds, (ctx, s, b) => DrawHeader(ctx, b));

            tooltipLayer?.Dispose();
            tooltipLayer = new TooltipLayerElement(capi, this, ElementBounds.Fixed(0, 0, DLG_W, CONTENT_H));
            comp.AddInteractiveElement(tooltipLayer, "stageTooltips");

            const double hb = 38, hy = 13;
            var copyBounds = ElementBounds.Fixed(DLG_W - 6 - hb * 4 - 18, hy, hb, hb);
            comp.AddVoxelButton(capi, "", () => { OnCopyPage(); return true; }, copyBounds,
                "hdrCopy", VoxelButtonStyle.Normal, 13f, false, true, "copy", 22f);
            RegisterTooltip(copyBounds, () => Lang.T("Copy"));
            var folderBounds = ElementBounds.Fixed(DLG_W - 6 - hb * 3 - 12, hy, hb, hb);
            comp.AddVoxelButton(capi, "", OnOpenFolder, folderBounds,
                "hdrFolder", VoxelButtonStyle.Normal, 13f, false, true, "folder", 22f);
            RegisterTooltip(folderBounds, () => Lang.T("Open Folder"));
            var settingsBounds = ElementBounds.Fixed(DLG_W - 6 - hb * 2 - 6, hy, hb, hb);
            comp.AddVoxelButton(capi, "", () => { SwitchTab(3); return true; }, settingsBounds,
                "hdrSettings", VoxelButtonStyle.Normal, 13f, browserPage == BrowserPage.Tabs && currentTab == 3, true, "gear", 22f);
            RegisterTooltip(settingsBounds, () => Lang.T("Settings"));
            var closeBounds = ElementBounds.Fixed(DLG_W - 6 - hb, hy, hb, hb);
            comp.AddVoxelButton(capi, "", () => TryClose(), closeBounds,
                "hdrClose", VoxelButtonStyle.Normal, 13f, false, true, "x", 22f);
            RegisterTooltip(closeBounds, () => UiText("Close", "Закрыть"));
            if (!withNav) return;

            const double navY = 72, navGap = 6;
            double tabW = (DLG_W - 4 * navGap) / 5.0;
            string[] tabKeys = { "tabModels", "tabGenerators", "tabImport", "tabPixel", "tabVoxStudio" };
            string[] tabText = { Lang.T("Models"), Lang.T("Generators"), Lang.T("Import Mesh"), Lang.T("Pixel Art"), Lang.T("VOX Studio") };
            string[] tabIcons = { "cube", "hammer", "import", "image", "cube" };
            int[] tabTargets = { 0, 1, 2, TAB_PIXELART, 4 };
            for (int i = 0; i < 5; i++)
            {
                int target = tabTargets[i];
                string label = tabText[i];
                var b = ElementBounds.Fixed(i * (tabW + navGap), navY, tabW, TAB_H - 4);
                comp.AddVoxelButton(capi, label, () => { SwitchTab(target); return true; },
                    b, tabKeys[i], VoxelButtonStyle.Normal, 16f,
                    (browserPage == BrowserPage.Tabs || browserPage == BrowserPage.Materials) && currentTab == target,
                    true, tabIcons[i], 20f);
                RegisterTooltip(b, () => label);
            }
        }

        private void BuildVoxelModelsTab(GuiComposer comp)
        {
            double footerY = FOOTER_TOP + (FOOTER_H - 45) / 2.0;
            if (studioGuideOpen)
            {
                asideBounds = null;
                stageBounds = null;
                statsBounds = null;
                AddStudioGuide(comp, "models", Lang.T("Models"), SharedGuide.ModelsTopics());
                AddModelsFooter(comp, footerY);
                return;
            }
            double leftW = PaneLeftWidth, rightX = PaneRightX, rightW = PaneRightW;
            asideBounds = ElementBounds.Fixed(0, MAIN_TOP, leftW, MAIN_H);
            statsBounds = ElementBounds.Fixed(rightX, MAIN_TOP + STAGE_H + 10, rightW, 90);
            stageBounds = ElementBounds.Fixed(rightX, MAIN_TOP, rightW, STAGE_H);

            comp.AddStaticCustomDraw(asideBounds, (ctx, s, b) =>
                VoxelTheme.DrawInset(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight));

            double sortX = Math.Max(10, leftW - 16 - 38);
            double favX = sortX - 5 - 38;
            double searchW = Math.Max(60, favX - 5 - 10);
            var searchBounds = ElementBounds.Fixed(10, MAIN_TOP + 10, searchW, 38);
            comp.AddTextInput(searchBounds, OnModelSearchChanged, UiFonts.Apply(CairoFont.TextInput()), "modelSearch");

            var favBounds = ElementBounds.Fixed(favX, MAIN_TOP + 10, 38, 38);
            favFilterBtn = new VoxelButton(capi, "", OnToggleFavoritesFilter, favBounds,
                VoxelButtonStyle.Normal, 13f, onlyFavorites, true, "star", 20f);
            comp.AddInteractiveElement(favFilterBtn, "favFilter");
            RegisterTooltip(favBounds, () => Lang.T("Favorites"));

            var sortBounds = ElementBounds.Fixed(sortX, MAIN_TOP + 10, 38, 38);
            sortBtn = new VoxelButton(capi, "", () => { OnToggleSort(); return true; }, sortBounds,
                VoxelButtonStyle.Normal, 13f, sortDescending, true, "sort", 20f);
            comp.AddInteractiveElement(sortBtn, "sortModels");
            RegisterTooltip(sortBounds, () => Lang.T("Sort"));

            var galleryBounds = ElementBounds.Fixed(10, MAIN_TOP + 57, Math.Max(80, leftW - 20), 365);
            gallery = new ModelGalleryElement(capi, this, galleryBounds);
            gallery.ScrollPosition = modelsGalleryScroll;
            comp.AddInteractiveElement(gallery, "modelGallery");

            var countBounds = ElementBounds.Fixed(10, MAIN_TOP + 428, Math.Max(80, leftW - 20), 18);
            countLabel = new DynamicLabelElement(capi, "", EnumTextOrientation.Center, countBounds,
                UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(new double[] { 0.698, 0.784, 0.753, 0.95 })));
            comp.AddInteractiveElement(countLabel, "modelCount");

            stageElement = new StagePreviewElement(capi, this, stageBounds);
            comp.AddInteractiveElement(stageElement, "stagePreview");

            double stageX = rightX, stageY = MAIN_TOP;
            var stageLayout = PreviewControlsLayout.ForStage(stageX, stageY, rightW, STAGE_H);
            double toolsX = stageLayout.ToolsX + 39;
            double toolsY = stageLayout.ToolsY;
            var rulerBounds = ElementBounds.Fixed(toolsX + 0 * 39, toolsY, 34, 33);
            stageRulerBtn = new VoxelButton(capi, "", OnStageRulerClick, rulerBounds,
                VoxelButtonStyle.Tool, 13f, stageView.Ruler, true, "ruler", 19f);
            comp.AddInteractiveElement(stageRulerBtn, "stageRuler");
            RegisterTooltip(rulerBounds, () => Lang.T("Ruler"));
            var spinBounds = ElementBounds.Fixed(toolsX + 1 * 39, toolsY, 34, 33);
            stageSpinBtn = new VoxelButton(capi, "", OnStageSpinClick, spinBounds,
                VoxelButtonStyle.Tool, 13f, stageAutoSpin, true, "rotate", 19f);
            comp.AddInteractiveElement(stageSpinBtn, "stageSpin");
            RegisterTooltip(spinBounds, () => Lang.T("Auto-spin"));
            var homeBounds = ElementBounds.Fixed(toolsX + 2 * 39, toolsY, 34, 33);
            comp.AddVoxelButton(capi, "", () => { OnStageHome(); return true; }, homeBounds,
                "stageHome", VoxelButtonStyle.Tool, 13f, false, true, "home", 19f);
            RegisterTooltip(homeBounds, () => Lang.T("Reset view"));

            double zoomY = stageLayout.ZoomY;
            double minusX = stageLayout.MinusX;
            var zoomMinusBounds = ElementBounds.Fixed(minusX, zoomY, 34, 33);
            comp.AddVoxelButton(capi, "-", () => { ZoomStage(-0.1); return true; }, zoomMinusBounds,
                "zoomMinus", VoxelButtonStyle.Tool, 18f, false, true);
            RegisterTooltip(zoomMinusBounds, () => UiText("Zoom out", "Отдалить"));
            var zoomPlusBounds = ElementBounds.Fixed(stageLayout.PlusX, zoomY, 34, 33);
            comp.AddVoxelButton(capi, "+", () => { ZoomStage(0.1); return true; }, zoomPlusBounds,
                "zoomPlus", VoxelButtonStyle.Tool, 18f, false, true);
            RegisterTooltip(zoomPlusBounds, () => UiText("Zoom in", "Приблизить"));

            comp.AddStaticCustomDraw(statsBounds, (ctx, s, b) => DrawStatsPanel(ctx, b));
            for (int i = 0; i < 4; i++)
            {
                double colW = rightW / 4.0;
                var vb = ElementBounds.Fixed(rightX + i * colW, MAIN_TOP + STAGE_H + 10 + 42, colW, 28);
                var vt = new DynamicLabelElement(capi, "—", EnumTextOrientation.Center, vb,
                    UiFonts.Apply(CairoFont.WhiteSmallishText().WithWeight(Cairo.FontWeight.Bold)
                        .WithColor(new double[] { 1.0, 0.796, 0.514, 1 })));
                statValueTexts[i] = vt;
                comp.AddInteractiveElement(vt, "statVal" + i);
            }

            AddModelsFooter(comp, footerY);
        }

        private void AddModelsFooter(GuiComposer comp, double footerY)
        {
            var guideBounds = ElementBounds.Fixed(0, footerY, 170, 45);
            comp.AddVoxelButton(capi,
                studioGuideOpen ? Lang.T("Close") : Lang.T("Guide"),
                () => guideToggle(), guideBounds, "guideOpen",
                VoxelButtonStyle.Normal, 18f, studioGuideOpen, true);
            RegisterTooltip(guideBounds, () => Lang.T("Guide"));
            var materialsBounds = ElementBounds.Fixed(183, footerY, 170, 45);
            comp.AddVoxelButton(capi, Lang.T("Materials"), OnMaterialsPressed, materialsBounds,
                "btnMaterials", VoxelButtonStyle.Normal, 18f, false, true, "palette", 22f);
            RegisterTooltip(materialsBounds, () => Lang.T("Materials"));
            var swatchBounds = ElementBounds.Fixed(366, FOOTER_TOP + (FOOTER_H - 29) / 2.0, 170, 29);
            swatchStrip = new SwatchStripElement(capi, this, swatchBounds);
            comp.AddInteractiveElement(swatchStrip, "modelSwatches");

            var placeBounds = ElementBounds.Fixed(DLG_W - 210, footerY, 210, 45);
            comp.AddVoxelButton(capi, Lang.T("Place in world"), OnPlaceInWorld, placeBounds,
                "btnPlace", VoxelButtonStyle.Primary, 18f, false, true, "cube", 22f);
            RegisterTooltip(placeBounds, () => Lang.T("Place in world"));
        }

        private static void DrawTextTop(Context ctx, string text, double x, double top)
        {
            var ext = ctx.TextExtents(text);
            ctx.MoveTo(x - ext.XBearing, top - ext.YBearing);
            ctx.ShowText(text);
        }

        private static string FitText(Context ctx, string text, double maxWidth)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var ext = ctx.TextExtents(text);
            if (ext.Width <= maxWidth) return text;
            string cut = text;
            while (cut.Length > 1 && ctx.TextExtents(cut + "…").Width > maxWidth)
                cut = cut.Substring(0, cut.Length - 1);
            return cut + "…";
        }

        // Localized dimension suffix must stay intact: shrink the font first, then
        // compress horizontally rather than ellipsis-truncating the unit.
        internal static void DrawFittedText(Context ctx, string text, double x, double top,
            double maxWidth, double basePx, bool centered)
        {
            if (string.IsNullOrEmpty(text) || maxWidth <= 1) return;
            double px = basePx;
            ctx.SetFontSize(px);
            var ext = ctx.TextExtents(text);
            while (ext.Width > maxWidth && px > 8)
            {
                px = Math.Max(8, px - 0.5);
                ctx.SetFontSize(px);
                ext = ctx.TextExtents(text);
            }
            double drawX = centered ? x - Math.Min(ext.Width, maxWidth) / 2.0 : x;
            if (ext.Width > maxWidth && ext.Width > 0)
            {
                ctx.Save();
                ctx.Translate(drawX, top);
                ctx.Scale(maxWidth / ext.Width, 1);
                DrawTextTop(ctx, text, 0, 0);
                ctx.Restore();
            }
            else DrawTextTop(ctx, text, drawX, top);
        }

        private static void DrawHeader(Context ctx, ElementBounds b)
        {
            double s = GuiElement.scaled(1);
            // Logo image is drawn in OnRenderGUI (texture); static title belongs here.
            UiFonts.SelectMono(ctx, FontWeight.Bold);
            ctx.SetFontSize(GuiElement.scaled(29));
            const string title = "AutoChisel";
            double x = b.drawX + 62 * s;
            double top = b.drawY + (65 * s - ctx.TextExtents(title).Height) / 2.0 - 1 * s;
            VoxelTheme.SetColor(ctx, 17, 31, 32, 0.95);
            DrawTextTop(ctx, title, x, top + 3 * s);
            VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
            DrawTextTop(ctx, title, x, top);
        }

        private void DrawStatsPanel(Context ctx, ElementBounds b)
        {
            double s = GuiElement.scaled(1);
            VoxelTheme.DrawInset(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight);
            double colW = b.InnerWidth / 4.0;
            string[] labels = { Lang.T("Voxels"), Lang.T("Blocks"), Lang.T("Chisel wear"), Lang.T("Time") };
            for (int i = 0; i < 4; i++)
            {
                double cx = b.drawX + colW * (i + 0.5);
                if (i > 0)
                {
                    double dx = b.drawX + colW * i;
                    VoxelTheme.FillBox(ctx, dx, b.drawY + 16 * s, Math.Max(1, s), b.InnerHeight - 32 * s, 64, 81, 80, 1);
                }
                UiFonts.Select(ctx, FontWeight.Normal);
                ctx.SetFontSize(GuiElement.scaled(13));
                var ext = ctx.TextExtents(labels[i]);
                double labelH = Math.Max(16 * s, ext.Height);
                double icon = 16 * s, gap = 6 * s;
                double maxTextW = Math.Max(12 * s, colW - 14 * s - icon - gap);
                string label = FitText(ctx, labels[i], maxTextW);
                ext = ctx.TextExtents(label);
                double total = icon + gap + ext.Width;
                double x0 = cx - total / 2.0;
                double top = b.drawY + 14 * s;
                VoxelIcons.Draw(ctx, STAT_ICONS[i], x0 + icon / 2.0, top + labelH / 2.0, icon, 139, 228, 197, 0.95);
                VoxelTheme.SetColor(ctx, 178, 200, 192, 1);
                DrawTextTop(ctx, label, x0 + icon + gap, top + (labelH - ext.Height) / 2.0);
            }
        }

        private const int GALLERY_MAX_CACHE = 12;

        private sealed class CardCacheEntry
        {
            public LoadedTexture Card;
            public LoadedTexture Thumb;
            public int Version;
            public long LastUsed;
        }

        private sealed class ModelGalleryElement : GuiElement
        {
            private readonly ICoreClientAPI capi;
            private readonly ModelBrowserDialog owner;
            private readonly Dictionary<int, CardCacheEntry> cache = new Dictionary<int, CardCacheEntry>();
            private double scrollPx;
            private int hoverIndex = -1;
            private int pressedIndex = -1;
            private bool pressedStar;
            private bool pressedTrash;
            private double pressScrollPx;
            private const double CardH = 137, Gap = 7, ScrollBarW = 10;

            public ModelGalleryElement(ICoreClientAPI capi, ModelBrowserDialog owner, ElementBounds bounds) : base(capi, bounds)
            {
                this.capi = capi;
                this.owner = owner;
            }

            public double ScrollPosition
            {
                get => scrollPx;
                set { scrollPx = Math.Max(0, value); ClampScroll(); }
            }
            public void ResetScroll() { scrollPx = 0; }
            public void ScrollBy(double deltaPx) { scrollPx += deltaPx; ClampScroll(); }
            public bool IsMouseOver() => Bounds.PointInside(capi.Input.MouseX, capi.Input.MouseY);

            public void Invalidate(int modelIndex)
            {
                if (cache.TryGetValue(modelIndex, out var e))
                {
                    try { e.Card?.Dispose(); e.Thumb?.Dispose(); } catch { }
                    cache.Remove(modelIndex);
                }
            }

            public void InvalidateAll()
            {
                foreach (int key in cache.Keys.ToList()) Invalidate(key);
            }

            public void InvalidateMissing(List<ModelInfo> visible)
            {
                if (cache.Count == 0) return;
                var keep = new HashSet<int>(visible.Select(v => v.Index));
                var drop = cache.Keys.Where(k => !keep.Contains(k)).ToList();
                foreach (var k in drop) Invalidate(k);
            }

            public void DisposeCache()
            {
                foreach (var e in cache.Values)
                {
                    try { e.Card?.Dispose(); e.Thumb?.Dispose(); } catch { }
                }
                cache.Clear();
            }

            private double CardWidth() => CatalogGrid.Measure(Bounds.OuterWidth,
                owner.visibleModels.Count, GuiElement.scaled(1), 0, 0, 0, Bounds.OuterHeight).CardW;

            private double ContentHeight() => CatalogGrid.Measure(Bounds.OuterWidth,
                owner.visibleModels.Count, GuiElement.scaled(1), 0, 0, 0, Bounds.OuterHeight).ContentH;

            private void ClampScroll()
            {
                scrollPx = CatalogGrid.ClampScroll(scrollPx, ContentHeight(), Bounds.OuterHeight);
            }

            public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
            {
                Bounds.CalcWorldBounds();
            }

            private CardCacheEntry EnsureEntry(ModelInfo m, int cardW, int cardH)
            {
                if (cache.TryGetValue(m.Index, out var e) && e.Version == m.PreviewVersion && e.Card != null)
                {
                    e.LastUsed = capi.ElapsedMilliseconds;
                    return e;
                }
                Invalidate(m.Index);
                e = new CardCacheEntry { Version = m.PreviewVersion, LastUsed = capi.ElapsedMilliseconds };
                using (var surface = new ImageSurface(Format.ARGB32, cardW, cardH))
                using (var ctx = new Context(surface))
                {
                    double s = GuiElement.scaled(1);
                    CatalogGrid.DrawCardChrome(ctx, cardW, cardH, s, 44, 61, 64);
                    CatalogGrid.DrawStar(ctx, cardW, s, owner.favorites.Contains(m.FileName));
                    CatalogGrid.DrawTrash(ctx, cardW, cardH, s);

                    if (m.PreviewPixels == null)
                    {
                        VoxelIcons.Draw(ctx, "cube", cardW / 2.0, 8 * s + 38 * s, 38 * s, 93, 127, 122, 0.5);
                    }

                    CatalogGrid.DrawCardTitle(ctx, m.FileName, cardW, s);
                    UiFonts.SelectMono(ctx, FontWeight.Normal);
                    ctx.SetFontSize(GuiElement.scaled(11));
                    VoxelTheme.SetColor(ctx, 178, 200, 192, 0.95);
                    if (m.LoadFailed || !m.StatsLoaded)
                    {
                        string status = m.LoadFailed ? Lang.T("Failed to load") : Lang.T("Loading…");
                        CatalogGrid.DrawCenteredTop(ctx, SharedUi.FitEllipsis(ctx, status, cardW - 10 * s), cardW, 107 * s);
                    }
                    else
                    {
                        DrawFittedText(ctx, FormatDimensions(m.SizeX, m.SizeZ, m.SizeY),
                            cardW / 2.0, 107 * s, cardW - 10 * s, GuiElement.scaled(11), true);
                    }

                    e.Card = new LoadedTexture(capi);
                    capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref e.Card);
                }
                if (m.PreviewPixels != null)
                {
                    try { e.Thumb = ModelPreview.UploadPreviewPixels(capi, m.PreviewPixels, 100); }
                    catch { e.Thumb = null; }
                }
                cache[m.Index] = e;
                return e;
            }

            private void PruneCache(HashSet<int> active)
            {
                if (cache.Count <= GALLERY_MAX_CACHE) return;
                var ordered = cache.OrderBy(kv => kv.Value.LastUsed).Select(kv => kv.Key).ToList();
                foreach (var k in ordered)
                {
                    if (cache.Count <= GALLERY_MAX_CACHE) break;
                    if (active.Contains(k)) continue;
                    Invalidate(k);
                }
            }

            private bool HitCard(double mouseX, double mouseY, out int modelIndex, out bool star, out bool trash)
            {
                modelIndex = -1; star = false; trash = false;
                if (!CatalogGrid.HitCard(mouseX, mouseY, Bounds.renderX, Bounds.renderY,
                    Bounds.OuterWidth, Bounds.OuterHeight, scrollPx, owner.visibleModels.Count,
                    GuiElement.scaled(1), 0, 0, out int listIdx, out star, out trash, out _)) return false;
                modelIndex = owner.visibleModels[listIdx].Index;
                return true;
            }

            public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
            {
                hoverIndex = HitCard(api.Input.MouseX, api.Input.MouseY, out int idx, out _, out _) ? idx : -1;
            }

            public override void OnMouseDownOnElement(ICoreClientAPI api, MouseEvent args)
            {
                if (args.Button != 0) return;
                if (HitCard(args.X, args.Y, out int idx, out bool star, out bool trash))
                {
                    pressedIndex = idx;
                    pressedStar = star;
                    pressedTrash = trash;
                    pressScrollPx = scrollPx;
                }
                else
                {
                    pressedIndex = -1;
                }
                args.Handled = true;
            }

            public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
            {
                bool inside = HitCard(args.X, args.Y, out int idx, out bool star, out bool trash);
                if (pressedIndex >= 0 && inside && idx == pressedIndex && Math.Abs(scrollPx - pressScrollPx) < 0.5)
                {
                    int hit = pressedIndex;
                    bool hitStar = star;
                    bool hitTrash = trash;
                    pressedIndex = -1;
                    if (star == pressedStar && trash == pressedTrash)
                    {
                        if (hitTrash) owner.RequestRemoveModel(hit);
                        else if (hitStar) owner.ToggleFavorite(hit);
                        else owner.SelectModelFromGallery(hit);
                    }
                    args.Handled = true;
                    return;
                }
                pressedIndex = -1;
                base.OnMouseUp(api, args);
            }

            public override void RenderInteractiveElements(float deltaTime)
            {
                var list = owner.visibleModels;
                ClampScroll();
                double s = GuiElement.scaled(1);
                double rx = Bounds.renderX, ry = Bounds.renderY, w = Bounds.OuterWidth, h = Bounds.OuterHeight;
                if (w <= 1 || h <= 1) return;
                double cardW = CardWidth(), cardH = CardH * s, gap = Gap * s, rowH = cardH + gap;
                int cw = Math.Max(1, (int)Math.Ceiling(cardW));
                int ch = Math.Max(1, (int)Math.Ceiling(cardH));

                capi.Render.GlScissor((int)rx, (int)(capi.Render.FrameHeight - ry - h), (int)Math.Ceiling(w), (int)Math.Ceiling(h));
                capi.Render.GlScissorFlag(true);
                var active = new HashSet<int>();
                int firstRow = Math.Max(0, (int)Math.Floor(scrollPx / rowH));
                int lastRow = Math.Min((list.Count + 1) / 2 - 1, (int)Math.Floor((scrollPx + h) / rowH));
                for (int row = firstRow; row <= lastRow; row++)
                {
                    for (int col = 0; col < 2; col++)
                    {
                        int listIdx = row * 2 + col;
                        if (listIdx >= list.Count) break;
                        var m = list[listIdx];
                        active.Add(m.Index);
                        var e = EnsureEntry(m, cw, ch);
                        if (e.Card == null || e.Card.TextureId == 0) continue;
                        double x = rx + col * (cardW + gap);
                        double y = ry - scrollPx + row * rowH;
                        bool hover = hoverIndex == m.Index;
                        bool pressed = pressedIndex == m.Index;
                        float b = pressed ? 1.08f : (hover ? 1.12f : 1f);
                        double shift = 0;
                        capi.Render.Render2DTexturePremultipliedAlpha(e.Card.TextureId,
                            (float)x, (float)(y + shift), (float)cardW, (float)cardH, 50f, new Vec4f(b, b, b, 1f));
                        if (e.Thumb != null && e.Thumb.TextureId != 0)
                        {
                            double tw = 79 * s, th = 77 * s;
                            capi.Render.Render2DTexturePremultipliedAlpha(e.Thumb.TextureId,
                                (float)(x + (cardW - tw) / 2.0), (float)(y + shift + 8 * s),
                                (float)tw, (float)th, 50.5f);
                        }
                        if (owner.selectedModelIndex == m.Index)
                        {
                            int bc = VoxelTheme.Argb(119, 211, 178, 255);
                            float bw = (float)(2 * s);
                            VoxelTheme.FillRect(capi, (float)x, (float)y, (float)cardW, bw, bc, 51f);
                            VoxelTheme.FillRect(capi, (float)x, (float)(y + cardH - bw), (float)cardW, bw, bc, 51f);
                            VoxelTheme.FillRect(capi, (float)x, (float)y, bw, (float)cardH, bc, 51f);
                            VoxelTheme.FillRect(capi, (float)(x + cardW - bw), (float)y, bw, (float)cardH, bc, 51f);
                        }
                    }
                }
                capi.Render.GlScissorFlag(false);

                CatalogGrid.DrawThinScrollbar(capi, rx + w, ry, h, ContentHeight(), h, scrollPx, s, 52f, 53f, 1);
                PruneCache(active);
            }
        }

        private sealed class StagePreviewElement : GuiElement
        {
            private readonly ICoreClientAPI capi;
            private readonly ModelBrowserDialog owner;
            private LoadedTexture sceneTex, overlayTex;
            private bool sceneDirty = true, overlayDirty = true;
            private int sceneW, sceneH, sceneModelIndex = -1;
            private bool sceneStatsLoaded, sceneLoaded, sceneRuler;
            private StageGroundMode sceneGround;
            private SceneBounds sceneBounds;
            private StageSceneParams sceneParams;
            private double sceneZoom = double.NaN, sceneYaw = double.NaN, scenePitch = double.NaN;
            private int overlayW, overlayH;
            private double titleHitW;
            private long lastSpinMs = 0;

            public StagePreviewElement(ICoreClientAPI capi, ModelBrowserDialog owner, ElementBounds bounds) : base(capi, bounds)
            {
                this.capi = capi;
                this.owner = owner;
            }

            public void InvalidateOverlay()
            {
                overlayDirty = true;
                sceneDirty = true;
            }

            public void DisposeTextures()
            {
                try { sceneTex?.Dispose(); overlayTex?.Dispose(); } catch { }
                sceneTex = overlayTex = null;
                overlayDirty = true;
                sceneDirty = true;
                sceneModelIndex = -1;
                sceneZoom = double.NaN;
                titleHitW = 0;
            }

            internal bool IsTitleHit(double screenX, double screenY)
            {
                if (owner.SelectedModel == null || titleHitW <= 0) return false;
                double s = GuiElement.scaled(1);
                double lx = screenX - Bounds.renderX;
                double ly = screenY - Bounds.renderY;
                return lx >= 12 * s && lx <= 19 * s + titleHitW && ly >= 10 * s && ly <= 45 * s;
            }

            public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
            {
                Bounds.CalcWorldBounds();
                sceneDirty = true;
                overlayDirty = true;
            }

            private static bool SameBounds(SceneBounds a, SceneBounds b) =>
                a.MinX == b.MinX && a.MaxX == b.MaxX && a.MinY == b.MinY && a.MaxY == b.MaxY
                && a.MinZ == b.MinZ && a.MaxZ == b.MaxZ;

            private void EnsureScene(int w, int h)
            {
                var m = owner.SelectedModel;
                bool stats = m != null && m.StatsLoaded && !m.LoadFailed;
                SceneBounds bounds = stats ? SceneBounds.FromDimensions(m.SizeX, m.SizeY, m.SizeZ) : default;
                bool loaded = stats && bounds.Valid;
                var ground = owner.stageView.Ground;
                bool ruler = owner.stageView.Ruler;
                var scene = new StageSceneParams
                {
                    Bounds = bounds, Yaw = owner.stageYaw, Pitch = owner.stagePitch,
                    Zoom = owner.stageZoom, Ground = ground, Ruler = ruler, Loaded = loaded
                };
                sceneParams = scene;
                if (!sceneDirty && sceneTex != null && sceneW == w && sceneH == h
                    && sceneModelIndex == owner.selectedModelIndex && sceneStatsLoaded == stats
                    && sceneLoaded == loaded && SameBounds(sceneBounds, bounds)
                    && sceneGround == ground && sceneRuler == ruler
                    && sceneZoom == owner.stageZoom && sceneYaw == owner.stageYaw && scenePitch == owner.stagePitch)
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
                sceneModelIndex = owner.selectedModelIndex;
                sceneStatsLoaded = stats;
                sceneBounds = bounds; sceneLoaded = loaded;
                sceneGround = ground; sceneRuler = ruler;
                sceneZoom = owner.stageZoom;
                sceneYaw = owner.stageYaw;
                scenePitch = owner.stagePitch;
                sceneDirty = false;
                overlayDirty = true;
            }

            private void ComposeOverlay(int w, int h)
            {
                using var surface = new ImageSurface(Format.ARGB32, w, h);
                using (var ctx = new Context(surface))
                {
                    double s = GuiElement.scaled(1);
                    var m = owner.SelectedModel;
                    if (sceneParams != null && sceneParams.Loaded && sceneParams.Ruler)
                        StageSceneRenderer.DrawRulerLabels(ctx, 0, 0, w, h, sceneParams);

                    if (m != null)
                    {
                        string title = (m.FileName ?? "") + ".vox";
                        UiFonts.SelectMono(ctx, FontWeight.Bold);
                        ctx.SetFontSize(GuiElement.scaled(22));
                        title = FitText(ctx, title, w - 190 * s);
                        titleHitW = ctx.TextExtents(title).Width + 10 * s;
                        VoxelTheme.SetColor(ctx, 17, 31, 32, 0.9);
                        DrawTextTop(ctx, title, 19 * s, 17 * s + 3 * s);
                        VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
                        DrawTextTop(ctx, title, 19 * s, 17 * s);

                        bool dimensions = m.StatsLoaded && !m.LoadFailed;
                        string sub;
                        if (m.LoadFailed) sub = Lang.T("Failed to load");
                        else if (!m.StatsLoaded) sub = Lang.T("Loading…");
                        else sub = FormatDimensions(m.SizeX, m.SizeZ, m.SizeY);
                        if (dimensions && m.IsColored && m.PlacementVersion < 0 && !owner.carveMode
                            && (m.MaterialMapping == null || m.MaterialMapping.IsEmpty))
                            sub += UiText(" · Estimate: one material per color", " · Расчёт: свой материал для каждого цвета");
                        UiFonts.SelectMono(ctx, FontWeight.Normal);
                        ctx.SetFontSize(GuiElement.scaled(12));
                        VoxelTheme.SetColor(ctx, 178, 200, 192, 0.95);
                        if (dimensions)
                            DrawFittedText(ctx, sub, 19 * s, 47 * s, w - 38 * s, GuiElement.scaled(12), false);
                        else
                            DrawTextTop(ctx, FitText(ctx, sub, w - 38 * s), 19 * s, 47 * s);
                    }

                    string center = null;
                    if (m == null) center = Lang.T("Select a model");
                    else if (owner.stageLoadFailed || m.LoadFailed) center = Lang.T("Failed to load");
                    else if (owner.stageTexture == null) center = Lang.T("Loading…");
                    if (center != null)
                    {
                        UiFonts.Select(ctx, FontWeight.Normal);
                        ctx.SetFontSize(GuiElement.scaled(15));
                        var ce = ctx.TextExtents(center);
                        VoxelTheme.SetColor(ctx, 178, 200, 192, 0.85);
                        DrawTextTop(ctx, center, (w - ce.Width) / 2.0, (h - ce.Height) / 2.0);
                    }

                    UiFonts.Select(ctx, FontWeight.Normal);
                    ctx.SetFontSize(GuiElement.scaled(13));
                    string hint = Lang.T("Drag to rotate · wheel to zoom");
                    double hintX = 41 * s;
                    double hintAvail = Math.Max(30 * s, w - 191 * s);
                    var hintLines = WrapStudioLines(ctx, hint, hintAvail, 0);
                    if (hintLines.Count == 0) hintLines.Add(hint);
                    double hintLineH = 16 * s;
                    double hintBlockH = hintLines.Count * hintLineH;
                    double hintTop = h - 11 * s - hintBlockH;
                    double hintMaxW = 0;
                    foreach (string line in hintLines) hintMaxW = Math.Max(hintMaxW, ctx.TextExtents(line).Width);
                    VoxelTheme.FillBox(ctx, 10 * s, hintTop - 4 * s, hintMaxW + 38 * s, hintBlockH + 8 * s,
                        17, 31, 32, 0.72);
                    VoxelIcons.Draw(ctx, "mouse", 22 * s, hintTop + hintBlockH / 2.0, 16 * s, 178, 200, 192, 0.9);
                    VoxelTheme.SetColor(ctx, 178, 200, 192, 0.94);
                    for (int i = 0; i < hintLines.Count; i++)
                        DrawTextTop(ctx, hintLines[i], hintX, hintTop + i * hintLineH);

                    var zoomLayout = PreviewControlsLayout.ForStage(0, 0, w / s, h / s);
                    SharedUi.DrawZoomPercent(ctx, (zoomLayout.LabelX + zoomLayout.LabelW / 2.0) * s,
                        (zoomLayout.ZoomY + PreviewControlsLayout.ZoomLabelH / 2.0) * s,
                        (int)Math.Round(owner.stageZoom * 100), s);
                }
                surface.Flush();
                if (overlayTex == null) overlayTex = new LoadedTexture(capi);
                capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref overlayTex);
                overlayW = w; overlayH = h; overlayDirty = false;
            }

            // The composer routes mouse input in insertion order and stops on Handled.
            // This element sits before the stage controls, so it must not swallow input;
            // ModelBrowserDialog.OnMouseDown owns stage drag capture.
            public override void OnMouseDown(ICoreClientAPI api, MouseEvent args) { }
            public override void OnMouseUp(ICoreClientAPI api, MouseEvent args) { }

            public override void RenderInteractiveElements(float deltaTime)
            {
                if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1) return;
                double rx = Bounds.renderX, ry = Bounds.renderY, w = Bounds.OuterWidth, h = Bounds.OuterHeight;
                long now = capi.ElapsedMilliseconds;
                if (owner.stageAutoSpin && !owner.stageDragging && owner.SelectedModel != null && owner.stageTexture != null)
                {
                    if (lastSpinMs > 0)
                    {
                        double dt = Math.Min(0.1, (now - lastSpinMs) / 1000.0);
                        owner.stageYaw += dt * 0.45;
                        owner.UpdateStageView(false);
                    }
                    lastSpinMs = now;
                }
                else lastSpinMs = 0;

                int iw = Math.Max(1, (int)Math.Ceiling(w));
                int ih = Math.Max(1, (int)Math.Ceiling(h));
                double zoomBeforeReconcile = owner.stageZoom;
                owner.ReconcileStageZoom(w, h);
                if (Math.Abs(owner.stageZoom - zoomBeforeReconcile) > 1e-9) overlayDirty = true;
                EnsureScene(iw, ih);
                if (sceneTex != null && sceneTex.TextureId != 0)
                    capi.Render.Render2DTexturePremultipliedAlpha(sceneTex.TextureId,
                        (float)rx, (float)ry, (float)w, (float)h, 50f);

                if (owner.stageTexture != null && owner.stageTexture.TextureId != 0)
                {
                    double size = StageSceneRenderer.SceneSquare(sceneParams, w, h);
                    double cx = rx + w / 2.0;
                    double cy = ry + h / 2.0;
                    capi.Render.GlScissor((int)Math.Floor(rx), (int)Math.Floor(capi.Render.FrameHeight - ry - h),
                        (int)Math.Ceiling(w), (int)Math.Ceiling(h));
                    capi.Render.GlScissorFlag(true);
                    capi.Render.Render2DTexturePremultipliedAlpha(owner.stageTexture.TextureId,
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

        private sealed class SwatchStripElement : GuiElement
        {
            private readonly ICoreClientAPI capi;
            private readonly ModelBrowserDialog owner;
            private ModelInfo model;
            private VoxelsStorage storage;
            private List<PaletteSwatchInfo> swatches = new List<PaletteSwatchInfo>();
            private bool swatchesDirty = true;

            public SwatchStripElement(ICoreClientAPI capi, ModelBrowserDialog owner, ElementBounds bounds)
                : base(capi, bounds)
            {
                this.capi = capi;
                this.owner = owner;
            }

            public void SetModel(ModelInfo m)
            {
                model = m;
                storage = null;
                swatchesDirty = true;
            }

            public void SetStorage(VoxelsStorage s)
            {
                storage = s;
                model = null;
                swatchesDirty = true;
            }

            private void EnsureSwatches()
            {
                if (!swatchesDirty) return;
                swatches = storage != null ? SelectStorageSwatches(storage) : SelectPaletteSwatches(model);
                var mapping = storage != null ? storage.MaterialMapping : model?.MaterialMapping;
                if (mapping?.IsEmpty == false)
                {
                    var colors = BlockColorPicker.BuildPaletteOverride(capi, mapping,
                        storage != null ? storage.UsedPaletteIndices : model.UsedPaletteIndices);
                    foreach (var sw in swatches) sw.Rgba = colors[sw.Slot] ?? sw.Rgba;
                }
                swatchesDirty = false;
            }

            public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
            {
                Bounds.CalcWorldBounds();
            }

            public override void RenderInteractiveElements(float deltaTime)
            {
                if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1) return;
                EnsureSwatches();
                var list = swatches;
                if (list == null || list.Count == 0) return;
                double s = GuiElement.scaled(1);
                double size = 29 * s, gap = 5 * s;
                double total = list.Count * size + Math.Max(0, list.Count - 1) * gap;
                double startX = Bounds.renderX + (Bounds.OuterWidth - total) / 2.0;
                double top = Bounds.renderY + (Bounds.OuterHeight - size) / 2.0;
                for (int i = 0; i < list.Count; i++)
                {
                    var sw = list[i];
                    var p = sw.Rgba;
                    double x = startX + i * (size + gap);
                    VoxelTheme.FillRect(capi, (float)(x - s), (float)(top - s), (float)(size + 2 * s), (float)(size + 2 * s),
                        VoxelTheme.Argb(21, 11, 7, 255), 50f);
                    VoxelTheme.FillRect(capi, (float)x, (float)top, (float)size, (float)size,
                        VoxelTheme.Argb(p[0], p[1], p[2], 255), 50f);
                    VoxelTheme.FillRect(capi, (float)x, (float)top, (float)size, (float)(4 * s),
                        VoxelTheme.Argb(255, 255, 255, 115), 50f);
                    VoxelTheme.FillRect(capi, (float)x, (float)(top + size - 4 * s), (float)size, (float)(4 * s),
                        VoxelTheme.Argb(0, 0, 0, 90), 50f);
                    VoxelTheme.FillRect(capi, (float)x, (float)top, (float)(3 * s), (float)size,
                        VoxelTheme.Argb(255, 255, 255, 55), 50f);
                    VoxelTheme.FillRect(capi, (float)(x + size - 4 * s), (float)top, (float)(4 * s), (float)size,
                        VoxelTheme.Argb(0, 0, 0, 80), 50f);
                }
            }
        }

        private sealed class TooltipLayerElement : GuiElement
        {
            private sealed class Target
            {
                public ElementBounds Bounds;
                public Func<double, double, string> Text;
            }

            private readonly ICoreClientAPI capi;
            private readonly List<Target> targets = new List<Target>();
            private LoadedTexture tex;
            private string cachedText;
            private int texW, texH;
            internal string HoveredText { get; private set; }

            public TooltipLayerElement(ICoreClientAPI capi, ModelBrowserDialog owner, ElementBounds bounds)
                : base(capi, bounds)
            {
                this.capi = capi;
            }

            public override double DrawOrder => 1000.0;

            public override bool IsPositionInside(int posX, int posY) => false;

            public void AddTarget(ElementBounds bounds, Func<string> text)
            {
                if (bounds == null || text == null) return;
                targets.Add(new Target { Bounds = bounds, Text = (x, y) => text() });
            }

            public void AddTarget(ElementBounds bounds, Func<double, double, string> text)
            {
                if (bounds == null || text == null) return;
                targets.Add(new Target { Bounds = bounds, Text = text });
            }

            public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
            {
                Bounds.CalcWorldBounds();
            }

            public override void OnMouseDown(ICoreClientAPI api, MouseEvent mouse) { }
            public override void OnMouseUp(ICoreClientAPI api, MouseEvent args) { }

            internal string GetTooltipText(int mouseX, int mouseY)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    if (target?.Bounds == null || !target.Bounds.PointInside(mouseX, mouseY)) continue;
                    string text = target.Text?.Invoke(mouseX, mouseY);
                    if (!string.IsNullOrEmpty(text)) return text;
                }
                return null;
            }

            private void BuildTexture(string text)
            {
                double s = GuiElement.scaled(1);
                double fontPx = GuiElement.scaled(13);
                double width, height;
                using (var measure = new ImageSurface(Format.ARGB32, 1, 1))
                using (var mctx = new Context(measure))
                {
                    UiFonts.Select(mctx, FontWeight.Normal);
                    mctx.SetFontSize(fontPx);
                    var ext = mctx.TextExtents(text);
                    width = ext.Width;
                    height = ext.Height;
                }
                int w = Math.Max(1, (int)Math.Ceiling(width + 18 * s));
                int h = Math.Max(1, (int)Math.Ceiling(height + 12 * s));
                using var surface = new ImageSurface(Format.ARGB32, w, h);
                using (var ctx = new Context(surface))
                {
                    VoxelTheme.FillBox(ctx, 0, 0, w, h, 18, 30, 33, 0.97);
                    VoxelTheme.SetColor(ctx, 119, 211, 178, 1);
                    ctx.LineWidth = Math.Max(1, 1.5 * s);
                    ctx.Rectangle(0.5 * s, 0.5 * s, w - 1 * s, h - 1 * s);
                    ctx.Stroke();
                    UiFonts.Select(ctx, FontWeight.Normal);
                    ctx.SetFontSize(fontPx);
                    VoxelTheme.SetColor(ctx, 253, 240, 205, 1);
                    DrawTextTop(ctx, text, 9 * s, (h - height) / 2.0);
                }
                surface.Flush();
                try { tex?.Dispose(); } catch { }
                tex = new LoadedTexture(capi);
                capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref tex);
                texW = w; texH = h; cachedText = text;
            }

            public override void RenderInteractiveElements(float deltaTime)
            {
                if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1) return;
                int mx = capi.Input.MouseX, my = capi.Input.MouseY;
                string tip = GetTooltipText(mx, my);
                HoveredText = tip;
                if (string.IsNullOrEmpty(tip)) return;
                if (tex == null || tex.TextureId == 0 || cachedText != tip) BuildTexture(tip);
                if (tex == null || tex.TextureId == 0) return;
                double s = GuiElement.scaled(1);
                double minX = Bounds.renderX + 4 * s, minY = Bounds.renderY + 4 * s;
                double maxX = Math.Max(minX, Bounds.renderX + Bounds.OuterWidth - texW - 4 * s);
                double maxY = Math.Max(minY, Bounds.renderY + Bounds.OuterHeight - texH - 4 * s);
                double x = Math.Clamp(mx + 14 * s, minX, maxX);
                double y = Math.Clamp(my + 18 * s, minY, maxY);
                capi.Render.Render2DTexturePremultipliedAlpha(tex.TextureId,
                    (float)x, (float)y, (float)texW, (float)texH, 60f);
            }

            public override void Dispose()
            {
                try { tex?.Dispose(); } catch { }
                tex = null;
                targets.Clear();
                base.Dispose();
            }
        }
    }
}
