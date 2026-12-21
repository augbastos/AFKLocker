using System;

namespace AFKLocker.Core
{
    /// <summary>What ends an AFK session.</summary>
    public enum AfkMode
    {
        /// <summary>Keyboard or mouse input, or unlocking, ends AFK. The default.</summary>
        Standard,

        /// <summary>
        /// Only an explicit return after Windows sign-in ends AFK: the "I'm back"
        /// button, or marking yourself back in the other product. Input, opening
        /// the lid and unlocking (including a remote unlock) do not.
        /// </summary>
        Protected
    }

    public enum PresenceSignalOutcome
    {
        /// <summary>The presence state was written.</summary>
        Changed,

        /// <summary>Nothing needed writing, or the state changed since and was left alone.</summary>
        Unchanged,

        /// <summary>The other product's state folder does not exist on this machine.</summary>
        NotInstalled,

        /// <summary>The state on disk could not be judged safe to change, so it was not touched.</summary>
        Refused,

        /// <summary>The change was attempted and did not complete; the last valid state is kept.</summary>
        Failed
    }

    public sealed class PresenceSignalResult
    {
        public PresenceSignalResult(PresenceSignalOutcome outcome, string detail)
        {
            Outcome = outcome;
            Detail = detail;
        }

        public PresenceSignalOutcome Outcome { get; private set; }

        /// <summary>One sentence for diagnostics. Never contains the user's note.</summary>
        public string Detail { get; private set; }
    }

    /// <summary>
    /// Tells another product that the user is away or back. What it reads there
    /// never locks or unlocks anything; the one thing it can do is stand in for
    /// "I'm back" on an unlocked session. Implementations never throw.
    /// </summary>
    public interface IPresenceSignal
    {
        /// <summary>
        /// Marks the user away. Called once, after Windows confirmed the lock.
        /// Leaves an absence that is already recorded (and its note) alone.
        /// </summary>
        PresenceSignalResult Away();

        /// <summary>
        /// Marks the user back, only if the state is still exactly the absence
        /// that <see cref="Away"/> wrote. A later manual change is preserved.
        /// </summary>
        PresenceSignalResult Back();

        /// <summary>True after Away() wrote an absence that Back() has not answered.</summary>
        bool WroteAway { get; }

        /// <summary>What the other product shows now: away, not away, or null when it cannot be told.</summary>
        bool? ShowsAway();
    }

    /// <summary>The default: the integration is switched off.</summary>
    public sealed class NoPresenceSignal : IPresenceSignal
    {
        public PresenceSignalResult Away()
        {
            return new PresenceSignalResult(PresenceSignalOutcome.Unchanged, "presence signalling is off");
        }

        public PresenceSignalResult Back()
        {
            return new PresenceSignalResult(PresenceSignalOutcome.Unchanged, "presence signalling is off");
        }

        public bool WroteAway
        {
            get { return false; }
        }

        public bool? ShowsAway()
        {
            return null;
        }
    }
}
