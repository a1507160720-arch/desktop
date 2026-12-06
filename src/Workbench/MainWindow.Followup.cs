using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private static readonly RoutedUICommand FollowupBackCommand = new RoutedUICommand("返回上一页", "FollowupBack", typeof(MainWindow),
            new InputGestureCollection { new KeyGesture(Key.Left, ModifierKeys.Alt) });
        private string _followWorkId;
        private int _followReturnView;
        private Action _refreshFeedbackSelection;
        private string _expandedWorkRecords;

        private bool CanReturnFromFollowup { get { return _currentView == 3 && _followWorkId != null; } }

        private void ReturnFromFollowup()
        {
            _followWorkId = null;
            SwitchView(_followReturnView);
        }

        protected override void OnPreviewMouseRightButtonUp(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseRightButtonUp(e);
            if (e.Handled || !CanReturnFromFollowup || UsesContextMenu(e.OriginalSource as DependencyObject)) return;
            e.Handled = true;
            ReturnFromFollowup();
        }

        private static bool UsesContextMenu(DependencyObject source)
        {
            for (var item = source; item != null; )
            {
                var element = item as FrameworkElement;
                var content = item as FrameworkContentElement;
                if (item is TextBoxBase || item is ScrollBar || (element != null && element.ContextMenu != null) ||
                    (content != null && content.ContextMenu != null)) return true;
                item = item is Visual ? VisualTreeHelper.GetParent(item) ?? (element == null ? null : element.Parent) :
                    content == null ? null : content.Parent;
            }
            return false;
        }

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

        private static string WorkEventStage(WorkEvent item, string previousStatus)
        {
            return previousStatus != null && previousStatus != item.Status
                ? previousStatus + " → " + item.Status : item.Status;
        }

        internal static string FormatWorkEventRecord(WorkEvent item, string previousStatus)
        {
            string raw;
            var lines = new List<string> {
                item.Title + (item.VersionLabel == null ? "" : " · " + item.VersionLabel),
                WorkEventStage(item, previousStatus) + " · " + FormatRequestTimestamp(item.RecordedAt, out raw) + " 北京时间",
                "来源：" + item.Source
            };
            if (!String.IsNullOrWhiteSpace(item.Note)) lines.Add(item.Note);
            if (!String.IsNullOrWhiteSpace(item.Blocker)) lines.Add("当时阻塞：" + item.Blocker);
            string evidence = item.EvidenceLink ?? item.Link;
            if (evidence != null) lines.Add("资料：" + evidence);
            return String.Join(Environment.NewLine, lines);
        }

        private void ShowFollowDetail(string title, UIElement details, string clipboardRecord = null, string evidence = null)
        {
            var dialog = CreateFollowDetail(title, details, clipboardRecord, evidence);
            dialog.Owner = this;
            dialog.ShowDialog();
        }

        private Window CreateFollowDetail(string title, UIElement details, string clipboardRecord, string evidence)
        {
            var dialog = new Window { Title = title, Width = 665, Height = 520,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily, FontSize = FontSize,
                Background = CreateBrush("#F8FAFC") };
            bool workRecord = clipboardRecord != null;
            if (workRecord)
            {
                var workArea = SystemParameters.WorkArea;
                double ownerWidth = ActualWidth > 0 ? ActualWidth : workArea.Width;
                double ownerHeight = ActualHeight > 0 ? ActualHeight : workArea.Height;
                dialog.Width = Math.Min(dialog.Width, Math.Min(ownerWidth, workArea.Width) - 16);
                dialog.MinWidth = Math.Min(320, dialog.Width);
                dialog.MaxHeight = Math.Min(560, Math.Floor(Math.Min(ownerHeight, workArea.Height * 0.75)));
                dialog.MinHeight = Math.Min(175, dialog.MaxHeight);
                dialog.SizeToContent = SizeToContent.Height;
            }
            var layout = new DockPanel { Margin = new Thickness(17) };
            var close = MakeActionButton("关闭", "#FFFFFF", "#334155", "#CBD5E1");
            close.IsCancel = true;
            close.Click += delegate { dialog.Close(); };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            if (workRecord)
                actions.Children.Add(CreateDetailCopyButton(dialog, "复制记录", clipboardRecord, true));
            actions.Children.Add(close);
            UIElement footer = actions;
            if (workRecord)
            {
                var footerRow = new Grid();
                footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                if (evidence != null)
                {
                    var links = new WrapPanel { Margin = new Thickness(0, 0, 8, 0) };
                    var open = MakeActionButton("打开资料", "#FFFFFF", "#334155", "#CBD5E1");
                    open.Margin = new Thickness(0, 0, 8, 0);
                    open.Click += delegate { UseWorkLink(evidence, true); };
                    links.Children.Add(open);
                    links.Children.Add(CreateDetailCopyButton(dialog, "复制链接", evidence, false));
                    footerRow.Children.Add(links);
                }
                Grid.SetColumn(actions, 1);
                footerRow.Children.Add(actions);
                footer = new Border { Child = footerRow, BorderBrush = CreateBrush("#DCE2EC"),
                    BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 8, 0, 0) };
            }
            DockPanel.SetDock(footer, Dock.Bottom);
            layout.Children.Add(footer);
            layout.Children.Add(workRecord ? details : new ScrollViewer { Content = details,
                Margin = new Thickness(0, 0, 0, 10), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            dialog.Content = layout;
            return dialog;
        }

        private static Button CreateDetailCopyButton(Window dialog, string label, string value, bool primary)
        {
            var color = primary ? "#1D4ED8" : "#334155";
            var button = MakeActionButton(label, primary ? "#EFF6FF" : "#FFFFFF", color, primary ? "#BFDBFE" : "#CBD5E1");
            button.Width = 96;
            button.Margin = new Thickness(0, 0, 8, 0);
            AutomationProperties.SetName(button, label);
            var normalBackground = button.Background;
            var normalBorder = button.BorderBrush;
            var normalForeground = button.Foreground;
            Action restoreColors = () => {
                if (SystemParameters.HighContrast)
                {
                    button.SetResourceReference(Control.BackgroundProperty, SystemColors.ControlBrushKey);
                    button.SetResourceReference(Control.BorderBrushProperty, SystemColors.ControlTextBrushKey);
                    button.SetResourceReference(Control.ForegroundProperty, SystemColors.ControlTextBrushKey);
                }
                else
                {
                    button.Background = normalBackground;
                    button.BorderBrush = normalBorder;
                    button.Foreground = normalForeground;
                }
            };
            restoreColors();
            var resetLabel = new DispatcherTimer();
            resetLabel.Tick += delegate {
                resetLabel.Stop();
                button.ClearValue(Control.TemplateProperty);
                button.Content = label;
                restoreColors();
                button.ToolTip = null;
                AutomationProperties.SetItemStatus(button, "");
            };
            dialog.Closed += delegate { resetLabel.Stop(); };
            button.Click += delegate {
                resetLabel.Stop();
                bool copied;
                try
                {
                    Clipboard.SetText(value);
                    copied = true;
                }
                catch (ExternalException) { copied = false; }
                ShowDetailCopyFeedback(button, copied);
                resetLabel.Interval = TimeSpan.FromMilliseconds(copied ? 1500 : 2500);
                resetLabel.Start();
            };
            return button;
        }

        private static readonly ControlTemplate DetailCopyFeedbackTemplate = CreateDetailCopyFeedbackTemplate();

        private static ControlTemplate CreateDetailCopyFeedbackTemplate()
        {
            var frame = new FrameworkElementFactory(typeof(Border), "CopyFeedbackBorder");
            frame.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            frame.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            frame.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
            frame.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            frame.AppendChild(content);
            return new ControlTemplate(typeof(Button)) { VisualTree = frame };
        }

        private static void ShowDetailCopyFeedback(Button button, bool copied)
        {
            button.Template = DetailCopyFeedbackTemplate;
            string result = copied ? "已复制" : "复制失败";
            button.Content = (copied ? "✓ " : "! ") + result;
            AutomationProperties.SetItemStatus(button, result);
            button.ToolTip = copied ? null : "无法写入剪贴板，点击重试。";
            if (SystemParameters.HighContrast)
            {
                button.SetResourceReference(Control.BackgroundProperty, SystemColors.HighlightBrushKey);
                button.SetResourceReference(Control.BorderBrushProperty, SystemColors.ControlTextBrushKey);
                button.SetResourceReference(Control.ForegroundProperty, SystemColors.HighlightTextBrushKey);
                return;
            }
            button.Background = CreateBrush(copied ? "#ECFDF5" : "#FEF2F2");
            button.BorderBrush = CreateBrush(copied ? "#10B981" : "#EF4444");
            button.Foreground = CreateBrush(copied ? "#047857" : "#B91C1C");
        }

        private void OpenWorkEventDetails(WorkEvent item, string previousStatus)
        {
            ShowFollowDetail("工作记录", BuildWorkEventDetails(item, previousStatus), FormatWorkEventRecord(item, previousStatus),
                item.EvidenceLink ?? item.Link);
        }

        private UIElement BuildWorkEventDetails(WorkEvent item, string previousStatus)
        {
            var details = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            details.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var intro = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
            details.Children.Add(intro);
            var body = new StackPanel();
            string outcome = item.Outcome;
            string title = item.VersionLabel != null ? "版本 " + item.VersionLabel :
                outcome != null ? item.Title : ProcessNoteHeading(item.Note);
            var heading = FollowHeading(title);
            heading.Margin = new Thickness(0, 0, 10, 0);
            heading.VerticalAlignment = VerticalAlignment.Center;
            var header = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            header.Children.Add(heading);
            header.Children.Add(WorkStatusBadge(item.Status, WorkEventStage(item, previousStatus)));
            if (outcome != null) header.Children.Add(WorkOutcomeBadge(outcome));
            intro.Children.Add(header);
            string raw;
            intro.Children.Add(FollowText(FormatRequestTimestamp(item.RecordedAt, out raw) + " 北京时间 · " + item.Source));
            string displayNote = item.Note;
            if (!String.IsNullOrWhiteSpace(displayNote))
            {
                int firstBreak = displayNote.IndexOf('\n');
                string firstLine = firstBreak < 0 ? displayNote : displayNote.Substring(0, firstBreak);
                if (outcome != null || String.Equals(firstLine.Trim(), title, StringComparison.Ordinal))
                    displayNote = firstBreak < 0 ? null : displayNote.Substring(firstBreak + 1);
                if (!String.IsNullOrWhiteSpace(displayNote))
                {
                    var note = new TextBox { Text = displayNote, IsReadOnly = true, IsReadOnlyCaretVisible = true,
                        TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Padding = new Thickness(0, 0, 12, 0),
                        Margin = new Thickness(0, 3, 0, 3), Background = Brushes.Transparent,
                        Foreground = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : CreateBrush("#334155"),
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
                    AutomationProperties.SetName(note, "可选择复制的正文");
                    note.ContextMenu = new ContextMenu();
                    note.ContextMenu.Items.Add(new MenuItem { Header = "复制选中", Command = ApplicationCommands.Copy,
                        CommandTarget = note, InputGestureText = "Ctrl+C" });
                    note.ContextMenu.Items.Add(new MenuItem { Header = "全选", Command = ApplicationCommands.SelectAll,
                        CommandTarget = note, InputGestureText = "Ctrl+A" });
                    body.Children.Add(note);
                }
            }
            if (!String.IsNullOrWhiteSpace(item.Blocker)) body.Children.Add(BuildWorkBlocker(item, false));
            if (item.Milestones != null && item.Milestones.Count != 0)
                body.Children.Add(new Expander { Header = "里程碑资料", Margin = new Thickness(0, 8, 0, 0),
                    Content = BuildMilestoneTimeline(MilestoneDetail.FromWork(item),
                        link => UseWorkLink(link, true), link => UseWorkLink(link, false)) });
            if (body.Children.Count > 0)
            {
                var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 0, 8) };
                AutomationProperties.SetName(scroll, "记录正文");
                Grid.SetRow(scroll, 1);
                details.Children.Add(scroll);
            }
            return details;
        }

        private UIElement BuildWorkFollowup(string id)
        {
            var summary = _services.Read(_services.Today);
            var current = summary.Work.SingleOrDefault(item => item.WorkId == id);
            if (current == null)
            {
                PlacePrimaryComposer(_handoffComposerHost);
                return MakeEmptyTip("找不到关联工作。");
            }

            var root = new Grid { Margin = new Thickness(18, 12, 18, 10), Tag = id };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var overview = new Grid();
            overview.ColumnDefinitions.Add(new ColumnDefinition());
            overview.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            overview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            overview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            overview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            string checkedAt;
            var dotCheck = _services.DotWork(current, out checkedAt);
            bool running = _services.IsWorkConversationActive(current.WorkId) || DotObservedRunning(dotCheck, checkedAt);
            var side = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            var gauge = new Viewbox { Child = BuildWorkStageGauge(current.Status, running), StretchDirection = StretchDirection.DownOnly };
            var bindings = BuildWorkBindingsButton(current.WorkId);
            side.Children.Add(gauge);
            side.Children.Add(bindings);
            Grid.SetColumn(side, 1);
            overview.Children.Add(side);
            var facts = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            facts.Children.Add(FollowHeading(current.Title));
            if (running) facts.Children.Add(BuildRunningWorkTrack());
            facts.Children.Add(FollowCompact("下一步  " + (current.Next ?? "未登记"), 13));
            facts.Children.Add(BuildDotCheck(current, dotCheck, checkedAt));
            if (!String.IsNullOrWhiteSpace(current.Blocker)) facts.Children.Add(BuildWorkBlocker(current, true));
            var actions = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
            var record = MakeActionButton("更新阶段与结果", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            record.Click += delegate { RecordWorkProcess(current); };
            actions.Children.Add(record);
            var refresh = MakeActionButton("刷新本地记录", "#FFFFFF", "#334155", "#CBD5E1");
            refresh.Margin = new Thickness(6, 0, 0, 0);
            refresh.Click += delegate { RefreshView(); };
            actions.Children.Add(refresh);
            var buddy = WorkBindings.WorkBuddyContact(_services.Coordination.Route(), current.WorkId);
            AddGeminiFirstAction(actions, current);
            facts.Children.Add(actions);
            overview.Children.Add(facts);
            if (buddy.Dedicated)
            {
                var buddyStatus = BuildWorkBuddyStatus(current.WorkId, buddy.Target);
                Grid.SetRow(buddyStatus, 1);
                Grid.SetColumnSpan(buddyStatus, 2);
                overview.Children.Add(buddyStatus);
            }
            var subtasks = BuildSubtaskMonitor(current);
            Grid.SetRow(subtasks, 2);
            Grid.SetColumnSpan(subtasks, 2);
            overview.Children.Add(subtasks);
            var overviewScroll = new ScrollViewer { Content = overview, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(overviewScroll, "工作概况");
            var overviewPanel = FollowPanel(overviewScroll);
            var viewport = RememberedConversationViewport();
            var resizeHistory = new Thumb { Height = 8, Margin = new Thickness(0, 2, 0, 1),
                Background = CreateBrush("#DCE5EF"), Cursor = Cursors.SizeNS,
                ToolTip = "上下拖动，调整对话历史高度。松开后记住该尺寸。" };
            AutomationProperties.SetName(resizeHistory, "调整对话历史高度");
            var overviewWithGrip = new DockPanel();
            DockPanel.SetDock(resizeHistory, Dock.Bottom);
            overviewWithGrip.Children.Add(resizeHistory);
            overviewWithGrip.Children.Add(overviewPanel);
            Action fitOverview = delegate {
                bool compact = root.ActualHeight > 0 && root.ActualHeight < 540;
                overviewPanel.MaxHeight = viewport.OverviewHeight.HasValue && root.ActualHeight > 0
                    ? ConversationViewport.FitOverview(viewport.OverviewHeight.Value, root.ActualHeight, compact)
                    : compact ? 104 : Double.PositiveInfinity;
                gauge.MaxHeight = compact ? 43 : Double.PositiveInfinity;
                bindings.Margin = new Thickness(0, compact ? 4 : 9, 0, 0);
            };
            double startHeight = 0, totalDrag = 0;
            double? previousHeight = null;
            resizeHistory.DragStarted += delegate {
                previousHeight = viewport.OverviewHeight;
                startHeight = overviewPanel.ActualHeight;
                totalDrag = 0;
            };
            resizeHistory.DragDelta += (sender, e) => {
                totalDrag += e.VerticalChange;
                viewport.OverviewHeight = ConversationViewport.FitOverview(startHeight + totalDrag,
                    root.ActualHeight, root.ActualHeight < 540);
                overviewPanel.Height = viewport.OverviewHeight.Value;
                fitOverview();
            };
            resizeHistory.DragCompleted += (sender, e) => {
                if (e.Canceled) viewport.OverviewHeight = previousHeight;
                overviewPanel.Height = viewport.OverviewHeight ?? Double.NaN;
                fitOverview();
                if (!e.Canceled) SaveConversationViewport();
                ResumeConversationRefresh();
            };
            root.SizeChanged += delegate { fitOverview(); };
            if (viewport.OverviewHeight.HasValue) overviewPanel.Height = viewport.OverviewHeight.Value;
            root.Children.Add(overviewWithGrip);

            var timeline = BuildSharedTimeline(current);
            Grid.SetRow(timeline, 1);
            root.Children.Add(timeline);

            var records = new Expander { Header = "反馈与协作记录", IsExpanded = _expandedWorkRecords == id,
                Padding = new Thickness(5, 2, 5, 0) };
            Action showRecords = delegate {
                if (records.Content != null) return;
                var content = new StackPanel { Margin = new Thickness(7, 0, 7, 0) };
                content.Children.Add(BuildFeedbackPicker(id, _dispatch.ReadFeedback(id),
                    _dispatch.Read().Where(req => req.WorkId == id).ToList()));
                content.Children.Add(BuildCoordinationActivity(current, summary.Work));
                if (current.Link != null)
                {
                    var source = MakeActionButton("打开关联资料", "#FFFFFF", "#334155", "#CBD5E1");
                    source.HorizontalAlignment = HorizontalAlignment.Left;
                    source.Click += delegate { UseWorkLink(current.Link, true); };
                    content.Children.Add(source);
                }
                records.Content = new ScrollViewer { Content = content, MaxHeight = 200,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            };
            records.Expanded += (sender, args) => {
                if (args.OriginalSource != records) return;
                _expandedWorkRecords = id;
                showRecords();
            };
            records.Collapsed += (sender, args) => {
                if (args.OriginalSource != records) return;
                _expandedWorkRecords = null;
                records.Content = null;
                _refreshFeedbackSelection = null;
            };
            if (records.IsExpanded) showRecords();
            Grid.SetRow(records, 2);
            root.Children.Add(records);
            return root;
        }

        private UIElement BuildWorkBuddyStatus(string workId, string target)
        {
            var source = _services.Conversation.Source(workId, WorkBuddyHistory.Provider);
            if (source != null && source.Thread != target) source = null;
            string state = source == null ? "等待首次归集" : source.State;
            var row = new DockPanel { LastChildFill = true, Margin = new Thickness(9, 4, 9, 5) };
            var open = MakeActionButton("打开原对话", "#FFFFFF", "#1D4ED8", "#BFDBFE");
            AutomationProperties.SetName(open, "继续 WorkBuddy");
            open.Click += delegate {
                try { _services.Coordination.OpenBoundConversation(workId, WorkBuddyHistory.Provider); }
                catch (Exception error) { ShowBanner(error.Message, true); }
            };
            DockPanel.SetDock(open, Dock.Right);
            row.Children.Add(open);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
            var caption = FollowCompact("WorkBuddy · " + state, 12.5, state == "已同步" ? "#166534" : "#1E40AF");
            caption.FontWeight = FontWeights.SemiBold;
            text.Children.Add(caption);
            if (source != null && source.ObservedAt != null)
                text.Children.Add(FollowCompact("最近归集 " + FormatConversationClock(source.ObservedAt, false), 11, "#475569"));
            row.Children.Add(text);
            return new Border { Child = row, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1),
                BorderBrush = CreateBrush("#DCE6F5"), Background = CreateBrush("#F6F9FE"), Margin = new Thickness(0, 7, 0, 0) };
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
            if (compact)
            {
                scroll.HorizontalAlignment = HorizontalAlignment.Left;
                scroll.Focusable = false;
            }
            AutomationProperties.SetName(scroll, "工作时间轴");
            scroll.Loaded += delegate { scroll.ScrollToRightEnd(); };
            return scroll;
        }

        private static Border FollowPanel(UIElement content)
        {
            return new Border { Background = Brushes.White, BorderBrush = CreateBrush(WorkSurfaceOutline),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(CardRadius),
                Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 7), Child = content };
        }

        private UIElement BuildFeedbackPicker(string workId, List<WorkEvent> replies, List<RequestItem> requests)
        {
            var assistant = _services.Coordination.ReadAssistant(workId);
            var updates = replies.Concat(_services.Coordination.ReadPartnerActivity(workId))
                .OrderByDescending(item => item.RecordedAt, StringComparer.Ordinal).ToList();
            if (primaryComposer.Recipient == null)
                SelectComposerRecipient(primaryComposer, assistant.Count > 0 ? "Codex" : updates.Count > 0 ? updates[0].Project :
                    requests.Count > 0 ? requests[0].Destination : DispatchQueue.Destinations[0]);
            var root = new StackPanel();
            root.Children.Add(FollowHeading("最新反馈"));
            var tiles = new UniformGrid { Columns = DispatchQueue.Destinations.Length, Margin = new Thickness(0, 5, 0, 8) };
            var options = new Dictionary<string, Button>();
            var detail = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(detail, "当前模型反馈");
            _refreshFeedbackSelection = delegate
            {
                foreach (var option in options)
                {
                    bool active = option.Key == primaryComposer.Recipient;
                    option.Value.Background = CreateBrush(active ? "#EFF6FF" : "#FFFFFF");
                    option.Value.BorderBrush = CreateBrush(active ? "#2563EB" : "#DCE2EC");
                    AutomationProperties.SetItemStatus(option.Value, active ? "已选中" : "");
                }
                var agentReplies = updates.Where(item => item.Project == primaryComposer.Recipient).ToList();
                var agentRequests = requests.Where(item => item.Destination == primaryComposer.Recipient).ToList();
                detail.Content = primaryComposer.Recipient == "Codex" ? BuildAssistantConversation(workId, assistant, agentReplies, agentRequests) :
                    BuildFeedbackPreview(primaryComposer.Recipient, agentReplies, agentRequests);
            };

            foreach (string name in DispatchQueue.Destinations)
            {
                var latest = updates.FirstOrDefault(item => item.Project == name);
                var outgoing = requests.FirstOrDefault(item => item.Destination == name);
                var question = name == "Codex" ? assistant.FirstOrDefault() : null;
                string status = question != null ? AssistantPhase(question) : AgentStatus(latest, outgoing);
                string color = question == null ?
                    (status == "有反馈" || status == DispatchQueue.Viewed || status == "完成" ? "#047857" :
                        status == "受阻" || status == "需处理" ? "#9F1239" :
                        status == "暂无" || status == "已取消" ? "#64748B" : "#B45309") :
                    question.Latest.Status == Coordination.Resolved ? "#047857" :
                    question.Latest.Status == Coordination.Unknown || question.Latest.Status == Coordination.AssistantBlocked ? "#9F1239" : "#B45309";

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
                button.Click += delegate { SelectComposerRecipient(primaryComposer, name); };
                options.Add(name, button);
                tiles.Children.Add(button);
            }
            root.Children.Add(tiles);
            _refreshFeedbackSelection();
            root.Children.Add(detail);
            return root;
        }

        private static bool IsAgentReply(WorkEvent item)
        {
            return item != null && item.Status == "反馈" && !DispatchQueue.IsViewReceipt(item);
        }

        private static string AgentStatus(WorkEvent latest, RequestItem outgoing)
        {
            if (outgoing != null && (latest == null || (String.CompareOrdinal(outgoing.UpdatedAt, latest.RecordedAt) >= 0 &&
                !(latest.Next == outgoing.Id && (outgoing.State == "待验收" || outgoing.State == "完成")))))
                return outgoing.State;
            if (latest == null) return "暂无";
            if (DispatchQueue.IsViewReceipt(latest)) return DispatchQueue.Viewed;
            return IsAgentReply(latest) ? "有反馈" : latest.Status;
        }

        private UIElement BuildFeedbackPreview(string destination, List<WorkEvent> replies,
            List<RequestItem> requests)
        {
            var body = new StackPanel();
            var update = replies.FirstOrDefault();
            var latest = replies.FirstOrDefault(IsAgentReply);
            var recent = requests.FirstOrDefault();
            var actions = new DockPanel { Margin = new Thickness(0, 2, 0, 1) };
            if (update != null || recent != null)
            {
                var history = MakeActionButton("查看记录", "#FFFFFF", "#334155", "#CBD5E1");
                history.Margin = new Thickness(0, 0, 0, 3);
                history.Click += delegate { OpenAgentHistory(destination, replies, requests); };
                DockPanel.SetDock(history, Dock.Right);
                actions.Children.Add(history);
            }
            actions.Children.Add(FollowHeading(destination));
            body.Children.Add(actions);
            string status = AgentStatus(update, recent);
            if (status != "暂无" && status != "有反馈")
                body.Children.Add(FollowCompact(status, 12, "#475569"));
            if (latest != null)
            {
                AddDotSummary(body, latest);
                var files = ResultPaths(latest, RelayResultImage(latest));
                if (files.Count > 0) body.Children.Add(BuildFeedbackResults(files));
                var sentence = FollowCompact(ResultGlance(latest.Note, "查看完整回复"), 13, "#0F172A");
                sentence.Margin = new Thickness(0, 5, 0, 5);
                body.Children.Add(sentence);
            }
            else if (status == "暂无") body.Children.Add(FollowCompact("暂无反馈", 12, "#64748B"));
            if (recent != null && (destination == "Gemini" || (destination == "DeepSeek" && recent.Target != null)))
                body.Children.Add(BuildWebDelivery(recent));
            return FollowPanel(body);
        }

        private void OpenAgentHistory(string destination, List<WorkEvent> replies, List<RequestItem> requests)
        {
            var list = new StackPanel();
            if (replies.Count > 0) list.Children.Add(FollowHeading("反馈"));
            foreach (var item in replies) list.Children.Add(FollowPanel(FeedbackEntry(item)));
            if (requests.Count > 0) list.Children.Add(FollowHeading("交接记录"));
            foreach (var request in requests)
            {
                var sent = new Expander { Header = FollowCompact(request.State + " · " + request.Title, 13),
                    Margin = new Thickness(0, 3, 0, 4) };
                var detail = new StackPanel();
                detail.Children.Add(FollowText(request.Body));
                string sentContext = request.SharedWorkContext ?? request.MentionContext;
                if (sentContext != null && !SharedConversation.IsBodyOnly(sentContext))
                    detail.Children.Add(new Expander { Header = destination == "Gemini" || destination == "DeepSeek" ?
                        "旧版上下文记录" : "发送时的工作进展", Content = FollowText(sentContext) });
                if (destination == "Gemini" || (destination == "DeepSeek" && request.Target != null))
                    detail.Children.Add(BuildWebDelivery(request));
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
            AddDotSummary(panel, item);
            AddGeminiVisual(panel, item);
            panel.Children.Add(FollowText(item.Note));
            if (item.Link != null)
            {
                var open = MakeActionButton("打开反馈来源", "#FFFFFF", "#334155", "#CBD5E1");
                open.HorizontalAlignment = HorizontalAlignment.Left;
                open.Click += delegate { UseWorkLink(item.Link, true); };
                panel.Children.Add(open);
            }
            return panel;
        }

        private void AddGeminiVisual(Panel panel, WorkEvent item)
        {
            string media = _services.Web(item.Project).VisualFor(item);
            if (media == null) return;
            var image = DeferredDetail("Codex 配图或表", () => LocalImagePreview(media, "打开图表原图"));
            image.Margin = new Thickness(0, 5, 0, 5);
            panel.Children.Add(image);
        }

        private static string ShortFeedback(string text)
        {
            if (text.Length <= 280) return text;
            return text.Substring(0, Char.IsHighSurrogate(text[279]) ? 279 : 280) + "…";
        }

    }
}
