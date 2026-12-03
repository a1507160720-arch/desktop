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

        private UIElement BuildRequestsView()
        {
            ScrollViewer scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            StackPanel root = new StackPanel
            {
                Margin = new Thickness(18, 14, 18, 24)
            };
            scroll.Content = root;
            if (primaryComposer.Recipient == "Codex" && _requestAlert == AlertColor.None)
            {
                string workId = primaryComposer.Work == null ? null : primaryComposer.Work.WorkId;
                root.Children.Add(BuildAssistantConversation(workId, _services.Coordination.ReadAssistant(workId)));
            }

            Border headerCard = new Border
            {
                Background = Brushes.White,
                BorderBrush = CreateBrush(WorkSurfaceOutline),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(CardRadius),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 12)
            };

            DockPanel headerDock = new DockPanel();
            StackPanel actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            Button refreshBtn = MakeActionButton("刷新队列", "#F8FAFC", "#334155", "#CBD5E1");
            refreshBtn.Margin = new Thickness(0, 0, 8, 0);
            refreshBtn.Click += delegate { RefreshView(); };
            actions.Children.Add(refreshBtn);
            if (_requestAlert != AlertColor.None)
            {
                var clear = MakeActionButton("返回交接列表", "#FFFFFF", "#1D4ED8", "#BFDBFE");
                clear.Click += delegate { _requestAlert = AlertColor.None; RefreshView(); };
                actions.Children.Add(clear);
            }

            DockPanel.SetDock(actions, Dock.Right);
            headerDock.Children.Add(actions);

            StackPanel titleStack = new StackPanel();
            titleStack.Children.Add(new TextBlock
            {
                Text = _requestAlert == AlertColor.Red ? "受阻与入队待核对" :
                    _requestAlert == AlertColor.Yellow ? "待转交、待接手与待验收" : "交接记录",
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = CreateBrush("#0F172A")
            });
            headerDock.Children.Add(titleStack);
            headerCard.Child = headerDock;
            root.Children.Add(headerCard);

            List<RequestItem> items = null;
            try
            {
                items = _dispatch != null ? _dispatch.Read() : new List<RequestItem>();
                if (_requestAlert != AlertColor.None)
                {
                    AddHandoffAlertCards(root, items, _services.Coordination.Read(), _requestAlert);
                    return scroll;
                }
            }
            catch (Exception ex)
            {
                Border errBox = new Border
                {
                    Background = CreateBrush("#FEF2F2"),
                    BorderBrush = CreateBrush("#FECACA"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(CardRadius),
                    Padding = new Thickness(12, 10, 12, 10)
                };
                errBox.Child = new TextBlock
                {
                    Text = "读取本机交接队列失败：" + ex.Message,
                    Foreground = CreateBrush("#B91C1C"),
                    TextWrapping = TextWrapping.Wrap
                };
                root.Children.Add(errBox);
                return scroll;
            }

            TextBlock countText = new TextBlock();
            StackPanel found = new StackPanel();
            Action render = delegate
            {
                found.Children.Clear();
                List<RequestItem> matching = DispatchQueue.Filter(items, requestDestination, requestState);
                countText.Text = string.Format("显示 {0} / {1} 条", matching.Count, items.Count);
                if (matching.Count == 0)
                {
                    found.Children.Add(MakeEmptyTip(items.Count == 0
                        ? "交接队列暂无请求。可在下方输入要求。"
                        : "没有符合条件的请求。"));
                }
                AppendRequestPage(found, matching.Select(request => (Func<UIElement>)(() => RenderRequestCard(request))).ToList(), 0);
            };
            root.Children.Add(BuildRequestFilters(countText, requestDestination, requestState, (destination, state) =>
            {
                requestDestination = destination;
                requestState = state;
                render();
            }));
            root.Children.Add(found);
            render();

            return scroll;
        }

        private void AddHandoffAlertCards(Panel root, IEnumerable<RequestItem> requests, IEnumerable<CoordinationTicket> coordination,
            AlertColor alert)
        {
            var cards = new List<KeyValuePair<string, Func<UIElement>>>();
            foreach (var request in requests.Where(item => SidebarAlerts.Request(item.State) == alert))
            {
                string assignee = request.State == "待验收" ? "待发起方验收 · 接手方 " + request.Destination : "接手方 " + request.Destination;
                cards.Add(new KeyValuePair<string, Func<UIElement>>(request.UpdatedAt,
                    () => BuildHandoffAlertCard(request.Title, request.State, assignee, request.State == "受阻" ? request.Receipt : null,
                        () => RenderRequestCard(request))));
            }
            foreach (var ticket in coordination.Where(item => SidebarAlerts.Coordination(item.Latest.Status) == alert))
            {
                cards.Add(new KeyValuePair<string, Func<UIElement>>(ticket.Latest.RecordedAt,
                    () => BuildHandoffAlertCard(ticket.Request.Title, ticket.Latest.Status, "接手方 本地 Codex · " + ticket.ThreadTitle,
                        alert == AlertColor.Red ? ticket.Latest.Note : null, () => BuildHandoffTicketDetail(ticket))));
            }
            if (cards.Count == 0) root.Children.Add(MakeEmptyTip("当前没有对应的交接事项。"));
            AppendRequestPage(root, cards.OrderByDescending(item => item.Key, StringComparer.Ordinal)
                .Select(card => card.Value).ToList(), 0);
        }

        private void AppendRequestPage(Panel host, IList<Func<UIElement>> cards, int start)
        {
            const int pageSize = 24;
            int end = Math.Min(start + pageSize, cards.Count);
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
            body.Children.Add(FollowText(ticket.Latest.Note));
            var follow = MakeActionButton("打开工作跟进", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            follow.HorizontalAlignment = HorizontalAlignment.Left;
            follow.Click += delegate {
                _followWorkId = ticket.OriginWorkId;
                _followReturnView = 3;
                RefreshView();
            };
            body.Children.Add(follow);
            return body;
        }

        private UIElement BuildHandoffAlertCard(string title, string status, string assignee, string reason, Func<UIElement> details)
        {
            var header = new StackPanel();
            var line = new DockPanel();
            var statusBadge = CreateRequestStateBadge(status);
            DockPanel.SetDock(statusBadge, Dock.Left);
            line.Children.Add(statusBadge);
            line.Children.Add(FollowHeading(title));
            header.Children.Add(line);
            header.Children.Add(FollowText(assignee, "#475569"));
            if (!String.IsNullOrWhiteSpace(reason)) header.Children.Add(FollowCompact(reason, 12, "#9F1239"));
            return FollowPanel(DeferredDetail(header, details));
        }

        private UIElement RenderRequestCard(RequestItem req)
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

            var detail = DeferredDetail("查看请求", () => BuildRequestDetail(req));
            detail.Margin = new Thickness(0, 5, 0, 0);
            body.Children.Add(detail);
            if (req.Destination == WorkBuddyHistory.Provider)
                body.Children.Add(BuildWorkBuddyDelivery(req));
            else if (req.Destination == "Gemini" || (req.Destination == "DeepSeek" && req.Target != null))
                body.Children.Add(BuildWebDelivery(req));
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
