using System.Diagnostics;
using Microsoft.Win32;
using TrayLink.Core.Models;
using TrayLink.Core.Config;
using TrayLink.Native;
using TrayLink.Services;
using TrayLink.Tray;
using TrayLink.UI;

namespace TrayLink;

internal sealed partial class TrayApplication
{
    private Mutex? instance;
    private bool owned;
    private MessageWindow? messages;
    private TrayWheelHook? wheelHook;
    private TraySlotManager? tray;
    private UsbMonitorService? usb;
    private AudioJackService? audio;
    private BluetoothMonitorService? bluetooth;
    private PhoneAudioReceiverService? phone;
    private string? selectedPhoneId;
    private UserDeviceRuleStore? ruleStore;
    private Wireless24GService? wireless;
    private AppConfigService? config;
    private AppLog? log;
    private MouseControlService? mouse;
    private PeripheralTelemetryService? telemetry;
    private BlueCasterService? blueCaster;
    private XiaomiBudsService? xiaomiBuds;
    private MoondropBudsService? moondropBuds;
    private BluetoothManagerService? btManager;
    private bool lastBcStreaming, lastXiaomiAuth, lastMoondropConn;
    private bool lastHardwareWrites, lastFallbackAnalog;
    private readonly DeviceAggregatorService aggregator = new();
    private readonly ThemeService theme = new();
    private readonly TrayViewModel view = new();
    private IReadOnlyList<DeviceInfo> rawDevices = [];
    private uint taskbarCreated;
    private bool pin, uiStarted;
    private (int Slot, long Time) lastActivation = (-1, 0);
    private (Slot Slot, long Time) lastFlyoutClosed = (Slot.Hub, 0);
    private Slot? openFlyoutAnchor;

    [STAThread]
    private static int Main(string[] args) => new TrayApplication().Run(args);

    private int Run(string[] args)
    {
        int exitCode = 1;
        try
        {
            instance = new Mutex(false, @"Local\TrayLink.NotificationArea.9bf25c962060");
            try { owned = instance.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned) return 0;
            log = new AppLog();
            Trace.Listeners.Add(log);
            Trace.TraceInformation("TrayLink 已启动。");
            Start(args);
            exitCode = messages!.Run();
            return exitCode;
        }
        catch (Exception ex)
        {
            Trace.TraceError(ex.ToString());
            return exitCode;
        }
        finally { CleanUp(exitCode); }
    }

    private void ReportFault(Exception exception)
    {
        Trace.TraceError(exception.ToString());
        Shutdown(1);
    }

    private static void Shutdown(int exitCode = 0) => MessageWindow.PostQuitMessage(exitCode);

    private void Start(string[] args)
    {
        config = new AppConfigService();
        lastHardwareWrites = config.Current.HardwareWrites;
        lastFallbackAnalog = config.Current.FallbackAnalogAudio;
        config.Changed += () =>
        {
            if (config.Current.HardwareWrites != lastHardwareWrites)
            {
                lastHardwareWrites = config.Current.HardwareWrites;
                mouse?.Refresh();
            }
            if (config.Current.FallbackAnalogAudio != lastFallbackAnalog)
            {
                lastFallbackAnalog = config.Current.FallbackAnalogAudio;
                audio?.Refresh();
            }
            RefreshTray();
            if (uiStarted || config.Current.FloatingBar) SyncFloatingBar();
        };

        taskbarCreated = Win32.RegisterWindowMessage("TaskbarCreated");
        messages = new MessageWindow(WindowMessage, ReportFault);
        wheelHook = new TrayWheelHook(OnTrayWheel);
        tray = new TraySlotManager(messages.Handle, theme);
        pin = args.Contains("--pin-setup", StringComparer.OrdinalIgnoreCase);
        view.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(TrayViewModel.Selected)) RefreshTray();
        };

        var context = messages;
        mouse = new MouseControlService(config, context);
        mouse.Changed += UpdateView;
        telemetry = new PeripheralTelemetryService(context);
        telemetry.Changed += UpdateView;
        blueCaster = new BlueCasterService(context);
        blueCaster.Changed += OnBlueCasterStateChanged;
        xiaomiBuds = new XiaomiBudsService(context, blueCaster);
        xiaomiBuds.Changed += OnXiaomiStateChanged;
        moondropBuds = new MoondropBudsService(context, blueCaster);
        moondropBuds.Changed += OnMoondropStateChanged;
        btManager = new BluetoothManagerService(context);
        ruleStore = new UserDeviceRuleStore();
        wireless = new Wireless24GService(ruleStore);
        bluetooth = new BluetoothMonitorService(context);
        phone = new PhoneAudioReceiverService(context, config);
        phone.Changed += OnPhoneChanged;
        bluetooth.Changed += RefreshDevices;
        usb = new UsbMonitorService(messages.Handle, context);
        audio = new AudioJackService(context, () => config.Current.FallbackAnalogAudio);
        usb.Changed += RefreshDevices;
        audio.Changed += RefreshDevices;
        usb.Start();
        audio.Start();
        messages.Enqueue(bluetooth.Start);
        messages.Enqueue(phone.Start);
        messages.Enqueue(blueCaster.Start);
        messages.Enqueue(xiaomiBuds.Start);
        messages.Enqueue(moondropBuds.Start);
        messages.Enqueue(btManager.Start);
        if (config.Current.FloatingBar) messages.Enqueue(SyncFloatingBar);
        RefreshTray();
    }

    private void OnBlueCasterStateChanged()
    {
        bool streaming = blueCaster!.State.IsStreaming;
        bool newlyConnected = streaming && !lastBcStreaming;
        lastBcStreaming = streaming;
        RefreshDevices();
        if (newlyConnected && config!.Current.ShowConnectPopup) ShowBudsConnectPopup();
    }

    private void OnXiaomiStateChanged()
    {
        bool authed = xiaomiBuds!.State.Authenticated;
        bool newlyAuthed = authed && !lastXiaomiAuth;
        lastXiaomiAuth = authed;
        RefreshDevices();
        if (newlyAuthed && config!.Current.ShowConnectPopup) ShowBudsConnectPopup();
    }

    private void OnMoondropStateChanged()
    {
        bool conn = moondropBuds!.State.Connected;
        bool newlyConn = conn && !lastMoondropConn;
        lastMoondropConn = conn;
        RefreshDevices();
        if (newlyConn && config!.Current.ShowConnectPopup) ShowBudsConnectPopup();
    }

    private void RefreshDevices()
    {
        var usbDevices = wireless!.Classify(usb!.Devices).ToArray();
        string? bcActiveName = blueCaster?.State is { Running: true, IsStreaming: true } bc0 ? bc0.ActiveDeviceName : null;
        var bluetoothDevices = (bluetooth?.Devices ?? []).Where(device =>
            phone?.MatchesActive(device) != true &&
            (bcActiveName is null || !string.Equals(device.Name, bcActiveName, StringComparison.OrdinalIgnoreCase))).ToArray();
        xiaomiBuds!.WatchNativeBluetooth(bluetoothDevices);
        moondropBuds!.WatchNativeBluetooth(bluetoothDevices);
        audio!.TrackPeripheralVolumes(usbDevices.Concat(bluetoothDevices));
        rawDevices = aggregator.Merge(usbDevices, audio.Outputs, bluetoothDevices);
        if (blueCaster?.State is { Running: true, IsStreaming: true, ActiveAddress: string bcMac } bc)
        {
            var xm = xiaomiBuds?.State;
            bool matchXm = xm is { Authenticated: true } && string.Equals(xm.MacAddress, bcMac, StringComparison.OrdinalIgnoreCase);
            int? bat = matchXm ? xm!.MinBudBattery ?? bc.Battery : bc.Battery;
            bool chg = matchXm && xm!.AnyBudCharging;
            string? extraBat = matchXm && !string.IsNullOrWhiteSpace(xm!.BatterySummary) ? xm.BatterySummary : null;
            int? volPct = bc.Volume is int v ? (int)Math.Round(v * 100.0 / 127.0) : null;
            rawDevices = rawDevices.Append(new DeviceInfo(
                $"bluecaster:{bcMac}",
                bc.ActiveDeviceName ?? bc.ActiveProfile ?? "BlueCaster 音频",
                DeviceKind.Audio,
                ConnectionType.Bluetooth,
                Battery: bat,
                Volume: volPct,
                DefaultOutput: true,
                Charging: chg,
                CodecInfo: string.IsNullOrWhiteSpace(bc.ShortCodec) ? "BlueCaster" : bc.ShortCodec,
                ExtraBattery: extraBat)).ToArray();
        }
        if (phone?.Active is { } active)
        {
            var output = audio.Outputs.FirstOrDefault(item => item.Default);
            rawDevices = rawDevices.Append(new DeviceInfo($"phone-audio:{active.Id}", active.Name,
                DeviceKind.PhoneAudio, ConnectionType.Bluetooth, Volume: output?.Volume, Muted: output?.Muted ?? false))
                .ToArray();
        }
        mouse!.Watch(rawDevices);
        telemetry!.Watch(rawDevices);
        UpdateView();
    }

    private void OnPhoneChanged()
    {
        audio!.TrackDefaultVolume(phone!.Active is not null);
        RefreshDevices();
        string? activeId = phone.Active?.Id;
        if (activeId != selectedPhoneId && view.Devices.FirstOrDefault(device => device.Kind == DeviceKind.PhoneAudio) is { } incoming)
            view.Select(incoming);
        selectedPhoneId = activeId;
    }

    private void UpdateView() => view.Update(rawDevices.Select(device =>
    {
        var annotated = telemetry!.Annotate(mouse!.Annotate(device));
        if (xiaomiBuds?.State is { Authenticated: true, Transport: "Windows 蓝牙" } xm &&
            annotated.Connection == ConnectionType.Bluetooth &&
            XiaomiBudsService.IsXiaomiBudsName(annotated.Name))
        {
            annotated = annotated with
            {
                Battery = xm.MinBudBattery ?? annotated.Battery,
                Charging = xm.AnyBudCharging,
                ExtraBattery = string.IsNullOrWhiteSpace(xm.BatterySummary) ? null : xm.BatterySummary
            };
        }
        return ruleStore!.FindAny(device.StableAliasKey, device.Id) is { Kind: null } alias ? annotated with { Name = alias.Name } : annotated;
    }).ToArray());

    private bool OnTrayWheel(int x, int y, int delta)
    {
        if (pin || tray?.HitTest(x, y) is not { } slot) return false;
        if (view.Selected.GetValueOrDefault(slot) is not { } device) return false;
        if (slot == Slot.Audio35mm && device.Id.StartsWith("bluecaster:", StringComparison.Ordinal))
        {
            int step = delta > 0 ? 5 : -5;
            messages!.Enqueue(() => _ = blueCaster!.StepVolumeAsync(step));
            return true;
        }
        if (slot == Slot.Audio35mm && device.Endpoint is string endpoint)
        {
            int step = delta > 0 ? 4 : -4;
            messages!.Enqueue(() =>
            {
                if (audio!.Outputs.FirstOrDefault(o => o.Id == endpoint)?.Volume is int vol)
                    audio.SetVolume(endpoint, vol + step);
            });
            return true;
        }
        if (slot == Slot.Mouse)
        {
            int dir = delta > 0 ? 1 : -1;
            messages!.Enqueue(() => _ = mouse!.StepAsync(device, dir).ContinueWith(_ =>
            {
                if (uiStarted) messages.Enqueue(RefreshFloatingBar);
            }));
            return true;
        }
        return false;
    }

    private async Task MiddleClickAsync(Slot slot)
    {
        if (pin || view.Selected.GetValueOrDefault(slot) is not { } device) return;
        string? playbackEndpoint = device.Kind == DeviceKind.PhoneAudio
            ? audio!.Outputs.FirstOrDefault(output => output.Default)?.Id : device.Endpoint;
        if (slot == Slot.Audio35mm && config!.Current.AudioMiddle == MiddleClickAction.ToggleMute && playbackEndpoint is string endpoint)
        {
            if (!audio!.ToggleMute(endpoint)) Trace.TraceWarning("中键静音操作失败。");
        }
        if (slot == Slot.Mouse && config!.Current.MouseMiddle == MiddleClickAction.CycleMouse && !await mouse!.CycleAsync(device))
            Trace.TraceInformation("中键鼠标档位未更新。");
    }

    private void RefreshTray()
    {
        if (tray is null || config is null) return;
        var options = config.Current;
        tray.Update(view.Selected, options.DisabledSlots, pin, options.AlwaysShowHub);
    }

    private bool WindowMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg == 0x0010 || msg == 0x0016 && wParam != 0)
        {
            Shutdown();
            return true;
        }
        else if (msg == taskbarCreated)
        {
            tray?.ResetAfterExplorerRestart();
            RefreshTray();
        }
        else if (msg is Win32.SettingChange or Win32.DisplayChange or Win32.DpiChanged or 0x0320)
        {
            bool changed = theme.Refresh();
            bool displayChanged = msg is Win32.DisplayChange or Win32.DpiChanged;
            if (displayChanged) tray?.InvalidateDpi();
            RefreshTray();
            if (uiStarted) ApplyOpenWindowTheme(changed, displayChanged);
        }
        else if (msg == Win32.DeviceChange)
        {
            usb?.OnDeviceChange(wParam);
        }
        else if (msg == Win32.TrayMessage)
        {
            int slot = (int)((long)lParam >> 16) & 0xffff;
            int action = (int)lParam & 0xffff;
            if (slot > (int)Slot.UsbStorageOther) return false;
            messages!.Enqueue(() =>
            {
                if (action is 0x0400 or 0x0401)
                {
                    long now = Environment.TickCount64;
                    if (lastActivation.Slot != slot || now - lastActivation.Time > 220)
                    {
                        lastActivation = (slot, now);
                        var clicked = (Slot)slot;
                        if (ShouldOpenFlyout(clicked)) Open(clicked);
                    }
                }
                if (action == 0x007B) OpenMenu((Slot)slot);
                if (action == 0x0208) _ = MiddleClickAsync((Slot)slot);
            });
            return true;
        }
        return false;
    }

    private bool ShouldOpenFlyout(Slot slot)
    {
        if (uiStarted && openFlyoutAnchor == slot)
        {
            CloseFlyout();
            return false;
        }
        if (lastFlyoutClosed.Slot == slot && Environment.TickCount64 - lastFlyoutClosed.Time < 300)
        {
            lastFlyoutClosed = (Slot.Hub, 0);
            return false;
        }
        return true;
    }

    private void OpenMenu(Slot slot)
    {
        if (uiStarted) CloseFlyout();
        var items = new List<(string Label, uint Flags, Action Action)>
        {
            ("打开总览", 0, () => Open(Slot.Hub, slot)),
            ("蓝牙耳机连接 / 音频控制", 0, () => Open(Slot.Audio35mm, slot)),
            ("浮窗模式", config!.Current.FloatingBar ? 8u : 0u, ToggleFloatingBar),
            ("设置", 0, () => OpenSettings(slot)),
            ("开机自启动", AppConfigService.StartupEnabled ? 8u : 0u, ToggleStartup),
            (pin ? "完成固定引导" : "固定托盘图标", 0, () => TogglePin(slot)),
            ("任务栏设置", 0, OpenTaskbarSettings), ("", 0x800, () => { }), ("退出 TrayLink", 0, () => Shutdown())
        };
        int deviceCount = 0;
        if (phone?.Active is { } active)
        {
            items.Insert(2, ("断开手机音频", 0, () => _ = phone.CloseConnectionAsync()));
            items.Insert(3, ("重建手机音频通道", phone.IsConnecting ? 1u : 0u,
                () => _ = phone.OpenConnectionAsync(active.Id, forceRestart: true)));
        }
        else if (config!.Current.LastPhoneAudioDeviceId is not null)
        {
            items.Insert(2, ("连接上次手机", phone?.IsConnecting == true ? 1u : 0u, () =>
            {
                Open(Slot.Audio35mm, slot);
                _ = phone!.ConnectLastAsync();
            }));
        }
        foreach (var device in view.Devices.Where(device => device.Slot == slot).Reverse())
        {
            uint flags = view.Selected.GetValueOrDefault(slot)?.Id == device.Id ? 0x8u : 0u;
            items.Insert(0, (device.Name, flags, () =>
            {
                view.Select(device);
                Open(slot);
            }));
            deviceCount++;
        }
        if (view.Selected.GetValueOrDefault(slot) is { } current)
        {
            int insertAt = deviceCount;
            items.Insert(insertAt++, ("重命名设备", 0, () => RenameDevice(current)));
            if (current.UsbInstance is not null) items.Insert(insertAt++, ("标记 / 编辑 2.4G 设备", 0, () => EditDevice(current)));
        }
        int selected = tray?.OpenMenu(slot, items.Select(item => (item.Label, item.Flags)).ToArray()) ?? -1;
        if (selected >= 0 && selected < items.Count) items[selected].Action();
    }

    private void ToggleFloatingBar()
    {
        try { config!.Save(config.Current with { FloatingBar = !config.Current.FloatingBar }); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"切换浮窗模式失败：{ex.Message}");
        }
    }

    private void ToggleStartup()
    {
        try { AppConfigService.SetStartup(!AppConfigService.StartupEnabled); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException)
        {
            Trace.TraceWarning(ex.Message);
            ShowStartupError();
        }
    }

    private void TogglePin(Slot slot)
    {
        pin = !pin;
        RefreshTray();
        Open(pin ? slot : Slot.Hub, slot);
    }

    private static void OpenTaskbarSettings()
    {
        using var ep = Registry.CurrentUser.OpenSubKey(@"Software\ExplorerPatcher");
        if (ep is not null)
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "shell:::{05d7b0f4-2121-4eff-bf6b-ed3f69b894d9}") { UseShellExecute = true });
            return;
        }
        Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true });
    }

    private void CleanUp(int exitCode)
    {
        if (uiStarted) CloseWindows();
        mouse?.Dispose();
        telemetry?.Dispose();
        btManager?.Dispose();
        moondropBuds?.Dispose();
        xiaomiBuds?.Dispose();
        blueCaster?.Dispose();
        phone?.Dispose();
        bluetooth?.Dispose();
        usb?.Dispose();
        audio?.Dispose();
        wheelHook?.Dispose();
        tray?.Dispose();
        messages?.Dispose();
        if (owned) instance?.ReleaseMutex();
        instance?.Dispose();
        if (log is not null)
        {
            Trace.TraceInformation($"TrayLink 已退出，代码 {exitCode}。");
            Trace.Listeners.Remove(log);
            log.Dispose();
        }

    }
}
