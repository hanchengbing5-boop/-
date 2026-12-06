using TrayLink.Core.Models;

namespace TrayLink.Services;

internal sealed class DeviceAggregatorService
{
    public IReadOnlyList<DeviceInfo> Merge(IEnumerable<DeviceInfo> usb, IEnumerable<AudioOutput> outputs,
        IEnumerable<DeviceInfo>? bluetooth = null)
    {
        AudioOutput[] active = outputs.ToArray();
        var devices = usb.Concat(bluetooth ?? []).Select(device =>
        {
            if (device.Kind != DeviceKind.Audio || device.Container is null) return device;
            var output = active.Where(item => item.Container == device.Container).MaxBy(item => item.Default);
            return output is null ? device : device with
            {
                Endpoint = output.Id, Volume = output.Volume, Muted = output.Muted, DefaultOutput = output.Default
            };
        });
        var analog = active.SelectMany(output => output.Jacks.Select((jack, index) =>
            new DeviceInfo($"audio:{output.Id}:{index}", output.Name, DeviceKind.Audio, ConnectionType.Analog,
                Jack: jack, Endpoint: output.Id, Volume: output.Volume, Muted: output.Muted,
                DefaultOutput: output.Default, Container: output.Container)));

        var all = devices.Concat(analog).ToArray();
        var dedicated = all.Where(device => device.Slot != Slot.UsbStorageOther).ToArray();
        var dedicatedUsb = dedicated.Select(device => device.UsbInstance).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dedicatedContainers = dedicated.Select(device => device.Container).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return all.Where(device => device.Slot != Slot.UsbStorageOther ||
                !(device.UsbInstance is { } usbId && dedicatedUsb.Contains(usbId) ||
                  device.Container is { } container && dedicatedContainers.Contains(container)))
            .OrderBy(device => device.Slot).ThenBy(device => device.Name).ToArray();
    }
}
