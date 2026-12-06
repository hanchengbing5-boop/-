using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TrayLink.Core.Models;
using TrayLink.Services;
using TrayLink.Tray;

namespace TrayLink.UI.Flyouts;

internal static class DeviceFlyout
{
    public static StackPanel Create(Slot slot, TrayViewModel view, AudioJackService audio, UsbMonitorService usb,
        ThemeService theme, Action showPin, Action<Slot> open, Action<DeviceInfo>? edit = null,
        Action? settings = null, Func<DeviceInfo, FrameworkElement?>? mouseContent = null, Action<DeviceInfo>? rename = null)
    {
        var body = new StackPanel();
        var feedback = Ui.Feedback(new SolidColorBrush(theme.Secondary));
        if (slot == Slot.Hub)
        {
            body.Children.Add(Ui.Text(TraySlotManager.Names[slot], 21, true));
            if (view.Devices.Count == 0) body.Children.Add(Ui.Text("当前没有已连接的外设。"));
            foreach (var group in view.Devices.GroupBy(device => device.Slot))
            {
                body.Children.Add(Ui.Text(TraySlotManager.Names[group.Key], color: new SolidColorBrush(theme.Secondary)));
                foreach (var listed in group)
                {
                    var button = Ui.Button(listed.Name, () =>
                    {
                        var current = view.Devices.FirstOrDefault(device => device.Id == listed.Id);
                        if (current is null) return;
                        view.Select(current);
                        open(current.Slot);
                    });
                    button.Content = new TextBlock { Text = listed.Name, TextWrapping = TextWrapping.Wrap };
                    button.HorizontalAlignment = HorizontalAlignment.Stretch;
                    button.Margin = new Thickness(0, 0, 0, 7);
                    button.ToolTip = listed.Details;
                    AutomationPropertiesHelper(button, listed.Name);
                    body.Children.Add(button);
                }
            }
            var actions = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
            if (settings is not null) actions.Children.Add(Ui.Button("设置", settings));
            actions.Children.Add(Ui.Button("固定托盘图标", showPin));
            body.Children.Add(actions);
            return body;
        }

        if (!view.Selected.TryGetValue(slot, out var device))
        {
            body.Children.Add(Ui.Text(TraySlotManager.Names[slot], 21, true));
            body.Children.Add(Ui.Text("此槽位没有已连接的设备。"));
            if (settings is not null) body.Children.Add(Ui.Button("设置", settings));
            return body;
        }

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
        nameRow.Children.Add(new System.Windows.Shapes.Path
        {
            Data = DeviceIcon.Shape(device.Kind), Stroke = new SolidColorBrush(theme.Ink),
            StrokeThickness = 1.7, Width = 23, Height = 23, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 9, 0)
        });
        var identity = new StackPanel { MaxWidth = 255 };
        var heading = new DockPanel();
        if (rename is not null)
        {
            var renameButton = Ui.Button("重命名", () => rename(device));
            DockPanel.SetDock(renameButton, Dock.Right);
            heading.Children.Add(renameButton);
        }
        var titleBlock = Ui.Text(device.Name, 21, true);
        heading.Children.Add(titleBlock);
        identity.Children.Add(heading);
        var connection = new StackPanel { Orientation = Orientation.Horizontal };
        connection.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Fill = DeviceIcon.Badge(device.Connection), Width = 7, Height = 7,
            Margin = new Thickness(0, 4, 6, 0), VerticalAlignment = VerticalAlignment.Top
        });
        TextBlock details = Ui.Text("", color: new SolidColorBrush(theme.Secondary));
        connection.Children.Add(details);
        void SyncDetails()
        {
            var current = view.Devices.FirstOrDefault(item => item.Id == device.Id);
            if (current is not null) titleBlock.Text = current.Name;
            details.Text = current is null ? "已断开" : string.Join(" · ", new[] { TraySlotManager.Names[slot],
                current.ConnectionLabel, current.Offline ? "已休眠" : null, current.Jack?.Location,
                !current.Offline && current.Battery is int battery ? $"电量 {battery}%" : null
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
        }
        SyncDetails();
        System.ComponentModel.PropertyChangedEventHandler deviceChanged = (_, args) =>
        {
            if (args.PropertyName == nameof(TrayViewModel.Devices)) SyncDetails();
        };
        body.Loaded += (_, _) => view.PropertyChanged += deviceChanged;
        body.Unloaded += (_, _) => view.PropertyChanged -= deviceChanged;
        identity.Children.Add(connection);
        nameRow.Children.Add(identity);
        body.Children.Add(nameRow);

        if (device.Jack is { Color: not 0 } jack)
        {
            uint color = jack.Color;
            var swatch = new System.Windows.Shapes.Ellipse
            {
                Width = 10, Height = 10, Margin = new Thickness(0, 3, 6, 0), VerticalAlignment = VerticalAlignment.Top,
                Fill = new SolidColorBrush(Color.FromRgb((byte)color, (byte)(color >> 8), (byte)(color >> 16)))
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(swatch);
            row.Children.Add(Ui.Text("插孔颜色", color: new SolidColorBrush(theme.Secondary)));
            body.Children.Add(row);
        }

        if (device.Endpoint is string endpoint)
        {
            var title = Ui.Text(device.Muted ? "音量 · 已静音" : $"音量 {device.Volume ?? 0}%", 13, true);
            body.Children.Add(title);
            var slider = new Slider { Minimum = 0, Maximum = 100, Value = device.Volume ?? 0,
                IsEnabled = device.Volume.HasValue, TickFrequency = 1, IsSnapToTickEnabled = true,
                Margin = new Thickness(0, 0, 0, 8) };
            bool syncing = false;
            slider.ValueChanged += (_, args) =>
            {
                if (!syncing && !audio.SetVolume(endpoint, (int)args.NewValue)) feedback.Text = "无法调整此输出音量。";
            };
            body.Children.Add(slider);
            var commands = new WrapPanel();
            var mute = Ui.Button(device.Muted ? "取消静音" : "静音", () =>
            {
                if (!audio.ToggleMute(endpoint)) feedback.Text = "无法更改静音状态。";
            });
            var makeDefault = Ui.Button(device.DefaultOutput ? "当前默认输出" : "设为默认播放设备", () =>
            {
                if (!audio.SetDefault(endpoint)) feedback.Text = "无法切换默认输出，请在 Windows 声音设置中选择。";
            });
            makeDefault.IsEnabled = !device.DefaultOutput;
            commands.Children.Add(mute);
            commands.Children.Add(makeDefault);
            body.Children.Add(commands);
            void Sync()
            {
                var current = audio.Outputs.FirstOrDefault(output => output.Id == endpoint);
                if (current is null)
                {
                    slider.IsEnabled = mute.IsEnabled = makeDefault.IsEnabled = false;
                    feedback.Text = "此音频输出已断开。";
                    return;
                }
                syncing = true;
                if (!slider.IsMouseCaptureWithin && current.Volume is int level) slider.Value = level;
                syncing = false;
                title.Text = current.Muted ? "音量 · 已静音" : current.Volume is int amount ? $"音量 {amount}%" : "音量";
                mute.Content = current.Muted ? "取消静音" : "静音";
                makeDefault.Content = current.Default ? "当前默认输出" : "设为默认播放设备";
                makeDefault.IsEnabled = !current.Default;
            }
            body.Loaded += (_, _) => audio.Changed += Sync;
            body.Unloaded += (_, _) => audio.Changed -= Sync;
        }

        if (device.Kind == DeviceKind.Mouse && mouseContent?.Invoke(device) is { } mouse) body.Children.Add(mouse);

        if (device.CanEject)
        {
            Button? eject = null;
            eject = Ui.Button("安全弹出", async () =>
            {
                eject!.IsEnabled = false;
                string? error = await usb.EjectAsync(device);
                feedback.Text = error ?? "设备已安全弹出。";
                if (error is not null) eject.IsEnabled = true;
            });
            body.Children.Add(eject);
        }

        var choices = view.Devices.Where(item => item.Slot == slot).ToArray();
        if (choices.Length > 1)
        {
            var options = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(DeviceInfo.Details),
                SelectedItem = device, Margin = new Thickness(0, 9, 0, 6), MinHeight = 29 };
            AutomationPropertiesHelper(options, "切换设备");
            options.SelectionChanged += (_, _) =>
            {
                if (options.SelectedItem is not DeviceInfo next || next.Id == device.Id) return;
                view.Select(next);
                options.Dispatcher.BeginInvoke(() => open(slot));
            };
            body.Children.Add(options);
        }

        var footer = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        if (edit is not null && device.UsbInstance is not null) footer.Children.Add(Ui.Button("标记 / 编辑设备", () => edit(device)));
        if (settings is not null) footer.Children.Add(Ui.Button("设置", settings));
        if (footer.Children.Count > 0) body.Children.Add(footer);
        body.Children.Add(feedback);
        return body;
    }

    private static void AutomationPropertiesHelper(DependencyObject item, string text) =>
        System.Windows.Automation.AutomationProperties.SetName(item, text);
}
