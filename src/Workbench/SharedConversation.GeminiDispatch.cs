using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    public sealed class GeminiDispatchReview
    {
        public string SourceId { get; set; }
        public bool? Flag { get; set; }
        public string Task { get; set; }
        public string ReviewAttempt { get; set; }
        public string ReviewAt { get; set; }
        public string HoldReason { get; set; }
        public bool ContextClaimed { get; set; }
        public string ContextReceipt { get; set; }
        public string ContextAttemptAt { get; set; }
    }

    internal sealed partial class SharedConversation
    {
        internal const string GeminiContextNoticePrefix = "每日工作台 · Gemini 上下文 [flag=false] · ";
        private const string ContextObserved = "已在绑定 Codex 对话核实";
        private const string TimelineOnly = "已归入共享时间轴";
        private static readonly Regex GeminiContextHeader = new Regex(@"\A" + Regex.Escape(GeminiContextNoticePrefix) +
            @"Gemini:[A-Za-z0-9+/]{43}=(?=。|$)", RegexOptions.Compiled);

        internal static string GeminiContextMarker(string text)
        {
            if (String.IsNullOrEmpty(text)) return null;
            var match = GeminiContextHeader.Match(text);
            return match.Success ? match.Value : null;
        }

        private static bool IsGeminiReviewCandidate(GeminiFirstState state, ConversationMessage row)
        {
            return row.Author == "Gemini" && row.VerifiedGeminiReply && !String.IsNullOrEmpty(row.QuestionId) &&
                row.Source == state.GeminiUrl && !state.SidecarReplies.Any(r => r.FromGeminiDelegation &&
                    r.NativeId != null && NativeId("Gemini", state.GeminiUrl, r.NativeId) == row.QuestionId);
        }

        private static string GeminiReplyOriginal(ConversationMessage message)
        {
            return String.IsNullOrWhiteSpace(message.Markdown) ? message.Text : message.Markdown;
        }

        internal object ReadGeminiDispatchReply(string id, string sourceId)
        {
            var state = GeminiFirstState(id);
            var source = Source(id, "Gemini");
            var entry = state.DispatchReviews.SingleOrDefault(x => x.SourceId == sourceId);
            var reply = source == null ? null : source.Messages.SingleOrDefault(x => x.Id == sourceId);
            if (entry == null || !entry.Flag.HasValue || reply == null || !IsGeminiReviewCandidate(state, reply) ||
                !GeminiFirstMatches(id, state.GeminiUrl))
                throw new InvalidDataException("没有与当前绑定原页匹配的已审核回复。");
            return new { entry.SourceId, entry.Flag, entry.Task, OriginalReply = GeminiReplyOriginal(reply), state.GeminiUrl };
        }

        internal object ReadGeminiDispatchStatus(string id)
        {
            var state = GeminiFirstState(id);
            foreach (var row in state.DispatchReviews.Where(entry => entry.Flag == false))
                row.ContextReceipt = (row.ContextReceipt ?? "").StartsWith(ContextObserved, StringComparison.Ordinal)
                    ? ContextObserved : row.ContextClaimed ? TimelineOnly + " · 历史投递未核实" : TimelineOnly;
            return new { state.GeminiUrl, state.ExecutorThread,
                PendingReview = state.DispatchReviews.Count(row => !row.Flag.HasValue),
                PendingCodex = state.PendingSidecarSources.Count,
                ActiveBatch = state.BatchId,
                AgentRegistered = state.BatchId != null && state.SidecarAgentBatch == state.BatchId,
                Reviews = state.DispatchReviews.Skip(Math.Max(0, state.DispatchReviews.Count - 12)).ToArray() };
        }

        private void StartGeminiDispatchReview(string id)
        {
            if (store.IsDemo) return;
            string sourceId = null, attempt = null, original = null, gemini = null, executor = null;
            bool mayDelegate = false;
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                if (!state.Sidecar || !state.Enabled || !GeminiFirstMatches(id, state.GeminiUrl)) return;
                var source = Source(id, "Gemini");
                if (source == null || source.Thread != state.GeminiUrl) return;
                var pending = state.DispatchReviews.Where(entry => !entry.Flag.HasValue).ToList();
                if (pending.Any(entry => entry.ReviewAttempt != null && !GeminiReviewElapsed(entry))) return;
                var row = pending.FirstOrDefault(entry => GeminiReviewElapsed(entry));
                if (row == null) return;
                var message = source.Messages.SingleOrDefault(entry => entry.Id == row.SourceId);
                if (message == null || !IsGeminiReviewCandidate(state, message)) return;
                sourceId = row.SourceId; original = GeminiReplyOriginal(message);
                gemini = state.GeminiUrl; executor = state.ExecutorThread;
                mayDelegate = GeminiDelegationEnabled(state);
                attempt = Guid.NewGuid().ToString("N");
                row.ReviewAttempt = attempt;
                row.ReviewAt = WorkStore.Now.ToString("o");
                Write(GeminiFirstFile(id), state);
            });
            if (sourceId == null) return;
            Task.Run(() => {
                try
                {
                    FinishGeminiDispatchReview(id, sourceId, attempt, gemini, executor, original, mayDelegate);
                }
                catch (IOException ex) { Program.LogRuntimeFailure(ex); }
                catch (UnauthorizedAccessException ex) { Program.LogRuntimeFailure(ex); }
                catch (InvalidOperationException ex) { Program.LogRuntimeFailure(ex); }
            });
        }

        private static bool GeminiReviewElapsed(GeminiDispatchReview entry)
        {
            return GeminiAttemptElapsed(entry.ReviewAt);
        }

        private static bool GeminiAttemptElapsed(string at)
        {
            DateTimeOffset started;
            return !TryBeijingTime(at, out started) || WorkStore.Now - started >= TimeSpan.FromMinutes(3);
        }

        private void FinishGeminiDispatchReview(string id, string sourceId, string attempt, string gemini, string executor,
            string original, bool mayDelegate)
        {
            SidecarTransmissionReview.DispatchDecision verdict = null;
            string hold = null;
            try
            {
                if (!GeminiFirstMatches(id, gemini) || GeminiFirstState(id).ExecutorThread != executor) return;
                verdict = SidecarTransmissionReview.JudgeGeminiReply(original, mayDelegate, ModelSettings.Read(store.DirectoryPath).Gpt);
            }
            catch (InvalidDataException ex) { hold = ex.Message; }
            catch (IOException) { hold = "GPT 审核连接异常，等待重试。"; }
            catch (InvalidOperationException ex) { hold = ex.Message; }
            catch (UnauthorizedAccessException) { hold = "无法读取工作台 GPT 审核设置。"; }
            catch (ArgumentException) { hold = "GPT 审核格式无法识别。"; }

            WithLock(id, () => {
                var state = GeminiFirstState(id);
                if (!state.Enabled || !state.Sidecar || state.GeminiUrl != gemini || state.ExecutorThread != executor ||
                    !GeminiFirstMatches(id, gemini)) return;
                var row = state.DispatchReviews.SingleOrDefault(entry => entry.SourceId == sourceId);
                if (row == null || row.ReviewAttempt != attempt || row.Flag.HasValue) return;
                row.ReviewAttempt = null;
                row.HoldReason = hold;
                if (verdict != null)
                {
                    if (verdict.flag == true && !GeminiDelegationEnabled(state))
                        row.HoldReason = "本工作研究委派授权已变更，等待核查。";
                    else
                    {
                        row.Flag = verdict.flag;
                        if (verdict.flag == false) row.ContextReceipt = TimelineOnly;
                        row.Task = verdict.flag == true ? verdict.task : null;
                        if (verdict.flag == true && !state.PendingSidecarSources.Contains(sourceId))
                            state.PendingSidecarSources.Add(sourceId);
                    }
                }
                Write(GeminiFirstFile(id), state);
            });
        }

        internal static string VerifiedReceipt(string receipt)
        {
            int queue = (receipt ?? "").IndexOf("Queued message ", StringComparison.Ordinal);
            return queue < 0 ? ContextObserved : ContextObserved + " · " + receipt.Substring(queue);
        }

        private void ObserveLegacyGeminiContext(string id, string target, HashSet<string> observed)
        {
            var state = GeminiFirstState(id);
            if (state.ExecutorThread != target || !GeminiFirstMatches(id, state.GeminiUrl)) return;
            var delivered = state.DispatchReviews.Where(row => row.Flag == false && row.ContextClaimed &&
                !(row.ContextReceipt ?? "").StartsWith(ContextObserved, StringComparison.Ordinal) &&
                observed.Contains(GeminiContextNoticePrefix + row.SourceId)).Select(row => row.SourceId).ToList();
            if (delivered.Count == 0) return;
            WithLock(id, () => {
                var current = GeminiFirstState(id);
                if (current.ExecutorThread != target || current.GeminiUrl != state.GeminiUrl) return;
                foreach (var row in current.DispatchReviews.Where(row => row.Flag == false && delivered.Contains(row.SourceId)))
                    row.ContextReceipt = VerifiedReceipt(row.ContextReceipt);
                Write(GeminiFirstFile(id), current);
            });
        }
    }
}
