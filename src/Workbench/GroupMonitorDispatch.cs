using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace DailyWorkDesk
{
    internal sealed partial class Coordination
    {
        internal CoordinationTicket RegisterMonitor(GroupPost post,GroupDelivery row,string title)
        {
            if(row.Member!="Codex" || row.Ticket!=GroupMonitorPolicy.Ticket(post,row))
                throw new InvalidDataException("群监控投递编号不一致。");
            return RegisterGroupTicket(post,row,title,GroupMonitorPolicy.Context(post,row));
        }

        internal CoordinationTicket RegisterFlow(GroupPost post,GroupDelivery row,string title)
        {
            if(row.Member!="Codex" || !GroupMonitorPolicy.PostKey.IsMatch(post.LoopRootPostId ?? "") ||
                row.Ticket!=FlowCodexRoute.Ticket(post,row))
                throw new InvalidDataException("协作流程的工单编号不一致。");
            return RegisterGroupTicket(post,row,title,FlowCodexRoute.Context(post,row));
        }

        private CoordinationTicket RegisterGroupTicket(GroupPost post,GroupDelivery row,string title,string context)
        {
            return WithTicketLock(row.Ticket,()=>{
                var route=row.BotId==null ? CodexRouteFor(post.WorkId) : RoleRoute(post.WorkId,row.Key,row.Target);
                if(route==null || "codex://threads/"+route.ThreadId!=row.Target)
                    throw new InvalidDataException("群成员的对话已变化。");
                if(row.BotId!=null)
                {
                    var bot=new WorkBots(work.DirectoryPath,null).Read(post.WorkId).Find(row.Key);
                    if(bot==null || !bot.Joined || bot.Name!=row.BotName || bot.Role!=row.BotRole || bot.Target!=row.Target)
                        throw new InvalidDataException("队友已离开或职责已变化。");
                }
                var prior=ReadTickets(null,null,row.Ticket).SingleOrDefault();
                if(prior!=null)
                {
                    if(!prior.IsAssistant || prior.OwnerWorkId!=post.WorkId || prior.ThreadId!=route.ThreadId ||
                        prior.Request.Body!=post.Body || prior.Request.SharedWorkContext!=context)
                        throw new InvalidDataException("原工单与本次分工不一致，未重发。");
                    return prior;
                }
                var request=dispatch.Publish("Codex",route.ThreadTitle+" · "+route.ThreadId,title,
                    post.Body,post.WorkId,null,sharedWorkContext:context,groupKey:row.Ticket);
                var ticket=new CoordinationTicket { Id=request.Id,OriginWorkId=post.WorkId,OwnerWorkId=post.WorkId,
                    ThreadId=route.ThreadId,ThreadTitle=route.ThreadTitle,Request=request,Events=new List<WorkEvent>() };
                Add(ticket,Pending,title+"，请在同一工单回填。",null);
                return Get(row.Ticket);
            });
        }
    }

    internal sealed partial class GroupMonitor
    {
        internal static bool LegacyDecision(WorkStore store,RequestItem item)
        {
            if(item==null || !GroupMonitorPolicy.WorkKey.IsMatch(item.WorkId ?? "") ||
                !(item.Body ?? "").StartsWith(GroupMonitorPolicy.Prefix,StringComparison.Ordinal)) return false;
            // Pasted prompts are user messages. Only an actual monitor root may be retired.
            return new WorkGroupLedger(store.DirectoryPath).Read(item.WorkId,null).Any(post=>
                post.Id==post.MonitorRoot && post.Body==item.Body && post.Deliveries.Length==1 &&
                WorkGroupLedger.MatchesTicket(post,post.Deliveries[0],item) &&
                GroupMonitorPolicy.Ticket(post,post.Deliveries[0])==item.Id);
        }

        internal static bool MayDeliver(WorkStore store,CoordinationTicket t)
        {
            string work=t.Request.WorkId;
            var context=t.Request.SharedWorkContext;
            if(GroupMonitorPolicy.IsDecision(t) || !GroupMonitorPolicy.IsRequest(work,t.Id,context)) return false;
            var saved=new WorkGroupLedger(store.DirectoryPath).ReadPost(work,context.Substring(context.Length-32));
            if(saved==null || saved.MonitorRoot==null || saved.Body!=t.Request.Body || saved.Deliveries.Length!=1) return false;
            var row=saved.Deliveries.Single();
            if(row.Member!="Codex" || row.Ticket!=t.Id || row.Target!="codex://threads/"+t.ThreadId ||
                GroupMonitorPolicy.Context(saved,row)!=context) return false;
            var inbox=new GroupMonitorInbox(store.DirectoryPath);
            var job=inbox.Job(work,saved.MonitorRoot);
            if(job==null || job.Advisory || saved.Id==job.Post || job.Tasks==null ||
                String.IsNullOrWhiteSpace(job.DecisionDigest) || job.WorkId!=work ||
                job.Evidence.Grant!=job.Grant || job.Evidence.Seal!=GroupMonitorEvidence.Seal(job.Evidence)) return false;
            // An already committed assignment has its own durable authorization. Replacing or
            // pausing the monitor cannot invalidate an executing member's original ticket.
            var leg=job.Tasks.SingleOrDefault(l=>l.Post==saved.Id);
            if(leg==null || !leg.Staged || leg.Ticket!=row.Ticket || leg.Member.Target!=row.Target || leg.Member.Key!=row.Key ||
                leg.Member.Name!=row.BotName || leg.Member.Role!=row.BotRole || leg.Member.Provider!=row.Member ||
                row.Ticket!=GroupMonitorPolicy.Ticket(saved,row) || saved.Body!=GroupMonitorDecision.TaskBody(job,leg) ||
                saved.Id!=GroupMonitorPolicy.Id(work,job.Post,leg.Member.Key) || job.Exclude.Contains(leg.Member.Key) ||
                !job.Candidates.Any(m=>m.Matches(leg.Member))) return false;
            if(row.BotId==null) return true;
            var bot=new WorkBots(store.DirectoryPath,null).Read(work).Find(row.Key);
            return bot!=null && bot.Joined && bot.Name==row.BotName && bot.Role==row.BotRole && bot.Target==row.Target;
        }

        private static GroupPost BuildPost(MonitorJob job,MonitorLeg leg)
        {
            if(leg==job.Review || leg.Member.Key==MonitorProfile.Key)
                throw new InvalidDataException("监控判断不能进入成员队列。");
            string body=GroupMonitorDecision.TaskBody(job,leg);
            if(String.IsNullOrWhiteSpace(body) || body.Length>GroupSendPolicy.BodyLimit)
                throw new InvalidDataException("本条分工超出投递长度，未截断发送。");
            var row=leg.Member.Route();
            var post=new GroupPost { Id=GroupMonitorPolicy.Id(job.WorkId,job.Post,leg.Member.Key),
                WorkId=job.WorkId,CreatedAt=WorkStore.Now.ToString("o"),Body=body,MonitorRoot=job.Post,
                MonitorLabel="群监控 · "+job.Host.Name+" → "+leg.Member.Name+"\n"+leg.Brief,
                AttachmentNames=new string[0],Deliveries=new[]{row} };
            row.Ticket=GroupMonitorPolicy.Ticket(post,row);
            return post;
        }

        private static string Summary(MonitorJob job)
        {
            return "群监控 · "+job.Host.Name+(job.TemporaryThreadId==null ? "" : "（临时只读）")+" · "+job.State+"\n"+job.SourceName+"  「"+
                GroupMonitorPolicy.Clip(job.UserText,130)+"」"+(String.IsNullOrEmpty(job.Reason) ? "" : "\n"+job.Reason)+
                (String.IsNullOrEmpty(job.Detail) ? "" : "\n"+job.Detail);
        }

        private void Label(MonitorJob job)
        {
            if(!job.Review.Staged) return;
            if(job.Host.Key==MonitorProfile.Key)
            {
                var notice=ledger.FindPost(job.WorkId,job.Post);
                if(notice==null)
                {
                    notice=new GroupPost { Id=job.Post,WorkId=job.WorkId,CreatedAt=job.CreatedAt,
                        Body="独立监控判断",MonitorLabel=Summary(job),MonitorRoot=job.Post,
                        AttachmentNames=new string[0],Deliveries=new GroupDelivery[0] };
                    if(ledger.TryCreate(notice)) return;
                    notice=ledger.ReadPost(job.WorkId,job.Post);
                }
                if(notice==null || notice.MonitorRoot!=job.Post || notice.Deliveries.Length!=0) return;
                string caption=Summary(job);
                if(notice.MonitorLabel!=caption) { notice.MonitorLabel=caption;ledger.Save(notice); }
                return;
            }
            var root=ledger.ReadPost(job.WorkId,job.Post);
            if(root==null || root.MonitorRoot!=job.Post || root.Body!=job.Prompt ||
                root.Deliveries.Length!=1 || root.Deliveries[0].Ticket!=job.Review.Ticket) return;
            string label=Summary(job);
            if(label!=root.MonitorLabel) { root.MonitorLabel=label;ledger.Save(root); }
        }

        private RequestItem ReceiptTicket(MonitorJob job,MonitorLeg leg,out GroupPost post)
        {
            post=ledger.ReadPost(job.WorkId,leg.Post);
            var row=post==null ? null : post.Deliveries.SingleOrDefault();
            var expected=BuildPost(job,leg);
            if(row==null || post.WorkId!=job.WorkId || post.MonitorRoot!=job.Post || post.Id!=expected.Id ||
                post.Body!=expected.Body || row.Key!=leg.Member.Key || row.Member!=leg.Member.Provider ||
                row.BotName!=leg.Member.Name || row.BotRole!=leg.Member.Role || row.Target!=leg.Member.Target ||
                row.Ticket!=leg.Ticket || row.Ticket!=expected.Deliveries[0].Ticket)
                throw new InvalidDataException("监控记录、群帖或投递身份不一致。");
            var ticket=WorkGroupLedger.ReadScopedTickets(job.WorkId,new[]{leg.Ticket},queue,coordination).SingleOrDefault();
            if(!WorkGroupLedger.MatchesTicket(post,row,ticket) || ticket.Body!=post.Body ||
                (row.Member=="Dot" && !DispatchQueue.IsTaskGroupDotRelay(ticket)) ||
                (row.Member=="Codex" && ticket.SharedWorkContext!=GroupMonitorPolicy.Context(post,row)))
                throw new InvalidDataException("尚未核实同一成员、同一群帖的投递，未重发。");
            return ticket;
        }

        private string Receipt(MonitorJob job,MonitorLeg leg)
        {
            GroupPost post;
            var ticket=ReceiptTicket(job,leg,out post);
            var row=post.Deliveries.Single();
            leg.State=ticket.State;
            if(ticket.State=="已取消") throw new InvalidDataException(leg.Member.Name+" 的工单已撤回，不再通知。");
            if(row.Member=="Codex")
            {
                var native=coordination.Get(leg.Ticket);
                if(!native.IsAssistant || native.OwnerWorkId!=job.WorkId || "codex://threads/"+native.ThreadId!=row.Target ||
                    native.Request.Body!=post.Body || native.Request.SharedWorkContext!=GroupMonitorPolicy.Context(post,row))
                    throw new InvalidDataException("Codex 回执的对话或职责不一致。");
                if(native.Latest.Status!=Coordination.Resolved) return null;
                return ReplyMarkdown.FullEventText(store.DirectoryPath,native.Latest);
            }
            if(row.Member=="Dot")
            {
                if(ticket.State!="完成") return null;
                if(DispatchQueue.IsSilentGroupReceipt(ticket)) { leg.State="仅已阅";return null; }
                var feedback=queue.ReadFeedback(job.WorkId).SingleOrDefault(e=>e.EventId=="result-"+ticket.Id &&
                    e.Next==ticket.Id && e.Source=="Dot 领取交付" && e.Project=="Dot" && e.Status=="反馈");
                return feedback==null ? null : ReplyMarkdown.FullEventText(store.DirectoryPath,feedback);
            }
            if(row.Member=="WorkBuddy" && !WorkBuddyHistory.IsVerifiedReplyTicket(ticket) &&
                !((ticket.State=="完成" || ticket.State=="已完成") && ticket.Delivered &&
                  !String.IsNullOrEmpty(ticket.WorkBuddyNativeQuestionId))) return null;
            var replies=chat.Timeline(job.WorkId,false).Where(m=>WorkGroupLedger.MayDisplayReply(post,row,ticket,m) &&
                (row.Member!="WorkBuddy" || m.Native)).ToArray();
            return replies.Length==0 ? null : String.Join("\n",replies.Select(r=>r.Text));
        }

        private string Register(GroupPost post,GroupDelivery row,string title)
        {
            var files=new RequestFileDraft[0];
            if(row.Member=="Codex")
            {
                var state=chat.GeminiFirstState(post.WorkId);
                if(state.Enabled && !state.Sidecar) throw new InvalidDataException("请先在协作面板核对 Gemini 方案。");
                return coordination.RegisterMonitor(post,row,title).Id;
            }
            if(row.Member=="Gemini") coordination.ReadGeminiWorkflow();
            if(row.BotId!=null) return chat.BotRoutes.Register(queue,post,row,title,files);
            if(row.Member=="Dot") return queue.PublishTaskGroupDot(post,row,title,files).Id;
            if(row.Member=="WorkBuddy")
                return queue.Publish("WorkBuddy",row.Target,title,post.Body,post.WorkId,files,groupKey:row.Ticket).Id;
            var plan=row.Member=="DeepSeek" ? SharedConversation.BodyOnlyWebPlan("DeepSeek",null)
                : chat.GeminiDirectPlan(post.WorkId,null,post.Body,"Gemini",true);
            if(plan==null) throw new InvalidDataException("找不到本群原对话。");
            return chat.Register(chat.Work(post.WorkId),plan,post.Body,title,files,row.Target,row.Ticket);
        }

        // Save the reservation before handing it to any queue. On an interruption
        // resolve the existing ticket only. Never submit an uncertain send again.
        private Action Stage(MonitorJob job,MonitorLeg leg)
        {
            if(leg.Staged) return null;
            var post=BuildPost(job,leg);
            var row=post.Deliveries.Single();
            if(row.Member=="Dot" && CodexDotWake.Enabled(store.DirectoryPath)) post.DotWakeMode=CodexDotWake.Mode;
            if(leg.Ticket!=null || !ledger.TryCreate(post))
            {
                leg.Post=post.Id;
                leg.Ticket=row.Ticket;
                GroupPost found;
                ReceiptTicket(job,leg,out found);
                leg.Staged=true;
                leg.State="已核对原工单";
                inbox.Save(job);
                return null;
            }
            leg.Ticket=row.Ticket;
            leg.Post=post.Id;
            leg.State="登记中";
            inbox.Save(job);
            try
            {
                string title="T3code · "+job.Host.Name+" 的分工";
                if(Register(post,row,title)!=leg.Ticket) throw new InvalidDataException("登记编号有误。");
                row.State=leg.State="已登记";
                ledger.Save(post);
                leg.Staged=true;
                inbox.Save(job);
                if(row.Member=="Dot" && post.DotWakeMode==CodexDotWake.Mode)
                {
                    CodexDotWake.EnsureFastIndex(store.DirectoryPath,post);
                    var relay=new CodexDesktopRelay(store);
                    var wake=relay.StageDotWake(post);
                    return ()=>relay.AdvanceProgramWake(wake.Ticket,guide:true);
                }
            }
            catch(Exception x)
            {
                row.State=leg.State=leg.Staged ? "已登记，待核对" : "登记未确认，未重试";
                row.Detail=leg.Detail=GroupMonitorPolicy.Clip(x.Message,150);
                ledger.Save(post);
                inbox.Save(job);
                throw new InvalidDataException(leg.Member.Name+" · "+leg.State+" · "+leg.Detail,x);
            }
            if(row.Member=="Codex") return ()=>coordination.Notify(row.Ticket);
            if(row.Member=="DeepSeek" || row.Member=="Gemini")
                return ()=>new WebRelay(store,queue,coordination,row.Member).Notify(row.Ticket);
            return null; // WorkBuddy is collected by its existing worker.
        }
    }
}
