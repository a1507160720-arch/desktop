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
        private const string QueueAwaitingSteer = "已入队，尚未确认引导";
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
            bool mayDelegate = false, contextOnly = false;
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                if (!state.Sidecar || !state.Enabled || !GeminiFirstMatches(id, state.GeminiUrl)) return;
                var source = Source(id, "Gemini");
                if (source == null || source.Thread != state.GeminiUrl) return;
                var row = state.DispatchReviews.FirstOrDefault(entry => entry.Flag == false && !entry.ContextClaimed && GeminiAttemptElapsed(entry.ContextAttemptAt));
                if (row == null)
                {
                    var pending = state.DispatchReviews.Where(entry => !entry.Flag.HasValue).ToList();
                    if (pending.Any(entry => entry.ReviewAttempt != null && !GeminiReviewElapsed(entry))) return;
                    row = pending.FirstOrDefault(entry => GeminiReviewElapsed(entry));
                }
                if (row == null) return;
                var message = source.Messages.SingleOrDefault(entry => entry.Id == row.SourceId);
                if (message == null || !IsGeminiReviewCandidate(state, message)) return;
                sourceId = row.SourceId; original = GeminiReplyOriginal(message);
                gemini = state.GeminiUrl; executor = state.ExecutorThread;
                mayDelegate = GeminiDelegationEnabled(state);
                contextOnly = row.Flag == false;
                if (contextOnly)
                {
                    row.ContextClaimed = true;
                    row.ContextAttemptAt = WorkStore.Now.ToString("o");
                    row.ContextReceipt = "已领取上下文投递，等待回执";
                }
                else
                {
                    attempt = Guid.NewGuid().ToString("N");
                    row.ReviewAttempt = attempt;
                    row.ReviewAt = WorkStore.Now.ToString("o");
                }
                Write(GeminiFirstFile(id), state);
            });
            if (sourceId == null) return;
            Task.Run(() => {
                try
                {
                    if (contextOnly) SendGeminiContext(id, sourceId, gemini, executor, original);
                    else FinishGeminiDispatchReview(id, sourceId, attempt, gemini, executor, original, mayDelegate);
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
                        row.Task = verdict.flag == true ? verdict.task : null;
                        if (verdict.flag == true && !state.PendingSidecarSources.Contains(sourceId))
                            state.PendingSidecarSources.Add(sourceId);
                    }
                }
                Write(GeminiFirstFile(id), state);
            });
        }

        private void SendGeminiContext(string id, string sourceId, string gemini, string executor, string original)
        {
            string receipt = null;
            bool accepted = false, knownUnsent = false;
            try
            {
                var route = coordination.CodexRouteFor(id);
                var state = GeminiFirstState(id);
                if (route == null || CodexUri + route.ThreadId != executor || !state.Enabled ||
                    !state.Sidecar || !GeminiFirstMatches(id, gemini) || !File.Exists(route.CodexExe))
                {
                    knownUnsent = true;
                    receipt = "绑定或本机 Codex 暂不可用，等待重试";
                }
                else
                {
                    string originalOrRead = original.Length <= 5500 ? original :
                        "原回复较长。用 " + CommandForGeminiFirst() + "--gemini-dispatch-reply " + id + " " + sourceId + " 查看完整原文。";
                    string notice = GeminiContextNoticePrefix + sourceId +
                        "。仅同步原回复供了解上下文，无需回复或执行，也不启动子智能体。\n\n" + originalOrRead;
                    accepted = coordination.GuideBoundCodex(route, Path.GetDirectoryName(store.DirectoryPath), notice,
                        out receipt, openThread: false);
                }
            }
            catch (IOException) { receipt = "Codex 上下文投递状态不明"; }
            catch (System.ComponentModel.Win32Exception)
            {
                knownUnsent = true;
                receipt = "Codex 程序未启动，等待重试";
            }
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                if (state.GeminiUrl != gemini || state.ExecutorThread != executor) return;
                var row = state.DispatchReviews.SingleOrDefault(entry => entry.SourceId == sourceId && entry.Flag == false);
                if (row == null || (row.ContextReceipt ?? "").StartsWith(ContextObserved, StringComparison.Ordinal)) return;
                if (knownUnsent) row.ContextClaimed = false;
                row.ContextReceipt = accepted ? receipt : (receipt ?? "投递未确认") + " · 已保留原回复";
                Write(GeminiFirstFile(id), state);
            });
        }

        private void FollowGeminiContextQueue(string id, string target, HashSet<string> observed)
        {
            var state = GeminiFirstState(id);
            if (!state.Enabled || !state.Sidecar || state.ExecutorThread != target ||
                !GeminiFirstMatches(id, state.GeminiUrl)) return;
            var rows = state.DispatchReviews.Where(row => row.Flag == false && row.ContextClaimed &&
                !String.IsNullOrEmpty(row.ContextReceipt) && !row.ContextReceipt.StartsWith(ContextObserved, StringComparison.Ordinal)).ToList();
            if (rows.Count == 0) return;
            var route = coordination.CodexRouteFor(id);
            if (route == null || CodexUri + route.ThreadId != target) return;

            var updated = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                string marker = GeminiContextMarker(GeminiContextNoticePrefix + row.SourceId);
                if (marker != null && observed.Contains(marker))
                    updated[row.SourceId] = ContextObserved + " · " + row.ContextReceipt;
            }
            foreach (var row in rows)
            {
                string receipt = row.ContextReceipt;
                int queueRecord = receipt.IndexOf("Queued message ", StringComparison.Ordinal);
                if (updated.ContainsKey(row.SourceId) ||
                    !(receipt.StartsWith(QueueAwaitingSteer, StringComparison.Ordinal) ||
                      receipt.StartsWith("Queued message ", StringComparison.Ordinal)) ||
                    queueRecord < 0 || !Coordination.IsCodexQueueReceipt(receipt.Substring(queueRecord), route.ThreadId)) continue;
                string marker = GeminiContextMarker(GeminiContextNoticePrefix + row.SourceId);
                if (marker == null) continue;
                var outcome = CodexDesktopSteer.TrySteer(route, marker, false);
                if (outcome == DesktopSteerResult.Waiting) continue;
                string action = outcome == DesktopSteerResult.Invoked ? CodexDesktopSteer.Invoked : CodexDesktopSteer.Unconfirmed;
                updated[row.SourceId] = action + " · " + receipt.Substring(queueRecord);
                break;
            }
            if (updated.Count == 0) return;
            WithLock(id, () => {
                var current = GeminiFirstState(id);
                if (current.GeminiUrl != state.GeminiUrl || current.ExecutorThread != target) return;
                var original = rows.Where(row => updated.ContainsKey(row.SourceId)).ToDictionary(row => row.SourceId, row => row.ContextReceipt);
                foreach (var row in current.DispatchReviews)
                {
                    string previous;
                    if (row.Flag == false && row.ContextClaimed && original.TryGetValue(row.SourceId, out previous) &&
                        row.ContextReceipt == previous)
                        row.ContextReceipt = updated[row.SourceId];
                }
                Write(GeminiFirstFile(id), current);
            });
        }
    }
}
