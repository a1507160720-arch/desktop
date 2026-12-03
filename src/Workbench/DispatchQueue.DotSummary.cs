using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal sealed class DotReplySummarySource
    {
        public string workId { get; set; }
        public string requestId { get; set; }
        public string Id { get; set; }
        public string Author { get; set; }
        public string Text { get; set; }
        public object Provenance { get; set; }
    }

    internal sealed partial class DispatchQueue
    {
        private const int SummaryLength = 4000;
        private static readonly Encoding SummaryUtf8 = new UTF8Encoding(false, true);
        private static readonly Regex SummaryReference = new Regex(
            @"\nDot 执行来源：(?<provider>gemini|codex)-summary\.[0-9a-f]{64}\n引用消息编号：(?<reply>[A-Za-z0-9+/_:.=-]{1,160})\z");

        private static string SummaryKey(string provider, string replyKey) { return provider.ToLowerInvariant() + "-summary." + DotHash(replyKey); }

        private string SummaryPath(string provider, string taskId, string filename)
        {
            return Path.Combine(work.DirectoryPath, "dot-" + provider.ToLowerInvariant() + "-summaries", taskId, filename);
        }

        internal bool HasGeminiSummaryFile(string workId, string replyKey, bool completed = false)
        {
            var taskId = DotExecutionId(workId, SummaryKey("Gemini", replyKey));
            return File.Exists(SummaryPath("Gemini", taskId, completed ? "summary.md" : "source.md"));
        }

        private static string SummaryReplyKey(RequestItem task, out string provider)
        {
            provider = null;
            if (task == null || task.Destination != DotDestination) return null;
            var match = SummaryReference.Match(task.SharedWorkContext ?? "");
            if (!match.Success) return null;
            provider = match.Groups["provider"].Value == "gemini" ? "Gemini" : "Codex";
            string reply = match.Groups["reply"].Value;
            return task.Id == DotExecutionId(task.WorkId, SummaryKey(provider, reply)) ? reply : null;
        }

        internal static bool IsReplySummaryTask(RequestItem task)
        {
            string provider;
            return SummaryReplyKey(task, out provider) != null;
        }

        internal static bool IsGeminiSummaryTask(RequestItem task)
        {
            string provider;
            return SummaryReplyKey(task, out provider) != null && provider == "Gemini";
        }

        internal bool HasCodexSummaryTask(string workId, string id, IEnumerable<RequestItem> items)
        {
            string taskId = DotExecutionId(workId, SummaryKey("Codex", id));
            return items.Any(item => item.Id == taskId && item.State != "已取消");
        }

        // Both writers hold the task mutex. A retry can finish an interrupted publish without replacing a committed file.
        private static void FreezeSummaryText(string path, string text)
        {
            if (File.Exists(path))
            {
                if (File.ReadAllText(path, SummaryUtf8) != text)
                    throw new InvalidDataException("这条摘要任务已保存不同版本，请核对回复及提交的文件。");
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, text, SummaryUtf8);
                File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal RequestItem QueueGeminiSummary(string workId, string replyKey, string rootId, string fullText)
        {
            return QueueReplySummary("Gemini", workId, replyKey, rootId, fullText);
        }

        internal RequestItem QueueReplySummary(string provider, string workId, string replyKey, string rootId, string fullText)
        {
            if (provider != "Gemini" && provider != "Codex") throw new InvalidDataException("不支持此摘要来源。");
            if (!Regex.IsMatch(replyKey ?? "", @"\A[A-Za-z0-9+/_:.=-]{1,160}\z") ||
                !Regex.IsMatch(rootId ?? "", @"\A[A-Za-z0-9+/_:=-]{1,160}\z") ||
                String.IsNullOrWhiteSpace(fullText) || fullText.Length > ReplyMarkdown.BodyLimit)
                throw new InvalidDataException("需要具体的模型回复、完整原文及所属问题。");
            string key = SummaryKey(provider, replyKey);
            string taskId = DotExecutionId(workId, key);
            string args = workId + " " + taskId;
            string body = "总结 " + provider + " 这条回复的要点。领取后执行 --dot-execution-source " + args +
                "，只根据返回的 Text 原文，提炼结论、依据和仍待核实的内容。按原文信息量写一到五条简短中文要点，保留关键数字和条件。" +
                "若仅拒答、没有提供实质答复，一句话说明即可。不要推测拒答原因，也不要把提问或附件当作答复。" +
                "把要点保存为 UTF-8 Markdown 文件。用 --dot-task-finish " + args +
                " <领取GUID> <结果说明文件> <摘要.md> 交付，摘要文件正文将显示在这条 " + provider + " 回复下。";
            return WithDotTaskLock(taskId, () => {
                string source = SummaryPath(provider, taskId, "source.md");
                if (File.Exists(source))
                {
                    // The webpage and the relay can represent the same finished turn as Markdown or plain text.
                    var existing = Read().SingleOrDefault(r => r.Id == taskId);
                    if (existing != null)
                    {
                        string registeredProvider;
                        if (existing.WorkId != workId || SummaryReplyKey(existing, out registeredProvider) != replyKey || registeredProvider != provider)
                            throw new InvalidDataException("摘要来源与已登记工作不一致。");
                        return existing;
                    }
                }
                else FreezeSummaryText(source, fullText);
                return PublishDotExecution(workId, key, rootId, body, replyKey);
            });
        }

        internal DotReplySummarySource ReadReplySummarySource(RequestItem task)
        {
            string provider;
            string reply = SummaryReplyKey(task, out provider);
            if (reply == null) throw new InvalidDataException("此事项没有关联的模型摘要原文。");
            return new DotReplySummarySource { workId = task.WorkId, requestId = task.Id, Id = reply, Author = provider,
                Text = File.ReadAllText(SummaryPath(provider, task.Id, "source.md"), SummaryUtf8) };
        }

        internal Dictionary<string, string> GeminiSummaryStates(string workId)
        { return ReplySummaryStates(workId, "Gemini"); }

        internal Dictionary<string, string> ReplySummaryStates(string workId, string model)
        {
            var states = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var task in Read().Where(t => t.WorkId == workId))
            {
                string provider;
                string reply = SummaryReplyKey(task, out provider);
                if (reply != null && provider == model) states[reply] = task.State;
            }
            return states;
        }

        internal string GeminiSummaryFor(string workId, string replyKey)
        { return ReplySummaryFor(workId, "Gemini", replyKey); }

        internal string ReplySummaryFor(string workId, string provider, string replyKey)
        {
            if (String.IsNullOrEmpty(replyKey)) return null;
            string path = SummaryPath(provider, DotExecutionId(workId, SummaryKey(provider, replyKey)), "summary.md");
            return File.Exists(path) ? File.ReadAllText(path, SummaryUtf8) : null;
        }

        private RequestItem FinishReplySummary(RequestItem task, string path)
        {
            string provider;
            SummaryReplyKey(task, out provider);
            var uri = new Uri(WorkLink.Normalize(path));
            if (!uri.IsFile || !String.Equals(Path.GetExtension(uri.LocalPath), ".md", StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(Path.GetPathRoot(uri.LocalPath)).DriveType == DriveType.Network)
                throw new InvalidDataException("请交付本机 UTF-8 Markdown 摘要文件。");
            string summary;
            using (var stream = File.OpenRead(uri.LocalPath))
            {
                if (stream.Length > SummaryLength * 4L + 3) throw new InvalidDataException("请将摘要控制在 4000 字符以内。");
                using (var reader = new StreamReader(stream, SummaryUtf8, false))
                    summary = reader.ReadToEnd().TrimStart('\uFEFF');
            }
            if (String.IsNullOrWhiteSpace(summary) || summary.Length > SummaryLength)
                throw new InvalidDataException("摘要正文为空或超过 4000 字符。");
            FreezeSummaryText(SummaryPath(provider, task.Id, "summary.md"), summary);
            if (task.State == "处理中") task = UpdateCore(task.Id, "待验收", "Dot 已交回 " + provider + " 回复摘要");
            if (task.State == "待验收") task = UpdateCore(task.Id, "完成", "Dot 摘要已关联原回复");
            return task;
        }
    }
}
