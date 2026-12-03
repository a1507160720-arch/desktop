using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DailyWorkDesk
{
    public sealed class FeedbackDiagram
    {
        public string Kind { get; set; }
        public string Title { get; set; }
        public string Unit { get; set; }
        public List<FeedbackDiagramItem> Items { get; set; }

        internal static string Save(string folder, string ticket, string summary, string provider, string specification = null)
        {
            var spec = specification == null ? Outline(summary) : Read(specification);
            if (spec == null) return null;
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, ticket + ".png");
            string staged = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(Draw(spec, provider)));
                using (var stream = File.Create(staged)) encoder.Save(stream);
                if (File.Exists(path)) File.Replace(staged, path, null);
                else File.Move(staged, path);
                return path;
            }
            finally { if (File.Exists(staged)) File.Delete(staged); }
        }

        private sealed class LegacyVisualCheck
        {
            internal long Stamp, Bytes;
            internal bool Matches;
        }

        private static readonly Dictionary<string, LegacyVisualCheck> legacyChecks =
            new Dictionary<string, LegacyVisualCheck>(StringComparer.OrdinalIgnoreCase);

        internal static bool IsLegacyOutline(string path, string summary, string provider)
        {
            if (String.IsNullOrEmpty(path) || String.IsNullOrEmpty(summary)) return false;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > 8000000) return false;
            long stamp = file.LastWriteTimeUtc.Ticks;
            lock (legacyChecks)
            {
                LegacyVisualCheck known;
                if (legacyChecks.TryGetValue(path, out known) && known.Stamp == stamp && known.Bytes == file.Length)
                    return known.Matches;
            }
            bool matches = false;
            var outline = Outline(summary);
            if (outline != null)
            {
                using (var buffer = new MemoryStream())
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(Draw(outline, provider)));
                    encoder.Save(buffer);
                    matches = buffer.Length == file.Length && File.ReadAllBytes(path).SequenceEqual(buffer.ToArray());
                }
            }
            lock (legacyChecks) legacyChecks[path] = new LegacyVisualCheck { Stamp = stamp, Bytes = file.Length, Matches = matches };
            return matches;
        }

        internal static string SaveFallback(string folder, string ticket, string summary, string provider)
        {
            try { return Save(folder, ticket, summary, provider); }
            catch (IOException error) { Program.LogRuntimeFailure(error); }
            catch (UnauthorizedAccessException error) { Program.LogRuntimeFailure(error); }
            catch (OutOfMemoryException error) { Program.LogRuntimeFailure(error); }
            return null;
        }

        private static FeedbackDiagram Read(string path)
        {
            var file = new FileInfo(path);
            if (file.Length > 16000) throw new InvalidDataException("图表 JSON 最多 16 KB。");
            var spec = new JavaScriptSerializer { MaxJsonLength = 16000, RecursionLimit = 12 }
                .Deserialize<FeedbackDiagram>(File.ReadAllText(file.FullName));
            if (spec == null || (spec.Kind != "evidence" && spec.Kind != "process" && spec.Kind != "comparison") ||
                !ValidText(spec.Title, 72) || spec.Items == null || spec.Items.Count < 2 || spec.Items.Count > 6)
                throw new InvalidDataException("图表须包含标题、类型和 2–6 个条目。");
            bool numeric = spec.Kind == "comparison";
            if ((numeric && !ValidText(spec.Unit, 24)) || spec.Items.Any(item => item == null || !ValidText(item.Label, 52) ||
                (!String.IsNullOrEmpty(item.Detail) && !ValidText(item.Detail, 128)) ||
                (numeric && (!item.Value.HasValue || Double.IsNaN(item.Value.Value) || Double.IsInfinity(item.Value.Value) || item.Value.Value < 0))))
                throw new InvalidDataException("请核对图表标签、说明、单位及非负数值。");
            return spec;
        }

        private static bool ValidText(string text, int length)
        {
            return !String.IsNullOrWhiteSpace(text) && text.Length <= length &&
                !text.Any(Char.IsControl);
        }

        private static FeedbackDiagram Outline(string summary)
        {
            if (String.IsNullOrWhiteSpace(summary)) return null;
            var lines = summary.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
            var points = lines.Where(line => Regex.IsMatch(line, @"^(?:[-*•]\s+|\d+[.、)]\s*)")).ToList();
            if (points.Count < 2)
                points = Regex.Split(String.Join(" ", lines), @"(?<=[。！？；])\s*").Where(line => !String.IsNullOrWhiteSpace(line)).ToList();
            var items = points.Select(line => Regex.Replace(line, @"^(?:[-*•#]+\s*|\d+[.、)]\s*)", "").Replace("**", "").Trim())
                .Where(line => line.Length > 0).Distinct().Take(5).Select(line => {
                    int separator = line.IndexOfAny(new[] { '：', ':' });
                    if (separator > 0 && separator <= 20 && separator < line.Length - 1)
                        return new FeedbackDiagramItem { Label = line.Substring(0, separator), Detail = Shorten(line.Substring(separator + 1).Trim(), 128) };
                    return new FeedbackDiagramItem { Label = Shorten(line, 128) };
                }).ToList();
            return items.Count == 0 ? null : new FeedbackDiagram { Kind = "evidence", Title = "总结要点", Items = items };
        }

        private static string Shorten(string text, int limit)
        {
            if (text.Length <= limit) return text;
            return text.Substring(0, Char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit) + "…";
        }

        private static BitmapSource Draw(FeedbackDiagram spec, string provider)
        {
            const int width = 960, top = 114, row = 112;
            int height = top + spec.Items.Count * row + 22;
            var visual = new DrawingVisual();
            var ink = Brush("#14243B");
            var muted = Brush("#465975");
            var accent = Brush("#2459A9");
            bool process = spec.Kind == "process", numeric = spec.Kind == "comparison";
            double max = numeric ? spec.Items.Max(item => item.Value.Value) : 0;
            using (var d = visual.RenderOpen())
            {
                d.DrawRectangle(Brush("#F2F6FC"), null, new Rect(0, 0, width, height));
                DrawText(d, provider + "  /  " + (numeric ? "对比 · " + spec.Unit : process ? "流程" : "要点与依据"),
                    18, accent, 42, 21, 850, 30);
                DrawText(d, spec.Title, 30, ink, 42, 49, 876, 55, true);

                for (int i = 0; i < spec.Items.Count; i++)
                {
                    var item = spec.Items[i];
                    int y = top + row * i;
                    d.DrawRoundedRectangle(Brushes.White, null, new Rect(40, y, 880, row - 12), 9, 9);
                    d.DrawRoundedRectangle(accent, null, new Rect(40, y + 12, 5, row - 36), 2, 2);
                    if (process)
                    {
                        d.DrawEllipse(Brush("#E8F0FD"), null, new Point(85, y + 38), 22, 22);
                        DrawText(d, (i + 1).ToString(CultureInfo.InvariantCulture), 21, accent, 78, y + 23, 35, 36, true);
                        if (i + 1 < spec.Items.Count)
                            DrawText(d, "↓", 20, accent, 77, y + 88, 30, 30, true);
                    }
                    int left = process ? 124 : 64;
                    bool detail = !String.IsNullOrWhiteSpace(item.Detail);
                    DrawText(d, item.Label, numeric ? 19 : 22, ink, left, y + 10,
                        numeric ? 645 : 899 - left, !detail && !numeric ? 80 : 43, true);
                    if (numeric)
                    {
                        const int start = 66, available = 620;
                        d.DrawRoundedRectangle(Brush("#E9EFF8"), null, new Rect(start, y + 51, available, 11), 4, 4);
                        double amount = max == 0 ? 0 : item.Value.Value / max * available;
                        if (amount > 0) d.DrawRoundedRectangle(accent, null, new Rect(start, y + 51, amount, 11), 4, 4);
                        DrawText(d, item.Value.Value.ToString("G", CultureInfo.InvariantCulture) + " " + spec.Unit, 18, accent,
                            704, y + 34, 195, 55, true);
                    }
                    if (detail) DrawText(d, item.Detail, numeric ? 14 : 17, muted, left, y + (numeric ? 69 : 43),
                        numeric ? 630 : 900 - left, numeric ? 28 : 49);
                }
            }
            var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            result.Render(visual);
            return result;
        }

        private static Brush Brush(string value) { return (Brush)new BrushConverter().ConvertFromString(value); }

        private static void DrawText(DrawingContext context, string text, double size, Brush ink,
            double x, double y, double width, double height, bool bold = false)
        {
            var font = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal,
                bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
            var format = new FormattedText(text, CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight, font, size, ink, 1.0) {
                MaxTextWidth = width, MaxTextHeight = height, Trimming = TextTrimming.CharacterEllipsis
            };
            context.DrawText(format, new Point(x, y));
        }
    }

    public sealed class FeedbackDiagramItem
    {
        public string Label { get; set; }
        public string Detail { get; set; }
        public double? Value { get; set; }
    }
}
