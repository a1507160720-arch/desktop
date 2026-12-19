using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using FilePath = System.IO.Path;
using GlyphPath = System.Windows.Shapes.Path;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private readonly HashSet<string> _openBoardDocumentTimelines = new HashSet<string>(StringComparer.Ordinal);

        private UIElement BuildBoardArtifacts(CodexOutputProjection projection)
        {
            if (projection == null || (projection.Replies.Count == 0 && projection.State == null)) return null;
            var panel = new StackPanel { Margin = new Thickness(0, 7, 0, 0) };
            var newest = projection.Replies.OrderByDescending(ArtifactDate).FirstOrDefault();
            if (newest != null)
            {
                var files = new WrapPanel();
                var label = FollowCompact("最新文档", 11.5, "#64748B");
                label.Margin = new Thickness(0, 5, 8, 0);
                files.Children.Add(label);
                for (int i = 0; i < Math.Min(2, newest.CodexArtifacts.Length); i++)
                {
                    var file = BuildArtifactFileButton(newest.CodexArtifacts[i]);
                    file.MaxWidth = 300;
                    file.Margin = new Thickness(0, 0, 6, 4);
                    files.Children.Add(file);
                }
                if (newest.CodexArtifacts.Length > 2)
                {
                    var more = MakeActionButton("另有 " + (newest.CodexArtifacts.Length - 2) + " 个", "#FFFFFF", "#1D4ED8", "#BFDBFE");
                    more.Click += (_, __) => OpenTimelineReply(projection.WorkId, newest, more);
                    files.Children.Add(more);
                }
                panel.Children.Add(files);
            }
            var timeline = DeferredDetail("文档时间轴" + (projection.Replies.Count == 0 ? "" : " · " + projection.Replies.Count + " 节点"),
                () => BuildCodexDocumentNodes(projection));
            timeline.Expanded += delegate { _openBoardDocumentTimelines.Add(projection.WorkId); };
            timeline.Collapsed += delegate { _openBoardDocumentTimelines.Remove(projection.WorkId); };
            timeline.IsExpanded = _openBoardDocumentTimelines.Contains(projection.WorkId);
            panel.Children.Add(timeline);
            return panel;
        }

        private UIElement BuildCodexDocumentNodes(CodexOutputProjection projection, bool showAll = false)
        {
            var body = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            if (projection == null || (projection.Replies.Count == 0 && projection.State == null &&
                (projection.DotWork == null || projection.DotWork.CodexTarget == null))) return body;
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            if (!showAll && projection.Replies.Count > RecentDocumentNodeCount)
            {
                var all = MakeActionButton("全部文档节点 (" + projection.Replies.Count + ")", "#FFFFFF", "#1D4ED8", "#CBD5E1");
                all.Click += delegate { ShowFollowDetail("文档时间轴", BuildCodexDocumentNodes(projection, true)); };
                DockPanel.SetDock(all, Dock.Right);
                header.Children.Add(all);
            }
            var title = FollowCompact("文档时间轴", 13, "#1D4ED8");
            title.FontWeight = FontWeights.SemiBold;
            header.Children.Add(title);
            body.Children.Add(header);
            if (projection.State != null)
            {
                var status = FollowCompact("最新回复状态：" + projection.State, 11.5, "#475569");
                status.Margin = new Thickness(0, 0, 0, 6);
                AutomationProperties.SetName(status, "Codex 最新回复状态");
                body.Children.Add(status);
            }
            if (projection.DotWork != null && projection.DotWork.CodexObservedAt != null)
                body.Children.Add(FollowCompact("Codex 原对话记录 " + FormatConversationClock(projection.DotWork.CodexObservedAt, false),
                    11.5, "#475569"));
            if (projection.Replies.Count == 0) return body;

            var ordered = projection.Replies.OrderBy(ArtifactDate).ToList();
            int first = showAll ? 0 : Math.Max(0, ordered.Count - RecentDocumentNodeCount);
            int count = ordered.Count - first;
            var rail = new Grid { MinWidth = count * DocumentColumnWidth };
            rail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var scroll = new ScrollViewer { Content = rail, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = true };
            AutomationProperties.SetName(scroll, "横向文档时间轴");
            scroll.PreviewMouseWheel += RouteDocumentTimelineWheel;
            // A horizontal ScrollViewer measures its content at infinity, so use its
            // viewport explicitly to make the five equal columns fill a wide board.
            Action fit = delegate {
                if (Double.IsNaN(scroll.ViewportWidth) || Double.IsInfinity(scroll.ViewportWidth) || scroll.ViewportWidth <= 0) return;
                double next = Math.Max(rail.MinWidth, Math.Floor(scroll.ViewportWidth));
                if (Double.IsNaN(rail.Width) || Math.Abs(next - rail.Width) > 0.5) rail.Width = next;
            };
            scroll.Loaded += delegate { fit(); if (!showAll) scroll.ScrollToRightEnd(); };
            scroll.ScrollChanged += delegate(object sender, ScrollChangedEventArgs e) {
                if (e.ViewportWidthChange != 0) fit();
            };
            body.Children.Add(scroll);
            for (int i = first; i < ordered.Count; i++)
            {
                var reply = ordered[i];
                int number = i + 1;
                string clock = FormatConversationClock(reply.RecordedAt, reply.ObservedOnly);
                int column = i - first;
                rail.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                TextBlock label;
                bool dot = reply.Author == "Dot";
                var marker = BuildDocumentTimelinePoint(number, clock, i > first, i + 1 < ordered.Count, dot, out label);
                Grid.SetColumn(marker, column);
                rail.Children.Add(marker);
                string description = null;
                {
                    var approved = dot ? null : ReadApprovedArtifactLabel(projection, reply);
                    description = ArtifactTitle.Compose(approved ?? ArtifactTitle.LocalRequirement(reply.ArtifactRequirement));
                    var source = dot ? reply.Source : (approved == null ? "本地短标题，未使用 DeepSeek" : "DeepSeek 已确认");
                    AutomationProperties.SetItemStatus(marker, source);
                    marker.ToolTip = new TextBlock { MaxWidth = 420, TextWrapping = TextWrapping.Wrap,
                        Text = source + Environment.NewLine + "完整描述：" +
                            FullDocumentNodeLabel(reply.ArtifactRequirement) };
                    label.Text = dot ? "Dot · " + description : description;
                    AutomationProperties.SetName(marker, "文档时间节点 " + number + "，" + clock + "，" + label.Text);
                }
                marker.Click += (sender, args) => OpenTimelineReply(projection.WorkId, reply, marker);
                var node = BuildInlineArtifactFiles(projection, reply);
                Grid.SetColumn(node, column);
                Grid.SetRow(node, 1);
                rail.Children.Add(node);
            }
            return body;
        }

        private static void RouteDocumentTimelineWheel(object sender, MouseWheelEventArgs args)
        {
            var timeline = (ScrollViewer)sender;
            for (var ancestor = VisualTreeHelper.GetParent(timeline); ancestor != null;
                ancestor = VisualTreeHelper.GetParent(ancestor))
            {
                var page = ancestor as ScrollViewer;
                if (page == null || page.ScrollableHeight <= 0) continue;
                args.Handled = true;
                page.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta) {
                    RoutedEvent = Mouse.MouseWheelEvent, Source = page
                });
                return;
            }
            if (timeline.ScrollableWidth > 0)
            {
                args.Handled = true;
                timeline.ScrollToHorizontalOffset(timeline.HorizontalOffset - args.Delta);
            }
        }

        private void OpenTimelineReply(string workId, ConversationMessage reply, FrameworkElement origin)
        {
            if (reply.Author == "Dot" && reply.Source == "Dot 私聊交付")
            {
                var detail = new StackPanel();
                detail.Children.Add(FollowCompact("来源：Dot 私聊交付 · " + FormatConversationClock(reply.RecordedAt, false), 12, "#146848"));
                detail.Children.Add(new TextBlock { Text = reply.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) });
                foreach (var artifact in reply.CodexArtifacts) detail.Children.Add(BuildArtifactFileButton(artifact));
                ShowFollowDetail("Dot 交付登记", detail);
                return;
            }
            OpenDocumentReply(workId, reply.Id, origin);
        }

        private void OpenDocumentReply(string workId, string replyId, FrameworkElement origin)
        {
            if (primaryComposer.Sending || threadComposer.Sending || threadComposer.Checking) return;
            var work = FindFollowWork(workId);
            if (work == null || String.IsNullOrEmpty(replyId))
            {
                ShowBanner("找不到这条文档对应的工作回复。", true);
                return;
            }
            Dictionary<string, ConversationMessage> originals;
            ConversationMessage exact;
            var threads = _services.Conversation.Threads(workId, out originals, saveReplyFiles: false);
            if (FindDocumentReply(threads, originals, replyId, out exact) == null)
            {
                ShowBanner("找不到这条文档对应的工作回复。", true);
                return;
            }
            var dialog = Window.GetWindow(origin);
            if (dialog != null && dialog != this && dialog.Owner == this) dialog.Close();
            if (_currentView == 0 || _currentView == 1) _followReturnView = _currentView;
            _documentReplyJumpWork = workId;
            _documentReplyJumpId = replyId;
            _followWorkId = workId;
            ActivateWorkDraft(work);
            SwitchView(3);
        }

        private string ReadApprovedArtifactLabel(CodexOutputProjection scope, ConversationMessage reply)
        {
            return ArtifactTitle.Read(_services.DataDirectory, scope.WorkId, reply.Id,
                ArtifactTitle.Limit);
        }

        private UIElement BuildInlineArtifactFiles(CodexOutputProjection projection, ConversationMessage node)
        {
            var row = new StackPanel();
            var summary = new TextBlock { Text = projection.DotCheckedAt == null ? DocumentReplySummary(node.Text) : node.Text, TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.None, Foreground = CreateBrush("#24384F"), FontSize = 12,
                Margin = new Thickness(0, 0, 0, 8) };
            AutomationProperties.SetName(summary, "节点回复摘要");
            row.Children.Add(summary);
            var tilePanel = new StackPanel();
            foreach (var artifact in node.CodexArtifacts)
                tilePanel.Children.Add(BuildArtifactFileButton(artifact));
            row.Children.Add(tilePanel);
            var footer = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            bool dot = node.Author == "Dot";
            if (dot) footer.Children.Add(FollowCompact(node.Source, 11, "#146848"));
            var detail = MakeActionButton(dot && node.Source == "Dot 私聊交付" ? "查看交付登记" : "查看原回复", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            detail.Click += (sender, args) => OpenTimelineReply(projection.WorkId, node, detail);
            footer.Children.Add(detail);
            row.Children.Add(footer);
            var panel = FollowPanel(row);
            panel.VerticalAlignment = VerticalAlignment.Top;
            panel.Margin = new Thickness(3, 6, 3, 0);
            panel.Background = CreateBrush(dot ? "#F0FDF4" : "#F8FAFC");
            AutomationProperties.SetName(panel, dot ? "Dot 交付文档节点" : "Codex 返回文档节点");
            return panel;
        }

        private Button BuildArtifactFileButton(CodexArtifact captured)
        {
            string name = FilePath.GetFileName(captured.Path);
            string displayed = CodexArtifacts.OpenablePath(captured, _services.DataDirectory, _services.RelocatedDocuments);
            bool available = displayed != null;
            var item = MakeActionButton("", "#FFFFFF", "#1D4ED8", "#D2DFF0");
            item.Height = Double.NaN;
            item.Padding = new Thickness(8, 4, 8, 4);
            item.Content = BuildDocumentFileLabel(name, available);
            item.Margin = new Thickness(0, 0, 0, 4);
            item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            item.IsEnabled = available;
            item.ToolTip = available ? displayed : "本机文件暂不可用。";
            ToolTipService.SetShowOnDisabled(item, true);
            AutomationProperties.SetName(item, (available ? "打开返回文件 " : "文件不可用 ") + name);
            item.Click += delegate {
                string path = CodexArtifacts.OpenablePath(captured, _services.DataDirectory, _services.RelocatedDocuments);
                if (path != null) UseWorkLink(new Uri(path).AbsoluteUri, true);
                else
                {
                    item.IsEnabled = false;
                    item.Content = BuildDocumentFileLabel(name, false);
                    item.ToolTip = "本机文件暂不可用。";
                    AutomationProperties.SetName(item, "文件不可用 " + name);
                    ShowBanner("本机文件暂不可用。", true);
                }
            };
            return item;
        }

        private static DateTimeOffset ArtifactDate(ConversationMessage message)
        {
            DateTimeOffset stamp;
            return SharedConversation.TryBeijingTime(message.RecordedAt, out stamp) ? stamp : DateTimeOffset.MinValue;
        }

        private const int RecentDocumentNodeCount = 5;
        private const double DocumentColumnWidth = 140;

        private Button BuildDocumentTimelinePoint(int index, string clock, bool before, bool after, bool dot, out TextBlock title)
        {
            var body = new StackPanel();
            var date = FollowCompact(clock, 11, "#475569");
            date.HorizontalAlignment = HorizontalAlignment.Center;
            body.Children.Add(date);
            var axis = new Grid { Height = 30 };
            axis.ColumnDefinitions.Add(new ColumnDefinition());
            axis.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
            axis.ColumnDefinitions.Add(new ColumnDefinition());
            var lineColor = CreateBrush("#94B1D5");
            for (int i = 0; i < 3; i++)
            {
                if ((i == 0 && !before) || (i == 2 && !after)) continue;
                var line = new Border { Background = lineColor, Height = 2, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(line, i);
                axis.Children.Add(line);
            }
            var point = new Grid { Width = 25, Height = 25 };
            var circle = new Ellipse { Fill = CreateBrush(dot ? "#15803D" : (after ? "#6F8FB4" : "#1D4ED8")), Stroke = Brushes.White,
                StrokeThickness = 1.7, SnapsToDevicePixels = true };
            point.Children.Add(circle);
            string number = index.ToString(CultureInfo.InvariantCulture);
            point.Children.Add(new TextBlock { Text = number, FontSize = number.Length > 2 ? 8 : 10.5,
                Foreground = Brushes.White, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(point, 1);
            axis.Children.Add(point);
            body.Children.Add(axis);
            title = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.None,
                TextAlignment = TextAlignment.Center, Margin = new Thickness(3, 0, 3, 3) };
            body.Children.Add(title);
            var button = MakeActionButton("", "#FFFFFF", "#17263D", "#FFFFFF");
            button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
            button.BorderThickness = new Thickness(0);
            button.Padding = new Thickness(0);
            button.Height = Double.NaN;
            button.Content = body;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.VerticalAlignment = VerticalAlignment.Top;
            return button;
        }
        private static FrameworkElement BuildDocumentFileIcon(string name, bool webLink, out string type, out string color, bool galleryIcon = false)
        {
            var extension = webLink ? ".html" : FilePath.GetExtension(name).ToLowerInvariant();
            string pale, emblem, kind;
            if (galleryIcon)
            {
                if (".svg .ico .heic .avif".Split(' ').Contains(extension)) extension = ".png";
                else if (".zip .rar .7z .tar .gz .bz2 .xz .tgz".Split(' ').Contains(extension)) extension = "gallery-archive";
                else if (".mp4 .mov .mkv .wav .mp3 .m4a .flac .webm".Split(' ').Contains(extension)) extension = "gallery-media";
            }
            var displayExtension = webLink ? ".html" : FilePath.GetExtension(name).ToLowerInvariant();
            switch (extension)
            {
                case ".doc": case ".docx": case ".wps":
                    color = galleryIcon ? "#B93847" : "#245EAA"; pale = galleryIcon ? "#FCEEF0" : "#E8F2FF"; kind = "文字文档";
                    emblem = "M 7,10 H 15 M 7,13 H 15 M 7,16 H 12"; break;
                case ".xls": case ".xlsx": case ".et": case ".csv":
                    color = "#146848"; pale = "#E7F7EC"; kind = "表格";
                    emblem = "M 6.5,10 H 15.5 V 17 H 6.5 Z M 6.5,13.5 H 15.5 M 11,10 V 17"; break;
                case ".pdf":
                    color = "#A73B44"; pale = "#FCEEF0"; kind = "PDF";
                    emblem = "M 6.5,17 C 9.5,16 10.5,9 10.6,9 C 10.6,12 12.6,15.5 15.5,15.2 C 13,13.5 8.8,14.6 6.5,17 Z"; break;
                case ".ppt": case ".pptx": case ".dps":
                    color = "#A34B15"; pale = "#FFF1E7"; kind = "演示文稿";
                    emblem = "M 6.5,10 H 15.5 V 15 H 6.5 Z M 11,15 V 18 M 9,18 H 13"; break;
                case ".html": case ".htm":
                    color = "#22566B"; pale = "#E9F5FB"; kind = "网页";
                    emblem = "M 9.2,11 L 6.5,13.5 L 9.2,16 M 12.8,11 L 15.5,13.5 L 12.8,16 M 11.7,10 L 10.3,17"; break;
                case ".png": case ".jpg": case ".jpeg": case ".gif": case ".bmp": case ".tif": case ".tiff": case ".webp":
                    color = galleryIcon ? "#1C57A1" : "#146848"; pale = galleryIcon ? "#E8F2FF" : "#E7F7EC"; kind = "图片";
                    emblem = "M 6,17 L 9,12 L 11,14 L 13,11 L 16,17 Z"; break;
                case "gallery-archive":
                    color = "#A4612F"; pale = "#FFF0E2"; kind = "压缩包";
                    emblem = "M 11,5 H 12.5 M 11,8 H 12.5 M 11,11 H 12.5 M 11,14 H 12.5 M 10,17 H 13"; break;
                case "gallery-media":
                    color = "#7450A1"; pale = "#F3EEFE"; kind = "媒体";
                    emblem = "M 9,10 L 15,13.5 L 9,17 Z"; break;
                case ".md":
                    color = "#375481"; pale = "#EDF1FE"; kind = "Markdown";
                    emblem = "M 6.7,16.4 V 10.5 L 9.3,13.2 L 11.9,10.5 V 16.4 M 14.6,10.5 V 16.8 M 13.4,15.5 L 14.6,16.8 L 15.8,15.5"; break;
                case ".json": case ".jsonl":
                    color = "#6B43A5"; pale = "#F3EEFE"; kind = "结构化数据";
                    emblem = "M 9.8,10 H 8.5 V 13.1 L 7.1,13.8 L 8.5,14.5 V 17.3 H 9.8 M 12.4,10 H 13.7 V 13.1 L 15.1,13.8 L 13.7,14.5 V 17.3 H 12.4"; break;
                default:
                    color = "#4F5E73"; pale = "#EEF2F7"; kind = "文本";
                    emblem = "M 7,10 H 14.5 M 7,13.2 H 15 M 7,16.4 H 10"; break;
            }

            var icon = new Canvas { Width = 22, Height = 22 };
            var paper = new GlyphPath {
                Data = Geometry.Parse("M 4,2 H 13 L 18,7 V 20 H 4 Z M 13,2 V 7 H 18"),
                Fill = Brushes.White, Stroke = CreateBrush(color), StrokeThickness = 1.1, StrokeLineJoin = PenLineJoin.Round
            };
            icon.Children.Add(paper);
            icon.Children.Add(new GlyphPath { Data = Geometry.Parse(emblem),
                Stroke = CreateBrush(color), StrokeThickness = 1.1, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            AutomationProperties.SetName(icon, kind + "矢量图标");
            type = webLink ? kind : displayExtension.TrimStart('.').ToUpperInvariant();
            if (type.Length == 0) type = kind;
            return new Border { Width = 29, Height = 29, CornerRadius = new CornerRadius(6),
                Padding = new Thickness(3.5), Background = CreateBrush(pale), Child = icon };
        }

        private static UIElement BuildDocumentFileLabel(string name, bool available, FrameworkElement preview = null,
            bool webLink = false, bool fullWidth = false, string unavailable = "文件不可用")
        {
            string type, color;
            var badge = BuildDocumentFileIcon(name, webLink, out type, out color);
            var row = new DockPanel { LastChildFill = true };
            var mark = preview ?? badge;
            mark.Margin = new Thickness(0, 0, 9, 0);
            DockPanel.SetDock(mark, Dock.Left);
            row.Children.Add(mark);
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(new TextBlock { Text = name, MaxWidth = fullWidth ? Double.PositiveInfinity : 325, TextWrapping = TextWrapping.Wrap,
                Foreground = CreateBrush("#142742"), FontSize = 12, FontWeight = FontWeights.SemiBold });
            labels.Children.Add(new TextBlock { Text = type + (available ? "" : " · " + unavailable),
                Foreground = CreateBrush(available ? color : "#8E2536"), FontSize = 10.5 });
            row.Children.Add(labels);
            return row;
        }
    }
}
