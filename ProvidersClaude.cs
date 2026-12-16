using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace AiUsage
{
    internal static partial class Providers
    {
        private static string ClaudeStatusPath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AiUsage", "claude-status.json");
            }
        }

        public static int CaptureClaudeStatus(TextReader input)
        {
            try
            {
                var payload = Parse(ReadStatusInput(input));
                var rates = Map(Member(payload, "rate_limits"));
                var snapshot = new Dictionary<string, object>();
                CaptureClaudeWindow(snapshot, rates, "five_hour", false);
                CaptureClaudeWindow(snapshot, rates, "seven_day", false);
                CaptureClaudeWindow(snapshot, rates, "spend_limit", true);

                var result = new ProviderResult();
                DateTime now = DateTime.UtcNow;
                AddClaudeMeters(result, snapshot, now, now);
                if (result.Meters.Count == 0) return 0;

                snapshot["captured_at"] = (now - Epoch).TotalSeconds;
                SaveClaudeStatus(new JavaScriptSerializer().Serialize(snapshot));
                var display = new List<string>();
                foreach (var meter in result.Meters)
                {
                    string value = meter.Value ?? (meter.Remaining.Value.ToString("0", Invariant) + "% left");
                    display.Add(meter.Label + " " + value);
                }
                Console.WriteLine(string.Join(" | ", display));
                return 0;
            }
            catch (IOException) { return 1; }
            catch (UnauthorizedAccessException) { return 1; }
        }

        private static void ReadClaude(ProviderResult result)
        {
            IDictionary<string, object> snapshot;
            try
            {
                using (var file = File.Open(ClaudeStatusPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file, Encoding.UTF8))
                {
                    snapshot = Parse(ReadStatusInput(reader));
                }
            }
            catch (FileNotFoundException) { snapshot = null; }
            catch (DirectoryNotFoundException) { snapshot = null; }

            DateTime now = DateTime.UtcNow;
            DateTime? captured = Timestamp(Member(snapshot, "captured_at"));
            if (!captured.HasValue || captured.Value > now)
            {
                result.Status = "Waiting for status line";
                result.Detail = "Connect the Claude Code status line and use a regular Claude Code session.";
                return;
            }

            result.UpdatedUtc = captured.Value;
            AddClaudeMeters(result, snapshot, captured.Value, now);
            result.Status = result.Meters.Count > 0 ? "Claude status line" : "Snapshot expired";
            result.Detail = result.Meters.Count > 0
                ? "Latest quota data reported by the connected Claude Code status line."
                : "The previous Claude Code usage windows expired. The next quota snapshot comes from a regular Claude Code session.";
        }

        private static void CaptureClaudeWindow(IDictionary<string, object> snapshot,
            IDictionary<string, object> rates, string key, bool spend)
        {
            var window = Map(Member(rates, key));
            if (window == null) return;
            var captured = new Dictionary<string, object>();
            captured["used_percentage"] = Number(Member(window, "used_percentage"));
            captured["resets_at"] = Number(Member(window, "resets_at"));
            if (spend)
            {
                captured["used_usd"] = Number(Member(window, "used_usd"));
                captured["limit_usd"] = Number(Member(window, "limit_usd"));
            }
            snapshot[key] = captured;
        }

        private static void AddClaudeMeters(ProviderResult result, IDictionary<string, object> snapshot,
            DateTime captured, DateTime now)
        {
            AddClaudeWindow(result, snapshot, "five_hour", "5-hour", captured.AddHours(5), now);
            AddClaudeWindow(result, snapshot, "seven_day", "Weekly", captured.AddDays(7), now);
            AddClaudeWindow(result, snapshot, "spend_limit", "Gateway spend", captured.AddHours(1), now);
        }

        private static void AddClaudeWindow(ProviderResult result, IDictionary<string, object> snapshot,
            string key, string label, DateTime staleAfter, DateTime now)
        {
            var window = Map(Member(snapshot, key));
            if (window == null) return;
            DateTime? reset = Timestamp(Member(window, "resets_at"));
            if ((reset ?? staleAfter) <= now) return;

            double? remaining = 100 - Number(Member(window, "used_percentage"));
            double? used = Number(Member(window, "used_usd"));
            double? limit = Number(Member(window, "limit_usd"));
            string value = used.HasValue && limit.HasValue
                ? "$" + Math.Max(0, limit.Value - used.Value).ToString("0.00", Invariant) + " left"
                : null;
            if (remaining.HasValue || value != null) AddMeter(result, label, value, remaining, reset);
        }

        private static string ReadStatusInput(TextReader input)
        {
            var payload = new StringBuilder();
            var buffer = new char[4096];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (payload.Length + read > MaxPayload) return null;
                payload.Append(buffer, 0, read);
            }
            return payload.ToString();
        }

        private static void SaveClaudeStatus(string json)
        {
            string path = ClaudeStatusPath;
            string folder = Path.GetDirectoryName(path);
            Directory.CreateDirectory(folder);
            string temporary = Path.Combine(folder, "claude-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temporary, json);
                if (!File.Exists(path))
                {
                    try
                    {
                        File.Move(temporary, path);
                        return;
                    }
                    catch (IOException)
                    {
                        if (!File.Exists(path)) throw;
                    }
                }
                File.Replace(temporary, path, null);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }
}
