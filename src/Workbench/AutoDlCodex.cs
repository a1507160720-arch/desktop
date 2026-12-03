using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace DailyWorkDesk
{
    internal static class AutoDlCodex
    {
        private const string PipeVariable = "DAILYWORKDESK_AUTODL_ASKPASS";
        private const string PromptVariable = "DAILYWORKDESK_AUTODL_PROMPT";
        private const string PipePrefix = "DailyWorkDesk.AutoDL.";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        internal static object Read(WorkStore store, string workId, string thread)
        {
            RequireBinding(store, workId, thread);
            var settings = AutoDlSettings.ForStore(store.DirectoryPath, store.IsDemo);
            string source;
            var command = settings.ReadCommand(out source);
            string passwordState;
            try { passwordState = settings.ReadPassword(command) == null ? "missing" : "ready"; }
            catch (InvalidDataException) { passwordState = "unreadable"; }
            return new { WorkId = workId, SshCommand = command, Source = command == null ? null : source,
                PasswordState = passwordState };
        }

        internal static int Run(WorkStore store, string workId, string thread, string remoteCommand)
        {
            RequireBinding(store, workId, thread);
            if (String.IsNullOrWhiteSpace(remoteCommand))
                throw new InvalidDataException("请输入本轮需要执行的远程命令。");
            var settings = AutoDlSettings.ForStore(store.DirectoryPath, store.IsDemo);
            var command = settings.ReadCommand();
            if (command == null) throw new InvalidDataException("请在工作台设置的 AutoDL 页设置当前实例。");
            string key = store.IsDemo ? null : settings.IdentityFileFor(command);
            string password;
            try { password = settings.ReadPassword(command); }
            catch (InvalidDataException) { if (key == null) throw; password = null; }
            if (key == null && password == null)
                throw new InvalidDataException("请在工作台设置的 AutoDL 页核对专用身份文件或保存当前实例密码。");
            var endpoint = Regex.Match(command, @"\Assh -p (?<port>[0-9]{1,5}) (?<target>[A-Za-z0-9_.-]+@[A-Za-z0-9.-]+)\z");
            if (!endpoint.Success) throw new InvalidDataException("已保存的 SSH 指令无效。");
            string target = endpoint.Groups["target"].Value;
            string hostname = target.Substring(target.IndexOf('@') + 1);
            string port = endpoint.Groups["port"].Value;

            string extraTrustOptions = "";
            var sshDirectory = Path.Combine(Environment.SystemDirectory, "OpenSSH");
            if (store.IsDemo)
            {
                if (hostname != "127.0.0.1")
                    throw new InvalidDataException("演示模式的密码连接只支持本机测试地址。");
                extraTrustOptions = " -o GlobalKnownHostsFile=none -o " + Coordination.Quote("UserKnownHostsFile=" +
                    Path.Combine(store.DirectoryPath, "autodl-known-hosts").Replace('\\', '/'));
            }
            else
            {
                string pin = settings.TrustedAliasFor(hostname);
                string exact = port == "22" ? hostname : "[" + hostname + "]:" + port;
                if (pin != null && pin != exact && !HasKnownHostEntry(sshDirectory, exact))
                    extraTrustOptions = " -o " + Coordination.Quote("HostKeyAlias=" + pin);
            }
            var ssh = Path.Combine(sshDirectory, "ssh.exe");
            string auth = key == null ? " -o PreferredAuthentications=password" :
                " -i " + Coordination.Quote(key) + " -o IdentitiesOnly=yes -o PreferredAuthentications=" +
                (password == null ? "publickey -o BatchMode=yes" : "publickey,password");
            var start = new ProcessStartInfo(ssh, "-nT -F none -o StrictHostKeyChecking=yes -o ConnectTimeout=12 " +
                "-o ClearAllForwardings=yes -o NumberOfPasswordPrompts=1" + auth + extraTrustOptions + " -p " +
                port + " " + target + " " + Coordination.Quote(remoteCommand)) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };

            if (password == null) return RunSsh(start);

            string pipeName = PipePrefix + Guid.NewGuid().ToString("N");
            start.EnvironmentVariables[PipeVariable] = pipeName;
            start.EnvironmentVariables[PromptVariable] = target + "'s password:";
            start.EnvironmentVariables["SSH_ASKPASS"] = store.CommandExecutable;
            start.EnvironmentVariables["SSH_ASKPASS_REQUIRE"] = "force";
            start.EnvironmentVariables["DISPLAY"] = "dailyworkdesk";

            var security = new PipeSecurity();
            using (var identity = WindowsIdentity.GetCurrent())
                security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            using (var pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 0, 1024, security))
            {
                pipe.BeginWaitForConnection(result => SupplyPassword(pipe, result, password), null);
                return RunSsh(start);
            }
        }

        private static int RunSsh(ProcessStartInfo start)
        {
            using (var process = Process.Start(start))
            using (var output = Console.OpenStandardOutput())
            using (var error = Console.OpenStandardError())
            {
                var copyOutput = process.StandardOutput.BaseStream.CopyToAsync(output);
                var copyError = process.StandardError.BaseStream.CopyToAsync(error);
                process.WaitForExit();
                Task.WaitAll(copyOutput, copyError);
                return process.ExitCode;
            }
        }

        private static bool HasKnownHostEntry(string sshDirectory, string endpoint)
        {
            string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            string system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ssh");
            var files = new[] { Path.Combine(home, "known_hosts"), Path.Combine(home, "known_hosts2"),
                Path.Combine(system, "ssh_known_hosts"), Path.Combine(system, "ssh_known_hosts2") };
            foreach (var file in files)
            {
                try { File.GetAttributes(file); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                var start = new ProcessStartInfo(Path.Combine(sshDirectory, "ssh-keygen.exe"),
                    "-F " + Coordination.Quote(endpoint) + " -f " + Coordination.Quote(file)) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                using (var keygen = Process.Start(start))
                {
                    var output = keygen.StandardOutput.ReadToEndAsync();
                    string error = keygen.StandardError.ReadToEnd();
                    keygen.WaitForExit();
                    // Fall back to normal OpenSSH verification when a trust file could not be checked.
                    if (keygen.ExitCode != 1 || output.Result.Length != 0 || error.Length != 0) return true;
                }
            }
            return false;
        }

        private static void RequireBinding(WorkStore store, string workId, string thread)
        {
            var route = new Coordination(store).Route();
            var binding = WorkBindings.BindingFor(route, workId);
            Guid threadId;
            if (binding == null || !Guid.TryParseExact(thread, "D", out threadId) ||
                !String.Equals(binding.CodexThreadId, thread, StringComparison.OrdinalIgnoreCase) ||
                !store.Read(WorkStore.Now.Date).Work.Any(item => item.WorkId == workId))
                throw new InvalidDataException("请使用当前工作的 Codex 绑定对话编号读取 AutoDL 设置。");
        }

        private static void SupplyPassword(NamedPipeServerStream pipe, IAsyncResult result, string password)
        {
            try
            {
                pipe.EndWaitForConnection(result);
                using (var writer = new StreamWriter(pipe, Utf8, 1024, true))
                {
                    writer.NewLine = "\n";
                    writer.WriteLine(password);
                }
                pipe.WaitForPipeDrain();
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        // OpenSSH invokes this executable with the password prompt and captures its output privately.
        internal static int? TryAskPass(string[] args)
        {
            string pipeName = Environment.GetEnvironmentVariable(PipeVariable);
            if (pipeName == null || args.Length != 1 || args[0].StartsWith("--", StringComparison.Ordinal)) return null;
            if (!Regex.IsMatch(pipeName, @"\ADailyWorkDesk\.AutoDL\.[0-9a-f]{32}\z") ||
                !String.Equals(args[0].TrimEnd(), Environment.GetEnvironmentVariable(PromptVariable), StringComparison.Ordinal))
                return 1;
            try
            {
                using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.None,
                    TokenImpersonationLevel.Identification))
                {
                    pipe.Connect(2500);
                    using (var reader = new StreamReader(pipe, Utf8))
                    using (var writer = new StreamWriter(Console.OpenStandardOutput(), Utf8))
                    {
                        string password = reader.ReadLine();
                        if (password == null) return 1;
                        writer.NewLine = "\n";
                        writer.WriteLine(password);
                    }
                }
                return 0;
            }
            catch (IOException) { return 1; }
            catch (TimeoutException) { return 1; }
        }
    }
}
