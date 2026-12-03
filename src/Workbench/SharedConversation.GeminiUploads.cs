using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace DailyWorkDesk
{
    internal sealed partial class SharedConversation
    {
        internal object QueueCodexGeminiUpload(string id, string questionId, string key, string content, string[] paths)
        {
            Guid uploadId;
            if (!Guid.TryParse(key, out uploadId) || uploadId == Guid.Empty ||
                paths.Length == 0 || paths.Length > 10)
                throw new InvalidDataException("请提供本次发送的 GUID 和 1 至 10 个文件。");
            key = uploadId.ToString("N");
            string text = SidecarPublicText(FirstText(content, 12000, "发送说明"));
            if (text.Length == 0 || text != content.Trim())
                throw new InvalidDataException("发送说明中含有本机核验哈希，请在本机留档。");
            foreach (string path in paths)
            {
                ValidateSidecarFile(path);
                if (new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Network || new FileInfo(path).Length == 0)
                    throw new InvalidDataException("请选择有内容的本机文件。");
            }

            string[] hashes;
            using (var sha = SHA256.Create())
                hashes = paths.Select(path => {
                    using (var input = File.OpenRead(path))
                        return Convert.ToBase64String(sha.ComputeHash(input));
                }).ToArray();

            string parent = null;
            string root = null;
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                var target = Binding(id).Contacts.Single(c => c.Agent == "Codex").Target;
                if (!state.Enabled || !state.Sidecar || !GeminiFirstMatches(id, state.GeminiUrl) || String.IsNullOrEmpty(target))
                    throw new InvalidDataException("请先启用本工作的 Gemini 旁听并核对两个对话绑定。");
                var originals = TimelineRows(id).Where(m => m.Author == "用户").GroupBy(m => m.Id)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                ApplyThreadContinuations(id, originals);
                ConversationMessage question;
                if (!(originals.TryGetValue(questionId, out question) || originals.TryGetValue(questionId + ":request", out question)) ||
                    question.Thread != target)
                    throw new InvalidDataException("找不到本工作已绑定的 Codex 原问题。");
                parent = question.Id;
                root = ResolveThreadRoot(question, originals);
                var previous = state.SidecarReplies.SingleOrDefault(r => r.BatchId == key);
                if (previous != null)
                {
                    if (previous.CodexQuestionId != parent || previous.CodexThread != target || previous.Text != text || previous.UploadHashes == null ||
                        !previous.UploadHashes.SequenceEqual(hashes) || !previous.UploadNames.SequenceEqual(paths.Select(Path.GetFileName)))
                        throw new InvalidDataException("同一发送批次的原问题、说明或附件版本已变化。");
                    return;
                }
                var files = StageSidecarFiles(id, key, paths.Select(path => new GeminiSidecarLookup { Result = path }).ToList());
                using (var sha = SHA256.Create())
                    for (int i = 0; i < files.Count; i++)
                        using (var stream = File.OpenRead(files[i]))
                            if (Convert.ToBase64String(sha.ComputeHash(stream)) != hashes[i])
                                throw new InvalidDataException("归档期间附件版本发生变化，请重新登记。");
                state.SidecarReplies.Add(new GeminiSidecarReply {
                    BatchId = key, Text = text, Files = files, CodexQuestionId = parent, CodexThread = target,
                    QueuedAt = WorkStore.Now.ToString("o"),
                    UploadNames = paths.Select(Path.GetFileName).ToArray(), UploadHashes = hashes
                });
                Write(GeminiFirstFile(id), state);
            });
            var audit = dispatch.PublishDotExecution(id, "gemini-upload." + key, root,
                "核对 Gemini 附件送达。使用 --gemini-sidecar-upload-check " + id + " " + key +
                "；按返回状态等待或确认已交付。由工作台负责在已绑定原页补发经证实未点击的批次。");
            return new { BatchId = key, SourceId = parent, AuditId = audit.Id };
        }

        private bool CodexGeminiUploadBindingMatches(string id, GeminiSidecarReply reply)
        {
            return Binding(id).Contacts.Single(c => c.Agent == "Codex").Target == reply.CodexThread;
        }

        internal void MarkCodexGeminiUploadNotClicked(string id, string batch, string attempt)
        {
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                var reply = state.SidecarReplies.SingleOrDefault(r => r.BatchId == batch);
                if (reply == null || reply.CodexQuestionId == null || !reply.Claimed || reply.NativeId != null ||
                    String.IsNullOrEmpty(attempt) || reply.UploadAttempt != attempt || !GeminiFirstMatches(id, state.GeminiUrl))
                    throw new InvalidDataException("本轮发送尝试已变化。");
                reply.UploadNotClicked = true;
                Write(GeminiFirstFile(id), state);
            });
        }

        internal object CheckCodexGeminiUpload(string id, string batch)
        {
            string status = null;
            string nativeId = null;
            WithLock(id, () => {
                var state = GeminiFirstState(id);
                var reply = state.SidecarReplies.SingleOrDefault(r => r.BatchId == batch && r.CodexQuestionId != null);
                if (reply == null) throw new InvalidDataException("找不到相应的 Codex 附件发送记录。");
                if (!GeminiFirstMatches(id, state.GeminiUrl) || !CodexGeminiUploadBindingMatches(id, reply))
                    throw new InvalidDataException("原对话绑定发生变化。");
                nativeId = reply.NativeId;
                if (nativeId != null) { status = "已核实送达并关联原问题"; return; }
                DateTimeOffset deadline;
                if (!TryGeminiSidecarDeadline(reply, out deadline))
                {
                    status = "入队时间缺失，保留发送记录供核对";
                    return;
                }
                if (deadline <= WorkStore.Now)
                {
                    status = reply.Claimed && !reply.UploadNotClicked ? "已过期，仅核对原页回执" : WebRelay.DirectExpired;
                    return;
                }
                if (!reply.UploadNotClicked)
                {
                    status = reply.Claimed ? "等待核实原页回执，暂不补发" : "等待工作台投递";
                    return;
                }
                reply.Claimed = false;
                reply.UploadNotClicked = false;
                reply.UploadAttempt = null;
                reply.AnchorId = null;
                reply.ClaimedAt = null;
                reply.PreviewImageFlags = null;
                status = "已核实上次未点击发送，补发已排队";
                Write(GeminiFirstFile(id), state);
            });
            if (nativeId != null) dispatch.CompleteGeminiUploadAudit(id, batch);
            return new { Status = status, NativeId = nativeId };
        }
    }
}
