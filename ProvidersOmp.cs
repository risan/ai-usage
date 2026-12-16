using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AiUsage
{
    internal static class OmpUsage
    {
        private const int TimeoutMs = 8000;
        private const int MaxPayload = 256 * 1024;
        private const string Arguments = "--cd ~ --exec sh -c \"exec timeout -k 1s 7s \\\"$HOME/.local/bin/omp\\\" usage --no-extensions --json --redact\"";
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan MaxReportAge = TimeSpan.FromMinutes(10);
        private static readonly object CacheLock = new object();
        private static readonly Stopwatch CacheAge = new Stopwatch();
        private static ProviderResult claude;
        private static ProviderResult codex;

        public static ProviderResult Read(string id)
        {
            if (id != "claude" && id != "codex") return null;
            if (Environment.GetEnvironmentVariable("AIUSAGE_WSL") == "0") return null;

            lock (CacheLock)
            {
                if (!CacheAge.IsRunning || CacheAge.Elapsed >= CacheLifetime)
                {
                    var root = ReadUsage();
                    DateTime now = DateTime.UtcNow;
                    claude = ReadReport(root, "claude", "anthropic", now);
                    codex = ReadReport(root, "codex", "openai-codex", now);
                    CacheAge.Restart();
                }

                return CopyCurrent(id == "claude" ? claude : codex, DateTime.UtcNow);
            }
        }

        private static IDictionary<string, object> ReadUsage()
        {
            try
            {
                if (!WslHistory.IsRunning()) return null;
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"), Arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                start.EnvironmentVariables.Remove("DEEPSEEK_API_KEY");
                using (Process process = Process.Start(start))
                {
                    if (process == null) return null;
                    var timer = Stopwatch.StartNew();
                    try
                    {
                        process.StandardInput.Close();
                        Task<string> output = ReadOutput(process.StandardOutput);
                        Task error = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                        Task streams = Task.WhenAll(output, error);
                        if (Task.WhenAny(streams, Task.Delay(TimeLeft(timer))).GetAwaiter().GetResult() != streams)
                            return null;
                        streams.GetAwaiter().GetResult();
                        if (!process.WaitForExit(TimeLeft(timer)) || process.ExitCode != 0) return null;

                        string json = output.GetAwaiter().GetResult();
                        return Map(new JavaScriptSerializer { MaxJsonLength = MaxPayload }.DeserializeObject(json));
                    }
                    finally
                    {
                        Stop(process);
                    }
                }
            }
            catch (TimeoutException) { return null; }
            catch (Win32Exception) { return null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        private static async Task<string> ReadOutput(StreamReader reader)
        {
            var output = new StringBuilder();
            var buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
            {
                if (output.Length + read > MaxPayload) throw new IOException("OMP output exceeded the supported size.");
                output.Append(buffer, 0, read);
            }
            return output.ToString();
        }

        private static int TimeLeft(Stopwatch timer)
        {
            return (int)Math.Max(0, TimeoutMs - timer.ElapsedMilliseconds);
        }

        private static void Stop(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(250);
                }
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        private static ProviderResult ReadReport(IDictionary<string, object> root, string id, string provider, DateTime now)
        {
            IDictionary<string, object> report = null;
            foreach (object item in Items(Member(root, "reports")))
            {
                var candidate = Map(item);
                if (Text(candidate, "provider") != provider) continue;
                if (report != null) return null;
                report = candidate;
            }

            DateTime? fetched = Milliseconds(Member(report, "fetchedAt"));
            if (!fetched.HasValue || !IsCurrent(fetched.Value, now) || Equals(Member(report, "stale"), true))
                return null;

            var result = new ProviderResult
            {
                Id = id,
                Status = "OMP in WSL",
                Detail = "Usage reported by the signed-in provider account in OMP.",
                UpdatedUtc = fetched.Value,
                Success = true
            };
            foreach (object item in Items(Member(report, "limits")))
            {
                AddLimit(result, Map(item), now);
            }
            AddResetCredits(result, Map(Member(report, "resetCredits")), now);
            return result.Meters.Count == 0 ? null : result;
        }

        private static void AddLimit(ProviderResult result, IDictionary<string, object> limit, DateTime now)
        {
            string status = Text(limit, "status");
            if (status == "inactive" || status == "disabled" || status == "unknown") return;

            var amount = Map(Member(limit, "amount"));
            double? remaining = Number(Member(amount, "remaining"));
            if (Text(amount, "unit") != "percent" || !remaining.HasValue) return;

            var window = Map(Member(limit, "window"));
            object rawReset = Member(window, "resetsAt");
            DateTime? reset = Milliseconds(rawReset);
            if (rawReset != null && (!reset.HasValue || reset.Value <= now)) return;

            double? duration = Number(Member(window, "durationMs"));
            string label;
            if (duration == 604800000) label = "Weekly";
            else if (duration == 18000000) label = "5-hour";
            else if (duration >= 60000 && duration % 60000 == 0)
                label = (duration.Value / 60000).ToString("0", Invariant) + "-minute";
            else return;

            string tier = Text(Map(Member(limit, "scope")), "tier");
            switch (tier)
            {
                case "fable": label = "Fable " + label.ToLowerInvariant(); break;
                case "opus": label = "Opus " + label.ToLowerInvariant(); break;
                case "sonnet": label = "Sonnet " + label.ToLowerInvariant(); break;
                case "haiku": label = "Haiku " + label.ToLowerInvariant(); break;
                case null: break;
                default: return;
            }
            result.Meters.Add(new Meter
            {
                Label = label,
                Remaining = Math.Max(0, Math.Min(100, remaining.Value)),
                ResetUtc = reset
            });
        }

        private static void AddResetCredits(ProviderResult result, IDictionary<string, object> credits, DateTime now)
        {
            double? count = Number(Member(credits, "availableCount"));
            if (!count.HasValue || count < 0 || count % 1 != 0) return;

            DateTime? nextExpiry = null;
            double detailed = 0;
            double fable = 0;
            foreach (object item in Items(Member(credits, "credits")))
            {
                var credit = Map(item);
                string status = Text(credit, "status");
                double? remaining = Number(Member(credit, "remainingCount"));
                // OMP includes blocked, unspent Claude grants in availableCount.
                bool blockedClaudeGrant = result.Id == "claude" && status == "unavailable" && remaining.HasValue;
                if (status != "available" && !blockedClaudeGrant) continue;
                double units = remaining ?? 1;
                if (units <= 0 || units % 1 != 0) continue;
                detailed += units;

                DateTimeOffset expiry;
                if (DateTimeOffset.TryParse(Text(credit, "expiresAt"), Invariant, DateTimeStyles.AssumeUniversal, out expiry))
                {
                    if (expiry.UtcDateTime <= now && count > 0) return;
                    if (!nextExpiry.HasValue || expiry.UtcDateTime < nextExpiry.Value) nextExpiry = expiry.UtcDateTime;
                }
                if (MentionsFable(Text(credit, "title")) || MentionsFable(Text(credit, "program"))) fable += units;
            }

            result.Meters.Add(new Meter
            {
                Label = result.Id == "claude" && count > 0 && count == detailed && count == fable
                    ? "Fable resets" : "Free resets",
                Value = count.Value.ToString("0", Invariant) + " available",
                ResetUtc = count > 0 ? nextExpiry : null
            });
        }

        private static bool MentionsFable(string text)
        {
            return text != null && text.IndexOf("fable", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static ProviderResult CopyCurrent(ProviderResult reading, DateTime now)
        {
            if (reading == null || !IsCurrent(reading.UpdatedUtc, now)) return null;
            var copy = new ProviderResult
            {
                Id = reading.Id,
                Status = reading.Status,
                Detail = reading.Detail,
                UpdatedUtc = reading.UpdatedUtc,
                Success = true
            };
            foreach (Meter meter in reading.Meters)
            {
                if (meter.ResetUtc.HasValue && meter.ResetUtc.Value <= now) continue;
                copy.Meters.Add(new Meter
                {
                    Label = meter.Label,
                    Remaining = meter.Remaining,
                    Value = meter.Value,
                    ResetUtc = meter.ResetUtc
                });
            }
            return copy.Meters.Count == 0 ? null : copy;
        }

        private static bool IsCurrent(DateTime fetched, DateTime now)
        {
            return fetched <= now.AddSeconds(30) && now - fetched <= MaxReportAge;
        }

        private static DateTime? Milliseconds(object value)
        {
            double? milliseconds = Number(value);
            if (!milliseconds.HasValue || milliseconds <= 0 || milliseconds > 253402300799999L) return null;
            return DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds.Value).UtcDateTime;
        }

        private static IDictionary<string, object> Map(object value)
        {
            return value as IDictionary<string, object>;
        }

        private static object[] Items(object value)
        {
            return value as object[] ?? new object[0];
        }

        private static object Member(IDictionary<string, object> source, string key)
        {
            object value;
            return source != null && source.TryGetValue(key, out value) ? value : null;
        }

        private static string Text(IDictionary<string, object> source, string key)
        {
            return Member(source, key) as string;
        }

        private static double? Number(object value)
        {
            if (!(value is int) && !(value is long) && !(value is decimal) && !(value is double)) return null;
            double number = Convert.ToDouble(value, Invariant);
            return double.IsNaN(number) || double.IsInfinity(number) ? (double?)null : number;
        }
    }
}
