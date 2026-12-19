using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed partial class WorkBuddyDelivery
    {
        private const string ClaimPrefix = "WorkBuddy 领取编号 ";
        private const string CliSendPrepared = "WorkBuddy 命令行准备发送 · ";
        private const string CliSendStarted = "WorkBuddy 命令行开始发送 · ";
        private const string CliOutcomeMarker = " · CLI 结束：";
        private const string CliSuccessfulTerminal = " · CLI 已成功终止";
        internal const string CliFinishedReceiptSuffix = " 回复已核对（原页回复为准）。 · CLI 已成功终止";
        private const string CliReplyBaseline = " · 已见回复：";
        private const string CliProbing = "正在核对 WorkBuddy CLI 可用性，正文尚未投递。";
        private static readonly Regex RequestIdPattern = new Regex(@"\A[0-9a-f]{12}7[0-9a-f]{3}[89ab][0-9a-f]{15}\z");

        private DateTimeOffset verifiedUntil, probeAfter;
        private string probeStatus, verifiedOptions;
        private readonly object probeLock = new object();
        private bool probePending;

        internal bool ProbePending { get { lock (probeLock) return probePending; } }
        internal string ProbeStatus { get { lock (probeLock) return probeStatus; } }

        // Cache identity includes model+permission AND the auth source+fingerprint. Changing
        // credentials or switching providers invalidates the probe, so a stale "verified"
        // result can never skip auth injection on the next real delivery.
        private string ProbeStamp(WorkBuddyOptions options)
        {
            string stamp = new WorkBuddyOptions(options.Model,options.Permission).Stamp;
            try
            {
                var runtime = WorkBuddyRuntimeSettings.Read(work.DirectoryPath);
                var auth = WorkBuddyRuntime.AuthProvider(runtime).Resolve(runtime);
                stamp += " · " + (auth.Source ?? "-") + " · " + (auth.Fingerprint ?? "-");
            }
            catch (IOException) { stamp += " · auth_unreadable"; }
            catch (InvalidDataException) { stamp += " · auth_invalid"; }
            catch (UnauthorizedAccessException) { stamp += " · auth_denied"; }
            return stamp;
        }

        private bool Ready(string node, string cli, WorkBuddyOptions options, CancellationToken stop)
        {
            string stamp = ProbeStamp(options);
            lock (probeLock)
            {
                if (verifiedOptions != stamp)
                {
                    verifiedOptions = stamp;
                    verifiedUntil = probeAfter = DateTimeOffset.MinValue;
                }
                var now = DateTimeOffset.UtcNow;
                if (QuotaHold(stamp) != null) return false;
                if (now < verifiedUntil) return true;
                if (now < probeAfter || probePending) return false;
                probePending = true;
                probeStatus = CliProbing;
            }
            StartProbe(node, cli, options, stop, stamp);
            return false;
        }

        // The probe used to block the whole delivery loop for up to 75 seconds. It now runs on
        // its own task; pending items keep their truthful "awaiting CLI check" receipt meanwhile.
        private void StartProbe(string node, string cli, WorkBuddyOptions options, CancellationToken stop, string stamp)
        {
            try
            {
                Task.Factory.StartNew(() => {
                    string folder = Path.Combine(work.DirectoryPath, "workbuddy-probe", "DailyWorkDesk.WorkBuddy." + Guid.NewGuid().ToString("N"));
                    CliReply proof = null;
                    string probeException = null;
                    string token = "DWD_WB_" + Guid.NewGuid().ToString("N");
                    try
                    {
                        Directory.CreateDirectory(folder);
                        proof = Execute(node, cli, folder, null, NewRequestId(), "Reply with only " + token + ".", options, stop, TimeSpan.FromSeconds(75));
                    }
                    catch (Exception error)
                    {
                        // Any exception must surface as a white-box event. A null proof with no
                        // exception detail makes CLI availability invisible and is not actionable.
                        probeException = error.GetType().Name;
                        WorkBuddyRuntime.Record(work.DirectoryPath, "probe_exception", probeException + ": " + error.Message);
                        Program.LogRuntimeFailure(error);
                    }
                    finally
                    {
                        // Never remove outputs written by the native client or the user.
                        try { Directory.Delete(folder, false); } catch (IOException) { }
                        lock (probeLock)
                        {
                            probePending = false;
                            // A newer stamp means settings changed mid-probe; discard this result
                            // instead of caching it against the wrong configuration.
                            if (verifiedOptions == stamp)
                            {
                                bool ok = proof != null && proof.Success && (proof.Text ?? "").Trim() == token;
                                int valid = 15, retry = 2;
                                try
                                {
                                    var runtime = WorkBuddyRuntimeSettings.Read(work.DirectoryPath);
                                    valid = runtime.ValidMinutes;
                                    retry = runtime.RetryMinutes;
                                    if (ok) WorkBuddyRuntime.Record(work.DirectoryPath, "probe_ok",
                                        "CLI 预检通过，凭据来源 " + WorkBuddyRuntime.AuthProvider(runtime).Resolve(runtime).Source);
                                }
                                catch (Exception error)
                                {
                                    // Never leave the loop stuck on "checking" when settings break.
                                    ok = false;
                                    WorkBuddyRuntime.Record(work.DirectoryPath, "probe_error", error.GetType().Name);
                                }
                                if (!ok && proof != null && proof.Failure != null && proof.Failure.Limited && !proof.NeedsLogin)
                                {
                                    PauseQuota(stamp,proof.Failure);
                                    probeAfter = DateTimeOffset.MinValue;
                                    probeStatus = QuotaHold(stamp);
                                }
                                else if (ok)
                                {
                                    verifiedUntil = DateTimeOffset.UtcNow.AddMinutes(valid);
                                    probeStatus = null;
                                }
                                else
                                {
                                    if (proof != null && proof.NeedsLogin) verifiedUntil = DateTimeOffset.MinValue;
                                    var now = DateTimeOffset.UtcNow;
                                    probeAfter = now.AddMinutes(retry);
                                    string failure = proof == null ? "预检未完成" :
                                        proof.NeedsLogin ? "鉴权失败" : "预检未通过";
                                    if (proof == null && probeException != null) failure += " · 异常 " + probeException;
                                    if (proof != null) failure += " · " + (proof.Diagnostic ?? "");
                                    WorkBuddyRuntime.Record(work.DirectoryPath, "probe_failed", failure);
                                    probeStatus = proof == null ? "WorkBuddy CLI 预检未完成。正文尚未发出。" :
                                        proof.NeedsLogin ? "等待 WorkBuddy 命令行登录。正文尚未发出。" :
                                        "WorkBuddy CLI 预检未通过。正文尚未发出。";
                                    if (proof == null && probeException != null) probeStatus += "异常 " + probeException + "。";
                                    if (proof != null) probeStatus += proof.Diagnostic;
                                }
                            }
                        }
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            catch
            {
                lock (probeLock) probePending = false;
                throw;
            }
        }

        private void Submit(RequestItem item, string node, string cli, string folder, string path, string id,
            WorkBuddyOptions options, CancellationToken stop)
        {
            var claimed = queue.Read().Single(entry => entry.Id == item.Id);
            if (claimed.WorkBuddyClaim != id || claimed.State != "处理中" || claimed.WorkId != item.WorkId ||
                claimed.Target != item.Target || claimed.Body != item.Body) return;
            bool trackSend = SharedConversation.IsWorkBuddyFlagAssignment(item);
            if (trackSend && !queue.AdvanceWorkBuddy(claimed, "处理中", CliSendCheckpoint(id, false))) return;
            if (trackSend) claimed = queue.Read().Single(entry => entry.Id == item.Id);
            string hold = AssignmentHold(claimed);
            if (hold != null)
            {
                queue.AdvanceWorkBuddy(claimed, "受阻", hold + " 本次领取未发送。");
                return;
            }
            string native = null;
            var account = ProbeStamp(options);
            long seenLength = -1, seenStamp = -1;
            Action<CliReply> reconcileReceipt = progress => {
                // Cross-conversation observation runs on every tick, even after this message
                // already has its native receipt. Otherwise the early return below would stop
                // promoting other conversations for the whole time this CLI stays blocked.
                ObserveWaitingCli(item);
                var file = new FileInfo(path);
                if (!file.Exists || (seenLength == file.Length && seenStamp == file.LastWriteTimeUtc.Ticks)) return;
                bool first = native == null;
                try
                {
                    var logRows = WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target),folder);
                    if (logRows == null) return;
                    if (first) native = NativeForRequest(logRows,id);
                    var issue = NativeFailure(logRows,native,id);
                    if (issue != null) progress.Track(issue,true);
                    if (native != null && options.CanSwitch)
                    {
                        var answer = logRows.LastOrDefault(r => MatchesAnswer(r,native,options,id));
                        if (answer != null && WorkBuddyOptions.IsPaidFlash(answer.WorkBuddyEffectiveModel))
                            progress.Progress(DateTimeOffset.UtcNow,true);
                        else if (seenLength >= 0 && file.Length > seenLength && progress.Failure != null &&
                            logRows.LastOrDefault(r => r.Author == "用户" && r.Id == native) == logRows.LastOrDefault(r => r.Author == "用户"))
                            progress.Progress(DateTimeOffset.UtcNow,false);
                    }
                    seenLength = file.Length;
                    seenStamp = file.LastWriteTimeUtc.Ticks;
                }
                catch (IOException) { return; }
                if (first && native != null && queue.AdvanceWorkBuddy(claimed, "处理中", NativePrefix + native + DeliveredAwaitingReply))
                    claimed = queue.Read().Single(entry => entry.Id == item.Id);
            };
            bool textOnly = IsAutomaticAssignment(item) &&
                !new SharedConversation(work, new Coordination(work), queue).WorkBuddyAssignmentUsesExistingTools(item);
            string body = AssignmentBody(item, textOnly);
            var images = new List<Dictionary<string, object>>();
            if (item.Attachments != null && item.Attachments.Count > 0)
            {
                string attachmentFolder = queue.AttachmentFolder(item);
                var documents = new List<string>();
                foreach (var attachment in item.Attachments)
                {
                    if (trackSend)
                    {
                        byte[] bytes;
                        try { bytes = WorkBuddyAttachmentHandoff.ReadSelectedPng(queue, item, attachment); }
                        catch (Exception ex)
                        {
                            if (!(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)) throw;
                            queue.AdvanceWorkBuddy(claimed, "受阻", "本轮截图无法读取，本次未发送。");
                            return;
                        }
                        images.Add(new Dictionary<string, object> {
                            { "type", "image" }, { "source", new Dictionary<string, object> {
                                { "type", "base64" }, { "media_type", "image/png" }, { "data", Convert.ToBase64String(bytes) } } } });
                        continue;
                    }
                    string attachmentPath = RequestAttachment.KeyPattern.IsMatch(attachment.StorageKey) ?
                        Path.Combine(attachmentFolder, Path.GetFileName(attachment.StorageKey)) : null;
                    if (attachmentPath == null || !File.Exists(attachmentPath))
                    {
                        // Surface the missing file instead of silently dropping the attachment.
                        body += "\n【附件未能随本条投递：" + attachment.Name + "（留存副本缺失）】";
                        continue;
                    }
                    string mime = ImageMime(attachmentPath);
                    // base64 inflates bytes by ~4/3 and the JSON serializer caps at 8 MB; keep headroom.
                    if (mime == null || attachment.Bytes > 4500 * 1024)
                    {
                        documents.Add(attachment.Name + "：" + attachmentPath);
                        continue;
                    }
                    try
                    {
                        images.Add(new Dictionary<string, object> {
                            { "type", "image" },
                            { "source", new Dictionary<string, object> {
                                { "type", "base64" }, { "media_type", mime },
                                { "data", Convert.ToBase64String(File.ReadAllBytes(attachmentPath)) } } }
                        });
                    }
                    catch (IOException) { documents.Add(attachment.Name + "：" + attachmentPath); }
                    catch (UnauthorizedAccessException) { documents.Add(attachment.Name + "：" + attachmentPath); }
                }
                if (documents.Count > 0)
                    body += "\n\n--- 工作台附件（本机文件，请用 Read 工具读取）---\n" + String.Join("\n", documents);
            }
            string outbound;
            if (!TryBuildOutbound(item, body, out outbound))
            {
                queue.AdvanceWorkBuddy(claimed, "受阻", IsAutomaticAssignment(item) ? AssignmentTooLong : WorkflowTooLong);
                return;
            }
            if (!ReviewDeliveryAllowed(item))
            {
                queue.AdvanceWorkBuddy(claimed, "受阻", DesignReviewPermissionChanged);
                return;
            }
            hold = AssignmentHold(claimed);
            if (hold != null)
            {
                queue.AdvanceWorkBuddy(claimed, "受阻", hold + " 本次领取未发送。");
                return;
            }
            Func<Action,bool> guardedWrite = write => queue.TryWriteClaimedWorkBuddy(claimed,id,live => {
                var owner = work.Read(WorkStore.Now.Date).Work.SingleOrDefault(w => w.WorkId == live.WorkId);
                string log;
                if (owner == null || stop.IsCancellationRequested) return false;
                var session = history.OpenDeliverySession(owner,live,out log);
                if (session == null || !WorkBuddyHistory.SameFolder(session.Directory,folder) ||
                    !String.Equals(log,path,StringComparison.OrdinalIgnoreCase) || stop.IsCancellationRequested) return false;
                var config = WorkBuddyRuntimeSettings.Read(work.DirectoryPath);
                if (WorkBuddyQueuePolicy.Expired(live,WorkStore.Now,config.QueueMinutes))
                {
                    queue.AdvanceWorkBuddy(live,"已取消",WorkBuddyQueuePolicy.ExpiredReceipt);
                    return false;
                }
                var configured = WorkBuddyOptions.Read(work.DirectoryPath);
                string reason;
                var selected = AvailableRoute(configured,config,out reason);
                if (!options.StillAuthorized(configured,config) || account != ProbeStamp(options) ||
                    selected == null || selected.Stamp != options.Stamp) return false;
                if (trackSend)
                {
                    if (!queue.AdvanceWorkBuddy(live, "处理中", CliSendCheckpoint(id, true))) return false;
                    claimed = queue.Read().Single(entry => entry.Id == item.Id);
                }
                if (WorkBuddyQueuePolicy.Expired(claimed,WorkStore.Now,config.QueueMinutes))
                {
                    queue.AdvanceWorkBuddy(claimed,"已取消",WorkBuddyQueuePolicy.ExpiredReceipt);
                    return false;
                }
                write();
                return true;
            });
            CliReply reply = Execute(node, cli, folder, WorkBindings.WorkBuddyId(item.Target), id, outbound, options, stop,
                TimeSpan.FromMinutes(15), reconcileReceipt, images, textOnly: textOnly, guardedWrite: guardedWrite);
            if (reply.Termination == "send_rejected")
            {
                queue.AdvanceWorkBuddy(claimed,"受阻","WorkBuddy 领取状态、成员或原对话已变化，本次未发送。");
                return;
            }
            reconcileReceipt(reply);
            if (reply.FreeLimit != null) PauseQuota(account,reply.FreeLimit);
            if (reply.PaidObserved && reply.Failure != null && reply.Failure.Limited)
                account = ProbeStamp(new WorkBuddyOptions(WorkBuddyOptions.PaidFlash, options.Permission));
            if (reply.NeedsLogin)
            {
                lock (probeLock)
                {
                    verifiedUntil = DateTimeOffset.MinValue;
                    probeAfter = DateTimeOffset.MinValue;
                }
            }

            if (native == null)
            {
                if (reply.Failure != null && reply.Failure.Limited)
                    StopWaiting(claimed,null,reply.Failure,reply.Diagnostic,account);
                else
                    queue.AdvanceWorkBuddy(claimed, "受阻", UnknownPrefix + "，请核查原对话。" + reply.Diagnostic);
                return;
            }
            var rows = WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target), folder);
            // A visible model reply is the source of truth for delivery, not the CLI exit code.
            // A timed-out or killed CLI may still have completed the turn on the original page.
            var terminal = NativeFailure(rows,native,id) ?? reply.Failure;
            if (NativeForRequest(rows,id) == native && HasModelReply(rows, native, options, reply.Success))
            {
                var label = ConfirmedLabel(rows,native,options);
                queue.AdvanceWorkBuddy(claimed, "待验收", NativePrefix + native + "，" + label + (reply.Success ? CliFinishedReceiptSuffix : " 回复已核对（CLI 终态未确认）。"));
            }
            else if (terminal != null)
                StopWaiting(claimed,native,terminal,reply.Diagnostic + CliReplyBaseline + ModelReplyBaseline(rows,native,options),account);
            else
            {
                // A native receipt already proves the message reached the original conversation.
                // CLI failures after that point are transport noise, not a delivery failure;
                // keep the ticket observable so a late model reply can still be verified.
                queue.AdvanceWorkBuddy(claimed, "处理中", NativePrefix + native + DeliveredAwaitingReply +
                    " 命令行后续状态不改变已送达事实。" + reply.Diagnostic + CliReplyBaseline + ModelReplyBaseline(rows, native, options));
            }
        }

        private static string ModelReplyBaseline(List<ConversationMessage> rows, string native, WorkBuddyOptions options)
        {
            var reply = rows == null ? null : rows.LastOrDefault(row => row.QuestionId == native &&
                row.Author == WorkBuddyHistory.Provider && options.MatchesModel(row.WorkBuddyEffectiveModel));
            // Only a digest of the native reply identity enters diagnostics, never model text.
            return reply == null ? "none" : DispatchQueue.DotHash(reply.Id);
        }

        internal static string CheckNative(string path, string target, string folder, string requestId)
        {
            if (path == null || requestId == null || !File.Exists(path)) return null;
            var rows = WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(target), folder);
            return NativeForRequest(rows, requestId);
        }

        private static string NativeForRequest(List<ConversationMessage> rows, string requestId)
        {
            if (rows == null) return null;
            var ids = rows.Where(row => row.Author == "用户" && row.WorkBuddyRequestId == requestId)
                .Select(row => row.Id).Distinct().Take(2).ToArray();
            Guid value;
            return ids.Length == 1 && Guid.TryParseExact(ids[0], "D", out value) ? value.ToString("D") : null;
        }

        internal static bool HasModelReply(List<ConversationMessage> rows, string native, WorkBuddyOptions options, bool exactCliCompleted = false)
        {
            if (rows == null || String.IsNullOrEmpty(native)) return false;
            var user = rows.FirstOrDefault(r => r.Id == native && r.Author == "用户");
            if (user != null && user.WorkBuddyFailure != null) return false;
            string claim = user == null ? null : user.WorkBuddyRequestId;
            if (options.PaidRouteAuthorized && (String.IsNullOrEmpty(claim) || NativeForRequest(rows,claim) != native)) return false;
            return rows.Any(row => (!row.WorkBuddyInterleavedReply || exactCliCompleted) && MatchesAnswer(row,native,options,claim));
        }

        internal static WorkBuddyOptions ClaimOptions(string receipt, string legacyPermission)
        {
            int bodyMarker = receipt.IndexOf(DesktopBodyHashPrefix, StringComparison.Ordinal);
            if (bodyMarker >= 0) receipt = receipt.Substring(0, bodyMarker);
            return WorkBuddyOptions.From(receipt.Split(new[] { " · " }, StringSplitOptions.None), legacyPermission);
        }

        internal static string ClaimId(string receipt)
        {
            if (receipt == null || !receipt.StartsWith(ClaimPrefix, StringComparison.Ordinal)) return null;
            string id = receipt.Substring(ClaimPrefix.Length).Split(new[] { " · " }, StringSplitOptions.None)[0];
            return ValidRequestId(id) ? id : null;
        }

        internal static string CliSendCheckpoint(string claim, bool attempted)
        {
            return (attempted ? CliSendStarted : CliSendPrepared) + claim;
        }

        internal static bool? ReadCliSendCheckpoint(string receipt, string claim)
        {
            if (claim == null) return null;
            if (receipt == CliSendCheckpoint(claim, true)) return true;
            return receipt == CliSendCheckpoint(claim, false) ? (bool?)false : null;
        }

        internal static bool ValidRequestId(string id)
        {
            return id != null && RequestIdPattern.IsMatch(id);
        }

        internal static string NewRequestId()
        {
            long millis = (DateTimeOffset.UtcNow.UtcTicks - 621355968000000000L) / TimeSpan.TicksPerMillisecond;
            string random = Guid.NewGuid().ToString("N");
            return millis.ToString("x12") + "7" + random.Substring(0, 3) + "8" + random.Substring(17, 15);
        }

        private static bool FindCli(string home, out string node, out string cli)
        {
            node = cli = null;
            string official = Environment.GetEnvironmentVariable("DAILYWORKDESK_WORKBUDDY_CLI");
            string systemNode = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"nodejs\node.exe");
            if (File.Exists(official) && File.Exists(systemNode))
            {
                cli = official;
                node = systemNode;
                return true;
            }
            string command;
            using (var key = Registry.ClassesRoot.OpenSubKey(@"workbuddy\shell\open\command"))
                command = key == null ? null : key.GetValue(null) as string;
            var match = Regex.Match(command ?? "", "^\\\"(?<file>[^\\\"]+)\\\" +\\\"%1\\\"$");
            string exe = match.Success ? match.Groups["file"].Value : null;
            if (exe == null || !File.Exists(exe) || !Path.GetFileName(exe).Equals("WorkBuddy.exe", StringComparison.OrdinalIgnoreCase)) return false;
            cli = Path.Combine(Path.GetDirectoryName(exe), @"resources\app.asar.unpacked\cli\dist\codebuddy-lite-wb.mjs");
            if (!File.Exists(cli)) return false;
            node = Path.Combine(home, @"binaries\node\current\node.exe");
            if (File.Exists(node)) return true;
            string versions = Path.Combine(home, @"binaries\node\versions");
            if (!Directory.Exists(versions)) return false;
            node = Directory.EnumerateDirectories(versions).OrderByDescending(Directory.GetLastWriteTimeUtc)
                .Select(dir => Path.Combine(dir, "node.exe")).FirstOrDefault(File.Exists);
            return node != null;
        }

        internal sealed class CliReply
        {
            internal bool Configured, Finished, Succeeded, NeedsLogin;
            internal int? ExitCode;
            internal string Termination = "not_started";
            internal bool StandardErrorSeen, ModelError, RateLimited, ConnectionError;
            private readonly object state = new object();
            internal volatile WorkBuddyFailure Failure, FreeLimit;
            private long lastProgress, seenNativeError, paidAt;
            internal bool PaidObserved { get { lock (state) return paidAt != 0; } }

            internal void Track(WorkBuddyFailure issue, bool native = false)
            {
                if (issue == null) return;
                lock (state)
                {
                    if (native && issue.Occurred.UtcTicks <= seenNativeError) return;
                    if (native) seenNativeError = issue.Occurred.UtcTicks;
                    if (issue.Limited && options.CanSwitch && (paidAt == 0 || issue.Occurred.UtcTicks <= paidAt) &&
                        (FreeLimit == null || (!FreeLimit.ResetAt.HasValue && issue.ResetAt.HasValue))) FreeLimit = issue;
                    if ((Finished && Succeeded) || (paidAt != 0 && issue.Occurred.UtcTicks <= paidAt)) return;
                    if (Failure == null || (issue.Limited && (!Failure.Limited ||
                        (!Failure.ResetAt.HasValue && issue.ResetAt.HasValue)))) Failure = issue;
                    if (issue.Limited) RateLimited = true;
                }
            }

            internal void Progress(DateTimeOffset now, bool paid, bool completed = false)
            {
                lock (state)
                {
                    lastProgress = now.UtcTicks;
                    if (paid && options.CanSwitch && paidAt == 0) paidAt = now.UtcTicks;
                    else if (!completed) return;
                    // Keep the original quota evidence for the next turn, never use it
                    // to stop the fallback turn after the paid model has taken over.
                    Failure = null;
                    RateLimited = ModelError = false;
                }
            }

            internal bool StopForLimit(DateTimeOffset now, int waitSeconds)
            {
                lock (state)
                {
                    if (Failure == null || !Failure.Limited || (Finished && Succeeded)) return false;
                    if (!options.CanSwitch || Finished || paidAt != 0) return true;
                    long since = Math.Max(Failure.Occurred.UtcTicks, lastProgress);
                    return now.UtcTicks - since >= TimeSpan.FromSeconds(waitSeconds).Ticks;
                }
            }

            private readonly WorkBuddyOptions options;
            internal CliReply(WorkBuddyOptions options) { this.options = options; }
            internal string Text;
            internal bool Success { get { return Configured && Finished && Succeeded && !NeedsLogin &&
                !ModelError && Termination == "exited" && ExitCode == 0; } }

            internal string Diagnostic
            {
                get
                {
                    return CliOutcomeMarker + Termination +
                        "，exit=" + (ExitCode.HasValue ? ExitCode.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown") +
                        "，result=" + (Finished ? Succeeded ? "success" : "error" : "missing") +
                        "，configured=" + (Configured ? "yes" : "no") +
                        "，diagnostic=" + (NeedsLogin ? "authentication" : RateLimited ? "rate_limit" :
                        ConnectionError ? "connection" : ModelError ? "model_error" : StandardErrorSeen ? "stderr_present" : "none") +
                        (Success ? CliSuccessfulTerminal : "");
                }
            }

            internal void ObserveError(string text)
            {
                if (String.IsNullOrWhiteSpace(text)) return;
                StandardErrorSeen = true;
                ClassifyError(text);
                ObservePrompt(text);
            }

            internal void ObservePrompt(string text)
            {
                var issue = WorkBuddyFailure.Diagnostic(text,DateTimeOffset.UtcNow);
                if (issue == null) return;
                // Do not grant a paid route on a bare number in progress logs.
                if (issue.IsCreditPrompt || Regex.IsMatch(text,@"(?i)(?:rate.limit|too many requests|quota (exceeded|exhausted)|免费额度|使用量已超出|频率限制|HTTP\S*\s+429\b|额度已?用尽)"))
                    Track(issue);
            }

            private void ClassifyError(string text)
            {
                if (String.IsNullOrEmpty(text)) return;
                NeedsLogin |= LoginRequired(text);
                RateLimited |= text.IndexOf("rate limit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    text.IndexOf("rate_limit", StringComparison.OrdinalIgnoreCase) >= 0;
                ConnectionError |= text.IndexOf("ECONNRESET", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    text.IndexOf("ECONNREFUSED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    text.IndexOf("ETIMEDOUT", StringComparison.OrdinalIgnoreCase) >= 0;
            }

            internal void Observe(Dictionary<string, object> row, string session, string id)
            {
                if (row == null) return;
                string type = TextValue(row,"type"), scope = TextValue(row,"session_id"), request = TextValue(row,"_requestId");
                if ((session != null && scope != null && scope != session) || (request != null && request != id)) return;
                if (type == "system" && TextValue(row,"subtype") == "init" && (session == null || scope == session))
                    Configured = options.MatchesModel(TextValue(row,"model")) && options.MatchesPermission(TextValue(row,"permissionMode"));
                bool error = type == "error" || Object.Equals(true,Field(row,"is_error")) || Field(row,"error") != null;
                var now = DateTimeOffset.UtcNow;
                if (error || type == "control_request")
                {
                    var control = Field(row,"request") as Dictionary<string,object>;
                    Track(WorkBuddyFailure.FromError(Field(row,"error"),now,false));
                    Track(WorkBuddyFailure.FromError(row,now,false));
                    Track(WorkBuddyFailure.Diagnostic(TextValue(row,"result") ?? TextValue(control,"message") ??
                        TextValue(control,"prompt") ?? TextValue(row,"prompt"),now));
                }
                if (request != id || (session != null && scope != session)) return;
                var message = Field(row,"message") as Dictionary<string, object>;
                if (!error && (type == "assistant" || type == "stream_event" || type == "tool_progress" ||
                    type == "tool_result" || (type == "system" && TextValue(row,"subtype") == "model_switch")))
                    Progress(now,WorkBuddyOptions.IsPaidFlash(TextValue(message,"model") ?? TextValue(row,"model")));
                if (type != "assistant" && type != "result" && type != "error") return;
                ModelError |= error;
                if (type == "result")
                {
                    string result = TextValue(row, "result");
                    Text = result ?? Text;
                    lock (state)
                    {
                        Succeeded = !error && Object.Equals(false,Field(row,"is_error"));
                        Finished = true;
                        if (Succeeded) Progress(now,WorkBuddyOptions.IsPaidFlash(TextValue(row,"model")),true);
                    }
                }
                var content = Field(message, "content") as System.Collections.IEnumerable;
                if (error)
                {
                    if (content != null)
                        foreach (var part in content.OfType<Dictionary<string, object>>())
                        {
                            var detail = TextValue(part,"text");
                            ClassifyError(detail);
                            Track(WorkBuddyFailure.Diagnostic(detail,now));
                        }
                    ClassifyError(Text);
                    if (type == "result" && !NeedsLogin && !ConnectionError)
                        Track(WorkBuddyFailure.Diagnostic(Text,now,true));
                }
            }

            private static bool LoginRequired(string text)
            {
                return text != null && (text.StartsWith("Authentication required", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("Authentication failed", StringComparison.OrdinalIgnoreCase));
            }
        }

        internal static string AssignmentBody(RequestItem item, bool textOnly = true)
        {
            if (!IsAutomaticAssignment(item)) return item.Body;
            SidecarTransmissionReview.ValidateWorkBuddyDelegationText(item.Body);
            return item.Body + "\n\n工作台上下文：任务来自当前工作绑定的共享对话。" + (textOnly ?
                "请仅用已给出的文字做本工作相关的只读分析，回复发现或建议。需要补充材料时直接说明。" :
                "请按用户明确交办的当前工作任务处理，只使用本工作所需资料。涉及资料是否可以发送时，沿用工作台的授权范围核对。");
        }

        private static string ImageMime(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".gif": return "image/gif";
                case ".webp": return "image/webp";
                case ".bmp": return "image/bmp";
                default: return null;
            }
        }

        private CliReply Execute(string node, string cli, string folder, string session, string id, string body,
            WorkBuddyOptions options, CancellationToken stop, TimeSpan timeout, Action<CliReply> observeNative = null,
            IList<Dictionary<string, object>> images = null, bool textOnly = false, Func<Action,bool> guardedWrite = null)
        {
            var result = new CliReply(options);
            if (stop.IsCancellationRequested) { result.Termination = "cancelled"; return result; }
            string scope = session == null ? "--no-session-persistence --tools \"\" --max-turns 1" : "--resume " + session;
            if (textOnly) scope += " --tools \"\" --strict-mcp-config --no-plugin-management --max-turns 1" +
                " --settings \"{\\\"disableAllHooks\\\":true}\"";
            var start = new ProcessStartInfo(node, "\"" + cli + "\" --print --input-format stream-json --output-format stream-json" +
                " --verbose " + options.ModelArguments(session != null) + " --permission-mode " + options.CliPermission + " " + scope) {
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            // Runtime policy owns the entire child environment: inherited variables, duplicate
            // case normalization, and auth injection all live in IWorkBuddyCliTransport.
            WorkBuddyRuntimeSettings runtime = WorkBuddyRuntimeSettings.Read(work.DirectoryPath);
            WorkBuddyAuthResult auth = WorkBuddyRuntime.AuthProvider(runtime).Resolve(runtime);
            IWorkBuddyCliTransport transport = WorkBuddyRuntime.Transport(runtime);
            transport.Prepare(start, runtime, work.DirectoryPath);
            transport.Inject(start, auth, runtime);
            var content = new List<object> { new { type = "text", text = body } };
            if (images != null) foreach (var image in images) content.Add(image);
            var input = new Dictionary<string, object> {
                { "type", "user" },
                { "session_id", session ?? "" },
                { "parent_tool_use_id", null },
                { "message", new { role = "user", content = content.ToArray() } },
                { "_meta", new Dictionary<string, string> { { "codebuddy.ai/conversationRequestId", id } } }
            };
            var json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            using (var process = new Process { StartInfo = start })
            {
                Action<string> output = text => {
                    if (String.IsNullOrEmpty(text) || text.Length > json.MaxJsonLength) return;
                    if (text[0] != '{') { result.ObservePrompt(text); return; }
                    Dictionary<string, object> row;
                    try { row = json.Deserialize<Dictionary<string, object>>(text); }
                    catch (ArgumentException) { return; }
                    catch (InvalidOperationException) { return; }
                    result.Observe(row, session, id);
                };
                try
                {
                    if (!process.Start()) { result.Termination = "start_failed"; return result; }
                }
                catch (Win32Exception) { result.Termination = "start_failed"; return result; }
                result.Termination = "running";
                var stderr = ReadFrames(process.StandardError,result.ObserveError,result.ObservePrompt,json.MaxJsonLength);
                var stdout = ReadFrames(process.StandardOutput,output,result.ObservePrompt,json.MaxJsonLength);
                try
                {
                    var payload = Encoding.UTF8.GetBytes(json.Serialize(input) + "\n");
                    // Persist the send boundary before writing any part of the user message.
                    Action write = () => process.StandardInput.BaseStream.Write(payload,0,payload.Length);
                    if (stop.IsCancellationRequested || (guardedWrite != null && !guardedWrite(write)))
                    {
                        result.Termination = stop.IsCancellationRequested ? "cancelled" : "send_rejected";
                        return result;
                    }
                    if (guardedWrite == null) write();
                    process.StandardInput.Close();
                    var timer = Stopwatch.StartNew();
                    long nextObservation = 0;
                    while (!process.WaitForExit(200) && !stop.IsCancellationRequested && timer.Elapsed < timeout)
                    {
                        if (observeNative != null && timer.ElapsedMilliseconds >= nextObservation)
                        {
                            nextObservation = timer.ElapsedMilliseconds + 2000;
                            observeNative(result);
                        }
                        if (result.StopForLimit(DateTimeOffset.UtcNow,runtime.FallbackSeconds)) break;
                    }
                    result.Termination = process.HasExited ? "exited" : stop.IsCancellationRequested ? "cancelled" :
                        result.StopForLimit(DateTimeOffset.UtcNow,runtime.FallbackSeconds) ? "quota_stop" : "time_limit";
                }
                catch (IOException) { result.Termination = "io_error"; }
                finally
                {
                    if (!process.HasExited)
                    {
                        try { process.Kill(); } catch (InvalidOperationException) { }
                    }
                    if (process.WaitForExit(2500))
                    {
                        Task.WaitAll(new[] {stdout,stderr},2500);
                        result.ExitCode = process.ExitCode;
                    }
                }
                return result;
            }
        }

        // Some interactive billing prompts have no line terminator. Inspect bounded plain
        // fragments immediately, while decoding structured frames only after the entire line.
        internal static async Task ReadFrames(StreamReader input, Action<string> line, Action<string> prompt, int limit)
        {
            var chars = new char[4096];
            var buffer = new StringBuilder();
            bool overflow = false;
            try
            {
                int count;
                while ((count = await input.ReadAsync(chars,0,chars.Length).ConfigureAwait(false)) > 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        char c = chars[i];
                        if (c == '\n' || c == '\r')
                        {
                            if (!overflow && buffer.Length > 0) line(buffer.ToString().TrimStart());
                            buffer.Clear();
                            overflow = false;
                        }
                        else if (buffer.Length < limit) buffer.Append(c);
                        else overflow = true;
                    }
                    if (!overflow && buffer.Length > 0 && buffer.Length <= 8192)
                    {
                        string fragment = buffer.ToString().TrimStart();
                        if (!fragment.StartsWith("{",StringComparison.Ordinal)) prompt(fragment);
                    }
                }
                if (!overflow && buffer.Length > 0) line(buffer.ToString().TrimStart());
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private static object Field(Dictionary<string, object> bag, string key)
        {
            object value;
            return bag != null && bag.TryGetValue(key, out value) ? value : null;
        }

        private static string TextValue(Dictionary<string, object> bag, string key) { return Field(bag, key) as string; }
    }
}
