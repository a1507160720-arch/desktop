using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace DailyWorkDesk
{
    internal sealed partial class UiPilotRun
    {
        public string WorkId { get; set; }
        public string RootPostId { get; set; }
        public string CoordinatorTicket { get; set; }
        public string DotTicket { get; set; }
        public string Phase { get; set; }
        public UiPilotAction Active { get; set; }
        public string LastSourceReply { get; set; }
        public string FinalReply { get; set; }
        public string Detail { get; set; }
        public string NextProgressCheck { get; set; }
        public int ProgressIntervalMinutes { get; set; }
        public int CycleMinutes { get; set; }
        public int RepairCount { get; set; }
        public int MaxRepairs { get; set; }
    }

    internal sealed class UiPilotAction
    {
        public string Id { get; set; }
        public string Member { get; set; }
        public string Kind { get; set; }
        public string SourcePostId { get; set; }
        public string SourceReplyId { get; set; }
        public string Text { get; set; }
        public bool Published { get; set; }
        public string Ticket { get; set; }
    }

    internal sealed class UiPilotObservation
    {
        public string State { get; set; }
        public string ReplyId { get; set; }
        public string Text { get; set; }
        public bool EvidenceReady { get; set; }
        public string Missing { get; set; }
    }

    internal static class UiCoordinationPilotState
    {
        internal static void Advance(UiPilotRun run, UiPilotObservation dot, UiPilotObservation action)
        {
            if (run.Phase == "execute" && run.Active == null)
            {
                if (ReadyToRead(run, dot)) AdvanceDotReply(run, run.RootPostId, dot);
                return;
            }

            var active = run.Active;
            if (active == null || !active.Published || active.Kind != run.Phase ||
                !ReadyToRead(run, action))
                return;

            if (active.Kind == "review" && active.Member == "WorkBuddy")
                AdvanceReview(run, active.Id, action);
            else if ((active.Kind == "supplement" || active.Kind == "repair") && active.Member == "Dot")
                AdvanceDotReply(run, active.Id, action);
        }

        private static bool ReadyToRead(UiPilotRun run, UiPilotObservation result)
        {
            if (result == null) return false;
            if (result.State == "blocked")
            {
                Block(run, "原工单受阻，待核对具体原因。" + Description(result.Missing, result.Text));
                return false;
            }
            if (result.State != "returned") return false;
            if (String.IsNullOrWhiteSpace(result.ReplyId) || result.ReplyId.Any(Char.IsControl))
            {
                Block(run, "原工单已返回，但缺少可核对的原生回执编号。");
                return false;
            }
            if (String.Equals(run.LastSourceReply, result.ReplyId, StringComparison.Ordinal))
                return false;
            return true;
        }

        private static void AdvanceDotReply(UiPilotRun run, string sourcePost, UiPilotObservation result)
        {
            if (!result.EvidenceReady)
            {
                PrepareDotAction(run, "supplement", sourcePost, result.ReplyId,
                    Description(result.Missing, "核对并补齐原帖规定的交付证据。"));
                return;
            }

            PrepareReview(run, sourcePost, result.ReplyId, "");
        }

        private static void PrepareReview(UiPilotRun run, string sourcePost, string replyId, string correction)
        {
            string id = ActionId(run.RootPostId, "review", replyId);
            SetAction(run, new UiPilotAction {
                Id = id, Member = "WorkBuddy", Kind = "review", SourcePostId = sourcePost,
                SourceReplyId = replyId,
                Text = "独立验收「文件记录」候选版。核对已登记的原始截图、Gemini 设计参照、修改后截图和候选版标识。\n" +
                    "验收仅使用本次来源回执的证据，检查可见行为和原帖要求，并指出具体缺项。\n" +
                    "首行填写 DWD-REVIEW " + id + " PASS、REWORK 或 WAIT，三选一。下一行写明核验依据或具体缺项。\n" +
                    "证据不足使用 WAIT。已具备证据但行为不符合要求使用 REWORK。" + correction
            }, "已收到交付证据，待 WorkBuddy 独立验收。");
        }

        private static void AdvanceReview(UiPilotRun run, string sourcePost, UiPilotObservation result)
        {
            string prefix = "DWD-REVIEW " + sourcePost + " ";
            string[] lines = (result.Text ?? "").Replace("\r\n", "\n").Split('\n');
            string decision = lines[0].StartsWith(prefix, StringComparison.Ordinal) ?
                lines[0].Substring(prefix.Length) : null;
            string explanation = String.Join("\n", lines.Skip(1)).Trim();
            if ((decision != "PASS" && decision != "REWORK" && decision != "WAIT") ||
                explanation.Length == 0 || lines.Skip(1).Any(line =>
                    line.TrimStart().StartsWith(prefix, StringComparison.Ordinal)))
            {
                if (run.RepairCount >= run.MaxRepairs)
                {
                    Block(run, "已达到重验上限。现有验收回复缺少与本轮一致的结论或依据。");
                    return;
                }
                run.RepairCount++;
                PrepareReview(run, sourcePost, result.ReplyId,
                    "\n上一条原生回复缺少与本轮一致的格式或依据。请基于同一个候选补交可核验的结论。");
                return;
            }

            if (decision == "PASS")
            {
                run.Phase = "done";
                run.FinalReply = result.ReplyId;
                run.NextProgressCheck = null;
                run.Detail = "WorkBuddy 已验收通过，最终回执已关联原帖。";
                return;
            }

            PrepareDotAction(run, decision == "WAIT" ? "supplement" : "repair",
                sourcePost, result.ReplyId, Description(result.Missing, explanation));
        }

        private static void PrepareDotAction(UiPilotRun run, string kind, string sourcePost, string replyId, string missing)
        {
            if (run.RepairCount >= run.MaxRepairs)
            {
                Block(run, "已达到补证或返工上限。尚待处理：" + missing);
                return;
            }

            bool supplement = kind == "supplement";
            string id = ActionId(run.RootPostId, kind, replyId);
            run.RepairCount++;
            SetAction(run, new UiPilotAction {
                Id = id, Member = "Dot", Kind = kind, SourcePostId = sourcePost, SourceReplyId = replyId,
                Text = (supplement
                    ? "为「文件记录」本轮候选版补齐证据。沿用原交付，不重新领取或重复实施原工单。"
                    : "对「文件记录」本轮候选版执行验收要求范围内的返工，并核对修改结果。") +
                    "\n以下内容是关联回执中待核对的缺项：" + missing +
                    "\n仅交付本步骤的证据，保留原截图、Gemini 设计参照、修改后截图和候选版标识与原帖的关联。" +
                    "\n首行填写 DWD-UI-RESULT " + id + " READY，下一行写明实际补齐或修正的证据。"
            }, supplement ? "待 Dot 补齐验收证据。" : "待 Dot 修正本轮验收缺项。");
        }

        private static void SetAction(UiPilotRun run, UiPilotAction action, string detail)
        {
            run.Active = action;
            run.Phase = action.Kind;
            run.LastSourceReply = action.SourceReplyId;
            run.NextProgressCheck = null;
            run.Detail = detail;
        }

        private static void Block(UiPilotRun run, string detail)
        {
            run.Phase = "blocked";
            run.NextProgressCheck = null;
            run.Detail = detail;
        }

        internal static bool DueProgress(UiPilotRun run, DateTimeOffset now)
        {
            if (!ChecksDotProgress(run)) return false;
            DateTimeOffset due;
            return !DateTimeOffset.TryParseExact(run.NextProgressCheck, "o", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out due) || now >= due;
        }

        internal static void ScheduleProgress(UiPilotRun run, DateTimeOffset now)
        {
            run.NextProgressCheck = ChecksDotProgress(run)
                ? now.AddMinutes(run.ProgressIntervalMinutes).ToString("o", CultureInfo.InvariantCulture)
                : null;
        }

        private static bool ChecksDotProgress(UiPilotRun run)
        {
            return run.ProgressIntervalMinutes > 0 && (run.Phase == "execute" ||
                ((run.Phase == "supplement" || run.Phase == "repair") && run.Active != null && run.Active.Published));
        }

        private static string Description(string primary, string fallback)
        {
            string text = (String.IsNullOrWhiteSpace(primary) ? fallback : primary) ?? "";
            text = text.Trim();
            return text.Length > 1000 ? text.Substring(0, 1000) : text;
        }

        private static string ActionId(string root, string kind, string reply)
        {
            string key = root + "\n" + kind + "\n" + reply;
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key)))
                    .Replace("-", "").Substring(0, 32).ToLowerInvariant();
        }
    }
}
