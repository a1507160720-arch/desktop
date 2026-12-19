using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private Grid GroupReplyFrame(string member,string name,string status,string clock,bool monitored,out StackPanel content)
        {
            var heading=new DockPanel();
            var avatar=TaskGroupAvatar(member,26);
            avatar.Margin=new Thickness(9,0,0,0);
            DockPanel.SetDock(avatar,Dock.Right);heading.Children.Add(avatar);
            var line=new TextBlock {Foreground=CreateBrush("#27364E"),FontSize=12.8,TextWrapping=TextWrapping.Wrap,
                TextAlignment=TextAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
            line.Inlines.Add(new System.Windows.Documents.Run(name){FontWeight=FontWeights.SemiBold});
            if(member==TaskGroupAudience.Admin && status!=null)
                line.Inlines.Add(new System.Windows.Documents.Run("（管理员）"){Foreground=CreateBrush("#17725D")});
            if(!String.IsNullOrEmpty(status))
                line.Inlines.Add(new System.Windows.Documents.Run("  ·  "+status){Foreground=CreateBrush(TaskGroupAccent(member))});
            if(!String.IsNullOrEmpty(clock))
                line.Inlines.Add(new System.Windows.Documents.Run("  ·  "+clock){Foreground=CreateBrush("#657389")});
            heading.Children.Add(line);
            content=new StackPanel();
            content.Children.Add(heading);
            var bubble=new Border { HorizontalAlignment=HorizontalAlignment.Right,CornerRadius=new CornerRadius(13,5,13,13),
                Background=CreateBrush(monitored?"#FAFDFE":"#F5F8FC"),BorderBrush=CreateBrush(monitored?"#BADAE1":"#D8E2EF"),
                BorderThickness=new Thickness(1),Padding=new Thickness(14,10,14,10),Child=content };
            AutomationProperties.SetAutomationId(bubble,monitored?"group-monitor-reply":"group-message-reply");
            var row=new Grid { Margin=new Thickness(0,4,0,7) };
            row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(14,GridUnitType.Star),MinWidth=24});
            row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(86,GridUnitType.Star)});
            Grid.SetColumn(bubble,1);row.Children.Add(bubble);
            return row;
        }

        // A delivery can contain progress updates and a final answer. The toolbar is shared,
        // but all attachments, unread markers and handoffs keep their exact native reply ID.
        private void GroupReplySections(StackPanel content,IList<ConversationMessage> replies,string cardKey,
            Func<ConversationMessage,bool> unread,Action<ConversationMessage,StackPanel> addFiles,
            Func<ConversationMessage,Button> analysis,Func<ConversationMessage,Button> review)
        {
            var textParts=new List<FrameworkElement>();
            var displayParts=new List<string>();
            var originals=new List<string>();
            var anchors=new List<StackPanel>();
            var renders=new List<Action>();
            foreach(var reply in replies){
                var part=new StackPanel();
                if(anchors.Count!=0)
                    part.Children.Add(new Border{Height=1,Background=CreateBrush("#D6E1ED"),Margin=new Thickness(0,9,0,3)});
                anchors.Add(part);
                var display=ConversationDisplay.ReplyBodyForDisplay(reply);
                if(!String.IsNullOrWhiteSpace(display)){
                    Action render;
                    var body=TaskGroupModelReplyBody(reply,display,out render);
                    body.Margin=new Thickness(0,8,0,1);
                    part.Children.Add(body);
                    textParts.Add(body);renders.Add(render);
                    displayParts.Add(display);
                    var original=ConversationDisplay.OriginalMessageText(reply);
                    originals.Add(String.IsNullOrWhiteSpace(original)?display:original);
                }
                addFiles(reply,part);
                var footer=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,7,0,0)};
                var cite=analysis(reply);
                if(cite!=null)footer.Children.Add(cite);
                var round=review(reply);
                if(round!=null){round.Margin=new Thickness(7,0,0,0);footer.Children.Add(round);}
                if(unread(reply)){
                    var flag=FollowCompact("●  未读",11.5,"#996008");
                    flag.VerticalAlignment=VerticalAlignment.Center;
                    flag.Margin=new Thickness(10,0,0,0);
                    AutomationProperties.SetAutomationId(flag,"group-reply-unread");
                    footer.Children.Add(flag);
                }
                if(footer.Children.Count>0)part.Children.Add(footer);
            }
            if(textParts.Count!=0)
                AddTaskGroupMessageActions(content,textParts[0],String.Join("\n\n",displayParts),String.Join("\n\n",originals),
                    cardKey,false,true,renderBody:()=>{foreach(var render in renders)render();},embedded:textParts,
                    summaryLine:displayParts.Count>1?displayParts.Count+" 段回复  ·  "+displayParts.Last().Trim():null);
            foreach(var part in anchors)content.Children.Add(part);
        }

        private Button GroupAnalysisButton(string name,Action stage)
        {
            var cite=TaskGroupButton("请成员分析","#FFFFFF","#BEC9EC","#433EAD");
            cite.Padding=new Thickness(10,4,10,4);
            cite.MinHeight=30;
            cite.FontSize=12.5;
            cite.Cursor=System.Windows.Input.Cursors.Hand;
            cite.ToolTip="引用到草稿，可仅发给 Dot 管理员，也可选择其他成员。确认发送前不会投递。";
            AutomationProperties.SetName(cite,"请成员分析 "+name+" 的回复");
            cite.Click+=delegate{stage();};
            return cite;
        }
    }
}
