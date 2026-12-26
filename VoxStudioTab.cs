using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    public partial class ModelBrowserDialog
    {
        private const string VOX_MODE_AI = "ai";
        private const string VOX_MODE_PIXHULL = "pixhull";
        private static readonly string[] VOX_PROVIDERS = { "OpenAI", "OpenRouter", "Ollama", "Custom" };

        private string voxMode = VOX_MODE_AI;
        private string voxTaskText = "";
        private string voxAiProvider = "OpenAI";
        private string voxAiModel = "";
        private string voxAiEndpoint = "";
        private string voxAiToken = "";
        private bool voxAiCheckEnabled;
        private string voxAiStatus = "";
        private string voxAiError = "";
        private bool voxAiBusy;
        private CancellationTokenSource voxAiCts;
        private int voxAiGeneration;
        private Task<string> voxAiTask;
        private bool voxAiTaskIsCheck;
        private string voxAiFirstDsl;
        private PromptBuildResult voxAiFirstResult;
        private string voxAiReqProvider = "";
        private string voxAiReqEndpoint = "";
        private string voxAiReqModel = "";
        private string voxAiReqToken = "";
        private string voxCurrentDsl = "";
        private PromptBuildResult voxCurrentPromptResult;
        private GeneratedShape voxCurrentShape;
        private string voxModelName = "";

        private VoxMcpServer voxMcpServer;
        private string voxMcpUrl = "";
        private string voxMcpStatus = "";
        private string voxMcpError = "";
        private bool voxMcpBusy;
        private CancellationTokenSource voxMcpCts;
        private int voxMcpGeneration;
        private Task<string> voxMcpTask;

        private string[] voxPixPaths = new string[6];
        private int voxPixWidth = 32;
        private int voxPixHeight = 32;
        private int voxPixDepth = 32;
        private int voxPixColors = 32;
        private string voxPixStatus = "";
        private string voxPixError = "";
        private bool voxPixBusy;
        private bool voxPixPending;
        private bool voxPixPendingSave;
        private bool voxPixSaveAfterCommit;
        private int voxPixGeneration;
        private int voxPixTaskGeneration;
        private Task<GeneratedShape> voxPixTask;
        private bool voxCurrentSaved;
        private GeneratedShape voxSavedShape;
        private MaterialMapping voxSavedMapping;
        private string voxSavedPaletteSignature = "";
        private bool voxSessionRestorePending = true;

        private sealed class VoxSessionModel
        {
            public GeneratedShape Shape;
            public string Dsl = "";
            public PromptBuildResult Result;
            public string ModelName = "";
            public MaterialMapping Mapping;
            public string MappingSignature = "";
        }

        // Session-only last successful model per VOX tool; no textures or tasks.
        private static VoxSessionModel voxSessionAiModel;
        private static VoxSessionModel voxSessionPixModel;

        internal static void ResetVoxSessionRetention()
        {
            voxSessionAiModel = null;
            voxSessionPixModel = null;
        }

        // Legacy generator state parked while VOX Studio owns the shared preview fields.
        private bool voxLegacyStateSaved;
        private LoadedTexture voxLegacyPreview;
        private VoxelsStorage voxLegacyStorage;
        private GenStats voxLegacyStats;
        private MaterialMapping voxLegacyPickedMapping;
        private string voxLegacyPickedSignature;
        private string voxLegacyParamSignature;

        // VoxelArrayConverter materializes one RawVoxel per filled cell on the game
        // thread, so reuse the DSL's 400k-cell budget before conversion. Sparse
        // models up to 256^3 remain valid; only actual filled cells count.
        internal const int VoxMaxFilledVoxels = PromptShapeGenerator.MaxGridVolume;
        // VoxMcpServer.RequestAsync accepts prompts up to this private limit.
        private const int VoxMcpPromptChars = 16 * 1024;

        private sealed class VoxVoxelLimitException : Exception
        {
            public VoxVoxelLimitException() : base("VOX filled-voxel limit exceeded.") { }
        }

        // Test seams: no real game/network calls from integration tests.
        internal Func<string, string, string, string, string, CancellationToken, Task<string>> voxAiRequest;
        internal Func<VoxelsStorage, LoadedTexture> voxPreviewFactory;
        internal Func<string[], int, int, int, int, GeneratedShape> voxPixGenerator;
        internal byte[][] voxLastPreviewOverride;
        internal int voxPreviewBuilds;

        private bool IsVoxStudioTab => currentTab == 4;

        private static bool IsRussianVoxUi()
        {
            try { return ModSettings.Instance.Language == Lang.Language.Russian; }
            catch { return false; }
        }

        private static string VoxViewTitle(int slot)
        {
            switch (slot)
            {
                case 0: return Lang.T("Front (+Z)");
                case 1: return Lang.T("Back (-Z)");
                case 2: return Lang.T("Left (-X)");
                case 3: return Lang.T("Right (+X)");
                case 4: return Lang.T("Top (+Y)");
                default: return Lang.T("Bottom (-Y)");
            }
        }

        private List<StudioCatalogItem> BuildVoxCatalogItems()
        {
            return new List<StudioCatalogItem>
            {
                new StudioCatalogItem
                {
                    Key = "vox:ai",
                    Title = Lang.T("AI VOX"),
                    Subtitle = Lang.T("Prompt or clipboard DSL with local validation"),
                    Icon = "cube",
                    Payload = "vox-ai",
                    FavoriteKey = "vox-ai",
                    Selected = voxMode == VOX_MODE_AI
                },
                new StudioCatalogItem
                {
                    Key = "vox:pixhull",
                    Title = Lang.T("PixHull"),
                    Subtitle = Lang.T("2–6 orthographic images: front, back, left, right, top, bottom"),
                    Icon = "image",
                    Payload = "vox-pixhull",
                    FavoriteKey = "vox-pixhull",
                    Selected = voxMode == VOX_MODE_PIXHULL
                }
            };
        }

        private void ClearVoxResult()
        {
            voxSessionRestorePending = false;
            generatorPreview?.Dispose();
            generatorPreview = null;
            cachedGeneratorStorage = null;
            genStats = null;
            genPickedMapping = null;
            genPickedSignature = null;
            voxCurrentShape = null;
            voxCurrentDsl = "";
            voxCurrentPromptResult = null;
            voxModelName = "";
            voxCurrentSaved = false;
            voxSavedShape = null;
            voxSavedMapping = null;
            voxSavedPaletteSignature = "";
            ResetVoxCurrentDslPermission();
            ClearVoxHistory();
            voxAiStage = "";
            voxAiOperation = "";
            voxAiElapsedMs = 0;
            voxAiStartedUtc = default(DateTime);
            UpdateStudioStatsUI(null);
        }

        private static string VoxGeneratorParamSignature(IShapeGenerator gen,
            Dictionary<string, object> paramStore)
        {
            if (gen == null) return null;
            return gen.Name + "|" + string.Join(",",
                (paramStore ?? new Dictionary<string, object>())
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => kv.Key + "=" + (kv.Value?.ToString() ?? "")));
        }

        private void EnterVoxStudioIsolation(int fromTab = -1)
        {
            if (voxLegacyStateSaved) return;
            voxLegacyPreview = generatorPreview;
            voxLegacyStorage = cachedGeneratorStorage;
            voxLegacyStats = genStats;
            voxLegacyPickedMapping = genPickedMapping;
            voxLegacyPickedSignature = genPickedSignature;
            if (fromTab == TAB_PIXELART)
                voxLegacyParamSignature = VoxGeneratorParamSignature(pixelArtGen, EnsurePixelArtParams());
            else if (fromTab == 1)
                voxLegacyParamSignature = VoxGeneratorParamSignature(SelectedGenerator, generatorParams);
            else
                voxLegacyParamSignature = null;
            voxLegacyStateSaved = true;
            generatorPreview = null;
            cachedGeneratorStorage = null;
            genStats = null;
            genPickedMapping = null;
            genPickedSignature = null;
            voxSessionRestorePending = false;
            RestoreVoxSessionModel(voxMode);
        }

        private void RememberVoxSessionModel(string mode, GeneratedShape shape, string modelName,
            string dsl, PromptBuildResult result)
        {
            if (shape == null || (mode != VOX_MODE_AI && mode != VOX_MODE_PIXHULL)) return;
            MaterialMapping mapping = null;
            string mappingSignature = "";
            if (cachedGeneratorStorage != null && cachedGeneratorStorage.IsColored &&
                genPickedMapping != null && !genPickedMapping.IsEmpty)
            {
                string paletteSignature = PaletteSignature(cachedGeneratorStorage);
                if (!string.IsNullOrEmpty(genPickedSignature) && genPickedSignature == paletteSignature)
                {
                    mapping = genPickedMapping.Clone();
                    mappingSignature = paletteSignature;
                }
            }
            var model = new VoxSessionModel
            {
                Shape = shape,
                Dsl = dsl ?? "",
                Result = result,
                ModelName = voxModelName,
                Mapping = mapping,
                MappingSignature = mappingSignature
            };
            if (mode == VOX_MODE_AI) voxSessionAiModel = model;
            else voxSessionPixModel = model;
        }

        private bool RestoreVoxSessionModel(string mode)
        {
            var model = mode == VOX_MODE_AI ? voxSessionAiModel
                : (mode == VOX_MODE_PIXHULL ? voxSessionPixModel : null);
            if (model == null || model.Shape == null) return false;
            voxSessionRestorePending = false;
            if (!ApplyVoxShape(model.Shape, model.ModelName, out _, model.Mapping, model.MappingSignature))
                return false;
            if (mode == VOX_MODE_AI)
            {
                voxCurrentDsl = model.Dsl ?? "";
                voxCurrentPromptResult = model.Result;
            }
            else
            {
                voxCurrentDsl = "";
                voxCurrentPromptResult = null;
            }
            OnVoxCurrentModelReplaced();
            return true;
        }

        private void UpdateVoxSessionRetainedMapping(MaterialMapping mapping, string signature)
        {
            var model = voxMode == VOX_MODE_PIXHULL ? voxSessionPixModel : voxSessionAiModel;
            if (model == null || voxCurrentShape == null || !ReferenceEquals(model.Shape, voxCurrentShape))
                return;
            string paletteSignature = cachedGeneratorStorage != null
                ? PaletteSignature(cachedGeneratorStorage) : "";
            string usedSignature = string.IsNullOrEmpty(signature) ? paletteSignature : signature;
            bool valid = cachedGeneratorStorage != null && cachedGeneratorStorage.IsColored &&
                mapping != null && !mapping.IsEmpty &&
                !string.IsNullOrEmpty(usedSignature) && usedSignature == paletteSignature;
            model.Mapping = valid ? mapping.Clone() : null;
            model.MappingSignature = valid ? usedSignature : "";
        }

        private void RestoreLegacyGeneratorState(int nextTab)
        {
            if (!voxLegacyStateSaved) return;
            voxLegacyStateSaved = false;
            LoadedTexture preview = voxLegacyPreview;
            VoxelsStorage storage = voxLegacyStorage;
            GenStats stats = voxLegacyStats;
            MaterialMapping mapping = voxLegacyPickedMapping;
            string signature = voxLegacyPickedSignature;
            string paramSignature = voxLegacyParamSignature;
            voxLegacyPreview = null;
            voxLegacyStorage = null;
            voxLegacyStats = null;
            voxLegacyPickedMapping = null;
            voxLegacyPickedSignature = null;
            voxLegacyParamSignature = null;

            if (nextTab == TAB_PIXELART || nextTab == 1)
            {
                IShapeGenerator gen = nextTab == TAB_PIXELART ? pixelArtGen : SelectedGenerator;
                var store = nextTab == TAB_PIXELART ? EnsurePixelArtParams() : generatorParams;
                string currentSig = VoxGeneratorParamSignature(gen, store);
                if (currentSig == null || currentSig != paramSignature)
                {
                    preview?.Dispose();
                    preview = null;
                    storage = null;
                    stats = null;
                    mapping = null;
                    signature = null;
                }
            }
            generatorPreview = preview;
            cachedGeneratorStorage = storage;
            genStats = stats;
            genPickedMapping = mapping;
            genPickedSignature = signature;
            UpdateStudioStatsUI(genStats);
        }

        private void DisposeVoxLegacyState()
        {
            if (!voxLegacyStateSaved) return;
            voxLegacyStateSaved = false;
            try { voxLegacyPreview?.Dispose(); } catch { }
            voxLegacyPreview = null;
            voxLegacyStorage = null;
            voxLegacyStats = null;
            voxLegacyPickedMapping = null;
            voxLegacyPickedSignature = null;
            voxLegacyParamSignature = null;
        }

        private void CancelVoxAiWork(bool discardTask = false)
        {
            voxAiGeneration++;
            try { voxAiCts?.Cancel(); } catch { }
            try { voxAiCts?.Dispose(); } catch { }
            voxAiCts = null;
            if (voxAiTask != null) ObserveVoxTask(voxAiTask);
            voxAiTask = null;
            voxAiTaskIsCheck = false;
            voxAiBusy = false;
            voxAiFirstDsl = null;
            voxAiFirstResult = null;
            voxAiReqProvider = "";
            voxAiReqEndpoint = "";
            voxAiReqModel = "";
            voxAiReqToken = "";
        }

        private void CancelVoxMcpWork(bool discardTask = false)
        {
            voxMcpGeneration++;
            try { voxMcpCts?.Cancel(); } catch { }
            try { voxMcpCts?.Dispose(); } catch { }
            voxMcpCts = null;
            if (voxMcpTask != null) ObserveVoxTask(voxMcpTask);
            voxMcpTask = null;
            voxMcpBusy = false;
        }

        private void CancelVoxPixPending()
        {
            voxPixGeneration++;
            voxPixPending = false;
            voxPixPendingSave = false;
            voxPixSaveAfterCommit = false;
        }

        private static void ObserveVoxTask(Task task)
        {
            if (task == null) return;
            task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }

        private void StopVoxMcpServer(string status = null)
        {
            CancelVoxMcpWork(discardTask: true);
            var server = voxMcpServer;
            voxMcpServer = null;
            voxMcpUrl = "";
            if (server != null)
            {
                try { server.Dispose(); } catch { }
            }
            ClearVoxMcpPendingPushCache();
            voxMcpStatus = status ?? "";
            voxMcpError = "";
            genActionStatus = "";
            genActionError = "";
        }

        private void CleanupVoxStudio(bool clearConfig)
        {
            CancelVoxAiWork(discardTask: true);
            CancelVoxPixPending();
            try { DisposeVoxPixPicker(); } catch { }
            if (voxPixTask != null)
            {
                ObserveVoxTask(voxPixTask);
                voxPixTask = null;
            }
            voxPixTaskGeneration = 0;
            CancelVoxMcpSetupWork();
            StopVoxMcpServer("");
            voxAiToken = "";
            voxAiStatus = "";
            voxAiError = "";
            voxMcpStatus = "";
            voxMcpError = "";
            voxPixStatus = "";
            voxPixError = "";
            voxPixBusy = false;
            if (clearConfig)
            {
                voxTaskText = "";
                voxAiProvider = "OpenAI";
                voxAiModel = "";
                voxAiEndpoint = "";
                voxAiCheckEnabled = false;
                voxPixPaths = new string[6];
                voxPixWidth = voxPixHeight = voxPixDepth = 32;
                voxPixColors = 32;
            }
            DisposeVoxLegacyState();
            ClearVoxResult();
            voxSessionRestorePending = true;
        }

        private void SwitchVoxMode(string mode)
        {
            if (mode != VOX_MODE_AI && mode != VOX_MODE_PIXHULL) return;
            if (voxMode == mode) return;
            CancelVoxAiWork(discardTask: true);
            StopVoxMcpServer("");
            CancelVoxPixPending();
            if (voxMode == VOX_MODE_PIXHULL && mode == VOX_MODE_AI) CancelVoxPixNativePicker();
            voxMode = mode;
            if (mode == VOX_MODE_PIXHULL) voxAiToken = "";
            voxAiStatus = "";
            voxAiError = "";
            voxMcpStatus = "";
            voxMcpError = "";
            voxPixStatus = "";
            voxPixError = "";
            voxMcpManualStopped = false;
            genDragging = false;
            ClearVoxResult();
            RestoreVoxSessionModel(mode);
            needsRecompose = true;
        }

        private void OnLeaveVoxStudioTab()
        {
            CancelVoxAiWork(discardTask: true);
            try { DisposeVoxPixPicker(); } catch { }
            StopVoxMcpServer("");
            voxMcpManualStopped = false;
            CancelVoxPixPending();
            voxAiToken = "";
            voxAiStatus = "";
            voxAiError = "";
            voxMcpStatus = "";
            voxMcpError = "";
            voxPixStatus = "";
            voxPixError = "";
            genDragging = false;
            ClearVoxResult();
            needsRecompose = true;
        }

        private void PumpVoxStudioWork()
        {
            PumpVoxAiWork();
            PumpVoxMcpWork();
            PumpVoxPixWork();
        }

        // ================================================================
        // VOX Studio layout
        // ================================================================

        private void BuildVoxStudioTab(GuiComposer comp)
        {
            EnsureVoxDefaults();
            if (voxSessionRestorePending)
            {
                voxSessionRestorePending = false;
                RestoreVoxSessionModel(voxMode);
            }
            double footerY = FOOTER_TOP + (FOOTER_H - 45) / 2.0;
            double panelW = StudioDetailWidth - 8 - 28;
            var items = BuildVoxCatalogItems();
            bool aiMode = voxMode != VOX_MODE_PIXHULL;
            string title = aiMode ? Lang.T("AI VOX Studio") : Lang.T("PixHull VOX Studio");

            if (studioGuideOpen)
            {
                studioDetailBounds = null;
                genPreviewBoxBounds = null;
                AddStudioGuide(comp, CurrentGuideKey(), title, BuildVoxGuideTopics());
            }
            else
            {
                if (studioCatalogOpen)
                {
                    studioDetailBounds = null;
                    AddStudioCatalog(comp, items, "vox-catalog", Lang.T("No VOX modes"));
                }
                else
                {
                    AddStudioRail(comp, items, "vox-rail");
                    string panelTitle = aiMode ? Lang.T("AI VOX") : Lang.T("PixHull");
                    studioDetailBounds = AddStudioPanel(comp, STUDIO_DETAIL_X, MAIN_TOP, StudioDetailWidth, STUDIO_H,
                        panelTitle, 44);
                    TrackDetailPanel(studioDetailBounds);
                }

                string subtitle = genStats != null
                    ? FormatDimensions(genStats.SizeX, genStats.SizeZ, genStats.SizeY) : "";
                string center = generatorPreview == null ? Lang.T("No model yet") : null;
                var stagePanel = AddStudioStage(comp, title, subtitle, center,
                    Lang.T("Drag to rotate · wheel to zoom"), withControls: true);
                genPreviewBoxBounds = MakeStudioPreviewBounds(stagePanel);
                AddStudioPreviewControls(comp, stagePanel, genPreviewBoxBounds, false);
                AddStudioStatsPanel(comp, genStats);

                if (!studioCatalogOpen)
                {
                    RegisterStudioScroll(comp, STUDIO_DETAIL_X, MAIN_TOP, StudioDetailWidth, STUDIO_H,
                        "vox-params", "vox-params-bar", v => OnScrollChanged("vox-params", v));
                    var area = comp.GetContainer("vox-params");
                    double y = 0;
                    if (area != null)
                    {
                        if (aiMode) BuildVoxAiPanel(area, ref y, panelW);
                        else BuildVoxPixPanel(area, ref y, panelW);
                        TrackVoxDetailLiveBounds(area);
                        QueueStudioScrollRestore("vox-params", "vox-params-bar", y);
                    }
                }
            }

            string actionLabel = aiMode
                ? Lang.T("Save model")
                : (voxCurrentShape != null ? Lang.T("Save model") : Lang.T("Generate · Save"));
            AddStudioFooter(comp, footerY, actionLabel,
                () => { OnVoxFooterAction(); return true; },
                "voxGenerateFooter", true, "cube", true);
        }

        private List<(string Heading, string Body)> BuildVoxGuideTopics()
        {
            var topics = new List<(string Heading, string Body)>();
            if (voxMode == VOX_MODE_PIXHULL)
            {
                topics.Add((Lang.T("Source images"),
                    Lang.T("Place 2–6 orthographic images (front, back, left, right, top, bottom) in autochisel/images/.")));
                topics.Add((Lang.T("Size and colours"),
                    Lang.T("Set width, height, depth and colors, then press «Generate preview» or «Generate · Save».")));
                topics.Add((Lang.T("Background"),
                    Lang.T("Transparent PNGs work best; opaque backgrounds become part of the silhouette.")));
            }
            else
            {
                topics.Add((Lang.T("Choose a mode"),
                    Lang.T("Pick AI VOX or PixHull in the catalog or rail.")));
                topics.Add((Lang.T("AI prompt or DSL"),
                    Lang.T("Describe the shape as a task, copy the prompt to any AI chat, or paste DSL from the clipboard. Local validation always runs.")));
                topics.Add((Lang.T("Size, style and detail"),
                    Lang.T("Set width, height and depth in voxels or blocks (×16), choose a collapsible style (Auto, Realistic, Medieval, Fantasy, Cartoon, Low Poly, Statue, Architecture), detail 1–10 and colors. Limits: each side 1–96 voxels, grid volume up to 400000, colors 2–96.")));
                topics.Add((Lang.T("Methods in Settings"),
                    Lang.T("Gear Settings lets you choose a mode: Local Claude Code, API, MCP or Manual chat DSL. Local Claude Code and API run directly from the game; Local Claude Code needs explicit opt-in, runs only your installed CLI, may use an external service, and never falls back automatically. MCP is pull-only: Create waits for an external MCP client to fetch the task and submit DSL. API keys stay in memory only.")));
                topics.Add((Lang.T("Edit, variant and history"),
                    Lang.T("Allow sharing the current DSL explicitly before editing, making a variant or exposing the full DSL through MCP. Permission resets when the model changes or the studio closes. Edit instructions are optional for a variant. Back/Forward keeps a bounded history; Restart clears the model.")));
                topics.Add((Lang.T("Local validation"),
                    Lang.T("Every DSL is validated locally before the preview changes. Extra AI validation is optional and may cost tokens.")));
                topics.Add((Lang.T("MCP and queued models"),
                    Lang.T("External client connects to the MCP server and fetches the current task itself; the mod does not run AI for MCP. MCP exposes the model name, revision and stats without DSL-sharing consent; reading the full DSL requires explicit consent. Only the current task and returned DSL are exchanged; API keys and model settings are never sent. Queued model pushes require explicit Accept or Reject and never replace unsaved work automatically.")));
            }
            topics.Add((Lang.T("Materials"),
                Lang.T("Use Materials in the footer to assign in-game blocks to the palette. Assignments are saved with the model.")));
            topics.Add((Lang.T("Save model"),
                Lang.T("Press «Save model» to create the .vox file; the current preview stays open. Check it in Models, then load it for chiselling when ready.")));
            return topics;
        }

        private void EnsureVoxDefaults()
        {
            if (voxMode != VOX_MODE_AI && voxMode != VOX_MODE_PIXHULL) voxMode = VOX_MODE_AI;
            if (voxPixPaths == null || voxPixPaths.Length != 6) voxPixPaths = new string[6];
            if (Array.IndexOf(VOX_PROVIDERS, voxAiProvider) < 0) voxAiProvider = "OpenAI";
            EnsureVoxAiUxDefaults();
            if (voxPixWidth < 1 || voxPixWidth > 256) voxPixWidth = 32;
            if (voxPixHeight < 1 || voxPixHeight > 256) voxPixHeight = 32;
            if (voxPixDepth < 1 || voxPixDepth > 256) voxPixDepth = 32;
            if (voxPixColors < 2 || voxPixColors > 253) voxPixColors = 32;
            EnsureVoxMcpAutostart();
        }

        private void AddVoxMessage(GuiElementContainer area, ref double y, double w, string text,
            double r, double g, double b)
        {
            if (string.IsNullOrEmpty(text)) return;
            AddStudioWrappedText(area, ref y, w, text, 12, 16, (int)r, (int)g, (int)b, 0.95);
            y += 2;
        }

        private void BuildVoxAiPanel(GuiElementContainer area, ref double y, double w)
        {
            BuildVoxAiUxPanel(area, ref y, w);
        }

        private void BuildVoxPixPanel(GuiElementContainer area, ref double y, double w)
        {
            AddStudioWrappedText(area, ref y, w,
                Lang.T("Best: transparent PNGs. Use a front view and a side view at the same scale; opaque backgrounds become part of the silhouette. Images are centered without stretching."),
                12, 16, 166, 191, 224, 0.9);
            y += 4;

            BuildVoxPixSlots(area, ref y, w);

            AddStudioSliderRow(area, ref y, w, Lang.T("Width (X)"), 1, 256, 1, voxPixWidth,
                v => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture),
                () => { voxPixWidth = Math.Max(1, voxPixWidth - 1); OnVoxPixParametersChanged(); SetupDialog(); },
                () => { voxPixWidth = Math.Min(256, voxPixWidth + 1); OnVoxPixParametersChanged(); SetupDialog(); },
                v => { voxPixWidth = Math.Max(1, Math.Min(256, (int)Math.Round(v))); },
                v => { voxPixWidth = Math.Max(1, Math.Min(256, (int)Math.Round(v))); OnVoxPixParametersChanged(); });
            AddStudioSliderRow(area, ref y, w, Lang.T("Height (Y)"), 1, 256, 1, voxPixHeight,
                v => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture),
                () => { voxPixHeight = Math.Max(1, voxPixHeight - 1); OnVoxPixParametersChanged(); SetupDialog(); },
                () => { voxPixHeight = Math.Min(256, voxPixHeight + 1); OnVoxPixParametersChanged(); SetupDialog(); },
                v => { voxPixHeight = Math.Max(1, Math.Min(256, (int)Math.Round(v))); },
                v => { voxPixHeight = Math.Max(1, Math.Min(256, (int)Math.Round(v))); OnVoxPixParametersChanged(); });
            AddStudioSliderRow(area, ref y, w, Lang.T("Depth (Z)"), 1, 256, 1, voxPixDepth,
                v => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture),
                () => { voxPixDepth = Math.Max(1, voxPixDepth - 1); OnVoxPixParametersChanged(); SetupDialog(); },
                () => { voxPixDepth = Math.Min(256, voxPixDepth + 1); OnVoxPixParametersChanged(); SetupDialog(); },
                v => { voxPixDepth = Math.Max(1, Math.Min(256, (int)Math.Round(v))); },
                v => { voxPixDepth = Math.Max(1, Math.Min(256, (int)Math.Round(v))); OnVoxPixParametersChanged(); });
            AddStudioSliderRow(area, ref y, w, Lang.T("Colors"), 2, 253, 1, voxPixColors,
                v => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture),
                () => { voxPixColors = Math.Max(2, voxPixColors - 1); OnVoxPixParametersChanged(); SetupDialog(); },
                () => { voxPixColors = Math.Min(253, voxPixColors + 1); OnVoxPixParametersChanged(); SetupDialog(); },
                v => { voxPixColors = Math.Max(2, Math.Min(253, (int)Math.Round(v))); },
                v => { voxPixColors = Math.Max(2, Math.Min(253, (int)Math.Round(v))); OnVoxPixParametersChanged(); });

            area.Add(new VoxelButton(capi, voxPixBusy ? Lang.T("Working…") : Lang.T("Generate preview"),
                () => { OnVoxPixGenerate(false); return true; },
                ElementBounds.Fixed(0, y, w, 34), VoxelButtonStyle.Primary, 13f));
            y += 40;
            if (voxPixBusy)
            {
                area.Add(new VoxelButton(capi, Lang.T("Cancel"), () => { OnVoxPixCancel(); return true; },
                    ElementBounds.Fixed(0, y, w, 28), VoxelButtonStyle.Normal, 12f));
                y += 34;
            }
            AddVoxMessage(area, ref y, w, voxPixStatus, 139, 228, 197);
            AddVoxMessage(area, ref y, w, voxPixError, 255, 145, 125);
            y += 4;
        }

        private void TrackVoxDetailLiveBounds(GuiElementContainer area)
        {
            if (area?.Bounds == null) return;
            double W = area.Bounds.fixedWidth;
            if (W <= 1) return;
            double NewW(double l) => StudioScrollContentWidth(
                Math.Max(150, SharedUi.ClampLeftPane(l) - STUDIO_DETAIL_X));
            bool Tracked(ElementBounds b) => livePaneBounds.Any(e => ReferenceEquals(e.Bounds, b));
            // RegisterStudioScroll and the shared AddStudio* helpers track their own bounds;
            // only raw VOX controls outside those helpers need fallback tracking here.
            foreach (GuiElement el in area.Elements)
            {
                ElementBounds b = el?.Bounds;
                if (b == null || Tracked(b)) continue;
                double x0 = b.fixedX, w0 = b.fixedWidth;
                if (w0 <= 0) continue;
                if (w0 >= W - 0.5)
                {
                    TrackPane(b, l => 0, NewW);
                    continue;
                }
                double pairGap = W - 2.0 * w0;
                bool pair = pairGap >= -0.5 && pairGap <= 20;
                if (pair && x0 < 0.5)
                {
                    double gap = pairGap;
                    TrackPane(b, l => 0, l => Math.Max(10, (NewW(l) - gap) / 2.0));
                }
                else if (pair && Math.Abs(x0 - (w0 + pairGap)) < 0.75)
                {
                    double gap = pairGap;
                    TrackPane(b, l => Math.Max(10, (NewW(l) - gap) / 2.0) + gap,
                        l => Math.Max(10, (NewW(l) - gap) / 2.0));
                }
                else if (x0 > W * 0.5)
                {
                    double right = W - x0;
                    TrackPane(b, l => NewW(l) - right, l => w0);
                }
                else if (w0 >= 60)
                {
                    double right = W - x0 - w0;
                    TrackPane(b, l => x0, l => Math.Max(10, NewW(l) - x0 - right));
                }
            }
        }

        private void OnVoxPixParametersChanged()
        {
            CancelVoxPixPending();
            voxPixStatus = "";
            voxPixError = "";
            // Keep the last successful PixHull preview saveable until a new generation succeeds.
            needsRecompose = true;
        }

        // ================================================================
        // AI / MCP / PixHull actions
        // ================================================================

        private void OpenVoxTaskPopup()
        {
            var popup = new TextInputPopup(capi, Lang.T("VOX task"), voxTaskText, multiline: true);
            popup.OnSave = text =>
            {
                string next = (text ?? "").Trim();
                if (string.Equals(next, voxTaskText, StringComparison.Ordinal)) return;
                voxTaskText = next;
                CancelVoxAiWork();
                CancelVoxMcpWork();
                voxAiStatus = "";
                voxAiError = "";
                voxMcpStatus = "";
                voxMcpError = "";
                ClearVoxResult();
                needsRecompose = true;
            };
            popup.TryOpen();
        }

        private void OpenVoxModelPopup()
        {
            var popup = new TextInputPopup(capi, Lang.T("AI model"), voxAiModel);
            popup.OnSave = text =>
            {
                string next = (text ?? "").Trim();
                if (string.Equals(next, voxAiModel, StringComparison.Ordinal)) return;
                voxAiModel = next;
                CancelVoxAiWork();
                voxAiStatus = "";
                voxAiError = "";
                ClearVoxResult();
                needsRecompose = true;
            };
            popup.TryOpen();
        }

        private void OpenVoxEndpointPopup()
        {
            var popup = new TextInputPopup(capi, Lang.T("Full endpoint URL (example: https://host/v1/chat/completions)"), voxAiEndpoint);
            popup.OnSave = text =>
            {
                string next = (text ?? "").Trim();
                if (string.Equals(next, voxAiEndpoint, StringComparison.Ordinal)) return;
                voxAiEndpoint = next;
                voxAiToken = "";
                CancelVoxAiWork();
                voxAiStatus = "";
                voxAiError = "";
                ClearVoxResult();
                needsRecompose = true;
            };
            popup.TryOpen();
        }

        private void OpenVoxTokenPopup()
        {
            // Never seed the popup with an existing secret; it stays only in memory.
            var popup = new TextInputPopup(capi, Lang.T("AI API token (kept in memory only)"), "", maskInput: true);
            popup.OnSave = text =>
            {
                CancelVoxAiWork();
                voxAiToken = (text ?? "").Trim();
                voxAiStatus = "";
                voxAiError = "";
                needsRecompose = true;
            };
            popup.TryOpen();
        }

        private void ClearVoxToken()
        {
            CancelVoxAiWork();
            voxAiToken = "";
            voxAiStatus = "";
            voxAiError = "";
            needsRecompose = true;
        }

        private void CycleVoxProvider(int direction)
        {
            int idx = Array.IndexOf(VOX_PROVIDERS, voxAiProvider);
            if (idx < 0) idx = 0;
            idx = (idx + direction + VOX_PROVIDERS.Length) % VOX_PROVIDERS.Length;
            string next = VOX_PROVIDERS[idx];
            if (string.Equals(next, voxAiProvider, StringComparison.Ordinal)) return;
            voxAiProvider = next;
            // Provider and Custom endpoint changes invalidate the token to prevent
            // sending it to a different server.
            voxAiEndpoint = "";
            voxAiToken = "";
            CancelVoxAiWork();
            voxAiStatus = "";
            voxAiError = "";
            ClearVoxResult();
            needsRecompose = true;
            SetupDialog();
        }

        private string EffectiveVoxEndpoint()
            => voxAiProvider == "Custom" ? voxAiEndpoint : "";

        private string EffectiveVoxToken()
            => voxAiProvider == "Ollama" ? "" : voxAiToken;

        private void OnVoxAiGenerate()
        {
            OnVoxAiUxGenerate();
        }

        private void OnVoxAiCancel()
        {
            if (!voxAiBusy) return;
            CancelVoxAiWork(discardTask: true);
            ClearVoxAiTiming(Lang.T("Cancelled"));
            voxAiStatus = Lang.T("Cancelled.");
            voxAiError = "";
            ClearVoxAiRequestContext();
            needsRecompose = true;
        }

        private void ClearVoxAiRequestContext()
        {
            voxAiReqProvider = "";
            voxAiReqEndpoint = "";
            voxAiReqModel = "";
            voxAiReqToken = "";
        }

        private bool ApplyVoxAiDsl(string dsl, PromptBuildResult result,
            string successStatus, string successError, out string applyError)
        {
            bool applied = TryApplyVoxDslResult(dsl, result, "ai_vox", null, out applyError);
            FinishVoxAiElapsed();
            voxAiOperation = "";
            if (applied)
            {
                voxAiStage = Lang.T("Completed");
                voxAiStatus = successStatus;
                voxAiError = successError;
            }
            else
            {
                voxAiStage = Lang.T("Failed");
                voxAiStatus = Lang.T("The preview could not be built; the previous model was kept.");
                voxAiError = applyError;
            }
            return applied;
        }

        private void PumpVoxAiWork()
        {
            UpdateVoxAiElapsed();
            var task = voxAiTask;
            if (task == null || !task.IsCompleted) return;
            int gen = voxAiGeneration;
            bool isCheck = voxAiTaskIsCheck;
            voxAiTask = null;
            if (gen != voxAiGeneration)
            {
                ObserveVoxTask(task);
                return;
            }
            FinishVoxAiElapsed();
            voxAiOperation = "";

            if (task.IsCanceled)
            {
                voxAiBusy = false;
                voxAiTaskIsCheck = false;
                voxAiFirstDsl = null;
                voxAiFirstResult = null;
                ClearVoxAiRequestContext();
                voxAiStage = Lang.T("Cancelled");
                voxAiStatus = Lang.T("Cancelled.");
                try { voxAiCts?.Dispose(); } catch { }
                voxAiCts = null;
                needsRecompose = true;
                return;
            }

            if (task.IsFaulted)
            {
                Exception ex = task.Exception?.GetBaseException() ?? new Exception("AI request failed.");
                if (ex is OperationCanceledException)
                {
                    voxAiBusy = false;
                    voxAiTaskIsCheck = false;
                    voxAiFirstDsl = null;
                    voxAiFirstResult = null;
                    ClearVoxAiRequestContext();
                    voxAiStage = Lang.T("Cancelled");
                    voxAiStatus = Lang.T("Cancelled.");
                    try { voxAiCts?.Dispose(); } catch { }
                    voxAiCts = null;
                    needsRecompose = true;
                    return;
                }
                if (isCheck && voxAiFirstResult != null)
                {
                    // The extra check must not discard the first locally valid result.
                    string firstDsl = voxAiFirstDsl;
                    var firstResult = voxAiFirstResult;
                    voxAiFirstDsl = null;
                    voxAiFirstResult = null;
                    voxAiBusy = false;
                    voxAiTaskIsCheck = false;
                    ClearVoxAiRequestContext();
                    try { voxAiCts?.Dispose(); } catch { }
                    voxAiCts = null;
                    ApplyVoxAiDsl(firstDsl, firstResult,
                        Lang.T("Extra AI check was not performed; showing the first valid result."),
                        LocalizeVoxAiError(ex), out _);
                    needsRecompose = true;
                    return;
                }
                voxAiBusy = false;
                voxAiTaskIsCheck = false;
                ClearVoxAiRequestContext();
                try { voxAiCts?.Dispose(); } catch { }
                voxAiCts = null;
                voxAiStage = Lang.T("Failed");
                voxAiStatus = Lang.T("AI request failed.");
                voxAiError = LocalizeVoxAiError(ex);
                needsRecompose = true;
                return;
            }

            string response;
            try { response = task.GetAwaiter().GetResult() ?? ""; }
            catch (Exception ex)
            {
                voxAiBusy = false;
                voxAiTaskIsCheck = false;
                ClearVoxAiRequestContext();
                try { voxAiCts?.Dispose(); } catch { }
                voxAiCts = null;
                voxAiStage = Lang.T("Failed");
                voxAiStatus = Lang.T("AI request failed.");
                voxAiError = LocalizeVoxAiError(ex);
                needsRecompose = true;
                return;
            }

            if (isCheck)
            {
                string firstDsl = voxAiFirstDsl;
                var firstResult = voxAiFirstResult;
                voxAiFirstDsl = null;
                voxAiFirstResult = null;
                voxAiBusy = false;
                voxAiTaskIsCheck = false;
                ClearVoxAiRequestContext();
                try { voxAiCts?.Dispose(); } catch { }
                voxAiCts = null;

                string checkedDsl = CleanVoxDsl(response);
                PromptBuildResult checkResult = string.IsNullOrWhiteSpace(checkedDsl)
                    ? null : PromptShapeGenerator.Build(checkedDsl);
                if (checkResult != null && checkResult.Ok)
                {
                    ApplyVoxAiDsl(checkedDsl, checkResult,
                        Lang.T("AI model checked."), "", out _);
                }
                else
                {
                    ApplyVoxAiDsl(firstDsl, firstResult,
                        Lang.T("Extra AI check did not return valid DSL; showing the first valid result."),
                        checkResult == null
                            ? Lang.T("AI provider returned an empty response.")
                            : FormatPromptIssues(checkResult),
                        out _);
                }
                needsRecompose = true;
                return;
            }

            string dsl = CleanVoxDsl(response);
            PromptBuildResult result = string.IsNullOrWhiteSpace(dsl)
                ? null : PromptShapeGenerator.Build(dsl);
            if (result == null || !result.Ok)
            {
                voxAiBusy = false;
                ClearVoxAiRequestContext();
                try { voxAiCts?.Dispose(); } catch { }
                voxAiCts = null;
                voxAiStage = Lang.T("Failed");
                voxAiStatus = Lang.T("AI response failed local validation.");
                voxAiError = result == null
                    ? Lang.T("AI provider returned an empty response.")
                    : FormatPromptIssues(result);
                needsRecompose = true;
                return;
            }

            if (voxAiCheckEnabled)
            {
                string checkPrompt = BuildVoxCheckPrompt(dsl);
                if (Encoding.UTF8.GetByteCount(checkPrompt) > VoxAiClient.MaxPromptBytes)
                {
                    // Never truncate DSL or lose the first valid result.
                    voxAiBusy = false;
                    ClearVoxAiRequestContext();
                    try { voxAiCts?.Dispose(); } catch { }
                    voxAiCts = null;
                    ApplyVoxAiDsl(dsl, result,
                        Lang.T("Extra AI check skipped (prompt limit); showing the first valid result."),
                        "", out _);
                    needsRecompose = true;
                    return;
                }
                voxAiFirstDsl = dsl;
                voxAiFirstResult = result;
                voxAiTaskIsCheck = true;
                voxAiStage = Lang.T("Running extra AI check");
                voxAiStatus = Lang.T("Running extra AI check…");
                voxAiError = "";
                var checkCts = voxAiCts;
                var request = GetVoxAiRequestFunction();
                try
                {
                    voxAiTask = request(voxAiReqProvider, voxAiReqEndpoint, voxAiReqModel,
                        voxAiReqToken, checkPrompt, checkCts?.Token ?? CancellationToken.None);
                }
                catch (Exception ex)
                {
                    // Keep the first valid result if launching the optional check fails.
                    voxAiFirstDsl = null;
                    voxAiFirstResult = null;
                    voxAiBusy = false;
                    voxAiTaskIsCheck = false;
                    ClearVoxAiRequestContext();
                    try { voxAiCts?.Dispose(); } catch { }
                    voxAiCts = null;
                    ApplyVoxAiDsl(dsl, result,
                        Lang.T("Extra AI check was not performed; showing the first valid result."),
                        LocalizeVoxAiError(ex), out _);
                }
                needsRecompose = true;
                return;
            }

            voxAiBusy = false;
            ClearVoxAiRequestContext();
            try { voxAiCts?.Dispose(); } catch { }
            voxAiCts = null;
            ApplyVoxAiDsl(dsl, result, Lang.T("AI model ready."), "", out _);
            needsRecompose = true;
        }

        private void OnVoxCopyPrompt()
        {
            string task = string.IsNullOrWhiteSpace(voxTaskText)
                ? "(describe the shape you want)" : voxTaskText;
            try
            {
                capi.Forms.SetClipboardText(BuildVoxTaskPrompt(task));
                if (string.IsNullOrEmpty(voxAiError)) voxAiStatus = Lang.T("AI prompt copied.");
            }
            catch (Exception ex)
            {
                voxAiError = Lang.T("Clipboard is unavailable: ") + ex.Message;
            }
            needsRecompose = true;
        }

        private void OnVoxCopyDsl()
        {
            if (string.IsNullOrEmpty(voxCurrentDsl))
            {
                voxAiError = Lang.T("No DSL to copy.");
                needsRecompose = true;
                return;
            }
            try { capi.Forms.SetClipboardText(voxCurrentDsl); voxAiStatus = Lang.T("DSL copied."); }
            catch (Exception ex) { voxAiError = Lang.T("Clipboard is unavailable: ") + ex.Message; }
            needsRecompose = true;
        }

        private void OnVoxPasteDsl()
        {
            string text;
            try { text = capi.Forms.GetClipboardText() ?? ""; }
            catch (Exception ex)
            {
                voxAiError = Lang.T("Clipboard is unavailable: ") + ex.Message;
                needsRecompose = true;
                return;
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                voxAiError = Lang.T("Clipboard is empty.");
                needsRecompose = true;
                return;
            }
            string cleaned = CleanVoxDsl(text);
            PromptBuildResult result = PromptShapeGenerator.Build(cleaned);
            if (result == null || !result.Ok)
            {
                voxAiError = result == null ? Lang.T("The DSL is empty.") : FormatPromptIssues(result);
                voxAiStatus = Lang.T("DSL failed local validation; the previous model was kept.");
                needsRecompose = true;
                return;
            }
            // Build the preview before superseding pending AI or MCP work.
            if (!TryApplyVoxDslResult(cleaned, result, "ai_vox", null, out string applyError))
            {
                voxAiStatus = Lang.T("The preview could not be built; the previous model was kept.");
                voxAiError = applyError;
                needsRecompose = true;
                return;
            }
            // A valid manual paste supersedes any pending AI or MCP response.
            if (voxAiTask != null)
            {
                CancelVoxAiWork(discardTask: true);
                voxAiStatus = Lang.T("Cancelled.");
                voxAiError = "";
            }
            if (voxMcpTask != null)
            {
                CancelVoxMcpWork(discardTask: true);
                voxMcpStatus = Lang.T("Cancelled.");
                voxMcpError = "";
            }
            voxAiStatus = Lang.T("DSL validated locally and loaded into the preview.");
            voxAiError = "";
            needsRecompose = true;
        }

        private bool TryApplyVoxDslResult(string dsl, PromptBuildResult result, string modelName,
            string status, out string error)
        {
            error = "";
            if (result == null || !result.Ok || result.Shape == null)
            {
                error = Lang.T("The DSL is empty.");
                return false;
            }
            if (!ApplyVoxShape(result.Shape, modelName, out error)) return false;
            voxCurrentDsl = dsl ?? "";
            voxCurrentPromptResult = result;
            OnVoxCurrentModelReplaced();
            CommitVoxHistory();
            RememberVoxSessionModel(VOX_MODE_AI, result.Shape, modelName, dsl, result);
            if (!string.IsNullOrEmpty(status)) voxAiStatus = status;
            return true;
        }

        private static int CountVoxFilledUpToLimit(GeneratedShape shape)
        {
            if (shape?.Voxels == null) return 0;
            int count = 0;
            foreach (byte v in shape.Voxels)
            {
                if (v == 0) continue;
                if (++count > VoxMaxFilledVoxels) return count;
            }
            return count;
        }

        private static string VoxFilledLimitError()
        {
            return string.Format(CultureInfo.InvariantCulture,
                Lang.T("The model has too many filled voxels; the VOX limit is {0}."),
                VoxMaxFilledVoxels);
        }

        private static string VoxMcpPromptLimitError()
        {
            return string.Format(CultureInfo.InvariantCulture,
                Lang.T("Task exceeds the MCP prompt limit ({0} characters)."), VoxMcpPromptChars);
        }

        private LoadedTexture CreateVoxPreviewTexture(VoxelsStorage storage, byte[][] paletteOverride)
        {
            voxPreviewBuilds++;
            voxLastPreviewOverride = paletteOverride;
            var factory = voxPreviewFactory;
            if (factory != null) return factory(storage);
            return ModelPreview.CreatePreviewTexture3D(
                capi, storage, 384, genPreviewYaw, genPreviewPitch, paletteOverride);
        }

        private void RebuildVoxPreviewTexture()
        {
            if (cachedGeneratorStorage == null) return;
            LoadedTexture next;
            try
            {
                next = CreateVoxPreviewTexture(cachedGeneratorStorage,
                    BuildGenPaletteOverride(cachedGeneratorStorage));
            }
            catch { return; }
            if (next == null) return;
            var oldPreview = generatorPreview;
            generatorPreview = next;
            try { oldPreview?.Dispose(); } catch { }
        }

        private static bool VoxMappingsEqual(MaterialMapping a, MaterialMapping b)
        {
            int ac = a?.AssignedCount ?? 0;
            int bc = b?.AssignedCount ?? 0;
            if (ac != bc) return false;
            if (ac == 0) return true;
            foreach (var kv in a.Assignments)
            {
                if (!b.Assignments.TryGetValue(kv.Key, out string code) ||
                    !string.Equals(code, kv.Value, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        private void SyncVoxSavedStateAfterMapping()
        {
            if (voxCurrentShape == null || cachedGeneratorStorage == null ||
                !ReferenceEquals(voxSavedShape, voxCurrentShape))
            {
                voxCurrentSaved = false;
                return;
            }
            string sig = PaletteSignature(cachedGeneratorStorage);
            bool mappingValid = cachedGeneratorStorage.IsColored && genPickedMapping != null &&
                !genPickedMapping.IsEmpty && !string.IsNullOrEmpty(genPickedSignature) &&
                genPickedSignature == sig;
            MaterialMapping current = mappingValid ? genPickedMapping : new MaterialMapping();
            voxCurrentSaved = voxSavedPaletteSignature == sig &&
                VoxMappingsEqual(voxSavedMapping, current);
        }

        private void SetVoxSaveError(string message)
        {
            if (voxMode == VOX_MODE_PIXHULL)
            {
                voxPixError = message;
                voxPixStatus = "";
            }
            else if (voxAiMethod == VOX_AI_METHOD_MCP)
            {
                voxMcpError = message;
                voxMcpStatus = "";
            }
            else
            {
                voxAiError = message;
                voxAiStatus = "";
            }
            needsRecompose = true;
        }

        private bool ApplyVoxShape(GeneratedShape shape, string modelName, out string error,
            MaterialMapping mapping = null, string mappingSignature = null)
        {
            error = "";
            int filled = CountVoxFilledUpToLimit(shape);
            if (filled == 0)
            {
                error = Lang.T("Generated shape is empty.");
                return false;
            }
            if (filled > VoxMaxFilledVoxels)
            {
                error = VoxFilledLimitError();
                return false;
            }

            MaterialMapping restoredMapping = null;
            string restoredSignature = null;
            if (!TryBuildGeneratedPreview(shape, modelName ?? "vox_model",
                    out VoxelsStorage newStorage, out GenStats newStats, out LoadedTexture newPreview,
                    out error, s =>
                    {
                        restoredSignature = PaletteSignature(s);
                        byte[][] paletteOverride = null;
                        if (s.IsColored && mapping != null && !mapping.IsEmpty &&
                            !string.IsNullOrEmpty(mappingSignature) &&
                            mappingSignature == restoredSignature)
                        {
                            restoredMapping = mapping.Clone();
                            s.MaterialMapping = restoredMapping.Clone();
                            paletteOverride = BlockColorPicker.BuildPaletteOverride(
                                capi, restoredMapping, s.UsedPaletteIndices);
                        }
                        return CreateVoxPreviewTexture(s, paletteOverride);
                    }, VoxMaxFilledVoxels, clearPaletteMapping: true))
                return false;

            // Swap only after the new preview exists so a failed response
            // never destroys the last valid model.
            var oldPreview = generatorPreview;
            generatorPreview = newPreview;
            cachedGeneratorStorage = newStorage;
            genStats = newStats;
            genPickedMapping = restoredMapping;
            genPickedSignature = restoredSignature ?? PaletteSignature(newStorage);
            voxCurrentShape = shape;
            voxModelName = string.IsNullOrWhiteSpace(modelName) ? "vox_model" : modelName;
            voxCurrentSaved = false;
            voxSavedShape = null;
            voxSavedMapping = null;
            voxSavedPaletteSignature = "";
            try { oldPreview?.Dispose(); } catch { }
            UpdateStudioStatsUI(genStats);
            needsRecompose = true;
            return true;
        }

        private void OnVoxMcpToggle()
        {
            if (voxMcpServer == null)
            {
                try
                {
                    var server = new VoxMcpServer();
                    string url = server.Start();
                    voxMcpServer = server;
                    voxMcpManualStopped = false;
                    voxMcpUrl = url ?? "";
                    voxMcpStatus = Lang.T("MCP server started (opt-in).");
                    voxMcpError = "";
                    SyncVoxMcpPublishedModel();
                    RefreshVoxMcpPendingPushes();
                }
                catch (Exception ex)
                {
                    voxMcpServer = null;
                    voxMcpUrl = "";
                    voxMcpError = Lang.T("MCP server failed to start: ") + ex.Message;
                    voxMcpStatus = "";
                }
            }
            else
            {
                voxMcpManualStopped = true;
                StopVoxMcpServer(Lang.T("MCP server stopped."));
            }
            needsRecompose = true;
            SetupDialog();
        }


        private void OnVoxMcpRequest()
        {
            if (voxMcpBusy) return;
            if (voxMcpServer == null)
            {
                voxMcpError = Lang.T("Start the MCP server first.");
                voxMcpStatus = "";
                needsRecompose = true;
                return;
            }
            string task = (voxTaskText ?? "").Trim();
            if (task.Length == 0)
            {
                voxMcpError = Lang.T("Enter a task first.");
                voxMcpStatus = "";
                needsRecompose = true;
                return;
            }
            string prompt = BuildVoxTaskPrompt(task);
            if (prompt.Length > VoxMcpPromptChars)
            {
                voxMcpError = VoxMcpPromptLimitError();
                voxMcpStatus = "";
                needsRecompose = true;
                return;
            }
            StartVoxMcpRequest(prompt);
        }

        private void StartVoxMcpRequest(string prompt)
        {
            var server = voxMcpServer;
            if (server == null)
            {
                voxMcpError = Lang.T("Start the MCP server first.");
                voxMcpStatus = "";
                needsRecompose = true;
                return;
            }
            CancelVoxMcpWork();
            if (voxAiTask != null)
            {
                CancelVoxAiWork(discardTask: true);
                ClearVoxAiTiming(Lang.T("Cancelled"));
                voxAiStatus = Lang.T("Cancelled.");
                voxAiError = "";
            }
            voxMcpGeneration++;
            var cts = new CancellationTokenSource();
            voxMcpCts = cts;
            voxMcpBusy = true;
            voxMcpStatus = Lang.T("Waiting for MCP client to return DSL…");
            voxMcpError = "";
            try
            {
                voxMcpTask = server.RequestAsync(prompt, cts.Token);
            }
            catch (Exception ex)
            {
                voxMcpTask = null;
                voxMcpBusy = false;
                voxMcpCts = null;
                try { cts.Dispose(); } catch { }
                voxMcpStatus = "";
                voxMcpError = LocalizeVoxMcpError(ex);
            }
            needsRecompose = true;
        }

        private void OnVoxMcpCancel()
        {
            if (!voxMcpBusy) return;
            CancelVoxMcpWork(discardTask: true);
            voxMcpStatus = Lang.T("Cancelled.");
            voxMcpError = "";
            needsRecompose = true;
        }

        private void PumpVoxMcpWork()
        {
            RefreshVoxMcpPendingPushes();
            var task = voxMcpTask;
            if (task == null || !task.IsCompleted) return;
            int gen = voxMcpGeneration;
            voxMcpTask = null;
            if (gen != voxMcpGeneration)
            {
                ObserveVoxTask(task);
                return;
            }
            voxMcpBusy = false;
            try { voxMcpCts?.Dispose(); } catch { }
            voxMcpCts = null;

            if (task.IsCanceled)
            {
                voxMcpStatus = Lang.T("Cancelled.");
                voxMcpError = "";
                needsRecompose = true;
                return;
            }
            if (task.IsFaulted)
            {
                voxMcpStatus = Lang.T("MCP request failed.");
                voxMcpError = LocalizeVoxMcpError(task.Exception?.GetBaseException());
                needsRecompose = true;
                return;
            }
            string dsl = CleanVoxDsl(task.GetAwaiter().GetResult() ?? "");
            if (dsl.Length > VoxMcpServer.MaxDslChars)
            {
                voxMcpStatus = Lang.T("MCP response rejected.");
                voxMcpError = Lang.T("MCP returned DSL exceeding the 32768 character limit.");
                needsRecompose = true;
                return;
            }
            // Reject stale responses after mode switch, tab change or close.
            if (!IsVoxStudioTab || voxMode != VOX_MODE_AI)
            {
                needsRecompose = true;
                return;
            }
            PromptBuildResult result = string.IsNullOrWhiteSpace(dsl)
                ? null : PromptShapeGenerator.Build(dsl);
            if (result == null || !result.Ok)
            {
                voxMcpStatus = Lang.T("MCP response failed local validation; the previous model was kept.");
                voxMcpError = result == null
                    ? Lang.T("MCP client returned an empty response.")
                    : FormatPromptIssues(result);
                needsRecompose = true;
                return;
            }
            if (TryApplyVoxDslResult(dsl, result, "ai_vox", null, out string applyError))
            {
                voxMcpStatus = Lang.T("MCP DSL validated locally and loaded into the preview.");
                voxMcpError = "";
            }
            else
            {
                voxMcpStatus = Lang.T("The preview could not be built; the previous model was kept.");
                voxMcpError = applyError;
            }
            needsRecompose = true;
        }

        private void OnVoxPixGenerate(bool saveAfter)
        {
            EnsureVoxDefaults();
            if (voxPixTask != null)
            {
                if (saveAfter && voxPixSaveAfterCommit)
                {
                    // The running job already saves this model; ignore a duplicate click.
                    needsRecompose = true;
                    return;
                }
                // Coalesce repeated clicks into one pending request: no unbounded queue.
                voxPixPending = true;
                voxPixPendingSave = voxPixPendingSave || saveAfter;
                voxPixStatus = Lang.T("Generation already running; the latest request will run next.");
                needsRecompose = true;
                return;
            }
            StartVoxPixGeneration(saveAfter);
        }

        private void StartVoxPixGeneration(bool saveAfter)
        {
            int gen = ++voxPixGeneration;
            string[] paths = new string[6];
            for (int i = 0; i < paths.Length; i++)
                paths[i] = string.IsNullOrWhiteSpace(voxPixPaths[i]) ? null : voxPixPaths[i];
            int w = voxPixWidth, h = voxPixHeight, d = voxPixDepth, colors = voxPixColors;
            voxPixBusy = true;
            voxPixSaveAfterCommit = saveAfter;
            voxPixPending = false;
            voxPixPendingSave = false;
            voxPixError = "";
            voxPixStatus = Lang.T("Generating PixHull in the background…");
            voxPixTaskGeneration = gen;
            var generator = voxPixGenerator ?? VoxPixHull.Generate;
            voxPixTask = Task.Run(() =>
            {
                GeneratedShape shape = generator(paths, w, h, d, colors);
                if (CountVoxFilledUpToLimit(shape) > VoxMaxFilledVoxels)
                    throw new VoxVoxelLimitException();
                return shape;
            });
            needsRecompose = true;
        }

        private void OnVoxPixCancel()
        {
            if (!voxPixBusy) return;
            CancelVoxPixPending();
            // VoxPixHull.Generate has no cancellation token, so the running CPU
            // task is ignored when it finishes and no queued request is started.
            voxPixStatus = Lang.T("Cancelled; the current background calculation will be ignored.");
            voxPixError = "";
            needsRecompose = true;
        }

        private void PumpVoxPixWork()
        {
            var task = voxPixTask;
            if (task == null || !task.IsCompleted) return;
            int taskGen = voxPixTaskGeneration;
            int gen = voxPixGeneration;
            bool saveAfter = voxPixSaveAfterCommit;
            bool pending = voxPixPending;
            bool pendingSave = voxPixPendingSave;
            voxPixTask = null;
            voxPixTaskGeneration = 0;
            voxPixBusy = false;
            voxPixSaveAfterCommit = false;
            voxPixPending = false;
            voxPixPendingSave = false;

            if (taskGen == gen && gen == voxPixGeneration)
            {
                if (task.IsCanceled)
                {
                    voxPixStatus = Lang.T("Cancelled.");
                    voxPixError = "";
                }
                else if (task.IsFaulted)
                {
                    voxPixStatus = Lang.T("PixHull failed.");
                    voxPixError = LocalizeVoxPixError(task.Exception?.GetBaseException());
                }
                else
                {
                    GeneratedShape shape = task.GetAwaiter().GetResult();
                    voxPixError = "";
                    if (ApplyVoxShape(shape, "pixhull", out string applyError))
                    {
                        voxPixStatus = Lang.T("PixHull model ready.");
                        voxCurrentDsl = "";
                        voxCurrentPromptResult = null;
                        OnVoxCurrentModelReplaced();
                        RememberVoxSessionModel(VOX_MODE_PIXHULL, shape, "pixhull", "", null);
                        if (saveAfter) SaveVoxCurrentShape();
                    }
                    else
                    {
                        voxPixStatus = Lang.T("PixHull failed.");
                        voxPixError = applyError;
                    }
                }
            }
            else
            {
                ObserveVoxTask(task);
            }
            // If a newer click arrived while this task was running, start one latest
            // request after it finishes. Further clicks coalesce into the same flag.
            if (pending && IsVoxStudioTab && voxMode == VOX_MODE_PIXHULL)
                StartVoxPixGeneration(pendingSave);
            needsRecompose = true;
        }

        private void OnVoxFooterAction()
        {
            if (voxMode == VOX_MODE_PIXHULL)
            {
                if (voxCurrentShape != null)
                {
                    SaveVoxCurrentShape();
                    return;
                }
                OnVoxPixGenerate(true);
                return;
            }
            if (voxCurrentShape == null)
            {
                SetVoxSaveError(Lang.T("Generate or validate a model first."));
                return;
            }
            SaveVoxCurrentShape();
        }

        private void SaveVoxCurrentShape()
        {
            if (voxCurrentShape == null)
            {
                SetVoxSaveError(Lang.T("Generate or validate a model first."));
                return;
            }
            string name = string.IsNullOrWhiteSpace(voxModelName) ? "vox_model" : voxModelName;
            VoxelsStorage storage;
            string paletteSig;
            MaterialMapping verifiedMapping;
            try
            {
                storage = VoxelArrayConverter.FromShape(voxCurrentShape, name);
                if (storage == null || storage.GetBlockCount() == 0)
                {
                    SetVoxSaveError(Lang.T("Generated shape is empty."));
                    return;
                }
                paletteSig = PaletteSignature(storage);
                verifiedMapping = null;
                if (storage.IsColored && genPickedMapping != null && !genPickedMapping.IsEmpty &&
                    !string.IsNullOrEmpty(genPickedSignature) && genPickedSignature == paletteSig)
                    verifiedMapping = genPickedMapping.Clone();
                else
                    genPickedMapping = null;
                genPickedSignature = paletteSig;
            }
            catch (Exception ex)
            {
                capi.ShowChatMessage($"[AutoChisel] Save failed: {ex.Message}");
                SetVoxSaveError(Lang.T("Save failed: ") + Lang.T(ex.Message ?? ""));
                return;
            }

            if (ReferenceEquals(voxSavedShape, voxCurrentShape) && voxCurrentSaved &&
                voxSavedPaletteSignature == paletteSig &&
                VoxMappingsEqual(voxSavedMapping, verifiedMapping ?? new MaterialMapping()))
            {
                SetVoxSaveError(Lang.T("This model is already saved."));
                return;
            }

            try
            {
                string path = ModPaths.UniqueModelPath(SanitizeFilename(name), out string savedFname);
                VoxFileWriter.Write(path, voxCurrentShape);
                if (verifiedMapping != null)
                {
                    string keyNoExt = ModPaths.StripVoxExtension(savedFname);
                    RegisterMappingForFile(keyNoExt, verifiedMapping);
                    capi.ShowChatMessage(
                        $"[AutoChisel] Saved model: {savedFname} (with {verifiedMapping.AssignedCount} pre-mapped materials)");
                }
                else
                {
                    capi.ShowChatMessage($"[AutoChisel] Saved model: {savedFname}");
                }
                NotifyModelSaved();
                voxSavedShape = voxCurrentShape;
                voxSavedMapping = verifiedMapping?.Clone() ?? new MaterialMapping();
                voxSavedPaletteSignature = paletteSig;
                voxCurrentSaved = true;
                genPickedMapping = verifiedMapping?.Clone();
                if (cachedGeneratorStorage != null)
                    cachedGeneratorStorage.MaterialMapping = verifiedMapping?.Clone() ?? new MaterialMapping();
            }
            catch (Exception e)
            {
                capi.ShowChatMessage($"[AutoChisel] Save failed: {e.Message}");
                SetVoxSaveError(Lang.T("Save failed: ") + Lang.T(e.Message ?? ""));
                return;
            }

            // Saving from VOX Studio keeps the current preview/editing state; loading is an explicit Models action.
        }

        // ================================================================
        // Prompt construction and local validation helpers
        // ================================================================

        private static string VoxDslGrammar()
        {
            return
                "size X Y Z\n" +
                "color NAME #RRGGBB\n" +
                "+box X0 Y0 Z0 X1 Y1 Z1 COLOR\n" +
                "-box X0 Y0 Z0 X1 Y1 Z1\n" +
                "+shell X0 Y0 Z0 X1 Y1 Z1 T COLOR\n" +
                "-shell X0 Y0 Z0 X1 Y1 Z1 T\n" +
                "+sphere CX CY CZ R COLOR\n" +
                "-sphere CX CY CZ R\n" +
                "+ellipsoid CX CY CZ RX RY RZ COLOR\n" +
                "-ellipsoid CX CY CZ RX RY RZ\n" +
                "+cylinder X Y0 Z R H COLOR\n" +
                "-cylinder X Y0 Z R H\n" +
                "+capsule X0 Y0 Z0 X1 Y1 Z1 R COLOR\n" +
                "-capsule X0 Y0 Z0 X1 Y1 Z1 R\n" +
                "+cone X Y0 Z R0 R1 H COLOR\n" +
                "-cone X Y0 Z R0 R1 H\n" +
                "mirror X|Y|Z PLANE";
        }

        private static string VoxDslRules()
        {
            return
                "Rules: one command per line; keywords are case-insensitive; // starts a comment; size must be the first command and appear once; " +
                "colors must be declared with color before use; a + primitive needs a COLOR name, a - primitive has the same arguments without COLOR and carves; " +
                "box coordinates are inclusive; cylinder/cone are vertical with Y0..Y0+H-1; mirror copies current voxels across the plane; Y is up, X right, Z depth, front -Z (face the viewer at low Z; back at high Z). " +
                "Limits: each axis 1.." + PromptShapeGenerator.MaxDimension + "; grid volume <= " + PromptShapeGenerator.MaxGridVolume +
                " voxels; palette <= " + PromptShapeGenerator.MaxColors + " colors; source <= " + PromptShapeGenerator.MaxSourceChars +
                " characters; <= " + PromptShapeGenerator.MaxLines + " lines; <= " + PromptShapeGenerator.MaxCommands +
                " shapes/mirrors; work <= " + PromptShapeGenerator.MaxWork + " checked cells.";
        }

        internal string BuildVoxTaskPrompt(string task)
        {
            EnsureVoxAiUxDefaults();
            var sb = new StringBuilder();
            sb.AppendLine("Create a voxel model for Vintage Story using ONLY the restricted DSL below.");
            sb.AppendLine("Return ONLY the DSL text: no markdown fences, no commentary, no extra files.");
            sb.AppendLine("DSL:");
            sb.AppendLine(VoxDslGrammar());
            sb.AppendLine(VoxDslRules());
            sb.AppendLine();
            sb.AppendLine(BuildVoxAiCreateSpecification());
            sb.AppendLine("Task:");
            sb.AppendLine(task ?? "");
            return sb.ToString();
        }

        internal string BuildVoxCheckPrompt(string dsl)
        {
            EnsureVoxAiUxDefaults();
            var sb = new StringBuilder();
            sb.AppendLine("Check and, if needed, correct the following voxel model DSL for the task.");
            sb.AppendLine("Return ONLY the corrected complete DSL in the same restricted format; no markdown fences or commentary.");
            sb.AppendLine("DSL:");
            sb.AppendLine(VoxDslGrammar());
            sb.AppendLine(VoxDslRules());
            sb.AppendLine();
            sb.AppendLine(BuildVoxAiCreateSpecification());
            sb.AppendLine("Task:");
            sb.AppendLine(voxTaskText ?? "");
            sb.AppendLine("Current DSL:");
            sb.AppendLine(dsl ?? "");
            return sb.ToString();
        }

        private static string CleanVoxDsl(string raw)
        {
            string text = (raw ?? "").Trim();
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1).Trim();
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                int firstLineEnd = text.IndexOf('\n');
                if (firstLineEnd >= 0)
                {
                    int end = text.LastIndexOf("```", StringComparison.Ordinal);
                    if (end > firstLineEnd)
                        text = text.Substring(firstLineEnd + 1, end - firstLineEnd - 1).Trim();
                }
            }
            return text;
        }

        private string FormatPromptIssues(PromptBuildResult result)
        {
            if (result == null) return "";
            var lines = new List<string>();
            foreach (var issue in result.Errors)
                lines.Add(FormatPromptIssue(issue));
            return string.Join("\n", lines);
        }

        private string VoxResultWarnings(PromptBuildResult result)
        {
            if (result == null || result.Warnings == null || result.Warnings.Count == 0) return "";
            return string.Join("\n", result.Warnings.Select(FormatPromptIssue));
        }

        private string FormatPromptIssue(PromptIssue issue)
        {
            if (issue == null) return "";
            string msg = LocalizePromptMessage(issue.Message ?? "");
            return issue.Line > 0
                ? string.Format(CultureInfo.InvariantCulture, Lang.T("Line {0}: {1}"), issue.Line, msg)
                : msg;
        }

        private string LocalizePromptMessage(string msg)
        {
            if (string.IsNullOrEmpty(msg) || IsRussianVoxUi()) return msg;
            // PromptShapeGenerator keeps its canonical Russian diagnostics; provide
            // English equivalents for the English UI.
            if (msg == "Пустая программа: добавьте size, цвета и фигуры.")
                return "Empty program: add size, colors and shapes.";
            if (msg.StartsWith("Программа слишком длинная (лимит ", StringComparison.Ordinal))
                return "Program is too long (limit " + PromptShapeGenerator.MaxSourceChars + " characters).";
            if (msg == "Первой командой должна быть size X Y Z.")
                return "The first command must be size X Y Z.";
            if (msg.StartsWith("Размеры сетки должны быть от 1 до ", StringComparison.Ordinal))
                return msg.Replace("Размеры сетки должны быть от 1 до ", "Grid dimensions must be from 1 to ")
                    .Replace(" (получено ", " (got ").Replace(").", ").");
            if (msg.StartsWith("Объём сетки ", StringComparison.Ordinal))
                return msg.Replace("Объём сетки ", "Grid volume ").Replace(" превышает лимит ", " exceeds limit ")
                    .Replace(" вокселей.", " voxels.");
            if (msg == "size можно указать только один раз, первой строкой.")
                return "size may be specified only once, as the first line.";
            if (msg.StartsWith("Цвет '", StringComparison.Ordinal) && msg.Contains("уже объявлен в строке "))
                return msg.Replace("Цвет '", "Color '").Replace("' уже объявлен в строке ", "' is already declared on line ")
                    .TrimEnd('.') + ".";
            if (msg.StartsWith("Превышен лимит палитры:", StringComparison.Ordinal))
                return "Palette limit exceeded: no more than " + PromptShapeGenerator.MaxColors + " colors.";
            if (msg.StartsWith("Превышен лимит операций:", StringComparison.Ordinal))
                return "Operation limit exceeded: no more than " + PromptShapeGenerator.MaxCommands + " shapes and mirrors.";
            if (msg.StartsWith("mirror: плоскость ", StringComparison.Ordinal))
                return msg.Replace("mirror: плоскость ", "mirror: plane ")
                    .Replace(" вне сетки 0..", " is outside grid 0..");
            if (msg.StartsWith("Превышен лимит работы (", StringComparison.Ordinal))
                return "Work limit exceeded (" + PromptShapeGenerator.MaxWork + " checked cells). Reduce the grid or number/size of shapes.";
            if (msg.StartsWith("Неизвестный цвет '", StringComparison.Ordinal))
                return msg.Replace("Неизвестный цвет '", "Unknown color '")
                    .Replace("': объявите его строкой color ", "': declare it with a color line: color ");
            if (msg == "В программе нет ни одной фигуры (+ или -).")
                return "The program has no shapes (+ or -).";
            if (msg == "Модель пуста: после вычитаний не осталось ни одного вокселя.")
                return "The model is empty: no voxels remain after carving.";
            if (msg.StartsWith("Цвет '", StringComparison.Ordinal) && msg.EndsWith("' объявлен, но не использован.", StringComparison.Ordinal))
                return msg.Replace("Цвет '", "Color '").Replace("' объявлен, но не использован.", "' is declared but not used.");
            if (msg.StartsWith("…и ещё ", StringComparison.Ordinal))
                return msg.Replace("…и ещё ", "...and ").Replace(" ошибок.", " more errors.");
            if (msg.StartsWith("Слишком много строк: лимит ", StringComparison.Ordinal))
                return "Too many lines: limit " + PromptShapeGenerator.MaxLines + ".";
            if (msg == "color: ожидается 'color NAME #RRGGBB'.")
                return "color: expected 'color NAME #RRGGBB'.";
            if (msg.StartsWith("color: имя должно начинаться", StringComparison.Ordinal))
                return "color: name must start with a Latin letter or '_' and contain only Latin letters, digits, '_' and '-' (up to 32 characters).";
            if (msg == "color: цвет должен быть в формате #RRGGBB (шесть hex-цифр).")
                return "color: color must use the #RRGGBB format (six hex digits).";
            if (msg == "color: недопустимое имя цвета.")
                return "color: invalid color name.";
            if (msg == "mirror: ожидается 'mirror X|Y|Z PLANE'.")
                return "mirror: expected 'mirror X|Y|Z PLANE'.";
            if (msg == "mirror: ось должна быть x, y или z.")
                return "mirror: axis must be x, y or z.";
            if (msg == "mirror: плоскость должна быть целым числом.")
                return "mirror: plane must be an integer.";
            if (msg.StartsWith("После знака '", StringComparison.Ordinal))
                return msg.Replace("После знака '", "After the sign '").Replace("' укажите примитив, например +box.", "' specify a primitive, e.g. +box.");
            if (msg.StartsWith("Неизвестный примитив '", StringComparison.Ordinal))
                return msg.Replace("Неизвестный примитив '", "Unknown primitive '").Replace("'. Доступны: ", "'. Available: ");
            if (msg.StartsWith("Неверное число аргументов для ", StringComparison.Ordinal))
                return msg.Replace("Неверное число аргументов для ", "Wrong number of arguments for ")
                    .Replace(": ожидается ", ": expected ").Replace(", получено ", ", got ")
                    .Replace(". Формат: ", ". Format: ");
            if (msg.StartsWith("Ожидается целое число, получено '", StringComparison.Ordinal))
                return msg.Replace("Ожидается целое число, получено '", "Expected an integer, got '");
            if (msg.StartsWith("Недопустимое имя цвета '", StringComparison.Ordinal))
                return msg.Replace("Недопустимое имя цвета '", "Invalid color name '");
            if (msg.StartsWith("Неизвестная команда '", StringComparison.Ordinal))
                return msg.Replace("Неизвестная команда '", "Unknown command '").Replace("'. Доступны: ", "'. Available: ");
            if (msg.EndsWith(": требуется X0<=X1, Y0<=Y1, Z0<=Z1.", StringComparison.Ordinal))
                return msg.Replace(": требуется X0<=X1, Y0<=Y1, Z0<=Z1.", ": requires X0<=X1, Y0<=Y1, Z0<=Z1.");
            if (msg.Contains(": толщина T должна быть от 1 до "))
                return msg.Replace(": толщина T должна быть от 1 до ", ": thickness T must be from 1 to ").TrimEnd('.') + ".";
            if (msg.StartsWith("sphere: радиус R должен быть от 1 до ", StringComparison.Ordinal))
                return msg.Replace("sphere: радиус R должен быть от 1 до ", "sphere: radius R must be from 1 to ").TrimEnd('.') + ".";
            if (msg.StartsWith("ellipsoid: радиусы RX, RY, RZ должны быть от 1 до ", StringComparison.Ordinal))
                return msg.Replace("ellipsoid: радиусы RX, RY, RZ должны быть от 1 до ", "ellipsoid: radii RX, RY, RZ must be from 1 to ").TrimEnd('.') + ".";
            if (msg.StartsWith("cylinder: радиус R должен быть от 1 до ", StringComparison.Ordinal))
                return msg.Replace("cylinder: радиус R должен быть от 1 до ", "cylinder: radius R must be from 1 to ").TrimEnd('.') + ".";
            if (msg == "cylinder: высота H должна быть не меньше 1.")
                return "cylinder: height H must be at least 1.";
            if (msg.StartsWith("cylinder: верх цилиндра ", StringComparison.Ordinal))
                return msg.Replace("cylinder: верх цилиндра ", "cylinder: top (Y0 + H - 1 = ")
                    .Replace(" выходит за сетку по Y (0..", ") exceeds the grid along Y (0..");
            if (msg.StartsWith("capsule: радиус R должен быть от 1 до ", StringComparison.Ordinal))
                return msg.Replace("capsule: радиус R должен быть от 1 до ", "capsule: radius R must be from 1 to ").TrimEnd('.') + ".";
            if (msg.StartsWith("cone: радиусы R0 и R1 должны быть от 0 до ", StringComparison.Ordinal))
                return msg.Replace("cone: радиусы R0 и R1 должны быть от 0 до ", "cone: radii R0 and R1 must be from 0 to ")
                    .Replace(", хотя бы один больше 0.", ", at least one must be greater than 0.");
            if (msg == "cone: высота H должна быть не меньше 1.")
                return "cone: height H must be at least 1.";
            if (msg.StartsWith("cone: верх конуса ", StringComparison.Ordinal))
                return msg.Replace("cone: верх конуса ", "cone: top (Y0 + H - 1 = ")
                    .Replace(" выходит за сетку по Y (0..", ") exceeds the grid along Y (0..");
            if (msg == "Внутренняя ошибка примитива.")
                return "Internal primitive error.";
            if (msg.Contains(": координата "))
                return msg.Replace(": координата ", ": coordinate ").Replace(" вне сетки 0..", " is outside grid 0..");
            if (msg.EndsWith(": неверное число аргументов.", StringComparison.Ordinal))
                return msg.Replace(": неверное число аргументов.", ": wrong number of arguments.");
            if (msg.Contains(": ожидается целое число, получено '"))
                return msg.Replace(": ожидается целое число, получено '", ": expected an integer, got '");
            return msg;
        }

        private string LocalizeVoxAiError(Exception ex)
        {
            if (ex == null) return "";
            Exception baseEx = ex.GetBaseException();
            if (baseEx is OperationCanceledException) return Lang.T("Request cancelled.");
            string msg = baseEx.Message ?? "";
            if (IsRussianVoxUi() && msg.StartsWith("AI provider returned HTTP ", StringComparison.Ordinal))
                return "Провайдер AI VOX вернул HTTP " + msg.Substring("AI provider returned HTTP ".Length).TrimEnd('.');
            return Lang.T(msg);
        }

        private string LocalizeVoxMcpError(Exception ex)
        {
            if (ex == null) return "";
            Exception baseEx = ex.GetBaseException();
            if (baseEx is OperationCanceledException) return Lang.T("Request cancelled.");
            if (baseEx is ObjectDisposedException) return Lang.T("MCP server is stopped.");
            if (baseEx is ArgumentOutOfRangeException) return VoxMcpPromptLimitError();
            if (baseEx is ArgumentException) return Lang.T("Invalid MCP request.");
            return baseEx.Message ?? "";
        }

        private string LocalizeVoxPixError(Exception ex)
        {
            if (ex == null) return "";
            Exception baseEx = ex.GetBaseException();
            if (baseEx is VoxVoxelLimitException) return VoxFilledLimitError();
            string msg = baseEx.Message ?? "";
            if (!IsRussianVoxUi())
            {
                if (msg.StartsWith("At least two of the six views are required.", StringComparison.Ordinal))
                    return Lang.T("At least two of the six views are required.");
                if (msg == "The supplied silhouettes do not intersect: the visual hull is empty.")
                    return Lang.T(msg);
                return msg;
            }
            string viewName = "";
            string rest = msg;
            const string viewPrefix = "View '";
            if (rest.StartsWith(viewPrefix, StringComparison.Ordinal))
            {
                int q = rest.IndexOf('\'', viewPrefix.Length);
                if (q > viewPrefix.Length)
                {
                    viewName = rest.Substring(viewPrefix.Length, q - viewPrefix.Length);
                    rest = rest.Substring(q + 1).Trim();
                }
            }
            if (rest.StartsWith("image was not found:", StringComparison.Ordinal))
                return "Изображение ракурса '" + viewName + "' не найдено:" + rest.Substring("image was not found:".Length);
            if (rest.StartsWith("has no visible pixels", StringComparison.Ordinal))
            {
                const string fitMarker = " after fitting ";
                int fit = rest.IndexOf(fitMarker, StringComparison.Ordinal);
                string fitted = fit >= 0 ? rest.Substring(fit + fitMarker.Length) : rest;
                return "В ракурсе '" + viewName + "' нет видимых пикселей (alpha >= " +
                    VoxPixHull.AlphaThreshold + ") после подгонки " + fitted;
            }
            if (rest.StartsWith("image format is unsupported or corrupt:", StringComparison.Ordinal))
                return "Формат изображения ракурса '" + viewName + "' не поддерживается или файл повреждён:" +
                    rest.Substring("image format is unsupported or corrupt:".Length);
            if (rest.StartsWith("could not be decoded:", StringComparison.Ordinal))
                return "Не удалось декодировать изображение ракурса '" + viewName + "':" +
                    rest.Substring("could not be decoded:".Length);
            if (rest.StartsWith("could not be read:", StringComparison.Ordinal))
                return "Не удалось прочитать изображение ракурса '" + viewName + "':" +
                    rest.Substring("could not be read:".Length);
            if (rest.StartsWith("image is ", StringComparison.Ordinal))
            {
                string tail = rest.Substring("image is ".Length);
                if (tail.Contains(" bytes; the source limit is "))
                {
                    tail = tail.Replace(" bytes; the source limit is ", " байт; лимит исходника ")
                        .Replace(" bytes.", " байт.");
                }
                else
                {
                    tail = tail.Replace("; the source limit is ", "; лимит исходника ")
                        .Replace(" pixels and ", " пикселей и ")
                        .Replace(" px per side.", " px по стороне.");
                }
                return "Изображение ракурса '" + viewName + "': " + tail;
            }
            if (msg.StartsWith("At least two of the six views are required.", StringComparison.Ordinal))
                return "Нужно минимум два из шести ракурсов.";
            if (msg == "The supplied silhouettes do not intersect: the visual hull is empty.")
                return "Силуэты не пересекаются: визуальная оболочка пуста.";
            if (msg.StartsWith("Exactly six paths are required: front, back, left, right, top, bottom.", StringComparison.Ordinal))
                return "Нужно ровно шесть путей: front, back, left, right, top, bottom.";
            if (msg.StartsWith("maxColors must be between", StringComparison.Ordinal))
                return "Число цветов должно быть от 2 до 253.";
            if (baseEx is ArgumentOutOfRangeException)
                return "Размеры должны быть от 1 до 256, цветов от 2 до 253.";
            if (baseEx is FileNotFoundException)
                return "Файл изображения не найден: " + msg;
            if (baseEx is InvalidDataException)
                return "Ошибка изображения PixHull: " + msg;
            return Lang.T(msg);
        }
    }
}
