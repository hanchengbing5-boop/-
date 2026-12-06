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

        void Render()
        {
            var state = service.State(device);
            if (applying || rendered && Equals(shown, state) && !service.Loading(device)) return;
            shown = state;
            rendered = true;
            speedDelay?.Stop();
            content.Children.Clear();
            if (state?.Dpi is int dpi)
            {
                content.Children.Add(Ui.Text($"硬件 DPI · {dpi}", 15, true));
                if (state.PollingRate is int hz) content.Children.Add(Ui.Text($"回报率 {hz} Hz"));
                if (!state.CanWriteDpi)
                    content.Children.Add(Ui.Text(service.WritesEnabled ? "此驱动只报告当前 DPI。" : "硬件写入已关闭，可在设置中开启。"));
                var stages = state.DpiStages;
                var presets = new WrapPanel();
                foreach (int stage in MouseControlService.QuickDpi(state))
                {
                    var button = Ui.Button($"{stage}", () => _ = ApplyAsync(provider => provider.SetDpiAsync(stage)));
                    button.IsEnabled = state.CanWriteDpi && stage != dpi;
                    presets.Children.Add(button);
                }
                content.Children.Add(presets);
                if (state.CanWriteDpi && stages.Count > 1)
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

        panel.Loaded += (_, _) => { service.Changed += Render; Render(); };
        panel.Unloaded += (_, _) => { service.Changed -= Render; speedDelay?.Stop(); };
        return panel;
    }
}
