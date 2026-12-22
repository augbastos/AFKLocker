using System;

namespace AFKLocker.Core.Diagnostics
{
    /// <summary>
    /// Watches for real lid movement and reports what Windows delivered.
    ///
    /// This is the one check that hardware has to answer. Everything else can be
    /// read from the system; whether closing this particular lid produces an
    /// event can only be found out by closing it.
    ///
    /// It never locks anything itself: no session locker is wired up, it only
    /// listens. A helper already running in Automatic mode is left alone and will
    /// lock on the same close, which the windows that start this test say.
    /// </summary>
    public sealed class LidDetectionTest
    {
        private readonly ILidEventProvider _provider;

        private bool _started;
        private bool _registered;
        private LidState? _position;

        public LidDetectionTest(ILidEventProvider provider)
        {
            if (provider == null) throw new ArgumentNullException("provider");
            _provider = provider;
        }

        /// <summary>True once a lid-closed event has been seen.</summary>
        public bool SawClose { get; private set; }

        /// <summary>True once a lid-opened event has been seen.</summary>
        public bool SawOpen { get; private set; }

        /// <summary>Number of lid movements. The position reported on registration is not one.</summary>
        public int EventCount { get; private set; }

        /// <summary>True when Windows accepted the registration at all.</summary>
        public bool Registered
        {
            get { return _registered; }
        }

        public event EventHandler Progress;

        /// <summary>
        /// Begins listening. Returns false when Windows refuses the
        /// registration, which is itself the answer: this machine cannot deliver
        /// lid events.
        /// </summary>
        public bool Start()
        {
            if (_started) return _registered;
            _started = true;

            _provider.LidStateChanged += OnLidStateChanged;
            _registered = _provider.Start();
            return _registered;
        }

        public void Stop()
        {
            if (!_started) return;
            _provider.LidStateChanged -= OnLidStateChanged;
            _provider.Stop();
            _started = false;
        }

        private void OnLidStateChanged(object sender, LidStateEventArgs e)
        {
            // Windows reports the current position as soon as we register, and may
            // repeat it. Only a change from the last reading is a movement.
            LidState? previous = _position;
            _position = e.State;
            if (previous == null || previous == e.State) return;

            EventCount++;
            if (e.State == LidState.Closed) SawClose = true;
            else SawOpen = true;

            EventHandler handler = Progress;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        /// <summary>Writes this result into a report, over whatever it said about the lid before.</summary>
        public void RecordIn(DiagnosticReport report)
        {
            report.Replace(new DiagnosticCheck("Lid detection", "lid.detection", "Physical lid test",
                Outcome, Detail));
            report.Fact("lidTest.result", Outcome.ToString());
            report.Fact("lidTest.sawClose", SawClose);
            report.Fact("lidTest.sawOpen", SawOpen);
        }

        public CheckOutcome Outcome
        {
            get
            {
                if (!_registered) return CheckOutcome.Fail;
                if (SawClose && SawOpen) return CheckOutcome.Pass;
                if (SawClose || SawOpen) return CheckOutcome.Warning;
                return CheckOutcome.Fail;
            }
        }

        public string Detail
        {
            get
            {
                if (!_registered)
                    return "Windows refused to report lid state on this machine, so automatic "
                           + "lock cannot work here.";

                if (SawClose && SawOpen)
                    return "Both a close and an open event were received. Automatic lock will work "
                           + "on this machine.";

                if (SawClose)
                    return "A close event was received, but no open event. Automatic lock should "
                           + "work; the open event is not required for locking.";

                if (SawOpen)
                    return "Only an open event was received. Windows reports this lid, but the "
                           + "close was not seen - try the test again and hold the lid shut a moment.";

                if (_position != null)
                    return "No lid events arrived: Windows reported the lid's position, but it never "
                           + "changed. Run the test again, close the lid, wait a moment and open it.";

                return "No lid events arrived. On a laptop this usually means the ACPI Lid device "
                       + "is disabled in Device Manager; on a desktop it is expected.";
            }
        }
    }
}
