using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    // One decision for preflight and the final check. Inactive time alone is
    // never evidence that an unanswered or genuinely long request ended.
    internal enum WorkBuddyReadiness { Ready, NativeTurnEnded, Busy, NeedsReview }

    internal static class WorkBuddyReadinessPolicy
    {
        internal static WorkBuddyReadiness Evaluate(WorkBuddySession session, DateTimeOffset now,
            TimeSpan reviewAfter, Func<long, bool> exactTerminal, Func<bool> exactCliFinished = null)
        {
            if (session == null) return WorkBuddyReadiness.Busy;
            string status = session.Status;
            if (status == "completed" || status == "failed" || status == "idle" || status == "cancelled")
                return WorkBuddyReadiness.Ready;
            if ((status == "active" || status == "working") && exactCliFinished != null && exactCliFinished())
                return WorkBuddyReadiness.NativeTurnEnded;
            if (status == "active" && exactTerminal(0)) return WorkBuddyReadiness.NativeTurnEnded;
            if (status != "working") return WorkBuddyReadiness.Busy;
            long activity = Math.Max(session.LastActivityMs, session.UpdatedMs);
            long nowMs = (long)(now.ToUniversalTime() - new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero)).TotalMilliseconds;
            if (activity <= 0 || activity > nowMs || nowMs - activity < reviewAfter.TotalMilliseconds)
                return WorkBuddyReadiness.Busy;
            return exactTerminal(activity) ? WorkBuddyReadiness.NativeTurnEnded : WorkBuddyReadiness.NeedsReview;
        }

        internal static WorkBuddyReadiness Check(WorkBuddySession session, string path, string target, WorkBuddyRuntimeSettings settings, string workId, IEnumerable<RequestItem> tickets)
        {
            return Evaluate(session, WorkStore.Now, settings.BusyReviewAge, minimum =>
                session != null && WorkBuddyHistory.HasCompletedActiveTurn(path,
                    WorkBindings.WorkBuddyId(target), session.Directory, minimum),
                () => HasLatestFinishedCli(session, path, target, workId, tickets));
        }

        private static bool HasLatestFinishedCli(WorkBuddySession session, string path, string target,
            string workId, IEnumerable<RequestItem> tickets)
        {
            if (session == null || path == null || tickets == null || String.IsNullOrEmpty(workId)) return false;
            var eligible = tickets.Where(ticket => IsBoundCliReceipt(ticket, target, workId)).ToList();
            if (eligible.Count == 0 || tickets.Any(ticket => ticket.Target == target && ticket.State == "处理中"))
                return false;
            try
            {
                var before = new FileInfo(path);
                if (!before.Exists) return false;
                long length = before.Length;
                var stamp = before.LastWriteTimeUtc;
                string latest;
                var rows = WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(target), session.Directory, true,
                    out latest, null, true);
                var finished = MatchLatestCliReceipt(rows, latest, eligible);
                if (finished == null) return false;
                // Legacy receipts were written by Submit after Execute returned. Verify the
                // original CLI is no longer running before treating an old receipt as terminal.
                if (!finished.Receipt.EndsWith(WorkBuddyDelivery.CliFinishedReceiptSuffix, StringComparison.Ordinal) &&
                    !NoResumeProcess(WorkBindings.WorkBuddyId(target))) return false;
                before.Refresh();
                return before.Exists && before.Length == length && before.LastWriteTimeUtc == stamp;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static bool IsBoundCliReceipt(RequestItem ticket, string target, string workId)
        {
            bool stopped = WorkBuddyQueuePolicy.Failed(ticket) && ticket.Delivered &&
                ticket.WorkBuddyNativeQuestionId != null && WorkBuddyDelivery.NativeQuestionId(ticket.Receipt) == ticket.WorkBuddyNativeQuestionId;
            if ((!stopped && !WorkBuddyHistory.IsVerifiedReplyTicket(ticket)) || ticket.Target != target ||
                ticket.WorkId != workId || String.IsNullOrEmpty(ticket.WorkBuddyClaim) ||
                ticket.WorkBuddyOptions == null) return false;
            if (stopped) return true;
            string receipt = ticket.Receipt;
            return receipt.EndsWith(" 回复已核对（原页回复为准）。", StringComparison.Ordinal) ||
                receipt.EndsWith(" 回复已核对（跨对话独立复核）。", StringComparison.Ordinal) ||
                receipt.EndsWith(WorkBuddyDelivery.CliFinishedReceiptSuffix, StringComparison.Ordinal);
        }

        internal static RequestItem MatchLatestCliReceipt(List<ConversationMessage> rows, string latest,
            IEnumerable<RequestItem> eligible)
        {
            if (rows == null || String.IsNullOrEmpty(latest)) return null;
            var hits = eligible.Where(t => t.WorkBuddyNativeQuestionId == latest).Take(2).ToArray();
            if (hits.Length != 1) return null;
            var ticket = hits[0];
            var user = rows.LastOrDefault(row => row.Author == "用户");
            if (user == null || user.Id != latest || user.WorkBuddyRequestId != ticket.WorkBuddyClaim) return null;
            if (WorkBuddyQueuePolicy.Failed(ticket)) return user.WorkBuddyFailure != null ? ticket : null;
            return rows.Any(row => row.Author == WorkBuddyHistory.Provider && row.QuestionId == latest &&
                row.WorkBuddyRequestId == ticket.WorkBuddyClaim &&
                ticket.WorkBuddyOptions.MatchesModel(row.WorkBuddyEffectiveModel)) ? ticket : null;
        }

        private static bool NoResumeProcess(string sessionId)
        {
            Guid parsed;
            if (!Guid.TryParseExact(sessionId, "D", out parsed)) return false;
            try
            {
                using (var search = new ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE Name = 'node.exe'"))
                using (var results = search.Get())
                {
                    foreach (ManagementObject item in results)
                    using (item)
                    {
                        var command = item["CommandLine"] as string;
                        if (String.IsNullOrEmpty(command)) return false;
                        if (command.IndexOf("codebuddy", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            Regex.IsMatch(command, @"(?:^|\s)--resume\s+""?" + Regex.Escape(sessionId) +
                                @"(?:""|\s|$)", RegexOptions.IgnoreCase)) return false;
                    }
                }
                return true;
            }
            catch (ManagementException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.Runtime.InteropServices.COMException) { return false; }
        }

        internal static bool MaySend(WorkBuddyReadiness state)
        {
            return state == WorkBuddyReadiness.Ready || state == WorkBuddyReadiness.NativeTurnEnded;
        }

        internal static string HoldReason(WorkBuddyReadiness state)
        {
            return state == WorkBuddyReadiness.NeedsReview
                ? "需核对 WorkBuddy 忙闲状态：原对话长时间未更新，且未核实同轮结束，消息尚未投递。"
                : "等待绑定的 WorkBuddy 原对话空闲。";
        }
    }
}
