using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private bool IsWebRecipient(ComposerState composer) { return composer.Recipient == "Gemini" || composer.Recipient == "DeepSeek"; }
        private bool IsMentionRecipient(ComposerState composer) { return IsWebRecipient(composer) || composer.Recipient == "Codex"; }

        private string MentionTarget(ComposerState composer, CoordinationRoute route, string workId)
        {
            return composer.Recipient == "Codex" ? Coordination.DesignUrlFor(route, workId) :
                Coordination.WebUrlFor(route, workId, composer.Recipient);
        }

        private static bool IsMentionTrigger(string text, int index)
        {
            return index >= 0 && index < text.Length && (text[index] == '@' || text[index] == '＠') &&
                (index == 0 || Char.IsWhiteSpace(text[index - 1]));
        }

        private UIElement BuildMentionControls(ComposerState composer)
        {
            PreviewMouseDown += delegate { CloseMentionPicker(composer, true); };
            Deactivated += delegate { CloseMentionPicker(composer, true); };
            composer.Body.IsVisibleChanged += delegate { if (!composer.Body.IsVisible) CloseMentionPicker(composer, true); };
            composer.Body.LostKeyboardFocus += delegate { CloseMentionPicker(composer, true); };
            composer.MentionChips = new WrapPanel { Visibility = Visibility.Collapsed };
            return composer.MentionChips;
        }

        private List<WorkEvent> IncompleteWork()
        {
            return _services.Read(_services.Today).Work.Where(item => item.Status != "完成").ToList();
        }

        private void UpdateMentionText(ComposerState composer, TextChangedEventArgs args)
        {
            var change = args.Changes.Count == 1 ? args.Changes.First() : null;
            if (composer.MentionStart >= 0)
            {
                if (change == null || change.Offset <= composer.MentionStart || change.Offset + change.RemovedLength > composer.MentionEnd)
                {
                    CloseMentionPicker(composer, false);
                    return;
                }
                composer.MentionEnd += change.AddedLength - change.RemovedLength;
                if (MentionQuery(composer).IndexOfAny(new[] { '\r', '\n' }) >= 0) CloseMentionPicker(composer, false);
                else composer.RenderMentionMatches();
                return;
            }
            if (change != null && change.AddedLength == 1 && change.RemovedLength == 0 &&
                IsMentionTrigger(composer.Body.Text, change.Offset)) OpenMentionPicker(composer, change.Offset);
        }

        private string MentionQuery(ComposerState composer)
        {
            return composer.Body.Text.Substring(composer.MentionStart + 1, composer.MentionEnd - composer.MentionStart - 1);
        }

        private void CloseMentionPicker(ComposerState composer, bool removeQuery)
        {
            if (composer.MentionPopup == null) return;
            int start = composer.MentionStart, length = composer.MentionEnd - composer.MentionStart;
            composer.MentionPopup.IsOpen = false;
            composer.MentionPopup = null;
            composer.RenderMentionMatches = null;
            composer.HandleMentionKeys = null;
            composer.MentionStart = -1;
            if (removeQuery)
            {
                composer.Body.Select(start, length);
                composer.Body.SelectedText = "";
            }
        }

        private void OpenMentionPicker(ComposerState composer, int offset)
        {
            if (composer.Sending || composer.MentionPopup != null || !IsMentionTrigger(composer.Body.Text, offset)) return;
            composer.MentionStart = offset;
            composer.MentionEnd = offset + 1;
            var choices = IncompleteWork();
            var hints = new Dictionary<string, string>();
            if (IsMentionRecipient(composer))
            {
                try
                {
                    var route = _services.Coordination.Route();
                    foreach (var work in choices)
                    {
                        if (MentionTarget(composer, route, work.WorkId) == null)
                            hints[work.WorkId] = composer.Recipient == "DeepSeek" ? "待配置 DeepSeek" : "待准备 Gemini";
                    }
                }
                catch (InvalidDataException) { foreach (var work in choices) hints[work.WorkId] = "绑定待核对"; }
                catch (IOException) { foreach (var work in choices) hints[work.WorkId] = "绑定待核对"; }
                catch (ArgumentException) { foreach (var work in choices) hints[work.WorkId] = "绑定待核对"; }
            }

            var popup = new Popup { PlacementTarget = composer.Body, Placement = PlacementMode.Custom,
                AllowsTransparency = true, StaysOpen = true, Focusable = false };
            popup.CustomPopupPlacementCallback = delegate(Size size, Size target, Point placementOffset) {
                return new[] { new CustomPopupPlacement(new Point(-7, -size.Height + 2), PopupPrimaryAxis.Horizontal),
                    new CustomPopupPlacement(new Point(-7, target.Height - 2), PopupPrimaryAxis.Horizontal) };
            };
            var panel = new StackPanel { Width = Math.Min(Math.Max(250, composer.Body.ActualWidth), 720) };
            var frame = new Border { Background = Brushes.White, BorderBrush = CreateBrush("#DCE4EF"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(13), Padding = new Thickness(5),
                Margin = new Thickness(7, 6, 7, 9),
                Effect = new DropShadowEffect { BlurRadius = 15, ShadowDepth = 2, Opacity = 0.15 },
                Child = panel };
            popup.Child = frame;
            TextElement.SetFontFamily(frame, FontFamily);
            TextElement.SetFontSize(frame, 13);

            var searchLabel = MentionLabel("搜索未完成工作", "#64748B");
            var searchRow = new DockPanel { Height = 34, Margin = new Thickness(9, 0, 9, 2) };
            var icon = MentionLabel("@", "#2563EB");
            icon.FontWeight = FontWeights.SemiBold;
            icon.Width = 25;
            searchRow.Children.Add(icon);
            searchRow.Children.Add(searchLabel);
            panel.Children.Add(searchRow);

            var list = new ListBox { Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                ItemContainerStyle = MentionRowStyle(), MaxHeight = 272, IsTabStop = false, Focusable = false };
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            AutomationProperties.SetName(list, "未完成工作候选");
            panel.Children.Add(list);
            var empty = MentionLabel("", "#64748B");
            empty.Margin = new Thickness(9, 8, 0, 9);
            panel.Children.Add(empty);

            Action render = delegate {
                string query = MentionQuery(composer).Trim();
                searchLabel.Text = query.Length == 0 ? "搜索未完成工作" : query;
                searchLabel.TextTrimming = TextTrimming.CharacterEllipsis;
                list.Items.Clear();
                if (query.Length == 0 && choices.Count > 0)
                {
                    list.Items.Add(MentionRow(null, "全部未完成", choices.Count + " 项",
                        null, choices.All(work => composer.MentionedWork.ContainsKey(work.WorkId))));
                }
                foreach (var work in choices.Where(work => MentionMatches(work, query)))
                {
                    string hint;
                    hints.TryGetValue(work.WorkId, out hint);
                    list.Items.Add(MentionRow(work, work.Title, work.Status, hint, composer.MentionedWork.ContainsKey(work.WorkId)));
                }
                empty.Text = choices.Count == 0 ? "没有未完成工作" : "没有匹配的工作";
                empty.Visibility = list.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                list.SelectedIndex = list.Items.Count == 0 ? -1 : 0;
            };
            Action<ListBoxItem, bool> choose = delegate(ListBoxItem row, bool keepOpen) {
                if (row == null) return;
                var work = row.Tag as WorkEvent;
                if (work == null)
                {
                    bool selectAll = !choices.All(item => composer.MentionedWork.ContainsKey(item.WorkId));
                    foreach (var item in choices) SetMention(composer, item, selectAll);
                }
                else SetMention(composer, work, !composer.MentionedWork.ContainsKey(work.WorkId));
                RefreshMentionDraft(composer);
                if (keepOpen)
                {
                    int index = list.Items.IndexOf(row);
                    render();
                    if (index >= 0 && index < list.Items.Count)
                    {
                        list.SelectedIndex = index;
                        list.ScrollIntoView(list.SelectedItem);
                    }
                }
                else CloseMentionPicker(composer, true);
            };
            composer.HandleMentionKeys = delegate(Key key, ModifierKeys modifiers) {
                if (key == Key.Escape) CloseMentionPicker(composer, true);
                else if (key == Key.Up || key == Key.Down)
                {
                    int count = list.Items.Count;
                    if (count > 0)
                    {
                        list.SelectedIndex = (list.SelectedIndex + (key == Key.Down ? 1 : count - 1)) % count;
                        list.ScrollIntoView(list.SelectedItem);
                    }
                }
                else if (key == Key.Enter)
                {
                    if (modifiers == ModifierKeys.None || modifiers == ModifierKeys.Shift)
                        choose(list.SelectedItem as ListBoxItem, modifiers == ModifierKeys.Shift);
                }
                else return false;
                return true;
            };
            list.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) {
                var row = ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) as ListBoxItem;
                if (row == null) return;
                e.Handled = true;
                choose(row, Keyboard.Modifiers == ModifierKeys.Shift);
            };
            composer.MentionPopup = popup;
            composer.RenderMentionMatches = render;
            render();
            popup.IsOpen = true;
        }

        private static bool MentionMatches(WorkEvent work, string query)
        {
            return query.Length == 0 || (work.Title ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (work.Project ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (work.Status ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static TextBlock MentionLabel(string label, string color)
        {
            return new TextBlock { Text = label, Foreground = CreateBrush(color), VerticalAlignment = VerticalAlignment.Center };
        }

        private static ListBoxItem MentionRow(WorkEvent work, string title, string status, string hint, bool selected)
        {
            var row = new DockPanel { Height = 35, Margin = new Thickness(9, 0, 9, 0) };
            var check = MentionLabel(selected ? "✓" : "", "#2563EB");
            check.Width = 22;
            check.TextAlignment = TextAlignment.Right;
            DockPanel.SetDock(check, Dock.Right);
            row.Children.Add(check);
            var info = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var detail = MentionLabel(status, "#64748B");
            detail.FontSize = 12;
            info.Children.Add(detail);
            if (hint != null)
            {
                var binding = MentionLabel(hint, "#854D0E");
                binding.FontSize = 11;
                binding.Margin = new Thickness(12, 0, 0, 0);
                info.Children.Add(binding);
            }
            info.Margin = new Thickness(10, 0, 0, 0);
            DockPanel.SetDock(info, Dock.Right);
            row.Children.Add(info);
            if (work == null)
            {
                var icon = MentionLabel("≡", "#2563EB");
                icon.Width = 22;
                row.Children.Add(icon);
            }
            else
            {
                var marker = new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4),
                    Margin = new Thickness(3, 0, 12, 0), Background = GetStatusBrush(work.Status),
                    VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(marker);
            }
            var name = MentionLabel(title, "#19273B");
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(name);
            var item = new ListBoxItem { Content = row, Tag = work, Focusable = false, ToolTip = title };
            AutomationProperties.SetName(item, title + " · " + status + (hint == null ? "" : " · " + hint) +
                (selected ? " · 已加入" : ""));
            return item;
        }

        private static Style MentionRowStyle()
        {
            var shell = new FrameworkElementFactory(typeof(Border));
            shell.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            shell.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            shell.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = shell };
            shell.Name = "RowSurface";
            foreach (var field in new[] { ListBoxItem.IsSelectedProperty, ListBoxItem.IsMouseOverProperty })
            {
                var highlight = new Trigger { Property = field, Value = true };
                highlight.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush(
                    field == ListBoxItem.IsSelectedProperty ? "#E9F1FE" : "#F2F6FC"), "RowSurface"));
                template.Triggers.Add(highlight);
            }
            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            style.Setters.Add(new Setter(CursorProperty, Cursors.Hand));
            return style;
        }

        private void SetMention(ComposerState composer, WorkEvent work, bool selected)
        {
            if (selected) composer.MentionedWork[work.WorkId] = work.Title;
            else composer.MentionedWork.Remove(work.WorkId);
        }

        private void RefreshMentionDraft(ComposerState composer)
        {
            SetHandoffNotice(composer, null);
            SyncHandoffContext(composer);
            SyncComposerSend(composer);
        }

        private void SyncMentionControls(ComposerState composer)
        {
            if (composer.MentionChips == null) return;
            composer.MentionChips.Children.Clear();
            foreach (var item in composer.MentionedWork)
            {
                var chip = MakeActionButton("@" + item.Value + "  ×", "#EFF6FF", "#1D4ED8", "#BFDBFE");
                chip.Margin = new Thickness(0, 0, 5, 3);
                AutomationProperties.SetName(chip, "移除工作 " + item.Value);
                chip.Click += delegate { composer.MentionedWork.Remove(item.Key); RefreshMentionDraft(composer); };
                composer.MentionChips.Children.Add(chip);
            }
            composer.MentionChips.Visibility = composer.MentionedWork.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowMentionAttachmentChoice(ComposerState composer, string workId)
        {
            string target;
            try { target = MentionTarget(composer, _services.Coordination.Route(), workId); }
            catch (InvalidDataException) { return; }
            catch (IOException) { return; }
            catch (ArgumentException) { return; }
            if (target == null) return;
            composer.ShareAttachments.Content = "随原文把 " + composer.Files.Count + " 个附件发送到绑定的 " +
                Coordination.PartnerName(new Uri(target)) + " 对话";
            composer.ShareAttachments.ToolTip = target;
            composer.ShareAttachments.Visibility = Visibility.Visible;
        }

        private async Task SendMentionedWork(ComposerState composer)
        {
            string recipient = composer.Recipient;
            string body = composer.Body.Text;
            bool assistant = recipient == "Codex";
            var picks = composer.MentionedWork.ToArray();
            var files = composer.Files.ToArray();
            string share = composer.ShareAttachments.IsChecked == true ? composer.ShareAttachments.ToolTip as string : null;
            if (files.Length > 0 && picks.Length > 1)
            {
                SetHandoffNotice(composer, "这轮含附件，请每次选一项工作发送。");
                return;
            }
            if (body.Length > (assistant ? Coordination.AssistantBodyLimit : 4000))
            {
                SetHandoffNotice(composer, "正文过长，草稿已保留。");
                return;
            }
            var routes = new Dictionary<string, string>();
            try
            {
                var route = _services.Coordination.Route();
                foreach (var pick in picks)
                {
                    _services.Coordination.MentionableWork(pick.Key);
                    routes[pick.Key] = MentionTarget(composer, route, pick.Key);
                }
            }
            catch (Exception ex) { SetHandoffNotice(composer, ex.Message); return; }
            var missing = picks.Where(p => routes[p.Key] == null).ToArray();
            if (missing.Length > 0)
            {
                if (recipient == "DeepSeek") SetHandoffNotice(composer, "还没有 DeepSeek 对话 · " + String.Join("、", missing.Select(p => p.Value)));
                else
                {
                    SetHandoffNotice(composer, "正在准备 Gemini 对话。草稿已保留。");
                    foreach (var pick in missing) await PrepareGeminiForWork(pick.Key, true);
                }
                return;
            }
            if (!assistant && files.Length != 0 && !CheckDraftWebTarget(composer, routes[picks[0].Key])) return;
            composer.Sending = true;
            composer.Frame.IsEnabled = false;
            SetHandoffNotice(composer, null);
            SyncComposerSend(composer);
            var saved = new List<string>();
            var errors = new List<string>();
            try
            {
                await Task.Run(delegate {
                    foreach (var pick in picks)
                    {
                        try
                        {
                            string id, receipt;
                            if (assistant)
                            {
                                id = _services.Coordination.RegisterMentionedAssistant(pick.Key, GetHandoffTitle(body), body, files, share, routes[pick.Key]).Id;
                                saved.Add(pick.Key);
                                var notification = _services.Coordination.Notify(id);
                                if (notification.Latest.Status != Coordination.Queued) errors.Add(pick.Value + " · 入队待核对");
                            }
                            else
                            {
                                var relay = _services.Web(recipient);
                                id = relay.Publish(pick.Key, GetHandoffTitle(body), body, files, routes[pick.Key], files.Length > 0 ? routes[pick.Key] : null, null, true).Id;
                                saved.Add(pick.Key);
                                receipt = relay.Notify(id).Receipt;
                                if (receipt != "已通知 Codex，等待网页投递。") errors.Add(pick.Value + " · " + receipt);
                            }
                        }
                        catch (Exception ex) { errors.Add(pick.Value + " · " + ex.Message); }
                    }
                });
            }
            finally
            {
                composer.Sending = false;
                composer.Frame.IsEnabled = true;
            }
            foreach (string key in saved) composer.MentionedWork.Remove(key);
            if (saved.Count == picks.Length)
            {
                composer.Body.Clear();
                composer.Files.Clear();
                RefreshHandoffFiles(composer);
            }
            RefreshMentionDraft(composer);
            RefreshView();
            composer.Body.Focus();
            if (errors.Count > 0) SetHandoffNotice(composer, String.Join(Environment.NewLine, errors));
            if (saved.Count > 0) ShowBanner("已为 " + saved.Count + " 项工作保存请求 · " + recipient, false);
        }
    }
}
