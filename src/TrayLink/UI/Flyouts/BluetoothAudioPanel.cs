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
        ("lhdcv5", "LHDC V5"), ("ldac", "LDAC"), ("aptxad", "aptX Adaptive"),
        ("aac", "AAC"), ("sbcxq", "SBC XQ"), ("sbc", "SBC"), ("auto", "自动")
    ];

    public static FrameworkElement Create(
        BluetoothManagerService btManager,
        BlueCasterService blueCaster,
        XiaomiBudsService xiaomi,
        MoondropBudsService moondrop,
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

        var title = Ui.Text("蓝牙耳机", 14, true);
        title.VerticalAlignment = VerticalAlignment.Center;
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
        batteryText.Margin = new Thickness(0, 0, 0, 8);
        connectedBox.Children.Add(batteryText);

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

        // ---- 4. Collapsible Connection Mode / Hi-Fi Codec Drawer ----
        var modeDrawer = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
        var modeToggle = Ui.SecondaryButton("连接方式 / 高清编码 (LHDC V5)", () =>
        {
            modeDrawer.Visibility = modeDrawer.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        });
        modeToggle.MinHeight = 26;
        modeToggle.Padding = new Thickness(9, 2, 9, 2);
        modeToggle.Margin = new Thickness(0, 4, 0, 0);
        panel.Children.Add(modeToggle);

        var hifiStatus = Ui.Text("", 11.5, color: new SolidColorBrush(theme.Secondary));
        hifiStatus.Margin = new Thickness(0, 0, 0, 5);
        modeDrawer.Children.Add(hifiStatus);

        var hifiDeviceBox = Ui.ComboBox();
        hifiDeviceBox.Margin = new Thickness(0, 0, 0, 5);
        modeDrawer.Children.Add(hifiDeviceBox);

        var hifiCodecRow = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var hifiConnectBtn = Ui.PrimaryButton("开启", () => { });
        hifiConnectBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(hifiConnectBtn, Dock.Right);
        var hifiCodecBox = Ui.ComboBox();
        hifiCodecBox.ItemsSource = CodecChoices.Select(c => c.Label).ToArray();
        hifiCodecBox.SelectedIndex = 0;
        hifiCodecRow.Children.Add(hifiConnectBtn);
        hifiCodecRow.Children.Add(hifiCodecBox);
        modeDrawer.Children.Add(hifiCodecRow);

        var hifiDriverRow = new WrapPanel();
        var hifiLaunchBtn = Ui.PrimaryButton("启用高清编码引擎", () => blueCaster.LaunchCoreSilently());
        var hifiDriverBtn = Ui.SecondaryButton("切换蓝牙驱动", () => { });
        hifiDriverRow.Children.Add(hifiLaunchBtn);
        hifiDriverRow.Children.Add(hifiDriverBtn);
        modeDrawer.Children.Add(hifiDriverRow);
        panel.Children.Add(modeDrawer);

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
                    : md.Connected ? (md.DeviceName ?? activePaired?.Name ?? "水月雨耳机")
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

                // ANC controls (Xiaomi or Moondrop)
                bool showAnc = xm.Authenticated || md.SupportsAnc;
                byte? currentAnc = xm.Authenticated ? xm.AncMode : md.SupportsAnc ? md.AncMode : null;
                ancLabel.Visibility = ancWrap.Visibility = showAnc ? Visibility.Visible : Visibility.Collapsed;
                if (showAnc)
                {
                    foreach (var (code, btn) in ancButtons)
                        Ui.SetPillSelected(btn, currentAnc == code);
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
                infoLine.Text = !hasWinRadio
                    ? "当前蓝牙处于 WinUSB 独占模式，请展开下方「连接方式」一键还原 Windows 蓝牙。"
                    : "选择下方已配对耳机一键连接，或搜索新设备。";
                mainAction.Visibility = Visibility.Collapsed;
                connectedBox.Visibility = Visibility.Collapsed;
                disconnectedBox.Visibility = Visibility.Visible;

                // Paired devices list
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

            // ---- Collapsible Hi-Fi / Driver Drawer ----
            modeToggle.Visibility = isWinUsbMode ? Visibility.Visible : Visibility.Collapsed;
            if (isWinUsbMode) modeDrawer.Visibility = Visibility.Visible;

            if (!bc.Running)
            {
                hifiStatus.Text = hasWinRadio
                    ? "当前为纯单进程 Windows 蓝牙模式（0 后台额外进程）。如需 LHDC V5 / LDAC 可按需启用高清引擎。"
                    : "当前蓝牙驱动为 WinUSB。点击下方启用引擎后即可一键「还原 Windows 蓝牙」。";
                hifiDeviceBox.Visibility = Visibility.Collapsed;
                hifiCodecRow.Visibility = Visibility.Collapsed;
                hifiLaunchBtn.Visibility = Visibility.Visible;
                hifiDriverBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                hifiLaunchBtn.Visibility = Visibility.Collapsed;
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
                hifiCodecRow.Visibility = hifiDevices.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

                var adapter = bc.Adapters.FirstOrDefault(a => a.IsWinUsb) ?? bc.Adapters.FirstOrDefault();
                if (adapter is not null)
                {
                    hifiDriverBtn.Visibility = Visibility.Visible;
                    hifiDriverBtn.Content = adapter.IsWinUsb ? "还原 Windows 默认蓝牙" : "切为高清驱动 (WinUSB)";
                    string id = adapter.InstanceId;
                    bool isWinUsb = adapter.IsWinUsb;
                    hifiDriverBtn.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() =>
                    {
                        if (isWinUsb) _ = blueCaster.RestoreDriverAsync(id);
                        else _ = blueCaster.AssignWinUsbAsync(id);
                    });
                    hifiStatus.Text = adapter.IsWinUsb
                        ? "高清模式就绪：选择耳机和编码器（LHDC V5 / LDAC）即可连接。"
                        : "当前为 Windows 蓝牙驱动；如需 LHDC V5 请先切换为高清驱动。";
                }
                else
                {
                    hifiDriverBtn.Visibility = Visibility.Collapsed;
                    hifiStatus.Text = "高清引擎运行中";
                }

                hifiConnectBtn.Content = bc.IsStreaming ? "断开" : "连接";
                hifiConnectBtn.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() =>
                {
                    if (bc.IsStreaming)
                    {
                        _ = blueCaster.StopStreamAsync();
                        return;
                    }
                    if (hifiDeviceBox.SelectedIndex < 0 || hifiDeviceBox.SelectedIndex >= hifiDevices.Length) return;
                    var chosen = hifiDevices[hifiDeviceBox.SelectedIndex];
                    string codecKey = hifiCodecBox.SelectedIndex >= 0 && hifiCodecBox.SelectedIndex < CodecChoices.Length
                        ? CodecChoices[hifiCodecBox.SelectedIndex].Key : "lhdcv5";
                    _ = blueCaster.StartCustomStreamAsync(chosen.Mac, chosen.Name, codecKey);
                });
            }
        }

        panel.Loaded += (_, _) =>
        {
            btManager.Changed += Sync;
            blueCaster.Changed += Sync;
            xiaomi.Changed += Sync;
            moondrop.Changed += Sync;
            _ = btManager.RefreshPairedAsync();
            Sync();
        };
        panel.Unloaded += (_, _) =>
        {
            btManager.Changed -= Sync;
            blueCaster.Changed -= Sync;
            xiaomi.Changed -= Sync;
            moondrop.Changed -= Sync;
        };
        Sync();
        return card;
    }
}
