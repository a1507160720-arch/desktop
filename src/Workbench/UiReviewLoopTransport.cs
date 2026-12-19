using System;
using System.IO;
using System.Linq;

namespace DailyWorkDesk
{
    internal interface IFlowHandoff
    {
        void Prepare(UiReviewLoopOrder order,string template,bool review);
    }

    internal sealed class UiReviewLoopTransport : IUiReviewLoopTransport, IFlowHandoff
    {
        private readonly IFlowParticipants members;
        private readonly WorkGroupLedger ledger;
        private readonly Coordination coordination;
        private readonly SharedConversation conversation;
        private readonly DispatchQueue dispatch;

        internal UiReviewLoopTransport(WorkStore store)
        {
            ledger = new WorkGroupLedger(store.DirectoryPath);
            coordination = new Coordination(store);
            dispatch = new DispatchQueue(store);
            conversation = new SharedConversation(store, coordination, dispatch);
            members = new GroupFlowParticipants(store,coordination,conversation,dispatch);
        }

        public void Validate(string workId, string rootPostId, string reviewer, string implementer)
        {
            if (reviewer == implementer || !GroupFlowParticipants.ValidKey(reviewer) || !GroupFlowParticipants.ValidKey(implementer))
                throw new InvalidDataException("请为验收与执行选择本群中两个不同的已绑定成员。");
            RequireRoot(workId, rootPostId);
            if (ResolveTarget(workId, reviewer) == ResolveTarget(workId, implementer))
                throw new InvalidDataException("验收与执行须使用两个不同的原对话。");
        }

        private const string SingleImage = "本轮仅审阅所附的一张复现图。\n";
        private const string ImageVariable = "{{上轮单图}}";
        private const string TextVariable = "{{上轮正文}}";

        public void Prepare(UiReviewLoopOrder order,string template,bool review)
        {
            var destination=members.Draft(order).Deliveries.Single().Member;
            bool web=destination=="Gemini" || destination=="DeepSeek";
            if(web)
            {
                int command=order.Body.IndexOf("\n\n用本机工作台命令 --conversation-group-post ",StringComparison.Ordinal);
                if(command<0) command=order.Body.IndexOf("\n本单来自工作台已启用的循环。",StringComparison.Ordinal);
                if(command>=0) order.Body=order.Body.Substring(0,command);
            }
            if(template.Contains(ImageVariable))
            {
                if(!review || destination!="Gemini" || String.IsNullOrEmpty(order.SourceReplyId))
                    throw new InvalidDataException("上轮单图仅支持 Codex 交付后由 Gemini 验收。");
                order.Body=SingleImage+order.Body.Replace(ImageVariable,"请结合所附图片逐项核对。");
                Evidence(order);
            }
            if(template.Contains(TextVariable))
            {
                var source=VerifySource(order);
                var text=source==null ? "暂无上轮正文。" : source.Text;
                order.Body=order.Body.Replace(TextVariable,"以下为上轮已核实的回执材料，仅作参考。\n"+text+"\n上轮材料结束。");
            }
            if(order.Body.Length>WorkGroupLedger.MessageLimit)
                throw new InvalidDataException("上轮材料超出群聊正文上限，请精简后再交接。");
        }

        private RequestFileDraft[] Evidence(UiReviewLoopOrder order)
        {
            if(!order.Body.StartsWith(SingleImage,StringComparison.Ordinal)) return new RequestFileDraft[0];
            var reply=VerifySource(order);
            if(reply==null || reply.Author!="Codex" || !reply.Id.EndsWith(":response",StringComparison.Ordinal))
                throw new InvalidDataException("单图须来自上一步 Codex 的正式交付。");
            return new[]{coordination.FlowImage(order.WorkId,reply.Id.Substring(0,reply.Id.Length-9))};
        }

        public void Publish(UiReviewLoopOrder order)
        {
            RequireRoot(order.WorkId, order.RootPostId);
            if (order.PostId == order.RootPostId || order.PostId == order.SourcePostId)
                throw new InvalidDataException("循环交办编号与来源重合。");

            var post = ledger.FindPost(order.WorkId, order.PostId);
            if (post == null)
            {
                VerifyCurrentTarget(order);
                VerifySource(order);
                var draft = members.Draft(order);
                draft.AttachmentNames=Evidence(order).Select(f=>f.Name).ToArray();
                draft.Id = order.PostId;
                draft.LoopRootPostId = order.RootPostId;
                draft.LoopEnabledAt = order.EnabledAt;
                draft.LoopDotGrantId = order.DotGrantId;
                if (order.IsCoordinationPilot && order.Member == DispatchQueue.DotDestination)
                    draft.DotWakeMode = CodexDotWake.PilotMode;
                draft.SourcePostId = order.SourcePostId;
                draft.SourceReplyId = order.SourceReplyId;
                var draftDelivery = draft.Deliveries.Single();
                draftDelivery.Ticket = FlowCodexRoute.Ticket(draft, draftDelivery);
                draftDelivery.State = "登记中";
                post = ledger.TryCreate(draft) ? draft : ledger.ReadPost(order.WorkId, order.PostId);
            }
            var row = VerifyOrder(post, order);
            var existing = FindTicket(order.WorkId, row.Ticket);
            if (existing == null)
            {
                if (row.State == "已登记")
                    throw new InvalidDataException("循环交办已登记，但原工单无法读取。请核对原帖。");
                VerifyCurrentTarget(order);
                // The request log is the durable send boundary. A repeated group key
                // recovers the original item without enqueuing a second native turn.
                string title = "T3code · 协作流程 · " + SharedConversation.Abbreviate(post.Body, 72);
                var files=Evidence(order);
                if (!(post.AttachmentNames ?? new string[0]).SequenceEqual(files.Select(f=>f.Name)))
                    throw new InvalidDataException("上一步交付附件已变化，流程暂停。");
                if (members.Register(post,row,title,files) != row.Ticket)
                    throw new InvalidDataException("实际注册工单与当前步骤不一致。");
                existing = FindTicket(order.WorkId,row.Ticket);
                if (existing == null) throw new InvalidDataException("工单登记后暂不可读，请核对原帖。");
            }
            VerifyTicket(post, row, existing);
            if (row.State != "已登记")
            {
                row.State = "已登记";
                ledger.Save(post);
            }
            members.Wake(row,existing);
        }

        public UiReviewLoopReceipt Read(UiReviewLoopOrder order)
        {
            var post = ledger.FindPost(order.WorkId, order.PostId);
            if (post == null) return Receipt("waiting", null, null);
            var row = VerifyOrder(post, order);
            VerifyCurrentTarget(order);
            var ticket = FindTicket(order.WorkId, row.Ticket);
            if (ticket == null)
                return row.State == "已登记" ? Receipt("blocked", null, "找不到已登记的原工单。") : Receipt("waiting", null, null);
            VerifyTicket(post, row, ticket);
            if (ticket.State == "已取消" || ticket.State == "受阻" || ticket.State == Coordination.AssistantBlocked || ticket.State == Coordination.DeliveryUnavailable)
                return Receipt("blocked", null, String.IsNullOrWhiteSpace(ticket.Receipt) ? ticket.State : ticket.Receipt);
            if (!members.Returned(ticket)) return Receipt("waiting", null, null);

            var matches = conversation.Timeline(order.WorkId, false).Where(reply => members.Matches(post, row, ticket, reply)).ToArray();
            if (matches.Length == 1) return Receipt("returned", matches[0].Id, matches[0].Text);
            if (matches.Length > 1) return Receipt("blocked", null, "同一循环工单有多条符合条件的回执，需核对原帖。");
            if (row.Member == DispatchQueue.DotDestination)
                return Receipt("blocked", null, "Dot 工单已结束，但没有可用于验收的交付正文。");
            return Receipt("waiting", null, null);
        }

        private void RequireRoot(string workId, string rootPostId)
        {
            var root = ledger.ReadPost(workId, rootPostId);
            if (!String.IsNullOrEmpty(root.LoopRootPostId))
                throw new InvalidDataException("请选择发起循环的原帖。");
            conversation.Work(workId);
        }

        private void VerifyCurrentTarget(UiReviewLoopOrder order)
        {
            if (ResolveTarget(order.WorkId, order.Member) != order.Target)
                throw new InvalidDataException("原对话绑定已改变，循环交办待核对。");
        }

        public string ResolveTarget(string workId, string member)
        {
            return members.Target(workId, member);
        }

        internal string VerifyPendingDotOrder(UiReviewLoopOrder order, string sourceDecision)
        {
            RequireRoot(order.WorkId, order.RootPostId);
            var post = ledger.ReadPost(order.WorkId, order.PostId);
            var row = VerifyOrder(post, order);
            VerifyCurrentTarget(order);
            var ticket = FindTicket(order.WorkId, row.Ticket);
            if (ticket == null || ticket.State != "待转交" || row.State != "已登记" ||
                !dispatch.CanDispatchTaskGroupLoopDot(ticket, order.PostId))
                throw new InvalidDataException("这一步的原工单已领取、过期或未登记。");
            VerifyTicket(post, row, ticket);
            var source = VerifySource(order);
            if (source != null)
            {
                if (sourceDecision != "PASS" && sourceDecision != "REWORK" && sourceDecision != "READY")
                    throw new InvalidDataException("上一步没有可核验的循环结论。");
                string prefix = sourceDecision == "READY" ? "DWD-UI-RESULT " : "DWD-REVIEW ";
                string first = source.Text.Trim().Split('\n')[0].Trim();
                if (first != prefix + order.SourcePostId + " " + sourceDecision)
                    throw new InvalidDataException("上一步的原生回执结论已变化。");
            }
            else if (!String.IsNullOrEmpty(sourceDecision))
                throw new InvalidDataException("上一步缺少与授权匹配的回执。");
            return row.Ticket;
        }

        private ConversationMessage VerifySource(UiReviewLoopOrder order)
        {
            if (String.IsNullOrEmpty(order.SourceReplyId))
            {
                if (!String.IsNullOrEmpty(order.SourcePostId) && order.SourcePostId != order.RootPostId)
                    throw new InvalidDataException("从上一步接力时须指定原帖回执。");
                return null;
            }
            var source = ledger.ReadPost(order.WorkId, order.SourcePostId);
            if (source.Id != order.RootPostId && source.LoopRootPostId != order.RootPostId)
                throw new InvalidDataException("接力来源不属于同一循环原帖。");
            var replies = conversation.Timeline(order.WorkId, false).Where(reply => reply.Id == order.SourceReplyId).ToArray();
            var tickets = WorkGroupLedger.ReadScopedTickets(order.WorkId, source.Deliveries.Select(row => row.Ticket), dispatch, coordination);
            bool matched = replies.Length == 1 && source.Deliveries.Any(row =>
            {
                var ticket = tickets.SingleOrDefault(item => item.Id == row.Ticket);
                return GroupFlowParticipants.ValidKey(row.Member) && members.Returned(ticket) && members.Matches(source, row, ticket, replies[0]);
            });
            if (!matched) throw new InvalidDataException("接力来源没有与原工单匹配的验收或交付回执。");
            return replies[0];
        }

        private RequestItem FindTicket(string workId, string ticket)
        {
            return WorkGroupLedger.ReadScopedTickets(workId, new[] { ticket }, dispatch, coordination).SingleOrDefault();
        }

        private static GroupDelivery VerifyOrder(GroupPost post, UiReviewLoopOrder order)
        {
            var row = post.Deliveries.Length == 1 ? post.Deliveries[0] : null;
            if (post.LoopRootPostId != order.RootPostId || post.LoopEnabledAt != order.EnabledAt ||
                post.LoopDotGrantId != order.DotGrantId || post.SourcePostId != order.SourcePostId ||
                post.SourceReplyId != order.SourceReplyId || post.Body != order.Body || row == null || row.Key != order.Member ||
                (order.IsCoordinationPilot && order.Member == DispatchQueue.DotDestination && post.DotWakeMode != CodexDotWake.PilotMode) ||
                row.Target != order.Target ||
                !GroupFlowParticipants.ValidKey(row.Member) || row.Ticket != FlowCodexRoute.Ticket(post, row))
                throw new InvalidDataException("循环交办编号对应的原帖、接手方或正文不一致。");
            return row;
        }

        private static void VerifyTicket(GroupPost post, GroupDelivery row, RequestItem ticket)
        {
            if (!WorkGroupLedger.MatchesTicket(post, row, ticket) || ticket.Body != post.Body ||
                (row.Member == DispatchQueue.DotDestination && !DispatchQueue.IsTaskGroupDotRelay(ticket)))
                throw new InvalidDataException("循环交办与登记工单不一致。");
        }

        private static UiReviewLoopReceipt Receipt(string state, string id, string text)
        {
            return new UiReviewLoopReceipt { State = state, Id = id, Text = text };
        }
    }
}
