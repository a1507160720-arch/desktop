using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal sealed class GeminiBinding
    {
        internal const string Pending = "正在准备 Gemini 对话";
        internal const string Blocked = "Gemini 对话准备受阻";
        private readonly WorkStore work;
        private readonly Coordination coordination;

        internal GeminiBinding(WorkStore work, Coordination coordination)
        {
            this.work = work;
            this.coordination = coordination;
        }

        private string RequestPath(string id)
        {
            if (!Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9._-]{0,119}\z"))
                throw new InvalidDataException("工作编号无效。");
            return Path.Combine(work.DirectoryPath, "gemini-bindings", id + ".txt");
        }

        internal string Status(string id)
        {
            var marker = RequestPath(id);
            if (!File.Exists(marker)) return null;
            try { return File.ReadAllText(marker) == "b" ? Blocked : Pending; }
            catch (IOException) { return Pending; }
        }

        internal string Request(string id, bool retryAfterBlock = false)
        {
            FindWork(id);
            var route = coordination.CodexRouteFor(id);
            if (Coordination.WebUrlFor(route, id, "Gemini") != null) return null;
            if (route == null || !File.Exists(route.CodexExe))
                throw new InvalidDataException("本机 Codex 对话暂不可用，工作与草稿已保留。");
            var marker = RequestPath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(marker));
            try
            {
                using (var reservation = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    int existing = reservation.ReadByte();
                    if (existing >= 0 && !(retryAfterBlock && existing == 'b'))
                        return existing == 'b' ? Blocked : Pending;
                    reservation.Position = 0;
                    reservation.WriteByte((byte)'p');
                    reservation.Flush(true);
                }
            }
            catch (IOException)
            {
                if (!File.Exists(marker)) throw;
                return Status(id);
            }
            var folder = Path.GetDirectoryName(work.DirectoryPath);
            string exe = "'" + work.CommandExecutable.Replace("'", "''") + "'";
            string notice = String.Join(Environment.NewLine, "任务 · 每日工作台 Gemini 对话准备",
                "动作 · 为这一项工作绑定专属 Gemini Neon 对话。先核对是否已绑定或已有该项独立对话。必要时用通用开场创建，网页确认真实链接后回填。正文和附件继续由用户发起。",
                "打开事项 · & " + exe + work.DemoArgument + " --gemini-binding-read " + id);
            try
            {
                string receipt;
                if (!new Coordination(work).GuideBoundCodex(route, folder, notice, out receipt, followWorkId: id))
                    return "Gemini 准备通知需要 Codex 核对";
            }
            catch (IOException) { return "Gemini 准备通知需要 Codex 核对"; }
            catch (System.ComponentModel.Win32Exception)
            {
                Block(id);
                return Blocked;
            }
            return Pending;
        }

        internal object Read(string id)
        {
            var item = FindWork(id);
            var url = coordination.GeminiUrlFor(id);
            if (url == null && !File.Exists(RequestPath(id))) throw new InvalidDataException("该工作尚未请求自动绑定。");
            return new { WorkId = id, item.Title, DesignUrl = url,
                Guidance = "若已有 DesignUrl 就停止。优先复用该项工作独立的原对话。建立新对话时仅用通用开场并选 Neon。网页确认后使用 --gemini-binding-set <工作ID> <对话链接>。受阻使用 --gemini-binding-block <工作ID>。 " +
                    Coordination.ToolPriority + " " + Coordination.ReplyWaitPolicy };
        }

        private WorkEvent FindWork(string id)
        {
            var item = work.Read(WorkStore.Now.Date).Work.SingleOrDefault(entry => entry.WorkId == id);
            if (item == null) throw new InvalidDataException("找不到关联工作。");
            return item;
        }

        internal string Complete(string id, string url)
        {
            Read(id);
            coordination.SetWebBinding(id, "Gemini", url, false, true);
            return coordination.GeminiUrlFor(id);
        }

        internal void Block(string id)
        {
            var path = RequestPath(id);
            if (!File.Exists(path)) throw new InvalidDataException("该工作尚未请求自动绑定。");
            File.WriteAllText(path, "b", new UTF8Encoding(false));
            Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(path), DateTime.UtcNow);
        }

        internal string Revision()
        {
            var config = new FileInfo(Path.Combine(work.DirectoryPath, "coordination-route.json"));
            return (config.Exists ? config.LastWriteTimeUtc.Ticks.ToString() : "") + "|" +
                Directory.GetLastWriteTimeUtc(Path.Combine(work.DirectoryPath, "gemini-bindings")).Ticks;
        }
    }
}
