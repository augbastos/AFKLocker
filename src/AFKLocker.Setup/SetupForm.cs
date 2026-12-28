using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using AFKLocker.Core;
using AFKLocker.Core.Diagnostics;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AFKLocker.Tests")]

namespace AFKLocker.Setup
{
    /// <summary>
    /// Shows whether Windows is configured for closed-lid operation, and how
    /// AFKLocker locks the session. Read-only until the user presses something.
    ///
    /// The two halves are deliberately separate: keeping the machine running
    /// with the lid shut and locking when the lid shuts are different
    /// responsibilities, and conflating them would hide the fact that either
    /// can be set up without the other.
    /// </summary>
    internal sealed class SetupForm : Form
    {
        private const int EdgeMargin = 24;

        /// <summary>
        /// The window is two columns, not one tall strip.
        ///
        /// Everything here is a short, self-contained block, and stacking them
        /// all vertically produced a window taller than the screen: it scrolled,
        /// the buttons at the bottom needed scrolling to reach, and the
        /// right-aligned Close ended up colliding with Diagnostics once the
        /// scrollbar took its width. Reading across two columns costs nothing -
        /// the left side is how you lock, the right side is what happens while
        /// you are away - and the whole thing fits on a 1080p screen with no scrolling.
        /// </summary>
        private const int ColumnWidth = 430;

        private const int ColumnGutter = 40;

        private readonly IPowerConfiguration _power;
        private readonly IPowerInformation _info;
        private readonly IBackupStore _backups;
        private readonly AutoLockManager _autoLock;

        /// <summary>
        /// True in the window that was relaunched as administrator, which exists
        /// only to write power settings. Read once: it cannot change while the
        /// window is open, and the background features are off-limits here
        /// because a helper started from this process would inherit the token.
        /// </summary>
        private readonly bool _elevated;

        private readonly Label _readinessHeader = new Label();
        private readonly Label _planLabel = new Label();
        private readonly Panel _checksPanel = new Panel();
        private readonly Label _separator = new Label();
        private readonly Label _summaryLabel = new Label();
        private readonly CheckBox _batteryCheck = new CheckBox();
        private readonly Label _batteryNote = new Label();

        private readonly Label _lockHeader = new Label();
        private readonly RadioButton _manualRadio = new RadioButton();
        private readonly Label _manualNote = new Label();
        private readonly RadioButton _automaticRadio = new RadioButton();
        private readonly Label _automaticNote = new Label();
        private readonly Label _watcherStatus = new Label();

        private readonly Label _hotkeyHeader = new Label();
        private readonly CheckBox _hotkeyCheck = new CheckBox();
        private readonly HotkeyBox _hotkeyBox = new HotkeyBox();
        private readonly Button _hotkeyClear = new Button();
        private readonly Label _hotkeyNote = new Label();
        private readonly Label _hotkeyStatus = new Label();
        private readonly Label _trayHeader = new Label();
        private readonly CheckBox _trayCheck = new CheckBox();
        private readonly Label _trayNote = new Label();
        private readonly Label _trayStatus = new Label();

        private readonly Label _lightingHeader = new Label();
        private readonly CheckBox _lightingCheck = new CheckBox();
        private readonly Label _lightingNote = new Label();
        private readonly Label _lightingStatus = new Label();

        private readonly Label _afkHeader = new Label();
        private readonly CheckBox _protectedCheck = new CheckBox();
        private readonly Label _protectedNote = new Label();
        private readonly CheckBox _guardCheck = new CheckBox();
        private readonly Label _guardNote = new Label();
        private readonly CheckBox _signalCheck = new CheckBox();
        private readonly Label _signalNote = new Label();

        /// <summary>Detected once per window: the hardware does not change while it is open.</summary>
        private KeyboardLightingDetection _lightingDetection;

        /// <summary>Set by Refresh before layout: the power checks only exist in Automatic mode.</summary>
        private bool _automaticLayout;
        private bool _hasBackup;
        private int _checksHeight;

        /// <summary>Whether the active plan keeps running on battery, as last read.</summary>
        private bool _batteryApplied;
        private readonly Font _summaryFont = new Font("Segoe UI", 10F, FontStyle.Bold);

        /// <summary>What the form last read from disk, so a change can be told from a redraw.</summary>
        private AutoLockSettings _savedSettings = new AutoLockSettings();

        /// <summary>Guards the handlers while the form is writing its own controls.</summary>
        private bool _loading;

        private readonly Button _applyButton = new Button();
        private readonly Button _restoreButton = new Button();
        private readonly Button _diagnosticsButton = new Button();
        private readonly Button _closeButton = new Button();

        private ReadinessReport _report;
        private bool _updatingMode;

        public SetupForm(IPowerConfiguration power, IPowerInformation info, IBackupStore backups,
            AutoLockManager autoLock)
            : this(power, info, backups, autoLock, false, null)
        {
        }

        public SetupForm(IPowerConfiguration power, IPowerInformation info, IBackupStore backups,
            AutoLockManager autoLock, bool preselectBattery, TemporaryPowerMode afk)
        {
            _afk = afk;
            _power = power;
            _info = info;
            _backups = backups;
            _autoLock = autoLock;
            _elevated = autoLock.RequiresStandardUser;

            BuildLayout();
            ReconcileOnOpen();
            Refresh(showErrors: true);
            if (preselectBattery) _batteryCheck.Checked = true;
        }

        private readonly TemporaryPowerMode _afk;

        /// <summary>
        /// An open AFK session holds the lid at "Do nothing" only until it ends.
        /// Read as configuration it would look done, then go back. Values a
        /// session left behind when it was cut short are put back here first.
        /// </summary>
        private bool AfkHoldsTheLid()
        {
            if (_afk == null || !_afk.HasPendingRestore) return false;
            try
            {
                _afk.Recover();
            }
            catch (Exception)
            {
                // Still pending: say so below rather than configure over it.
            }
            return _afk.HasPendingRestore;
        }

        private const string AfkActive = "AFK is active. End it, then open Setup again.";

        /// <summary>
        /// The background helper may be the one running the open AFK session, so
        /// restarting it would end that session without a word, and putting the
        /// power settings back would undo the lid setting it holds. Says so and
        /// puts the controls back instead.
        /// </summary>
        private bool RefusedDuringAfk()
        {
            if (!AfkHoldsTheLid()) return false;
            ShowMessage(AfkActive, MessageBoxIcon.Information);
            Refresh(showErrors: false);
            return true;
        }

        /// <summary>
        /// Puts reality back in line with the saved mode before showing
        /// anything.
        ///
        /// State drifts for ordinary reasons - the watcher was killed in Task
        /// Manager, a cleanup tool removed the startup entry, a crash left a
        /// stale signal. Repairing it here means the window shows a working
        /// machine instead of a puzzle for the user to solve.
        /// </summary>
        private void ReconcileOnOpen()
        {
            try
            {
                // A repair restarts the helper, which would end the session.
                if (AfkHoldsTheLid()) return;

                AutoLockResult result = _autoLock.Reconcile();
                if (!result.Success)
                    ShowMessage(DescribeFailure(
                        "AFKLocker could not get every background feature working again.",
                        result), MessageBoxIcon.Warning);
            }
            catch (Exception)
            {
                // Never stop the window opening over this: the status it shows
                // will report the inconsistency anyway.
            }
        }

        private void BuildLayout()
        {
            Text = "AFKLocker Setup";
            Font = new Font("Segoe UI", 9F);
            BackColor = Color.White;
            ClientSize = new Size((EdgeMargin * 2) + (ColumnWidth * 2) + ColumnGutter, 660);
            MinimumSize = new Size(560, 480);
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScroll = true;

            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch (Exception)
            {
                // Cosmetic only - never stop the window opening over an icon.
            }

            // Notes and panels are sized to a COLUMN, not to the window. Sizing
            // them to the window is what made every block full-width and forced
            // the vertical stack in the first place.
            int width = ColumnWidth;

            var title = new Label
            {
                Text = "AFKLocker",
                Font = new Font("Segoe UI", 16F, FontStyle.Regular),
                ForeColor = Color.FromArgb(23, 23, 23),
                AutoSize = true,
                Location = new Point(EdgeMargin, 20)
            };

            var subtitle = new Label
            {
                Text = "Lock your PC. Close the lid. Keep it running.",
                ForeColor = Color.FromArgb(94, 94, 94),
                AutoSize = true,
                Location = new Point(EdgeMargin + 2, 52)
            };

            StyleSectionHeader(_readinessHeader, "POWER SETTINGS");
            _planLabel.ForeColor = Color.FromArgb(94, 94, 94);
            _planLabel.AutoSize = true;

            // Left-anchored, not stretched to the window: these live in the left
            // column and must not grow across the gutter into the right one.
            _checksPanel.Width = width;
            _checksPanel.Height = 200;
            _checksPanel.Anchor = AnchorStyles.Top | AnchorStyles.Left;

            _separator.BorderStyle = BorderStyle.Fixed3D;
            _separator.Height = 2;
            _separator.Width = width;
            _separator.Anchor = AnchorStyles.Top | AnchorStyles.Left;

            // Capped to the column: without a width limit this label grew straight
            // across the gutter and covered the controls in the other column.
            _summaryLabel.AutoSize = true;
            _summaryLabel.MaximumSize = new Size(width, 0);

            _batteryCheck.Text = "Also keep running on battery";
            _batteryCheck.AutoSize = true;
            _batteryCheck.CheckedChanged += (s, e) => UpdateButtons();

            StyleNote(_batteryNote, width - 20,
                "Off by default. On battery this keeps the machine awake with the lid closed, "
                + "which drains the battery and can overheat in a bag or drawer.");

            StyleSectionHeader(_lockHeader, "LOCK BEHAVIOUR");

            _manualRadio.Text = "Manual";
            _manualRadio.AutoSize = true;
            _manualRadio.Checked = true;
            _manualRadio.CheckedChanged += OnModeChanged;
            StyleNote(_manualNote, width - 20, "Double-click AFKLocker when you step away. "
                                               + "Nothing changes permanently.");

            _automaticRadio.Text = "Automatic";
            _automaticRadio.AutoSize = true;
            _automaticRadio.CheckedChanged += OnModeChanged;
            StyleNote(_automaticNote, width - 20,
                "Locks Windows whenever the lid closes. A small helper runs while you are signed in, "
                + "and the power settings on the right stay applied. Opening the lid never unlocks anything.");

            // AutoSize with a width cap, like the other notes. A fixed height
            // silently clipped the longer status messages mid-sentence.
            _watcherStatus.AutoSize = true;
            _watcherStatus.MaximumSize = new Size(width - 20, 0);
            _watcherStatus.ForeColor = Color.FromArgb(94, 94, 94);

            StyleSectionHeader(_hotkeyHeader, "GLOBAL HOTKEY");

            _hotkeyCheck.Text = "Lock with a keyboard shortcut";
            _hotkeyCheck.AutoSize = true;
            _hotkeyCheck.CheckedChanged += OnHotkeyEnabledChanged;

            _hotkeyBox.Width = 200;
            _hotkeyBox.BindingChanged += OnHotkeyBindingChanged;

            _hotkeyClear.Text = "Clear";
            _hotkeyClear.Size = new Size(70, 24);
            _hotkeyClear.Click += OnHotkeyClearClicked;

            StyleNote(_hotkeyNote, width - 20,
                "Click the box and press a combination. Windows tells AFKLocker only about that "
                + "combination, never anything else you type. A small helper waits for it while this is on.");

            _hotkeyStatus.AutoSize = true;
            _hotkeyStatus.MaximumSize = new Size(width - 20, 0);
            _hotkeyStatus.ForeColor = Color.FromArgb(94, 94, 94);

            StyleSectionHeader(_trayHeader, "TRAY ICON");

            _trayCheck.Text = "Show an icon next to the clock";
            _trayCheck.AutoSize = true;
            _trayCheck.CheckedChanged += OnTrayIconChanged;

            StyleNote(_trayNote, width - 20,
                "One click on the icon locks, like the hotkey. A small helper keeps the icon there while "
                + "this is on. Windows 11 may first put a new icon behind the ^ arrow: drag it out once.");

            _trayStatus.AutoSize = true;
            _trayStatus.MaximumSize = new Size(width - 20, 0);
            _trayStatus.ForeColor = Color.FromArgb(94, 94, 94);

            StyleSectionHeader(_lightingHeader, "KEYBOARD LIGHTING");

            _lightingCheck.Text = "Turn off keyboard lighting during AFK";
            _lightingCheck.AutoSize = true;
            _lightingCheck.CheckedChanged += OnLightingChanged;

            StyleNote(_lightingNote, width - 20,
                "The lighting goes dark during AFK and comes back exactly as it was when you return.");

            _lightingStatus.AutoSize = true;
            _lightingStatus.MaximumSize = new Size(width - 20, 0);
            _lightingStatus.ForeColor = Color.FromArgb(94, 94, 94);

            StyleSectionHeader(_afkHeader, "AFK SESSION");

            _protectedCheck.Text = "Protected AFK";
            _protectedCheck.AutoSize = true;
            _protectedCheck.CheckedChanged += OnProtectedAfkChanged;

            StyleNote(_protectedNote, width - 20,
                "Typing, opening the lid or unlocking (also remotely) does not end AFK; the I'm back button does. "
                + "The PC stays awake, and Windows stays locked until you sign in.");

            _guardCheck.Text = "Cover the screens during remote use";
            _guardCheck.AutoSize = true;
            _guardCheck.CheckedChanged += OnRemoteGuardChanged;

            string coverProblem = WindowsRemoteGuard.Problem();
            StyleNote(_guardNote, width - 20,
                "For Protected AFK. After an unlock the screens stay black until someone "
                + "touches this PC. After remote use, that locks Windows."
                + (coverProblem == null ? "" : " The screens cannot be covered on this PC: " + coverProblem));

            _signalCheck.Text = "Tell AFKSwitch when the PC locks";
            _signalCheck.AutoSize = true;
            _signalCheck.CheckedChanged += OnAfkSwitchSignalChanged;

            StyleNote(_signalNote, width - 20,
                "After Windows confirms the lock, AFKLocker marks you away in AFKSwitch, "
                + "and marks you back when you press I'm back. Marking yourself back there on the unlocked PC ends AFK too.");

            _applyButton.Text = "Apply configuration";
            _applyButton.Size = new Size(160, 32);
            _applyButton.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            _applyButton.Click += OnApplyClicked;

            _restoreButton.Text = "Restore previous";
            _restoreButton.Size = new Size(140, 32);
            _restoreButton.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            _restoreButton.Click += OnRestoreClicked;

            _diagnosticsButton.Text = "Diagnostics";
            _diagnosticsButton.Size = new Size(100, 32);
            _diagnosticsButton.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            _diagnosticsButton.Click += OnDiagnosticsClicked;

            _closeButton.Text = "Close";
            _closeButton.Size = new Size(100, 32);
            _closeButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _closeButton.Click += (s, e) => Close();

            // No AcceptButton: Enter on an option would close the window.
            CancelButton = _closeButton;

            Controls.AddRange(new Control[]
            {
                // In reading order, which is also the order Tab follows.
                title, subtitle,
                _lockHeader, _manualRadio, _manualNote, _automaticRadio, _automaticNote, _watcherStatus,
                _hotkeyHeader, _hotkeyCheck, _hotkeyBox, _hotkeyClear, _hotkeyNote, _hotkeyStatus,
                _trayHeader, _trayCheck, _trayNote, _trayStatus,
                _lightingHeader, _lightingCheck, _lightingNote, _lightingStatus,
                _afkHeader, _protectedCheck, _protectedNote, _guardCheck, _guardNote, _signalCheck, _signalNote,
                _readinessHeader, _planLabel, _checksPanel, _separator, _summaryLabel,
                _batteryCheck, _batteryNote,
                _applyButton, _restoreButton, _diagnosticsButton, _closeButton
            });
        }

        private void StyleSectionHeader(Label label, string text)
        {
            label.Text = text;
            label.Font = new Font("Segoe UI", 8F, FontStyle.Bold);
            label.ForeColor = Color.FromArgb(120, 120, 120);
            label.AutoSize = true;
        }

        private static void StyleNote(Label label, int width, string text)
        {
            label.Text = text;
            label.ForeColor = Color.FromArgb(94, 94, 94);
            label.AutoSize = true;
            label.MaximumSize = new Size(width, 0);
        }

        /// <summary>
        /// Lays everything out top to bottom. Doing this in code rather than
        /// with fixed coordinates keeps the window correct when a machine
        /// produces an extra check, or a longer message.
        ///
        /// Left is how you lock; right is what happens while you are away. The
        /// readiness checks only exist in Automatic mode: Manual never needs a
        /// pre-configured power plan, and listing it as "Ready" there only
        /// suggested a dependency that is not there.
        /// </summary>
        private void PerformVerticalLayout()
        {
            const int MaxChecksHeight = 360;
            const int SectionGap = 26;

            // Positions are relative to the scroll position, so laying out while
            // scrolled would push everything down by that much.
            Point scrolled = AutoScrollPosition;
            AutoScrollPosition = Point.Empty;

            int left = EdgeMargin;
            int right = EdgeMargin + ColumnWidth + ColumnGutter;
            int top = 92;
            bool automatic = _automaticLayout;

            // --- left column: how you lock ------------------------------------
            int y = top;

            _lockHeader.Location = new Point(left, y);
            y = _lockHeader.Bottom + 10;

            _manualRadio.Location = new Point(left + 2, y);
            y = _manualRadio.Bottom + 2;
            _manualNote.Location = new Point(left + 20, y);
            y = _manualNote.Bottom + 12;

            _automaticRadio.Location = new Point(left + 2, y);
            y = _automaticRadio.Bottom + 2;
            _automaticNote.Location = new Point(left + 20, y);
            y = _automaticNote.Bottom + 8;

            bool watcherLine = _watcherStatus.Text.Length > 0;
            _watcherStatus.Visible = watcherLine;
            _watcherStatus.Location = new Point(left + 20, y);
            y = (watcherLine ? _watcherStatus.Bottom : _automaticNote.Bottom) + SectionGap;

            _hotkeyHeader.Location = new Point(left, y);
            y = _hotkeyHeader.Bottom + 10;

            _hotkeyCheck.Location = new Point(left + 2, y);
            y = _hotkeyCheck.Bottom + 6;

            _hotkeyBox.Location = new Point(left + 20, y);
            _hotkeyClear.Location = new Point(_hotkeyBox.Right + 8, y - 1);
            y = _hotkeyBox.Bottom + 6;

            _hotkeyNote.Location = new Point(left + 20, y);
            y = _hotkeyNote.Bottom + 6;

            _hotkeyStatus.Location = new Point(left + 20, y);
            y = _hotkeyStatus.Bottom + SectionGap;

            _trayHeader.Location = new Point(left, y);
            y = _trayHeader.Bottom + 10;

            _trayCheck.Location = new Point(left + 2, y);
            y = _trayCheck.Bottom + 2;

            _trayNote.Location = new Point(left + 20, y);
            y = _trayNote.Bottom + 6;

            _trayStatus.Location = new Point(left + 20, y);
            y = _trayStatus.Bottom + SectionGap;

            // Here because the power checks make the right column the longer one.
            _lightingHeader.Location = new Point(left, y);
            y = _lightingHeader.Bottom + 10;

            _lightingCheck.Location = new Point(left + 2, y);
            y = _lightingCheck.Bottom + 2;

            _lightingNote.Location = new Point(left + 20, y);
            y = _lightingNote.Bottom + 6;

            _lightingStatus.Location = new Point(left + 20, y);
            int leftBottom = _lightingStatus.Bottom;

            // --- right column: while you are away -----------------------------
            y = top;

            _afkHeader.Location = new Point(right, y);
            y = _afkHeader.Bottom + 10;

            _protectedCheck.Location = new Point(right + 2, y);
            y = _protectedCheck.Bottom + 2;

            _protectedNote.Location = new Point(right + 20, y);
            y = _protectedNote.Bottom + 8;

            _guardCheck.Location = new Point(right + 2, y);
            y = _guardCheck.Bottom + 2;

            _guardNote.Location = new Point(right + 20, y);
            y = _guardNote.Bottom + 8;

            _signalCheck.Location = new Point(right + 2, y);
            y = _signalCheck.Bottom + 2;

            _signalNote.Location = new Point(right + 20, y);
            y = _signalNote.Bottom + SectionGap;

            _readinessHeader.Location = new Point(right, y);
            y = _readinessHeader.Bottom + 8;

            _planLabel.Visible = automatic;
            _checksPanel.Visible = automatic;
            _separator.Visible = automatic;
            _batteryCheck.Visible = automatic;
            _batteryNote.Visible = automatic;

            if (automatic)
            {
                _planLabel.Location = new Point(right, y);
                y = _planLabel.Bottom + 8;

                _checksPanel.Location = new Point(right, y);
                _checksPanel.Height = Math.Min(Math.Max(_checksHeight, 60), MaxChecksHeight);
                _checksPanel.AutoScroll = _checksHeight > MaxChecksHeight;
                y = _checksPanel.Bottom + 10;

                _separator.Location = new Point(right, y);
                y = _separator.Bottom + 12;
            }

            _summaryLabel.Location = new Point(right, y);
            y = _summaryLabel.Bottom;

            if (automatic)
            {
                _batteryCheck.Location = new Point(right + 2, y + 14);
                _batteryNote.Location = new Point(right + 20, _batteryCheck.Bottom + 4);
                y = _batteryNote.Bottom;
            }
            int rightBottom = y;

            // --- buttons, under whichever column ran longer -------------------
            // A button that can do nothing in this state is hidden, not greyed
            // out with a label explaining why.
            int buttonRow = Math.Max(leftBottom, rightBottom) + 28;
            _applyButton.Visible = automatic;
            _restoreButton.Visible = _hasBackup;

            var shown = new List<Button>();
            if (automatic) shown.Add(_applyButton);
            if (_hasBackup) shown.Add(_restoreButton);
            shown.Add(_diagnosticsButton);

            int x = EdgeMargin;
            foreach (Button button in shown)
            {
                button.Location = new Point(x, buttonRow);
                x = button.Right + 8;
            }

            // The height only, frame included, and never more than the screen has;
            // then up, if growing pushed the bottom off the screen. Setting the
            // client width here would shrink the window while a scrollbar shows.
            Rectangle area = WorkingAreaHook != null ? WorkingAreaHook() : Screen.FromControl(this).WorkingArea;
            int desired = buttonRow + _applyButton.Height + 20;
            Height = Math.Min(SizeFromClientSize(new Size(0, desired)).Height, area.Height);
            Top = Math.Max(area.Top, Math.Min(Top, area.Bottom - Height));

            // Right-aligned, but never on top of Diagnostics. The old code
            // trusted ClientSize.Width, which shrinks when a scrollbar appears -
            // and that is exactly when the two collided.
            int closeX = ClientSize.Width - EdgeMargin - _closeButton.Width;
            int earliestCloseX = _diagnosticsButton.Right + 16;
            _closeButton.Location = new Point(Math.Max(closeX, earliestCloseX), buttonRow);

            AutoScrollPosition = new Point(-scrolled.X, -scrolled.Y);
        }

        private void Refresh(bool showErrors)
        {
            // Outside the power read below: a plan that cannot be read must not
            // also hide the way back to saved values.
            try
            {
                _hasBackup = _backups.ListSchemes().Any();
            }
            catch (Exception)
            {
                _hasBackup = false;
            }

            try
            {
                bool afkActive = AfkHoldsTheLid();
                PowerSnapshot snapshot = PowerSnapshot.Read(_power, _info);
                _report = ReadinessEvaluator.Evaluate(snapshot);

                _planLabel.Text = "Power plan: " + (snapshot.SchemeName ?? snapshot.Scheme.ToString("D"));
                _checksHeight = RenderChecks(_report);

                // Follows the machine whenever that changes, and otherwise keeps a
                // tick that is not applied yet. Not during AFK: the session holds
                // the battery lid setting only until it ends.
                bool batteryApplied = ConfigurationPlanner.KeepsRunningOnBattery(snapshot);
                if (!afkActive && batteryApplied != _batteryApplied)
                {
                    _batteryApplied = batteryApplied;
                    _batteryCheck.Checked = batteryApplied;
                }

                AutoLockStatus status = _autoLock.GetStatus();
                _automaticLayout = status.Mode == LockMode.Automatic;

                if (_automaticLayout)
                {
                    _summaryLabel.Text = afkActive
                        ? AfkActive : _report.Summary;
                    _summaryLabel.Font = _summaryFont;
                    _summaryLabel.ForeColor = _report.IsReady && !afkActive
                        ? Color.FromArgb(16, 124, 16)
                        : Color.FromArgb(196, 43, 28);
                }
                else if (_hasBackup)
                {
                    _summaryLabel.Text = "Power settings changed for Automatic mode are still applied, so the "
                                         + "PC can keep running with the lid closed. Press Restore previous to "
                                         + "put the earlier settings back.";
                    _summaryLabel.Font = Font;
                    _summaryLabel.ForeColor = Color.FromArgb(196, 43, 28);
                }
                else
                {
                    _summaryLabel.Text = "Nothing to configure in Manual mode. While AFK is active the PC "
                                         + "stays awake and closing the lid does nothing; both go back to your "
                                         + "normal settings when you return. Display and sleep timeouts are "
                                         + "never changed.";
                    _summaryLabel.Font = Font;
                    _summaryLabel.ForeColor = Color.FromArgb(94, 94, 94);
                }

                RefreshLockBehaviour();
                RefreshKeyboardLighting();
                PerformVerticalLayout();
                UpdateButtons();
            }
            catch (Exception ex)
            {
                _report = null;
                _planLabel.Text = "Power plan: unavailable";
                _summaryLabel.Text = "Could not read power settings";
                _summaryLabel.Font = _summaryFont;
                _summaryLabel.ForeColor = Color.FromArgb(196, 43, 28);
                _applyButton.Enabled = false;
                RefreshLockBehaviour();
                RefreshKeyboardLighting();
                _checksHeight = 60;
                PerformVerticalLayout();
                if (showErrors)
                    ShowMessage("AFKLocker could not read this machine's power configuration.\r\n\r\n"
                                + ex.Message, MessageBoxIcon.Warning);
            }
        }

        private int RenderChecks(ReadinessReport report)
        {
            _checksPanel.SuspendLayout();
            foreach (Control existing in _checksPanel.Controls.Cast<Control>().ToList())
                existing.Dispose();
            _checksPanel.Controls.Clear();

            int y = 0;
            int width = _checksPanel.ClientSize.Width - 4;
            foreach (ReadinessCheck check in report.Checks)
            {
                var row = new StatusRow(check)
                {
                    Width = width,
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
                };

                // Add first: a control only inherits the form's font once it has
                // a parent, and measuring with the default font underestimates
                // the height, which clipped the last line of longer details.
                _checksPanel.Controls.Add(row);
                row.Location = new Point(0, y);
                row.Height = row.MeasureHeight(width);
                y += row.Height;
            }
            _checksPanel.ResumeLayout();
            return y;
        }

        // ------------------------------------------------------------ lock mode ---

        /// <summary>
        /// Shown in place of the mode and hotkey status in the elevated window.
        /// The controls are switched off rather than left clickable: they cannot
        /// do anything here, and a control that fails when pressed is worse than
        /// one that says why it is unavailable.
        /// </summary>
        private const string ElevatedNote =
            "Unavailable while running as administrator - the background helper must never run "
            + "elevated. Close this window and open AFKLocker Setup normally to change this. "
            + "Whatever is set now keeps working.";

        private void RefreshLockBehaviour()
        {
            AutoLockStatus status = _autoLock.GetStatus();

            _updatingMode = true;
            _manualRadio.Checked = status.Mode == LockMode.Manual;
            _automaticRadio.Checked = status.Mode == LockMode.Automatic;
            _updatingMode = false;

            _manualRadio.Enabled = !_elevated;
            _automaticRadio.Enabled = status.WatcherInstalled && !_elevated;
            _watcherStatus.Text = _elevated ? ElevatedNote : DescribeWatcher(status);

            // Red whenever automatic mode is on but will not actually lock:
            // the watcher is not ready, the configuration disagrees with
            // reality, or the machine reports no lid at all.
            // Not gated on HelperRequired: "nothing needs a helper, but a
            // sign-in entry is still there" is exactly a state worth colouring.
            // Never in the elevated window: it does not reconcile, so what it
            // would be colouring is its own refusal to touch anything.
            bool wontWork = !_elevated
                && (!status.IsConsistent
                    || (status.HelperRequired
                        && (!status.WatcherReady
                            || (status.Mode == LockMode.Automatic
                                && _report != null
                                && AutoLockAdvisor.Evaluate(status.Mode, _report.Snapshot)
                                   == AutoLockWarning.NoLidReported))));

            _watcherStatus.ForeColor = wontWork
                ? Color.FromArgb(196, 43, 28)
                : Color.FromArgb(94, 94, 94);

            RefreshHotkey(status);
            RefreshTrayIcon(status);
            RefreshAfkOptions();
        }

        private void RefreshAfkOptions()
        {
            AutoLockSettings settings = _autoLock.GetSettings();

            _loading = true;
            _protectedCheck.Checked = settings.AfkMode == AfkMode.Protected;
            _guardCheck.Checked = settings.RemoteGuard;
            _signalCheck.Checked = settings.AfkSwitchSignal;
            _loading = false;

            // None needs the helper, only the settings file. The elevated
            // window leaves it alone, like the other background options.
            _protectedCheck.Enabled = !_elevated;
            _guardCheck.Enabled = !_elevated && _protectedCheck.Checked;
            _signalCheck.Enabled = !_elevated;
        }

        private void RefreshTrayIcon(AutoLockStatus status)
        {
            _loading = true;
            _trayCheck.Checked = status.TrayIconEnabled;
            _loading = false;

            _trayCheck.Enabled = status.WatcherInstalled && !_elevated;

            if (_elevated)
            {
                _trayStatus.Text = ElevatedNote;
                _trayStatus.ForeColor = Color.FromArgb(94, 94, 94);
                return;
            }

            if (!status.WatcherInstalled)
            {
                _trayStatus.Text = "Unavailable: the AFKLocker helper was not found next to this program.";
                _trayStatus.ForeColor = Color.FromArgb(196, 43, 28);
                return;
            }

            bool broken = status.TrayIconEnabled && status.WatcherState != WatcherState.Ready;
            _trayStatus.Text = !status.TrayIconEnabled
                ? "Off."
                : broken
                    ? "On, but the helper is not ready, so the icon may be missing."
                    : "On. Click the icon next to the clock to lock.";
            _trayStatus.ForeColor = broken
                ? Color.FromArgb(196, 43, 28)
                : Color.FromArgb(94, 94, 94);
        }

        private void RefreshHotkey(AutoLockStatus status)
        {
            _savedSettings = _autoLock.GetSettings();

            _loading = true;
            _hotkeyCheck.Checked = status.HotkeyEnabled;
            _hotkeyBox.SetBindingQuietly(status.Hotkey);
            _loading = false;

            _hotkeyCheck.Enabled = status.WatcherInstalled && !_elevated;
            _hotkeyBox.Enabled = status.WatcherInstalled && !_elevated;
            _hotkeyClear.Enabled = status.WatcherInstalled && !_elevated && !status.Hotkey.IsEmpty;

            if (_elevated)
            {
                _hotkeyStatus.Text = ElevatedNote;
                _hotkeyStatus.ForeColor = Color.FromArgb(94, 94, 94);
                return;
            }

            if (!status.WatcherInstalled)
            {
                _hotkeyStatus.Text = "Unavailable: the AFKLocker helper was not found next to this program.";
                _hotkeyStatus.ForeColor = Color.FromArgb(196, 43, 28);
                return;
            }

            bool broken = false;

            if (!status.HotkeyEnabled)
            {
                _hotkeyStatus.Text = status.Hotkey.IsEmpty
                    ? "Off. Nothing is bound."
                    : "Off. " + status.Hotkey.Describe() + " is remembered but not active.";
            }
            else if (!status.Hotkey.IsUsable)
            {
                _hotkeyStatus.Text = "On, but not usable: " + status.Hotkey.Problem;
                broken = true;
            }
            else if (status.WatcherState == WatcherState.Ready)
            {
                _hotkeyStatus.Text = "On. Press " + status.Hotkey.Describe() + " anywhere to lock.";
            }
            else
            {
                // Saying "on" while the helper that answers the key is not
                // running would be the same lie the readiness handshake exists
                // to prevent.
                _hotkeyStatus.Text = "On, but the helper is not ready, so the key will not work yet.";
                broken = true;
            }

            _hotkeyStatus.ForeColor = broken
                ? Color.FromArgb(196, 43, 28)
                : Color.FromArgb(94, 94, 94);
        }

        private string DescribeWatcher(AutoLockStatus status)
        {
            if (!status.WatcherInstalled)
                return "Automatic lock is unavailable: AFKLockerWatcher.exe was not found next to this program.";

            if (!status.HelperRequired)
            {
                // Nothing needs a helper and none is registered: nothing worth a line.
                if (status.IsConsistent)
                    return string.Empty;

                // Returning the happy sentence unconditionally hid the one thing
                // worth saying here: that something is still set to start at
                // sign-in for features that are now off.
                return status.Inconsistency;
            }

            var text = new StringBuilder();
            text.Append(DescribeWatcherState(status.WatcherState));
            text.Append(" It is needed for " + status.HelperPurpose + ".");

            // A mismatch between what was configured and what is true gets said
            // plainly, rather than showing a healthy-looking line over a broken
            // setup.
            if (!status.IsConsistent)
                text.Append("\r\n" + status.Inconsistency);

            // "The watcher is running" is not the same as "closing the lid will
            // lock". Anything that stands between the two gets said here.
            if (_report != null)
            {
                string advice = AutoLockAdvisor.Describe(
                    AutoLockAdvisor.Evaluate(status.Mode, _report.Snapshot));
                if (advice != null)
                    text.Append("\r\n" + advice);
            }

            return text.ToString();
        }

        /// <summary>
        /// "Running" and "able to lock" are different claims, so the wording
        /// tracks the actual state rather than flattening them into one.
        /// </summary>
        private static string DescribeWatcherState(WatcherState state)
        {
            switch (state)
            {
                case WatcherState.Ready:
                    return "Helper: ready. It starts again each time you sign in.";
                case WatcherState.Starting:
                    return "Helper: starting - running, but not ready yet.";
                case WatcherState.Unhealthy:
                    return "Helper: unhealthy. Reopening this window repairs it.";
                default:
                    return "Helper: not running, although something needs it. "
                           + "Reopening this window repairs it.";
            }
        }

        // ------------------------------------------------------------ hotkey ---

        private void OnHotkeyEnabledChanged(object sender, EventArgs e)
        {
            if (_loading) return;

            if (!_hotkeyCheck.Checked)
            {
                ApplyHotkey(false, _hotkeyBox.Binding);
                return;
            }

            // Ticking the box with nothing bound is not an error, it is the
            // normal order of doing this. Wait for a key rather than refusing.
            if (_hotkeyBox.Binding.IsEmpty)
            {
                _hotkeyStatus.Text = "Click the box and press the keys you want to use.";
                _hotkeyBox.Focus();
                return;
            }

            ApplyHotkey(true, _hotkeyBox.Binding);
        }

        private void OnHotkeyBindingChanged(object sender, EventArgs e)
        {
            if (_loading) return;

            HotkeyBinding binding = _hotkeyBox.Binding;

            if (binding.IsEmpty)
            {
                ApplyHotkey(false, binding);
                return;
            }

            string problem = binding.NewChoiceProblem;
            if (problem != null)
            {
                _hotkeyBox.SetBindingQuietly(_savedSettings.Hotkey);
                ShowHotkeyStatus(problem);
                return;
            }

            // Ask Windows before saving anything. A conflict found here is one
            // sentence; the same conflict found later is a helper that will not
            // start and a user with no idea why.
            HotkeyRegistrationResult probe = HotkeyProbe.TestAvailability(binding);
            if (!probe.Success)
            {
                ShowHotkeyStatus(probe.Message + " Pick a different combination.");
                return;
            }

            if (!_hotkeyCheck.Checked)
            {
                ShowHotkeyStatus(binding.Describe()
                    + " is available. Tick the box above to switch it on.");
                return;
            }

            ApplyHotkey(true, binding);
        }

        /// <summary>Laid out again, because the text may need more lines than the last one.</summary>
        private void ShowHotkeyStatus(string text)
        {
            _hotkeyStatus.Text = text;
            PerformVerticalLayout();
        }

        private void OnHotkeyClearClicked(object sender, EventArgs e)
        {
            _hotkeyBox.SetBindingQuietly(HotkeyBinding.Empty);
            ApplyHotkey(false, HotkeyBinding.Empty);
        }

        private void ApplyHotkey(bool enabled, HotkeyBinding binding)
        {
            if (RefusedDuringAfk()) return;

            try
            {
                AutoLockResult result = _autoLock.SetHotkey(enabled, binding);
                if (!result.Success)
                    ShowMessage(DescribeFailure(enabled
                        ? "The global hotkey could not be turned on."
                        : "The global hotkey could not be turned off.", result), MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                ShowMessage("Could not change the global hotkey.\r\n\r\n" + ex.Message,
                    MessageBoxIcon.Warning);
            }

            Refresh(showErrors: false);
        }

        private void OnTrayIconChanged(object sender, EventArgs e)
        {
            if (_loading || RefusedDuringAfk()) return;

            bool enabled = _trayCheck.Checked;
            try
            {
                AutoLockResult result = _autoLock.SetTrayIcon(enabled);
                if (!result.Success)
                    ShowMessage(DescribeFailure(enabled
                        ? "The tray icon could not be turned on."
                        : "The tray icon could not be turned off.", result), MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                ShowMessage("Could not change the tray icon.\r\n\r\n" + ex.Message,
                    MessageBoxIcon.Warning);
            }

            Refresh(showErrors: false);
        }

        private void OnProtectedAfkChanged(object sender, EventArgs e)
        {
            if (_loading) return;

            bool enabled = _protectedCheck.Checked;
            try
            {
                AutoLockResult result = _autoLock.SetAfkMode(enabled ? AfkMode.Protected : AfkMode.Standard);
                if (!result.Success)
                    ShowMessage(DescribeFailure("Protected AFK could not be changed.", result),
                        MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                ShowMessage("Could not change Protected AFK.\r\n\r\n" + ex.Message, MessageBoxIcon.Warning);
            }

            RefreshAfkOptions();
        }

        private void OnRemoteGuardChanged(object sender, EventArgs e)
        {
            if (_loading) return;

            try
            {
                AutoLockResult result = _autoLock.SetRemoteGuard(_guardCheck.Checked);
                if (!result.Success)
                    ShowMessage(DescribeFailure("The cover for remote use could not be changed.", result),
                        MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                ShowMessage("Could not change the cover for remote use.\r\n\r\n" + ex.Message,
                    MessageBoxIcon.Warning);
            }

            RefreshAfkOptions();
        }

        private void OnAfkSwitchSignalChanged(object sender, EventArgs e)
        {
            if (_loading) return;

            try
            {
                AutoLockResult result = _autoLock.SetAfkSwitchSignal(_signalCheck.Checked);
                if (!result.Success)
                    ShowMessage(DescribeFailure("The AFKSwitch signal could not be changed.", result),
                        MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                ShowMessage("Could not change the AFKSwitch signal.\r\n\r\n" + ex.Message,
                    MessageBoxIcon.Warning);
            }

            RefreshAfkOptions();
        }

        private void OnModeChanged(object sender, EventArgs e)
        {
            if (_updatingMode) return;

            // Only react to the radio that just became checked.
            var radio = sender as RadioButton;
            if (radio == null || !radio.Checked) return;

            if (radio == _automaticRadio)
                EnableAutomatic();
            else
                DisableAutomatic();
        }

        private void EnableAutomatic()
        {
            if (RefusedDuringAfk()) return;

            if (Ask(
                    "Turn on automatic locking?\r\n\r\n"
                    + "AFKLocker will start a small background watcher when you sign in. When the "
                    + "laptop lid closes, it locks Windows. Opening the lid never unlocks anything.\r\n\r\n"
                    + "Staying awake after the lid closes depends on the power settings shown in this "
                    + "window, which Windows needs in place before the lid closes. Setup asks before "
                    + "changing them.\r\n\r\n"
                    + "Never leave a running, lid-closed laptop in a bag, sleeve or drawer.",
                    "AFKLocker Setup", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            {
                RefreshLockBehaviour();
                return;
            }

            try
            {
                AutoLockResult result = _autoLock.Enable();
                if (!result.Success)
                    ShowMessage(DescribeFailure("Automatic locking could not be turned on.", result),
                        MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                ShowMessage("Could not turn on automatic locking.\r\n\r\n" + ex.Message, MessageBoxIcon.Warning);
            }

            Refresh(showErrors: false);
        }

        private void DisableAutomatic()
        {
            if (RefusedDuringAfk()) return;

            try
            {
                AutoLockResult result = _autoLock.Disable();
                if (!result.Success)
                {
                    // A rolled back or unsaved change leaves Automatic on.
                    bool stillOn = result.Failure == AutoLockFailure.SettingsWriteFailed
                        || _autoLock.GetStatus().Mode == LockMode.Automatic;
                    ShowMessage(DescribeFailure(stillOn
                        ? "Automatic locking could not be turned off."
                        : "Automatic locking was switched off, but not cleanly.",
                        result), MessageBoxIcon.Warning);
                }
                else
                {
                    RestorePowerAfterAutomatic();
                }
            }
            catch (Exception ex)
            {
                ShowMessage("Could not turn off automatic locking.\r\n\r\n" + ex.Message, MessageBoxIcon.Warning);
            }

            Refresh(showErrors: false);
        }

        /// <summary>Reported on its own: Automatic is already off when this runs.</summary>
        private void RestorePowerAfterAutomatic()
        {
            try
            {
                var configurator = new PowerConfigurator(_power, _backups);
                if (configurator.HasBackup) configurator.RestoreAll();
            }
            catch (Exception ex)
            {
                ShowMessage("Automatic locking is off, but the power settings could not be put back. "
                            + "Use Restore previous to try again.\r\n\r\n" + ex.Message, MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// Explains a failure, and - just as importantly - whether it left
        /// anything behind. "It failed and everything was put back" and "it
        /// failed and something is still half-configured" call for different
        /// reactions from the user.
        /// </summary>
        private static string DescribeFailure(string headline, AutoLockResult result)
        {
            var text = new StringBuilder();
            text.AppendLine(headline);
            text.AppendLine();
            text.AppendLine(result.Message);

            if (result.RolledBack && result.IsClean)
            {
                // Deliberately does not say what "the way it was" is. A rollback
                // used to be able to end only in "manual and nothing running",
                // so the message said so; now that turning one feature on can
                // fail while another stays on, a rollback often ends with a
                // helper legitimately still running. Naming a state here would
                // be telling the user the opposite of their machine.
                text.AppendLine();
                text.AppendLine("Everything was put back the way it was - nothing on this machine "
                                + "was left half-changed.");
            }

            if (!result.IsClean)
            {
                text.AppendLine();
                text.AppendLine("These could not be cleaned up:");
                foreach (string item in result.Residue)
                    text.AppendLine("  - " + item);
            }

            return text.ToString();
        }

        // -------------------------------------------------------- power settings ---

        private void UpdateButtons()
        {
            bool hasBackup = _backups.ListSchemes().Any();
            _restoreButton.Enabled = hasBackup;

            AutoLockStatus lockStatus = _autoLock.GetStatus();
            bool automatic = lockStatus.Mode == LockMode.Automatic;
            _batteryCheck.Enabled = automatic;

            if (!automatic)
            {
                _applyButton.Enabled = false;
                return;
            }

            if (_report == null || AfkHoldsTheLid())
            {
                _applyButton.Enabled = false;
                return;
            }

            ConfigurationPlan plan = CreatePlan();
            _applyButton.Enabled = plan.HasChanges;
            _applyButton.Text = plan.HasChanges ? "Apply configuration" : "Nothing to change";
        }

        private ConfigurationPlan CreatePlan()
        {
            PowerBackup backup = null;
            try
            {
                backup = _backups.Load(_report.Snapshot.Scheme);
            }
            catch (Exception)
            {
                // A damaged backup file. Applying reads it again and names it.
            }
            return ConfigurationPlanner.Create(_report.Snapshot, _batteryCheck.Checked, backup);
        }

        private void OnApplyClicked(object sender, EventArgs e)
        {
            // Read again: the active power plan or its values may have changed
            // since the window opened, and applying an old reading would switch
            // Windows back to the old plan.
            Refresh(showErrors: true);
            if (_report == null || AfkHoldsTheLid()) return;

            ConfigurationPlan plan = CreatePlan();
            if (!plan.HasChanges)
            {
                ShowMessage("This machine is already configured for closed-lid operation.",
                    MessageBoxIcon.Information);
                return;
            }

            if (!ConfirmPlan(plan)) return;

            try
            {
                var configurator = new PowerConfigurator(_power, _backups);
                ApplyResult result = configurator.Apply(plan);
                ShowMessage(DescribeApply(result),
                    result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
            catch (PowerConfigurationException ex)
            {
                if (!ex.IsAccessDenied)
                {
                    ShowMessage("Could not apply the configuration.\r\n\r\n" + ex.Message, MessageBoxIcon.Warning);
                }
                else if (!TryElevate())
                {
                    ShowMessage("Windows refused to change these settings.\r\n\r\n"
                                + "This usually means the machine is managed by Group Policy, or that "
                                + "AFKLocker Setup needs to run as administrator.", MessageBoxIcon.Warning);
                }
                else
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                ShowMessage("Could not apply the configuration.\r\n\r\n" + ex.Message, MessageBoxIcon.Warning);
            }

            Refresh(showErrors: false);
        }

        private bool ConfirmPlan(ConfigurationPlan plan)
        {
            var text = new StringBuilder();
            text.AppendLine("AFKLocker will change these Windows power settings:");
            text.AppendLine();
            foreach (PlannedChange change in plan.Changes)
                text.AppendLine("  - " + change.Setting.DisplayName + "  ->  " + Describe(change));
            text.AppendLine();
            bool batteryBack = !plan.IncludesBattery && plan.Changes.Any(c => c.Setting.Source == PowerSource.DC);
            if (batteryBack)
                text.AppendLine("The battery settings go back to the values they had before AFKLocker changed them.");
            if (!batteryBack || plan.Changes.Any(c => c.Setting.Source == PowerSource.AC))
                text.AppendLine("The current values are saved first and can be restored from this window.");

            if (plan.IncludesBattery)
            {
                text.AppendLine();
                text.AppendLine("On battery, the machine will keep running with the lid closed. "
                                + "Never leave it running in a bag or other enclosed space.");
            }

            return Ask(text.ToString(), "AFKLocker Setup",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
        }

        private static string Describe(PlannedChange change)
        {
            return change.Setting.Setting == PowerSettingIds.LidCloseAction
                ? PowerValueFormatter.Lid(SettingValue.Of(change.DesiredValue))
                : PowerValueFormatter.Timeout(SettingValue.Of(change.DesiredValue));
        }

        private static string DescribeApply(ApplyResult result)
        {
            var text = new StringBuilder();

            if (!result.Success)
            {
                text.AppendLine("The power settings could not be changed.");
                text.AppendLine();
                text.AppendLine(result.Message);

                if (result.RolledBack && result.IsClean)
                {
                    text.AppendLine();
                    text.AppendLine("Everything that had already been changed was put back, so this "
                                    + "machine is exactly as it was before.");
                }

                if (!result.IsClean)
                {
                    text.AppendLine();
                    text.AppendLine("These could not be put back:");
                    foreach (string item in result.Residue)
                        text.AppendLine("  - " + item);
                    text.AppendLine();
                    text.AppendLine("Your original values are still saved, so \"Restore previous\" "
                                    + "can put them back.");
                }

                return text.ToString();
            }

            if (result.ChangedAnything)
            {
                text.AppendLine("Configuration applied:");
                foreach (PlannedChange change in result.Applied)
                    text.AppendLine("  - " + change.Setting.DisplayName + " -> " + Describe(change));
            }
            else
            {
                text.AppendLine("No settings were changed.");
            }

            if (result.Skipped.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("Skipped:");
                foreach (string skipped in result.Skipped)
                    text.AppendLine("  - " + skipped);
            }

            return text.ToString();
        }

        private void OnRestoreClicked(object sender, EventArgs e)
        {
            var configurator = new PowerConfigurator(_power, _backups);
            if (!configurator.HasBackup)
            {
                ShowMessage("There is nothing to restore - AFKLocker has not changed any power settings.",
                    MessageBoxIcon.Information);
                return;
            }

            if (RefusedDuringAfk()) return;

            if (Ask(
                    "Restore the power settings AFKLocker changed, back to the values they had before?\r\n\r\n"
                    + "After this, closing the lid will do whatever Windows was set to do originally.",
                    "AFKLocker Setup", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return;

            try
            {
                RestoreResult result = configurator.RestoreAll();
                ShowMessage(result.RestoredAnything
                        ? string.Format("Restored {0} setting(s) to their previous values.", result.SettingsRestored)
                        : "Nothing needed restoring.",
                    MessageBoxIcon.Information);
            }
            catch (PowerConfigurationException ex)
            {
                ShowMessage(ex.IsAccessDenied
                        ? "Windows refused to change these settings. Try running AFKLocker Setup "
                          + "as administrator."
                        : "Could not restore the settings.\r\n\r\n" + ex.Message,
                    MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                ShowMessage("Could not restore the settings.\r\n\r\n" + ex.Message, MessageBoxIcon.Warning);
            }

            Refresh(showErrors: false);
        }

        /// <summary>
        /// Opens the diagnostics window, wiring it to the same real components
        /// this window uses so the report describes this machine and not a
        /// simulation of it.
        /// </summary>
        private void OnDiagnosticsClicked(object sender, EventArgs e)
        {
            try
            {
                using (var form = new DiagnosticsForm(RunSelfTest, CreateLidTest))
                {
                    form.ShowDialog(this);
                }
            }
            catch (Exception ex)
            {
                ShowMessage("Diagnostics could not be opened.\r\n\r\n" + ex.Message,
                    MessageBoxIcon.Warning);
            }

            // A self-test can start and stop the watcher, so re-read the state.
            Refresh(showErrors: false);
        }

        // ---------------------------------------------------- keyboard lighting ---

        private void RefreshKeyboardLighting()
        {
            if (_lightingDetection == null)
                _lightingDetection = LightingDetectionHook != null
                    ? LightingDetectionHook()
                    : new KeyboardLightingController(
                        KeyboardLightingHelper.SnapshotPath(KeyboardLightingHelper.Directory)).Detect();

            bool installed = LightingInstalledHook != null
                ? LightingInstalledHook()
                : KeyboardLightingHelper.IsInstalled;
            bool supported = _lightingDetection.Support == KeyboardLightingSupport.Supported;

            _loading = true;
            _lightingCheck.Checked = installed;
            _loading = false;

            // Switching off stays possible even when the hardware is no longer
            // detected - otherwise the helper could never be removed from here.
            _lightingCheck.Enabled = !_elevated && (installed || supported);

            bool broken = false;
            string text;
            if (_elevated)
            {
                text = "Unavailable while running as administrator. Open AFKLocker Setup normally to change "
                       + "this. Whatever is set now keeps working.";
            }
            else if (installed)
            {
                if (!KeyboardLightingHelper.TasksRegistered(new SchtasksScheduledTasks()))
                {
                    text = "On, but incomplete: Windows no longer has its tasks. Switch it off and on again "
                           + "to repair it.";
                    broken = true;
                }
                else if (!supported)
                {
                    text = "On, but this PC no longer reports keyboard lighting AFKLocker can control.";
                    broken = true;
                }
                else
                {
                    text = "On. Supported on this PC.";
                }
            }
            else if (supported)
            {
                text = "Supported on this PC. Switching it on asks for administrator approval once.";
            }
            else if (_lightingDetection.Support == KeyboardLightingSupport.Unsupported)
            {
                text = "Not supported on this PC.";
            }
            else
            {
                text = "Detection failed: " + _lightingDetection.Detail;
            }

            _lightingStatus.Text = text;
            _lightingStatus.ForeColor = broken
                ? Color.FromArgb(196, 43, 28)
                : Color.FromArgb(94, 94, 94);
        }

        private void OnLightingChanged(object sender, EventArgs e)
        {
            if (_loading) return;
            bool enable = _lightingCheck.Checked;

            if (enable && Ask(
                    "Turn off keyboard lighting during AFK?\r\n\r\n"
                    + "This PC's keyboard lighting controller only accepts requests from administrators, so "
                    + "Windows asks for approval once. AFKLocker then installs a small helper in Program Files "
                    + "and two on-demand tasks that can only turn the lighting off and restore it. Nothing "
                    + "runs in the background.\r\n\r\n"
                    + "To prove it works, the keyboard lighting switches off for a moment and comes back.",
                    "AFKLocker Setup", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            {
                RefreshKeyboardLighting();
                return;
            }

            if (!enable)
            {
                RunLightingHelper("--disable-keyboard-lighting");
                Refresh(showErrors: false);
                return;
            }

            string sid;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                // The account that asked, passed explicitly: the one approving the
                // prompt may be a different administrator.
                sid = identity.User.Value;
            }

            if (RunLightingHelper("--enable-keyboard-lighting " + sid) == 0)
            {
                // From this unelevated process on purpose: a standard user starting
                // the elevated tasks is what every AFK session does, so that is
                // what has to be proven. The lighting goes off and comes back once.
                Cursor = Cursors.WaitCursor;
                try
                {
                    using (var test = new ElevatedKeyboardLightingSession())
                    {
                        test.Enter();
                    }
                }
                catch (Exception ex)
                {
                    Cursor = Cursors.Default;
                    ShowMessage("Keyboard lighting was set up, but its test failed, so it is being removed "
                                + "again. Windows asks for approval once more.\r\n\r\n" + ex.Message,
                        MessageBoxIcon.Warning);
                    RunLightingHelper("--disable-keyboard-lighting");
                }
                finally
                {
                    Cursor = Cursors.Default;
                }
            }

            Refresh(showErrors: false);
        }

        /// <summary>
        /// Runs AFKLocker.exe elevated and returns its exit code, or -1 when it did
        /// not run. The elevated process explains its own failures.
        /// </summary>
        private int RunLightingHelper(string arguments)
        {
            try
            {
                using (Process process = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Application.StartupPath, "AFKLocker.exe"),
                    Arguments = arguments,
                    UseShellExecute = true,
                    Verb = "runas"
                }))
                {
                    process.WaitForExit();
                    return process.ExitCode;
                }
            }
            catch (Win32Exception ex)
            {
                // 1223: the approval prompt was declined. Nothing changed.
                if (ex.NativeErrorCode != 1223)
                    ShowMessage("Keyboard lighting could not be changed.\r\n\r\n" + ex.Message, MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                ShowMessage("Keyboard lighting could not be changed.\r\n\r\n" + ex.Message, MessageBoxIcon.Warning);
            }
            return -1;
        }

        private DiagnosticReport RunSelfTest(SelfTestOptions options)
        {
            return RunSelfTestOn(options);
        }

        /// <summary>
        /// Builds and runs a self-test against the real machine. Static so the
        /// diagnostics window can be opened on its own, without a setup window
        /// behind it.
        /// </summary>
        internal static DiagnosticReport RunSelfTestOn(SelfTestOptions options)
        {
            var selfTest = new SelfTest(
                new WindowsPowerConfiguration(), new WindowsPowerInformation(), new FileBackupStore(),
                new FileSettingsStore(),
                new RunKeyAutostartRegistry(),
                new WatcherController(),
                new WindowsEnvironmentProbe(),
                new PathRedactor(),
                WatcherController.DefaultWatcherPath);

            return selfTest.Run(options);
        }

        private static LidDetectionTest CreateLidTest()
        {
            return CreateLidTestOn();
        }

        internal static LidDetectionTest CreateLidTestOn()
        {
            return new LidDetectionTest(new LidNotificationWindow());
        }

        /// <summary>
        /// Re-launches this window elevated when Windows refuses the write.
        /// Returns true when a new elevated instance was started.
        /// </summary>
        private bool TryElevate()
        {
            if (ElevationHelper.IsElevated) return false;

            if (Ask(
                    "Changing these settings needs administrator rights on this machine.\r\n\r\n"
                    + "Restart AFKLocker Setup as administrator?",
                    "AFKLocker Setup", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return false;

            if (!ElevationHelper.RelaunchElevated(_batteryCheck.Checked))
                return false;

            Close();
            return true;
        }

        private void ShowMessage(string text, MessageBoxIcon icon)
        {
            Ask(text, "AFKLocker Setup", MessageBoxButtons.OK, icon);
        }

        /// <summary>Test seam: when set, every dialog goes here instead of onto the screen.</summary>
        internal static Func<string, MessageBoxButtons, MessageBoxIcon, DialogResult> DialogHook;

        /// <summary>Test seam: when set, replaces the keyboard lighting hardware probe.</summary>
        internal static Func<KeyboardLightingDetection> LightingDetectionHook;

        /// <summary>Test seam: when set, replaces the "lighting helper installed" file check.</summary>
        internal static Func<bool> LightingInstalledHook;

        /// <summary>Test seam: when set, stands in for the usable area of the screen.</summary>
        internal static Func<Rectangle> WorkingAreaHook;

        private DialogResult Ask(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            Func<string, MessageBoxButtons, MessageBoxIcon, DialogResult> hook = DialogHook;
            if (hook != null) return hook(text, buttons, icon);
            return MessageBox.Show(this, text, caption, buttons, icon);
        }
    }
}
