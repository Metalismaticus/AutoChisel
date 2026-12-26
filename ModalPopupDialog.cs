using Vintagestory.API.Client;

namespace AutomaticChiselling
{
    /// <summary>
    /// Shared modal popup behavior. A popup opened from a browser click must stay
    /// above the browser and keep input when the browser is re-focused after that
    /// click; an outside click cancels without reaching the browser.
    /// </summary>
    public abstract class ModalPopupDialog : GuiDialog
    {
        private bool swallowMouseUp;

        protected ModalPopupDialog(ICoreClientAPI capi) : base(capi) { }

        // Above default dialogs/browser (0.1) and below vanilla escape/tooltip layers.
        public override double DrawOrder => 0.3;
        public override double InputOrder => 0.3;

        public override bool ShouldReceiveKeyboardEvents() => IsOpened();
        public override bool ShouldReceiveMouseEvents() => IsOpened() || swallowMouseUp;

        public override void OnMouseDown(MouseEvent args)
        {
            if (args == null) return;
            if (!IsOpened())
            {
                swallowMouseUp = false;
                return;
            }
            base.OnMouseDown(args);
            if (args.Handled) return;
            swallowMouseUp = true;
            args.Handled = true;
            OnOutsideClick();
        }

        public override void OnMouseUp(MouseEvent args)
        {
            if (args == null) return;
            if (!IsOpened())
            {
                if (swallowMouseUp)
                {
                    swallowMouseUp = false;
                    args.Handled = true;
                }
                return;
            }
            base.OnMouseUp(args);
        }

        public override void OnMouseMove(MouseEvent args)
        {
            if (IsOpened()) base.OnMouseMove(args);
        }

        public override void OnKeyDown(KeyEvent args)
        {
            if (args == null) return;
            base.OnKeyDown(args);
            if (IsOpened()) args.Handled = true;
        }

        public override void OnKeyPress(KeyEvent args)
        {
            if (args == null || !IsOpened()) return;
            base.OnKeyPress(args);
            args.Handled = true;
        }

        public override void OnKeyUp(KeyEvent args)
        {
            if (args == null || !IsOpened()) return;
            base.OnKeyUp(args);
            args.Handled = true;
        }

        public override void OnGuiOpened()
        {
            swallowMouseUp = false;
            base.OnGuiOpened();
        }

        protected abstract void OnOutsideClick();
    }
}
