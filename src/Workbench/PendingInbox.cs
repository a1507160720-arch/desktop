using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using System.Threading;

namespace DailyWorkDesk
{
    // Shared action window; history and underlying request/coordination journals stay intact.
    internal static class PendingInbox
    {
        private static string Marker(string root) { return Path.Combine(root, "pending-inbox-since.txt"); }

        internal static DateTimeOffset? Read(string root)
        {
            var path = Marker(root);
            if (!File.Exists(path)) return null;
            DateTimeOffset value;
            if (!DateTimeOffset.TryParseExact(File.ReadAllText(path).Trim(), "o", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out value))
                throw new InvalidDataException("待处理事项起点无效。");
            return value;
        }

        internal static bool Includes(DateTimeOffset? cutoff, string created)
        {
            DateTimeOffset value;
            return !cutoff.HasValue || !DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out value) || value > cutoff.Value;
        }


        internal const int DefaultExpiryMinutes = 15;
        private static string PolicyFile(string root) { return Path.Combine(root, "pending-inbox-expiry-minutes.txt"); }
        private static string HiddenFile(string root) { return Path.Combine(root, "pending-inbox-dismissed.txt"); }
        internal static int ExpiryMinutes(string root)
        {
            string file = PolicyFile(root);
            int value;
            return File.Exists(file) && Int32.TryParse(File.ReadAllText(file).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
                value >= 1 && value <= 1440 ? value : DefaultExpiryMinutes;
        }
        internal static void SetExpiryMinutes(string root, int minutes)
        {
            if (minutes < 1 || minutes > 1440) throw new InvalidDataException("待办保留时间需为 1–1440 分钟。");
            WriteProjection(root, PolicyFile(root), old => minutes.ToString(CultureInfo.InvariantCulture) + "\n");
        }
        internal static string RowKey(RequestItem request, CoordinationTicket ticket)
        {
            return ticket == null ? "request:" + request.Id : "coordination:" + ticket.Id;
        }
        internal static HashSet<string> Dismissed(string root)
        {
            string file = HiddenFile(root);
            return new HashSet<string>(File.Exists(file) ? File.ReadAllLines(file) : new string[0], StringComparer.Ordinal);
        }
        internal static void Dismiss(string root, string key)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(key ?? "", @"\A(request|coordination):[a-zA-Z0-9_-]{1,160}\z"))
                throw new InvalidDataException("待办标识无效。");
            WriteProjection(root, HiddenFile(root), old => {
                var rows = new HashSet<string>(old.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
                rows.Add(key);
                return String.Join("\n", rows.OrderBy(x => x, StringComparer.Ordinal)) + "\n";
            });
        }
        internal static DateTimeOffset? Expiration(string entered, int minutes)
        {
            DateTimeOffset created;
            if (!DateTimeOffset.TryParse(entered, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out created)) return null;
            try { return created.AddMinutes(minutes); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        internal static bool Visible(DateTimeOffset? cutoff, DateTimeOffset now, int minutes,
            ISet<string> dismissed, string key, string created)
        {
            var expiry = Expiration(created, minutes);
            return Includes(cutoff, created) && !dismissed.Contains(key) && (!expiry.HasValue || now < expiry.Value);
        }
        internal static string Revision(string root)
        {
            return Read(root) + "|" + ExpiryMinutes(root) + "|" + File.GetLastWriteTimeUtc(HiddenFile(root)).Ticks;
        }
        private static void WriteProjection(string root, string path, Func<string,string> change)
        {
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.PendingInboxProjection." + DispatchQueue.DotHash(Path.GetFullPath(root).ToUpperInvariant())))
            {
                bool owns;
                try { owns = gate.WaitOne(3000); } catch (AbandonedMutexException) { owns = true; }
                if (!owns) throw new IOException("待办配置正在更新，请重试。");
                try
                {
                    var next = change(File.Exists(path) ? File.ReadAllText(path) : "");
                    if (File.Exists(path) && File.ReadAllText(path) == next) return;
                    var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllText(temp, next, new UTF8Encoding(false));
                        if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
                    }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        internal static bool CanDispatch(DateTimeOffset? cutoff, RequestItem item)
        {
            return Includes(cutoff, item.CreatedAt);
        }

        // 已有原生回执和已核验回复的是产出，不是接手方尚未执行的待办。
        // 保持历史状态与原对话不变；没有回执的人工验收仍照常出现。
        internal static bool WorkBuddyResultVerified(RequestItem item)
        {
            return item.Destination == "WorkBuddy" && item.State == "待验收" &&
                item.Delivered && !String.IsNullOrWhiteSpace(item.WorkBuddyNativeQuestionId);
        }

        internal static string RequestActionState(RequestItem item, ISet<string> geminiVerified = null)
        {
            return WorkBuddyResultVerified(item) || (geminiVerified != null && geminiVerified.Contains(item.Id)) ? null : SidebarAlerts.RequestHandoffState(item);
        }

        internal static DateTimeOffset Set(string root, string timestamp)
        {
            DateTimeOffset cutoff;
            if (!DateTimeOffset.TryParseExact(timestamp, "o", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out cutoff) || cutoff > DateTimeOffset.Now)
                throw new InvalidDataException("请提供有效且不在未来的待处理事项起点。");
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.PendingInbox." +
                DispatchQueue.DotHash(Path.GetFullPath(root).ToUpperInvariant())))
            {
                bool owns;
                try { owns = gate.WaitOne(3000); }
                catch (AbandonedMutexException) { owns = true; }
                if (!owns) throw new IOException("待处理事项起点正在更新，请重试。");
                try
                {
                    var old = Read(root);
                    if (old.HasValue && old.Value >= cutoff) return old.Value;
                    Directory.CreateDirectory(root);
                    var path = Marker(root);
                    var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllText(temp, cutoff.ToString("o", CultureInfo.InvariantCulture), new UTF8Encoding(false));
                        if (File.Exists(path)) File.Replace(temp, path, null);
                        else File.Move(temp, path);
                    }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                    return cutoff;
                }
                finally { gate.ReleaseMutex(); }
            }
        }
    }
}
