using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal sealed partial class DispatchQueue
    {
        internal const string DotExternalPrefix = "dot-document-";
        private const string DotExternalSource = "Dot 私聊交付";
        private const string DotTaskSource = "Dot 领取交付";

        private WorkStore DotDocumentStore(string workId)
        {
            return new WorkStore(Path.Combine(work.DirectoryPath, "dot-document-index", DotHash(workId)),
                new[] { "反馈" }, dotDocumentLedger: true);
        }

        internal static string DotDocumentsRevision(string dataDirectory)
        {
            var dir = Path.Combine(dataDirectory, "dot-document-index");
            if (!Directory.Exists(dir)) return "";
            return String.Join("|", Directory.GetDirectories(dir).OrderBy(d => d, StringComparer.Ordinal)
                .Select(d => File.GetLastWriteTimeUtc(Path.Combine(d, "events.jsonl")).Ticks));
        }

        internal WorkEvent RegisterDotDocument(string workId, string key, string time, string note, string file)
        {
            DateTimeOffset deliveredAt;
            if (!Regex.IsMatch(key ?? "", @"\A[A-Za-z0-9_.:-]{1,160}\z") ||
                !Regex.IsMatch(time ?? "", @"(?:Z|[+-][0-9]{2}:[0-9]{2})\z") ||
                !SharedConversation.TryBeijingTime(time, out deliveredAt) || deliveredAt > WorkStore.Now ||
                String.IsNullOrWhiteSpace(note) || note.Length > ReplyMarkdown.BodyLimit)
                throw new InvalidDataException("需要稳定交付编号、明确带时区的实际交付时间、正文及本机文件。");
            var id = DotExternalPrefix + DotHash(workId + "\n" + key);
            return WithDotTaskLock(id, () => {
                var entry = new WorkEvent { EventId = id, WorkId = workId, Project = DotDestination,
                    RecordedAt = deliveredAt.ToString("o"), Title = "Dot 交付文档", Status = "反馈",
                    Source = DotExternalSource, Note = ReplyMarkdown.CardText(note), Milestones = new List<string>() };
                var validate = FeedbackValidator(true);
                validate(entry);
                var source = CodexArtifacts.CaptureReceipt(file, "", work.DirectoryPath);
                if (source == null)
                    throw new InvalidDataException("只接受有效的本机交付文档。");
                var index = DotDocumentStore(workId);
                var prior = index.Events().SingleOrDefault(e => e.WorkId == workId && e.EventId == id);
                if (prior != null && (prior.Source != DotExternalSource || prior.Project != DotDestination ||
                    prior.RecordedAt != entry.RecordedAt || prior.ReturnDocumentHash != source.Sha256 || ReplyMarkdown.FullEventText(work.DirectoryPath, prior) != note ||
                    !String.Equals(Path.GetFileName(new Uri(prior.Link).LocalPath),
                        Path.GetFileName(new Uri(WorkLink.Normalize(file)).LocalPath), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("同一 Dot 交付编号已记录不同结果。");
                entry.Link = ArchiveDotFile(id, file);
                var artifact = DotArchive(entry, id);
                if (artifact == null ||
                    (prior != null && !String.Equals(prior.ReturnDocumentHash, artifact.Sha256, StringComparison.Ordinal)))
                    throw new InvalidDataException("Dot 归档文件未通过完整性验证。");
                if (prior != null) return prior;
                entry.ReturnDocumentHash = artifact.Sha256;
                index.ImportEvent(entry, e => {
                    validate(e);
                    ReplyMarkdown.ArchiveEvent(work.DirectoryPath, e, DotDestination, note);
                });
                return entry;
            });
        }

        private CodexArtifact DotArchive(WorkEvent entry, string id)
        {
            Uri link;
            if (!Uri.TryCreate(entry.Link, UriKind.Absolute, out link) || !link.IsFile || link.IsUnc) return null;
            return CodexArtifacts.CaptureDotArchive(link.LocalPath, work.DirectoryPath, id);
        }

        internal IEnumerable<ConversationMessage> DotDocumentReplies(string workId, IList<ConversationMessage> replies)
        {
            var workReplies = new HashSet<string>(replies.Select(r => r.Id), StringComparer.Ordinal);
            var eligible = new HashSet<string>((workReplies.Count == 0 ? Enumerable.Empty<RequestItem>() : Read()).Where(r => r.WorkId == workId && IsDotTask(r) && r.State == "完成" &&
                !IsReplySummaryTask(r) && !IsGeminiUploadAudit(r) &&
                SharedConversation.RecordedThreadRoot(r.SharedWorkContext) != null)
                .Select(r => r.Id), StringComparer.Ordinal);
            foreach (var entry in DotDocumentStore(workId).Events().Concat(workReplies.Count == 0 ? Enumerable.Empty<WorkEvent>() : ReadFeedback(workId)))
            {
                if (entry.WorkId != workId || entry.Project != DotDestination || entry.Status != "反馈") continue;
                bool external = entry.Next == null && entry.Source == DotExternalSource &&
                    Regex.IsMatch(entry.EventId, @"\Adot-document-[0-9a-f]{64}\z") && entry.ReturnDocumentHash != null;
                bool claimed = entry.Next != null && eligible.Contains(entry.Next) && entry.Source == DotTaskSource &&
                    entry.EventId == "result-" + entry.Next && workReplies.Contains(entry.EventId);
                if (!external && !claimed) continue;
                var artifact = DotArchive(entry, external ? entry.EventId : entry.Next);
                if (artifact == null || (external && artifact.Sha256 != entry.ReturnDocumentHash)) continue;
                var files = external ? new[] { artifact } : DotDeliveryLinks(work.DirectoryPath, entry)
                    .Select(link => CodexArtifacts.CaptureDotArchive(new Uri(link).LocalPath, work.DirectoryPath, entry.Next))
                    .Where(item => item != null).ToArray();
                if (files.Length == 0) files = new[] { artifact };
                yield return new ConversationMessage { Id = entry.EventId, Author = DotDestination,
                    RecordedAt = entry.RecordedAt, Text = entry.Note,
                    ArtifactRequirement = Path.GetFileNameWithoutExtension(artifact.Path),
                    CodexArtifacts = files, ObservedOnly = false,
                    Source = external ? DotExternalSource : DotTaskSource };
            }
        }
    }
}
