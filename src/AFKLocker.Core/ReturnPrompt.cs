using System;
using System.Windows.Forms;

namespace AFKLocker.Core
{
    /// <summary>
    /// The explicit return. It can only be reached from a signed-in desktop, so
    /// pressing it always follows Windows authentication. It does not ask
    /// whether that person is at the PC or signed in remotely.
    /// </summary>
    public interface IReturnPrompt : IDisposable
    {
        /// <param name="message">What is still in effect.</param>
        /// <param name="canDismiss">False: closing only minimizes, so the way back is never lost.</param>
        void Show(string message, bool canDismiss);

        /// <summary>The user pressed "I'm back".</summary>
        event EventHandler Confirmed;

        /// <summary>The user closed a dismissable prompt.</summary>
        event EventHandler Dismissed;

        /// <summary>Once a second from the first <see cref="Show"/> until disposal.</summary>
        event EventHandler Tick;

        IntPtr Handle { get; }
    }

    public sealed class ReturnPromptWindow : IReturnPrompt
    {
        private Form _form;
        private Label _text;
        private Timer _tick;
        private bool _canDismiss;
        private bool _closingOnPurpose;

        /// <summary>
        /// Test seam: build the form (handle included) but never make it visible,
        /// so a test run cannot put a window on anyone's screen.
        /// </summary>
        internal bool KeepHidden { get; set; }

        /// <summary>Test seam: the form once <see cref="Show"/> has built it.</summary>
        internal Form FormForTest
        {
            get { return _form; }
        }

        internal bool CanDismissForTest
        {
            get { return _canDismiss; }
        }

        /// <summary>Test seam: what pressing "I'm back" does.</summary>
        internal void RaiseBackClickedForTest()
        {
            Raise(Confirmed);
        }

        /// <summary>Test seam: the closing logic for a given reason. True when the close is cancelled.</summary>
        internal bool HandleClosingForTest(CloseReason reason)
        {
            return ShouldCancelClose(reason);
        }

        public event EventHandler Confirmed;
        public event EventHandler Dismissed;
        public event EventHandler Tick;

        public IntPtr Handle
        {
            get { return _form == null ? IntPtr.Zero : _form.Handle; }
        }

        public void Show(string message, bool canDismiss)
        {
            _canDismiss = canDismiss;
            if (_form != null && _form.IsDisposed) Dispose(); // something closed it: the way back returns
            if (_form == null) Build();
            _text.Text = message;
            if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
            if (KeepHidden)
            {
                // Creating the handle builds the child controls without showing anything.
                IntPtr unused = _form.Handle;
                return;
            }
            _form.Show();
            _form.Activate();
        }

        private void Build()
        {
            _closingOnPurpose = false;
            _form = new Form
            {
                Text = "AFKLocker",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                StartPosition = FormStartPosition.CenterScreen,
                ShowInTaskbar = true,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(16)
            };

            var layout = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink
            };
            // Core has no System.Drawing reference, so the messages carry their own line breaks.
            _text = new Label { AutoSize = true, Margin = new Padding(0, 0, 0, 12) };
            var back = new Button { Text = "I'm back", AutoSize = true, Padding = new Padding(12, 2, 12, 2) };
            back.Click += delegate { Raise(Confirmed); };
            layout.Controls.Add(_text);
            layout.Controls.Add(back);
            _form.Controls.Add(layout);
            _form.AcceptButton = back;

            _form.FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (ShouldCancelClose(e.CloseReason)) e.Cancel = true;
            };

            _tick = new Timer { Interval = 1000 };
            _tick.Tick += delegate { Raise(Tick); };
            _tick.Start();
        }

        /// <summary>The closing rules. True when the close must be cancelled.</summary>
        private bool ShouldCancelClose(CloseReason reason)
        {
            if (_closingOnPurpose) return false;
            if (_canDismiss)
            {
                // Any close (the X, Task Manager, sign-out) ends the wait.
                Raise(Dismissed);
                return false;
            }
            // The way back is never lost to the X or to another program asking the
            // window to close. Only Windows or this program ending takes it.
            if (reason == CloseReason.WindowsShutDown || reason == CloseReason.ApplicationExitCall) return false;
            _form.WindowState = FormWindowState.Minimized;
            return true;
        }

        private void Raise(EventHandler handler)
        {
            if (handler != null) handler(this, EventArgs.Empty);
        }

        public void Dispose()
        {
            if (_form == null) return;
            if (_tick != null) _tick.Dispose();
            _closingOnPurpose = true;
            try
            {
                _form.Close();
                _form.Dispose();
            }
            catch (Exception)
            {
            }
            _form = null;
        }
    }
}
