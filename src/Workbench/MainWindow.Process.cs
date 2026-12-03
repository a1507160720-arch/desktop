using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {
        private static Border WorkStatusBadge(string status, string text)
        {
            var color = GetStatusBrush(status);
            return new Border { Background = GetStatusBgBrush(status), BorderBrush = color,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock {
                    Text = text, Foreground = color, FontSize = 11.5, FontWeight = FontWeights.SemiBold } };
        }

        private static string ProcessNoteHeading(string note)
        {
            if (String.IsNullOrWhiteSpace(note)) return "过程记录";
            string first = note.Trim().Split('\n')[0].TrimEnd();
            if (first.Length <= 64) return first;
            int end = Char.IsHighSurrogate(first[63]) ? 63 : 64;
            return first.Substring(0, end) + "…";
        }

        private static ComboBox AddWorkStatusSelector(Panel form, string status)
        {
            form.Children.Add(new TextBlock { Text = "工作状态", FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4) });
            var selector = new ComboBox { Height = 30, Margin = new Thickness(0, 0, 0, 8),
                ItemsSource = AllStatuses, SelectedItem = status };
            AutomationProperties.SetName(selector, "工作状态");
            form.Children.Add(selector);
            return selector;
        }

        private static SolidColorBrush OutcomeBrush(string value)
        {
            return CreateBrush(value == "有产物" ? "#0F766E" : value == "已核对" ? "#15803D" : "#B45309");
        }

        private static RadioButton WorkUpdateChoice(string label, string group, Brush accent)
        {
            var choice = new RadioButton { GroupName = group, Tag = label, Cursor = System.Windows.Input.Cursors.Hand,
                Height = 39, Margin = new Thickness(0, 0, 6, 6) };
            var content = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = accent,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
            content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            choice.Content = content;
            AutomationProperties.SetName(choice, label);
            var template = new ControlTemplate(typeof(RadioButton));
            var frame = new FrameworkElementFactory(typeof(Border), "ChoiceFrame");
            frame.SetValue(Border.BackgroundProperty, Brushes.White);
            frame.SetValue(Border.BorderBrushProperty, CreateBrush("#CBD5E1"));
            frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            frame.AppendChild(presenter);
            template.VisualTree = frame;
            var picked = new Trigger { Property = System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, Value = true };
            picked.Setters.Add(new Setter(Border.BorderBrushProperty, accent, "ChoiceFrame"));
            picked.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(2), "ChoiceFrame"));
            picked.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush("#F1F5F9"), "ChoiceFrame"));
            picked.Setters.Add(new Setter(FontWeightProperty, FontWeights.Bold));
            template.Triggers.Add(picked);
            choice.Template = template;
            return choice;
        }

        private UIElement BuildWorkBlocker(WorkEvent work, bool current)
        {
            var blocker = FollowCompact((current ? "受阻  " : "当时阻塞  ") + work.Blocker, 12, current ? "#B91C1C" : "#64748B");
            blocker.ToolTip = work.Blocker;
            blocker.TextWrapping = TextWrapping.Wrap;
            if (!current) return blocker;
            blocker.VerticalAlignment = VerticalAlignment.Center;
            var line = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var clear = MakeActionButton("解除阻塞", "#FFFFFF", "#1D4ED8", "#CBD5E1");
            clear.Height = 24;
            clear.Margin = new Thickness(7, 0, 0, 0);
            clear.VerticalAlignment = VerticalAlignment.Center;
            clear.ToolTip = "只解除这条阻塞，保留历史，不改变工作阶段。";
            AutomationProperties.SetName(clear, "解除阻塞 · " + work.Title);
            DockPanel.SetDock(clear, Dock.Right);
            line.Children.Add(clear);
            line.Children.Add(blocker);
            clear.Click += delegate {
                try
                {
                    bool cleared = _services.ClearBlocker(work);
                    ShowBanner(cleared ? "阻塞已解除。工作阶段未更改。" : "这项工作当前已无阻塞。", false);
                }
                catch (System.IO.InvalidDataException error) { ShowBanner(error.Message, true); RefreshView(); }
                catch (System.IO.IOException error) { ShowBanner(error.Message, true); }
                catch (UnauthorizedAccessException error) { ShowBanner(error.Message, true); }
            };
            return line;
        }

        private void RecordWorkProcess(WorkEvent work)
        {
            var dialog = new Window { Owner = this, Title = "更新阶段与结果", Width = 570, Height = 455,
                MinWidth = 440, MinHeight = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FontFamily = FontFamily, FontSize = 13, Background = CreateBrush("#F8FAFC") };
            var root = new DockPanel { Margin = new Thickness(16) };
            dialog.Content = root;

            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = CreateBrush("#B91C1C"),
                Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
            DockPanel.SetDock(error, Dock.Top);
            root.Children.Add(error);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 8, 0, 0) };
            var cancel = MakeActionButton("取消", "#FFFFFF", "#334155", "#CBD5E1");
            cancel.IsCancel = true;
            cancel.Margin = new Thickness(0, 0, 8, 0);
            var save = MakeActionButton("保存更新", "#2563EB", "#FFFFFF", "#2563EB");
            actions.Children.Add(cancel);
            actions.Children.Add(save);
            DockPanel.SetDock(actions, Dock.Bottom);
            root.Children.Add(actions);

            var form = new StackPanel();
            root.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            form.Children.Add(new TextBlock { Text = work.Title, FontWeight = FontWeights.SemiBold,
                Foreground = CreateBrush("#0F172A"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
            form.Children.Add(FollowHeading("当前阶段"));
            var stages = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(0, 2, 0, 3) };
            string status = work.Status;
            foreach (string name in AllStatuses)
            {
                var tile = WorkUpdateChoice(name, "WorkStage", GetStatusBrush(name));
                tile.Checked += delegate { status = name; };
                stages.Children.Add(tile);
                tile.IsChecked = name == status;
            }
            form.Children.Add(stages);
            form.Children.Add(FollowHeading("处理结果"));
            string result = null;
            var marks = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4, Margin = new Thickness(0, 2, 0, 4) };
            var none = WorkUpdateChoice("不标记", "WorkResult", CreateBrush("#64748B"));
            none.IsChecked = true;
            none.Checked += delegate { result = null; };
            marks.Children.Add(none);
            foreach (string name in WorkEvent.Outcomes)
            {
                var tile = WorkUpdateChoice(name, "WorkResult", OutcomeBrush(name));
                tile.Checked += delegate { result = name; };
                marks.Children.Add(tile);
            }
            form.Children.Add(marks);
            var note = MilestoneInput(form, "一句说明（可选）", 550);
            var extra = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            var version = MilestoneInput(extra, "版本号（可选）", 64);
            var link = MilestoneInput(extra, "过程资料链接（可选）", 1000);
            var source = MilestoneInput(extra, "来源", 320);
            source.Text = "本机工作更新";
            form.Children.Add(new Expander { Header = "版本、资料与来源", Content = extra });
            save.Click += delegate
            {
                try
                {
                    string comment = note.Text.Trim();
                    if (comment.Length == 0 && status != work.Status && result == null)
                        comment = "状态变更：" + work.Status + " → " + status;
                    if (comment.Length == 0 && result == null)
                        throw new InvalidOperationException("请选择新阶段或结果，也可补一句说明。");
                    _services.Save(work.WithProcess(comment, source.Text.Trim(),
                        BlankToNull(version.Text), BlankToNull(link.Text), status, result));
                    ShowBanner("工作已更新。", false);
                    dialog.DialogResult = true;
                }
                catch (Exception ex)
                {
                    error.Text = "记录失败：" + ex.Message;
                    error.Visibility = Visibility.Visible;
                }
            };
            dialog.ShowDialog();
        }
    }
}
