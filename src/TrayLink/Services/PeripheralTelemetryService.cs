using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using TrayLink.Core.Config;
using TrayLink.Core.Models;
using TrayLink.Native;

namespace TrayLink.Services;

internal sealed record TelemetryReading(int? Battery, bool Offline);

internal sealed partial class PeripheralTelemetryService(SynchronizationContext ui) : IDisposable
{
    private sealed record BatteryRuleFile(BatteryRule[] Rules);
    private sealed record BatteryRule(bool Enabled, string Vid, string Pid, string UsagePage, string Usage,
        string Report, string ResponsePrefix, int BatteryOffset, int? OnlineOffset = null, byte? OnlineValue = null,
        int? ExpectedLength = null);

    private readonly Dictionary<string, TelemetryReading> readings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeviceInfo> tracked = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<BatteryRule> customRules = LoadRules();
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private System.Threading.Timer? timer;
    private bool disposed;
    public event Action? Changed;

    public void Watch(IEnumerable<DeviceInfo> devices)
    {
        if (disposed) return;
        var next = devices.Where(CanPoll).ToDictionary(device => device.Id, StringComparer.Ordinal);
        bool addedNew = false;
        foreach (string removed in tracked.Keys.Except(next.Keys).ToArray())
        {
            tracked.Remove(removed);
            readings.Remove(removed);
        }
        foreach (var (id, device) in next)
        {
            if (!tracked.ContainsKey(id)) addedNew = true;
            tracked[id] = device;
        }
        if (tracked.Count > 0)
        {
            timer ??= new System.Threading.Timer(_ => _ = RefreshAllAsync(), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
            if (addedNew) _ = RefreshAllAsync();
        }
        else
        {
            timer?.Dispose();
            timer = null;
        }
    }

    public DeviceInfo Annotate(DeviceInfo device) =>
        readings.TryGetValue(device.Id, out var reading)
            ? device with { Battery = reading.Offline ? null : reading.Battery ?? device.Battery, Offline = reading.Offline }
            : device;

    private bool CanPoll(DeviceInfo device) =>
        device.UsbInstance is not null && device.Kind is DeviceKind.Audio or DeviceKind.Keyboard or DeviceKind.Gamepad &&
        (IsAtkN9Serial(device) || IsAtkA98Via(device) || MatchRule(device) is not null);

    private static bool IsAtkN9Serial(DeviceInfo device) =>
        string.Equals(device.Driver, "AtkN9Serial", StringComparison.OrdinalIgnoreCase) &&
        device is { Vid: 0x373B, Pid: 0x1204 or 0x11CB };

    private static bool IsAtkA98Via(DeviceInfo device) =>
        string.Equals(device.Driver, "AtkA98Via", StringComparison.OrdinalIgnoreCase) &&
        device is { Vid: 0x373B, Pid: 0x1152 };

    private BatteryRule? MatchRule(DeviceInfo device)
    {
        if (device.Vid is not ushort vid || device.Pid is not ushort pid) return null;
        string vidHex = $"{vid:X4}", pidHex = $"{pid:X4}";
        return customRules.FirstOrDefault(r => r.Enabled &&
            string.Equals(r.Vid, vidHex, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Pid, pidHex, StringComparison.OrdinalIgnoreCase));
    }

    private async Task RefreshAllAsync()
    {
        if (disposed) return;
        DeviceInfo[] snapshot;
        lock (tracked) snapshot = tracked.Values.ToArray();
        if (snapshot.Length == 0) return;

        try
        {
            await gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                bool anyChanged = false;
                foreach (var device in snapshot)
                {
                    if (disposed || lifetime.IsCancellationRequested) return;
                    TelemetryReading? reading = null;
                    if (IsAtkN9Serial(device))
                        reading = await Task.Run(() => PollAtkN9Serial(device), lifetime.Token).ConfigureAwait(false);
                    else if (IsAtkA98Via(device))
                        reading = await PollAtkA98ViaAsync(device).ConfigureAwait(false);
                    else if (MatchRule(device) is { } rule)
                        reading = await PollCustomHidRuleAsync(device, rule).ConfigureAwait(false);

                    if (reading is null) continue;
                    if (!readings.TryGetValue(device.Id, out var prev) || prev != reading)
                    {
                        readings[device.Id] = reading;
                        anyChanged = true;
                    }
                }
                if (anyChanged && !disposed)
                    ui.Post(_ => { if (!disposed) Changed?.Invoke(); }, null);
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Trace.TraceInformation($"外设遥测刷新跳过：{ex.Message}");
        }
    }

    private static TelemetryReading? PollAtkN9Serial(DeviceInfo device)
    {
        string? portName = FindComPortForUsb(device.UsbInstance!, "MI_05");
        if (portName is null) return null;

        using var handle = CreateFile($@"\\.\{portName}", 0xC0000000u, 0, 0, 3, 0, 0);
        if (handle.IsInvalid) return null; // Port busy (e.g. ATK HUB open)

        var dcb = new Dcb { DCBlength = (uint)Marshal.SizeOf<Dcb>() };
        if (!GetCommState(handle, ref dcb)) return null;
        dcb.BaudRate = 9600;
        dcb.ByteSize = 8;
        dcb.Parity = 0;
        dcb.StopBits = 0;
        dcb.Flags = 1; // fBinary = 1
        if (!SetCommState(handle, ref dcb)) return null;

        var timeouts = new CommTimeouts
        {
            ReadIntervalTimeout = 60,
            ReadTotalTimeoutMultiplier = 10,
            ReadTotalTimeoutConstant = 400,
            WriteTotalTimeoutMultiplier = 10,
            WriteTotalTimeoutConstant = 400
        };
        SetCommTimeouts(handle, ref timeouts);

        // 1. Query link/online status: 02 00 04 -> 04 00 04 00 [01=online]
        byte[]? link = ExchangeSerial(handle, [0x02, 0x00, 0x04]);
        if (link is null || link.Length < 5 || link[0] != 0x04 || link[2] != 0x04) return null;
        bool online = link[4] == 0x01;
        if (!online) return new TelemetryReading(null, Offline: true);

        // 2. Query battery percent: 02 00 03 -> 04 00 03 00 [percent]
        byte[]? bat = ExchangeSerial(handle, [0x02, 0x00, 0x03]);
        int? percent = bat is { Length: >= 5 } && bat[0] == 0x04 && bat[2] == 0x03 && bat[4] is >= 1 and <= 100
            ? bat[4] : null;
        return new TelemetryReading(percent, Offline: false);
    }

    private static byte[]? ExchangeSerial(SafeFileHandle handle, byte[] command)
    {
        PurgeComm(handle, 0x000C); // PURGE_TXCLEAR | PURGE_RXCLEAR
        if (!WriteFile(handle, command, (uint)command.Length, out uint written, 0) || written != command.Length)
            return null;
        Thread.Sleep(180);
        byte[] buffer = new byte[64];
        return ReadFile(handle, buffer, (uint)buffer.Length, out uint read, 0) && read >= 5
            ? buffer[..(int)read] : null;
    }

    private static string? FindComPortForUsb(string usbRoot, string interfaceToken)
    {
        foreach (string id in Pnp.PresentIds("USB"))
        {
            if (!id.Contains(interfaceToken, StringComparison.OrdinalIgnoreCase)) continue;
            if (Pnp.CM_Locate_DevNodeW(out uint node, id, 0) != 0) continue;
            if (!UnderRoot(node, usbRoot)) continue;
            string? name = Pnp.Text(node, 13) ?? Pnp.Text(node, 1);
            if (name is not null && ComRegex().Match(name) is { Success: true } match)
                return match.Groups[1].Value;
        }
        return null;
    }

    private static bool UnderRoot(uint node, string usbRoot)
    {
        for (int i = 0; i < 8; i++)
        {
            if (string.Equals(Pnp.Id(node), usbRoot, StringComparison.OrdinalIgnoreCase)) return true;
            if (Pnp.CM_Get_Parent(out node, node, 0) != 0) return false;
        }
        return false;
    }

    private async Task<TelemetryReading?> PollAtkA98ViaAsync(DeviceInfo device)
    {
        var identity = new HidIdentity(device.Vid!.Value, device.Pid!.Value, 0xFF60, 0x0061);
        using var hid = HidTransport.Open(device, identity, 0x00, 0x00, expectedLength: 33);
        if (hid is null) return null;

        byte[]? reply = await hid.ExchangeAsync([0x00, 0x02, 0x96, 0x24],
            data => data.Length >= 5 && data[0] == 0x00 && data[1] == 0x02 && data[2] == 0x96 && data[3] == 0x24,
            lifetime.Token).ConfigureAwait(false);
        if (reply is not null && reply[4] is >= 1 and <= 100)
            return new TelemetryReading(reply[4], Offline: false);

        byte[]? link = await hid.ExchangeAsync([0x00, 0xAA, 0xFD],
            data => data.Length >= 4 && data[0] == 0x00 && data[1] == 0x55 && data[2] == 0xFD,
            lifetime.Token).ConfigureAwait(false);
        return link is not null && link[3] == 0x00 ? new TelemetryReading(null, Offline: true) : null;
    }

    private async Task<TelemetryReading?> PollCustomHidRuleAsync(DeviceInfo device, BatteryRule rule)
    {
        if (!ushort.TryParse(rule.UsagePage, System.Globalization.NumberStyles.HexNumber, null, out ushort page) ||
            !ushort.TryParse(rule.Usage, System.Globalization.NumberStyles.HexNumber, null, out ushort usage))
            return null;
        byte[] report = Convert.FromHexString(rule.Report.Replace(" ", ""));
        byte[] prefix = Convert.FromHexString(rule.ResponsePrefix.Replace(" ", ""));
        if (report.Length < 2 || prefix.Length < 1) return null;

        var identity = new HidIdentity(device.Vid!.Value, device.Pid!.Value, page, usage);
        using var hid = HidTransport.Open(device, identity, prefix[0], report[0], rule.ExpectedLength);
        if (hid is null) return null;

        var reply = await hid.ExchangeAsync(report, data => data.AsSpan().StartsWith(prefix), lifetime.Token).ConfigureAwait(false);
        if (reply is null) return null;
        bool offline = rule.OnlineOffset is int onOff && rule.OnlineValue is byte onVal &&
            onOff >= 0 && onOff < reply.Length && reply[onOff] != onVal;
        int? battery = !offline && rule.BatteryOffset >= 0 && rule.BatteryOffset < reply.Length && reply[rule.BatteryOffset] is >= 1 and <= 100
            ? reply[rule.BatteryOffset] : null;
        return new TelemetryReading(battery, offline);
    }

    private static IReadOnlyList<BatteryRule> LoadRules()
    {
        string path = Path.Combine(UserDeviceRuleStore.AppData, "battery_rules.json");
        if (!File.Exists(path)) return [];
        try
        {
            var data = JsonSerializer.Deserialize<BatteryRuleFile>(File.ReadAllText(path), UserDeviceRuleStore.Json);
            return data?.Rules?.Where(r => r is { Enabled: true }).ToArray() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning($"读取自定义外设电量规则失败：{ex.Message}");
            return [];
        }
    }

    public void Dispose()
    {
        disposed = true;
        timer?.Dispose();
        lifetime.Cancel();
        lifetime.Dispose();
    }

    [GeneratedRegex(@"\((COM\d+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComRegex();

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint DCBlength, BaudRate, Flags;
        public ushort wReserved, XonLim, XoffLim;
        public byte ByteSize, Parity, StopBits;
        public sbyte XonChar, XoffChar, ErrorChar, EofChar, EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommTimeouts
    {
        public uint ReadIntervalTimeout, ReadTotalTimeoutMultiplier, ReadTotalTimeoutConstant,
            WriteTotalTimeoutMultiplier, WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint sec, uint disp, uint flags, nint tmpl);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetCommState(SafeFileHandle handle, ref Dcb dcb);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetCommState(SafeFileHandle handle, ref Dcb dcb);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetCommTimeouts(SafeFileHandle handle, ref CommTimeouts timeouts);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PurgeComm(SafeFileHandle handle, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, uint count, out uint written, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle handle, [Out] byte[] buffer, uint count, out uint read, nint overlapped);
}
