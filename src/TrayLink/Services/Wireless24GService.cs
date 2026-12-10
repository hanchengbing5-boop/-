using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using TrayLink.Core.Config;
using TrayLink.Core.Models;

namespace TrayLink.Services;

internal sealed class Wireless24GService(UserDeviceRuleStore rules)
{
    private sealed record Fingerprint(string Vid, string Pid, string Name, ConnectionType Connection, DeviceKind? Kind, string? Driver, bool HideKeyboardInterface = false, bool HideMouseInterface = false, DeviceKind? OnlyKind = null);
    private sealed record Catalog(Fingerprint[] Fingerprints);
    private readonly Dictionary<(ushort Vid, ushort Pid), Fingerprint> fingerprints = Load();

    public IEnumerable<DeviceInfo> Classify(IEnumerable<DeviceInfo> devices)
    {
        foreach (var group in devices.GroupBy(device => device.UsbInstance ?? device.Id, StringComparer.OrdinalIgnoreCase))
        {
            var first = group.First();
            if (rules.FindAny(first.StableUsbKey, group.Key) is { Kind: DeviceKind kind } rule && first.UsbInstance is not null)
            {
                var device = group.FirstOrDefault(item => item.Kind == kind) ?? first;
                var fingerprint = Lookup(device);
                yield return device with { Name = rule.Name, Kind = kind, Connection = ConnectionType.Wireless24G,
                    Driver = fingerprint?.Driver };
                continue;
            }

            var known = Lookup(first);
            if ((known?.OnlyKind ?? NamedKeyboard(group)) is { } primary)
            {
                var device = group.FirstOrDefault(item => item.Kind == primary) ?? first;
                yield return device with
                {
                    Kind = primary, Name = known?.Name ?? device.Name,
                    Connection = known?.Connection ?? device.Connection, Driver = known?.Driver
                };
                continue;
            }

            bool hasDedicatedDevice = group.Any(item => item.Slot != Slot.UsbStorageOther);
            bool hasMouse = group.Any(item => item.Kind == DeviceKind.Mouse);
            bool hasKeyboard = group.Any(item => item.Kind == DeviceKind.Keyboard);
            foreach (var device in group)
            {
                if (hasDedicatedDevice && device.Kind == DeviceKind.Usb) continue;
                var fingerprint = Lookup(device);
                if (fingerprint?.HideKeyboardInterface == true && hasMouse && device.Kind == DeviceKind.Keyboard) continue;
                if (fingerprint?.HideMouseInterface == true && hasKeyboard && device.Kind == DeviceKind.Mouse) continue;
                if (fingerprint is null)
                {
                    yield return device;
                    continue;
                }
                yield return device with
                {
                    Connection = fingerprint.Connection,
                    Kind = device.Kind == DeviceKind.Usb ? fingerprint.Kind ?? device.Kind : device.Kind,
                    Name = fingerprint.Name, Driver = fingerprint.Driver
                };
            }
        }
    }

    private static DeviceKind? NamedKeyboard(IEnumerable<DeviceInfo> functions)
    {
        var keyboard = functions.FirstOrDefault(device => device.Kind == DeviceKind.Keyboard);
        var name = keyboard?.HardwareName ?? keyboard?.Name;
        return name is not null && !name.StartsWith("USB 键盘 ", StringComparison.Ordinal) &&
            (name.Contains("keyboard", StringComparison.OrdinalIgnoreCase) || name.Contains("键盘", StringComparison.Ordinal))
            ? DeviceKind.Keyboard : null;
    }

    private Fingerprint? Lookup(DeviceInfo device) => device.Vid is ushort vid && device.Pid is ushort pid
        ? fingerprints.GetValueOrDefault((vid, pid)) : null;

    private static Dictionary<(ushort, ushort), Fingerprint> Load()
    {
        var result = new Dictionary<(ushort, ushort), Fingerprint>();
        try
        {
            string file = Path.Combine(AppContext.BaseDirectory, "Assets", "devices.json");
            var catalog = JsonSerializer.Deserialize<Catalog>(File.ReadAllText(file), UserDeviceRuleStore.Json);
            foreach (var fingerprint in catalog?.Fingerprints ?? [])
            {
                if (fingerprint is null || fingerprint.Connection is not (ConnectionType.Wireless24G or ConnectionType.Usb) ||
                    string.IsNullOrWhiteSpace(fingerprint.Name) || (fingerprint.Kind == DeviceKind.Hub || fingerprint.OnlyKind == DeviceKind.Hub)) continue;
                if (ushort.TryParse(fingerprint.Vid, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort vid) &&
                    ushort.TryParse(fingerprint.Pid, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort pid))
                    result.TryAdd((vid, pid), fingerprint);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning($"2.4G 指纹库读取失败：{ex.Message}");
        }
        return result;
    }
}
