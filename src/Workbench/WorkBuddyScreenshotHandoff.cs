using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DailyWorkDesk
{
    internal sealed class WorkBuddyScreenshotHandoffResult
    {
        public string Ticket { get; set; }
        public string WorkId { get; set; }
        public string BatchId { get; set; }
        public string Stage { get; set; }
        public string Error { get; set; }
        public object Registration { get; set; }
    }

    // Owns only opt-in publication and upload registration. Browser delivery and reply verification
    // remain with the existing Gemini queue. The journal stores fingerprints, never user content.
    internal sealed class WorkBuddyScreenshotHandoff
    {
        private const string ReceiptOnly = "请仅确认已收到这张工作台截图。截图由工作台投递到本工作绑定的 Gemini 原对话，你无需执行转发、上传或打开其他对话。";
        private readonly string directory;
        private readonly DispatchQueue queue;
        private readonly SharedConversation conversation;

        internal WorkBuddyScreenshotHandoff(string directory, DispatchQueue queue, SharedConversation conversation)
        {
            this.directory = directory;
            this.queue = queue;
            this.conversation = conversation;
        }

        internal object Publish(string workId, string target, string body, string imagePath, string key, string note,
            out bool incomplete)
        {
            incomplete = false;
            // Same lock for both callers so the opted-in and legacy publishers cannot race for the same work.
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.ScreenshotHandoff." +
                DispatchQueue.DotHash(directory.ToUpperInvariant() + "|" + workId)))
            {
                bool entered;
                try { entered = gate.WaitOne(0); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered)
                {
                    incomplete = true;
                    return new { WorkId = workId, DedupeKey = key, Skipped = "publish_busy",
                        Reason = "同一工作正在登记截图；本次未创建或发送。" };
                }
                try
                {
                    // Pin the source bytes until the original ticket has stored its copy.
                    using (var pinnedSource = note == null ? null : File.OpenRead(imagePath))
                        return PublishLocked(workId, target, body, imagePath, key, note, pinnedSource, out incomplete);
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        private object PublishLocked(string workId, string target, string body, string imagePath, string key, string note,
            Stream pinnedSource, out bool incomplete)
        {
            incomplete = false;
            string title = "定时截图核对" + (String.IsNullOrEmpty(key) ? "" : " · " + key);
            var previous = String.IsNullOrEmpty(key) ? null : queue.Read().FirstOrDefault(item =>
                item.Destination == "WorkBuddy" && item.WorkId == workId && (note == null
                    ? ((item.State != "已取消" || item.Delivered) && (item.Title ?? "").Contains(key))
                    : String.Equals(item.Title, title, StringComparison.Ordinal)));

            if (note == null && previous != null)
                return new { WorkId = workId, Target = target, DedupeKey = key, Skipped = "duplicate",
                    Reason = "该工作已有同键请求；未创建或投递。" };

            string binding = null, imageHash = null;
            if (note != null)
            {
                binding = conversation.GeminiFirstBoundUrlForSettings(workId);
                if (String.IsNullOrEmpty(binding)) throw new InvalidDataException("该工作没有专属 Gemini 绑定，未创建截图交接。");
                SidecarTransmissionReview.ValidateWorkBuddyDelegationText(note);
                imageHash = PngHash(pinnedSource);
                string journal = Path.Combine(directory, "screenshot-handoffs");
                string manifest = Path.Combine(journal, DispatchQueue.DotHash(workId + "|" + key) + ".txt");
                string fingerprint = DispatchQueue.DotHash(target + "\n" + binding + "\n" + imageHash + "\n" + note);
                if (File.Exists(manifest))
                {
                    if (File.ReadAllText(manifest, Encoding.UTF8) != fingerprint)
                        throw new InvalidDataException("同一去重键的绑定、截图或说明已变化；保留原记录，未投递。");
                }
                else
                {
                    if (previous != null)
                        throw new InvalidDataException("同键票不属于新截图接口；不会补发历史票。");
                    Directory.CreateDirectory(journal);
                    var temp = manifest + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try {
                        File.WriteAllText(temp, fingerprint, new UTF8Encoding(false));
                        File.Move(temp, manifest);
                    }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
                if (previous != null)
                {
                    if (previous.Body != ReceiptOnly || previous.Target != target || previous.State == "已取消")
                        throw new InvalidDataException("原票的路线或状态已变化；未重新登记。");
                    var resumed = Register(previous, note, binding, imageHash);
                    incomplete = resumed.Error != null;
                    return new { Ticket = previous.Id, WorkId = workId, Target = target, DedupeKey = key,
                        Skipped = "existing_ticket", GeminiHandoff = resumed };
                }
            }

            var files = new List<RequestFileDraft> { new RequestFileDraft {
                Name = "工作台截图-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".png",
                SourcePath = imagePath } };
            var created = queue.Publish("WorkBuddy", target, title, note == null ? body : ReceiptOnly, workId, files);
            var names = files.Select(file => file.Name).ToArray();
            if (note == null)
                return new { Ticket = created.Id, WorkId = workId, Target = target, DedupeKey = key,
                    Skipped = (string)null, Attachments = names };
            var handoff = Register(created, note, binding, imageHash);
            incomplete = handoff.Error != null;
            return new { Ticket = created.Id, WorkId = workId, Target = target, DedupeKey = key,
                Skipped = (string)null, Attachments = names, GeminiHandoff = handoff };
        }

        private WorkBuddyScreenshotHandoffResult Register(RequestItem ticket, string note, string binding, string expectedHash)
        {
            var result = new WorkBuddyScreenshotHandoffResult {
                Ticket = ticket.Id, WorkId = ticket.WorkId, BatchId = BatchKey(ticket.Id), Stage = "resolve_attachment"
            };
            try
            {
                var file = ticket.Attachments == null ? null : ticket.Attachments.SingleOrDefault();
                if (file == null || !RequestAttachment.KeyPattern.IsMatch(file.StorageKey) ||
                    !String.Equals(Path.GetExtension(file.StorageKey), ".png", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("原票必须有一份已留存的 PNG 截图。");
                string folder = queue.AttachmentFolder(ticket);
                var path = Path.Combine(folder, Path.GetFileName(file.StorageKey));
                var info = new FileInfo(path);
                if (!info.Exists || info.Length != file.Bytes ||
                    (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    (new DirectoryInfo(folder).Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("原票的截图不存在、已变化或不是普通本机文件。");
                // Hold a read-only sharing handle across the existing registrar's copies and hashes.
                using (var source = File.OpenRead(path))
                {
                    if (PngHash(source) != expectedHash)
                        throw new InvalidDataException("原票截图与本轮授权的截图版本不一致。");
                    result.Stage = "register_upload";
                    result.Registration = conversation.QueueWorkBuddyGeminiUpload(ticket.WorkId, result.BatchId,
                        note, new[] { path }, ticket.Id, binding);
                }
                result.Stage = "registered";
            }
            catch (InvalidDataException ex) { result.Error = ex.Message; }
            catch (IOException) { result.Error = "本机截图或登记记录无法读取或写入。"; }
            catch (UnauthorizedAccessException) { result.Error = "本机截图或登记记录权限不足。"; }
            return result;
        }

        private static string PngHash(Stream stream)
        {
            foreach (byte expected in new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                if (stream.ReadByte() != expected)
                    throw new InvalidDataException("截图文件不是 PNG。");
            stream.Position = 0;
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(stream));
        }

        private static string BatchKey(string ticket)
        {
            using (var sha = SHA256.Create())
                return new Guid(sha.ComputeHash(Encoding.UTF8.GetBytes("workbuddy-screenshot:" + ticket)).Take(16).ToArray()).ToString("N");
        }
    }
}

