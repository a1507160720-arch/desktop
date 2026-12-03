using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {
        private UIElement BuildMilestoneTimeline(IList<MilestoneDetail> milestones, Action<string> open, Action<string> copy)
        {
            var timeline = new StackPanel { Margin = new Thickness(0, 8, 0, 2) };
            timeline.Children.Add(new TextBlock {
                Text = "里程碑时间轴", FontWeight = FontWeights.SemiBold, Foreground = CreateBrush("#1E293B"),
                Margin = new Thickness(0, 0, 0, 4)
            });
            if (milestones.Count == 0)
            {
                timeline.Children.Add(new TextBlock { Text = "暂无已完成里程碑", Foreground = CreateBrush("#64748B") });
                return timeline;
            }

            var ordered = milestones.OrderBy(item => item.CompletedOn == null)
                .ThenBy(item => item.CompletedOn, StringComparer.Ordinal).ToList();
            for (int i = 0; i < ordered.Count; i++)
                timeline.Children.Add(BuildMilestoneNode(ordered[i], i > 0, i < ordered.Count - 1, open, copy));
            return timeline;
        }

        private UIElement BuildMilestoneNode(MilestoneDetail item, bool hasPrevious, bool hasNext,
            Action<string> open, Action<string> copy)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            AddTimelineRail(row, hasPrevious, hasNext, item.CompletedOn == null ? "#64748B" : "#2563EB");

            var header = new StackPanel { Margin = new Thickness(0, 2, 0, 3) };
            header.Children.Add(new TextBlock { Text = item.Title, TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeights.SemiBold, Foreground = CreateBrush("#0F172A") });
            string shownDate = item.CompletedOn ?? "未记录日期";
            header.Children.Add(new TextBlock { Text = shownDate, Foreground = CreateBrush("#475569"), FontSize = 11.5 });

            var details = new StackPanel { Margin = new Thickness(18, 3, 8, 8) };
            details.Children.Add(new TextBlock { Text = item.Notes ?? "未记录具体完成内容。",
                Foreground = CreateBrush("#334155"), TextWrapping = TextWrapping.Wrap });
            if (item.Link != null)
            {
                var linkActions = new WrapPanel { Margin = new Thickness(0, 6, 0, 2) };
                var openButton = MakeActionButton("打开资料", "#EFF6FF", "#1D4ED8", "#BFDBFE");
                openButton.Margin = new Thickness(0, 0, 8, 3);
                AutomationProperties.SetName(openButton, "打开里程碑资料 " + item.Title);
                openButton.Click += delegate { open(item.Link); };
                var copyButton = MakeActionButton("复制链接", "#FFFFFF", "#334155", "#CBD5E1");
                AutomationProperties.SetName(copyButton, "复制里程碑资料链接 " + item.Title);
                copyButton.Click += delegate { copy(item.Link); };
                linkActions.Children.Add(openButton);
                linkActions.Children.Add(copyButton);
                details.Children.Add(linkActions);
                details.Children.Add(new TextBlock { Text = item.Link, Foreground = CreateBrush("#475569"),
                    FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
            }

            var node = BuildTimelineToggle(header, details, "里程碑 " + item.Title + "，" + shownDate);
            Grid.SetColumn(node, 1);
            row.Children.Add(node);
            return row;
        }

        private static void AddTimelineRail(Grid row, bool hasPrevious, bool hasNext, string color)
        {
            var railBrush = CreateBrush("#CBD5E1");
            if (hasPrevious)
                row.Children.Add(new Border { Width = 2, Height = 15, VerticalAlignment = VerticalAlignment.Top,
                    HorizontalAlignment = HorizontalAlignment.Center, Background = railBrush });
            if (hasNext)
                row.Children.Add(new Border { Width = 2, Margin = new Thickness(0, 15, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Center, Background = railBrush });
            row.Children.Add(new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 11, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                Fill = CreateBrush(color) });
        }

        private static StackPanel BuildTimelineToggle(UIElement header, UIElement details, string name)
        {
            var chevron = new TextBlock { Text = "▸", Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center, Foreground = CreateBrush("#475569") };
            var heading = new DockPanel();
            DockPanel.SetDock(chevron, Dock.Left);
            heading.Children.Add(chevron);
            heading.Children.Add(header);
            var toggle = new ToggleButton { Content = heading, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = CreateBrush("#F8FAFC"), BorderBrush = CreateBrush("#E2E8F0"),
                BorderThickness = new Thickness(1), Padding = new Thickness(8, 1, 8, 1) };
            AutomationProperties.SetName(toggle, name);
            AutomationProperties.SetHelpText(toggle, "切换完成内容和资料。");
            details.Visibility = Visibility.Collapsed;
            toggle.Checked += delegate { chevron.Text = "▾"; details.Visibility = Visibility.Visible; };
            toggle.Unchecked += delegate { chevron.Text = "▸"; details.Visibility = Visibility.Collapsed; };

            var node = new StackPanel { Margin = new Thickness(1, 0, 1, 5) };
            node.Children.Add(toggle);
            node.Children.Add(details);
            return node;
        }

        private List<MilestoneDetail> EditMilestones(Window owner, List<MilestoneDetail> initial)
        {
            var working = new List<MilestoneDetail>(initial);
            var dlg = new Window { Title = "编辑里程碑时间轴", Owner = owner, Width = 620, Height = 650,
                MinWidth = 400, MinHeight = 450, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = CreateBrush("#F8FAFC"), FontFamily = FontFamily, FontSize = 13 };
            var root = new DockPanel { Margin = new Thickness(16) };
            dlg.Content = root;
            var error = new TextBlock { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap,
                Foreground = CreateBrush("#B91C1C"), Margin = new Thickness(0, 0, 0, 6) };
            DockPanel.SetDock(error, Dock.Top);
            root.Children.Add(error);

            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0) };
            var cancel = MakeActionButton("取消", "#FFFFFF", "#334155", "#CBD5E1");
            cancel.IsCancel = true;
            cancel.Margin = new Thickness(0, 0, 8, 0);
            var apply = MakeActionButton("应用到工作记录", "#2563EB", "#FFFFFF", "#2563EB");
            footer.Children.Add(cancel);
            footer.Children.Add(apply);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var form = new StackPanel();
            root.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            var list = new ListBox { Height = 108, Margin = new Thickness(0, 0, 0, 8) };
            AutomationProperties.SetName(list, "已完成里程碑列表");
            form.Children.Add(list);
            var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            var add = MakeActionButton("+ 新增节点", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            add.Margin = new Thickness(0, 0, 8, 0);
            var remove = MakeActionButton("移除选中节点", "#FFFFFF", "#B91C1C", "#CBD5E1");
            actions.Children.Add(add);
            actions.Children.Add(remove);
            form.Children.Add(actions);
            var mode = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) };
            form.Children.Add(mode);
            var title = MilestoneInput(form, "节点名称", 240);
            var date = MilestoneInput(form, "完成日期（YYYY-MM-DD，可留空）", 10);
            var notes = MilestoneInput(form, "具体完成内容", 3000, true);
            var link = MilestoneInput(form, "资料链接（HTTPS 或本机文档、图片路径）", 1000);

            bool updatingList = false;
            int editing = -1;
            Action<int> loadSelection = index =>
            {
                updatingList = true;
                list.Items.Clear();
                foreach (var item in working)
                    list.Items.Add(new TextBlock { Text = (item.CompletedOn ?? "未记录日期") + "  " + item.Title,
                        TextWrapping = TextWrapping.Wrap });
                list.SelectedIndex = index;
                updatingList = false;
                editing = index;
                var current = index < 0 ? new MilestoneDetail() : working[index];
                mode.Text = index < 0 ? "新增里程碑节点" : "编辑选中节点";
                title.Text = current.Title ?? "";
                date.Text = current.CompletedOn ?? "";
                notes.Text = current.Notes ?? "";
                link.Text = current.Link ?? "";
                remove.IsEnabled = index >= 0;
            };
            Func<bool> applyFields = delegate
            {
                error.Visibility = Visibility.Collapsed;
                if (editing < 0 && new[] { title, date, notes, link }.All(box => String.IsNullOrWhiteSpace(box.Text)))
                    return true;
                try
                {
                    var node = WorkStore.NormalizeMilestone(title.Text, BlankToNull(date.Text), BlankToNull(notes.Text), BlankToNull(link.Text));
                    if (working.Where((item, index) => index != editing).Any(item => item.Title == node.Title))
                        throw new InvalidDataException("同一项工作中的里程碑名称须唯一。");
                    if (editing >= 0) working[editing] = node;
                    else
                    {
                        if (working.Count >= 60) throw new InvalidDataException("一项工作最多可保存 60 个里程碑。");
                        working.Add(node);
                    }
                    return true;
                }
                catch (InvalidDataException ex)
                {
                    error.Text = ex.Message;
                    error.Visibility = Visibility.Visible;
                    return false;
                }
            };
            list.SelectionChanged += delegate
            {
                if (updatingList || list.SelectedIndex < 0) return;
                int requested = list.SelectedIndex;
                if (applyFields()) loadSelection(requested);
                else
                {
                    updatingList = true;
                    list.SelectedIndex = editing;
                    updatingList = false;
                }
            };
            add.Click += delegate
            {
                if (!applyFields()) return;
                loadSelection(-1);
                title.Focus();
            };
            remove.Click += delegate
            {
                if (editing < 0) return;
                working.RemoveAt(editing);
                error.Visibility = Visibility.Collapsed;
                loadSelection(Math.Min(editing, working.Count - 1));
            };
            apply.Click += delegate { if (applyFields()) dlg.DialogResult = true; };
            loadSelection(working.Count > 0 ? 0 : -1);
            return dlg.ShowDialog() == true ? working : null;
        }

        private static string BlankToNull(string value)
        {
            return String.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static TextBox MilestoneInput(Panel form, string label, int max, bool multiline = false)
        {
            var input = new TextBox { MaxLength = max, Height = multiline ? 68 : 30, AcceptsReturn = multiline,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 0, 0, 8),
                VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled };
            form.Children.Add(new Label { Content = label, Target = input, Padding = new Thickness(0, 2, 0, 3) });
            AutomationProperties.SetName(input, label);
            form.Children.Add(input);
            return input;
        }
    }
}
