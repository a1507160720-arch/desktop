using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Threading;

namespace DailyWorkDesk
{
    // Manages the long-lived browser web backend (--gemini-session) as part of the
    // production upgrade lifecycle. Scope is strictly the local installation: the
    // python process must be a --gemini-session whose reader module lives under this
    // install's data/shared-conversations directory and whose executable argument is
    // this install's DailyWorkDesk.exe. No Chrome tab or page is touched here.
    internal sealed class WebBackendStatus
    {
        internal int ProcessId;
        internal string ModulePath;
        internal string ModuleHash;
        internal string ExpectedHash;
        internal string State; // "absent", "multiple", "running-current", "running-stale", "updating", "unknown"
        internal string Detail;
        internal string CommandLine;  // captured once for immutable launch-identity parsing
        internal string LaunchHash;   // module hash encoded in the live process command line (start identity)
        internal string Handshake;    // "ok" | "busy" | "absent" | "error" | "not-checked"
        internal bool MatchesExpected { get { return State == "running-current"; } }
    }

    internal static class WebBackendLifecycle
    {
        internal const string SessionArgument = "--gemini-session";

        internal static string ShortHash(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                using (var sha = new System.Security.Cryptography.SHA256CryptoServiceProvider())
                    return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").Substring(0, 16);
            }
            catch { return null; }
        }

        private static string Hex(byte[] bytes)
        {
            return BitConverter.ToString(bytes).Replace("-", "");
        }

        internal static string NormalizeHash(string value)
        {
            if (String.IsNullOrEmpty(value)) return null;
            string hex = System.Text.RegularExpressions.Regex.Replace(value, "[^0-9A-Fa-f]", "");
            return hex.Length >= 16 ? hex.Substring(0, 16).ToUpperInvariant() : null;
        }

        // The expected reader version comes from the module embedded in the CURRENT
        // official EXE, not from whichever file happens to be newest on disk.
        internal static string EmbeddedReaderModuleHash()
        {
            byte[] body, rendering;
            using (var stream = typeof(WebBackendLifecycle).Assembly.GetManifestResourceStream(
                "DailyWorkDesk.ConversationWebReader.py"))
            using (var content = new MemoryStream())
            {
                if (stream == null) return null;
                stream.CopyTo(content);
                body = content.ToArray();
            }
            using (var stream = typeof(WebBackendLifecycle).Assembly.GetManifestResourceStream(
                "DailyWorkDesk.GeminiBackgroundRendering.cjs"))
            using (var content = new MemoryStream())
            {
                if (stream == null) return null;
                stream.CopyTo(content);
                rendering = content.ToArray();
            }
            using (var sha = new System.Security.Cryptography.SHA256CryptoServiceProvider())
                body = body.Concat(Encoding.UTF8.GetBytes("\n# Rendering adapter: " +
                    Hex(sha.ComputeHash(rendering)) + "\n")).ToArray();
            using (var sha = new System.Security.Cryptography.SHA256CryptoServiceProvider())
                return Hex(sha.ComputeHash(body));
        }

        // The module filename is fixed at backend launch and carries the embedded
        // module hash. Hashing the path's CURRENT file contents would be wrong.
        internal static string LaunchHashFromCommand(string command)
        {
            if (String.IsNullOrEmpty(command)) return null;
            var quoted = System.Text.RegularExpressions.Regex.Match(command,
                @"""[^""]*ConversationWebReader-([0-9A-Fa-f]{64})\.py""",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (quoted.Success) return quoted.Groups[1].Value.ToUpperInvariant();
            var plain = System.Text.RegularExpressions.Regex.Match(command,
                @"ConversationWebReader-([0-9A-Fa-f]{64})\.py",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return plain.Success ? plain.Groups[1].Value.ToUpperInvariant() : null;
        }

        internal static string ClassifyVersion(string expectedHash, string launchHash,
            string handshakeStatus, string handshakeHash)
        {
            string expected = NormalizeHash(expectedHash);
            string launch = NormalizeHash(launchHash);
            string handshake = NormalizeHash(handshakeHash);
            bool handshakeOk = String.Equals(handshakeStatus, "ok", StringComparison.OrdinalIgnoreCase);
            if (expected == null) return "unknown";
            if (launch == null)
                return handshakeOk && handshake != null
                    ? (String.Equals(handshake, expected, StringComparison.Ordinal)
                        ? "running-current" : "running-stale")
                    : "unknown";
            if (handshakeOk && handshake != null &&
                !String.Equals(handshake, launch, StringComparison.Ordinal))
                return "unknown"; // launch identity and live handshake disagree
            return String.Equals(launch, expected, StringComparison.Ordinal)
                ? "running-current" : "running-stale";
        }

        // Locate the one backend that belongs to this installation. A process qualifies only
        // when all three identity checks pass; otherwise it is left untouched.
        // Ask the running backend which module it actually loaded. Returns null if the
        // backend is absent or does not support the handshake (older build).
        internal static string RunningModuleHash(string installExe, string sharedDirectory)
        {
            return PythonBackendProbe.RunningModuleHash(installExe, sharedDirectory);
        }

        internal static WebBackendStatus Inspect(string installExe, string sharedDirectory)
        {
            string dataDir = Directory.GetParent(sharedDirectory).FullName;
            string installExeFull = Path.GetFullPath(installExe).TrimEnd(Path.DirectorySeparatorChar);
            string sharedFull = Path.GetFullPath(sharedDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var candidates = new List<WebBackendStatus>();
            try
            {
                using (var search = new ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'python.exe'"))
                foreach (ManagementObject row in search.Get())
                {
                    string command = row["CommandLine"] == null ? "" : row["CommandLine"].ToString();
                    if (!command.Contains(SessionArgument)) continue;
                    string module = ReaderModuleFromCommand(command);
                    if (String.IsNullOrEmpty(module)) continue;
                    string moduleFull;
                    try { moduleFull = Path.GetFullPath(module).TrimEnd(Path.DirectorySeparatorChar); }
                    catch { continue; }
                    if (!moduleFull.StartsWith(sharedFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                    if (command.IndexOf(installExeFull, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    candidates.Add(new WebBackendStatus {
                        ProcessId = Convert.ToInt32(row["ProcessId"], CultureInfo.InvariantCulture),
                        ModulePath = moduleFull,
                        CommandLine = command
                    });
                }
            }
            catch (Exception error) { return new WebBackendStatus { State = "unknown", Detail = error.Message }; }

            if (candidates.Count == 0) return new WebBackendStatus { State = "absent", Detail = "no local backend process" };
            if (candidates.Count > 1)
                return new WebBackendStatus { State = "multiple", Detail = "multiple local backend processes", ProcessId = candidates[0].ProcessId };
            var found = candidates[0];
            string expectedFull = EmbeddedReaderModuleHash();
            found.ExpectedHash = NormalizeHash(expectedFull);
            // Primary authority: the module hash embedded in the LIVE process's launch
            // command line. Its filename cannot change after launch, so a replaced file
            // on disk can no longer masquerade as the running version.
            string launchFull = LaunchHashFromCommand(found.CommandLine);
            found.LaunchHash = NormalizeHash(launchFull);
            found.ModuleHash = found.LaunchHash;
            // Independent read-only health is corroboration only. A busy/absent handshake
            // is never a version mismatch; the tray refuses "normal/pending update" on it.
            var health = PythonBackendProbe.ReadOnlyHealth(installExe, sharedDirectory);
            found.Handshake = health.Status;
            string handshakeHash = NormalizeHash(health.ModuleHash);
            found.State = ClassifyVersion(expectedFull, launchFull, health.Status, health.ModuleHash);
            if (found.LaunchHash != null)
            {
                found.Detail = "launch-identity/embedded-exe" +
                    (found.State == "unknown" && health.Status == "ok"
                        ? " disagreement launch=" + found.LaunchHash + " handshake=" + (handshakeHash ?? "-") : "");
                if (found.ModuleHash == null) found.ModuleHash = handshakeHash;
                return found;
            }
            found.ModuleHash = handshakeHash;
            found.Detail = found.State == "unknown"
                ? "no trustworthy version: identity=- handshake=" + health.Status
                : "loaded-handshake/embedded-exe";
            return found;
        }

        private static string ReaderModuleFromCommand(string command)
        {
            // The first token that names an embedded reader module under shared-conversations.
            foreach (string token in command.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string value = token.Trim('"');
                if (value.IndexOf("ConversationWebReader-", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    value.EndsWith(".py", StringComparison.OrdinalIgnoreCase)) return value;
            }
            return null;
        }

        // Upgrade only a verified local backend. Returns the final status; on failure the
        // original process is left stopped and the caller receives an explicit error to roll back.
        internal static WebBackendStatus Upgrade(string installExe, string sharedDirectory, Action<string> trace = null)
        {
            if (trace == null) trace = _ => { };
            var before = Inspect(installExe, sharedDirectory);
            trace("inspect pid=" + before.ProcessId + " state=" + before.State +
                  " runtimeHash=" + (before.ModuleHash ?? "-") + " expectedHash=" + (before.ExpectedHash ?? "-"));
            if (before.State == "unknown" || before.State == "absent")
            {
                trace("refuse upgrade: " + before.Detail);
                return new WebBackendStatus { State = before.State, Detail = "refuse upgrade: " + before.Detail, ProcessId = before.ProcessId };
            }
            if (before.State == "running-current")
            {
                trace("no upgrade needed (runtime version current)");
                return before;
            }
            int oldPid = before.ProcessId;
            try
            {
                var old = Process.GetProcessById(oldPid);
                old.Kill();
                if (!old.WaitForExit(8000))
                    return new WebBackendStatus { State = "unknown", ProcessId = oldPid, Detail = "old backend did not exit" };
            }
            catch (ArgumentException) { /* already exited */ }
            catch (Exception error)
            {
                trace("stop failed: " + error.Message);
                return new WebBackendStatus { State = "unknown", ProcessId = oldPid, Detail = "stop failed: " + error.Message };
            }
            trace("stopped old pid=" + oldPid + " confirmed=" + (Process.GetProcesses().All(p => p.Id != oldPid)));
            // The web backend is demand-started: a fresh client connection re-launches it with
            // the embedded reader module. Verify by asking the EXE to open a bound session.
            Thread.Sleep(600);
            var launched = WorkbenchBrowserProbe.EnsureBackend(installExe, sharedDirectory);
            if (!launched)
                return new WebBackendStatus { State = "unknown", ProcessId = 0, Detail = "new backend did not start" };
            // The demand-started backend may need a couple of seconds to bind its named pipe
            // and answer the runtime version handshake. Poll briefly before declaring failure;
            // otherwise an "absent" snapshot gets mislabelled as a version mismatch (observed
            // 21:54:45 absent vs backend actually up at 21:54:47).
            WebBackendStatus after = null;
            for (int attempt = 1; attempt <= 3; ++attempt)
            {
                Thread.Sleep(attempt == 1 ? 1200 : 1000);
                after = Inspect(installExe, sharedDirectory);
                trace("after attempt=" + attempt + " pid=" + after.ProcessId + " state=" + after.State +
                      " runtimeHash=" + (after.ModuleHash ?? "-") + " expectedHash=" + (after.ExpectedHash ?? "-"));
                if (after.State != "absent") break;
            }
            if (after.State == "running-current")
            {
                trace("OK pidBefore=" + oldPid + " pidAfter=" + after.ProcessId + " runtimeVersionVerified");
                return after;
            }
            // Distinguish "backend never came up" from "backend up but wrong module".
            string failure = after.State == "absent" ? "backend-not-started" :
                             after.State == "running-stale" ? "version mismatch" :
                             "backend-state-" + after.State;
            trace("FAILED " + failure + " state=" + after.State + " pid=" + after.ProcessId);
            return new WebBackendStatus { State = "unknown", ProcessId = after.ProcessId,
                Detail = failure + " after upgrade: state=" + after.State + " " + after.Detail };

        }
    }

    // Sends a read-only version handshake to the running backend over its local named pipe.
    // The pipe identity matches Python session_address(config, profile, executable).
    internal static class PythonBackendProbe
    {
        internal sealed class Health
        {
            internal string Status = "absent"; // "ok" | "busy" | "absent"
            internal string ModuleHash;
        }

        // Independent, read-only version health. The reader subcommand connects only to an
        // already-running pipe: it never starts a backend and never opens Chrome. A busy
        // serialized listener reports Status="busy"; it is NOT a version mismatch and NOT a
        // proof of "current". Real bounded timeout: async reads + WaitForExit + Kill.
        internal static Health ReadOnlyHealth(string installExe, string sharedDirectory)
        {
            var result = new Health();
            string config, profile, module;
            // Reuse the live process's own launch identity (config/profile/module from its
            // command line). No backend is spawned; all three come from an existing process.
            if (!TryReadBackendIdentity(sharedDirectory, out config, out profile, out module)) return result;
            string python = Environment.GetEnvironmentVariable("DAILY_WORK_DESK_PYTHON") ?? "python.exe";
            string arguments = Quote(module) + " --backend-version-health " + Quote(config) + " " +
                Quote(profile) + " " + Quote(installExe);
            try
            {
                var start = new ProcessStartInfo(python, arguments) {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                using (var process = Process.Start(start))
                {
                    // ReadToEndAsync first: a synchronous ReadToEnd before WaitForExit makes the
                    // 12s/20s timeout meaningless when the child stalls. Kill on timeout.
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(9000))
                    {
                        try { process.Kill(); } catch { }
                        result.Status = "busy";
                        return result;
                    }
                    string output = stdout.Result;
                    if (String.IsNullOrWhiteSpace(output)) { result.Status = "absent"; return result; }
                    var doc = new System.Web.Script.Serialization.JavaScriptSerializer()
                        .Deserialize<Dictionary<string, object>>(output);
                    object status, hash;
                    if (doc != null && doc.TryGetValue("Status", out status) && status != null)
                        result.Status = status.ToString();
                    if (doc != null && doc.TryGetValue("ModuleHash", out hash) && hash != null)
                        result.ModuleHash = hash.ToString();
                    return result;
                }
            }
            catch { return result; }
        }

        // Legacy handshake retained for compatibility. No longer used as the sole version
        // authority by Inspect: a null result there used to be misreported as stale.
        internal static string RunningModuleHash(string installExe, string sharedDirectory)
        {
            var health = ReadOnlyHealth(installExe, sharedDirectory);
            return health.Status == "ok" ? health.ModuleHash : null;
        }

        private static bool TryReadBackendIdentity(string sharedDirectory, out string config, out string profile, out string module)
        {
            config = profile = module = null;
            string sharedFull = Path.GetFullPath(sharedDirectory).TrimEnd(Path.DirectorySeparatorChar);
            using (var search = new ManagementObjectSearcher(
                "SELECT CommandLine FROM Win32_Process WHERE Name = 'python.exe'"))
            foreach (ManagementObject row in search.Get())
            {
                string command = row["CommandLine"] == null ? "" : row["CommandLine"].ToString();
                if (!command.Contains(WebBackendLifecycle.SessionArgument)) continue;
                string[] tokens = command.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                int flag = Array.FindIndex(tokens, t => t == WebBackendLifecycle.SessionArgument);
                if (flag < 0 || flag + 3 >= tokens.Length) continue;
                string candidate = tokens[1].Trim('"');
                string candidateFull;
                try { candidateFull = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar); }
                catch { continue; }
                if (!candidateFull.StartsWith(sharedFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                module = candidate;
                config = tokens[flag + 1].Trim('"');
                profile = tokens[flag + 2].Trim('"');
                return true;
            }
            return false;
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }
    }

    // Starts a fresh backend by triggering the demand-started --gemini-session via a
    // bound sidecar observe. Work/target come from this install's binding config; no hard-coded id.
    internal static class WorkbenchBrowserProbe
    {
        private sealed class Route
        {
            public string WorkId;
            public string Gemini;
        }

        internal static bool EnsureBackend(string installExe, string sharedDirectory)
        {
            var route = FirstBoundRoute(sharedDirectory);
            if (route == null) return false;
            try
            {
                string arguments = "--gemini-sidecar-session " + route.WorkId + " " +
                    Quote(route.Gemini) + " observe -";
                var start = new ProcessStartInfo(installExe, arguments) {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                using (var process = Process.Start(start))
                {
                    // Async read first so WaitForExit(25000) is a real bound even if the
                    // demand-start handshake stalls; kill on timeout instead of hanging.
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(25000))
                    {
                        try { process.Kill(); } catch { }
                        return false;
                    }
                    return !String.IsNullOrWhiteSpace(stdout.Result);
                }
            }
            catch { return false; }
        }

        private static Route FirstBoundRoute(string sharedDirectory)
        {
            string dataDir = Directory.GetParent(sharedDirectory).FullName;
            string path = Path.Combine(dataDir, "coordination-route.json");
            if (!File.Exists(path)) return null;
            try
            {
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer {
                    MaxJsonLength = 8 * 1024 * 1024, RecursionLimit = 32 };
                var doc = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
                object routes;
                if (doc == null || !doc.TryGetValue("WorkRoutes", out routes) || routes == null) return null;
                foreach (KeyValuePair<string, object> entry in (Dictionary<string, object>)routes)
                {
                    var work = entry.Value as Dictionary<string, object>;
                    if (work == null) continue;
                    object gemini;
                    if (!work.TryGetValue("Gemini", out gemini) || gemini == null) continue;
                    string target = gemini.ToString();
                    if (!target.StartsWith("https://gemini.google.com/app/", StringComparison.OrdinalIgnoreCase)) continue;
                    return new Route { WorkId = entry.Key, Gemini = target };
                }
            }
            catch { }
            return null;
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }
    }

    // Deployment entry point: called on official launch so a new EXE automatically
    // retires the old web backend and starts one matching the release. Records a
    // PID-before/after, runtime-version-verified trace in the data directory.
    internal static class WebBackendDeployment
    {
        internal static void UpgradeOnLaunch(string installExe, string sharedDirectory, string dataDirectory)
        {
            string log = Path.Combine(dataDirectory, "web-backend-upgrade.log");
            Action<string> trace = line => {
                try { File.AppendAllText(log, DateTime.Now.ToString("o") + " " + line + Environment.NewLine); }
                catch { }
            };
            trace("launch upgrade-exe=" + installExe);
            var result = WebBackendLifecycle.Upgrade(installExe, sharedDirectory, trace);
            trace("result state=" + result.State + " pid=" + result.ProcessId + " detail=" + result.Detail);
        }
    }
}
