using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {
        private string requestDestination;
        private string requestState;
        private AlertColor _requestAlert;

        private bool _showHandoffHistory;
        private string _pendingWork, _pendingStatus, _pendingRecipient;
        private ScrollViewer _handoffListScroll;
        private Panel _handoffListRows;
        private int _handoffRowsVisible;
        private bool _handoffListIsHistory;

        private sealed class PendingHandoff
        {
            internal RequestItem Request;
            internal CoordinationTicket Ticket;
            internal string WorkId, WorkTitle, State, UpdatedAt;
            internal AlertColor Alert;
        }

        private UIElement BuildRequestsView(bool preserveScroll)
        {
            bool restore = preserveScroll && _handoffListScroll != null && _handoffListIsHistory == _showHandoffHistory;
            double previousOffset = restore ? _handoffListScroll.VerticalOffset : 0;
            int previousRows = restore ? _handoffRowsVisible : 24;
            var page = new DockPanel { Margin = new Thickness(18, 14, 18, 18) };
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var list = new StackPanel { Margin = new Thickness(0, 0, 8, 4) };
            scroll.Content = list;
            _handoffListScroll = scroll;
            _handoffListRows = list;
            _handoffListIsHistory = _showHandoffHistory;
            _handoffRowsVisible = 0;
            if (previousOffset > 0)
                scroll.Loaded += delegate { scroll.ScrollToVerticalOffset(previousOffset); };
            var header = new DockPanel();
            var toggle = MakeActionButton(_showHandoffHistory ? "返回待处理" : "交接记录", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            toggle.Click += delegate {
                _showHandoffHistory = !_showHandoffHistory;
                if (_showHandoffHistory) _requestAlert = AlertColor.None;
                RefreshView();
            };
            DockPanel.SetDock(toggle, Dock.Right);
            header.Children.Add(toggle);
            var heading = FollowHeading(_showHandoffHistory ? "交接记录" : "待处理事项");
            heading.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(heading);

            var controls = new StackPanel();
            controls.Children.Add(header);
            DockPanel.SetDock(controls, Dock.Top);
            page.Children.Add(controls);
            page.Children.Add(scroll);

            var requests = _dispatch.Read();
            var tickets = _services.Coordination.Read();
            var titles = _services.Read(_services.Today).Work.ToDictionary(work => work.WorkId, work => work.Title, StringComparer.Ordinal);
            if (_showHandoffHistory)
            {
                var count = new TextBlock();
                Action renderHistory = delegate {
                    list.Children.Clear();
                    var history = DispatchQueue.Filter(requests, requestDestination, requestState)
                        .Select(request => new KeyValuePair<string, Func<UIElement>>(request.UpdatedAt, () => {
                            string title;
                            titles.TryGetValue(request.WorkId ?? "", out title);
                            return RenderRequestCard(request, title);
                        }))
                        .Concat(tickets.Where(ticket => requestState == null &&
                            (requestDestination == null || requestDestination == "Codex"))
                            .Select(ticket => new KeyValuePair<string, Func<UIElement>>(ticket.Latest.RecordedAt,
                                () => {
                                    string title;
                                    titles.TryGetValue(ticket.OriginWorkId ?? "", out title);
                                    var items = new StackPanel();
                                    items.Children.Add(HandoffHistoryCaption(title, "Codex", ticket.Latest.RecordedAt));
                                    items.Children.Add(DeferredDetail(ticket.Request.Title, () => BuildHandoffTicketDetail(ticket)));
                                    return FollowPanel(items);
                                })))
                        .OrderByDescending(row => row.Key, StringComparer.Ordinal).ToList();
                    count.Text = history.Count + " 条记录";
                    if (history.Count == 0) list.Children.Add(MakeEmptyTip("没有符合条件的交接记录。"));
                    AppendHandoffRows(list, history.Select(row => row.Value).ToList(), 0, previousRows);
                    previousRows = 24;
                };
                controls.Children.Add(BuildRequestFilters(count, requestDestination, requestState, (destination, state) => {
                    requestDestination = destination;
                    requestState = state;
                    renderHistory();
                }));
                renderHistory();
                return page;
            }

            var since = PendingInbox.Read(_services.DataDirectory);
            var now = DateTimeOffset.Now;
            var minutes = PendingInbox.ExpiryMinutes(_services.DataDirectory);
            var dismissed = PendingInbox.Dismissed(_services.DataDirectory);
            var geminiVerified = new HashSet<string>(_dispatch.VerifiedGeminiFeedback(requests.Where(r => r.State == "待验收")).Keys, StringComparer.Ordinal);
            var pending = requests.Where(request => PendingInbox.Visible(since, now, minutes, dismissed, PendingInbox.RowKey(request, null), request.CreatedAt))
                .Select(request => new PendingHandoff {
                    Request = request, WorkId = request.WorkId, UpdatedAt = request.UpdatedAt,
                    State = PendingInbox.RequestActionState(request, geminiVerified), Alert = SidebarAlerts.Request(request.State)
                }).Concat(tickets.Where(ticket => PendingInbox.Visible(since, now, minutes, dismissed, PendingInbox.RowKey(ticket.Request, ticket), ticket.Events[0].RecordedAt))
                    .Select(ticket => new PendingHandoff {
                    Request = ticket.Request, Ticket = ticket, WorkId = ticket.OriginWorkId,
                    UpdatedAt = ticket.Latest.RecordedAt, State = SidebarAlerts.CoordinationHandoffState(ticket),
                    Alert = SidebarAlerts.Coordination(ticket)
                })).Where(row => row.State != null)
                .OrderBy(row => row.Alert == AlertColor.Red ? 0 : row.State == "待确认" ? 1 : 2)
                .ThenByDescending(row => row.UpdatedAt, StringComparer.Ordinal).ToList();
            foreach (var row in pending)
            {
                string title;
                row.WorkTitle = row.WorkId != null && titles.TryGetValue(row.WorkId, out title) ? title : null;
            }

            var filters = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            var workChoices = pending.GroupBy(row => row.WorkTitle == null ? "" : row.WorkId)
                .OrderBy(group => group.First().WorkTitle ?? "未关联工作", StringComparer.CurrentCulture)
                .Select(group => new FileHistoryChoice { Key = group.Key, Label = group.First().WorkTitle ?? "未关联工作" });
            var workFilter = MakePendingFilter(filters, "工作", 194, "全部工作", workChoices, _pendingWork);
            var stateFilter = MakePendingFilter(filters, "状态", 142, "全部待处理状态",
                new[] { "受阻", "待核对", "未接手", "待确认" }.Select(state => new FileHistoryChoice { Key = state, Label = state }),
                _pendingStatus);
            var recipientFilter = MakePendingFilter(filters, "接手方", 125, "全部接手方",
                DispatchQueue.Destinations.Select(name => new FileHistoryChoice { Key = name, Label = name }), _pendingRecipient);
            var clear = MakeActionButton("清除筛选", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            clear.Margin = new Thickness(0, 0, 0, 6);
            filters.Children.Add(clear);
            bool resetting = false;
            controls.Children.Add(new Border { Child = filters, Background = Brushes.White, BorderBrush = CreateBrush(WorkSurfaceOutline),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(CardRadius),
                Margin = new Thickness(0, 9, 0, 8), Padding = new Thickness(12, 2, 12, 5) });
            var columnLabels = (Grid)BuildPendingColumns(null);
            columnLabels.Margin = new Thickness(13, 0, 19, 5);
            controls.Children.Add(columnLabels);
            scroll.ScrollChanged += delegate {
                double scrollbar = scroll.ComputedVerticalScrollBarVisibility == Visibility.Visible
                    ? SystemParameters.VerticalScrollBarWidth : 0;
                var aligned = new Thickness(13, 0, 19 + scrollbar, 5);
                if (columnLabels.Margin != aligned) columnLabels.Margin = aligned;
            };
            Action render = delegate {
                if (resetting) return;
                _pendingWork = ((FileHistoryChoice)workFilter.SelectedItem).Key;
                _pendingStatus = ((FileHistoryChoice)stateFilter.SelectedItem).Key;
                _pendingRecipient = ((FileHistoryChoice)recipientFilter.SelectedItem).Key;
                var visible = pending.Where(row => (_requestAlert == AlertColor.None || row.Alert == _requestAlert) &&
                    (_pendingWork == null || (row.WorkTitle == null ? "" : row.WorkId) == _pendingWork) &&
                    (_pendingStatus == null || row.State == _pendingStatus) &&
                    (_pendingRecipient == null || row.Request.Destination == _pendingRecipient)).ToList();
                bool filtered = _requestAlert != AlertColor.None || _pendingWork != null || _pendingStatus != null || _pendingRecipient != null;
                clear.IsEnabled = filtered;
                heading.Text = "待处理事项 · " + visible.Count + (filtered ? " / " + pending.Count : "") + " 项";
                list.Children.Clear();
                if (visible.Count == 0) list.Children.Add(MakeEmptyTip(
                    pending.Count == 0 ? "当前没有需要处理的交接事项。" : "没有符合当前筛选的待处理事项。"));
                AppendHandoffRows(list, visible.Select(row => (Func<UIElement>)(() => BuildPendingColumns(row))).ToList(), 0, previousRows);
                previousRows = 24;
            };
            Action update = delegate { if (!resetting) { scroll.ScrollToTop(); render(); } };
            workFilter.SelectionChanged += delegate { update(); };
            stateFilter.SelectionChanged += delegate { update(); };
            recipientFilter.SelectionChanged += delegate { update(); };
            clear.Click += delegate {
                _requestAlert = AlertColor.None;
                resetting = true;
                workFilter.SelectedIndex = stateFilter.SelectedIndex = recipientFilter.SelectedIndex = 0;
                resetting = false;
                update();
            };
            render();
            return page;
        }

        private static ComboBox MakePendingFilter(Panel host, string caption, int width, string all,
            IEnumerable<FileHistoryChoice> choices, string active)
        {
            var options = new[] { new FileHistoryChoice { Label = all } }.Concat(choices).ToList();
            var box = new ComboBox { Width = width, Height = 32, MaxDropDownHeight = 260, ItemsSource = options };
            box.SelectedItem = options.FirstOrDefault(item => item.Key == active) ?? options[0];
            AutomationProperties.SetName(box, "待处理" + caption + "筛选");
            host.Children.Add(FileFilterField(caption, box));
            return box;
        }

        private UIElement BuildPendingColumns(PendingHandoff row)
        {
            var columns = new Grid { Margin = new Thickness(12, row == null ? 0 : 6, 10, row == null ? 5 : 6) };
            columns.ColumnDefinitions.Add(new ColumnDefinition());
            foreach (var width in new[] { 98, 85, 113, 187 })
                columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
            if (row == null)
            {
                var labels = new[] { "关联工作与事项", "接手方", "当前状态", "更新 · 北京时间", "操作" };
                for (int i = 0; i < labels.Length; i++)
                {
                    var label = FollowCompact(labels[i], 12, "#64748B");
                    label.FontWeight = FontWeights.SemiBold;
                    Grid.SetColumn(label, i);
                    columns.Children.Add(label);
                }
                return columns;
            }

            var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            var subject = FollowCompact(row.Request.Title ?? "未命名事项", 13, "#0F172A");
            subject.FontWeight = FontWeights.SemiBold;
            subject.TextWrapping = TextWrapping.Wrap;
            subject.MaxHeight = 34;
            subject.ToolTip = row.Request.Title;
            name.Children.Add(subject);
            var work = FollowCompact(row.WorkTitle ?? "未关联工作", 11.5, "#64748B");
            work.ToolTip = row.WorkTitle;
            name.Children.Add(work);
            columns.Children.Add(name);
            var assignee = (FrameworkElement)ProviderLabel(row.Request.Destination, row.Request.Destination ?? "—");
            assignee.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(assignee, 1);
            columns.Children.Add(assignee);

            string ink = row.Alert == AlertColor.Red ? "#B91C1C" : row.State == "待确认" ? "#92400E" : "#475569";
            string fill = row.Alert == AlertColor.Red ? "#FEF2F2" : row.State == "待确认" ? "#FFFBEB" : "#F1F5F9";
            var badge = new Border { Child = FollowCompact("●  " + row.State, 11.5, ink), Background = CreateBrush(fill),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 4, 8, 4),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(badge, 2);
            columns.Children.Add(badge);
            string tooltip;
            string display = FormatRequestTimestamp(row.UpdatedAt, out tooltip);
            DateTimeOffset clock;
            if (SharedConversation.TryBeijingTime(row.UpdatedAt, out clock))
                display = clock.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var timestamp = FollowCompact(display, 12, "#475569");
            timestamp.VerticalAlignment = VerticalAlignment.Center;
            timestamp.ToolTip = tooltip;
            Grid.SetColumn(timestamp, 3);
            columns.Children.Add(timestamp);
            var open = MakeActionButton(row.WorkTitle == null ? "查看请求" : "查看原消息", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            open.HorizontalAlignment = HorizontalAlignment.Left;
            open.VerticalAlignment = VerticalAlignment.Center;
            open.Click += delegate { OpenPendingHandoff(row); };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            actions.Children.Add(open);
            var dismiss = MakeActionButton("移出待办", "#FFFFFF", "#475569", "#CBD5E1");
            dismiss.Margin = new Thickness(6, 0, 0, 0);
            dismiss.ToolTip = "保留原消息及交接记录，不取消正在进行的投递。";
            dismiss.Click += delegate {
                try {
                    PendingInbox.Dismiss(_services.DataDirectory, PendingInbox.RowKey(row.Request, row.Ticket));
                    RefreshView();
                    ShowBanner("已移出待办，原消息与交接历史保留。", true);
                }
                catch (IOException error) { ShowBanner(error.Message, false); }
                catch (UnauthorizedAccessException error) { ShowBanner(error.Message, false); }
            };
            actions.Children.Add(dismiss);
            Grid.SetColumn(actions, 4);
            columns.Children.Add(actions);
            return new Border { Child = columns, Background = Brushes.White, BorderBrush = CreateBrush(WorkSurfaceOutline),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(CardRadius),
                Margin = new Thickness(0, 0, 0, 6) };
        }

        private void OpenPendingHandoff(PendingHandoff item)
        {
            if (primaryComposer.Sending || threadComposer.Sending || threadComposer.Checking)
            {
                ShowBanner("当前消息正在提交，请稍后再打开原消息。", false);
                return;
            }
            var work = item.WorkTitle == null ? null : FindFollowWork(item.WorkId);
            string messageId = (item.Ticket == null ? item.Request.Id : item.Ticket.Id) + ":request";
            if (work != null && TryOpenWorkMessage(work, messageId)) return;
            var details = new StackPanel();
            details.Children.Add(item.Ticket == null ? BuildRequestDetail(item.Request) : BuildHandoffTicketDetail(item.Ticket));
            if (item.Ticket == null)
            {
                if (item.Request.Destination == WorkBuddyHistory.Provider) details.Children.Add(BuildWorkBuddyDelivery(item.Request));
                else if (item.Request.Target != null && (item.Request.Destination == "Gemini" || item.Request.Destination == "DeepSeek"))
                    details.Children.Add(BuildWebDelivery(item.Request));
                else if (!String.IsNullOrWhiteSpace(item.Request.Receipt))
                    details.Children.Add(FollowText(item.Request.Receipt));
                if (work != null)
                {
                    var open = MakeActionButton("打开所在工作", "#EFF6FF", "#1D4ED8", "#BFDBFE");
                    open.HorizontalAlignment = HorizontalAlignment.Left;
                    open.Click += delegate {
                        Window.GetWindow(open).Close();
                        _followReturnView = 3;
                        OpenHandoffComposer(work);
                    };
                    details.Children.Add(open);
                }
            }
            ShowFollowDetail(item.Request.Title ?? "交接请求", details);
        }

        private bool TryOpenWorkMessage(WorkEvent work, string messageId)
        {
            Dictionary<string, ConversationMessage> originals;
            ConversationMessage exact;
            var threads = _services.Conversation.Threads(work.WorkId, out originals, saveReplyFiles: false, displayUserReports: true);
            if (FindWorkMessageThread(threads, originals, messageId, out exact) == null) return false;
            _workMessageJumpId = messageId;
            _workMessageJumpWork = work.WorkId;
            _followReturnView = _currentView;
            _followWorkId = work.WorkId;
            ActivateWorkDraft(work);
            SwitchView(3);
            return true;
        }

        private void AppendRequestPage(Panel host, IList<Func<UIElement>> cards, int start)
        {
            AppendHandoffRows(host, cards, start, 24);
        }

        private void AppendHandoffRows(Panel host, IList<Func<UIElement>> cards, int start, int count)
        {
            int end = Math.Min(start + Math.Max(24, count), cards.Count);
            if (ReferenceEquals(host, _handoffListRows)) _handoffRowsVisible = end;
            for (int i = start; i < end; i++) host.Children.Add(cards[i]());
            if (end >= cards.Count) return;
            var more = MakeActionButton("显示更多交接（" + end + " / " + cards.Count + "）", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            more.HorizontalAlignment = HorizontalAlignment.Left;
            more.Click += delegate {
                host.Children.Remove(more);
                AppendRequestPage(host, cards, end);
            };
            host.Children.Add(more);
        }

        private UIElement BuildHandoffTicketDetail(CoordinationTicket ticket)
        {
            var body = new StackPanel();
            body.Children.Add(FollowText(ticket.Request.Body));
            body.Children.Add(FollowText(ticket.Latest.Status + (String.IsNullOrWhiteSpace(ticket.Latest.Note) ? "" : " · " + ticket.Latest.Note)));
            if (ticket.AttachmentDirectory != null && ticket.Request.Attachments != null && ticket.Request.Attachments.Count > 0)
                body.Children.Add(BuildSavedAttachments(ticket.AttachmentDirectory, ticket.Request.Attachments));
            var follow = MakeActionButton("打开工作跟进", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            follow.HorizontalAlignment = HorizontalAlignment.Left;
            follow.Click += delegate {
                var work = FindFollowWork(ticket.OriginWorkId);
                if (work == null || primaryComposer.Sending || threadComposer.Sending || threadComposer.Checking) return;
                var dialog = Window.GetWindow(follow);
                if (dialog != null && dialog != this && dialog.Owner == this) dialog.Close();
                _followReturnView = 3;
                OpenHandoffComposer(work);
            };
            body.Children.Add(follow);
            return body;
        }

        private TextBlock HandoffHistoryCaption(string workTitle, string recipient, string updatedAt)
        {
            string timestamp;
            string visibleTime = FormatRequestTimestamp(updatedAt, out timestamp);
            var caption = FollowCompact(String.Join("  ·  ", new[] { workTitle, recipient, visibleTime }
                .Where(value => !String.IsNullOrWhiteSpace(value))), 11.5, "#64748B");
            caption.TextWrapping = TextWrapping.Wrap;
            caption.ToolTip = timestamp;
            caption.Margin = new Thickness(0, 4, 0, 1);
            return caption;
        }

        private UIElement RenderRequestCard(RequestItem req, string workTitle)
        {
            Border card = new Border
            {
                Background = Brushes.White,
                BorderBrush = CreateBrush(WorkSurfaceOutline),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(CardRadius),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 10)
            };

            StackPanel body = new StackPanel();
            card.Child = body;

            DockPanel topRow = new DockPanel();
            Button copyBtn = MakeActionButton("复制请求内容", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            copyBtn.Height = 27;
            copyBtn.FontSize = 12;
            copyBtn.Margin = new Thickness(10, 0, 0, 0);
            AutomationProperties.SetName(copyBtn, "复制请求到剪贴板：" + (req.Title ?? req.Id ?? ""));
            RequestItem captured = req;
            copyBtn.Click += delegate { CopyRequestToClipboard(captured); };
            DockPanel.SetDock(copyBtn, Dock.Right);
            topRow.Children.Add(copyBtn);

            StackPanel badgeGroup = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            badgeGroup.Children.Add(CreateRequestStateBadge(req.State));

            string destText = string.IsNullOrWhiteSpace(req.Destination) ? "-" : req.Destination.Trim();
            Border destBadge = new Border
            {
                Background = CreateBrush("#EEF2FF"),
                BorderBrush = CreateBrush("#C7D2FE"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 8, 0)
            };
            destBadge.Child = new TextBlock
            {
                Text = "接手方：" + destText,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = CreateBrush("#3730A3")
            };
            badgeGroup.Children.Add(destBadge);

            DockPanel.SetDock(badgeGroup, Dock.Left);
            topRow.Children.Add(badgeGroup);

            topRow.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(req.Title) ? "(无标题请求)" : req.Title,
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Foreground = CreateBrush("#0F172A"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            });
            body.Children.Add(topRow);
            body.Children.Add(HandoffHistoryCaption(workTitle, null, req.UpdatedAt ?? req.CreatedAt));

            var detail = DeferredDetail("查看请求", () => {
                var content = new StackPanel();
                if (req.Destination == WorkBuddyHistory.Provider)
                    content.Children.Add(BuildWorkBuddyDelivery(req));
                else if (req.Destination == "Gemini" || (req.Destination == "DeepSeek" && req.Target != null))
                    content.Children.Add(BuildWebDelivery(req));
                content.Children.Add(BuildRequestDetail(req));
                return content;
            });
            detail.Margin = new Thickness(0, 5, 0, 0);
            body.Children.Add(detail);
            return card;
        }

        private UIElement BuildRequestDetail(RequestItem req)
        {
            var detail = new StackPanel();
            string createdTip;
            string createdDisplay = FormatRequestTimestamp(req.CreatedAt, out createdTip);
            string updatedTip;
            string updatedDisplay = FormatRequestTimestamp(req.UpdatedAt, out updatedTip);
            DateTimeOffset sharedTime;
            bool sameTimestamp = string.Equals(createdTip, updatedTip, StringComparison.Ordinal) &&
                DateTimeOffset.TryParseExact(createdTip, "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out sharedTime);
            string timeLine = sameTimestamp
                ? "创建与更新：" + createdDisplay
                : "创建：" + createdDisplay + "  ·  更新：" + updatedDisplay;
            detail.Children.Add(new TextBlock
            {
                Text = "北京时间 · " + timeLine,
                ToolTip = "原始创建时间：" + createdTip + Environment.NewLine + "原始更新时间：" + updatedTip,
                FontSize = 12,
                Foreground = CreateBrush("#64748B"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });

            Border reqBodyBox = new Border
            {
                Background = CreateBrush("#F8FAFC"),
                BorderBrush = CreateBrush("#E2E8F0"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 8, 0, 0)
            };
            reqBodyBox.Child = new TextBlock
            {
                Text = "明确要求：" + (string.IsNullOrWhiteSpace(req.Body) ? "（无详细要求）" : req.Body),
                FontSize = 12.5,
                Foreground = CreateBrush("#1E293B"),
                TextWrapping = TextWrapping.Wrap
            };
            detail.Children.Add(reqBodyBox);
            if (req.Attachments != null && req.Attachments.Count > 0)
            {
                var files = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
                var locate = MakeActionButton("查看附件文件夹", "#F8FAFC", "#334155", "#CBD5E1");
                locate.Margin = new Thickness(8, 0, 0, 0);
                locate.Click += delegate
                {
                    try
                    {
                        string path = _dispatch.AttachmentFolder(req);
                        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("本机附件文件夹已不存在。");
                        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    }
                    catch (Exception ex) { ShowBanner("打开附件文件夹失败：" + ex.Message, true); }
                };
                DockPanel.SetDock(locate, Dock.Right);
                files.Children.Add(locate);
                files.Children.Add(BuildSavedAttachments(_dispatch.AttachmentFolder(req), req.Attachments));
                detail.Children.Add(files);
            }

            return detail;
        }

        private UIElement BuildWorkBuddyDelivery(RequestItem request)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            string detail = WorkBuddyDelivery.NotifiedCodex(request.Receipt) == null ? request.Receipt : WorkBuddyDelivery.ContactingCodex;
            if (!String.IsNullOrWhiteSpace(detail)) panel.Children.Add(FollowText(detail, "#475569"));
            var actions = new WrapPanel();
            panel.Children.Add(actions);
            var open = MakeActionButton("打开 WorkBuddy 原对话", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            open.Click += delegate { UseWorkLink(request.Target, true); };
            actions.Children.Add(open);
            string action = request.State == "待转交" ? "取消排队" : request.State == "待验收" ? "验收完成" :
                WorkBuddyDelivery.NeedsReview(request) ? "结束核对" : null;
            if (action == null) return panel;
            var update = MakeActionButton(action, "#FFFFFF", "#1D4ED8", "#BFDBFE");
            update.Margin = new Thickness(6, 0, 0, 0);
            update.Click += delegate {
                if (action == "结束核对" && MessageBox.Show(this, "请先在原对话核实本轮状态。结束核对后，队列可以投递下一条。", action,
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                try
                {
                    string next = action == "验收完成" ? "完成" : "已取消";
                    string receipt = action == "取消排队" ? "用户取消队列中的请求。" : action == "验收完成" ?
                        request.Receipt : "用户已结束核对。 " + request.Receipt;
                    if (!_dispatch.AdvanceWorkBuddy(request, next, receipt)) ShowBanner("请求状态已更新，请查看最新回执。", true);
                    RefreshView();
                }
                catch (IOException error) { ShowBanner(error.Message, true); }
                catch (InvalidDataException error) { ShowBanner(error.Message, true); }
            };
            actions.Children.Add(update);
            return panel;
        }

        private UIElement BuildWebDelivery(RequestItem request)
        {
            var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            string target = request.Target;
            if (target == null && request.State == "待转交")
            {
                try { target = _services.Coordination.WebUrlFor(request.WorkId, request.Destination); }
                catch (InvalidDataException) { }
                catch (IOException) { }
                catch (ArgumentException) { }
            }
            if (target == null) return actions;
            var open = MakeActionButton("查看 " + request.Destination + " 对话", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            open.Click += delegate { UseWorkLink(target, true); };
            actions.Children.Add(open);
            if (request.State != "待转交") return actions;
            var retry = MakeActionButton("转交待发请求", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            retry.Margin = new Thickness(6, 0, 0, 0);
            retry.Click += async delegate {
                bool include = request.Attachments.Count > 0;
                if (include && MessageBox.Show(this,
                    "向这个 " + request.Destination + " 对话发送原请求和所选附件？\n" + target + "\n" +
                    String.Join("\n", request.Attachments.Select(file => file.Name)),
                    "确认本轮附件", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                retry.IsEnabled = false;
                await QueueWeb(request.Id, request.Destination, include);
            };
            actions.Children.Add(retry);
            return actions;
        }

        private Border CreateRequestStateBadge(string state, string label = null)
        {
            string normalized = string.IsNullOrWhiteSpace(state) ? "未记录" : state.Trim();
            string labelText = label ?? normalized;

            string bgHex;
            string borderHex;
            string fgHex;

            switch (normalized)
            {
                case "待转交":
                case Coordination.Pending:
                case Coordination.Sending:
                case Coordination.Queued:
                    bgHex = "#FEF3C7";
                    borderHex = "#F59E0B";
                    fgHex = "#92400E";
                    break;
                case "已转交":
                    bgHex = "#ECFEFF";
                    borderHex = "#06B6D4";
                    fgHex = "#155E75";
                    break;
                case "处理中":
                    bgHex = "#EFF6FF";
                    borderHex = "#3B82F6";
                    fgHex = "#1E40AF";
                    break;
                case "待验收":
                    bgHex = "#F5F3FF";
                    borderHex = "#8B5CF6";
                    fgHex = "#5B21B6";
                    break;
                case "完成":
                    bgHex = "#F0FDF4";
                    borderHex = "#22C55E";
                    fgHex = "#166534";
                    break;
                case "受阻":
                case Coordination.Unknown:
                    bgHex = "#FEF2F2";
                    borderHex = "#EF4444";
                    fgHex = "#991B1B";
                    break;
                case "已取消":
                    bgHex = "#F1F5F9";
                    borderHex = "#94A3B8";
                    fgHex = "#334155";
                    break;
                default:
                    bgHex = "#F8FAFC";
                    borderHex = "#CBD5E1";
                    fgHex = "#475569";
                    break;
            }

            TextBlock textBlock = new TextBlock
            {
                Text = labelText,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = CreateBrush(fgHex)
            };

            Border badge = new Border
            {
                Background = CreateBrush(bgHex),
                BorderBrush = CreateBrush(borderHex),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 6, 0),
                Child = textBlock
            };
            AutomationProperties.SetName(badge, labelText);

            return badge;
        }

        private static string FormatRequestTimestamp(string rawIso, out string tooltipText)
        {
            tooltipText = string.IsNullOrWhiteSpace(rawIso) ? "未记录" : rawIso.Trim();
            if (string.IsNullOrWhiteSpace(rawIso)) return tooltipText;

            DateTimeOffset parsed;
            if (DateTimeOffset.TryParseExact(tooltipText, "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            {
                return parsed.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }
            return "时间格式异常（悬停查看原值）";
        }

        private void CopyRequestToClipboard(RequestItem req)
        {
            if (req == null) return;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("【本机交接请求】" + (req.Title ?? ""));
            sb.AppendLine("请求 ID：" + (req.Id ?? "-"));
            sb.AppendLine("接手方：" + (req.Destination ?? "-"));
            if (!string.IsNullOrWhiteSpace(req.Target))
            {
                sb.AppendLine("工作对象：" + req.Target.Trim());
            }
            sb.AppendLine("明确要求：");
            sb.Append(req.Body ?? "");
            if (req.Attachments != null && req.Attachments.Count > 0)
                sb.AppendLine().Append("本机附件：").Append(String.Join("、", req.Attachments.Select(file => file.Name)));

            try
            {
                Clipboard.SetText(sb.ToString());
                ShowBanner("已将交接请求复制到剪贴板，请人工转交对应本地执行端。", false);
            }
            catch (Exception ex)
            {
                ShowBanner("写入剪贴板失败：" + ex.Message, true);
            }
        }

    }
}
