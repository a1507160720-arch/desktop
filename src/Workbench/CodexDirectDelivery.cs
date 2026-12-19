using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Xml;

namespace DailyWorkDesk
{
    internal enum DirectDeliveryResult { Unavailable, Confirmed, Unconfirmed }

    internal sealed class CodexChatMessage
    {
        internal string Id;
        internal bool IsUser;
        internal string Text;
    }

    internal sealed class CodexChatPage
    {
        internal string Cursor;
        internal string RevisionPath;
        internal DateTime Revision;
        internal List<CodexChatMessage> Messages = new List<CodexChatMessage>();
    }

    internal sealed partial class CodexDirectDelivery
    {
        internal const string Steered = "已引导 Codex 回合 ";
        internal const string Started = "已启动 Codex 回合 ";
        private readonly Process process;
        private readonly StreamWriter input;
        private readonly JavaScriptSerializer json;
        private int requestId;

        private CodexDirectDelivery(Process process, int maxJsonLength = 1024 * 1024)
        {
            this.process = process;
            json = new JavaScriptSerializer { MaxJsonLength = maxJsonLength };
            input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false));
        }

        internal static CodexChatPage ReadChat(CoordinationRoute route, string directory, string cursor)
        {
            return ReadHistory(route, directory, cursor, (result, path, revision) => {
                var page = ParseChatPage(result);
                page.RevisionPath = path;
                page.Revision = revision;
                return page;
            });
        }

        internal sealed class DesktopReceipt
        {
            internal string TurnId;
            internal string MessageId;
        }

        internal static string ReadDesktopRelayReceipt(CoordinationRoute route, string directory, string turnId, string prompt)
        {
            var receipt = FindDesktopRelayReceipt(route, directory, turnId, prompt);
            return receipt == null ? null : receipt.MessageId;
        }

        internal static DesktopReceipt FindDesktopRelayReceipt(CoordinationRoute route, string directory, string turnId, string prompt,
            string sourceThreadId = null)
        {
            return ReadHistory(route, directory, null, (result, path, revision) => {
                string expected = prompt.Replace("\r\n", "\n");
                var turns = ((IList)Field(result, "data")).Cast<object>();
                var matches = turns.Where(turn => turnId == null || Equals(Field(turn, "id"), turnId))
                    .SelectMany(turn => ((Field(turn, "items") as IList) ?? new object[0]).Cast<object>()
                        .Where(item => Equals(Field(item, "type"), "functionCallOutput") &&
                            Equals(Field(item, "name"), "send_message_to_thread") &&
                            Equals(Field(item, "namespace"), "codex_app") &&
                            DesktopRelayMatches(Field(item, "output") as string, expected, sourceThreadId))
                        .Select(item => new DesktopReceipt {
                            TurnId = Field(turn, "id") as string, MessageId = Field(item, "id") as string
                        }))
                    .Take(2).ToArray();
                return matches.Length == 1 && !String.IsNullOrWhiteSpace(matches[0].MessageId) &&
                    !String.IsNullOrWhiteSpace(matches[0].TurnId) ? matches[0] : null;
            });
        }

        internal static DesktopReceipt FindProgramWakeReceipt(CoordinationRoute route, string directory, string prompt)
        {
            return ReadHistory(route, directory, null, (result, path, revision) => {
                string expected = NormalizeQueuedUserText(prompt);
                var matches = ((IList)Field(result, "data")).Cast<object>()
                    .SelectMany(turn => ((Field(turn, "items") as IList) ?? new object[0]).Cast<object>()
                        .Where(item => Equals(Field(item, "type"), "userMessage") &&
                            String.Equals(NormalizeQueuedUserText(UserText(item)), expected, StringComparison.Ordinal))
                        .Select(item => new DesktopReceipt {
                            TurnId = Field(turn, "id") as string, MessageId = Field(item, "id") as string
                        }))
                    .Take(2).ToArray();
                return matches.Length == 1 && !String.IsNullOrWhiteSpace(matches[0].MessageId) &&
                    !String.IsNullOrWhiteSpace(matches[0].TurnId) ? matches[0] : null;
            });
        }

        internal static string NormalizeQueuedUserText(string value)
        {
            // Steering a queued message can append a terminal line break.
            return value.Replace("\r\n", "\n").TrimEnd('\n');
        }

        private static string UserText(object item)
        {
            var parts = (Field(item, "content") as IList) ?? new object[0];
            return String.Join("\n", parts.Cast<object>().Where(part => Equals(Field(part, "type"), "text"))
                .Select(part => Field(part, "text") as string));
        }

        private static bool DesktopRelayMatches(string output, string expected, string sourceThreadId)
        {
            string source;
            return String.Equals(DesktopRelayInput(output, out source), expected, StringComparison.Ordinal) &&
                (sourceThreadId == null || String.Equals(source, sourceThreadId, StringComparison.Ordinal));
        }

        private static string DesktopRelayInput(string output, out string sourceThread)
        {
            sourceThread = null;
            if (output == null || !output.StartsWith("<codex_delegation>", StringComparison.Ordinal))
                return null;
            try
            {
                var document = new XmlDocument { XmlResolver = null };
                using (var source = new StringReader(output))
                using (var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }))
                    document.Load(reader);
                XmlElement root = document.DocumentElement;
                XmlNodeList inputs = root.SelectNodes("input");
                var sources = root.SelectNodes("source_thread_id");
                if (root.Name != "codex_delegation" || inputs.Count != 1 || sources.Count != 1)
                    return null;
                sourceThread = sources[0].InnerText;
                return inputs[0].InnerText;
            }
            catch (XmlException) { return null; }
        }

        private static T ReadHistory<T>(CoordinationRoute route, string directory, string cursor,
            Func<object, string, DateTime, T> parse)
        {
            // A separate reader can open persisted turns even when the desktop control socket is unavailable.
            using (var child = Process.Start(new ProcessStartInfo(route.CodexExe, "app-server") {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            }))
            {
                child.ErrorDataReceived += delegate { };
                child.BeginErrorReadLine();
                var reader = new CodexDirectDelivery(child, 32 * 1024 * 1024);
                try
                {
                    // .NET Framework may have already written a BOM on redirected stdin.
                    if (child.StandardInput.Encoding.GetPreamble().Length != 0) reader.input.WriteLine();
                    if (reader.Request("initialize", new { clientInfo = new { name = "daily-workdesk-chat", version = "1" } }, 7000) == null)
                        throw new IOException("Codex 对话接口未连接。");
                    reader.Write(new { method = "initialized" });
                    var metadata = reader.Request("thread/read", new { threadId = route.ThreadId, includeTurns = false }, 7000);
                    var thread = Field(metadata, "thread");
                    if (!String.Equals(Field(thread, "id") as string, route.ThreadId, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("未读到此绑定的 Codex 对话。");
                    var path = RevisionFile(Field(thread, "path") as string);
                    var revision = String.IsNullOrEmpty(path) ? DateTime.MinValue : File.GetLastWriteTimeUtc(path);
                    var result = reader.Request("thread/turns/list", new {
                        threadId = route.ThreadId, cursor, limit = 8, itemsView = "full", sortDirection = "desc"
                    }, 12000);
                    if (!(Field(result, "data") is IList)) throw new IOException("Codex 暂未返回对话历史。");
                    return parse(result, path, revision);
                }
                finally
                {
                    reader.input.Dispose();
                    if (!child.WaitForExit(500)) child.Kill();
                }
            }
        }

        internal static string RevisionFile(string path)
        {
            // Codex returns extended Windows paths; the WPF .NET Framework runtime uses legacy path parsing.
            if (path == null) return null;
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path.Substring(8);
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                return path.Length > 6 && path[5] == ':' ? path.Substring(4) : null;
            return path;
        }

        internal static CodexChatPage ParseChatPage(object result)
        {
            var page = new CodexChatPage { Cursor = Field(result, "nextCursor") as string };
            var turns = (IList)Field(result, "data");
            foreach (var turn in turns.Cast<object>().Reverse())
            {
                var items = Field(turn, "items") as IList;
                if (items == null) continue;
                foreach (var item in items)
                {
                    var kind = Field(item, "type") as string;
                    var id = Field(item, "id") as string;
                    if (String.IsNullOrEmpty(id)) continue;
                    string body = null;
                    bool isUser = kind == "userMessage";
                    if (kind == "userMessage")
                    {
                        var parts = Field(item, "content") as IList;
                        if (parts != null)
                            body = String.Join("\n", parts.Cast<object>().Where(p => Equals(Field(p, "type"), "text"))
                                .Select(p => Field(p, "text") as string));
                        if (SharedConversation.IsCodexContextWrapper(body ?? "")) continue;
                    }
                    else if (kind == "agentMessage" && !Equals(Field(item, "phase"), "commentary"))
                        body = Field(item, "text") as string;
                    else if (kind == "functionCallOutput" && Equals(Field(item, "name"), "send_message_to_thread") &&
                        Equals(Field(item, "namespace"), "codex_app"))
                    {
                        string sourceThread;
                        var input = DesktopRelayInput(Field(item, "output") as string, out sourceThread);
                        if (input != null && input.StartsWith("[DWD-CODEX-RELAY ", StringComparison.Ordinal) &&
                            MainWindow.AssistantAttachmentTicketId(input) != null)
                        {
                            body = input;
                            isUser = true;
                        }
                    }
                    if (!String.IsNullOrWhiteSpace(body))
                        page.Messages.Add(new CodexChatMessage { Id = id, IsUser = isUser, Text = body });
                }
            }
            return page;
        }

        internal static DirectDeliveryResult TrySend(CoordinationRoute route, string directory, string notice, out string receipt)
        {
            receipt = null;
            Process child = null;
            bool sent = false;
            try
            {
                child = Process.Start(new ProcessStartInfo(route.CodexExe, "app-server proxy") {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                });
                child.ErrorDataReceived += delegate { };
                child.BeginErrorReadLine();
                var client = new CodexDirectDelivery(child);
                if (client.Request("initialize", new { clientInfo = new { name = "daily-workdesk", version = "1" } }, 4500) == null)
                    return DirectDeliveryResult.Unavailable;
                client.Write(new { method = "initialized" });
                var metadata = client.Request("thread/read", new { threadId = route.ThreadId, includeTurns = false }, 4500);
                object thread = Field(metadata, "thread");
                if (!String.Equals(Field(thread, "id") as string, route.ThreadId, StringComparison.OrdinalIgnoreCase))
                    return DirectDeliveryResult.Unavailable;
                string state = Field(Field(thread, "status"), "type") as string;
                var input = new[] { new { type = "text", text = notice } };

                if (state == "active")
                {
                    var recent = client.Request("thread/turns/list",
                        new { threadId = route.ThreadId, limit = 5, itemsView = "notLoaded" }, 4500);
                    var turns = Field(recent, "data") as IList;
                    if (turns == null) return DirectDeliveryResult.Unavailable;
                    var active = turns.Cast<object>().Where(item => Equals(Field(item, "status"), "inProgress")).ToList();
                    string turnId = active.Count == 1 ? Field(active[0], "id") as string : null;
                    if (String.IsNullOrWhiteSpace(turnId)) return DirectDeliveryResult.Unavailable;
                    sent = true;
                    var result = client.Request("turn/steer", new { threadId = route.ThreadId, input, expectedTurnId = turnId }, 11000);
                    if (!Equals(Field(result, "turnId"), turnId)) return Unconfirmed(out receipt);
                    receipt = Steered + turnId + " · 对话 " + route.ThreadId;
                    return DirectDeliveryResult.Confirmed;
                }

                // A persisted but unloaded thread may be owned by a different desktop runtime.
                if (state != "idle") return DirectDeliveryResult.Unavailable;
                sent = true;
                var started = client.Request("turn/start", new { threadId = route.ThreadId, input }, 11000);
                var startedId = Field(Field(started, "turn"), "id") as string;
                if (String.IsNullOrWhiteSpace(startedId)) return Unconfirmed(out receipt);
                receipt = Started + startedId + " · 对话 " + route.ThreadId;
                return DirectDeliveryResult.Confirmed;
            }
            catch (IOException) { return sent ? Unconfirmed(out receipt) : DirectDeliveryResult.Unavailable; }
            catch (Win32Exception) { return sent ? Unconfirmed(out receipt) : DirectDeliveryResult.Unavailable; }
            catch (InvalidOperationException) { return sent ? Unconfirmed(out receipt) : DirectDeliveryResult.Unavailable; }
            catch (ArgumentException) { return sent ? Unconfirmed(out receipt) : DirectDeliveryResult.Unavailable; }
            catch (AggregateException) { return sent ? Unconfirmed(out receipt) : DirectDeliveryResult.Unavailable; }
            finally
            {
                if (child != null)
                {
                    try { if (!child.HasExited) child.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (Win32Exception) { }
                    child.Dispose();
                }
            }
        }

        private static DirectDeliveryResult Unconfirmed(out string receipt)
        {
            receipt = "Codex 直投回执未确认。请先核对目标对话，程序未重复入队。";
            return DirectDeliveryResult.Unconfirmed;
        }

        private void Write(object message)
        {
            input.WriteLine(json.Serialize(message));
            input.Flush();
        }

        private object Request(string method, object args, int deadlineMs)
        {
            var clock = Stopwatch.StartNew();
            int id = ++requestId;
            Write(new { id, method, @params = args });
            for (long remaining = deadlineMs - clock.ElapsedMilliseconds; remaining > 0; remaining = deadlineMs - clock.ElapsedMilliseconds)
            {
                Task<string> pending = process.StandardOutput.ReadLineAsync();
                if (!pending.Wait((int)remaining)) return null;
                string line = pending.Result;
                if (line == null) return null;
                var response = json.DeserializeObject(line);
                if (Equals(Field(response, "id"), id)) return Field(response, "result");
            }
            return null;
        }

        private static object Field(object value, string name)
        {
            var map = value as Dictionary<string, object>;
            object field;
            return map != null && map.TryGetValue(name, out field) ? field : null;
        }
    }
}
