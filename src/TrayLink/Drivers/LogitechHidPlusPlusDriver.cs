using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using TrayLink.Core.Interfaces;
using TrayLink.Core.Models;
using TrayLink.Native;

namespace TrayLink.Drivers;

internal sealed class LogitechHidPlusPlusDriver(DeviceInfo device, Func<bool> writesEnabled, CancellationToken lifetime) : IMouseControlProvider
{
    private static readonly HidIdentity G305 = new(0x046D, 0xC53F, 0xFF00, 0x0002);
    private static readonly HidIdentity G305Short = G305 with { Usage = 1 };
    private const byte DeviceIndex = 1, ShortReport = 0x10, LongReport = 0x11;
    private readonly SemaphoreSlim gate = new(1);
    private volatile MouseState? lastState;
    public bool SupportsHardwareDpi => lastState?.Dpi is > 0;
    public static bool Supports(DeviceInfo info) => info.Driver == "HidPlusPlus" && G305.Matches(info);

    public Task<MouseState?> GetStateAsync() => Run<MouseState?>(null, async (hid, report) =>
    {
        byte adjustable = await Feature(hid, report, 0x2201);
        int? dpi = adjustable == 0 ? null : await ReadDpi(hid, report, adjustable);
        int[] stages = adjustable == 0 || !dpi.HasValue ? [] : await ReadStages(hid, report, adjustable);
        int? battery = await ReadBattery(hid, report);
        byte rates = await Feature(hid, report, 0x8060);
        int? interval = rates == 0 ? null : Parameter(await Exchange(hid, report, rates, 1));
        int[] supported = rates == 0 ? [] : RateOptions(Parameter(await Exchange(hid, report, rates, 0)));
        lastState = new MouseState(dpi, stages, interval is > 0 and <= 8 ? 1000 / interval : null, battery,
            PollingRates: supported, CanWriteDpi: dpi.HasValue && stages.Length > 0 && writesEnabled());
        return lastState;
    });

    public Task<bool> SetDpiAsync(int dpi) => Run(false, async (hid, report) =>
    {
        if (!writesEnabled() || lastState?.DpiStages.Contains(dpi) != true) return false;
        byte feature = await Feature(hid, report, 0x2201);
        if (feature == 0 || !await IsMouse(hid, report)) return false;
        int[] currentStages = await ReadStages(hid, report, feature);
        if (!currentStages.Contains(dpi) || !writesEnabled()) return false;
        var response = await Exchange(hid, report, feature, 3, 0, (byte)(dpi >> 8), (byte)dpi);
        return response is not null && await ReadDpi(hid, report, feature) == dpi;
    });

    public Task<bool> SetDpiStageAsync(int stageIndex)
    {
        var stages = lastState?.DpiStages;
        return stages is not null && stageIndex >= 0 && stageIndex < stages.Count
            ? SetDpiAsync(stages[stageIndex]) : Task.FromResult(false);
    }

    public Task<bool> SetPollingRateAsync(int hz) => Run(false, async (hid, report) =>
    {
        if (!writesEnabled() || hz <= 0 || lastState?.PollingRates?.Contains(hz) != true) return false;
        byte feature = await Feature(hid, report, 0x8060);
        if (feature == 0 || !await IsMouse(hid, report)) return false;
        var options = RateOptions(Parameter(await Exchange(hid, report, feature, 0)));
        if (!options.Contains(hz) || !writesEnabled()) return false;
        int interval = Enumerable.Range(1, 8).First(ms => 1000 / ms == hz);
        return await Exchange(hid, report, feature, 2, (byte)interval) is not null &&
            Parameter(await Exchange(hid, report, feature, 1)) == interval;
    });

    private Task<T> Run<T>(T fallback, Func<HidTransport, byte, Task<T>> operation) => Task.Run(async () =>
    {
        try
        {
            await gate.WaitAsync(lifetime).ConfigureAwait(false);
            try
            {
                if (!Supports(device)) return fallback;
                using (var hid = HidTransport.Open(device, G305, LongReport, LongReport))
                    if (hid is not null) return await operation(hid, LongReport).ConfigureAwait(false);
                using var shortHid = HidTransport.Open(device, G305Short, ShortReport, ShortReport);
                return shortHid is null ? fallback : await operation(shortHid, ShortReport).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceInformation($"HID++ {device.Vid:X4}:{device.Pid:X4} 无法完成请求：{ex.Message}");
            return fallback;
        }
    });

    private async Task<bool> IsMouse(HidTransport hid, byte report)
    {
        byte feature = await Feature(hid, report, 0x0005);
        return feature != 0 && Parameter(await Exchange(hid, report, feature, 2)) == 3;
    }

    private async Task<byte> Feature(HidTransport hid, byte report, int id) =>
        (byte)(Parameter(await Exchange(hid, report, 0, 0, (byte)(id >> 8), (byte)id)) ?? 0);

    private async Task<int?> ReadDpi(HidTransport hid, byte report, byte feature)
    {
        var response = await Exchange(hid, report, feature, 2, 0);
        if (response is not { Length: >= 7 } || response[4] != 0) return null;
        int dpi = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(5));
        return dpi is > 0 and < 0xE000 ? dpi : null;
    }

    private async Task<int[]> ReadStages(HidTransport hid, byte report, byte feature)
    {
        var response = await Exchange(hid, report, feature, 1, 0);
        if (response is not { Length: >= 7 } || response[4] != 0 || response[0] != LongReport) return [];
        List<int> discrete = [];
        int increment = 0;
        for (int offset = 5; offset + 1 < Math.Min(response.Length, 20); offset += 2)
        {
            int entry = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(offset));
            if (entry == 0) break;
            if (entry > 0xE000) increment = entry - 0xE000;
            else if (entry < 0xE000) discrete.Add(entry);
        }
        int[] values = discrete.Distinct().Order().ToArray();
        if (increment <= 0 || values.Length != 2 || (values[1] - values[0]) / increment > 1800) return values;
        return Enumerable.Range(0, ((values[1] - values[0]) / increment) + 1)
            .Select(index => values[0] + index * increment).ToArray();
    }

    private async Task<int?> ReadBattery(HidTransport hid, byte report)
    {
        foreach (int id in new[] { 0x1004, 0x1000 })
        {
            byte feature = await Feature(hid, report, id);
            if (feature == 0) continue;
            int? level = Parameter(await Exchange(hid, report, feature, id == 0x1004 ? 1 : 0));
            if (level is >= 0 and <= 100) return level;
        }
        return null;
    }

    private static int? Parameter(byte[]? response) => response is { Length: >= 5 } ? response[4] : null;
    private static int[] RateOptions(int? mask) => Enumerable.Range(1, 8)
        .Where(ms => ((mask ?? 0) & (1 << (ms - 1))) != 0).Select(ms => 1000 / ms).ToArray();

    private async Task<byte[]?> Exchange(HidTransport hid, byte report, byte feature, int function, params byte[] args)
    {
        byte softwareId = (byte)Random.Shared.Next(1, 16);
        byte command = (byte)((function << 4) | softwareId);
        byte[] query = [report, DeviceIndex, feature, command, .. args];
        var response = await hid.ExchangeAsync(query, packet =>
            packet.Length >= 7 && packet[0] is ShortReport or LongReport && packet[1] == DeviceIndex &&
            (packet[2] == feature && packet[3] == command ||
             packet[2] is 0xFF or 0x8F && packet[3] == feature && packet[4] == command),
            lifetime).ConfigureAwait(false);
        return response is not null && response[2] == feature ? response : null;
    }
}
