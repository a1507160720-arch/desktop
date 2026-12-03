using System;
using System.Collections.Generic;
using System.Linq;

namespace DailyWorkDesk
{
    public sealed class WorkEvent
    {
        internal static readonly string[] Outcomes = { "有产物", "已核对", "需处理" };
        public string WorkId { get; set; }
        public string EventId { get; set; }
        public string RecordedAt { get; set; }
        public string Project { get; set; }
        public string Title { get; set; }
        public string Status { get; set; }
        public string Note { get; set; }
        public string Source { get; set; }
        public List<string> Milestones { get; set; }
        public List<MilestoneDetail> MilestoneDetails { get; set; }
        public int? MilestoneTotal { get; set; }
        public int? ProgressPercent { get; set; }
        public string Next { get; set; }
        public string Blocker { get; set; }
        public string Link { get; set; }
        public string VersionLabel { get; set; }
        public string EvidenceLink { get; set; }
        internal string ReturnDocumentHash { get; set; }
        internal string Outcome
        {
            get
            {
                if (Note == null) return null;
                string heading = Note.Split('\n')[0].TrimEnd('\r');
                return Outcomes.SingleOrDefault(value => heading == "结果：" + value);
            }
        }
        internal List<RequestAttachment> RequestAttachments { get; set; }
        internal string AssistantSummaryDraft { get; set; }
        internal string MentionContext { get; set; }
        internal string SharedWorkContext { get; set; }
        internal bool GeminiDirect { get; set; }
        internal string GeminiReplyRoot { get; set; }
        internal string GeminiNativeReplyId { get; set; }
        internal string AssistantAction { get; set; }

        internal WorkEvent Copy()
        {
            var result = (WorkEvent)MemberwiseClone();
            if (Milestones != null) result.Milestones = new List<string>(Milestones);
            if (MilestoneDetails != null)
                result.MilestoneDetails = MilestoneDetails.Select(detail => new MilestoneDetail {
                    Title = detail.Title, CompletedOn = detail.CompletedOn, Notes = detail.Notes, Link = detail.Link
                }).ToList();
            if (RequestAttachments != null)
                result.RequestAttachments = RequestAttachments.Select(file => new RequestAttachment {
                    Name = file.Name, StorageKey = file.StorageKey, Bytes = file.Bytes
                }).ToList();
            return result;
        }

        internal WorkEvent WithProcess(string note, string source, string versionLabel, string evidenceLink, string status = null, string outcome = null)
        {
            var draft = (WorkEvent)MemberwiseClone();
            draft.Status = status ?? Status;
            draft.ProgressPercent = null;
            draft.Note = outcome == null ? note : "结果：" + outcome + (String.IsNullOrWhiteSpace(note) ? "" : "\n" + note);
            draft.Source = source;
            draft.VersionLabel = versionLabel;
            draft.EvidenceLink = evidenceLink;
            return draft;
        }
    }

    public sealed class MilestoneDetail
    {
        public string Title { get; set; }
        public string CompletedOn { get; set; }
        public string Notes { get; set; }
        public string Link { get; set; }

        internal static List<MilestoneDetail> FromWork(WorkEvent work)
        {
            if (work == null || work.Milestones == null) return new List<MilestoneDetail>();
            var details = (work.MilestoneDetails ?? new List<MilestoneDetail>())
                .ToDictionary(item => item.Title, StringComparer.Ordinal);
            return work.Milestones.Select(title =>
            {
                MilestoneDetail item;
                if (details.TryGetValue(title, out item))
                    return new MilestoneDetail { Title = title, CompletedOn = item.CompletedOn, Notes = item.Notes, Link = item.Link };
                return new MilestoneDetail { Title = title };
            }).ToList();
        }
    }

    public sealed class WorkSummary
    {
        public DateTime Date { get; set; }
        public Dictionary<string, int> Counts { get; set; }
        public List<WorkEvent> Work { get; set; }
        public List<WorkEvent> Changes { get; set; }
        internal Dictionary<string, List<WorkEvent>> History { get; set; }
    }

    public sealed class ImportResult
    {
        public int Added { get; set; }
        public int Skipped { get; set; }
    }
}
