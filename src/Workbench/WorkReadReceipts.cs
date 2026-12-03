using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class WorkReadReceipts
    {
        private const string BaselineFile = "work-read-baseline.txt";
        private readonly string path;
        private readonly DateTimeOffset? baseline;

        internal WorkReadReceipts(string directory)
        {
            path = Path.Combine(directory, "work-read-receipts.json");
            string marker = Path.Combine(directory, BaselineFile);
            if (File.Exists(marker))
            {
                DateTimeOffset date;
                if (!SharedConversation.TryBeijingTime(File.ReadAllText(marker, Encoding.UTF8).Trim(), out date))
                    throw new InvalidDataException("工作台已读基线的时间格式无效。");
                baseline = date;
            }
        }

        private static JavaScriptSerializer Serializer() { return new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue }; }

        internal static void InitializeBaseline(string directory)
        {
            string marker = Path.Combine(directory, BaselineFile);
            if (File.Exists(marker)) return;
            DateTimeOffset date = WorkStore.Now;
            string manifest = Path.Combine(Path.GetDirectoryName(directory), ".releases", "current.json");
            if (File.Exists(manifest))
            {
                var release = Serializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(manifest, Encoding.UTF8));
                object timestamp;
                DateTimeOffset published;
                if ((release.TryGetValue("readReceiptsSince", out timestamp) || release.TryGetValue("publishedAt", out timestamp)) &&
                    SharedConversation.TryBeijingTime(timestamp as string, out published)) date = published;
            }
            Directory.CreateDirectory(directory);
            string staging = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(staging, date.ToString("o", CultureInfo.InvariantCulture), new UTF8Encoding(false));
                try { File.Move(staging, marker); }
                catch (IOException) { if (!File.Exists(marker)) throw; }
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }

        private bool IsAfterBaseline(string timestamp)
        {
            DateTimeOffset recorded;
            return !baseline.HasValue || (SharedConversation.TryBeijingTime(timestamp, out recorded) && recorded > baseline.Value);
        }

        internal bool IsAfterBaseline(ConversationMessage reply)
        {
            return IsAfterBaseline(reply.Result == null ? reply.RecordedAt : reply.Result.RecordedAt);
        }

        internal string Revision() { return File.GetLastWriteTimeUtc(path).Ticks.ToString(); }

        private Dictionary<string, HashSet<string>> ReadAll()
        {
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file, Encoding.UTF8))
                    return Serializer().Deserialize<Dictionary<string, string[]>>(reader.ReadToEnd())
                        .ToDictionary(pair => pair.Key, pair => new HashSet<string>(pair.Value, StringComparer.Ordinal), StringComparer.Ordinal);
            }
            catch (FileNotFoundException) { return new Dictionary<string, HashSet<string>>(StringComparer.Ordinal); }
            catch (DirectoryNotFoundException) { return new Dictionary<string, HashSet<string>>(StringComparer.Ordinal); }
        }

        internal HashSet<string> Read(string workId)
        {
            HashSet<string> seen;
            return ReadAll().TryGetValue(workId, out seen) ? seen : new HashSet<string>(StringComparer.Ordinal);
        }

        internal void Mark(string workId, IEnumerable<string> keys)
        {
            var requested = new HashSet<string>(keys, StringComparer.Ordinal);
            if (requested.Count == 0) return;
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.WorkReadReceipts"))
            {
                bool held;
                try { held = gate.WaitOne(TimeSpan.FromSeconds(4)); }
                catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("已读状态正在写入，请稍后再试。");
                try
                {
                    var all = ReadAll();
                    HashSet<string> current;
                    if (!all.TryGetValue(workId, out current)) all[workId] = current = new HashSet<string>(StringComparer.Ordinal);
                    if (requested.IsSubsetOf(current)) return;
                    current.UnionWith(requested);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllText(staging, Serializer().Serialize(all), new UTF8Encoding(false));
                        if (File.Exists(path)) File.Replace(staging, path, null);
                        else File.Move(staging, path);
                    }
                    finally { if (File.Exists(staging)) File.Delete(staging); }
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        internal IEnumerable<string> WorkResults(IList<WorkEvent> history)
        {
            string previous = null;
            foreach (var entry in history)
            {
                if (((entry.Status == "完成" && previous != "完成") || entry.Outcome == "有产物" || entry.Outcome == "已核对") &&
                    IsAfterBaseline(entry.RecordedAt))
                    yield return "work:" + entry.EventId;
                previous = entry.Status;
            }
        }

        internal static Dictionary<ConversationMessage, string[]> ReplyKeys(Dictionary<string, ConversationMessage> originals)
        {
            return originals.Where(pair => pair.Value.Author != "用户").GroupBy(pair => pair.Value).ToDictionary(group => group.Key,
                group => group.Select(pair => "reply:" + pair.Key +
                    (pair.Key.EndsWith(":response", StringComparison.Ordinal) && group.Key.Result != null
                        ? ":" + group.Key.Result.EventId : "")).ToArray());
        }
    }
}
