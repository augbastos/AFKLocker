using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AFKLocker.Tests
{
    /// <summary>Marks a parameterless static method as a test.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class TestAttribute : Attribute
    {
        public string Description { get; private set; }

        public TestAttribute(string description)
        {
            Description = description;
        }
    }

    internal sealed class AssertionException : Exception
    {
        public AssertionException(string message) : base(message) { }
    }

    /// <summary>Assertions used by the test suite.</summary>
    internal static class Assert
    {
        public static void True(bool condition, string message)
        {
            if (!condition) throw new AssertionException("Expected true: " + message);
        }

        public static void False(bool condition, string message)
        {
            if (condition) throw new AssertionException("Expected false: " + message);
        }

        public static void Equal<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new AssertionException(string.Format(
                    "{0}\n      expected: {1}\n      actual:   {2}", message, expected, actual));
        }

        public static void NotNull(object value, string message)
        {
            if (value == null) throw new AssertionException("Expected not null: " + message);
        }

        public static void Null(object value, string message)
        {
            if (value != null) throw new AssertionException("Expected null: " + message);
        }

        public static TException Throws<TException>(Action action, string message)
            where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException expected)
            {
                return expected;
            }
            catch (Exception other)
            {
                throw new AssertionException(string.Format(
                    "{0}\n      expected {1}, got {2}: {3}",
                    message, typeof(TException).Name, other.GetType().Name, other.Message));
            }

            throw new AssertionException(string.Format(
                "{0}\n      expected {1}, but nothing was thrown", message, typeof(TException).Name));
        }
    }

    /// <summary>
    /// A deliberately small test runner.
    ///
    /// AFKLocker builds with the C# compiler that ships with Windows and has no
    /// package restore step, which keeps the build reproducible on any machine
    /// and on CI without a toolchain install. Pulling in a test framework would
    /// have meant adding one. For a project this size, reflection over
    /// [Test] methods is enough.
    /// </summary>
    internal static class TestRunner
    {
        private const uint SEM_FAILCRITICALERRORS = 0x0001;
        private const uint SEM_NOGPFAULTERRORBOX = 0x0002;

        [DllImport("kernel32.dll")]
        private static extern uint SetErrorMode(uint mode);

        private static Exception _escaped;

        internal static Exception Run(Action test)
        {
            Exception outer = _escaped;
            _escaped = null;
            try
            {
                test();
                return _escaped;
            }
            catch (Exception ex)
            {
                return _escaped ?? ex;
            }
            finally
            {
                _escaped = outer;
            }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, System.Threading.ThreadExceptionEventArgs e)
            {
                if (_escaped == null)
                    _escaped = new AssertionException("An exception escaped into the message loop: "
                        + e.Exception.GetType().Name + ": " + e.Exception.Message);
            };

            // Every test file lands in one folder, which goes when the run ends.
            string temp = Path.Combine(Path.GetTempPath(), "afklocker-run-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            Environment.SetEnvironmentVariable("TMP", temp);
            AppDomain.CurrentDomain.ProcessExit += delegate
            {
                // Tests that fake a crash leave a lock file open; a timer needs the second pass.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                try { Directory.Delete(temp, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            };

            bool verbose = args != null && args.Any(a =>
                string.Equals(a, "--verbose", StringComparison.OrdinalIgnoreCase));

            var tests = Assembly.GetExecutingAssembly()
                .GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                .Select(m => new
                {
                    Method = m,
                    Attribute = (TestAttribute)m.GetCustomAttributes(typeof(TestAttribute), false).FirstOrDefault()
                })
                .Where(x => x.Attribute != null)
                .OrderBy(x => x.Method.DeclaringType.Name, StringComparer.Ordinal)
                .ThenBy(x => x.Method.Name, StringComparer.Ordinal)
                .ToList();

            // --part=2/4 runs every fourth test, so parts can run side by side.
            string part = args == null ? null : args.FirstOrDefault(a => a.StartsWith("--part=", StringComparison.Ordinal));
            if (part != null)
            {
                int[] split = part.Substring(7).Split('/').Select(int.Parse).ToArray();
                tests = tests.Where((x, i) => i % split[1] == split[0] - 1).ToList();
            }

            if (tests.Count == 0)
            {
                Console.Error.WriteLine("No tests found.");
                return 1;
            }

            var stopwatch = Stopwatch.StartNew();
            var failures = new List<string>();
            string currentGroup = null;

            foreach (var test in tests)
            {
                string group = test.Method.DeclaringType.Name;
                if (group != currentGroup)
                {
                    Console.WriteLine();
                    Console.WriteLine(group);
                    currentGroup = group;
                }

                Exception failure = Run((Action)Delegate.CreateDelegate(typeof(Action), test.Method));
                if (failure == null)
                {
                    Console.WriteLine("  PASS  " + test.Attribute.Description);
                }
                else
                {
                    Console.WriteLine("  FAIL  " + test.Attribute.Description);
                    Console.WriteLine("        " + failure.Message.Replace("\n", "\n        "));
                    if (verbose) Console.WriteLine(failure.StackTrace);
                    failures.Add(group + "." + test.Method.Name);
                }
            }

            stopwatch.Stop();
            Console.WriteLine();
            if (failures.Count == 0)
            {
                Console.WriteLine(string.Format("All {0} tests passed ({1}ms).", tests.Count, stopwatch.ElapsedMilliseconds));
                return 0;
            }

            Console.WriteLine("FAILED:");
            foreach (string failure in failures)
                Console.WriteLine("  " + failure);
            return 1;
        }
    }
}
