using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AiUsage
{
    internal static partial class History
    {
        private static readonly Regex AgyFileName = new Regex(@"\A[0-9a-fA-F]+\.tsv\z", RegexOptions.CultureInvariant);
        private static readonly Encoding AgyEncoding = new UTF8Encoding(false, true);

        private sealed class AgyDayTotal
        {
            public Usage Row;
            public decimal Cost;
        }

        internal static void AppendAgy(HistoryResult result, string directory, DateTime today)
        {
            var totals = new Dictionary<Tuple<DateTime, string, bool>, AgyDayTotal>();
            DateTime firstDay = today.AddDays(1 - Days);
            bool skipped = false;
            try
            {
                if (directory != null && Directory.Exists(directory))
                {
                    foreach (string path in Directory.EnumerateFiles(directory, "*.tsv"))
                    {
                        if (!AgyFileName.IsMatch(Path.GetFileName(path))) continue;
                        try
                        {
                            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                            skipped |= ReadAgySession(path, totals, firstDay, today);
                        }
                        catch (IOException) { skipped = true; }
                        catch (UnauthorizedAccessException) { skipped = true; }
                    }
                }
            }
            catch (IOException) { skipped = true; }
            catch (UnauthorizedAccessException) { skipped = true; }

            foreach (var pair in totals.OrderBy(pair => pair.Key.Item1).ThenBy(pair => pair.Key.Item2, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Item3))
            {
                Usage row = pair.Value.Row;
                if (pair.Key.Item3) row.Cost = (double)pair.Value.Cost;
                result.Rows.Add(row);
            }
            string note = totals.Count == 0 ? "No Antigravity CLI usage increments captured in the last 30 days."
                : "Antigravity CLI usage is grouped by the local day and model of each observed increase.";
            note += " Windows capture is opt-in under Settings > Connections." +
                " The first sample sets a baseline. Earlier Antigravity CLI usage cannot be backfilled or inferred from quota." +
                " Captured tokens have no cache split. Cost is the CLI's list-price estimate from consecutive samples with a reported cost." +
                " Cost coverage is partial when samples omit it.";
            if (skipped) note += " Some local samples could not be read.";
            string wsl;
            result.Notes.TryGetValue("google", out wsl);
            result.Notes["google"] = "Windows: " + note + (string.IsNullOrEmpty(wsl) ? "" : Environment.NewLine + wsl);
        }

        private static bool ReadAgySession(string path, Dictionary<Tuple<DateTime, string, bool>, AgyDayTotal> totals,
            DateTime firstDay, DateTime lastDay)
        {
            bool skipped = false;
            bool hasBaseline = false;
            long peakInput = 0;
            long peakOutput = 0;
            decimal peakCost = 0;
            bool previousHadCost = false;
            using (FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var line = new byte[4096];
                int length = 0;
                // Read only complete records within the file length observed when opened.
                for (long remaining = stream.Length; remaining > 0; remaining--)
                {
                    int next = stream.ReadByte();
                    if (next < 0) break;
                    if (next != '\n')
                    {
                        if (length < line.Length) line[length] = (byte)next;
                        if (length <= line.Length) length++;
                        continue;
                    }

                    DateTime day;
                    long input;
                    long output;
                    string model;
                    decimal? cost;
                    bool valid = TryReadAgySample(line, length, out day, out input, out output, out model, out cost);
                    length = 0;
                    if (!valid)
                    {
                        skipped = true;
                        previousHadCost = false;
                        continue;
                    }
                    if (day > lastDay) continue;

                    // A rollback must not count the same tokens again when the counters recover.
                    long newInput = hasBaseline ? Math.Max(0, input - peakInput) : 0;
                    long newOutput = hasBaseline ? Math.Max(0, output - peakOutput) : 0;
                    peakInput = Math.Max(peakInput, input);
                    peakOutput = Math.Max(peakOutput, output);
                    hasBaseline = true;
                    decimal? newCost = null;
                    if (cost.HasValue)
                    {
                        if (previousHadCost) newCost = Math.Max(0, cost.Value - peakCost);
                        peakCost = Math.Max(peakCost, cost.Value);
                    }
                    previousHadCost = cost.HasValue;
                    if (day < firstDay || (newInput == 0 && newOutput == 0 && newCost.GetValueOrDefault() == 0)) continue;

                    var key = Tuple.Create(day, model, newCost.HasValue);
                    AgyDayTotal total;
                    if (!totals.TryGetValue(key, out total))
                    {
                        total = new AgyDayTotal { Row = new Usage { Id = "google", Day = day, Model = model } };
                        totals.Add(key, total);
                    }
                    if (newInput > long.MaxValue - total.Row.Input || newOutput > long.MaxValue - total.Row.Output ||
                        newCost.GetValueOrDefault() > decimal.MaxValue - total.Cost)
                    {
                        skipped = true;
                        continue;
                    }
                    total.Row.Input += newInput;
                    total.Row.Output += newOutput;
                    total.Cost += newCost.GetValueOrDefault();
                }
            }
            return skipped;
        }

        private static bool TryReadAgySample(byte[] line, int length, out DateTime day, out long input,
            out long output, out string model, out decimal? cost)
        {
            day = default(DateTime);
            input = output = 0;
            model = UnknownModel;
            cost = null;
            if (length == 0 || length > line.Length) return false;
            if (line[length - 1] == '\r') length--;
            string[] fields;
            try { fields = AgyEncoding.GetString(line, 0, length).Split('\t'); }
            catch (DecoderFallbackException) { return false; }

            long seconds;
            if ((fields.Length != 4 && fields.Length != 5) ||
                !long.TryParse(fields[0], NumberStyles.None, Invariant, out seconds) ||
                seconds > (DateTime.MaxValue.Ticks - Epoch.Ticks) / TimeSpan.TicksPerSecond ||
                !long.TryParse(fields[1], NumberStyles.None, Invariant, out input) ||
                !long.TryParse(fields[2], NumberStyles.None, Invariant, out output)) return false;

            day = Epoch.AddTicks(seconds * TimeSpan.TicksPerSecond).ToLocalTime().Date;
            if (!string.IsNullOrWhiteSpace(fields[3]) && !fields[3].Any(char.IsControl)) model = fields[3];
            decimal amount;
            if (fields.Length == 5 && decimal.TryParse(fields[4], NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                Invariant, out amount)) cost = amount;
            return true;
        }
    }
}
