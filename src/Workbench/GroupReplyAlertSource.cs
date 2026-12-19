using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DailyWorkDesk
{
    internal sealed partial class SharedConversation
    {
        // A browser heartbeat or a history repair should not force a merge of every conversation.
        internal static IEnumerable<string> ReplyHints(string path, string provider, DateTimeOffset since)
        {
            var snapshot = Read<ConversationSource>(path);
            if (snapshot == null || snapshot.Messages == null) yield break;
            foreach (var row in snapshot.Messages)
            {
                DateTimeOffset at;
                if (row.Author == provider && !row.ObservedOnly && !String.IsNullOrEmpty(row.Id) &&
                    !String.IsNullOrEmpty(row.QuestionId) && TryBeijingTime(row.RecordedAt, out at) && at >= since)
                    yield return row.Id;
            }
        }
    }

    // The worker can finish a turn while a different task or a settings dialog is open.
    // Cheap revision hints select the affected chats. A hint never constitutes a reply.
    internal sealed class GroupReplyAlertSource : IGroupReplyAlertSource
    {
        private readonly WorkStore store;
        private readonly DispatchQueue queue;
        private readonly Coordination coordination;
        private readonly SharedConversation conversation;
        private readonly WorkGroupLedger ledger;
        private readonly GroupReplyInbox inbox;
        private readonly DateTimeOffset started;
        private readonly Dictionary<string,string> revisions = new Dictionary<string,string>(StringComparer.Ordinal);
        private readonly HashSet<string> receipts = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> dirty = new HashSet<string>(StringComparer.Ordinal);
        private string feedbackRevision, assistantRevision;
        private readonly Action<Exception> report;

        internal GroupReplyAlertSource(WorkStore store, DispatchQueue queue, Coordination coordination,
            SharedConversation conversation, DateTimeOffset startedAt, Action<Exception> report)
        {
            this.store = store;
            this.queue = queue;
            this.coordination = coordination;
            this.conversation = conversation;
            this.report = report;
            started = startedAt;
            inbox = new GroupReplyInbox(started);
            ledger = new WorkGroupLedger(store.DirectoryPath);
        }

        private void CollectReceipts()
        {
            string feedback = queue.FeedbackRevision();
            if (feedback != feedbackRevision)
            {
                foreach (var row in queue.ReadFeedback(null))
                {
                    DateTimeOffset at;
                    if (!String.IsNullOrEmpty(row.Next) && !DispatchQueue.IsViewReceipt(row) &&
                        SharedConversation.TryBeijingTime(row.RecordedAt, out at) && at >= started &&
                        receipts.Add("feedback:" + row.EventId)) dirty.Add(row.WorkId);
                }
                feedbackRevision = feedback;
            }
            string assistant = coordination.Revision();
            if (assistant != assistantRevision)
            {
                foreach (var row in coordination.AssistantReplyEvents())
                {
                    DateTimeOffset at;
                    if (SharedConversation.TryBeijingTime(row.RecordedAt, out at) && at >= started &&
                        receipts.Add("assistant:" + row.EventId)) dirty.Add(row.Project);
                }
                assistantRevision = assistant;
            }
        }

        // Native replies, especially WorkBuddy, may be written without a feedback event.
        // Include independent bot sources and a later ticket-to-post association. Ignore
        // unrelated foreground edits, read marks, browser heartbeats and queue churn.
        private void CheckNative(string work)
        {
            string folder = Path.Combine(store.DirectoryPath, "shared-conversations", work);
            if (Directory.Exists(folder))
            {
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.json"))
                {
                    if (file.LastWriteTimeUtc < started.UtcDateTime) continue;
                    string name = Path.GetFileNameWithoutExtension(file.Name);
                    string provider = WorkGroupLedger.Members.FirstOrDefault(m => name == m || name.StartsWith(m + ".bot-", StringComparison.Ordinal));
                    if (provider == null) continue;
                    string stamp = file.LastWriteTimeUtc.Ticks + ":" + file.Length, old;
                    if (revisions.TryGetValue(file.FullName, out old) && stamp == old) continue;
                    foreach (string id in SharedConversation.ReplyHints(file.FullName, provider, started))
                        if (receipts.Add(work + "\n" + name + "\n" + id)) dirty.Add(work);
                    revisions[file.FullName] = stamp;
                }
            }
            var group = new DirectoryInfo(Path.Combine(store.DirectoryPath, "task-group-chats-v1", work));
            string revision = group.LastWriteTimeUtc.Ticks.ToString(), previous;
            if (group.LastWriteTimeUtc >= started.UtcDateTime &&
                (!revisions.TryGetValue(group.FullName, out previous) || revision != previous)) dirty.Add(work);
            revisions[group.FullName] = revision;
        }

        internal List<GroupReplyMatch> ReadWork(string work)
        {
            var posts = ledger.Read(work, null);
            var ids = posts.SelectMany(p => p.Deliveries).Select(d => d.Ticket)
                .Where(t => !String.IsNullOrEmpty(t)).Distinct(StringComparer.Ordinal).ToArray();
            if (ids.Length == 0) return new List<GroupReplyMatch>();
            var tickets = WorkGroupLedger.ReadScopedTickets(work, ids, queue, coordination);
            return GroupReplyMatch.Find(work, posts, tickets, conversation.Timeline(work, saveReplyFiles:false)).ToList();
        }

        public List<GroupReplyAlert> ReadChanges()
        {
            var result = new List<GroupReplyAlert>();
            CollectReceipts();
            foreach (var work in store.Read(WorkStore.Now.Date).Work)
            {
                try
                {
                    string id = work.WorkId;
                    if (!Directory.Exists(Path.Combine(store.DirectoryPath, "task-group-chats-v1", id))) continue;
                    CheckNative(id);
                    if (!dirty.Contains(id)) continue;
                    var notification = inbox.Take(id, work.Title, ReadWork(id));
                    dirty.Remove(id);
                    if (notification != null) result.Add(notification);
                }
                catch (Exception error) { report(error); }
            }
            return result;
        }
    }
}
