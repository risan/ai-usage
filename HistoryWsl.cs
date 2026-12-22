using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using System.Web.Script.Serialization;

namespace AiUsage
{
    internal static class WslHistory
    {
        private const string ResourceName = "wsl_history.py";
        private const string SnapshotName = "wsl-history.json";
        private const int ProbeTimeoutMs = 10000;
        private const int HistoryTimeoutMs = 180000;
        private const int MaxStdoutChars = 16 * 1024 * 1024;
        private const int MaxScriptBytes = 2 * 1024 * 1024;
        private const int MaxRows = 100000;
        private const int MaxNotes = 128;
        private const long MaxCounter = Int64.MaxValue;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly object Sync = new object();
        private static readonly ConditionalWeakTable<HistoryResult, object> AppendedResults =
            new ConditionalWeakTable<HistoryResult, object>();

        private enum Availability
        {
            Running,
            OptedOut,
            RegistryUnavailable,
            DefaultIsNotUbuntu,
            WslUnavailable,
            CouldNotCheckRunning,
            Stopped
        }

        private static readonly object ProbeLock = new object();
        private static DateTime probedUtc;
        private static Availability probed;

        private sealed class WslRow
        {
            public Usage Usage;
            public long UtcHour;
            public long HourWrites;
            public bool LongPrompt;
        }

        private sealed class Snapshot
        {
            public DateTime CapturedUtc;
            public List<WslRow> Rows;
            public Dictionary<string, string> Notes;
        }

        private sealed class CapturedOutput
        {
            public string Text;
            public bool TooLarge;
        }

        private sealed class CommandResult
        {
            public bool Started;
            public bool TimedOut;
            public bool TooLarge;
            public int ExitCode;
            public string Output;
        }

        private sealed class ParsedData
        {
            public List<WslRow> Rows;
            public Dictionary<string, string> Notes;
        }

        // This query never launches a distro. It only asks WSL which distros are already running.
        public static bool IsRunning()
        {
            return CheckAvailability() == Availability.Running;
        }

        public static void Append(HistoryResult result)
        {
            if (result == null)
                return;

            lock (Sync)
            {
                object marker;
                if (AppendedResults.TryGetValue(result, out marker))
                    return;
                AppendedResults.Add(result, new object());

                if (result.Rows == null)
                    result.Rows = new List<Usage>();
                if (result.Notes == null)
                    result.Notes = new Dictionary<string, string>(StringComparer.Ordinal);

                try
                {
                    Availability state = CheckAvailability();
                    if (state == Availability.OptedOut)
                    {
                        AddStatusNote(result, "WSL history is disabled by AIUSAGE_WSL=0.");
                        return;
                    }

                    if (state != Availability.Running)
                    {
                        UseSnapshot(result, AvailabilityMessage(state));
                        return;
                    }

                    byte[] script;
                    if (!TryReadEmbeddedScript(out script))
                    {
                        UseSnapshot(result, "The embedded WSL history script is unavailable or invalid.");
                        return;
                    }

                    string executable = WslExecutablePath();
                    if (executable == null)
                    {
                        UseSnapshot(result, "Windows could not locate wsl.exe; no Linux distro was started.");
                        return;
                    }

                    CommandResult command = RunCommand(executable, "--exec python3 -I -",
                        Encoding.UTF8, HistoryTimeoutMs, MaxStdoutChars, script);
                    if (!command.Started)
                    {
                        UseSnapshot(result, "Windows could not start the WSL history reader.");
                        return;
                    }
                    if (command.TimedOut)
                    {
                        UseSnapshot(result, "The WSL history read exceeded its three-minute limit.");
                        return;
                    }
                    if (command.TooLarge)
                    {
                        UseSnapshot(result, "The WSL history response exceeded the supported size.");
                        return;
                    }
                    if (command.ExitCode != 0)
                    {
                        UseSnapshot(result, "The WSL history reader could not complete successfully.");
                        return;
                    }

                    ParsedData data;
                    if (!TryParseData(command.Output, out data))
                    {
                        UseSnapshot(result, "The WSL history response was invalid.");
                        return;
                    }

                    DateTime capturedUtc = DateTime.UtcNow;
                    bool saved = SaveSnapshot(new Snapshot
                    {
                        CapturedUtc = capturedUtc,
                        Rows = data.Rows,
                        Notes = data.Notes
                    });
                    string status = "fresh; captured " + AgeText(TimeSpan.Zero) + ".";
                    if (!saved)
                        status += " The local fallback snapshot could not be saved.";
                    AddData(result, data, status, false);
                }
                catch (Exception)
                {
                    // Keep the history refresh usable when the WSL integration is unavailable.
                    UseSnapshot(result, "The WSL history read failed; no private process output was retained.");
                }
            }
        }

        // Quota and history reads start together and need the same answer.
        private static Availability CheckAvailability()
        {
            lock (ProbeLock)
            {
                if ((DateTime.UtcNow - probedUtc).Duration() > TimeSpan.FromSeconds(15))
                {
                    probed = ProbeAvailability();
                    probedUtc = DateTime.UtcNow;
                }
                return probed;
            }
        }

        private static Availability ProbeAvailability()
        {
            string optOut = Environment.GetEnvironmentVariable("AIUSAGE_WSL");
            if (String.Equals((optOut ?? String.Empty).Trim(), "0", StringComparison.OrdinalIgnoreCase))
                return Availability.OptedOut;

            string defaultDistro;
            if (!TryGetDefaultDistro(out defaultDistro))
                return Availability.RegistryUnavailable;
            if (!IsUbuntu(defaultDistro))
                return Availability.DefaultIsNotUbuntu;

            string executable = WslExecutablePath();
            if (executable == null)
                return Availability.WslUnavailable;

            CommandResult result = RunCommand(executable, "--list --running --quiet",
                Encoding.Unicode, ProbeTimeoutMs, 1024 * 1024, null);
            if (!result.Started)
                return Availability.WslUnavailable;
            if (result.TimedOut || result.TooLarge || result.ExitCode != 0 || result.Output == null)
                return Availability.CouldNotCheckRunning;

            foreach (string line in result.Output.Replace('\0', ' ').Split(new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries))
            {
                string name = line.Trim().TrimStart('*').Trim();
                if (String.Equals(name, defaultDistro, StringComparison.OrdinalIgnoreCase))
                    return Availability.Running;
            }
            return Availability.Stopped;
        }

        private static bool TryGetDefaultDistro(out string name)
        {
            name = null;
            try
            {
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Lxss", false))
                {
                    if (root == null)
                        return false;
                    string defaultId = root.GetValue("DefaultDistribution") as string;
                    if (String.IsNullOrWhiteSpace(defaultId))
                        return false;
                    using (RegistryKey distro = root.OpenSubKey(defaultId, false))
                    {
                        if (distro == null)
                            return false;
                        name = distro.GetValue("DistributionName") as string;
                        return !String.IsNullOrWhiteSpace(name);
                    }
                }
            }
            catch (Exception)
            {
                name = null;
                return false;
            }
        }

        private static bool IsUbuntu(string name)
        {
            if (String.IsNullOrWhiteSpace(name))
                return false;
            string value = name.Trim();
            return String.Equals(value, "Ubuntu", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("Ubuntu-", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("Ubuntu ", StringComparison.OrdinalIgnoreCase);
        }

        private static string AvailabilityMessage(Availability state)
        {
            switch (state)
            {
                case Availability.RegistryUnavailable:
                    return "The default WSL distribution could not be identified; no distro was started.";
                case Availability.DefaultIsNotUbuntu:
                    return "The default WSL distribution is not Ubuntu; no distro was started.";
                case Availability.WslUnavailable:
                    return "wsl.exe is unavailable; no distro was started.";
                case Availability.CouldNotCheckRunning:
                    return "WSL running state could not be checked; no distro was started.";
                default:
                    return "The default Ubuntu distro is stopped; no distro was started.";
            }
        }

        private static string WslExecutablePath()
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (String.IsNullOrWhiteSpace(windows))
                return null;
            string system = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess
                ? "Sysnative" : "System32";
            string path = Path.Combine(windows, system, "wsl.exe");
            return File.Exists(path) ? path : null;
        }

        private static bool TryReadEmbeddedScript(out byte[] script)
        {
            script = null;
            try
            {
                Assembly assembly = typeof(WslHistory).Assembly;
                Stream resource = assembly.GetManifestResourceStream(ResourceName);
                if (resource == null)
                {
                    string match = null;
                    foreach (string item in assembly.GetManifestResourceNames())
                    {
                        if (item.EndsWith("." + ResourceName, StringComparison.Ordinal))
                        {
                            if (match != null)
                                return false;
                            match = item;
                        }
                    }
                    if (match != null)
                        resource = assembly.GetManifestResourceStream(match);
                }
                if (resource == null)
                    return false;

                using (resource)
                using (var memory = new MemoryStream())
                {
                    var buffer = new byte[8192];
                    int read;
                    while ((read = resource.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        if (memory.Length + read > MaxScriptBytes)
                            return false;
                        memory.Write(buffer, 0, read);
                    }
                    byte[] bytes = memory.ToArray();
                    int offset = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf
                        ? 3 : 0;
                    string text = StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
                    if (String.IsNullOrWhiteSpace(text) || text.IndexOf('\0') >= 0)
                        return false;
                    script = StrictUtf8.GetBytes(text);
                    return true;
                }
            }
            catch (Exception)
            {
                script = null;
                return false;
            }
        }

        private static CommandResult RunCommand(string executable, string arguments, Encoding outputEncoding,
            int timeoutMs, int maxOutputChars, byte[] standardInput)
        {
            var result = new CommandResult();
            Process process = null;
            Task<CapturedOutput> stdoutTask = null;
            Task stderrTask = null;
            Task stdinTask = null;
            try
            {
                var start = new ProcessStartInfo(executable, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    ErrorDialog = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = standardInput != null,
                    StandardOutputEncoding = outputEncoding
                };
                RemoveSensitiveEnvironmentVariables(start);
                process = Process.Start(start);
                if (process == null)
                    return result;
                result.Started = true;

                stdoutTask = CaptureOutputAsync(process.StandardOutput, maxOutputChars, process);
                stderrTask = DrainAsync(process.StandardError);
                if (standardInput != null)
                {
                    stdinTask = Task.Factory.StartNew(delegate
                    {
                        try
                        {
                            process.StandardInput.BaseStream.Write(standardInput, 0, standardInput.Length);
                            process.StandardInput.BaseStream.Flush();
                        }
                        finally
                        {
                            // Raw bytes avoid a StreamWriter encoding preamble on stdin.
                            try { process.StandardInput.BaseStream.Dispose(); }
                            catch (IOException) { }
                            catch (ObjectDisposedException) { }
                        }
                    });
                }

                bool exited = process.WaitForExit(timeoutMs);
                if (!exited)
                {
                    result.TimedOut = true;
                    StopProcess(process);
                }
                else
                {
                    process.WaitForExit();
                }

                if (stdoutTask != null && WaitTask(stdoutTask, 5000))
                {
                    try
                    {
                        CapturedOutput captured = stdoutTask.GetAwaiter().GetResult();
                        result.Output = captured.Text;
                        result.TooLarge = captured.TooLarge;
                    }
                    catch (Exception) { }
                }
                if (stderrTask != null)
                    WaitTask(stderrTask, 5000);
                if (stdinTask != null)
                    WaitTask(stdinTask, 5000);

                if (exited)
                {
                    try { result.ExitCode = process.ExitCode; }
                    catch (InvalidOperationException) { result.ExitCode = -1; }
                }
                else
                {
                    result.ExitCode = -1;
                }
                return result;
            }
            catch (Exception)
            {
                if (process != null)
                    StopProcess(process);
                return result;
            }
            finally
            {
                if (process != null)
                    process.Dispose();
            }
        }

        private static async Task<CapturedOutput> CaptureOutputAsync(StreamReader reader, int limit, Process process)
        {
            var output = new StringBuilder(Math.Min(limit, 64 * 1024));
            var buffer = new char[4096];
            bool tooLarge = false;
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
            {
                if (!tooLarge && output.Length + read > limit)
                {
                    tooLarge = true;
                    StopProcess(process);
                }
                if (!tooLarge)
                    output.Append(buffer, 0, read);
            }
            return new CapturedOutput { Text = tooLarge ? null : output.ToString(), TooLarge = tooLarge };
        }

        private static async Task DrainAsync(StreamReader reader)
        {
            var buffer = new char[4096];
            while (await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false) != 0) { }
        }

        private static bool WaitTask(Task task, int timeoutMs)
        {
            try { return task.Wait(timeoutMs); }
            catch (AggregateException) { return true; }
        }

        private static void StopProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private static void RemoveSensitiveEnvironmentVariables(ProcessStartInfo start)
        {
            var names = new List<string>();
            foreach (string name in start.EnvironmentVariables.Keys)
            {
                string upper = name.ToUpperInvariant();
                if (upper.Contains("API_KEY") || upper.Contains("TOKEN") || upper.Contains("SECRET")
                    || upper.Contains("PASSWORD") || upper.Contains("COOKIE") || upper.Contains("CREDENTIAL"))
                    names.Add(name);
            }
            foreach (string name in names)
                start.EnvironmentVariables.Remove(name);
        }

        private static bool TryParseData(string json, out ParsedData data)
        {
            data = null;
            if (String.IsNullOrWhiteSpace(json) || json.Length > MaxStdoutChars)
                return false;
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = MaxStdoutChars, RecursionLimit = 32 };
                var root = serializer.DeserializeObject(json) as IDictionary<string, object>;
                if (root == null)
                    return false;
                object rowsValue;
                if (!root.TryGetValue("Rows", out rowsValue))
                    return false;
                object[] items = rowsValue as object[];
                if (items == null || items.Length > MaxRows)
                    return false;

                var rows = new List<WslRow>(items.Length);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (object item in items)
                {
                    WslRow row;
                    if (!TryParseRow(item as IDictionary<string, object>, out row))
                        return false;
                    if (seen.Add(RowKey(row)))
                        rows.Add(row);
                }

                var notes = new Dictionary<string, string>(StringComparer.Ordinal);
                object notesValue;
                if (root.TryGetValue("Notes", out notesValue))
                {
                    var sourceNotes = notesValue as IDictionary<string, object>;
                    if (sourceNotes == null || sourceNotes.Count > MaxNotes)
                        return false;
                    foreach (KeyValuePair<string, object> pair in sourceNotes)
                    {
                        string note = pair.Value as string;
                        if (!ValidId(pair.Key) || note == null || note.Length > 1024)
                            return false;
                        note = CleanNote(note);
                        if (note.Length != 0)
                            notes[pair.Key] = note;
                    }
                }
                data = new ParsedData { Rows = rows, Notes = notes };
                return true;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (FormatException) { return false; }
            catch (OverflowException) { return false; }
        }

        private static bool TryParseRow(IDictionary<string, object> fields, out WslRow row)
        {
            row = null;
            if (fields == null)
                return false;

            string id = GetString(fields, "Id");
            string model = GetString(fields, "Model");
            string dayText = GetString(fields, "Day");
            DateTime day;
            if (!ValidId(id) || !ValidModel(model)
                || !DateTime.TryParseExact(dayText, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out day))
                return false;

            long input, output, cacheRead, cacheWrite;
            if (!TryGetCounter(fields, "Input", true, 0, out input)
                || !TryGetCounter(fields, "Output", true, 0, out output)
                || !TryGetCounter(fields, "CacheRead", true, 0, out cacheRead)
                || !TryGetCounter(fields, "CacheWrite", true, 0, out cacheWrite))
                return false;

            long utcHour, hourWrites;
            if (!TryGetCounter(fields, "UtcHour", false, 0, out utcHour)
                || !TryGetCounter(fields, "HourWrites", false, 0, out hourWrites)
                || hourWrites > cacheWrite || !ValidUnixHour(utcHour))
                return false;

            bool longPrompt;
            if (!TryGetBoolean(fields, "LongPrompt", false, out longPrompt))
                return false;

            row = new WslRow
            {
                Usage = new Usage
                {
                    Id = id,
                    Model = model,
                    Day = day,
                    Input = input,
                    Output = output,
                    CacheRead = cacheRead,
                    CacheWrite = cacheWrite
                },
                UtcHour = utcHour,
                HourWrites = hourWrites,
                LongPrompt = longPrompt
            };
            return true;
        }

        private static bool TryGetCounter(IDictionary<string, object> fields, string key, bool required,
            long defaultValue, out long result)
        {
            result = defaultValue;
            object value;
            if (!fields.TryGetValue(key, out value))
                return !required;
            if (value == null || value is bool || value is string)
                return false;
            try
            {
                decimal number = Convert.ToDecimal(value, Invariant);
                if (number < 0 || number > MaxCounter || Decimal.Truncate(number) != number)
                    return false;
                result = Decimal.ToInt64(number);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryGetBoolean(IDictionary<string, object> fields, string key, bool defaultValue,
            out bool result)
        {
            result = defaultValue;
            object value;
            if (!fields.TryGetValue(key, out value))
                return true;
            if (!(value is bool))
                return false;
            result = (bool)value;
            return true;
        }

        private static bool ValidUnixHour(long value)
        {
            if (value == 0)
                return true;
            return value > 0 && value <= 253402300799L;
        }

        private static string GetString(IDictionary<string, object> fields, string key)
        {
            object value;
            return fields.TryGetValue(key, out value) ? value as string : null;
        }

        private static bool ValidId(string value)
        {
            if (String.IsNullOrWhiteSpace(value) || value.Length > 32)
                return false;
            foreach (char c in value)
                if (!(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != '_' && c != '-' && c != '.')
                    return false;
            return true;
        }

        private static bool ValidModel(string value)
        {
            if (String.IsNullOrWhiteSpace(value) || value.Length > 160)
                return false;
            foreach (char c in value)
                if (Char.IsControl(c))
                    return false;
            return true;
        }

        private static string CleanNote(string note)
        {
            var clean = new StringBuilder(Math.Min(note.Length, 512));
            foreach (char c in note)
            {
                if (Char.IsControl(c))
                {
                    if (Char.IsWhiteSpace(c) && clean.Length != 0 && clean[clean.Length - 1] != ' ')
                        clean.Append(' ');
                    continue;
                }
                clean.Append(c);
                if (clean.Length >= 512)
                    break;
            }
            return clean.ToString().Trim();
        }

        private static string RowKey(WslRow row)
        {
            Usage usage = row.Usage;
            return String.Join("|", new[]
            {
                usage.Id, usage.Model.Length.ToString(Invariant) + ":" + usage.Model,
                usage.Day.ToString("yyyy-MM-dd", Invariant),
                usage.Input.ToString(Invariant), usage.Output.ToString(Invariant),
                usage.CacheRead.ToString(Invariant), usage.CacheWrite.ToString(Invariant),
                row.UtcHour.ToString(Invariant), row.HourWrites.ToString(Invariant), row.LongPrompt ? "1" : "0"
            });
        }

        private static void AddData(HistoryResult result, ParsedData data, string state, bool stale)
        {
            foreach (WslRow item in data.Rows)
            {
                try
                {
                    item.Usage.Cost = History.Price(item.Usage, item.UtcHour, item.HourWrites, item.LongPrompt);
                }
                catch (Exception)
                {
                    item.Usage.Cost = null;
                }
                result.Rows.Add(item.Usage);
            }

            var ids = new HashSet<string>(data.Notes.Keys, StringComparer.Ordinal);
            foreach (WslRow item in data.Rows)
                ids.Add(item.Usage.Id);
            foreach (string id in ids)
            {
                string providerNote;
                data.Notes.TryGetValue(id, out providerNote);
                string message = stale ? "WSL stale; " + state : "WSL " + state;
                if (!String.IsNullOrWhiteSpace(providerNote))
                    message += " " + (providerNote.StartsWith("WSL ", StringComparison.OrdinalIgnoreCase)
                        ? providerNote.Substring(4) : providerNote);
                AddDistinctNote(result, id, message);
            }

            string summary = stale ? "WSL history is stale; " + state : "WSL history " + state;
            AddDistinctNote(result, "wsl", summary);
        }

        private static void UseSnapshot(HistoryResult result, string reason)
        {
            Snapshot snapshot;
            if (!TryLoadSnapshot(out snapshot))
            {
                string message = "stale/unavailable; " + reason + " No saved WSL aggregate snapshot is available.";
                AddData(result, new ParsedData
                {
                    Rows = new List<WslRow>(),
                    Notes = new Dictionary<string, string>(StringComparer.Ordinal)
                }, message, true);
                foreach (string id in new[] { "codex", "claude", "deepseek" })
                    AddDistinctNote(result, id, "WSL history is unavailable: " + reason);
                return;
            }

            TimeSpan age = DateTime.UtcNow - snapshot.CapturedUtc;
            if (age < TimeSpan.Zero)
                age = TimeSpan.Zero;
            string state = "stale snapshot captured " + AgeText(age) + "; " + reason;
            AddData(result, new ParsedData { Rows = snapshot.Rows, Notes = snapshot.Notes }, state, true);
        }

        private static bool TryLoadSnapshot(out Snapshot snapshot)
        {
            snapshot = null;
            try
            {
                string path = SnapshotPath();
                var info = new FileInfo(path);
                if (!info.Exists || info.Length == 0 || info.Length > MaxStdoutChars * 4L)
                    return false;
                string json = File.ReadAllText(path, Encoding.UTF8);
                var serializer = new JavaScriptSerializer { MaxJsonLength = MaxStdoutChars, RecursionLimit = 32 };
                var root = serializer.DeserializeObject(json) as IDictionary<string, object>;
                if (root == null)
                    return false;

                string captured = GetString(root, "CapturedUtc");
                DateTime capturedUtc;
                if (captured == null || !DateTime.TryParseExact(captured, "o", Invariant,
                    DateTimeStyles.RoundtripKind, out capturedUtc))
                    return false;
                if (capturedUtc.Kind == DateTimeKind.Unspecified)
                    capturedUtc = DateTime.SpecifyKind(capturedUtc, DateTimeKind.Utc);
                else
                    capturedUtc = capturedUtc.ToUniversalTime();
                if (capturedUtc > DateTime.UtcNow.AddMinutes(5))
                    return false;

                var asData = new Dictionary<string, object>(root, StringComparer.Ordinal);
                ParsedData data;
                if (!TryParseData(serializer.Serialize(asData), out data))
                    return false;
                snapshot = new Snapshot { CapturedUtc = capturedUtc, Rows = data.Rows, Notes = data.Notes };
                return true;
            }
            catch (Exception)
            {
                snapshot = null;
                return false;
            }
        }

        private static bool SaveSnapshot(Snapshot snapshot)
        {
            string temporary = null;
            try
            {
                string path = SnapshotPath();
                string directory = Path.GetDirectoryName(path);
                Directory.CreateDirectory(directory);
                var envelope = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "CapturedUtc", snapshot.CapturedUtc.ToString("o", Invariant) },
                    { "Rows", SerializeRows(snapshot.Rows) },
                    { "Notes", snapshot.Notes }
                };
                string json = new JavaScriptSerializer
                {
                    MaxJsonLength = MaxStdoutChars,
                    RecursionLimit = 32
                }.Serialize(envelope);
                byte[] bytes = StrictUtf8.GetBytes(json);
                if (bytes.Length > MaxStdoutChars * 4L)
                    return false;
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temporary, bytes);
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (temporary != null)
                {
                    try { File.Delete(temporary); }
                    catch (Exception) { }
                }
            }
        }

        private static List<Dictionary<string, object>> SerializeRows(List<WslRow> rows)
        {
            var result = new List<Dictionary<string, object>>(rows.Count);
            foreach (WslRow item in rows)
            {
                Usage usage = item.Usage;
                result.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "Id", usage.Id }, { "Model", usage.Model },
                    { "Day", usage.Day.ToString("yyyy-MM-dd", Invariant) },
                    { "Input", usage.Input }, { "Output", usage.Output },
                    { "CacheRead", usage.CacheRead }, { "CacheWrite", usage.CacheWrite },
                    { "UtcHour", item.UtcHour }, { "HourWrites", item.HourWrites },
                    { "LongPrompt", item.LongPrompt }
                });
            }
            return result;
        }

        private static string SnapshotPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AiUsage", SnapshotName);
        }

        private static string AgeText(TimeSpan age)
        {
            if (age < TimeSpan.FromMinutes(1))
                return "less than a minute old";
            if (age < TimeSpan.FromHours(1))
                return Math.Max(1, (int)age.TotalMinutes).ToString(Invariant) + " minute(s) old";
            if (age < TimeSpan.FromDays(1))
                return Math.Max(1, (int)age.TotalHours).ToString(Invariant) + " hour(s) old";
            return Math.Max(1, (int)age.TotalDays).ToString(Invariant) + " day(s) old";
        }

        private static void AddStatusNote(HistoryResult result, string message)
        {
            AddDistinctNote(result, "wsl", message);
        }

        private static void AddDistinctNote(HistoryResult result, string id, string message)
        {
            string existing;
            result.Notes.TryGetValue(id, out existing);
            string wslPrefix = "WSL: ";
            if (String.IsNullOrWhiteSpace(existing))
            {
                result.Notes[id] = wslPrefix + message;
                return;
            }
            if (existing.IndexOf(wslPrefix + message, StringComparison.Ordinal) >= 0)
                return;
            if (!existing.StartsWith("Windows: ", StringComparison.Ordinal)
                && existing.IndexOf("\nWSL: ", StringComparison.Ordinal) < 0)
                existing = "Windows: " + existing;
            result.Notes[id] = existing + Environment.NewLine + wslPrefix + message;
        }
    }
}
