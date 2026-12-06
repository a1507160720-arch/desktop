using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using Condition = System.Windows.Condition;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {
        private static readonly string[] AllStatuses = new string[]
        {
            "未开始", "进行中", "待确认", "受阻", "完成", "暂停"
        };
        private static readonly RoutedUICommand FocusSearchCommand = new RoutedUICommand(
            "聚焦工作搜索框", "FocusSearch", typeof(MainWindow),
            new InputGestureCollection { new KeyGesture(Key.F, ModifierKeys.Control) });

        private readonly AppServices _services;
        private readonly DispatchQueue _dispatch;
        private int _currentView;
        private string _statusFilter;
        private string _historyStatusFilter;
        private bool _workFilterFromBadge;
        private WrapPanel _workControls;
        private DateTime _selectedDate;
        private WorkSummary _currentSummary;
        private bool _updatingFilters;
        private DispatcherTimer _searchRenderTimer;
        private Button _clearAllFiltersBtn;

        private Button[] _navButtons;
        private Button[] _redNavBadges;
        private Button[] _yellowNavBadges;
        private const int FileHistoryView = 4;
        private const int WorkAssistantView = 5;
        private const int DotChatView = 6;
        private const string WorkSurfaceOutline = "#DCE5EF";
        private const double CardRadius = 12;
        private const double PanelRadius = 15;
        private static readonly string[] NavLabels = { "今日总览", "项目看板", "日期历史", "待处理", "文件记录", "工作助手", "Dot" };
        private static readonly int[] SidebarViews = { 1, 3, FileHistoryView };
        private TextBlock _headerTitleText;
        private StackPanel _dateBarPanel;
        private DatePicker _datePicker;
        private ComboBox _projectCombo;
        private TextBox _searchBox;
        private Border _bannerBorder;
        private TextBlock _bannerText;
        private string _lastNavRevision;
        private bool _windowClosed;
        private ContentControl _contentHost;
        private Border _handoffComposerHost;

        public MainWindow(AppServices services, bool settingsOnly = false)
        {
            if (services == null) throw new ArgumentNullException("services");
            _services = services;
            _dispatch = services.Dispatch;
            _currentView = 1;
            _selectedDate = _services.Today.Date;

            bool designPreview = Program.IsDesignPreview;
            if (designPreview || _services.UsesDemoData || _services.UsesSharedData) Icon = Program.TestWindowIcon;
            Title = designPreview ? "离线日常工作台 · 设计版" : "离线日常工作台";
            if (_services.UsesDemoData) Title += " · 演示数据";
            else if (_services.UsesSharedData) Title += " · 测试版 · 共享任务";
            Width = 1220;
            Height = 780;
            MinWidth = 960;
            MinHeight = 620;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = CreateBrush("#F2F5F9");
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
            FontSize = 13;

            if (settingsOnly)
            {
                Title = "工作台设置：Gemini 后台控制（只读诊断）";
                MinWidth = 540;
                MinHeight = 330;
                Width = 880;
                Height = 560;
                Content = new ScrollViewer { Content = BuildGeminiDiagnosticsSetting(true),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                return;
            }

            BuildShell();
            CommandBindings.Add(new CommandBinding(FocusSearchCommand, OnFocusSearchExecuted, OnFocusSearchCanExecute));
            CommandBindings.Add(new CommandBinding(FollowupBackCommand, (sender, args) => ReturnFromFollowup(),
                (sender, args) => args.CanExecute = CanReturnFromFollowup));

            _services.Changed += OnServicesChanged;
            PreviewMouseWheel += delegate { RecordWorkbenchInteraction(); };
            PreviewMouseDown += delegate { RecordWorkbenchInteraction(); };
            Closed += OnWindowClosed;

            SwitchView(1);
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            _windowClosed = true;
            _services.Changed -= OnServicesChanged;
            if (_serviceRefreshTimer != null) _serviceRefreshTimer.Stop();
            if (_searchRenderTimer != null) _searchRenderTimer.Stop();
        }

        private void OnServicesChanged(object sender, EventArgs e)
        {
            var origin = e as WorkbenchChangedEventArgs;
            bool polling = origin != null && origin.FromPolling;
            Action refresh = polling ? (Action)RefreshAfterServiceChange : RefreshAfterLocalChange;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(polling ? System.Windows.Threading.DispatcherPriority.Background :
                    System.Windows.Threading.DispatcherPriority.Normal, refresh);
                return;
            }
            refresh();
        }

        private void BuildShell()
        {
            Grid rootGrid = new Grid();
            rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(204) });
            rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Border sidebar = BuildSidebar();
            Grid.SetColumn(sidebar, 0);
            rootGrid.Children.Add(sidebar);

            DockPanel rightPane = new DockPanel();
            rightPane.LastChildFill = true;

            Border toolbar = BuildToolbar();
            DockPanel.SetDock(toolbar, Dock.Top);
            rightPane.Children.Add(toolbar);

            _bannerBorder = BuildBanner();
            DockPanel.SetDock(_bannerBorder, Dock.Top);
            rightPane.Children.Add(_bannerBorder);

            _handoffComposerHost = new Border { Child = BuildComposer(primaryComposer) };
            DockPanel.SetDock(_handoffComposerHost, Dock.Bottom);
            rightPane.Children.Add(_handoffComposerHost);

            _contentHost = new ContentControl { Focusable = false,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
            rightPane.Children.Add(_contentHost);

            Grid.SetColumn(rightPane, 1);
            rootGrid.Children.Add(rightPane);

            Content = rootGrid;
        }

        private Border BuildSidebar()
        {
            Border side = new Border();
            side.Background = CreateBrush("#1B2230");
            side.Padding = new Thickness(14, 18, 14, 14);

            DockPanel dock = new DockPanel();
            dock.LastChildFill = true;

            StackPanel topBrand = new StackPanel();
            topBrand.Margin = new Thickness(4, 0, 4, 20);
            TextBlock brandTitle = new TextBlock();
            brandTitle.Text = "工作台 · 离线版";
            brandTitle.Foreground = Brushes.White;
            brandTitle.FontSize = 17;
            brandTitle.FontWeight = FontWeights.Bold;
            topBrand.Children.Add(brandTitle);

            if (_services.UsesDemoData)
            {
                const string explanation = "此窗口的变更只写入独立演示数据。";
                var mode = new Border {
                    Background = CreateBrush("#382F20"), BorderBrush = CreateBrush("#936C29"),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
                    HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(0, 7, 0, 0), ToolTip = explanation,
                    Child = new TextBlock { Text = "演示数据", Foreground = CreateBrush("#FCD34D"),
                        FontSize = 11.5, FontWeight = FontWeights.SemiBold }
                };
                AutomationProperties.SetHelpText(mode, explanation);
                topBrand.Children.Add(mode);
            }
            else
                topBrand.Children.Add(new TextBlock { Text = "状态追踪与按日回查", Foreground = CreateBrush("#8E9BAE"),
                    FontSize = 11.5, Margin = new Thickness(0, 4, 0, 0) });

            DockPanel.SetDock(topBrand, Dock.Top);
            dock.Children.Add(topBrand);

            Border legendBox = BuildStatusLegend();
            DockPanel.SetDock(legendBox, Dock.Bottom);
            dock.Children.Add(legendBox);

            StackPanel navList = new StackPanel();
            ControlTemplate navTemplate = CreateSidebarButtonTemplate();
            _navButtons = new Button[NavLabels.Length];
            _redNavBadges = new Button[NavLabels.Length];
            _yellowNavBadges = new Button[NavLabels.Length];
            foreach (int i in SidebarViews)
            {
                int idx = i;
                Button btn = new Button();
                btn.Content = NavLabels[i];
                btn.Template = navTemplate;
                btn.FocusVisualStyle = null;
                btn.Tag = false;
                btn.Height = 38;
                btn.Padding = new Thickness(12, 0, idx == FileHistoryView ? 12 : 68, 0);
                btn.HorizontalContentAlignment = HorizontalAlignment.Left;
                btn.BorderThickness = new Thickness(0);
                btn.Cursor = Cursors.Hand;
                btn.FontSize = 13.5;
                AutomationProperties.SetName(btn, NavLabels[i]);
                btn.Click += delegate {
                    _followWorkId = null;
                    if (idx == 3)
                    {
                        _requestAlert = AlertColor.None;
                        _showHandoffHistory = false;
                        if (!primaryComposer.Sending) ActivateWorkDraft(null);
                    }
                    else if (idx == 2) _historyStatusFilter = null;
                    else if (idx != FileHistoryView && _workFilterFromBadge) { _statusFilter = null; _workFilterFromBadge = false; }
                    SwitchView(idx);
                };
                _navButtons[i] = btn;
                var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                row.Children.Add(btn);
                navList.Children.Add(row);
                if (idx == FileHistoryView) continue;
                var badges = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
                _redNavBadges[i] = MakeNavBadge("#B91C1C", "#FFFFFF", () => OpenNavAlert(idx, AlertColor.Red));
                _yellowNavBadges[i] = MakeNavBadge("#FBBF24", "#422006", () => OpenNavAlert(idx, AlertColor.Yellow));
                _yellowNavBadges[i].Margin = new Thickness(5, 0, 0, 0);
                badges.Children.Add(_redNavBadges[i]);
                badges.Children.Add(_yellowNavBadges[i]);
                row.Children.Add(badges);
            }
            navList.Children.Add(BuildWorkAssistantNavigation(navTemplate));
            navList.Children.Add(BuildDotChatNavigation(navTemplate));
            dock.Children.Add(navList);

            side.Child = dock;
            return side;
        }

        private static Button MakeNavBadge(string background, string foreground, Action click)
        {
            var button = new Button { Content = "–", MinWidth = 24, Height = 24, Padding = new Thickness(4, 0, 4, 0),
                FontSize = 11, FontWeight = FontWeights.Bold, Foreground = CreateBrush(foreground), Background = CreateBrush(background),
                Cursor = Cursors.Hand, FocusVisualStyle = null };
            var border = new FrameworkElementFactory(typeof(Border), "BadgeBorder");
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
            border.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            var text = new FrameworkElementFactory(typeof(ContentPresenter));
            text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            text.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            border.AppendChild(text);
            var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            var focused = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
            focused.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.White, "BadgeBorder"));
            template.Triggers.Add(focused);
            template.Triggers.Add(new Trigger { Property = UIElement.IsMouseOverProperty, Value = true,
                Setters = { new Setter(Border.BorderBrushProperty, CreateBrush("#E2E8F0"), "BadgeBorder") } });
            button.Template = template;
            button.Click += delegate { click(); };
            return button;
        }

        private void OpenNavAlert(int view, AlertColor color)
        {
            _followWorkId = null;
            if (view == 3)
            {
                if (!primaryComposer.Sending) ActivateWorkDraft(null);
                requestDestination = null;
                requestState = null;
                _showHandoffHistory = false;
                _pendingWork = _pendingStatus = _pendingRecipient = null;
                _requestAlert = color;
            }
            else
            {
                ResetWorkSearch();
                if (view == 2) _historyStatusFilter = SidebarAlerts.WorkStatus(color);
                else { _statusFilter = SidebarAlerts.WorkStatus(color); _workFilterFromBadge = true; }
            }
            SwitchView(view);
        }

        private void RefreshNavBadges()
        {
            var today = _services.Today.Date;
            string revision = null;
            try { revision = _services.BadgeRevision(today); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (revision != null && revision == _lastNavRevision) return;
            var current = ReadBadgeCounts(() => CountWorkAlerts(_services.Read(today)));
            var handoffs = ReadBadgeCounts(_services.CountHandoffAlerts);
            SetNavBadgePair(1, current, "受阻", "待确认");
            SetNavBadgePair(3, handoffs, "受阻或待核对", "未接手或待确认");
            if (current != null && handoffs != null) _lastNavRevision = revision;
        }

        private static HandoffCounts CountWorkAlerts(WorkSummary summary)
        {
            return new HandoffCounts(summary.Counts[SidebarAlerts.WorkStatus(AlertColor.Red)],
                summary.Counts[SidebarAlerts.WorkStatus(AlertColor.Yellow)]);
        }

        private static HandoffCounts ReadBadgeCounts(Func<HandoffCounts> read)
        {
            try { return read(); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (InvalidDataException) { return null; }
        }

        private void SetNavBadgePair(int view, HandoffCounts counts, string redMeaning, string yellowMeaning)
        {
            string red = SetNavBadge(_redNavBadges[view], counts == null ? (int?)null : counts.Red, NavLabels[view], "红色", redMeaning);
            string yellow = SetNavBadge(_yellowNavBadges[view], counts == null ? (int?)null : counts.Yellow, NavLabels[view], "黄色", yellowMeaning);
            AutomationProperties.SetHelpText(_navButtons[view], red + "；" + yellow);
        }

        private static string SetNavBadge(Button badge, int? count, string tab, string color, string meaning)
        {
            string number = count.HasValue ? count.Value.ToString(CultureInfo.InvariantCulture) : "–";
            badge.Content = number;
            string description = color + " · " + meaning + " · " + (count.HasValue ? number + " 项" : "暂不可读");
            AutomationProperties.SetName(badge, tab + " · " + description);
            badge.ToolTip = "查看" + meaning + (count.HasValue ? "（" + number + " 项）" : "");
            return description;
        }

        private ControlTemplate CreateSidebarButtonTemplate()
        {
            ControlTemplate template = new ControlTemplate(typeof(Button));

            FrameworkElementFactory borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.Name = "RootBorder";
            borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            borderFactory.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(2));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
            borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

            FrameworkElementFactory contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
            contentFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
            contentFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, new TemplateBindingExtension(Control.VerticalContentAlignmentProperty));
            contentFactory.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);

            borderFactory.AppendChild(contentFactory);
            template.VisualTree = borderFactory;

            Trigger hoverTrigger = new Trigger
            {
                Property = UIElement.IsMouseOverProperty,
                Value = true
            };
            hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush("#2B364B"), "RootBorder"));
            template.Triggers.Add(hoverTrigger);

            MultiTrigger activeHoverTrigger = new MultiTrigger();
            activeHoverTrigger.Conditions.Add(new Condition(FrameworkElement.TagProperty, true));
            activeHoverTrigger.Conditions.Add(new Condition(UIElement.IsMouseOverProperty, true));
            activeHoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush("#1D4ED8"), "RootBorder"));
            template.Triggers.Add(activeHoverTrigger);

            Trigger pressedTrigger = new Trigger
            {
                Property = Button.IsPressedProperty,
                Value = true
            };
            pressedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush("#1E40AF"), "RootBorder"));
            template.Triggers.Add(pressedTrigger);

            Trigger focusTrigger = new Trigger
            {
                Property = UIElement.IsKeyboardFocusedProperty,
                Value = true
            };
            focusTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#FBBF24"), "RootBorder"));
            template.Triggers.Add(focusTrigger);

            return template;
        }

        private Border BuildStatusLegend()
        {
            Border box = new Border();
            box.Background = CreateBrush("#252E40");
            box.CornerRadius = new CornerRadius(6);
            box.Padding = new Thickness(10, 10, 10, 10);
            box.Margin = new Thickness(0, 12, 0, 0);

            StackPanel panel = new StackPanel();

            TextBlock title = new TextBlock();
            title.Text = "状态图注";
            title.Foreground = CreateBrush("#CBD5E1");
            title.FontSize = 11.5;
            title.FontWeight = FontWeights.SemiBold;
            title.Margin = new Thickness(0, 0, 0, 8);
            panel.Children.Add(title);

            WrapPanel wrap = new WrapPanel();
            for (int i = 0; i < AllStatuses.Length; i++)
            {
                string st = AllStatuses[i];
                StackPanel item = new StackPanel();
                item.Orientation = Orientation.Horizontal;
                item.Width = 76;
                item.Margin = new Thickness(0, 0, 0, 5);

                Border dot = new Border();
                dot.Width = 9;
                dot.Height = 9;
                dot.CornerRadius = new CornerRadius(4.5);
                dot.Background = GetStatusBrush(st);
                dot.VerticalAlignment = VerticalAlignment.Center;
                dot.Margin = new Thickness(0, 0, 6, 0);
                item.Children.Add(dot);

                TextBlock lbl = new TextBlock();
                lbl.Text = st;
                lbl.Foreground = CreateBrush("#E2E8F0");
                lbl.FontSize = 11.5;
                item.Children.Add(lbl);

                wrap.Children.Add(item);
            }
            panel.Children.Add(wrap);

            box.Child = panel;
            return box;
        }

        private Border BuildToolbar()
        {
            Border bar = new Border();
            bar.Background = Brushes.White;
            bar.BorderBrush = CreateBrush("#DCE2EC");
            bar.BorderThickness = new Thickness(0, 0, 0, 1);
            bar.Padding = new Thickness(18, 10, 18, 10);

            StackPanel dock = new StackPanel();
            WrapPanel viewControls = new WrapPanel();

            _headerTitleText = new TextBlock();
            _headerTitleText.FontSize = 16;
            _headerTitleText.FontWeight = FontWeights.Bold;
            _headerTitleText.Foreground = CreateBrush("#1E293B");
            _headerTitleText.VerticalAlignment = VerticalAlignment.Center;
            _headerTitleText.Margin = new Thickness(0, 0, 16, 0);
            viewControls.Children.Add(_headerTitleText);

            _dateBarPanel = BuildDateControls();
            viewControls.Children.Add(_dateBarPanel);
            dock.Children.Add(viewControls);

            WrapPanel rightControls = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            _workControls = rightControls;

            TextBlock projLbl = new TextBlock();
            projLbl.Text = "项目:";
            projLbl.Foreground = CreateBrush("#475569");
            projLbl.VerticalAlignment = VerticalAlignment.Center;
            projLbl.Margin = new Thickness(0, 0, 6, 0);
            rightControls.Children.Add(projLbl);

            _projectCombo = new ComboBox();
            AutomationProperties.SetName(_projectCombo, "项目筛选");
            _projectCombo.Width = 148;
            _projectCombo.Height = 30;
            _projectCombo.Margin = new Thickness(0, 0, 10, 0);
            _projectCombo.VerticalContentAlignment = VerticalAlignment.Center;
            _projectCombo.Items.Add("全部项目");
            _projectCombo.SelectedIndex = 0;
            _projectCombo.SelectionChanged += OnFilterChanged;
            rightControls.Children.Add(_projectCombo);

            StackPanel searchGroup = new StackPanel { Orientation = Orientation.Horizontal };
            Label searchLbl = new Label();
            searchLbl.Content = "搜索 (Ctrl+F)";
            searchLbl.Foreground = CreateBrush("#475569");
            searchLbl.VerticalAlignment = VerticalAlignment.Center;
            searchLbl.Padding = new Thickness(0, 0, 6, 0);
            searchGroup.Children.Add(searchLbl);

            _searchBox = new TextBox();
            searchLbl.Target = _searchBox;
            AutomationProperties.SetName(_searchBox, "搜索工作");
            AutomationProperties.SetAcceleratorKey(_searchBox, "Ctrl+F");
            _searchBox.Width = 165;
            _searchBox.Height = 30;
            _searchBox.Padding = new Thickness(6, 4, 6, 4);
            _searchBox.VerticalContentAlignment = VerticalAlignment.Center;
            _searchBox.BorderBrush = CreateBrush("#CBD5E1");
            _searchBox.Margin = new Thickness(0, 0, 6, 0);
            _searchBox.ToolTip = "按 Ctrl+F 聚焦并选中搜索词。可搜索标题、项目、下一步、阻塞、备注或来源。";
            ToolTipService.SetShowsToolTipOnKeyboardFocus(_searchBox, false);
            AutomationProperties.SetHelpText(_searchBox, (string)_searchBox.ToolTip);
            _searchBox.TextChanged += OnFilterChanged;
            searchGroup.Children.Add(_searchBox);
            rightControls.Children.Add(searchGroup);

            _clearAllFiltersBtn = MakeActionButton("清除全部筛选", "#F1F5F9", "#334155", "#CBD5E1");
            _clearAllFiltersBtn.Margin = new Thickness(0, 0, 12, 0);
            _clearAllFiltersBtn.IsEnabled = false;
            _clearAllFiltersBtn.ToolTip = "清除当前工作视图的筛选，保留所选日期";
            AutomationProperties.SetName(_clearAllFiltersBtn, "清除全部筛选");
            _clearAllFiltersBtn.Click += OnClearAllFiltersClick;
            rightControls.Children.Add(_clearAllFiltersBtn);

            Button importBtn = MakeActionButton("导入 JSON/JSONL", "#FFFFFF", "#1E293B", "#94A3B8");
            importBtn.Margin = new Thickness(0, 0, 8, 0);
            importBtn.Click += OnImportClick;
            rightControls.Children.Add(importBtn);

            dock.Children.Add(rightControls);

            var layout = new DockPanel();
            var settings = BuildSettingsButton();
            settings.Margin = new Thickness(12, 0, 0, 0);
            DockPanel.SetDock(settings, Dock.Right);
            layout.Children.Add(settings);
            layout.Children.Add(dock);
            bar.Child = layout;
            return bar;
        }

        private StackPanel BuildDateControls()
        {
            StackPanel panel = new StackPanel();
            panel.Orientation = Orientation.Horizontal;
            panel.VerticalAlignment = VerticalAlignment.Center;
            panel.Margin = new Thickness(0, 0, 12, 0);

            Button prevBtn = MakeActionButton("◀ 前一天", "#F8FAFC", "#334155", "#CBD5E1");
            prevBtn.Margin = new Thickness(0, 0, 4, 0);
            prevBtn.Click += delegate { ChangeHistoryDate(_selectedDate.AddDays(-1)); };
            panel.Children.Add(prevBtn);

            _datePicker = new DatePicker();
            AutomationProperties.SetName(_datePicker, "回查日期");
            _datePicker.Width = 126;
            _datePicker.Height = 30;
            _datePicker.SelectedDate = _selectedDate;
            _datePicker.VerticalContentAlignment = VerticalAlignment.Center;
            _datePicker.Margin = new Thickness(0, 0, 4, 0);
            _datePicker.SelectedDateChanged += OnDatePickerChanged;
            panel.Children.Add(_datePicker);

            Button nextBtn = MakeActionButton("后一天 ▶", "#F8FAFC", "#334155", "#CBD5E1");
            nextBtn.Margin = new Thickness(0, 0, 4, 0);
            nextBtn.Click += delegate { ChangeHistoryDate(_selectedDate.AddDays(1)); };
            panel.Children.Add(nextBtn);

            Button todayBtn = MakeActionButton("回到今日", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            todayBtn.Click += delegate { ChangeHistoryDate(_services.Today.Date); };
            panel.Children.Add(todayBtn);

            return panel;
        }

        private Border BuildBanner()
        {
            Border banner = new Border();
            banner.Visibility = Visibility.Collapsed;
            banner.Padding = new Thickness(16, 8, 16, 8);
            banner.BorderThickness = new Thickness(0, 0, 0, 1);

            DockPanel dock = new DockPanel();
            Button closeBtn = new Button();
            closeBtn.Content = "关闭";
            closeBtn.Background = Brushes.Transparent;
            closeBtn.BorderThickness = new Thickness(0);
            closeBtn.Cursor = Cursors.Hand;
            closeBtn.FontWeight = FontWeights.SemiBold;
            closeBtn.Click += delegate { _bannerBorder.Visibility = Visibility.Collapsed; };
            DockPanel.SetDock(closeBtn, Dock.Right);
            dock.Children.Add(closeBtn);

            _bannerText = new TextBlock();
            _bannerText.TextWrapping = TextWrapping.Wrap;
            _bannerText.VerticalAlignment = VerticalAlignment.Center;
            dock.Children.Add(_bannerText);

            banner.Child = dock;
            return banner;
        }

        private void SwitchView(int viewIndex)
        {
            if (_currentView == 3 && viewIndex != 3)
            {
                _expandedReplyBodies.Clear();
                _conversationRepliesScroll = null;
            }
            if (viewIndex != 3) _followWorkId = null;
            _currentView = viewIndex;
            _headerTitleText.Text = NavLabels[viewIndex];
            _dateBarPanel.Visibility = (viewIndex == 2) ? Visibility.Visible : Visibility.Collapsed;
            _workControls.Visibility = viewIndex == 3 || viewIndex == FileHistoryView || viewIndex == WorkAssistantView || viewIndex == DotChatView
                ? Visibility.Collapsed : Visibility.Visible;

            int sidebarSelection = viewIndex == 3 && _followWorkId != null ? _followReturnView : viewIndex;
            foreach (int i in SidebarViews)
            {
                bool active = (i == sidebarSelection);
                _navButtons[i].Tag = active;
                AutomationProperties.SetItemStatus(_navButtons[i], active ? "当前视图" : "");
                _navButtons[i].Background = active ? CreateBrush("#2563EB") : Brushes.Transparent;
                _navButtons[i].Foreground = active ? Brushes.White : CreateBrush("#CBD5E1");
                _navButtons[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
            bool assistantActive = sidebarSelection == WorkAssistantView;
            _workAssistantNavigation.Tag = assistantActive;
            _workAssistantNavigation.Background = assistantActive ? CreateBrush("#2563EB") : Brushes.Transparent;
            _workAssistantNavigation.Foreground = assistantActive ? Brushes.White : CreateBrush("#CBD5E1");
            _workAssistantNavigation.FontWeight = assistantActive ? FontWeights.SemiBold : FontWeights.Normal;
            AutomationProperties.SetItemStatus(_workAssistantNavigation, assistantActive ? "当前视图" : "");
            SetDotChatSelected(sidebarSelection == DotChatView);

            if (viewIndex == 2)
            {
                _updatingFilters = true;
                _datePicker.SelectedDate = _selectedDate;
                _updatingFilters = false;
            }

            RefreshView();
        }

        private void ChangeHistoryDate(DateTime date)
        {
            _selectedDate = date.Date;
            _updatingFilters = true;
            _datePicker.SelectedDate = _selectedDate;
            _updatingFilters = false;
            if (_currentView == 2)
            {
                RefreshView();
            }
        }

        private void OnDatePickerChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingFilters) return;
            if (_datePicker.SelectedDate.HasValue)
            {
                _selectedDate = _datePicker.SelectedDate.Value.Date;
                if (_currentView == 2)
                {
                    RefreshView();
                }
            }
        }

        private void OnFilterChanged(object sender, EventArgs e)
        {
            if (_updatingFilters) return;
            if (sender == _searchBox)
            {
                if (_searchRenderTimer == null)
                {
                    _searchRenderTimer = new DispatcherTimer(DispatcherPriority.Background) {
                        Interval = TimeSpan.FromMilliseconds(150)
                    };
                    _searchRenderTimer.Tick += delegate {
                        _searchRenderTimer.Stop();
                        if (_searchBox.IsVisible) RenderCurrentSummary();
                    };
                }
                _searchRenderTimer.Stop();
                _searchRenderTimer.Start();
                return;
            }
            RenderCurrentSummary();
        }

        private void OnFocusSearchCanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            if (_currentView == FileHistoryView)
            {
                e.CanExecute = IsActive && _fileHistorySearch != null && !_fileHistoryDay.IsDropDownOpen &&
                    !_fileHistoryWork.IsDropDownOpen && !_fileHistoryDirection.IsDropDownOpen;
                return;
            }
            e.CanExecute = IsActive && _currentView != 3 && _searchBox.IsVisible && _searchBox.IsEnabled
                && !_projectCombo.IsDropDownOpen && !_datePicker.IsDropDownOpen
                && (_workSortCombo == null || !_workSortCombo.IsDropDownOpen);
        }

        private void OnFocusSearchExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            var search = _currentView == FileHistoryView ? _fileHistorySearch : _searchBox;
            if (search.Focus())
            {
                search.SelectAll();
                e.Handled = true;
            }
        }

        private void OnClearAllFiltersClick(object sender, RoutedEventArgs e)
        {
            if (_currentView == 3) return;
            ResetWorkSearch();
            if (_currentView == 2) _historyStatusFilter = null;
            else { _statusFilter = null; _workFilterFromBadge = false; }
            RenderCurrentSummary();
        }

        private void ResetWorkSearch()
        {
            _updatingFilters = true;
            try
            {
                _projectCombo.SelectedIndex = 0;
                _searchBox.Clear();
            }
            finally
            {
                _updatingFilters = false;
            }

        }

        private void OnImportClick(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dialog = new OpenFileDialog();
            dialog.Title = "选择工作记录文件 (JSON / JSONL)";
            dialog.Filter = "JSON / JSONL 文件 (*.json;*.jsonl)|*.json;*.jsonl|所有文件 (*.*)|*.*";
            dialog.Multiselect = false;

            if (dialog.ShowDialog(this) == true)
            {
                try
                {
                    ImportResult res = _services.Import(dialog.FileName);
                    int added = res != null ? res.Added : 0;
                    int skipped = res != null ? res.Skipped : 0;
                    ShowBanner(
                        string.Format("导入完成：新增 {0} 条，跳过 {1} 条。", added, skipped),
                        false);
                    RefreshView();
                }
                catch (Exception ex)
                {
                    ShowBanner("导入失败：" + ex.Message, true);
                }
            }
        }

        protected void RefreshView() { RefreshDataView(false); }

        private void RefreshDataView(bool preserveBoardScroll)
        {
            if (_searchRenderTimer != null) _searchRenderTimer.Stop();
            _viewRefreshVersion++;
            _conversationRefreshDeferred = false;
            if (_currentView != 3 || _followWorkId == null) PlacePrimaryComposer(_handoffComposerHost);
            primaryComposer.Frame.Visibility = _currentView == 3 && _followWorkId != null ? Visibility.Visible : Visibility.Collapsed;
            _refreshFeedbackSelection = null;
            CheckQueuedSharedDraft(primaryComposer);
            RefreshNavBadges();
            if (_currentView == DotChatView)
            {
                ShowDotChat();
                return;
            }
            if (_currentView == WorkAssistantView)
            {
                ShowWorkAssistantChat();
                return;
            }
            if (_currentView == FileHistoryView)
            {
                RefreshFileHistory();
                return;
            }
            if (_currentView == 3)
            {
                try
                {
                    _headerTitleText.Text = _followWorkId != null ? "工作跟进" : _showHandoffHistory ? "交接记录" : "待处理";
                    if (_followWorkId != null) _services.RefreshConversationActivity();
                    _contentHost.Content = _followWorkId == null ? BuildRequestsView(preserveBoardScroll) : BuildWorkFollowup(_followWorkId);
                    if (primaryComposer.Recipient == "Gemini" && primaryComposer.WebTarget == null && primaryComposer.Work != null)
                        SyncComposerAttachmentSharing(primaryComposer);
                    SyncComposerSend(primaryComposer);
                }
                catch (Exception ex) { ShowBanner("读取交接队列失败：" + ex.Message, true); }
                return;
            }
            DateTime queryDate = (_currentView == 2) ? _selectedDate : _services.Today.Date;
            try
            {
                _currentSummary = _services.Read(queryDate);
                if (_currentView != 2) _services.RefreshConversationActivity();
            }
            catch (Exception ex)
            {
                ShowBanner("读取工作数据失败：" + ex.Message, true);
                return;
            }

            SyncProjectOptions(_currentSummary);
            RenderSummary(preserveBoardScroll && _currentView == 1 ? _summaryScroll : null);
        }

        private void SyncProjectOptions(WorkSummary summary)
        {
            string previousSelection = GetSelectedProject();
            HashSet<string> projectSet = new HashSet<string>(StringComparer.Ordinal);

            if (summary != null)
            {
                CollectProjects(summary.Work, projectSet);
                CollectProjects(summary.Changes, projectSet);
            }
            if (!string.IsNullOrEmpty(previousSelection))
            {
                projectSet.Add(previousSelection);
            }

            List<string> sortedProjects = new List<string>(projectSet);
            sortedProjects.Sort(StringComparer.Ordinal);

            _updatingFilters = true;
            _projectCombo.Items.Clear();
            _projectCombo.Items.Add("全部项目");
            int targetIndex = 0;
            for (int i = 0; i < sortedProjects.Count; i++)
            {
                _projectCombo.Items.Add(sortedProjects[i]);
                if (string.Equals(sortedProjects[i], previousSelection, StringComparison.Ordinal))
                {
                    targetIndex = i + 1;
                }
            }
            _projectCombo.SelectedIndex = targetIndex;
            _updatingFilters = false;
        }

        private static void CollectProjects(List<WorkEvent> list, HashSet<string> target)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                WorkEvent item = list[i];
                if (item != null && !string.IsNullOrWhiteSpace(item.Project))
                {
                    target.Add(item.Project.Trim());
                }
            }
        }

        private ScrollViewer _summaryScroll;

        private void RenderCurrentSummary() { RenderSummary(null); }

        private void RenderSummary(ScrollViewer previous)
        {
            if (_searchRenderTimer != null) _searchRenderTimer.Stop();
            string projectFilter = GetSelectedProject();
            string searchFilter = (_searchBox.Text ?? string.Empty).Trim();
            double offset = previous == null ? 0 : previous.VerticalOffset;
            _contentHost.Content = BuildContent(_currentSummary, projectFilter, searchFilter, _currentView, out _summaryScroll);
            if (offset > 0) _summaryScroll.ScrollToVerticalOffset(offset);
            bool hasVisibleStatus = _currentView == 2 ? _historyStatusFilter != null : _statusFilter != null;
            _clearAllFiltersBtn.IsEnabled = !string.IsNullOrEmpty(projectFilter) || searchFilter.Length > 0 || hasVisibleStatus;
        }

        private string GetSelectedProject()
        {
            if (_projectCombo == null || _projectCombo.SelectedIndex <= 0 || _projectCombo.SelectedItem == null)
            {
                return null;
            }
            return _projectCombo.SelectedItem.ToString();
        }

        protected void ShowBanner(string message, bool isError)
        {
            _bannerText.Text = message ?? string.Empty;
            if (isError)
            {
                _bannerBorder.Background = CreateBrush("#FEF2F2");
                _bannerBorder.BorderBrush = CreateBrush("#FECACA");
                _bannerText.Foreground = CreateBrush("#B91C1C");
            }
            else
            {
                _bannerBorder.Background = CreateBrush("#ECFDF5");
                _bannerBorder.BorderBrush = CreateBrush("#A7F3D0");
                _bannerText.Foreground = CreateBrush("#065F46");
            }
            _bannerBorder.Visibility = Visibility.Visible;
        }

        protected static SolidColorBrush CreateBrush(string hex)
        {
            SolidColorBrush brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
            if (brush != null && brush.CanFreeze) brush.Freeze();
            return brush;
        }

        protected static SolidColorBrush GetStatusBrush(string status)
        {
            switch (status)
            {
                case "未开始": return CreateBrush("#64748B");
                case "进行中": return CreateBrush("#2563EB");
                case "待确认": return CreateBrush("#D97706");
                case "受阻": return CreateBrush("#DC2626");
                case "完成": return CreateBrush("#16A34A");
                case "暂停": return CreateBrush("#7C3AED");
                default: return CreateBrush("#475569");
            }
        }

        protected static SolidColorBrush GetStatusBgBrush(string status)
        {
            switch (status)
            {
                case "未开始": return CreateBrush("#F1F5F9");
                case "进行中": return CreateBrush("#EFF6FF");
                case "待确认": return CreateBrush("#FFFBEB");
                case "受阻": return CreateBrush("#FEF2F2");
                case "完成": return CreateBrush("#F0FDF4");
                case "暂停": return CreateBrush("#F5F3FF");
                default: return CreateBrush("#F8FAFC");
            }
        }

        protected static Button MakeActionButton(string text, string bgHex, string fgHex, string borderHex)
        {
            Button btn = new Button();
            btn.Content = text;
            btn.Height = 30;
            btn.Padding = new Thickness(11, 0, 11, 0);
            btn.Background = CreateBrush(bgHex);
            btn.Foreground = CreateBrush(fgHex);
            btn.BorderBrush = CreateBrush(borderHex == "#CBD5E1" ? "#D5DFEB" : borderHex);
            btn.BorderThickness = new Thickness(1);
            btn.Cursor = Cursors.Hand;
            return btn;
        }

    }
}
