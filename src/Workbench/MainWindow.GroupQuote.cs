using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private Button GroupReviewButton(int count, Action stage)
        {
            var review=TaskGroupButton("发起互评 · "+count+" 份回复","#F7F6FF","#D4CEF9",WorkspacePalette.AccentText);
            review.HorizontalAlignment=HorizontalAlignment.Left;
            review.Margin=new Thickness(0,6,0,0);
            review.MinHeight=32;
            review.ToolTip="逐份预览每位成员最近一份可引用回复，可摘录或移除。请自行选择下一轮收件人并发送。";
            review.Click+=delegate { stage(); };
            return review;
        }

        private sealed class GroupQuotePanel
        {
            private readonly Dictionary<string,GroupHandoffPreview> drafts = new Dictionary<string,GroupHandoffPreview>();
            private readonly Func<string> selected;
            private readonly Action changed;
            private readonly TextBox text;
            private readonly Button excerpt, reset, drop;
            private readonly ComboBox participants;
            private bool updating;
            private GroupHandoffPreview Active {
                get {
                    var quote=Current;
                    int index=participants.SelectedIndex;
                    return quote==null || index<=0 || index>quote.OtherReplies.Length ? quote : quote.OtherReplies[index-1];
                }
            }
            private readonly Expander content;
            internal readonly Border Root;
            internal GroupHandoffPreview Current {
                get {
                    var work = selected();
                    GroupHandoffPreview value;
                    return work != null && drafts.TryGetValue(work,out value) ? value : null;
                }
            }

            internal GroupQuotePanel(MainWindow owner, Func<string> selected, Action changed, Action removed = null)
            {
                this.selected = selected;
                this.changed = changed;
                var layout = new DockPanel();
                Root = new Border { Background = CreateBrush("#F5F3FF"), CornerRadius = new CornerRadius(8),
                    Margin = new Thickness(0,0,0,6), Padding = new Thickness(8,5,8,5), Child = layout,
                    Visibility = Visibility.Collapsed };
                var remove = owner.TaskGroupButton("取消引用", "#FFFFFF",WorkspacePalette.Line,WorkspacePalette.Ink);
                remove.VerticalAlignment = VerticalAlignment.Top;
                remove.Click += delegate { Clear(selected()); if (removed != null) removed(); };
                DockPanel.SetDock(remove,Dock.Right);
                layout.Children.Add(remove);
                var body = new StackPanel();
                text = new TextBox { IsReadOnly = true, IsReadOnlyCaretVisible = true, TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0), Foreground = CreateBrush(WorkspacePalette.Ink), FontSize = 12 };
                AutomationProperties.SetName(text, "引用原文");
                var selector = new DockPanel { Margin = new Thickness(0,4,0,3) };
                participants = new ComboBox { MaxWidth=310,MinHeight=30,HorizontalAlignment=HorizontalAlignment.Left,
                    VerticalContentAlignment=VerticalAlignment.Center, Margin=new Thickness(0,0,6,0) };
                AutomationProperties.SetName(participants,"逐份预览互评回复");
                drop = owner.TaskGroupButton("移除这份","#FFFFFF",WorkspacePalette.Line,WorkspacePalette.Ink);
                drop.MinHeight=30;
                drop.ToolTip="只从本次引用中移除这份回复，原帖不变";
                DockPanel.SetDock(drop,Dock.Right);
                selector.Children.Add(drop);
                selector.Children.Add(participants);
                body.Children.Add(selector);
                body.Children.Add(text);
                var actions = new WrapPanel();
                excerpt = owner.TaskGroupButton("仅引用选中文字", "#FFFFFF",WorkspacePalette.Line,WorkspacePalette.AccentText);
                reset = owner.TaskGroupButton("恢复全文", "#FFFFFF",WorkspacePalette.Line,WorkspacePalette.Ink);
                foreach (var action in new[]{excerpt,reset}) {
                    action.FontSize = 11; action.Padding = new Thickness(6,1,6,1);
                    action.MinHeight = 23; action.Margin = new Thickness(0,3,5,0);
                    actions.Children.Add(action);
                }
                body.Children.Add(actions);
                content = new Expander { Content = body, Foreground = CreateBrush(WorkspacePalette.AccentText),
                    Margin = new Thickness(0,0,6,0), VerticalAlignment = VerticalAlignment.Center };
                layout.Children.Add(content);
                selector.SetBinding(UIElement.VisibilityProperty,new System.Windows.Data.Binding("Visibility") { Source=participants });
                participants.SelectionChanged+=delegate { if (!updating) Preview(); };
                drop.Click+=delegate {
                    var current=Current;
                    if (current==null || current.OtherReplies.Length==0 || participants.SelectedIndex<0) return;
                    Set(GroupReplyExchange.Combine(current.Sources.Where(s=>s!=Active).ToArray()));
                };
                text.SelectionChanged += delegate { excerpt.IsEnabled = !String.IsNullOrWhiteSpace(text.SelectedText); };
                excerpt.Click += delegate {
                    var quote = Active;
                    if (quote == null || String.IsNullOrWhiteSpace(text.SelectedText)) return;
                    // TextBox normalizes line endings. Preserve exactly the same span in the source.
                    var source = quote.Excerpt ?? quote.SourceText;
                    int first = source == text.Text ? text.SelectionStart : OriginalOffset(source,text.SelectionStart);
                    int last = source == text.Text ? text.SelectionStart + text.SelectionLength : OriginalOffset(source,text.SelectionStart+text.SelectionLength);
                    quote.Excerpt = source.Substring(first,last-first);
                    Preview();
                };
                reset.Click += delegate { if (Active != null) { Active.Excerpt = null; Preview(); } };
            }

            private static int OriginalOffset(string source, int offset)
            {
                int i = 0;
                for (int pos = 0; pos < offset && i < source.Length; i++,pos++)
                    if (source[i] == '\r' || source[i] == '\n') {
                        pos++;
                        if (source[i] == '\r' && i+1 < source.Length && source[i+1] == '\n') i++;
                    }
                return i;
            }

            internal void Set(GroupHandoffPreview preview)
            {
                if (preview.WorkId != selected()) throw new InvalidDataException("群聊已切换，请重新选择。");
                drafts[preview.WorkId] = preview;
                Show();
            }

            internal void Clear(string work)
            {
                if (work != null) drafts.Remove(work);
                if (selected() == work) Show();
            }

            internal void Show()
            {
                var quote = Current;
                Root.Visibility = quote == null ? Visibility.Collapsed : Visibility.Visible;
                updating=true;
                try {
                    var sources = quote==null ? new GroupHandoffPreview[0] : quote.Sources;
                    participants.ItemsSource=sources.Select((s,i)=>(i+1)+" / "+sources.Length+"   "+s.SourceName).ToList();
                    participants.Visibility=sources.Length>1 ? Visibility.Visible : Visibility.Collapsed;
                    participants.SelectedIndex=sources.Length==0 ? -1 : 0;
                }
                finally { updating=false; }
                Preview();
            }

            private void Preview()
            {
                var quote = Active;
                text.Text = quote == null ? "" : (quote.Excerpt ?? quote.SourceText);
                text.Select(0,0);
                text.ScrollToHome();
                var current=Current;
                if (current!=null && current.OtherReplies.Length>0) {
                    var sources=current.Sources;
                    int total=sources.Sum(s=>(s.Excerpt ?? s.SourceText).Length);
                    content.Header=FollowText("互评 · 共享 "+sources.Length+" 份回复，共 "+total+" 字 · 不含原附件"+
                        (total>=GroupSendPolicy.BodyLimit?" · 请先摘录或移除":""),WorkspacePalette.AccentText);
                    participants.ToolTip=String.Join("\n",sources.Select(s=>s.SourceName+(s.Excerpt==null?" · 全文":" · 摘录")));
                }
                else {
                    content.Header = quote == null ? null : FollowText((quote.AdminReview ? "仅交给 Dot 核对 · " : "") + quote.SourceName + " · " +
                        (quote.Excerpt == null ? "引用全文" : "引用片段") + " " + text.Text.Length + " 字 · 不含附件", WorkspacePalette.AccentText);
                    participants.ToolTip=null;
                }
                reset.IsEnabled = quote != null && quote.Excerpt != null;
                excerpt.IsEnabled = false;
                content.IsExpanded = quote != null;
                changed();
            }
        }
    }
}
