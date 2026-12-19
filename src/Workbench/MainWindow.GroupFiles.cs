using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private enum GroupFileFacet { Type, Sender, Date }
        private enum GroupFileSort { Default, Newest, Oldest, Name }

        // The visible file is deduplicated, but a hit always links to the occurrence
        // that matched all selected terms. A match cannot mix authors from different posts.
        private sealed class GroupFileHit
        {
            internal TaskGroupFile File, Record;
            internal string Subject;
            internal DateTimeOffset Stamp;
            internal int NameMatches;
            public override string ToString() { return File.Name + " · " + File.Member; }
        }

        private sealed class GroupFileQuery
        {
            internal string Text = "";
            internal GroupFileSort Sort;
            internal readonly Dictionary<GroupFileFacet,string> Filters = new Dictionary<GroupFileFacet,string>();

            internal void Reset()
            {
                Filters.Clear();
                Text = "";
                Sort = GroupFileSort.Default;
            }

            internal static string Category(GroupFileFacet facet, TaskGroupFile file, DateTime today)
            {
                switch (facet) {
                    case GroupFileFacet.Type:
                        var ext = Path.GetExtension(file.Name).TrimStart('.').ToLowerInvariant();
                        if (ext == "html" || ext == "htm") return "HTML";
                        if (" png jpg jpeg webp gif svg bmp tif tiff ico heic avif ".Contains(" " + ext + " ") && ext.Length > 0) return "图片";
                        if (" zip rar 7z tar gz bz2 xz tgz ".Contains(" " + ext + " ") && ext.Length > 0) return "压缩包";
                        if (" doc docx pdf wps rtf odt txt md ppt pptx wpt xls xlsx et csv tsv dps ".Contains(" " + ext + " ") && ext.Length > 0) return "文档";
                        if (" mp4 mov mkv wav mp3 m4a flac webm ".Contains(" " + ext + " ") && ext.Length > 0) return "媒体";
                        return "其他";
                    case GroupFileFacet.Sender:
                        return String.IsNullOrWhiteSpace(file.Member) ? "未知发送方" : file.Member;
                    case GroupFileFacet.Date:
                        var time = TaskGroupFileTime(file.At);
                        if (time == DateTimeOffset.MinValue) return "日期未知";
                        var date = time.ToLocalTime().Date;
                        if (date == today) return "今天";
                        if (date == today.AddDays(-1)) return "昨天";
                        var monday = today.AddDays(-((7 + (int)today.DayOfWeek - (int)DayOfWeek.Monday) % 7));
                        return date >= monday && date < today ? "本周" : "历史";
                    default: return "";
                }
            }

            internal static IEnumerable<TaskGroupFile> Sources(TaskGroupFile file)
            {
                yield return file;
                if (file.OtherSources != null) foreach (var row in file.OtherSources) yield return row;
            }

            internal List<GroupFileHit> Results(IEnumerable<TaskGroupFile> records, DateTime today, GroupFileFacet? except = null)
            {
                var terms = Text.Split((char[])null,StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var hits = new List<GroupFileHit>();
                foreach (var record in records)
                {
                    var versions = Sources(record);
                    if (Sort == GroupFileSort.Oldest) versions = versions.Reverse();
                    foreach (var file in versions)
                    {
                        if (!Filters.All(f => f.Key == except || Category(f.Key,file,today) == f.Value)) continue;
                        var date = TaskGroupFileTime(file.At);
                        var subject = (file.Subject ?? "").Replace('\n',' ').Replace('\r',' ').Replace('\t',' ').Trim();
                        var tags = String.Join("\n",file.Name,file.Member,file.Provider,Category(GroupFileFacet.Type,file,today),
                            Category(GroupFileFacet.Date,file,today),date == DateTimeOffset.MinValue ? "" : date.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                        int match = -1, names = 0;
                        bool include = true;
                        foreach (var term in terms)
                        {
                            if (file.Name.IndexOf(term,StringComparison.OrdinalIgnoreCase) >= 0) { names++; continue; }
                            if (tags.IndexOf(term,StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            int at = subject.IndexOf(term,StringComparison.OrdinalIgnoreCase);
                            if (at < 0) { include = false; break; }
                            if (match < 0) match = at;
                        }
                        if (!include) continue;
                        if (match > 10) subject = "…" + subject.Substring(match - 9);
                        hits.Add(new GroupFileHit { File=file, Record=record, Subject=subject, Stamp=date, NameMatches=names });
                        if (except == null) break;
                    }
                }
                if (except != null) return hits;
                if (Sort == GroupFileSort.Newest) return hits.OrderByDescending(h => h.Stamp).ToList();
                if (Sort == GroupFileSort.Name) return hits.OrderBy(h => h.File.Name,StringComparer.OrdinalIgnoreCase).ThenByDescending(h => h.Stamp).ToList();
                if (Sort == GroupFileSort.Oldest) return hits.OrderBy(h => h.Stamp).ToList();
                return hits.OrderByDescending(h => h.NameMatches).ThenByDescending(h => h.Stamp).ToList();
            }
        }

        private sealed class GroupFileBrowser : IValueConverter
        {
            internal readonly DockPanel Root = new DockPanel { Margin = new Thickness(11,12,11,8) };
            internal readonly Button Expand;
            internal readonly TextBox Search;
            internal readonly GroupFileQuery Query = new GroupFileQuery();
            internal readonly ListBox Results;
            private readonly TextBlock count, hint, empty;
            private readonly Button reset, sort;
            private readonly MainWindow owner;
            private readonly Dictionary<GroupFileFacet,Button> facets = new Dictionary<GroupFileFacet,Button>();
            private readonly Dictionary<GroupFileFacet,string> captions = new Dictionary<GroupFileFacet,string> {
                { GroupFileFacet.Type,"全部类型" }, { GroupFileFacet.Sender,"全部成员" }, { GroupFileFacet.Date,"全部日期" }
            };
            private readonly string[] ordering = { "默认排序", "最新优先", "最早优先", "按文件名" };
            private readonly Border host;
            private Window expanded;
            private readonly Func<string> current;
            private List<TaskGroupFile> records = new List<TaskGroupFile>();
            private string work, revision;
            private DateTime today;
            private bool preparing;
            internal Action<TaskGroupFile> Locate, Hide;
            internal Func<TaskGroupFile,bool> AddToDraft;
            internal Action<string,TaskGroupFile> AddToKnowledge;
            internal TaskGroupFile[] KnowledgeSources(string id)
            {
                if(id==null || current()!=id || work!=id)return new TaskGroupFile[0];
                return records.SelectMany(GroupFileQuery.Sources)
                    .Where(f=>f.Path!=null && KnowledgeFormats.Supported(f.Name)).ToArray();
            }
            internal Func<bool> Editable;
            internal Action<string> Notice;
            internal FrameworkElement Container { get { return host; } }

            internal GroupFileBrowser(MainWindow owner, Func<string> current, Func<string> title)
            {
                this.owner = owner;
                this.current = current;
                host = new Border { Child = Root, Background = Brushes.White, BorderBrush = CreateBrush(WorkspacePalette.Line),
                    BorderThickness = new Thickness(1,0,0,0) };
                var top = new StackPanel();
                DockPanel.SetDock(top,Dock.Top);
                Root.Children.Add(top);
                var heading = new DockPanel { Margin = new Thickness(0,0,0,9) };
                Expand = ButtonFor("展开","展开本群文件",false);
                Expand.Click += delegate { Open(title()); };
                DockPanel.SetDock(Expand,Dock.Right);
                heading.Children.Add(Expand);
                var caption = FollowCompact("群聊文件",15,WorkspacePalette.Ink);
                caption.FontWeight = FontWeights.SemiBold;
                caption.VerticalAlignment = VerticalAlignment.Center;
                heading.Children.Add(caption);
                top.Children.Add(heading);
                var entry = new DockPanel();
                var icon = WorkspaceIcon("搜索",WorkspacePalette.Muted,15);
                icon.Margin = new Thickness(8,0,5,0);
                DockPanel.SetDock(icon,Dock.Left);
                entry.Children.Add(icon);
                var edit = new Grid();
                Search = new TextBox { FontSize = 12.5, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                    VerticalContentAlignment = VerticalAlignment.Center, Foreground = CreateBrush(WorkspacePalette.Ink),
                    Padding = new Thickness(2,4,5,4), MinHeight = 32, MaxLength = 256 };
                AutomationProperties.SetName(Search,"搜索本群文件");
                AutomationProperties.SetAutomationId(Search,"group-files-search");
                Search.ToolTip = "查找本群所有历史文件，可用空格组合文件名、后缀、成员、日期和原帖关键词。";
                hint = FollowCompact("文件名、成员、原帖",12,WorkspacePalette.Muted);
                hint.Margin = new Thickness(4,0,2,0);
                hint.VerticalAlignment = VerticalAlignment.Center;
                hint.IsHitTestVisible = false;
                edit.Children.Add(Search); edit.Children.Add(hint);
                entry.Children.Add(edit);
                var field = new Border { Child = entry, CornerRadius = new CornerRadius(8), Background = CreateBrush(WorkspacePalette.Surface),
                    BorderBrush = CreateBrush(WorkspacePalette.Line), BorderThickness = new Thickness(1) };
                Search.IsKeyboardFocusWithinChanged += delegate {
                    field.BorderBrush = CreateBrush(Search.IsKeyboardFocusWithin ? WorkspacePalette.Accent : WorkspacePalette.Line);
                };
                Search.TextChanged += delegate {
                    hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                    if (preparing) return;
                    Query.Text = Search.Text;
                    Draw(true);
                };
                Search.PreviewKeyDown += delegate(object sender,KeyEventArgs args) {
                    if (args.Key == Key.Escape && Search.Text.Length > 0) { Search.Clear(); args.Handled=true; }
                    if (args.Key == Key.Down && Results.Items.Count > 0) {
                        Results.SelectedIndex=0;
                        Results.Focus();
                        args.Handled=true;
                    }
                };
                top.Children.Add(field);
                var filters = new UniformGrid { Columns=2,Margin=new Thickness(-2,6,-2,1) };
                foreach (GroupFileFacet facet in Enum.GetValues(typeof(GroupFileFacet)))
                {
                    var button = ButtonFor(captions[facet],captions[facet],true);
                    facets.Add(facet,button);
                    button.Click += delegate { Menu(facet,button); };
                    AutomationProperties.SetAutomationId(button,"group-files-" + facet);
                    filters.Children.Add(button);
                }
                sort = ButtonFor(ordering[0],"文件排序",true);
                sort.Click += delegate {
                    var popup = new ContextMenu();
                    foreach (GroupFileSort value in Enum.GetValues(typeof(GroupFileSort))) {
                        var item = new MenuItem { Header=ordering[(int)value],IsChecked=Query.Sort==value };
                        item.Click += delegate { Query.Sort=value; Draw(true); };
                        popup.Items.Add(item);
                    }
                    ShowMenu(popup,sort);
                };
                AutomationProperties.SetAutomationId(sort,"group-files-sort");
                filters.Children.Add(sort);
                top.Children.Add(filters);
                var summary = new DockPanel { Margin=new Thickness(1,2,0,5) };
                reset = ButtonFor("重置","重置文件搜索和筛选",false);
                reset.Click += delegate { Clear(); };
                DockPanel.SetDock(reset,Dock.Right); summary.Children.Add(reset);
                count = FollowCompact("",12,WorkspacePalette.Muted);
                count.VerticalAlignment = VerticalAlignment.Center;
                AutomationProperties.SetAutomationId(count,"group-files-count");
                summary.Children.Add(count); top.Children.Add(summary);
                var output = new Grid();
                empty = FollowText("",WorkspacePalette.Muted);
                empty.Margin = new Thickness(6,35,6,5);
                empty.TextAlignment = TextAlignment.Center;
                var template = new FrameworkElementFactory(typeof(ContentControl));
                template.SetBinding(ContentControl.ContentProperty,new Binding { Converter=this });
                template.SetValue(Control.HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch);
                Results = new ListBox { BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                    HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(0),
                    ItemTemplate=new DataTemplate { VisualTree=template } };
                var containerStyle = new Style(typeof(ListBoxItem));
                containerStyle.Setters.Add(new Setter(Control.PaddingProperty,new Thickness(0)));
                containerStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch));
                containerStyle.Setters.Add(new Setter(Control.BorderThicknessProperty,new Thickness(0)));
                Results.ItemContainerStyle=containerStyle;
                ScrollViewer.SetHorizontalScrollBarVisibility(Results,ScrollBarVisibility.Disabled);
                ScrollViewer.SetVerticalScrollBarVisibility(Results,ScrollBarVisibility.Auto);
                ScrollViewer.SetCanContentScroll(Results,true);
                VirtualizingPanel.SetIsVirtualizing(Results,true);
                VirtualizingPanel.SetVirtualizationMode(Results,VirtualizationMode.Recycling);
                VirtualizingPanel.SetScrollUnit(Results,ScrollUnit.Pixel);
                AutomationProperties.SetName(Results,"本群文件搜索结果");
                Results.PreviewKeyDown += delegate(object sender,KeyEventArgs args) {
                    if (args.Key != Key.Enter || !(args.OriginalSource is ListBoxItem) || Results.SelectedItem == null) return;
                    args.Handled=true;
                    Jump(((GroupFileHit)Results.SelectedItem).File);
                };
                output.Children.Add(Results);
                output.Children.Add(empty);
                Root.Children.Add(output);
                Draw(true);
            }

            private Button ButtonFor(string caption, string accessible, bool choice)
            {
                var b = owner.TaskGroupButton(caption,"#FFFFFF",choice ? WorkspacePalette.Line : "#FFFFFF",WorkspacePalette.AccentText);
                b.Cursor=Cursors.Hand;
                b.FontSize=12;
                b.FontFamily=new FontFamily("Microsoft YaHei UI");
                b.MinHeight=choice ? 29 : 23;
                b.Padding=choice ? new Thickness(6,3,5,3) : new Thickness(4,1,4,1);
                if (choice) { b.Margin = new Thickness(2); b.HorizontalContentAlignment=HorizontalAlignment.Stretch; }
                AutomationProperties.SetName(b,accessible);
                return b;
            }

            private static void SetChoice(Button b, string label, bool active, string hint)
            {
                var display = new DockPanel();
                var arrow = FollowCompact("⌄",12,active ? WorkspacePalette.AccentText : WorkspacePalette.Muted);
                arrow.Margin=new Thickness(2,-3,0,0);
                DockPanel.SetDock(arrow,Dock.Right); display.Children.Add(arrow);
                var text = FollowCompact(label,12,active ? WorkspacePalette.AccentText : WorkspacePalette.Ink);
                text.TextTrimming=TextTrimming.CharacterEllipsis;
                display.Children.Add(text);
                b.Content=display;
                b.Background=CreateBrush(active ? WorkspacePalette.Selected : WorkspacePalette.Paper);
                b.ToolTip=hint;
                AutomationProperties.SetName(b,hint);
            }

            private static void ShowMenu(ContextMenu menu, Button target)
            {
                menu.Placement=PlacementMode.Bottom;
                menu.PlacementTarget=target;
                menu.IsOpen=true;
            }

            private void Menu(GroupFileFacet facet, Button button)
            {
                string selected;
                Query.Filters.TryGetValue(facet,out selected);
                var menu = new ContextMenu();
                var all = new MenuItem { Header=captions[facet], IsChecked=selected==null };
                all.Click += delegate { Query.Filters.Remove(facet); Draw(true); };
                menu.Items.Add(all);
                var options=Query.Results(records,today,facet).GroupBy(h => GroupFileQuery.Category(facet,h.File,today))
                    .Select(g => new { Key=g.Key, Count=g.Select(h => h.Record).Distinct().Count() });
                foreach (var v in options.OrderByDescending(o => o.Count).ThenBy(o => o.Key))
                {
                    var item = new MenuItem { Header=new TextBlock { Text=v.Key + "   ·   " + v.Count }, IsChecked=selected==v.Key };
                    item.Click += delegate { Query.Filters[facet]=v.Key; Draw(true); };
                    menu.Items.Add(item);
                }
                ShowMenu(menu,button);
            }

            private void Clear()
            {
                preparing=true;
                try { Query.Reset(); Search.Clear(); }
                finally { preparing=false; }
                Draw(true);
            }

            internal void Update(string id, List<TaskGroupFile> files)
            {
                var day=DateTime.Today;
                var key=String.Join("|",files.Select(f => f.Occurrence + f.Path + f.Member + f.At + f.Size + String.Join(",",f.Occurrences)));
                bool switched=work!=id;
                if (!switched && revision==key && today==day) return;
                today=day;
                work=id;
                revision=key;
                records=files;
                if (switched) Clear();
                else Draw(false);
            }

            private void Draw(bool start)
            {
                Expand.IsEnabled=Search.IsEnabled=work!=null;
                bool filtered=Query.Filters.Count!=0 || !String.IsNullOrWhiteSpace(Query.Text);
                reset.Visibility=filtered || Query.Sort!=GroupFileSort.Default ? Visibility.Visible : Visibility.Collapsed;
                foreach (var pair in facets) {
                    string key;
                    bool active=Query.Filters.TryGetValue(pair.Key,out key);
                    SetChoice(pair.Value,key ?? captions[pair.Key],active,captions[pair.Key] + (active ? " · " + key : ""));
                    pair.Value.IsEnabled=records.Count>0 || active;
                }
                var order=Query.Sort==GroupFileSort.Default ? (String.IsNullOrWhiteSpace(Query.Text) ? "最新优先" : "最相关") : ordering[(int)Query.Sort];
                SetChoice(sort,order,Query.Sort!=GroupFileSort.Default,"文件排序 · " + order);
                sort.IsEnabled=records.Count>0;
                var hits=Query.Results(records,today);
                count.Text=filtered ? "找到 " + hits.Count + " / " + records.Count + " 份" : "共 " + records.Count + " 份文件";
                empty.Text=work==null ? "选择群聊后查看文件" : records.Count==0 ? "本群暂无文件" : "未找到相关文件\n可更换关键词或重置筛选";
                empty.Visibility=hits.Count==0 ? Visibility.Visible : Visibility.Collapsed;
                Results.ItemsSource=hits;
                if (start && hits.Count>0) Results.ScrollIntoView(hits[0]);
            }

            private void Open(string title)
            {
                if (work == null || expanded != null) return;
                expanded = new Window { Owner=owner,Title="群聊文件 · " + title,Width=760,Height=680,
                    MinWidth=400,MinHeight=400,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false };
                host.Child=null;
                try {
                    Expand.Visibility=Visibility.Collapsed;
                    expanded.Content=Root;
                    expanded.ContentRendered+=delegate { Search.Focus(); };
                    expanded.ShowDialog();
                } finally {
                    expanded.Content=null;
                    expanded=null;
                    Expand.Visibility=Visibility.Visible;
                    host.Child=Root;
                }
            }

            private void Jump(TaskGroupFile file)
            {
                if (current()!=work || Locate==null) return;
                if (expanded!=null) expanded.Close();
                Locate(file);
            }

            // Build only cards in the viewport. Filtering starts from the entire group index.
            public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
            {
                var hit=value as GroupFileHit;
                if (hit==null) return null;
                var file=hit.File;
                var key=work;
                Func<bool> live=() => key!=null && current()==key && work==key && records.Contains(hit.Record);
                var body=new StackPanel();
                var head=new DockPanel { Background=Brushes.Transparent };
                string kind,color;
                var icon=BuildDocumentFileIcon(file.Name,false,out kind,out color,galleryIcon:true);
                icon.Margin=new Thickness(0,1,8,0);
                icon.VerticalAlignment=VerticalAlignment.Top;
                DockPanel.SetDock(icon,Dock.Left); head.Children.Add(icon);
                var label=FollowCompact(file.Name,12.5,WorkspacePalette.Ink);
                label.FontWeight=FontWeights.SemiBold;
                label.TextWrapping=TextWrapping.Wrap;
                label.TextTrimming=TextTrimming.CharacterEllipsis;
                label.LineHeight=18; label.MaxHeight=54;
                head.Children.Add(label);
                head.ToolTip=file.Name + (file.Path==null ? "\n本机副本不可用" : "\n拖入输入框可作为附件");
                if (file.Path!=null)
                    EnableAttachmentDrag(head,file.Path,available:()=>live() && Editable!=null && Editable(),displayName:file.Name);
                body.Children.Add(head);
                var author=FollowCompact(file.Member,11.5,TaskGroupAccent(file.Provider ?? file.Member));
                author.TextTrimming=TextTrimming.CharacterEllipsis;
                author.Margin=new Thickness(0,5,0,1);
                author.ToolTip=file.Member;
                body.Children.Add(author);
                var local=hit.Stamp==DateTimeOffset.MinValue ? "日期未知" : hit.Stamp.ToLocalTime().ToString(hit.Stamp.ToLocalTime().Year==today.Year ? "MM-dd HH:mm" : "yyyy-MM-dd HH:mm");
                var metadata=FollowCompact(local + (String.IsNullOrEmpty(file.Size) ? "" : "  ·  " + file.Size),11,WorkspacePalette.Muted);
                metadata.TextTrimming=TextTrimming.CharacterEllipsis;
                body.Children.Add(metadata);
                if (!String.IsNullOrWhiteSpace(hit.Subject)) {
                    var subject=FollowCompact("原帖 · " + hit.Subject,11.5,WorkspacePalette.Muted);
                    subject.TextTrimming=TextTrimming.CharacterEllipsis;
                    subject.Margin=new Thickness(0,3,0,0);
                    subject.ToolTip=new TextBlock { Text=hit.Subject.Length>260 ? hit.Subject.Substring(0,260)+"…" : hit.Subject,
                        MaxWidth=375, TextWrapping=TextWrapping.Wrap };
                    body.Children.Add(subject);
                }
                var actions=new WrapPanel { Margin=new Thickness(-3,5,0,0) };
                bool direct=file.Path==null || ResultLocalPath(file.Path)!=null;
                var open=ButtonFor(file.Path==null ? "不可用" : direct ? "打开" : "文件夹",(direct ? "打开文件 " : "定位文件夹 ")+file.Name,false);
                open.IsEnabled=file.Path!=null;
                open.ToolTip=file.Path==null ? "本机副本不可用，请定位消息查看来源。" : direct ? "打开本机文件" : "打开所在文件夹";
                open.Click+=delegate {
                    if (!live()) return;
                    if (file.Path==null || !File.Exists(file.Path)) { Report("本机文件不可用，请定位消息查看来源。"); return; }
                    try {
                        if (!direct)
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.GetDirectoryName(file.Path)) { UseShellExecute=true });
                        else if (IsAttachmentImage(Path.GetExtension(file.Path))) owner.ShowAttachmentPreview(file.Name,file.Path,null,Window.GetWindow(open));
                        else owner.OpenTaskGroupDocument(file.Path);
                    } catch (Exception ex) {
                        if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception)) throw;
                        Report("无法打开文件。" + ex.Message);
                    }
                };
                actions.Children.Add(open);
                var locate=ButtonFor("定位消息","定位文件消息 " + file.Name,false);
                locate.Click+=delegate { if (live()) Jump(file); };
                actions.Children.Add(locate);
                var more=ButtonFor("···","更多文件操作 " + file.Name,false);
                more.ToolTip="复制、显示位置或移除记录";
                actions.Children.Add(more);
                body.Children.Add(actions);
                var card=new Border { Child=body,Background=Brushes.White,Padding=new Thickness(8,9,8,7),
                    BorderThickness=new Thickness(1),BorderBrush=CreateBrush(WorkspacePalette.Line),
                    CornerRadius=new CornerRadius(9),Margin=new Thickness(0,0,3,7) };
                AutomationProperties.SetName(card,file.Name);
                owner.BindTaskGroupFileMenu(card,file,f => live() && AddToDraft!=null && AddToDraft(f));
                var menu=card.ContextMenu ?? new ContextMenu();
                card.ContextMenu=menu;
                if (menu.Items.Count>0) menu.Items.Add(new Separator());
                if (file.Path!=null && KnowledgeFormats.Supported(file.Name) && AddToKnowledge!=null) {
                    var collect=new MenuItem { Header="加入任务知识库…" };
                    collect.Click+=delegate {
                        if(!live() || Editable==null || !Editable())return;
                        if(expanded!=null)expanded.Close();
                        if(live())AddToKnowledge(key,file);
                    };
                    menu.Items.Add(collect);
                }
                var hide=new MenuItem { Header="从文件栏移除…",Foreground=CreateBrush(WorkspacePalette.Red) };
                hide.Click+=delegate {
                    if (!live() || Hide==null) return;
                    if (MessageBox.Show(Window.GetWindow(card) ?? owner,"从本群文件栏移除「" + file.Name + "」" +
                        (hit.Record.Occurrences.Count>1 ? "及其 " + hit.Record.Occurrences.Count + " 条相同内容记录" : "") +
                        "？\n原文件和群聊消息会保留。","移除文件记录",MessageBoxButton.YesNo,MessageBoxImage.Question,
                        MessageBoxResult.No)==MessageBoxResult.Yes && live()) Hide(hit.Record);
                };
                menu.Items.Add(hide);
                more.Click+=delegate { if (live()) ShowMenu(menu,more); };
                return card;
            }

            private void Report(string message)
            {
                if (expanded!=null) MessageBox.Show(expanded,message,"群聊文件");
                else if (Notice!=null) Notice(message);
            }

            public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
            {
                throw new NotSupportedException();
            }
        }
    }
}
