using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;
using Timer = System.Windows.Forms.Timer;

namespace AiUsage
{
    internal sealed class Preferences
    {
        internal static readonly string[] AllIds = { "claude", "codex", "google", "deepseek", "openrouter" };

        public bool Pinned;
        public bool Compact;
        public bool CheckUpdates = true;
        public int Interval = 10;
        public string[] EnabledIds = (string[])AllIds.Clone();
        public Dictionary<string, List<Meter>> Manual = new Dictionary<string, List<Meter>>();
        public Point? WindowLocation;
        public bool WindowVisible = true;
    }

    internal sealed class AppState : IDisposable
    {
        public Dictionary<string, ProviderResult> Results = new Dictionary<string, ProviderResult>();
        public HistoryResult History = new HistoryResult();
        public bool Busy { get; private set; }
        public bool Pinned { get { return preferences.Pinned; } set { preferences.Pinned = value; } }
        public bool Compact { get { return preferences.Compact; } set { preferences.Compact = value; } }
        public string[] EnabledIds { get { return preferences.EnabledIds; } }

        private readonly string directory;
        private readonly Preferences preferences;
        private readonly Dictionary<string, ProviderResult> latest = new Dictionary<string, ProviderResult>();
        private readonly Dictionary<string, ProviderResult> cache;
        private readonly Timer refreshTimer;
        private readonly Timer expiryTimer;
        private readonly object cacheWriteLock = new object();
        private HistoryResult sourceHistory = new HistoryResult();
        private Dashboard dashboard;
        private SettingsForm settings;
        private DateTime nextRefreshUtc;
        private DateTime? nextResetUtc;
        private int cacheVersion;
        private volatile int writtenCacheVersion;
        private bool refreshQueued;
        private bool stopped;

        private static readonly string[] KeyIds = { "deepseek", "openrouter" };
        private static readonly HashSet<string> DiagnosticStatuses = new HashSet<string>
        {
            "API key rejected", "API key required", "Access denied", "Antigravity CLI missing", "App server unavailable", "Balance unavailable",
            "CLI unavailable", "Claude status line", "Codex CLI missing", "Codex app-server", "Connection failed",
            "DeepSeek balance", "Invalid data", "Key unavailable", "Limits unavailable", "OMP in WSL",
            "OpenRouter credits", "OpenRouter key", "Quota unavailable",
            "Read failed", "Snapshot expired", "Timed out", "Waiting for status line", "agy usage"
        };
        private static readonly string[] DiagnosticLabels =
        {
            "5-hour", "Weekly", "Gateway spend", "Free resets", "Fable resets", "Extra credits", "Primary", "Secondary", "Quota",
            "Total balance", "Granted balance", "Top-ups", "Granted credits", "Credits", "Key limit", "Daily key limit",
            "Weekly key limit", "Monthly key limit", "Budget", "Daily budget", "Weekly budget", "Monthly budget",
            "Free requests", "Spent today", "Spent this month"
        };

        internal AppState(string directory) : this(directory, true) { }

        private AppState(string directory, bool withUi)
        {
            this.directory = directory;
            preferences = ReadPreferences(directory);
            cache = ReadCache();
            if (!withUi)
            {
                Publish();
                return;
            }

            refreshTimer = new Timer();
            expiryTimer = new Timer { Interval = 60000 };
            refreshTimer.Tick += delegate
            {
                if (DateTime.UtcNow >= nextRefreshUtc)
                    RefreshNow();
                else
                    ArmRefreshTimer();
            };
            expiryTimer.Tick += delegate
            {
                if (nextResetUtc.HasValue && DateTime.UtcNow >= nextResetUtc.Value)
                    Publish();
            };
            Publish();
        }

        internal bool StartVisible { get { return preferences.WindowVisible; } }

        internal void Attach(Dashboard view)
        {
            dashboard = view;
            RestorePosition();
            view.VisibleChanged += OnWindowVisibilityChanged;
            view.Resize += OnWindowVisibilityChanged;
        }

        internal void RestorePosition()
        {
            if (!preferences.WindowLocation.HasValue)
                return;

            Point location = preferences.WindowLocation.Value;
            var area = Screen.FromPoint(location).WorkingArea;
            int width = Math.Min(dashboard.Width, area.Width);
            int height = Math.Min(dashboard.Height, area.Height);
            if (dashboard.MinimumSize.Width > width || dashboard.MinimumSize.Height > height)
                dashboard.MinimumSize = new Size(Math.Min(dashboard.MinimumSize.Width, width),
                    Math.Min(dashboard.MinimumSize.Height, height));
            dashboard.StartPosition = FormStartPosition.Manual;
            dashboard.Bounds = new Rectangle(
                Math.Max(area.Left, Math.Min(location.X, area.Right - width)),
                Math.Max(area.Top, Math.Min(location.Y, area.Bottom - height)), width, height);
        }

        public void HideWindow()
        {
            if (!dashboard.Visible)
                return;
            CaptureLocation();
            dashboard.Hide();
            Save();
        }

        public void Save()
        {
            Save(null);
        }

        internal void SaveForRelaunch()
        {
            Save(true);
        }

        private void Save(bool? visible)
        {
            if (dashboard != null)
            {
                CaptureLocation();
                preferences.WindowVisible = visible ?? dashboard.Visible;
            }

            var root = new XElement("preferences");
            SetViewPreferences(root, preferences);
            SetProviderPreferences(root, preferences);
            WriteXml(directory, "settings.xml", root);
        }

        private static void SetViewPreferences(XElement root, Preferences prefs)
        {
            root.SetAttributeValue("pinned", prefs.Pinned);
            root.SetAttributeValue("compact", prefs.Compact);
            root.SetAttributeValue("visible", prefs.WindowVisible);
            root.SetAttributeValue("x", prefs.WindowLocation.HasValue ? (int?)prefs.WindowLocation.Value.X : null);
            root.SetAttributeValue("y", prefs.WindowLocation.HasValue ? (int?)prefs.WindowLocation.Value.Y : null);
        }

        private static void SetProviderPreferences(XElement root, Preferences prefs)
        {
            root.SetAttributeValue("interval", prefs.Interval);
            root.SetAttributeValue("updates", prefs.CheckUpdates);
            root.SetElementValue("enabled", null);
            root.SetElementValue("manual", null);
            root.Add(new XElement("enabled", CleanIds(prefs.EnabledIds)
                .Select(id => new XElement("provider", new XAttribute("id", id)))));
            root.Add(new XElement("manual", Preferences.AllIds.Where(prefs.Manual.ContainsKey).Select(id =>
                new XElement("provider", new XAttribute("id", id), WriteMeters(prefs.Manual[id])))));
        }

        internal static bool EditSettings(string directory, IWin32Window owner)
        {
            Preferences prefs = ReadPreferences(directory);
            bool wasPinned = prefs.Pinned;
            using (var dialog = new SettingsForm(prefs))
            {
                if (owner == null)
                {
                    dialog.StartPosition = FormStartPosition.CenterScreen;
                    dialog.ShowInTaskbar = true;
                }
                if (dialog.ShowDialog(owner) != DialogResult.OK)
                    return true;
            }
            return UpdatePreferences(directory, root =>
            {
                if (prefs.Pinned != wasPinned)
                    root.SetAttributeValue("pinned", prefs.Pinned);
                SetProviderPreferences(root, prefs);
            });
        }

        internal static bool UpdateView(string directory, bool pinned, bool compact, Point location)
        {
            var view = new Preferences { Pinned = pinned, Compact = compact, WindowLocation = location };
            return UpdatePreferences(directory, root => SetViewPreferences(root, view));
        }

        private static bool UpdatePreferences(string directory, Action<XElement> update)
        {
            string mutexName;
            using (var identity = WindowsIdentity.GetCurrent())
                mutexName = @"Local\AiUsage.Preferences." + identity.User.Value;

            using (var mutex = new Mutex(false, mutexName))
            {
                try { mutex.WaitOne(); }
                catch (AbandonedMutexException) { }
                try
                {
                    const string file = "settings.xml";
                    XElement root = ReadXml(directory, file, "preferences");
                    if (root == null)
                    {
                        if (File.Exists(Path.Combine(directory, file)))
                            return false;
                        root = new XElement("preferences");
                    }
                    update(root);
                    return WriteXml(directory, file, root);
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        public void ShowSettings(Form owner)
        {
            if (stopped)
                return;
            if (settings != null)
            {
                settings.Activate();
                return;
            }

            string[] previousIds = (string[])EnabledIds.Clone();
            DateTime?[] previousKeyWritesUtc = KeyIds.Select(ReadKeyWriteTime).ToArray();
            bool saved;
            using (var dialog = new SettingsForm(preferences))
            {
                settings = dialog;
                try
                {
                    saved = dialog.ShowDialog(owner) == DialogResult.OK;
                }
                finally
                {
                    settings = null;
                }
            }

            if (stopped)
                return;

            if (saved)
            {
                preferences.EnabledIds = CleanIds(preferences.EnabledIds);
                History = FilterHistory(sourceHistory, EnabledIds);
                dashboard.TopMost = Pinned;
                Save();
                Publish();
                ScheduleRefresh();
            }
            bool keyChanged = KeyIds.Where((id, i) => EnabledIds.Contains(id) &&
                previousKeyWritesUtc[i] != ReadKeyWriteTime(id)).Any();
            if (keyChanged || EnabledIds.Except(previousIds).Any())
            {
                if (Busy)
                    refreshQueued = true;
                else
                    RefreshNow();
            }
        }

        private DateTime? ReadKeyWriteTime(string id)
        {
            try { return File.GetLastWriteTimeUtc(Path.Combine(directory, Connections.KeyFileName(id))); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        public async void RefreshNow()
        {
            if (stopped || Busy || dashboard == null)
                return;

            Busy = true;
            refreshTimer.Stop();
            Publish();
            try
            {
                await ReadSourcesAsync((string[])EnabledIds.Clone(), AcceptRead);
                if (!stopped && cacheVersion != writtenCacheVersion)
                {
                    int version = cacheVersion;
                    XElement snapshot = WriteCacheSnapshot();
                    await Task.Run(() => SaveCache(snapshot, version));
                }
            }
            finally
            {
                Busy = false;
                if (!stopped)
                {
                    Publish();
                    if (refreshQueued)
                    {
                        refreshQueued = false;
                        RefreshNow();
                    }
                    else
                    {
                        ScheduleRefresh();
                    }
                }
            }
        }

        internal static int Collect(string directory)
        {
            Updates.CleanUp();
            using (var state = new AppState(directory, false))
            {
                Task updateCheck = state.preferences.CheckUpdates ? Updates.CheckIfDue() : Task.FromResult(true);
                string[] ids = (string[])state.EnabledIds.Clone();
                bool publishProgress = !File.Exists(Path.Combine(directory, Worker.DashboardFile));
                int remaining = ids.Length + 1;
                ReadSourcesAsync(ids, read =>
                {
                    state.AcceptRead(read);
                    // Keep the last complete history available until this scan finishes.
                    if (read.Id == null && read.History != null)
                        publishProgress = true;
                    if (--remaining > 0 && publishProgress)
                        state.WriteDashboard();
                }).GetAwaiter().GetResult();

                state.Stop();
                bool written = state.WriteDashboard();
                updateCheck.Wait(TimeSpan.FromSeconds(6));
                return written && state.cacheVersion == state.writtenCacheVersion ? 0 : 1;
            }
        }

        private bool WriteDashboard()
        {
            return WriteAtomically(directory, Worker.DashboardFile,
                path => Worker.WriteDashboard(path, preferences, Results, History));
        }

        internal void Stop()
        {
            if (stopped)
                return;
            stopped = true;
            if (refreshTimer != null)
            {
                refreshTimer.Stop();
                expiryTimer.Stop();
            }
            if (cacheVersion != writtenCacheVersion)
                SaveCache(WriteCacheSnapshot(), cacheVersion);
        }

        public void Dispose()
        {
            Stop();
            if (refreshTimer != null)
            {
                refreshTimer.Dispose();
                expiryTimer.Dispose();
            }
        }

        private void CaptureLocation()
        {
            if (dashboard.Visible)
            {
                preferences.WindowLocation = dashboard.WindowState == FormWindowState.Normal
                    ? dashboard.Location : dashboard.RestoreBounds.Location;
            }
        }

        private void OnWindowVisibilityChanged(object sender, EventArgs e)
        {
            if (stopped)
                return;
            bool visible = IsWindowVisible();
            if (visible == expiryTimer.Enabled)
                return;
            expiryTimer.Enabled = visible;
            if (visible)
                Publish();
        }

        private bool IsWindowVisible()
        {
            return dashboard != null && dashboard.Visible && dashboard.WindowState != FormWindowState.Minimized;
        }

        private void ScheduleRefresh()
        {
            refreshTimer.Stop();
            if (preferences.Interval <= 0 || Busy || EnabledIds.Length == 0)
                return;
            nextRefreshUtc = DateTime.UtcNow.AddMinutes(preferences.Interval);
            ArmRefreshTimer();
        }

        private void ArmRefreshTimer()
        {
            double remaining = (nextRefreshUtc - DateTime.UtcNow).TotalMilliseconds;
            refreshTimer.Interval = (int)Math.Max(1, Math.Min(int.MaxValue, Math.Ceiling(remaining)));
            refreshTimer.Start();
        }

        private void AcceptRead(SourceRead read)
        {
            if (stopped)
                return;
            if (read.Id == null)
            {
                sourceHistory = read.History;
                if (sourceHistory == null)
                {
                    sourceHistory = new HistoryResult();
                    foreach (string id in EnabledIds)
                        sourceHistory.Notes[id] = "History refresh failed.";
                }
                History = FilterHistory(sourceHistory, EnabledIds);
            }
            else
            {
                var result = read.Provider;
                latest[read.Id] = result;
                if (result.Success && result.Meters.Count != 0)
                {
                    cache[read.Id] = result;
                    cacheVersion++;
                }
            }
            Publish();
        }

        private void Publish()
        {
            var now = DateTime.UtcNow;
            nextResetUtc = null;
            Results.Clear();
            foreach (string id in EnabledIds)
            {
                ProviderResult reading = Present(id, now);
                if (reading != null)
                    Results.Add(id, reading);
            }
            if (IsWindowVisible())
                dashboard.RefreshView();
        }

        private ProviderResult Present(string id, DateTime now)
        {
            ProviderResult live;
            ProviderResult cached;
            List<Meter> manual;
            latest.TryGetValue(id, out live);
            cache.TryGetValue(id, out cached);
            preferences.Manual.TryGetValue(id, out manual);

            bool hasManual = manual != null && manual.Any(meter => meter != null);
            if (live == null && cached == null && !hasManual)
                return null;

            bool hasLiveMeters = live != null && live.Success && live.Meters.Count != 0;
            var reading = hasLiveMeters ? live : cached;
            var result = new ProviderResult { Id = id, Status = "Unavailable" };
            if (live != null)
            {
                result.Status = live.Status;
                result.Detail = live.Detail;
                result.Success = live.Success;
                result.UpdatedUtc = live.UpdatedUtc;
            }

            if (reading != null)
            {
                result.UpdatedUtc = reading.UpdatedUtc;
                result.Meters.AddRange(reading.Meters.Select(meter => CopyMeter(meter, meter.Label)));
                bool expired = reading.Meters.Any(meter => meter.ResetUtc.HasValue && meter.ResetUtc.Value <= now);
                if (!hasLiveMeters || expired)
                {
                    result.Success = false;
                    result.Status = "Stale";
                    string reason = expired ? "A quota reset has passed."
                        : live == null ? "Waiting for a live refresh."
                        : live.Success ? "The latest refresh returned no quota readings."
                        : "The latest refresh failed.";
                    result.Detail = Append("Showing stale quota readings. " + reason, result.Detail);
                }
                else
                {
                    foreach (var meter in reading.Meters)
                    {
                        if (meter.ResetUtc.HasValue && (!nextResetUtc.HasValue || meter.ResetUtc < nextResetUtc))
                            nextResetUtc = meter.ResetUtc;
                    }
                }
            }

            if (hasManual)
            {
                foreach (var meter in manual.Where(meter => meter != null))
                    result.Meters.Add(CopyMeter(meter, "Manual \u00b7 " + meter.Label));
                if (reading == null)
                {
                    result.Status = "Manual";
                    result.Success = false;
                    result.UpdatedUtc = DateTime.MinValue;
                }
                result.Detail = Append(result.Detail, "Manual readings are user supplied.");
            }
            return result;
        }

        private static Meter CopyMeter(Meter meter, string label)
        {
            return new Meter { Label = label, Value = meter.Value, Remaining = meter.Remaining, ResetUtc = meter.ResetUtc };
        }

        private static string Append(string text, string addition)
        {
            if (string.IsNullOrWhiteSpace(text))
                return addition;
            return string.IsNullOrWhiteSpace(addition) ? text : text + " " + addition;
        }

        private static HistoryResult FilterHistory(HistoryResult source, string[] ids)
        {
            var enabled = new HashSet<string>(ids);
            var filtered = new HistoryResult();
            if (source.Rows != null)
                filtered.Rows.AddRange(source.Rows.Where(row => row != null && enabled.Contains(row.Id)));
            if (source.Notes != null)
            {
                foreach (var note in source.Notes.Where(note => enabled.Contains(note.Key)))
                    filtered.Notes.Add(note.Key, note.Value);
            }
            return filtered;
        }

        private sealed class SourceRead
        {
            public string Id;
            public ProviderResult Provider;
            public HistoryResult History;
            public long Milliseconds;
        }

        private static async Task ReadSourcesAsync(string[] ids, Action<SourceRead> completed)
        {
            if (ids.Length == 0)
                return;

            using (var workers = new SemaphoreSlim(3))
            {
                var pending = new List<Task<SourceRead>> { ReadSourceAsync(null, workers) };
                pending.AddRange(ids.Select(id => ReadSourceAsync(id, workers)));
                while (pending.Count != 0)
                {
                    Task<SourceRead> finished = await Task.WhenAny(pending);
                    pending.Remove(finished);
                    completed(await finished);
                }
            }
        }

        private static async Task<SourceRead> ReadSourceAsync(string id, SemaphoreSlim workers)
        {
            await workers.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() => ReadSource(id)).ConfigureAwait(false);
            }
            finally
            {
                workers.Release();
            }
        }

        private static SourceRead ReadSource(string id)
        {
            var stopwatch = Stopwatch.StartNew();
            var read = new SourceRead { Id = id };
            try
            {
                if (id == null)
                    read.History = AiUsage.History.Read();
                else
                    read.Provider = Providers.Read(id);
            }
            catch (Exception)
            {
                // A failed source does not prevent other sources from publishing.
            }

            if (id != null)
            {
                var result = read.Provider ?? new ProviderResult
                {
                    Status = "Unavailable",
                    Detail = "The quota source did not complete successfully."
                };
                result.Id = id;
                result.UpdatedUtc = result.Success
                    ? (result.UpdatedUtc == DateTime.MinValue ? DateTime.UtcNow : result.UpdatedUtc.ToUniversalTime())
                    : DateTime.MinValue;
                if (result.Meters == null)
                    result.Meters = new List<Meter>();
                else
                    result.Meters.RemoveAll(meter => meter == null);
                read.Provider = result;
            }
            read.Milliseconds = stopwatch.ElapsedMilliseconds;
            return read;
        }

        private static Preferences ReadPreferences(string directory)
        {
            var prefs = new Preferences();
            XElement root = ReadXml(directory, "settings.xml", "preferences");
            if (root == null)
                return prefs;

            prefs.Pinned = ReadBool(root, "pinned", prefs.Pinned);
            prefs.Compact = ReadBool(root, "compact", prefs.Compact);
            prefs.WindowVisible = ReadBool(root, "visible", prefs.WindowVisible);
            prefs.CheckUpdates = ReadBool(root, "updates", prefs.CheckUpdates);
            prefs.Interval = Math.Max(0, ReadInt(root, "interval") ?? prefs.Interval);
            int? x = ReadInt(root, "x");
            int? y = ReadInt(root, "y");
            if (x.HasValue && y.HasValue)
                prefs.WindowLocation = new Point(x.Value, y.Value);
            var enabled = root.Element("enabled");
            if (enabled != null)
                prefs.EnabledIds = CleanIds(enabled.Elements("provider").Select(element => (string)element.Attribute("id")));
            var manual = root.Element("manual");
            if (manual != null)
            {
                foreach (var entry in manual.Elements("provider"))
                {
                    string id = (string)entry.Attribute("id");
                    if (Preferences.AllIds.Contains(id))
                        prefs.Manual[id] = ReadMeters(entry);
                }
            }
            return prefs;
        }

        private static string[] CleanIds(IEnumerable<string> ids)
        {
            return (ids ?? Enumerable.Empty<string>()).Where(Preferences.AllIds.Contains).Distinct().ToArray();
        }

        private Dictionary<string, ProviderResult> ReadCache()
        {
            var readings = new Dictionary<string, ProviderResult>();
            var root = ReadXml(directory, "quota-cache.xml", "quota");
            if (root == null)
                return readings;
            foreach (var entry in root.Elements("provider"))
            {
                string id = (string)entry.Attribute("id");
                DateTime? updated = ReadDate(entry, "updated");
                if (!Preferences.AllIds.Contains(id) || !updated.HasValue)
                    continue;
                var meters = ReadMeters(entry);
                if (meters.Count != 0)
                    readings[id] = new ProviderResult { Id = id, UpdatedUtc = updated.Value, Meters = meters };
            }
            return readings;
        }

        private XElement WriteCacheSnapshot()
        {
            return new XElement("quota", cache.Select(pair => new XElement("provider",
                new XAttribute("id", pair.Key), new XAttribute("updated", pair.Value.UpdatedUtc),
                WriteMeters(pair.Value.Meters))));
        }

        private void SaveCache(XElement snapshot, int version)
        {
            lock (cacheWriteLock)
            {
                if (version > writtenCacheVersion && WriteXml(directory, "quota-cache.xml", snapshot))
                    writtenCacheVersion = version;
            }
        }

        private static IEnumerable<XElement> WriteMeters(IEnumerable<Meter> meters)
        {
            if (meters == null)
                yield break;
            foreach (var meter in meters.Where(meter => meter != null))
            {
                yield return new XElement("meter",
                    new XAttribute("label", meter.Label ?? ""),
                    new XAttribute("value", meter.Value ?? ""),
                    meter.Remaining.HasValue ? new XAttribute("remaining", meter.Remaining.Value) : null,
                    meter.ResetUtc.HasValue ? new XAttribute("reset", meter.ResetUtc.Value) : null);
            }
        }

        private static List<Meter> ReadMeters(XElement element)
        {
            return element.Elements("meter").Select(entry => new Meter
            {
                Label = (string)entry.Attribute("label"),
                Value = (string)entry.Attribute("value"),
                Remaining = ReadDouble(entry, "remaining"),
                ResetUtc = ReadDate(entry, "reset")
            }).ToList();
        }

        private static XElement ReadXml(string directory, string file, string rootName)
        {
            try
            {
                using (var stream = File.Open(Path.Combine(directory, file), FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete))
                using (var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    MaxCharactersInDocument = 1024 * 1024
                }))
                {
                    var root = XElement.Load(reader);
                    return root.Name == rootName ? root : null;
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (XmlException) { return null; }
        }

        private static bool WriteXml(string directory, string file, XElement root)
        {
            return WriteAtomically(directory, file, temp => root.Save(temp));
        }

        internal static bool WriteAtomically(string directory, string file, Action<string> write)
        {
            string path = Path.Combine(directory, file);
            string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                Directory.CreateDirectory(directory);
                write(temp);
                if (!File.Exists(path))
                {
                    try
                    {
                        File.Move(temp, path);
                        return true;
                    }
                    catch (IOException)
                    {
                        if (!File.Exists(path))
                            throw;
                    }
                }
                File.Replace(temp, path, null);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            finally
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static bool ReadBool(XElement element, string key, bool fallback)
        {
            bool value;
            return bool.TryParse((string)element.Attribute(key), out value) ? value : fallback;
        }

        private static int? ReadInt(XElement element, string key)
        {
            int value;
            return int.TryParse((string)element.Attribute(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                ? (int?)value : null;
        }

        private static double? ReadDouble(XElement element, string key)
        {
            double value;
            return double.TryParse((string)element.Attribute(key), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                ? (double?)value : null;
        }

        private static DateTime? ReadDate(XElement element, string key)
        {
            DateTime value;
            return DateTime.TryParse((string)element.Attribute(key), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value) ? (DateTime?)value : null;
        }

        internal static int Diagnose(string directory)
        {
            var elapsed = Stopwatch.StartNew();
            var providers = new Dictionary<string, SourceRead>();
            SourceRead history = null;
            ReadSourcesAsync(Preferences.AllIds, read =>
            {
                if (read.Id == null)
                    history = read;
                else
                    providers.Add(read.Id, read);
            }).GetAwaiter().GetResult();

            var report = new StringBuilder();
            AddLine(report, "total elapsed_ms={0}", elapsed.ElapsedMilliseconds);
            foreach (string id in Preferences.AllIds)
            {
                var read = providers[id];
                var result = read.Provider;
                bool expired = result.Meters.Any(meter => meter.ResetUtc.HasValue && meter.ResetUtc.Value <= DateTime.UtcNow);
                string status = !result.Success ? "unavailable" : expired ? "stale" : "ok";
                string sourceStatus = DiagnosticStatuses.Contains(result.Status) ? result.Status : status;
                AddLine(report, "provider={0} elapsed_ms={1} status={2} source_status=\"{3}\" meters={4}",
                    id, read.Milliseconds, status, sourceStatus, result.Meters.Count);
                for (int i = 0; i < result.Meters.Count; i++)
                {
                    var meter = result.Meters[i];
                    AddLine(report, "  label=\"{0}\" remaining={1} value=\"{2}\" reset_utc={3}", DiagnosticLabel(meter.Label, i),
                        meter.Remaining.HasValue ? meter.Remaining.Value.ToString(CultureInfo.InvariantCulture) : "unknown",
                        DiagnosticValue(meter.Value),
                        meter.ResetUtc.HasValue ? meter.ResetUtc.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) : "unknown");
                }
            }

            AddLine(report, "history elapsed_ms={0} status={1}", history.Milliseconds, history.History == null ? "unavailable" : "ok");
            if (history.History != null)
            {
                var result = FilterHistory(history.History, Preferences.AllIds);
                foreach (string id in Preferences.AllIds)
                {
                    var rows = result.Rows.Where(row => row.Id == id).ToList();
                    var days = rows.Select(row => row.Day.Date).Distinct().OrderBy(day => day).ToList();
                    int priced = rows.Count(row => row.Cost.HasValue);
                    AddLine(report, "  provider={0} rows={1} days={2} first={3} last={4} models={5} note_present={6}",
                        id, rows.Count, days.Count, days.Count == 0 ? "unknown" : days[0].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        days.Count == 0 ? "unknown" : days[days.Count - 1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        rows.Select(row => row.Model).Distinct().Count(), result.Notes.ContainsKey(id));
                    AddLine(report, "  input={0} output={1} cache_read={2} cache_write={3} cost={4} priced_rows={5}",
                        rows.Sum(row => (decimal)row.Input), rows.Sum(row => (decimal)row.Output),
                        rows.Sum(row => (decimal)row.CacheRead), rows.Sum(row => (decimal)row.CacheWrite),
                        priced == 0 ? "unknown" : rows.Sum(row => row.Cost.GetValueOrDefault()).ToString(CultureInfo.InvariantCulture), priced);
                }
            }
            return WriteAtomically(directory, "diagnostics.txt", path => File.WriteAllText(path, report.ToString())) ? 0 : 1;
        }

        private static void AddLine(StringBuilder report, string format, params object[] args)
        {
            report.AppendFormat(CultureInfo.InvariantCulture, format, args).AppendLine();
        }

        private static string DiagnosticLabel(string label, int index)
        {
            // Provider responses can include arbitrary group names. Only include known quota labels.
            if (!string.IsNullOrEmpty(label))
            {
                Match tier = Regex.Match(label, @"\A(?:Fable|Opus|Sonnet|Haiku) (?:weekly|5-hour|[0-9]{1,6}-minute)\z");
                if (tier.Success)
                    return tier.Value;
                string known = DiagnosticLabels.FirstOrDefault(item => label == item || label.EndsWith(" " + item, StringComparison.Ordinal));
                if (known != null)
                    return label == known ? known : known + " (meter " + (index + 1) + ")";
                Match window = Regex.Match(label, @"(?:\A| )([0-9]{1,6}-minute)\z");
                if (window.Success)
                    return window.Groups[1].Value;
            }
            return "Meter " + (index + 1).ToString(CultureInfo.InvariantCulture);
        }

        private static string DiagnosticValue(string value)
        {
            if (value == null || value.Length > 32)
                return "unknown";
            return Regex.IsMatch(value, @"\A(?:Unlimited|Disabled|Available|None|\$?-?[0-9]{1,12}(?:\.[0-9]{1,10})?(?: USD| CNY| left| available)?)\z")
                ? value : "unknown";
        }
    }
}
