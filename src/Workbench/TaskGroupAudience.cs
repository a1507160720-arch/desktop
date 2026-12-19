using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DailyWorkDesk
{
    // Only for messages sent by a person from a group. Direct tickets and workflow steps
    // retain their original grants and explicit destinations.
    internal static class TaskGroupAudience
    {
        internal const string Admin = "Dot";

        internal static bool Ready(IEnumerable<TaskGroupMember> members)
        {
            var admins = members.Where(m => m.Provider == Admin).Take(2).ToList();
            return admins.Count == 1 && admins[0].IsAdministrator && admins[0].Available;
        }

        internal static string[] Recipients(IList<TaskGroupMember> members, IEnumerable<string> selected)
        {
            if (!Ready(members)) throw new InvalidDataException("群管理员绑定不可用，请先检查本群成员。");
            var keys = selected.Concat(new[] { Admin }).Distinct(StringComparer.Ordinal).ToArray();
            if (keys.Any(k => members.Count(m => m.Available && m.Key == k) != 1))
                throw new InvalidDataException("收件人已变化，请重新核对本群成员。");
            return keys;
        }

        internal static bool CanSend(GroupHandoffPreview quote, bool hasRecipients)
        {
            if (quote == null) return true;
            if (quote.AdminReview) return !hasRecipients;
            // A single quote may go straight to the administrator. A review round
            // still needs the next reviewer explicitly selected.
            return hasRecipients || quote.OtherReplies.Length == 0;
        }

        internal static string[] ForDraft(IList<TaskGroupMember> members, string[] selected, GroupHandoffPreview quote)
        {
            if (!CanSend(quote,selected.Length!=0))
                throw new InvalidDataException(quote.AdminReview ? "本次仅交给 Dot 核对，请移除其他成员。" : "互评需要选择下一轮成员。");
            return Recipients(members,selected);
        }

        internal static bool HasRegistration(GroupPost post)
        {
            // A preallocated ticket by itself is not proof of registration.
            return post.Deliveries.Any(d => d != null && !String.IsNullOrWhiteSpace(d.Ticket) &&
                (d.State ?? "").StartsWith("已登记",StringComparison.Ordinal));
        }

        internal static bool IsParallel(GroupPost post)
        {
            return post.Deliveries.Count(d => d != null && d.Member != Admin) > 1;
        }

        internal static string Summary(string title, GroupPost post)
        {
            var names = post.Deliveries.Where(d => d.Member != Admin).Select(d => TaskGroupMember.Caption(title,d)).ToArray();
            if (names.Length != 0) return String.Join(" / ", names);
            return post.Deliveries.Any(d => d.Member == Admin) ? "Dot 管理员" : "收件人待核对";
        }
    }

    internal static class GroupFeedWindow
    {
        internal const int Recent = 100;

        // Keep the recent feed bounded. A single requested source outside it can be pinned
        // without rendering thousands of unrelated messages or losing review roots.
        internal static List<GroupPost> Select(List<GroupPost> history, string source)
        {
            var recent = history.Skip(Math.Max(0,history.Count - Recent)).ToList();
            var ids = new HashSet<string>(recent.Select(p => p.Id),StringComparer.Ordinal);
            if (!String.IsNullOrEmpty(source)) ids.Add(source);
            foreach (var p in history.Where(p => ids.Contains(p.Id) && p.LoopRootPostId != null))
                ids.Add(p.LoopRootPostId);
            return history.Where(p => ids.Contains(p.Id)).ToList();
        }
    }
}
