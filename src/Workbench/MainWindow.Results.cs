using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private static string ResultGlance(string text, string fallback)
        {
            var line = (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(value => value.Trim()).FirstOrDefault(value => value.Length > 0);
            if (line == null || System.Text.RegularExpressions.Regex.IsMatch(line, @"(?:file:///|[A-Za-z]:[\\/]|\bwork-[a-f0-9]{32}\b)"))
                return fallback;
            const int limit = 96;
            if (line.Length <= limit) return line;
            int cut = line.LastIndexOfAny(new[] { '。', '！', '？' }, limit - 1);
            return cut >= 32 ? line.Substring(0, cut + 1) : line.Substring(0, Char.IsHighSurrogate(line[limit - 1]) ? limit - 1 : limit) + "…";
        }

        private readonly Dictionary<string, Dictionary<string, string>> _dotSummaryStates =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        private string _dotSummaryRevision;
        private event Action DotSummaryStatesChanged;

        private void RefreshDotSummaryStates()
        {
            if (_dotSummaryRevision == null) return;
            string revision = _dispatch.Revision();
            if (_dotSummaryRevision == revision) return;
            _dotSummaryRevision = revision;
            _dotSummaryStates.Clear();
            if (DotSummaryStatesChanged != null) DotSummaryStatesChanged();
        }

        private string ReadDotSummaryState(string workId, string model, string key)
        {
            if (_dotSummaryRevision == null) _dotSummaryRevision = _dispatch.Revision();
            Dictionary<string, string> states;
            string scope = workId + "|" + model;
            if (!_dotSummaryStates.TryGetValue(scope, out states))
                _dotSummaryStates[scope] = states = _dispatch.ReplySummaryStates(workId, model);
            string state;
            return states.TryGetValue(key, out state) ? state : null;
        }

        private void AddDotSummary(Panel panel, string workId, ConversationMessage reply)
        {
            if (String.IsNullOrEmpty(workId)) return;
            var chat = _services.Conversation;
            if (reply.Author == "Codex" || reply.IsCodexGeminiReturn)
                AddDotSummaryControl(panel, workId, "Codex", chat.CodexReplySummaryKey(workId, reply), delegate {
                    bool alreadySummarized;
                    chat.EnsureCodexReplySummary(workId, reply, out alreadySummarized);
                }, reply.LegacyDotSummary);
            else if (reply.Author == "Gemini")
                AddDotSummaryControl(panel, workId, "Gemini", chat.GeminiSummaryKey(workId, reply),
                    () => chat.EnsureGeminiSummary(workId, reply));
        }

        private void AddDotSummary(Panel panel, WorkEvent reply)
        {
            if (reply.Project != "Gemini" || !IsAgentReply(reply)) return;
            var chat = _services.Conversation;
            AddDotSummaryControl(panel, reply.WorkId, "Gemini", chat.GeminiSummaryKey(reply.WorkId, reply),
                () => chat.EnsureGeminiSummary(reply.WorkId, reply));
        }

        private void AddDotSummaryControl(Panel panel, string workId, string model, string key, Action request, string legacy = null)
        {
            if (key == null) return;
            var host = new Border { Margin = new Thickness(0, 3, 0, 5) };
            string lastState = null;
            bool initialized = false;
            Action render = delegate {
                string state = legacy == null ? ReadDotSummaryState(workId, model, key) : "完成";
                if (initialized && state == lastState) return;
                initialized = true;
                lastState = state;
                if (state == null)
                {
                    var button = MakeActionButton("让 Dot 总结要点", "#FFFFFF", "#0F766E", "#CBD5E1");
                    button.HorizontalAlignment = HorizontalAlignment.Left;
                    button.Click += async delegate {
                        button.IsEnabled = false;
                        try
                        {
                            await Task.Run(request);
                            RefreshDotSummaryStates();
                        }
                        catch (Exception error) { ShowBanner("摘要派单失败：" + error.Message, true); }
                        finally { button.IsEnabled = true; }
                    };
                    host.Child = button;
                    return;
                }

                var block = new StackPanel { Margin = new Thickness(9, 5, 8, 5) };
                var heading = new WrapPanel();
                heading.Children.Add(ConversationIcon("Dot", 15));
                var title = FollowCompact("Dot · 回复要点", 12, "#0F766E");
                title.FontWeight = FontWeights.SemiBold;
                heading.Children.Add(title);
                block.Children.Add(heading);
                string summary = state == "完成" ? _dispatch.ReplySummaryFor(workId, model, key) ?? legacy : null;
                if (!String.IsNullOrWhiteSpace(summary)) block.Children.Add(ConversationSelectableText(ConversationDisplay.Reply(summary, "Dot").Text, "Dot 回复要点"));
                else
                {
                    string status = state == "待转交" ? "等待 Dot 领取" :
                        state == "处理中" ? "Dot 正在整理" : state == "完成" ? "摘要文件暂不可读" : state;
                    heading.Children.Add(new TextBlock { Text = status, FontSize = 11, Margin = new Thickness(7, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center, Foreground = CreateBrush("#475569") });
                }
                host.Child = new Border { Child = block, BorderBrush = CreateBrush("#84C9BD"), BorderThickness = new Thickness(2, 0, 0, 0),
                    Background = SystemParameters.HighContrast ? SystemColors.WindowBrush : CreateBrush("#F2FAF8") };
            };
            render();
            host.Loaded += delegate { DotSummaryStatesChanged += render; render(); };
            host.Unloaded += delegate { DotSummaryStatesChanged -= render; };
            panel.Children.Add(host);
        }

        private string RelayResultImage(WorkEvent feedback)
        {
            return feedback.Project == "Gemini" || feedback.Project == "DeepSeek" ?
                _services.Web(feedback.Project).VisualFor(feedback) : null;
        }

        private static string ResultLocalPath(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            try
            {
                var uri = new Uri(WorkLink.Normalize(value));
                return uri.IsFile ? uri.LocalPath : null;
            }
            catch (InvalidDataException) { return null; }
            catch (UriFormatException) { return null; }
            catch (ArgumentException) { return null; }
        }

        private List<string> ResultPaths(WorkEvent entry, string relayImage = null, bool includeReply = true, string author = null)
        {
            string image = ResultLocalPath(entry.EvidenceLink);
            if (image != null)
            {
                string saved = Path.Combine(_services.DataDirectory, "coordination", "assistant-media", Path.GetFileName(image));
                if (File.Exists(saved)) image = saved;
                if (author == "Gemini" && entry.Status == Coordination.Resolved && FeedbackDiagram.IsLegacyOutline(image, entry.Note, "Gemini"))
                    image = null;
            }
            string reply = includeReply ? ReplyMarkdown.SaveEvent(_services.DataDirectory, entry, author) : null;
            return new[] { ResultLocalPath(entry.Link), reply, image, ResultLocalPath(relayImage) }
                .Where(path => path != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string ResultDisplayName(string path, int position)
        {
            string file = Path.GetFileName(path);
            string extension = Path.GetExtension(file).ToLowerInvariant();
            if (IsAttachmentImage(extension) &&
                System.Text.RegularExpressions.Regex.IsMatch(file, @"^work-[a-f0-9]{32}\.", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return "结果图 " + position + extension;
            return file;
        }

        private UIElement BuildResultFileTile(string path, int position, bool largeImages)
        {
            string file = ResultDisplayName(path, position);
            string extension = Path.GetExtension(path).ToLowerInvariant();
            string family = AttachmentFamily(extension);
            var thumb = IsAttachmentImage(extension) ? ReadAttachmentBitmap(path, null, largeImages ? 288 : 140) : null;
            bool largePreview = largeImages && thumb != null;
            var name = FollowCompact(file, largePreview ? 11 : 12, "#17263D");
            name.TextWrapping = largePreview ? TextWrapping.NoWrap : TextWrapping.Wrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.MaxHeight = 33;
            name.VerticalAlignment = VerticalAlignment.Center;
            UIElement content;
            if (largePreview)
            {
                var preview = new StackPanel { Width = 144 };
                preview.Children.Add(new Border { CornerRadius = new CornerRadius(6), Background = CreateBrush("#EEF3F8"),
                    Padding = new Thickness(3), Child = new Image { Source = thumb, Height = 84, Stretch = Stretch.Uniform } });
                name.Margin = new Thickness(2, 3, 2, 0);
                preview.Children.Add(name);
                content = preview;
            }
            else
            {
                var card = new DockPanel { Width = thumb == null ? 216 : 141, Margin = new Thickness(0, 0, 4, 0) };
                FrameworkElement mark;
                if (thumb != null)
                    mark = new Image { Source = thumb, Width = 48, Height = 30, Stretch = Stretch.Uniform };
                else
                {
                    var type = FollowCompact(extension.TrimStart('.').ToUpperInvariant(), 10, AttachmentColor(family).ToString());
                    type.FontWeight = FontWeights.Bold;
                    type.HorizontalAlignment = HorizontalAlignment.Center;
                    type.VerticalAlignment = VerticalAlignment.Center;
                    mark = new Border { Width = 43, Height = 27, CornerRadius = new CornerRadius(4),
                        Background = CreateBrush("#EEF3F8"), Child = type };
                }
                mark.Margin = new Thickness(0, 0, 8, 0);
                DockPanel.SetDock(mark, Dock.Left);
                card.Children.Add(mark);
                card.Children.Add(name);
                content = card;
            }
            var tile = MakeActionButton("", "#F8FAFC", "#17263D", "#DCE5EF");
            tile.Content = content;
            tile.HorizontalContentAlignment = HorizontalAlignment.Left;
            tile.Padding = new Thickness(6, 2, 6, 2);
            tile.Height = largePreview ? Double.NaN : 41;
            tile.Margin = new Thickness(0, 0, 6, 5);
            tile.IsEnabled = File.Exists(path);
            tile.ToolTip = tile.IsEnabled ? file : file + " · 文件已移走或暂不可用";
            if (tile.IsEnabled) EnableAttachmentDrag(tile, path);
            ToolTipService.SetShowOnDisabled(tile, true);
            AutomationProperties.SetName(tile, (thumb == null ? "打开返回文件 " : "预览返回图片 ") + file);
            tile.Click += delegate {
                if (thumb != null) ShowAttachmentPreview(file, path, null);
                else UseWorkLink(path, true);
            };
            return tile;
        }

        private StackPanel BuildFeedbackResults(List<string> files)
        {
            string chart = files.FirstOrDefault(path => ResultDisplayName(path, 1).StartsWith("结果图 ", StringComparison.Ordinal));
            var thumbnail = chart == null ? null : ReadAttachmentBitmap(chart, null, 640);
            if (thumbnail == null) return BuildResultFiles(files, 2, true);

            var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 2) };
            var open = MakeActionButton("", "#F2F6FC", "#173B7A", "#DBE5F3");
            open.Height = Double.NaN;
            open.HorizontalAlignment = HorizontalAlignment.Stretch;
            open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            open.Padding = new Thickness(6);
            var content = new StackPanel();
            content.Children.Add(new Image { Source = thumbnail, Height = 235, Stretch = Stretch.Uniform });
            var caption = FollowCompact("查看完整结果图", 11, "#173B7A");
            caption.HorizontalAlignment = HorizontalAlignment.Right;
            content.Children.Add(caption);
            open.Content = content;
            AutomationProperties.SetName(open, "查看完整结果图");
            open.Click += delegate { ShowAttachmentPreview("结果图", chart, null); };
            EnableAttachmentDrag(open, chart);
            panel.Children.Add(open);
            var remaining = files.Where(path => path != chart).ToList();
            if (remaining.Count != 0) panel.Children.Add(BuildResultFiles(remaining, 2, true));
            return panel;
        }

        private StackPanel BuildResultFiles(IEnumerable<string> paths, int limit = Int32.MaxValue, bool largeImages = false)
        {
            var files = paths.ToList();
            var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 1) };
            var rail = new WrapPanel();
            var gallery = new WrapPanel();
            for (int i = 0; i < Math.Min(files.Count, limit); i++)
            {
                var row = largeImages && IsAttachmentImage(Path.GetExtension(files[i])) ? gallery : rail;
                row.Children.Add(BuildResultFileTile(files[i], i + 1, largeImages));
            }
            if (files.Count > limit)
            {
                var more = MakeActionButton("+" + (files.Count - limit), "#FFFFFF", "#334155", "#DCE2EC");
                AutomationProperties.SetName(more, "查看其余 " + (files.Count - limit) + " 个文件");
                more.VerticalAlignment = VerticalAlignment.Center;
                more.Click += delegate { ShowFollowDetail("返回文件", BuildResultFiles(files)); };
                rail.Children.Add(more);
            }
            if (rail.Children.Count > 0) panel.Children.Add(rail);
            if (gallery.Children.Count > 0) panel.Children.Add(gallery);
            return panel;
        }
    }
}
