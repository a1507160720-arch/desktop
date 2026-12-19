using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed partial class CodexDesktopRelay
    {
        private readonly WorkStore store;
        private readonly Coordination coordination;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();

        internal sealed class Entry
        {
            public string Ticket { get; set; }
            public string WorkId { get; set; }
            public string ThreadId { get; set; }
            public string TurnId { get; set; }
            public string State { get; set; }
            public string MessageId { get; set; }
            public string PostId { get; set; }
            public string Prompt { get; set; }
            public string WakeStatus { get; set; }
            public string ReceiverThreadId { get; set; }
            public string LaunchReceipt { get; set; }
            public string DeliveredTurnId { get; set; }
            public bool IndependentDotWake { get; set; }
            public string ProgramTargetTitle { get; set; }
            public bool ProgramDelivery { get; set; }
            public bool GuideAttempted { get; set; }
        }

        internal CodexDesktopRelay(WorkStore store) : this(store, new NativeWakeTransport()) { }

        internal CodexDesktopRelay(WorkStore store, IWakeTransport wakeTransport)
        {
            this.store = store;
            this.wakeTransport = wakeTransport;
            coordination = new Coordination(store);
        }

        private static string FileFor(WorkStore store, string ticket)
        {
            if (!Regex.IsMatch(ticket ?? "", @"\Awork-[a-f0-9]{32}\z"))
                throw new InvalidDataException("请提供原工单编号。");
            return Path.Combine(store.DirectoryPath, "coordination", "desktop-relay", ticket + ".json");
        }

        internal Entry StageDotWake(GroupPost post)
        {
            var gate = CodexDotWake.RelayGate(store, post.Id, false);
            var route = RequireDotRoute();
            return Coordination.WithTicketLock(gate.Ticket, () => {
                string path = FileFor(store, gate.Ticket);
                if (File.Exists(path))
                    return Read(path);
                var latest = CodexDotWake.RelayGate(store, post.Id, false);
                var entry = new Entry {
                    Ticket = gate.Ticket, WorkId = post.WorkId, ThreadId = route.ThreadId,
                    PostId = post.Id, State = latest.WakeStatus == "ready" && !latest.AttemptReserved ? "pending" : "not_needed",
                    WakeStatus = latest.WakeStatus, ProgramDelivery = true, IndependentDotWake = true
                };
                Save(path, entry);
                return entry;
            });
        }

        internal object[] PendingDotWake(string threadId)
        {
            var route = RequireDotRoute();
            if (route.ThreadId != threadId)
                throw new InvalidDataException("此 Codex 对话没有当前桌面唤醒投递权限。");
            var folder = Path.GetDirectoryName(FileFor(store, "work-" + new string('0',32)));
            if (!Directory.Exists(folder)) return new object[0];
            return Directory.EnumerateFiles(folder, "work-*.json").Select(Read)
                .Where(entry => entry.PostId != null && entry.ReceiverThreadId != null && entry.ThreadId == threadId && entry.State == "pending")
                .Select(entry => (object)new { entry.Ticket, entry.WorkId, entry.ThreadId, entry.PostId })
                .ToArray();
        }

        internal object ClaimDotWake(string id, string threadId, string turnId)
        {
            Guid expected;
            if (turnId != "idle" && !Guid.TryParseExact(turnId, "D", out expected))
                throw new InvalidDataException("请先核验桌面原对话的活动回合或空闲状态。");
            return Coordination.WithTicketLock<object>(id, () => {
                string path = FileFor(store, id);
                var entry = Read(path);
                var route = RequireDotRoute();
                if (entry.PostId == null || entry.ReceiverThreadId == null || entry.State != "pending" || entry.ThreadId != threadId ||
                    route.ThreadId != threadId)
                    return new { Allowed = false };
                var gate = CodexDotWake.RelayGate(store, entry.PostId, false);
                RequireDotTicket(entry, gate);
                if (gate.WakeStatus != "ready" || gate.AttemptReserved)
                {
                    entry.State = "not_needed";
                    entry.WakeStatus = gate.WakeStatus;
                    Save(path, entry);
                    return new { Allowed = false, entry.WakeStatus };
                }
                var post = CodexDotWake.ReadIndexedPost(store.DirectoryPath, entry.PostId, true);
                var dot = post.Deliveries.Single(d => d.Member == DispatchQueue.DotDestination);
                entry.TurnId = turnId;
                entry.State = "receipt_pending";
                entry.Prompt = "[DWD-CODEX-RELAY " + id + "]\n" + CodexDotWake.CreateFastNotice(post, dot, useStagedCandidate: false);
                Save(path, entry);
                return new {
                    Allowed = true, entry.Ticket, entry.PostId, entry.ThreadId, entry.TurnId, entry.Prompt
                };
            });
        }

        internal object ConfirmDotWake(string id, string threadId, string turnId)
        {
            return Coordination.WithTicketLock<object>(id, () => {
                string path = FileFor(store, id);
                var entry = Read(path);
                var route = RequireDotRoute();
                if (entry.PostId == null || entry.ReceiverThreadId == null || entry.ThreadId != threadId || entry.ThreadId != route.ThreadId ||
                    entry.TurnId != turnId || (entry.State != "receipt_pending" && entry.State != "delivered"))
                    throw new InvalidDataException("桌面回执与登记的 Dot 唤醒不符。");
                var post = CodexDotWake.ReadIndexedPost(store.DirectoryPath, entry.PostId, true);
                var dot = post.Deliveries.Single(d => d.Member == DispatchQueue.DotDestination);
                if (post.WorkId != entry.WorkId || dot.Ticket != entry.Ticket)
                    throw new InvalidDataException("对应的 Dot 原单已经变更。");
                if (entry.State == "receipt_pending")
                {
                    var receipt = CodexDirectDelivery.FindDesktopRelayReceipt(route,
                        Path.GetDirectoryName(store.DirectoryPath), turnId == "idle" ? null : turnId, entry.Prompt, entry.ReceiverThreadId);
                    if (receipt != null)
                    {
                        entry.MessageId = receipt.MessageId;
                        entry.DeliveredTurnId = receipt.TurnId;
                        entry.State = "delivered";
                        entry.Prompt = null;
                        Save(path, entry);
                    }
                }
                return new { entry.Ticket, entry.PostId, entry.ThreadId, entry.TurnId, entry.DeliveredTurnId, entry.State, entry.MessageId };
            });
        }

        private CoordinationRoute RequireDotRoute()
        {
            var route = coordination.CodexRouteFor(CodexDotWake.WorkId);
            if (route == null || !CodexDotWake.Supports(CodexDotWake.WorkId, "codex://threads/" + route.ThreadId) ||
                store.IsDemo || !CodexDotWake.Enabled(store.DirectoryPath))
                throw new InvalidDataException("工作台的 Dot 唤醒绑定不可用。");
            return route;
        }

        private static void RequireDotTicket(Entry entry, CodexDotWake.WakeGate gate)
        {
            if (gate.Ticket != entry.Ticket || gate.WorkId != entry.WorkId || gate.Id != entry.PostId)
                throw new InvalidDataException("桌面中继与 Dot 原单不一致。");
        }


        private string previousPending;

        internal string ReconcileNextReceipt(string previous)
        {
            var folder = Path.GetDirectoryName(FileFor(store, "work-" + new string('0',32)));
            if (!Directory.Exists(folder)) return null;
            var entries = Directory.EnumerateFiles(folder, "work-*.json")
                .Select(path => new { Entry = Read(path), Created = File.GetCreationTimeUtc(path) }).ToArray();
            var receipts = entries.Select(record => record.Entry)
                .Where(entry => entry.State == "receipt_pending")
                .OrderBy(entry => entry.Ticket, StringComparer.Ordinal).ToArray();
            var next = receipts.FirstOrDefault(entry => StringComparer.Ordinal.Compare(entry.Ticket, previous) > 0) ??
                receipts.FirstOrDefault();
            if (next != null) FollowWake(next);

            // Recover previously unclaimed tickets in their original order, independently of receipt polling.
            var pending = entries.Where(record => record.Entry.State == "pending")
                .OrderBy(record => record.Created).ThenBy(record => record.Entry.Ticket, StringComparer.Ordinal)
                .Select(record => record.Entry).ToArray();
            if (pending.Length > 0)
            {
                int last = Array.FindIndex(pending, entry => entry.Ticket == previousPending);
                var wake = pending[(last + 1) % pending.Length];
                previousPending = wake.Ticket;
                FollowWake(wake);
            }
            return next == null ? null : next.Ticket;
        }

        private void FollowWake(Entry entry)
        {
            try
            {
                if (entry.ProgramDelivery || entry.State == "pending") AdvanceProgramWake(entry.Ticket, guide: true);
                else if (entry.PostId != null) ConfirmDotWake(entry.Ticket, entry.ThreadId, entry.TurnId);
                else ConfirmTicket(entry.Ticket, entry.ThreadId, entry.TurnId, entry.ReceiverThreadId);
            }
            catch (InvalidDataException) { }
            catch (IOException) { }
        }

        internal static string DotWakeDetail(string data, GroupPost post, GroupDelivery row)
        {
            if (row.Member != DispatchQueue.DotDestination ||
                !Regex.IsMatch(row.Ticket ?? "", @"\Awork-[a-f0-9]{32}\z"))
                return row.Detail;
            string file = Path.Combine(data, "coordination", "desktop-relay", row.Ticket + ".json");
            if (!File.Exists(file)) return row.Detail;
            var entry = new JavaScriptSerializer().Deserialize<Entry>(File.ReadAllText(file, Encoding.UTF8));
            if (entry == null || entry.PostId != post.Id || entry.WorkId != post.WorkId || entry.Ticket != row.Ticket)
                return row.Detail;
            if (entry.State == "delivered")
                return (entry.ProgramDelivery ? ProgramDelivered :
                    entry.TurnId == "idle" ? "已由 Codex 桌面启动新回合" : "已由 Codex 桌面引导") +
                    " · 原生消息 " + entry.MessageId;
            if (entry.ProgramDelivery && entry.State == "pending" && post.Deliveries.Any(d => d.Member == "Codex"))
                return "等待工作台助手接收 Dot 唤醒";
            if (entry.ProgramDelivery && entry.State != "not_needed")
                return entry.State == "pending" ? ProgramPending :
                    Coordination.IsCodexQueueReceipt(entry.LaunchReceipt, entry.ThreadId)
                        ? "已入原 Codex 对话队列，等待原生送达回执" : ProgramUnconfirmed;
            if (entry.State == "receipt_pending") return "Codex 桌面已领取，等待原生送达回执";
            if (entry.State == "not_needed")
                return entry.WakeStatus == "dot_already_completed" ? "Dot 原单已完成" :
                    entry.WakeStatus == "dot_already_claimed" ? "Dot 已领取原单" : "Dot 原单无须再次唤醒";
            return Coordination.IsCodexQueueReceipt(entry.LaunchReceipt, entry.ReceiverThreadId)
                ? "独立接收对话已接收启动请求 · " + entry.LaunchReceipt : entry.LaunchReceipt ?? row.Detail;
        }

        private Entry Read(string path)
        {
            return json.Deserialize<Entry>(File.ReadAllText(path, Encoding.UTF8));
        }

        private void Save(string path, Entry entry)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string next = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var bytes = Encoding.UTF8.GetBytes(json.Serialize(entry));
            try
            {
                using (var stream = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(next, path, null);
                else File.Move(next, path);
            }
            finally { if (File.Exists(next)) File.Delete(next); }
        }
    }
}
