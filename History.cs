using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace AiUsage
{
    internal static partial class History
    {
        private const int Days = 30;
        private const string IndexName = "history-v1.json";
        private const string UnknownModel = "unknown";
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly Regex ModelName = new Regex(
            @"\A(?:claude-(?:opus|sonnet|haiku|fable|mythos)-[0-9](?:-[0-9]{1,2})?|gpt-[0-9](?:\.[0-9]{1,2}){0,2}(?:-(?:astra|sol|luna|terra|codex(?:-mini|-max)?|nano|mini|pro))?|codex-(?:auto-review|mini-latest)|deepseek-(?:v[0-9](?:\.[0-9])?(?:-(?:flash(?:-vision-exp)?|pro|terminus|exp))?(?:-[0-9]{4})?|r1(?:-[0-9]{4})?|flash|chat|reasoner))(?:-(?:20[0-9]{6}|20[0-9]{2}-[0-9]{2}-[0-9]{2}))?\z",
            RegexOptions.CultureInvariant);

        public static HistoryResult Read()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string cache = Path.Combine(local, "AiUsage", IndexName);
            DateTime today = DateTime.Today;
            var result = ReadWindows(profile, cache, today);
            WslHistory.Append(result);
            AppendAgy(result, string.IsNullOrEmpty(local) ? null : Path.Combine(local, "AiUsage", "agy"), today);
            return result;
        }

        private static HistoryResult ReadWindows(string profile, string cache, DateTime today)
        {
            var result = new HistoryResult();
            using (var mutex = new Mutex(false, @"Local\AiUsage.History." + Hash(cache.ToUpperInvariant())))
            {
                bool ownsMutex;
                try { ownsMutex = mutex.WaitOne(250); }
                catch (AbandonedMutexException) { ownsMutex = true; }
                try
                {
                    var scan = new HistoryScan(LoadIndex(cache), today.AddDays(1 - Days), today);
                    scan.ReadLogs(Path.Combine(ConfigDirectory("CLAUDE_CONFIG_DIR", Path.Combine(profile, ".claude")), "projects"), false);
                    string codexHome = ConfigDirectory("CODEX_HOME", Path.Combine(profile, ".codex"));
                    scan.ReadLogs(Path.Combine(codexHome, "sessions"), true);
                    scan.ReadLogs(Path.Combine(codexHome, "archived_sessions"), true);
                    scan.ReadRegisteredCodex(codexHome);
                    scan.ReadOpenCode(profile);
                    scan.BuildResult(result);
                    if (ownsMutex && scan.Changed && !SaveIndex(cache, scan.Index))
                        AddNote(result, "Local index could not be written.");
                    if (!ownsMutex)
                        AddNote(result, "Another reader is refreshing the local index.");
                }
                finally
                {
                    if (ownsMutex) mutex.ReleaseMutex();
                }
            }
            return result;
        }

        private static void AddNote(HistoryResult result, string note)
        {
            foreach (string id in new[] { "claude", "codex", "deepseek" })
                result.Notes[id] += " " + note;
        }

        private static string ConfigDirectory(string variable, string fallback)
        {
            string value = Environment.GetEnvironmentVariable(variable);
            return !String.IsNullOrWhiteSpace(value) && Path.IsPathRooted(value) ? value : fallback;
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue, RecursionLimit = 128 };
        }

        private static Dictionary<string, SourceIndex> LoadIndex(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var loaded = Serializer().Deserialize<Dictionary<string, SourceIndex>>(File.ReadAllText(path));
                    if (loaded != null)
                        return loaded;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return new Dictionary<string, SourceIndex>(StringComparer.Ordinal);
        }

        private static bool SaveIndex(string path, Dictionary<string, SourceIndex> index)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(temporary, Serializer().Serialize(index));
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static string Hash(string value)
        {
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(value)));
        }

        private static string SafeModel(string value)
        {
            if (String.IsNullOrEmpty(value) || value.Length > 80)
                return UnknownModel;
            value = value.ToLowerInvariant();
            if (value.StartsWith("deepseek/deepseek-", StringComparison.Ordinal))
                value = value.Substring("deepseek/".Length);
            return ModelName.IsMatch(value) ? value : UnknownModel;
        }

        private static IDictionary<string, object> ObjectAt(IDictionary<string, object> value, string key)
        {
            object item;
            return value != null && value.TryGetValue(key, out item) ? item as IDictionary<string, object> : null;
        }

        private static string StringAt(IDictionary<string, object> value, string key)
        {
            object item;
            return value != null && value.TryGetValue(key, out item) ? item as string : null;
        }

        private static long NumberAt(IDictionary<string, object> value, string key)
        {
            object item;
            if (value == null || !value.TryGetValue(key, out item))
                return 0;
            if (item is int) return Math.Max(0, (int)item);
            if (item is long) return Math.Max(0, (long)item);
            return 0;
        }

        private static DateTimeOffset? Timestamp(IDictionary<string, object> value, string key)
        {
            DateTimeOffset result;
            return DateTimeOffset.TryParse(StringAt(value, key), Invariant, DateTimeStyles.AssumeUniversal, out result)
                ? result : (DateTimeOffset?)null;
        }

        // These are the only shapes serialized to disk.
        private sealed class SourceIndex
        {
            public string Provider { get; set; }
            public string Stamp { get; set; }
            public string Prefix { get; set; }
            public string Anchor { get; set; }
            public long Offset { get; set; }
            public long LastModified { get; set; }
            public long Length { get; set; }
            public string Model { get; set; }
            public bool AlternateProvider { get; set; }
            public bool Unterminated { get; set; }
            public TokenCounts Total { get; set; }
            public int Skipped { get; set; }
            public bool Approximate { get; set; }
            public List<IndexedUsage> Events { get; set; }

            public SourceIndex() { Events = new List<IndexedUsage>(); }
        }

        private sealed class TokenCounts
        {
            public long Input { get; set; }
            public long Output { get; set; }
            public long CacheRead { get; set; }
            public long CacheWrite { get; set; }

            public bool Empty { get { return Input == 0 && Output == 0 && CacheRead == 0 && CacheWrite == 0; } }

            public bool Same(TokenCounts other)
            {
                return other != null && Input == other.Input && Output == other.Output
                    && CacheRead == other.CacheRead && CacheWrite == other.CacheWrite;
            }

            public TokenCounts Since(TokenCounts previous)
            {
                if (previous == null || Input < previous.Input || Output < previous.Output
                    || CacheRead < previous.CacheRead || CacheWrite < previous.CacheWrite)
                    return null;
                return new TokenCounts
                {
                    Input = Input - previous.Input, Output = Output - previous.Output,
                    CacheRead = CacheRead - previous.CacheRead, CacheWrite = CacheWrite - previous.CacheWrite
                };
            }

            public string Signature()
            {
                return String.Format(Invariant, "{0}/{1}/{2}/{3}", Input, Output, CacheRead, CacheWrite);
            }
        }

        private sealed class IndexedUsage
        {
            public string Key { get; set; }
            public string Mirror { get; set; }
            public long UtcTicks { get; set; }
            public string Model { get; set; }
            public TokenCounts Tokens { get; set; }
            public long? HourWrites { get; set; }
            public bool Legacy { get; set; }
            public bool Unpriced { get; set; }
        }

        private sealed partial class HistoryScan
        {
            public readonly Dictionary<string, SourceIndex> Index;
            public bool Changed;
            private readonly DateTime firstDay;
            private readonly DateTime lastDay;
            private readonly DateTime firstUtc;
            private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            private readonly Dictionary<string, int> unavailable = new Dictionary<string, int>();
            private int compressed;

            public HistoryScan(Dictionary<string, SourceIndex> index, DateTime firstDay, DateTime lastDay)
            {
                Index = index;
                this.firstDay = firstDay;
                this.lastDay = lastDay;
                firstUtc = firstDay.ToUniversalTime();
            }

            private void Warn(string id)
            {
                int count;
                unavailable.TryGetValue(id, out count);
                unavailable[id] = count + 1;
            }

            private void BuildResultFor(HistoryResult result, string id)
            {
                var events = new Dictionary<string, IndexedUsage>(StringComparer.Ordinal);
                int files = 0;
                int skipped = unavailable.ContainsKey(id) ? unavailable[id] : 0;
                bool approximate = false;
                foreach (SourceIndex source in Index.Values.Where(s => s.Provider == id))
                {
                    files++;
                    skipped += source.Skipped;
                    approximate |= source.Approximate;
                    var mirrors = new HashSet<string>(source.Events.Where(e => !e.Legacy && e.Mirror != null)
                        .Select(e => e.Mirror), StringComparer.Ordinal);
                    foreach (IndexedUsage item in source.Events)
                    {
                        DateTime day = LocalDay(item);
                        if (day < firstDay || day > lastDay || (item.Legacy && mirrors.Contains(item.Mirror)))
                            continue;
                        IndexedUsage prior;
                        if (!events.TryGetValue(item.Key, out prior) || Prefer(item, prior))
                            events[item.Key] = item;
                    }
                }
                foreach (var group in events.Values.GroupBy(e => new { Day = LocalDay(e), e.Model })
                    .OrderBy(g => g.Key.Day).ThenBy(g => g.Key.Model, StringComparer.Ordinal))
                {
                    var row = new Usage { Id = id, Model = group.Key.Model, Day = group.Key.Day, Cost = 0 };
                    foreach (IndexedUsage item in group)
                    {
                        TokenCounts tokens = item.Tokens;
                        row.Input += tokens.Input;
                        row.Output += tokens.Output;
                        row.CacheRead += tokens.CacheRead;
                        row.CacheWrite += tokens.CacheWrite;
                        row.Cost += item.Unpriced ? (double?)null
                            : Price(id, row.Model, tokens, new DateTime(item.UtcTicks, DateTimeKind.Utc),
                                item.HourWrites.GetValueOrDefault(), IsLongPrompt(id, tokens));
                    }
                    result.Rows.Add(row);
                }
                string note = events.Count == 0
                    ? "No verified local usage in the last 30 days."
                    : String.Format(Invariant, "{0:N0} local usage records across {1} day(s).", events.Count,
                        result.Rows.Where(row => row.Id == id).Select(row => row.Day).Distinct().Count());
                if (id == "deepseek" && files == 0)
                    note += " OpenCode database unavailable.";
                if (skipped != 0)
                    note += String.Format(Invariant, " {0:N0} unreadable or unsupported source(s) or records.", skipped);
                if (id == "codex" && compressed != 0)
                    note += String.Format(Invariant, " {0:N0} recent compressed rollout(s) omitted.", compressed);
                if (approximate)
                    note += " Some historical token counts or attribution are incomplete.";
                if (result.Rows.Any(row => row.Id == id && !row.Cost.HasValue))
                    note += " API-equivalent price is unavailable for some usage.";
                result.Notes[id] = note;
            }

            public void BuildResult(HistoryResult result)
            {
                foreach (string missing in Index.Keys.Where(key => !seen.Contains(key)).ToArray())
                    Changed |= Index.Remove(missing);
                BuildResultFor(result, "claude");
                BuildResultFor(result, "codex");
                BuildResultFor(result, "deepseek");
            }

            private static DateTime LocalDay(IndexedUsage item)
            {
                return new DateTime(item.UtcTicks, DateTimeKind.Utc).ToLocalTime().Date;
            }

            private static bool Prefer(IndexedUsage candidate, IndexedUsage prior)
            {
                if (candidate.Tokens.Output != prior.Tokens.Output)
                    return candidate.Tokens.Output > prior.Tokens.Output;
                if ((candidate.Model == UnknownModel) != (prior.Model == UnknownModel))
                    return candidate.Model != UnknownModel;
                if (candidate.HourWrites.HasValue != prior.HourWrites.HasValue)
                    return candidate.HourWrites.HasValue;
                return candidate.UtcTicks < prior.UtcTicks;
            }
        }
    }
}
