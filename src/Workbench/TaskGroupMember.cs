using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DailyWorkDesk
{
    // Labels are presentation only. Every action uses the task's stable delivery key.
    internal sealed class TaskGroupMember
    {
        internal string Key, Provider, Name, Binding, Role;
        internal bool Named, Available;
        internal bool IsMonitor;
        internal bool IsAdministrator { get { return Provider == TaskGroupAudience.Admin && Key == Provider; } }
        internal bool IsRole { get { return Key != Provider; } }
        internal string Detail
        {
            get {
                if (!Available) return "绑定已变化，请在「管理成员」确认";
                if (IsMonitor) return "群监控 · " + Provider + (IsAdministrator ? " · 管理员" : "");
                if (IsRole) return Provider + " · " + (Role ?? "独立绑定对话");
                if (IsAdministrator) return "群管理员 · 自动同步群消息，明确交办才回复";
                return Provider + " · 本任务专属对话";
            }
        }

        internal static string Caption(string title, string provider, string name)
        {
            if (!String.IsNullOrWhiteSpace(name) && !String.Equals(name,provider,StringComparison.OrdinalIgnoreCase))
                return name;
            return String.IsNullOrWhiteSpace(title) ? provider : title.Trim() + "-" + provider;
        }

        internal static string Caption(string title, GroupDelivery delivery)
        {
            return Caption(title, delivery.Member, delivery.BotName);
        }

        internal static List<TaskGroupMember> ListFor(string work, string title, WorkBotRoster roster, Func<string,string> resolve)
        {
            var result = new List<TaskGroupMember>();
            if (work == null || roster == null) return result;
            if (roster.WorkId != work) throw new InvalidDataException("群聊与成员清单不匹配。");
            foreach (var bot in roster.Individuals.Where(b => b.Joined))
                result.Add(new TaskGroupMember { Key = bot.Key, Provider = bot.Member, Name = bot.Name,
                    Binding = bot.BindingKey, Role = bot.Role, Named = true, Available = true });

            foreach (var provider in WorkGroupLedger.Members)
            {
                var bot = roster.Find(provider);
                bool joined = bot != null && !bot.LegacyAlias && bot.Joined;
                string binding = WorkBotRoster.Fingerprint(work, provider, resolve(provider));
                if (binding == null && !joined) continue;
                var name = joined ? bot.Name : null;
                result.Add(new TaskGroupMember {
                    Key = provider, Provider = provider, Name = Caption(title, provider, name),
                    Named = joined && !String.Equals(name, provider, StringComparison.OrdinalIgnoreCase),
                    Binding = binding, Available = binding != null && (!joined || bot.BindingKey == binding)
                });
            }
            var names = new HashSet<string>(result.Where(m => m.Named).Select(m => m.Name),StringComparer.OrdinalIgnoreCase);
            foreach (var member in result.Where(m => !m.Named))
            {
                string caption = member.Name;
                for (int i=1; !names.Add(member.Name); i++)
                    member.Name = caption + (i == 1 ? "（主对话）" : "（主对话 " + i + "）");
            }
            // Saving a bot appends its record. Put the latest addition in view even in a short sidebar.
            return result.OrderByDescending(m => m.Named ? Array.FindIndex(roster.Bots,b => b.Key == m.Key) : -1).ToList();
        }

        internal static void CheckTargets(IEnumerable<TaskGroupMember> shown, GroupPost post)
        {
            foreach (var row in post.Deliveries)
            {
                var member = shown.SingleOrDefault(m => m.Key == row.Key);
                if (member == null || !member.Available || member.Binding != WorkBotRoster.Fingerprint(post.WorkId, row.Key, row.Target))
                    throw new InvalidDataException("群成员绑定发生变化，请重新选择收件人。");
            }
        }

        internal static IEnumerable<TaskGroupMember> Match(IEnumerable<TaskGroupMember> members, string query)
        {
            return members.Where(m => m.Available && (m.Name.IndexOf(query,StringComparison.OrdinalIgnoreCase) >= 0 ||
                    m.Provider.IndexOf(query,StringComparison.OrdinalIgnoreCase) >= 0))
                .OrderByDescending(m => m.Name.Equals(query,StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(m => m.Provider.Equals(query,StringComparison.OrdinalIgnoreCase) && !m.IsRole)
                .ThenByDescending(m => m.Name.StartsWith(query,StringComparison.OrdinalIgnoreCase));
        }
    }
}
