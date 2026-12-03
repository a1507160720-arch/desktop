using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private string _followWorkId;
        private int _followReturnView;
        private string _selectedFeedbackAgent;
        private string _feedbackWorkId;

        private WorkEvent FindFollowWork(string id)
        {
            return _services.Read(_services.Today).Work.SingleOrDefault(item => item.WorkId == id);
        }

        private static TextBlock FollowText(string text, string color = "#334155")
        {
            return new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
                Foreground = CreateBrush(color), Margin = new Thickness(0, 3, 0, 3) };
        }

        private static TextBlock FollowHeading(string text)
        {
            var heading = FollowText(text, "#0F172A");
            heading.FontWeight = FontWeights.SemiBold;
            heading.FontSize = 15;
            return heading;
        }

        private static TextBlock FollowCompact(string text, double size, string color = "#334155")
        {
            return new TextBlock { Text = string.Join(" ", text.Split(new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries)), FontSize = size, Foreground = CreateBrush(color),
                TextTrimming = TextTrimming.CharacterEllipsis };
        }

        private void ShowFollowDetail(string title, UIElement details)
        {
            var dialog = new Window { Owner = this, Title = title, Width = 665, Height = 520,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily, FontSize = FontSize,
                Background = CreateBrush("#F8FAFC") };
            var layout = new DockPanel { Margin = new Thickness(17) };
            var close = MakeActionButton("关闭", "#FFFFFF", "#334155", "#CBD5E1");
            close.IsCancel = true;
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.Click += delegate { dialog.Close(); };
            DockPanel.SetDock(close, Dock.Bottom);
            layout.Children.Add(close);
            layout.Children.Add(new ScrollViewer { Content = details, Margin = new Thickness(0, 0, 0, 10),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            dialog.Content = layout;
            dialog.ShowDialog();
        }

        private void OpenWorkEventDetails(WorkEvent item, string previousStatus)
        {
            var body = new StackPanel();
            body.Children.Add(FollowHeading(item.VersionLabel == null ? ProcessNoteHeading(item.Note) : "版本 " + item.VersionLabel));
            string stage = previousStatus != null && previousStatus != item.Status
                ? previousStatus + " → " + item.Status : item.Status;
            body.Children.Add(WorkStatusBadge(item.Status, stage));
            if (item.Outcome != null) body.Children.Add(WorkOutcomeBadge(item.Outcome));
            string raw;
            body.Children.Add(FollowText(FormatRequestTimestamp(item.RecordedAt, out raw) + " 北京时间 · " + item.Source));
            body.Children.Add(FollowText(item.Note));
            string evidence = item.EvidenceLink ?? item.Link;
            if (evidence != null)
            {
                var links = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                var open = MakeActionButton("打开资料", "#EFF6FF", "#1D4ED8", "#BFDBFE");
                open.Click += delegate { UseWorkLink(evidence, true); };
                open.Margin = new Thickness(0, 0, 6, 0);
                var copy = MakeActionButton("复制链接", "#FFFFFF", "#334155", "#CBD5E1");
                copy.Click += delegate { UseWorkLink(evidence, false); };
                links.Children.Add(open);
                links.Children.Add(copy);
                body.Children.Add(links);
            }
            if (item.Milestones != null && item.Milestones.Count != 0)
                body.Children.Add(new Expander { Header = "里程碑资料", Margin = new Thickness(0, 8, 0, 0),
                    Content = BuildMilestoneTimeline(MilestoneDetail.FromWork(item),
                        link => UseWorkLink(link, true), link => UseWorkLink(link, false)) });
            ShowFollowDetail("工作记录", body);
        }

        private UIElement BuildWorkFollowup(string id)
        {
            var summary = _services.Read(_services.Today);
            var current = summary.Work.SingleOrDefault(item => item.WorkId == id);
            if (current == null) return MakeEmptyTip("找不到关联工作。");
            var replies = _dispatch.ReadFeedback(id);
            var requests = _dispatch.Read().Where(req => req.WorkId == id).ToList();
            var root = new StackPanel { Margin = new Thickness(18, 12, 18, 16) };
            var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            var back = MakeActionButton("← 返回工作列表", "#FFFFFF", "#334155", "#CBD5E1");
            back.Margin = new Thickness(0, 0, 8, 3);
            back.Click += delegate { _followWorkId = null; SwitchView(_followReturnView); };
            var refresh = MakeActionButton("刷新本地记录", "#FFFFFF", "#334155", "#CBD5E1");
            refresh.Click += delegate { RefreshView(); };
            actions.Children.Add(back);
            actions.Children.Add(refresh);
            root.Children.Add(actions);

            var overview = new DockPanel { LastChildFill = true };
            var dial = BuildWorkStageGauge(current.Status);
            DockPanel.SetDock(dial, Dock.Right);
            overview.Children.Add(dial);
            var facts = new StackPanel();
            facts.Children.Add(FollowHeading(current.Title));
            facts.Children.Add(FollowCompact("下一步  " + (current.Next ?? "未登记"), 13));
            if (current.Blocker != null) facts.Children.Add(FollowCompact("阻塞  " + current.Blocker, 12, "#9F1239"));
            overview.Children.Add(facts);
            root.Children.Add(FollowPanel(overview));

            var columns = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            var activity = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            var activityHeader = new DockPanel();
            var record = MakeActionButton("更新阶段与结果", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            record.Click += delegate { RecordWorkProcess(current); };
            var edit = MakeActionButton("工作信息", "#FFFFFF", "#334155", "#CBD5E1");
            edit.Margin = new Thickness(5, 0, 0, 0);
            edit.Click += delegate { EditWork(current); };
            var workActions = new WrapPanel();
            workActions.Children.Add(record);
            workActions.Children.Add(edit);
            DockPanel.SetDock(workActions, Dock.Right);
            activityHeader.Children.Add(workActions);
            activityHeader.Children.Add(FollowHeading("工作动态"));
            activity.Children.Add(activityHeader);
            activity.Children.Add(BuildActivityMap(HistoryFor(current, summary.History)));
            if (current.Link != null)
            {
                var source = MakeActionButton("打开关联资料", "#FFFFFF", "#334155", "#CBD5E1");
                source.HorizontalAlignment = HorizontalAlignment.Left;
                source.Click += delegate { UseWorkLink(current.Link, true); };
                activity.Children.Add(source);
            }
            var activityPanel = FollowPanel(activity);
            activityPanel.Margin = new Thickness(0, 0, 10, 7);
            activity.Margin = new Thickness(0);
            columns.Children.Add(activityPanel);

            var agents = BuildFeedbackPicker(current, replies, requests);
            Grid.SetColumn(agents, 1);
            columns.Children.Add(agents);
            root.Children.Add(columns);
            return new ScrollViewer { Content = root, Tag = id, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        private UIElement BuildActivityMap(IList<WorkEvent> history)
        {
            return BuildProgressRail(history, false);
        }

        private UIElement BuildProgressRail(IList<WorkEvent> history, bool compact)
        {
            double slot = compact ? 77 : 83;
            var axis = new Grid { Margin = new Thickness(0, 3, 0, 2), HorizontalAlignment = HorizontalAlignment.Left };
            axis.Children.Add(new Border { Background = CreateBrush("#CBD5E1"), Height = 2,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(slot / 2, 15, slot / 2, 0) });
            var nodes = new StackPanel { Orientation = Orientation.Horizontal };
            int first = compact ? Math.Max(0, history.Count - 6) : 0;
            for (int i = first; i < history.Count; i++)
            {
                WorkEvent item = history[i];
                bool latest = i == history.Count - 1;
                var accent = GetStatusBrush(item.Status);
                var content = new StackPanel();
                var point = new Grid { Height = 30 };
                point.Children.Add(new Ellipse { Width = latest ? 20 : 15, Height = latest ? 20 : 15,
                    Fill = accent, Stroke = Brushes.White, StrokeThickness = 2 });
                content.Children.Add(point);
                string title = item.VersionLabel ?? ProcessNoteHeading(item.Note);
                string shownTitle = title.StartsWith("登记", StringComparison.Ordinal) && title.Length > 2
                    ? title.Substring(2) : title;
                string previousStatus = i > 0 ? history[i - 1].Status : null;
                bool transition = item.Status != previousStatus;
                if (compact && transition) shownTitle = item.Status;
                else if (compact && item.Outcome != null) shownTitle = item.Outcome;
                var heading = new TextBlock { Text = shownTitle, Width = slot - 8, Height = compact ? 17 : 30,
                    TextAlignment = TextAlignment.Center, TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap,
                    FontSize = 11.5, FontWeight = latest ? FontWeights.SemiBold : FontWeights.Normal,
                    TextTrimming = TextTrimming.CharacterEllipsis, Foreground = CreateBrush("#0F172A") };
                content.Children.Add(heading);
                string raw;
                string formatted = FormatRequestTimestamp(item.RecordedAt, out raw);
                string date = formatted.Length >= 16 ? formatted.Substring(5, 11) : formatted;
                if (!compact)
                {
                    var time = FollowCompact(date, 10.5, "#64748B");
                    time.TextAlignment = TextAlignment.Center;
                    content.Children.Add(time);
                }
                var node = MakeActionButton("", "#FFFFFF", "#0F172A", "#FFFFFF");
                node.Background = Brushes.Transparent;
                node.BorderBrush = Brushes.Transparent;
                node.Width = slot;
                node.Height = compact ? 50 : 82;
                node.Padding = new Thickness(0);
                node.VerticalContentAlignment = VerticalAlignment.Top;
                node.Content = content;
                AutomationProperties.SetName(node, title + "，" + item.Status + "，" + formatted);
                node.ToolTip = formatted + " · " + title;
                if (latest) AutomationProperties.SetItemStatus(node, "最新记录");
                node.Click += delegate { OpenWorkEventDetails(item, previousStatus); };
                nodes.Children.Add(node);
            }
            axis.Children.Add(nodes);
            var scroll = new ScrollViewer { Content = axis, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(scroll, "工作时间轴");
            scroll.Loaded += delegate { scroll.ScrollToRightEnd(); };
            return scroll;
        }

        private static Border FollowPanel(UIElement content)
        {
            return new Border { Background = Brushes.White, BorderBrush = CreateBrush("#DCE2EC"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 7), Child = content };
        }

        private UIElement BuildFeedbackPicker(WorkEvent work, List<WorkEvent> replies, List<RequestItem> requests)
        {
            if (_feedbackWorkId != work.WorkId)
            {
                _feedbackWorkId = work.WorkId;
                _selectedFeedbackAgent = replies.Count > 0 ? replies[0].Project :
                    requests.Count > 0 ? requests[0].Destination : DispatchQueue.ManualDestination;
            }
            var root = new StackPanel();
            root.Children.Add(FollowHeading("最新反馈"));
            var tiles = new UniformGrid { Columns = 4, Margin = new Thickness(0, 5, 0, 8) };
            var options = new Dictionary<string, Button>();
            var detail = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            Action select = delegate
            {
                foreach (var option in options)
                {
                    bool active = option.Key == _selectedFeedbackAgent;
                    option.Value.Background = CreateBrush(active ? "#EFF6FF" : "#FFFFFF");
                    option.Value.BorderBrush = CreateBrush(active ? "#2563EB" : "#DCE2EC");
                    AutomationProperties.SetItemStatus(option.Value, active ? "已选中" : "");
                }
                detail.Content = BuildFeedbackPreview(work, _selectedFeedbackAgent,
                    replies.Where(item => item.Project == _selectedFeedbackAgent).ToList(),
                    requests.Where(item => item.Destination == _selectedFeedbackAgent).ToList());
            };

            foreach (string name in DispatchQueue.Destinations)
            {
                bool hasReply = replies.Any(item => item.Project == name);
                var outgoing = requests.FirstOrDefault(item => item.Destination == name);
                string status = hasReply ? "有反馈" : outgoing == null ? "暂无" : outgoing.State;
                string color = hasReply ? "#047857" : outgoing == null ? "#64748B" : "#B45309";

                var visual = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                var icon = BuildRecipientIcon(name);
                var iconBox = new Viewbox { Width = 26, Height = 26, Child = icon,
                    Margin = new Thickness(0, 1, 0, 3) };
                visual.Children.Add(iconBox);
                var title = FollowCompact(name, 12, "#0F172A");
                title.FontWeight = FontWeights.SemiBold;
                title.TextAlignment = TextAlignment.Center;
                visual.Children.Add(title);
                var marker = new StackPanel { Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) };
                marker.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = CreateBrush(color),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
                marker.Children.Add(FollowCompact(status, 11, color));
                visual.Children.Add(marker);

                var button = MakeActionButton("", "#FFFFFF", "#0F172A", "#DCE2EC");
                button.Content = visual;
                button.Height = 80;
                button.Padding = new Thickness(2, 2, 2, 2);
                button.Margin = new Thickness(0, 0, name == DispatchQueue.Destinations.Last() ? 0 : 5, 0);
                AutomationProperties.SetName(button, name + "，" + status);
                button.Click += delegate { _selectedFeedbackAgent = name; select(); };
                options.Add(name, button);
                tiles.Children.Add(button);
            }
            root.Children.Add(tiles);
            select();
            root.Children.Add(detail);
            return root;
        }

        private UIElement BuildFeedbackPreview(WorkEvent work, string destination, List<WorkEvent> replies,
            List<RequestItem> requests)
        {
            var body = new StackPanel();
            var latest = replies.FirstOrDefault();
            var recent = requests.FirstOrDefault();
            var actions = new DockPanel { Margin = new Thickness(0, 2, 0, 1) };
            var buttons = new WrapPanel();
            var add = MakeActionButton("记反馈", "#FFFFFF", "#334155", "#CBD5E1");
            add.Margin = new Thickness(0, 0, 5, 3);
            add.Click += delegate { RecordAgentFeedback(work, destination, requests); };
            var follow = MakeActionButton("跟进", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            follow.Margin = new Thickness(0, 0, 5, 3);
            follow.Click += delegate
            {
                if (_handoffSending) return;
                OpenHandoffComposer(work);
                if (_handoffWork != null && _handoffWork.WorkId == work.WorkId)
                {
                    _recipientPills[destination].IsChecked = true;
                    _handoffBody.Focus();
                }
            };
            buttons.Children.Add(add);
            buttons.Children.Add(follow);
            if (latest != null || recent != null)
            {
                var history = MakeActionButton("查看记录", "#FFFFFF", "#334155", "#CBD5E1");
                history.Margin = new Thickness(0, 0, 0, 3);
                history.Click += delegate { OpenAgentHistory(destination, replies, requests); };
                buttons.Children.Add(history);
            }
            DockPanel.SetDock(buttons, Dock.Right);
            actions.Children.Add(buttons);
            actions.Children.Add(FollowHeading(destination));
            body.Children.Add(actions);
            if (latest != null)
            {
                string raw;
                body.Children.Add(FollowCompact(FormatRequestTimestamp(latest.RecordedAt, out raw), 11, "#64748B"));
                var sentence = FollowCompact(latest.Note, 13, "#0F172A");
                sentence.Margin = new Thickness(0, 5, 0, 5);
                body.Children.Add(sentence);
            }
            else body.Children.Add(FollowCompact("暂无反馈", 12, "#64748B"));
            if (recent != null)
            {
                var status = FollowCompact("本机交接 · " + recent.State + " · " + recent.Title, 11, "#475569");
                status.Margin = new Thickness(0, 3, 0, 2);
                body.Children.Add(status);
                if (recent.Receipt != null)
                    body.Children.Add(FollowCompact("回执 · " + recent.Receipt, 11, "#475569"));
            }
            return FollowPanel(body);
        }

        private void OpenAgentHistory(string destination, List<WorkEvent> replies, List<RequestItem> requests)
        {
            var list = new StackPanel();
            if (replies.Count > 0) list.Children.Add(FollowHeading("反馈"));
            foreach (var item in replies) list.Children.Add(FollowPanel(FeedbackEntry(item)));
            if (requests.Count > 0) list.Children.Add(FollowHeading("本机交接"));
            foreach (var request in requests)
            {
                var sent = new Expander { Header = FollowCompact(request.State + " · " + request.Title, 13),
                    Margin = new Thickness(0, 3, 0, 4) };
                var detail = new StackPanel();
                detail.Children.Add(FollowText("请求 " + request.Id));
                detail.Children.Add(FollowText(request.Body));
                if (request.Receipt != null) detail.Children.Add(FollowText("交接回执  " + request.Receipt));
                var copy = MakeActionButton("复制当时的要求", "#FFFFFF", "#334155", "#CBD5E1");
                copy.HorizontalAlignment = HorizontalAlignment.Left;
                copy.Click += delegate { CopyRequestToClipboard(request); };
                detail.Children.Add(copy);
                sent.Content = detail;
                list.Children.Add(sent);
            }
            ShowFollowDetail(destination + " · 反馈与交接", list);
        }

        private UIElement FeedbackEntry(WorkEvent item)
        {
            var panel = new StackPanel();
            string unused;
            panel.Children.Add(FollowText(FormatRequestTimestamp(item.RecordedAt, out unused) + " 北京时间 · " + item.Source, "#475569"));
            panel.Children.Add(FollowText(item.Note));
            if (item.Next != null) panel.Children.Add(FollowText("关联请求  " + item.Next, "#64748B"));
            if (item.Link != null)
            {
                var open = MakeActionButton("打开反馈来源", "#FFFFFF", "#334155", "#CBD5E1");
                open.HorizontalAlignment = HorizontalAlignment.Left;
                open.Click += delegate { UseWorkLink(item.Link, true); };
                panel.Children.Add(open);
            }
            return panel;
        }

        private static string ShortFeedback(string text)
        {
            if (text.Length <= 280) return text;
            return text.Substring(0, Char.IsHighSurrogate(text[279]) ? 279 : 280) + "…";
        }

        private string GetFollowContext()
        {
            var item = FindFollowWork(_followWorkId);
            if (item == null) throw new InvalidOperationException("找不到关联工作。");
            var last = _dispatch.ReadFeedback(item.WorkId).FirstOrDefault(reply => reply.Project == _handoffRecipient);
            var history = _services.Read(_services.Today).History[item.WorkId];
            string context = item.Title + " · " + item.Status +
                (item.Next == null ? "" : "\n下一步：" + item.Next) +
                (item.Blocker == null ? "" : "\n阻塞：" + item.Blocker) +
                (history.Count == 0 ? "" : "\n最新工作记录：" + ShortFeedback(history.Last().Note));
            if (last != null) context += "\n" + last.Project + " 最新反馈（" + last.Source + "）：" + ShortFeedback(last.Note);
            return context;
        }

        private void ShowFollowContext(string context)
        {
            _followContextPreview.Text = context;
        }

        private void SyncFollowContextPreview()
        {
            if (_includeFollowContext == null) return;
            bool linked = _currentView == 3 && _followWorkId != null && _handoffWork != null &&
                _handoffWork.WorkId == _followWorkId;
            _includeFollowContext.Visibility = linked ? Visibility.Visible : Visibility.Collapsed;
            bool show = linked && _includeFollowContext.IsChecked == true;
            _followContextPreview.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            _followContextDetails.Visibility = _followContextPreview.Visibility;
            if (!show) _followContextDetails.IsExpanded = false;
            if (!show) return;
            try { ShowFollowContext(GetFollowContext()); }
            catch (Exception ex) { ShowFollowContext("摘要暂不可用：" + ex.Message); }
        }

        private void RecordAgentFeedback(WorkEvent work, string destination, List<RequestItem> requests)
        {
            var dialog = new Window { Owner = this, Title = "登记 " + destination + " 反馈", Width = 560, Height = 485,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily, FontSize = FontSize };
            var root = new DockPanel { Margin = new Thickness(15) };
            dialog.Content = root;
            var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = MakeActionButton("取消", "#FFFFFF", "#334155", "#CBD5E1");
            cancel.IsCancel = true;
            var save = MakeActionButton("保存反馈", "#2563EB", "#FFFFFF", "#2563EB");
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);
            var form = new StackPanel();
            root.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            var message = MilestoneInput(form, "反馈正文", 4000, true);
            var source = MilestoneInput(form, "反馈来源", 320);
            var link = MilestoneInput(form, "来源链接（可留空）", 1000);
            form.Children.Add(FollowText("关联请求（可留空）"));
            var requestBox = new ComboBox { Height = 28, DisplayMemberPath = "Title" };
            requestBox.Items.Add(new RequestItem { Title = "不关联具体请求" });
            foreach (var request in requests) requestBox.Items.Add(request);
            requestBox.SelectedIndex = 0;
            form.Children.Add(requestBox);
            var error = FollowText("", "#B91C1C");
            form.Children.Add(error);
            save.Click += delegate
            {
                try
                {
                    _dispatch.AddFeedback(work.WorkId, destination, message.Text, source.Text,
                        BlankToNull(link.Text), ((RequestItem)requestBox.SelectedItem).Id);
                    dialog.DialogResult = true;
                    RefreshView();
                }
                catch (Exception ex) { error.Text = ex.Message; }
            };
            dialog.ShowDialog();
        }
    }
}
