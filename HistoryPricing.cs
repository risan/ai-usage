using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace AiUsage
{
    internal static partial class History
    {
        private sealed class TokenRate
        {
            public readonly double Input, Output, Read;
            public readonly double? Write;
            public readonly bool LongContext;

            public TokenRate(double input, double output, double read, double? write, bool longContext = false)
            {
                Input = input;
                Output = output;
                Read = read;
                Write = write;
                LongContext = longContext;
            }
        }

        private static readonly Regex SnapshotDate = new Regex(
            @"-(?:20[0-9]{6}|20[0-9]{2}-[0-9]{2}-[0-9]{2})\z", RegexOptions.CultureInvariant);

        // Standard text-token API rates in USD per million. See History.md for sources.
        private static readonly Dictionary<string, TokenRate> CodexRates = new Dictionary<string, TokenRate>(StringComparer.Ordinal)
        {
            { "gpt-6.3-astra", new TokenRate(8, 40, .40, 10, true) },
            { "gpt-6.2-astra", new TokenRate(8, 40, .40, 10, true) },
            { "gpt-6.2-sol", new TokenRate(2, 10, .10, 2.50, true) },
            { "gpt-6.1-sol", new TokenRate(2, 10, .10, 2.50, true) },
            { "gpt-6.1-terra", new TokenRate(1, 5, .05, 1.25, true) },
            { "gpt-6-astra", new TokenRate(10, 50, 1, 12.50, true) },
            { "gpt-6-sol", new TokenRate(2, 10, .20, 2.50, true) },
            { "gpt-6-luna", new TokenRate(.10, .50, .01, .125, true) },
            { "gpt-5.6-sol", new TokenRate(5, 30, .50, 6.25, true) },
            { "gpt-5.6-terra", new TokenRate(2, 12, .20, 2.50, true) },
            { "gpt-5.6-luna", new TokenRate(.20, 1.20, .02, .25, true) },
            { "gpt-5.5", new TokenRate(5, 30, .50, null, true) },
            { "gpt-5.4", new TokenRate(2.50, 15, .25, null, true) },
            { "gpt-5.4-mini", new TokenRate(.75, 4.50, .075, null) },
            { "gpt-5.4-nano", new TokenRate(.20, 1.25, .02, null) },
            { "gpt-5.3-codex", new TokenRate(1.75, 14, .175, null) },
            { "gpt-5.2-codex", new TokenRate(1.75, 14, .175, null) },
            { "gpt-5.2", new TokenRate(1.75, 14, .175, null) },
            { "gpt-5.1-codex", new TokenRate(1.25, 10, .125, null) },
            { "gpt-5.1", new TokenRate(1.25, 10, .125, null) },
        };

        private static readonly Dictionary<string, TokenRate> ClaudeRates = new Dictionary<string, TokenRate>(StringComparer.Ordinal)
        {
            { "claude-opus-5-6", new TokenRate(4, 20, .20, 5) },
            { "claude-opus-5-5", new TokenRate(4, 20, .20, 5) },
            { "claude-opus-5", new TokenRate(5, 25, .50, 6.25) },
            { "claude-opus-4-8", new TokenRate(5, 25, .50, 6.25) },
            { "claude-opus-4-7", new TokenRate(5, 25, .50, 6.25) },
            { "claude-opus-4-6", new TokenRate(5, 25, .50, 6.25) },
            { "claude-opus-4-5", new TokenRate(5, 25, .50, 6.25) },
            { "claude-opus-4-1", new TokenRate(15, 75, 1.50, 18.75) },
            { "claude-opus-4", new TokenRate(15, 75, 1.50, 18.75) },
            { "claude-sonnet-5-6", new TokenRate(2, 10, .10, 2.50) },
            { "claude-sonnet-5-5", new TokenRate(2, 10, .10, 2.50) },
            { "claude-sonnet-5", new TokenRate(2, 10, .20, 2.50) },
            { "claude-sonnet-4-6", new TokenRate(3, 15, .30, 3.75) },
            { "claude-sonnet-4-5", new TokenRate(3, 15, .30, 3.75) },
            { "claude-sonnet-4", new TokenRate(3, 15, .30, 3.75) },
            { "claude-haiku-5-5", new TokenRate(.10, .50, .01, .125, true) },
            { "claude-haiku-4-5", new TokenRate(1, 5, .10, 1.25) },
            { "claude-fable-5-2", new TokenRate(8, 40, .20, 10) },
            { "claude-mythos-5-2", new TokenRate(8, 40, .20, 10) },
            { "claude-fable-5-1", new TokenRate(10, 50, .25, 12.50) },
            { "claude-mythos-5-1", new TokenRate(10, 50, .25, 12.50) },
            { "claude-fable-5", new TokenRate(10, 50, 1, 12.50) },
            { "claude-mythos-5", new TokenRate(10, 50, 1, 12.50) },
        };

        private static readonly TokenRate DeepSeekFlash = new TokenRate(.30, 1.20, .006, null);
        private static readonly TokenRate DeepSeekPro = new TokenRate(1.32, 3.96, .044, null);

        // A day-level row lacks request sizes and cache lifetimes. Use base API
        // rates and the DeepSeek peak rate for day-level estimates.
        internal static double? Price(Usage row)
        {
            return Price(row, 0, 0, false);
        }

        internal static double? Price(Usage row, long utcHour, long hourWrites, bool longPrompt)
        {
            DateTime? utc = utcHour > 0 && utcHour < (DateTime.MaxValue.Ticks - Epoch.Ticks) / TimeSpan.TicksPerSecond
                ? Epoch.AddSeconds(utcHour) : (DateTime?)null;
            return Price(row.Id, row.Model, new TokenCounts
            {
                Input = row.Input, Output = row.Output, CacheRead = row.CacheRead, CacheWrite = row.CacheWrite
            }, utc, Math.Max(0, Math.Min(row.CacheWrite, hourWrites)), longPrompt);
        }

        private static bool IsLongPrompt(string id, TokenCounts tokens)
        {
            long promptTokens = tokens.Input + tokens.CacheRead + tokens.CacheWrite;
            return id == "claude" ? promptTokens > 100000 : promptTokens > 272000;
        }

        private static double? Price(string id, string model, TokenCounts tokens, DateTime? utc, long hourWrites, bool longPrompt)
        {
            if (String.IsNullOrEmpty(model))
                return null;
            model = SnapshotDate.Replace(model.ToLowerInvariant(), "");
            TokenRate rate;
            double contextInput = 1, contextOutput = 1, timeFactor = 1;
            if (id == "claude")
            {
                if (!ClaudeRates.TryGetValue(model, out rate))
                    return null;
                if (longPrompt && rate.LongContext)
                    contextInput = contextOutput = 5;
            }
            else if (id == "codex")
            {
                if (!CodexRates.TryGetValue(model, out rate))
                    return null;
                if (longPrompt && rate.LongContext)
                {
                    contextInput = 2;
                    contextOutput = 1.5;
                }
            }
            else if (id == "deepseek")
            {
                if (model.StartsWith("deepseek/", StringComparison.Ordinal))
                    model = model.Substring("deepseek/".Length);
                switch (model)
                {
                    case "deepseek-flash":
                    case "deepseek-v4-flash":
                    case "deepseek-v4-flash-vision-exp":
                    case "deepseek-v4.1-flash-1017":
                    case "deepseek-v4.1-flash-1214":
                        rate = DeepSeekFlash;
                        break;
                    case "deepseek-v4-pro":
                    case "deepseek-v4-pro-0813":
                        rate = DeepSeekPro;
                        break;
                    default:
                        return null;
                }
                if (utc.HasValue && !DeepSeekPeak(utc.Value))
                    timeFactor = .5;
            }
            else
                return null;

            if (tokens.CacheWrite > 0 && !rate.Write.HasValue)
                return null;
            double writes = (tokens.CacheWrite - hourWrites) * rate.Write.GetValueOrDefault() + hourWrites * (2 * rate.Input);
            return timeFactor * (contextInput * (tokens.Input * rate.Input + tokens.CacheRead * rate.Read + writes)
                + contextOutput * tokens.Output * rate.Output) / 1000000;
        }

        private static bool DeepSeekPeak(DateTime utc)
        {
            if (utc.DayOfWeek == DayOfWeek.Saturday || utc.DayOfWeek == DayOfWeek.Sunday
                || !((utc.Hour >= 1 && utc.Hour < 4) || (utc.Hour >= 6 && utc.Hour < 10)))
                return false;
            DateTime china = utc.AddHours(8);
            int md = china.Month * 100 + china.Day;
            if (china.Year == 2026)
                return !(InRange(md, 101, 103) || InRange(md, 215, 223) || InRange(md, 404, 406)
                    || InRange(md, 501, 505) || InRange(md, 619, 621) || InRange(md, 925, 927) || InRange(md, 1001, 1007));
            if (china.Year == 2027)
                return !(InRange(md, 101, 103) || InRange(md, 205, 213) || InRange(md, 403, 405)
                    || InRange(md, 501, 505) || md == 609 || md == 915 || InRange(md, 1001, 1007));
            return true;
        }

        private static bool InRange(int value, int start, int end) { return value >= start && value <= end; }
    }
}
