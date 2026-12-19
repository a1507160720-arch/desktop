using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed partial class UiReviewLoop
    {
        private const string DotGrantPurpose = "dot-plan";
        private const string DotStepPurpose = "dot-step";

        private sealed class DotGrant
        {
            public string Id { get; set; }
            public string EnabledAt { get; set; }
            public string WorkId { get; set; }
            public string RootPostId { get; set; }
            public string PlanDigest { get; set; }
            public string DotTarget { get; set; }
            public string WorkBuddyTarget { get; set; }
            public string ExecuteTarget { get; set; }
            public string ReviewTarget { get; set; }
        }

        private sealed class DotStepGrant
        {
            public DotGrant Grant { get; set; }
            public string OrderDigest { get; set; }
            public string Page { get; set; }
            public string Phase { get; set; }
            public string SourceDecision { get; set; }
        }

        internal sealed class DotAuthorization
        {
            public string Decision { get; set; }
            public string Authority { get; set; }
            public string GrantId { get; set; }
            public string EnabledAt { get; set; }
            public string WorkId { get; set; }
            public string RootPostId { get; set; }
            public string PostId { get; set; }
            public string Ticket { get; set; }
            public string Page { get; set; }
            public string SourcePostId { get; set; }
            public string SourceReplyId { get; set; }
            public string SourceDecision { get; set; }
            public string ClaimCommand { get; set; }
        }

        internal void SaveAndEnableAuthorized(UiReviewLoopPlan plan, IUiReviewLoopTransport transport, bool? manualOnly = null, bool newWorkflow = false)
        {
            ValidatePlan(plan);
            Locked(plan.WorkId, () => {
                RequireLegacyPaused(plan.WorkId);
                RequireNoSinglePagePilot(plan.RootPostId);
                var run = UpdatePlan(Load(plan.WorkId), plan, newWorkflow);
                if (run.Retryable) throw new InvalidDataException("请核对本单回复，再选择重办当前步骤。");
                transport.Validate(plan.WorkId, plan.RootPostId, plan.Reviewer, plan.Implementer);
                var grant = new DotGrant {
                    Id = Guid.NewGuid().ToString("N"),
                    EnabledAt = clock().ToString("o", CultureInfo.InvariantCulture),
                    WorkId = plan.WorkId, RootPostId = plan.RootPostId, PlanDigest = RecordDigest(plan),
                    DotTarget = UsesDot(plan) ? transport.ResolveTarget(plan.WorkId, "Dot") : null,
                    ExecuteTarget = transport.ResolveTarget(plan.WorkId, plan.Implementer),
                    ReviewTarget = transport.ResolveTarget(plan.WorkId, plan.Reviewer)
                };
                run.DotGrant = Seal(grant, plan.WorkId, DotGrantPurpose);
                run.Enabled = true;
                if (manualOnly.HasValue) run.ManualOnly = manualOnly.Value;
                run.Started = true;
                run.EnabledAt = grant.EnabledAt;
                run.Detail = run.Active == null ? "当前循环已授权，等待检查。" : "当前循环已授权，保留已登记工单。";
                Store(run);
                return true;
            });
        }

        private static string RecordDigest(object record)
        {
            return DispatchQueue.DotHash(new JavaScriptSerializer().Serialize(record));
        }

        private static byte[] GrantEntropy(string workId, string purpose)
        {
            return Encoding.UTF8.GetBytes("DailyWorkDesk.UiReviewLoop/v1/" + purpose + "/" + workId);
        }

        private static string Seal(object record, string workId, string purpose)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(record));
            return Convert.ToBase64String(ProtectedData.Protect(utf8, GrantEntropy(workId, purpose), DataProtectionScope.CurrentUser));
        }

        private static T Unseal<T>(string value, string workId, string purpose) where T : class
        {
            if (!String.IsNullOrEmpty(value))
            {
                try
                {
                    byte[] utf8 = ProtectedData.Unprotect(Convert.FromBase64String(value), GrantEntropy(workId, purpose), DataProtectionScope.CurrentUser);
                    var record = new JavaScriptSerializer().Deserialize<T>(Encoding.UTF8.GetString(utf8));
                    if (record != null) return record;
                }
                catch (CryptographicException) { }
                catch (FormatException) { }
                catch (ArgumentException) { }
            }
            throw new InvalidDataException("工作台授权记录无法核验。");
        }

        private static bool UsesDot(UiReviewLoopPlan plan)
        {
            return plan.Implementer == DispatchQueue.DotDestination || plan.Reviewer == DispatchQueue.DotDestination;
        }

        private static bool SameTargets(DotGrant grant, UiReviewLoopPlan plan, IUiReviewLoopTransport transport)
        {
            if (grant.ExecuteTarget == null && grant.ReviewTarget == null)
                return UsesDot(plan) && (plan.Reviewer == "WorkBuddy" || plan.Implementer == "WorkBuddy") &&
                    grant.DotTarget == transport.ResolveTarget(plan.WorkId,"Dot") &&
                    grant.WorkBuddyTarget == transport.ResolveTarget(plan.WorkId,"WorkBuddy");
            return grant.ExecuteTarget == transport.ResolveTarget(plan.WorkId,plan.Implementer) &&
                grant.ReviewTarget == transport.ResolveTarget(plan.WorkId,plan.Reviewer);
        }

        private static DotGrant RequireGrant(Run run, IUiReviewLoopTransport transport)
        {
            var plan = run.Plan;
            var grant = Unseal<DotGrant>(run.DotGrant, plan.WorkId, DotGrantPurpose);
            if (!PostKey.IsMatch(grant.Id ?? "") || grant.WorkId != plan.WorkId || grant.RootPostId != plan.RootPostId ||
                grant.PlanDigest != RecordDigest(plan) ||
                !SameTargets(grant, plan, transport))
                throw new InvalidDataException("循环方案或绑定已变化，请在工作台确认当前范围后启用。");
            return grant;
        }

        private static void AuthorizeStep(Run run, UiReviewLoopOrder order, IUiReviewLoopTransport transport)
        {
            run.DotStepGrant = null;
            if (String.IsNullOrEmpty(run.DotGrant)) return;
            var grant = RequireGrant(run, transport);
            if (order.Member != DispatchQueue.DotDestination) return;
            order.DotGrantId = grant.Id;
            order.Body += "\n工作台启用时已记录本循环的委托授权。领取前，可用正式工作台命令 --ui-review-loop-verify-dot " +
                order.WorkId + " " + order.PostId + " 核对当前原单。仅执行这张工单的范围。";
            if (order.Body.Length > WorkGroupLedger.MessageLimit)
                throw new InvalidDataException("附加授权说明后任务正文超过 6000 字。请缩短模板后重新启用。");
            run.DotStepGrant = Seal(new DotStepGrant { Grant = grant, OrderDigest = RecordDigest(order),
                Page = run.Plan.Pages[run.Index], Phase = run.Phase, SourceDecision = run.SourceDecision },
                order.WorkId, DotStepPurpose);
        }

        internal DotAuthorization VerifyDotAuthorization(WorkStore store, string workId, string postId)
        {
            return WithDotAuthorization(store, workId, postId, receipt => receipt);
        }

        internal T WithDotAuthorization<T>(WorkStore store, string workId, string postId, Func<DotAuthorization, T> apply)
        {
            return Locked(workId, () => {
                var run = Load(workId);
                if (run == null || !run.Enabled || !run.Published || run.Active == null ||
                    run.Active.PostId != postId || run.Active.Member != DispatchQueue.DotDestination ||
                    String.IsNullOrEmpty(run.Active.DotGrantId))
                    throw new InvalidDataException("此单不是当前已启用且获授权的 Dot 步骤。");
                var transport = new UiReviewLoopTransport(store);
                var current = RequireGrant(run, transport);
                var order = run.Active;
                var step = Unseal<DotStepGrant>(run.DotStepGrant, workId, DotStepPurpose);
                if (step.Grant == null || step.Grant.Id != order.DotGrantId || step.Grant.WorkId != workId ||
                    step.Grant.RootPostId != order.RootPostId || order.RootPostId != run.Plan.RootPostId ||
                    step.Grant.PlanDigest != current.PlanDigest ||
                    step.Phase != run.Phase || step.Page != run.Plan.Pages[run.Index] ||
                    step.OrderDigest != RecordDigest(order) || step.Grant.DotTarget != order.Target ||
                    step.Grant.DotTarget != transport.ResolveTarget(workId, "Dot") ||
                    !SameTargets(step.Grant, run.Plan, transport))
                    throw new InvalidDataException("这一步的原帖、页面或执行授权已变化。");
                string ticket = transport.VerifyPendingDotOrder(order, step.SourceDecision);
                return apply(new DotAuthorization { Decision = "authorized", Authority = "WorkbenchEnable",
                    GrantId = step.Grant.Id, EnabledAt = step.Grant.EnabledAt, WorkId = workId, RootPostId = order.RootPostId,
                    PostId = postId, Ticket = ticket, Page = step.Page,
                    SourcePostId = order.SourcePostId, SourceReplyId = order.SourceReplyId, SourceDecision = step.SourceDecision,
                    ClaimCommand = "--dot-group-claim " + workId + " " + postId });
            });
        }
    }
}
