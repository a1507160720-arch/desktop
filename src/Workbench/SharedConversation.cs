using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    public sealed class ConversationMessage
    {
        internal string WorkBuddyEffectiveModel, WorkBuddyRequestId;
        internal WorkBuddyFailure WorkBuddyFailure;
        internal bool WorkBuddyInterleavedReply;
        public string Id { get; set; }
        public string Author { get; set; }
        public string Thread { get; set; }
        public string RecordedAt { get; set; }
        public string Text { get; set; }
        public string Source { get; set; }
        public string[] Files { get; set; }
        public string[] AttachmentNames { get; set; }
        public string[] LocalGeminiFiles { get; set; }
        public GeminiGeneratedArtifact[] GeminiGeneratedArtifacts { get; set; }
        public bool GeminiArtifactNeedsOriginal { get; set; }
        public string[] GeminiPendingFiles { get; set; }
        public int GeminiOriginalImageCount { get; set; }
        public int ImageCount { get; set; }
        public CodexArtifact[] CodexArtifacts { get; set; }
        internal string NativeTurnStart, NativeTurnInput, ComposerText;
        internal string ArtifactStage, ArtifactStageEventId, ArtifactRequirement;
        public string Markdown { get; set; }
        public string ReplyFile { get; set; }
        public string ReferenceId { get; set; }
        public string QuestionId { get; set; }
        public string ThreadRootId { get; set; }
        public string DelegatedBy { get; set; }
        public bool ObservedOnly { get; set; }
        public bool VerifiedCodexReply { get; set; }
        public bool VerifiedGeminiReply { get; set; }
        public bool VerifiedUploadUser { get; set; }
        public int? ReceiptOrdinal { get; set; }

        internal bool Native;
        internal string ReceiptedQuestionId, NativeSummaryParent, CodexSummaryAlias, LegacyDotSummary;
        internal string ClaimedGeminiNativeId;
        internal bool HasReceiptedCopy;
        internal WorkEvent Result;
        internal string Recipient;
        internal string DeliveryState;
        internal string DeliveryDetail;
        internal bool Delivered;
        internal string DelegationParentId;
        internal bool SidecarTurn, ListenerNotice;
        internal bool WorkBuddyDesignReview, WorkBuddyGenerating;
        internal string WorkBuddyAssignmentAuthor;
        internal bool IsWorkBuddyGeminiUpload { get { return Author == "用户" && SidecarTurn && DelegatedBy == WorkBuddyHistory.Provider; } }
        internal bool IsCodexGeminiReturn { get { return Author == "用户" && !IsWorkBuddyGeminiUpload && (SidecarTurn || DelegatedBy == "Codex"); } }
        internal List<string> SidecarAfter;
        internal string[] DisplayFiles;
        internal int TimelineIndex;
        internal bool GeminiHistoryTail;
    }

    internal sealed class ConversationThread
    {
        internal ConversationMessage Question;
        internal int Number;
        internal readonly List<ConversationMessage> Followups = new List<ConversationMessage>();
        internal readonly List<ConversationMessage> Replies = new List<ConversationMessage>();

        internal bool WorkBuddyGenerating
        {
            get { return (Question != null && Question.WorkBuddyGenerating) || Followups.Any(row => row.WorkBuddyGenerating); }
        }

        internal bool HasReplyFrom(string model)
        {
            return Replies.Any(reply => reply.Author == model) || (model == "Codex" &&
                ((Question != null && Question.SidecarTurn) || Followups.Any(message => message.SidecarTurn)));
        }

        internal bool GeminiDiscussion
        {
            get { return Question != null &&
                (Question.Recipient == "Gemini" || (Question.Thread ?? "").StartsWith("https://gemini.google.com/", StringComparison.OrdinalIgnoreCase)); }
        }

        internal List<ConversationMessage> DiscussionOrder()
        {
            var pending = Followups.Concat(Replies).OrderBy(m => {
                DateTimeOffset stamp;
                return SharedConversation.TryBeijingTime(m.RecordedAt, out stamp) ? stamp : DateTimeOffset.MaxValue;
            }).ThenBy(m => m.TimelineIndex).ToList();
            var ids = new HashSet<string>(pending.Select(m => m.Id));
            var result = new List<ConversationMessage>();
            while (pending.Count > 0)
            {
                var next = pending.FirstOrDefault(m => !ids.Contains(m.QuestionId) && !ids.Contains(m.ThreadRootId) &&
                    !ids.Contains(m.DelegationParentId) &&
                    (m.SidecarAfter == null || !m.SidecarAfter.Any(ids.Contains))) ?? pending[0];
                pending.Remove(next);
                ids.Remove(next.Id);
                result.Add(next);
            }
            return result;
        }

        internal IEnumerable<ConversationMessage> PrimaryReplies()
        {
            if (GeminiDiscussion) return Replies;
            var proxyIds = new HashSet<string>(Followups.Where(message => message.DelegatedBy != null).Select(message => message.Id));
            return Replies.Where(reply => !proxyIds.Contains(reply.QuestionId));
        }
    }

    public sealed class ConversationSource
    {
        public bool NeedsGeminiRestore { get; set; }
        public bool ObservationOnly { get; set; }
        public bool ComposerOnly { get; set; }
        public bool ReceiptCheckDue { get; set; }
        public bool ReceiptHistorySafe { get; set; }
        public int? ReceiptUnsafeThrough { get; set; }
        public bool HistoryTailSafe { get; set; }
        public bool DailyBackup { get; set; }
        public string CommandStatus { get; set; }
        public DailyGeminiTabHealth DailyTabHealth { get; set; }
        public GeminiUploadObservation UploadObservation { get; set; }
        public string DirectQuestion { get; set; }
        public string DirectAnswer { get; set; }
        public string DirectAnswerId { get; set; }
        public string Thread { get; set; }
        public string State { get; set; }
        public string ObservedAt { get; set; }
        public string Compact { get; set; }
        public string VerifiedCodexState { get; set; }
        public string WorkBuddyAssignmentsSince { get; set; }
        public bool WorkBuddyDirectoryAligned { get; set; }
        public string WorkBuddyGeneratingQuestionId { get; set; }
        public List<ConversationMessage> Messages { get; set; }
    }

    public sealed class ConversationPolicy
    {
        public string[] AuthorizedTargets { get; set; }
        public string GeminiDailyChromeUrl { get; set; }
        public string GeminiDedicatedChromeUrl { get; set; }
        public Dictionary<string, string> StartAt { get; set; }
    }

    public sealed class ConversationDisagreement
    {
        public string Left { get; set; }
        public string Right { get; set; }
        public string Label { get; set; }
        public string Evidence { get; set; }
    }

    internal sealed class ConversationPlan
    {
        internal string Recipient, Context, Topic, ReferenceProvider, WaitReason;
        internal string GeminiReplyRoot, GeminiReplyTarget;
        internal List<ConversationMessage> Candidates = new List<ConversationMessage>();
        internal List<RequestFileDraft> Attachments = new List<RequestFileDraft>();
    }

    internal sealed partial class SharedConversation
    {
        internal const string Envelope = "共享对话问答";
        private const string ThreadRootHeader = Envelope + "\n回复串：";
        private const string BodyOnlyHeader = Envelope + "\n仅本轮原文";
        private const string WorkBuddyDesignReviewGrantHeader = "\nWorkBuddy 设计复核授权：";
        private static readonly Regex WorkBuddyDesignReviewContextPattern = new Regex(
            @"\A" + Regex.Escape(ThreadRootHeader) + @"[A-Za-z0-9+/_:=-]{1,160}" +
            Regex.Escape(WorkBuddyDesignReviewGrantHeader) + @"([0-9a-f]{32})\z");
        internal const long FileBudget = 20 * 1024 * 1024;
        private static readonly string[] Agents = { "Codex", "Gemini", "DeepSeek" };
        private static readonly Regex Reference = new Regex(@"(?:参考|根据|对照|接着|按)(?:\s|刚才|上次|之前|先前|已经发的|最新的|刚刚|上一条|这个)*(Codex|Gemini|DeepSeek)(?:\s*的)?\s*([^，。！？、；\r\n]{0,32})", RegexOptions.IgnoreCase);
        private static readonly Regex Speaker = new Regex(@"(?:^|[，。；\s])(?:请|让|叫|问|交给|换成|换)\s*(Codex|Gemini|DeepSeek)(?=$|[\s：:，请来回答帮解复试说评核用参根按照])", RegexOptions.IgnoreCase);
        private static readonly Regex ExactQuote = new Regex(@"[「“](?<q>[^」”]{1,1000})[」”]");
        private readonly WorkStore store;
        private readonly Coordination coordination;
        private readonly DispatchQueue dispatch;
        private readonly string folder;

        internal SharedConversation(WorkStore store, Coordination coordination, DispatchQueue dispatch)
        {
            this.store = store;
            this.coordination = coordination;
            this.dispatch = dispatch;
            folder = Path.Combine(store.DirectoryPath, "shared-conversations");
        }

        internal WorkEvent Work(string id)
        {
            var item = store.Read(WorkStore.Now.Date).Work.SingleOrDefault(x => x.WorkId == id);
            if (item == null) throw new InvalidDataException("找不到共享对话的工作。");
            return item;
        }

        internal string Register(WorkEvent item, ConversationPlan plan, string body, string title,
            IList<RequestFileDraft> files, string expectedTarget, string groupKey = null)
        {
            if (plan.GeminiReplyTarget != null)
            {
                if (plan.Recipient != "Gemini" || plan.Context != null || expectedTarget != plan.GeminiReplyTarget)
                    throw new InvalidDataException("Gemini 原对话绑定已变化。");
                return new WebRelay(store, dispatch, coordination).PublishGeminiReply(item.WorkId, title, body,
                    files, plan.GeminiReplyRoot, expectedTarget, groupKey).Id;
            }
            if (plan.WaitReason != null || plan.Candidates.Count > 1 || !IsShared(plan.Context))
                throw new InvalidDataException("共享对话仍需要等待或核对引用。");
            if (plan.Recipient == DispatchQueue.DotDestination && RecordedThreadRoot(plan.Context) != null)
                return dispatch.Publish(DispatchQueue.DotDestination, null, title, body, item.WorkId, files, sharedWorkContext: plan.Context).Id;
            var route = Binding(item.WorkId).Contacts.Single(c => c.Agent == plan.Recipient);
            if (!CanCollect(item.WorkId, route) || route.Target != expectedTarget)
                throw new InvalidDataException("共享对话的绑定已变更。");
            if (plan.Recipient == "Codex")
            {
                var mode = GeminiFirstState(item.WorkId);
                if (mode.Enabled && !mode.Sidecar)
                    throw new InvalidDataException("此工作使用 Gemini 优先流程；请在协作面板批准具体方案后交给执行 Codex。");
                return coordination.RegisterSharedAssistant(item.WorkId, title, body, files, plan.Context, expectedTarget).Id;
            }
            return new WebRelay(store, dispatch, coordination, plan.Recipient).PublishBodyOnly(item.WorkId, title, body,
                files.Where(file => !plan.Attachments.Any(inherited => ReferenceEquals(file, inherited) ||
                    (inherited.SourcePath != null && String.Equals(file.SourcePath, inherited.SourcePath, StringComparison.OrdinalIgnoreCase)))).ToArray(),
                RecordedThreadRoot(plan.Context), RecordedReference(plan.Context), expectedTarget, groupKey).Id;
        }

        internal static ConversationPlan BodyOnlyWebPlan(string recipient, string rootId)
        {
            return new ConversationPlan { Recipient = recipient, Context = BodyOnlyContext(rootId, null) };
        }

        internal static string BodyOnlyContext(string rootId, string referenceId)
        {
            return BodyOnlyHeader + (rootId == null ? "" : "\n回复串：" + rootId) +
                (referenceId == null ? "" : "\n引用消息编号：" + referenceId);
        }

        internal static string WorkBuddyDesignReviewContext(string rootId, string grant)
        {
            return ThreadRootHeader + rootId + WorkBuddyDesignReviewGrantHeader + grant;
        }

        internal static string WorkBuddyDesignReviewGrant(string context)
        {
            if (context == null) return null;
            var match = WorkBuddyDesignReviewContextPattern.Match(context);
            return match.Success ? match.Groups[1].Value : null;
        }

        internal static bool IsBodyOnly(string context)
        {
            return context != null && context.StartsWith(BodyOnlyHeader, StringComparison.Ordinal) &&
                Regex.IsMatch(context.Substring(BodyOnlyHeader.Length),
                    @"\A(?:\n回复串：[A-Za-z0-9+/_:=-]{1,160})?(?:\n引用消息编号：[A-Za-z0-9+/_:=-]{1,160})?\z");
        }

        internal object Notify(string id, string recipient)
        {
            if (recipient == "Codex") return coordination.Notify(id);
            return new WebRelay(store, dispatch, coordination, recipient).Notify(id);
        }

        internal string GeminiDiscussionTarget(string workId)
        {
            var contact = Binding(workId).Contacts.Single(c => c.Agent == "Gemini");
            return CanCollect(workId, contact) ? contact.Target : null;
        }

        internal ConversationPlan GeminiDirectPlan(string workId, string rootId, string body, string recipient,
            bool useBoundHistory = false)
        {
            if (recipient != "Gemini" || (!useBoundHistory && Reference.Matches(body ?? "").Cast<Match>().Any(m =>
                !String.Equals(m.Groups[1].Value, "Gemini", StringComparison.OrdinalIgnoreCase)))) return null;
            var target = useBoundHistory ? GeminiDiscussionTarget(workId) : GeminiFirstBoundUrlForSettings(workId);
            return target == null ? null : new ConversationPlan { Recipient = recipient, GeminiReplyRoot = rootId, GeminiReplyTarget = target };
        }

        internal ConversationPlan PlanThreadReply(WorkEvent item, string rootId, string body, string recipient,
            bool useBoundHistory = false)
        {
            Dictionary<string, ConversationMessage> originals;
            var threads = Threads(item.WorkId, out originals);
            ConversationMessage root;
            if (!originals.TryGetValue(rootId, out root)) throw new InvalidDataException("这条留言已不可用。");
            root = originals[ResolveThreadRoot(root, originals)];
            var selected = threads.FirstOrDefault(thread => thread.Question == root);
            if (selected == null) throw new InvalidDataException("这条留言已不可用。");

            var direct = GeminiDirectPlan(item.WorkId, root.Id, body, recipient, useBoundHistory);
            if (direct != null) return direct;
            if (useBoundHistory && recipient == "DeepSeek") return BodyOnlyWebPlan(recipient, root.Id);

            var text = new StringBuilder(ThreadRootHeader).Append(root.Id)
                .Append("\n工作：").Append(item.Title)
                .Append("\n请接着同一条留言回答本轮追问。")
                .Append("\n原留言：").Append(ThreadExcerpt(root.Text, body, 680));
            var delegatedPrompts = new HashSet<string>(selected.Followups.Where(row => row.DelegatedBy != null).Select(row => row.Id));
            foreach (var message in selected.Followups.Concat(selected.Replies).OrderBy(m => ParseTime(m.RecordedAt))
                .Reverse().Take(7).Reverse())
            {
                bool delegated = message.DelegatedBy != null;
                text.Append("\n").Append(delegated ? "Codex 代发给 Gemini" : message.Author).Append("：")
                    .Append(delegated || delegatedPrompts.Contains(message.QuestionId)
                        ? Summarize(message.Text, body, 360) : ThreadExcerpt(message.Text, body, 360));
            }
            return new ConversationPlan { Recipient = recipient, Context = Abbreviate(text.ToString(), Coordination.SharedWorkContextLimit) };
        }

        private static string ThreadExcerpt(string text, string query, int limit)
        {
            return text.Length <= limit ? text : Summarize(text, query, limit);
        }

        internal string Revision()
        {
            var info = new FileInfo(Path.Combine(folder, "revision"));
            return info.Exists ? info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) : "";
        }

        private string WorkFolder(string workId)
        {
            if (workId == null || !Regex.IsMatch(workId, @"\A[a-z0-9][a-z0-9._-]{0,119}\z") || workId == "." || workId == "..")
                throw new InvalidDataException("共享对话需要有效的工作编号。");
            return Path.Combine(folder, workId);
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue, RecursionLimit = 40 };
        }

        private static T Read<T>(string path) where T : class
        {
            var content = ReadSnapshot(path);
            return content == null ? null : Serializer().Deserialize<T>(content);
        }

        internal static string ReadSnapshot(string path)
        {
            return RetrySharingViolation(() => {
                try
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                        return reader.ReadToEnd();
                }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
            });
        }

        internal static T RetrySharingViolation<T>(Func<T> operation)
        {
            for (int delay = 25; ; delay *= 2)
            {
                try { return operation(); }
                catch (IOException error)
                {
                    if (delay > 800 ||
                        (error.HResult != unchecked((int)0x80070020) && error.HResult != unchecked((int)0x80070021))) throw;
                    Thread.Sleep(delay);
                }
            }
        }

        private void Write<T>(string path, T value, bool notifyConversation = true)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string content = Serializer().Serialize(value);
            if (ReadSnapshot(path) == content) return;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, content, new UTF8Encoding(false));
                RetrySharingViolation(() => {
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                    return true;
                });
                if (notifyConversation) MarkRevision();
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal void MarkRevision()
        {
            Directory.CreateDirectory(folder);
            RetrySharingViolation(() => {
                using (var handle = new FileStream(Path.Combine(folder, "revision"), FileMode.OpenOrCreate,
                    FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    handle.WriteByte(1);
                return true;
            });
        }

        internal WorkContactReport Binding(string id)
        {
            return WorkBindings.Describe(coordination.Route(), Work(id));
        }

        internal static bool IsShared(string context)
        {
            return context != null && context.StartsWith(Envelope + "\n", StringComparison.Ordinal);
        }

        internal static bool IsAgent(string provider) { return Agents.Contains(provider); }
        internal static bool IsHistoryAgent(string provider) { return IsAgent(provider) || provider == "WorkBuddy"; }

        private static string Normalize(string text)
        {
            return Agents.FirstOrDefault(x => String.Equals(x, text, StringComparison.OrdinalIgnoreCase));
        }

        internal void EnableBackground() { ConversationWorker.Enable(store); }

        internal List<ConversationDisagreement> Disputes(string id)
        {
            return Read<List<ConversationDisagreement>>(Path.Combine(WorkFolder(id), "disagreements.json")) ??
                new List<ConversationDisagreement>();
        }

        internal void RegisterDisagreement(string id, string left, string right, string label, string evidence)
        {
            Binding(id);
            var timeline = Timeline(id);
            var a = timeline.FirstOrDefault(x => x.Id == left);
            var b = timeline.FirstOrDefault(x => x.Id == right);
            if (a == null || b == null || !IsAgent(a.Author) || !IsAgent(b.Author) || a.Author == b.Author ||
                String.IsNullOrWhiteSpace(label) || String.IsNullOrWhiteSpace(evidence))
                throw new InvalidDataException("请提供同一工作中两条不同模型的实际回复和分歧依据。");
            WithLock(id, () => {
                var items = Disputes(id);
                items.RemoveAll(x => (x.Left == left && x.Right == right) || (x.Left == right && x.Right == left));
                items.Insert(0, new ConversationDisagreement { Left = left, Right = right,
                    Label = Abbreviate(label.Trim(), 85), Evidence = Abbreviate(evidence.Trim(), 1400) });
                Write(Path.Combine(WorkFolder(id), "disagreements.json"), items);
            });
        }

        internal void RegisterExplicitDisagreement(string workId, string context, string resultId, string result)
        {
            string referenced = RecordedReference(context);
            if (workId == null || referenced == null || String.IsNullOrWhiteSpace(result)) return;
            var finding = Regex.Match(result, @"(?m)^\s*(?:[-*]\s*)?(?:\*\*)?分歧[：:]\s*(?:\*\*)?(?<line>[^\r\n]{3,400})");
            if (!finding.Success) return;
            string label = finding.Groups["line"].Value.Trim();
            if (Regex.IsMatch(label, @"^(无|暂无|未发现|没有|一致|同意)")) return;
            var timeline = Timeline(workId);
            var original = timeline.FirstOrDefault(x => x.Id == referenced);
            var returned = timeline.FirstOrDefault(x => x.Id == resultId);
            if (original == null || returned == null || !IsAgent(original.Author) || original.Author == returned.Author) return;
            RegisterDisagreement(workId, original.Id, returned.Id, label,
                original.Author + " 要点：" + Summarize(original.Text, label, 400) + "\n" +
                returned.Author + " 依据：" + Summarize(returned.Text, label, 420));
        }

        internal ConversationPolicy Policy(string id)
        {
            string path = Path.Combine(WorkFolder(id), "policy.json");
            try
            {
                return ModelSettings.RetrySharingViolation(() => {
                    using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(file, Encoding.UTF8))
                    {
                        var policy = Serializer().Deserialize<ConversationPolicy>(reader.ReadToEnd());
                        if (policy == null) throw new InvalidDataException("工作共享对话设置无效。");
                        return policy;
                    }
                });
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            return new ConversationPolicy { AuthorizedTargets = new string[0], StartAt = new Dictionary<string, string>() };
        }

        internal bool PrefersDailyGemini(string id, string target)
        {
            if (store.IsDemo || target == null) return false;
            if (coordination.WebUrlFor(id,"Gemini") != target)
            {
                if (BotRoutes.Find(id,"Gemini",target) == null || coordination.RequiresManagedGeminiControl(id)) return false;
                return ReadGeminiBrowserOverride(id,coordination.WebUrlFor(id,"Gemini") ?? target)
                    ?? ModelSettings.Read(store.DirectoryPath).DefaultDailyGemini;
            }
            return ReadGeminiBrowserOverride(id, target) ?? ModelSettings.Read(store.DirectoryPath).DefaultDailyGemini;
        }

        internal bool? GeminiBrowserRouteOverride(string id, string target)
        {
            if (store.IsDemo || target == null || coordination.WebUrlFor(id, "Gemini") != target) return null;
            return ReadGeminiBrowserOverride(id, target);
        }

        private bool? ReadGeminiBrowserOverride(string id, string target)
        {
            var policy = Policy(id);
            if (policy.GeminiDedicatedChromeUrl == target) return false;
            if (policy.GeminiDailyChromeUrl == target) return true;
            return null;
        }

        internal string SetGeminiBrowserRoute(string id, bool? preferDaily)
        {
            if (store.IsDemo) throw new InvalidDataException("演示工作不能切换实际浏览器。");
            if (coordination.RequiresManagedGeminiControl(id) && preferDaily != false)
                throw new InvalidDataException("该工作已要求专用后台控制，请先关闭该要求再变更浏览器通道。");
            string target = coordination.WebUrlFor(id, "Gemini");
            if (target == null || target != Coordination.NormalizeWebUrl("Gemini", target))
                throw new InvalidDataException("该工作没有可核对的 Gemini 绑定原对话。");
            var owner = Guid.NewGuid().ToString("D");
            var until = DateTime.UtcNow.AddSeconds(8);
            bool acquired = false;
            do
            {
                var lease = GeminiTabLease.Run(store, target, owner, false, processScoped: true,
                    purpose: "切换工作浏览器配置", daily: PrefersDailyGemini(id, target), logRefusal: false);
                acquired = lease.Allowed;
                if (!acquired) Thread.Sleep(200);
            } while (!acquired && DateTime.UtcNow < until);
            if (!acquired) throw new InvalidDataException("原对话操作完成后可切换浏览器。" +
                GeminiTabLease.Inspect(store, target, PrefersDailyGemini(id, target)));
            try
            {
                WithLock(id, () => {
                    if (coordination.WebUrlFor(id, "Gemini") != target)
                        throw new InvalidDataException("绑定原对话已变化，请重新核对。");
                    var policy = Policy(id);
                    policy.GeminiDailyChromeUrl = preferDaily == true ? target : null;
                    policy.GeminiDedicatedChromeUrl = preferDaily == false ? target : null;
                    ModelSettings.RetrySharingViolation(() => {
                        Write(Path.Combine(WorkFolder(id), "policy.json"), policy);
                        return true;
                    });
                });
            }
            finally { GeminiTabLease.Run(store, target, owner, true); }
            return target;
        }

        internal void Authorize(string id)
        {
            var contacts = Binding(id);
            WithLock(id, () => {
                var policy = Policy(id);
                policy.AuthorizedTargets = contacts.Contacts.Where(x => IsAgent(x.Agent) && x.Target != null &&
                    (x.Dedicated || policy.StartAt.ContainsKey(x.Agent + "|" + x.Target))).Select(x => x.Target).Distinct().ToArray();
                Write(Path.Combine(WorkFolder(id), "policy.json"), policy);
            });
        }

        internal bool IsAuthorized(string id, string target)
        {
            var policy = Policy(id);
            return target != null && (policy.AuthorizedTargets ?? new string[0]).Contains(target, StringComparer.Ordinal);
        }

        internal bool CanCollect(string id, WorkContact c)
        {
            if (c != null && c.Agent == "WorkBuddy") return c.Target != null && c.Dedicated;
            return c != null && c.Target != null && IsAgent(c.Agent) &&
                (c.Dedicated || (Policy(id).StartAt ?? new Dictionary<string, string>()).ContainsKey(c.Agent + "|" + c.Target));
        }

        internal const string GeminiReceiptSync = "按工作台回执同步";
        internal const string GeminiReplyWithoutAttachmentReceipt = "原页已有回复，本轮附件待核验";

        internal void UseGeminiReceipts(string id, string target)
        {
            if (!IsAuthorized(id, target)) return;
            var source = Source(id, "Gemini");
            if (source != null && source.Thread == target &&
                (source.State == GeminiReceiptSync || source.State == "已同步")) return;
            Ingest(id, "Gemini", new ConversationSource { Thread = target, State = GeminiReceiptSync });
        }

        internal void SetStart(string id, string provider, string checkpoint)
        {
            var c = Binding(id).Contacts.SingleOrDefault(item => item.Agent == provider);
            if (c == null || !IsHistoryAgent(provider) || c.Target == null || String.IsNullOrWhiteSpace(checkpoint) || checkpoint.Length > 200)
                throw new InvalidDataException("请先绑定模型，并填写起始消息的 ID 或一段唯一原文。");
            WithLock(id, () => {
                var policy = Policy(id);
                if (policy.StartAt == null) policy.StartAt = new Dictionary<string, string>();
                string key = provider + "|" + c.Target;
                string previous;
                if (policy.StartAt.TryGetValue(key, out previous) && previous == checkpoint.Trim()) return;
                policy.StartAt[key] = checkpoint.Trim();
                Write(Path.Combine(WorkFolder(id), "policy.json"), policy);
                Write(Path.Combine(WorkFolder(id), provider + ".json"), new ConversationSource {
                    Thread = c.Target, State = "等待从新起点归集", Messages = new List<ConversationMessage>() });
            });
        }

        internal ConversationSource Source(string id, string provider)
        {
            if (!IsHistoryAgent(provider)) throw new InvalidDataException("未知的对话模型。");
            return Read<ConversationSource>(Path.Combine(WorkFolder(id), provider + ".json"));
        }

        internal void Ingest(string id, string provider, ConversationSource incoming, bool verifiedCodexRollout = false,
            bool verifiedGeminiPage = false, bool scheduleGeminiSummary = true, bool verifiedWorkBuddyLog = false, bool verifiedDeepSeekPage = false,
            bool historyOnly = false)
        {
            var c = incoming == null ? null : ContactForTarget(id,provider,incoming.Thread);
            if (!CanCollect(id, c) || incoming == null || c.Target != incoming.Thread)
                throw new InvalidDataException("仅可归集此工作已确认范围的原生对话。");
            if (provider == "WorkBuddy" && (!verifiedWorkBuddyLog || (!incoming.WorkBuddyDirectoryAligned &&
                incoming.Messages != null && incoming.Messages.Count != 0)))
                throw new InvalidDataException("WorkBuddy 只接受工作目录已核验的本机原生对话记录。");
            WithLock(id, () => {
                var file = ConversationFile(id,provider,c.Target);
                bool primarySource = file == Path.Combine(WorkFolder(id),provider+".json");
                var source = Read<ConversationSource>(file);
                var previous = source != null && source.Thread == c.Target ? source.Messages ?? new List<ConversationMessage>() :
                    new List<ConversationMessage>();
                var snapshot = incoming.Messages ?? new List<ConversationMessage>();
                int first = 0;
                string anchor;
                if ((Policy(id).StartAt ?? new Dictionary<string, string>()).TryGetValue(provider + "|" + c.Target, out anchor))
                {
                    incoming.Compact = null;
                    first = snapshot.FindIndex(m => m != null && m.Id == anchor);
                    var matches = first < 0 ? snapshot.Select((message, i) => new { message, i })
                        .Where(x => x.message != null && x.message.Text != null && x.message.Text.Contains(anchor)).Take(2).ToList() : null;
                    if (matches != null && matches.Count == 1) first = matches[0].i;
                    if (first < 0)
                    {
                        if (incoming.State == "已同步")
                            incoming.State = matches != null && matches.Count > 1 ? "归集起点有歧义" : "等待指定的起始消息";
                        snapshot = new List<ConversationMessage>();
                    }
                    first = Math.Max(0, first);
                }
                var result = new List<ConversationMessage>(previous);
                var historyOrder = provider=="Gemini" && verifiedGeminiPage && incoming.HistoryTailSafe ?
                    snapshot.Skip(first).Where(m=>m!=null && !String.IsNullOrEmpty(m.Id))
                        .Select(m=>NativeId(provider,c.Target,m.Id)).ToArray() : null;
                var byId = previous.ToDictionary(m => m.Id, StringComparer.Ordinal);
                if (provider == "DeepSeek" && verifiedDeepSeekPage)
                {
                    // A webpage turn collected during the optimistic phase must not duplicate its
                    // prompt when the site's positive key appears on a later observation.
                    for (int i = first + 1; i < snapshot.Count; i++)
                    {
                        var reply = snapshot[i];
                        var prompt = snapshot[i - 1];
                        const string replyPrefix = "DeepSeek:DeepSeekPageRow:";
                        if (reply == null || prompt == null || prompt.Author != "用户" || reply.Author != provider ||
                            reply.QuestionId != prompt.Id || !(reply.Id ?? "").StartsWith(replyPrefix, StringComparison.Ordinal) ||
                            !(prompt.Id ?? "").StartsWith("用户:DeepSeekPageRow:", StringComparison.Ordinal))
                            continue;
                        string alias = "用户:DeepSeekTurnPrompt:" + reply.Id.Substring(replyPrefix.Length);
                        ConversationMessage storedAnswer, storedPrompt;
                        string aliasId = NativeId(provider, c.Target, alias);
                        if (!byId.TryGetValue(NativeId(provider, c.Target, reply.Id), out storedAnswer) ||
                            storedAnswer.QuestionId != aliasId || !byId.TryGetValue(aliasId, out storedPrompt) ||
                            storedPrompt.Text != prompt.Text) continue;
                        prompt.Id = alias;
                        reply.QuestionId = alias;
                    }
                }
                bool enriched = false;
                // WorkBuddy emits several assistant log rows per turn and the session can flip between
                // working/idle mid-answer, so the same question may arrive across several scans with
                // different Ids. Keep only the newest reply per question regardless of scan timing.
                if (provider == "WorkBuddy" && verifiedWorkBuddyLog && incoming.State != "生成中" &&
                    snapshot.Count > 0)
                {
                    var incomingQuestions = new HashSet<string>(snapshot
                        .Where(m => m != null && m.Author == provider && !String.IsNullOrEmpty(m.QuestionId))
                        .Select(m => NativeId(provider, c.Target, m.QuestionId)), StringComparer.Ordinal);
                    if (incomingQuestions.Count > 0)
                    {
                        var stale = result.Where(m => m != null && m.Author == provider &&
                            !String.IsNullOrEmpty(m.QuestionId) && incomingQuestions.Contains(m.QuestionId)).ToArray();
                        foreach (var old in stale) { result.Remove(old); byId.Remove(old.Id); enriched = true; }
                    }
                }
                string recentQuestion = null;
                string generatingQuestion = null;
                if (provider == WorkBuddyHistory.Provider && incoming.State == WorkBuddyHistory.Generating &&
                    incoming.WorkBuddyDirectoryAligned && !String.IsNullOrEmpty(incoming.WorkBuddyGeneratingQuestionId) &&
                    snapshot.Skip(first).Any(m => m != null && m.Author == "用户" && m.Id == incoming.WorkBuddyGeneratingQuestionId))
                    generatingQuestion = NativeId(provider, c.Target, incoming.WorkBuddyGeneratingQuestionId);
                bool afterPriorTail = false;
                var appended = new List<ConversationMessage>();
                foreach (var msg in snapshot.Skip(first))
                {
                    if (msg == null || String.IsNullOrWhiteSpace(msg.Id) || String.IsNullOrWhiteSpace(msg.Text) ||
                        msg.Text.Length > 1000000 || (msg.Author != "用户" && msg.Author != provider)) continue;
                    string messageId = NativeId(provider, c.Target, msg.Id);
                    bool question = msg.Author == "用户";
                    if (question) recentQuestion = messageId;
                    string parent = question ? null : (msg.QuestionId == null ? recentQuestion ?? "" :
                        msg.QuestionId.Length == 0 ? "" : NativeId(provider, c.Target, msg.QuestionId));
                    if (!String.IsNullOrEmpty(parent) && !byId.ContainsKey(parent)) parent = "";
                    string[] attachmentNames = question && (provider == "Gemini" || (provider == "DeepSeek" && verifiedDeepSeekPage))
                        ? WebAttachmentNames(msg.AttachmentNames) : null;
                    bool nativeGemini = verifiedGeminiPage && provider == "Gemini";
                    Guid buddyUserId;
                    bool verifiedUploadUser = question && (nativeGemini && IsGeminiUserNativeId(msg.Id) ||
                        verifiedWorkBuddyLog && provider == WorkBuddyHistory.Provider &&
                        msg.WorkBuddyRequestId == null && Guid.TryParseExact(msg.Id, "D", out buddyUserId));
                    bool verifiedGeminiReply = nativeGemini && !question && !String.IsNullOrEmpty(parent);
                    var generated = msg.GeminiGeneratedArtifacts;
                    msg.GeminiGeneratedArtifacts = null;
                    msg.GeminiArtifactNeedsOriginal = false;
                    msg.GeminiPendingFiles = null;
                    msg.LocalGeminiFiles = null;
                    bool captureGemini = verifiedGeminiReply && generated != null &&
                        Regex.IsMatch(msg.Id, @"\AGemini:r_[0-9a-fA-F]{8,64}\z") &&
                        Regex.IsMatch(msg.QuestionId ?? "", @"\A用户:[0-9a-fA-F]{8,64}\z");
                    string nativeMarkdown = !String.IsNullOrWhiteSpace(msg.Markdown) && msg.Markdown.Length <= ReplyMarkdown.BodyLimit
                        ? msg.Markdown : null;
                    bool verifiedReply = !question && provider == "Codex" && verifiedCodexRollout;
                    bool canCaptureArtifact = !question && parent.Length != 0 && !String.IsNullOrWhiteSpace(msg.NativeTurnInput) &&
                        verifiedCodexRollout && provider == "Codex" && ExclusiveCodexArtifactSource(c);
                    ConversationMessage stored;
                    if (byId.TryGetValue(messageId, out stored))
                    {
                        if (previous.Count != 0 && previous[previous.Count - 1].Id == messageId)
                            afterPriorTail = true;
                        if (nativeGemini && question && stored.Author == msg.Author && stored.Source == c.Target &&
                            Regex.IsMatch(msg.Id, @"\A用户:[a-fA-F0-9]{8,64}\z") &&
                            GeminiSpokenCopyMatches(stored.Text, msg.Text))
                        {
                            stored.Text = msg.Text;
                            enriched = true;
                        }
                        if (verifiedUploadUser && !stored.VerifiedUploadUser && stored.Author == "用户" &&
                            stored.Source == c.Target && stored.Text == msg.Text)
                        {
                            stored.VerifiedUploadUser = true;
                            enriched = true;
                        }
                        if (attachmentNames != null)
                        {
                            var before = stored.AttachmentNames ?? new string[0];
                            var merged = before.Concat(attachmentNames).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                            if (merged.Length != before.Length)
                            {
                                stored.AttachmentNames = merged;
                                enriched = true;
                            }
                            if (msg.ImageCount > stored.ImageCount)
                            {
                                stored.ImageCount = msg.ImageCount;
                                enriched = true;
                            }
                        }
                        if (!question && stored.QuestionId != parent &&
                            (stored.QuestionId == null || (stored.QuestionId.Length == 0 && parent.Length != 0)))
                        {
                            stored.QuestionId = parent;
                            enriched = true;
                        }
                        DateTimeOffset nativeStamp, storedStamp;
                        if (verifiedReply && !stored.VerifiedCodexReply && parent.Length != 0 && stored.QuestionId == parent &&
                            stored.Text == msg.Text && !stored.ObservedOnly && TryBeijingTime(msg.RecordedAt, out nativeStamp) &&
                            TryBeijingTime(stored.RecordedAt, out storedStamp) && nativeStamp == storedStamp)
                        {
                            stored.VerifiedCodexReply = true;
                            enriched = true;
                        }
                        // Upgrade only exact rollout identities whose matching final body can still prove its file.
                        // Never replace existing hashes with bytes from the current path.
                        if (canCaptureArtifact && msg.Text == stored.Text && (stored.CodexArtifacts == null ||
                            msg.Text.Contains(":codex-file-citation{")))
                        {
                            var artifacts = DailyWorkDesk.CodexArtifacts.CaptureNative(msg.Text, msg.NativeTurnInput,
                                msg.NativeTurnStart, msg.RecordedAt, store.DirectoryPath, stored.CodexArtifacts);
                            if (artifacts != null && (stored.CodexArtifacts == null || !artifacts.SequenceEqual(stored.CodexArtifacts)))
                            { stored.CodexArtifacts = artifacts; enriched = true; }
                        }
                        if (!question && stored.Markdown == null && msg.Text == stored.Text &&
                            nativeMarkdown != null && !stored.VerifiedGeminiReply)
                        {
                            stored.Markdown = nativeMarkdown;
                            enriched = true;
                        }
                        if (nativeGemini)
                        {
                            bool matches = verifiedGeminiReply && stored.Author == msg.Author && stored.Source == c.Target &&
                                stored.Thread == c.Target && stored.QuestionId == parent &&
                                GeminiHistoryCheck.SameAnswer(stored.Text,msg.Text,captureGemini && GeminiHistoryCheck.HasImage(generated)) &&
                                (stored.Markdown == nativeMarkdown ||
                                    Regex.IsMatch(msg.Id, @"\AGemini:r_[0-9a-fA-F]{8,64}\z") &&
                                    Regex.IsMatch(msg.QuestionId ?? "", @"\A用户:[0-9a-fA-F]{8,64}\z"));
                            // Native rich text may render differently once the attachment loads.
                            // Keep the saved body and verify identity before enriching that same reply.
                            if (stored.VerifiedGeminiReply != matches)
                            {
                                stored.VerifiedGeminiReply = matches;
                                enriched = true;
                            }
                            if (matches && captureGemini)
                            {
                                // Preserve explicitly archived original images. Polls may
                                // later supply additional artifacts, but never re-add their previews.
                                int knownOriginals = stored.GeminiOriginalImageCount;
                                var additional = generated.Where(asset =>
                                    asset == null || asset.Kind != "image" || knownOriginals-- <= 0).ToArray();
                                if (additional.Length != 0)
                                    enriched |= CaptureGeminiGenerated(id, stored, additional);
                            }
                        }
                        continue;
                    }
                    msg.VerifiedCodexReply = verifiedReply && !String.IsNullOrEmpty(parent);
                    msg.VerifiedGeminiReply = verifiedGeminiReply;
                    msg.VerifiedUploadUser = verifiedUploadUser;
                    msg.Id = messageId;
                    msg.QuestionId = parent;
                    msg.ThreadRootId = null;
                    msg.DelegatedBy = null;
                    msg.Thread = c.Target;
                    msg.Source = c.Target;
                    if (question && provider == "WorkBuddy")
                    {
                        msg.Recipient = "WorkBuddy";
                        msg.Delivered = true;
                    }
                    msg.Files = null;
                    msg.CodexArtifacts = canCaptureArtifact
                        ? DailyWorkDesk.CodexArtifacts.CaptureNative(msg.Text, msg.NativeTurnInput,
                            msg.NativeTurnStart, msg.RecordedAt, store.DirectoryPath) : null;
                    msg.AttachmentNames = attachmentNames;
                    if (captureGemini) CaptureGeminiGenerated(id, msg, generated);
                    msg.ReplyFile = null;
                    if (question || (msg.Markdown != null && msg.Markdown.Length > ReplyMarkdown.BodyLimit)) msg.Markdown = null;
                    DateTimeOffset stamp;
                    if (!TryBeijingTime(msg.RecordedAt, out stamp))
                    {
                        stamp = WorkStore.Now;
                        msg.ObservedOnly = true;
                    }
                    msg.RecordedAt = stamp.ToString("o", CultureInfo.InvariantCulture);
                    result.Add(msg);
                    if (!msg.ObservedOnly || afterPriorTail) appended.Add(msg);
                    byId.Add(messageId, msg);
                }
                if (historyOrder!=null && historyOrder.Length!=0)
                {
                    var ordered=MergeGeminiOrder(previous,result,historyOrder);
                    enriched |= !result.SequenceEqual(ordered);
                    result=ordered;
                }
                incoming.VerifiedCodexState = null;
                if (provider == "Codex")
                {
                    if (verifiedCodexRollout)
                    {
                        if (incoming.State == "生成中") incoming.VerifiedCodexState = "本轮生成中";
                        else if (incoming.State == "已中断") incoming.VerifiedCodexState = "本轮已中断";
                        else if (incoming.State == "已同步")
                        {
                            // Use this verified snapshot's final reply, not any generic ingest's latest item.
                            var last = snapshot.Skip(first).LastOrDefault(m => m != null);
                            ConversationMessage observed;
                            if (last != null && last.Author == "Codex" && byId.TryGetValue(
                                result.Contains(last) ? last.Id : NativeId(provider, c.Target, last.Id), out observed))
                                incoming.VerifiedCodexState = observed.CodexArtifacts == null ? "本轮已回复，未从原对话核验文档" : "本轮已回复";
                        }
                    }
                    else if (source != null && source.Thread == incoming.Thread)
                        incoming.VerifiedCodexState = source.VerifiedCodexState;
                }
                incoming.WorkBuddyAssignmentsSince = source != null && source.Thread == c.Target ? source.WorkBuddyAssignmentsSince : null;
                List<WorkBuddyDispatchReview> workBuddyFastPath = null;
                bool verifiedWorkBuddySource = (provider == "Codex" && verifiedCodexRollout) ||
                    (provider == "Gemini" && verifiedGeminiPage) || (provider == "DeepSeek" && verifiedDeepSeekPage);
                if (!historyOnly && primarySource && verifiedWorkBuddySource && c.Dedicated && snapshot.Count != 0)
                {
                    if (incoming.WorkBuddyAssignmentsSince == null)
                        incoming.WorkBuddyAssignmentsSince = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
                    else if (result.Count > previous.Count)
                        workBuddyFastPath = RecordWorkBuddyDispatch(id, provider, c.Target, incoming.WorkBuddyAssignmentsSince,
                            appended, byId);
                }
                incoming.WorkBuddyGeneratingQuestionId = null;
                ConversationMessage activeQuestion;
                if (generatingQuestion != null && byId.TryGetValue(generatingQuestion, out activeQuestion) &&
                    activeQuestion.Author == "用户" && !result.Any(m => m.Author == provider && m.QuestionId == generatingQuestion))
                    incoming.WorkBuddyGeneratingQuestionId = generatingQuestion;
                if (source != null && source.WorkBuddyAssignmentsSince == incoming.WorkBuddyAssignmentsSince &&
                    source.Thread == incoming.Thread && source.State == incoming.State &&
                    source.Compact == incoming.Compact && source.VerifiedCodexState == incoming.VerifiedCodexState &&
                    source.WorkBuddyDirectoryAligned == incoming.WorkBuddyDirectoryAligned &&
                    source.WorkBuddyGeneratingQuestionId == incoming.WorkBuddyGeneratingQuestionId &&
                    result.Count == previous.Count && !enriched) return;
                if (primarySource && provider == "Gemini" && verifiedGeminiPage && scheduleGeminiSummary && incoming.State == "已同步")
                {
                    // Resume after the last previously observed turn. A first snapshot may contain years of history.
                    var observed = snapshot.Skip(first).Where(m => m != null).Select(m =>
                        byId.ContainsKey(m.Id ?? "") ? m.Id : NativeId(provider, c.Target, m.Id)).ToList();
                    var old = new HashSet<string>(previous.Select(m => m.Id), StringComparer.Ordinal);
                    int checkpoint = observed.FindLastIndex(old.Contains);
                    var recent = checkpoint < 0 ? observed.Skip(Math.Max(0, observed.Count - 1)) : observed.Skip(checkpoint + 1);
                    if (source != null && source.State == "生成中" && checkpoint == observed.Count - 1 && checkpoint >= 0)
                        recent = observed.Skip(checkpoint);
                    var replies = recent.Where(byId.ContainsKey).Select(key => byId[key])
                        .Where(m => m.VerifiedGeminiReply).ToList();
                    if (replies.Count != 0) QueueObservedGeminiSummaries(id, c.Target, result, replies);
                }
                if (!store.IsDemo && provider == "Codex" && verifiedCodexRollout && previous.Count != 0)
                {
                    var old = new HashSet<string>(previous.Select(message => message.Id), StringComparer.Ordinal);
                    var fresh = result.Where(message => !old.Contains(message.Id) && DotCodexReply(message) &&
                        byId.ContainsKey(message.QuestionId) && !IsListenerNotice(byId[message.QuestionId].Text, id) &&
                        !GroupMonitorPolicy.Protocol(message.Text) && !GroupMonitorPolicy.Protocol(byId[message.QuestionId].Text)).ToList();
                    if (fresh.Count != 0 && DotCodexTarget(id) == c.Target)
                        foreach (var reply in fresh)
                            if (reply.Text.Length <= ReplyMarkdown.BodyLimit)
                                dispatch.QueueReplySummary("Codex", id, reply.Id, reply.QuestionId, reply.Markdown ?? reply.Text);
                }
                incoming.Messages = result;
                incoming.ObservedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
                if (ConversationFile(id,provider,c.Target) != file)
                    throw new InvalidDataException("归集时对话绑定已变化。");
                Write(file,incoming);
                PublishFastWorkBuddyDispatch(id, workBuddyFastPath);
            });
        }

        internal static string WorkBuddyAssignmentBody(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return null;
            var match = System.Text.RegularExpressions.Regex.Match(text.TrimStart(),
                @"\A(?:[@＠]WorkBuddy(?:[：:,，]\s*|\s+)|(?:请交给|交给|分配给|派给|请|让)?WorkBuddy[：:]\s*)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (!match.Success) return null;
            string body = text.TrimStart().Substring(match.Length).Trim();
            return body.Length != 0 && body.Length <= WorkBuddyDelivery.BodyLimit ? body : null;
        }

        private static string[] WebAttachmentNames(string[] names)
        {
            if (names == null) return null;
            return names.Where(n => !String.IsNullOrWhiteSpace(n) && n.Length <= 255 &&
                n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && n != "." && n != "..")
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        }

        private List<ConversationMessage> DocumentReviewMessages(string id, string target)
        {
            var source = SourceForTarget(id,"Gemini",target);
            return source != null && source.Thread == target && source.Messages != null ? source.Messages : new List<ConversationMessage>();
        }

        private static string[] ReviewNativeIds(string target, string id)
        {
            return new[] { NativeId("Gemini", target, id), NativeId("Gemini", target, "Gemini:" + id) };
        }

        private static bool ReviewQuestionHasFile(ConversationMessage question, string target, string fileName)
        {
            return question.Author == "用户" && question.Source == target && question.AttachmentNames != null &&
                question.AttachmentNames.Contains(fileName, StringComparer.OrdinalIgnoreCase);
        }

        internal ConversationMessage VerifyDocumentReviewUpload(string id, string target, string questionId, string fileName)
        {
            var candidates = ReviewNativeIds(target, questionId);
            var question = DocumentReviewMessages(id, target).FirstOrDefault(m => candidates.Contains(m.Id) &&
                ReviewQuestionHasFile(m, target, fileName));
            if (question == null)
                throw new InvalidDataException("未找到本工作 Gemini 原对话中包含该成稿附件的送审消息。请先核对并归集网页实际记录。");
            return question;
        }

        internal ConversationMessage VerifyDocumentReviewReply(string id, string target, string replyId,
            string reviewText, string fileName)
        {
            var messages = DocumentReviewMessages(id, target);
            var candidates = ReviewNativeIds(target, replyId);
            var replies = messages.Where(m => m.Author == "Gemini" &&
                m.Source == target && candidates.Contains(m.Id) && NormalizedReviewText(m.Text) == NormalizedReviewText(reviewText)).ToList();
            if (replies.Count == 0)
                throw new InvalidDataException("未找到同工作 Gemini 对话中与原生回复编号及原文一致的审阅意见，请先归集实际网页记录。");
            foreach (var reply in replies)
            {
                if (messages.Any(m => m.Id == reply.QuestionId && ReviewQuestionHasFile(m, target, fileName)))
                    return reply;
            }
            throw new InvalidDataException("Gemini 回复未关联包含该成稿附件的原生送审消息。");
        }

        internal static string NormalizedReviewText(string text)
        {
            return (text ?? "").Replace("\r\n", "\n").Trim();
        }

        private static bool GeminiSpokenCopyMatches(string archived, string original)
        {
            var old = NormalizedReviewText(archived);
            var body = NormalizedReviewText(original);
            string suffix = "\n\n" + body;
            if (body.Length == 0 || !old.EndsWith(suffix, StringComparison.Ordinal)) return false;
            var spoken = Regex.Replace(old.Substring(0, old.Length - suffix.Length), @"\s+", " ");
            var flatBody = Regex.Replace(body, @"\s+", " ");
            return spoken == "你说 " + flatBody || spoken == "You said " + flatBody;
        }

        internal static string NativeId(string provider, string target, string id)
        {
            using (var sha = SHA256.Create())
                return provider + ":" + Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(target + "|" + id)));
        }

        private static void WithLock(string id, Action body)
        {
            using (var mutex = new Mutex(false, @"Local\DailyWorkDesk.Chat-" + id))
            {
                bool held;
                try { held = mutex.WaitOne(TimeSpan.FromSeconds(8)); }
                catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("共享记录正在更新，请稍后再试。");
                try { body(); } finally { mutex.ReleaseMutex(); }
            }
        }

        private const string DotSummaryTitle = "Codex 进展摘要";
        private const string DotSummaryPrefix = "dot-codex-summary-";

        internal string DotCodexTarget(string id)
        {
            var selected = Binding(id).Contacts.Single(c => c.Agent == "Codex");
            if (!ExclusiveCodexArtifactSource(selected)) return null;
            var others = store.Read(WorkStore.Now.Date).Work.Where(w => w.WorkId != id);
            return others.Any(w => Binding(w.WorkId).Contacts.Any(c => c.Agent == "Codex" &&
                String.Equals(c.Target, selected.Target, StringComparison.OrdinalIgnoreCase))) ? null : selected.Target;
        }

        private static string DotSummaryId(string id, string target, string replyId)
        {
            using (var sha = SHA256.Create())
                return DotSummaryPrefix + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(id + "|" + target + "|" + replyId)))
                    .Replace("-", "").ToLowerInvariant();
        }

        private static bool DotCodexReply(ConversationMessage reply)
        {
            return reply != null && reply.Author == "Codex" && reply.VerifiedCodexReply && !reply.ObservedOnly &&
                !String.IsNullOrEmpty(reply.QuestionId);
        }

        private ConversationSource DotCodexSource(string id, out string target)
        {
            target = DotCodexTarget(id);
            var source = target == null ? null : Source(id, "Codex");
            return source != null && source.Thread == target ? source : null;
        }

        internal object DotSummaryPending(string id, string since)
        {
            DateTimeOffset start;
            if (!TryBeijingTime(since, out start)) throw new InvalidDataException("请提供带时区的监听起点。");
            string target;
            var source = DotCodexSource(id, out target);
            var seen = new HashSet<string>(dispatch.ReadFeedback(id).Select(e => e.EventId), StringComparer.Ordinal);
            var tasks = dispatch.Read().Where(item => item.WorkId == id).ToList();
            var messages = source == null ? new List<ConversationMessage>() : source.Messages ?? new List<ConversationMessage>();
            var questions = messages.Where(m => m.Author == "用户" && !IsCodexContextWrapper(m.Text) &&
                !IsListenerNotice(m.Text, id)).ToDictionary(m => m.Id, StringComparer.Ordinal);
            var pending = messages.Where(DotCodexReply).Where(m => questions.ContainsKey(m.QuestionId) &&
                ParseTime(m.RecordedAt) > start && !seen.Contains(DotSummaryId(id, target, m.Id)) &&
                !dispatch.HasCodexSummaryTask(id, m.Id, tasks))
                .OrderBy(m => ParseTime(m.RecordedAt)).Take(8)
                .Select(m => new { ReplyId = m.Id, m.RecordedAt, Question = Abbreviate(questions[m.QuestionId].Text, 2000),
                    Reply = Abbreviate(m.Text, 6000) }).ToArray();
            return new { WorkId = id, Target = target, State = target == null ? "非独占绑定" :
                source == null ? "待同步" : source.State, Pending = pending };
        }

        internal ImportResult SaveDotSummary(string id, string expectedTarget, string replyId, string body)
        {
            body = (body ?? "").Trim();
            if (body.Length == 0 || body.Length > 1500) throw new InvalidDataException("摘要须为 1–1500 字符。");
            ImportResult result = null;
            WithLock(id, () => {
                string target;
                var source = DotCodexSource(id, out target);
                if (source == null || target != expectedTarget)
                    throw new InvalidDataException("Codex 独占绑定或本机归集已变化。");
                var messages = source.Messages ?? new List<ConversationMessage>();
                var reply = messages.SingleOrDefault(m => m.Id == replyId);
                if (!DotCodexReply(reply) || !messages.Any(q => q.Id == reply.QuestionId && q.Author == "用户" &&
                    !IsCodexContextWrapper(q.Text) && !IsListenerNotice(q.Text, id)))
                    throw new InvalidDataException("找不到同一绑定下已结束且有原问题的 Codex 回复。");
                result = dispatch.ImportDotSummary(new WorkEvent {
                    EventId = DotSummaryId(id, target, replyId), WorkId = id, RecordedAt = reply.RecordedAt,
                    Project = DispatchQueue.DotDestination, Title = DotSummaryTitle, Status = "反馈",
                    Note = body, Source = replyId, Milestones = new List<string>()
                });
            });
            return result;
        }

        private List<ConversationMessage> TimelineRows(string id, bool inlineCodexSummaries = false)
        {
            var rows = new List<ConversationMessage>();
            foreach (string provider in Agents.Concat(new[] { "WorkBuddy" }))
            {
                var source = Source(id, provider);
                if (source == null || source.Messages == null) continue;
                if (provider == "WorkBuddy")
                {
                    var contact = WorkBindings.WorkBuddyContact(coordination.Route(), id);
                    if (!contact.Dedicated || contact.Target != source.Thread || !source.WorkBuddyDirectoryAligned) continue;
                }
                ConversationMessage recentQuestion = null;
                string codexTarget = inlineCodexSummaries && provider == "Codex" ? DotCodexTarget(id) : null;
                var codexQuestions = codexTarget == null ? new HashSet<string>() :
                    new HashSet<string>(source.Messages.Where(m => m.Author == "用户" &&
                        !IsCodexContextWrapper(m.Text) && !IsListenerNotice(m.Text, id)).Select(m => m.Id));
                if (provider=="Gemini" && source.Messages.Count>0)
                    source.Messages.Last().GeminiHistoryTail=true;
                foreach (var message in source.Messages)
                {
                    if (provider == "Codex" && message.Author == "用户" && IsCodexContextWrapper(message.Text)) continue;
                    message.Native = true;
                    if (provider == "WorkBuddy" && message.Author == "用户")
                    {
                        message.Recipient = provider;
                        message.Delivered = true;
                        message.WorkBuddyGenerating = source.State == WorkBuddyHistory.Generating &&
                            message.Id == source.WorkBuddyGeneratingQuestionId;
                    }
                    if (message.VerifiedGeminiReply) message.NativeSummaryParent = message.QuestionId;
                    if (codexTarget != null && source.Thread == codexTarget && DotCodexReply(message) && codexQuestions.Contains(message.QuestionId))
                        message.CodexSummaryAlias = message.Id;
                    if (provider == "Codex" && message.Author == "用户")
                        message.ListenerNotice = IsListenerNotice(message.Text, id);
                    DateTimeOffset questionTime, replyTime;
                    if (message.Author == "用户") recentQuestion = message;
                    else if (message.QuestionId == null && recentQuestion != null && !message.ObservedOnly &&
                        !recentQuestion.ObservedOnly && TryBeijingTime(recentQuestion.RecordedAt, out questionTime) &&
                        TryBeijingTime(message.RecordedAt, out replyTime) && replyTime >= questionTime &&
                        replyTime - questionTime <= TimeSpan.FromMinutes(30))
                        message.QuestionId = recentQuestion.Id;
                    rows.Add(message);
                }
            }
            foreach (var t in coordination.ReadAssistant(id))
            {
                string thread = "codex://threads/" + t.ThreadId;
                string[] files = t.AttachmentDirectory == null ? new string[0] : t.Request.Attachments
                    .Select(a => Path.Combine(t.AttachmentDirectory, Path.GetFileName(a.StorageKey))).ToArray();
                rows.Add(new ConversationMessage { Id = t.Id + ":request", Author = "用户", Text = ThreadQuestionText(t.Request), ComposerText = t.Request.Body ?? "",
                    Thread = thread, Source = thread, RecordedAt = t.Request.CreatedAt, Files = files,
                    Recipient = "Codex", DeliveryState = t.Latest.Status,
                    Delivered = t.Events.Any(entry => entry.Status == Coordination.Queued || entry.Status == Coordination.Accepted || entry.Status == Coordination.Resolved),
                    ReferenceId = RecordedReference(t.Request.SharedWorkContext),
                    ThreadRootId = RecordedThreadRoot(t.Request.SharedWorkContext) });
                var last = t.Latest;
                if (last.Status == Coordination.Resolved || t.NeedsUserAnswer)
                    rows.Add(new ConversationMessage { Id = t.Id + ":response", Author = t.DesignPartner ?? "Codex",
                        Text = last.Status == Coordination.Resolved ? ReplyMarkdown.FullEventText(store.DirectoryPath, last) : last.Note,
                        Thread = t.DesignUrl ?? thread, Source = last.Link ?? thread,
                        RecordedAt = last.RecordedAt, Files = Coordination.ReplyDeliveryPaths(store.DirectoryPath, t, files), QuestionId = t.Id + ":request",
                        Result = last.Status == Coordination.Resolved ? last : null });
                if (!String.IsNullOrWhiteSpace(t.CodexReview))
                    rows.Add(new ConversationMessage { Id = t.Id + ":verified", Author = "Codex", Text = t.CodexReview,
                        Thread = thread, Source = thread, RecordedAt = t.Events.Last(x => x.Status == Coordination.Implemented).RecordedAt,
                        Files = files, QuestionId = t.Id + ":request" });
            }
            var buddyTarget = WorkBindings.WorkBuddyContact(coordination.Route(), id).Target;
            var requests = dispatch.Read().Where(r => r.WorkId == id && (IsAgent(r.Destination) ||
                (r.Destination == WorkBuddyHistory.Provider && r.Target != null && (r.Target == buddyTarget || BotRoutes.HasPointer(r.Id)) && r.State != "已取消") ||
                DispatchQueue.IsWorkDotMessage(r))).ToDictionary(r => r.Id);
            AppendBotTurns(id,rows,requests.Values);
            // Earlier clients cached provider failures as assistant messages. Keep the journal
            // and native source intact, but do not project them as answers to a failed turn.
            var failedTurns = new HashSet<string>(requests.Values.Where(r => WorkBuddyQueuePolicy.Failed(r) &&
                r.WorkBuddyNativeQuestionId != null).Select(r => NativeId(WorkBuddyHistory.Provider,r.Target,
                    r.WorkBuddyNativeQuestionId)),StringComparer.Ordinal);
            if (failedTurns.Count != 0)
                rows.RemoveAll(m => m.Native && m.Author == WorkBuddyHistory.Provider && failedTurns.Contains(m.QuestionId));
            var geminiState = requests.Values.Any(WebRelay.IsDirectPending) ? GeminiFirstState(id) : null;
            var geminiRelay = geminiState == null || !inlineCodexSummaries ? null : new WebRelay(store, dispatch, coordination);
            var workBuddyAssignments = requests.Values.Any(IsWorkBuddyFlagAssignment) ?
                WorkBuddyDispatchRows(id).Where(entry => entry.Flag == true).ToDictionary(entry => entry.SourceId, StringComparer.Ordinal) : null;
            foreach (var req in requests.Values)
            {
                WorkBuddyDispatchReview assignment = null;
                var reference = RecordedReference(req.SharedWorkContext);
                if (workBuddyAssignments != null && IsWorkBuddyFlagAssignment(req) && reference != null)
                    workBuddyAssignments.TryGetValue(reference, out assignment);
                rows.Add(new ConversationMessage { Id = req.Id + ":request", Author = "用户", Text = ThreadQuestionText(req), ComposerText = req.Body ?? "",
                    Thread = req.Target, Source = req.Target, RecordedAt = req.CreatedAt, Files = RequestFiles(req),
                    WorkBuddyDesignReview = WorkBuddyDelivery.IsDesignReview(req),
                    WorkBuddyAssignmentAuthor = assignment == null ? null : assignment.SourceAuthor,
                    ReceiptedQuestionId = req.WorkBuddyNativeQuestionId != null ? NativeId(WorkBuddyHistory.Provider, req.Target, req.WorkBuddyNativeQuestionId) :
                        req.GeminiQuestionReceipt == null ? null : NativeId("Gemini", req.Target, req.GeminiQuestionReceipt),
                    ClaimedGeminiNativeId = geminiRelay == null ? null : geminiRelay.ClaimedAttachmentTurnId(req),
                    Recipient = req.Destination, ReferenceId = reference, Delivered = req.Delivered,
                    DeliveryDetail = req.Destination == WorkBuddyHistory.Provider ? WorkBuddyQueuePolicy.DisplayState(req) :
                        req.State == "已取消" && req.Receipt == WebRelay.DirectExpired ? WebRelay.DirectExpired :
                        geminiState != null && geminiState.CommandRequestId == req.Id &&
                        geminiState.GeminiUrl == req.Target && WebRelay.IsDirectPending(req) ? geminiState.CommandStatus :
                        geminiState != null && WebRelay.IsDirectPending(req) && geminiState.DeliveryChecks != null &&
                            geminiState.DeliveryChecks.ContainsKey(req.Id) ? geminiState.DeliveryChecks[req.Id].Detail : null,
                    DeliveryState = req.State == "处理中" && (req.Receipt ?? "").Contains("未确认") ? Coordination.Unknown : req.State,
                    ThreadRootId = req.GeminiReplyRoot ?? RecordedThreadRoot(req.SharedWorkContext) });
            }
            var feedback = dispatch.ReadFeedback(id);
            var summaries = feedback.Where(e => e.Project == "Dot" && e.Title == DotSummaryTitle &&
                e.EventId.StartsWith(DotSummaryPrefix, StringComparison.Ordinal)).ToList();
            if (summaries.Count != 0)
            {
                // Locate sources already in this work only; never attach a summary to a different work/turn.
                var nativeReplies = rows.Where(m => m.Native && DotCodexReply(m)).ToDictionary(m => m.Id, StringComparer.Ordinal);
                foreach (var entry in summaries)
                {
                    ConversationMessage original;
                    if (!nativeReplies.TryGetValue(entry.Source, out original) ||
                        entry.EventId != DotSummaryId(id, original.Thread, original.Id)) continue;
                    original.LegacyDotSummary = entry.Note;
                    if (inlineCodexSummaries) continue;
                    rows.Add(new ConversationMessage { Id = entry.EventId, Author = "Dot", Text = entry.Note,
                        Thread = original.Thread, Source = original.Thread, RecordedAt = entry.RecordedAt,
                        QuestionId = original.QuestionId });
                }
            }
            foreach (var entry in feedback.Where(e => !DispatchQueue.IsViewReceipt(e)))
            {
                RequestItem request = null;
                if (entry.Next != null) requests.TryGetValue(entry.Next, out request);
                if (!IsAgent(entry.Project) && !(entry.Project == "Dot" && request != null && request.Destination == "Dot")) continue;
                rows.Add(new ConversationMessage { Id = entry.EventId, Author = entry.Project,
                    Text = ReplyMarkdown.FullEventText(store.DirectoryPath, entry),
                    Thread = entry.Link, Source = entry.Link, RecordedAt = entry.RecordedAt,
                    QuestionId = request == null ? null : request.Id + ":request",
                    NativeSummaryParent = request == null || request.GeminiQuestionReceipt == null ? null :
                        NativeId("Gemini", request.Target, request.GeminiQuestionReceipt),
                    Files = request == null ? null : entry.Project == "Dot" && entry.Source == "Dot 领取交付" ?
                        DispatchQueue.DotDeliveryLinks(store.DirectoryPath, entry) : RequestFiles(request), Result = entry });
            }
            return rows.Where(x => !String.IsNullOrWhiteSpace(x.Text)).OrderBy(x => ParseTime(x.RecordedAt)).ToList();
        }

        private static string SummaryKeyForTurn(string nativeQuestion, string body)
        {
            return NativeId("Gemini", nativeQuestion, NormalizedReviewText(body));
        }

        private static string GeminiReceiptBody(string body)
        {
            // Source chips can be copied into a text snapshot when Gemini draws citation controls.
            // Compare the normalized bodies while retaining the full original Markdown for display.
            return Regex.Replace(NormalizedReviewText(body),
                @"(?m)[ \t]+DOCX[ \t]+[^\r\n]{1,240}?\.docx[ \t]*(?=$)", "");
        }

        private RequestItem SummaryRequest(string workId, WorkEvent feedback)
        {
            if (feedback == null || feedback.WorkId != workId || feedback.Project != "Gemini" ||
                feedback.Status != "反馈" || String.IsNullOrEmpty(feedback.Next)) return null;
            return dispatch.Read().FirstOrDefault(r => r.WorkId == workId && r.Id == feedback.Next && r.Destination == "Gemini");
        }

        private string GeminiNativeSummaryKey(string workId, IList<ConversationMessage> messages,
            string parent, string native, params string[] bodies)
        {
            if (dispatch.HasGeminiSummaryFile(workId, native, completed: true)) return native;
            var legacy = bodies.Where(body => !String.IsNullOrWhiteSpace(body))
                .Select(body => SummaryKeyForTurn(parent, body)).Distinct()
                .Where(key => dispatch.HasGeminiSummaryFile(workId, key)).ToList();
            if (legacy.Count == 0 || messages == null) return native;

            // Only a single archived native reply can inherit a legacy body-keyed summary.
            var replies = messages.Where(m => m.Author == "Gemini" && m.QuestionId == parent).Take(2).ToList();
            if (replies.Count != 1 || replies[0].Id != native || !replies[0].VerifiedGeminiReply) return native;
            var completed = legacy.FirstOrDefault(key => dispatch.HasGeminiSummaryFile(workId, key, completed: true));
            return completed ?? (dispatch.HasGeminiSummaryFile(workId, native) ? native : legacy[0]);
        }

        private void QueueObservedGeminiSummaries(string workId, string target,
            IList<ConversationMessage> messages, IList<ConversationMessage> replies)
        {
            var parents = new HashSet<string>(replies.Select(reply => reply.QuestionId), StringComparer.Ordinal);
            var requests = dispatch.Read().Where(r => r.WorkId == workId && r.Destination == "Gemini" &&
                r.Target == target && r.GeminiQuestionReceipt != null)
                .ToDictionary(r => r.Id, r => NativeId("Gemini", target, r.GeminiQuestionReceipt), StringComparer.Ordinal);
            var legacy = dispatch.ReadFeedback(workId).Where(e => e.Project == "Gemini" && e.Status == "反馈" &&
                e.GeminiNativeReplyId == null && e.Link == target && e.Next != null &&
                requests.ContainsKey(e.Next) && parents.Contains(requests[e.Next]) && !DispatchQueue.IsViewReceipt(e))
                .ToLookup(e => requests[e.Next], StringComparer.Ordinal);
            foreach (var reply in replies)
            {
                var saved = legacy[reply.QuestionId].Take(2).ToList();
                var body = saved.Count == 1 ? ReplyMarkdown.FullEventText(store.DirectoryPath, saved[0]) : null;
                var markdown = reply.Markdown ?? reply.Text;
                var key = GeminiNativeSummaryKey(workId, messages, reply.QuestionId, reply.Id, markdown, reply.Text,
                    body != null && GeminiReceiptMatches(body, reply) ? body : null);
                dispatch.QueueGeminiSummary(workId, key, reply.QuestionId, markdown);
            }
        }

        internal string GeminiSummaryKey(string workId, WorkEvent feedback)
        {
            var request = SummaryRequest(workId, feedback);
            if (request == null) return null;
            if (request.GeminiQuestionReceipt == null) return request.Id + ":response";
            if (feedback.GeminiNativeReplyId != null)
                return NativeId("Gemini", request.Target, feedback.GeminiNativeReplyId);
            var parent = NativeId("Gemini", request.Target, request.GeminiQuestionReceipt);
            var body = ReplyMarkdown.FullEventText(store.DirectoryPath, feedback);
            var source = Source(workId, "Gemini");
            if (source != null && source.Thread == request.Target && source.Messages != null)
            {
                var replies = source.Messages.Where(m => m.Author == "Gemini" && m.QuestionId == parent).Take(2).ToList();
                if (replies.Count == 1 && replies[0].VerifiedGeminiReply && GeminiReceiptMatches(body, replies[0]))
                {
                    var native = replies[0];
                    return GeminiNativeSummaryKey(workId, source.Messages, parent, native.Id,
                        native.Markdown ?? native.Text, native.Text, body);
                }
            }
            return SummaryKeyForTurn(parent, body);
        }

        internal string GeminiSummaryKey(string workId, ConversationMessage reply)
        {
            if (reply == null || reply.Author != "Gemini" || String.IsNullOrEmpty(reply.QuestionId)) return null;
            if (reply.Result != null)
            {
                if (reply.Result.Status == Coordination.Resolved && reply.Id.EndsWith(":response", StringComparison.Ordinal)) return reply.Id;
                if (reply.Result.WorkId != workId || reply.Result.Project != "Gemini" || reply.Result.Status != "反馈" ||
                    String.IsNullOrEmpty(reply.Result.Next)) return null;
                return GeminiSummaryKey(workId, reply.Result);
            }
            if (!reply.VerifiedGeminiReply) return null;
            var source = Source(workId, "Gemini");
            return GeminiNativeSummaryKey(workId, source != null && source.Thread == reply.Source ? source.Messages : null,
                reply.NativeSummaryParent ?? reply.QuestionId, reply.Id, reply.Markdown ?? reply.Text, reply.Text);
        }

        internal RequestItem EnsureGeminiSummary(string workId, WorkEvent feedback)
        {
            var request = SummaryRequest(workId, feedback);
            if (request == null) throw new InvalidDataException("未找到已结束的 Gemini 回复。");
            string parent = request.GeminiQuestionReceipt == null ? null : NativeId("Gemini", request.Target, request.GeminiQuestionReceipt);
            string body = ReplyMarkdown.FullEventText(store.DirectoryPath, feedback);
            string key = GeminiSummaryKey(workId, feedback);
            return dispatch.QueueGeminiSummary(workId, key, parent ?? request.Id + ":request", body);
        }

        internal RequestItem EnsureGeminiSummary(string workId, ConversationMessage reply)
        {
            if (reply != null && reply.Result != null && reply.Result.Project == "Gemini" && reply.Result.Status == "反馈")
                return EnsureGeminiSummary(workId, reply.Result);
            string key = GeminiSummaryKey(workId, reply);
            if (key == null) throw new InvalidDataException("未找到已结束的 Gemini 回复。");
            string root = reply.NativeSummaryParent ?? reply.QuestionId;
            string body = reply.Result == null ? reply.Markdown ?? reply.Text : ReplyMarkdown.FullEventText(store.DirectoryPath, reply.Result);
            return dispatch.QueueGeminiSummary(workId, key, root, body);
        }

        internal string CodexReplySummaryKey(string id, ConversationMessage reply)
        {
            if (reply == null) return null;
            if (reply.IsCodexGeminiReturn) return reply.Id;
            if (reply.Author != "Codex" || String.IsNullOrEmpty(reply.QuestionId)) return null;
            if (reply.CodexSummaryAlias != null) return reply.CodexSummaryAlias;
            if (!String.IsNullOrWhiteSpace(reply.LegacyDotSummary)) return reply.Id;
            if ((reply.Result != null && reply.Result.Status == Coordination.Resolved && reply.Result.Project == id) ||
                (reply.Id.StartsWith("local-report:", StringComparison.Ordinal) && reply.DeliveryState == "已完成"))
                return reply.Id;
            return null;
        }

        internal RequestItem EnsureCodexReplySummary(string id, ConversationMessage reply, out bool alreadySummarized)
        {
            string key = CodexReplySummaryKey(id, reply);
            if (key == null) throw new InvalidDataException("未找到本工作已结束的 Codex 回复。");
            alreadySummarized = !String.IsNullOrWhiteSpace(reply.LegacyDotSummary);
            if (alreadySummarized) return null;
            return dispatch.QueueReplySummary("Codex", id, key,
                reply.IsCodexGeminiReturn ? reply.Id : reply.QuestionId, reply.Markdown ?? reply.Text);
        }

        private static string ThreadQuestionText(RequestItem request)
        {
            return String.IsNullOrWhiteSpace(request.Body) && request.Attachments.Count > 0 &&
                (request.GeminiReplyRoot != null || RecordedThreadRoot(request.SharedWorkContext) != null) ? "已发送附件" : request.Body;
        }

        internal List<ConversationThread> Threads(string id)
        {
            Dictionary<string, ConversationMessage> originals;
            return Threads(id, out originals);
        }

        internal List<ConversationThread> Threads(string id, out Dictionary<string, ConversationMessage> originals, bool saveReplyFiles = true, bool displayUserReports = false)
        {
            var rows = TimelineRows(id, inlineCodexSummaries: displayUserReports);
            var byId = new Dictionary<string, ConversationMessage>(StringComparer.Ordinal);
            foreach (var message in rows) byId[message.Id] = message;
            MergeReceiptedNativeTurns(rows, byId);
            if (displayUserReports) LinkGeminiRepliesPendingAttachmentReceipt(rows, byId);
            MergeThreadCopies(rows.Where(m => m.Author == "用户" &&
                (m.Source == null || !m.Source.StartsWith("workbuddy://chat/", StringComparison.Ordinal))), byId, false);
            ApplyThreadContinuations(id, byId);
            ApplyGeminiDelegations(id, byId);
            ApplyGeminiLocalFiles(id, byId);
            MergeThreadCopies(rows.Where(m => IsAgent(m.Author)), byId, true);

            LinkSidecarTurns(id, byId);
            // Local delivery is visible to the user, without contributing text or files to future model requests.
            if (displayUserReports)
            {
                var reports = GeminiFirstState(id).UserReports;
                var finished = new HashSet<string>(reports.Where(report => report.Status == "已完成")
                    .Select(report => report.BatchId + "|" + report.SourceId));
                for (int i = 0; i < reports.Count; i++)
                {
                    var report = reports[i];
                    if (report.Status != "已完成" && finished.Contains(report.BatchId + "|" + report.SourceId)) continue;
                    ConversationMessage question;
                    if (!byId.TryGetValue(report.SourceId, out question)) continue;
                    var trigger = question;
                    if (question.Author == "Gemini" && (String.IsNullOrEmpty(question.QuestionId) ||
                        !byId.TryGetValue(question.QuestionId, out question))) continue;
                    if (question.Author != "用户") continue;
                    var local = new ConversationMessage { Id = "local-report:" + report.BatchId + ":" + i,
                        Author = "Codex", Text = "工作台 · " + report.Status + "\n" + report.Text,
                        RecordedAt = report.RecordedAt, QuestionId = question.Id, DisplayFiles = report.Files,
                        ReferenceId = trigger.Id, SidecarAfter = new List<string> { trigger.Id }, DeliveryState = report.Status };
                    rows.Add(local);
                    byId.Add(local.Id, local);
                }
            }
            var current = rows.Where(m => ReferenceEquals(byId[m.Id], m))
                .OrderBy(m => ParseTime(m.RecordedAt)).ToList();
            for (int i = 0; i < current.Count; ++i) current[i].TimelineIndex = i;
            var questions = current.Where(m => m.Author == "用户").ToList();
            var rootIds = questions.ToDictionary(q => q.Id, q => ResolveThreadRoot(q, byId), StringComparer.Ordinal);
            var items = questions.Where(q => rootIds[q.Id] == q.Id)
                .Select((m, i) => new ConversationThread { Question = m, Number = i + 1 }).ToList();
            var byRoot = items.ToDictionary(item => item.Question.Id, StringComparer.Ordinal);
            foreach (var question in questions.Where(q => rootIds[q.Id] != q.Id))
                byRoot[rootIds[question.Id]].Followups.Add(question);
            var unmatched = new ConversationThread();
            foreach (var reply in current.Where(m => IsHistoryAgent(m.Author) || m.Author == "Dot"))
            {
                if (saveReplyFiles) reply.ReplyFile = reply.Result != null ? ReplyMarkdown.SaveEvent(store.DirectoryPath, reply.Result, reply.Author) :
                    ReplyMarkdown.Save(store.DirectoryPath, id, reply.Author,
                        reply.Markdown == null ? reply.Id : reply.Id + ":formatted", reply.Markdown ?? reply.Text);
                var question = ThreadParent(reply, byId);
                string rootId;
                var item = question != null && rootIds.TryGetValue(question, out rootId) ? byRoot[rootId] : unmatched;
                reply.QuestionId = question;
                item.Replies.Add(reply);
            }
            if (unmatched.Replies.Count != 0) items.Add(unmatched);
            originals = byId;
            return items;
        }

        private string ThreadContinuationFile(string workId)
        {
            return Path.Combine(WorkFolder(workId), "thread-continuations.json");
        }

        private void ApplyThreadContinuations(string workId, Dictionary<string, ConversationMessage> messages)
        {
            var links = Read<Dictionary<string, string>>(ThreadContinuationFile(workId));
            if (links == null) return;
            foreach (var link in links)
            {
                ConversationMessage continued, target;
                if (messages.TryGetValue(link.Key, out continued) && messages.TryGetValue(link.Value, out target) &&
                    continued.Author == "用户" && target.Author == "用户" && continued != target && continued.ThreadRootId == null)
                    continued.ThreadRootId = target.Id;
            }
        }

        internal string ContinueThread(string workId, string continuedId, string targetId)
        {
            string attachedTo = null;
            WithLock(workId, () => {
                Dictionary<string, ConversationMessage> messages;
                Threads(workId, out messages, saveReplyFiles: false);
                ConversationMessage continued, target;
                if (!messages.TryGetValue(continuedId, out continued) || !messages.TryGetValue(targetId, out target) ||
                    continued.Author != "用户" || target.Author != "用户" || continued == target ||
                    continued.ListenerNotice || target.ListenerNotice)
                    throw new InvalidDataException("请提供本工作中两条不同的用户问题编号。");
                attachedTo = ResolveThreadRoot(target, messages);
                if (attachedTo == continued.Id)
                    throw new InvalidDataException("不能把原问题接到其自身的追问。");
                if (ResolveThreadRoot(continued, messages) == attachedTo) return;
                if (continued.ThreadRootId != null)
                    throw new InvalidDataException("要接入的对话已属于另一条回复串。");
                var path = ThreadContinuationFile(workId);
                var links = Read<Dictionary<string, string>>(path) ?? new Dictionary<string, string>(StringComparer.Ordinal);
                links[continuedId] = targetId;
                Write(path, links);
            });
            return attachedTo;
        }

        private static void AddDisplayFiles(ConversationMessage message, IEnumerable<string> files)
        {
            message.DisplayFiles = (message.DisplayFiles ?? new string[0]).Concat(files)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static string ResolveThreadRoot(ConversationMessage question, Dictionary<string, ConversationMessage> originals)
        {
            if (question.ThreadRootId == null) return question.Id;
            var visited = new HashSet<string>(StringComparer.Ordinal) { question.Id };
            var root = question;
            while (root.ThreadRootId != null)
            {
                if (!originals.TryGetValue(root.ThreadRootId, out root) || root.Author != "用户" || !visited.Add(root.Id))
                    return question.Id;
            }
            return root.Id;
        }

        private static string ThreadParent(ConversationMessage message, Dictionary<string, ConversationMessage> originals)
        {
            ConversationMessage question;
            return !String.IsNullOrEmpty(message.QuestionId) && originals.TryGetValue(message.QuestionId, out question) &&
                question.Author == "用户" ? question.Id : null;
        }

        private static void MergeReceiptedNativeTurns(List<ConversationMessage> rows,
            Dictionary<string, ConversationMessage> originals)
        {
            var answers = rows.Where(m => m.Author == "Gemini" && m.QuestionId != null)
                .ToLookup(m => m.QuestionId, StringComparer.Ordinal);
            foreach (var group in rows.Where(m => m.ReceiptedQuestionId != null)
                .GroupBy(m => m.ReceiptedQuestionId, StringComparer.Ordinal))
            {
                ConversationMessage native;
                if (!originals.TryGetValue(group.Key, out native) || !native.Native || native.Author != "用户") continue;
                native.HasReceiptedCopy = true;
                if (group.Count() != 1) continue;
                var local = group.Single();
                if (local.Thread != native.Source || local.Thread != native.Thread) continue;
                local.Delivered = true;
                local.AttachmentNames = native.AttachmentNames;
                if (local.Recipient == WorkBuddyHistory.Provider) local.WorkBuddyGenerating = native.WorkBuddyGenerating;
                originals[native.Id] = local;
                // Keep both IDs usable for references, read receipts and later sidecar turns.
                if (local.Recipient != "Gemini") continue;
                var archived = answers[local.Id].Where(m => m.Result != null && m.Thread == local.Thread).ToList();
                if (archived.Count != 1) continue;
                var saved = archived[0];
                string replyId = saved.Result.GeminiNativeReplyId == null ? null :
                    NativeId("Gemini", local.Thread, saved.Result.GeminiNativeReplyId);
                var web = answers[native.Id].Where(m => m.Native && m.Source == local.Thread &&
                    (replyId == null || m.Id == replyId)).ToList();
                if (web.Count != 1) continue;
                var read = web[0];
                if (replyId == null && !GeminiReceiptMatches(saved.Text, read)) continue;
                saved.HasReceiptedCopy = read.HasReceiptedCopy = true;
                if (read.VerifiedGeminiReply)
                {
                    // The archived receipt is the row shown in the unified view.
                    // Carry assets from the exact source before hiding its duplicate row.
                    saved.LocalGeminiFiles = read.LocalGeminiFiles;
                    saved.GeminiArtifactNeedsOriginal = read.GeminiArtifactNeedsOriginal;
                    saved.GeminiPendingFiles = read.GeminiPendingFiles;
                    saved.GeminiHistoryTail = read.GeminiHistoryTail;
                    saved.VerifiedGeminiReply = true;
                }
                originals[read.Id] = saved;
            }
        }

        private static void LinkGeminiRepliesPendingAttachmentReceipt(List<ConversationMessage> rows,
            Dictionary<string, ConversationMessage> originals)
        {
            var pending = rows.Where(m => m.ClaimedGeminiNativeId != null).ToList();
            if (pending.Count == 0) return;
            var verifiedAnswers = new HashSet<string>(rows.Where(m => m.Native && m.VerifiedGeminiReply)
                .Select(m => m.QuestionId), StringComparer.Ordinal);
            var associations = new List<KeyValuePair<ConversationMessage, ConversationMessage>>();
            foreach (var local in pending)
            {
                ConversationMessage native;
                if (!originals.TryGetValue(NativeId("Gemini", local.Thread, local.ClaimedGeminiNativeId), out native) ||
                    !native.Native || native.Author != "用户" || native.Thread != local.Thread ||
                    native.HasReceiptedCopy || native.AttachmentNames == null || native.AttachmentNames.Length != 0 ||
                    native.ImageCount != 0 || !verifiedAnswers.Contains(native.Id)) continue;
                associations.Add(new KeyValuePair<ConversationMessage, ConversationMessage>(native, local));
            }
            foreach (var association in associations.GroupBy(pair => pair.Key.Id).Where(group => group.Count() == 1))
            {
                var pair = association.Single();
                pair.Key.HasReceiptedCopy = true;
                pair.Value.DeliveryDetail = GeminiReplyWithoutAttachmentReceipt;
                originals[pair.Key.Id] = pair.Value;
            }
        }

        private static bool GeminiReceiptMatches(string body, ConversationMessage native)
        {
            var text = NormalizedReviewText(body);
            return text == NormalizedReviewText(native.Text) || text == NormalizedReviewText(native.Markdown) ||
                (native.VerifiedGeminiReply && GeminiReceiptBody(text) == GeminiReceiptBody(native.Markdown ?? native.Text));
        }

        private static void MergeThreadCopies(IEnumerable<ConversationMessage> rows,
            Dictionary<string, ConversationMessage> originals, bool replies)
        {
            foreach (var group in rows.Where(m => !m.ObservedOnly && !m.HasReceiptedCopy && m.ReceiptedQuestionId == null &&
                (m.Result == null || m.Result.GeminiNativeReplyId == null) && !String.IsNullOrEmpty(m.Thread))
                .GroupBy(m => new { m.Author, m.Thread, m.Text }))
            {
                var native = group.Where(message => message.Native).ToList();
                var desk = group.Where(message => !message.Native).ToList();
                if (native.Count == 0 || desk.Count == 0) continue;
                var pairs = (from read in native
                             from recorded in desk
                             where CloseInTime(read.RecordedAt, recorded.RecordedAt)
                             let readParent = replies ? ThreadParent(read, originals) : null
                             let deskParent = replies ? ThreadParent(recorded, originals) : null
                             where readParent == null || deskParent == null || readParent == deskParent
                             select new { Read = read, Recorded = recorded, ReadParent = readParent, DeskParent = deskParent }).ToList();
                var matches = pairs.GroupBy(pair => pair.Recorded).ToDictionary(g => g.Key, g => g.Count());
                foreach (var uniqueRead in pairs.GroupBy(pair => pair.Read).Where(g => g.Count() == 1))
                {
                    var pair = uniqueRead.Single();
                    if (matches[pair.Recorded] != 1) continue;
                    pair.Recorded.RecordedAt = pair.Read.RecordedAt;
                    if (!replies) pair.Recorded.Delivered = true;
                    if (pair.DeskParent == null && pair.ReadParent != null) pair.Recorded.QuestionId = pair.ReadParent;
                    if (replies && pair.Read.VerifiedCodexReply)
                    {
                        pair.Recorded.CodexSummaryAlias = pair.Read.CodexSummaryAlias;
                        pair.Recorded.LegacyDotSummary = pair.Read.LegacyDotSummary;
                    }
                    if (replies && pair.Read.CodexArtifacts != null)
                    {
                        var combined = (pair.Recorded.CodexArtifacts ?? new CodexArtifact[0]).Concat(pair.Read.CodexArtifacts);
                        pair.Recorded.CodexArtifacts = combined.GroupBy(a => a.Path, StringComparer.OrdinalIgnoreCase)
                            .Select(g => g.First()).ToArray();
                    }
                    originals[pair.Read.Id] = pair.Recorded;
                }
            }
        }

        private bool ExclusiveCodexArtifactSource(WorkContact contact)
        {
            if (contact == null || contact.Agent != "Codex" || !contact.Dedicated) return false;
            var route = coordination.Route();
            return route != null && !String.Equals(contact.Target, "codex://threads/" + route.ThreadId, StringComparison.OrdinalIgnoreCase);
        }

        internal void AppendDotDocuments(CodexOutputProjection projection, IList<WorkEvent> history)
        {
            var hasClaimed = dispatch.ReadFeedback(projection.WorkId).Any(e => e.Project == "Dot" && e.Next != null && e.Link != null);
            Dictionary<string, ConversationMessage> originals;
            var replies = hasClaimed ? Threads(projection.WorkId, out originals, saveReplyFiles: false).SelectMany(t => t.Replies.Where(r => r.Author == "Dot")).ToList() : new List<ConversationMessage>();
            foreach (var node in dispatch.DotDocumentReplies(projection.WorkId, replies))
            {
                DateTimeOffset time;
                var stage = history != null && TryBeijingTime(node.RecordedAt, out time) ? StageAt(history, projection.WorkId, time) : null;
                node.ArtifactStageEventId = stage == null ? null : stage.EventId;
                projection.Replies.Add(node);
            }
        }

        internal CodexOutputProjection CodexOutputs(string id, IList<WorkEvent> workHistory = null)
        {
            var projection = new CodexOutputProjection { WorkId = id };
            var source = Source(id, "Codex");
            var contact = source == null ? null : Binding(id).Contacts.Single(c => c.Agent == "Codex");
            bool currentSource = source != null && source.Thread == contact.Target && ExclusiveCodexArtifactSource(contact);
            if (currentSource) projection.State = source.VerifiedCodexState;
            Dictionary<string, ConversationMessage> originals;
            foreach (var reply in Threads(id, out originals, saveReplyFiles: false).SelectMany(t => t.Replies)
                .Where(r => r.Author == "Codex").OrderByDescending(r => ParseTime(r.RecordedAt)))
            {
                var artifacts = currentSource && reply.Thread == source.Thread
                    ? (reply.CodexArtifacts ?? new CodexArtifact[0]).ToList()
                    : new List<CodexArtifact>();
                if (reply.Result != null && reply.Result.Status == Coordination.Resolved &&
                    reply.Result.ReturnDocumentHash != null && reply.Result.Link != null)
                {
                    var uri = new Uri(reply.Result.Link);
                    if (uri.IsFile)
                    {
                        // If an explicit receipt and its uniquely reconciled rollout both name this path,
                        // preserve the actual bytes recorded by the final native reply.
                        if (!artifacts.Any(a => String.Equals(a.Path, uri.LocalPath, StringComparison.OrdinalIgnoreCase)))
                            artifacts.Add(new CodexArtifact { Path = uri.LocalPath, Sha256 = reply.Result.ReturnDocumentHash });
                    }
                }
                if (artifacts.Count == 0) continue;
                reply.CodexArtifacts = artifacts.ToArray();
                ConversationMessage question;
                if (reply.QuestionId != null && originals.TryGetValue(reply.QuestionId, out question) && question.Author == "用户")
                    reply.ArtifactRequirement = question.Text;
                DateTimeOffset repliedAt;
                if (workHistory != null && !reply.ObservedOnly && TryBeijingTime(reply.RecordedAt, out repliedAt))
                {
                    var atReply = StageAt(workHistory, id, repliedAt);
                    if (atReply != null)
                    {
                        reply.ArtifactStage = atReply.Status;
                        reply.ArtifactStageEventId = atReply.EventId;
                    }
                }
                projection.Replies.Add(reply);
            }
            return projection;
        }

        internal static WorkEvent StageAt(IList<WorkEvent> history, string workId, DateTimeOffset at)
        {
            WorkEvent stage = null;
            DateTimeOffset? latest = null;
            foreach (var entry in history)
            {
                DateTimeOffset stamp;
                if (entry.WorkId != workId || !TryBeijingTime(entry.RecordedAt, out stamp) ||
                    stamp > at || (latest.HasValue && stamp < latest.Value)) continue;
                stage = stamp == latest ? null : entry;
                latest = stamp;
            }
            return stage;
        }

        internal List<ConversationMessage> Timeline(string id, bool saveReplyFiles = true)
        {
            Dictionary<string, ConversationMessage> originals;
            Threads(id, out originals, saveReplyFiles: saveReplyFiles);
            return originals.Values.Distinct().OrderBy(message => ParseTime(message.RecordedAt)).ToList();
        }

        private static bool IsListenerNotice(string text, string workId)
        {
            if (GeminiContextMarker(text) != null)
                return true;
            if (String.IsNullOrEmpty(text) || !(Regex.IsMatch(text, @"\A每日工作台 · Gemini 旁听 \[[a-f0-9]{32}\]。\r?\n本批摘要：") ||
                text.StartsWith("每日工作台 · Gemini 旁听。请执行 ", StringComparison.Ordinal) ||
                text.StartsWith("每日工作台 · Gemini 旁听。\n本批摘要：", StringComparison.Ordinal) ||
                text.StartsWith("每日工作台 · Gemini 旁听。\r\n本批摘要：", StringComparison.Ordinal) ||
                text.StartsWith(Coordination.GeminiCommandPolicy + " 每日工作台 Gemini 旁听批次。", StringComparison.Ordinal))) return false;
            return Regex.IsMatch(text, @"--gemini-first-read " + Regex.Escape(workId) + @" [a-f0-9]{32}(?:\s|$)");
        }

        internal static bool IsCodexContextWrapper(string text)
        {
            if (String.IsNullOrEmpty(text)) return false;
            string value = text.TrimEnd();
            if (value.StartsWith("<codex_internal_context", StringComparison.Ordinal)) return true;
            bool environment = value.EndsWith("</environment_context>", StringComparison.Ordinal);
            if (environment && value.StartsWith("<environment_context>", StringComparison.Ordinal)) return true;
            return value.StartsWith("# AGENTS.md instructions for ", StringComparison.Ordinal) &&
                value.IndexOf("\n<INSTRUCTIONS>", StringComparison.Ordinal) >= 0 &&
                value.IndexOf("</INSTRUCTIONS>", StringComparison.Ordinal) >= 0 &&
                (environment || value.EndsWith("</INSTRUCTIONS>", StringComparison.Ordinal));
        }

        private static string RecordedReference(string context)
        {
            if (!IsShared(context)) return null;
            var match = Regex.Match(context, @"(?m)^引用消息编号：([A-Za-z0-9+/_:=-]+)$");
            return match.Success ? match.Groups[1].Value : null;
        }

        internal static string RecordedThreadRoot(string context)
        {
            if (context == null) return null;
            string header = IsBodyOnly(context) ? BodyOnlyHeader + "\n回复串：" : ThreadRootHeader;
            if (!context.StartsWith(header, StringComparison.Ordinal)) return null;
            var match = Regex.Match(context.Substring(header.Length), @"\A([A-Za-z0-9+/_:=-]{1,160})(?:\n|\z)");
            return match.Success ? match.Groups[1].Value : null;
        }

        internal object RecentWebDiscussion(string id, string query)
        {
            var replies = new List<ConversationMessage>();
            Dictionary<string, ConversationMessage> originals;
            Threads(id, out originals, saveReplyFiles: false);
            var timeline = originals.Values.Distinct().ToList();
            foreach (var contact in Binding(id).Contacts.Where(c => c.Agent == "Gemini" || c.Agent == "DeepSeek"))
            {
                if (!CanCollect(id, contact)) continue;
                replies.AddRange(timeline.Where(row => row.Author == contact.Agent && row.Thread == contact.Target &&
                    row.Source == contact.Target && !String.IsNullOrWhiteSpace(row.Text))
                    .OrderByDescending(row => ParseTime(row.RecordedAt)).Take(3));
            }
            return replies.OrderBy(row => ParseTime(row.RecordedAt)).Select(row => new {
                row.Id, row.Author, row.RecordedAt, row.Source, Summary = Summarize(row.Text, query, 360)
            }).ToArray();
        }

        // Plain-text form of RecentWebDiscussion for WorkBuddy task delivery. Scope is the
        // current work only; summaries are background and never alter the task body.
        internal string RecentWebDiscussionText(string id, string query, int cap)
        {
            var replies = new List<ConversationMessage>();
            Dictionary<string, ConversationMessage> originals;
            Threads(id, out originals, saveReplyFiles: false);
            var timeline = originals.Values.Distinct().ToList();
            foreach (var contact in Binding(id).Contacts.Where(c => c.Agent == "Gemini" || c.Agent == "DeepSeek"))
            {
                if (!CanCollect(id, contact)) continue;
                replies.AddRange(timeline.Where(row => row.Author == contact.Agent && row.Thread == contact.Target &&
                    row.Source == contact.Target && !String.IsNullOrWhiteSpace(row.Text))
                    .OrderByDescending(row => ParseTime(row.RecordedAt)).Take(3));
            }
            var text = new StringBuilder();
            foreach (var row in replies.OrderBy(row => ParseTime(row.RecordedAt)))
            {
                string line = row.Author + "：" + Summarize(row.Text, query, 360);
                if (text.Length + line.Length + 1 > cap) break;
                if (text.Length != 0) text.AppendLine();
                text.Append(line);
            }
            return text.ToString().Trim();
        }

        internal object CompressedTimeline(string id)
        {
            return Timeline(id).Select(x => new { x.Id, x.Author, x.RecordedAt, x.Source, x.DelegatedBy,
                x.ThreadRootId, Summary = Summarize(x.Text, "", 360) }).ToArray();
        }

        internal static bool TryBeijingTime(string value, out DateTimeOffset result)
        {
            result = default(DateTimeOffset);
            if (String.IsNullOrWhiteSpace(value)) return false;
            value = value.Trim();
            if (!Regex.IsMatch(value, @"^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}")) return false;
            var beijing = TimeSpan.FromHours(8);
            if (Regex.IsMatch(value, @"(?:[zZ]|[+-]\d{2}:?\d{2})$"))
            {
                DateTimeOffset instant;
                if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out instant) ||
                    instant.UtcDateTime > DateTime.MaxValue - beijing)
                    return false;
                result = instant.ToOffset(beijing);
                return true;
            }
            DateTime local;
            if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out local) ||
                local.Kind != DateTimeKind.Unspecified || local < DateTime.MinValue.AddHours(8))
                return false;
            result = new DateTimeOffset(local, beijing);
            return true;
        }

        private static DateTimeOffset ParseTime(string value)
        {
            DateTimeOffset date;
            return TryBeijingTime(value, out date) ? date : DateTimeOffset.MinValue;
        }

        private static bool CloseInTime(string a, string b)
        {
            DateTimeOffset x, y;
            return TryBeijingTime(a, out x) && TryBeijingTime(b, out y) &&
                Math.Abs((x - y).TotalMinutes) < 30;
        }

        private string[] RequestFiles(RequestItem req)
        {
            if (req.Attachments.Count == 0) return new string[0];
            string folderPath = dispatch.AttachmentFolder(req);
            return req.Attachments.Select(a => Path.Combine(folderPath, Path.GetFileName(a.StorageKey))).ToArray();
        }

        internal static string Receiver(string body, string selected)
        {
            var match = Speaker.Match(body ?? "");
            return match.Success ? Normalize(match.Groups[1].Value) : (Normalize(selected) ?? "Codex");
        }

        internal ConversationPlan Plan(WorkEvent item, string body, string recipient, string chosenId, bool allowReady, bool limitToBudget)
        {
            var rows = Timeline(item.WorkId);
            var candidates = new List<ConversationMessage>();
            var match = Reference.Match(body ?? "");
            var plan = new ConversationPlan { Recipient = recipient };
            if (match.Success)
            {
                plan.ReferenceProvider = Normalize(match.Groups[1].Value);
                plan.Topic = match.Groups[2].Value.Trim();
                var replies = rows.Where(m => m.Author == plan.ReferenceProvider).Reverse().ToList();
                string topic = Regex.Replace(plan.Topic, @"^(?:刚才|上次|那条|之前|这条|的)+|(?:来回答|的回答|的回复|回答|继续|分析|怎么).*$", "").Trim();
                var typed = replies.Where(m => topic.Length < 2 || m.Text.IndexOf(topic, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (typed.Count == 0 && topic.Contains("方案"))
                    typed = replies.Where(m => m.Text.Contains("方案") || m.Text.Contains("设计")).ToList();
                bool latest = Regex.IsMatch(match.Value, "刚才|刚刚|最新|上一条");
                candidates = (latest ? typed.Take(1) : typed.Take(5)).ToList();
                var picked = chosenId == null ? null : replies.FirstOrDefault(m => m.Id == chosenId);
                if (picked != null) candidates = new List<ConversationMessage> { picked };
                else if (chosenId != null) candidates.Clear();
                var source = Source(item.WorkId, plan.ReferenceProvider);
                bool active = plan.ReferenceProvider == "Codex" ?
                    coordination.ReadAssistant(item.WorkId).Any(turn => turn.Latest.Status == Coordination.Accepted ||
                        turn.Latest.Status == Coordination.Queued || turn.Latest.Status == Coordination.Sending ||
                        turn.Latest.Status == Coordination.PlanReady) :
                    dispatch.Read().Any(r => r.WorkId == item.WorkId && r.Destination == plan.ReferenceProvider &&
                        (r.State == "待转交" || r.State == "处理中" || r.State == "已转交"));
                bool sourcePending = source != null && source.State != "已同步" &&
                    !(plan.ReferenceProvider == "Gemini" && source.State == GeminiReceiptSync);
                if (!allowReady && (candidates.Count == 0 || (chosenId == null && latest && (active || sourcePending))))
                    plan.WaitReason = "等待 " + plan.ReferenceProvider + " " + (plan.Topic.Length == 0 ? "被引用的回复" : plan.Topic) + " 完成同步和压缩";
                plan.Candidates = candidates;
            }
            if (plan.WaitReason != null || candidates.Count > 1) return plan;
            var reference = candidates.SingleOrDefault();
            var confirmed = coordination.ReadSharedMemory(item.WorkId);
            var text = new StringBuilder(Envelope);
            var fileReport = new StringBuilder();
            text.Append("\n工作：").Append(item.Title);
            text.Append("\n已登记状态：").Append(item.Status).Append("；下一步：").Append(item.Next);
            if (!String.IsNullOrWhiteSpace(confirmed))
                text.Append("\n用户已确认的共享记忆：").Append(Abbreviate(confirmed, 1000));
            if (allowReady && match.Success)
                text.Append("\n用户要求按已就绪资料先答；可能缺少目标原回复。");
            if (reference != null)
            {
                text.Append("\n指定参考（压缩）：").Append(Summarize(reference.Text, plan.Topic, 760));
                text.Append("\n参考出处：").Append(reference.Source ?? reference.Id);
                text.Append("\n引用消息编号：").Append(reference.Id);
                text.Append("\n若与引用回复存在明确分歧，用独立行「分歧：」简述结论差异，并给出两边的依据。");
                var quote = ExactQuote.Match(body);
                if (Regex.IsMatch(body, "逐句|逐字|核对原话"))
                {
                    if (quote.Success && reference.Text.Contains(quote.Groups["q"].Value))
                        text.Append("\n用户指定逐句核对的原文：").Append(quote.Groups["q"].Value);
                    else if (!allowReady)
                    {
                        plan.WaitReason = "请用引号标出需逐句核对的原文片段。";
                        return plan;
                    }
                }
            }
            var compact = Source(item.WorkId, "Codex");
            if (compact != null && !String.IsNullOrWhiteSpace(compact.Compact))
                text.Append("\nCodex 压缩记录：").Append(Summarize(compact.Compact, body, 350));
            foreach (var dispute in Disputes(item.WorkId).Take(2))
                text.Append("\n未裁定分歧：").Append(dispute.Label).Append("；").Append(Abbreviate(dispute.Evidence, 180));
            foreach (var reply in rows.Where(x => x.Id != (reference == null ? null : reference.Id)).Reverse().Take(6).Reverse())
            {
                if (text.Length > 3650) break;
                text.Append("\n").Append(reply.Author).Append(" 要点：").Append(Summarize(reply.Text, body, 240));
                if (reply.Source != null) text.Append("（出处 ").Append(reply.Source).Append("）");
            }
            {
                var paths = (reference == null ? Enumerable.Empty<string>() : reference.Files ?? new string[0]).ToList();
                var summary = store.Read(WorkStore.Now.Date);
                List<WorkEvent> history;
                if (summary.History.TryGetValue(item.WorkId, out history))
                    paths.AddRange(history.AsEnumerable().Reverse().Take(8).SelectMany(e =>
                        new[] { e.Link, e.EvidenceLink }.Concat(MilestoneDetail.FromWork(e).Select(d => d.Link)))
                        .Where(link => link != null && MatchesDocument(body, link)));
                foreach (string path in paths.Select(UseLocalFile).Where(path => path != null).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var file = new FileInfo(path);
                    if (!file.Exists) { fileReport.Append("\n未附（本机缺失）：").Append(file.Name); continue; }
                    if (!limitToBudget || file.Length <= FileBudget)
                        plan.Attachments.Add(new RequestFileDraft { Name = file.Name, SourcePath = path });
                    else
                    {
                        byte[] slice;
                        string ranges;
                        if (TrySlice(file, body, out slice, out ranges))
                        {
                            plan.Attachments.Add(new RequestFileDraft { Name = file.Name + ".相关片段.txt", ImageBytes = slice });
                            fileReport.Append("\n已附部分：").Append(file.Name).Append(" ").Append(ranges).Append("；未附完整文件。");
                        }
                        else if (!allowReady)
                        {
                            plan.WaitReason = "无法可靠定位超限文件的相关范围：" + file.Name + "。请在问题中注明关键词或使用「按已有内容先答」。";
                            break;
                        }
                        else fileReport.Append("\n未附（无法定位超限文件范围）：").Append(file.Name);
                    }
                }
            }
            string report = Abbreviate(fileReport.ToString(), 1100);
            plan.Context = Abbreviate(text.ToString(), Coordination.SharedWorkContextLimit - report.Length) + report;
            return plan;
        }

        private static bool MatchesDocument(string body, string path)
        {
            string local = UseLocalFile(path);
            if (local == null) return false;
            string name = Path.GetFileNameWithoutExtension(local);
            return name.Length >= 2 && body.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string UseLocalFile(string path)
        {
            Uri uri;
            return !String.IsNullOrWhiteSpace(path) && Uri.TryCreate(path, UriKind.Absolute, out uri) && uri.IsFile && !uri.IsUnc
                ? uri.LocalPath : null;
        }

        private static bool TrySlice(FileInfo file, string body, out byte[] bytes, out string ranges)
        {
            bytes = null;
            ranges = null;
            if (!new[] { ".txt", ".md", ".csv", ".tsv", ".jsonl", ".log" }.Contains(file.Extension.ToLowerInvariant())) return false;
            var terms = ExactQuote.Matches(body).Cast<Match>().Select(m => m.Groups["q"].Value).Where(s => s.Length >= 2).ToArray();
            if (terms.Length == 0) return false;
            var output = new List<string>();
            var found = new List<int>();
            int line = 0;
            try
            {
                using (var reader = new StreamReader(RequestFileDraft.OpenSource(file.FullName), new UTF8Encoding(false, true)))
                {
                    string part;
                    while ((part = reader.ReadLine()) != null)
                    {
                        line++;
                        if (line == 1 && (file.Extension == ".csv" || file.Extension == ".tsv")) output.Add(part);
                        if (!terms.Any(term => part.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                        found.Add(line);
                        output.Add("第 " + line + " 行\t" + Abbreviate(part, 3000));
                        if (found.Count >= 60 || line >= 2000000) break;
                    }
                }
            }
            catch (DecoderFallbackException) { return false; }
            if (found.Count == 0) return false;
            ranges = "命中行 " + String.Join(",", found.Take(12)) + (found.Count > 12 ? " 等" : "");
            bytes = Encoding.UTF8.GetBytes(String.Join("\n", output));
            return true;
        }

        private static string Summarize(string text, string query, int cap)
        {
            var sentences = Regex.Split(text ?? "", @"(?<=[。！？；])|\r?\n")
                .Select(s => s.Trim()).Where(s => s.Length > 2).Distinct().ToArray();
            var terms = Regex.Matches(query ?? "", @"[A-Za-z0-9_-]{3,}|[\u3400-\u9fff]{2,6}").Cast<Match>()
                .Select(x => x.Value).Distinct().Take(16).ToArray();
            var selected = sentences.Select((s, i) => new { Text = s, Position = i,
                Score = terms.Count(w => s.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) * 4 +
                    (Regex.IsMatch(s, @"决定|证据|分歧|待验证|口径|目标|方案|风险|限制|结论|结果|下一步|\d") ? 2 : 0) + (i == 0 ? 1 : 0) })
                .OrderByDescending(x => x.Score).ThenBy(x => x.Position).Take(4).OrderBy(x => x.Position)
                .Select(x => Abbreviate(x.Text, Math.Max(80, cap / 3))).ToArray();
            var result = selected.Length == 0 ? Abbreviate(text, cap) : Abbreviate(String.Join(" / ", selected), cap);
            if (!String.IsNullOrWhiteSpace(text) && (result == text.Trim() ||
                Regex.Replace(result, @"\s| / ", "") == Regex.Replace(text.Trim(), @"\s", "")))
            {
                var fragments = Regex.Matches(text, @"[A-Za-z0-9_.%-]+|[\u3400-\u9fff]{2,5}")
                    .Cast<Match>().Select(m => m.Value).Distinct().Take(12).ToArray();
                return fragments.Length > 1 ? "关键信息词：" + Abbreviate(String.Join(" · ", fragments), Math.Min(cap - 6, 110)) :
                    "短回复要点：" + Abbreviate(result, Math.Min(cap - 7, 22));
            }
            return result;
        }

        internal static string Abbreviate(string text, int cap)
        {
            if (String.IsNullOrEmpty(text) || text.Length <= cap) return text ?? "";
            int end = cap - 1;
            if (Char.IsHighSurrogate(text[end - 1])) end--;
            return text.Substring(0, end) + "…";
        }
    }
}
