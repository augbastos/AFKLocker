using System;
using System.Collections.Generic;
using System.Text;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    /// <summary>
    /// Seeded random event sequences over the pure policy and its injectable
    /// clock. Each seed replays identically. The invariants are the ones the
    /// policy guarantees by design; a failure names the seed and the step so it
    /// can be replayed, and the invariant is not to be weakened to pass.
    /// </summary>
    internal static class PolicyRandomTests
    {
        private static readonly DateTime Epoch = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan Day = TimeSpan.FromHours(24);

        private sealed class Clock
        {
            public DateTime Now = Epoch;
        }

        private sealed class Run
        {
            public readonly int Seed;
            public readonly AfkMode Mode;
            public readonly Clock Clock = new Clock();
            public readonly DisplayBlankPolicy Policy;
            public readonly Random Random;
            public readonly List<string> Trail = new List<string>();

            public uint InputTick = 1000;
            public bool SimLocked = true;
            public bool StopSeen;
            public bool ReturnCalled;
            public bool PowerReleased;
            public LidState? LidReading;
            public bool LidOpened; // what the readings mean: the first one is never a transition
            public int BackoffSingles;
            public DateTime? LastBackoffSingle;
            public readonly List<DateTime> ReliteStarts = new List<DateTime>();
            public int Calls;
            public readonly Dictionary<BlankAction, int> Seen = new Dictionary<BlankAction, int>();

            public Run(int seed, AfkMode mode)
            {
                Seed = seed;
                Mode = mode;
                Random = new Random(seed * 2 + (mode == AfkMode.Protected ? 1 : 0));
                Clock c = Clock;
                Policy = new DisplayBlankPolicy(InputTick, mode, delegate { return c.Now; });
            }

            public void Fail(string invariant)
            {
                int from = Math.Max(0, Trail.Count - 12);
                var text = new StringBuilder();
                text.Append("INVARIANT VIOLATED: ").Append(invariant)
                    .Append(" | seed=").Append(Seed).Append(" mode=").Append(Mode)
                    .Append(" t=").Append((Clock.Now - Epoch).ToString()).Append(" last steps: ");
                for (int i = from; i < Trail.Count; i++) text.Append(Trail[i]).Append("; ");
                throw new AssertionException(text.ToString());
            }

            /// <summary>Calls one handler and checks every per-call invariant on the result.</summary>
            public BlankAction Do(string name, Func<BlankAction> call, bool reliteHandler)
            {
                Calls++;
                bool wasStopped = Policy.Stopped;
                bool inBurst = Clock.Now < Policy.BurstUntilUtc;
                BlankAction action = call();
                Trail.Add(name + "=" + action);
                int count;
                Seen.TryGetValue(action, out count);
                Seen[action] = count + 1;

                // After Stop every handler is a no-op.
                if (wasStopped && action != BlankAction.Nothing)
                    Fail("after Stop, " + name + " returned " + action);
                if (action == BlankAction.Stop && !Policy.Stopped)
                    Fail("Stop returned but the policy is not stopped");
                if (Policy.Stopped && !StopSeen)
                {
                    StopSeen = true;
                    // Protected AFK stops only through the explicit return.
                    if (Mode == AfkMode.Protected && name != "return")
                        Fail("protected AFK stopped through " + name);
                    if (action != BlankAction.Stop)
                        Fail("the policy stopped without returning Stop from " + name);
                }

                if (Mode == AfkMode.Standard && (action == BlankAction.ShowReturn || action == BlankAction.Relock))
                    Fail("standard AFK returned " + action + " from " + name);

                bool request = action == BlankAction.TurnOff || action == BlankAction.TurnOffOnce ||
                    action == BlankAction.TurnOn;
                if (request && !Policy.SessionLocked)
                    Fail(action + " from " + name + " while the session is unlocked");
                if (request && Policy.Stopped)
                    Fail(action + " from " + name + " on a stopped policy");

                if (action == BlankAction.Relock && Policy.SessionLocked)
                    Fail("Relock while the policy considers the session locked");
                if (action == BlankAction.Relock && Mode != AfkMode.Protected)
                    Fail("Relock outside protected AFK");

                if (action == BlankAction.ReleasePower || action == BlankAction.HoldPower)
                {
                    bool release = action == BlankAction.ReleasePower;
                    if (release == PowerReleased) Fail(action + " twice in a row: release and hold must alternate");
                    PowerReleased = release;
                }
                if (LidOpened && (action == BlankAction.TurnOff || action == BlankAction.TurnOffOnce))
                    Fail(action + " from " + name + " with the lid open");

                if (reliteHandler)
                {
                    // An out-of-burst TurnOffOnce can only come from the slow path:
                    // at most one per BackoffInterval.
                    if (action == BlankAction.TurnOffOnce && !inBurst)
                    {
                        if (LastBackoffSingle.HasValue &&
                            Clock.Now - LastBackoffSingle.Value < DisplayBlankPolicy.BackoffInterval)
                            Fail("two slow-path display-off requests " + (Clock.Now - LastBackoffSingle.Value) + " apart");
                        LastBackoffSingle = Clock.Now;
                        BackoffSingles++;
                    }
                    // An out-of-burst burst start from a relight spends the budget:
                    // MaxBursts + 1 of them inside one BurstWindow is impossible.
                    if (action == BlankAction.TurnOff && !inBurst)
                    {
                        ReliteStarts.Add(Clock.Now);
                        int n = DisplayBlankPolicy.MaxBursts + 1;
                        if (ReliteStarts.Count >= n &&
                            Clock.Now - ReliteStarts[ReliteStarts.Count - n] < DisplayBlankPolicy.BurstWindow)
                            Fail(n + " relight bursts inside " + DisplayBlankPolicy.BurstWindow);
                    }
                }
                return action;
            }
        }

        private static void Step(Run r)
        {
            Random rnd = r.Random;
            int roll = rnd.Next(100);
            Policy(r, roll);
        }

        private static void Policy(Run r, int roll)
        {
            DisplayBlankPolicy p = r.Policy;
            Random rnd = r.Random;
            if (roll < 14)
            {
                r.Do("tick", delegate { return p.HandleTick(rnd.Next(2) == 0); }, true);
            }
            else if (roll < 26)
            {
                DisplayState state = (DisplayState)rnd.Next(3);
                r.Do("display:" + state, delegate { return p.HandleDisplayState(state, r.SimLocked); }, true);
            }
            else if (roll < 38)
            {
                bool changed = rnd.Next(3) == 0;
                if (changed) r.InputTick += (uint)(1 + rnd.Next(5000));
                uint tick = r.InputTick;
                bool armed = p.InputArmed;
                r.Do("input" + (changed ? "*" : "") + (armed ? "+" : "-"), delegate { return p.HandleInput(tick, armed); }, false);
            }
            else if (roll < 48)
            {
                LidState lid = rnd.Next(2) == 0 ? LidState.Closed : LidState.Opened;
                if (r.LidReading.HasValue && r.LidReading != lid) r.LidOpened = lid == LidState.Opened;
                r.LidReading = lid;
                r.Do("lid:" + lid, delegate { return p.HandleLid(lid); }, false);
            }
            else if (roll < 55)
            {
                r.SimLocked = false;
                if (rnd.Next(3) == 0)
                    r.Do("lock-not-confirmed", delegate { return p.HandleLockNotConfirmed(); }, false);
                else
                    r.Do("unlock", delegate { return p.HandleUnlocked(); }, false);
            }
            else if (roll < 63)
            {
                r.SimLocked = true;
                r.Do("lock", delegate { return p.HandleLocked(); }, false);
            }
            else if (roll < 72)
            {
                r.Do("topology", delegate { return p.HandleTopologyChange(); }, true);
            }
            else if (roll < 78)
            {
                r.Do("resume", delegate { return p.HandleResume(); }, true);
            }
            else if (roll < 88)
            {
                bool battery = rnd.Next(2) == 0;
                int percent = rnd.Next(-1, 101);
                r.Do("battery", delegate { return p.HandleBattery(battery, percent, 10); }, false);
            }
            else if (roll < 90 && r.Mode == AfkMode.Protected)
            {
                // The button is only reachable on a signed-in desktop; a rare event.
                if (!r.SimLocked && rnd.Next(4) == 0)
                {
                    r.ReturnCalled = true;
                    r.Do("return", delegate { return p.HandleReturn(); }, false);
                }
            }
            else
            {
                r.Do("tick", delegate { return p.HandleTick(true); }, true);
            }
        }

        private static TimeSpan NextGap(Random rnd)
        {
            int kind = rnd.Next(100);
            if (kind < 55) return TimeSpan.FromSeconds(1);                       // the tick cadence
            if (kind < 85) return TimeSpan.FromMilliseconds(rnd.Next(1, 3000));
            if (kind < 97) return TimeSpan.FromSeconds(rnd.Next(1, 600));
            return TimeSpan.FromMinutes(rnd.Next(1, 180));                       // long quiet spells and jumps
        }

        private static Run Simulate(int seed, AfkMode mode)
        {
            var run = new Run(seed, mode);
            run.Do("begin", delegate { return run.Policy.Begin(); }, false);
            while (run.Clock.Now - Epoch < Day)
            {
                run.Clock.Now += NextGap(run.Random);
                Step(run);
            }

            // The end state, checked once more: a stopped policy stays dead.
            if (run.Policy.Stopped)
            {
                run.Do("topology", delegate { return run.Policy.HandleTopologyChange(); }, true);
                run.Do("tick", delegate { return run.Policy.HandleTick(true); }, true);
                run.Do("resume", delegate { return run.Policy.HandleResume(); }, true);
            }
            return run;
        }

        /// <summary>Runs the 50 seeds and asserts the named actions were reached, so the
        /// invariants above are not passing over a sequence that never exercised them.</summary>
        private static void SimulateAll(AfkMode mode, params BlankAction[] mustSee)
        {
            var total = new Dictionary<BlankAction, int>();
            for (int seed = 1; seed <= 50; seed++)
            {
                foreach (KeyValuePair<BlankAction, int> kv in Simulate(seed, mode).Seen)
                {
                    int count;
                    total.TryGetValue(kv.Key, out count);
                    total[kv.Key] = count + kv.Value;
                }
            }
            foreach (BlankAction action in mustSee)
            {
                int count;
                total.TryGetValue(action, out count);
                Assert.True(count > 0, mode + " mode never reached " + action + " in 50 seeds");
            }
        }

        [Test("random 24-hour event sequences, seeds 1..50, standard mode: every policy invariant holds")]
        private static void RandomStandard()
        {
            // Standard runs stop early, too early to see HoldPower; protected covers it.
            SimulateAll(AfkMode.Standard, BlankAction.Stop, BlankAction.ReleasePower, BlankAction.TurnOff,
                BlankAction.TurnOffOnce);
        }

        [Test("random 24-hour event sequences, seeds 1..50, protected mode: every policy invariant holds")]
        private static void RandomProtected()
        {
            SimulateAll(AfkMode.Protected, BlankAction.Stop, BlankAction.ReleasePower, BlankAction.HoldPower,
                BlankAction.TurnOff, BlankAction.TurnOffOnce, BlankAction.ShowReturn, BlankAction.Relock);
        }

        [Test("the random runs are reproducible: the same seed gives the same trail")]
        private static void SeedsReplay()
        {
            for (int seed = 1; seed <= 5; seed++)
            {
                foreach (AfkMode mode in new[] { AfkMode.Standard, AfkMode.Protected })
                {
                    var a = new Run(seed, mode);
                    var b = new Run(seed, mode);
                    foreach (Run r in new[] { a, b })
                    {
                        r.Do("begin", delegate { return r.Policy.Begin(); }, false);
                        for (int i = 0; i < 2000; i++)
                        {
                            r.Clock.Now += NextGap(r.Random);
                            Step(r);
                        }
                    }
                    Assert.Equal(string.Join("|", a.Trail.ToArray()), string.Join("|", b.Trail.ToArray()),
                        "same trail for seed " + seed + " " + mode);
                }
            }
        }

        [Test("a relight storm after the burst budget is spent stays bounded, never one request per second")]
        private static void RelightStormIsBounded()
        {
            for (int seed = 1; seed <= 50; seed++)
            {
                foreach (AfkMode mode in new[] { AfkMode.Standard, AfkMode.Protected })
                {
                    var clock = new Clock();
                    var policy = new DisplayBlankPolicy(1000, mode, delegate { return clock.Now; });
                    var rnd = new Random(seed);
                    int requests = 0;
                    int calls = 0;
                    const int StormSeconds = 3600;

                    if (policy.Begin() == BlankAction.TurnOff) requests++;
                    for (int s = 0; s < StormSeconds; s++)
                    {
                        clock.Now += TimeSpan.FromSeconds(1);
                        // The monitor relights every second, reported by an event, a tick or both.
                        BlankAction a = rnd.Next(2) == 0
                            ? policy.HandleDisplayState(DisplayState.On, true)
                            : policy.HandleTick(true);
                        calls++;
                        if (a == BlankAction.TurnOff || a == BlankAction.TurnOffOnce) requests++;
                        if (rnd.Next(3) == 0)
                        {
                            a = policy.HandleTopologyChange();
                            calls++;
                            if (a == BlankAction.TurnOff || a == BlankAction.TurnOffOnce) requests++;
                        }
                    }

                    // At most MaxBursts bursts (the first from Begin), each of BurstDuration
                    // answering every call, then one request per BackoffInterval.
                    int perBurstCalls = (int)DisplayBlankPolicy.BurstDuration.TotalSeconds * 2 + 2;
                    int bound = (DisplayBlankPolicy.MaxBursts + 1) * perBurstCalls
                        + StormSeconds / (int)DisplayBlankPolicy.BackoffInterval.TotalSeconds + 2;
                    Assert.True(requests <= bound,
                        "seed " + seed + " " + mode + ": " + requests + " display-off requests in " + calls
                        + " relight calls over " + StormSeconds + " s exceeds the bound " + bound);
                    Assert.True(requests * 10 < calls,
                        "seed " + seed + " " + mode + ": requests are not a small fraction of relights (" + requests + "/" + calls + ")");
                }
            }
        }
    }
}
