using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media.Imaging;

namespace DailyWorkDesk
{
    internal static class Program
    {
        private static string runtimeDirectory;
        private static readonly Lazy<BitmapSource> testWindowIcon = new Lazy<BitmapSource>(LoadTestWindowIcon);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

        internal static bool IsDesignPreview
        {
            get { return AppDomain.CurrentDomain.FriendlyName.EndsWith("-Design.exe", StringComparison.OrdinalIgnoreCase); }
        }

        internal static BitmapSource TestWindowIcon { get { return testWindowIcon.Value; } }

        internal static ResourceDictionary LoadWorkbenchChrome()
        {
            using (var stream = typeof(Program).Assembly.GetManifestResourceStream("DailyWorkDesk.WorkbenchChrome.xaml"))
                return (ResourceDictionary)XamlReader.Load(stream);
        }

        private static BitmapSource LoadTestWindowIcon()
        {
            using (var stream = typeof(Program).Assembly.GetManifestResourceStream("DailyWorkDesk.TestIcon.ico"))
            {
                var icon = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var frame = icon.Frames.OrderByDescending(item => item.PixelWidth).First();
                frame.Freeze();
                return frame;
            }
        }

        internal static string ResolveDataDirectory(string executableDirectory, bool demoRequested, out bool demo)
        {
            var folder = new DirectoryInfo(executableDirectory);
            var parent = folder.Parent;
            bool releaseFolder = parent != null && parent.Name.Equals(".releases", StringComparison.OrdinalIgnoreCase);
            demo = demoRequested || (releaseFolder && folder.Name.StartsWith(".pending-", StringComparison.OrdinalIgnoreCase));
            if (demo) return Path.Combine(folder.FullName, "demo-data");

            var installation = releaseFolder ? parent.Parent :
                folder.Name.Equals(".testing", StringComparison.OrdinalIgnoreCase) ? parent : null;
            if (installation == null) return Path.Combine(folder.FullName, "data");
            string shared = Path.Combine(installation.FullName, "data");
            if (!File.Exists(Path.Combine(installation.FullName, ".releases", "current.json")) ||
                !File.Exists(Path.Combine(installation.FullName, "DailyWorkDesk.exe")) || !Directory.Exists(shared))
                throw new DirectoryNotFoundException("找不到正式工作台的数据目录：" + shared);
            return shared;
        }

        [STAThread]
        internal static int Main(string[] args)
        {
            var askPassExitCode = AutoDlCodex.TryAskPass(args);
            if (askPassExitCode.HasValue) return askPassExitCode.Value;
            bool demoRequested = args.Length > 0 && args[0] == "--demo";
            if (demoRequested) args = args.Skip(1).ToArray();
            Exception dispatcherFailure = null;
            DesktopUiInstance desktop = null;
            try
            {
                var domain = AppDomain.CurrentDomain;
                bool demo;
                runtimeDirectory = ResolveDataDirectory(domain.BaseDirectory, demoRequested, out demo);
                string executable = Path.Combine(domain.BaseDirectory, domain.FriendlyName);
                bool shared = !demo && !String.Equals(runtimeDirectory, Path.Combine(domain.BaseDirectory, "data"), StringComparison.OrdinalIgnoreCase);
                bool settingsOnly = args.Length == 1 && args[0] == "--settings-only";
                bool previewOnly = shared && args.Length == 0 &&
                    domain.FriendlyName.Equals("DailyWorkDesk-UiReviewLoop-Preview.exe", StringComparison.OrdinalIgnoreCase);
                if (!settingsOnly && args.Length > 0)
                    return RunCommand(new WorkStore(runtimeDirectory, executable: executable, demo: demo), args);
                desktop = DesktopUiInstance.TryEnter(settingsOnly);
                if (desktop == null) return 0;

                var store = new WorkStore(runtimeDirectory, executable: executable, demo: demo);
                if (!demo && !settingsOnly && !previewOnly)
                {
                    WorkReadReceipts.InitializeBaseline(runtimeDirectory);
                    try { new DispatchQueue(store).ReconcileVerifiedGeminiFeedback(); }
                    catch (IOException ex) { LogRuntimeFailure(ex); }
                    catch (UnauthorizedAccessException ex) { LogRuntimeFailure(ex); }
                    catch (InvalidDataException ex) { LogRuntimeFailure(ex); }
                }
                bool testWindow = shared || demo || IsDesignPreview;
                if (testWindow)
                {
                    int status = SetCurrentProcessExplicitAppUserModelID("DailyWorkDesk.Desktop.Test");
                    if (status < 0) LogRuntimeFailure(Marshal.GetExceptionForHR(status));
                }
                using (var services = new AppServices(store, shared, startPolling: !settingsOnly && !previewOnly))
                {
                    var application = new Application();
                    if (!SystemParameters.HighContrast) application.Resources.MergedDictionaries.Add(LoadWorkbenchChrome());
                    if (testWindow)
                    {
                        var dialogStyle = new Style(typeof(Window));
                        dialogStyle.Setters.Add(new Setter(Window.IconProperty, TestWindowIcon));
                        application.Resources.Add(typeof(Window), dialogStyle);
                    }
                    application.DispatcherUnhandledException += (sender, failure) => {
                        dispatcherFailure = failure.Exception;
                        LogRuntimeFailure(dispatcherFailure);
                    };
                    var window = new MainWindow(services, settingsOnly);
                    desktop.Listen(window, settingsOnly);
                    if (settingsOnly) return application.Run(window);
                    if (previewOnly)
                    {
                        // Shared preview runs its opted-in UI loop only. The installed app owns all other workers.
                        using (var previewStop = new System.Threading.CancellationTokenSource())
                        {
                            var review = new ConversationWorker(store).StartUiReviewPolling(previewStop.Token);
                            try { return application.Run(window); }
                            finally { previewStop.Cancel(); review.GetAwaiter().GetResult(); }
                        }
                    }
                    // Official installation only: bring the long-lived web backend into the
                    // release lifecycle, then show its real state in the system tray.
                    WebBackendTray webBackendTray = null;
                    if (!testWindow && ConversationWorker.BackgroundEnabled(store))
                    {
                        window.EnableGroupReplyAlerts();
                        string sharedDir = Path.Combine(store.DirectoryPath, "shared-conversations");
                        try
                        {
                            WebBackendDeployment.UpgradeOnLaunch(executable, sharedDir, store.DirectoryPath);
                        }
                        catch (Exception upgradeError) { LogRuntimeFailure(upgradeError); }
                        try
                        {
                            webBackendTray = new WebBackendTray(executable, sharedDir);
                        }
                        catch (Exception trayError) { LogRuntimeFailure(trayError); }
                    }
                    if (!shared || !domain.FriendlyName.Equals("DailyWorkDesk-WakeFast-1210.exe", StringComparison.OrdinalIgnoreCase))
                        ConversationWorker.StartOnOpen(store);
                    using (var listening = new System.Threading.CancellationTokenSource())
                    {
                        var buddy = ConversationWorker.BackgroundEnabled(store) ? WorkBuddyHistory.Listen(store, listening.Token) : System.Threading.Tasks.Task.FromResult(0);
                        try { return application.Run(window); }
                        finally
                        {
                            if (webBackendTray != null) webBackendTray.Dispose();
                            listening.Cancel(); buddy.GetAwaiter().GetResult();
                        }
                    }
                }
            }
            catch (Exception error)
            {
                if (!ReferenceEquals(dispatcherFailure, error)) LogRuntimeFailure(error);
                if (args.Length > 0) Write(Console.OpenStandardError(), error.Message);
                else MessageBox.Show(error.Message, "每日工作台 · 无法打开", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
            finally
            {
                if (desktop != null) desktop.Dispose();
            }
        }

        internal static void LogRuntimeFailure(Exception error)
        {
            try
            {
                if (runtimeDirectory == null) return;
                Directory.CreateDirectory(runtimeDirectory);
                var path = Path.Combine(runtimeDirectory, "runtime-errors.log");
                string trace = new System.Diagnostics.StackTrace(error, false).ToString();
                string entry = WorkStore.Now.ToString("o", CultureInfo.InvariantCulture) + " " +
                    error.GetType().FullName + " 0x" + error.HResult.ToString("X8", CultureInfo.InvariantCulture) +
                    Environment.NewLine + trace.Substring(0, Math.Min(4000, trace.Length)) + Environment.NewLine;
                using (var gate = new System.Threading.Mutex(false, @"Local\DailyWorkDesk.RuntimeLog." +
                    DispatchQueue.DotHash(runtimeDirectory.ToUpperInvariant())))
                {
                    bool entered;
                    try { entered = gate.WaitOne(300); }
                    catch (System.Threading.AbandonedMutexException) { entered = true; }
                    if (!entered) return;
                    try
                    {
                        var encoding = new UTF8Encoding(false);
                        var current = new FileInfo(path);
                        if (!current.Exists || current.Length < 65536)
                        {
                            File.AppendAllText(path, entry, encoding);
                            return;
                        }
                        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            File.WriteAllText(temp, entry, encoding);
                            File.Replace(temp, path, Path.Combine(runtimeDirectory, "runtime-errors.previous.log"));
                        }
                        finally { if (File.Exists(temp)) File.Delete(temp); }
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (OutOfMemoryException) { }
        }

        private static string DotInputText(string path, int limit)
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > limit * 4L) throw new InvalidDataException("Dot 交接说明不存在或过长。");
            var text = File.ReadAllText(file.FullName, new UTF8Encoding(false, true));
            if (String.IsNullOrWhiteSpace(text) || text.Length > limit) throw new InvalidDataException("Dot 交接说明为空或过长。");
            return text;
        }

        private static int RunCommand(WorkStore store, string[] args)
        {
            try
            {
                var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
                if (args[0] == "--codex-dot-desktop-receiver" && !store.IsDemo)
                {
                    if (args.Length != 1 && args.Length != 3)
                        throw new ArgumentException("用法：--codex-dot-desktop-receiver [对话ID 标题]");
                    var receiver = args.Length == 1 ? CodexDotDesktopWorker.Read(store) :
                        CodexDotDesktopWorker.Configure(store, args[1], args[2]);
                    Write(Console.OpenStandardOutput(), json.Serialize(receiver));
                    return 0;
                }
                if (args[0] == "--codex-dot-desktop-relay-pending" && args.Length == 2 && !store.IsDemo)
                {
                    Write(Console.OpenStandardOutput(), json.Serialize(new CodexDesktopRelay(store).PendingDotWake(args[1])));
                    return 0;
                }
                if ((args[0] == "--codex-dot-desktop-relay-claim" || args[0] == "--codex-dot-desktop-relay-confirm") &&
                    args.Length == 4 && !store.IsDemo)
                {
                    var relay = new CodexDesktopRelay(store);
                    object result = args[0] == "--codex-dot-desktop-relay-claim"
                        ? relay.ClaimDotWake(args[1], args[2], args[3])
                        : relay.ConfirmDotWake(args[1], args[2], args[3]);
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return 0;
                }
                if ((args[0] == "--codex-ticket-desktop-relay-claim" || args[0] == "--codex-ticket-desktop-relay-confirm") &&
                    args.Length == 5 && !store.IsDemo)
                {
                    var relay = new CodexDesktopRelay(store);
                    var result = args[0] == "--codex-ticket-desktop-relay-claim"
                        ? relay.ClaimTicket(args[1], args[2], args[3], args[4])
                        : relay.ConfirmTicket(args[1], args[2], args[3], args[4]);
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return 0;
                }
                if (args[0].StartsWith("--ui-coordination-pilot-", StringComparison.Ordinal) && !store.IsDemo)
                {
                    var pilot = new UiCoordinationPilot(store);
                    UiPilotRun result;
                    if (args[0] == "--ui-coordination-pilot-start" && args.Length == 8)
                        result = pilot.Start(args[1], args[2], args[3], args[4], Int32.Parse(args[5], CultureInfo.InvariantCulture),
                            Int32.Parse(args[6], CultureInfo.InvariantCulture), Int32.Parse(args[7], CultureInfo.InvariantCulture));
                    else if (args[0] == "--ui-coordination-pilot-status" && args.Length == 2)
                        result = pilot.Read(args[1]);
                    else if (args[0] == "--ui-coordination-pilot-tick" && args.Length == 2)
                        result = pilot.Tick(args[1]);
                    else if (args[0] == "--ui-coordination-pilot-pause" && args.Length == 2)
                        result = pilot.Pause(args[1]);
                    else throw new ArgumentException("用法：--ui-coordination-pilot-start <工作> <原帖> <Codex工单> <页面> <周期分钟> <检查分钟> <补救上限>；--ui-coordination-pilot-status|tick|pause <原帖>");
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return 0;
                }
                if (args[0].StartsWith("--ui-review-loop-", StringComparison.Ordinal))
                {
                    if (args[0] == "--ui-review-loop-worker" && args.Length == 1 && !store.IsDemo)
                    {
                        new ConversationWorker(store).StartUiReviewPolling(System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                        return 0;
                    }
                    var loop = new UiReviewLoop(store);
                    if (args[0] == "--ui-review-loop-members" && args.Length == 2)
                    {
                        var flowQueue = new DispatchQueue(store);
                        var flowCoord = new Coordination(store);
                        var flowChat = new SharedConversation(store,flowCoord,flowQueue);
                        var members = new GroupFlowParticipants(store,flowCoord,flowChat,flowQueue);
                        Write(Console.OpenStandardOutput(),json.Serialize(members.Choices(args[1])));
                    }
                    else if (args[0] == "--ui-review-loop-status" && args.Length == 2)
                        Write(Console.OpenStandardOutput(), json.Serialize(loop.ReadStatus(args[1])));
                    else if (args[0] == "--ui-review-loop-plan" && args.Length == 2)
                        Write(Console.OpenStandardOutput(), json.Serialize(loop.ReadPlan(args[1])));
                    else if (args[0] == "--ui-review-loop-verify-dot" && args.Length == 3 && !store.IsDemo)
                        Write(Console.OpenStandardOutput(), json.Serialize(loop.VerifyDotAuthorization(store, args[1], args[2])));
                    else if (args[0] == "--ui-review-loop-save" && args.Length == 3 && args[2] == "--manual")
                        loop.Save(json.Deserialize<UiReviewLoopPlan>(DotInputText(args[1], 32000)),true);
                    else if (args[0] == "--ui-review-loop-save" && args.Length == 2)
                        loop.Save(json.Deserialize<UiReviewLoopPlan>(DotInputText(args[1], 32000)));
                    else if (args[0] == "--ui-review-loop-enable" && args.Length == 2)
                    {
                        if (store.IsDemo) throw new InvalidOperationException("演示数据不启用真实循环。");
                        loop.SetEnabled(args[1], true, new UiReviewLoopTransport(store));
                    }
                    else if (args[0] == "--ui-review-loop-pause" && args.Length == 2)
                        loop.SetEnabled(args[1], false);
                    else if (args[0] == "--ui-review-loop-tick" && args.Length == 2 && !store.IsDemo)
                        Write(Console.OpenStandardOutput(), json.Serialize(loop.Tick(args[1], new UiReviewLoopTransport(store), manual: true)));
                    else if (args[0] == "--ui-review-loop-retry" && args.Length == 2 && !store.IsDemo)
                        loop.RetryBlocked(args[1], new UiReviewLoopTransport(store));
                    else if (args[0] == "--ui-review-loop-prepare-dot-wake" && args.Length == 3 && !store.IsDemo)
                        Write(Console.OpenStandardOutput(), json.Serialize(loop.PrepareDotWake(store, args[1], args[2])));
                    else throw new ArgumentException("用法：--ui-review-loop-status <工作ID> | --ui-review-loop-plan <工作ID> | --ui-review-loop-verify-dot <工作ID> <原帖子单ID> | --ui-review-loop-save <配置JSON文件> | --ui-review-loop-enable <工作ID> | --ui-review-loop-pause <工作ID> | --ui-review-loop-tick <工作ID>");
                    return 0;
                }
                if (args[0] == "--gpt-key-balance")
                {
                    if (store.IsDemo || args.Length > 2)
                        throw new InvalidDataException("用法：--gpt-key-balance [已有密钥配置 ID]");
                    var reading = GptApiBalance.Inspect(store, args.Length == 2 ? args[1] : null);
                    Write(Console.OpenStandardOutput(), json.Serialize(new {
                        Provider = "Gpt", reading.Value, reading.Detail, reading.Warning,
                        CheckedUtc = reading.CheckedUtc.ToString("o")
                    }));
                    return 0;
                }
                if (args[0] == "--group-usage" && !store.IsDemo)
                {
                    if (!String.Equals(store.DirectoryPath,Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"data"),StringComparison.OrdinalIgnoreCase) ||
                        args.Length != 2 || !store.Read(WorkStore.Now.Date).Work.Any(w => w.WorkId == args[1]))
                        throw new InvalidDataException("用法：--group-usage <已有工作ID>");
                    Write(Console.OpenStandardOutput(), json.Serialize(GroupUsageProviders.Inspect(store,args[1])));
                    return 0;
                }
                if (args[0].StartsWith("--task-knowledge-", StringComparison.Ordinal))
                {
                    if (args.Length < 2 || !store.Read(WorkStore.Now.Date).Work.Any(w => w.WorkId == args[1]))
                        throw new InvalidDataException("指定任务不存在。");
                    var kb = new TaskKnowledge(store.DirectoryPath);
                    string expected = args.Length == 4 ? args[3] : null;
                    object result;
                    bool ok = true;
                    if (args[0] == "--task-knowledge-status" && args.Length == 2) result = kb.Status(args[1]);
                    else if (args[0] == "--task-knowledge-files" && args.Length == 2) result = kb.LibraryStatus(args[1]);
                    else if (args[0] == "--task-knowledge-import" && args.Length == 4)
                        result = new { WorkId = args[1], Version = kb.Import(args[1], args[2], expected) };
                    else if (args[0] == "--task-knowledge-lookup" && (args.Length == 3 || args.Length == 4))
                        result = kb.Lookup(args[1], args[2], expected);
                    else if (args[0] == "--task-knowledge-search" && (args.Length == 3 || args.Length == 4))
                        result = kb.Search(args[1], args[2], expected);
                    else if (args[0] == "--task-knowledge-lint" && (args.Length == 3 || args.Length == 4))
                        result = kb.Lint(args[1], args[2], expected, out ok);
                    else throw new ArgumentException("用法：--task-knowledge-status/files <任务> | --task-knowledge-import <任务> <JSON> <当前版本或-> | --task-knowledge-lookup/search/lint <任务> <词条/关键词/UTF8文件> [版本]");
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return ok ? 0 : 3;
                }

                if ((args[0] == "--pending-inbox-status" && args.Length == 1) ||
                    (args[0] == "--pending-inbox-reset" && args.Length == 2))
                {
                    DateTimeOffset? cutoff = args.Length == 2 ? PendingInbox.Set(store.DirectoryPath, args[1]) :
                        PendingInbox.Read(store.DirectoryPath);
                    var queue = new DispatchQueue(store);
                    var rows = queue.Read();
                    var verified = new HashSet<string>(queue.VerifiedGeminiFeedback(rows.Where(r => r.State == "待验收")).Keys, StringComparer.Ordinal);
                    var oldCandidates = rows.Where(r => PendingInbox.RequestActionState(r, verified) != null).ToList();
                    var minutes = PendingInbox.ExpiryMinutes(store.DirectoryPath);
                    var dismissed = PendingInbox.Dismissed(store.DirectoryPath);
                    var now = DateTimeOffset.Now;
                    var oldTickets = new Coordination(store).Read()
                        .Where(t => SidebarAlerts.CoordinationHandoffState(t) != null).ToList();
                    var visible = oldCandidates.Count(r => PendingInbox.Visible(cutoff, now, minutes, dismissed, PendingInbox.RowKey(r, null), r.CreatedAt)) +
                        oldTickets.Count(t => PendingInbox.Visible(cutoff, now, minutes, dismissed, PendingInbox.RowKey(t.Request, t), t.Events[0].RecordedAt));
                    Write(Console.OpenStandardOutput(), json.Serialize(new {
                        Since = cutoff.HasValue ? cutoff.Value.ToString("o", CultureInfo.InvariantCulture) : null,
                        Visible = visible, Hidden = oldCandidates.Count + oldTickets.Count - visible,
                        ExpiryMinutes = minutes, Dismissed = dismissed.Count, VerifiedGeminiReplies = verified.Count
                    }));
                    return 0;
                }
                if (args[0] == "--pending-inbox-expiry" && args.Length == 2)
                {
                    int minutes;
                    if (!Int32.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out minutes))
                        throw new InvalidDataException("请提供待办保留分钟数。");
                    PendingInbox.SetExpiryMinutes(store.DirectoryPath, minutes);
                    return RunCommand(store, new[] { "--pending-inbox-status" });
                }
                if (args[0] == "--pending-inbox-dismiss" && args.Length == 2)
                {
                    var known = new DispatchQueue(store).Read().Select(r => PendingInbox.RowKey(r, null)).Concat(
                        new Coordination(store).Read().Select(t => PendingInbox.RowKey(t.Request, t)));
                    if (!known.Contains(args[1], StringComparer.Ordinal)) throw new InvalidDataException("此待办不存在。");
                    PendingInbox.Dismiss(store.DirectoryPath, args[1]);
                    return RunCommand(store, new[] { "--pending-inbox-status" });
                }
                if (args[0] == "--pending-inbox-reconcile-gemini" && args.Length == 1)
                {
                    new DispatchQueue(store).ReconcileVerifiedGeminiFeedback();
                    return RunCommand(store, new[] { "--pending-inbox-status" });
                }
                if (args[0] == "--autodl-read" || args[0] == "--autodl-ssh")
                {
                    bool connect = args[0] == "--autodl-ssh";
                    if (args.Length != (connect ? 5 : 4) || args[2] != "--as-thread")
                        throw new ArgumentException("用法：--autodl-read <工作ID> --as-thread <Codex对话ID> | --autodl-ssh <工作ID> --as-thread <Codex对话ID> '<远程命令>'");
                    if (connect) return AutoDlCodex.Run(store, args[1], args[3], args[4]);
                    Write(Console.OpenStandardOutput(), json.Serialize(AutoDlCodex.Read(store, args[1], args[3])));
                    return 0;
                }
                if (args[0] == "--gpt-key-profiles" || args[0] == "--gpt-key-profile" || args[0] == "--gpt-key-prefer")
                {
                    var keys = store.IsDemo ? new ApiKeys(Path.Combine(store.DirectoryPath, "api-keys"), false) : ApiKeys.Current;
                    if (args[0] == "--gpt-key-profile" && args.Length == 5)
                    {
                        var id = keys.SaveGptProfile(args[1] == "new" ? null : args[1], args[2],
                            args[3] == "default" ? null : args[3], args[4] == "none" ? null : args[4], null);
                        Write(Console.OpenStandardOutput(), json.Serialize(new { Id = id }));
                    }
                    else if (args[0] == "--gpt-key-prefer" && args.Length == 2)
                    {
                        keys.PreferGptProfile(args[1]);
                        Write(Console.OpenStandardOutput(), json.Serialize(new { Preferred = args[1] }));
                    }
                    else if (args[0] == "--gpt-key-profiles" && args.Length == 1)
                        Write(Console.OpenStandardOutput(), json.Serialize(keys.GptProfiles(DateTimeOffset.UtcNow)));
                    else throw new ArgumentException("用法：--gpt-key-profiles | --gpt-key-profile <id|new> <代号> <模型|default> <北京时间|none> | --gpt-key-prefer <id>");
                    return 0;
                }
                if (args[0] == "--model-settings" && args.Length == 1)
                {
                    Write(Console.OpenStandardOutput(), json.Serialize(ModelSettings.Read(store.DirectoryPath)));
                    return 0;
                }
                if (args[0] == "--apply-work-model" && args.Length == 3 && args[2] == "Gemini")
                {
                    var coordination = new Coordination(store);
                    string target = coordination.WebUrlFor(args[1], "Gemini");
                    if (target == null) throw new InvalidDataException("该工作没有绑定 Gemini 原对话。");
                    bool configured = !store.IsDemo && ModelSettings.Read(store.DirectoryPath).GeminiSelection() != null;
                    if (configured) ConversationWorker.ApplyConfiguredModel(store, args[1], target);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Confirmed = configured, DesignUrl = target }));
                    return 0;
                }
                if (args[0] == "--gemini-connect-daily" && args.Length == 2)
                {
                    var target = new Coordination(store).WebUrlFor(args[1], "Gemini");
                    if (target == null || store.IsDemo) throw new InvalidDataException("该工作没有可连接的 Gemini 原对话。");
                    ConversationWorker.ConnectDailyBackup(store, args[1], target);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Connected = true, Target = target }));
                    return 0;
                }
                if (args[0] == "--gemini-prepare-send" && args.Length >= 5 && args.Length <= 7)
                {
                    var chat = new SharedConversation(store, new Coordination(store), new DispatchQueue(store));
                    bool allowed = chat.BeginGeminiPreparation(args[1], args[2], args[3], args[4],
                        args.Length >= 6 ? args[5] : null, args.Length == 7 ? args[6] : null);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Allowed = allowed }));
                    return 0;
                }
                if (args[0] == "--gemini-send-progress" && args.Length >= 8 && args.Length <= 11)
                {
                    int attachment, attachments;
                    if (!Int32.TryParse(args[6], out attachment) || !Int32.TryParse(args[7], out attachments))
                        throw new InvalidDataException("Gemini 附件序号无效。");
                    var chat = new SharedConversation(store, new Coordination(store), new DispatchQueue(store));
                    chat.ReportGeminiSendProgress(args[1], args[2], args[3], args[4], args[5], attachment, attachments,
                        args.Length >= 9 ? args[8] : null, args.Length >= 10 && args[9] != "-" ? args[9] : null,
                        args.Length == 11 ? args[10] : null);
                    return 0;
                }
                if (args[0] == "--gemini-native-click-receipt" && (args.Length == 6 || args.Length == 7))
                {
                    var coordination = new Coordination(store);
                    var dispatch = new DispatchQueue(store);
                    bool recorded;
                    if (args[2] == "direct" && args.Length == 6)
                        recorded = new WebRelay(store, dispatch, coordination).RecordDirectClickReceipt(args[1], args[3], args[4], args[5]);
                    else if (args[2] == "reply")
                        recorded = new SharedConversation(store, coordination, dispatch).RecordSidecarClickReceipt(args[1],
                            args[3], args[4], args[5], args.Length == 7 ? args[6] : null);
                    else throw new ArgumentException("发送回执类别无效。");
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Recorded = recorded }));
                    return 0;
                }
                if (args[0] == "--gemini-reconcile-click" && args.Length == 6 && args[5] == "--verified-on-page")
                {
                    if (args[2] != "direct" && args[2] != "reply")
                        throw new ArgumentException("发送回执类别无效。");
                    var coordination = new Coordination(store);
                    var dispatch = new DispatchQueue(store);
                    var chat = new SharedConversation(store, coordination, dispatch);
                    var relay = new WebRelay(store,dispatch,coordination);
                    string target = args[2] == "direct" ? relay.DirectReceiptTarget(args[1],args[3]) :
                        chat.GeminiFirstBoundUrlForSettings(args[1]);
                    if (target == null || store.IsDemo) throw new InvalidDataException("未找到本工作已绑定的 Gemini 原对话。");
                    string owner = Guid.NewGuid().ToString("D");
                    var lease = GeminiTabLease.Run(store, target, owner, false, processScoped: true,
                        purpose: GeminiTabLease.ReceiptCheck, daily: chat.PrefersDailyGemini(args[1], target));
                    if (!lease.Allowed) throw new InvalidDataException("原页操作权占用中，请在操作结束后再核对。");
                    try
                    {
                        bool recorded = args[2] == "direct"
                            ? relay.ReconcileDirectClickReceipt(args[1],args[3],args[4],target)
                            : chat.ReconcileSidecarClickReceipt(args[1], args[3], args[4]);
                        Write(Console.OpenStandardOutput(), json.Serialize(new { Recorded = recorded }));
                    }
                    finally { GeminiTabLease.Run(store, target, owner, true); }
                    return 0;
                }
                if (args[0] == "--gemini-dispatch-status" && args.Length == 2)
                {
                    var chat = new SharedConversation(store, new Coordination(store), new DispatchQueue(store));
                    Write(Console.OpenStandardOutput(), json.Serialize(chat.ReadGeminiDispatchStatus(args[1])));
                    return 0;
                }
                if (args[0] == "--gemini-dispatch-reply" && args.Length == 3)
                {
                    var chat = new SharedConversation(store, new Coordination(store), new DispatchQueue(store));
                    Write(Console.OpenStandardOutput(), json.Serialize(chat.ReadGeminiDispatchReply(args[1], args[2])));
                    return 0;
                }
                if (args[0] == "--gemini-workflow" || args[0] == "--workbuddy-workflow")
                {
                    bool buddy = args[0] == "--workbuddy-workflow";
                    bool hasWork = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal);
                    int option = hasWork ? 2 : 1;
                    bool import = args.Length == option + 2 && args[option] == "--apply-file";
                    if (args.Length != option && !import)
                        throw new ArgumentException("用法：" + args[0] + " [工作ID] [--apply-file <UTF-8 文档路径>]");
                    if (hasWork && !store.Read(WorkStore.Now.Date).Work.Any(w => w.WorkId == args[1]))
                        throw new InvalidDataException("找不到该工作。");
                    var coordination = new Coordination(store);
                    var applied = buddy ? coordination.ReadWorkBuddyWorkflow() : coordination.ReadGeminiWorkflow();
                    if (import)
                    {
                        var file = new FileInfo(args[option + 1]);
                        int limit = buddy ? Coordination.WorkBuddyWorkflowLimit : Coordination.GeminiWorkflowLimit;
                        if (file.Length > limit * 4L + 3)
                            throw new InvalidDataException("工作规程过长。");
                        var input = File.ReadAllText(file.FullName, new UTF8Encoding(false, true));
                        applied = buddy ? coordination.ApplyWorkBuddyWorkflow(input, applied) : coordination.ApplyGeminiWorkflow(input, applied);
                    }
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Scope = "global", WorkId = hasWork ? args[1] : null,
                        Applied = applied != null, Text = applied,
                        AttachmentUpload = buddy ? SharedConversation.WorkBuddyGeminiUploadUsage : null }));
                    return 0;
                }
                if (args[0] == "--recover-absent-daily-chrome" && args.Length == 5 && args[3] == "--deepseek-ticket")
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(args[4], @"\Awork-[a-f0-9]{32}\z"))
                        throw new InvalidDataException("DeepSeek 请求编号无效。");
                    bool requested = new ConversationWorker(store).RecoverDeepSeekBrowserIfAbsent(args[1], args[2], args[4]);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Requested = requested }));
                    return 0;
                }
                if (args[0] == "--recover-absent-daily-chrome" && (args.Length == 3 || (args.Length == 4 && args[3] == "--open-bound")))
                {
                    var coordination = new Coordination(store);
                    var chat = new SharedConversation(store, coordination, new DispatchQueue(store));
                    if (store.IsDemo || !ModelSettings.Read(store.DirectoryPath).AutoReconnectGemini ||
                        !chat.BoundTo(args[1],"Gemini",args[2]) || !chat.PrefersDailyGemini(args[1], args[2]))
                        throw new InvalidDataException("日常 Chrome 的自动恢复设置或绑定已变化。");
                    bool requested = ConversationWorker.StartDailyChrome(args.Length == 4 ? args[2] : null);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Requested = requested }));
                    return 0;
                }
                if (args[0] == "--gemini-browser-route" && (args.Length == 2 ||
                    (args.Length == 3 && (args[2] == "daily" || args[2] == "dedicated" || args[2] == "default"))))
                {
                    var coordination = new Coordination(store);
                    var conversation = new SharedConversation(store, coordination, new DispatchQueue(store));
                    string target = coordination.WebUrlFor(args[1], "Gemini");
                    if (args.Length == 3)
                    {
                        bool? preferDaily = args[2] == "default" ? (bool?)null : args[2] == "daily";
                        target = conversation.SetGeminiBrowserRoute(args[1], preferDaily);
                    }
                    var browserOverride = conversation.GeminiBrowserRouteOverride(args[1], target);
                    bool defaultsToDaily = ModelSettings.Read(store.DirectoryPath).DefaultDailyGemini;
                    bool daily = !store.IsDemo && target != null && (browserOverride ?? defaultsToDaily);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Target = target,
                        AppliedGeminiWorkflow = coordination.ReadGeminiWorkflow(),
                        Mode = daily ? "daily" : "dedicated",
                        Override = browserOverride.HasValue ? (browserOverride.Value ? "daily" : "dedicated") : "default",
                        DefaultMode = defaultsToDaily ? "daily" : "dedicated" }));
                    return 0;
                }
                if (args[0] == "--gemini-browser-policy" && (args.Length == 1 || args.Length == 3))
                {
                    var settings = ModelSettings.Read(store.DirectoryPath);
                    if (args.Length == 3)
                    {
                        int minutes;
                        if (store.IsDemo || (args[1] != "daily" && args[1] != "dedicated") ||
                            !Int32.TryParse(args[2], out minutes) || minutes < ModelSettings.GeminiMinReconnectIntervalMinutes ||
                            minutes > 10)
                            throw new InvalidDataException("Use --gemini-browser-policy daily|dedicated <2-10>.");
                        settings = ModelSettings.Update(store.DirectoryPath, current => {
                            current.GeminiDefaultDailyChrome = args[1] == "daily";
                            current.GeminiRecoveryDelayMinutes = minutes;
                        });
                    }
                    Write(Console.OpenStandardOutput(), json.Serialize(new {
                        DefaultMode = settings.DefaultDailyGemini ? "daily" : "dedicated",
                        SendCurrentOnly = settings.SendCurrentOnly,
                        ReplaceDetachedTab = settings.ReplaceDetachedTab,
                        ReconnectEnabled = settings.AutoReconnectGemini,
                        NoProgressSeconds = 60 * settings.GeminiRecoveryInterval,
                        AttemptLimit = settings.GeminiRecoveryLimit }));
                    return 0;
                }
                if (args[0] == "--gemini-managed-control" && (args.Length == 2 ||
                    (args.Length == 3 && (args[2] == "on" || args[2] == "off"))))
                {
                    var result = new ConversationWorker(store).ManagedGeminiControl(args[1],
                        args.Length == 3 ? (bool?)(args[2] == "on") : null);
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return 0;
                }
                if (args[0] == "--gemini-binding-preflight" &&
                    (args.Length == 2 || (args.Length == 3 && args[2] == "--fix") ||
                     (args.Length == 4 && args[2] == "--fix" && args[3] == "--foreground-fallback")))
                {
                    var outcome = new ConversationWorker(store).MaintainGeminiSingleton(args[1], args.Length >= 3,
                        allowForeground: args.Length == 4);
                    Write(Console.OpenStandardOutput(), json.Serialize(outcome));
                    return args.Length >= 3 && !outcome.VerifiedUnique ? 2 : 0;
                }
                if (args[0].StartsWith("--gemini-first-", StringComparison.Ordinal) ||
                    args[0].StartsWith("--gemini-sidecar-", StringComparison.Ordinal) ||
                    args[0] == "--workbuddy-gemini-upload" || args[0] == "--workbuddy-gemini-upload-check")
                {
                    var coordination = new Coordination(store);
                    var conversation = new SharedConversation(store, coordination, new DispatchQueue(store));
                    object outcome;
                    if (args[0] == "--gemini-sidecar-set" && args.Length == 3 && (args[2] == "on" || args[2] == "off" || args[2] == "default"))
                    {
                        conversation.ConfigureGeminiSidecar(args[1], args[2] == "default" ? (bool?)null : args[2] == "on");
                        var state = conversation.GeminiFirstState(args[1]);
                        outcome = new { Enabled = state.Enabled && state.Sidecar, Override = state.CodexDelegationListeningOverride };
                    }
                    else if (args[0] == "--gemini-sidecar-session" && args.Length == 5)
                    {
                        string id = args[1], target = args[2], kind = args[3], key = args[4];
                        bool connectDailyBackup = kind == "connect-daily-backup" && key == "-" && !store.IsDemo;
                        bool reopenAfterClose = kind == "open-daily" && key == "after-close" && !store.IsDemo;
                        bool verifyDailyOpen = kind == "open-daily" && key == "verify-open" && !store.IsDemo;
                        int requestedCount = -1;
                        bool singleton = kind == "open-daily" && key != null && key.StartsWith("singleton-", StringComparison.Ordinal) &&
                            Int32.TryParse(key.Substring("singleton-".Length), out requestedCount) && requestedCount >= 0 && requestedCount <= 100;
                        bool openDaily = kind == "open-daily" && (key == "-" || reopenAfterClose || verifyDailyOpen || singleton) && !store.IsDemo;
                        string expectedUrl = kind == "model" || connectDailyBackup || openDaily ? coordination.WebUrlFor(id, "Gemini") :
                            conversation.GeminiFirstBoundUrlForSettings(id);
                        bool historyOnly = kind == "history" && key == "-" && !store.IsDemo;
                        var linkedBot = expectedUrl == target || (kind != "direct" && kind != "observe" && !openDaily && !historyOnly) ? null :
                            conversation.BotRoutes.Find(id,"Gemini",target);
                        if (linkedBot == null && (expectedUrl == null || expectedUrl != target))
                            throw new InvalidDataException("绑定原对话已变化。");
                        bool preferDaily = conversation.PrefersDailyGemini(id, target);
                        bool requireManagedGeminiControl = coordination.RequiresManagedGeminiControl(id);
                        if (requireManagedGeminiControl && (preferDaily || connectDailyBackup || openDaily))
                            throw new InvalidDataException("该工作正在要求专用后台控制，不能使用日常 Chrome。");
                        if (openDaily && !preferDaily) throw new InvalidDataException("该工作尚未切换到日常 Chrome。");
                        var queue = new DispatchQueue(store);
                        var mode = conversation.GeminiFirstState(id);
                        bool sidecar = linkedBot == null && mode.Sidecar && conversation.GeminiFirstMatches(id, target);
                        var requests = queue.Read();
                        var geminiRequests = requests.Where(t => t.WorkId == id && t.Target == target && t.Destination == "Gemini" &&
                            (!WebRelay.IsDirectPending(t) || conversation.CurrentRequestTarget(t,true))).ToList();
                        var direct = kind == "direct" ? geminiRequests.SingleOrDefault(t => t.Id == key && WebRelay.IsDirectPending(t)) : null;
                        var relay = new WebRelay(store, queue, coordination);
                        if (direct != null && relay.ExpireUnsentDirect(direct)) direct = null;
                        var pending = sidecar && kind == "reply" ? mode.SidecarReplies.SingleOrDefault(r =>
                            r.BatchId == key && conversation.CanSendGeminiSidecarReply(id, mode, r)) : null;
                        var active = direct == null && pending == null && !openDaily && !connectDailyBackup ? null :
                            conversation.ActiveGeminiPreparation(id, target, mode, geminiRequests);
                        if (active != null && (pending != null || direct != null && relay.IsDirectAwaitingSend(direct)))
                        {
                            // An already-running scheduler may have selected from a
                            // queue snapshot taken before another request started preparing.
                            if (active.Kind == "direct")
                            {
                                direct = geminiRequests.Single(r => r.Id == active.Id);
                                pending = null;
                            }
                            else
                            {
                                direct = null;
                                pending = mode.SidecarReplies.Single(r => r.BatchId == active.Id);
                            }
                        }
                        bool deferSidecar = pending != null && (active != null ? !active.Matches("reply", pending.BatchId) :
                            relay.UserSendHasPriority(id, target));
                        string uploadPreflightCode = null;
                        if (pending != null && pending.RegisteredUpload && !deferSidecar)
                        {
                            try { SharedConversation.VerifyRegisteredGeminiUploadStaging(pending); }
                            catch (IOException) { uploadPreflightCode = "staged-attachment-invalid"; }
                            catch (UnauthorizedAccessException) { uploadPreflightCode = "staged-attachment-invalid"; }
                            catch (InvalidDataException) { uploadPreflightCode = "staged-attachment-invalid"; }
                        }
                        var settings = ModelSettings.Read(store.DirectoryPath);
                        var selection = settings.GeminiSelection();
                        bool applyModel = !store.IsDemo && kind == "model" && key == "-" && selection != null;
                        if (direct == null && pending == null && !applyModel && !connectDailyBackup && !openDaily && !((sidecar || preferDaily) && kind == "observe" && key == "-") && !(historyOnly && preferDaily))
                            throw new InvalidDataException("没有与本轮匹配的原页操作。");
                        bool sendCurrentOnly = settings.SendCurrentOnly && (direct != null && relay.CanPrepareDirect(direct) ||
                            pending != null && !deferSidecar && uploadPreflightCode == null);
                        var recentAttemptCutoff = WorkStore.Now.AddMinutes(-settings.GeminiRecoveryInterval);
                        var uploadAttempt = pending == null || pending.Delivery == null ? null : pending.Delivery.Attempts.LastOrDefault();
                        // Capability applies only to this work, member, link and live operation.
                        bool repairRequested = (openDaily && key == "-") || connectDailyBackup ||
                            (direct != null && relay.CanPrepareDirect(direct)) ||
                            (pending != null && !deferSidecar && uploadPreflightCode == null);
                        bool activePreparation = active != null || mode.GeminiUrl == target &&
                            mode.SidecarReplies.Any(r => r.NativeId == null && r.Delivery != null &&
                                (r.Delivery.State == "preparing" || r.Delivery.State == "waiting" &&
                                    SharedConversation.LatestGeminiUploadResume(r) != null) &&
                                conversation.CanSendGeminiSidecarReply(id, mode, r));
                        bool replaceDetachedTab = repairRequested && settings.ReplaceDetachedTab && !store.IsDemo &&
                            preferDaily && !requireManagedGeminiControl && !activePreparation &&
                            (pending == null || SharedConversation.LatestGeminiUploadResume(pending) == null) &&
                            (uploadAttempt == null || !String.IsNullOrEmpty(uploadAttempt.Outcome)) &&
                            !geminiRequests.Any(r => relay.HasUnconfirmedDirectAttemptSince(r, recentAttemptCutoff)) &&
                            !(mode.GeminiUrl == target && mode.SidecarReplies.Any(r => {
                                DateTimeOffset claimedAt;
                                return r.Claimed && !r.UploadNotClicked && r.NativeId == null &&
                                    SharedConversation.TryBeijingTime(r.ClaimedAt, out claimedAt) && claimedAt >= recentAttemptCutoff;
                            }));
                        outcome = new { workId = id, target, botScope = linkedBot == null ? null : linkedBot.Key, appliedGeminiWorkflow = coordination.ReadGeminiWorkflow(), executable = store.CommandExecutable,
                            sendCurrentOnly, detachedTabPolicy = settings.ReplaceDetachedTab, replaceDetachedTab, activePreparation,
                            uploadPreflightCode, uploadPreflightBatchId = uploadPreflightCode == null ? null : pending.BatchId,
                            pending = deferSidecar || pending == null || uploadPreflightCode != null ? null : new {
                                pending.BatchId, pending.Text, pending.Files, pending.RegisteredUpload, pending.UploadHashes,
                                UploadAttemptId = uploadAttempt == null ? null : uploadAttempt.Id,
                                UploadAttemptOutcome = uploadAttempt == null ? null : uploadAttempt.Outcome,
                                UploadAttemptPageEpoch = uploadAttempt == null ? null : uploadAttempt.PageEpoch,
                                UploadResume = SharedConversation.LatestGeminiUploadResume(pending)
                            },
                             disposableImageDrafts = sendCurrentOnly || pending == null || !pending.RegisteredUpload || deferSidecar ? null :
                                 mode.SidecarReplies.Where(r => r.RegisteredUpload && r.BatchId != pending.BatchId &&
                                     r.Delivery != null && (r.NativeId != null && r.Delivery.State == "delivered" ||
                                         r.NativeId == null && !r.Claimed && (r.Delivery.State == "blocked" || r.Delivery.State == "expired")))
                                     .Select(r => new { r.BatchId, Attempt = r.Delivery.Attempts.LastOrDefault() })
                                     .Where(x => x.Attempt != null).ToDictionary(x => "reply:" + x.BatchId, x => x.Attempt.Id,
                                         StringComparer.Ordinal),
                             protectedDraftTexts = sendCurrentOnly || pending == null || !pending.RegisteredUpload || deferSidecar ? null :
                                 geminiRequests.Where(r => r.GeminiQuestionReceipt == null && WebRelay.IsDirectPending(r) &&
                                         !relay.IsDirectAwaitingSend(r)).Select(r => r.Body)
                                     .Concat(mode.SidecarReplies.Where(r => r.Claimed && !r.UploadNotClicked && r.NativeId == null)
                                         .Select(r => r.Text)).Select(text => text ?? String.Empty)
                                     .Distinct(StringComparer.Ordinal).ToArray(),
                            deferSidecar, reopenAfterClose, verifyDailyOpen, requireManagedGeminiControl, historyOnly,
                            singletonCount = singleton ? (int?)requestedCount : null,
                            managedRecoveryBlocked = requireManagedGeminiControl && (mode.SidecarReplies.Any(r =>
                                r.NativeId == null && (r.ClickNativeId != null || r.Claimed && !r.UploadNotClicked)) ||
                                geminiRequests.Any(r => r.GeminiQuestionReceipt == null && WebRelay.IsDirectPending(r) &&
                                    !relay.IsDirectAwaitingSend(r))),
                            observeRegisteredUpload = kind == "observe" && sidecar &&
                                mode.SidecarReplies.Any(r => r.RegisteredUpload && r.Claimed &&
                                    !r.UploadNotClicked && r.NativeId == null),
                            selection, applyModel, preferDaily, autoReconnect = !store.IsDemo && settings.AutoReconnectGemini &&
                                !WebRelay.IsExpiredDirectReceiptOnly(direct),
                            attachmentSettleSeconds = settings.AttachmentSettleSeconds,
                            dailyBackupAfterRetries = Math.Min(ModelSettings.GeminiDailyBackupRetries, settings.GeminiRecoveryLimit),
                            autoReconnectLimit = settings.GeminiRecoveryLimit,
                            autoReconnectIntervalSeconds = settings.GeminiRecoveryInterval * 60,
                            recoveryRequestIds = !sendCurrentOnly && settings.AutoReconnectGemini ? geminiRequests.Where(r => r.GeminiQuestionReceipt != null)
                                .GroupBy(r => r.GeminiQuestionReceipt, StringComparer.Ordinal)
                                .ToDictionary(g => g.Key, g => g.Select(r => r.Id).ToArray(), StringComparer.Ordinal) : null,
                            recoveryReturnIds = !sendCurrentOnly && settings.AutoReconnectGemini && sidecar ? mode.SidecarReplies
                                .Where(r => r.NativeId != null).GroupBy(r => r.NativeId, StringComparer.Ordinal)
                                .ToDictionary(g => g.Key, g => g.Select(r => r.BatchId).OrderBy(batchId => batchId, StringComparer.Ordinal).ToArray(),
                                    StringComparer.Ordinal) : null,
                            recentUnverifiedReturn = !sendCurrentOnly && mode.SidecarReplies.Any(r => {
                                DateTimeOffset claimedAt, deadline;
                                return r.Claimed && !r.UploadNotClicked && r.NativeId == null && r.AnchorId != null &&
                                    SharedConversation.TryBeijingTime(r.ClaimedAt, out claimedAt) && claimedAt >= recentAttemptCutoff &&
                                    (!r.RegisteredUpload || SharedConversation.TryGeminiSidecarDeadline(r, out deadline) && deadline > WorkStore.Now);
                            }),
                            recentUnverifiedDirect = !sendCurrentOnly && geminiRequests.Any(r => r != direct &&
                                relay.HasUnconfirmedDirectAttemptSince(r, recentAttemptCutoff)),
                            trackingDirectory = Path.Combine(store.DirectoryPath, "shared-conversations", "original-opening"),
                            module = new ConversationWorker(store).ExtractReaderModule(false),
                            direct = direct == null ? null : relay.DirectPayload(direct) };
                    }
                    else if (args[0] == "--gemini-sidecar-status" && args.Length == 2)
                    {
                        var state = conversation.GeminiFirstState(args[1]);
                        outcome = new { Enabled = state.Sidecar && state.Enabled, ResearchDelegation = SharedConversation.GeminiDelegationEnabled(state),
                            ListeningOverride = state.CodexDelegationListeningOverride, ResearchDelegationOverride = state.GeminiResearchDelegationOverride,
                            state.LastStatus, state.ReadStatus, state.CommandStatus, state.ReviewHoldReason,
                            BaselineReady = state.Sidecar && state.Enabled && !state.SeenIds.Contains("@baseline-pending"),
                            PendingBatch = state.BatchId != null, Results = state.SidecarReplies.Count,
                            Confirmed = state.SidecarReplies.Count(r => !String.IsNullOrEmpty(r.NativeId)) };
                    }
                    else if (args[0] == "--gemini-sidecar-delegation" && args.Length == 3 && (args[2] == "on" || args[2] == "off" || args[2] == "default"))
                    {
                        conversation.ConfigureGeminiDelegation(args[1], args[2] == "default" ? (bool?)null : args[2] == "on");
                        var state = conversation.GeminiFirstState(args[1]);
                        outcome = new { ResearchDelegation = SharedConversation.GeminiDelegationEnabled(state), Override = state.GeminiResearchDelegationOverride };
                    }
                    else if (args.Length == 3 && (args[0] == "--gemini-sidecar-inspect-user" || args[0] == "--gemini-sidecar-recover-user"))
                        outcome = conversation.ReadOrRecoverGeminiUserDelegation(args[1], args[2], args[0] == "--gemini-sidecar-recover-user");
                    else if (args[0] == "--gemini-sidecar-agent" && args.Length == 4)
                    {
                        conversation.RegisterGeminiSidecarAgent(args[1], args[2], args[3]);
                        outcome = new { Registered = true };
                    }
                    else if (args[0] == "--gemini-sidecar-upload" && args.Length >= 6)
                        outcome = conversation.QueueCodexGeminiUpload(args[1], args[2], args[3], DotInputText(args[4], 12000), args.Skip(5).ToArray());
                    else if (args[0] == "--gemini-sidecar-upload-check" && args.Length == 3)
                        outcome = conversation.CheckCodexGeminiUpload(args[1], args[2]);
                    else if (args[0] == "--gemini-sidecar-upload-resume" && args.Length == 7)
                        outcome = conversation.ResumeRegisteredGeminiUpload(args[1], args[2], args[3], args[4], args[5], args[6]);
                    else if (args[0] == "--gemini-sidecar-upload-audit-finalize" && args.Length == 3)
                        outcome = new { Verified = conversation.CompleteRegisteredGeminiUploadAudit(args[1],
                            conversation.GeminiFirstBoundUrlForSettings(args[1]), args[2]) };
                    else if (args[0] == "--workbuddy-gemini-upload")
                    {
                        // Older WorkBuddy scripts may keep passing an approval ID. --source binds this batch to the workbench request it fulfills.
                        string requestSource = null;
                        var uploadFiles = new List<string>();
                        for (int i = 4; i < args.Length; i++)
                        {
                            if (args[i] == "--source" && i + 1 < args.Length) { requestSource = args[++i]; continue; }
                            if (args[i] == "--approval" && i + 1 < args.Length) { i++; continue; }
                            uploadFiles.Add(args[i]);
                        }
                        if (uploadFiles.Count < 1 || uploadFiles.Count > 10) throw new ArgumentException(SharedConversation.WorkBuddyGeminiUploadUsage);
                        outcome = conversation.QueueWorkBuddyGeminiUpload(args[1], args[2], DotInputText(args[3], 12000),
                            uploadFiles.ToArray(), requestSource);
                    }
                    else if (args[0] == "--workbuddy-gemini-upload-check")
                    {
                        if (args.Length != 3) throw new ArgumentException(SharedConversation.WorkBuddyGeminiUploadUsage);
                        outcome = conversation.CheckWorkBuddyGeminiUpload(args[1], args[2]);
                    }
                    else if (args[0] == "--gemini-sidecar-upload-not-clicked" && args.Length == 4)
                    {
                        conversation.MarkRegisteredGeminiUploadNotClicked(args[1], args[2], args[3]);
                        outcome = new { Recorded = true };
                    }
                    else if (args[0] == "--gemini-sidecar-not-clicked" && args.Length == 4)
                        outcome = new { Released = conversation.ReleaseGeminiSidecarUnclicked(args[1], args[2], args[3]) };
                    else if (args[0] == "--gemini-sidecar-claim" && args.Length >= 3 && args.Length <= 7)
                        outcome = new { Text = conversation.ClaimGeminiSidecarReply(args[1], args[2],
                            args.Length >= 4 ? args[3] : null, args.Length >= 5 && args[4] != "-" ? args[4] : null,
                            args.Length >= 6 ? args[5] : null, args.Length == 7 ? args[6] : null) };
                    else if (args[0] == "--gemini-sidecar-confirm" && args.Length == 4)
                    {
                        conversation.ConfirmGeminiSidecarReply(args[1], args[2], args[3]);
                        outcome = new { Confirmed = true };
                    }
                    else if (args[0] == "--gemini-first-state" && args.Length == 2)
                        outcome = conversation.ReadGeminiFirstExecution(args[1]);
                    else if (args[0] == "--gemini-first-read" && args.Length == 3)
                        outcome = conversation.ReadGeminiFirstBatch(args[1], args[2]);
                    else if (args[0] == "--gemini-first-receipts" && (args.Length == 3 || args.Length == 4))
                        outcome = conversation.ReadGeminiFirstReceipts(args[1], args[2], args.Length == 4 ? args[3] : null);
                    else if (args[0] == "--gemini-first-user-report" && args.Length == 5)
                    {
                        var file = new FileInfo(Path.GetFullPath(args[4]));
                        if (!file.Exists || file.Length > 256 * 1024) throw new InvalidDataException("回报文件不存在或太大。");
                        conversation.RecordGeminiUserReport(args[1], args[2], args[3],
                            json.Deserialize<GeminiUserReport>(File.ReadAllText(file.FullName)));
                        outcome = new { Recorded = true };
                    }
                    else if (args[0] == "--gemini-first-result" && args.Length == 4)
                    {
                        var file = new FileInfo(Path.GetFullPath(args[3]));
                        if (!file.Exists || file.Length > 256 * 1024)
                            throw new InvalidDataException("核查结果文件不存在或太大。");
                        conversation.CompleteGeminiFirstBatch(args[1], args[2],
                            json.Deserialize<GeminiFirstResult>(File.ReadAllText(file.FullName)));
                        outcome = new { Recorded = true };
                    }
                    else if (args[0] == "--gemini-first-claim-question" && args.Length == 4)
                        outcome = conversation.ClaimGeminiFirstQuestion(args[1], args[2], args[3]);
                    else if (args[0] == "--gemini-first-question" && args.Length == 4)
                    {
                        var file = new FileInfo(Path.GetFullPath(args[3]));
                        if (!file.Exists || file.Length > 32 * 1024)
                            throw new InvalidDataException("追问文件不存在或太大。");
                        outcome = conversation.AddGeminiFirstQuestion(args[1], args[2], File.ReadAllText(file.FullName));
                    }
                    else throw new ArgumentException("可用操作：查看工作协作状态、读取并回填当前核查批次、登记已批准方案的追问。用户批准和答复只能在工作台上登记。");
                    Write(Console.OpenStandardOutput(), json.Serialize(outcome));
                    return 0;
                }
                if (args[0].StartsWith("--conversation-", StringComparison.Ordinal))
                {
                    var coordination = new Coordination(store);
                    var conversation = new SharedConversation(store, coordination, new DispatchQueue(store));
                    object result;
                    if (args[0] == "--conversation-worker" && (args.Length == 1 || (args.Length == 2 && args[1] == "--once")))
                    {
                        if (!store.IsDemo && !ConversationWorker.BackgroundEnabled(store))
                            throw new InvalidOperationException("请先为本工作区启用后台归集。");
                        return new ConversationWorker(store).Run(args.Length == 2);
                    }
                    if (args[0]=="--conversation-monitor-provision" && (args.Length==2 || (args.Length==3 && args[2]=="--observe-group")))
                        result=new GroupMonitor(store).Provision(args[1],args.Length==3);
                    else if (args[0]=="--conversation-monitor-status" && args.Length==2)
                        result=new GroupMonitor(store).Status(args[1]);
                    else if (args[0]=="--conversation-monitor-check" && args.Length==2)
                        result=new GroupMonitor(store).CheckAgent(args[1]);
                    else if (args[0]=="--conversation-monitor-when-busy" && args.Length==5 &&
                             (args[4]=="on" || args[4]=="off"))
                        result=new GroupMonitor(store).SetTemporaryPolicy(args[1],args[2],args[3],args[4]=="on");
                    else if (args[0]=="--conversation-monitor-read" && args.Length==3)
                        result=new GroupMonitor(store).Inspect(args[1],args[2]);
                    else if (args[0]=="--conversation-monitor-pause" && args.Length==3)
                        result=new GroupMonitor(store).Disable(args[1],args[2]);
                    else if (args[0] == "--conversation-gemini-history" && (args.Length == 2 || args.Length == 3 && args[2] == "--refresh"))
                        result = conversation.ReadGeminiHistory(args[1], args.Length == 3);
                    else if (args[0] == "--conversation-timeline" && args.Length == 2)
                        result = new { Messages = conversation.Timeline(args[1]), Disagreements = conversation.Disputes(args[1]) };
                    else if (args[0] == "--conversation-timeline" && args.Length == 3 && args[2] == "--compressed")
                        result = new { Messages = conversation.CompressedTimeline(args[1]), Disagreements = conversation.Disputes(args[1]) };
                    else if (args[0] == "--conversation-group-post" && args.Length == 3)
                        result = new WorkGroupLedger(store.DirectoryPath).Snapshot(args[1], args[2], w => conversation.Timeline(w, false), ticket => WorkGroupLedger.ReadScopedTickets(args[1], new[] { ticket }, new DispatchQueue(store), coordination).SingleOrDefault());
                    else if (args[0] == "--conversation-group-handoff-preview" && args.Length == 4)
                        result = new WorkGroupLedger(store.DirectoryPath).PreviewWorkBuddyHandoff(args[1], args[2], args[3],
                            w => conversation.Timeline(w, false), ticket => WorkGroupLedger.ReadScopedTickets(args[1], new[] { ticket }, new DispatchQueue(store), coordination).SingleOrDefault());
                    else if (args[0] == "--conversation-register-gemini-generated-originals" && args.Length >= 4)
                        result = conversation.RegisterVerifiedGeminiOriginalImages(args[1], args[2], args.Skip(3).ToArray());
                    else if (args[0] == "--conversation-register-gemini-local-files" && args.Length >= 4)
                        result = conversation.RegisterGeminiLocalFiles(args[1], args[2], args.Skip(3).ToArray());
                    else if (args[0] == "--conversation-gemini-summary" && args.Length == 3)
                    {
                        System.Collections.Generic.Dictionary<string, ConversationMessage> messages;
                        conversation.Threads(args[1], out messages, saveReplyFiles: false);
                        ConversationMessage reply;
                        if (!messages.TryGetValue(args[2], out reply) || reply.Author != "Gemini")
                            throw new InvalidDataException("未找到本工作的 Gemini 回复。");
                        var task = conversation.EnsureGeminiSummary(args[1], reply);
                        result = new { task.Id, task.State };
                    }
                    else if (args[0] == "--conversation-codex-summary" && args.Length == 3)
                    {
                        System.Collections.Generic.Dictionary<string, ConversationMessage> messages;
                        conversation.Threads(args[1], out messages, saveReplyFiles: false, displayUserReports: true);
                        ConversationMessage reply;
                        if (!messages.TryGetValue(args[2], out reply) || reply.Author != "Codex")
                            throw new InvalidDataException("未找到本工作的 Codex 回复。");
                        bool alreadySummarized;
                        var task = conversation.EnsureCodexReplySummary(args[1], reply, out alreadySummarized);
                        result = task == null ? (object)new { State = "完成" } : new { task.Id, task.State };
                    }
                    else if (args[0] == "--conversation-ingest" && args.Length == 4)
                    {
                        conversation.Ingest(args[1], args[2], json.Deserialize<ConversationSource>(File.ReadAllText(args[3])));
                        result = new { Imported = true };
                    }
                    else if (args[0] == "--conversation-link-delegation" && args.Length >= 4)
                    {
                        conversation.LinkGeminiDelegation(args[1], args[2], args[3], args.Skip(4).ToArray());
                        result = new { Recorded = true };
                    }
                    else if (args[0] == "--conversation-continue" && args.Length == 4)
                        result = new { ThreadRootId = conversation.ContinueThread(args[1], args[2], args[3]) };
                    else if (args[0] == "--conversation-start" && args.Length == 4)
                    {
                        conversation.SetStart(args[1], args[2], args[3]);
                        result = new { Saved = true };
                    }
                    else if (args[0] == "--conversation-authorize" && args.Length == 2)
                    {
                        conversation.Authorize(args[1]);
                        result = conversation.Policy(args[1]);
                    }
                    else if (args[0] == "--conversation-disable" && args.Length == 1)
                    {
                        ConversationWorker.Disable(store);
                        result = new { Enabled = false };
                    }
                    else if ((args[0] == "--conversation-enable" || args[0] == "--conversation-enable-startup") && args.Length <= 3)
                    {
                        if (args.Length >= 2)
                        {
                            string config = Path.GetFullPath(args[1]);
                            if (!File.Exists(config)) throw new FileNotFoundException("找不到已登录浏览器连接配置。", config);
                            Environment.SetEnvironmentVariable("DAILY_WORK_DESK_MCP_CONFIG", config);
                        }
                        if (args.Length == 3)
                        {
                            string profile = Path.GetFullPath(args[2]);
                            if (!Directory.Exists(profile)) throw new DirectoryNotFoundException("找不到静默归集的 Chrome 登录目录。");
                            Environment.SetEnvironmentVariable(ConversationWorker.BrowserProfileVariable, profile);
                        }
                        ConversationWorker.Enable(store, args[0] == "--conversation-enable-startup");
                        result = new { Enabled = !store.IsDemo };
                    }
                    else if ((args[0] == "--conversation-plan" || args[0] == "--conversation-send") && args.Length >= 3 && args.Length <= 6)
                    {
                        bool ready = false;
                        string picked = null;
                        for (int i = 3; i < args.Length; i++)
                        {
                            if (args[i] == "--ready") ready = true;
                            else if (args[i] == "--reference" && i + 1 < args.Length) picked = args[++i];
                            else throw new ArgumentException("可选参数为 --ready 或 --reference <消息ID>。");
                        }
                        var item = conversation.Work(args[1]);
                        string recipient = SharedConversation.Receiver(args[2], null);
                        var route = conversation.Binding(item.WorkId).Contacts.Single(c => c.Agent == recipient);
                        var plan = conversation.Plan(item, args[2], recipient, picked, ready, recipient != "Codex");
                        if (args[0] == "--conversation-send" && plan.WaitReason == null && plan.Candidates.Count <= 1)
                        {
                            if (store.IsDemo) throw new InvalidDataException("演示模式请用 --conversation-plan 核对内容。");
                            string ticket = conversation.Register(item, plan, args[2], SharedConversation.Abbreviate(args[2].Trim(), 48),
                                plan.Attachments, route.Target);
                            result = new { Ticket = ticket, Recipient = recipient, Delivery = conversation.Notify(ticket, recipient) };
                        }
                        else result = new { Recipient = recipient, Target = route.Target, Wait = plan.WaitReason,
                            References = plan.Candidates.Select(r => new { r.Id, r.Author, r.Source }).ToArray(),
                            Attachments = plan.Attachments.Select(a => a.Name).ToArray(), Context = plan.Context };
                    }
                    else if (args[0] == "--conversation-dispute" && args.Length == 6)
                    {
                        conversation.RegisterDisagreement(args[1], args[2], args[3], args[4], args[5]);
                        result = new { Saved = true };
                    }
                    else throw new ArgumentException("用法：--conversation-timeline <工作ID> | --conversation-start <工作ID> <模型> <原生消息ID> | --conversation-dispute <工作ID> <消息1> <消息2> <分歧> <依据>");
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return 0;
                }
                if (args[0] == "--bridge-check" || args[0] == "--bridge-submit-file" || args[0] == "--bridge-receipt" || args[0] == "--bridge-history")
                {
                    bool submit = args[0] == "--bridge-submit-file";
                    if (args.Length != (submit ? 3 : 2))
                        throw new ArgumentException("用法：--bridge-check <工作ID> | --bridge-submit-file <工作ID> <明确授权的UTF8任务文件> | --bridge-receipt <工作ID> | --bridge-history <工作ID>");
                    var bridge = new CodexBridge(store.DirectoryPath);
                    var settings = bridge.ReadSettings(args[1]);
                    if (settings == null) throw new InvalidOperationException("此工作未配置本机 Codex Bridge。");
                    object result = submit ? bridge.Submit(settings, CodexBridge.ReadPrompt(args[2])) :
                        args[0] == "--bridge-check" ? bridge.Check(settings) : args[0] == "--bridge-history" ? (object)bridge.History(settings) : bridge.Refresh(settings);
                    Write(Console.OpenStandardOutput(), bridge.Format(result));
                    return 0;
                }
                if (args[0].StartsWith("--work-setup-", StringComparison.Ordinal))
                {
                    var coordination = new Coordination(store);
                    object result;
                    if (args[0] == "--work-setup-read" && args.Length == 2)
                        result = coordination.ReadWorkSetup(args[1]);
                    else if (args[0] == "--work-setup-claim" && args.Length == 3)
                        result = coordination.ClaimWorkSetup(args[1], args[2]);
                    else if (args[0] == "--work-setup-bind" && (args.Length == 4 || args.Length == 5))
                    {
                        coordination.BindWorkSetup(args[1], args[2], args[3], args.Length == 5 ? args[4] : null);
                        result = coordination.ReadWorkSetup(args[1]);
                    }
                    else if (args[0] == "--work-setup-block" && args.Length == 4)
                    {
                        coordination.BlockWorkSetup(args[1], args[2], args[3]);
                        result = coordination.ReadWorkSetup(args[1]);
                    }
                    else throw new ArgumentException("请指定工作编号和对话配置操作。");
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return 0;
                }
                if (args[0] == "--binding-audit")
                {
                    var positional = args.Skip(1).Where(arg => arg != "--live").ToArray();
                    bool live = args.Skip(1).Contains("--live");
                    if (positional.Length > 1 || positional.Any(arg => arg.StartsWith("--", StringComparison.Ordinal)) ||
                        args.Length != 1 + positional.Length + (live ? 1 : 0))
                        throw new ArgumentException("用法：--binding-audit [工作ID] [--live]");
                    var coordination = new Coordination(store);
                    var rows = coordination.ReadWorkBindings(positional.SingleOrDefault(), live);
                    Write(Console.OpenStandardOutput(), json.Serialize(new {
                        Scope = live ? "本机绑定与只读连接核查" : "本机配置核查", Dot = WorkBindings.Dot(live), Work = rows }));
                    return 0;
                }
                if ((args[0] == "--workbuddy-status" || args[0] == "--workbuddy-sync") && args.Length <= 2)
                {
                    var coordination = new Coordination(store);
                    var chat = new SharedConversation(store, coordination, new DispatchQueue(store));
                    string id = args.Length == 2 ? args[1] : null;
                    if (args[0] == "--workbuddy-sync" && !store.IsDemo) new WorkBuddyHistory(store).Scan(id);
                    var rows = coordination.ReadWorkBindings(id).Select(row => {
                        var contact = row.Contacts.Single(c => c.Agent == "WorkBuddy");
                        var source = contact.Dedicated ? chat.Source(row.WorkId, "WorkBuddy") : null;
                        if (source != null && contact.Target != source.Thread) source = null;
                        return new { row.WorkId, Contact = contact, State = source == null ? null : source.State,
                            SeenAt = source == null ? null : source.ObservedAt, DirectoryAligned = source != null && source.WorkBuddyDirectoryAligned,
                            MessageCount = source == null || !source.WorkBuddyDirectoryAligned || source.Messages == null ? 0 : source.Messages.Count };
                    }).ToList();
                    foreach (var row in rows) WorkBuddySessions.Probe(row.Contact, store.IsDemo);
                    Write(Console.OpenStandardOutput(), json.Serialize(rows));
                    return 0;
                }
                if (args[0] == "--screenshot" && args.Length == 2)
                {
                    string path = Path.GetFullPath(args[1]);
                    var bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
                    using (var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height))
                    using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                    {
                        graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size);
                        string directory = Path.GetDirectoryName(path);
                        if (!String.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                    }
                    var saved = new FileInfo(path);
                    string digest;
                    using (var stream = File.OpenRead(saved.FullName))
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                        digest = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                    Write(Console.OpenStandardOutput(), json.Serialize(new {
                        Path = saved.FullName, Width = bounds.Width, Height = bounds.Height,
                        Bytes = saved.Length, Sha256 = digest }));
                    return 0;
                }
                if (args[0] == "--workbuddy-publish")
                {
                    if (args.Length < 4 || args.Length > 8)
                        throw new ArgumentException("用法：--workbuddy-publish <工作ID> <正文文件> <截图路径> [--key <去重键>] [--gemini-note <UTF-8发送说明文件>]");
                    string dedupeKey = null, geminiNotePath = null;
                    for (int i = 4; i < args.Length; i++)
                    {
                        if (args[i] == "--key" && i + 1 < args.Length && dedupeKey == null) dedupeKey = args[++i];
                        else if (args[i] == "--gemini-note" && i + 1 < args.Length && geminiNotePath == null) geminiNotePath = args[++i];
                        else throw new ArgumentException("可选参数为 --key <去重键> 和 --gemini-note <UTF-8发送说明文件>，各限一次。");
                    }
                    if (store.IsDemo) throw new InvalidDataException("演示模式不投递 WorkBuddy 消息。");
                    if (geminiNotePath != null && String.IsNullOrWhiteSpace(dedupeKey))
                        throw new ArgumentException("登记截图到 Gemini 必须提供本轮去重键。");
                    string geminiNote = geminiNotePath == null ? null : DotInputText(geminiNotePath, 12000);
                    string body = DotInputText(args[2], WorkBuddyDelivery.BodyLimit);
                    string imagePath = Path.GetFullPath(args[3]);
                    var image = new FileInfo(imagePath);
                    if (!image.Exists) throw new FileNotFoundException("截图不存在。", imagePath);
                    if (image.Length > 4 * 1024 * 1024) throw new InvalidDataException("截图过大，未投递。");
                    var coordination = new Coordination(store);
                    var contacts = coordination.ReadWorkBindings(args[1]).Single().Contacts;
                    var buddy = contacts.Single(c => c.Agent == "WorkBuddy");
                    if (!buddy.Dedicated || String.IsNullOrEmpty(buddy.Target) || WorkBindings.WorkBuddyId(buddy.Target) == null)
                        throw new InvalidDataException("该工作没有专属 WorkBuddy 对话，未投递。");
                    var queue = new DispatchQueue(store);
                    var handoff = new WorkBuddyScreenshotHandoff(store.DirectoryPath, queue,
                        new SharedConversation(store, coordination, queue));
                    bool incomplete;
                    var outcome = handoff.Publish(args[1], buddy.Target, body, image.FullName, dedupeKey, geminiNote, out incomplete);
                    Write(Console.OpenStandardOutput(), json.Serialize(outcome));
                    return incomplete ? 1 : 0;
                }
                if (args[0] == "--workbuddy-delivery-report" && args.Length == 2)
                {
                    string reportKey = args[1];
                    if (String.IsNullOrWhiteSpace(reportKey)) throw new ArgumentException("请提供整点标识或去重键。");
                    var report = new DispatchQueue(store).Read()
                        .Where(item => item.Destination == "WorkBuddy" && (item.Title ?? "").Contains(reportKey))
                        .OrderBy(item => item.CreatedAt, StringComparer.Ordinal)
                        .Select(item => {
                            bool replyVerified = item.State == "待验收" || item.State == "完成";
                            return new {
                                Ticket = item.Id, WorkId = item.WorkId, Target = item.Target,
                                State = item.State, DisplayState = WorkBuddyQueuePolicy.DisplayState(item),
                                Enqueued = true, NativeDelivered = item.Delivered,
                                NativeQuestionId = item.WorkBuddyNativeQuestionId, CreatedAt = item.CreatedAt,
                                ReplyVerified = replyVerified, Incomplete = !replyVerified,
                                Receipt = item.Receipt
                            };
                        }).ToList();
                    Write(Console.OpenStandardOutput(), json.Serialize(new {
                        Key = reportKey, Enqueued = report.Count,
                        NativeDelivered = report.Count(item => item.NativeDelivered),
                        ReplyVerified = report.Count(item => item.ReplyVerified),
                        Incomplete = report.Count(item => item.Incomplete), Items = report
                    }));
                    return 0;
                }
                if (args[0] == "--workbuddy-interfaces" && args.Length == 1)
                {
                    Write(Console.OpenStandardOutput(), json.Serialize(WorkBuddyRuntime.Describe(store.DirectoryPath)));
                    return 0;
                }
                if (args[0] == "--workbuddy-paid-flash" && args.Length == 2)
                {
                    if (args[1] != "on" && args[1] != "off") throw new ArgumentException("请指定 on 或 off。");
                    var updated = WorkBuddyRuntimeSettings.Update(store.DirectoryPath, current =>
                        current.AllowPaidFlashFallback = args[1] == "on");
                    WorkBuddyRuntime.Record(store.DirectoryPath,"paid_flash",args[1]);
                    Write(Console.OpenStandardOutput(), json.Serialize(updated.Describe()));
                    return 0;
                }
                if (args[0] == "--workbuddy-interfaces-set" && args.Length == 9)
                {
                    string source = args[1], path = args[2], variable = args[3], profile = args[4], mode = args[5], transportMode = args[6];
                    int valid, retry;
                    if (!Int32.TryParse(args[7], out valid) || !Int32.TryParse(args[8], out retry))
                        throw new ArgumentException("预检有效分钟与重试分钟必须是整数。");
                    if (!WorkBuddyRuntimeSettings.AuthSources.Contains(source))
                        throw new ArgumentException("凭据接口无效。");
                    if (!WorkBuddyRuntimeSettings.FallbackModes.Contains(mode))
                        throw new ArgumentException("兜底接口无效。");
                    if (!WorkBuddyRuntimeSettings.TransportModes.Contains(transportMode))
                        throw new ArgumentException("传输接口无效。");
                    if (!WorkBuddyRuntime.IsValidTokenVariable(variable))
                        throw new ArgumentException("令牌变量名无效或占用系统保留变量。");
                    if (String.IsNullOrWhiteSpace(path) || String.IsNullOrWhiteSpace(profile))
                        throw new ArgumentException("登录态文件与 CLI 配置目录不能为空。");
                    var updated = WorkBuddyRuntimeSettings.Update(store.DirectoryPath, current => {
                        current.AuthSource = source;
                        current.AuthFilePath = path;
                        current.AuthTokenVariable = variable;
                        current.CliProfile = profile;
                        current.FallbackMode = mode;
                        current.TransportMode = transportMode;
                        current.ProbeValidMinutes = valid;
                        current.ProbeRetryMinutes = retry;
                    });
                    WorkBuddyRuntime.Record(store.DirectoryPath, "interfaces_set", updated.Describe().ToString());
                    Write(Console.OpenStandardOutput(), json.Serialize(WorkBuddyRuntime.Describe(store.DirectoryPath)));
                    return 0;
                }
                if (args[0] == "--binding-set")
                {
                    if (args.Length < 4 || args.Length > 5)
                        throw new ArgumentException("用法：--binding-set <工作ID> <Codex|Gemini|DeepSeek|WorkBuddy> <目标> [Codex 标题]");
                    var coordination = new Coordination(store);
                    coordination.SetWorkContact(args[1], args[2], args[3], args.Length == 5 ? args[4] : null);
                    var contact = coordination.ReadWorkBindings(args[1]).Single().Contacts.Single(c => c.Agent == args[2]);
                    Write(Console.OpenStandardOutput(), json.Serialize(contact));
                    return 0;
                }
                if (args[0] == "--binding-clear" && args.Length == 3)
                {
                    new Coordination(store).SaveBoundConversation(args[1], args[2], null);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Cleared = true }));
                    return 0;
                }
                if (args[0] == "--binding-repair-tabs" && args.Length == 3 &&
                    (args[2] == "Gemini" || args[2] == "DeepSeek"))
                {
                    if (args[2] == "Gemini")
                    {
                        var singleton = new ConversationWorker(store).MaintainGeminiSingleton(args[1], true);
                        Write(Console.OpenStandardOutput(), json.Serialize(singleton));
                        return singleton.VerifiedUnique ? 0 : 2;
                    }
                    var repaired = new ConversationWorker(store).RepairBoundWebTabs(args[1], args[2]);
                    Write(Console.OpenStandardOutput(), json.Serialize(repaired));
                    return 0;
                }
                if (args[0] == "--binding-open" && args.Length == 5 && args[2] == "Gemini" && args[3] == "--after-close")
                {
                    var coordination = new Coordination(store);
                    var conversation = new SharedConversation(store, coordination, new DispatchQueue(store));
                    string target = coordination.WebUrlFor(args[1], "Gemini");
                    if (store.IsDemo || target == null || target != args[4] || !conversation.PrefersDailyGemini(args[1], target))
                        throw new InvalidDataException("已关闭的网址须与该工作的日常 Chrome 绑定一致。");
                    coordination.OpenBoundConversation(args[1], "Gemini", expectedTarget: target);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Opened = true, Target = target }));
                    return 0;
                }
                if (args[0] == "--binding-open" && (args.Length == 3 || (args.Length == 4 && args[3] == "--background")))
                {
                    new Coordination(store).OpenBoundConversation(args[1], args[2], args.Length == 4);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Opened = true }));
                    return 0;
                }
                if (args[0] == "--workbuddy-dispatch-status" && args.Length == 2)
                {
                    var conversation = new SharedConversation(store, new Coordination(store), new DispatchQueue(store));
                    Write(Console.OpenStandardOutput(), json.Serialize(conversation.ReadWorkBuddyDispatchStatus(args[1])));
                    return 0;
                }
                if (args[0] == "--workbuddy-dispatch-retry" && args.Length == 3)
                {
                    var conversation = new SharedConversation(store, new Coordination(store), new DispatchQueue(store));
                    Write(Console.OpenStandardOutput(), json.Serialize(new { Scheduled = conversation.RetryWorkBuddyDispatch(args[1], args[2]) }));
                    return 0;
                }
                if (args[0] == "--workbuddy-listening")
                {
                    if (args.Length < 2 || args.Length > 3 ||
                        (args.Length == 3 && args[2] != "on" && args[2] != "off" && args[2] != "default"))
                        throw new ArgumentException("用法：--workbuddy-listening <工作ID> [on|off|default]");
                    var conversation = new SharedConversation(store, new Coordination(store), new DispatchQueue(store));
                    if (args.Length == 3)
                        conversation.SetWorkBuddyListening(args[1], args[2] == "default" ? (bool?)null : args[2] == "on");
                    Write(Console.OpenStandardOutput(), json.Serialize(new { WorkId = args[1],
                        Override = conversation.WorkBuddyListeningOverride(args[1]),
                        Enabled = conversation.WorkBuddyListeningEnabled(args[1]) }));
                    return 0;
                }
                if (args[0] == "--workbuddy-design-review-route")
                {
                    if (args.Length < 2 || args.Length > 3 || (args.Length == 3 && args[2] != "on" && args[2] != "off"))
                        throw new ArgumentException("用法：--workbuddy-design-review-route <工作ID> [on|off]");
                    var coordination = new Coordination(store);
                    if (args.Length == 3) coordination.SetWorkBuddyDesignReview(args[1], args[2] == "on");
                    var route = coordination.Route();
                    var buddy = WorkBindings.WorkBuddyContact(route, args[1]);
                    var reviewTarget = store.IsDemo ? null : Coordination.WorkBuddyDesignReviewTarget(route, args[1]);
                    Write(Console.OpenStandardOutput(), json.Serialize(new {
                        WorkId = args[1], Enabled = reviewTarget != null, buddy.Dedicated, buddy.Target }));
                    return 0;
                }
                if (args[0] == "--workbuddy-reconcile-native-retry" && args.Length == 4)
                {
                    Write(Console.OpenStandardOutput(), json.Serialize(WorkBuddyDelivery.ReconcileNativeRetry(store, args[1], args[2], args[3])));
                    return 0;
                }
                if (args[0] == "--workbuddy-desktop-claim" && args.Length == 4)
                {
                    Write(Console.OpenStandardOutput(), json.Serialize(WorkBuddyDelivery.ClaimDesktop(store, args[1], args[2], args[3])));
                    return 0;
                }
                if (args[0] == "--workbuddy-desktop-verify" && args.Length == 4)
                {
                    Write(Console.OpenStandardOutput(), json.Serialize(WorkBuddyDelivery.VerifyDesktop(store, args[1], args[2], args[3])));
                    return 0;
                }
                if (args[0] == "--work-memory-read" || args[0] == "--work-memory-set")
                {
                    var coordination = new Coordination(store);
                    if (args[0] == "--work-memory-set" && args.Length == 3) coordination.SetSharedMemory(args[1], args[2]);
                    else if (args[0] != "--work-memory-read" || args.Length != 2)
                        throw new ArgumentException("用法：--work-memory-read <工作ID> | --work-memory-set <工作ID> <获授权的共享记忆>");
                    Write(Console.OpenStandardOutput(), json.Serialize(new { WorkId = args[1], SharedMemory = coordination.ReadSharedMemory(args[1]) }));
                    return 0;
                }
                if ((args.Length == 2 && args[0] == "--codex-route-read") ||
                    (args.Length == 4 && args[0] == "--codex-route-set"))
                {
                    var coordination = new Coordination(store);
                    if (args[0] == "--codex-route-set") coordination.SetWorkContact(args[1], "Codex", args[2], args[3]);
                    var route = coordination.CodexRouteFor(args[1]);
                    Write(Console.OpenStandardOutput(), json.Serialize(route == null ? null :
                        new { WorkId = args[1], route.ThreadId, route.ThreadTitle }));
                    return 0;
                }
                if (args.Length == 3 && (args[0] == "--gemini-tab-acquire" || args[0] == "--gemini-tab-release"))
                {
                    var result = GeminiTabLease.Run(store, args[1], args[2], args[0] == "--gemini-tab-release");
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return 0;
                }
                if (args[0].StartsWith("--gemini-binding-", StringComparison.Ordinal))
                {
                    var binding = new GeminiBinding(store, new Coordination(store));
                    object result;
                    if (args[0] == "--gemini-binding-read" && args.Length == 2) result = binding.Read(args[1]);
                    else if (args[0] == "--gemini-binding-set" && args.Length == 3) result = new { DesignUrl = binding.Complete(args[1], args[2]) };
                    else if (args[0] == "--gemini-binding-block" && args.Length == 2)
                    {
                        binding.Block(args[1]);
                        result = new { Status = GeminiBinding.Blocked };
                    }
                    else throw new ArgumentException("请用 --gemini-binding-read <工作ID> 查看绑定事项。");
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return 0;
                }
                if (args[0] == "--deepseek-tab-connect" && args.Length == 3)
                {
                    var nonce = new ConversationWorker(store).RequestDeepSeekTabAttach(args[1], args[2]);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { nonce }));
                    return 0;
                }
                if (args[0] == "--deepseek-tab-connect-status" && args.Length == 4)
                {
                    var code = new ConversationWorker(store).ReadDeepSeekTabAttachStatus(args[1], args[2], args[3]);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { code }));
                    return 0;
                }
                if (args[0] == "--deepseek-direct-session" && args.Length == 5)
                {
                    var data = new ConversationWorker(store).AuthorizeDeepSeekSession(args[1], args[2], args[3], args[4]);
                    Write(Console.OpenStandardOutput(), json.Serialize(data));
                    return 0;
                }
                if (args[0].StartsWith("--gemini-", StringComparison.Ordinal) || args[0].StartsWith("--deepseek-", StringComparison.Ordinal))
                {
                    string provider = args[0].StartsWith("--deepseek-", StringComparison.Ordinal) ? "DeepSeek" : "Gemini";
                    string prefix = "--" + provider.ToLowerInvariant() + "-";
                    string action = args[0].Substring(prefix.Length);
                    var relay = new WebRelay(store, new DispatchQueue(store), new Coordination(store), provider);
                    object result;
                    if (action == "read" && args.Length == 2) result = relay.Read(args[1]);
                    else if (provider == "Gemini" && action == "queue" && (args.Length == 2 || args.Length == 3))
                        result = relay.ReadGeminiQueue(args[1],args.Length == 3 ? args[2] : null);
                    else if (action == "notify" && (args.Length == 2 || (args.Length == 3 && args[2] == "--include-existing-attachments")))
                        result = relay.Notify(args[1], args.Length == 3);
                    else if (provider == "Gemini" && action == "direct-claim" && (args.Length >= 3 && args.Length <= 6))
                        result = relay.ClaimShared(args[1], args[2], args.Length >= 4 && args[3] != "-" ? args[3] : null,
                            args.Length >= 5 ? args[4] : null, args.Length == 6 ? args[5] : null);
                    else if (provider == "Gemini" && action == "direct-not-clicked" && args.Length == 3)
                        result = new { Released = relay.ReleaseDirectUnclicked(args[1], args[2]) };
                    else if (provider == "Gemini" && action == "direct-replace-draft" && args.Length == 2)
                        result = new { Allowed = relay.CanReplaceDirectDraft(args[1]) };
                    else if (action == "claim" && args.Length == 2) result = relay.ClaimShared(args[1]);
                    else if (action == "sent" && args.Length == 3) result = relay.Sent(args[1], args[2]);
                    else if (action == "finish" && args.Length == 3) result = relay.Finish(args[1], args[2]);
                    else if (action == "finish-file" && args.Length == 3) result = relay.Finish(args[1], ReplyMarkdown.InputFile(args[2]));
                    else if (action == "visual" && args.Length == 3) result = new { Visual = relay.SaveVisual(args[1], args[2]) };
                    else if (action == "block" && args.Length == 3) result = relay.Block(args[1], args[2]);
                    else throw new ArgumentException("用 " + prefix + "read <ID> 查看事项操作指引。");
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return 0;
                }
                if (args[0].StartsWith("--coord-", StringComparison.Ordinal) || args[0].StartsWith("--assistant-", StringComparison.Ordinal))
                {
                    var coordination = new Coordination(store);
                    object result;
                    if (args[0] == "--assistant-list" && args.Length <= 2) result = coordination.ReadAssistant(args.Length == 2 ? args[1] : null);
                    else if (args[0] == "--assistant-subtasks" && args.Length == 2)
                        result = coordination.ReadSubtaskBatch(args[1]);
                    else if (args[0] == "--assistant-subtasks-plan" && args.Length == 4)
                        result = coordination.PlanSubtasks(args[1], args[2], args[3]);
                    else if (args[0] == "--assistant-subtask-claim" && args.Length == 4)
                        result = new { Allowed = coordination.ClaimSubtask(args[1], args[2], args[3]) };
                    else if (args[0] == "--assistant-subtask-report" && args.Length == 8)
                    {
                        int version;
                        if (!Int32.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out version) || version < 1)
                            throw new ArgumentException("Version 须为正整数。");
                        result = coordination.ReportSubtask(args[1], args[2], args[3], version, args[5], args[6], args[7]);
                    }
                    else if (args[0] == "--assistant-ask" && args.Length == 3)
                        result = coordination.AskUser(args[1], args[2]);
                    else if (args[0] == "--assistant-adopt" && args.Length == 4)
                        result = coordination.AdoptAssistant(args[1], args[2], args[3]);
                    else if (args[0] == "--assistant-gemini-claim" && args.Length == 3)
                        result = new { Allowed = coordination.ClaimGeminiSend(args[1], args[2]) };
                    else if (args[0] == "--assistant-document-review-enable" && args.Length == 2)
                        result = new { RequireGeminiDocumentReview = true, GeminiUrl = coordination.EnableDocumentReview(args[1]) };
                    else if (args[0] == "--assistant-document-review-read" && args.Length == 3)
                        result = coordination.ReadDocumentReview(args[1], args[2]);
                    else if (args[0] == "--assistant-document-review-upload" && args.Length == 6)
                        result = coordination.RecordDocumentReviewUpload(args[1], args[2], args[3], args[4], args[5]);
                    else if (args[0] == "--assistant-document-review" && args.Length == 7)
                        result = coordination.RecordDocumentReview(args[1], args[2], args[3], args[4], args[5], ReplyMarkdown.InputFile(args[6]));
                    else if (args[0] == "--assistant-workbuddy-review" && args.Length == 4)
                        result = coordination.QueueWorkBuddyDesignReview(args[1], args[2], ReplyMarkdown.InputFile(args[3]));
                    else if (args[0] == "--assistant-workbuddy-review-status" && args.Length == 3)
                        result = coordination.ReadWorkBuddyDesignReview(args[1], args[2]);
                    else if (args[0] == "--assistant-create-work" && args.Length == 5)
                        result = WorkStore.Record(coordination.CreateRequestedWork(args[1], args[2], args[3], args[4]));
                    else if (args[0] == "--assistant-finish-files" && args.Length >= 5)
                        result = coordination.FinishAssistantFiles(args[1], args[2], ReplyMarkdown.InputFile(args[3]), args.Skip(4).ToArray());
                    else if (args[0] == "--assistant-delivery-read" && args.Length == 3)
                        result = coordination.ReadAssistantDelivery(args[1], args[2]);
                    else if ((args[0] == "--assistant-finish" || args[0] == "--assistant-finish-file") && (args.Length == 4 || args.Length == 5))
                        result = coordination.Acknowledge(args[1], Coordination.Resolved,
                            args[0] == "--assistant-finish-file" ? ReplyMarkdown.InputFile(args[2]) : args[2],
                            String.IsNullOrWhiteSpace(args[3]) ? null : args[3], args.Length == 5 ? args[4] : null);
                    else if (args[0] == "--coord-list" && args.Length == 2) result = coordination.Read(args[1]);
                    else if (args[0] == "--coord-read" && args.Length == 2) result = coordination.Get(args[1]);
                    else if (args[0] == "--coord-read" && (args.Length == 3 || (args.Length == 5 && args[3] == "--as-thread")) && args[2] == "--with-guidance")
                        result = coordination.ReadAssistantContext(args[1], args.Length == 5 ? args[4] : null);
                    else if (args[0] == "--coord-notify" && args.Length == 2) result = coordination.Notify(args[1]);
                    else if (args[0] == "--coord-ack" && (args.Length == 4 || args.Length == 5))
                        result = coordination.Acknowledge(args[1], args[2], args[3], args.Length == 5 ? args[4] : null);
                    else throw new ArgumentException("用法：--assistant-list [工作ID] | --assistant-ask <事项ID> <问题、推荐及依据> | --assistant-create-work <事项ID> <项目> <标题> <下一步> | --assistant-finish <事项ID> <实际总结> <来源链接> [本机图片或图表JSON] | --coord-list <工作ID> | --coord-read <事项ID> [--with-guidance [--as-thread <对话ID>]] | --coord-notify <事项ID> | --coord-ack <事项ID> <阶段> <回执正文> [来源链接]");
                    Write(Console.OpenStandardOutput(), json.Serialize(result));
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--feedback")
                {
                    var entries = new DispatchQueue(store).ReadFeedback(args[1]);
                    Write(Console.OpenStandardOutput(), json.Serialize(entries.Select(WorkStore.Record).ToList()));
                    return 0;
                }
                if (args[0] == "--dot-codex-wake-relay" && args.Length == 3 &&
                    (args[2] == "inspect" || args[2] == "arm"))
                {
                    if (store.IsDemo) throw new InvalidOperationException("演示数据不向 Slack 投递。");
                    Write(Console.OpenStandardOutput(), json.Serialize(CodexDotWake.RelayGate(store, args[1], args[2] == "arm")));
                    return 0;
                }
                if (args[0] == "--dot-codex-wake-route" && args.Length == 2 && !store.IsDemo)
                {
                    Write(Console.OpenStandardOutput(), json.Serialize(new CodexDesktopRelay(store).InspectDotReceiver(args[1])));
                    return 0;
                }
                if (args[0] == "--dot-codex-wake-resolve" && args.Length == 2)
                {
                    if (store.IsDemo) throw new InvalidOperationException("演示数据没有唤醒索引。");
                    Write(Console.OpenStandardOutput(), json.Serialize(CodexDotWake.Resolve(store.DirectoryPath,args[1])));
                    return 0;
                }

                if (args[0] == "--dot-wake-input" && args.Length == 2)
                {
                    Write(Console.OpenStandardOutput(), json.Serialize(new DispatchQueue(store).ReadWakeInput(args[1])));
                    return 0;
                }
                if (args[0] == "--dot-wake-complete-text" && args.Length == 4)
                {
                    string expected = DotInputText(args[2], ReplyMarkdown.BodyLimit);
                    string reply = args[3] == "--silent" ? null : DotInputText(args[3], ReplyMarkdown.BodyLimit);
                    Write(Console.OpenStandardOutput(), json.Serialize(new DispatchQueue(store).CompleteWakeText(args[1], expected, reply)));
                    return 0;
                }
                if (args[0].StartsWith("--dot-group-", StringComparison.Ordinal))
                {
                    var queue = new DispatchQueue(store);
                    RequestItem outcome;
                    if (args[0] == "--dot-group-claim" && args.Length == 3)
                        outcome = queue.ClaimGroupDotTask(args[1], args[2]);
                    else if (args[0] == "--dot-group-finish" && args.Length >= 4)
                        outcome = queue.FinishGroupDotTask(args[1], args[2],
                            DotInputText(args[3], ReplyMarkdown.BodyLimit), args.Skip(4).ToArray());
                    else if (args[0] == "--dot-group-recover-claim" && args.Length == 4 && !store.IsDemo)
                        outcome = queue.RecoverGroupDotClaim(args[1], args[2], args[3]);
                    else throw new InvalidDataException("Dot 群聊领单、回填或恢复命令无效。");
                    if (args[0]=="--dot-group-claim")
                        Write(Console.OpenStandardOutput(), json.Serialize(new { outcome.Id, outcome.WorkId, outcome.State, outcome.Receipt,
                            GeminiHistoryCommand=GeminiHistoryCheck.Command(outcome.WorkId), GeminiHistoryUsage=GeminiHistoryCheck.Usage }));
                    else
                        Write(Console.OpenStandardOutput(), json.Serialize(new { outcome.Id, outcome.WorkId, outcome.State, outcome.Receipt }));
                    return 0;
                }
                if (args[0].StartsWith("--dot-task-", StringComparison.Ordinal) || args[0] == "--dot-execution-source")
                {
                    var queue = new DispatchQueue(store);
                    object outcome;
                    if (args[0] == "--dot-task-register-document" && args.Length == 6)
                        outcome = WorkStore.Record(queue.RegisterDotDocument(args[1], args[2], args[3],
                            DotInputText(args[4], ReplyMarkdown.BodyLimit), args[5]));
                    else if (args[0] == "--dot-task-create" && args.Length == 5)
                    {
                        var chat = new SharedConversation(store, new Coordination(store), queue);
                        System.Collections.Generic.Dictionary<string, ConversationMessage> originals;
                        if (!chat.Threads(args[1], out originals, saveReplyFiles: false).Any(t => t.Question != null && t.Question.Id == args[2]))
                            throw new InvalidDataException("请选择此工作中存在的原问题。");
                        outcome = queue.PublishDotExecution(args[1], "manual." + args[3], args[2], DotInputText(args[4], 4000));
                    }
                    else if (args[0] == "--dot-task-pending" && (args.Length == 1 || args.Length == 2))
                        outcome = queue.PendingDotTasks(args.Length == 2 ? args[1] : null).ToArray();
                    else if (args[0] == "--dot-task-chat-input" && args.Length == 2)
                        outcome = queue.ReadDotChatInput(args[1]);
                    else if (args[0] == "--dot-task-work-input" && args.Length == 3)
                        outcome = queue.ReadDotWorkInput(args[1], args[2]);
                    else if (args[0] == "--dot-task-progress" && args.Length == 6)
                        outcome = queue.RecordDotWorkProgress(args[1], args[2], args[3], args[4], DotInputText(args[5], 4000));
                    else if (args[0] == "--dot-task-get" && args.Length == 3)
                        outcome = queue.DotTask(args[1], args[2]);
                    else if (args[0] == "--dot-task-claim" && args.Length == 4)
                        outcome = queue.ClaimDotTask(args[1], args[2], args[3]);
                    else if (args[0] == "--dot-task-finish-silent" && args.Length == 4)
                        outcome = queue.FinishTaskGroupDotSilently(args[1], args[2], args[3]);
                    else if (args[0] == "--dot-task-finish" && (args.Length == 5 || args.Length == 6))
                        outcome = queue.FinishDotTask(args[1], args[2], args[3], DotInputText(args[4], ReplyMarkdown.BodyLimit),
                            args.Length == 6 ? args[5] : null);
                    else if (args[0] == "--dot-task-finish-many" && args.Length >= 7)
                        outcome = queue.FinishDotTaskFiles(args[1], args[2], args[3],
                            DotInputText(args[4], ReplyMarkdown.BodyLimit), args.Skip(5).ToArray());
                    else if (args[0] == "--dot-execution-source" && args.Length == 3)
                        outcome = new SharedConversation(store, new Coordination(store), queue).ReadDotExecutionSource(args[1], args[2]);
                    else throw new InvalidDataException("Dot 事项命令或参数不正确。");
                    Write(Console.OpenStandardOutput(), json.Serialize(outcome));
                    return 0;
                }
                if (args[0] == "--artifact-titles-refresh" && args.Length == 2)
                {
                    var chat = new SharedConversation(store, new Coordination(store), new DispatchQueue(store));
                    if (!DeepSeekArtifactTitle.HasKey) throw new InvalidOperationException("尚未设置 DEEPSEEK_API_KEY。");
                    var documents = chat.CodexOutputs(args[1]);
                    int saved = ArtifactTitle.GenerateMissing(store.DirectoryPath, documents, System.Threading.CancellationToken.None);
                    int ready = documents.Replies.Count(node => ArtifactTitle.Read(store.DirectoryPath, args[1], node.Id, ArtifactTitle.Limit) != null);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { WorkId = args[1], Total = documents.Replies.Count, Ready = ready, Saved = saved }));
                    return 0;
                }
                if (args[0] == "--dot-workbench-scan" && (args.Length == 1 || args.Length == 2))
                {
                    if (store.IsDemo) throw new InvalidOperationException("演示数据不执行正式 Dot 检查。");
                    Write(Console.OpenStandardOutput(), json.Serialize(DotWorkbench.Scan(store, reviewWorkId: args.Length == 2 ? args[1] : null)));
                    return 0;
                }
                if (args[0] == "--dot-document-refresh" && args.Length == 2)
                {
                    var coordination = new Coordination(store);
                    var chat = new SharedConversation(store, coordination, new DispatchQueue(store));
                    if (chat.DotCodexTarget(args[1]) == null)
                        throw new InvalidDataException("请指定有独占 Codex 来源的工作。");
                    var history = store.Read(WorkStore.Now.Date).History[args[1]];
                    int before = chat.CodexOutputs(args[1]).Replies.Count;
                    new ConversationWorker(store).RefreshCodexForDot(args[1]);
                    var documents = chat.CodexOutputs(args[1], history);
                    if (documents.Replies.Count != 0)
                        store.RecordDotDeliveries(args[1], history.Last().EventId, DotWorkbench.DocumentsFor(store, documents));
                    Write(Console.OpenStandardOutput(), json.Serialize(new {
                        WorkId = args[1], Before = before, After = documents.Replies.Count, documents.State
                    }));
                    return 0;
                }
                if (args[0] == "--dot-summary-pending" && (args.Length == 3 || (args.Length == 4 && args[3] == "--refresh-codex")))
                {
                    var chat = new SharedConversation(store, new Coordination(store), new DispatchQueue(store));
                    if (args.Length == 4) new ConversationWorker(store).RefreshCodexForDot(args[1]);
                    Write(Console.OpenStandardOutput(), json.Serialize(chat.DotSummaryPending(args[1], args[2])));
                    return 0;
                }
                if (args[0] == "--dot-summary-save-file" && args.Length == 5)
                {
                    if (store.IsDemo) throw new InvalidDataException("演示数据不接受 Dot 正式回写。");
                    var file = new FileInfo(args[4]);
                    if (!file.Exists || file.Length > 8192) throw new InvalidDataException("请提供不超过 8 KiB 的 UTF-8 摘要文件。");
                    var chat = new SharedConversation(store, new Coordination(store), new DispatchQueue(store));
                    var result = chat.SaveDotSummary(args[1], args[2], args[3], File.ReadAllText(file.FullName, new UTF8Encoding(false, true)));
                    Write(Console.OpenStandardOutput(), json.Serialize(new { added = result.Added, skipped = result.Skipped }));
                    return 0;
                }
                if (args.Length == 4 && args[0] == "--dot-seen")
                {
                    var result = new DispatchQueue(store).RecordDotView(args[1], args[2], args[3]);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { added = result.Added, skipped = result.Skipped }));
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
                if (args.Length == 4 && args[0] == "--clear-blocker")
                {
                    bool cleared;
                    var updated = store.ClearBlocker(args[1], args[2], args[3], out cleared);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { cleared, work = WorkStore.Record(updated) }));
                    return 0;
                }
                if (args.Length == 2 && args[0] == "--import")
                {
                    var result = store.Import(args[1]);
                    Write(Console.OpenStandardOutput(), json.Serialize(new { added = result.Added, skipped = result.Skipped }));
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
                Write(Console.OpenStandardError(), "用法：DailyWorkDesk.exe [--demo] [--summary [yyyy-MM-dd] | --clear-blocker <工作ID> <当前事件ID> <阻塞原文> | --import <文件> | --requests | --request-status <ID> <状态> <回执> | --feedback <工作ID> | --import-feedback <文件> | --workbuddy-delivery-report <整点标识> | --dot-seen <工作ID> <回执ID> <查看时间> | --dot-task-pending [工作ID] | --dot-task-claim <工作ID> <事项ID> <领取GUID> | --dot-task-finish <工作ID> <事项ID> <领取GUID> <UTF8结果文件> <交付文件>]");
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
