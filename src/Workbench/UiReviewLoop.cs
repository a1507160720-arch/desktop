using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class UiReviewLoopPlan
    {
        public string WorkId { get; set; }
        public string RootPostId { get; set; }
        public string Reviewer { get; set; }
        public string Implementer { get; set; }
        public string[] Pages { get; set; }
        public string ReviewInstructions { get; set; }
        public string ImplementationInstructions { get; set; }
        public int IntervalMinutes { get; set; }
        public int MaxRevisions { get; set; }
    }

    internal sealed class UiReviewLoopStatus
    {
        public bool Enabled { get; set; }
        public bool ManualOnly { get; set; }
        public string State { get; set; }
        public string Page { get; set; }
        public string Detail { get; set; }
        public string NextCheck { get; set; }
        public string RootPostId { get; set; }
        public string ActivePostId { get; set; }
        public bool CanRetry { get; set; }
        public bool DotAuthorizationActive { get; set; }
        public bool HasStarted { get; set; }
        public int PassedPages { get; set; }
        public int IntervalMinutes { get; set; }
    }

    internal sealed class UiReviewLoopOrder
    {
        internal bool IsCoordinationPilot;
        public string WorkId { get; set; }
        public string RootPostId { get; set; }
        public string PostId { get; set; }
        public string Member { get; set; }
        public string Target { get; set; }
        public string Body { get; set; }
        public string SourcePostId { get; set; }
        public string SourceReplyId { get; set; }
        public string EnabledAt { get; set; }
        public string DotGrantId { get; set; }
    }

    internal sealed class UiReviewLoopReceipt
    {
        public string State { get; set; }
        public string Id { get; set; }
        public string Text { get; set; }
    }

    internal interface IUiReviewLoopTransport
    {
        void Validate(string workId, string rootPostId, string reviewer, string implementer);
        string ResolveTarget(string workId, string member);
        void Publish(UiReviewLoopOrder order);
        UiReviewLoopReceipt Read(UiReviewLoopOrder order);
    }

    internal sealed partial class UiReviewLoop
    {
        private const string Execute = "execute";
        private const string Review = "review";
        private const int LimitBytes = 65536;
        private static readonly Regex WorkKey = new Regex(@"\A[a-z0-9][a-z0-9._-]{0,119}\z");
        private static readonly Regex PostKey = new Regex(@"\A[0-9a-f]{32}\z");
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly string root;
        private readonly string legacyRoot;
        private readonly Func<DateTimeOffset> clock;

        private sealed class Run
        {
            public UiReviewLoopPlan Plan { get; set; }
            public bool Enabled { get; set; }
            public bool ManualOnly { get; set; }
            public int Index { get; set; }
            public int Revision { get; set; }
            public string Phase { get; set; }
            public string Detail { get; set; }
            public string OrdinalDue { get; set; }
            public UiReviewLoopOrder Active { get; set; }
            public bool Published { get; set; }
            public string SourcePost { get; set; }
            public string SourceReply { get; set; }
            public string SourceDecision { get; set; }
            public bool Started { get; set; }
            public string EnabledAt { get; set; }
            public string[] PastRoots { get; set; }
            public bool Retryable { get; set; }
            public string DotGrant { get; set; }
            public string DotStepGrant { get; set; }
            public string ExecuteBinding { get; set; }
            public string ReviewBinding { get; set; }
        }

        internal UiReviewLoop(WorkStore store) : this(store.DirectoryPath, () => DateTimeOffset.Now) { }

        internal UiReviewLoop(string directory, Func<DateTimeOffset> clock)
        {
            root = Path.Combine(Path.GetFullPath(directory), "ui-review-loops-v2");
            legacyRoot = Path.Combine(Path.GetFullPath(directory), "ui-review-loops-v1");
            this.clock = clock;
        }

        private static UiReviewLoopPlan DefaultPlan(string workId)
        {
            return new UiReviewLoopPlan {
                WorkId = workId, Reviewer = "WorkBuddy", Implementer = "Dot",
                Pages = new string[0], IntervalMinutes = 30, MaxRevisions = 2,
                ReviewInstructions = "按本页验收要求核验交付证据。指出仍存在的具体问题。",
                ImplementationInstructions = "只处理当前页面。提交可定位的候选版本和本页验收证据。"
            };
        }

        internal UiReviewLoopPlan ReadPlan(string workId)
        {
            return Locked(workId, () => {
                var run = Load(workId);
                return run == null ? DefaultPlan(workId) : run.Plan;
            });
        }

        internal UiReviewLoopStatus ReadStatus(string workId)
        {
            return Locked(workId, () => Status(Load(workId)));
        }

        internal void Save(UiReviewLoopPlan plan, bool? manualOnly = null, bool newWorkflow = false)
        {
            ValidatePlan(plan);
            new WorkGroupLedger(Path.GetDirectoryName(root)).ReadPost(plan.WorkId, plan.RootPostId);
            Locked(plan.WorkId, () => {
                RequireLegacyPaused(plan.WorkId);
                var run = UpdatePlan(Load(plan.WorkId), plan, newWorkflow);
                if (manualOnly.HasValue) run.ManualOnly = manualOnly.Value;
                Store(run);
                return true;
            });
        }

        private Run UpdatePlan(Run run, UiReviewLoopPlan plan, bool newWorkflow)
        {
            if (newWorkflow && run != null && run.Phase != "done")
                throw new InvalidDataException("该工作已有协作流程，请打开当前流程继续编辑。");
            if (run == null || run.Plan.RootPostId != plan.RootPostId) RequireNoSinglePagePilot(plan.RootPostId);
                if (run == null)
                    run = new Run { Phase = Execute };
                else if (run.Phase == "done" && run.Plan.RootPostId != plan.RootPostId)
                {
                    var past = (run.PastRoots ?? new string[0]).Concat(new[] { run.Plan.RootPostId }).ToArray();
                    if (past.Contains(plan.RootPostId)) throw new InvalidDataException("该原帖的循环已经完成过。");
                    run = new Run { Phase = Execute, PastRoots = past };
                }
                else if (run.Plan.RootPostId != plan.RootPostId && run.Started)
                    throw new InvalidDataException("当前循环仍绑定原帖。请沿用原帖，完成后可另开试跑。");
                else if (run.Phase == "done")
                    throw new InvalidDataException("本原帖的循环已完成。新一轮请选用另一条原帖。");
                else if (run.Active != null || run.Index > 0 || run.SourceReply != null)
                {
                    var keep = run.Index + 1;
                    if (plan.Pages.Length < keep || !run.Plan.Pages.Take(keep).SequenceEqual(plan.Pages.Take(keep)))
                        throw new InvalidDataException("已经处理及当前页面须保留顺序。可编辑尚未开始的页面。");
                }
            bool changed = run.Plan != null && RecordDigest(run.Plan) != RecordDigest(plan);
            if (changed && run.Active != null && (!String.IsNullOrEmpty(run.Active.DotGrantId) || run.Plan.Reviewer != plan.Reviewer || run.Plan.Implementer != plan.Implementer))
                throw new InvalidDataException("请等当前已登记的工单结束后，再修改参与成员或授权范围。");
            if (changed && (run.Enabled || !String.IsNullOrEmpty(run.DotGrant)))
            {
                run.DotGrant = null;
                run.Enabled = false;
                run.Detail = "流程范围已更改。请授权并启用当前范围。";
            }
            run.Plan = plan;
            return run;
        }

        internal void RegisterSinglePagePilot(string workId, string rootPostId, Action register)
        {
            Locked(workId, () => {
                var run = Load(workId);
                if (run != null && (run.Plan.RootPostId == rootPostId ||
                    (run.PastRoots ?? new string[0]).Contains(rootPostId)))
                    throw new InvalidDataException("该原帖已用于协作流程，不能重复登记试跑。");
                register();
                return true;
            });
        }

        private void RequireNoSinglePagePilot(string rootPostId)
        {
            if (UiCoordinationPilot.HasRegisteredRoot(Path.GetDirectoryName(root), rootPostId))
                throw new InvalidDataException("该原帖已有协作试跑记录，请选择新的原帖。");
        }

        internal void SetEnabled(string workId, bool enabled, IUiReviewLoopTransport transport = null, string expectedRoot = null)
        {
            Locked(workId, () => {
                var run = Load(workId);
                RequireUiActionRoot(run, expectedRoot);
                if (run == null) throw new InvalidDataException("请先保存流程。");
                if (run.Phase == "done") throw new InvalidDataException("本次循环已完成。");
                bool legacy = IsLegacyOnly(workId);
                if (legacy && enabled) RequireLegacyPaused(workId);
                if (enabled)
                {
                    if (run.Retryable) throw new InvalidDataException("请核对本单回复，再选择重办当前步骤。");
                    RequireNoSinglePagePilot(run.Plan.RootPostId);
                    transport.Validate(workId, run.Plan.RootPostId, run.Plan.Reviewer, run.Plan.Implementer);
                    if (!run.Enabled)
                    {
                        run.EnabledAt = clock().ToString("o", CultureInfo.InvariantCulture);
                        run.ExecuteBinding = transport.ResolveTarget(workId,run.Plan.Implementer);
                        run.ReviewBinding = transport.ResolveTarget(workId,run.Plan.Reviewer);
                    }
                }
                run.Enabled = enabled;
                if (!enabled) run.DotGrant = null;
                if (enabled) run.Started = true;
                if (run.Detail == null || enabled) run.Detail = enabled ? "等待检查。" : null;
                Store(run, legacy && !enabled ? legacyRoot : root);
                return true;
            });
        }

        internal void SetManualOnly(string workId, bool manualOnly, string expectedRoot)
        {
            Locked(workId, () => {
                var run = Load(workId, includeLegacy: false);
                RequireUiActionRoot(run, expectedRoot);
                if (run == null || !run.Enabled)
                    throw new InvalidDataException("请先授权并启用当前循环。");
                if (run.ManualOnly != manualOnly)
                {
                    run.ManualOnly = manualOnly;
                    Store(run);
                }
                return true;
            });
        }

        internal void RetryBlocked(string workId, IUiReviewLoopTransport transport, string expectedRoot = null)
        {
            Locked(workId, () => {
                var run = Load(workId);
                RequireUiActionRoot(run, expectedRoot);
                if (run == null || !run.Retryable || run.Enabled || run.Active == null || !run.Published)
                    throw new InvalidDataException("只有已核实收到、仍需补证或格式有误的回复可以重办。");
                var receipt = transport.Read(run.Active);
                if (receipt.State != "returned" || String.IsNullOrWhiteSpace(receipt.Id))
                    throw new InvalidDataException("尚未核实原单回复，保留原工单。");
                transport.Validate(workId, run.Plan.RootPostId, run.Plan.Reviewer, run.Plan.Implementer);
                run.Active = null;
                run.Published = false;
                run.Retryable = false;
                run.Enabled = true;
                run.EnabledAt = clock().ToString("o", CultureInfo.InvariantCulture);
                run.OrdinalDue = null;
                run.Detail = "已确认重办当前步骤。原工单和原回复均可在原帖查看。";
                Store(run);
                return true;
            });
        }

        internal IEnumerable<string> WorkIds()
        {
            return Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.json")
                .Select(Path.GetFileNameWithoutExtension).Where(id => WorkKey.IsMatch(id)).ToArray() : new string[0];
        }

        internal void RecordWakeDetail(string workId, string postId, string detail)
        {
            Locked(workId, () => {
                var run = Load(workId);
                if (run != null && run.Enabled && run.Active != null &&
                    run.Active.PostId == postId && run.Active.Member == DispatchQueue.DotDestination &&
                    run.Detail != detail)
                {
                    run.Detail = detail;
                    Store(run);
                }
                return true;
            });
        }

        internal object PrepareDotWake(WorkStore store, string workId, string postId)
        {
            return Locked(workId, () => {
                var run = Load(workId);
                if (run == null || !run.Enabled || run.Active == null || !run.Published ||
                    run.Active.PostId != postId || run.Active.Member != DispatchQueue.DotDestination)
                    throw new InvalidDataException("仅可核对本循环当前已登记的 Dot 工单。");
                var data = store.DirectoryPath;
                var ledger = new WorkGroupLedger(data);
                var route = new Coordination(store).CodexRouteFor(workId);
                if (!CodexDotWake.Enabled(data) ||
                    route == null || !CodexDotWake.Supports(workId, "codex://threads/" + route.ThreadId))
                    throw new InvalidDataException("循环原帖未启用当前工作已授权的 Dot 唤醒。");
                var post = ledger.ReadPost(workId, postId);
                if (!String.IsNullOrEmpty(post.LoopDotGrantId))
                {
                    VerifyDotAuthorization(store, workId, postId);
                    if (post.DotWakeMode != CodexDotWake.LoopMode)
                    {
                        if (!String.IsNullOrEmpty(post.DotWakeMode))
                            throw new InvalidDataException("原工单已有其他唤醒方式。");
                        post.DotWakeMode = CodexDotWake.LoopMode;
                        ledger.Save(post);
                    }
                    CodexDotWake.EnsureFastIndex(data, post);
                    return CodexDotWake.RelayGate(store, post.Id, false);
                }
                var original = CodexDotWake.ReadIndexedPost(data, run.Plan.RootPostId);
                if (original.WorkId != workId)
                    throw new InvalidDataException("唤醒原帖归属于其他工作。");
                var delivery = post.Deliveries.Single();
                var ticket = new DispatchQueue(store).DotTask(workId, delivery.Ticket);
                if (post.LoopRootPostId != original.Id || delivery.Member != run.Active.Member ||
                    delivery.Target != run.Active.Target || post.Body != run.Active.Body ||
                    delivery.State != "已登记" || delivery.Ticket != WorkGroupLedger.QueueKey(post, delivery) ||
                    !DispatchQueue.IsTaskGroupDotRelay(ticket) || ticket.State != "待转交" ||
                    !PendingInbox.CanDispatch(PendingInbox.Read(data), ticket))
                    throw new InvalidDataException("原工单已处理或不符合此原帖绑定。");
                post.DotWakeMode = original.DotWakeMode;
                ledger.Save(post);
                CodexDotWake.EnsureFastIndex(data, post);
                return CodexDotWake.RelayGate(store, post.Id, false);
            });
        }

        internal bool ReserveWakeForActiveStep(WorkStore store, GroupPost post, Func<bool> reserve)
        {
            if (!String.IsNullOrEmpty(post.LoopDotGrantId))
                return WithDotAuthorization(store, post.WorkId, post.Id, receipt => reserve());
            return Locked(post.WorkId, () => {
                var run = Load(post.WorkId);
                if (run == null || !run.Enabled || !run.Published || run.Active == null ||
                    run.Plan.RootPostId != post.LoopRootPostId || run.Active.PostId != post.Id ||
                    run.Active.Member != DispatchQueue.DotDestination ||
                    !CodexDotWake.Enabled(store.DirectoryPath))
                    throw new InvalidDataException("循环暂停或已推进，此步骤不能再唤醒。");
                var original = CodexDotWake.ReadIndexedPost(store.DirectoryPath, post.LoopRootPostId);
                if (original.WorkId != post.WorkId)
                    throw new InvalidDataException("唤醒原帖归属于其他工作。");
                return reserve();
            });
        }

        internal UiReviewLoopStatus Tick(string workId, IUiReviewLoopTransport transport, bool manual = false, string expectedRoot = null)
        {
            return Locked(workId, () => {
                var run = Load(workId, includeLegacy: false);
                RequireUiActionRoot(run, expectedRoot);
                if (run == null) return Status(Load(workId));
                if (!run.Enabled || (!manual && run.ManualOnly)) return Status(run);
                var now = clock();
                if (!manual && !Due(run, now) && (run.Active == null || (run.Published && run.Phase == Execute)))
                    return Status(run);
                string previous = new JavaScriptSerializer().Serialize(run);
                try
                {
                    transport.Validate(workId, run.Plan.RootPostId, run.Plan.Reviewer, run.Plan.Implementer);
                    if (!String.IsNullOrEmpty(run.DotGrant)) RequireGrant(run, transport);
                    else if ((run.ExecuteBinding != null || run.ReviewBinding != null) &&
                        (run.ExecuteBinding != transport.ResolveTarget(workId,run.Plan.Implementer) ||
                         run.ReviewBinding != transport.ResolveTarget(workId,run.Plan.Reviewer)))
                        throw new InvalidDataException("启用后成员已换绑，请核对原帖。");
                    else if (run.ExecuteBinding == null && !(UsesDot(run.Plan) &&
                            (run.Plan.Reviewer == "WorkBuddy" || run.Plan.Implementer == "WorkBuddy")))
                        throw new InvalidDataException("缺少启用时的绑定记录，请重新启用。");
                    TickRun(run, transport, now, manual);
                }
                catch (InvalidDataException error)
                {
                    Stop(run, error.Message);
                }
                catch (IOException)
                {
                    // The same persisted order is inspected again. Changing its ID could duplicate dispatch.
                    run.Detail = "本机记录暂不可读，将按原单重新核对。";
                }
                if (new JavaScriptSerializer().Serialize(run) != previous) Store(run);
                return Status(run);
            });
        }

        private void TickRun(Run run, IUiReviewLoopTransport transport, DateTimeOffset now, bool manual)
        {
            if (run.Active != null && !run.Published)
            {
                transport.Publish(run.Active);
                run.Published = true;
                run.Detail = run.Phase == Review ? "验收已登记，等待原帖回执。" : "执行已登记，等待原帖交付。";
                return;
            }
            if (run.Active == null)
            {
                if (!manual && !Due(run, now)) return;
                if (run.Phase == Execute && run.Revision > run.Plan.MaxRevisions)
                {
                    Stop(run, "本页已达到返工上限。可调整上限后继续。");
                    return;
                }
                var order = CreateOrder(run);
                order.Target = transport.ResolveTarget(order.WorkId, order.Member);
                var bridge = transport as IFlowHandoff;
                if (bridge != null) bridge.Prepare(order, run.Phase==Review ? run.Plan.ReviewInstructions :
                    run.Plan.ImplementationInstructions, run.Phase==Review);
                AuthorizeStep(run, order, transport);
                run.Active = order;
                run.Published = false;
                if (run.Phase == Execute) SetDue(run, now);
                Store(run);
                transport.Publish(run.Active);
                run.Published = true;
                run.Detail = run.Phase == Review ? "验收已登记，等待原帖回执。" : "执行已登记，等待原帖交付。";
                return;
            }
            if (run.Phase == Execute && !manual && !Due(run, now)) return;
            var receipt = transport.Read(run.Active);
            if (receipt.State == "blocked")
            {
                Stop(run, "当前工单受阻，请查看原帖状态。");
                return;
            }
            if (receipt.State != "returned")
            {
                if (run.Phase == Execute && Due(run, now)) SetDue(run, now);
                return;
            }
            if (String.IsNullOrWhiteSpace(receipt.Id))
                throw new InvalidDataException("回执缺少原生编号，流程已暂停。");
            string decision;
            try { decision = ReadDecision(run, receipt.Text); }
            catch (InvalidDataException error)
            {
                run.Retryable = true;
                Stop(run, error.Message);
                return;
            }
            if (decision == "WAIT")
            {
                run.Retryable = true;
                Stop(run, "验收证据不足。补齐证据后可重办验收。");
                return;
            }
            string currentPost = run.Active.PostId;
            run.Active = null;
            run.Published = false;
            if (decision == "READY")
            {
                SetSource(run, currentPost, receipt);
                run.SourceDecision = decision;
                run.Phase = Review;
                run.OrdinalDue = null;
                run.Detail = "已关联交付，准备本页验收。";
            }
            else
            {
                SetSource(run, currentPost, receipt);
                run.SourceDecision = decision;
                if (decision == "PASS")
                {
                    run.Index++;
                    run.Revision = 0;
                }
                else run.Revision++;
                run.OrdinalDue = null;
                run.Phase = run.Index == run.Plan.Pages.Length ? "done" : Execute;
                run.Detail = run.Phase == "done" ? "全部页面已通过验收。" :
                    decision == "PASS" ? "本页通过，准备下一页。" : "验收未通过，准备返工当前页。";
                if (run.Phase == "done") run.Enabled = false;
            }
        }

        internal static readonly string[] TemplateVariables = { "{{当前任务}}", "{{上轮回执}}", "{{修改意见}}", "{{上轮单图}}", "{{上轮正文}}" };

        internal static string RenderTemplate(string template, string page, string sourceReply, string sourceDecision)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal) {
                { TemplateVariables[0], page },
                { "{{当前页面}}", page },
                { TemplateVariables[1], sourceReply == null ? "暂无上轮回执。" : "上轮已核实回执编号 " + sourceReply },
                { TemplateVariables[2], sourceDecision == "REWORK" && sourceReply != null ?
                    "查看原帖回执 " + sourceReply + " 中的返工意见。" : "暂无本页返工意见。" }
            };
            return Regex.Replace(template, @"\{\{(?:当前任务|当前页面|上轮回执|修改意见)\}\}", match => values[match.Value]);
        }

        private static string ReadDecision(Run run, string text)
        {
            string[] lines = (text ?? "").Trim().Replace("\r\n", "\n").Split('\n');
            bool review = run.Phase == Review;
            string marker = (review ? "DWD-REVIEW " : "DWD-UI-RESULT ") + run.Active.PostId + " ";
            string first = lines[0].Trim();
            var values = review ? new[] { "PASS", "REWORK", "WAIT" } : new[] { "READY" };
            string decision = values.SingleOrDefault(value => first == marker + value);
            if (decision == null || !lines.Skip(1).Any(line => !String.IsNullOrWhiteSpace(line))
                || lines.Skip(1).Any(line => line.TrimStart().StartsWith(marker, StringComparison.Ordinal)))
                throw new InvalidDataException("已归集回复，但缺少与本单一致的结构化结论和证据。请在原帖核对。");
            return decision;
        }

        private static void SetSource(Run run, string post, UiReviewLoopReceipt receipt)
        {
            run.SourcePost = post;
            run.SourceReply = receipt.Id;
        }

        private static UiReviewLoopOrder CreateOrder(Run run)
        {
            var plan = run.Plan;
            bool review = run.Phase == Review;
            var order = new UiReviewLoopOrder {
                WorkId = plan.WorkId, RootPostId = plan.RootPostId,
                PostId = Guid.NewGuid().ToString("N"), Member = review ? plan.Reviewer : plan.Implementer,
                SourcePostId = run.SourcePost, SourceReplyId = run.SourceReply, EnabledAt = run.EnabledAt
            };
            order.Body = "智能体协作流程 · " + (review ? "验收" : (run.Revision == 0 ? "执行" : "返工")) +
                "\n当前任务：" + plan.Pages[run.Index] + "\n" +
                RenderTemplate(review ? plan.ReviewInstructions : plan.ImplementationInstructions,
                    plan.Pages[run.Index], run.SourceReply, run.SourceDecision) +
                "\n\n首行请原样使用以下格式（验收仅选一个结论），随后写明具体证据或缺项：\n" +
                (review ? "DWD-REVIEW " + order.PostId + " PASS / REWORK / WAIT\n" +
                    "PASS 代表核对通过。REWORK 代表验收未通过或需由执行人补证，须说明所缺材料。WAIT 代表需人工补齐证据。" :
                    "DWD-UI-RESULT " + order.PostId + " READY\n" +
                    "仅在已交付当前任务时写 READY。请附可核验的交付物和依据。");
            if (!String.IsNullOrWhiteSpace(run.SourceReply))
                order.Body += "\n\n用本机工作台命令 --conversation-group-post " + plan.WorkId + " " +
                    run.SourcePost + " 核对上一步。仅使用回执编号 " + run.SourceReply + " 对应的证据。";
            if (!String.IsNullOrWhiteSpace(run.EnabledAt))
                order.Body += "\n本单来自工作台已启用的循环。用本机工作台命令 --conversation-group-post " +
                    plan.WorkId + " " + order.PostId + " 查看 LoopRootPostId 和 LoopEnabledAt。上一步回执只提供证据。";
            if (order.Body.Length > WorkGroupLedger.MessageLimit)
                throw new InvalidDataException("展开后的任务正文超过 6000 字。请缩短模板后重新启用。");
            return order;
        }

        private static void RequireUiActionRoot(Run run, string expected)
        {
            if (expected != null && (run == null || run.Plan.RootPostId != expected))
                throw new InvalidDataException("所选原帖已不是正在运行的流程，请先查看当前原帖。");
        }

        private static void Stop(Run run, string detail)
        {
            run.Enabled = false;
            run.Detail = "受阻 · " + detail;
        }

        private static bool Due(Run run, DateTimeOffset now)
        {
            DateTimeOffset next;
            return !DateTimeOffset.TryParse(run.OrdinalDue, CultureInfo.InvariantCulture, DateTimeStyles.None, out next)
                || now >= next;
        }

        private static void SetDue(Run run, DateTimeOffset now)
        {
            run.OrdinalDue = now.AddMinutes(run.Plan.IntervalMinutes).ToString("o", CultureInfo.InvariantCulture);
        }

        private static UiReviewLoopStatus Status(Run run)
        {
            if (run == null) return new UiReviewLoopStatus { State = "草稿", Detail = "尚未保存。" };
            string state = run.Started ? "暂停" : "草稿";
            if (run.Phase == "done") state = "完成";
            else if (run.Detail != null && run.Detail.StartsWith("受阻", StringComparison.Ordinal)) state = "受阻";
            else if (run.Enabled)
                state = !run.Published ? "待派发" : run.Phase == Review ? "等待验收" : "等待交付";
            return new UiReviewLoopStatus { Enabled = run.Enabled, ManualOnly = run.ManualOnly, State = state,
                Page = run.Plan.Pages.ElementAtOrDefault(run.Index), Detail = run.Detail, NextCheck = run.OrdinalDue,
                RootPostId = run.Plan.RootPostId, ActivePostId = run.Active == null ? null : run.Active.PostId,
                CanRetry = run.Retryable, PassedPages = run.Index, IntervalMinutes = run.Plan.IntervalMinutes, HasStarted = run.Started, DotAuthorizationActive = run.Enabled && !String.IsNullOrEmpty(run.DotGrant) };
        }

        private static void ValidatePlan(UiReviewLoopPlan plan)
        {
            if (plan == null || !WorkKey.IsMatch(plan.WorkId ?? "") || !PostKey.IsMatch(plan.RootPostId ?? ""))
                throw new InvalidDataException("请选择本工作的有效原帖。");
            ValidateTaskDefinition(plan);
        }

        internal static void ValidateTaskDefinition(UiReviewLoopPlan plan)
        {
            if (!GroupFlowParticipants.ValidKey(plan.Reviewer) || !GroupFlowParticipants.ValidKey(plan.Implementer) ||
                plan.Reviewer == plan.Implementer)
                throw new InvalidDataException("请为验收和执行选择两个不同的群成员。");
            if (plan.IntervalMinutes < 1 || plan.IntervalMinutes > 1440 || plan.MaxRevisions < 0 || plan.MaxRevisions > 12)
                throw new InvalidDataException("检查间隔须为 1 至 1440 分钟，返工上限须为 0 至 12 次。");
            if (plan.Pages == null || plan.Pages.Length == 0 || plan.Pages.Length > 24 ||
                plan.Pages.Any(page => String.IsNullOrWhiteSpace(page) || page.Length > 100 || page.Any(Char.IsControl)) ||
                plan.Pages.Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Pages.Length)
                throw new InvalidDataException("请填写 1 至 24 个不同的任务名称，每项最多 100 字。");
            if (new[] { plan.ReviewInstructions, plan.ImplementationInstructions }
                .Any(instructions => String.IsNullOrWhiteSpace(instructions) || instructions.Length > 2000))
                throw new InvalidDataException("验收和执行内容不能为空，每段最多 2000 字。");
        }

        private T Locked<T>(string workId, Func<T> action)
        {
            if (!WorkKey.IsMatch(workId ?? "")) throw new InvalidDataException("工作编号无效。");
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.UiReviewLoop." +
                DispatchQueue.DotHash(legacyRoot.ToUpperInvariant() + "\n" + workId)))
            {
                try { if (!gate.WaitOne(5000)) throw new IOException("循环另有操作正在进行，请稍后再试。"); }
                catch (AbandonedMutexException) { }
                try { return action(); }
                finally { gate.ReleaseMutex(); }
            }
        }

        private bool IsLegacyOnly(string workId)
        {
            return !File.Exists(Path.Combine(root, workId + ".json")) &&
                File.Exists(Path.Combine(legacyRoot, workId + ".json"));
        }

        private void RequireLegacyPaused(string workId)
        {
            if (IsLegacyOnly(workId) && Load(workId).Enabled)
                throw new InvalidDataException("请先暂停正在运行的旧版循环，然后启用授权版。已派工单会保留。");
        }

        private Run Load(string workId, bool includeLegacy = true)
        {
            string path = Path.Combine(root, workId + ".json");
            if (includeLegacy && !File.Exists(path)) path = Path.Combine(legacyRoot, workId + ".json");
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > LimitBytes) throw new InvalidDataException("流程记录过大，请核对本机配置。");
            var run = new JavaScriptSerializer().Deserialize<Run>(File.ReadAllText(path, Utf8));
            ValidatePlan(run == null ? null : run.Plan);
            if (run.Plan.WorkId != workId || run.Index < 0 || run.Index > run.Plan.Pages.Length ||
                (run.Index == run.Plan.Pages.Length) != (run.Phase == "done") ||
                (run.Phase != Execute && run.Phase != Review && run.Phase != "done"))
                throw new InvalidDataException("流程记录与当前工作不一致。");
            return run;
        }

        private void Store(Run run, string folder = null)
        {
            var destination = folder ?? root;
            Directory.CreateDirectory(destination);
            string path = Path.Combine(destination, run.Plan.WorkId + ".json");
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                byte[] bytes = Utf8.GetBytes(new JavaScriptSerializer().Serialize(run));
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
