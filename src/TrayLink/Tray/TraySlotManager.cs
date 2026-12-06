using System.Runtime.InteropServices;
using TrayLink.Core.Models;
using TrayLink.Native;
using TrayLink.Services;

namespace TrayLink.Tray;

internal sealed class TraySlotManager(nint window, ThemeService theme) : IDisposable
{
    internal static readonly IReadOnlyDictionary<Slot, string> Names = new Dictionary<Slot, string>
    {
        [Slot.Hub] = "TrayLink 总览", [Slot.Mouse] = "鼠标", [Slot.Audio35mm] = "耳机与音箱",
        [Slot.KeyboardGamepad] = "键盘与手柄", [Slot.BluetoothOther] = "其他蓝牙设备",
        [Slot.UsbStorageOther] = "USB 存储与其他 USB"
    };

    private static readonly Guid[] SlotIds =
    [
        new("61831cea-7e9a-4363-b339-9bf25c962060"), new("61831cea-7e9a-4363-b339-9bf25c962061"),
        new("61831cea-7e9a-4363-b339-9bf25c962062"), new("61831cea-7e9a-4363-b339-9bf25c962063"),
        new("61831cea-7e9a-4363-b339-9bf25c962064"), new("61831cea-7e9a-4363-b339-9bf25c962065")
    ];

    private static readonly DeviceKind[] PreviewKinds =
        [DeviceKind.Hub, DeviceKind.Mouse, DeviceKind.Audio, DeviceKind.Keyboard, DeviceKind.Bluetooth, DeviceKind.Usb];
    private static readonly ConnectionType[] PreviewConnections =
        [ConnectionType.None, ConnectionType.Wireless24G, ConnectionType.Analog, ConnectionType.Usb, ConnectionType.Bluetooth, ConnectionType.Usb];

    private sealed record SlotVisual(DeviceKind Kind, ConnectionType Connection, int? Battery, string Tip, int Pixels, bool Light, bool Offline);
    private readonly Dictionary<Slot, (SlotVisual Visual, nint Icon)> active = [];
    private readonly HashSet<string> lowBatteryNotified = new(StringComparer.OrdinalIgnoreCase);
    private readonly DynamicIconRenderer renderer = new();
    private int? cachedPixels;

    public void InvalidateDpi() => cachedPixels = null;

    public void Update(IReadOnlyDictionary<Slot, DeviceInfo> selected, IReadOnlyCollection<Slot> disabled, bool pin, bool alwaysHub)
    {
        bool hasDevices = selected.Keys.Any(slot => !disabled.Contains(slot));
        foreach (var slot in Names.Keys)
        {
            selected.TryGetValue(slot, out var device);
            bool show = pin || (slot == Slot.Hub ? alwaysHub || !hasDevices : device is not null && !disabled.Contains(slot));
            if (!show)
            {
                Remove(slot);
                continue;
            }

            int index = (int)slot;
            var visual = new SlotVisual(pin || device is null ? PreviewKinds[index] : device.Kind,
                pin || device is null ? PreviewConnections[index] : device.Connection,
                pin ? null : device?.Battery,
                pin ? $"TrayLink 固定引导 · {index} · {Names[slot]}" : device?.Details ?? Names[slot],
                GetPixels(slot), theme.Light, !pin && device?.Offline == true);
            if (active.TryGetValue(slot, out var previous) && previous.Visual == visual) continue;


            var data = Data(slot);
            data.Tip = visual.Tip;
            if (visual.Tip.Length > 127)
            {
                int length = char.IsHighSurrogate(visual.Tip[125]) ? 125 : 126;
                data.Tip = visual.Tip[..length] + "…";
            }
            data.Flags |= 0x04 | 0x80;
            if (previous.Visual is { } old && old with { Tip = visual.Tip } == visual)
            {
                if (Win32.Notify(1, ref data)) active[slot] = (visual, previous.Icon);
                continue;
            }

            nint icon = renderer.Create(visual.Kind, visual.Connection, visual.Battery, theme.Light ? System.Drawing.Color.FromArgb(31, 31, 31) : System.Drawing.Color.White, visual.Pixels, visual.Offline);
            data.Icon = icon;
            data.Flags |= 0x01 | 0x02;
            data.Callback = Win32.TrayMessage;
            bool added = previous.Icon == 0;
            bool ok = Win32.Notify(added ? 0u : 1u, ref data);
            if (!ok && added)
            {
                var stale = Data(slot);
                Win32.Notify(2, ref stale);
                ok = Win32.Notify(0, ref data);
            }
            if (!ok)
            {
                System.Diagnostics.Trace.TraceWarning($"托盘槽位 {slot} {(added ? "添加" : "更新")}失败。");
                Win32.DestroyIcon(icon);
                continue;
            }

            if (added)
            {
                data.Version = 4;
                if (!Win32.Notify(4, ref data))
                {
                    Win32.Notify(2, ref data);
                    Win32.DestroyIcon(icon);
                    continue;
                }
            }
            else
            {
                Win32.DestroyIcon(previous.Icon);
            }
            active[slot] = (visual, icon);
            if (!pin && device is not null) CheckLowBattery(slot, device);
        }
    }

    private void CheckLowBattery(Slot slot, DeviceInfo device)
    {
        if (device.Offline || device.Charging || device.Battery is not int level) return;
        if (level >= 25)
        {
            lowBatteryNotified.Remove(device.Id);
            return;
        }
        if (level > 15 || !lowBatteryNotified.Add(device.Id)) return;
        var data = Data(slot);
        data.Flags |= 0x10; // NIF_INFO
        data.Title = "外设低电量提醒";
        data.Info = $"{device.Name} 当前电量仅剩 {level}%，请及时充电。";
        data.InfoFlags = 0x02; // NIIF_WARNING
        Win32.Notify(1, ref data);
    }

    public Slot? HitTest(int x, int y)
    {
        foreach (var slot in active.Keys)
        {
            if (TryBounds(slot, out var rect) && x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom)
                return slot;
        }
        return null;
    }

    public Win32.Rect Bounds(Slot slot)
    {
        if (TryBounds(slot, out var rect)) return rect;
        Win32.GetCursorPos(out var point);
        return new Win32.Rect { Left = point.X, Right = point.X + 1, Top = point.Y, Bottom = point.Y + 1 };
    }

    private bool TryBounds(Slot slot, out Win32.Rect rect)
    {
        var id = new Win32.IconIdentifier
        {
            Size = (uint)Marshal.SizeOf<Win32.IconIdentifier>(), Window = window,
            Id = (uint)slot, Guid = SlotIds[(int)slot]
        };
        return Win32.Shell_NotifyIconGetRect(ref id, out rect) == 0 && rect.Width > 0 && rect.Height > 0;
    }

    private int GetPixels(Slot slot)
    {
        if (cachedPixels is int cached) return cached;
        uint dpi = Win32.GetDpiForWindow(Win32.FindWindow("Shell_TrayWnd", null));
        if (TryBounds(slot, out var rect) &&
            Win32.GetDpiForMonitor(Win32.MonitorFromRect(ref rect, 2), 0, out uint monitorDpi, out _) == 0)
            dpi = monitorDpi;
        int pixels = Math.Max(16, Win32.GetSystemMetricsForDpi(49, dpi > 0 ? dpi : 96));
        cachedPixels = pixels;
        return pixels;
    }

    public int OpenMenu(Slot slot, IReadOnlyList<(string Label, uint Flags)> items)
    {
        nint menu = Win32.CreatePopupMenu();
        if (menu == 0) return -1;
        var rect = Bounds(slot);
        Win32.GetCursorPos(out var cursor);
        bool onIcon = cursor.X >= rect.Left && cursor.X < rect.Right && cursor.Y >= rect.Top && cursor.Y < rect.Bottom;
        try
        {
            for (int i = 0; i < items.Count; i++)
                Win32.AppendMenu(menu, items[i].Flags, (uint)i + 1, items[i].Label.Replace("&", "&&"));
            Win32.SetForegroundWindow(window);
            return (int)Win32.TrackPopupMenu(menu, 0x0102, onIcon ? cursor.X : rect.X,
                onIcon ? cursor.Y : rect.Y, 0, window, 0) - 1;
        }
        finally
        {
            Win32.PostMessage(window, 0, 0, 0);
            Win32.DestroyMenu(menu);
        }
    }

    public void ResetAfterExplorerRestart()
    {
        cachedPixels = null;
        foreach (var current in active.Values) Win32.DestroyIcon(current.Icon);
        active.Clear();
    }

    private Win32.NotifyIcon Data(Slot slot) => new()
    {
        Size = (uint)Marshal.SizeOf<Win32.NotifyIcon>(), Window = window, Id = (uint)slot,
        Flags = 0x20, Guid = SlotIds[(int)slot], Tip = "", Info = "", Title = ""
    };

    private void Remove(Slot slot)
    {
        if (!active.Remove(slot, out var current)) return;
        var data = Data(slot);
        Win32.Notify(2, ref data);
        Win32.DestroyIcon(current.Icon);
    }

    public void Dispose()
    {
        foreach (var slot in active.Keys.ToArray()) Remove(slot);
    }
}
