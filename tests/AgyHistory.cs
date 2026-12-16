using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AiUsage
{
    internal static class AgyHistoryTests
    {
        [STAThread]
        private static void Main(string[] args)
        {
            string root = Path.Combine(Path.GetFullPath(args[0]), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            CheckConnections(root);
            CheckHistory(root);
            CheckCosts(root);
            Console.WriteLine("Antigravity settings and history fixtures passed.");
        }

        private static void CheckConnections(string root)
        {
            string path = Path.Combine(root, "settings.json");
            string hostDirectory = Path.Combine(root, "AiUsage host (test)");
            Directory.CreateDirectory(hostDirectory);
            string host = Path.Combine(hostDirectory, "AiUsage.exe");
            File.Copy(Application.ExecutablePath, host);
            string priorHost = Environment.GetEnvironmentVariable("AIUSAGE_HOST_PATH");
            try
            {
                Environment.SetEnvironmentVariable("AIUSAGE_HOST_PATH", null);
                Expect(Connections.HostExecutablePath() == Application.ExecutablePath, "standalone executable fallback");
                Environment.SetEnvironmentVariable("AIUSAGE_HOST_PATH", "relative\\AiUsage.exe");
                ExpectThrows<IOException>(() => Connections.HostExecutablePath(), "invalid host path");
                Environment.SetEnvironmentVariable("AIUSAGE_HOST_PATH", host);
                string executable = Connections.HostExecutablePath();
                Expect(executable == host, "native host executable");

                const string source = "{\r\n  \"other\": { \"nested\" : [1, 2] }\r\n}\r\n";
                File.WriteAllText(path, source, new UTF8Encoding(true));
                byte[] original = File.ReadAllBytes(path);
                var connection = new AgyConnection(path, executable);
                Expect(connection.CanEnable && !connection.Installed, "default is off");
                string backup = connection.Write(true);
                string updated = File.ReadAllText(path);
                Expect(File.ReadAllBytes(backup).SequenceEqual(original), "backup preserves exact bytes");
                Expect(updated.Contains("  \"other\": { \"nested\" : [1, 2] }\r\n"), "unrelated formatting");
                var json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(updated);
                var status = (Dictionary<string, object>)json["statusLine"];
                string command = "\"" + host + "\" --agy-status";
                Expect((string)status["command"] == command && (string)status["type"] == "command" &&
                    (bool)status["stack_with_default"], "Antigravity command and default status line");

                connection = new AgyConnection(path, executable);
                Expect(connection.Installed && !connection.CanEnable, "owned status line detection");
                connection.Write(false);
                Expect(File.ReadAllBytes(path).SequenceEqual(original), "enable and disable preserve original settings bytes");

                connection = new AgyConnection(path, executable);
                string custom = updated.Replace("\"stack_with_default\": true", "\"stack_with_default\": false");
                File.WriteAllText(path, custom);
                ExpectThrows<IOException>(() => connection.Write(true), "concurrent edit is preserved");
                connection = new AgyConnection(path, executable);
                Expect(!connection.CanEnable && !connection.Installed, "custom status line is not owned");
                ExpectThrows<IOException>(() => connection.Write(false), "custom status line cannot be removed");
                ExpectThrows<IOException>(() => connection.Write(true), "custom status line cannot be replaced");
                Expect(File.ReadAllText(path) == custom, "custom settings unchanged");

                string claudePath = Path.Combine(root, "claude.json");
                new ClaudeConnection(claudePath, executable).Write(true);
                Expect(new ClaudeConnection(claudePath, host).Installed, "Claude still owns its two-field status line");
                Expect(File.ReadAllText(claudePath).Contains(host.Replace('\\', '/') + "\\\" --claude-status"), "Claude command uses native host");
            }
            finally { Environment.SetEnvironmentVariable("AIUSAGE_HOST_PATH", priorHost); }
        }

        private static void CheckHistory(string root)
        {
            DateTime today = new DateTime(2026, 12, 16);
            DateTime first = today.AddDays(-29);
            string folder = Path.Combine(root, "agy");
            Directory.CreateDirectory(folder);
            string session = Path.Combine(folder, new string('a', 64) + ".tsv");
            File.WriteAllText(session,
                Sample(first.AddDays(-1).AddHours(23), 100, 35, "old") +
                Sample(first.AddHours(1), 120, 40, "Gemini α (Medium)") +
                Sample(first.AddHours(1), 120, 40, "Gemini α (Medium)") +
                Sample(today, 105, 42, "new") +
                Sample(today, 119, 40, "new") +
                "broken record\n" +
                Sample(today, 122, 41, "new") +
                Sample(today, 127, 44, "new") +
                Sample(today, 150, 50, "new").TrimEnd('\n'));
            File.WriteAllText(Path.Combine(folder, new string('b', 64) + ".tsv"),
                Sample(today, 0, 0, "unknown") + Sample(today, 3, 9, "new"));
            File.WriteAllText(Path.Combine(folder, new string('c', 64) + ".tsv"), Sample(today, 500, 600, "ignored"));
            File.WriteAllText(Path.Combine(folder, "other.tsv"), Sample(today, 0, 0, "ignored") + Sample(today, 1, 1, "ignored"));

            using (FileStream writer = File.Open(session, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                var result = new HistoryResult();
                const string wsl = "WSL: original Google note";
                result.Notes.Add("google", wsl);
                result.Rows.Add(new Usage { Id = "google", Day = today, Model = "wsl", Input = 700 });
                History.AppendAgy(result, folder, today);
                Expect(result.Rows.Count == 3 && result.Rows[0].Input == 700, "WSL rows preserved");
                ExpectRow(result.Rows[1], first, "Gemini α (Medium)", 20, 5);
                ExpectRow(result.Rows[2], today, "new", 10, 13);
                Expect(result.Notes["google"].EndsWith(wsl) && result.Notes["google"].Contains("backfilled"), "WSL note and capture scope");
            }
        }

        private static string Sample(DateTime day, long input, long output, string model)
        {
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            long seconds = (day.ToUniversalTime() - epoch).Ticks / TimeSpan.TicksPerSecond;
            return string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t{2}\t{3}\n", seconds, input, output, model);
        }

        private static void CheckCosts(string root)
        {
            DateTime today = new DateTime(2026, 12, 16);
            string folder = Path.Combine(root, "agy-cost");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, new string('d', 64) + ".tsv"),
                PricedSample(today.AddDays(-1), 100, "old", "0.13") +
                PricedSample(today, 105, "model", "0.17") +
                PricedSample(today, 106, "model", "0.15") +
                PricedSample(today, 108, "model", "0.171") +
                Sample(today, 110, 0, "model") +
                PricedSample(today, 112, "model", "0.2") +
                PricedSample(today, 113, "model", "2.2e-1") +
                PricedSample(today, 113, "cost-only", "0.221") +
                PricedSample(today, 114, "model", "-1") +
                PricedSample(today, 115, "model", "0.23"));

            var result = new HistoryResult();
            History.AppendAgy(result, folder, today);
            Expect(result.Rows.Count == 3, "priced, unpriced, and cost-only rows");
            Usage costOnly = result.Rows.Single(row => row.Model == "cost-only");
            Expect(costOnly.Cost == 0.001 && costOnly.Input == 0 && costOnly.Output == 0, "cost-only delta");
            Usage priced = result.Rows.Single(row => row.Model == "model" && row.Cost.HasValue);
            Expect(priced.Cost == 0.061 && priced.Input == 9 && priced.Output == 0, "priced deltas and rollback");
            Usage unpriced = result.Rows.Single(row => row.Model == "model" && !row.Cost.HasValue);
            ExpectRow(unpriced, today, "model", 6, 0);
        }

        private static string PricedSample(DateTime day, long input, string model, string usd)
        {
            return Sample(day, input, 0, model).TrimEnd('\n') + "\t" + usd + "\n";
        }

        private static void ExpectRow(Usage row, DateTime day, string model, long input, long output)
        {
            Expect(row.Id == "google" && row.Day == day && row.Model == model && row.Input == input && row.Output == output &&
                row.CacheRead == 0 && row.CacheWrite == 0 && !row.Cost.HasValue, "usage row for " + model);
        }

        private static void ExpectThrows<T>(Action action, string description) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new InvalidOperationException("Expected " + typeof(T).Name + " for " + description);
        }

        private static void Expect(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Failed fixture: " + description);
        }
    }
}
