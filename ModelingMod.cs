using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    public enum ModelAllign
    {
        Center,
        Northeast,
        Northwest,
        Southeast,
        Southwest
    }

    public class AutomaticChiselling : ModSystem
    {
        private ICoreClientAPI capi;
        private VoxelsStorage storage;
        private ChiselConveyor conveyor;
        private Dictionary<BlockPos, HashSet<int>> pendingMaterialRequests;
        private VoxelsStorage pendingMaterialStorage;
        private string pendingMaterialWorld;
        private ProgressHud progressHud;
        private PlacementHud placementHud;
        private ModelBrowserDialog browserDialog;
        private HologramRenderer hologram;
        private bool previewMode = false;
        private bool modelPlaced;
        private bool placementShiftPending = false;
        private Vec3i pendingVoxelShift = new Vec3i(0, 0, 0);
        private ModelAllign allign = ModelAllign.Center;
        private Vec3i blocksOffset = new Vec3i(0, 0, 0);
        private Vec3i voxelsOffset = new Vec3i(0, 0, 0);
        // "Carve into existing block" mode. When ON, the conveyor does NOT
        // break envelope cells that hold no model voxels — they stay as-is
        // in the world. Use case: inscribing a small sculpture into a wall
        // without destroying the wall around it.
        private bool carveMode = false;

        // Copy mode (sample existing chisel blocks → save as .vox)
        private CopyModeManager copyMode;
        private CopyModeHud copyHud;
        private long copySaveTickId;
        private const int COPY_SAVE_BUDGET_MS = 4;

        // VS fires InWorldAction repeatedly while a mouse button is held. The copy-mode
        // state machine would skip past all corners in one click. Time-based dedupe is
        // the simplest robust answer: ignore the same action if it fired within COOLDOWN
        // of the previous accepted fire. Edge-detection via "release" events isn't reliable
        // here — release for RightMouseDown isn't always observed (e.g. when consumed by
        // a dialog close). Cooldown is also handy as a UX safeguard against double-clicks.
        private long lastCopyRmbMs = 0;
        private long lastCopyLmbMs = 0;
        private const long COPY_CLICK_COOLDOWN_MS = 250;

        static int hLMDID = 500;
        static int hLMBID = 501;

        public override void StartClientSide(ICoreClientAPI api)
        {
            capi = api;
            BundledGenerators.EnsureInstalled(capi);
            UiFonts.Install(capi);
            Patchs.PatchAll();
            Profile1010.TryActivate(capi);

            progressHud = new ProgressHud(capi);
            progressHud.OnStartClicked = OnHudStart;
            progressHud.OnPauseClicked = OnHudPause;
            progressHud.OnStopClicked = OnHudStop;
            progressHud.OnCenterToggleClicked = OnHudCenterToggle;
            progressHud.OnCarveToggleClicked = OnHudCarveToggle;
            progressHud.OnStateChanged = OnProgressHudStateChanged;
            placementHud = new PlacementHud(capi);
            placementHud.OnMove = (dx, dy, dz) => DoVoxelShift(dx, dy, dz);
            placementHud.OnRotateY = dir => DoHotkeyTransform(dir > 0 ? "rotateCW" : "rotateCCW");
            placementHud.OnRotateX = dir => DoHotkeyTransform(dir > 0 ? "tiltUp" : "tiltDown");
            placementHud.PendingDisplacement = PendingDisplacementBlocks;
            ModelBrowserDialog.ResetVoxSessionRetention();
            browserDialog = new ModelBrowserDialog(capi, OnModelSelectedFromBrowser, OnGeneratedModel);
            WireBrowserModelSync();
            browserDialog.SetCarveMode(carveMode);
            browserDialog.OnStartCopyMode = OnStartCopyModeRequested;
            hologram = new HologramRenderer(capi);

            copyMode = new CopyModeManager(capi);
            copyHud = new CopyModeHud(capi);
            copyHud.OnSaveClicked = OnCopyHudSave;
            copyHud.OnCancelClicked = OnCopyHudCancel;
            copyMode.OnStateChanged += () =>
            {
                if (copyMode.State == CopyModeState.Inactive) copyHud.Hide();
                else copyHud.Update(copyMode.State, copyMode.SelectionBlockCount);
                RefreshPlacementHud();
            };

            // Register the custom hologram shader. Must happen after the renderer is constructed
            // so we can hand the compiled program to it. If compilation fails, the renderer
            // falls back to the standard shader path.
            capi.Event.ReloadShader += () =>
            {
                GpuModelPreview.RegisterShader(capi);
                var prog = HologramShader.Register(capi);
                hologram.SetShader(prog);
                return prog != null;
            };

            // RMB empty hand → position/confirm model
            capi.Input.InWorldAction += OnInWorldAction;

            // Auto-restore after world is fully loaded
            capi.Event.LevelFinalize += TryAutoRestore;

            // Register hotkey for model browser
            capi.Input.RegisterHotKey("autochisel_browser", "AutoChisel: Open Model Browser", GlKeys.Z, HotkeyType.GUIOrOtherControls);
            capi.Input.SetHotKeyHandler("autochisel_browser", OnToggleBrowser);

            // Register hotkeys for rotation (arrow keys)
            capi.Input.RegisterHotKey("autochisel_rotatecw", "AutoChisel: Rotate Y-axis CW", GlKeys.Right, HotkeyType.GUIOrOtherControls);
            capi.Input.RegisterHotKey("autochisel_rotateccw", "AutoChisel: Rotate Y-axis CCW", GlKeys.Left, HotkeyType.GUIOrOtherControls);
            capi.Input.RegisterHotKey("autochisel_tiltup", "AutoChisel: Tilt X-axis Up", GlKeys.Up, HotkeyType.GUIOrOtherControls);
            capi.Input.RegisterHotKey("autochisel_tiltdown", "AutoChisel: Tilt X-axis Down", GlKeys.Down, HotkeyType.GUIOrOtherControls);
            // Z-axis roll (Shift+Left/Right = rotate around camera-forward axis)
            capi.Input.RegisterHotKey("autochisel_rollcw",  "AutoChisel: Roll Z-axis CW",  GlKeys.Right, HotkeyType.GUIOrOtherControls, shiftPressed: true);
            capi.Input.RegisterHotKey("autochisel_rollccw", "AutoChisel: Roll Z-axis CCW", GlKeys.Left,  HotkeyType.GUIOrOtherControls, shiftPressed: true);
            capi.Input.SetHotKeyHandler("autochisel_rotatecw", OnRotateCW);
            capi.Input.SetHotKeyHandler("autochisel_rotateccw", OnRotateCCW);
            capi.Input.SetHotKeyHandler("autochisel_tiltup", OnTiltUp);
            capi.Input.SetHotKeyHandler("autochisel_tiltdown", OnTiltDown);
            capi.Input.SetHotKeyHandler("autochisel_rollcw",  OnRollCW);
            capi.Input.SetHotKeyHandler("autochisel_rollccw", OnRollCCW);
        }

        // Keeps the browser's loaded-model name in sync with auto-restored storage.
        private void WireBrowserModelSync()
        {
            if (browserDialog == null) return;
            browserDialog.LoadedModelNameProvider = () => storage?.GetFileName();
            browserDialog.PlacedModelProvider = () => modelPlaced && !placementShiftPending ? storage : null;
            browserDialog.OnModelRenamed = (oldStem, newStem) =>
            {
                if (storage != null &&
                    string.Equals(storage.GetFileName(), oldStem, StringComparison.OrdinalIgnoreCase))
                    storage.SetFileName(newStem);
            };
        }

        private void OnProgressHudStateChanged(ChiselHudState state)
        {
            // State changes no longer show the placement gizmo; it's driven solely by previewMode.
            RefreshPlacementHud();
        }

        private void RefreshPlacementHud()
        {
            if (placementHud == null) return;
            bool copyActive = copyMode != null && copyMode.State != CopyModeState.Inactive;
            // Only during live hologram placement; hidden as soon as the grid takes over.
            bool placement = previewMode && storage != null && !copyActive;
            if (placement) placementHud.Show(storage);
            else placementHud.Hide();
        }

        // --- RMB = show hologram, LMB = confirm → show grid ---

        private void OnInWorldAction(EnumEntityAction action, bool on, ref EnumHandling handling)
        {
            if (!on) return;
            // The placement panel sits over the world; never let its clicks confirm a hologram.
            if (placementHud != null && placementHud.IsShown &&
                !capi.Input.MouseGrabbed &&
                placementHud.ContainsScreenPoint(capi.Input.MouseX, capi.Input.MouseY))
            {
                if (action == EnumEntityAction.LeftMouseDown || action == EnumEntityAction.RightMouseDown)
                    handling = EnumHandling.PreventDefault;
                return;
            }
            if (conveyor != null && conveyor.ChisellingActive()) return;

            var slot = capi.World.Player.InventoryManager.ActiveHotbarSlot;
            if (slot == null || !slot.Empty) return;

            var blockSel = capi.World.Player.Entity.BlockSelection;
            if (blockSel == null) return;

            // Copy mode owns RMB/LMB while active — handle it first and bail.
            if (copyMode != null && copyMode.State != CopyModeState.Inactive)
            {
                if (copyMode.IsSaving)
                {
                    if (action == EnumEntityAction.RightMouseDown || action == EnumEntityAction.LeftMouseDown)
                        handling = EnumHandling.PreventDefault;
                    return;
                }
                long now = capi.ElapsedMilliseconds;

                if (action == EnumEntityAction.RightMouseDown)
                {
                    handling = EnumHandling.PreventDefault;
                    if (now - lastCopyRmbMs < COPY_CLICK_COOLDOWN_MS) return;
                    lastCopyRmbMs = now;
                    copyMode.OnRightClick(blockSel.Position);
                    return;
                }
                if (action == EnumEntityAction.LeftMouseDown && copyMode.State == CopyModeState.Selected)
                {
                    handling = EnumHandling.PreventDefault;
                    if (now - lastCopyLmbMs < COPY_CLICK_COOLDOWN_MS) return;
                    lastCopyLmbMs = now;
                    OnCopyHudSave();
                    return;
                }
                return;
            }

            if (storage == null) return;

            if (action == EnumEntityAction.RightMouseDown)
            {
                // ПКМ = поставить/переместить голограмму (без схемы)
                ShowHologramAt(blockSel.Position);
                handling = EnumHandling.PreventDefault;
            }
            else if (action == EnumEntityAction.LeftMouseDown && previewMode)
            {
                // ЛКМ в режиме голограммы = подтвердить → убрать голограмму, показать схему
                ConfirmPlacement();
                handling = EnumHandling.PreventDefault;
            }
        }

        // --- Copy mode entry/exit ---

        private void OnStartCopyModeRequested(string filenameHint)
        {
            if (conveyor != null && conveyor.ChisellingActive())
            {
                capi.ShowChatMessage("Cannot start copy mode while chiseling is active.");
                return;
            }

            modelPlaced = false;
            // Clear any active hologram/highlights so the selection cube is the only world overlay.
            hologram?.SetVisible(false);
            previewMode = false;
            RefreshPlacementHud();
            ClearHighlights();

            StopCopySaveTicker();
            copyMode.PendingFilename = filenameHint ?? "copy";
            copyMode.Arm();
            copyHud.Show(copyMode.State, 0);
            // Instructions are visible in the CopyModeHud itself (the "RMB: corner 1"
            // hint and the visible cube as you place corners) — no chat noise needed.
        }

        private void OnCopyHudSave()
        {
            if (copyMode == null || copyMode.IsSaving) return;
            if (!copyMode.StartSave(out string startErr))
            {
                capi.ShowChatMessage($"[AutoChisel] Save failed: {startErr ?? "(unknown)"}");
                return;
            }
            copyHud.ShowSaving(copyMode.SaveProcessedBlocks, copyMode.SaveTotalBlocks);
            if (copySaveTickId == 0)
                copySaveTickId = capi.World.RegisterGameTickListener(OnCopySaveTick, 10);
        }

        private void OnCopySaveTick(float dt)
        {
            if (copyMode == null || !copyMode.IsSaving)
            {
                StopCopySaveTicker();
                return;
            }
            bool finished = copyMode.PumpSave(COPY_SAVE_BUDGET_MS, out string fname, out string err, out var mapping);
            if (!finished)
            {
                copyHud.ShowSaving(copyMode.SaveProcessedBlocks, copyMode.SaveTotalBlocks);
                return;
            }
            StopCopySaveTicker();
            if (fname != null)
            {
                // Persist the auto-built palette→block mapping so loading this .vox later
                // skips the manual material assignment dialog.
                if (mapping != null && !mapping.IsEmpty)
                {
                    string keyNoExt = ModPaths.StripVoxExtension(fname);
                    browserDialog?.RegisterMappingForFile(keyNoExt, mapping);
                }
                capi.ShowChatMessage(mapping != null && !mapping.IsEmpty
                    ? $"[AutoChisel] Saved selection: {fname} (with {mapping.AssignedCount} pre-mapped materials)"
                    : $"[AutoChisel] Saved selection: {fname}");
                browserDialog?.NotifyModelSaved();
                copyHud.Hide();
            }
            else
            {
                copyHud.Update(copyMode.State, copyMode.SelectionBlockCount);
                capi.ShowChatMessage($"[AutoChisel] Save failed: {err ?? "(unknown)"}");
            }
        }

        private void StopCopySaveTicker()
        {
            if (copySaveTickId == 0) return;
            try { capi.World.UnregisterGameTickListener(copySaveTickId); } catch { }
            copySaveTickId = 0;
        }

        private void OnCopyHudCancel()
        {
            StopCopySaveTicker();
            copyMode?.Cancel();
            copyHud.Hide();
            // HUD disappearing is the cancel feedback.
        }

        private void ShowHologramAt(BlockPos pos)
        {
            blocksOffset = pos.ToVec3i();
            storage.SetBlockVoxelsOffsetAndAllign(blocksOffset, voxelsOffset, allign);
            placementShiftPending = false;

            modelPlaced = true;
            // Show ONLY hologram, no grid highlights
            ClearHighlights();
            hologram.SetModel(storage);
            hologram.SetVisible(true);
            previewMode = true;
            RefreshPlacementHud();

            // Sticky HUD message — visible while the hologram is up; cleared
            // on confirm.
            progressHud?.SetWarning("hologram",
                Lang.T("Hologram placed — arrows to rotate, LMB to confirm"), priority: 50);
        }

        private void ConfirmPlacement()
        {
            // Hide hologram, show block grid
            hologram.SetVisible(false);
            previewMode = false;
            RefreshPlacementHud();

            FlushPlacementShift();
            HiLightModelBlocks(storage.GetModelHighlightList());
            HiLightModelDimension(storage.GetDimensionsHighlightList());

            // Stays until the user presses Start (cleared in OnHudStart).
            progressHud?.SetWarning("hologram",
                Lang.T("Position confirmed — press Start to begin"), priority: 50);
        }

        // --- Auto-restore from previous session ---

        /// <summary>
        /// Restores VoxelsStorage from progress file.
        /// For .vox models: loads from file. For generated: re-runs the generator.
        /// </summary>
        private VoxelsStorage RestoreStorage(ChiselProgress progress)
        {
            VoxelsStorage storage;

            // Generated model — re-run generator with saved params. Built-ins are gone;
            // we only know how to re-run user scripts. If the script that produced
            // this model isn't installed (or was renamed), restore fails gracefully.
            if (!string.IsNullOrEmpty(progress.GeneratorName) && progress.GeneratorParams != null)
            {
                var gen = ScriptLoader.LoadUserGenerators(capi)
                    .FirstOrDefault(g => g.Name == progress.GeneratorName);
                if (gen == null) return null;

                try
                {
                    var shape = gen.Generate(progress.GeneratorParams);
                    // Keep the model key and generator identity separate so a renamed
                    // generated model resumes from its current progress file.
                    string modelKey = !string.IsNullOrEmpty(progress.ModelFileName)
                        ? progress.ModelFileName
                        : gen.Name;
                    storage = VoxelArrayConverter.FromShape(shape, modelKey,
                        gen.Name, progress.GeneratorParams);
                }
                catch { return null; }
            }
            else
            {
                // Regular .vox file
                storage = new VoxelsStorage(progress.ModelFileName);
                if (storage.GetBlockCount() == 0) return null;
            }

            // Restore material mapping if present in progress file
            if (storage != null && progress.MaterialAssignments != null && progress.MaterialAssignments.Count > 0)
            {
                var mapping = new MaterialMapping
                {
                    Assignments = new Dictionary<byte, string>(progress.MaterialAssignments)
                };
                storage.MaterialMapping = mapping;
            }

            return storage;
        }

        /// <summary>Applies saved placement, rotation, centering and carve mode to the live model.</summary>
        private void ApplyProgressPlacement(VoxelsStorage target, ChiselProgress progress)
        {
            if (target == null || progress == null) return;
            blocksOffset = new Vec3i(progress.StartX, progress.StartY, progress.StartZ);
            voxelsOffset = new Vec3i(progress.OffsetVoxX, progress.OffsetVoxY, progress.OffsetVoxZ);
            if (Enum.TryParse<ModelAllign>(progress.Alignment, out var savedAlign))
                allign = savedAlign;
            target.SetRotation(progress.RotationX, progress.RotationY, progress.RotationZ);
            if (target.GetCenterInBlockEnvelope() != progress.CenterInBlockEnvelope)
                target.SetCenterInBlockEnvelope(progress.CenterInBlockEnvelope);
            target.SetBlockVoxelsOffsetAndAllign(blocksOffset, voxelsOffset, allign);
            modelPlaced = true;
            placementShiftPending = false;
            if (progress.CarveMode.HasValue)
            {
                carveMode = progress.CarveMode.Value;
                progressHud?.SetCarveEnabled(carveMode);
                browserDialog?.SetCarveMode(carveMode);
            }
        }

        private void TryAutoRestore()
        {
            try
            {
                var progress = ChiselConveyor.FindProgressFile();
                if (progress == null) return;

                // Restore either from .vox file or by re-running the generator
                storage = RestoreStorage(progress);
                modelPlaced = false;
                browserDialog?.RememberLoadedFile(storage);
                if (storage == null || storage.GetBlockCount() == 0) { storage = null; return; }

                ApplyProgressPlacement(storage, progress);

                // Show paused HUD with progress
                float pct = progress.TotalOperations > 0
                    ? (float)progress.CurrentIndex / progress.TotalOperations * 100f : 0f;

                progressHud?.SetCenterEnabled(storage.GetCenterInBlockEnvelope());
                progressHud?.SetCarveEnabled(carveMode);
                progressHud.ShowModelLoaded();
                progressHud.UpdateProgress(pct);
                progressHud.ShowPaused();

                // Show grid at saved position
                HiLightModelBlocks(storage.GetModelHighlightList());
                HiLightModelDimension(storage.GetDimensionsHighlightList());

                capi.ShowChatMessage($"Restored: {progress.ModelFileName} ({pct:F0}% done). Press Start to continue.");
            }
            catch (Exception) { }
        }

        // --- HUD button handlers ---

        private void OnHudStart()
        {
            if (storage == null)
            {
                progressHud?.SetTransientMessage("hologram", "No model loaded", priority: 50);
                return;
            }

            // Clear placement guidance — chiseling is starting/resuming, the bar is the focus now.
            progressHud?.SetWarning("hologram", null);
            progressHud?.ClearIncomplete();
            FlushPlacementShift();

            // Placement is over once Start is pressed; drop the hologram gizmo (grid takes over).
            hologram?.SetVisible(false);
            previewMode = false;
            RefreshPlacementHud();

            if (conveyor != null && conveyor.ChisellingActive())
            {
                // Resume from pause (same session) — HUD state change is feedback enough.
                conveyor.ResumeConveyor();
                progressHud?.ShowChiseling();
                return;
            }

            // Check for saved progress (resume from previous session)
            var progress = ChiselConveyor.LoadProgress(storage.GetFileName());
            if (progress != null)
            {
                ApplyProgressPlacement(storage, progress);
                progressHud?.SetCenterEnabled(storage.GetCenterInBlockEnvelope());
                var resumed = CreateConveyor();
                RestorePendingMaterialRequests(resumed);
                resumed.ResumeFromIndex(progress.CurrentIndex);
                if (!conveyor.ChisellingActive())
                {
                    bool complete = conveyor.IsCompletionConfirmed;
                    if (complete) ClearPendingMaterialRequests();
                    else CapturePendingMaterialRequests();
                    CleanupConveyor();
                    if (!complete) progressHud?.ShowIncomplete();
                    progressHud?.SetTransientMessage("hologram",
                        Lang.T(complete
                            ? "Model already complete — nothing to chisel"
                            : "Chiseling incomplete — model completion was not confirmed"),
                        priority: 50, durationMs: 5000);
                    return;
                }

                hologram?.SetVisible(false);
                previewMode = false;
                progressHud?.ShowChiseling();
                return;
            }

            // Start new chiseling
            var started = CreateConveyor();
            started.StartConveyor();
            RestorePendingMaterialRequests(started);

            if (!conveyor.ChisellingActive())
            {
                bool complete = conveyor.IsCompletionConfirmed;
                if (complete) ClearPendingMaterialRequests();
                else CapturePendingMaterialRequests();
                CleanupConveyor();
                if (!complete) progressHud?.ShowIncomplete();
                progressHud?.SetTransientMessage("hologram",
                    Lang.T(complete
                        ? "Model already complete — nothing to chisel"
                        : "Chiseling incomplete — model completion was not confirmed"),
                    priority: 50, durationMs: 5000);
                return;
            }

            hologram?.SetVisible(false);
            previewMode = false;
            progressHud?.ShowChiseling();
        }

        private void OnHudPause()
        {
            if (conveyor == null || !conveyor.ChisellingActive()) return;
            conveyor.PauseConveyor();
            // Drop transient run-time warnings (reach / chisel / material) — the
            // conveyor is now paused for a different reason; the amber pill from a
            // pre-pause condition shouldn't linger. They'll re-appear if still true
            // on the next Resume tick.
            progressHud?.SetWarning("reach", null);
            progressHud?.SetWarning("chisel", null);
            progressHud?.SetWarning("material", null);
            progressHud.ShowPaused();
            // HUD already shows the "PAUSED" state in the ETA slot.
        }

        /// <summary>
        /// HUD "Center" button — toggles X/Z block-envelope centering on the current
        /// model. Only meaningful in the placement phase; the conveyor's running
        /// state is checked because changing the model bbox mid-run would desync
        /// the progress index. Updates the highlight grid (or hologram if visible)
        /// to show the new placement immediately.
        /// </summary>
        private void OnHudCenterToggle()
        {
            if (storage == null)
            {
                progressHud?.SetTransientMessage("hologram",
                    Lang.T("No model loaded"), priority: 50, durationMs: 2500);
                return;
            }
            if (conveyor != null && conveyor.ChisellingActive())
            {
                // Locked while chiselling — explain instead of silently dropping
                // the click, so users don't think the button is broken.
                progressHud?.SetTransientMessage("center",
                    Lang.T("Centering can't be changed while chiselling"),
                    priority: 80, durationMs: 3000);
                return;
            }

            bool next = !storage.GetCenterInBlockEnvelope();
            storage.SetCenterInBlockEnvelope(next);
            // SetCenterInBlockEnvelope already rebuilds the model — re-apply the
            // current offsets so block alignment recomputes against the new bbox.
            storage.SetBlockVoxelsOffsetAndAllign(blocksOffset, voxelsOffset, allign);

            // Force-clear the OLD highlight cubes BEFORE drawing the new ones.
            // VS keeps highlights keyed by id, and a small bbox shrink leaves
            // stale "ghost" cubes from the previous bigger envelope until the
            // next clear — which is what made the toggle feel inconsistent.
            ClearHighlights();
            UpdatePreview();
            progressHud?.SetCenterEnabled(next);

            // Visible confirmation so toggling on a model whose bbox is already
            // 16-aligned (no actual voxel shift) doesn't look like a no-op.
            progressHud?.SetTransientMessage("center",
                next ? Lang.T("Centering: ON") : Lang.T("Centering: OFF"),
                priority: 60, durationMs: 1500);
        }

        /// <summary>
        /// HUD "Carve" button — flips carve-into-existing-block mode. When ON
        /// the conveyor will leave envelope cells that hold no model voxels
        /// untouched in the world. Practical effect: a small sculpture can be
        /// chiselled INTO a wall without breaking the rest of the wall.
        /// </summary>
        private void OnHudCarveToggle()
        {
            if (storage == null)
            {
                progressHud?.SetTransientMessage("hologram",
                    Lang.T("No model loaded"), priority: 50, durationMs: 2500);
                return;
            }
            if (conveyor != null && conveyor.ChisellingActive())
            {
                // Changing this mid-run would either re-introduce already-broken
                // ops or skip ops that were already queued, so it's locked
                // while the conveyor is actively chiselling.
                progressHud?.SetTransientMessage("carve",
                    Lang.T("Centering can't be changed while chiselling"),
                    priority: 80, durationMs: 3000);
                return;
            }
            carveMode = !carveMode;
            progressHud?.SetCarveEnabled(carveMode);
            browserDialog?.SetCarveMode(carveMode);
            progressHud?.SetTransientMessage("carve",
                carveMode ? Lang.T("Carve-in-block mode: ON")
                          : Lang.T("Carve-in-block mode: OFF"),
                priority: 60, durationMs: 2500);
        }

        private void OnHudStop()
        {
            ClearPendingMaterialRequests();
            if (conveyor != null && conveyor.ChisellingActive())
            {
                conveyor.StopConveyor();
                CleanupConveyor();
            }
            else if (storage != null)
            {
                ChiselConveyor.DeleteProgressFile(storage.GetFileName());
            }

            storage = null;
            hologram.SetVisible(false);
            previewMode = false;
            placementShiftPending = false;
            RefreshPlacementHud();
            progressHud.ClearAllWarnings();
            progressHud.Hide();
            ClearHighlights();
        }

        private bool OnToggleBrowser(KeyCombination kc)
        {
            // Defensive: on servers the browserDialog may not have been fully initialized
            // at first world load — log so we can see if this path is reached.
            if (browserDialog == null)
            {
                capi?.ShowChatMessage("[AutoChisel] Browser dialog not initialized. Reconnect to world.");
                capi?.Logger.Warning("[AutoChisel] OnToggleBrowser: browserDialog is null");
                return true;
            }

            if (conveyor != null && conveyor.ChisellingActive())
            {
                capi.ShowChatMessage("Cannot browse while chiseling is active.");
                return true;
            }

            try
            {
                if (browserDialog.IsOpened())
                {
                    // Let the focused model search field receive the character instead
                    // of treating the hotkey as close.
                    if (browserDialog.ConsumesHotkeyInput) return false;
                    browserDialog.TryClose();
                }
                else
                {
                    FlushPlacementShift();
                    browserDialog.SetCarveMode(carveMode);
                    browserDialog.TryOpen();
                }
            }
            catch (Exception e)
            {
                capi.Logger.Error("[AutoChisel] Browser toggle failed: " + e);
                capi.ShowChatMessage("[AutoChisel] Cannot open browser: " + e.Message);
            }
            return true;
        }

        private void OnGeneratedModel(VoxelsStorage generatedStorage)
        {
            if (conveyor != null && conveyor.ChisellingActive()) return;

            storage = generatedStorage;
            modelPlaced = false;
            browserDialog?.RememberLoadedFile(storage);
            voxelsOffset = new Vec3i(0, 0, 0);
            previewMode = false;
            placementShiftPending = false;
            hologram.SetVisible(false);
            RefreshPlacementHud();
            // Drop guidance/transient badges from the previous model (e.g. an old
            // "Hologram placed" pill).
            progressHud?.ClearAllWarnings();
            progressHud?.SetCenterEnabled(storage.GetCenterInBlockEnvelope());
            progressHud?.SetCarveEnabled(carveMode);
            progressHud.ShowModelLoaded();
        }

        private void OnModelSelectedFromBrowser(string filename, MaterialMapping mapping, VoxelsStorage readyStorage)
        {
            if (conveyor != null && conveyor.ChisellingActive()) return;

            if (readyStorage == null || readyStorage.GetBlockCount() == 0)
            {
                capi?.ShowChatMessage($"[AutoChisel] Model '{filename}' is not ready or failed to load.");
                storage = null;
                return;
            }
            storage = readyStorage;
            modelPlaced = false;
            browserDialog?.RememberLoadedFile(storage);

            // Attach material mapping (may be empty → mono-color fallback).
            // For mono-colour models — including copy-mode results that always
            // arrive with a pre-baked single-block mapping — we DELIBERATELY
            // discard the pre-set so the player isn't locked into a block they
            // may not have. With no mapping the conveyor falls back to "use
            // whatever block is in the active hotbar slot", which is the only
            // way the user can swap material for a mono-colour model (there's
            // no Colors dialog for it in the browser).
            if (storage.IsColored)
                storage.MaterialMapping = mapping != null ? mapping.Clone() : new MaterialMapping();
            else
                storage.MaterialMapping = new MaterialMapping();

            voxelsOffset = new Vec3i(0, 0, 0);
            previewMode = false;
            placementShiftPending = false;
            hologram.SetVisible(false);
            RefreshPlacementHud();
            // Drop guidance/transient badges from the previous model.
            progressHud?.ClearAllWarnings();

            // No "Model loaded ..." chat — the browser closes and the HUD opens, that's enough.
            progressHud?.SetCenterEnabled(storage.GetCenterInBlockEnvelope());
            progressHud?.SetCarveEnabled(carveMode);
            progressHud?.ShowModelLoaded();
        }

        public override void Dispose()
        {
            ClearPendingMaterialRequests();
            // On game exit: SAVE progress, don't delete it (so we can resume next session)
            if (conveyor != null && conveyor.ChisellingActive())
            {
                conveyor.PauseConveyor(); // saves progress + unregisters tick
            }
            conveyor?.Dispose();
            progressHud?.Hide();
            placementHud?.Hide();
            placementHud?.Dispose();
            StopCopySaveTicker();
            copyHud?.Hide();
            copyMode?.Cancel();
            browserDialog?.Dispose();
            ModelBrowserDialog.ResetVoxSessionRetention();
            hologram?.Dispose();
            GpuModelPreview.Dispose(capi);
            VoxelTheme.Dispose(capi);
            UiFonts.Uninstall();
            capi.Input.InWorldAction -= OnInWorldAction;
            capi.Event.LevelFinalize -= TryAutoRestore;
            Profile1010.Deactivate();
            Patchs.UnpatchAll();
            base.Dispose();
        }

        private void DoTransform(string action)
        {
            if (storage == null) return;
            if (conveyor != null && conveyor.ChisellingActive()) return;

            switch (action)
            {
                case "rotateCW": storage.RotateY_CW(); break;
                case "rotateCCW": storage.RotateY_CCW(); break;
                case "tiltUp": storage.RotateX_CW(); break;
                case "tiltDown": storage.RotateX_CCW(); break;
                case "rollCW": storage.RotateZ_CW(); break;
                case "rollCCW": storage.RotateZ_CCW(); break;
            }

            UpdatePreview();
        }

        private void UpdatePreview()
        {
            if (storage == null) return;
            storage.SetBlockVoxelsOffsetAndAllign(blocksOffset, voxelsOffset, allign);
            placementShiftPending = false;

            if (previewMode)
            {
                // Only hologram, no grid
                hologram.SetModel(storage);
            }
            else
            {
                // Only grid, no hologram
                HiLightModelBlocks(storage.GetModelHighlightList());
                HiLightModelDimension(storage.GetDimensionsHighlightList());
            }
        }

        // --- Hotkey handlers ---

        private bool OnRotateCW(KeyCombination kc)  => DoHotkeyTransform("rotateCW");
        private bool OnRotateCCW(KeyCombination kc) => DoHotkeyTransform("rotateCCW");
        private bool OnTiltUp(KeyCombination kc)    => DoHotkeyTransform("tiltUp");
        private bool OnTiltDown(KeyCombination kc)  => DoHotkeyTransform("tiltDown");
        private bool OnRollCW(KeyCombination kc)    => DoHotkeyTransform("rollCW");
        private bool OnRollCCW(KeyCombination kc)   => DoHotkeyTransform("rollCCW");

        private bool DoHotkeyTransform(string action)
        {
            if (storage == null || (conveyor != null && conveyor.ChisellingActive()))
                return false;

            DoTransform(action);
            // Visual rotation is feedback enough — no chat spam.
            return true;
        }

        /// <summary>
        /// Shifts the model by (dx, dy, dz) voxels and updates the hologram /
        /// grid highlights so the player sees the move immediately. Guarded
        /// against changes mid-chiselling — moving the bbox would desync the
        /// progress index against the world.
        /// </summary>
        private bool DoVoxelShift(int dx, int dy, int dz)
        {
            if (storage == null || (conveyor != null && conveyor.ChisellingActive()))
                return false;

            voxelsOffset = new Vec3i(voxelsOffset.X + dx,
                                     voxelsOffset.Y + dy,
                                     voxelsOffset.Z + dz);
            // Pure translation while the hologram is up: move the rendered mesh instead of
            // rebuilding storage, surface cache, HUD preview and hologram mesh per drag step.
            // The deferred storage rebuild happens once on confirm/start/rotation.
            if (previewMode)
            {
                if (!placementShiftPending)
                {
                    pendingVoxelShift = new Vec3i(0, 0, 0);
                    placementShiftPending = true;
                }
                pendingVoxelShift = new Vec3i(pendingVoxelShift.X + dx,
                                              pendingVoxelShift.Y + dy,
                                              pendingVoxelShift.Z + dz);
                hologram.ShiftOrigin(dx / 16f, dy / 16f, dz / 16f);
                return true;
            }
            storage.SetBlockVoxelsOffsetAndAllign(blocksOffset, voxelsOffset, allign);
            ClearHighlights();
            UpdatePreview();
            return true;
        }

        /// <summary>World displacement (blocks) applied to the hologram but not yet rebuilt
        /// into storage bounds; PlacementHud subtracts it so its view centre stays live.</summary>
        private Vec3d PendingDisplacementBlocks()
        {
            if (!placementShiftPending) return null;
            return new Vec3d(pendingVoxelShift.X / 16.0,
                             pendingVoxelShift.Y / 16.0,
                             pendingVoxelShift.Z / 16.0);
        }

        private void FlushPlacementShift()
        {
            if (!placementShiftPending || storage == null) return;
            placementShiftPending = false;
            storage.SetBlockVoxelsOffsetAndAllign(blocksOffset, voxelsOffset, allign);
        }

        // --- Event handlers ---

        private void OnProgressChanged(float percent)
        {
            int remaining = conveyor?.GetEstimatedRemainingSeconds() ?? -1;
            progressHud.UpdateProgress(percent, remaining);
        }

        private void OnReachStateChanged(bool blocked)
        {
            progressHud?.SetWarning("reach",
                blocked ? Lang.T("Paused — move closer to the model") : null, priority: 100);
        }

        private void OnChiselMissing(bool missing)
        {
            progressHud?.SetWarning("chisel",
                missing ? Lang.T("Take a chisel in your hand") : null, priority: 90);
        }

        private void OnMaterialMissing(string blockName)
        {
            // {0} placeholder lets the RU translation reflow the sentence around
            // the block name ("Нужен 'имя' в инвентаре").
            progressHud?.SetWarning("material",
                string.IsNullOrEmpty(blockName) ? null
                    : string.Format(Lang.T("Need '{0}' in inventory"), blockName),
                priority: 90);
        }

        /// <summary>
        /// HUD pill for the "cursor is busy" stall. Fires when the conveyor
        /// can't run AddMaterial because the player's mouse slot is holding
        /// an item — typically because the player picked something up while
        /// the conveyor was waiting on a reach pause. Without this badge the
        /// conveyor used to silently freeze; now the player knows why.
        /// </summary>
        private void OnMouseBusy(bool busy)
        {
            progressHud?.SetWarning("mouse",
                busy ? Lang.T("Drop what's in your cursor — conveyor is stuck") : null,
                priority: 95);
        }

        /// <summary>
        /// HUD feedback for the post-run verification pass. Shows "Checking
        /// — N voxels to fix" pill so the post-run pause doesn't look like
        /// a hang on big models. Cleared by OnChiselingCompleted when the
        /// final pass finishes.
        /// </summary>
        private void OnVerificationStatus(int pass, int remaining)
        {
            if (remaining <= 0)
            {
                progressHud?.SetWarning("verify", null);
                return;
            }
            // pass == 0 is the "settle" phase: we're not fixing anything yet,
            // just waiting for the server to finish applying what we sent. The
            // count shrinking is honest feedback that it's catching up, not a
            // hang.
            string msg = pass == 0
                ? string.Format(Lang.T("Syncing with server — {0} voxels left"), remaining)
                : string.Format(Lang.T("Checking results — pass {0}, {1} voxels to fix"), pass, remaining);
            progressHud?.SetWarning("verify", msg, priority: 70);
        }

        private ChiselConveyor CreateConveyor()
        {
            CleanupConveyor();
            var c = new ChiselConveyor(capi, storage);
            c.PreserveSurroundings = carveMode;
            c.OnProgressChanged += OnProgressChanged;
            c.OnCompleted += OnChiselingCompleted;
            c.OnIncomplete += OnChiselingIncomplete;
            c.OnReachStateChanged += OnReachStateChanged;
            c.OnChiselMissingChanged += OnChiselMissing;
            c.OnMaterialMissingChanged += OnMaterialMissing;
            c.OnVerificationStatusChanged += OnVerificationStatus;
            c.OnMouseBusyChanged += OnMouseBusy;
            conveyor = c;
            return c;
        }

        private string CurrentWorldKey()
            => Convert.ToString(capi?.World?.SavegameIdentifier) + "|"
               + Convert.ToString(capi?.World?.Seed);

        private void CapturePendingMaterialRequests()
        {
            var snap = conveyor?.SnapshotMaterialRequests();
            if (snap == null || snap.Count == 0 || storage == null)
            {
                ClearPendingMaterialRequests();
                return;
            }
            pendingMaterialRequests = snap;
            pendingMaterialStorage = storage;
            pendingMaterialWorld = CurrentWorldKey();
        }

        private void RestorePendingMaterialRequests(ChiselConveyor target)
        {
            var requests = pendingMaterialRequests;
            var savedStorage = pendingMaterialStorage;
            var savedWorld = pendingMaterialWorld;
            ClearPendingMaterialRequests();
            if (target == null || requests == null || requests.Count == 0
                || !ReferenceEquals(savedStorage, storage)
                || savedWorld != CurrentWorldKey())
                return;
            target.RestoreMaterialRequests(requests);
        }

        private void ClearPendingMaterialRequests()
        {
            pendingMaterialRequests = null;
            pendingMaterialStorage = null;
            pendingMaterialWorld = null;
        }

        private void CleanupConveyor()
        {
            if (conveyor != null)
            {
                conveyor.OnProgressChanged -= OnProgressChanged;
                conveyor.OnCompleted -= OnChiselingCompleted;
                conveyor.OnIncomplete -= OnChiselingIncomplete;
                conveyor.OnReachStateChanged -= OnReachStateChanged;
                conveyor.OnChiselMissingChanged -= OnChiselMissing;
                conveyor.OnMaterialMissingChanged -= OnMaterialMissing;
                conveyor.OnVerificationStatusChanged -= OnVerificationStatus;
                conveyor.OnMouseBusyChanged -= OnMouseBusy;
                conveyor.Dispose();
                conveyor = null;
            }
            // Wipe warnings tied to the conveyor's run, but keep transient HUD messages
            // (hologram-placed etc.) intact — the HUD itself may still be open.
            progressHud?.SetWarning("reach", null);
            progressHud?.SetWarning("chisel", null);
            progressHud?.SetWarning("material", null);
            progressHud?.SetWarning("verify", null);
            progressHud?.SetWarning("mouse", null);
        }

        private void OnChiselingCompleted()
        {
            ClearPendingMaterialRequests();
            progressHud.ClearAllWarnings();
            progressHud.Hide();
            ClearHighlights();
            CleanupConveyor();
            hologram.SetVisible(false);
            previewMode = false;
            placementShiftPending = false;
            RefreshPlacementHud();
            storage = null; // full reset — no more RMB hologram after completion
        }

        private void OnChiselingIncomplete()
        {
            CapturePendingMaterialRequests();
            progressHud?.ClearAllWarnings();
            ClearHighlights();
            CleanupConveyor();
            progressHud?.ShowIncomplete();
            progressHud?.SetTransientMessage("hologram",
                Lang.T("Chiseling incomplete — model completion was not confirmed"),
                priority: 50, durationMs: 6000);
            hologram?.SetVisible(false);
            previewMode = false;
            RefreshPlacementHud();
        }

        // --- Highlighting ---

        private void HiLightModelBlocks(List<BlockPos> blockPosList)
        {
            var colors = new List<int> { ColorUtil.ToRgba(100, 0, 250, 0) };
            capi.World.HighlightBlocks(capi.World.Player, hLMBID, blockPosList, colors,
                EnumHighlightBlocksMode.Absolute, EnumHighlightShape.Arbitrary);
        }

        private void HiLightModelDimension(List<BlockPos> blockPosList)
        {
            var colors = new List<int> { ColorUtil.ToRgba(100, 0, 0, 250) };
            capi.World.HighlightBlocks(capi.World.Player, hLMDID, blockPosList, colors,
                EnumHighlightBlocksMode.Absolute, EnumHighlightShape.Cube);
        }

        private void ClearHighlights()
        {
            capi.World.HighlightBlocks(capi.World.Player, hLMDID, new List<BlockPos>(),
                EnumHighlightBlocksMode.Absolute, EnumHighlightShape.Cube);
            capi.World.HighlightBlocks(capi.World.Player, hLMBID, new List<BlockPos>(),
                EnumHighlightBlocksMode.Absolute, EnumHighlightShape.Cube);
        }
    }
}
