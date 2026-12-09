using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace DailyWorkDesk
{
    // Windows system-tray icon for the browser web backend. Status and version come from
    // WebBackendLifecycle.Inspect (the real --gemini-session process), never from a window title.
    internal sealed class WebBackendTray : IDisposable
    {
        private readonly string installExe;
        private readonly string sharedDirectory;
        private readonly NotifyIcon icon;
        private readonly System.Threading.Timer timer;
        private int busy;

        internal WebBackendTray(string installExe, string sharedDirectory)
        {
            this.installExe = installExe;
            this.sharedDirectory = sharedDirectory;
            icon = new NotifyIcon {
                Text = "每日工作台 · 网页后台",
                Icon = MakeIcon(Color.FromArgb(37, 99, 235)),
                Visible = true
            };
            var menu = new ContextMenuStrip();
            menu.Items.Add("状态：检查中", null, null).Name = "status";
            menu.Items.Add("刷新", null, (s, e) => Refresh());
            menu.Items.Add("升级网页后台", null, (s, e) => Upgrade());
            icon.ContextMenuStrip = menu;
            timer = new System.Threading.Timer(state => Refresh(), null, 1500, 4000);
        }

        private static Icon MakeIcon(System.Drawing.Color color)
        {
            using (var bitmap = new Bitmap(16, 16))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(System.Drawing.Color.Transparent);
                using (var brush = new SolidBrush(color))
                    graphics.FillEllipse(brush, 2, 2, 12, 12);
                using (var pen = new Pen(System.Drawing.Color.White))
                    graphics.DrawEllipse(pen, 2, 2, 12, 12);
                return Icon.FromHandle(bitmap.GetHicon());
            }
        }

        internal static string StatusLabel(WebBackendStatus status)
        {
            if (status == null) return "每日工作台 · 网页后台 · 状态未知";
            bool handshakeClear = String.Equals(status.Handshake, "ok", StringComparison.OrdinalIgnoreCase);
            switch (status.State)
            {
                case "running-current":
                    // A launch identity can classify the version, but an unavailable
                    // read-only handshake must never be presented as "normal".
                    return handshakeClear
                        ? "每日工作台 · 网页后台 · 正常 · " + (status.ModuleHash ?? "?")
                        : "每日工作台 · 网页后台 · 状态待核对 · 握手不可用";
                case "running-stale":
                    return handshakeClear
                        ? "每日工作台 · 网页后台 · 待更新"
                        : "每日工作台 · 网页后台 · 状态待核对 · 握手不可用";
                case "updating": return "每日工作台 · 网页后台 · 更新中";
                case "multiple": return "每日工作台 · 网页后台 · 多实例待核对";
                case "absent": return "每日工作台 · 网页后台 · 未运行";
                default: return "每日工作台 · 网页后台 · 状态未知";
            }
        }

        internal static System.Drawing.Color StatusColor(WebBackendStatus status)
        {
            if (status == null) return System.Drawing.Color.FromArgb(220, 38, 38);
            bool handshakeClear = String.Equals(status.Handshake, "ok", StringComparison.OrdinalIgnoreCase);
            switch (status.State)
            {
                case "running-current":
                    return handshakeClear ? System.Drawing.Color.FromArgb(22, 163, 74)
                        : System.Drawing.Color.FromArgb(234, 179, 8);
                case "running-stale":
                    return handshakeClear ? System.Drawing.Color.FromArgb(234, 88, 12)
                        : System.Drawing.Color.FromArgb(234, 179, 8);
                case "updating": return System.Drawing.Color.FromArgb(234, 179, 8);
                case "absent": return System.Drawing.Color.FromArgb(100, 116, 139);
                default: return System.Drawing.Color.FromArgb(220, 38, 38);
            }
        }

        private void Refresh()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                var status = WebBackendLifecycle.Inspect(installExe, sharedDirectory);
                Update(status, StatusLabel(status), StatusColor(status));
            }
            finally { Interlocked.Exchange(ref busy, 0); }
        }

        private void Update(WebBackendStatus status, string label, System.Drawing.Color color)
        {
            var app = System.Windows.Application.Current;
            if (app != null && app.Dispatcher != null && !app.Dispatcher.CheckAccess())
            {
                try { app.Dispatcher.Invoke(new Action(() => Apply(status, label, color))); return; }
                catch { }
            }
            Apply(status, label, color);
        }

        private void Apply(WebBackendStatus status, string label, System.Drawing.Color color)
        {
            icon.Text = label;
            icon.Icon = MakeIcon(color);
            var item = icon.ContextMenuStrip == null ? null : icon.ContextMenuStrip.Items["status"];
            if (item != null) item.Text = "状态：" + label + (String.IsNullOrEmpty(status.Detail) ? "" : " · " + status.Detail);
        }

        private void Upgrade()
        {
            System.Threading.Tasks.Task.Run(() => {
                if (Interlocked.Exchange(ref busy, 1) == 1) return;
                try
                {
                    icon.Text = "每日工作台 · 网页后台 · 更新中";
                    var result = WebBackendLifecycle.Upgrade(installExe, sharedDirectory,
                        line => { try { File.AppendAllText(Path.Combine(Directory.GetParent(sharedDirectory).FullName,
                            "web-backend-upgrade.log"), DateTime.Now.ToString("o") + " tray " + line + Environment.NewLine); } catch { } });
                    RefreshAfterBusy();
                }
                finally { Interlocked.Exchange(ref busy, 0); }
            });
        }

        private void RefreshAfterBusy()
        {
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(200); Refresh(); });
        }

        public void Dispose()
        {
            timer.Dispose();
            icon.Visible = false;
            icon.Dispose();
        }
    }
}
