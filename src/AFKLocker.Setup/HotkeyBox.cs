using System;
using System.Drawing;
using System.Windows.Forms;
using AFKLocker.Core;

namespace AFKLocker.Setup
{
    /// <summary>
    /// A box that shows the chosen key combination, and captures a new one while
    /// it has focus.
    ///
    /// It reads keys only while this control is focused, in this window, in this
    /// process. There is no hook and nothing global: the moment focus leaves, it
    /// sees nothing at all. That distinction matters more than usual here,
    /// because the feature being configured is a hotkey - and a hotkey feature
    /// implemented with a keyboard hook is a keylogger with a nice name.
    ///
    /// The captured key is never stored as text or logged anywhere; it becomes a
    /// virtual-key code and modifier flags, which is exactly what Windows needs
    /// to reserve it.
    /// </summary>
    internal sealed class HotkeyBox : TextBox
    {
        private HotkeyBinding _binding = HotkeyBinding.Empty;

        public HotkeyBox()
        {
            ReadOnly = true;
            Cursor = Cursors.Hand;
            TextAlign = HorizontalAlignment.Center;
            BackColor = SystemColors.Window;
            Text = "Click here, then press a key";
        }

        /// <summary>Raised when the user picks something different.</summary>
        public event EventHandler BindingChanged;

        public HotkeyBinding Binding
        {
            get { return _binding; }
            set
            {
                _binding = value ?? HotkeyBinding.Empty;
                Redraw();
            }
        }

        /// <summary>Sets the binding without raising the change event.</summary>
        public void SetBindingQuietly(HotkeyBinding binding)
        {
            _binding = binding ?? HotkeyBinding.Empty;
            Redraw();
        }

        private void Redraw()
        {
            if (_binding.IsEmpty)
            {
                Text = Focused ? "Press a key or combination..." : "Click here, then press a key";
                ForeColor = Color.FromArgb(120, 120, 120);
                return;
            }

            Text = _binding.Describe();
            ForeColor = _binding.IsUsable ? SystemColors.WindowText : Color.FromArgb(160, 60, 30);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            Redraw();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            Redraw();
        }

        /// <summary>
        /// Claims the keys the dialog would otherwise eat, so that Ctrl+Left can
        /// be bound and Escape leaves the box rather than closing the window.
        /// Tab and Shift+Tab stay with the dialog: someone moving through Setup
        /// with the keyboard has to be able to get past this box.
        /// </summary>
        protected override bool IsInputKey(Keys keyData)
        {
            return (keyData & ~Keys.Shift) != Keys.Tab;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (!Focused) return base.ProcessCmdKey(ref msg, keyData);

            // Alt and F10 arrive here rather than through KeyDown, because
            // Windows treats them as menu keys. Binding Alt+something is
            // perfectly reasonable, so they are handled rather than passed on.
            const int WM_SYSKEYDOWN = 0x0104;
            if (msg.Msg == WM_SYSKEYDOWN && keyData != CloseWindow)
            {
                CaptureCombination(keyData);
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>Alt+F4 is never captured: it belongs to the window.</summary>
        private const Keys CloseWindow = Keys.Alt | Keys.F4;

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyData == CloseWindow) return;

            e.Handled = true;
            e.SuppressKeyPress = true;

            if (!e.Control && !e.Alt && e.KeyCode == Keys.Escape)
            {
                if (Parent != null) Parent.SelectNextControl(this, true, true, true, true);
                return;
            }

            if (!e.Control && !e.Alt && (e.KeyCode == Keys.Back || e.KeyCode == Keys.Delete))
            {
                Choose(HotkeyBinding.Empty);
                return;
            }

            CaptureCombination(e.KeyData);
        }

        /// <summary>
        /// Named for the combination, not just "Capture": Control.Capture is a
        /// mouse-capture property, and hiding it would have compiled with a
        /// warning this project turns into an error for exactly this reason.
        /// </summary>
        private void CaptureCombination(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;

            // On the way to a combination, not a choice yet.
            if (key == Keys.ControlKey || key == Keys.ShiftKey || key == Keys.Menu
                || key == Keys.LWin || key == Keys.RWin)
                return;

            HotkeyModifiers modifiers = HotkeyModifiers.None;
            if ((keyData & Keys.Control) != 0) modifiers |= HotkeyModifiers.Control;
            if ((keyData & Keys.Alt) != 0) modifiers |= HotkeyModifiers.Alt;
            if ((keyData & Keys.Shift) != 0) modifiers |= HotkeyModifiers.Shift;

            // Whether it makes a sensible hotkey is HotkeyBinding's call, and the
            // form says why when it does not.
            Choose(new HotkeyBinding(modifiers, (uint)key));
        }

        private void Choose(HotkeyBinding candidate)
        {
            if (candidate.Equals(_binding)) return;

            _binding = candidate;
            Redraw();

            EventHandler handler = BindingChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }
    }
}
