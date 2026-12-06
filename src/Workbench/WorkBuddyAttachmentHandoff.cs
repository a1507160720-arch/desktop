using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    // A grant represents one exact selected PNG archived by a verified local Gemini request.
    // A filename displayed by Gemini (or mentioned in a prompt) never grants file access.
    internal sealed class WorkBuddyAttachmentHandoff
    {
        private const int MaxBytes = 4500 * 1024;
        private static readonly Regex AddressedImageTask = new Regex(
            @"^\s*@?WorkBuddy\s*[,，:：][^\r\n]*(截图|图片|附图)",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
        private readonly string name;
        private readonly byte[] payload;

        private WorkBuddyAttachmentHandoff(string name, byte[] payload)
        {
            this.name = name;
            this.payload = payload;
        }

        internal static bool Requested(string text)
        {
            return AddressedImageTask.IsMatch(text ?? "");
        }

        // Only the selected workbench question can grant its own local PNG to a new draft.
        internal static WorkBuddyAttachmentHandoff FromCurrentMessage(DispatchQueue queue, string workId, string questionId)
        {
            const string suffix = ":request";
            if (String.IsNullOrEmpty(workId) || String.IsNullOrEmpty(questionId) ||
                !questionId.EndsWith(suffix, StringComparison.Ordinal))
                throw new InvalidDataException("所选留言没有可核对的工作台附件。");
            string requestId = questionId.Substring(0, questionId.Length - suffix.Length);
            var source = queue.Read().SingleOrDefault(item => item.WorkId == workId && item.Id == requestId &&
                item.Destination != "Dot" && !WorkBuddyDelivery.IsAutomaticAssignment(item));
            if (source == null) throw new InvalidDataException("所选留言不属于当前工作的原始请求。");
            return FromRequest(queue, source);
        }

        internal static WorkBuddyAttachmentHandoff FromRequest(DispatchQueue queue, RequestItem item)
        {
            if (item == null || item.Attachments == null || item.Attachments.Count != 1)
                throw new InvalidDataException("委派需要原请求明确选中的一张 PNG 截图。");
            var attachment = item.Attachments[0];
            var payload = ReadSelectedPng(queue, item, attachment);
            return new WorkBuddyAttachmentHandoff(attachment.Name, payload);
        }

        internal IList<RequestFileDraft> Drafts()
        {
            return new[] { new RequestFileDraft { Name = name, ImageBytes = (byte[])payload.Clone() } };
        }

        internal bool Matches(DispatchQueue queue, RequestItem item)
        {
            if (item == null || item.Attachments == null || item.Attachments.Count != 1 ||
                item.Attachments[0].Name != name) return false;
            return payload.SequenceEqual(ReadSelectedPng(queue, item, item.Attachments[0]));
        }

        internal static byte[] ReadSelectedPng(DispatchQueue queue, RequestItem item, RequestAttachment file)
        {
            if (file == null || file.StorageKey == null || !RequestAttachment.KeyPattern.IsMatch(file.StorageKey) ||
                !String.Equals(Path.GetExtension(file.Name), ".png", StringComparison.OrdinalIgnoreCase) ||
                !String.Equals(Path.GetExtension(file.StorageKey), ".png", StringComparison.OrdinalIgnoreCase) ||
                file.Bytes <= Signature.Length || file.Bytes > MaxBytes)
                throw new InvalidDataException("本轮截图不是可随委派传输的单张 PNG（上限 4500 KiB）。");
            string folder = queue.AttachmentFolder(item);
            string path = Path.Combine(folder, Path.GetFileName(file.StorageKey));
            var directory = new DirectoryInfo(folder);
            if (!directory.Exists || !File.Exists(path) ||
                (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (directory.Parent.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("本轮截图的工作台归档缺失或不是普通文件。");
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length != file.Bytes) throw new InvalidDataException("本轮截图的归档大小不符。");
                var data = new byte[(int)file.Bytes];
                int offset = 0;
                while (offset < data.Length)
                {
                    int count = stream.Read(data, offset, data.Length - offset);
                    if (count == 0) throw new InvalidDataException("本轮截图归档不完整。");
                    offset += count;
                }
                if (!data.Take(Signature.Length).SequenceEqual(Signature))
                    throw new InvalidDataException("本轮截图不是有效的 PNG 文件。");
                return data;
            }
        }
    }

    internal sealed partial class SharedConversation
    {
        private WorkBuddyAttachmentHandoff ResolveWorkBuddyAttachment(
            string id, WorkBuddyDispatchReview row, ConversationMessage original, out bool waiting)
        {
            waiting = false;
            if (row.SourceProvider != "Gemini" || row.SourceAuthor != "用户" || row.ThreadRoot != row.SourceId ||
                !WorkBuddyAttachmentHandoff.Requested(WorkBuddySourceText(original))) return null;
            var requests = dispatch.Read().Where(r => r.WorkId == id && r.Destination == "Gemini" &&
                r.GeminiDirect && r.Target == row.SourceTarget).ToList();
            // Reuse the per-request, validated click evidence when the final receipt is not
            // committed yet. Never guess the source by matching the body or attachment name.
            var relay = new WebRelay(store, dispatch, coordination);
            var matches = requests.Where(r => {
                var native = r.GeminiQuestionReceipt ?? relay.ClaimedAttachmentTurnId(r);
                return native != null && ReviewNativeIds(r.Target, native).Contains(row.SourceId);
            }).ToList();
            if (matches.Count == 1)
                return WorkBuddyAttachmentHandoff.FromRequest(dispatch, matches[0]);
            DateTimeOffset observed;
            if (matches.Count == 0 && requests.Any(r => r.GeminiQuestionReceipt == null &&
                    r.Attachments != null && r.Attachments.Count > 0 &&
                    NormalizedReviewText(r.Body) == NormalizedReviewText(WorkBuddySourceText(original))) &&
                TryBeijingTime(row.RecordedAt, out observed) && WorkStore.Now - observed < TimeSpan.FromMinutes(2))
            {
                waiting = true;
                return null;
            }
            throw new InvalidDataException("找不到唯一的本轮截图归档与 Gemini 收件回执，未发送 WorkBuddy 委派。");
        }
    }
}
