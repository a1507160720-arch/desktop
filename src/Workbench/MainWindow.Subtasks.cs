using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    public partial class MainWindow
    {
        private string _expandedSubtaskWorkId;
        private readonly HashSet<string> _expandedSubtaskRows = new HashSet<string>(StringComparer.Ordinal);

        internal static string SubtaskStatusLabel(string state)
        {
            switch (state)
            {
                case "planned": return "待启动";
                case "starting": return "启动待核对";
                case "running": return "进行中";
                case "blocked": return "受阻";
                case "done": return "已完成";
                case "failed": return "失败";
                case "skipped": return "未执行";
                default: return "状态未识别";
            }
        }

        private Expander BuildSubtaskMonitor(WorkEvent work)
        {
            var monitor = new Expander { Header = "并行子任务", IsExpanded = _expandedSubtaskWorkId == work.WorkId,
                Margin = new Thickness(0, 8, 0, 0) };
            AutomationProperties.SetName(monitor, "并行子任务");
            var content = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            var summary = FollowCompact("", 12, "#475569");
            summary.Margin = new Thickness(0, 0, 0, 6);
            summary.Visibility = Visibility.Collapsed;
            AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
            content.Children.Add(summary);
            var rows = new StackPanel();
            content.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 252,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            monitor.Content = content;
            string structure = null;
            var refreshRows = new Dictionary<string, Action<SubtaskReport>>(StringComparer.Ordinal);
            bool loaded = false, refreshing = false;
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1.5) };
            Action<string> showNotice = message => {
                summary.Text = message ?? "";
                summary.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
            };
            Action refresh = async delegate {
                if (refreshing || !loaded || !monitor.IsExpanded) return;
                refreshing = true;
                try
                {
                    var batches = await Task.Run(() => _services.Conversation.SubtaskMonitorForWork(work.WorkId));
                    if (!loaded || !monitor.IsExpanded) return;
                    string current = String.Join("|", batches.Select(batch => batch.TicketId + ":" +
                        String.Join(",", batch.Tasks.Select(t => t.Key))));
                    if (structure != current)
                    {
                        rows.Children.Clear();
                        refreshRows.Clear();
                        foreach (var batch in batches)
                        {
                            var group = new StackPanel();
                            var title = FollowCompact(batch.Title, 13, "#334155");
                            title.FontWeight = FontWeights.SemiBold;
                            title.Margin = new Thickness(0, 0, 0, 3);
                            title.ToolTip = batch.Title;
                            group.Children.Add(title);
                            foreach (var item in batch.Tasks)
                            {
                                string key = batch.TicketId + "/" + item.Key;
                                Action<SubtaskReport> update;
                                group.Children.Add(BuildSubtaskLane(key, out update));
                                refreshRows.Add(key, update);
                            }
                            rows.Children.Add(FollowPanel(group));
                        }
                        structure = current;
                    }
                    foreach (var batch in batches)
                        foreach (var item in batch.Tasks)
                            refreshRows[batch.TicketId + "/" + item.Key](item);
                    showNotice(refreshRows.Count == 0 ? "暂无并行子任务" : null);
                }
                catch (IOException) { showNotice("刷新暂时失败，正在重试"); }
                catch (InvalidDataException) { showNotice("子任务记录需要核对"); }
                catch (UnauthorizedAccessException) { showNotice("子任务记录读取受限"); }
                finally { refreshing = false; }
            };
            timer.Tick += delegate { refresh(); };
            Action refreshIfOpen = delegate {
                if (!loaded || !monitor.IsExpanded) return;
                refresh();
                timer.Start();
            };
            monitor.Loaded += delegate { loaded = true; refreshIfOpen(); };
            monitor.Unloaded += delegate { loaded = false; timer.Stop(); };
            monitor.Expanded += (sender, args) => {
                if (args.OriginalSource != monitor) return;
                _expandedSubtaskWorkId = work.WorkId;
                refreshIfOpen();
            };
            monitor.Collapsed += (sender, args) => {
                if (args.OriginalSource != monitor) return;
                if (_expandedSubtaskWorkId == work.WorkId) _expandedSubtaskWorkId = null;
                timer.Stop();
            };
            return monitor;
        }

        private Expander BuildSubtaskLane(string key, out Action<SubtaskReport> update)
        {
            var heading = new Grid { Margin = new Thickness(4, 0, 4, 0), MinHeight = 28 };
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
            var worker = FollowCompact("", 13, "#0F172A");
            worker.VerticalAlignment = VerticalAlignment.Center;
            worker.FontWeight = FontWeights.SemiBold;
            heading.Children.Add(worker);

            var track = new Canvas { Height = 24, Margin = new Thickness(9, 0, 9, 0), ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            Grid.SetColumn(track, 1);
            heading.Children.Add(track);
            var rail = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = CreateBrush("#CBD5E1") };
            Canvas.SetTop(rail, 10.5);
            track.Children.Add(rail);
            var checkpoints = new Ellipse[3];
            for (int i = 0; i < checkpoints.Length; i++)
            {
                checkpoints[i] = new Ellipse { Width = 7, Height = 7, Fill = CreateBrush("#CBD5E1"),
                    Stroke = Brushes.White, StrokeThickness = 1 };
                Canvas.SetTop(checkpoints[i], 8.5);
                track.Children.Add(checkpoints[i]);
            }
            const double iconSize = 21;
            var translate = new TranslateTransform();
            var symbol = new TextBlock { Text = "◆", FontFamily = new FontFamily("Segoe UI Emoji, Segoe UI Symbol"),
                FontSize = 12, Foreground = Brushes.White, TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var badge = new Border { Width = iconSize, Height = iconSize, CornerRadius = new CornerRadius(iconSize / 2),
                BorderThickness = new Thickness(1), BorderBrush = Brushes.White, Child = symbol, RenderTransform = translate };
            Canvas.SetTop(badge, 1.5);
            track.Children.Add(badge);

            var progress = FollowCompact("", 12);
            progress.VerticalAlignment = VerticalAlignment.Center;
            progress.TextAlignment = TextAlignment.Right;
            progress.FontWeight = FontWeights.SemiBold;
            Grid.SetColumn(progress, 2);
            heading.Children.Add(progress);

            var details = new StackPanel { Margin = new Thickness(26, 4, 4, 9) };
            var taskTitle = FollowText("");
            var notes = FollowText("");
            var evidence = FollowCompact("", 11, "#64748B");
            details.Children.Add(taskTitle);
            details.Children.Add(notes);
            details.Children.Add(evidence);
            var lane = new Expander { Header = heading, Content = details,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, IsExpanded = _expandedSubtaskRows.Contains(key) };
            lane.SizeChanged += (sender, args) => {
                if (args.WidthChanged) heading.Width = Math.Max(0, args.NewSize.Width - 36);
            };
            lane.Expanded += delegate { _expandedSubtaskRows.Add(key); };
            lane.Collapsed += delegate { _expandedSubtaskRows.Remove(key); };

            SubtaskReport previous = null;
            Action place = delegate {
                double span = Math.Max(0, track.ActualWidth - iconSize);
                Canvas.SetLeft(rail, iconSize / 2);
                rail.Width = span;
                for (int i = 0; i < checkpoints.Length; i++)
                    Canvas.SetLeft(checkpoints[i], iconSize / 2 + span * i / 2 - checkpoints[i].Width / 2);
                string state = previous == null ? null : previous.State;
                translate.BeginAnimation(TranslateTransform.XProperty, null);
                translate.X = previous != null && previous.Final ? span :
                    state == "planned" || state == "starting" ? 0 : span / 2;
                if (state != "running" || !track.IsLoaded || !track.IsVisible ||
                    !SystemParameters.ClientAreaAnimation || span < 30) return;
                double start = span * 0.18, end = span * 0.82;
                translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(start, end,
                    TimeSpan.FromSeconds((end - start) / 72)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
            };
            track.Loaded += delegate { place(); };
            track.SizeChanged += delegate { place(); };
            track.IsVisibleChanged += delegate { place(); };
            track.Unloaded += delegate { translate.BeginAnimation(TranslateTransform.XProperty, null); };
            update = item => {
                bool stateChanged = previous == null || previous.State != item.State;
                if (previous != null && !stateChanged && previous.Title == item.Title && previous.Detail == item.Detail &&
                    previous.UpdatedAt == item.UpdatedAt && previous.WorkerName == item.WorkerName &&
                    previous.WorkerIcon == item.WorkerIcon) return;
                previous = item;
                worker.Text = String.IsNullOrWhiteSpace(item.WorkerName) ? item.Title : item.WorkerName;
                worker.ToolTip = worker.Text;
                symbol.Text = String.IsNullOrWhiteSpace(item.WorkerIcon) ? "◆" : item.WorkerIcon;
                progress.Text = SubtaskStatusLabel(item.State);
                var color = CreateBrush(SubtaskTrackColor(item.State));
                badge.Background = color;
                progress.Foreground = color;
                taskTitle.Text = item.Title;
                taskTitle.Visibility = worker.Text == item.Title ? Visibility.Collapsed : Visibility.Visible;
                notes.Text = item.Detail ?? "";
                notes.Visibility = String.IsNullOrWhiteSpace(item.Detail) ? Visibility.Collapsed : Visibility.Visible;
                evidence.Text = SubtaskLocalTime(item.UpdatedAt);
                AutomationProperties.SetName(lane, worker.Text + " · " + progress.Text + " · 记录详情");
                if (stateChanged) place();
            };
            return lane;
        }

        private static string SubtaskTrackColor(string state)
        {
            switch (state)
            {
                case "running": return "#1D4ED8";
                case "starting": return "#476C9B";
                case "done": return "#047857";
                case "failed": return "#B91C1C";
                case "blocked": return "#A85A0A";
                default: return "#64748B";
            }
        }

        internal static string SubtaskLocalTime(string value)
        {
            DateTimeOffset timestamp;
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp)
                ? timestamp.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " 北京时间"
                : "时间未核对";
        }
    }
}
