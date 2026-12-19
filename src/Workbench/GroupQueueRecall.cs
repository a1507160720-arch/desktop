using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal sealed partial class DispatchQueue
    {
        internal const string GroupCancelled = "用户已撤回本成员尚未领取的群聊投递。";

        // Suppress an action on the first sign of a claim. Check again under the same mutex
        // as the provider immediately before recording cancellation. Never delete the post.
        internal static bool RecallCandidate(GroupPost post, GroupDelivery route, RequestItem item)
        {
            if (!WorkGroupLedger.MatchesTicket(post,route,item) || item.Delivered || route.Member=="Codex" ||
                post.LoopRootPostId!=null || post.LoopDotGrantId!=null || post.LoopEnabledAt!=null ||
                post.DotWakeMode==CodexDotWake.PilotMode || !Regex.IsMatch(post.Id ?? "",@"\A[0-9a-f]{32}\z") ||
                !WorkGroupLedger.Members.Contains(route.Member) || route.Ticket!=WorkGroupLedger.QueueKey(post,route) ||
                post.Deliveries==null || post.Deliveries.Count(d=>d!=null && d.Ticket==route.Ticket)!=1 ||
                !(route.State ?? "").StartsWith("已登记",StringComparison.Ordinal)) return false;
            switch(route.Member) {
                case DotDestination:
                    return item.State==Pending && route.Target=="task-dot:"+post.WorkId &&
                        IsTaskGroupDotRelay(item) && LoopDotPostId(item)==null && PilotDotPostId(item)==null;
                case "WorkBuddy":
                    return item.State==Pending && item.WorkBuddyClaim==null && item.WorkBuddyDesktopClaimedAt==null &&
                        item.WorkBuddyNativeQuestionId==null && item.WorkBuddySendAttempted!=true && item.WorkBuddyNotifiedCodex==null;
                case "Gemini":
                    return item.GeminiQuestionReceipt==null && (item.State==Pending ||
                        (item.State=="处理中" && item.Receipt==WebRelay.DirectQueue && WebRelay.IsDirectPending(item)));
                case "DeepSeek":
                    return item.State==Pending || (item.State=="处理中" && item.Receipt==ConversationWorker.DeepSeekQueue);
                default: return false;
            }
        }

        private static bool KnownAbsent(string path)
        {
            try { File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal bool CanRecallGroup(GroupPost post,GroupDelivery route,RequestItem item)
        {
            if (!RecallCandidate(post,route,item)) return false;
            if (route.Member=="Gemini" || route.Member=="DeepSeek") {
                DateTimeOffset created;
                if (!DateTimeOffset.TryParse(item.CreatedAt,System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,out created) || WebRelay.DirectDeadlinePassed(item)) return false;
                if (!KnownAbsent(WebRelay.ClaimPath(work.DirectoryPath,route.Member,item.Id))) return false;
                if (route.Member=="DeepSeek" && !KnownAbsent(ConversationWorker.DeepSeekAttemptMarker(work.DirectoryPath,item.Id))) return false;
            }
            return true;
        }

        private static bool IsQueueOnly(string provider, WorkEvent e)
        {
            return e.Project==provider && (e.Status==Pending || (e.Status=="处理中" &&
                (provider=="Gemini" && e.Blocker==WebRelay.DirectQueue || provider=="DeepSeek" && e.Blocker==ConversationWorker.DeepSeekQueue)));
        }

        // Check old attempts once per refresh, without reading a whole log per card.
        internal HashSet<string> RecallableGroupTickets(IEnumerable<GroupPost> posts,IList<RequestItem> tickets)
        {
            var byTicket=tickets.ToDictionary(r=>r.Id,StringComparer.Ordinal);
            var possible=new HashSet<string>(StringComparer.Ordinal);
            foreach(var post in posts) foreach(var d in post.Deliveries) {
                RequestItem item;
                if (d!=null && d.Ticket!=null && byTicket.TryGetValue(d.Ticket,out item) && CanRecallGroup(post,d,item))
                    possible.Add(d.Ticket);
            }
            if (possible.Count==0) return possible;
            var history=requests.Events().Where(e=>possible.Contains(e.WorkId)).ToLookup(e=>e.WorkId);
            possible.RemoveWhere(id=>!history.Contains(id) || history[id].Any(e=>!IsQueueOnly(byTicket[id].Destination,e)));
            return possible;
        }

        internal bool TryRecallGroup(GroupPost shown,GroupDelivery route,RequestItem expected)
        {
            if (!CanRecallGroup(shown,route,expected)) return false;
            Func<bool> commit=()=>{
                var ledger=new WorkGroupLedger(work.DirectoryPath);
                var post=ledger.ReadPost(shown.WorkId,shown.Id);
                if (post.CreatedAt!=shown.CreatedAt || post.Body!=shown.Body) return false;
                var matches=post.Deliveries.Where(d=>d!=null && d.Key==route.Key && d.Member==route.Member &&
                    d.Target==route.Target && d.Ticket==route.Ticket && d.BotName==route.BotName).Take(2).ToArray();
                if (matches.Length!=1) return false;
                var live=Read().SingleOrDefault(r=>r.Id==expected.Id);
                if (!CanRecallGroup(post,matches[0],live) || live.State!=expected.State || live.Target!=expected.Target ||
                    live.Receipt!=expected.Receipt || live.UpdatedAt!=expected.UpdatedAt || live.Body!=expected.Body ||
                    live.CreatedAt!=expected.CreatedAt) return false;
                // A returned or retried ticket may have evidence even if its last state says pending.
                var history=requests.Events().Where(e=>e.WorkId==live.Id).ToList();
                if (history.Count==0 || history.Any(e=>!IsQueueOnly(live.Destination,e))) return false;
                if (live.Destination==DotDestination && (CurrentDotClaim(live.Id)!=null ||
                    feedback.Events().Any(e=>e.Next==live.Id))) return false;
                if (!CanRecallGroup(post,matches[0],live)) return false;
                var saved=UpdateCore(live.Id,"已取消",GroupCancelled,workBuddy:live.Destination==WorkBuddyHistory.Provider);
                return saved.State=="已取消" && saved.Receipt==GroupCancelled;
            };
            return route.Member==DotDestination || route.Member==WorkBuddyHistory.Provider
                ? WithDotTaskLock(route.Ticket,commit) : Coordination.WithTicketLock(route.Ticket,commit);
        }
    }
}
