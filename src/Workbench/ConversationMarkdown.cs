using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    internal static class ConversationMarkdown
    {
        private static readonly Regex Heading = new Regex(@"^ {0,3}(#{1,6})[ \t]+(.+?)(?:[ \t]+#+)?[ \t]*$");
        private static readonly Regex Fence = new Regex(@"^ {0,3}(`{3,}|~{3,}).*$");
        private static readonly Regex Rule = new Regex(@"^ {0,3}(?:(?:\*[ \t]*){3,}|(?:-[ \t]*){3,}|(?:_[ \t]*){3,})$");
        private static readonly Regex Quote = new Regex(@"^ {0,3}>[ \t]?(.*)$");
        private static readonly Regex Bullet = new Regex(@"^(?<indent>[ \t]*)(?:(?<number>[0-9]{1,9})[.)]|[-+*])[ \t]+(?<text>.*)$");
        private static readonly Regex TablePipe = new Regex(@"\\[\\|`]|(`+)(?:.+?)\1(?!`)|\|",
            RegexOptions.None, TimeSpan.FromMilliseconds(100));
        private static readonly Regex Alignment = new Regex(@"^:?-+:?$");
        private static readonly Regex InlineStyle = new Regex(
            @"(?<escape>\\[\\`*_{}\[\]()#+.!>|~\-])|(?<code>(?<tick>`+)(?<literal>.+?)\k<tick>(?!`))|" +
            @"(?<link>!?\[(?<label>[^\]\r\n]{1,240})\]\(\s*(?:<(?<url>[^>\r\n]{1,1000})>|(?<url>(?:[^()\r\n]|\([^()\r\n]*\)){1,1000}))\s*\))|" +
            @"(?<bold>\*\*(?<strong>[^\s*](?:[^*]*?[^\s*])?)\*\*|__(?<strong>[^\s_](?:[^_]*?[^\s_])?)__)|" +
            @"(?<italic>\*(?<em>[^\s*](?:[^*]*?[^\s*])?)\*|(?<!\w)_(?<em>[^\s_](?:[^_]*?[^\s_])?)_(?!\w))|" +
            @"(?<strike>~~(?<deleted>[^~]+)~~)", RegexOptions.None, TimeSpan.FromMilliseconds(100));
        private static readonly FontFamily CodeFont = new FontFamily("Consolas, Microsoft YaHei UI");
        private static readonly FontFamily BodyFont = new FontFamily("Microsoft YaHei UI, Segoe UI");

        internal static FlowDocument Render(string text, string author, Action<Uri> openWeb, Action<RichTextBox> configureCell, bool dark = false)
        {
            var document = new FlowDocument { PagePadding = new Thickness(0), FontFamily = BodyFont, FontSize = 13 };
            ApplyDarkDocument(document, dark);
            var lines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            int cursor = 0;
            while (cursor < lines.Length && String.IsNullOrWhiteSpace(lines[cursor])) cursor++;
            if (author == "Gemini" && cursor < lines.Length)
            {
                var caption = Heading.Match(lines[cursor]);
                var label = (caption.Success ? caption.Groups[2].Value : lines[cursor]).Trim().TrimEnd('：', ':');
                if (label == "Gemini 说") cursor++;
            }
            RenderBlocks(document.Blocks, lines, ref cursor, openWeb, configureCell, 0, dark);
            return document;
        }

        private static void RenderBlocks(BlockCollection blocks, string[] lines, ref int cursor, Action<Uri> openWeb,
            Action<RichTextBox> configureCell, int quoteDepth, bool dark)
        {
            while (cursor < lines.Length)
            {
                string line = lines[cursor];
                if (String.IsNullOrWhiteSpace(line)) { cursor++; continue; }
                var fence = Fence.Match(line);
                var heading = Heading.Match(line);
                string[] tableHeader, tableAlignment;
                if (fence.Success)
                {
                    string marker = fence.Groups[1].Value;
                    int start = ++cursor;
                    while (cursor < lines.Length && !ClosesFence(lines[cursor], marker)) cursor++;
                    var code = new Paragraph(new Run(String.Join("\n", lines, start, cursor - start))) {
                        FontFamily = CodeFont, FontSize = 12.5, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 3, 0, 8),
                        Background = SystemParameters.HighContrast ? SystemColors.WindowBrush : (dark ? ColorBrush(36, 46, 63) : ColorBrush(241, 245, 249)) };
                    blocks.Add(code);
                    if (cursor < lines.Length) cursor++;
                }
                else if (heading.Success)
                {
                    var block = ParagraphFor(heading.Groups[2].Value, openWeb);
                    block.FontSize = Math.Max(13.5, 19 - (heading.Groups[1].Length - 1) * 1.5);
                    block.FontWeight = FontWeights.Bold;
                    block.Margin = new Thickness(0, 8, 0, 5);
                    blocks.Add(block);
                    cursor++;
                }
                else if (Rule.IsMatch(line))
                {
                    blocks.Add(new Paragraph { Margin = new Thickness(0, 5, 0, 7), LineHeight = 1,
                        BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = DividerBrush(dark) });
                    cursor++;
                }
                else if (ReadTable(lines, cursor, out tableHeader, out tableAlignment))
                    blocks.Add(RenderTable(lines, ref cursor, tableHeader, tableAlignment, openWeb, configureCell, dark));
                else if (quoteDepth < 8 && Quote.IsMatch(line))
                {
                    var quoted = new List<string>();
                    for (Match q; cursor < lines.Length && (q = Quote.Match(lines[cursor])).Success; cursor++)
                        quoted.Add(q.Groups[1].Value);
                    int start = 0;
                    var section = new Section { Margin = new Thickness(0, 2, 0, 7), Padding = new Thickness(9, 2, 0, 0),
                        BorderThickness = new Thickness(2, 0, 0, 0), BorderBrush = DividerBrush(dark) };
                    RenderBlocks(section.Blocks, quoted.ToArray(), ref start, openWeb, configureCell, quoteDepth + 1, dark);
                    blocks.Add(section);
                }
                else if (Bullet.IsMatch(line))
                    blocks.Add(RenderList(lines, ref cursor, Bullet.Match(line), openWeb, 0));
                else
                {
                    var paragraph = ParagraphFor(line, openWeb);
                    while (++cursor < lines.Length && !StartsBlock(lines, cursor))
                    {
                        paragraph.Inlines.Add(new LineBreak());
                        AddInline(paragraph.Inlines, lines[cursor], openWeb);
                    }
                    blocks.Add(paragraph);
                }
            }
        }

        private static bool StartsBlock(string[] lines, int index)
        {
            string[] header, alignment;
            string line = lines[index];
            return String.IsNullOrWhiteSpace(line) || Heading.IsMatch(line) || Fence.IsMatch(line) || Quote.IsMatch(line) ||
                Rule.IsMatch(line) || Bullet.IsMatch(line) || ReadTable(lines, index, out header, out alignment);
        }

        private static bool ClosesFence(string line, string marker)
        {
            string trimmed = line.Trim();
            return trimmed.Length >= marker.Length && trimmed.All(c => c == marker[0]);
        }

        private static System.Windows.Documents.List RenderList(string[] lines, ref int cursor, Match first, Action<Uri> openWeb, int depth)
        {
            var number = first.Groups["number"];
            bool ordered = number.Success;
            int indent = first.Groups["indent"].Length;
            var list = new System.Windows.Documents.List { Margin = new Thickness(0, 0, 0, 7),
                Padding = new Thickness(24, 0, 0, 0), MarkerStyle = ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc };
            if (ordered) list.StartIndex = Math.Max(1, Int32.Parse(number.Value, CultureInfo.InvariantCulture));
            ListItem item = null;
            while (cursor < lines.Length)
            {
                var bullet = Bullet.Match(lines[cursor]);
                if (!bullet.Success || bullet.Groups["indent"].Length < indent) break;
                if (bullet.Groups["indent"].Length > indent && item != null && depth < 8)
                {
                    item.Blocks.Add(RenderList(lines, ref cursor, bullet, openWeb, depth + 1));
                    continue;
                }
                if (bullet.Groups["number"].Success != ordered) break;
                var p = ParagraphFor(bullet.Groups["text"].Value, openWeb);
                p.Margin = new Thickness(0, 0, 0, 2);
                item = new ListItem(p);
                list.ListItems.Add(item);
                cursor++;
            }
            return list;
        }

        private static string[] Cells(string line)
        {
            if (line.IndexOf('|') < 0) return null;
            line = line.Trim();
            int[] delimiters;
            try { delimiters = TablePipe.Matches(line).Cast<Match>().Where(m => m.Value == "|").Select(m => m.Index).ToArray(); }
            catch (RegexMatchTimeoutException) { return null; }
            if (delimiters.Length == 0) return null;
            var cells = new List<string>();
            int start = delimiters[0] == 0 ? 1 : 0;
            foreach (int end in delimiters.Where(i => i >= start))
            {
                cells.Add(line.Substring(start, end - start).Trim());
                start = end + 1;
            }
            if (start < line.Length) cells.Add(line.Substring(start).Trim());
            return cells.ToArray();
        }

        private static bool ReadTable(string[] lines, int cursor, out string[] header, out string[] alignment)
        {
            header = alignment = null;
            if (cursor + 1 >= lines.Length) return false;
            header = Cells(lines[cursor]);
            if (header == null || header.Length == 0) return false;
            alignment = Cells(lines[cursor + 1]);
            return alignment != null && alignment.Length == header.Length && alignment.All(cell => Alignment.IsMatch(cell));
        }

        private static BlockUIContainer RenderTable(string[] lines, ref int cursor, string[] header, string[] alignment,
            Action<Uri> openWeb, Action<RichTextBox> configureCell, bool dark = false)
        {
            int start = cursor;
            var rows = new List<string[]> { header };
            cursor += 2;
            for (string[] cells; cursor < lines.Length && !String.IsNullOrWhiteSpace(lines[cursor]) &&
                (cells = Cells(lines[cursor])) != null && cells.Length == header.Length; cursor++) rows.Add(cells);
            var table = new Grid { HorizontalAlignment = HorizontalAlignment.Left, UseLayoutRounding = false };
            var viewer = new ScrollViewer { Content = table, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false, Padding = new Thickness(0) };
            AutomationProperties.SetName(viewer, "回复表格");
            viewer.PreviewMouseWheel += ForwardTableWheel;
            var minimum = new double[header.Length];
            var preferred = new double[header.Length];
            for (int col = 0; col < header.Length; col++)
            {
                int typical = rows.Select(r => r[col].Sum(c => c >= '\u2e80' ? 2 : 1))
                    .OrderByDescending(width => width).Skip(rows.Count / 4).First();
                minimum[col] = typical > 42 ? 152 : 104;
                preferred[col] = Math.Max(minimum[col], Math.Min(400, 36 + typical * 4));
                table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(minimum[col]), MinWidth = minimum[col] });
            }
            bool manualWidths = false;
            Action fitColumns = delegate {
                if (manualWidths) return;
                double extra = Math.Max(0, Math.Floor(viewer.ActualWidth) - minimum.Sum());
                double wanted = preferred.Sum() - minimum.Sum();
                for (int col = 0; col < header.Length; col++)
                {
                    double share = wanted == 0 ? 0 : Math.Min(1, extra / wanted) * (preferred[col] - minimum[col]);
                    table.ColumnDefinitions[col].Width = new GridLength(minimum[col] + share + Math.Max(0, extra - wanted) / header.Length);
                }
            };
            viewer.SizeChanged += (sender, change) => { if (change.WidthChanged) fitColumns(); };
            string markdown = String.Join("\n", lines, start, cursor - start);
            for (int row = 0; row < rows.Count; row++)
            {
                var rowSize = new RowDefinition { Height = GridLength.Auto, MinHeight = 26 };
                table.RowDefinitions.Add(rowSize);
                for (int col = 0; col < header.Length; col++)
                {
                    var paragraph = ParagraphFor(rows[row][col], openWeb);
                    paragraph.Margin = new Thickness(0);
                    string direction = alignment[col];
                    paragraph.TextAlignment = direction.EndsWith(":", StringComparison.Ordinal) ?
                        (direction.StartsWith(":", StringComparison.Ordinal) ? TextAlignment.Center : TextAlignment.Right) : TextAlignment.Left;
                    var body = new RichTextBox(new FlowDocument(paragraph) { PagePadding = new Thickness(0),
                        FontFamily = BodyFont, FontSize = 13 }) { IsReadOnly = true, IsDocumentEnabled = true,
                        IsReadOnlyCaretVisible = true, VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(0),
                        BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
                    ApplyDarkDocument(body.Document, dark);
                    configureCell(body);
                    var copy = new MenuItem { Header = "复制整张表格的 Markdown" };
                    copy.Click += delegate {
                        try { Clipboard.SetText(markdown); }
                        catch (System.Runtime.InteropServices.ExternalException) { }
                    };
                    var reset = new MenuItem { Header = "恢复表格默认尺寸" };
                    reset.Click += delegate {
                        manualWidths = false;
                        foreach (var definition in table.RowDefinitions) definition.MinHeight = 26;
                        fitColumns();
                    };
                    body.ContextMenu.Items.Add(copy);
                    body.ContextMenu.Items.Add(reset);
                    var cell = new Border { Child = body, Padding = new Thickness(7, 5, 7, 5), BorderBrush = DividerBrush(dark),
                        BorderThickness = new Thickness(col == 0 ? 1 : 0, row == 0 ? 1 : 0, 1, 1) };
                    if (row == 0)
                    {
                        paragraph.FontWeight = FontWeights.Bold;
                        if (!SystemParameters.HighContrast) cell.Background = dark ? ColorBrush(42, 55, 76) : ColorBrush(231, 238, 248);
                    }
                    Grid.SetRow(cell, row);
                    Grid.SetColumn(cell, col);
                    table.Children.Add(cell);
                }
                var rowGrip = ResizeGrip(false, "调整第 " + (row + 1) + " 行高度");
                double initialHeight = 0, initialY = 0;
                rowGrip.DragStarted += delegate {
                    initialHeight = rowSize.ActualHeight;
                    initialY = Mouse.GetPosition(table).Y;
                };
                rowGrip.DragDelta += delegate {
                    rowSize.MinHeight = Math.Max(26, Math.Min(1800, initialHeight + Mouse.GetPosition(table).Y - initialY));
                };
                Grid.SetRow(rowGrip, row);
                Grid.SetColumnSpan(rowGrip, header.Length);
                table.Children.Add(rowGrip);
            }
            for (int col = 0; col < header.Length; col++)
            {
                var column = table.ColumnDefinitions[col];
                var grip = ResizeGrip(true, "调整列宽 · " + header[col]);
                double initialWidth = 0, initialX = 0;
                grip.DragStarted += delegate {
                    manualWidths = true;
                    initialWidth = column.ActualWidth;
                    initialX = Mouse.GetPosition(table).X;
                };
                grip.DragDelta += delegate {
                    double width = Math.Max(column.MinWidth, Math.Min(1800, initialWidth + Mouse.GetPosition(table).X - initialX));
                    column.Width = new GridLength(width);
                };
                Grid.SetColumn(grip, col);
                table.Children.Add(grip);
            }
            return new BlockUIContainer(viewer) { Margin = new Thickness(0, 4, 0, 9) };
        }

        private static void ForwardTableWheel(object sender, MouseWheelEventArgs args)
        {
            var parent = VisualTreeHelper.GetParent((ScrollViewer)sender);
            while (parent != null && !(parent is RichTextBox)) parent = VisualTreeHelper.GetParent(parent);
            var reply = parent as RichTextBox;
            if (reply == null) return;
            args.Handled = true;
            reply.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta) {
                RoutedEvent = UIElement.MouseWheelEvent });
        }

        private static Thumb ResizeGrip(bool column, string label)
        {
            var surface = new FrameworkElementFactory(typeof(Border));
            surface.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            var grip = new Thumb { Template = new ControlTemplate(typeof(Thumb)) { VisualTree = surface },
                Background = Brushes.Transparent, ToolTip = label, Focusable = false,
                HorizontalAlignment = column ? HorizontalAlignment.Right : HorizontalAlignment.Stretch,
                VerticalAlignment = column ? VerticalAlignment.Stretch : VerticalAlignment.Bottom,
                Cursor = column ? Cursors.SizeWE : Cursors.SizeNS };
            if (column) grip.Width = 7;
            else grip.Height = 6;
            grip.MouseEnter += delegate { grip.Background = SystemColors.HighlightBrush; };
            grip.MouseLeave += delegate { grip.Background = Brushes.Transparent; };
            AutomationProperties.SetName(grip, label);
            Panel.SetZIndex(grip, column ? 2 : 1);
            return grip;
        }

        private static Paragraph ParagraphFor(string text, Action<Uri> openWeb)
        {
            var paragraph = new Paragraph { Margin = new Thickness(0, 1, 0, 7) };
            AddInline(paragraph.Inlines, text, openWeb);
            return paragraph;
        }

        private static void AddInline(InlineCollection inlines, string text, Action<Uri> openWeb)
        {
            Match[] matches;
            try { matches = InlineStyle.Matches(text).Cast<Match>().ToArray(); }
            catch (RegexMatchTimeoutException) { inlines.Add(new Run(text)); return; }
            int cursor = 0;
            foreach (var match in matches)
            {
                if (match.Index > cursor) inlines.Add(new Run(text.Substring(cursor, match.Index - cursor)));
                if (match.Groups["escape"].Success) inlines.Add(new Run(match.Value.Substring(1)));
                else if (match.Groups["code"].Success) inlines.Add(new Run(match.Groups["literal"].Value) { FontFamily = CodeFont });
                else if (match.Groups["bold"].Success) inlines.Add(new Bold(new Run(match.Groups["strong"].Value)));
                else if (match.Groups["italic"].Success) inlines.Add(new Italic(new Run(match.Groups["em"].Value)));
                else if (match.Groups["strike"].Success) inlines.Add(new Run(match.Groups["deleted"].Value) { TextDecorations = TextDecorations.Strikethrough });
                else
                {
                    var run = new Run(match.Groups["label"].Value);
                    var target = ConversationDisplay.LinkTarget(match.Groups["url"].Value);
                    if (target == null || target.IsFile || match.Value.StartsWith("!", StringComparison.Ordinal)) inlines.Add(run);
                    else
                    {
                        var link = new Hyperlink(run) { ToolTip = target.AbsoluteUri };
                        link.Click += delegate { openWeb(target); };
                        inlines.Add(link);
                    }
                }
                cursor = match.Index + match.Length;
            }
            if (cursor < text.Length) inlines.Add(new Run(text.Substring(cursor)));
        }

        private static void ApplyDarkDocument(FlowDocument document, bool dark)
        {
            if (!dark || SystemParameters.HighContrast) return;
            document.Foreground = ColorBrush(233, 237, 245);
            var links = new Style(typeof(Hyperlink));
            links.Setters.Add(new Setter(Hyperlink.ForegroundProperty, ColorBrush(148, 186, 255)));
            document.Resources[typeof(Hyperlink)] = links;
        }

        private static Brush DividerBrush(bool dark) { return SystemParameters.HighContrast ? SystemColors.WindowTextBrush : (dark ? ColorBrush(64, 79, 103) : ColorBrush(200, 213, 229)); }

        private static Brush ColorBrush(byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }
    }
}
