using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TrayLink.Core.Interfaces;
using TrayLink.Core.Models;
using TrayLink.Native;

namespace TrayLink.Drivers;

internal sealed class RapooMouseDriver : IMouseControlProvider, IDisposable
{
    private const byte OutReportId = 0x06, TelemetryReportId = 0x07, FeatureReportId = 0x08;
    private const byte LinkWireless24G = 0xA5, LinkWiredUsb = 0xFF, CmdReadEeprom = 0xA4, CmdWriteEeprom = 0xA5;
    private const int CommandLength = 33, TelemetryLength = 19;
    private const uint ProfileBase = 0x0600;
    private const uint AddrPollingRate = ProfileBase + 640; // 0x0880
    private const uint AddrDpiXList = ProfileBase + 648;    // 0x0888 (14 bytes = 7 x uint16 LE)
    private const uint AddrDpiCurrent = ProfileBase + 664;  // 0x0898 (0..6)
    private const uint AddrDpiYList = ProfileBase + 712;    // 0x08C8 (14 bytes = 7 x uint16 LE)
    private const int MinFreeDpi = 100, MaxFreeDpi = 26000, StepDpi = 50;

    private readonly DeviceInfo device;
    private readonly Func<bool> writesEnabled;
    private readonly Action? onChanged;
    private readonly CancellationToken lifetime;
    private readonly SemaphoreSlim gate = new(1);
    private volatile MouseState? cached;
    private MouseState? lastHardware;
    private string? cachedOutPath, cachedFeatPath, cachedTelemetryPath;
    private int? passiveBattery, passiveDpi, passiveStage;
    private bool passiveOnline = true, passiveCharging;
    private bool disposed;

    public RapooMouseDriver(DeviceInfo device, Func<bool> writesEnabled, CancellationToken lifetime, Action? onChanged = null)
    {
        this.device = device;
        this.writesEnabled = writesEnabled;
        this.lifetime = lifetime;
        this.onChanged = onChanged;
        _ = ListenTelemetryAsync();
    }

    public bool SupportsHardwareDpi => (cached ?? lastHardware)?.Dpi is > 0;
    public MouseState? LatestState => cached;

    public static bool Supports(DeviceInfo device) =>
        string.Equals(device.Driver, "Rapoo", StringComparison.OrdinalIgnoreCase) &&
        device is { Vid: 0x24AE, Pid: 0x1413 or 0x4613, UsbInstance: not null };

    private byte LinkByte => device.Pid == 0x4613 ? LinkWiredUsb : LinkWireless24G;

    public Task<MouseState?> GetStateAsync() => RunAsync<MouseState?>(cached, async () =>
    {
        var (outPath, featPath) = ResolveControlPaths();
        if (outPath is null || featPath is null) return KeepLast();

        using var hOut = CreateFile(outPath, 0xC0000000u, 3u, 0, 3u, 0, 0);
        using var hFeat = CreateFile(featPath, 0xC0000000u, 3u, 0, 3u, 0, 0);
        if (hOut.IsInvalid || hFeat.IsInvalid)
        {
            InvalidatePaths();
            return KeepLast();
        }

        using var fsOut = new FileStream(hOut, FileAccess.ReadWrite, CommandLength, isAsync: false);
        var dpiBlock = await ReadEepromAsync(fsOut, hFeat, AddrDpiXList, 18).ConfigureAwait(false);
        var pollBlock = await ReadEepromAsync(fsOut, hFeat, AddrPollingRate, 1).ConfigureAwait(false);

        int? pollingRate = pollBlock is { Length: >= 1 } ? DecodePollingRate(pollBlock[0]) : lastHardware?.PollingRate;
        if (dpiBlock is { Length: >= 17 })
        {
            int count = Math.Clamp(dpiBlock[14] + 1, 1, 7);
            int cur = Math.Clamp((int)dpiBlock[16], 0, count - 1);
            var stages = new List<int>(count);
            for (int i = 0; i < count; i++)
            {
                int val = dpiBlock[i * 2] | (dpiBlock[i * 2 + 1] << 8);
                if (val is >= 50 and <= 30000) stages.Add(val);
            }
            if (stages.Count > 0)
            {
                int safeCur = Math.Clamp(cur, 0, stages.Count - 1);
                var fresh = new MouseState(
                    stages[safeCur],
                    stages,
                    pollingRate,
                    passiveBattery ?? lastHardware?.Battery,
                    CanWriteDpi: writesEnabled(),
                    Offline: !passiveOnline,
                    MinDpi: MinFreeDpi,
                    MaxDpi: MaxFreeDpi,
                    DpiStep: StepDpi,
                    ActiveStage: safeCur,
                    Charging: passiveOnline && passiveCharging);
                lastHardware = fresh;
                return cached = fresh;
            }
        }

        if (passiveDpi is > 0 && lastHardware is null)
        {
            return cached = new MouseState(
                passiveDpi,
                [passiveDpi.Value],
                pollingRate,
                passiveBattery,
                CanWriteDpi: false,
                Offline: !passiveOnline,
                ActiveStage: passiveStage ?? 0,
                Charging: passiveOnline && passiveCharging);
        }

        return KeepLast();
    });

    public Task<bool> SetDpiStageAsync(int stageIndex) => RunAsync(false, async () =>
    {
        if (!Supports(device) || !writesEnabled()) return false;
        var stages = (cached ?? lastHardware)?.DpiStages;
        if (stages is null || stageIndex < 0 || stageIndex >= stages.Count) return false;

        var (outPath, featPath) = ResolveControlPaths();
        if (outPath is null || featPath is null) return false;

        using var hOut = CreateFile(outPath, 0xC0000000u, 3u, 0, 3u, 0, 0);
        using var hFeat = CreateFile(featPath, 0xC0000000u, 3u, 0, 3u, 0, 0);
        if (hOut.IsInvalid || hFeat.IsInvalid) { InvalidatePaths(); return false; }

        using var fsOut = new FileStream(hOut, FileAccess.ReadWrite, CommandLength, isAsync: false);
        byte idx = (byte)stageIndex;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!await WriteEepromAsync(fsOut, hFeat, AddrDpiCurrent, [idx]).ConfigureAwait(false)) continue;
            await Task.Delay(50, lifetime).ConfigureAwait(false);
            var verify = await ReadEepromAsync(fsOut, hFeat, AddrDpiCurrent, 1).ConfigureAwait(false);
            if (verify is { Length: >= 1 } && verify[0] == idx) return true;
        }
        return false;
    });

    public Task<bool> SetDpiAsync(int dpi) => RunAsync(false, async () =>
    {
        if (!Supports(device) || !writesEnabled()) return false;
        int active = (cached ?? lastHardware)?.ActiveStage ?? -1;
        if (active is < 0 or > 6) return false;

        int target = Math.Clamp((int)Math.Round(dpi / (double)StepDpi) * StepDpi, MinFreeDpi, MaxFreeDpi);
        byte lo = (byte)(target & 0xFF);
        byte hi = (byte)((target >> 8) & 0xFF);
        uint addrX = AddrDpiXList + (uint)(active * 2);
        uint addrY = AddrDpiYList + (uint)(active * 2);

        var (outPath, featPath) = ResolveControlPaths();
        if (outPath is null || featPath is null) return false;

        using var hOut = CreateFile(outPath, 0xC0000000u, 3u, 0, 3u, 0, 0);
        using var hFeat = CreateFile(featPath, 0xC0000000u, 3u, 0, 3u, 0, 0);
        if (hOut.IsInvalid || hFeat.IsInvalid) { InvalidatePaths(); return false; }

        using var fsOut = new FileStream(hOut, FileAccess.ReadWrite, CommandLength, isAsync: false);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool wroteX = await WriteEepromAsync(fsOut, hFeat, addrX, [lo, hi]).ConfigureAwait(false);
            if (!wroteX) continue;
            await Task.Delay(35, lifetime).ConfigureAwait(false);
            await WriteEepromAsync(fsOut, hFeat, addrY, [lo, hi]).ConfigureAwait(false);
            await Task.Delay(50, lifetime).ConfigureAwait(false);
            var verify = await ReadEepromAsync(fsOut, hFeat, addrX, 2).ConfigureAwait(false);
            if (verify is { Length: >= 2 } && verify[0] == lo && verify[1] == hi) return true;
        }
        return false;
    });

    public Task<bool> SetPollingRateAsync(int hz) => Task.FromResult(false);

    private MouseState? KeepLast()
    {
        if (lastHardware is not { } prev) return cached;
        return cached = prev with
        {
            Battery = passiveOnline ? (passiveBattery ?? prev.Battery) : null,
            Charging = passiveOnline && passiveCharging,
            Offline = !passiveOnline,
            CanWriteDpi = passiveOnline && prev.Dpi is > 0 && prev.ActiveStage >= 0 && writesEnabled()
        };
    }

    private async Task ListenTelemetryAsync()
    {
        while (!disposed && !lifetime.IsCancellationRequested)
        {
            try
            {
                string? path = ResolveTelemetryPath();
                if (path is null)
                {
                    await Task.Delay(5000, lifetime).ConfigureAwait(false);
                    continue;
                }
                using var handle = CreateFile(path, 0x80000000u, 3u, 0, 3u, 0x40000000u, 0);
                if (handle.IsInvalid)
                {
                    cachedTelemetryPath = null;
                    await Task.Delay(5000, lifetime).ConfigureAwait(false);
                    continue;
                }
                using var stream = new FileStream(handle, FileAccess.Read, TelemetryLength, isAsync: true);
                byte[] buf = new byte[TelemetryLength];
                while (!disposed && !lifetime.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(buf, lifetime).ConfigureAwait(false);
                    if (read < TelemetryLength || buf[0] != TelemetryReportId) continue;

                    int stage = buf[2];
                    int dpiX = buf[3] | (buf[4] << 8);
                    bool charging = buf[7] == 0x02 || device.Pid == 0x4613;
                    int bat = buf[8];
                    bool connected = device.Pid == 0x4613 || (buf[18] & 0x80) != 0;

                    bool changed = false;
                    if (bat is >= 1 and <= 100 && passiveBattery != bat) { passiveBattery = bat; changed = true; }
                    if (dpiX is >= 50 and <= 30000 && passiveDpi != dpiX) { passiveDpi = dpiX; changed = true; }
                    if (stage is >= 0 and <= 6 && passiveStage != stage) { passiveStage = stage; changed = true; }
                    if (passiveCharging != charging) { passiveCharging = charging; changed = true; }
                    if (passiveOnline != connected) { passiveOnline = connected; changed = true; }

                    if (changed && lastHardware is { } prev)
                    {
                        var updatedStages = prev.DpiStages.ToArray();
                        int active = Math.Clamp(passiveStage ?? prev.ActiveStage, 0, Math.Max(0, updatedStages.Length - 1));
                        int liveDpi = passiveDpi ?? (updatedStages.Length > active ? updatedStages[active] : prev.Dpi ?? 0);
                        if (active < updatedStages.Length && liveDpi > 0) updatedStages[active] = liveDpi;
                        cached = lastHardware = prev with
                        {
                            Dpi = liveDpi > 0 ? liveDpi : prev.Dpi,
                            DpiStages = updatedStages,
                            ActiveStage = active,
                            Battery = passiveOnline ? (passiveBattery ?? prev.Battery) : null,
                            Charging = passiveOnline && passiveCharging,
                            Offline = !passiveOnline,
                            CanWriteDpi = passiveOnline && writesEnabled()
                        };
                        onChanged?.Invoke();
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                cachedTelemetryPath = null;
                Trace.TraceInformation($"雷柏遥测监听重连等待：{ex.Message}");
                try { await Task.Delay(3000, lifetime).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task<byte[]?> ReadEepromAsync(FileStream fsOut, SafeFileHandle hFeat, uint address, byte length)
    {
        byte[] req = new byte[CommandLength];
        req[0] = OutReportId;
        req[1] = LinkByte;
        req[2] = CmdReadEeprom;
        req[3] = length;
        req[4] = (byte)(address & 0xFF);
        req[5] = (byte)((address >> 8) & 0xFF);
        req[6] = (byte)((address >> 16) & 0xFF);
        req[7] = (byte)((address >> 24) & 0xFF);

        fsOut.Write(req, 0, CommandLength);
        fsOut.Flush();
        return await PollFeatureAsync(hFeat, length).ConfigureAwait(false);
    }

    private async Task<bool> WriteEepromAsync(FileStream fsOut, SafeFileHandle hFeat, uint address, byte[] payload)
    {
        if (payload.Length == 0 || payload.Length > 24) return false;
        byte[] req = new byte[CommandLength];
        req[0] = OutReportId;
        req[1] = LinkByte;
        req[2] = CmdWriteEeprom;
        req[3] = (byte)payload.Length;
        req[4] = (byte)(address & 0xFF);
        req[5] = (byte)((address >> 8) & 0xFF);
        req[6] = (byte)((address >> 16) & 0xFF);
        req[7] = (byte)((address >> 24) & 0xFF);
        Array.Copy(payload, 0, req, 8, payload.Length);

        fsOut.Write(req, 0, CommandLength);
        fsOut.Flush();
        return await PollFeatureAsync(hFeat, 0).ConfigureAwait(false) is not null;
    }

    private async Task<byte[]?> PollFeatureAsync(SafeFileHandle hFeat, int expectedLength)
    {
        byte[] feat = new byte[CommandLength];
        for (int tries = 0; tries < 8; tries++)
        {
            await Task.Delay(tries == 0 ? 50 : 65, lifetime).ConfigureAwait(false);
            Array.Clear(feat);
            feat[0] = FeatureReportId;
            if (!HidD_GetFeature(hFeat, feat, CommandLength)) continue;
            if (feat[0] == 0x01)
                return expectedLength == 0 ? [] : feat[4..Math.Min(CommandLength, 4 + expectedLength)];
            if (feat[0] == FeatureReportId && feat[1] == 0x01)
                return expectedLength == 0 ? [] : feat[5..Math.Min(CommandLength, 5 + expectedLength)];
        }
        return null;
    }

    private (string? OutPath, string? FeatPath) ResolveControlPaths()
    {
        if (cachedOutPath is not null && cachedFeatPath is not null)
            return (cachedOutPath, cachedFeatPath);
        RefreshEndpointCache();
        return (cachedOutPath, cachedFeatPath);
    }

    private string? ResolveTelemetryPath()
    {
        if (cachedTelemetryPath is not null) return cachedTelemetryPath;
        RefreshEndpointCache();
        return cachedTelemetryPath;
    }

    private void RefreshEndpointCache()
    {
        foreach (var ep in HidTransport.Enumerate(device))
        {
            if (ep.UsagePage == 0xFF00 && ep.Usage == 0x000E && ep.OutputLength == CommandLength) cachedOutPath = ep.Path;
            if (ep.UsagePage == 0xFF00 && ep.Usage == 0x000F && ep.FeatureLength == CommandLength) cachedFeatPath = ep.Path;
            if (ep.UsagePage == 0xFF00 && ep.Usage == 0x0002 && ep.InputLength == TelemetryLength) cachedTelemetryPath = ep.Path;
        }
    }

    private void InvalidatePaths() => cachedOutPath = cachedFeatPath = null;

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
            InvalidatePaths();
            Trace.TraceInformation($"雷柏鼠标状态查询暂不可用：{ex.Message}");
            return fallback;
        }
    });

    private static int? DecodePollingRate(byte code) => code switch
    {
        0x01 => 1000, 0x02 => 500, 0x04 => 250, 0x08 => 125,
        0x10 => 2000, 0x20 => 4000, 0x40 => 8000, _ => null
    };

    public void Dispose() => disposed = true;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint mode, uint attributes, nint template);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetFeature(SafeFileHandle device, [Out] byte[] buffer, int length);
}
