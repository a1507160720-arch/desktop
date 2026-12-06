using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DailyWorkDesk
{
    public sealed class DailyGeminiTabHealth
    {
        public string Group { get; set; }
        public string Target { get; set; }
        public string State { get; set; }
        public string CheckedAt { get; set; }
        public int IntervalMinutes { get; set; }
    }

    internal sealed class GeminiDiagnosticEntry
    {
        public string WorkId { get; set; }
        public string Ticket { get; set; }
        public string Batch { get; set; }
        public string At { get; set; }
        public string Stage { get; set; }
        public string Origin { get; set; }
        public string NativeReceipt { get; set; }
        public string CheckedAt { get; set; }
        public string Code { get; set; }
        public string LastFaultCode { get; set; }
        public string LastFaultAt { get; set; }
    }

    internal sealed partial class SharedConversation
    {
        // Project the existing native-verified register. Never open message docs,
        // attachment paths, or credentials, and do not duplicate the durable log.
        internal GeminiDiagnosticEntry[] GeminiDeliveryDiagnostics(string workId, string target)
        {
            var state = GeminiFirstState(workId);
            if (target == null || state.GeminiUrl != target) return new GeminiDiagnosticEntry[0];
            var requests = dispatch.Read().Where(r => r.WorkId == workId &&
                r.Destination == WorkBuddyHistory.Provider).ToDictionary(r => r.Id, StringComparer.Ordinal);
            var source = Source(workId, "Gemini");
            var native = source != null && source.Thread == target ? source.Messages ?? new List<ConversationMessage>() : new List<ConversationMessage>();
            var rows = new List<GeminiDiagnosticEntry>();
            foreach (var batch in state.SidecarReplies.Where(r => r.WorkBuddyUploadTarget == target &&
                (r.WorkBuddyUploadSourceId ?? "").EndsWith(":request", StringComparison.Ordinal)))
            {
                var ticket = batch.WorkBuddyUploadSourceId.Substring(0, batch.WorkBuddyUploadSourceId.Length - ":request".Length);
                RequestItem request;
                Guid parsed;
                if (!requests.TryGetValue(ticket, out request) || request.Target != batch.WorkBuddyUploadThread ||
                    !Guid.TryParseExact(batch.BatchId, "N", out parsed)) continue;
                var latest = batch.Delivery == null ? null : batch.Delivery.LastObservation;
                var fault = latest != null && latest.WorkId == workId && latest.BatchId == batch.BatchId &&
                    latest.Target == target ? DiagnosticCode(latest.Code) : null;
                var entry = new GeminiDiagnosticEntry { WorkId = workId, Ticket = ticket, Batch = batch.BatchId,
                    At = DiagnosticTime(batch.Delivery == null ? null : batch.Delivery.CheckedAt) ?? DiagnosticTime(batch.QueuedAt),
                    LastFaultCode = fault, LastFaultAt = fault == null ? null : DiagnosticTime(latest.At) };
                if (IsGeminiUserNativeId(batch.NativeId))
                {
                    string parent = NativeId("Gemini", target, batch.NativeId);
                    var answer = native.Any(x => x.Id == parent && x.Author == "用户" && x.Thread == target) ?
                        native.LastOrDefault(x => x.Author == "Gemini" && x.Thread == target && x.VerifiedGeminiReply && x.QuestionId == parent) : null;
                    entry.Stage = answer == null ? "delivered" : "reply-linked";
                    entry.Code = answer == null ? "native-delivery-verified" : "native-reply-linked-to-ticket";
                    if (answer != null) entry.At = DiagnosticTime(answer.RecordedAt) ?? entry.At;
                }
                else if (batch.ClickNativeId != null || (batch.Claimed && !batch.UploadNotClicked))
                {
                    entry.Stage = batch.ClickNativeId != null || fault == "receipt-pending"
                        ? "clicked-awaiting-receipt" : "send-claim-awaiting-check";
                    entry.Code = entry.Stage;
                }
                else if (fault == "attachment-preview-pending" || fault == "attachment-preview-wait" ||
                    fault == "attachment-preview-mismatch")
                {
                    entry.Stage = "image-preview";
                    entry.Code = fault;
                }
                else
                {
                    var deliveryState = batch.Delivery == null ? null : batch.Delivery.State;
                    entry.Stage = deliveryState == "blocked" ? "blocked" : deliveryState == "expired" ? "expired" : "registered";
                    entry.Code = fault ?? "upload-registered";
                }
                rows.Add(entry);
            }
            // Reuse the existing direct queue projection, filtered by the exact binding.
            // Never put request text or file paths in the diagnostic report.
            var direct = new WebRelay(store, dispatch, coordination).ReadGeminiQueue(workId);
            foreach (var ticket in direct.Messages.Where(r => r.Origin == "用户" && r.Target == target))
            {
                var latest = ticket.LatestCheck;
                string code = DirectDiagnosticCode(latest == null ? null : latest.Detail);
                bool received = IsGeminiUserNativeId(ticket.ReceiptId);
                bool linked = received && ticket.State == "已归集回复";
                bool ended = ticket.State.StartsWith("已过期", StringComparison.Ordinal);
                string stage = linked ? "reply-linked" : received ? "delivered" :
                    ticket.State.IndexOf("核对", StringComparison.Ordinal) >= 0 && ticket.ClaimAt != null
                        ? "send-claim-awaiting-check" : ended ? "expired" :
                    code == "task-tab-inventory-unavailable" || code == "task-tab-not-unique" ? "global-inventory" :
                    code == "task-tab-approval-required" || code == "task-tab-approval-pending" ? "tab-authorization" :
                    code == "task-tab-scope-mismatch" ? "tab-scope" : code == "lease-unavailable" ? "tab-operation-lease" : "registered";
                rows.Add(new GeminiDiagnosticEntry { Origin = "直发", WorkId = workId, Ticket = ticket.Id,
                    Stage = stage, NativeReceipt = received ? ticket.ReceiptId : null, CheckedAt = DiagnosticTime(latest == null ? null : latest.At),
                    At = DiagnosticTime(ticket.EnqueuedAt), Code = linked ? "native-reply-linked-to-ticket" :
                        received ? "native-delivery-verified" : code ?? "direct-no-receipt" });
            }
            return rows.OrderByDescending(x => x.At, StringComparer.Ordinal).Take(12).ToArray();
        }

        private static string DirectDiagnosticCode(string detail)
        {
            if (String.IsNullOrWhiteSpace(detail)) return null;
            foreach (var code in new[] { "task-tab-approval-required", "task-tab-approval-pending",
                "task-tab-inventory-unavailable", "task-tab-not-unique", "task-tab-operation-unconfirmed", "task-tab-scope-mismatch" })
                if (detail.IndexOf(code, StringComparison.Ordinal) >= 0) return code;
            if (detail.Contains("操作权") || detail.Contains("标签锁") || detail.Contains("持有进程")) return "lease-unavailable";
            return "direct-check-recorded";
        }

        private static string DiagnosticTime(string value)
        {
            DateTimeOffset timestamp;
            return TryBeijingTime(value, out timestamp) ? timestamp.ToString("o", CultureInfo.InvariantCulture) : null;
        }

        private static string DiagnosticCode(string code)
        {
            switch (code)
            {
                case "binding-page-absent": case "binding-page-unmanaged": case "binding-page-duplicate":
                case "binding-inventory-unavailable": case "binding-control-unverified":
                case "attachment-preview-pending": case "attachment-preview-wait": case "attachment-preview-mismatch":
                case "lease-unavailable": case "prior-receipt-pending": case "receipt-pending":
                case "browser-not-running": case "page-changed": case "binding-unavailable":
                case "page-busy": case "generation-active": case "draft-present": case "connection-unavailable":
                    return code;
                default: return code == null ? null : "other-observation";
            }
        }
    }
}
