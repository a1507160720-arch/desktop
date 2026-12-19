using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal interface ICodexRoleFactory
    {
        RoleThread Prepare(string workId, string name, RoleThread pending, Action<RoleThread> remember);
    }

    internal sealed partial class Coordination : ICodexRoleFactory
    {
        public RoleThread Prepare(string workId, string name, RoleThread pending, Action<RoleThread> remember)
        {
            if (work.IsDemo) throw new InvalidOperationException("演示工作无法新建实际对话。");
            var item = new SharedConversation(work,this,new DispatchQueue(work)).Work(workId);
            var route = Route();
            var binding = WorkBindings.BindingFor(route,workId);
            string primary = binding == null ? null : binding.CodexThreadId;
            var title = pending != null ? pending.NativeTitle :
                SharedConversation.Abbreviate(Regex.Replace(item.Title,@"\s+"," ").Trim(),60) + " · " + name;
            if (pending != null)
            {
                CheckRoleThread(workId,pending.Id);
                WorkBots.CheckAvailable(work.DirectoryPath,pending.Id,null,null);
            }
            return CodexDirectDelivery.ProvisionThread(route,Path.GetDirectoryName(work.DirectoryPath),primary,
                title,pending == null ? null : pending.Id,id => remember(new RoleThread { Id=id,NativeTitle=title,Title=title }));
        }
    }

    internal sealed partial class WorkBots
    {
        // Only this name is reserved during native I/O. Other works can continue saving bindings.
        public WorkBot CreateRole(WorkBotRoster current,string name,bool joined,string role,ICodexRoleFactory factory)
        {
            name=(name ?? "").Trim();
            role=(role ?? "").Trim();
            if (factory == null || checkThread == null) throw new InvalidOperationException("缺少 Codex 对话服务。");
            ValidateRole(name,role);
            ValidateName("Codex",name,new HashSet<string>(current.Visible.Select(b => b.Name),StringComparer.OrdinalIgnoreCase));
            string workId=current.WorkId;
            string key=WorkBotRoster.Fingerprint(workId,"create",name.ToUpperInvariant());
            Directory.CreateDirectory(folder);
            string path=Path.Combine(folder,"creating-"+key+".json");
            using (var gate=new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None,4096,FileOptions.DeleteOnClose))
            {
                CheckRevision(current,Read(workId));
                var serializer=new JavaScriptSerializer();
                RoleThread pending=null;
                if (File.Exists(path))
                {
                    pending=serializer.Deserialize<RoleThread>(File.ReadAllText(path,Encoding.UTF8));
                    Guid parsed;
                    if (pending==null || !Guid.TryParseExact(pending.Id,"D",out parsed) || parsed==Guid.Empty ||
                        String.IsNullOrWhiteSpace(pending.NativeTitle)) throw new InvalidDataException("上次新建记录不完整，请核对后再操作。");
                }
                try
                {
                    var target=factory.Prepare(workId,name,pending,thread=>{
                        pending=thread;
                        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
                        try {
                            File.WriteAllText(temp,serializer.Serialize(thread),new UTF8Encoding(false));
                            File.Move(temp,path);
                        }
                        finally { if (File.Exists(temp)) File.Delete(temp); }
                    });
                    if (pending==null || target==null || pending.Id!=target.Id || pending.NativeTitle!=target.NativeTitle)
                        throw new InvalidDataException("创建回执不匹配，未绑定。");
                    SaveRole(current,null,name,joined,target.Id,role,target.NativeTitle);
                    var result=Read(workId).Roles.SingleOrDefault(b=>b.ThreadId==target.Id && b.Name==name);
                    if (result==null || result.Role!=role || result.Joined!=joined)
                        throw new InvalidDataException("绑定结果未能读回，请重新打开成员列表核对。");
                    File.Delete(path);
                    return result;
                }
                catch (Exception ex)
                {
                    if (pending==null) throw;
                    if (!File.Exists(path)) throw new IOException("请先核对新对话 "+pending.Id+"，未保存创建记录。"+ex.Message,ex);
                    throw new IOException("已记录对话 "+pending.Id+"。"+ex.Message+" 同名重试会先核对原对话。",ex);
                }
            }
        }
    }
}
