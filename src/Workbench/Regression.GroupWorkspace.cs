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
        // Diagnostic build only. Project the same on-disk records as the UI. Never register a
        // ticket, start a delivery worker, mark as read, or emit file names or message content.
        internal static int InspectGroupWorkspace(string data,string work)
        {
            if (!Directory.Exists(data)) return 1;
            var store = new WorkStore(data);
            var queue = new DispatchQueue(store);
            var coordination = new Coordination(store);
            var reader = new SharedConversation(store,coordination,queue);
            var ledger = new WorkGroupLedger(data);
            var posts = ledger.Read(work,null);
            var receipts = WorkGroupLedger.ReadScopedTickets(work,posts.SelectMany(p=>p.Deliveries).Select(d=>d.Ticket),queue,coordination);
            var timeline = reader.Timeline(work,false);
            var rows = TaskGroupFiles(work,data,posts,receipts,timeline);
            var visible = new TaskGroupFileIndex(data).Visible(work,rows);
            var files = new GroupFileQuery().Results(visible,DateTime.Today);
            var monitorFeed=new GroupMonitorFeed();
            var page=monitorFeed.Window(work,posts,null);
            var recent=page.Posts;
            var notices=page.Notices;
            var grouped=page.Sections.SelectMany(s=>s.Posts).ToList();
            if(!grouped.OrderBy(p=>p.Id).SequenceEqual(recent.Where(p=>p.MonitorRoot!=null).OrderBy(p=>p.Id)))return 1;
            foreach(var section in page.Sections){
                if(section.UserPostId!=null && recent.Count(p=>p.Id==section.UserPostId && p.MonitorRoot==null &&
                    p.LoopRootPostId==null && !String.IsNullOrWhiteSpace(p.UserSentAt))!=1)return 1;
                if(section.Posts.Any(p=>notices[p.Id].SourceUserPostId!=section.UserPostId ||
                    page.AnchorFor(p.Id)!=section.AnchorId))return 1;
            }
            int associated=notices.Values.Count(n=>n.LinkText=="定位原帖" && n.Link!=null);
            int monitorHistory=WorkGroupLedger.Members.Sum(m=>GroupMonitorFeed.History(work,m,posts,receipts).Count);
            var library=new TaskKnowledge(data);
            var documents=library.Library(work,true);
            int versions=0;
            foreach(var entry in documents){
                if(entry.Issue!=null)return 1;
                var all=library.KnowledgeVersions(work,entry.File);
                foreach(var version in all){library.VerifyVersion(work,version);versions++;}
            }
            int solo=0;
            var old = files.Where(f=>!recent.Any(p=>p.Id==f.File.PostId)).ToList();
            foreach(var postId in old.Select(f=>f.File.PostId).Distinct()){
                var pinned=monitorFeed.Window(work,posts,postId);
                if(!pinned.Posts.Any(p=>p.Id==postId) || !pinned.Posts.Any(p=>p.Id==pinned.AnchorFor(postId)))return 1;
            }
            int silent = 0, quoted = 0, failed = 0, recallable = 0, parallel = 0, reviews = 0;
            var tickets = receipts.ToLookup(r=>r.Id,StringComparer.Ordinal);
            var turns = timeline.ToLookup(r=>r.QuestionId,StringComparer.Ordinal);
            foreach (var post in posts.Where(TaskGroupAudience.IsParallel)) {
                parallel++;
                var round=GroupReplyExchange.ReadRound(post,tickets,turns);
                if (round.Ids.Length<2) continue;
                var preview=GroupReplyExchange.Combine(round.Ids.Select(id=>GroupReplyExchange.Preview(post,id,timeline,
                    t=>tickets[t].SingleOrDefault())).ToArray());
                if (preview.Sources.Length!=round.Ids.Length) return 1;
                reviews++;
            }
            var types = new Dictionary<string,int>();
            var available=queue.RecallableGroupTickets(posts,receipts);
            var boundary=queue.InspectGroupRecallBoundary(posts);
            foreach (var post in posts)
            foreach (var route in post.Deliveries) {
                var request = receipts.SingleOrDefault(r=>r.Id==route.Ticket);
                if (!WorkGroupLedger.MatchesTicket(post,route,request)) continue;
                if (available.Contains(request.Id)) {
                    if (request.Delivered || request.Destination=="Codex" ||
                        timeline.Any(r=>WorkGroupLedger.MayDisplayReply(post,route,request,r))) return 1;
                    recallable++;
                }
                if (DispatchQueue.IsSilentGroupReceipt(request)) silent++;
                foreach (var r in timeline.Where(m=>WorkGroupLedger.MayDisplayReply(post,route,request,m))) {
                    string status = route.Member + "/" + request.State + (r.Native ? "/native" : "/ticket") +
                        (GroupReplyExchange.CanQuote(post,route,request,r) ? "/ready" : "/hold");
                    if (!types.ContainsKey(status)) types[status]=0;
                    types[status]++;
                    if (!GroupReplyExchange.CanQuote(post,route,request,r)) continue;
                    try {
                        var preview = GroupReplyExchange.Preview(post,r.Id,timeline,t=>request);
                        if (preview.SourceKey!=route.Key || preview.SourceTicket!=request.Id) return 1;
                        if(TaskGroupAudience.CanSend(preview,false))solo++;
                        quoted++;
                    }
                    catch(InvalidDataException) { failed++; }
                }
            }
            Console.WriteLine(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new {
                VisibleMonitorPosts=grouped.Count,MonitorFolds=page.Sections.Count,
                LinkedFolds=page.Sections.Count(s=>s.UserPostId!=null),
                MonitorCards=notices.Count,MonitorLinks=associated,MonitorHistory=monitorHistory,FilesInLibrary=documents.Length,
                FileVersions=versions,SoloQuoteAllowed=solo,Posts=posts.Count,Tickets=receipts.Count,Files=files.Count,OldFiles=old.Count,Local=files.Count(h=>h.File.Path!=null),
                OlderThanSix=files.Skip(6).Count(),Silent=silent,Parallel=parallel,ReviewReady=reviews,Recallable=recallable,Boundary=boundary,Quotes=quoted,Ambiguous=failed,Replies=types
            }));
            return failed==0 && solo==quoted && files.Count==visible.Count && notices.Count==posts.Count(p=>p.MonitorRoot!=null) ? 0 : 1;
        }

        private void CheckGroupWorkspace(FrameworkElement surface,string path)
        {
            if (GroupBotControls<CheckBox>(surface).Any(c=>AutomationProperties.GetAutomationId(c)=="group-recipient-Dot") ||
                GroupBotControls<Button>(surface).Any(c=>AutomationProperties.GetAutomationId(c)=="group-mention-Dot") ||
                GroupBotControls<TextBlock>(surface).Count(t=>AutomationProperties.GetAutomationId(t)=="group-administrator")!=1)
                throw new Exception("Administrator should appear once, without a recipient checkbox.");
            var pending = new GroupPost { Deliveries = new[] {
                new GroupDelivery { Member="Dot", Ticket="allocated", State="登记未确认，未重试" },
                new GroupDelivery { Member="Codex", State="登记中" } } };
            if (TaskGroupAudience.HasRegistration(pending)) throw new Exception("Unconfirmed tickets would clear the draft.");
            pending.Deliveries[0].State="已登记，待核对";
            if (!TaskGroupAudience.HasRegistration(pending)) throw new Exception("Registration with notification pending lost.");
            var posts=Enumerable.Range(0,185).Select(i=>new GroupPost{Id=i.ToString()}).ToList();
            posts[6].LoopRootPostId="2";
            if (!GroupFeedWindow.Select(posts,"6").Take(2).Select(p=>p.Id).SequenceEqual(new[]{"2","6"}) ||
                GroupFeedWindow.Select(posts,null).Count!=GroupFeedWindow.Recent)
                throw new Exception("Older file sources or associated review roots missing.");
            string group="group-a";
            var files=new GroupFileBrowser(this,()=>group,()=>"任务协作");
            var index=new TaskGroupFileIndex(path);
            var today=DateTime.Today;
            var items=Enumerable.Range(0,172).Select(i=>new TaskGroupFile {
                PostId=i.ToString(), Name=i==0?"进度核对与讨论纪要（终稿）.docx":i==1?"布局说明.html":"项目附件-"+i+".png",
                Member=i%2==0?"Dot":"检查术语",Provider=i%2==0?"Dot":"Gemini", At=today.AddHours(-i).ToString("o"),
                Subject="请核对第 "+i+" 轮的交付情况",Occurrence="file-"+i,Path=i<2?null:Path.Combine(path,"board.png")
            }).ToList();
            items[2].Name="同名.png"; items[3].Name=items[2].Name;
            items[3].Subject="第 3 轮独立备注";
            items[4].Name=items[2].Name;items[4].Path=Path.Combine(path,"small.png");
            var visible=index.Visible(group,items);
            if (visible.Count!=171) throw new Exception("File content deduplication lost a separate version.");
            var lookup=new GroupFileQuery{ Text="同名 .PNG 独立备注" };
            lookup.Filters.Add(GroupFileFacet.Sender,"检查术语");
            lookup.Filters.Add(GroupFileFacet.Type,"图片");
            var match=lookup.Results(visible,today).Single();
            if (match.File!=items[3] || match.Record!=items[2]) throw new Exception("Older occurrence not found under its sender.");
            lookup.Filters[GroupFileFacet.Sender]="Dot";
            if (lookup.Results(visible,today).Count!=0) throw new Exception("Filter mixed fields from separate messages.");
            lookup.Reset();
            lookup.Sort=GroupFileSort.Oldest;
            if (lookup.Results(visible,today).First().File!=items.Last()) throw new Exception("Oldest file first.");
            lookup.Reset();
            lookup.Filters[GroupFileFacet.Date]="今天";
            if (lookup.Results(visible,today).Single().File!=items.First()) throw new Exception("Local date filter.");
            files.Update(group,visible);
            if(!files.KnowledgeSources(group).Contains(items[3]) || files.KnowledgeSources("other").Length!=0 ||
                files.KnowledgeSources(group).Any(x=>x.Path==null))throw new Exception("Wrong group or missing older knowledge source.");
            var page=new Grid{Background=Brushes.White};
            page.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            page.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(272) });
            var feed=new StackPanel { Margin=new Thickness(10,4,10,4) };
            page.Children.Add(feed);
            Grid.SetColumn(files.Container,1);
            page.Children.Add(files.Container);
            StackPanel self,other;
            var first=TaskGroupMessage("你","你  ·  检查术语 / 资料分析  ·  14:01",true,out self);
            var second=TaskGroupMessage("Gemini","检查术语  ·  已完成  ·  14:03",false,out other);
            var inquiry="请分别检查这份纪要，标出仍需确认的地方。";
            var answer="已完成第一轮核对。\n请对照原帖检查附件。";
            AddTaskGroupMessageActions(self,FollowText(inquiry,WorkspacePalette.Ink),inquiry,inquiry,null,true,true);
            AddTaskGroupMessageActions(other,FollowText(answer,WorkspacePalette.Ink),answer,answer,null,false,true);
            AddTaskGroupMessageAttachments(other,new[]{items[2]});
            feed.Children.Add(first);feed.Children.Add(second);
            StackPanel wide;
            var third=TaskGroupMessage("WorkBuddy","资料分析  ·  待验收  ·  14:04",false,out wide);
            var body=String.Concat(Enumerable.Repeat("确认引用指向这次讨论的附件，长文本会在气泡内自然换行。",4));
            Action render;
            var rich=TaskGroupModelReplyBody(new ConversationMessage { Author="WorkBuddy", Text=body },body,out render);
            AddTaskGroupMessageActions(wide,rich,body,body,null,false,true,renderBody:render);
            feed.Children.Add(third);
            var panel=new GroupQuotePanel(this,()=>group,delegate{});
            var source=new GroupHandoffPreview { WorkId=group,SourceName="资料分析",SourceText="第一段\n第二段\n第三段" };
            panel.Set(source);feed.Children.Add(panel.Root);
            RenderBotPanel(page,925,680,Path.Combine(path,"chat-files.png"));
            var quote=GroupBotControls<TextBox>(panel.Root).Single();
            quote.Select(quote.Text.IndexOf("第二段",StringComparison.Ordinal),3);
            GroupBotControls<Button>(panel.Root).Single(b=>(string)b.Content=="仅引用选中文字").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (source.Excerpt!="第二段") throw new Exception("Selecting a multi-line excerpt changed the text.");
            source.SourceMember="Codex"; source.SourceKey="bot-one"; source.PostId="origin"; source.SourceTicket="first"; source.SourceReplyId="one";
            var peer=new GroupHandoffPreview { WorkId=group,PostId="origin",SourceName="独立复核",SourceMember="Codex",SourceKey="bot-two",
                SourceText="最后一段",SourceTicket="second",SourceReplyId="two" };
            panel.Set(GroupReplyExchange.Combine(new[]{source,peer}));
            RenderBotPanel(page,925,680,Path.Combine(path,"review.png"));
            var selector=GroupBotControls<ComboBox>(panel.Root).Single();
            selector.SelectedIndex=1;
            var selected=panel.Current.Sources;
            var text=GroupReplyExchange.FormatRound("请比较",selected,selected);
            if (quote.Text!=peer.SourceText || text.Contains("第一段") || !text.Contains("第二段") ||
                !text.Contains("最后一段") || panel.Current.Sources.Length!=2 || TaskGroupAudience.CanSend(panel.Current,false))
                throw new Exception("Mixed review excerpts, bindings or recipients.");
            Action<Action> reject = check=>{ try {check();} catch(InvalidDataException) {return;} throw new Exception("Accepted invalid review."); };
            reject(()=>GroupReplyExchange.CheckRound(new[] {peer,peer}));
            reject(()=>GroupReplyExchange.FormatRound("比较",selected,new[] {peer,source}));
            int budget=4000-(int)GroupReplyExchange.DraftLength("",panel.Current,false);
            string exact=new string('x',budget);
            if (GroupReplyExchange.FormatRound(exact,selected,selected).Length!=4000 ||
                GroupReplyExchange.DraftLength(exact, panel.Current,false)!=4000) throw new Exception("Quote budget is not exact.");
            reject(()=>GroupReplyExchange.FormatRound(exact+"x",selected,selected));
            reject(()=>GroupSendPolicy.Validate(new string('x',4001)));
            peer.PostId="moved";
            reject(()=>GroupReplyExchange.CheckRound(selected));
            peer.PostId=source.PostId;
            GroupBotControls<Button>(panel.Root).Single(b=>(string)b.Content=="移除这份").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (panel.Current!=source || panel.Current.Sources.Length!=1 || quote.Text!="第二段") throw new Exception("Removal changed a retained excerpt.");
            if (GroupBotControls<Button>(files.Container).Count(b=>AutomationProperties.GetName(b).StartsWith("定位文件消息 "))<2)
                throw new Exception("File results did not render.");
            files.Search.Text="附件-171 检查术语";
            files.Update(group,visible);
            if (files.Results.Items.Count!=1 || ((GroupFileHit)files.Results.Items[0]).File!=items.Last()) throw new Exception("Full history search and refresh.");
            page.ColumnDefinitions[1].Width=new GridLength(196);
            RenderBotPanel(page,526,680,Path.Combine(path,"chat-small.png"));
            foreach(var row in new[]{first,second,third}) {
                var card=(Border)row.Children[0];
                var x=card.TranslatePoint(new Point(),row).X;
                if (card.ActualWidth>row.ActualWidth*.865 || (row==first?Math.Abs(x)>1:Math.Abs(row.ActualWidth-x-card.ActualWidth)>1))
                    throw new Exception("Message gutter/alignment lost.");
            }
            TaskGroupFile located=null;
            files.Locate=f=>located=f;
            GroupBotControls<Button>(files.Container).Single(b=>AutomationProperties.GetName(b)=="定位文件消息 "+items.Last().Name)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (located!=items.Last()) throw new Exception("File navigation used wrong source.");
            group="group-b";
            files.Update(group,new List<TaskGroupFile>());
            panel.Show();
            if (files.Results.Items.Count!=0 || files.Search.Text!="" || panel.Current!=null || panel.Root.Visibility!=Visibility.Collapsed)
                throw new Exception("Group switch leaked files or citation.");
            var otherQuote=new GroupHandoffPreview { WorkId=group,SourceName="另一成员",SourceText="保留原草稿" };
            panel.Set(otherQuote);
            panel.Clear(source.WorkId);
            if (panel.Current != otherQuote || panel.Root.Visibility != Visibility.Visible)
                throw new Exception("The previous submission deleted this group's quotation.");
            group=source.WorkId;panel.Show();
            if (panel.Current!=null) throw new Exception("Submitted quotation was retained.");
            Console.WriteLine("PASS group workspace: admin, sides, excerpt, file identity, multi-term search, old sources, group switch.");
        }
    }
}
