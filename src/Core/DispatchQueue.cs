using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal sealed class RequestItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Destination { get; set; }
        public string Target { get; set; }
        public string Body { get; set; }
        public string WorkId { get; set; }
        public string State { get; set; }
        public string CreatedAt { get; set; }
        public string UpdatedAt { get; set; }
        public string Receipt { get; set; }
        public List<RequestAttachment> Attachments { get; set; }
    }

    internal sealed class RequestAttachment
    {
        internal static readonly Regex KeyPattern = new Regex(@"\A[a-f0-9]{32}/[1-9][0-9]*(?:\.[A-Za-z0-9]{1,12})?\z");
        public string Name { get; set; }
        public string StorageKey { get; set; }
        public long Bytes { get; set; }
    }

    internal sealed class RequestFileDraft
    {
        internal string Name;
        internal string SourcePath;
        internal byte[] ImageBytes;
    }

    internal sealed class DispatchQueue
    {
        internal const string ManualDestination = "人工";
        internal static readonly string[] Destinations = { "Dot", "Gemini", "DeepSeek", "Codex", "WorkBuddy", ManualDestination };
        internal static readonly System.Collections.ObjectModel.ReadOnlyCollection<string> States =
            Array.AsReadOnly(new[] { "待转交", "已转交", "处理中", "待验收", "完成", "受阻", "已取消" });
        private const string Pending = "待转交";
        private const string Unlinked = "无关联工作";
        private static readonly Dictionary<string, string[]> Transitions = new Dictionary<string, string[]> {
            { Pending, new[] { "已转交", "处理中", "受阻", "已取消" } },
            { "已转交", new[] { "处理中", "待验收", "受阻", "已取消" } },
            { "处理中", new[] { "已转交", "待验收", "受阻", "已取消" } },
            { "待验收", new[] { "完成", "处理中", "受阻", "已取消" } },
            { "受阻", new[] { Pending, "已转交", "处理中", "已取消" } },
            { "完成", new string[0] },
            { "已取消", new string[0] }
        };
        private readonly WorkStore work;
        private readonly WorkStore requests;
        private readonly WorkStore feedback;

        internal DispatchQueue(WorkStore work)
        {
            this.work = work;
            requests = new WorkStore(Path.Combine(work.DirectoryPath, "requests"), Transitions.Keys.ToArray(), 24000, true);
            feedback = new WorkStore(Path.Combine(work.DirectoryPath, "feedback"), new[] { "反馈" }, 4000);
        }

        internal string Revision() { return requests.Revision() + "|" + feedback.Revision(); }

        internal List<WorkEvent> ReadFeedback(string workId)
        {
            return feedback.Events().Where(item => item.WorkId == workId).Reverse()
                .OrderByDescending(item => item.RecordedAt, StringComparer.Ordinal).ToList();
        }

        internal ImportResult ImportFeedback(string file)
        {
            return feedback.Import(file, FeedbackValidator());
        }

        internal void AddFeedback(string workId, string destination, string body, string source, string link, string requestId)
        {
            feedback.ImportEvent(new WorkEvent { EventId = "feedback-" + Guid.NewGuid().ToString("N"), WorkId = workId,
                Project = destination, Title = "反馈", Status = "反馈", Note = body, Source = source,
                RecordedAt = WorkStore.Now.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                Milestones = new List<string>(), Next = requestId, Link = link }, FeedbackValidator());
        }

        private Action<WorkEvent> FeedbackValidator()
        {
            var workIds = new HashSet<string>(work.Read(WorkStore.Now.Date).Work.Select(item => item.WorkId));
            var byId = Read().ToDictionary(item => item.Id);
            return item =>
            {
                if (!workIds.Contains(item.WorkId) || !Destinations.Contains(item.Project))
                    throw new InvalidDataException("反馈必须关联已有工作及一个可选接手方。");
                RequestItem request;
                if (item.Next != null && (!byId.TryGetValue(item.Next, out request) ||
                    request.WorkId != item.WorkId || request.Destination != item.Project))
                    throw new InvalidDataException("反馈关联请求必须属于同一项工作和接手方。");
            };
        }

        internal List<RequestItem> Read()
        {
            return requests.Events().GroupBy(x => x.WorkId)
                .Select(group => ToItem(group.First(), group.Last()))
                .OrderByDescending(x => x.UpdatedAt, StringComparer.Ordinal).ToList();
        }

        internal static List<RequestItem> Filter(IEnumerable<RequestItem> items, string destination, string state)
        {
            return items.Where(item => (destination == null || item.Destination == destination) &&
                (state == null || item.State == state)).ToList();
        }

        internal RequestItem Publish(string destination, string target, string title, string body, string workId,
            IList<RequestFileDraft> attachments = null)
        {
            if (!Destinations.Contains(destination)) throw new InvalidDataException("请选择接手方。");
            if (!String.IsNullOrWhiteSpace(workId) && !work.Read(WorkStore.Now.Date).Work.Any(candidate => candidate.WorkId == workId))
                throw new InvalidDataException("关联工作不存在。");
            var entry = new WorkEvent {
                Project = destination, Title = title, Status = Pending, Note = body ?? "",
                Source = String.IsNullOrWhiteSpace(workId) ? Unlinked : workId, Next = target
            };
            if (attachments == null || attachments.Count == 0)
            {
                var saved = requests.Save(entry);
                return ToItem(saved, saved);
            }

            string batch = Guid.NewGuid().ToString("N");
            string folder = Path.Combine(requests.DirectoryPath, "attachments", batch);
            Directory.CreateDirectory(folder);
            try
            {
                entry.RequestAttachments = new List<RequestAttachment>(attachments.Count);
                for (int i = 0; i < attachments.Count; i++)
                {
                    var draft = attachments[i];
                    string extension = Path.GetExtension(draft.Name);
                    if (!Regex.IsMatch(extension, @"\A\.[A-Za-z0-9]{1,12}\z")) extension = "";
                    string storedName = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + extension;
                    using (var file = new FileStream(Path.Combine(folder, storedName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        if (draft.ImageBytes != null) file.Write(draft.ImageBytes, 0, draft.ImageBytes.Length);
                        else
                        {
                            var path = Path.GetFullPath(draft.SourcePath);
                            if (new Uri(path).IsUnc || new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Network)
                                throw new IOException("请选择本机文件作为交接附件。");
                            using (var source = File.OpenRead(path)) source.CopyTo(file);
                        }
                        file.Flush(true);
                        entry.RequestAttachments.Add(new RequestAttachment { Name = draft.Name,
                            StorageKey = batch + "/" + storedName, Bytes = file.Length });
                    }
                }
                var saved = requests.Save(entry);
                return ToItem(saved, saved);
            }
            catch
            {
                foreach (string file in Directory.GetFiles(folder)) File.Delete(file);
                Directory.Delete(folder);
                throw;
            }
        }

        internal string AttachmentFolder(RequestItem item)
        {
            var first = item.Attachments == null ? null : item.Attachments.FirstOrDefault();
            if (first == null || !RequestAttachment.KeyPattern.IsMatch(first.StorageKey))
                throw new InvalidDataException("没有可定位的附件。");
            return Path.Combine(requests.DirectoryPath, "attachments", first.StorageKey.Split('/')[0]);
        }

        internal static string[] AvailableStates(string current)
        {
            return new[] { current }.Concat(Transitions[current]).ToArray();
        }

        internal RequestItem Update(string id, string state, string receipt, string expectedUpdatedAt = null)
        {
            if (String.IsNullOrWhiteSpace(receipt))
                throw new InvalidDataException("登记状态时须填写可核查的回执或原因。");
            var history = requests.Events().Where(x => x.WorkId == id).ToList();
            if (history.Count == 0) throw new InvalidDataException("请求 ID 不存在。");
            var item = history.Last();
            if (expectedUpdatedAt != null && item.RecordedAt != expectedUpdatedAt)
                throw new InvalidDataException("交接已有更新。请关闭并重新打开回执窗口。");
            if (state == item.Status && receipt.Trim() == item.Blocker) return ToItem(history[0], item);
            if (state != item.Status && !Transitions[item.Status].Contains(state))
                throw new InvalidDataException("不能从「" + item.Status + "」转为「" + state + "」。");
            item.Status = state;
            item.Blocker = receipt.Trim();
            return ToItem(history[0], requests.Save(item));
        }

        private static RequestItem ToItem(WorkEvent first, WorkEvent latest)
        {
            return new RequestItem {
                Id = latest.WorkId, Title = first.Title, Destination = first.Project, Target = first.Next,
                Body = first.Note, WorkId = first.Source == Unlinked ? null : first.Source, State = latest.Status,
                CreatedAt = first.RecordedAt, UpdatedAt = latest.RecordedAt, Receipt = latest.Blocker,
                Attachments = first.RequestAttachments ?? new List<RequestAttachment>()
            };
        }
    }
}
