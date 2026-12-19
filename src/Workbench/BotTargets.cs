using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal interface IBotTargetPolicy
    {
        // Called under the same binding lock as primary-route changes. Throws on an unavailable or occupied target.
        void Check(string workId, WorkBot bot);
    }

    // Independent conversations never replace the work's primary routes or inherit their automation.
    internal sealed class BotTargets : IBotTargetPolicy
    {
        private readonly WorkStore store;
        private readonly Coordination coordination;
        private readonly WorkBots bots;

        internal BotTargets(WorkStore store, Coordination coordination)
        {
            this.store = store;
            this.coordination = coordination;
            bots = new WorkBots(store.DirectoryPath,null);
        }

        internal static bool Supports(string provider)
        {
            return provider == "Gemini" || provider == "DeepSeek" || provider == "WorkBuddy";
        }

        internal static string Normalize(string provider, string input)
        {
            if (!Supports(provider)) throw new InvalidDataException("该成员类型不支持绑定独立对话。");
            var value = (input ?? "").Trim();
            if (value.Length == 0 || value.Length > 512 || value.Any(Char.IsControl))
                throw new InvalidDataException("请填写已有对话的链接或编号。");
            if (provider == "WorkBuddy") return WorkBindings.NormalizeWorkBuddy(value);
            try { return WorkBindings.NormalizeWebUrl(provider,value); }
            catch (InvalidDataException) { throw new InvalidDataException("请粘贴 " + provider + " 的原对话链接，去掉查询参数和锚点。"); }
        }

        internal static bool Same(string left, string right)
        {
            return String.Equals(left,right,StringComparison.OrdinalIgnoreCase);
        }

        private static bool UsedByPrimary(CoordinationRoute route, string provider, string target)
        {
            if (route == null) throw new InvalidDataException("工作绑定不可用，无法核对独立对话。");
            if (route.WorkRoutes == null) return false;
            foreach (var row in route.WorkRoutes.Values.Where(r => r != null))
            {
                string value = provider == "WorkBuddy" ? row.WorkBuddy : provider == "Gemini" ? row.Gemini : row.DeepSeek;
                if (String.IsNullOrWhiteSpace(value)) continue;
                string normalized;
                try { normalized = Normalize(provider,value); }
                catch (InvalidDataException) { continue; } // Same exclusion as Coordination.RequireUniqueContact.
                if (Same(normalized,target)) return true;
            }
            return false;
        }

        internal static void CheckUnclaimed(string data, string provider, string target, string work, string key)
        {
            var folder = Path.Combine(data,"task-bots-v1");
            if (!Directory.Exists(folder)) return;
            var read = new WorkBots(data,null);
            foreach (var file in Directory.EnumerateFiles(folder,"bots-*.json"))
            {
                string owner = Path.GetFileNameWithoutExtension(file).Substring(5);
                if (read.Read(owner).Conversations.Any(b => b.Member == provider && (owner != work || b.Key != key) &&
                    Same(b.Target,target)))
                    throw new InvalidDataException("该对话已绑定其他 bot，请选择另一条对话。");
            }
        }

        public void Check(string workId, WorkBot bot)
        {
            if (bot.Id == null || Normalize(bot.Member,bot.Target) != bot.Target ||
                UsedByPrimary(coordination.Route(),bot.Member,bot.Target))
                throw new InvalidDataException("该对话已用作工作主对话，请选择另一条对话。");
            CheckUnclaimed(store.DirectoryPath,bot.Member,bot.Target,workId,bot.Key);
            if (bot.Member == "WorkBuddy" && !store.IsDemo && !new WorkBuddyHistory(store).MatchesCodexFolder(workId,bot.Target))
                throw new InvalidDataException("请选用与该工作 Codex 目录一致的本机 WorkBuddy 对话。");
        }

        internal IEnumerable<WorkBot> Joined(string workId, string provider)
        {
            if (!Supports(provider)) yield break;
            var joined = bots.Read(workId).Conversations.Where(b => b.Member == provider && b.Joined).ToArray();
            if (joined.Length == 0) yield break;
            var route = coordination.Route();
            foreach (var bot in joined)
                if (!UsedByPrimary(route,provider,bot.Target)) yield return bot;
        }

        internal WorkBot Find(string workId, string provider, string target)
        {
            return target == null ? null : Joined(workId,provider).SingleOrDefault(b => b.Target == target);
        }

        // Each secondary ticket has a write-once pointer to its post. Existing queue logs stay readable by older builds.
        private string Pointer(string ticket)
        {
            if (!Regex.IsMatch(ticket ?? "",@"\Awork-[0-9a-f]{32}\z")) throw new InvalidDataException("群聊工单编号无效。");
            return Path.Combine(store.DirectoryPath,"task-bots-v1","deliveries",ticket+".post");
        }

        internal bool HasPointer(string ticket)
        {
            return Regex.IsMatch(ticket ?? "",@"\Awork-[0-9a-f]{32}\z") && File.Exists(Pointer(ticket));
        }

        private string ReadPointer(string ticket)
        {
            if (!Regex.IsMatch(ticket ?? "",@"\Awork-[0-9a-f]{32}\z")) return null;
            try { return File.ReadAllText(Pointer(ticket),Encoding.UTF8); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private GroupDelivery VerifiedDelivery(string workId, string postId, string ticket, string provider, string target)
        {
            var post = new WorkGroupLedger(store.DirectoryPath).FindPost(workId,postId);
            if (post == null) return null;
            var row = post.Deliveries.SingleOrDefault(d => d.Ticket == ticket);
            if (row == null || row.BotId == null || row.Member != provider || row.Target != target ||
                WorkGroupLedger.QueueKey(post,row) != ticket) return null;
            var live = Find(workId,provider,target);
            return live != null && live.Id == row.BotId ? row : null;
        }

        internal bool Matches(RequestItem request, string primary)
        {
            if (request == null || request.Target == null || !Supports(request.Destination)) return false;
            var post = ReadPointer(request.Id);
            if (post == null) return primary != null && request.Target == primary;
            return VerifiedDelivery(request.WorkId,post,request.Id,request.Destination,request.Target) != null;
        }

        internal string Register(DispatchQueue dispatch, GroupPost post, GroupDelivery row, string title, IList<RequestFileDraft> files)
        {
            string result = null;
            WorkBots.WithBindingLock(() => {
                var provider = row.Member;
                if (!Supports(provider) || row.Ticket != WorkGroupLedger.QueueKey(post,row))
                    throw new InvalidDataException("该工单与独立对话不匹配。");
                var saved = VerifiedDelivery(post.WorkId,post.Id,row.Ticket,provider,row.Target);
                if (saved == null || saved.BotId != row.BotId ||
                    new WorkGroupLedger(store.DirectoryPath).ReadPost(post.WorkId,post.Id).Body != post.Body)
                    throw new InvalidDataException("原帖、收件人或对话已变化，未发送。");
                Check(post.WorkId,bots.Read(post.WorkId).Find(row.Key));
                var file = Pointer(row.Ticket);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                if (ReadPointer(row.Ticket) == null)
                {
                    using (var output = new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {
                        var text = Encoding.UTF8.GetBytes(post.Id);
                        output.Write(text,0,text.Length);
                        output.Flush(true);
                    }
                }
                if (ReadPointer(row.Ticket) != post.Id) throw new InvalidDataException("群聊工单已属于另一条原帖。");
                result = dispatch.Publish(provider,row.Target,title,post.Body,post.WorkId,files,
                    attachmentShareUrl: provider != "WorkBuddy" && files.Count > 0 ? row.Target : null,
                    sharedWorkContext: provider == "DeepSeek" ? SharedConversation.BodyOnlyContext(null,null) : null,
                    geminiDirect: provider == "Gemini", groupKey: row.Ticket).Id;
            });
            return result;
        }
    }
}
