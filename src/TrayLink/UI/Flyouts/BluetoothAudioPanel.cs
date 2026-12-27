using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TrayLink.Services;

namespace TrayLink.UI.Flyouts;

/// <summary>
/// Clean, intuitive Bluetooth earbuds & headphones control panel:
/// - Disconnected: shows "未连接", paired devices with one-click Connect, and Scan New Devices.
/// - Connected: shows status, Disconnect, sample rate (kHz) & signal strength, battery,
///   ANC/Transparency/Off (Xiaomi + Moondrop), and collapsible advanced/Hi-Fi codec drawer.
/// </summary>
internal static class BluetoothAudioPanel
{
    private static readonly (byte Code, string Label)[] AncModes = [(0, "关闭"), (1, "降噪"), (2, "通透")];
    private static readonly (byte Code, string Label)[] EqPresets = [(21, "均衡"), (1, "人声"), (5, "低音"), (6, "高音"), (7, "音量")];
    private static readonly (string Key, string Label)[] CodecChoices =
    [
        ("auto", "自动 (最高音质)"),
        ("lhdcv5", "LHDC V5"), ("ldac", "LDAC"), ("aptxad", "aptX Adaptive"),
        ("aac", "AAC"), ("sbcxq", "SBC XQ"), ("sbc", "SBC")
    ];

    public static FrameworkElement Create(
        BluetoothManagerService btManager,
        BlueCasterService blueCaster,
        XiaomiBudsService xiaomi,
        MoondropBudsService moondrop,
        AudioJackService audio,
        ThemeService theme)
    {
        var panel = new StackPanel();
        var card = new Border
        {
            Child = panel,
            Background = new SolidColorBrush(theme.Card),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11),
            Margin = new Thickness(0, 6, 0, 5)
        };

        // ---- 0. One-click Bluetooth Mode Switch: Windows BT <-> Hi-Fi LHDC V5 ----
        var modeRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var winModeBtn = Ui.PillButton("Windows 默认蓝牙", true, () =>
        {
            var adapter = blueCaster.State.Adapters.FirstOrDefault(a => a.IsWinUsb);
            if (adapter is not null) _ = blueCaster.RestoreDriverAsync(adapter.InstanceId);
        });
        var hifiModeBtn = Ui.PillButton("高清蓝牙 (LHDC V5)", false, () =>
        {
            if (!blueCaster.State.Running) { blueCaster.LaunchCoreSilently(); return; }
            var adapter = blueCaster.State.Adapters.FirstOrDefault(a => !a.IsWinUsb);
            if (adapter is not null) _ = blueCaster.AssignWinUsbAsync(adapter.InstanceId);
        });
        modeRow.Children.Add(winModeBtn);
        modeRow.Children.Add(hifiModeBtn);
        panel.Children.Add(modeRow);

        // ---- 1. Header: Status + Connect/Disconnect action ----
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var mainAction = Ui.SecondaryButton("断开", () => { });
        mainAction.MinHeight = 26;
        mainAction.Padding = new Thickness(10, 2, 10, 2);
        mainAction.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(mainAction, Dock.Right);
        header.Children.Add(mainAction);

        var dot = new Ellipse
        {
            Width = 8, Height = 8, Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(dot, Dock.Left);
        header.Children.Add(dot);

        var title = Ui.Text("蓝牙耳机", 13.5, true);
        title.VerticalAlignment = VerticalAlignment.Center;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.TextWrapping = TextWrapping.NoWrap;
        title.Margin = new Thickness(0);
        header.Children.Add(title);
        panel.Children.Add(header);

        // Concise subtitle: sample rate (kHz) + signal strength or connection mode
        var infoLine = Ui.Text("", 11.5, color: new SolidColorBrush(theme.Secondary));
        infoLine.Margin = new Thickness(0, 0, 0, 6);
        panel.Children.Add(infoLine);

        // ---- 2. Connected controls: Battery + ANC + EQ ----
        var connectedBox = new StackPanel();

        var batteryText = Ui.Text("", 13, true);
        batteryText.Margin = new Thickness(0, 0, 0, 6);
        connectedBox.Children.Add(batteryText);

        // Headset hardware volume slider (for Hi-Fi AVRCP volume)
        var volPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        var volLabel = Ui.Text("耳机音量", 11.5, color: new SolidColorBrush(theme.Secondary));
        volLabel.Margin = new Thickness(0, 0, 0, 2);
        var volSlider = Ui.Slider(0, 127, 64);
        bool syncingVol = false;
        volSlider.ValueChanged += (_, args) =>
        {
            if (syncingVol) return;
            int val = (int)Math.Round(args.NewValue);
            volLabel.Text = $"耳机音量 {Math.Round(val * 100.0 / 127.0)}%";
            _ = blueCaster.SetVolumeAsync(val);
        };
        volPanel.Children.Add(volLabel);
        volPanel.Children.Add(volSlider);
        connectedBox.Children.Add(volPanel);

        var ancLabel = Ui.Text("降噪模式", 11.5, color: new SolidColorBrush(theme.Secondary));
        ancLabel.Margin = new Thickness(0, 0, 0, 4);
        var ancWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var ancButtons = new Dictionary<byte, Button>();
        foreach (var (code, label) in AncModes)
        {
            byte c = code;
            var btn = Ui.PillButton(label, false, () =>
            {
                if (xiaomi.State.Authenticated) _ = xiaomi.SetAncAsync(c);
                else if (moondrop.State.SupportsAnc) _ = moondrop.SetAncAsync(c);
            });
            ancButtons[c] = btn;
            ancWrap.Children.Add(btn);
        }
        connectedBox.Children.Add(ancLabel);
        connectedBox.Children.Add(ancWrap);

        var llBtn = Ui.PillButton("游戏低延迟", false, () =>
        {
            if (moondrop.State.SupportsLowLatency)
                _ = moondrop.SetLowLatencyAsync(!(moondrop.State.LowLatency ?? false));
        });
        llBtn.Margin = new Thickness(0, 0, 0, 6);
        llBtn.Visibility = Visibility.Collapsed;
        connectedBox.Children.Add(llBtn);

        var eqLabel = Ui.Text("音效预设", 11.5, color: new SolidColorBrush(theme.Secondary));
        eqLabel.Margin = new Thickness(0, 2, 0, 4);
        var eqWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        var eqButtons = new Dictionary<byte, Button>();
        foreach (var (code, label) in EqPresets)
        {
            byte c = code;
            var btn = Ui.PillButton(label, false, () => _ = xiaomi.SetEqPresetAsync(c));
            eqButtons[c] = btn;
            eqWrap.Children.Add(btn);
        }
        connectedBox.Children.Add(eqLabel);
        connectedBox.Children.Add(eqWrap);
        panel.Children.Add(connectedBox);

        // ---- 3. Disconnected view: Paired devices + Scan new devices ----
        var disconnectedBox = new StackPanel();
        var pairedList = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        disconnectedBox.Children.Add(pairedList);

        var scanRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        var scanBtn = Ui.PrimaryButton("搜索新蓝牙设备", () =>
        {
            if (btManager.IsScanning) btManager.StopScan("已停止搜索");
            else btManager.StartScan();
        });
        var refreshBtn = Ui.SecondaryButton("刷新列表", () => _ = btManager.RefreshPairedAsync());
        scanRow.Children.Add(scanBtn);
        scanRow.Children.Add(refreshBtn);
        disconnectedBox.Children.Add(scanRow);

        var scanStatus = Ui.Text("", 11.5, color: new SolidColorBrush(theme.Secondary));
        scanStatus.Margin = new Thickness(0, 2, 0, 4);
        disconnectedBox.Children.Add(scanStatus);

        var scannedList = new StackPanel();
        disconnectedBox.Children.Add(scannedList);
        panel.Children.Add(disconnectedBox);

        // ---- 4. Compact Hi-Fi Device & Codec Picker (shown only in Hi-Fi mode) ----
        var modeDrawer = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
        var hifiStatus = Ui.Text("", 11.5, color: new SolidColorBrush(theme.Secondary));
        hifiStatus.Margin = new Thickness(0, 0, 0, 5);
        modeDrawer.Children.Add(hifiStatus);

        var hifiDeviceBox = Ui.ComboBox();
        hifiDeviceBox.Margin = new Thickness(0, 0, 0, 5);
        modeDrawer.Children.Add(hifiDeviceBox);

        var hifiCodecGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        hifiCodecGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hifiCodecGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        hifiCodecGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var hifiCodecBox = Ui.ComboBox();
        hifiCodecBox.ItemsSource = CodecChoices.Select(c => c.Label).ToArray();
        hifiCodecBox.SelectedIndex = 0;
        var hifiConnectBtn = Ui.PrimaryButton("连接", () => { });
        hifiConnectBtn.Margin = new Thickness(0);
        Grid.SetColumn(hifiCodecBox, 0);
        Grid.SetColumn(hifiConnectBtn, 2);
        hifiCodecGrid.Children.Add(hifiCodecBox);
        hifiCodecGrid.Children.Add(hifiConnectBtn);
        modeDrawer.Children.Add(hifiCodecGrid);

        var hifiScanRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        var hifiScanBtn = Ui.SecondaryButton("搜索附近新耳机", () => _ = blueCaster.ScanDevicesAsync(12));
        hifiScanRow.Children.Add(hifiScanBtn);
        modeDrawer.Children.Add(hifiScanRow);

        var hifiScanHint = Ui.Text("", 11, color: new SolidColorBrush(theme.Secondary));
        hifiScanHint.Margin = new Thickness(0, 0, 0, 4);
        hifiScanHint.Visibility = Visibility.Collapsed;
        modeDrawer.Children.Add(hifiScanHint);

        var hifiDiscoveredList = new StackPanel();
        modeDrawer.Children.Add(hifiDiscoveredList);
        panel.Children.Add(modeDrawer);

        // ---- 5. Computer Audio Output Switcher (Speaker / Headset / Mute) ----
        var outSection = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var outHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var unmuteBtn = Ui.SecondaryButton("取消静音", () => { });
        unmuteBtn.MinHeight = 22;
        unmuteBtn.Padding = new Thickness(7, 1, 7, 1);
        unmuteBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(unmuteBtn, Dock.Right);
        outHeader.Children.Add(unmuteBtn);
        var outLbl = Ui.Text("电脑发声输出", 11.5, color: new SolidColorBrush(theme.Secondary));
        outLbl.VerticalAlignment = VerticalAlignment.Center;
        outLbl.Margin = new Thickness(0);
        outHeader.Children.Add(outLbl);
        outSection.Children.Add(outHeader);

        var outCombo = Ui.ComboBox();
        bool syncingOut = false;
        (string Id, string Name)[] outItems = [];
        outCombo.SelectionChanged += (_, _) =>
        {
            if (syncingOut || outCombo.SelectedIndex < 0 || outCombo.SelectedIndex >= outItems.Length) return;
            audio.SetDefault(outItems[outCombo.SelectedIndex].Id);
        };
        outSection.Children.Add(outCombo);
        panel.Children.Add(outSection);

        (string Mac, string Name)[] hifiDevices = [];

        void Sync()
        {
            var bc = blueCaster.State;
            var xm = xiaomi.State;
            var md = moondrop.State;
            bool hasWinRadio = BluetoothManagerService.HasWindowsRadio();
            bool isWinUsbMode = !hasWinRadio || bc.Adapters.Any(a => a.IsWinUsb);
            Ui.SetPillSelected(winModeBtn, !isWinUsbMode);
            Ui.SetPillSelected(hifiModeBtn, isWinUsbMode);
            var activePaired = btManager.PairedDevices.FirstOrDefault(d => d.Connected);

            bool isConnected = bc.IsStreaming || activePaired is not null || xm.Authenticated || md.Connected;

            if (isConnected)
            {
                dot.Fill = new SolidColorBrush(Color.FromRgb(45, 200, 110));
                string devName = bc.IsStreaming ? (bc.ActiveDeviceName ?? "蓝牙耳机")
                    : xm.Authenticated ? (xm.DeviceName ?? activePaired?.Name ?? "小米耳机")
                    : md.Connected ? (md.DeviceName ?? activePaired?.Name ?? "蓝牙耳机")
                    : (activePaired?.Name ?? "蓝牙耳机");
                title.Text = $"{devName} · 已连接";

                var meta = new List<string>();
                if (bc.IsStreaming && bc.StreamInfo is { } si)
                {
                    meta.Add(si.Codec);
                    if (si.SampleRate > 0) meta.Add($"{si.SampleRate / 1000.0:0.#} kHz");
                    if (si.BitrateKbps > 0) meta.Add($"{si.BitrateKbps} kbps");
                }
                else
                {
                    if (activePaired?.SampleRateHz is int hz) meta.Add($"{hz / 1000.0:0.#} kHz");
                    else meta.Add("48 kHz");
                    string sig = BluetoothManagerService.FormatSignal(activePaired?.Rssi);
                    if (!string.IsNullOrEmpty(sig)) meta.Add(sig);
                    else meta.Add("Windows 蓝牙");
                }
                infoLine.Text = string.Join(" · ", meta);

                mainAction.Visibility = Visibility.Visible;
                mainAction.Content = "断开";
                mainAction.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() =>
                {
                    if (bc.IsStreaming) _ = blueCaster.StopStreamAsync();
                    else if (activePaired is not null) _ = btManager.DisconnectAsync(activePaired.Address, activePaired.Name);
                    else if (xm.Connected) _ = xiaomi.DisconnectAsync();
                    else if (md.Connected) _ = moondrop.DisconnectAsync();
                });

                connectedBox.Visibility = Visibility.Visible;
                disconnectedBox.Visibility = Visibility.Collapsed;

                // Battery summary
                string bat = xm.Authenticated && !string.IsNullOrWhiteSpace(xm.BatterySummary) ? xm.BatterySummary
                    : md.Connected && !string.IsNullOrWhiteSpace(md.BatterySummary) ? md.BatterySummary
                    : bc.Battery is int b ? $"电量 {b}%" : "";
                batteryText.Text = bat;
                batteryText.Visibility = string.IsNullOrWhiteSpace(bat) ? Visibility.Collapsed : Visibility.Visible;

                // AVRCP hardware volume
                volPanel.Visibility = bc.IsStreaming && bc.Volume.HasValue ? Visibility.Visible : Visibility.Collapsed;
                if (bc.Volume is int avrcpVol)
                {
                    syncingVol = true;
                    if (!volSlider.IsMouseCaptureWithin) volSlider.Value = avrcpVol;
                    volLabel.Text = $"耳机音量 {Math.Round(avrcpVol * 100.0 / 127.0)}%";
                    syncingVol = false;
                }

                // ANC controls (Xiaomi / Moondrop / FIIL / ROSESELSA)
                bool showAnc = xm.Authenticated || md.SupportsAnc;
                byte? currentAnc = xm.Authenticated ? xm.AncMode : md.SupportsAnc ? md.AncMode : null;
                ancLabel.Visibility = ancWrap.Visibility = showAnc ? Visibility.Visible : Visibility.Collapsed;
                if (showAnc)
                {
                    foreach (var (code, btn) in ancButtons)
                        Ui.SetPillSelected(btn, currentAnc == code);
                }

                // Gaming low-latency toggle (FIIL / ABMate)
                llBtn.Visibility = !xm.Authenticated && md.SupportsLowLatency ? Visibility.Visible : Visibility.Collapsed;
                if (llBtn.Visibility == Visibility.Visible)
                {
                    bool llOn = md.LowLatency == true;
                    llBtn.Content = llOn ? "游戏低延迟：开" : "游戏低延迟：关";
                    Ui.SetPillSelected(llBtn, llOn);
                }

                // EQ (Xiaomi)
                eqLabel.Visibility = eqWrap.Visibility = xm.Authenticated ? Visibility.Visible : Visibility.Collapsed;
                if (xm.Authenticated)
                {
                    foreach (var (code, btn) in eqButtons)
                        Ui.SetPillSelected(btn, xm.EqPreset == code);
                }
            }
            else
            {
                dot.Fill = new SolidColorBrush(theme.Secondary);
                title.Text = "蓝牙耳机 · 未连接";
                infoLine.Text = isWinUsbMode
                    ? "高清蓝牙模式：可直接选择耳机连接，或点击下方「搜索附近新耳机」直接配对。"
                    : "选择下方已配对耳机一键连接，或搜索新设备。";
                mainAction.Visibility = Visibility.Collapsed;
                connectedBox.Visibility = Visibility.Collapsed;
                disconnectedBox.Visibility = isWinUsbMode ? Visibility.Collapsed : Visibility.Visible;

                if (!isWinUsbMode)
                {
                    // Paired devices list (Windows native BT)
                    pairedList.Children.Clear();
                    foreach (var dev in btManager.PairedDevices.Take(6))
                    {
                        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                        var devCopy = dev;
                        var btn = Ui.SecondaryButton("连接", () => _ = btManager.ConnectAsync(devCopy.Address, devCopy.Name));
                        btn.MinHeight = 26;
                        btn.Padding = new Thickness(10, 1, 10, 1);
                        btn.Margin = new Thickness(6, 0, 0, 0);
                        DockPanel.SetDock(btn, Dock.Right);
                        var lbl = Ui.Text(dev.Name, 12.5);
                        lbl.VerticalAlignment = VerticalAlignment.Center;
                        lbl.Margin = new Thickness(0);
                        row.Children.Add(btn);
                        row.Children.Add(lbl);
                        pairedList.Children.Add(row);
                    }

                    scanBtn.Content = btManager.IsScanning ? "停止搜索" : "搜索新设备";
                    scanStatus.Text = btManager.StatusMessage ?? "";
                    scanStatus.Visibility = string.IsNullOrWhiteSpace(scanStatus.Text) ? Visibility.Collapsed : Visibility.Visible;

                    scannedList.Children.Clear();
                    foreach (var sc in btManager.ScannedDevices.Take(6))
                    {
                        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                        var scCopy = sc;
                        var btn = Ui.PrimaryButton("配对连接", () => _ = btManager.PairAndConnectAsync(scCopy));
                        btn.MinHeight = 26;
                        btn.Padding = new Thickness(9, 1, 9, 1);
                        btn.Margin = new Thickness(6, 0, 0, 0);
                        DockPanel.SetDock(btn, Dock.Right);
                        string sig = BluetoothManagerService.FormatSignal(sc.Rssi);
                        var lbl = Ui.Text(string.IsNullOrEmpty(sig) ? sc.Name : $"{sc.Name} · {sig}", 12);
                        lbl.VerticalAlignment = VerticalAlignment.Center;
                        lbl.Margin = new Thickness(0);
                        row.Children.Add(btn);
                        row.Children.Add(lbl);
                        scannedList.Children.Add(row);
                    }
                }
            }

            // ---- Hi-Fi Device & Codec Picker (only shown when in Hi-Fi WinUSB mode) ----
            modeDrawer.Visibility = isWinUsbMode ? Visibility.Visible : Visibility.Collapsed;
            if (!isWinUsbMode) return;

            if (!bc.Running)
            {
                hifiStatus.Text = "正在启动内置高清音频引擎…";
                hifiDeviceBox.Visibility = Visibility.Collapsed;
                hifiCodecGrid.Visibility = Visibility.Collapsed;
                hifiScanRow.Visibility = Visibility.Collapsed;
                hifiScanHint.Visibility = Visibility.Collapsed;
                hifiDiscoveredList.Children.Clear();
            }
            else
            {
                hifiScanRow.Visibility = Visibility.Visible;
                hifiScanBtn.Content = bc.Scanning ? "正在搜索附近耳机 (12s)…" : "搜索附近新耳机";
                hifiScanBtn.IsEnabled = !bc.Scanning;
                hifiScanHint.Text = bc.Scanning ? "请让新耳机进入配对模式（长按配对键或开盖）…" : "";
                hifiScanHint.Visibility = bc.Scanning ? Visibility.Visible : Visibility.Collapsed;

                var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in bc.Devices.Where(d => !d.LeAudio)) merged.TryAdd(d.Address, d.Name);
                foreach (var p in bc.Profiles) merged.TryAdd(p.DeviceAddress, p.DeviceName);
                foreach (var d in bc.Devices) merged.TryAdd(d.Address, d.Name);
                var nextHifi = merged.Select(kv => (Mac: kv.Key, Name: kv.Value)).ToArray();
                if (!hifiDevices.SequenceEqual(nextHifi))
                {
                    hifiDevices = nextHifi;
                    hifiDeviceBox.ItemsSource = hifiDevices.Select(x => x.Name).ToArray();
                }
                if (hifiDeviceBox.SelectedIndex < 0 && hifiDevices.Length > 0) hifiDeviceBox.SelectedIndex = 0;

                hifiDeviceBox.Visibility = hifiDevices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                hifiCodecGrid.Visibility = hifiDevices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                hifiStatus.Text = hifiDevices.Length > 0 ? "选择耳机与高清编码：" : "未发现已保存耳机，请点击下方「搜索附近新耳机」。";

                hifiConnectBtn.Content = bc.IsStreaming ? "重连" : "连接";
                hifiConnectBtn.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() =>
                {
                    if (hifiDeviceBox.SelectedIndex < 0 || hifiDeviceBox.SelectedIndex >= hifiDevices.Length) return;
                    var chosen = hifiDevices[hifiDeviceBox.SelectedIndex];
                    string codecKey = hifiCodecBox.SelectedIndex >= 0 && hifiCodecBox.SelectedIndex < CodecChoices.Length
                        ? CodecChoices[hifiCodecBox.SelectedIndex].Key : "auto";
                    _ = blueCaster.StartCustomStreamAsync(chosen.Mac, chosen.Name, codecKey);
                });

                // Show newly discovered (unsaved) devices with one-click Pair & Connect
                hifiDiscoveredList.Children.Clear();
                foreach (var nd in bc.Devices.Where(d => !d.Saved).Take(6))
                {
                    var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                    var devCopy = nd;
                    var btn = Ui.PrimaryButton("配对连接", () => _ = blueCaster.StartCustomStreamAsync(devCopy.Address, devCopy.Name, "auto"));
                    btn.MinHeight = 26;
                    btn.Padding = new Thickness(9, 1, 9, 1);
                    btn.Margin = new Thickness(6, 0, 0, 0);
                    DockPanel.SetDock(btn, Dock.Right);
                    string sig = BluetoothManagerService.FormatSignal(nd.Rssi);
                    var lbl = Ui.Text(string.IsNullOrEmpty(sig) ? $"新设备 · {nd.Name}" : $"新设备 · {nd.Name} · {sig}", 12);
                    lbl.VerticalAlignment = VerticalAlignment.Center;
                    lbl.Margin = new Thickness(0);
                    row.Children.Add(btn);
                    row.Children.Add(lbl);
                    hifiDiscoveredList.Children.Add(row);
                }
            }
        }

        void SyncOutputs()
        {
            var outputs = audio.Outputs;
            outSection.Visibility = outputs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (outputs.Count == 0) return;

            var nextOut = outputs.Select(o => (o.Id, o.Name)).ToArray();
            syncingOut = true;
            if (!outItems.SequenceEqual(nextOut))
            {
                outItems = nextOut;
                outCombo.ItemsSource = outItems.Select(x => x.Name).ToArray();
            }
            int defIdx = Array.FindIndex(outItems, x => outputs.Any(o => o.Id == x.Id && o.Default));
            if (defIdx >= 0) outCombo.SelectedIndex = defIdx;
            syncingOut = false;

            var defOut = outputs.FirstOrDefault(o => o.Default);
            if (defOut is not null && defOut.Muted)
            {
                unmuteBtn.Visibility = Visibility.Visible;
                string id = defOut.Id;
                unmuteBtn.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => audio.ToggleMute(id));
            }
            else
            {
                unmuteBtn.Visibility = Visibility.Collapsed;
            }
        }

        panel.Loaded += (_, _) =>
        {
            btManager.Changed += Sync;
            blueCaster.Changed += Sync;
            xiaomi.Changed += Sync;
            moondrop.Changed += Sync;
            audio.Changed += SyncOutputs;
            _ = btManager.RefreshPairedAsync();
            Sync();
            SyncOutputs();
        };
        panel.Unloaded += (_, _) =>
        {
            btManager.Changed -= Sync;
            blueCaster.Changed -= Sync;
            xiaomi.Changed -= Sync;
            moondrop.Changed -= Sync;
            audio.Changed -= SyncOutputs;
        };
        Sync();
        SyncOutputs();
        return card;
    }
}
