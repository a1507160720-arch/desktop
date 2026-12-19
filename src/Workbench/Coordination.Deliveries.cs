using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    // Only an explicit CLI file list may create a delivery. Never parse paths from a reply.
    internal sealed partial class Coordination
    {
        private const int AssistantFileLimit = 20;
        private const string AssistantIndexName = ".delivery.json";

        private sealed class DeliveredCopy
        {
            public string Name { get; set; }
            public long Bytes { get; set; }
            public string Sha256 { get; set; }
        }

        private static bool RegularLocalPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || path.Any(Char.IsControl) ||
                !Regex.IsMatch(path, @"\A[A-Za-z]:[\\/][^:]+\z")) return false;
            string root = Path.GetPathRoot(path);
            if (new DriveInfo(root).DriveType != DriveType.Fixed) return false;
            for (string cur = path; cur != root; cur = Path.GetDirectoryName(cur))
                if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }

        private static bool SafeDeliveryName(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name != name.Trim() || name.Length > 255 ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name != Path.GetFileName(name) ||
                String.Equals(name, AssistantIndexName, StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\s*\.", RegexOptions.IgnoreCase))
                return false;
            if (String.Equals(Path.GetExtension(name), ".zip", StringComparison.OrdinalIgnoreCase)) return true;
            return WorkLink.SupportsLocalExtension(name);
        }

        private CoordinationTicket DeliveryTarget(string ticketId, string thread)
        {
            var t = Get(ticketId);
            if (!t.IsAssistant || t.DesignUrl != null || t.Request.AssistantAction != null ||
                String.IsNullOrEmpty(t.Request.WorkId) || t.OwnerWorkId != t.Request.WorkId ||
                !SharedConversation.IsShared(t.Request.SharedWorkContext) ||
                !String.Equals(t.ThreadId, thread, StringComparison.OrdinalIgnoreCase) || !MatchesCurrentCodexRoute(t))
                throw new InvalidDataException("请在该工作绑定的 Codex 原对话回填普通共享事项。");
            return t;
        }

        private static string DeliveryRoot(string data, CoordinationTicket t)
        {
            if (!Regex.IsMatch(t.Id ?? "", @"\Awork-[0-9a-f]{32}\z")) throw new InvalidDataException("交付编号无效。");
            return Path.GetFullPath(Path.Combine(data, "assistant-deliveries", t.Id));
        }

        private static string DeliveryKey(CoordinationTicket t, string json)
        {
            return DispatchQueue.DotHash(t.OwnerWorkId + "\n" + t.ThreadId + "\n" + t.Id + "\n" + json).Substring(0, 32);
        }

        private static string PrimaryCopy(DeliveredCopy[] files)
        {
            var first = files.FirstOrDefault(f => WorkLink.SupportsLocalExtension(f.Name));
            // A ZIP is never opened as a document. ZIP-only submissions link to their local index.
            return first == null ? AssistantIndexName : first.Name;
        }

        private static DeliveredCopy[] IndexFor(string data, CoordinationTicket t, out string directory)
        {
            directory = null;
            Uri uri;
            if (t.Latest.Status != Resolved || !t.IsAssistant || t.DesignUrl != null ||
                !Uri.TryCreate(t.Latest.Link, UriKind.Absolute, out uri) || !uri.IsFile || uri.IsUnc || uri.Host.Length != 0)
                return null;
            string folder = Path.GetDirectoryName(uri.LocalPath);
            if (String.IsNullOrEmpty(folder) || !String.Equals(Path.GetDirectoryName(folder), DeliveryRoot(data, t),
                    StringComparison.OrdinalIgnoreCase) || !Regex.IsMatch(Path.GetFileName(folder), @"\A[a-f0-9]{32}\z")) return null;
            string index = Path.Combine(folder, AssistantIndexName);
            if (!RegularLocalPath(index) || new FileInfo(index).Length > 65536) throw new InvalidDataException("交付目录异常。");
            string json = File.ReadAllText(index, Encoding.UTF8);
            if (Path.GetFileName(folder) != DeliveryKey(t, json)) throw new InvalidDataException("交付清单与原回执不符。");
            var files = new JavaScriptSerializer().Deserialize<DeliveredCopy[]>(json);
            if (files == null || files.Length == 0 || files.Length > AssistantFileLimit ||
                files.Any(f => f == null || !SafeDeliveryName(f.Name) || f.Bytes <= 0 || !Regex.IsMatch(f.Sha256 ?? "", @"\A[a-f0-9]{64}\z")) ||
                files.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length ||
                Path.GetFileName(uri.LocalPath) != PrimaryCopy(files)) throw new InvalidDataException("交付清单不完整。");
            directory = folder;
            return files;
        }

        internal RequestFileDraft FlowImage(string workId,string ticketId)
        {
            var ticket=Get(ticketId);
            string folder;
            if(ticket.OwnerWorkId!=workId || ticket.OriginWorkId!=workId)
                throw new InvalidDataException("单图交付不属于当前工作。");
            var index=IndexFor(work.DirectoryPath,ticket,out folder);
            var images=(index ?? new DeliveredCopy[0]).Where(f=>Path.GetExtension(f.Name).Equals(".png",StringComparison.OrdinalIgnoreCase)).ToArray();
            if(images.Length!=1) throw new InvalidDataException("请在本步正式交付中仅附一张 PNG。未发送附件。");
            var file=images[0];
            var path=Path.Combine(folder,file.Name);
            if(!RegularLocalPath(path) || new FileInfo(path).Length!=file.Bytes || file.Bytes>32*1024*1024)
                throw new InvalidDataException("图片文件不可用或与交付不符。");
            var bytes=File.ReadAllBytes(path);
            using(var sha=System.Security.Cryptography.SHA256.Create())
                if(!bytes.Take(8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) ||
                    BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant()!=file.Sha256)
                    throw new InvalidDataException("PNG 已变更或格式不符。");
            return new RequestFileDraft { Name=file.Name, ImageBytes=bytes };
        }

        internal static string[] ReplyDeliveryPaths(string data, CoordinationTicket ticket, string[] previous)
        {
            try
            {
                string directory;
                var copies = IndexFor(data, ticket, out directory);
                if (copies == null) return previous;
                return copies.Select(f => Path.Combine(directory, f.Name)).Where(p => !File.Exists(p) || RegularLocalPath(p)).ToArray();
            }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
            catch (InvalidDataException) { return new string[0]; }
            catch (ArgumentException) { return new string[0]; }
            catch (InvalidOperationException) { return new string[0]; }
        }

        private object DeliveryDetails(CoordinationTicket t)
        {
            string folder;
            var copies = IndexFor(work.DirectoryPath, t, out folder);
            if (copies == null) throw new InvalidDataException("这条回复没有已登记的 Codex 交付文件。");
            var files = copies.Select(f => {
                string path = Path.Combine(folder, f.Name);
                if (!RegularLocalPath(path) || new FileInfo(path).Length != f.Bytes || DocumentHash(path) != f.Sha256)
                    throw new InvalidDataException("交付文件与原版本不符：" + f.Name);
                return new { f.Name, Path = path, f.Bytes, f.Sha256 };
            }).ToArray();
            return new { TicketId = t.Id, WorkId = t.OwnerWorkId, ReplyId = t.Id + ":response",
                t.Latest.Status, t.Latest.RecordedAt, Files = files };
        }

        internal object ReadAssistantDelivery(string id, string thread)
        {
            return WithTicketLock(id, () => DeliveryDetails(DeliveryTarget(id, thread)));
        }

        private static void CopyDelivery(string source, string target, DeliveredCopy file)
        {
            if (!File.Exists(target))
            {
                string tmp = Path.Combine(Path.GetDirectoryName(target), Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var src = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var dst = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        src.CopyTo(dst);
                        dst.Flush(true);
                    }
                    if (DocumentHash(tmp) != file.Sha256) throw new IOException("复制期间原文件已修改。");
                    File.Move(tmp, target);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            if (!RegularLocalPath(target) || new FileInfo(target).Length != file.Bytes || DocumentHash(target) != file.Sha256)
                throw new InvalidDataException("交付目录中有不同版本，未覆盖。");
        }

        internal object FinishAssistantFiles(string id, string thread, string answer, string[] paths)
        {
            return WithTicketLock(id, () => {
                var ticket = DeliveryTarget(id, thread);
                var state = ticket.Latest.Status;
                if (state == AssistantBlocked)
                    state = ticket.Events.Last(x => x.Status != AssistantBlocked).Status;
                if (state != Accepted && state != Resolved) throw new InvalidDataException("请先核对接手状态。");
                var batch = ReadSubtaskBatch(id);
                if (batch != null && batch.Tasks.Any(x => !x.Final)) throw new InvalidDataException("仍有子任务未结项。");
                if (paths == null || paths.Length == 0 || paths.Length > AssistantFileLimit ||
                    paths.Any(p => String.IsNullOrEmpty(p) || !Regex.IsMatch(p, @"\A[A-Za-z]:[\\/][^:]+\z")))
                    throw new InvalidDataException("请提供 1 至 20 个本机交付文件绝对路径。");
                var sources = paths.Select(Path.GetFullPath).ToArray();
                var names = sources.Select(Path.GetFileName).ToArray();
                if (names.Any(n => !SafeDeliveryName(n)) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
                    throw new InvalidDataException("交付文件名重复或格式不支持。");
                var data = Path.GetFullPath(work.DirectoryPath).TrimEnd('\\') + "\\";
                var copies = sources.Select(path => {
                    if (path.StartsWith(data, StringComparison.OrdinalIgnoreCase) || !RegularLocalPath(path) ||
                        !File.Exists(path) || new FileInfo(path).Length <= 0)
                        throw new InvalidDataException("需使用工作台数据目录以外的本机非空原件。");
                    return new DeliveredCopy { Name = Path.GetFileName(path), Bytes = new FileInfo(path).Length, Sha256 = DocumentHash(path) };
                }).ToArray();
                string json = new JavaScriptSerializer().Serialize(copies);
                string folder = Path.Combine(DeliveryRoot(data, ticket), DeliveryKey(ticket, json));
                string link = WorkLink.Normalize(Path.Combine(folder, PrimaryCopy(copies)));
                if (state == Resolved)
                {
                    if (ticket.Latest.Link != link || ReplyMarkdown.FullEventText(data, ticket.Latest) != answer)
                        throw new InvalidDataException("此事项已有不同的回执，未修改。");
                    return DeliveryDetails(ticket);
                }
                Directory.CreateDirectory(folder);
                if (!RegularLocalPath(folder)) throw new InvalidDataException("交付目录不可用。");
                for (int i = 0; i < copies.Length; i++)
                {
                    string target = Path.Combine(folder, names[i]);
                    CopyDelivery(sources[i], target, copies[i]);
                    VerifyDocumentReview(ticket, target);
                }
                string index = Path.Combine(folder, AssistantIndexName);
                if (!File.Exists(index))
                {
                    string temp = index + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try { File.WriteAllText(temp, json, new UTF8Encoding(false)); File.Move(temp, index); }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
                if (!RegularLocalPath(index) || File.ReadAllText(index, Encoding.UTF8) != json)
                    throw new InvalidDataException("交付清单与已保存内容不同。");
                DeliveryTarget(id, thread);
                return DeliveryDetails(AcknowledgeCore(id, Resolved, answer, link, null));
            });
        }
    }
}
