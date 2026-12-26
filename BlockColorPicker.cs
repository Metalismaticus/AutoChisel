using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace AutomaticChiselling
{
    /// <summary>
    /// Shared block-by-color matcher used by both the Materials assignment dialog
    /// and the Generators tab. Samples the block-texture atlas (with climate
    /// colormaps applied at the player's position so grass-soil reads as green
    /// instead of the un-tinted grey base pixel) and picks the closest match
    /// per palette slot in plain euclidean RGB space.
    /// </summary>
    public static class BlockColorPicker
    {
        /// <summary>
        /// Tinted atlas color sample. Returns null when the block has no usable
        /// per-block color (sentinel −1) — those blocks would otherwise read as
        /// white and steal dark palette slots.
        /// </summary>
        public static byte[] SampleBlockColor(ICoreClientAPI capi, Block block, BlockPos pos)
        {
            if (capi == null || block == null) return null;
            try
            {
                int c = block.GetColor(capi, pos);
                if (c == -1)
                {
                    // Some blocks return -1 because their rendering doesn't
                    // resolve to a single atlas average — snowblock is the
                    // clearest case. Try GetColorWithoutTint as a fallback,
                    // then hard-code known-good colours so the auto-picker
                    // doesn't silently drop them out of the pool.
                    try { c = block.GetColorWithoutTint(capi, pos); }
                    catch { c = -1; }

                    if (c == -1)
                    {
                        string path = block.Code?.Path ?? "";
                        if (path == "snowblock")
                            return new byte[] { 255, 255, 255, 255 };
                        return null;
                    }
                }
                // VS atlas color is ABGR (R/B reversed via ColorUtil.ReverseColorBytes)
                byte r = (byte)( c        & 0xFF);
                byte g = (byte)((c >> 8)  & 0xFF);
                byte b = (byte)((c >> 16) & 0xFF);
                byte a = (byte)((c >> 24) & 0xFF);
                if (a == 0) a = 255;
                return new byte[] { r, g, b, a };
            }
            catch { return null; }
        }

        /// <summary>
        /// Sampling reference position — the block under the player. Climate
        /// colormaps depend on biome, so picking near the player gives results
        /// that match what they actually see in the world around them.
        /// </summary>
        public static BlockPos PlayerSamplePos(ICoreClientAPI capi)
        {
            var ep = capi?.World?.Player?.Entity?.Pos;
            if (ep == null) return new BlockPos(0, 0, 0, 0);
            return new BlockPos((int)ep.X, (int)ep.Y, (int)ep.Z, 0);
        }

        /// <summary>
        /// Vanilla VS check for "is this block actually chisellable?". We pass
        /// player=null so the function applies the strict survival rules — even
        /// in Creative we don't want to pick blocks like leaves or sand because
        /// the resulting .vox would fail to chisel for survival players.
        /// </summary>
        public static bool IsBlockChisellable(ICoreClientAPI capi, Block block)
        {
            if (block == null || capi == null) return false;
            try
            {
                // Skip light emitters. Several creative palette entries (and
                // vanilla lights / lanterns / lamps / glowstones) emit light;
                // using them as a chisel material lights up a player's build
                // unexpectedly. LightHsv is a byte[3] (H, S, V) — V > 0 means
                // the block emits light.
                try
                {
                    if (block.LightHsv[2] > 0) return false;
                }
                catch { /* defensive: some blocks may not expose LightHsv */ }

                string path = block.Code?.Path ?? "";

                // snowblock override. Vanilla ItemChisel.IsValidChiselingMaterial
                // returns FALSE because vanilla snowblock.json has no
                // canChisel:true attribute. But snow IS the perfect white
                // material for chiselling and IS supported by every chisel-
                // helper mod (ChiselWiz etc.) the user is likely to run, so
                // we whitelist it explicitly. If the user's server actually
                // rejects chisel ops on snow, that surfaces through the
                // conveyor's normal error path — better than silently hiding
                // the option from auto-pick.
                if (path == "snowblock") return true;

                // dummyPos is fine — IsValidChiselingMaterial reads block intrinsics
                // (shape, behaviour, BlockMaterial) and consults the world only
                // for IConditionalChiselable, which is rare for normal blocks.
                var dummyPos = new BlockPos(0, 0, 0, 0);
                return ItemChisel.IsValidChiselingMaterial(capi, dummyPos, block, null);
            }
            catch { return false; }
        }

        /// <summary>
        /// Distinct, chisellable, non-liquid blocks the player has on them right now.
        /// </summary>
        public static List<Block> InventoryBlocks(ICoreClientAPI capi)
        {
            var result = new List<Block>();
            var seen = new HashSet<int>();
            var invMgr = capi?.World?.Player?.InventoryManager;
            if (invMgr == null) return result;

            void Consider(ItemStack stack)
            {
                if (stack == null || stack.Class != EnumItemClass.Block) return;
                var b = stack.Block;
                if (b == null || b.Code == null || b.BlockId == 0) return;
                try { if (b.IsLiquid()) return; } catch { return; }
                if (!IsBlockChisellable(capi, b)) return;
                if (seen.Add(b.BlockId)) result.Add(b);
            }

            var hotbar = invMgr.GetOwnInventory(GlobalConstants.hotBarInvClassName);
            if (hotbar != null) foreach (var slot in hotbar) Consider(slot?.Itemstack);
            var backpack = invMgr.GetOwnInventory(GlobalConstants.backpackInvClassName);
            if (backpack != null) foreach (var slot in backpack) Consider(slot?.Itemstack);
            return result;
        }

        /// <summary>
        /// Curated pool of "good" chisel materials, ordered by preference. The
        /// auto-picker iterates in this order, so when two candidates have an
        /// equally-close colour, the higher-priority one wins.
        ///
        /// Priority order (after game-mode filter strips creative blocks for
        /// non-creative players in <see cref="AllGameBlocks"/>):
        ///   0. creative blocks       — only visible in Creative game mode
        ///   1. snowblock             — perfect white, no texture noise
        ///   2. raw clay / daub / rammed earth ("mazanka")
        ///   3. plain matte rock
        ///   4. everything else useful: sand, soil, gravel, straw
        ///
        /// Cobblestones, planks, logs, plaster, bricks, polished stones and
        /// ancient (old marble ruins) stones are intentionally absent — the
        /// player asked for smooth matte solid-colour materials only, no
        /// plank/log grain, no plaster, no cobble or brick pattern, no polish
        /// sheen (see CuratedExcludes).
        /// </summary>
        private static readonly string[][] CuratedIncludeTiers = new[]
        {
            // tier 0 — creative blocks. Skipped for non-creative players via
            // the gamemode check in AllGameBlocks().
            new[] { "creativeblock-*" },
            // tier 1 — snowblock. Has a perfect-white untextured face so it
            // beats every other candidate for white / near-white palette
            // slots without the noise that even "plaster-plain" carries.
            new[] { "snowblock" },
            // tier 2 — mazanka (earthy smooth tones). Main survival-build
            // workhorse; clean colour with no pattern. Only the "-normal"
            // daub type is allowed — "-cracked" has crack lines and "-wattle"
            // shows the woven sticks, neither of which reads as a clean colour.
            // Bricks (clay/mud) are deliberately gone — user wants no brick
            // pattern at all (see CuratedExcludes "*brick*").
            new[] {
                "rawclay-*-none", "daub-*-normal", "rammed-light-*",
            },
            // tier 3 — plain rock only. Polished / ancient (old marble) stones
            // are intentionally excluded — see CuratedExcludes.
            new[] {
                "rock-*",
            },
            // tier 4 — fallback: sand + soil + gravel + straw.
            new[] {
                "sand-*", "soil-*-none", "packeddirt", "gravel-*",
                "strawbedding",
            },
        };

        /// <summary>
        /// Patterns we never want to auto-pick — too patterned, too specific,
        /// or visually wrong as chisel material.
        /// </summary>
        private static readonly string[] CuratedExcludes = new[]
        {
            // ALL cobblestones — user dislikes the pattern noise; we used to
            // include them in tier 2 but the picker kept choosing them for
            // dark colours instead of the smoother stone/mazanka alternatives.
            "cobblestone-*",
            // planks / logs / plaster — user wants smooth solid materials only,
            // no wood grain and no plaster. Removed from the include tiers too;
            // listed here as a belt-and-suspenders guard in case a future tier
            // pattern accidentally widens to catch them.
            "planks-*", "log-*", "debarkedlog-*", "plaster-*",
            // daub crack/wattle types — keep only the clean "-normal" variant.
            "daub-*-cracked", "daub-*-wattle",
            // polished stones + ancient (old marble ruins) stones and all their
            // variants — user wants plain matte rock only, no polished sheen and
            // no ancient marble. polishedrockold = the "ancient"/древние blocks.
            "rockpolished-*", "lichenrockpolished-*", "mossyrockpolished-*",
            "polishedrockold-*", "polishedrockslab-*",
            // bricks (any kind) — user wants no brick pattern at all. The broad
            // "*brick*" wildcard catches clay/stone/mud/refractory/burned/peat
            // bricks plus their slabs, stairs and aged/cracked/mossy variants.
            "*brick*",
            // ores — atypical colours
            "ore-*", "*-ore-*", "loose-*", "coalpile-*",
            // glass — transparent / shiny
            "glass-*", "glassslab-*", "windowsglass-*",
            // decor / signs / displays / containers
            "sign-*", "signpost-*", "display-*", "labeledchest-*", "chest-*",
            "molds-*", "torch-*", "lantern-*", "lamp-*",
            // plants / vegetation
            "flower-*", "mushroom-*", "tallgrass-*", "vines-*", "tallplant-*",
            "smallflower-*", "berrybush-*", "sapling-*",
            // crafted patterned blocks
            "carpet-*", "pottedplant-*",
            // weird / noisy stones we almost never want
            "rock-tuff", "rock-scoria",
            "crackedrock-*", "muddygravel", "sludgygravel", "dirtygravel-*",
            "cobblestone-coral",
            // multi-variant patterned versions
            "sand-*-*", "gravel-*-*-*",
            // rotten/aged wood
            "planks-rotten*", "planks-aged*",
        };

        /// <summary>
        /// Curated chisellable blocks ordered by tier (creative → earth → stone
        /// → wood → fillers). Within a tier the order matches the registry.
        /// Excludes glass / ore / brick / plants / decor — see CuratedExcludes.
        ///
        /// Game-mode filter: creative-only blocks (the full-RGB <c>creativeblock-*</c>
        /// palette) are dropped from the pool when the player isn't in Creative,
        /// because they're unobtainable in survival — auto-picking one would just
        /// produce a "Need 'creativeblock-N' in inventory" stall during chiselling.
        /// </summary>
        public static List<Block> AllGameBlocks(ICoreClientAPI capi)
        {
            var result = new List<Block>();
            if (capi?.World?.Blocks == null) return result;

            bool isCreative = capi.World.Player?.WorldData?.CurrentGameMode
                == EnumGameMode.Creative;

            // First-class fallback: build a code → block lookup once for fast
            // O(1) checks against the wildcard tiers without re-scanning Blocks
            // per pattern.
            var seen = new HashSet<int>();
            foreach (var tier in CuratedIncludeTiers)
            {
                foreach (var b in capi.World.Blocks)
                {
                    if (b == null || b.BlockId == 0 || b.Code == null) continue;
                    if (seen.Contains(b.BlockId)) continue;
                    try { if (b.IsLiquid()) continue; } catch { continue; }
                    if (!IsBlockChisellable(capi, b)) continue;

                    string path = b.Code.Path;
                    if (string.IsNullOrEmpty(path)) continue;
                    if (path.Contains("air")) continue;
                    if (!MatchesAny(path, tier)) continue;
                    if (MatchesAny(path, CuratedExcludes)) continue;
                    if (!isCreative
                        && path.StartsWith("creativeblock-", StringComparison.Ordinal))
                        continue;
                    seen.Add(b.BlockId);
                    result.Add(b);
                }
            }
            return result;
        }

        /// <summary>Wildcard match — '*' matches any sequence (regex .*).</summary>
        private static bool MatchesAny(string code, string[] patterns)
        {
            foreach (var pat in patterns)
                if (WildcardMatch(code, pat)) return true;
            return false;
        }

        private static bool WildcardMatch(string text, string pattern)
        {
            if (string.IsNullOrEmpty(pattern)) return false;
            if (!pattern.Contains("*")) return text == pattern;
            string regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
            try { return Regex.IsMatch(text, regex); } catch { return false; }
        }

        /// <summary>
        /// Writes a closest-match assignment for every used palette index into
        /// <paramref name="mapping"/>. Pool entries with no usable atlas color
        /// are skipped. No-op if the pool ends up empty.
        ///
        /// Distances are computed in CIE Lab (CIE76) instead of plain RGB
        /// euclidean. RGB is wildly non-uniform — equal numerical steps look
        /// very different to the eye, especially around skin tones and warm
        /// pastels. Lab makes "closest" mean "closest to the human eye".
        /// </summary>
        public static void AutoPick(
            ICoreClientAPI capi, MaterialMapping mapping,
            IList<byte> usedIndices, byte[][] palette,
            IList<Block> pool)
        {
            if (capi == null || mapping == null || usedIndices == null
                || palette == null || pool == null || pool.Count == 0) return;

            var pos = PlayerSamplePos(capi);

            // -------- Pre-compute Lab for every candidate (with tier penalty) --------
            // Pool order = priority. Later candidates pay a Lab²-units penalty so
            // when two blocks are perceptually similar the higher-priority one
            // (creative > earth > stone > wood) wins. Penalty grows on a log
            // curve: small between blocks of the same tier, sharp between tiers.
            var sampled = new List<(Block b, double L, double a, double bb, double penalty)>(pool.Count);
            for (int i = 0; i < pool.Count; i++)
            {
                var blk = pool[i];
                var rgba = SampleBlockColor(capi, blk, pos);
                if (rgba == null) continue;
                var lab = RgbToLab(rgba[0], rgba[1], rgba[2]);
                // POSITIVE penalty added to distance — earlier blocks (small i)
                // pay nearly nothing, blocks at the back of the pool pay several
                // Lab² units of penalty, biasing the picker toward priority tiers
                // when colours are similar.
                double penalty = 6.0 * Math.Log(1.0 + i) / Math.Log(2.0);
                sampled.Add((blk, lab.L, lab.a, lab.b, penalty));
            }
            if (sampled.Count == 0) return;

            // -------- Cluster the palette by Lab distance --------
            // 248 distinct palette indices that span a few perceptual buckets
            // were each getting their own block, producing block-by-block noise
            // on the result. Group nearby palette colours so the whole cluster
            // shares one block, smoothing the result. Threshold = 10 Lab units
            // ≈ "subtly different but reads as the same colour to the eye".
            const double CLUSTER_R = 10.0;
            const double CLUSTER_R_SQ = CLUSTER_R * CLUSTER_R;
            var clusterMembers = new List<List<byte>>();
            var clusterCenter = new List<(double L, double a, double bb)>();

            foreach (byte pIdx in usedIndices)
            {
                if (pIdx >= palette.Length || palette[pIdx] == null) continue;
                var lab = RgbToLab(palette[pIdx][0], palette[pIdx][1], palette[pIdx][2]);

                int hit = -1;
                for (int c = 0; c < clusterCenter.Count; c++)
                {
                    var ctr = clusterCenter[c];
                    double dL = lab.L - ctr.L, dA = lab.a - ctr.a, dB = lab.b - ctr.bb;
                    if (dL * dL + dA * dA + dB * dB < CLUSTER_R_SQ) { hit = c; break; }
                }
                if (hit >= 0)
                {
                    clusterMembers[hit].Add(pIdx);
                    // Running average — pulls the centre toward the new colour.
                    int n = clusterMembers[hit].Count;
                    var ctr = clusterCenter[hit];
                    clusterCenter[hit] = (
                        (ctr.L  * (n - 1) + lab.L) / n,
                        (ctr.a  * (n - 1) + lab.a) / n,
                        (ctr.bb * (n - 1) + lab.b) / n);
                }
                else
                {
                    clusterMembers.Add(new List<byte> { pIdx });
                    clusterCenter.Add(lab);
                }
            }

            // -------- Pick one block per cluster, assign to all its members ----------
            for (int c = 0; c < clusterMembers.Count; c++)
            {
                var ctr = clusterCenter[c];
                Block best = null;
                double bestD = double.MaxValue;
                foreach (var s in sampled)
                {
                    double dL = s.L - ctr.L;
                    double dA = s.a - ctr.a;
                    double dB = s.bb - ctr.bb;
                    double d = dL * dL + dA * dA + dB * dB + s.penalty;
                    if (d < bestD) { bestD = d; best = s.b; }
                }
                if (best == null || best.Code == null) continue;
                var loc = best.Code.Clone();
                foreach (byte pIdx in clusterMembers[c])
                    mapping.Assign(pIdx, loc);
            }
        }

        // -------- Lab colour space helpers (sRGB → linear RGB → XYZ → Lab) --------

        private static (double L, double a, double b) RgbToLab(byte r, byte g, byte b)
        {
            double rl = SrgbToLinear(r / 255.0);
            double gl = SrgbToLinear(g / 255.0);
            double bl = SrgbToLinear(b / 255.0);

            // Linear sRGB → CIE XYZ (D65)
            double X = rl * 0.4124564 + gl * 0.3575761 + bl * 0.1804375;
            double Y = rl * 0.2126729 + gl * 0.7151522 + bl * 0.0721750;
            double Z = rl * 0.0193339 + gl * 0.1191920 + bl * 0.9503041;

            // XYZ → Lab (D65 white)
            const double Xn = 0.95047, Yn = 1.0, Zn = 1.08883;
            double fx = LabF(X / Xn);
            double fy = LabF(Y / Yn);
            double fz = LabF(Z / Zn);

            double L = 116 * fy - 16;
            double a = 500 * (fx - fy);
            double bb = 200 * (fy - fz);
            return (L, a, bb);
        }

        private static double SrgbToLinear(double v)
            => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

        private static double LabF(double t)
        {
            const double e = 216.0 / 24389.0;  // (6/29)^3
            const double k = 24389.0 / 27.0;   // (29/3)^3 / 27
            return t > e ? Math.Pow(t, 1.0 / 3.0) : (k * t + 16.0) / 116.0;
        }

        /// <summary>
        /// Builds a per-palette-slot color override (256-entry array) using the
        /// real atlas colors of the blocks currently assigned in
        /// <paramref name="mapping"/>. Slots without an assignment stay null and
        /// fall through to the original .vox palette inside
        /// <see cref="ModelPreview.CreatePreviewTexture3D"/>.
        /// </summary>
        public static byte[][] BuildPaletteOverride(
            ICoreClientAPI capi, MaterialMapping mapping, IList<byte> usedIndices)
        {
            var overrideP = new byte[256][];
            if (capi?.World == null || mapping == null || mapping.IsEmpty || usedIndices == null)
                return overrideP;
            var pos = PlayerSamplePos(capi);
            foreach (byte pIdx in usedIndices)
            {
                if (!mapping.TryGet(pIdx, out var loc)) continue;
                var block = capi.World.GetBlock(loc);
                if (block == null) continue;
                overrideP[pIdx] = SampleBlockColor(capi, block, pos);
            }
            return overrideP;
        }
    }
}
