using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using TrayLink.Core.Models;
using TrayLink.Services;
using TrayLink.Tray;
using Path = System.Windows.Shapes.Path;

namespace TrayLink.UI.Flyouts;

internal static class DeviceFlyout
{
    public static StackPanel Create(Slot slot, TrayViewModel view, AudioJackService audio, UsbMonitorService usb,
        ThemeService theme, Action showPin, Action<Slot> open, Action<DeviceInfo> edit, Action settings,
        Func<DeviceInfo, FrameworkElement?> mouseContent, Action<DeviceInfo, string> saveAlias, bool editTitleOnLoad = false)
    {
        if (slot == Slot.Hub) return BuildHub(view, theme, open, settings, showPin);

        var body = new StackPanel();
        var segments = new WrapPanel { Margin = new Thickness(0, 0, 0, 9) };
        body.Children.Add(segments);
        var detail = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(detail);
        (string Id, string Name)[] segmentLabels = [];
        bool rendered = false;
        bool showPhoneOutputAboveControls = false;
        DeviceInfo? displayed = null;

        void Refresh()
        {
            var choices = view.Devices.Where(device => device.Slot == slot).ToArray();
            view.Selected.TryGetValue(slot, out var selected);
            var labels = choices.Select(device => (device.Id, device.Name)).ToArray();
            if (!segmentLabels.SequenceEqual(labels))
            {
                segmentLabels = labels;
                segments.Children.Clear();
                foreach (var item in choices)
                {
                    var label = new TextBlock { Text = item.Name, MaxWidth = 136, TextTrimming = TextTrimming.CharacterEllipsis };
                    var segment = Ui.PillButton(item.Name, false, () =>
                    {
                        var current = view.Devices.FirstOrDefault(device => device.Id == item.Id);
                        if (current is not null && current.Id != view.Selected.GetValueOrDefault(slot)?.Id) view.Select(current);
                    });
                    segment.Content = label;
                    segment.ToolTip = item.Name;
                    segment.Tag = item.Id;
                    AutomationProperties.SetName(segment, item.Name);
                    segments.Children.Add(segment);
                }
            }
            segments.Visibility = choices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            foreach (Button segment in segments.Children)
                Ui.SetPillSelected(segment, Equals(segment.Tag, selected?.Id));

            bool phoneAlongsideOtherAudio = selected?.Kind == DeviceKind.PhoneAudio
                && choices.Any(device => device.Kind != DeviceKind.PhoneAudio);
            if (rendered && displayed?.Id == selected?.Id && displayed?.Endpoint == selected?.Endpoint
                && showPhoneOutputAboveControls == phoneAlongsideOtherAudio) return;
            rendered = true;
            displayed = selected;
            showPhoneOutputAboveControls = phoneAlongsideOtherAudio;
            if (selected is not null)
            {
                detail.Content = BuildDevice(selected, view, audio, usb, theme, edit, settings, mouseContent, saveAlias,
                    editTitleOnLoad, showPhoneOutputAboveControls);
                editTitleOnLoad = false;
            }
            else if (slot == Slot.Audio35mm)
            {
                detail.Content = null;
            }
            else
            {
                var empty = new StackPanel();
                empty.Children.Add(Ui.Text(TraySlotManager.Names[slot], 19, true));
                empty.Children.Add(Ui.Text("此槽位没有已连接的设备。", 12, color: new SolidColorBrush(theme.Secondary)));
                detail.Content = empty;
            }
        }

        System.ComponentModel.PropertyChangedEventHandler changed = (_, args) =>
        {
            if (args.PropertyName == nameof(TrayViewModel.Selected)) Refresh();
        };
        body.Loaded += (_, _) => { view.PropertyChanged += changed; Refresh(); };
        body.Unloaded += (_, _) => view.PropertyChanged -= changed;
        Refresh();
        return body;
    }

    private static StackPanel BuildHub(TrayViewModel view, ThemeService theme, Action<Slot> open, Action settings, Action showPin)
    {
        var body = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var gear = Ui.IconButton(Ui.Gear, "设置", settings);
        DockPanel.SetDock(gear, Dock.Right);
        header.Children.Add(gear);
        var title = Ui.Text("TrayLink 总控", 20, true);
        title.Margin = new Thickness(0);
        header.Children.Add(title);
        body.Children.Add(header);

        if (view.Devices.Count == 0)
        {
            body.Children.Add(Ui.Text("当前没有其他已连接的外设。", 12, color: new SolidColorBrush(theme.Secondary)));
        }
        else
        {
            body.Children.Add(Ui.Text("已连接设备（点击查看或调节）", 12, color: new SolidColorBrush(theme.Secondary)));
            foreach (var listed in view.Devices)
            {
                var cardStack = new StackPanel();
                var nameText = Ui.Text(listed.Name, 13.5, true);
                nameText.Margin = new Thickness(0, 0, 0, 2);
                var subText = Ui.Text(listed.Details.StartsWith(listed.Name, StringComparison.Ordinal) && listed.Details.Length > listed.Name.Length + 3
                    ? listed.Details[(listed.Name.Length + 3)..] : listed.ConnectionLabel, 11.5, color: new SolidColorBrush(theme.Secondary));
                subText.Margin = new Thickness(0);
                cardStack.Children.Add(nameText);
                cardStack.Children.Add(subText);

                var dev = listed;
                var button = Ui.SecondaryButton(dev.Name, () =>
                {
                    var current = view.Devices.FirstOrDefault(device => device.Id == dev.Id);
                    if (current is null) return;
                    view.Select(current);
                    open(current.Slot);
                });
                button.Content = cardStack;
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.HorizontalContentAlignment = HorizontalAlignment.Left;
                button.Padding = new Thickness(11, 7, 11, 7);
                button.Margin = new Thickness(0, 0, 0, 6);
                button.ToolTip = dev.Details;
                AutomationProperties.SetName(button, dev.Name);
                body.Children.Add(button);
            }
        }

        var footer = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        footer.Children.Add(Ui.SecondaryButton("固定托盘图标", showPin));
        footer.Children.Add(Ui.SecondaryButton("应用设置", settings));
        body.Children.Add(footer);
        return body;
    }

    private static StackPanel BuildDevice(DeviceInfo device, TrayViewModel view, AudioJackService audio, UsbMonitorService usb,
        ThemeService theme, Action<DeviceInfo> edit, Action settings, Func<DeviceInfo, FrameworkElement?> mouseContent,
        Action<DeviceInfo, string> saveAlias, bool editTitleOnLoad, bool showPhoneOutputAboveControls)
    {
        var panel = new StackPanel();
        var feedback = Ui.Feedback(new SolidColorBrush(theme.Danger));
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var icon = new Path { Data = DeviceIcon.Shape(device.Kind), Stroke = new SolidColorBrush(theme.Ink),
            StrokeThickness = 1.7, Width = 23, Height = 23, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 10, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);
        var gear = Ui.IconButton(Ui.Gear, "设置", settings);
        gear.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(gear, Dock.Right);
        header.Children.Add(gear);

        var identity = new StackPanel();
        var titleRow = new DockPanel();
        var title = Ui.Text(device.Name, 19, true);
        title.Margin = new Thickness(0, 1, 0, 2);
        title.Cursor = Cursors.IBeam;
        var titleHost = new ContentControl { Content = title, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var editor = Ui.Input(device.Name);
        editor.MaxLength = 70;
        AutomationProperties.SetName(editor, "设备显示名称");
        bool editing = false;
        string currentName = device.Name;
        Button? rename = null;
        rename = Ui.IconButton(Ui.Pencil, "重命名设备", BeginEdit);
        rename.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(rename, Dock.Right);
        titleRow.Children.Add(rename);
        titleRow.Children.Add(titleHost);
        title.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount != 2) return;
            args.Handled = true;
            BeginEdit();
        };

        void BeginEdit()
        {
            if (editing) return;
            feedback.Text = "";
            editing = true;
            rename!.Visibility = Visibility.Collapsed;
            editor.Text = currentName;
            titleHost.Content = editor;
            editor.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (!editing || !editor.IsLoaded) return;
                editor.Focus();
                editor.SelectAll();
            }));
        }

        void EndEdit(bool save, bool focusButton = false)
        {
            if (!editing) return;
            editing = false;
            string name = editor.Text.Trim();
            titleHost.Content = title;
            rename!.Visibility = Visibility.Visible;
            if (focusButton) rename!.Focus();
            if (!save || name.Length == 0 || name == currentName) return;
            try
            {
                saveAlias(device, name);
                currentName = name;
                title.Text = name;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                feedback.Text = "无法保存名称。";
            }
        }

        editor.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (Key.Enter or Key.Escape)) return;
            args.Handled = true;
            EndEdit(args.Key == Key.Enter, focusButton: true);
        };
        editor.LostKeyboardFocus += (_, _) => EndEdit(save: true);
        identity.Children.Add(titleRow);

        var connection = new DockPanel { Margin = new Thickness(0, 1, 0, 0) };
        connection.Children.Add(new Ellipse
        {
            Fill = DeviceIcon.Badge(device.Connection), Width = 7, Height = 7,
            Margin = new Thickness(0, 5, 6, 0), VerticalAlignment = VerticalAlignment.Top
        });
        var details = Ui.Text("", 12, color: new SolidColorBrush(theme.Secondary));
        details.Margin = new Thickness(0);
        connection.Children.Add(details);
        identity.Children.Add(connection);
        header.Children.Add(identity);
        panel.Children.Add(header);

        void SyncDetails()
        {
            var current = view.Devices.FirstOrDefault(item => item.Id == device.Id);
            if (current is not null)
            {
                currentName = current.Name;
                title.Text = current.Name;
            }
            details.Text = current is null ? "已断开" : string.Join(" · ", new[]
            {
                current.ConnectionLabel, current.Offline ? "已休眠" : null, current.Jack?.Location,
                !current.Offline && current.Battery is int battery ? (current.Charging ? $"电量 {battery}% ⚡充电中" : $"电量 {battery}%") : null
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
        }

        SyncDetails();
        System.ComponentModel.PropertyChangedEventHandler changed = (_, args) =>
        {
            if (args.PropertyName == nameof(TrayViewModel.Devices)) SyncDetails();
        };
        panel.Loaded += (_, _) => { view.PropertyChanged += changed; if (editTitleOnLoad) BeginEdit(); };
        panel.Unloaded += (_, _) => view.PropertyChanged -= changed;

        if (device.Endpoint is not null || showPhoneOutputAboveControls)
            panel.Children.Add(BuildAudio(device, audio, theme, feedback));
        if (device.Kind == DeviceKind.Mouse && mouseContent(device) is { } mouse) panel.Children.Add(mouse);

        if (device.CanEject)
        {
            Button? eject = null;
            eject = Ui.PrimaryButton("安全弹出", async () =>
            {
                eject!.IsEnabled = false;
                string? error = await usb.EjectAsync(device);
                feedback.Text = error ?? "设备已安全弹出。";
                if (error is not null) eject.IsEnabled = true;
            });
            panel.Children.Add(eject);
        }
        if (device.UsbInstance is not null)
            panel.Children.Add(Ui.SecondaryButton("标记 / 编辑 2.4G 设备", () => edit(device)));
        panel.Children.Add(feedback);
        return panel;
    }

    private static FrameworkElement BuildAudio(DeviceInfo device, AudioJackService audio, ThemeService theme, TextBlock feedback)
    {
        AudioOutput? CurrentOutput() => device.Endpoint is string endpoint
            ? audio.Outputs.FirstOrDefault(output => output.Id == endpoint)
            : audio.Outputs.FirstOrDefault(output => output.Default);

        var panel = new StackPanel();
        var card = new Border { Child = panel, Background = new SolidColorBrush(theme.Card),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(11), Margin = new Thickness(0, 4, 0, 5) };
        var title = Ui.Text("", 16, true);
        title.Margin = new Thickness(0);
        panel.Children.Add(title);
        if (device.Jack is { Color: not 0 } jack)
        {
            uint color = jack.Color;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            row.Children.Add(new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 1, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush(Color.FromRgb((byte)color, (byte)(color >> 8), (byte)(color >> 16))) });
            row.Children.Add(new TextBlock { Text = "插孔颜色", FontSize = 12, Foreground = new SolidColorBrush(theme.Secondary) });
            panel.Children.Add(row);
        }

        var slider = Ui.Slider(0, 100, device.Volume ?? 0);
        slider.Margin = new Thickness(0, 2, 0, 4);
        string volumeName = device.Kind == DeviceKind.PhoneAudio ? "电脑输出音量" : "设备音量";
        AutomationProperties.SetName(slider, volumeName);
        bool syncing = false;
        slider.ValueChanged += (_, args) =>
        {
            if (!syncing && CurrentOutput() is { } output && !audio.SetVolume(output.Id, (int)args.NewValue))
                feedback.Text = "无法调整此输出音量。";
        };
        panel.Children.Add(slider);
        var commands = new WrapPanel();
        var mute = Ui.SecondaryButton("静音", () =>
        {
            if (CurrentOutput() is { } output && !audio.ToggleMute(output.Id)) feedback.Text = "无法更改静音状态。";
        });
        var makeDefault = Ui.SecondaryButton("设为默认播放设备", () =>
        {
            if (CurrentOutput() is { } output && !audio.SetDefault(output.Id))
                feedback.Text = "无法切换默认输出，请在 Windows 声音设置中选择。";
        });
        commands.Children.Add(mute);
        if (device.Kind != DeviceKind.PhoneAudio) commands.Children.Add(makeDefault);
        panel.Children.Add(commands);

        void Sync()
        {
            var current = CurrentOutput();
            if (current is null)
            {
                slider.IsEnabled = mute.IsEnabled = makeDefault.IsEnabled = false;
                title.Text = "音频输出已断开";
                return;
            }
            syncing = true;
            slider.IsEnabled = current.Volume.HasValue;
            if (!slider.IsMouseCaptureWithin && current.Volume is int level) slider.Value = level;
            syncing = false;
            string label = device.Kind == DeviceKind.PhoneAudio ? volumeName : "音量";
            title.Text = current.Muted ? $"{label} · 已静音" : current.Volume is int amount ? $"{label} {amount}%" : label;
            mute.IsEnabled = true;
            mute.Content = current.Muted ? "取消静音" : "静音";
            makeDefault.Content = current.Default ? "当前默认输出" : "设为默认播放设备";
            makeDefault.IsEnabled = !current.Default;
        }
        panel.Loaded += (_, _) => { audio.Changed += Sync; Sync(); };
        panel.Unloaded += (_, _) => audio.Changed -= Sync;
        Sync();
        return card;
    }
}
