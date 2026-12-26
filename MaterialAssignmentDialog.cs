using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace AutomaticChiselling
{
    /// <summary>
    /// Material window (#mat). Thin GuiDialog wrapper around the drafted
    /// MaterialWindowController and its Cairo element. Only Apply persists via
    /// onUpdated; Cancel/X/Esc discard the draft. The separate placement path
    /// (onLoadRequested) is explicit through RequestPlacement and is never
    /// invoked implicitly on open, auto-pick or Apply.
    /// </summary>
    public class MaterialAssignmentDialog : GuiDialog
    {
        private readonly Action<MaterialMapping> onUpdated;
        private readonly Action onLoadRequested;
        private readonly MaterialWindowController controller;
        private readonly MaterialWindowElement element;
        private ElementBounds bgBounds;
        private long openStartMs;
        private bool closingPlayed;
        private bool guideOpen;

        public override string ToggleKeyCombinationCode => "autochisel_materials";

        public MaterialAssignmentDialog(ICoreClientAPI capi, string modelName,
            List<byte> usedIndices, byte[][] palette,
            MaterialMapping mapping, Action<MaterialMapping> onUpdated,
            VoxelsStorage storage = null,
            Action onLoadRequested = null) : base(capi)
        {
            this.onUpdated = onUpdated;
            this.onLoadRequested = onLoadRequested;
            openStartMs = capi.ElapsedMilliseconds;

            controller = new MaterialWindowController(capi, modelName, usedIndices, palette,
                mapping, storage, null, null,
                onApply: applied => this.onUpdated?.Invoke(applied),
                onClose: CloseFromController,
                onLoadRequested: this.onLoadRequested);

            bgBounds = ElementBounds.Fixed(0, 0, MaterialWindowLayout.W, MaterialWindowLayout.H);
            element = new MaterialWindowElement(capi, controller, bgBounds);
            controller.OnGuideRequested = OpenGuide;
            BuildComposer();
            controller.RefreshPreview();
        }

        internal MaterialWindowController Controller => controller;
        internal MaterialWindowElement WindowElement => element;
        internal bool GuideOpen => guideOpen;

        private void BuildComposer()
        {
            var dialogBounds = ElementStdBounds.AutosizedMainDialog
                .WithAlignment(EnumDialogArea.CenterMiddle);
            var composer = capi.Gui.CreateCompo("autochisel_materials", dialogBounds);
            if (guideOpen)
            {
                SharedGuide.AddMaterials(composer, capi, bgBounds, CloseGuide);
            }
            else
            {
                composer.AddInteractiveElement(element, "materialWindow");
                MaterialWindowBlockSearch.Add(composer, capi, controller);
            }
            SingleComposer = composer.Compose();
            if (!guideOpen)
                MaterialWindowBlockSearch.Sync(SingleComposer, controller);
        }

        private void OpenGuide()
        {
            if (controller.Closed || guideOpen || controller.EditRow >= 0 || controller.PaneSplitter.Dragging)
                return;
            guideOpen = true;
            BuildComposer();
        }

        private void CloseGuide()
        {
            if (!guideOpen) return;
            guideOpen = false;
            BuildComposer();
        }

        /// <summary>
        /// Explicit, separate placement entry point. Never called implicitly by
        /// opening the window, auto-pick, draft edits or Apply.
        /// </summary>
        public void RequestPlacement()
        {
            if (!controller.Closed) controller.RequestPlacement();
        }

        private void CloseFromController()
        {
            try
            {
                if (!IsOpened()) return;
                TryClose();
            }
            catch { }
        }

        public override void OnRenderGUI(float deltaTime)
        {
            if (GpuModelPreview.NeedsCpuFallback(controller.PreviewTexture))
                controller.RefreshPreview();
            VoxelTheme.AnimateComposer(capi, SingleComposer, openStartMs, VoxelTheme.ChromeDurationMs);
            if (!guideOpen)
                MaterialWindowBlockSearch.Sync(SingleComposer, controller);
            base.OnRenderGUI(deltaTime);
            VoxelTheme.DrawRevealMask(capi, bgBounds, openStartMs);
        }

        public override void OnKeyDown(KeyEvent args)
        {
            if (args != null && guideOpen && (args.KeyCode == (int)GlKeys.Escape || args.KeyCode == (int)GlKeys.F1))
            {
                CloseGuide();
                args.Handled = true;
                return;
            }
            if (args != null && args.KeyCode == (int)GlKeys.F1 && controller.RequestGuide())
            {
                args.Handled = true;
                return;
            }
            if (args != null && args.KeyCode == (int)GlKeys.Escape &&
                !controller.PaneSplitter.Dragging && MaterialWindowBlockSearch.IsFocused(SingleComposer))
            {
                SingleComposer?.UnfocusOwnElements();
                args.Handled = true;
                return;
            }
            if (args != null && !guideOpen && element.HandleKeyDown(capi, args)) return;
            base.OnKeyDown(args);
        }

        public override void OnKeyPress(KeyEvent args)
        {
            if (guideOpen) return;
            base.OnKeyPress(args);
        }

        public override bool CaptureAllInputs() =>
            IsOpened() && !controller.Closed &&
            (guideOpen || controller.PaneSplitter.Dragging || controller.EditRow >= 0 ||
             MaterialWindowBlockSearch.IsFocused(SingleComposer));

        public override bool OnEscapePressed()
        {
            if (guideOpen)
            {
                CloseGuide();
                return false;
            }
            if (MaterialWindowBlockSearch.IsFocused(SingleComposer))
            {
                SingleComposer?.UnfocusOwnElements();
                return false;
            }
            if (controller.PaneSplitter.Dragging)
            {
                controller.PaneSplitter.Cancel();
            }
            if (controller.EditRow >= 0)
            {
                controller.ClosePopup();
            }
            if (!controller.Closed)
            {
                controller.Cancel();
            }
            return IsOpened() ? base.OnEscapePressed() : true;
        }

        public override bool TryClose()
        {
            if (!closingPlayed)
            {
                closingPlayed = true;
                try { VoxelFxOverlay.PlayScatter(capi, bgBounds); } catch { }
            }
            return base.TryClose();
        }

        public override void OnGuiOpened()
        {
            closingPlayed = false;
            openStartMs = capi.ElapsedMilliseconds;
            base.OnGuiOpened();
        }

        public override void OnGuiClosed()
        {
            try { controller.PaneSplitter.Cancel(); base.OnGuiClosed(); } finally { ReleaseStorage(); }
        }

        internal void ReleaseStorage()
        {
            controller.Dispose();
        }
    }
}
