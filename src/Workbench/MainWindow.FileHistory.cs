using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private const string RequestFileDirection = "请求附件";
        private const string ResultFileDirection = "返回文件";
        private const string WorkFileDirection = "工作资料";
        private ComboBox _fileHistoryDay, _fileHistoryWork, _fileHistoryDirection, _fileHistoryFormat;
        private TextBox _fileHistorySearch;
        private TextBlock _fileHistoryCount, _fileHistoryEmpty, _fileHistoryFilterSummary, _fileHistoryEmptyHint;
        private Button _fileHistoryReset, _fileHistoryEmptyReset;
        private StackPanel _fileHistoryEmptyPanel;
        private DataGrid _fileHistoryGrid;
        private DockPanel _fileHistoryPage;
        private ListCollectionView _fileHistoryRows;
        private bool _syncingFileHistory;
        private bool _fileHistoryRefreshRequested;
        private Task _fileHistoryRefresh;

        private sealed class FileHistoryChoice
        {
            public string Key { get; set; }
            public string Label { get; set; }
            public override string ToString() { return Label; }
        }

        private sealed class FileHistoryEntry
        {
            public string Name { get; set; }
            public string DisplayName { get; set; }
            public string Direction { get; set; }
            public string Source { get; set; }
            public string RecordedAt { get; set; }
            public string FirstWorkId { get; set; }
            public string SecondWorkId { get; set; }
            public FileHistoryChoice WorkGroup { get; set; }
            public string Path { get; set; }
            public string Directory { get; set; }
            public bool CanOpen { get; set; }
            public bool CanAttach { get; set; }
            public bool CanLocate { get; set; }
            public string MessageWork { get; set; }
            public string MessageId { get; set; }
            public bool CanNavigate { get { return MessageId != null && MessageWork != null; } }
            public string Availability { get; set; }
            public string StatusLabel { get { return Availability; } }
            public string Details { get { return Source + "  ·  " + Time; } }
            public string FileType
            {
                get
                {
                    var ext = System.IO.Path.GetExtension(Name).TrimStart('.');
                    return ext.Length == 0 || ext.Length > 12 ? "文件" : ext.ToUpperInvariant();
                }
            }
            public string Day { get { return RecordedAt.Substring(0, 10); } }
            public string Time { get { return RecordedAt.Substring(11, 5); } }
        }

        private List<FileHistoryEntry> ReadFileHistory(out Dictionary<string, FileHistoryChoice> works)
        {
            var summary = _services.Read(_services.Today);
            works = summary.Work.ToDictionary(work => work.WorkId,
                work => new FileHistoryChoice { Key = work.WorkId, Label = work.Project + " / " + work.Title }, StringComparer.Ordinal);
            works.Add("", new FileHistoryChoice { Key = "", Label = "未关联工作" });
            var rows = new List<FileHistoryEntry>();
            var groups = new Dictionary<string, FileHistoryChoice>(StringComparer.Ordinal);
            var requests = _dispatch.Read();
            var requestsById = requests.ToDictionary(item => item.Id, StringComparer.Ordinal);
            foreach (var request in requests.Where(item => item.Attachments.Count > 0))
                AddRequestFiles(rows, request, _dispatch.AttachmentFolder(request), request.WorkId, null, request.Destination);

            foreach (var ticket in _services.Coordination.ReadFileTickets())
            {
                string partner = ticket.DesignPartner ?? ticket.Request.Destination;
                string attachmentWorkId = ticket.Request.AssistantAction == Coordination.CreateWorkAction &&
                    works.ContainsKey(ticket.Id) ? ticket.Id : ticket.OriginWorkId;
                AddRequestFiles(rows, ticket.Request, ticket.AttachmentDirectory, attachmentWorkId, ticket.OwnerWorkId, partner, ticket.Id);
                foreach (var result in ticket.Events.Where(entry => entry.Status == Coordination.Resolved))
                    AddHistoryResults(rows, ResultPaths(result, includeReply: ticket.Request.AssistantAction != Coordination.CreateWorkAction,
                        author: ticket.IsAssistant ? ticket.DesignPartner ?? "Codex" : null),
                        result, ticket.OriginWorkId, ticket.OwnerWorkId, ticket.Request.Title + " · 协作回传",
                        ticket.IsAssistant ? ticket.Id + ":response" : null);
            }

            foreach (var feedback in _dispatch.ReadFeedback(null))
            {
                RequestItem origin;
                var source = feedback.Next != null && requestsById.TryGetValue(feedback.Next, out origin) &&
                    origin.WorkId == feedback.WorkId ? origin.Title + " · " + feedback.Project : feedback.Project;
                AddHistoryResults(rows, ResultPaths(feedback, RelayResultImage(feedback)), feedback, feedback.WorkId, null, source, feedback.EventId);
            }

            var existingByWork = rows.SelectMany(row => new[] { row.FirstWorkId, row.SecondWorkId }
                .Where(id => id != null).Select(id => new { Id = id, row.Path }))
                .ToLookup(item => item.Id, item => item.Path, StringComparer.Ordinal);
            foreach (var history in summary.History)
            {
                var known = new HashSet<string>(existingByWork[history.Key], StringComparer.OrdinalIgnoreCase);
                foreach (var entry in history.Value.OrderByDescending(item => item.RecordedAt, StringComparer.Ordinal))
                {
                    var links = new[] { entry.Link, entry.EvidenceLink }.Concat(MilestoneDetail.FromWork(entry).Select(detail => detail.Link));
                    foreach (var path in links.Select(ResultLocalPath).Where(path => path != null && known.Add(path)))
                        rows.Add(CreateFileHistoryEntry(Path.GetFileName(path), path, WorkFileDirection, "工作记录",
                            entry.RecordedAt, history.Key, null));
                }
            }

            var archive = Path.Combine(_services.DataDirectory, "reply-markdown") + Path.DirectorySeparatorChar;
            foreach (var row in rows)
            {
                if (row.Path.StartsWith(archive, StringComparison.OrdinalIgnoreCase) &&
                    row.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                {
                    int marker = row.Name.IndexOf(" 回复 ", StringComparison.Ordinal);
                    if (marker > 0 && ReplyMarkdown.Supports(row.Name.Substring(0, marker)))
                        row.DisplayName = row.Name.Substring(0, marker + 3);
                }
                if (!works.ContainsKey(row.FirstWorkId)) row.FirstWorkId = "";
                if (row.SecondWorkId == row.FirstWorkId || (row.SecondWorkId != null && !works.ContainsKey(row.SecondWorkId)))
                    row.SecondWorkId = null;
                string groupKey = row.FirstWorkId + "|" + row.SecondWorkId;
                FileHistoryChoice group;
                if (!groups.TryGetValue(groupKey, out group))
                {
                    string label = works[row.FirstWorkId].Label;
                    if (row.SecondWorkId != null) label += " ↔ " + works[row.SecondWorkId].Label;
                    groups.Add(groupKey, group = new FileHistoryChoice { Label = label });
                }
                row.WorkGroup = group;
            }
            return rows.OrderByDescending(row => row.RecordedAt, StringComparer.Ordinal).ToList();
        }

        private static void AddRequestFiles(List<FileHistoryEntry> rows, RequestItem request, string folder, string workId, string otherWork, string partner, string ticketId = null)
        {
            foreach (var file in request.Attachments)
            {
                string path = Path.Combine(folder, Path.GetFileName(file.StorageKey));
                rows.Add(CreateFileHistoryEntry(file.Name, path, RequestFileDirection, request.Title + " · " + partner,
                    request.CreatedAt, workId, otherWork, (ticketId ?? request.Id) + ":request"));
            }
        }

        private static void AddHistoryResults(List<FileHistoryEntry> rows, List<string> paths, WorkEvent result, string workId, string otherWork, string source, string messageId)
        {
            for (int i = 0; i < paths.Count; i++)
                rows.Add(CreateFileHistoryEntry(ResultDisplayName(paths[i], i + 1), paths[i], ResultFileDirection, source,
                    result.RecordedAt, workId, otherWork, messageId));
        }

        private static bool IsLocalHistoryPath(string path)
        {
            string root = Path.GetPathRoot(path);
            return root != null && root.Length == 3 && Char.IsLetter(root[0]) && root[1] == ':' &&
                new DriveInfo(root).DriveType != DriveType.Network;
        }

        private static FileHistoryEntry CreateFileHistoryEntry(string name, string path, string direction, string source,
            string recordedAt, string workId, string otherWork, string messageId = null)
        {
            string folder = Path.GetDirectoryName(path);
            bool local = IsLocalHistoryPath(path);
            bool exists = local && File.Exists(path);
            bool canOpen = exists && (IsAttachmentImage(Path.GetExtension(path)) || ResultLocalPath(path) != null);
            return new FileHistoryEntry {
                Name = name, DisplayName = name, Path = path, Directory = folder, Direction = direction, Source = source, RecordedAt = recordedAt,
                FirstWorkId = workId ?? "", SecondWorkId = otherWork, CanOpen = canOpen, CanAttach = exists,
                CanLocate = local && System.IO.Directory.Exists(folder),
                MessageWork = workId, MessageId = messageId,
                Availability = canOpen ? "可用" : exists ? "仅定位" : "本机缺失"
            };
        }

        private void RefreshFileHistory()
        {
            if (_fileHistoryPage == null) BuildFileHistory();
            if (_contentHost.Content != _fileHistoryPage) _contentHost.Content = _fileHistoryPage;
            if (_fileHistoryRows == null) SetFileHistoryEmpty("正在读取文件记录…", "", false);
            _fileHistoryRefreshRequested = true;
            if (_fileHistoryRefresh == null || _fileHistoryRefresh.IsCompleted)
                _fileHistoryRefresh = LoadFileHistoryView();
        }

        private async Task LoadFileHistoryView()
        {
            try
            {
                while (_fileHistoryRefreshRequested && !_windowClosed && _currentView == FileHistoryView)
                {
                    _fileHistoryRefreshRequested = false;
                    var snapshot = await Task.Run(() => LoadFileHistorySnapshot());
                    if (!_windowClosed && _currentView == FileHistoryView && !_fileHistoryRefreshRequested)
                        DisplayFileHistory(snapshot.Item1, snapshot.Item2);
                }
            }
            catch (IOException ex) { if (!_windowClosed && _currentView == FileHistoryView) ShowFileHistoryFailure(ex.Message); }
            catch (UnauthorizedAccessException ex) { if (!_windowClosed && _currentView == FileHistoryView) ShowFileHistoryFailure(ex.Message); }
            catch (InvalidDataException ex) { if (!_windowClosed && _currentView == FileHistoryView) ShowFileHistoryFailure(ex.Message); }
        }

        private Tuple<List<FileHistoryEntry>, Dictionary<string, FileHistoryChoice>> LoadFileHistorySnapshot()
        {
            Dictionary<string, FileHistoryChoice> works;
            var rows = ReadFileHistory(out works);
            return Tuple.Create(rows, works);
        }

        private void ShowFileHistoryFailure(string message)
        {
            if (_fileHistoryRows == null) SetFileHistoryEmpty("暂时无法读取文件记录", "重新打开文件记录页可重试。", false);
            ShowBanner("读取文件记录失败：" + message, true);
        }

        private void DisplayFileHistory(List<FileHistoryEntry> entries, Dictionary<string, FileHistoryChoice> workChoices)
        {
            var linkedWorks = new HashSet<string>(entries.SelectMany(row => new[] { row.FirstWorkId, row.SecondWorkId }), StringComparer.Ordinal);
            var days = entries.Select(item => item.Day).Distinct().Select(day => new FileHistoryChoice { Key = day, Label = day });
            var workOptions = workChoices.Values.Where(item => linkedWorks.Contains(item.Key))
                .OrderBy(item => item.Key == "").ThenBy(item => item.Label, StringComparer.CurrentCulture);
            _syncingFileHistory = true;
            try
            {
                SetFileChoices(_fileHistoryDay, "全部日期", days);
                SetFileChoices(_fileHistoryWork, "全部工作", workOptions);
                SetFileChoices(_fileHistoryFormat, "全部格式", entries.Select(row => row.FileType).Distinct()
                    .OrderBy(format => format, StringComparer.CurrentCulture)
                    .Select(format => new FileHistoryChoice { Key = format, Label = format }));
            }
            finally { _syncingFileHistory = false; }
            _fileHistoryRows = new ListCollectionView(entries);
            _fileHistoryRows.GroupDescriptions.Add(new PropertyGroupDescription("Day"));
            _fileHistoryRows.GroupDescriptions.Add(new PropertyGroupDescription("WorkGroup"));
            ApplyFileHistoryFilter();
            _fileHistoryGrid.ItemsSource = _fileHistoryRows;
        }

        private static void SetFileChoices(ComboBox box, string label, IEnumerable<FileHistoryChoice> choices)
        {
            var previous = SelectedFileChoice(box);
            var options = new[] { new FileHistoryChoice { Label = label } }.Concat(choices).ToList();
            box.ItemsSource = options;
            box.SelectedItem = options.FirstOrDefault(item => item.Key == previous) ?? options[0];
        }

        private static string SelectedFileChoice(ComboBox box)
        {
            var item = box.SelectedItem as FileHistoryChoice;
            return item == null ? null : item.Key;
        }

        private void ApplyFileHistoryFilter()
        {
            if (_syncingFileHistory || _fileHistoryRows == null) return;
            string day = SelectedFileChoice(_fileHistoryDay);
            string work = SelectedFileChoice(_fileHistoryWork);
            string direction = SelectedFileChoice(_fileHistoryDirection);
            string search = _fileHistorySearch.Text.Trim();
            string format = SelectedFileChoice(_fileHistoryFormat);
            _fileHistoryRows.Filter = item => {
                var row = (FileHistoryEntry)item;
                return (format == null || row.FileType == format) && MatchesFileHistory(row, day, work, direction, search);
            };
            int count = _fileHistoryRows.Count;
            int total = ((System.Collections.ICollection)_fileHistoryRows.SourceCollection).Count;
            _fileHistoryCount.Text = count == total ? "共 " + count + " 个文件" : "显示 " + count + " / " + total + " 个文件";
            var active = new List<string>();
            if (day != null) active.Add("日期：" + _fileHistoryDay.SelectedItem);
            if (work != null) active.Add("工作：" + _fileHistoryWork.SelectedItem);
            if (direction != null) active.Add("来源：" + _fileHistoryDirection.SelectedItem);
            if (format != null) active.Add("格式：" + _fileHistoryFormat.SelectedItem);
            if (search.Length != 0) active.Add("搜索：" + search);
            bool filtered = active.Count != 0;
            _fileHistoryReset.IsEnabled = filtered;
            _fileHistoryFilterSummary.Text = filtered ? string.Join("  ·  ", active) : "未设置筛选";
            _fileHistoryFilterSummary.ToolTip = _fileHistoryFilterSummary.Text;
            SetFileHistoryEmpty(total > 0 ? "没有符合条件的文件" : "暂无文件记录",
                total > 0 ? "调整日期、工作、来源或格式，也可以换个关键词。" : "发送附件或收到返回文件后，会在这里保存记录。",
                filtered);
            _fileHistoryEmptyPanel.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _fileHistoryGrid.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private static bool MatchesFileHistory(FileHistoryEntry row, string day, string work, string direction, string query)
        {
            return (day == null || day == row.Day) && (work == null || work == row.FirstWorkId || work == row.SecondWorkId) &&
                (direction == null || direction == row.Direction) && (query.Length == 0 ||
                    row.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    row.Source.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private void BuildFileHistory()
        {
            _fileHistoryPage = new DockPanel { Margin = new Thickness(23, 17, 23, 19) };
            var filter = new WrapPanel { Margin = new Thickness(0, 0, 0, 9) };
            _fileHistoryDay = AddFileFilter(filter, "日期", 125);
            _fileHistoryWork = AddFileFilter(filter, "工作", 177);
            _fileHistoryDirection = AddFileFilter(filter, "来源", 109);
            _fileHistoryFormat = AddFileFilter(filter, "格式", 105);
            SetFileChoices(_fileHistoryDirection, "全部来源", new[] {
                new FileHistoryChoice { Key = RequestFileDirection, Label = RequestFileDirection },
                new FileHistoryChoice { Key = ResultFileDirection, Label = ResultFileDirection },
                new FileHistoryChoice { Key = WorkFileDirection, Label = WorkFileDirection }
            });
            _fileHistorySearch = new TextBox { Width = 156, Height = 33, Padding = new Thickness(7, 5, 7, 4) };
            AutomationProperties.SetName(_fileHistorySearch, "搜索文件");
            AutomationProperties.SetHelpText(_fileHistorySearch, "按 Ctrl+F 聚焦，可搜索文件名或交接事项。");
            _fileHistorySearch.TextChanged += delegate { ApplyFileHistoryFilter(); };
            filter.Children.Add(FileFilterField("搜索", _fileHistorySearch));
            _fileHistoryReset = FilePanelButton("清除筛选", false);
            _fileHistoryReset.Margin = new Thickness(0, 0, 0, 6);
            _fileHistoryReset.IsEnabled = false;
            _fileHistoryReset.Click += delegate { ResetFileHistoryFilters(); };
            filter.Children.Add(_fileHistoryReset);
            DockPanel.SetDock(filter, Dock.Top);
            _fileHistoryPage.Children.Add(filter);

            var filterState = new DockPanel { Margin = new Thickness(1, 0, 0, 9), LastChildFill = true };
            _fileHistoryCount = FollowCompact("", 12, "#334155");
            _fileHistoryCount.Margin = new Thickness(0, 0, 15, 0);
            _fileHistoryCount.FontWeight = FontWeights.SemiBold;
            DockPanel.SetDock(_fileHistoryCount, Dock.Left);
            filterState.Children.Add(_fileHistoryCount);
            _fileHistoryFilterSummary = FollowCompact("未设置筛选", 12, "#475569");
            _fileHistoryFilterSummary.TextTrimming = TextTrimming.CharacterEllipsis;
            AutomationProperties.SetName(_fileHistoryFilterSummary, "当前文件筛选");
            filterState.Children.Add(_fileHistoryFilterSummary);
            DockPanel.SetDock(filterState, Dock.Top);
            _fileHistoryPage.Children.Add(filterState);
            var content = new Grid();
            _fileHistoryPage.Children.Add(new Border { Child = content, Background = Brushes.White, BorderBrush = CreateBrush("#DDE6F0"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(CardRadius), Padding = new Thickness(8, 6, 8, 6) });
            _fileHistoryGrid = CreateFileHistoryGrid();
            _fileHistoryGrid.Visibility = Visibility.Collapsed;
            content.Children.Add(_fileHistoryGrid);
            _fileHistoryEmptyPanel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(18, 42, 18, 18) };
            _fileHistoryEmpty = FollowCompact("", 17, "#27374C");
            _fileHistoryEmpty.FontWeight = FontWeights.SemiBold;
            _fileHistoryEmpty.HorizontalAlignment = HorizontalAlignment.Center;
            _fileHistoryEmptyHint = FollowCompact("", 12, "#64748B");
            _fileHistoryEmptyHint.Margin = new Thickness(0, 8, 0, 10);
            _fileHistoryEmptyHint.TextWrapping = TextWrapping.Wrap;
            _fileHistoryEmptyHint.HorizontalAlignment = HorizontalAlignment.Center;
            _fileHistoryEmptyReset = FilePanelButton("清除全部筛选", false);
            _fileHistoryEmptyReset.HorizontalAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetName(_fileHistoryEmptyReset, "清除筛选以显示文件记录");
            _fileHistoryEmptyReset.Click += delegate { ResetFileHistoryFilters(); };
            _fileHistoryEmptyPanel.Children.Add(_fileHistoryEmpty);
            _fileHistoryEmptyPanel.Children.Add(_fileHistoryEmptyHint);
            _fileHistoryEmptyPanel.Children.Add(_fileHistoryEmptyReset);
            content.Children.Add(_fileHistoryEmptyPanel);
        }

        private void ResetFileHistoryFilters()
        {
            _syncingFileHistory = true;
            try
            {
                _fileHistoryDay.SelectedIndex = _fileHistoryWork.SelectedIndex = _fileHistoryDirection.SelectedIndex = _fileHistoryFormat.SelectedIndex = 0;
                _fileHistorySearch.Clear();
            }
            finally { _syncingFileHistory = false; }
            ApplyFileHistoryFilter();
        }

        private void SetFileHistoryEmpty(string title, string hint, bool offerReset)
        {
            _fileHistoryEmpty.Text = title;
            _fileHistoryEmptyHint.Text = hint;
            _fileHistoryEmptyHint.Visibility = hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            _fileHistoryEmptyReset.Visibility = offerReset ? Visibility.Visible : Visibility.Collapsed;
        }

        private ComboBox AddFileFilter(Panel parent, string label, int width)
        {
            var box = new ComboBox { Width = width, Height = 33, MaxDropDownHeight = 285, IsTextSearchEnabled = true };
            AutomationProperties.SetName(box, "文件记录" + label + "筛选");
            box.SelectionChanged += delegate { ApplyFileHistoryFilter(); };
            parent.Children.Add(FileFilterField(label, box));
            return box;
        }

        private static UIElement FileFilterField(string label, UIElement control)
        {
            var field = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 13, 6) };
            var caption = FollowCompact(label, 12, "#475569");
            caption.Margin = new Thickness(0, 0, 6, 0);
            caption.VerticalAlignment = VerticalAlignment.Center;
            field.Children.Add(caption);
            field.Children.Add(control);
            return field;
        }

        private DataGrid CreateFileHistoryGrid()
        {
            var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
                CanUserDeleteRows = false, CanUserReorderColumns = false, CanUserResizeColumns = false, CanUserSortColumns = false,
                HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HorizontalGridLinesBrush = CreateBrush("#EDF1F6"), Background = Brushes.White, BorderThickness = new Thickness(0),
                RowHeight = 44, RowHeaderWidth = 0, SelectionMode = DataGridSelectionMode.Single };
            AutomationProperties.SetName(grid, "文件记录列表");
            if (!SystemParameters.HighContrast) StyleFileGrid(grid);
            ScrollViewer.SetHorizontalScrollBarVisibility(grid, ScrollBarVisibility.Disabled);
            VirtualizingPanel.SetIsVirtualizingWhenGrouping(grid, true);
            VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
            grid.GroupStyle.Add(FileHistoryGroupStyle("#F1F5F9", "#27374C", 13, 11, 9));
            grid.GroupStyle.Add(FileHistoryGroupStyle("#FFFFFF", "#64748B", 11, 15, 6));
            var fileName = new DataGridTemplateColumn { Header = "文件", Width = new DataGridLength(285), CellTemplate = FileNameTemplate() };
            grid.Columns.Add(fileName);
            grid.Columns.Add(new DataGridTemplateColumn { Header = "来源", Width = new DataGridLength(92),
                CellTemplate = new DataTemplate { VisualTree = FileTypeBadge() } });
            var status = FileHistoryStatusBadge();
            grid.Columns.Add(new DataGridTemplateColumn { Header = "状态", Width = new DataGridLength(76),
                CellTemplate = new DataTemplate { VisualTree = status } });
            var actions = new FrameworkElementFactory(typeof(StackPanel));
            actions.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            actions.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            actions.AppendChild(FileHistoryAction("打开", "CanOpen", "#1D4ED8", OpenHistoryFile));
            actions.AppendChild(FileHistoryAction("所在文件夹", "CanLocate", "#334155", LocateHistoryFile));
            actions.AppendChild(FileHistoryAction("定位对话", "CanNavigate", "#1D4ED8", LocateHistoryMessage));
            grid.Columns.Add(new DataGridTemplateColumn { Header = "操作", Width = new DataGridLength(197),
                CellTemplate = new DataTemplate { VisualTree = actions } });
            grid.SizeChanged += delegate {
                // Group edges and the vertical scrollbar share the grid's viewport.
                double fixedWidth = grid.Columns.Where(column => column != fileName).Sum(column => column.Width.Value);
                fileName.Width = new DataGridLength(Math.Max(224, grid.ActualWidth - fixedWidth - 30));
            };
            return grid;
        }

        private static void StyleFileGrid(DataGrid grid)
        {
            var header = new Style(typeof(DataGridColumnHeader));
            header.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.White));
            header.Setters.Add(new Setter(Control.ForegroundProperty, CreateBrush("#475569")));
            header.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
            header.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
            header.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(9, 4, 4, 10)));
            grid.ColumnHeaderStyle = header;

            var row = new Style(typeof(DataGridRow));
            row.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.White));
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Control.BackgroundProperty, CreateBrush("#F8FAFC")));
            row.Triggers.Add(hover);
            var selected = new Trigger { Property = DataGridRow.IsSelectedProperty, Value = true };
            selected.Setters.Add(new Setter(Control.BackgroundProperty, CreateBrush("#EEF5FF")));
            row.Triggers.Add(selected);
            grid.RowStyle = row;

            var frame = new FrameworkElementFactory(typeof(Border), "FileCellFrame");
            frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            frame.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            frame.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            var template = new ControlTemplate(typeof(DataGridCell)) { VisualTree = frame };
            var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#7BA5E9"), "FileCellFrame"));
            template.Triggers.Add(focus);
            var cell = new Style(typeof(DataGridCell));
            cell.Setters.Add(new Setter(Control.TemplateProperty, template));
            grid.CellStyle = cell;
        }

        private static GroupStyle FileHistoryGroupStyle(string background, string foreground, double fontSize, double inset, double height)
        {
            var band = new FrameworkElementFactory(typeof(Border));
            band.SetValue(Border.BackgroundProperty, SystemParameters.HighContrast ? SystemColors.WindowBrush : CreateBrush(background));
            band.SetValue(Border.PaddingProperty, new Thickness(inset, height, 8, height));
            band.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            var label = FileText("Name", foreground, fontSize, false);
            label.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            band.AppendChild(label);
            return new GroupStyle { HeaderTemplate = new DataTemplate { VisualTree = band } };
        }

        private static FrameworkElementFactory FileText(string property, string foreground, double size, bool showFullText)
        {
            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetBinding(TextBlock.TextProperty, new Binding(property));
            label.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            label.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            label.SetValue(TextBlock.FontSizeProperty, size);
            label.SetValue(TextBlock.ForegroundProperty, SystemParameters.HighContrast ? SystemColors.WindowTextBrush : CreateBrush(foreground));
            if (showFullText) label.SetBinding(FrameworkElement.ToolTipProperty, new Binding(property));
            return label;
        }

        private static DataTemplate FileNameTemplate()
        {
            var row = new FrameworkElementFactory(typeof(DockPanel));
            row.SetValue(FrameworkElement.MarginProperty, new Thickness(9, 0, 9, 0));
            row.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            var glyph = new FrameworkElementFactory(typeof(Border));
            glyph.SetValue(DockPanel.DockProperty, Dock.Left);
            glyph.SetValue(FrameworkElement.WidthProperty, 39.0);
            glyph.SetValue(FrameworkElement.HeightProperty, 27.0);
            glyph.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 0));
            glyph.SetValue(Border.BackgroundProperty, SystemParameters.HighContrast ? SystemColors.WindowBrush : CreateBrush("#EDF3FB"));
            glyph.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            var ext = FileText("FileType", "#355D94", 9, false);
            ext.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            ext.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
            glyph.AppendChild(ext);
            row.AppendChild(glyph);
            var text = new FrameworkElementFactory(typeof(StackPanel));
            var name = FileText("DisplayName", "#17263D", 13, false);
            name.SetBinding(FrameworkElement.ToolTipProperty, new Binding("Name"));
            name.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
            name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            text.AppendChild(name);
            var details = FileText("Details", "#64748B", 11, true);
            details.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 0, 0));
            text.AppendChild(details);
            row.AppendChild(text);
            return new DataTemplate { VisualTree = row };
        }

        private static FrameworkElementFactory FileHistoryStatusBadge()
        {
            var badge = new FrameworkElementFactory(typeof(Border));
            badge.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            badge.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            badge.SetValue(FrameworkElement.MarginProperty, new Thickness(6, 0, 0, 0));
            badge.SetValue(Border.PaddingProperty, new Thickness(7, 2, 7, 2));
            badge.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            var style = new Style(typeof(Border));
            if (!SystemParameters.HighContrast)
            {
                style.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush("#EFF3F8")));
                foreach (var value in new[] { new[] { "可用", "#E5F5EA" }, new[] { "仅定位", "#E9F2FF" }, new[] { "本机缺失", "#FFF3DF" } })
                {
                    var trigger = new DataTrigger { Binding = new Binding("StatusLabel"), Value = value[0] };
                    trigger.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush(value[1])));
                    style.Triggers.Add(trigger);
                }
            }
            badge.SetValue(FrameworkElement.StyleProperty, style);
            badge.AppendChild(FileText("StatusLabel", "#27374C", 11, false));
            return badge;
        }

        private static FrameworkElementFactory FileTypeBadge()
        {
            var badge = new FrameworkElementFactory(typeof(Border));
            badge.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            badge.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            badge.SetValue(FrameworkElement.MarginProperty, new Thickness(6, 0, 0, 0));
            badge.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            badge.SetValue(Border.PaddingProperty, new Thickness(8, 4, 8, 4));
            var label = FileText("Direction", "#334155", 11, false);
            var badgeStyle = new Style(typeof(Border));
            if (!SystemParameters.HighContrast)
            {
                badgeStyle.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush("#EFF3F8")));
                foreach (var choice in new[] { new[] { RequestFileDirection, "#FFF4DF" }, new[] { ResultFileDirection, "#E7F7F0" } })
                {
                    var trigger = new DataTrigger { Binding = new Binding("Direction"), Value = choice[0] };
                    trigger.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush(choice[1])));
                    badgeStyle.Triggers.Add(trigger);
                }
            }
            badge.SetValue(FrameworkElement.StyleProperty, badgeStyle);
            badge.AppendChild(label);
            return badge;
        }

        private static FrameworkElementFactory FileHistoryAction(string label, string enabled, string foreground, RoutedEventHandler handler)
        {
            var button = new FrameworkElementFactory(typeof(Button));
            button.SetValue(ContentControl.ContentProperty, label);
            button.SetValue(FrameworkElement.MarginProperty, new Thickness(3, 0, 3, 0));
            button.SetValue(Control.PaddingProperty, new Thickness(5, 0, 5, 0));
            button.SetValue(FrameworkElement.HeightProperty, 25.0);
            if (!SystemParameters.HighContrast)
            {
                var style = new Style(typeof(Button));
                style.Setters.Add(new Setter(Control.ForegroundProperty, CreateBrush(foreground)));
                style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
                var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
                hover.Setters.Add(new Setter(Control.BackgroundProperty, CreateBrush("#EDF3FA")));
                style.Triggers.Add(hover);
                var unavailable = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
                unavailable.Setters.Add(new Setter(Control.ForegroundProperty, CreateBrush("#94A3B8")));
                style.Triggers.Add(unavailable);
                var frame = new FrameworkElementFactory(typeof(Border), "ActionFrame");
                frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
                frame.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
                frame.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
                frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
                frame.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
                var content = new FrameworkElementFactory(typeof(ContentPresenter));
                content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
                content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                frame.AppendChild(content);
                var template = new ControlTemplate(typeof(Button)) { VisualTree = frame };
                var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
                focus.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#7BA5E9"), "ActionFrame"));
                template.Triggers.Add(focus);
                style.Setters.Add(new Setter(Control.TemplateProperty, template));
                button.SetValue(FrameworkElement.StyleProperty, style);
            }
            button.SetBinding(UIElement.IsEnabledProperty, new Binding(enabled));
            button.SetBinding(AutomationProperties.NameProperty, new Binding("Name") { StringFormat = label + " {0}" });
            button.AddHandler(Button.ClickEvent, handler);
            return button;
        }

        private void OpenHistoryFile(object sender, RoutedEventArgs e)
        {
            var row = (FileHistoryEntry)((FrameworkElement)sender).DataContext;
            if (!IsLocalHistoryPath(row.Path) || !File.Exists(row.Path))
            {
                ShowBanner("本机文件暂不可用。", true);
                return;
            }
            if (IsAttachmentImage(Path.GetExtension(row.Path))) ShowAttachmentPreview(row.Name, row.Path, null);
            else UseWorkLink(row.Path, true);
        }

        private void LocateHistoryMessage(object sender, RoutedEventArgs e)
        {
            if (primaryComposer.Sending || threadComposer.Sending || threadComposer.Checking)
            {
                ShowBanner("当前消息正在提交，请稍后再定位来源。", false);
                return;
            }
            var row = (FileHistoryEntry)((FrameworkElement)sender).DataContext;
            var work = FindFollowWork(row.MessageWork);
            if (work == null || !TryOpenWorkMessage(work, row.MessageId))
                ShowBanner("这份文件的原消息暂未归集。可从当前记录打开文件。", false);
        }

        private void LocateHistoryFile(object sender, RoutedEventArgs e)
        {
            var row = (FileHistoryEntry)((FrameworkElement)sender).DataContext;
            try
            {
                if (!IsLocalHistoryPath(row.Directory) || !Directory.Exists(row.Directory))
                    throw new DirectoryNotFoundException("本机文件夹暂不可用。");
                Process.Start(new ProcessStartInfo(row.Directory) { UseShellExecute = true });
            }
            catch (IOException ex) { ShowBanner("打开文件夹失败：" + ex.Message, true); }
            catch (Win32Exception ex) { ShowBanner("打开文件夹失败：" + ex.Message, true); }
        }
    }
}
