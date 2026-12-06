using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DailyWorkDesk
{
    internal sealed class AutoDlSettings
    {
        private readonly string instanceFile;
        private readonly string passwordFile;
        private static readonly Regex SshTarget = new Regex(@"\A(?<user>[A-Za-z0-9_][A-Za-z0-9_.-]{0,63})@(?<host>[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?)\z");
        private static readonly Regex SshCommand = new Regex(@"\Assh[ \t]+-p[ \t]+(?<port>[0-9]{1,5})[ \t]+(?<target>[^\s]+)\z");
        private const string ServiceHost = @"connect\.[a-z0-9-]+\.seetacloud\.com";

        internal static readonly AutoDlSettings Current = CreateCurrent();

        internal static AutoDlSettings ForStore(string dataDirectory, bool demo)
        {
            return demo ? new AutoDlSettings(Path.Combine(dataDirectory, "autodl-instance.json"),
                Path.Combine(dataDirectory, "autodl-password.dat")) : Current;
        }

        private static AutoDlSettings CreateCurrent()
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return new AutoDlSettings(
                Path.Combine(local, "DailyWorkDeskPublic", "autodl", "config.json"),
                Path.Combine(local, "DailyWorkDeskPublic", "autodl-password.dat"));
        }

        internal AutoDlSettings(string instanceFile, string passwordFile)
        {
            this.instanceFile = instanceFile;
            this.passwordFile = passwordFile;
        }

        private sealed class Instance
        {
            public string target { get; set; }
            public int port { get; set; }
            public string host_key_alias { get; set; }
            public string key { get; set; }
        }

        internal DateTime InstanceUpdatedAt { get { return File.GetLastWriteTimeUtc(instanceFile); } }

        internal string ReadCommand()
        {
            string source;
            return ReadCommand(out source);
        }

        internal string ReadCommand(out string source)
        {
            var configured = ReadInstanceCommand();
            var record = ReadRecordOrDefault();
            source = record != null && record[0] == (configured ?? "") && record[1] != configured ? "工作台设置" : "本机实例配置";
            return source == "工作台设置" ? record[1] : configured;
        }

        private string[] ReadRecord()
        {
            string value = ProtectedLocalSecret.Read(passwordFile);
            if (value == null) return null;
            var fields = value.Split(new[] { '\n' }, 3);
            if (fields.Length != 3) throw new InvalidDataException("无法读取已保存的 AutoDL 设置。");
            return fields;
        }

        private string[] ReadRecordOrDefault()
        {
            try { return ReadRecord(); }
            catch (InvalidDataException) { return null; }
        }

        internal string TrustedAliasFor(string hostname)
        {
            if (!Regex.IsMatch(hostname, @"\A" + ServiceHost + @"\z")) return null;
            var instance = ReadInstance();
            var pin = instance == null ? null : instance.host_key_alias;
            return pin != null && Regex.IsMatch(pin, @"\A\[" + ServiceHost + @"\]:[0-9]{1,5}\z") ? pin : null;
        }

        internal string IdentityFileFor(string command)
        {
            var parsed = SshCommand.Match(command ?? "");
            if (!parsed.Success) return null;
            var target = SshTarget.Match(parsed.Groups["target"].Value);
            if (!target.Success || !Regex.IsMatch(target.Groups["host"].Value, @"\A" + ServiceHost + @"\z"))
                return null;
            var instance = ReadInstance();
            var key = instance == null ? null : instance.key;
            return !String.IsNullOrEmpty(key) && Path.IsPathRooted(key) && File.Exists(key) ? key : null;
        }

        internal void SaveIdentityFile(string expectedCommand, DateTime expectedVersion, string input)
        {
            var path = (input ?? "").Trim();
            if (!Regex.IsMatch(path, @"\A[A-Za-z]:[\\/]") || path.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) ||
                path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || path.IndexOfAny(new[] { '\r', '\n', '"' }) >= 0)
                throw new InvalidDataException("请选择本机 SSH 私钥文件（不是 .pub 公钥）。");
            path = Path.GetFullPath(path);
            if (!File.Exists(path)) throw new InvalidDataException("找不到该私钥文件，请核对路径。");
            if (expectedCommand == null || ReadCommand() != expectedCommand || InstanceUpdatedAt != expectedVersion)
                throw new InvalidDataException("AutoDL 配置已变化，请取消后重新编辑。");
            var serializer = new JavaScriptSerializer();
            var raw = File.ReadAllText(instanceFile);
            var config = serializer.DeserializeObject(raw) as System.Collections.Generic.IDictionary<string, object>;
            if (config == null) throw new InvalidDataException("AutoDL 实例配置格式无效。");
            config["key"] = path;
            var stage = instanceFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(stage, serializer.Serialize(config), new System.Text.UTF8Encoding(false));
                if (File.ReadAllText(instanceFile) != raw || ReadCommand() != expectedCommand || InstanceUpdatedAt != expectedVersion)
                    throw new InvalidDataException("AutoDL 配置已变化，请取消后重新编辑。");
                File.Replace(stage, instanceFile, null);
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }

        private string ReadInstanceCommand()
        {
            var instance = ReadInstance();
            return instance == null ? null : FormatCommand(instance.target, instance.port);
        }

        private Instance ReadInstance()
        {
            string json;
            try
            {
                using (var file = new FileStream(instanceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file)) json = reader.ReadToEnd();
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            try { return new JavaScriptSerializer().Deserialize<Instance>(json); }
            catch (ArgumentException) { throw new InvalidDataException("AutoDL 实例配置格式无效。"); }
            catch (InvalidOperationException) { throw new InvalidDataException("AutoDL 实例配置格式无效。"); }
        }

        private static string FormatCommand(string address, int port)
        {
            if (port < 1 || port > 65535) throw new InvalidDataException("AutoDL 实例端口无效。");
            var target = SshTarget.Match(address ?? "");
            if (!target.Success || Uri.CheckHostName(target.Groups["host"].Value) == UriHostNameType.Unknown)
                throw new InvalidDataException("AutoDL 实例地址无效。");
            return "ssh -p " + port.ToString(CultureInfo.InvariantCulture) + " " +
                target.Groups["user"].Value + "@" + target.Groups["host"].Value.ToLowerInvariant();
        }

        internal string ReadPassword(string command)
        {
            return command == null ? null : PasswordFor(ReadRecord(), command);
        }

        private static string PasswordFor(string[] record, string command)
        {
            return record != null && record[1] == command && record[2].Length != 0 ? record[2] : null;
        }

        internal void SaveCommand(string expected, string input)
        {
            var parsed = SshCommand.Match((input ?? "").Trim(' ', '\t'));
            if (!parsed.Success) throw new InvalidDataException("请输入 ssh -p 端口 用户@主机 格式的指令。");
            var command = FormatCommand(parsed.Groups["target"].Value,
                Int32.Parse(parsed.Groups["port"].Value, CultureInfo.InvariantCulture));
            Save(expected, command, expected == command ? PasswordFor(ReadRecordOrDefault(), expected) : null);
        }

        internal void SavePassword(string command, string password)
        {
            if (String.IsNullOrEmpty(password) || password.Length > 256 || password.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                throw new InvalidDataException("请输入完整的 SSH 密码。");
            if (command == null) throw new InvalidDataException("请先设置 SSH 指令。");
            Save(command, command, password);
        }

        private void Save(string expected, string command, string password)
        {
            var configured = ReadInstanceCommand();
            var record = ReadRecordOrDefault();
            var current = record != null && record[0] == (configured ?? "") ? record[1] : configured;
            if (current != expected) throw new InvalidDataException("AutoDL 实例已变化，请按当前实例重新编辑。");
            ProtectedLocalSecret.Save(passwordFile, (configured ?? "") + "\n" + command + "\n" + (password ?? ""));
        }
    }
}
