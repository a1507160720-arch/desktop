using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal static partial class Regression
    {
        // Read-only projection. No grant, browser session, message or queue is created.
        internal static int InspectGroupMonitor(string data,string work)
        {
            var store=new WorkStore(data);
            var service=new GroupMonitor(store);
            var roster=service.Roster(work);
            var source=new SharedConversation(store,new Coordination(store),new DispatchQueue(store));
            var result=roster.Members.Select(m=>{
                var bound=GroupMonitor.CanWatch(m) && GroupMonitorPolicy.SourceBound(store,source,work,m);
                var page=bound && (m.Key==m.Provider || m.Provider!="Codex") ?
                    source.SourceForTarget(work,m.Provider,m.Target) : null;
                return new { m.Provider, Named=m.Key!=m.Provider, m.Eligible, Source=GroupMonitor.CanWatch(m),
                    Rows=page==null || page.Messages==null ? 0 : page.Messages.Count,
                    Bound=bound,Verified=page!=null && page.Thread==m.Target };
            }).ToArray();
            Console.WriteLine(new JavaScriptSerializer().Serialize(new { WorkId=work,roster.Problem,
                Configured=service.Settings(work)!=null, Members=result }));
            return 0;
        }
        private static void MonitorContract(bool ok,string code)
        {
            if(!ok) throw new InvalidDataException("group monitor contract: "+code);
        }
        private static void MonitorRejected(Action test,string code)
        {
            try { test(); }
            catch(InvalidDataException) { return; }
            throw new InvalidDataException("unexpected acceptance: "+code);
        }

        private static void MonitorSessionContracts(MonitorProfile p)
        {
            var json=new JavaScriptSerializer();
            Func<object,object> wire=x=>json.DeserializeObject(json.Serialize(x));
            string id=p.ThreadId,temp=Guid.NewGuid().ToString("D"),conflict="thread "+id+" already has an active writer";
            MonitorContract(MonitorSessionPolicy.WriterConflict("thread/resume",id,-32600,conflict) &&
                !MonitorSessionPolicy.WriterConflict("thread/start",id,-32600,conflict) &&
                !MonitorSessionPolicy.WriterConflict("thread/resume",temp,-32600,conflict) &&
                !MonitorSessionPolicy.WriterConflict("thread/resume",id,-32601,conflict) &&
                !MonitorSessionPolicy.WriterConflict("thread/resume",id,-32600,"invalid request"),"writer only");
            var g=new MonitorGrant {WorkId=p.WorkId,Host=p.Member(),Id="a",Enabled=true,Group=true,
                Watches=new MonitorWatch[0],Members=new MonitorMember[0],Instructions="",Keywords=""};
            var old=json.Deserialize<MonitorGrant>(json.Serialize(g));
            g.AllowTemporaryWhenBusy=true;
            MonitorContract(!old.AllowTemporaryWhenBusy && MonitorSessionPolicy.SameScope(old,g),"opt-in preserves scope");
            old.Group=false;
            MonitorContract(!MonitorSessionPolicy.SameScope(old,g),"changed scope");
            var j=new MonitorJob {WorkId=p.WorkId,Host=p.Member(),Grant=g.Id,ReviewId="decision",Prompt="验收",
                Review=new MonitorLeg {Member=p.Member()},Candidates=new MonitorMember[0]};
            MonitorRejected(()=>MonitorSessionPolicy.Reserve(p,g,j,temp),"no prior grant");
            j.AllowTemporaryWhenBusy=true;
            MonitorRejected(()=>MonitorSessionPolicy.Reserve(p,old,j,temp),"revoked");
            MonitorRejected(()=>MonitorSessionPolicy.Reserve(p,g,j,id),"same thread");
            MonitorSessionPolicy.Reserve(p,g,j,temp);
            MonitorRejected(()=>MonitorSessionPolicy.Reserve(p,g,j,null),"no replay");
            MonitorContract(!MonitorSessionPolicy.CanStartTemporary(json.Deserialize<MonitorJob>(json.Serialize(j))),"restart");
            var c=new CodexDirectDelivery.MonitorTemporaryTurn(temp);
            var input=new {type="userMessage",id="q",content=new[]{new {type="text",text=j.Prompt}}};
            var answer=new {type="agentMessage",id="a",phase="final_answer",
                text=json.Serialize(new {monitorDecisionId=j.ReviewId,action="skip",reason="验收",items=new object[0]})};
            Func<object,object> frame=item=>wire(new {threadId=temp,turnId="t",item});
            c.Observe("turn/completed",wire(new {threadId=id,turn=new {id="other",status="completed"}}));
            c.Observe("item/started",frame(input));
            c.Bind("t");
            c.Observe("item/completed",frame(input));
            c.Observe("item/completed",frame(new {type="agentMessage",phase="commentary",id="tmp",text="中间过程"}));
            c.Observe("item/completed",frame(answer));
            MonitorRejected(()=>c.Finish(),"no completion");
            c.Observe("turn/completed",wire(new {threadId=temp,turn=new {id="t",status="completed",items=new object[]{input,answer}}}));
            j.Review.Ticket="t";
            j.NativeAnswer=CodexDirectDelivery.FromMonitorTurn(p,j,c.Finish());
            MonitorContract(MonitorSessionPolicy.Matches(p,j) && GroupMonitorDecision.Parse(j,j.NativeAnswer.Text).Tasks.Length==0,"readback");
            j.NativeAnswer.ThreadId=id;
            MonitorContract(!MonitorSessionPolicy.Matches(p,j),"wrong thread");
            j.Prompt="变更";
            MonitorRejected(()=>CodexDirectDelivery.FromMonitorTurn(p,j,c.Finish()),"wrong prompt");
            MonitorRejected(()=>c.Bind("unrelated"),"wrong turn");
            MonitorRejected(()=>c.Observe("item/completed",frame(new {type="agentMessage",id="z",text="second"})),"ambiguous");
            MonitorRejected(()=>c.Observe("turn/completed",wire(new {threadId=temp,turn=new {id="t",status="failed"}})),"interrupted");
            Console.WriteLine("PASS: monitor busy writer, scoped permission, deduplication, restart and streamed receipts.");
        }

        internal static int RunMonitorContracts()
        {
            const string work="monitor-contract";
            var codex=new MonitorMember { Key="Codex",Name="主对话",Provider="Codex",Target="codex://threads/one" };
            var other=new MonitorMember { Key="bot-"+new string('a',32),Name="审校",Provider="Codex",Role="独立校对",Target="codex://threads/two" };
            var wb=new MonitorMember { Key="WorkBuddy",Name="整理",Provider="WorkBuddy",Target="wb:one" };
            var named=new MonitorMember { Key="bot-"+new string('d',32),Name="排版",Provider="WorkBuddy",Target="wb:two" };
            var dot=new MonitorMember { Key="Dot",Name="总编",Provider="Dot",Target="task-dot:"+work };
            var web=new MonitorMember { Key="Gemini",Name="模型",Provider="Gemini",Target="web:1" };
            var seek=new MonitorMember { Key="DeepSeek",Name="复核",Provider="DeepSeek",Target="web:2" };
            var roster=new MonitorRoster { WorkId=work,Members=new[]{codex,other,wb,named,dot,web,seek} };
            var now=WorkStore.Now;
            var watch=new MonitorWatch { Source=web, Cursor="q0" };
            var grant=new MonitorGrant { WorkId=work,Id=new string('b',32),Enabled=true,EnabledAt=now.AddMinutes(-2).ToString("o"),
                Host=codex,Group=true,Watches=new[]{watch},Members=new[]{dot,other,wb,seek},Instructions="",Keywords="",FollowupMinutes=5 };
            var profile=new MonitorProfile {WorkId=work,ThreadId=Guid.NewGuid().ToString("D"),
                Title="群监控 · 本群",VerifiedAt=now.ToString("o")};
            profile.Check(work);
            MonitorSessionContracts(profile);
            MonitorContract(GroupMonitorPolicy.SharingConflict(new IOException("share",unchecked((int)0x80070020))) &&
                GroupMonitorPolicy.SharingConflict(new IOException("lock",unchecked((int)0x80070021))) &&
                !GroupMonitorPolicy.SharingConflict(new IOException("access",unchecked((int)0x80070005))),"file retry boundary");
            MonitorContract(profile.Model=="gpt-6.3-astra" && profile.Effort=="high","profile defaults");
            MonitorRejected(()=>profile.Check("foreign"),"foreign profile");
            roster.Monitor=profile.Member();
            foreach(var member in roster.Members)
            {
                grant.Host=member;
                MonitorRejected(()=>GroupMonitorPolicy.Check(roster,grant),"member cannot judge "+member.Key);
            }
            grant.Host=roster.Monitor;
            grant.Members=new MonitorMember[0];
            GroupMonitorPolicy.Check(roster,grant);
            grant.Members=new[]{codex,other};
            GroupMonitorPolicy.Check(roster,grant);
            grant.Members=new[]{roster.Monitor};
            MonitorRejected(()=>GroupMonitorPolicy.Check(roster,grant),"self");
            grant.Members=new[]{dot,other,wb,seek};
            MonitorRejected(()=>GroupMonitorPolicy.Check(new MonitorRoster {WorkId="foreign",Members=roster.Members},grant),"foreign");
            MonitorContract(!roster.Valid(new MonitorMember { Key=other.Key,Name=other.Name,Provider="Codex",Role="更改",Target=other.Target }),"changed role");
            MonitorContract(!roster.Valid(new MonitorMember { Key=wb.Key,Name=wb.Name,Provider=wb.Provider,Target="wb:new" }),"changed target");
            foreach(string text in new[]{"请跟进审稿进展？","请查明原因","按这版改","就这么改","更新论文","请各成员并行审阅","请分别处理两项任务并通知审校","麻烦通知编辑和校对一起处理","发终稿"})
                MonitorContract(GroupMonitorPolicy.Consider(text,"发终稿"),text);
            foreach(string text in new[]{"早上好","如果需要更新论文","先别更新论文","请不要协作","你说“按这版改”","是否更新论文？",
                GroupMonitorPolicy.Delivery+"更新文档",GroupMonitorPolicy.Prefix+"协作","[DWD-CODEX-WAKE ref] 更新论文"})
                MonitorContract(!GroupMonitorPolicy.Consider(text,""),text);
            var e=new MonitorObservation { Provider=web.Provider, Target=web.Target, WorkId=work, Grant=grant.Id, Question="q1",
                UserText="按这版改", PriorText="这段文字有什么建议", Answer="a0", VersionText="建议使用简短标题",
                CheckedAt=now.ToString("o"),Ids=new[]{"q0","a0","q1"} };
            e.Seal=GroupMonitorEvidence.Seal(e);
            MonitorContract(GroupMonitorEvidence.CanReview(e,null) && GroupMonitorEvidence.AfterCursor(grant,watch,e,now),"anchored");
            grant.Enabled=false;
            MonitorContract(!GroupMonitorEvidence.AfterCursor(grant,watch,e,now),"paused");grant.Enabled=true;
            e.Grant="older";
            MonitorContract(!GroupMonitorEvidence.AfterCursor(grant,watch,e,now),"replaced");e.Grant=grant.Id;
            watch.Cursor=e.Question;
            MonitorContract(!GroupMonitorEvidence.AfterCursor(grant,watch,e,now),"already admitted");
            watch.Cursor="missing";
            MonitorContract(!GroupMonitorEvidence.AfterCursor(grant,watch,e,now),"no cursor");
            e.VersionText="内容变化";
            MonitorContract(!GroupMonitorEvidence.SameTurn(e,e),"version mismatch");
            e.VersionText=null;
            MonitorContract(!GroupMonitorEvidence.CanReview(e,""),"confirmation missing version");
            var job=new MonitorJob { WorkId=work, Post=GroupMonitorPolicy.Id(work,web.Target,"q1"),
                Host=roster.Monitor,Candidates=grant.Members,Exclude=new[]{"Gemini"},ReviewId=new string('c',32),
                SourceName="Gemini",UserText="更新论文，同时安排两人复核",VersionText=new string('文',6000) };
            var serializer=new JavaScriptSerializer();
            Func<string,string,string> answer=(first,second)=>serializer.Serialize(new { monitorDecisionId=job.ReviewId,
                action="notify", reason="两项不同职责", items=new[]{new {member=first,task="审校标题"},new {member=second,task="补充短文"} } });
            var valid=answer(other.Key,wb.Key);
            var result=GroupMonitorDecision.Parse(job,valid);
            MonitorContract(GroupMonitorDecision.TaskBody(job,result.Tasks[0]).Contains("先完成在途任务"),"preserve existing work");
            job.Host=codex;
            MonitorContract(GroupMonitorDecision.TaskBody(job,result.Tasks[0]).Contains("请只处理下面这份工作"),"read legacy assignment");
            job.Host=roster.Monitor;
            MonitorContract(result.Tasks.Length==2 && result.Tasks.All(t=>t.Member!=dot),"multi-actor without Dot");
            MonitorContract(GroupMonitorDecision.Parse(job,answer(dot.Key,seek.Key)).Tasks.Length==2,"web recipient");
            foreach(string key in new[]{other.Key,"Codex","Gemini","bogus"})
                MonitorRejected(()=>GroupMonitorDecision.Parse(job,answer(other.Key,key)),"duplicate or unavailable");
            MonitorRejected(()=>GroupMonitorDecision.Parse(job,valid.Replace(job.ReviewId,"stale")),"unmatched reply");
            MonitorRejected(()=>GroupMonitorDecision.Parse(job,valid.Replace("notify","skip")),"wrong action");
            MonitorContract(GroupMonitorDecision.Prompt(job,grant).Length<=GroupMonitorPolicy.DecisionLimit,"bounded context");
            var id=GroupMonitorPolicy.Id(work,web.Target,e.Question);
            MonitorContract(id==job.Post && id!=GroupMonitorPolicy.Id(work,seek.Target,e.Question) &&
                id!=GroupMonitorPolicy.Id("another",web.Target,e.Question),"idempotent scope");
            foreach(var person in new[]{codex,other})
            {
                var post=new GroupPost { WorkId=work,Id=id };
                var row=person.Route();
                string context=GroupMonitorPolicy.Context(post,row),ticket=GroupMonitorPolicy.Ticket(post,row);
                MonitorContract(GroupMonitorPolicy.IsRequest(work,ticket,context) &&
                    !GroupMonitorPolicy.IsRequest("other",ticket,context) &&
                    !GroupMonitorPolicy.IsRequest(work,ticket,context+"x"),"Codex thread isolation");
            }
            var blank=GroupMonitorEvidence.Capture("Codex",new ConversationSource { Thread=other.Target,State="已同步",
                Messages=new List<ConversationMessage>() });
            var firstTurn=GroupMonitorEvidence.Capture("Codex",new ConversationSource { Thread=other.Target,State="已同步",
                Messages=new List<ConversationMessage>{new ConversationMessage { Id="first",Text="请多人协作",Author="用户",
                    RecordedAt=now.AddSeconds(-3).ToString("o") }} });
            firstTurn.WorkId=work;firstTurn.Grant=grant.Id;
            MonitorContract(blank.Echo && GroupMonitorEvidence.AfterCursor(grant,new MonitorWatch {Source=other,Cursor=blank.Question},
                firstTurn,WorkStore.Now),"first request in a verified empty conversation");
            var turns=GroupMonitorEvidence.Capture("WorkBuddy",new ConversationSource { Thread=wb.Target, WorkBuddyDirectoryAligned=true,
                State="已同步",Messages=new List<ConversationMessage> {
                    new ConversationMessage { Id="orig",Author="用户",Text="昨天好" },
                    new ConversationMessage { Id="q1",Author="用户",Text="更新论文" },
                    new ConversationMessage { Id="r1",Author="WorkBuddy",QuestionId="q1",Text="建议把标题缩短" },
                    new ConversationMessage { Id="q2",Author="用户",Text="请整理模型列表" } } });
            var unseen=turns.Turns().Skip(1).ToArray();
            MonitorContract(unseen.Length==2 && unseen.All(t=>GroupMonitorEvidence.CanReview(t,null) &&
                !GroupMonitorEvidence.Superseded(t,unseen)),"two independent requests between reads");
            MonitorContract(!serializer.Serialize(turns).Contains("Earlier"),"native history is transient");
            foreach(var cancel in new[]{"先别改了","不用改了","别做了","取消更新论文","cancel","stop","Please hold off","不用更新了",
                "不要修改了","不用修改了","刚才那条任务先不用修改了","这次先不要调整了","等等，别再继续了","上一条先别动","请取消刚才的任务"})
            {
                unseen.Last().UserText=cancel;
                MonitorContract(GroupMonitorEvidence.Superseded(unseen[0],unseen) &&
                    !GroupMonitorPolicy.Consider(cancel, ""),"later cancellation "+cancel);
            }
            foreach(var scoped in new[]{"请两位审阅附件，无需再派单、互发、修改原稿。","请检查清单，不要修改原文。",
                "请复核新稿。根据本群上一轮两份意见已更新表格。只需返回文字，无需再派单、转发。",
                "请审阅附件。数据引自上一版报告。请核对数字，不要修改原稿。"})
                MonitorContract(GroupMonitorPolicy.Consider(scoped,"") && GroupMonitorPolicy.Qualified(scoped) &&
                    !GroupMonitorPolicy.ReplacesEarlier(scoped),"scoped request cannot cancel the previous job or issue assignments");
            foreach(var restricted in new[]{"请审稿，禁止外派","请整理材料，不得再派单","请复核，不外派","请检查，严禁转发"})
                MonitorContract(GroupMonitorPolicy.NoDelegation(restricted) && GroupMonitorPolicy.Qualified(restricted),
                    "explicitly restricted recipients");
            foreach(var withdrawn in new[]{"请检查刚才那一条，不要再转发。","请核对刚刚的任务，无需再派单。","请核对记录，取消刚才那一条","请审阅附件，上一条不要再转发","请整理通知，先不要改了",
                "请复核附件。根据上一轮意见测算。请核对刚才的任务，不要再转发。",
                "请审稿。参考上一轮的数据和之前的任务。无需再派单。",
                "请核对附件。根据上次的任务安排形成报告。不要再转发。",
                "请复核。根据上一版报告，不要再转发。"})
                MonitorContract(GroupMonitorPolicy.ReplacesEarlier(withdrawn) && !GroupMonitorPolicy.Consider(withdrawn,""),
                    "explicit withdrawal still blocks new assignments");
            foreach(var amend in new[]{"改为明天做","请改成中文","更正一下","刚才那条改由编辑处理"})
                MonitorContract(GroupMonitorPolicy.ReplacesEarlier(amend),"amendment "+amend);
            foreach(var separate in new[]{"请修改第二份文章标题，改成中文","这份也改成双栏","上面的建议很好","请把第三段改为英文"})
                MonitorContract(!GroupMonitorPolicy.ReplacesEarlier(separate),"separate order "+separate);
            foreach(var positive in new[]{"请修复无法撤回的问题","请检查取消任务的逻辑","请修改撤销按钮","请修复消息撤回失败","请分别处理两项任务"})
                MonitorContract(!GroupMonitorPolicy.ReplacesEarlier(positive) && GroupMonitorPolicy.Consider(positive, ""),"action not withdrawal "+positive);
            MonitorContract(GroupMonitorPolicy.Confirmed("按这版改，给我 Word 和网页。"),"confirmation with deliverables");
            MonitorContract(GroupMonitorPolicy.EchoBody("DeepSeek","更新论文\r\n第一节"," 更新论文\n第一节 "),"newline echo");
            string outbound;
            MonitorContract(WorkBuddyDelivery.TryAppendWorkflow("请交付","遵循原文",out outbound) &&
                GroupMonitorPolicy.EchoBody("WorkBuddy","请交付",outbound) && GroupMonitorPolicy.SystemText(outbound),"workflow echo");
            MonitorContract(GroupMonitorPolicy.Protocol(valid),"decision is not a summary task");
            result.Tasks[0].Staged=true;
            result.Tasks[1].Stopped=true;
            result.Tasks[1].Detail="请核对绑定";
            MonitorContract(GroupMonitor.Exceptions(result.Tasks).Contains("整理") && !GroupMonitor.Exceptions(result.Tasks).Contains("审校"),
                "partial registrations keep matching members");
            Console.WriteLine("PASS: group monitor eligibility, work/role/binding isolation, scoped decisions, multi-member routing, start/pause, echo rejection and idempotence.");
            return 0;
        }
    }
}
