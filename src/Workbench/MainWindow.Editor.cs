using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {
        private static readonly RoutedUICommand WorkAssistantCommand = new RoutedUICommand(
            "打开工作助手", "OpenWorkAssistant", typeof(MainWindow),
            new InputGestureCollection { new KeyGesture(Key.K, ModifierKeys.Control | ModifierKeys.Shift) });
        private Button _workAssistantNavigation;

        private Button BuildWorkAssistantNavigation(ControlTemplate template)
        {
            var label = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var icon = BuildRecipientIcon("Codex");
            icon.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(icon, Dock.Left);
            label.Children.Add(icon);
            label.Children.Add(new TextBlock { Text = "工作助手", VerticalAlignment = VerticalAlignment.Center });
            var button = new Button { Content = label, Template = template, Tag = false, Height = 38,
                Cursor = Cursors.Hand, FontSize = 13.5, Padding = new Thickness(12, 0, 12, 0),
                Margin = new Thickness(0, 4, 0, 6), HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center, Background = Brushes.Transparent,
                Foreground = CreateBrush("#CBD5E1") };
            button.ToolTip = "打开工作助手（Ctrl+Shift+K）";
            AutomationProperties.SetName(button, "工作助手");
            AutomationProperties.SetAcceleratorKey(button, "Ctrl+Shift+K");
            button.Command = WorkAssistantCommand;
            CommandBindings.Add(new CommandBinding(WorkAssistantCommand, (sender, args) => SwitchView(WorkAssistantView)));
            _workAssistantNavigation = button;
            return button;
        }

        internal static string WorkAssistantLink(CoordinationRoute route)
        {
            Guid id;
            return route != null && Guid.TryParseExact(route.ThreadId, "D", out id)
                ? "codex://threads/" + id.ToString("D") : null;
        }

        private readonly ControlTemplate _workCardTemplate = CreateWorkCardTemplate();

        private UIElement RenderWorkCard(WorkEvent item, bool editable, IList<WorkEvent> history, CodexOutputProjection outputs = null, bool pinned = false)
        {
            var body = new StackPanel();
            var outline = CreateBrush(WorkSurfaceOutline);
            var padding = new Thickness(12, 8, 12, 7);
            var margin = new Thickness(0, 0, 0, 8);

            string title = item.Title ?? "(无标题)";
            if (!String.IsNullOrWhiteSpace(item.Project) && !title.StartsWith(item.Project + " ", StringComparison.Ordinal))
                title = "[" + item.Project + "] " + title;
            var name = FollowCompact(title, 14.5, "#0F172A");
            name.VerticalAlignment = VerticalAlignment.Center;
            if (editable)
            {
                name.TextWrapping = TextWrapping.Wrap;
                name.MaxHeight = 39;
            }
            name.FontWeight = FontWeights.Bold;
            name.ToolTip = editable ? title + (pinned ? "\n右键取消置顶" : "\n右键置顶") : title;
            var heading = new DockPanel();
            if (editable && _services.HasUnreadWorkResult(item.WorkId, history))
            {
                var badge = BuildNewWorkResultBadge();
                DockPanel.SetDock(badge, Dock.Right);
                heading.Children.Add(badge);
            }
            heading.Children.Add(name);
            if (pinned)
            {
                var pinLabel = FollowCompact("置顶", 11, "#64748B");
                pinLabel.VerticalAlignment = VerticalAlignment.Center;
                pinLabel.Margin = new Thickness(0, 0, 8, 0);
                DockPanel.SetDock(pinLabel, Dock.Left);
                heading.Children.Insert(0, pinLabel);
            }
            body.Children.Add(heading);

            bool running = editable && (_services.IsWorkConversationActive(item.WorkId) ||
                (outputs != null && DotObservedRunning(outputs.DotWork, outputs.DotCheckedAt)));
            if (running) body.Children.Add(BuildRunningWorkTrack());
            var content = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
            var stage = BuildWorkStageGauge(item.Status, running);
            if (editable)
            {
                stage.Margin = new Thickness(0);
                stage.Background = Brushes.Transparent;
                stage.BorderThickness = new Thickness(0);
                var command = new StackPanel();
                command.Children.Add(new Viewbox { Child = stage, Width = 89, Height = 52, Stretch = Stretch.Uniform });
                var caption = FollowCompact("更新阶段与结果", 11, "#1D4ED8");
                caption.TextAlignment = TextAlignment.Center;
                command.Children.Add(caption);
                var update = MakeActionButton("", "#F8FAFC", "#1D4ED8", "#DCE2EC");
                update.Content = command;
                update.Height = Double.NaN;
                update.Padding = new Thickness(5, 0, 5, 2);
                update.Margin = new Thickness(10, 0, 0, 0);
                update.VerticalAlignment = VerticalAlignment.Top;
                update.ToolTip = "点击选择新阶段或标记处理结果";
                AutomationProperties.SetName(update, "更新阶段与结果，当前" + item.Status);
                if (running) AutomationProperties.SetItemStatus(update, "对话运行中");
                update.Click += delegate { RecordWorkProcess(item); };
                DockPanel.SetDock(update, Dock.Right);
                content.Children.Add(update);
            }
            else
            {
                DockPanel.SetDock(stage, Dock.Right);
                content.Children.Add(stage);
            }

            var glance = new StackPanel();
            var signals = new DockPanel();
            var latestResult = history.LastOrDefault(record => record.Outcome != null);
            if (latestResult != null)
            {
                var result = WorkOutcomeBadge(latestResult.Outcome);
                result.ToolTip = "最近一次标记的处理结果";
                DockPanel.SetDock(result, Dock.Left);
                signals.Children.Add(result);
            }
            var next = FollowCompact(item.Next == null ? ProcessNoteHeading(item.Note) : "下一步  " + item.Next, 12);
            next.VerticalAlignment = VerticalAlignment.Center;
            if (editable)
            {
                next.TextWrapping = TextWrapping.Wrap;
                next.MaxHeight = 34;
            }
            next.ToolTip = item.Next ?? item.Note;
            signals.Children.Add(next);
            glance.Children.Add(signals);
            if (editable) glance.Children.Add(BuildDotCheck(item, outputs == null ? null : outputs.DotWork,
                outputs == null ? null : outputs.DotCheckedAt));
            if (!String.IsNullOrWhiteSpace(item.Blocker)) glance.Children.Add(BuildWorkBlocker(item, editable));
            if (editable)
            {
                var setup = BuildWorkSetupStatus(item.WorkId);
                if (setup != null) glance.Children.Add(setup);
                var historyButton = MakeActionButton("阶段历史", "#FFFFFF", "#334155", "#CBD5E1");
                historyButton.Height = 25;
                historyButton.HorizontalAlignment = HorizontalAlignment.Left;
                historyButton.Margin = new Thickness(0, 5, 0, 0);
                historyButton.Click += delegate { ShowFollowDetail("工作阶段历史", BuildStageHistory(history, outputs)); };
                glance.Children.Add(historyButton);
            }
            else glance.Children.Add(BuildProgressRail(history, true));
            content.Children.Add(glance);
            body.Children.Add(content);
            var artifacts = editable ? BuildBoardArtifacts(outputs) : null;
            if (artifacts != null) body.Children.Add(artifacts);
            if (!editable) return new Border { Background = Brushes.White, BorderBrush = outline,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(CardRadius), Child = body, Padding = padding, Margin = margin };
            var open = new Button { Content = body, Template = _workCardTemplate, Background = Brushes.White,
                BorderBrush = outline, BorderThickness = new Thickness(1), Margin = margin, Padding = padding,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Cursor = Cursors.Hand, FocusVisualStyle = null };
            AutomationProperties.SetName(open, "打开工作跟进 · " + item.Title);
            var pin = new MenuItem { Header = pinned ? "取消置顶" : "置顶" };
            open.ContextMenu = new ContextMenu();
            open.ContextMenu.Items.Add(pin);
            if (pinned) AutomationProperties.SetItemStatus(open, "已置顶");
            pin.Click += delegate {
                try { _services.SetWorkPinned(item.WorkId, !pinned); }
                catch (IOException error) { ShowBanner(error.Message, true); }
                catch (UnauthorizedAccessException error) { ShowBanner(error.Message, true); }
            };
            open.Click += (sender, args) => {
                if (!ReferenceEquals(args.OriginalSource, open) || primaryComposer.Sending) return;
                OpenHandoffComposer(item);
                try { _services.ReadReceipts.Mark(item.WorkId, _services.ReadReceipts.WorkResults(history)); }
                catch (IOException error) { ShowBanner(error.Message, true); }
                catch (UnauthorizedAccessException error) { ShowBanner(error.Message, true); }
            };
            return open;
        }

        private UIElement BuildWorkSetupStatus(string workId)
        {
            string status = _services.Coordination.WorkSetupStatus(workId);
            if (string.IsNullOrWhiteSpace(status)) return null;
            var row = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
            if (_services.Coordination.WorkSetupCanRetry(workId))
            {
                var retry = MakeActionButton("重试绑定", "#FFFFFF", "#1D4ED8", "#BFDBFE");
                retry.Height = 25;
                retry.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(retry, Dock.Right);
                row.Children.Add(retry);
                retry.Click += async delegate
                {
                    retry.IsEnabled = false;
                    try { await RequestNewWorkSetup(workId, true); }
                    finally { retry.IsEnabled = true; }
                };
            }
            var message = FollowText(status, "#475569");
            message.FontSize = 12;
            message.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(message);
            return row;
        }

        private static TextBlock BuildNewWorkResultBadge()
        {
            var rainbow = new LinearGradientBrush();
            rainbow.StartPoint = new Point(0, 0.5);
            rainbow.EndPoint = new Point(1, 0.5);
            string[] colors = { "#D11D52", "#B95105", "#16744D", "#2159CB", "#7B39BA" };
            for (int i = 0; i < colors.Length; i++)
                rainbow.GradientStops.Add(new GradientStop(CreateBrush(colors[i]).Color, (double)i / (colors.Length - 1)));
            rainbow.Freeze();
            var badge = new TextBlock { Text = "new！！！", Foreground = rainbow, FontSize = 18,
                FontStyle = FontStyles.Italic, FontWeight = FontWeights.Black, Margin = new Thickness(12, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center, ToolTip = "有未查看的完成结果" };
            AutomationProperties.SetName(badge, "有未查看的完成结果");
            return badge;
        }

        private static ControlTemplate CreateWorkCardTemplate()
        {
            var border = new FrameworkElementFactory(typeof(Border), "WorkCardBorder");
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(CardRadius));
            border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, CreateBrush("#F5F9FF"), "WorkCardBorder"));
            hover.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#A7BEDD"), "WorkCardBorder"));
            template.Triggers.Add(hover);
            var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
            focus.Setters.Add(new Setter(Border.BorderBrushProperty, CreateBrush("#2563EB"), "WorkCardBorder"));
            template.Triggers.Add(focus);
            return template;
        }

        private static Border WorkOutcomeBadge(string text)
        {
            var color = OutcomeBrush(text);
            var label = FollowCompact(text, 11, color.Color.ToString());
            label.FontWeight = FontWeights.SemiBold;
            return new Border { Child = label, Padding = new Thickness(6, 1, 6, 1),
                Background = CreateBrush("#F8FAFC"), BorderBrush = color, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 7, 0) };
        }

        private async void UseWorkLink(string link, bool open)
        {
            try
            {
                if (open)
                {
                    string target;
                    var provider = WorkBindings.WebSourceProvider(link, out target);
                    if (provider == null) WorkLink.Open(link);
                    else await Task.Run(() => _services.Coordination.OpenBoundWebSource(provider, target));
                }
                else
                {
                    Clipboard.SetText(link);
                    ShowBanner("已复制跳转链接。", false);
                }
            }
            catch (Exception ex) { ShowBanner("跳转链接操作失败：" + ex.Message, true); }
        }

    }
}
