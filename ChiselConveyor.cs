using System;
using System.Buffers.Binary;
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
        public byte PaletteIdx; // Canonical palette index for ADD ops (or swap REMOVE target). 0 for pure REMOVE.
        public bool UseBaseMaterial; // Transient support voxels always use slot 0 (the placed base).
        public bool MaterialRemove; // REMOVE is the first half of a material replacement; gate on its ADD target.
        public bool IsSupportCleanup; // REMOVE of a transient support; gate on observed replacement, not send.
        public int TargetX = -1, TargetY = -1, TargetZ = -1; // Replacement cell associated with a support.
        public byte TargetPalette; // Goal colour expected at the support's replacement cell.
        // Exact rebuild plan metadata (reviewed isolated planner). Source coords
        // derive packet facing; critical removes gate on observed occupancy.
        public bool IsRebuild;
        public bool RebuildCriticalRemove;
        public int RebuildExpectedOcc;
        public int[] RebuildExpectedColored;
        public bool RebuildCleanup;
        public int SourceX = -1, SourceY = -1, SourceZ = -1;

        public ChiselOperation(BlockPos block, int x, int y, int z, int brushSize, bool isRemove = true, byte paletteIdx = 0, bool useBaseMaterial = false)
        {
            Block = block;
            X = x; Y = y; Z = z;
            BrushSize = brushSize;
            IsRemove = isRemove;
            PaletteIdx = paletteIdx;
            UseBaseMaterial = useBaseMaterial;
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

        // Optional placement/transform fields. Legacy progress files lack them;
        // defaults preserve the original unrotated, uncentered, normal-mode resume.
        public int RotationX, RotationY, RotationZ;
        public bool CenterInBlockEnvelope;
        public bool? CarveMode;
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

        // v4 material wait / request tracking. Requests are sent at most once
        // per block+material; wait state is bounded and never predicts a slot.
        private const int MAT_WAIT_MISSING = 0, MAT_WAIT_UNAVAILABLE = 1,
            MAT_WAIT_BASE = 2, MAT_WAIT_UNKNOWN = 3, MAT_WAIT_STOCK = 4,
            MAT_WAIT_REBUILD = 5, MAT_WAIT_NO_INVENTORY = 6;
        private const int MAT_WAIT_MAX_ATTEMPTS = 240;
        private const long MAT_WAIT_TIMEOUT_SP_MS = 3000, MAT_WAIT_TIMEOUT_MP_MS = 6000;
        private struct MaterialWait { public long SinceMs; public int Attempts; public int Kind; public int LastTick; }
        private readonly Dictionary<BlockPos, Dictionary<int, MaterialWait>> materialWaits
            = new Dictionary<BlockPos, Dictionary<int, MaterialWait>>();
        private readonly Dictionary<BlockPos, HashSet<int>> materialRequestedIds
            = new Dictionary<BlockPos, HashSet<int>>();
        private readonly HashSet<BlockPos> pendingDiffMaterialBlocks
            = new HashSet<BlockPos>();
        private const int CLEANUP_WAIT_MAX_ATTEMPTS = MAT_WAIT_MAX_ATTEMPTS;
        private sealed class SupportRecord
        {
            public BlockPos Block;
            public int Sx, Sy, Sz, Tx, Ty, Tz;
            public byte TargetPalette;
            public bool CleanupScheduled, CleanupRemoved, TimedOut, VerifyNoted;
            public long CleanupSinceMs;
            public int CleanupAttempts, CleanupLastTick;
        }
        private readonly Dictionary<BlockPos, List<SupportRecord>> temporarySupports
            = new Dictionary<BlockPos, List<SupportRecord>>();
        private sealed class RebuildPlanMeta
        {
            public int BasePeak;
            public Dictionary<byte, int> ColorVolume = new Dictionary<byte, int>();
        }
        private readonly Dictionary<BlockPos, RebuildPlanMeta> rebuildMeta
            = new Dictionary<BlockPos, RebuildPlanMeta>();
        private readonly HashSet<BlockPos> rebuildPreflightPassed = new HashSet<BlockPos>();
        private const int REBUILD_PREFLIGHT_WAIT_KEY = 1000000007;
        private const int REBUILD_CRITICAL_WAIT_KEY = 1000000008;
        private const int REBUILD_CLEANUP_WAIT_KEY = 1000000009;
        private int breakIndex = 0;
        private bool isBreakingPhase = true;

        private long tickerID;
        private bool activeChiseling = false;
        private bool paused;
        private bool settlePending;
        private long settleCallbackGeneration;
        private bool verifyScopeNarrowed;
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

        // v4.1 conservative sync-delay backpressure (also applies when
        // adaptiveSpeed is disabled; never raises the configured ceiling).
        private int rateCeiling = 1;
        private bool backpressureActive;
        private bool pendingBackpressure;
        private long backpressureUntilMs;
        private int cleanSyncTicks;
        private const int RAMP_START_CAP = 4;
        private const int RAMP_CLEAN_TICKS = 20;
        private const int RECOVERY_CLEAN_TICKS = 40;
        private const int BP_HIGH_SP_MS = 250, BP_HIGH_MP_MS = 750;
        private const int BP_LOW_SP_MS = 120, BP_LOW_MP_MS = 400;
        private const long BP_COOLDOWN_SP_MS = 500, BP_COOLDOWN_MP_MS = 1500;
        private const int SYNC_PROBE_TIMEOUT_SP_MS = 1500, SYNC_PROBE_TIMEOUT_MP_MS = 4000;
        private const int SYNC_PROBE_MAX_BLOCKS = 64, SYNC_PROBE_MAX_CELLS = 8192;

        // v4.2 elapsed-time rate controller. Credits accrue from real elapsed
        // milliseconds and stay fractional; the bucket is capped at one nominal
        // tick of work, so a pause/freeze never produces catch-up bursts.
        private double rateCredits;
        private long rateLastMs;
        private bool rateClockInit;
        private int rateLastTarget;
        private double rateLatencyMs;
        private bool rateLatencyInit;
        // Load-pressure estimate for pending-cell and unobservable TTL gates.
        // Preserved across recovery cuts until a fresh post-cut sample updates
        // it, while rateLatencyMs restarts for recovery decisions.
        private double ratePressureLatencyMs;
        private bool ratePressureLatencyInit;
        private long rateLastSampleMs;
        private long rateHighSinceMs;
        private long rateGoodSinceMs;
        private long rateHoldUntilMs;
        private int rateDiagCount;
        private long rateDiagLastMs;
        private int rateWinSent, rateWinSamples, rateWinHigh, rateWinLow;
        private int rateWinTimeouts, rateWaitBudget, rateWaitLoad, rateWaitSilence;
        private int rateWinUnobserved, rateWaitUnobserved;
        private const double RATE_EPS = 1e-9;
        private const int RATE_MAX_PENDING_CELLS = 2048;
        private const int RATE_PRESSURE_PENDING_CELLS = 512;
        // Unobservable sends (rebuild/internal cleanup, corrections, adds without
        // a probeable block entity, and blocks beyond the probe map cap) are
        // bounded separately for a time-based window: no confirmation arrival is
        // required from the server for an operation it may never reflect.
        private const int RATE_MAX_UNOBSERVED_CELLS = RATE_MAX_PENDING_CELLS;
        private const int RATE_DIAG_INTERVAL_MS = 1000, RATE_DIAG_MAX_LINES = 20;
        private const int RATE_RECOVERY_STABLE_SP_MS = 400, RATE_RECOVERY_STABLE_MP_MS = 1200;
        // RFC9002 7.3.2 recovery epoch: after a congestion cut only probes
        // sent in the new epoch may trigger another latency cut.
        private int rateCutEpoch;
        private int rateCutFreshSamples, rateCutStaleSamples;
        private int rateCutFreshHigh, rateCutStaleHigh;
        private int rateCutFreshTimeouts, rateCutStaleTimeouts;
        private struct RateUnobservedSend
        {
            public long SentMs;
            public int Cells;
        }
        private readonly Queue<RateUnobservedSend> rateUnobserved
            = new Queue<RateUnobservedSend>();
        private int rateUnobservedCells;
        private struct SyncProbeCell
        {
            public int ExpectedBlockId; // 0 = expected empty
            public long SentMs;
            public bool HighNoted;
            public int Epoch;
        }
        private sealed class SyncProbeBlock
        {
            public Dictionary<int, SyncProbeCell> Cells = new Dictionary<int, SyncProbeCell>();
        }
        private readonly Dictionary<BlockPos, SyncProbeBlock> syncProbes
            = new Dictionary<BlockPos, SyncProbeBlock>();
        private int syncProbeCells;
        private int diagSyncSamples, diagSyncMaxMs, diagSyncTimeouts, diagBpDown, diagBpUp;
        private int diagGroupedOps, diagGroupFallbacks;
        private bool suppressGroupedSwaps;
        private BlockPos missingWorldBlock;
        private int missingWorldTicks;
        private const int WORLD_BLOCK_RETRY_LIMIT = 40;

        // Unconfirmed dispatch accounting: each destructive REMOVE is bounded
        // by position/capacity until its paired ADD is observed, and each sent
        // ADD reserves its material volume until confirmed or timed out.
        private sealed class DestructiveSwapRecord
        {
            public BlockPos Block;
            public int X, Y, Z, Brush, Volume, TargetBlockId;
            public long SentMs;
            public bool AddSent;
            public long AddSentMs;
            public bool Recheck;
            public long RecheckSinceMs;
        }
        private sealed class AddStockReservation
        {
            public BlockPos Block;
            public int X, Y, Z, Brush, Volume, TargetBlockId;
            public long SentMs;
        }
        private readonly List<DestructiveSwapRecord> pendingDestructiveSwaps
            = new List<DestructiveSwapRecord>();
        private readonly List<AddStockReservation> pendingAddReservations
            = new List<AddStockReservation>();
        private const int MAX_PENDING_SWAPS = 64, MAX_PENDING_SWAP_VOXELS = 512;
        private const int STOCK_WAIT_KEY = -3;
        private const int MAX_NETWORK_TRANSACTION_EVENTS = 3;
        private int tickNetBudget, tickNetInitial;
        private bool servicePriority = true;

        // --- (A) Goal geometry cache ----------------------------------------
        // Captured once per run so the ADD facing picker can read the TARGET
        // shape directly instead of the lagging client block-entity cache. We
        // know the goal exactly, so we can always pick a facing whose source
        // neighbour is solid at send time (only the just-removed voxel is ever
        // transiently empty), making ADDs land on the first try with no
        // lag-sensitive guessing.
        private Dictionary<BlockPos, VoxelBlockData> goalBlocksCache;

        // --- (C) Incremental verification scope -----------------------------
        // Remaining blocks to check. Null means scan every goal block on the
        // first pass; retries narrow to blocks that still diverged or could
        // not be confirmed against the goal.
        private HashSet<BlockPos> verifyScope;
        private readonly HashSet<BlockPos> unconfirmedGoalBlocks = new HashSet<BlockPos>();
        private bool completionConfirmed;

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

            // Never raise configured ceilings; fixed mode caps recovery at
            // its configured initial rate, adaptive at maxOpsPerTick.
            rateCeiling = Math.Max(1, adaptiveSpeed
                ? maxOpsPerTick
                : Math.Min(initial, maxOpsPerTick));
            int start = Math.Min(initial, Math.Min(rateCeiling, RAMP_START_CAP));
            opsPerTick = Math.Max(1, start);
            backpressureActive = false;
            pendingBackpressure = false;
            backpressureUntilMs = 0;
            cleanSyncTicks = 0;
            ClearSyncProbes();
            ResetRateController();
            InvalidateCachedToolMode();
        }

        private void ClearSyncProbes()
        {
            syncProbes.Clear();
            syncProbeCells = 0;
            pendingBackpressure = false;
            cleanSyncTicks = 0;
            rateHighSinceMs = 0;
            rateGoodSinceMs = 0;
            rateHoldUntilMs = 0;
            rateLatencyInit = false;
            rateLatencyMs = 0;
            ratePressureLatencyInit = false;
            ratePressureLatencyMs = 0;
            rateLastSampleMs = 0;
            ResetRateRecoveryEpoch();
        }

        private void ResetRateRecoveryEpoch()
        {
            rateCutEpoch = 0;
            ResetRateCutEvidence();
        }

        private void ResetRateCutEvidence()
        {
            rateCutFreshSamples = rateCutStaleSamples = 0;
            rateCutFreshHigh = rateCutStaleHigh = 0;
            rateCutFreshTimeouts = rateCutStaleTimeouts = 0;
        }

        private void EnterRateRecoveryEpoch()
        {
            rateCutEpoch++;
            ResetRateCutEvidence();
            rateLatencyInit = false;
            rateLatencyMs = 0;
            rateLastSampleMs = 0;
            rateHighSinceMs = 0;
            rateGoodSinceMs = 0;
        }

        private void ResetRateController()
        {
            rateCredits = 0;
            rateLastMs = 0;
            rateClockInit = false;
            rateLastTarget = opsPerTick;
            rateLatencyMs = 0;
            rateLatencyInit = false;
            ratePressureLatencyMs = 0;
            ratePressureLatencyInit = false;
            rateLastSampleMs = 0;
            rateHighSinceMs = 0;
            rateGoodSinceMs = 0;
            rateHoldUntilMs = 0;
            rateDiagCount = 0;
            rateDiagLastMs = 0;
            rateWinSent = rateWinSamples = rateWinHigh = rateWinLow = 0;
            rateWinTimeouts = rateWaitBudget = rateWaitLoad = rateWaitSilence = 0;
            rateWinUnobserved = rateWaitUnobserved = 0;
            rateUnobserved.Clear();
            rateUnobservedCells = 0;
            ResetRateRecoveryEpoch();
        }

        private double RateBucketCapacity() => Math.Max(1.0, opsPerTick);

        private static double CapRateCredits(double credits, double cap)
        {
            double whole = Math.Floor(credits);
            return whole > cap ? cap + (credits - whole) : credits;
        }

        private void SpendRateCredit()
        {
            rateCredits = Math.Max(0.0, rateCredits - 1.0);
            rateWinSent++;
        }

        private bool RateSilenceHoldActive(long now) => now < rateHoldUntilMs;

        private void UpdateRateCredits(long now)
        {
            if (!rateClockInit)
            {
                rateClockInit = true;
                rateLastTarget = opsPerTick;
                rateLastMs = now;
                rateCredits = RateBucketCapacity();
                if (rateDiagLastMs == 0) rateDiagLastMs = now;
                return;
            }
            long elapsed = now >= rateLastMs ? now - rateLastMs : 0;
            if (now < rateLastMs) rateLastMs = now;
            if (opsPerTick != rateLastTarget)
            {
                rateLastTarget = opsPerTick;
                rateCredits = CapRateCredits(rateCredits, RateBucketCapacity());
            }
            double dt = elapsed * opsPerTick / (double)Math.Max(1, TickMs);
            rateCredits = CapRateCredits(rateCredits + dt, RateBucketCapacity());
            rateLastMs = now;
        }

        private bool RatePendingLoadBlocked(long now, int projectedCells)
        {
            if (syncProbeCells + projectedCells > RATE_MAX_PENDING_CELLS) return true;
            bool pressure = RateSilenceHoldActive(now)
                || (ratePressureLatencyInit && ratePressureLatencyMs >= ProbeLowMs)
                || pendingBackpressure;
            return pressure && syncProbeCells + projectedCells > RATE_PRESSURE_PENDING_CELLS;
        }

        private static int RateBrushVolume(ChiselOperation op)
        {
            int brush = Math.Max(1, op.BrushSize);
            return brush * brush * brush;
        }

        private int RateUnobservedTtlMs()
        {
            double ttl = ratePressureLatencyInit
                ? ratePressureLatencyMs + 2.0 * Math.Max(1, TickMs)
                : ProbeHighMs;
            if (ttl < TickMs) ttl = TickMs;
            return (int)Math.Min(ProbeTimeoutMs, Math.Min(int.MaxValue, ttl));
        }

        private void ExpireRateUnobserved(long now)
        {
            long ttl = RateUnobservedTtlMs();
            while (rateUnobserved.Count > 0)
            {
                var head = rateUnobserved.Peek();
                if (now < head.SentMs || now - head.SentMs < ttl) break;
                rateUnobserved.Dequeue();
                rateUnobservedCells = Math.Max(0, rateUnobservedCells - head.Cells);
            }
        }

        private bool RateUnobservedBlocked(long now, int projectedCells)
        {
            ExpireRateUnobserved(now);
            int limit = Math.Max(RATE_MAX_UNOBSERVED_CELLS, projectedCells);
            return rateUnobservedCells + projectedCells > limit;
        }

        private void AddRateUnobserved(long now, int cells)
        {
            if (cells <= 0) return;
            ExpireRateUnobserved(now);
            rateUnobserved.Enqueue(new RateUnobservedSend { SentMs = now, Cells = cells });
            rateUnobservedCells += cells;
            rateWinUnobserved++;
        }

        private double RateRecoveryThresholdMs()
            => ProbeHighMs - Math.Max(1.0, (ProbeHighMs - ProbeLowMs) / 10.0);

        private int RateRecoveryStableMs()
            => capi.IsSinglePlayer ? RATE_RECOVERY_STABLE_SP_MS : RATE_RECOVERY_STABLE_MP_MS;

        private int RateDiagIntervalMs()
            => capi.IsSinglePlayer ? RATE_DIAG_INTERVAL_MS : RATE_DIAG_INTERVAL_MS * 2;

        private void MaybeRateDiag(long now)
        {
            if (rateDiagCount >= RATE_DIAG_MAX_LINES) return;
            if (rateDiagLastMs <= 0)
            {
                rateDiagLastMs = now;
                return;
            }
            long dt = Math.Max(0, now - rateDiagLastMs);
            if (dt < RateDiagIntervalMs()) return;
            rateDiagLastMs = now;
            rateDiagCount++;
            int actual = dt > 0 ? (int)((long)rateWinSent * 1000L / dt) : 0;
            DiagLog("event=rate conn=" + DiagConn()
                + " actual=" + actual + " sent=" + rateWinSent + " winMs=" + dt
                + " rate=" + opsPerTick + " rateCeil=" + rateCeiling
                + " max=" + maxOpsPerTick + " adaptive=" + (adaptiveSpeed ? 1 : 0)
                + " credits=" + rateCredits.ToString("0.00",
                    System.Globalization.CultureInfo.InvariantCulture)
                + " latencyMs=" + (int)Math.Min(int.MaxValue, Math.Max(0, rateLatencyMs))
                + " pressure=" + ((int)(Math.Min(1.0,
                    Math.Max(0.0, (rateLatencyMs - ProbeLowMs)
                        / Math.Max(1.0, ProbeHighMs - ProbeLowMs))) * 100))
                + " obs=" + rateWinSamples + " high=" + rateWinHigh + " low=" + rateWinLow
                + " timeouts=" + rateWinTimeouts
                + " pending=" + syncProbeCells + " unobs=" + rateUnobservedCells
                + " unobsSent=" + rateWinUnobserved + " blocks=" + syncProbes.Count
                + " waitBudget=" + rateWaitBudget + " waitLoad=" + rateWaitLoad
                + " waitUnobs=" + rateWaitUnobserved
                + " waitSilence=" + rateWaitSilence
                + " held=" + (RateSilenceHoldActive(now) ? 1 : 0)
                + " bp=" + (backpressureActive ? 1 : 0));
            rateWinSent = rateWinSamples = rateWinHigh = rateWinLow = rateWinTimeouts = 0;
            rateWinUnobserved = 0;
            rateWaitBudget = rateWaitLoad = rateWaitUnobserved = rateWaitSilence = 0;
        }

        private int ProbeHighMs => capi.IsSinglePlayer ? BP_HIGH_SP_MS : BP_HIGH_MP_MS;
        private int ProbeLowMs => capi.IsSinglePlayer ? BP_LOW_SP_MS : BP_LOW_MP_MS;
        private int ProbeTimeoutMs => capi.IsSinglePlayer ? SYNC_PROBE_TIMEOUT_SP_MS : SYNC_PROBE_TIMEOUT_MP_MS;
        private long BpCooldownMs => capi.IsSinglePlayer ? BP_COOLDOWN_SP_MS : BP_COOLDOWN_MP_MS;

        private void DiagRateEvent(string kind, string trigger, int from, int to, int lagMs)
        {
            DiagLog("event=backpressure kind=" + kind + " trigger=" + trigger
                + " conn=" + DiagConn() + " from=" + from + " to=" + to
                + " lagMs=" + lagMs + " clean=" + cleanSyncTicks
                + " rateCeil=" + rateCeiling + " adaptive=" + (adaptiveSpeed ? 1 : 0)
                + (adaptiveSpeed
                    ? " epoch=" + rateCutEpoch
                        + " fresh=" + rateCutFreshSamples
                        + " stale=" + rateCutStaleSamples
                        + " freshHigh=" + rateCutFreshHigh
                        + " staleHigh=" + rateCutStaleHigh
                        + " freshTo=" + rateCutFreshTimeouts
                        + " staleTo=" + rateCutStaleTimeouts
                    : ""));
        }

        private void TriggerBackpressure(long now, string trigger, int lagMs)
        {
            pendingBackpressure = true;
            cleanSyncTicks = 0;
            rateGoodSinceMs = 0;
            if (now < backpressureUntilMs) return;
            pendingBackpressure = false;
            int from = opsPerTick;
            int to = Math.Max(1, from / 2);
            opsPerTick = to;
            rateLastTarget = opsPerTick;
            rateCredits = CapRateCredits(rateCredits, RateBucketCapacity());
            successStreak = 0;
            backpressureUntilMs = now + BpCooldownMs;
            bool wasActive = backpressureActive;
            backpressureActive = to < rateCeiling;
            if (to != from)
            {
                diagBpDown++;
                diagLagThrottles++;
                DiagRateEvent("down", trigger, from, to, lagMs);
            }
            else if (!wasActive)
            {
                diagBpDown++;
                diagLagThrottles++;
                DiagRateEvent("floor", trigger, from, to, lagMs);
            }
            if (adaptiveSpeed) EnterRateRecoveryEpoch();
        }

        private void RaiseRate(long now, string trigger)
        {
            if (opsPerTick >= rateCeiling) return;
            int from = opsPerTick;
            opsPerTick++;
            rateLastTarget = opsPerTick;
            diagBpUp++;
            bool wasActive = backpressureActive;
            if (wasActive && opsPerTick >= rateCeiling) backpressureActive = false;
            if (wasActive)
                DiagRateEvent(opsPerTick >= rateCeiling ? "ceiling" : "up",
                    trigger, from, opsPerTick, diagSyncMaxMs);
            rateGoodSinceMs = now;
        }

        private bool CanArmSyncProbe(ChiselOperation op, byte slot, out int volume)
        {
            volume = RateBrushVolume(op);
            if (inVerificationPhase || diagCorrectionActive || op.IsSupportCleanup || op.UseBaseMaterial
                || op.RebuildCleanup)
                return false;
            // Planned rebuild removals are intermediate; supports can temporarily
            // refill air cells until cleanup, so only final colour ADDs are probed.
            if (op.IsRebuild && op.IsRemove) return false;
            var be = GetFreshChiselBE(op.Block);
            if (be == null) return false;
            if (!syncProbes.ContainsKey(op.Block) && syncProbes.Count >= SYNC_PROBE_MAX_BLOCKS)
                return false;
            if (!op.IsRemove)
            {
                var ids = be.BlockIds;
                if (slot < 0 || slot >= 255 || ids == null || slot >= ids.Length || ids[slot] <= 0)
                    return false;
            }
            return syncProbeCells + volume <= SYNC_PROBE_MAX_CELLS;
        }

        private bool ArmSyncProbe(ChiselOperation op, byte slot, long now)
        {
            if (inVerificationPhase || diagCorrectionActive || op.IsSupportCleanup || op.UseBaseMaterial
                || op.RebuildCleanup)
                return false;
            // Planned rebuild removals are intermediate; supports can temporarily
            // refill air cells until cleanup, so only final colour ADDs are probed.
            if (op.IsRebuild && op.IsRemove) return false;
            var be = GetFreshChiselBE(op.Block);
            if (be == null) return false;
            if (!syncProbes.TryGetValue(op.Block, out var probe))
            {
                if (syncProbes.Count >= SYNC_PROBE_MAX_BLOCKS) return false;
                probe = new SyncProbeBlock();
                syncProbes[op.Block] = probe;
            }
            int expected;
            if (op.IsRemove) expected = 0;
            else
            {
                var ids = be.BlockIds;
                if (slot < 0 || slot >= 255 || ids == null || slot >= ids.Length || ids[slot] <= 0)
                    return false;
                expected = ids[slot];
            }
            int brush = Math.Max(1, op.BrushSize);
            int volume = brush * brush * brush;
            if (syncProbeCells + volume > SYNC_PROBE_MAX_CELLS) return false;
            for (int dx = 0; dx < brush; dx++)
                for (int dy = 0; dy < brush; dy++)
                    for (int dz = 0; dz < brush; dz++)
                    {
                        int key = ((op.X + dx) << 8) | ((op.Y + dy) << 4) | (op.Z + dz);
                        if (probe.Cells.TryGetValue(key, out var old))
                        {
                            // Coalesce REMOVE then ADD (or any later op) on the
                            // same cell: keep the earliest send time, latest target.
                            probe.Cells[key] = new SyncProbeCell
                            {
                                ExpectedBlockId = expected,
                                SentMs = old.SentMs,
                                HighNoted = old.HighNoted,
                                Epoch = old.Epoch
                            };
                        }
                        else
                        {
                            probe.Cells[key] = new SyncProbeCell
                            {
                                ExpectedBlockId = expected,
                                SentMs = now,
                                HighNoted = false,
                                Epoch = rateCutEpoch
                            };
                            syncProbeCells++;
                        }
                    }
            return true;
        }

        private void ObserveSyncProbes(long now)
        {
            int observeEpoch = rateCutEpoch;
            if (pendingBackpressure && now >= backpressureUntilMs)
                TriggerBackpressure(now, "syncLatencyPending", diagSyncMaxMs);

            bool overdueLow = false;
            int sampleCount = 0, freshSamples = 0, staleSamples = 0;
            int freshHigh = 0, staleHigh = 0;
            int timeoutCount = 0, freshTimeouts = 0, staleTimeouts = 0;
            long maxDelay = 0, freshMaxDelay = 0, staleMaxDelay = 0;
            var doneBlocks = new List<BlockPos>();
            foreach (var kv in syncProbes)
            {
                var pos = kv.Key;
                var probe = kv.Value;
                if (probe.Cells.Count == 0) { doneBlocks.Add(pos); continue; }
                BlockEntityMicroBlock be = null;
                BoolArray16x16x16 vox = null;
                byte[,,] mats = null;
                bool available = false;
                try
                {
                    be = capi.World.BlockAccessor.GetBlockEntity(pos) as BlockEntityMicroBlock;
                    if (be != null)
                    {
                        be.ConvertToVoxels(out vox, out mats);
                        available = vox != null;
                    }
                }
                catch { available = false; }

                var keys = new List<int>(probe.Cells.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    int key = keys[i];
                    var cell = probe.Cells[key];
                    int x = (key >> 8) & 15, y = (key >> 4) & 15, z = key & 15;
                    long age = Math.Max(0, now - cell.SentMs);
                    bool fresh = !adaptiveSpeed || cell.Epoch == rateCutEpoch;
                    bool matched = false;
                    if (available)
                    {
                        if (cell.ExpectedBlockId == 0)
                            matched = !vox[x, y, z];
                        else if (vox[x, y, z] && mats != null && be.BlockIds != null)
                        {
                            int m = mats[x, y, z];
                            if (m >= 0 && m < be.BlockIds.Length && be.BlockIds[m] == cell.ExpectedBlockId)
                                matched = true;
                        }
                    }
                    if (matched)
                    {
                        sampleCount++;
                        if (age > maxDelay) maxDelay = age;
                        if (fresh)
                        {
                            freshSamples++;
                            if (age > freshMaxDelay) freshMaxDelay = age;
                            if (age >= ProbeHighMs) freshHigh++;
                        }
                        else
                        {
                            staleSamples++;
                            if (age > staleMaxDelay) staleMaxDelay = age;
                            if (age >= ProbeHighMs) staleHigh++;
                        }
                        probe.Cells.Remove(key);
                        if (syncProbeCells > 0) syncProbeCells--;
                        continue;
                    }
                    if (!cell.HighNoted && age >= ProbeHighMs)
                    {
                        cell.HighNoted = true;
                        probe.Cells[key] = cell;
                    }
                    if (age >= ProbeLowMs) overdueLow = true;
                    if (age >= ProbeTimeoutMs)
                    {
                        // Not observed within the bound (e.g., server refusal or
                        // lost packet): drop it without a clean-latency sample.
                        probe.Cells.Remove(key);
                        if (syncProbeCells > 0) syncProbeCells--;
                        timeoutCount++;
                        if (fresh) freshTimeouts++; else staleTimeouts++;
                    }
                }
                if (probe.Cells.Count == 0) doneBlocks.Add(pos);
            }
            for (int i = 0; i < doneBlocks.Count; i++) syncProbes.Remove(doneBlocks[i]);

            if (timeoutCount > 0)
            {
                diagSyncTimeouts += timeoutCount;
                rateWinTimeouts += timeoutCount;
                rateHoldUntilMs = Math.Max(rateHoldUntilMs, now + ProbeHighMs);
                rateGoodSinceMs = 0;
                rateHighSinceMs = 0;
                if (adaptiveSpeed)
                {
                    rateCutFreshTimeouts += freshTimeouts;
                    rateCutStaleTimeouts += staleTimeouts;
                }
                TriggerBackpressure(now, "syncTimeout", ProbeTimeoutMs);
            }

            if (sampleCount > 0)
            {
                diagSyncSamples += sampleCount;
                if (maxDelay > diagSyncMaxMs) diagSyncMaxMs = (int)Math.Min(int.MaxValue, maxDelay);
                rateWinSamples += sampleCount;
                bool cutBeforeSamples = adaptiveSpeed && rateCutEpoch != observeEpoch;
                if (adaptiveSpeed)
                {
                    if (cutBeforeSamples)
                    {
                        // These samples were sent before the cut just applied;
                        // in the new recovery epoch they are stale evidence.
                        rateCutStaleSamples += sampleCount;
                        rateCutStaleHigh += freshHigh + staleHigh;
                    }
                    else
                    {
                        rateCutFreshSamples += freshSamples;
                        rateCutStaleSamples += staleSamples;
                        rateCutFreshHigh += freshHigh;
                        rateCutStaleHigh += staleHigh;
                    }
                }
                bool hasFreshDecision = !adaptiveSpeed || (!cutBeforeSamples && freshSamples > 0);
                if (hasFreshDecision)
                {
                    long delayForRate = adaptiveSpeed ? freshMaxDelay : maxDelay;
                    if (delayForRate >= ProbeHighMs) rateWinHigh++;
                    else if (delayForRate > ProbeLowMs) rateWinLow++;

                    long gap = rateLastSampleMs > 0 ? Math.Max(0, now - rateLastSampleMs)
                        : Math.Max(1, TickMs);
                    if (!rateLatencyInit)
                    {
                        rateLatencyInit = true;
                        rateLatencyMs = delayForRate;
                        ratePressureLatencyInit = true;
                        ratePressureLatencyMs = delayForRate;
                    }
                    else
                    {
                        double tau = Math.Max(1.0, ProbeHighMs);
                        double alpha = gap > 0 ? 1.0 - Math.Exp(-gap / tau) : 0.5;
                        if (alpha < 0.05) alpha = 0.05;
                        if (alpha > 0.95) alpha = 0.95;
                        rateLatencyMs += alpha * (delayForRate - rateLatencyMs);
                        if (!ratePressureLatencyInit)
                        {
                            ratePressureLatencyInit = true;
                            ratePressureLatencyMs = delayForRate;
                        }
                        else
                        {
                            ratePressureLatencyMs += alpha * (delayForRate - ratePressureLatencyMs);
                        }
                    }
                    rateLastSampleMs = now;

                    bool downedThisTick = timeoutCount > 0;
                    if (!downedThisTick)
                    {
                        if (rateLatencyMs >= ProbeHighMs)
                        {
                            rateGoodSinceMs = 0;
                            if (backpressureActive && now < backpressureUntilMs)
                            {
                                // Sustained high latency during cooldown keeps one
                                // bounded follow-up reduction pending; cooldown still
                                // spaces the reductions in wall time.
                                pendingBackpressure = true;
                                rateHighSinceMs = 0;
                            }
                            else
                            {
                                if (rateHighSinceMs <= 0) rateHighSinceMs = now;
                                if (now - rateHighSinceMs >= ProbeHighMs)
                                {
                                    rateHighSinceMs = 0;
                                    TriggerBackpressure(now, "syncLatency",
                                        (int)Math.Min(int.MaxValue, delayForRate));
                                    downedThisTick = true;
                                }
                            }
                        }
                        else
                        {
                            rateHighSinceMs = 0;
                        }
                    }

                    if (downedThisTick)
                    {
                        rateGoodSinceMs = 0;
                    }
                    else if (rateLatencyMs <= RateRecoveryThresholdMs() && timeoutCount == 0)
                    {
                        if (rateGoodSinceMs <= 0) rateGoodSinceMs = now;
                        if (now - rateGoodSinceMs >= RateRecoveryStableMs())
                            RaiseRate(now, backpressureActive ? "cleanSyncRamp" : "adaptiveRamp");
                    }
                    else
                    {
                        rateGoodSinceMs = 0;
                    }
                }
            }

            if (overdueLow || (sampleCount > 0 && maxDelay > ProbeLowMs))
                cleanSyncTicks = 0;
            else if (sampleCount > 0)
                cleanSyncTicks++;
        }

        private static bool IsValidCell(int x, int y, int z)
            => x >= 0 && x < 16 && y >= 0 && y < 16 && z >= 0 && z < 16;

        private int ResolveTargetBlockId(BlockPos block, byte slot, ChiselOperation op)
        {
            var be = GetFreshChiselBE(block);
            var ids = be?.BlockIds;
            if (ids != null && slot < ids.Length && ids[slot] != 0) return ids[slot];
            if (TryResolvePaletteTarget(op.PaletteIdx, out int id,
                    out bool mapped, out bool unavailable) && !unavailable && id != 0)
                return id;
            return 0;
        }

        private int ReservedStockVolume(BlockPos block, int targetBlockId)
        {
            if (targetBlockId <= 0) return 0;
            int reserved = 0;
            for (int i = 0; i < pendingDestructiveSwaps.Count; i++)
            {
                var p = pendingDestructiveSwaps[i];
                if (p.AddSent && p.TargetBlockId == targetBlockId && p.Block.Equals(block))
                    reserved += p.Volume;
            }
            for (int i = 0; i < pendingAddReservations.Count; i++)
            {
                var r = pendingAddReservations[i];
                if (r.TargetBlockId == targetBlockId && r.Block.Equals(block))
                    reserved += r.Volume;
            }
            return reserved;
        }

        private bool TryEvaluateSwapStock(ChiselOperation op, byte slot, out bool fits)
        {
            fits = false;
            var be = GetFreshChiselBE(op.Block);
            if (be == null || slot >= 255) return false;
            var avail = be.AvailMaterialQuantities;
            var ids = be.BlockIds;
            if (avail == null || ids == null || slot >= avail.Length
                || slot >= ids.Length || ids[slot] == 0)
                return false;
            int brush = Math.Max(1, op.BrushSize);
            int volume = brush * brush * brush;
            BoolArray16x16x16 vox;
            byte[,,] mats;
            try { be.ConvertToVoxels(out vox, out mats); }
            catch { return false; }
            if (vox == null || mats == null) return false;
            int existing = 0;
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        if (!vox[x, y, z] || mats[x, y, z] != slot) continue;
                        // The paired REMOVE clears this cube before its ADD.
                        if (x >= op.X && x < op.X + brush
                            && y >= op.Y && y < op.Y + brush
                            && z >= op.Z && z < op.Z + brush)
                            continue;
                        existing++;
                    }
            int reserved = ReservedStockVolume(op.Block, ids[slot]);
            fits = existing + volume + reserved <= avail[slot];
            return true;
        }

        private bool GroupedSwapStockOk(ChiselOperation op, byte slot)
            => TryEvaluateSwapStock(op, slot, out bool fits) && fits;

        private bool SnapshotCubeMatches(BlockPos pos, int x0, int y0, int z0,
            int brush, int targetBlockId)
        {
            if (targetBlockId <= 0) return false;
            var be = GetFreshChiselBE(pos);
            if (be?.BlockIds == null) return false;
            BoolArray16x16x16 vox;
            byte[,,] mats;
            try { be.ConvertToVoxels(out vox, out mats); }
            catch { return false; }
            if (vox == null || mats == null) return false;
            for (int x = x0; x < x0 + brush; x++)
                for (int y = y0; y < y0 + brush; y++)
                    for (int z = z0; z < z0 + brush; z++)
                    {
                        if (!IsValidCell(x, y, z) || !vox[x, y, z]) return false;
                        int m = mats[x, y, z];
                        if (m < 0 || m >= be.BlockIds.Length || be.BlockIds[m] != targetBlockId)
                            return false;
                    }
            return true;
        }

        private void AddPendingDestructiveSwap(ChiselOperation op, int targetBlockId, long now)
        {
            int brush = Math.Max(1, op.BrushSize);
            pendingDestructiveSwaps.Add(new DestructiveSwapRecord
            {
                Block = new BlockPos(op.Block.X, op.Block.Y, op.Block.Z),
                X = op.X, Y = op.Y, Z = op.Z, Brush = brush,
                Volume = brush * brush * brush, TargetBlockId = targetBlockId,
                SentMs = now
            });
        }

        private bool MarkDestructiveAddSent(ChiselOperation op, long now)
        {
            for (int i = 0; i < pendingDestructiveSwaps.Count; i++)
            {
                var p = pendingDestructiveSwaps[i];
                if (p.AddSent || !p.Block.Equals(op.Block) || p.X != op.X || p.Y != op.Y
                    || p.Z != op.Z || p.Brush != Math.Max(1, op.BrushSize)) continue;
                p.AddSent = true;
                p.AddSentMs = now;
                return true;
            }
            return false;
        }

        private void AddPendingAddReservation(ChiselOperation op, int targetBlockId, long now)
        {
            if (targetBlockId <= 0) return;
            int brush = Math.Max(1, op.BrushSize);
            pendingAddReservations.Add(new AddStockReservation
            {
                Block = new BlockPos(op.Block.X, op.Block.Y, op.Block.Z),
                X = op.X, Y = op.Y, Z = op.Z, Brush = brush,
                Volume = brush * brush * brush, TargetBlockId = targetBlockId, SentMs = now
            });
        }

        private bool CanDispatchDestructiveSwap(ChiselOperation op)
        {
            int brush = Math.Max(1, op.BrushSize);
            int volume = brush * brush * brush;
            int totalVolume = volume;
            for (int i = 0; i < pendingDestructiveSwaps.Count; i++)
            {
                var p = pendingDestructiveSwaps[i];
                if (p.Recheck) return false; // stop new destructive work while rechecking
                if (p.Block.Equals(op.Block)
                    && op.X < p.X + p.Brush && p.X < op.X + brush
                    && op.Y < p.Y + p.Brush && p.Y < op.Y + brush
                    && op.Z < p.Z + p.Brush && p.Z < op.Z + brush)
                    return false;
                totalVolume += p.Volume;
            }
            if (pendingDestructiveSwaps.Count >= MAX_PENDING_SWAPS) return false;
            if (totalVolume > MAX_PENDING_SWAP_VOXELS) return false;
            return true;
        }

        private bool ReconcileDispatchAccounting(long now)
        {
            for (int i = pendingDestructiveSwaps.Count - 1; i >= 0; i--)
            {
                var p = pendingDestructiveSwaps[i];
                if (SnapshotCubeMatches(p.Block, p.X, p.Y, p.Z, p.Brush, p.TargetBlockId))
                {
                    if (p.Recheck) diagDestructiveLate++;
                    pendingDestructiveSwaps.RemoveAt(i);
                    continue;
                }
                if (!p.AddSent) continue;
                long age = now >= p.AddSentMs ? now - p.AddSentMs : 0;
                if (age < ProbeTimeoutMs) continue;
                if (!p.Recheck)
                {
                    p.Recheck = true;
                    p.RecheckSinceMs = now;
                    diagDestructiveRecheck++;
                    continue;
                }
                long recheckAge = now >= p.RecheckSinceMs ? now - p.RecheckSinceMs : 0;
                if (recheckAge >= ProbeTimeoutMs)
                {
                    diagDestructiveAbort++;
                    diagAbortReason = "destructiveSwapUnconfirmed";
                    AbortIncomplete(p.Block);
                    return false;
                }
            }
            for (int i = pendingAddReservations.Count - 1; i >= 0; i--)
            {
                var r = pendingAddReservations[i];
                if (SnapshotCubeMatches(r.Block, r.X, r.Y, r.Z, r.Brush, r.TargetBlockId))
                {
                    pendingAddReservations.RemoveAt(i);
                    continue;
                }
                long age = now >= r.SentMs ? now - r.SentMs : 0;
                if (age >= ProbeTimeoutMs) pendingAddReservations.RemoveAt(i);
            }
            return true;
        }

        private bool CanStartNetworkTransaction()
            => tickNetInitial <= 0 || tickNetBudget > 0;

        // Material sync is atomic (pickup + tool mode + return); only begin it
        // when the whole transaction fits the shared tick budget, or on an
        // otherwise empty tick where the transaction may spend past a smaller
        // nominal budget.
        private bool CanStartMaterialTransaction()
            => tickNetInitial <= 0
                || tickNetBudget >= MAX_NETWORK_TRANSACTION_EVENTS
                || tickNetBudget == tickNetInitial;

        // SendHandInteraction is an ordinary client hand packet. Count it in
        // the shared tick budget and let callers defer without marking state.
        private bool SendHandInteractionCounted(BlockSelection blockSel,
            EnumHandInteract interact, EnumHandInteractNw nw)
        {
            if (!CanStartNetworkTransaction()) return false;
            var network = capi.Network;
            if (network == null) return false;
            network.SendHandInteraction(2, blockSel, null, interact, (int)nw, true,
                EnumItemUseCancelReason.ReleasedMouse);
            tickNetBudget--;
            return true;
        }

        private void SendClientPacketCounted(Packet_Client packet)
        {
            capi.Network.SendPacketClient(packet);
            tickNetBudget--;
        }

        private void SendBlockEntityPacketCounted(BlockPos pos, int packetId, byte[] data)
        {
            capi.Network.SendBlockEntityPacket(pos, packetId, data);
            tickNetBudget--;
        }

        private void InvalidateCachedToolMode()
        {
            lastToolMode = -1;
            lastToolModeStack = null;
        }

        private static bool IsMatchingGroupedAdd(ChiselOperation add, ChiselOperation rem)
            => !add.IsRemove && add.Block.Equals(rem.Block)
                && add.X == rem.X && add.Y == rem.Y && add.Z == rem.Z
                && add.BrushSize == rem.BrushSize && add.PaletteIdx == rem.PaletteIdx;

        private void DowngradeGroupedSwap(ChiselOperation op)
        {
            int cur = currentIndex;
            if (operationQueue == null || cur < 0 || cur >= operationQueue.Count) return;
            int removeCount = 1;
            if (cur + 1 < operationQueue.Count
                && IsMatchingGroupedAdd(operationQueue[cur + 1], op))
                removeCount = 2;
            var repl = new List<ChiselOperation>();
            int brush = op.BrushSize;
            for (int dx = 0; dx < brush; dx++)
                for (int dy = 0; dy < brush; dy++)
                    for (int dz = 0; dz < brush; dz++)
                    {
                        var rem = new ChiselOperation(op.Block, op.X + dx, op.Y + dy,
                            op.Z + dz, 1, true, op.PaletteIdx);
                        rem.MaterialRemove = true;
                        repl.Add(rem);
                        repl.Add(new ChiselOperation(op.Block, op.X + dx, op.Y + dy,
                            op.Z + dz, 1, false, op.PaletteIdx));
                    }
            operationQueue.RemoveRange(cur, removeCount);
            operationQueue.InsertRange(cur, repl);
            diagGroupFallbacks++;
            if (diagGroupFallbacks <= 4)
                DiagLog("event=groupFallback reason=stock conn=" + DiagConn()
                    + " count=" + diagGroupFallbacks);
        }

        private void DiagLogMissingWorldBlock(ChiselOperation op)
        {
            Dictionary<BlockPos, VoxelBlockData> blocks = goalBlocksCache;
            if (blocks == null || blocks.Count == 0)
            {
                try { blocks = myVox?.GetVoxelBlocks(); } catch { blocks = null; }
            }
            int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
            if (blocks != null)
                foreach (var kv in blocks)
                {
                    if (kv.Key.X < minX) minX = kv.Key.X;
                    if (kv.Key.Y < minY) minY = kv.Key.Y;
                    if (kv.Key.Z < minZ) minZ = kv.Key.Z;
                }
            BlockPos miss = op.Block;
            if (blocks != null && blocks.Count > 0)
            {
                foreach (var key in blocks.Keys.OrderBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.Z))
                {
                    var b = capi.World.BlockAccessor.GetBlock(key);
                    if (b == null || b.BlockId == 0) { miss = key; break; }
                }
            }
            if (minX == int.MaxValue) { minX = miss.X; minY = miss.Y; minZ = miss.Z; }
            int vx = 0, vy = 0, vz = 0;
            if (miss.Equals(op.Block)) { vx = op.X; vy = op.Y; vz = op.Z; }
            else if (blocks != null && blocks.TryGetValue(miss, out var gd) && gd != null)
            {
                bool found = false;
                for (int x = 0; x < 16 && !found; x++)
                    for (int y = 0; y < 16 && !found; y++)
                        for (int z = 0; z < 16; z++)
                            if (gd.Voxels[x, y, z]) { vx = x; vy = y; vz = z; found = true; break; }
            }
            int rdx = miss.X - minX, rdy = miss.Y - minY, rdz = miss.Z - minZ;
            int rvx = rdx * 16 + vx, rvy = rdy * 16 + vy, rvz = rdz * 16 + vz;
            DiagLog("event=worldBlockMissing relVoxel=" + rvx + "," + rvy + "," + rvz
                + " relBlock=" + rdx + "," + rdy + "," + rdz
                + " attempts=" + missingWorldTicks + " conn=" + DiagConn());
        }

        // Caches
        private HashSet<BlockPos> confirmedChiselBlocks = new HashSet<BlockPos>();
        private sealed class PendingChiselConversion
        {
            public long LastSentMs;
            public int Attempts;
            public int OriginalBlockId;
            public bool SawBlockChisel;
        }
        private readonly Dictionary<BlockPos, PendingChiselConversion> pendingChiselConversions
            = new Dictionary<BlockPos, PendingChiselConversion>();
        private const int CHISEL_CONVERSION_MAX_ATTEMPTS = 3;
        private int lastToolMode = -1;
        private ItemStack lastToolModeStack;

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
        public bool IsCompletionConfirmed => completionConfirmed;
        public string ModelName => myVox?.GetFileName() ?? "";

        // Events for HUD
        public event Action<float> OnProgressChanged;
        public event Action OnCompleted;
        public event Action OnIncomplete;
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

        // Per-run caches for the hot op loop.
        private MaterialMapping cachedPaletteMapping;
        private readonly Dictionary<byte, int> cachedPaletteBlockIds = new Dictionary<byte, int>();
        private BlockPos cachedMatBePos;
        private BlockEntityChisel cachedMatBe;
        private BlockPos cachedGoalFacingPos;
        private VoxelBlockData cachedGoalFacingData;
        private int lastSavedOps = -1;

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
        // Fingerprint of scanned block state from the last corrective scan.
        // Allows a confirmed stage change (e.g. support ADD landed, gap 1→2)
        // to continue, while an unchanged refused state still aborts early.
        private long lastVerifyStateHash;
        private long lastCorrectiveStateHash;
        private long currentStateHash;
        private bool collectStateHash;
        // Unique mismatched voxel count of the most recent BuildCorrectiveOps.
        // Unlike corrective.Count, one recoloured voxel is one gap even though
        // it emits a REMOVE+ADD pair.
        private int lastCorrectiveGapVoxels;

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

        // --- [AC-DIAG] client-main aggregate diagnostics (logging only) -----
        // Bounded per run; never affects packets, timing, UI, settings or state.
        private const int DIAG_MAX_LINES = 100;
        private const int DIAG_SETTLE_INTERMEDIATE_CAP = 20;
        private const long DIAG_SETTLE_LOG_INTERVAL_MS = 5000;
        private int diagLines;
        private bool diagRunOpen;
        private bool diagCorrectionActive;
        private long diagRunStartMs;
        private int diagTicks;
        private int diagLagThrottles;
        private int diagModePackets;
        private int diagPauses, diagUnpauses;
        private int diagRateInit, diagRatePeak;
        private int diagBreaksSent, diagBreakPlan;
        private int diagDeferredRemoves;
        private int diagSentMainTotal, diagSentCorrTotal;
        private readonly int[] diagPlanMainRem = new int[4];
        private readonly int[] diagPlanMainAdd = new int[4];
        private readonly int[] diagSentMainRem = new int[4];
        private readonly int[] diagSentMainAdd = new int[4];
        private readonly int[] diagPlanCorrRem = new int[4];
        private readonly int[] diagPlanCorrAdd = new int[4];
        private readonly int[] diagSentCorrRem = new int[4];
        private readonly int[] diagSentCorrAdd = new int[4];
        private readonly int[] diagPassPlanRem = new int[4];
        private readonly int[] diagPassPlanAdd = new int[4];
        private readonly int[] diagPassSentRem = new int[4];
        private readonly int[] diagPassSentAdd = new int[4];
        private int diagFaceGoalMain, diagFaceSmartMain, diagFaceUpMain, diagFaceDownMain;
        private int diagFaceGoalCorr, diagFaceSmartCorr, diagFaceUpCorr, diagFaceDownCorr;
        private long diagSettleStartMs, diagLastSettlePollMs, diagLastSettleLogMs, diagSettleDtMs;
        private int diagPrevSettleGap, diagSettleDgap, diagSettlePolls, diagSettleIntermediateLogged, diagSentAtSettleStart;
        private bool diagHasPrevSettleGap, diagSettleDgapIncomparable;
        private int diagDiffMissing, diagDiffMaterial, diagDiffExtras, diagDiffUnregistered;
        private int diagDiffBlocksDiffering, diagDiffRisk;
        private int diagLastGap, diagLastGapMissing, diagLastGapMaterial, diagLastGapExtras;
        private int diagLastGapUnregistered, diagLastGapUnconfirmed;
        private int diagMainRisk, diagCorrRisk;
        private int diagCorrPass, diagCorrPassesRun;
        private long diagCorrPassStartMs;
        private string diagAbortReason = "incomplete";
        private string diagCompleteReason = "verified";
        private BlockPos diagFailBlock;
        private string diagFailState = "unknown";

        // --- [AC-DIAG] material mismatch diagnostics (logging only) ---------
        // Anonymous per-run block index (Y,X,Z order, max 256). Never log block
        // coordinates, model names or player data. Everything below is bounded
        // counters/arrays and adds no packets, timing or behavior changes.
        private const int DIAG_BLOCK_CAP = 256;
        private const int DIAG_NOTABLE_CAP = 4;
        private const int DIAG_LV_IDX_CAP = 8;
        private const int DIAG_SK_PRIMARY = 0, DIAG_SK_FALLBACK = 1, DIAG_SK_UNMAP = 2,
            DIAG_SK_NOID = 3, DIAG_SK_UNRESOLVED = 4, DIAG_SK_COUNT = 5;
        private const int DIAG_EXP_UNMAP = 0, DIAG_EXP_NOID = 1, DIAG_EXP_BASE = 2,
            DIAG_EXP_PRIMARY = 3, DIAG_EXP_FALLBACK = 4, DIAG_EXP_UNREG = 5, DIAG_EXP_COUNT = 6;
        private const int DIAG_MAT_NONE = 0, DIAG_MAT_BASE = 1, DIAG_MAT_OTHER = 2,
            DIAG_MAT_EXPMISS = 3, DIAG_MAT_ACTMISS = 4, DIAG_MAT_UNREGSOLID = 5;
        private const int DIAG_UNC_NOBE = 1, DIAG_UNC_FAIL = 2;
        private const int DIAG_ADD_FAIL_NOBE = 0, DIAG_ADD_FAIL_BLOCK = 1, DIAG_ADD_FAIL_QTY = 2,
            DIAG_ADD_FAIL_SRC = 3, DIAG_ADD_FAIL_MOUSE = 4;
        private const byte DIAG_EV_MAT = 1, DIAG_EV_MISS = 2, DIAG_EV_UNREG = 4,
            DIAG_EV_EXTRA = 8, DIAG_EV_UNC = 16, DIAG_EV_LVMAIN = 32, DIAG_EV_LVDIFF = 64,
            DIAG_EV_INIT = 128;

        private struct DiagBlockRunState
        {
            public int lvMain;
            public int sentMask, sentOut, sentPrimary, sentFallback, sentUnmap, sentNoId, sentUnresolved;
            public int reqC, reqS, reqPkt;
            public int mirOk, mirNeg, mirThrow, mirSkip, mirMis, addFail;
            public int idMiss, mapMiss;
            public int sumMat, sumMiss, sumUnreg, sumExtra, sumUnc, sumLvDiff;
            public byte ever;
        }

        private struct DiagBlockPassState
        {
            public byte obsSeen;
            public int obsLen, obsNz, mapCount, mapStale;
            public int lvDiff;
            public int sentPresent, sentMissing, sentUnobs;
        }

        private bool diagIndexBuilt;
        private readonly Dictionary<BlockPos, int> diagBlockIndex = new Dictionary<BlockPos, int>();
        private readonly DiagBlockRunState[] diagBlockRun = new DiagBlockRunState[DIAG_BLOCK_CAP];
        private readonly DiagBlockPassState[] diagBlockPass = new DiagBlockPassState[DIAG_BLOCK_CAP];
        private readonly int[] diagSentKind = new int[DIAG_SK_COUNT * 2];
        private readonly int[] diagSentSlot = new int[17 * 2];
        private readonly int[] diagSentNoIds = new int[2];
        private readonly int[] diagDiffExpRun = new int[DIAG_EXP_COUNT];
        private readonly int[] diagDiffExpPass = new int[DIAG_EXP_COUNT];
        private readonly int[] diagMatSubRun = new int[6];
        private readonly int[] diagMatSubPass = new int[6];
        private int diagInitCalls, diagInitCached, diagInitMapEmpty, diagInitBeNull;
        private int diagInitMouseNull, diagInitMouseBusy, diagInitMouseCreativeDrop;
        private int diagInitNoChisel, diagInitNoMapping, diagInitReuse, diagInitNoInv, diagInitCreativeNoMouse;
        private int diagInitIdMiss, diagInitMapMiss;
        private int diagInitReqC, diagInitReqS, diagReqPktTotal;
        private int diagInitMirOk, diagInitMirNeg, diagInitMirThrow, diagInitMirSkip, diagInitMirMis;
        private int diagAddFailNoBe, diagAddFailBlock, diagAddFailQty, diagAddFailSrc, diagAddFailMouse, diagAddSkip;
        // v4 bounded counters (no coordinates or identifiers in logs).
        private int diagV4Wait, diagV4Timeout, diagV4Unavailable, diagV4BaseWait, diagV4BaseTimeout;
        private int diagV4NoBe, diagV4NullIds, diagV4PartialMissing, diagV4EmptyIds, diagV4Remapped;
        private int diagV4BaseSupport, diagV4BaseAdd, diagV4CleanupSched, diagV4CleanupSent,
            diagV4CleanupGone, diagV4CleanupTimeout, diagV4CleanupObserved, diagV4CallbackCleanup;
        private int diagV4WaitMsMax;
        private readonly int[] diagV4ActualSlot = new int[17];
        private int diagNetStack, diagNetDrop, diagNetPickup, diagNetReturn;
        private int diagDestructiveBlocked, diagDestructiveRecheck, diagDestructiveAbort, diagDestructiveLate;
        private int diagV4StockWait, diagV4StockTimeout;
        private int diagLastResolveKind, diagLastExpectedKind;
        private bool diagLastResolveNoIds;
        private int diagLastMirrorIdx = -3;
        private int diagPassObsBlocks, diagPassObsNoIds, diagPassObsLenSum, diagPassObsLenMin,
            diagPassObsLenMax, diagPassObsNzSum, diagPassMapEntries, diagPassMapStale;
        private int diagPassSentPresent, diagPassSentMissing, diagPassSentUnobs;
        private int diagPassUncNoBe, diagPassUncFail;
        private int diagPassFirstMatIdx = -1, diagPassFirstMatKind, diagPassFirstMatLvM, diagPassFirstMatLvD;
        private int diagPassFirstMissIdx = -1, diagPassFirstMissLvM, diagPassFirstMissLvD;
        private int diagPassFirstUnregIdx = -1, diagPassFirstUnregLvM, diagPassFirstUnregLvD;
        private int diagPassFirstUncIdx = -1, diagPassFirstUncReason, diagPassFirstUncLvM, diagPassFirstUncLvD;
        private int diagRunFirstMatIdx = -1, diagRunFirstMatKind, diagRunFirstMatLvM, diagRunFirstMatLvD;
        private int diagRunFirstMissIdx = -1, diagRunFirstMissLvM, diagRunFirstMissLvD;
        private int diagRunFirstUnregIdx = -1, diagRunFirstUnregLvM, diagRunFirstUnregLvD;
        private int diagRunFirstUncIdx = -1, diagRunFirstUncReason, diagRunFirstUncLvM, diagRunFirstUncLvD;

        private void DiagResetPassState()
        {
            Array.Clear(diagBlockPass, 0, diagBlockPass.Length);
            Array.Clear(diagDiffExpPass, 0, DIAG_EXP_COUNT);
            Array.Clear(diagMatSubPass, 0, 6);
            diagPassObsBlocks = diagPassObsNoIds = diagPassObsLenSum = diagPassObsLenMax = diagPassObsNzSum = 0;
            diagPassObsLenMin = int.MaxValue;
            diagPassMapEntries = diagPassMapStale = 0;
            diagPassSentPresent = diagPassSentMissing = diagPassSentUnobs = 0;
            diagPassUncNoBe = diagPassUncFail = 0;
            diagPassFirstMatIdx = -1; diagPassFirstMatKind = 0;
            diagPassFirstMatLvM = diagPassFirstMatLvD = 0;
            diagPassFirstMissIdx = -1; diagPassFirstMissLvM = diagPassFirstMissLvD = 0;
            diagPassFirstUnregIdx = -1; diagPassFirstUnregLvM = diagPassFirstUnregLvD = 0;
            diagPassFirstUncIdx = -1; diagPassFirstUncReason = 0;
            diagPassFirstUncLvM = diagPassFirstUncLvD = 0;
        }

        private void DiagResetMaterialState()
        {
            diagIndexBuilt = false;
            diagBlockIndex.Clear();
            Array.Clear(diagBlockRun, 0, diagBlockRun.Length);
            Array.Clear(diagSentKind, 0, diagSentKind.Length);
            Array.Clear(diagSentSlot, 0, diagSentSlot.Length);
            Array.Clear(diagSentNoIds, 0, 2);
            Array.Clear(diagDiffExpRun, 0, DIAG_EXP_COUNT);
            Array.Clear(diagMatSubRun, 0, 6);
            diagInitCalls = diagInitCached = diagInitMapEmpty = diagInitBeNull = 0;
            diagInitMouseNull = diagInitMouseBusy = diagInitMouseCreativeDrop = 0;
            diagInitNoChisel = diagInitNoMapping = diagInitReuse = diagInitNoInv = diagInitCreativeNoMouse = 0;
            diagInitIdMiss = diagInitMapMiss = 0;
            diagInitReqC = diagInitReqS = diagReqPktTotal = 0;
            diagInitMirOk = diagInitMirNeg = diagInitMirThrow = diagInitMirSkip = diagInitMirMis = 0;
            diagAddFailNoBe = diagAddFailBlock = diagAddFailQty = diagAddFailSrc = diagAddFailMouse = diagAddSkip = 0;
            diagNetStack = diagNetDrop = diagNetPickup = diagNetReturn = 0;
            diagDestructiveBlocked = diagDestructiveRecheck = diagDestructiveAbort = diagDestructiveLate = 0;
            diagV4StockWait = diagV4StockTimeout = 0;
            diagLastResolveKind = DIAG_SK_UNRESOLVED; diagLastExpectedKind = DIAG_EXP_UNREG;
            diagLastResolveNoIds = false; diagLastMirrorIdx = -3;
            diagRunFirstMatIdx = -1; diagRunFirstMatKind = 0;
            diagRunFirstMatLvM = diagRunFirstMatLvD = 0;
            diagRunFirstMissIdx = -1; diagRunFirstMissLvM = diagRunFirstMissLvD = 0;
            diagRunFirstUnregIdx = -1; diagRunFirstUnregLvM = diagRunFirstUnregLvD = 0;
            diagRunFirstUncIdx = -1; diagRunFirstUncReason = 0;
            diagRunFirstUncLvM = diagRunFirstUncLvD = 0;
            DiagResetPassState();
        }

        private void DiagBuildBlockIndex(Dictionary<BlockPos, VoxelBlockData> blocks)
        {
            diagBlockIndex.Clear();
            diagIndexBuilt = true;
            if (blocks == null) return;
            int n = 0;
            foreach (var pos in blocks.Keys.OrderBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.Z))
            {
                if (n >= DIAG_BLOCK_CAP) break;
                diagBlockIndex[pos] = n++;
            }
        }

        private void DiagEnsureBlockIndex()
        {
            if (diagIndexBuilt) return;
            DiagBuildBlockIndex(goalBlocksCache ?? myVox?.GetVoxelBlocks());
        }

        private int DiagBlockIdx(BlockPos pos)
        {
            if (pos != null && diagBlockIndex.TryGetValue(pos, out int idx)) return idx;
            return DIAG_BLOCK_CAP;
        }

        private int DiagRunLvMain(int idx)
            => idx >= 0 && idx < DIAG_BLOCK_CAP && diagBlockRun[idx].lvMain != 0 ? 1 : 0;

        private int DiagPassLvDiff(int idx)
            => idx >= 0 && idx < DIAG_BLOCK_CAP && diagBlockPass[idx].lvDiff != 0 ? 1 : 0;

        private void DiagNoteMainRisk(BlockPos pos)
        {
            int idx = DiagBlockIdx(pos);
            if (idx < 0 || idx >= DIAG_BLOCK_CAP) return;
            diagBlockRun[idx].lvMain = 1;
            diagBlockRun[idx].ever |= DIAG_EV_LVMAIN;
            if (diagRunFirstMatIdx == idx) diagRunFirstMatLvM = 1;
            if (diagRunFirstMissIdx == idx) diagRunFirstMissLvM = 1;
            if (diagRunFirstUnregIdx == idx) diagRunFirstUnregLvM = 1;
            if (diagRunFirstUncIdx == idx) diagRunFirstUncLvM = 1;
        }

        private void DiagMarkDiffRisk(int idx)
        {
            // Sentinel DIAG_BLOCK_CAP means unindexed: never correlate it with
            // first events from other unindexed blocks, or report false risk.
            if (idx < 0 || idx >= DIAG_BLOCK_CAP) return;
            diagBlockPass[idx].lvDiff = 1;
            diagBlockRun[idx].sumLvDiff++;
            diagBlockRun[idx].ever |= DIAG_EV_LVDIFF;
            if (diagPassFirstMatIdx == idx) diagPassFirstMatLvD = 1;
            if (diagPassFirstMissIdx == idx) diagPassFirstMissLvD = 1;
            if (diagPassFirstUnregIdx == idx) diagPassFirstUnregLvD = 1;
            if (diagPassFirstUncIdx == idx) diagPassFirstUncLvD = 1;
            if (diagRunFirstMatIdx == idx) diagRunFirstMatLvD = 1;
            if (diagRunFirstMissIdx == idx) diagRunFirstMissLvD = 1;
            if (diagRunFirstUnregIdx == idx) diagRunFirstUnregLvD = 1;
            if (diagRunFirstUncIdx == idx) diagRunFirstUncLvD = 1;
        }

        private void DiagNoteExpected(int idx, int kind)
        {
            if (kind < 0 || kind >= DIAG_EXP_COUNT) return;
            diagDiffExpPass[kind]++;
            diagDiffExpRun[kind]++;
        }

        private void DiagNoteDiffMat(int idx, int subKind)
        {
            if (subKind < 1 || subKind > 5) subKind = DIAG_MAT_OTHER;
            diagMatSubPass[subKind]++;
            diagMatSubRun[subKind]++;
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                diagBlockRun[idx].sumMat++;
                diagBlockRun[idx].ever |= DIAG_EV_MAT;
            }
            int lm = DiagRunLvMain(idx);
            int ld = DiagPassLvDiff(idx);
            if (diagPassFirstMatIdx < 0)
            {
                diagPassFirstMatIdx = idx; diagPassFirstMatKind = subKind;
                diagPassFirstMatLvM = lm; diagPassFirstMatLvD = ld;
            }
            if (diagRunFirstMatIdx < 0)
            {
                diagRunFirstMatIdx = idx; diagRunFirstMatKind = subKind;
                diagRunFirstMatLvM = lm; diagRunFirstMatLvD = ld;
            }
        }

        private void DiagNoteDiffMissing(int idx)
        {
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                diagBlockRun[idx].sumMiss++;
                diagBlockRun[idx].ever |= DIAG_EV_MISS;
            }
            int lm = DiagRunLvMain(idx);
            int ld = DiagPassLvDiff(idx);
            if (diagPassFirstMissIdx < 0)
            {
                diagPassFirstMissIdx = idx; diagPassFirstMissLvM = lm; diagPassFirstMissLvD = ld;
            }
            if (diagRunFirstMissIdx < 0)
            {
                diagRunFirstMissIdx = idx; diagRunFirstMissLvM = lm; diagRunFirstMissLvD = ld;
            }
        }

        private void DiagNoteDiffUnreg(int idx)
        {
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                diagBlockRun[idx].sumUnreg++;
                diagBlockRun[idx].ever |= DIAG_EV_UNREG;
            }
            int lm = DiagRunLvMain(idx);
            int ld = DiagPassLvDiff(idx);
            if (diagPassFirstUnregIdx < 0)
            {
                diagPassFirstUnregIdx = idx; diagPassFirstUnregLvM = lm; diagPassFirstUnregLvD = ld;
            }
            if (diagRunFirstUnregIdx < 0)
            {
                diagRunFirstUnregIdx = idx; diagRunFirstUnregLvM = lm; diagRunFirstUnregLvD = ld;
            }
        }

        private void DiagNoteDiffExtra(int idx)
        {
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                diagBlockRun[idx].sumExtra++;
                diagBlockRun[idx].ever |= DIAG_EV_EXTRA;
            }
        }

        private void DiagNoteUnconfirmed(BlockPos pos, int reason)
        {
            int idx = DiagBlockIdx(pos);
            if (reason == DIAG_UNC_NOBE) diagPassUncNoBe++; else diagPassUncFail++;
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                diagBlockRun[idx].sumUnc++;
                diagBlockRun[idx].ever |= DIAG_EV_UNC;
            }
            int lm = DiagRunLvMain(idx);
            int ld = DiagPassLvDiff(idx);
            if (diagPassFirstUncIdx < 0)
            {
                diagPassFirstUncIdx = idx; diagPassFirstUncReason = reason;
                diagPassFirstUncLvM = lm; diagPassFirstUncLvD = ld;
            }
            if (diagRunFirstUncIdx < 0)
            {
                diagRunFirstUncIdx = idx; diagRunFirstUncReason = reason;
                diagRunFirstUncLvM = lm; diagRunFirstUncLvD = ld;
            }
        }

        private void DiagDiffObserve(BlockPos blockPos, Dictionary<byte, byte> blockMap, int[] blockIds)
        {
            try
            {
                int idx = DiagBlockIdx(blockPos);
                int len = blockIds?.Length ?? -1;
                int nz = 0;
                if (blockIds != null)
                    for (int i = 0; i < blockIds.Length && i < 255; i++)
                        if (blockIds[i] != 0) nz++;
                int mapCount = blockMap?.Count ?? 0;
                int mapStale = 0;
                if (blockMap != null && mapCount > 0)
                {
                    var mapping = ActiveMapping;
                    foreach (var kvp in blockMap)
                    {
                        int targetId = 0;
                        if (mapping != null && mapping.TryGet(kvp.Key, out AssetLocation loc) && loc != null)
                        {
                            var b = capi?.World?.GetBlock(loc);
                            targetId = b?.Id ?? 0;
                        }
                        int slot = kvp.Value;
                        if (targetId == 0 || blockIds == null || slot < 0 || slot >= blockIds.Length || blockIds[slot] != targetId)
                            mapStale++;
                    }
                }
                diagPassObsBlocks++;
                if (blockIds == null) diagPassObsNoIds++;
                if (len >= 0)
                {
                    diagPassObsLenSum += len;
                    if (len < diagPassObsLenMin) diagPassObsLenMin = len;
                    if (len > diagPassObsLenMax) diagPassObsLenMax = len;
                }
                diagPassObsNzSum += nz;
                diagPassMapEntries += mapCount;
                diagPassMapStale += mapStale;

                int sentP = 0, sentF = 0, sentU = 0;
                if (idx >= 0 && idx < DIAG_BLOCK_CAP)
                {
                    diagBlockPass[idx].obsSeen = 1;
                    diagBlockPass[idx].obsLen = len;
                    diagBlockPass[idx].obsNz = nz;
                    diagBlockPass[idx].mapCount = mapCount;
                    diagBlockPass[idx].mapStale = mapStale;
                    int mask = diagBlockRun[idx].sentMask;
                    for (int bit = 0; bit < 16; bit++)
                    {
                        if ((mask & (1 << bit)) == 0) continue;
                        if (blockIds == null) sentU++;
                        else if (bit < blockIds.Length && blockIds[bit] != 0) sentP++;
                        else sentF++;
                    }
                    diagBlockPass[idx].sentPresent = sentP;
                    diagBlockPass[idx].sentMissing = sentF;
                    diagBlockPass[idx].sentUnobs = sentU;
                }
                diagPassSentPresent += sentP;
                diagPassSentMissing += sentF;
                diagPassSentUnobs += sentU;
            }
            catch { }
        }

        private void DiagNoteAddSent(BlockPos pos, byte slot, int kind, bool noIds)
        {
            int phase = diagCorrectionActive ? 1 : 0;
            if (kind < 0 || kind >= DIAG_SK_COUNT) kind = DIAG_SK_UNRESOLVED;
            diagSentKind[phase * DIAG_SK_COUNT + kind]++;
            int slotIdx = slot < 16 ? (int)slot : 16;
            diagSentSlot[phase * 17 + slotIdx]++;
            if (noIds) diagSentNoIds[phase]++;
            int idx = DiagBlockIdx(pos);
            if (idx < 0 || idx >= DIAG_BLOCK_CAP) return;
            if (slot < 16) diagBlockRun[idx].sentMask |= 1 << slot;
            else diagBlockRun[idx].sentOut++;
            switch (kind)
            {
                case DIAG_SK_PRIMARY: diagBlockRun[idx].sentPrimary++; break;
                case DIAG_SK_FALLBACK: diagBlockRun[idx].sentFallback++; break;
                case DIAG_SK_UNMAP: diagBlockRun[idx].sentUnmap++; break;
                case DIAG_SK_NOID: diagBlockRun[idx].sentNoId++; break;
                default: diagBlockRun[idx].sentUnresolved++; break;
            }
        }

        private void DiagNoteAddReq(BlockPos pos, bool creative)
        {
            if (creative) diagInitReqC++; else diagInitReqS++;
            int idx = DiagBlockIdx(pos);
            if (idx < 0 || idx >= DIAG_BLOCK_CAP) return;
            if (creative) diagBlockRun[idx].reqC++; else diagBlockRun[idx].reqS++;
        }

        private void DiagNoteAddPacket(BlockPos pos, int mode)
        {
            if (mode != -1) return;
            diagReqPktTotal++;
            int idx = DiagBlockIdx(pos);
            if (idx >= 0 && idx < DIAG_BLOCK_CAP) diagBlockRun[idx].reqPkt++;
        }

        private void DiagNoteInitIdMiss(BlockPos pos)
        {
            diagInitIdMiss++;
            int idx = DiagBlockIdx(pos);
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                diagBlockRun[idx].idMiss++;
                diagBlockRun[idx].ever |= DIAG_EV_INIT;
            }
        }

        private void DiagNoteInitMapMiss(BlockPos pos)
        {
            diagInitMapMiss++;
            int idx = DiagBlockIdx(pos);
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                diagBlockRun[idx].mapMiss++;
                diagBlockRun[idx].ever |= DIAG_EV_INIT;
            }
        }

        private void DiagNoteMirrorAttempt(BlockPos pos, bool threw, int matIdx, int expectedSlot)
        {
            if (threw) diagInitMirThrow++;
            else if (matIdx >= 0) diagInitMirOk++;
            else diagInitMirNeg++;
            int idx = DiagBlockIdx(pos);
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                if (threw)
                {
                    diagBlockRun[idx].mirThrow++;
                    diagBlockRun[idx].ever |= DIAG_EV_INIT;
                }
                else if (matIdx >= 0) diagBlockRun[idx].mirOk++;
                else
                {
                    diagBlockRun[idx].mirNeg++;
                    diagBlockRun[idx].ever |= DIAG_EV_INIT;
                }
            }
            if (!threw && matIdx >= 0 && expectedSlot >= 0 && matIdx != expectedSlot)
                DiagNoteMirrorMismatch(pos);
        }

        private void DiagNoteMirrorSkip(BlockPos pos)
        {
            diagInitMirSkip++;
            diagAddSkip++;
            int idx = DiagBlockIdx(pos);
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                diagBlockRun[idx].mirSkip++;
                diagBlockRun[idx].ever |= DIAG_EV_INIT;
            }
        }

        private void DiagNoteMirrorMismatch(BlockPos pos)
        {
            diagInitMirMis++;
            int idx = DiagBlockIdx(pos);
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                diagBlockRun[idx].mirMis++;
                diagBlockRun[idx].ever |= DIAG_EV_INIT;
            }
        }

        private void DiagNoteAddFail(BlockPos pos, int reason)
        {
            switch (reason)
            {
                case DIAG_ADD_FAIL_NOBE: diagAddFailNoBe++; break;
                case DIAG_ADD_FAIL_BLOCK: diagAddFailBlock++; break;
                case DIAG_ADD_FAIL_QTY: diagAddFailQty++; break;
                case DIAG_ADD_FAIL_SRC: diagAddFailSrc++; break;
                default: diagAddFailMouse++; break;
            }
            int idx = DiagBlockIdx(pos);
            if (idx >= 0 && idx < DIAG_BLOCK_CAP)
            {
                diagBlockRun[idx].addFail++;
                diagBlockRun[idx].ever |= DIAG_EV_INIT;
            }
        }

        private static string DiagFmtExp(int[] a)
        {
            return "unm:" + a[DIAG_EXP_UNMAP] + ",noId:" + a[DIAG_EXP_NOID]
                + ",base:" + a[DIAG_EXP_BASE] + ",pri:" + a[DIAG_EXP_PRIMARY]
                + ",fal:" + a[DIAG_EXP_FALLBACK] + ",unr:" + a[DIAG_EXP_UNREG];
        }

        private static string DiagFmtMatSub(int[] a)
        {
            return "base:" + a[DIAG_MAT_BASE] + ",other:" + a[DIAG_MAT_OTHER]
                + ",expMiss:" + a[DIAG_MAT_EXPMISS] + ",actMiss:" + a[DIAG_MAT_ACTMISS]
                + ",unrSolid:" + a[DIAG_MAT_UNREGSOLID];
        }

        private string DiagFmtSentKinds()
        {
            string Fmt(int p)
            {
                int o = p * DIAG_SK_COUNT;
                return "pri:" + diagSentKind[o + DIAG_SK_PRIMARY]
                    + ",fal:" + diagSentKind[o + DIAG_SK_FALLBACK]
                    + ",unm:" + diagSentKind[o + DIAG_SK_UNMAP]
                    + ",noId:" + diagSentKind[o + DIAG_SK_NOID]
                    + ",unres:" + diagSentKind[o + DIAG_SK_UNRESOLVED];
            }
            return "main:" + Fmt(0) + ";corr:" + Fmt(1)
                + ";noIds:" + diagSentNoIds[0] + "/" + diagSentNoIds[1];
        }

        private string DiagFmtSentSlots()
        {
            string Fmt(int p)
            {
                int o = p * 17;
                string s = "";
                for (int i = 0; i < 17; i++)
                {
                    if (diagSentSlot[o + i] == 0) continue;
                    if (s.Length > 0) s += ",";
                    s += (i == 16 ? "out" : i.ToString()) + ":" + diagSentSlot[o + i];
                }
                return s.Length > 0 ? s : "-";
            }
            return "main:" + Fmt(0) + ";corr:" + Fmt(1);
        }

        private string DiagFmtInit()
        {
            return "calls:" + diagInitCalls + ",cached:" + diagInitCached
                + ",mapEmpty:" + diagInitMapEmpty + ",beNull:" + diagInitBeNull
                + ",mouseNull:" + diagInitMouseNull + ",mouseBusy:" + diagInitMouseBusy
                + ",mouseDrop:" + diagInitMouseCreativeDrop + ",noChisel:" + diagInitNoChisel
                + ",noMap:" + diagInitNoMapping + ",mapMiss:" + diagInitMapMiss
                + ",idMiss:" + diagInitIdMiss + ",reuse:" + diagInitReuse
                + ",noInv:" + diagInitNoInv + ",noMouseInv:" + diagInitCreativeNoMouse
                + ",mirOk:" + diagInitMirOk + ",mirNeg:" + diagInitMirNeg
                + ",mirThrow:" + diagInitMirThrow + ",mirSkip:" + diagInitMirSkip
                + ",mirMis:" + diagInitMirMis + ",failNoBe:" + diagAddFailNoBe
                + ",failBlk:" + diagAddFailBlock + ",failQty:" + diagAddFailQty
                + ",failSrc:" + diagAddFailSrc + ",failMouse:" + diagAddFailMouse
                + ",skipExisting:" + diagAddSkip;
        }

        private string DiagFmtNet()
        {
            return "reqC:" + diagInitReqC + ",reqS:" + diagInitReqS + ",reqPkt:" + diagReqPktTotal
                + ",stack:" + diagNetStack + ",drop:" + diagNetDrop
                + ",pick:" + diagNetPickup + ",ret:" + diagNetReturn;
        }

        private string DiagFmtObs()
        {
            int lenMin = diagPassObsLenMin == int.MaxValue ? 0 : diagPassObsLenMin;
            return "blocks:" + diagPassObsBlocks + ",noIds:" + diagPassObsNoIds
                + ",lenMin:" + lenMin + ",lenMax:" + diagPassObsLenMax + ",lenSum:" + diagPassObsLenSum
                + ",nzSum:" + diagPassObsNzSum + ",mapEntries:" + diagPassMapEntries
                + ",mapStale:" + diagPassMapStale + ",sentP:" + diagPassSentPresent
                + ",sentF:" + diagPassSentMissing + ",sentU:" + diagPassSentUnobs;
        }

        private static string DiagFmtFirst(int idx, int lm, int ld, string whyName, int whyVal)
        {
            if (idx < 0) return "-";
            // Unindexed blocks have no index and no tracked risk correlation.
            string s = idx >= DIAG_BLOCK_CAP ? "unidx:lm?,ld?" : idx + ":lm" + lm + ",ld" + ld;
            if (whyName != null) s += "," + whyName + ":" + whyVal;
            return s;
        }

        private string DiagFmtRiskIdx(bool mainRisk)
        {
            string s = "";
            int total = 0;
            for (int i = 0; i < DIAG_BLOCK_CAP; i++)
            {
                bool hit = mainRisk
                    ? (diagBlockRun[i].ever & DIAG_EV_LVMAIN) != 0
                    : diagBlockPass[i].lvDiff != 0;
                if (!hit) continue;
                total++;
                if (total <= DIAG_LV_IDX_CAP)
                {
                    if (s.Length > 0) s += ",";
                    s += i.ToString();
                }
            }
            if (total > DIAG_LV_IDX_CAP) s += ",+" + (total - DIAG_LV_IDX_CAP);
            return s.Length > 0 ? s : "-";
        }

        private string DiagFmtV4()
        {
            string slots = "";
            for (int i = 0; i < 17; i++)
            {
                if (diagV4ActualSlot[i] == 0) continue;
                if (slots.Length > 0) slots += ",";
                slots += (i == 16 ? "out" : i.ToString()) + ":" + diagV4ActualSlot[i];
            }
            if (slots.Length == 0) slots = "-";
            return "wait:" + diagV4Wait + ",wmaxMs:" + diagV4WaitMsMax
                + ",timeout:" + diagV4Timeout + ",unav:" + diagV4Unavailable
                + ",baseWait:" + diagV4BaseWait + ",baseTimeout:" + diagV4BaseTimeout
                + ",noBe:" + diagV4NoBe + ",nullIds:" + diagV4NullIds
                + ",partMiss:" + diagV4PartialMissing + ",emptyIds:" + diagV4EmptyIds
                + ",remap:" + diagV4Remapped + ",actual:" + slots
                + ",support:" + diagV4BaseSupport + ",baseAdd:" + diagV4BaseAdd
                + ",clSched:" + diagV4CleanupSched + ",clObs:" + diagV4CleanupObserved
                + ",clSent:" + diagV4CleanupSent + ",clGone:" + diagV4CleanupGone
                + ",clTimeout:" + diagV4CleanupTimeout + ",clFallback:" + diagV4CallbackCleanup;
        }

        private string DiagFmtMatBlocks()
        {
            string s = "";
            int shown = 0, total = 0;
            int maskRelevant = DIAG_EV_MAT | DIAG_EV_MISS | DIAG_EV_UNREG | DIAG_EV_UNC
                | DIAG_EV_LVDIFF | DIAG_EV_INIT;
            for (int i = 0; i < DIAG_BLOCK_CAP; i++)
            {
                var st = diagBlockRun[i];
                if ((st.ever & maskRelevant) == 0) continue;
                total++;
                if (shown >= DIAG_NOTABLE_CAP) continue;
                if (shown > 0) s += ";";
                var ps = diagBlockPass[i];
                s += i.ToString()
                    + ":lm=" + ((st.ever & DIAG_EV_LVMAIN) != 0 ? 1 : 0)
                    + ",ld=" + ((st.ever & DIAG_EV_LVDIFF) != 0 ? 1 : 0)
                    + ",mat=" + st.sumMat + ",mi=" + st.sumMiss + ",un=" + st.sumUnreg
                    + ",ex=" + st.sumExtra + ",unc=" + st.sumUnc
                    + ",idm=" + st.idMiss + ",mpm=" + st.mapMiss
                    + ",sm=" + st.sentMask + ",so=" + st.sentOut
                    + ",sP=" + st.sentPrimary + ",sF=" + st.sentFallback
                    + ",sU=" + st.sentUnmap + ",sN=" + st.sentNoId + ",sR=" + st.sentUnresolved
                    + ",rC=" + st.reqC + ",rS=" + st.reqS + ",rP=" + st.reqPkt
                    + ",mrO=" + st.mirOk + ",mrN=" + st.mirNeg + ",mrT=" + st.mirThrow
                    + ",mrS=" + st.mirSkip + ",mrM=" + st.mirMis + ",af=" + st.addFail
                    + ",oL=" + (ps.obsSeen != 0 ? ps.obsLen : -1) + ",oNz=" + ps.obsNz
                    + ",mE=" + ps.mapCount + ",mSt=" + ps.mapStale
                    + ",sPr=" + ps.sentPresent + ",sMs=" + ps.sentMissing + ",sUn=" + ps.sentUnobs;
                shown++;
            }
            if (total > shown) s += ";more=" + (total - shown);
            return s.Length > 0 ? s : "-";
        }

        private long DiagNow()
        {
            try { return capi != null ? capi.ElapsedMilliseconds : 0; }
            catch { return 0; }
        }

        private string DiagConn()
        {
            try { return capi != null && capi.IsSinglePlayer ? "SP" : "MP"; }
            catch { return "?"; }
        }

        private void DiagLog(string line)
        {
            try
            {
                if (capi == null || diagLines >= DIAG_MAX_LINES) return;
                diagLines++;
                capi.Logger?.Notification("[AC-DIAG] v1 " + line);
            }
            catch { }
        }

        private static int DiagBrushIdx(int brush)
        {
            switch (brush)
            {
                case 8: return 0;
                case 4: return 1;
                case 2: return 2;
                default: return 3;
            }
        }

        private static int DiagSum(int[] a)
        {
            int s = 0;
            for (int i = 0; i < a.Length; i++) s += a[i];
            return s;
        }

        private static string DiagFmtBreakdown(int[] rem, int[] add)
        {
            return "rm8:" + rem[0] + ",add8:" + add[0]
                + ",rm4:" + rem[1] + ",add4:" + add[1]
                + ",rm2:" + rem[2] + ",add2:" + add[2]
                + ",rm1:" + rem[3] + ",add1:" + add[3]
                + ",tot:" + (DiagSum(rem) + DiagSum(add));
        }

        private void DiagResetRun()
        {
            try
            {
                if (diagRunOpen) DiagFinal("stop", "reason=superseded");
                diagLines = 0;
                diagRunOpen = false;
                diagCorrectionActive = false;
                diagRunStartMs = 0;
                diagTicks = 0;
                diagLagThrottles = 0;
                diagModePackets = 0;
                diagPauses = 0; diagUnpauses = 0;
                diagRateInit = 0; diagRatePeak = 0;
                diagBreaksSent = 0; diagBreakPlan = 0;
                diagDeferredRemoves = 0;
                diagSentMainTotal = 0; diagSentCorrTotal = 0;
                Array.Clear(diagPlanMainRem, 0, 4); Array.Clear(diagPlanMainAdd, 0, 4);
                Array.Clear(diagSentMainRem, 0, 4); Array.Clear(diagSentMainAdd, 0, 4);
                Array.Clear(diagPlanCorrRem, 0, 4); Array.Clear(diagPlanCorrAdd, 0, 4);
                Array.Clear(diagSentCorrRem, 0, 4); Array.Clear(diagSentCorrAdd, 0, 4);
                Array.Clear(diagPassPlanRem, 0, 4); Array.Clear(diagPassPlanAdd, 0, 4);
                Array.Clear(diagPassSentRem, 0, 4); Array.Clear(diagPassSentAdd, 0, 4);
                diagFaceGoalMain = diagFaceSmartMain = diagFaceUpMain = diagFaceDownMain = 0;
                diagFaceGoalCorr = diagFaceSmartCorr = diagFaceUpCorr = diagFaceDownCorr = 0;
                diagSettleStartMs = 0; diagLastSettlePollMs = -1; diagLastSettleLogMs = -1;
                diagSettleDtMs = 0; diagPrevSettleGap = 0; diagSettleDgap = 0; diagSettlePolls = 0;
                diagSettleIntermediateLogged = 0; diagSentAtSettleStart = 0;
                diagHasPrevSettleGap = false; diagSettleDgapIncomparable = false;
                diagDiffMissing = diagDiffMaterial = diagDiffExtras = diagDiffUnregistered = 0;
                diagDiffBlocksDiffering = 0; diagDiffRisk = 0;
                diagLastGap = diagLastGapMissing = diagLastGapMaterial = diagLastGapExtras = 0;
                diagLastGapUnregistered = diagLastGapUnconfirmed = 0;
                diagMainRisk = 0; diagCorrRisk = 0;
                diagCorrPass = 0; diagCorrPassesRun = 0; diagCorrPassStartMs = 0;
                diagAbortReason = "incomplete";
                diagCompleteReason = "verified";
                diagFailBlock = null;
                diagFailState = "unknown";
                diagV4Wait = diagV4Timeout = diagV4Unavailable = diagV4BaseWait = diagV4BaseTimeout = 0;
                diagV4StockWait = diagV4StockTimeout = 0;
                diagV4NoBe = diagV4NullIds = diagV4PartialMissing = diagV4EmptyIds = diagV4Remapped = 0;
                diagV4BaseSupport = diagV4BaseAdd = diagV4CleanupSched = diagV4CleanupSent = 0;
                diagV4CleanupGone = diagV4CleanupTimeout = diagV4CleanupObserved = diagV4CallbackCleanup = 0;
                diagV4WaitMsMax = 0;
                Array.Clear(diagV4ActualSlot, 0, diagV4ActualSlot.Length);
                diagSyncSamples = diagSyncMaxMs = diagSyncTimeouts = 0;
                diagBpDown = diagBpUp = 0;
                rateDiagCount = 0;
                rateDiagLastMs = 0;
                rateWinSent = rateWinSamples = rateWinHigh = rateWinLow = 0;
                rateWinTimeouts = rateWaitBudget = rateWaitLoad = rateWaitSilence = 0;
                rateWinUnobserved = rateWaitUnobserved = 0;
                diagGroupedOps = diagGroupFallbacks = 0;
                missingWorldBlock = null;
                missingWorldTicks = 0;
                DiagResetMaterialState();
            }
            catch { }
        }

        private static void DiagCountOps(List<ChiselOperation> ops, int[] rem, int[] add)
        {
            if (ops == null) return;
            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                int bi = DiagBrushIdx(op.BrushSize);
                if (op.IsRemove) rem[bi]++; else add[bi]++;
            }
        }

        private int DiagCountMainLastVoxelRisk(List<ChiselOperation> ops)
        {
            // Conservative inference: paired brush-1 REMOVE+ADD on the sole goal voxel.
            int risk = 0;
            if (ops == null || goalBlocksCache == null) return 0;
            for (int i = 0; i + 1 < ops.Count; i++)
            {
                var a = ops[i];
                var b = ops[i + 1];
                if (!a.IsRemove || b.IsRemove) continue;
                if (a.BrushSize != 1 || b.BrushSize != 1) continue;
                if (!a.Block.Equals(b.Block) || a.X != b.X || a.Y != b.Y || a.Z != b.Z) continue;
                if (goalBlocksCache.TryGetValue(a.Block, out var goal) && goal != null && goal.VoxelCount == 1)
                {
                    risk++;
                    DiagNoteMainRisk(a.Block);
                }
            }
            return risk;
        }

        private void DiagNoteSent(ChiselOperation op)
        {
            int bi = DiagBrushIdx(op.BrushSize);
            if (diagCorrectionActive)
            {
                if (op.IsRemove) { diagSentCorrRem[bi]++; diagPassSentRem[bi]++; }
                else { diagSentCorrAdd[bi]++; diagPassSentAdd[bi]++; }
                diagSentCorrTotal++;
            }
            else
            {
                if (op.IsRemove) diagSentMainRem[bi]++; else diagSentMainAdd[bi]++;
                diagSentMainTotal++;
            }
        }

        private void DiagNoteFacingGoal()
        {
            if (diagCorrectionActive) diagFaceGoalCorr++; else diagFaceGoalMain++;
        }

        private void DiagNoteFacingSmart()
        {
            if (diagCorrectionActive) diagFaceSmartCorr++; else diagFaceSmartMain++;
        }

        private void DiagNoteFacingFallback(bool up)
        {
            if (diagCorrectionActive)
            {
                if (up) diagFaceUpCorr++; else diagFaceDownCorr++;
            }
            else
            {
                if (up) diagFaceUpMain++; else diagFaceDownMain++;
            }
        }

        private void DiagNoteBreakSent()
        {
            diagBreaksSent++;
        }

        private void DiagNotePause()
        {
            try
            {
                diagPauses++;
                if (!diagRunOpen) return;
                long t = Math.Max(0, DiagNow() - diagRunStartMs);
                DiagLog("event=pause conn=" + DiagConn() + " tMs=" + t
                    + " rateNow=" + opsPerTick + " sent=" + (diagSentMainTotal + diagSentCorrTotal));
            }
            catch { }
        }

        private void DiagNoteResume(bool settlePendingNow)
        {
            try
            {
                diagUnpauses++;
                if (!diagRunOpen) return;
                long t = Math.Max(0, DiagNow() - diagRunStartMs);
                DiagLog("event=resume kind=unpause conn=" + DiagConn() + " tMs=" + t
                    + " rateNow=" + opsPerTick + " settlePending=" + (settlePendingNow ? 1 : 0)
                    + " sent=" + (diagSentMainTotal + diagSentCorrTotal));
            }
            catch { }
        }

        private void DiagStartRun(string kind, int filtered)
        {
            try
            {
                diagRunOpen = true;
                diagRunStartMs = DiagNow();
                diagRateInit = opsPerTick;
                diagRatePeak = opsPerTick;
                DiagEnsureBlockIndex();
                DiagCountOps(operationQueue, diagPlanMainRem, diagPlanMainAdd);
                diagBreakPlan = blocksToBreak?.Count ?? 0;
                diagMainRisk = DiagCountMainLastVoxelRisk(operationQueue);
                DiagLog("event=start kind=" + kind + " conn=" + DiagConn()
                    + " carve=" + (PreserveSurroundings ? 1 : 0)
                    + " adaptive=" + (adaptiveSpeed ? 1 : 0)
                    + " rateInit=" + opsPerTick + " rateMax=" + maxOpsPerTick
                    + " rateCeil=" + rateCeiling
                    + " tickMs=" + TickMs
                    + " goalBlocks=" + (goalBlocksCache?.Count ?? 0)
                    + " planBreak=" + diagBreakPlan
                    + " planMain=" + DiagFmtBreakdown(diagPlanMainRem, diagPlanMainAdd)
                    + " deferredRem=" + diagDeferredRemoves
                    + " lvRiskMain=" + diagMainRisk
                    + " lvRiskIdx=" + DiagFmtRiskIdx(true)
                    + " filtered=" + filtered);
            }
            catch { }
        }

        private void NoteFailBlock(BlockPos pos)
        {
            if (pos == null)
            {
                diagFailBlock = null;
                diagFailState = "none";
                return;
            }
            diagFailBlock = new BlockPos(pos.X, pos.Y, pos.Z, pos.dimension);
            try
            {
                var accessor = capi?.World?.BlockAccessor;
                var be = accessor?.GetBlockEntity(pos);
                var block = accessor?.GetBlock(pos);
                if (be is BlockEntityChisel) diagFailState = "chiselBe";
                else if (be != null) diagFailState = "otherBe";
                else if (block is BlockChisel) diagFailState = "chiselNoBe";
                else if (block != null && block.Id != 0) diagFailState = "plain";
                else diagFailState = "air";
            }
            catch { diagFailState = "unknown"; }
        }

        private string DiagFmtFail()
        {
            if (diagFailBlock == null)
                return "failPos=none failState=none failConv=0";
            int conv = pendingChiselConversions.TryGetValue(diagFailBlock, out var pc)
                ? pc.Attempts : 0;
            return "failPos=" + diagFailBlock.X + "," + diagFailBlock.Y + ","
                + diagFailBlock.Z + "," + diagFailBlock.dimension
                + " failState=" + diagFailState + " failConv=" + conv;
        }

        private void DiagFinal(string outcome, string reasonField)
        {
            try
            {
                if (!diagRunOpen) return;
                diagRunOpen = false;
                long elapsed = Math.Max(0, DiagNow() - diagRunStartMs);
                int sentTotal = diagSentMainTotal + diagSentCorrTotal;
                int opsPerSec = elapsed > 0 ? (int)((long)sentTotal * 1000L / elapsed) : 0;
                DiagLog("event=" + outcome + " " + reasonField
                    + (outcome == "abort" ? " " + DiagFmtFail() : "")
                    + " conn=" + DiagConn()
                    + " carve=" + (PreserveSurroundings ? 1 : 0)
                    + " elapsedMs=" + elapsed
                    + " ticks=" + diagTicks
                    + " planBreak=" + diagBreakPlan + " sentBreak=" + diagBreaksSent
                    + " planMain=" + DiagFmtBreakdown(diagPlanMainRem, diagPlanMainAdd)
                    + " sentMain=" + DiagFmtBreakdown(diagSentMainRem, diagSentMainAdd)
                    + " planCorr=" + DiagFmtBreakdown(diagPlanCorrRem, diagPlanCorrAdd)
                    + " sentCorr=" + DiagFmtBreakdown(diagSentCorrRem, diagSentCorrAdd)
                    + " opsPerSec=" + opsPerSec
                    + " rateInit=" + diagRateInit + " rateFinal=" + opsPerTick
                    + " ratePeak=" + diagRatePeak + " rateMax=" + maxOpsPerTick
                    + " rateCeil=" + rateCeiling
                    + " adaptive=" + (adaptiveSpeed ? 1 : 0)
                    + " tickMs=" + TickMs
                    + " lagHalves=" + diagLagThrottles
                    + " modePackets=" + diagModePackets
                    + " bpDown=" + diagBpDown + " bpUp=" + diagBpUp
                    + " syncSamples=" + diagSyncSamples
                    + " syncMaxMs=" + diagSyncMaxMs + " syncTimeouts=" + diagSyncTimeouts
                    + " groupedSent=" + diagGroupedOps
                    + " groupFallbacks=" + diagGroupFallbacks
                    + " pauses=" + diagPauses + " unpauses=" + diagUnpauses
                    + " settlePolls=" + diagSettlePolls
                    + " gapLast=" + diagLastGap
                    + " missLast=" + diagLastGapMissing
                    + " matLast=" + diagLastGapMaterial
                    + " extraLast=" + diagLastGapExtras
                    + " unregLast=" + diagLastGapUnregistered
                    + " unconfLast=" + diagLastGapUnconfirmed
                    + " lvRiskMain=" + diagMainRisk + " lvRiskCorr=" + diagCorrRisk
                    + " lvRiskDiff=" + diagDiffRisk
                    + " deferredRem=" + diagDeferredRemoves
                    + " faceMain=goal:" + diagFaceGoalMain + ",smart:" + diagFaceSmartMain
                    + ",fallbackUp:" + diagFaceUpMain + ",fallbackDown:" + diagFaceDownMain
                    + " faceCorr=goal:" + diagFaceGoalCorr + ",smart:" + diagFaceSmartCorr
                    + ",fallbackUp:" + diagFaceUpCorr + ",fallbackDown:" + diagFaceDownCorr
                    + " lvRiskIdx=" + DiagFmtRiskIdx(true)
                    + " lvDiffIdx=" + DiagFmtRiskIdx(false)
                    + " sentKinds=" + DiagFmtSentKinds()
                    + " sentSlots=" + DiagFmtSentSlots()
                    + " init=" + DiagFmtInit()
                    + " net=" + DiagFmtNet()
                    + " expLast=" + DiagFmtExp(diagDiffExpPass)
                    + " matKind=" + DiagFmtMatSub(diagMatSubPass)
                    + " obs=" + DiagFmtObs()
                    + " uncR=noBe:" + diagPassUncNoBe + ",fail:" + diagPassUncFail
                    + " firstMat=" + DiagFmtFirst(diagRunFirstMatIdx, diagRunFirstMatLvM, diagRunFirstMatLvD, "k", diagRunFirstMatKind)
                    + " firstMiss=" + DiagFmtFirst(diagRunFirstMissIdx, diagRunFirstMissLvM, diagRunFirstMissLvD, null, 0)
                    + " firstUnreg=" + DiagFmtFirst(diagRunFirstUnregIdx, diagRunFirstUnregLvM, diagRunFirstUnregLvD, null, 0)
                    + " firstUnc=" + DiagFmtFirst(diagRunFirstUncIdx, diagRunFirstUncLvM, diagRunFirstUncLvD, "r", diagRunFirstUncReason)
                    + " matBlk=" + DiagFmtMatBlocks()
                    + " v4=" + DiagFmtV4());
            }
            catch { }
        }

        private void DiagDrainLog(bool correction, long now)
        {
            try
            {
                if (correction)
                {
                    long el = Math.Max(0, now - diagCorrPassStartMs);
                    DiagLog("event=drain phase=corr pass=" + diagCorrPass
                        + " conn=" + DiagConn() + " elapsedMs=" + el
                        + " planPass=" + DiagFmtBreakdown(diagPassPlanRem, diagPassPlanAdd)
                        + " sentPass=" + DiagFmtBreakdown(diagPassSentRem, diagPassSentAdd));
                }
                else
                {
                    long el = Math.Max(0, now - diagRunStartMs);
                    DiagLog("event=drain phase=main conn=" + DiagConn()
                        + " elapsedMs=" + el
                        + " planMain=" + DiagFmtBreakdown(diagPlanMainRem, diagPlanMainAdd)
                        + " sentMain=" + DiagFmtBreakdown(diagSentMainRem, diagSentMainAdd)
                        + " planBreak=" + diagBreakPlan + " sentBreak=" + diagBreaksSent);
                }
            }
            catch { }
        }

        private void DiagSettlePollStart(int gap)
        {
            try
            {
                long now = DiagNow();
                diagSettleDtMs = diagLastSettlePollMs >= 0 ? Math.Max(0, now - diagLastSettlePollMs) : 0;
                diagLastSettlePollMs = now;
                if (diagHasPrevSettleGap) diagSettleDgap = diagPrevSettleGap - gap;
                else diagSettleDgap = 0;
                diagSettleDgapIncomparable = false;
                diagPrevSettleGap = gap;
                diagHasPrevSettleGap = true;
            }
            catch { }
        }

        private void DiagSettleScopeChanged(int gap)
        {
            try
            {
                // Different scope is not comparable with the previous poll.
                diagSettleDgapIncomparable = true;
                diagPrevSettleGap = gap;
                diagHasPrevSettleGap = true;
            }
            catch { }
        }

        private void DiagSettleLog(string kind, int gap)
        {
            try
            {
                long now = DiagNow();
                if (kind == "poll" && settlePolls > 1)
                {
                    if (diagSettleIntermediateLogged >= DIAG_SETTLE_INTERMEDIATE_CAP) return;
                    if (diagLastSettleLogMs >= 0 && now - diagLastSettleLogMs < DIAG_SETTLE_LOG_INTERVAL_MS) return;
                    diagSettleIntermediateLogged++;
                }
                diagLastSettleLogMs = now;
                long tMs = diagSettleStartMs > 0 ? Math.Max(0, now - diagSettleStartMs) : 0;
                string dgap = settlePolls <= 1 ? "first"
                    : diagSettleDgapIncomparable ? "incomparable" : diagSettleDgap.ToString();
                int sentSince = Math.Max(0, (diagSentMainTotal + diagSentCorrTotal) - diagSentAtSettleStart);
                DiagLog("event=settle kind=" + kind + " conn=" + DiagConn()
                    + " tMs=" + tMs + " dtMs=" + diagSettleDtMs + " polls=" + settlePolls
                    + " gap=" + gap + " dgap=" + dgap
                    + " miss=" + diagDiffMissing + " mat=" + diagDiffMaterial
                    + " extra=" + diagDiffExtras + " unreg=" + diagDiffUnregistered
                    + " unconf=" + unconfirmedGoalBlocks.Count
                    + " noDrop=" + settleNoDropStreak
                    + " sentSinceSettle=" + sentSince
                    + " lvRiskDiff=" + diagDiffRisk);
            }
            catch { }
        }

        private void DiagVerifyLog(int gapVoxels, int scopeBlocks, string prevGap)
        {
            try
            {
                long t = Math.Max(0, DiagNow() - diagRunStartMs);
                DiagLog("event=verify pass=" + verificationAttempts + " conn=" + DiagConn()
                    + " scope=" + scopeBlocks
                    + " gap=" + gapVoxels
                    + " miss=" + diagDiffMissing + " mat=" + diagDiffMaterial
                    + " extra=" + diagDiffExtras + " unreg=" + diagDiffUnregistered
                    + " unconf=" + unconfirmedGoalBlocks.Count
                    + " reinit=" + needsMaterialReinit.Count
                    + " prevGap=" + prevGap
                    + " planPass=" + DiagFmtBreakdown(diagPassPlanRem, diagPassPlanAdd)
                    + " lvRiskDiff=" + diagDiffRisk
                    + " expPass=" + DiagFmtExp(diagDiffExpPass)
                    + " matKind=" + DiagFmtMatSub(diagMatSubPass)
                    + " obs=" + DiagFmtObs()
                    + " uncR=noBe:" + diagPassUncNoBe + ",fail:" + diagPassUncFail
                    + " lvDiffIdx=" + DiagFmtRiskIdx(false)
                    + " firstMat=" + DiagFmtFirst(diagPassFirstMatIdx, diagPassFirstMatLvM, diagPassFirstMatLvD, "k", diagPassFirstMatKind)
                    + " firstMiss=" + DiagFmtFirst(diagPassFirstMissIdx, diagPassFirstMissLvM, diagPassFirstMissLvD, null, 0)
                    + " firstUnreg=" + DiagFmtFirst(diagPassFirstUnregIdx, diagPassFirstUnregLvM, diagPassFirstUnregLvD, null, 0)
                    + " firstUnc=" + DiagFmtFirst(diagPassFirstUncIdx, diagPassFirstUncLvM, diagPassFirstUncLvD, "r", diagPassFirstUncReason)
                    + " tMs=" + t);
            }
            catch { }
        }

        private void DiagResetDiffCounters()
        {
            diagDiffMissing = diagDiffMaterial = diagDiffExtras = diagDiffUnregistered = 0;
            diagDiffBlocksDiffering = 0;
            diagDiffRisk = 0;
            diagLastGap = diagLastGapMissing = diagLastGapMaterial = diagLastGapExtras = 0;
            diagLastGapUnregistered = diagLastGapUnconfirmed = 0;
            DiagResetPassState();
        }

        private void DiagCaptureDiffCounters()
        {
            diagLastGap = lastCorrectiveGapVoxels;
            diagLastGapMissing = diagDiffMissing;
            diagLastGapMaterial = diagDiffMaterial;
            diagLastGapExtras = diagDiffExtras;
            diagLastGapUnregistered = diagDiffUnregistered;
            diagLastGapUnconfirmed = unconfirmedGoalBlocks.Count;
        }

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
        private static int TickMsFor(ICoreClientAPI api) => api.IsSinglePlayer ? 25 : 100;
        private int TickMs => TickMsFor(capi);

        public static float EstimateOpsPerSec(ICoreClientAPI capi)
        {
            var s = ModSettings.Instance;
            bool sp = capi.IsSinglePlayer;
            int ticksPerSec = 1000 / TickMsFor(capi);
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
        public static int CountChiselOperations(VoxelsStorage storage, bool preserveSurroundings = false)
        {
            int total = 0;
            foreach (int count in CountOfflineOperations(storage, preserveSurroundings))
                total += count;
            return total;
        }

        internal static IEnumerable<int> CountOfflineOperations(VoxelsStorage storage, bool carveMode)
            => CountPlacedOperations(null, storage, carveMode);

        // Enumerate on the client thread when capi is supplied. A private planner keeps
        // diff bookkeeping separate from the running conveyor and retains no model queue.
        internal static IEnumerable<int> CountPlacedOperations(ICoreClientAPI capi,
            VoxelsStorage storage, bool carveMode, bool resume = false, bool modelPreview = false)
        {
            var planner = new ChiselConveyor(capi, storage) { PreserveSurroundings = carveMode, suppressGroupedSwaps = resume };
            if (capi != null) planner.SetupCarveMonoMappingIfNeeded();
            var mapping = planner.ActiveMapping;
            var mapped = planner.FreshPalette(out byte baseIdx);
            // Before placement the base is unknown. Forecast distinct colors until assigned,
            // then let the same brush planner group slots that resolve to the same material.
            var aliases = planner.MaterialAliases();
            if (modelPreview && capi == null && !carveMode && storage.IsColored && mapped == null)
            {
                mapped = new HashSet<byte>(storage.UsedPaletteIndices);
                while (mapped.Contains(baseIdx) && baseIdx > 0) baseIdx--;
            }
            var currentState = new bool[16, 16, 16];
            var blockColors = new HashSet<byte>();
            var diff = new List<ChiselOperation>();
            foreach (var kvp in storage.BlocksReadOnly)
            {
                var existing = capi?.World.BlockAccessor.GetBlockEntity(kvp.Key) as BlockEntityMicroBlock;
                if (existing == null && carveMode)
                {
                    // Full fresh carves leave the anchor swap to verification.
                    int voxels = kvp.Value.VoxelCount;
                    yield return (voxels == 4096 ? voxels - 1 : voxels) * 2;
                    continue;
                }

                var goal = kvp.Value;
                if (aliases != null)
                {
                    goal = goal.Clone();
                    ApplyAliases(goal, aliases);
                }
                if (mapped != null || (mapping != null && !mapping.IsEmpty))
                    planner.BuildBlockMaterialMap(kvp.Key, goal, mapping, mapped);
                if (existing != null)
                {
                    diff.Clear();
                    planner.AppendDiffOpsForBlock(kvp.Key, goal, existing, storage.Palette, diff, out _);
                    yield return diff.Count;
                    planner.pendingDiffMaterialBlocks.Clear();
                }
                else
                {
                    yield return planner.PlanFreshBlock(kvp.Key, goal, baseIdx, mapped,
                        currentState, blockColors);
                }
                planner.blockPaletteToMatIdx.Clear();
            }
        }

        // Use the same representative even in blocks containing only a material's other slots.
        private byte[] MaterialAliases()
        {
            var mapping = myVox.MaterialMapping;
            if (PreserveSurroundings || !myVox.IsColored || mapping == null || mapping.IsEmpty) return null;
            byte[] aliases = null;
            var first = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            foreach (byte slot in myVox.UsedPaletteIndices)
            {
                if (!mapping.Assignments.TryGetValue(slot, out var code) || string.IsNullOrEmpty(code)) continue;
                if (first.TryAdd(code, slot)) continue;
                aliases ??= Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
                aliases[slot] = first[code];
            }
            return aliases;
        }

        private static void ApplyAliases(VoxelBlockData goal, byte[] aliases)
        {
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        goal.MaterialIndex[x, y, z] = aliases[goal.MaterialIndex[x, y, z]];
        }

        private Dictionary<BlockPos, VoxelBlockData> PlanningBlocks()
        {
            var blocks = myVox?.GetVoxelBlocks(); // Deep copies; never rewrite the editable model.
            if (blocks != null && MaterialAliases() is byte[] aliases)
                foreach (var goal in blocks.Values) ApplyAliases(goal, aliases);
            return blocks;
        }

        private HashSet<byte> FreshPalette(out byte baseIdx)
        {
            // Use an unmapped sentinel so every mapped color gets a swap.
            baseIdx = 255;
            if (myVox.MaterialMapping == null || myVox.MaterialMapping.IsEmpty) return null;
            var mapped = new HashSet<byte>(myVox.MaterialMapping.Assignments.Keys);
            while (mapped.Contains(baseIdx) && baseIdx > 0) baseIdx--;
            return mapped;
        }

        public bool ChisellingActive() => activeChiseling;

        public void StartConveyor()
        {
            StopGameTicker();
            InvalidateSettleCallbacks();
            DiagResetRun();
            verificationAttempts = 0;
            lastVerifyGapCount = int.MaxValue;
            lastVerifyStateHash = 0;
            completionConfirmed = false;
            verifyScopeNarrowed = false;
            paused = false;
            unconfirmedGoalBlocks.Clear();
            SetupCarveMonoMappingIfNeeded();

            confirmedChiselBlocks.Clear();
            materialsInitialized.Clear();
            needsMaterialReinit.Clear();
            ResetMaterialTracking(true);
            suppressGroupedSwaps = false;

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
            goalBlocksCache = PlanningBlocks();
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
            InvalidateCachedToolMode();

            sessionStartTimeMs = capi.ElapsedMilliseconds;
            sessionStartOps = 0;

            DiagStartRun("start", 0);

            // Variant 3 short-circuit: an empty queue is only a no-op candidate;
            // confirm the goal blocks actually match before calling the model done.
            if (blocksToBreak.Count == 0 && operationQueue.Count == 0
                && pendingDiffMaterialBlocks.Count == 0)
            {
                completionConfirmed = VerifyGoalBlocksComplete();
                activeChiseling = false;
                DiagFinal(completionConfirmed ? "complete" : "stop",
                    completionConfirmed ? "reason=emptyQueue" : "reason=emptyQueueUnconfirmed");
                return;
            }

            StartGameTicker();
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
            cachedPaletteMapping = null;
            cachedPaletteBlockIds.Clear();
            cachedGoalFacingPos = null;
            cachedGoalFacingData = null;
            lastSavedOps = -1;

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
            var voxelBlocks = PlanningBlocks();
            foreach (var kvp in voxelBlocks)
                BuildBlockMaterialMap(kvp.Key, kvp.Value, mapping);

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

        private void BuildBlockMaterialMap(BlockPos blockPos, VoxelBlockData goalData, MaterialMapping mapping,
            HashSet<byte> targets = null)
        {
            bool freshBlock = false;
            int baseBlockId = 0;
            try
            {
                freshBlock = capi != null && !PreserveSurroundings
                    && capi.World.BlockAccessor.GetBlockEntity(blockPos) == null;
                if (freshBlock)
                {
                    var baseBlock = capi.World.BlockAccessor.GetBlock(blockPos);
                    if (baseBlock != null)
                        baseBlockId = baseBlock.Id != 0 ? baseBlock.Id : baseBlock.BlockId;
                }
            }
            catch { freshBlock = false; baseBlockId = 0; }
            // Count voxels per mapped colour
            var counts = new Dictionary<byte, int>();
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        if (!goalData.Voxels[x, y, z]) continue;
                        byte idx = goalData.MaterialIndex[x, y, z];
                        if (!(targets?.Contains(idx) ?? mapping.Assignments.ContainsKey(idx))) continue;
                        if (freshBlock && baseBlockId > 0
                            && mapping.TryGet(idx, out var loc))
                        {
                            var target = capi.World.GetBlock(loc);
                            int targetId = target != null
                                ? (target.Id != 0 ? target.Id : target.BlockId) : 0;
                            if (targetId == baseBlockId) continue;
                        }
                        if (!counts.TryGetValue(idx, out int c)) c = 0;
                        counts[idx] = c + 1;
                    }
            if (counts.Count == 0) return;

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
            blockPaletteToMatIdx[blockPos] = blockMap;
        }

        public void ResumeFromIndex(int savedIndex)
        {
            StopGameTicker();
            InvalidateSettleCallbacks();
            DiagResetRun();
            verificationAttempts = 0;
            lastVerifyGapCount = int.MaxValue;
            completionConfirmed = false;
            verifyScopeNarrowed = false;
            paused = false;
            unconfirmedGoalBlocks.Clear();
            SetupCarveMonoMappingIfNeeded();

            confirmedChiselBlocks.Clear();
            materialsInitialized.Clear();
            needsMaterialReinit.Clear();
            ResetMaterialTracking(false); // keep sent requests across same-instance resume
            suppressGroupedSwaps = true;

            // Same ordering rule as StartConveyor — palette → matIdx map
            // first, so BuildOperationQueue's diff path can use it.
            BuildPaletteToMaterialIdxMap();
            BuildOperationQueue();

            // (A/C) Capture goal geometry for facing + verification scope.
            goalBlocksCache = PlanningBlocks();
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
            int diagFiltered = FilterCompletedOperations();

            // Speed init — prefer user settings, fall back to SP/MP defaults.
            ApplySpeedSettings();
            successStreak = 0;
            InvalidateCachedToolMode();

            sessionStartTimeMs = capi.ElapsedMilliseconds;
            sessionStartOps = CompletedOperations;

            DiagStartRun("resume", diagFiltered);

            // Variant 3: same short-circuit as StartConveyor. Picks up the
            // case where the player chiseled the model by hand between
            // sessions and resumes a now-completed save.
            if (blocksToBreak.Count == 0 && operationQueue.Count == 0
                && pendingDiffMaterialBlocks.Count == 0)
            {
                completionConfirmed = VerifyGoalBlocksComplete();
                activeChiseling = false;
                if (completionConfirmed) DeleteProgressFile();
                DiagFinal(completionConfirmed ? "complete" : "stop",
                    completionConfirmed ? "reason=emptyQueue" : "reason=emptyQueueUnconfirmed");
                return;
            }

            StartGameTicker();
            SaveProgress();
        }

        private void StartGameTicker()
        {
            if (tickerID == 0)
                tickerID = capi.World.RegisterGameTickListener(ProcessTick, TickMs);
        }

        private void StopGameTicker()
        {
            if (tickerID != 0)
            {
                capi.World.UnregisterGameTickListener(tickerID);
                tickerID = 0;
            }
        }

        private void InvalidateSettleCallbacks()
        {
            settleCallbackGeneration++;
            settlePending = false;
        }

        private void ScheduleSettleTick(int delayMs)
        {
            settlePending = true;
            long generation = ++settleCallbackGeneration;
            capi.World.RegisterCallback(_ =>
            {
                if (generation != settleCallbackGeneration || !settlePending) return;
                SettleTick();
            }, delayMs);
        }

        public void PauseConveyor()
        {
            if (!activeChiseling) return;
            paused = true;
            InvalidateCachedToolMode();
            StopGameTicker();
            // Invalidate an already-scheduled settle callback; settlePending
            // stays set so Resume resumes that same phase.
            settleCallbackGeneration++;
            // Clear the lag-protection timestamp — without this, a long
            // pause makes (now - lastSentMs) huge, and the very first tick
            // after Resume falls into the SERVER_LAG_THRESHOLD_MS branch
            // forever. See the matching note in ProcessTick.
            lastSentMs = 0;
            ClearSyncProbes();
            missingWorldBlock = null;
            missingWorldTicks = 0;
            SaveProgress();
            DiagNotePause();
        }

        public void ResumeConveyor()
        {
            if (!activeChiseling) return;
            paused = false;
            InvalidateCachedToolMode();

            // Belt-and-braces: even if PauseConveyor wasn't called (e.g. a
            // resume kicked off without an explicit pause), make sure the
            // lag-protection guard doesn't fire on the first tick because of
            // a pre-pause-era timestamp.
            lastSentMs = 0;
            ClearSyncProbes();
            missingWorldBlock = null;
            missingWorldTicks = 0;

            ResetMaterialWaitTimers();
            if (settlePending)
                ScheduleSettleTick(capi.IsSinglePlayer ? 300 : 1500);
            else
                StartGameTicker();

            DiagNoteResume(settlePending);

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
            paused = false;
            StopGameTicker();
            InvalidateSettleCallbacks();
            verifyScopeNarrowed = false;
            DeleteProgressFile();
            // Drop the carve-mono synthetic mapping so a future Resume (with a
            // different hotbar block) re-synthesises against the current state.
            carveMonoMapping = null;
            ResetMaterialTracking(true);
            ClearSyncProbes();
            missingWorldBlock = null;
            missingWorldTicks = 0;
            DiagCorrectionPhaseOff();
            DiagFinal("stop", "reason=userStop");
        }

        /// <summary>Releases tick/callback hooks while keeping the saved checkpoint.</summary>
        public void Dispose()
        {
            bool wasActive = activeChiseling;
            activeChiseling = false;
            paused = false;
            StopGameTicker();
            InvalidateSettleCallbacks();
            if (wasActive) SaveProgress();
            ResetMaterialTracking(true);
            ClearSyncProbes();
            missingWorldBlock = null;
            missingWorldTicks = 0;
            DiagCorrectionPhaseOff();
            DiagFinal("stop", "reason=dispose");
        }

        private void DiagCorrectionPhaseOff()
        {
            diagCorrectionActive = false;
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


        // --- Exact isolated rebuild planner ----------------------------------
        // Mirrors the reviewed experiment.py: per fresh full-base block choose
        // the cheapest among 15 root orders using only aligned REMOVE/ADD on
        // empty non-protected cubes, exact sources, temporary base supports and
        // cleanup. Used only when strictly cheaper than the existing plan; all
        // dispatch safety gates (preflight stock, critical occupancy, cleanup
        // observation) remain in ProcessTick.
        private struct RebuildCube
        {
            public int X, Y, Z, B, Mat;
            public RebuildCube(int x, int y, int z, int b, int mat)
            { X = x; Y = y; Z = z; B = b; Mat = mat; }
        }
        private struct RebuildPlanOp
        {
            public bool IsRemove, IsCleanup;
            public int X, Y, Z, Brush, Palette;
            public int SourceX, SourceY, SourceZ;
            public int OccBefore;
        }
        private sealed class RebuildSim
        {
            static readonly int[] Ax = { 1, 0, 0, -1, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 1, 0, 0, -1 };
            readonly int[] goal;
            readonly bool[] prot;
            readonly bool[] solid;
            readonly int[] mat;
            public readonly List<RebuildPlanOp> Ops = new List<RebuildPlanOp>();
            public readonly Dictionary<byte, int> ColorVolume = new Dictionary<byte, int>();
            public int Occ = 4096, BaseSolid = 4096, SupportAdds, SupportRemoves, BasePeak;
            bool invalid;
            static int Idx(int x, int y, int z) => (x << 8) | (y << 4) | z;
            static void Xyz(int i, out int x, out int y, out int z)
            { x = (i >> 8) & 15; y = (i >> 4) & 15; z = i & 15; }
            public RebuildSim(int[] g, bool[] p)
            {
                goal = g; prot = p;
                solid = new bool[4096]; mat = new int[4096];
                for (int i = 0; i < 4096; i++) solid[i] = true;
            }
            bool CubeEmpty(int x0, int y0, int z0, int b)
            {
                for (int x = x0; x < x0 + b; x++)
                    for (int y = y0; y < y0 + b; y++)
                        for (int z = z0; z < z0 + b; z++)
                            if (solid[Idx(x, y, z)]) return false;
                return true;
            }
            bool FindSource(int x, int y, int z, int b, out int sx, out int sy, out int sz)
            {
                for (int k = 0; k < 6; k++)
                {
                    int dx = Ax[k * 3], dy = Ax[k * 3 + 1], dz = Ax[k * 3 + 2];
                    int nx = x + dx * b, ny = y + dy * b, nz = z + dz * b;
                    if (nx < 0 || nx > 15 || ny < 0 || ny > 15 || nz < 0 || nz > 15) continue;
                    if (!solid[Idx(nx, ny, nz)]) continue;
                    sx = nx; sy = ny; sz = nz; return true;
                }
                sx = sy = sz = -1; return false;
            }
            bool HasSource(int x, int y, int z, int b)
            {
                for (int k = 0; k < 6; k++)
                {
                    int nx = x + Ax[k * 3] * b, ny = y + Ax[k * 3 + 1] * b, nz = z + Ax[k * 3 + 2] * b;
                    if (nx < 0 || nx > 15 || ny < 0 || ny > 15 || nz < 0 || nz > 15) continue;
                    if (solid[Idx(nx, ny, nz)]) return true;
                }
                return false;
            }
            void DoRemove(int x0, int y0, int z0, int b, bool cleanup)
            {
                if (invalid) return;
                int solidBefore = 0;
                for (int x = x0; x < x0 + b; x++)
                    for (int y = y0; y < y0 + b; y++)
                        for (int z = z0; z < z0 + b; z++)
                        {
                            int i = Idx(x, y, z);
                            if (prot[i]) { invalid = true; return; }
                            if (solid[i]) solidBefore++;
                        }
                if (solidBefore == 0 || Occ - solidBefore < 1) { invalid = true; return; }
                int occBefore = Occ;
                for (int x = x0; x < x0 + b; x++)
                    for (int y = y0; y < y0 + b; y++)
                        for (int z = z0; z < z0 + b; z++)
                        {
                            int i = Idx(x, y, z);
                            if (!solid[i]) continue;
                            if (mat[i] == 0) BaseSolid--;
                            solid[i] = false; mat[i] = 0;
                        }
                Occ -= solidBefore;
                Ops.Add(new RebuildPlanOp { IsRemove = true, IsCleanup = cleanup,
                    X = x0, Y = y0, Z = z0, Brush = b, Palette = 0,
                    SourceX = -1, SourceY = -1, SourceZ = -1, OccBefore = occBefore });
            }
            void DoAdd(int x0, int y0, int z0, int b, int matVal, bool support)
            {
                if (invalid) return;
                int volume = b * b * b;
                for (int x = x0; x < x0 + b; x++)
                    for (int y = y0; y < y0 + b; y++)
                        for (int z = z0; z < z0 + b; z++)
                        {
                            int i = Idx(x, y, z);
                            if (prot[i] || solid[i]) { invalid = true; return; }
                        }
                if (!FindSource(x0, y0, z0, b, out int sx, out int sy, out int sz))
                { invalid = true; return; }
                int occBefore = Occ;
                if (matVal == 0)
                {
                    int need = BaseSolid + volume;
                    if (need > BasePeak) BasePeak = need;
                    BaseSolid += volume;
                    if (support) SupportAdds++;
                }
                else
                {
                    if (!ColorVolume.TryGetValue((byte)matVal, out int v)) v = 0;
                    ColorVolume[(byte)matVal] = v + volume;
                }
                for (int x = x0; x < x0 + b; x++)
                    for (int y = y0; y < y0 + b; y++)
                        for (int z = z0; z < z0 + b; z++)
                        {
                            int i = Idx(x, y, z);
                            solid[i] = true; mat[i] = matVal;
                        }
                Occ += volume;
                Ops.Add(new RebuildPlanOp { IsRemove = false, IsCleanup = false,
                    X = x0, Y = y0, Z = z0, Brush = b, Palette = matVal,
                    SourceX = sx, SourceY = sy, SourceZ = sz, OccBefore = occBefore });
            }
            bool AddSupportPath(List<int> targetSources)
            {
                bool[] need = new bool[4096];
                for (int k = 0; k < targetSources.Count; k++)
                {
                    int i = targetSources[k];
                    if (!solid[i] && goal[i] < 0 && !prot[i]) need[i] = true;
                }
                bool anyNeed = false; for (int i = 0; i < 4096; i++) if (need[i]) { anyNeed = true; break; }
                if (!anyNeed) return false;
                int[] prev = new int[4096]; Array.Fill(prev, -2);
                var q = new Queue<int>();
                int found = -1;
                for (int i = 0; i < 4096; i++)
                {
                    if (solid[i] || goal[i] >= 0 || prot[i]) continue;
                    Xyz(i, out int x, out int y, out int z);
                    bool adj = false;
                    for (int k = 0; k < 6; k++)
                    {
                        int nx = x + Ax[k * 3], ny = y + Ax[k * 3 + 1], nz = z + Ax[k * 3 + 2];
                        if (nx < 0 || nx > 15 || ny < 0 || ny > 15 || nz < 0 || nz > 15) continue;
                        if (solid[Idx(nx, ny, nz)]) { adj = true; break; }
                    }
                    if (!adj) continue;
                    prev[i] = -1; q.Enqueue(i);
                    if (need[i]) { found = i; break; }
                }
                if (found < 0)
                {
                    while (q.Count > 0)
                    {
                        int cur = q.Dequeue();
                        if (need[cur]) { found = cur; break; }
                        Xyz(cur, out int x, out int y, out int z);
                        for (int k = 0; k < 6; k++)
                        {
                            int nx = x + Ax[k * 3], ny = y + Ax[k * 3 + 1], nz = z + Ax[k * 3 + 2];
                            if (nx < 0 || nx > 15 || ny < 0 || ny > 15 || nz < 0 || nz > 15) continue;
                            int ni = Idx(nx, ny, nz);
                            if (prev[ni] != -2 || solid[ni] || goal[ni] >= 0 || prot[ni]) continue;
                            prev[ni] = cur; q.Enqueue(ni);
                        }
                    }
                }
                if (found < 0) return false;
                var path = new List<int>();
                for (int cur = found; cur != -1; cur = prev[cur]) path.Add(cur);
                path.Reverse();
                for (int k = 0; k < path.Count; k++)
                {
                    Xyz(path[k], out int x, out int y, out int z);
                    DoAdd(x, y, z, 1, 0, true);
                    if (invalid) return false;
                }
                return true;
            }
            void PlanRoot(RebuildCube root, List<RebuildCube> rems, List<RebuildCube> adds)
            {
                if (invalid) return;
                if (rems.Count == 0)
                {
                    if (adds.Count != 0) invalid = true;
                    return;
                }
                bool hasProt = rems.Count > 0 && !(rems.Count == 1
                    && rems[0].X == root.X && rems[0].Y == root.Y && rems[0].Z == root.Z && rems[0].B == 8);
                if (!hasProt)
                {
                    if (!(rems.Count == 1 && rems[0].X == root.X && rems[0].Y == root.Y
                        && rems[0].Z == root.Z && rems[0].B == 8)) { invalid = true; return; }
                    int solidIn = 0;
                    for (int x = root.X; x < root.X + 8; x++)
                        for (int y = root.Y; y < root.Y + 8; y++)
                            for (int z = root.Z; z < root.Z + 8; z++)
                                if (solid[Idx(x, y, z)]) solidIn++;
                    if (Occ - solidIn < 1)
                    {
                        bool placed = false;
                        for (int k = 0; k < 6 && !placed; k++)
                        {
                            int dx = Ax[k * 3], dy = Ax[k * 3 + 1], dz = Ax[k * 3 + 2];
                            int nx = root.X + (dx > 0 ? 8 : dx < 0 ? -1 : 0);
                            int ny = root.Y + (dy > 0 ? 8 : dy < 0 ? -1 : 0);
                            int nz = root.Z + (dz > 0 ? 8 : dz < 0 ? -1 : 0);
                            if (nx < 0 || nx > 15 || ny < 0 || ny > 15 || nz < 0 || nz > 15) continue;
                            int i = Idx(nx, ny, nz);
                            if (solid[i] || goal[i] >= 0 || prot[i]) continue;
                            if (!HasSource(nx, ny, nz, 1)) continue;
                            DoAdd(nx, ny, nz, 1, 0, true);
                            placed = true;
                        }
                        if (!placed)
                        {
                            for (int i = 0; i < 4096; i++)
                            {
                                if (solid[i] || goal[i] >= 0 || prot[i]) continue;
                                Xyz(i, out int x, out int y, out int z);
                                if (!HasSource(x, y, z, 1)) continue;
                                DoAdd(x, y, z, 1, 0, true);
                                placed = true; break;
                            }
                        }
                        if (!placed || invalid) { invalid = true; return; }
                    }
                    foreach (var c in rems) { DoRemove(c.X, c.Y, c.Z, c.B, false); if (invalid) return; }
                }
                else
                {
                    var sorted = new List<RebuildCube>(rems);
                    sorted = sorted.OrderByDescending(c => c.B).ThenBy(c => c.X)
                        .ThenBy(c => c.Y).ThenBy(c => c.Z).ToList();
                    foreach (var c in sorted) { DoRemove(c.X, c.Y, c.Z, c.B, false); if (invalid) return; }
                }
                var remaining = adds.OrderByDescending(c => c.B).ThenBy(c => c.X)
                    .ThenBy(c => c.Y).ThenBy(c => c.Z).ToList();
                while (remaining.Count > 0)
                {
                    int picked = -1;
                    for (int k = 0; k < remaining.Count; k++)
                    {
                        var c = remaining[k];
                        if (HasSource(c.X, c.Y, c.Z, c.B) && CubeEmpty(c.X, c.Y, c.Z, c.B))
                        { picked = k; break; }
                    }
                    if (picked >= 0)
                    {
                        var c = remaining[picked];
                        remaining.RemoveAt(picked);
                        DoAdd(c.X, c.Y, c.Z, c.B, c.Mat, false);
                        if (invalid) return;
                        continue;
                    }
                    var targets = new List<int>();
                    foreach (var c in remaining)
                        for (int k = 0; k < 6; k++)
                        {
                            int nx = c.X + Ax[k * 3] * c.B, ny = c.Y + Ax[k * 3 + 1] * c.B,
                                nz = c.Z + Ax[k * 3 + 2] * c.B;
                            if (nx < 0 || nx > 15 || ny < 0 || ny > 15 || nz < 0 || nz > 15) continue;
                            targets.Add(Idx(nx, ny, nz));
                        }
                    if (!AddSupportPath(targets)) { invalid = true; return; }
                }
            }
            void CoverCleanup(int x0, int y0, int z0, int b, List<RebuildCube> outList)
            {
                bool hasGoal = false, anySolid = false;
                for (int x = x0; x < x0 + b; x++)
                    for (int y = y0; y < y0 + b; y++)
                        for (int z = z0; z < z0 + b; z++)
                        {
                            int i = Idx(x, y, z);
                            if (goal[i] >= 0) hasGoal = true;
                            if (solid[i]) anySolid = true;
                        }
                if (hasGoal)
                {
                    if (b == 1) return;
                    int h = b / 2;
                    for (int dx = 0; dx < b; dx += h)
                        for (int dy = 0; dy < b; dy += h)
                            for (int dz = 0; dz < b; dz += h)
                                CoverCleanup(x0 + dx, y0 + dy, z0 + dz, h, outList);
                    return;
                }
                if (!anySolid) return;
                outList.Add(new RebuildCube(x0, y0, z0, b, 0));
            }
            public void CleanupSupports()
            {
                if (invalid || SupportAdds == 0) return;
                var cover = new List<RebuildCube>();
                for (int x = 0; x < 16; x += 8)
                    for (int y = 0; y < 16; y += 8)
                        for (int z = 0; z < 16; z += 8)
                            CoverCleanup(x, y, z, 8, cover);
                cover = cover.OrderByDescending(c => c.B).ThenBy(c => c.X)
                    .ThenBy(c => c.Y).ThenBy(c => c.Z).ToList();
                foreach (var c in cover)
                {
                    DoRemove(c.X, c.Y, c.Z, c.B, true);
                    if (invalid) return;
                    SupportRemoves++;
                }
            }
            public void Plan(RebuildCube[] roots, int[] order, List<RebuildCube>[] adds,
                List<RebuildCube>[] rems)
            {
                for (int k = 0; k < order.Length && !invalid; k++)
                {
                    int ri = order[k];
                    PlanRoot(roots[ri], rems[ri], adds[ri]);
                }
                CleanupSupports();
            }
            public bool Valid => !invalid;
        }
        private static int RebuildIdx(int x, int y, int z) => (x << 8) | (y << 4) | z;
        private static void CollectRebuildAddCover(int[] goal, int x0, int y0, int z0, int b,
            List<RebuildCube> outList)
        {
            int v = goal[RebuildIdx(x0, y0, z0)];
            bool uniform = true;
            for (int x = x0; x < x0 + b && uniform; x++)
                for (int y = y0; y < y0 + b && uniform; y++)
                    for (int z = z0; z < z0 + b; z++)
                        if (goal[RebuildIdx(x, y, z)] != v) { uniform = false; break; }
            if (uniform)
            {
                if (v > 0) outList.Add(new RebuildCube(x0, y0, z0, b, v));
                return;
            }
            if (b == 1) return;
            int h = b / 2;
            for (int dx = 0; dx < b; dx += h)
                for (int dy = 0; dy < b; dy += h)
                    for (int dz = 0; dz < b; dz += h)
                        CollectRebuildAddCover(goal, x0 + dx, y0 + dy, z0 + dz, h, outList);
        }
        private static void CollectRebuildRemoves(bool[] prot, int x0, int y0, int z0, int b,
            List<RebuildCube> outList)
        {
            bool hasProt = false;
            for (int x = x0; x < x0 + b && !hasProt; x++)
                for (int y = y0; y < y0 + b && !hasProt; y++)
                    for (int z = z0; z < z0 + b; z++)
                        if (prot[RebuildIdx(x, y, z)]) { hasProt = true; break; }
            if (!hasProt) { outList.Add(new RebuildCube(x0, y0, z0, b, 0)); return; }
            if (b == 1) return;
            int h = b / 2;
            for (int dx = 0; dx < b; dx += h)
                for (int dy = 0; dy < b; dy += h)
                    for (int dz = 0; dz < b; dz += h)
                        CollectRebuildRemoves(prot, x0 + dx, y0 + dy, z0 + dz, h, outList);
        }
        private HashSet<byte> FreshBlockMappedIndices(BlockPos blockPos,
            HashSet<byte> mappedIndices)
        {
            if (mappedIndices == null || mappedIndices.Count == 0) return mappedIndices;
            int baseBlockId = 0;
            try
            {
                var baseBlock = capi.World.BlockAccessor.GetBlock(blockPos);
                if (baseBlock != null) baseBlockId = baseBlock.Id != 0 ? baseBlock.Id : baseBlock.BlockId;
            }
            catch { baseBlockId = 0; }
            if (baseBlockId <= 0) return mappedIndices;
            HashSet<byte> effective = null;
            foreach (byte c in mappedIndices)
            {
                if (TryResolvePaletteTarget(c, out int targetId, out bool mapped,
                        out bool unavailable)
                    && mapped && !unavailable && targetId == baseBlockId)
                {
                    if (effective == null)
                    {
                        effective = new HashSet<byte>();
                        foreach (byte cc in mappedIndices) effective.Add(cc);
                    }
                    effective.Remove(c);
                }
            }
            return effective ?? mappedIndices;
        }
        private static bool[] BuildFreshProtectedGoalMask(VoxelBlockData goalData,
            HashSet<byte> effectiveMapped)
        {
            if (goalData == null) return null;
            var prot = new bool[4096];
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        if (!goalData.Voxels[x, y, z]) continue;
                        byte c = goalData.MaterialIndex[x, y, z];
                        if (effectiveMapped == null || !effectiveMapped.Contains(c))
                            prot[RebuildIdx(x, y, z)] = true;
                    }
            return prot;
        }
        private bool TryBuildRebuildPlan(BlockPos blockPos, VoxelBlockData goalData,
            byte baseIdx, HashSet<byte> mappedIndices, byte[][] palette,
            out List<ChiselOperation> planOps, out RebuildPlanMeta meta)
        {
            planOps = null; meta = null;
            if (goalData == null || goalData.VoxelCount <= 0 || mappedIndices == null)
                return false;
            blockPaletteToMatIdx.TryGetValue(blockPos, out var blockMap);
            int baseBlockId = 0;
            try
            {
                var baseBlock = capi?.World.BlockAccessor.GetBlock(blockPos);
                if (baseBlock != null) baseBlockId = baseBlock.Id != 0 ? baseBlock.Id : baseBlock.BlockId;
            }
            catch { baseBlockId = 0; }
            int[] goal = new int[4096]; bool[] prot = new bool[4096];
            var used = new HashSet<byte>();
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        int i = RebuildIdx(x, y, z);
                        if (!goalData.Voxels[x, y, z]) { goal[i] = -1; continue; }
                        byte c = goalData.MaterialIndex[x, y, z];
                        if (mappedIndices.Contains(c))
                        {
                            if (c == 0) return false;
                            if (baseBlockId > 0
                                && !TryResolvePaletteTarget(c, out _, out _, out _))
                                return false;
                            used.Add(c);
                            goal[i] = c;
                        }
                        else { goal[i] = 0; prot[i] = true; }
                    }
            if (used.Count > 15) return false;
            if (used.Count > 0)
            {
                if (blockMap == null || blockMap.Count == 0) return false;
                foreach (byte c in used) if (!blockMap.ContainsKey(c)) return false;
            }
            var roots = new RebuildCube[8];
            int ri = 0;
            for (int x = 0; x < 16; x += 8)
                for (int y = 0; y < 16; y += 8)
                    for (int z = 0; z < 16; z += 8)
                        roots[ri++] = new RebuildCube(x, y, z, 8, 0);
            var adds = new List<RebuildCube>[8];
            var rems = new List<RebuildCube>[8];
            for (int k = 0; k < 8; k++)
            {
                adds[k] = new List<RebuildCube>();
                rems[k] = new List<RebuildCube>();
                CollectRebuildAddCover(goal, roots[k].X, roots[k].Y, roots[k].Z, 8, adds[k]);
                CollectRebuildRemoves(prot, roots[k].X, roots[k].Y, roots[k].Z, 8, rems[k]);
            }
            int[][] orders = BuildRebuildRootOrders(roots);
            RebuildSim best = null;
            long bestCount = long.MaxValue, bestSupports = long.MaxValue, bestSupportAdds = long.MaxValue;
            foreach (var order in orders)
            {
                var sim = new RebuildSim(goal, prot);
                sim.Plan(roots, order, adds, rems);
                if (!sim.Valid) continue;
                long count = sim.Ops.Count;
                long supports = sim.SupportAdds + sim.SupportRemoves;
                long supportAdds = sim.SupportAdds;
                bool better = best == null || count < bestCount
                    || (count == bestCount && (supports < bestSupports
                        || (supports == bestSupports && supportAdds < bestSupportAdds)));
                if (better)
                {
                    best = sim; bestCount = count; bestSupports = supports; bestSupportAdds = supportAdds;
                }
            }
            if (best == null) return false;
            bool[] allRej = new bool[4096]; Array.Fill(allRej, true);
            int worstOcc = 4096;
            bool[] critical = new bool[best.Ops.Count];
            for (int j = 0; j < best.Ops.Count; j++)
            {
                var po = best.Ops[j];
                if (!po.IsRemove) continue;
                int cnt = 0;
                for (int x = po.X; x < po.X + po.Brush; x++)
                    for (int y = po.Y; y < po.Y + po.Brush; y++)
                        for (int z = po.Z; z < po.Z + po.Brush; z++)
                        {
                            int i = RebuildIdx(x, y, z);
                            if (allRej[i]) { allRej[i] = false; cnt++; }
                        }
                if (cnt > 0)
                {
                    if (worstOcc - cnt < 1) critical[j] = true;
                    worstOcc -= cnt;
                }
            }
            int[][] criticalColored = null;
            if (critical.Any(x => x))
            {
                criticalColored = new int[best.Ops.Count][];
                bool[] rsolid = new bool[4096]; int[] rmat = new int[4096];
                for (int i = 0; i < 4096; i++) rsolid[i] = true;
                for (int j = 0; j < best.Ops.Count; j++)
                {
                    var po = best.Ops[j];
                    int x1 = po.X + po.Brush, y1 = po.Y + po.Brush, z1 = po.Z + po.Brush;
                    if (po.IsRemove && critical[j])
                    {
                        var cells = new List<int>();
                        for (int x = 0; x < 16; x++)
                            for (int y = 0; y < 16; y++)
                                for (int z = 0; z < 16; z++)
                                {
                                    int i = RebuildIdx(x, y, z);
                                    if (!rsolid[i] || rmat[i] <= 0) continue;
                                    if (x >= po.X && x < x1 && y >= po.Y && y < y1
                                        && z >= po.Z && z < z1) continue;
                                    cells.Add((i << 8) | rmat[i]);
                                }
                        if (cells.Count == 0) return false;
                        criticalColored[j] = cells.ToArray();
                    }
                    for (int x = po.X; x < x1; x++)
                        for (int y = po.Y; y < y1; y++)
                            for (int z = po.Z; z < z1; z++)
                            {
                                int i = RebuildIdx(x, y, z);
                                if (po.IsRemove) { rsolid[i] = false; rmat[i] = 0; }
                                else { rsolid[i] = true; rmat[i] = po.Palette; }
                            }
                }
            }
            planOps = new List<ChiselOperation>(best.Ops.Count);
            for (int j = 0; j < best.Ops.Count; j++)
            {
                var po = best.Ops[j];
                bool support = !po.IsRemove && po.Palette == 0;
                var co = new ChiselOperation(blockPos, po.X, po.Y, po.Z, po.Brush,
                    po.IsRemove, (byte)po.Palette, support);
                co.TargetX = -1; co.TargetY = -1; co.TargetZ = -1; co.TargetPalette = 0;
                co.IsRebuild = true;
                if (po.IsCleanup) co.RebuildCleanup = true;
                if (!po.IsRemove)
                {
                    co.SourceX = po.SourceX; co.SourceY = po.SourceY; co.SourceZ = po.SourceZ;
                }
                if (po.IsRemove && critical[j])
                {
                    co.RebuildCriticalRemove = true;
                    co.RebuildExpectedOcc = po.OccBefore;
                    co.RebuildExpectedColored = criticalColored[j];
                }
                planOps.Add(co);
            }
            meta = new RebuildPlanMeta { BasePeak = best.BasePeak };
            foreach (var kv in best.ColorVolume) meta.ColorVolume[kv.Key] = kv.Value;
            return true;
        }
        private static int[][] BuildRebuildRootOrders(RebuildCube[] roots)
        {
            int RX(int i) => roots[i].X;
            int RY(int i) => roots[i].Y;
            int RZ(int i) => roots[i].Z;
            var all = new int[] { 0, 1, 2, 3, 4, 5, 6, 7 };
            var list = new List<int[]>();
            var baseOrder = all.OrderBy(RY).ThenBy(RX).ThenBy(RZ).ToArray();
            list.Add(baseOrder);
            list.Add(baseOrder.Reverse().ToArray());
            int[][] perms = { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 },
                new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } };
            foreach (var perm in perms)
            {
                var asc = all.OrderBy(i => perm[0] == 0 ? RX(i) : perm[0] == 1 ? RY(i) : RZ(i))
                    .ThenBy(i => perm[1] == 0 ? RX(i) : perm[1] == 1 ? RY(i) : RZ(i))
                    .ThenBy(i => perm[2] == 0 ? RX(i) : perm[2] == 1 ? RY(i) : RZ(i)).ToArray();
                list.Add(asc);
                var desc = all.OrderByDescending(i => perm[0] == 0 ? RX(i) : perm[0] == 1 ? RY(i) : RZ(i))
                    .ThenByDescending(i => perm[1] == 0 ? RX(i) : perm[1] == 1 ? RY(i) : RZ(i))
                    .ThenByDescending(i => perm[2] == 0 ? RX(i) : perm[2] == 1 ? RY(i) : RZ(i)).ToArray();
                list.Add(desc);
            }
            int[] snakeCoords = { 0, 0, 0, 8, 0, 0, 8, 8, 0, 0, 8, 0, 0, 8, 8, 8, 8, 8, 8, 0, 8, 0, 0, 8 };
            var snake = new int[8];
            for (int s = 0; s < 8; s++)
            {
                int sx = snakeCoords[s * 3], sy = snakeCoords[s * 3 + 1], sz = snakeCoords[s * 3 + 2];
                for (int k = 0; k < 8; k++)
                    if (roots[k].X == sx && roots[k].Y == sy && roots[k].Z == sz) { snake[s] = k; break; }
            }
            list.Add(snake);
            return list.ToArray();
        }


        private bool CheckRebuildCriticalReady(ChiselOperation op)
        {
            var expected = op.RebuildExpectedColored;
            if (expected == null || expected.Length == 0) return false;
            var be = GetFreshChiselBE(op.Block);
            if (be == null) return false;
            var ids = be.BlockIds;
            if (!HasBaseSlot(ids)) return false;
            BoolArray16x16x16 vox;
            byte[,,] mats;
            try { be.ConvertToVoxels(out vox, out mats); }
            catch { return false; }
            if (vox == null || mats == null) return false;
            int x1 = op.X + op.BrushSize, y1 = op.Y + op.BrushSize, z1 = op.Z + op.BrushSize;
            for (int k = 0; k < expected.Length; k++)
            {
                int packed = expected[k];
                int i = packed >> 8, matVal = packed & 255;
                if (matVal <= 0) return false;
                int x = (i >> 8) & 15, y = (i >> 4) & 15, z = i & 15;
                if (x >= op.X && x < x1 && y >= op.Y && y < y1 && z >= op.Z && z < z1)
                    return false;
                if (!TryResolvePaletteTarget((byte)matVal, out int targetId, out bool mapped,
                        out bool unavailable) || !mapped || unavailable || targetId == 0)
                    return false;
                if (!TryFindSlot(ids, targetId, out int slot)) return false;
                if (!vox[x, y, z] || mats[x, y, z] != slot) return false;
            }
            return true;
        }
        private bool CheckRebuildPreflight(BlockPos block, out int waitKind)
        {
            waitKind = MAT_WAIT_UNAVAILABLE;
            if (!rebuildMeta.TryGetValue(block, out var meta)) return true;
            var be = GetFreshChiselBE(block);
            if (be == null) return false;
            BoolArray16x16x16 vox;
            byte[,,] mats;
            try { be.ConvertToVoxels(out vox, out mats); }
            catch { return false; }
            if (vox == null || mats == null) return false;
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        if (!vox[x, y, z] || mats[x, y, z] != 0)
                        {
                            waitKind = MAT_WAIT_REBUILD;
                            return false;
                        }
            var ids = be.BlockIds;
            var avail = be.AvailMaterialQuantities;
            if (!HasBaseSlot(ids) || avail == null || avail.Length == 0)
            {
                waitKind = MAT_WAIT_UNAVAILABLE;
                return false;
            }
            int baseReq = meta.BasePeak;
            var colorReq = new Dictionary<int, int>();
            foreach (var kv in meta.ColorVolume)
            {
                if (!TryResolvePaletteTarget(kv.Key, out int targetId, out bool mapped,
                        out bool unavailable))
                {
                    waitKind = MAT_WAIT_UNAVAILABLE;
                    return false;
                }
                if (!mapped || unavailable || targetId == 0)
                {
                    waitKind = MAT_WAIT_UNAVAILABLE;
                    return false;
                }
                if (targetId == ids[0])
                {
                    // Base-ID colours are protected during planning; reaching
                    // here means the plan predates that observation.
                    waitKind = MAT_WAIT_UNAVAILABLE;
                    return false;
                }
                if (!colorReq.TryGetValue(targetId, out int req)) req = 0;
                colorReq[targetId] = req + kv.Value;
            }
            foreach (var kv in colorReq)
            {
                if (!TryFindSlot(ids, kv.Key, out int slot) || slot <= 0)
                {
                    waitKind = MAT_WAIT_UNAVAILABLE;
                    return false;
                }
                if (slot >= avail.Length)
                {
                    waitKind = MAT_WAIT_STOCK;
                    return false;
                }
                int reserved = ReservedStockVolume(block, kv.Key);
                if (kv.Value + reserved > avail[slot])
                {
                    diagV4StockWait++;
                    waitKind = MAT_WAIT_STOCK;
                    return false;
                }
            }
            if (baseReq > 0)
            {
                if (avail.Length <= 0)
                {
                    waitKind = MAT_WAIT_STOCK;
                    return false;
                }
                int baseReserved = ReservedStockVolume(block, ids[0]);
                if (baseReq + baseReserved > avail[0])
                {
                    diagV4StockWait++;
                    waitKind = MAT_WAIT_STOCK;
                    return false;
                }
            }
            return true;
        }
        private bool ObservedRebuildGoal(BlockPos block, BlockEntityMicroBlock be,
            out BoolArray16x16x16 vox, out byte[,,] mats)
        {
            vox = null; mats = null;
            if (be == null) return false;
            VoxelBlockData goalData;
            if (goalBlocksCache != null) goalBlocksCache.TryGetValue(block, out goalData);
            else goalData = null;
            if (goalData == null)
            {
                var src = myVox?.GetVoxelBlocks();
                if (src != null) src.TryGetValue(block, out goalData);
            }
            if (goalData == null) return false;
            try { be.ConvertToVoxels(out vox, out mats); }
            catch { return false; }
            if (vox == null || mats == null) return false;
            var ids = be.BlockIds;
            if (!HasBaseSlot(ids)) return false;
            var blockMap = blockPaletteToMatIdx.TryGetValue(block, out var bm) ? bm : null;
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        if (!goalData.Voxels[x, y, z]) continue;
                        if (!vox[x, y, z]) return false;
                        byte color = goalData.MaterialIndex[x, y, z];
                        bool mappedGoal = blockMap != null && blockMap.ContainsKey(color);
                        if (!mappedGoal)
                        {
                            if (mats[x, y, z] != 0) return false;
                            continue;
                        }
                        if (!TryResolvePaletteTarget(color, out int targetId, out bool mapped,
                                out bool unavailable))
                            return false;
                        if (unavailable) return false;
                        int expectedSlot = 0;
                        if (mapped)
                        {
                            if (targetId == 0) return false;
                            if (!TryFindSlot(ids, targetId, out expectedSlot)) return false;
                        }
                        if (mats[x, y, z] != expectedSlot) return false;
                    }
            return true;
        }
        // -1 = bounded wait expired (abort preserving supports/checkpoint),
        // 0 = removed/skipped (no send), 1 = ready to send REMOVE, 2 = defer wait.
        private int StepRebuildCleanup(ChiselOperation op, long now, out bool ready,
            out string abortReason)
        {
            ready = false; abortReason = null;
            var be = GetFreshChiselBE(op.Block);
            if (be == null)
            {
                if (WaitThenMaybeAbort(op.Block, REBUILD_CLEANUP_WAIT_KEY, MAT_WAIT_REBUILD, now,
                        out abortReason))
                {
                    diagV4CleanupTimeout++;
                    return -1;
                }
                return 2;
            }
            if (!ObservedRebuildGoal(op.Block, be, out var vox, out var mats))
            {
                if (WaitThenMaybeAbort(op.Block, REBUILD_CLEANUP_WAIT_KEY, MAT_WAIT_REBUILD, now,
                        out abortReason))
                {
                    diagV4CleanupTimeout++;
                    return -1;
                }
                return 2;
            }
            bool any = false;
            for (int x = op.X; x < op.X + op.BrushSize && !any; x++)
                for (int y = op.Y; y < op.Y + op.BrushSize && !any; y++)
                    for (int z = op.Z; z < op.Z + op.BrushSize; z++)
                        if (vox[x, y, z]) { any = true; break; }
            if (!any)
            {
                operationQueue.RemoveAt(currentIndex);
                return 0;
            }
            ClearMaterialWait(op.Block, REBUILD_CLEANUP_WAIT_KEY);
            ready = true;
            return 1;
        }

        // A count-only planner has no queues. Both paths compare the complete standard
        // plan (including deferred removes) against the same validated rebuild.
        private int PlanFreshBlock(BlockPos pos, VoxelBlockData data, byte baseIdx,
            HashSet<byte> mapped, bool[,,] currentState = null, HashSet<byte> blockColors = null)
        {
            var freshMapped = capi != null && mapped != null && mapped.Count > 0
                ? FreshBlockMappedIndices(pos, mapped) : mapped;
            var protectedGoal = freshMapped != null ? BuildFreshProtectedGoalMask(data, freshMapped) : null;
            int start = operationQueue?.Count ?? 0;
            int deferredStart = deferredOps?.Count ?? 0;
            int count;
            if (operationQueue == null)
            {
                CountingOpSink ops = default, deferred = default;
                ComputeBlockOps(pos, data, ref ops, ref deferred, baseIdx, freshMapped,
                    myVox.Palette, currentState, blockColors, !suppressGroupedSwaps, protectedGoal);
                count = ops.Count + deferred.Count;
            }
            else
            {
                var ops = new ListOpSink(operationQueue);
                var deferred = new ListOpSink(deferredOps);
                ComputeBlockOps(pos, data, ref ops, ref deferred, baseIdx, freshMapped,
                    myVox.Palette, currentState, blockColors, !suppressGroupedSwaps, protectedGoal);
                count = operationQueue.Count - start + deferredOps.Count - deferredStart;
            }
            if (count == 0 || suppressGroupedSwaps || mapped == null || mapped.Count == 0
                || !TryBuildRebuildPlan(pos, data, baseIdx, freshMapped, myVox.Palette,
                    out var rebuildOps, out var meta) || rebuildOps.Count >= count)
                return count;

            if (operationQueue != null)
            {
                operationQueue.RemoveRange(start, operationQueue.Count - start);
                deferredOps.RemoveRange(deferredStart, deferredOps.Count - deferredStart);
                operationQueue.AddRange(rebuildOps);
                rebuildMeta[pos] = meta;
            }
            return rebuildOps.Count;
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
            rebuildMeta.Clear();
            rebuildPreflightPassed.Clear();

            var voxelBlocks = PlanningBlocks();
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

            var mapped = FreshPalette(out byte baseIdx);
            byte[][] palette = myVox.Palette;
            bool y15Sp = false;
            try { y15Sp = capi != null && capi.IsSinglePlayer; } catch { y15Sp = false; }
            var y15 = y15Sp ? new QueueY15Reorderer() : null;
            foreach (var kvp in sortedBlocks)
            {
                int blockStart = operationQueue.Count;
                int deferredBefore = deferredOps.Count;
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
                    AppendDiffOpsForBlock(kvp.Key, kvp.Value, existing, palette, operationQueue, out _);
                }
                else
                {
                    PlanFreshBlock(kvp.Key, kvp.Value, baseIdx, mapped);
                }
                if (y15 != null)
                {
                    if (deferredOps.Count != deferredBefore) y15.NoteDeferredBlock();
                    else y15.ReorderBlock(operationQueue, blockStart, operationQueue.Count, kvp.Key);
                }
            }

            // Append deferred operations (single-voxel removes delayed to preserve block existence)
            operationQueue.AddRange(deferredOps);
            diagDeferredRemoves = deferredOps.Count;
            deferredOps = null;
            if (y15 != null)
            {
                DiagLog("event=y15 state=on conn=SP blocks=" + y15.Blocks
                    + " movedBlocks=" + y15.MovedBlocks + " ops=" + y15.Ops
                    + " moved=" + y15.Moved + " edges=" + y15.Edges
                    + " fallback=" + (y15.FallbackDeferred + y15.FallbackInvalid + y15.FallbackCycle)
                    + " fbDeferred=" + y15.FallbackDeferred + " fbInvalid=" + y15.FallbackInvalid
                    + " fbCycle=" + y15.FallbackCycle
                    + " skipped=" + (y15.SkipMaterialRemove + y15.SkipMixed + y15.SkipNonRebuild)
                    + " skipMatRemove=" + y15.SkipMaterialRemove
                    + " skipMixed=" + y15.SkipMixed
                    + " skipNonRebuild=" + y15.SkipNonRebuild);
            }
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
                if (capi.World.BlockAccessor.GetBlockEntity(blockPos) is BlockEntityMicroBlock existing)
                {
                    AppendDiffOpsForBlock(blockPos, data, existing,
                        myVox.Palette, operationQueue, out _);
                    continue;
                }
                HashSet<byte> carveAllowed = null;
                if (blockPaletteToMatIdx.TryGetValue(blockPos, out var carveMap)
                    && carveMap != null && carveMap.Count > 0)
                    carveAllowed = new HashSet<byte>(carveMap.Keys);
                var carveMapping = ActiveMapping;
                int anchorX = -1, anchorY = -1, anchorZ = -1;
                if (data.VoxelCount == 4096)
                {
                    // No non-model cell exists to survive carving, so keep one
                    // original goal cell untouched until verification observes
                    // the actual post-main state before swapping it.
                    for (int x = 0; anchorX < 0 && x < 16; x++)
                        for (int y = 0; anchorX < 0 && y < 16; y++)
                            for (int z = 0; anchorX < 0 && z < 16; z++)
                                if (data.Voxels[x, y, z])
                                { anchorX = x; anchorY = y; anchorZ = z; }
                }
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 16; y++)
                        for (int z = 0; z < 16; z++)
                        {
                            if (!data.Voxels[x, y, z]) continue;
                            if (x == anchorX && y == anchorY && z == anchorZ) continue;
                            byte palette = data.MaterialIndex[x, y, z];
                            if (carveAllowed != null && carveMapping != null
                                && carveMapping.TryGet(palette, out _)
                                && !carveAllowed.Contains(palette))
                                palette = NearestAllowedPaletteIdx(
                                    palette, carveAllowed, myVox.Palette);

                            // REMOVE the base voxel sitting at this position.
                            // PaletteIdx is irrelevant for REMOVE — the server
                            // reads only the position + isRemove flag.
                            var carveRemove = new ChiselOperation(
                                blockPos, x, y, z, 1, isRemove: true, paletteIdx: palette);
                            carveRemove.MaterialRemove = true;
                            operationQueue.Add(carveRemove);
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

        private interface IChiselOpSink
        {
            void Add(ChiselOperation op);
        }

        private struct ListOpSink : IChiselOpSink
        {
            private readonly List<ChiselOperation> list;
            public ListOpSink(List<ChiselOperation> list) => this.list = list;
            public void Add(ChiselOperation op) => list.Add(op);
        }

        private struct CountingOpSink : IChiselOpSink
        {
            public int Count;
            public void Add(ChiselOperation op) => Count++;
        }

        private static bool TryFindMappedGoalSpare(VoxelBlockData goalData,
            HashSet<byte> mappedIndices, out int sx, out int sy, out int sz)
        {
            sx = sy = sz = -1;
            if (goalData == null || goalData.VoxelCount == 0 || goalData.VoxelCount >= 4096
                || mappedIndices == null || mappedIndices.Count == 0)
                return false;
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        if (!goalData.Voxels[x, y, z]
                            || !mappedIndices.Contains(goalData.MaterialIndex[x, y, z]))
                            continue;
                        int candY = y > 0 ? y - 1 : 1;
                        if (!goalData.Voxels[x, candY, z])
                        {
                            sx = x; sy = candY; sz = z;
                            return true;
                        }
                        for (int i = 0; i < FacingCandidates.GetLength(0); i++)
                        {
                            int cx = x + FacingCandidates[i, 0];
                            int cy = y + FacingCandidates[i, 1];
                            int cz = z + FacingCandidates[i, 2];
                            if (cx >= 0 && cx < 16 && cy >= 0 && cy < 16 && cz >= 0 && cz < 16
                                && !goalData.Voxels[cx, cy, cz])
                            {
                                sx = cx; sy = cy; sz = cz;
                                return true;
                            }
                        }
                        for (int fx = 0; fx < 16; fx++)
                            for (int fy = 0; fy < 16; fy++)
                                for (int fz = 0; fz < 16; fz++)
                                    if (!goalData.Voxels[fx, fy, fz])
                                    {
                                        sx = fx; sy = fy; sz = fz;
                                        return true;
                                    }
                        return false;
                    }
            return false;
        }

        private static bool TryFindFirstGoalVoxel(VoxelBlockData goalData,
            out int gx, out int gy, out int gz)
        {
            gx = gy = gz = -1;
            if (goalData == null) return false;
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        if (goalData.Voxels[x, y, z])
                        { gx = x; gy = y; gz = z; return true; }
            return false;
        }

        private static void ComputeBlockOps<TSink>(BlockPos blockPos, VoxelBlockData goalData,
            ref TSink ops, ref TSink deferred,
            byte baseIdx = 0, HashSet<byte> mappedIndices = null,
            byte[][] palette = null,
            bool[,,] currentStateWorkspace = null,
            HashSet<byte> blockColorsWorkspace = null,
            bool groupSwaps = false,
            bool[] protectedCells = null)
            where TSink : struct, IChiselOpSink
        {
            // Count how many voxels the goal has (we need to keep these)
            int goalVoxelCount = goalData.VoxelCount;
            if (goalVoxelCount == 0) return;     // Should not happen (filtered earlier)

            // Preserve one original solid cell through the entire main queue.
            // Prefer an existing non-goal base cell; a full mapped goal has none,
            // so protect a goal voxel and defer its recolor to verification,
            // which observes the actual post-main occupancy before swapping it.
            int anchorX = -1, anchorY = -1, anchorZ = -1;
            bool skipAnchorColoring = false;
            if (mappedIndices != null && mappedIndices.Count > 0
                && TryFindMappedGoalSpare(goalData, mappedIndices,
                    out anchorX, out anchorY, out anchorZ))
            {
                // Existing non-goal base cell anchor; ProcessSubBlock keeps it intact.
            }
            else if (TryFindFirstGoalVoxel(goalData,
                out anchorX, out anchorY, out anchorZ))
            {
                skipAnchorColoring = mappedIndices != null && mappedIndices.Count > 0;
            }

            if (goalVoxelCount == 4096)
            {
                // Full block — add coloring if needed (except the deferred anchor)
                AppendColoringOps(blockPos, goalData, ref ops, baseIdx, mappedIndices, palette,
                    blockColorsWorkspace,
                    skipAnchorColoring ? anchorX : -1,
                    skipAnchorColoring ? anchorY : -1,
                    skipAnchorColoring ? anchorZ : -1, groupSwaps);
                return;
            }

            // Working copy: tracks what's been "processed" so far
            // Start with all 4096 voxels filled (solid block), goal = model voxels
            bool[,,] currentState = currentStateWorkspace ?? new bool[16, 16, 16];
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        currentState[x, y, z] = true; // solid block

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
                                x, y, z, brushSize, ref remainingSolid, ref ops, ref deferred,
                                allowRebuild, anchorX, anchorY, anchorZ, protectedCells);
                        }
            }

            // After REMOVE-based carving, add coloring ops for voxels that should be a specific color
            AppendColoringOps(blockPos, goalData, ref ops, baseIdx, mappedIndices, palette,
                blockColorsWorkspace,
                skipAnchorColoring ? anchorX : -1,
                skipAnchorColoring ? anchorY : -1,
                skipAnchorColoring ? anchorZ : -1, groupSwaps);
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
        private static void AppendColoringOps<TSink>(BlockPos blockPos, VoxelBlockData goalData,
            ref TSink ops, byte baseIdx, HashSet<byte> mappedIndices,
            byte[][] palette, HashSet<byte> blockColorsWorkspace = null,
            int skipX = -1, int skipY = -1, int skipZ = -1, bool groupSwaps = false)
            where TSink : struct, IChiselOpSink
        {
            if (mappedIndices == null || mappedIndices.Count == 0) return;

            // Collect distinct non-base colors actually used in this block
            var blockColors = blockColorsWorkspace ?? new HashSet<byte>();
            blockColors.Clear();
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

            if (groupSwaps)
            {
                // Group disposable swaps by brush within the block so tool-mode
                // changes stay bounded (8->4->2->1) instead of interleaving.
                var buckets = new List<ChiselOperation>[4];
                for (int i = 0; i < buckets.Length; i++)
                    buckets[i] = new List<ChiselOperation>();
                for (int bx = 0; bx < 16; bx += 8)
                    for (int by = 0; by < 16; by += 8)
                        for (int bz = 0; bz < 16; bz += 8)
                            AppendRecolorCube(blockPos, goalData, bx, by, bz, 8,
                                baseIdx, allowedColors, remap, goalData.VoxelCount,
                                buckets, skipX, skipY, skipZ);
                for (int i = 0; i < buckets.Length; i++)
                    for (int j = 0; j < buckets[i].Count; j++)
                        ops.Add(buckets[i][j]);
                return;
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
                        if (x == skipX && y == skipY && z == skipZ) continue;
                        // REMOVE then ADD with the (possibly remapped) coloured material
                        var swapRemove = new ChiselOperation(blockPos, x, y, z, 1, true, tgt);
                        swapRemove.MaterialRemove = true;
                        ops.Add(swapRemove);
                        ops.Add(new ChiselOperation(blockPos, x, y, z, 1, false, tgt));
                    }
        }

        private static bool TryResolveColor(byte raw, byte baseIdx, HashSet<byte> allowed,
            Dictionary<byte, byte> remap, out byte tgt)
        {
            tgt = raw;
            if (raw == baseIdx) return false;
            if (allowed.Contains(raw)) return true;
            return remap != null && remap.TryGetValue(raw, out tgt);
        }

        private static bool TryUniformCubeTarget(VoxelBlockData goalData,
            int x, int y, int z, int size, byte baseIdx, HashSet<byte> allowed,
            Dictionary<byte, byte> remap, int skipX, int skipY, int skipZ, out byte target)
        {
            target = 0;
            bool any = false;
            for (int i = x; i < x + size; i++)
                for (int j = y; j < y + size; j++)
                    for (int k = z; k < z + size; k++)
                    {
                        if (i == skipX && j == skipY && k == skipZ) return false;
                        if (!goalData.Voxels[i, j, k]) return false;
                        if (!TryResolveColor(goalData.MaterialIndex[i, j, k], baseIdx,
                            allowed, remap, out byte t)) return false;
                        if (!any) { target = t; any = true; }
                        else if (t != target) return false;
                    }
            return any;
        }

        private static int RecolorBucketIndex(int brushSize)
            => brushSize == 8 ? 0 : brushSize == 4 ? 1 : brushSize == 2 ? 2 : 3;

        private static void AppendRecolorCube(BlockPos blockPos, VoxelBlockData goalData,
            int x, int y, int z, int size, byte baseIdx, HashSet<byte> allowed,
            Dictionary<byte, byte> remap, int goalVoxelCount,
            List<ChiselOperation>[] buckets, int skipX, int skipY, int skipZ)
        {
            bool uniform = TryUniformCubeTarget(goalData, x, y, z, size,
                baseIdx, allowed, remap, skipX, skipY, skipZ, out byte target);
            if (uniform && size > 1)
            {
                int volume = size * size * size;
                // A grouped REMOVE must leave the anchor / other goal voxels
                // in place and be placeable by the server's brush offset.
                if (goalVoxelCount > volume
                    && ComputeBrushAddPacketPlacement(x, y, z, size,
                        out _, out _, out _, out _))
                {
                    var bucket = buckets[RecolorBucketIndex(size)];
                    var rem = new ChiselOperation(blockPos, x, y, z, size, true, target);
                    rem.MaterialRemove = true;
                    bucket.Add(rem);
                    bucket.Add(new ChiselOperation(blockPos, x, y, z, size, false, target));
                    return;
                }
            }
            if (size == 1)
            {
                if (!uniform) return;
                var bucket = buckets[RecolorBucketIndex(1)];
                var rem = new ChiselOperation(blockPos, x, y, z, 1, true, target);
                rem.MaterialRemove = true;
                bucket.Add(rem);
                bucket.Add(new ChiselOperation(blockPos, x, y, z, 1, false, target));
                return;
            }
            int half = size / 2;
            for (int dx = 0; dx < 2; dx++)
                for (int dy = 0; dy < 2; dy++)
                    for (int dz = 0; dz < 2; dz++)
                        AppendRecolorCube(blockPos, goalData, x + dx * half,
                            y + dy * half, z + dz * half, half, baseIdx, allowed,
                            remap, goalVoxelCount, buckets, skipX, skipY, skipZ);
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
        private static void ProcessSubBlock<TSink>(BlockPos blockPos, VoxelBlockData goalData,
            bool[,,] currentState, int sx, int sy, int sz, int brushSize,
            ref int remainingSolid, ref TSink ops, ref TSink deferred,
            bool allowRebuild, int anchorX = -1, int anchorY = -1, int anchorZ = -1,
            bool[] protectedCells = null)
            where TSink : struct, IChiselOpSink
        {
            int volume = brushSize * brushSize * brushSize;

            // Count how many voxels in this region are currently solid
            int currentCount = 0;
            // Count how many of those should be KEPT (exist in goal or anchor)
            int goalCount = 0;
            bool regionHasProtected = false;
            bool hasAnchor = anchorX >= 0;
            bool IsKept(int x, int y, int z) => goalData.Voxels[x, y, z]
                || (hasAnchor && x == anchorX && y == anchorY && z == anchorZ);
            bool regionHasAnchor = hasAnchor
                && anchorX >= sx && anchorX < sx + brushSize
                && anchorY >= sy && anchorY < sy + brushSize
                && anchorZ >= sz && anchorZ < sz + brushSize;

            for (int dx = 0; dx < brushSize; dx++)
                for (int dy = 0; dy < brushSize; dy++)
                    for (int dz = 0; dz < brushSize; dz++)
                    {
                        int x = sx + dx, y = sy + dy, z = sz + dz;
                        if (currentState[x, y, z]) currentCount++;
                        if (IsKept(x, y, z)) goalCount++;
                        if (protectedCells != null && protectedCells[RebuildIdx(x, y, z)])
                            regionHasProtected = true;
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
                && goalCount < volume / 3 && remainingSolid - volume > 0
                && !regionHasAnchor && !regionHasProtected)
            {
                // Step 1: Remove entire region with big brush
                ops.Add(new ChiselOperation(blockPos, sx, sy, sz, brushSize, true));

                // Step 2: Add back goal voxels individually (brush size 1)
                for (int dx = 0; dx < brushSize; dx++)
                    for (int dy = 0; dy < brushSize; dy++)
                        for (int dz = 0; dz < brushSize; dz++)
                        {
                            int x = sx + dx, y = sy + dy, z = sz + dz;
                            bool goalVox = goalData.Voxels[x, y, z];
                            if (goalVox)
                                ops.Add(new ChiselOperation(blockPos, x, y, z, 1, false));
                        }

                // Update working state to match goal (plus retained spare)
                for (int dx = 0; dx < brushSize; dx++)
                    for (int dy = 0; dy < brushSize; dy++)
                        for (int dz = 0; dz < brushSize; dz++)
                            currentState[sx + dx, sy + dy, sz + dz] = IsKept(sx + dx, sy + dy, sz + dz);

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

        private bool ServicePendingDiffMaterials(long now, out bool reachBlocked)
        {
            reachBlocked = false;
            if (pendingDiffMaterialBlocks.Count == 0) return true;
            var pendingPositions = pendingDiffMaterialBlocks
                .OrderBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.Z).ToList();
            var voxelBlocks = PlanningBlocks();
            operationQueue ??= new List<ChiselOperation>();
            foreach (var pendingPos in pendingPositions)
            {
                if (!CanStartMaterialTransaction()) break;
                if (!pendingDiffMaterialBlocks.Contains(pendingPos)) continue;
                if (!IsBlockInReach(pendingPos))
                {
                    reachBlocked = true;
                    continue;
                }
                if (!EnsureMaterialsForBlock(pendingPos))
                {
                    if (lastEnsureBudgetBlocked || !CanStartMaterialTransaction()) break;
                    if (WaitThenMaybeAbort(pendingPos, lastEnsureWaitKey,
                            lastEnsureWaitKind, now, out string abortReason))
                    {
                        diagAbortReason = abortReason;
                        SetReachBlocked(false);
                        AbortIncomplete(pendingPos);
                        return false;
                    }
                    continue;
                }
                pendingDiffMaterialBlocks.Remove(pendingPos);
                if (voxelBlocks == null || !voxelBlocks.TryGetValue(pendingPos, out var goalData))
                    continue;
                var existing = capi.World.BlockAccessor.GetBlockEntity(pendingPos)
                    as BlockEntityMicroBlock;
                if (existing == null) continue;
                for (int i = operationQueue.Count - 1; i >= currentIndex; i--)
                    if (operationQueue[i].Block.Equals(pendingPos))
                        operationQueue.RemoveAt(i);
                // Materials are ready; a failed diff is inability to plan,
                // not a missing ID. Leave pending cleared for verification.
                AppendDiffOpsForBlock(pendingPos, goalData, existing,
                    myVox.Palette, operationQueue, out _);
            }
            SetReachBlocked(reachBlocked);
            return true;
        }

        private void ResumePendingMaterialWork(List<ChiselOperation> corrective)
        {
            operationQueue = corrective ?? new List<ChiselOperation>();
            currentIndex = 0;
            breakIndex = 0;
            isBreakingPhase = false;
            lastChiseledBlock = null;
            InvalidateCachedToolMode();
            inVerificationPhase = true;
            ClearSyncProbes();
            foreach (var pos in needsMaterialReinit)
                materialsInitialized.Remove(pos);
            BuildPaletteToMaterialIdxMap();
            StartGameTicker();
        }

        private void ProcessTick(float dt)
        {
            if (!activeChiseling || paused) return;
            diagTicks++;
            if (opsPerTick > diagRatePeak) diagRatePeak = opsPerTick;
            // BE lookups may be stale after a server sync; cache only within a tick.
            cachedMatBe = null;
            cachedMatBePos = null;
            // Shared per-tick network budget: one tool-mode transition may
            // accompany one action at rate 1. An indivisible material
            // transaction costs up to 3 events, so pending prep ticks reserve
            // two transactions worth while actions scale with ops/tick.
            bool actionPending = isBreakingPhase
                ? (blocksToBreak != null && breakIndex < blocksToBreak.Count)
                : (operationQueue != null && currentIndex < operationQueue.Count);
            tickNetBudget = pendingDiffMaterialBlocks.Count > 0
                ? Math.Max(2 * MAX_NETWORK_TRANSACTION_EVENTS + 1, opsPerTick)
                : Math.Max(2, opsPerTick);
            tickNetInitial = tickNetBudget;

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
            if (!inVerificationPhase && !diagCorrectionActive)
                ObserveSyncProbes(now);
            if (lastSentMs > 0 && (now - lastSentMs) > SERVER_LAG_THRESHOLD_MS)
            {
                long clientLag = now - lastSentMs;
                lastSentMs = now; // break retrigger loop after idle
                if (syncProbes.Count > 0)
                    TriggerBackpressure(now, "clientLag",
                        (int)Math.Min(int.MaxValue, clientLag));
            }

            tickNetBudget = pendingDiffMaterialBlocks.Count > 0
                ? Math.Max(2 * MAX_NETWORK_TRANSACTION_EVENTS + 1, opsPerTick)
                : Math.Max(2, opsPerTick);
            tickNetInitial = tickNetBudget;

            if (!ReconcileDispatchAccounting(now)) return;

            UpdateRateCredits(now);
            bool rateSilence = RateSilenceHoldActive(now);
            bool rateStopDispatch = rateSilence;
            MaybeRateDiag(now);

            if (!rateStopDispatch && pendingDiffMaterialBlocks.Count > 0)
            {
                bool runService = !actionPending || servicePriority;
                if (actionPending) servicePriority = !servicePriority;
                if (runService)
                {
                    if (!ServicePendingDiffMaterials(now, out bool reachBlocked)) return;
                    if (reachBlocked) return;
                }
            }

            int processed = 0;
            bool blockedLoad = false, blockedUnobserved = false;

            // Phase 1: Break unwanted blocks (batch)
            while (isBreakingPhase && !rateStopDispatch && processed < opsPerTick
                && rateCredits >= 1.0 - RATE_EPS && tickNetBudget > 0)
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

                if (RateUnobservedBlocked(now, 1))
                {
                    blockedUnobserved = true;
                    break;
                }
                if (!BreakBlock(breakPos)) break;
                AddRateUnobserved(now, 1);
                SpendRateCredit();
                breakIndex++;
                processed++;
            }

            // Phase 2: Chisel operations (batch). Blocked material ops are
            // rotated to the tail once per bounded scan so unrelated safe work
            // can proceed without advancing currentIndex.
            int scanBudget = Math.Min(Math.Max(0, operationQueue.Count - currentIndex),
                Math.Max(8, opsPerTick * 2));
            var deferredBlocks = new HashSet<BlockPos>();
            int blockedScanBudget = 32;
            while (!isBreakingPhase && !rateStopDispatch && processed < opsPerTick
                && rateCredits >= 1.0 - RATE_EPS && tickNetBudget > 0
                && currentIndex < operationQueue.Count && scanBudget > 0)
            {
                scanBudget--;
                var op = operationQueue[currentIndex];

                // PER-OP reach guard.
                if (!IsBlockInReach(op.Block))
                {
                    SetReachBlocked(true);
                    return;
                }
                SetReachBlocked(false);

                // Block switch — ensure chisel block exists + check state
                if (lastChiseledBlock == null || !lastChiseledBlock.Equals(op.Block))
                {
                    if (!PlayerSafeForDispatch(op.Block, now, out string preAbort))
                    {
                        if (preAbort != null) { diagAbortReason = preAbort; AbortIncomplete(op.Block); return; }
                        if (!deferredBlocks.Contains(op.Block) && blockedScanBudget-- > 0
                            && DeferBlockGroup(op.Block))
                            continue;
                        break;
                    }
                    var block = capi.World.BlockAccessor.GetBlock(op.Block);
                    if (block == null || block.BlockId == 0)
                    {
                        if (missingWorldBlock == null || !missingWorldBlock.Equals(op.Block))
                        {
                            missingWorldBlock = op.Block;
                            missingWorldTicks = 0;
                        }
                        missingWorldTicks++;
                        lastSentMs = now;
                        if (missingWorldTicks < WORLD_BLOCK_RETRY_LIMIT)
                            return;
                        DiagLogMissingWorldBlock(op);
                        diagAbortReason = "worldBlockUnavailable";
                        AbortIncomplete(op.Block);
                        return;
                    }
                    missingWorldBlock = null;
                    missingWorldTicks = 0;

                    var convState = EnsureChiselBlock(op.Block, now, out string convReason);
                    if (convState == ChiselBlockState.BudgetBlocked) break;
                    if (convState == ChiselBlockState.Pending)
                        break; // keep pending block at the head; never rotate it behind unreachable work
                    if (convState == ChiselBlockState.Failed)
                    {
                        diagAbortReason = convReason ?? "chiselConversionUnconfirmed";
                        AbortIncomplete(op.Block);
                        return;
                    }
                    lastChiseledBlock = op.Block;
                    InvalidateCachedToolMode();

                    // Optimize operations for partially chiseled blocks — ONLY for mono-color.
                    // Colored blocks keep their explicit coloring pairs.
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

                if (!GateDispatch(op, now, out string gateAbort))
                {
                    if (gateAbort != null)
                    {
                        diagAbortReason = gateAbort;
                        AbortIncomplete(op.Block);
                        return;
                    }
                    if (deferredBlocks.Contains(op.Block)) break;
                    deferredBlocks.Add(op.Block);
                    if (blockedScanBudget-- > 0 && DeferBlockGroup(op.Block))
                        continue;
                    break;
                }

                if (op.IsRebuild && !rebuildPreflightPassed.Contains(op.Block))
                {
                    int pfKind;
                    if (!CheckRebuildPreflight(op.Block, out pfKind))
                    {
                        if (WaitThenMaybeAbort(op.Block, REBUILD_PREFLIGHT_WAIT_KEY, pfKind, now,
                                out string pfAbort))
                        {
                            diagAbortReason = pfAbort;
                            AbortIncomplete(op.Block);
                            return;
                        }
                        if (deferredBlocks.Contains(op.Block)) break;
                        deferredBlocks.Add(op.Block);
                        if (blockedScanBudget-- > 0 && DeferBlockGroup(op.Block))
                            continue;
                        break;
                    }
                    ClearMaterialWait(op.Block, REBUILD_PREFLIGHT_WAIT_KEY);
                    rebuildPreflightPassed.Add(op.Block);
                }

                if (op.RebuildCleanup)
                {
                    int step = StepRebuildCleanup(op, now, out bool cleanupReady,
                        out string cleanupAbort);
                    if (step < 0)
                    {
                        diagAbortReason = cleanupAbort ?? "rebuildStateUnconfirmed";
                        AbortIncomplete(op.Block);
                        return;
                    }
                    if (step == 0) continue; // removed or skipped (op list index untouched)
                    if (step == 2)
                    {
                        if (!deferredBlocks.Add(op.Block)) break;
                        if (blockedScanBudget-- > 0 && DeferBlockGroup(op.Block))
                            continue;
                        break;
                    }
                    int rcVolume = RateBrushVolume(op);
                    if (RateUnobservedBlocked(now, rcVolume))
                    {
                        blockedUnobserved = true;
                        break;
                    }
                    if (!EnsureToolMode(op.ToolMode, op.Block, out bool rcModeSent)) break;
                    if (rcModeSent)
                    {
                        diagModePackets++;
                        if (tickNetBudget <= 0) break;
                    }
                    if (tickNetBudget <= 0) break;
                    SendChiselPacketAt(op.Block, op.X, op.Y, op.Z, true, 1, op.BrushSize);
                    AddRateUnobserved(now, rcVolume);
                    SpendRateCredit();
                    DiagNoteSent(op);
                    currentIndex++;
                    processed++;
                    continue;
                }

                if (op.IsSupportCleanup)
                {
                    int step = StepSupportCleanup(op, now, out var cleanupRec);
                    if (step == 0) continue;
                    if (step == 2)
                    {
                        if (!deferredBlocks.Add(op.Block)) break;
                        if (blockedScanBudget-- > 0 && DeferBlockGroup(op.Block))
                            continue;
                        break;
                    }
                    int cleanupVolume = RateBrushVolume(op);
                    if (RateUnobservedBlocked(now, cleanupVolume))
                    {
                        blockedUnobserved = true;
                        break;
                    }
                    if (!EnsureToolMode(op.ToolMode, op.Block, out bool cleanupModeSent)) break;
                    if (cleanupModeSent)
                    {
                        diagModePackets++;
                        if (tickNetBudget <= 0) break;
                    }
                    if (tickNetBudget <= 0) break;
                    SendChiselPacketAt(op.Block, op.X, op.Y, op.Z, true, 1, op.BrushSize);
                    AddRateUnobserved(now, cleanupVolume);
                    SpendRateCredit();
                    DiagNoteSent(op);
                    if (cleanupRec != null)
                    {
                        cleanupRec.CleanupRemoved = true;
                        diagV4CleanupObserved++;
                        diagV4CleanupSent++;
                    }
                    currentIndex++;
                    processed++;
                    continue;
                }

                if (op.IsRebuild && op.RebuildCriticalRemove)
                {
                    if (!CheckRebuildCriticalReady(op))
                    {
                        if (WaitThenMaybeAbort(op.Block, REBUILD_CRITICAL_WAIT_KEY, MAT_WAIT_REBUILD,
                                now, out string critAbort))
                        {
                            diagAbortReason = critAbort;
                            AbortIncomplete(op.Block);
                            return;
                        }
                        if (deferredBlocks.Contains(op.Block)) break;
                        deferredBlocks.Add(op.Block);
                        if (blockedScanBudget-- > 0 && DeferBlockGroup(op.Block))
                            continue;
                        break;
                    }
                    ClearMaterialWait(op.Block, REBUILD_CRITICAL_WAIT_KEY);
                }

                var prep = PrepareOpMaterial(op, now, out byte slot,
                    out int waitKey, out int waitKind);
                if (prep == MatPrepare.AbortUnavailable)
                {
                    diagAbortReason = "materialUnavailable";
                    AbortIncomplete(op.Block);
                    return;
                }
                if (prep == MatPrepare.NeedWait)
                {
                    if (!lastEnsureBudgetBlocked && WaitThenMaybeAbort(op.Block, waitKey, waitKind, now,
                        out string abortReason))
                    {
                        diagAbortReason = abortReason;
                        AbortIncomplete(op.Block);
                        return;
                    }
                    if (deferredBlocks.Contains(op.Block)) break;
                    deferredBlocks.Add(op.Block);
                    if (blockedScanBudget-- > 0 && DeferBlockGroup(op.Block))
                        continue;
                    break;
                }
                ClearMaterialWait(op.Block, waitKey);

                if (op.IsRemove && op.MaterialRemove)
                {
                    if (op.BrushSize > 1 && !GroupedSwapStockOk(op, slot))
                    {
                        DowngradeGroupedSwap(op);
                        continue;
                    }
                    if (!CanDispatchDestructiveSwap(op))
                    {
                        diagDestructiveBlocked++;
                        if (deferredBlocks.Contains(op.Block)) break;
                        deferredBlocks.Add(op.Block);
                        if (blockedScanBudget-- > 0 && DeferBlockGroup(op.Block))
                            continue;
                        break;
                    }
                    if (TryEvaluateSwapStock(op, slot, out bool stockFits) && !stockFits)
                    {
                        diagV4StockWait++;
                        if (WaitThenMaybeAbort(op.Block, STOCK_WAIT_KEY, MAT_WAIT_STOCK, now,
                                out string stockAbort))
                        {
                            diagAbortReason = stockAbort;
                            AbortIncomplete(op.Block);
                            return;
                        }
                        if (deferredBlocks.Contains(op.Block)) break;
                        deferredBlocks.Add(op.Block);
                        if (blockedScanBudget-- > 0 && DeferBlockGroup(op.Block))
                            continue;
                        break;
                    }
                    ClearMaterialWait(op.Block, STOCK_WAIT_KEY);
                }

                bool probeable = CanArmSyncProbe(op, slot, out int sendVolume);
                if (probeable)
                {
                    if (RatePendingLoadBlocked(now, sendVolume))
                    {
                        blockedLoad = true;
                        break;
                    }
                }
                else if (RateUnobservedBlocked(now, sendVolume))
                {
                    blockedUnobserved = true;
                    break;
                }
                if (!EnsureToolMode(op.ToolMode, op.Block, out bool modeSent)) break;
                if (modeSent)
                {
                    diagModePackets++;
                    if (tickNetBudget <= 0) break;
                }
                if (tickNetBudget <= 0) break;
                byte matIdx = op.IsRemove ? (byte)1 : slot;
                int addKind = op.IsRemove ? DIAG_SK_UNRESOLVED : diagLastResolveKind;
                bool addNoIds = !op.IsRemove && diagLastResolveNoIds;
                int targetBlockId = op.MaterialRemove || !op.IsRemove
                    ? ResolveTargetBlockId(op.Block, slot, op) : 0;
                bool armedProbe = probeable && ArmSyncProbe(op, slot, now);
                if (!armedProbe && RateUnobservedBlocked(now, sendVolume))
                {
                    blockedUnobserved = true;
                    break;
                }
                SendChiselPacketAt(op.Block, op.X, op.Y, op.Z, op.IsRemove, matIdx, op.BrushSize,
                    op.IsRebuild ? op.SourceX : -1, op.IsRebuild ? op.SourceY : -1,
                    op.IsRebuild ? op.SourceZ : -1);
                if (!armedProbe) AddRateUnobserved(now, sendVolume);
                SpendRateCredit();
                if (op.IsRemove && op.MaterialRemove)
                    AddPendingDestructiveSwap(op, targetBlockId, now);
                else if (!op.IsRemove && !MarkDestructiveAddSent(op, now))
                    AddPendingAddReservation(op, targetBlockId, now);
                DiagNoteSent(op);
                if (op.BrushSize > 1) diagGroupedOps++;
                if (!op.IsRemove)
                {
                    DiagNoteAddSent(op.Block, matIdx, addKind, addNoIds);
                    if (op.UseBaseMaterial) RecordSupportSent(op);
                }
                currentIndex++;
                if (!op.IsRemove && !op.UseBaseMaterial) ScheduleCleanupAfterAdd(op);
                processed++;
            }

            bool stillPending = isBreakingPhase
                ? (blocksToBreak != null && breakIndex < blocksToBreak.Count)
                : (operationQueue != null && currentIndex < operationQueue.Count);
            if (stillPending)
            {
                if (rateSilence) rateWaitSilence++;
                else if (blockedUnobserved) rateWaitUnobserved++;
                else if (blockedLoad) rateWaitLoad++;
                else if (rateCredits < 1.0 - RATE_EPS) rateWaitBudget++;
            }

            // Check completion
            if (!isBreakingPhase && currentIndex >= operationQueue.Count)
            {
                if (pendingDiffMaterialBlocks.Count > 0) return;
                if (pendingDestructiveSwaps.Count > 0)
                {
                    lastSentMs = now;
                    ReportProgress();
                    return;
                }
                // HUD hides itself via OnCompleted — no chat noise.
                FinishChiseling();
                return;
            }

            lastSentMs = now;
            ReportProgress();

            if (processed > 0) successStreak++;
        }

        /// <summary>
        /// If a block is already partially chiseled, compute the DIFF between
        /// current state and goal, then generate efficient operations:
        /// - Missing voxels (goal=solid, current=empty) → hierarchical ADD (8→4→2→1)
        /// - Extra voxels (goal=empty, current=solid) → hierarchical REMOVE (8→4→2→1)
        /// - Already correct → skip
        /// Replaces the pre-computed operations for this block with an optimal set.
        /// </summary>
        private static bool HasMonoMaterialMismatch(BlockEntityMicroBlock microBlock,
            VoxelBlockData goalData, BoolArray16x16x16 currentVoxels, byte[,,] currentMats)
        {
            var ids = microBlock.BlockIds;
            if (ids == null || ids.Length <= 1) return false;
            int baseId = ids[0];
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        if (!goalData.Voxels[x, y, z] || !currentVoxels[x, y, z]) continue;
                        byte m = currentMats != null ? currentMats[x, y, z] : (byte)0;
                        if (m >= ids.Length || ids[m] != baseId) return true;
                    }
            return false;
        }

        private void CheckAndFixPartialBlock(BlockPos pos)
        {
            var microBlock = GetFreshChiselBE(pos);
            // A newly created entity can still have empty placeholder cuboids.
            if (microBlock == null || !HasBaseSlot(microBlock.BlockIds))
            {
                lastChiseledBlock = null; // Retry the diff after GateDispatch waits for sync.
                return;
            }

            microBlock.ConvertToVoxels(out BoolArray16x16x16 currentVoxels, out byte[,,] currentMats);

            // Count — if full block, original operations are already optimal
            int currentCount = 0;
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        if (currentVoxels[x, y, z]) currentCount++;
            if (currentCount == 4096) return;

            // Get goal for this block
            if (!myVox.TryGetVoxelBlock(pos, out var goalData)) return;

            // This helper is occupancy-only. If an occupied goal cell has a
            // non-base material, leave the material-aware diff/corrective path
            // in charge; otherwise removing a spare here can overwrite color.
            if (HasMonoMaterialMismatch(microBlock, goalData, currentVoxels, currentMats)) return;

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

            // Phase A: ADD missing voxels. Do not schedule extra removals in
            // the same pass: an ADD can be refused, and removing the remaining
            // voxel(s) before that is confirmed could delete the block.
            if (addCount > 0)
                GenerateHierarchicalOps(pos, needAdd, addCount, false, newOps);
            else if (removeCount > 0)
            {
                GenerateHierarchicalOps(pos, needRemove, removeCount, true, newOps);
                newOps = VerifyOrFallback(currentVoxels, goalData, newOps, pos);
            }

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
                // SendChiselPacket offsets the source by one cell; a brush>1 ADD
                // would land (brushSize-1) cells away from the requested target.
                // Keep additions per-voxel until placement handles brush size.
                if (!isRemove && brushSize > 1) continue;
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
            StopGameTicker();
            ClearSyncProbes();
            missingWorldBlock = null;
            missingWorldTicks = 0;
            long diagNow = DiagNow();
            bool diagWasCorr = diagCorrectionActive;
            DiagDrainLog(diagWasCorr, diagNow);
            if (diagWasCorr) diagCorrectionActive = false;
            diagSettleStartMs = diagNow;
            diagLastSettlePollMs = -1;
            diagLastSettleLogMs = -1;
            diagHasPrevSettleGap = false;
            diagSettleDgap = 0;
            diagSettleDgapIncomparable = false;
            diagSettleIntermediateLogged = 0;
            diagSentAtSettleStart = diagSentMainTotal + diagSentCorrTotal;

            // Enter the SETTLE phase (see the settle-phase field comments). We
            // already sent every op; now we wait — sending NOTHING — for the
            // server to finish APPLYING them before judging what's actually
            // wrong, so we don't re-chisel ops that are merely still in the
            // server's backlog.
            settlePolls = 0;
            lastSettleGap = int.MaxValue;
            settleNoDropStreak = 0;
            if (verifyScope == null)
            {
                verifyScope = FullGoalScope();
                verifyScopeNarrowed = false;
            }

            int delayMs = capi.IsSinglePlayer ? 300 : 1500;
            ScheduleSettleTick(delayMs);
        }

        private HashSet<BlockPos> FullGoalScope()
        {
            if (goalBlocksCache != null)
                return new HashSet<BlockPos>(goalBlocksCache.Keys);
            return myVox != null
                ? new HashSet<BlockPos>(myVox.GetVoxelBlocks().Keys)
                : new HashSet<BlockPos>();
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
            settlePending = false;
            settlePolls++;
            diagSettlePolls++;

            var corrective = BuildCorrectiveOps();
            if (pendingDiffMaterialBlocks.Count > 0)
            {
                DiagSettleLog("pendingMaterial", lastCorrectiveGapVoxels);
                ResumePendingMaterialWork(corrective);
                return;
            }
            int gap = lastCorrectiveGapVoxels;
            DiagSettlePollStart(gap);
            // pass = 0 signals the HUD "syncing with server" phase (real
            // corrective passes are numbered from 1).
            OnVerificationStatusChanged?.Invoke(0, gap);

            if (gap == 0 && unconfirmedGoalBlocks.Count == 0)
            {
                // A narrowed corrective scope must not hide a block that rolled
                // back while another was being fixed. Recheck every goal block
                // before deleting the checkpoint.
                if (verifyScopeNarrowed)
                {
                    verifyScope = FullGoalScope();
                    verifyScopeNarrowed = false;
                    BuildCorrectiveOps();
                    gap = lastCorrectiveGapVoxels;
                    DiagSettleScopeChanged(gap);
                    OnVerificationStatusChanged?.Invoke(0, gap);
                    if (gap > 0 || unconfirmedGoalBlocks.Count > 0)
                    {
                        lastVerifyGapCount = int.MaxValue;
                        lastVerifyStateHash = 0;
                        DiagSettleLog("recheck", gap);
                        RunVerificationPass();
                        return;
                    }
                }
                diagCompleteReason = "settleClean";
                DiagSettleLog("clean", gap);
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
                DiagSettleLog("poll", gap);
                ScheduleSettleTick(pollMs);
                return;
            }

            // Server has settled — correct the genuine residual through the
            // existing corrective machinery (bounded by MAX_VERIFY_PASSES and
            // the no-progress early-exit).
            DiagSettleLog(settleNoDropStreak >= SETTLE_PLATEAU_LIMIT ? "plateau" : "maxPolls", gap);
            RunVerificationPass();
        }

        /// <summary>Shared completion: tear down run state and notify the HUD.</summary>
        private void FinalizeComplete()
        {
            StopGameTicker();
            InvalidateSettleCallbacks();
            ClearSyncProbes();
            missingWorldBlock = null;
            missingWorldTicks = 0;
            diagCorrectionActive = false;
            DiagFinal("complete", "reason=" + diagCompleteReason);
            activeChiseling = false;
            paused = false;
            completionConfirmed = true;
            DeleteProgressFile();
            carveMonoMapping = null;
            verificationAttempts = 0;
            lastVerifyGapCount = int.MaxValue;
            lastVerifyStateHash = 0;
            lastCorrectiveGapVoxels = 0;
            verifyScope = null;
            verifyScopeNarrowed = false;
            inVerificationPhase = false;
            OnCompleted?.Invoke();
        }

        /// <summary>
        /// Stop with the checkpoint intact when the world state cannot be
        /// confirmed complete (e.g. a whole goal block is missing).
        /// </summary>
        private void AbortIncomplete(BlockPos failPos = null)
        {
            if (failPos != null) NoteFailBlock(failPos);
            StopGameTicker();
            InvalidateSettleCallbacks();
            ClearSyncProbes();
            diagCorrectionActive = false;
            DiagFinal("abort", "reason=" + diagAbortReason);
            activeChiseling = false;
            paused = false;
            carveMonoMapping = null;
            ResetMaterialTracking(false); // keep request records until a run stops/disposes
            verificationAttempts = 0;
            lastVerifyGapCount = int.MaxValue;
            lastVerifyStateHash = 0;
            lastCorrectiveGapVoxels = 0;
            verifyScope = null;
            verifyScopeNarrowed = false;
            inVerificationPhase = false;
            OnIncomplete?.Invoke();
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
            if (pendingDiffMaterialBlocks.Count > 0)
            {
                ResumePendingMaterialWork(BuildCorrectiveOps());
                return;
            }
            verificationAttempts++;
            diagCorrPassesRun++;
            diagCorrPass = verificationAttempts;
            // (C) First pass scans every goal block; later passes inherit the
            // narrowed scope set at the end of the previous pass.
            if (verifyScope == null)
                verifyScope = goalBlocksCache != null
                    ? new HashSet<BlockPos>(goalBlocksCache.Keys)
                    : new HashSet<BlockPos>(myVox.GetVoxelBlocks().Keys);

            var corrective = BuildCorrectiveOps();
            if (pendingDiffMaterialBlocks.Count > 0)
            {
                verificationAttempts--;
                diagCorrPassesRun--;
                diagCorrPass = verificationAttempts;
                ResumePendingMaterialWork(corrective);
                return;
            }
            int gapCount = corrective.Count;
            int gapVoxels = lastCorrectiveGapVoxels;
            OnVerificationStatusChanged?.Invoke(verificationAttempts, gapVoxels);

            if (gapVoxels == 0 && unconfirmedGoalBlocks.Count == 0 && verifyScopeNarrowed)
            {
                verifyScope = FullGoalScope();
                verifyScopeNarrowed = false;
                corrective = BuildCorrectiveOps();
                if (pendingDiffMaterialBlocks.Count > 0)
                {
                    verificationAttempts--;
                    diagCorrPassesRun--;
                    diagCorrPass = verificationAttempts;
                    ResumePendingMaterialWork(corrective);
                    return;
                }
                gapCount = corrective.Count;
                gapVoxels = lastCorrectiveGapVoxels;
                OnVerificationStatusChanged?.Invoke(verificationAttempts, gapVoxels);
                if (gapVoxels > 0 || unconfirmedGoalBlocks.Count > 0)
                {
                    lastVerifyGapCount = int.MaxValue;
                    lastVerifyStateHash = 0;
                }
            }

            Array.Clear(diagPassPlanRem, 0, 4);
            Array.Clear(diagPassPlanAdd, 0, 4);
            DiagCountOps(corrective, diagPassPlanRem, diagPassPlanAdd);
            string diagPrevGap = lastVerifyGapCount == int.MaxValue ? "first" : lastVerifyGapCount.ToString();
            DiagVerifyLog(gapVoxels, verifyScope?.Count ?? 0, diagPrevGap);

            // SAFETY GUARD (physical bound): each block has 4096 voxels and the
            // diff counts unique mismatched voxels, so a correct comparison can
            // never exceed the cells in scope. Mass recolouring emits two ops
            // per voxel but still counts one gap voxel, so it must not look
            // implausible. Runaway corrections are bounded by the no-progress
            // check below, MAX_VERIFY_PASSES and the preserved checkpoint.
            long totalCells = 0;
            if (verifyScope != null) totalCells = (long)verifyScope.Count * 4096L;
            else if (goalBlocksCache != null) totalCells = (long)goalBlocksCache.Count * 4096L;
            if (gapVoxels > totalCells)
            {
                capi.Logger.Notification(
                    $"[autochisel] verification gap {gapVoxels} voxels exceeds "
                    + $"{totalCells} cells in scope — comparison unreliable; keeping "
                    + "the checkpoint and stopping without declaring success.");
                diagAbortReason = "unreliableComparison";
                AbortIncomplete();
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
            bool stateChanged = lastVerifyGapCount != int.MaxValue
                && lastCorrectiveStateHash != lastVerifyStateHash;
            bool madeProgress = gapVoxels < lastVerifyGapCount || stateChanged;
            bool retry = corrective.Count > 0
                && verificationAttempts < MAX_VERIFY_PASSES
                && madeProgress;
            lastVerifyGapCount = gapVoxels;
            lastVerifyStateHash = lastCorrectiveStateHash;
            if (!retry)
            {
                if (gapVoxels > 0 || unconfirmedGoalBlocks.Count > 0)
                {
                    diagAbortReason = verificationAttempts >= MAX_VERIFY_PASSES ? "maxPasses"
                        : !madeProgress ? "noProgress" : "noCorrectiveOps";
                    AbortIncomplete();
                }
                else
                {
                    diagCompleteReason = "verifyClean";
                    FinalizeComplete();
                }
                return;
            }

            // (C) Next pass only needs the blocks that still diverged or could
            // not be confirmed against the goal.
            var nextScope = new HashSet<BlockPos>();
            foreach (var op in corrective) nextScope.Add(op.Block);
            foreach (var pos in unconfirmedGoalBlocks) nextScope.Add(pos);
            verifyScope = nextScope;
            verifyScopeNarrowed = true;

            // Install corrective queue and keep ticking. Same tick rate as a
            // normal run — these are typically a handful of ops so they
            // wrap up in one or two ticks.
            operationQueue = corrective;
            currentIndex = 0;
            breakIndex = 0;
            isBreakingPhase = false;
            lastChiseledBlock = null;
            InvalidateCachedToolMode();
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
            for (int i = 0; i < 4; i++)
            {
                diagPlanCorrRem[i] += diagPassPlanRem[i];
                diagPlanCorrAdd[i] += diagPassPlanAdd[i];
            }
            Array.Clear(diagPassSentRem, 0, 4);
            Array.Clear(diagPassSentAdd, 0, 4);
            diagCorrRisk += diagDiffRisk;
            diagCorrectionActive = true;
            diagCorrPass = verificationAttempts;
            diagCorrPassStartMs = DiagNow();
            StartGameTicker();
        }

        /// <summary>
        /// Confirms every goal block either matches an existing chisel block
        /// or is already a plain full base block needing no operations.
        /// </summary>
        private bool VerifyGoalBlocksComplete()
        {
            var voxelBlocks = PlanningBlocks();
            if (voxelBlocks == null || voxelBlocks.Count == 0) return false;

            byte[][] palette = myVox.Palette;
            var scratch = new List<ChiselOperation>();
            foreach (var kvp in voxelBlocks)
            {
                var be = capi.World.BlockAccessor.GetBlockEntity(kvp.Key)
                    as BlockEntityMicroBlock;
                if (be == null)
                {
                    if (!IsPlainBlockGoalComplete(kvp.Key, kvp.Value)) return false;
                    continue;
                }
                scratch.Clear();
                if (!AppendDiffOpsForBlock(kvp.Key, kvp.Value, be, palette, scratch, out int gapVoxels)
                    || gapVoxels > 0 || scratch.Count > 0)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// A full 16³ goal with no mapped colours is already satisfied by any
        /// solid world block (including a plain base block); an empty position
        /// or coloured goal is not confirmed without a chisel block entity.
        /// </summary>
        private bool IsPlainBlockGoalComplete(BlockPos pos, VoxelBlockData goalData)
        {
            if (PreserveSurroundings || goalData == null || goalData.VoxelCount != 4096)
                return false;

            var accessor = capi.World.BlockAccessor;
            if (accessor.GetBlockEntity(pos) != null)
                return false;
            var block = accessor.GetBlock(pos);
            if (block == null || block.BlockId == 0)
                return false;
            try { if (block.IsLiquid()) return false; } catch { return false; }
            if (!block.SideSolid.All)
                return false;
            var boxes = block.CollisionBoxes;
            if (boxes == null || boxes.Length != 1 || boxes[0] == null)
                return false;
            var box = boxes[0];
            const float eps = 0.001f;
            if (!(box.MinX <= eps && box.MinY <= eps && box.MinZ <= eps
                && box.MaxX >= 1f - eps && box.MaxY >= 1f - eps && box.MaxZ >= 1f - eps))
                return false;

            int worldBlockId = block.Id != 0 ? block.Id : block.BlockId;
            if (worldBlockId <= 0) return false;
            var mapping = ActiveMapping;
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        if (!goalData.Voxels[x, y, z]) return false;
                        if (mapping == null || !mapping.TryGet(
                                goalData.MaterialIndex[x, y, z], out var loc)) continue;
                        var target = capi.World.GetBlock(loc);
                        int targetId = target != null
                            ? (target.Id != 0 ? target.Id : target.BlockId) : 0;
                        if (targetId != worldBlockId) return false;
                    }
            return true;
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
        private void MixStateHash(long value)
        {
            if (!collectStateHash) return;
            currentStateHash = (currentStateHash ^ value) * 1099511628211L;
        }

        private List<ChiselOperation> BuildCorrectiveOps()
        {
            var ops = new List<ChiselOperation>();
            lastCorrectiveGapVoxels = 0;
            currentStateHash = 1469598103934665603L;
            collectStateHash = true;
            lastCorrectiveStateHash = 0;
            DiagResetDiffCounters();
            // Fresh detection each pass — blocks that needed re-init last
            // round may have been fixed by now.
            needsMaterialReinit.Clear();
            unconfirmedGoalBlocks.Clear();
            var voxelBlocks = PlanningBlocks();
            if (voxelBlocks == null)
            {
                collectStateHash = false;
                lastCorrectiveStateHash = currentStateHash;
                DiagCaptureDiffCounters();
                return ops;
            }

            byte[][] palette = myVox?.Palette;

            // Scan every goal block on the first pass — including blocks with
            // zero queued ops (e.g. a missing full 16³ base block), which must
            // not count as complete. Later retries narrow to blocks that still
            // diverged or could not be confirmed.
            IEnumerable<BlockPos> scan = verifyScope ?? (IEnumerable<BlockPos>)voxelBlocks.Keys;
            foreach (var pos in scan)
            {
                if (!voxelBlocks.TryGetValue(pos, out var goalData)) continue;
                var be = capi.World.BlockAccessor.GetBlockEntity(pos)
                    as BlockEntityMicroBlock;
                if (be == null)
                {
                    MixStateHash(0x42L);
                    MixStateHash(pos.X); MixStateHash(pos.Y); MixStateHash(pos.Z);
                    if (!IsPlainBlockGoalComplete(pos, goalData))
                    {
                        unconfirmedGoalBlocks.Add(pos);
                        lastCorrectiveGapVoxels += goalData.VoxelCount;
                        if (diagRunOpen) DiagNoteUnconfirmed(pos, DIAG_UNC_NOBE);
                    }
                    continue;
                }
                if (!AppendDiffOpsForBlock(pos, goalData, be, palette, ops, out int gapVoxels))
                {
                    unconfirmedGoalBlocks.Add(pos);
                    lastCorrectiveGapVoxels += goalData.VoxelCount;
                    if (diagRunOpen) DiagNoteUnconfirmed(pos, DIAG_UNC_FAIL);
                }
                else
                {
                    lastCorrectiveGapVoxels += gapVoxels;
                }
            }
            DiagCaptureDiffCounters();
            collectStateHash = false;
            lastCorrectiveStateHash = currentStateHash;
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
        private bool AppendDiffOpsForBlock(BlockPos blockPos, VoxelBlockData goalData,
            BlockEntityMicroBlock be, byte[][] palette, List<ChiselOperation> ops,
            out int gapVoxels)
        {
            gapVoxels = 0;
            bool diagOn = diagRunOpen;
            int diagBIdx = diagOn ? DiagBlockIdx(blockPos) : DIAG_BLOCK_CAP;
            int presentGoalSolids = 0;
            int presentGoalSwaps = 0;
            BoolArray16x16x16 curVoxels;
            byte[,,] curMatIdx;
            try { be.ConvertToVoxels(out curVoxels, out curMatIdx); }
            catch { return false; }
            if (curVoxels == null) return false;
            pendingDiffMaterialBlocks.Remove(blockPos);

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
            if (diagOn) DiagDiffObserve(blockPos, blockMap, blockIds);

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
            if (collectStateHash)
            {
                MixStateHash(0x41L);
                MixStateHash(blockPos.X); MixStateHash(blockPos.Y); MixStateHash(blockPos.Z);
            }

            bool[,,] pureRemove = new bool[16, 16, 16];
            int pureRemoveCount = 0;
            int mismatchedVoxels = 0;
            int unresolvedVoxels = 0;
            var perVoxelOps = new List<ChiselOperation>();

            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                    {
                        bool goalSolid = goalData.Voxels[x, y, z];
                        bool curSolid  = curVoxels[x, y, z];
                        if (collectStateHash)
                            MixStateHash((curSolid ? 0x100L : 0L)
                                | (curMatIdx != null ? (long)curMatIdx[x, y, z] : 0L));

                        if (PreserveSurroundings)
                        {
                            // Carve mode: non-model voxels stay base —
                            // never our concern.
                            if (!goalSolid) continue;
                        }

                        if (goalSolid)
                        {
                            if (!curSolid) { diagDiffMissing++; if (diagOn) DiagNoteDiffMissing(diagBIdx); }
                            else presentGoalSolids++;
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
                            bool baseTargetColor = false;
                            if (isMappedColor && blockIds != null && blockIds.Length > 0
                                && blockIds[0] > 0
                                && TryResolvePaletteTarget(goalPalette, out int mappedTarget,
                                    out bool mappedResolved, out bool mappedUnavailable)
                                && mappedResolved && !mappedUnavailable
                                && mappedTarget == blockIds[0])
                                baseTargetColor = true;

                            byte effectivePalette = goalPalette;
                            if (isMappedColor && !baseTargetColor && allowedKeys != null
                                && !allowedKeys.Contains(goalPalette))
                            {
                                effectivePalette = NearestAllowedPaletteIdx(
                                    goalPalette, allowedKeys, palette);
                            }

                            bool registered;
                            byte expectedSlot = ExpectedSlotFor(blockMap, effectivePalette, blockIds, out registered);
                            if (diagOn) DiagNoteExpected(diagBIdx, diagLastExpectedKind);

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
                                mismatchedVoxels++;
                                unresolvedVoxels++;
                                diagDiffUnregistered++;
                                if (diagOn) DiagNoteDiffUnreg(diagBIdx);
                                needsMaterialReinit.Add(blockPos);
                                if (diagLastExpectedKind == DIAG_EXP_UNREG
                                    && blockIds != null && blockIds.Length > 0 && blockIds[0] > 0)
                                    pendingDiffMaterialBlocks.Add(blockPos);
                                if (curSolid)
                                {
                                    diagDiffMaterial++;
                                    if (diagOn) DiagNoteDiffMat(diagBIdx, DIAG_MAT_UNREGSOLID);
                                }
                                // Unresolved expected material: keep the gap
                                // for an incomplete verification; never emit a
                                // destructive cut or guessed ADD.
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
                                ? blockIds[expectedSlot] : 0;
                            int actualBlockId = (curSolid && blockIds != null && actualSlot >= 0 && actualSlot < blockIds.Length)
                                ? blockIds[actualSlot] : 0;
                            if (expectedBlockId <= 0)
                            {
                                mismatchedVoxels++;
                                unresolvedVoxels++;
                                diagDiffUnregistered++;
                                if (diagOn) DiagNoteDiffUnreg(diagBIdx);
                                needsMaterialReinit.Add(blockPos);
                                continue;
                            }
                            if (curSolid && actualBlockId <= 0)
                            {
                                // Partial/stale current slot: the actual block
                                // is unknown, so do not cut or repaint blindly.
                                mismatchedVoxels++;
                                unresolvedVoxels++;
                                diagDiffMaterial++;
                                if (diagOn) DiagNoteDiffMat(diagBIdx, DIAG_MAT_ACTMISS);
                                continue;
                            }
                            bool materialOK = curSolid && actualBlockId > 0
                                && actualBlockId == expectedBlockId;
                            if (materialOK) continue;
                            mismatchedVoxels++;

                            if (curSolid)
                            {
                                diagDiffMaterial++;
                                if (diagOn)
                                {
                                    int subKind = expectedBlockId < 0 ? DIAG_MAT_EXPMISS
                                        : actualBlockId < 0 ? DIAG_MAT_ACTMISS
                                        : (blockIds != null && blockIds.Length > 0 && actualBlockId == blockIds[0]) ? DIAG_MAT_BASE
                                        : DIAG_MAT_OTHER;
                                    DiagNoteDiffMat(diagBIdx, subKind);
                                }
                                presentGoalSwaps++;
                                // Still base where a colour is wanted → REMOVE + ADD
                                var swapRemove = new ChiselOperation(blockPos, x, y, z, 1, isRemove: true, paletteIdx: effectivePalette);
                                swapRemove.MaterialRemove = true;
                                perVoxelOps.Add(swapRemove);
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
                                diagDiffExtras++;
                                if (diagOn) DiagNoteDiffExtra(diagBIdx);
                                DiagNoteVerificationSupport(blockPos, x, y, z);
                            }
                        }
                    }

            if (pureRemoveCount > 0 || mismatchedVoxels > 0)
            {
                diagDiffBlocksDiffering++;
                if (presentGoalSolids == 1 && presentGoalSwaps > 0)
                {
                    diagDiffRisk++;
                    if (diagOn) DiagMarkDiffRisk(diagBIdx);
                }
            }

            // A server can refuse an ADD (stock, slot, dropped packet), so never
            // schedule pure removals while goal cells still need work. First make
            // every goal cell present/correct; only then remove extras. A swap
            // needs another occupied voxel to outlive its REMOVE; otherwise add
            // one transient base support and let verification confirm it before
            // the swap runs on a later pass.
            if (goalData.VoxelCount > 0 && mismatchedVoxels > 0)
            {
                int guaranteed = 0;
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 16; y++)
                        for (int z = 0; z < 16; z++)
                            if (curVoxels[x, y, z]) guaranteed++;

                var staged = new List<ChiselOperation>(perVoxelOps.Count);
                bool skippedSwap = false;
                for (int i = 0; i < perVoxelOps.Count; )
                {
                    var op = perVoxelOps[i];
                    if (op.IsRemove
                        && i + 1 < perVoxelOps.Count
                        && !perVoxelOps[i + 1].IsRemove
                        && op.X == perVoxelOps[i + 1].X
                        && op.Y == perVoxelOps[i + 1].Y
                        && op.Z == perVoxelOps[i + 1].Z)
                    {
                        if (guaranteed >= 2)
                        {
                            staged.Add(op);
                            staged.Add(perVoxelOps[i + 1]);
                            guaranteed--;
                        }
                        else
                        {
                            skippedSwap = true;
                        }
                        i += 2;
                        continue;
                    }

                    if (!op.IsRemove
                        && !curVoxels[op.X, op.Y, op.Z])
                    {
                        staged.Add(op);
                    }
                    else
                    {
                        skippedSwap = true;
                    }
                    i++;
                }

                if (staged.Count == 0 && skippedSwap && !PreserveSurroundings)
                {
                    int tx = -1, ty = -1, tz = -1;
                    for (int i = 0; i < perVoxelOps.Count; i++)
                        if (perVoxelOps[i].IsRemove)
                        {
                            tx = perVoxelOps[i].X; ty = perVoxelOps[i].Y; tz = perVoxelOps[i].Z;
                            break;
                        }
                    bool CanSupport(int cx, int cy, int cz)
                        => cx >= 0 && cx < 16 && cy >= 0 && cy < 16 && cz >= 0 && cz < 16
                           && !goalData.Voxels[cx, cy, cz] && !curVoxels[cx, cy, cz];
                    int sx = -1, sy = -1, sz = -1;
                    if (tx >= 0)
                    {
                        int candY = ty > 0 ? ty - 1 : ty + 1;
                        if (CanSupport(tx, candY, tz)) { sx = tx; sy = candY; sz = tz; }
                        for (int i = 0; sx < 0 && i < FacingCandidates.GetLength(0); i++)
                        {
                            int cx = tx + FacingCandidates[i, 0];
                            int cy = ty + FacingCandidates[i, 1];
                            int cz = tz + FacingCandidates[i, 2];
                            if (CanSupport(cx, cy, cz)) { sx = cx; sy = cy; sz = cz; }
                        }
                    }
                    for (int x = 0; sx < 0 && x < 16; x++)
                        for (int y = 0; sx < 0 && y < 16; y++)
                            for (int z = 0; sx < 0 && z < 16; z++)
                                if (CanSupport(x, y, z)) { sx = x; sy = y; sz = z; }
                    if (sx >= 0)
                    {
                        byte targetPalette = 0;
                        for (int i = 0; i < perVoxelOps.Count; i++)
                            if (perVoxelOps[i].IsRemove
                                && perVoxelOps[i].X == tx && perVoxelOps[i].Y == ty && perVoxelOps[i].Z == tz)
                            {
                                targetPalette = perVoxelOps[i].PaletteIdx;
                                break;
                            }
                        var support = new ChiselOperation(blockPos, sx, sy, sz, 1, false, 0, useBaseMaterial: true);
                        support.TargetX = tx; support.TargetY = ty; support.TargetZ = tz;
                        support.TargetPalette = targetPalette;
                        staged.Add(support);
                    }
                }

                ops.AddRange(staged);
                gapVoxels = pureRemoveCount + mismatchedVoxels;
                return staged.Count > 0 || unresolvedVoxels > 0;
            }

            // Goal cells are present and correct (or the goal itself is empty),
            // so extras can be cleared without relying on an unconfirmed ADD.
            if (pureRemoveCount > 0)
                GenerateHierarchicalOps(blockPos, pureRemove, pureRemoveCount, isRemove: true, ops);

            ops.AddRange(perVoxelOps);
            gapVoxels = pureRemoveCount + mismatchedVoxels;
            return true;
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
            registered = false;
            var mapping = ActiveMapping;
            AssetLocation loc = null;
            if (mapping != null && mapping.TryGet(goalPalette, out loc))
            {
                var block = capi.World.GetBlock(loc);
                int blockId = block != null ? (block.Id != 0 ? block.Id : block.BlockId) : 0;
                if (block == null || blockId <= 0)
                {
                    // A mapped asset that cannot resolve to a positive ID must
                    // never fall back to unregistered base slot 0.
                    diagLastExpectedKind = DIAG_EXP_NOID;
                    return 0;
                }
                if (blockIds != null && blockIds.Length > 0 && blockIds[0] == blockId)
                {
                    registered = true;
                    diagLastExpectedKind = DIAG_EXP_BASE;
                    return 0;
                }
                if (blockIds != null)
                    for (int i = 1; i < blockIds.Length && i < 255; i++)
                        if (blockIds[i] == blockId)
                        {
                            registered = true;
                            diagLastExpectedKind = DIAG_EXP_PRIMARY;
                            return (byte)i;
                        }
                diagLastExpectedKind = DIAG_EXP_UNREG;
                return 0;
            }

            diagLastExpectedKind = DIAG_EXP_UNMAP;
            // Intentional base: only the positive base ID observed in this
            // fresh snapshot makes slot 0 usable.
            if (blockIds != null && blockIds.Length > 0 && blockIds[0] > 0)
            {
                registered = true;
                return 0;
            }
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
            if (CompletedOperations % 100 == 0 && CompletedOperations != lastSavedOps)
            {
                lastSavedOps = CompletedOperations;
                SaveProgress();
            }
        }

        // ====================================================================
        // Network — matches ChiselWiz packet format
        // ====================================================================

        private enum ChiselBlockState { Confirmed, Pending, BudgetBlocked, Failed }

        private ChiselBlockState EnsureChiselBlock(BlockPos pos, long now, out string failReason)
        {
            failReason = null;
            // Cache: skip only after a fresh BlockEntityChisel was observed.
            if (confirmedChiselBlocks.Contains(pos))
            {
                pendingChiselConversions.Remove(pos);
                return ChiselBlockState.Confirmed;
            }

            if (capi.World.BlockAccessor.GetBlockEntity(pos) is BlockEntityChisel)
            {
                confirmedChiselBlocks.Add(pos);
                pendingChiselConversions.Remove(pos);
                return ChiselBlockState.Confirmed;
            }

            var block = capi.World.BlockAccessor.GetBlock(pos);
            pendingChiselConversions.TryGetValue(pos, out var pending);
            if (block is BlockChisel)
            {
                // The server already converted the block; wait for its BE without
                // resending hand interaction (which could alter a detailing block).
                if (pending == null)
                {
                    pending = new PendingChiselConversion
                    {
                        LastSentMs = now,
                        OriginalBlockId = block.BlockId
                    };
                    pendingChiselConversions[pos] = pending;
                }
                pending.SawBlockChisel = true;
                long seenAge = now >= pending.LastSentMs ? now - pending.LastSentMs : 0;
                if (seenAge < ProbeTimeoutMs) return ChiselBlockState.Pending;
                failReason = "chiselConversionUnconfirmed";
                return ChiselBlockState.Failed;
            }

            // A sent interaction is not proof of conversion. Wait for the
            // server's BlockEntityChisel before confirming or resending.
            if (pending != null)
            {
                // Never retry against a replacement block, or any plain block
                // after this position was already observed as BlockChisel.
                if (pending.SawBlockChisel
                    || (pending.Attempts > 0
                        && (block == null || block.BlockId != pending.OriginalBlockId)))
                {
                    failReason = "chiselConversionUnconfirmed";
                    return ChiselBlockState.Failed;
                }
                if (pending.Attempts > 0)
                {
                    long age = now >= pending.LastSentMs ? now - pending.LastSentMs : 0;
                    if (age < ProbeTimeoutMs) return ChiselBlockState.Pending;
                    if (pending.Attempts >= CHISEL_CONVERSION_MAX_ATTEMPTS)
                    {
                        failReason = "chiselConversionUnconfirmed";
                        return ChiselBlockState.Failed;
                    }
                }
            }

            // Chisel stays in hand — SendHandInteraction with chisel on a chisellable
            // block converts it to a BlockEntityChisel using the block's own material
            // (that becomes MaterialIds[0]). For colored chiseling, the user is
            // expected to place the BASE material block in world at all model
            // positions — those blocks become MaterialIds[0] when converted.
            // Additional colors are added on top via EnsureMaterialsForBlock.
            if (block != null && block.Id != 0)
            {
                var blockSel = new BlockSelection(pos, BlockFacing.NORTH, block);
                if (!SendHandInteractionCounted(blockSel,
                        EnumHandInteract.HeldItemInteract,
                        EnumHandInteractNw.StartHeldItemUse))
                    return ChiselBlockState.BudgetBlocked;
            }

            if (pending == null)
            {
                pending = new PendingChiselConversion
                {
                    OriginalBlockId = block?.BlockId ?? 0
                };
                pendingChiselConversions[pos] = pending;
            }
            pending.LastSentMs = now;
            pending.Attempts++;
            return ChiselBlockState.Pending;
        }

        private static int ReadActualToolMode(ItemSlot slot, IPlayer player,
            BlockSelection blockSel)
        {
            var stack = slot?.Itemstack;
            if (stack?.Collectible == null) return -1;
            try { return stack.Collectible.GetToolMode(slot, player, blockSel); }
            catch { return -1; }
        }

        private bool EnsureToolMode(int toolMode, BlockPos pos, out bool sent)
        {
            sent = false;
            var player = capi.World.Player;
            var slot = player?.InventoryManager?.ActiveHotbarSlot;
            var stack = slot?.Itemstack;
            if (stack?.Collectible is not ItemChisel)
            {
                InvalidateCachedToolMode();
                return false;
            }
            var block = capi.World.BlockAccessor.GetBlock(pos);
            var blockSel = new BlockSelection(pos, BlockFacing.NORTH, block);
            int actual = ReadActualToolMode(slot, player, blockSel);
            if (actual == toolMode)
            {
                lastToolMode = toolMode;
                lastToolModeStack = stack;
                return true;
            }

            SetToolMode(toolMode, blockSel);
            sent = true;
            var slot2 = player?.InventoryManager?.ActiveHotbarSlot;
            var stack2 = slot2?.Itemstack;
            if (stack2?.Collectible is not ItemChisel || !ReferenceEquals(stack, stack2))
                return false;
            int actual2 = ReadActualToolMode(slot2, player, blockSel);
            if (actual2 != toolMode)
            {
                // ItemChisel may throw before writing the normal-mode attribute
                // (e.g. uninitialized ToolModes); the packet is already sent, so
                // mirror only the normal 0..3 attribute write and re-verify.
                try
                {
                    stack2.Attributes?.SetInt("toolMode", toolMode);
                    slot2.MarkDirty();
                }
                catch { return false; }
                actual2 = ReadActualToolMode(slot2, player, blockSel);
                if (actual2 != toolMode) return false;
            }
            lastToolMode = toolMode;
            lastToolModeStack = stack2;
            return true;
        }

        /// <summary>
        /// Send chisel packet — matches ChiselWiz SingleChiselOperation format.
        /// materialIdx: 0 = first material (used for add), 1 = default (used for remove).
        /// </summary>
        private void SendChiselPacket(BlockPos pos, int x, int y, int z, bool isRemove, byte materialIdx = 1)
        {
            SendChiselPacketAt(pos, x, y, z, isRemove, materialIdx, 1);
        }

        private void SendChiselPacketAt(BlockPos pos, int x, int y, int z, bool isRemove,
            byte materialIdx, int brushSize,
            int sourceX = -1, int sourceY = -1, int sourceZ = -1)
        {
            // CRITICAL: server's ChiselMode.Apply places ADD voxels at
            //     newPos = voxelPos + (ChiselSize × facing.Normali)
            // (verified via IL decompilation). So if we want an ADD at (x, y, z), we must
            // offset the packet's voxelPos in the opposite direction of the chosen facing.
            //
            // For brush=1 (ChiselSize=1) we need the packet's (packetX, packetY, packetZ)
            // + facing.Normali = (x, y, z). For brush>1 ADD the offset is ChiselSize, so
            // ComputeBrushAddPacketPlacement uses target - brushSize * normal instead.
            // For REMOVE ops the facing is ignored — voxelPos is used directly.
            int facing;
            int packetX = x, packetY = y, packetZ = z;
            if (isRemove)
            {
                facing = BlockFacing.indexWEST; // ignored by server for REMOVE
            }
            else if (sourceX >= 0 && sourceY >= 0 && sourceZ >= 0
                && TryExplicitSourceFacing(x, y, z, sourceX, sourceY, sourceZ, brushSize,
                    out facing, out packetX, out packetY, out packetZ))
            {
                // Explicit planned source: packetPos + brushSize * normal == anchor.
            }
            else if (brushSize > 1 && ComputeBrushAddPacketPlacement(x, y, z, brushSize,
                out facing, out packetX, out packetY, out packetZ))
            {
                // Exact placement: packetPos + brushSize * normal == (x, y, z).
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
                if (picked) DiagNoteFacingGoal();

                // Fallback during verification only: read the live BE state in
                // case the goal-neighbour itself didn't land yet this run.
                if (!picked && inVerificationPhase)
                {
                    picked = TryPickSmartFacing(pos, x, y, z,
                        out facing, out packetX, out packetY, out packetZ);
                    if (picked) DiagNoteFacingSmart();
                }

                // Last resort: the Y heuristic (UP for y>0, DOWN for y==0).
                if (!picked)
                {
                    packetX = x; packetZ = z;
                    if (y > 0) { facing = BlockFacing.indexUP;   packetY = y - 1; }
                    else       { facing = BlockFacing.indexDOWN; packetY = 1;     }
                    DiagNoteFacingFallback(y > 0);
                }
            }

            // Fresh 16-byte array per packet: the network layer keeps the reference
            // until serialization, so sharing one buffer would corrupt queued packets.
            var data = new byte[16];
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0, 4), packetX);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4, 4), packetY);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8, 4), packetZ);
            data[12] = isRemove ? (byte)1 : (byte)0;
            // Server reads facing as Int16 (2 bytes), not Int32 — critical alignment.
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(13, 2), (short)facing);
            data[15] = materialIdx;
            SendBlockEntityPacketCounted(pos, 1010, data);

        }

        private static bool TryExplicitSourceFacing(int tx, int ty, int tz,
            int sx, int sy, int sz, int brushSize,
            out int facing, out int packetX, out int packetY, out int packetZ)
        {
            facing = 0; packetX = sx; packetY = sy; packetZ = sz;
            if (sx < 0 || sy < 0 || sz < 0 || sx > 15 || sy > 15 || sz > 15) return false;
            if (brushSize < 1) return false;
            int dx = tx - sx, dy = ty - sy, dz = tz - sz;
            if (dx == brushSize && dy == 0 && dz == 0) { facing = BlockFacing.indexEAST; return true; }
            if (dx == -brushSize && dy == 0 && dz == 0) { facing = BlockFacing.indexWEST; return true; }
            if (dy == brushSize && dx == 0 && dz == 0) { facing = BlockFacing.indexUP; return true; }
            if (dy == -brushSize && dx == 0 && dz == 0) { facing = BlockFacing.indexDOWN; return true; }
            if (dz == brushSize && dx == 0 && dy == 0) { facing = BlockFacing.indexSOUTH; return true; }
            if (dz == -brushSize && dx == 0 && dy == 0) { facing = BlockFacing.indexNORTH; return true; }
            return false;
        }

        // For ADD with brushSize > 1 the server shifts by brushSize * facing.Normal.
        // Pick a packet voxel inside the block so packetPos + brushSize*normal equals
        // the desired cube anchor. Aligned cubes always have such a face.
        internal static bool ComputeBrushAddPacketPlacement(int x, int y, int z, int brushSize,
            out int facing, out int packetX, out int packetY, out int packetZ)
        {
            facing = BlockFacing.indexEAST;
            packetX = x; packetY = y; packetZ = z;
            if (brushSize < 1 || x < 0 || y < 0 || z < 0
                || x + brushSize > 16 || y + brushSize > 16 || z + brushSize > 16)
                return false;
            for (int i = 0; i < FacingCandidates.GetLength(0); i++)
            {
                int f = FacingCandidates[i, 3];
                BlockFacing bf = BlockFacing.ALLFACES[f];
                int px = x - brushSize * bf.Normali.X;
                int py = y - brushSize * bf.Normali.Y;
                int pz = z - brushSize * bf.Normali.Z;
                if (px < 0 || px > 15 || py < 0 || py > 15 || pz < 0 || pz > 15) continue;
                facing = f; packetX = px; packetY = py; packetZ = pz;
                return true;
            }
            return false;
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
            VoxelBlockData goal;
            if (cachedGoalFacingPos != null && cachedGoalFacingPos.Equals(pos))
                goal = cachedGoalFacingData;
            else
            {
                goalBlocksCache.TryGetValue(pos, out goal);
                cachedGoalFacingPos = pos;
                cachedGoalFacingData = goal;
            }
            if (goal == null) return false;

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
                if (!SendHandInteractionCounted(bs,
                        EnumHandInteract.HeldItemAttack,
                        EnumHandInteractNw.CancelHeldItemUse))
                    return false;
                DiagNoteBreakSent();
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
            SendClientPacketCounted(packet);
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
        /// Mirrors the server's selection-box check with the actual PickingRange and
        /// also keeps the configured (potentially smaller) reach cap around block centre.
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

            var entity = player.Entity;
            var eyePos = entity.Pos;
            var eyeOffset = entity.LocalEyePos;
            double eyeX = eyePos.X + eyeOffset.X;
            double eyeY = eyePos.Y + eyeOffset.Y;
            double eyeZ = eyePos.Z + eyeOffset.Z;

            // Configured cap: never exceed the user's smaller reach setting.
            double dx = pos.X + 0.5 - eyeX;
            double dy = pos.Y + 0.5 - eyeY;
            double dz = pos.Z + 0.5 - eyeZ;
            float configured = ModSettings.Instance.ReachDistance + REACH_TOLERANCE;
            if (dx * dx + dy * dy + dz * dz > configured * configured) return false;

            // Server Player.IsInInteractionRangeOf(pos, 0f): dimension match,
            // selection-box distance against the synced PickingRange.
            try
            {
                if (eyePos.Dimension != pos.dimension) return false;
                var accessor = capi.World.BlockAccessor;
                var block = accessor?.GetBlock(pos);
                var boxes = block?.GetSelectionBoxes(accessor, pos);
                float picking = player.WorldData.PickingRange;
                double range = picking > 0f ? picking : GlobalConstants.DefaultPickingRange;
                if (boxes == null || boxes.Length == 0)
                {
                    double bx = eyeX - pos.X, by = eyeY - pos.Y, bz = eyeZ - pos.Z;
                    return bx * bx + by * by + bz * bz < range * range;
                }
                double min = double.PositiveInfinity;
                foreach (var box in boxes)
                {
                    if (box == null) continue;
                    var shifted = box.ToDouble().Translate(pos.X, pos.Y, pos.Z);
                    double d = shifted.ShortestDistanceFrom(eyeX, eyeY, eyeZ);
                    if (d < min) min = d;
                }
                return min <= range;
            }
            catch { return false; }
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
            diagInitCalls++;
            lastEnsureStatus = ENSURE_READY;
            lastEnsureWaitKey = -2;
            lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE;
            lastEnsureBudgetBlocked = false;
            lastEnsureNoInventory = false;
            if (!blockPaletteToMatIdx.TryGetValue(pos, out var blockMap)
                || blockMap == null || blockMap.Count == 0)
            {
                diagInitMapEmpty++;
                materialsInitialized.Add(pos);
                lastEnsureStatus = ENSURE_EMPTYMAP;
                return true;
            }

            // Always observe a fresh BE snapshot. A previously initialized
            // block does not excuse using stale client state.
            bool wasInitialized = materialsInitialized.Contains(pos);
            var be = GetFreshChiselBE(pos);
            if (be == null)
            {
                diagInitBeNull++;
                lastEnsureStatus = ENSURE_MISSING_BE;
                lastEnsureWaitKey = -1;
                lastEnsureWaitKind = MAT_WAIT_BASE;
                return false;
            }
            var effectiveMapping = ActiveMapping;
            if (effectiveMapping == null)
            {
                diagInitNoMapping++;
                lastEnsureStatus = ENSURE_UNAVAILABLE;
                lastEnsureWaitKey = -2;
                lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE;
                return false;
            }

            var ids = be.BlockIds;
            bool allObserved = true;
            int missingBlockId = 0;
            AssetLocation missingLoc = null;
            foreach (var kvp in blockMap.OrderBy(k => k.Value))
            {
                byte paletteIdx = kvp.Key;
                if (!effectiveMapping.TryGet(paletteIdx, out AssetLocation blockLoc))
                { DiagNoteInitMapMiss(pos); lastEnsureStatus = ENSURE_UNAVAILABLE; lastEnsureWaitKey = -2; lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE; return false; }
                var block = capi.World.GetBlock(blockLoc);
                int blockId = block == null ? 0 : (block.Id != 0 ? block.Id : block.BlockId);
                if (blockId == 0)
                { DiagNoteInitIdMiss(pos); lastEnsureStatus = ENSURE_UNAVAILABLE; lastEnsureWaitKey = -2; lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE; return false; }

                if (TryFindSlot(ids, blockId, out _))
                {
                    diagInitReuse++;
                    continue;
                }
                allObserved = false;
                if (missingBlockId == 0)
                {
                    missingBlockId = blockId;
                    missingLoc = blockLoc;
                }
                lastEnsureWaitKey = missingBlockId;
                lastEnsureWaitKind = MAT_WAIT_MISSING;
                // One request in flight per block: never re-request an ID
                // that was already sent until a fresh observation shows it.
                if (MaterialRequestSent(pos, blockId))
                {
                    lastEnsureStatus = ENSURE_PENDING;
                    return false;
                }
            }

            if (allObserved)
            {
                if (wasInitialized) diagInitCached++;
                materialsInitialized.Add(pos);
                lastEnsureStatus = ENSURE_READY;
                return true;
            }

            var player = capi.World.Player;
            if (player == null)
            {
                lastEnsureStatus = ENSURE_UNAVAILABLE;
                lastEnsureWaitKey = -2;
                lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE;
                return false;
            }
            var mouseSlot = player.InventoryManager?.MouseItemSlot;
            if (mouseSlot == null)
            {
                diagInitMouseNull++;
                lastEnsureStatus = ENSURE_UNAVAILABLE;
                lastEnsureWaitKey = -2;
                lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE;
                return false;
            }
            if (mouseSlot.Itemstack != null)
            {
                diagInitMouseBusy++;
                // Never consume or discard the player's held stack (including
                // creative) to make room for a request; wait for a safe cursor.
                SetMouseBusy(true);
                lastEnsureStatus = ENSURE_UNAVAILABLE;
                lastEnsureWaitKey = -2;
                lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE;
                return false;
            }
            SetMouseBusy(false);

            int chiselSlot = FindChiselHotbarSlot();
            if (chiselSlot < 0)
            {
                diagInitNoChisel++;
                SetChiselMissing(true);
                lastEnsureStatus = ENSURE_UNAVAILABLE;
                lastEnsureWaitKey = -2;
                lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE;
                return false;
            }

            if (!CanStartMaterialTransaction())
            {
                lastEnsureStatus = ENSURE_PENDING;
                lastEnsureWaitKey = missingBlockId;
                lastEnsureWaitKind = MAT_WAIT_MISSING;
                lastEnsureBudgetBlocked = true;
                return false;
            }
            bool isCreative = player.WorldData?.CurrentGameMode == EnumGameMode.Creative;
            if (isCreative)
            {
                var mouseInv = player.InventoryManager
                    .GetOwnInventory(GlobalConstants.mousecursorInvClassName) as InventoryBase;
                if (mouseInv == null || mouseInv.Count == 0)
                {
                    diagInitCreativeNoMouse++;
                    RequestMaterialInChat(missingLoc);
                    lastEnsureStatus = ENSURE_UNAVAILABLE;
                    lastEnsureWaitKey = -2;
                    lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE;
                    return false;
                }
                var mouseCursor = mouseInv[0];
                var pickStack = new ItemStack(capi.World.GetBlock(missingLoc), 1);
                mouseCursor.Itemstack = pickStack;
                mouseCursor.MarkDirty();
                SendCreativeStack(mouseInv, 0, pickStack, missingBlockId);
                player.InventoryManager.ActiveHotbarSlotNumber = chiselSlot;
                DiagNoteAddReq(pos, true);
                SendToolModePacket(pos, -1);
                DiscardMouseSlotViaCreativeBlackHole(mouseInv, mouseCursor);
                MarkMaterialRequestSent(pos, missingBlockId);
                SetMaterialMissing(null);
                lastEnsureStatus = ENSURE_REQUESTED;
                lastEnsureWaitKey = missingBlockId;
                lastEnsureWaitKind = MAT_WAIT_MISSING;
                return false;
            }

            var materialSlot = FindInventorySlotWithBlock(missingLoc);
            if (materialSlot == null)
            {
                diagInitNoInv++;
                RequestMaterialInChat(missingLoc);
                lastEnsureStatus = ENSURE_UNAVAILABLE;
                lastEnsureWaitKey = missingBlockId;
                lastEnsureWaitKind = MAT_WAIT_NO_INVENTORY;
                lastEnsureNoInventory = true;
                return false;
            }
            SetMaterialMissing(null);
            ClearMaterialWait(pos, missingBlockId);
            if (!CanStartMaterialTransaction())
            {
                lastEnsureStatus = ENSURE_PENDING;
                lastEnsureWaitKey = missingBlockId;
                lastEnsureWaitKind = MAT_WAIT_MISSING;
                lastEnsureBudgetBlocked = true;
                return false;
            }
            if (!SendAddMaterial(pos, materialSlot, chiselSlot))
            {
                if (lastEnsureBudgetBlocked)
                {
                    lastEnsureStatus = ENSURE_PENDING;
                    lastEnsureWaitKey = missingBlockId;
                    lastEnsureWaitKind = MAT_WAIT_MISSING;
                    return false;
                }
                lastEnsureStatus = ENSURE_UNAVAILABLE;
                lastEnsureWaitKey = -2;
                lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE;
                return false;
            }
            MarkMaterialRequestSent(pos, missingBlockId);
            lastEnsureStatus = ENSURE_REQUESTED;
            lastEnsureWaitKey = missingBlockId;
            lastEnsureWaitKind = MAT_WAIT_MISSING;
            return false;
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
                SendClientPacketCounted(packet);
                diagNetStack++;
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
                SendClientPacketCounted(packet);
                diagNetDrop++;
            }
            catch { /* harmless — failure leaves a stale mouse stack but UI still works */ }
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

        private const int ENSURE_READY = 0, ENSURE_REQUESTED = 1, ENSURE_PENDING = 2,
            ENSURE_MISSING_BE = 3, ENSURE_UNAVAILABLE = 4, ENSURE_EMPTYMAP = 5;
        private int lastEnsureStatus = ENSURE_READY;
        private int lastEnsureWaitKey = -1;
        private int lastEnsureWaitKind = MAT_WAIT_UNAVAILABLE;
        private bool lastEnsureBudgetBlocked;
        private bool lastEnsureNoInventory;

        private const int RES_OK = 0, RES_MISSING = 1, RES_UNAVAILABLE = 2;

        private enum MatPrepare { Allowed, NeedWait, AbortUnavailable }

        private BlockEntityChisel GetFreshChiselBE(BlockPos pos)
            => capi.World.BlockAccessor.GetBlockEntity(pos) as BlockEntityChisel;

        private bool TryResolvePaletteTarget(byte paletteIdx, out int blockId,
            out bool mapped, out bool unavailable)
        {
            blockId = 0; mapped = false; unavailable = false;
            var mapping = ActiveMapping;
            if (mapping == null) return true;               // unmapped -> base
            if (!mapping.TryGet(paletteIdx, out AssetLocation loc)) return true;
            mapped = true;
            var block = capi.World.GetBlock(loc);
            if (block == null) { unavailable = true; return false; }
            blockId = block.Id != 0 ? block.Id : block.BlockId;
            if (blockId == 0) { unavailable = true; return false; }
            return true;
        }

        private static bool TryFindSlot(int[] ids, int blockId, out int slot)
        {
            slot = -1;
            if (ids == null) return false;
            int lim = Math.Min(ids.Length, 255);
            for (int i = 0; i < lim; i++)
                if (ids[i] == blockId) { slot = i; return true; }
            return false;
        }

        private static bool HasBaseSlot(int[] ids)
            => ids != null && ids.Length > 0 && ids[0] != 0;

        private void NoteMissingIds(int[] ids, bool targetKnown)
        {
            if (ids == null) diagV4NullIds++;
            else if (ids.Length == 0) diagV4EmptyIds++;
            else
            {
                bool any = false;
                for (int i = 0; i < ids.Length && i < 255; i++)
                    if (ids[i] != 0) { any = true; break; }
                if (!any) diagV4EmptyIds++;
                else if (targetKnown) diagV4PartialMissing++;
            }
        }

        private void DiagRecordActualSlot(int slot, BlockPos pos, byte palette, bool mapped)
        {
            int idx = slot >= 0 && slot < 16 ? slot : 16;
            diagV4ActualSlot[idx]++;
            if (!mapped) return;
            if (blockPaletteToMatIdx.TryGetValue(pos, out var planned)
                && planned != null && planned.TryGetValue(palette, out byte predicted)
                && predicted != slot)
                diagV4Remapped++;
        }

        /// <summary>
        /// Mandatory pre-dispatch gate for every operation (including pure
        /// REMOVE and temporary-support cleanup): all mapped materials must be
        /// freshly observed, the block must expose its positive base slot, and
        /// the player cursor must be empty before any tool-mode switch or send.
        /// </summary>
        private bool GateDispatch(ChiselOperation op, long now, out string abortReason)
        {
            abortReason = null;
            if (!EnsureMaterialsForBlock(op.Block))
            {
                if (lastEnsureBudgetBlocked) return false;
                if (WaitThenMaybeAbort(op.Block, lastEnsureWaitKey,
                        lastEnsureWaitKind, now, out abortReason))
                    return false;
                return false;
            }

            var be = GetFreshChiselBE(op.Block);
            if (be == null || !HasBaseSlot(be.BlockIds))
            {
                if (be != null) NoteMissingIds(be.BlockIds, false);
                if (WaitThenMaybeAbort(op.Block, -1, MAT_WAIT_BASE, now,
                        out abortReason))
                    return false;
                return false;
            }

            if (!PlayerSafeForDispatch(op.Block, now, out abortReason))
                return false;
            ClearSatisfiedMaterialWaits(op.Block, be.BlockIds);
            return true;
        }

        private bool PlayerSafeForDispatch(BlockPos block, long now,
            out string abortReason)
        {
            abortReason = null;
            var player = capi.World.Player;
            var mouseSlot = player?.InventoryManager?.MouseItemSlot;
            if (mouseSlot == null || mouseSlot.Itemstack != null)
            {
                SetMouseBusy(true);
                WaitThenMaybeAbort(block, -2, MAT_WAIT_UNAVAILABLE, now,
                    out abortReason);
                return false;
            }
            SetMouseBusy(false);
            if (!ChiselDetector())
            {
                SetChiselMissing(true);
                WaitThenMaybeAbort(block, -2, MAT_WAIT_UNAVAILABLE, now,
                    out abortReason);
                return false;
            }
            SetChiselMissing(false);
            return true;
        }

        /// <summary>
        /// Fresh-BE gate for one dispatch. Slot 0 is only valid for the
        /// placed base/support; mapped ADD and swap REMOVE require the actual
        /// target block ID in the CURRENT BlockIds array (no cached BE/map).
        /// </summary>
        private MatPrepare PrepareOpMaterial(ChiselOperation op, long now,
            out byte slot, out int waitKey, out int waitKind)
        {
            slot = 0; waitKey = -1; waitKind = MAT_WAIT_MISSING;
            if (op.IsRemove && !op.MaterialRemove)
            {
                slot = 1;
                return MatPrepare.Allowed;
            }

            bool isSupport = !op.IsRemove && op.UseBaseMaterial;
            if (isSupport)
            {
                var be = GetFreshChiselBE(op.Block);
                if (be == null) { diagV4NoBe++; waitKind = MAT_WAIT_BASE; return MatPrepare.NeedWait; }
                var ids = be.BlockIds;
                if (!HasBaseSlot(ids))
                {
                    NoteMissingIds(ids, false);
                    waitKind = MAT_WAIT_BASE;
                    return MatPrepare.NeedWait;
                }
                slot = 0;
                diagLastResolveKind = DIAG_SK_UNMAP;
                diagLastResolveNoIds = ids == null;
                DiagRecordActualSlot(0, op.Block, op.PaletteIdx, false);
                diagV4BaseSupport++;
                return MatPrepare.Allowed;
            }

            if (!TryResolvePaletteTarget(op.PaletteIdx, out int blockId,
                    out bool mapped, out bool unavailable))
            {
                if (unavailable)
                {
                    diagV4Unavailable++;
                    diagLastResolveKind = DIAG_SK_NOID;
                    return MatPrepare.AbortUnavailable;
                }
            }

            if (!mapped)
            {
                // Mapped palette absent => intentional base material. Still
                // require a live fresh BE with its real slot 0 before sending.
                var be = GetFreshChiselBE(op.Block);
                if (be == null) { diagV4NoBe++; waitKind = MAT_WAIT_BASE; return MatPrepare.NeedWait; }
                var ids = be.BlockIds;
                if (!HasBaseSlot(ids))
                {
                    NoteMissingIds(ids, false);
                    waitKind = MAT_WAIT_BASE;
                    return MatPrepare.NeedWait;
                }
                slot = 0;
                diagLastResolveKind = DIAG_SK_UNMAP;
                diagLastResolveNoIds = ids == null;
                if (!op.IsRemove)
                {
                    diagV4BaseAdd++;
                    DiagRecordActualSlot(0, op.Block, op.PaletteIdx, false);
                }
                return MatPrepare.Allowed;
            }

            waitKey = blockId;
            var beM = GetFreshChiselBE(op.Block);
            if (beM == null)
            {
                diagV4NoBe++;
                lastEnsureStatus = ENSURE_MISSING_BE;
                waitKind = MAT_WAIT_MISSING;
                return MatPrepare.NeedWait;
            }
            var idsM = beM.BlockIds;
            if (TryFindSlot(idsM, blockId, out int foundSlot))
            {
                slot = foundSlot >= 0 && foundSlot < 256 ? (byte)foundSlot : (byte)0;
                DiagRecordActualSlot(foundSlot, op.Block, op.PaletteIdx, true);
                diagLastResolveKind = foundSlot == 0 ? DIAG_SK_UNMAP : DIAG_SK_PRIMARY;
                diagLastResolveNoIds = idsM == null;
                return MatPrepare.Allowed;
            }

            NoteMissingIds(idsM, true);
            bool pendingRequest = MaterialRequestSent(op.Block, blockId);
            // Ask EnsureMaterialsForBlock to request once if not sent yet.
            if (!pendingRequest)
            {
                EnsureMaterialsForBlock(op.Block);
                if (lastEnsureStatus == ENSURE_READY)
                {
                    // Re-read fresh BE in case the observation became current.
                    var be2 = GetFreshChiselBE(op.Block);
                    if (be2 != null && TryFindSlot(be2.BlockIds, blockId, out int s2))
                    {
                        slot = (byte)s2;
                        DiagRecordActualSlot(s2, op.Block, op.PaletteIdx, true);
                        diagLastResolveKind = s2 == 0 ? DIAG_SK_UNMAP : DIAG_SK_PRIMARY;
                        return MatPrepare.Allowed;
                    }
                }
                pendingRequest = MaterialRequestSent(op.Block, blockId);
            }
            else lastEnsureStatus = ENSURE_PENDING;

            diagLastResolveKind = DIAG_SK_UNRESOLVED;
            diagLastResolveNoIds = idsM == null;
            if (lastEnsureNoInventory)
                waitKind = MAT_WAIT_NO_INVENTORY;
            else if (lastEnsureStatus == ENSURE_UNAVAILABLE && !pendingRequest)
                waitKind = MAT_WAIT_UNAVAILABLE;
            else
                waitKind = MAT_WAIT_MISSING;
            return MatPrepare.NeedWait;
        }

        private bool MaterialRequestSent(BlockPos pos, int blockId)
        {
            return blockId > 0 && materialRequestedIds.TryGetValue(pos, out var set)
                && set.Contains(blockId);
        }

        private void MarkMaterialRequestSent(BlockPos pos, int blockId)
        {
            if (!materialRequestedIds.TryGetValue(pos, out var set))
            {
                set = new HashSet<int>();
                materialRequestedIds[pos] = set;
            }
            set.Add(blockId);
        }

        private bool WaitThenMaybeAbort(BlockPos pos, int key, int kind, long now,
            out string abortReason)
        {
            abortReason = null;
            if (!materialWaits.TryGetValue(pos, out var waits))
            {
                waits = new Dictionary<int, MaterialWait>();
                materialWaits[pos] = waits;
            }
            if (kind == MAT_WAIT_NO_INVENTORY)
            {
                // Genuine absent inventory is not a refusal: keep the HUD
                // warning and never consume the abort timer. Reset the timer
                // on every tick so a late restock starts a fresh bounded wait.
                if (waits.TryGetValue(key, out var absent)
                    && absent.Kind == MAT_WAIT_NO_INVENTORY
                    && absent.LastTick == diagTicks)
                    return false;
                waits[key] = new MaterialWait
                {
                    SinceMs = now, Attempts = 0, Kind = MAT_WAIT_NO_INVENTORY,
                    LastTick = diagTicks
                };
                diagV4Wait++;
                return false;
            }
            if (!waits.TryGetValue(key, out var w))
            {
                w = new MaterialWait { SinceMs = now, Attempts = 0, Kind = kind };
            }
            else if (w.Kind == MAT_WAIT_NO_INVENTORY)
            {
                w = new MaterialWait { SinceMs = now, Attempts = 0, Kind = kind };
            }
            else if (w.Attempts > 0 && w.LastTick == diagTicks)
                return false; // one counted wait check per tick for this key
            else if (kind == MAT_WAIT_MISSING && w.Kind == MAT_WAIT_UNAVAILABLE)
                w.Kind = MAT_WAIT_MISSING;
            else if (kind == MAT_WAIT_STOCK && w.Kind != MAT_WAIT_BASE)
                w.Kind = MAT_WAIT_STOCK;
            else if (kind == MAT_WAIT_REBUILD)
                w.Kind = MAT_WAIT_REBUILD;
            if (w.Kind == MAT_WAIT_BASE && kind == MAT_WAIT_BASE) { }
            else if (kind == MAT_WAIT_BASE) w.Kind = MAT_WAIT_BASE;
            if (w.Kind == MAT_WAIT_BASE) diagV4BaseWait++;
            w.Attempts++;
            w.LastTick = diagTicks;
            long elapsed = now >= w.SinceMs ? now - w.SinceMs : 0;
            if (elapsed > diagV4WaitMsMax) diagV4WaitMsMax = (int)Math.Min(int.MaxValue, elapsed);
            long limit = capi.IsSinglePlayer ? MAT_WAIT_TIMEOUT_SP_MS : MAT_WAIT_TIMEOUT_MP_MS;
            bool timeout = elapsed >= limit || w.Attempts >= MAT_WAIT_MAX_ATTEMPTS;
            diagV4Wait++;
            waits[key] = w;
            if (!timeout) return false;

            waits.Remove(key);
            NoteFailBlock(pos);
            if (w.Kind == MAT_WAIT_BASE)
            {
                diagV4BaseTimeout++;
                abortReason = "materialBaseUnavailable";
            }
            else if (w.Kind == MAT_WAIT_UNAVAILABLE)
            {
                diagV4Unavailable++;
                abortReason = "materialUnavailable";
            }
            else if (w.Kind == MAT_WAIT_STOCK)
            {
                diagV4StockTimeout++;
                abortReason = "materialStockUnavailable";
            }
            else if (w.Kind == MAT_WAIT_REBUILD)
            {
                abortReason = "rebuildStateUnconfirmed";
            }
            else
            {
                diagV4Timeout++;
                abortReason = "materialWaitTimeout";
            }
            return true;
        }

        private void ClearMaterialWait(BlockPos pos, int key)
        {
            if (key < STOCK_WAIT_KEY || !materialWaits.TryGetValue(pos, out var waits)) return;
            waits.Remove(key);
            if (waits.Count == 0) materialWaits.Remove(pos);
        }

        private void ClearSatisfiedMaterialWaits(BlockPos pos, int[] ids)
        {
            if (!materialWaits.TryGetValue(pos, out var waits)) return;
            waits.Remove(-1);
            waits.Remove(-2);
            if (ids != null)
                for (int i = 0; i < ids.Length; i++)
                    if (ids[i] > 0) waits.Remove(ids[i]);
            if (waits.Count == 0) materialWaits.Remove(pos);
        }

        private void ResetMaterialTracking(bool clearRequests)
        {
            pendingChiselConversions.Clear();
            materialWaits.Clear();
            rebuildMeta.Clear();
            rebuildPreflightPassed.Clear();
            temporarySupports.Clear();
            pendingDiffMaterialBlocks.Clear();
            pendingDestructiveSwaps.Clear();
            pendingAddReservations.Clear();
            if (clearRequests) materialRequestedIds.Clear();
        }

        internal Dictionary<BlockPos, HashSet<int>> SnapshotMaterialRequests()
        {
            var copy = new Dictionary<BlockPos, HashSet<int>>();
            foreach (var kvp in materialRequestedIds)
            {
                var ids = new HashSet<int>();
                foreach (int id in kvp.Value)
                    if (id > 0) ids.Add(id);
                if (ids.Count > 0)
                    copy[new BlockPos(kvp.Key.X, kvp.Key.Y, kvp.Key.Z)] = ids;
            }
            return copy;
        }

        internal void RestoreMaterialRequests(
            Dictionary<BlockPos, HashSet<int>> saved)
        {
            if (saved == null) return;
            foreach (var kvp in saved)
            {
                if (kvp.Key == null || kvp.Value == null) continue;
                foreach (int id in kvp.Value)
                    if (id > 0) MarkMaterialRequestSent(kvp.Key, id);
            }
        }

        private void ResetMaterialWaitTimers()
        {
            materialWaits.Clear();
            foreach (var list in temporarySupports.Values)
                foreach (var rec in list)
                    if (rec.CleanupAttempts > 0 || rec.CleanupSinceMs > 0)
                    {
                        rec.CleanupAttempts = 0;
                        rec.CleanupSinceMs = 0;
                        rec.CleanupLastTick = 0;
                    }
        }

        private void DiagNoteVerificationSupport(BlockPos pos, int x, int y, int z)
        {
            if (!temporarySupports.TryGetValue(pos, out var list)) return;
            foreach (var rec in list)
                if (!rec.VerifyNoted && (rec.TimedOut || !rec.CleanupRemoved)
                    && rec.Sx == x && rec.Sy == y && rec.Sz == z)
                {
                    rec.VerifyNoted = true;
                    diagV4CallbackCleanup++;
                    return;
                }
        }

        private void RecordSupportSent(ChiselOperation op)
        {
            if (!op.UseBaseMaterial || op.TargetX < 0) return;
            if (!temporarySupports.TryGetValue(op.Block, out var list))
            {
                list = new List<SupportRecord>();
                temporarySupports[op.Block] = list;
            }
            foreach (var rec in list)
                if (!rec.CleanupRemoved && rec.Sx == op.X && rec.Sy == op.Y && rec.Sz == op.Z)
                    return;
            list.Add(new SupportRecord
            {
                Block = op.Block, Sx = op.X, Sy = op.Y, Sz = op.Z,
                Tx = op.TargetX, Ty = op.TargetY, Tz = op.TargetZ,
                TargetPalette = op.TargetPalette
            });
        }

        private void ScheduleCleanupAfterAdd(ChiselOperation op)
        {
            if (!temporarySupports.TryGetValue(op.Block, out var list)) return;
            foreach (var rec in list)
            {
                if (rec.CleanupScheduled || rec.CleanupRemoved
                    || rec.Tx != op.X || rec.Ty != op.Y || rec.Tz != op.Z
                    || rec.TargetPalette != op.PaletteIdx) continue;
                var cleanup = new ChiselOperation(op.Block, rec.Sx, rec.Sy, rec.Sz,
                    1, isRemove: true, paletteIdx: rec.TargetPalette);
                cleanup.IsSupportCleanup = true;
                cleanup.TargetX = rec.Tx; cleanup.TargetY = rec.Ty; cleanup.TargetZ = rec.Tz;
                cleanup.PaletteIdx = rec.TargetPalette;
                rec.CleanupScheduled = true;
                operationQueue.Add(cleanup);
                diagV4CleanupSched++;
                return;
            }
        }

        // 0 = removed without sending, 1 = send ordinary REMOVE now, 2 = defer.
        private int StepSupportCleanup(ChiselOperation op, long now, out SupportRecord rec)
        {
            rec = null;
            if (temporarySupports.TryGetValue(op.Block, out var list))
                foreach (var r in list)
                    if (!r.CleanupRemoved && r.CleanupScheduled
                        && r.Sx == op.X && r.Sy == op.Y && r.Sz == op.Z)
                    { rec = r; break; }
            if (rec == null)
            {
                operationQueue.RemoveAt(currentIndex);
                return 0;
            }

            bool converted = false, supportPresent = false, targetObserved = false;
            var be = GetFreshChiselBE(op.Block);
            if (be != null)
            {
                BoolArray16x16x16 vox = null;
                byte[,,] mats = null;
                try { be.ConvertToVoxels(out vox, out mats); } catch { vox = null; }
                if (vox != null)
                {
                    try
                    {
                        supportPresent = vox[rec.Sx, rec.Sy, rec.Sz];
                        converted = true;
                    }
                    catch { converted = false; }
                    if (converted && !supportPresent)
                    {
                        rec.CleanupRemoved = true;
                        diagV4CleanupGone++;
                        operationQueue.RemoveAt(currentIndex);
                        return 0;
                    }
                    if (converted && vox[rec.Tx, rec.Ty, rec.Tz] && mats != null
                        && TryResolvePaletteTarget(rec.TargetPalette,
                            out int targetId, out bool mapped, out bool unavailable)
                        && !unavailable)
                    {
                        var ids = be.BlockIds;
                        if (ids != null && ids.Length > 0)
                        {
                            if (!mapped) targetId = ids.Length > 0 ? ids[0] : 0;
                            if (targetId != 0)
                            {
                                byte m = mats[rec.Tx, rec.Ty, rec.Tz];
                                if (m < ids.Length && ids[m] == targetId) targetObserved = true;
                            }
                        }
                    }
                }
            }
            if (converted && supportPresent && targetObserved) return 1;

            if (rec.CleanupAttempts > 0 && rec.CleanupLastTick == diagTicks) return 2;
            if (rec.CleanupAttempts == 0) rec.CleanupSinceMs = now;
            rec.CleanupAttempts++;
            rec.CleanupLastTick = diagTicks;
            long elapsed = now >= rec.CleanupSinceMs ? now - rec.CleanupSinceMs : 0;
            if (elapsed > diagV4WaitMsMax) diagV4WaitMsMax = (int)Math.Min(int.MaxValue, elapsed);
            diagV4Wait++;
            long limit = capi.IsSinglePlayer ? MAT_WAIT_TIMEOUT_SP_MS : MAT_WAIT_TIMEOUT_MP_MS;
            if (rec.CleanupAttempts >= CLEANUP_WAIT_MAX_ATTEMPTS || elapsed >= limit)
            {
                rec.CleanupRemoved = true;
                rec.TimedOut = true;
                diagV4CleanupTimeout++;
                operationQueue.RemoveAt(currentIndex);
                return 0;
            }
            return 2;
        }

        private bool DeferBlockGroup(BlockPos block)
        {
            if (block == null || currentIndex < 0 || currentIndex >= operationQueue.Count)
                return false;
            int total = operationQueue.Count;
            int write = currentIndex;
            var moved = new List<ChiselOperation>();
            for (int read = currentIndex; read < total; read++)
            {
                var o = operationQueue[read];
                if (o.Block != null && o.Block.Equals(block))
                    moved.Add(o);
                else
                    operationQueue[write++] = o;
            }
            if (moved.Count == 0 || write == total) return false;
            if (write < total) operationQueue.RemoveRange(write, total - write);
            operationQueue.AddRange(moved);
            return true;
        }

        /// <summary>
        /// Resolves the actual MaterialIds slot for a palette color from a
        /// fresh BE BlockIds snapshot. No local mirror, no predicted map and
        /// no cached BE: missing or unmapped-only cases return 0.
        /// </summary>
        private byte ResolveAddMatIdx(ChiselOperation op)
        {
            diagLastResolveNoIds = false;
            if (op.UseBaseMaterial)
            {
                diagLastResolveKind = DIAG_SK_UNRESOLVED;
                return 0;
            }
            var mapping = ActiveMapping;
            if (mapping == null) { diagLastResolveKind = DIAG_SK_UNMAP; return 0; }
            if (!mapping.TryGet(op.PaletteIdx, out AssetLocation blockLoc))
            {
                diagLastResolveKind = DIAG_SK_UNMAP;
                return 0;
            }
            var block = capi.World.GetBlock(blockLoc);
            int blockId = block != null ? (block.Id != 0 ? block.Id : block.BlockId) : 0;
            if (blockId == 0) { diagLastResolveKind = DIAG_SK_NOID; return 0; }

            var be = GetFreshChiselBE(op.Block);
            bool diagNoIds = be?.BlockIds == null;
            if (TryFindSlot(be?.BlockIds, blockId, out int slot))
            {
                diagLastResolveKind = slot == 0 ? DIAG_SK_UNMAP : DIAG_SK_PRIMARY;
                diagLastResolveNoIds = diagNoIds;
                return slot >= 0 && slot < 256 ? (byte)slot : (byte)0;
            }
            diagLastResolveKind = DIAG_SK_UNRESOLVED;
            diagLastResolveNoIds = diagNoIds;
            return 0;
        }

        /// <summary>
        /// Requests one material addition through the server: pick up the
        /// block stack, send Packet_ToolMode { Mode = -1, pos }, return the
        /// remainder. No local AddMaterial mirror; caller records the request
        /// only after this returns true.
        /// </summary>
        private bool SendAddMaterial(BlockPos pos, ItemSlot materialSlot, int chiselSlot)
        {
            var be = GetFreshChiselBE(pos);
            if (be == null) { DiagNoteAddFail(pos, DIAG_ADD_FAIL_NOBE); return false; }

            var block = materialSlot.Itemstack?.Block;
            if (block == null || block.Id == 0) { DiagNoteAddFail(pos, DIAG_ADD_FAIL_BLOCK); return false; }
            int qty = materialSlot.Itemstack.StackSize;
            if (qty <= 0) { DiagNoteAddFail(pos, DIAG_ADD_FAIL_QTY); return false; }

            // Skip any fresh observation that already holds the target ID.
            if (TryFindSlot(be.BlockIds, block.Id, out _)) return true;
            if (!CanStartMaterialTransaction())
            {
                lastEnsureBudgetBlocked = true;
                return false;
            }

            // Server-side sync via toolmode=-1 packet.
            // Use inventory.ActivateSlot(slotId, mouseSlot, ref op) — this simulates the
            // standard player-click on the slot: moves items AND returns the packet needed
            // to sync with the server. (TryPutInto only does client-side move + returns int quantity.)
            var invMgr = capi.World.Player.InventoryManager;
            var mouseSlot = invMgr.MouseItemSlot;
            var sourceInv = materialSlot.Inventory;
            int sourceSlotId = sourceInv.GetSlotId(materialSlot);
            if (sourceSlotId < 0) { DiagNoteAddFail(pos, DIAG_ADD_FAIL_SRC); return false; }

            var pickupOp = new ItemStackMoveOperation(capi.World,
                EnumMouseButton.Left, 0, EnumMergePriority.AutoMerge, qty);
            object pickupPkt = sourceInv.ActivateSlot(sourceSlotId, mouseSlot, ref pickupOp);

            if (mouseSlot.Itemstack == null) { DiagNoteAddFail(pos, DIAG_ADD_FAIL_MOUSE); return false; }

            if (pickupPkt is Packet_Client pc1)
            {
                SendClientPacketCounted(pc1);
                diagNetPickup++;
            }

            invMgr.ActiveHotbarSlotNumber = chiselSlot;
            DiagNoteAddReq(pos, false);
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
                {
                    SendClientPacketCounted(pc2);
                    diagNetReturn++;
                }
            }

            return true;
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
            SendClientPacketCounted(packet);
            DiagNoteAddPacket(pos, mode);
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
                        : null,
                    RotationX = myVox.GetRotationX(),
                    RotationY = myVox.GetRotationY(),
                    RotationZ = myVox.GetRotationZ(),
                    CenterInBlockEnvelope = myVox.GetCenterInBlockEnvelope(),
                    CarveMode = PreserveSurroundings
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
