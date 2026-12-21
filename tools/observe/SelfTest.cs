// Made-up events through the pure part of the observer. No Windows calls.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AFKLocker.Core;

namespace AFKLocker.Observe
{
    public static class SelfTest
    {
        private static int _failed;
        private static int _checks;

        private static readonly DateTime T0 = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static Sample At(double second, bool? locked, int monitors, double idle)
        {
            return new Sample
            {
                Utc = T0.AddSeconds(second), Locked = locked, Monitors = monitors, IdleSeconds = idle
            };
        }

        private static void Check(string name, object expected, object actual)
        {
            _checks++;
            if (object.Equals(expected, actual)) return;
            _failed++;
            Console.WriteLine("FAIL " + name + ": expected " + expected + ", got " + actual);
        }

        /// <summary>Returns the number of failed checks.</summary>
        public static int Run()
        {
            _failed = 0;
            _checks = 0;
            Buckets();
            Baseline();
            Lighting();
            Collapse();
            Guided();
            Cap();
            Console.WriteLine("Self-test: " + _checks + " checks, " + _failed + " failed.");
            return _failed;
        }

        private static void Buckets()
        {
            double[] idle = { -1, 0, 2.9, 3, 60.9, 61, 100000 };
            Check("input buckets", "unknown,0-2,0-2,3-60,3-60,>60,>60",
                string.Join(",", idle.Select(ObservationCore.InputBucket).ToArray()));
            int[] percent = { -1, 0, 20, 21, 40, 41, 80, 81, 100, 255 };
            Check("battery buckets", "unknown,0-20,0-20,21-40,21-40,41-60,61-80,81-100,81-100,unknown",
                string.Join(",", percent.Select(ObservationCore.BatteryBucket).ToArray()));
        }

        private static void Baseline()
        {
            var rows = new List<Row>();
            var core = new ObservationCore(At(0, false, 2, 0), rows.Add);
            core.Display(DisplayState.On, At(0.1, false, 2, 0));
            core.Display(DisplayState.On, At(0.2, false, 2, 0)); // second GUID
            core.Lid(LidState.Opened, At(0.3, false, 2, 0));
            core.Power(0, At(0.4, false, 2, 0));
            core.Battery(99, At(0.5, false, 2, 0));
            core.Battery(98, At(5, false, 2, 0));
            core.Flush();
            Check("baseline rows",
                "observation started|display on (at start)|lid opened (at start)|" +
                "power source AC (at start)|battery 81-100% (at start)",
                string.Join("|", rows.Select(r => r.Event).ToArray()));
            Check("csv line", "2030-01-01T00:00:00Z,display on (at start),1,no,2,0-2", rows[1].ToCsv());
            Check("baseline is not lit", 0, core.LitFresh.Count + core.LitAlone.Count);
        }

        private static void Lighting()
        {
            var core = new ObservationCore(At(0, false, 2, 0), delegate { });
            core.Display(DisplayState.On, At(0, false, 2, 0));
            core.Display(DisplayState.Off, At(10, true, 2, 9));
            core.Display(DisplayState.On, At(100, true, 2, 99));   // alone
            core.Display(DisplayState.Off, At(110, true, 2, 109));
            core.Display(DisplayState.On, At(200, true, 2, 0.5));  // input
            core.Display(DisplayState.Dimmed, At(210, true, 2, 10));
            core.Display(DisplayState.On, At(211, true, 2, 11));   // dimmed was already lit
            core.Display(DisplayState.Off, At(220, null, 2, 20));
            core.Display(DisplayState.On, At(230, null, 2, 30));
            core.Display(DisplayState.Off, At(240, false, 2, 40));
            core.Display(DisplayState.On, At(250, false, 2, 0));   // unlocked: not counted
            core.Display(DisplayState.Off, At(260, true, 2, 9));
            core.Display(DisplayState.On, At(270, true, 2, -1));   // input time unknown
            core.TopologyChange(At(300, true, 1, 200));
            core.TopologyChange(At(310, false, 1, 0));
            core.Resume(At(400, true, 1, 300));
            core.Finish(At(3725, false, 1, 0));
            Check("lit alone", 1, core.LitAlone.Count);
            Check("lit with input", 1, core.LitFresh.Count);
            Check("lit, lock unknown", 1, core.LitLockUnknown.Count);
            Check("unknown input is not 'by itself'", 1, core.LitInputUnknown.Count);
            Check("topology", 2, core.Topology.Count);
            Check("topology locked", 1, core.TopologyLocked.Count);
            Check("monitor count changes", 1, core.MonitorCountChanges.Count);
            Check("resumes", 1, core.Resumes.Count);
            string summary = core.Summary(T0.AddSeconds(3725));
            Check("summary length", true, summary.StartsWith("Observed for 1h 02m 05s."));
            Check("summary lit", true, summary.Contains("locked: 3 time(s), last at "));
        }

        private static void Collapse()
        {
            var rows = new List<Row>();
            var core = new ObservationCore(At(0, true, 1, 100), rows.Add);
            for (int i = 0; i < 50; i++)
            {
                core.TopologyChange(At(5 + i * 0.01, true, 1, 100));
                core.Resume(At(5 + i * 0.01, true, 1, 100)); // interleaved
            }
            core.TopologyChange(At(6, true, 1, 100));
            core.Tick(At(8, true, 1, 100));
            Check("collapsed rows", 4, rows.Count);
            Check("collapsed count", 50, rows.Count > 1 ? rows[1].Count : 0);
            Check("a storm is one change", 2, core.Topology.Count);
        }

        private static void Guided()
        {
            var core = new ObservationCore(At(0, false, 2, 0), delegate { });
            core.Display(DisplayState.On, At(0, false, 2, 0));
            core.Lid(LidState.Opened, At(0, false, 2, 0));
            core.Tick(At(1, true, 2, 0));
            core.Tick(At(8, true, 2, 0));
            Check("Win+L keys are not remote input", false, core.StepDone(1));
            core.Tick(At(80, true, 2, 72));
            Check("step 1", true, core.StepDone(0));
            core.Tick(At(90, true, 2, 0));
            Check("step 2", true, core.StepDone(1));
            core.Display(DisplayState.Off, At(92, false, 2, 0));
            core.Display(DisplayState.On, At(94, false, 2, 0));
            Check("step 3 needs the lock", false, core.StepDone(2));
            core.Display(DisplayState.Off, At(100, true, 2, 10));
            Check("step 3 needs the light", false, core.StepDone(2));
            core.Display(DisplayState.On, At(110, true, 2, 0));
            Check("step 3", true, core.StepDone(2));
            core.TopologyChange(At(120, false, 1, 0));
            Check("step 4 needs the replug", false, core.StepDone(3));
            core.TopologyChange(At(130, false, 2, 0));
            Check("step 4", true, core.StepDone(3));
            core.Lid(LidState.Closed, At(140, false, 2, 0));
            Check("step 5 needs the opening", false, core.StepDone(4));
            core.Lid(LidState.Opened, At(150, false, 2, 0));
            Check("step 5", true, core.StepDone(4));
            Check("at most 6 steps", true, ObservationCore.Steps.Length <= 6);
        }

        private static void Cap()
        {
            var stream = new MemoryStream();
            var log = new CappedLog(stream, 200);
            for (int i = 0; i < 100; i++) log.Write("2030-01-01T00:00:00Z,resume,1,no,1,0-2");
            string text = Encoding.ASCII.GetString(stream.ToArray());
            Check("cap respected", true, stream.Length <= 200);
            Check("cap announced once", true,
                log.Full && text.EndsWith(CappedLog.FullLine + "\r\n") &&
                text.IndexOf(CappedLog.FullLine) == text.LastIndexOf(CappedLog.FullLine));
            Check("header first", true, text.StartsWith(CappedLog.Header + "\r\n"));
        }
    }
}
