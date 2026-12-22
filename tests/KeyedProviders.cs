using System;
using System.IO;
using System.Linq;
using System.Text;

namespace AiUsage
{
    internal static partial class Providers
    {
        internal static ProviderResult ReadOpenRouterFixture(string key, string credits, bool denied, DateTime nowUtc)
        {
            var result = new ProviderResult();
            AddOpenRouterMeters(result, Map(Member(Parse(key), "data")), Map(Member(Parse(credits), "data")), denied, nowUtc);
            return result;
        }

        internal static ProviderResult ReadDeepSeekFixture(string reply)
        {
            var result = new ProviderResult();
            AddDeepSeekMeters(result, Parse(reply));
            return result;
        }

        internal static DateTime? PeriodEndFixture(string period, DateTime nowUtc)
        {
            return PeriodEnd(period, nowUtc);
        }
    }

    internal static class KeyedProviderTests
    {
        private static readonly DateTime Now = new DateTime(2026, 12, 22, 15, 30, 0, DateTimeKind.Utc); // Tuesday

        [STAThread]
        private static void Main(string[] args)
        {
            CheckOpenRouter();
            CheckPeriods();
            CheckDeepSeek();
            CheckKeys(args[0]);
            Console.WriteLine("Keyed provider fixtures passed.");
        }

        private static void CheckOpenRouter()
        {
            const string credits = @"{""data"":{""total_credits"":100.5,""total_usage"":25.75}}";
            var result = Providers.ReadOpenRouterFixture(@"{""data"":{""label"":""sk-or-v1-abc...123"",""limit"":500,
                ""limit_reset"":""weekly"",""limit_remaining"":406.54343450199997,""usage"":420.006262049,
                ""usage_daily"":0.00421,""usage_monthly"":420.006262049,""is_free_tier"":false,
                ""effective_budget"":{""scope"":""key_limit"",""limit_usd"":500,""remaining_usd"":406.5}}}", credits, false, Now);
            Expect(result.Status == "OpenRouter credits", "credits status");
            Expect(Labels(result) == "Credits|Weekly key limit|Spent today|Spent this month", "key meters: " + Labels(result));
            Expect(result.Meters[0].Value == "74.75 USD" && !result.Meters[0].Remaining.HasValue, "credit balance");
            Expect(result.Meters[1].Value == "406.54 USD of 500.00 USD left" &&
                Math.Abs(result.Meters[1].Remaining.Value - 81.3087) < 0.001 &&
                result.Meters[1].ResetUtc == new DateTime(2026, 12, 28), "weekly key limit");
            Expect(result.Meters[2].Value == "0.0042 USD" && result.Meters[3].Value == "420.01 USD", "spending");
            Expect(!result.Detail.Contains("sk-or"), "key label stays out of the dashboard");

            // An unlimited key owned by an organization member who cannot see account credits.
            result = Providers.ReadOpenRouterFixture(@"{""data"":{""limit"":null,""limit_reset"":null,""limit_remaining"":null,
                ""usage_daily"":0,""usage_monthly"":25.5,""is_free_tier"":false,
                ""effective_budget"":{""scope"":""member"",""limit_usd"":50,""remaining_usd"":-2,
                ""reset_interval"":""monthly"",""resets_at"":""2027-01-01T00:00:00.000Z""}}}", null, true, Now);
            Expect(result.Status == "OpenRouter key" && result.Detail.Contains("organization admin"), "denied credits");
            Expect(Labels(result) == "Monthly budget|Spent today|Spent this month", "budget meters: " + Labels(result));
            Expect(result.Meters[0].Remaining == 0 && result.Meters[0].Value == "0.00 USD of 50.00 USD left" &&
                result.Meters[0].ResetUtc == new DateTime(2027, 1, 1), "overspent budget");

            result = Providers.ReadOpenRouterFixture(@"{""data"":{""limit"":null,""usage_daily"":0,""usage_monthly"":0,
                ""is_free_tier"":true,""effective_budget"":null,
                ""free_model_daily_requests"":{""used"":12,""limit"":50,""remaining"":38}}}", null, false, Now);
            Expect(Labels(result) == "Free requests|Spent today|Spent this month" && result.Meters[0].Remaining == 76 &&
                result.Meters[0].Value == "38 of 50 left" && result.Meters[0].ResetUtc == new DateTime(2026, 12, 23),
                "free requests");
            Expect(result.Detail.Contains("this time"), "missing credits");

            result = Providers.ReadOpenRouterFixture(@"{""data"":{""limit"":0,""limit_remaining"":0,""limit_reset"":null}}",
                @"{""data"":{""total_credits"":5,""total_usage"":5.25,""grant_credits"":250,""grant_usage"":102.43}}", false, Now);
            Expect(Labels(result) == "Credits|Granted credits|Key limit" && result.Meters[0].Value == "-0.25 USD" &&
                result.Meters[1].Value == "147.57 USD" && result.Meters[2].Remaining == 0 && !result.Meters[2].ResetUtc.HasValue,
                "grants, debt and a zero limit");

            Expect(Providers.ReadOpenRouterFixture(@"{""data"":[]}", "[]", false, Now).Meters.Count == 0, "unexpected reply");
        }

        private static void CheckPeriods()
        {
            Expect(Providers.PeriodEndFixture("daily", Now) == new DateTime(2026, 12, 23), "daily");
            Expect(Providers.PeriodEndFixture("weekly", new DateTime(2026, 12, 21)) == new DateTime(2026, 12, 28), "Monday");
            Expect(Providers.PeriodEndFixture("weekly", new DateTime(2026, 12, 27, 23, 59, 0)) == new DateTime(2026, 12, 28), "Sunday");
            Expect(Providers.PeriodEndFixture("monthly", new DateTime(2026, 12, 31)) == new DateTime(2027, 1, 1), "monthly");
            Expect(Providers.PeriodEndFixture("monthly", Now).Value.Kind == DateTimeKind.Utc, "UTC reset");
            Expect(Providers.PeriodEndFixture(null, Now) == null, "no reset");
        }

        private static void CheckDeepSeek()
        {
            var result = Providers.ReadDeepSeekFixture(@"{""is_available"":false,""balance_infos"":[{""currency"":""USD"",
                ""total_balance"":""12.50"",""granted_balance"":""2.50"",""topped_up_balance"":""10.00""}]}");
            Expect(result.Status == "DeepSeek balance" && Labels(result) == "Total balance|Granted balance|Top-ups" &&
                result.Meters[0].Value == "12.50 USD" && result.Detail.Contains("insufficient"), "DeepSeek balance");
        }

        private static void CheckKeys(string root)
        {
            Expect(Connections.KeyFileName("deepseek") == "deepseek-key.dpapi", "existing DeepSeek key path");
            string path = Path.Combine(root, Connections.KeyFileName("openrouter"));
            Connections.SaveKey(path, "sk-or-v1-synthetic");
            Expect(Connections.ReadKey(path) == "sk-or-v1-synthetic", "saved key");
            Expect(!Encoding.ASCII.GetString(File.ReadAllBytes(path)).Contains("synthetic"), "key is encrypted");
            Connections.RemoveKey(path);
            Expect(!File.Exists(path), "removed key");
        }

        private static string Labels(ProviderResult result)
        {
            return string.Join("|", result.Meters.Select(meter => meter.Label));
        }

        private static void Expect(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Failed: " + message);
        }
    }
}
