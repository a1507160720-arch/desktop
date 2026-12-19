using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using InvalidDataException = System.IO.InvalidDataException;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private Button FlowButton(string text, bool primary = false)
        {
            var button = TaskGroupButton(text, primary ? "#245EA9" : "#1B273A", primary ? "#4F90EB" : "#37495F", "#E7F1FD");
            button.Margin = new Thickness(0, 0, 5, 3);
            return button;
        }

        private static Border FlowPanel(UIElement child)
        {
            return new Border { Child = child, Background = CreateBrush("#151E2B"), BorderBrush = CreateBrush("#29394D"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(11) };
        }

        private void AddFlowVariables(Panel panel, TextBox template)
        {
            var variables = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            foreach (var slot in UiReviewLoop.TemplateVariables)
            {
                string token = slot;
                var button = FlowButton(token);
                if (token == "{{上轮单图}}") button.ToolTip = "仅向 Gemini 发送前一步 Codex 正式交付中的唯一 PNG。";
                if (token == "{{上轮正文}}") button.ToolTip = "将上一步核实的整条回复转交给本节点所选成员，请核对分享范围。";
                button.Click += delegate {
                    int position = template.SelectionStart;
                    template.SelectedText = token;
                    template.SelectionStart = position + token.Length;
                    template.SelectionLength = 0;
                    template.Focus();
                };
                variables.Children.Add(button);
            }
            panel.Children.Add(variables);
        }

        private UIElement BuildReviewFlowCanvas(Button[] nodes, TextBlock[] labels, TextBlock[] headings,
            string[] titles, Action<int> selectLogic)
        {
            var graph = new Canvas { Width = 650, Height = 430, Background = ReviewFlowDots() };
            const string neutral = "#617A98";
            const string pass = "#5FC999";
            const string revise = "#E6AB64";
            DrawFlowArrow(graph, "M 160,186 L 213,186", neutral, 213, 186, 0, false);
            DrawFlowArrow(graph, "M 376,186 L 477,186", neutral, 477, 186, 0, false);
            DrawFlowArrow(graph, "M 555,144 C 550,66 307,66 295,144", pass, 295, 144, 98, false);
            DrawFlowArrow(graph, "M 555,228 C 551,318 305,318 295,228", revise, 295, 228, -96, false);
            PlaceFlow(graph, FollowCompact("READY · 交付", 12, neutral), 388, 157);
            var passBranch = FlowButton("PASS · 下一项");
            passBranch.Foreground = CreateBrush(pass);
            passBranch.Click += delegate { selectLogic(3); };
            PlaceFlow(graph, passBranch, 358, 60);
            var reworkBranch = FlowButton("REWORK · 返工当前项");
            reworkBranch.Foreground = CreateBrush(revise);
            reworkBranch.Click += delegate { selectLogic(3); };
            PlaceFlow(graph, reworkBranch, 331, 311);
            var rejoin = FlowButton("合并／中继");
            rejoin.Click += delegate { selectLogic(4); };
            PlaceFlow(graph, rejoin, 373, 364);

            var nodeX = new[] { 17, 477, 213 };
            var nodeY = new[] { 144, 144, 144 };
            var nodeWidths = new[] { 143, 154, 163 };
            var topColor = new[] { "#34C4DA", "#64A7FA", "#60C99C" };
            for (int i = 0; i < nodes.Length; i++)
            {
                var face = new StackPanel { Margin = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Stretch };
                var name = FollowCompact(titles[i], 14, topColor[i]);
                name.FontWeight = FontWeights.SemiBold;
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                headings[i] = name;
                face.Children.Add(name);
                labels[i] = FollowText("", "#C3D3E8");
                labels[i].Margin = new Thickness(0, 5, 0, 0);
                face.Children.Add(labels[i]);
                var node = TaskGroupButton("", "#1A283C", "#324B6B", "#EAF4FF");
                node.Content = face;
                node.Width = nodeWidths[i];
                node.Height = 84;
                node.HorizontalContentAlignment = HorizontalAlignment.Left;
                node.VerticalContentAlignment = VerticalAlignment.Center;
                AutomationProperties.SetName(node, "配置节点 " + titles[i]);
                nodes[i] = node;
                PlaceFlow(graph, node, nodeX[i], nodeY[i]);
            }
            var display = new Viewbox { Child = graph, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.Both };
            var scroll = new ScrollViewer { Content = display, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch };
            var viewport = new DockPanel { Background = ReviewFlowDots() };
            var zoomBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 10, 9) };
            var minus = FlowButton("−");
            var percent = FlowButton("100%");
            var plus = FlowButton("＋");
            foreach (var button in new[] { minus, percent, plus }) zoomBar.Children.Add(button);
            DockPanel.SetDock(zoomBar, Dock.Bottom);
            viewport.Children.Add(zoomBar);
            viewport.Children.Add(scroll);
            double zoom = 1;
            Action fit = () => {
                if (scroll.ActualWidth <= 0 || scroll.ActualHeight <= 0) return;
                double scale = Math.Min((scroll.ActualWidth - 15) / graph.Width,
                    (scroll.ActualHeight - 15) / graph.Height) * zoom;
                if (scale <= 0) return;
                double width = graph.Width * scale;
                double height = graph.Height * scale;
                if (Double.IsNaN(display.Width) || Math.Abs(display.Width - width) > .75) display.Width = width;
                if (Double.IsNaN(display.Height) || Math.Abs(display.Height - height) > .75) display.Height = height;
            };
            scroll.SizeChanged += delegate { fit(); };
            Action<double> resize = scale => {
                zoom = Math.Min(1.75, Math.Max(.70, scale));
                fit();
                percent.Content = Math.Round(zoom * 100).ToString(CultureInfo.InvariantCulture) + "%";
            };
            minus.Click += delegate { resize(zoom - .15); };
            plus.Click += delegate { resize(zoom + .15); };
            percent.Click += delegate { resize(1); };
            return viewport;
        }

        private static void BindFlowPaletteDrag(Button button, string format, string member)
        {
            Point origin = new Point();
            button.PreviewMouseLeftButtonDown += (sender, args) => { origin = args.GetPosition(button); };
            button.PreviewMouseMove += (sender, args) => {
                if (args.LeftButton != MouseButtonState.Pressed) return;
                var position = args.GetPosition(button);
                if (Math.Abs(position.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(position.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                var data = new DataObject();
                data.SetData(format, member, false);
                DragDrop.DoDragDrop(button, data, DragDropEffects.Link);
                args.Handled = true;
            };
        }

        private void AddFlowLibraryLabel(Panel library, string title)
        {
            var text = FollowCompact(title, 12, "#A8B6CA");
            text.FontWeight = FontWeights.SemiBold;
            text.Margin = new Thickness(0, 11, 0, 4);
            library.Children.Add(text);
        }

        private Button FlowLibraryButton(Panel library, string title, string tip)
        {
            var button = FlowButton(title);
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Margin = new Thickness(0, 0, 0, 4);
            button.ToolTip = tip;
            ToolTipService.SetShowOnDisabled(button, true);
            library.Children.Add(button);
            return button;
        }

        private static void BindFlowPaletteDrop(Button node, string format, Func<string, bool> accept, Action<string> assign)
        {
            node.AllowDrop = true;
            node.DragOver += (sender, args) => {
                var member = args.Data.GetDataPresent(format, false) ? args.Data.GetData(format, false) as string : null;
                args.Effects = accept(member) ? DragDropEffects.Link : DragDropEffects.None;
                args.Handled = true;
            };
            node.Drop += (sender, args) => {
                var member = args.Data.GetDataPresent(format, false) ? args.Data.GetData(format, false) as string : null;
                if (accept(member)) { assign(member); args.Effects = DragDropEffects.Link; }
                else args.Effects = DragDropEffects.None;
                args.Handled = true;
            };
        }

        private const string FlowTitlePrefix = "任务标题：";
        private const string FlowDescriptionPrefix = "\n任务描述：";
        private const string FlowTemplateDivider = "\n任务内容模板：\n";

        private static string FlowTaskContent(string title, string defaultTitle, string description, string template)
        {
            title = title.Trim();
            description = description.Trim().Replace("\r\n", "\n").Replace('\r', '\n');
            if (String.IsNullOrWhiteSpace(template)) throw new InvalidDataException("任务内容模板不能为空。");
            if (title.Length == 0 || title.Length > 80 || title.Any(Char.IsControl) || description.Length > 500 ||
                description.Contains(FlowTemplateDivider))
                throw new InvalidDataException("任务标题须为 1 至 80 字，描述最多 500 字，请移除重复的模板分隔行。");
            if (description.Length == 0 && title == defaultTitle) return template;
            return FlowTitlePrefix + title + FlowDescriptionPrefix + description + FlowTemplateDivider + template;
        }

        private static void ReadFlowTaskContent(string content, string defaultTitle, TextBox title, TextBox description, TextBox template)
        {
            title.Text = defaultTitle;
            description.Text = "";
            template.Text = content ?? "";
            if (String.IsNullOrEmpty(content) || !content.StartsWith(FlowTitlePrefix, StringComparison.Ordinal)) return;
            int descriptionStart = content.IndexOf(FlowDescriptionPrefix, FlowTitlePrefix.Length, StringComparison.Ordinal);
            if (descriptionStart < 0) return;
            int firstDescription = descriptionStart + FlowDescriptionPrefix.Length;
            int templateStart = content.IndexOf(FlowTemplateDivider, firstDescription, StringComparison.Ordinal);
            if (templateStart < 0) return;
            title.Text = content.Substring(FlowTitlePrefix.Length, descriptionStart - FlowTitlePrefix.Length);
            description.Text = content.Substring(firstDescription, templateStart - firstDescription);
            template.Text = content.Substring(templateStart + FlowTemplateDivider.Length);
        }

        private static DrawingBrush ReviewFlowDots()
        {
            var drawing = new DrawingGroup();
            drawing.Children.Add(new GeometryDrawing(CreateBrush("#101924"), null, new RectangleGeometry(new Rect(0, 0, 14, 14))));
            drawing.Children.Add(new GeometryDrawing(CreateBrush("#36465A"), null, new EllipseGeometry(new Point(7, 7), .65, .65)));
            var brush = new DrawingBrush(drawing) { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, 14, 14), Stretch = Stretch.None };
            brush.Freeze();
            return brush;
        }

        private static void PlaceFlow(Canvas graph, UIElement child, double x, double y)
        {
            Canvas.SetLeft(child, x);
            Canvas.SetTop(child, y);
            graph.Children.Add(child);
        }

        private static void DrawFlowArrow(Canvas graph, string geometry, string color, double x, double y, double angle, bool dashed)
        {
            var path = new Path { Data = Geometry.Parse(geometry), Stroke = CreateBrush(color), StrokeThickness = 1.8 };
            if (dashed) path.StrokeDashArray = new DoubleCollection { 3, 3 };
            graph.Children.Add(path);
            var tip = new Polygon { Points = new PointCollection { new Point(0, 0), new Point(-8, -4), new Point(-8, 4) },
                Fill = CreateBrush(color), RenderTransform = new RotateTransform(angle) };
            PlaceFlow(graph, tip, x, y);
        }

        private List<CollaborationRow> ReadUiFlowRecords(string work, WorkGroupLedger ledger, string root)
        {
            if (String.IsNullOrWhiteSpace(root)) return new List<CollaborationRow>();
            var selected = ledger.Read(work, null).Where(p => p.Id == root || p.LoopRootPostId == root).ToArray();
            var tickets = WorkGroupLedger.ReadScopedTickets(work,
                selected.SelectMany(post => post.Deliveries).Select(delivery => delivery.Ticket), _dispatch, _services.Coordination);
            return ProjectCollaboration(work, selected, tickets,
                tickets.Count == 0 ? Enumerable.Empty<ConversationMessage>() : _services.Conversation.Timeline(work, saveReplyFiles: false))
                .Where(row => row.LoopRoot != null && row.LoopRoot.Id == root).ToList();
        }

        private void RenderUiFlowRecords(Panel panel, List<CollaborationRow> rows, Action<string> locate)
        {
            panel.Children.Clear();
            panel.Children.Add(FollowCompact("运行记录  ·  " + rows.Count + " 个步骤", 16, "#E8F1FC"));
            if (rows.Count == 0) panel.Children.Add(FollowText("本原帖暂无已登记的循环步骤。", "#A9BBD1"));
            foreach (var row in rows)
            {
                var details = new StackPanel();
                var lines = (row.Post.Body ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var firstReply = row.Reply == null ? null : (row.Reply.Text ?? "").TrimStart().Split('\n')[0].Trim();
                DateTimeOffset posted;
                var date = DateTimeOffset.TryParse(row.Post.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out posted)
                    ? posted.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
                var header = new DockPanel();
                var open = FlowButton("定位原记录");
                string nodeId = row.Post.Id;
                open.Click += delegate { locate(nodeId); };
                DockPanel.SetDock(open, Dock.Right);
                header.Children.Add(open);
                header.Children.Add(FollowCompact(String.Join("  ·  ", new[] { date, row.Route.Member, row.Status }
                    .Where(x => !String.IsNullOrEmpty(x))), 13, "#88BFFD"));
                details.Children.Add(header);
                details.Children.Add(FollowCompact(String.Join("  ·  ", lines.Take(2)), 13, "#EDF5FF"));
                if (!String.IsNullOrWhiteSpace(firstReply)) details.Children.Add(FollowText(firstReply, "#B8DEC9"));
                var card = FlowPanel(details);
                card.Margin = new Thickness(0, 7, 0, 0);
                panel.Children.Add(card);
            }
        }
    }
}
