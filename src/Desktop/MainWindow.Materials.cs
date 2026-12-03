using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private sealed class MaterialEntry
        {
            internal string Name, Work, RecordedAt, Location;
            internal Action Open;
        }

        private string materialSearch = "";

        private UIElement BuildMaterialsView()
        {
            var summary = _services.Read(_services.Today);
            var titles = summary.Work.ToDictionary(work => work.WorkId, work => work.Title);
            var links = summary.History.Values.SelectMany(history => history).SelectMany(work =>
                new[] { Tuple.Create("关联资料", work.Link), Tuple.Create("进展资料", work.EvidenceLink) }
                    .Concat((work.MilestoneDetails ?? new List<MilestoneDetail>())
                        .Select(detail => Tuple.Create(detail.Title, detail.Link)))
                    .Where(link => link.Item2 != null)
                    .Select(link => new {
                        work.WorkId, Link = link.Item2,
                        Entry = new MaterialEntry { Name = link.Item1, Work = titles[work.WorkId],
                            RecordedAt = work.RecordedAt, Location = link.Item2, Open = () => UseWorkLink(link.Item2, true) }
                    }));
            var materials = links.OrderByDescending(link => link.Entry.RecordedAt, StringComparer.Ordinal)
                .GroupBy(link => new { link.WorkId, link.Link }).Select(group => group.First().Entry).ToList();
            foreach (var request in _dispatch.Read().Where(item => item.Attachments.Count > 0))
            {
                string work;
                if (request.WorkId == null || !titles.TryGetValue(request.WorkId, out work)) work = "未关联工作";
                materials.Add(new MaterialEntry {
                    Name = request.Title, Work = work, RecordedAt = request.CreatedAt,
                    Location = String.Join("、", request.Attachments.Select(file => file.Name)),
                    Open = () => OpenAttachmentFolder(request)
                });
            }

            var root = new DockPanel { Margin = new Thickness(18, 14, 18, 24) };
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            var search = new TextBox { Text = materialSearch, MaxLength = 240, MinWidth = 280,
                HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(7, 4, 7, 4) };
            AutomationProperties.SetName(search, "按工作、文件名或路径搜索");
            header.Children.Add(new TextBlock { Text = "按工作、文件名或路径搜索", Margin = new Thickness(0, 0, 0, 4) });
            header.Children.Add(search);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);
            var list = new StackPanel();
            root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Action render = delegate
            {
                list.Children.Clear();
                var matches = materials.Where(item => (item.Work + " " + item.Name + " " + item.Location)
                    .IndexOf(materialSearch.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderByDescending(item => item.RecordedAt, StringComparer.Ordinal);
                foreach (var item in matches)
                {
                    var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                    var open = MakeActionButton("打开", "#F8FAFC", "#334155", "#CBD5E1");
                    open.Margin = new Thickness(8, 0, 0, 0);
                    AutomationProperties.SetName(open, "打开 " + item.Name);
                    open.Click += delegate
                    {
                        try { item.Open(); }
                        catch (Exception error) { ShowBanner("打开资料失败：" + error.Message, true); }
                    };
                    DockPanel.SetDock(open, Dock.Right);
                    row.Children.Add(open);
                    var title = new StackPanel();
                    title.Children.Add(new TextBlock { Text = item.Work + " · " + item.Name, FontWeight = FontWeights.SemiBold });
                    title.Children.Add(new TextBlock { Text = item.Location, TextWrapping = TextWrapping.Wrap,
                        Foreground = CreateBrush("#475569") });
                    row.Children.Add(title);
                    list.Children.Add(new Border { Background = Brushes.White, Padding = new Thickness(10, 7, 10, 7), Child = row });
                }
                if (list.Children.Count == 0) list.Children.Add(MakeEmptyTip("没有符合条件的文件记录。"));
            };
            search.TextChanged += delegate { materialSearch = search.Text; render(); };
            render();
            return root;
        }

        private void ExportWorkLog()
        {
            var picker = new SaveFileDialog { Title = "导出工作日志", FileName = "work-events.jsonl",
                AddExtension = true, DefaultExt = ".jsonl", Filter = "JSONL (*.jsonl)|*.jsonl", OverwritePrompt = false };
            if (picker.ShowDialog(this) != true) return;
            try
            {
                _services.Export(picker.FileName);
                ShowBanner("已导出工作日志。", false);
            }
            catch (Exception error) { ShowBanner("导出失败：" + error.Message, true); }
        }
    }
}
