using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    public sealed class GeminiGeneratedArtifact
    {
        public string Kind { get; set; }
        public string Name { get; set; }
        public string Data { get; set; }
    }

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

        internal object RegisterVerifiedGeminiOriginalImages(string workId, string nativeReplyId, string[] files)
        {
            var contact = Binding(workId).Contacts.SingleOrDefault(c => c.Agent == "Gemini");
            if (contact == null || !contact.Dedicated || !CanCollect(workId, contact) ||
                !System.Text.RegularExpressions.Regex.IsMatch(nativeReplyId ?? "", @"\Ar_[0-9a-fA-F]{8,64}\z") ||
                files.Length < 1 || files.Length > 4)
                throw new InvalidDataException("请指定当前任务的专属 Gemini 原生回复与 1 至 4 张原图。");
            var archived = new List<string>();
            var responseId = NativeId("Gemini", contact.Target, "Gemini:" + nativeReplyId);
            WithLock(workId, () => {
                var source = Source(workId, "Gemini");
                var rows = source == null || source.Thread != contact.Target ? null : source.Messages;
                var reply = rows == null ? null : rows.SingleOrDefault(x => x.Id == responseId && x.VerifiedGeminiReply &&
                    x.Author == "Gemini" && x.Source == contact.Target && x.Thread == contact.Target);
                if (reply == null || !rows.Any(x => x.Id == reply.QuestionId && x.Author == "用户" &&
                    x.Source == contact.Target && x.Thread == contact.Target))
                    throw new InvalidDataException("未找到经过核验的原生问答，不归档。");
                long budget = 12L * 1024 * 1024;
                var artifacts = new List<GeminiGeneratedArtifact>();
                var hashes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var path in files)
                {
                    if (!Path.IsPathRooted(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                        throw new InvalidDataException("只接受明确指定的本机原图。");
                    var full = Path.GetFullPath(path);
                    ValidateSidecarFile(full);
                    var info = new FileInfo(full);
                    if (info.Length <= 0 || info.Length > budget)
                        throw new InvalidDataException("原图为空或超过归档上限。");
                    byte[] body;
                    using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (stream.Length <= 0 || stream.Length > budget)
                            throw new InvalidDataException("原图大小已变化。");
                        using (var copy = new MemoryStream()) { stream.CopyTo(copy); body = copy.ToArray(); }
                    }
                    var extension = Path.GetExtension(full).ToLowerInvariant();
                    if (extension == ".jpeg") extension = ".jpg";
                    if (!((extension == ".jpg" && StartsWith(body, new byte[] {255,216,255})) ||
                        (extension == ".png" && StartsWith(body, new byte[] {137,80,78,71,13,10,26,10}))))
                        throw new InvalidDataException("原图不是有效的 JPEG 或 PNG。");
                    string hash;
                    using (var stream = new MemoryStream(body)) hash = LocalAttachmentHash(stream);
                    if (!hashes.Add(hash)) throw new InvalidDataException("选择的原图内容重复。");
                    budget -= body.Length;
                    artifacts.Add(new GeminiGeneratedArtifact { Kind="image", Name="Gemini 原图 " + (artifacts.Count+1) + extension,
                        Data=Convert.ToBase64String(body) });
                }
                var scratch = new ConversationMessage { Id=reply.Id, VerifiedGeminiReply=true, QuestionId=reply.QuestionId };
                CaptureGeminiGenerated(workId, scratch, artifacts.ToArray());
                if (scratch.GeminiArtifactNeedsOriginal || scratch.LocalGeminiFiles == null ||
                    scratch.LocalGeminiFiles.Length != artifacts.Count)
                    throw new IOException("未保存全部原图，不修改已归档的回复。");
                reply.LocalGeminiFiles = scratch.LocalGeminiFiles;
                reply.GeminiOriginalImageCount = artifacts.Count;
                reply.GeminiArtifactNeedsOriginal = false;
                reply.GeminiPendingFiles = null;
                Write(Path.Combine(WorkFolder(workId), "Gemini.json"), source);
                archived.AddRange(reply.LocalGeminiFiles);
            });
            return new { WorkId=workId, ReplyId=responseId, Count=archived.Count, Files=archived };
        }

        private bool CaptureGeminiGenerated(string workId, ConversationMessage message, GeminiGeneratedArtifact[] assets)
        {
            if (!message.VerifiedGeminiReply || String.IsNullOrEmpty(message.QuestionId)) return false;
            bool fallback = false, changed = false;
            var local = (message.LocalGeminiFiles ?? new string[0]).ToList();
            var pending = new List<string>();
            long budget = 12 * 1024 * 1024;
            foreach (var asset in assets.Take(8))
            {
                if (asset == null || (asset.Kind != "image" && asset.Kind != "document")) continue;
                string name = asset.Name;
                var label = PendingGeminiName(asset);
                pending.Add(label);
                try
                {
                    if (String.IsNullOrEmpty(name) || name.Length > 100 ||
                        name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                        asset.Data == null || asset.Data.Length > Math.Ceiling(budget / 3.0) * 4)
                    { fallback = true; continue; }
                    var data = Convert.FromBase64String(asset.Data);
                    if (data.Length == 0 || data.Length > budget) { fallback = true; continue; }
                    var ext = Path.GetExtension(name).ToLowerInvariant();
                    bool valid = asset.Kind == "image" ?
                        (ext == ".png" && StartsWith(data, new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                        ext == ".jpg" && StartsWith(data, new byte[] { 255, 216, 255 }) ||
                        ext == ".gif" && (StartsWith(data, Encoding.ASCII.GetBytes("GIF87a")) || StartsWith(data, Encoding.ASCII.GetBytes("GIF89a"))) ||
                        ext == ".webp" && data.Length >= 12 && Encoding.ASCII.GetString(data, 0, 4) == "RIFF" && Encoding.ASCII.GetString(data, 8, 4) == "WEBP") :
                        (ext == ".pdf" && StartsWith(data, Encoding.ASCII.GetBytes("%PDF-")) ||
                        new[] { ".docx", ".xlsx", ".pptx" }.Contains(ext) && StartsWith(data, new byte[] { 80, 75, 3, 4 }) ||
                        new[] { ".txt", ".md", ".csv" }.Contains(ext) && !data.Contains((byte)0));
                    if (!valid) { fallback = true; continue; }
                    string imageSlot = asset.Kind == "image" ? GeneratedImageSlot(name) : null;
                    bool preview = imageSlot != null && name.Contains("（图片预览）");
                    if (preview && local.Any(archived => !archived.Contains("（网页预览）") &&
                        GeneratedImageSlot(Path.GetFileName(archived)) == imageSlot && File.Exists(archived)))
                    { pending.Remove(label); continue; }
                    budget -= data.Length;
                    string hash;
                    using (var input = new MemoryStream(data)) hash = LocalAttachmentHash(input);
                    string path = GeminiLocalPath(workId, new GeminiLocalFile {
                        MessageId = message.Id, Name = name, Hash = hash
                    });
                    if (!File.Exists(path))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try { File.WriteAllBytes(tmp, data); File.Move(tmp, path); }
                        finally { if (File.Exists(tmp)) File.Delete(tmp); }
                    }
                    ValidateSidecarFile(path);
                    using (var copy = File.OpenRead(path))
                        if (copy.Length != data.Length || LocalAttachmentHash(copy) != hash)
                        { fallback = true; continue; }
                    if (imageSlot != null)
                        changed |= local.RemoveAll(old => GeneratedImageSlot(Path.GetFileName(old)) == imageSlot &&
                            (old.Contains("（网页预览）") || (!preview && old.Contains("（图片预览）")))) != 0;
                    if (!local.Contains(path, StringComparer.OrdinalIgnoreCase))
                    { local.Add(path); changed = true; }
                    pending.Remove(label);
                }
                catch (IOException) { fallback = true; }
                catch (ArgumentException) { fallback = true; }
                catch (FormatException) { fallback = true; }
                catch (UnauthorizedAccessException) { fallback = true; }
            }
            if (changed) message.LocalGeminiFiles = local.ToArray();
            // Count individual slots rather than files: two revisions of a
            // document cannot stand in for an unavailable image on this reply.
            var remaining = fallback ? pending.Where(label => !local.Any(path => File.Exists(path) &&
                MatchesGeminiAsset(Path.GetFileName(path),label))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : new string[0];
            if (!(message.GeminiPendingFiles ?? new string[0]).SequenceEqual(remaining) ||
                message.GeminiArtifactNeedsOriginal != (remaining.Length > 0))
            {
                message.GeminiPendingFiles = remaining.Length == 0 ? null : remaining;
                message.GeminiArtifactNeedsOriginal = remaining.Length > 0;
                changed = true;
            }
            return changed;
        }

        private static string PendingGeminiName(GeminiGeneratedArtifact asset)
        {
            var name = asset.Name;
            if (String.IsNullOrWhiteSpace(name) || name.Length > 100 ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name == "." || name == "..")
                return asset.Kind == "image" ? "Gemini 生成图片" : "Gemini 生成文件";
            var slot = asset.Kind == "image" ? GeneratedImageSlot(name) : null;
            return slot != null ? "Gemini 生成图片 " + slot : name;
        }

        private static bool MatchesGeminiAsset(string file, string label)
        {
            string slot = GeneratedImageSlot(file);
            return String.Equals(file, label, StringComparison.OrdinalIgnoreCase) ||
                (slot != null && label == "Gemini 生成图片 " + slot) ||
                (slot == null && String.Equals(Path.GetFileNameWithoutExtension(file), label, StringComparison.OrdinalIgnoreCase));
        }

        private static string GeneratedImageSlot(string name)
        {
            var match = Regex.Match(name ?? "", @"\AGemini 生成图片 ([1-8])(?:（(?:网页|图片)预览）)?\.(?:png|jpg|gif|webp)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return match.Success ? match.Groups[1].Value : null;
        }

        private static bool StartsWith(byte[] data, byte[] signature)
        {
            return data.Length >= signature.Length && data.Take(signature.Length).SequenceEqual(signature);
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
