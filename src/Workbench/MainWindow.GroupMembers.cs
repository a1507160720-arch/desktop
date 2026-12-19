using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private sealed class GroupRosterSnapshot
        {
            internal WorkBotRoster Roster;
            internal List<TaskGroupMember> Members;
        }

        private GroupRosterSnapshot ReadGroupRoster(string work, string title, Func<bool> stale)
        {
            if (stale()) return null;
            var roster = _services.Bots.Read(work);
            var members = TaskGroupMember.ListFor(work,title,roster,
                provider => stale() ? null : _services.AvailableBotTarget(work,provider));
            return new GroupRosterSnapshot { Roster=roster, Members=members };
        }

        private static void UpdateMemberUnread(IDictionary<string,Border> flags, IDictionary<string,string> unread)
        {
            var counts = unread.Values.ToLookup(member => member, StringComparer.Ordinal);
            foreach (var flag in flags) {
                var count = counts[flag.Key].Count();
                ((TextBlock)flag.Value.Child).Text = TaskGroupUnreadPickerRow.Format(count);
                flag.Value.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private static UIElement GroupSelfRow()
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6,0,0,6) };
            line.Children.Add(new Border { Width = 23, Height = 23, Background = CreateBrush("#303B51"), CornerRadius = new CornerRadius(12),
                Child = new TextBlock { Text = "你", Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center } });
            var name = FollowCompact("你",12,"#535D6D");
            name.Margin = new Thickness(8,0,0,0);
            name.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(name);
            return line;
        }

        private UIElement GroupMemberRow(TaskGroupMember member, string caption, IDictionary<string,Border> unread,
            Action<TaskGroupMember> history, Action<TaskGroupMember> mention)
        {
            var row = new DockPanel { Margin = new Thickness(0,0,0,2) };
            if (member.IsAdministrator)
            {
                var label = FollowCompact("管理员",11,"#057052");
                var admin = new Border { Background = CreateBrush("#E2F5ED"), CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(5,2,5,2), Child = label, VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = member.Detail, Margin = new Thickness(2,0,2,0) };
                AutomationProperties.SetName(label,"Dot 管理员 · 自动同步");
                AutomationProperties.SetAutomationId(label,"group-administrator");
                DockPanel.SetDock(admin,Dock.Right);
                row.Children.Add(admin);
            }
            else
            {
                var at = TaskGroupButton("@",WorkspacePalette.Surface,WorkspacePalette.Surface,WorkspacePalette.AccentText);
                at.Padding = new Thickness(0);
                at.Width = 30;
                at.Height = 30;
                at.FontSize = 14;
                at.VerticalAlignment = VerticalAlignment.Center;
                at.Margin = new Thickness(1,0,0,0);
                at.Cursor = Cursors.Hand;
                at.IsEnabled = member.Available;
                at.ToolTip = member.Available ? "在草稿中点名 @" + member.Name : member.Detail;
                ToolTipService.SetShowOnDisabled(at,true);
                AutomationProperties.SetAutomationId(at, "group-mention-" + member.Key);
                AutomationProperties.SetName(at, "@" + member.Name);
                at.Click += delegate { mention(member); };
                DockPanel.SetDock(at,Dock.Right);
                row.Children.Add(at);
            }

            var line = new DockPanel();
            var face = new Grid { Width = 24, Height = 24, Margin = new Thickness(0,0,6,0) };
            face.Children.Add(TaskGroupAvatar(member.Provider,23));
            face.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom, Fill = CreateBrush(member.Available ? "#15805A" : "#B45309"),
                Stroke = Brushes.White, StrokeThickness = 1, ToolTip = member.Available ? "已绑定本任务（不代表在线）" : member.Detail });
            DockPanel.SetDock(face,Dock.Left);
            line.Children.Add(face);
            var pill = new Border { Child = FollowCompact("",11,"#FFFFFF"), Background = CreateBrush(WorkspacePalette.Red),
                CornerRadius = new CornerRadius(9), Padding = new Thickness(4,1,4,1), Margin = new Thickness(3,0,0,0),
                VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
            unread.Add(member.Key, pill);
            DockPanel.SetDock(pill,Dock.Right);
            line.Children.Add(pill);

            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = FollowCompact(caption,12.5,WorkspacePalette.Ink);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.TextWrapping = member.Named ? TextWrapping.Wrap : TextWrapping.NoWrap;
            name.LineHeight = 17;
            name.MaxHeight = 34;
            if (member.Named) name.FontWeight = FontWeights.SemiBold;
            labels.Children.Add(name);
            if (member.Named || member.IsMonitor || !member.Available)
            {
                var detail = FollowCompact(member.Available ? (member.IsRole || member.IsMonitor ? member.Detail : member.Provider) : "请核对绑定",11,
                    member.Available ? WorkspacePalette.Muted : "#A14B0E");
                detail.TextTrimming = TextTrimming.CharacterEllipsis;
                detail.TextWrapping = TextWrapping.NoWrap;
                labels.Children.Add(detail);
            }
            line.Children.Add(labels);
            var open = TaskGroupButton("",WorkspacePalette.Surface,WorkspacePalette.Surface,WorkspacePalette.Ink);
            open.Content = line;
            open.Padding = new Thickness(5,5,3,5);
            open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            open.Cursor = Cursors.Hand;
            open.ToolTip = member.Name + "\n" + member.Detail + "\n查看统一对话";
            AutomationProperties.SetAutomationId(open,"group-history-" + member.Key);
            AutomationProperties.SetName(open,"打开 " + member.Name + " 统一对话");
            open.Click += delegate { history(member); };
            row.Children.Add(open);
            return row;
        }
    }
}
