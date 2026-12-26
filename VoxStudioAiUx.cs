using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace AutomaticChiselling
{
    public partial class ModelBrowserDialog
    {
        private const string VOX_AI_METHOD_LOCAL = "local";
        private const string VOX_AI_METHOD_API = "api";
        private const string VOX_AI_METHOD_MCP = "mcp";
        private const string VOX_AI_METHOD_MANUAL = "manual";
        private static readonly string[] VOX_AI_METHODS =
            { VOX_AI_METHOD_LOCAL, VOX_AI_METHOD_API, VOX_AI_METHOD_MCP, VOX_AI_METHOD_MANUAL };
        private const string VOX_AI_STYLE_AUTO = "auto";
        private static readonly string[] VOX_AI_STYLES =
        {
            "auto", "realistic", "medieval", "fantasy", "cartoon", "lowpoly", "statue", "architecture"
        };
        private const int VoxAiDetailMin = 1;
        private const int VoxAiDetailMax = 10;
        private const int VoxAiHistoryLimit = 8;
        private const int VoxAiMaxBlocks = PromptShapeGenerator.MaxDimension / 16;

        private sealed class VoxHistoryEntry
        {
            public string Dsl = "";
            public GeneratedShape Shape;
            public PromptBuildResult Result;
            public string ModelName = "";
            public MaterialMapping Mapping;
            public string MappingSignature = "";
        }

        private string voxAiMethod = VOX_AI_METHOD_API;
        private int voxAiWidth = 16;
        private int voxAiHeight = 16;
        private int voxAiDepth = 16;
        private bool voxAiSizeInBlocks;
        private string voxAiStyle = VOX_AI_STYLE_AUTO;
        private int voxAiDetail = 5;
        private int voxAiColors = 24;
        private bool voxAiLocalConsent;
        private bool voxAiSettingsExpanded;
        private bool voxAiStyleExpanded;
        private string voxEditInstruction = "";
        private bool voxAiUxSettingsLoaded;

        private string voxAiStage = "";
        private string voxAiOperation = "";
        private DateTime voxAiStartedUtc;
        private DateTime voxAiLastElapsedRefreshUtc;
        private long voxAiElapsedMs;

        private List<VoxHistoryEntry> voxHistory = new List<VoxHistoryEntry>();
        private int voxHistoryIndex = -1;
        private bool voxHistoryNavigating;

        private bool voxCurrentDslShareAllowed;
        private List<VoxMcpPendingPush> voxMcpPendingPushes = new List<VoxMcpPendingPush>();
        private string voxMcpPushSignature = "";
        private bool voxMcpManualStopped;
        private bool voxMcpSetupChecked;
        private bool voxMcpSetupBusy;
        private bool voxMcpSetupLastWasInstall;
        private int voxMcpSetupGeneration;
        private int voxMcpSetupTaskGeneration;
        private Task<VoxMcpClientSetup> voxMcpSetupTask;
        private VoxMcpClientSetup voxMcpSetup;
        private System.Func<bool, string, bool, VoxMcpClientSetup> voxMcpSetupRunner;

        private static string VoxAiMethodLabel(string method)
        {
            switch (method)
            {
                case VOX_AI_METHOD_LOCAL: return Lang.T("Local Claude Code");
                case VOX_AI_METHOD_MCP: return Lang.T("MCP client");
                case VOX_AI_METHOD_MANUAL: return Lang.T("Manual chat DSL");
                default: return Lang.T("API");
            }
        }

        private static string VoxAiStyleLabel(string style)
        {
            switch (style)
            {
                case "realistic": return Lang.T("Realistic");
                case "medieval": return Lang.T("Medieval");
                case "fantasy": return Lang.T("Fantasy");
                case "cartoon": return Lang.T("Cartoon");
                case "lowpoly": return Lang.T("Low Poly");
                case "statue": return Lang.T("Statue");
                case "architecture": return Lang.T("Architecture");
                default: return Lang.T("Auto");
            }
        }

        private static string VoxAiStylePromptName(string style)
        {
            switch (style)
            {
                case "lowpoly": return "low-poly";
                case "realistic":
                case "medieval":
                case "fantasy":
                case "cartoon":
                case "statue":
                case "architecture": return style;
                default: return "automatic (choose what fits the task)";
            }
        }

        private static int VoxAiClampInt(int value, int min, int max)
            => Math.Max(min, Math.Min(max, value));

        private void EnsureVoxAiUxDefaults()
        {
            if (!voxAiUxSettingsLoaded)
            {
                voxAiUxSettingsLoaded = true;
                try
                {
                    var s = ModSettings.Instance;
                    if (s != null)
                    {
                        if (s.VoxAiMethod == VOX_AI_METHOD_LOCAL || s.VoxAiMethod == VOX_AI_METHOD_API ||
                            s.VoxAiMethod == VOX_AI_METHOD_MCP || s.VoxAiMethod == VOX_AI_METHOD_MANUAL)
                            voxAiMethod = s.VoxAiMethod;
                        if (s.VoxAiWidth > 0) voxAiWidth = s.VoxAiWidth;
                        if (s.VoxAiHeight > 0) voxAiHeight = s.VoxAiHeight;
                        if (s.VoxAiDepth > 0) voxAiDepth = s.VoxAiDepth;
                        voxAiSizeInBlocks = s.VoxAiSizeInBlocks;
                        if (Array.IndexOf(VOX_AI_STYLES, s.VoxAiStyle) >= 0) voxAiStyle = s.VoxAiStyle;
                        if (s.VoxAiDetail > 0) voxAiDetail = s.VoxAiDetail;
                        if (s.VoxAiColors > 0) voxAiColors = s.VoxAiColors;
                        voxAiLocalConsent = s.VoxAiLocalConsent;
                    }
                }
                catch { }
            }
            if (voxAiMethod != VOX_AI_METHOD_LOCAL && voxAiMethod != VOX_AI_METHOD_API &&
                voxAiMethod != VOX_AI_METHOD_MCP && voxAiMethod != VOX_AI_METHOD_MANUAL)
                voxAiMethod = VOX_AI_METHOD_API;
            if (Array.IndexOf(VOX_AI_STYLES, voxAiStyle) < 0) voxAiStyle = VOX_AI_STYLE_AUTO;
            if (voxAiWidth <= 0) voxAiWidth = 16;
            if (voxAiHeight <= 0) voxAiHeight = 16;
            if (voxAiDepth <= 0) voxAiDepth = 16;
            if (voxAiDetail <= 0) voxAiDetail = 5;
            if (voxAiColors <= 0) voxAiColors = 24;
            voxAiWidth = VoxAiClampInt(voxAiWidth, 1, PromptShapeGenerator.MaxDimension);
            voxAiHeight = VoxAiClampInt(voxAiHeight, 1, PromptShapeGenerator.MaxDimension);
            voxAiDepth = VoxAiClampInt(voxAiDepth, 1, PromptShapeGenerator.MaxDimension);
            if (voxAiSizeInBlocks)
            {
                voxAiWidth = VoxAiClampInt((int)Math.Round(voxAiWidth / 16.0), 1, VoxAiMaxBlocks) * 16;
                voxAiHeight = VoxAiClampInt((int)Math.Round(voxAiHeight / 16.0), 1, VoxAiMaxBlocks) * 16;
                voxAiDepth = VoxAiClampInt((int)Math.Round(voxAiDepth / 16.0), 1, VoxAiMaxBlocks) * 16;
            }
            voxAiDetail = VoxAiClampInt(voxAiDetail, VoxAiDetailMin, VoxAiDetailMax);
            voxAiColors = VoxAiClampInt(voxAiColors, 2, PromptShapeGenerator.MaxColors);
            if (voxEditInstruction == null) voxEditInstruction = "";
            if (voxAiStage == null) voxAiStage = "";
            if (voxAiOperation == null) voxAiOperation = "";
            if (voxHistory == null)
            {
                voxHistory = new List<VoxHistoryEntry>();
                voxHistoryIndex = -1;
            }
            if (voxHistory.Count == 0 && voxHistoryIndex > -1) voxHistoryIndex = -1;
            if (voxMcpPendingPushes == null) voxMcpPendingPushes = new List<VoxMcpPendingPush>();
            if (voxMcpPushSignature == null) voxMcpPushSignature = "";
        }

        private void PersistVoxAiUxSettings()
        {
            try
            {
                var s = ModSettings.Instance;
                if (s == null) return;
                s.VoxAiMethod = voxAiMethod;
                s.VoxAiWidth = voxAiWidth;
                s.VoxAiHeight = voxAiHeight;
                s.VoxAiDepth = voxAiDepth;
                s.VoxAiSizeInBlocks = voxAiSizeInBlocks;
                s.VoxAiStyle = voxAiStyle;
                s.VoxAiDetail = voxAiDetail;
                s.VoxAiColors = voxAiColors;
                s.VoxAiLocalConsent = voxAiLocalConsent;
                s.Save(capi);
            }
            catch { }
        }

        private void ToggleVoxAiSizeUnits()
        {
            voxAiSizeInBlocks = !voxAiSizeInBlocks;
            if (voxAiSizeInBlocks)
            {
                voxAiWidth = VoxAiClampInt((int)Math.Round(voxAiWidth / 16.0), 1, VoxAiMaxBlocks) * 16;
                voxAiHeight = VoxAiClampInt((int)Math.Round(voxAiHeight / 16.0), 1, VoxAiMaxBlocks) * 16;
                voxAiDepth = VoxAiClampInt((int)Math.Round(voxAiDepth / 16.0), 1, VoxAiMaxBlocks) * 16;
            }
            PersistVoxAiUxSettings();
            needsRecompose = true;
            SetupDialog();
        }

        private void SelectVoxAiStyle(string style)
        {
            if (Array.IndexOf(VOX_AI_STYLES, style) < 0) return;
            voxAiStyle = style;
            voxAiStyleExpanded = false;
            PersistVoxAiUxSettings();
            needsRecompose = true;
            SetupDialog();
        }

        private void CycleVoxAiMethod(int direction)
        {
            int idx = Array.IndexOf(VOX_AI_METHODS, voxAiMethod);
            if (idx < 0) idx = 1;
            idx = (idx + direction + VOX_AI_METHODS.Length) % VOX_AI_METHODS.Length;
            SelectVoxAiMethod(VOX_AI_METHODS[idx]);
        }

        private void SelectVoxAiMethod(string method)
        {
            if (Array.IndexOf(VOX_AI_METHODS, method) < 0 || method == voxAiMethod) return;
            voxAiMethod = method;
            CancelVoxAiWork(discardTask: true);
            CancelVoxMcpWork(discardTask: true);
            ResetVoxCurrentDslPermission();
            voxAiStatus = "";
            voxAiError = "";
            voxMcpStatus = "";
            voxMcpError = "";
            voxAiStage = "";
            voxAiOperation = "";
            voxAiElapsedMs = 0;
            voxAiStartedUtc = default(DateTime);
            PersistVoxAiUxSettings();
            needsRecompose = true;
            SetupDialog();
        }

        private void ToggleVoxAiLocalConsent()
        {
            voxAiLocalConsent = !voxAiLocalConsent;
            if (!voxAiLocalConsent) CancelVoxAiWork(discardTask: true);
            PersistVoxAiUxSettings();
            needsRecompose = true;
            SetupDialog();
        }

        private void ToggleVoxAiSettings()
        {
            voxAiSettingsExpanded = !voxAiSettingsExpanded;
            if (scrollOffsets != null) scrollOffsets["vox-params"] = 0f;
            needsRecompose = true;
            SetupDialog();
        }

        private void ToggleGenMcpSettings()
        {
            genMcpSettingsExpanded = !genMcpSettingsExpanded;
            if (scrollOffsets != null) scrollOffsets["gen-gallery-info"] = 0f;
            needsRecompose = true;
            SetupDialog();
        }

        private void OpenGenPromptPopup()
        {
            var popup = new TextInputPopup(capi, Lang.T("Generator task"), genPromptText ?? "", multiline: true);
            popup.OnSave = text =>
            {
                string next = (text ?? "").Trim();
                if (string.Equals(next, genPromptText ?? "", StringComparison.Ordinal)) return;
                genPromptText = next;
                genActionStatus = "";
                genActionError = "";
                needsRecompose = true;
            };
            popup.TryOpen();
        }

        private void BuildGeneratorLandingPanel(GuiElementContainer area, ref double y, double w)
        {
            AddStudioFittedLabel(area, 0, y, Math.Max(40, w - 34), 20,
                genMcpSettingsExpanded ? Lang.T("MCP settings") : Lang.T("Build your own tool"),
                13, true, 139, 228, 197, 0.95);
            area.Add(new VoxelButton(capi, "", () => { ToggleGenMcpSettings(); return true; },
                ElementBounds.Fixed(w - 30, y, 30, 26), VoxelButtonStyle.Normal, 12f,
                genMcpSettingsExpanded, true, "gear", 16f));
            y += 30;
            if (genMcpSettingsExpanded)
            {
                BuildVoxMcpConnectionControls(area, ref y, w, false);
                return;
            }

            if (voxMcpServer == null)
                AddVoxMessage(area, ref y, w, Lang.T("MCP server is offline. Start it in settings."),
                    255, 205, 130);
            else
                AddVoxMessage(area, ref y, w, Lang.T("MCP server online: ") + voxMcpUrl, 166, 191, 224);
            if (voxMcpSetupBusy)
                AddVoxMessage(area, ref y, w, Lang.T("Checking MCP bridge..."), 166, 191, 224);
            else if (voxMcpSetup != null)
                AddVoxMessage(area, ref y, w, voxMcpSetup.Ready
                        ? Lang.T("MCP bridge verified.")
                        : Lang.T("MCP bridge: ") + VoxMcpSetupErrorLabel(voxMcpSetup.Error),
                    voxMcpSetup.Ready ? 139 : 255, voxMcpSetup.Ready ? 228 : 145,
                    voxMcpSetup.Ready ? 197 : 125);
            y += 2;

            y += AddStudioWrappedLabel(area, 0, y, w, Lang.T("Task"), 13, 17, true,
                139, 228, 197, 0.95).fixedHeight + 5;
            string promptDisplay = string.IsNullOrWhiteSpace(genPromptText)
                ? Lang.T("(click to edit)") : genPromptText.Replace('\n', ' ');
            area.Add(new VoxelButton(capi, promptDisplay, () => { OpenGenPromptPopup(); return true; },
                ElementBounds.Fixed(0, y, w, 32), VoxelButtonStyle.Normal, 12f));
            y += 38;

            area.Add(new VoxelButton(capi, Lang.T("Copy prompt"),
                () => { CopyGeneratorPrompt(); return true; },
                ElementBounds.Fixed(0, y, w, 32), VoxelButtonStyle.Primary, 12f,
                false, true, "copy", 16f));
            y += 38;
            area.Add(new VoxelButton(capi, Lang.T("File for AI"),
                () => { ExportGeneratorBrief(); return true; },
                ElementBounds.Fixed(0, y, w, 32), VoxelButtonStyle.Normal, 12f,
                false, true, "folder", 16f));
            y += 38;
            area.Add(new VoxelButton(capi, Lang.T("Request via MCP"),
                () => { RequestGeneratorViaMcp(); return true; },
                ElementBounds.Fixed(0, y, w, 32), VoxelButtonStyle.Normal, 12f,
                false, true, "gear", 16f));
            y += 36;
            AddVoxMessage(area, ref y, w, genActionStatus, 139, 228, 197);
            AddVoxMessage(area, ref y, w, genActionError, 255, 145, 125);
            y += 4;
        }

        private List<(string Heading, string Body)> BuildGeneratorCreateGuideTopics()
        {
            return new List<(string Heading, string Body)>
            {
                (Lang.T("How to make a generator"), Lang.T("A custom generator fills one slot in the generators tab for a whole family of variations instead of a single model. The first column in Create a generator has a gear for MCP settings and a task field, plus three buttons: Copy prompt, File for AI and Request via MCP.")),
                (Lang.T("1. Copy prompt"), Lang.T("Copies a request that already describes the task, the generator idea and the flat ZIP layout. Paste it into any AI chat; AI will ask what generator you want and which adjustable parameters it needs.")),
                (Lang.T("2. File for AI"), Lang.T("Saves the standalone brief AutoChisel-generator-brief.md into the scripts folder and shows it in Explorer. Attach this file to the chat together with your idea. The brief explains the package contract, limits, generator API and a working example. If the file was edited, the next export is saved as a numbered copy instead of overwriting it.")),
                (Lang.T("3. Request via MCP"), Lang.T("Publishes your task for the local AutoChisel MCP server. The request is read only through the get_generator_kit tool: open the gear, install the bridge, start the server and connect your AI client. Then ask the chat to call get_generator_kit. There is no automatic push to your chat; if the server is off or the AI has no AutoChisel tools, use Copy prompt or File for AI instead. A copied prompt always takes precedence over an earlier published task.")),
                (Lang.T("Example request"), Lang.T("Make a stone path generator for Vintage Story in the AutoChisel mod style. Parameters: rock size, roughness per rock, seed and block palette; each rock should differ in size and rotation while keeping one style.")),
                (Lang.T("ZIP structure"), Lang.T("The answer is one flat ZIP with five files at its root, no subfolders: generator.cs, logo.png, guide.ru.md, guide.en.md and guide.gif. Save it into the scripts folder from the Open scripts folder button; the generator appears in the generators tab.")),
                (Lang.T("Package limits"), Lang.T("generator.cs must compile against the AutoChisel script API, declare its parameters and stay inside the limits defined by the brief. logo.png is the card image, guide.ru.md and guide.en.md are bilingual guides, and guide.gif is a short animation in the mod style. This is a custom generator package, not a model DSL.")),
                (Lang.T("Install and trust"), Lang.T("Only trusted ZIP packages: generator code runs inside the game with the mod's permissions. Read the generated generator.cs before saving it into the scripts folder. Use the folder button on the generator card to delete a package you no longer trust."))
            };
        }

        private void ToggleVoxAiStyleList()
        {
            voxAiStyleExpanded = !voxAiStyleExpanded;
            needsRecompose = true;
            SetupDialog();
        }

        private void OpenVoxEditInstructionPopup()
        {
            var popup = new TextInputPopup(capi, Lang.T("Edit instructions"), voxEditInstruction, multiline: true);
            popup.OnSave = text =>
            {
                string next = (text ?? "").Trim();
                if (string.Equals(next, voxEditInstruction, StringComparison.Ordinal)) return;
                voxEditInstruction = next;
                if (voxAiBusy) CancelVoxAiWork(discardTask: true);
                voxAiError = "";
                needsRecompose = true;
            };
            popup.TryOpen();
        }

        private string VoxAiElapsedText()
        {
            long ms = Math.Max(0, voxAiElapsedMs);
            return (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";
        }

        private void UpdateVoxAiElapsed()
        {
            if (!voxAiBusy) return;
            DateTime now = DateTime.UtcNow;
            if ((now - voxAiLastElapsedRefreshUtc).TotalMilliseconds < 250.0) return;
            voxAiLastElapsedRefreshUtc = now;
            voxAiElapsedMs = Math.Max(0, (long)(now - voxAiStartedUtc).TotalMilliseconds);
            needsRecompose = true;
        }

        private void FinishVoxAiElapsed()
        {
            if (voxAiStartedUtc != default(DateTime))
                voxAiElapsedMs = Math.Max(0, (long)(DateTime.UtcNow - voxAiStartedUtc).TotalMilliseconds);
        }

        private void BeginVoxAiTiming(string stage, string operation)
        {
            voxAiStartedUtc = DateTime.UtcNow;
            voxAiLastElapsedRefreshUtc = voxAiStartedUtc;
            voxAiElapsedMs = 0;
            voxAiStage = stage ?? "";
            voxAiOperation = operation ?? "";
        }

        private void ClearVoxAiTiming(string stage)
        {
            FinishVoxAiElapsed();
            voxAiStage = stage ?? "";
            voxAiOperation = "";
        }

        private bool ValidateVoxAiDimensionsAndStyle(out string error)
        {
            error = "";
            int max = PromptShapeGenerator.MaxDimension;
            if (voxAiWidth < 1 || voxAiWidth > max || voxAiHeight < 1 || voxAiHeight > max ||
                voxAiDepth < 1 || voxAiDepth > max)
            {
                error = string.Format(CultureInfo.InvariantCulture,
                    Lang.T("Width, height and depth must each be from 1 to {0} voxels."), max);
                return false;
            }
            long volume = (long)voxAiWidth * voxAiHeight * voxAiDepth;
            if (volume > PromptShapeGenerator.MaxGridVolume)
            {
                error = string.Format(CultureInfo.InvariantCulture,
                    Lang.T("Grid volume {0} exceeds the limit of {1} voxels."), volume,
                    PromptShapeGenerator.MaxGridVolume);
                return false;
            }
            if (voxAiSizeInBlocks &&
                (voxAiWidth % 16 != 0 || voxAiHeight % 16 != 0 || voxAiDepth % 16 != 0))
            {
                error = Lang.T("Block sizes must be multiples of 16 voxels.");
                return false;
            }
            if (voxAiColors < 2 || voxAiColors > PromptShapeGenerator.MaxColors)
            {
                error = string.Format(CultureInfo.InvariantCulture,
                    Lang.T("Colors must be from 2 to {0}."), PromptShapeGenerator.MaxColors);
                return false;
            }
            if (voxAiDetail < VoxAiDetailMin || voxAiDetail > VoxAiDetailMax)
            {
                error = Lang.T("Detail must be from 1 to 10.");
                return false;
            }
            if (Array.IndexOf(VOX_AI_STYLES, voxAiStyle) < 0)
            {
                error = Lang.T("Choose a valid style.");
                return false;
            }
            return true;
        }

        private bool ValidateVoxAiMethodForRequest(out string error)
        {
            error = "";
            string model = (voxAiModel ?? "").Trim();
            if (voxAiMethod == VOX_AI_METHOD_LOCAL)
            {
                if (!voxAiLocalConsent)
                {
                    error = Lang.T("Allow Local Claude Code requests in Settings first.");
                    return false;
                }
                if (voxAiRequest == null)
                {
                    bool available = false;
                    try { available = VoxLocalClient.CheckReadiness().Available; }
                    catch { available = false; }
                    if (!available)
                    {
                        error = Lang.T("Claude executable not found. Install the Claude CLI or choose another method.");
                        return false;
                    }
                }
                return true;
            }
            if (voxAiMethod == VOX_AI_METHOD_MANUAL) return true;
            if (voxAiMethod == VOX_AI_METHOD_MCP)
            {
                if (voxMcpServer == null)
                {
                    error = Lang.T("Start the MCP server first.");
                    return false;
                }
                return true;
            }
            if (model.Length == 0)
            {
                error = Lang.T("A model name is required.");
                return false;
            }
            if (voxAiProvider == "OpenAI" || voxAiProvider == "OpenRouter")
            {
                if (string.IsNullOrWhiteSpace(voxAiToken))
                {
                    error = Lang.T("An API token is required.");
                    return false;
                }
            }
            if (voxAiProvider == "Custom" && string.IsNullOrWhiteSpace(voxAiEndpoint))
            {
                error = Lang.T("A valid custom endpoint URL is required.");
                return false;
            }
            return true;
        }

        private Func<string, string, string, string, string, CancellationToken, Task<string>> GetVoxAiRequestFunction()
        {
            if (voxAiRequest != null) return voxAiRequest;
            if (voxAiMethod == VOX_AI_METHOD_LOCAL)
                return (provider, endpoint, model, token, prompt, ct) =>
                    VoxLocalClient.GenerateAsync(model, prompt, ct);
            return VoxAiClient.GenerateAsync;
        }

        private string BuildVoxAiCreateSpecification()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Requested shape:");
            sb.AppendLine("- size " + voxAiWidth.ToString(CultureInfo.InvariantCulture) + " " +
                          voxAiHeight.ToString(CultureInfo.InvariantCulture) + " " +
                          voxAiDepth.ToString(CultureInfo.InvariantCulture) +
                          " (width X, height Y, depth Z; size must be the first DSL command)");
            sb.AppendLine("- style: " + VoxAiStylePromptName(voxAiStyle));
            sb.AppendLine("- detail level: " + voxAiDetail.ToString(CultureInfo.InvariantCulture) +
                          "/10 (higher means more structure, but stay within limits)");
            sb.AppendLine("- preferred maximum colors: " + voxAiColors.ToString(CultureInfo.InvariantCulture) +
                          " (never exceed " + PromptShapeGenerator.MaxColors.ToString(CultureInfo.InvariantCulture) + ")");
            return sb.ToString();
        }

        internal string BuildVoxEditPrompt(string dsl, string instruction, bool variant)
        {
            var sb = new StringBuilder();
            sb.AppendLine(variant
                ? "Create a distinct variation of the current voxel model for Vintage Story using ONLY the restricted DSL below."
                : "Edit the current voxel model for Vintage Story using ONLY the restricted DSL below.");
            sb.AppendLine("Return ONLY the complete corrected DSL text: no markdown fences, no commentary, no extra files.");
            sb.AppendLine("DSL:");
            sb.AppendLine(VoxDslGrammar());
            sb.AppendLine(VoxDslRules());
            sb.AppendLine();
            sb.AppendLine("Task:");
            sb.AppendLine(voxTaskText ?? "");
            sb.AppendLine("Current DSL:");
            sb.AppendLine(dsl ?? "");
            sb.AppendLine("Edit instructions:");
            string ins = (instruction ?? "").Trim();
            if (ins.Length == 0)
                ins = variant ? "Keep the recognizable subject but make a visibly different variation." : "";
            sb.AppendLine(ins);
            return sb.ToString();
        }

        private void OnVoxAiUxGenerate()
        {
            EnsureVoxAiUxDefaults();
            if (voxAiMethod == VOX_AI_METHOD_MANUAL)
            {
                OnVoxCopyPrompt();
                return;
            }
            bool mcp = voxAiMethod == VOX_AI_METHOD_MCP;
            if (voxAiBusy) return;
            if (voxMcpBusy || voxMcpTask != null)
            {
                if (mcp) return;
                voxAiError = Lang.T("Cancel the current request first.");
                needsRecompose = true;
                return;
            }
            void Fail(string message)
            {
                if (mcp) { voxMcpError = message; voxMcpStatus = ""; }
                else { voxAiError = message; voxAiStatus = ""; }
                needsRecompose = true;
            }
            if (!ValidateVoxAiDimensionsAndStyle(out string formError))
            {
                Fail(formError);
                return;
            }
            string task = (voxTaskText ?? "").Trim();
            if (task.Length == 0)
            {
                Fail(Lang.T("Enter a task first."));
                return;
            }
            if (!ValidateVoxAiMethodForRequest(out string methodError))
            {
                Fail(methodError);
                return;
            }
            string prompt = BuildVoxTaskPrompt(task);
            if (mcp)
            {
                if (prompt.Length > VoxMcpPromptChars)
                {
                    Fail(VoxMcpPromptLimitError());
                    return;
                }
                StartVoxMcpRequest(prompt);
                return;
            }
            if (Encoding.UTF8.GetByteCount(prompt) > VoxAiClient.MaxPromptBytes)
            {
                Fail(Lang.T("The prompt exceeds the size limit."));
                return;
            }
            StartVoxAiRequest(prompt, "create");
        }

        private void StartVoxAiRequest(string prompt, string operation)
        {
            CancelVoxAiWork();
            if (voxMcpTask != null)
            {
                CancelVoxMcpWork(discardTask: true);
                voxMcpStatus = Lang.T("Cancelled.");
                voxMcpError = "";
            }
            int gen = ++voxAiGeneration;
            var cts = new CancellationTokenSource();
            voxAiCts = cts;
            voxAiTaskIsCheck = false;
            voxAiFirstDsl = null;
            voxAiFirstResult = null;
            voxAiReqProvider = voxAiMethod == VOX_AI_METHOD_LOCAL ? "Local Claude Code" : voxAiProvider;
            voxAiReqEndpoint = voxAiMethod == VOX_AI_METHOD_LOCAL ? "" : EffectiveVoxEndpoint();
            voxAiReqModel = (voxAiModel ?? "").Trim();
            voxAiReqToken = voxAiMethod == VOX_AI_METHOD_LOCAL ? "" : EffectiveVoxToken();
            voxAiBusy = true;
            voxAiError = "";
            voxAiStatus = Lang.T("Requesting AI…");
            BeginVoxAiTiming(voxAiMethod == VOX_AI_METHOD_LOCAL
                ? Lang.T("Waiting for local Claude Code")
                : Lang.T("Waiting for API response"), operation);
            needsRecompose = true;

            var request = GetVoxAiRequestFunction();
            try
            {
                voxAiTask = request(voxAiReqProvider, voxAiReqEndpoint, voxAiReqModel,
                    voxAiReqToken, prompt, cts.Token);
            }
            catch (Exception ex)
            {
                voxAiTask = null;
                voxAiBusy = false;
                voxAiCts = null;
                try { cts.Dispose(); } catch { }
                voxAiError = LocalizeVoxAiError(ex);
                voxAiStatus = Lang.T("AI request failed.");
                ClearVoxAiRequestContext();
                ClearVoxAiTiming(Lang.T("Failed"));
                needsRecompose = true;
            }
        }

        private void OnVoxAiUxEdit(bool variant)
        {
            EnsureVoxAiUxDefaults();
            bool mcp = voxAiMethod == VOX_AI_METHOD_MCP;
            void Fail(string message)
            {
                if (mcp) { voxMcpError = message; voxMcpStatus = ""; }
                else { voxAiError = message; voxAiStatus = ""; }
                needsRecompose = true;
            }
            if (voxCurrentShape == null || string.IsNullOrEmpty(voxCurrentDsl))
            {
                Fail(Lang.T("Generate or validate a model first."));
                return;
            }
            if (!voxCurrentDslShareAllowed)
            {
                Fail(Lang.T("Allow sharing the current DSL before editing or making a variant."));
                return;
            }
            if (voxAiBusy) return;
            if (voxMcpBusy || voxMcpTask != null)
            {
                if (mcp) return;
                Fail(Lang.T("Cancel the current request first."));
                return;
            }
            string instruction = (voxEditInstruction ?? "").Trim();
            if (!variant && instruction.Length == 0)
            {
                Fail(Lang.T("Enter edit instructions first."));
                return;
            }
            string prompt = BuildVoxEditPrompt(voxCurrentDsl, instruction, variant);
            if (mcp)
            {
                if (prompt.Length > VoxMcpPromptChars)
                {
                    Fail(VoxMcpPromptLimitError());
                    return;
                }
            }
            else if (Encoding.UTF8.GetByteCount(prompt) > VoxAiClient.MaxPromptBytes)
            {
                Fail(Lang.T("The edit prompt exceeds the size limit."));
                return;
            }
            if (voxAiMethod == VOX_AI_METHOD_MANUAL)
            {
                try
                {
                    capi.Forms.SetClipboardText(prompt);
                    voxAiStatus = Lang.T("Edit prompt copied.");
                    voxAiError = "";
                }
                catch (Exception ex)
                {
                    voxAiError = Lang.T("Clipboard is unavailable: ") + ex.Message;
                }
                needsRecompose = true;
                return;
            }
            if (!ValidateVoxAiMethodForRequest(out string methodError))
            {
                Fail(methodError);
                return;
            }
            if (mcp)
            {
                StartVoxMcpRequest(prompt);
                return;
            }
            StartVoxAiRequest(prompt, variant ? "variant" : "edit");
        }

        private void OnVoxAiUxRestart()
        {
            EnsureVoxAiUxDefaults();
            CancelVoxAiWork(discardTask: true);
            if (voxMcpTask != null)
            {
                CancelVoxMcpWork(discardTask: true);
                voxMcpStatus = Lang.T("Cancelled.");
                voxMcpError = "";
            }
            voxEditInstruction = "";
            voxAiStage = "";
            voxAiOperation = "";
            voxAiElapsedMs = 0;
            voxAiStartedUtc = default(DateTime);
            voxAiError = "";
            voxMcpError = "";
            voxAiStatus = "";
            voxMcpStatus = "";
            ClearVoxResult();
            if (voxAiMethod == VOX_AI_METHOD_MCP) voxMcpStatus = Lang.T("Restarted.");
            else voxAiStatus = Lang.T("Restarted.");
            needsRecompose = true;
        }

        // ================================================================
        // Current DSL permission and MCP publication / push queue
        // ================================================================

        private void ResetVoxCurrentDslPermission()
        {
            voxCurrentDslShareAllowed = false;
            SyncVoxMcpPublishedModel();
        }

        private void OnVoxCurrentModelReplaced()
        {
            // Permission is scoped to one exact DSL. Never carry it across replacements.
            voxCurrentDslShareAllowed = false;
            SyncVoxMcpPublishedModel();
        }

        private void SetVoxActiveStatus(string status)
        {
            if (voxAiMethod == VOX_AI_METHOD_MCP) voxMcpStatus = status ?? "";
            else voxAiStatus = status ?? "";
        }

        private void SetVoxActiveError(string error)
        {
            if (voxAiMethod == VOX_AI_METHOD_MCP) voxMcpError = error ?? "";
            else voxAiError = error ?? "";
        }

        private void ToggleVoxCurrentDslPermission()
        {
            EnsureVoxAiUxDefaults();
            if (!voxCurrentDslShareAllowed)
            {
                if (voxCurrentShape == null || string.IsNullOrEmpty(voxCurrentDsl))
                {
                    SetVoxActiveError(Lang.T("Generate or validate a model first."));
                    SetVoxActiveStatus("");
                    needsRecompose = true;
                    return;
                }
                voxCurrentDslShareAllowed = true;
                if (!SyncVoxMcpPublishedModel())
                {
                    voxCurrentDslShareAllowed = false;
                    SetVoxActiveError(Lang.T("Current DSL cannot be shared through MCP (limit 32768 characters)."));
                    SetVoxActiveStatus("");
                    needsRecompose = true;
                    return;
                }
                SetVoxActiveError("");
                SetVoxActiveStatus(Lang.T("Current DSL sharing enabled for this model only."));
            }
            else
            {
                voxCurrentDslShareAllowed = false;
                SyncVoxMcpPublishedModel();
                SetVoxActiveStatus(Lang.T("Current DSL sharing disabled."));
            }
            needsRecompose = true;
        }

        private bool SyncVoxMcpPublishedModel()
        {
            var server = voxMcpServer;
            bool hasModel = voxCurrentShape != null && !string.IsNullOrEmpty(voxCurrentDsl);
            if (hasModel && voxCurrentDsl.Length > VoxMcpServer.MaxDslChars)
            {
                voxCurrentDslShareAllowed = false;
                if (server != null)
                {
                    try
                    {
                        server.AllowModelRead = false;
                        server.PublishCurrentModel(null, null);
                    }
                    catch { }
                }
                return false;
            }
            if (server == null) return true;
            bool ok = false;
            try
            {
                // Fail closed before publishing and only open reads after this exact model is stored.
                server.AllowModelRead = false;
                if (hasModel)
                {
                    string name = string.IsNullOrWhiteSpace(voxModelName) ? "vox_model" : voxModelName;
                    ok = server.PublishCurrentModel(name, voxCurrentDsl);
                    if (ok)
                    {
                        server.AllowModelRead = voxCurrentDslShareAllowed;
                    }
                    else
                    {
                        server.PublishCurrentModel(null, null);
                        voxCurrentDslShareAllowed = false;
                    }
                }
                else
                {
                    ok = server.PublishCurrentModel(null, null);
                }
            }
            catch
            {
                voxCurrentDslShareAllowed = false;
                try
                {
                    server.AllowModelRead = false;
                    server.PublishCurrentModel(null, null);
                }
                catch { }
            }
            return ok;
        }

        private void RefreshVoxMcpPendingPushes()
        {
            var server = voxMcpServer;
            var next = new List<VoxMcpPendingPush>();
            if (server != null)
            {
                try
                {
                    var list = server.GetPendingModelPushes();
                    if (list != null) next.AddRange(list);
                }
                catch { }
            }
            if (voxMcpPendingPushes == null) voxMcpPendingPushes = new List<VoxMcpPendingPush>();
            string sig = string.Join("|", next.Select(p => (p?.PushId ?? "") + ":" +
                (p?.ExpiresUtc.Ticks ?? 0).ToString(CultureInfo.InvariantCulture)));
            if (sig == voxMcpPushSignature && next.Count == voxMcpPendingPushes.Count) return;
            voxMcpPushSignature = sig;
            voxMcpPendingPushes = next;
            needsRecompose = true;
        }

        private void ClearVoxMcpPendingPushCache()
        {
            if (voxMcpPushSignature == null) voxMcpPushSignature = "";
            if (voxMcpPendingPushes == null) voxMcpPendingPushes = new List<VoxMcpPendingPush>();
            if (voxMcpPushSignature.Length == 0 && voxMcpPendingPushes.Count == 0) return;
            voxMcpPushSignature = "";
            voxMcpPendingPushes = new List<VoxMcpPendingPush>();
        }

        private void OnVoxMcpAcceptPush(string pushId)
        {
            if (voxAiBusy || voxMcpBusy || voxAiTask != null || voxMcpTask != null)
            {
                voxMcpStatus = "";
                voxMcpError = Lang.T("Cancel the current request first.");
                needsRecompose = true;
                return;
            }
            var server = voxMcpServer;
            if (server == null) return;
            VoxMcpPendingPush queued = voxMcpPendingPushes.FirstOrDefault(p =>
                string.Equals(p?.PushId, pushId, StringComparison.Ordinal));
            if (queued == null)
            {
                voxMcpStatus = "";
                voxMcpError = Lang.T("This queued model is no longer available.");
                RefreshVoxMcpPendingPushes();
                needsRecompose = true;
                return;
            }
            string dsl = CleanVoxDsl(queued.Dsl ?? "");
            PromptBuildResult precheck = string.IsNullOrWhiteSpace(dsl)
                ? null : PromptShapeGenerator.Build(dsl);
            if (precheck == null || !precheck.Ok)
            {
                voxMcpStatus = Lang.T("MCP response failed local validation; the previous model was kept.");
                voxMcpError = precheck == null
                    ? Lang.T("MCP client returned an empty response.")
                    : FormatPromptIssues(precheck);
                needsRecompose = true;
                return;
            }
            if (!server.TryAcceptModelPush(pushId, out VoxMcpPendingPush accepted) || accepted == null)
            {
                voxMcpStatus = "";
                voxMcpError = Lang.T("This queued model is no longer available.");
                RefreshVoxMcpPendingPushes();
                needsRecompose = true;
                return;
            }
            string name = string.IsNullOrWhiteSpace(accepted.Name) ? "mcp_push" : accepted.Name.Trim();
            if (TryApplyVoxDslResult(dsl, precheck, name, "", out string applyError))
            {
                voxMcpStatus = Lang.T("MCP model accepted into the preview.");
                voxMcpError = "";
            }
            else
            {
                voxMcpStatus = Lang.T("The preview could not be built; the previous model was kept.");
                voxMcpError = applyError;
            }
            RefreshVoxMcpPendingPushes();
            needsRecompose = true;
        }

        private void OnVoxMcpRejectPush(string pushId)
        {
            var server = voxMcpServer;
            if (server == null) return;
            try { server.TryRejectModelPush(pushId); }
            catch { }
            voxMcpError = "";
            voxMcpStatus = Lang.T("Queued MCP model rejected.");
            RefreshVoxMcpPendingPushes();
            needsRecompose = true;
        }

        private void EnsureVoxMcpAutostart()
        {
            if (voxMode != VOX_MODE_AI || !IsVoxStudioTab) return;
            bool auto = false;
            try { auto = ModSettings.Instance.VoxMcpAutoStart; } catch { }
            if (!auto) { voxMcpManualStopped = false; return; }
            if (voxMcpManualStopped || voxMcpServer != null) return;
            try
            {
                var server = new VoxMcpServer();
                string url = server.Start();
                voxMcpServer = server;
                voxMcpUrl = url ?? "";
                voxMcpStatus = Lang.T("MCP server started automatically.");
                voxMcpError = "";
                SyncVoxMcpPublishedModel();
                RefreshVoxMcpPendingPushes();
            }
            catch (Exception ex)
            {
                voxMcpManualStopped = true;
                voxMcpError = Lang.T("MCP server failed to start: ") + ex.Message;
                voxMcpStatus = "";
            }
        }

        private void ToggleVoxMcpAutostart()
        {
            try
            {
                var s = ModSettings.Instance;
                s.VoxMcpAutoStart = !s.VoxMcpAutoStart;
                s.Save(capi);
                voxMcpManualStopped = false;
                if (s.VoxMcpAutoStart) EnsureVoxMcpAutostart();
            }
            catch { }
            needsRecompose = true;
            SetupDialog();
        }

        private VoxMcpClientSetup EnsureVoxMcpSetupChecked()
        {
            PumpVoxMcpSetupWork();
            if (voxMcpSetupBusy) return voxMcpSetup;
            if (voxMcpSetupChecked && voxMcpSetup != null) return voxMcpSetup;
            StartVoxMcpSetupWork(false, "", false);
            return voxMcpSetup;
        }

        private void StartVoxMcpSetupWork(bool install, string sourcePath, bool isZip)
        {
            var previous = voxMcpSetupTask;
            voxMcpSetupTask = null;
            if (previous != null) ObserveVoxTask(previous);
            voxMcpSetupGeneration++;
            int generation = voxMcpSetupGeneration;
            voxMcpSetupChecked = true;
            voxMcpSetupBusy = true;
            voxMcpSetupLastWasInstall = install;
            voxMcpSetup = null;
            var runner = voxMcpSetupRunner;
            Task<VoxMcpClientSetup> task;
            try
            {
                task = Task.Run(() =>
                {
                    try
                    {
                        if (runner != null) return runner(install, sourcePath, isZip);
                        return install ? VoxMcpSetup.InstallAndVerify(sourcePath, isZip)
                            : VoxMcpSetup.VerifyInstalled();
                    }
                    catch
                    {
                        return new VoxMcpClientSetup { Ready = false, Error = "install_failed" };
                    }
                });
            }
            catch
            {
                task = Task.FromResult(new VoxMcpClientSetup { Ready = false, Error = "install_failed" });
            }
            voxMcpSetupTask = task;
            voxMcpSetupTaskGeneration = generation;
        }

        private void PumpVoxMcpSetupWork()
        {
            var task = voxMcpSetupTask;
            if (task == null || !task.IsCompleted) return;
            int generation = voxMcpSetupTaskGeneration;
            voxMcpSetupTask = null;
            if (generation != voxMcpSetupGeneration)
            {
                ObserveVoxTask(task);
                return;
            }
            voxMcpSetupBusy = false;
            VoxMcpClientSetup result;
            try { result = task.GetAwaiter().GetResult(); }
            catch { result = new VoxMcpClientSetup { Ready = false, Error = "install_failed" }; }
            if (result == null) result = new VoxMcpClientSetup { Ready = false, Error = "install_failed" };
            voxMcpSetup = result;
            voxMcpSetupChecked = true;
            if (result.Ready)
            {
                voxMcpStatus = voxMcpSetupLastWasInstall
                    ? Lang.T("MCP bridge installed and verified.")
                    : Lang.T("MCP bridge verified.");
                voxMcpError = "";
            }
            else voxMcpStatus = "";
            needsRecompose = true;
        }

        private void CancelVoxMcpSetupWork()
        {
            voxMcpSetupGeneration++;
            var task = voxMcpSetupTask;
            voxMcpSetupTask = null;
            voxMcpSetupBusy = false;
            voxMcpSetupChecked = false;
            voxMcpSetup = null;
            if (task != null) ObserveVoxTask(task);
        }

        private static string VoxMcpSetupErrorLabel(string code)
        {
            switch (code)
            {
                case "source_unavailable": return Lang.T("Mod files are unavailable.");
                case "asset_missing": return Lang.T("MCP bridge is not installed.");
                case "asset_invalid": return Lang.T("MCP bridge files failed validation.");
                case "install_failed": return Lang.T("MCP bridge installation failed.");
                case "dotnet_missing": return Lang.T("dotnet executable not found.");
                case "self_check_failed": return Lang.T("MCP bridge self-check failed.");
                default: return Lang.T("MCP bridge check failed.");
            }
        }

        private void OnVoxMcpRefreshSetup()
        {
            StartVoxMcpSetupWork(false, "", false);
            needsRecompose = true;
        }

        private void OnVoxMcpInstallBridge()
        {
            string sourcePath = "";
            bool isZip = false;
            try
            {
                Mod mod = capi?.ModLoader?.GetMod(UiFonts.ModId);
                if (mod != null)
                {
                    sourcePath = mod.SourcePath ?? "";
                    isZip = mod.SourceType == EnumModSourceType.ZIP ||
                        (File.Exists(sourcePath) &&
                         sourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
                }
            }
            catch { }
            if (string.IsNullOrEmpty(sourcePath))
            {
                CancelVoxMcpSetupWork();
                voxMcpSetupChecked = true;
                voxMcpSetup = new VoxMcpClientSetup { Ready = false, Error = "source_unavailable" };
            }
            else StartVoxMcpSetupWork(true, sourcePath, isZip);
            needsRecompose = true;
        }

        private void OnVoxMcpCopyClientConfig()
        {
            PumpVoxMcpSetupWork();
            var setup = voxMcpSetup;
            if (voxMcpSetupBusy || setup == null || !setup.Ready || string.IsNullOrEmpty(setup.ConfigJson))
            {
                voxMcpError = Lang.T("MCP bridge is not installed.");
                needsRecompose = true;
                return;
            }
            try
            {
                capi.Forms.SetClipboardText(setup.ConfigJson);
                voxMcpStatus = Lang.T("MCP client config copied.");
                voxMcpError = "";
            }
            catch (Exception ex)
            {
                voxMcpError = Lang.T("Clipboard is unavailable: ") + ex.Message;
            }
            needsRecompose = true;
        }

        // ================================================================
        // Bounded navigation history
        // ================================================================

        private void ClearVoxHistory()
        {
            if (voxHistory != null) voxHistory.Clear();
            voxHistoryIndex = -1;
        }

        private void CommitVoxHistory()
        {
            if (voxHistoryNavigating || voxCurrentShape == null || string.IsNullOrEmpty(voxCurrentDsl)) return;
            if (voxHistory == null)
            {
                voxHistory = new List<VoxHistoryEntry>();
                voxHistoryIndex = -1;
            }
            if (voxHistoryIndex >= 0 && voxHistoryIndex < voxHistory.Count)
            {
                var current = voxHistory[voxHistoryIndex];
                if (ReferenceEquals(current.Shape, voxCurrentShape) && current.Dsl == voxCurrentDsl)
                    return;
            }
            if (voxHistoryIndex + 1 < voxHistory.Count)
                voxHistory.RemoveRange(voxHistoryIndex + 1, voxHistory.Count - voxHistoryIndex - 1);
            MaterialMapping mapping = null;
            string mappingSignature = "";
            if (cachedGeneratorStorage != null && cachedGeneratorStorage.IsColored &&
                genPickedMapping != null && !genPickedMapping.IsEmpty)
            {
                string paletteSignature = PaletteSignature(cachedGeneratorStorage);
                if (!string.IsNullOrEmpty(genPickedSignature) &&
                    genPickedSignature == paletteSignature)
                {
                    mapping = genPickedMapping.Clone();
                    mappingSignature = paletteSignature;
                }
            }
            var entry = new VoxHistoryEntry
            {
                Dsl = voxCurrentDsl ?? "",
                Shape = voxCurrentShape,
                Result = voxCurrentPromptResult,
                ModelName = voxModelName ?? "",
                Mapping = mapping,
                MappingSignature = mappingSignature
            };
            voxHistory.Add(entry);
            if (voxHistory.Count > VoxAiHistoryLimit)
                voxHistory.RemoveRange(0, voxHistory.Count - VoxAiHistoryLimit);
            voxHistoryIndex = voxHistory.Count - 1;
        }

        private void UpdateActiveVoxHistoryMapping(MaterialMapping mapping, string signature)
        {
            UpdateVoxSessionRetainedMapping(mapping, signature);
            if (voxHistoryNavigating || voxHistory == null ||
                voxHistoryIndex < 0 || voxHistoryIndex >= voxHistory.Count) return;
            var entry = voxHistory[voxHistoryIndex];
            if (entry == null || voxCurrentShape == null ||
                !ReferenceEquals(entry.Shape, voxCurrentShape) ||
                (entry.Dsl ?? "") != (voxCurrentDsl ?? "")) return;
            string paletteSignature = cachedGeneratorStorage != null
                ? PaletteSignature(cachedGeneratorStorage) : "";
            string usedSignature = string.IsNullOrEmpty(signature) ? paletteSignature : signature;
            bool valid = cachedGeneratorStorage != null && cachedGeneratorStorage.IsColored &&
                mapping != null && !mapping.IsEmpty &&
                !string.IsNullOrEmpty(usedSignature) && usedSignature == paletteSignature;
            entry.Mapping = valid ? mapping.Clone() : null;
            entry.MappingSignature = valid ? usedSignature : "";
        }

        private void OnVoxAiHistoryBack()
        {
            if (voxAiBusy || voxMcpBusy || voxAiTask != null || voxMcpTask != null)
            {
                SetVoxActiveError(Lang.T("Cancel the current request first."));
                needsRecompose = true;
                return;
            }
            ApplyVoxHistoryIndex(voxHistoryIndex - 1);
        }

        private void OnVoxAiHistoryForward()
        {
            if (voxAiBusy || voxMcpBusy || voxAiTask != null || voxMcpTask != null)
            {
                SetVoxActiveError(Lang.T("Cancel the current request first."));
                needsRecompose = true;
                return;
            }
            ApplyVoxHistoryIndex(voxHistoryIndex + 1);
        }

        private void ApplyVoxHistoryIndex(int index)
        {
            if (index < 0 || index >= voxHistory.Count || index == voxHistoryIndex) return;
            var entry = voxHistory[index];
            if (entry == null || entry.Shape == null) return;
            CancelVoxAiWork(discardTask: true);
            CancelVoxMcpWork(discardTask: true);
            UpdateActiveVoxHistoryMapping(genPickedMapping, genPickedSignature);
            voxHistoryNavigating = true;
            try
            {
                if (!ApplyVoxShape(entry.Shape, entry.ModelName, out string error,
                        entry.Mapping, entry.MappingSignature))
                {
                    SetVoxActiveStatus(Lang.T("The preview could not be built; the previous model was kept."));
                    SetVoxActiveError(error ?? "");
                    needsRecompose = true;
                    return;
                }
                voxCurrentDsl = entry.Dsl ?? "";
                voxCurrentPromptResult = entry.Result;
                voxModelName = string.IsNullOrWhiteSpace(entry.ModelName) ? "vox_model" : entry.ModelName;
                voxHistoryIndex = index;
                OnVoxCurrentModelReplaced();
                RememberVoxSessionModel(VOX_MODE_AI, entry.Shape, entry.ModelName, entry.Dsl, entry.Result);
                SetVoxActiveError("");
                SetVoxActiveStatus(Lang.T("Restored from history."));
            }
            finally
            {
                voxHistoryNavigating = false;
            }
            needsRecompose = true;
            SetupDialog();
        }

        // ================================================================
        // Integrated AI panel (uses the same shared studio components)
        // ================================================================

        private void BuildVoxAiUxPanel(GuiElementContainer area, ref double y, double w)
        {
            EnsureVoxAiUxDefaults();

            AddStudioFittedLabel(area, 0, y, Math.Max(40, w - 34), 20,
                voxAiSettingsExpanded ? Lang.T("AI settings") : Lang.T("Create a model"),
                13, true, 139, 228, 197, 0.95);
            area.Add(new VoxelButton(capi, "", () => { ToggleVoxAiSettings(); return true; },
                ElementBounds.Fixed(w - 30, y, 30, 26), VoxelButtonStyle.Normal, 12f,
                voxAiSettingsExpanded, true, "gear", 16f));
            y += 30;
            if (voxAiSettingsExpanded)
            {
                BuildVoxAiSettingsControls(area, ref y, w);
                return;
            }

            bool mcpMode = voxAiMethod == VOX_AI_METHOD_MCP;
            AddStudioWrappedText(area, ref y, w,
                Lang.T("Mode") + ": " + VoxAiMethodLabel(voxAiMethod),
                11, 14, 166, 191, 224, 0.9);
            if (mcpMode)
            {
                if (voxMcpServer == null)
                    AddVoxMessage(area, ref y, w, Lang.T("MCP server is offline. Start it in settings."),
                        255, 205, 130);
                else
                    AddVoxMessage(area, ref y, w, Lang.T("MCP server online: ") + voxMcpUrl, 166, 191, 224);
                if (voxMcpSetupBusy)
                    AddVoxMessage(area, ref y, w, Lang.T("Checking MCP bridge..."), 166, 191, 224);
                else if (voxMcpSetup != null)
                    AddVoxMessage(area, ref y, w, voxMcpSetup.Ready
                            ? Lang.T("MCP bridge verified.")
                            : Lang.T("MCP bridge: ") + VoxMcpSetupErrorLabel(voxMcpSetup.Error),
                        voxMcpSetup.Ready ? 139 : 255, voxMcpSetup.Ready ? 228 : 145,
                        voxMcpSetup.Ready ? 197 : 125);
            }
            y += 2;

            y += AddStudioWrappedLabel(area, 0, y, w, Lang.T("Task"), 13, 17, true,
                139, 228, 197, 0.95).fixedHeight + 5;
            string taskDisplay = string.IsNullOrWhiteSpace(voxTaskText)
                ? Lang.T("(click to edit)") : voxTaskText.Replace('\n', ' ');
            area.Add(new VoxelButton(capi, taskDisplay, () => { OpenVoxTaskPopup(); return true; },
                ElementBounds.Fixed(0, y, w, 32), VoxelButtonStyle.Normal, 12f));
            y += 38;

            AddStudioToggleRow(area, ref y, w, Lang.T("Blocks (×16 voxels)"), voxAiSizeInBlocks,
                ToggleVoxAiSizeUnits);
            AddVoxAiSizeSlider(area, ref y, w, Lang.T("Width (X)"),
                () => voxAiWidth, v => voxAiWidth = v);
            AddVoxAiSizeSlider(area, ref y, w, Lang.T("Height (Y)"),
                () => voxAiHeight, v => voxAiHeight = v);
            AddVoxAiSizeSlider(area, ref y, w, Lang.T("Depth (Z)"),
                () => voxAiDepth, v => voxAiDepth = v);
            long volume = (long)voxAiWidth * voxAiHeight * voxAiDepth;
            AddStudioWrappedText(area, ref y, w,
                string.Format(CultureInfo.InvariantCulture, Lang.T("Grid: {0}×{1}×{2} = {3} voxels (limit {4})"),
                    voxAiWidth, voxAiHeight, voxAiDepth, volume, PromptShapeGenerator.MaxGridVolume),
                11, 14, 166, 191, 224, 0.9);

            // Collapsible style selector.
            string styleButton = Lang.T("Style") + ": " + VoxAiStyleLabel(voxAiStyle);
            area.Add(new VoxelButton(capi, styleButton, () => { ToggleVoxAiStyleList(); return true; },
                ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f,
                voxAiStyleExpanded, true, "palette", 16f));
            y += 36;
            if (voxAiStyleExpanded)
            {
                double gap = 4;
                double cellW = Math.Max(60, (w - gap) / 2.0);
                for (int i = 0; i < VOX_AI_STYLES.Length; i++)
                {
                    string style = VOX_AI_STYLES[i];
                    int col = i % 2, row = i / 2;
                    bool selected = style == voxAiStyle;
                    area.Add(new VoxelButton(capi, VoxAiStyleLabel(style),
                        () => { SelectVoxAiStyle(style); return true; },
                        ElementBounds.Fixed(col * (cellW + gap), y + row * 32, cellW, 28),
                        selected ? VoxelButtonStyle.Primary : VoxelButtonStyle.Normal, 11f, selected));
                }
                y += ((VOX_AI_STYLES.Length + 1) / 2) * 32 + 4;
            }

            AddStudioSliderRow(area, ref y, w, Lang.T("Detail"), VoxAiDetailMin, VoxAiDetailMax, 1,
                voxAiDetail, v => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture),
                () => { voxAiDetail = Math.Max(VoxAiDetailMin, voxAiDetail - 1); PersistVoxAiUxSettings(); SetupDialog(); },
                () => { voxAiDetail = Math.Min(VoxAiDetailMax, voxAiDetail + 1); PersistVoxAiUxSettings(); SetupDialog(); },
                v => { voxAiDetail = VoxAiClampInt((int)Math.Round(v), VoxAiDetailMin, VoxAiDetailMax); },
                v => { voxAiDetail = VoxAiClampInt((int)Math.Round(v), VoxAiDetailMin, VoxAiDetailMax); PersistVoxAiUxSettings(); needsRecompose = true; });
            AddStudioSliderRow(area, ref y, w, Lang.T("Colors"), 2, PromptShapeGenerator.MaxColors, 1,
                voxAiColors, v => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture),
                () => { voxAiColors = Math.Max(2, voxAiColors - 1); PersistVoxAiUxSettings(); SetupDialog(); },
                () => { voxAiColors = Math.Min(PromptShapeGenerator.MaxColors, voxAiColors + 1); PersistVoxAiUxSettings(); SetupDialog(); },
                v => { voxAiColors = VoxAiClampInt((int)Math.Round(v), 2, PromptShapeGenerator.MaxColors); },
                v => { voxAiColors = VoxAiClampInt((int)Math.Round(v), 2, PromptShapeGenerator.MaxColors); PersistVoxAiUxSettings(); needsRecompose = true; });

            if (!ValidateVoxAiDimensionsAndStyle(out string formError) && !string.IsNullOrEmpty(formError))
                AddVoxMessage(area, ref y, w, formError, 255, 145, 125);

            if (voxAiBusy || voxMcpBusy)
            {
                area.Add(new VoxelButton(capi, Lang.T("Cancel"), () =>
                {
                    if (voxAiBusy) OnVoxAiCancel();
                    else if (voxMcpBusy) OnVoxMcpCancel();
                    return true;
                }, ElementBounds.Fixed(0, y, w, 32), VoxelButtonStyle.Normal, 12f));
                y += 38;
            }
            else
            {
                string generateLabel = voxAiMethod == VOX_AI_METHOD_MANUAL
                    ? Lang.T("Copy AI prompt")
                    : Lang.T("Create");
                area.Add(new VoxelButton(capi, generateLabel, () => { OnVoxAiUxGenerate(); return true; },
                    ElementBounds.Fixed(0, y, w, 34), VoxelButtonStyle.Primary, 13f));
                y += 40;
            }

            if (!mcpMode && (!string.IsNullOrEmpty(voxAiStage) || voxAiBusy))
            {
                string progress = (string.IsNullOrEmpty(voxAiStage) ? Lang.T("Working…") : voxAiStage) +
                    " · " + Lang.T("Elapsed") + ": " + VoxAiElapsedText();
                AddVoxMessage(area, ref y, w, progress, 139, 228, 197);
            }
            AddVoxMessage(area, ref y, w, mcpMode ? voxMcpStatus : voxAiStatus, 139, 228, 197);
            AddVoxMessage(area, ref y, w, mcpMode ? voxMcpError : voxAiError, 255, 145, 125);
            AddVoxMessage(area, ref y, w, VoxResultWarnings(voxCurrentPromptResult), 255, 205, 130);
            y += 4;

            // Pending client pushes are explicit, one-shot choices. They never auto-apply.
            if (voxMcpPendingPushes.Count > 0)
            {
                AddStudioSeparator(area, 0, y, w);
                y += 8;
                y += AddStudioWrappedLabel(area, 0, y, w, Lang.T("Queued MCP model"), 13, 18, true,
                    255, 205, 130, 0.95).fixedHeight + 4;
                var push = voxMcpPendingPushes[0];
                string pushName = string.IsNullOrWhiteSpace(push.Name) ? Lang.T("(unnamed)") : push.Name;
                AddVoxMessage(area, ref y, w,
                    Lang.T("A client proposed a validated model. Accept replaces the preview; Reject keeps it unchanged."),
                    166, 191, 224);
                AddStudioFittedLabel(area, 0, y, w, 18, pushName, 12, true, 253, 240, 205, 1.0);
                y += 22;
                double half = Math.Max(60, (w - 4) / 2.0);
                string pushId = push.PushId;
                area.Add(new VoxelButton(capi, Lang.T("Accept"), () => { OnVoxMcpAcceptPush(pushId); return true; },
                    ElementBounds.Fixed(0, y, half, 30), VoxelButtonStyle.Primary, 12f));
                area.Add(new VoxelButton(capi, Lang.T("Reject"), () => { OnVoxMcpRejectPush(pushId); return true; },
                    ElementBounds.Fixed(half + 4, y, half, 30), VoxelButtonStyle.Normal, 12f));
                y += 36;
            }

            if (voxCurrentShape != null)
            {
                AddStudioSeparator(area, 0, y, w);
                y += 8;
                y += AddStudioWrappedLabel(area, 0, y, w, Lang.T("Edit current model"), 13, 18, true,
                    139, 228, 197, 0.95).fixedHeight + 4;
                string editDisplay = string.IsNullOrWhiteSpace(voxEditInstruction)
                    ? Lang.T("(click to set edit instructions)") : voxEditInstruction.Replace('\n', ' ');
                area.Add(new VoxelButton(capi, editDisplay, () => { OpenVoxEditInstructionPopup(); return true; },
                    ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f));
                y += 36;
                AddStudioToggleRow(area, ref y, w, Lang.T("Allow sharing this current DSL"), voxCurrentDslShareAllowed,
                    ToggleVoxCurrentDslPermission);
                string editLabel = voxAiMethod == VOX_AI_METHOD_MANUAL
                    ? Lang.T("Copy edit prompt") : Lang.T("Apply edit");
                string variantLabel = voxAiMethod == VOX_AI_METHOD_MANUAL
                    ? Lang.T("Copy variant prompt") : Lang.T("Make variant");
                double half = Math.Max(60, (w - 4) / 2.0);
                area.Add(new VoxelButton(capi, editLabel, () => { OnVoxAiUxEdit(false); return true; },
                    ElementBounds.Fixed(0, y, half, 30), VoxelButtonStyle.Primary, 12f));
                area.Add(new VoxelButton(capi, variantLabel, () => { OnVoxAiUxEdit(true); return true; },
                    ElementBounds.Fixed(half + 4, y, half, 30), VoxelButtonStyle.Normal, 12f));
                y += 36;
                bool canBack = voxHistoryIndex > 0;
                bool canForward = voxHistoryIndex >= 0 && voxHistoryIndex + 1 < voxHistory.Count;
                area.Add(new VoxelButton(capi, "< " + Lang.T("Back"), () => { OnVoxAiHistoryBack(); return true; },
                    ElementBounds.Fixed(0, y, half, 28), VoxelButtonStyle.Normal, 11f, false, canBack));
                area.Add(new VoxelButton(capi, Lang.T("Forward") + " >", () => { OnVoxAiHistoryForward(); return true; },
                    ElementBounds.Fixed(half + 4, y, half, 28), VoxelButtonStyle.Normal, 11f, false, canForward));
                y += 34;
                string historyLabel = voxHistory.Count == 0
                    ? Lang.T("History: empty")
                    : string.Format(CultureInfo.InvariantCulture, Lang.T("History {0}/{1}"),
                        voxHistoryIndex + 1, voxHistory.Count);
                AddStudioFittedLabel(area, 0, y, w, 17, historyLabel, 11, false, 166, 191, 224, 0.9);
                y += 20;
                area.Add(new VoxelButton(capi, Lang.T("Restart"), () => { OnVoxAiUxRestart(); return true; },
                    ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f));
                y += 36;
            }
        }

        private void AddVoxAiSizeSlider(GuiElementContainer area, ref double y, double w,
            string label, Func<int> get, Action<int> set)
        {
            bool blocks = voxAiSizeInBlocks;
            double max = blocks ? VoxAiMaxBlocks : PromptShapeGenerator.MaxDimension;
            int currentVoxels = VoxAiClampInt(get(), 1, PromptShapeGenerator.MaxDimension);
            double value = blocks
                ? VoxAiClampInt((int)Math.Round(currentVoxels / 16.0), 1, VoxAiMaxBlocks)
                : currentVoxels;
            System.Func<double, int> read = v =>
            {
                int n = VoxAiClampInt((int)Math.Round(v), 1, (int)max);
                return blocks ? n * 16 : n;
            };
            AddStudioSliderRow(area, ref y, w, label, 1, max, 1, value,
                v => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture) +
                     (blocks ? " " + Lang.T("blocks") : " " + Lang.T("voxels")),
                () => { set(read(value - 1)); PersistVoxAiUxSettings(); SetupDialog(); },
                () => { set(read(value + 1)); PersistVoxAiUxSettings(); SetupDialog(); },
                v => { set(read(v)); },
                v =>
                {
                    set(read(v));
                    PersistVoxAiUxSettings();
                    needsRecompose = true;
                });
        }

        private void BuildVoxAiSettingsControls(GuiElementContainer area, ref double y, double w)
        {
            AddStudioFittedLabel(area, 0, y + 3, w, 18, Lang.T("Mode"), 13, true,
                199, 219, 212, 1.0);
            y += 22;
            foreach (string option in VOX_AI_METHODS)
            {
                string selectedOption = option;
                bool selected = option == voxAiMethod;
                area.Add(new VoxelButton(capi, VoxAiMethodLabel(option),
                    () => { SelectVoxAiMethod(selectedOption); return true; },
                    ElementBounds.Fixed(0, y, w, 28),
                    selected ? VoxelButtonStyle.Primary : VoxelButtonStyle.Normal, 12f, selected));
                y += 32;
            }
            y += 2;
            if (voxAiMethod == VOX_AI_METHOD_LOCAL)
            {
                AddVoxMessage(area, ref y, w,
                    Lang.T("Direct request: the mod runs your installed Claude CLI from the game."),
                    166, 191, 224);
                BuildVoxAiLocalSettings(area, ref y, w);
            }
            else if (voxAiMethod == VOX_AI_METHOD_API)
            {
                AddVoxMessage(area, ref y, w,
                    Lang.T("Direct request: the mod calls the configured API provider from the game."),
                    166, 191, 224);
                BuildVoxAiApiSettings(area, ref y, w);
            }
            else if (voxAiMethod == VOX_AI_METHOD_MCP)
            {
                AddVoxMessage(area, ref y, w,
                    Lang.T("Pull-only wait: the game waits until the external MCP client fetches the task and submits DSL. The mod does not call AI for MCP."),
                    166, 191, 224);
            }
            else
                BuildVoxAiManualSettings(area, ref y, w);

            BuildVoxMcpConnectionControls(area, ref y, w, true);
        }

        private void BuildVoxMcpConnectionControls(GuiElementContainer area, ref double y, double w, bool voxTaskMode)
        {
            AddStudioSeparator(area, 0, y, w);
            y += 8;
            y += AddStudioWrappedLabel(area, 0, y, w, Lang.T("MCP (opt-in)"), 13, 18, true,
                139, 228, 197, 0.95).fixedHeight + 4;
            if (voxTaskMode)
            {
                bool autoStart = false;
                try { autoStart = ModSettings.Instance.VoxMcpAutoStart; } catch { }
                AddStudioToggleRow(area, ref y, w, Lang.T("Start MCP with VOX Studio"), autoStart,
                    ToggleVoxMcpAutostart);
            }
            if (voxMcpServer == null)
            {
                area.Add(new VoxelButton(capi, Lang.T("Start MCP server"), () => { OnVoxMcpToggle(); return true; },
                    ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f));
                y += 36;
            }
            else
            {
                AddVoxMessage(area, ref y, w, Lang.T("MCP server URL: ") + voxMcpUrl, 166, 191, 224);
                area.Add(new VoxelButton(capi, Lang.T("Stop MCP server"), () => { OnVoxMcpToggle(); return true; },
                    ElementBounds.Fixed(0, y, w, 28), VoxelButtonStyle.Normal, 12f));
                y += 34;
                if (voxTaskMode)
                {
                    area.Add(new VoxelButton(capi,
                            voxMcpBusy ? Lang.T("Waiting for MCP client…") : Lang.T("Request current task via MCP"),
                        () => { OnVoxMcpRequest(); return true; },
                        ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Primary, 12f));
                    y += 36;
                    if (voxMcpBusy)
                    {
                        area.Add(new VoxelButton(capi, Lang.T("Cancel"), () => { OnVoxMcpCancel(); return true; },
                            ElementBounds.Fixed(0, y, w, 28), VoxelButtonStyle.Normal, 12f));
                        y += 34;
                    }
                }
            }
            VoxMcpClientSetup setup = EnsureVoxMcpSetupChecked();
            bool setupBusy = voxMcpSetupBusy;
            bool setupReady = !setupBusy && setup != null && setup.Ready;
            string setupLine = setupBusy
                ? Lang.T("Checking MCP bridge...")
                : setupReady
                    ? (voxMcpServer != null
                        ? Lang.T("MCP bridge self-check passed; server online.")
                        : Lang.T("MCP bridge self-check passed; server offline."))
                    : Lang.T("MCP bridge: ") + VoxMcpSetupErrorLabel(setup?.Error);
            AddVoxMessage(area, ref y, w, setupLine,
                setupReady ? 139 : 255, setupReady ? 228 : 145, setupReady ? 197 : 125);
            area.Add(new VoxelButton(capi, Lang.T("Copy MCP client config"),
                () => { OnVoxMcpCopyClientConfig(); return true; },
                ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f, false, setupReady));
            y += 36;
            string setupError = setup?.Error ?? "";
            bool bridgeCanInstall = !setupReady && !setupBusy &&
                (setupError == "asset_missing" || setupError == "asset_invalid" ||
                 setupError == "install_failed" || setupError == "self_check_failed" ||
                 setupError.Length == 0);
            string bridgeAction = setupBusy
                ? Lang.T("Checking MCP bridge...")
                : bridgeCanInstall
                    ? Lang.T("Install and check MCP bridge") : Lang.T("Re-check MCP bridge");
            area.Add(new VoxelButton(capi, bridgeAction,
                () => { if (bridgeCanInstall) OnVoxMcpInstallBridge(); else if (!setupBusy) OnVoxMcpRefreshSetup(); return true; },
                ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f, false, !setupBusy));
            y += 36;
            AddVoxMessage(area, ref y, w, voxMcpStatus, 139, 228, 197);
            AddVoxMessage(area, ref y, w, voxMcpError, 255, 145, 125);
            y += 4;
        }

        private void BuildVoxAiLocalSettings(GuiElementContainer area, ref double y, double w)
        {
            string readiness = Lang.T("Claude executable not found.");
            try
            {
                readiness = VoxLocalClient.CheckReadiness().Available
                    ? Lang.T("Claude executable found (not verified).")
                    : Lang.T("Claude executable not found.");
            }
            catch { }
            AddVoxMessage(area, ref y, w, readiness, 166, 191, 224);
            y += AddStudioWrappedLabel(area, 0, y, w, Lang.T("Model (optional; CLI default if empty)"),
                13, 17, false, 199, 219, 212, 1.0).fixedHeight + 5;
            string modelDisplay = string.IsNullOrWhiteSpace(voxAiModel)
                ? Lang.T("(CLI default)") : voxAiModel;
            area.Add(new VoxelButton(capi, modelDisplay, () => { OpenVoxModelPopup(); return true; },
                ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f));
            y += 36;
            AddStudioToggleRow(area, ref y, w, Lang.T("Allow local Claude CLI requests"), voxAiLocalConsent,
                ToggleVoxAiLocalConsent);
            AddVoxMessage(area, ref y, w,
                Lang.T("Local Claude Code runs your installed CLI; it may contact an external service and consume your plan. Nothing runs automatically and there is no fallback to another method."),
                255, 205, 130);
            y += 4;
        }

        private void BuildVoxAiApiSettings(GuiElementContainer area, ref double y, double w)
        {
            y += AddStudioWrappedLabel(area, 0, y, w, Lang.T("Provider"), 13, 17, false,
                199, 219, 212, 1.0).fixedHeight + 5;
            area.Add(new VoxelButton(capi, "<", () => { CycleVoxProvider(-1); return true; },
                ElementBounds.Fixed(0, y, 30, 28), VoxelButtonStyle.Normal, 14f));
            AddStudioFittedLabel(area, 34, y + 4, Math.Max(20, w - 68), 20, voxAiProvider, 14, true,
                253, 240, 205, 1.0, true);
            area.Add(new VoxelButton(capi, ">", () => { CycleVoxProvider(1); return true; },
                ElementBounds.Fixed(w - 30, y, 30, 28), VoxelButtonStyle.Normal, 14f));
            y += 34;

            y += AddStudioWrappedLabel(area, 0, y, w, Lang.T("Model"), 13, 17, false,
                199, 219, 212, 1.0).fixedHeight + 5;
            string modelDisplay = string.IsNullOrWhiteSpace(voxAiModel) ? Lang.T("(click to edit)") : voxAiModel;
            area.Add(new VoxelButton(capi, modelDisplay, () => { OpenVoxModelPopup(); return true; },
                ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f));
            y += 36;

            if (voxAiProvider == "Ollama")
            {
                AddVoxMessage(area, ref y, w,
                    Lang.T("Ollama uses the fixed local endpoint http://127.0.0.1:11434/v1/chat/completions and ignores the token."),
                    166, 191, 224);
                y += 2;
            }
            else
            {
                y += AddStudioWrappedLabel(area, 0, y, w,
                    voxAiProvider == "Custom" ? Lang.T("Token (optional for Custom)") : Lang.T("API token"),
                    13, 17, false, 199, 219, 212, 1.0).fixedHeight + 5;
                string tokenDisplay = string.IsNullOrEmpty(voxAiToken)
                    ? Lang.T("No token set") : Lang.T("•••••••• (set)");
                area.Add(new VoxelButton(capi, tokenDisplay, () => { OpenVoxTokenPopup(); return true; },
                    ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f));
                y += 36;
                if (!string.IsNullOrEmpty(voxAiToken))
                {
                    area.Add(new VoxelButton(capi, Lang.T("Clear token"), () => { ClearVoxToken(); return true; },
                        ElementBounds.Fixed(0, y, w, 28), VoxelButtonStyle.Normal, 12f));
                    y += 34;
                }
            }

            if (voxAiProvider == "Custom")
            {
                y += AddStudioWrappedLabel(area, 0, y, w, Lang.T("Full endpoint URL"), 13, 17, false,
                    199, 219, 212, 1.0).fixedHeight + 5;
                string epDisplay = string.IsNullOrWhiteSpace(voxAiEndpoint) ? Lang.T("(click to edit)") : voxAiEndpoint;
                area.Add(new VoxelButton(capi, epDisplay, () => { OpenVoxEndpointPopup(); return true; },
                    ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f));
                y += 34;
                AddVoxMessage(area, ref y, w,
                    Lang.T("Full URL including path, e.g. https://example.com/v1/chat/completions. HTTPS or HTTP on loopback (127.0.0.1/localhost) is allowed; changing it clears the token."),
                    166, 191, 224);
                y += 4;
            }

            AddStudioToggleRow(area, ref y, w, Lang.T("Extra AI validation"), voxAiCheckEnabled,
                () => { voxAiCheckEnabled = !voxAiCheckEnabled; SetupDialog(); });
            AddVoxMessage(area, ref y, w,
                Lang.T("Cost warning: this sends one additional AI request, which may cost tokens. Local validation always runs; if the extra check fails or is too large, the first valid result is kept."),
                255, 205, 130);
            y += 6;
        }

        private void BuildVoxAiManualSettings(GuiElementContainer area, ref double y, double w)
        {
            area.Add(new VoxelButton(capi, Lang.T("Copy AI prompt"), () => { OnVoxCopyPrompt(); return true; },
                ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f));
            y += 36;
            area.Add(new VoxelButton(capi, Lang.T("Paste & validate DSL"), () => { OnVoxPasteDsl(); return true; },
                ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f));
            y += 36;
            if (!string.IsNullOrEmpty(voxCurrentDsl))
            {
                area.Add(new VoxelButton(capi, Lang.T("Copy current DSL"), () => { OnVoxCopyDsl(); return true; },
                    ElementBounds.Fixed(0, y, w, 30), VoxelButtonStyle.Normal, 12f));
                y += 36;
            }
        }
    }
}
