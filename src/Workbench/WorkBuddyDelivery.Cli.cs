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
        private static readonly Regex RequestIdPattern = new Regex(@"\A[0-9a-f]{12}7[0-9a-f]{3}[89ab][0-9a-f]{15}\z");
        private static readonly string[] ProcessEnvironment = { "Path", "SystemRoot", "windir", "SystemDrive",
            "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "HOMEDRIVE", "HOMEPATH",
            "USERNAME", "USERDOMAIN", "COMPUTERNAME", "OS", "COMSPEC", "PATHEXT", "ProgramFiles",
            "ProgramFiles(x86)", "ProgramW6432", "ProgramData", "PUBLIC", "LANG", "LC_ALL" };

        private DateTimeOffset verifiedUntil, probeAfter;
        private string probeStatus;

        private bool Ready(string node, string cli, CancellationToken stop)
        {
            var now = DateTimeOffset.UtcNow;
            if (now < verifiedUntil) return true;
            if (now < probeAfter) return false;
            string folder = Path.Combine(work.DirectoryPath, "workbuddy-probe", "DailyWorkDesk.WorkBuddy." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            CliReply proof;
            string token = "DWD_WB_" + Guid.NewGuid().ToString("N");
            try
            {
                proof = Execute(node, cli, folder, null, NewRequestId(), "Reply with only " + token + ".", stop, TimeSpan.FromSeconds(75));
            }
            finally
            {
                // Never remove outputs written by the native client or the user.
                try { Directory.Delete(folder, false); } catch (IOException) { }
            }
            if (proof.Success && (proof.Text ?? "").Trim() == token)
            {
                verifiedUntil = now.AddMinutes(15);
                return true;
            }
            probeAfter = now.AddMinutes(2);
            probeStatus = proof.NeedsLogin ? "等待 WorkBuddy 命令行登录。正文尚未发出。" :
                "WorkBuddy CLI 预检未通过。正文尚未发出。";
            return false;
        }

        private void Submit(RequestItem item, string node, string cli, string folder, string path, string id, CancellationToken stop)
        {
            var claimed = queue.Read().Single(entry => entry.Id == item.Id);
            CliReply reply = Execute(node, cli, folder, WorkBindings.WorkBuddyId(item.Target), id, item.Body, stop, TimeSpan.FromMinutes(15));
            string native = CheckNative(path, item.Target, folder, id);
            if (reply.NeedsLogin)
            {
                verifiedUntil = DateTimeOffset.MinValue;
                probeAfter = DateTimeOffset.MinValue;
            }

            var rows = native == null ? null : WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(item.Target), folder);
            bool answered = rows != null && rows.Any(row => row.QuestionId == native && row.Author == WorkBuddyHistory.Provider &&
                (row.WorkBuddyEffectiveModel == Model || row.WorkBuddyEffectiveModel == "hy4"));
            if (native != null && reply.Success && answered)
                queue.AdvanceWorkBuddy(claimed, "待验收", NativePrefix + native + "，Hy4 回复已核对。");
            else if (native != null && reply.Finished)
                queue.AdvanceWorkBuddy(claimed, "受阻", NativePrefix + native +
                    (reply.NeedsLogin ? "，命令行登录失效，本轮未完成。" : "，本轮执行失败，请查看原对话。"));
            else
                queue.AdvanceWorkBuddy(claimed, "受阻", UnknownPrefix + (native == null ?
                    "，请核查原对话。" : "。 " + NativePrefix + native));
        }

        internal static string CheckNative(string path, string target, string folder, string requestId)
        {
            if (path == null || requestId == null || !File.Exists(path)) return null;
            var rows = WorkBuddyHistory.ReadLog(path, WorkBindings.WorkBuddyId(target), folder);
            if (rows == null) return null;
            var ids = rows.Where(row => row.Author == "用户" && row.WorkBuddyRequestId == requestId)
                .Select(row => row.Id).Distinct().Take(2).ToArray();
            Guid value;
            return ids.Length == 1 && Guid.TryParseExact(ids[0], "D", out value) ? value.ToString("D") : null;
        }

        internal static string ClaimId(string receipt)
        {
            if (receipt == null || !receipt.StartsWith(ClaimPrefix, StringComparison.Ordinal)) return null;
            string id = receipt.Substring(ClaimPrefix.Length);
            return ValidRequestId(id) ? id : null;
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
            string official = Environment.GetEnvironmentVariable("DAILY_WORK_DESK_WORKBUDDY_CLI");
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
            internal string Text;
            internal bool Success { get { return Configured && Finished && Succeeded && !NeedsLogin; } }

            internal void Observe(Dictionary<string, object> row, string session, string id)
            {
                if (row == null || (session != null && TextValue(row, "session_id") != session)) return;
                string type = TextValue(row, "type");
                if (type == "system" && TextValue(row, "subtype") == "init")
                    Configured = TextValue(row, "model") == Model && TextValue(row, "permissionMode") == "default";
                if (TextValue(row, "_requestId") != id || (type != "assistant" && type != "result")) return;
                if (type == "result")
                {
                    string result = TextValue(row, "result");
                    Text = result ?? Text;
                    Finished = true;
                    Succeeded = Object.Equals(false, Field(row, "is_error"));
                }
                var message = Field(row, "message") as Dictionary<string, object>;
                var content = Field(message, "content") as System.Collections.IEnumerable;
                if (content != null)
                    foreach (var part in content.OfType<Dictionary<string, object>>())
                        NeedsLogin |= LoginRequired(TextValue(part, "text"));
                NeedsLogin |= LoginRequired(Text);
            }

            private static bool LoginRequired(string text)
            {
                return text != null && (text.StartsWith("Authentication required", StringComparison.OrdinalIgnoreCase) ||
                    text.StartsWith("Authentication failed", StringComparison.OrdinalIgnoreCase));
            }
        }

        private CliReply Execute(string node, string cli, string folder, string session, string id, string body,
            CancellationToken stop, TimeSpan timeout)
        {
            var result = new CliReply();
            if (stop.IsCancellationRequested) return result;
            string scope = session == null ? "--no-session-persistence --tools \"\" --max-turns 1" : "--resume " + session;
            var start = new ProcessStartInfo(node, "\"" + cli + "\" --print --input-format stream-json --output-format stream-json" +
                " --verbose --model " + Model + " --permission-mode default " + scope) {
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            start.EnvironmentVariables.Clear();
            foreach (string key in ProcessEnvironment)
            {
                string value = Environment.GetEnvironmentVariable(key);
                if (value != null) start.EnvironmentVariables[key] = value;
            }
            start.EnvironmentVariables["DISABLE_AUTOUPDATER"] = "1";
            start.EnvironmentVariables["CODEBUDDY_CONFIG_DIR"] = home;
            start.EnvironmentVariables["WORKBUDDY_CONFIG_DIR"] = home;
            var input = new Dictionary<string, object> {
                { "type", "user" },
                { "session_id", session ?? "" },
                { "parent_tool_use_id", null },
                { "message", new { role = "user", content = new[] { new { type = "text", text = body } } } },
                { "_meta", new Dictionary<string, string> { { "codebuddy.ai/conversationRequestId", id } } }
            };
            var json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            using (var process = new Process { StartInfo = start })
            {
                process.ErrorDataReceived += (sender, line) => { };
                process.OutputDataReceived += (sender, line) => {
                    string text = line.Data;
                    if (String.IsNullOrEmpty(text) || text.Length > json.MaxJsonLength || text[0] != '{') return;
                    Dictionary<string, object> row;
                    try { row = json.Deserialize<Dictionary<string, object>>(text); }
                    catch (ArgumentException) { return; }
                    catch (InvalidOperationException) { return; }
                    result.Observe(row, session, id);
                };
                try
                {
                    if (!process.Start()) return result;
                }
                catch (Win32Exception) { return result; }
                bool interrupted = false;
                try
                {
                    process.BeginErrorReadLine();
                    process.BeginOutputReadLine();
                    var payload = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(input) + "\n");
                    process.StandardInput.BaseStream.Write(payload, 0, payload.Length);
                    process.StandardInput.Close();
                    var timer = Stopwatch.StartNew();
                    while (!process.WaitForExit(200) && !stop.IsCancellationRequested && timer.Elapsed < timeout) { }
                }
                catch (IOException) { }
                finally
                {
                    if (!process.HasExited)
                    {
                        try { process.Kill(); } catch (InvalidOperationException) { }
                        interrupted = true;
                    }
                    if (process.WaitForExit(2500)) process.WaitForExit();
                    if (interrupted) result.Finished = false;
                }
                return result;
            }
        }

        private static object Field(Dictionary<string, object> bag, string key)
        {
            object value;
            return bag != null && bag.TryGetValue(key, out value) ? value : null;
        }

        private static string TextValue(Dictionary<string, object> bag, string key) { return Field(bag, key) as string; }
    }
}
