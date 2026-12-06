using System.Diagnostics;
using System.IO;
using TrayLink.Core.Interfaces;
using TrayLink.Core.Models;
using TrayLink.Native;

namespace TrayLink.Drivers;

internal sealed class CompXMouseDriver(DeviceInfo device, CancellationToken lifetime) : IMouseControlProvider
{
    private const byte ReportId = 0x08, CmdBattery = 0x04;
    private const int FrameLength = 17;
    private readonly SemaphoreSlim gate = new(1);

    public bool SupportsHardwareDpi => false;

    public static bool Supports(DeviceInfo device) =>
        string.Equals(device.Driver, "CompX", StringComparison.OrdinalIgnoreCase) &&
        device.Vid.HasValue && device.Pid.HasValue && device.UsbInstance is not null;

    public Task<MouseState?> GetStateAsync() => Task.Run(async () =>
    {
        try
        {
            await gate.WaitAsync(lifetime).ConfigureAwait(false);
            try
            {
                var identity = new HidIdentity(device.Vid!.Value, device.Pid!.Value, 0xFF02, 0x0002);
                using var hid = HidTransport.Open(device, identity, ReportId, ReportId, FrameLength);
                if (hid is null) return null;

                byte[] request = new byte[FrameLength];
                request[0] = ReportId;
                request[1] = CmdBattery;
                request[16] = 0x49; // 0x55 - (0x08 + 0x04)

                var reply = await hid.ExchangeAsync(request,
                    data => data.Length == FrameLength && data[0] == ReportId && data[1] == CmdBattery,
                    lifetime).ConfigureAwait(false);
                if (reply is null || !ValidChecksum(reply)) return null;

                bool online = reply[5] == 0x02;
                int? battery = online && reply[6] is >= 1 and <= 100 ? reply[6] : null;
                return new MouseState(null, [], null, battery, Offline: !online);
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceInformation($"CompX 鼠标状态查询暂不可用：{ex.Message}");
            return null;
        }
    });

    public Task<bool> SetDpiAsync(int dpi) => Task.FromResult(false);
    public Task<bool> SetDpiStageAsync(int stageIndex) => Task.FromResult(false);
    public Task<bool> SetPollingRateAsync(int hz) => Task.FromResult(false);

    private static bool ValidChecksum(byte[] frame)
    {
        int sum = 0;
        for (int i = 0; i < frame.Length; i++) sum += frame[i];
        return (sum & 0xFF) == 0x55;
    }
}
