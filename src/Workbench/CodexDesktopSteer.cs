using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace DailyWorkDesk
{
    internal enum DesktopSteerResult { Waiting, Invoked, Unconfirmed }

    internal static class CodexDesktopSteer
    {
        internal const string Invoked = "已触发 Codex 桌面引导";
        internal const string Unconfirmed = "Codex 桌面引导回执待核对";
        private static readonly Regex RequestCommand = new Regex(
            @"--(?:gemini-read|deepseek-read|gemini-binding-read|gemini-first-state|work-setup-read|coord-read)\s+(?:work-[a-f0-9]{32}|[a-z0-9][a-z0-9._-]{0,119})(?=\s|$)|" +
            @"--workbuddy-desktop-claim\s+[a-z0-9][a-z0-9._-]+\s+work-[a-f0-9]{32}(?=\s|$)", RegexOptions.Compiled);
        private static readonly Condition SteerButton = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new OrCondition(new PropertyCondition(AutomationElement.NameProperty, "引导"),
                new PropertyCondition(AutomationElement.NameProperty, "Steer")),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true));

        internal static DesktopSteerResult TrySteer(CoordinationRoute route, string notice)
        {
            return TrySteer(route, notice, true);
        }

        internal static DesktopSteerResult TrySteer(CoordinationRoute route, string notice, bool openThread)
        {
            Guid thread;
            if (!Guid.TryParseExact(route.ThreadId, "D", out thread)) return DesktopSteerResult.Waiting;
            string marker = QueueMarker(notice);
            bool context = SharedConversation.GeminiContextMarker(marker) != null;
            if (String.IsNullOrWhiteSpace(route.ThreadTitle)) return DesktopSteerResult.Waiting;
            using (var gate = new Mutex(false, @"Local\DailyWorkDesk.CodexDesktopSteer"))
            {
                bool entered;
                try { entered = gate.WaitOne(openThread ? 8000 : 0); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) return DesktopSteerResult.Waiting;
                bool invoked = false;
                try
                {
                    IntPtr handle = DesktopWindow();
                    if (handle == IntPtr.Zero) return DesktopSteerResult.Waiting;
                    var window = AutomationElement.FromHandle(handle);
                    bool visible = ShowsThread(window, route.ThreadTitle);
                    if (!visible && (context || !openThread)) return DesktopSteerResult.Waiting;
                    var button = visible ? FindButton(window, marker) : null;
                    if (!visible)
                    {
                        using (Process.Start(new ProcessStartInfo("codex://threads/" + thread.ToString("D")) { UseShellExecute = true })) { }
                    }
                    for (int i = 0; openThread && i < 12 && button == null; i++)
                    {
                        Thread.Sleep(250);
                        handle = DesktopWindow();
                        if (handle == IntPtr.Zero) return DesktopSteerResult.Waiting;
                        window = AutomationElement.FromHandle(handle);
                        if (ShowsThread(window, route.ThreadTitle)) button = FindButton(window, marker);
                    }
                    object pattern;
                    if (button == null || !ShowsThread(window, route.ThreadTitle) ||
                        !button.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
                        return DesktopSteerResult.Waiting;
                    invoked = true;
                    ((InvokePattern)pattern).Invoke();
                    for (int i = 0; i < 8; i++)
                    {
                        Thread.Sleep(250);
                        if (!ShowsThread(window, route.ThreadTitle)) continue;
                        bool stillQueued;
                        FindQueueRow(window, marker, out stillQueued);
                        if (!stillQueued) return DesktopSteerResult.Invoked;
                    }
                    return DesktopSteerResult.Unconfirmed;
                }
                catch (ElementNotAvailableException) { return invoked ? DesktopSteerResult.Unconfirmed : DesktopSteerResult.Waiting; }
                catch (InvalidOperationException) { return invoked ? DesktopSteerResult.Unconfirmed : DesktopSteerResult.Waiting; }
                catch (Win32Exception) { return invoked ? DesktopSteerResult.Unconfirmed : DesktopSteerResult.Waiting; }
                catch (COMException) { return invoked ? DesktopSteerResult.Unconfirmed : DesktopSteerResult.Waiting; }
                finally { gate.ReleaseMutex(); }
            }
        }

        internal static string QueueMarker(string notice)
        {
            string context = SharedConversation.GeminiContextMarker(notice);
            if (context != null) return context;
            var prefix = Regex.Match(notice, @"\A(?:Dot 状态通知 \[[a-f0-9]{12}\]|每日工作台 · Gemini 旁听 \[[a-f0-9]{32}\])");
            if (prefix.Success) return prefix.Value;
            var command = RequestCommand.Match(notice);
            if (command.Success) return command.Value;
            return notice.Substring(notice.LastIndexOf('\n') + 1);
        }

        internal static bool IsRequestMarker(string marker)
        {
            var match = RequestCommand.Match(marker ?? "");
            return match.Success && match.Value == marker;
        }

        internal static bool IsQueuePreview(string name)
        {
            return name.StartsWith("预览排队中的第", StringComparison.Ordinal) ||
                name.StartsWith("Preview queued message", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShowsThread(AutomationElement window, string title)
        {
            return window.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                new PropertyCondition(AutomationElement.NameProperty, title))) != null;
        }

        internal static AutomationElement FindButton(AutomationElement window, string marker)
        {
            bool isQueued;
            var row = FindQueueRow(window, marker, out isQueued);
            if (row == null) return null;
            return row.FindFirst(TreeScope.Descendants, SteerButton);
        }

        private static AutomationElement[] PreviewGroups(AutomationElement root)
        {
            var cache = new CacheRequest();
            cache.Add(AutomationElement.NameProperty);
            using (cache.Activate())
                return root.FindAll(TreeScope.Descendants, new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.Group)).Cast<AutomationElement>()
                    .Where(g => IsQueuePreview(g.Cached.Name)).ToArray();
        }

        private static AutomationElement FindQueueRow(AutomationElement window, string marker, out bool isQueued)
        {
            isQueued = false;
            if (String.IsNullOrWhiteSpace(marker)) return null;
            bool tagged = marker.StartsWith("Dot 状态通知 [", StringComparison.Ordinal) ||
                marker.StartsWith("每日工作台 · Gemini 旁听 [", StringComparison.Ordinal);
            string context = SharedConversation.GeminiContextMarker(marker);
            string previewMarker = context == null ? marker : context.Substring(0,
                SharedConversation.GeminiContextNoticePrefix.Length + "Gemini:".Length + 32);
            var matches = PreviewGroups(window).Where(g => {
                string name = g.Cached.Name;
                // The desktop exposes only the first 80 characters in the preview label.
                int separator = name.IndexOfAny(new[] { ':', '：' });
                if ((tagged || context != null) && separator >= 0 &&
                    name.Substring(separator + 1).TrimStart().StartsWith(previewMarker, StringComparison.Ordinal)) return true;
                if (IsRequestMarker(marker))
                {
                    var text = g.FindAll(TreeScope.Descendants, new PropertyCondition(
                        AutomationElement.ControlTypeProperty, ControlType.Text)).Cast<AutomationElement>();
                    return RequestCommand.Matches(String.Join(" ", text.Select(n => n.Current.Name))).Cast<Match>()
                        .Any(command => command.Value == marker);
                }
                if (separator >= 0 && marker.StartsWith("每日工作台 · Gemini 旁听 [", StringComparison.Ordinal) &&
                    name.Substring(separator + 1).TrimStart().StartsWith("每日工作台 · Gemini 旁听。", StringComparison.Ordinal))
                {
                    // Older queued notices put the batch only in the command at the end.
                    string batch = Regex.Match(marker, @"\[([a-f0-9]{32})\]$").Groups[1].Value;
                    var parts = g.FindAll(TreeScope.Descendants, new PropertyCondition(
                        AutomationElement.ControlTypeProperty, ControlType.Text)).Cast<AutomationElement>();
                    string body = String.Join(" ", parts.Select(n => n.Current.Name));
                    if (batch.Length == 32 && Regex.IsMatch(body, @"--gemini-first-read\s+[a-z0-9._-]+\s+" + batch + @"(?:\s|$)"))
                        return true;
                }
                return g.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                    new PropertyCondition(AutomationElement.NameProperty, marker))) != null;
            }).Take(2).ToArray();
            isQueued = matches.Length != 0;
            if (matches.Length != 1) return null;
            var walker = TreeWalker.ControlViewWalker;
            var row = walker.GetParent(matches[0]);
            for (int depth = 0; depth < 5 && row != null && !Automation.Compare(row, window); depth++, row = walker.GetParent(row))
            {
                if (PreviewGroups(row).Length != 1) break;
                var buttons = row.FindAll(TreeScope.Descendants, SteerButton);
                if (buttons.Count == 1) return row;
                if (buttons.Count > 1 || row.Current.ControlType == ControlType.Document ||
                    row.FindFirst(TreeScope.Descendants, new OrCondition(
                        new PropertyCondition(AutomationElement.NameProperty, "删除排队消息"),
                        new PropertyCondition(AutomationElement.NameProperty, "Delete queued message"))) != null) break;
            }
            return null;
        }

        private static IntPtr DesktopWindow()
        {
            IntPtr handle = IntPtr.Zero;
            foreach (var process in Process.GetProcessesByName("ChatGPT"))
            using (process)
            {
                if (process.MainWindowHandle == IntPtr.Zero) continue;
                string path = process.MainModule.FileName;
                if (path.IndexOf(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) < 0 ||
                    !String.Equals(Path.GetFileName(path), "ChatGPT.exe", StringComparison.OrdinalIgnoreCase)) continue;
                if (handle != IntPtr.Zero) return IntPtr.Zero;
                handle = process.MainWindowHandle;
            }
            return handle;
        }
    }
}
