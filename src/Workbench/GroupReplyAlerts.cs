using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DailyWorkDesk
{
    internal sealed class GroupReplyAlertPolicy
    {
        internal static readonly int[] Intervals = { 2, 3, 5, 10, 15, 30, 60 };
        internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(3);
        internal static readonly TimeSpan DisplayTime = TimeSpan.FromSeconds(8);
        internal const int StackLimit = 4;
        internal readonly bool Popup, Sound;
        internal readonly int Minutes;

        internal GroupReplyAlertPolicy(ModelSettings settings)
        {
            Popup = settings.GroupReplyPopup != false;
            Sound = settings.GroupReplySound != false;
            int selected = settings.GroupReplyIntervalMinutes.GetValueOrDefault();
            // A legacy or edited preference cannot shorten the per-chat interval or break delivery.
            Minutes = Intervals.Contains(selected) ? selected : Intervals[0];
        }

        internal bool Allows(DateTimeOffset? last, DateTimeOffset now)
        {
            return (Popup || Sound) && (!last.HasValue || now - last.Value >= TimeSpan.FromMinutes(Minutes));
        }
    }

    // Only the presentation fields cross the desktop boundary. WorkId is the navigation
    // and rate-limit key; neither a mutable title nor a provider identifies a chat.
    internal sealed class GroupReplyAlert
    {
        internal readonly string WorkId, Title, Provider, Members;
        internal GroupReplyAlert(string work, string title, string provider, string members)
        {
            WorkId = work;
            Title = title;
            Provider = provider;
            Members = members;
        }
    }

    // One newly visible answer, independently of the user's read/unread state.
    internal sealed class GroupReplyMatch
    {
        internal GroupPost Post;
        internal GroupDelivery Delivery;
        internal RequestItem Request;
        internal ConversationMessage Reply;

        internal static IEnumerable<GroupReplyMatch> Find(string work, IEnumerable<GroupPost> posts,
            IEnumerable<RequestItem> requests, IEnumerable<ConversationMessage> timeline)
        {
            var tickets = requests.Where(q => q.WorkId == work).ToLookup(q => q.Id, StringComparer.Ordinal);
            var replies = timeline.ToLookup(r => r.QuestionId, StringComparer.Ordinal);
            return from post in posts where post.WorkId == work
                   from route in post.Deliveries
                   from request in tickets[route.Ticket]
                   from reply in replies[request.Id + ":request"]
                   where !String.IsNullOrEmpty(reply.Id) && !reply.Id.StartsWith("dot-progress-", StringComparison.Ordinal)
                       && WorkGroupLedger.MayDisplayReply(post, route, request, reply)
                   select new GroupReplyMatch { Post = post, Delivery = route, Request = request, Reply = reply };
        }

        internal bool CanNotify
        {
            get {
                return (Post.MonitorRoot == null || Post.Id != Post.MonitorRoot) && Request.State != "已取消" &&
                    !String.IsNullOrWhiteSpace(Reply.Text) && !Reply.WorkBuddyGenerating &&
                    !DispatchQueue.IsSilentGroupReceipt(Request) &&
                    (Reply.Result == null || !DispatchQueue.IsViewReceipt(Reply.Result));
            }
        }

        internal string Identity
        {
            get {
                // An on-page answer can subsequently acquire a different archived receipt ID.
                // Dot can add separate final deliveries. A Codex clarification and completion
                // also share a ticket, but are separate user-facing answers.
                string part = Delivery.Member == "Dot" ? Reply.Id :
                    Delivery.Member == "Codex" && Request.State == Coordination.AssistantBlocked ? "question" : "reply";
                return Post.WorkId + "\n" + Delivery.Ticket + "\n" + part;
            }
        }
    }

    // Consume all matches once, including muted or rate-limited answers. No delayed backlog.
    internal sealed class GroupReplyInbox
    {
        private readonly DateTimeOffset started;
        private readonly HashSet<string> observed = new HashSet<string>(StringComparer.Ordinal);
        internal GroupReplyInbox(DateTimeOffset startedAt) { started = startedAt; }

        internal GroupReplyAlert Take(string work, string title, IEnumerable<GroupReplyMatch> matches)
        {
            var fresh = new List<GroupDelivery>();
            foreach (var item in matches)
            {
                DateTimeOffset at;
                if (item.Post.WorkId != work || !item.CanNotify ||
                    !SharedConversation.TryBeijingTime(item.Reply.RecordedAt, out at) ||
                    !observed.Add(item.Identity) || at < started) continue;
                fresh.Add(item.Delivery);
            }
            if (fresh.Count == 0) return null;
            var labels = fresh.Select(d => String.IsNullOrWhiteSpace(d.BotName) || d.BotName == d.Member ||
                d.BotName == title + "-" + d.Member ? d.Member : d.Member + " · " + d.BotName)
                .Distinct(StringComparer.Ordinal).ToArray();
            return new GroupReplyAlert(work, title, fresh[0].Member, String.Join("、", labels));
        }
    }

    internal interface IGroupReplyAlertSource
    {
        // Stateful, single reader. Lookup failures leave the affected work eligible for recheck.
        List<GroupReplyAlert> ReadChanges();
    }

    // Reserve once per work on the UI thread immediately before presenting. The official
    // desktop is single-instance. Persist only a UTC timestamp under a hashed work ID.
    internal sealed class GroupReplyAlertGate
    {
        private readonly string folder;
        internal GroupReplyAlertGate(string data) { folder = Path.Combine(data, "group-reply-alerts-v1"); }

        internal bool Reserve(string work, GroupReplyAlertPolicy policy, DateTimeOffset now)
        {
            if (!policy.Popup && !policy.Sound) return false;
            string path = Path.Combine(folder, DispatchQueue.DotHash(work) + ".utc");
            DateTimeOffset? last = null;
            if (File.Exists(path))
            {
                DateTimeOffset saved;
                if (!DateTimeOffset.TryParseExact(File.ReadAllText(path, Encoding.UTF8), "o",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out saved))
                    throw new InvalidDataException("群聊提醒时间无效。");
                last = saved;
            }
            if (!policy.Allows(last, now)) return false;
            Directory.CreateDirectory(folder);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, now.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture), new UTF8Encoding(false));
                if (last.HasValue) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return true;
        }
    }
}
