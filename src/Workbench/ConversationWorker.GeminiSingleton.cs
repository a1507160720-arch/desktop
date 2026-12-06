using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    internal sealed class GeminiSingletonResult
    {
        public string WorkId { get; set; }
        public string Target { get; set; }
        public string Mode { get; set; }
        public string Profile { get; set; }
        public Dictionary<string, object> Before { get; set; }
        public object Fix { get; set; }
        public bool VerifiedUnique { get; set; }
        public string Control { get { return "not-verified"; } }
        public string Detail { get; set; }
        public bool UsedForegroundInventory { get; set; }
        public string ForegroundRestore { get; set; }
    }

    internal sealed class GeminiManagedControlReport
    {
        public string WorkId { get; set; }
        public bool Required { get; set; }
        public string Route { get; set; }
        public string Binding { get; set; }
        public string CheckedAt { get; set; }
        public string Lease { get; set; }
        public string Policy { get { return "background-only"; } }
        public bool AutomaticForeground { get { return false; } }
        public int? Inventory { get; set; }
        public object ControlProof { get; set; }
        public string State { get; set; }
        public GeminiDiagnosticEntry[] Recent { get; set; }
        public DailyGeminiTabHealth DailyTabHealth { get; set; }
    }

    internal sealed partial class ConversationWorker
    {
        private readonly Dictionary<string, DateTime> managedMaintenanceDue = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        private void MaintainSelectedGeminiInBackground(string workId, string target)
        {
            // Only the explicitly opted-in work can request a missing page in background.
            // Reuse the existing work sweep and configurable reconnect interval.
            if (!coordination.RequiresManagedGeminiControl(workId) || chat.PrefersDailyGemini(workId, target)) return;
            var settings = ModelSettings.Read(work.DirectoryPath);
            var key = workId + "|" + target;
            DateTime next;
            var now = DateTime.UtcNow;
            if (managedMaintenanceDue.TryGetValue(key, out next) && next > now) return;
            managedMaintenanceDue[key] = now.AddMinutes(settings.GeminiRecoveryInterval);
            MaintainGeminiSingleton(workId, true, target);
        }

        private static int? InventoryCount(Dictionary<string, object> evidence)
        {
            var count = Get(evidence, "BoundTabCount");
            return true.Equals(Get(evidence, "UrlVerified")) && count is int ? (int?)count : null;
        }

        private Dictionary<string, object> GeminiBindingInventory(string target, string profile, string operation, bool foreground, bool visibleInventory = true)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DAILY_WORK_DESK_PYTHON") ?? "python.exe",
                Quote(ExtractReaderModule(true)) + " " + operation + " " + Quote(target) + " " +
                Quote(profile.TrimEnd(Path.DirectorySeparatorChar)) + (foreground ? " --auto-foreground" : "") + (operation == "--binding-preflight" ? " --exhaustive --control-proof" + (visibleInventory ? "" : " --background-only") : "") +
                (operation == "--binding-singleton-cdp" ? " " + Quote(Path.Combine(work.DirectoryPath, "shared-conversations", "original-opening")) : ""))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            using (var process = Process.Start(start))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(45000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    throw new IOException("绑定原页操作回执待核对；请先重新清点，不要盲目重试。");
                }
                string raw = output.GetAwaiter().GetResult();
                if (process.ExitCode != 0 || String.IsNullOrWhiteSpace(raw))
                    throw new IOException("绑定原页未返回结构化核对结果。" + errors.GetAwaiter().GetResult().Trim());
                return json.Deserialize<Dictionary<string, object>>(raw);
            }
        }

        internal GeminiManagedControlReport ManagedGeminiControl(string workId, bool? enabled)
        {
            var item = chat.Work(workId);
            string target = chat.GeminiFirstBoundUrlForSettings(workId);
            bool daily = target != null && chat.PrefersDailyGemini(workId, target);
            string profile = target == null ? null : daily ? DailyChromeProfile() : BrowserProfile("Gemini");
            Dictionary<string, object> inventory = null;
            if (!work.IsDemo && !daily && !String.IsNullOrWhiteSpace(profile) && Directory.Exists(profile))
            {
                try { inventory = GeminiBindingInventory(target, profile, "--binding-preflight", false, visibleInventory: false); }
                catch (IOException) { }
                catch (System.ComponentModel.Win32Exception) { }
                catch (UnauthorizedAccessException) { }
            }
            bool ready = !work.IsDemo && !daily && target != null && Str(inventory, "Inventory") == "cdp";
            if (enabled.HasValue)
            {
                if (enabled.Value && (!ready || chat.GeminiBrowserRouteOverride(workId, target) != false))
                    throw new InvalidDataException("先在该工作的归集设置明确选用专用 Chrome，并配置可核实的全量后台清单。日常 Chrome 不支持受管控制。");
                if (enabled.Value && (chat.PrefersDailyGemini(workId, target) || BrowserProfile("Gemini") != profile))
                    throw new InvalidDataException("专用浏览器通道已变化，未保存。");
                coordination.SetManagedGeminiControl(workId, target, enabled.Value);
            }
            string bindingState = chat.Binding(workId).Contacts.Single(c => c.Agent == "Gemini").Status;
            var source = daily ? chat.Source(workId, "Gemini") : null;
            var health = source != null && source.Thread == target && source.DailyTabHealth != null &&
                source.DailyTabHealth.Target == target ? source.DailyTabHealth : null;
            return new GeminiManagedControlReport { DailyTabHealth = health, WorkId = item.WorkId, Required = coordination.RequiresManagedGeminiControl(workId),
                Route = target == null ? "unbound" : daily ? "daily-unsupported" : "dedicated",
                Binding = target != null ? "exclusive" : bindingState == "与其他工作共用" ? "conflict" : "unbound",
                CheckedAt = WorkStore.Now.ToString("o"),
                Lease = target == null ? "未检查" : GeminiTabLease.Inspect(work, target, daily) == GeminiTabLease.Available ? "空闲" : "占用或待核对",
                Inventory = InventoryCount(inventory), ControlProof = Get(inventory, "ControlProof"),
                State = ready ? "dedicated-inventory-verified" : "managed-channel-not-ready",
                Recent = chat.GeminiDeliveryDiagnostics(workId, target) };
        }

        private bool HasUnconfirmedGeminiSend(string workId, string target)
        {
            var queue = new DispatchQueue(work);
            var relay = new WebRelay(work, queue, coordination);
            var incoming = queue.Read().Any(item => item.WorkId == workId && item.Target == target &&
                item.State == "处理中" && WebRelay.IsDirectPending(item) && !relay.IsDirectAwaitingSend(item));
            return incoming || chat.GeminiFirstState(workId).SidecarReplies.Any(item =>
                item.NativeId == null && (item.ClickNativeId != null || item.Claimed && !item.UploadNotClicked &&
                (item.Delivery == null || item.Delivery.State != "waiting" && item.Delivery.State != "preparing")));
        }

        internal GeminiSingletonResult MaintainGeminiSingleton(string workId, bool fix, string expectedTarget = null, bool allowForeground = false)
        {
            const string operation = "--binding-preflight";
            string target = chat.GeminiFirstBoundUrlForSettings(workId);
            if (work.IsDemo || target == null || coordination.WebUrlFor(workId, "Gemini") != target)
                throw new InvalidDataException("请先配置该工作的专属 Gemini 原对话。");
            if (expectedTarget != null && expectedTarget != target)
                throw new InvalidDataException("保存的 Gemini 绑定已变化，未操作原页。");
            bool daily = chat.PrefersDailyGemini(workId, target);
            string profile = daily ? DailyChromeProfile() : BrowserProfile("Gemini");
            if (String.IsNullOrWhiteSpace(profile) || !Directory.Exists(profile))
                throw new InvalidDataException("找不到已配置的 Chrome 登录环境。");
            var outcome = new GeminiSingletonResult { WorkId = workId, Target = target, Profile = profile, ForegroundRestore = "not-needed",
                Mode = daily ? "daily" : "dedicated" };
            Func<bool> routeMatches = () => chat.GeminiFirstBoundUrlForSettings(workId) == target &&
                chat.PrefersDailyGemini(workId, target) == daily && (daily || BrowserProfile("Gemini") == profile);
            using (var gate = new Mutex(false, @"LocalDailyWorkDesk.GeminiSingleton." + DispatchQueue.DotHash(profile.ToUpperInvariant())))
            {
                bool held;
                try { held = gate.WaitOne(0); }
                catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("该 Chrome 环境正在核对绑定原页。");
                string owner = null;
                try
                {
                    var before = GeminiBindingInventory(target, profile, operation, false, visibleInventory: false);
                    if (!InventoryCount(before).HasValue && daily && allowForeground)
                        before = GeminiBindingInventory(target, profile, operation, true);
                    outcome.Before = before;
                    outcome.UsedForegroundInventory = true.Equals(Get(before, "AutoForeground"));
                    outcome.ForegroundRestore = Str(before, "ForegroundRestore") ?? "unknown";
                    var count = InventoryCount(before);
                    outcome.VerifiedUnique = routeMatches() && count == 1;
                    if (!fix) return outcome;
                    if (outcome.VerifiedUnique)
                    {
                        outcome.Fix = new { Opened = false, Changed = false, State = "already-unique", After = before };
                        return outcome;
                    }

                    string error = null;
                    var after = before;
                    bool attempted = false;
                    if (!routeMatches()) error = "绑定或 Chrome 通道已变化。";
                    else if (!count.HasValue) error = "无法核实当前标签数量，未打开或关闭页面。";
                    else
                    {
                        string token = Guid.NewGuid().ToString("D");
                        var lease = GeminiTabLease.Run(work, target, token, false, processScoped: true,
                            purpose: GeminiTabLease.RecoveryUse, daily: daily);
                        if (!lease.Allowed) error = "绑定原页正被使用，保留所有标签。";
                        else
                        {
                            owner = token;
                            if (!routeMatches()) error = "绑定或 Chrome 通道已变化。";
                            else if (HasUnconfirmedGeminiSend(workId, target)) error = "仍有未确认的 Gemini 发送，保留所有标签。";
                            else
                            {
                                attempted = true;
                                try
                                {
                                    if (String.Equals(Str(before, "Inventory"), "cdp", StringComparison.Ordinal))
                                        after = GeminiBindingInventory(target, profile, "--binding-singleton-cdp", false);
                                    else if (daily)
                                    {
                                        OpenDailyOriginal(workId, target, singletonCount: count.Value);
                                        after = GeminiBindingInventory(target, profile, operation, false, visibleInventory: false);
                                        // Do not bring Chrome forward again after the initial inventory.
                                    }
                                    else error = "原页无可核实的后台操作入口，未改变标签。";
                                }
                                catch (IOException ex) { error = ex.Message; after = null; }
                                catch (InvalidDataException ex) { error = ex.Message; after = null; }
                            }
                        }
                    }
                    outcome.VerifiedUnique = routeMatches() && InventoryCount(after) == 1;
                    if (!outcome.VerifiedUnique && error == null)
                        error = after == null ? "操作回执待核对。" : Str(after, "Detail") ?? "未核实唯一原页。";
                    outcome.Detail = error;
                    outcome.Fix = new { Opened = outcome.VerifiedUnique && count == 0,
                        Changed = outcome.VerifiedUnique && count != 1,
                        State = outcome.VerifiedUnique ? "unique-verified" : attempted ? "verify-required" : "not-changed",
                        Error = error, After = after };
                    return outcome;
                }
                finally
                {
                    try { if (owner != null) GeminiTabLease.Run(work, target, owner, true); }
                    finally { gate.ReleaseMutex(); }
                }
            }
        }
    }
}
