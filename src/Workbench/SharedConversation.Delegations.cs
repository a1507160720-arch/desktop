using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DailyWorkDesk
{
    internal sealed class GeminiDelegation
    {
        public string CodexQuestionId { get; set; }
        public string GeminiQuestionId { get; set; }
        public string GeminiThread { get; set; }
        public List<string> Files { get; set; }
    }

    internal sealed partial class SharedConversation
    {
        private string GeminiDelegationPath(string workId)
        {
            return Path.Combine(WorkFolder(workId), "gemini-delegations.json");
        }

        private IEnumerable<GeminiDelegation> ReviewDelegations(string workId)
        {
            return coordination.DocumentReviewUploads(workId).Select(upload => new GeminiDelegation {
                CodexQuestionId = upload.TicketId + ":request", GeminiQuestionId = upload.ArchivedQuestionId,
                GeminiThread = upload.GeminiUrl
            });
        }

        private static bool ResolveGeminiDelegation(GeminiDelegation link, Dictionary<string, ConversationMessage> messages,
            string codexThread, string geminiThread, out ConversationMessage parent, out ConversationMessage prompt)
        {
            parent = null;
            prompt = null;
            return link != null && link.GeminiThread == geminiThread && !String.IsNullOrWhiteSpace(link.CodexQuestionId) &&
                !String.IsNullOrWhiteSpace(link.GeminiQuestionId) && messages.TryGetValue(link.CodexQuestionId, out parent) &&
                parent.Author == "用户" && parent.Thread == codexThread && messages.TryGetValue(link.GeminiQuestionId, out prompt) &&
                prompt.Author == "用户" && (prompt.Native || prompt.ReceiptedQuestionId == link.GeminiQuestionId) && prompt.Thread == geminiThread && prompt.Source == geminiThread;
        }

        private void ApplyGeminiDelegations(string workId, Dictionary<string, ConversationMessage> messages)
        {
            var explicitLinks = Read<List<GeminiDelegation>>(GeminiDelegationPath(workId)) ?? new List<GeminiDelegation>();
            var links = explicitLinks.Concat(ReviewDelegations(workId)).ToList();
            if (links.Count == 0) return;
            var contacts = Binding(workId).Contacts;
            var codex = contacts.Single(c => c.Agent == "Codex");
            var gemini = contacts.Single(c => c.Agent == "Gemini");
            if (codex.Target == null || !CanCollect(workId, gemini)) return;

            var matches = new List<Tuple<ConversationMessage, string, string, List<string>>>();
            foreach (var link in links)
            {
                ConversationMessage parent, prompt;
                if (ResolveGeminiDelegation(link, messages, codex.Target, gemini.Target, out parent, out prompt))
                    matches.Add(Tuple.Create(prompt, ResolveThreadRoot(parent, messages), parent.Id, link.Files));
            }
            foreach (var group in matches.GroupBy(match => match.Item1))
            {
                var roots = group.Select(match => match.Item2).Distinct(StringComparer.Ordinal).Take(2).ToArray();
                if (roots.Length != 1 || roots[0] == group.Key.Id) continue;
                var parents = group.Select(match => match.Item3).Distinct(StringComparer.Ordinal).Take(2).ToArray();
                if (group.Key.ThreadRootId != null && ResolveThreadRoot(group.Key, messages) != roots[0]) continue;
                group.Key.ThreadRootId = roots[0];
                group.Key.DelegatedBy = "Codex";
                group.Key.Recipient = "Gemini";
                AddDisplayFiles(group.Key, group.Where(item => item.Item4 != null).SelectMany(item => item.Item4));
                if (parents.Length == 1) group.Key.DelegationParentId = parents[0];
            }
        }

        internal void LinkGeminiDelegation(string workId, string codexQuestionId, string nativeGeminiQuestionId, string[] receiptFiles = null)
        {
            if (String.IsNullOrWhiteSpace(codexQuestionId) || String.IsNullOrWhiteSpace(nativeGeminiQuestionId))
                throw new InvalidDataException("请提供原 Codex 提问或事项编号，以及已送达的 Gemini 原生提问编号。");
            string path = GeminiDelegationPath(workId);
            var contacts = Binding(workId).Contacts;
            var codex = contacts.Single(c => c.Agent == "Codex");
            var gemini = contacts.Single(c => c.Agent == "Gemini");
            if (codex.Target == null || !CanCollect(workId, gemini))
                throw new InvalidDataException("Codex 与 Gemini 均须绑定本工作的已确认归集范围。");

            WithLock(workId, () => {
                var messages = new Dictionary<string, ConversationMessage>(StringComparer.Ordinal);
                var questions = TimelineRows(workId).Where(row => row.Author == "用户").ToList();
                foreach (var question in questions) messages[question.Id] = question;
                MergeReceiptedNativeTurns(questions, messages);
                MergeThreadCopies(questions, messages, false);
                ApplyThreadContinuations(workId, messages);
                string parentId = messages.ContainsKey(codexQuestionId) ? codexQuestionId : codexQuestionId + ":request";
                string[] promptIds = new[] { nativeGeminiQuestionId }.Concat(ReviewNativeIds(gemini.Target, nativeGeminiQuestionId))
                    .Where(messages.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
                ConversationMessage parent, prompt;
                if (promptIds.Length != 1 || !ResolveGeminiDelegation(new GeminiDelegation { CodexQuestionId = parentId,
                    GeminiQuestionId = promptIds[0], GeminiThread = gemini.Target }, messages, codex.Target, gemini.Target, out parent, out prompt))
                    throw new InvalidDataException("找不到本工作对应的 Codex 提问或已归集的 Gemini 原生提问。");

                var links = Read<List<GeminiDelegation>>(path) ?? new List<GeminiDelegation>();
                string root = ResolveThreadRoot(parent, messages);
                if (prompt.ThreadRootId != null && ResolveThreadRoot(prompt, messages) != root)
                    throw new InvalidDataException("该 Gemini 追问已属于另一条工作台对话。");
                if (root == prompt.Id) throw new InvalidDataException("代发提问不可关联到它自己的回复串。");
                foreach (var link in links.Concat(ReviewDelegations(workId)))
                {
                    ConversationMessage oldParent, oldPrompt;
                    if (!ResolveGeminiDelegation(link, messages, codex.Target, gemini.Target, out oldParent, out oldPrompt) || oldPrompt != prompt)
                        continue;
                    if (ResolveThreadRoot(oldParent, messages) != root)
                        throw new InvalidDataException("该 Gemini 提问已经关联到另一条 Codex 对话。");
                }
                var record = links.FirstOrDefault(link => link != null && link.CodexQuestionId == parent.Id &&
                    link.GeminiQuestionId == promptIds[0] && link.GeminiThread == gemini.Target);
                if (receiptFiles == null || receiptFiles.Length == 0)
                {
                    if (record != null) return;
                }
                else
                {
                    var files = receiptFiles.Select(Path.GetFullPath).ToArray();
                    if (files.Length > 16 || receiptFiles.Any(file => !Path.IsPathRooted(file))) throw new InvalidDataException("请提供最多 16 个附件的本机绝对路径。");
                    foreach (var file in files)
                    {
                        ValidateSidecarFile(file);
                        if (new FileInfo(file).Length > 20 * 1024 * 1024) throw new InvalidDataException("附件回执文件超过 20 MB。");
                    }
                    var knownNames = prompt.AttachmentNames ?? new string[0];
                    var named = files.Where(file => knownNames.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)).ToList();
                    var inline = files.Except(named, StringComparer.OrdinalIgnoreCase).ToList();
                    if (named.Count != knownNames.Length || inline.Count != prompt.ImageCount ||
                        inline.Any(file => !MainWindow.IsAttachmentImage(Path.GetExtension(file).ToLowerInvariant())) ||
                        files.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
                        throw new InvalidDataException("本机文件与 Gemini 原页的附件名称或内嵌图片数量不一致。");
                    if (record != null && record.Files != null)
                    {
                        if (!record.Files.Select(Path.GetFileName).SequenceEqual(files.Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase))
                            throw new InvalidDataException("该轮已关联另一批本机附件，请核对原页。");
                        return;
                    }
                    if (record == null)
                    {
                        record = new GeminiDelegation { CodexQuestionId = parent.Id, GeminiQuestionId = promptIds[0], GeminiThread = gemini.Target };
                        links.Add(record);
                    }
                    record.Files = StageSidecarFiles(workId, Guid.NewGuid().ToString("N"),
                        files.Select(file => new GeminiSidecarLookup { Result = file }).ToList());
                }
                if (record == null)
                    links.Add(new GeminiDelegation { CodexQuestionId = parent.Id, GeminiQuestionId = promptIds[0], GeminiThread = gemini.Target });
                Write(path, links);
            });
        }
    }
}
