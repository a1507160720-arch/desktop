using System;
using System.ComponentModel;
using System.IO;
using System.Linq;

namespace DailyWorkDesk
{
    internal sealed partial class CodexDesktopRelay
    {
        internal const string ProgramPending = "等待工作台投递至原 Codex 对话";
        internal const string ProgramUnconfirmed = "工作台直投原生回执待核对";
        internal const string ProgramDelivered = "工作台已直投原 Codex 对话";
        private readonly IWakeTransport wakeTransport;

        internal interface IWakeTransport
        {
            bool Enqueue(CoordinationRoute route, string directory, string prompt, out string receipt);
            void Guide(CoordinationRoute route, string prompt, Action beforeInvoke);
            CodexDirectDelivery.DesktopReceipt FindReceipt(CoordinationRoute route, string directory, string prompt);
        }

        private sealed class NativeWakeTransport : IWakeTransport
        {
            public bool Enqueue(CoordinationRoute route, string directory, string prompt, out string receipt)
            {
                return Coordination.QueueToCodex(route, directory, prompt, out receipt);
            }

            public void Guide(CoordinationRoute route, string prompt, Action beforeInvoke)
            {
                CodexDesktopSteer.TrySteer(route, prompt, true, beforeInvoke);
            }

            public CodexDirectDelivery.DesktopReceipt FindReceipt(CoordinationRoute route, string directory, string prompt)
            {
                return CodexDirectDelivery.FindProgramWakeReceipt(route, directory, prompt);
            }
        }

        internal static string ProgramMarker(string ticket)
        {
            return "[DWD-CODEX-WAKE " + ticket + "]";
        }

        internal Entry AdvanceProgramWake(string ticket, bool guide)
        {
            return Coordination.WithTicketLock(ticket, () => {
                string path = FileFor(store, ticket);
                var entry = Read(path);
                if (entry.State != "pending" && (!entry.ProgramDelivery || entry.State != "receipt_pending"))
                    return entry;

                var route = ResolveProgramRoute(entry);
                if (route == null)
                {
                    if (entry.PostId == null && entry.State == "receipt_pending")
                    {
                        var prior = coordination.Get(entry.Ticket);
                        var config = coordination.Route();
                        if (Coordination.RoleTicket(prior) && prior.ThreadId == entry.ThreadId &&
                            prior.OwnerWorkId == entry.WorkId && config != null && File.Exists(config.CodexExe))
                            SaveProgramReceipt(path,entry,new CoordinationRoute { ThreadId=prior.ThreadId,
                                ThreadTitle=prior.ThreadTitle,CodexExe=config.CodexExe },Path.GetDirectoryName(store.DirectoryPath));
                    }
                    return entry;
                }

                bool autoSteer = ModelSettings.Read(store.DirectoryPath).AutoSteerCodex;
                string directory = Path.GetDirectoryName(store.DirectoryPath);
                if (entry.State == "pending")
                {
                    if (!PrepareProgramWake(path, entry)) return entry;
                    // A legacy pending relay has not been claimed. Both transports use this same ticket lock.
                    entry.ProgramDelivery = true;
                    entry.ThreadId = route.ThreadId;
                    if (entry.PostId != null) entry.ProgramTargetTitle = route.ThreadTitle;
                    entry.ReceiverThreadId = null;
                    entry.State = "receipt_pending";
                    entry.LaunchReceipt = ProgramUnconfirmed;
                    Save(path, entry);

                    // Once the queue may have received the prompt, subsequent passes only reconcile it.
                    try
                    {
                        string receipt;
                        if (wakeTransport.Enqueue(route, directory, entry.Prompt, out receipt))
                        {
                            entry.LaunchReceipt = receipt;
                            Save(path, entry);
                        }
                    }
                    catch (IOException) { }
                    catch (Win32Exception) { }
                }

                if (SaveProgramReceipt(path, entry, route, directory)) return entry;
                if (guide && autoSteer && !entry.GuideAttempted && CanGuideProgramWake(entry) &&
                    Coordination.IsCodexQueueReceipt(entry.LaunchReceipt, entry.ThreadId))
                {
                    wakeTransport.Guide(route, entry.Prompt, () => {
                        entry.GuideAttempted = true;
                        Save(path, entry);
                    });
                    if (entry.GuideAttempted) SaveProgramReceipt(path, entry, route, directory);
                }
                return entry;
            });
        }

        private CoordinationRoute ResolveProgramRoute(Entry entry)
        {
            var route = entry.PostId == null ? coordination.RouteForTicket(coordination.Get(entry.Ticket))
                : coordination.CodexRouteFor(CodexDotWake.WorkId);
            Guid target;
            if (route == null || !Guid.TryParseExact(route.ThreadId, "D", out target) || !File.Exists(route.CodexExe))
                return null;
            if (entry.PostId == null) return entry.ThreadId == route.ThreadId ? route : null;
            if (!CodexDotWake.Supports(CodexDotWake.WorkId, "codex://threads/" + route.ThreadId) ||
                !CodexDotWake.Enabled(store.DirectoryPath)) return null;
            // Earlier versions deliberately left other works pending. A routing upgrade does not replay that backlog.
            if (!entry.IndependentDotWake && entry.WorkId != CodexDotWake.WorkId) return null;
            // Even after reconfiguration or restart, reconcile against the actual submission destination.
            if (entry.State == "receipt_pending")
                return new CoordinationRoute { ThreadId = entry.ThreadId,
                    ThreadTitle = entry.ProgramTargetTitle ?? route.ThreadTitle, CodexExe = route.CodexExe };
            var post = CodexDotWake.ReadIndexedPost(store.DirectoryPath, entry.PostId, true);
            if (post.WorkId != entry.WorkId) return null;
            return SelectDotReceiver(route, post);
        }

        private CoordinationRoute SelectDotReceiver(CoordinationRoute bound, GroupPost post)
        {
            if(post.MonitorRoot==post.Id) return null;
            var receiver = DotWakeExecutionRoute.Select(bound, CodexDotDesktopWorker.Read(store), null);
            return receiver == null || post.Deliveries.Any(d => d.Member == "Codex" &&
                String.Equals(d.Target,"codex://threads/" + receiver.ThreadId,StringComparison.OrdinalIgnoreCase)) ? null : receiver;
        }

        internal object InspectDotReceiver(string postId)
        {
            var bound = RequireDotRoute();
            var post = CodexDotWake.ReadIndexedPost(store.DirectoryPath, postId, true);
            var work = coordination.CodexRouteFor(post.WorkId);
            var selected = SelectDotReceiver(bound, post);
            return new { post.Id, post.WorkId, WorkThreadId = work == null ? null : work.ThreadId,
                ConfiguredWakeThreadId = selected == null ? null : selected.ThreadId,
                Independent = selected != null && (work == null || selected.ThreadId != work.ThreadId) };
        }

        private bool CanGuideProgramWake(Entry entry)
        {
            if(entry.PostId==null) return !GroupMonitorPolicy.IsAssignment(coordination.Get(entry.Ticket));
            if(entry.WorkId!=null)
            {
                var post=new WorkGroupLedger(store.DirectoryPath).ReadPost(entry.WorkId,entry.PostId);
                if(post!=null && post.MonitorRoot!=null) return false;
            }
            var receiver = CodexDotDesktopWorker.Read(store);
            return receiver != null && entry.ThreadId == receiver.ThreadId;
        }

        private bool PrepareProgramWake(string path, Entry entry)
        {
            if (entry.PostId != null)
            {
                var gate = CodexDotWake.RelayGate(store, entry.PostId, false);
                RequireDotTicket(entry, gate);
                if (gate.WakeStatus != "ready" || gate.AttemptReserved)
                {
                    entry.State = "not_needed";
                    entry.WakeStatus = gate.WakeStatus;
                    Save(path, entry);
                    return false;
                }
                var post = CodexDotWake.ReadIndexedPost(store.DirectoryPath, entry.PostId, true);
                var dot = post.Deliveries.Single(delivery => delivery.Member == DispatchQueue.DotDestination);
                entry.Prompt = ProgramMarker(entry.Ticket) + "\n" + CodexDotWake.CreateFastNotice(post, dot);
                return true;
            }

            var ticket = coordination.Get(entry.Ticket);
            if (ticket.ThreadId != entry.ThreadId || ticket.OwnerWorkId != entry.WorkId ||
                ticket.Request.Destination != "Codex" || String.IsNullOrEmpty(entry.Prompt))
                return false;
            if (!entry.ProgramDelivery)
            {
                string previousMarker = "[DWD-CODEX-RELAY " + entry.Ticket + "]\n";
                if (!entry.Prompt.StartsWith(previousMarker, StringComparison.Ordinal)) return false;
                entry.Prompt = ProgramMarker(entry.Ticket) + "\n" + entry.Prompt.Substring(previousMarker.Length);
            }
            if (ticket.Latest.Status == Coordination.Pending)
                coordination.RecordDesktopAttempt(entry.Ticket);
            else if (ticket.Latest.Status != Coordination.Unknown || ticket.Latest.Note != AwaitingDesktop)
            {
                entry.State = "not_needed";
                Save(path, entry);
                return false;
            }
            return true;
        }

        private bool SaveProgramReceipt(string path, Entry entry, CoordinationRoute route, string directory)
        {
            CodexDirectDelivery.DesktopReceipt receipt;
            try { receipt = wakeTransport.FindReceipt(route, directory, entry.Prompt); }
            catch (IOException) { return false; }
            catch (Win32Exception) { return false; }
            if (receipt == null) return false;

            entry.MessageId = receipt.MessageId;
            entry.DeliveredTurnId = receipt.TurnId;
            entry.State = "delivered";
            entry.Prompt = null;
            if (entry.PostId == null)
                coordination.RecordProgramWakeReceipt(entry.Ticket, entry.DeliveredTurnId, entry.MessageId);
            Save(path, entry);
            return true;
        }
    }
}
