using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace AiUsage
{
    internal static class Worker
    {
        internal const string DashboardFile = "dashboard.tsv";
        private const int MaxHistoryRows = 2048;
        private const int MaxMetersPerProvider = 64;
        private const int MaxModelLength = 127;
        private const string OtherModels = "Other models";
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        internal static int? Run(string directory, string[] args)
        {
            if (args.Length == 0)
                return null;

            switch (args[0])
            {
                case "--collect":
                    return args.Length == 1 ? AppState.Collect(directory) : 2;
                case "--check-update":
                    return args.Length == 1 ? Updates.Check() : 2;
                case "--install-update":
                    return args.Length == 1 ? Updates.Install() : 2;
                case "--settings":
                    ulong handle = 0;
                    if (args.Length > 2 || (args.Length == 2 && !ulong.TryParse(
                        args[1], NumberStyles.None, Invariant, out handle)))
                        return 2;
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    return AppState.EditSettings(directory, handle == 0 ? null : new WindowOwner(handle)) ? 0 : 1;
                case "--view":
                    int x, y;
                    if (args.Length != 5 || !IsFlag(args[1]) || !IsFlag(args[2]) ||
                        !int.TryParse(args[3], NumberStyles.AllowLeadingSign, Invariant, out x) ||
                        !int.TryParse(args[4], NumberStyles.AllowLeadingSign, Invariant, out y))
                        return 2;
                    return AppState.UpdateView(directory, args[1] == "1", args[2] == "1", new Point(x, y)) ? 0 : 1;
                default:
                    return null;
            }
        }

        private sealed class WindowOwner : IWin32Window
        {
            public IntPtr Handle { get; private set; }

            internal WindowOwner(ulong handle)
            {
                Handle = new IntPtr(unchecked((long)handle));
            }
        }

        private static bool IsFlag(string value)
        {
            return value == "0" || value == "1";
        }

        internal static void WriteDashboard(string path, Preferences prefs, Dictionary<string, ProviderResult> results,
            HistoryResult history)
        {
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                writer.NewLine = "\n";
                Point? location = prefs.WindowLocation;
                WriteRecord(writer, "V", "1", UnixSeconds(DateTime.UtcNow), prefs.Interval.ToString(Invariant),
                    Flag(prefs.Pinned), Flag(prefs.Compact), location.HasValue ? location.Value.X.ToString(Invariant) : "-",
                    location.HasValue ? location.Value.Y.ToString(Invariant) : "-");

                foreach (string id in prefs.EnabledIds)
                {
                    ProviderResult provider;
                    if (!results.TryGetValue(id, out provider))
                        provider = new ProviderResult { Status = "Unavailable" };
                    string note;
                    history.Notes.TryGetValue(id, out note);
                    WriteRecord(writer, "P", id, LimitText(provider.Status, 95), LimitText(provider.Detail, 511),
                        UnixSeconds(provider.UpdatedUtc), Flag(provider.Success), LimitText(note, 767));
                    WriteMeters(writer, id, provider.Meters);
                }

                foreach (HistoryRow row in PrepareHistory(history.Rows))
                    WriteHistoryRow(writer, row);
            }
        }

        private static void WriteMeters(StreamWriter writer, string id, List<Meter> meters)
        {
            int count = meters.Count > MaxMetersPerProvider ? MaxMetersPerProvider - 1 : meters.Count;
            for (int i = 0; i < count; i++)
            {
                Meter meter = meters[i];
                double? remaining = meter.Remaining;
                if (remaining < 0 || remaining > 100)
                    remaining = null;
                WriteRecord(writer, "M", id, LimitText(meter.Label, 127), LimitText(meter.Value, 127),
                    Number(remaining), UnixSeconds(meter.ResetUtc));
            }
            if (count < meters.Count)
            {
                string omitted = (meters.Count - count).ToString(Invariant) + " omitted";
                WriteRecord(writer, "M", id, "Additional readings", omitted, "-", "-");
            }
        }

        private sealed class HistoryRow
        {
            public string Id, Model;
            public DateTime Day;
            public double? Cost;
            public TokenTotals Tokens;
        }

        private sealed class HistoryBucket
        {
            public TokenTotals Tokens;
            public int Remaining;
        }

        private struct TokenTotals
        {
            public decimal Input, Output, CacheRead, CacheWrite;
            public decimal Total { get { return Input + Output + CacheRead + CacheWrite; } }

            // The reader accepts signed 64-bit fields. Split large totals over multiple records.
            public int RecordCount
            {
                get
                {
                    decimal largest = Math.Max(Math.Max(Input, Output), Math.Max(CacheRead, CacheWrite));
                    decimal remainder = largest % long.MaxValue;
                    return Math.Max(1, (int)((largest - remainder) / long.MaxValue) + (remainder > 0 ? 1 : 0));
                }
            }

            public static TokenTotals operator +(TokenTotals a, TokenTotals b)
            {
                return new TokenTotals
                {
                    Input = a.Input + b.Input, Output = a.Output + b.Output,
                    CacheRead = a.CacheRead + b.CacheRead, CacheWrite = a.CacheWrite + b.CacheWrite
                };
            }

            public static TokenTotals operator -(TokenTotals a, TokenTotals b)
            {
                return new TokenTotals
                {
                    Input = a.Input - b.Input, Output = a.Output - b.Output,
                    CacheRead = a.CacheRead - b.CacheRead, CacheWrite = a.CacheWrite - b.CacheWrite
                };
            }

            public TokenTotals TakeRecord()
            {
                var record = new TokenTotals
                {
                    Input = Math.Min(Input, long.MaxValue), Output = Math.Min(Output, long.MaxValue),
                    CacheRead = Math.Min(CacheRead, long.MaxValue), CacheWrite = Math.Min(CacheWrite, long.MaxValue)
                };
                this -= record;
                return record;
            }
        }

        private static IEnumerable<HistoryRow> PrepareHistory(List<Usage> usage)
        {
            var rows = usage.GroupBy(row => new
            {
                row.Id,
                Day = row.Day.Date,
                Model = Sanitize(row.Model),
                Priced = IsFinite(row.Cost) && row.Cost >= 0
            }).Select(group => new HistoryRow
            {
                Id = group.Key.Id,
                Day = group.Key.Day,
                Model = group.Key.Model,
                Cost = group.Key.Priced ? (double?)group.Sum(row => row.Cost.Value) : null,
                Tokens = new TokenTotals
                {
                    Input = group.Sum(row => (decimal)row.Input),
                    Output = group.Sum(row => (decimal)row.Output),
                    CacheRead = group.Sum(row => (decimal)row.CacheRead),
                    CacheWrite = group.Sum(row => (decimal)row.CacheWrite)
                }
            }).ToList();
            return rows.Sum(row => row.Tokens.RecordCount) <= MaxHistoryRows ? rows : LimitHistory(rows);
        }

        private static IEnumerable<HistoryRow> LimitHistory(List<HistoryRow> rows)
        {
            var buckets = rows.GroupBy(row => new { row.Id, row.Day, Priced = row.Cost.HasValue })
                .ToDictionary(group => group.Key, group => new HistoryBucket
                {
                    Tokens = group.Aggregate(new TokenTotals(), (total, row) => total + row.Tokens),
                    Remaining = group.Count()
                });
            int records = buckets.Values.Sum(bucket => bucket.Tokens.RecordCount);
            if (records > MaxHistoryRows)
                throw new ArgumentException("Usage totals exceed the dashboard format.");

            // Reserve space for each daily rollup, then give the largest models their own rows.
            var ranked = rows.GroupBy(row => new { row.Id, row.Model })
                .OrderByDescending(model => model.Sum(row => row.Tokens.Total))
                .ThenBy(model => model.Key.Id, StringComparer.Ordinal)
                .ThenBy(model => model.Key.Model, StringComparer.Ordinal)
                .SelectMany(model => model);
            var kept = new HashSet<HistoryRow>();
            foreach (HistoryRow row in ranked)
            {
                HistoryBucket bucket = buckets[new { row.Id, row.Day, Priced = row.Cost.HasValue }];
                TokenTotals remainder = bucket.Tokens - row.Tokens;
                int rollupRecords = bucket.Remaining == 1 ? 0 : remainder.RecordCount;
                int required = records - bucket.Tokens.RecordCount + row.Tokens.RecordCount + rollupRecords;
                if (required > MaxHistoryRows)
                    continue;
                kept.Add(row);
                bucket.Tokens = remainder;
                bucket.Remaining--;
                records = required;
            }

            return rows.Where(kept.Contains).Concat(rows.Where(row => !kept.Contains(row))
                .GroupBy(row => new { row.Id, row.Day, Priced = row.Cost.HasValue })
                .Select(group => new HistoryRow
                {
                    Id = group.Key.Id,
                    Day = group.Key.Day,
                    Model = OtherModels,
                    Cost = group.Key.Priced ? (double?)group.Sum(row => row.Cost.Value) : null,
                    Tokens = buckets[group.Key].Tokens
                }));
        }

        private static void WriteHistoryRow(StreamWriter writer, HistoryRow row)
        {
            string day = row.Day.ToString("yyyy-MM-dd", Invariant);
            string model = LimitText(row.Model, MaxModelLength);
            double? cost = row.Cost;
            TokenTotals remaining = row.Tokens;
            do
            {
                TokenTotals tokens = remaining.TakeRecord();
                WriteRecord(writer, "H", row.Id, day, model, tokens.Input.ToString(Invariant),
                    tokens.Output.ToString(Invariant), tokens.CacheRead.ToString(Invariant),
                    tokens.CacheWrite.ToString(Invariant), Number(cost));
                if (cost.HasValue)
                    cost = 0;
            } while (remaining.Total != 0);
        }

        private static string LimitText(string value, int maxLength)
        {
            if (value == null || value.Length <= maxLength)
                return value;
            int length = maxLength - 1;
            if (char.IsHighSurrogate(value[length - 1]))
                length--;
            return value.Substring(0, length) + "\u2026";
        }

        private static void WriteRecord(StreamWriter writer, params string[] fields)
        {
            for (int i = 0; i < fields.Length; i++)
            {
                if (i != 0)
                    writer.Write('\t');
                writer.Write(Sanitize(fields[i]));
            }
            writer.WriteLine();
        }

        private static string Sanitize(string value)
        {
            return (value ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ');
        }

        private static string Flag(bool value)
        {
            return value ? "1" : "0";
        }

        private static bool IsFinite(double? value)
        {
            return value.HasValue && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value);
        }

        private static string Number(double? value)
        {
            return IsFinite(value) ? value.Value.ToString("R", Invariant) : "-";
        }

        private static string UnixSeconds(DateTime? value)
        {
            if (!value.HasValue || value.Value == DateTime.MinValue)
                return "-";
            long ticks = (value.Value.ToUniversalTime() - Epoch).Ticks;
            long seconds = ticks / TimeSpan.TicksPerSecond;
            return (ticks % TimeSpan.TicksPerSecond < 0 ? seconds - 1 : seconds).ToString(Invariant);
        }
    }
}
