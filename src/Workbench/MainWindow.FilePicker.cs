using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private bool _loadingAttachmentPicker;

        private sealed class FilePickSelection : INotifyPropertyChanged
        {
            private bool selected;
            public bool Selected
            {
                get { return selected; }
                set
                {
                    if (selected == value) return;
                    selected = value;
                    var changed = PropertyChanged;
                    if (changed != null) changed(this, new PropertyChangedEventArgs("Selected"));
                }
            }
            public event PropertyChangedEventHandler PropertyChanged;
        }

        private sealed class FilePickRow
        {
            public FileHistoryEntry File { get; set; }
            public FilePickSelection Selection { get; set; }
            public bool CanSelect { get; set; }
            public string Detail { get; set; }
        }

        private void ShowHistoryAttachmentPicker(ComposerState composer, List<FileHistoryEntry> files, Dictionary<string, FileHistoryChoice> works)
        {
            var dialog = new Window { Owner = this, Title = "从文件记录选择", Width = 790, Height = 535, MinWidth = 520,
                MinHeight = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily, FontSize = FontSize,
                Background = CreateBrush("#F7F9FC") };
            var layout = new DockPanel { Margin = new Thickness(22, 17, 22, 17) };
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 15) };
            var local = FilePanelButton("从本机选择…", false);
            DockPanel.SetDock(local, Dock.Right);
            top.Children.Add(local);
            var title = FollowCompact("从文件记录选择", 19, "#0F172A");
            title.FontWeight = FontWeights.SemiBold;
            title.VerticalAlignment = VerticalAlignment.Center;
            top.Children.Add(title);
            DockPanel.SetDock(top, Dock.Top);
            layout.Children.Add(top);

            var filters = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            var work = new ComboBox { Width = 190, Height = 32, MaxDropDownHeight = 280 };
            var day = new ComboBox { Width = 110, Height = 32 };
            var format = new ComboBox { Width = 100, Height = 32, MaxDropDownHeight = 280 };
            var search = new TextBox { Width = 148, Height = 32, Padding = new Thickness(7, 5, 7, 4) };
            AutomationProperties.SetName(work, "选择文件的工作");
            AutomationProperties.SetName(day, "选择文件的日期");
            AutomationProperties.SetName(format, "选择文件格式");
            AutomationProperties.SetName(search, "搜索可添加的文件");
            var workIds = new HashSet<string>(files.SelectMany(row => new[] { row.FirstWorkId, row.SecondWorkId }), StringComparer.Ordinal);
            SetFileChoices(work, "全部工作", works.Values.Where(item => workIds.Contains(item.Key)).OrderBy(item => item.Label));
            SetFileChoices(day, "全部日期", files.Select(row => row.Day).Distinct().Select(date => new FileHistoryChoice { Key = date, Label = date }));
            SetFileChoices(format, "全部格式", files.Select(row => row.FileType).Distinct().OrderBy(type => type, StringComparer.Ordinal)
                .Select(type => new FileHistoryChoice { Key = type, Label = type == "文件" ? "其他文件" : type }));
            filters.Children.Add(FileFilterField("来源工作", work));
            filters.Children.Add(FileFilterField("日期", day));
            filters.Children.Add(FileFilterField("格式", format));
            filters.Children.Add(FileFilterField("搜索", search));
            var onlySelected = new CheckBox { Content = "只看已选记录", Margin = new Thickness(0, 5, 6, 6),
                VerticalContentAlignment = VerticalAlignment.Center };
            filters.Children.Add(onlySelected);
            DockPanel.SetDock(filters, Dock.Top);
            layout.Children.Add(filters);

            var footer = new DockPanel { Margin = new Thickness(0, 13, 0, 0) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = FilePanelButton("取消", false);
            cancel.IsCancel = true;
            var add = FilePanelButton("添加所选文件", true);
            add.Margin = new Thickness(8, 0, 0, 0);
            add.Click += delegate { dialog.DialogResult = true; };
            actions.Children.Add(cancel);
            actions.Children.Add(add);
            DockPanel.SetDock(actions, Dock.Right);
            footer.Children.Add(actions);
            var picked = FollowCompact("", 12, "#475569");
            picked.VerticalAlignment = VerticalAlignment.Center;
            footer.Children.Add(picked);
            DockPanel.SetDock(footer, Dock.Bottom);
            layout.Children.Add(footer);
            var localSummary = FollowCompact("", 12, "#475569");
            localSummary.Margin = new Thickness(0, 8, 0, 0);
            localSummary.TextTrimming = TextTrimming.CharacterEllipsis;
            localSummary.Visibility = Visibility.Collapsed;
            DockPanel.SetDock(localSummary, Dock.Bottom);
            layout.Children.Add(localSummary);

            var selections = new Dictionary<string, FilePickSelection>(StringComparer.OrdinalIgnoreCase);
            var localFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existing = new HashSet<string>(composer.Files.Select(file => file.SourcePath).Where(path => path != null),
                StringComparer.OrdinalIgnoreCase);
            var rows = files.Select(file => {
                FilePickSelection selection;
                if (!selections.TryGetValue(file.Path, out selection))
                    selections.Add(file.Path, selection = new FilePickSelection());
                bool attached = existing.Contains(file.Path);
                return new FilePickRow { File = file, Selection = selection, CanSelect = file.CanAttach && !attached,
                    Detail = file.FileType + "  ·  " + file.Direction + "  ·  " + file.Day + "  ·  " + file.WorkGroup.Label +
                        (attached ? "  ·  已添加" : file.CanAttach ? "" : "  ·  本机缺失") };
            }).ToList();
            var primaryRows = rows.GroupBy(row => row.File.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            Action syncPicked = () => {
                int count = selections.Where(item => item.Value.Selected).Select(item => item.Key)
                    .Union(localFiles, StringComparer.OrdinalIgnoreCase).Count();
                picked.Text = count == 0 ? "未选择文件" : "已选 " + count + " 个文件";
                add.IsEnabled = count > 0;
            };
            local.Click += delegate {
                foreach (string path in ChooseLocalFiles(dialog))
                    if (!existing.Contains(path)) localFiles.Add(path);
                string names = String.Join("、", localFiles.Select(Path.GetFileName));
                localSummary.Text = "本机文件  ·  " + names;
                localSummary.ToolTip = names;
                localSummary.Visibility = localFiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                syncPicked();
            };
            syncPicked();

            var view = new ListCollectionView(rows);
            var list = new ListBox { ItemsSource = view, ItemTemplate = FilePickTemplate(), BorderThickness = new Thickness(0),
                Background = Brushes.White, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            list.ItemContainerStyle = new Style(typeof(ListBoxItem));
            list.ItemContainerStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            list.ItemContainerStyle.Setters.Add(new Setter(UIElement.FocusableProperty, false));
            var container = new FrameworkElementFactory(typeof(ContentPresenter));
            container.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 0, 1));
            list.ItemContainerStyle.Setters.Add(new Setter(Control.TemplateProperty,
                new ControlTemplate(typeof(ListBoxItem)) { VisualTree = container }));
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
            AutomationProperties.SetName(list, "可添加的文件记录列表");
            var content = new Grid();
            content.Children.Add(list);
            var empty = FollowCompact("", 13, "#64748B");
            empty.Margin = new Thickness(15, 16, 10, 0);
            empty.VerticalAlignment = VerticalAlignment.Top;
            content.Children.Add(empty);
            layout.Children.Add(new Border { Child = content, Background = Brushes.White, BorderBrush = CreateBrush(WorkSurfaceOutline),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(CardRadius), Padding = new Thickness(3) });
            Action filter = () => {
                string workId = SelectedFileChoice(work), date = SelectedFileChoice(day), fileType = SelectedFileChoice(format), query = search.Text.Trim();
                view.Filter = item => {
                    var row = (FilePickRow)item;
                    return onlySelected.IsChecked == true ? row.Selection.Selected && ReferenceEquals(primaryRows[row.File.Path], row) :
                        (fileType == null || row.File.FileType == fileType) && MatchesFileHistory(row.File, date, workId, null, query);
                };
                empty.Text = onlySelected.IsChecked == true ? "还没有勾选文件记录。" :
                    files.Count == 0 ? "暂无文件记录。可以从本机选择文件。" : "没有符合筛选条件的文件。";
                empty.Visibility = view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
            };
            day.SelectionChanged += delegate { filter(); };
            work.SelectionChanged += delegate { filter(); };
            format.SelectionChanged += delegate { filter(); };
            search.TextChanged += delegate { filter(); };
            onlySelected.Checked += delegate { filter(); };
            onlySelected.Unchecked += delegate { filter(); };
            foreach (var selection in selections.Values) selection.PropertyChanged += delegate {
                syncPicked();
                if (onlySelected.IsChecked == true) filter();
            };
            filter();
            dialog.Content = layout;
            dialog.Loaded += delegate { search.Focus(); };
            bool? result = dialog.ShowDialog();
            if (result == true)
                AddComposerFiles(composer, rows.Where(row => row.CanSelect && row.Selection.Selected)
                    .Select(row => new RequestFileDraft { Name = row.File.Name, SourcePath = row.File.Path })
                    .Concat(localFiles.Select(path => new RequestFileDraft { Name = Path.GetFileName(path), SourcePath = path }))
                    .GroupBy(file => file.SourcePath, StringComparer.OrdinalIgnoreCase).Select(group => group.First()));
        }

        private static DataTemplate FilePickTemplate()
        {
            var option = new FrameworkElementFactory(typeof(CheckBox));
            option.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new Binding("Selection.Selected") { Mode = BindingMode.TwoWay });
            option.SetBinding(UIElement.IsEnabledProperty, new Binding("CanSelect"));
            option.SetBinding(AutomationProperties.NameProperty, new Binding("File.Name") { StringFormat = "选择 {0}" });
            option.SetValue(FrameworkElement.MarginProperty, new Thickness(13, 0, 11, 0));
            option.SetValue(Control.PaddingProperty, new Thickness(9, 0, 0, 0));
            option.SetValue(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center);
            option.SetValue(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch);
            var details = new FrameworkElementFactory(typeof(StackPanel));
            details.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 8, 0, 8));
            details.AppendChild(FileText("File.Name", "#0F172A", 13, true));
            details.AppendChild(FileText("Detail", "#64748B", 11, false));
            option.AppendChild(details);
            var row = new FrameworkElementFactory(typeof(Border));
            row.SetValue(Border.BorderBrushProperty, CreateBrush("#EDF1F6"));
            row.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 0, 1));
            row.AppendChild(option);
            return new DataTemplate { VisualTree = row };
        }

        private static Button FilePanelButton(string label, bool primary)
        {
            return new Button { Content = label, Height = 33, Padding = new Thickness(12, 0, 12, 0),
                BorderThickness = new Thickness(1), Background = CreateBrush(primary ? "#2563EB" : "#FFFFFF"),
                BorderBrush = CreateBrush(primary ? "#2563EB" : "#D2DCE8"), Foreground = CreateBrush(primary ? "#FFFFFF" : "#334155") };
        }
    }
}
