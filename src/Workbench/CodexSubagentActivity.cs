using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class CodexSubagentSnapshot
    {
        public string Thread { get; set; }
        public List<SubtaskBatch> Batches { get; set; }
    }

    internal sealed class CodexSubagentActivity
    {
        private sealed class Agent
        {
            internal string Thread, Path, Turn, Title, State, UpdatedAt, Icon;
            internal int Version;
        }

        private readonly string parent;
        private readonly Dictionary<string, Agent> agents = new Dictionary<string, Agent>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> finishedTurns = new HashSet<string>(StringComparer.Ordinal);

        internal CodexSubagentActivity(string parent) { this.parent = parent; }

        private static object Value(Dictionary<string, object> entry, string name)
        {
            object value;
            return entry != null && entry.TryGetValue(name, out value) ? value : null;
        }

        private static string Field(Dictionary<string, object> entry, string name)
        {
            return Value(entry, name) as string;
        }

        internal void Observe(Dictionary<string, object> record, string at, string turnInput)
        {
            string type = Field(record, "type"), turn = Field(record, "turn_id");
            if (String.IsNullOrEmpty(turn) || String.IsNullOrEmpty(at)) return;
            if (type == "task_complete" || type == "task_completed" || type == "turn_aborted")
                finishedTurns.Add(turn);
            if (type != "item_started" && type != "item_completed") return;
            if (!String.Equals(Field(record, "thread_id"), parent, StringComparison.OrdinalIgnoreCase)) return;
            var item = Value(record, "item") as Dictionary<string, object>;
            string itemType = Field(item, "type");
            if (itemType == "SubAgentActivity")
            {
                string kind = Field(item, "kind");
                if (kind == "started")
                    Start(Field(item, "agent_thread_id"), Field(item, "agent_path"), turn, at, turnInput, Field(item, "icon"));
                else if (kind == "completed")
                    Finish(Field(item, "agent_thread_id"), "done", at);
                return;
            }
            if (itemType != "CollabAgentToolCall" ||
                !String.Equals(Field(item, "sender_thread_id"), parent, StringComparison.OrdinalIgnoreCase)) return;
            string tool = Field(item, "tool");
            if (tool == "spawnAgent" || tool == "spawn_agent")
            {
                var receivers = Value(item, "receiver_thread_ids") as object[];
                if (receivers != null)
                    foreach (var receiver in receivers.OfType<string>())
                        if (!agents.ContainsKey(receiver)) Start(receiver, null, turn, at, turnInput, null);
            }
            var states = Value(item, "agents_states") as Dictionary<string, object>;
            if (states == null) return;
            foreach (var state in states)
            {
                string status = Field(state.Value as Dictionary<string, object>, "status");
                if (status == "completed") Finish(state.Key, "done", at);
                if (status == "errored" || status == "failed") Finish(state.Key, "failed", at);
                if (status == "shutdown") Finish(state.Key, "skipped", at);
            }
        }

        private void Start(string id, string path, string turn, string at, string input, string icon)
        {
            Guid identity;
            if (!Guid.TryParseExact(id, "D", out identity) || identity.ToString("D") == parent) return;
            Agent previous;
            agents.TryGetValue(id, out previous);
            string title = (input ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault();
            agents[id] = new Agent {
                Thread = identity.ToString("D"), Path = path ?? (previous == null ? null : previous.Path),
                Turn = turn, State = "running", UpdatedAt = at, Icon = Icon(icon),
                Title = String.IsNullOrWhiteSpace(title) ? "Codex 子智能体" : SharedConversation.Abbreviate(title.Trim(), 90),
                Version = previous == null ? 1 : previous.Version + 1
            };
        }

        private void Finish(string id, string state, string at)
        {
            Agent agent;
            if (id == null || !agents.TryGetValue(id, out agent) || agent.State == state) return;
            agent.State = state;
            agent.UpdatedAt = at;
            agent.Version++;
        }

        private static string Icon(string value)
        {
            return String.IsNullOrWhiteSpace(value) || value.Length > 12 || value.Any(c => Char.IsControl(c) || Char.IsLetterOrDigit(c))
                ? null : value;
        }

        private string Nickname(string path, string thread)
        {
            if (path == null) return null;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string line = reader.ReadLine();
                if (String.IsNullOrWhiteSpace(line) || line.Length > 1024 * 1024) return null;
                var doc = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 40 }
                    .DeserializeObject(line) as Dictionary<string, object>;
                var data = Value(doc, "payload") as Dictionary<string, object>;
                if (Field(doc, "type") != "session_meta" || Field(data, "id") != thread ||
                    !String.Equals(Field(data, "parent_thread_id"), parent, StringComparison.OrdinalIgnoreCase)) return null;
                return Field(data, "agent_nickname");
            }
        }

        internal List<SubtaskBatch> Build(string workId, Func<string, string> sessionFile, Dictionary<string, string> nicknames)
        {
            return agents.Values.GroupBy(agent => agent.Turn)
                .OrderByDescending(group => group.Max(agent => agent.UpdatedAt), StringComparer.Ordinal)
                .Take(40).Select(group => new SubtaskBatch {
                    WorkId = workId, TicketId = "codex:" + group.Key,
                    Title = group.First().Title, UpdatedAt = group.Max(agent => agent.UpdatedAt),
                    Tasks = group.Select(agent => {
                        string nickname;
                        if (!nicknames.TryGetValue(agent.Thread, out nickname))
                        {
                            try { nickname = Nickname(sessionFile(agent.Thread), agent.Thread); }
                            catch (IOException) { }
                            catch (UnauthorizedAccessException) { }
                            catch (ArgumentException) { }
                            catch (InvalidOperationException) { }
                            if (!String.IsNullOrWhiteSpace(nickname)) nicknames[agent.Thread] = nickname;
                        }
                        bool unconfirmed = agent.State == "running" && finishedTurns.Contains(agent.Turn);
                        var label = String.IsNullOrWhiteSpace(agent.Path) ? "Codex 子智能体" :
                            agent.Path.Substring(agent.Path.LastIndexOfAny(new[] { '/', '\\' }) + 1).Replace('_', ' ').Replace('-', ' ');
                        return new SubtaskReport { Key = agent.Thread, WorkerId = agent.Thread, WorkerName = nickname,
                            WorkerIcon = agent.Icon, Title = label, State = unconfirmed ? "starting" : agent.State,
                            UpdatedAt = agent.UpdatedAt, Version = agent.Version + (unconfirmed ? 1 : 0),
                            Detail = unconfirmed ? "主对话已结束本轮，尚无此子智能体的完成记录。" : null };
                    }).ToList()
                }).ToList();
        }
    }

    internal sealed partial class SharedConversation
    {
        internal void SaveCodexSubagentActivity(string workId, string target, List<SubtaskBatch> batches)
        {
            var binding = WorkBindings.BindingFor(coordination.Route(), workId);
            if (binding == null || "codex://threads/" + binding.CodexThreadId != target) return;
            var path = Path.Combine(WorkFolder(workId), "codex-subagents.json");
            if (batches.Count == 0 && !File.Exists(path)) return;
            Write(path, new CodexSubagentSnapshot { Thread = target, Batches = batches }, notifyConversation: false);
        }

        internal List<SubtaskBatch> SubtaskMonitorForWork(string workId)
        {
            var legacy = coordination.SubtasksForWork(workId);
            if (store.IsDemo) return legacy;
            var binding = WorkBindings.BindingFor(coordination.Route(), workId);
            var snapshot = binding == null ? null :
                Read<CodexSubagentSnapshot>(Path.Combine(WorkFolder(workId), "codex-subagents.json"));
            var native = snapshot != null && snapshot.Thread == "codex://threads/" + binding.CodexThreadId &&
                snapshot.Batches != null ? snapshot.Batches : new List<SubtaskBatch>();
            var found = new HashSet<string>(native.SelectMany(batch => batch.Tasks).Select(item => item.WorkerId),
                StringComparer.OrdinalIgnoreCase);
            foreach (var batch in legacy)
            {
                batch.Tasks.RemoveAll(item => item.WorkerId != null && found.Contains(item.WorkerId));
                batch.UpdatedAt = batch.Tasks.Count == 0 ? null : batch.Tasks.Max(item => item.UpdatedAt);
                foreach (var item in batch.Tasks.Where(item => item.State == "running"))
                {
                    item.State = "starting";
                    item.Detail = "已登记执行，等待 Codex 原生状态。" +
                        (String.IsNullOrWhiteSpace(item.Detail) ? "" : "\n" + item.Detail);
                }
            }
            return native.Concat(legacy.Where(batch => batch.Tasks.Count != 0)).OrderByDescending(batch => {
                DateTimeOffset timestamp;
                return TryBeijingTime(batch.UpdatedAt, out timestamp) ? timestamp : DateTimeOffset.MinValue;
            }).ToList();
        }
    }
}
