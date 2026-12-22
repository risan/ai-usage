using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Threading.Tasks;

namespace AiUsage
{
    // Providers read over HTTPS with an API key.
    internal static partial class Providers
    {
        private sealed class KeyedApi
        {
            public string Id, Name, Host, Variable;
        }

        private static readonly KeyedApi DeepSeek = new KeyedApi
        {
            Id = "deepseek", Name = "DeepSeek", Host = "api.deepseek.com", Variable = "DEEPSEEK_API_KEY"
        };
        private static readonly KeyedApi OpenRouter = new KeyedApi
        {
            Id = "openrouter", Name = "OpenRouter", Host = "openrouter.ai", Variable = "OPENROUTER_API_KEY"
        };

        private static readonly Lazy<HttpClient> KeyedClient = new Lazy<HttpClient>(() =>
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

        // Provider tools have no use for these keys.
        internal static void RemoveKeys(ProcessStartInfo start)
        {
            start.EnvironmentVariables.Remove(DeepSeek.Variable);
            start.EnvironmentVariables.Remove(OpenRouter.Variable);
        }

        private static void ReadDeepSeek(ProviderResult result)
        {
            string key = FindKey(result, DeepSeek);
            if (key == null) return;
            var reply = Fetch(result, DeepSeek, "/user/balance", key);
            if (reply == null) return;

            AddDeepSeekMeters(result, reply);
            if (result.Meters.Count == 0) SetUnrecognized(result, DeepSeek);
        }

        private static void ReadOpenRouter(ProviderResult result)
        {
            string key = FindKey(result, OpenRouter);
            if (key == null) return;
            // Some organization keys cannot read account credits, so that request can fail by itself.
            var creditResult = new ProviderResult();
            var credits = Task.Run(() => Fetch(creditResult, OpenRouter, "/api/v1/credits", key));
            var reply = Fetch(result, OpenRouter, "/api/v1/key", key);
            var creditReply = credits.GetAwaiter().GetResult();
            if (reply == null) return;

            AddOpenRouterMeters(result, Map(Member(reply, "data")), Map(Member(creditReply, "data")),
                creditResult.Status == "Access denied", DateTime.UtcNow);
            if (result.Meters.Count == 0) SetUnrecognized(result, OpenRouter);
        }

        private static string FindKey(ProviderResult result, KeyedApi api)
        {
            string key = Environment.GetEnvironmentVariable(api.Variable);
            if (string.IsNullOrWhiteSpace(key)) key = Connections.ReadApiKey(api.Id);
            if (!string.IsNullOrWhiteSpace(key)) return key.Trim();

            result.Status = "API key required";
            result.Detail = "Add your " + api.Name + " API key in Settings > Connections or set " + api.Variable + ".";
            return null;
        }

        // Returns null after recording the reason in the result.
        private static IDictionary<string, object> Fetch(ProviderResult result, KeyedApi api, string path, string key)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, "https://" + api.Host + path))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    using (HttpResponseMessage response = KeyedClient.Value.SendAsync(request).GetAwaiter().GetResult())
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            SetResponseFailure(result, api, response.StatusCode);
                            return null;
                        }

                        var reply = Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                        if (reply == null) SetUnrecognized(result, api);
                        return reply;
                    }
                }
            }
            catch (TaskCanceledException)
            {
                SetTransportFailure(result, api, WebExceptionStatus.Timeout);
            }
            catch (HttpRequestException failure)
            {
                SetRequestFailure(result, api, failure);
            }
            catch (SystemException failure)
            {
                // Older Framework releases can either lack the setter or throw when it is used.
                if (!(failure is MissingMethodException) && !(failure is PlatformNotSupportedException)) throw;
                result.Status = "TLS unavailable";
                result.Detail = api.Name + " requires .NET Framework 4.7.2 or later. Update .NET Framework and try again.";
            }
            return null;
        }

        private static void SetUnrecognized(ProviderResult result, KeyedApi api)
        {
            result.Status = "Balance unavailable";
            result.Detail = api.Name + " did not return a recognized balance.";
        }

        private static void SetRequestFailure(ProviderResult result, KeyedApi api, HttpRequestException failure)
        {
            for (Exception cause = failure.InnerException; cause != null; cause = cause.InnerException)
            {
                var webFailure = cause as WebException;
                if (webFailure == null) continue;

                var response = webFailure.Response as HttpWebResponse;
                if (response != null && webFailure.Status == WebExceptionStatus.ProtocolError)
                    SetResponseFailure(result, api, response.StatusCode);
                else
                    SetTransportFailure(result, api, webFailure.Status);
                return;
            }

            SetTransportFailure(result, api, WebExceptionStatus.UnknownError);
        }

        private static void SetTransportFailure(ProviderResult result, KeyedApi api, WebExceptionStatus status)
        {
            result.Status = "Connection failed";
            switch (status)
            {
                case WebExceptionStatus.TrustFailure:
                    result.Status = "Certificate rejected";
                    result.Detail = "Windows could not verify " + api.Name + "'s certificate. Check the Windows date, time, and certificate trust.";
                    break;
                case WebExceptionStatus.SecureChannelFailure:
                    result.Status = "TLS connection failed";
                    result.Detail = "Windows could not negotiate TLS 1.2 with " + api.Name + ". Check Windows updates and whether a proxy blocks TLS.";
                    break;
                case WebExceptionStatus.Timeout:
                    result.Status = "Timed out";
                    result.Detail = "The " + api.Name + " balance request exceeded eight seconds. Check your connection and try again.";
                    break;
                case WebExceptionStatus.NameResolutionFailure:
                    result.Detail = "Windows could not resolve " + api.Host + ". Check your network and DNS settings.";
                    break;
                case WebExceptionStatus.ProxyNameResolutionFailure:
                    result.Detail = "Windows could not resolve the network proxy. Check your Windows proxy settings.";
                    break;
                default:
                    result.Detail = "Could not reach " + api.Host + ". Check your internet connection and any proxy or firewall.";
                    break;
            }
        }

        private static void SetResponseFailure(ProviderResult result, KeyedApi api, HttpStatusCode status)
        {
            switch (status)
            {
                case HttpStatusCode.Unauthorized:
                    result.Status = "API key rejected";
                    result.Detail = api.Name + " rejected the API key (HTTP 401). Check the key in Connections or " + api.Variable + " if set.";
                    return;
                case HttpStatusCode.Forbidden:
                    result.Status = "Access denied";
                    result.Detail = api.Name + " denied balance access (HTTP 403). Check your " + api.Name + " account and API key access.";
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
            result.Detail = "The " + api.Name + " balance endpoint returned HTTP " + ((int)status).ToString(Invariant) + ".";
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

        private static void AddOpenRouterMeters(ProviderResult result, IDictionary<string, object> key,
            IDictionary<string, object> credits, bool creditsDenied, DateTime nowUtc)
        {
            double? total = Number(Member(credits, "total_credits"));
            double? used = Number(Member(credits, "total_usage"));
            bool hasCredits = total.HasValue && used.HasValue;
            if (hasCredits) AddMeter(result, "Credits", Dollars(total.Value - used.Value), null, null);
            double? granted = Number(Member(credits, "grant_credits"));
            if (granted.HasValue)
                AddMeter(result, "Granted credits", Dollars(granted.Value - (Number(Member(credits, "grant_usage")) ?? 0)), null, null);

            string period = Str(Member(key, "limit_reset"));
            AddAllowance(result, PeriodLabel(period, "Key limit"), Number(Member(key, "limit")),
                Number(Member(key, "limit_remaining")), PeriodEnd(period, nowUtc));

            // An organization can enforce a budget that runs out before the key's own limit.
            var budget = Map(Member(key, "effective_budget"));
            if (budget != null && Str(Member(budget, "scope")) != "key_limit")
                AddAllowance(result, PeriodLabel(Str(Member(budget, "reset_interval")), "Budget"),
                    Number(Member(budget, "limit_usd")), Number(Member(budget, "remaining_usd")),
                    Timestamp(Member(budget, "resets_at")));

            var free = Map(Member(key, "free_model_daily_requests"));
            double? requests = Number(Member(free, "limit")), left = Number(Member(free, "remaining"));
            if (True(Member(key, "is_free_tier")) && requests > 0 && left.HasValue)
                AddMeter(result, "Free requests", left.Value.ToString("0", Invariant) + " of " +
                    requests.Value.ToString("0", Invariant) + " left", left.Value * 100 / requests.Value,
                    PeriodEnd("daily", nowUtc));

            AddSpend(result, "Spent today", Member(key, "usage_daily"));
            AddSpend(result, "Spent this month", Member(key, "usage_monthly"));

            result.Status = hasCredits ? "OpenRouter credits" : "OpenRouter key";
            result.Detail = "Limits and spending are for this API key only. Days, weeks and months follow UTC.";
            if (creditsDenied)
                result.Detail += " Account credits need a management key or one created by an organization admin.";
            else if (!hasCredits)
                result.Detail += " OpenRouter did not return account credits this time.";
        }

        private static void AddAllowance(ProviderResult result, string label, double? limit, double? remaining, DateTime? reset)
        {
            if (!limit.HasValue || !remaining.HasValue) return;
            double left = Math.Max(0, remaining.Value);
            AddMeter(result, label, Dollars(left) + " of " + Dollars(limit.Value) + " left",
                limit.Value > 0 ? left * 100 / limit.Value : 0, reset);
        }

        private static void AddSpend(ProviderResult result, string label, object value)
        {
            double? spent = Number(value);
            if (spent.HasValue) AddMeter(result, label, Dollars(spent.Value), null, null);
        }

        private static string Dollars(double value)
        {
            // Small amounts keep enough digits to show that something was spent.
            return value.ToString(Math.Abs(value) < 1 ? "0.00##" : "0.00", Invariant) + " USD";
        }

        private static string PeriodLabel(string period, string name)
        {
            string prefix = period == "daily" ? "Daily " : period == "weekly" ? "Weekly " : period == "monthly" ? "Monthly " : null;
            return prefix == null ? name : prefix + name.ToLowerInvariant();
        }

        // OpenRouter limits roll over at midnight UTC, and its weeks start on Monday.
        private static DateTime? PeriodEnd(string period, DateTime nowUtc)
        {
            DateTime today = nowUtc.Date;
            switch (period)
            {
                case "daily": return today.AddDays(1);
                case "weekly": return today.AddDays(7 - ((int)today.DayOfWeek + 6) % 7);
                case "monthly": return today.AddDays(1 - today.Day).AddMonths(1);
                default: return null;
            }
        }
    }
}
