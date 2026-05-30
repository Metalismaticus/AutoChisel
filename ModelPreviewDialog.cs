using System;
using Cairo;
using Vintagestory.API.Client;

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
        private readonly VoxelsStorage storage;
        // Optional callback so the preview window can act as a Load shortcut for
        // mono-colour models (the Models-tab row already has a Load button — this
        // mirrors it, same as the Material dialog's centred Load button).
        private readonly Action onLoadRequested;

        private ElementBounds previewBoxBounds;
        private LoadedTexture previewTexture;
        private double previewYaw = 30 * Math.PI / 180.0;
        private double previewPitch = 20 * Math.PI / 180.0;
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
            var bgBounds = ElementBounds.Fixed(0, 0, DLG_W, dlgH);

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

            var compo = capi.Gui.CreateCompo("autochisel_preview", dialogBounds)
                .AddShadedDialogBG(bgBounds, true)
                .AddDialogTitleBar($"{Lang.T("Preview")} — {shortName}", () => TryClose());

            // Black backing + thin frame for the 3D viewport
            compo.AddStaticCustomDraw(previewBoxBounds, (ctx, s, b) =>
            {
                ctx.SetSourceRGBA(0.08, 0.08, 0.1, 0.85);
                ctx.Rectangle(b.drawX, b.drawY, b.InnerWidth, b.InnerHeight);
                ctx.Fill();
                ctx.SetSourceRGBA(0.3, 0.32, 0.35, 0.4);
                ctx.Rectangle(b.drawX, b.drawY, b.InnerWidth, b.InnerHeight);
                ctx.LineWidth = 1; ctx.Stroke();
            });

            // Centred horizontally under the preview. AddStaticText has no
            // orientation arg, so build a GuiElementStaticText explicitly with
            // EnumTextOrientation.Center — bounds span the dialog width, text
            // hugs the geometric centre.
            compo.AddInteractiveElement(new GuiElementStaticText(capi,
                Lang.T("Drag inside the preview to rotate."),
                EnumTextOrientation.Center,
                ElementBounds.Fixed(0, HEADER_H + PAD + PV_SIZE + 4, DLG_W, 18),
                CairoFont.WhiteDetailText().WithColor(new double[] { 0.55, 0.65, 0.8, 0.85 })));

            // Load shortcut, centred under the hint — same pattern as
            // MaterialAssignmentDialog uses for coloured models.
            if (onLoadRequested != null)
            {
                int loadBtnX = (DLG_W - LOAD_BTN_W) / 2;
                int loadBtnY = HEADER_H + PAD + PV_SIZE + FOOTER_H + 4;
                compo.AddSmallButton(Lang.T("Load"),
                    () => { onLoadRequested.Invoke(); return true; },
                    ElementBounds.Fixed(loadBtnX, loadBtnY, LOAD_BTN_W, LOAD_BTN_H),
                    EnumButtonStyle.Normal, "btnLoadFromPreview");
            }

            SingleComposer = compo.Compose();
        }

        public override void OnRenderGUI(float deltaTime)
        {
            base.OnRenderGUI(deltaTime);
            if (previewTexture != null && previewTexture.TextureId != 0 && previewBoxBounds != null)
            {
                double inset = GuiElement.scaled(5);
                double x = previewBoxBounds.absX + inset;
                double y = previewBoxBounds.absY + inset;
                double w = previewBoxBounds.OuterWidth - inset * 2;
                double h = previewBoxBounds.OuterHeight - inset * 2;
                capi.Render.Render2DTexturePremultipliedAlpha(
                    previewTexture.TextureId, (float)x, (float)y, (float)w, (float)h, 50f);
            }
        }

        public override void OnMouseDown(MouseEvent args)
        {
            if (previewBoxBounds != null && IsInside(previewBoxBounds, args.X, args.Y))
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
                double dx = args.X - dragStartX;
                double dy = args.Y - dragStartY;
                previewYaw   = dragStartYaw   + dx * (Math.PI / 300.0);
                previewPitch = dragStartPitch - dy * (Math.PI / 300.0);
                if (previewPitch >  Math.PI / 2 - 0.05) previewPitch =  Math.PI / 2 - 0.05;
                if (previewPitch < -Math.PI / 2 + 0.05) previewPitch = -Math.PI / 2 + 0.05;

                long now = capi.ElapsedMilliseconds;
                if (now - lastDragRebuildMs >= 33)
                {
                    lastDragRebuildMs = now;
                    RebuildPreviewTexture();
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
                RebuildPreviewTexture();
                args.Handled = true;
                return;
            }
            base.OnMouseUp(args);
        }

        public override void Dispose()
        {
            previewTexture?.Dispose();
            base.Dispose();
        }

        private static bool IsInside(ElementBounds b, double x, double y)
        {
            return x >= b.absX && x < b.absX + b.OuterWidth
                && y >= b.absY && y < b.absY + b.OuterHeight;
        }
    }
}
