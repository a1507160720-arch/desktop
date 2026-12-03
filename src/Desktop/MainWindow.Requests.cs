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

            Border headerCard = new Border
            {
                Background = Brushes.White,
                BorderBrush = CreateBrush("#DCE2EC"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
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

            DockPanel.SetDock(actions, Dock.Right);
            headerDock.Children.Add(actions);

            StackPanel titleStack = new StackPanel();
            titleStack.Children.Add(new TextBlock
            {
                Text = "交接记录",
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
            }
            catch (Exception ex)
            {
                Border errBox = new Border
                {
                    Background = CreateBrush("#FEF2F2"),
                    BorderBrush = CreateBrush("#FECACA"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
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
                foreach (RequestItem request in matching) found.Children.Add(RenderRequestCard(request));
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

        private UIElement RenderRequestCard(RequestItem req)
        {
            Border card = new Border
            {
                Background = Brushes.White,
                BorderBrush = CreateBrush("#DCE2EC"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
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
            if (_dispatch != null && DispatchQueue.States.Contains(req.State))
            {
                var receipt = MakeActionButton("登记回执", "#F8FAFC", "#334155", "#CBD5E1");
                receipt.Height = 27;
                receipt.Margin = new Thickness(8, 0, 0, 0);
                receipt.Click += delegate { RecordRequestReceipt(captured); };
                DockPanel.SetDock(receipt, Dock.Right);
                topRow.Children.Add(receipt);
            }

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

            string targetText = string.IsNullOrWhiteSpace(req.Target) ? "" : "工作对象：" + req.Target.Trim() + "  |  ";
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
            body.Children.Add(new TextBlock
            {
                Text = targetText + "北京时间 · " + timeLine,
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
            body.Children.Add(reqBodyBox);
            if (req.Attachments != null && req.Attachments.Count > 0)
            {
                var files = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
                var locate = MakeActionButton("查看附件文件夹", "#F8FAFC", "#334155", "#CBD5E1");
                locate.Margin = new Thickness(8, 0, 0, 0);
                locate.Click += delegate
                {
                    try
                    {
                        OpenAttachmentFolder(req);
                    }
                    catch (Exception ex) { ShowBanner("打开附件文件夹失败：" + ex.Message, true); }
                };
                DockPanel.SetDock(locate, Dock.Right);
                files.Children.Add(locate);
                files.Children.Add(new TextBlock { Text = "附件（" + req.Attachments.Count + "）：" +
                    String.Join("、", req.Attachments.Select(file => file.Name)),
                    TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = CreateBrush("#334155") });
                body.Children.Add(files);
            }

            string receiptVal = string.IsNullOrWhiteSpace(req.Receipt) ? "暂无回执" : req.Receipt.Trim();
            body.Children.Add(new TextBlock
            {
                Text = "回执：" + receiptVal,
                FontSize = 12,
                Foreground = CreateBrush("#0F766E"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });

            string idLine = string.Format("请求 ID：{0}{1}",
                string.IsNullOrWhiteSpace(req.Id) ? "-" : req.Id.Trim(),
                string.IsNullOrWhiteSpace(req.WorkId) ? "" : ("   |   关联工作 ID：" + req.WorkId.Trim()));
            body.Children.Add(new TextBlock
            {
                Text = idLine,
                FontSize = 11.5,
                Foreground = CreateBrush("#94A3B8"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });

            return card;
        }

        private void RecordRequestReceipt(RequestItem request)
        {
            var content = new StackPanel { Margin = new Thickness(16) };
            var window = new Window { Owner = this, Title = "登记本地回执", Width = 460,
                SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize, Content = content };
            content.Children.Add(new TextBlock { Text = request.Title, TextWrapping = TextWrapping.Wrap });
            var state = new ComboBox { ItemsSource = DispatchQueue.AvailableStates(request.State), SelectedIndex = 0,
                Margin = new Thickness(0, 8, 0, 8) };
            AutomationProperties.SetName(state, "交接状态");
            content.Children.Add(state);
            var note = new TextBox { Text = request.Receipt ?? "", MaxLength = 420, AcceptsReturn = true,
                MinHeight = 80, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            AutomationProperties.SetName(note, "回执或状态变更原因");
            content.Children.Add(note);
            var error = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap };
            content.Children.Add(error);
            var save = MakeActionButton("保存回执", "#2563EB", "#FFFFFF", "#2563EB");
            save.HorizontalAlignment = HorizontalAlignment.Right;
            save.Margin = new Thickness(0, 10, 0, 0);
            save.IsDefault = true;
            save.Click += delegate
            {
                try
                {
                    _dispatch.Update(request.Id, (string)state.SelectedItem, note.Text, request.UpdatedAt);
                    window.DialogResult = true;
                }
                catch (InvalidDataException failure) { error.Text = failure.Message; }
                catch (IOException failure) { error.Text = failure.Message; }
                catch (UnauthorizedAccessException failure) { error.Text = failure.Message; }
            };
            content.Children.Add(save);
            if (window.ShowDialog() == true) RefreshView();
        }

        private void OpenAttachmentFolder(RequestItem request)
        {
            string path = _dispatch.AttachmentFolder(request);
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException("本机附件文件夹已不存在。");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }

        private Border CreateRequestStateBadge(string state)
        {
            string normalized = string.IsNullOrWhiteSpace(state) ? "未记录" : state.Trim();
            string labelText = "状态：" + normalized;

            string bgHex;
            string borderHex;
            string fgHex;

            switch (normalized)
            {
                case "待转交":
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
