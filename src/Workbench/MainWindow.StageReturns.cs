using System;
using System.Collections.Generic;
using System.Linq;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private Dictionary<string, List<string>> StageFeedbackFiles(string workId, IList<WorkEvent> history)
        {
            var files = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (String.IsNullOrWhiteSpace(workId)) return files;

            foreach (var feedback in _dispatch.ReadFeedback(workId).Where(e => !DispatchQueue.IsViewReceipt(e)))
                AddStageReturn(files, history, workId, feedback, RelayResultImage(feedback));
            foreach (var ticket in _services.Coordination.ReadFileTickets()
                .Where(t => t.OriginWorkId == workId || t.OwnerWorkId == workId))
            {
                foreach (var result in ticket.Events.Where(e => e.Status == Coordination.Resolved))
                    AddStageReturn(files, history, workId, result, null);
            }
            return files;
        }

        private static void AddStageReturn(Dictionary<string, List<string>> files, IList<WorkEvent> history,
            string workId, WorkEvent receipt, string visual)
        {
            // WorkStore already normalizes receipt links. The relay visual is an archived local path.
            var links = new[] { receipt.Link, receipt.EvidenceLink, visual == null ? null : WorkLink.Normalize(visual) }
                .Where(link => link != null && Coordination.PartnerForActivity(link) == null &&
                    (receipt.ReturnDocumentHash == null || !String.Equals(link, receipt.Link, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (links.Count == 0) return;
            DateTimeOffset recorded;
            var stage = SharedConversation.TryBeijingTime(receipt.RecordedAt, out recorded)
                ? SharedConversation.StageAt(history, workId, recorded) : null;
            string key = stage == null ? String.Empty : stage.EventId;
            List<string> group;
            if (!files.TryGetValue(key, out group)) files.Add(key, group = new List<string>());
            foreach (var link in links)
            {
                var comparer = new Uri(link).IsFile ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                if (!group.Contains(link, comparer)) group.Add(link);
            }
        }
    }
}
