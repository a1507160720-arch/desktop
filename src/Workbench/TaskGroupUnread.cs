using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
namespace DailyWorkDesk
{
    internal sealed class TaskGroupUnreadPickerRow : INotifyPropertyChanged
    {
        internal WorkEvent Work { get; private set; }
        private int unread;
        internal TaskGroupUnreadPickerRow(WorkEvent work) { Work = work; }
        public string WorkId { get { return Work.WorkId; } }
        public string Name { get { return Work.Title; } }
        public string Badge { get { return unread == 0 ? "" : Format(unread); } }
        public string CountLabel { get { return unread == 0 ? "" : Badge + " 未读"; } }
        public string Title { get { return unread == 0 ? Name : Name + "   ·   " + CountLabel; } }
        internal static string Format(int count) { return count > 99 ? "99+" : count.ToString(); }
        public event PropertyChangedEventHandler PropertyChanged;
        internal static void RefreshRows(ObservableCollection<TaskGroupUnreadPickerRow> rows, IEnumerable<WorkEvent> work)
        {
            var latest = work.OrderBy(item => item.Title).ToArray();
            var currentIds = new HashSet<string>(latest.Select(item => item.WorkId), StringComparer.Ordinal);
            foreach (var obsolete in rows.Where(row => !currentIds.Contains(row.WorkId)).ToArray())
                rows.Remove(obsolete);

            var existing = rows.ToDictionary(row => row.WorkId, StringComparer.Ordinal);
            for (int index = 0; index < latest.Length; index++)
            {
                var item = latest[index];
                TaskGroupUnreadPickerRow row;
                if (!existing.TryGetValue(item.WorkId, out row))
                {
                    rows.Insert(index, new TaskGroupUnreadPickerRow(item));
                    continue;
                }
                row.RefreshWork(item);
                int oldIndex = rows.IndexOf(row);
                if (oldIndex != index) rows.Move(oldIndex, index);
            }
        }
        private void RefreshWork(WorkEvent work)
        {
            bool renamed = !String.Equals(Name, work.Title, StringComparison.Ordinal);
            Work = work;
            var changed = PropertyChanged;
            if (renamed && changed != null)
            {
                changed(this, new PropertyChangedEventArgs("Name"));
                changed(this, new PropertyChangedEventArgs("Title"));
            }
        }
        internal void Update(int value)
        {
            if (unread == value) return;
            unread = value;
            var changed = PropertyChanged;
            if (changed != null) {
                changed(this, new PropertyChangedEventArgs("Title"));
                changed(this, new PropertyChangedEventArgs("CountLabel"));
                changed(this, new PropertyChangedEventArgs("Badge"));
            }
        }
    }
    internal sealed class TaskGroupUnread
    {
        private readonly WorkReadReceipts receipts;
        internal TaskGroupUnread(WorkReadReceipts receipts) { this.receipts = receipts; }
        internal string[] Unread(string work, IEnumerable<GroupPost> posts, IEnumerable<RequestItem> requests, IEnumerable<ConversationMessage> timeline)
        {
            return UnreadByReply(work, posts, requests, timeline).Keys.Select(ReceiptKey).ToArray();
        }
        internal static string ReceiptKey(string id) { return "group-reply:" + id; }
        internal Dictionary<string, string> UnreadByReply(string work, IEnumerable<GroupPost> posts, IEnumerable<RequestItem> requests, IEnumerable<ConversationMessage> timeline)
        {
            var seen = receipts.Read(work);
            return GroupReplyMatch.Find(work, posts, requests, timeline)
                .Where(match => receipts.IsAfterBaseline(match.Reply))
                .Select(match => new { match.Reply.Id, Member = match.Delivery.Key })
                .Where(r => !seen.Contains(ReceiptKey(r.Id))).GroupBy(r => r.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Member, StringComparer.Ordinal);
        }
        internal void Mark(string work, IEnumerable<string> ids) { receipts.Mark(work, ids); }
    }
}
