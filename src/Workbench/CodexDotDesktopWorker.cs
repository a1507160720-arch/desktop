using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal static class CodexDotDesktopWorker
    {
        internal sealed class Receiver
        {
            public string ThreadId { get; set; }
            public string Title { get; set; }
        }

        private static string SettingsFile(WorkStore store)
        {
            return Path.Combine(store.DirectoryPath, "codex-dot-desktop-receiver.json");
        }

        internal static Receiver Read(WorkStore store)
        {
            var path = SettingsFile(store);
            if (!File.Exists(path)) return null;
            return new JavaScriptSerializer().Deserialize<Receiver>(File.ReadAllText(path, Encoding.UTF8));
        }

        internal static Receiver Configure(WorkStore store, string threadId, string title)
        {
            Guid parsed;
            if (store.IsDemo || !Guid.TryParseExact(threadId, "D", out parsed) ||
                parsed.ToString("D") == CodexDotWake.ThreadId || String.IsNullOrWhiteSpace(title) || title.Length > 160)
                throw new InvalidDataException("请选择独立并已获授权的 Codex 桌面领取对话。");
            Receiver result = null;
            WorkBots.WithBindingLock(() => {
                WorkBots.CheckAvailable(store.DirectoryPath,parsed.ToString("D"),null,null);
                result = SaveReceiver(store,parsed,title);
            });
            return result;
        }

        private static Receiver SaveReceiver(WorkStore store,Guid parsed,string title)
        {
            var receiver = new Receiver { ThreadId = parsed.ToString("D"), Title = title.Trim() };
            Directory.CreateDirectory(store.DirectoryPath);
            var path = SettingsFile(store);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, new JavaScriptSerializer().Serialize(receiver), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return receiver;
        }

    }
}
