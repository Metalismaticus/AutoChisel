using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Vintagestory.API.MathTools;
using Vintagestory.API.Common;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.API.Config;
using Newtonsoft.Json;

namespace AutomaticChiselling
{
    /// <summary>
    /// A single chisel operation — matches ChiselWiz approach.
    /// </summary>
    public struct ChiselOperation
    {
        public BlockPos Block;
        public int X, Y, Z;    // Voxel coordinates (0-15)
        public int BrushSize;   // 1, 2, 4, or 8
        public bool IsRemove;   // true = remove, false = add
        public byte PaletteIdx; // Canonical palette index for ADD ops (which color to place). 0 for REMOVE.

        public ChiselOperation(BlockPos block, int x, int y, int z, int brushSize, bool isRemove = true, byte paletteIdx = 0)
        {
            Block = block;
            X = x; Y = y; Z = z;
            BrushSize = brushSize;
            IsRemove = isRemove;
            PaletteIdx = paletteIdx;
        }

        public int ToolMode => BrushSize switch
        {
            8 => 3,
            4 => 2,
            2 => 1,
            _ => 0
        };
    }

    /// <summary>
    /// Serializable progress state for saving/loading.
    /// </summary>
    public class ChiselProgress
    {
        public string ModelFileName;
        public int StartX, StartY, StartZ;
        public int OffsetVoxX, OffsetVoxY, OffsetVoxZ;
        public string Alignment;
        public int CurrentIndex;
        public int TotalOperations;

        // For generated models (non-vox): re-run generator to reproduce
        public string GeneratorName;
        public Dictionary<string, object> GeneratorParams;

        // Material assignments (palette idx → block code). Saved for colored models.
        public Dictionary<byte, string> MaterialAssignments;
    }

    /// <summary>
    /// Brush sizes from largest to smallest (ChiselWiz: VoxelConstants.BrushSizes)
    /// </summary>
    public static class VoxelConstants
    {
        public const int BlockSize = 16;
        public static readonly int[] BrushSizes = { 8, 4, 2, 1 };
    }

    public class ChiselConveyor
    {
        private ICoreClientAPI capi;
        private VoxelsStorage myVox;

        private List<ChiselOperation> operationQueue;
        private List<ChiselOperation> deferredOps;    // last-voxel removes (deferred to end)
        private List<BlockPos> blocksToBreak;
        private int currentIndex = 0;
        private int breakIndex = 0;
        private bool isBreakingPhase = true;

        private long tickerID;
        private bool activeChiseling = false;
        private int lastReportedProgress = -1;
        private BlockPos lastChiseledBlock = null;
        private long lastSentMs = 0;
        private const long SERVER_LAG_THRESHOLD_MS = 500;

        // Player-reach guard: VS server enforces a picking range (~4.5 blocks by default).
        // Packets sent for blocks outside that range are silently dropped server-side, but
        // the client conveyor would still mark them "done" and progress would diverge from
        // the world. We refuse to send ops when the next target block is too far and fire
        // the OnReachStateChanged event so the HUD can show / hide a friendly warning.
        private bool reachBlocked = false;
        private const float REACH_TOLERANCE = 0.5f; // matches VS's "+0.5" used in pos checks

        /// <summary>True while the conveyor is paused because the player walked out of range.</summary>
        public bool ReachBlocked => reachBlocked;
        public event Action<bool> OnReachStateChanged;

        // "Chisel not in active hand" state — fires once on transition so the HUD can
        // show / hide a single badge instead of spamming chat every tick.
        private bool chiselMissing = false;
        public event Action<bool> OnChiselMissingChanged;

        // "Need block X in inventory" — fires with the missing block's display name on
        // change. Pass null to clear. Same anti-spam rationale as the chisel event.
        private string lastMissingMaterialName = null;
        public event Action<string> OnMaterialMissingChanged;

        // "Cursor is busy — drop what you're holding" badge. Fires once on
        // transition. The conveyor uses the mouse slot to ferry materials
        // into AddMaterial; if it's occupied (player picked up an item, etc.)
        // the conveyor silently froze before — now surfaces the cause.
        private bool mouseBusy = false;
        public event Action<bool> OnMouseBusyChanged;
        private void SetMouseBusy(bool busy)
        {
            if (mouseBusy == busy) return;
            mouseBusy = busy;
            OnMouseBusyChanged?.Invoke(busy);
        }

        // Adaptive speed
        private int opsPerTick = 1;
        private int maxOpsPerTick = 8;
        private int successStreak = 0;
        private bool adaptiveSpeed = true;

        // --- (A) Goal geometry cache ----------------------------------------
        // Captured once per run so the ADD facing picker can read the TARGET
        // shape directly instead of the lagging client block-entity cache. We
        // know the goal exactly, so we can always pick a facing whose source
        // neighbour is solid at send time (only the just-removed voxel is ever
        // transiently empty), making ADDs land on the first try with no
        // lag-sensitive guessing.
        private Dictionary<BlockPos, VoxelBlockData> goalBlocksCache;

        // --- (C) Incremental verification scope -----------------------------
        // Blocks we actually sent ops to. The post-run verification only needs
        // to re-read THESE (a block we never touched can't have drifted), and
        // each retry narrows further to just the blocks that still showed a
        // diff — replacing the old "re-scan every block in the model, every
        // pass" with a dirty-set sweep.
        private readonly HashSet<BlockPos> touchedBlocks = new HashSet<BlockPos>();
        private HashSet<BlockPos> verifyScope;

        /// <summary>
        /// Reads ModSettings and applies them to the conveyor's speed state.
        /// Picks the SP or MP track based on the client's current connection.
        /// Called at StartConveyor and ResumeFromIndex so live changes take effect
        /// at the next run.
        /// </summary>
        private void ApplySpeedSettings()
        {
            var s = ModSettings.Instance;
            adaptiveSpeed = s.AdaptiveSpeed;
            bool sp = capi.IsSinglePlayer;
            maxOpsPerTick = sp ? s.MaxOpsPerTickSP : s.MaxOpsPerTickMP;
            int initial  = sp ? s.InitialOpsPerTickSP : s.InitialOpsPerTickMP;

            // Carve mode is structurally fragile compared to normal mode: every
            // model voxel needs a REMOVE+ADD pair (2× the packets) AND each ADD
            // requires its source voxel — one step in the facing direction — to
            // be solid. A single dropped ADD can cascade into adjacent ADDs
            // failing because their source voxel is empty. Halving the rate
            // keeps far fewer packets in flight at once so the server processes
            // them in order with breathing room — drops near-zero in practice.
            // Player can opt out via Settings → "Auto-throttle carve mode".
            if (PreserveSurroundings && s.CarveAutoThrottle)
            {
                maxOpsPerTick = Math.Max(1, maxOpsPerTick / 2);
                initial       = Math.Max(1, initial       / 2);
            }

            opsPerTick = Math.Min(initial, maxOpsPerTick);
        }

        // Caches
        private HashSet<BlockPos> confirmedChiselBlocks = new HashSet<BlockPos>();
        private int lastToolMode = -1;

        // Multi-color state — computed at StartConveyor based on MaterialMapping.
        // Global map (kept for compatibility); per-block maps are the authoritative source.
        private Dictionary<byte, byte> paletteToMaterialIdx = new Dictionary<byte, byte>();
        // Per-block palette index → materialIdx maps.
        // Each chisel block only registers the colors it actually contains, so there are
        // no "extra" material slots and the ordering is always deterministic.
        private Dictionary<BlockPos, Dictionary<byte, byte>> blockPaletteToMatIdx
            = new Dictionary<BlockPos, Dictionary<byte, byte>>();
        // Which chisel blocks have had all non-base materials added.
        private HashSet<BlockPos> materialsInitialized = new HashSet<BlockPos>();

        // Time estimation
        private long sessionStartTimeMs = 0;
        private int sessionStartOps = 0;

        // Progress tracking — always sum both phases for smooth bar
        public int TotalOperations => (blocksToBreak?.Count ?? 0) + (operationQueue?.Count ?? 0);
        public int CompletedOperations => breakIndex + (isBreakingPhase ? 0 : currentIndex);
        public float ProgressPercent => TotalOperations > 0 ? (float)CompletedOperations / TotalOperations * 100f : 0f;
        public bool IsActive => activeChiseling;
        public string ModelName => myVox?.GetFileName() ?? "";

        // Events for HUD
        public event Action<float> OnProgressChanged;
        public event Action OnCompleted;
        // Events for HUD

        /// <summary>
        /// When true, the conveyor switches to "carve into existing block" mode:
        ///   - Phase 1 (break envelope cells not in model) is skipped entirely.
        ///   - Phase 2 builds ADD-only ops — every model voxel is added on top
        ///     of the existing block's material. Non-model voxels in the chisel
        ///     block stay as the existing material (no REMOVE ops are emitted).
        /// Use case: inscribing a small sculpture INTO a stone wall while
        /// leaving the rest of the wall intact.
        ///
        /// For mono-colour models the active hotbar block is automatically used
        /// as the carving material — see <see cref="carveMonoMapping"/>.
        /// </summary>
        public bool PreserveSurroundings { get; set; } = false;

        /// <summary>
        /// In carve mode + mono-colour: a synthetic palette → active-hotbar-block
        /// mapping used for the duration of the run. Pulled into
        /// <see cref="ActiveMapping"/> so the rest of the pipeline (palette
        /// resolution, material slot allocation, ADD packet sending) treats
        /// the carve material like any normal coloured-model material, with
        /// no special-casing downstream. Reset to null on Stop so the model's
        /// real (empty) MaterialMapping isn't accidentally persisted.
        /// </summary>
        private MaterialMapping carveMonoMapping;

        /// <summary>
        /// The effective material mapping for this conveyor run. Returns the
        /// synthesised carve-mono mapping when in carve-mode + mono-colour;
        /// otherwise the model's own mapping. Read-only — callers must never
        /// mutate this through the property.
        /// </summary>
        private MaterialMapping ActiveMapping
            => carveMonoMapping ?? myVox?.MaterialMapping;

        // After the main queue empties we run a verification pass: walk every
        // model chisel block, diff its real voxel state against the goal, and
        // emit corrective REMOVE/ADD ops for anything the server dropped along
        // the way (random gaps on busy MP servers). Capped at MAX_VERIFY_PASSES
        // so a server that's silently rejecting all packets doesn't trap us in
        // a loop.
        private int verificationAttempts = 0;
        private const int MAX_VERIFY_PASSES = 8;
        // Gap count measured by the PREVIOUS verification pass. Used to bail out
        // early: if a corrective pass didn't actually shrink the diff, the
        // remaining mismatches are ones the server keeps rejecting and burning
        // through all MAX_VERIFY_PASSES (each paying a delayMs wait + full
        // rescan) just stalls the player for nothing. Reset per run.
        private int lastVerifyGapCount = int.MaxValue;

        // --- Settle phase ---------------------------------------------------
        // The conveyor sends ops FAR faster than the server applies them: the
        // integrated singleplayer server's block-tick thread is the bottleneck
        // (a flood shows up as the vanilla "host not responding / server
        // overloaded" popup). So when the client queue drains, the *world* is
        // not done yet — thousands of our ops are still queued server-side, and
        // the client BlockEntity cache only reflects what the server already
        // applied. If we verify immediately we see almost the whole model as
        // "wrong" (e.g. 42k voxels) and re-send it on top of the still-draining
        // server → 5-minute grind + disconnect. Instead we SETTLE: poll the gap
        // while sending nothing; as the server catches up the gap shrinks; once
        // it stops shrinking the residual is the genuine set of dropped ops,
        // which is then corrected. In singleplayer (reliable in-process
        // delivery) the residual is typically zero — no re-chisel at all.
        private int settlePolls;
        private int lastSettleGap;
        private int settleNoDropStreak;
        private const int SETTLE_PLATEAU_LIMIT = 3;  // consecutive no-shrink polls ⇒ server done
        private const int MAX_SETTLE_POLLS = 1200;   // absolute safety cap (~14 min @ 700 ms)

        // Set true while RunVerificationPass is dispatching corrective ops.
        // Used by SendChiselPacket to switch to "smart facing" — read the
        // chisel BE's current voxel state and pick a facing whose SOURCE
        // voxel is solid, not the hard-coded UP/DOWN that the main run uses.
        // Smart facing only makes sense at verification time because the
        // client BE cache lags the server; during the main run it's already
        // out-of-date relative to the server's view.
        private bool inVerificationPhase = false;

        public ChiselConveyor(ICoreClientAPI clientApi, VoxelsStorage storage)
        {
            capi = clientApi;
            myVox = storage;
        }

        /// <summary>
        /// Returns the expected ops/sec given the current connection (SP/MP) and
        /// the user's speed settings. Used for PRE-RUN estimates in the Model
        /// Browser. Actual runtime ETA uses measured throughput, not this value.
        ///
        /// Adaptive ON: averages Initial and Max since the rate ramps linearly
        /// during the run. Adaptive OFF: fixed at Initial.
        /// </summary>
        public static float EstimateOpsPerSec(ICoreClientAPI capi)
        {
            var s = ModSettings.Instance;
            bool sp = capi.IsSinglePlayer;
            int ticksPerSec = sp ? 40 : 10;          // matches RegisterGameTickListener(25ms / 100ms)
            int initial = sp ? s.InitialOpsPerTickSP : s.InitialOpsPerTickMP;
            int max     = sp ? s.MaxOpsPerTickSP     : s.MaxOpsPerTickMP;
            float effective = s.AdaptiveSpeed ? (initial + max) * 0.5f : initial;
            if (effective < 1f) effective = 1f;
            return effective * ticksPerSec;
        }

        /// <summary>
        /// Pre-run time estimate in seconds for the given op count, using the
        /// current settings and connection mode.
        /// </summary>
        public static int EstimateSeconds(ICoreClientAPI capi, int ops)
        {
            if (ops <= 0) return 0;
            float opsPerSec = EstimateOpsPerSec(capi);
            return (int)Math.Ceiling(ops / opsPerSec);
        }

        /// <summary>
        /// Estimates remaining time in seconds based on current session throughput.
        /// Returns -1 if not enough data to estimate.
        /// </summary>
        public int GetEstimatedRemainingSeconds()
        {
            if (!activeChiseling || TotalOperations == 0) return -1;
            int completedThisSession = CompletedOperations - sessionStartOps;
            if (completedThisSession < 20) return -1; // need some data points

            long elapsedMs = capi.ElapsedMilliseconds - sessionStartTimeMs;
            if (elapsedMs <= 0) return -1;

            double msPerOp = (double)elapsedMs / completedThisSession;
            int remaining = TotalOperations - CompletedOperations;
            return (int)(msPerOp * remaining / 1000.0);
        }

        /// <summary>
        /// Pre-calculates the number of chisel operations for a model (no world state needed).
        /// Used to show estimates before chiseling starts.
        /// </summary>
        public static int CountChiselOperations(VoxelsStorage storage)
        {
            var voxelBlocks = storage.GetVoxelBlocks();
            var ops = new List<ChiselOperation>();
            var deferred = new List<ChiselOperation>();

            // baseIdx is a synthetic sentinel for "unmapped palette colors" — voxels of
            // any unmapped color will fall through to MaterialIds[0] (whatever the player
            // placed in world). We pick one that's guaranteed NOT in mapped so the coloring
            // pass treats all mapped colors as needing REMOVE+ADD.
            byte baseIdx = 255;
            HashSet<byte> mapped = null;
            if (storage.MaterialMapping != null && !storage.MaterialMapping.IsEmpty)
            {
                mapped = new HashSet<byte>(storage.MaterialMapping.Assignments.Keys);
                while (mapped.Contains(baseIdx) && baseIdx > 0) baseIdx--;
            }

            byte[][] palette = storage.Palette;
            foreach (var kvp in voxelBlocks)
            {
                ComputeBlockOps(kvp.Key, kvp.Value, ops, deferred, baseIdx, mapped, palette);
            }

            return ops.Count + deferred.Count;
        }

        public bool ChisellingActive() => activeChiseling;

        public void StartConveyor()
        {
            verificationAttempts = 0;
            lastVerifyGapCount = int.MaxValue;
            SetupCarveMonoMappingIfNeeded();

            confirmedChiselBlocks.Clear();
            materialsInitialized.Clear();
            needsMaterialReinit.Clear();

            // CRITICAL ORDER: BuildPaletteToMaterialIdxMap must run BEFORE
            // BuildOperationQueue. The queue builder uses the diff path
            // (variant 3) for blocks that are already chisel blocks in the
            // world, and that path looks up <see cref="blockPaletteToMatIdx"/>
            // to decide whether a voxel's current material matches the goal.
            // With the old order (queue first, map after) the diff would
            // fall back to "presence only" and re-emit colouring ops for
            // already-correct voxels — defeating the whole point.
            BuildPaletteToMaterialIdxMap();
            BuildOperationQueue();

            // (A/C) Capture goal geometry for facing + verification scope.
            goalBlocksCache = myVox.GetVoxelBlocks();
            touchedBlocks.Clear();
            verifyScope = null;

            activeChiseling = true;
            isBreakingPhase = blocksToBreak.Count > 0;
            breakIndex = 0;
            currentIndex = 0;
            lastReportedProgress = -1;
            lastChiseledBlock = null;
            lastSentMs = 0;

            // Speed init — prefer user settings, fall back to SP/MP defaults.
            ApplySpeedSettings();
            successStreak = 0;
            lastToolMode = -1;

            sessionStartTimeMs = capi.ElapsedMilliseconds;
            sessionStartOps = 0;

            // Variant 3 short-circuit: when both phases produced no ops the
            // world already matches the model. No tick listener, no chisel
            // wear, no verification — re-running an identical model is a true
            // no-op. ModelingMod's "TotalOperations == 0" check in OnHudStart
            // shows the "Model already complete" pill to the player.
            if (blocksToBreak.Count == 0 && operationQueue.Count == 0)
            {
                activeChiseling = false;
                return;
            }

            int tickMs = capi.IsSinglePlayer ? 25 : 100;
            tickerID = capi.World.RegisterGameTickListener(ProcessTick, tickMs);


            SaveProgress();
        }

        /// <summary>
        /// Builds the palette-index → material-index map based on the model's used colors
        /// and the player's chosen MaterialMapping.
        ///
        /// MaterialIds[0] is reserved for whatever block the player placed in the world
        /// (becomes the fallback for unmapped palette colors). Mapped colors get matIdx 1,
        /// 2, 3, ... — even if a mapped color is "first" in the palette. This way, the
        /// player's color selection is always honored, and only unmapped colors fall
        /// through to the placed base block.
        /// </summary>
        private void BuildPaletteToMaterialIdxMap()
        {
            paletteToMaterialIdx.Clear();
            blockPaletteToMatIdx.Clear();

            var mapping = ActiveMapping;
            if (mapping == null || mapping.IsEmpty) return;

            // Build PER-BLOCK maps: only the colors actually present in each chisel block
            // are registered as materials for that block. This prevents "extra colors" from
            // being added to blocks that don't use them, and ensures slot indices are
            // consistent regardless of what materials the block already contains.
            //
            // CRITICAL: when a block has more distinct mapped colours than will fit in
            // MaterialIds (16 slots = 1 base + 15 extras), we MUST pick the same top-15
            // colours that AppendColoringOps will pick when emitting REMOVE+ADD pairs —
            // otherwise some voxels get ADD ops targeting unregistered slots (which the
            // server rejects, leaving voxels as base material). Hence both functions
            // use TOP-15-BY-USAGE, with palette-index ascending as a deterministic
            // tiebreaker for equal-usage colours.
            var voxelBlocks = myVox.GetVoxelBlocks();
            foreach (var kvp in voxelBlocks)
            {
                var goalData = kvp.Value;
                // Count voxels per mapped colour
                var counts = new Dictionary<byte, int>();
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 16; y++)
                        for (int z = 0; z < 16; z++)
                        {
                            if (!goalData.Voxels[x, y, z]) continue;
                            byte idx = goalData.MaterialIndex[x, y, z];
                            if (!mapping.Assignments.ContainsKey(idx)) continue;
                            if (!counts.TryGetValue(idx, out int c)) c = 0;
                            counts[idx] = c + 1;
                        }
                if (counts.Count == 0) continue;

                // Sort: usage desc → most-used colours register first, so even if
                // we're under the limit the slot order remains predictable for
                // matching against AppendColoringOps's allowedColors.
                var ordered = new List<KeyValuePair<byte, int>>(counts);
                ordered.Sort((a, b) =>
                {
                    int byUsage = b.Value.CompareTo(a.Value);
                    if (byUsage != 0) return byUsage;
                    return a.Key.CompareTo(b.Key); // tiebreaker: palette idx asc
                });

                var blockMap = new Dictionary<byte, byte>();
                byte matIdx = 1; // 0 reserved for the base (placed) block
                foreach (var pair in ordered)
                {
                    blockMap[pair.Key] = matIdx++;
                    if (matIdx >= VoxelsStorage.MaxMaterialsPerBlock) break;
                }
                blockPaletteToMatIdx[kvp.Key] = blockMap;
            }

            // Build legacy global map from UsedPaletteIndices (used only for the
            // CheckAndFixPartialBlock guard; coloring ops use per-block maps).
            if (myVox.UsedPaletteIndices != null)
            {
                byte gIdx = 1;
                foreach (byte paletteIdx in myVox.UsedPaletteIndices)
                {
                    if (!mapping.Assignments.ContainsKey(paletteIdx)) continue;
                    paletteToMaterialIdx[paletteIdx] = gIdx++;
                    if (gIdx >= VoxelsStorage.MaxMaterialsPerBlock) break;
                }
            }
        }

        public void ResumeFromIndex(int savedIndex)
        {
            verificationAttempts = 0;
            lastVerifyGapCount = int.MaxValue;
            SetupCarveMonoMappingIfNeeded();

            confirmedChiselBlocks.Clear();
            materialsInitialized.Clear();
            needsMaterialReinit.Clear();

            // Same ordering rule as StartConveyor — palette → matIdx map
            // first, so BuildOperationQueue's diff path can use it.
            BuildPaletteToMaterialIdxMap();
            BuildOperationQueue();

            // (A/C) Capture goal geometry for facing + verification scope.
            goalBlocksCache = myVox.GetVoxelBlocks();
            touchedBlocks.Clear();
            verifyScope = null;

            activeChiseling = true;

            // Start from beginning — FilterCompletedOperations will skip
            // all operations that are already done by checking real block state.
            // This is more reliable than trusting savedIndex which can drift
            // when CheckAndFixPartialBlock modifies the queue.
            isBreakingPhase = blocksToBreak.Count > 0;
            breakIndex = 0;
            currentIndex = 0;

            lastReportedProgress = -1;
            lastChiseledBlock = null;
            lastSentMs = 0;

            // Filter out operations that are already done in the world (crash recovery)
            // Filter pre-completed ops on resume; no chat noise — the progress bar
            // jumps forward visibly and that's enough feedback for the player.
            FilterCompletedOperations();

            // Speed init — prefer user settings, fall back to SP/MP defaults.
            ApplySpeedSettings();
            successStreak = 0;
            lastToolMode = -1;

            sessionStartTimeMs = capi.ElapsedMilliseconds;
            sessionStartOps = CompletedOperations;

            // Variant 3: same short-circuit as StartConveyor. Picks up the
            // case where the player chiseled the model by hand between
            // sessions and resumes a now-completed save.
            if (blocksToBreak.Count == 0 && operationQueue.Count == 0)
            {
                activeChiseling = false;
                return;
            }

            int tickMs = capi.IsSinglePlayer ? 25 : 100;
            tickerID = capi.World.RegisterGameTickListener(ProcessTick, tickMs);

        }

        public void PauseConveyor()
        {
            capi.World.UnregisterGameTickListener(tickerID);
            // Clear the lag-protection timestamp — without this, a long
            // pause makes (now - lastSentMs) huge, and the very first tick
            // after Resume falls into the SERVER_LAG_THRESHOLD_MS branch
            // forever. See the matching note in ProcessTick.
            lastSentMs = 0;
            SaveProgress();
        }

        public void ResumeConveyor()
        {
            int tickMs = capi.IsSinglePlayer ? 25 : 100;
            tickerID = capi.World.RegisterGameTickListener(ProcessTick, tickMs);

            // Belt-and-braces: even if PauseConveyor wasn't called (e.g. a
            // resume kicked off without an explicit pause), make sure the
            // lag-protection guard doesn't fire on the first tick because of
            // a pre-pause-era timestamp.
            lastSentMs = 0;

            // Force the next ReportProgress to fire so the HUD picks up the
            // current state immediately. Without this, the int-dedupe in
            // ReportProgress would skip firing because lastReportedProgress
            // still holds the pre-pause value — and the HUD (whose `progress`
            // field was reset to 0 by ShowChiseling in older builds) would
            // sit at 0% until enough chisel ops succeed to bump the rounded
            // percent by one. On a reach-blocked resume nothing would fire
            // at all and the bar stayed empty.
            lastReportedProgress = -1;
            OnProgressChanged?.Invoke(ProgressPercent);
        }

        public void StopConveyor()
        {
            activeChiseling = false;
            capi.World.UnregisterGameTickListener(tickerID);
            DeleteProgressFile();
            // Drop the carve-mono synthetic mapping so a future Resume (with a
            // different hotbar block) re-synthesises against the current state.
            carveMonoMapping = null;
        }

        // ====================================================================
        // ChiselWiz-style algorithm: Hierarchical brush sweep (8 → 4 → 2 → 1)
        // ====================================================================

        /// <summary>
        /// Carve mode + mono-colour models need a "carving material" — the
        /// active hotbar block is the natural choice (matches the user's
        /// intuition: "the block I'm holding is what I'm inscribing with").
        /// We synthesise a temporary <see cref="MaterialMapping"/> that maps
        /// every used palette index to that block, so the downstream pipeline
        /// can treat the run as if it were a normal coloured-model run with
        /// one slot. No-op when carve mode is off, when the model already
        /// has a real mapping, or when the active slot doesn't hold a block.
        /// </summary>
        private void SetupCarveMonoMappingIfNeeded()
        {
            carveMonoMapping = null;
            if (!PreserveSurroundings) return;
            if (myVox?.MaterialMapping != null && !myVox.MaterialMapping.IsEmpty) return;

            // Walk the active hotbar slot — must hold a chisellable block. We
            // skip the chisel itself (it's a tool, not a material) and let the
            // player override with whatever block they want as the inlay.
            var slot = capi.World.Player?.InventoryManager?.ActiveHotbarSlot;
            var stack = slot?.Itemstack;
            var block = stack?.Block;
            if (block == null || block.BlockId == 0 || block.Code == null) return;
            // Avoid using the chisel as the "material" — it's not a placeable
            // block and the AddMaterial path would silently no-op.
            if (stack.Collectible is ItemChisel) return;

            var synth = new MaterialMapping();
            if (myVox.UsedPaletteIndices == null) return;
            var loc = block.Code.Clone();
            foreach (byte pIdx in myVox.UsedPaletteIndices)
            {
                synth.Assign(pIdx, loc);
            }
            if (synth.IsEmpty) return;
            carveMonoMapping = synth;
        }

        private void BuildOperationQueue()
        {
            if (PreserveSurroundings)
            {
                BuildOperationQueueCarve();
                return;
            }

            operationQueue = new List<ChiselOperation>();
            deferredOps = new List<ChiselOperation>();
            blocksToBreak = new List<BlockPos>();

            var voxelBlocks = myVox.GetVoxelBlocks();
            var requiredSet = new HashSet<BlockPos>(voxelBlocks.Keys);

            // Phase 1: Find blocks to break (in bounding box but NOT in model).
            // Carve mode never reaches here — it's handled by BuildOperationQueueCarve
            // which leaves blocksToBreak empty.
            var dimensionBlocks = myVox.GetDimensionsBlocksList();
            foreach (var pos in dimensionBlocks)
            {
                if (!requiredSet.Contains(pos))
                {
                    // Only break if there's actually a block there
                    var block = capi.World.BlockAccessor.GetBlock(pos);
                    if (block != null && block.BlockId != 0)
                    {
                        blocksToBreak.Add(pos);
                    }
                }
            }

            // Sort blocks to break bottom-to-top (layer by layer visual effect)
            blocksToBreak.Sort((a, b) =>
            {
                int cmp = a.Y.CompareTo(b.Y);
                if (cmp != 0) return cmp;
                cmp = a.X.CompareTo(b.X);
                if (cmp != 0) return cmp;
                return a.Z.CompareTo(b.Z);
            });

            // Phase 2: For each model block, compute chisel operations
            // Sorted by Y (bottom-up), X, Z — preserves within-block brush order (8→4→2→1)
            var sortedBlocks = voxelBlocks
                .OrderBy(kvp => kvp.Key.Y)
                .ThenBy(kvp => kvp.Key.X)
                .ThenBy(kvp => kvp.Key.Z);

            // Same sentinel approach as CountChiselOperations — baseIdx is NEVER a
            // real mapped palette color, so the coloring pass generates REMOVE+ADD
            // pairs for ALL mapped colors. Unmapped voxels stay as base (placed block).
            byte baseIdx = 255;
            HashSet<byte> mapped = null;
            if (myVox.MaterialMapping != null && !myVox.MaterialMapping.IsEmpty)
            {
                mapped = new HashSet<byte>(myVox.MaterialMapping.Assignments.Keys);
                while (mapped.Contains(baseIdx) && baseIdx > 0) baseIdx--;
            }

            byte[][] palette = myVox.Palette;
            foreach (var kvp in sortedBlocks)
            {
                // Variant 3: if the world position is already a chisel block,
                // diff its current voxel state against the goal and emit ONLY
                // the corrective REMOVE/ADD ops needed to converge. Re-running
                // an identical model is a no-op; minor edits cost a handful of
                // ops instead of a full rebuild — and the chisel item doesn't
                // burn durability replaying already-completed work.
                //
                // Same algorithm is used for the post-run verification pass
                // (see BuildCorrectiveOps → AppendDiffOpsForBlock), so the
                // "skip done work at start" and "catch dropped packets at end"
                // share one source of truth.
                var existing = capi.World.BlockAccessor.GetBlockEntity(kvp.Key)
                    as BlockEntityMicroBlock;
                if (existing != null)
                {
                    AppendDiffOpsForBlock(kvp.Key, kvp.Value, existing, palette, operationQueue);
                }
                else
                {
                    ComputeBlockOps(kvp.Key, kvp.Value, operationQueue, deferredOps, baseIdx, mapped, palette);
                }
            }

            // Append deferred operations (single-voxel removes delayed to preserve block existence)
            operationQueue.AddRange(deferredOps);
            deferredOps = null;
        }

        /// <summary>
        /// Carve-mode queue builder. For each model voxel emits a REMOVE
        /// immediately followed by an ADD with the voxel's carving material.
        /// Plain ADD-only ops don't work — vanilla ChiselMode.Apply rejects
        /// adds whose TARGET voxel is already occupied, and in carve mode
        /// every voxel starts full of the base material (the existing block).
        /// The REMOVE empties the slot, the very next ADD fills it with the
        /// carving material. Non-model voxels are never touched, so the
        /// surrounding base material stays exactly as it was.
        ///
        /// Sweep order (Y → X → Z, model voxel only) is intentional: when an
        /// ADD's source voxel must be solid (it sits one step in the facing
        /// direction from the target), the source is ALWAYS solid because
        /// either we haven't touched it yet (base material) or we just
        /// finished filling it (carving material).
        ///
        /// Mono-colour models use <see cref="carveMonoMapping"/> (synthesised
        /// from the active hotbar block in <see cref="SetupCarveMonoMappingIfNeeded"/>),
        /// so every model voxel resolves to that block. Without a usable
        /// active hotbar block ResolveAddMatIdx returns 0 (= base slot),
        /// the ADD effectively re-paints with base material, and the net
        /// result is a no-op — the model "doesn't carve into anything" and
        /// the player sees no visible change, which is the natural feedback.
        /// </summary>
        private void BuildOperationQueueCarve()
        {
            operationQueue = new List<ChiselOperation>();
            deferredOps = new List<ChiselOperation>();
            blocksToBreak = new List<BlockPos>(); // carve mode never breaks

            var voxelBlocks = myVox.GetVoxelBlocks();

            // Same sort as the normal path — bottom-up, then X, then Z — so
            // the visual progress flows layer by layer AND every ADD's source
            // voxel (one step in the facing direction) is guaranteed solid
            // (untouched base material, or already-replaced carving material).
            var sortedBlocks = voxelBlocks
                .OrderBy(kvp => kvp.Key.Y)
                .ThenBy(kvp => kvp.Key.X)
                .ThenBy(kvp => kvp.Key.Z);

            foreach (var kvp in sortedBlocks)
            {
                var blockPos = kvp.Key;
                var data = kvp.Value;
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 16; y++)
                        for (int z = 0; z < 16; z++)
                        {
                            if (!data.Voxels[x, y, z]) continue;
                            byte palette = data.MaterialIndex[x, y, z];

                            // REMOVE the base voxel sitting at this position.
                            // PaletteIdx is irrelevant for REMOVE — the server
                            // reads only the position + isRemove flag.
                            operationQueue.Add(new ChiselOperation(
                                blockPos, x, y, z, 1, isRemove: true, paletteIdx: 0));
                            // ADD with the carving material's palette index.
                            // The actual slot in chisel.MaterialIds is resolved
                            // at send time by ResolveAddMatIdx.
                            operationQueue.Add(new ChiselOperation(
                                blockPos, x, y, z, 1, isRemove: false, paletteIdx: palette));
                        }
            }
        }

        /// <summary>
        /// Checks actual world state and removes operations that are already completed.
        /// Useful for crash recovery when progress file is behind the real world state.
        /// Uses BlockEntityMicroBlock.ConvertToVoxels() to read current voxel data.
        /// Returns the number of filtered (skipped) operations.
        /// </summary>
        private int FilterCompletedOperations()
        {
            if (operationQueue == null || operationQueue.Count == 0) return 0;

            // Collect unique blocks in the remaining operation range
            var blockVoxelCache = new Dictionary<BlockPos, BoolArray16x16x16>();
            int startIdx = isBreakingPhase ? 0 : currentIndex;

            for (int i = startIdx; i < operationQueue.Count; i++)
            {
                var bp = operationQueue[i].Block;
                if (blockVoxelCache.ContainsKey(bp)) continue;

                var be = capi.World.BlockAccessor.GetBlockEntity(bp);
                if (be is BlockEntityMicroBlock microBlock)
                {
                    microBlock.ConvertToVoxels(out BoolArray16x16x16 voxels, out _);
                    blockVoxelCache[bp] = voxels;
                }
            }

            if (blockVoxelCache.Count == 0) return 0;

            // Filter operations: skip removes where target voxels are already empty
            var newQueue = new List<ChiselOperation>(operationQueue.Count);
            int filtered = 0;

            for (int i = 0; i < operationQueue.Count; i++)
            {
                // Keep all operations before current index (already counted as done)
                if (!isBreakingPhase && i < currentIndex)
                {
                    newQueue.Add(operationQueue[i]);
                    continue;
                }

                var op = operationQueue[i];

                if (!op.IsRemove || !blockVoxelCache.TryGetValue(op.Block, out var currentVoxels))
                {
                    newQueue.Add(op);
                    continue;
                }

                // Check if ALL voxels in the brush region are already empty
                bool allEmpty = true;
                for (int dx = 0; dx < op.BrushSize && allEmpty; dx++)
                    for (int dy = 0; dy < op.BrushSize && allEmpty; dy++)
                        for (int dz = 0; dz < op.BrushSize && allEmpty; dz++)
                        {
                            int vx = op.X + dx, vy = op.Y + dy, vz = op.Z + dz;
                            if (vx < 16 && vy < 16 && vz < 16 && currentVoxels[vx, vy, vz])
                                allEmpty = false;
                        }

                if (allEmpty)
                    filtered++;
                else
                    newQueue.Add(op);
            }

            if (filtered > 0)
            {
                operationQueue = newQueue;
                // Adjust currentIndex since we removed entries before it might shift
                // But we preserved all entries before currentIndex, so it stays valid
            }

            // Also filter blocksToBreak — skip already-broken blocks
            if (isBreakingPhase && blocksToBreak != null)
            {
                var newBreaks = new List<BlockPos>();
                int breakFiltered = 0;
                for (int i = 0; i < blocksToBreak.Count; i++)
                {
                    if (i < breakIndex)
                    {
                        newBreaks.Add(blocksToBreak[i]);
                        continue;
                    }
                    var block = capi.World.BlockAccessor.GetBlock(blocksToBreak[i]);
                    if (block != null && block.BlockId != 0)
                        newBreaks.Add(blocksToBreak[i]);
                    else
                        breakFiltered++;
                }
                if (breakFiltered > 0)
                {
                    blocksToBreak = newBreaks;
                    filtered += breakFiltered;
                }
            }

            return filtered;
        }

        /// <summary>
        /// ChiselWiz-style: hierarchical brush sweep for a single block.
        /// Start from brush size 8 down to 1. For each region, check if ALL voxels
        /// in that region need to be removed. If yes, use the big brush. Otherwise,
        /// subdivide to smaller brushes.
        ///
        /// Key insight from ChiselWiz: defer the removal of the last voxel in a block
        /// so the block entity doesn't disappear mid-operation.
        /// </summary>
        /// <summary>
        /// Threshold: only use remove-and-rebuild in blocks that are mostly solid.
        /// Thin-walled blocks (domes, shells) have low goal counts — R&amp;R would
        /// generate too many add operations, causing visible holes if any fail.
        /// At 75%+ fill, the block is massive enough that a few missing voxels
        /// from failed adds are invisible inside the solid volume.
        /// </summary>
        private const int REBUILD_MIN_GOAL_VOXELS = 4096 * 3 / 4; // 3072

        private static void ComputeBlockOps(BlockPos blockPos, VoxelBlockData goalData,
            List<ChiselOperation> ops, List<ChiselOperation> deferred,
            byte baseIdx = 0, HashSet<byte> mappedIndices = null,
            byte[][] palette = null)
        {
            // Working copy: tracks what's been "processed" so far
            // Start with all 4096 voxels filled (solid block), goal = model voxels
            bool[,,] currentState = new bool[16, 16, 16];
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        currentState[x, y, z] = true; // solid block

            // Count how many voxels the goal has (we need to keep these)
            int goalVoxelCount = goalData.VoxelCount;
            if (goalVoxelCount == 4096)
            {
                // Full block — add coloring if needed
                AppendColoringOps(blockPos, goalData, ops, baseIdx, mappedIndices, palette);
                return;
            }
            if (goalVoxelCount == 0) return;     // Should not happen (filtered earlier)

            // Determine if this block is solid enough for remove-and-rebuild
            bool allowRebuild = goalVoxelCount >= REBUILD_MIN_GOAL_VOXELS;

            // Track remaining solid voxels in working state
            int remainingSolid = 4096;

            // Hierarchical sweep: 8 → 4 → 2 → 1
            foreach (int brushSize in VoxelConstants.BrushSizes)
            {
                int step = brushSize;
                for (int x = 0; x < 16; x += step)
                    for (int y = 0; y < 16; y += step)
                        for (int z = 0; z < 16; z += step)
                        {
                            ProcessSubBlock(blockPos, goalData, currentState,
                                x, y, z, brushSize, ref remainingSolid, ops, deferred,
                                allowRebuild);
                        }
            }

            // After REMOVE-based carving, add coloring ops for voxels that should be a specific color
            AppendColoringOps(blockPos, goalData, ops, baseIdx, mappedIndices, palette);
        }

        /// <summary>
        /// For each voxel with a mapped non-base color, append a REMOVE+ADD pair
        /// to replace the default (base) material with the assigned block color.
        /// Respects the VS per-block limit of 16 distinct materials:
        /// at most MaxMaterialsPerBlock−1 extra colors are added per block, rest fall back to base.
        ///
        /// DISABLED at runtime until material-registration flow is implemented.
        /// Without pre-registering materials on BlockEntityChisel, server ignores ADD ops with
        /// unknown materialIdx, leaving REMOVE-only effect that can destroy the chisel block.
        /// </summary>
        private static void AppendColoringOps(BlockPos blockPos, VoxelBlockData goalData,
            List<ChiselOperation> ops, byte baseIdx, HashSet<byte> mappedIndices,
            byte[][] palette)
        {
            if (mappedIndices == null || mappedIndices.Count == 0) return;

            // Collect distinct non-base colors actually used in this block
            var blockColors = new HashSet<byte>();
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        if (!goalData.Voxels[x, y, z]) continue;
                        byte tgt = goalData.MaterialIndex[x, y, z];
                        if (tgt != baseIdx && mappedIndices.Contains(tgt))
                            blockColors.Add(tgt);
                    }

            // Per-block VS limit: base + (MaxMaterialsPerBlock-1) extras = 16 slots total.
            // If exceeded we used to DROP the least-used colours, leaving their
            // voxels as base material — which produced deterministic "gaps" at
            // identical positions every run. Now we keep the top-15 by usage
            // and REMAP each dropped colour to its perceptually-closest
            // allowed colour (smaller visual loss, no holes).
            var allowedColors = blockColors;
            Dictionary<byte, byte> remap = null;
            if (blockColors.Count >= VoxelsStorage.MaxMaterialsPerBlock)
            {
                // Count voxels per color
                var counts = new Dictionary<byte, int>();
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 16; y++)
                        for (int z = 0; z < 16; z++)
                        {
                            if (!goalData.Voxels[x, y, z]) continue;
                            byte tgt = goalData.MaterialIndex[x, y, z];
                            if (blockColors.Contains(tgt))
                            {
                                if (!counts.ContainsKey(tgt)) counts[tgt] = 0;
                                counts[tgt]++;
                            }
                        }
                // Same sort order as BuildPaletteToMaterialIdxMap so the two
                // pickings agree on which 15 colours survive the cull. If the
                // sets diverged, voxels could get ADD ops for materials that
                // were never registered in the chisel block's MaterialIds —
                // exactly the deterministic-gap bug this whole block fixes.
                var sorted = new List<KeyValuePair<byte, int>>(counts);
                sorted.Sort((a, b) =>
                {
                    int byUsage = b.Value.CompareTo(a.Value);
                    if (byUsage != 0) return byUsage;
                    return a.Key.CompareTo(b.Key); // tiebreaker: palette idx asc
                });
                allowedColors = new HashSet<byte>();
                for (int i = 0; i < sorted.Count && allowedColors.Count < VoxelsStorage.MaxMaterialsPerBlock - 1; i++)
                    allowedColors.Add(sorted[i].Key);

                // Build the dropped → closest-allowed remap. Without a
                // palette we can't compute colour distances, so we fall back
                // to "remap to first allowed colour" — better than nothing.
                remap = new Dictionary<byte, byte>();
                foreach (var kv in sorted)
                {
                    byte droppedIdx = kv.Key;
                    if (allowedColors.Contains(droppedIdx)) continue;
                    byte chosen = NearestAllowedPaletteIdx(droppedIdx, allowedColors, palette);
                    remap[droppedIdx] = chosen;
                }
            }

            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        if (!goalData.Voxels[x, y, z]) continue;
                        byte tgt = goalData.MaterialIndex[x, y, z];
                        if (tgt == baseIdx) continue;
                        if (!allowedColors.Contains(tgt))
                        {
                            // Dropped colour — substitute its closest allowed
                            // neighbour so the voxel still gets a colour op
                            // instead of remaining as base material.
                            if (remap == null || !remap.TryGetValue(tgt, out tgt)) continue;
                        }
                        // REMOVE then ADD with the (possibly remapped) coloured material
                        ops.Add(new ChiselOperation(blockPos, x, y, z, 1, true, 0));
                        ops.Add(new ChiselOperation(blockPos, x, y, z, 1, false, tgt));
                    }
        }

        /// <summary>
        /// Finds the perceptually-closest palette index in <paramref name="allowed"/>
        /// to the colour at <paramref name="droppedIdx"/>. Falls back to the
        /// first allowed entry when the palette isn't available — better than
        /// returning the dropped index unchanged (which would leave a gap).
        /// </summary>
        private static byte NearestAllowedPaletteIdx(byte droppedIdx,
            HashSet<byte> allowed, byte[][] palette)
        {
            if (allowed == null || allowed.Count == 0) return droppedIdx;
            if (palette == null || droppedIdx >= palette.Length
                || palette[droppedIdx] == null)
            {
                foreach (var a in allowed) return a; // first allowed
                return droppedIdx;
            }
            var src = palette[droppedIdx];
            int sr = src[0], sg = src[1], sb = src[2];
            byte best = 0;
            int bestDist = int.MaxValue;
            bool any = false;
            foreach (byte a in allowed)
            {
                if (a >= palette.Length || palette[a] == null) continue;
                var c = palette[a];
                int dr = c[0] - sr, dg = c[1] - sg, db = c[2] - sb;
                int d = dr * dr + dg * dg + db * db; // RGB² — fine for "closest" decisions
                if (d < bestDist) { bestDist = d; best = a; any = true; }
            }
            if (!any)
            {
                foreach (var a in allowed) return a;
                return droppedIdx;
            }
            return best;
        }

        /// <summary>
        /// Process a sub-block region. Decides whether to remove it with the current brush.
        /// Mirrors ChiselWiz's ProcessSubBlock logic.
        /// </summary>
        private static void ProcessSubBlock(BlockPos blockPos, VoxelBlockData goalData,
            bool[,,] currentState, int sx, int sy, int sz, int brushSize,
            ref int remainingSolid, List<ChiselOperation> ops, List<ChiselOperation> deferred,
            bool allowRebuild)
        {
            int volume = brushSize * brushSize * brushSize;

            // Count how many voxels in this region are currently solid
            int currentCount = 0;
            // Count how many of those should be KEPT (exist in goal)
            int goalCount = 0;

            for (int dx = 0; dx < brushSize; dx++)
                for (int dy = 0; dy < brushSize; dy++)
                    for (int dz = 0; dz < brushSize; dz++)
                    {
                        int x = sx + dx, y = sy + dy, z = sz + dz;
                        if (currentState[x, y, z]) currentCount++;
                        if (goalData.Voxels[x, y, z]) goalCount++;
                    }

            if (currentCount == 0) return; // Already empty, skip

            // If goal wants ALL voxels in this region removed (goalCount == 0),
            // AND current has voxels here, we can remove the whole region at once
            if (goalCount == 0 && currentCount == volume)
            {
                // Check: would removing this leave the block completely empty?
                if (remainingSolid - volume <= 0 && brushSize == 1)
                {
                    // Defer single-voxel last removal to end
                    deferred.Add(new ChiselOperation(blockPos, sx, sy, sz, 1));
                    return;
                }

                if (remainingSolid - volume <= 0 && brushSize > 1)
                {
                    return; // Don't remove with big brush — subdivide to handle last-voxel
                }

                ops.Add(new ChiselOperation(blockPos, sx, sy, sz, brushSize));

                // Update working state
                for (int dx = 0; dx < brushSize; dx++)
                    for (int dy = 0; dy < brushSize; dy++)
                        for (int dz = 0; dz < brushSize; dz++)
                            currentState[sx + dx, sy + dy, sz + dz] = false;

                remainingSolid -= currentCount;
                return;
            }

            // ============================================================
            // Remove-and-rebuild optimization:
            // If few goal voxels exist in this region, it's cheaper to remove
            // the entire region with a big brush and add back individuals.
            // Cost: 1 remove + goalCount adds vs many subdivision operations.
            //
            // GUARDED by allowRebuild (block must be ≥75% solid):
            //   - Thin walls (domes/shells): skip R&R entirely → no holes
            //   - Massive blocks with small cutouts: use R&R → big speedup
            //     Even if a few adds fail, they're invisible inside the mass.
            //
            // Safety: block must keep ≥1 voxel after remove (before adds)
            // to prevent the server from destroying the block entity.
            // ============================================================
            if (allowRebuild && goalCount > 0 && brushSize > 1 && currentCount == volume
                && goalCount < volume / 3 && remainingSolid - volume > 0)
            {
                // Step 1: Remove entire region with big brush
                ops.Add(new ChiselOperation(blockPos, sx, sy, sz, brushSize, true));

                // Step 2: Add back goal voxels individually (brush size 1)
                for (int dx = 0; dx < brushSize; dx++)
                    for (int dy = 0; dy < brushSize; dy++)
                        for (int dz = 0; dz < brushSize; dz++)
                            if (goalData.Voxels[sx + dx, sy + dy, sz + dz])
                                ops.Add(new ChiselOperation(blockPos, sx + dx, sy + dy, sz + dz, 1, false));

                // Update working state to match goal
                for (int dx = 0; dx < brushSize; dx++)
                    for (int dy = 0; dy < brushSize; dy++)
                        for (int dz = 0; dz < brushSize; dz++)
                            currentState[sx + dx, sy + dy, sz + dz] = goalData.Voxels[sx + dx, sy + dy, sz + dz];

                remainingSolid -= (volume - goalCount);
                return;
            }

            // For brush size 1: handle individual voxels directly
            if (brushSize == 1)
            {
                if (goalCount == 0 && currentCount > 0)
                {
                    // This voxel should be removed
                    if (remainingSolid <= 1)
                    {
                        // Last voxel — defer
                        deferred.Add(new ChiselOperation(blockPos, sx, sy, sz, 1));
                        return;
                    }

                    ops.Add(new ChiselOperation(blockPos, sx, sy, sz, 1));
                    currentState[sx, sy, sz] = false;
                    remainingSolid--;
                }
                // If goalCount > 0, this voxel should stay — do nothing
            }
            // For larger brushes: if not all voxels need removing, skip and let
            // smaller brushes handle it in the next sweep iteration
        }

        // ====================================================================
        // Main tick handler — batched with adaptive speed
        // ====================================================================

        private void ProcessTick(float dt)
        {
            if (!activeChiseling) return;

            if (!ChiselDetector())
            {
                ChiselReminder();
                return;
            }
            SetChiselMissing(false);

            // Server lag protection (ChiselWiz style).
            // We MUST update lastSentMs inside the branch — otherwise a long
            // idle (player paused, switched tool, walked out of reach, etc.)
            // leaves the timestamp stale and every subsequent tick satisfies
            // (now - lastSentMs) > 500. The conveyor would halve opsPerTick
            // once, return, then halve it again next tick, return again…
            // never reaching the code path that resets the timer, freezing
            // the run silently after any resume. The bug surfaced as "I
            // switched tool / paused and the conveyor never starts again".
            long now = capi.ElapsedMilliseconds;
            if (adaptiveSpeed && !capi.IsSinglePlayer && lastSentMs > 0
                && (now - lastSentMs) > SERVER_LAG_THRESHOLD_MS)
            {
                // Lag detected — reduce speed (only when adaptive is enabled)
                opsPerTick = Math.Max(1, opsPerTick / 2);
                successStreak = 0;
                lastSentMs = now; // <-- break the retrigger loop after idle
                return;
            }

            int processed = 0;

            // Phase 1: Break unwanted blocks (batch)
            while (isBreakingPhase && processed < opsPerTick)
            {
                if (breakIndex >= blocksToBreak.Count)
                {
                    isBreakingPhase = false;
                    break;
                }

                // Skip if block is already air (nothing to break)
                var breakPos = blocksToBreak[breakIndex];
                var breakBlock = capi.World.BlockAccessor.GetBlock(breakPos);
                if (breakBlock == null || breakBlock.BlockId == 0)
                {
                    breakIndex++;
                    continue; // already air, skip without counting as processed
                }

                // Reach guard — server silently drops interactions outside picking range.
                if (!IsBlockInReach(breakPos))
                {
                    SetReachBlocked(true);
                    return;
                }
                SetReachBlocked(false);

                BreakBlock(breakPos);
                breakIndex++;
                processed++;
            }

            // Phase 2: Chisel operations (batch)
            while (!isBreakingPhase && processed < opsPerTick && currentIndex < operationQueue.Count)
            {
                var op = operationQueue[currentIndex];

                // PER-OP reach guard. The check used to live inside the
                // block-switch branch below, which only runs when op.Block
                // changes. A single chisel block can hold hundreds of ops
                // back-to-back, so if the player walked out of range mid-
                // block the conveyor would happily fire every remaining
                // in-block packet — the server silently drops them while
                // currentIndex advances on the client, the chisel item
                // burns durability for nothing, and the HUD never raises
                // the "out of reach" pill. Lifting the check to the top of
                // the loop closes that hole.
                if (!IsBlockInReach(op.Block))
                {
                    SetReachBlocked(true);
                    return;
                }
                SetReachBlocked(false);

                // Block switch — ensure chisel block exists + check state
                if (lastChiseledBlock == null || !lastChiseledBlock.Equals(op.Block))
                {
                    // Check if block exists at all
                    var block = capi.World.BlockAccessor.GetBlock(op.Block);
                    if (block == null || block.BlockId == 0)
                    {
                        var skipBlock = op.Block;
                        while (currentIndex < operationQueue.Count
                            && operationQueue[currentIndex].Block.Equals(skipBlock))
                        {
                            currentIndex++;
                        }
                        continue;
                    }

                    EnsureChiselBlock(op.Block);
                    lastChiseledBlock = op.Block;
                    lastToolMode = -1;

                    // For colored models, add all mapped materials to this new chisel block.
                    // If blocks are missing from inventory, this returns false — we bail
                    // the tick, the player sees a chat request, and we retry next tick.
                    if (!EnsureMaterialsForBlock(op.Block))
                    {
                        // Reset so we retry EnsureChiselBlock + EnsureMaterialsForBlock next tick
                        lastChiseledBlock = null;
                        break;
                    }

                    // Optimize operations for partially chiseled blocks — ONLY for mono-color.
                    // For colored chisel: CheckAndFix only compares voxel presence (bool),
                    // ignoring material colors. If block is fresh (just created, all solid base)
                    // it would report "matches goal" and wipe out our coloring REMOVE+ADD ops.
                    // Skip to preserve the original op queue's coloring pairs.
                    bool blockHasColors = blockPaletteToMatIdx != null
                        && blockPaletteToMatIdx.TryGetValue(op.Block, out var _bm) && _bm.Count > 0;
                    if (!blockHasColors)
                    {
                        CheckAndFixPartialBlock(op.Block);
                    }
                }

                // Re-check bounds (CheckAndFixPartialBlock may have inserted ops)
                if (currentIndex >= operationQueue.Count) break;
                op = operationQueue[currentIndex];

                EnsureToolMode(op.ToolMode, op.Block);
                byte matIdx;
                if (op.IsRemove)
                {
                    matIdx = 1;
                }
                else
                {
                    // ADD op — resolve materialIdx from the chisel block's CURRENT
                    // BlockIds at the time of sending. Pre-computed slot maps are
                    // unreliable: AddMaterial packets can be rejected, the client copy
                    // may be out of sync after a try/catch, and server append order
                    // can drift. By the time we get here all prior AddMaterial packets
                    // have been processed and synced back, so be.BlockIds reflects
                    // the actual server-side MaterialIds layout for this block.
                    matIdx = ResolveAddMatIdx(op);
                }
                SendChiselPacket(op.Block, op.X, op.Y, op.Z, op.IsRemove, matIdx);
                currentIndex++;
                processed++;
            }

            // Check completion
            if (!isBreakingPhase && currentIndex >= operationQueue.Count)
            {
                // HUD hides itself via OnCompleted — no chat noise.
                FinishChiseling();
                return;
            }

            lastSentMs = now;
            ReportProgress();

            // Adaptive speed: increase after sustained success (skipped when user
            // disabled adaptive mode — speed stays locked at InitialOpsPerTick).
            successStreak++;
            if (adaptiveSpeed && successStreak % 20 == 0 && opsPerTick < maxOpsPerTick)
            {
                opsPerTick++;
            }
        }

        /// <summary>
        /// If a block is already partially chiseled, compute the DIFF between
        /// current state and goal, then generate efficient operations:
        /// - Missing voxels (goal=solid, current=empty) → hierarchical ADD (8→4→2→1)
        /// - Extra voxels (goal=empty, current=solid) → hierarchical REMOVE (8→4→2→1)
        /// - Already correct → skip
        /// Replaces the pre-computed operations for this block with an optimal set.
        /// </summary>
        private void CheckAndFixPartialBlock(BlockPos pos)
        {
            var be = capi.World.BlockAccessor.GetBlockEntity(pos);
            if (!(be is BlockEntityMicroBlock microBlock)) return;

            microBlock.ConvertToVoxels(out BoolArray16x16x16 currentVoxels, out _);

            // Count — if full block, original operations are already optimal
            int currentCount = 0;
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        if (currentVoxels[x, y, z]) currentCount++;
            if (currentCount == 4096) return;

            // Get goal for this block
            var goalBlocks = myVox.GetVoxelBlocks();
            if (!goalBlocks.TryGetValue(pos, out var goalData)) return;

            // Build diff maps:
            // needAdd[x,y,z] = goal is solid, current is empty → must add
            // needRemove[x,y,z] = goal is empty, current is solid → must remove
            bool[,,] needAdd = new bool[16, 16, 16];
            bool[,,] needRemove = new bool[16, 16, 16];
            int addCount = 0, removeCount = 0;

            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        bool cur = currentVoxels[x, y, z];
                        bool goal = goalData.Voxels[x, y, z];
                        if (goal && !cur) { needAdd[x, y, z] = true; addCount++; }
                        if (!goal && cur) { needRemove[x, y, z] = true; removeCount++; }
                    }

            if (addCount == 0 && removeCount == 0) return; // already matches goal

            // Generate efficient operations using hierarchical brush sweep
            var newOps = new List<ChiselOperation>();

            // Phase A: ADD missing voxels — hierarchical 8→4→2→1
            if (addCount > 0)
                GenerateHierarchicalOps(pos, needAdd, addCount, false, newOps);

            // Phase B: REMOVE extra voxels — hierarchical 8→4→2→1
            if (removeCount > 0)
                GenerateHierarchicalOps(pos, needRemove, removeCount, true, newOps);

            // VERIFY: simulate operations locally to guarantee correctness
            newOps = VerifyOrFallback(currentVoxels, goalData, newOps, pos);

            // Replace this block's operations in queue
            int idx = currentIndex;
            while (idx < operationQueue.Count && operationQueue[idx].Block.Equals(pos))
                idx++;

            operationQueue.RemoveRange(currentIndex, idx - currentIndex);
            operationQueue.InsertRange(currentIndex, newOps);
        }

        /// <summary>
        /// Simulates operations on a local copy and verifies result matches goal.
        /// If simulation fails, falls back to safe brush-1 operations.
        /// </summary>
        private static List<ChiselOperation> VerifyOrFallback(
            BoolArray16x16x16 currentVoxels, VoxelBlockData goalData,
            List<ChiselOperation> ops, BlockPos pos)
        {
            // Simulate on copy
            bool[,,] simState = new bool[16, 16, 16];
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        simState[x, y, z] = currentVoxels[x, y, z];

            foreach (var op in ops)
            {
                for (int dx = 0; dx < op.BrushSize; dx++)
                    for (int dy = 0; dy < op.BrushSize; dy++)
                        for (int dz = 0; dz < op.BrushSize; dz++)
                        {
                            int vx = op.X + dx, vy = op.Y + dy, vz = op.Z + dz;
                            if (vx < 16 && vy < 16 && vz < 16)
                                simState[vx, vy, vz] = !op.IsRemove; // add=true, remove=false
                        }
            }

            // Compare simulated result with goal
            bool match = true;
            for (int x = 0; x < 16 && match; x++)
                for (int y = 0; y < 16 && match; y++)
                    for (int z = 0; z < 16 && match; z++)
                        if (simState[x, y, z] != goalData.Voxels[x, y, z])
                            match = false;

            if (match) return ops; // Hierarchical ops are correct

            // Real fallback: brush=1 per-voxel. Slower but guarantees every voxel
            // that needs changing actually gets its own op. This is the safety net
            // for rare cases where the hierarchical pass leaves something behind
            // (e.g., edge voxels or partial-block interactions with existing chisel data).
            var fallbackOps = new List<ChiselOperation>();

            // Phase A: ADD missing voxels, one at a time
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        bool cur = currentVoxels[x, y, z];
                        bool goal = goalData.Voxels[x, y, z];
                        if (goal && !cur)
                            fallbackOps.Add(new ChiselOperation(pos, x, y, z, 1, false));
                    }

            // Phase B: REMOVE extra voxels, one at a time
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        bool cur = currentVoxels[x, y, z];
                        bool goal = goalData.Voxels[x, y, z];
                        if (!goal && cur)
                            fallbackOps.Add(new ChiselOperation(pos, x, y, z, 1, true));
                    }

            return fallbackOps;
        }

        /// <summary>
        /// Generates hierarchical brush operations (8→4→2→1) for a set of target voxels.
        /// Works for both ADD and REMOVE — same algorithm, different isRemove flag.
        /// Only uses big brush if ALL voxels in the region are targets.
        /// </summary>
        private static void GenerateHierarchicalOps(BlockPos blockPos, bool[,,] targets,
            int totalTargets, bool isRemove, List<ChiselOperation> ops)
        {
            // Track which targets have been handled
            bool[,,] handled = new bool[16, 16, 16];

            foreach (int brushSize in VoxelConstants.BrushSizes)
            {
                int vol = brushSize * brushSize * brushSize;

                for (int sx = 0; sx < 16; sx += brushSize)
                    for (int sy = 0; sy < 16; sy += brushSize)
                        for (int sz = 0; sz < 16; sz += brushSize)
                        {
                            // Check if ALL voxels in this region are targets.
                            // Brush applies to entire region — any non-target = can't use.
                            bool allTargets = true;
                            for (int dx = 0; dx < brushSize && allTargets; dx++)
                                for (int dy = 0; dy < brushSize && allTargets; dy++)
                                    for (int dz = 0; dz < brushSize && allTargets; dz++)
                                        if (!targets[sx + dx, sy + dy, sz + dz])
                                            allTargets = false;

                            if (!allTargets) continue;

                            // Check at least one unhandled voxel (avoid duplicate ops)
                            bool hasUnhandled = false;
                            for (int dx = 0; dx < brushSize && !hasUnhandled; dx++)
                                for (int dy = 0; dy < brushSize && !hasUnhandled; dy++)
                                    for (int dz = 0; dz < brushSize && !hasUnhandled; dz++)
                                        if (!handled[sx + dx, sy + dy, sz + dz])
                                            hasUnhandled = true;

                            if (!hasUnhandled) continue;

                            ops.Add(new ChiselOperation(blockPos, sx, sy, sz, brushSize, isRemove));
                            for (int dx = 0; dx < brushSize; dx++)
                                for (int dy = 0; dy < brushSize; dy++)
                                    for (int dz = 0; dz < brushSize; dz++)
                                        handled[sx + dx, sy + dy, sz + dz] = true;
                        }
            }

            // Brush 1 fallback: individual voxels not covered by bigger brushes
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        if (targets[x, y, z] && !handled[x, y, z])
                            ops.Add(new ChiselOperation(blockPos, x, y, z, 1, isRemove));
        }

        /// <summary>
        /// Full stop: unregister tick, clean up, fire event.
        /// </summary>
        private void FinishChiseling()
        {
            capi.World.UnregisterGameTickListener(tickerID);
            tickerID = 0;

            // Enter the SETTLE phase (see the settle-phase field comments). We
            // already sent every op; now we wait — sending NOTHING — for the
            // server to finish APPLYING them before judging what's actually
            // wrong, so we don't re-chisel ops that are merely still in the
            // server's backlog.
            settlePolls = 0;
            lastSettleGap = int.MaxValue;
            settleNoDropStreak = 0;
            if (verifyScope == null) verifyScope = new HashSet<BlockPos>(touchedBlocks);

            int delayMs = capi.IsSinglePlayer ? 300 : 1500;
            capi.World.RegisterCallback(_ => SettleTick(), delayMs);
        }

        /// <summary>
        /// Settle poll: count the current gap (cheaply, read-only) and decide
        /// whether the server is still catching up (gap shrinking → keep
        /// waiting) or has plateaued (residual is real → correct it). Sends no
        /// packets, so it never adds load to an already-saturated server.
        /// </summary>
        private void SettleTick()
        {
            if (!activeChiseling) return;
            settlePolls++;

            int gap = BuildCorrectiveOps().Count / 2; // REMOVE+ADD pair per gap
            // pass = 0 signals the HUD "syncing with server" phase (real
            // corrective passes are numbered from 1).
            OnVerificationStatusChanged?.Invoke(0, gap);

            if (gap == 0)
            {
                FinalizeComplete();
                return;
            }

            if (gap < lastSettleGap) settleNoDropStreak = 0;
            else settleNoDropStreak++;
            lastSettleGap = gap;

            // Keep waiting while the server is still making progress; stop once
            // the gap has held steady for a few polls (server done) or we hit
            // the absolute cap.
            if (settleNoDropStreak < SETTLE_PLATEAU_LIMIT && settlePolls < MAX_SETTLE_POLLS)
            {
                int pollMs = capi.IsSinglePlayer ? 700 : 1500;
                capi.World.RegisterCallback(_ => SettleTick(), pollMs);
                return;
            }

            // Server has settled — correct the genuine residual through the
            // existing corrective machinery (bounded by MAX_VERIFY_PASSES and
            // the no-progress early-exit).
            RunVerificationPass();
        }

        /// <summary>Shared completion: tear down run state and notify the HUD.</summary>
        private void FinalizeComplete()
        {
            activeChiseling = false;
            DeleteProgressFile();
            carveMonoMapping = null;
            verificationAttempts = 0;
            lastVerifyGapCount = int.MaxValue;
            verifyScope = null;
            inVerificationPhase = false;
            OnCompleted?.Invoke();
        }

        /// <summary>
        /// Fires once per verification pass. Reports the current diff size
        /// to the HUD via OnVerificationStatusChanged (used to drive a status
        /// pill that tells the player "Checking… N voxels left" so the post-
        /// run pause doesn't look like a hang on big models).
        /// </summary>
        public event Action<int, int> OnVerificationStatusChanged; // (pass, remaining)

        /// <summary>
        /// Reads every model chisel block's current voxel state, compares
        /// against the goal, and either:
        ///   - re-runs the conveyor on the corrective op list (if anything
        ///     mismatches and we still have retries left), OR
        ///   - finalises completion (clean finish, or retries exhausted).
        /// </summary>
        private void RunVerificationPass()
        {
            verificationAttempts++;
            // (C) First pass scans everything we touched; later passes inherit
            // the narrowed scope set at the end of the previous pass.
            if (verifyScope == null)
                verifyScope = new HashSet<BlockPos>(touchedBlocks);

            var corrective = BuildCorrectiveOps();
            int gapCount = corrective.Count / 2; // REMOVE+ADD pair per gap
            OnVerificationStatusChanged?.Invoke(verificationAttempts, gapCount);

            // SAFETY GUARD (relative): a real run never gets the MAJORITY of the
            // model wrong — genuine misses are always a small fraction of placed
            // voxels. So only bail when the diff claims an implausible share is
            // broken, which means the comparison itself is malfunctioning and a
            // corrective pass would just re-flood/hang the server. Unlike the old
            // fixed cap, this does NOT block legitimate large fixes (e.g. a big
            // poster that genuinely lost many voxels).
            int totalGoalVox = 0;
            if (goalBlocksCache != null && verifyScope != null)
                foreach (var pos in verifyScope)
                    if (goalBlocksCache.TryGetValue(pos, out var gd) && gd != null)
                        totalGoalVox += gd.VoxelCount;
            if (totalGoalVox > 0 && gapCount > 500 && gapCount > totalGoalVox * 0.7)
            {
                capi.Logger.Notification(
                    $"[autochisel] verification gap {gapCount} vs {totalGoalVox} goal "
                    + "voxels is implausibly large — comparison unreliable, skipping "
                    + "corrective pass (model left as the main run produced it).");
                FinalizeComplete();
                return;
            }

            // Stop if: clean (nothing left), retries exhausted, OR the last
            // corrective pass made no progress. The no-progress guard is the
            // big one — without it a handful of server-rejected voxels drag the
            // player through all MAX_VERIFY_PASSES, each a delayMs wait + full
            // block rescan, with the diff never shrinking. We always allow the
            // FIRST corrective pass (lastVerifyGapCount starts at MaxValue)
            // because it enables smart-facing, which often fixes what the main
            // run could not.
            bool madeProgress = gapCount < lastVerifyGapCount;
            bool retry = corrective.Count > 0
                && verificationAttempts < MAX_VERIFY_PASSES
                && madeProgress;
            lastVerifyGapCount = gapCount;
            if (!retry)
            {
                FinalizeComplete();
                return;
            }

            // (C) Next pass only needs the blocks that still diverged.
            var nextScope = new HashSet<BlockPos>();
            foreach (var op in corrective) nextScope.Add(op.Block);
            verifyScope = nextScope;

            // Install corrective queue and keep ticking. Same tick rate as a
            // normal run — these are typically a handful of ops so they
            // wrap up in one or two ticks.
            operationQueue = corrective;
            currentIndex = 0;
            breakIndex = 0;
            isBreakingPhase = false;
            lastChiseledBlock = null;
            lastToolMode = -1;
            // Tell SendChiselPacket to use smart-facing for these ADDs.
            // Without this, an ADD whose target's Y-axis neighbour is also
            // empty silently fails — the very reason these voxels needed
            // a corrective pass in the first place.
            inVerificationPhase = true;

            // CRITICAL: blocks whose ExpectedSlotFor reported "material not
            // registered" need EnsureMaterialsForBlock to RUN AGAIN so it
            // can retry the failed AddMaterial. Without dropping these from
            // materialsInitialized the cache short-circuit would skip the
            // retry, and the very reason their voxels stayed as base material
            // in the first place — the missing slot in BlockIds — would
            // persist forever. EnsureMaterialsForBlock is idempotent (its
            // idToSlot scan skips already-registered materials), so removing
            // the cache flag only costs us the materials that genuinely
            // failed; everything else is a no-op.
            foreach (var pos in needsMaterialReinit)
                materialsInitialized.Remove(pos);

            // The corrective ops re-target chisel blocks that should already
            // exist and already have the right materials, so EnsureChiselBlock
            // / EnsureMaterialsForBlock will be no-ops via their caches. We
            // re-build paletteToMatIdx for safety in case a block was lost.
            BuildPaletteToMaterialIdxMap();
            int tickMs = capi.IsSinglePlayer ? 25 : 100;
            tickerID = capi.World.RegisterGameTickListener(ProcessTick, tickMs);
        }

        /// <summary>
        /// Walks every model chisel block, reads the current voxels +
        /// materials via <c>BlockEntityMicroBlock.ConvertToVoxels</c>, and
        /// builds a list of corrective ops to bring each block to the goal
        /// state. Handles both colored and mono-colour, normal and carve
        /// modes:
        ///   - Normal mode: non-model voxels should be empty (REMOVE if
        ///     they aren't), model voxels should be solid with the mapped
        ///     material (ADD or REMOVE+ADD).
        ///   - Carve mode: non-model voxels are intentionally left as the
        ///     existing block's material, so we only check model voxels.
        /// Returns an empty list when nothing needs fixing.
        /// </summary>
        private List<ChiselOperation> BuildCorrectiveOps()
        {
            var ops = new List<ChiselOperation>();
            // Fresh detection each pass — blocks that needed re-init last
            // round may have been fixed by now.
            needsMaterialReinit.Clear();
            var voxelBlocks = myVox?.GetVoxelBlocks();
            if (voxelBlocks == null) return ops;

            byte[][] palette = myVox?.Palette;

            // (C) Only re-read blocks in the current verification scope: the
            // first pass scans every block we TOUCHED (a block we never sent an
            // op to can't have drifted from its goal); each retry narrows to the
            // blocks that still diverged. Replaces the old "ConvertToVoxels over
            // every block in the whole model, on every one of up to 8 passes".
            IEnumerable<BlockPos> scan = verifyScope ?? (IEnumerable<BlockPos>)voxelBlocks.Keys;
            foreach (var pos in scan)
            {
                if (!voxelBlocks.TryGetValue(pos, out var goalData)) continue;
                var be = capi.World.BlockAccessor.GetBlockEntity(pos)
                    as BlockEntityMicroBlock;
                if (be == null) continue;
                AppendDiffOpsForBlock(pos, goalData, be, palette, ops);
            }
            return ops;
        }

        /// <summary>
        /// Per-block diff: emits the minimal set of REMOVE/ADD ops that bring
        /// the existing chisel block at <paramref name="blockPos"/> to the goal
        /// in <paramref name="goalData"/>. Same algorithm is used in two
        /// places:
        ///   - <see cref="BuildCorrectiveOps"/> (verification at the END of a
        ///     run — catches anything the server dropped along the way).
        ///   - <see cref="BuildOperationQueue"/> (variant 3, at the START —
        ///     when the world block is already a chisel BE we diff against
        ///     the goal instead of regenerating the whole block from scratch.
        ///     Re-running an unchanged model on the same world becomes a
        ///     no-op, no chisel-durability is wasted).
        ///
        /// <paramref name="blockPaletteToMatIdx"/> for this block must be
        /// populated before this is called — without it the per-voxel slot
        /// check falls back to "presence only" and we'd skip material
        /// mismatches.
        /// </summary>
        private void AppendDiffOpsForBlock(BlockPos blockPos, VoxelBlockData goalData,
            BlockEntityMicroBlock be, byte[][] palette, List<ChiselOperation> ops)
        {
            BoolArray16x16x16 curVoxels;
            byte[,,] curMatIdx;
            try { be.ConvertToVoxels(out curVoxels, out curMatIdx); }
            catch { return; }
            if (curVoxels == null) return;

            // Per-block slot map (palette index → MaterialIds slot) was
            // built at conveyor start. Without it we can't tell whether
            // the current material at a position is "correct" — fall
            // back to a presence-only diff (treat any solid voxel as OK).
            blockPaletteToMatIdx.TryGetValue(blockPos, out var blockMap);

            // Build the same "dropped palette → nearest registered palette"
            // remap that AppendColoringOps uses, so this pass agrees with
            // main-run op generation on what colour each voxel should be.
            // Without this, voxels whose original palette idx fell outside
            // the chisel-block's top-15 would be flagged as "wrong material"
            // here (their slot is the REMAPPED idx, not the original) and
            // the corrective REMOVE+ADD with the ORIGINAL palette would
            // either re-fail (no registered slot) or overwrite the
            // already-correct voxel with base material.
            HashSet<byte> allowedKeys = null;
            if (blockMap != null && blockMap.Count > 0)
                allowedKeys = new HashSet<byte>(blockMap.Keys);

            int[] blockIds = be.BlockIds;

            // We split the diff into two output streams and emit them in
            // order at the end:
            //   1. pureRemove[x,y,z] — voxels solid in current but EMPTY in
            //      goal. These can be cleared with hierarchical brushes
            //      (8→4→2→1) — same optimisation ComputeBlockOps uses for
            //      fresh blocks. Without this, the diff path would emit one
            //      brush-1 REMOVE per leftover voxel; user reported the
            //      regression on a "redo a half-finished figure" run, where
            //      thousands of brush-1 ops crawled layer-by-layer instead
            //      of clearing chunks at brush 8.
            //   2. perVoxelOps — ADDs (and material-swap REMOVE+ADD pairs).
            //      Each voxel has its own palette index so these can't be
            //      brush-batched; they stay brush-1.
            bool[,,] pureRemove = new bool[16, 16, 16];
            int pureRemoveCount = 0;
            var perVoxelOps = new List<ChiselOperation>();

            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        bool goalSolid = goalData.Voxels[x, y, z];
                        bool curSolid  = curVoxels[x, y, z];

                        if (PreserveSurroundings)
                        {
                            // Carve mode: non-model voxels stay base —
                            // never our concern.
                            if (!goalSolid) continue;
                        }

                        if (goalSolid)
                        {
                            byte goalPalette = goalData.MaterialIndex[x, y, z];

                            // Apply main-run remap: if this palette idx
                            // was dropped from the chisel block's top-15
                            // it never had its own MaterialIds slot —
                            // main run already redirected its voxels to
                            // the nearest registered palette. Verification
                            // must do the same; otherwise it'd re-emit
                            // with the unregistered palette and break the
                            // (already-correct) remapped voxel.
                            // Only a genuinely MAPPED colour that was dropped
                            // from this block's top-15 may be remapped to its
                            // nearest allowed colour. The base sentinel / any
                            // unmapped palette index (e.g. 255) must NOT be
                            // remapped — those voxels are meant to stay the BASE
                            // block. The old code remapped 255 → a real colour,
                            // then flagged every base voxel as "wrong material"
                            // → tens of thousands of false diffs (the whole
                            // base-coloured body of the model) → a re-chisel
                            // that overloaded the server. Gating on "is this
                            // actually a mapped colour?" fixes it.
                            var mapping = ActiveMapping;
                            bool isMappedColor = mapping != null
                                && mapping.TryGet(goalPalette, out _);

                            byte effectivePalette = goalPalette;
                            if (isMappedColor && allowedKeys != null
                                && !allowedKeys.Contains(goalPalette))
                            {
                                effectivePalette = NearestAllowedPaletteIdx(
                                    goalPalette, allowedKeys, palette);
                            }

                            bool registered;
                            byte expectedSlot = ExpectedSlotFor(blockMap, effectivePalette, blockIds, out registered);

                            // CRITICAL: when the goal palette maps to a real
                            // coloured block but that block hasn't actually
                            // landed in BlockIds (server-side AddMaterial
                            // failed or was skipped in the main run), the
                            // old comparison would see actualSlot=0 ==
                            // expectedSlot=0 and skip the voxel — leaving
                            // it as base material forever. We mark such
                            // blocks for material RE-INIT so the next
                            // EnsureMaterialsForBlock call re-tries the
                            // missing add, then emit a corrective REMOVE+ADD
                            // for this voxel; ResolveAddMatIdx at send time
                            // will pick up the now-registered slot.
                            if (!registered)
                            {
                                needsMaterialReinit.Add(blockPos);
                                if (curSolid)
                                {
                                    perVoxelOps.Add(new ChiselOperation(blockPos, x, y, z, 1, isRemove: true,  paletteIdx: 0));
                                    perVoxelOps.Add(new ChiselOperation(blockPos, x, y, z, 1, isRemove: false, paletteIdx: effectivePalette));
                                }
                                else
                                {
                                    perVoxelOps.Add(new ChiselOperation(blockPos, x, y, z, 1, isRemove: false, paletteIdx: effectivePalette));
                                }
                                continue;
                            }

                            byte actualSlot = (curSolid && curMatIdx != null) ? curMatIdx[x, y, z] : (byte)255;

                            // ROBUST material check — compare the actual BLOCK,
                            // not the slot NUMBER. The slot index this pass
                            // re-derives and the slot the run actually used can
                            // legitimately differ, so comparing indices once
                            // flagged the whole model as wrong. But the BLOCK at
                            // a correctly-placed voxel always equals the expected
                            // block regardless of which slot holds it — so this
                            // catches BOTH "still base where a colour was wanted"
                            // AND "painted with the wrong colour" (what the old
                            // exact-slot check caught) with no false positives.
                            // Falls back to presence-only when BlockIds is
                            // unavailable (expectedBlockId == actualBlockId == -1).
                            int expectedBlockId = (blockIds != null && expectedSlot >= 0 && expectedSlot < blockIds.Length)
                                ? blockIds[expectedSlot] : -1;
                            int actualBlockId = (curSolid && blockIds != null && actualSlot >= 0 && actualSlot < blockIds.Length)
                                ? blockIds[actualSlot] : -1;
                            bool materialOK = curSolid && actualBlockId == expectedBlockId;
                            if (materialOK) continue;

                            if (curSolid)
                            {
                                // Still base where a colour is wanted → REMOVE + ADD
                                perVoxelOps.Add(new ChiselOperation(blockPos, x, y, z, 1, isRemove: true,  paletteIdx: 0));
                                perVoxelOps.Add(new ChiselOperation(blockPos, x, y, z, 1, isRemove: false, paletteIdx: effectivePalette));
                            }
                            else
                            {
                                // Just need to add the missing voxel
                                perVoxelOps.Add(new ChiselOperation(blockPos, x, y, z, 1, isRemove: false, paletteIdx: effectivePalette));
                            }
                        }
                        else
                        {
                            // Goal empty + currently solid → pure REMOVE.
                            // Defer to the hierarchical sweep below so it
                            // can collapse contiguous regions into 8/4/2
                            // brushes instead of brush-1 spam.
                            if (curSolid)
                            {
                                pureRemove[x, y, z] = true;
                                pureRemoveCount++;
                            }
                        }
                    }

            // Emit pure removes first with hierarchical brushes (8→4→2→1),
            // then per-voxel adds and swaps. Order matters only loosely —
            // these touch disjoint voxels — but doing big removes first
            // clears the block down to its true shape so subsequent per-
            // voxel ADD ops have the simplest possible neighbourhood for
            // server-side facing checks.
            if (pureRemoveCount > 0)
                GenerateHierarchicalOps(blockPos, pureRemove, pureRemoveCount, isRemove: true, ops);

            ops.AddRange(perVoxelOps);
        }

        /// <summary>
        /// Computes the chisel-block MaterialIds slot that a goal palette
        /// index SHOULD resolve to. The <paramref name="registered"/> out
        /// param distinguishes two cases where the slot comes back as 0:
        ///   - true  (intentional base): the palette has no mapping, or its
        ///           mapped block IS the base block at slot 0
        ///   - false (missing material): the palette IS mapped to a real
        ///           coloured block, but that block isn't yet in BlockIds
        ///           because the main run's AddMaterial failed for it
        ///
        /// BuildCorrectiveOps uses this distinction: missing-material blocks
        /// get queued for re-init AND for re-painting their voxels.
        /// </summary>
        private byte ExpectedSlotFor(Dictionary<byte, byte> blockMap,
            byte goalPalette, int[] blockIds, out bool registered)
        {
            registered = true; // assume OK unless we discover the material is missing
            var mapping = ActiveMapping;
            if (mapping == null) return 0;
            if (!mapping.TryGet(goalPalette, out AssetLocation loc)) return 0;
            var block = capi.World.GetBlock(loc);
            if (block == null || block.Id == 0) return 0;

            // PRIMARY PATH: scan client BlockIds. Mirrors ResolveAddMatIdx's
            // primary path so verification stays consistent with what the
            // ADD packets actually target. Slot 0 is the intentional base
            // slot when the mapped block matches the base, so we treat that
            // as registered=true (no false-positive "missing material").
            if (blockIds != null)
            {
                if (blockIds.Length > 0 && blockIds[0] == block.Id) return 0;
                for (int i = 1; i < blockIds.Length && i < 255; i++)
                    if (blockIds[i] == block.Id) return (byte)i;
            }

            // FALLBACK: per-block map from EnsureMaterialsForBlock. Catches
            // the local-mirror-threw / server-accepted divergence the same
            // way ResolveAddMatIdx does.
            if (blockMap != null && blockMap.TryGetValue(goalPalette, out byte trustedSlot))
                return trustedSlot;

            // Mapped to a non-base block, but that block isn't anywhere we
            // can see — material registration failed in the main run.
            registered = false;
            return 0;
        }

        /// <summary>
        /// Set of chisel block positions where BuildCorrectiveOps detected
        /// a missing colour material in BlockIds. <see cref="RunVerificationPass"/>
        /// removes these from <c>materialsInitialized</c> before re-installing
        /// the corrective queue, so the next <see cref="EnsureMaterialsForBlock"/>
        /// call retries the failed AddMaterial.
        /// </summary>
        private readonly HashSet<BlockPos> needsMaterialReinit = new HashSet<BlockPos>();

        private void ReportProgress()
        {
            float progress = ProgressPercent;
            int pInt = (int)progress;
            if (pInt != lastReportedProgress)
            {
                lastReportedProgress = pInt;
                OnProgressChanged?.Invoke(progress);
            }
            if (CompletedOperations % 100 == 0)
                SaveProgress();
        }

        // ====================================================================
        // Network — matches ChiselWiz packet format
        // ====================================================================

        private void EnsureChiselBlock(BlockPos pos)
        {
            // Cache: skip if already confirmed as chisel block
            if (confirmedChiselBlocks.Contains(pos)) return;

            var blockEntity = capi.World.BlockAccessor.GetBlockEntity(pos);
            if (blockEntity is BlockEntityChisel)
            {
                confirmedChiselBlocks.Add(pos);
                return;
            }

            // Chisel stays in hand — SendHandInteraction with chisel on a chisellable
            // block converts it to a BlockEntityChisel using the block's own material
            // (that becomes MaterialIds[0]). For colored chiseling, the user is
            // expected to place the BASE material block in world at all model
            // positions — those blocks become MaterialIds[0] when converted.
            // Additional colors are added on top via EnsureMaterialsForBlock.
            var block = capi.World.BlockAccessor.GetBlock(pos);
            if (block != null && block.Id != 0)
            {
                var blockSel = new BlockSelection(pos, BlockFacing.NORTH, block);
                (capi.World as ClientMain)?.SendHandInteraction(2, blockSel, null,
                    EnumHandInteract.HeldItemInteract, EnumHandInteractNw.StartHeldItemUse, true,
                    EnumItemUseCancelReason.ReleasedMouse);
            }
            confirmedChiselBlocks.Add(pos);
        }

        private void EnsureToolMode(int toolMode, BlockPos pos)
        {
            // Fast cache check — avoid GetToolMode + BlockSelection allocation
            if (toolMode == lastToolMode) return;

            var slot = capi.World.Player.InventoryManager?.ActiveHotbarSlot;
            if (slot?.Itemstack?.Collectible == null) return;

            var block = capi.World.BlockAccessor.GetBlock(pos);
            var blockSel = new BlockSelection(pos, BlockFacing.NORTH, block);
            SetToolMode(toolMode, blockSel);
            lastToolMode = toolMode;
        }

        /// <summary>
        /// Send chisel packet — matches ChiselWiz SingleChiselOperation format.
        /// materialIdx: 0 = first material (used for add), 1 = default (used for remove).
        /// </summary>
        private void SendChiselPacket(BlockPos pos, int x, int y, int z, bool isRemove, byte materialIdx = 1)
        {
            // CRITICAL: server's ChiselMode.Apply places ADD voxels at
            //     newPos = voxelPos + (ChiselSize × facing.Normali)
            // (verified via IL decompilation). So if we want an ADD at (x, y, z), we must
            // offset the packet's voxelPos in the opposite direction of the chosen facing.
            //
            // For brush=1 (ChiselSize=1) we need the packet's (packetX, packetY, packetZ)
            // + facing.Normali = (x, y, z). For REMOVE ops the facing is ignored —
            // voxelPos is used directly — so we just pass (x, y, z) unchanged.
            int facing;
            int packetX = x, packetY = y, packetZ = z;
            if (isRemove)
            {
                facing = BlockFacing.indexWEST; // ignored by server for REMOVE
            }
            else
            {
                // (A) Primary: derive the facing from the KNOWN goal shape. Its
                // source neighbour is guaranteed solid at send time — the only
                // voxel ever transiently empty is the one we just removed in a
                // recolour pair — so the ADD lands on the first try without
                // depending on the lagging client block-entity cache. This
                // replaces the old fixed UP/DOWN heuristic (whose source could
                // be a carved-away voxel → silent reject → a gap for the
                // verification pass to chase).
                bool picked = TryPickGoalFacing(pos, x, y, z,
                    out facing, out packetX, out packetY, out packetZ);

                // Fallback during verification only: read the live BE state in
                // case the goal-neighbour itself didn't land yet this run.
                if (!picked && inVerificationPhase)
                    picked = TryPickSmartFacing(pos, x, y, z,
                        out facing, out packetX, out packetY, out packetZ);

                // Last resort: the Y heuristic (UP for y>0, DOWN for y==0).
                if (!picked)
                {
                    packetX = x; packetZ = z;
                    if (y > 0) { facing = BlockFacing.indexUP;   packetY = y - 1; }
                    else       { facing = BlockFacing.indexDOWN; packetY = 1;     }
                }
            }

            byte[] data;
            using (var ms = new MemoryStream())
            {
                var writer = new BinaryWriter(ms);
                writer.Write(packetX);
                writer.Write(packetY);
                writer.Write(packetZ);
                writer.Write(isRemove);
                // Server reads facing as Int16 (2 bytes), not Int32 — critical alignment.
                writer.Write((short)facing);
                writer.Write(materialIdx);
                data = ms.ToArray();
            }
            capi.Network.SendBlockEntityPacket(pos, 1010, data);

            // (C) Record that we touched this block so the post-run verification
            // can re-read only the blocks that actually received ops.
            touchedBlocks.Add(pos);
        }

        // Six 6-neighbour source offsets in priority order: Y first (matches the
        // historical default so simple cases keep the same facing), then the
        // horizontal axes. Each row: (sourceDX, sourceDY, sourceDZ, facingIndex);
        // facing points FROM the source voxel TO the target — the server adds at
        // source + facing.Normali.
        private static readonly int[,] FacingCandidates =
        {
            {  0, -1,  0, BlockFacing.indexUP    }, // source below target
            {  0, +1,  0, BlockFacing.indexDOWN  }, // source above target
            { -1,  0,  0, BlockFacing.indexEAST  }, // source to west
            { +1,  0,  0, BlockFacing.indexWEST  }, // source to east
            {  0,  0, -1, BlockFacing.indexSOUTH }, // source to north
            {  0,  0, +1, BlockFacing.indexNORTH }, // source to south
        };

        /// <summary>
        /// (A) Picks an ADD facing whose source neighbour is solid in the GOAL
        /// shape (read from <see cref="goalBlocksCache"/>), considering only
        /// in-block neighbours. Because the goal is known exactly and only the
        /// just-removed voxel of a recolour pair is ever transiently empty, a
        /// goal-solid neighbour is reliably solid when the packet is sent — so
        /// the ADD lands without consulting the lagging client BE cache. Returns
        /// false when no in-block goal-solid neighbour exists (caller falls back
        /// to BE smart facing / the UP-DOWN heuristic).
        /// </summary>
        private bool TryPickGoalFacing(BlockPos pos, int tx, int ty, int tz,
            out int facing, out int packetX, out int packetY, out int packetZ)
        {
            facing = 0; packetX = tx; packetY = ty; packetZ = tz;
            if (goalBlocksCache == null) return false;
            if (!goalBlocksCache.TryGetValue(pos, out var goal) || goal == null) return false;

            for (int i = 0; i < FacingCandidates.GetLength(0); i++)
            {
                int sx = tx + FacingCandidates[i, 0];
                int sy = ty + FacingCandidates[i, 1];
                int sz = tz + FacingCandidates[i, 2];
                if (sx < 0 || sx > 15 || sy < 0 || sy > 15 || sz < 0 || sz > 15) continue;
                if (!goal.Voxels[sx, sy, sz]) continue;

                packetX = sx; packetY = sy; packetZ = sz;
                facing  = FacingCandidates[i, 3];
                return true;
            }
            return false;
        }

        /// <summary>
        /// BE-state fallback used only during verification: picks an ADD facing
        /// whose source voxel is solid in the chisel block's CURRENT voxel state
        /// (reads the live BlockEntity). Used when the goal-based picker fails
        /// because a goal-solid neighbour hasn't actually landed yet this run.
        /// Returns false when all six neighbours are empty.
        /// </summary>
        private bool TryPickSmartFacing(BlockPos pos, int tx, int ty, int tz,
            out int facing, out int packetX, out int packetY, out int packetZ)
        {
            facing = 0; packetX = tx; packetY = ty; packetZ = tz;
            var be = capi.World.BlockAccessor.GetBlockEntity(pos) as BlockEntityMicroBlock;
            if (be == null) return false;
            BoolArray16x16x16 vox;
            try { be.ConvertToVoxels(out vox, out _); }
            catch { return false; }
            if (vox == null) return false;

            for (int i = 0; i < FacingCandidates.GetLength(0); i++)
            {
                int sx = tx + FacingCandidates[i, 0];
                int sy = ty + FacingCandidates[i, 1];
                int sz = tz + FacingCandidates[i, 2];
                if (sx < 0 || sx > 15 || sy < 0 || sy > 15 || sz < 0 || sz > 15) continue;
                if (!vox[sx, sy, sz]) continue;

                packetX = sx;
                packetY = sy;
                packetZ = sz;
                facing  = FacingCandidates[i, 3];
                return true;
            }
            return false;
        }

        private bool BreakBlock(BlockPos pos)
        {
            var block = capi.World.BlockAccessor.GetBlock(pos);
            if (block != null && block.BlockId != 0)
            {
                var bs = new BlockSelection();
                bs.Position = pos;
                bs.Face = BlockFacing.NORTH;
                bs.HitPosition = pos.ToVec3d();
                bs.DidOffset = false;
                bs.SelectionBoxIndex = 0;
                (capi.World as ClientMain)?.SendHandInteraction(2, bs, null,
                    EnumHandInteract.HeldItemAttack, EnumHandInteractNw.CancelHeldItemUse, true,
                    EnumItemUseCancelReason.ReleasedMouse);
            }
            return true;
        }

        private void SetToolMode(int num, BlockSelection blockSel)
        {
            var slot = capi.World.Player.InventoryManager?.ActiveHotbarSlot;
            var obj = slot?.Itemstack?.Collectible;
            if (obj == null) return;

            // VS's ItemChisel.SetToolMode can NRE inside AddMaterial if the target
            // chisel block's MaterialIds aren't populated yet (freshly created BE,
            // data not yet arrived from server, etc.). We MUST NOT let this throw,
            // because it aborts the tick before Packet_ToolMode is sent — meaning
            // the server never gets the brush-size update, all subsequent packets
            // execute with brush=1 (default), and the model comes out as scattered dots.
            try
            {
                obj.SetToolMode(slot, capi.World.Player, blockSel, num);
            }
            catch (Exception ex)
            {
                capi.Logger.VerboseDebug("[AutoChisel] ItemChisel.SetToolMode client-side threw (ignored): " + ex.Message);
            }

            // Always send the server-side packet — this is what actually applies the tool mode.
            var packet = new Packet_Client();
            packet.Id = 27;
            var toolMode = new Packet_ToolMode();
            toolMode.Mode = num;
            toolMode.X = blockSel?.Position?.X ?? 0;
            toolMode.Y = blockSel?.Position?.Y ?? 0;
            toolMode.Z = blockSel?.Position?.Z ?? 0;
            packet.ToolMode = toolMode;
            capi.Network.SendPacketClient(packet);
            slot.MarkDirty();
        }

        private bool ChiselDetector()
        {
            var slot = capi.World.Player.InventoryManager?.ActiveHotbarSlot;
            return slot?.Itemstack?.Collectible is ItemChisel;
        }

        /// <summary>
        /// Checks if the given block is within the player's picking range. The VS server
        /// silently rejects interactions on blocks outside this range, so we have to
        /// pause the conveyor when the player walks away — otherwise client-side ops
        /// keep advancing while nothing is actually applied in the world.
        /// Mirrors VS's own pattern: distance-from-eye + 0.5 tolerance.
        /// </summary>
        private bool IsBlockInReach(BlockPos pos)
        {
            if (pos == null) return false;
            var player = capi?.World?.Player;
            if (player?.Entity == null) return true; // can't check — let it pass

            // Creative mode = no range limit (matches vanilla picking behaviour).
            // Spectator likewise has no reach restrictions.
            var mode = player.WorldData.CurrentGameMode;
            if (mode == EnumGameMode.Creative || mode == EnumGameMode.Spectator) return true;

            var eye = player.Entity.Pos.XYZ.Add(player.Entity.LocalEyePos);
            // Block "centre" — distance is from cube centre, not its (min) corner.
            // Matches how VS itself measures.
            double cx = pos.X + 0.5, cy = pos.Y + 0.5, cz = pos.Z + 0.5;
            double dx = cx - eye.X, dy = cy - eye.Y, dz = cz - eye.Z;
            double distSq = dx * dx + dy * dy + dz * dz;
            float reach = ModSettings.Instance.ReachDistance + REACH_TOLERANCE;
            return distSq <= reach * reach;
        }

        private void SetReachBlocked(bool blocked)
        {
            if (reachBlocked == blocked) return;
            reachBlocked = blocked;
            OnReachStateChanged?.Invoke(blocked);
        }

        private void ChiselReminder()
        {
            // No more chat spam — the HUD shows a single badge while the chisel is
            // missing and clears it as soon as the player picks one up.
            SetChiselMissing(true);
        }

        private void SetChiselMissing(bool missing)
        {
            if (chiselMissing == missing) return;
            chiselMissing = missing;
            OnChiselMissingChanged?.Invoke(missing);
        }

        private void SetMaterialMissing(string displayName)
        {
            if (lastMissingMaterialName == displayName) return;
            lastMissingMaterialName = displayName;
            OnMaterialMissingChanged?.Invoke(displayName);
        }

        /// <summary>Finds a slot (hotbar or backpack) containing the given block; null if none.</summary>
        private ItemSlot FindInventorySlotWithBlock(AssetLocation loc)
        {
            if (loc == null) return null;
            var invMgr = capi.World.Player.InventoryManager;
            if (invMgr == null) return null;

            ItemSlot Scan(IInventory inv)
            {
                if (inv == null) return null;
                foreach (var slot in inv)
                {
                    var st = slot?.Itemstack;
                    if (st?.Block != null && st.Block.Code != null
                        && st.Block.Code.Equals(loc) && st.StackSize > 0)
                        return slot;
                }
                return null;
            }

            return Scan(invMgr.GetOwnInventory(GlobalConstants.hotBarInvClassName))
                ?? Scan(invMgr.GetOwnInventory(GlobalConstants.backpackInvClassName));
        }

        /// <summary>
        /// Finds an empty inventory slot we can briefly use as a "scratch" slot
        /// for creative material insertion. Prefers backpack (less visible to
        /// the player), falls back to a non-chisel hotbar slot.
        /// </summary>
        private (ItemSlot slot, InventoryBase inv, int slotId) FindEmptyInventorySlotForCreative(int chiselSlot)
        {
            var invMgr = capi.World.Player.InventoryManager;
            if (invMgr == null) return (null, null, -1);

            var backpack = invMgr.GetOwnInventory(GlobalConstants.backpackInvClassName) as InventoryBase;
            if (backpack != null)
            {
                for (int i = 0; i < backpack.Count; i++)
                {
                    var s = backpack[i];
                    if (s != null && s.Itemstack == null) return (s, backpack, i);
                }
            }

            var hotbar = invMgr.GetOwnInventory(GlobalConstants.hotBarInvClassName) as InventoryBase;
            if (hotbar != null)
            {
                for (int i = 0; i < hotbar.Count; i++)
                {
                    if (i == chiselSlot) continue;
                    var s = hotbar[i];
                    if (s != null && s.Itemstack == null) return (s, hotbar, i);
                }
            }

            return (null, null, -1);
        }

        /// <summary>Finds the first hotbar slot containing an ItemChisel, or -1.</summary>
        private int FindChiselHotbarSlot()
        {
            var hotbar = capi.World.Player.InventoryManager?
                .GetOwnInventory(GlobalConstants.hotBarInvClassName);
            if (hotbar == null) return -1;
            for (int i = 0; i < hotbar.Count; i++)
            {
                if (hotbar[i]?.Itemstack?.Collectible is ItemChisel) return i;
            }
            return -1;
        }

        /// <summary>Switches the active hotbar slot to one holding the given block. Returns false if not found in hotbar.</summary>
        private bool SwitchHotbarToBlock(AssetLocation loc)
        {
            var invMgr = capi.World.Player.InventoryManager;
            var hotbar = invMgr?.GetOwnInventory(GlobalConstants.hotBarInvClassName);
            if (hotbar == null) return false;
            for (int i = 0; i < hotbar.Count; i++)
            {
                var st = hotbar[i]?.Itemstack;
                if (st?.Block != null && st.Block.Code != null
                    && st.Block.Code.Equals(loc) && st.StackSize > 0)
                {
                    invMgr.ActiveHotbarSlotNumber = i;
                    return true;
                }
            }
            return false;
        }

        private void RequestMaterialInChat(AssetLocation loc)
        {
            // Now wired through OnMaterialMissingChanged → HUD badge instead of chat spam.
            if (loc == null) { SetMaterialMissing(null); return; }
            var block = capi.World.GetBlock(loc);
            string displayName = block?.GetPlacedBlockName(capi.World, null) ?? loc.ToString();
            SetMaterialMissing(displayName);
        }

        // ============================================================================
        // Multi-color: add extra materials to a freshly-created BlockEntityChisel
        // using the standard VS AddMaterial mechanism (pick block to mouse slot,
        // then send Packet_ToolMode with mode=-1 to trigger server-side AddMaterial).
        // Based on the ChiselWiz approach.
        // ============================================================================

        /// <summary>
        /// For a just-placed chisel block at <paramref name="pos"/>, add all mapped palette
        /// materials (other than the base one, which was placed via EnsureChiselBlock).
        /// Returns true if all materials are successfully set up, false if we need to wait
        /// (e.g., block missing from inventory — caller should retry next tick).
        /// </summary>
        private bool EnsureMaterialsForBlock(BlockPos pos)
        {
            if (materialsInitialized.Contains(pos)) return true;

            // No colored materials for this block → nothing to register beyond the base block
            if (!blockPaletteToMatIdx.TryGetValue(pos, out var blockMap) || blockMap.Count == 0)
            {
                materialsInitialized.Add(pos);
                return true;
            }

            var be = capi.World.BlockAccessor.GetBlockEntity(pos) as BlockEntityChisel;
            if (be == null) return false;  // BE not synced yet, retry next tick

            var mouseSlot = capi.World.Player.InventoryManager?.MouseItemSlot;
            if (mouseSlot == null) return false;
            if (mouseSlot.Itemstack != null)
            {
                // The conveyor uses the mouse slot to deliver materials to the
                // AddMaterial server packet. If the player has anything in
                // their cursor (picked up an item while we were paused for
                // reach, opened a chest, etc.) the toolmode-1 mechanism can't
                // run and we'd silently freeze. Surface the situation through
                // the HUD AND try to recover automatically in creative mode
                // (toss the cursor content into the creative black-hole slot).
                bool inCreativeNow = capi.World.Player.WorldData?.CurrentGameMode
                    == EnumGameMode.Creative;
                if (inCreativeNow)
                {
                    var mouseInv = capi.World.Player.InventoryManager
                        .GetOwnInventory(GlobalConstants.mousecursorInvClassName) as InventoryBase;
                    if (mouseInv != null)
                        DiscardMouseSlotViaCreativeBlackHole(mouseInv, mouseSlot);
                    // Next tick we'll come back and find the cursor empty.
                    return false;
                }
                SetMouseBusy(true);
                return false;
            }
            SetMouseBusy(false);

            int chiselSlot = FindChiselHotbarSlot();
            if (chiselSlot < 0)
            {
                // Re-uses the chisel-missing badge — same root cause from the player's
                // POV (no chisel reachable). HUD shows one line, no chat spam.
                SetChiselMissing(true);
                return false;
            }

            // Snapshot existing materials BEFORE adding anything.
            // - For pre-existing blocks (e.g. partial build from a prior run): catches
            //   the actual slot of every already-registered material.
            // - For fresh blocks: only the base block (slot 0) is present.
            var idToSlot = BuildBlockIdToSlotMap(be);

            // Track the next slot the SERVER will assign. AddMaterial server-side always
            // appends, so the next added material lands at MaterialIds.Length.
            // We track this ourselves because we cannot rely on the CLIENT's be.BlockIds:
            // if be.AddMaterial throws (silently caught in SendAddMaterial), the client
            // copy is missing entries while the server has them. Using a counter keeps
            // the slot indices in sync with the server regardless of client-side throws.
            int expectedNextSlot = 0;
            if (be.BlockIds != null)
            {
                for (int i = 0; i < be.BlockIds.Length && i < 255; i++)
                    if (be.BlockIds[i] != 0 && i + 1 > expectedNextSlot)
                        expectedNextSlot = i + 1;
            }

            var actualMap = new Dictionary<byte, byte>(blockMap.Count);
            bool addedAny = false;
            bool isCreative = capi.World.Player.WorldData?.CurrentGameMode == EnumGameMode.Creative;

            var effectiveMapping = ActiveMapping;
            if (effectiveMapping == null)
            {
                materialsInitialized.Add(pos);
                return true;
            }

            foreach (var kvp in blockMap.OrderBy(k => k.Value))
            {
                byte paletteIdx = kvp.Key;
                if (!effectiveMapping.TryGet(paletteIdx, out AssetLocation blockLoc)) continue;
                var block = capi.World.GetBlock(blockLoc);
                if (block == null || block.Id == 0) continue;

                if (idToSlot.TryGetValue(block.Id, out byte existingSlot))
                {
                    // Already registered at a known slot — record it and move on
                    actualMap[paletteIdx] = existingSlot;
                    continue;
                }

                // Creative path — server-side ItemChisel.SetToolMode (toolmode=-1)
                // reads from MouseItemSlot AND in creative mode does NOT consume
                // from mouse. So we must:
                //   1) put 1×block in mouse via Packet_CreateItemstack (creative-only)
                //   2) trigger toolmode -1 → server registers material on the BE
                //   3) drop mouse to ground via Packet_MoveItemstack (Id=8) — same
                //      mechanism as the player's drop key (Q). This is the only
                //      vanilla path that actually nulls MouseItemSlot.Itemstack
                //      server-side; Packet_CreateItemstack with a 0-size stack
                //      leaves a non-null 0×stack in the slot (Empty checks
                //      itemstack==null, not StackSize). The dropped item briefly
                //      spawns as a ground entity and despawns by itself.
                if (isCreative)
                {
                    var mouseInv = capi.World.Player.InventoryManager
                        .GetOwnInventory(GlobalConstants.mousecursorInvClassName) as InventoryBase;
                    if (mouseInv == null || mouseInv.Count == 0)
                    { RequestMaterialInChat(blockLoc); return false; }

                    var mouseCursor = mouseInv[0];

                    // Step 1: place 1×block in mouse, both client- and server-side.
                    var pickStack = new ItemStack(block, 1);
                    mouseCursor.Itemstack = pickStack;
                    mouseCursor.MarkDirty();
                    SendCreativeStack(mouseInv, 0, pickStack, block.Id);

                    // Step 2: chisel must be the active hand (server reads its
                    // tool-modes from the active hotbar slot's collectible).
                    capi.World.Player.InventoryManager.ActiveHotbarSlotNumber = chiselSlot;
                    SendToolModePacket(pos, -1);

                    // Step 3: discard the mouse via the creative inventory's
                    // built-in black-hole slot (index 99999 of the "creative"
                    // inventory). ItemSlotBlackHole.OnItemSlotModified nulls its
                    // own itemstack, so the move zeros both ends server-side
                    // without spawning a ground item or polluting the player's
                    // backpack. This is the same mechanism vanilla uses when the
                    // player drags a stack onto the creative item picker.
                    DiscardMouseSlotViaCreativeBlackHole(mouseInv, mouseCursor);

                    // Mirror AddMaterial on the client BE so subsequent matIdx
                    // lookups and the conveyor's progress tracking stay in sync.
                    int localMatIdx = -1;
                    try { localMatIdx = be.AddMaterial(block, out bool _, false); }
                    catch { }

                    SetMaterialMissing(null);

                    byte slotAssigned = localMatIdx >= 0 ? (byte)localMatIdx : (byte)expectedNextSlot;
                    actualMap[paletteIdx] = slotAssigned;
                    idToSlot[block.Id] = slotAssigned;
                    expectedNextSlot = Math.Max(expectedNextSlot, slotAssigned) + 1;
                    addedAny = true;
                    continue;
                }

                // Survival path — block must be in inventory; pick to mouse,
                // toolmode -1 packet adds it as material on the chisel block.
                var materialSlot = FindInventorySlotWithBlock(blockLoc);
                if (materialSlot == null)
                {
                    RequestMaterialInChat(blockLoc);
                    return false;
                }
                SetMaterialMissing(null);
                if (!SendAddMaterial(pos, materialSlot, chiselSlot))
                    return false;

                byte assignedSlot = (byte)expectedNextSlot;
                actualMap[paletteIdx] = assignedSlot;
                idToSlot[block.Id] = assignedSlot;
                expectedNextSlot++;
                addedAny = true;
            }

            if (addedAny) be.MarkDirty(true);

            // Store the map with actual slot positions so ProcessTick uses the right matIdx
            if (actualMap.Count > 0)
                blockPaletteToMatIdx[pos] = actualMap;

            materialsInitialized.Add(pos);
            return true;
        }

        /// <summary>
        /// Sends a vanilla "creative-pick" packet (Packet_Client Id=10). The server
        /// accepts these only from creative players and writes the stack directly
        /// into the named slot. Pass <paramref name="stack"/>=null to clear the
        /// slot — we send a 0-size stack of <paramref name="placeholderBlockId"/>
        /// (a real block id, e.g. the one we just placed) so the server's
        /// StackConverter.FromPacket and audit log don't NRE.
        /// </summary>
        private void SendCreativeStack(InventoryBase inv, int slotId, ItemStack stack, int placeholderBlockId)
        {
            try
            {
                Packet_ItemStack payload;
                if (stack != null && stack.StackSize > 0)
                {
                    payload = StackConverter.ToPacket(stack);
                }
                else
                {
                    // 0-size stack of a real block — slot becomes Empty server-side
                    // (Empty == StackSize<=0) without crashing the audit-log path.
                    payload = new Packet_ItemStack
                    {
                        ItemClass = (int)EnumItemClass.Block,
                        ItemId = placeholderBlockId > 0 ? placeholderBlockId : 1,
                        StackSize = 0,
                        Attributes = new byte[0]
                    };
                }

                var packet = new Packet_Client
                {
                    Id = 10,
                    CreateItemstack = new Packet_CreateItemstack
                    {
                        Itemstack = payload,
                        TargetInventoryId = inv.InventoryID,
                        TargetSlot = slotId,
                        TargetLastChanged = inv.lastChangedSinceServerStart
                    }
                };
                capi.Network.SendPacketClient(packet);
            }
            catch { /* network not ready, packet shape changed — fail soft */ }
        }

        /// <summary>
        /// Discards whatever is in the mouse slot via the creative inventory's
        /// built-in black-hole slot (slot index 99999 of the "creative" inventory).
        /// Server-side <c>ItemSlotBlackHole.OnItemSlotModified</c> resets its own
        /// <c>itemstack</c> to null, so a Packet_MoveItemstack into that slot
        /// nulls BOTH ends of the move — the mouse becomes truly empty and no
        /// item is spawned in the world or stuffed into the player's backpack.
        /// This is the same mechanism vanilla uses when a stack is dragged onto
        /// the creative item picker. Only valid in creative game mode (the slot
        /// is gated on <c>InventoryPlayerCreative.Accessible</c>).
        /// </summary>
        private void DiscardMouseSlotViaCreativeBlackHole(InventoryBase mouseInv, ItemSlot mouseCursor)
        {
            try
            {
                if (mouseCursor?.Itemstack == null) return;

                int qty = mouseCursor.Itemstack.StackSize;
                var creativeInv = capi.World.Player.InventoryManager
                    .GetOwnInventory(GlobalConstants.creativeInvClassName) as InventoryBase;
                if (creativeInv == null) return;

                // Mirror server-side semantics on the client first so the UI and
                // any subsequent slot reads stop seeing the stack immediately.
                mouseCursor.Itemstack = null;
                mouseCursor.MarkDirty();

                var packet = new Packet_Client
                {
                    Id = 8,
                    MoveItemstack = new Packet_MoveItemstack
                    {
                        Quantity = qty,
                        SourceInventoryId = mouseInv.InventoryID,
                        SourceSlot = 0,
                        SourceLastChanged = mouseInv.lastChangedSinceServerStart,
                        TargetInventoryId = creativeInv.InventoryID,
                        TargetSlot = 99999, // ItemSlotBlackHole — the creative trash slot
                        TargetLastChanged = creativeInv.lastChangedSinceServerStart,
                        TabIndex = 0
                    }
                };
                capi.Network.SendPacketClient(packet);
            }
            catch { /* harmless — failure leaves a stale mouse stack but UI still works */ }
        }

        /// <summary>
        /// Clears the mouse cursor slot both client- and server-side. In creative
        /// the server-side toolmode -1 handler doesn't consume from mouse, so a
        /// stack lingers there until the player clicks somewhere — at which point
        /// it gets dumped into inventory. We pre-empt that by force-clearing it
        /// after each creative material add.
        /// </summary>
        private void ClearMouseSlot(int placeholderBlockId)
        {
            try
            {
                var mouseInv = capi.World.Player.InventoryManager
                    .GetOwnInventory(GlobalConstants.mousecursorInvClassName) as InventoryBase;
                if (mouseInv == null || mouseInv.Count == 0) return;
                if (mouseInv[0] != null)
                {
                    mouseInv[0].Itemstack = null;
                    mouseInv[0].MarkDirty();
                }
                SendCreativeStack(mouseInv, 0, null, placeholderBlockId);
            }
            catch { /* harmless — failure leaves a stale stack but UI still works */ }
        }

        private static Dictionary<int, byte> BuildBlockIdToSlotMap(BlockEntityChisel be)
        {
            var map = new Dictionary<int, byte>();
            if (be?.BlockIds == null) return map;
            for (int i = 0; i < be.BlockIds.Length && i < 255; i++)
                if (be.BlockIds[i] != 0)
                    map[be.BlockIds[i]] = (byte)i;
            return map;
        }

        /// <summary>
        /// Resolves the actual MaterialIds slot for an ADD op's palette color by
        /// reading the chisel block's current state. Returns 0 (base material) if
        /// the color is unmapped, the assigned block isn't registered, or the BE
        /// isn't available.
        /// </summary>
        private byte ResolveAddMatIdx(ChiselOperation op)
        {
            var mapping = ActiveMapping;
            if (mapping == null
                || !mapping.TryGet(op.PaletteIdx, out AssetLocation blockLoc))
                return 0;

            var block = capi.World.GetBlock(blockLoc);
            if (block == null || block.Id == 0) return 0;

            // PRIMARY PATH: scan client BlockIds. This matches what was
            // working before — when the local be.AddMaterial mirror succeeded,
            // the slot is in BlockIds and we read it directly. Picking from
            // blockPaletteToMatIdx first turned out to be RISKY: if the
            // server rejected an AddMaterial (e.g. reach check failed mid-
            // registration, or a material rule changed server-side), the
            // map's predicted slot wouldn't exist server-side, and our ADD
            // packet would target an invalid slot — making MAIN run gaps
            // noticeably worse.
            var be = capi.World.BlockAccessor.GetBlockEntity(op.Block) as BlockEntityChisel;
            if (be?.BlockIds != null)
            {
                for (int i = 0; i < be.BlockIds.Length && i < 255; i++)
                    if (be.BlockIds[i] == block.Id)
                        return (byte)i;
            }

            // FALLBACK: trust the per-block map built by EnsureMaterialsForBlock.
            // Only reached when client BlockIds doesn't contain the material —
            // the specific divergence where local mirror threw (silent catch)
            // but the server-side AddMaterial succeeded. The map's slot was
            // computed from server-side BlockIds.Length AT TIME OF ADD, so
            // it's the best client-side approximation of the server's slot.
            if (blockPaletteToMatIdx.TryGetValue(op.Block, out var blockMap)
                && blockMap.TryGetValue(op.PaletteIdx, out byte trustedSlot))
            {
                return trustedSlot;
            }

            return 0; // not registered anywhere — voxel stays as base
        }

        /// <summary>Quick check — does the chisel block at pos already have this material in its MaterialIds?</summary>
        private bool ChiselBlockHasMaterial(BlockPos pos, AssetLocation blockLoc)
        {
            var be = capi.World.BlockAccessor.GetBlockEntity(pos) as BlockEntityChisel;
            if (be?.BlockIds == null) return false;
            int targetId = capi.World.GetBlock(blockLoc)?.Id ?? 0;
            if (targetId == 0) return false;
            foreach (int id in be.BlockIds) if (id == targetId) return true;
            return false;
        }

        /// <summary>
        /// Full ChiselWiz-style AddMaterial flow:
        /// 1. Validate the block is a legal chisel material
        /// 2. Call BlockEntityChisel.AddMaterial(block, ref isFull, true) LOCALLY (client-side)
        ///    — this updates MaterialIds on the client immediately. Found via reflection:
        ///      `public int AddMaterial(Block addblock, ref bool isFull, bool compareToPickBlock)`.
        /// 3. MarkDirty(true) to rebuild the mesh
        /// 4. Pick up the WHOLE stack into mouse slot (for server-side consumption)
        /// 5. Switch active hotbar to chisel
        /// 6. Send Packet_ToolMode { Mode = -1, pos } — server calls its own AddMaterial
        /// 7. Return remainder from mouse slot back to inventory
        /// </summary>
        private bool SendAddMaterial(BlockPos pos, ItemSlot materialSlot, int chiselSlot)
        {
            var be = capi.World.BlockAccessor.GetBlockEntity(pos) as BlockEntityChisel;
            if (be == null) return false;

            var block = materialSlot.Itemstack?.Block;
            if (block == null || block.Id == 0) return false;
            int qty = materialSlot.Itemstack.StackSize;
            if (qty <= 0) return false;

            // Skip if already in MaterialIds
            if (be.BlockIds != null)
                foreach (int id in be.BlockIds)
                    if (id == block.Id) return true;

            // === Step 1: local client-side AddMaterial (no MarkDirty here — caller batches) ===
            // Use the 3-arg overload with compareToPickBlock=FALSE. The 1-arg and 3-arg-with-true
            // variants access pickblock attributes that can be null on freshly-created chisel
            // blocks (NRE in ArrayExtensions.Contains). We already validated via
            // IsValidChiselingMaterial, so the strict pickblock check is redundant here.
            int newMatIdx = -1;
            try
            {
                newMatIdx = be.AddMaterial(block, out bool _, false);
            }
            catch
            {
                // Even with false, some edge blocks may throw — server-side sync handles it.
            }

            // === Step 2: server-side sync via toolmode=-1 packet ===
            // Use inventory.ActivateSlot(slotId, mouseSlot, ref op) — this simulates the
            // standard player-click on the slot: moves items AND returns the packet needed
            // to sync with the server. (TryPutInto only does client-side move + returns int quantity.)
            var invMgr = capi.World.Player.InventoryManager;
            var mouseSlot = invMgr.MouseItemSlot;
            var sourceInv = materialSlot.Inventory;
            int sourceSlotId = sourceInv.GetSlotId(materialSlot);
            if (sourceSlotId < 0) return false;

            var pickupOp = new ItemStackMoveOperation(capi.World,
                EnumMouseButton.Left, 0, EnumMergePriority.AutoMerge, qty);
            object pickupPkt = sourceInv.ActivateSlot(sourceSlotId, mouseSlot, ref pickupOp);

            if (mouseSlot.Itemstack == null) return false;

            if (pickupPkt is Packet_Client pc1)
                capi.Network.SendPacketClient(pc1);

            invMgr.ActiveHotbarSlotNumber = chiselSlot;
            SendToolModePacket(pos, -1);

            // Return remainder from mouse slot to the source inventory slot
            if (mouseSlot.Itemstack != null)
            {
                var returnOp = new ItemStackMoveOperation(capi.World,
                    EnumMouseButton.Left, 0, EnumMergePriority.AutoMerge,
                    mouseSlot.Itemstack.StackSize);
                // Return via same ActivateSlot mechanic (click on source with mouse full).
                object returnPkt = sourceInv.ActivateSlot(sourceSlotId, mouseSlot, ref returnOp);
                if (returnPkt is Packet_Client pc2)
                    capi.Network.SendPacketClient(pc2);
            }

            return true;
        }

        // Log-only diagnostic — goes to client-main.log, NOT to chat.
        private void Diag(string msg)
        {
            capi.Logger.VerboseDebug("[AutoChisel] " + msg);
        }

        /// <summary>
        /// Sends the raw Packet_ToolMode with the given mode and target position.
        /// mode = -1 is the VS-native trigger to add the mouse-slot block as a new material.
        /// </summary>
        private void SendToolModePacket(BlockPos pos, int mode)
        {
            var packet = new Packet_Client();
            packet.Id = 27;
            var tm = new Packet_ToolMode();
            tm.Mode = mode;
            tm.X = pos.X;
            tm.Y = pos.Y;
            tm.Z = pos.Z;
            packet.ToolMode = tm;
            capi.Network.SendPacketClient(packet);
        }

        // ====================================================================
        // Progress save/load
        // ====================================================================

        private string GetProgressFilePath()
        {
            string basePath = ModPaths.Progress;
            return Path.Combine(basePath, myVox.GetFileName() + "_progress.json");
        }

        private void SaveProgress()
        {
            try
            {
                string path = GetProgressFilePath();
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var progress = new ChiselProgress
                {
                    ModelFileName = myVox.GetFileName(),
                    StartX = myVox.GetBlocksOffset().X,
                    StartY = myVox.GetBlocksOffset().Y,
                    StartZ = myVox.GetBlocksOffset().Z,
                    OffsetVoxX = myVox.GetVoxelsOffset().X,
                    OffsetVoxY = myVox.GetVoxelsOffset().Y,
                    OffsetVoxZ = myVox.GetVoxelsOffset().Z,
                    Alignment = myVox.GetAlignment().ToString(),
                    CurrentIndex = CompletedOperations,
                    TotalOperations = TotalOperations,
                    GeneratorName = myVox.GeneratorName,
                    GeneratorParams = myVox.GeneratorParams,
                    MaterialAssignments = myVox.MaterialMapping != null && !myVox.MaterialMapping.IsEmpty
                        ? new Dictionary<byte, string>(myVox.MaterialMapping.Assignments)
                        : null
                };
                string json = JsonConvert.SerializeObject(progress, Formatting.Indented);
                File.WriteAllText(path, json);
            }
            catch (Exception e)
            {
                capi.Logger.Warning($"[AutoChisel] SaveProgress FAILED: {e.Message}");
            }
        }

        private void DeleteProgressFile()
        {
            try
            {
                var path = GetProgressFilePath();
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// Deletes the progress file for a specific model by name. Public so
        /// HUD Stop callback can clear it even when no live ChiselConveyor
        /// instance exists (e.g. after auto-restore, before user presses Start).
        /// </summary>
        public static void DeleteProgressFile(string modelFileName)
        {
            if (string.IsNullOrEmpty(modelFileName)) return;
            try
            {
                string path = Path.Combine(ModPaths.Progress, modelFileName + "_progress.json");
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// Deletes ALL progress files in the progress folder. Used by Stop
        /// when we don't know (or can't determine) which model's progress
        /// is stale, to prevent zombie "Resume?" prompts.
        /// </summary>
        public static void DeleteAllProgressFiles()
        {
            try
            {
                if (!Directory.Exists(ModPaths.Progress)) return;
                foreach (var f in Directory.GetFiles(ModPaths.Progress, "*_progress.json"))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch (Exception) { }
        }

        public static ChiselProgress LoadProgress(string filename)
        {
            try
            {
                string basePath = ModPaths.Progress;
                string path = Path.Combine(basePath, filename + "_progress.json");
                if (!File.Exists(path)) return null;
                string json = File.ReadAllText(path);
                return JsonConvert.DeserializeObject<ChiselProgress>(json);
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Scans worldedit folder for any *_progress.json file and returns the first one found.
        /// Used for auto-resume when no model is loaded.
        /// </summary>
        public static ChiselProgress FindProgressFile()
        {
            try
            {
                string basePath = ModPaths.Progress;
                GamePaths.EnsurePathExists(basePath);
                if (!Directory.Exists(basePath)) return null;

                foreach (var file in Directory.GetFiles(basePath, "*_progress.json"))
                {
                    string json = File.ReadAllText(file);
                    var progress = JsonConvert.DeserializeObject<ChiselProgress>(json);
                    if (progress != null && !string.IsNullOrEmpty(progress.ModelFileName))
                        return progress;
                }
            }
            catch (Exception) { }
            return null;
        }
    }
}
