using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace DailyWorkDesk
{
    internal sealed partial class SharedConversation
    {
        internal sealed class GeminiLocalFile
        {
            public string MessageId { get; set; }
            public string Thread { get; set; }
            public string Name { get; set; }
            public string Hash { get; set; }
            public long Bytes { get; set; }
            public string ConfirmedAt { get; set; }
        }

        private string GeminiLocalIndex(string workId)
        {
            return Path.Combine(WorkFolder(workId), "gemini-local-attachments.json");
        }

        private static string LocalAttachmentHash(Stream stream)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private string GeminiLocalPath(string workId, GeminiLocalFile file)
        {
            if (file == null || String.IsNullOrWhiteSpace(file.MessageId) || String.IsNullOrWhiteSpace(file.Name) ||
                file.Name != Path.GetFileName(file.Name) || file.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                file.Hash == null || !System.Text.RegularExpressions.Regex.IsMatch(file.Hash, @"\A[0-9a-f]{64}\z"))
                throw new InvalidDataException("附件归档记录无效。");
            string key;
            using (var bytes = new MemoryStream(Encoding.UTF8.GetBytes(workId + "\n" + file.MessageId + "\n" + file.Hash)))
                key = LocalAttachmentHash(bytes);
            return Path.Combine(store.DirectoryPath, "gemini-files", key, file.Name);
        }

        internal object RegisterGeminiLocalFiles(string workId, string messageId, string[] files)
        {
            var binding = Binding(workId).Contacts.Single(c => c.Agent == "Gemini");
            if (!binding.Dedicated || !CanCollect(workId, binding) || files.Length < 1 || files.Length > 16)
                throw new InvalidDataException("请指定专属绑定的 Gemini 原消息与 1 至 16 份已确认的本机原件。");
            var entries = new List<GeminiLocalFile>();
            WithLock(workId, () => {
                var message = TimelineRows(workId).SingleOrDefault(x => x.Id == messageId && x.Native &&
                    x.Author == "用户" && x.Source == binding.Target && x.Thread == binding.Target);
                if (message == null) throw new InvalidDataException("找不到此专属对话的 Gemini 原生用户消息。");
                var names = message.AttachmentNames ?? new string[0];
                var supplied = new HashSet<string>(StringComparer.Ordinal);
                var index = Read<List<GeminiLocalFile>>(GeminiLocalIndex(workId)) ?? new List<GeminiLocalFile>();
                foreach (var file in files)
                {
                    var normalized = new Uri(WorkLink.Normalize(file)).LocalPath;
                    ValidateSidecarFile(normalized);
                    var name = Path.GetFileName(normalized);
                    if (!names.Contains(name, StringComparer.Ordinal) || !supplied.Add(name))
                        throw new InvalidDataException("附件名与指定 Gemini 原消息不一致或重复。");
                    using (var stream = new FileStream(normalized, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (stream.Length < 1 || stream.Length > 20L * 1024 * 1024)
                            throw new InvalidDataException("文件为空或超过 20 MiB 本机归档上限。");
                        var entry = new GeminiLocalFile { MessageId = messageId, Thread = binding.Target, Name = name,
                            Bytes = stream.Length, Hash = LocalAttachmentHash(stream), ConfirmedAt = WorkStore.Now.ToString("o") };
                        var prior = index.SingleOrDefault(x => x.MessageId == messageId && x.Thread == binding.Target && x.Name == name);
                        if (prior != null && (prior.Hash != entry.Hash || prior.Bytes != entry.Bytes))
                            throw new InvalidDataException("该附件已归档为其他版本，不覆盖。");
                        var dest = GeminiLocalPath(workId, entry);
                        if (!File.Exists(dest))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(dest));
                            var tmp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
                            try {
                                stream.Position = 0;
                                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                    stream.CopyTo(output);
                                using (var copy = File.OpenRead(tmp))
                                    if (copy.Length != entry.Bytes || LocalAttachmentHash(copy) != entry.Hash)
                                        throw new InvalidDataException("本机副本未通过校验。");
                                File.Move(tmp, dest);
                            } finally { if (File.Exists(tmp)) File.Delete(tmp); }
                        }
                        ValidateSidecarFile(dest);
                        using (var copy = File.OpenRead(dest))
                            if (copy.Length != entry.Bytes || LocalAttachmentHash(copy) != entry.Hash)
                                throw new InvalidDataException("已有归档未通过校验，不覆盖。");
                        if (prior == null) index.Add(entry);
                        entries.Add(prior ?? entry);
                    }
                }
                Write(GeminiLocalIndex(workId), index);
            });
            return new { WorkId = workId, MessageId = messageId, Source = "用户确认的本机原件", Files = entries };
        }

        private void ApplyGeminiLocalFiles(string workId, Dictionary<string, ConversationMessage> rows)
        {
            List<GeminiLocalFile> index;
            try { index = Read<List<GeminiLocalFile>>(GeminiLocalIndex(workId)); }
            catch (InvalidOperationException) { return; }
            catch (IOException) { return; }
            if (index == null || index.Count == 0) return;
            var binding = Binding(workId).Contacts.Single(c => c.Agent == "Gemini");
            if (!binding.Dedicated || !CanCollect(workId, binding)) return;
            foreach (var file in index)
            {
                ConversationMessage message;
                if (file == null || file.MessageId == null || file.Thread != binding.Target ||
                    !rows.TryGetValue(file.MessageId, out message) || message.Author != "用户" ||
                    !(message.AttachmentNames ?? new string[0]).Contains(file.Name, StringComparer.Ordinal)) continue;
                try
                {
                    var path = GeminiLocalPath(workId, file);
                    if (!File.Exists(path)) continue;
                    ValidateSidecarFile(path);
                    if (new FileInfo(path).Length != file.Bytes) continue;
                    message.LocalGeminiFiles = (message.LocalGeminiFiles ?? new string[0]).Concat(new[] { path })
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                }
                catch (IOException) { }
                catch (ArgumentException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
