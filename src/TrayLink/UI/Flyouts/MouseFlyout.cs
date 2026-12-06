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
                var dpiHeader = Ui.Text($"硬件 DPI · {dpi}{stageTag}", 16, true);
                content.Children.Add(dpiHeader);
                if (state.PollingRate is int hz)
                    content.Children.Add(Ui.Text($"回报率 {hz} Hz", color: new SolidColorBrush(theme.Secondary)));
                if (!service.WritesEnabled)
                {
                    content.Children.Add(Ui.Text("硬件写入已关闭，开启后可直接拖动自由调节 DPI。", color: new SolidColorBrush(theme.Secondary)));
                    content.Children.Add(Ui.PrimaryButton("开启硬件 DPI 调节", () =>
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
                            var button = Ui.PillButton($"DPI{i + 1} · {stageDpi}", stageIndex == state.ActiveStage, () =>
                            {
                                if (stageIndex != state.ActiveStage) _ = ApplyAsync(provider => provider.SetDpiStageAsync(stageIndex));
                            });
                            button.IsEnabled = state.CanWriteDpi || stageIndex == state.ActiveStage;
                            presets.Children.Add(button);
                        }
                    }
                    else
                    {
                        foreach (int stage in MouseControlService.QuickDpi(state))
                        {
                            var button = Ui.PillButton($"{stage}", stage == dpi, () =>
                            {
                                if (stage != dpi) _ = ApplyAsync(provider => provider.SetDpiAsync(stage));
                            });
                            button.IsEnabled = state.CanWriteDpi || stage == dpi;
                            presets.Children.Add(button);
                        }
                    }
                    content.Children.Add(presets);
                }

                if (state.MinDpi is int minDpi && state.MaxDpi is int maxDpi)
                {
                    int step = Math.Max(1, state.DpiStep);
                    bool nonlinear = maxDpi > 6000 && minDpi < 3200;
                    const double SplitPos = 55.0;
                    const int SplitDpi = 3200;

                    double DpiToSlider(int d)
                    {
                        int c = Math.Clamp(d, minDpi, maxDpi);
                        if (!nonlinear) return c;
                        return c <= SplitDpi
                            ? (c - minDpi) / (double)(SplitDpi - minDpi) * SplitPos
                            : SplitPos + (c - SplitDpi) / (double)(maxDpi - SplitDpi) * (100.0 - SplitPos);
                    }

                    int SliderToDpi(double pos)
                    {
                        double raw = !nonlinear ? pos
                            : pos <= SplitPos
                                ? minDpi + (pos / SplitPos) * (SplitDpi - minDpi)
                                : SplitDpi + ((pos - SplitPos) / (100.0 - SplitPos)) * (maxDpi - SplitDpi);
                        return Math.Clamp((int)Math.Round(raw / step) * step, minDpi, maxDpi);
                    }

                    int currentTarget = Math.Clamp(dpi, minDpi, maxDpi);
                    bool syncingSlider = false;
                    var slider = nonlinear
                        ? Ui.Slider(0, 100, DpiToSlider(currentTarget), 0.5)
                        : Ui.Slider(minDpi, maxDpi, currentTarget, step);
                    slider.SmallChange = nonlinear ? 1 : step;
                    slider.LargeChange = nonlinear ? 5 : step * 4;
                    slider.IsEnabled = state.CanWriteDpi;
                    slider.Margin = new Thickness(0, 2, 0, 2);
                    System.Windows.Automation.AutomationProperties.SetName(slider, "自由硬件 DPI");

                    var row = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
                    var fineControls = new StackPanel { Orientation = Orientation.Horizontal };
                    var input = new TextBox
                    {
                        Text = currentTarget.ToString(),
                        Width = 58,
                        MaxLength = 5,
                        IsEnabled = state.CanWriteDpi,
                        Padding = new Thickness(5, 2, 5, 2),
                        Margin = new Thickness(0, 0, 5, 0),
                        VerticalContentAlignment = VerticalAlignment.Center,
                        HorizontalContentAlignment = HorizontalAlignment.Center
                    };
                    System.Windows.Automation.AutomationProperties.SetName(input, "输入 DPI 数值");

                    void SetTargetDpi(int targetDpi, bool immediate)
                    {
                        int snapped = Math.Clamp((int)Math.Round(targetDpi / (double)step) * step, minDpi, maxDpi);
                        currentTarget = snapped;
                        syncingSlider = true;
                        slider.Value = DpiToSlider(snapped);
                        syncingSlider = false;
                        input.Text = snapped.ToString();
                        dpiHeader.Text = $"硬件 DPI · {snapped}{stageTag}";
                        if (!state.CanWriteDpi) return;
                        if (immediate)
                        {
                            dpiDelay?.Stop();
                            if (snapped != dpi) _ = ApplyAsync(provider => provider.SetDpiAsync(snapped));
                        }
                        else
                        {
                            dpiDelay?.Stop();
                            dpiDelay?.Start();
                        }
                    }

                    var minus = Ui.Button($"-{step}", () => SetTargetDpi(currentTarget - step, immediate: false));
                    var plus = Ui.Button($"+{step}", () => SetTargetDpi(currentTarget + step, immediate: false));
                    minus.IsEnabled = plus.IsEnabled = state.CanWriteDpi;
                    minus.MinHeight = plus.MinHeight = 26;
                    minus.Width = plus.Width = 42;
                    minus.Padding = plus.Padding = new Thickness(2, 0, 2, 0);
                    fineControls.Children.Add(input);
                    fineControls.Children.Add(minus);
                    fineControls.Children.Add(plus);
                    DockPanel.SetDock(fineControls, Dock.Right);

                    var hint = Ui.Text(nonlinear ? "前半段精细 100–3200" : "拖动或输入生效", 11, color: new SolidColorBrush(theme.Secondary));
                    hint.VerticalAlignment = VerticalAlignment.Center;
                    hint.Margin = new Thickness(0);
                    row.Children.Add(fineControls);
                    row.Children.Add(hint);

                    input.KeyDown += (_, args) =>
                    {
                        if (args.Key == System.Windows.Input.Key.Enter && int.TryParse(input.Text.Trim(), out int typed))
                        {
                            SetTargetDpi(typed, immediate: true);
                            args.Handled = true;
                        }
                    };
                    input.LostFocus += (_, _) =>
                    {
                        if (int.TryParse(input.Text.Trim(), out int typed) && typed != currentTarget)
                            SetTargetDpi(typed, immediate: true);
                        else
                            input.Text = currentTarget.ToString();
                    };

                    dpiDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
                    dpiDelay.Tick += (_, _) =>
                    {
                        if (slider.IsMouseCaptureWithin) return;
                        dpiDelay.Stop();
                        if (currentTarget != dpi && state.CanWriteDpi)
                            _ = ApplyAsync(provider => provider.SetDpiAsync(currentTarget));
                    };
                    slider.ValueChanged += (_, args) =>
                    {
                        if (syncingSlider) return;
                        int val = SliderToDpi(args.NewValue);
                        currentTarget = val;
                        dpiHeader.Text = $"硬件 DPI · {val}{stageTag}";
                        if (!input.IsKeyboardFocused) input.Text = val.ToString();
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
                    var slider = Ui.Slider(0, stages.Count - 1, selected);
                    System.Windows.Automation.AutomationProperties.SetName(slider, "硬件 DPI");
                    slider.ValueChanged += (_, args) => amount.Text = $"{stages[(int)args.NewValue]} DPI";
                    content.Children.Add(slider);
                    content.Children.Add(amount);
                    content.Children.Add(Ui.Button("应用 DPI", () =>
                        _ = ApplyAsync(provider => provider.SetDpiStageAsync((int)slider.Value))));
                }

                if (service.WritesEnabled && state.PollingRates is { Count: > 0 } rates)
                {
                    var picker = Ui.ComboBox();
                    picker.ItemsSource = rates;
                    picker.SelectedItem = state.PollingRate;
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
            content.Children.Add(Ui.Text("系统灵敏度模式", 16, true));
            content.Children.Add(Ui.Text("指针速度和加速应用到 Windows 的所有鼠标。", 12, color: new SolidColorBrush(theme.Secondary)));
            var system = service.System.ReadState();
            if (system?.SystemSpeed is int speed)
            {
                var label = Ui.Text($"指针速度 {speed}/20");
                content.Children.Add(label);
                var slider = Ui.Slider(1, 20, speed);
                slider.Margin = new Thickness(0, 0, 0, 4);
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
                {
                    var preset = Ui.PillButton($"{value}", speed == value, () => slider.Value = value);
                    slider.ValueChanged += (_, args) => Ui.SetPillSelected(preset, (int)args.NewValue == value);
                    quick.Children.Add(preset);
                }
                content.Children.Add(quick);
            }

            if (system?.Acceleration is bool accelerated)
            {
                var acceleration = Ui.ToggleSwitch("提高指针精确度", accelerated);
                acceleration.Margin = new Thickness(0, 8, 0, 1);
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
