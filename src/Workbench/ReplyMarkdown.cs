using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DailyWorkDesk
{
    internal static class ReplyMarkdown
    {
        internal const int CardLimit = 4000;
        internal const int BodyLimit = 1000000;
        private const int InlineLimit = 200;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal static bool Supports(string provider) { return SharedConversation.IsHistoryAgent(provider) || provider == "Dot"; }

        internal static string InlineExcerpt(string text)
        {
            if (text == null || text.Length <= InlineLimit) return text;
            var elements = StringInfo.GetTextElementEnumerator(text);
            for (int i = 0; i <= InlineLimit; i++)
                if (!elements.MoveNext()) return text;
            return text.Substring(0, elements.ElementIndex);
        }

        private static string Key(string value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }

        private static string Folder(string directory, string workId)
        {
            return Path.Combine(directory, "reply-markdown", Key(workId).Substring(0, 24));
        }

        private static string EventWork(WorkEvent entry)
        {
            return entry.Status == Coordination.Resolved ? entry.Project : entry.WorkId;
        }

        private static string SourcePath(string directory, WorkEvent entry)
        {
            return Path.Combine(Folder(directory, EventWork(entry)), Key(entry.EventId).Substring(0, 24) + ".source");
        }

        private static void Write(string path, string text, bool replaceUncommitted)
        {
            if (!replaceUncommitted && File.Exists(path)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, text, Utf8);
                if (replaceUncommitted && File.Exists(path)) File.Replace(temporary, path, null);
                else
                {
                    try { File.Move(temporary, path); }
                    catch (IOException) { if (!File.Exists(path)) throw; }
                }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        internal static string Save(string directory, string workId, string model, string messageId, string text)
        {
            if (!Supports(model) || String.IsNullOrEmpty(workId) || String.IsNullOrEmpty(messageId) ||
                String.IsNullOrWhiteSpace(text)) return null;
            string path = Path.Combine(Folder(directory, workId), model + " 回复 " + Key(messageId).Substring(0, 24) + ".md");
            Write(path, text, false);
            return path;
        }

        internal static void ArchiveEvent(string directory, WorkEvent entry, string model, string text)
        {
            if (!Supports(model) || String.IsNullOrWhiteSpace(text) || text.Length > BodyLimit)
                throw new InvalidDataException("模型回复须为非空文本，最多 100 万字符。");
            // User-facing Markdown can be edited without changing recorded replies or forwarded context.
            Write(SourcePath(directory, entry), model + "\n" + text, true);
        }

        private static Tuple<string, string> ReadSource(string directory, WorkEvent entry)
        {
            if (String.IsNullOrEmpty(EventWork(entry)) || String.IsNullOrEmpty(entry.EventId)) return null;
            string path = SourcePath(directory, entry);
            if (!File.Exists(path)) return null;
            string value = File.ReadAllText(path, Utf8);
            int separator = value.IndexOf('\n');
            if (separator < 0 || !Supports(value.Substring(0, separator))) return null;
            return Tuple.Create(value.Substring(0, separator), value.Substring(separator + 1));
        }

        internal static string CardText(string text)
        {
            if (text == null || text.Length <= CardLimit) return text;
            const string suffix = "\n\n…（打开 Markdown 查看完整回复）";
            int length = CardLimit - suffix.Length;
            if (Char.IsHighSurrogate(text[length - 1])) length--;
            return text.Substring(0, length).TrimEnd() + suffix;
        }

        internal static string InputFile(string path)
        {
            var uri = new Uri(WorkLink.Normalize(path));
            if (!uri.IsFile || !String.Equals(Path.GetExtension(uri.LocalPath), ".md", StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(Path.GetPathRoot(uri.LocalPath)).DriveType == DriveType.Network)
                throw new InvalidDataException("请使用本机 Markdown 回复文件。");
            var file = new FileInfo(uri.LocalPath);
            if (!file.Exists || file.Length > BodyLimit * 4L)
                throw new InvalidDataException("回复文件不存在或超过大小限制。");
            string text = File.ReadAllText(file.FullName, Utf8);
            if (String.IsNullOrWhiteSpace(text) || text.Length > BodyLimit)
                throw new InvalidDataException("回复文件为空或超过 100 万字符。");
            return text;
        }

        internal static string SaveEvent(string directory, WorkEvent entry, string knownAuthor = null)
        {
            bool coordination = entry.Status == Coordination.Resolved;
            if (DispatchQueue.IsViewReceipt(entry) || (coordination && entry.Project != entry.Source)) return null;
            var source = ReadSource(directory, entry);
            string author = source == null ? knownAuthor ?? (coordination ? Coordination.PartnerForActivity(entry.Link) ?? "Codex" : entry.Project) : source.Item1;
            return Save(directory, EventWork(entry), author, entry.EventId, source == null ? entry.Note : source.Item2);
        }

        internal static string FullEventText(string directory, WorkEvent entry)
        {
            var source = ReadSource(directory, entry);
            return source == null ? entry.Note : source.Item2;
        }
    }
}
