using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;

namespace AiUsage
{
    internal sealed partial class Dashboard
    {
        private const int SubscriptionHeaderHeight = 32;

        private static string ProviderName(string id)
        {
            switch (id)
            {
                case "claude": return "Claude";
                case "codex": return "Codex";
                case "google": return "Google";
                case "deepseek": return "DeepSeek";
                case "openrouter": return "OpenRouter";
                default: return string.IsNullOrWhiteSpace(id) ? "Unknown provider" : id;
            }
        }

        private static Color ProviderColor(string id)
        {
            switch (id)
            {
                case "claude": return Color.FromArgb(248, 171, 139);
                case "google": return Color.FromArgb(129, 169, 255);
                case "deepseek": return Color.FromArgb(186, 161, 249);
                case "openrouter": return Color.FromArgb(111, 210, 190);
                default: return Mint;
            }
        }

        private ProviderResult Result(string id)
        {
            ProviderResult value;
            return state.Results.TryGetValue(id, out value) ? value : null;
        }

        private static int SubscriptionHeight(ProviderResult result, bool compact)
        {
            bool hasMeters = result != null && result.Meters.Count > 0;
            int body = hasMeters ? result.Meters.Sum(meter => MeterHeight(meter)) : 23;
            int footer = ShowsSource(result, compact) ? 19 : 6;
            return SubscriptionHeaderHeight + body + footer;
        }

        private static bool ShowsSource(ProviderResult result, bool compact)
        {
            return !compact && (result == null || result.Success || result.Meters.Count > 0);
        }

        private static bool HasPercent(Meter meter)
        {
            return meter.Remaining.HasValue && !double.IsNaN(meter.Remaining.Value) && !double.IsInfinity(meter.Remaining.Value);
        }

        private static int MeterHeight(Meter meter)
        {
            return !HasPercent(meter) && meter.ResetUtc.HasValue ? 31 : 26;
        }

        private int SubscriptionsHeight(bool compact)
        {
            string[] ids = state.EnabledIds;
            return ids.Length == 0 ? 49 : ids.Sum(id => SubscriptionHeight(Result(id), compact) + 8) - 8;
        }

        private void SelectProvider(string id)
        {
            provider = id == provider ? null : id;
            modelsOffset = 0;
            analytics = null;
            StopTip();
            Invalidate();
        }

        private void DrawSubscriptions(Graphics g, RectangleF region, bool compact, float bodyTop)
        {
            float buttonWidth = region.Width < 230 ? 78 : 86;
            float headingWidth = region.Width - (compact ? 138 : buttonWidth + 6);
            int headingSize = compact || region.Width < 220 ? 13 : (region.Width < 245 ? 14 : 17);
            DrawText(g, "Quota remaining", new RectangleF(region.Left, region.Top, headingWidth, 26), headingSize, Primary, true);
            if (!compact)
            {
                var reset = new RectangleF(region.Right - buttonWidth, region.Top, buttonWidth, 26);
                bool all = provider == null;
                Rounded(g, reset, 6, all ? Color.FromArgb(24, 49, 48) : (IsHovered(reset) ? Raised : Surface), all ? null : (Color?)Edge);
                DrawText(g, "All providers", reset, 11, all ? Mint : Secondary, true, StringAlignment.Center);
                AddTarget(g, reset, "all", "Show analytics for all enabled providers", delegate { SelectProvider(null); });
            }

            var viewport = RectangleF.FromLTRB(region.Left, bodyTop, region.Right, region.Bottom);
            if (viewport.Height <= 0)
                return;
            string[] ids = state.EnabledIds;
            if (ids.Length == 0)
            {
                Rounded(g, new RectangleF(viewport.Left, viewport.Top, viewport.Width, 48), 9, Surface, Edge);
                DrawText(g, "No providers enabled", RectangleF.Inflate(new RectangleF(viewport.Left, viewport.Top, viewport.Width, 48), -12, 0), 12, Secondary);
                return;
            }

            int total = SubscriptionsHeight(compact);
            int maximum = ScrollMaximum(viewport, total);
            subscriptionsOffset = Math.Min(maximum, subscriptionsOffset);
            float width = viewport.Width - (maximum > 0 ? 9 : 0);
            float top = viewport.Top - subscriptionsOffset;
            GraphicsState saved = g.Save();
            RectangleF previousClip = targetClip;
            g.SetClip(viewport, CombineMode.Intersect);
            targetClip = viewport;
            foreach (string id in ids)
            {
                ProviderResult result = Result(id);
                float height = SubscriptionHeight(result, compact);
                var card = new RectangleF(viewport.Left + 0.5f, top + 0.5f, width - 1, height - 1);
                if (card.IntersectsWith(viewport))
                    DrawSubscriptionCard(g, card, id, result, compact);
                top += height + 8;
            }
            targetClip = previousClip;
            g.Restore(saved);
            DrawScroll(g, viewport, total, true);
        }

        private void DrawSubscriptionCard(Graphics g, RectangleF card, string id, ProviderResult result, bool compact)
        {
            Color accent = ProviderColor(id);
            bool selected = id == provider && !compact;
            bool highlight = !compact && !selected && IsHovered(card);
            Rounded(g, card, 10, selected ? Color.FromArgb(24, 37, 50) : (highlight ? Raised : Surface),
                selected ? Color.FromArgb(64, accent.R, accent.G, accent.B) : Edge);
            float pad = compact ? 10 : 11;
            float x = card.Left + pad;
            float w = card.Width - pad * 2;
            string name = ProviderName(id);
            if (!compact)
                AddTarget(g, card, "provider-" + id, "Filter analytics to " + name, delegate { SelectProvider(id); });
            var icon = new RectangleF(x, card.Top + 8, 21, 21);
            DrawProviderMark(g, id, icon, accent);
            DrawText(g, name, RectangleF.FromLTRB(icon.Right + 7, icon.Top, card.Right - pad - 24, icon.Bottom),
                14, Primary, true, StringAlignment.Near, true);

            string status = result == null ? (state.Busy ? "Loading" : "Awaiting data") : result.Status;
            string detail = result == null ? "A subscription snapshot has not been received." : result.Detail;
            string diagnostic = Diagnostic(status, detail, result);
            bool failed = result != null && !result.Success;
            bool hasMeters = result != null && result.Meters.Count > 0;
            if (ShowsSource(result, compact))
            {
                string freshness = result == null || result.UpdatedUtc == DateTime.MinValue ? null : Age(result.UpdatedUtc);
                string source = string.IsNullOrWhiteSpace(freshness) ? status : status + "  ·  " + freshness;
                var sourceBounds = new RectangleF(x, card.Bottom - 17, w, 14);
                DrawText(g, source, sourceBounds, 11, failed ? Amber : Muted);
                AddTarget(g, sourceBounds, null, diagnostic, null);
            }
            else if (compact && (failed || !hasMeters))
            {
                var hint = new RectangleF(card.Right - 28, card.Top + 10, 18, 17);
                DrawIcon(g, "info", hint.Left + 9, hint.Top + 8, failed ? Amber : Muted);
                AddTarget(g, hint, null, diagnostic, null);
            }

            float top = card.Top + SubscriptionHeaderHeight;
            if (hasMeters)
            {
                foreach (Meter meter in result.Meters)
                {
                    int rowHeight = MeterHeight(meter);
                    DrawMeter(g, new RectangleF(x, top, w, rowHeight), meter, accent, failed, id == "google");
                    top += rowHeight;
                }
            }
            else
            {
                var empty = new RectangleF(x, top, w, 23);
                string message = compact || failed ? (status ?? "Usage unavailable") : "Usage unavailable";
                DrawText(g, message, empty, 12, failed ? Amber : Secondary);
                AddTarget(g, empty, null, diagnostic, null);
            }
        }

        private void DrawMeter(Graphics g, RectangleF row, Meter meter, Color accent, bool failed, bool google)
        {
            double? percent = HasPercent(meter) ? Math.Max(0, Math.Min(100, meter.Remaining.Value)) : (double?)null;
            string value = percent.HasValue ? DisplayPercent(percent.Value) : meter.Value;
            if (string.IsNullOrWhiteSpace(value))
                value = "Unknown";
            bool expires = !percent.HasValue && !string.IsNullOrWhiteSpace(meter.Value) &&
                (meter.Label ?? "").IndexOf("reset", StringComparison.OrdinalIgnoreCase) >= 0;
            string reset = meter.ResetUtc.HasValue ? Countdown(meter.ResetUtc.Value, expires) : null;
            bool secondLine = !percent.HasValue && reset != null;
            string tail = reset == null || secondLine ? value : value + " · " + reset;
            float tailWidth = Math.Min(row.Width * 0.57f, (float)Math.Ceiling(g.MeasureString(tail, Face(11, true), int.MaxValue, right).Width));
            bool bar = percent.HasValue || string.Equals(value, "Unknown", StringComparison.Ordinal);
            Color valueColor = failed ? Amber : (percent.HasValue && percent.Value <= 10 ? Amber : Primary);
            float textTop = bar || secondLine ? row.Top : row.Top + 3;
            var labelBox = new RectangleF(row.Left, textTop, row.Width - tailWidth - 6, 16);
            const int labelSize = 12;
            string label = google ? FitGoogleLabel(g, meter.Label, labelSize, labelBox.Width) : meter.Label;
            DrawText(g, label, labelBox, labelSize, Secondary, false);
            DrawText(g, tail, new RectangleF(row.Right - tailWidth, textTop, tailWidth, 16),
                11, valueColor, true, StringAlignment.Far);
            if (secondLine)
                DrawText(g, reset, new RectangleF(row.Left, row.Top + 15, row.Width, 15), 11, Muted, false, StringAlignment.Far);
            else if (bar)
            {
                var track = new RectangleF(row.Left, row.Top + 18, row.Width, 4);
                Rounded(g, track, 2, Edge, null);
                if (percent.HasValue && percent.Value > 0)
                {
                    track.Width = Math.Max(2, track.Width * (float)percent.Value / 100);
                    Rounded(g, track, 2, percent.Value <= 10 ? Amber : accent, null);
                }
            }
            else
                Line(g, Edge, row.Left, row.Bottom - 3, row.Right, row.Bottom - 3);

            string tip = (meter.Label ?? "Usage") + "\n" +
                (percent.HasValue ? DisplayPercent(percent.Value) + " remaining" : value);
            if (percent == 0)
                tip += " (exhausted)";
            if (percent.HasValue && !string.IsNullOrWhiteSpace(meter.Value))
                tip += "\n" + meter.Value;
            if (meter.ResetUtc.HasValue)
                tip += (expires ? "\nExpires " : "\nReset ") + meter.ResetUtc.Value.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);
            AddTarget(g, row, null, tip, null);
        }

        private string FitGoogleLabel(Graphics g, string label, int size, float width)
        {
            if (string.IsNullOrWhiteSpace(label))
                return label;
            Font font = Face(size, false);
            if (g.MeasureString(label, font, int.MaxValue, left).Width <= width)
                return label;
            int split = label.LastIndexOf(' ');
            if (split <= 0)
                return label;
            string suffix = label.Substring(split);
            if (!suffix.Equals(" Weekly", StringComparison.OrdinalIgnoreCase) &&
                !suffix.Equals(" 5-hour", StringComparison.OrdinalIgnoreCase))
                return label;
            string group = label.Substring(0, split);
            if (group.EndsWith(" models", StringComparison.OrdinalIgnoreCase))
                group = group.Substring(0, group.Length - " models".Length);
            if (g.MeasureString(group + suffix, font, int.MaxValue, left).Width <= width)
                return group + suffix;
            group = group.Replace(" and ", " + ");
            if (g.MeasureString(group + suffix, font, int.MaxValue, left).Width <= width)
                return group + suffix;
            while (group.Length > 1 && g.MeasureString(group + "…" + suffix, font, int.MaxValue, left).Width > width)
                group = group.Substring(0, group.Length - 1).TrimEnd();
            return group + "…" + suffix;
        }

        private static string DisplayPercent(double percent)
        {
            if (percent > 0 && percent < 1)
                return "<1%";
            if (percent > 99 && percent < 100)
                return ">99%";
            return percent.ToString("0", CultureInfo.CurrentCulture) + "%";
        }

        private static string Countdown(DateTime utc, bool expires)
        {
            TimeSpan time = utc.ToUniversalTime() - DateTime.UtcNow;
            if (time.TotalSeconds <= 0) return expires ? "Expired" : "Reset due";
            string prefix = expires ? "Expires in " : "in ";
            if (time.TotalDays >= 1) return prefix + time.Days + "d " + time.Hours + "h";
            if (time.TotalHours >= 1) return prefix + time.Hours + "h " + time.Minutes + "m";
            if (time.TotalMinutes >= 1) return prefix + time.Minutes + "m";
            return prefix + "<1m";
        }

        private static string Age(DateTime utc)
        {
            TimeSpan age = DateTime.UtcNow - utc.ToUniversalTime();
            if (age.TotalMinutes < 1) return "just now";
            if (age.TotalHours < 1) return age.Minutes + "m ago";
            if (age.TotalDays < 1) return age.Hours + "h ago";
            return age.Days + "d ago";
        }

        private static string Diagnostic(string status, string detail, ProviderResult result)
        {
            string tip = status ?? "Usage source";
            if (!string.IsNullOrWhiteSpace(detail))
                tip += "\n" + detail;
            if (result != null && result.UpdatedUtc != DateTime.MinValue)
                tip += "\nUpdated " + result.UpdatedUtc.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);
            return tip;
        }

        private void DrawFreshness(Graphics g, RectangleF bounds)
        {
            var available = state.EnabledIds.Select(Result).Where(r => r != null && r.Success && r.UpdatedUtc != DateTime.MinValue);
            DateTime latest = available.Select(r => r.UpdatedUtc).DefaultIfEmpty(DateTime.MinValue).Max();
            string status = state.Busy ? "Refreshing…" : (latest == DateTime.MinValue ? "Awaiting usage" : "Updated " + Age(latest));
            float textWidth = (float)Math.Ceiling(g.MeasureString(status, Face(11, true), int.MaxValue, right).Width) + 2;
            var text = new RectangleF(bounds.Right - textWidth, bounds.Top, textWidth, bounds.Height);
            DrawText(g, status, text, 11, Secondary, true, StringAlignment.Far);
            Dot(g, state.Busy ? ProviderColor("google") : (latest == DateTime.MinValue ? Muted : Mint),
                text.Left - 13, bounds.Top + (bounds.Height - 6) / 2, 6);
        }

        private static void DrawProviderMark(Graphics g, string id, RectangleF box, Color color)
        {
            Rounded(g, box, 5, Color.FromArgb(32, color.R, color.G, color.B), null);
            float x = box.Left + box.Width / 2;
            float y = box.Top + box.Height / 2;
            using (var pen = new Pen(color, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var brush = new SolidBrush(color))
            {
                switch (id)
                {
                    case "claude":
                        for (int i = 0; i < 9; i++)
                        {
                            double angle = i * Math.PI * 2 / 9;
                            float radius = i % 2 == 0 ? 6 : 4.7f;
                            g.DrawLine(pen, x, y, x + radius * (float)Math.Cos(angle), y + radius * (float)Math.Sin(angle));
                        }
                        break;
                    case "codex":
                        g.DrawLines(pen, new[] { new PointF(x - 5, y - 3.6f), new PointF(x - 1.5f, y), new PointF(x - 5, y + 3.6f) });
                        g.DrawLine(pen, x + 0.5f, y + 3.6f, x + 5, y + 3.6f);
                        break;
                    case "google":
                        using (var path = new GraphicsPath())
                        {
                            path.AddBezier(x, y - 7, x + 1.3f, y - 2.4f, x + 2.4f, y - 1.3f, x + 7, y);
                            path.AddBezier(x + 7, y, x + 2.4f, y + 1.3f, x + 1.3f, y + 2.4f, x, y + 7);
                            path.AddBezier(x, y + 7, x - 1.3f, y + 2.4f, x - 2.4f, y + 1.3f, x - 7, y);
                            path.AddBezier(x - 7, y, x - 2.4f, y - 1.3f, x - 1.3f, y - 2.4f, x, y - 7);
                            g.FillPath(brush, path);
                        }
                        break;
                    case "deepseek":
                        g.DrawBezier(pen, x - 7, y - 0.5f, x - 4, y + 6, x + 3, y + 5.5f, x + 6.5f, y - 4);
                        g.DrawBezier(pen, x - 7, y - 0.5f, x - 3, y - 4, x + 1.8f, y - 3, x + 3, y + 0.5f);
                        g.FillEllipse(brush, x - 3, y - 1.1f, 1.7f, 1.7f);
                        break;
                    case "openrouter":
                        g.DrawLines(pen, new[] { new PointF(x - 7, y), new PointF(x - 3, y), new PointF(x + 1, y - 4), new PointF(x + 6, y - 4) });
                        g.DrawLines(pen, new[] { new PointF(x - 3, y), new PointF(x + 1, y + 4), new PointF(x + 6, y + 4) });
                        break;
                    default:
                        g.FillEllipse(brush, x - 3, y - 3, 6, 6);
                        break;
                }
            }
        }
    }
}
