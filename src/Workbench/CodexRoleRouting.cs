using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;

namespace DailyWorkDesk
{
    internal sealed partial class Coordination
    {
        internal const string RolePrefix = SharedConversation.Envelope + "\n工作台群聊 · Codex bot / ";

        internal static bool RoleTicket(CoordinationTicket ticket)
        {
            return ticket.Request != null && (ticket.Request.SharedWorkContext ?? "").StartsWith(RolePrefix,StringComparison.Ordinal);
        }

        internal static string RoleContext(GroupDelivery row)
        {
            return RolePrefix + row.BotId + "\n队友名称：" + row.BotName + "\n本轮角色职责：" + row.BotRole;
        }

        internal void CheckRoleThread(string workId,string thread)
        {
            var route = Route();
            var receiver = CodexDotDesktopWorker.Read(work);
            if (route == null || new GroupMonitorInbox(work.DirectoryPath).Reserved(thread) || new SharedConversation(work,this,new DispatchQueue(work)).ActiveMonitorThreads().Contains(thread,StringComparer.OrdinalIgnoreCase) ||
                String.Equals(thread,route.ThreadId,StringComparison.OrdinalIgnoreCase) ||
                (receiver != null && String.Equals(thread,receiver.ThreadId,StringComparison.OrdinalIgnoreCase)) ||
                (route.WorkRoutes != null && route.WorkRoutes.Values.Any(b => b != null &&
                    String.Equals(b.CodexThreadId,thread,StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("该对话已用作工作主对话、核查对话或唤醒助手，请选择独立的 Codex 对话。");
        }

        internal List<RoleThread> AvailableRoleThreads(string workId, string exceptKey)
        {
            var route = Route();
            var bots = new WorkBots(work.DirectoryPath,null);
            var current = bots.Read(workId).Find(exceptKey);
            var threads = CodexDirectDelivery.ListRoleThreads(route,Path.GetDirectoryName(work.DirectoryPath),
                current == null ? null : current.ThreadId);
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { route.ThreadId };
            var receiver = CodexDotDesktopWorker.Read(work);
            if (receiver != null) reserved.Add(receiver.ThreadId);
            reserved.UnionWith(new GroupMonitorInbox(work.DirectoryPath).Profiles().Select(p=>p.ThreadId));
            reserved.UnionWith(new SharedConversation(work,this,new DispatchQueue(work)).ActiveMonitorThreads());
            if (route.WorkRoutes != null) foreach (var r in route.WorkRoutes.Values) if (r != null) reserved.Add(r.CodexThreadId);
            foreach (var item in work.Read(WorkStore.Now.Date).Work)
                foreach (var bot in bots.Read(item.WorkId).Roles)
                    if (workId != item.WorkId || bot.Key != exceptKey) reserved.Add(bot.ThreadId);
            return threads.Where(t => !reserved.Contains(t.Id)).ToList();
        }

        private CoordinationRoute RoleRoute(string workId, string key, string expected)
        {
            var bot = new WorkBots(work.DirectoryPath,null).Read(workId).Find(key);
            if (bot == null || bot.Id == null || bot.Member != "Codex" || !bot.Joined || bot.Target != expected) return null;
            CheckRoleThread(workId,bot.ThreadId);
            return new CoordinationRoute { ThreadId = bot.ThreadId, ThreadTitle = bot.ThreadTitle ?? bot.Name, CodexExe = Route().CodexExe };
        }

        internal CoordinationRoute RouteForTicket(CoordinationTicket ticket)
        {
            if(GroupMonitorPolicy.IsDecision(ticket)) return null;
            if (GroupMonitorPolicy.IsAssignment(ticket))
            {
                if(!ticket.IsAssistant || ticket.Request.WorkId!=ticket.OwnerWorkId) return null;
                if(AwaitingAcceptance(ticket.Latest.Status) && !GroupMonitor.MayDeliver(work,ticket)) return null;
                if(!RoleTicket(ticket))
                {
                    var route=CodexRouteFor(ticket.OwnerWorkId);
                    return route!=null && route.ThreadId==ticket.ThreadId ? route : null;
                }
            }
            if (!RoleTicket(ticket)) return CodexRouteFor(ticket.OwnerWorkId);
            if (!ticket.IsAssistant || ticket.Request.WorkId != ticket.OwnerWorkId) return null;
            string id = ticket.Request.SharedWorkContext.Substring(RolePrefix.Length).Split('\n')[0];
            return RoleRoute(ticket.OwnerWorkId,"bot-" + id,"codex://threads/" + ticket.ThreadId);
        }

        internal CoordinationTicket RegisterRole(GroupPost post, GroupDelivery row, string title, IList<RequestFileDraft> files)
        {
            var route = RoleRoute(post.WorkId,row.Key,row.Target);
            if (route == null) throw new InvalidDataException("队友已退出或更换了对话，未发送。");
            var bot = new WorkBots(work.DirectoryPath,null).Read(post.WorkId).Find(row.Key);
            if (bot == null || bot.Role != row.BotRole || bot.Name != row.BotName || bot.Target != row.Target || !bot.Joined)
                throw new InvalidDataException("角色已变化，请核对后再发送。");
            return SaveTicket(route,post.WorkId,post.WorkId,post.WorkId,title,post.Body,files,sharedWorkContext:RoleContext(row));
        }
    }
}
