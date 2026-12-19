using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace DailyWorkDesk
{
    // Keys are scoped to the work. Missing, renamed roles or changed targets fail closed.
    internal interface IFlowParticipants
    {
        Dictionary<string,string> Choices(string work);
        string Target(string work,string key);
        GroupPost Draft(UiReviewLoopOrder order);
        string Register(GroupPost post,GroupDelivery row,string title,RequestFileDraft[] files);
        void Wake(GroupDelivery row,RequestItem ticket);
        bool Returned(RequestItem ticket);
        bool Matches(GroupPost post,GroupDelivery row,RequestItem ticket,ConversationMessage reply);
    }

    internal sealed class GroupFlowParticipants : IFlowParticipants
    {
        private readonly Coordination coordination;
        private readonly SharedConversation chat;
        private readonly DispatchQueue queue;
        private readonly WorkBots bots;

        internal GroupFlowParticipants(WorkStore store,Coordination coordination,SharedConversation chat,DispatchQueue queue)
        {
            this.coordination=coordination;
            this.chat=chat;
            this.queue=queue;
            bots=new WorkBots(store.DirectoryPath,Primary,coordination.CheckRoleThread,chat.BotRoutes);
        }

        internal static bool ValidKey(string key)
        {
            return WorkGroupLedger.Members.Contains(key) || GroupMonitorPolicy.IsBot(key);
        }

        private string Primary(string work,string member)
        {
            if(member==DispatchQueue.DotDestination) return "task-dot:"+work;
            var contact=chat.Binding(work).Contacts.SingleOrDefault(c=>c.Agent==member);
            return contact!=null && contact.Dedicated && chat.CanCollect(work,contact) ? contact.Target : null;
        }

        public Dictionary<string,string> Choices(string work)
        {
            var roster=bots.Read(work);
            return TaskGroupMember.ListFor(work,chat.Work(work).Title,roster,p=>Primary(work,p))
                .Where(m=>m.Available).ToDictionary(m=>m.Key,m=>m.Name,StringComparer.Ordinal);
        }

        private GroupPost Resolve(string work,string key,string body)
        {
            if(!ValidKey(key)) throw new InvalidDataException("无效的群成员编号。");
            var roster=bots.Read(work);
            var post=WorkGroupLedger.Create(work,body,new[]{key},p=>Primary(work,p),roster);
            bots.VerifyAndLabel(roster,post);
            var row=post.Deliveries.Single();
            if(row.Key!=key || (row.Member=="WorkBuddy" && WorkBindings.WorkBuddyId(row.Target)==null))
                throw new InvalidDataException("该群成员的原对话绑定无效。");
            if(row.Member=="Codex")
            {
                var mode=chat.GeminiFirstState(work);
                if(mode.Enabled && !mode.Sidecar) throw new InvalidDataException("请先在协作面板批准 Gemini 方案。");
            }
            return post;
        }

        public string Target(string work,string key)
        {
            return Resolve(work,key,"核对当前成员").Deliveries.Single().Target;
        }

        public GroupPost Draft(UiReviewLoopOrder order)
        {
            var post=Resolve(order.WorkId,order.Member,order.Body);
            if(post.Deliveries.Single().Target!=order.Target) throw new InvalidDataException("所选成员已换绑。");
            return post;
        }

        public string Register(GroupPost post,GroupDelivery row,string title,RequestFileDraft[] files)
        {
            var live=Resolve(post.WorkId,row.Key,post.Body).Deliveries.Single();
            if(live.Target!=row.Target || live.Member!=row.Member ||
                (row.BotId!=null && (live.BotName!=row.BotName || live.BotRole!=row.BotRole)))
                throw new InvalidDataException("群聊成员或职责发生变化，流程已暂停。");
            if(files.Length>0 && row.Member!="Gemini") throw new InvalidDataException("本步未授权附件投递。");
            if(row.Member=="Codex") return coordination.RegisterFlow(post,row,title).Id;
            if(row.Member=="Gemini") coordination.ReadGeminiWorkflow();
            if(row.BotId!=null) return chat.BotRoutes.Register(queue,post,row,title,files);
            if(row.Member==DispatchQueue.DotDestination) return queue.PublishTaskGroupDot(post,row,title,files).Id;
            if(row.Member==WorkBuddyHistory.Provider)
                return queue.Publish(row.Member,row.Target,title,post.Body,post.WorkId,files,groupKey:row.Ticket).Id;
            var plan=row.Member=="DeepSeek" ? SharedConversation.BodyOnlyWebPlan(row.Member,null) :
                row.Member=="Gemini" ? chat.GeminiDirectPlan(post.WorkId,null,post.Body,row.Member,true) : null;
            if(plan==null) throw new InvalidDataException("当前成员没有可用的群聊投递接口。");
            return chat.Register(chat.Work(post.WorkId),plan,post.Body,title,files,row.Target,row.Ticket);
        }

        public void Wake(GroupDelivery row,RequestItem ticket)
        {
            if ((row.Member=="Codex" && ticket.State==Coordination.Pending) ||
                ((row.Member=="Gemini" || row.Member=="DeepSeek") && ticket.State==DispatchQueue.Pending))
                chat.Notify(row.Ticket,row.Member);
        }

        public bool Returned(RequestItem ticket)
        {
            if(ticket==null) return false;
            switch(ticket.Destination)
            {
                case "Dot": return ticket.State=="完成";
                case "Codex": return ticket.State==Coordination.Resolved;
                case "Gemini":
                    return queue.VerifiedGeminiFeedback(new[]{ticket}).ContainsKey(ticket.Id);
                case "DeepSeek": return ticket.Delivered && ticket.State=="完成" &&
                    ticket.Receipt=="DeepSeek 原页回复已核实并关联原请求。";
                case "WorkBuddy": return WorkBuddyHistory.IsVerifiedReplyTicket(ticket) ||
                    ((ticket.State=="完成" || ticket.State=="已完成") && ticket.Delivered &&
                     !String.IsNullOrEmpty(ticket.WorkBuddyNativeQuestionId));
                default: return false;
            }
        }

        public bool Matches(GroupPost post,GroupDelivery row,RequestItem ticket,ConversationMessage reply)
        {
            if(String.IsNullOrWhiteSpace(reply.Text) || !WorkGroupLedger.MayDisplayReply(post,row,ticket,reply)) return false;
            switch(row.Member)
            {
                case "Dot": return reply.Id=="result-"+row.Ticket;
                case "WorkBuddy": return reply.Native;
                case "Codex": return reply.Id==row.Ticket+":response" &&
                    ticket.SharedWorkContext==FlowCodexRoute.Context(post,row);
                case "Gemini":
                case "DeepSeek":
                    var result=reply.Result;
                    return result!=null && result.EventId==reply.Id && result.Next==row.Ticket &&
                        result.WorkId==post.WorkId && result.Status=="反馈" &&
                        (row.Member!="Gemini" || !String.IsNullOrWhiteSpace(result.GeminiNativeReplyId)) &&
                        result.Project==row.Member && result.Link==row.Target && result.Source==row.Member+" 原对话";
                default: return false;
            }
        }
    }

    // A flow is an ordinary assignment, not a monitor decision. Use a distinct ticket namespace.
    internal static class FlowCodexRoute
    {
        private const string Marker="\n协作工作流 / ";
        internal static string Ticket(GroupPost post,GroupDelivery row)
        {
            return row.Member=="Codex" ? Key(post.WorkId,post.Id,row.Key) : WorkGroupLedger.QueueKey(post,row);
        }
        private static string Key(string work,string post,string key)
        {
            return "work-"+DispatchQueue.DotHash("group-flow-v1\n"+work+"\n"+post+"\n"+key).Substring(0,32);
        }
        internal static string Context(GroupPost post,GroupDelivery row)
        {
            return (row.BotId==null ? SharedConversation.Envelope : Coordination.RoleContext(row))+Marker+post.Id;
        }
        internal static bool IsRequest(string work,string ticket,string context)
        {
            if(!GroupMonitorPolicy.WorkKey.IsMatch(work ?? "") || String.IsNullOrEmpty(context)) return false;
            int start=context.LastIndexOf(Marker,StringComparison.Ordinal);
            if(start<0) return false;
            var post=context.Substring(start+Marker.Length);
            if(!GroupMonitorPolicy.PostKey.IsMatch(post)) return false;
            var key="Codex";
            if(context.Substring(0,start)!=SharedConversation.Envelope)
            {
                if(!context.StartsWith(Coordination.RolePrefix,StringComparison.Ordinal)) return false;
                key="bot-"+context.Substring(Coordination.RolePrefix.Length).Split('\n')[0];
                if(!GroupMonitorPolicy.IsBot(key)) return false;
            }
            return ticket==Key(work,post,key);
        }
    }
}
