using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;

namespace AiUsage
{
    internal sealed partial class Dashboard
    {
        private sealed class Totals
        {
            public decimal Input, Output, CacheRead, CacheWrite, UnpricedTokens;
            public double Cost;
            public int Count, Unpriced;
            public decimal Tokens { get { return Input + Output + CacheRead + CacheWrite; } }

            public void Add(Usage row)
            {
                Count++;
                Input += row.Input;
                Output += row.Output;
                CacheRead += row.CacheRead;
                CacheWrite += row.CacheWrite;
                if (row.Cost.HasValue && !double.IsNaN(row.Cost.Value) && !double.IsInfinity(row.Cost.Value))
                    Cost += row.Cost.Value;
                else
                {
                    Unpriced++;
                    UnpricedTokens += (decimal)row.Input + row.Output + row.CacheRead + row.CacheWrite;
                }
            }
        }

        private sealed class ModelTotal
        {
            public string Provider;
            public string Model;
            public readonly Totals Totals = new Totals();
        }

        private sealed class Analytics
        {
            public DateTime Today;
            public DateTime Start;
            public Totals[] Daily;
            public List<ModelTotal> Models;
            public readonly Totals Total = new Totals();
        }

        private Analytics GetAnalytics()
        {
            DateTime today = DateTime.Today;
            if (analytics != null && analytics.Today == today)
                return analytics;

            var view = new Analytics { Today = today, Start = today.AddDays(1 - days), Daily = new Totals[days] };
            for (int i = 0; i < days; i++)
                view.Daily[i] = new Totals();

            var ids = new HashSet<string>(state.EnabledIds, StringComparer.OrdinalIgnoreCase);
            var models = new Dictionary<Tuple<string, string>, ModelTotal>();
            foreach (Usage row in state.History.Rows)
            {
                if (!ids.Contains(row.Id) || (provider != null && !string.Equals(provider, row.Id, StringComparison.OrdinalIgnoreCase)))
                    continue;
                int day = (row.Day.Date - view.Start).Days;
                if (day < 0 || day >= days)
                    continue;

                string modelName = string.IsNullOrWhiteSpace(row.Model) ? "Unknown model" : row.Model;
                var key = Tuple.Create(row.Id.ToLowerInvariant(), modelName);
                ModelTotal model;
                if (!models.TryGetValue(key, out model))
                {
                    model = new ModelTotal { Provider = key.Item1, Model = modelName };
                    models.Add(key, model);
                }
                model.Totals.Add(row);
                view.Daily[day].Add(row);
                view.Total.Add(row);
            }
            view.Models = models.Values.OrderByDescending(m => m.Totals.Tokens).ThenBy(m => m.Model).ThenBy(m => m.Provider).ToList();
            analytics = view;
            return view;
        }

        private void DrawAnalytics(Graphics g, RectangleF region, float bodyTop)
        {
            Analytics view = GetAnalytics();
            Color accent = ProviderColor(provider);
            string heading = provider == null ? "Token analytics" : ProviderName(provider) + " analytics";
            DrawText(g, heading, new RectangleF(region.Left, region.Top, region.Width - 158, 26), 17, Primary, true,
                StringAlignment.Near, true);
            DrawPeriods(g, new RectangleF(region.Right - 153, region.Top, 153, 26));

            float bodyHeight = region.Bottom - bodyTop;
            if (bodyHeight < 170)
                return;
            float chartHeight = Math.Min(270, Math.Max(140, bodyHeight * 0.49f));
            float summaryHeight = bodyHeight < 360 ? 45 : 52;
            DrawChartCard(g, new RectangleF(region.Left, bodyTop, region.Width, chartHeight), view, accent);
            float summaryTop = bodyTop + chartHeight + 10;
            DrawSummary(g, new RectangleF(region.Left, summaryTop, region.Width, summaryHeight), view.Total);
            float modelsTop = summaryTop + summaryHeight + 10;
            DrawModels(g, RectangleF.FromLTRB(region.Left, modelsTop, region.Right, region.Bottom), view);
        }

        private void DrawPeriods(Graphics g, RectangleF bounds)
        {
            Rounded(g, bounds, 7, Surface, Edge);
            string[] labels = { "Today", "7 days", "30 days" };
            int[] periods = { 1, 7, 30 };
            float width = (bounds.Width - 4) / periods.Length;
            for (int i = 0; i < periods.Length; i++)
            {
                int period = periods[i];
                var segment = new RectangleF(bounds.Left + 2 + width * i, bounds.Top + 2, width, bounds.Height - 4);
                bool active = days == period;
                if (active || IsHovered(segment))
                    Rounded(g, segment, 5, active ? Color.FromArgb(31, 57, 57) : Raised, null);
                DrawText(g, labels[i], segment, 11, active ? Mint : Secondary, true, StringAlignment.Center);
                AddTarget(g, segment, "period-" + period, "Show " + labels[i].ToLowerInvariant(), delegate
                {
                    days = period;
                    modelsOffset = 0;
                    analytics = null;
                    Invalidate();
                });
            }
        }

        private void DrawChartCard(Graphics g, RectangleF card, Analytics view, Color accent)
        {
            using (GraphicsPath path = RoundedPath(card, 12))
            using (var gradient = new LinearGradientBrush(card, Color.FromArgb(25, 36, 53), Surface, 90))
            using (var border = new Pen(Edge))
            {
                g.FillPath(gradient, path);
                g.DrawPath(border, path);
            }

            float pad = card.Width < 400 ? 12 : 16;
            float x = card.Left + pad;
            float innerWidth = card.Width - pad * 2;
            float top = card.Top + 9;
            bool shortCard = card.Height < 192;
            int heroSize = shortCard ? 26 : 32;
            float heroHeight = shortCard ? 31 : 38;
            float valueTop = top + 15;
            bool hasRows = view.Total.Count > 0;
            DrawText(g, "TOTAL TOKENS", new RectangleF(x, top, innerWidth / 2, 15), 11, Secondary, true);
            var totalBox = new RectangleF(x, valueTop, innerWidth * 0.56f, heroHeight);
            DrawText(g, hasRows ? CompactNumber(view.Total.Tokens) : "—", totalBox, heroSize, Primary, true);
            AddTarget(g, totalBox, null, hasRows ? ExactNumber(view.Total.Tokens) + " local tokens" : "No local usage in this period", null);

            var costLabel = new RectangleF(card.Right - pad - innerWidth * 0.43f, top, innerWidth * 0.43f, 15);
            DrawText(g, "EST. API COST", costLabel, 11, Secondary, true, StringAlignment.Far);
            var costBox = new RectangleF(costLabel.Left, valueTop, costLabel.Width, heroHeight);
            DrawText(g, CostText(view.Total), costBox, shortCard ? 21 : 25, Primary, true, StringAlignment.Far);
            var subtitle = new RectangleF(costLabel.Left, costBox.Bottom - 1, costLabel.Width, 15);
            if (view.Total.Unpriced > 0)
                DrawText(g, view.Total.Unpriced == view.Total.Count ? "Rates unavailable" : "Partial estimate",
                    subtitle, 11, Amber, true, StringAlignment.Far);
            AddTarget(g, RectangleF.FromLTRB(costLabel.Left, costLabel.Top, subtitle.Right, subtitle.Bottom),
                null, CostDetail(view.Total) + "\nUses API rates for known models. Subscription billing is separate.", null);

            DrawText(g, "Daily tokens", new RectangleF(x, costBox.Bottom + 2, innerWidth * 0.5f, 16), 11, Secondary, true);
            var plot = RectangleF.FromLTRB(x + 39, costBox.Bottom + 28, card.Right - pad, card.Bottom - 27);
            if (plot.Height > 13 && plot.Width > 20)
                DrawChart(g, plot, view, accent);
        }

        private void DrawChart(Graphics g, RectangleF plot, Analytics view, Color accent)
        {
            double peak = (double)view.Daily.Max(d => d.Tokens);
            int preferredRows = plot.Height < 60 ? 2 : 3;
            double step = ChartStep(peak / preferredRows);
            int rows = peak <= 0 ? preferredRows : Math.Max(1, (int)Math.Ceiling(peak / step));
            double ceiling = step * rows;
            for (int i = 0; i <= rows; i++)
            {
                float y = plot.Bottom - plot.Height * i / rows;
                Line(g, i == 0 ? Edge : Color.FromArgb(34, 47, 66), plot.Left, y, plot.Right, y);
                DrawText(g, peak == 0 && i != 0 ? null : CompactNumber((decimal)(ceiling * i / rows)),
                    new RectangleF(plot.Left - 43, y - 8, 35, 16), 11, Secondary, false, StringAlignment.Far);
            }

            float slot = plot.Width / days;
            float barWidth = Math.Min(days == 1 ? 64 : 34, Math.Max(2, slot * (days > 10 ? 0.69f : 0.56f)));
            for (int i = 0; i < days; i++)
            {
                var lane = new RectangleF(plot.Left + slot * i, plot.Top - 2, slot, plot.Height + 4);
                Totals total = view.Daily[i];
                float center = lane.Left + slot / 2;
                bool hover = IsHovered(lane);
                bool latest = i == days - 1;
                if (hover)
                    Rounded(g, RectangleF.Inflate(lane, -1, 0), 5, Color.FromArgb(20, accent.R, accent.G, accent.B), null);
                if (total.Tokens > 0)
                {
                    float barHeight = Math.Max(2, plot.Height * (float)((double)total.Tokens / ceiling));
                    var bar = new RectangleF(center - barWidth / 2, plot.Bottom - barHeight, barWidth, barHeight);
                    using (var brush = new LinearGradientBrush(bar, Color.FromArgb(hover || latest ? 255 : 211, accent),
                        Color.FromArgb(hover || latest ? 153 : 87, accent), 90))
                    using (var path = RoundedPath(bar, 3))
                        g.FillPath(brush, path);
                }
                else if (peak > 0)
                    Rounded(g, new RectangleF(center - barWidth / 2, plot.Bottom - 1, barWidth, 2), 1, Edge, null);

                DateTime date = view.Start.AddDays(i);
                if (ShouldLabelDay(i, plot.Width))
                {
                    string caption = days == 1 ? date.ToString("MMM d", CultureInfo.CurrentCulture) :
                        (days == 7 ? date.ToString("ddd", CultureInfo.CurrentCulture) : date.ToString("MMM d", CultureInfo.CurrentCulture));
                    float labelX = Math.Max(plot.Left + 17, Math.Min(plot.Right - 17, center));
                    DrawText(g, caption, new RectangleF(labelX - 23, plot.Bottom + 5, 46, 16), 11,
                        latest ? Primary : Secondary, latest, StringAlignment.Center);
                }
                AddTarget(g, lane, null, date.ToString("D", CultureInfo.CurrentCulture) + "\n" +
                    (total.Count == 0 ? "No local usage recorded" : ExactNumber(total.Tokens) + " tokens\n" + CostDetail(total)), null);
            }

            if (view.Total.Count == 0)
                DrawText(g, "No local usage in this period", plot, 12, Secondary, false, StringAlignment.Center);
            else if (peak == 0)
                DrawText(g, "No tokens recorded", plot, 12, Secondary, false, StringAlignment.Center);
        }

        private bool ShouldLabelDay(int index, float width)
        {
            if (days <= 7)
                return true;
            return index == 0 || index == days - 1 || (index % (width < 420 ? 9 : 6) == 0 && index < days - 3);
        }

        private static double ChartStep(double raw)
        {
            if (raw <= 1)
                return 1;
            double magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
            double fraction = raw / magnitude;
            return magnitude * (fraction <= 1 ? 1 : (fraction <= 2 ? 2 : (fraction <= 2.5 ? 2.5 : (fraction <= 5 ? 5 : 10))));
        }

        private void DrawSummary(Graphics g, RectangleF card, Totals total)
        {
            Rounded(g, card, 9, Surface, Edge);
            decimal[] values = { total.Input, total.Output, total.CacheRead, total.CacheWrite };
            string[] labels = { "Input", "Output", "Cache read", "Cache write" };
            float width = card.Width / labels.Length;
            for (int i = 0; i < labels.Length; i++)
            {
                float x = card.Left + width * i;
                if (i > 0)
                    Line(g, Edge, x, card.Top + 10, x, card.Bottom - 10);
                float pad = card.Width < 400 ? 9 : 14;
                DrawText(g, labels[i], new RectangleF(x + pad, card.Top + 4, width - pad * 2, 15), 11, Muted);
                DrawText(g, total.Count == 0 ? "—" : CompactNumber(values[i]),
                    new RectangleF(x + pad, card.Top + 19, width - pad * 2, card.Height - 21), 15, Primary, true);
                AddTarget(g, new RectangleF(x, card.Top, width, card.Height), null,
                    total.Count == 0 ? labels[i] + " · No local data" : labels[i] + " · " + ExactNumber(values[i]) + " tokens", null);
            }
        }

        private void DrawModels(Graphics g, RectangleF card, Analytics view)
        {
            if (card.Height < 59)
                return;
            Rounded(g, card, 10, Surface, Edge);
            float pad = card.Width < 400 ? 11 : 14;
            float x = card.Left + pad;
            float rightEdge = card.Right - pad;
            DrawText(g, "Models", new RectangleF(x, card.Top + 7, 72, 20), 14, Primary, true);
            if (view.Models.Count == 0)
            {
                DrawText(g, "Models appear when local usage is available", new RectangleF(x, card.Top + 31, card.Width - pad * 2, 21),
                    11, Muted, false, StringAlignment.Near, true);
                return;
            }

            const int rowHeight = 33;
            var viewport = RectangleF.FromLTRB(card.Left + 1, card.Top + 32, card.Right - 5, card.Bottom - 5);
            int totalHeight = view.Models.Count * rowHeight;
            int maximum = ScrollMaximum(viewport, totalHeight);
            modelsOffset = Math.Min(modelsOffset, maximum);
            if (maximum > 0)
                rightEdge -= 5;

            float costWidth = card.Width < 400 ? 64 : 81;
            float tokenWidth = card.Width < 400 ? 52 : 79;
            float tokensRight = rightEdge - costWidth - 10;
            DrawText(g, "Tokens", new RectangleF(tokensRight - tokenWidth, card.Top + 7, tokenWidth, 20), 11, Muted, false, StringAlignment.Far);
            DrawText(g, "Est. API cost", new RectangleF(rightEdge - costWidth, card.Top + 7, costWidth, 20), 11, Muted, false, StringAlignment.Far);
            Line(g, Edge, x, viewport.Top, rightEdge, viewport.Top);

            GraphicsState saved = g.Save();
            RectangleF previousClip = targetClip;
            targetClip = viewport;
            g.SetClip(viewport, CombineMode.Intersect);
            int firstVisible = modelsOffset / rowHeight;
            for (int i = firstVisible; i < view.Models.Count; i++)
            {
                float y = viewport.Top - modelsOffset + i * rowHeight;
                if (y >= viewport.Bottom)
                    break;
                ModelTotal model = view.Models[i];
                Color accent = ProviderColor(model.Provider);
                var row = RectangleF.FromLTRB(x - 4, y + 1, rightEdge + 4, y + rowHeight - 1);
                if (IsHovered(row))
                    Rounded(g, row, 5, Raised, null);
                Dot(g, accent, x, y + 8, 6);
                float labelX = x + 12;
                float labelWidth = tokensRight - tokenWidth - labelX - 8;
                DrawText(g, model.Model, new RectangleF(labelX, y + 2, labelWidth, 17), 12, Primary, true);
                DrawText(g, ProviderName(model.Provider), new RectangleF(labelX, y + 17, labelWidth, 15), 11, Muted);
                DrawText(g, CompactNumber(model.Totals.Tokens), new RectangleF(tokensRight - tokenWidth, y, tokenWidth, rowHeight),
                    12, Primary, true, StringAlignment.Far);
                DrawText(g, CostText(model.Totals) + (model.Totals.Unpriced > 0 && model.Totals.Unpriced < model.Totals.Count ? "*" : ""),
                    new RectangleF(rightEdge - costWidth, y, costWidth, rowHeight), 12,
                    model.Totals.Unpriced > 0 ? Amber : Secondary, false, StringAlignment.Far);
                AddTarget(g, row, null, model.Model + " · " + ProviderName(model.Provider) + "\n" +
                    ExactNumber(model.Totals.Tokens) + " tokens\n" + CostDetail(model.Totals), null);
                if (i < view.Models.Count - 1)
                    Line(g, Color.FromArgb(33, 46, 64), x, y + rowHeight, rightEdge, y + rowHeight);
            }
            g.Restore(saved);
            targetClip = previousClip;
            DrawScroll(g, viewport, totalHeight, false);
        }

        private void DrawCoverage(Graphics g, RectangleF footer)
        {
            Analytics view = GetAnalytics();
            int active = view.Daily.Count(d => d.Count > 0);
            string period = days == 1 ? "Today" : (active + " of " + days + " days with data");
            if (days == 1 && active == 0)
                period = "No usage today";
            string line = "Local history  ·  " + period;
            DrawText(g, line, new RectangleF(footer.Left, footer.Top, footer.Width - 116, footer.Height), 11, Muted);

            var notes = new List<string> { "Coverage " + view.Start.ToString("d", CultureInfo.CurrentCulture) + " – " +
                view.Today.ToString("d", CultureInfo.CurrentCulture) + "\n" + active + " of " + days + " selected days have local usage." };
            if (view.Total.Unpriced > 0)
                notes.Add(CostDetail(view.Total));
            var enabled = new HashSet<string>(state.EnabledIds, StringComparer.OrdinalIgnoreCase);
            foreach (var item in state.History.Notes.OrderBy(n => n.Key))
            {
                if (!string.IsNullOrWhiteSpace(item.Value) && (enabled.Contains(item.Key)
                    ? provider == null || string.Equals(provider, item.Key, StringComparison.OrdinalIgnoreCase)
                    : !KnownProvider(item.Key)))
                    notes.Add(ProviderName(item.Key) + "\n" + item.Value);
            }
            var info = new RectangleF(footer.Right - 106, footer.Top, 106, footer.Height);
            DrawIcon(g, "info", info.Left + 9, info.Top + info.Height / 2, Secondary);
            DrawText(g, "Coverage notes", RectangleF.FromLTRB(info.Left + 19, info.Top, info.Right, info.Bottom), 11, Secondary);
            AddTarget(g, info, null, string.Join("\n\n", notes), null);
        }

        private static bool KnownProvider(string id)
        {
            return string.Equals(id, "claude", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "codex", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "google", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "deepseek", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "openrouter", StringComparison.OrdinalIgnoreCase);
        }

        private static string ExactNumber(decimal value) { return value.ToString("N0", CultureInfo.CurrentCulture); }

        private static string CompactNumber(decimal value)
        {
            decimal magnitude = Math.Abs(value);
            if (magnitude == 0) return "0";
            if (magnitude < 1) return value.ToString("0.##", CultureInfo.CurrentCulture);
            decimal divisor = 1;
            string suffix = "";
            if (magnitude >= 1000000000000m) { divisor = 1000000000000m; suffix = "T"; }
            else if (magnitude >= 1000000000m) { divisor = 1000000000m; suffix = "B"; }
            else if (magnitude >= 1000000m) { divisor = 1000000m; suffix = "M"; }
            else if (magnitude >= 1000m) { divisor = 1000m; suffix = "K"; }
            return (value / divisor).ToString("0.#", CultureInfo.CurrentCulture) + suffix;
        }

        private static string CostText(Totals total)
        {
            if (total.Count == 0 || total.Count == total.Unpriced)
                return "—";
            if (total.Cost > 0 && total.Cost < 0.01)
                return "<$0.01";
            return "$" + total.Cost.ToString("N2", CultureInfo.CurrentCulture);
        }

        private static string CostDetail(Totals total)
        {
            if (total.Count == 0)
                return "No local cost data";
            if (total.Count == total.Unpriced)
                return "Estimated API cost unavailable for " + ExactNumber(total.UnpricedTokens) + " tokens";
            string known = "Estimated API cost " + CostText(total) + " USD";
            return total.Unpriced == 0 ? known : known + "\nPartial estimate · " + ExactNumber(total.UnpricedTokens) + " tokens unpriced";
        }
    }
}
