using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
        private WrapPanel _workControls;
        private DateTime _selectedDate;
        private WorkSummary _currentSummary;
        private bool _updatingFilters;
        private Button _clearAllFiltersBtn;

        private Button[] _navButtons;
        private TextBlock _headerTitleText;
        private StackPanel _dateBarPanel;
        private DatePicker _datePicker;
        private ComboBox _projectCombo;
        private TextBox _searchBox;
        private Border _bannerBorder;
        private TextBlock _bannerText;
        private ContentControl _contentHost;

        public MainWindow(AppServices services)
        {
            if (services == null) throw new ArgumentNullException("services");
            _services = services;
            _dispatch = services.Dispatch;
            _currentView = 0;
            _selectedDate = _services.Today.Date;

            Title = "离线日常工作台";
            Width = 1220;
            Height = 780;
            MinWidth = 960;
            MinHeight = 620;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = CreateBrush("#F4F6F9");
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
            FontSize = 13;

            BuildShell();
            CommandBindings.Add(new CommandBinding(FocusSearchCommand, OnFocusSearchExecuted, OnFocusSearchCanExecute));

            _services.Changed += OnServicesChanged;
            Closed += OnWindowClosed;

            SwitchView(0);
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            _services.Changed -= OnServicesChanged;
        }

        private void OnServicesChanged(object sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(RefreshView));
                return;
            }
            RefreshView();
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

            _handoffComposer = BuildHandoffComposer();
            DockPanel.SetDock(_handoffComposer, Dock.Bottom);
            rightPane.Children.Add(_handoffComposer);

            _contentHost = new ContentControl();
            _contentHost.Focusable = false;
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

            TextBlock brandSub = new TextBlock();
            brandSub.Text = "状态追踪与按日回查";
            brandSub.Foreground = CreateBrush("#8E9BAE");
            brandSub.FontSize = 11.5;
            brandSub.Margin = new Thickness(0, 4, 0, 0);
            topBrand.Children.Add(brandSub);

            DockPanel.SetDock(topBrand, Dock.Top);
            dock.Children.Add(topBrand);

            Border legendBox = BuildStatusLegend();
            DockPanel.SetDock(legendBox, Dock.Bottom);
            dock.Children.Add(legendBox);

            StackPanel navList = new StackPanel();
            string[] navLabels = new string[] { "今日总览", "项目看板", "日期历史", "要求交接", "文件记录" };
            ControlTemplate navTemplate = CreateSidebarButtonTemplate();
            _navButtons = new Button[navLabels.Length];
            for (int i = 0; i < navLabels.Length; i++)
            {
                int idx = i;
                Button btn = new Button();
                btn.Content = navLabels[i];
                btn.Template = navTemplate;
                btn.FocusVisualStyle = null;
                btn.Tag = false;
                btn.Height = 38;
                btn.Margin = new Thickness(0, 0, 0, 6);
                btn.Padding = new Thickness(12, 0, 12, 0);
                btn.HorizontalContentAlignment = HorizontalAlignment.Left;
                btn.BorderThickness = new Thickness(0);
                btn.Cursor = Cursors.Hand;
                btn.FontSize = 13.5;
                btn.Click += delegate { _followWorkId = null; SwitchView(idx); };
                _navButtons[i] = btn;
                navList.Children.Add(btn);
            }
            dock.Children.Add(navList);

            side.Child = dock;
            return side;
        }

        private ControlTemplate CreateSidebarButtonTemplate()
        {
            ControlTemplate template = new ControlTemplate(typeof(Button));

            FrameworkElementFactory borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.Name = "RootBorder";
            borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            borderFactory.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(2));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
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

            TextBlock dirText = new TextBlock();
            dirText.Text = "目录: " + (_services.DataDirectory ?? "");
            dirText.Foreground = CreateBrush("#7C8B9E");
            dirText.FontSize = 10.5;
            dirText.TextWrapping = TextWrapping.Wrap;
            dirText.Margin = new Thickness(0, 6, 0, 0);
            panel.Children.Add(dirText);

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

            var exportBtn = MakeActionButton("导出", "#FFFFFF", "#1E293B", "#94A3B8");
            exportBtn.Margin = new Thickness(0, 0, 8, 0);
            exportBtn.Click += delegate { ExportWorkLog(); };
            rightControls.Children.Add(exportBtn);

            Button newBtn = MakeActionButton("+ 新建工作", "#2563EB", "#FFFFFF", "#2563EB");
            newBtn.FontWeight = FontWeights.SemiBold;
            newBtn.Click += delegate { EditWork(null); };
            rightControls.Children.Add(newBtn);

            dock.Children.Add(rightControls);

            bar.Child = dock;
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
            if (viewIndex != 3) _followWorkId = null;
            _currentView = viewIndex;
            _headerTitleText.Text = (string)_navButtons[viewIndex].Content;
            _dateBarPanel.Visibility = (viewIndex == 2) ? Visibility.Visible : Visibility.Collapsed;
            _workControls.Visibility = viewIndex >= 3 ? Visibility.Collapsed : Visibility.Visible;
            _handoffComposer.Visibility = viewIndex == 3 ? Visibility.Visible : Visibility.Collapsed;

            for (int i = 0; i < _navButtons.Length; i++)
            {
                bool active = (i == viewIndex);
                _navButtons[i].Tag = active;
                AutomationProperties.SetItemStatus(_navButtons[i], active ? "当前视图" : "");
                _navButtons[i].Background = active ? CreateBrush("#2563EB") : Brushes.Transparent;
                _navButtons[i].Foreground = active ? Brushes.White : CreateBrush("#CBD5E1");
                _navButtons[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }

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
            RenderCurrentSummary();
        }

        private void OnFocusSearchCanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = IsActive && _currentView < 3 && _searchBox.IsVisible && _searchBox.IsEnabled
                && !_projectCombo.IsDropDownOpen && !_datePicker.IsDropDownOpen
                && (_workSortCombo == null || !_workSortCombo.IsDropDownOpen);
        }

        private void OnFocusSearchExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            if (_searchBox.Focus())
            {
                _searchBox.SelectAll();
                e.Handled = true;
            }
        }

        private void OnClearAllFiltersClick(object sender, RoutedEventArgs e)
        {
            if (_currentView >= 3) return;

            _updatingFilters = true;
            try
            {
                _projectCombo.SelectedIndex = 0;
                _searchBox.Clear();
                if (_currentView == 0 || _currentView == 1) _statusFilter = null;
            }
            finally
            {
                _updatingFilters = false;
            }

            RenderCurrentSummary();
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

        protected void RefreshView()
        {
            if (_currentView == 4)
            {
                try { _contentHost.Content = BuildMaterialsView(); }
                catch (Exception error) { ShowBanner("读取文件记录失败：" + error.Message, true); }
                return;
            }
            if (_currentView == 3)
            {
                try
                {
                    _headerTitleText.Text = _followWorkId == null ? "要求交接" : "工作跟进";
                    var oldFollow = _contentHost.Content as ScrollViewer;
                    var newView = _followWorkId == null ? BuildRequestsView() : BuildWorkFollowup(_followWorkId);
                    _contentHost.Content = newView;
                    var newFollow = newView as ScrollViewer;
                    if (newFollow != null && oldFollow != null && _followWorkId != null && Equals(oldFollow.Tag, _followWorkId))
                        newFollow.ScrollToVerticalOffset(oldFollow.VerticalOffset);
                    SyncFollowContextPreview();
                    SyncHandoffSend();
                }
                catch (Exception ex) { ShowBanner("读取交接队列失败：" + ex.Message, true); }
                return;
            }
            DateTime queryDate = (_currentView == 2) ? _selectedDate : _services.Today.Date;
            try
            {
                _currentSummary = _services.Read(queryDate);
            }
            catch (Exception ex)
            {
                ShowBanner("读取工作数据失败：" + ex.Message, true);
                return;
            }

            SyncProjectOptions(_currentSummary);
            RenderCurrentSummary();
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

        private void RenderCurrentSummary()
        {
            string projectFilter = GetSelectedProject();
            string searchFilter = (_searchBox.Text ?? string.Empty).Trim();
            _contentHost.Content = BuildContent(_currentSummary, projectFilter, searchFilter, _currentView);
            bool hasVisibleStatus = (_currentView == 0 || _currentView == 1) && !string.IsNullOrEmpty(_statusFilter);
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
            btn.BorderBrush = CreateBrush(borderHex);
            btn.BorderThickness = new Thickness(1);
            btn.Cursor = Cursors.Hand;
            return btn;
        }

    }
}
