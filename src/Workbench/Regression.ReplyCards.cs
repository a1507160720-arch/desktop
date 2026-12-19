using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        private static int RunReplyCards()
        {
            var data=Path.Combine(Root,"reply-"+Guid.NewGuid().ToString("N"),"data");
            var store=new WorkStore(data);store.ImportEvent(Sample(0),null);
            var work=store.Read(WorkStore.Now.Date).Work.First().WorkId;
            var ledger=new WorkGroupLedger(data);
            var roster=new[]{new TaskGroupMember{Key="Dot",Provider="Dot",Name="管理员",Available=true},
                new TaskGroupMember{Key="Gemini",Provider="Gemini",Name="资料分析",Available=true}};
            Func<string,string> target=k=>k=="Dot"?"task-dot:"+work:"test-"+k;
            foreach(var source in new[]{"Dot","Gemini"}){
                var origin=WorkGroupLedger.Create(work,"请复核",new[]{source},target);
                var row=origin.Deliveries.Single();row.Ticket="work-"+Guid.NewGuid().ToString("N");row.State="已登记";
                ledger.Save(origin);
                var request=new RequestItem{WorkId=work,Id=row.Ticket,Destination=source,Target=row.Target,State="完成"};
                var id="result-"+row.Ticket;
                var reply=new ConversationMessage{Id=id,QuestionId=row.Ticket+":request",Author=source,Source=row.Target,Text="已完成复核。",
                    Result=new WorkEvent{WorkId=work,EventId=id,Project=source,Next=row.Ticket,Source="Dot 领取交付"}};
                var quote=GroupReplyExchange.Preview(origin,id,new[]{reply},t=>request);
                var keys=TaskGroupAudience.ForDraft(roster,new string[0],quote);
                var post=ledger.CreateHandoff(work,"请给出优化建议",keys,target,quote,w=>new[]{reply},t=>request);
                Assert(post.Deliveries.Length==1 && post.Deliveries[0].Member=="Dot" && post.Deliveries[0].Target==target("Dot") &&
                    post.SourcePostId==origin.Id && post.SourceTicket==row.Ticket && post.SourceReplyId==id &&
                    post.Body.Contains(reply.Text) && post.Body.StartsWith("请给出优化建议"),"standalone handoff keeps exactly one administrator and the source receipt");
                Assert(TaskGroupAudience.ForDraft(roster,new[]{"Gemini"},quote).SequenceEqual(new[]{"Gemini","Dot"}),"optional teammate");
                quote.AdminReview=true;
                RejectLibrary(()=>TaskGroupAudience.ForDraft(roster,new[]{"Gemini"},quote),"admin review");
                quote.AdminReview=false;
                roster[0].Available=false;
                RejectLibrary(()=>TaskGroupAudience.ForDraft(roster,new string[0],quote),"admin unavailable");
                roster[0].Available=true;
                reply.Text="已变化";
                RejectLibrary(()=>ledger.CreateHandoff(work,"请分析",keys,target,quote,w=>new[]{reply},t=>request),"stale source");
            }
            var pair=new GroupHandoffPreview{OtherReplies=new[]{new GroupHandoffPreview()}};
            RejectLibrary(()=>TaskGroupAudience.ForDraft(roster,new string[0],pair),"multi-review without peer");
            Console.WriteLine("PASS Dot-only and optional teammate handoffs, exact receipt, stale source, unavailable admin and review guard");
            using(var services=new AppServices(store,startPolling:false)){
                if(Application.Current==null)new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
                var window=new MainWindow(services);
                var before=services.Dispatch.Read().Count;
                window.CheckReplyCards(work,Root,Assert);
                window.CheckMonitorCards(work,Root,Assert);
                Assert(services.Dispatch.Read().Count==before,"checking a draft cannot send");
                window.Close();
            }
            Console.WriteLine("PASS single toolbar, collapsed and expanded replies, reply-specific quotation, real composer state and no dispatch");
            return 0;
        }
    }

    public partial class MainWindow
    {
        internal void CheckReplyCards(string work,string output,Action<bool,string> expect)
        {
            var page=new StackPanel {Margin=new Thickness(20,12,20,14),Background=Brushes.White};
            var root=new Border {Background=Brushes.White,Child=page};
            var audience=new GroupRecipientsBar(this);
            var choices=new List<CheckBox>();
            foreach(var member in new[]{"Codex","WorkBuddy","Gemini"}){
                var option=GroupMemberOption(new TaskGroupMember{Key=member,Name=member,Provider=member,Available=true});
                choices.Add(option);audience.Choices.Children.Add(option);
            }
            GroupQuotePanel quote=null;
            var composer=GroupDraftComposer(audience,choices,()=>quote==null?null:quote.Current,()=>true);
            var draft=BuildComposer(composer);
            quote=new GroupQuotePanel(this,()=>work,()=>SyncComposerSend(composer));
            var replies=new[]{
                new ConversationMessage{Id="part1",Author="Dot",Text="收到。我先核对文件版本和附件来源，确认后再更新。"},
                new ConversationMessage{Id="part2",Author="Dot",Text="版本核对完成。已将修订稿和配套图表放回原帖，保留上一版供比对。可以继续检查图表标题和正文中的引用位置。"}};
            StackPanel content;
            var card=GroupReplyFrame("Dot","协作示例-Dot","完成","22:21",false,out content);
            GroupReplySections(content,replies,"example|reply",r=>r.Id=="part2",(r,p)=>{},
                r=>r.Id=="part2"?GroupAnalysisButton("协作示例-Dot",()=>quote.Set(new GroupHandoffPreview{WorkId=work,
                    SourceName="协作示例-Dot",SourceMember="Dot",SourceKey="Dot",SourceReplyId=r.Id,SourceText=r.Text})):null,r=>null);
            page.Children.Add(card);
            page.Children.Add(new Border{Height=13});
            page.Children.Add(quote.Root);page.Children.Add(draft);
            var buttons=GroupBotControls<Button>(card).ToArray();
            expect(buttons.Count(b=>AutomationProperties.GetName(b)=="复制全部回复")==1,"one copy action");
            var fold=buttons.Single(b=>AutomationProperties.GetName(b)=="折叠消息");
            fold.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            expect(GroupBotControls<RichTextBox>(card).Count(x=>x.Visibility==Visibility.Collapsed)==2,"fold body only");
            fold.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            buttons.Single(b=>AutomationProperties.GetName(b).StartsWith("请成员分析")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            expect(quote.Current.SourceReplyId=="part2" && quote.Current.SourceText==replies.Last().Text && !composer.Send.IsEnabled,"reference final part and require instructions");
            composer.Body.Text="请核对这版图表标题与正文引用。";SyncComposerSend(composer);
            expect(composer.Send.IsEnabled && (string)composer.Send.Content=="仅发 Dot" && choices.All(c=>c.IsChecked!=true),"send to admin without mentions");
            CaptureContract(root,Path.Combine(output,"reply-preview.png"),874,507);
            CaptureContract(root,Path.Combine(output,"reply-compact.png"),520,570);
            choices[0].IsChecked=true;SyncComposerSend(composer);
            expect(composer.Send.IsEnabled && (string)composer.Send.Content=="发送给 1 位","explicit peer");
        }

        internal void CheckMonitorCards(string work,string output,Action<bool,string> expect)
        {
            var human=new GroupPost{WorkId=work,Id=Guid.NewGuid().ToString("N"),UserSentAt=WorkStore.Now.ToString("o"),
                Body="请按群监控里提到的分工更新图表，然后把文档和链接发给我。"};
            var key=GroupMonitorPolicy.Id(work,"group:"+work,human.Id);
            var root=new GroupPost{WorkId=work,Id=key,MonitorRoot=key,Body="INTERNAL_PROMPT",
                MonitorLabel="群监控 · 任务协调-Codex · 已收到回复\nT3code 群聊  「"+human.Body+"」\n任务需要核对图表并交回文档。\n资料整理已回复，请查看原帖。"};
            var step=new GroupPost{WorkId=work,Id=Guid.NewGuid().ToString("N"),MonitorRoot=key,Body="INTERNAL_TASK",
                MonitorLabel="群监控 · 任务协调-Codex → 资料整理-WorkBuddy\n核对两组数据来源，更新图表和正文对应位置。请把新版文档与网页链接交回本帖。"};
            var posts=new[]{human,root,step};
            var feed=new GroupMonitorFeed();
            var map=feed.Project(work,posts,posts);
            expect(!map.ContainsKey(human.Id) && map.Count==2 && map[root.Id].IsReview && !map[step.Id].IsReview,"classify by source, not text");
            expect(map.Values.All(n=>n.Link==human.Id) && !feed.Project("other",posts,posts).Any(),"only point to matching task");
            expect(feed.Project(work,new[]{root,step},new[]{step})[step.Id].Link==key,"external conversation points to monitor notice");
            var display=feed.Window(work,posts.ToList(),null);
            var section=display.Sections.Single();
            expect(section.UserPostId==human.Id && section.Posts.SequenceEqual(new[]{root,step}) &&
                display.AnchorFor(step.Id)==human.Id,"one section for a user, notification and assignment");
            var standAlone=feed.Window(work,new List<GroupPost>{root,step},null);
            expect(standAlone.Sections.Single().UserPostId==null && standAlone.AnchorFor(step.Id)==key,
                "an external root is not a group user");
            var checkId=GroupMonitorPolicy.Id(work,"followup:"+work,human.Id);
            var follow=new GroupPost{WorkId=work,Id=checkId,MonitorRoot=checkId,SourcePostId=human.Id,
                MonitorLabel="群监控 · 原帖跟进 · 需核对\n仍在等待成员"};
            var late=new List<GroupPost>{human,root,step};
            for(int i=0;i<GroupFeedWindow.Recent;i++)late.Add(new GroupPost{Id=Guid.NewGuid().ToString("N"),WorkId=work});
            late.Add(follow);
            var window=feed.Window(work,late,null);
            expect(window.Sections.Single().Posts.SequenceEqual(new[]{root,step,follow}) && window.Posts.Contains(human) &&
                window.AnchorFor(follow.Id)==human.Id && window.Notices[follow.Id].Heading=="原帖跟进","late follow-up brings back just its source and siblings");
            late.Remove(follow);
            expect(feed.Window(work,late,null).Sections.Count==0 &&
                feed.Window(work,late,step.Id).AnchorFor(step.Id)==human.Id,"pin a historical assignment");
            expect(feed.Window(work,new List<GroupPost>{human,human,root},null).Sections.Single().UserPostId==null &&
                feed.Window(work,new List<GroupPost>{follow},null).Sections.Single().UserPostId==null,
                "ambiguous or missing sources stay separate");
            var missing=GroupMonitorNotice.From(new GroupPost{Id=key,MonitorRoot=key,Body="INTERNAL_PROMPT"},null,false);
            expect(missing.Link==null && !missing.Display.Contains("INTERNAL"),"no private prompt fallback");
            var page=new StackPanel{Margin=new Thickness(16,5,16,15)};
            var split=new StackPanel();split.Children.Add(page);
            var outer=new Border{Child=split,Background=Brushes.White};
            StackPanel self;
            var views=BuildMonitorFolds(work,display);
            var fold=views[human.Id];split.Children.Add(fold);
            var owner=TaskGroupMessage("你","你  ·  协作示例-Gemini  ·  23:45",true,out self);
            expect(fold.Place(page,human,owner)==page && views[step.Id]==fold && views[key]==fold,
                "ordinary replies remain outside monitor details");
            AddTaskGroupMessageActions(self,FollowText(human.Body,"#20242C"),human.Body,human.Body,null,true,true);
            string seen=null;
            StackPanel note;
            var first=MonitorNoticeCard(map[key],"23:48","review",id=>seen=id,out note);
            var contents=fold.Place(page,root,first);
            contents.Children.Add(MonitorReplyLink(true,true,false,"23:49"));
            fold.Place(page,step,MonitorNoticeCard(map[step.Id],"23:49","task",id=>seen=id,out note));
            contents.Children.Add(MonitorReplyLink(false,true,false));
            StackPanel answer;
            contents.Children.Add(GroupReplyFrame("WorkBuddy","资料整理-WorkBuddy","待验收","23:51",true,out answer));
            fold.AddUnread(1);
            expect(fold.Details.Visibility==Visibility.Collapsed && page.Children.Count==1 &&
                page.Children[0]==owner && fold.Parent==split && fold.Pending==1 &&
                AutomationProperties.GetName(fold.Toggle).Contains("1 未读"),"monitor stays outside the feed with its own unread count");
            fold.Toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            expect(fold.Details.Visibility==Visibility.Visible && BuildMonitorFolds(work,display)[key].Details.Visibility==Visibility.Visible &&
                BuildMonitorFolds("other",display)[key].Details.Visibility==Visibility.Collapsed,"remember disclosure per work and source");
            fold.Toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            RevealMonitorParent(answer);
            expect(fold.Details.Visibility==Visibility.Visible,"navigation reveals a collapsed reply");
            var reply=new ConversationMessage{Id="message",Author="WorkBuddy",
                Text="已核对两组数据并更新图表、图注和正文。新版文件和网页链接都在原帖，上一版仍可从版本历史打开。"};
            GroupReplySections(answer,new[]{reply},"monitor|reply",r=>true,(r,a)=>{},r=>GroupAnalysisButton("资料整理",()=>seen=r.Id),r=>null);
            var ids=GroupBotControls<Border>(outer).Select(b=>AutomationProperties.GetAutomationId(b)).ToList();
            expect(ids.Count(id=>id=="group-message-self")==1 && ids.Contains("group-monitor-notice") &&
                ids.Contains("group-monitor-assignment") && ids.Contains("group-monitor-reply"),"visual authorship");
            expect(!GroupBotControls<TextBlock>(outer).Any(b=>b.Text.Contains("INTERNAL")),"internal prompt never shown");
            var toggle=GroupBotControls<Button>(first).Single(b=>Equals(b.Content,"展开详情"));
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            expect(GroupBotControls<TextBlock>(first).Any(t=>t.Text.Contains("任务需要核对图表")),"detail matches notice");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            GroupBotControls<Button>(first).Single(b=>AutomationProperties.GetAutomationId(b)=="monitor-locate").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            expect(seen==human.Id,"verified source navigation");
            var route=new GroupDelivery{Member="WorkBuddy",Target="test-workbuddy"};
            step.Deliveries=new[]{route};route.Ticket=GroupMonitorPolicy.Ticket(step,route);
            var receipt=new RequestItem{Id=route.Ticket,WorkId=work,Destination=route.Member,Target=route.Target};
            step.AttachmentNames=new[]{"交办附件.pdf"};
            var sourceFile=TaskGroupFiles(work,_services.DataDirectory,new[]{step},new[]{receipt},new ConversationMessage[0]).Single();
            expect(sourceFile.Member=="群监控" && sourceFile.Subject==map[step.Id].Display && !sourceFile.Subject.Contains("INTERNAL"),
                "group file search and preview use public monitor label");
            var memberView=GroupMonitorFeed.History(work,route.Member,new[]{step},new[]{receipt});
            var input=new ConversationMessage{Id=route.Ticket+":request",Author="用户",Text="INTERNAL_TASK",Recipient=route.Member};
            reply.QuestionId=input.Id;
            var automated=GroupMonitorFeed.Find(memberView,input);
            expect(automated!=null && GroupMonitorFeed.Find(memberView,reply)==automated &&
                GroupMonitorFeed.Find(memberView,new ConversationMessage{Id="ordinary",Text=step.MonitorLabel,Author="用户"})==null,"history matches ticket, never words");
            var reminder=BuildTaskGroupHistoryMessage(input,f=>false,work,automated);
            var answerCard=BuildTaskGroupHistoryMessage(reply,f=>false,work,automated);
            expect(GroupBotControls<Border>(reminder).Any(b=>AutomationProperties.GetAutomationId(b)=="group-monitor-assignment") &&
                GroupBotControls<Border>(answerCard).Any(b=>AutomationProperties.GetAutomationId(b)=="group-monitor-reply"),"member history uses monitoring provenance");
            var reviewCard=BuildTaskGroupHistoryMessage(new ConversationMessage{Id="review",Author="Codex",Text="INTERNAL_PROTOCOL"},
                f=>false,work,map[key]);
            var summaryBox=GroupBotControls<TextBox>(reviewCard).Single(t=>AutomationProperties.GetName(t)=="监控回执摘要");
            expect(summaryBox.Text==map[key].Display && !summaryBox.ContextMenu.Items.OfType<MenuItem>().Any(i=>Equals(i.Header,"复制 Markdown 原文")),
                "review text and copy use the same public summary");
            CaptureContract(outer,Path.Combine(output,"monitor-preview.png"),855,530);
            CaptureContract(outer,Path.Combine(output,"monitor-compact.png"),486,694);
            Console.WriteLine("PASS monitor source projection, original link, folded details, no prompt leak and independent reply styling");
        }
    }
}
