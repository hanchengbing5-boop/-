using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using TrayLink.Core.Models;
using TrayLink.Tray;
using TrayLink.UI;
using TrayLink.UI.Flyouts;
using TrayLink.UI.Overlay;
using TrayLink.UI.Settings;

namespace TrayLink;

internal sealed partial class TrayApplication
{
    private Application? wpf;
    private DeviceEditor? deviceEditor;
    private SettingsWindow? settings;
    private FlyoutWindow? flyout;
    private FloatingBarWindow? floatingBar;
    private BudsConnectPopup? connectPopup;

    private void EnsureWindows()
    {
        if (wpf is not null) return;
        wpf = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        wpf.DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            ReportFault(args.Exception);
        };
        messages!.KeyboardFilter = message =>
        {
            var key = new MSG
            {
                hwnd = message.Window, message = (int)message.Id, wParam = (nint)message.WParam,
                lParam = message.LParam, time = (int)message.Time, pt_x = message.Point.X, pt_y = message.Point.Y
            };
            return ComponentDispatcher.RaiseThreadMessage(ref key);
        };
        uiStarted = true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CloseFlyout() => flyout?.Close();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ApplyOpenWindowTheme(bool changed, bool displayChanged)
    {
        if (changed)
        {
            settings?.RefreshTheme(theme);
            deviceEditor?.RefreshTheme(theme);
            floatingBar?.RefreshTheme();
        }
        if (changed || displayChanged) CloseFlyout();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CloseWindows()
    {
        flyout?.Close();
        deviceEditor?.Close();
        settings?.Close();
        connectPopup?.Close();
        connectPopup = null;
        floatingBar?.Close();
        floatingBar = null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SyncFloatingBar()
    {
        bool enabled = config?.Current.FloatingBar == true;
        if (!enabled)
        {
            if (floatingBar is not null)
            {
                var current = floatingBar;
                floatingBar = null;
                current.Close();
            }
            return;
        }
        EnsureWindows();
        if (floatingBar is not null)
        {
            floatingBar.Rebuild();
            return;
        }
        var bar = new FloatingBarWindow(
            theme,
            config!,
            view,
            device => device.Kind == DeviceKind.Mouse && !device.Offline && mouse!.System.ReadState().SystemSpeed is int spd ? $"速 {spd}" : "",
            (device, rect, toggle) =>
            {
                if (toggle && !ShouldOpenFlyout(device.Slot)) return;
                view.Select(device);
                OpenAt(device.Slot, rect);
            },
            (device, delta) =>
            {
                if (device.Id.StartsWith("bluecaster:", StringComparison.Ordinal))
                {
                    _ = blueCaster!.StepVolumeAsync(delta > 0 ? 5 : -5);
                    return;
                }
                string? outputId = device.Kind == DeviceKind.PhoneAudio
                    ? audio!.Outputs.FirstOrDefault(item => item.Default)?.Id : device.Endpoint;
                if (device.Slot == Slot.Audio35mm && outputId is string endpoint)
                {
                    int step = delta > 0 ? 4 : -4;
                    if (audio!.Outputs.FirstOrDefault(o => o.Id == endpoint)?.Volume is int vol)
                        audio.SetVolume(endpoint, vol + step);
                }
                else if (device.Slot == Slot.Mouse)
                {
                    int dir = delta > 0 ? 1 : -1;
                    _ = mouse!.StepAsync(device, dir).ContinueWith(_ =>
                        messages!.Enqueue(() => floatingBar?.Rebuild()));
                }
            },
            () => Open(Slot.Hub),
            () => OpenSettings(Slot.Hub),
            ToggleFloatingBar,
            () => Shutdown());
        floatingBar = bar;
        bar.Closed += (_, _) =>
        {
            if (floatingBar == bar) floatingBar = null;
        };
        bar.Show();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ShowBudsConnectPopup()
    {
        EnsureWindows();
        if (connectPopup is not null)
        {
            connectPopup.RefreshAndExtend();
            return;
        }
        var popup = new BudsConnectPopup(blueCaster!, xiaomiBuds!, moondropBuds!, theme);
        connectPopup = popup;
        popup.Closed += (_, _) =>
        {
            if (connectPopup == popup) connectPopup = null;
        };
        popup.Show();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RefreshFloatingBar() => floatingBar?.Rebuild();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ShowStartupError()
    {
        EnsureWindows();
        MessageBox.Show("无法更新当前用户的自启动设置。", "TrayLink");
    }

    private void OpenSettings(Slot anchor)
    {
        EnsureWindows();
        flyout?.Close();
        if (settings is null)
        {
            var window = new SettingsWindow(theme, config!, view, log!, () =>
            {
                settings?.Close();
                if (pin) Open(anchor);
                else TogglePin(anchor);
            }, OpenTaskbarSettings, EditDevice, () => PhoneAudioPanel.Create(phone!, audio!, config!, theme, view));
            settings = window;
            window.Closed += (_, _) =>
            {
                if (settings == window) settings = null;
            };
            window.Show();
        }
        settings?.Activate();
    }

    private void RenameDevice(DeviceInfo device)
    {
        view.Select(device);
        OpenAt(device.Slot, tray!.Bounds(device.Slot), device.Slot, renameOnOpen: true);
    }

    private void SaveDeviceAlias(DeviceInfo device, string name)
    {
        ruleStore!.Save(device.StableAliasKey, new Core.Config.UserDeviceRule(name), device.Id);
        UpdateView();
    }

    private void EditDevice(DeviceInfo device)
    {
        EnsureWindows();
        flyout?.Close();
        deviceEditor?.Close();
        var editor = new DeviceEditor(device, ruleStore!, theme, RefreshDevices);
        deviceEditor = editor;
        editor.Closed += (_, _) =>
        {
            if (deviceEditor == editor) deviceEditor = null;
        };
        editor.Show();
        editor.Activate();
    }

    private void Open(Slot slot, Slot? anchor = null) => OpenAt(slot, tray!.Bounds(anchor ?? slot), anchor ?? slot);

    private void OpenAt(Slot slot, Native.Win32.Rect bounds, Slot? anchorSlot = null, bool renameOnOpen = false)
    {
        EnsureWindows();
        flyout?.Close();
        Slot effectiveAnchor = anchorSlot ?? slot;
        var window = new FlyoutWindow(theme, TraySlotManager.Names[slot]);
        flyout = window;
        openFlyoutAnchor = effectiveAnchor;
        window.Closed += (_, _) =>
        {
            if (flyout == window)
            {
                flyout = null;
                openFlyoutAnchor = null;
                lastFlyoutClosed = (effectiveAnchor, Environment.TickCount64);
            }
        };
        Ui.ApplyTheme(window, theme);
        StackPanel body;
        if (pin)
        {
            body = new StackPanel();
            body.Children.Add(Ui.Text("让图标显示在任务栏", 21, true));
            body.Children.Add(Ui.Text("在 Windows 任务栏设置中展开「其他系统托盘图标」，开启全部 TrayLink 开关。每个开关对应一个槽位。"));
            body.Children.Add(Ui.Button("打开任务栏设置", OpenTaskbarSettings));
            body.Children.Add(Ui.Button("完成固定", () => TogglePin(slot)));
        }
        else
        {
            body = DeviceFlyout.Create(slot, view, audio!, usb!, theme, () => TogglePin(slot),
                requested => Open(requested, effectiveAnchor), EditDevice, () => OpenSettings(effectiveAnchor),
                device => MouseFlyout.Build(device, mouse!, theme), SaveDeviceAlias, renameOnOpen);
            if (slot == Slot.Hub)
            {
                body.Children.Insert(1, BluetoothAudioPanel.Create(btManager!, blueCaster!, xiaomiBuds!, moondropBuds!, audio!, theme));
            }
            if (slot == Slot.Audio35mm)
            {
                body.Children.Add(BluetoothAudioPanel.Create(btManager!, blueCaster!, xiaomiBuds!, moondropBuds!, audio!, theme));
                body.Children.Add(PhoneAudioPanel.Create(phone!, audio!, config!, theme, view));
            }
        }
        window.SetBody(body);
        window.ShowAt(bounds);
    }

}
