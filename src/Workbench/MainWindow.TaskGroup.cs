using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
        private Action _refreshTaskGroupPicker;
        private Action<string, AgentWorkflowTemplate> _openTaskGroupWorkflow;

        private string TaskGroupTarget(string work,string member)
        {
            return _services.BotTarget(work,member);
        }

        private Button BuildTaskGroupNavigation(ControlTemplate template)
        {
            var button = new Button { Content = WorkspaceLabel("群聊","T3code",NavInk), Template = template, Tag = false, Height = 38,
                Cursor = Cursors.Hand, FontSize = 13.5, Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(0, 0, 0, 2), HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center, Foreground = CreateBrush(NavInk), Background = Brushes.Transparent };
            AutomationProperties.SetName(button, "T3code 任务群聊");
            button.Click += delegate { _groupInitialWorkId = _followWorkId; SwitchView(TaskGroupView); };
            return _taskGroupNav = button;
        }

        private void SetTaskGroupSelected(bool active)
        {
            if (_taskGroupNav == null) return;
            _taskGroupNav.Tag = active;
            _taskGroupNav.Background = active ? CreateBrush(NavSelection) : Brushes.Transparent;
            _taskGroupNav.Foreground = active ? Brushes.White : CreateBrush(NavInk);
        }

        private void ShowTaskGroup()
        {
            if (_taskGroup == null) _taskGroup = BuildTaskGroup();
            else if (_contentHost.Content != _taskGroup || _groupInitialWorkId != null) _refreshTaskGroupPicker();
            if (_contentHost.Content != _taskGroup) _contentHost.Content = _taskGroup;
            if (_groupInitialWorkId != null && _selectTaskGroup != null) _selectTaskGroup(_groupInitialWorkId);
            _groupInitialWorkId = null;
        }

        private GroupPost RegisterGroupPost(WorkGroupLedger ledger, GroupPost group, RequestFileDraft[] files, bool wakeViaCodex = false)
        {
            group.AttachmentNames = files.Select(f => f.Name).ToArray();
            if (wakeViaCodex)
                group.DotWakeMode = CodexDotWake.Mode;
            ledger.Save(group);
            foreach (var route in group.Deliveries) {
                route.State = "登记中";
                if (route.Member != "Codex") route.Ticket = WorkGroupLedger.QueueKey(group, route);
                ledger.Save(group);
                try { route.Ticket = RegisterTaskGroupDelivery(group,route,files); route.State = "已登记"; }
                catch(Exception e){ route.State = "登记未确认，未重试"; route.Detail = e.Message; }
                ledger.Save(group);
            }

            // Finish registering every recipient before starting either network delivery.
            var dot = group.Deliveries.SingleOrDefault(d => d.Member == "Dot" && d.State == "已登记");
            Task<string> dotWake = wakeViaCodex && dot != null ? StartTaskGroupDotWake(group, dot) : null;
            foreach (var route in group.Deliveries.Where(d => d.State == "已登记"))
            {
                try {
                    if (route.Member == "Codex") _services.Coordination.Notify(route.Ticket);
                    else if (route.Member == "DeepSeek" || route.Member == "Gemini") _services.Web(route.Member).Notify(route.Ticket);
                }catch(Exception e){route.State="已登记，待核对";route.Detail=e.Message;ledger.Save(group);}
            }
            if (dotWake != null)
            {
                dot.Detail = dotWake.GetAwaiter().GetResult();
                ledger.Save(group);
            }
            return group;
        }

        private Task<string> StartTaskGroupDotWake(GroupPost group, GroupDelivery dot)
        {
            try
            {
                var store = _services.WorkspaceStore;
                CodexDotWake.EnsureFastIndex(store.DirectoryPath, group);
                var relay = new CodexDesktopRelay(store);
                var entry = relay.StageDotWake(group);
                // The persisted ticket is recoverable if the application exits while the other recipient is notified.
                return Task.Run(() => {
                    try
                    {
                        relay.AdvanceProgramWake(entry.Ticket, guide: true);
                        return CodexDesktopRelay.DotWakeDetail(store.DirectoryPath, group, dot);
                    }
                    catch (Exception e) { return "Dot 唤醒待核对：" + e.Message; }
                });
            }
            catch (Exception e) { return Task.FromResult("Dot 唤醒登记待核对：" + e.Message); }
        }

        private string RegisterTaskGroupDelivery(GroupPost post, GroupDelivery route, IList<RequestFileDraft> files)
        {
            if (route.BotId == null && _services.BotTarget(post.WorkId, route.Member) != route.Target)
                throw new InvalidDataException("会话绑定已经变化。没有发送。");
            string title = "T3code · " + GetHandoffTitle(post.Body);
            if (route.BotId != null)
            {
                if (BotTargets.Supports(route.Member))
                    return _services.Conversation.BotRoutes.Register(_dispatch,post,route,title,files);
                if (route.Member != "Codex") throw new InvalidDataException("成员类型无效。");
                var mode = _services.Conversation.GeminiFirstState(post.WorkId);
                if (mode.Enabled && !mode.Sidecar) throw new InvalidDataException("请先在协作面板批准 Gemini 方案。");
                return _services.Coordination.RegisterRole(post,route,title,files).Id;
            }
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


        private static string TaskGroupAccent(string member)
        {
            switch (member)
            {
                case "Codex": return "#6D40BD";
                case "WorkBuddy": return "#98440B";
                case "Gemini": return "#953694";
                case "DeepSeek": return "#2155BC";
                case "Dot": return "#087454";
                default: return "#295C83";
            }
        }

        private static string TaskGroupTime(string stamp)
        {
            DateTimeOffset time;
            return DateTimeOffset.TryParse(stamp, out time) ? time.ToLocalTime().ToString("HH:mm") : "";
        }

        private static Border TaskGroupCard(UIElement child, string fill = "#FFFFFF")
        {
            return new Border { Child = child, Background = CreateBrush(fill), BorderBrush = CreateBrush("#E5E7EB"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 9) };
        }

        private static FrameworkElement TaskGroupAvatar(string member, double size)
        {
            return new Border
            {
                Width = size, Height = size, CornerRadius = new CornerRadius(7), Background = CreateBrush("#F7F8FA"),
                Child = new Viewbox { Width = size * .7, Height = size * .7, Child = BuildRecipientIcon(member) }
            };
        }

        private Grid TaskGroupMessage(string member, string meta, bool own, out StackPanel content)
        {
            if(!own)return GroupReplyFrame(member,meta,null,null,false,out content);
            var frame=new DockPanel();
            var badge=new Border {
                Width=27, Height=27, CornerRadius=new CornerRadius(14), Background=CreateBrush("#303B51"),
                Child=new TextBlock {Text="你",Foreground=Brushes.White,HorizontalAlignment=HorizontalAlignment.Center,
                    VerticalAlignment=VerticalAlignment.Center},VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,0,9,0)};
            DockPanel.SetDock(badge,Dock.Left);frame.Children.Add(badge);
            content=new StackPanel();
            var header=FollowCompact(meta,12.5,WorkspacePalette.AccentText);
            header.FontWeight=FontWeights.SemiBold;
            header.TextWrapping=TextWrapping.Wrap;
            content.Children.Add(header);frame.Children.Add(content);
            var row=new Grid {Margin=new Thickness(0,10,0,6)};
            row.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(86,GridUnitType.Star)});
            row.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(14,GridUnitType.Star),MinWidth=24});
            var bubble=new Border {HorizontalAlignment=HorizontalAlignment.Left,CornerRadius=new CornerRadius(4,14,14,14),
                Background=CreateBrush("#F1EEFF"),BorderBrush=CreateBrush("#E2DBFF"),
                BorderThickness=new Thickness(1),Padding=new Thickness(11,9,11,9),Child=frame};
            AutomationProperties.SetAutomationId(bubble,"group-message-self");
            row.Children.Add(bubble);
            return row;
        }
        // Presentation only: fold the visible body, keep the original and attachments intact.
        private readonly Dictionary<string, bool> _taskGroupMessageExpansion = new Dictionary<string, bool>(StringComparer.Ordinal);

        private void AddTaskGroupMessageActions(StackPanel content, FrameworkElement body, string display,
            string original, string key, bool own, bool useCardHeader, Func<string, Task<bool>> writeClipboard = null,
            Action renderBody = null, IList<FrameworkElement> embedded = null, string summaryLine = null)
        {
            if (String.IsNullOrWhiteSpace(display)) return;
            var header = new DockPanel();
            var toggle = TaskGroupButton("", "#F7F8FA", "#D3D8E0", "#303949");
            toggle.Width = 26;
            toggle.Height = toggle.MinHeight = 24;
            toggle.Padding = new Thickness(0);
            toggle.Margin = own ? new Thickness(4,0,0,2) : new Thickness(0,0,4,2);
            toggle.Cursor = Cursors.Hand;
            DockPanel.SetDock(toggle, own ? Dock.Right : Dock.Left);
            header.Children.Add(toggle);
            var copy = BuildConversationCopyButton(String.IsNullOrWhiteSpace(original) ? display : original,
                own ? "复制请求原文" : "复制全部回复", writeClipboard ?? QueueConversationClipboardWrite, true);
            copy.Margin = own ? new Thickness(7,0,0,2) : new Thickness(0,0,7,2);
            DockPanel.SetDock(copy, own ? Dock.Right : Dock.Left);
            if(own)header.Children.Add(copy);
            else{
                copy.Margin=new Thickness(0,0,4,0);
                toggle.Margin=new Thickness(0,0,10,0);
                header.Children.Insert(0,copy);
            }
            if (useCardHeader)
            {
                var identity = content.Children[0];
                content.Children.RemoveAt(0);
                header.Children.Add(identity);
                content.Children.Insert(0, header);
            }
            else content.Children.Add(header);

            string compact = display.Trim();
            var synopsis=summaryLine??compact;
            int newline = synopsis.IndexOfAny(new[] { '\r', '\n' });
            var firstLine = newline < 0 ? synopsis : synopsis.Substring(0, newline);
            var chars = new System.Globalization.StringInfo(firstLine);
            int count = chars.LengthInTextElements;
            string previewText = chars.SubstringByTextElements(0, Math.Min(120, count)) + " …";
            var preview = FollowCompact(previewText, 12, "#535D6D");
            preview.TextWrapping = TextWrapping.NoWrap;
            preview.TextTrimming = TextTrimming.CharacterEllipsis;
            preview.Margin = new Thickness(0, 4, 0, 1);
            content.Children.Add(preview);
            if(embedded==null)content.Children.Add(body);
            bool expanded;
            if (String.IsNullOrEmpty(key) || !_taskGroupMessageExpansion.TryGetValue(key, out expanded))
                expanded = compact.Length <= 240 && compact.Split('\n').Length <= 4;
            Action render = delegate {
                if (expanded && renderBody != null) renderBody();
                foreach(var item in embedded ?? new[]{body})item.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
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

        private sealed class TaskGroupCountVisibility : System.Windows.Data.IValueConverter
        {
            public object Convert(object value, Type type, object parameter, System.Globalization.CultureInfo culture)
            { return String.IsNullOrEmpty(value as string) ? Visibility.Collapsed : Visibility.Visible; }
            public object ConvertBack(object value, Type type, object parameter, System.Globalization.CultureInfo culture)
            { return System.Windows.Data.Binding.DoNothing; }
        }

        private static FrameworkElementFactory TaskGroupPickerUnreadPill(string name, bool selected)
        {
            var pill = new FrameworkElementFactory(typeof(Border), name);
            pill.SetValue(Border.BackgroundProperty, CreateBrush(WorkspacePalette.Red));
            pill.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
            pill.SetValue(Border.PaddingProperty, new Thickness(6, 1, 6, 1));
            pill.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
            pill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            pill.SetValue(UIElement.IsHitTestVisibleProperty, false);
            var count = new FrameworkElementFactory(typeof(TextBlock));
            count.SetValue(TextBlock.ForegroundProperty, CreateBrush("#FFF5F3"));
            count.SetValue(TextBlock.FontSizeProperty, 11.0);
            var path = selected ? "SelectedItem.CountLabel" : "CountLabel";
            var label = new System.Windows.Data.Binding(path) { TargetNullValue = "" };
            var show = new System.Windows.Data.Binding(path) { Converter = new TaskGroupCountVisibility(), FallbackValue = Visibility.Collapsed };
            if (selected) label.RelativeSource = show.RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent;
            count.SetBinding(TextBlock.TextProperty, label);
            pill.SetBinding(UIElement.VisibilityProperty, show);
            pill.AppendChild(count);
            return pill;
        }

        private static void StyleTaskGroupPicker(ListBox picker)
        {
            picker.BorderThickness = new Thickness(0);
            picker.Background = Brushes.Transparent;
            ScrollViewer.SetHorizontalScrollBarVisibility(picker,ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(picker,ScrollBarVisibility.Auto);
            picker.ItemContainerStyle = GroupChannelStyle();
            var option = new FrameworkElementFactory(typeof(DockPanel));
            var pill = TaskGroupPickerUnreadPill("MenuUnreadPill", false);
            pill.SetValue(DockPanel.DockProperty, Dock.Right);
            pill.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 1, 0));
            option.AppendChild(pill);
            var hash = new FrameworkElementFactory(typeof(TextBlock));
            hash.SetValue(TextBlock.TextProperty,"#");
            hash.SetValue(TextBlock.FontSizeProperty,14.5);
            hash.SetValue(TextBlock.FontWeightProperty,FontWeights.Medium);
            hash.SetValue(FrameworkElement.MarginProperty,new Thickness(0,0,7,0));
            hash.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
            hash.SetValue(UIElement.OpacityProperty,.72);
            hash.SetValue(DockPanel.DockProperty,Dock.Left);
            option.AppendChild(hash);
            var title = new FrameworkElementFactory(typeof(TextBlock));
            title.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Name"));
            title.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            title.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            option.AppendChild(title);
            picker.ItemTemplate = new DataTemplate { VisualTree = option };
        }


        private sealed class TaskGroupFile
        {
            internal string PostId, Name, Path, Member, ReplyId, At, Occurrence, Provider, Subject, Size;
            internal List<TaskGroupFile> OtherSources;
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
                    lock (hashes) if (hashes.TryGetValue(path, out cached) && cached.Item1 == size && cached.Item2 == stamp)
                        return cached.Item3;
                    string hash;
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                        hash = Convert.ToBase64String(sha.ComputeHash(stream));
                    f.Refresh();
                    if (!f.Exists || f.Length != size || f.LastWriteTimeUtc != stamp) return null;
                    lock (hashes) hashes[path] = Tuple.Create(size, stamp, hash);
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
                    file.Size = TaskGroupFileSize(file.Path);
                    string digest = names[file.Name].Count() > 1 ? Digest(file.Path) : null;
                    // Without verified bytes, never guess that two same-name versions match.
                    string identity = digest == null ? null : file.Name.ToUpperInvariant() + "\n" + digest;
                    TaskGroupFile earlier;
                    if (identity != null && byContent.TryGetValue(identity, out earlier))
                    {
                        earlier.Occurrences.Add(file.Occurrence);
                        earlier.OtherSources.Add(file);
                        continue;
                    }
                    file.Occurrences = new List<string> { file.Occurrence };
                    file.OtherSources = new List<TaskGroupFile>();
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

        private static string TaskGroupMenuLocalFile(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || path.IndexOf('"') >= 0) return null;
            Uri uri;
            if (!Uri.TryCreate(path, UriKind.Absolute, out uri) || !uri.IsFile || uri.IsUnc) return null;
            return File.Exists(uri.LocalPath) ? uri.LocalPath : null;
        }

        private void BindTaskGroupFileMenu(FrameworkElement element, TaskGroupFile file,
            Func<TaskGroupFile, bool> addToDraft = null)
        {
            if (file == null || TaskGroupMenuLocalFile(file.Path) == null) return;
            bool isImage = IsAttachmentImage(Path.GetExtension(file.Path));
            var menu = new ContextMenu { Padding = new Thickness(5) };
            Action<string, string, Action<string>> add = (label, glyph, operation) => {
                var item = new MenuItem { Header = label, Icon = new TextBlock {
                    Text = glyph, FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center } };
                item.Click += delegate {
                    var path = TaskGroupMenuLocalFile(file.Path);
                    var owner = Window.GetWindow(element);
                    if (path == null)
                    {
                        MessageBox.Show(owner ?? this, "本机文件已移动或不可用。", "附件");
                        return;
                    }
                    try { operation(path); }
                    catch (Exception ex)
                    {
                        if (!(ex is IOException || ex is UnauthorizedAccessException ||
                            ex is System.ComponentModel.Win32Exception || ex is System.Runtime.InteropServices.COMException ||
                            ex is InvalidOperationException || ex is ArgumentException)) throw;
                        MessageBox.Show(owner ?? this, "未能完成操作：" + ex.Message, "附件");
                    }
                };
                menu.Items.Add(item);
            };
            if (addToDraft != null)
            {
                add("添加到群聊输入框", "＋", path => {
                    if (!addToDraft(file))
                        MessageBox.Show(Window.GetWindow(element) ?? this, "当前任务已切换或正在发送。", "附件");
                });
                menu.Items.Add(new Separator());
            }
            add(isImage ? "复制图像" : "复制文件", "⧉", path => {
                var contents = new DataObject(DataFormats.FileDrop, new[] { path });
                if (isImage)
                {
                    var bitmap = DecodeAttachmentBitmap(path, null, Int32.MaxValue);
                    if (bitmap != null) contents.SetImage(bitmap);
                }
                Clipboard.SetDataObject(contents, true);
            });
            add("在文件夹中显示", "↗", path => {
                var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer, "/select,\"" + path + "\"") {
                    UseShellExecute = true
                });
            });
            element.ContextMenu = menu;
        }

        private void OpenTaskGroupDocument(string path)
        {
            if (!String.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
            { UseWorkLink(path, true); return; }
            var local = TaskGroupMenuLocalFile(path);
            if (local == null) { ShowBanner("压缩包已移动或不可用。", true); return; }
            try
            {
                var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer, "/select,\"" + local + "\"") {
                    UseShellExecute = true
                });
            }
            catch (System.ComponentModel.Win32Exception error) { ShowBanner("定位压缩包失败。" + error.Message, true); }
        }

        private void AddTaskGroupMessageAttachments(StackPanel content, IEnumerable<TaskGroupFile> files,
            Func<bool> canDrag = null, Func<TaskGroupFile, bool> addToDraft = null, IDictionary<string,FrameworkElement> anchors = null)
        {
            foreach (var file in files)
            {
                var card = new DockPanel { Margin = new Thickness(0,6,0,0), HorizontalAlignment = HorizontalAlignment.Left };
                string fileType, fileTypeColor;
                var icon = BuildDocumentFileIcon(file.Name, false, out fileType, out fileTypeColor, galleryIcon: true);
                icon.Margin = new Thickness(0, 0, 6, 0);
                card.Children.Add(icon);
                var button = TaskGroupButton((file.Path == null ? "附件不可用 · " : "") + file.Name,
                    "#FFFFFF", "#D3D8E0", "#303949");
                button.Content = FollowText((file.Path == null ? "附件不可用 · " : "") + file.Name,WorkspacePalette.Ink);
                if (anchors != null && file.Occurrence != null) anchors[file.Occurrence] = button;
                button.IsEnabled = file.Path != null;
                AutomationProperties.SetName(button, "打开" + (file.ReplyId == null ? "消息" : "回复") + "附件 " + file.Name);
                if (file.Path != null && canDrag != null)
                {
                    button.ToolTip = "点击打开；拖到当前群聊输入框，加入草稿附件";
                    card.Background = Brushes.Transparent;
                    card.Cursor = Cursors.Hand;
                    EnableAttachmentDrag(card, file.Path, available: canDrag, displayName: file.Name);
                }
                button.Click += delegate {
                    if (file.Path == null || !File.Exists(file.Path)) return;
                    if (IsAttachmentImage(Path.GetExtension(file.Path))) ShowAttachmentPreview(file.Name, file.Path, null, Window.GetWindow(button));
                    else OpenTaskGroupDocument(file.Path);
                };
                BindTaskGroupFileMenu(button, file, addToDraft);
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
                var notice=GroupMonitorNotice.From(post,null,false);
                var subject=notice==null?post.Body:notice.Display;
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
                    rows.Add(new TaskGroupFile { PostId = post.Id, Name = name, Path = available, Member = notice==null?"你":"群监控", At = post.CreatedAt, Subject = subject,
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
                                Path = File.Exists(archived) ? archived : null, Member = item.Route.BotName ?? "Dot", Provider = "Dot", Subject = subject, ReplyId = reply.Id, At = reply.RecordedAt,
                                Occurrence = DispatchQueue.DotHash(post.Id + "|reply|" + reply.Id + "|" + archived.ToUpperInvariant()) });
                            seen.Add(archived);
                        }
                        foreach (var file in local.Concat(artifacts))
                        {
                            var path = TaskGroupReplyFilePath(file.Value, data, file.Verified);
                            if (path == null || !seen.Add(path)) continue;
                            rows.Add(new TaskGroupFile { PostId = post.Id, Name = System.IO.Path.GetFileName(path),
                                Path = File.Exists(path) ? path : null, Member = item.Route.BotName ?? item.Route.Member, Provider = item.Route.Member, Subject = subject, ReplyId = reply.Id, At = reply.RecordedAt,
                                Occurrence = DispatchQueue.DotHash(post.Id + "|reply|" + reply.Id + "|" + path.ToUpperInvariant()) });
                        }
                    }
                }
            }
            return rows.OrderByDescending(x => TaskGroupFileTime(x.At)).ToList();
        }

        private static List<ConversationMessage> TaskGroupHistoryRows(ConversationThread thread, string member, ISet<string> allowed = null, ISet<string> excluded = null)
        {
            var ordered = thread.DiscussionOrder();
            if (thread.Question != null) ordered.Insert(0, thread.Question);
            var rowsById = new Dictionary<string, ConversationMessage>(StringComparer.Ordinal);
            foreach (var row in ordered)
                if (!String.IsNullOrEmpty(row.Id)) rowsById[row.Id] = row;
            var selected = new HashSet<ConversationMessage>();
            foreach (var row in ordered)
            {
                var request = row.Author == "用户" ? row.Id : row.QuestionId;
                if ((allowed != null && !allowed.Contains(request)) || (excluded != null && excluded.Contains(request))) continue;
                if (row.ListenerNotice || !(row.Author == member ||
                    (row.Author == "用户" && (row.Recipient == member || (member == "Codex" && row.SidecarTurn)))))
                    continue;
                if (allowed != null || excluded != null)
                {
                    selected.Add(row);
                    ConversationMessage parent;
                    if (member=="Gemini" && row.Author==member && !String.IsNullOrEmpty(request) &&
                        rowsById.TryGetValue(request, out parent) && parent.Author=="用户" &&
                        parent.Thread==row.Thread && !parent.ListenerNotice) selected.Add(parent);
                    continue;
                }
                for (var item = row; item != null && !item.ListenerNotice &&
                    (item.Author == member || item.Author == "用户") && selected.Add(item);)
                {
                    ConversationMessage parent;
                    item = rowsById.TryGetValue(item.QuestionId ?? "", out parent) ||
                        rowsById.TryGetValue(item.ThreadRootId ?? "", out parent) ? parent : null;
                }
            }
            if (allowed == null && excluded == null && selected.Count != 0 && thread.Question != null && !thread.Question.ListenerNotice)
                selected.Add(thread.Question);
            return ordered.Where(selected.Contains).ToList();
        }

        private RichTextBox TaskGroupModelReplyBody(ConversationMessage message, string display, out Action render)
        {
            Action format;
            var box=ConversationMarkdownBody(display,message.Author,"回复正文",out format,
                ConversationDisplay.OriginalMessageText(message),dark:false);
            render=()=>{format();box.Document.FontSize=14;box.Document.LineHeight=22;};
            return box;
        }

        private UIElement BuildTaskGroupHistoryMessage(ConversationMessage row, Func<TaskGroupFile, bool> addToDraft, string workId,
            GroupMonitorNotice monitor=null)
        {
            bool own = row.Author == "用户";
            string member = own ? "你" : row.Author;
            StackPanel content;
            var clock=FormatConversationClock(row.RecordedAt,row.ObservedOnly);
            var bubble=monitor==null ? TaskGroupMessage(member,member+"  ·  "+clock,own,out content) :
                own ? MonitorNoticeCard(monitor,clock,"history|monitor|"+row.Id,null,out content) :
                GroupReplyFrame(member,member,monitor.IsReview?"群监控回执":"群监控 · 执行回复",clock,true,out content);
            bool review=monitor!=null && monitor.IsReview;
            var text=monitor!=null && own ? null : review ? monitor.Display :
                own ? ConversationQuestionText(row) : ConversationDisplay.ReplyBodyForDisplay(row);
            if (!String.IsNullOrWhiteSpace(text))
            {
                Action render = null;
                var body = own || review ? (System.Windows.Controls.Primitives.TextBoxBase)ConversationSelectableText(text, review?"监控回执摘要":"原问题正文") :
                    TaskGroupModelReplyBody(row, text, out render);
                if (own)
                {
                    body.Foreground = CreateBrush("#20242C");
                    body.Background = Brushes.Transparent;
                }
                AddTaskGroupMessageActions(content, body, text, review?text:ConversationDisplay.OriginalMessageText(row),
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
            AddTaskGroupMessageAttachments(content, files, addToDraft: addToDraft);
            var webFiles = ConversationWebAttachmentLabels(row).Except(files.Select(f => f.Name), StringComparer.OrdinalIgnoreCase).ToList();
            if (row.VerifiedGeminiReply)
                foreach (var path in row.LocalGeminiFiles ?? new string[0])
                {
                    var archived = files.FirstOrDefault(file => String.Equals(file.Path, path, StringComparison.OrdinalIgnoreCase));
                    AddGeminiGeneratedImagePreview(content, path, image => {
                        BindTaskGroupFileMenu(image, archived, addToDraft);
                        if (archived != null) image.ToolTip = "右键复制、在文件夹中显示或添加到群聊输入框";
                    });
                }
            if (row.VerifiedGeminiReply && row.GeminiArtifactNeedsOriginal)
                content.Children.Add(FollowText(GeminiHistoryCheck.Pending(row), "#535D6D"));
            if (webFiles.Count > 0) content.Children.Add(FollowText("原页附件 · " + String.Join("、", webFiles), "#535D6D"));
            if (!own)
            {
                var original = TaskGroupButton(review?"查看监控原回执":"查看原回复", "#F7F8FA", "#D3D8E0", "#303949");
                original.HorizontalAlignment = HorizontalAlignment.Left;
                original.Margin = new Thickness(0, 6, 0, 0);
                original.Click += delegate { OpenConversationOriginal(row,workId); };
                content.Children.Add(original);
            }
            return bubble;
        }

        private UIElement BuildTaskGroupMemberHistory(WorkEvent work, string member, ConversationProjection projection, ISet<string> unread, Action<string[]> markRead, Action close, Func<TaskGroupFile, bool> addToDraft, ISet<string> allowed = null, ISet<string> excluded = null, string display = null, GeminiViewPosition position = null,
            Dictionary<string,GroupMonitorNotice> monitorHistory=null)
        {
            var threads = projection.Threads.Select(thread => new {
                Thread = thread, Rows = TaskGroupHistoryRows(thread, member, allowed, excluded)
            }).Where(entry => entry.Rows.Count > 0).ToList();
            if (member=="Gemini")
                threads=threads.OrderByDescending(t=>t.Thread.Question!=null)
                    .ThenByDescending(t=>t.Rows.Any(r=>r.GeminiHistoryTail))
                    .ThenByDescending(t=>t.Rows.Max(r=>r.TimelineIndex)).ToList();
            else threads.Reverse();
            int selectedIndex=position==null || position.Pinned==null ? 0 :
                threads.FindIndex(t=>t.Rows.Any(r=>r.Id==position.Pinned));
            if (selectedIndex<0) { selectedIndex=0; position.Pinned=null; }
            int initial=position==null ? 40 : Math.Max(Math.Max(40,position.Count),selectedIndex+1);

            var root = new DockPanel { Background = Brushes.White };
            var header = new DockPanel { Margin = new Thickness(16, 14, 16, 9) };
            var back = TaskGroupButton("返回群聊", "#FFFFFF", "#D3D8E0", "#20242C");
            back.Click += delegate { close(); };
            DockPanel.SetDock(back, Dock.Right);
            header.Children.Add(back);
            var heading = FollowCompact((display ?? member) + " · 统一对话", 20, TaskGroupAccent(member));
            heading.FontWeight = FontWeights.SemiBold;
            header.Children.Add(heading);
            var banner = TaskGroupCard(header, "#F7F8FA");
            banner.Margin = new Thickness(10, 10, 10, 5);
            DockPanel.SetDock(banner, Dock.Top);
            root.Children.Add(banner);

            var grid = new Grid { Margin = new Thickness(10, 3, 10, 10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 175 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.5, GridUnitType.Star) });
            var rail = new StackPanel { Margin = new Thickness(6) };
            rail.Children.Add(FollowText(work.Title + " · " + threads.Count + " 条会话", "#535D6D"));
            var detail = new StackPanel { Margin = new Thickness(12, 5, 12, 6) };
            var railScroll = new ScrollViewer { Content = rail, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(railScroll, member + " 历史会话列表");
            grid.Children.Add(TaskGroupCard(railScroll, "#FFFFFF"));
            var detailScroll = new ScrollViewer { Content = detail, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(detailScroll, member + " 历史会话正文");
            if (position!=null) position.Restore(root,railScroll,detailScroll);
            Grid.SetColumn(detailScroll, 1);
            grid.Children.Add(detailScroll);
            root.Children.Add(grid);
            if (threads.Count == 0)
            {
                detail.Children.Add(FollowText("当前任务还没有归集到 " + member + " 的对话。", "#535D6D"));
                return root;
            }

            Button active = null;
            int shown = 0;
            var more = TaskGroupButton("加载更早的会话", "#FFFFFF", "#D3D8E0", "#303949");
            Action showMore = delegate {
                rail.Children.Remove(more);
                int limit = Math.Min(shown==0 ? initial : shown + 40, threads.Count);
                while (shown < limit)
                {
                    var entry = threads[shown++];
                    var first = entry.Rows[0];
                    var monitor=GroupMonitorFeed.Find(monitorHistory,first);
                    var preview = monitor!=null ? monitor.Summary :
                        first.Author == "用户" ? ConversationQuestionText(first) : ConversationDisplay.ReplyBodyForDisplay(first);
                    string label = (monitor!=null ? "群监控 · "+monitor.Heading+" · " : entry.Thread.Number > 0 ? entry.Thread.Number + " · " : "") +
                        FormatConversationClock(first.RecordedAt, first.ObservedOnly);
                    var caption = new StackPanel();
                    caption.Children.Add(FollowCompact(label, 11, monitor==null?TaskGroupAccent(member):NoticeInk));
                    caption.Children.Add(FollowText(SharedConversation.Abbreviate(preview ?? "", 90), "#20242C"));
                    var fileSummary=member=="Gemini" ? GeminiHistoryCheck.Summary(entry.Rows) : null;
                    if (fileSummary!=null) caption.Children.Add(FollowText(SharedConversation.Abbreviate(fileSummary,95), "#426288"));
                    var item = TaskGroupButton("", "#FFFFFF", "#E5E7EB", "#20242C");
                    var line = new DockPanel();
                    var unreadIds = entry.Rows.Where(row => row.Author == member && row.Id != null && unread.Contains(row.Id))
                        .Select(row => row.Id).Distinct(StringComparer.Ordinal).ToArray();
                    var signal = FollowCompact("❗", 15, "#B42318");
                    signal.FontFamily = new FontFamily("Segoe UI Symbol");
                    signal.FontWeight = FontWeights.Bold;
                    signal.Margin = new Thickness(7, 0, 0, 0);
                    signal.VerticalAlignment = VerticalAlignment.Center;
                    signal.IsHitTestVisible = false;
                    DockPanel.SetDock(signal, Dock.Right);
                    line.Children.Add(signal);
                    line.Children.Add(caption);
                    item.Content = line;
                    item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    item.Margin = new Thickness(0, 5, 0, 0);
                    string itemName = label + " " + SharedConversation.Abbreviate(preview ?? "", 64);
                    Action updateMark = delegate {
                        bool isUnread = unreadIds.Any(unread.Contains);
                        signal.Visibility = isUnread ? Visibility.Visible : Visibility.Collapsed;
                        item.ToolTip = isUnread ? "有未读回复，点击后标为已读" : null;
                        AutomationProperties.SetName(item, isUnread ? itemName + " · 有未读回复" : itemName);
                    };
                    updateMark();
                    Action previewEntry = delegate {
                        if (active != null) active.BorderBrush = CreateBrush("#E5E7EB");
                        active = item;
                        active.BorderBrush = CreateBrush(TaskGroupAccent(member));
                        detail.Children.Clear();
                        foreach (var row in entry.Rows) detail.Children.Add(BuildTaskGroupHistoryMessage(row,addToDraft,work.WorkId,
                            GroupMonitorFeed.Find(monitorHistory,row)));
                        detailScroll.ScrollToTop();
                    };
                    item.Click += delegate {
                        if (position!=null) position.Pinned=first.Id;
                        previewEntry();
                        var ids = unreadIds.Where(unread.Contains).ToArray();
                        if (ids.Length == 0) return;
                        try {
                            markRead(ids);
                            foreach (var id in ids) unread.Remove(id);
                            updateMark();
                        }
                        catch (IOException) { item.ToolTip = "已读状态未保存，请再点一次"; }
                        catch (UnauthorizedAccessException) { item.ToolTip = "已读状态未保存，请检查写入权限"; }
                    };
                    rail.Children.Add(item);
                    if (shown == selectedIndex+1) previewEntry();
                }
                if (position!=null) position.Count=shown;
                if (shown < threads.Count) rail.Children.Add(more);
            };
            more.Click += delegate { showMore(); };
            showMore();
            return root;
        }

        private void OpenTaskGroupMemberHistory(WorkEvent work, string member, string caption, Func<TaskGroupFile, bool> addToDraft)
        {
            if (work == null) return;
            var role = member.StartsWith("bot-",StringComparison.Ordinal) ? _services.Bots.Read(work.WorkId).Find(member) : null;
            if (role == null && !WorkGroupLedger.Members.Contains(member)) return;
            var window = new Window { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Title = "T3code · " + caption + " 统一对话", Width = 1040, Height = 690,
                MinWidth = 550, MinHeight = 380, ShowInTaskbar = false, Background = CreateBrush("#FFFFFF") };
            var provider = role == null ? member : role.Member;
            var target = provider!="Gemini" ? null : role==null ?
                _services.Conversation.GeminiFirstBoundUrlForSettings(work.WorkId) : role.Target;
            if (target!=null)
                InstallGeminiHistory(window,work,member,target,caption,addToDraft);
            else
                window.Content=RenderMemberHistory(window,work,member,provider,caption,addToDraft,
                    ReadMemberHistory(work.WorkId,member,provider),null);
            window.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Escape) { e.Handled = true; window.Close(); }
            };
            window.ShowDialog();
        }

        private static string TaskGroupFileSize(string path)
        {
            if (String.IsNullOrEmpty(path)) return "";
            try {
                var file = new FileInfo(path);
                if (!file.Exists) return "";
                var bytes = file.Length;
                if (bytes < 1024) return bytes + " B";
                if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
                return (bytes / (1024.0 * 1024)).ToString("0.#") + " MB";
            }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }

        private static FrameworkElement TaskGroupColumnGrip(Grid target, int column, bool leftEdge)
        {
            var grip = new GridSplitter { Width = 6, HorizontalAlignment = leftEdge ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Stretch, ResizeDirection = GridResizeDirection.Columns,
                ResizeBehavior = leftEdge ? GridResizeBehavior.PreviousAndCurrent : GridResizeBehavior.CurrentAndNext,
                Background = Brushes.Transparent, Cursor = Cursors.SizeWE, ShowsPreview = true };
            grip.ToolTip = leftEdge ? "拖动调整群聊文件栏宽度" : "拖动调整成员栏宽度";
            AutomationProperties.SetName(grip, (string)grip.ToolTip);
            Grid.SetColumn(grip, column);
            Panel.SetZIndex(grip, 3);
            target.Children.Add(grip);
            return grip;
        }

        private sealed class TaskGroupSnapshot
        {
            internal string Status;
            internal List<GroupPost> AllPosts;
            internal HashSet<string> Recallable;
            internal List<RequestItem> Requests;
            internal List<ConversationMessage> Timeline;
            internal List<TaskGroupFile> Files;
            internal ILookup<string, TaskGroupFile> PostFiles;
            internal ILookup<string, TaskGroupFile> ReplyFiles;
            internal Dictionary<string, string> Unread;
            internal GroupMonitorPage Page;
            internal string Revision;
            internal int Collaborations, Waiting;

            internal void Prepare(string work)
            {
                var verified = ProjectCollaboration(work, AllPosts, Requests, Timeline);
                Collaborations = verified.Count;
                Waiting = verified.Count(row => row.Reply == null && !row.Silent && !row.ClosedWithoutReply);
                var posts = Page.Posts;
                Revision = work + "|" + String.Join("|",posts.Select(p=>p.Id+p.MonitorRoot+p.MonitorLabel+p.SourcePostId+p.UserSentAt+p.LoopRootPostId)) + "|" + String.Join("|", posts.SelectMany(p => p.Deliveries).Select(x => x.Ticket + x.State + x.Detail))
                    + "|" + String.Join("|", Requests.Select(x => x.Id + x.UpdatedAt)) + "|" + String.Join("|", Timeline.Select(x =>
                        x.Id + x.Text + x.GeminiArtifactNeedsOriginal + String.Join("|", x.GeminiPendingFiles ?? new string[0]) + String.Join("|", x.LocalGeminiFiles ?? new string[0])))
                    + "|" + String.Join("|", ReplyFiles.SelectMany(g => g).Concat(PostFiles.SelectMany(g => g)).Select(f => f.Occurrence + ":" + (f.Path != null)))
                    + "|" + String.Join("|", Unread.Keys.OrderBy(k => k, StringComparer.Ordinal))
                    + "|" + String.Join("|",Recallable.OrderBy(k=>k,StringComparer.Ordinal));
            }
        }

        private static UIElement TaskGroupUnreadDivider(int count)
        {
            var brush = CreateBrush("#B42318");
            var bar = new Grid { Margin = new Thickness(0, 12, 0, 12) };
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            var left = new Border { Background = brush, Height = 1 };
            var right = new Border { Background = brush, Height = 1 };
            var label = new TextBlock { Text = "以下为 " + count + " 条未读消息", Foreground = brush, Margin = new Thickness(10, 0, 10, 0) };
            Grid.SetColumn(label, 1);
            Grid.SetColumn(right, 2);
            bar.Children.Add(left);
            bar.Children.Add(label);
            bar.Children.Add(right);
            return bar;
        }

        private UIElement BuildTaskGroup()
        {
            var ledger = new WorkGroupLedger(_services.DataDirectory);
            var fileIndex = new TaskGroupFileIndex(_services.DataDirectory);

            var layout = new Grid { Background = Brushes.White };
            var leftColumn = new ColumnDefinition { Width = new GridLength(184) };
            var rightColumn = new ColumnDefinition { Width = new GridLength(238) };
            layout.ColumnDefinitions.Add(leftColumn);
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = GroupPaneLayout.MinFeed });
            layout.ColumnDefinitions.Add(rightColumn);
            var roster = new StackPanel { Margin = new Thickness(8, 2, 7, 4) };
            var brand = FollowCompact("群聊成员", 13, WorkspacePalette.Ink);
            brand.FontWeight = FontWeights.Bold;
            var botStore = _services.Bots;
            WorkBotRoster displayedBots = null;
            var memberUnread = new Dictionary<string, Border>(StringComparer.Ordinal);
            var members = new List<TaskGroupMember>();
            Action<TaskGroupMember> openMemberHistory = null;
            var bindings = TaskGroupButton("绑定", WorkspacePalette.Surface, WorkspacePalette.Surface, WorkspacePalette.AccentText);
            var manage = TaskGroupButton("管理", WorkspacePalette.Surface, WorkspacePalette.Surface, WorkspacePalette.AccentText);
            var addBot = TaskGroupButton("", WorkspacePalette.Selected, WorkspacePalette.Selected, WorkspacePalette.AccentText);
            addBot.Content=WorkspaceIcon("新建", WorkspacePalette.AccentText, 16);
            var memberHeader = new DockPanel { Margin = new Thickness(14,9,10,7) };
            foreach (var action in new[] { addBot,manage })
            {
                action.Padding = new Thickness(5,2,5,2);
                action.Cursor = Cursors.Hand;
                action.Margin = new Thickness(2,0,0,0);
                action.ToolTip=action==addBot?"在本群新建 bot":"管理本群成员";
                action.IsEnabled = !_services.UsesDemoData;
                AutomationProperties.SetName(action,action==addBot?"在本群新建 bot":"管理 bot");
                DockPanel.SetDock(action,Dock.Right);
                memberHeader.Children.Add(action);
            }
            brand.VerticalAlignment = VerticalAlignment.Center;
            memberHeader.Children.Add(brand);
            var leftStack = new Grid();
            leftStack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42, GridUnitType.Star), MinHeight = 110 });
            leftStack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            leftStack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(58, GridUnitType.Star), MinHeight = 135 });
            var knowledge = BuildGroupKnowledgeCard();
            var memberArea = new DockPanel();
            DockPanel.SetDock(memberHeader,Dock.Top);
            memberArea.Children.Add(memberHeader);
            bindings.Content="按成员绑定对话";
            bindings.Margin=new Thickness(10,0,10,4);
            bindings.IsEnabled=!_services.UsesDemoData;
            AutomationProperties.SetName(bindings,"按群成员绑定对话");
            DockPanel.SetDock(bindings,Dock.Top);
            memberArea.Children.Add(bindings);
            var memberBody = new StackPanel();
            memberBody.Children.Add(roster);
            memberBody.Children.Add(new Border { Child = knowledge.Root, Margin = new Thickness(8,0,7,8) });
            var membersScroll = new ScrollViewer { Content = memberBody, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(membersScroll,"当前群聊成员");
            memberArea.Children.Add(membersScroll);
            Grid.SetRow(memberArea,2); leftStack.Children.Add(memberArea);
            var railSplit = new GridSplitter { Height = 3, Background = CreateBrush(WorkspacePalette.Line),
                HorizontalAlignment = HorizontalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows,
                ResizeBehavior = GridResizeBehavior.PreviousAndNext, ToolTip = "调整群聊与成员区域高度" };
            Grid.SetRow(railSplit,1); leftStack.Children.Add(railSplit);
            var left = new Border { Child = leftStack, Background = CreateBrush(WorkspacePalette.Surface), BorderThickness = new Thickness(0, 0, 1, 0), BorderBrush = CreateBrush(WorkspacePalette.Line) };
            layout.Children.Add(left);

            var panel = new DockPanel { LastChildFill = true, Background = CreateBrush("#FFFFFF"), Margin = new Thickness(0) };
            Grid.SetColumn(panel, 1); layout.Children.Add(panel);
            var heading = new Grid { Margin = new Thickness(16, 11, 14, 10) };
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var prefix=WorkspaceIcon("群聊",WorkspacePalette.Accent,19);
            prefix.Margin = new Thickness(0,0,7,0);
            heading.Children.Add(prefix);
            var title = FollowCompact("请选择群聊", 16, WorkspacePalette.Ink);
            title.FontWeight = FontWeights.SemiBold;
            title.VerticalAlignment = VerticalAlignment.Center;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(title,1);
            heading.Children.Add(title);
            var groupUnread = new TaskGroupUnread(_services.ReadReceipts);
            var pickerRows = new ObservableCollection<TaskGroupUnreadPickerRow>();
            TaskGroupUnreadPickerRow.RefreshRows(pickerRows, _services.WorkspaceStore.Read(WorkStore.Now.Date).Work);
            var groupPane = new DockPanel { Margin = new Thickness(8,12,8,7) };
            var groupsTitle = FollowCompact("群聊",15,WorkspacePalette.Ink);
            groupsTitle.FontWeight = FontWeights.SemiBold;
            groupsTitle.Margin = new Thickness(7,0,0,9);
            DockPanel.SetDock(groupsTitle,Dock.Top); groupPane.Children.Add(groupsTitle);
            var picker = new ListBox { SelectedValuePath = "WorkId", FontSize = 13, ItemsSource = pickerRows };
            TextSearch.SetTextPath(picker,"Name");
            StyleTaskGroupPicker(picker);
            AutomationProperties.SetName(picker,"群聊任务");
            groupPane.Children.Add(picker);
            leftStack.Children.Add(groupPane);
            var active = FollowCompact("请选择任务", 12, "#087454");
            active.VerticalAlignment = VerticalAlignment.Center;
            active.Margin = new Thickness(0,0,7,0);
            var badge = new Border { VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(badge, 2); heading.Children.Add(badge);
            var banner = new Border { Child = heading, Background = Brushes.White };
            DockPanel.SetDock(banner, Dock.Top); panel.Children.Add(banner);
            var collaboration = TaskGroupButton("", "#FFFFFF", WorkspacePalette.Line, WorkspacePalette.Ink);
            collaboration.Content = WorkspaceLabel("工作流","协作工作流",WorkspacePalette.AccentText);
            AutomationProperties.SetName(collaboration,"打开协作工作流");
            collaboration.ToolTip = "查看同一任务的交办与回执，只有你确认并发送才继续。";
            var collaborationStatus = FollowCompact("选择任务后查看协作记录", 12, "#535D6D");
            collaborationStatus.Margin = new Thickness(9,0,0,0);
            collaborationStatus.VerticalAlignment = VerticalAlignment.Center;
            collaborationStatus.TextTrimming = TextTrimming.CharacterEllipsis;
            var expandFlow = TaskGroupButton("全屏展开 ↗", "#FFFFFF", "#FFFFFF", WorkspacePalette.AccentText);
            expandFlow.IsEnabled = false;
            var collaborationBar = new DockPanel();
            DockPanel.SetDock(expandFlow, Dock.Right);
            collaborationBar.Children.Add(expandFlow);
            DockPanel.SetDock(collaboration, Dock.Left);
            collaborationBar.Children.Add(collaboration);
            var monitorButton=TaskGroupButton("群监控 · 设置",WorkspacePalette.Paper,WorkspacePalette.Line,WorkspacePalette.AccentText);
            monitorButton.Margin=new Thickness(7,0,0,0);
            monitorButton.IsEnabled=false;
            AutomationProperties.SetAutomationId(monitorButton,"group-monitor");
            _monitorSidebar.SetSettings(monitorButton);
            collaborationBar.Children.Add(collaborationStatus);
            var collaborationStrip = new Border { Child=collaborationBar, Padding=new Thickness(16,0,14,10),
                BorderBrush=CreateBrush(WorkspacePalette.Line), BorderThickness=new Thickness(0,0,0,1) };
            collaboration.IsEnabled = false;
            DockPanel.SetDock(collaborationStrip, Dock.Top); panel.Children.Add(collaborationStrip);

            Func<string> selectedWork = () => { var item=(picker.SelectedItem == null ? null : ((TaskGroupUnreadPickerRow)picker.SelectedItem).Work); return item==null?null:item.WorkId; };
            var browser = new GroupFileBrowser(this,selectedWork,() => title.Text);
            var right = browser.Container;
            var expandFiles = browser.Expand;
            Grid.SetColumn(right, 2); layout.Children.Add(right);
            var leftGrip = (GridSplitter)TaskGroupColumnGrip(layout, 0, false);
            var rightGrip = (GridSplitter)TaskGroupColumnGrip(layout, 2, true);
            var toggleFiles = TaskGroupButton("", WorkspacePalette.Paper, WorkspacePalette.Line, WorkspacePalette.AccentText);
            toggleFiles.Content = WorkspaceIcon("文件记录",WorkspacePalette.AccentText,17);
            toggleFiles.Margin = new Thickness(6,0,0,0);
            toggleFiles.Cursor = Cursors.Hand;
            toggleFiles.Padding = new Thickness(6,2,6,2);
            AutomationProperties.SetAutomationId(toggleFiles,"group-files-toggle");
            BindGroupPanes(layout,leftColumn,rightColumn,right,leftGrip,rightGrip,active,toggleFiles,expandFiles);

            bool selectingFromNavigation = false;
            _selectTaskGroup = id => {
                // Navigation can set SelectedItem even while a WPF picker is disabled.
                if (!picker.IsEnabled) return;
                selectingFromNavigation = true;
                try { picker.SelectedItem = picker.Items.OfType<TaskGroupUnreadPickerRow>().FirstOrDefault(w=>w.WorkId==id); }
                finally { selectingFromNavigation = false; }
                if (picker.SelectedItem != null) picker.ScrollIntoView(picker.SelectedItem);
            };

            var footer = new StackPanel { Margin = new Thickness(12, 8, 12, 16), MaxWidth = 1100 };
            DockPanel.SetDock(footer, Dock.Bottom);
            panel.Children.Add(footer);
            var audience = new GroupRecipientsBar(this);
            var options = new List<CheckBox>();
            GroupMentions mentions = null;
            GroupQuotePanel quotes = null;
            var composer=GroupDraftComposer(audience,options,()=>quotes==null?null:quotes.Current,
                ()=>mentions!=null && mentions.Ready && displayedBots!=null && !_services.UsesDemoData &&
                    selectedWork()!=null && TaskGroupAudience.Ready(members));
            footer.Children.Add(BuildComposer(composer));
            var box = composer.Body;
            var mentionWarning = FollowText("", "#A14B0E");
            mentionWarning.Visibility = Visibility.Collapsed;
            footer.Children.Add(mentionWarning);
            var reviewRecipients = TaskGroupButton("原选成员有变动，确认当前收件人", "#FFFAED", "#E9C57E", "#8B5008");
            reviewRecipients.Visibility = Visibility.Collapsed;
            reviewRecipients.HorizontalAlignment = HorizontalAlignment.Left;
            footer.Children.Add(reviewRecipients);
            mentions = new GroupMentions(box,mentionWarning,reviewRecipients,() => SyncComposerSend(composer));
            audience.Clear.Click += delegate {
                if (!composer.Sending) { mentions.ResetManualRecipients(); box.Focus(); }
            };
            composer.HandleMentionKeys = mentions.HandleKey;
            Deactivated += delegate { mentions.Close(); };
            var composeGrip = new Thumb { Height = 7, Cursor = Cursors.SizeNS, Background = CreateBrush("#E5E7EB"),
                Margin = new Thickness(12, 0, 12, 0), ToolTip = "拖动调整输入框高度" };
            AutomationProperties.SetName(composeGrip, "拖动调整输入框高度");
            composeGrip.DragDelta += delegate(object sender, DragDeltaEventArgs args) {
                var current = Double.IsNaN(box.Height) ? box.ActualHeight : box.Height;
                box.Height = Math.Max(box.MinHeight, Math.Min(Math.Max(box.MinHeight, layout.ActualHeight * .32), current - args.VerticalChange));
            };
            DockPanel.SetDock(composeGrip, Dock.Bottom);
            panel.Children.Add(composeGrip);

            openMemberHistory = member => {
                var selected = (picker.SelectedItem == null ? null : ((TaskGroupUnreadPickerRow)picker.SelectedItem).Work);
                if (selected == null) return;
                var originalWork = selected.WorkId;
                int draftVersion = composer.GroupDraftVersion;
                OpenTaskGroupMemberHistory(selected, member.Key, member.Name, file => {
                    if (_currentView != TaskGroupView || selectedWork() != originalWork ||
                        composer.GroupDraftVersion != draftVersion || composer.Sending || !box.IsEnabled) return false;
                    var path = TaskGroupMenuLocalFile(file.Path);
                    if (path == null) return false;
                    AddComposerFiles(composer, new[] { new RequestFileDraft { Name=file.Name, SourcePath=path } });
                    Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => box.Focus()));
                    return true;
                });
            };

            AutomationProperties.SetName(box, "群聊消息正文");
            var notice = new GroupUsageStrip(this,selectedWork);
            footer.Children.Add(notice.Root);
            var feed = new StackPanel { Margin = new Thickness(12, 5, 12, 10), MaxWidth = 1100 };
            var scroll = new ScrollViewer { Content = feed, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(scroll, "任务群聊历史");
            panel.Children.Add(scroll);

            var drafts = new Dictionary<string,HandoffDraft>();
            quotes = new GroupQuotePanel(this,selectedWork,() => SyncComposerSend(composer), () => notice.Text="");
            footer.Children.Insert(0,quotes.Root);
            TaskGroupSnapshot displayedGroup = null;
            Func<string,string,string[],bool,bool> stageReplies = (work,source,replyIds,adminReview) => {
                if (composer.Sending || !composer.Frame.IsEnabled || selectedWork() != work || _services.UsesDemoData) return false;
                try {
                    var original = displayedGroup == null ? null : displayedGroup.AllPosts.SingleOrDefault(p => p.Id==source && p.WorkId==work);
                    if (original==null) throw new InvalidDataException("原帖尚未载入，请稍后重试。");
                    // Stage from the displayed snapshot. Submission re-reads the ledger and the exact receipt off the UI thread.
                    var sources = replyIds.Select(reply=>GroupReplyExchange.Preview(original,reply,displayedGroup.Timeline,
                        ticket => displayedGroup.Requests.SingleOrDefault(r=>r.Id==ticket))).ToArray();
                    var reviewed = GroupReplyExchange.Combine(sources);
                    if (quotes.Current!=null && MessageBox.Show(this,"这会替换正在编辑的引用，保留正文和附件。","替换草稿中的引用？",
                        MessageBoxButton.OKCancel,MessageBoxImage.Question,MessageBoxResult.Cancel)!=MessageBoxResult.OK) return false;
                    if (composer.Sending || selectedWork()!=work) return false;
                    reviewed.AdminReview = adminReview;
                    quotes.Set(reviewed);
                    mentions.ResetManualRecipients();
                    notice.Text = sources.Length>1 ? "逐份核对引用，点选或 @ 下一轮成员并填写互评要求。只有发送后才共享，Dot 同步。" :
                        adminReview ? "仅交给 Dot 核对。请填写要求，移除其他成员的点名后发送。" : "已引用，尚未发送。直接填写要求可仅发给 Dot 管理员，也可点选或 @ 其他成员。";
                    box.Focus();
                    return true;
                }
                catch (Exception ex) {
                    if (!(ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)) throw;
                    notice.Text = "无法引用。" + ex.Message;
                    return false;
                }
            };

            var knowledgeService = new TaskKnowledge(_services.DataDirectory);
            knowledge.Drag = new KnowledgeCardDrag(this, knowledgeService, composer,
                () => _currentView == TaskGroupView && layout.IsLoaded && !_services.UsesDemoData ? selectedWork() : null);
            Action readKnowledge = () => knowledge.Update(knowledgeService, _services.UsesDemoData ? null : selectedWork());
            Action refresh = null;
            string previous = null, revision = null, pinned = null;
            var knowledgeLinks=new List<Action>();
            knowledge.Loaded=()=>{foreach(var render in knowledgeLinks)render();};
            Action<int,string,TaskGroupFile> openKnowledge = (section,selectedId,collect) => {
                var w = selectedWork();
                if (w == null || _services.UsesDemoData || composer.Sending || displayedBots==null) return;
                int draftVersion = composer.GroupDraftVersion;
                var knowledgeBots = displayedBots;
                var knowledgeMembers = members;
                string knowledgeTitle=title.Text;
                ShowFileKnowledge(knowledgeService, w, knowledgeTitle, section,
                    (entry,file,memberKeys) => {
                        if (selectedWork()!=w || draftVersion!=composer.GroupDraftVersion || composer.Sending)
                            throw new InvalidOperationException("当前群聊已切换或正在发送。");
                        return Task.Run(async () => {
                            using(var batch=new GroupSendFiles(new[]{file})){
                                await batch.IdentifyAsync(System.Threading.CancellationToken.None);
                                var confirmed=batch.Seal(_services.DataDirectory);
                                var group=WorkGroupLedger.Create(w,"知识库文件："+entry.Name+"（v"+entry.Version+"）",TaskGroupAudience.Recipients(knowledgeMembers,memberKeys),m=>_services.BotTarget(w,m),knowledgeBots);
                                TaskGroupMember.CheckTargets(knowledgeMembers,group);
                                botStore.VerifyAndLabel(knowledgeBots, group);
                                group.KnowledgeFileId=entry.Id;group.KnowledgeVersion=entry.Version;
                                return RegisterGroupPost(ledger,group,confirmed);
                            }
                        });
                    },
                    knowledge.Drag,
                    entry => {
                        var post=ledger.Read(w).LastOrDefault(p=>p.KnowledgeFileId==entry.Id) ?? ledger.Read(w,null).LastOrDefault(p=>p.KnowledgeFileId==entry.Id);
                        if(post==null)return "尚未发送";
                        var tickets=new HashSet<string>(post.Deliveries.Select(d=>d.Ticket).Where(x=>x!=null),StringComparer.Ordinal);
                        var live=WorkGroupLedger.ReadScopedTickets(w, tickets, _dispatch, _services.Coordination).ToDictionary(r=>r.Id,StringComparer.Ordinal);
                        return "上次发送：v"+post.KnowledgeVersion+" · "+String.Join("、",post.Deliveries.Select(d=>{
                            RequestItem r;
                            return TaskGroupMember.Caption(knowledgeTitle,d)+" "+(d.Ticket!=null&&live.TryGetValue(d.Ticket,out r)&&r.Delivered?"已送达":
                                d.State.StartsWith("已登记",StringComparison.Ordinal)?"已登记":"待核对");
                        }));
                    },knowledgeMembers,selectedId,()=>browser.KnowledgeSources(w),collect,()=>{
                        if(selectedWork()==w)readKnowledge();
                    });
            };
            knowledge.Open=(id,fileId)=>{if(selectedWork()==id)openKnowledge(-1,fileId,null);};
            browser.AddToKnowledge=(id,file)=>{if(selectedWork()==id)openKnowledge(-1,null,file);};
            knowledge.Manage.Click += delegate { openKnowledge(-1,null,null); };
            for(int i=0;i<knowledge.Sections.Length;i++)
            {
                var section = i;
                knowledge.Sections[i].Click += delegate { openKnowledge(section,null,null); };
            }
            int rosterVersion = 0;
            Action<bool> loadRoster = async background => {
                var version = System.Threading.Interlocked.Increment(ref rosterVersion);
                var work = selectedWork();
                var groupName = title.Text;
                mentions.Suspend();
                displayedBots = null;
                members = new List<TaskGroupMember>();
                options.Clear();
                audience.Choices.Children.Clear();
                roster.Children.Clear();
                memberUnread.Clear();
                mentionWarning.Visibility = reviewRecipients.Visibility = Visibility.Collapsed;
                brand.Text = "群聊成员";
                composer.Frame.IsEnabled = quotes.Root.IsEnabled = false;
                if (layout.IsLoaded) readKnowledge();
                if (work != null && !_services.UsesDemoData)
                {
                    Func<bool> stale = () => version != System.Threading.Volatile.Read(ref rosterVersion);
                    try {
                        Func<GroupRosterSnapshot> read = () => ReadGroupRoster(work,groupName,stale);
                        GroupRosterSnapshot data;
                        if (background) {
                            roster.Children.Add(FollowCompact("正在核对成员…",12,WorkspacePalette.Muted));
                            data = await Task.Run(read);
                        } else data = read();
                        if (stale() || work!=selectedWork()) return;
                        members = data.Members;
                        ShowMonitorButton(monitorButton,work,members);
                        displayedBots = data.Roster;
                    }
                    catch (Exception ex) {
                        if (stale() || work!=selectedWork()) return;
                        if (!BotDataError(ex)) throw;
                        notice.Text = "无法核对 bot 清单，已暂停发送。" + ex.Message;
                    }
                }
                roster.Children.Clear();
                brand.Text = "成员 " + (members.Count + 1);
                brand.ToolTip = "点击头像或姓名查看对话，点击 @ 在草稿中点名";
                roster.Children.Add(GroupSelfRow());
                foreach (var member in members)
                {
                    var shortName=RecipientCaption(member);
                    bool collision=members.Any(m=>m!=member && String.Equals(m.Name,shortName,StringComparison.OrdinalIgnoreCase));
                    var caption = collision ? member.Name : shortName;
                    roster.Children.Add(GroupMemberRow(member,caption,memberUnread,openMemberHistory,mentions.Insert));
                    if (member.IsAdministrator) continue;
                    var option = GroupMemberOption(member,caption);
                    option.Checked += delegate { SyncComposerSend(composer); };
                    option.Unchecked += delegate { SyncComposerSend(composer); };
                    options.Add(option);
                    audience.Choices.Children.Add(option);
                }
                audience.Viewport.ScrollToTop();
                mentions.Bind(work,members,options);
                if (displayedGroup != null) UpdateMemberUnread(memberUnread,displayedGroup.Unread);
                composer.Frame.IsEnabled = quotes.Root.IsEnabled = !composer.Sending;
                SyncComposerSend(composer);
            };
            Action refreshRoster = () => loadRoster(false);
            var fileSourceAnchors = new Dictionary<string, FrameworkElement>();
            var fileReplyAnchors = new Dictionary<string, FrameworkElement>();
            var attachmentAnchors = new Dictionary<string,FrameworkElement>(StringComparer.Ordinal);
            TaskGroupFile requestedFile = null;
            string requestedPost=null;
            var monitorFeed=new GroupMonitorFeed();
            bool sending = false, changing = false, returnLatest = false;
            int viewGeneration = 0;
            var loading = new HashSet<int>();
            var reading = new Dictionary<string,Tuple<string,double>>(StringComparer.Ordinal);
            double? restoreOffset = null;
            browser.Editable = () => _currentView == TaskGroupView && !composer.Sending && box.IsEnabled && layout.IsLoaded;
            browser.AddToDraft = file => {
                if (!browser.Editable()) return false;
                var path = TaskGroupMenuLocalFile(file.Path);
                return path != null && AddComposerFiles(composer,new[] { new RequestFileDraft { Name=file.Name,SourcePath=path } }) == 1;
            };
            browser.Notice = message => notice.Text = message;
            browser.Hide = file => {
                if (selectedWork() == null) return;
                try {
                    fileIndex.Remove(selectedWork(),file);
                    System.Threading.Interlocked.Increment(ref viewGeneration);
                    refresh();
                }
                catch (IOException e) { notice.Text = "未能移除记录。" + e.Message; }
                catch (UnauthorizedAccessException e) { notice.Text = "未能移除记录。" + e.Message; }
            };
            Action<List<TaskGroupFile>> refreshFiles = files => browser.Update(selectedWork(),files);
            Action<FrameworkElement> showAnchor = anchor => {
                if(_monitorSidebar.Reveal(anchor))return;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>{
                    if(anchor.IsLoaded && feed.IsAncestorOf(anchor))anchor.BringIntoView();
                }));
            };
            Action<TaskGroupFile> reveal = file => {
                FrameworkElement element;
                if (!attachmentAnchors.TryGetValue(file.Occurrence,out element)) {
                    notice.Text = "这份文件的原帖已变化，请在本群重新查找。";
                    return;
                }
                var group = selectedWork();
                if(_monitorSidebar.Reveal(element))return;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(() => {
                    if (selectedWork()!=group || !element.IsLoaded || !feed.IsAncestorOf(element)) return;
                    var position = element.TranslatePoint(new Point(),feed);
                    scroll.ScrollToVerticalOffset(Math.Max(0,position.Y - scroll.ViewportHeight * .45));
                    var button = element as Button;
                    if (button != null) {
                        var tint = new SolidColorBrush(Colors.White);
                        button.Background = tint;
                        tint.BeginAnimation(SolidColorBrush.ColorProperty,new System.Windows.Media.Animation.ColorAnimation(
                            (Color)ColorConverter.ConvertFromString("#FFE7A1"),Colors.White,TimeSpan.FromSeconds(2)));
                    }
                }));
            };
            browser.Locate = file => {
                if (attachmentAnchors.ContainsKey(file.Occurrence)) { reveal(file); return; }
                requestedPost=null;requestedFile=file;
                pinned=file.PostId;
                revision=null;
                System.Threading.Interlocked.Increment(ref viewGeneration);
                refresh();
            };
            refresh = async () => {
                // Loaded populates the feed once the WPF dispatcher owns this view.
                if (!layout.IsLoaded) return;
                var work = selectedWork();
                if (work == null)
                {
                    feed.Children.Clear();
                    feed.Children.Add(GroupWelcome(false));
                    fileSourceAnchors.Clear();
                    attachmentAnchors.Clear();
                    fileReplyAnchors.Clear();
                    active.Text = "请选择任务";
                    monitorButton.IsEnabled = collaboration.IsEnabled = expandFlow.IsEnabled = false;
                    collaborationStatus.Text = "选择任务后查看协作记录";
                    foreach (var flag in memberUnread.Values) flag.Visibility = Visibility.Collapsed;
                    refreshFiles(new List<TaskGroupFile>());
                    return;
                }
                int generation = viewGeneration;
                Func<bool> obsolete = () => generation != System.Threading.Volatile.Read(ref viewGeneration);
                try {
                    string sourcePost = pinned;
                    if (!loading.Add(generation)) return;
                    TaskGroupSnapshot snapshot;
                    try {
                        snapshot = await Task.Run(() => {
                            if (obsolete()) return null;
                            var task = _services.Conversation.Work(work);
                            var history = ledger.Read(work, null);
                            if (obsolete()) return null;
                            var tickets = new HashSet<string>(history.SelectMany(p => p.Deliveries).Select(d => d.Ticket).Where(t => t != null), StringComparer.Ordinal);
                            var requests = WorkGroupLedger.ReadScopedTickets(work, tickets, _dispatch, _services.Coordination);
                            if (obsolete()) return null;
                            var timeline = tickets.Count == 0 ? new List<ConversationMessage>() : _services.Conversation.Timeline(work, saveReplyFiles: false)
                                .Where(x => x.QuestionId != null && x.QuestionId.EndsWith(":request", StringComparison.Ordinal) &&
                                    tickets.Contains(x.QuestionId.Substring(0, x.QuestionId.Length - 8))).ToList();
                            if (obsolete()) return null;
                            var groupFiles = TaskGroupFiles(work, _services.DataDirectory, history, requests, timeline);
                            if (obsolete()) return null;
                            var page=monitorFeed.Window(work,history,sourcePost);
                            var recallable=_dispatch.RecallableGroupTickets(page.Posts,requests);
                            var result = new TaskGroupSnapshot {
                                Recallable=recallable, Status = task.Status, Page=page, AllPosts = history,
                                Requests = requests, Timeline = timeline, Files = fileIndex.Visible(work, groupFiles),
                                PostFiles = groupFiles.Where(f => f.ReplyId == null).ToLookup(f => f.PostId, StringComparer.Ordinal),
                                ReplyFiles = groupFiles.Where(f => f.ReplyId != null).ToLookup(f => f.PostId + "|" + f.ReplyId, StringComparer.Ordinal),
                                Unread = groupUnread.UnreadByReply(work, history, requests, timeline)
                            };
                            if (obsolete()) return null;
                            result.Prepare(work);
                            return result;
                        });
                    } finally { loading.Remove(generation); }
                    if (snapshot == null || !layout.IsLoaded || obsolete() || selectedWork() != work) return;
                    active.Text = String.IsNullOrWhiteSpace(snapshot.Status) ? "当前任务" : snapshot.Status;
                    displayedGroup = snapshot;
                    var posts = snapshot.Page.Posts;
                    monitorButton.IsEnabled = collaboration.IsEnabled = expandFlow.IsEnabled = !_services.UsesDemoData;
                    ShowMonitorButton(monitorButton,work,members);
                    int waiting = snapshot.Waiting;
                    collaborationStatus.Text = snapshot.Collaborations == 0 ? "暂无已核对的协作记录" :
                        (waiting == 0 ? snapshot.Collaborations + " 条协作记录" : waiting + " 条待回执");
                    collaborationStrip.BorderBrush = CreateBrush(waiting == 0 ? "#E5E7EB" : "#A16D41");
                    var requestsById = snapshot.Requests.ToLookup(r => r.Id, StringComparer.Ordinal);
                    var timelineByQuestion = snapshot.Timeline.ToLookup(r => r.QuestionId, StringComparer.Ordinal);
                    var stepsByRoot = posts.Where(p => p.LoopRootPostId != null).ToLookup(p => p.LoopRootPostId, StringComparer.Ordinal);
                    var files = snapshot.Files;
                    var replyFiles = snapshot.ReplyFiles;
                    var postFiles = snapshot.PostFiles;
                    Func<bool> canDragMessageFile = () => selectedWork() == work && box.IsEnabled && !sending && layout.IsLoaded;
                    var unread = snapshot.Unread;
                    ((TaskGroupUnreadPickerRow)picker.SelectedItem).Update(unread.Count);
                    UpdateMemberUnread(memberUnread,unread);
                    var next = snapshot.Revision;
                    if (revision == next) { refreshFiles(files); return; }
                    revision = next;
                    bool bottom = scroll.ScrollableHeight - scroll.VerticalOffset < 30;
                    knowledgeLinks.Clear();
                    feed.Children.Clear();
                    fileSourceAnchors.Clear();
                    attachmentAnchors.Clear();
                    fileReplyAnchors.Clear();
                    if (posts.Count == 0) feed.Children.Add(GroupWelcome(true));
                    var folds=BuildMonitorFolds(work,snapshot.Page);
                    var pinnedAnchor=snapshot.Page.AnchorFor(sourcePost);
                    var unreadRows=new HashSet<UIElement>();
                    Action<string> locatePost=id=>{
                        if(selectedWork()!=work || String.IsNullOrEmpty(id))return;
                        FrameworkElement anchor;
                        if(fileSourceAnchors.TryGetValue(id,out anchor)){showAnchor(anchor);return;}
                        if(!snapshot.AllPosts.Any(p=>p.Id==id && p.WorkId==work))return;
                        requestedFile=null;requestedPost=pinned=id;revision=null;
                        System.Threading.Interlocked.Increment(ref viewGeneration);refresh();
                    };
                    foreach (var post in posts) {
                        if (post.Id == pinnedAnchor)
                        {
                            var recent = TaskGroupButton("较早的消息  ·  返回最近消息",WorkspacePalette.Selected,WorkspacePalette.Selected,WorkspacePalette.AccentText);
                            recent.Margin = new Thickness(0,6,0,5);
                            recent.Click += delegate {
                                if (selectedWork()!=work) return;
                                requestedPost=null;requestedFile=null; pinned=null; revision=null; returnLatest=true;
                                System.Threading.Interlocked.Increment(ref viewGeneration); refresh();
                            };
                            feed.Children.Add(recent);
                        }
                        StackPanel postContent;
                        GroupMonitorNotice automation;
                        bool monitored=snapshot.Page.Notices.TryGetValue(post.Id,out automation);
                        var postCard=monitored
                            ? MonitorNoticeCard(automation,TaskGroupTime(post.CreatedAt),work+"|notice|"+post.Id,locatePost,out postContent,true)
                            : TaskGroupMessage("你",(post.LoopRootPostId==null?"你":"协作工作流")+
                                "  ·  "+TaskGroupAudience.Summary(title.Text,post)+"  ·  "+TaskGroupTime(post.CreatedAt),true,out postContent);
                        if (!monitored && !String.IsNullOrWhiteSpace(post.Body))
                        {
                            string displayedText=post.Body;
                            var body = FollowText(displayedText, "#20242C");
                            body.Margin = new Thickness(0, 4, 0, 0);
                            AddTaskGroupMessageActions(postContent, body, displayedText, displayedText, work + "|" + post.Id, true, true);
                        }
                        if(!String.IsNullOrEmpty(post.KnowledgeFileId) && post.KnowledgeVersion>0){
                            var slot=new ContentControl();
                            postContent.Children.Add(slot);
                            Action render=()=>{
                                var doc=knowledge.Items.FirstOrDefault(d=>d.File.Id==post.KnowledgeFileId);
                                slot.Content=doc==null ? null : KnowledgeLink(doc,()=>knowledge.Open(work,doc.File.Id),post.KnowledgeVersion);
                            };
                            knowledgeLinks.Add(render);
                            render();
                        }
                        Func<Button> makeReview=null;
                        string latestReviewId=null;
                        if (TaskGroupAudience.IsParallel(post))
                        {
                            var repliesForReview=GroupReplyExchange.ReadRound(post,requestsById,timelineByQuestion);
                            var status=FollowCompact(repliesForReview.Summary,11.5,
                                repliesForReview.Complete ? WorkspacePalette.Green : WorkspacePalette.Muted);
                            status.ToolTip = "成员分别回复，使用同一服务时可能排队。收到两位成员的可引用回复后，可发起互评。";
                            status.Margin = new Thickness(0,6,0,0);
                            postContent.Children.Add(status);
                            if (repliesForReview.Ids.Length>=2 && !_services.UsesDemoData) {
                                latestReviewId=repliesForReview.Ids.Last();
                                makeReview=()=>GroupReviewButton(repliesForReview.Ids.Length,()=>stageReplies(work,post.Id,repliesForReview.Ids,false));
                                postContent.Children.Add(makeReview());
                            }
                        }
                        if (post.LoopRootPostId != null)
                        {
                            var locateRoot = TaskGroupButton("返回循环原帖", "#F7F8FA", "#D3D8E0", "#303949");
                            locateRoot.HorizontalAlignment = HorizontalAlignment.Left;
                            locateRoot.Margin = new Thickness(0, 6, 0, 0);
                            locateRoot.Click += delegate {
                                FrameworkElement anchor;
                                if (selectedWork() == work && fileSourceAnchors.TryGetValue(post.LoopRootPostId, out anchor)) showAnchor(anchor);
                            };
                            postContent.Children.Add(locateRoot);
                        }
                        else if (stepsByRoot.Contains(post.Id))
                        {
                            var links = new StackPanel { Margin = new Thickness(0, 3, 0, 0) };
                            foreach (var step in stepsByRoot[post.Id])
                            {
                                var route = step.Deliveries.SingleOrDefault();
                                if (route == null) continue;
                                var ticket = requestsById[route.Ticket].SingleOrDefault();
                                var replies = timelineByQuestion[route.Ticket + ":request"]
                                    .Where(reply => WorkGroupLedger.MayDisplayReply(step, route, ticket, reply)).ToList();
                                var lines = (step.Body ?? "").Split('\n');
                                string stepHeading = SharedConversation.Abbreviate(String.Join(" · ", lines.Take(2)), 70);
                                string receipt = replies.Count == 1 ? replies[0].Id : null;
                                var jump = TaskGroupButton(stepHeading + " · " + TaskGroupMember.Caption(title.Text,route) + " · " +
                                    WorkGroupLedger.DeliveryState(step, route, ticket) + (receipt == null ? "" : " · 查看回执"),
                                    "#F7F8FA", "#D3D8E0", "#303949");
                                jump.HorizontalAlignment = HorizontalAlignment.Left;
                                jump.Margin = new Thickness(0, 4, 0, 0);
                                jump.Click += delegate {
                                    if (selectedWork() != work) return;
                                    FrameworkElement anchor;
                                    if ((receipt != null && fileReplyAnchors.TryGetValue(step.Id + "|" + receipt, out anchor)) ||
                                        fileSourceAnchors.TryGetValue(step.Id, out anchor)) showAnchor(anchor);
                                };
                                links.Children.Add(jump);
                            }
                            postContent.Children.Add(new Expander { Header = "循环交办与回执",
                                Content = links, Foreground = CreateBrush("#303949"), Margin = new Thickness(0, 6, 0, 0) });
                        }
                        MonitorFold fold;
                        var replyHost=feed;
                        if(folds.TryGetValue(post.Id,out fold))replyHost=fold.Place(feed,post,postCard);
                        else feed.Children.Add(postCard);
                        fileSourceAnchors[post.Id] = postCard;
                        var cardFiles = postFiles[post.Id].ToList();
                        if (cardFiles.Count > 0) AddTaskGroupMessageAttachments(postContent, cardFiles, canDragMessageFile, anchors:attachmentAnchors);
                        else foreach (var name in post.AttachmentNames ?? new string[0])
                            postContent.Children.Add(FollowText("附件 · " + name, "#535D6D"));
                        foreach (var row in post.Deliveries)
                        {
                            var request = requestsById[row.Ticket].FirstOrDefault();
                            var verifiedTicket = WorkGroupLedger.MatchesTicket(post, row, request);
                            string state = WorkGroupLedger.DeliveryState(post, row, request);
                            var replies = timelineByQuestion[row.Ticket + ":request"].Where(r => WorkGroupLedger.MayDisplayReply(post, row, request, r)).ToList();
                            if (verifiedTicket && row.Member == TaskGroupAudience.Admin && replies.Count == 0 &&
                                row.Target == "task-dot:" + work && DispatchQueue.IsSilentGroupReceipt(request))
                            {
                                var read = FollowCompact("✓  Dot 已阅  ·  " + TaskGroupTime(request.UpdatedAt),11,"#397566");
                                read.Margin = new Thickness(0,5,0,0);
                                postContent.Children.Add(read);
                                continue;
                            }
                            int unreadCount=replies.Count(r=>r.Id!=null && unread.ContainsKey(r.Id));
                            if(monitored){
                                if(unreadCount>0){
                                    fold.AddUnread(unreadCount);
                                }
                                string receiptTime=automation.IsReview && replies.Count!=0
                                    ? FormatConversationClock(replies.Last().RecordedAt,replies.Last().ObservedOnly) : null;
                                replyHost.Children.Add(MonitorReplyLink(automation.IsReview,replies.Count!=0,automation.IsReview && unreadCount>0,receiptTime));
                                // A monitor decision is an internal protocol message. Its safe summary is on the notice.
                                if(automation.IsReview && replies.Count!=0)continue;
                            }
                            StackPanel replyContent;
                            var replyCard = GroupReplyFrame(row.Member,TaskGroupMember.Caption(title.Text,row),state,
                                TaskGroupTime(request == null ? post.CreatedAt : request.UpdatedAt),monitored,out replyContent);
                            if (verifiedTicket && replies.Count==0 && snapshot.Recallable.Contains(row.Ticket) && !_services.UsesDemoData)
                            {
                                string recipientName=TaskGroupMember.Caption(title.Text,row);
                                var cancel=TaskGroupButton("撤回排队",WorkspacePalette.Paper,"#CED0E8",WorkspacePalette.AccentText);
                                cancel.MinHeight=32;
                                cancel.Margin=new Thickness(0,6,0,0);
                                cancel.HorizontalAlignment=HorizontalAlignment.Right;
                                cancel.ToolTip="仅撤回 "+recipientName+" 的本地待投递任务，其他成员不受影响";
                                AutomationProperties.SetName(cancel,"撤回排队 "+recipientName);
                                cancel.Click+=async delegate {
                                    if (selectedWork()!=work || !cancel.IsEnabled || !cancel.IsLoaded) return;
                                    string detail="仅取消「"+recipientName+"」尚未领取的任务，其他成员不受影响。"+
                                        (row.Member==TaskGroupAudience.Admin ? "已发出的唤醒通知会保留。" : "");
                                    if (MessageBox.Show(this,detail+"\n\n"+CollaborationTitle(monitored?automation.Display:post.Body),"撤回这位成员的排队任务？",
                                        MessageBoxButton.OKCancel,MessageBoxImage.Question,MessageBoxResult.Cancel)!=MessageBoxResult.OK ||
                                        selectedWork()!=work) return;
                                    cancel.IsEnabled=false;
                                    string result;
                                    try {
                                        bool done=await Task.Run(()=>_dispatch.TryRecallGroup(post,row,request));
                                        result=done ? "已撤回「"+recipientName+"」的排队任务，其余成员不变。" :
                                            "投递状态已变化，无法确认撤回。请查看该成员的最新回执。";
                                    }
                                    catch (Exception error) {
                                        if (!(error is IOException || error is UnauthorizedAccessException || error is InvalidDataException ||
                                            error is InvalidOperationException || error is ArgumentException)) throw;
                                        result="撤回未确认，请先查看回执。"+error.Message;
                                    }
                                    if (selectedWork()==work) {
                                        notice.Text=result;
                                        System.Threading.Interlocked.Increment(ref viewGeneration);
                                        revision=null;
                                        refresh();
                                    }
                                    else ShowBanner(recipientName+" · "+result,false);
                                };
                                replyContent.Children.Add(cancel);
                            }
                            replyHost.Children.Add(replyCard);
                            if(!monitored && unreadCount>0)unreadRows.Add(replyCard);
                            GroupReplySections(replyContent,replies,work+"|"+post.Id+"|"+row.Ticket,
                                reply=>reply.Id!=null && unread.ContainsKey(reply.Id),
                                (reply,anchor)=>{
                                    if(!String.IsNullOrEmpty(reply.Id)){
                                        fileReplyAnchors[post.Id+"|"+reply.Id]=anchor;
                                        AddTaskGroupMessageAttachments(anchor,replyFiles[post.Id+"|"+reply.Id],canDragMessageFile,anchors:attachmentAnchors);
                                    }
                                    if(!reply.VerifiedGeminiReply)return;
                                    foreach(var path in reply.LocalGeminiFiles ?? new string[0])AddGeminiGeneratedImagePreview(anchor,path);
                                    if(reply.GeminiArtifactNeedsOriginal){
                                        var original=TaskGroupButton(GeminiHistoryCheck.Pending(reply),"#F7F8FA","#D3D8E0","#303949");
                                        original.HorizontalAlignment=HorizontalAlignment.Left;
                                        original.Click+=delegate{OpenConversationOriginal(reply,post.WorkId);};
                                        anchor.Children.Add(original);
                                    }
                                },
                                reply=>GroupReplyExchange.CanQuote(post,row,request,reply)
                                    ? GroupAnalysisButton(TaskGroupMember.Caption(title.Text,row),()=>stageReplies(work,post.Id,new[]{reply.Id},false))
                                    : null,
                                reply=>makeReview!=null && reply.Id==latestReviewId && GroupReplyExchange.CanQuote(post,row,request,reply)
                                    ? makeReview():null);
                        }
                    }
                    int monitorUnread=_monitorSidebar.Update(work,title.Text,snapshot.Page.Sections.Select(s=>folds[s.AnchorId]));
                    var firstUnread=feed.Children.Cast<UIElement>().FirstOrDefault(unreadRows.Contains);
                    if(firstUnread!=null)feed.Children.Insert(feed.Children.IndexOf(firstUnread),TaskGroupUnreadDivider(unread.Count-monitorUnread));
                    refreshFiles(files);
                    if (requestedFile != null) { reveal(requestedFile); requestedFile=null; }
                    else if(requestedPost!=null){
                        var targetId=requestedPost;requestedPost=null;
                        FrameworkElement target;
                        if(selectedWork()==work && fileSourceAnchors.TryGetValue(targetId,out target))showAnchor(target);
                    }
                    else if (restoreOffset.HasValue) scroll.ScrollToVerticalOffset(restoreOffset.Value);
                    else if (bottom || returnLatest) scroll.ScrollToEnd();
                    restoreOffset=null;
                    returnLatest=false;
                } catch(Exception e) {
                    if (!layout.IsLoaded || obsolete() || selectedWork()!=work) return;
                    revision = null;
                    if (displayedGroup == null) {
                        feed.Children.Clear();
                        feed.Children.Add(FollowText("群聊暂时无法载入，将自动重试。", "#A14B0E"));
                    }
                    notice.Text="读取群聊失败："+e.Message;
                }
            };
            Action update = () => SyncComposerSend(composer);
            composer.Submit = async () => {
                if (!composer.Send.IsEnabled || sending || !mentions.Ready) return;
                var work = selectedWork();
                var files = composer.Files.ToArray();
                var body = box.Text;
                if (String.IsNullOrWhiteSpace(body) && files.Length != 0) body = "请查看附件。";
                var quote = quotes.Current;
                try {
                    GroupSendPolicy.Validate(body);
                    if (quote!=null) {
                        var sources=quote.Sources;
                        GroupReplyExchange.FormatRound(body,sources,sources);
                    }
                } catch (InvalidDataException ex) { notice.Text=ex.Message; return; }
                var checkedKeys = options.Where(o=>o.IsChecked == true).Select(o=>(string)o.Tag).ToArray();
                var shown = displayedBots;
                var shownMembers = members;
                bool registering = false;
                bool editing = false;
                GroupSendFiles batch=null;
                var selection = shownMembers.Where(m=>checkedKeys.Contains(m.Key)).Select(m=>m.Name).ToArray();
                var input = box.Text;
                var draftVersion = composer.GroupDraftVersion;
                sending = composer.Sending = true;
                picker.IsEnabled = composer.Frame.IsEnabled = quotes.Root.IsEnabled = false;
                update();
                try {
                    batch=new GroupSendFiles(files);
                    if (!await _groupSendStrip.Confirm(batch,audience.Seconds,title.Text,selection,quote!=null)) {
                        editing = true;
                        notice.Text = "已撤回，未发送。正文、收件人、附件和引用都已保留。";
                        if (!layout.IsLoaded) ShowBanner("群消息已撤回，草稿保留在「"+title.Text+"」。",false);
                        return;
                    }
                    if (selectedWork()!=work || draftVersion!=composer.GroupDraftVersion || quotes.Current!=quote ||
                        input!=box.Text || !batch.Matches(composer.Files) || !mentions.Ready ||
                        !checkedKeys.SequenceEqual(options.Where(c=>c.IsChecked==true).Select(c=>(string)c.Tag)))
                        throw new InvalidDataException("草稿或成员已变化，请核对后重新发送。");
                    update();
                    var post = await Task.Run(() => {
                        var confirmedFiles=batch.Seal(_services.DataDirectory);
                        bool wakeThisPost = CodexDotWake.Enabled(_services.DataDirectory);
                        var selected = TaskGroupAudience.ForDraft(shownMembers,checkedKeys,quote);
                        var receipts = quote == null ? null : WorkGroupLedger.ReadScopedTickets(work,
                            quote.Sources.Select(s=>s.SourceTicket),_dispatch,_services.Coordination);
                        var group = quote == null
                            ? WorkGroupLedger.Create(work, body, selected, m => _services.BotTarget(work,m),shown)
                            : ledger.CreateHandoff(work, body, selected, m => _services.BotTarget(work,m), quote,
                                w => _services.Conversation.Timeline(w,false),
                                t => receipts.SingleOrDefault(r=>r.Id==t),shown);
                        GroupSendPolicy.Validate(group.Body);
                        TaskGroupMember.CheckTargets(shownMembers,group);
                        botStore.VerifyAndLabel(shown, group);
                        group.UserSentAt=WorkStore.Now.ToString("o");
                        registering = true;
                        return RegisterGroupPost(ledger,group,confirmedFiles,wakeThisPost);

                    });
                    System.Threading.Interlocked.Increment(ref viewGeneration);
                    revision = null;
                    if (!TaskGroupAudience.HasRegistration(post)) {
                        if (selectedWork() == work)
                            notice.Text = "本次登记均未确认，草稿和附件已保留。请先核对原帖，避免重复发送。";
                        return;
                    }
                    drafts.Remove(work);
                    quotes.Clear(work);
                    if (selectedWork() != work) return;
                    box.Clear(); composer.Files.Clear(); RefreshHandoffFiles(composer);
                    mentions.ResetManualRecipients();
                    notice.Text = post.Deliveries.Any(d => !d.State.StartsWith("已登记", StringComparison.Ordinal))
                        ? "部分投递需要核对，请查看对应消息的状态。" : "";
                }catch(Exception e){
                    notice.Text = (registering ? "群聊操作中断，请查记录后再操作，不要重复发送：" : "未发送。") + e.Message;
                }
                finally {
                    if (batch!=null) batch.Dispose();
                    _groupSendStrip.Registering=false;
                    sending = composer.Sending = false;
                    picker.IsEnabled = composer.Frame.IsEnabled = quotes.Root.IsEnabled = true;
                    update();
                    if (layout.IsLoaded && IsActive && _currentView==TaskGroupView && selectedWork()==work &&
                        (editing || Keyboard.FocusedElement==null || Keyboard.FocusedElement==this)) box.Focus();
                    if (!editing) refresh();
                }
            };
            _openWorkBots = managing => {
                if (sending || _services.UsesDemoData) { notice.Text = "请在发送完成后管理 bot。"; return; }
                _refreshTaskGroupPicker();
                var chosen = EditWorkBot(pickerRows, selectedWork(), managing);
                if (chosen == null) return;
                if (chosen.WorkId != selectedWork()) _selectTaskGroup(chosen.WorkId);
                var saved=chosen.Saved;
                notice.Text = saved==null ? "已更新成员设置，原对话和历史消息已保留。" :
                    "已保存「"+saved.Name+"」"+(chosen.Provisioned?"，已新建并绑定 Codex 对话 "+saved.ThreadId.Substring(0,8):"")+
                    (saved.Id!=null ? saved.Joined ? "，已加入群聊。" : "，暂未加入群聊。" :
                        saved.Joined ? "，群聊将显示此名称。" : "，群聊仍显示默认名称。");
                refreshRoster(); membersScroll.ScrollToTop(); audience.Viewport.ScrollToTop(); update(); refresh();
            };
            bindings.Click += delegate {
                var work=selectedWork();
                if (sending || work==null) { notice.Text="请先选择群聊，等待当前发送完成。"; return; }
                OpenWorkBindingsEditor(work);
                refreshRoster(); update(); refresh();
            };
            manage.Click += delegate { _openWorkBots(true); };
            addBot.Click += delegate { _openWorkBots(false); };
            picker.SelectionChanged += delegate {
                knowledgeLinks.Clear();
                _monitorSidebar.Reset();
                if (previous != null) {
                    drafts[previous]=new HandoffDraft { Body=box.Text, Files=composer.Files.ToArray() };
                    if (displayedGroup!=null && revision!=null && scroll.IsArrangeValid) {
                        if (pinned==null && scroll.ScrollableHeight-scroll.VerticalOffset<30) reading.Remove(previous);
                        else reading[previous]=Tuple.Create(pinned,scroll.VerticalOffset);
                    }
                }
                mentions.Suspend();
                previous=selectedWork();
                var picked = picker.SelectedItem as TaskGroupUnreadPickerRow;
                title.Text = picked == null ? "请选择群聊" : picked.Name;
                title.ToolTip = title.Text;
                active.Text = picked == null ? "请选择任务" : picked.Work.Status;
                membersScroll.ScrollToTop();
                notice.Text = "";
                notice.WorkChanged();
                displayedGroup = null; pinned = null; requestedFile = null; requestedPost=null;
                restoreOffset = null;
                Tuple<string,double> savedPosition;
                if (previous!=null && reading.TryGetValue(previous,out savedPosition)) {
                    pinned=savedPosition.Item1;
                    restoreOffset=savedPosition.Item2;
                }
                returnLatest = !restoreOffset.HasValue;
                monitorButton.IsEnabled = collaboration.IsEnabled = expandFlow.IsEnabled = false;
                collaborationStatus.Text = previous == null ? "选择任务后查看协作记录" : "正在读取协作记录…";
                System.Threading.Interlocked.Increment(ref viewGeneration);
                feed.Children.Clear();
                fileSourceAnchors.Clear();
                attachmentAnchors.Clear();
                fileReplyAnchors.Clear();
                refreshFiles(new List<TaskGroupFile>());
                foreach (var flag in memberUnread.Values) flag.Visibility = Visibility.Collapsed;
                if (previous != null) feed.Children.Add(FollowText("正在加载群聊…", "#535D6D"));
                changing=true;
                composer.GroupDraftVersion++;
                composer.Work = (picker.SelectedItem == null ? null : ((TaskGroupUnreadPickerRow)picker.SelectedItem).Work);
                HandoffDraft draft;
                if (previous == null || !drafts.TryGetValue(previous, out draft)) draft = null;
                composer.Files.Clear();
                if (draft != null) composer.Files.AddRange(draft.Files);
                box.Text = draft == null ? "" : draft.Body;
                RefreshHandoffFiles(composer);
                changing=false;revision=null;quotes.Show();
                loadRoster(layout.IsLoaded && !selectingFromNavigation);
                update();refresh();
            };
            box.TextChanged += delegate {if(!changing)update();};
            Func<string, string[]> groupUnreadKeys = work => {
                var posts = ledger.Read(work, null);
                var ticketIds = new HashSet<string>(posts.SelectMany(p => p.Deliveries).Select(d => d.Ticket).Where(t => !String.IsNullOrEmpty(t)), StringComparer.Ordinal);
                if (ticketIds.Count == 0) return new string[0];
                return groupUnread.Unread(work, posts, WorkGroupLedger.ReadScopedTickets(work, ticketIds, _dispatch, _services.Coordination),
                    _services.Conversation.Timeline(work, saveReplyFiles: false));
            };
            var groupRead = TaskGroupButton("标为已读", "#FFFFFF", "#D3D8E0", "#303949");
            AutomationProperties.SetName(groupRead, "群聊标为已读");
            groupRead.ToolTip = "将当前群聊已经收到的模型回复标为已读";
            badge.Child = new StackPanel { Orientation = Orientation.Horizontal };
            ((StackPanel)badge.Child).Children.Add(active);
            ((StackPanel)badge.Child).Children.Add(groupRead);
            ((StackPanel)badge.Child).Children.Add(toggleFiles);
            Action<string, AgentWorkflowTemplate, bool, bool> openCollaboration = (expected, preset, fullscreen, generalWorkflow) => {
                var chosen = selectedWork();
                if (chosen == null || _services.UsesDemoData || (expected != null && chosen != expected)) return;
                var selected = ((TaskGroupUnreadPickerRow)picker.SelectedItem).Work;
                OpenTaskCollaboration(chosen, selected.Title, ledger, postId => {
                    FrameworkElement anchor;
                    if (selectedWork() != chosen || !fileSourceAnchors.TryGetValue(postId, out anchor)) return false;
                    showAnchor(anchor);
                    return true;
                }, (source, reply, revise) => {
                    return stageReplies(chosen,source,new[]{reply},revise);
                }, fullscreen, preset, generalWorkflow);
            };
            _openTaskGroupWorkflow = (work, preset) => openCollaboration(work, preset, false, true);
            monitorButton.Click += delegate {
                var work=selectedWork();
                OpenGroupMonitor(work,title.Text);
                if(work==selectedWork()) { ShowMonitorButton(monitorButton,work,members); refreshRoster(); }
            };
            collaboration.Click += delegate { openCollaboration(null, null, false, false); };
            expandFlow.Click += delegate { openCollaboration(null, null, true, false); };
            bool scanningBadges = false;
            Action refreshGroupBadges = async () => {
                if (_services.UsesDemoData || scanningBadges) return;
                scanningBadges = true;
                try {
                    foreach (var row in pickerRows.ToArray())
                    {
                        if (!layout.IsLoaded) break;
                        if (row.WorkId == selectedWork()) continue;
                        try {
                            var count = await Task.Run(() => groupUnreadKeys(row.WorkId).Length);
                            if (layout.IsLoaded && row.WorkId != selectedWork()) row.Update(count);
                        }
                        catch (IOException) { /* Keep the last verified indicator. */ }
                        catch (UnauthorizedAccessException) { /* Keep the last verified indicator. */ }
                    }
                } finally { scanningBadges = false; }
            };
            groupRead.Click += async delegate {
                var work = selectedWork();
                if (work == null || _services.UsesDemoData || !groupRead.IsEnabled) return;
                groupRead.IsEnabled = false;
                System.Threading.Interlocked.Increment(ref viewGeneration);
                try {
                    await Task.Run(() => groupUnread.Mark(work, groupUnreadKeys(work)));
                    refreshGroupBadges(); refresh();
                }
                catch (IOException) { groupRead.ToolTip = "已读状态未保存，请稍后重试"; }
                catch (UnauthorizedAccessException) { groupRead.ToolTip = "已读状态未保存，请检查本地写入权限"; }
                finally { groupRead.IsEnabled = true; }
            };
            _refreshTaskGroupPicker = () => {
                if (sending) return;
                WorkSummary snapshot;
                try { snapshot = _services.WorkspaceStore.Read(WorkStore.Now.Date); }
                catch (SystemException error)
                {
                    if (!(error is IOException || error is UnauthorizedAccessException || error is InvalidDataException)) throw;
                    picker.ToolTip = "暂时无法刷新任务列表，请稍后重试。";
                    return;
                }
                TaskGroupUnreadPickerRow.RefreshRows(pickerRows, snapshot.Work);
                picker.ToolTip = null;
                var selected = picker.SelectedItem as TaskGroupUnreadPickerRow;
                if (selected != null) {
                    composer.Work = selected.Work;
                    if (title.Text != selected.Name) {
                        title.Text = selected.Name;
                        title.ToolTip = selected.Name;
                        revision = null;
                        refreshRoster();
                    }
                }
            };
            picker.IsKeyboardFocusWithinChanged += delegate { if (picker.IsKeyboardFocusWithin && !sending) _refreshTaskGroupPicker(); };
            var timer = new DispatcherTimer { Interval=TimeSpan.FromSeconds(4) };
            timer.Tick+=delegate {if(!sending) refresh();};
            layout.Loaded+=delegate {
                timer.Start();
                if (!sending) { refreshRoster();update();refresh(); }
                refreshGroupBadges();
            };
            layout.Unloaded+=delegate {
                _monitorSidebar.Close();
                System.Threading.Interlocked.Increment(ref viewGeneration);
                System.Threading.Interlocked.Increment(ref rosterVersion);
                timer.Stop();
            };
            update();return layout;
        }
    }
}
