using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

[assembly: InternalsVisibleTo("AFKLocker.Tests")]

namespace AFKLocker.Core
{
    /// <summary>
    /// Writes the AFKSwitch presence state (spec/presence.md, version 2) so the
    /// Switch knows the user is away. It never locks or unlocks because of the
    /// state it reads, and it leaves any state it cannot judge untouched.
    /// </summary>
    public sealed class AfkSwitchSignal : IPresenceSignal
    {
        private const string StateFileName = "state.json";
        private const string LockFileName = "state.json.lock";
        private const string PresentFileName = "present";
        private const string StalledMessage =
            "another change took over while this one was stalled; nothing was saved";

        private enum StateKind { Missing, Empty, Invalid, Future, Unreadable, Valid }

        private sealed class StateRead
        {
            public StateKind Kind;
            public string Status;
            public string Since;
            public string Context;
            public long Generation;
        }

        private readonly string _directory;
        private readonly TimeSpan _lockWait;
        private readonly object _sync = new object();
        // The absence a return ends: the one written here, or the one already there at the lock.
        private bool _wroteAway;
        private long _generationWritten;
        private string _sinceWritten;
        private string _contextFound;

        /// <summary>Test seam: runs once the new state is ready, just before it replaces the old one.</summary>
        internal Action BeforeReplaceForTest;

        public AfkSwitchSignal(string stateDirectory)
            : this(stateDirectory, TimeSpan.FromSeconds(6))
        {
        }

        internal AfkSwitchSignal(string stateDirectory, TimeSpan lockWait)
        {
            _directory = stateDirectory;
            _lockWait = lockWait;
        }

        private static readonly object SharedSync = new object();
        private static AfkSwitchSignal _shared;

        /// <summary>
        /// One instance per process: a newer AFK session that replaces an older
        /// one (the lid closing again) keeps the claim that AFKLocker wrote
        /// "away", so the later "I'm back" can still undo it.
        /// </summary>
        public static AfkSwitchSignal ForCurrentUser()
        {
            string directory = ResolveStateDirectory(Environment.GetEnvironmentVariable);
            lock (SharedSync)
            {
                if (_shared == null || !string.Equals(_shared._directory, directory, StringComparison.OrdinalIgnoreCase))
                    _shared = new AfkSwitchSignal(directory);
                return _shared;
            }
        }

        public bool WroteAway
        {
            get { lock (_sync) { return _wroteAway; } }
        }

        /// <summary>Takes no lock: it runs once a second on the UI thread, and Away() may be waiting for one.</summary>
        public DateTime? BackSinceUtc()
        {
            StateRead state = ReadStateSafely();
            DateTimeOffset since;
            // "since" only moves when the status does, so here it is the moment of the return.
            return state.Kind == StateKind.Valid && state.Status == "available"
                && DateTimeOffset.TryParse(state.Since, CultureInfo.InvariantCulture, DateTimeStyles.None, out since)
                ? since.UtcDateTime : (DateTime?)null;
        }

        // ------------------------------------------------------------ folder --

        /// <summary>The folder the spec's "The state directory" picks, or null when none is usable.</summary>
        public static string ResolveStateDirectory(Func<string, string> environment)
        {
            string explicitDir = environment("AFKSWITCH_STATE_DIR");
            if (!string.IsNullOrEmpty(explicitDir))
            {
                string trimmed = explicitDir.TrimEnd('/', '\\');
                // A root or a bare drive trims to nothing or to "C:".
                if (trimmed.Length == 0 || !IsAbsolute(trimmed) || IsBareDrive(trimmed)) return null;
                return trimmed;
            }

            if (environment("OS") == "Windows_NT")
            {
                string profile = environment("USERPROFILE");
                if (IsAbsolute(profile)) return UnderHome(profile);
            }

            string home = environment("HOME");
            return IsAbsolute(home) ? UnderHome(home) : null;
        }

        private static bool IsAbsolute(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path[0] == '/' || path[0] == '\\') return true;
            return path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':'
                && (path[2] == '/' || path[2] == '\\');
        }

        private static bool IsBareDrive(string path)
        {
            return path.Length == 2 && char.IsLetter(path[0]) && path[1] == ':';
        }

        private static string UnderHome(string home)
        {
            string trimmed = home.TrimEnd('/', '\\');
            char separator = home.IndexOf('\\') >= 0 ? '\\' : '/';
            return trimmed + separator + ".afkswitch";
        }

        // ------------------------------------------------------------ public --

        public PresenceSignalResult Away()
        {
            lock (_sync)
            {
                try
                {
                    return AwayCore();
                }
                catch (Exception ex)
                {
                    return Result(PresenceSignalOutcome.Failed, ex.Message);
                }
            }
        }

        public PresenceSignalResult Back()
        {
            lock (_sync)
            {
                try
                {
                    return BackCore();
                }
                catch (Exception ex)
                {
                    return Result(PresenceSignalOutcome.Failed, ex.Message);
                }
            }
        }

        private static PresenceSignalResult Result(PresenceSignalOutcome outcome, string detail)
        {
            return new PresenceSignalResult(outcome, detail);
        }

        // -------------------------------------------------------------- flow --

        private PresenceSignalResult AwayCore()
        {
            if (_directory == null)
                return Result(PresenceSignalOutcome.NotInstalled, "no AFKSwitch folder could be resolved");
            if (!Directory.Exists(_directory))
                return Result(PresenceSignalOutcome.NotInstalled, "AFKSwitch is not used on this machine");

            string token;
            PresenceSignalResult lockFailure = TakeLock(out token);
            if (lockFailure != null) return lockFailure;

            try
            {
                StateRead state = ReadState();
                switch (state.Kind)
                {
                    case StateKind.Valid:
                        if (state.Status == "afk")
                        {
                            FollowDisk(token);
                            // Whoever marked it, "I'm back" ends the absence the PC was locked with.
                            Claim(state.Generation, state.Since, state.Context);
                            return Result(PresenceSignalOutcome.Unchanged, "an absence is already recorded; left as it is");
                        }
                        break;
                    case StateKind.Missing:
                        break;
                    default:
                        return Result(PresenceSignalOutcome.Refused,
                            "the AFKSwitch state file is " + state.Kind.ToString().ToLowerInvariant() + "; left alone");
                }

                long generation = state.Kind == StateKind.Valid ? state.Generation + 1 : 1;
                string since = Now();
                PresenceSignalResult written = WriteState(token, "afk", since, generation);
                if (written.Outcome == PresenceSignalOutcome.Changed) Claim(generation, since, null);
                return written;
            }
            finally
            {
                ReleaseLock(token);
            }
        }

        private void Claim(long generation, string since, string context)
        {
            _wroteAway = true;
            _generationWritten = generation;
            _sinceWritten = since;
            _contextFound = context;
        }

        private PresenceSignalResult BackCore()
        {
            if (!_wroteAway)
                return Result(PresenceSignalOutcome.Unchanged, "AFKLocker did not mark you away");
            if (_directory == null || !Directory.Exists(_directory))
            {
                _wroteAway = false;
                return Result(PresenceSignalOutcome.Unchanged, "the AFKSwitch folder is gone");
            }

            string token;
            PresenceSignalResult lockFailure = TakeLock(out token);
            // A busy folder is transient: keep the claim so the caller can try again.
            if (lockFailure != null) return lockFailure;

            try
            {
                StateRead state = ReadState();
                // As transient as a busy folder: nothing says the absence is not ours.
                if (state.Kind == StateKind.Unreadable)
                    return Result(PresenceSignalOutcome.Failed, "the AFKSwitch state file could not be read");
                // since as well: generations start again when the file is deleted or repaired.
                if (state.Kind != StateKind.Valid || state.Status != "afk" || state.Context != _contextFound
                    || state.Generation != _generationWritten || state.Since != _sinceWritten)
                {
                    _wroteAway = false;
                    return Result(PresenceSignalOutcome.Unchanged,
                        "changed since the PC was locked; left alone");
                }

                PresenceSignalResult written = WriteState(token, "available", Now(), state.Generation + 1);
                if (written.Outcome == PresenceSignalOutcome.Changed) _wroteAway = false;
                return written;
            }
            finally
            {
                ReleaseLock(token);
            }
        }

        // -------------------------------------------------------------- lock --

        private PresenceSignalResult TakeLock(out string token)
        {
            token = Guid.NewGuid().ToString("N");
            string lockPath = Path.Combine(_directory, LockFileName);
            Stopwatch total = Stopwatch.StartNew();
            Stopwatch withoutLockFile = null;

            while (true)
            {
                try
                {
                    using (var stream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                    {
                        byte[] bytes = Encoding.ASCII.GetBytes(token);
                        stream.Write(bytes, 0, bytes.Length);
                    }
                    return null;
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }

                if (File.Exists(lockPath))
                {
                    withoutLockFile = null;
                }
                else
                {
                    if (withoutLockFile == null) withoutLockFile = Stopwatch.StartNew();
                    if (withoutLockFile.ElapsedMilliseconds >= 1000)
                        return Result(PresenceSignalOutcome.Failed, "the AFKSwitch folder cannot be written");
                }

                // shortcut: never breaks a dead lock (the Switch's own writers do); upgrade if users report AFKLocker giving up
                if (total.Elapsed >= _lockWait)
                    return Result(PresenceSignalOutcome.Failed, "another presence change is in progress");
                Thread.Sleep(50);
            }
        }

        private bool LockIsOurs(string token)
        {
            try
            {
                return ReadAllText(Path.Combine(_directory, LockFileName)) == token;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void ReleaseLock(string token)
        {
            string lockPath = Path.Combine(_directory, LockFileName);
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    if (!File.Exists(lockPath) || ReadAllText(lockPath) != token) return;
                    File.Delete(lockPath);
                    return;
                }
                catch (Exception)
                {
                }
                Thread.Sleep(10);
            }
        }

        private static string ReadAllText(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, false)))
            {
                return reader.ReadToEnd();
            }
        }

        // ------------------------------------------------------------- write --

        private static string Now()
        {
            return DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture) + "+00:00";
        }

        private PresenceSignalResult WriteState(string token, string status, string since, long generation)
        {
            string statePath = Path.Combine(_directory, StateFileName);
            string presentPath = Path.Combine(_directory, PresentFileName);

            if (status == "afk")
            {
                if (!LockIsOurs(token)) return Result(PresenceSignalOutcome.Failed, StalledMessage);
                try
                {
                    File.Delete(presentPath);
                }
                catch (Exception ex)
                {
                    return Result(PresenceSignalOutcome.Failed, "the present file could not be removed: " + ex.Message);
                }
            }

            if (!LockIsOurs(token)) return Result(PresenceSignalOutcome.Failed, StalledMessage);

            string json = string.Format(CultureInfo.InvariantCulture,
                "{{\"version\": 2, \"status\": \"{0}\", \"since\": \"{1}\", \"context\": null, \"generation\": {2}}}",
                status, since, generation);
            string tempPath = Path.Combine(_directory, string.Format(CultureInfo.InvariantCulture,
                "state.json.{0}-{1}.tmp", Process.GetCurrentProcess().Id, Guid.NewGuid().ToString("N").Substring(0, 8)));

            try
            {
                File.WriteAllBytes(tempPath, new UTF8Encoding(false).GetBytes(json));
                if (BeforeReplaceForTest != null) BeforeReplaceForTest();
                // Again here: writing the file can stall long enough for another writer to take over.
                if (!LockIsOurs(token)) throw new IOException(StalledMessage);
                AtomicFile.Replace(tempPath, statePath);
            }
            catch (Exception ex)
            {
                try { File.Delete(tempPath); } catch (Exception) { }
                FollowDisk(token);
                return Result(PresenceSignalOutcome.Failed, ex.Message);
            }

            string warning = null;
            StateRead back = ReadStateSafely();
            if (back.Kind == StateKind.Unreadable)
            {
                warning = "saved, but it could not be read back to check it";
            }
            else if (back.Kind != StateKind.Valid || back.Status != status
                || back.Generation != generation || back.Since != since || back.Context != null)
            {
                FollowDisk(token);
                return Result(PresenceSignalOutcome.Failed, "another writer changed it");
            }

            if (!LockIsOurs(token))
            {
                warning = Join(warning, "saved, but another change now holds the lock; the present file was left to it");
            }
            else
            {
                try
                {
                    SetPresent(status == "available");
                }
                catch (Exception ex)
                {
                    warning = Join(warning, "saved, but the present file could not be updated: " + ex.Message);
                }
            }

            string detail = (status == "afk" ? "marked away" : "marked back") + " (generation "
                + generation.ToString(CultureInfo.InvariantCulture) + ")";
            return Result(PresenceSignalOutcome.Changed, warning == null ? detail : detail + "; " + warning);
        }

        private static string Join(string first, string second)
        {
            return first == null ? second : first + "; " + second;
        }

        private void SetPresent(bool here)
        {
            string presentPath = Path.Combine(_directory, PresentFileName);
            if (here)
            {
                if (!File.Exists(presentPath)) File.WriteAllBytes(presentPath, new byte[0]);
            }
            else
            {
                File.Delete(presentPath);
            }
        }

        /// <summary>After a failed change, makes present match whatever is on disk (best effort).</summary>
        private void FollowDisk(string token)
        {
            try
            {
                if (!LockIsOurs(token)) return;
                StateRead disk = ReadStateSafely();
                if (disk.Kind == StateKind.Valid) SetPresent(disk.Status == "available");
                else if (disk.Kind == StateKind.Missing) SetPresent(false);
            }
            catch (Exception)
            {
            }
        }

        // -------------------------------------------------------------- read --

        private StateRead ReadStateSafely()
        {
            try
            {
                return ReadState();
            }
            catch (Exception)
            {
                return new StateRead { Kind = StateKind.Unreadable };
            }
        }

        private StateRead ReadState()
        {
            string statePath = Path.Combine(_directory, StateFileName);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!File.Exists(statePath)) return new StateRead { Kind = StateKind.Missing };
                    return Classify(ReadAllText(statePath));
                }
                catch (FileNotFoundException)
                {
                    return new StateRead { Kind = StateKind.Missing };
                }
                catch (DirectoryNotFoundException)
                {
                    return new StateRead { Kind = StateKind.Missing };
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
                Thread.Sleep(20);
            }
            return new StateRead { Kind = StateKind.Unreadable };
        }

        private static StateRead Classify(string text)
        {
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            if (string.IsNullOrWhiteSpace(text)) return new StateRead { Kind = StateKind.Empty };

            Dictionary<string, JsonScalar> obj = JsonScalar.ParseObject(text);
            if (obj == null) return Invalid();

            JsonScalar version;
            if (obj.TryGetValue("version", out version) && version.Kind == 'i'
                && ((version.Overflow && !version.Negative) || (!version.Overflow && version.Int > 2)))
                return new StateRead { Kind = StateKind.Future };

            JsonScalar status, since, context, generation;
            if (obj.Count != 5
                || !obj.TryGetValue("version", out version)
                || !obj.TryGetValue("status", out status)
                || !obj.TryGetValue("since", out since)
                || !obj.TryGetValue("context", out context)
                || !obj.TryGetValue("generation", out generation))
                return Invalid();

            if (version.Kind != 'i' || version.Overflow || version.Int != 2) return Invalid();
            if (status.Kind != 's' || (status.Text != "available" && status.Text != "afk")) return Invalid();
            if (since.Kind != 's' || !IsValidSince(since.Text)) return Invalid();
            if (context.Kind != 'n' && (context.Kind != 's' || !IsValidContext(context.Text))) return Invalid();
            if (status.Text == "available" && context.Kind != 'n') return Invalid();
            if (generation.Kind != 'i' || generation.Overflow || generation.Int < 1 || generation.Int == long.MaxValue)
                return Invalid();

            return new StateRead
            {
                Kind = StateKind.Valid,
                Status = status.Text,
                Since = since.Text,
                Context = context.Kind == 'n' ? null : context.Text,
                Generation = generation.Int
            };
        }

        private static StateRead Invalid()
        {
            return new StateRead { Kind = StateKind.Invalid };
        }

        private static bool IsValidContext(string text)
        {
            int codePoints = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return false;
                    i++;
                }
                else if (char.IsLowSurrogate(c))
                {
                    return false;
                }
                else if ((c < 0x20 && c != '\n' && c != '\t') || (c >= 0x7F && c <= 0x9F))
                {
                    return false;
                }
                codePoints++;
            }
            return codePoints <= 2048;
        }

        private static bool IsValidSince(string text)
        {
            // yyyy-MM-ddTHH:mm:ss[.f+](Z|+hh:mm|-hh:mm), ASCII digits only.
            int p = 0;
            int year, month, day, hour, minute, second;
            if (!Digits(text, ref p, 4, out year) || !Take(text, ref p, '-')
                || !Digits(text, ref p, 2, out month) || !Take(text, ref p, '-')
                || !Digits(text, ref p, 2, out day) || !Take(text, ref p, 'T')
                || !Digits(text, ref p, 2, out hour) || !Take(text, ref p, ':')
                || !Digits(text, ref p, 2, out minute) || !Take(text, ref p, ':')
                || !Digits(text, ref p, 2, out second))
                return false;

            if (p < text.Length && text[p] == '.')
            {
                p++;
                int start = p;
                while (p < text.Length && text[p] >= '0' && text[p] <= '9') p++;
                if (p == start) return false;
            }

            if (p < text.Length && text[p] == 'Z')
            {
                p++;
            }
            else
            {
                int offsetHour, offsetMinute;
                if (p >= text.Length || (text[p] != '+' && text[p] != '-')) return false;
                p++;
                if (!Digits(text, ref p, 2, out offsetHour) || !Take(text, ref p, ':')
                    || !Digits(text, ref p, 2, out offsetMinute))
                    return false;
                if (offsetHour > 23 || offsetMinute > 59) return false;
            }

            if (p != text.Length) return false;
            if (year < 1 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
            return hour <= 23 && minute <= 59 && second <= 59;
        }

        private static bool Take(string text, ref int p, char expected)
        {
            if (p >= text.Length || text[p] != expected) return false;
            p++;
            return true;
        }

        private static bool Digits(string text, ref int p, int count, out int value)
        {
            value = 0;
            if (p + count > text.Length) return false;
            for (int i = 0; i < count; i++)
            {
                char c = text[p + i];
                if (c < '0' || c > '9') return false;
                value = value * 10 + (c - '0');
            }
            p += count;
            return true;
        }

        // -------------------------------------------------------------- json --

        /// <summary>A value of the flat state object; nested values make the file invalid.</summary>
        private sealed class JsonScalar
        {
            public char Kind;       // s string, i integer, f other number, b boolean, n null
            public string Text;
            public long Int;
            public bool Overflow;
            public bool Negative;

            public static Dictionary<string, JsonScalar> ParseObject(string text)
            {
                int p = 0;
                var result = new Dictionary<string, JsonScalar>(StringComparer.Ordinal);
                SkipSpace(text, ref p);
                if (!Take(text, ref p, '{')) return null;
                SkipSpace(text, ref p);
                if (p < text.Length && text[p] == '}')
                {
                    p++;
                }
                else
                {
                    while (true)
                    {
                        SkipSpace(text, ref p);
                        string key;
                        if (!ParseString(text, ref p, out key)) return null;
                        SkipSpace(text, ref p);
                        if (!Take(text, ref p, ':')) return null;
                        SkipSpace(text, ref p);
                        JsonScalar value = ParseValue(text, ref p);
                        if (value == null || result.ContainsKey(key)) return null;
                        result[key] = value;
                        SkipSpace(text, ref p);
                        if (Take(text, ref p, ',')) continue;
                        if (Take(text, ref p, '}')) break;
                        return null;
                    }
                }
                SkipSpace(text, ref p);
                return p == text.Length ? result : null;
            }

            private static void SkipSpace(string text, ref int p)
            {
                while (p < text.Length && (text[p] == ' ' || text[p] == '\t' || text[p] == '\n' || text[p] == '\r')) p++;
            }

            private static JsonScalar ParseValue(string text, ref int p)
            {
                if (p >= text.Length) return null;
                char c = text[p];
                if (c == '"')
                {
                    string s;
                    return ParseString(text, ref p, out s) ? new JsonScalar { Kind = 's', Text = s } : null;
                }
                if (Literal(text, ref p, "null")) return new JsonScalar { Kind = 'n' };
                if (Literal(text, ref p, "true") || Literal(text, ref p, "false")) return new JsonScalar { Kind = 'b' };
                if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber(text, ref p);
                return null;
            }

            private static bool Literal(string text, ref int p, string word)
            {
                if (string.CompareOrdinal(text, p, word, 0, word.Length) != 0) return false;
                p += word.Length;
                return true;
            }

            private static JsonScalar ParseNumber(string text, ref int p)
            {
                int start = p;
                bool negative = Take(text, ref p, '-');
                int digitsStart = p;
                if (p < text.Length && text[p] == '0') p++;
                else while (p < text.Length && text[p] >= '0' && text[p] <= '9') p++;
                if (p == digitsStart) return null;

                bool integer = true;
                if (p < text.Length && text[p] == '.')
                {
                    integer = false;
                    p++;
                    int fraction = p;
                    while (p < text.Length && text[p] >= '0' && text[p] <= '9') p++;
                    if (p == fraction) return null;
                }
                if (p < text.Length && (text[p] == 'e' || text[p] == 'E'))
                {
                    integer = false;
                    p++;
                    if (p < text.Length && (text[p] == '+' || text[p] == '-')) p++;
                    int exponent = p;
                    while (p < text.Length && text[p] >= '0' && text[p] <= '9') p++;
                    if (p == exponent) return null;
                }

                if (!integer) return new JsonScalar { Kind = 'f' };
                long value;
                bool fits = long.TryParse(text.Substring(start, p - start), NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out value);
                return new JsonScalar { Kind = 'i', Int = value, Overflow = !fits, Negative = negative };
            }

            private static bool ParseString(string text, ref int p, out string value)
            {
                value = null;
                if (!Take(text, ref p, '"')) return false;
                var sb = new StringBuilder();
                while (p < text.Length)
                {
                    char c = text[p++];
                    if (c == '"')
                    {
                        value = sb.ToString();
                        return true;
                    }
                    if (c < 0x20) return false;
                    if (c != '\\')
                    {
                        sb.Append(c);
                        continue;
                    }
                    if (p >= text.Length) return false;
                    char e = text[p++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            int code;
                            if (p + 4 > text.Length || !int.TryParse(text.Substring(p, 4), NumberStyles.AllowHexSpecifier,
                                CultureInfo.InvariantCulture, out code) || text[p] == '+' || text[p] == '-')
                                return false;
                            sb.Append((char)code);
                            p += 4;
                            break;
                        default:
                            return false;
                    }
                }
                return false;
            }

            private static bool Take(string text, ref int p, char expected)
            {
                if (p >= text.Length || text[p] != expected) return false;
                p++;
                return true;
            }
        }
    }
}
