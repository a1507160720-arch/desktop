using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Text;

namespace DailyWorkDesk
{
    internal sealed class RoleThread
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string NativeTitle { get; set; }
        public override string ToString() { return Title + "  ·  " + Id.Substring(0,8); }
    }

    internal sealed partial class CodexDirectDelivery
    {
        private static T WithRoleClient<T>(CoordinationRoute route, string directory, Func<CodexDirectDelivery,T> action)
        {
            if (route == null || !File.Exists(route.CodexExe)) throw new IOException("Codex 本机服务不可用。");
            try { return RunRoleClient(route,directory,action); }
            catch (Win32Exception ex) { throw new IOException("无法启动本机 Codex。",ex); }
            catch (AggregateException ex) { throw new IOException("读取本机 Codex 回执失败。",ex); }
        }

        private static T RunRoleClient<T>(CoordinationRoute route, string directory, Func<CodexDirectDelivery,T> action)
        {
            using (var child = Process.Start(new ProcessStartInfo(route.CodexExe,"app-server") {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 }))
            {
                child.ErrorDataReceived += delegate { };
                child.BeginErrorReadLine();
                try
                {
                    var client = new CodexDirectDelivery(child,32*1024*1024);
                    if (child.StandardInput.Encoding.GetPreamble().Length != 0) client.input.WriteLine();
                    if (client.Request("initialize",new { capabilities = new { experimentalApi = true }, clientInfo = new { name = "daily-workdesk-bots",version = "1" } },7000) == null)
                        throw new IOException("Codex 本机服务连接失败。");
                    client.Write(new { method = "initialized" });
                    return action(client);
                }
                finally
                {
                    try { child.StandardInput.Close(); }
                    catch (IOException) { /* The child may have closed the pipe first. */ }
                    if (!child.WaitForExit(3000)) {
                        try { child.Kill(); }
                        catch (InvalidOperationException) { if (!child.HasExited) throw; }
                    }
                }
            }
        }

        // An empty named thread can already be durable before it appears in thread/list.
        private object ReadRoleMetadata(string id)
        {
            var thread = Field(Request("thread/read",new { threadId=id, includeTurns=false },12000),"thread");
            if (!Equals(Field(thread,"id"),id) || !Equals(Field(thread,"ephemeral"),false) ||
                Field(thread,"parentThreadId") != null || Field(thread,"agentRole") != null) return null;
            string path = Field(thread,"path") as string;
            if (path != null && path.Replace('\\','/').IndexOf("/archived_sessions/",StringComparison.OrdinalIgnoreCase)>=0) return null;
            return thread;
        }

        internal static List<RoleThread> ListRoleThreads(CoordinationRoute route, string directory, string currentId = null)
        {
            return WithRoleClient(route,directory,client => {
                var rows = new List<RoleThread>();
                string cursor = null;
                var cursors = new HashSet<string>();
                var ids = new HashSet<string>();
                do
                {
                    var result = client.Request("thread/list",new { archived = false, currentAccountOnly = true, useStateDbOnly = true,
                        limit = 100, cursor, sortKey = "updated_at" },10000);
                    var data = Field(result,"data") as object[];
                    if (data == null) throw new IOException("Codex 对话列表未返回，请稍后重试。");
                    foreach (var row in data)
                    {
                        Guid id;
                        if (!Guid.TryParseExact(Field(row,"id") as string,"D",out id) || Field(row,"parentThreadId") != null ||
                            Field(row,"agentRole") != null || !ids.Add(id.ToString("D"))) continue;
                        string title = Field(row,"name") as string;
                        string nativeTitle = String.IsNullOrWhiteSpace(title) ? null : title;
                        if (String.IsNullOrWhiteSpace(title)) title = Field(row,"preview") as string;
                        rows.Add(new RoleThread { Id = id.ToString("D"), NativeTitle = nativeTitle, Title = String.IsNullOrWhiteSpace(title)
                            ? "未命名对话" : SharedConversation.Abbreviate(title.Replace('\n',' ').Replace('\r',' '),54) });
                    }
                    cursor = Field(result,"nextCursor") as string;
                    if (cursor != null && !cursors.Add(cursor)) throw new IOException("Codex 对话列表分页异常。");
                } while (!String.IsNullOrEmpty(cursor));
                if (currentId != null && !ids.Contains(currentId))
                {
                    var current = client.ReadRoleMetadata(currentId);
                    var title = Field(current,"name") as string;
                    if (current != null && !String.IsNullOrWhiteSpace(title))
                        rows.Insert(0,new RoleThread { Id=currentId,Title=title,NativeTitle=title });
                }
                return rows;
            });
        }

        internal static RoleThread ProvisionThread(CoordinationRoute route, string directory, string primary,
            string title, string pendingId, Action<string> remember)
        {
            var id = pendingId;
            if (id == null)
            {
                id = WithRoleClient(route,directory,client => {
                    var source = primary == null ? null : client.ReadRoleMetadata(primary);
                    string cwd = primary == null ? directory : Field(source,"cwd") as string;
                    if (String.IsNullOrWhiteSpace(cwd) || !Path.IsPathRooted(cwd) || !Directory.Exists(cwd))
                        throw new IOException("无法核对主对话的项目目录，尚未创建对话。请检查工作绑定。");
                    string projectId = Field(source,"projectId") as string;
                    var start = client.Request("thread/start",new { cwd, projectId, ephemeral=false },30000);
                    var thread = Field(start,"thread");
                    Guid created;
                    if (!Guid.TryParseExact(Field(thread,"id") as string,"D",out created) || created==Guid.Empty ||
                        created.ToString("D")==primary || !Equals(Field(thread,"ephemeral"),false) ||
                        Field(thread,"parentThreadId")!=null || Field(thread,"agentRole")!=null)
                        throw new IOException("Codex 未确认新对话编号，未绑定。请核对本机 Codex 状态。");
                    var key = created.ToString("D");
                    remember(key);
                    if (client.Request("thread/name/set",new {threadId=key,name=title},12000)==null)
                        throw new IOException("新对话命名未确认。");
                    return key;
                });
            }
            // A fresh client must be able to resolve the ID after the creator exits.
            return WithRoleClient(route,directory,client => {
                var thread = client.ReadRoleMetadata(id);
                if (thread == null) throw new IOException("无法独立读回新对话。");
                var name = Field(thread,"name") as string;
                if (pendingId != null && String.IsNullOrWhiteSpace(name)) {
                    if (client.Request("thread/name/set",new {threadId=id,name=title},12000)==null)
                        throw new IOException("无法确认原对话名称。");
                    name=Field(client.ReadRoleMetadata(id),"name") as string;
                }
                if (!String.Equals(name,title,StringComparison.Ordinal))
                    throw new IOException("对话名称与创建记录不符，未绑定。");
                return new RoleThread {Id=id,Title=name,NativeTitle=name};
            });
        }
    }
}
