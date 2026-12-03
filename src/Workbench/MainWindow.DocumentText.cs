using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private static readonly Regex DocumentDisplayToken = new Regex(
            @"(?<fenceLine>^ {0,3}(?<token>\x60{3,}|~{3,})(?<after>[^\r\n]*))|(?<literal>\x60[^\x60\r\n]+\x60)|<(?<tag>oai-mem-citation|codex_internal_context|environment_context)(?:\s[^<>]*)?>[\s\S]*?</\k<tag>\s*>",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex DocumentFenceLine = new Regex(
            @"^ {0,3}(?<token>\x60{3,}|~{3,})(?<after>[^\r\n]*)", RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex DocumentHeading = new Regex(@"^ {0,3}#{1,6}[ \t]+(?<body>.*)$");
        private static readonly Regex DocumentList = new Regex(@"^ {0,3}[-+*][ \t]+(?<body>.*)$");
        private static readonly Regex DocumentQuote = new Regex(@"^ {0,3}>[ \t]?(?<body>.*)$");
        private static readonly Regex DocumentFence = new Regex(@"^ {0,3}(?<fence>\x60{3,}|~{3,})(?<suffix>.*)$");
        private static readonly Regex DocumentInline = new Regex(
            @"(?<!\\)\[(?<label>[^\[\]\r\n]+)\]\((?:<(?<dest>[^<>\r\n]+)>|(?<dest>[^)\r\n]+))\)|(?<!\\)\*\*(?<strong>[^*\r\n]+)\*\*|(?<!\\)\*(?<em>[^*\r\n]+)\*|(?<!\\)\x60(?<code>[^\x60\r\n]+)\x60",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal static TextBlock BuildDocumentReplyText(string text)
        {
            var control = new TextBlock { TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.None,
                FontSize = 12, Foreground = CreateBrush("#0F172A") };
            AutomationProperties.SetName(control, "文档节点完整回复正文");
            string display = StripPrivateDocumentMetadata((text ?? "").Replace("\r\n", "\n").Replace('\r', '\n'));
            char fence = '\0';
            int fenceCount = 0;
            bool hasLine = false;
            foreach (string line in display.Split('\n'))
            {
                Match boundary = DocumentFence.Match(line);
                if (boundary.Success)
                {
                    string token = boundary.Groups["fence"].Value;
                    if (fence == '\0') { fence = token[0]; fenceCount = token.Length; continue; }
                    if (fence == token[0] && token.Length >= fenceCount && String.IsNullOrWhiteSpace(boundary.Groups["suffix"].Value))
                    { fence = '\0'; continue; }
                }

                if (hasLine) control.Inlines.Add(new LineBreak());
                hasLine = true;
                if (fence != '\0')
                {
                    control.Inlines.Add(DocumentCode(line));
                    continue;
                }
                var heading = DocumentHeading.Match(line);
                var bullet = DocumentList.Match(line);
                var quote = DocumentQuote.Match(line);
                var target = new Span();
                string value = line;
                if (heading.Success)
                {
                    target.FontWeight = FontWeights.SemiBold;
                    target.Foreground = CreateBrush("#19477C");
                    value = heading.Groups["body"].Value;
                }
                else if (bullet.Success)
                {
                    target.Inlines.Add(new Run("•  "));
                    value = bullet.Groups["body"].Value;
                }
                else if (quote.Success)
                {
                    target.Inlines.Add(new Run("│  "));
                    target.Foreground = CreateBrush("#475569");
                    value = quote.Groups["body"].Value;
                }

                int outputFrom = 0;
                foreach (Match match in DocumentInline.Matches(value))
                {
                    if (match.Index > outputFrom) target.Inlines.Add(new Run(value.Substring(outputFrom, match.Index - outputFrom)));
                    if (match.Groups["label"].Success)
                    {
                        // Display the readable label, never execute arbitrary reply links here.
                        // Verified returned files have their own hash-gated open control below the node.
                        target.Inlines.Add(new Run(match.Groups["label"].Value) { Foreground = CreateBrush("#1757A8"),
                            FontWeight = FontWeights.SemiBold });
                    }
                    else if (match.Groups["strong"].Success) target.Inlines.Add(new Bold(new Run(match.Groups["strong"].Value)));
                    else if (match.Groups["em"].Success) target.Inlines.Add(new Italic(new Run(match.Groups["em"].Value)));
                    else target.Inlines.Add(DocumentCode(match.Groups["code"].Value));
                    outputFrom = match.Index + match.Length;
                }
                if (outputFrom < value.Length) target.Inlines.Add(new Run(value.Substring(outputFrom)));
                control.Inlines.Add(target);
            }
            return control;
        }

        internal static string FullDocumentNodeLabel(string request)
        {
            string display = StripPrivateDocumentMetadata((request ?? "").Replace("\r\n", "\n").Replace('\r', '\n'));
            display = DocumentInline.Replace(display, m => m.Groups["label"].Success ? m.Groups["label"].Value :
                m.Groups["strong"].Success ? m.Groups["strong"].Value :
                m.Groups["em"].Success ? m.Groups["em"].Value : m.Groups["code"].Value);
            var description = Regex.Replace(display, @"\s+", " ").Trim();
            return String.IsNullOrWhiteSpace(description) ? "需求未归档" : description;
        }

        internal static string DocumentReplySummary(string text)
        {
            string display = StripPrivateDocumentMetadata((text ?? "").Replace("\r\n", "\n").Replace('\r', '\n'));
            var prose = new StringBuilder();
            string fence = null;
            foreach (var raw in display.Split('\n'))
            {
                var boundary = DocumentFence.Match(raw);
                if (boundary.Success)
                {
                    string token = boundary.Groups["fence"].Value;
                    if (fence == null) fence = token;
                    else if (token[0] == fence[0] && token.Length >= fence.Length &&
                        String.IsNullOrWhiteSpace(boundary.Groups["suffix"].Value)) fence = null;
                    continue;
                }
                if (fence != null || String.IsNullOrWhiteSpace(raw) || DocumentQuote.IsMatch(raw)) continue;
                string line = raw;
                var prefix = DocumentHeading.Match(line);
                if (!prefix.Success) prefix = DocumentList.Match(line);
                if (prefix.Success) line = prefix.Groups["body"].Value;
                line = DocumentInline.Replace(line, m => m.Groups["label"].Success ? m.Groups["label"].Value :
                    m.Groups["strong"].Success ? m.Groups["strong"].Value :
                    m.Groups["em"].Success ? m.Groups["em"].Value : m.Groups["code"].Value);
                if (prose.Length != 0) prose.Append(' ');
                prose.Append(line.Trim());
                if (prose.Length >= 280) break;
            }

            string excerpt = Regex.Replace(prose.ToString(), @"\s+", " ").Trim();
            if (excerpt.Length == 0) return "此回复未包含可预览的正文。";
            var info = new StringInfo(excerpt);
            if (info.LengthInTextElements <= 126) return excerpt;
            string within = info.SubstringByTextElements(0, 126).TrimEnd();
            int complete = within.LastIndexOfAny(new[] { '。', '！', '？', '；', '!', '?', ';' });
            if (complete >= 30) return within.Substring(0, complete + 1);
            int clause = within.LastIndexOfAny(new[] { '，', '、', '：', ',', ' ' });
            return (clause >= 72 ? within.Substring(0, clause) : within) + "…";
        }

        private static string StripPrivateDocumentMetadata(string normalized)
        {
            var output = new StringBuilder(normalized.Length);
            int copied = 0;
            // The first token wins: a metadata wrapper opened in prose is removed as a unit,
            // including any nested fences; a fence opened in prose protects its literal examples.
            while (copied < normalized.Length)
            {
                var match = DocumentDisplayToken.Match(normalized, copied);
                if (!match.Success) break;
                output.Append(normalized, copied, match.Index - copied);
                copied = match.Index + match.Length;
                if (match.Groups["literal"].Success) output.Append(match.Value);
                if (!match.Groups["fenceLine"].Success) continue;
                var start = match.Groups["token"].Value;
                var end = DocumentFenceLine.Match(normalized, copied);
                while (end.Success)
                {
                    var fin = end.Groups["token"].Value;
                    if (fin[0] == start[0] && fin.Length >= start.Length &&
                        String.IsNullOrWhiteSpace(end.Groups["after"].Value)) break;
                    end = end.NextMatch();
                }
                copied = end.Success ? end.Index + end.Length : normalized.Length;
                output.Append(normalized, match.Index, copied - match.Index);
            }
            output.Append(normalized, copied, normalized.Length - copied);
            return output.ToString();
        }
        private static Run DocumentCode(string value)
        {
            return new Run(value) { FontFamily = new FontFamily("Consolas"), Foreground = CreateBrush("#293E58") };
        }
    }
}