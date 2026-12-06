using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using TrayLink.Core.Interfaces;
using TrayLink.Core.Models;
using TrayLink.Native;

namespace TrayLink.Services;

internal sealed partial class UsbMonitorService(nint hwnd, SynchronizationContext ui) : IDeviceMonitor
{
    private CancellationTokenSource? pending;
    private nint usbNotification, hidNotification;
    public IReadOnlyList<DeviceInfo> Devices { get; private set; } = [];
    public event Action? Changed;

    public void Start()
    {
        usbNotification = Pnp.Register(hwnd, Pnp.UsbInterface);
        hidNotification = Pnp.Register(hwnd, Pnp.HidInterface);
        if (usbNotification == 0 || hidNotification == 0)
            Trace.TraceWarning("USB/HID 接口广播订阅部分失败，继续使用设备树变化广播。");
        Schedule(TimeSpan.Zero);
    }

    public void OnDeviceChange(nint reason)
    {
        if ((int)reason is 7 or 0x8000 or 0x8004) Schedule(TimeSpan.FromMilliseconds(300));
    }

    private void Schedule(TimeSpan delay)
    {
        pending?.Cancel();
        pending?.Dispose();
        pending = new CancellationTokenSource();
        _ = RefreshAsync(delay, pending.Token);
    }

    private async Task RefreshAsync(TimeSpan delay, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            var snapshot = await Task.Run(() => ReadDevices(token), token).ConfigureAwait(false);
            ui.Post(_ =>
            {
                if (token.IsCancellationRequested || Devices.SequenceEqual(snapshot)) return;
                Devices = snapshot;
                Trace.TraceInformation($"USB 外设功能 {snapshot.Length} 项。");
                Changed?.Invoke();
            }, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning($"USB 枚举失败：{ex.Message}");
        }
    }

    private static DeviceInfo[] ReadDevices(CancellationToken token)
    {
        var groups = new Dictionary<string, UsbUnit>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<(string Id, uint Node)>();
        foreach (string id in Pnp.PresentIds())
        {
            token.ThrowIfCancellationRequested();
            if (!IsCandidate(id) || Pnp.CM_Locate_DevNodeW(out uint node, id, 0) != 0) continue;
            candidates.Add((id, node));
            if (!IsPhysicalUsb(id)) continue;
            var identity = VidPid().Match(id);
            ushort vid = ushort.Parse(identity.Groups[1].Value, NumberStyles.HexNumber);
            ushort pid = ushort.Parse(identity.Groups[2].Value, NumberStyles.HexNumber);
            groups[id] = new UsbUnit(node, vid, pid);
        }

        foreach (var (id, node) in candidates)
        {
            token.ThrowIfCancellationRequested();
            uint ancestor = node;
            string ancestorId = id;
            for (int depth = 0; depth < 12; depth++)
            {
                if (groups.TryGetValue(ancestorId, out var unit))
                {
                    unit.Add(id, node);
                    break;
                }
                if (Pnp.CM_Get_Parent(out ancestor, ancestor, 0) != 0) break;
                ancestorId = Pnp.Id(ancestor);
            }
        }

        return groups.SelectMany(pair => pair.Value.ToDevices(pair.Key))
            .OrderBy(device => device.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsCandidate(string id) => id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith(@"USBSTOR\", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith(@"SCSI\", StringComparison.OrdinalIgnoreCase);

    private static bool IsPhysicalUsb(string id) => id.StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase)
        && !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase) && VidPid().IsMatch(id);

    [GeneratedRegex(@"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VidPid();

    private sealed class UsbUnit(uint root, ushort vid, ushort pid)
    {
        private readonly Dictionary<DeviceKind, uint> functions = [];
        private bool hiddenInfrastructure, hasTouchpad;

        public void Add(string id, uint node)
        {
            string? service = Pnp.Text(node, 5);
            if (node == root && (string.Equals(service, "BTHUSB", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(service, "USBHUB3", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(service, "usbhub", StringComparison.OrdinalIgnoreCase)))
                hiddenInfrastructure = true;
            string? deviceClass = Pnp.Text(node, 8);
            bool hid = id.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase);
            string hardware = hid ? $"{Pnp.Text(node, 2)} {Pnp.Text(node, 3)}".ToUpperInvariant() : "";
            hasTouchpad |= hardware.Contains("UP:000D_U:0005", StringComparison.Ordinal);
            DeviceKind kind = deviceClass switch
            {
                "Mouse" => DeviceKind.Mouse,
                "Keyboard" => DeviceKind.Keyboard,
                "DiskDrive" => DeviceKind.Storage,
                _ when hardware.Contains("UP:0001_U:0005") || hardware.Contains("UP:0001_U:0004") ||
                    string.Equals(service, "xusb22", StringComparison.OrdinalIgnoreCase) => DeviceKind.Gamepad,
                _ when string.Equals(service, "usbaudio", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(service, "usbaudio2", StringComparison.OrdinalIgnoreCase) => DeviceKind.Audio,
                _ => DeviceKind.Usb
            };
            if (kind == DeviceKind.Usb && (!hid || functions.ContainsKey(DeviceKind.Usb))) return;
            functions.TryAdd(kind, node);
        }

        public IEnumerable<DeviceInfo> ToDevices(string id)
        {
            if (hiddenInfrastructure) yield break;
            bool integrated = Pnp.IsInLocalMachineContainer(root);
            if (integrated && !functions.ContainsKey(DeviceKind.Storage)) yield break;
            var parts = functions.Where(pair => pair.Key != DeviceKind.Usb &&
                !(integrated && pair.Key != DeviceKind.Storage)).ToArray();
            if (parts.Length == 0)
            {
                if (integrated || hasTouchpad) yield break;
                string? rootDesc = Pnp.BusReportedName(root) ?? Pnp.Text(root, 1);
                if (rootDesc is not null && rootDesc.Contains("Billboard", StringComparison.OrdinalIgnoreCase))
                    yield break;
                parts = [new(DeviceKind.Usb, functions.GetValueOrDefault(DeviceKind.Usb, root))];
            }

            string? product = SpecificName(Pnp.Text(root, 13)) ?? SpecificName(Pnp.BusReportedName(root)) ??
                SpecificName(Pnp.Text(root, 1));
            string? rootManufacturer = Pnp.Text(root, 12);
            string? container = Pnp.Container(root);
            foreach (var (kind, node) in parts)
            {
                string? description = Pnp.Text(node, 1);
                string? interfaceProduct = Pnp.CM_Get_Parent(out uint parent, node, 0) == 0 && node != root
                    ? SpecificName(Pnp.BusReportedName(parent)) : null;
                string name = SpecificName(Pnp.Text(node, 13)) ?? SpecificName(Pnp.BusReportedName(node)) ??
                    SpecificName(description) ?? product ?? interfaceProduct ?? $"{FallbackName(kind)} {vid:X4}:{pid:X4}";
                yield return new DeviceInfo($"usb:{id}:{kind}", name, kind, ConnectionType.Usb,
                    rootManufacturer ?? Pnp.Text(node, 12), vid, pid, id,
                    CanEject: kind == DeviceKind.Storage, Container: container, HardwareName: name);
            }
        }

        private static string? SpecificName(string? name)
        {
            name = name?.Trim();
            if (string.IsNullOrEmpty(name) || name.StartsWith("HID-compliant ", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("符合 HID 标准", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("HID Keyboard Device", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("USB Composite Device", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("USB Input Device", StringComparison.OrdinalIgnoreCase) ||
                name is "HID 键盘设备" or "USB 复合设备" or "USB 输入设备")
                return null;
            return name;
        }

        private static string FallbackName(DeviceKind kind) => kind switch
        {
            DeviceKind.Mouse => "USB 鼠标",
            DeviceKind.Keyboard => "USB 键盘",
            DeviceKind.Gamepad => "USB 手柄",
            DeviceKind.Audio => "USB 音频设备",
            DeviceKind.Storage => "USB 存储设备",
            _ => "USB 设备"
        };
    }

    public async Task<string?> EjectAsync(DeviceInfo device)
    {
        if (!device.CanEject || device.UsbInstance is null || !Devices.Any(item => item.Id == device.Id))
            return "设备已断开或不支持安全弹出。";
        return await Task.Run(() => Pnp.Eject(device.UsbInstance));
    }

    public void Dispose()
    {
        pending?.Cancel();
        pending?.Dispose();
        if (usbNotification != 0) Pnp.UnregisterDeviceNotification(usbNotification);
        if (hidNotification != 0) Pnp.UnregisterDeviceNotification(hidNotification);
    }
}
