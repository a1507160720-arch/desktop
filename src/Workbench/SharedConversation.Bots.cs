using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DailyWorkDesk
{
    internal sealed partial class SharedConversation
    {
        internal BotTargets BotRoutes { get { return new BotTargets(store,coordination); } }

        internal WorkContact ContactForTarget(string id, string provider, string target)
        {
            var primary = Binding(id).Contacts.SingleOrDefault(c => c.Agent == provider);
            if (primary != null && target == primary.Target) return primary;
            if (!BotTargets.Supports(provider) || target == null || BotRoutes.Find(id,provider,target) == null) return null;
            return new WorkContact { Agent = provider, Target = target, Dedicated = true, Status = "独立绑定" };
        }

        internal bool BoundTo(string workId, string provider, string target)
        {
            var contact = target == null ? null : ContactForTarget(workId,provider,target);
            return contact != null && contact.Dedicated && contact.Target == target;
        }

        internal bool CurrentRequestTarget(RequestItem request, bool dedicated = false)
        {
            if (request == null || !BotTargets.Supports(request.Destination) || request.Target == null) return false;
            var primary = Binding(request.WorkId).Contacts.Single(c => c.Agent == request.Destination);
            string main = CanCollect(request.WorkId,primary) && (!dedicated || primary.Dedicated) ? primary.Target : null;
            return BotRoutes.Matches(request,main);
        }

        // Resolve the primary file exactly as older releases did. Extra sources use the physical
        // conversation identity, independent of rename, position, or which bot currently owns it.
        private string BotSourceFile(string id,string provider,string target)
        {
            return Path.Combine(WorkFolder(id),provider+".bot-"+WorkBotRoster.Fingerprint(id,provider,target)+".json");
        }

        private string ConversationFile(string id,string provider,string target)
        {
            var primary = Binding(id).Contacts.SingleOrDefault(c => c.Agent == provider);
            if (primary != null && primary.Target == target && CanCollect(id,primary))
                return Path.Combine(WorkFolder(id),provider+".json");
            if (BotRoutes.Find(id,provider,target) != null) return BotSourceFile(id,provider,target);
            throw new InvalidDataException("成员已离开或绑定已变化，已停止归集该对话。");
        }

        internal ConversationSource SourceForTarget(string id,string provider,string target)
        {
            if (target == null) return null;
            var contact = ContactForTarget(id,provider,target);
            if (contact == null || !CanCollect(id,contact)) return null;
            var source = Read<ConversationSource>(ConversationFile(id,provider,target));
            return source != null && source.Thread == target ? source : null;
        }

        // The shared timeline gets only native turns matched to an actual group ticket. Unrelated
        // private history in the second conversation stays out of main-thread automation.
        private void AppendBotTurns(string id, List<ConversationMessage> rows, IEnumerable<RequestItem> tickets)
        {
            var seen = new HashSet<string>(rows.Select(m => m.Id),StringComparer.Ordinal);
            foreach (var batch in tickets.Where(r => r.Target != null &&
                (r.WorkBuddyNativeQuestionId != null || r.GeminiQuestionReceipt != null)).GroupBy(r => new { r.Destination,r.Target }))
            {
                string provider = batch.Key.Destination, target = batch.Key.Target;
                if (provider != "Gemini" && provider != "WorkBuddy") continue;
                string path = BotSourceFile(id,provider,target);
                if (!File.Exists(path)) continue;
                var source = Read<ConversationSource>(path);
                if (source == null || source.Thread != target || source.Messages == null ||
                    (provider == "WorkBuddy" && !source.WorkBuddyDirectoryAligned)) continue;
                var ids = new HashSet<string>(batch.Where(r => BotRoutes.HasPointer(r.Id))
                    .Select(r => NativeId(provider,target,r.WorkBuddyNativeQuestionId ?? r.GeminiQuestionReceipt)), StringComparer.Ordinal);
                foreach (var row in source.Messages.Where(m => m.Source == target && m.Thread == target &&
                    (m.Author == "用户" ? ids.Contains(m.Id) : m.Author == provider && ids.Contains(m.QuestionId))))
                {
                    if (!seen.Add(row.Id)) continue;
                    row.Native = true;
                    if (row.Author == "用户")
                    {
                        row.Recipient = provider;
                        row.Delivered = true;
                        row.WorkBuddyGenerating = provider == "WorkBuddy" && source.State == WorkBuddyHistory.Generating &&
                            row.Id == source.WorkBuddyGeneratingQuestionId;
                    }
                    rows.Add(row);
                }
            }
        }
    }
}
