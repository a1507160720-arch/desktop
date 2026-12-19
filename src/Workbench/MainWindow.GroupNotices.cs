using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private const string NoticeInk="#156B7B";
        // The owner and its normal replies stay outside Details, even when minimized.
        private sealed class MonitorFold : StackPanel
        {
            internal readonly StackPanel Details=new StackPanel();
            internal readonly Button Toggle;
            internal readonly GroupMonitorSection Section;
            private readonly TextBlock indicator,unread;
            private readonly string key,summary;
            private readonly Dictionary<string,bool> states;
            private int pending;
            internal int Pending { get { return pending; } }

            internal MonitorFold(MainWindow window,string work,GroupMonitorSection section)
            {
                Section=section;
                states=window._taskGroupMessageExpansion;
                key=work+"|monitor-section|"+section.Key;
                Margin=new Thickness(0,3,0,4);
                var header=new DockPanel();
                Toggle=window.TaskGroupButton("","#F2F8F9","#D7E7EA",NoticeInk);
                Toggle.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                Toggle.Cursor=Cursors.Hand;
                Toggle.Padding=new Thickness(8,2,8,2);
                AutomationProperties.SetAutomationId(Toggle,"group-monitor-toggle-"+section.AnchorId);
                var strip=new DockPanel();
                var icon=WorkspaceIcon("智能体",NoticeInk,14);
                icon.Margin=new Thickness(0,0,5,0);
                icon.VerticalAlignment=VerticalAlignment.Center;
                strip.Children.Add(icon);
                indicator=FollowCompact("",11.5,NoticeInk);
                indicator.Margin=new Thickness(10,0,0,0);
                indicator.VerticalAlignment=VerticalAlignment.Center;
                DockPanel.SetDock(indicator,Dock.Right);
                strip.Children.Add(indicator);
                unread=FollowCompact("",11.5,"#A12C24");
                unread.FontWeight=FontWeights.SemiBold;
                unread.Visibility=Visibility.Collapsed;
                unread.Margin=new Thickness(8,0,0,0);
                unread.VerticalAlignment=VerticalAlignment.Center;
                DockPanel.SetDock(unread,Dock.Right);
                strip.Children.Add(unread);
                summary="群监控  ·  "+section.Caption+"  ·  "+TaskGroupTime(section.CreatedAt);
                var label=FollowCompact(summary,12,NoticeInk);
                label.TextWrapping=TextWrapping.NoWrap;
                label.TextTrimming=TextTrimming.CharacterEllipsis;
                label.VerticalAlignment=VerticalAlignment.Center;
                strip.Children.Add(label);
                Toggle.Content=strip;
                header.Children.Add(Toggle);
                Children.Add(header);
                Children.Add(Details);
                bool expanded;
                states.TryGetValue(key,out expanded);
                ShowDetails(expanded);
                Toggle.Click+=delegate { SetExpanded(Details.Visibility!=Visibility.Visible); };
            }

            private void ShowDetails(bool expanded)
            {
                Details.Visibility=expanded ? Visibility.Visible : Visibility.Collapsed;
                indicator.Text=expanded ? "收起  ▴" : "展开  ▾";
                string name=summary+(pending==0 ? "" : "  ·  "+unread.Text)+(expanded ? "，收起" : "，展开");
                Toggle.ToolTip=name;
                AutomationProperties.SetName(Toggle,name);
                AutomationProperties.SetItemStatus(Toggle,expanded ? "已展开" : "已收起");
            }

            internal void SetExpanded(bool expanded)
            {
                states[key]=expanded;
                ShowDetails(expanded);
            }

            internal void AddUnread(int count)
            {
                pending+=count;
                unread.Text=TaskGroupUnreadPickerRow.Format(pending)+" 未读";
                unread.Visibility=Visibility.Visible;
                ShowDetails(Details.Visibility==Visibility.Visible);
            }

            internal StackPanel Place(StackPanel feed,GroupPost post,Grid card)
            {
                if(post.Id==Section.UserPostId){feed.Children.Add(card);return feed;}
                Details.Children.Add(card);
                return Details;
            }
        }

        private Dictionary<string,MonitorFold> BuildMonitorFolds(string work,GroupMonitorPage page)
        {
            var byId=new Dictionary<string,MonitorFold>(StringComparer.Ordinal);
            foreach(var section in page.Sections){
                var fold=new MonitorFold(this,work,section);
                if(section.UserPostId!=null)byId.Add(section.UserPostId,fold);
                foreach(var post in section.Posts)byId.Add(post.Id,fold);
            }
            return byId;
        }

        // File and workflow navigation can target replies inside a collapsed section.
        private static bool RevealMonitorParent(FrameworkElement anchor)
        {
            for(DependencyObject node=anchor;node!=null;node=LogicalTreeHelper.GetParent(node)){
                var fold=node as MonitorFold;
                if(fold!=null){fold.SetExpanded(true);return true;}
            }
            return false;
        }

        private Grid MonitorNoticeCard(GroupMonitorNotice notice,string stamp,string key,Action<string> locate,out StackPanel body,
            bool fullDetails=false)
        {
            body=new StackPanel();
            var heading=new DockPanel {Margin=new Thickness(0,0,0,5)};
            var icon=WorkspaceIcon("智能体",NoticeInk,18);
            icon.Margin=new Thickness(0,0,7,0);
            DockPanel.SetDock(icon,Dock.Left);heading.Children.Add(icon);
            var copy=BuildConversationCopyButton(notice.Display,"复制监控摘要",QueueConversationClipboardWrite,true);
            copy.Margin=new Thickness(6,0,0,0);
            DockPanel.SetDock(copy,Dock.Right);heading.Children.Add(copy);
            if(notice.Link!=null && locate!=null){
                var link=TaskGroupButton(notice.LinkText,"#FFFFFF","#B9D6DC",NoticeInk);
                link.Padding=new Thickness(8,2,8,2);link.MinHeight=25;link.FontSize=11.5;
                AutomationProperties.SetAutomationId(link,"monitor-locate");
                link.Click+=delegate{locate(notice.Link);};
                DockPanel.SetDock(link,Dock.Right);heading.Children.Add(link);
            }
            var title=FollowCompact("群监控  ·  "+notice.Heading+"  ·  "+stamp,13,NoticeInk);
            title.FontWeight=FontWeights.SemiBold;title.VerticalAlignment=VerticalAlignment.Center;
            title.TextWrapping=TextWrapping.Wrap;heading.Children.Add(title);body.Children.Add(heading);
            if(!String.IsNullOrEmpty(notice.Route)){
                var route=FollowText(notice.Route,"#435A6B");route.FontSize=12.5;
                route.Margin=new Thickness(0,0,0,7);body.Children.Add(route);
            }
            var detail=new DockPanel();
            var text=FollowText(fullDetails && !String.IsNullOrEmpty(notice.Details) ? notice.Details : notice.Summary,"#24384A");
            text.FontSize=13;text.LineHeight=21;text.TextWrapping=TextWrapping.Wrap;
            if(!fullDetails && !String.IsNullOrEmpty(notice.Details)){
                var toggle=TaskGroupButton("展开详情","#F4FAFB","#CAE2E6",NoticeInk);
                toggle.Margin=new Thickness(9,0,0,0);toggle.MinHeight=25;toggle.FontSize=11.5;
                toggle.Padding=new Thickness(7,1,7,1);
                toggle.VerticalAlignment=VerticalAlignment.Top;
                DockPanel.SetDock(toggle,Dock.Right);detail.Children.Add(toggle);
                bool expanded;
                _taskGroupMessageExpansion.TryGetValue(key,out expanded);
                Action update=()=>{
                    text.Text=expanded?notice.Details:notice.Summary;
                    toggle.Content=expanded?"收起详情":"展开详情";
                };
                toggle.Click+=delegate{expanded=!expanded;_taskGroupMessageExpansion[key]=expanded;update();};
                update();
            }
            detail.Children.Add(text);
            body.Children.Add(new Border{Background=CreateBrush("#FCFEFF"),BorderThickness=new Thickness(1),
                BorderBrush=CreateBrush("#D1E4E8"),CornerRadius=new CornerRadius(7),Child=detail,Padding=new Thickness(10,7,9,7)});
            var box=new Border{Background=CreateBrush("#EBF6F8"),CornerRadius=new CornerRadius(10),
                Padding=new Thickness(13,9,12,10),BorderThickness=new Thickness(4,1,1,1),BorderBrush=CreateBrush("#65A6B6"),Child=body};
            AutomationProperties.SetAutomationId(box,notice.IsReview?"group-monitor-notice":"group-monitor-assignment");
            AutomationProperties.SetName(box,"群监控 · "+notice.Heading);
            var frame=new Grid{Margin=new Thickness(0,9,0,4)};
            frame.Children.Add(box);
            return frame;
        }

        private static FrameworkElement MonitorReplyLink(bool review,bool hasReply,bool unread,string receiptTime=null)
        {
            string caption=review?(hasReply?"已收到监控回执":"监控状态"):(hasReply?"执行回复":"执行状态");
            if(!String.IsNullOrEmpty(receiptTime))caption+="  ·  "+receiptTime;
            var text=FollowCompact("群监控  ·  "+caption,11.5,NoticeInk);
            text.VerticalAlignment=VerticalAlignment.Center;text.FontWeight=FontWeights.SemiBold;
            var line=new WrapPanel{Margin=new Thickness(15,0,0,1)};
            var branch=new Border{Width=17,Height=12,BorderThickness=new Thickness(1,0,0,1),
                BorderBrush=CreateBrush("#77B5BD"),Margin=new Thickness(0,0,6,7)};
            line.Children.Add(branch);line.Children.Add(text);
            if(unread){
                var flag=FollowCompact("●  未读",11.5,"#995A04");
                flag.Margin=new Thickness(9,0,0,0);flag.VerticalAlignment=VerticalAlignment.Center;
                line.Children.Add(flag);
            }
            AutomationProperties.SetAutomationId(line,review?"monitor-review-state":"monitor-delivery-state");
            return line;
        }
    }
}
