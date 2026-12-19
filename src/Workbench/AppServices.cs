using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public sealed class AppServices : IDisposable
    {
        private readonly WorkStore store;
        private readonly DispatcherTimer timer;
        private string revision;
        private DateTime date;
        private string activityRevision;
        private HashSet<string> activeWorkIds = new HashSet<string>(StringComparer.Ordinal);
        private Dictionary<Tuple<string, string, string>, RequestItem> workBuddyReceipts =
            new Dictionary<Tuple<string, string, string>, RequestItem>();
        private string resultRevision;
        private readonly Dictionary<string, List<string[]>> resultReplies = new Dictionary<string, List<string[]>>(StringComparer.Ordinal);
        private string dotRevision;
        private string dotCheckedAt;
        private Dictionary<string, DotWorkbenchWork> dotWorks = new Dictionary<string, DotWorkbenchWork>(StringComparer.Ordinal);

        internal AppServices(WorkStore store, bool shared = false, bool startPolling = true)
        {
            this.store = store;
            UsesSharedData = shared;
            Dispatch = new DispatchQueue(store);
            Coordination = new Coordination(store);
            Conversation = new SharedConversation(store, Coordination, Dispatch);
            GroupUsage = new GroupUsageService(new GroupUsageProviders(store, Coordination, Conversation), startPolling && !shared && !store.IsDemo);
            Bots = new WorkBots(store.DirectoryPath,BotTarget,Coordination.CheckRoleThread,new BotTargets(store,Coordination));
            BotWorkspace = new WorkBotWorkspace(Bots,AvailableBotTarget,Coordination.AvailableRoleThreads,Coordination);
            BotTemplates = new WorkBotTemplates(store.DirectoryPath);
            GeminiBinding = new GeminiBinding(store, Coordination);
            Gemini = new WebRelay(store, Dispatch, Coordination);
            DeepSeek = new WebRelay(store, Dispatch, Coordination, "DeepSeek");
            Pins = new WorkPins(store.DirectoryPath);
            ReadReceipts = new WorkReadReceipts(store.DirectoryPath);
            RelocatedDocuments = CodexArtifacts.ReadRelocatedPaths(store.DirectoryPath);
            revision = ReadRevision();
            date = Today;
            timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1.5) };
            if (startPolling)
            {
                timer.Tick += OnTick;
                timer.Start();
            }
        }

        internal GeminiManagedControlReport ReadGeminiManagedControl(string workId, bool? enabled)
        {
            return new ConversationWorker(store).ManagedGeminiControl(workId, enabled);
        }

        internal GeminiSingletonResult MaintainGeminiSingleton(string workId, string target)
        {
            return new ConversationWorker(store).MaintainGeminiSingleton(workId, true, target);
        }

        internal IWorkBots Bots { get; private set; }
        internal IBotWorkspace BotWorkspace { get; private set; }
        internal IBotTemplates BotTemplates { get; private set; }

        internal string BotTarget(string work, string member)
        {
            if (member == "Dot") return "task-dot:" + work;
            var route = Conversation.Binding(work).Contacts.SingleOrDefault(c => c.Agent == member);
            return route != null && route.Dedicated && Conversation.CanCollect(work, route) ? route.Target : null;
        }

        internal string AvailableBotTarget(string work, string provider)
        {
            try { return BotTarget(work,provider); }
            catch (InvalidDataException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (IOException) { return null; }
        }

        public DateTime Today { get { return WorkStore.Now.Date; } }
        public string DataDirectory { get { return store.DirectoryPath; } }
        internal bool UsesSharedData { get; private set; }
        internal bool UsesDemoData { get { return store.IsDemo; } }
        internal WorkStore WorkspaceStore { get { return store; } }
        internal DispatchQueue Dispatch { get; private set; }
        internal Coordination Coordination { get; private set; }
        internal SharedConversation Conversation { get; private set; }
        internal GroupUsageService GroupUsage { get; private set; }
        internal GeminiBinding GeminiBinding { get; private set; }
        internal WebRelay Gemini { get; private set; }
        internal WebRelay DeepSeek { get; private set; }
        internal WorkPins Pins { get; private set; }
        internal WorkReadReceipts ReadReceipts { get; private set; }
        internal IDictionary<string, string> RelocatedDocuments { get; private set; }
        internal WebRelay Web(string provider) { return provider == "DeepSeek" ? DeepSeek : Gemini; }
        internal bool UsesMemberChrome { get { return !UsesDemoData && ConversationWorker.UsesMemberChrome(store); } }

        internal string GeminiTabOperation(string target, bool daily) { return GeminiTabLease.Inspect(store, target, daily); }

        internal void ConnectMemberGemini(string workId)
        {
            if (UsesMemberChrome)
            {
                if (ModelSettings.Read(DataDirectory).GeminiSelection() == null)
                    throw new InvalidOperationException("请先在工作台设置的 Coding Plan 中保存 Gemini 网页模型。");
                ApplyGeminiBrowserSettings(workId);
                return;
            }
            ConversationWorker.ConnectDailyBackup(store, workId, Coordination.WebUrlFor(workId, "Gemini"));
        }

        internal void ApplyGeminiBrowserSettings(string workId)
        {
            ConversationWorker.ApplyConfiguredModel(store, workId, Coordination.WebUrlFor(workId, "Gemini"));
        }

        internal string InspectGeminiProcessLock(string workId)
        {
            var target = Coordination.WebUrlFor(workId, "Gemini");
            return target == null ? "此工作尚未绑定 Gemini 对话。" : GeminiTabLease.Inspect(store, target);
        }

        internal bool ReclaimGeminiProcessLock(string workId)
        {
            var target = Coordination.WebUrlFor(workId, "Gemini");
            return target != null && GeminiTabLease.Reclaim(store, target);
        }
        public event EventHandler Changed;

        public WorkSummary Read(DateTime date) { return store.Read(date); }

        internal void SetWorkPinned(string workId, bool pinned)
        {
            Pins.Set(workId, pinned);
            NotifyIfChanged();
        }

        internal string BadgeRevision(DateTime today)
        {
            return today.Ticks + "|" + store.Revision() + "|" + Dispatch.RequestRevision() + "|" + Coordination.Revision() + "|" + PendingInbox.Revision(store.DirectoryPath) + "|" + pendingExpiryRevision;
        }

        internal void RefreshConversationActivity()
        {
            string current = Dispatch.RequestRevision() + "|" + Coordination.Revision();
            if (current == activityRevision) return;

            var active = new HashSet<string>(Coordination.ActiveWorkIds(), StringComparer.Ordinal);
            var buddyReceipts = new Dictionary<Tuple<string, string, string>, RequestItem>();
            foreach (var request in Dispatch.Read())
            {
                if (request.Destination == WorkBuddyHistory.Provider)
                {
                    var key = Tuple.Create(request.WorkId, request.Target, SharedConversation.RecordedThreadRoot(request.SharedWorkContext));
                    RequestItem previous;
                    if (!buddyReceipts.TryGetValue(key, out previous) ||
                        String.CompareOrdinal(request.CreatedAt, previous.CreatedAt) > 0) buddyReceipts[key] = request;
                }
                bool web = request.Destination == "Gemini" || request.Destination == "DeepSeek";
                if (request.WorkId != null && (request.State == "已转交" || (!web && request.State == "处理中")))
                    active.Add(request.WorkId);
            }
            activeWorkIds = active;
            workBuddyReceipts = buddyReceipts;
            activityRevision = current;
        }

        internal RequestItem LatestWorkBuddyReceipt(string workId, string target, string root)
        {
            RequestItem request;
            return workBuddyReceipts.TryGetValue(Tuple.Create(workId, target, root), out request) ? request : null;
        }

        internal bool IsWorkConversationActive(string workId) { return activeWorkIds.Contains(workId); }

        internal DotWorkbenchWork DotWork(WorkEvent item, out string checkedAt)
        {
            string current = DotWorkbench.Revision(DataDirectory);
            if (current != dotRevision)
            {
                var report = DotWorkbench.Read(DataDirectory);
                if (report != null || current == null)
                {
                    dotWorks = report == null ? new Dictionary<string, DotWorkbenchWork>(StringComparer.Ordinal) :
                        report.Works.Where(row => row != null && !String.IsNullOrEmpty(row.WorkId))
                            .GroupBy(row => row.WorkId, StringComparer.Ordinal).Where(group => group.Count() == 1)
                            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
                    dotCheckedAt = report == null ? null : report.CheckedAt;
                    dotRevision = current;
                }
            }
            checkedAt = null;
            DotWorkbenchWork snapshot;
            if (!dotWorks.TryGetValue(item.WorkId, out snapshot) || snapshot.EventId != item.EventId) return null;
            var contacts = WorkBindings.Describe(Coordination.Route(), item).Contacts;
            var codex = contacts.Single(contact => contact.Agent == "Codex");
            var gemini = contacts.Single(contact => contact.Agent == "Gemini");
            if (snapshot.CodexTarget != (codex.Dedicated ? codex.Target : null) ||
                snapshot.GeminiTarget != (gemini.Dedicated ? gemini.Target : null)) return null;
            checkedAt = dotCheckedAt;
            return snapshot;
        }

        internal CodexOutputProjection WorkbenchOutputs(WorkEvent item, IList<WorkEvent> history)
        {
            string checkedAt;
            var snapshot = DotWork(item, out checkedAt);
            if (snapshot == null) return AttachDotDocuments(Conversation.CodexOutputs(item.WorkId, history), history);
            var projection = new CodexOutputProjection { WorkId = item.WorkId, State = snapshot.CodexState,
                DotCheckedAt = checkedAt, DotWork = snapshot };
            if (snapshot.Documents == null) return AttachDotDocuments(projection, history);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in snapshot.Documents)
            {
                if (node == null || String.IsNullOrEmpty(node.ReplyId) || node.Artifacts == null || node.Available == null ||
                    node.Artifacts.Length != node.Available.Length || node.Artifacts.Any(file => file == null || String.IsNullOrEmpty(file.Path)) ||
                    !seen.Add(node.ReplyId)) continue;
                projection.Replies.Add(new ConversationMessage { Id = node.ReplyId, Author = "Codex", RecordedAt = node.RecordedAt,
                    ObservedOnly = node.ObservedOnly, Text = node.Summary, CodexArtifacts = node.Artifacts,
                    ArtifactRequirement = node.Requirement, ArtifactStageEventId = node.StageEventId });
            }
            return AttachDotDocuments(projection, history);
        }

        private CodexOutputProjection AttachDotDocuments(CodexOutputProjection projection, IList<WorkEvent> history)
        {
            Conversation.AppendDotDocuments(projection, history);
            return projection;
        }

        internal bool HasUnreadWorkResult(string workId, IList<WorkEvent> history)
        {
            var review = Conversation.GeminiFirstState(workId);
            if (review.Facts.Count > review.ReadFactCount) return true;
            var read = ReadReceipts.Read(workId);
            if (ReadReceipts.WorkResults(history).Any(key => !read.Contains(key))) return true;
            string latest = Dispatch.Revision() + "|" + Coordination.Revision() + "|" + Conversation.Revision();
            if (resultRevision != latest)
            {
                resultReplies.Clear();
                resultRevision = latest;
            }
            List<string[]> replies;
            if (!resultReplies.TryGetValue(workId, out replies))
            {
                Dictionary<string, ConversationMessage> originals;
                Conversation.Threads(workId, out originals, saveReplyFiles: false);
                replies = WorkReadReceipts.ReplyKeys(originals).Where(pair => (pair.Key.Result != null || pair.Key.Native) &&
                    ReadReceipts.IsAfterBaseline(pair.Key))
                    .Select(pair => pair.Value).ToList();
                resultReplies.Add(workId, replies);
            }
            return replies.Any(keys => !keys.Any(read.Contains));
        }

        private DateTimeOffset? nextPendingExpiry;
        private long pendingExpiryRevision;

        internal HandoffCounts CountHandoffAlerts()
        {
            var root = store.DirectoryPath;
            var cutoff = PendingInbox.Read(root);
            var now = DateTimeOffset.Now;
            var minutes = PendingInbox.ExpiryMinutes(root);
            var dismissed = PendingInbox.Dismissed(root);
            var requests = Dispatch.Read().Where(item => PendingInbox.Visible(cutoff, now, minutes, dismissed,
                PendingInbox.RowKey(item, null), item.CreatedAt)).ToList();
            var verified = new HashSet<string>(Dispatch.VerifiedGeminiFeedback(requests.Where(r => r.State == "待验收")).Keys, StringComparer.Ordinal);
            var pending = requests.Where(item => PendingInbox.RequestActionState(item, verified) != null).ToList();
            var tickets = Coordination.Read().Where(item => SidebarAlerts.CoordinationHandoffState(item) != null &&
                PendingInbox.Visible(cutoff, now, minutes, dismissed, PendingInbox.RowKey(item.Request, item), item.Events[0].RecordedAt)).ToList();
            nextPendingExpiry = pending.Select(item => PendingInbox.Expiration(item.CreatedAt, minutes))
                .Concat(tickets.Select(item => PendingInbox.Expiration(item.Events[0].RecordedAt, minutes)))
                .Where(t => t.HasValue).OrderBy(t => t).FirstOrDefault();
            var alerts = pending.Select(item => SidebarAlerts.Request(item.State)).Concat(tickets.Select(item => SidebarAlerts.Coordination(item)));
            return new HandoffCounts(alerts.Count(color => color == AlertColor.Red), alerts.Count(color => color == AlertColor.Yellow));
        }

        public WorkEvent Save(WorkEvent draft)
        {
            var result = store.Save(draft);
            NotifyIfChanged();
            return result;
        }

        internal bool ClearBlocker(WorkEvent expected)
        {
            bool cleared;
            store.ClearBlocker(expected.WorkId, expected.EventId, expected.Blocker, out cleared);
            NotifyIfChanged();
            return cleared;
        }

        public ImportResult Import(string path)
        {
            var result = store.Import(path);
            NotifyIfChanged();
            return result;
        }

        private void OnTick(object sender, EventArgs args)
        {
            if (nextPendingExpiry.HasValue && DateTimeOffset.Now >= nextPendingExpiry.Value)
            {
                nextPendingExpiry = null;
                pendingExpiryRevision++;
            }
            CheckForChanges(fromPolling: true);
        }

        private void NotifyIfChanged() { CheckForChanges(fromPolling: false); }

        private void CheckForChanges(bool fromPolling)
        {
            string current;
            try { current = ReadRevision(); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            var now = Today;
            if (current == revision && now == date) return;
            revision = current;
            date = now;
            var changed = Changed;
            if (changed != null) changed(this, new WorkbenchChangedEventArgs(fromPolling));
        }

        private string ReadRevision() { return store.Revision() + "|" + Dispatch.Revision() + "|" + Coordination.Revision() + "|" + Coordination.WorkSetupRevision() + "|" + GeminiBinding.Revision() + "|" + Gemini.VisualRevision() + "|" + DeepSeek.VisualRevision() + "|" + Conversation.Revision() + "|" + Pins.Revision() + "|" + ReadReceipts.Revision() + "|" + ArtifactTitle.Revision(store.DirectoryPath) + "|" + DotWorkbench.Revision(store.DirectoryPath) + "|" + PendingInbox.Revision(store.DirectoryPath) + "|" + pendingExpiryRevision + "|" + DispatchQueue.DotDocumentsRevision(store.DirectoryPath); }

        public void Dispose()
        {
            timer.Stop();
            timer.Tick -= OnTick;
        }
    }

    internal sealed class WorkbenchChangedEventArgs : EventArgs
    {
        internal readonly bool FromPolling;
        internal WorkbenchChangedEventArgs(bool fromPolling) { FromPolling = fromPolling; }
    }

    internal enum AlertColor { None, Red, Yellow }

    internal static class SidebarAlerts
    {
        internal static string WorkStatus(AlertColor color) { return color == AlertColor.Red ? "受阻" : "待确认"; }

        internal static string RequestHandoffState(RequestItem item)
        {
            switch (item.State)
            {
                case "受阻": return "受阻";
                case "待转交": return "未接手";
                case "待验收": return "待确认";
                default: return null;
            }
        }

        internal static AlertColor Request(string state)
        {
            if (state == "受阻") return AlertColor.Red;
            return state == "待转交" || state == "待验收" ? AlertColor.Yellow : AlertColor.None;
        }

        internal static string CoordinationHandoffState(CoordinationTicket ticket)
        {
            if (ticket.Latest.Note != null && ticket.NeedsUserAnswer) return "待确认";
            switch (ticket.Latest.Status)
            {
                case DailyWorkDesk.Coordination.Unknown: return "待核对";
                case DailyWorkDesk.Coordination.AssistantBlocked: return "受阻";
                case DailyWorkDesk.Coordination.Pending:
                case DailyWorkDesk.Coordination.Sending:
                case DailyWorkDesk.Coordination.Queued: return "未接手";
                default: return null;
            }
        }

        internal static AlertColor Coordination(CoordinationTicket ticket)
        {
            string state = CoordinationHandoffState(ticket);
            if (state == "受阻" || state == "待核对") return AlertColor.Red;
            return state == null ? AlertColor.None : AlertColor.Yellow;
        }
    }

    internal sealed class HandoffCounts
    {
        internal readonly int Red, Yellow;

        internal HandoffCounts(int red, int yellow)
        {
            Red = red;
            Yellow = yellow;
        }
    }
}
