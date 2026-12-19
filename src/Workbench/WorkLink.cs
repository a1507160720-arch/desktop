using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DailyWorkDesk
{
    internal static class WorkLink
    {
        private static readonly Regex DrivePath = new Regex(@"\A[A-Za-z]:\\[^:]+\z");
        private static readonly string[] DocumentExtensions = {
            ".pdf", ".docx", ".xlsx", ".pptx", ".wps", ".et", ".dps", ".html", ".htm",
            ".txt", ".md", ".csv", ".json", ".jsonl", ".png", ".jpg", ".jpeg"
        };

        internal static bool SupportsLocalExtension(string path)
        {
            return DocumentExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
        }

        internal static string Normalize(string link)
        {
            Uri uri;
            if (link.Any(Char.IsControl) || !Uri.TryCreate(link, UriKind.Absolute, out uri))
                throw new InvalidDataException("请输入完整 HTTPS 链接或本机文档路径。");
            if (link.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0 && uri.UserInfo.Length == 0)
                return uri.AbsoluteUri;
            if (uri.IsFile && !uri.IsUnc && uri.Host.Length == 0 &&
                (DrivePath.IsMatch(link) || link.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) &&
                DrivePath.IsMatch(uri.LocalPath) && !uri.LocalPath.Any(Char.IsControl) &&
                SupportsLocalExtension(uri.LocalPath))
                return new Uri(Path.GetFullPath(uri.LocalPath)).AbsoluteUri;
            throw new InvalidDataException("跳转链接支持 HTTPS 或本机文档、图片路径。");
        }

        internal static void Open(string link)
        {
            var uri = new Uri(Normalize(link));
            string target = uri.AbsoluteUri;
            if (uri.IsFile)
            {
                target = uri.LocalPath;
                if (new DriveInfo(Path.GetPathRoot(target)).DriveType == DriveType.Network || !File.Exists(target))
                    throw new IOException("本机文件不存在，或路径位于网络驱动器。");
            }
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
    }
}
