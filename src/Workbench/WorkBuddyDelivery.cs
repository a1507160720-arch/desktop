using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    internal sealed partial class WorkBuddyDelivery
    {
        internal const int BodyLimit = 4000;
        internal const int ContextLimit = 64000;
        internal const string LegacyWorkflowTooLong = "WorkBuddy 正文、上下文、附件说明与全局流程合计超过 4,000 字符，消息未发出。请缩短任务或全局流程后重试。";
        private const string WorkflowTooLong = "WorkBuddy 用户正文限 4,000 字符，附加上下文及附件说明限 64,000 字符，全局流程另限 64,000 字符。当前内容超限，消息未发出，正文与规程均未截断。";
        private const string AssignmentTooLong = "WorkBuddy 委派正文限 4,000 字符，附加范围说明另限 64,000 字符。当前内容超限，消息未发出。";
        private const string NativePrefix = "WorkBuddy 原对话已接收 ";
        internal const string DeliveredAwaitingReply = "，消息已送达，等待模型回复。";
        private const string UnknownPrefix = "WorkBuddy 投递结果待核对";
        private const string DesignReviewPermissionChanged = "WorkBuddy 设计复核授权或绑定已变化，本轮未发出。";
        private const string AssignmentPaused = "本工作已暂停 WorkBuddy 监听，自动委派等待重新开启。";
        private const string AssignmentScopeChanged = "WorkBuddy 自动委派的原消息或绑定待核对，尚未发送。";
        private const string SameConversationWait = "等待同一原对话的前一条消息完成。";

        private readonly WorkStore work;
        private readonly DispatchQueue queue;
        private readonly WorkBuddyHistory history;
        private readonly string home;
        private readonly Dictionary<string, string> reviewedHistory = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> activeTargets = new HashSet<string>(StringComparer.Ordinal);
        private readonly object activeLock = new object();
        private string emptyRevision;

        internal static bool IsDesignReviewId(string id)
        {
            return id != null && id.StartsWith("wb-review-", StringComparison.Ordinal);
        }

        internal static bool IsDesignReview(RequestItem item)
        {
            return item != null && item.Destination == WorkBuddyHistory.Provider && IsDesignReviewId(item.Id);
        }

        internal static bool IsAutomaticAssignment(RequestItem item)
        {
            return item != null && item.Destination == WorkBuddyHistory.Provider &&
                (item.Id ?? "").StartsWith("wb-assignment-", StringComparison.Ordinal);
        }

        private string AssignmentHold(RequestItem item)
        {
            if(GroupMonitor.LegacyDecision(work,item)) return "旧判断已隔离，不向执行对话投递。";
            if (!IsAutomaticAssignment(item)) return null;
            var conversation = new SharedConversation(work, new Coordination(work), queue);
            if (!conversation.WorkBuddyListeningEnabled(item.WorkId)) return AssignmentPaused;
            if (SharedConversation.IsWorkBuddyFlagAssignment(item) && !conversation.WorkBuddyFlagDeliveryAllowed(item))
                return AssignmentScopeChanged;
            try
            {
                if (!SharedConversation.IsWorkBuddyFlagAssignment(item) && item.Attachments != null && item.Attachments.Count != 0)
                    return "此类自动委派没有经核对的附件授权，未发送。";
                SidecarTransmissionReview.ValidateWorkBuddyDelegationText(item.Body);
                return null;
            }
            catch (InvalidDataException) { return "自动委派包含不能投递的资料类型，本轮正文未发出。"; }
        }

        private bool ReviewDeliveryAllowed(RequestItem item)
        {
            return !IsDesignReview(item) ||
                ((item.Attachments == null || item.Attachments.Count == 0) &&
                Coordination.HasWorkBuddyDesignReviewGrant(new Coordination(work).Route(), item.WorkId, item.Target,
                    SharedConversation.WorkBuddyDesignReviewGrant(item.SharedWorkContext)));
        }

        private WorkBuddyDelivery(WorkStore work)
        {
            this.work = work;
            queue = new DispatchQueue(work);
            history = new WorkBuddyHistory(work);
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".workbuddy");
        }

        internal const string WorkflowSeparator="\n\n--- 全局 WorkBuddy 工作流程（适用于所有 WorkBuddy 任务）---\n";
        internal static bool TryAppendWorkflow(string body, string workflow, out string outbound)
        {
            outbound = String.IsNullOrEmpty(workflow) ? body : body + WorkflowSeparator + workflow;
            return (body ?? "").Length <= BodyLimit + ContextLimit &&
                (workflow ?? "").Length <= Coordination.WorkBuddyWorkflowLimit;
        }

        private bool TryBuildOutbound(RequestItem item, string body, out string outbound)
        {
            bool bodyFits = (item.Body ?? "").Length <= BodyLimit &&
                (body ?? "").Length - (item.Body ?? "").Length <= ContextLimit;
            if (IsAutomaticAssignment(item))
            {
                outbound = body;
                return bodyFits;
            }
            return TryAppendWorkflow(body, IsDesignReview(item) ? null : new Coordination(work).ReadWorkBuddyWorkflow(), out outbound) && bodyFits;
        }

        internal static Task Listen(WorkStore work, CancellationToken stop)
        {
            if (work.IsDemo) return Task.FromResult(0);
            return Task.Factory.StartNew(() => new WorkBuddyDelivery(work).Run(stop),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private void Run(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using (var gate = OpenDesktopGate())
                    {
                        while (!stop.IsCancellationRequested)
                        {
                            if (Enter(gate, 0))
                            {
                                try { Pass(stop); }
                                finally { gate.ReleaseMutex(); }
                            }
                            stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
                        }
                    }
                }
                catch (Exception error)
                {
                    if (stop.IsCancellationRequested) return;
                    try
                    {
                        Program.LogRuntimeFailure(error);
                        WorkBuddyRuntime.Record(work.DirectoryPath, "delivery_listener_recovered", error.GetType().Name);
                    }
                    catch (OutOfMemoryException) { /* Logging can also exhaust memory. Retry after the normal poll interval. */ }
                    stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
                }
            }
        }

        private List<RequestItem> CurrentRequests(DateTimeOffset? cutoff)
        {
            return queue.Read().Where(item => item.Destination == WorkBuddyHistory.Provider &&
                PendingInbox.CanDispatch(cutoff, item) &&
                (item.Delivered || !GroupMonitor.LegacyDecision(work,item))).ToList();
        }

        private void Pass(CancellationToken stop)
        {
            var cutoff = PendingInbox.Read(work.DirectoryPath);
            string revision = queue.RequestRevision() + "|" + cutoff;
            if (revision == emptyRevision) return;
            var requests = CurrentRequests(cutoff);
            var settings = WorkBuddyRuntimeSettings.Read(work.DirectoryPath);
            foreach (var entry in requests)
            {
                if (stop.IsCancellationRequested) return;
                ExpirePending(entry,settings);
            }
            requests = CurrentRequests(cutoff);
            var activeWorks = work.Read(WorkStore.Now.Date).Work.ToDictionary(item => item.WorkId);
            foreach (var item in requests.Where(CanRecoverWorkflowBlock))
            {
                if (stop.IsCancellationRequested) return;
                WorkEvent owner;
                string path;
                if (!activeWorks.TryGetValue(item.WorkId, out owner)) continue;
                var session = history.OpenDeliverySession(owner, item, out path);
                if (session == null || !IsIdle(session.Status) || AssignmentHold(item) != null || !ReviewDeliveryAllowed(item)) continue;
                var rows = WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target), session.Directory);
                RecoverWorkflowBlock(queue, item, rows);
            }
            requests = CurrentRequests(cutoff);
            var pending = requests.Where(item => item.State == "待转交").OrderBy(item => item.CreatedAt, StringComparer.Ordinal).ToList();
            var running = requests.Where(item => item.State == "处理中").ToList();
            var reviewing = requests.Where(item => item.State == "受阻" &&
                (item.Delivered || ((NeedsReview(item) || WorkBuddyQueuePolicy.Failed(item)) && item.WorkBuddyClaim != null))).ToList();
            if (pending.Count == 0 && running.Count == 0 && reviewing.Count == 0)
            {
                if (!requests.Any(CanRecoverWorkflowBlock)) emptyRevision = revision;
                return;
            }
            // Independent per-conversation delivery check runs on every pass, not only while
            // a CLI is executing. A delivered message with a visible reply advances even when
            // its own session is busy and no other CLI is currently running.
            ObserveDeliveredEverywhere(null);
            foreach (var item in running.Concat(reviewing))
            {
                if (stop.IsCancellationRequested) return;
                // A live background CLI owns this conversation's state until it finishes.
                // Observation here is only for interrupted/desktop claims, not for our worker.
                bool workerOwned;
                lock (activeLock) workerOwned = activeTargets.Contains(item.Target);
                if (workerOwned && item.State == "处理中" && item.WorkBuddyClaim != null) continue;
                WorkEvent owner;
                string path = null;
                var session = activeWorks.TryGetValue(item.WorkId, out owner) ? history.OpenDeliverySession(owner, item, out path) : null;
                string review = null;
                if (item.State == "受阻")
                {
                    if (session == null || !IsIdle(session.Status)) continue;
                    var file = new FileInfo(path);
                    if (!file.Exists) continue;
                    review = item.UpdatedAt + "|" + path + "|" + file.LastWriteTimeUtc.Ticks + "|" + file.Length;
                    string prior;
                    if (reviewedHistory.TryGetValue(item.Id, out prior) && prior == review) continue;
                }
                if (item.WorkBuddyClaim == null)
                    ObserveDesktop(item, session, path);
                else
                    ObserveInterruptedCli(item, session, path);
                if (review != null) reviewedHistory[item.Id] = review;
            }

            requests = CurrentRequests(cutoff);
            var blocked = new HashSet<string>(requests.Where(item => item.State == "处理中" || (NeedsReview(item) && !item.Delivered))
                .Select(item => item.Target));
            // A CLI owns one bound conversation. Other conversations keep their own delivery slot.
            lock (activeLock) foreach (var target in activeTargets) blocked.Add(target);
            var reserved = new HashSet<string>(StringComparer.Ordinal);
            // The desktop gate exists only while the offer policy still permits claiming.
            // With a retired policy, stale offers cannot gate other conversations.
            var offerPolicy = WorkBuddyRuntime.DesktopOffer(WorkBuddyRuntimeSettings.Read(work.DirectoryPath));
            bool desktopInUse = offerPolicy.CanClaim &&
                (requests.Any(IsDesktopOffer) || requests.Any(item => item.State == "处理中" && item.WorkBuddyClaim == null));
            foreach (var item in pending)
            {
                if (stop.IsCancellationRequested) return;
                if (ExpirePending(item,settings)) continue;
                string hold = AssignmentHold(item);
                if (hold != null)
                {
                    if (hold == AssignmentPaused || hold == AssignmentScopeChanged) Wait(item, hold);
                    else queue.AdvanceWorkBuddy(item, "受阻", hold);
                    continue;
                }
                if (!ReviewDeliveryAllowed(item))
                {
                    queue.AdvanceWorkBuddy(item, "受阻", DesignReviewPermissionChanged);
                    continue;
                }
                if (IsDesktopOffer(item))
                {
                    // The policy owns whether a desktop offer may be claimed. CanClaim=false
                    // means the offer is retired and must be resolved by its Apply path.
                    var itemOfferPolicy = WorkBuddyRuntime.DesktopOffer(WorkBuddyRuntimeSettings.Read(work.DirectoryPath));
                    if (!itemOfferPolicy.CanClaim)
                    {
                        itemOfferPolicy.Apply(item, queue, "桌面接手票不再转交已停用的 Codex。");
                        WorkBuddyRuntime.Record(work.DirectoryPath, "desktop_offer", item.Id + " · " + itemOfferPolicy.Name);
                    }
                    continue;
                }
                if (!TryReserveQueueHead(reserved, blocked, item.Target))
                {
                    Wait(item, SameConversationWait);
                    continue;
                }
                if (desktopInUse)
                {
                    Wait(item, "等待 WorkBuddy 桌面空闲。");
                    continue;
                }

                var primary = WorkBuddyOptions.Read(work.DirectoryPath);
                var runtime = WorkBuddyRuntimeSettings.Read(work.DirectoryPath);
                string pause;
                var options = AvailableRoute(primary,runtime,out pause);
                if (options == null) { Wait(item,pause); continue; }
                WorkEvent owner;
                string path = null;
                var session = activeWorks.TryGetValue(item.WorkId, out owner) ? history.OpenDeliverySession(owner, item, out path) : null;
                if (session == null || WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target), session.Directory) == null)
                {
                    queue.AdvanceWorkBuddy(item, "受阻", "原对话、项目目录或工作绑定已变化，消息未发出。");
                    continue;
                }
                var readiness = WorkBuddyReadinessPolicy.Check(session, path, item.Target, runtime, item.WorkId, requests);
                if (!WorkBuddyReadinessPolicy.MaySend(readiness))
                {
                    Wait(item, WorkBuddyReadinessPolicy.HoldReason(readiness));
                    continue;
                }
                string node, cli;
                if (!FindCli(home, out node, out cli) || (!options.AutoPaid && !Ready(node, cli, primary, stop)))
                {
                    if (stop.IsCancellationRequested) return;
                    // CLI unavailability is transient (cold start, in-flight probe, brief auth
                    // hiccup). A ticket must stay in 待转交 and retry on the next pass; turning
                    // it into a terminal 受阻 here would drop messages that recover seconds later.
                    // The fallback policy is reserved for retired delivery paths (desktop offer).
                    Wait(item, ProbeStatus ?? "等待 WorkBuddy CLI 可用，正文尚未投递。");
                    if (IsAutomaticAssignment(item)) blocked.Add(item.Target);
                    WorkBuddyRuntime.Record(work.DirectoryPath, "cli_wait", item.Id + " · " + ProbeStatus);
                    continue;
                }
                var current = history.OpenDeliverySession(owner, item, out path);
                if (stop.IsCancellationRequested) return;
                var lastReadiness = WorkBuddyReadinessPolicy.Check(current, path, item.Target, runtime, item.WorkId, queue.Read());
                if (!WorkBuddyReadinessPolicy.MaySend(lastReadiness)) { Wait(item, WorkBuddyReadinessPolicy.HoldReason(lastReadiness)); continue; }
                if (!ReviewDeliveryAllowed(item))
                {
                    queue.AdvanceWorkBuddy(item, "受阻", DesignReviewPermissionChanged);
                    continue;
                }
                if (ExpirePending(item,WorkBuddyRuntimeSettings.Read(work.DirectoryPath))) continue;
                var claim = NewRequestId();
                if (!PendingInbox.CanDispatch(PendingInbox.Read(work.DirectoryPath), item)) continue;
                if (!queue.AdvanceWorkBuddy(item, "处理中", ClaimPrefix + claim + options.Stamp)) continue;
                if (lastReadiness == WorkBuddyReadiness.NativeTurnEnded)
                    WorkBuddyRuntime.Record(work.DirectoryPath, "native_turn_ended", item.Id);
                StartDelivery(item, node, cli, current.Directory, path, claim, options, stop);

            }
        }

        // One background worker per bound conversation. Pass only claims the next FIFO item;
        // the CLI runs off the 2-second loop so other conversations are never held hostage by
        // one long-running session. The claim is persisted before the worker starts.
        private void StartDelivery(RequestItem item, string node, string cli, string folder, string path, string id,
            WorkBuddyOptions options, CancellationToken stop)
        {
            lock (activeLock) activeTargets.Add(item.Target);
            try
            {
                Task.Factory.StartNew(() => {
                    try { Submit(item, node, cli, folder, path, id, options, stop); }
                    catch (IOException error) { Program.LogRuntimeFailure(error); }
                    catch (InvalidDataException error) { Program.LogRuntimeFailure(error); }
                    catch (UnauthorizedAccessException error) { Program.LogRuntimeFailure(error); }
                    catch (ArgumentException error) { Program.LogRuntimeFailure(error); }
                    catch (InvalidOperationException error) { Program.LogRuntimeFailure(error); }
                    catch (System.ComponentModel.Win32Exception error) { Program.LogRuntimeFailure(error); }
                    finally { lock (activeLock) activeTargets.Remove(item.Target); }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            catch
            {
                lock (activeLock) activeTargets.Remove(item.Target);
                throw;
            }
        }

        private void ObserveInterruptedCli(RequestItem item, WorkBuddySession session, string path)
        {
            if (session == null)
            {
                if (item.State == "处理中")
                    queue.AdvanceWorkBuddy(item, "受阻", UnknownPrefix + "，绑定原对话暂不可读。");
                return;
            }
            if (!IsIdle(session.Status)) return;
            var rows = WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target), session.Directory);
            var native = NativeForRequest(rows, item.WorkBuddyClaim);
            if (native == null)
            {
                if (item.State == "处理中")
                    queue.AdvanceWorkBuddy(item, "受阻", UnknownPrefix + "，请核查原对话。");
                return;
            }
            var options = item.WorkBuddyOptions;
            string receipt = NativePrefix + native;
            bool explicitOutcome = (item.Receipt ?? "").Contains(CliOutcomeMarker);
            string baseline = CliReplyBaseline + ModelReplyBaseline(rows, native, options);
            // A failed or interrupted CLI may already have written progress. A later completed
            // turn must contain a different reply to replace its recorded terminal outcome.
            var lastQuestion = rows == null ? null : rows.LastOrDefault(row => row.Author == "用户");
            bool finalReply = session.Status == "completed" && HasModelReply(rows, native, options) &&
                lastQuestion != null && lastQuestion.Id == native &&
                (!explicitOutcome || item.Receipt.Contains(CliSuccessfulTerminal) || (item.Receipt.Contains(CliReplyBaseline) &&
                    !item.Receipt.EndsWith(baseline, StringComparison.Ordinal)));
            var failure = NativeFailure(rows,native,item.WorkBuddyClaim) ?? RecordedFailure(item,native);
            if (finalReply)
                queue.AdvanceWorkBuddy(item, "待验收", receipt + "，" + ConfirmedLabel(rows,native,options) + " 回复已归集。");
            else if (failure != null)
                StopWaiting(item,native,failure,explicitOutcome ? item.Receipt.Substring(item.Receipt.IndexOf(CliOutcomeMarker,StringComparison.Ordinal)) :
                    CliOutcomeMarker + "native_error" + baseline,ProbeStamp(options));
            else if (explicitOutcome)
            {
                if (!item.Delivered)
                    queue.AdvanceWorkBuddy(item, "受阻", receipt + "，已补核对原生接收回执。" +
                        item.Receipt.Substring(item.Receipt.IndexOf(CliOutcomeMarker, StringComparison.Ordinal)) +
                        (item.Receipt.Contains(CliReplyBaseline) ? "" : baseline));
            }
            else if (item.State == "处理中" || NeedsReview(item))
                queue.AdvanceWorkBuddy(item, "受阻", receipt + "，本轮没有核对到所选模型的完成回复。" +
                    CliOutcomeMarker + "observation_interrupted" + baseline);
        }

        private void ObserveWaitingCli(RequestItem active)
        {
            try
            {
                foreach (var item in CurrentRequests(PendingInbox.Read(work.DirectoryPath)).Where(entry =>
                    entry.Id != active.Id && entry.State == "待转交" && entry.WorkBuddyClaim == null &&
                    !entry.Delivered && !IsDesktopOffer(entry)))
                {
                    if (item.Target != active.Target) continue;
                    string hold = AssignmentHold(item);
                    if (hold != null || !ReviewDeliveryAllowed(item)) continue;
                    Wait(item, SameConversationWait);
                }
                // A busy CLI in one conversation must never rewrite another conversation's
                // status. Other conversations keep their own truthful state, and any message
                // already delivered with a visible model reply is promoted independently.
                ObserveDeliveredEverywhere(active.Id);
            }
            catch (IOException error) { Program.LogRuntimeFailure(error); }
            catch (InvalidDataException error) { Program.LogRuntimeFailure(error); }
            catch (UnauthorizedAccessException error) { Program.LogRuntimeFailure(error); }
            catch (InvalidOperationException error) { Program.LogRuntimeFailure(error); }
        }

        // Runs inside the CLI's native-receipt observation tick, so a single long-running
        // conversation cannot hold other conversations' delivered state hostage to its own
        // 15-minute timeout or to its session being non-idle. Only messages with a verified
        // native receipt and a visible model reply are promoted; nothing is re-sent here.
        internal void ObserveDeliveredEverywhere(string excludeId)
        {
            // Read-only reconciliation can finish an older in-flight request in history. Starting,
            // recovering or reserving the outbound queue is limited by CurrentRequests instead.
            var requests = queue.Read().Where(item => item.Destination == WorkBuddyHistory.Provider &&
                item.State == "处理中" && item.WorkBuddyNativeQuestionId != null && item.Id != excludeId).ToList();
            if (requests.Count == 0) return;
            var activeWorks = work.Read(WorkStore.Now.Date).Work.ToDictionary(item => item.WorkId);
            foreach (var item in requests)
            {
                WorkEvent owner;
                string path;
                lock (activeLock) if (activeTargets.Contains(item.Target)) continue;
                if (!activeWorks.TryGetValue(item.WorkId, out owner)) continue;
                var session = history.OpenDeliverySession(owner, item, out path);
                if (session == null || path == null) continue;
                var rows = WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target), session.Directory);
                var options = item.WorkBuddyOptions ?? WorkBuddyOptions.Read(work.DirectoryPath);
                bool exactCliCompleted = item.WorkBuddyClaim != null &&
                    (item.Receipt ?? "").Contains(CliSuccessfulTerminal);
                if (item.WorkBuddyClaim != null && NativeForRequest(rows,item.WorkBuddyClaim) != item.WorkBuddyNativeQuestionId) continue;
                var failure = NativeFailure(rows,item.WorkBuddyNativeQuestionId,item.WorkBuddyClaim);
                if (failure == null && !HasModelReply(rows,item.WorkBuddyNativeQuestionId,options,exactCliCompleted))
                    failure = RecordedFailure(item,item.WorkBuddyNativeQuestionId);
                if (failure != null)
                {
                    string original = item.Receipt ?? "";
                    int mark = original.IndexOf(CliOutcomeMarker,StringComparison.Ordinal);
                    StopWaiting(item,item.WorkBuddyNativeQuestionId,failure,mark < 0 ? CliOutcomeMarker + "native_error" +
                        CliReplyBaseline + ModelReplyBaseline(rows,item.WorkBuddyNativeQuestionId,options) : original.Substring(mark),ProbeStamp(options));
                    continue;
                }
                if (!HasModelReply(rows, item.WorkBuddyNativeQuestionId, options, exactCliCompleted)) continue;
                queue.AdvanceWorkBuddy(item, "待验收", NativePrefix + item.WorkBuddyNativeQuestionId +
                    "，" + ConfirmedLabel(rows,item.WorkBuddyNativeQuestionId,options) + " 回复已核对（跨对话独立复核）。");
            }
        }

        private static Mutex OpenDesktopGate() { return new Mutex(false, @"Local\DailyWorkDesk.WorkBuddyDesktop"); }

        private static bool Enter(Mutex gate, int milliseconds)
        {
            try { return gate.WaitOne(milliseconds); }
            catch (AbandonedMutexException) { return true; }
        }

        // Reserve the oldest eligible item before probing. Probe completion between
        // two items must not allow a later item in the same conversation to jump ahead.
        internal static bool TryReserveQueueHead(HashSet<string> reserved, HashSet<string> blocked, string target)
        {
            return !blocked.Contains(target) && reserved.Add(target);
        }

        private void Wait(RequestItem item, string status)
        {
            if (item.Receipt != status) queue.AdvanceWorkBuddy(item, "待转交", status);
        }

        private static bool IsIdle(string status)
        {
            return status == "completed" || status == "failed" || status == "idle" || status == "cancelled";
        }

        internal static bool NeedsReview(RequestItem item)
        {
            return item.State == "受阻" && (item.Receipt ?? "").StartsWith(UnknownPrefix, StringComparison.Ordinal);
        }
    }
}
