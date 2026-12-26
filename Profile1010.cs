using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace AutomaticChiselling
{
    // Temporary singleplayer-only diagnostics for the server chisel packet path.
    // Passive Harmony hooks only; no game state is modified and all timing stays
    // inside this process. Aggregate output is bounded and rate-limited.
    internal static class Profile1010
    {
        internal const string HarmonyId = "AutomaticChiselling.Profile1010";
        internal const int MaxIntervalLines = 80;
        internal static long IntervalMs = 1000;

        internal const string RebuildIlSha256 = "061990090f306301cb8f99c848b77aa5cf83ed3fcb65af74d2315d6654e2f6f1";
        internal static string ExpectedRebuildIlSha256 = RebuildIlSha256;

        const int StageCount = 10;
        const int MaxDepth = 32;
        const int RebuildStage = 3;
        const int RebuildPhaseCount = 5;
        const int BucketCount = 6;
        const int FullPhaseMask = (1 << RebuildPhaseCount) - 1;

        static readonly string[] RebuildPhaseKeys = { "cub", "abs", "ao", "beh", "rem" };
        static readonly int[] MarkFrom = { 4, 0, 1, 2, 4, 3 };
        static readonly int[] MarkTo = { 0, 1, 2, 4, 3, 4 };

        static readonly string[] StageKeys =
        {
            "onrcv", "upd", "conv", "reb", "rsb", "rsv", "unb", "tnb", "tnr", "mkd"
        };

        sealed class TargetSpec
        {
            public readonly string Key;
            public readonly string TypeName;
            public readonly string MethodName;
            public readonly int Stage;
            public readonly string[] ParamTypes;

            public TargetSpec(string key, string typeName, string methodName, int stage, params string[] paramTypes)
            {
                Key = key;
                TypeName = typeName;
                MethodName = methodName;
                Stage = stage;
                ParamTypes = paramTypes;
            }
        }

        static readonly TargetSpec[] Specs =
        {
            new TargetSpec("onrcv", "Vintagestory.GameContent.BlockEntityChisel", "OnReceivedClientPacket", 0,
                "Vintagestory.API.Common.IPlayer", "System.Int32", "System.Byte[]"),
            new TargetSpec("upd", "Vintagestory.GameContent.BlockEntityChisel", "UpdateVoxel", 1,
                "Vintagestory.API.Common.IPlayer", "Vintagestory.API.Common.ItemSlot", "Vintagestory.API.MathTools.Vec3i",
                "Vintagestory.API.MathTools.BlockFacing", "System.Boolean"),
            new TargetSpec("conv", "Vintagestory.GameContent.BlockEntityMicroBlock", "ConvertToVoxels", 2,
                "Vintagestory.GameContent.BoolArray16x16x16", "System.Byte[,,]"),
            new TargetSpec("reb", "Vintagestory.GameContent.BlockEntityMicroBlock", "RebuildCuboidList", 3,
                "Vintagestory.GameContent.BoolArray16x16x16", "System.Byte[,,]"),
            new TargetSpec("rsb", "Vintagestory.GameContent.BlockEntityChisel", "RegenSelectionBoxes", 4,
                "Vintagestory.API.Common.IWorldAccessor", "Vintagestory.API.Common.IPlayer"),
            new TargetSpec("rsv", "Vintagestory.GameContent.BlockEntityChisel", "RegenSelectionVoxelBoxes", 5,
                "System.Boolean", "System.Int32"),
            new TargetSpec("unb", "Vintagestory.GameContent.BlockEntityMicroBlock", "UpdateNeighbors", 6,
                "Vintagestory.GameContent.BlockEntityMicroBlock"),
            new TargetSpec("tnb", "Vintagestory.Common.BlockAccessorBase", "TriggerNeighbourBlockUpdate", 7,
                "Vintagestory.API.MathTools.BlockPos"),
            new TargetSpec("tnr", "Vintagestory.Common.BlockAccessorReadLockfree", "TriggerNeighbourBlockUpdate", 8,
                "Vintagestory.API.MathTools.BlockPos"),
            new TargetSpec("mkd", "Vintagestory.API.Common.BlockEntity", "MarkDirty", 9,
                "System.Boolean", "Vintagestory.API.Common.IPlayer")
        };

        struct StageAccum
        {
            public long Calls;
            public long InclTicks;
            public long ExclTicks;
            public long InclMax;
            public long ExclMax;
            public long AllocSum;
            public long AllocMax;
            public long ExclAllocSum;
            public long ExclAllocMax;
            public long Errors;
        }

        struct CountAccum
        {
            public long N;
            public long CubSum;
            public long CubMax;
            public long VoxSum;
            public long VoxMax;
            public long MatSum;
            public long MatMax;

            public void Add(long cub, long vox, long mat)
            {
                N++;
                CubSum += cub;
                if (cub > CubMax) CubMax = cub;
                VoxSum += vox;
                if (vox > VoxMax) VoxMax = vox;
                MatSum += mat;
                if (mat > MatMax) MatMax = mat;
            }
        }

        struct PhaseAccum
        {
            public long Seen;
            public long TicksSum;
            public long TicksMax;
        }

        struct BucketAccum
        {
            public long N;
            public long CubSum;
            public long VoxSum;
            public long MatSum;
            public long MsTicks;
            public long P0;
            public long P1;
            public long P2;
            public long P3;
            public long P4;

            public void AddPhase(int phase, long ticks)
            {
                switch (phase)
                {
                    case 0: P0 += ticks; break;
                    case 1: P1 += ticks; break;
                    case 2: P2 += ticks; break;
                    case 3: P3 += ticks; break;
                    case 4: P4 += ticks; break;
                }
            }

            public long PhaseTicks(int phase)
            {
                switch (phase)
                {
                    case 0: return P0;
                    case 1: return P1;
                    case 2: return P2;
                    case 3: return P3;
                    case 4: return P4;
                    default: return 0;
                }
            }
        }

        sealed class RebuildSample
        {
            public object Instance;
            public int PreCub;
            public long PreVox;
            public int PreMat;
            public bool PreOk;
            public int PostCub;
            public long PostVox;
            public int PostMat;
            public int CurrentPhase;
            public long PhaseStartTs;
            public int PhaseMask;
            public int Errors;
            public readonly long[] Ticks = new long[RebuildPhaseCount];

            public void Reset()
            {
                Instance = null;
                PreCub = PostCub = PreMat = PostMat = 0;
                PreVox = PostVox = 0;
                PreOk = false;
                CurrentPhase = 4;
                PhaseStartTs = 0;
                PhaseMask = 0;
                Errors = 0;
                Array.Clear(Ticks, 0, Ticks.Length);
            }

            public void AddPhase(int phase, long ticks)
            {
                if (ticks < 0) ticks = 0;
                if (phase >= 0 && phase < Ticks.Length) Ticks[phase] += ticks;
            }

            public long PhaseTicks(int phase)
            {
                return phase >= 0 && phase < Ticks.Length ? Ticks[phase] : 0;
            }
        }

        sealed class RebuildAccum
        {
            public long Samples;
            public long Valid;
            public long Errors;
            public long Incomplete;
            public long SnapshotCount;
            public long SnapshotTicks;
            public long GapTicks;
            public CountAccum Pre;
            public CountAccum Post;
            public readonly PhaseAccum[] Phases = new PhaseAccum[RebuildPhaseCount];
            public readonly BucketAccum[] Buckets = new BucketAccum[BucketCount];

            public void Reset()
            {
                Samples = Valid = Errors = Incomplete = 0;
                SnapshotCount = SnapshotTicks = GapTicks = 0;
                Pre = new CountAccum();
                Post = new CountAccum();
                Array.Clear(Phases, 0, Phases.Length);
                Array.Clear(Buckets, 0, Buckets.Length);
            }
        }

        struct Frame
        {
            public int Stage;
            public long StartTs;
            public long StartAlloc;
            public long ChildTicks;
            public long ChildAlloc;
            public int Gc0;
            public int Gc1;
            public int Gc2;
            public RebuildSample Rebuild;
            public bool RebuildActive;
        }

        [ThreadStatic] static Frame[] t_frames;
        [ThreadStatic] static int t_depth;
        [ThreadStatic] static bool t_active;

        static readonly Dictionary<MethodBase, int> StageByMethod = new Dictionary<MethodBase, int>();
        static readonly StageAccum[] WindowStats = new StageAccum[StageCount];
        static readonly StageAccum[] TotalStats = new StageAccum[StageCount];
        static readonly RebuildAccum WindowRebuild = new RebuildAccum();
        static readonly RebuildAccum TotalRebuild = new RebuildAccum();

        static Harmony harmony;
        static ICoreClientAPI api;
        static ILogger logger;
        static volatile bool active;
        static long activatedTs;
        static long lastEmitTs;
        static int linesEmitted;
        static string unavailableKeys = "none";
        static long windowGc0;
        static long windowGc1;
        static long windowGc2;
        static long totalGc0;
        static long totalGc1;
        static long totalGc2;
        static long instrumentationErrors;

        static MethodInfo rootPrefix;
        static MethodInfo rootFinalizer;
        static MethodInfo innerPrefix;
        static MethodInfo innerFinalizer;
        static MethodInfo rebuildTranspiler;
        static MethodInfo rebuildMarkerMethod;
        static FieldInfo rebuildCuboidsField;
        static bool rebuildProbeActive;

        static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = null;
                try { t = asm.GetType(fullName, false); } catch { }
                if (t != null) return t;
            }
            return null;
        }

        static string NormalizeTypeName(Type t)
        {
            if (t.IsByRef) t = t.GetElementType();
            return t.FullName ?? t.Name;
        }

        static bool Matches(MethodInfo m, string[] paramTypes)
        {
            var ps = m.GetParameters();
            if (ps.Length != paramTypes.Length) return false;
            for (int i = 0; i < ps.Length; i++)
                if (NormalizeTypeName(ps[i].ParameterType) != paramTypes[i]) return false;
            return true;
        }

        static MethodInfo ResolveTarget(TargetSpec spec, out string reason)
        {
            reason = null;
            var type = FindType(spec.TypeName);
            if (type == null) { reason = "type_missing"; return null; }
            MethodInfo found = null;
            try
            {
                foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != spec.MethodName || !Matches(m, spec.ParamTypes)) continue;
                    if (found != null) { reason = "method_ambiguous"; return null; }
                    found = m;
                }
            }
            catch (Exception e)
            {
                reason = "resolve_error:" + e.GetType().Name;
                return null;
            }
            if (found == null) { reason = "method_missing"; return null; }
            return found;
        }

        static string CleanReason(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return "unknown";
            var sb = new StringBuilder(Math.Min(reason.Length, 96));
            foreach (char c in reason)
            {
                if (sb.Length >= 96) break;
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' ? c : '_');
            }
            return sb.ToString();
        }

        static void Log(string line)
        {
            try
            {
                logger?.Notification("[AC-DIAG] v1 event=p1010 " + line);
            }
            catch { }
        }

        static void EnsurePatchMethods()
        {
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            rootPrefix ??= typeof(Profile1010).GetMethod(nameof(RootPrefix), flags);
            rootFinalizer ??= typeof(Profile1010).GetMethod(nameof(RootFinalizer), flags);
            innerPrefix ??= typeof(Profile1010).GetMethod(nameof(InnerPrefix), flags);
            innerFinalizer ??= typeof(Profile1010).GetMethod(nameof(InnerFinalizer), flags);
            rebuildTranspiler ??= typeof(Profile1010).GetMethod(nameof(RebuildTranspiler), flags);
            rebuildMarkerMethod ??= typeof(ProfileRebuildMark).GetMethod(nameof(ProfileRebuildMark.Phase),
                BindingFlags.Public | BindingFlags.Static);
        }

        internal static void TryActivate(ICoreClientAPI capi)
        {
            if (active) return;
            api = capi;
            logger = null;
            try { logger = capi?.Logger; } catch { }
            if (capi == null)
            {
                Log("state=inactive reason=no_api profile=off");
                return;
            }

            bool singlePlayer;
            try { singlePlayer = capi.IsSinglePlayer; }
            catch (Exception e)
            {
                Log("state=inactive reason=is_singleplayer_error_" + e.GetType().Name + " profile=off");
                api = null;
                return;
            }
            if (!singlePlayer)
            {
                Log("state=inactive mode=mp reason=not_singleplayer profile=off");
                api = null;
                return;
            }

            try { Install(capi); }
            catch (Exception e)
            {
                Log("state=inactive reason=install_error_" + CleanReason(e.GetType().Name) + " profile=off");
                Uninstall();
            }
        }

        static void Install(ICoreClientAPI capi)
        {
            rebuildProbeActive = false;
            rebuildCuboidsField = null;
            EnsurePatchMethods();
            if (rootPrefix == null || rootFinalizer == null || innerPrefix == null || innerFinalizer == null)
            {
                Log("state=inactive reason=patch_methods_missing profile=off");
                return;
            }

            var resolved = new List<(TargetSpec spec, MethodInfo method)>();
            var unavailable = new List<(string key, string reason)>();
            foreach (var spec in Specs)
            {
                var method = ResolveTarget(spec, out string reason);
                if (method == null) unavailable.Add((spec.Key, reason ?? "missing"));
                else resolved.Add((spec, method));
            }

            var rootEntry = resolved.FindIndex(x => x.spec.Stage == 0);
            if (rootEntry < 0)
            {
                foreach (var u in unavailable) Log("state=unavailable target=" + u.key + " reason=" + CleanReason(u.reason));
                Log("state=inactive reason=root_unavailable profile=off");
                return;
            }

            StageByMethod.Clear();
            foreach (var x in resolved)
                if (x.spec.Stage != 0) StageByMethod[x.method] = x.spec.Stage;

            var h = new Harmony(HarmonyId);
            harmony = h;
            bool rootPatched = false;
            var patchedKeys = new List<string>();
            var rootMethod = resolved[rootEntry].method;
            try
            {
                h.Patch(rootMethod,
                    prefix: new HarmonyMethod(rootPrefix),
                    finalizer: new HarmonyMethod(rootFinalizer));
                rootPatched = true;
                patchedKeys.Add(StageKeys[0]);
            }
            catch (Exception e)
            {
                unavailable.Add((StageKeys[0], "patch_failed:" + e.GetType().Name));
            }

            if (!rootPatched)
            {
                try { h.UnpatchAll(HarmonyId); } catch { }
                harmony = null;
                StageByMethod.Clear();
                foreach (var u in unavailable) Log("state=unavailable target=" + u.key + " reason=" + CleanReason(u.reason));
                Log("state=inactive reason=root_patch_failed profile=off");
                return;
            }

            for (int i = 0; i < resolved.Count; i++)
            {
                var (spec, method) = resolved[i];
                if (spec.Stage == 0) continue;
                try
                {
                    h.Patch(method,
                        prefix: new HarmonyMethod(innerPrefix),
                        finalizer: new HarmonyMethod(innerFinalizer));
                    patchedKeys.Add(spec.Key);
                }
                catch (Exception e)
                {
                    StageByMethod.Remove(method);
                    unavailable.Add((spec.Key, "patch_failed:" + e.GetType().Name));
                }
            }

            int rebuildEntry = resolved.FindIndex(x => x.spec.Key == "reb");
            if (rebuildEntry < 0)
            {
                unavailable.Add(("rebp", "reb_target_missing"));
            }
            else if (!patchedKeys.Contains("reb"))
            {
                unavailable.Add(("rebp", "reb_target_unpatched"));
            }
            else
            {
                var rebuildMethod = resolved[rebuildEntry].method;
                string rebuildReason;
                if (!ValidateRebuildBinary(rebuildMethod, out rebuildReason))
                {
                    unavailable.Add(("rebp", rebuildReason ?? "binary_mismatch"));
                }
                else if (!ResolveRebuildCuboidsField(rebuildMethod.DeclaringType, out rebuildReason))
                {
                    unavailable.Add(("rebp", rebuildReason ?? "field_missing"));
                }
                else if (rebuildTranspiler == null || rebuildMarkerMethod == null)
                {
                    unavailable.Add(("rebp", "transpiler_missing"));
                }
                else
                {
                    try
                    {
                        h.Patch(rebuildMethod, transpiler: new HarmonyMethod(rebuildTranspiler));
                        rebuildProbeActive = true;
                    }
                    catch (Exception e)
                    {
                        rebuildProbeActive = false;
                        unavailable.Add(("rebp", "patch_failed:" + e.GetType().Name));
                    }
                }
            }

            harmony = h;
            api = capi;
            logger = null;
            try { logger = capi.Logger; } catch { }
            ResetStats();
            ResetThreadContext();
            activatedTs = lastEmitTs = Stopwatch.GetTimestamp();
            linesEmitted = 0;
            instrumentationErrors = 0;
            unavailableKeys = unavailable.Count == 0 ? "none" : JoinKeys(unavailable);
            active = true;

            Log("state=active mode=sp side=" + SafeSide(capi) + " intervalMs=" + IntervalMs +
                " maxLines=" + MaxIntervalLines + " stages=" + string.Join(",", patchedKeys) +
                " unavailable=" + unavailableKeys + " rprobe=" + (rebuildProbeActive ? "on" : "off") +
                " t=" + NowUnixMs() + " elapsedMs=0 worldMs=" + SafeWorldMs(capi));
            foreach (var u in unavailable)
                Log("state=unavailable target=" + u.key + " reason=" + CleanReason(u.reason));
        }

        static string JoinKeys(List<(string key, string reason)> unavailable)
        {
            var parts = new string[unavailable.Count];
            for (int i = 0; i < parts.Length; i++) parts[i] = unavailable[i].key;
            return string.Join(",", parts);
        }

        static string SafeSide(ICoreClientAPI capi)
        {
            try
            {
                var side = capi.Side;
                return side.ToString();
            }
            catch { return "unknown"; }
        }

        static long SafeWorldMs(ICoreClientAPI capi)
        {
            if (capi == null) return -1;
            try { return capi.World?.ElapsedMilliseconds ?? -1; }
            catch { return -1; }
        }

        static long SafeWorldMs()
        {
            return SafeWorldMs(api);
        }

        static long NowUnixMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        static void ResetStats()
        {
            Array.Clear(WindowStats, 0, StageCount);
            Array.Clear(TotalStats, 0, StageCount);
            WindowRebuild.Reset();
            TotalRebuild.Reset();
            windowGc0 = windowGc1 = windowGc2 = 0;
            totalGc0 = totalGc1 = totalGc2 = 0;
        }

        static bool EnterFrame(int stage, bool root)
        {
            var frames = t_frames;
            if (frames == null)
            {
                frames = new Frame[MaxDepth];
                t_frames = frames;
            }
            if (t_depth >= frames.Length) return false;

            ref Frame f = ref frames[t_depth];
            f.Stage = stage;
            f.StartTs = Stopwatch.GetTimestamp();
            f.StartAlloc = GC.GetAllocatedBytesForCurrentThread();
            f.ChildTicks = 0;
            f.ChildAlloc = 0;
            f.RebuildActive = false;
            if (t_depth == 0)
            {
                f.Gc0 = GC.CollectionCount(0);
                f.Gc1 = GC.CollectionCount(1);
                f.Gc2 = GC.CollectionCount(2);
                t_active = true;
            }
            else
            {
                f.Gc0 = f.Gc1 = f.Gc2 = 0;
            }
            t_depth++;
            return true;
        }

        static void AddStat(StageAccum[] target, int stage, long incl, long excl, long alloc, long exclAlloc, bool error)
        {
            ref StageAccum s = ref target[stage];
            s.Calls++;
            s.InclTicks += incl;
            s.ExclTicks += excl;
            s.AllocSum += alloc;
            s.ExclAllocSum += exclAlloc;
            if (incl > s.InclMax) s.InclMax = incl;
            if (excl > s.ExclMax) s.ExclMax = excl;
            if (alloc > s.AllocMax) s.AllocMax = alloc;
            if (exclAlloc > s.ExclAllocMax) s.ExclAllocMax = exclAlloc;
            if (error) s.Errors++;
        }

        static void ExitFrame(int expectedStage, bool error)
        {
            if (t_depth <= 0 || t_frames == null)
            {
                instrumentationErrors++;
                return;
            }
            int idx = t_depth - 1;
            ref Frame f = ref t_frames[idx];
            if (f.Stage != expectedStage)
            {
                instrumentationErrors++;
                ResetThreadContext();
                return;
            }

            long endTs = Stopwatch.GetTimestamp();
            long endAlloc = GC.GetAllocatedBytesForCurrentThread();
            long incl = endTs - f.StartTs;
            if (incl < 0) incl = 0;
            long alloc = endAlloc - f.StartAlloc;
            if (alloc < 0) alloc = 0;
            long childTicks = f.ChildTicks;
            long childAlloc = f.ChildAlloc;

            t_depth = idx;
            long excl = incl - childTicks;
            if (excl < 0) excl = 0;
            long exclAlloc = alloc - childAlloc;
            if (exclAlloc < 0) exclAlloc = 0;

            AddStat(WindowStats, expectedStage, incl, excl, alloc, exclAlloc, error);
            AddStat(TotalStats, expectedStage, incl, excl, alloc, exclAlloc, error);

            if (idx > 0)
            {
                ref Frame parent = ref t_frames[idx - 1];
                parent.ChildTicks += incl;
                parent.ChildAlloc += alloc;
            }
            else
            {
                t_active = false;
                int d0 = GC.CollectionCount(0) - f.Gc0;
                int d1 = GC.CollectionCount(1) - f.Gc1;
                int d2 = GC.CollectionCount(2) - f.Gc2;
                if (d0 < 0) d0 = 0;
                if (d1 < 0) d1 = 0;
                if (d2 < 0) d2 = 0;
                windowGc0 += d0; windowGc1 += d1; windowGc2 += d2;
                totalGc0 += d0; totalGc1 += d1; totalGc2 += d2;
                MaybeEmitAggregate();
            }
        }

        static void ResetThreadContext()
        {
            t_depth = 0;
            t_active = false;
        }

        static void RootPrefix(object[] __args, ref bool __state)
        {
            __state = false;
            try
            {
                if (!active) return;
                if (__args == null || __args.Length < 2) return;
                if (!(__args[1] is int packetid) || packetid != 1010) return;
                if (EnterFrame(0, true)) __state = true;
            }
            catch
            {
                __state = false;
            }
        }

        static Exception RootFinalizer(Exception __exception, bool __state)
        {
            if (__state)
            {
                try { ExitFrame(0, __exception != null); }
                catch { ResetThreadContext(); instrumentationErrors++; }
            }
            return __exception;
        }

        static void InnerPrefix(MethodBase __originalMethod, object __instance, ref int __state)
        {
            __state = 0;
            try
            {
                if (!t_active || !active || __originalMethod == null) return;
                if (!StageByMethod.TryGetValue(__originalMethod, out int stage)) return;
                int preCub = 0;
                long preVox = 0;
                int preMat = 0;
                bool preOk = false;
                if (stage == RebuildStage && rebuildProbeActive)
                {
                    long snapStart = Stopwatch.GetTimestamp();
                    preOk = TrySummarizeCuboids(__instance, out preCub, out preVox, out preMat);
                    AddSnapshotOverhead(Stopwatch.GetTimestamp() - snapStart);
                }
                if (EnterFrame(stage, false))
                {
                    __state = stage + 1;
                    if (stage == RebuildStage && rebuildProbeActive)
                        BeginRebuildSample(preCub, preVox, preMat, preOk, __instance);
                }
            }
            catch
            {
                __state = 0;
            }
        }

        static Exception InnerFinalizer(Exception __exception, int __state)
        {
            if (__state > 0)
            {
                int stage = __state - 1;
                if (stage == RebuildStage && rebuildProbeActive)
                {
                    try { FinishRebuildSample(__exception == null); }
                    catch { instrumentationErrors++; }
                }
                try { ExitFrame(stage, __exception != null); }
                catch { ResetThreadContext(); instrumentationErrors++; }
            }
            return __exception;
        }

        static void BeginRebuildSample(int preCub, long preVox, int preMat, bool preOk, object instance)
        {
            if (t_depth <= 0 || t_frames == null) return;
            int idx = t_depth - 1;
            ref Frame f = ref t_frames[idx];
            if (f.Stage != RebuildStage) return;
            if (f.Rebuild == null) f.Rebuild = new RebuildSample();
            var rb = f.Rebuild;
            rb.Reset();
            rb.PreCub = preCub;
            rb.PreVox = preVox;
            rb.PreMat = preMat;
            rb.PreOk = preOk;
            rb.Instance = instance;
            rb.CurrentPhase = 4;
            rb.PhaseStartTs = f.StartTs;
            f.RebuildActive = true;
        }

        static void FinishRebuildSample(bool normalReturn)
        {
            if (!rebuildProbeActive || t_depth <= 0 || t_frames == null) return;
            int idx = t_depth - 1;
            ref Frame f = ref t_frames[idx];
            if (f.Stage != RebuildStage || !f.RebuildActive || f.Rebuild == null) return;
            f.RebuildActive = false;
            var rb = f.Rebuild;
            object instance = rb.Instance;
            rb.Instance = null;
            long endTs = Stopwatch.GetTimestamp();
            long totalTicks = endTs - f.StartTs;
            if (totalTicks < 0) totalTicks = 0;
            bool complete = normalReturn && rb.Errors == 0 && rb.PreOk;
            if (complete)
            {
                int current = rb.CurrentPhase;
                if (current < 0 || current >= RebuildPhaseCount)
                {
                    complete = false;
                }
                else
                {
                    long dt = endTs - rb.PhaseStartTs;
                    if (dt < 0) dt = 0;
                    rb.AddPhase(current, dt);
                    rb.PhaseMask |= 1 << current;
                }
                if (complete && (rb.PhaseMask & FullPhaseMask) != FullPhaseMask) complete = false;
            }

            int postCub = 0;
            long postVox = 0;
            int postMat = 0;
            bool postOk = false;
            if (complete)
            {
                long snapStart = Stopwatch.GetTimestamp();
                postOk = TrySummarizeCuboids(instance, out postCub, out postVox, out postMat);
                AddSnapshotOverhead(Stopwatch.GetTimestamp() - snapStart);
                if (!postOk) complete = false;
            }

            if (complete)
            {
                rb.PostCub = postCub;
                rb.PostVox = postVox;
                rb.PostMat = postMat;
                long phaseTicks = 0;
                for (int i = 0; i < RebuildPhaseCount; i++) phaseTicks += rb.PhaseTicks(i);
                long gapTicks = totalTicks - phaseTicks;
                if (gapTicks < 0) gapTicks = 0;
                AddRebuildSample(WindowRebuild, rb, totalTicks, gapTicks);
                AddRebuildSample(TotalRebuild, rb, totalTicks, gapTicks);
            }
            else
            {
                AddIncompleteRebuild(WindowRebuild, rb, normalReturn);
                AddIncompleteRebuild(TotalRebuild, rb, normalReturn);
            }
        }

        static void AddRebuildSample(RebuildAccum acc, RebuildSample rb, long totalTicks, long gapTicks)
        {
            acc.Samples++;
            acc.Valid++;
            acc.Pre.Add(rb.PreCub, rb.PreVox, rb.PreMat);
            acc.Post.Add(rb.PostCub, rb.PostVox, rb.PostMat);
            acc.GapTicks += gapTicks;
            int bucket = BucketIndex(rb.PostCub);
            ref BucketAccum b = ref acc.Buckets[bucket];
            b.N++;
            b.CubSum += rb.PostCub;
            b.VoxSum += rb.PostVox;
            b.MatSum += rb.PostMat;
            b.MsTicks += totalTicks;
            for (int i = 0; i < RebuildPhaseCount; i++)
            {
                long ticks = rb.PhaseTicks(i);
                if (ticks < 0) ticks = 0;
                b.AddPhase(i, ticks);
                ref PhaseAccum p = ref acc.Phases[i];
                p.Seen++;
                p.TicksSum += ticks;
                if (ticks > p.TicksMax) p.TicksMax = ticks;
            }
        }

        static void AddIncompleteRebuild(RebuildAccum acc, RebuildSample rb, bool normalReturn)
        {
            acc.Samples++;
            acc.Incomplete++;
            if (rb.Errors > 0) acc.Errors += rb.Errors;
            else if (normalReturn) acc.Errors++;
        }

        static void AddSnapshotOverhead(long ticks)
        {
            if (ticks < 0) ticks = 0;
            WindowRebuild.SnapshotCount++;
            WindowRebuild.SnapshotTicks += ticks;
            TotalRebuild.SnapshotCount++;
            TotalRebuild.SnapshotTicks += ticks;
        }

        internal static void PhaseMark(int marker)
        {
            try
            {
                if (!active || !rebuildProbeActive || !t_active || t_depth <= 0 || t_frames == null) return;
                int idx = t_depth - 1;
                ref Frame f = ref t_frames[idx];
                if (f.Stage != RebuildStage || !f.RebuildActive || f.Rebuild == null) return;
                var rb = f.Rebuild;
                int mi = marker - 1;
                if (mi < 0 || mi >= MarkFrom.Length)
                {
                    rb.Errors++;
                    return;
                }
                long now = Stopwatch.GetTimestamp();
                int from = MarkFrom[mi];
                if (rb.CurrentPhase != from)
                {
                    rb.Errors++;
                    return;
                }
                long dt = now - rb.PhaseStartTs;
                if (dt < 0) dt = 0;
                rb.AddPhase(from, dt);
                rb.PhaseMask |= 1 << from;
                rb.CurrentPhase = MarkTo[mi];
                rb.PhaseStartTs = now;
            }
            catch
            {
                instrumentationErrors++;
            }
        }

        static int BucketIndex(int cuboids)
        {
            if (cuboids <= 0) return 0;
            if (cuboids <= 4) return 1;
            if (cuboids <= 16) return 2;
            if (cuboids <= 64) return 3;
            if (cuboids <= 256) return 4;
            return 5;
        }

        static bool TrySummarizeCuboids(object instance, out int cuboids, out long volume, out int materials)
        {
            cuboids = 0;
            volume = 0;
            materials = 0;
            var field = rebuildCuboidsField;
            if (field == null || instance == null) return false;
            try
            {
                if (!field.DeclaringType.IsInstanceOfType(instance)) return false;
                var list = field.GetValue(instance) as List<uint>;
                if (list == null) return false;
                int count = list.Count;
                long vox = 0;
                ulong m0 = 0, m1 = 0, m2 = 0, m3 = 0;
                for (int i = 0; i < count; i++)
                {
                    uint v = list[i];
                    int x1 = (int)(v & 15u);
                    int y1 = (int)((v >> 4) & 15u);
                    int z1 = (int)((v >> 8) & 15u);
                    int x2 = (int)(((v >> 12) & 15u) + 1u);
                    int y2 = (int)(((v >> 16) & 15u) + 1u);
                    int z2 = (int)(((v >> 20) & 15u) + 1u);
                    int dx = x2 - x1, dy = y2 - y1, dz = z2 - z1;
                    if (dx > 0 && dy > 0 && dz > 0) vox += (long)dx * dy * dz;
                    int mat = (int)(v >> 24);
                    if (mat < 64) m0 |= 1UL << mat;
                    else if (mat < 128) m1 |= 1UL << (mat - 64);
                    else if (mat < 192) m2 |= 1UL << (mat - 128);
                    else m3 |= 1UL << (mat - 192);
                }
                cuboids = count;
                volume = vox;
                materials = BitOperations.PopCount(m0) + BitOperations.PopCount(m1) +
                    BitOperations.PopCount(m2) + BitOperations.PopCount(m3);
                return true;
            }
            catch
            {
                return false;
            }
        }

        static bool ValidateRebuildBinary(MethodInfo method, out string reason)
        {
            reason = null;
            try
            {
                var body = method.GetMethodBody();
                if (body == null) { reason = "no_body"; return false; }
                byte[] il = body.GetILAsByteArray();
                if (il == null) { reason = "no_il"; return false; }
                string actual = Convert.ToHexString(SHA256.HashData(il)).ToLowerInvariant();
                string expected = ExpectedRebuildIlSha256;
                if (expected == null || actual != expected)
                {
                    reason = "binary_mismatch";
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                reason = "binary_check_error_" + e.GetType().Name;
                return false;
            }
        }

        static bool ResolveRebuildCuboidsField(Type type, out string reason)
        {
            reason = null;
            rebuildCuboidsField = null;
            try
            {
                if (type == null) { reason = "type_missing"; return false; }
                var field = type.GetField("VoxelCuboids",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (field == null) { reason = "field_missing"; return false; }
                if (field.FieldType != typeof(List<uint>)) { reason = "field_type"; return false; }
                rebuildCuboidsField = field;
                return true;
            }
            catch (Exception e)
            {
                reason = "field_error_" + e.GetType().Name;
                return false;
            }
        }

        static bool CallsNamed(CodeInstruction ins, string name)
        {
            if (ins.opcode != OpCodes.Call && ins.opcode != OpCodes.Callvirt) return false;
            var m = ins.operand as MethodBase;
            return m != null && m.Name == name;
        }

        static bool StoresFieldNamed(CodeInstruction ins, string name)
        {
            if (ins.opcode != OpCodes.Stfld) return false;
            var f = ins.operand as FieldInfo;
            return f != null && f.Name == name &&
                f.DeclaringType != null && f.DeclaringType.Name == "BlockEntityMicroBlock";
        }

        static bool IsLdcI4Zero(CodeInstruction ins)
        {
            return ins.opcode == OpCodes.Ldc_I4_0 ||
                (ins.opcode == OpCodes.Ldc_I4 && ins.operand is int v && v == 0);
        }

        static bool IsStloc(CodeInstruction ins)
        {
            var op = ins.opcode;
            return op == OpCodes.Stloc || op == OpCodes.Stloc_S || op == OpCodes.Stloc_0 ||
                op == OpCodes.Stloc_1 || op == OpCodes.Stloc_2 || op == OpCodes.Stloc_3;
        }

        static bool IsLdloc(CodeInstruction ins)
        {
            var op = ins.opcode;
            return op == OpCodes.Ldloc || op == OpCodes.Ldloc_S || op == OpCodes.Ldloc_0 ||
                op == OpCodes.Ldloc_1 || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3;
        }

        static bool IsLdarg0(CodeInstruction ins)
        {
            return ins.opcode == OpCodes.Ldarg_0 ||
                (ins.opcode == OpCodes.Ldarg && ins.operand is int v && v == 0);
        }

        static IEnumerable<CodeInstruction> RebuildTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            var marker = rebuildMarkerMethod;
            if (marker == null) throw new InvalidOperationException("rebuild_marker_missing");
            var anchors = new Dictionary<CodeInstruction, int>();
            int c1 = 0, c2 = 0, c3 = 0, c4 = 0, c5 = 0, c6 = 0;
            void AddAnchor(int index, int id, string name)
            {
                if (index < 0 || index >= list.Count)
                    throw new InvalidOperationException("rebuild_anchor_bounds_" + name);
                var target = list[index];
                if (anchors.ContainsKey(target))
                    throw new InvalidOperationException("rebuild_anchor_duplicate_" + name);
                anchors[target] = id;
            }
            for (int i = 0; i < list.Count; i++)
            {
                var ins = list[i];
                if (CallsNamed(ins, "GetLightHsv") && i + 3 < list.Count &&
                    IsStloc(list[i + 1]) && IsLdcI4Zero(list[i + 2]) && IsStloc(list[i + 3]))
                {
                    AddAnchor(i + 2, 1, "light");
                    c1++;
                }
                if (StoresFieldNamed(ins, "VoxelCuboids") && i + 1 < list.Count && IsLdloc(list[i + 1]))
                {
                    AddAnchor(i + 1, 2, "cub");
                    c2++;
                }
                if (CallsNamed(ins, "MarkAbsorptionChanged") && i + 2 < list.Count &&
                    IsLdcI4Zero(list[i + 1]) && IsStloc(list[i + 2]))
                {
                    AddAnchor(i + 1, 3, "abs");
                    c3++;
                }
                if (CallsNamed(ins, "RedrawNeighbourChunkIfAoChanged") && i + 1 < list.Count &&
                    IsLdarg0(list[i + 1]))
                {
                    AddAnchor(i + 1, 4, "ao");
                    c4++;
                }
                if (StoresFieldNamed(ins, "sizeRel") && i + 1 < list.Count)
                {
                    AddAnchor(i + 1, 5, "beh");
                    c5++;
                }
                if (ins.opcode == OpCodes.Endfinally && i + 1 < list.Count && IsLdarg0(list[i + 1]))
                {
                    AddAnchor(i + 1, 6, "rem");
                    c6++;
                }
            }
            if (c1 != 1 || c2 != 1 || c3 != 1 || c4 != 1 || c5 != 1 || c6 != 1)
                throw new InvalidOperationException("rebuild_anchor_count_" + c1 + c2 + c3 + c4 + c5 + c6);

            var output = new List<CodeInstruction>(list.Count + 12);
            foreach (var ins in list)
            {
                if (anchors.TryGetValue(ins, out int id))
                {
                    var push = new CodeInstruction(OpCodes.Ldc_I4, id);
                    var call = new CodeInstruction(OpCodes.Call, marker);
                    push.labels.AddRange(ins.labels);
                    ins.labels.Clear();
                    output.Add(push);
                    output.Add(call);
                }
                output.Add(ins);
            }
            return output;
        }

        static void MaybeEmitAggregate()
        {
            if (!active) return;
            if (linesEmitted >= MaxIntervalLines) return;
            long now = Stopwatch.GetTimestamp();
            long elapsedMs = (now - lastEmitTs) * 1000L / Stopwatch.Frequency;
            if (elapsedMs < IntervalMs) return;
            if (WindowStats[0].Calls == 0) return;

            Log(BuildAggregate("agg", WindowStats, windowGc0, windowGc1, windowGc2,
                (now - activatedTs) * 1000L / Stopwatch.Frequency, elapsedMs, null, WindowRebuild));
            Array.Clear(WindowStats, 0, StageCount);
            WindowRebuild.Reset();
            windowGc0 = windowGc1 = windowGc2 = 0;
            lastEmitTs = now;
            linesEmitted++;
        }

        static string BuildAggregate(string state, StageAccum[] stats, long gc0, long gc1, long gc2,
            long sinceStartMs, long winMs, string extra, RebuildAccum rebuild)
        {
            var sb = new StringBuilder(640);
            sb.Append("state=").Append(state);
            sb.Append(" winMs=").Append(winMs);
            sb.Append(" t=").Append(NowUnixMs());
            sb.Append(" elapsedMs=").Append(sinceStartMs);
            sb.Append(" worldMs=").Append(SafeWorldMs());
            sb.Append(" samples=").Append(stats[0].Calls);
            sb.Append(" err=").Append(stats[0].Errors);
            sb.Append(" gc=").Append(gc0).Append('/').Append(gc1).Append('/').Append(gc2);

            var zero = new List<string>();
            for (int i = 0; i < StageCount; i++)
            {
                sb.Append(' ').Append(StageKeys[i]).Append('=');
                var s = stats[i];
                if (s.Calls == 0)
                {
                    sb.Append('0');
                    zero.Add(StageKeys[i]);
                    continue;
                }
                AppendStage(sb, s);
            }
            sb.Append(" zero=").Append(zero.Count == 0 ? "none" : string.Join(",", zero));
            AppendRebuildAggregate(sb, rebuild);
            if (!string.IsNullOrEmpty(extra)) sb.Append(' ').Append(extra);
            return sb.ToString();
        }

        static double TicksToMs(double ticks)
        {
            return ticks * 1000.0 / Stopwatch.Frequency;
        }

        static string FormatMs(long ticks)
        {
            return TicksToMs(ticks).ToString("0.###", CultureInfo.InvariantCulture);
        }

        static void AppendCountAccum(StringBuilder sb, string key, CountAccum c)
        {
            sb.Append(' ').Append(key).Append('=').Append(c.N).Append(',');
            sb.Append(c.CubSum).Append(',').Append(c.CubMax).Append(',');
            sb.Append(c.VoxSum).Append(',').Append(c.VoxMax).Append(',');
            sb.Append(c.MatSum).Append(',').Append(c.MatMax);
        }

        static void AppendRebuildAggregate(StringBuilder sb, RebuildAccum rb)
        {
            sb.Append(" rbs=").Append(rb.Samples);
            sb.Append(" rbv=").Append(rb.Valid);
            sb.Append(" rbe=").Append(rb.Errors);
            sb.Append(" rbm=").Append(rb.Incomplete);

            var zero = new List<string>();
            for (int i = 0; i < RebuildPhaseCount; i++)
            {
                sb.Append(" rp_").Append(RebuildPhaseKeys[i]).Append('=');
                var p = rb.Phases[i];
                if (p.Seen == 0)
                {
                    sb.Append('0');
                    zero.Add(RebuildPhaseKeys[i]);
                    continue;
                }
                sb.Append(p.Seen).Append(',');
                sb.Append(FormatMs(p.TicksSum)).Append(',');
                sb.Append(TicksToMs(p.TicksSum / (double)p.Seen).ToString("0.###", CultureInfo.InvariantCulture)).Append(',');
                sb.Append(FormatMs(p.TicksMax));
            }
            sb.Append(" rbzero=").Append(zero.Count == 0 ? "none" : string.Join(",", zero));

            AppendCountAccum(sb, "pre", rb.Pre);
            AppendCountAccum(sb, "post", rb.Post);

            sb.Append(" rbg=").Append(FormatMs(rb.GapTicks)).Append(',');
            sb.Append(rb.Valid == 0
                ? "0"
                : TicksToMs(rb.GapTicks / (double)rb.Valid).ToString("0.###", CultureInfo.InvariantCulture));
            sb.Append(" rbo=").Append(rb.SnapshotCount).Append(',').Append(FormatMs(rb.SnapshotTicks)).Append(',');
            sb.Append(rb.SnapshotCount == 0
                ? "0"
                : TicksToMs(rb.SnapshotTicks / (double)rb.SnapshotCount).ToString("0.###", CultureInfo.InvariantCulture));

            sb.Append(" rbb=");
            for (int b = 0; b < BucketCount; b++)
            {
                if (b > 0) sb.Append(';');
                var bk = rb.Buckets[b];
                sb.Append(bk.N).Append(',');
                sb.Append(bk.CubSum).Append(',');
                sb.Append(bk.VoxSum).Append(',');
                sb.Append(bk.MatSum).Append(',');
                sb.Append(FormatMs(bk.MsTicks)).Append(',');
                for (int p = 0; p < RebuildPhaseCount; p++)
                {
                    if (p > 0) sb.Append(',');
                    sb.Append(FormatMs(bk.PhaseTicks(p)));
                }
            }
        }

        static void AppendStage(StringBuilder sb, StageAccum s)
        {
            sb.Append(s.Calls).Append(',');
            double freq = Stopwatch.Frequency;
            double inclAvg = s.InclTicks * 1000.0 / freq / s.Calls;
            double inclMax = s.InclMax * 1000.0 / freq;
            double exclAvg = s.ExclTicks * 1000.0 / freq / s.Calls;
            double exclMax = s.ExclMax * 1000.0 / freq;
            double allocAvg = (double)s.AllocSum / s.Calls;
            sb.Append(inclAvg.ToString("0.###", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(inclMax.ToString("0.###", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(exclAvg.ToString("0.###", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(exclMax.ToString("0.###", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(Math.Round(allocAvg).ToString("0", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(s.AllocMax).Append(',');
            sb.Append(s.Errors);
        }

        internal static void Deactivate()
        {
            bool wasActive = active;
            if (!wasActive && harmony == null)
            {
                api = null;
                logger = null;
                return;
            }

            if (wasActive)
            {
                try
                {
                    long now = Stopwatch.GetTimestamp();
                    long totalMs = (now - activatedTs) * 1000L / Stopwatch.Frequency;
                    string extra = "lines=" + linesEmitted + " truncated=" + (linesEmitted >= MaxIntervalLines ? "true" : "false") +
                        " unavailable=" + unavailableKeys + " instErr=" + instrumentationErrors;
                    Log(BuildAggregate("summary", TotalStats, totalGc0, totalGc1, totalGc2, totalMs, totalMs, extra, TotalRebuild));
                }
                catch { }
            }

            active = false;
            rebuildProbeActive = false;
            rebuildCuboidsField = null;
            try { harmony?.UnpatchAll(HarmonyId); } catch { }
            harmony = null;
            StageByMethod.Clear();
            api = null;
            logger = null;
            ResetThreadContext();
            ResetStats();
            linesEmitted = 0;
            unavailableKeys = "none";
            windowGc0 = windowGc1 = windowGc2 = 0;
            totalGc0 = totalGc1 = totalGc2 = 0;
        }

        static void Uninstall()
        {
            active = false;
            rebuildProbeActive = false;
            rebuildCuboidsField = null;
            try { harmony?.UnpatchAll(HarmonyId); } catch { }
            harmony = null;
            StageByMethod.Clear();
            api = null;
            logger = null;
            ResetThreadContext();
            ResetStats();
        }
    }

    public static class ProfileRebuildMark
    {
        public static void Phase(int marker)
        {
            Profile1010.PhaseMark(marker);
        }
    }
}
