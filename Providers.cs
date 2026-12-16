using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AiUsage
{
    internal static partial class Providers
    {
        private const int CommandTimeoutMs = 8000;
        private const int MaxPayload = 256 * 1024;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly Lazy<HttpClient> BalanceClient = new Lazy<HttpClient>(() =>
            new HttpClient(new HttpClientHandler
            {
                // The standalone Framework build can otherwise use legacy TLS defaults.
                SslProtocols = SslProtocols.Tls12,
                AllowAutoRedirect = false,
                UseCookies = false
            })
            {
                Timeout = TimeSpan.FromMilliseconds(CommandTimeoutMs),
                MaxResponseContentBufferSize = MaxPayload
            });

        public static ProviderResult Read(string id)
        {
            var result = new ProviderResult { Id = id };
            try
            {
                if (id == "claude" || id == "codex")
                {
                    ProviderResult omp = OmpUsage.Read(id);
                    if (omp != null) return omp;
                }

                switch (id)
                {
                    case "codex": ReadCodex(result); break;
                    case "google": ReadGoogle(result); break;
                    case "claude": ReadClaude(result); break;
                    case "deepseek": ReadDeepSeek(result); break;
                    default:
                        result.Status = "Unknown provider";
                        result.Detail = "Use claude, codex, google or deepseek.";
                        break;
                }
            }
            catch (TimeoutException)
            {
                result.Status = "Timed out";
                result.Detail = "The usage read exceeded its eight-second timeout.";
            }
            catch (Win32Exception)
            {
                result.Status = "CLI unavailable";
                result.Detail = "Windows could not start the installed CLI.";
            }
            catch (InvalidDataException)
            {
                result.Status = "Invalid data";
                result.Detail = "The usage response exceeded the supported size.";
            }
            catch (IOException)
            {
                result.Status = "Read failed";
                result.Detail = "The usage source closed or could not be read.";
            }
            catch (UnauthorizedAccessException)
            {
                result.Status = "Read failed";
                result.Detail = "Windows denied access to the usage source.";
            }
            catch (FormatException)
            {
                result.Status = "Invalid data";
                result.Detail = "The usage source rejected the request format.";
            }
            catch (CryptographicException)
            {
                result.Status = "Key unavailable";
                result.Detail = "Windows could not decrypt the saved DeepSeek API key.";
            }

            result.Success = result.Meters.Count > 0;
            if (result.UpdatedUtc == default(DateTime)) result.UpdatedUtc = DateTime.UtcNow;
            return result;
        }

        private static void ReadCodex(ProviderResult result)
        {
            var executable = FindExecutable("codex.exe", Path.Combine(
                "Programs", "OpenAI", "Codex", "bin", "codex.exe"));
            if (executable == null)
            {
                result.Status = "Codex CLI missing";
                result.Detail = "Install Codex CLI or add codex.exe to PATH.";
                return;
            }

            using (var server = RunCommand(executable, "app-server --listen stdio://"))
            {
                var timer = Stopwatch.StartNew();
                try
                {
                    server.StandardInput.WriteLine(
                        "{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"ai_usage\",\"version\":\"1.0.0\"}}}");
                    var initialize = ReadReply(server, timer, 1);
                    if (Member(initialize, "result") == null)
                    {
                        result.Status = "App server unavailable";
                        result.Detail = "Codex app-server did not accept initialization. Check the installed CLI.";
                        return;
                    }

                    server.StandardInput.WriteLine("{\"method\":\"initialized\"}");
                    server.StandardInput.WriteLine("{\"id\":2,\"method\":\"account/rateLimits/read\"}");
                    var reply = Map(Member(ReadReply(server, timer, 2), "result"));
                    if (reply == null)
                    {
                        result.Status = "Limits unavailable";
                        result.Detail = "Codex did not return account rate limits. Check that Codex CLI is signed in to ChatGPT.";
                        return;
                    }

                    AddCodexMeters(result, reply);
                    result.Status = result.Meters.Count > 0 ? "Codex app-server" : "Limits unavailable";
                    result.Detail = "Codex account rate limits via the installed CLI.";
                    if (Member(reply, "ordinaryUsageAllowed") is bool && !True(Member(reply, "ordinaryUsageAllowed")))
                    {
                        result.Detail += " Codex currently reports that included usage is unavailable.";
                    }
                }
                finally
                {
                    StopCommand(server);
                }
            }
        }

        private static void AddCodexMeters(ProviderResult result, IDictionary<string, object> reply)
        {
            var legacy = Map(Member(reply, "rateLimits"));
            var buckets = Map(Member(reply, "rateLimitsByLimitId"));
            if (buckets == null || buckets.Count == 0)
            {
                AddCodexBucket(result, legacy, null);
            }
            else
            {
                var ids = new List<string>(buckets.Keys);
                ids.Sort(StringComparer.Ordinal);
                if (ids.Remove("codex")) ids.Insert(0, "codex");
                string legacyId = Str(Member(legacy, "limitId")) ?? "codex";
                foreach (string id in ids)
                {
                    AddCodexBucket(result, Map(buckets[id]), id);
                }
                if (!buckets.ContainsKey(legacyId)) AddCodexBucket(result, legacy, legacyId);
            }

            var resetCredits = Map(Member(reply, "rateLimitResetCredits"));
            double? count = Number(Member(resetCredits, "availableCount"));
            if (!count.HasValue) return;

            DateTime? nextExpiry = null;
            foreach (object item in ArrayItems(Member(resetCredits, "credits")))
            {
                var credit = Map(item);
                if (Str(Member(credit, "status")) != "available") continue;
                DateTime? expires = Timestamp(Member(credit, "expiresAt"));
                if (expires.HasValue && (!nextExpiry.HasValue || expires.Value < nextExpiry.Value))
                {
                    nextExpiry = expires;
                }
            }
            AddMeter(result, "Free resets", count.Value.ToString("0", Invariant) + " available",
                null, count.Value > 0 ? nextExpiry : null);
        }

        private static void AddCodexBucket(ProviderResult result, IDictionary<string, object> bucket, string id)
        {
            if (bucket == null) return;
            id = id ?? Str(Member(bucket, "limitId"));
            string name = Str(Member(bucket, "limitName")) ?? id;
            string prefix = id == null || id == "codex" ? "" : name + " ";
            AddCodexWindow(result, prefix, Map(Member(bucket, "primary")), "Primary");
            AddCodexWindow(result, prefix, Map(Member(bucket, "secondary")), "Secondary");

            var credits = Map(Member(bucket, "credits"));
            if (credits == null) return;
            double? balance = Number(Member(credits, "balance"));
            string value = null;
            object hasCredits = Member(credits, "hasCredits");
            if (True(Member(credits, "unlimited"))) value = "Unlimited";
            else if (balance.HasValue) value = balance.Value.ToString("0.##", Invariant);
            else if (hasCredits is bool) value = (bool)hasCredits ? "Available" : "None";
            AddMeter(result, prefix + "Extra credits", value, null, null);
        }

        private static void AddCodexWindow(ProviderResult result, string prefix,
            IDictionary<string, object> window, string fallbackLabel)
        {
            double? minutes = Number(Member(window, "windowDurationMins"));
            string label = fallbackLabel;
            if (minutes == 300) label = "5-hour";
            else if (minutes == 10080) label = "Weekly";
            else if (minutes.HasValue && minutes.Value > 0)
            {
                label = minutes.Value.ToString("0", Invariant) + "-minute";
            }
            AddMeter(result, prefix + label, null, 100 - Number(Member(window, "usedPercent")),
                Timestamp(Member(window, "resetsAt")));
        }

        private static void ReadGoogle(ProviderResult result)
        {
            var executable = FindExecutable("agy.exe", Path.Combine("agy", "bin", "agy.exe"));
            if (executable == null)
            {
                result.Status = "Antigravity CLI missing";
                result.Detail = "Install Antigravity CLI 1.5.22 or later and add agy.exe to PATH.";
                return;
            }

            using (var cli = RunCommand(executable, "usage --json"))
            {
                var timer = Stopwatch.StartNew();
                try
                {
                    cli.StandardInput.Close();
                    string json = ReadCommandOutput(cli.StandardOutput, timer);
                    if (!cli.WaitForExit(TimeLeft(timer))) throw new TimeoutException();
                    if (cli.ExitCode == 0) AddGoogleMeters(result, Parse(json));
                    result.Status = result.Meters.Count > 0 ? "agy usage" : "Quota unavailable";
                    result.Detail = result.Meters.Count > 0
                        ? "Model-group quotas from Antigravity CLI."
                        : "Run agy usage with Antigravity CLI 1.5.22 or later and a signed-in Google account.";
                }
                finally
                {
                    StopCommand(cli);
                }
            }
        }

        private static void AddGoogleMeters(ProviderResult result, IDictionary<string, object> root)
        {
            var command = Map(Member(root, "command"));
            var data = Map(Member(command, "data"));
            foreach (object groupItem in ArrayItems(Member(data, "groups")))
            {
                var group = Map(groupItem);
                string groupName = Str(Member(group, "name")) ?? "Model quota";
                foreach (object bucketItem in ArrayItems(Member(group, "buckets")))
                {
                    var bucket = Map(bucketItem);
                    string window = Str(Member(bucket, "window"));
                    string label = window == "weekly" ? "Weekly" : window == "5h" ? "5-hour" :
                        Str(Member(bucket, "name")) ?? "Quota";
                    bool disabled = True(Member(bucket, "disabled"));
                    double? count = Number(Member(bucket, "remaining_count"));
                    string value = disabled ? "Disabled" :
                        count.HasValue ? count.Value.ToString("0", Invariant) + " left" : null;
                    AddMeter(result, groupName + " " + label, value,
                        disabled ? null : 100 * Number(Member(bucket, "remaining_fraction")),
                        Timestamp(Member(bucket, "reset_time")));
                }
            }
        }

        private static void ReadDeepSeek(ProviderResult result)
        {
            string key = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
            if (string.IsNullOrWhiteSpace(key)) key = Connections.ReadDeepSeekKey();
            if (string.IsNullOrWhiteSpace(key))
            {
                result.Status = "API key required";
                result.Detail = "Set DEEPSEEK_API_KEY or add a DeepSeek API key in the app’s connection settings.";
                return;
            }

            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, "https://api.deepseek.com/user/balance"))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
                    using (HttpResponseMessage response = BalanceClient.Value.SendAsync(request).GetAwaiter().GetResult())
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            SetDeepSeekResponseFailure(result, response.StatusCode);
                            return;
                        }

                        AddDeepSeekMeters(result, Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult()));
                    }
                }
            }
            catch (TaskCanceledException)
            {
                SetDeepSeekTransportFailure(result, WebExceptionStatus.Timeout);
                return;
            }
            catch (HttpRequestException failure)
            {
                SetDeepSeekRequestFailure(result, failure);
                return;
            }
            catch (SystemException failure)
            {
                // Older Framework releases can either lack the setter or throw when it is used.
                if (!(failure is MissingMethodException) && !(failure is PlatformNotSupportedException)) throw;
                result.Status = "TLS unavailable";
                result.Detail = "The DeepSeek balance client requires .NET Framework 4.7.2 or later. Update .NET Framework and try again.";
                return;
            }
            if (result.Meters.Count == 0)
            {
                result.Status = "Balance unavailable";
                result.Detail = "DeepSeek did not return a recognized balance.";
            }
        }

        private static void SetDeepSeekRequestFailure(ProviderResult result, HttpRequestException failure)
        {
            for (Exception cause = failure.InnerException; cause != null; cause = cause.InnerException)
            {
                var webFailure = cause as WebException;
                if (webFailure == null) continue;

                var response = webFailure.Response as HttpWebResponse;
                if (response != null && webFailure.Status == WebExceptionStatus.ProtocolError)
                    SetDeepSeekResponseFailure(result, response.StatusCode);
                else
                    SetDeepSeekTransportFailure(result, webFailure.Status);
                return;
            }

            SetDeepSeekTransportFailure(result, WebExceptionStatus.UnknownError);
        }

        private static void SetDeepSeekTransportFailure(ProviderResult result, WebExceptionStatus status)
        {
            result.Status = "Connection failed";
            switch (status)
            {
                case WebExceptionStatus.TrustFailure:
                    result.Status = "Certificate rejected";
                    result.Detail = "Windows could not verify DeepSeek's certificate. Check the Windows date, time, and certificate trust.";
                    break;
                case WebExceptionStatus.SecureChannelFailure:
                    result.Status = "TLS connection failed";
                    result.Detail = "Windows could not negotiate TLS 1.2 with DeepSeek. Check Windows updates and whether a proxy blocks TLS.";
                    break;
                case WebExceptionStatus.Timeout:
                    result.Status = "Timed out";
                    result.Detail = "The DeepSeek balance request exceeded eight seconds. Check your connection and try again.";
                    break;
                case WebExceptionStatus.NameResolutionFailure:
                    result.Detail = "Windows could not resolve api.deepseek.com. Check your network and DNS settings.";
                    break;
                case WebExceptionStatus.ProxyNameResolutionFailure:
                    result.Detail = "Windows could not resolve the network proxy. Check your Windows proxy settings.";
                    break;
                default:
                    result.Detail = "Could not reach api.deepseek.com. Check your internet connection and any proxy or firewall.";
                    break;
            }
        }

        private static void SetDeepSeekResponseFailure(ProviderResult result, HttpStatusCode status)
        {
            switch (status)
            {
                case HttpStatusCode.Unauthorized:
                    result.Status = "API key rejected";
                    result.Detail = "DeepSeek rejected the API key (HTTP 401). Check the key in Connections or DEEPSEEK_API_KEY if set.";
                    return;
                case HttpStatusCode.Forbidden:
                    result.Status = "Access denied";
                    result.Detail = "DeepSeek denied balance access (HTTP 403). Check your DeepSeek account and API key access.";
                    return;
                case HttpStatusCode.ProxyAuthenticationRequired:
                    result.Status = "Proxy sign-in required";
                    result.Detail = "The network proxy requires authentication (HTTP 407). Check your Windows proxy settings.";
                    return;
                case HttpStatusCode.RequestTimeout:
                case HttpStatusCode.GatewayTimeout:
                    result.Status = "Timed out";
                    result.Detail = "The balance endpoint returned HTTP " + ((int)status).ToString(Invariant) + ". Try again shortly.";
                    return;
            }

            result.Status = "Balance unavailable";
            result.Detail = "The DeepSeek balance endpoint returned HTTP " + ((int)status).ToString(Invariant) + ".";
            if ((int)status == 429 || (int)status >= 500) result.Detail += " Try again shortly.";
        }

        private static void AddDeepSeekMeters(ProviderResult result, IDictionary<string, object> reply)
        {
            result.Status = "DeepSeek balance";
            result.Detail = "Current API balance. The balance endpoint reports unexpired grants in aggregate.";
            if (Member(reply, "is_available") is bool && !True(Member(reply, "is_available")))
            {
                result.Detail += " DeepSeek reports insufficient balance for API calls.";
            }
            foreach (object item in ArrayItems(Member(reply, "balance_infos")))
            {
                var balance = Map(item);
                string currency = Str(Member(balance, "currency"));
                if (currency != "USD" && currency != "CNY") continue;
                AddBalance(result, balance, "total_balance", "Total balance", currency);
                AddBalance(result, balance, "granted_balance", "Granted balance", currency);
                AddBalance(result, balance, "topped_up_balance", "Top-ups", currency);
            }
        }

        private static void AddBalance(ProviderResult result, IDictionary<string, object> data,
            string key, string label, string currency)
        {
            decimal value;
            if (decimal.TryParse(Str(Member(data, key)), NumberStyles.Number, Invariant, out value))
            {
                AddMeter(result, label, value.ToString("0.00########", Invariant) + " " + currency, null, null);
            }
        }

        private static Process RunCommand(string executable, string arguments)
        {
            var start = new ProcessStartInfo(executable, arguments)
            {
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            start.EnvironmentVariables.Remove("DEEPSEEK_API_KEY");
            Process process = Process.Start(start);
            process.BeginErrorReadLine();
            return process;
        }

        private static void StopCommand(Process process)
        {
            try { process.StandardInput.Close(); }
            catch (IOException) { }
            try
            {
                if (!process.WaitForExit(250))
                {
                    process.Kill();
                    process.WaitForExit(250);
                }
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        private static IDictionary<string, object> ReadReply(Process process, Stopwatch timer, int id)
        {
            while (true)
            {
                string line = WaitFor(process.StandardOutput.ReadLineAsync(), timer);
                if (line == null) return null;
                var reply = Parse(line);
                if (Number(Member(reply, "id")) == id) return reply;
            }
        }

        private static string ReadCommandOutput(StreamReader reader, Stopwatch timer)
        {
            var output = new StringBuilder();
            var buffer = new char[4096];
            int read;
            while ((read = WaitFor(reader.ReadAsync(buffer, 0, buffer.Length), timer)) != 0)
            {
                if (output.Length + read > MaxPayload) throw new InvalidDataException();
                output.Append(buffer, 0, read);
            }
            return output.ToString();
        }

        private static T WaitFor<T>(Task<T> task, Stopwatch timer)
        {
            if (Task.WhenAny(task, Task.Delay(TimeLeft(timer))).GetAwaiter().GetResult() != task)
            {
                throw new TimeoutException();
            }
            return task.GetAwaiter().GetResult();
        }

        private static int TimeLeft(Stopwatch timer)
        {
            return (int)Math.Max(0, CommandTimeoutMs - timer.ElapsedMilliseconds);
        }

        private static string FindExecutable(string name, string localRelativePath)
        {
            string paths = Environment.GetEnvironmentVariable("PATH") ?? "";
            char[] invalid = Path.GetInvalidPathChars();
            foreach (string part in paths.Split(Path.PathSeparator))
            {
                string directory = part.Trim().Trim('"');
                if (directory.IndexOfAny(invalid) >= 0 || !Path.IsPathRooted(directory)) continue;
                string candidate = Path.Combine(directory, name);
                if (File.Exists(candidate)) return candidate;
            }
            string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                localRelativePath);
            return File.Exists(fallback) ? fallback : null;
        }

        private static IDictionary<string, object> Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json) || json.Length > MaxPayload) return null;
            try { return Map(new JavaScriptSerializer { MaxJsonLength = MaxPayload }.DeserializeObject(json)); }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        private static IDictionary<string, object> Map(object value)
        {
            return value as IDictionary<string, object>;
        }

        private static object Member(IDictionary<string, object> value, string key)
        {
            object member;
            return value != null && value.TryGetValue(key, out member) ? member : null;
        }

        private static object[] ArrayItems(object value)
        {
            return value as object[] ?? new object[0];
        }

        private static string Str(object value)
        {
            string text = value as string;
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private static bool True(object value)
        {
            return value is bool && (bool)value;
        }

        private static double? Number(object value)
        {
            if (value == null || value is bool) return null;
            double number;
            if (double.TryParse(Convert.ToString(value, Invariant), NumberStyles.Float, Invariant, out number) &&
                !double.IsNaN(number) && !double.IsInfinity(number))
            {
                return number;
            }
            return null;
        }

        private static DateTime? Timestamp(object value)
        {
            var seconds = Number(value);
            if (seconds.HasValue) return UnixTime(seconds.Value);
            DateTimeOffset date;
            if (DateTimeOffset.TryParse(Str(value), Invariant, DateTimeStyles.AssumeUniversal, out date))
            {
                return date.UtcDateTime;
            }
            return null;
        }

        private static DateTime? UnixTime(double seconds)
        {
            if (seconds <= 0 || seconds >= (DateTime.MaxValue - Epoch).TotalSeconds) return null;
            return Epoch.AddSeconds(seconds);
        }

        private static void AddMeter(ProviderResult result, string label, string value,
            double? remaining, DateTime? date)
        {
            if (value == null && !remaining.HasValue && !date.HasValue) return;
            result.Meters.Add(new Meter
            {
                Label = label,
                Value = value,
                Remaining = remaining.HasValue ? Math.Max(0, Math.Min(100, remaining.Value)) : (double?)null,
                ResetUtc = date
            });
        }
    }
}
