using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal static class GroupMonitorPolicy
    {
        internal const string Folder="group-monitors-v1", Group="group", Prefix="【本群监控】", Delivery="【群内分工】";
        internal const string Decide="等待监控判断", Sending="正在通知", Watching="等待成员回复", Review="需核对",
            Done="已收到回复", NoAction="无需通知", Cancelled="已停止", Ready="等待新交流";
        internal const string ContextPrefix=SharedConversation.Envelope+"\n群内监控 / ";
        internal const int InstructionLimit=500, BriefLimit=1500, ContextLimit=2800, DefaultMinutes=5;
        internal const int GroupWindow=80, DecisionLimit=12000;
        // Atomic monitor files can briefly be held by a Windows replace or an indexer.
        // This budget applies to local file operations only, never to a model or delivery request.
        internal static readonly int[] SharingWaitMs={30,70,150,300,450};
        internal static bool SharingConflict(IOException error)
        {
            int code=error.HResult & 0xffff;
            return code==32 || code==33;
        }
        internal static readonly TimeSpan EchoWindow=TimeSpan.FromHours(12);
        internal static readonly TimeSpan Interval=TimeSpan.FromSeconds(15);
        internal static readonly TimeSpan BaselineBudget=TimeSpan.FromSeconds(6);
        internal static readonly TimeSpan Fresh=TimeSpan.FromSeconds(90);
        internal static readonly TimeSpan RefreshAfter=TimeSpan.FromSeconds(45);
        internal static readonly Regex WorkKey=new Regex(@"\A[a-z0-9][a-z0-9._-]{0,119}\z");
        internal static readonly Regex PostKey=new Regex(@"\A[0-9a-f]{32}\z");
        private static readonly Regex Confirmation=new Regex(
            @"\A(?:(?:嗯|好|好的|可以|行|没问题|同意|确认|那)[，,。！! ]*)?(?:那|请|就|直接|就请|请直接|那就)?(?:(?:按|按照|照)(?:这版|你说的|这个版本|这一版|该版本|这个方案|你的方案|上述方案|刚才的方案|定稿)(?:来)?(?:改|修改|改稿|更新|执行|落实|来|做|办)|(?:这么|这样)(?:改|修改|改稿|执行|办|定了|做))(?:(?:正文|论文|文稿|初稿|论文初稿)(?:(?:和|与|及|、)(?:双栏)?网页)?)?(?:吧|即可)?[。！!]?\z");
        private static readonly Regex Withheld=new Regex(
            @"先别|暂不|先不|先不要|别再|不要|无需|不必|不用|停止|暂停|不需要|还没确认|别动|不允许|讨论一下|仅讨论|只讨论|如果|假如|假设|比如|举例|例如|能否|有没有|为什么|是什么意思|怎么理解|如何操作|[？?]|[“「『\""](?:按|就|请)|\x60\x60\x60|(?:^|\n)\s*>",RegexOptions.IgnoreCase);
        private static readonly Regex Candidate=new Regex(
            @"(?:审稿|查明|调查|验收|排查|定位|核查|比对|查清|对齐|验证|漏项|请继续|接着做|汇报|落实|进展|怎么还没|更新|修订|修改|完善|改稿|改写|重写|生成|制作|补全|整理|同步|合并|执行|交付|翻译|检查|校对|复核|审阅|发给我|给我发|导出|实施|落实|替换|优化|写入|调整|整合|重跑|修复|写进|汇总|修正|排版|校验|保存|归档|改一下|改好|帮我改|帮我写|并行|协同|协作|分别处理|分头处理|一起处理|一起完成|分工|多智能体|多模型|交给|安排|通知|指派|协调|转交|跟进|派给|让.{1,20}(?:做|负责|改|看|处理|复查|审核)|\b(?:update|revise|coordinate|delegate|implement|rewrite|publish|review|collaborate)\b)",RegexOptions.IgnoreCase);
        internal static bool MayMonitor(string provider)
        {
            return provider=="Codex" || provider=="WorkBuddy" || provider=="Dot";
        }
        internal static void Check(MonitorRoster roster,MonitorGrant g)
        {
            if(roster.WorkId!=g.WorkId || roster.Problem!=null) throw new InvalidDataException(roster.Problem ?? "所选群不匹配。");
            if(g.Host==null || g.Host.Key!=MonitorProfile.Key || !roster.Valid(g.Host))
                throw new InvalidDataException("请先为本群创建并核实独立 Codex 监控。");
            var sources=g.Watches.Select(w=>w.Source).ToArray();
            if(!g.Group && sources.Length==0) throw new InvalidDataException("至少选择一个监听来源。");
            foreach(var list in new[]{sources,g.Members})
            {
                if(list.Any(m=>!roster.Valid(m) || m.Key==g.Host.Key ||
                    String.Equals(m.Target,g.Host.Target,StringComparison.OrdinalIgnoreCase)) ||
                    list.Select(m=>m.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=list.Length)
                    throw new InvalidDataException("成员、职责或绑定已变化，或重复选择了同一对话。");
            }
            if(sources.Any(m=>!GroupMonitor.CanWatch(m))) throw new InvalidDataException("监听来源没有可核对的原对话。");
            if(g.FollowupMinutes<1 || g.FollowupMinutes>120 || g.Instructions.Length>InstructionLimit || g.Keywords.Length>InstructionLimit)
                throw new InvalidDataException("核对时间应在 1 到 120 分钟，关键词和规则各限 500 字。");
        }

        internal static bool Confirmed(string text)
        {
            if(String.IsNullOrWhiteSpace(text) || text.Length>GroupSendPolicy.BodyLimit) return false;
            string value=text.Trim();
            if(Confirmation.IsMatch(value)) return true;
            var parts=value.Split(new[]{'，',',','。','；',';','！','!','\n'},StringSplitOptions.RemoveEmptyEntries);
            return parts.Length!=0 && (Confirmation.IsMatch(parts[0].Trim()) || (parts.Length>1 &&
                Confirmation.IsMatch(parts[0].Trim()+"，"+parts[1].Trim())));
        }
        internal static string Normalize(string value)
        {
            return (value ?? "").Replace("\r\n","\n").Replace("\r","\n").Trim();
        }
        internal static bool EchoBody(string provider,string ticket,string native)
        {
            var body=Normalize(ticket);
            var input=Normalize(native);
            return body.Length!=0 && (body==input || (provider=="WorkBuddy" &&
                input.StartsWith(body+WorkBuddyDelivery.WorkflowSeparator,StringComparison.Ordinal)));
        }
        internal static bool Protocol(string value)
        {
            string s=(value ?? "").TrimStart();
            return s.StartsWith(Prefix,StringComparison.Ordinal) || s.StartsWith(Delivery,StringComparison.Ordinal) ||
                s.Contains("monitorDecisionId") || s.Contains("每日工作台「群监控判断」");
        }
        internal static bool SystemText(string value)
        {
            string s=(value ?? "").TrimStart();
            return String.IsNullOrWhiteSpace(s) || Protocol(s) || s.Contains(WorkBuddyDelivery.WorkflowSeparator.Trim()) ||
                s.Contains("[DWD-") || s.Contains("DWD-LINK-") || s.Contains("<codex_delegation>") ||
                s.StartsWith("每日工作台",StringComparison.Ordinal) || s.StartsWith("任务 · 每日工作台",StringComparison.Ordinal) ||
                s.Contains("--coord-read") || s.Contains("--conversation-monitor-") ||
                s.Contains("群监控判断编号");
        }

        // This filter only admits material to the chosen monitor. Routing and
        // task classification come exclusively from its matched native response.
        // A withdrawal is a directive at a clause boundary. A feature name in
        // the object of a different instruction must not cancel an earlier job.
        private static readonly Regex Cancellation=new Regex(
            @"(?:\A|[，,。！？!?;；：:\r\n])\s*(?:(?:嗯|好的?|麻烦|帮我|请|你|我们|我想|那就|还是|现在|暂时|先|就)\s*){0,4}"+
            @"(?:(?:刚才|刚刚|之前|上面|前面|上一|这|那)(?:的|说的)?(?:这|那)?(?:一)?(?:条|件事|项|步|次|个)?(?:任务|操作|请求|通知|修改|更新|指令)?\s*(?:(?:先|请|就|暂时|现在)\s*){0,2})?"+
            @"(?:(?:不用|不必|无需|别|不要|不需要|先不|暂不|不想|不)(?:再|继续|做|改|修改|润色|修订|调整|处理|发|更新|执行|通知|写|重写|动|保存|提交|跑|转交|交给|了)"+
            @"|先别|先不要|先等|等我|先按住|暂缓|说错|发错|算了|打住"+
            @"|(?:撤销|撤回|取消|暂停|作废|停止|收回|停一下|停下|停了|停)(?!(?:的)?(?:按钮|功能|操作流程|选项|设置|命令|报错|异常|流程|失败|不了|不生效|记录|问题|提示|错误))"+
            @"|(?:please\s+)?(?:stop|cancel|hold off|disregard|never mind)\b)",RegexOptions.IgnoreCase);
        private static readonly Regex Amendment=new Regex(
            @"\A(?:嗯|等一下|等等|不对|抱歉|对了)?[，,。！!\s]*(?:麻烦|请|那就|直接)?(?:改由|改给|改成|改为|改派|换成|更正|纠正|重新指派|先改为|还是让|以这(?:次|条|版)为准)|(?:刚才|刚刚|上面|上[一条个轮]|前面|此前|前一[个条轮])(?:的|那)?[^\r\n。！？]{0,36}(?:改成|改为|更正|替换|改派|换成|改由|改给|有误|搞错|有错)|(?:改由|改派给|还是让).{1,32}(?:执行|负责|处理|来做|修改)",RegexOptions.IgnoreCase);
        // An action can contain local limits on its own scope. Keep those requests
        // in the independent, advice-only path, without reviving an explicit withdrawal.
        private static readonly Regex LocalLimit=new Regex(
            @"\A[，,。！？!?;；：:\r\n]\s*(?:(?:请|也|本次|本轮)\s*){0,2}(?:不必|不用|不要|无需|不需要|不)" +
            @"(?:再|另行|另外|重复|额外|直接|自行|擅自|对外){0,3}(?:派单|转发|转交|转派|外发|互发|通知其他人|重新分工|(?:改动?|修改|编辑|更改|覆盖)(?:原稿|原文|原件|正文|原文件|原文档|论文|文档))" +
            @"(?=[\s，,。、；;：:！!（(]|$)");
        // A reference to an earlier request takes precedence over a local scope qualifier.
        private static readonly Regex EarlierReference=new Regex(
            @"刚才|刚刚|上面|上文|前面|前文|前一|之前|此前|先前|原先|上一|上条|上轮|上次|上个|那一|那条|那个|那份|上份|前条|前次|前个|前轮|旧(?:帖|任务|请求)|第[一二三四五六七八九十0-9]+(?:条|个任务|个请求)");
        private static readonly Regex RestrictRecipients=new Regex(
            @"(?:不必|不用|不要|无需|无须|不需要|不允许|禁止|严禁|不得|切勿|别|不能|不可|不准|不)" +
            @"(?:\s|请|另行|另外|重复|额外|直接|自行|擅自|私自|对外|再|给他人|自动|向外|新增|继续){0,6}" +
            @"(?:派单|分派|派发|增派|指派|改派|外派|分工|转发|转交|转派|委派|交办|外发|互发|通知|发送|联系|转给|召集|分配|唤醒|呼叫|调用|拉人|邀请)" +
            @"|(?:只|仅)(?:限|由|在本群|本帖|给建议|做判断|需判断|供参考)|\bdo not (?:delegate|forward|send|assign|notify)\b",
            RegexOptions.IgnoreCase);
        internal static bool NoDelegation(string text)
        {
            return RestrictRecipients.IsMatch(text ?? "");
        }
        // Classify only explicit citations of material in a separate sentence.
        // Strip the temporal prefix, never the rest of the sentence, so a second
        // reference to an earlier request always survives. Ambiguity is a veto.
        private static readonly Regex CitedPeriod=new Regex(
            @"(?:根据|依据|基于|参考|参照|结合|引自)\s*(?:本群|本组|群内|群里)?(?:上一|前一|上)(?:轮|次|版|份)"+
            @"(?=(?:(?!任务|工单|请求|指令|派单|转发|通知|安排|消息)[^，,。！？!?；;：:\r\n]){0,32}(?:意见|建议|反馈|评语|报告|文档|数据|结果|图表|稿件|附件|资料))");
        internal static bool ReferencesPriorRequest(string text)
        {
            if(!EarlierReference.IsMatch(text)) return false;
            foreach(var sentence in text.Split(new[]{'。','！','？','!','?','\r','\n'},StringSplitOptions.RemoveEmptyEntries))
            {
                if(!EarlierReference.IsMatch(sentence)) continue;
                if(Cancellation.IsMatch(sentence) || EarlierReference.IsMatch(CitedPeriod.Replace(sentence,""))) return true;
            }
            return false;
        }
        private static bool OnlyLocalLimits(string text)
        {
            var matches=Cancellation.Matches(text);
            if(matches.Count==0) return false;
            var lead=text.Split(new[]{'，',',','。','；',';','\n','（','('},2)[0];
            return Candidate.IsMatch(lead) && !Withheld.IsMatch(lead) &&
                !ReferencesPriorRequest(text) &&
                matches.Cast<Match>().All(m=>m.Index>0 && LocalLimit.IsMatch(text.Substring(m.Index)));
        }
        internal static bool ReplacesEarlier(string text)
        {
            if(SystemText(text)) return false;
            string trimmed=text.Trim();
            if(trimmed.StartsWith("“") || trimmed.StartsWith("「") || trimmed.StartsWith(">") || trimmed.StartsWith("\x60\x60\x60")) return false;
            return Amendment.IsMatch(trimmed) || (Cancellation.IsMatch(trimmed) && !OnlyLocalLimits(trimmed));
        }
        internal static bool Qualified(string value)
        {
            return Withheld.IsMatch(value.TrimEnd('？','?',' ','\r','\n')) || Cancellation.IsMatch(value) || NoDelegation(value);
        }
        internal static bool Consider(string value,string keywords)
        {
            if (SystemText(value) || (Cancellation.IsMatch(value) && !OnlyLocalLimits(value.Trim()))) return false;
            // A question mark alone does not revoke an explicit follow-up request.
            string text=value.Trim();
            if(text.StartsWith("是否",StringComparison.Ordinal)) return false;
            // A clearly requested action plus a caveat goes to advice only. A quoted example alone never does.
            if(Qualified(text))
            {
                var lead=text.Split(new[]{'，',',','。','；',';','\n','（','('},2)[0];
                if(Withheld.IsMatch(lead) || !Candidate.IsMatch(lead)) return false;
            }
            if(Confirmed(text)) return true;
            if (text.StartsWith("“") || text.StartsWith("「") || text.StartsWith("\"") || text.StartsWith("『")) return false;
            return Candidate.IsMatch(text) || (keywords ?? "").Split(new[]{',','，','\n','、'},StringSplitOptions.RemoveEmptyEntries)
                .Any(k=>k.Trim().Length>=2 && text.IndexOf(k.Trim(),StringComparison.OrdinalIgnoreCase)>=0);
        }
        internal static string Hash(params string[] values)
        {
            return DispatchQueue.DotHash(String.Concat(values.Select(v=>DispatchQueue.DotHash(v ?? ""))));
        }
        internal static string EmptyAnchor(string provider,string target)
        {
            return "empty:"+Hash(provider,target);
        }
        internal static string Id(string work,string target,string user)
        {
            return Hash("group-monitor-v1",work,target,user).Substring(0,32);
        }
        internal static string Ticket(string work,string post,string key)
        {
            if(!WorkKey.IsMatch(work ?? "") || !PostKey.IsMatch(post ?? "") ||
                (key!="Codex" && !IsBot(key))) throw new InvalidDataException("群监控投递身份无效。");
            return "work-"+Hash("group-monitor-ticket",work,post,key).Substring(0,32);
        }
        internal static bool IsBot(string key)
        {
            return key!=null && key.StartsWith("bot-",StringComparison.Ordinal) && PostKey.IsMatch(key.Substring(4));
        }
        internal static string Ticket(GroupPost post,GroupDelivery row)
        {
            return row.Member=="Codex" ? Ticket(post.WorkId,post.Id,row.Key) : WorkGroupLedger.QueueKey(post,row);
        }
        internal static string Context(GroupPost post,GroupDelivery row)
        {
            return (row.BotId==null ? ContextPrefix : Coordination.RoleContext(row)+"\n群内监控 / ")+post.Id;
        }
        internal static bool IsAssignment(CoordinationTicket t)
        {
            return t!=null && t.Request!=null && IsRequest(t.Request.WorkId,t.Id,t.Request.SharedWorkContext);
        }
        internal static bool IsDecision(CoordinationTicket t)
        {
            return t!=null && t.Request!=null && IsRequest(t.Request.WorkId,t.Id,t.Request.SharedWorkContext) &&
                (t.Request.Body ?? "").StartsWith(Prefix,StringComparison.Ordinal);
        }
        internal static bool IsRequest(string work,string key,string context)
        {
            if(!WorkKey.IsMatch(work ?? "") || String.IsNullOrEmpty(context) || context.Length<32) return false;
            string post=context.Substring(context.Length-32);
            if(!PostKey.IsMatch(post)) return false;
            if(context==ContextPrefix+post) return Ticket(work,post,"Codex")==key;
            if(!context.StartsWith(Coordination.RolePrefix,StringComparison.Ordinal) ||
                !context.EndsWith("\n群内监控 / "+post,StringComparison.Ordinal)) return false;
            string member="bot-"+context.Substring(Coordination.RolePrefix.Length).Split('\n')[0];
            return IsBot(member) && Ticket(work,post,member)==key;
        }
        internal static bool SourceBound(WorkStore store,SharedConversation chat,string work,MonitorMember source)
        {
            if(source==null || String.IsNullOrEmpty(source.Target) || store.IsDemo) return false;
            if(source.Provider!="Codex" || source.Key=="Codex") return chat.BoundTo(work,source.Provider,source.Target);
            var bot=new WorkBots(store.DirectoryPath,null).Read(work).Find(source.Key);
            if(bot==null || bot.Member!="Codex" || !bot.Joined || bot.Target!=source.Target || bot.Role!=source.Role ||
                bot.Name!=source.Name || bot.ThreadId==null) return false;
            new Coordination(store).CheckRoleThread(work,bot.ThreadId);
            return true;
        }
        internal static string Clip(string text,int limit)
        {
            text=text ?? "";
            return text.Length<=limit ? text : text.Substring(0,limit-5)+"（略）";
        }
    }

    internal sealed class MonitorMember
    {
        public string Key,Name,Provider,Role,Target;
        internal bool Web { get { return Provider=="Gemini" || Provider=="DeepSeek"; } }
        internal bool Eligible { get { return GroupMonitorPolicy.MayMonitor(Provider); } }
        internal bool Matches(MonitorMember m)
        {
            return m!=null && Key==m.Key && Name==m.Name && Provider==m.Provider && Role==m.Role && Target==m.Target;
        }
        internal GroupDelivery Route()
        {
            return new GroupDelivery { Member=Provider,BotId=Key==Provider ? null : Key.Substring(4),
                BotName=Name,BotRole=Role,Target=Target,State="登记中" };
        }
        internal string Caption { get { return Name==Provider ? Name : Name+" · "+Provider; } }
    }

    internal sealed class MonitorRoster
    {
        internal string WorkId,Title,Problem;
        internal MonitorMember[] Members;
        internal MonitorMember Monitor;
        internal MonitorMember Find(string key) { return Members.SingleOrDefault(m=>m.Key==key); }
        internal bool Valid(MonitorMember pinned)
        {
            return pinned!=null && pinned.Matches(pinned.Key==MonitorProfile.Key ? Monitor : Find(pinned.Key));
        }
    }
    internal sealed class MonitorWatch
    {
        public MonitorMember Source;
        public string Cursor,Note,CheckedAt;
    }
    internal sealed class MonitorGrant
    {
        public string WorkId,Id,EnabledAt,LastPost,Note,Instructions,Keywords;
        public string FollowupAt,FollowupNote;
        public string[] CheckedPosts,TrackedPosts;
        public int FollowupMinutes;
        public bool Enabled,Group,AllowTemporaryWhenBusy;
        public MonitorMember Host;
        public MonitorMember[] Members;
        public MonitorWatch[] Watches;
        public List<string> Active=new List<string>();
    }
    internal sealed class MonitorObservation
    {
        public string WorkId,Grant,Target,Provider,CheckedAt,Question,Previous,Answer,Response,Seal;
        public string[] Ids;
        // Earlier turns live only in the current native read. Persist just the selected turn.
        internal MonitorObservation[] Earlier;
        internal IEnumerable<MonitorObservation> Turns()
        {
            return (Earlier ?? new MonitorObservation[0]).Concat(new[]{this});
        }
        public bool Echo;
        public string NativeAt,UserText,PriorText,VersionText,CurrentReply;
    }
    internal sealed class MonitorJob
    {
        public string WorkId,Post,Grant,CreatedAt,State,Detail,CheckedAt,ReviewId,DecisionDigest,Reason,Prompt;
        public string UserText,PriorText,VersionText,CurrentReply,SourceName;
        public string[] Exclude,Files,PendingFiles;
        public MonitorObservation Evidence;
        public MonitorMember Host;
        public MonitorMember[] Candidates;
        public MonitorLeg Review;
        public MonitorLeg[] Tasks;
        public string RequestedModel,RequestedEffort,TemporaryThreadId;
        public MonitorAnswer NativeAnswer;
        public bool Group,Advisory,AllowTemporaryWhenBusy;
    }
    internal sealed class MonitorLeg
    {
        public MonitorMember Member;
        public string Ticket,Post,Brief,State,Detail;
        public bool Staged,Stopped;
    }
}
