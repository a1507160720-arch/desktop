using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {
        private bool _sortOldestFirst;
        private ComboBox _workSortCombo;

        private UIElement BuildContent(WorkSummary summary, string project, string search, int view, out ScrollViewer scroll)
        {
            _workSortCombo = null;
            scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            StackPanel root = new StackPanel { Margin = new Thickness(18, 14, 18, 24) };
            scroll.Content = root;

            if (summary == null)
            {
                root.Children.Add(MakeEmptyTip("暂无可用数据。"));
                return scroll;
            }

            List<WorkEvent> workList = FilterEvents(summary.Work, project, search);
            List<WorkEvent> changeList = FilterEvents(summary.Changes, project, search);
            Dictionary<string, CodexOutputProjection> outputs = null;
            var unpinned = workList;

            if (view == 0 || view == 1)
            {
                var counts = workList.GroupBy(item => item.Status).ToDictionary(group => group.Key, group => group.Count());
                var statusPreview = BuildStatusPreview(counts, _statusFilter, status => {
                    _statusFilter = status;
                    _workFilterFromBadge = false;
                    RenderCurrentSummary();
                });
                root.Children.Add(view == 1 ? new Viewbox { Child = statusPreview, MaxWidth = 472,
                    StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left } : statusPreview);
                if (_statusFilter != null)
                {
                    workList.RemoveAll(item => item.Status != _statusFilter);
                    if (_workFilterFromBadge)
                    {
                        var matching = new HashSet<string>(workList.Select(item => item.WorkId));
                        changeList.RemoveAll(item => !matching.Contains(item.WorkId));
                    }
                    else changeList.RemoveAll(item => item.Status != _statusFilter);
                }

                outputs = workList.GroupBy(work => work.WorkId, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => _services.WorkbenchOutputs(group.First(),
                        HistoryFor(group.First(), summary.History)), StringComparer.Ordinal);

                // WorkStore supplies normalized Beijing timestamps in descending order.
                // OrderBy is stable, so tied timestamps retain WorkStore's order.
                if (_sortOldestFirst)
                    workList = workList.OrderBy(item => item.RecordedAt, StringComparer.Ordinal).ToList();

                root.Children.Add(BuildWorkListActionBar(workList, view == 1, project));
                var pinned = _services.Pins.Read().Join(workList, id => id, item => item.WorkId,
                    (id, item) => item, StringComparer.Ordinal).ToList();
                unpinned = workList.Except(pinned).ToList();
                if (pinned.Count > 0)
                    AddEventSection(root, "置顶 (" + pinned.Count + ")", pinned, true, null, summary.History, outputs, pinned: true);
            }
            else if (_historyStatusFilter != null)
            {
                workList.RemoveAll(item => item.Status != _historyStatusFilter);
                var matching = new HashSet<string>(workList.Select(item => item.WorkId));
                changeList.RemoveAll(item => !matching.Contains(item.WorkId));
            }

            if (view == 0)
            {
                if (unpinned.Count > 0 || workList.Count == 0)
                    AddEventSection(root, "当前工作 (" + unpinned.Count + ")", unpinned, true,
                        "当前筛选条件下没有工作记录。", summary.History, outputs);
                if (changeList.Count > 0)
                {
                    var changes = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
                    foreach (var item in changeList)
                        changes.Children.Add(RenderWorkCard(item, false, HistoryFor(item, summary.History)));
                    root.Children.Add(new Expander { Header = "今日变更 (" + changeList.Count + ")", Content = changes });
                }
            }
            else if (view == 1)
            {
                if (workList.Count == 0)
                {
                    root.Children.Add(MakeEmptyTip("当前筛选条件下没有可展示的工作卡片。"));
                }
                else
                {
                    foreach (string status in AllStatuses)
                    {
                        string st = status;
                        var group = unpinned.Where(item => item.Status == st).ToList();
                        if (group.Count == 0) continue;

                        StackPanel groupBody = new StackPanel { Margin = new Thickness(0, 6, 0, 4) };
                        for (int k = 0; k < group.Count; k++)
                            groupBody.Children.Add(RenderWorkCard(group[k], true, HistoryFor(group[k], summary.History),
                                FindOutputFiles(outputs, group[k].WorkId)));

                        Expander exp = new Expander
                        {
                            IsExpanded = true,
                            Header = new TextBlock { Text = st + " (" + group.Count + ")", FontWeight = FontWeights.Bold, Foreground = GetStatusBrush(st) },
                            Content = groupBody
                        };
                        root.Children.Add(new Border { Child = exp, Margin = new Thickness(0, 0, 0, 10),
                            Background = GetStatusBgBrush(st), BorderBrush = CreateBrush(WorkSurfaceOutline),
                            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(PanelRadius),
                            Padding = new Thickness(8, 4, 8, 6) });
                    }
                }
            }
            else
            {
                TextBlock dateHeader = new TextBlock
                {
                    Text = "历史回查日期：" + summary.Date.ToString("yyyy-MM-dd") + "（只读快照）" +
                        (_historyStatusFilter == null ? "" : " · 仅看" + _historyStatusFilter),
                    FontSize = 14,
                    FontWeight = FontWeights.Bold,
                    Foreground = CreateBrush("#1E293B"),
                    Margin = new Thickness(0, 0, 0, 10)
                };
                root.Children.Add(dateHeader);
                AddEventSection(root, "截至该日工作快照 (" + workList.Count + ")", workList, false,
                    _historyStatusFilter == null ? "该日无工作快照记录。" : "该日没有处于「" + _historyStatusFilter + "」的工作。", summary.History);
                AddEventSection(root, "该日实际变更 (" + changeList.Count + ")", changeList, false,
                    "该日无实际变更记录。", summary.History);
            }
            return scroll;
        }

        private async void OpenAddWorkDialog(string project)
        {
            var content = new StackPanel { Margin = new Thickness(20, 16, 20, 18) };
            var dialog = new Window { Owner = this, Title = "添加工作", Width = 432,
                SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content,
                FontFamily = FontFamily, FontSize = FontSize, Background = CreateBrush("#F5F7FA") };

            var name = new TextBox { Height = 34, MaxLength = 160, Padding = new Thickness(9, 0, 9, 0),
                VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(name, "工作名称");
            content.Children.Add(new Label { Content = "工作名称", Target = name,
                Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, 5), Foreground = CreateBrush("#0F172A") });
            content.Children.Add(name);
            content.Children.Add(new TextBlock { Text = "自动创建并绑定 Codex、Gemini、DeepSeek 和 WorkBuddy 对话。",
                Foreground = CreateBrush("#64748B"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 7, 0, 0) });

            var error = new TextBlock { Foreground = CreateBrush("#B91C1C"), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
            content.Children.Add(error);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 15, 0, 0) };
            var cancel = MakeActionButton("取消", "#FFFFFF", "#334155", "#CBD5E1");
            cancel.IsCancel = true;
            cancel.Margin = new Thickness(0, 0, 8, 0);
            var add = MakeActionButton("添加工作", "#2563EB", "#FFFFFF", "#2563EB");
            add.IsDefault = true;
            add.IsEnabled = false;
            actions.Children.Add(cancel);
            actions.Children.Add(add);
            content.Children.Add(actions);

            WorkEvent created = null;
            bool saving = false;
            dialog.Loaded += delegate { name.Focus(); };
            dialog.Closing += (sender, args) => { args.Cancel = saving; };
            name.TextChanged += delegate { add.IsEnabled = !saving && !string.IsNullOrWhiteSpace(name.Text); };
            add.Click += async delegate
            {
                if (saving || string.IsNullOrWhiteSpace(name.Text)) return;
                string title = name.Text.Trim();
                saving = true;
                add.IsEnabled = cancel.IsEnabled = name.IsEnabled = false;
                error.Visibility = Visibility.Collapsed;
                try
                {
                    created = await Task.Run(() => _services.Coordination.CreateNamedWork(title, project));
                }
                catch (Exception ex)
                {
                    error.Text = ex.Message;
                    error.Visibility = Visibility.Visible;
                }
                finally
                {
                    saving = false;
                    add.IsEnabled = cancel.IsEnabled = name.IsEnabled = true;
                }
                if (created != null) dialog.DialogResult = true;
                else name.Focus();
            };

            if (dialog.ShowDialog() != true || created == null) return;
            RefreshView();
            ShowBanner("已添加「" + created.Title + "」，正在准备对话绑定。", false);
            await RequestNewWorkSetup(created.WorkId, false);
        }

        private async Task RequestNewWorkSetup(string workId, bool retry)
        {
            try
            {
                string status = await Task.Run(() => _services.Coordination.RequestWorkSetup(workId, retry));
                RefreshView();
                ShowBanner(status ?? "已绑定 Codex、Gemini、DeepSeek 和 WorkBuddy。",
                    status != null && _services.Coordination.WorkSetupCanRetry(workId));
            }
            catch (Exception error)
            {
                RefreshView();
                ShowBanner("工作已保存。对话准备失败：" + error.Message, true);
            }
        }

        private UIElement BuildWorkListActionBar(List<WorkEvent> workList, bool groupByStatus, string project)
        {
            WrapPanel bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            Button summaryButton = MakeActionButton("查看筛选摘要", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            summaryButton.Margin = new Thickness(0, 0, 16, 0);
            summaryButton.IsEnabled = workList.Count > 0;
            summaryButton.Click += delegate
            {
                IList<WorkEvent> snapshot = groupByStatus
                    ? workList.OrderBy(item => Array.IndexOf(AllStatuses, item.Status)).ToList()
                    : workList;
                Window dialog = CreateWorkSummaryWindow(FormatFilteredWorkSummary(snapshot), snapshot.Count, Clipboard.SetText);
                dialog.Owner = this;
                dialog.ShowDialog();
            };
            bar.Children.Add(summaryButton);

            ComboBox sortCombo = new ComboBox
            {
                Width = 124,
                Height = 30,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "按更新时间排列当前工作及筛选摘要。变更记录和日期历史保持原顺序。"
            };
            sortCombo.Items.Add("最近更新");
            sortCombo.Items.Add("最早更新");
            sortCombo.SelectedIndex = _sortOldestFirst ? 1 : 0;
            AutomationProperties.SetName(sortCombo, "当前工作排序方式");
            _workSortCombo = sortCombo;

            Action applyOrder = delegate
            {
                if (sortCombo != _workSortCombo || sortCombo.SelectedIndex < 0) return;
                bool oldestFirst = sortCombo.SelectedIndex == 1;
                if (oldestFirst == _sortOldestFirst) return;
                bool restoreFocus = sortCombo.IsKeyboardFocusWithin;
                _sortOldestFirst = oldestFirst;
                RenderCurrentSummary();
                if (restoreFocus) Keyboard.Focus(_workSortCombo);
            };
            sortCombo.SelectionChanged += delegate { if (!sortCombo.IsDropDownOpen) applyOrder(); };
            sortCombo.DropDownClosed += delegate { applyOrder(); };

            var label = new Label
            {
                Content = "排序",
                Target = sortCombo,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = CreateBrush("#334155"),
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(0, 0, 6, 0)
            };
            var sortGroup = new StackPanel { Orientation = Orientation.Horizontal };
            sortGroup.Children.Add(label);
            sortGroup.Children.Add(sortCombo);
            bar.Children.Add(sortGroup);
            if (!groupByStatus) return bar;

            var actions = new Grid();
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.VerticalAlignment = VerticalAlignment.Top;
            actions.Children.Add(bar);

            var add = MakeActionButton("＋ 添加工作", "#2563EB", "#FFFFFF", "#2563EB");
            add.Height = 36;
            add.Padding = new Thickness(16, 0, 16, 0);
            add.Margin = new Thickness(12, 12, 10, 6);
            add.VerticalAlignment = VerticalAlignment.Bottom;
            AutomationProperties.SetName(add, "添加工作");
            add.Click += delegate { OpenAddWorkDialog(project); };
            Grid.SetColumn(add, 1);
            actions.Children.Add(add);
            return actions;
        }

        private static string FormatFilteredWorkSummary(IList<WorkEvent> items)
        {
            var text = new StringBuilder();
            for (int i = 0; i < items.Count; i++)
            {
                WorkEvent item = items[i];
                if (i > 0) text.AppendLine().AppendLine();
                text.Append(i + 1).Append(". [").Append(item.Status).Append("] ").AppendLine(item.Title);
                text.Append("   项目：").AppendLine(item.Project);
                text.Append("   下一步：").Append(string.IsNullOrWhiteSpace(item.Next) ? "未记录" : item.Next);
            }
            return text.ToString();
        }

        private Window CreateWorkSummaryWindow(string summary, int count, Action<string> copyText)
        {
            string safeSummary = summary ?? string.Empty;
            int safeCount = count < 0 ? 0 : count;
            bool canCopy = (copyText != null) && !string.IsNullOrWhiteSpace(safeSummary) && (safeCount > 0);

            Window dlg = new Window
            {
                Title = "当前筛选工作摘要预览",
                Width = 560,
                Height = 460,
                MinWidth = 420,
                MinHeight = 320,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.CanResize,
                Background = CreateBrush("#F8FAFC"),
                FontFamily = FontFamily,
                FontSize = 13
            };
            AutomationProperties.SetName(dlg, "当前筛选工作摘要预览窗口");

            DockPanel root = new DockPanel
            {
                Margin = new Thickness(16)
            };
            dlg.Content = root;

            StackPanel headerPanel = new StackPanel
            {
                Margin = new Thickness(0, 0, 0, 10)
            };

            DockPanel titleRow = new DockPanel();
            Border countBadge = new Border
            {
                Background = CreateBrush("#EFF6FF"),
                BorderBrush = CreateBrush("#BFDBFE"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 2, 8, 2),
                VerticalAlignment = VerticalAlignment.Center
            };
            TextBlock countText = new TextBlock
            {
                Text = string.Format("当前筛选：{0} 项工作", safeCount),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = CreateBrush("#1D4ED8")
            };
            countBadge.Child = countText;
            DockPanel.SetDock(countBadge, Dock.Right);
            titleRow.Children.Add(countBadge);

            TextBlock titleText = new TextBlock
            {
                Text = "筛选工作摘要",
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = CreateBrush("#0F172A"),
                VerticalAlignment = VerticalAlignment.Center
            };
            titleRow.Children.Add(titleText);
            headerPanel.Children.Add(titleRow);

            headerPanel.Children.Add(new TextBlock
            {
                Text = "可选择文字，也可复制整份摘要。",
                FontSize = 12,
                Foreground = CreateBrush("#64748B"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 0)
            });

            DockPanel.SetDock(headerPanel, Dock.Top);
            root.Children.Add(headerPanel);

            Border feedbackBanner = new Border
            {
                Visibility = Visibility.Collapsed,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 10)
            };
            TextBlock feedbackText = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            feedbackBanner.Child = feedbackText;
            DockPanel.SetDock(feedbackBanner, Dock.Top);
            root.Children.Add(feedbackBanner);

            StackPanel buttonBar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0)
            };

            Button copyBtn = MakeActionButton(
                "复制摘要到剪贴板",
                canCopy ? "#2563EB" : "#E2E8F0",
                canCopy ? "#FFFFFF" : "#94A3B8",
                canCopy ? "#2563EB" : "#CBD5E1");
            copyBtn.FontWeight = FontWeights.SemiBold;
            copyBtn.IsEnabled = canCopy;
            copyBtn.Margin = new Thickness(0, 0, 8, 0);
            AutomationProperties.SetName(copyBtn, canCopy ? "复制当前筛选工作摘要到剪贴板" : "暂无可复制的工作摘要");

            Button closeBtn = MakeActionButton("关闭 (Esc)", "#FFFFFF", "#334155", "#CBD5E1");
            closeBtn.IsCancel = true;
            AutomationProperties.SetName(closeBtn, "关闭摘要预览窗口");

            buttonBar.Children.Add(copyBtn);
            buttonBar.Children.Add(closeBtn);
            DockPanel.SetDock(buttonBar, Dock.Bottom);
            root.Children.Add(buttonBar);

            TextBox previewBox = new TextBox
            {
                Text = string.IsNullOrWhiteSpace(safeSummary)
                    ? "当前筛选条件下暂无可汇总的工作条目。"
                    : safeSummary,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Background = Brushes.White,
                Foreground = string.IsNullOrWhiteSpace(safeSummary) ? CreateBrush("#64748B") : CreateBrush("#1E293B"),
                BorderBrush = CreateBrush("#CBD5E1"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                FontSize = 12.5
            };
            AutomationProperties.SetName(previewBox, "筛选工作摘要只读文本框");
            root.Children.Add(previewBox);

            copyBtn.Click += delegate
            {
                if (!canCopy) return;
                try
                {
                    copyText(safeSummary);
                    feedbackBanner.Background = CreateBrush("#ECFDF5");
                    feedbackBanner.BorderBrush = CreateBrush("#A7F3D0");
                    feedbackText.Foreground = CreateBrush("#065F46");
                    feedbackText.Text = string.Format("已成功复制 {0} 项工作摘要到剪贴板。", safeCount);
                    feedbackBanner.Visibility = Visibility.Visible;
                }
                catch (Exception ex)
                {
                    feedbackBanner.Background = CreateBrush("#FEF2F2");
                    feedbackBanner.BorderBrush = CreateBrush("#FECACA");
                    feedbackText.Foreground = CreateBrush("#B91C1C");
                    feedbackText.Text = "复制失败：" + ex.Message;
                    feedbackBanner.Visibility = Visibility.Visible;
                }
            };

            closeBtn.Click += delegate
            {
                dlg.Close();
            };

            dlg.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    dlg.Close();
                }
            };

            return dlg;
        }

        private void AddEventSection(StackPanel parent, string title, List<WorkEvent> items, bool editable, string emptyMsg,
            Dictionary<string, List<WorkEvent>> history, Dictionary<string, CodexOutputProjection> outputs = null, bool pinned = false)
        {
            parent.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.Bold, Foreground = CreateBrush("#334155"), Margin = new Thickness(0, 6, 0, 8) });
            if (items.Count == 0) { parent.Children.Add(MakeEmptyTip(emptyMsg)); return; }
            for (int i = 0; i < items.Count; i++)
                parent.Children.Add(RenderWorkCard(items[i], editable, HistoryFor(items[i], history), FindOutputFiles(outputs, items[i].WorkId), pinned));
        }

        private static CodexOutputProjection FindOutputFiles(Dictionary<string, CodexOutputProjection> outputs, string workId)
        {
            CodexOutputProjection files;
            return outputs != null && outputs.TryGetValue(workId, out files) ? files : null;
        }

        private static IList<WorkEvent> HistoryFor(WorkEvent item, Dictionary<string, List<WorkEvent>> history)
        {
            List<WorkEvent> entries;
            if (history == null || !history.TryGetValue(item.WorkId, out entries) || entries.Count == 0)
                return new[] { item };
            if (entries[entries.Count - 1].EventId == item.EventId) return entries;
            int index = entries.FindIndex(entry => entry.EventId == item.EventId);
            return index >= 0 ? (IList<WorkEvent>)entries.GetRange(0, index + 1) : new[] { item };
        }

        private static TextBlock MakeEmptyTip(string text)
        {
            return new TextBlock { Text = text, Foreground = CreateBrush("#64748B"), Margin = new Thickness(0, 4, 0, 12) };
        }

        private static List<WorkEvent> FilterEvents(List<WorkEvent> source, string project, string search)
        {
            List<WorkEvent> result = new List<WorkEvent>();
            if (source == null) return result;
            for (int i = 0; i < source.Count; i++)
            {
                WorkEvent w = source[i];
                if (w == null) continue;
                if (!string.IsNullOrEmpty(project) && !string.Equals((w.Project ?? "").Trim(), project, StringComparison.Ordinal)) continue;
                if (!string.IsNullOrEmpty(search) && !MatchSearch(w, search)) continue;
                result.Add(w);
            }
            return result;
        }

        private static bool MatchSearch(WorkEvent w, string kw)
        {
            return ContainsCI(w.Title, kw) || ContainsCI(w.Project, kw) || ContainsCI(w.Next, kw) ||
                   ContainsCI(w.Blocker, kw) || ContainsCI(w.Note, kw) || ContainsCI(w.Source, kw) ||
                   ContainsCI(w.WorkId, kw) || ContainsCI(w.Link, kw);
        }

        private static bool ContainsCI(string src, string kw)
        {
            return !string.IsNullOrEmpty(src) && src.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
