using System;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace AutomaticChiselling
{
    /// <summary>
    /// Lightweight read-only preview window for a model. Used for mono-color models
    /// in the Models tab — they have no palette to assign, but the player still wants
    /// to inspect them in 3D before loading. Mirrors the 3D viewport from
    /// MaterialAssignmentDialog (drag-to-rotate, lazy texture rebuild) but without
    /// any of the row UI / inventory scanning.
    /// </summary>
    public class ModelPreviewDialog : GuiDialog
    {
        private const int DLG_W = 380;
        private const int HEADER_H = 38;     // title bar
        private const int PV_SIZE = 320;
        private const int PAD = 14;
        private const int FOOTER_H = 24;     // hint line
        private const int LOAD_BTN_H = 32;
        private const int LOAD_BTN_W = 160;

        private readonly string modelName;
        private VoxelsStorage storage;
        // Optional callback so the preview window can act as a Load shortcut for
        // mono-colour models (the Models-tab row already has a Load button — this
        // mirrors it, same as the Material dialog's centred Load button).
        private readonly Action onLoadRequested;

        private ElementBounds previewBoxBounds;
        private ElementBounds bgBounds;
        private long openStartMs;
        private bool closingPlayed;
        private LoadedTexture previewTexture;
        private double previewYaw = SceneProjection.DefaultPreviewYaw;
        private double previewPitch = SceneProjection.DefaultPreviewPitch;
        private bool dragging = false;
        private double dragStartX, dragStartY, dragStartYaw, dragStartPitch;
        private long lastDragRebuildMs = 0;

        public override string ToggleKeyCombinationCode => "autochisel_preview";

        public ModelPreviewDialog(ICoreClientAPI capi, string modelName, VoxelsStorage storage,
            Action onLoadRequested = null)
            : base(capi)
        {
            this.modelName = modelName ?? "model";
            this.storage = storage;
            this.onLoadRequested = onLoadRequested;
            openStartMs = capi.ElapsedMilliseconds;
            SetupDialog();
            RebuildPreviewTexture();
        }

        private void RebuildPreviewTexture()
        {
            previewTexture?.Dispose();
            previewTexture = null;
            if (storage == null || storage.GetBlockCount() == 0) return;
            previewTexture = ModelPreview.CreatePreviewTexture3D(
                capi, storage, PV_SIZE - 10, previewYaw, previewPitch);
        }

        private void SetupDialog()
        {
            // Reserve room for a Load button row when the caller provided one.
            int loadRowH = onLoadRequested != null ? LOAD_BTN_H + 12 : 0;
            int dlgH = HEADER_H + PV_SIZE + FOOTER_H + loadRowH + PAD * 2;

            var dialogBounds = ElementStdBounds.AutosizedMainDialog
                .WithAlignment(EnumDialogArea.CenterMiddle);
            bgBounds = ElementBounds.Fixed(0, 0, DLG_W, dlgH);

            // Title bar must fit in the dialog width — DLG_W=380 minus the
            // close-button column gives room for ~28 chars including the "..."
            // suffix. The previous 36-char limit overflowed for typical
            // timestamped filenames in Russian (titles got clipped by the X).
            string shortName = modelName;
            const int MAX_TITLE_CHARS = 26;
            if (shortName.Length > MAX_TITLE_CHARS)
                shortName = shortName.Substring(0, MAX_TITLE_CHARS) + "…";

            previewBoxBounds = ElementBounds.Fixed(
                (DLG_W - PV_SIZE) / 2, HEADER_H + PAD, PV_SIZE, PV_SIZE);

            string title = $"{Lang.T("Preview")} — {shortName}";
            var compo = capi.Gui.CreateCompo("autochisel_preview", dialogBounds)
                .AddVoxelChrome(capi, bgBounds, title, true, openStartMs)
                .AddVoxelCloseButton(capi, bgBounds, () => TryClose());

            // Voxel stage with grid and inset frame for the 3D viewport.
            compo.AddStaticCustomDraw(previewBoxBounds, (ctx, s, b) =>
            {
                VoxelTheme.DrawStage(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight);
                VoxelTheme.DrawInset(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight);
            });

            // Centred horizontally under the preview. AddStaticText has no
            // orientation arg, so build a GuiElementStaticText explicitly with
            // EnumTextOrientation.Center — bounds span the dialog width, text
            // hugs the geometric centre.
            compo.AddInteractiveElement(new GuiElementStaticText(capi,
                Lang.T("Drag inside the preview to rotate."),
                EnumTextOrientation.Center,
                ElementBounds.Fixed(0, HEADER_H + PAD + PV_SIZE + 4, DLG_W, 18),
                UiFonts.Apply(CairoFont.WhiteDetailText().WithColor(new double[] { 0.698, 0.784, 0.753, 0.9 }))));

            // Load shortcut, centred under the hint — same pattern as
            // MaterialAssignmentDialog uses for coloured models.
            if (onLoadRequested != null)
            {
                int loadBtnX = (DLG_W - LOAD_BTN_W) / 2;
                int loadBtnY = HEADER_H + PAD + PV_SIZE + FOOTER_H + 4;
                compo.AddVoxelButton(capi, Lang.T("Load"),
                    () =>
                    {
                        VoxelFxOverlay.PlayCarve(capi, previewBoxBounds);
                        onLoadRequested.Invoke();
                        return true;
                    },
                    ElementBounds.Fixed(loadBtnX, loadBtnY, LOAD_BTN_W, LOAD_BTN_H),
                    "btnLoadFromPreview", VoxelButtonStyle.Primary, 13f);
            }

            SingleComposer = compo.Compose();
        }

        public override void OnRenderGUI(float deltaTime)
        {
            if (GpuModelPreview.NeedsCpuFallback(previewTexture))
                RebuildPreviewTexture();
            VoxelTheme.AnimateComposer(capi, SingleComposer, openStartMs, VoxelTheme.ChromeDurationMs);
            base.OnRenderGUI(deltaTime);
            if (previewTexture != null && previewTexture.TextureId != 0 && previewBoxBounds != null)
            {
                double inset = GuiElement.scaled(5);
                double x = previewBoxBounds.absX + inset;
                double y = previewBoxBounds.absY + inset;
                double w = previewBoxBounds.OuterWidth - inset * 2;
                double h = previewBoxBounds.OuterHeight - inset * 2;
                // Ghost pulse from the mock-up: 0.6 + 0.1 * sin(t * 0.004), kept readable.
                float pulse = (float)(0.84 + 0.10 * Math.Sin(capi.ElapsedMilliseconds * 0.004));
                capi.Render.Render2DTexturePremultipliedAlpha(
                    previewTexture.TextureId, (float)x, (float)y, (float)w, (float)h, 50f,
                    new Vec4f(1f, 1f, 1f, pulse));
            }
            VoxelTheme.DrawLogo(capi, bgBounds);
            VoxelTheme.DrawRevealMask(capi, bgBounds, openStartMs);
        }

        private void UpdatePreviewView()
        {
            if (previewTexture is GpuPreviewTexture gpu && !gpu.Disposed && !gpu.RenderFailed)
            {
                gpu.SetView(previewYaw, previewPitch);
                return;
            }
            RebuildPreviewTexture();
        }

        public override bool TryClose()
        {
            if (!closingPlayed)
            {
                closingPlayed = true;
                VoxelFxOverlay.PlayScatter(capi, bgBounds);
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
            base.OnGuiClosed();
            ReleaseStorage();
        }

        internal void ReleaseStorage()
        {
            previewTexture?.Dispose();
            previewTexture = null;
            storage = null;
        }

        public override void OnMouseDown(MouseEvent args)
        {
            if (SharedUi.Contains(previewBoxBounds, args.X, args.Y))
            {
                dragging = true;
                dragStartX = args.X; dragStartY = args.Y;
                dragStartYaw = previewYaw; dragStartPitch = previewPitch;
                args.Handled = true;
                return;
            }
            base.OnMouseDown(args);
        }

        public override void OnMouseMove(MouseEvent args)
        {
            if (dragging)
            {
                SharedUi.ApplyPreviewDrag(ref previewYaw, ref previewPitch,
                    dragStartYaw, dragStartPitch,
                    args.X - dragStartX, args.Y - dragStartY);

                long now = capi.ElapsedMilliseconds;
                if (SharedUi.ShouldRebuildPreviewDrag(now, lastDragRebuildMs))
                {
                    lastDragRebuildMs = now;
                    UpdatePreviewView();
                }
                args.Handled = true;
                return;
            }
            base.OnMouseMove(args);
        }

        public override void OnMouseUp(MouseEvent args)
        {
            if (dragging)
            {
                dragging = false;
                UpdatePreviewView();
                args.Handled = true;
                return;
            }
            base.OnMouseUp(args);
        }

        public override void Dispose()
        {
            ReleaseStorage();
            base.Dispose();
        }
    }
}
