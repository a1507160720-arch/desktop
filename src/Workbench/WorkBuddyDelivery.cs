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
        internal const string Model = "hy4std";
        internal const string Permission = "fullAccess";
        private const string NativePrefix = "WorkBuddy 原对话已接收 ";
        private const string UnknownPrefix = "WorkBuddy 投递结果待核对";

        private readonly WorkStore work;
        private readonly DispatchQueue queue;
        private readonly WorkBuddyHistory history;
        private readonly string home;
        private string emptyRevision;

        private WorkBuddyDelivery(WorkStore work)
        {
            this.work = work;
            queue = new DispatchQueue(work);
            history = new WorkBuddyHistory(work);
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".workbuddy");
        }

        internal static Task Listen(WorkStore work, CancellationToken stop)
        {
            if (work.IsDemo) return Task.FromResult(0);
            return Task.Factory.StartNew(() => new WorkBuddyDelivery(work).Run(stop),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private void Run(CancellationToken stop)
        {
            using (var gate = OpenDesktopGate())
            {
                while (!stop.IsCancellationRequested)
                {
                    if (Enter(gate, 0))
                    {
                        try { Pass(stop); }
                        catch (IOException error) { Program.LogRuntimeFailure(error); }
                        catch (InvalidDataException error) { Program.LogRuntimeFailure(error); }
                        catch (UnauthorizedAccessException error) { Program.LogRuntimeFailure(error); }
                        catch (ArgumentException error) { Program.LogRuntimeFailure(error); }
                        catch (InvalidOperationException error) { Program.LogRuntimeFailure(error); }
                        catch (System.ComponentModel.Win32Exception error) { Program.LogRuntimeFailure(error); }
                        finally { gate.ReleaseMutex(); }
                    }
                    stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
                }
            }
        }

        private void Pass(CancellationToken stop)
        {
            string revision = queue.RequestRevision();
            if (revision == emptyRevision) return;
            var requests = queue.Read().Where(item => item.Destination == WorkBuddyHistory.Provider).ToList();
            var pending = requests.Where(item => item.State == "待转交").OrderBy(item => item.CreatedAt, StringComparer.Ordinal).ToList();
            var running = requests.Where(item => item.State == "处理中").ToList();
            if (pending.Count == 0 && running.Count == 0)
            {
                emptyRevision = revision;
                return;
            }
            var activeWorks = work.Read(WorkStore.Now.Date).Work.ToDictionary(item => item.WorkId);
            foreach (var item in running)
            {
                if (stop.IsCancellationRequested) return;
                WorkEvent owner;
                string path = null;
                var session = activeWorks.TryGetValue(item.WorkId, out owner) ? history.OpenDeliverySession(owner, item.Target, out path) : null;
                if (item.WorkBuddyClaim == null) ObserveDesktop(item, session, path);
                else
                {
                    var native = session == null ? null : CheckNative(path, item.Target, session.Directory, item.WorkBuddyClaim);
                    queue.AdvanceWorkBuddy(item, "受阻", UnknownPrefix + (native == null ? "，进程已重启，请核查原对话。" : "。 " + NativePrefix + native));
                }
            }

            var blocked = new HashSet<string>(requests.Where(item => item.State == "处理中" || NeedsReview(item)).Select(item => item.Target));
            bool desktopInUse = running.Count != 0 || pending.Any(IsDesktopOffer);
            foreach (var item in pending)
            {
                if (stop.IsCancellationRequested) return;
                if (IsDesktopOffer(item))
                {
                    DateTimeOffset offeredAt;
                    if (SharedConversation.TryBeijingTime(item.UpdatedAt, out offeredAt) &&
                        WorkStore.Now - offeredAt >= TimeSpan.FromMinutes(10))
                        queue.AdvanceWorkBuddy(item, "受阻", "绑定 Codex 尚未接手，消息未送达 WorkBuddy。");
                    continue;
                }
                if (blocked.Contains(item.Target))
                {
                    Wait(item, "等待同一原对话的前一项投递。");
                    continue;
                }
                if (desktopInUse)
                {
                    Wait(item, "等待 WorkBuddy 桌面空闲。");
                    continue;
                }

                WorkEvent owner;
                string path = null;
                var session = activeWorks.TryGetValue(item.WorkId, out owner) ? history.OpenDeliverySession(owner, item.Target, out path) : null;
                if (session == null || WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target), session.Directory) == null)
                {
                    queue.AdvanceWorkBuddy(item, "受阻", "原对话、项目目录或工作绑定已变化，消息未发出。");
                    continue;
                }
                if (!IsIdle(session.Status))
                {
                    Wait(item, "等待绑定的 WorkBuddy 原对话空闲。");
                    continue;
                }
                string node, cli;
                if (!FindCli(home, out node, out cli) || !Ready(node, cli, stop))
                {
                    if (stop.IsCancellationRequested) return;
                    if (item.Id.StartsWith("wb-assignment-", StringComparison.Ordinal))
                    {
                        Wait(item, probeStatus ?? "等待 WorkBuddy CLI 可用，正文尚未投递。");
                        blocked.Add(item.Target);
                        continue;
                    }
                    OfferDesktop(item, owner, session.Directory);
                    return;
                }
                var current = history.OpenDeliverySession(owner, item.Target, out path);
                if (current == null || !IsIdle(current.Status) || stop.IsCancellationRequested) return;
                var claim = NewRequestId();
                if (queue.AdvanceWorkBuddy(item, "处理中", ClaimPrefix + claim))
                    Submit(item, node, cli, current.Directory, path, claim, stop);
                return;
            }
        }

        private static Mutex OpenDesktopGate() { return new Mutex(false, @"Local\DailyWorkDesk.WorkBuddyDesktop"); }

        private static bool Enter(Mutex gate, int milliseconds)
        {
            try { return gate.WaitOne(milliseconds); }
            catch (AbandonedMutexException) { return true; }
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
