using System;
using System.IO;

namespace DailyWorkDesk
{
    internal sealed partial class CodexDesktopRelay
    {
        // Also persisted on tickets written by the former desktop relay.
        internal const string AwaitingDesktop = "等待 Codex 桌面投递及原生回执";

        internal sealed class TicketReceipt
        {
            public string ThreadId { get; set; }
            public string TurnId { get; set; }
            public string MessageId { get; set; }
        }

        internal TicketReceipt ReadTicketReceipt(CoordinationTicket ticket)
        {
            string path = FileFor(store, ticket.Id);
            if (!File.Exists(path)) return null;
            var entry = Read(path);
            return entry != null && entry.PostId == null && entry.State == "delivered" &&
                entry.Ticket == ticket.Id && entry.WorkId == ticket.OwnerWorkId && entry.ThreadId == ticket.ThreadId
                ? new TicketReceipt { ThreadId = entry.ThreadId, TurnId = entry.DeliveredTurnId, MessageId = entry.MessageId }
                : null;
        }

        private CoordinationRoute TicketReceiver(CoordinationRoute target)
        {
            if (target == null) return null;
            var receiver = CodexDotDesktopWorker.Read(store);
            if (receiver == null) return null;
            if (receiver.ThreadId != target.ThreadId)
                return new CoordinationRoute { ThreadId = receiver.ThreadId, ThreadTitle = receiver.Title, CodexExe = target.CodexExe };
            // The already paired working conversation can relay the assistant's own tickets.
            var binding = WorkBindings.BindingFor(coordination.Route(), CodexDotWake.WorkId);
            return binding != null && binding.CodexThreadId == CodexDotWake.ThreadId
                ? coordination.CodexRouteFor(CodexDotWake.WorkId) : null;
        }

        // Called by Coordination while it owns the original ticket's lock.
        internal void StartTicket(CoordinationTicket ticket, CoordinationRoute route, string notice)
        {
            string path = FileFor(store, ticket.Id);
            if (File.Exists(path)) return;
            var entry = new Entry {
                Ticket = ticket.Id, WorkId = ticket.OwnerWorkId, ThreadId = route.ThreadId,
                ProgramDelivery = true, State = "pending",
                Prompt = ProgramMarker(ticket.Id) + "\n" + notice
            };
            Save(path, entry);
            coordination.RecordDesktopAttempt(ticket.Id);
        }

        internal object ClaimTicket(string id, string threadId, string turnId, string receiverThreadId)
        {
            Guid parsed;
            bool idle = turnId == "idle:none" || (turnId.StartsWith("idle:", StringComparison.Ordinal) &&
                Guid.TryParseExact(turnId.Substring(5), "D", out parsed));
            if (!idle && !Guid.TryParseExact(turnId, "D", out parsed))
                throw new InvalidDataException("请先核验绑定原对话的回合。");

            return Coordination.WithTicketLock<object>(id, () => {
                string path = FileFor(store, id);
                var entry = Read(path);
                var ticket = coordination.Get(id);
                var target = TicketRoute(entry, ticket, threadId, receiverThreadId);
                var receiver = TicketReceiver(target);
                if (GroupMonitorPolicy.IsAssignment(ticket) || !ModelSettings.Read(store.DirectoryPath).AutoSteerCodex ||
                    entry.State != "pending" || receiver == null || receiver.ThreadId != receiverThreadId ||
                    ticket.Latest.Status != Coordination.Unknown)
                    return new { Allowed = false };
                entry.State = "receipt_pending";
                entry.TurnId = turnId;
                Save(path, entry);
                return new { Allowed = true, entry.Ticket, entry.ThreadId, entry.TurnId, entry.PostId, entry.Prompt };
            });
        }

        internal object ConfirmTicket(string id, string threadId, string turnId, string receiverThreadId)
        {
            return Coordination.WithTicketLock<object>(id, () => {
                string path = FileFor(store, id);
                var entry = Read(path);
                var ticket = coordination.Get(id);
                var route = TicketRoute(entry, ticket, threadId, receiverThreadId);
                if (route == null || entry.TurnId != turnId ||
                    (entry.State != "receipt_pending" && entry.State != "delivered"))
                    throw new InvalidDataException("桌面回执与原工单或绑定不符。");

                bool idle = turnId.StartsWith("idle:", StringComparison.Ordinal);
                if (entry.State == "receipt_pending")
                {
                    var receipt = CodexDirectDelivery.FindDesktopRelayReceipt(route, Path.GetDirectoryName(store.DirectoryPath),
                        idle ? null : turnId, entry.Prompt, receiverThreadId);
                    if (receipt != null && (!idle || receipt.TurnId != turnId.Substring(5)))
                    {
                        entry.MessageId = receipt.MessageId;
                        entry.DeliveredTurnId = receipt.TurnId;
                        entry.State = "delivered";
                        entry.Prompt = null;
                        coordination.RecordDesktopReceipt(id, idle, entry.DeliveredTurnId, entry.MessageId);
                        Save(path, entry);
                    }
                }
                return new { entry.Ticket, entry.PostId, entry.ThreadId, entry.TurnId, entry.DeliveredTurnId, entry.State, entry.MessageId };
            });
        }

        private CoordinationRoute TicketRoute(Entry entry, CoordinationTicket ticket, string threadId, string receiverThreadId)
        {
            if (entry == null || entry.PostId != null || entry.Ticket != ticket.Id ||
                entry.WorkId != ticket.OwnerWorkId || entry.ThreadId != threadId || ticket.ThreadId != threadId ||
                entry.ReceiverThreadId != receiverThreadId || String.IsNullOrEmpty(receiverThreadId) ||
                threadId == receiverThreadId || ticket.Request.Destination != "Codex")
                return null;
            var route = coordination.RouteForTicket(ticket);
            return route != null && route.ThreadId == threadId ? route : null;
        }
    }
}
