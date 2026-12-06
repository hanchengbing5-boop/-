using TrayLink.Core.Models;

namespace TrayLink.Services;

internal sealed class DeviceAggregatorService
{
    public IReadOnlyList<DeviceInfo> Merge(IEnumerable<DeviceInfo> usb, IEnumerable<AudioOutput> outputs,
        IEnumerable<DeviceInfo>? bluetooth = null)
    {
        AudioOutput[] active = outputs.ToArray();
        var mergedEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usbDevices = usb.ToArray();
        var receiverContainers = usbDevices.Where(device => device.Connection == ConnectionType.Wireless24G)
            .Select(device => device.Container).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wireless = (bluetooth ?? []).Where(device => device.Container is null || !receiverContainers.Contains(device.Container));
        var devices = usbDevices.Concat(wireless).Select(device =>
        {
            if (device.Kind != DeviceKind.Audio || device.Container is null) return device;
            var output = active.Where(item => item.Container == device.Container).MaxBy(item => item.Default);
            if (output is null) return device;
            mergedEndpoints.Add(output.Id);
            return device with
            {
                Endpoint = output.Id, Volume = output.Volume, Muted = output.Muted, DefaultOutput = output.Default,
                Jack = device.Jack ?? output.Jacks.FirstOrDefault()
            };
        }).ToArray();
        var analog = active.Where(output => !mergedEndpoints.Contains(output.Id))
            .SelectMany(output => output.Jacks.Select((jack, index) =>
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
            .OrderBy(device => device.Slot)
            .ThenByDescending(device => device.Driver is not null)
            .ThenBy(device => device.Name).ToArray();
    }
}
