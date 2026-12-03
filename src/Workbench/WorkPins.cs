using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace DailyWorkDesk
{
    internal sealed class WorkPins
    {
        private readonly string path;

        internal WorkPins(string directory)
        {
            path = Path.Combine(directory, "work-pins.txt");
        }

        internal string Revision() { return File.GetLastWriteTimeUtc(path).Ticks.ToString(); }

        internal List<string> Read()
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd().Split('\n').Select(id => id.Trim()).Where(id => id.Length != 0)
                        .Distinct(StringComparer.Ordinal).ToList();
            }
            catch (FileNotFoundException) { return new List<string>(); }
            catch (DirectoryNotFoundException) { return new List<string>(); }
        }

        internal void Set(string workId, bool pinned)
        {
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.WorkPins"))
            {
                bool held;
                try { held = gate.WaitOne(TimeSpan.FromSeconds(4)); }
                catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("置顶列表正在更新，请稍后再试。");
                try
                {
                    var ids = Read();
                    if (ids.Contains(workId) == pinned) return;
                    if (pinned) ids.Insert(0, workId);
                    else ids.Remove(workId);
                    string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    try
                    {
                        File.WriteAllLines(temporary, ids, new UTF8Encoding(false));
                        if (File.Exists(path)) File.Replace(temporary, path, null);
                        else File.Move(temporary, path);
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
                finally { gate.ReleaseMutex(); }
            }
        }
    }
}
