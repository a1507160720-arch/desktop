using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    // Only the bounded source turn needed for a decision is retained locally.
    // Serialize per work across the desktop, the collector and command-line clients.
    internal sealed partial class GroupMonitorInbox
    {
        private readonly string root;
        internal GroupMonitorInbox(string data) { root=Path.Combine(data,GroupMonitorPolicy.Folder); }

        private string GrantPath(string work)
        {
            if (!GroupMonitorPolicy.WorkKey.IsMatch(work ?? "")) throw new InvalidDataException("无效的群监控工作编号。");
            return Path.Combine(root,work+".json");
        }
        private string OrderPath(string work,string post)
        {
            GroupMonitorPolicy.Ticket(work,post,"Codex");
            return Path.Combine(root,"orders",work,post+".json");
        }
        internal IEnumerable<string> WorkIds()
        {
            return Directory.Exists(root) ? Directory.GetFiles(root,"*.json").Select(Path.GetFileNameWithoutExtension)
                .Where(w=>GroupMonitorPolicy.WorkKey.IsMatch(w)) : Enumerable.Empty<string>();
        }
        internal static T Locked<T>(string work,Func<T> operation)
        {
            if (!GroupMonitorPolicy.WorkKey.IsMatch(work ?? "")) throw new InvalidDataException("工作编号无效。");
            using (var gate=new Mutex(false,@"Local\DailyWorkDesk.GroupMonitor."+DispatchQueue.DotHash(work)))
            {
                try { if (!gate.WaitOne(TimeSpan.FromSeconds(8))) throw new IOException("本工作正在更新群监控记录，请稍后核对。"); }
                catch (AbandonedMutexException) { }
                try { return operation(); }
                finally { gate.ReleaseMutex(); }
            }
        }
        private static T WithSharingRetry<T>(Func<T> io)
        {
            for(int i=0;;i++)
            {
                try { return io(); }
                catch(IOException error)
                {
                    if(!GroupMonitorPolicy.SharingConflict(error) || i>=GroupMonitorPolicy.SharingWaitMs.Length) throw;
                    Thread.Sleep(GroupMonitorPolicy.SharingWaitMs[i]);
                }
            }
        }
        private static T Read<T>(string path) where T:class
        {
            try
            {
                return WithSharingRetry(()=>{
                    using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                    using(var reader=new StreamReader(stream,Encoding.UTF8))
                        return new JavaScriptSerializer { MaxJsonLength=8000000 }.Deserialize<T>(reader.ReadToEnd());
                });
            }
            catch(FileNotFoundException) { return null; }
            catch(DirectoryNotFoundException) { return null; }
        }
        private static void Save(string path,object row)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllText(temp,new JavaScriptSerializer { MaxJsonLength=8000000 }.Serialize(row),new UTF8Encoding(false));
                WithSharingRetry(()=>{
                    if (File.Exists(path)) File.Replace(temp,path,null);
                    else File.Move(temp,path);
                    return true;
                });
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        internal MonitorGrant Grant(string work)
        {
            var row=Read<MonitorGrant>(GrantPath(work));
            if (row==null) return null;
            if (row.WorkId!=work || !GroupMonitorPolicy.PostKey.IsMatch(row.Id ?? "") || row.Host==null || !row.Host.Eligible ||
                row.Watches==null || row.Members==null || row.Active==null || row.FollowupMinutes<1 || row.FollowupMinutes>120)
                throw new InvalidDataException("群监控设置无效，请核对。");
            return row;
        }
        internal MonitorJob Job(string work,string post)
        {
            var row=Read<MonitorJob>(OrderPath(work,post));
            if (row!=null && (row.WorkId!=work || row.Post!=post || row.Evidence==null ||
                GroupMonitorPolicy.Id(work,row.Evidence.Target,row.Evidence.Question)!=post ||
                row.Host==null || !row.Host.Eligible || row.Review==null || !row.Host.Matches(row.Review.Member)))
                throw new InvalidDataException("群监控记录与来源不一致。");
            return row;
        }
        internal void Save(MonitorGrant row) { Save(GrantPath(row.WorkId),row); }
        internal void Save(MonitorJob row) { Save(OrderPath(row.WorkId,row.Post),row); }
    }
}
