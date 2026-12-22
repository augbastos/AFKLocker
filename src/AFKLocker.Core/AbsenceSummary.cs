using System;
using System.Collections.Generic;

namespace AFKLocker.Core
{
    /// <summary>
    /// What the "I'm back" window says about the absence, counted from the
    /// events <see cref="DisplayBlanker"/> receives anyway. It decides nothing
    /// and lives only in memory. A line that cannot be known is left out.
    /// </summary>
    internal sealed class AbsenceSummary
    {
        /// <summary>
        /// How long the screens may be lit at either end of a locked stretch
        /// without it being a problem: going dark after the lock, and the person
        /// waking them to sign in.
        /// </summary>
        internal static readonly TimeSpan ComingAndGoing = TimeSpan.FromMinutes(2);

        /// <summary>
        /// No PC sleeps and wakes faster than this. Two resumes closer together
        /// are one, and a longer gap between two once-a-second ticks is sleep.
        /// </summary>
        internal static readonly TimeSpan ShortestSleep = TimeSpan.FromSeconds(10);

        private readonly Func<DateTime> _clock;
        private readonly DateTime _startedUtc;
        private bool _locked;
        private bool? _lit;              // null: Windows has not said yet
        private DateTime _settledUtc;    // until then, a lit screen is part of the lock
        private DateTime? _darkDueUtc;   // locked, and not dark yet
        private bool _sawDark;
        private DateTime? _relitUtc;     // the counted light-up that is still on
        private int _relights;
        private bool _maybeMore;
        private DateTime _resumedUtc;
        private int _sleeps;
        private DateTime _tickUtc;
        private bool _onBattery;
        private TimeSpan _batteryTime;

        public AbsenceSummary(Func<DateTime> clock)
        {
            _clock = clock;
            _startedUtc = _resumedUtc = _tickUtc = clock();
        }

        public void Locked()
        {
            if (_locked) return;
            _locked = true;
            _settledUtc = _clock() + ComingAndGoing;
            if (_lit == false) _sawDark = true;
            else _darkDueUtc = _settledUtc;
        }

        /// <summary>The light-up still on now is the person's own, if it is recent.</summary>
        public void Unlocked()
        {
            if (!_locked) return;
            _locked = false;
            DateTime now = _clock(); // starts near zero with Windows: never subtract from it alone
            if (_relitUtc.HasValue && now - _relitUtc.Value < ComingAndGoing) _relights--;
            if (_darkDueUtc <= now) _maybeMore = true;
            _relitUtc = _darkDueUtc = null;
        }

        /// <summary>Two settings report each change, so only a different state counts.</summary>
        public void Display(DisplayState state)
        {
            bool lit = state != DisplayState.Off;
            if (_lit == lit) return;
            bool relit = lit && _lit.HasValue;
            _lit = lit;
            if (!_locked) return;
            DateTime now = _clock();
            if (relit && now < _settledUtc)
            {
                _darkDueUtc = _settledUtc; // Windows lights a monitor for the lock screen
            }
            else if (relit)
            {
                _relights++;
                _relitUtc = now;
            }
            else if (!lit)
            {
                _sawDark = true;
                if (_darkDueUtc <= now) _maybeMore = true;
                _relitUtc = _darkDueUtc = null;
            }
        }

        public void Resumed()
        {
            DateTime now = _clock();
            if (now - _resumedUtc >= ShortestSleep) _sleeps++;
            _resumedUtc = now;
        }

        public void PowerSource(bool onBattery)
        {
            Tick();
            _onBattery = onBattery;
        }

        /// <summary>Adds up the time on battery, without the time asleep.</summary>
        public void Tick()
        {
            DateTime now = _clock();
            if (_onBattery && now - _tickUtc < ShortestSleep) _batteryTime += now - _tickUtc;
            _tickUtc = now;
        }

        /// <summary>The whole session so far. Meant to be read right after an unlock.</summary>
        public override string ToString()
        {
            var lines = new List<string> { "Away for " + Duration(_clock() - _startedUtc) + "." };
            if (_relights > 0)
                lines.Add("The screens lit up " + (_maybeMore ? "at least " : "") + Times(_relights) + " while the PC was locked.");
            else if (_sawDark && !_maybeMore)
                lines.Add("Windows reported the screens off while the PC was locked.");
            lines.Add(_sleeps > 0 ? "The PC slept " + Times(_sleeps) + "." : "Windows reported no sleep.");
            if (_batteryTime > TimeSpan.Zero) lines.Add("It ran on battery for " + Duration(_batteryTime) + ".");
            return string.Join("\r\n", lines);
        }

        private static string Times(int count)
        {
            return count == 1 ? "1 time" : count + " times";
        }

        private static string Duration(TimeSpan time)
        {
            if (time < TimeSpan.FromMinutes(1)) return "less than a minute";
            int hours = (int)time.TotalHours;
            return (hours > 0 ? hours + " h " : "") + time.Minutes + " min";
        }
    }
}
