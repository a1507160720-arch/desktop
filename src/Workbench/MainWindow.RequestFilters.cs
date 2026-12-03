using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace DailyWorkDesk
{
    public partial class MainWindow : Window
    {
        private UIElement BuildRequestFilters(
            TextBlock countText,
            string activeDestination,
            string activeState,
            Action<string, string> filterChanged)
        {
            Border bar = new Border
            {
                Background = Brushes.White,
                BorderBrush = CreateBrush(WorkSurfaceOutline),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(CardRadius),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 10)
            };

            DockPanel dock = new DockPanel();

            countText.FontSize = 12.5;
            countText.FontWeight = FontWeights.SemiBold;
            countText.Foreground = CreateBrush("#334155");
            countText.VerticalAlignment = VerticalAlignment.Center;
            countText.Margin = new Thickness(12, 0, 0, 0);
            DockPanel.SetDock(countText, Dock.Right);
            dock.Children.Add(countText);

            WrapPanel controls = new WrapPanel
            {
                VerticalAlignment = VerticalAlignment.Center
            };

            controls.Children.Add(new TextBlock
            {
                Text = "接手方：",
                FontSize = 12.5,
                Foreground = CreateBrush("#475569"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });

            ComboBox destCombo = new ComboBox
            {
                Width = 136,
                Height = 28,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 14, 0)
            };
            AutomationProperties.SetName(destCombo, "按接手方筛选交接请求");
            controls.Children.Add(destCombo);

            controls.Children.Add(new TextBlock
            {
                Text = "交接状态：",
                FontSize = 12.5,
                Foreground = CreateBrush("#475569"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });

            ComboBox stateCombo = new ComboBox
            {
                Width = 136,
                Height = 28,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            AutomationProperties.SetName(stateCombo, "按交接状态筛选交接请求");
            controls.Children.Add(stateCombo);

            bool initializing = true;

            destCombo.Items.Add("全部接手方");
            int selectedDestIndex = 0;
            if (DispatchQueue.Destinations != null)
            {
                int idx = 1;
                foreach (string dest in DispatchQueue.Destinations)
                {
                    if (string.IsNullOrWhiteSpace(dest)) continue;
                    string trimmed = dest.Trim();
                    destCombo.Items.Add(trimmed);
                    if (!string.IsNullOrEmpty(activeDestination) &&
                        string.Equals(trimmed, activeDestination.Trim(), StringComparison.Ordinal))
                    {
                        selectedDestIndex = idx;
                    }
                    idx++;
                }
            }
            destCombo.SelectedIndex = selectedDestIndex;

            stateCombo.Items.Add("全部状态");
            int selectedStateIndex = 0;
            if (DispatchQueue.States != null)
            {
                int idx = 1;
                foreach (string st in DispatchQueue.States)
                {
                    if (string.IsNullOrWhiteSpace(st)) continue;
                    string trimmed = st.Trim();
                    stateCombo.Items.Add(trimmed);
                    if (!string.IsNullOrEmpty(activeState) &&
                        string.Equals(trimmed, activeState.Trim(), StringComparison.Ordinal))
                    {
                        selectedStateIndex = idx;
                    }
                    idx++;
                }
            }
            stateCombo.SelectedIndex = selectedStateIndex;

            int pendingStateIndex = stateCombo.Items.IndexOf("待转交");

            ToggleButton pendingToggle = new ToggleButton
            {
                Content = "只看待转交",
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(0, 0, 10, 0),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                FontSize = 12,
                IsEnabled = (pendingStateIndex > 0)
            };

            Action syncPendingToggle = delegate
            {
                bool isPendingOnly = (pendingStateIndex > 0 && stateCombo.SelectedIndex == pendingStateIndex);
                pendingToggle.IsChecked = isPendingOnly;
                pendingToggle.Background = isPendingOnly ? CreateBrush("#FEF3C7") : CreateBrush("#F8FAFC");
                pendingToggle.BorderBrush = isPendingOnly ? CreateBrush("#F59E0B") : CreateBrush("#CBD5E1");
                pendingToggle.Foreground = isPendingOnly ? CreateBrush("#92400E") : CreateBrush("#334155");
                pendingToggle.FontWeight = isPendingOnly ? FontWeights.SemiBold : FontWeights.Normal;
                AutomationProperties.SetName(
                    pendingToggle,
                    isPendingOnly ? "只看待转交，已开启" : "只看待转交，未开启");
            };

            syncPendingToggle();

            RoutedEventHandler onToggleChanged = delegate
            {
                if (initializing) return;
                if (pendingToggle.IsChecked == true)
                {
                    if (pendingStateIndex > 0)
                    {
                        stateCombo.SelectedIndex = pendingStateIndex;
                    }
                }
                else
                {
                    stateCombo.SelectedIndex = 0;
                }
            };
            pendingToggle.Checked += onToggleChanged;
            pendingToggle.Unchecked += onToggleChanged;

            Button resetBtn = MakeActionButton("重置筛选", "#F8FAFC", "#334155", "#CBD5E1");
            resetBtn.Height = 28;
            resetBtn.FontSize = 12;
            bool hasActiveFilter = (selectedDestIndex > 0) || (selectedStateIndex > 0);
            resetBtn.Visibility = hasActiveFilter ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(resetBtn, "重置交接队列筛选条件");

            SelectionChangedEventHandler onSelectionChanged = delegate
            {
                if (initializing) return;
                initializing = true;
                syncPendingToggle();
                initializing = false;

                string nextDest = (destCombo.SelectedIndex > 0 && destCombo.SelectedItem != null)
                    ? destCombo.SelectedItem.ToString()
                    : null;
                string nextState = (stateCombo.SelectedIndex > 0 && stateCombo.SelectedItem != null)
                    ? stateCombo.SelectedItem.ToString()
                    : null;

                resetBtn.Visibility = (!string.IsNullOrEmpty(nextDest) || !string.IsNullOrEmpty(nextState))
                    ? Visibility.Visible
                    : Visibility.Collapsed;

                if (filterChanged != null)
                {
                    filterChanged(nextDest, nextState);
                }
            };

            destCombo.SelectionChanged += onSelectionChanged;
            stateCombo.SelectionChanged += onSelectionChanged;

            resetBtn.Click += delegate
            {
                initializing = true;
                destCombo.SelectedIndex = 0;
                stateCombo.SelectedIndex = 0;
                syncPendingToggle();
                resetBtn.Visibility = Visibility.Collapsed;
                initializing = false;

                if (filterChanged != null)
                {
                    filterChanged(null, null);
                }
            };

            initializing = false;

            controls.Children.Add(pendingToggle);
            controls.Children.Add(resetBtn);

            dock.Children.Add(controls);
            bar.Child = dock;
            return bar;
        }
    }
}
