using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TrayLink.Services;

namespace TrayLink.UI.Flyouts;

internal static class BluetoothAudioPanel
{
    private static readonly (byte Code, string Label)[] AncModes =
    [
        (0, "关闭"),
        (1, "降噪"),
        (2, "通透"),
    ];

    private static readonly (byte Code, string Label)[] EqPresets =
    [
        (21, "原声均衡"),
        (1, "人声增强"),
        (5, "低音增强"),
        (6, "高音增强"),
        (7, "音量增强"),
    ];

    private static readonly (byte Code, string Label)[] GestureActions =
    [
        (0xFF, "未设置"),
        (8, "无操作"),
        (1, "播放 / 暂停"),
        (2, "上一曲"),
        (3, "下一曲"),
        (4, "音量 +"),
        (5, "音量 -"),
        (6, "切换降噪"),
        (0, "语音助手"),
    ];

    private static readonly (byte Interaction, int SlotIndex, string Label)[] GestureRows =
    [
        (0x04, 0, "单击"),
        (0x01, 2, "双击"),
        (0x02, 4, "三击"),
        (0x03, 6, "长按"),
    ];

    public static FrameworkElement Create(
        BlueCasterService blueCaster,
        XiaomiBudsService xiaomi,
        BluetoothMonitorService bluetooth,
        ThemeService theme)
    {
        var root = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        root.Children.Add(BuildBlueCasterCard(blueCaster, theme));
        root.Children.Add(BuildXiaomiCard(blueCaster, xiaomi, bluetooth, theme));
        return root;
    }

    private static Border BuildBlueCasterCard(BlueCasterService blueCaster, ThemeService theme)
    {
        var panel = new StackPanel();
        var card = new Border
        {
            Child = panel,
            Background = new SolidColorBrush(theme.Card),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11),
            Margin = new Thickness(0, 4, 0, 5)
        };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var openUi = Ui.SecondaryButton("主界面", () => BlueCasterService.OpenBlueCasterUi());
        openUi.MinHeight = 24;
        openUi.Padding = new Thickness(8, 1, 8, 1);
        openUi.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(openUi, Dock.Right);
        header.Children.Add(openUi);
        var title = Ui.Text("BlueCaster Hi-Fi", 14, true);
        title.Margin = new Thickness(0, 2, 0, 0);
        header.Children.Add(title);
        panel.Children.Add(header);

        var status = Ui.Text("", 12, color: new SolidColorBrush(theme.Secondary));
        status.Margin = new Thickness(0, 0, 0, 6);
        panel.Children.Add(status);

        var profileRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var toggleStream = Ui.PrimaryButton("连接", () => { });
        toggleStream.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(toggleStream, Dock.Right);
        var profileBox = Ui.ComboBox();
        profileRow.Children.Add(toggleStream);
        profileRow.Children.Add(profileBox);
        panel.Children.Add(profileRow);

        var launchCore = Ui.PrimaryButton("静默启动 BlueCaster 核心", () =>
        {
            if (BlueCasterService.LaunchCoreSilently()) status.Text = "正在启动 BlueCaster 核心…";
            else status.Text = "未找到 bluecaster-core.exe，请先安装或解压 BlueCaster。";
        });
        panel.Children.Add(launchCore);

        var volPanel = new StackPanel { Margin = new Thickness(0, 2, 0, 0) };
        var volLabel = Ui.Text("耳机硬件音量", 12, color: new SolidColorBrush(theme.Secondary));
        volLabel.Margin = new Thickness(0, 0, 0, 2);
        var volSlider = Ui.Slider(0, 127, 64);
        bool syncingVol = false;
        volSlider.ValueChanged += (_, args) =>
        {
            if (syncingVol) return;
            int val = (int)Math.Round(args.NewValue);
            volLabel.Text = $"耳机硬件音量 {Math.Round(val * 100.0 / 127.0)}%";
            _ = blueCaster.SetVolumeAsync(val);
        };
        volPanel.Children.Add(volLabel);
        volPanel.Children.Add(volSlider);
        panel.Children.Add(volPanel);

        string[] lastProfiles = [];
        void Sync()
        {
            var s = blueCaster.State;
            openUi.Visibility = BlueCasterService.FindExecutable("bluecaster.exe") is not null
                ? Visibility.Visible : Visibility.Collapsed;

            if (!s.Running)
            {
                status.Text = "核心未运行 · 启动后可开启 LHDC V5 / LDAC / aptX Adaptive";
                profileRow.Visibility = Visibility.Collapsed;
                volPanel.Visibility = Visibility.Collapsed;
                launchCore.Visibility = Visibility.Visible;
                return;
            }

            launchCore.Visibility = Visibility.Collapsed;
            profileRow.Visibility = s.Profiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            string[] names = s.Profiles.Select(p => p.Name).ToArray();
            if (!lastProfiles.SequenceEqual(names))
            {
                lastProfiles = names;
                profileBox.ItemsSource = names;
            }
            if (s.ActiveProfile is string active && names.Contains(active))
                profileBox.SelectedItem = active;
            else if (profileBox.SelectedIndex < 0 && names.Length > 0)
                profileBox.SelectedIndex = 0;

            if (s.IsStreaming)
            {
                status.Text = string.IsNullOrWhiteSpace(s.CodecSummary)
                    ? $"已串流 · {s.ActiveDeviceName}"
                    : $"{s.ActiveDeviceName} · {s.CodecSummary}";
                toggleStream.Content = "断开";
                toggleStream.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => _ = blueCaster.StopStreamAsync());
            }
            else
            {
                status.Text = s.StreamState == "connecting" ? "正在连接耳机…"
                    : s.StreamState == "reconnecting" ? "正在重连…"
                    : $"核心就绪 ({s.ServerVersion ?? "v3"}) · 未串流";
                toggleStream.Content = "连接";
                toggleStream.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() =>
                {
                    if (profileBox.SelectedItem is string chosen) _ = blueCaster.StartStreamAsync(chosen);
                });
            }

            volPanel.Visibility = s.IsStreaming && s.Volume.HasValue ? Visibility.Visible : Visibility.Collapsed;
            if (s.Volume is int v)
            {
                syncingVol = true;
                if (!volSlider.IsMouseCaptureWithin) volSlider.Value = v;
                volLabel.Text = $"耳机硬件音量 {Math.Round(v * 100.0 / 127.0)}%";
                syncingVol = false;
            }
        }

        panel.Loaded += (_, _) => { blueCaster.Changed += Sync; Sync(); };
        panel.Unloaded += (_, _) => blueCaster.Changed -= Sync;
        Sync();
        return card;
    }

    private static Border BuildXiaomiCard(
        BlueCasterService blueCaster,
        XiaomiBudsService xiaomi,
        BluetoothMonitorService bluetooth,
        ThemeService theme)
    {
        var panel = new StackPanel();
        var card = new Border
        {
            Child = panel,
            Background = new SolidColorBrush(theme.Card),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11),
            Margin = new Thickness(0, 4, 0, 5)
        };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var actionBtn = Ui.SecondaryButton("重连", () => { });
        actionBtn.MinHeight = 24;
        actionBtn.Padding = new Thickness(8, 1, 8, 1);
        actionBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(actionBtn, Dock.Right);
        header.Children.Add(actionBtn);
        var title = Ui.Text("小米 / Redmi 耳机控制", 14, true);
        title.Margin = new Thickness(0, 2, 0, 0);
        header.Children.Add(title);
        panel.Children.Add(header);

        var sub = Ui.Text("", 12, color: new SolidColorBrush(theme.Secondary));
        sub.Margin = new Thickness(0, 0, 0, 6);
        panel.Children.Add(sub);

        var batteryText = Ui.Text("", 13, true);
        batteryText.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(batteryText);

        var controls = new StackPanel();

        // ANC Mode
        controls.Children.Add(Ui.Text("噪声控制", 12, color: new SolidColorBrush(theme.Secondary)));
        var ancWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var ancButtons = new Dictionary<byte, Button>();
        foreach (var (code, label) in AncModes)
        {
            byte c = code;
            var btn = Ui.PillButton(label, false, () => _ = xiaomi.SetAncAsync(c));
            ancButtons[c] = btn;
            ancWrap.Children.Add(btn);
        }
        controls.Children.Add(ancWrap);

        // EQ Presets
        controls.Children.Add(Ui.Text("均衡器 (EQ)", 12, color: new SolidColorBrush(theme.Secondary)));
        var eqWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var eqButtons = new Dictionary<byte, Button>();
        foreach (var (code, label) in EqPresets)
        {
            byte c = code;
            var btn = Ui.PillButton(label, false, () => _ = xiaomi.SetEqPresetAsync(c));
            eqButtons[c] = btn;
            eqWrap.Children.Add(btn);
        }
        controls.Children.Add(eqWrap);

        // Feature toggles
        controls.Children.Add(Ui.Text("耳机功能", 12, color: new SolidColorBrush(theme.Secondary)));
        bool syncingToggles = false;
        CheckBox MakeToggle(string label, byte configId)
        {
            var cb = Ui.ToggleSwitch(label, false);
            cb.Margin = new Thickness(0, 1, 0, 2);
            cb.Click += (_, _) =>
            {
                if (!syncingToggles) _ = xiaomi.SetBoolConfigAsync(configId, cb.IsChecked == true);
            };
            return cb;
        }
        var tDual = MakeToggle("双设备连接", 0x04);
        var tAdaptiveAnc = MakeToggle("自适应降噪", 0x25);
        var tCustomAnc = MakeToggle("个性化降噪", 0x3B);
        var tAdaptiveSound = MakeToggle("自适应音量", 0x29);
        var tAutoAnswer = MakeToggle("自动接听来电", 0x03);
        controls.Children.Add(tDual);
        controls.Children.Add(tAdaptiveAnc);
        controls.Children.Add(tCustomAnc);
        controls.Children.Add(tAdaptiveSound);
        controls.Children.Add(tAutoAnswer);

        // Collapsible gestures editor
        var gesturePanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
        var gestureToggle = Ui.SecondaryButton("展开触控手势自定义", () =>
        {
            bool show = gesturePanel.Visibility != Visibility.Visible;
            gesturePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        });
        gestureToggle.Margin = new Thickness(0, 6, 0, 0);
        controls.Children.Add(gestureToggle);

        var gestureCombos = new ComboBox[8];
        bool syncingGestures = false;
        foreach (var (interaction, slotIdx, rowLabel) in GestureRows)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var lbl = Ui.Text(rowLabel, 12, color: new SolidColorBrush(theme.Secondary));
            lbl.VerticalAlignment = VerticalAlignment.Center;
            lbl.Margin = new Thickness(0);
            Grid.SetColumn(lbl, 0);
            row.Children.Add(lbl);

            for (int side = 0; side < 2; side++)
            {
                bool isLeft = side == 0;
                byte inter = interaction;
                var combo = Ui.ComboBox();
                combo.MinHeight = 28;
                combo.FontSize = 11.5;
                combo.ToolTip = isLeft ? $"左耳{rowLabel}" : $"右耳{rowLabel}";
                combo.ItemsSource = GestureActions.Select(a => (isLeft ? "左:" : "右:") + a.Label).ToArray();
                combo.SelectionChanged += (_, _) =>
                {
                    if (syncingGestures || combo.SelectedIndex < 0) return;
                    byte code = GestureActions[combo.SelectedIndex].Code;
                    if (code != 0xFF) _ = xiaomi.SetGestureAsync(inter, isLeft, code);
                };
                Grid.SetColumn(combo, side == 0 ? 1 : 3);
                row.Children.Add(combo);
                gestureCombos[slotIdx + side] = combo;
            }
            gesturePanel.Children.Add(row);
        }
        controls.Children.Add(gesturePanel);
        panel.Children.Add(controls);

        void Sync()
        {
            var s = xiaomi.State;
            var bc = blueCaster.State;

            // Find candidate Xiaomi device (either BlueCaster or Windows native BT)
            bool hasBcXiaomi = bc.Running && bc.IsStreaming && bc.ActiveAddress is not null && XiaomiBudsService.IsXiaomiBudsName(bc.ActiveDeviceName);
            var winXiaomi = bluetooth.Devices.FirstOrDefault(d => XiaomiBudsService.IsXiaomiBudsName(d.Name));

            bool visible = s.Connected || s.Connecting || hasBcXiaomi || winXiaomi is not null || !string.IsNullOrWhiteSpace(s.Error);
            card.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible) return;

            title.Text = s.DeviceName ?? (hasBcXiaomi ? bc.ActiveDeviceName! : winXiaomi?.Name ?? "小米耳机");

            if (s.Authenticated)
            {
                string fw = string.IsNullOrWhiteSpace(s.Firmware) ? "" : $" · 固件 {s.Firmware}";
                sub.Text = $"已连接 ({s.Transport}){fw}";
                actionBtn.Content = "断开";
                actionBtn.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => _ = xiaomi.DisconnectAsync());
                batteryText.Text = string.IsNullOrWhiteSpace(s.BatterySummary) ? "正在读取分体电量…" : s.BatterySummary;
                batteryText.Visibility = Visibility.Visible;
                controls.Visibility = Visibility.Visible;

                foreach (var (code, btn) in ancButtons)
                    Ui.SetPillSelected(btn, s.AncMode == code);
                foreach (var (code, btn) in eqButtons)
                    Ui.SetPillSelected(btn, s.EqPreset == code);

                syncingToggles = true;
                tDual.IsChecked = s.DoubleConnection == true;
                tAdaptiveAnc.IsChecked = s.AdaptiveAnc == true;
                tCustomAnc.IsChecked = s.CustomizedAnc == true;
                tAdaptiveSound.IsChecked = s.AdaptiveSound == true;
                tAutoAnswer.IsChecked = s.AutoAnswer == true;
                syncingToggles = false;

                if (s.Gestures is { Length: 8 } g)
                {
                    syncingGestures = true;
                    for (int i = 0; i < 8; i++)
                    {
                        int idx = Array.FindIndex(GestureActions, a => a.Code == g[i]);
                        gestureCombos[i].SelectedIndex = idx >= 0 ? idx : 0;
                    }
                    syncingGestures = false;
                }
            }
            else if (s.Connecting || s.Connected)
            {
                sub.Text = $"正在通过 {s.Transport} 认证连接…";
                batteryText.Visibility = Visibility.Collapsed;
                controls.Visibility = Visibility.Collapsed;
                actionBtn.Content = "取消";
                actionBtn.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => _ = xiaomi.DisconnectAsync());
            }
            else
            {
                if (hasBcXiaomi && bc.StreamInfo?.IsLeAudio == true)
                    sub.Text = "当前为 LE Audio，切到经典蓝牙 (LHDC V5) 后将自动接入小米控制";
                else if (!string.IsNullOrWhiteSpace(s.Error))
                    sub.Text = s.Error;
                else
                    sub.Text = "未连接控制通道（点右侧连接，支持分体电量 / 降噪 / EQ / 手势）";

                batteryText.Visibility = Visibility.Collapsed;
                controls.Visibility = Visibility.Collapsed;
                actionBtn.Content = "连接";
                actionBtn.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() =>
                {
                    if (hasBcXiaomi && bc.ActiveAddress is string mac)
                        _ = xiaomi.ConnectBlueCasterAsync(mac, bc.ActiveDeviceName ?? "Xiaomi Buds");
                    else if (winXiaomi is not null && TryExtractBtAddress(winXiaomi.Id, out ulong addr))
                        _ = xiaomi.ConnectNativeAsync(addr, winXiaomi.Name);
                });
            }
        }

        panel.Loaded += (_, _) =>
        {
            xiaomi.Changed += Sync;
            blueCaster.Changed += Sync;
            Sync();
        };
        panel.Unloaded += (_, _) =>
        {
            xiaomi.Changed -= Sync;
            blueCaster.Changed -= Sync;
        };
        Sync();
        return card;
    }

    private static bool TryExtractBtAddress(string deviceId, out ulong addr)
    {
        addr = 0;
        int idx = deviceId.IndexOf("DEV_", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0 && idx + 16 <= deviceId.Length)
            return ulong.TryParse(deviceId.AsSpan(idx + 4, 12), System.Globalization.NumberStyles.HexNumber, null, out addr);
        // Fallback: look for 12-hex suffix after '-' or ':'
        string hex = new(deviceId.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length >= 12)
            return ulong.TryParse(hex.AsSpan(hex.Length - 12, 12), System.Globalization.NumberStyles.HexNumber, null, out addr);
        return false;
    }
}
