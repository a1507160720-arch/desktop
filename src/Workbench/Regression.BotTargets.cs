using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        // Only local files, group snapshots, queue contracts and source projections.
        // No provider process, worker, browser, user profile or real recipient is invoked.
        private static void CheckConversationBots(string root)
        {
            string path = Path.Combine(root,"individual");
            var store = new WorkStore(path,demo:true);
            var work = Sample(0);
            var other = Sample(1);
            store.ImportEvent(work,null);
            store.ImportEvent(other,null);
            string id = work.WorkId;
            var providers = new[]{"Gemini","DeepSeek","WorkBuddy"};
            var prefix = new Dictionary<string,string> {
                {"Gemini","https://gemini.google.com/app/"}, {"DeepSeek","https://chat.deepseek.com/a/chat/s/"},
                {"WorkBuddy","workbuddy://chat/"}
            };
            var config = new CoordinationRoute { ThreadId=Guid.NewGuid().ToString("D"), ThreadTitle="助手",
                CodexExe=Path.Combine(path,"codex.exe"), WorkRoutes=new Dictionary<string,WorkAssistantRoute>() };
            config.WorkRoutes[id] = new WorkAssistantRoute { Gemini=prefix["Gemini"]+"a001", DeepSeek=prefix["DeepSeek"]+"a002",
                WorkBuddy=prefix["WorkBuddy"]+"a003" };
            config.WorkRoutes[other.WorkId] = new WorkAssistantRoute { Gemini=prefix["Gemini"]+"f001" };
            var serializer = new JavaScriptSerializer();
            string main = Path.Combine(path,"coordination-route.json");
            string original = serializer.Serialize(config);
            File.WriteAllText(main,original);
            var coord = new Coordination(store);
            var queue = new DispatchQueue(store);
            var chat = new SharedConversation(store,coord,queue);
            var ledger = new WorkGroupLedger(path);
            Func<string,string,string> resolve = (w,p) => p == "Dot" ? "task-dot:"+w :
                chat.Binding(w).Contacts.Where(c=>c.Agent==p && c.Dedicated).Select(c=>c.Target).SingleOrDefault();
            var bots = new WorkBots(path,resolve,coord.CheckRoleThread,chat.BotRoutes);
            var editor = new WorkBotWorkspace(bots,resolve,coord.AvailableRoleThreads,coord);
            var legacy = new WorkBotRoster { WorkId=id,Revision=Guid.NewGuid().ToString("N"),
                Bots=providers.Select(p => new WorkBot { Member=p, Name="旧名"+p, Joined=true,
                    BindingKey=WorkBotRoster.Fingerprint(id,p,resolve(id,p)) }).ToArray() };
            string folder = Path.Combine(path,"task-bots-v1");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder,"bots-"+id+".json"),serializer.Serialize(legacy));
            var snapshot = editor.Open(id,"原任务");
            Assert(snapshot.Manage.Count(c=>c.Primary && !c.CanConfigure && c.Caption=="原任务-"+c.Agent.Provider)==3,
                "legacy primary labels must follow work title");
            BotReject(()=>editor.Save(snapshot,snapshot.Manage.First(c=>c.Primary),new BotSetup{Name="改主对话"}));
            BotReject(()=>bots.SaveConversation(snapshot.Roster,null,"Gemini","重绑",true,prefix["Gemini"]+"f001"));
            BotReject(()=>bots.SaveConversation(snapshot.Roster,null,"Dot","重复",true,"task-dot:"+id));
            BotReject(()=>bots.SaveConversation(snapshot.Roster,null,"Codex","重复",true,Guid.NewGuid().ToString("D")));
            BotReject(()=>bots.SaveConversation(snapshot.Roster,null,"DeepSeek","异址",true,prefix["Gemini"]+"abc"));
            BotReject(()=>bots.SaveConversation(snapshot.Roster,null,"Gemini","假地址",true,"https://gemini.google.com.invalid/app/aaa"));
            foreach(var p in providers)
            {
                string provider=p;
                BotReject(()=>bots.SaveConversation(bots.Read(id),null,p,"重复",true,resolve(id,p)));
                BotReject(()=>bots.SaveConversation(bots.Read(id),null,p,"非法",true,prefix[p]+"b001?q=1"));
                for(int n=0;n<2;n++)
                {
                    snapshot=editor.Open(id,"原任务");
                    var choice=snapshot.Create.Single(c=>c.Agent.Provider==provider);
                    Assert(choice.CanConfigure && !choice.Occupied && choice.Existing==null && choice.DefaultConversation==BotConversation.Link,
                        "same provider remains selectable");
                    var input=new BotSetup {Name=n==0?"旧名"+p:p+"甲", Join=true, Conversation=BotConversation.Link,
                        Link=(p=="WorkBuddy"?"":prefix[p])+"b00"+n+(p=="WorkBuddy"?"":"/")};
                    var added=editor.Save(snapshot,choice,input);
                    Assert(added.Id!=null && added.Target==prefix[p]+"b00"+n && added.Member==p && added.Joined &&
                        !bots.Read(id).Roles.Any(),"new physical binding");
                    BotReject(()=>editor.Save(snapshot,choice,input));
                    BotReject(()=>coord.SaveBoundConversation(other.WorkId,p,added.Target));
                    BotReject(()=>bots.SaveConversation(bots.Read(other.WorkId),null,p,"跨任务",true,added.Target));
                    BotReject(()=>bots.SaveConversation(bots.Read(id),null,p,"换名重复",true,prefix[p]+"B00"+n));
                    BotReject(()=>bots.SaveRole(bots.Read(id),added.Key,"改种类",true,Guid.NewGuid().ToString("D"),"职责"));
                }
            }
            var roster=new WorkBots(path,null).Read(id);
            var members=TaskGroupMember.ListFor(id,"新任务",roster,p=>resolve(id,p));
            Assert(members.Count==10 && members.Count(m=>m.Provider=="Dot")==1,"singleton Dot and three of each provider");
            foreach(var p in providers)
            {
                Assert(members.Count(m=>m.Provider==p)==3 && members.Single(m=>m.Key==p).Name=="新任务-"+p &&
                    TaskGroupMember.Match(members,p).Count()==3,"mentions and renamed task");
            }
            var keys=members.Where(m=>m.Provider!="Dot").Select(m=>m.Key).ToArray();
            var post=WorkGroupLedger.Create(id,"成员核验",keys.Concat(keys),p=>resolve(id,p),roster);
            TaskGroupMember.CheckTargets(members,post);
            bots.VerifyAndLabel(roster,post);
            foreach(var row in post.Deliveries)
            {
                row.Ticket=WorkGroupLedger.QueueKey(post,row);
                row.State="登记中";
                Assert(row.BotId!=null || row.BotName==null,"legacy name must not be restamped");
            }
            Assert(post.Deliveries.Select(d=>d.Ticket).Distinct().Count()==9,"one ticket per conversation");
            ledger.Save(post);
            var files=new RequestFileDraft[0];
            var extras=post.Deliveries.Where(d=>d.BotId!=null).ToList();
            foreach(var row in extras)
            {
                var key=chat.BotRoutes.Register(queue,post,row,"本地契约",files);
                Assert(key==row.Ticket && chat.BotRoutes.Register(queue,post,row,"本地契约",files)==key,"idempotent registration");
                var ticket=queue.Read().Single(r=>r.Id==key);
                Assert(coord.BoundSourceOwner(row.Member,row.Target,id)==id,"source navigation lost binding");
                BotReject(()=>coord.BoundSourceOwner(row.Member,row.Target,other.WorkId));
                Assert(chat.CurrentRequestTarget(ticket,true) && WorkGroupLedger.MatchesTicket(post,row,ticket),"verified delivery");
                ticket.Target=resolve(id,row.Member);
                Assert(!chat.CurrentRequestTarget(ticket,true),"secondary ticket crossed into primary");
                ticket.Target=extras.Single(d=>d.Member==row.Member && d.Key!=row.Key).Target;
                Assert(!chat.CurrentRequestTarget(ticket,true),"ticket crossed between siblings");
                if (row.Member!="WorkBuddy")
                {
                    var relay=new WebRelay(store,queue,coord,row.Member);
                    Assert(relay.Notify(key).State=="处理中","direct queue status");
                    if (row.Member=="Gemini")
                    {
                        Assert(relay.DirectReceiptTarget(id,key)==row.Target,"wrong Gemini receipt lease");
                        BotReject(()=>relay.DirectReceiptTarget(other.WorkId,key));
                        Assert(chat.BeginGeminiPreparation(id,row.Target,"direct",key),"Gemini independent preparation");
                        Assert(relay.ReadGeminiQueue(id,row.Target).NextSendId==key,"Gemini queue isolation");
                    }
                    else
                    {
                        var worker=new ConversationWorker(new WorkStore(path));
                        string auth=serializer.Serialize(worker.AuthorizeDeepSeekSession(id,row.Target,key,"observe"));
                        Assert(auth.Contains("DailyWorkDesk-DeepSeek-"+row.Key) && auth.Contains(row.Target),"DeepSeek session scope");
                        BotReject(()=>worker.AuthorizeDeepSeekSession(id,resolve(id,row.Member),key,"observe"));
                    }
                }
            }
            Assert(queue.Read().Count()==6 && !new WebRelay(store,queue,coord).ReadGeminiQueue(id).Messages.Any(x=>extras.Any(e=>e.Ticket==x.Id)),
                "primary queue must not list secondary rows");
            foreach(var row in extras)
            {
                string provider=row.Member;
                if(provider=="Gemini") Assert(chat.ActiveGeminiPreparation(id,row.Target).Id==row.Ticket,"preparations collided");
                string native=provider=="WorkBuddy"?Guid.NewGuid().ToString("D"):"用户:12345678";
                string response=provider=="WorkBuddy"?Guid.NewGuid().ToString("D"):provider+":r_01010101";
                var source=new ConversationSource { Thread=row.Target,State="已同步",WorkBuddyDirectoryAligned=true,
                    Messages=new List<ConversationMessage> {
                        new ConversationMessage {Id="旧提问",Author="用户",Text="仅限原对话",RecordedAt=WorkStore.Now.ToString("o")},
                        new ConversationMessage {Id=native,Author="用户",Text=post.Body,RecordedAt=WorkStore.Now.ToString("o")},
                        new ConversationMessage {Id=response,QuestionId=native,Author=provider,Text=row.BotName,RecordedAt=WorkStore.Now.ToString("o")}
                    }};
                chat.Ingest(id,provider,source,verifiedGeminiPage:provider=="Gemini",verifiedWorkBuddyLog:provider=="WorkBuddy",
                    verifiedDeepSeekPage:provider=="DeepSeek");
                Assert(chat.Source(id,provider)==null,"primary history overwritten");
                if (provider=="WorkBuddy")
                {
                    string claim=WorkBuddyDelivery.NewRequestId();
                    queue.AdvanceWorkBuddy(queue.Read().Single(r=>r.Id==row.Ticket),"处理中","WorkBuddy 领取编号 "+claim+WorkBuddyOptions.Read(path).Stamp);
                    var current=queue.Read().Single(r=>r.Id==row.Ticket);
                    int writable=0;
                    Func<RequestItem,bool> inspect=live=>{ writable++; return true; };
                    Assert(queue.TryWriteClaimedWorkBuddy(current,claim,inspect) && writable==1,"WorkBuddy claim rejected");
                    Assert(!queue.TryWriteClaimedWorkBuddy(current,WorkBuddyDelivery.NewRequestId(),inspect) && writable==1,"wrong claim authorized");
                    var prior=bots.Read(id).Find(row.Key);
                    bots.SaveConversation(bots.Read(id),row.Key,provider,prior.Name,true,prefix[provider]+"fe004");
                    Assert(!queue.TryWriteClaimedWorkBuddy(current,claim,inspect) && writable==1,"WorkBuddy would send after rebind");
                    bots.SaveConversation(bots.Read(id),row.Key,provider,prior.Name,true,row.Target);
                    queue.AdvanceWorkBuddy(queue.Read().Single(r=>r.Id==row.Ticket),"待验收","WorkBuddy 原对话已接收 "+native+"，回复已核对");
                }
                if (provider=="Gemini") queue.Update(row.Ticket,"已转交",WebRelay.DirectReceipt+native);
                if (provider=="DeepSeek")
                {
                    string receipt="DeepSeek 原页已收到 "+native;
                    queue.Update(row.Ticket,"已转交",receipt);
                    var deep=new WebRelay(store,queue,coord,provider);
                    BotReject(()=>deep.FinishVerifiedDeepSeek(row.Ticket,row.BotName,resolve(id,provider),receipt));
                    deep.FinishVerifiedDeepSeek(row.Ticket,row.BotName,row.Target,receipt);
                }
            }
            chat=new SharedConversation(store,new Coordination(store),new DispatchQueue(store));
            var timeline=chat.Timeline(id,false);
            Assert(!timeline.Any(m=>m.Text=="仅限原对话"),"private history leaked");
            foreach(var row in extras)
            {
                Assert(chat.SourceForTarget(id,row.Member,row.Target).Messages.Last().Text==row.BotName,"history crossed targets");
                var reply=timeline.Single(m=>m.Text==row.BotName);
                Assert(WorkGroupLedger.Belongs(row,reply) && extras.Count(d=>WorkGroupLedger.Belongs(d,reply))==1,"reply crossed bot tickets");
                if (row.Member=="WorkBuddy")
                    Assert(ledger.PreviewWorkBuddyHandoff(id,post.Id,reply.Id,w=>timeline,t=>queue.Read().Single(r=>r.Id==t)).SourceTicket==row.Ticket,
                        "ambiguous WorkBuddy quote");
            }
            roster=bots.Read(id);
            foreach (var entry in roster.Conversations)
            {
                string p=entry.Member;
                var ticket=queue.Read().Single(r=>r.Target==entry.Target);
                var renamed=bots.SaveConversation(bots.Read(id),entry.Key,p,entry.Name+"乙",true,entry.Target);
                Assert(renamed.Key==entry.Key && chat.CurrentRequestTarget(ticket,true),"rename changed identity");
                bots.SaveConversation(bots.Read(id),entry.Key,p,entry.Name,true,prefix[p]+"deaf5678");
                Assert(!chat.CurrentRequestTarget(ticket,true),"rebound bot inherited the former ticket");
                BotReject(()=>coord.BoundSourceOwner(p,entry.Target,id));
                bots.SaveConversation(bots.Read(id),entry.Key,p,entry.Name,false,entry.Target);
                Assert(!chat.CurrentRequestTarget(ticket,true),"left bot still active");
                BotReject(()=>bots.SaveConversation(bots.Read(id),null,p,"冲突",true,entry.Target));
                bots.Remove(bots.Read(id),entry.Key);
                bots.SaveConversation(bots.Read(id),null,p,entry.Name,true,entry.Target);
                Assert(!chat.CurrentRequestTarget(ticket,true),"recreated bot inherited old queue");
            }
            BotReject(()=>bots.VerifyAndLabel(roster,post));
            Assert(File.ReadAllText(main)==original && ledger.ReadPost(id,post.Id).Deliveries.Length==9,"primary routes or original post changed");
            Console.WriteLine("PASS independent Gemini, DeepSeek and WorkBuddy bindings, aliases, Dot, mentions, duplicates, multi-target queues, local sources and receipts");
        }
    }
}
