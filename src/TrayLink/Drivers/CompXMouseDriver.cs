using System.Diagnostics;
using System.IO;
using TrayLink.Core.Interfaces;
using TrayLink.Core.Models;
using TrayLink.Native;

namespace TrayLink.Drivers;

internal sealed class CompXMouseDriver(DeviceInfo device, Func<bool> writesEnabled, CancellationToken lifetime) : IMouseControlProvider
{
    private const byte ReportId = 0x08, CmdBattery = 0x04, CmdWriteFlash = 0x07, CmdReadFlash = 0x08;
    private const int FrameLength = 17, MinFreeDpi = 200, MaxFreeDpi = 10000, StepDpi = 50;
    private readonly SemaphoreSlim gate = new(1);
    private volatile MouseState? cached;
    private MouseState? lastHardware;

    public bool SupportsHardwareDpi => (cached ?? lastHardware)?.Dpi is > 0;

    public static bool Supports(DeviceInfo device) =>
        string.Equals(device.Driver, "CompX", StringComparison.OrdinalIgnoreCase) &&
        device is { Vid: 0x373B, Pid: 0x10C9, UsbInstance: not null };

    public Task<MouseState?> GetStateAsync() => RunAsync<MouseState?>(cached, async () =>
    {
        using var hid = Open();
        if (hid is null) return cached;

        var batReply = await ExchangeWithRetryAsync(hid, BuildFrame(CmdBattery)).ConfigureAwait(false);
        if (batReply is null) return cached;

        bool online = batReply[5] == 0x02;
        int? battery = online && batReply[6] is >= 1 and <= 100 ? batReply[6] : null;
        bool charging = online && batReply[7] == 0x01;
        if (!online)
            return cached = KeepLast(offline: true) ?? new MouseState(null, [], null, null, Offline: true);

        var head = await ReadFlashAsync(hid, 0x00, 10).ConfigureAwait(false);
        var blk1 = await ReadFlashAsync(hid, 0x0A, 10).ConfigureAwait(false);
        var blk2 = await ReadFlashAsync(hid, 0x14, 10).ConfigureAwait(false);

        int? pollingRate = null;
        int? currentDpi = null;
        int activeIndex = -1;
        var stages = new List<int>();

        if (head is { Length: 10 } && PairValid(head[0], head[1]) && PairValid(head[2], head[3]) && PairValid(head[4], head[5]))
        {
            pollingRate = DecodePollingRate(head[0]);
            int stageCount = Math.Clamp((int)head[2], 1, 8);
            activeIndex = head[4];

            byte[] eeprom = new byte[30];
            head.CopyTo(eeprom, 0);
            blk1?.CopyTo(eeprom, 10);
            blk2?.CopyTo(eeprom, 20);

            int maxReadable = Math.Min(stageCount, 4);
            for (int i = 0; i < maxReadable; i++)
            {
                int off = 0x0C + i * 4;
                if (off + 3 >= eeprom.Length) break;
                if (!QuadValid(eeprom[off], eeprom[off + 1], eeprom[off + 2], eeprom[off + 3])) break;
                int dpi = DecodePaw3311Dpi(eeprom[off], eeprom[off + 2]);
                if (dpi > 0) stages.Add(dpi);
            }

            if (activeIndex >= 0 && activeIndex < stages.Count)
                currentDpi = stages[activeIndex];
            else
                activeIndex = -1;
        }

        if (currentDpi is > 0 && activeIndex >= 0)
        {
            var fresh = new MouseState(
                currentDpi,
                stages,
                pollingRate,
                battery,
                CanWriteDpi: writesEnabled(),
                Offline: false,
                MinDpi: MinFreeDpi,
                MaxDpi: MaxFreeDpi,
                DpiStep: StepDpi,
                ActiveStage: activeIndex,
                Charging: charging);
            lastHardware = fresh;
            return cached = fresh;
        }

        // EEPROM read transiently missed: keep last known DPI stages while updating live battery/online state.
        if (lastHardware is { } prev)
        {
            return cached = prev with
            {
                Battery = battery ?? prev.Battery,
                Charging = charging,
                PollingRate = pollingRate ?? prev.PollingRate,
                CanWriteDpi = prev.Dpi is > 0 && prev.ActiveStage >= 0 && writesEnabled(),
                Offline = false
            };
        }

        return cached = new MouseState(null, [], pollingRate, battery, Offline: false, Charging: charging);
    });

    private MouseState? KeepLast(bool offline)
    {
        if (lastHardware is not { } prev) return cached;
        return cached = prev with
        {
            Offline = offline,
            Battery = offline ? null : prev.Battery,
            CanWriteDpi = !offline && prev.Dpi is > 0 && prev.ActiveStage >= 0 && writesEnabled()
        };
    }

    // Directly updates the currently active DPI stage's value to any free DPI in 200..10000 (step 50).
    public Task<bool> SetDpiAsync(int dpi) => RunAsync(false, async () =>
    {
        if (!Supports(device) || !writesEnabled() || cached is not { Offline: false, CanWriteDpi: true }) return false;
        int active = (cached ?? lastHardware)?.ActiveStage ?? -1;
        if (active is < 0 or > 3) return false;

        int clamped = Math.Clamp(dpi, MinFreeDpi, MaxFreeDpi);
        int count = Math.Clamp((int)Math.Round(clamped / (1600.0 / 38.0)), 1, 256);
        byte raw = (byte)(count - 1);
        byte ext = 0x00;
        byte chk = (byte)((0x55 - raw - raw - ext) & 0xFF);
        ushort addr = (ushort)(0x0C + active * 4);

        using var hid = Open();
        if (hid is null) return false;

        byte[] req = BuildFrame(CmdWriteFlash, 0x00, (byte)(addr >> 8), (byte)(addr & 0xFF), 0x04, raw, raw, ext, chk);
        var reply = await ExchangeWithRetryAsync(hid, req).ConfigureAwait(false);
        if (reply is null) return false;

        await Task.Delay(50, lifetime).ConfigureAwait(false);
        var verify = await ReadFlashAsync(hid, addr, 4).ConfigureAwait(false);
        return verify is { Length: 4 } && verify[0] == raw && verify[1] == raw && QuadValid(verify[0], verify[1], verify[2], verify[3]);
    });

    public Task<bool> SetDpiStageAsync(int stageIndex) => RunAsync(false, async () =>
    {
        if (!Supports(device) || !writesEnabled() || cached is not { Offline: false, CanWriteDpi: true }) return false;
        var stages = (cached ?? lastHardware)?.DpiStages;
        if (stages is null || stageIndex < 0 || stageIndex >= stages.Count) return false;

        using var hid = Open();
        if (hid is null) return false;

        byte idx = (byte)stageIndex;
        byte inv = (byte)((0x55 - idx) & 0xFF);
        byte[] req = BuildFrame(CmdWriteFlash, 0x00, 0x00, 0x04, 0x02, idx, inv);
        var reply = await ExchangeWithRetryAsync(hid, req).ConfigureAwait(false);
        if (reply is null) return false;

        await Task.Delay(50, lifetime).ConfigureAwait(false);
        var verify = await ReadFlashAsync(hid, 0x04, 2).ConfigureAwait(false);
        return verify is { Length: 2 } && verify[0] == idx && PairValid(verify[0], verify[1]);
    });

    public Task<bool> SetPollingRateAsync(int hz) => Task.FromResult(false);

    private HidTransport? Open() => !Supports(device) ? null :
        HidTransport.Open(device, new HidIdentity(0x373B, 0x10C9, 0xFF02, 0x0002),
            ReportId, ReportId, FrameLength);

    private async Task<byte[]?> ReadFlashAsync(HidTransport hid, ushort address, byte length)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await Task.Delay(attempt == 0 ? 50 : 120, lifetime).ConfigureAwait(false);
            byte[] req = BuildFrame(CmdReadFlash, 0x00, (byte)(address >> 8), (byte)(address & 0xFF), length);
            var reply = await ExchangeAsync(hid, req).ConfigureAwait(false);
            if (reply is not null && reply[3] == (byte)(address >> 8) && reply[4] == (byte)(address & 0xFF))
                return reply[6..(6 + length)];
        }
        return null;
    }

    private async Task<byte[]?> ExchangeWithRetryAsync(HidTransport hid, byte[] request)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) await Task.Delay(120, lifetime).ConfigureAwait(false);
            var reply = await ExchangeAsync(hid, request).ConfigureAwait(false);
            if (reply is not null) return reply;
        }
        return null;
    }

    private async Task<byte[]?> ExchangeAsync(HidTransport hid, byte[] request)
    {
        var reply = await hid.ExchangeAsync(request,
            data => data.Length == FrameLength && data[0] == ReportId && data[1] == request[1] && ValidChecksum(data),
            lifetime, timeoutMs: 1000).ConfigureAwait(false);
        return reply;
    }

    private Task<T> RunAsync<T>(T fallback, Func<Task<T>> action) => Task.Run(async () =>
    {
        try
        {
            await gate.WaitAsync(lifetime).ConfigureAwait(false);
            try { return await action().ConfigureAwait(false); }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return fallback; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceInformation($"CompX 鼠标状态查询暂不可用：{ex.Message}");
            return fallback;
        }
    });

    private static byte[] BuildFrame(byte command, params byte[] payload)
    {
        byte[] frame = new byte[FrameLength];
        frame[0] = ReportId;
        frame[1] = command;
        Array.Copy(payload, 0, frame, 2, Math.Min(payload.Length, 14));
        int sum = 0;
        for (int i = 0; i < 16; i++) sum += frame[i];
        frame[16] = (byte)((0x55 - sum) & 0xFF);
        return frame;
    }

    private static bool ValidChecksum(byte[] frame)
    {
        int sum = 0;
        for (int i = 0; i < frame.Length; i++) sum += frame[i];
        return (sum & 0xFF) == 0x55;
    }

    private static bool PairValid(byte value, byte check) => ((value + check) & 0xFF) == 0x55;
    private static bool QuadValid(byte a, byte b, byte c, byte check) => ((a + b + c + check) & 0xFF) == 0x55;

    private static int DecodePaw3311Dpi(byte raw, byte ext)
    {
        int count = raw + ((ext & 0x03) << 8) + 1;
        return (int)(Math.Round(count * (1600.0 / 38.0) / 50.0) * 50);
    }

    private static int? DecodePollingRate(byte code) => code switch
    {
        0x01 => 1000,
        0x02 => 500,
        0x04 => 250,
        0x08 => 125,
        0x10 => 2000,
        0x20 => 4000,
        0x40 => 8000,
        _ => null
    };
}
