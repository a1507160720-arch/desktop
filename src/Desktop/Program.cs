using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;

namespace DailyWorkDesk
{
    internal static class Program
    {
        [STAThread]
        internal static int Main(string[] args)
        {
            try
            {
                bool demo;
                string directory;
                args = ParseStartup(args, AppDomain.CurrentDomain.BaseDirectory, out directory, out demo);
                var store = new WorkStore(directory);
                if (args.Length > 0) return RunCommand(store, args);
                using (var services = new AppServices(store))
                {
                    var application = new Application();
                    var window = new MainWindow(services);
                    if (demo) window.Title += " · 演示数据";
                    return application.Run(window);
                }
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "每日工作台 · 无法打开", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }

        internal static string[] ParseStartup(string[] args, string baseDirectory, out string directory, out bool demo)
        {
            demo = args.Length > 0 && args[0] == "--demo";
            directory = Path.Combine(baseDirectory, demo ? "demo-data" : "data");
            if (demo) return args.Skip(1).ToArray();
            if (args.Length == 0 || args[0] != "--data-dir") return args;
            if (args.Length < 2 || String.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("--data-dir 需要一个本机数据目录。");
            directory = Path.GetFullPath(args[1]);
            var path = new Uri(directory);
            if (path.IsUnc || new DriveInfo(Path.GetPathRoot(directory)).DriveType == DriveType.Network)
                throw new ArgumentException("请选择本机磁盘上的数据目录。");
            return args.Skip(2).ToArray();
        }

        private static int RunCommand(WorkStore store, string[] args)
        {
            try
            {
                var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
                if (args.Length == 2 && args[0] == "--feedback")
                {
                    var entries = new DispatchQueue(store).ReadFeedback(args[1]);
                    Write(Console.OpenStandardOutput(), json.Serialize(entries.Select(WorkStore.Record).ToList()));
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--import-feedback")
                {
                    var result = new DispatchQueue(store).ImportFeedback(args[1]);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { added = result.Added, skipped = result.Skipped }));
                    return 0;
                }
                if (args[0] == "--requests" && args.Length == 1)
                {
                    var requests = new DispatchQueue(store).Read();
                    Write(Console.OpenStandardOutput(), json.Serialize(requests));
                    return 0;
                }
                if (args[0] == "--request-status" && args.Length == 4)
                {
                    var updated = new DispatchQueue(store).Update(args[1], args[2], args[3]);
                    Write(Console.OpenStandardOutput(), json.Serialize(updated));
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--import")
                {
                    var result = store.Import(args[1]);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { added = result.Added, skipped = result.Skipped }));
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--export")
                {
                    store.Export(args[1]);
                    return 0;
                }
                if (args[0] == "--summary" && args.Length <= 2)
                {
                    var day = args.Length == 2 ? DateTime.ParseExact(args[1], "yyyy-MM-dd", CultureInfo.InvariantCulture) : WorkStore.Now.Date;
                    var view = store.Read(day);
                    Write(Console.OpenStandardOutput(), json.Serialize(new {
                        date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), timezone = "Asia/Shanghai",
                        counts = view.Counts, work = view.Work.Select(WorkStore.Record).ToList(), changes = view.Changes.Select(WorkStore.Record).ToList()
                    }));
                    return 0;
                }
                Write(Console.OpenStandardError(), "用法：DailyWorkDesk.exe [--demo | --data-dir <目录>] [--summary [yyyy-MM-dd] | --import <文件> | --export <文件> | --requests | --request-status <ID> <状态> <回执> | --feedback <工作ID> | --import-feedback <文件>]");
                return 2;
            }
            catch (Exception error)
            {
                Write(Console.OpenStandardError(), error.Message);
                return 1;
            }
        }

        private static void Write(Stream stream, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value + Environment.NewLine);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }
    }
}
