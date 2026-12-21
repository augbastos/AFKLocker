// Display diagnostic: watches what Windows reports and writes it to one log file.
// Not part of the installed product. It never locks, never changes a display or
// a setting. Compiled by Observe-Displays.ps1 together with src/AFKLocker.Core,
// with the C# 5 compiler of the .NET Framework.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AFKLocker.Core;

namespace AFKLocker.Observe
{
    /// <summary>What Windows says at one instant.</summary>
    public struct Sample
    {
        public DateTime Utc;
        public bool? Locked;
        public int Monitors;
        /// <summary>Seconds since the last keyboard or mouse input; negative when unknown.</summary>
        public double IdleSeconds;
    }

    /// <summary>One line of the log: identical events of one second share it.</summary>
    public sealed class Row
    {
        public DateTime Utc;
        public string Event;
        public int Count = 1;
        public string Locked;
        public int Monitors;
        public string Input;
        // For the summary only; not written to the file.
        public bool Lit;
        public bool Topology;
        public bool MonitorsChanged;
        public bool Resume;

        public string ToCsv()
        {
            return string.Join(",", new[]
            {
                Utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), Event,
                Count.ToString(CultureInfo.InvariantCulture), Locked,
                Monitors.ToString(CultureInfo.InvariantCulture), Input
            });
        }
    }

    /// <summary>Running total of one kind of event.</summary>
    public sealed class Tally
    {
        public int Count;
        public DateTime? LastUtc;

        internal void Add(int count, DateTime utc)
        {
            Count += count;
            LastUtc = utc;
        }
    }

    /// <summary>
    /// The decisions: what is worth a line, how lines collapse, what the summary
    /// counts and which guided step was seen. Pure: no Windows calls, no clock.
    /// </summary>
    public sealed class ObservationCore
    {
        public const string FreshInput = "0-2";
        private const string UnknownInput = "unknown";

        public static readonly string[] Steps =
        {
            "Press Win+L and keep your hands off the PC for more than 1 minute.",
            "Still locked, connect with your remote program and move the mouse (skip if none).",
            "Stay locked until the screen goes dark, then move the mouse.",
            "Unplug the external monitor, wait 10 seconds, plug it back.",
            "Close the laptop lid, wait 10 seconds, open it (skip if no lid)."
        };

        private readonly Action<Row> _write;
        private readonly List<Row> _pending = new List<Row>();
        private readonly DateTime _started;
        private readonly bool[] _done = new bool[Steps.Length];

        private DisplayState? _display;
        private LidState? _lid;
        private int? _power;
        private string _battery;
        private int _topologyMonitors;
        private int _lowestMonitors;
        private DateTime? _lockedSince;
        private bool _monitorRemoved;
        private bool _lidClosed;

        public readonly Tally LitFresh = new Tally();
        public readonly Tally LitAlone = new Tally();
        public readonly Tally LitLockUnknown = new Tally();
        public readonly Tally LitInputUnknown = new Tally();
        public readonly Tally Topology = new Tally();
        public readonly Tally TopologyLocked = new Tally();
        public readonly Tally MonitorCountChanges = new Tally();
        public readonly Tally Resumes = new Tally();

        public ObservationCore(Sample start, Action<Row> write)
        {
            _write = write;
            _started = start.Utc;
            _topologyMonitors = start.Monitors;
            _lowestMonitors = start.Monitors;
            Add("observation started", start);
        }

        public bool StepDone(int index)
        {
            return _done[index];
        }

        public static string InputBucket(double idleSeconds)
        {
            if (idleSeconds < 0) return UnknownInput;
            double whole = Math.Floor(idleSeconds);
            if (whole <= 2) return FreshInput;
            return whole <= 60 ? "3-60" : ">60";
        }

        public static string BatteryBucket(int percent)
        {
            if (percent < 0 || percent > 100) return "unknown";
            if (percent <= 20) return "0-20";
            int high = (percent + 19) / 20 * 20;
            return (high - 19).ToString(CultureInfo.InvariantCulture) + "-" +
                high.ToString(CultureInfo.InvariantCulture);
        }

        public static string PowerName(int source)
        {
            if (source == 0) return "AC";
            if (source == 1) return "battery";
            return source == 2 ? "UPS" : "unknown";
        }

        // Windows sends the current value of each setting when it is registered:
        // the first one is the starting point, not something that happened.
        // Display state arrives under two GUIDs, so repeats are dropped.

        public void Display(DisplayState state, Sample now)
        {
            DisplayState? before = _display;
            if (before == state) return;
            _display = state;
            Row row = Make("display " + state.ToString().ToLowerInvariant() +
                (before == null ? " (at start)" : ""), now);
            row.Lit = before == DisplayState.Off;
            Add(row);
            // Step 3 is the whole cycle: it was seen going dark, then lighting.
            if (row.Lit && now.Locked == true) _done[2] = true;
        }

        public void Lid(LidState state, Sample now)
        {
            LidState? before = _lid;
            if (before == state) return;
            _lid = state;
            Add("lid " + (state == LidState.Closed ? "closed" : "opened") +
                (before == null ? " (at start)" : ""), now);
            if (before == null) return;
            if (state == LidState.Closed) _lidClosed = true;
            else if (_lidClosed) _done[4] = true;
        }

        public void TopologyChange(Sample now)
        {
            Row row = Make("topology change", now);
            row.Topology = true;
            row.MonitorsChanged = now.Monitors != _topologyMonitors;
            _topologyMonitors = now.Monitors;
            Add(row);
            Tick(now);
        }

        public void Resume(Sample now)
        {
            Row row = Make("resume", now);
            row.Resume = true;
            Add(row);
        }

        public void Power(int source, Sample now)
        {
            if (_power == source) return;
            string suffix = _power == null ? " (at start)" : "";
            _power = source;
            Add("power source " + PowerName(source) + suffix, now);
        }

        public void Battery(int percent, Sample now)
        {
            string bucket = BatteryBucket(percent);
            if (_battery == bucket) return;
            string suffix = _battery == null ? " (at start)" : "";
            _battery = bucket;
            Add("battery " + bucket + "%" + suffix, now);
        }

        /// <summary>Called about once a second: writes finished seconds and watches the guided steps.</summary>
        public void Tick(Sample now)
        {
            if (_pending.Count > 0 && Second(now.Utc) != _pending[0].Utc) Flush();

            if (now.Locked != true) _lockedSince = null;
            else
            {
                if (_lockedSince == null) _lockedSince = now.Utc;
                string input = InputBucket(now.IdleSeconds);
                // The first seconds still carry the Win+L keys themselves.
                if (_done[0] && input == FreshInput && (now.Utc - _lockedSince.Value).TotalSeconds >= 5)
                    _done[1] = true;
                if (input == ">60") _done[0] = true;
            }

            if (now.Monitors < _lowestMonitors)
            {
                _lowestMonitors = now.Monitors;
                _monitorRemoved = true;
            }
            else if (_monitorRemoved && now.Monitors > _lowestMonitors) _done[3] = true;
        }

        public void Finish(Sample now)
        {
            Add("observation ended", now);
            Flush();
        }

        public void Flush()
        {
            foreach (Row row in _pending)
            {
                Count(row);
                _write(row);
            }
            _pending.Clear();
        }

        private void Count(Row row)
        {
            if (row.Lit)
            {
                if (row.Locked == "yes")
                {
                    Tally tally = row.Input == FreshInput ? LitFresh :
                        row.Input == UnknownInput ? LitInputUnknown : LitAlone;
                    tally.Add(row.Count, row.Utc);
                }
                else if (row.Locked == "unknown") LitLockUnknown.Add(row.Count, row.Utc);
            }
            // A storm of device notifications in one second is one change.
            if (row.Topology)
            {
                Topology.Add(1, row.Utc);
                if (row.Locked == "yes") TopologyLocked.Add(1, row.Utc);
                if (row.MonitorsChanged) MonitorCountChanges.Add(1, row.Utc);
            }
            if (row.Resume) Resumes.Add(1, row.Utc);
        }

        public string Summary(DateTime endUtc)
        {
            var text = new StringBuilder();
            TimeSpan length = endUtc - _started;
            text.AppendLine(string.Format(CultureInfo.InvariantCulture, "Observed for {0}h {1:00}m {2:00}s.",
                (int)length.TotalHours, length.Minutes, length.Seconds));
            int lit = LitFresh.Count + LitAlone.Count + LitInputUnknown.Count;
            text.AppendLine("A screen lit up while the session was locked: " + lit + " time(s)" +
                Last(Latest(Latest(LitFresh.LastUtc, LitAlone.LastUtc), LitInputUnknown.LastUtc)));
            text.AppendLine("  with fresh input (mouse or keys, a remote-control program counts too): " +
                LitFresh.Count);
            text.AppendLine("  with no fresh input (the monitor, Windows or another program): " + LitAlone.Count);
            if (LitInputUnknown.Count > 0)
                text.AppendLine("  where Windows would not say when the last input was: " + LitInputUnknown.Count);
            if (LitLockUnknown.Count > 0)
                text.AppendLine("A screen lit up while Windows would not say if it was locked: " +
                    LitLockUnknown.Count + Last(LitLockUnknown.LastUtc));
            text.AppendLine("Monitor or device changes: " + Topology.Count + " (" + TopologyLocked.Count +
                " while locked, " + MonitorCountChanges.Count + " changed the number of monitors)" +
                Last(Topology.LastUtc));
            text.AppendLine("Resumes from sleep: " + Resumes.Count + Last(Resumes.LastUtc));
            if (lit == 0)
                text.AppendLine("If you saw a monitor light up and nothing is counted here, look at the " +
                    "monitor changes: Windows may not report it as 'display on', or not notice it at all.");
            return text.ToString();
        }

        private static DateTime? Latest(DateTime? a, DateTime? b)
        {
            if (a == null) return b;
            return b != null && b > a ? b : a;
        }

        private static string Last(DateTime? utc)
        {
            return utc == null ? "" : ", last at " +
                utc.Value.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " local time";
        }

        private static DateTime Second(DateTime utc)
        {
            return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        }

        private Row Make(string name, Sample now)
        {
            return new Row
            {
                Utc = Second(now.Utc),
                Event = name,
                Locked = now.Locked == null ? "unknown" : now.Locked.Value ? "yes" : "no",
                Monitors = now.Monitors,
                Input = InputBucket(now.IdleSeconds)
            };
        }

        private void Add(string name, Sample now)
        {
            Add(Make(name, now));
        }

        private void Add(Row row)
        {
            if (_pending.Count > 0 && _pending[0].Utc != row.Utc) Flush();
            foreach (Row other in _pending)
            {
                if (other.Event != row.Event || other.Locked != row.Locked ||
                    other.Monitors != row.Monitors || other.Input != row.Input) continue;
                other.Count++;
                other.MonitorsChanged |= row.MonitorsChanged;
                return;
            }
            _pending.Add(row);
        }
    }

    /// <summary>The log file, never larger than its cap.</summary>
    public sealed class CappedLog
    {
        public const string Header = "utc,event,count,locked,monitors,seconds_since_input";
        public const string FullLine = "log full: nothing more is written";
        public const int DefaultMaxBytes = 1024 * 1024;

        private readonly Stream _stream;
        private readonly long _maxBytes;

        public CappedLog(Stream stream, long maxBytes)
        {
            _stream = stream;
            _maxBytes = maxBytes;
            Write(Header);
        }

        public bool Full { get; private set; }

        public void Write(string line)
        {
            if (Full) return;
            byte[] bytes = Encoding.ASCII.GetBytes(line + "\r\n");
            // Room is always kept for the line that says the log is full.
            if (_stream.Length + bytes.Length + FullLine.Length + 2 > _maxBytes)
            {
                Full = true;
                bytes = Encoding.ASCII.GetBytes(FullLine + "\r\n");
            }
            _stream.Write(bytes, 0, bytes.Length);
            _stream.Flush();
        }
    }

    /// <summary>Ctrl+C asks the loop to end, so the summary is still printed.</summary>
    public sealed class CancelRequest : IDisposable
    {
        private volatile bool _requested;

        public CancelRequest()
        {
            Console.CancelKeyPress += OnCancel;
        }

        public bool Requested
        {
            get { return _requested; }
        }

        private void OnCancel(object sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            _requested = true;
        }

        public void Dispose()
        {
            Console.CancelKeyPress -= OnCancel;
        }
    }

    /// <summary>Feeds <see cref="ObservationCore"/> from the real Windows notifications.</summary>
    public sealed class WindowsObserver : IDisplayEventSink
    {
        private readonly ISessionLockState _lockState = new WindowsSessionLockState();
        private readonly IUserInputMonitor _input = new WindowsUserInputMonitor();
        private ObservationCore _core;
        private Exception _failure;

        public static void Run(string logPath, double seconds, bool guided)
        {
            new WindowsObserver().Observe(logPath, seconds, guided);
        }

        private void Observe(string logPath, double seconds, bool guided)
        {
            // CreateNew: an existing file is never overwritten.
            using (var stream = new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var cancel = new CancelRequest())
            {
                var log = new CappedLog(stream, CappedLog.DefaultMaxBytes);
                Sample start = Now();
                _core = new ObservationCore(start, delegate(Row row)
                {
                    log.Write(row.ToCsv());
                    Console.WriteLine(row.ToCsv());
                });

                var window = new DisplayNotificationWindow(this);
                try
                {
                    if (!window.Start())
                        Console.WriteLine("Warning: Windows refused some notifications; the log may be incomplete.");
                    if (guided) PrintSteps();
                    var printed = new bool[ObservationCore.Steps.Length];
                    DateTime end = start.Utc.AddSeconds(seconds);
                    DateTime nextTick = start.Utc;
                    while (!cancel.Requested && _failure == null && DateTime.UtcNow < end)
                    {
                        Application.DoEvents();
                        if (DateTime.UtcNow >= nextTick)
                        {
                            nextTick = DateTime.UtcNow.AddSeconds(1);
                            _core.Tick(Now());
                        }
                        if (guided) ReportSteps(printed);
                        Thread.Sleep(100);
                    }
                }
                finally
                {
                    window.Stop();
                }

                Sample last = Now();
                _core.Finish(last);
                if (_failure != null) throw new InvalidOperationException("Observation failed.", _failure);
                Console.WriteLine();
                Console.Write(_core.Summary(last.Utc));
                if (guided) PrintResults();
                if (log.Full) Console.WriteLine("The log reached its size limit; the summary still counts everything.");
            }
        }

        private static void PrintSteps()
        {
            Console.WriteLine();
            Console.WriteLine("Do these by hand, in order. This program does none of them for you.");
            for (int i = 0; i < ObservationCore.Steps.Length; i++)
                Console.WriteLine("  [ ] " + (i + 1) + ". " + ObservationCore.Steps[i]);
            Console.WriteLine("Press Ctrl+C when you are done.");
            Console.WriteLine();
        }

        private void ReportSteps(bool[] printed)
        {
            for (int i = 0; i < printed.Length; i++)
            {
                if (printed[i] || !_core.StepDone(i)) continue;
                printed[i] = true;
                Console.WriteLine("  [x] " + (i + 1) + ". seen");
            }
        }

        private void PrintResults()
        {
            Console.WriteLine("Guided steps (Windows cannot tell who moved the mouse):");
            for (int i = 0; i < ObservationCore.Steps.Length; i++)
                Console.WriteLine((_core.StepDone(i) ? "  [x] " : "  [ ] ") + (i + 1) + ". " +
                    ObservationCore.Steps[i]);
        }

        private Sample Now()
        {
            uint tick = _input.LastInputTick;
            return new Sample
            {
                Utc = DateTime.UtcNow,
                Locked = _lockState.IsLocked(),
                Monitors = SystemInformation.MonitorCount,
                IdleSeconds = tick == 0 ? -1 : unchecked((uint)Environment.TickCount - tick) / 1000.0
            };
        }

        // An exception must not leave a window procedure: Windows Forms would
        // show a dialog. It ends the loop instead.
        private void Safely(Action<Sample> action)
        {
            try
            {
                action(Now());
            }
            catch (Exception ex)
            {
                _failure = ex;
            }
        }

        void IDisplayEventSink.OnDisplayState(DisplayState state)
        {
            Safely(delegate(Sample now) { _core.Display(state, now); });
        }

        void IDisplayEventSink.OnLid(LidState state)
        {
            Safely(delegate(Sample now) { _core.Lid(state, now); });
        }

        void IDisplayEventSink.OnTopologyChange()
        {
            Safely(delegate(Sample now) { _core.TopologyChange(now); });
        }

        void IDisplayEventSink.OnResume()
        {
            Safely(delegate(Sample now) { _core.Resume(now); });
        }

        void IDisplayEventSink.OnPowerSource(int source)
        {
            Safely(delegate(Sample now) { _core.Power(source, now); });
        }

        void IDisplayEventSink.OnBatteryPercent(int percent)
        {
            Safely(delegate(Sample now) { _core.Battery(percent, now); });
        }
    }
}
