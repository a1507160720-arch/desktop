using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class CodexBridge
    {
        private readonly string directory;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 32 };

        internal sealed class Settings
        {
            public string Executable { get; set; }
            public bool OfflineWorkspaceWrite { get; set; }
            public string ProjectId { get; set; }
            public string WorkId { get; set; }
        }

        internal sealed class Receipt
        {
            public string RequestId { get; set; }
            public string PromptHash { get; set; }
            public bool OfflineWorkspaceWrite { get; set; }
            public string TaskId { get; set; }
            public string Status { get; set; }
            public string SubmittedAt { get; set; }
            public string ReceiptReadAt { get; set; }
            public string Model { get; set; }
            public string Step { get; set; }
            public string OriginAgent { get; set; }
            public string OriginTarget { get; set; }
            public string Result { get; set; }
            public string Failure { get; set; }
            public string ProjectId { get; set; }
            public string WorkId { get; set; }
        }

        internal CodexBridge(string directory) { this.directory = directory; }
        internal string SettingsPath { get { return Path.Combine(directory, "codex-bridge.json"); } }
        private string ReceiptPath { get { return Path.Combine(directory, "codex-bridge-receipt.json"); } }

        internal Settings ReadSettings(string workId)
        {
            if (!File.Exists(SettingsPath)) return null;
            var settings = json.Deserialize<Settings>(File.ReadAllText(SettingsPath));
            if (settings == null || !String.Equals(settings.WorkId, workId, StringComparison.Ordinal)) return null;
            if (String.IsNullOrWhiteSpace(settings.Executable) || !Path.IsPathRooted(settings.Executable) ||
                settings.Executable.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(settings.Executable) ||
                String.IsNullOrWhiteSpace(settings.ProjectId) || settings.ProjectId.Length > 128)
                throw new InvalidDataException("Codex Bridge 配置无效。请核对本机程序、本机 MCP 配对与授权项目。");
            return settings;
        }

        internal Receipt ReadReceipt(Settings settings)
        {
            if (!File.Exists(ReceiptPath)) return null;
            var receipt = json.Deserialize<Receipt>(File.ReadAllText(ReceiptPath));
            if (receipt == null || receipt.ProjectId != settings.ProjectId || receipt.WorkId != settings.WorkId)
                throw new InvalidDataException("现有 Bridge 回执属于另一项目或客户端。请恢复对应配置。");
            return receipt;
        }

        internal static bool IsTerminal(Receipt receipt)
        {
            return receipt != null && receipt.TaskId != null &&
                (receipt.Status == "completed" || receipt.Status == "failed" || receipt.Status == "interrupted");
        }

        private string HistoryDirectory { get { return Path.Combine(directory, "codex-bridge-history"); } }

        internal Receipt[] History(Settings settings)
        {
            if (!Directory.Exists(HistoryDirectory)) return new Receipt[0];
            return Directory.EnumerateFiles(HistoryDirectory, "*.json")
                .Select(path => json.Deserialize<Receipt>(File.ReadAllText(path)))
                .Where(receipt => IsTerminal(receipt) && receipt.ProjectId == settings.ProjectId && receipt.WorkId == settings.WorkId)
                .OrderByDescending(receipt => receipt.SubmittedAt ?? receipt.ReceiptReadAt, StringComparer.Ordinal)
                .ToArray();
        }

        internal static string ReadPrompt(string path)
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidDataException("请选择本机 UTF-8 任务文件。");
            using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length > 32 * 1024 + 3) throw new InvalidDataException("任务文件最多 32 KiB。");
                using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), false))
                    return reader.ReadToEnd().TrimStart('\uFEFF');
            }
        }

        internal Receipt Submit(Settings settings, string prompt, WorkContact origin = null)
        {
            prompt = (prompt ?? "").Trim();
            if (SidecarTransmissionReview.MinimalText(prompt) != prompt)
                throw new InvalidDataException("请从任务正文移除本地绝对路径和敏感字段。");
            if (prompt.Length == 0 || Encoding.UTF8.GetByteCount(prompt) > 32 * 1024)
                throw new InvalidDataException("请输入明确授权的任务文本，最多 32 KiB。");
            using (var fileLock = File.Open(ReceiptPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var receipt = ReadReceipt(settings);
                bool replace = IsTerminal(receipt);
                if (receipt != null && receipt.TaskId != null && !replace)
                    throw new InvalidOperationException("本工作已有 Bridge 任务。请刷新原回执。");
                string hash;
                using (var sha = SHA256.Create())
                    hash = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(prompt)));
                if (receipt != null && !replace && (receipt.PromptHash != hash || receipt.OfflineWorkspaceWrite != settings.OfflineWorkspaceWrite))
                    throw new InvalidOperationException("上一单的提交回执尚未确认。请用相同任务正文重试。");
                CheckProject(settings);
                if (receipt == null || replace)
                {
                    var previous = receipt;
                    receipt = new Receipt { RequestId = Guid.NewGuid().ToString("N"), PromptHash = hash,
                        Status = "receipt_unconfirmed", ProjectId = settings.ProjectId, WorkId = settings.WorkId,
                        OfflineWorkspaceWrite = settings.OfflineWorkspaceWrite,
                        OriginAgent = origin == null ? null : origin.Agent, OriginTarget = origin == null ? null : origin.Target };
                    Save(receipt, previous);
                }
                var arguments = new Dictionary<string, object> {
                    { "project_id", settings.ProjectId }, { "prompt", prompt }, { "client_request_id", receipt.RequestId }
                };
                if (settings.OfflineWorkspaceWrite) arguments["offline_workspace_write"] = true;
                var result = Call(settings, "submit_task", arguments);
                var taskId = Field(result, "task_id") as string;
                var status = Field(result, "status") as string;
                if ((Field(result, "receipt_type") as string) != "provider_task" ||
                    String.IsNullOrWhiteSpace(taskId) || taskId.Length > 128 || String.IsNullOrWhiteSpace(status))
                    throw new InvalidDataException("Bridge 未返回可核对的任务回执。");
                receipt.TaskId = taskId;
                receipt.SubmittedAt = DateTimeOffset.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
                receipt.Status = status;
                Save(receipt);
                return receipt;
            }
        }

        internal object Refresh(Settings settings)
        {
            using (var fileLock = File.Open(ReceiptPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var receipt = ReadReceipt(settings);
                if (receipt == null || receipt.TaskId == null) throw new InvalidOperationException("提交回执尚未确认。");
                var task = Field(Call(settings, "get_task", new { task_id = receipt.TaskId, recent_event_limit = 5 }), "task");
                if (!Object.Equals(Field(task, "task_id"), receipt.TaskId) ||
                    !Object.Equals(Field(task, "project_id"), settings.ProjectId))
                    throw new InvalidDataException("Bridge 返回了不匹配的任务回执。");
                if (receipt.OfflineWorkspaceWrite &&
                    (!Object.Equals(Field(task, "network_access"), false) || !Object.Equals(Field(task, "permission_mode"), "full")))
                    throw new InvalidDataException("Bridge 回执未确认项目写入和工具断网。");
                var status = Field(task, "status") as string;
                if (String.IsNullOrWhiteSpace(status)) throw new InvalidDataException("Bridge 未返回任务状态。");
                if (IsTerminal(receipt) && status != receipt.Status)
                    throw new InvalidDataException("Bridge 返回的任务状态与已保存的终止回执不一致。");
                receipt.Status = status;
                receipt.ReceiptReadAt = DateTimeOffset.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
                receipt.Model = Field(task, "execution_model") as string;
                receipt.Step = Field(task, "current_step") as string;
                receipt.Result = Field(task, "result_summary") as string;
                receipt.Failure = Field(task, "failure_code") as string;
                Save(receipt);
                return new { status, task_id = receipt.TaskId, model = Field(task, "execution_model"),
                    step = Field(task, "current_step"), result = Field(task, "result_summary"),
                    failure = Field(task, "failure_code") };
            }
        }

        internal static string StatusLabel(string status)
        {
            switch (status)
            {
                case "awaiting_local_approval": return "待本机批准启动（请在 Codex Bridge 桌面端确认）";
                case "waiting_for_codex_approval": return "待本机批准执行（请在 Codex Bridge 桌面端确认）";
                case "starting": return "正在启动";
                case "running": return "运行中";
                case "completed": return "执行完成，回执已读回";
                case "failed": return "执行失败，已读回失败状态";
                case "interrupted": return "已中断";
                default: return "Bridge 状态 " + status;
            }
        }

        internal static bool NeedsLocalApproval(string status)
        {
            return status == "awaiting_local_approval" || status == "waiting_for_codex_approval";
        }

        internal static string ApprovalHint(string status)
        {
            if (status == "awaiting_local_approval")
                return "本条任务已送达 Bridge，等待启动批准。请切到 Codex Bridge 桌面端，对本工作批准启动；批准后回到这里点“刷新回执”读取结果。任务提交本身不会授予执行权限。";
            if (status == "waiting_for_codex_approval")
                return "Codex 正在请求执行批准。请切到 Codex Bridge 桌面端批准该请求；批准后回到这里点“刷新回执”。";
            return null;
        }

        internal static string RefreshLabel(string status)
        {
            return NeedsLocalApproval(status) ? "本机已批准？刷新回执" : "刷新回执";
        }

        internal object Check(Settings settings)
        {
            var state = Call(settings, "bridge_status", new { });
            CheckProject(settings);
            return state;
        }

        internal void OpenApprovalClient(Settings settings)
        {
            var state = Check(settings);
            if (!Object.Equals(Field(state, "mcp_state"), "ready"))
                throw new InvalidOperationException("Bridge 尚未就绪，无法打开审批入口。");
            using (Process.Start(new ProcessStartInfo(settings.Executable) {
                WorkingDirectory = Path.GetDirectoryName(settings.Executable), UseShellExecute = true })) { }
        }

        private void CheckProject(Settings settings)
        {
            var result = Call(settings, "list_projects", new { limit = 3 });
            var defaultId = Field(result, "default_project_id") as string;
            var projects = Field(result, "projects") as System.Collections.IEnumerable;
            if (String.IsNullOrWhiteSpace(defaultId) || defaultId == settings.ProjectId || projects == null ||
                !String.IsNullOrEmpty(Field(result, "next_cursor") as string))
                throw new InvalidDataException("请登记独立测试项目，并核对 Bridge 项目列表。");
            bool found = false;
            foreach (var project in projects)
            {
                var id = Field(project, "project_id") as string ?? Field(project, "id") as string;
                if (id == settings.ProjectId) found = true;
                else if (id != defaultId)
                    throw new InvalidDataException("Bridge 可见多个业务项目。请用只登记本测试项目的实例。");
            }
            if (!found) throw new InvalidDataException("Bridge 未返回此工作配置的授权项目。");
        }
        internal string Format(object result) { return json.Serialize(result); }

        internal string FormatForDisplay(object result)
        {
            var receipt = result as Receipt;
            if (receipt != null)
            {
                var hint = NeedsLocalApproval(receipt.Status) ? ApprovalHint(receipt.Status) : null;
                return String.Join(Environment.NewLine + Environment.NewLine,
                    new[] { StatusLabel(receipt.Status), hint, receipt.Model, receipt.Step, receipt.Result, receipt.Failure }
                        .Where(value => !String.IsNullOrWhiteSpace(value)));
            }
            var values = json.DeserializeObject(json.Serialize(result));
            var status = Field(values, "status") as string;
            if (status == null)
            {
                bool ready = Object.Equals(Field(values, "mcp_state"), "ready");
                return ready ? "本机 MCP 已就绪，独立项目已核对。" : "已联系 Bridge。MCP 状态为 " + Field(values, "mcp_state") + "。";
            }
            var text = new StringBuilder(StatusLabel(status));
            foreach (var field in new[] { "model", "step", "result", "failure" })
            {
                var value = Field(values, field) as string;
                if (!String.IsNullOrWhiteSpace(value)) text.AppendLine().AppendLine().Append(value);
            }
            return text.ToString();
        }

        private void Save(Receipt receipt, Receipt previous = null)
        {
            string archive = null;
            if (previous != null)
            {
                Guid requestId;
                if (!Guid.TryParseExact(previous.RequestId, "N", out requestId))
                    throw new InvalidDataException("旧 Bridge 回执请求编号无效，无法安全归档。");
                Directory.CreateDirectory(HistoryDirectory);
                archive = Path.Combine(HistoryDirectory, requestId.ToString("N") + ".json");
                if (File.Exists(archive)) throw new IOException("历史 Bridge 回执已存在，请核对回执记录。");
            }
            var temporary = ReceiptPath + ".tmp";
            File.WriteAllText(temporary, json.Serialize(receipt), new UTF8Encoding(false));
            if (File.Exists(ReceiptPath)) File.Replace(temporary, ReceiptPath, archive);
            else File.Move(temporary, ReceiptPath);
        }

        private object Call(Settings settings, string name, object arguments)
        {
            var start = new ProcessStartInfo(settings.Executable, "--mcp-stdio") {
                WorkingDirectory = Path.GetDirectoryName(settings.Executable),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
            };
            // Do not inherit model keys, tokens, or workbench-specific environment overrides.
            start.EnvironmentVariables.Clear();
            foreach (var variable in new[] { "SystemRoot", "WINDIR", "SystemDrive", "USERPROFILE", "APPDATA",
                "LOCALAPPDATA", "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "TEMP", "TMP" })
            {
                string value = Environment.GetEnvironmentVariable(variable);
                if (!String.IsNullOrEmpty(value)) start.EnvironmentVariables[variable] = value;
            }
            using (var process = Process.Start(start))
            {
                try
                {
                    process.BeginErrorReadLine();
                    using (var input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true })
                    {
                        input.WriteLine(json.Serialize(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new {
                            protocolVersion = "2025-03-26", capabilities = new { },
                            clientInfo = new { name = "DailyWorkDesk", version = "1" } } }));
                        var initialized = Read(process, 1, DateTime.UtcNow.AddSeconds(12));
                        if (Field(initialized, "protocolVersion") == null) throw new IOException("Bridge MCP 握手未完成。");
                        input.WriteLine(json.Serialize(new { jsonrpc = "2.0", method = "notifications/initialized" }));
                        input.WriteLine(json.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name, arguments } }));
                        var reply = Read(process, 2, DateTime.UtcNow.AddSeconds(25));
                        if (Object.Equals(Field(reply, "isError"), true)) throw new IOException("Bridge 拒绝了请求。请在本机 Bridge 检查配对、授权或任务状态。");
                        var structured = Field(reply, "structuredContent");
                        if (structured != null) return structured;
                        var content = Field(reply, "content") as System.Collections.IEnumerable;
                        if (content != null)
                            foreach (var item in content)
                            {
                                var body = Field(item, "text") as string;
                                if (Field(item, "type") as string == "text" && !String.IsNullOrWhiteSpace(body))
                                    return json.DeserializeObject(body);
                            }
                        throw new IOException("Bridge 未返回工具回执。");
                    }
                }
                finally
                {
                    if (!process.WaitForExit(150))
                    {
                        try { process.Kill(); }
                        catch (InvalidOperationException) { if (!process.HasExited) throw; }
                    }
                }
            }
        }

        private object Read(Process process, int id, DateTime deadline)
        {
            while (true)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) throw new IOException("等待本机 Bridge 回执超时。");
                var read = process.StandardOutput.ReadLineAsync();
                if (!read.Wait(remaining)) throw new IOException("等待本机 Bridge 回执超时。");
                if (read.Result == null) throw new IOException("本机 Bridge 已关闭连接。请核对服务和 MCP 配对。");
                var response = json.DeserializeObject(read.Result);
                if (!Object.Equals(Field(response, "id"), id)) continue;
                var result = Field(response, "result");
                if (result == null) throw new IOException("本机 Bridge 返回了 MCP 协议错误。");
                return result;
            }
        }

        private static object Field(object value, string key)
        {
            var fields = value as IDictionary<string, object>;
            object field;
            return fields != null && fields.TryGetValue(key, out field) ? field : null;
        }
    }
}
