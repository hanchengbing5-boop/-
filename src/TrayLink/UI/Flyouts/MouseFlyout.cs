using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TrayLink.Core.Models;
using TrayLink.Services;

namespace TrayLink.UI.Flyouts;

internal static class MouseFlyout
{
    public static FrameworkElement Build(DeviceInfo device, MouseControlService service, ThemeService theme)
    {
        var panel = new StackPanel();
        var status = Ui.Feedback(new SolidColorBrush(theme.Secondary));
        var content = new StackPanel();
        var card = new Border
        {
            CornerRadius = new CornerRadius(9), Padding = new Thickness(12),
            Margin = new Thickness(0, 7, 0, 7), Background = new SolidColorBrush(theme.Card), Child = content
        };
        panel.Children.Add(card);
        panel.Children.Add(status);
        bool applying = false;
        MouseState? shown = null;
        bool rendered = false;
        DispatcherTimer? speedDelay = null;
        DispatcherTimer? dpiDelay = null;

        void Render()
        {
            var state = service.State(device);
            if (applying || rendered && Equals(shown, state) && !service.Loading(device)) return;
            shown = state;
            rendered = true;
            speedDelay?.Stop();
            dpiDelay?.Stop();
            content.Children.Clear();
            if (state?.Dpi is int dpi)
            {
                string stageTag = state.ActiveStage >= 0 ? $" · 档位 {state.ActiveStage + 1}" : "";
                var dpiHeader = Ui.Text($"硬件 DPI · {dpi}{stageTag}", 15, true);
                content.Children.Add(dpiHeader);
                if (state.PollingRate is int hz)
                    content.Children.Add(Ui.Text($"回报率 {hz} Hz", color: new SolidColorBrush(theme.Secondary)));
                if (!service.WritesEnabled)
                {
                    content.Children.Add(Ui.Text("硬件写入已关闭，开启后可直接拖动自由调节 DPI。", color: new SolidColorBrush(theme.Secondary)));
                    content.Children.Add(Ui.Button("开启硬件 DPI 调节", () =>
                    {
                        service.EnableHardwareWrites();
                        status.Text = "已开启硬件 DPI 调节。";
                    }));
                }
                else if (!state.CanWriteDpi)
                {
                    content.Children.Add(Ui.Text("此驱动只报告当前 DPI。", color: new SolidColorBrush(theme.Secondary)));
                }

                var stages = state.DpiStages;
                if (stages.Count > 0)
                {
                    var presets = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
                    if (state.ActiveStage >= 0)
                    {
                        for (int i = 0; i < stages.Count; i++)
                        {
                            int stageIndex = i;
                            int stageDpi = stages[i];
                            var button = Ui.Button($"DPI{i + 1} · {stageDpi}", () =>
                                _ = ApplyAsync(provider => provider.SetDpiStageAsync(stageIndex)));
                            button.IsEnabled = state.CanWriteDpi && stageIndex != state.ActiveStage;
                            presets.Children.Add(button);
                        }
                    }
                    else
                    {
                        foreach (int stage in MouseControlService.QuickDpi(state))
                        {
                            var button = Ui.Button($"{stage}", () => _ = ApplyAsync(provider => provider.SetDpiAsync(stage)));
                            button.IsEnabled = state.CanWriteDpi && stage != dpi;
                            presets.Children.Add(button);
                        }
                    }
                    content.Children.Add(presets);
                }

                if (state.MinDpi is int minDpi && state.MaxDpi is int maxDpi)
                {
                    int step = Math.Max(1, state.DpiStep);
                    var slider = new Slider
                    {
                        Minimum = minDpi,
                        Maximum = maxDpi,
                        Value = Math.Clamp(dpi, minDpi, maxDpi),
                        TickFrequency = step,
                        SmallChange = step,
                        LargeChange = step * 4,
                        IsSnapToTickEnabled = true,
                        IsEnabled = state.CanWriteDpi,
                        Margin = new Thickness(0, 6, 0, 4)
                    };
                    System.Windows.Automation.AutomationProperties.SetName(slider, "自由硬件 DPI");

                    var row = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
                    var fineControls = new StackPanel { Orientation = Orientation.Horizontal };
                    var minus = Ui.Button($"-{step}", () => slider.Value = Math.Max(minDpi, slider.Value - step));
                    var plus = Ui.Button($"+{step}", () => slider.Value = Math.Min(maxDpi, slider.Value + step));
                    minus.IsEnabled = plus.IsEnabled = state.CanWriteDpi;
                    minus.MinHeight = plus.MinHeight = 26;
                    fineControls.Children.Add(minus);
                    fineControls.Children.Add(plus);
                    DockPanel.SetDock(fineControls, Dock.Right);

                    var amount = Ui.Text($"{(int)slider.Value} DPI（拖动即可生效）", color: new SolidColorBrush(theme.Secondary));
                    amount.VerticalAlignment = VerticalAlignment.Center;
                    row.Children.Add(fineControls);
                    row.Children.Add(amount);

                    dpiDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
                    dpiDelay.Tick += (_, _) =>
                    {
                        dpiDelay.Stop();
                        int target = (int)Math.Round(slider.Value / step) * step;
                        if (target != dpi && state.CanWriteDpi)
                            _ = ApplyAsync(provider => provider.SetDpiAsync(target));
                    };
                    slider.ValueChanged += (_, args) =>
                    {
                        int val = (int)Math.Round(args.NewValue / step) * step;
                        dpiHeader.Text = $"硬件 DPI · {val}{stageTag}";
                        amount.Text = $"{val} DPI";
                        if (state.CanWriteDpi)
                        {
                            dpiDelay.Stop();
                            dpiDelay.Start();
                        }
                    };
                    content.Children.Add(slider);
                    content.Children.Add(row);
                }
                else if (state.CanWriteDpi && stages.Count > 1)
                {
                    int selected = Enumerable.Range(0, stages.Count).MinBy(index => Math.Abs(stages[index] - dpi));
                    var amount = Ui.Text($"{stages[selected]} DPI");
                    var slider = new Slider { Minimum = 0, Maximum = stages.Count - 1, Value = selected,
                        TickFrequency = 1, IsSnapToTickEnabled = true, Margin = new Thickness(0, 5, 0, 3) };
                    System.Windows.Automation.AutomationProperties.SetName(slider, "硬件 DPI");
                    slider.ValueChanged += (_, args) => amount.Text = $"{stages[(int)args.NewValue]} DPI";
                    content.Children.Add(slider);
                    content.Children.Add(amount);
                    content.Children.Add(Ui.Button("应用 DPI", () =>
                        _ = ApplyAsync(provider => provider.SetDpiStageAsync((int)slider.Value))));
                }

                if (service.WritesEnabled && state.PollingRates is { Count: > 0 } rates)
                {
                    var picker = new ComboBox { ItemsSource = rates, MinHeight = 28, SelectedItem = state.PollingRate };
                    System.Windows.Automation.AutomationProperties.SetName(picker, "回报率 Hz");
                    content.Children.Add(Ui.Text("回报率（Hz）"));
                    content.Children.Add(picker);
                    content.Children.Add(Ui.Button("应用回报率", () =>
                    {
                        if (picker.SelectedItem is int rate) _ = ApplyAsync(provider => provider.SetPollingRateAsync(rate));
                    }));
                }
                return;
            }

            if (service.Loading(device))
            {
                content.Children.Add(Ui.Text("正在读取鼠标硬件状态…"));
                rendered = false;
                return;
            }
            content.Children.Add(Ui.Text("系统灵敏度模式", 15, true));
            content.Children.Add(Ui.Text("指针速度和加速应用到 Windows 的所有鼠标。", color: new SolidColorBrush(theme.Secondary)));
            var system = service.System.ReadState();
            if (system?.SystemSpeed is int speed)
            {
                var label = Ui.Text($"指针速度 {speed}/20");
                content.Children.Add(label);
                var slider = new Slider { Minimum = 1, Maximum = 20, TickFrequency = 1, IsSnapToTickEnabled = true,
                    Value = speed, Margin = new Thickness(0, 0, 0, 7) };
                System.Windows.Automation.AutomationProperties.SetName(slider, "Windows 指针速度");
                content.Children.Add(slider);
                speedDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
                speedDelay.Tick += (_, _) =>
                {
                    speedDelay.Stop();
                    status.Text = service.System.SetSpeed((int)slider.Value) ? "" : "Windows 未接受指针速度设置。";
                };
                slider.ValueChanged += (_, args) =>
                {
                    label.Text = $"指针速度 {(int)args.NewValue}/20";
                    speedDelay.Stop();
                    speedDelay.Start();
                };
                var quick = new WrapPanel();
                foreach (int value in service.Presets)
                    quick.Children.Add(Ui.Button($"{value}", () => slider.Value = value));
                content.Children.Add(quick);
            }

            if (system?.Acceleration is bool accelerated)
            {
                var acceleration = new CheckBox { Content = "提高指针精确度", IsChecked = accelerated,
                    Margin = new Thickness(0, 8, 0, 1) };
                acceleration.Click += (_, _) =>
                {
                    bool requested = acceleration.IsChecked == true;
                    if (service.System.SetAcceleration(requested)) return;
                    acceleration.IsChecked = !requested;
                    status.Text = "Windows 未接受指针加速设置。";
                };
                content.Children.Add(acceleration);
            }
        }

        async Task ApplyAsync(Func<Core.Interfaces.IMouseControlProvider, Task<bool>> change)
        {
            if (applying) return;
            applying = true;
            content.IsEnabled = false;
            status.Text = "正在应用…";
            try
            {
                bool success = await service.UpdateHardwareAsync(device, change);
                status.Text = success ? "已应用。" : "设备未确认设置。";
            }
            finally
            {
                applying = false;
                content.IsEnabled = true;
                Render();
            }
        }

        panel.Loaded += (_, _) =>
        {
            service.Changed += Render;
            Render();
            var current = service.State(device);
            if (current is null || current.Offline || current.Dpi is null)
                service.Refresh(device);
        };
        panel.Unloaded += (_, _) => { service.Changed -= Render; speedDelay?.Stop(); dpiDelay?.Stop(); };
        return panel;
    }
}
