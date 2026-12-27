using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Channels;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace TrayLink.Services;

internal sealed record MoondropBudsState(
    bool Connected,
    string? DeviceName,
    string? MacAddress,
    int? LeftBattery,
    int? RightBattery,
    int? CaseBattery,
    byte? AncMode, // 0=关闭, 1=降噪, 2=通透
    bool SupportsAnc)
{
    public static readonly MoondropBudsState Disconnected = new(false, null, null, null, null, null, null, false);

    public string BatterySummary
    {
        get
        {
            var parts = new List<string>(3);
            if (LeftBattery is int l) parts.Add($"左{l}%");
            if (RightBattery is int r) parts.Add($"右{r}%");
            if (CaseBattery is int c) parts.Add($"盒{c}%");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Moondrop earbuds (Space Travel, Robin, Golden Ages, etc.) control over
/// Qualcomm GAIA v3 / SPP (vendor 0x001D): noise control (Off / ANC / Transparency)
/// and split battery readout. Pure in-process over Windows native RFCOMM.
/// </summary>
internal sealed class MoondropBudsService(SynchronizationContext ui) : IDisposable
{
    private static readonly Guid[] CandidateServices =
    [
        Guid.Parse("00001107-d102-11e1-9b23-00025b00a5a5"), // Qualcomm GAIA
        Guid.Parse("00001101-0000-1000-8000-00805f9b34fb"), // Serial Port Profile
    ];

    private const ushort VendorMoondrop = 0x001D;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim gate = new(1, 1);

    private CancellationTokenSource? sessionCts;
    private DataWriter? writer;
    private byte ancFeature = 32; // Feature 32 (newer) or 8 (older)
    private long lastAttemptTick;
    private string? lastAttemptMac;
    private bool disposed;

    public MoondropBudsState State { get; private set; } = MoondropBudsState.Disconnected;
    public event Action? Changed;

    public static bool IsMoondropName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.Contains("moondrop", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("space travel", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("水月雨", StringComparison.OrdinalIgnoreCase));

    public void WatchNativeBluetooth(IEnumerable<Core.Models.DeviceInfo> btDevices)
    {
        if (disposed) return;
        var found = btDevices.FirstOrDefault(d => IsMoondropName(d.Name));
        if (found is null)
        {
            if (State.Connected) _ = DisconnectAsync();
            return;
        }
        if (State.Connected) return;
        if (!TryExtractAddress(found.Id, out ulong addr)) return;
        string mac = XiaomiBudsService.FormatMac(addr);
        long now = Environment.TickCount64;
        if (string.Equals(lastAttemptMac, mac, StringComparison.OrdinalIgnoreCase) && now - lastAttemptTick < 15_000)
            return;
        lastAttemptMac = mac;
        lastAttemptTick = now;
        _ = ConnectAsync(addr, mac, found.Name);
    }

    public async Task DisconnectAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            sessionCts?.Cancel();
            sessionCts?.Dispose();
            sessionCts = null;
            writer = null;
            SetState(MoondropBudsState.Disconnected);
        }
        finally { gate.Release(); }
    }

    private async Task ConnectAsync(ulong btAddr, string mac, string name)
    {
        await gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            sessionCts?.Cancel();
            sessionCts?.Dispose();
            sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var ct = sessionCts.Token;
            _ = Task.Run(() => RunSessionAsync(btAddr, mac, name, ct), ct);
        }
        finally { gate.Release(); }
    }

    private async Task RunSessionAsync(ulong btAddr, string mac, string name, CancellationToken ct)
    {
        StreamSocket? socket = null;
        DataWriter? localWriter = null;
        try
        {
            using var dev = await BluetoothDevice.FromBluetoothAddressAsync(btAddr).AsTask(ct).ConfigureAwait(false);
            if (dev is null) return;

            RfcommDeviceService? chosen = null;
            foreach (var guid in CandidateServices)
            {
                var res = await dev.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(guid), BluetoothCacheMode.Uncached)
                    .AsTask(ct).ConfigureAwait(false);
                if (res.Services.Count > 0)
                {
                    chosen = res.Services[0];
                    break;
                }
            }
            if (chosen is null) return;

            using (chosen)
            {
                socket = new StreamSocket();
                await socket.ConnectAsync(chosen.ConnectionHostName, chosen.ConnectionServiceName, SocketProtectionLevel.PlainSocket)
                    .AsTask(ct).ConfigureAwait(false);
            }

            localWriter = new DataWriter(socket.OutputStream) { ByteOrder = ByteOrder.BigEndian };
            writer = localWriter;
            SetState(new MoondropBudsState(true, name, mac, null, null, null, null, false));
            Trace.TraceInformation($"水月雨耳机控制通道已连接：{name} ({mac})");

            // Query feature 32 ANC mode & feature 13 batteries
            await SendGaiaAsync(32, 3, [], ct).ConfigureAwait(false); // read ANC (feature 32)
            await Task.Delay(200, ct).ConfigureAwait(false);
            await SendGaiaAsync(13, 1, [], ct).ConfigureAwait(false); // read battery (feature 13)
            await Task.Delay(200, ct).ConfigureAwait(false);
            await SendGaiaAsync(8, 3, [], ct).ConfigureAwait(false);  // fallback older ANC (feature 8)

            using var reader = new DataReader(socket.InputStream)
            {
                ByteOrder = ByteOrder.BigEndian,
                InputStreamOptions = InputStreamOptions.Partial
            };
            var rxBuf = new List<byte>(256);

            while (!ct.IsCancellationRequested)
            {
                uint n = await reader.LoadAsync(512).AsTask(ct).ConfigureAwait(false);
                if (n == 0) break;
                byte[] chunk = new byte[n];
                reader.ReadBytes(chunk);
                rxBuf.AddRange(chunk);
                ParseGaiaFrames(rxBuf);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceInformation($"水月雨耳机连接结束：{ex.Message}");
        }
        finally
        {
            writer = null;
            localWriter?.Dispose();
            socket?.Dispose();
            if (!ct.IsCancellationRequested && State.Connected)
                SetState(MoondropBudsState.Disconnected);
        }
    }

    public async Task SetAncAsync(byte mode)
    {
        if (!State.Connected || writer is null) return;
        try
        {
            if (ancFeature == 32)
            {
                byte wire = mode switch { 0 => 0x00, 1 => 0x04, 2 => 0x02, _ => 0x00 };
                await SendGaiaAsync(32, 4, [wire], lifetime.Token).ConfigureAwait(false);
                SetState(State with { AncMode = mode });
                await Task.Delay(300, lifetime.Token).ConfigureAwait(false);
                await SendGaiaAsync(32, 3, [], lifetime.Token).ConfigureAwait(false);
            }
            else
            {
                byte mask = mode switch { 0 => 0x01, 1 => 0x02, 2 => 0x04, _ => 0x01 };
                await SendGaiaAsync(8, 4, [mask], lifetime.Token).ConfigureAwait(false);
                SetState(State with { AncMode = mode });
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"水月雨降噪切换失败：{ex.Message}");
        }
    }

    private async Task SendGaiaAsync(byte feature, byte cmd, byte[] payload, CancellationToken ct)
    {
        var w = writer;
        if (w is null) return;
        // GAIA v4 packet: FF | 04 | flags(00) | len | vendor(00 1D) | cmdWord(feature<<9 | type<<7 | cmd) | payload
        ushort cmdWord = (ushort)(((feature & 0x7F) << 9) | (cmd & 0x7F));
        byte[] pkt = new byte[8 + payload.Length];
        pkt[0] = 0xFF;
        pkt[1] = 0x04;
        pkt[2] = 0x00;
        pkt[3] = (byte)payload.Length;
        pkt[4] = (byte)(VendorMoondrop >> 8);
        pkt[5] = (byte)(VendorMoondrop & 0xFF);
        pkt[6] = (byte)(cmdWord >> 8);
        pkt[7] = (byte)(cmdWord & 0xFF);
        payload.CopyTo(pkt, 8);
        w.WriteBytes(pkt);
        await w.StoreAsync().AsTask(ct).ConfigureAwait(false);
    }

    private void ParseGaiaFrames(List<byte> buf)
    {
        while (buf.Count >= 8)
        {
            int idx = buf.IndexOf(0xFF);
            if (idx < 0) { buf.Clear(); return; }
            if (idx > 0) buf.RemoveRange(0, idx);
            if (buf.Count < 8) return;

            byte ver = buf[1];
            if (ver is not (0x03 or 0x04)) { buf.RemoveAt(0); continue; }
            byte flags = buf[2];
            int len = buf[3];
            int extra = (flags & 0x01) != 0 ? 1 : 0;
            int total = 8 + len + extra;
            if (buf.Count < total) return;

            ushort vendor = (ushort)((buf[4] << 8) | buf[5]);
            ushort cmdWord = (ushort)((buf[6] << 8) | buf[7]);
            byte feature = (byte)((cmdWord >> 9) & 0x7F);
            byte type = (byte)((cmdWord >> 7) & 0x03); // 2 = answer
            byte cmd = (byte)(cmdWord & 0x7F);

            if (vendor == VendorMoondrop && type == 2 && len > 0)
            {
                byte[] payload = buf.GetRange(8, len).ToArray();
                HandleGaiaAnswer(feature, cmd, payload);
            }
            buf.RemoveRange(0, total);
        }
    }

    private void HandleGaiaAnswer(byte feature, byte cmd, byte[] payload)
    {
        if (feature == 32 && cmd == 3 && payload.Length >= 1)
        {
            ancFeature = 32;
            byte? mode = payload[0] switch { 0x00 => 0, 0x01 or 0x03 or 0x04 => 1, 0x02 => 2, _ => null };
            if (mode.HasValue) SetState(State with { AncMode = mode, SupportsAnc = true });
        }
        else if (feature == 8 && cmd == 3 && payload.Length >= 1 && !State.SupportsAnc)
        {
            ancFeature = 8;
            byte? mode = payload[0] switch { 0x00 => 0, 0x01 => 1, 0x02 => 2, _ => null };
            if (mode.HasValue) SetState(State with { AncMode = mode, SupportsAnc = true });
        }
        else if (feature == 13 && cmd == 1 && payload.Length >= 2)
        {
            var s = State;
            for (int i = 0; i + 1 < payload.Length; i += 2)
            {
                byte id = payload[i], pct = payload[i + 1];
                int? val = pct <= 100 ? pct : null;
                if (id == 1) s = s with { LeftBattery = val };
                else if (id == 2) s = s with { RightBattery = val };
                else if (id == 3) s = s with { CaseBattery = val };
            }
            SetState(s);
        }
    }

    private static bool TryExtractAddress(string id, out ulong addr)
    {
        addr = 0;
        string hex = new(id.Where(Uri.IsHexDigit).ToArray());
        return hex.Length >= 12 && ulong.TryParse(hex.AsSpan(hex.Length - 12, 12), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr);
    }

    private void SetState(MoondropBudsState next)
    {
        State = next;
        if (!disposed) ui.Post(_ => { if (!disposed) Changed?.Invoke(); }, null);
    }

    public void Dispose()
    {
        disposed = true;
        sessionCts?.Cancel();
        sessionCts?.Dispose();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
