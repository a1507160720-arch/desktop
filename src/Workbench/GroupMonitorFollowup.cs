using System;
using System.Linq;
using System.IO;
using System.Collections.Generic;

namespace DailyWorkDesk
{
    // The original user post is checked even when the decision is skip or there are no other recipients.
    // Delivery, an actual reply and final acceptance are separate. This path cannot wake, steer or cancel anyone.
    internal sealed partial class GroupMonitor
    {
        private static string FollowupIdentity(string work,string id)
        {
            return GroupMonitorPolicy.Id(work,"followup:"+work,id);
        }

        // A pending automatic copy is not an outstanding review. Keep it visible separately
        // and continue observing it. A direct, named or claimed Dot task still needs a receipt.
        private static bool PendingGroupCopy(GroupPost post,GroupDelivery row,RequestItem ticket)
        {
            if(row.Key!=TaskGroupAudience.Admin || post.Deliveries.Length<2 || ticket.State!=DispatchQueue.Pending ||
                !DispatchQueue.IsTaskGroupDotRelay(ticket)) return false;
            var body=post.Body ?? "";
            return new[]{"Dot","管理员","群管",row.BotName}.All(n=>String.IsNullOrWhiteSpace(n) ||
                body.IndexOf(n,StringComparison.OrdinalIgnoreCase)<0);
        }

        private void FollowOriginals(MonitorGrant grant,IList<GroupPost> posts,DateTimeOffset start)
        {
            DateTimeOffset last;
            var now=WorkStore.Now;
            if(DateTimeOffset.TryParse(grant.FollowupAt,out last) && now-last<GroupMonitorPolicy.RefreshAfter) return;
            var closed=new HashSet<string>(grant.CheckedPosts ?? new string[0],StringComparer.Ordinal);
            var open=new HashSet<string>(grant.TrackedPosts ?? new string[0],StringComparer.Ordinal);
            var available=posts.Where(p=>Manual(p) && !closed.Contains(p.Id) && DateTimeOffset.Parse(p.UserSentAt)>start &&
                !GroupMonitorPolicy.SystemText(p.Body)).ToDictionary(p=>p.Id);
            foreach(var id in open.Where(id=>!available.ContainsKey(id)))
            {
                var prior=ledger.FindPost(grant.WorkId,id);
                if(prior!=null && Manual(prior) && DateTimeOffset.Parse(prior.UserSentAt)>start) available[id]=prior;
            }
            var due=available.Values.Where(p=>now-DateTimeOffset.Parse(p.UserSentAt)>=TimeSpan.FromMinutes(grant.FollowupMinutes)).ToArray();
            if(due.Length==0 && open.SetEquals(available.Keys)) return;
            var tickets=WorkGroupLedger.ReadScopedTickets(grant.WorkId,due.SelectMany(p=>p.Deliveries).Select(d=>d.Ticket),
                queue,coordination).ToDictionary(t=>t.Id);
            var replies=due.Length==0 ? new List<ConversationMessage>() : chat.Timeline(grant.WorkId,false).Where(r=>!r.ObservedOnly && !String.IsNullOrWhiteSpace(r.Text)).ToList();
            var updates=new List<GroupPost>();
            string warning=null;
            foreach(var original in due)
            {
                var outstanding=new List<string>();
                bool pendingCopy=false;
                foreach(var row in original.Deliveries)
                {
                    RequestItem ticket;
                    tickets.TryGetValue(row.Ticket,out ticket);
                    var valid=WorkGroupLedger.MatchesTicket(original,row,ticket);
                    if(valid && (ticket.Receipt==DispatchQueue.GroupCancelled ||
                        (row.Member=="Dot" && DispatchQueue.IsSilentGroupReceipt(ticket)))) continue;
                    if(valid && PendingGroupCopy(original,row,ticket)) { pendingCopy=true; continue; }
                    bool actual=valid && (row.Member=="Codex" ? ticket.State==Coordination.Resolved :
                        replies.Any(r=>WorkGroupLedger.MayDisplayReply(original,row,ticket,r) &&
                            (row.Member!="WorkBuddy" || r.Native)));
                    if(actual) continue;
                    string state=WorkGroupLedger.DeliveryState(original,row,ticket);
                    outstanding.Add(row.DisplayName+" · "+state+"，"+(!valid ? "核对绑定与工单" :
                        ticket.Delivered ? "已送达，待核对原帖回复" : "核对队列与送达回执"));
                }
                var id=FollowupIdentity(grant.WorkId,original.Id);
                var notice=ledger.FindPost(grant.WorkId,id);
                if(outstanding.Count==0)
                {
                    if(!pendingCopy) closed.Add(original.Id);
                    if(notice==null) continue;
                }
                else warning="需核对 · "+String.Join("，",outstanding);
                if(notice!=null && (notice.MonitorRoot!=id || notice.SourcePostId!=original.Id || notice.Deliveries.Length!=0))
                    throw new InvalidDataException("跟进卡片与原帖不符。");
                string caption="群监控 · 原帖跟进 · "+(outstanding.Count==0 ? "核对完成" : "需核对")+"\n"+
                    GroupMonitorPolicy.Clip(original.Body,110)+"\n"+(outstanding.Count==0 ?
                    "已无待核对的成员回复，成果以原帖为准。" : String.Join("\n",outstanding)+"\n保留原任务，未重复通知。")+
                    (pendingCopy ? "\nDot 自动抄送待转交，单独跟踪。" : "");
                if(notice==null) notice=new GroupPost {WorkId=grant.WorkId,Id=id,MonitorRoot=id,SourcePostId=original.Id,
                    Body="原帖跟进",CreatedAt=now.ToString("o"),AttachmentNames=new string[0],Deliveries=new GroupDelivery[0]};
                if(caption!=notice.MonitorLabel) { notice.MonitorLabel=caption;updates.Add(notice); }
            }
            GroupMonitorInbox.Locked(grant.WorkId,()=>{
                var current=Current(grant);
                if(current==null || !current.Group) return false;
                foreach(var notice in updates) ledger.Save(notice);
                current.FollowupAt=now.ToString("o");
                current.FollowupNote=warning;
                current.TrackedPosts=available.Keys.Where(id=>!closed.Contains(id)).ToArray();
                current.CheckedPosts=posts.Where(p=>closed.Contains(p.Id)).Select(p=>p.Id).ToArray();
                inbox.Save(current);
                return true;
            });
        }
    }
}
