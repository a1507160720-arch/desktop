using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {
        private UIElement RenderWorkCard(WorkEvent item, bool editable, IList<WorkEvent> history)
        {
            var body = new StackPanel();
            var card = new Border { Background = Brushes.White, BorderBrush = CreateBrush("#DCE2EC"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = body,
                Padding = new Thickness(12, 8, 12, 7), Margin = new Thickness(0, 0, 0, 8) };

            var top = new DockPanel();
            if (editable)
            {
                var actions = new WrapPanel();
                var follow = MakeActionButton("跟进反馈", "#2563EB", "#FFFFFF", "#2563EB");
                follow.Height = 27;
                follow.Click += delegate { OpenHandoffComposer(item); };
                var info = MakeActionButton("工作信息", "#FFFFFF", "#334155", "#CBD5E1");
                info.Height = 27;
                info.Margin = new Thickness(6, 0, 0, 0);
                info.ToolTip = "修改标题、下一步和关联资料";
                info.Click += delegate { EditWork(item); };
                actions.Children.Add(follow);
                actions.Children.Add(info);
                DockPanel.SetDock(actions, Dock.Right);
                top.Children.Add(actions);
            }
            string title = item.Title ?? "(无标题)";
            if (!String.IsNullOrWhiteSpace(item.Project) && !title.StartsWith(item.Project + " ", StringComparison.Ordinal))
                title = "[" + item.Project + "] " + title;
            var name = FollowCompact(title, 15, "#0F172A");
            name.VerticalAlignment = VerticalAlignment.Center;
            name.FontWeight = FontWeights.Bold;
            name.ToolTip = title;
            top.Children.Add(name);
            body.Children.Add(top);

            var content = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
            var stage = BuildWorkStageGauge(item.Status);
            if (editable)
            {
                stage.Margin = new Thickness(0);
                stage.Background = Brushes.Transparent;
                stage.BorderThickness = new Thickness(0);
                var command = new StackPanel();
                command.Children.Add(new Viewbox { Child = stage, Width = 104, Height = 67, Stretch = Stretch.Uniform });
                var caption = FollowCompact("更新阶段与结果", 11, "#1D4ED8");
                caption.TextAlignment = TextAlignment.Center;
                command.Children.Add(caption);
                var update = MakeActionButton("", "#F8FAFC", "#1D4ED8", "#DCE2EC");
                update.Content = command;
                update.Height = Double.NaN;
                update.Padding = new Thickness(5, 0, 5, 2);
                update.Margin = new Thickness(10, 0, 0, 0);
                update.VerticalAlignment = VerticalAlignment.Top;
                update.ToolTip = "点击选择新阶段或标记处理结果";
                AutomationProperties.SetName(update, "更新阶段与结果，当前" + item.Status);
                update.Click += delegate { RecordWorkProcess(item); };
                DockPanel.SetDock(update, Dock.Right);
                content.Children.Add(update);
            }
            else
            {
                DockPanel.SetDock(stage, Dock.Right);
                content.Children.Add(stage);
            }

            var glance = new StackPanel();
            var signals = new DockPanel();
            var latestResult = history.LastOrDefault(record => record.Outcome != null);
            if (latestResult != null)
            {
                var result = WorkOutcomeBadge(latestResult.Outcome);
                result.ToolTip = "最近一次标记的处理结果";
                DockPanel.SetDock(result, Dock.Left);
                signals.Children.Add(result);
            }
            var next = FollowCompact(item.Next == null ? ProcessNoteHeading(item.Note) : "下一步  " + item.Next, 12);
            next.VerticalAlignment = VerticalAlignment.Center;
            next.ToolTip = item.Next ?? item.Note;
            signals.Children.Add(next);
            glance.Children.Add(signals);
            if (!String.IsNullOrWhiteSpace(item.Blocker))
            {
                var blocker = FollowCompact("受阻  " + item.Blocker, 12, "#B91C1C");
                blocker.ToolTip = item.Blocker;
                glance.Children.Add(blocker);
            }
            var timeline = new DockPanel();
            if (history.Count > 6)
            {
                var all = MakeActionButton("全部节点", "#FFFFFF", "#334155", "#CBD5E1");
                all.Height = 25;
                all.VerticalAlignment = VerticalAlignment.Bottom;
                all.Click += delegate { ShowFollowDetail("工作时间轴", BuildActivityMap(history)); };
                DockPanel.SetDock(all, Dock.Right);
                timeline.Children.Add(all);
            }
            timeline.Children.Add(BuildProgressRail(history, true));
            glance.Children.Add(timeline);
            content.Children.Add(glance);
            body.Children.Add(content);
            return card;
        }

        private static Border WorkOutcomeBadge(string text)
        {
            var color = OutcomeBrush(text);
            var label = FollowCompact(text, 11, color.Color.ToString());
            label.FontWeight = FontWeights.SemiBold;
            return new Border { Child = label, Padding = new Thickness(6, 1, 6, 1),
                Background = CreateBrush("#F8FAFC"), BorderBrush = color, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 7, 0) };
        }

        private void UseWorkLink(string link, bool open)
        {
            try
            {
                if (open) WorkLink.Open(link);
                else
                {
                    Clipboard.SetText(link);
                    ShowBanner("已复制跳转链接。", false);
                }
            }
            catch (Exception ex) { ShowBanner("跳转链接操作失败：" + ex.Message, true); }
        }

        private void EditWork(WorkEvent item)
        {
            bool isNew = (item == null);
            Window dlg = new Window { Title = isNew ? "新建工作" : "工作信息", Owner = this, Width = 520, Height = 640, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.CanResize, Background = CreateBrush("#F8FAFC"), FontFamily = FontFamily, FontSize = 13 };
            DockPanel root = new DockPanel { Margin = new Thickness(16) };
            dlg.Content = root;

            TextBlock errText = new TextBlock { Foreground = CreateBrush("#B91C1C"), Background = CreateBrush("#FEF2F2"), Padding = new Thickness(8, 6, 8, 6), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(errText, Dock.Top);
            root.Children.Add(errText);

            StackPanel btnBar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            Button cancelBtn = MakeActionButton("取消", "#FFFFFF", "#334155", "#CBD5E1");
            cancelBtn.IsCancel = true;
            cancelBtn.Margin = new Thickness(0, 0, 8, 0);
            cancelBtn.Click += delegate { dlg.Close(); };
            Button saveBtn = MakeActionButton("保存", "#2563EB", "#FFFFFF", "#2563EB");
            btnBar.Children.Add(cancelBtn);
            btnBar.Children.Add(saveBtn);
            DockPanel.SetDock(btnBar, Dock.Bottom);
            root.Children.Add(btnBar);

            ScrollViewer formScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            StackPanel form = new StackPanel();
            formScroll.Content = form;
            root.Children.Add(formScroll);

            var statusBox = isNew ? AddWorkStatusSelector(form, AllStatuses[0]) : null;

            var milestones = MilestoneDetail.FromWork(item);
            string[] labels = new string[] { "项目 *", "标题 *", "下一步", "阻塞", "说明（可选）", "来源 *", "跳转链接（HTTPS 或本机文档）" };
            string[] defaults = new string[]
            {
                isNew ? "" : (item.Project ?? ""),
                isNew ? "" : (item.Title ?? ""),
                isNew ? "" : (item.Next ?? ""),
                isNew ? "" : (item.Blocker ?? ""),
                "",
                isNew ? "本机工作台手工新增" : "本机工作台手工编辑",
                isNew ? "" : (item.Link ?? "")
            };
            TextBox[] boxes = new TextBox[labels.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                if (i == 2)
                {
                    var milestoneRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
                    var milestoneButton = MakeActionButton("编辑里程碑", "#EFF6FF", "#1D4ED8", "#BFDBFE");
                    milestoneButton.Margin = new Thickness(0, 0, 8, 0);
                    var milestoneCount = new TextBlock { Text = "已完成 " + milestones.Count + " 项",
                        VerticalAlignment = VerticalAlignment.Center, Foreground = CreateBrush("#475569") };
                    milestoneButton.Click += delegate
                    {
                        var edited = EditMilestones(dlg, milestones);
                        if (edited == null) return;
                        milestones = edited;
                        milestoneCount.Text = "已完成 " + milestones.Count + " 项";
                    };
                    milestoneRow.Children.Add(milestoneButton);
                    milestoneRow.Children.Add(milestoneCount);
                    form.Children.Add(milestoneRow);
                }
                form.Children.Add(new TextBlock { Text = labels[i], FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 4) });
                bool multi = (i == 4);
                TextBox tb = new TextBox { Text = defaults[i], Height = multi ? 68 : 30, AcceptsReturn = multi, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = multi ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 8) };
                boxes[i] = tb;
                AutomationProperties.SetName(tb, labels[i]);
                form.Children.Add(tb);
            }

            saveBtn.Click += delegate
            {
                errText.Visibility = Visibility.Collapsed;
                WorkEvent draft = new WorkEvent
                {
                    WorkId = isNew ? null : item.WorkId,
                    EventId = isNew ? null : item.EventId,
                    RecordedAt = null,
                    Project = boxes[0].Text.Trim(),
                    Title = boxes[1].Text.Trim(),
                    Status = isNew ? (string)statusBox.SelectedItem : item.Status,
                    Milestones = milestones.Select(node => node.Title).ToList(),
                    MilestoneDetails = milestones.Where(node => node.CompletedOn != null || node.Notes != null || node.Link != null).ToList(),
                    MilestoneTotal = !isNew && item.MilestoneTotal.GetValueOrDefault() >= milestones.Count ? item.MilestoneTotal : null,
                    Next = boxes[2].Text.Trim(),
                    Blocker = boxes[3].Text.Trim(),
                    Note = BlankToNull(boxes[4].Text) ?? (isNew ? "新建工作" : "更新工作信息"),
                    Source = boxes[5].Text.Trim(),
                    Link = BlankToNull(boxes[6].Text)
                };
                try
                {
                    _services.Save(draft);
                    ShowBanner(isNew ? "已新建工作记录。" : "已更新工作记录。", false);
                    RefreshView();
                    dlg.Close();
                }
                catch (Exception ex)
                {
                    errText.Text = "保存失败：" + ex.Message;
                    errText.Visibility = Visibility.Visible;
                }
            };

            dlg.ShowDialog();
        }
    }
}
