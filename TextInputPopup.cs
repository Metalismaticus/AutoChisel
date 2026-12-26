using System;
using System.Collections.Generic;
using System.Reflection;
using Cairo;
using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    /// <summary>
    /// Shared multiline text input. Keeps the game's editing state (selection,
    /// clipboard shortcuts and keyboard handling) while adding a wrapped,
    /// vertically scrollable viewport and caret.
    /// </summary>
    public sealed class MultilineTextInput : GuiElementTextInput
    {
        private readonly ICoreClientAPI capi;
        private readonly Action<string> onChanged;
        private LoadedTexture viewTexture;
        private LoadedTexture caretTextureOut;
        private bool viewDirty = true;
        private int viewW, viewH, caretTexH;
        private double scrollPx, hScrollPx, caretBlinkMs;
        private bool caretVisible = true;
        private static readonly FieldInfo selectedTextStartField = typeof(GuiElementEditableTextBase)
            .GetField("selectedTextStart", BindingFlags.Instance | BindingFlags.NonPublic);

        public double ScrollOffset => scrollPx;

        public MultilineTextInput(ICoreClientAPI capi, ElementBounds bounds,
            Action<string> onChanged, CairoFont font) : base(capi, bounds, _ => { }, font)
        {
            this.capi = capi;
            this.onChanged = onChanged;
            viewTexture = new LoadedTexture(capi);
            var flag = typeof(GuiElementEditableTextBase).GetField("multilineMode",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            flag?.SetValue(this, true);
            OnTextChanged = text =>
            {
                viewDirty = true;
                onChanged?.Invoke(text);
            };
            OnCaretPositionChanged = (_, __) => { viewDirty = true; FollowCaret(); };
            OnKeyPressed = ResetBlink;
        }

        private void ResetBlink()
        {
            caretBlinkMs = capi.ElapsedMilliseconds;
            caretVisible = true;
        }

        private double LineHeight()
        {
            try
            {
                double h = Font.GetFontExtents().Height;
                return h > 0.5 ? h : 16;
            }
            catch { return 16; }
        }

        private double TextPadX => Bounds.absPaddingX + 3;
        private double TextPadY => Bounds.absPaddingY + 3;
        private double ViewportW => Math.Max(1, Bounds.InnerWidth - 6);
        private double ViewportH => Math.Max(1, Bounds.InnerHeight - 6);

        private double MaxScroll()
        {
            double content = Math.Max(1, GetLines().Count) * LineHeight();
            return Math.Max(0, content - ViewportH);
        }

        private void ScrollBy(double delta)
        {
            double next = Math.Clamp(scrollPx + delta, 0, MaxScroll());
            if (Math.Abs(next - scrollPx) < 0.01) return;
            scrollPx = next;
            viewDirty = true;
        }

        private void FollowCaret()
        {
            var ls = GetLines();
            int lineCount = Math.Max(1, ls.Count);
            int line = Math.Clamp(CaretPosLine, 0, lineCount - 1);
            double lh = LineHeight();
            double viewH = ViewportH;
            double max = Math.Max(0, lineCount * lh - viewH);
            double next = scrollPx;
            double top = line * lh;
            if (top < next) next = top;
            else if (top + lh > next + viewH) next = top + lh - viewH;
            next = Math.Clamp(next, 0, max);
            if (Math.Abs(next - scrollPx) > 0.01)
            {
                scrollPx = next;
                viewDirty = true;
            }

            double caretX = 0;
            try
            {
                string text = (ls[line] ?? "").Replace("\r", "").Replace("\n", "");
                int pos = Math.Clamp(CaretPosInLine, 0, text.Length);
                caretX = Font.GetTextExtents(text.Substring(0, pos)).XAdvance;
            }
            catch { }
            double viewW = ViewportW;
            double nextH = hScrollPx;
            if (caretX < nextH) nextH = Math.Max(0, caretX - 2);
            else if (caretX + 2 > nextH + viewW) nextH = caretX + 2 - viewW;
            if (Math.Abs(nextH - hScrollPx) > 0.01)
            {
                hScrollPx = nextH;
                viewDirty = true;
            }
            ResetBlink();
        }

        private void EnsureView()
        {
            int iw = Math.Max(1, (int)Math.Ceiling(Bounds.OuterWidth));
            int ih = Math.Max(1, (int)Math.Ceiling(Bounds.OuterHeight));
            if (!viewDirty && viewTexture.TextureId != 0 && viewW == iw && viewH == ih) return;

            using var surface = new ImageSurface(Format.ARGB32, iw, ih);
            using (var ctx = new Context(surface))
            {
                Font.SetupContext(ctx);
                double lh = Math.Max(1, ctx.FontExtents.Height);
                var lines = GetLines();
                int count = Math.Max(1, lines.Count);
                var arr = new TextLine[count];
                double boxW = Math.Max(1, Bounds.InnerWidth - 2 * Bounds.absPaddingX);
                for (int i = 0; i < count; i++)
                {
                    string line = i < lines.Count ? (lines[i] ?? "") : "";
                    arr[i] = new TextLine
                    {
                        Text = line.Replace("\r\n", "").Replace("\n", "").Replace("\r", ""),
                        Bounds = new LineRectangled(0, i * lh, Math.Max(1, Bounds.InnerWidth), lh)
                    };
                }
                double padX = TextPadX;
                double padY = TextPadY;
                double viewWidth = ViewportW;
                double viewHeight = ViewportH;
                ctx.Save();
                ctx.Rectangle(padX, padY, viewWidth, viewHeight);
                ctx.Clip();
                DrawSelection(ctx, lines, lh, padX - hScrollPx, padY - scrollPx);
                textUtil.DrawMultilineTextAt(ctx, Font, arr, padX - hScrollPx, padY - scrollPx, boxW);
                ctx.Restore();

                double contentH = count * lh;
                if (contentH > viewHeight + 0.5)
                {
                    double trackTop = padY + 1;
                    double trackH = Math.Max(10, viewHeight - 2);
                    double thumbH = Math.Max(12, trackH * viewHeight / contentH);
                    double max = Math.Max(1, contentH - viewHeight);
                    double thumbY = trackTop + (trackH - thumbH) * Math.Clamp(scrollPx / max, 0, 1);
                    SharedUi.DrawCairoThinScrollbar(ctx, padX + viewWidth - 2, trackTop, trackH, thumbY, thumbH);
                }
            }
            surface.Flush();
            generateTexture(surface, ref viewTexture, true);
            viewW = iw; viewH = ih;
            viewDirty = false;
        }

        private void DrawSelection(Context ctx, List<string> lines, double lh,
            double textX, double textY)
        {
            if (selectedTextStartField == null) return;
            if (!(selectedTextStartField.GetValue(this) is int selectedStart)) return;
            int caret = CaretPosWithoutLineBreaks;
            int selStart = Math.Min(selectedStart, caret);
            int selEnd = Math.Max(selectedStart, caret);
            if (selStart == selEnd) return;

            int lineStart = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                string raw = lines[i] ?? "";
                string shown = raw.Replace("\r", "").Replace("\n", "");
                int lineEnd = lineStart + raw.Length;
                int from = Math.Max(selStart, lineStart);
                int to = Math.Min(selEnd, lineEnd);
                if (to > from)
                {
                    int localFrom = Math.Clamp(from - lineStart, 0, shown.Length);
                    int localTo = Math.Clamp(to - lineStart, 0, shown.Length);
                    double x1 = localFrom > 0
                        ? Font.GetTextExtents(shown.Substring(0, localFrom)).XAdvance : 0;
                    double x2 = localTo > 0
                        ? Font.GetTextExtents(shown.Substring(0, localTo)).XAdvance : 0;
                    // Same selection color as GuiElementEditableTextBase.
                    ctx.SetSourceRGBA(0.0, 0.75, 1.0, 0.5);
                    ctx.Rectangle(textX + x1, textY + i * lh, Math.Max(2, x2 - x1), lh);
                    ctx.Fill();
                }
                lineStart = lineEnd;
            }
        }

        private void EnsureCaretTexture(double lh)
        {
            int h = Math.Max(1, (int)Math.Ceiling(lh));
            if (caretTextureOut == null) caretTextureOut = new LoadedTexture(capi);
            if (caretTexH == h && caretTextureOut.TextureId != 0) return;
            using var surface = new ImageSurface(Format.ARGB32, 2, h);
            using (var ctx = new Context(surface))
            {
                ctx.SetSourceRGBA(0.95, 1.0, 1.0, 1.0);
                ctx.Rectangle(0, 0, 2, h);
                ctx.Fill();
            }
            surface.Flush();
            generateTexture(surface, ref caretTextureOut, true);
            caretTexH = h;
        }

        private double CaretX()
        {
            var ls = GetLines();
            if (ls.Count == 0) return 0;
            int line = Math.Clamp(CaretPosLine, 0, ls.Count - 1);
            string text = (ls[line] ?? "").Replace("\r", "").Replace("\n", "");
            int pos = Math.Clamp(CaretPosInLine, 0, text.Length);
            try { return Font.GetTextExtents(text.Substring(0, pos)).XAdvance; }
            catch { return 0; }
        }

        public override void RenderInteractiveElements(float deltaTime)
        {
            if (Bounds.OuterWidth <= 1 || Bounds.OuterHeight <= 1) return;
            if (HasFocus && highlightTexture != null && highlightTexture.TextureId != 0)
            {
                api.Render.GlToggleBlend(true);
                api.Render.Render2DTexture(highlightTexture.TextureId, highlightBounds);
            }
            EnsureView();
            double viewLeft = Bounds.renderX + TextPadX;
            double viewTop = Bounds.renderY + TextPadY;
            double viewWidth = ViewportW;
            double viewHeight = ViewportH;
            int sx = (int)Math.Floor(viewLeft);
            int sy = (int)Math.Floor((double)api.Render.FrameHeight - viewTop - viewHeight);
            int sw = Math.Max(1, (int)Math.Ceiling(viewWidth));
            int sh = Math.Max(1, (int)Math.Ceiling(viewHeight));
            api.Render.GlScissor(sx, sy, sw, sh);
            api.Render.GlScissorFlag(true);
            if (viewTexture.TextureId != 0)
                api.Render.Render2DTexturePremultipliedAlpha(viewTexture.TextureId,
                    Bounds.renderX, Bounds.renderY, viewW, viewH);
            if (HasFocus)
            {
                long now = api.ElapsedMilliseconds;
                if (now - caretBlinkMs > 900)
                {
                    caretBlinkMs = now;
                    caretVisible = !caretVisible;
                }
                double lh = LineHeight();
                EnsureCaretTexture(lh);
                double cx = CaretX();
                int line = Math.Clamp(CaretPosLine, 0, Math.Max(0, GetLines().Count - 1));
                double caretScreenX = viewLeft + cx - hScrollPx;
                double caretScreenY = viewTop + line * lh - scrollPx;
                if (caretVisible && caretScreenY + lh > viewTop &&
                    caretScreenY < viewTop + viewHeight &&
                    caretScreenX + 2 > viewLeft && caretScreenX < viewLeft + viewWidth)
                {
                    api.Render.Render2DTexturePremultipliedAlpha(caretTextureOut.TextureId,
                        caretScreenX, caretScreenY, 2.0, MthMin(lh, viewHeight));
                }
            }
            api.Render.GlScissorFlag(false);
        }

        private static double MthMin(double a, double b) => a < b ? a : b;

        public override void OnKeyDown(ICoreClientAPI api, KeyEvent args)
        {
            ResetBlink();
            base.OnKeyDown(api, args);
        }

        public override void OnKeyPress(ICoreClientAPI api, KeyEvent args)
        {
            ResetBlink();
            base.OnKeyPress(api, args);
        }

        public override void OnMouseWheel(ICoreClientAPI api, MouseWheelEventArgs args)
        {
            if (args == null || args.delta == 0) return;
            double max = MaxScroll();
            if (max <= 0) return;
            double step = -Math.Sign(args.delta) * Math.Max(1, LineHeight());
            ScrollBy(step);
            args.SetHandled(true);
        }

        public override void OnMouseDownOnElement(ICoreClientAPI api, MouseEvent args)
        {
            int shift = (int)Math.Round(scrollPx - TextPadY);
            int hshift = (int)Math.Round(hScrollPx - TextPadX);
            if (shift != 0) args.Y += shift;
            if (hshift != 0) args.X += hshift;
            try { base.OnMouseDownOnElement(api, args); }
            finally
            {
                if (shift != 0) args.Y -= shift;
                if (hshift != 0) args.X -= hshift;
            }
            ResetBlink();
        }

        public override void OnMouseMove(ICoreClientAPI api, MouseEvent args)
        {
            int shift = (int)Math.Round(scrollPx - TextPadY);
            int hshift = (int)Math.Round(hScrollPx - TextPadX);
            if (shift != 0) args.Y += shift;
            if (hshift != 0) args.X += hshift;
            try { base.OnMouseMove(api, args); }
            finally
            {
                if (shift != 0) args.Y -= shift;
                if (hshift != 0) args.X -= hshift;
            }
        }

        public override void OnMouseUp(ICoreClientAPI api, MouseEvent args)
        {
            base.OnMouseUp(api, args);
            ResetBlink();
        }

        public override void OnFocusGained()
        {
            base.OnFocusGained();
            FollowCaret();
        }

        public override void OnFocusLost()
        {
            base.OnFocusLost();
            viewDirty = true;
        }

        public override void Dispose()
        {
            try
            {
                try { viewTexture?.Dispose(); } catch { }
                try { caretTextureOut?.Dispose(); } catch { }
            }
            finally { base.Dispose(); }
        }
    }

    /// <summary>
    /// Simple modal text-input popup. Used to edit long string parameters
    /// (like QR generator's URL text) where inline TextInput inside a scroll
    /// container can't receive keyboard focus in VS's GUI system.
    /// Self-contained dialog — its TextInput is composer-level and works reliably.
    /// </summary>
    public class TextInputPopup : ModalPopupDialog
    {
        private const int DLG_W = 520;
        private const int DLG_H = 170;
        private const int DLG_H_MULTILINE = 360;

        private readonly string title;
        private readonly string initial;
        private readonly bool multiline;
        private ElementBounds bgBounds;
        private long openStartMs;
        private bool closingPlayed;
        public Action<string> OnSave;

        public override string ToggleKeyCombinationCode => null;

        public TextInputPopup(ICoreClientAPI capi, string title, string initial,
            bool maskInput = false, bool multiline = false) : base(capi)
        {
            this.title = title ?? "";
            this.initial = initial ?? "";
            this.multiline = multiline;
            openStartMs = capi.ElapsedMilliseconds;
            SetupDialog();
            var input = SingleComposer?.GetTextInput("input");
            if (maskInput && input != null)
            {
                input.HideCharacters();
                input.SetValue(initial);
            }
            if (input != null && SingleComposer != null)
                SingleComposer.FocusElement(input.TabIndex);
        }

        private void SetupDialog()
        {
            int dlgH = multiline ? DLG_H_MULTILINE : DLG_H;
            var dialogBounds = ElementStdBounds.AutosizedMainDialog
                .WithAlignment(EnumDialogArea.CenterMiddle);
            bgBounds = ElementBounds.Fixed(0, 0, DLG_W, dlgH);

            int inputH = multiline ? dlgH - 110 : 32;
            var textBounds  = ElementBounds.Fixed(15, 45,  DLG_W - 30, inputH);
            int btnY = multiline ? dlgH - 47 : 105;
            var saveBounds  = ElementBounds.Fixed(DLG_W - 220, btnY, 100, 32);
            var cancelBnds  = ElementBounds.Fixed(DLG_W - 115, btnY, 100, 32);

            var compo = capi.Gui.CreateCompo(
                    "autochisel_textinput_" + Guid.NewGuid().ToString("N"),
                    dialogBounds)
                .AddVoxelChrome(capi, bgBounds, title, true, openStartMs)
                .AddVoxelCloseButton(capi, bgBounds, () => TryClose());
            compo.AddStaticCustomDraw(ElementBounds.Fixed(11, 41, DLG_W - 22, inputH + 8),
                (ctx, s, b) => VoxelTheme.DrawInset(ctx, b.drawX, b.drawY, b.InnerWidth, b.InnerHeight));
            if (multiline)
                compo.AddInteractiveElement(new MultilineTextInput(capi, textBounds, _ => { },
                    UiFonts.Apply(CairoFont.TextInput())), "input");
            else
                compo.AddTextInput(textBounds, _ => { }, UiFonts.Apply(CairoFont.TextInput()), "input");
            SingleComposer = compo
                .AddVoxelButton(capi, Lang.T("OK"), OnSaveClicked, saveBounds, "btnSave", VoxelButtonStyle.Primary, 13f)
                .AddVoxelButton(capi, Lang.T("Cancel"), OnCancelClicked, cancelBnds, "btnCancel", VoxelButtonStyle.Normal, 13f)
                .Compose();

            var input = SingleComposer.GetTextInput("input");
            input?.SetValue(initial);
        }

        private bool IsCtrlDown(KeyEvent args)
        {
            if (args != null && args.CtrlPressed) return true;
            try
            {
                return capi.Input.KeyboardKeyState[(int)GlKeys.ControlLeft]
                    || capi.Input.KeyboardKeyState[(int)GlKeys.ControlRight];
            }
            catch { return false; }
        }

        public override void OnKeyDown(KeyEvent args)
        {
            if (args != null)
            {
                if (args.KeyCode == (int)GlKeys.Escape)
                {
                    OnCancelClicked();
                    args.Handled = true;
                    return;
                }
                if (multiline && IsCtrlDown(args) &&
                    (args.KeyCode == (int)GlKeys.Enter || args.KeyCode == (int)GlKeys.KeypadEnter))
                {
                    OnSaveClicked();
                    args.Handled = true;
                    return;
                }
            }
            base.OnKeyDown(args);
        }

        public override bool OnEscapePressed()
        {
            if (IsOpened())
            {
                TryClose();
                return true;
            }
            return false;
        }

        private bool OnSaveClicked()
        {
            var input = SingleComposer?.GetTextInput("input");
            string value = input?.GetText() ?? "";
            OnSave?.Invoke(value);
            TryClose();
            return true;
        }

        private bool OnCancelClicked()
        {
            TryClose();
            return true;
        }

        public override void OnRenderGUI(float deltaTime)
        {
            VoxelTheme.AnimateComposer(capi, SingleComposer, openStartMs, VoxelTheme.ChromeDurationMs);
            base.OnRenderGUI(deltaTime);
            VoxelTheme.DrawLogo(capi, bgBounds);
            VoxelTheme.DrawRevealMask(capi, bgBounds, openStartMs);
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

        public override bool CaptureAllInputs() => true;

        protected override void OnOutsideClick() => OnCancelClicked();
    }
}
