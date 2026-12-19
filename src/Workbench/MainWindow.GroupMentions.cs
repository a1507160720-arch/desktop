using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private sealed class GroupMentions
        {
            // Only an explicit choice creates a mark. Pasted text and recalled messages never create recipients.
            private sealed class Mark
            {
                internal int Start;
                internal TaskGroupMember Member;
                internal string Token { get { return "@" + Member.Name; } }
            }

            private sealed class RecipientDraft
            {
                internal readonly List<Mark> Marks = new List<Mark>();
                internal List<TaskGroupMember> Manual = new List<TaskGroupMember>();
                internal bool NeedsReview;
            }

            private readonly Dictionary<string,RecipientDraft> drafts = new Dictionary<string,RecipientDraft>();
            private RecipientDraft draft;
            private readonly Button review;
            private readonly HashSet<string> automatic = new HashSet<string>();
            private readonly TextBox box;
            private readonly TextBlock warning;
            private readonly Action update;
            private readonly Popup popup;
            private readonly ListBox choices;
            private readonly TextBlock empty;
            private List<Mark> marks { get { return draft == null ? null : draft.Marks; } }
            private List<TaskGroupMember> members;
            private List<CheckBox> options;
            private Dictionary<string,TaskGroupMember> byKey;
            private int start = -1, end;
            private bool inserting, stale;

            internal GroupMentions(TextBox box, TextBlock warning, Button review, Action update)
            {
                this.box = box;
                this.warning = warning;
                this.review = review;
                review.Click += delegate {
                    if (draft == null) return;
                    draft.NeedsReview = false;
                    Sync();
                };
                this.update = update;
                choices = new ListBox { Background = Brushes.White, BorderThickness = new Thickness(0), Focusable = false,
                    MaxHeight = 244, Padding = new Thickness(3), ItemContainerStyle = MentionRowStyle(), HorizontalContentAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(choices, "选择要 @ 的群成员");
                ScrollViewer.SetHorizontalScrollBarVisibility(choices, ScrollBarVisibility.Disabled);
                var panel = new StackPanel();
                var hint = FollowCompact("选择群成员     ↑ ↓ 切换    Enter 确认    Esc 关闭",11,"#59677E");
                hint.Margin = new Thickness(9,6,8,4);
                panel.Children.Add(hint);
                panel.Children.Add(choices);
                empty = FollowCompact("没有匹配的成员，按 Esc 保留原文",12,"#875311");
                empty.Margin = new Thickness(9,5,8,7);
                panel.Children.Add(empty);
                popup = new Popup { PlacementTarget = box, Placement = PlacementMode.Top, StaysOpen = true, Focusable = false, AllowsTransparency = true,
                    Child = new Border { Background = Brushes.White, BorderBrush = CreateBrush("#C8D4E7"),
                        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(3), Child = panel } };
                box.TextChanged += TextChanged;
                box.LostKeyboardFocus += delegate { Close(); };
                box.PreviewMouseDown += delegate { Close(); };
                box.Unloaded += delegate { Close(); };
                box.IsVisibleChanged += delegate { if (!box.IsVisible) Close(); };
                box.PreviewKeyDown += delegate(object sender, KeyEventArgs args) {
                    if (args.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) Close();
                };
            }

            internal bool Ready
            {
                get {
                    return !stale && start < 0 && draft != null && !draft.NeedsReview && TaskGroupAudience.Ready(members) &&
                        marks.All(mark => mark.Member.IsAdministrator || options.Any(c => (string)c.Tag == mark.Member.Key && c.IsChecked == true));
                }
            }

            internal void ResetManualRecipients()
            {
                automatic.Clear();
                foreach (var check in options) check.IsChecked = false;
                Sync();
            }

            internal void Suspend()
            {
                Close();
                if (draft != null)
                    draft.Manual = options.Where(c => c.IsChecked == true && !automatic.Contains((string)c.Tag))
                        .Select(c => byKey[(string)c.Tag]).ToList();
                draft = null;
                automatic.Clear();
                members = null;
                byKey = null;
                options = null;
            }

            internal void Bind(string work, List<TaskGroupMember> current, List<CheckBox> checks)
            {
                Suspend();
                members = current;
                byKey = current.ToDictionary(m => m.Key,StringComparer.Ordinal);
                options = checks;
                if (work != null)
                {
                    if (!drafts.TryGetValue(work, out draft)) drafts.Add(work,draft = new RecipientDraft());
                    foreach (var old in draft.Manual)
                    {
                        TaskGroupMember member;
                        if (byKey.TryGetValue(old.Key,out member) && member.Available && member.Binding == old.Binding && member.Name == old.Name)
                            checks.Single(o => (string)o.Tag == old.Key).IsChecked = true;
                        else draft.NeedsReview = true;
                    }
                }
                Sync();
            }

            private void Sync()
            {
                review.Visibility = draft != null && draft.NeedsReview ? Visibility.Visible : Visibility.Collapsed;
                stale = false;
                var selected = new HashSet<string>();
                if (marks != null) foreach (var mark in marks)
                {
                    TaskGroupMember member;
                    if (!byKey.TryGetValue(mark.Member.Key,out member) || !member.Available || member.Binding != mark.Member.Binding || member.Name != mark.Member.Name)
                        stale = true;
                    else selected.Add(member.Key);
                }
                foreach (var check in options)
                {
                    var key = (string)check.Tag;
                    var member = byKey[key];
                    bool mentioned = selected.Contains(key);
                    if (mentioned && check.IsChecked != true) { automatic.Add(key); check.IsChecked = true; }
                    if (!mentioned && automatic.Remove(key)) check.IsChecked = false;
                    check.IsEnabled = member.Available && !mentioned;
                    check.ToolTip = mentioned ? member.Name + " · 已在正文中点名，删除对应的 @ 可取消点名" : member.Name + "\n" + member.Detail;
                    ToolTipService.SetShowOnDisabled(check,true);
                    check.DataContext = mentioned ? "mention" : null;
                }
                warning.Text = stale ? "已点名的成员或绑定发生变化。请删除原来的 @，重新选择成员。" : "";
                warning.Visibility = stale ? Visibility.Visible : Visibility.Collapsed;
                update();
            }

            private void TextChanged(object sender, TextChangedEventArgs args)
            {
                if (marks == null) return;
                int count = marks.Count;
                foreach (var change in args.Changes.OrderBy(c => c.Offset))
                {
                    foreach (var mark in marks.ToArray())
                    {
                        if (change.Offset + change.RemovedLength <= mark.Start)
                            mark.Start += change.AddedLength - change.RemovedLength;
                        else if (change.Offset < mark.Start + mark.Token.Length) marks.Remove(mark);
                    }
                }
                string text = box.Text;
                marks.RemoveAll(m => m.Start < 0 || m.Start + m.Token.Length > text.Length ||
                    String.CompareOrdinal(text,m.Start,m.Token,0,m.Token.Length) != 0);
                if (count != marks.Count || warning.Visibility == Visibility.Visible) Sync();
                if (inserting || (box.IsLoaded && !box.IsKeyboardFocusWithin) || args.Changes.Count != 1) { Close(); return; }
                var edit = args.Changes.First();
                int caret = edit.Offset + edit.AddedLength;
                if (edit.AddedLength == 1 && IsTrigger(text,edit.Offset)) start = edit.Offset;
                else if (start < 0 || edit.Offset <= start || edit.Offset + edit.RemovedLength != end)
                {
                    Close();
                    return;
                }
                end = caret;
                if (end <= start || end > text.Length) { Close(); return; }
                var query = text.Substring(start+1, end-start-1);
                if (query.IndexOfAny(new[] { '\n','\r','\t' }) >= 0) { Close(); return; }
                Show(query);
            }

            internal static bool IsTrigger(string text, int at)
            {
                if (at < 0 || at >= text.Length || (text[at] != '@' && text[at] != '＠')) return false;
                if (at == 0) return true;
                char before = text[at-1];
                return !(before <= 127 && (Char.IsLetterOrDigit(before) || "._+-@".IndexOf(before) >= 0));
            }

            private void Show(string query)
            {
                choices.Items.Clear();
                foreach (var member in TaskGroupMember.Match(members,query))
                {
                    var row = new DockPanel { Margin = new Thickness(5,4,5,4) };
                    var avatar = TaskGroupAvatar(member.Provider,22);
                    avatar.Margin = new Thickness(0,0,8,0);
                    DockPanel.SetDock(avatar,Dock.Left);
                    row.Children.Add(avatar);
                    var info = new StackPanel();
                    info.Children.Add(FollowCompact(member.Name,13,"#1F2F49"));
                    if (member.Named || member.IsAdministrator) info.Children.Add(FollowCompact(member.Detail,11,"#53627B"));
                    row.Children.Add(info);
                    var item = new ListBoxItem { Content = row, Tag = member, Focusable = false, ToolTip = member.Name + "\n" + member.Detail };
                    AutomationProperties.SetName(item,member.Name);
                    item.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) {
                        e.Handled = true;
                        Insert(member);
                    };
                    choices.Items.Add(item);
                }
                empty.Visibility = choices.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                choices.SelectedIndex = choices.Items.Count == 0 ? -1 : 0;
                popup.Child.SetValue(FrameworkElement.WidthProperty, Math.Min(370,Math.Max(248,box.ActualWidth)));
                popup.IsOpen = box.IsKeyboardFocusWithin;
                if (choices.SelectedItem != null) choices.ScrollIntoView(choices.SelectedItem);
                update();
            }

            internal void Close()
            {
                if (start < 0) return;
                start = -1;
                popup.IsOpen = false;
                update();
            }

            internal bool HandleKey(Key key, ModifierKeys modifiers)
            {
                if (start < 0) return false;
                if (key == Key.Escape) { Close(); return true; }
                if (key == Key.Up || key == Key.Down)
                {
                    int count = choices.Items.Count;
                    if (count == 0) return true;
                    choices.SelectedIndex = (choices.SelectedIndex + (key == Key.Up ? count - 1 : 1)) % count;
                    choices.ScrollIntoView(choices.SelectedItem);
                    return true;
                }
                if (key == Key.Enter || key == Key.Tab)
                {
                    var item = choices.SelectedItem as ListBoxItem;
                    if (item != null && modifiers == ModifierKeys.None) Insert((TaskGroupMember)item.Tag);
                    return true;
                }
                if (key == Key.Left || key == Key.Right || key == Key.Home || key == Key.End) Close();
                return false;
            }

            internal void Insert(TaskGroupMember member)
            {
                if (marks == null || !box.IsEnabled || !member.Available || !members.Contains(member)) return;
                int from = start < 0 ? box.SelectionStart : start;
                int length = start < 0 ? 0 : end-start;
                var mark = new Mark { Start = from, Member = member };
                Close();
                string value = mark.Token + " ";
                if (box.Text.Length - length + value.Length > box.MaxLength)
                {
                    warning.Text = "正文已达到字数限制，未添加点名。";
                    warning.Visibility = Visibility.Visible;
                    return;
                }
                inserting = true;
                try
                {
                    box.Select(from,length);
                    box.SelectedText = value;
                    box.CaretIndex = from + value.Length;
                    marks.Add(mark);
                }
                finally { inserting = false; }
                Sync();
                box.Focus();
            }
        }
    }
}
