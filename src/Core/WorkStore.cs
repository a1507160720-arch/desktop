using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class WorkStore
    {
        private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Regex StableId = new Regex(@"\A[a-z0-9][a-z0-9._-]{0,119}\z");
        private static readonly Regex Timestamp = new Regex(@"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,7})?)?(Z|[+-]\d{2}:\d{2})\z");
        private static readonly string[] Fields = {
            "id", "work_id", "recorded_at", "project", "work", "status", "note", "source",
            "milestones", "milestone_total", "next", "blocker"
        };
        private static readonly string[] HistoricalRequestFields = {
            "assistant_summary", "mention_context", "shared_work_context", "assistant_action", "gemini_reply_root", "gemini_direct"
        };
        internal static readonly string[] States = { "未开始", "进行中", "待确认", "受阻", "完成", "暂停" };
        private const int MaxBytes = 16 * 1024 * 1024;
        private readonly string path;
        private readonly string mutexName;
        private readonly string[] states;
        private readonly int noteLimit;
        private readonly bool requestLog;

        internal WorkStore(string directory, string[] states = null, int noteLimit = 600, bool requestLog = false)
        {
            this.states = states ?? States;
            this.noteLimit = noteLimit;
            this.requestLog = requestLog;
            DirectoryPath = Path.GetFullPath(directory);
            path = Path.Combine(DirectoryPath, "events.jsonl");
            using (var sha = SHA256.Create())
                mutexName = "Local\\DailyWorkDesk." + BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(path.ToUpperInvariant()))).Replace("-", "");
        }

        internal string DirectoryPath { get; private set; }
        internal static DateTimeOffset Now { get { return DateTimeOffset.UtcNow.ToOffset(Beijing); } }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = MaxBytes, RecursionLimit = 24 };
        }

        private static string Required(object value, string field, int max)
        {
            var text = value as string;
            if (String.IsNullOrWhiteSpace(text) || text.Trim().Length > max)
                throw new InvalidDataException(field + "须为非空文本，最多 " + max + " 字符。");
            return text.Trim();
        }

        private static string Optional(object value, string field)
        {
            return value == null ? null : Required(value, field, 420);
        }

        private static string Id(object value, string field)
        {
            string text = Required(value, field, 120);
            if (!StableId.IsMatch(text)) throw new InvalidDataException(field + " 仅允许小写英数、点、下划线和连字符。");
            return text;
        }

        private static DateTimeOffset ParseTime(string time)
        {
            DateTimeOffset parsed;
            if (!Timestamp.IsMatch(time) || !DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                throw new InvalidDataException("recorded_at 须为带时区的 ISO 时间。");
            return parsed.ToOffset(Beijing);
        }

        private static string FormatTime(DateTimeOffset value)
        {
            return value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture);
        }

        internal static Dictionary<string, object> Record(WorkEvent item)
        {
            var row = new Dictionary<string, object> {
                {"id",item.EventId}, {"work_id",item.WorkId}, {"recorded_at",item.RecordedAt},
                {"project",item.Project}, {"work",item.Title}, {"status",item.Status}, {"note",item.Note},
                {"source",item.Source}, {"milestones",item.Milestones},
                {"milestone_total",item.MilestoneTotal}, {"next",item.Next}, {"blocker",item.Blocker}
            };
            if (item.Link != null) row.Add("link", item.Link);
            if (item.VersionLabel != null) row.Add("version_label", item.VersionLabel);
            if (item.EvidenceLink != null) row.Add("evidence_link", item.EvidenceLink);
            if (item.ProgressPercent.HasValue) row.Add("progress_percent", item.ProgressPercent.Value);
            if (item.MilestoneDetails != null && item.MilestoneDetails.Count > 0)
            {
                row.Add("milestone_details", item.MilestoneDetails.Select(detail => new Dictionary<string, object> {
                    {"title",detail.Title}, {"completed_on",detail.CompletedOn}, {"notes",detail.Notes}, {"link",detail.Link}
                }).ToList());
            }
            if (item.RequestAttachments != null && item.RequestAttachments.Count > 0)
                row.Add("request_attachments", item.RequestAttachments.Select(file => new Dictionary<string, object> {
                    {"name",file.Name}, {"storage_key",file.StorageKey}, {"bytes",file.Bytes}
                }).ToList());
            if (item.CompatibilityFields != null)
                foreach (var field in item.CompatibilityFields) row.Add(field.Key, field.Value);
            return row;
        }

        private static List<RequestAttachment> ParseRequestAttachments(object value)
        {
            if (value == null) return null;
            var entries = value as System.Collections.IList;
            if (entries == null) throw new InvalidDataException("附件须为列表。");
            var files = new List<RequestAttachment>(entries.Count);
            string batch = null;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (object entry in entries)
            {
                var row = entry as Dictionary<string, object>;
                if (row == null || row.Count != 3 || !row.ContainsKey("name") || !row.ContainsKey("storage_key") || !row.ContainsKey("bytes"))
                    throw new InvalidDataException("附件记录字段无效。");
                string name = Required(row["name"], "附件名称", 255);
                string key = Required(row["storage_key"], "附件存储编号", 60);
                long size = row["bytes"] is long ? (long)row["bytes"] : row["bytes"] is int ? (int)row["bytes"] : -1;
                if (!RequestAttachment.KeyPattern.IsMatch(key) || !keys.Add(key) || name.Any(Char.IsControl) || size < 0)
                    throw new InvalidDataException("附件名称、编号或大小无效。");
                var prefix = key.Split('/')[0];
                if (batch == null) batch = prefix;
                if (batch != prefix) throw new InvalidDataException("同一请求的附件须保存在同一文件夹。");
                files.Add(new RequestAttachment { Name = name, StorageKey = key, Bytes = size });
            }
            return files;
        }

        internal static MilestoneDetail NormalizeMilestone(object title, object completedOn, object notes, object link)
        {
            string name = Required(title, "里程碑名称", 240);
            string date = completedOn == null ? null : Required(completedOn, "完成日期", 10);
            DateTime parsed;
            if (date != null && !DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                throw new InvalidDataException("请输入有效的完成日期，格式为 YYYY-MM-DD，或留空。");
            return new MilestoneDetail {
                Title = name,
                CompletedOn = date,
                Notes = notes == null ? null : Required(notes, "完成内容", 3000),
                Link = link == null ? null : WorkLink.Normalize(Required(link, "资料链接", 1000))
            };
        }

        private static List<MilestoneDetail> ParseMilestoneDetails(object value, List<string> titles)
        {
            if (value == null) return null;
            var list = value as System.Collections.IList;
            if (list == null || list.Count > titles.Count)
                throw new InvalidDataException("里程碑详情须为数组，每项对应一个已完成里程碑。");
            var mapped = new Dictionary<string, MilestoneDetail>(StringComparer.Ordinal);
            foreach (object entry in list)
            {
                var row = entry as Dictionary<string, object>;
                if (row == null || !row.ContainsKey("title") ||
                    row.Keys.Any(key => key != "title" && key != "completed_on" && key != "notes" && key != "link"))
                    throw new InvalidDataException("里程碑详情必须提供 title，其余字段可使用 completed_on、notes 和 link。");
                object completedOn, notes, link;
                row.TryGetValue("completed_on", out completedOn);
                row.TryGetValue("notes", out notes);
                row.TryGetValue("link", out link);
                var detail = NormalizeMilestone(row["title"], completedOn, notes, link);
                if (!titles.Contains(detail.Title) || mapped.ContainsKey(detail.Title))
                    throw new InvalidDataException("里程碑详情须对应唯一的已完成里程碑名称。");
                mapped.Add(detail.Title, detail);
            }
            return titles.Where(mapped.ContainsKey).Select(title => mapped[title]).ToList();
        }

        private WorkEvent ParseRecord(object value)
        {
            var row = value as Dictionary<string, object>;
            if (row == null || row.Keys.Any(key => key != "link" && key != "milestone_details" &&
                !(!requestLog && (key == "version_label" || key == "evidence_link" || key == "progress_percent")) &&
                !(requestLog && key == "request_attachments") && !IsHistoricalField(key) && !Fields.Contains(key)) ||
                Fields.Any(field => !row.ContainsKey(field)))
                throw new InvalidDataException("字段须与工作日志交接格式一致。");
            object link, milestoneDetails, requestAttachments, versionLabel, evidenceLink, progress;
            row.TryGetValue("link", out link);
            row.TryGetValue("version_label", out versionLabel);
            row.TryGetValue("evidence_link", out evidenceLink);
            row.TryGetValue("progress_percent", out progress);
            row.TryGetValue("milestone_details", out milestoneDetails);
            row.TryGetValue("request_attachments", out requestAttachments);
            var status = Required(row["status"], "状态", 10);
            if (!states.Contains(status)) throw new InvalidDataException("状态不在允许值中。");
            var list = row["milestones"] as System.Collections.IList;
            if (list == null || list.Count > 60) throw new InvalidDataException("milestones 须为数组，最多 60 项。");
            var milestones = list.Cast<object>().Select(x => Required(x, "里程碑", 240)).ToList();
            if (milestones.Distinct(StringComparer.Ordinal).Count() != milestones.Count)
                throw new InvalidDataException("里程碑描述不可重复。");
            var total = row["milestone_total"];
            if (total != null && (!(total is int) || (int)total < Math.Max(1, milestones.Count)))
                throw new InvalidDataException("里程碑总数应为空，或为不小于已完成数的正整数。");
            if (progress != null && (!(progress is int) || (int)progress < 0 || (int)progress > 100))
                throw new InvalidDataException("手动进度应为 0 到 100 的整数，或留空。");
            var attachments = ParseRequestAttachments(requestAttachments);
            string note = row["note"] as string;
            if (!requestLog) note = Required(note, "变更说明", noteLimit);
            else if (note == null || note.Length > noteLimit ||
                (String.IsNullOrWhiteSpace(note) && (attachments == null || attachments.Count == 0)))
                throw new InvalidDataException("请填写交接内容或添加附件。正文最多 " + noteLimit + " 字符。");
            return new WorkEvent {
                EventId = Id(row["id"], "id"), WorkId = Id(row["work_id"], "work_id"),
                RecordedAt = FormatTime(ParseTime(Required(row["recorded_at"], "recorded_at", 40))),
                Project = Required(row["project"], "项目", 100), Title = Required(row["work"], "工作", 160), Status = status,
                Note = note, Source = Required(row["source"], "来源", 320),
                Milestones = milestones, MilestoneTotal = (int?)total,
                ProgressPercent = (int?)progress,
                MilestoneDetails = ParseMilestoneDetails(milestoneDetails, milestones),
                RequestAttachments = attachments,
                CompatibilityFields = row.Where(field => IsHistoricalField(field.Key)).ToDictionary(field => field.Key, field => field.Value),
                Next = Optional(row["next"], "下一步"), Blocker = Optional(row["blocker"], "阻塞"),
                Link = link == null ? null : WorkLink.Normalize(Required(link, "跳转链接", 1000)),
                VersionLabel = versionLabel == null ? null : Required(versionLabel, "版本号", 64),
                EvidenceLink = evidenceLink == null ? null : WorkLink.Normalize(Required(evidenceLink, "过程资料链接", 1000))
            };
        }

        private bool IsHistoricalField(string key)
        {
            return requestLog ? HistoricalRequestFields.Contains(key) : key == "gemini_native_reply" && states.Contains("反馈");
        }

        private static byte[] ReadBytes(string file)
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > MaxBytes) throw new InvalidDataException("文件超过 16 MiB。");
                var bytes = new byte[(int)stream.Length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = stream.Read(bytes, offset, bytes.Length - offset);
                    if (read == 0) throw new IOException("文件读取不完整，请重试。");
                    offset += read;
                }
                return bytes;
            }
        }

        private List<WorkEvent> ParseRows(byte[] bytes, bool jsonl)
        {
            int bom = bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191 ? 3 : 0;
            string raw = Utf8.GetString(bytes, bom, bytes.Length - bom);
            var parser = Serializer();
            var result = new List<WorkEvent>();
            if (!jsonl && !String.IsNullOrWhiteSpace(raw))
            {
                object data = null;
                try { data = parser.DeserializeObject(raw); }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                if (data is object[]) return ((object[])data).Select(ParseRecord).ToList();
                if (data is Dictionary<string, object>) return new List<WorkEvent> { ParseRecord(data) };
            }
            using (var reader = new StringReader(raw))
            {
                string line;
                int number = 0;
                while ((line = reader.ReadLine()) != null)
                {
                    number++;
                    if (String.IsNullOrWhiteSpace(line)) continue;
                    object data;
                    try { data = parser.DeserializeObject(line); }
                    catch (ArgumentException) { throw new InvalidDataException("第 " + number + " 行不是有效 JSON。"); }
                    catch (InvalidOperationException) { throw new InvalidDataException("第 " + number + " 行超出 JSON 解析限制。"); }
                    try { result.Add(ParseRecord(data)); }
                    catch (InvalidDataException error) { throw new InvalidDataException("第 " + number + " 行：" + error.Message); }
                }
            }
            return result;
        }

        private List<WorkEvent> Load()
        {
            byte[] bytes;
            try { bytes = ReadBytes(path); }
            catch (FileNotFoundException) { return new List<WorkEvent>(); }
            catch (DirectoryNotFoundException) { return new List<WorkEvent>(); }
            var rows = ParseRows(bytes, true);
            if (rows.Select(x => x.EventId).Distinct(StringComparer.Ordinal).Count() != rows.Count)
                throw new InvalidDataException("本机日志中有重复事件 ID。");
            return rows;
        }

        private T Transaction<T>(Func<List<WorkEvent>, T> operation)
        {
            using (var mutex = new Mutex(false, mutexName))
            {
                bool locked;
                try { locked = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
                catch (AbandonedMutexException) { locked = true; }
                if (!locked) throw new IOException("另一进程正在写入，请稍后重试。");
                try { return operation(Load()); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private void Commit(List<WorkEvent> rows)
        {
            var json = Serializer();
            var content = Utf8.GetBytes(String.Concat(rows.Select(row => json.Serialize(Record(row)) + "\n")));
            if (content.Length > MaxBytes) throw new InvalidDataException("本机日志将超过 16 MiB，本次未写入。");
            Directory.CreateDirectory(DirectoryPath);
            string temp = Path.Combine(DirectoryPath, ".events-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(content, 0, content.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal string Revision()
        {
            var file = new FileInfo(path);
            return file.Exists ? file.Length + ":" + file.LastWriteTimeUtc.Ticks : "";
        }

        internal ImportResult Import(string input, Action<WorkEvent> validate = null)
        {
            return ImportRows(ParseRows(ReadBytes(input), false), validate);
        }

        internal void Export(string output)
        {
            var destination = Path.GetFullPath(output);
            var temp = Path.Combine(Path.GetDirectoryName(destination), ".export-" + Guid.NewGuid().ToString("N") + ".tmp");
            var json = Serializer();
            try
            {
                File.WriteAllLines(temp, Events().Select(item => json.Serialize(Record(item))), Utf8);
                File.Move(temp, destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal ImportResult ImportEvent(WorkEvent item, Action<WorkEvent> validate)
        {
            return ImportRows(new List<WorkEvent> { ParseRecord(Record(item)) }, validate);
        }

        private ImportResult ImportRows(List<WorkEvent> incoming, Action<WorkEvent> validate)
        {
            if (incoming.Count == 0) throw new InvalidDataException("交接文件没有记录。");
            if (validate != null)
                foreach (var item in incoming) validate(item);
            return Transaction(rows => {
                string importedAt = FormatTime(Now);
                var byId = rows.ToDictionary(x => x.EventId, StringComparer.Ordinal);
                var json = Serializer();
                var result = new ImportResult();
                foreach (var item in incoming)
                {
                    WorkEvent previous;
                    if (!byId.TryGetValue(item.EventId, out previous))
                    {
                        if (StringComparer.Ordinal.Compare(item.RecordedAt, importedAt) > 0)
                            throw new InvalidDataException("事件 " + item.EventId + " 的 recorded_at 晚于当前时间。本批未写入。");
                        rows.Add(item);
                        byId.Add(item.EventId, item);
                        result.Added++;
                    }
                    else if (json.Serialize(Record(previous)) == json.Serialize(Record(item))) result.Skipped++;
                    else throw new InvalidDataException("事件 ID " + item.EventId + " 已存在且内容不同。本批未写入。");
                }
                if (result.Added > 0) Commit(rows);
                return result;
            });
        }

        internal WorkEvent Save(WorkEvent draft)
        {
            if (draft == null) throw new ArgumentNullException("draft");
            return Transaction(rows => {
                var record = Record(draft);
                if (String.IsNullOrWhiteSpace(draft.WorkId)) record["work_id"] = "work-" + Guid.NewGuid().ToString("N");
                else
                {
                    var latest = rows.Where(x => x.WorkId == draft.WorkId).OrderBy(x => x.RecordedAt, StringComparer.Ordinal).LastOrDefault();
                    if (latest == null) throw new InvalidDataException("要编辑的工作不存在。");
                    if (String.IsNullOrEmpty(draft.EventId) || draft.EventId != latest.EventId)
                        throw new InvalidDataException("这项工作已有新记录。请重新打开最新版本再编辑。");
                }
                record["id"] = "edit-" + Guid.NewGuid().ToString("N");
                record["recorded_at"] = FormatTime(Now);
                if (draft.Milestones == null) record["milestones"] = new List<string>();
                if (String.IsNullOrWhiteSpace(draft.Next)) record["next"] = null;
                if (String.IsNullOrWhiteSpace(draft.Blocker)) record["blocker"] = null;
                var item = ParseRecord(record);
                rows.Add(item);
                Commit(rows);
                return item;
            });
        }

        internal WorkSummary Read(DateTime date)
        {
            var selected = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var rows = Load().OrderBy(x => x.RecordedAt, StringComparer.Ordinal).ToList();
            var latest = new Dictionary<string, WorkEvent>(StringComparer.Ordinal);
            var history = new Dictionary<string, List<WorkEvent>>(StringComparer.Ordinal);
            var today = new List<WorkEvent>();
            foreach (var item in rows)
            {
                string day = item.RecordedAt.Substring(0, 10);
                if (StringComparer.Ordinal.Compare(day, selected) > 0) break;
                latest[item.WorkId] = item;
                List<WorkEvent> events;
                if (!history.TryGetValue(item.WorkId, out events))
                {
                    events = new List<WorkEvent>();
                    history.Add(item.WorkId, events);
                }
                events.Add(item);
                if (day == selected) today.Add(item);
            }
            today.Reverse();
            var work = latest.Values.OrderByDescending(x => x.RecordedAt, StringComparer.Ordinal).ThenBy(x => x.WorkId, StringComparer.Ordinal).ToList();
            var counts = states.ToDictionary(x => x, x => 0);
            foreach (var item in work) counts[item.Status]++;
            return new WorkSummary { Date = date.Date, Counts = counts, Work = work, Changes = today, History = history };
        }

        internal List<WorkEvent> Events()
        {
            return Load().OrderBy(x => x.RecordedAt, StringComparer.Ordinal).ToList();
        }
    }
}
