using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {
        private UIElement BuildBoardStatusBand(Dictionary<string, int> counts, string active, Action<string> select)
        {
            var band = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1 };
            AutomationProperties.SetName(band, "项目看板状态概览");
            foreach (var status in AllStatuses)
            {
                int count;
                counts.TryGetValue(status, out count);
                bool selected = status == active;
                var button = MakeActionButton(status + " " + count + " 项",
                    selected ? "#E9F1FF" : "#FFFFFF", "#17263D", selected ? "#93B4F7" : "#E0E8F3");
                button.Margin = new Thickness(3, 0, 3, 0);
                button.Height = 32;
                button.Padding = new Thickness(5, 0, 5, 0);
                var label = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                label.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = GetStatusBrush(status),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });
                var caption = FollowCompact(status + " " + count + " 项", 12, "#17263D");
                caption.FontWeight = selected ? FontWeights.Bold : FontWeights.SemiBold;
                label.Children.Add(caption);
                button.Content = label;
                AutomationProperties.SetName(button, "状态筛选 " + status + "，共 " + count + " 项" +
                    (selected ? "，已选中，再次选择清除" : ""));
                button.Click += delegate { select(selected ? null : status); };
                band.Children.Add(button);
            }
            return new Border { Child = band, Background = CreateBrush("#F8FAFD"),
                BorderBrush = CreateBrush(WorkSurfaceOutline), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(CardRadius), Padding = new Thickness(7, 6, 7, 6),
                Margin = new Thickness(0, 0, 0, 8) };
        }

        private UIElement BuildStatusPreview(Dictionary<string, int> counts, string activeStatus, Action<string> onSelect)
        {
            const double x = 228, y = 134, inner = 54, outer = 82, tickEnd = 92, labelRadius = 98;
            const double labelWidth = 106, labelHeight = 25;
            var dial = new Canvas { Width = 456, Height = 143 };
            AutomationProperties.SetName(dial, "工作状态仪表");
            var template = new ControlTemplate(typeof(Button))
            {
                VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
            };

            for (int i = 0; i < AllStatuses.Length; i++)
            {
                string status = AllStatuses[i];
                int count;
                counts.TryGetValue(status, out count);
                bool selected = status == activeStatus;
                var accent = GetStatusBrush(status);
                double radius = selected ? outer + 4 : outer;
                double start = 180 - i * 30;
                double angle = start - 15;
                var geometry = GaugeSector(x, y, inner, radius, start - 1, start - 29);
                Point from = GaugePoint(x, y, radius, angle);
                Point to = GaugePoint(x, y, tickEnd, angle);
                Point anchor = GaugePoint(x, y, labelRadius, angle);
                bool top = i == 2 || i == 3;
                double labelLeft = top ? (i == 2 ? x - 6 - labelWidth : x + 6)
                    : (i < 2 ? anchor.X - labelWidth : anchor.X);
                double labelTop = anchor.Y - (top ? labelHeight : labelHeight / 2);
                var labelBounds = new Rect(labelLeft, labelTop, labelWidth, labelHeight);
                Rect bounds = geometry.Bounds;
                bounds.Union(new Rect(from, to));
                bounds.Union(labelBounds);
                bounds.Inflate(2, 2);

                var parts = new Canvas { Width = bounds.Width, Height = bounds.Height };
                geometry.Transform = new TranslateTransform(-bounds.X, -bounds.Y);
                geometry.Freeze();
                var arc = new Path { Data = geometry, Fill = accent,
                    Opacity = activeStatus == null || selected ? 1 : 0.78 };
                parts.Children.Add(arc);
                parts.Children.Add(new Line { X1 = from.X - bounds.X, Y1 = from.Y - bounds.Y,
                    X2 = to.X - bounds.X, Y2 = to.Y - bounds.Y, Stroke = accent, StrokeThickness = 1.5 });

                var legend = new StackPanel { Orientation = Orientation.Horizontal,
                    HorizontalAlignment = top ? HorizontalAlignment.Center
                        : (i < 2 ? HorizontalAlignment.Right : HorizontalAlignment.Left),
                    VerticalAlignment = VerticalAlignment.Center };
                legend.Children.Add(new TextBlock { Text = status, FontSize = 12,
                    Foreground = CreateBrush("#334155"), Margin = new Thickness(0, 0, 5, 0) });
                legend.Children.Add(new TextBlock { Text = count + " 项", FontSize = 12,
                    Foreground = CreateBrush("#0F172A"), FontWeight = FontWeights.Bold });
                var label = new Border { Width = labelWidth, Height = labelHeight, Child = legend,
                    Padding = new Thickness(5, 0, 5, 0), CornerRadius = new CornerRadius(5),
                    Background = selected ? GetStatusBgBrush(status) : Brushes.White,
                    BorderThickness = new Thickness(1), BorderBrush = selected ? accent : Brushes.Transparent };
                Canvas.SetLeft(label, labelLeft - bounds.X);
                Canvas.SetTop(label, labelTop - bounds.Y);
                parts.Children.Add(label);

                var button = new Button { Template = template, Content = parts, Cursor = Cursors.Hand };
                AutomationProperties.SetName(button, "状态筛选 " + status + "，共 " + count + " 项" +
                    (selected ? "，已选中，再次选择清除" : ""));
                button.Click += delegate { if (onSelect != null) onSelect(selected ? null : status); };
                Action highlight = delegate { label.BorderBrush = selected || button.IsMouseOver || button.IsKeyboardFocused
                    ? accent : Brushes.Transparent; };
                button.MouseEnter += delegate { highlight(); };
                button.MouseLeave += delegate { highlight(); };
                button.GotKeyboardFocus += delegate { highlight(); };
                button.LostKeyboardFocus += delegate { highlight(); };
                Canvas.SetLeft(button, bounds.X);
                Canvas.SetTop(button, bounds.Y);
                dial.Children.Add(button);
            }

            return new Border { Background = Brushes.White, BorderBrush = CreateBrush("#DCE2EC"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(7, 2, 7, 1),
                Margin = new Thickness(0, 0, 0, 10), Child = dial };
        }

        private static Border BuildWorkStageGauge(string status, bool running)
        {
            const double x = 52, y = 50, inner = 29, outer = 42;
            int active = Array.IndexOf(AllStatuses, status);
            string label = active < 0 ? "状态未记录" : status;
            var dial = new Canvas { Width = 104, Height = 70, IsHitTestVisible = false };
            AutomationProperties.SetName(dial, "当前阶段：" + label);
            if (running) AutomationProperties.SetItemStatus(dial, "对话运行中");
            var ink = CreateBrush("#0F172A");
            for (int i = 0; i < AllStatuses.Length; i++)
            {
                bool selected = i == active;
                double start = 180 - i * 30;
                dial.Children.Add(new Path {
                    Data = GaugeSector(x, y, inner, outer + (selected ? 2.5 : 0), start - 1, start - 29),
                    Fill = GetStatusBrush(AllStatuses[i]), Opacity = selected ? 1 : 0.28,
                    Stroke = ink, StrokeThickness = selected ? 1 : 0
                });
            }
            if (active >= 0)
            {
                int bearing = 165 - active * 30;
                Point tip = GaugePoint(x, y, 33, bearing);
                var needle = new Line { X1 = x, Y1 = y, X2 = tip.X, Y2 = tip.Y,
                    Stroke = ink, StrokeThickness = 2, StrokeEndLineCap = PenLineCap.Round };
                dial.Children.Add(needle);
                var hub = new Ellipse { Width = 6, Height = 6, Fill = ink };
                Canvas.SetLeft(hub, x - 3);
                Canvas.SetTop(hub, y - 3);
                dial.Children.Add(hub);
            }
            var caption = new TextBlock { Text = label, Width = dial.Width, TextAlignment = TextAlignment.Center,
                FontSize = 12, FontWeight = FontWeights.Bold, Foreground = GetStatusBrush(status) };
            Canvas.SetTop(caption, 54);
            dial.Children.Add(caption);
            return new Border { Width = 112, Background = CreateBrush("#F8FAFC"),
                BorderBrush = CreateBrush("#E2E8F0"), BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Top, CornerRadius = new CornerRadius(6),
                Padding = new Thickness(3), Margin = new Thickness(12, 0, 0, 0), Child = dial };
        }

        private static UIElement BuildRunningWorkTrack()
        {
            var rail = new DockPanel { Background = CreateBrush("#EFF6FF"), Height = 22, Margin = new Thickness(0, 5, 0, 1),
                IsHitTestVisible = false };
            var label = new TextBlock { Text = "对话运行中", Foreground = CreateBrush("#1E40AF"), FontSize = 11,
                FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 7, 0) };
            DockPanel.SetDock(label, Dock.Left);
            rail.Children.Add(label);
            var track = new Canvas { ClipToBounds = true };
            var ink = new SolidColorBrush(Color.FromRgb(37, 99, 235));
            var travel = new TranslateTransform();
            var arrows = new TextBlock { Text = ">>>", Width = 40, Foreground = ink, FontWeight = FontWeights.Bold,
                FontSize = 17, FontFamily = new FontFamily("Consolas"), RenderTransform = travel };
            track.Children.Add(arrows);
            rail.Children.Add(track);

            Action move = delegate {
                var motion = new DoubleAnimation(0, Math.Max(0, track.ActualWidth - arrows.Width), TimeSpan.FromSeconds(2.4)) {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                travel.BeginAnimation(TranslateTransform.XProperty, motion);
            };
            track.Loaded += delegate {
                if (!SystemParameters.ClientAreaAnimation) return;
                var colors = new ColorAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(2.9), RepeatBehavior = RepeatBehavior.Forever };
                colors.KeyFrames.Add(new LinearColorKeyFrame(ink.Color, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                colors.KeyFrames.Add(new LinearColorKeyFrame(Color.FromRgb(225, 38, 67), KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.95))));
                colors.KeyFrames.Add(new LinearColorKeyFrame(Color.FromRgb(8, 145, 102), KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.9))));
                colors.KeyFrames.Add(new LinearColorKeyFrame(ink.Color, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.9))));
                ink.BeginAnimation(SolidColorBrush.ColorProperty, colors);
                move();
            };
            track.SizeChanged += delegate { if (track.IsLoaded && SystemParameters.ClientAreaAnimation) move(); };
            track.Unloaded += delegate {
                travel.BeginAnimation(TranslateTransform.XProperty, null);
                ink.BeginAnimation(SolidColorBrush.ColorProperty, null);
            };
            return rail;
        }

        private static bool DotObservedRunning(DotWorkbenchWork check, string checkedAt)
        {
            DateTimeOffset when;
            var now = WorkStore.Now;
            return check != null && check.CheckError == null && check.Running &&
                SharedConversation.TryBeijingTime(checkedAt, out when) && when <= now && now - when <= TimeSpan.FromMinutes(10);
        }

        private static UIElement BuildDotCheck(WorkEvent item, DotWorkbenchWork check, string checkedAt)
        {
            var row = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            bool sameEvent = check != null && check.EventId == item.EventId;
            var progress = sameEvent ? check.ProgressPercent : item.ProgressPercent;
            var total = sameEvent ? check.MilestoneTotal : item.MilestoneTotal;
            var completed = sameEvent ? check.CompletedMilestones : item.Milestones == null ? 0 : item.Milestones.Count;
            if (progress.HasValue || total.HasValue)
            {
                string label = progress.HasValue ? "工作进度 " + progress.Value + "%" :
                    "里程碑 " + completed + " / " + total.Value;
                row.Children.Add(FollowCompact(label, 11.5, "#334155"));
                var bar = new ProgressBar { Maximum = progress.HasValue ? 100 : total.Value,
                    Value = progress.HasValue ? progress.Value : completed, Height = 4, Width = 155,
                    HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
                AutomationProperties.SetName(bar, label);
                row.Children.Add(bar);
            }
            if (checkedAt != null)
            {
                var status = FollowCompact("Dot 上次检查 " + FormatConversationClock(checkedAt, false) +
                    (check.CheckError == null ? "" : " · 部分来源待核对"), 11, "#475569");
                if (check.GeminiObservedAt != null)
                    status.ToolTip = "Gemini 已归集记录 " + FormatConversationClock(check.GeminiObservedAt, false) +
                        (check.GeminiState == null ? "" : " · " + check.GeminiState);
                row.Children.Add(status);
            }
            if (sameEvent && check.GptCheckedAt != null)
                row.Children.Add(FollowCompact("GPT 状态复核 " + FormatConversationClock(check.GptCheckedAt, false) +
                    " · " + check.GptStatus, 11, "#475569"));
            return row;
        }

        private static StreamGeometry GaugeSector(double x, double y, double inner, double outer, double start, double end)
        {
            var geometry = new StreamGeometry();
            using (var path = geometry.Open())
            {
                path.BeginFigure(GaugePoint(x, y, outer, start), true, true);
                path.ArcTo(GaugePoint(x, y, outer, end), new Size(outer, outer), 0,
                    false, SweepDirection.Clockwise, true, false);
                path.LineTo(GaugePoint(x, y, inner, end), true, false);
                path.ArcTo(GaugePoint(x, y, inner, start), new Size(inner, inner), 0,
                    false, SweepDirection.Counterclockwise, true, false);
            }
            return geometry;
        }

        private static Point GaugePoint(double x, double y, double radius, double degrees)
        {
            double angle = degrees * Math.PI / 180;
            return new Point(x + radius * Math.Cos(angle), y - radius * Math.Sin(angle));
        }

        private UIElement BuildWorkLinkActions(WorkEvent item, Action openLink, Action copyLink)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Link))
            {
                return new StackPanel { Visibility = Visibility.Collapsed };
            }

            Border box = new Border
            {
                Background = CreateBrush("#F8FAFC"),
                BorderBrush = CreateBrush("#E2E8F0"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 6, 0, 0)
            };

            StackPanel container = new StackPanel();
            box.Child = container;

            WrapPanel actionRow = new WrapPanel();

            Button openBtn = MakeActionButton("打开链接", "#EFF6FF", "#1D4ED8", "#BFDBFE");
            openBtn.Height = 26;
            openBtn.FontSize = 12;
            openBtn.Margin = new Thickness(0, 0, 8, 4);
            openBtn.ToolTip = item.Link.Trim();
            AutomationProperties.SetName(openBtn, "打开手工登记的链接");
            openBtn.Click += delegate
            {
                if (openLink != null)
                {
                    openLink();
                }
            };
            actionRow.Children.Add(openBtn);

            Button copyBtn = MakeActionButton("复制链接", "#FFFFFF", "#334155", "#CBD5E1");
            copyBtn.Height = 26;
            copyBtn.FontSize = 12;
            copyBtn.Margin = new Thickness(0, 0, 10, 4);
            AutomationProperties.SetName(copyBtn, "复制手工登记的链接");
            copyBtn.Click += delegate
            {
                if (copyLink != null)
                {
                    copyLink();
                }
            };
            actionRow.Children.Add(copyBtn);

            TextBlock hint = new TextBlock
            {
                Text = "手工登记的 HTTPS 或本机文件链接",
                FontSize = 11.5,
                Foreground = CreateBrush("#64748B"),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4)
            };
            actionRow.Children.Add(hint);

            container.Children.Add(actionRow);

            TextBlock urlText = new TextBlock
            {
                Text = item.Link.Trim(),
                FontSize = 11.5,
                Foreground = CreateBrush("#475569"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            };
            container.Children.Add(urlText);

            return box;
        }
    }
}
