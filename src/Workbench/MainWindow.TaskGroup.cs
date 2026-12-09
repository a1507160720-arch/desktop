using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private const int TaskGroupView = 7;
        private Button _taskGroupNav;
        private UIElement _taskGroup;
        private string _groupInitialWorkId;
        private Action<string> _selectTaskGroup;

        private Button BuildTaskGroupNavigation(ControlTemplate template)
        {
            var button = new Button { Content = "◇   T3code", Template = template, Tag = false, Height = 38,
                Cursor = Cursors.Hand, FontSize = 13.5, Padding = new Thickness(12, 0, 12, 0),
                Margin = new Thickness(0, 0, 0, 6), HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center, Foreground = CreateBrush("#CBD5E1"), Background = Brushes.Transparent };
            AutomationProperties.SetName(button, "T3code 任务群聊");
            button.Click += delegate { _groupInitialWorkId = _followWorkId; SwitchView(TaskGroupView); };
            return _taskGroupNav = button;
        }

        private void SetTaskGroupSelected(bool active)
        {
            if (_taskGroupNav == null) return;
            _taskGroupNav.Tag = active;
            _taskGroupNav.Background = active ? CreateBrush("#2563EB") : Brushes.Transparent;
            _taskGroupNav.Foreground = active ? Brushes.White : CreateBrush("#CBD5E1");
        }

        private void ShowTaskGroup()
        {
            if (_taskGroup == null) _taskGroup = BuildTaskGroup();
            if (_contentHost.Content != _taskGroup) _contentHost.Content = _taskGroup;
            if (_groupInitialWorkId != null && _selectTaskGroup != null) _selectTaskGroup(_groupInitialWorkId);
            _groupInitialWorkId = null;
        }

        private string TaskGroupTarget(string work, string member)
        {
            if (member == "Dot") return "task-dot:" + work;
            var route = _services.Conversation.Binding(work).Contacts.SingleOrDefault(c => c.Agent == member);
            return route != null && route.Dedicated && _services.Conversation.CanCollect(work, route) ? route.Target : null;
        }

        private string RegisterTaskGroupDelivery(GroupPost post, GroupDelivery route, IList<RequestFileDraft> files)
        {
            if (TaskGroupTarget(post.WorkId, route.Member) != route.Target)
                throw new InvalidDataException("会话绑定已经变化。没有发送。");
            string title = "T3code · " + GetHandoffTitle(post.Body);
            if (route.Member == "Dot")
                return _dispatch.PublishTaskGroupDot(post, route, title, files).Id;
            if (route.Member == "WorkBuddy")
                return _dispatch.Publish("WorkBuddy", route.Target, title, post.Body, post.WorkId, files, groupKey: route.Ticket).Id;
            if (route.Member == "Codex")
                return _services.Conversation.Register(_services.Conversation.Work(post.WorkId),
                    new ConversationPlan { Recipient = "Codex", Context = SharedConversation.Envelope + "\n工作台群聊" },
                    post.Body, title, files, route.Target);
            var plan = route.Member == "DeepSeek" ? SharedConversation.BodyOnlyWebPlan("DeepSeek", null)
                : _services.Conversation.GeminiDirectPlan(post.WorkId, null, post.Body, "Gemini", true);
            if (plan == null) throw new InvalidDataException("没有可用的已绑定原对话。");
            return _services.Conversation.Register(_services.Conversation.Work(post.WorkId), plan, post.Body, title, files, route.Target, route.Ticket);
        }

        private Button TaskGroupButton(string label, string background, string border, string foreground)
        {
            var template = new ControlTemplate(typeof(Button));
            var shell = new FrameworkElementFactory(typeof(Border), "Body");
            shell.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            shell.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            shell.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            shell.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            shell.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(ContentPresenter.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
            content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            shell.AppendChild(content);
            template.VisualTree = shell;
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#8296B1"), "Body"));
            template.Triggers.Add(hover);
            var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#A3C8FF"), "Body"));
            template.Triggers.Add(focus);
            var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.48, "Body"));
            template.Triggers.Add(disabled);
            return new Button { Content = label, Template = template, MinHeight = 28, HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(9, 3, 9, 3), Background = CreateBrush(background),
                BorderBrush = CreateBrush(border), Foreground = CreateBrush(foreground) };
        }


        private static Brush TaskGroupGradient(string a, string b, string c)
        {
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(a), 0));
            brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(b), 0.53));
            brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(c), 1));
            brush.Freeze();
            return brush;
        }

        private static string TaskGroupAccent(string member)
        {
            switch (member)
            {
                case "Codex": return "#AE9BFF";
                case "WorkBuddy": return "#FFA96D";
                case "Gemini": return "#E79FE7";
                case "DeepSeek": return "#94BAFF";
                case "Dot": return "#69DBAD";
                default: return "#8BBCF9";
            }
        }

        private static string TaskGroupTime(string stamp)
        {
            DateTimeOffset time;
            return DateTimeOffset.TryParse(stamp, out time) ? time.ToLocalTime().ToString("HH:mm") : "";
        }

        private static Border TaskGroupCard(UIElement child, string fill = "#1C2029")
        {
            return new Border { Child = child, Background = CreateBrush(fill), BorderBrush = CreateBrush("#303745"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 9) };
        }

        private static FrameworkElement TaskGroupAvatar(string member, double size)
        {
            return new Border
            {
                Width = size, Height = size, CornerRadius = new CornerRadius(7), Background = CreateBrush("#292F3D"),
                Child = new Viewbox { Width = size * .7, Height = size * .7, Child = BuildRecipientIcon(member) }
            };
        }

        private Grid TaskGroupMessage(string member, string meta, bool own, out StackPanel content)
        {
            var frame = new DockPanel { LastChildFill = true };
            var badge = member == "你" ? (FrameworkElement)new Border {
                Width = 27, Height = 27, CornerRadius = new CornerRadius(14), Background = CreateBrush("#303B51"),
                Child = new TextBlock { Text = "你", Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center } } : TaskGroupAvatar(member, 26);
            badge.VerticalAlignment = VerticalAlignment.Top;
            badge.Margin = own ? new Thickness(0, 2, 8, 0) : new Thickness(8, 2, 0, 0);
            DockPanel.SetDock(badge, own ? Dock.Left : Dock.Right);
            frame.Children.Add(badge);
            var accent = TaskGroupAccent(member);
            var tint = "#24" + accent.Substring(1);
            content = new StackPanel();
            var header = FollowCompact(meta, 12, accent);
            header.TextWrapping = TextWrapping.Wrap;
            content.Children.Add(header);

            frame.Children.Add(new Border { Child = content, CornerRadius = new CornerRadius(8), BorderBrush = CreateBrush(accent),
                BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 7, 10, 7),
                Background = TaskGroupGradient(tint, "#0C91A4C9", "#10141922") });
            var row = new Grid { Margin = new Thickness(0, own ? 9 : 3, 0, 4) };
            const double oppositeSideGutter = 18;
            var messageWidth = new GridLength(100 - oppositeSideGutter, GridUnitType.Star);
            var gutterWidth = new GridLength(oppositeSideGutter, GridUnitType.Star);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = own ? messageWidth : gutterWidth });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = own ? gutterWidth : messageWidth });
            Grid.SetColumn(frame, own ? 0 : 1);
            row.Children.Add(frame);
            return row;
        }

        // Presentation only: fold the visible body, keep the original and attachments intact.
        private readonly Dictionary<string, bool> _taskGroupMessageExpansion = new Dictionary<string, bool>(StringComparer.Ordinal);

        private void AddTaskGroupMessageActions(StackPanel content, FrameworkElement body, string display,
            string original, string key, bool own, bool useCardHeader, Func<string, Task<bool>> writeClipboard = null, Action renderBody = null)
        {
            if (String.IsNullOrWhiteSpace(display)) return;
            var header = new DockPanel();
            var toggle = TaskGroupButton("", "#202938", "#3A4B63", "#C6D8EF");
            toggle.Width = 26;
            toggle.Height = toggle.MinHeight = 24;
            toggle.Padding = new Thickness(0);
            toggle.Margin = new Thickness(4, 0, 0, 4);
            toggle.Cursor = Cursors.Hand;
            DockPanel.SetDock(toggle, Dock.Right);
            header.Children.Add(toggle);
            var copy = BuildConversationCopyButton(String.IsNullOrWhiteSpace(original) ? display : original,
                own ? "复制请求原文" : "复制全部回复", writeClipboard ?? QueueConversationClipboardWrite, true);
            DockPanel.SetDock(copy, Dock.Right);
            header.Children.Add(copy);
            if (useCardHeader)
            {
                var identity = content.Children[0];
                content.Children.RemoveAt(0);
                header.Children.Add(identity);
                content.Children.Insert(0, header);
            }
            else content.Children.Add(header);

            string compact = display.Trim();
            int newline = compact.IndexOfAny(new[] { '\r', '\n' });
            var firstLine = newline < 0 ? compact : compact.Substring(0, newline);
            var chars = new System.Globalization.StringInfo(firstLine);
            int count = chars.LengthInTextElements;
            string previewText = chars.SubstringByTextElements(0, Math.Min(120, count)) + " …";
            var preview = FollowCompact(previewText, 12, "#AAB6C8");
            preview.TextWrapping = TextWrapping.NoWrap;
            preview.TextTrimming = TextTrimming.CharacterEllipsis;
            preview.Margin = new Thickness(0, 4, 0, 1);
            content.Children.Add(preview);
            content.Children.Add(body);
            bool expanded;
            if (String.IsNullOrEmpty(key) || !_taskGroupMessageExpansion.TryGetValue(key, out expanded))
                expanded = compact.Length <= 240 && compact.Split('\n').Length <= 4;
            Action render = delegate {
                if (expanded && renderBody != null) renderBody();
                body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
                preview.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
                toggle.Content = expanded ? "▾" : "▸";
                var label = expanded ? "折叠消息" : "展开消息";
                toggle.ToolTip = label;
                AutomationProperties.SetName(toggle, label);
            };
            toggle.Click += delegate {
                expanded = !expanded;
                if (!String.IsNullOrEmpty(key)) _taskGroupMessageExpansion[key] = expanded;
                render();
            };
            render();
        }

        private static void StyleTaskGroupPicker(ComboBox picker)
        {
            var template = new ControlTemplate(typeof(ComboBox));
            var grid = new FrameworkElementFactory(typeof(Grid));
            var toggle = new FrameworkElementFactory(typeof(ToggleButton));
            var shellTemplate = new ControlTemplate(typeof(ToggleButton));
            var shell = new FrameworkElementFactory(typeof(Border));
            shell.SetValue(Border.BackgroundProperty, CreateBrush("#202A3D"));
            shell.SetValue(Border.BorderBrushProperty, CreateBrush("#5597B8"));
            shell.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            shell.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            shellTemplate.VisualTree = shell;
            toggle.SetValue(ToggleButton.TemplateProperty, shellTemplate);
            toggle.SetValue(ToggleButton.FocusableProperty, false);
            toggle.SetBinding(ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding("IsDropDownOpen") {
                RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent, Mode = System.Windows.Data.BindingMode.TwoWay });
            grid.AppendChild(toggle);
            var selected = new FrameworkElementFactory(typeof(TextBlock));
            selected.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("SelectedItem.Title") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent, TargetNullValue = "选择任务" });
            selected.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            selected.SetValue(FrameworkElement.MarginProperty, new Thickness(11, 0, 30, 0));
            selected.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            selected.SetValue(UIElement.IsHitTestVisibleProperty, false);
            grid.AppendChild(selected);
            var arrow = new FrameworkElementFactory(typeof(TextBlock));
            arrow.SetValue(TextBlock.TextProperty, "⌄");
            arrow.SetValue(TextBlock.ForegroundProperty, CreateBrush("#A6CAE0"));
            arrow.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            arrow.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            arrow.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 11, 3));
            arrow.SetValue(UIElement.IsHitTestVisibleProperty, false);
            grid.AppendChild(arrow);
            var popup = new FrameworkElementFactory(typeof(Popup), "PART_Popup");
            popup.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
            popup.SetValue(Popup.AllowsTransparencyProperty, true);
            popup.SetValue(Popup.IsOpenProperty, new TemplateBindingExtension(ComboBox.IsDropDownOpenProperty));
            var list = new FrameworkElementFactory(typeof(Border));
            list.SetValue(Border.BackgroundProperty, CreateBrush("#1D2432"));
            list.SetValue(Border.BorderBrushProperty, CreateBrush("#4D6480"));
            list.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            list.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            list.SetBinding(FrameworkElement.MinWidthProperty, new System.Windows.Data.Binding("ActualWidth") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
            scroll.SetValue(FrameworkElement.MaxHeightProperty, 320.0);
            scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
            list.AppendChild(scroll);
            popup.AppendChild(list);
            grid.AppendChild(popup);
            template.VisualTree = grid;
            picker.Template = template;
            picker.Foreground = CreateBrush("#EEF3FB");
            var items = new Style(typeof(ComboBoxItem));
            items.Setters.Add(new Setter(Control.ForegroundProperty, CreateBrush("#EEF3FB")));
            items.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(9, 5, 9, 5)));
            picker.ItemContainerStyle = items;
        }


        private sealed class TaskGroupFile
        {
            internal string PostId, Name, Path, Member, ReplyId, At, Occurrence;
            internal List<string> Occurrences;
        }

        private static string TaskGroupReplyFilePath(string value, string data, bool verifiedArtifact)
        {
            if (String.IsNullOrWhiteSpace(value) || value.Any(Char.IsControl)) return null;
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || !uri.IsFile || uri.IsUnc || uri.Host.Length != 0) return null;
            string path;
            try { path = Path.GetFullPath(uri.LocalPath); }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (IOException) { return null; }
            if (!IsLocalHistoryPath(path) || path.IndexOf(':', 2) >= 0) return null;
            string root = System.IO.Path.GetFullPath(data).TrimEnd('\\') + "\\";
            if (!verifiedArtifact && !path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return path;
        }

        private sealed class TaskGroupFileIndex
        {
            private readonly string root;
            private readonly Dictionary<string, Tuple<long, DateTime, string>> hashes =
                new Dictionary<string, Tuple<long, DateTime, string>>(StringComparer.OrdinalIgnoreCase);

            internal TaskGroupFileIndex(string data)
            {
                root = Path.Combine(data, "group-file-removals");
            }

            private string RemovalPath(string work)
            {
                return Path.Combine(root, DispatchQueue.DotHash(work) + ".txt");
            }

            private HashSet<string> Removed(string work)
            {
                var path = RemovalPath(work);
                return new HashSet<string>(File.Exists(path) ? File.ReadAllLines(path) : new string[0], StringComparer.Ordinal);
            }

            internal void Remove(string work, TaskGroupFile file)
            {
                Directory.CreateDirectory(root);
                // Store only occurrence IDs. Chat events and attachment bytes are untouched.
                File.AppendAllText(RemovalPath(work), String.Join(Environment.NewLine, file.Occurrences) + Environment.NewLine);
            }

            private string Digest(string path)
            {
                if (path == null) return null;
                try
                {
                    var f = new FileInfo(path);
                    if (!f.Exists) return null;
                    long size = f.Length;
                    DateTime stamp = f.LastWriteTimeUtc;
                    Tuple<long, DateTime, string> cached;
                    if (hashes.TryGetValue(path, out cached) && cached.Item1 == size && cached.Item2 == stamp)
                        return cached.Item3;
                    string hash;
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                        hash = Convert.ToBase64String(sha.ComputeHash(stream));
                    f.Refresh();
                    if (!f.Exists || f.Length != size || f.LastWriteTimeUtc != stamp) return null;
                    hashes[path] = Tuple.Create(size, stamp, hash);
                    return hash;
                }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
            }

            internal List<TaskGroupFile> Visible(string work, List<TaskGroupFile> ordered)
            {
                var removed = Removed(work);
                var eligible = ordered.Where(f => !removed.Contains(f.Occurrence)).ToList();
                var names = eligible.ToLookup(f => f.Name, StringComparer.OrdinalIgnoreCase);
                var byContent = new Dictionary<string, TaskGroupFile>(StringComparer.Ordinal);
                var visible = new List<TaskGroupFile>();
                foreach (var file in eligible)
                {
                    string digest = names[file.Name].Count() > 1 ? Digest(file.Path) : null;
                    // Without verified bytes, never guess that two same-name versions match.
                    string identity = digest == null ? null : file.Name.ToUpperInvariant() + "\n" + digest;
                    TaskGroupFile earlier;
                    if (identity != null && byContent.TryGetValue(identity, out earlier))
                    {
                        earlier.Occurrences.Add(file.Occurrence);
                        continue;
                    }
                    file.Occurrences = new List<string> { file.Occurrence };
                    if (identity != null) byContent.Add(identity, file);
                    visible.Add(file);
                }
                return visible;
            }
        }

        private static DateTimeOffset TaskGroupFileTime(string stamp)
        {
            DateTimeOffset parsed;
            return DateTimeOffset.TryParse(stamp, out parsed) ? parsed : DateTimeOffset.MinValue;
        }

        private static string TaskGroupDotDeliveryPath(string work, string data, RequestItem request, ConversationMessage reply)
        {
            var receipt = reply.Result;
            if (request.Destination != "Dot" || reply.Author != "Dot" || receipt == null ||
                receipt.Project != "Dot" || receipt.Source != "Dot 领取交付" || receipt.WorkId != work ||
                request.WorkId != work || receipt.Next != request.Id || receipt.EventId != "result-" + request.Id ||
                reply.Id != receipt.EventId || reply.QuestionId != request.Id + ":request" ||
                !System.Text.RegularExpressions.Regex.IsMatch(request.Id ?? "", @"\Awork-[a-f0-9]{32}\z"))
                return null;

            // Use only the delivery recorded on the original reply; a path mentioned in prose is not an attachment.
            var path = TaskGroupReplyFilePath(receipt.Link, data, false);
            if (path == null) return null;
            var archive = Path.GetFullPath(Path.Combine(data, "dot-deliveries", request.Id));
            return String.Equals(Path.GetDirectoryName(path), archive, StringComparison.OrdinalIgnoreCase) ? path : null;
        }

        private void AddTaskGroupDotAttachments(StackPanel content, IEnumerable<TaskGroupFile> files)
        {
            foreach (var file in files)
            {
                var card = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
                string fileType, fileTypeColor;
                var icon = BuildDocumentFileIcon(file.Name, false, out fileType, out fileTypeColor);
                icon.Margin = new Thickness(0, 0, 6, 0);
                card.Children.Add(icon);
                var button = TaskGroupButton((file.Path == null ? "附件不可用 · " : "") + file.Name,
                    "#27354D", "#415975", "#DBE8F8");
                button.IsEnabled = file.Path != null;
                AutomationProperties.SetName(button, "打开回复附件 " + file.Name);
                button.Click += delegate {
                    if (file.Path == null || !File.Exists(file.Path)) return;
                    if (IsAttachmentImage(Path.GetExtension(file.Path))) ShowAttachmentPreview(file.Name, file.Path, null, Window.GetWindow(button));
                    else UseWorkLink(file.Path, true);
                };
                card.Children.Add(button);
                content.Children.Add(card);
            }
        }

        private static List<TaskGroupFile> TaskGroupFiles(string work, string data, IEnumerable<GroupPost> posts,
            IList<RequestItem> requests, IEnumerable<ConversationMessage> timeline)
        {
            var rows = new List<TaskGroupFile>();
            var tickets = requests.Where(q => q.WorkId == work).ToLookup(q => q.Id, StringComparer.Ordinal);
            var replies = timeline.ToLookup(q => q.QuestionId, StringComparer.Ordinal);
            foreach (var post in posts.Where(p => p.WorkId == work).Reverse())
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var sources = post.Deliveries.Select(route => new {
                    Route = route, Request = tickets[route.Ticket].FirstOrDefault(q => WorkGroupLedger.MatchesTicket(post, route, q))
                }).Where(x => x.Request != null).ToList();
                var names = post.AttachmentNames ?? new string[0];
                int maxAttachments = Math.Max(names.Length, sources.Select(x => (x.Request.Attachments ?? new List<RequestAttachment>()).Count).DefaultIfEmpty().Max());
                for (int i = 0; i < maxAttachments; i++)
                {
                    var atSlot = sources.Where(x => x.Request.Attachments != null && i < x.Request.Attachments.Count)
                        .Select(x => x.Request.Attachments[i]).Where(a => a != null).ToList();
                    string name = i < names.Length ? names[i] : atSlot.Select(a => a.Name).FirstOrDefault();
                    if (String.IsNullOrWhiteSpace(name)) continue;
                    string available = null;
                    foreach (var attachment in atSlot.Where(a => String.Equals(a.Name, name, StringComparison.Ordinal) &&
                        RequestAttachment.KeyPattern.IsMatch(a.StorageKey ?? "")))
                    {
                        string path = TaskGroupReplyFilePath(Path.Combine(data, "requests", "attachments",
                            attachment.StorageKey.Replace('/', System.IO.Path.DirectorySeparatorChar)), data, false);
                        if (path == null) continue;
                        seen.Add(path);
                        var info = new FileInfo(path);
                        if (available == null && info.Exists && info.Length == attachment.Bytes) available = path;
                    }
                    rows.Add(new TaskGroupFile { PostId = post.Id, Name = name, Path = available, Member = "你", At = post.CreatedAt,
                        Occurrence = DispatchQueue.DotHash(post.Id + "|request|" + i) });
                }
                foreach (var item in sources)
                {
                    foreach (var reply in replies[item.Request.Id + ":request"].Where(r => WorkGroupLedger.MayDisplayReply(post, item.Route, item.Request, r)))
                    {
                        var local = (reply.Files ?? new string[0]).Concat(reply.LocalGeminiFiles ?? new string[0]).Select(x => new { Value = x, Verified = false });
                        var artifacts = (reply.CodexArtifacts ?? new CodexArtifact[0]).Where(a => a != null && a.NativeOutput)
                            .Select(a => new { Value = a.Path, Verified = true });
                        var archived = TaskGroupDotDeliveryPath(work, data, item.Request, reply);
                        if (archived != null)
                        {
                            rows.Add(new TaskGroupFile { PostId = post.Id, Name = Path.GetFileName(archived),
                                Path = File.Exists(archived) ? archived : null, Member = "Dot", ReplyId = reply.Id, At = reply.RecordedAt,
                                Occurrence = DispatchQueue.DotHash(post.Id + "|reply|" + reply.Id + "|" + archived.ToUpperInvariant()) });
                            seen.Add(archived);
                        }
                        foreach (var file in local.Concat(artifacts))
                        {
                            var path = TaskGroupReplyFilePath(file.Value, data, file.Verified);
                            if (path == null || !seen.Add(path)) continue;
                            rows.Add(new TaskGroupFile { PostId = post.Id, Name = System.IO.Path.GetFileName(path),
                                Path = File.Exists(path) ? path : null, Member = item.Route.Member, ReplyId = reply.Id, At = reply.RecordedAt,
                                Occurrence = DispatchQueue.DotHash(post.Id + "|reply|" + reply.Id + "|" + path.ToUpperInvariant()) });
                        }
                    }
                }
            }
            return rows.OrderByDescending(x => TaskGroupFileTime(x.At)).ToList();
        }

        private static List<ConversationMessage> TaskGroupHistoryRows(ConversationThread thread, string member)
        {
            var ordered = thread.DiscussionOrder();
            if (thread.Question != null) ordered.Insert(0, thread.Question);
            var rowsById = new Dictionary<string, ConversationMessage>(StringComparer.Ordinal);
            foreach (var row in ordered)
                if (!String.IsNullOrEmpty(row.Id)) rowsById[row.Id] = row;
            var selected = new HashSet<ConversationMessage>();
            foreach (var row in ordered)
            {
                if (row.ListenerNotice || !(row.Author == member ||
                    (row.Author == "用户" && (row.Recipient == member || (member == "Codex" && row.SidecarTurn)))))
                    continue;
                for (var item = row; item != null && !item.ListenerNotice &&
                    (item.Author == member || item.Author == "用户") && selected.Add(item);)
                {
                    ConversationMessage parent;
                    item = rowsById.TryGetValue(item.QuestionId ?? "", out parent) ||
                        rowsById.TryGetValue(item.ThreadRootId ?? "", out parent) ? parent : null;
                }
            }
            if (selected.Count != 0 && thread.Question != null && !thread.Question.ListenerNotice)
                selected.Add(thread.Question);
            return ordered.Where(selected.Contains).ToList();
        }

        private RichTextBox TaskGroupModelReplyBody(ConversationMessage message, string display, out Action render)
        {
            return ConversationMarkdownBody(display, message.Author, "回复正文", out render,
                ConversationDisplay.OriginalMessageText(message), dark: true);
        }

        private UIElement BuildTaskGroupHistoryMessage(ConversationMessage row)
        {
            bool own = row.Author == "用户";
            string member = own ? "你" : row.Author;
            StackPanel content;
            var bubble = TaskGroupMessage(member, member + "  ·  " + FormatConversationClock(row.RecordedAt, row.ObservedOnly),
                own, out content);
            var text = own ? ConversationQuestionText(row) : ConversationDisplay.ReplyBodyForDisplay(row);
            if (!String.IsNullOrWhiteSpace(text))
            {
                Action render = null;
                var body = own ? (System.Windows.Controls.Primitives.TextBoxBase)ConversationSelectableText(text, "原问题正文") :
                    TaskGroupModelReplyBody(row, text, out render);
                if (own)
                {
                    body.Foreground = CreateBrush("#E9EDF5");
                    body.Background = Brushes.Transparent;
                }
                AddTaskGroupMessageActions(content, body, text, ConversationDisplay.OriginalMessageText(row),
                    "history|" + row.Id, own, true, renderBody: render);
            }
            var paths = (own ? (row.DisplayFiles ?? row.Files ?? new string[0]) : new string[0])
                .Concat(row.LocalGeminiFiles ?? new string[0]).ToList();
            if (!own)
            {
                if (row.Result != null) paths.AddRange(ResultPaths(row.Result, null, includeReply: false));
                paths.AddRange(row.DisplayFiles ?? new string[0]);
                paths.AddRange((row.CodexArtifacts ?? new CodexArtifact[0]).Select(artifact => artifact.Path));
            }
            var files = paths.Where(p => !String.IsNullOrWhiteSpace(p))
                .Select(ConversationDisplay.LinkTarget)
                .Where(uri => uri != null && uri.IsFile).Select(uri => uri.LocalPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(p => new TaskGroupFile { Member = member, Name = Path.GetFileName(p), Path = File.Exists(p) ? p : null })
                .Where(f => !String.IsNullOrEmpty(f.Name)).ToList();
            AddTaskGroupDotAttachments(content, files);
            var webFiles = ConversationWebAttachmentLabels(row).Except(files.Select(f => f.Name), StringComparer.OrdinalIgnoreCase).ToList();
            if (webFiles.Count > 0) content.Children.Add(FollowText("原页附件 · " + String.Join("、", webFiles), "#AAB6C8"));
            if (!own)
            {
                var original = TaskGroupButton("查看原回复", "#202938", "#3A4B63", "#C6D8EF");
                original.HorizontalAlignment = HorizontalAlignment.Left;
                original.Margin = new Thickness(0, 6, 0, 0);
                original.Click += delegate { OpenConversationOriginal(row); };
                content.Children.Add(original);
            }
            return bubble;
        }

        private UIElement BuildTaskGroupMemberHistory(WorkEvent work, string member, ConversationProjection projection, Action close)
        {
            var threads = projection.Threads.Select(thread => new {
                Thread = thread, Rows = TaskGroupHistoryRows(thread, member)
            }).Where(entry => entry.Rows.Count > 0).Reverse().ToList();

            var root = new DockPanel { Background = TaskGroupGradient("#171C25", "#101219", "#151922") };
            var header = new DockPanel { Margin = new Thickness(16, 14, 16, 9) };
            var back = TaskGroupButton("返回群聊", "#232A37", "#465570", "#EDF0F7");
            back.Click += delegate { close(); };
            DockPanel.SetDock(back, Dock.Right);
            header.Children.Add(back);
            var heading = FollowCompact(member + " · 统一对话", 20, TaskGroupAccent(member));
            heading.FontWeight = FontWeights.SemiBold;
            header.Children.Add(heading);
            var banner = TaskGroupCard(header, "#1B2030");
            banner.Margin = new Thickness(10, 10, 10, 5);
            DockPanel.SetDock(banner, Dock.Top);
            root.Children.Add(banner);

            var grid = new Grid { Margin = new Thickness(10, 3, 10, 10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 175 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.5, GridUnitType.Star) });
            var rail = new StackPanel { Margin = new Thickness(6) };
            rail.Children.Add(FollowText(work.Title + " · " + threads.Count + " 条会话", "#AAB6C8"));
            var detail = new StackPanel { Margin = new Thickness(12, 5, 12, 6) };
            var railScroll = new ScrollViewer { Content = rail, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(railScroll, member + " 历史会话列表");
            grid.Children.Add(TaskGroupCard(railScroll, "#181D26"));
            var detailScroll = new ScrollViewer { Content = detail, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(detailScroll, member + " 历史会话正文");
            Grid.SetColumn(detailScroll, 1);
            grid.Children.Add(detailScroll);
            root.Children.Add(grid);
            if (threads.Count == 0)
            {
                detail.Children.Add(FollowText("当前任务还没有归集到 " + member + " 的对话。", "#AAB6C8"));
                return root;
            }

            Button active = null;
            int shown = 0;
            var more = TaskGroupButton("加载更早的会话", "#232A37", "#3D4A60", "#DAE4F4");
            Action showMore = delegate {
                rail.Children.Remove(more);
                int limit = Math.Min(shown + 40, threads.Count);
                while (shown < limit)
                {
                    var entry = threads[shown++];
                    var first = entry.Thread.Question ?? entry.Rows[0];
                    var preview = first.Author == "用户" ? ConversationQuestionText(first) : ConversationDisplay.ReplyBodyForDisplay(first);
                    string label = (entry.Thread.Number > 0 ? entry.Thread.Number + " · " : "") +
                        FormatConversationClock(first.RecordedAt, first.ObservedOnly);
                    var caption = new StackPanel();
                    caption.Children.Add(FollowCompact(label, 11, TaskGroupAccent(member)));
                    caption.Children.Add(FollowText(SharedConversation.Abbreviate(preview ?? "", 90), "#EDF0F7"));
                    var item = TaskGroupButton("", "#202634", "#303C50", "#EDF0F7");
                    item.Content = caption;
                    item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    item.Margin = new Thickness(0, 5, 0, 0);
                    AutomationProperties.SetName(item, label + " " + SharedConversation.Abbreviate(preview ?? "", 64));
                    item.Click += delegate {
                        if (active != null) active.BorderBrush = CreateBrush("#303C50");
                        active = item;
                        active.BorderBrush = CreateBrush(TaskGroupAccent(member));
                        detail.Children.Clear();
                        foreach (var row in entry.Rows) detail.Children.Add(BuildTaskGroupHistoryMessage(row));
                        detailScroll.ScrollToTop();
                    };
                    rail.Children.Add(item);
                    if (shown == 1) item.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                if (shown < threads.Count) rail.Children.Add(more);
            };
            more.Click += delegate { showMore(); };
            showMore();
            return root;
        }

        private void OpenTaskGroupMemberHistory(WorkEvent work, string member)
        {
            if (work == null || !WorkGroupLedger.Members.Contains(member)) return;
            var window = new Window { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Title = "T3code · " + member + " 统一对话", Width = 1040, Height = 690,
                MinWidth = 550, MinHeight = 380, ShowInTaskbar = false, Background = CreateBrush("#101219") };
            window.Content = BuildTaskGroupMemberHistory(work, member, ReadConversationProjection(work.WorkId, saveReplyFiles: false), window.Close);
            window.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Escape) { e.Handled = true; window.Close(); }
            };
            window.ShowDialog();
        }

        private UIElement BuildTaskGroup()
        {
            var ledger = new WorkGroupLedger(_services.DataDirectory);
            var fileIndex = new TaskGroupFileIndex(_services.DataDirectory);

            var layout = new Grid { Background = TaskGroupGradient("#171C25", "#101219", "#151922") };
            var leftColumn = new ColumnDefinition { Width = new GridLength(162) };
            var rightColumn = new ColumnDefinition { Width = new GridLength(238) };
            layout.ColumnDefinitions.Add(leftColumn);
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            layout.ColumnDefinitions.Add(rightColumn);
            var roster = new StackPanel { Margin = new Thickness(12, 19, 12, 10) };
            var brand = FollowCompact("T3code", 28, "#D7ACFF");
            brand.FontWeight = FontWeights.Bold;
            brand.Foreground = TaskGroupGradient("#FC788C", "#BD9EEF", "#6FD6FC");
            roster.Children.Add(brand);
            roster.Children.Add(new Border { Background = CreateBrush("#303542"), Height = 1, Margin = new Thickness(0, 14, 0, 11) });
            var memberDots = new Dictionary<string, System.Windows.Shapes.Ellipse>();
            var memberHistoryButtons = new List<Button>();
            Action<string> openMemberHistory = null;
            foreach (var member in new[] { "你" }.Concat(WorkGroupLedger.Members))
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 13) };
                var icon = member == "你" ? (FrameworkElement)new Border {
                    Width = 24, Height = 24, Background = CreateBrush("#303B51"), CornerRadius = new CornerRadius(12),
                    Child = new TextBlock { Text = "你", Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center } } : TaskGroupAvatar(member, 26);
                var face = new Grid { Width = 29, Height = 29 };
                face.Children.Add(icon);
                var dot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom, Fill = CreateBrush("#626F81"),
                    Stroke = CreateBrush("#161B23"), StrokeThickness = 1 };
                face.Children.Add(dot);
                memberDots.Add(member, dot);
                line.Children.Add(face);
                var name = FollowCompact(member, 13, "#EDF0F7");
                name.VerticalAlignment = VerticalAlignment.Center;
                name.Margin = new Thickness(7, 0, 0, 0);
                line.Children.Add(name);
                if (member == "你") roster.Children.Add(line);
                else
                {
                    line.Margin = new Thickness(0);
                    var open = TaskGroupButton("", "#171C25", "#303542", "#EDF0F7");
                    open.Content = line;
                    open.HorizontalContentAlignment = HorizontalAlignment.Left;
                    open.Padding = new Thickness(3, 1, 3, 1);
                    open.Margin = new Thickness(0, 0, 0, 9);
                    open.Cursor = Cursors.Hand;
                    open.IsEnabled = false;
                    open.ToolTip = "查看当前任务的 " + member + " 统一对话";
                    AutomationProperties.SetName(open, "打开 " + member + " 统一对话");
                    open.Click += delegate { if (openMemberHistory != null) openMemberHistory(member); };
                    memberHistoryButtons.Add(open);
                    roster.Children.Add(open);
                }
            }
            var left = new Border { Child = roster, BorderThickness = new Thickness(0, 0, 1, 0), BorderBrush = CreateBrush("#292D37") };
            layout.Children.Add(left);

            var panel = new DockPanel { LastChildFill = true, Background = CreateBrush("#101218"), Margin = new Thickness(0) };
            Grid.SetColumn(panel, 1); layout.Children.Add(panel);
            var heading = new Grid { Margin = new Thickness(13, 9, 13, 9) };
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var title = FollowCompact("任务群聊  /", 17, "#F5EBE7");
            title.FontWeight = FontWeights.SemiBold;
            title.VerticalAlignment = VerticalAlignment.Center;
            heading.Children.Add(title);
            var picker = new ComboBox { DisplayMemberPath = "Title", SelectedValuePath = "WorkId", Margin = new Thickness(12, 0, 9, 0),
                MinHeight = 33, FontSize = 14, ItemsSource = _services.WorkspaceStore.Read(WorkStore.Now.Date).Work.OrderBy(w => w.Title).ToList() };
            StyleTaskGroupPicker(picker);
            Grid.SetColumn(picker, 1);
            AutomationProperties.SetName(picker, "群聊任务");
            heading.Children.Add(picker);
            var active = FollowCompact("请选择任务", 12, "#9FE5CA");
            var badge = new Border { Child = active, Padding = new Thickness(8, 4, 8, 4), CornerRadius = new CornerRadius(7),
                VerticalAlignment = VerticalAlignment.Center, BorderBrush = CreateBrush("#507B84"), BorderThickness = new Thickness(1),
                Background = TaskGroupGradient("#3B3029", "#233447", "#1A3543") };
            Grid.SetColumn(badge, 2); heading.Children.Add(badge);
            var banner = new Border { Child = heading, Margin = new Thickness(12, 12, 12, 4), CornerRadius = new CornerRadius(11),
                BorderThickness = new Thickness(2), BorderBrush = TaskGroupGradient("#E4875E", "#A376CF", "#50C8EA"),
                Background = TaskGroupGradient("#382924", "#251E35", "#142D3D") };
            DockPanel.SetDock(banner, Dock.Top); panel.Children.Add(banner);

            var side = new StackPanel { Margin = new Thickness(11, 15, 11, 6) };
            var sideTitle = FollowCompact("群聊历史文件", 19, "#EEF1F8");
            sideTitle.FontWeight = FontWeights.Bold;
            side.Children.Add(sideTitle);
            var fileCaption = FollowText("仅显示当前任务群聊的文件", "#AAB6C8");
            fileCaption.FontSize = 11;
            fileCaption.Margin = new Thickness(0, 3, 0, 11);
            side.Children.Add(fileCaption);
            var filesPanel = new StackPanel();
            side.Children.Add(filesPanel);
            var right = new Border { Child = new ScrollViewer { Content = side, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                BorderBrush = CreateBrush("#2A3140"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
                Background = CreateBrush("#181D26"), Margin = new Thickness(4, 11, 9, 11) };
            Grid.SetColumn(right, 2); layout.Children.Add(right);
            layout.SizeChanged += delegate {
                double width = layout.ActualWidth;
                left.Visibility = width < 660 ? Visibility.Collapsed : Visibility.Visible;
                right.Visibility = width < 870 ? Visibility.Collapsed : Visibility.Visible;
                leftColumn.Width = new GridLength(left.Visibility == Visibility.Visible ? (width < 1040 ? 131 : 162) : 0);
                rightColumn.Width = new GridLength(right.Visibility == Visibility.Visible ? (width < 1040 ? 190 : 238) : 0);
                badge.Visibility = width < 490 ? Visibility.Collapsed : Visibility.Visible;
            };

            _selectTaskGroup = id => { picker.SelectedItem = picker.Items.OfType<WorkEvent>().FirstOrDefault(w=>w.WorkId==id); };
            Func<string> selectedWork = () => { var item=picker.SelectedItem as WorkEvent; return item==null?null:item.WorkId; };

            openMemberHistory = member => {
                var selected = picker.SelectedItem as WorkEvent;
                if (selected != null) OpenTaskGroupMemberHistory(selected, member);
            };

            var footer = new StackPanel { Margin = new Thickness(12, 8, 12, 16), MaxWidth = 1100 };
            DockPanel.SetDock(footer, Dock.Bottom);
            panel.Children.Add(footer);
            var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
            var options = WorkGroupLedger.Members.Select(m => {
                var label = new StackPanel { Orientation = Orientation.Horizontal };
                var icon = BuildRecipientIcon(m);
                icon.Margin = new Thickness(0, 0, 5, 0);
                label.Children.Add(icon);
                label.Children.Add(new TextBlock { Text = m, VerticalAlignment = VerticalAlignment.Center });
                var option = new CheckBox { Content = label, Tag = m, Foreground = CreateBrush("#E0E7F2"), IsChecked = m == "Dot", IsEnabled = m != "Dot",
                    Margin = new Thickness(0, 3, 16, 3), ToolTip = m == "Dot" ? "默认同步给 Dot；没有明确交办时不回复" : "仅投递到本任务的专属会话" };
                AutomationProperties.SetName(option, "选择 " + m);
                chips.Children.Add(option);
                return option;
            }).ToArray();
            Func<bool> quotationsReady = null;
            var composer = new ComposerState { IsTaskGroup = true, GroupRecipients = chips,
                CanSubmit = () => !_services.UsesDemoData && selectedWork() != null && (quotationsReady == null || !quotationsReady() || options.Any(o => (string)o.Tag != "Dot" && o.IsChecked == true)) };
            footer.Children.Add(BuildComposer(composer));
            var box = composer.Body;
            AutomationProperties.SetName(box, "群聊消息正文");
            var notice = FollowText("Dot 默认同步，只有明确交办才回复。其他成员需手动勾选。", "#94A3B8");
            footer.Children.Add(notice);
            var feed = new StackPanel { Margin = new Thickness(12, 12, 12, 10), MaxWidth = 1100 };
            var scroll = new ScrollViewer { Content = feed, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(scroll, "任务群聊历史");
            panel.Children.Add(scroll);

            var drafts = new Dictionary<string,HandoffDraft>();
            var quotations = new Dictionary<string,GroupHandoffPreview>();
            quotationsReady = () => { var id = selectedWork(); return id != null && quotations.ContainsKey(id); };
            var quoteText = FollowText("", "#BFC9DA");
            var quotePanel = new Expander { Header="WorkBuddy 引用 · 将随消息发送", Foreground=CreateBrush("#A9AFBC"),
                Content=new ScrollViewer { Content=quoteText, MaxHeight=145, VerticalScrollBarVisibility=ScrollBarVisibility.Auto },
                Visibility=Visibility.Collapsed };
            var removeQuote = TaskGroupButton("去掉引用", "#22242A", "#34363E", "#DCE6F4");
            removeQuote.HorizontalAlignment = HorizontalAlignment.Left;
            footer.Children.Insert(0,removeQuote);
            footer.Children.Insert(0,quotePanel);
            Action showQuote = () => {
                var work = selectedWork();
                GroupHandoffPreview quote = null;
                bool hasQuote = work != null && quotations.TryGetValue(work,out quote);
                quotePanel.Visibility = removeQuote.Visibility = hasQuote ? Visibility.Visible : Visibility.Collapsed;
                quoteText.Text = hasQuote ? quote.SourceText : "";
                quotePanel.IsExpanded = hasQuote;
            };
            removeQuote.Click += delegate { var work=selectedWork(); if(work!=null)quotations.Remove(work);showQuote();SyncComposerSend(composer); };
            showQuote();

            Action refreshRoster = () => {
                var work = selectedWork();
                foreach (var button in memberHistoryButtons) button.IsEnabled = work != null;
                foreach (var item in memberDots)
                {
                    bool bound = item.Key == "你";
                    if (!bound && work != null && !_services.UsesDemoData)
                    {
                        try { bound = TaskGroupTarget(work, item.Key) != null; }
                        catch (InvalidDataException) { }
                        catch (InvalidOperationException) { }
                        catch (IOException) { }
                    }
                    item.Value.Fill = CreateBrush(bound ? "#61D397" : "#626F81");
                    item.Value.ToolTip = item.Key == "你" ? "你" : bound ? "已绑定本任务（不代表在线）" : "未确认本任务绑定";
                }
            };
            var fileSourceAnchors = new Dictionary<string, FrameworkElement>();
            var fileReplyAnchors = new Dictionary<string, FrameworkElement>();
            Func<TaskGroupFile, FrameworkElement> fileAnchor = file => {
                FrameworkElement source;
                if (!String.IsNullOrEmpty(file.ReplyId) && fileReplyAnchors.TryGetValue(file.PostId + "|" + file.ReplyId, out source))
                    return source;
                return fileSourceAnchors.TryGetValue(file.PostId, out source) ? source : null;
            };
            string fileRevision = null;
            Action refresh = null;
            Action<List<TaskGroupFile>> refreshFiles = files => {
                var key = (selectedWork() ?? "") + "|" + String.Join("|", files.Select(f => f.Occurrence + f.Path + f.Member + f.At + String.Join(",", f.Occurrences)));
                if (fileRevision == key) return;
                fileRevision = key;
                filesPanel.Children.Clear();
                fileCaption.Text = selectedWork() == null ? "请选择任务查看文件" : files.Count + " 份 · 最新在上";
                if (files.Count == 0)
                    filesPanel.Children.Add(FollowText(selectedWork() == null ? "选择任务后显示文件。" : "这个群聊还没有历史文件。", "#AAB6C8"));
                foreach (var file in files)
                {
                    var row = new StackPanel();
                    var accent = TaskGroupAccent(file.Member);
                    var head = new DockPanel { Background = Brushes.Transparent };
                    string fileType, fileTypeColor;
                    var icon = BuildDocumentFileIcon(file.Name, false, out fileType, out fileTypeColor);
                    icon.Margin = new Thickness(0, 1, 8, 0);
                    icon.VerticalAlignment = VerticalAlignment.Top;
                    DockPanel.SetDock(icon, Dock.Left);
                    head.Children.Add(icon);
                    var label = new StackPanel();
                    var titleText = FollowText(file.Name, "#EDF2FA"); titleText.FontWeight = FontWeights.SemiBold;
                    label.Children.Add(titleText);
                    var time = TaskGroupFileTime(file.At);
                    var stamp = time == DateTimeOffset.MinValue ? "" : " · " + time.ToLocalTime().ToString("MM-dd HH:mm");
                    var author = FollowText(file.Member + (file.Member == "你" ? " · 发送" : " · 回复") + stamp, accent);
                    author.FontSize = 11;
                    label.Children.Add(author);
                    head.Children.Add(label);
                    var fileWork = selectedWork();
                    var remove = TaskGroupButton("×", "#1C2029", "#303745", "#CBD5E1");
                    remove.Padding = new Thickness(0);
                    remove.Width = 23; remove.Height = 23; remove.VerticalAlignment = VerticalAlignment.Top;
                    remove.Margin = new Thickness(4, 0, 0, 0);
                    remove.ToolTip = "移除右栏记录，不删除原文件或聊天消息";
                    AutomationProperties.SetName(remove, "移除文件记录 " + file.Name);
                    remove.Click += delegate {
                        if (selectedWork() != fileWork || fileWork == null) return;
                        try { fileIndex.Remove(fileWork, file); refresh(); }
                        catch (IOException e) { notice.Text = "未能移除记录：" + e.Message; }
                        catch (UnauthorizedAccessException e) { notice.Text = "未能移除记录：" + e.Message; }
                    };
                    var top = new DockPanel();
                    DockPanel.SetDock(remove, Dock.Right);
                    top.Children.Add(remove);
                    top.Children.Add(head);
                    row.Children.Add(top);
                    if (file.Path != null)
                    {
                        head.Cursor = Cursors.Hand;
                        head.ToolTip = "拖到群聊输入框，添加为附件";
                        EnableAttachmentDrag(head, file.Path, available: () => selectedWork() == fileWork && box.IsEnabled,
                            displayName: file.Name);
                    }
                    var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
                    bool openDocument = file.Path == null || ResultLocalPath(file.Path) != null;
                    var open = TaskGroupButton(openDocument ? "打开" : "所在文件夹", "#27354D", "#415975", "#DBE8F8");
                    open.IsEnabled = file.Path != null;
                    AutomationProperties.SetName(open, (openDocument ? "打开文件 " : "定位文件夹 ") + file.Name);
                    open.Click += delegate {
                        if (file.Path == null || !File.Exists(file.Path)) { notice.Text = "本机文件不可用：" + file.Name; return; }
                        if (!openDocument)
                        {
                            try
                            {
                                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.GetDirectoryName(file.Path)) { UseShellExecute = true });
                            }
                            catch (System.ComponentModel.Win32Exception e) { notice.Text = "打开文件夹失败：" + e.Message; }
                            catch (IOException e) { notice.Text = "打开文件夹失败：" + e.Message; }
                            return;
                        }
                        if (IsAttachmentImage(Path.GetExtension(file.Path))) ShowAttachmentPreview(file.Name, file.Path, null, Window.GetWindow(open));
                        else UseWorkLink(file.Path, true);
                    };
                    actions.Children.Add(open);
                    if (file.Path == null) actions.Children.Add(FollowText("  本机副本不可用", "#AAB6C8"));
                    if (fileAnchor(file) != null)
                    {
                        var locate = TaskGroupButton("定位消息", "#202938", "#364257", "#B8CCE7");
                        locate.Margin = new Thickness(5, 0, 0, 0);
                        AutomationProperties.SetName(locate, "定位文件消息 " + file.Name);
                        locate.Click += delegate {
                            var source = fileAnchor(file);
                            if (source != null) source.BringIntoView();
                        };
                        actions.Children.Add(locate);
                    }
                    row.Children.Add(actions);
                    var card = TaskGroupCard(row);
                    card.BorderBrush = CreateBrush(accent);
                    card.BorderThickness = new Thickness(3, 1, 1, 1);
                    filesPanel.Children.Add(card);
                }
            };
            string previous = null, revision = null;
            bool sending = false, changing = false;
            refresh = () => {
                var work = selectedWork();
                if (work == null)
                {
                    feed.Children.Clear();
                    fileSourceAnchors.Clear();
                    fileReplyAnchors.Clear();
                    feed.Children.Add(FollowText("请选择一项工作，群聊记录不会跨工作共享。", "#9AAAC0"));
                    fileSourceAnchors.Clear();
                    fileReplyAnchors.Clear();
                    active.Text = "请选择任务";
                    refreshFiles(new List<TaskGroupFile>());
                    return;
                }
                try {
                    var task = _services.Conversation.Work(work);
                    active.Text = String.IsNullOrWhiteSpace(task.Status) ? "当前任务" : task.Status;
                    var history = ledger.Read(work, null);
                    var posts = history.Skip(Math.Max(0, history.Count - 100)).ToList();
                    var tickets = new HashSet<string>(history.SelectMany(p => p.Deliveries).Select(d => d.Ticket).Where(t => t != null));
                    var requests = tickets.Count == 0 ? new List<RequestItem>() : _dispatch.Read().Where(q => q.WorkId == work && tickets.Contains(q.Id)).ToList();
                    var timeline = tickets.Count == 0 ? new List<ConversationMessage>() : _services.Conversation.Timeline(work, saveReplyFiles: false)
                        .Where(x => x.QuestionId != null && x.QuestionId.EndsWith(":request", StringComparison.Ordinal) &&
                            tickets.Contains(x.QuestionId.Substring(0, x.QuestionId.Length - 8))).ToList();
                    var next = work + "|" + String.Join("|", posts.SelectMany(p => p.Deliveries).Select(x => x.Ticket + x.State + x.Detail))
                        + "|" + String.Join("|", requests.Select(x => x.Id + x.UpdatedAt)) + "|" + String.Join("|", timeline.Select(x => x.Id + x.Text));
                    var groupFiles = TaskGroupFiles(work, _services.DataDirectory, history, requests, timeline);
                    var dotFiles = groupFiles.Where(f => f.Member == "Dot" && f.ReplyId != null)
                        .ToLookup(f => f.PostId + "|" + f.ReplyId, StringComparer.Ordinal);
                    next += "|" + String.Join("|", dotFiles.SelectMany(g => g).Select(f => f.Occurrence + ":" + (f.Path != null)));
                    var files = fileIndex.Visible(work, groupFiles);
                    if (revision == next) { refreshFiles(files); return; }
                    revision = next;
                    bool bottom = scroll.ScrollableHeight - scroll.VerticalOffset < 30;
                    feed.Children.Clear();
                    fileSourceAnchors.Clear();
                    fileReplyAnchors.Clear();
                    if (posts.Count == 0) feed.Children.Add(FollowText("还没有群聊消息。可先发一条短消息给指定成员。","#9AAAC0"));
                    foreach (var post in posts) {
                        StackPanel postContent;
                        var postCard = TaskGroupMessage("你", "你  ·  " + String.Join(" / ", post.Deliveries.Select(d => d.Member)) +
                            "  ·  " + TaskGroupTime(post.CreatedAt), true, out postContent);
                        if (!String.IsNullOrWhiteSpace(post.Body))
                        {
                            var body = FollowText(post.Body, "#E9EDF5");
                            body.Margin = new Thickness(0, 4, 0, 0);
                            AddTaskGroupMessageActions(postContent, body, post.Body, post.Body, work + "|" + post.Id, true, true);
                        }
                        feed.Children.Add(postCard);
                        fileSourceAnchors[post.Id] = postCard;
                        foreach (var name in post.AttachmentNames ?? new string[0])
                            postContent.Children.Add(FollowText("附件 · " + name, "#AAB8CE"));
                        foreach (var row in post.Deliveries)
                        {
                            var request = requests.FirstOrDefault(r => r.Id == row.Ticket);
                            var verifiedTicket = WorkGroupLedger.MatchesTicket(post, row, request);
                            string state = WorkGroupLedger.DeliveryState(post, row, request);
                            var replies = timeline.Where(r => WorkGroupLedger.MayDisplayReply(post, row, request, r)).ToList();
                            StackPanel replyContent;
                            var replyCard = TaskGroupMessage(row.Member,
                                row.Member + "  ·  " + state + "  ·  " + TaskGroupTime(request == null ? post.CreatedAt : request.UpdatedAt),
                                false, out replyContent);
                            var details = String.Join("  ·  ", new[] { row.Ticket, row.Detail }.Where(x => !String.IsNullOrEmpty(x)));
                            if (details.Length > 0)
                            {
                                var detail = new Expander { Header = "投递详情", Content = FollowText(details, "#B9C8DD"),
                                    Foreground = CreateBrush("#B9C8DD"), FontSize = 11, Margin = new Thickness(0, 5, 0, 2) };
                                replyContent.Children.Add(detail);
                            }
                            feed.Children.Add(replyCard);
                            bool replyHeaderAvailable = true;
                            foreach (var reply in replies)
                            {
                                var display = ConversationDisplay.ReplyBodyForDisplay(reply);
                                var anchor = new StackPanel();
                                if (!String.IsNullOrWhiteSpace(display))
                                {
                                    Action render;
                                    var text = TaskGroupModelReplyBody(reply, display, out render);
                                    text.Margin = new Thickness(0, 5, 0, 1);
                                    if (replyHeaderAvailable)
                                    {
                                        AddTaskGroupMessageActions(replyContent, text, display, ConversationDisplay.OriginalMessageText(reply),
                                            work + "|" + post.Id + "|" + reply.Id, false, true, renderBody: render);
                                        replyHeaderAvailable = false;
                                    }
                                    else AddTaskGroupMessageActions(anchor, text, display, ConversationDisplay.OriginalMessageText(reply),
                                        work + "|" + post.Id + "|" + reply.Id, false, false, renderBody: render);
                                }
                                replyContent.Children.Add(anchor);
                                if (row.Member == "Dot" && !String.IsNullOrEmpty(reply.Id))
                                    AddTaskGroupDotAttachments(anchor, dotFiles[post.Id + "|" + reply.Id]);
                                if (!String.IsNullOrEmpty(reply.Id)) fileReplyAnchors[post.Id + "|" + reply.Id] = replyHeaderAvailable || anchor.Children.Count > 0 ? (FrameworkElement)anchor : replyCard;
                                if (row.Member != "WorkBuddy" || !verifiedTicket ||
                                    (request.State != "待验收" && request.State != "已完成")) continue;
                                var cite = TaskGroupButton("引用到草稿", "#191A1E", "#34363E", "#DCE6F4");
                                cite.HorizontalAlignment = HorizontalAlignment.Left;
                                cite.Click += delegate {
                                    if(sending || selectedWork() != work) return;
                                    try {
                                        quotations[work] = ledger.PreviewWorkBuddyHandoff(work, post.Id, reply.Id,
                                            w => _services.Conversation.Timeline(w,false),
                                            t => _dispatch.Read().SingleOrDefault(q=>q.WorkId==work && q.Id==t));
                                        foreach(var o in options)o.IsChecked = (string)o.Tag == "Dot";
                                        showQuote(); SyncComposerSend(composer); box.Focus();
                                        notice.Text = "已引用，未发送。请填写指令并重新勾选接收成员。";
                                    }catch(InvalidDataException e){ notice.Text=e.Message; }
                                };
                                replyContent.Children.Add(cite);
                            }
                        }
                    }
                    refreshFiles(files);
                    if(bottom)scroll.ScrollToEnd();
                }catch(Exception e){notice.Text="读取群聊失败："+e.Message;}
            };
            Action update = () => SyncComposerSend(composer);
            composer.Submit = async () => {
                if (!composer.Send.IsEnabled || sending) return;
                var work = selectedWork();
                var files = composer.Files.ToArray();
                var body = box.Text;
                if (String.IsNullOrWhiteSpace(body) && files.Length != 0) body = "请查看附件。";
                GroupHandoffPreview quote; quotations.TryGetValue(work,out quote);
                var selected = options.Where(o=>o.IsChecked == true).Select(o=>(string)o.Tag).ToArray();
                sending = composer.Sending = true; picker.IsEnabled = false; box.IsEnabled = false; chips.IsEnabled = false; update();
                try {
                    var post = await Task.Run(() => {
                        var group = quote == null
                            ? WorkGroupLedger.Create(work, body, selected, m => TaskGroupTarget(work,m))
                            : ledger.CreateHandoff(work, body, selected, m => TaskGroupTarget(work,m), quote,
                                w => _services.Conversation.Timeline(w,false),
                                t => _dispatch.Read().SingleOrDefault(q=>q.WorkId==work && q.Id==t));
                        group.AttachmentNames = files.Select(f => f.Name).ToArray();
                        ledger.Save(group);
                        foreach (var route in group.Deliveries) {
                            route.State = "登记中";
                            if (route.Member != "Codex") route.Ticket = WorkGroupLedger.QueueKey(group, route);
                            ledger.Save(group);
                            bool registered = false;
                            try { route.Ticket = RegisterTaskGroupDelivery(group,route,files); route.State = "已登记"; registered = true; }
                            catch(Exception e){ route.State = "登记未确认，未重试"; route.Detail = e.Message; }
                            ledger.Save(group);
                            if (!registered) continue;
                            try {
                                if (route.Member == "Codex") _services.Coordination.Notify(route.Ticket);
                                else if (route.Member == "DeepSeek" || route.Member == "Gemini") _services.Web(route.Member).Notify(route.Ticket);
                            }catch(Exception e){route.State="已登记，待核对";route.Detail=e.Message;ledger.Save(group);}
                        }
                        return group;
                    });
                    box.Clear(); composer.Files.Clear(); RefreshHandoffFiles(composer); drafts.Remove(work); quotations.Remove(work); showQuote(); revision=null;
                    notice.Text = "已登记 " + post.Deliveries.Count(d=>d.State.StartsWith("已登记",StringComparison.Ordinal)) + "/" + selected.Length + "。登记不等于已送达。";
                }catch(Exception e){notice.Text="群聊操作中断，请查记录后再操作，不要重复发送："+e.Message;}
                finally { sending=composer.Sending=false;picker.IsEnabled=true;box.IsEnabled=true;chips.IsEnabled=true;update();refresh();}
            };
            picker.SelectionChanged += delegate {
                if(previous!=null)drafts[previous]=new HandoffDraft { Body=box.Text, Files=composer.Files.ToArray() };
                previous=selectedWork();
                changing=true;
                composer.GroupDraftVersion++;
                composer.Work = picker.SelectedItem as WorkEvent;
                HandoffDraft draft;
                if (previous == null || !drafts.TryGetValue(previous, out draft)) draft = null;
                composer.Files.Clear();
                if (draft != null) composer.Files.AddRange(draft.Files);
                box.Text = draft == null ? "" : draft.Body;
                RefreshHandoffFiles(composer);
                foreach(var o in options)o.IsChecked = (string)o.Tag == "Dot";
                changing=false;revision=null;showQuote();update();refreshRoster();refresh();
            };
            box.TextChanged += delegate {if(!changing)update();};
            foreach(var o in options){o.Checked+=delegate{update();};o.Unchecked+=delegate{update();};}
            var timer = new DispatcherTimer { Interval=TimeSpan.FromSeconds(4) };
            timer.Tick+=delegate {if(!sending)refresh();};
            layout.Loaded+=delegate {timer.Start();refreshRoster();refresh();};layout.Unloaded+=delegate {timer.Stop();};
            update();return layout;
        }
    }
}