using System;
using System.IO;
using Newtonsoft.Json;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    /// <summary>
    /// User-tunable mod settings, persisted to autochisel/settings.json.
    /// Loaded on first access; call Save() after any change.
    /// </summary>
    public class ModSettings
    {
        // === Speed control (separate SP / MP tracks) ===
        // In multiplayer every chisel packet goes to a remote server, which can lag
        // or desync — so defaults are more conservative there. In singleplayer the
        // "server" is in-process and tolerates higher rates.

        /// <summary>Upper bound on ops-per-tick in SINGLEPLAYER.</summary>
        public int MaxOpsPerTickSP { get; set; } = 12;

        /// <summary>Starting ops-per-tick in SINGLEPLAYER (ramp-up target).</summary>
        public int InitialOpsPerTickSP { get; set; } = 3;

        /// <summary>Upper bound on ops-per-tick in MULTIPLAYER.</summary>
        public int MaxOpsPerTickMP { get; set; } = 6;

        /// <summary>Starting ops-per-tick in MULTIPLAYER.</summary>
        public int InitialOpsPerTickMP { get; set; } = 1;

        /// <summary>
        /// If true, the conveyor adjusts speed based on success streak and lag.
        /// If false, speed stays fixed at InitialOpsPerTick (useful for slow
        /// servers or manual rate-limiting). Shared between SP and MP.
        /// </summary>
        public bool AdaptiveSpeed { get; set; } = true;

        /// <summary>
        /// Player picking range used by the reach guard, in blocks. The conveyor
        /// pauses when the next target block is farther than this from the player's
        /// eye so server-side packet drops don't desync progress. Vanilla VS default
        /// is 4.5; we use a small buffer above to keep edge-case blocks reachable.
        /// Ignored entirely in Creative / Spectator mode.
        /// </summary>
        public float ReachDistance { get; set; } = 4.5f;

        /// <summary>UI language — applies to dialogs, HUD and chat from the mod.</summary>
        public Lang.Language Language { get; set; } = Lang.Language.English;

        /// <summary>
        /// Halves ops-per-tick while the conveyor is running in "В блок"
        /// (carve / preserve-surroundings) mode. Carve mode sends a REMOVE+ADD
        /// pair per model voxel — 2× the packets — AND each ADD depends on
        /// neighbouring voxel state, so a single dropped ADD can cascade into
        /// more failures. Auto-throttle keeps far fewer packets in flight at
        /// once, which dramatically reduces drops on busy MP servers.
        /// Disable if your server is fast enough to handle the full rate.
        /// </summary>
        public bool CarveAutoThrottle { get; set; } = true;

        /// <summary>
        /// Saved splitter proportion (left pane / dialog width) shared by every browser tab
        /// and the embedded material page. Clamped to the valid pane range on load/save.
        /// </summary>
        public float PaneSplitRatio { get; set; } = (float)SharedUi.DefaultPaneRatio;

        // VOX Studio AI UX defaults. Secrets are never persisted here.
        public string VoxAiMethod { get; set; } = "api";
        public int VoxAiWidth { get; set; } = 16;
        public int VoxAiHeight { get; set; } = 16;
        public int VoxAiDepth { get; set; } = 16;
        public bool VoxAiSizeInBlocks { get; set; }
        public string VoxAiStyle { get; set; } = "auto";
        public int VoxAiDetail { get; set; } = 5;
        public int VoxAiColors { get; set; } = 24;
        public bool VoxAiLocalConsent { get; set; }
        public bool VoxMcpAutoStart { get; set; }

        // === Singleton / persistence ===

        private static ModSettings _instance;
        public static ModSettings Instance
        {
            get
            {
                if (_instance == null) _instance = Load();
                return _instance;
            }
        }

        private static string FilePath => Path.Combine(ModPaths.Root, "settings.json");

        private static ModSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var json = File.ReadAllText(FilePath);
                    var loaded = JsonConvert.DeserializeObject<ModSettings>(json);
                    if (loaded != null) return Clamp(loaded);
                }
            }
            catch { /* corrupt or unreadable — fall through to defaults */ }
            return new ModSettings();
        }

        public void Save(ICoreClientAPI capi = null)
        {
            try
            {
                Clamp(this);
                Directory.CreateDirectory(ModPaths.Root);
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(this, Formatting.Indented));
            }
            catch (Exception e)
            {
                capi?.Logger.Warning("[AutoChisel] Failed to save settings: " + e.Message);
            }
        }

        private static ModSettings Clamp(ModSettings s)
        {
            if (s.MaxOpsPerTickSP < 1) s.MaxOpsPerTickSP = 1;
            if (s.MaxOpsPerTickSP > 64) s.MaxOpsPerTickSP = 64;
            if (s.InitialOpsPerTickSP < 1) s.InitialOpsPerTickSP = 1;
            if (s.InitialOpsPerTickSP > s.MaxOpsPerTickSP) s.InitialOpsPerTickSP = s.MaxOpsPerTickSP;

            if (s.MaxOpsPerTickMP < 1) s.MaxOpsPerTickMP = 1;
            if (s.MaxOpsPerTickMP > 64) s.MaxOpsPerTickMP = 64;
            if (s.InitialOpsPerTickMP < 1) s.InitialOpsPerTickMP = 1;
            if (s.InitialOpsPerTickMP > s.MaxOpsPerTickMP) s.InitialOpsPerTickMP = s.MaxOpsPerTickMP;

            if (s.ReachDistance < 1f) s.ReachDistance = 1f;
            if (s.ReachDistance > 64f) s.ReachDistance = 64f;
            if (float.IsNaN(s.PaneSplitRatio) || float.IsInfinity(s.PaneSplitRatio) || s.PaneSplitRatio <= 0f)
                s.PaneSplitRatio = (float)SharedUi.DefaultPaneRatio;
            s.PaneSplitRatio = (float)Math.Max(SharedUi.DefaultPaneRatio,
                Math.Min(SharedUi.MaxPaneRatio, s.PaneSplitRatio));

            if (s.VoxAiMethod != "local" && s.VoxAiMethod != "api" && s.VoxAiMethod != "mcp" && s.VoxAiMethod != "manual")
                s.VoxAiMethod = "api";
            int maxDim = PromptShapeGenerator.MaxDimension;
            s.VoxAiWidth = Math.Max(1, Math.Min(maxDim, s.VoxAiWidth));
            s.VoxAiHeight = Math.Max(1, Math.Min(maxDim, s.VoxAiHeight));
            s.VoxAiDepth = Math.Max(1, Math.Min(maxDim, s.VoxAiDepth));
            if (string.IsNullOrEmpty(s.VoxAiStyle)) s.VoxAiStyle = "auto";
            s.VoxAiDetail = Math.Max(1, Math.Min(10, s.VoxAiDetail));
            s.VoxAiColors = Math.Max(2, Math.Min(PromptShapeGenerator.MaxColors, s.VoxAiColors));
            return s;
        }
    }
}
