using System;
using System.IO;
using System.Linq;

namespace DailyWorkDesk
{
    // Only this precise refusal is safe to handle before a judgment has been submitted.
    internal sealed class MonitorWriterBusy : IOException
    {
        internal MonitorWriterBusy() : base("本群监控会话正被占用。将等待释放，可在群监控设置中允许临时只读判断。") {}
    }

    internal static class MonitorSessionPolicy
    {
        internal static bool SameScope(MonitorGrant current,MonitorGrant next)
        {
            return current!=null && current.Enabled && current.WorkId==next.WorkId && current.Host.Matches(next.Host) &&
                current.Group==next.Group && current.FollowupMinutes==next.FollowupMinutes &&
                (current.Instructions ?? "")==next.Instructions && (current.Keywords ?? "")==next.Keywords &&
                current.Watches.Length==next.Watches.Length && current.Members.Length==next.Members.Length &&
                next.Watches.All(w=>current.Watches.Any(p=>p.Source.Matches(w.Source))) &&
                next.Members.All(m=>current.Members.Any(p=>p.Matches(m)));
        }

        internal static bool WriterConflict(string method,string thread,object code,string message)
        {
            Guid id;
            return method=="thread/resume" && Guid.TryParseExact(thread,"D",out id) && id!=Guid.Empty &&
                Equals(code,-32600) && String.Equals(message,"thread "+thread+" already has an active writer",
                    StringComparison.OrdinalIgnoreCase);
        }

        internal static bool CanStartTemporary(MonitorJob job)
        {
            return job.AllowTemporaryWhenBusy && job.TemporaryThreadId==null && job.NativeAnswer==null &&
                !job.Review.Staged && job.Review.Ticket==null && job.Host.Key==MonitorProfile.Key;
        }

        internal static bool Separate(string id,string original)
        {
            Guid temp,primary;
            return Guid.TryParseExact(id,"D",out temp) && temp!=Guid.Empty &&
                Guid.TryParseExact(original,"D",out primary) && primary!=Guid.Empty && primary!=temp;
        }

        internal static void Reserve(MonitorProfile profile,MonitorGrant current,MonitorJob job,string temporaryId)
        {
            if(job.Review.Staged || job.Review.Ticket!=null || job.NativeAnswer!=null || job.TemporaryThreadId!=null ||
                current.Id!=job.Grant || current.WorkId!=job.WorkId || profile.WorkId!=job.WorkId || !current.Enabled ||
                !job.Host.Matches(current.Host) || !job.Host.Matches(profile.Member()) ||
                (temporaryId!=null && (!CanStartTemporary(job) || !current.AllowTemporaryWhenBusy ||
                    !Separate(temporaryId,profile.ThreadId))))
                throw new InvalidDataException("判断已登记或本群临时授权已变化，未提交新判断。");
            job.RequestedModel=profile.Model;
            job.RequestedEffort=profile.Effort;
            job.TemporaryThreadId=temporaryId;
            job.Review.Staged=true;
            job.Review.State="已登记";
        }

        internal static string Digest(MonitorJob job)
        {
            var ordinary=GroupMonitorPolicy.Hash(job.WorkId,job.Grant,job.ReviewId,job.Prompt);
            return job.TemporaryThreadId==null ? ordinary :
                GroupMonitorPolicy.Hash(ordinary,job.Host.Target,job.TemporaryThreadId);
        }

        internal static bool Matches(MonitorProfile profile,MonitorJob job)
        {
            var answer=job.NativeAnswer;
            return profile!=null && profile.WorkId==job.WorkId && job.Host.Matches(profile.Member()) &&
                job.Review.Staged && answer!=null && !String.IsNullOrWhiteSpace(answer.TurnId) &&
                (job.TemporaryThreadId==null || (job.AllowTemporaryWhenBusy &&
                    Separate(job.TemporaryThreadId,profile.ThreadId))) &&
                answer.ThreadId==(job.TemporaryThreadId ?? profile.ThreadId) &&
                answer.TurnId==job.Review.Ticket && answer.Model==job.RequestedModel &&
                answer.Effort==job.RequestedEffort && answer.PromptDigest==Digest(job);
        }
    }
}
