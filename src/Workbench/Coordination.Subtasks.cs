using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class SubtaskSpec
    {
        public string Key { get; set; }
        public string Title { get; set; }
    }

    internal sealed class SubtaskReport
    {
        public string Key { get; set; }
        public string Title { get; set; }
        public string State { get; set; }
        public string WorkerId { get; set; }
        public string WorkerName { get; set; }
        public string WorkerIcon { get; set; }
        public string Detail { get; set; }
        public string UpdatedAt { get; set; }
        public int Version { get; set; }
        public bool Final { get { return State == "done" || State == "failed" || State == "skipped"; } }
    }

    internal sealed class SubtaskBatch
    {
        public string TicketId { get; set; }
        public string WorkId { get; set; }
        public string Title { get; set; }
        public List<SubtaskReport> Tasks { get; set; }
        public string UpdatedAt { get; set; }
    }

    internal sealed partial class Coordination
    {
        private const string SubtaskIdPattern = @"\A[a-z0-9][a-z0-9_-]{0,39}\z";
        private const string SubtaskWorkerPattern = @"\A[a-zA-Z0-9][a-zA-Z0-9_./-]{0,127}\z";
        private const int MaxSubtaskBatchBytes = 128 * 1024;
        private static readonly string[] SubtaskStates = { "planned", "starting", "running", "blocked", "done", "failed", "skipped" };
        private static readonly UTF8Encoding SubtaskUtf8 = new UTF8Encoding(false, true);

        private string SubtaskDirectory { get { return Path.Combine(work.DirectoryPath, "coordination", "subtasks"); } }

        internal List<SubtaskBatch> SubtasksForWork(string workId)
        {
            if (!Directory.Exists(SubtaskDirectory)) return new List<SubtaskBatch>();
            return trail.Events().Where(e => e.Project == workId && e.Source == workId)
                .GroupBy(e => e.WorkId).OrderByDescending(g => g.Last().RecordedAt, StringComparer.Ordinal)
                .Select(g => ReadSubtaskBatch(g.Key)).Where(b => b != null && b.WorkId == workId).ToList();
        }

        internal SubtaskBatch ReadSubtaskBatch(string ticketId)
        {
            if (String.IsNullOrEmpty(ticketId) || !Regex.IsMatch(ticketId, @"\Awork-[a-f0-9]{32}\z"))
                throw new InvalidDataException("协调编号无效。");
            string file = Path.Combine(SubtaskDirectory, ticketId + ".json");
            try
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length > MaxSubtaskBatchBytes) throw new InvalidDataException("子任务记录超过上限。");
                    var result = ReadSubtaskJson<SubtaskBatch>(stream);
                    if (result == null || result.TicketId != ticketId || String.IsNullOrWhiteSpace(result.WorkId) ||
                        String.IsNullOrWhiteSpace(result.Title) || result.Tasks == null || result.Tasks.Count < 2 ||
                        result.Tasks.Count > 12 || result.Tasks.Any(t => t == null ||
                            !Regex.IsMatch(t.Key ?? "", SubtaskIdPattern) || String.IsNullOrWhiteSpace(t.Title) ||
                            t.Version < 1 || t.UpdatedAt == null ||
                            !SubtaskStates.Contains(t.State)) ||
                        result.Tasks.Select(t => t.Key).Distinct(StringComparer.Ordinal).Count() != result.Tasks.Count)
                        throw new InvalidDataException("子任务记录无效。");
                    return result;
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static T ReadSubtaskJson<T>(Stream stream)
        {
            try
            {
                using (var reader = new StreamReader(stream, SubtaskUtf8))
                    return new JavaScriptSerializer { MaxJsonLength = MaxSubtaskBatchBytes, RecursionLimit = 12 }.Deserialize<T>(reader.ReadToEnd());
            }
            catch (ArgumentException error) { throw new InvalidDataException("子任务 JSON 格式无效。", error); }
            catch (InvalidOperationException error) { throw new InvalidDataException("子任务 JSON 格式无效。", error); }
        }

        private CoordinationTicket VerifySubtaskOwner(string ticketId, string threadId, bool requireCurrentBinding)
        {
            var ticket = Get(ticketId);
            if (!ticket.IsAssistant || ticket.Request.WorkId == null ||
                !String.Equals(ticket.ThreadId, threadId, StringComparison.OrdinalIgnoreCase) ||
                (requireCurrentBinding && !MatchesCurrentCodexRoute(ticket)) ||
                !ticket.Events.Any(item => item.Status == Accepted))
                throw new InvalidDataException("须由本工作绑定、且已接手该事项的 Codex 主对话登记。");
            return ticket;
        }

        internal SubtaskBatch PlanSubtasks(string ticketId, string threadId, string planFile)
        {
            List<SubtaskSpec> specs;
            using (var stream = File.OpenRead(planFile))
            {
                if (stream.Length > MaxSubtaskBatchBytes) throw new InvalidDataException("子任务计划超过上限。");
                specs = ReadSubtaskJson<List<SubtaskSpec>>(stream);
            }
            if (specs == null || specs.Count < 2 || specs.Count > 12 || specs.Any(t => t == null ||
                !Regex.IsMatch(t.Key ?? "", SubtaskIdPattern) || String.IsNullOrWhiteSpace(t.Title) ||
                t.Title.Trim().Length > 120 || t.Title.Trim().Any(Char.IsControl)) ||
                specs.Select(t => t.Key).Distinct(StringComparer.Ordinal).Count() != specs.Count ||
                specs.Select(t => t.Title.Trim()).Distinct(StringComparer.Ordinal).Count() != specs.Count)
                throw new InvalidDataException("请提供 2 至 12 项子任务，键与标题不得重复；键用小写字母、数字、下划线或连字符，标题最多 120 字。");
            return WithTicketLock(ticketId, () => {
                var ticket = VerifySubtaskOwner(ticketId, threadId, true);
                var existing = ReadSubtaskBatch(ticketId);
                if (existing != null)
                {
                    if (existing.Tasks.Select(t => t.Key + "|" + t.Title).SequenceEqual(specs.Select(t => t.Key + "|" + t.Title.Trim())))
                        return existing;
                    throw new InvalidDataException("该事项已有子任务计划。先核对已有记录，不要重新派发。");
                }
                if (ticket.Latest.Status == Resolved) throw new InvalidDataException("已回传事项不能新建子任务。");
                string now = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
                var batch = new SubtaskBatch { TicketId = ticket.Id, WorkId = ticket.Request.WorkId, Title = ticket.Request.Title,
                    Tasks = specs.Select(t => new SubtaskReport { Key = t.Key, Title = t.Title.Trim(),
                        State = "planned", UpdatedAt = now, Version = 1 }).ToList() };
                SaveSubtaskBatch(batch);
                return batch;
            });
        }

        internal bool ClaimSubtask(string ticketId, string threadId, string key)
        {
            return WithTicketLock(ticketId, () => {
                var ticket = VerifySubtaskOwner(ticketId, threadId, true);
                var batch = ReadSubtaskBatch(ticketId);
                var task = batch == null ? null : batch.Tasks.SingleOrDefault(t => t.Key == key);
                if (task == null) throw new InvalidDataException("找不到这条事项下的子任务。");
                if (ticket.Latest.Status == Resolved || task.State != "planned") return false;
                task.State = "starting";
                task.Detail = "已领取启动，尚未核实是否启动。";
                task.UpdatedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
                task.Version++;
                SaveSubtaskBatch(batch);
                return true;
            });
        }

        internal SubtaskReport ReportSubtask(string ticketId, string threadId, string key, int version,
            string state, string workerId, string detail)
        {
            if (String.IsNullOrWhiteSpace(detail) || detail.Trim().Length > 800)
                throw new InvalidDataException("回填实际进展或原因，最多 800 字。");
            detail = detail.Trim();
            if (workerId == "-") workerId = null;
            if (workerId != null && !Regex.IsMatch(workerId, SubtaskWorkerPattern))
                throw new InvalidDataException("子智能体编号无效。");
            return WithTicketLock(ticketId, () => {
                // Rebinding a work stops new launches from its old conversation. The owner of
                // an already accepted ticket can still report and close it without stranding it.
                var ticket = VerifySubtaskOwner(ticketId, threadId, false);
                var batch = ReadSubtaskBatch(ticketId);
                var task = batch == null ? null : batch.Tasks.SingleOrDefault(t => t.Key == key);
                if (task == null) throw new InvalidDataException("找不到这条事项下的子任务。");
                if (task.State == state && task.WorkerId == workerId && task.Detail == detail &&
                    (version == task.Version || version == task.Version - 1)) return task;
                if (task.Version != version) throw new InvalidDataException("已有更新的回执，请先读取当前 Version，不要覆盖旧进度。");
                if (ticket.Latest.Status == Resolved || task.Final)
                    throw new InvalidDataException("已回传事项或已结项子任务不能再更新。");
                bool valid;
                if (task.State == "planned") valid = state == "skipped" && workerId == null;
                else if (task.State == "starting")
                    valid = (state == "running" && workerId != null && !batch.Tasks.Any(t => t.WorkerId == workerId)) ||
                        ((state == "skipped" || state == "failed") && workerId == null);
                else valid = (state == "running" || state == "blocked" || state == "done" || state == "failed") &&
                        task.WorkerId != null && workerId == task.WorkerId;
                if (!valid) throw new InvalidDataException("阶段或子智能体编号与已登记记录不符。");
                task.State = state;
                task.WorkerId = workerId;
                task.Detail = detail;
                task.UpdatedAt = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture);
                task.Version++;
                SaveSubtaskBatch(batch);
                return task;
            });
        }

        private void SaveSubtaskBatch(SubtaskBatch batch)
        {
            Directory.CreateDirectory(SubtaskDirectory);
            var file = Path.Combine(SubtaskDirectory, batch.TicketId + ".json");
            var next = Path.Combine(SubtaskDirectory, "." + Guid.NewGuid().ToString("N") + ".tmp");
            var bytes = SubtaskUtf8.GetBytes(new JavaScriptSerializer().Serialize(batch));
            if (bytes.Length > MaxSubtaskBatchBytes) throw new InvalidDataException("子任务记录超过上限。");
            try
            {
                using (var stream = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(file)) File.Replace(next, file, null);
                else File.Move(next, file);
            }
            finally { if (File.Exists(next)) File.Delete(next); }
        }

        internal static readonly string ParallelSubtaskGuidance =
            "若本轮确有多个可独立并行且在用户授权内的任务，先在同一已接手事项下，用 --assistant-subtasks-plan <事项ID> <当前绑定对话ID> <UTF-8计划JSON> 一次登记，JSON 为 [{\"Key\":\"evidence\",\"Title\":\"核对证据\"},{\"Key\":\"draft\",\"Title\":\"撰写独立草案\"}]。禁止把一件事拆成重复执行；对会写相同文件、操作同一浏览器或相互依赖的事项串行安排。读原计划返回的状态，再为各 planned 项调用你原生的子智能体工具，启动前先用 --assistant-subtask-claim <事项ID> <当前绑定对话ID> <子任务键> 领取；只在本次 Allowed=true 时调用一次。领取仅表示待核对，--assistant-subtasks 可回读递增后的 Version。各次启动完成后立即登记，然后一起等待，不要逐个等待才启动下一项。用 --assistant-subtask-report <事项ID> <当前绑定对话ID> <子任务键> <当前Version> <running|blocked|done|failed|skipped> <子智能体实际返回的ID或-> '<核实后的进展>'。只有实际 spawn 成功后才记 running；不可用则按实际记 failed 或 skipped，勿编造 ID。拿到阶段证据及时登记，回填走主对话，不让子智能体对用户直接回答。恢复前先运行 --assistant-subtasks <事项ID> 并检查本对话已经发生的启动动作；不要因超时、断线或重复通知再次 spawn，不确定则保留待核对直到能查实。最终汇总前，每项必须据实结项，只有主 Codex 按原流程回传。这是实际回填的进度，不是对 Codex 子智能体界面的自动读取。";
    }
}
