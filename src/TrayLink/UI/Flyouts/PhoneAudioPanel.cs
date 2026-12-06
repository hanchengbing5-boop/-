using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TrayLink.Core.Config;
using TrayLink.Core.Models;
using TrayLink.Services;

namespace TrayLink.UI.Flyouts;

internal static class PhoneAudioPanel
{
    private static readonly Geometry RepairGlyph = Geometry.Parse("M13,4 L13,1 M13,4 L10,4 M13,4 A6,6 0 1 0 14,10");

    public static FrameworkElement Create(PhoneAudioReceiverService phone, AudioJackService audio,
        AppConfigService config, ThemeService theme, TrayViewModel view)
    {
        var panel = new StackPanel();
        var card = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(11),
            Margin = new Thickness(0, 5, 0, 1), Background = new SolidColorBrush(theme.Card), Child = panel };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var stateText = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(theme.Secondary), VerticalAlignment = VerticalAlignment.Center };
        var stateDot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 5, 0) };
        var stateRow = new StackPanel { Orientation = Orientation.Horizontal };
        stateRow.Children.Add(stateDot);
        stateRow.Children.Add(stateText);
        var status = new Border { CornerRadius = new CornerRadius(11), Padding = new Thickness(7, 3, 7, 3),
            VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(theme.CardHover), Child = stateRow };
        DockPanel.SetDock(status, Dock.Right);
        header.Children.Add(status);
        header.Children.Add(new TextBlock { Text = "手机音频接收", FontSize = 16, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(header);

        var picker = Ui.ComboBox();
        picker.DisplayMemberPath = nameof(PhoneAudioDevice.Name);
        AutomationProperties.SetName(picker, "已配对手机");
        var controls = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(buttons, Dock.Right);
        controls.Children.Add(buttons);
        controls.Children.Add(picker);
        panel.Children.Add(controls);
        var connect = Ui.PrimaryButton("连接", () =>
        {
            if (picker.SelectedItem is PhoneAudioDevice selected) _ = phone.OpenConnectionAsync(selected.Id);
        });
        var disconnect = Ui.SecondaryButton("断开", () => _ = phone.CloseConnectionAsync());
        var repair = Ui.IconButton(RepairGlyph, "重建音频通道", () =>
        {
            if (phone.Active is { } active) _ = phone.OpenConnectionAsync(active.Id, forceRestart: true);
        });
        buttons.Children.Add(connect);
        buttons.Children.Add(disconnect);
        buttons.Children.Add(repair);
        var information = Ui.Feedback(new SolidColorBrush(theme.Secondary));
        information.Margin = new Thickness(0, 3, 0, 0);
        panel.Children.Add(information);

        var output = new StackPanel { Margin = new Thickness(0, 7, 0, 0) };
        var volumeLabel = Ui.Text("电脑输出音量", 12, true);
        volumeLabel.Margin = new Thickness(0);
        var volume = Ui.Slider(0, 100, 0);
        AutomationProperties.SetName(volume, "电脑输出音量");
        output.Children.Add(volumeLabel);
        output.Children.Add(volume);
        panel.Children.Add(output);

        IReadOnlyList<PhoneAudioDevice>? menuItems = null;
        bool updatingVolume = false;

        void SyncVolume()
        {
            var current = audio.Outputs.FirstOrDefault(endpoint => endpoint.Default);
            bool hasOtherAudio = view.Devices.Any(device => device.Slot == Slot.Audio35mm && device.Kind != DeviceKind.PhoneAudio);
            bool visible = !hasOtherAudio && phone.Active is not null && current?.Volume is not null;
            output.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible || current?.Volume is not int level) return;
            volumeLabel.Text = current.Muted ? "电脑输出音量 · 已静音" : $"电脑输出音量 · {level}%";
            updatingVolume = true;
            if (!volume.IsMouseCaptureWithin) volume.Value = level;
            updatingVolume = false;
        }

        void SyncButtons()
        {
            bool connecting = phone.IsConnecting;
            bool active = phone.Active is not null;
            connect.Visibility = !connecting && !active ? Visibility.Visible : Visibility.Collapsed;
            connect.IsEnabled = picker.SelectedItem is PhoneAudioDevice;
            disconnect.Visibility = connecting || active ? Visibility.Visible : Visibility.Collapsed;
            disconnect.Content = connecting ? "取消" : "断开";
            repair.Visibility = active && !connecting ? Visibility.Visible : Visibility.Collapsed;
            picker.IsEnabled = !active && !connecting;
        }

        void Sync()
        {
            if (!ReferenceEquals(menuItems, phone.Devices))
            {
                string? previous = (picker.SelectedItem as PhoneAudioDevice)?.Id;
                menuItems = phone.Devices;
                picker.ItemsSource = menuItems;
                picker.SelectedItem = menuItems.FirstOrDefault(item => item.Id == (phone.Active?.Id ?? previous))
                    ?? menuItems.FirstOrDefault(item => item.Id == config.Current.LastPhoneAudioDeviceId)
                    ?? menuItems.FirstOrDefault();
            }
            if (phone.Active is { } receiving && (picker.SelectedItem as PhoneAudioDevice)?.Id != receiving.Id)
                picker.SelectedItem = phone.Devices.FirstOrDefault(item => item.Id == receiving.Id);

            bool connected = phone.Active is not null;
            bool connecting = phone.IsConnecting;
            var green = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            stateDot.Fill = connected ? green : new SolidColorBrush(connecting ? theme.Accent : theme.Secondary);
            stateText.Text = connected ? "接收中" : connecting ? "连接中" : "未连接";
            status.ToolTip = phone.Active?.Name;
            string? noSoundHint = null;
            if (connected && phone.Error is null)
            {
                var def = audio.Outputs.FirstOrDefault(endpoint => endpoint.Default);
                if (def is null) noSoundHint = "提示：未检测到电脑默认播放设备，请在声音设置中启用扬声器或耳机。";
                else if (def.Muted) noSoundHint = $"提示：电脑默认输出（{def.Name}）已静音，请取消静音。";
                else if (def.Volume is 0) noSoundHint = $"提示：电脑默认输出（{def.Name}）音量为 0%，请调高音量。";
            }
            information.Text = phone.Error ?? noSoundHint ?? (connected && picker.SelectedItem is null ? phone.Active!.Name
                : phone.IsEnumerating && phone.Devices.Count == 0 ? "正在查找已配对手机…"
                : phone.Devices.Count == 0 ? "未找到支持音频接收的已配对手机。" : "");
            controls.Visibility = phone.Devices.Count > 0 || connected || connecting ? Visibility.Visible : Visibility.Collapsed;
            picker.Visibility = phone.Devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            SyncButtons();
            SyncVolume();
        }

        PropertyChangedEventHandler devicesChanged = (_, args) =>
        {
            if (args.PropertyName == nameof(TrayViewModel.Devices)) SyncVolume();
        };
        picker.SelectionChanged += (_, _) => SyncButtons();
        volume.ValueChanged += (_, args) =>
        {
            if (updatingVolume || output.Visibility != Visibility.Visible || phone.Active is null) return;
            if (audio.Outputs.FirstOrDefault(endpoint => endpoint.Default) is { } current)
                audio.SetVolume(current.Id, (int)args.NewValue);
        };
        card.Loaded += (_, _) =>
        {
            phone.Changed += Sync;
            audio.Changed += SyncVolume;
            view.PropertyChanged += devicesChanged;
            phone.Start();
            Sync();
        };
        card.Unloaded += (_, _) =>
        {
            phone.Changed -= Sync;
            audio.Changed -= SyncVolume;
            view.PropertyChanged -= devicesChanged;
        };
        return card;
    }
}
