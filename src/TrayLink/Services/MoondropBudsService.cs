using System.Diagnostics;
using System.Globalization;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace TrayLink.Services;

internal enum EarbudsBrand
{
    Unknown,
    Moondrop,   // Qualcomm GAIA v3/v4 (0x001D)
    Fiil,       // Bluetrum ABMate (d52b47bc / 00001101, CMD_ANC_MODE=0x2C)
    Roseselsa,  // RoseLink / Soundcore 08 EE + ABMate 0x30 (0cf12d31 / 00001101)
}

internal sealed record MoondropBudsState(
    bool Connected,
    string? DeviceName,
    string? MacAddress,
    int? LeftBattery,
    int? RightBattery,
    int? CaseBattery,
    byte? AncMode, // 0=关闭, 1=降噪, 2=通透
    bool SupportsAnc,
    EarbudsBrand Brand = EarbudsBrand.Unknown,
    bool? LowLatency = null,
    bool SupportsLowLatency = false)
{
    public static readonly MoondropBudsState Disconnected = new(false, null, null, null, null, null, null, false);

    public string BatterySummary
    {
        get
        {
            if (LeftBattery is int single && RightBattery is null && CaseBattery is null)
                return $"电量 {single}%";
            var parts = new List<string>(3);
            if (LeftBattery is int l) parts.Add($"左{l}%");
            if (RightBattery is int r) parts.Add($"右{r}%");
            if (CaseBattery is int c) parts.Add($"盒{c}%");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Multi-brand earbuds &amp; headphones control engine (pure in-process, supporting both
/// BlueCaster RFCOMM passthrough in Hi-Fi mode and Windows native WinRT RFCOMM):
/// - Moondrop (Space Travel, Robin, Golden Ages): Qualcomm GAIA v3/v4 (0x001D)
/// - FIIL (FIIL Key Max, CC, T series): Bluetrum ABMate (d52b47bc / 00001101, CMD 0x27 / 0x2C / 0x25)
/// - ROSESELSA (CAMBRIAN, Ceramics, Earfree): RoseLink Soundcore (0cf12d31, 08 EE) + ABMate (0x30)
/// </summary>
internal sealed class MoondropBudsService(SynchronizationContext ui, BlueCasterService blueCaster) : IDisposable
{
    private static readonly Guid UuidGaia = Guid.Parse("00001107-d102-11e1-9b23-00025b00a5a5");
    private static readonly Guid UuidSpp = Guid.Parse("00001101-0000-1000-8000-00805f9b34fb");
    private static readonly Guid UuidFiil = Guid.Parse("d52b47bc-2dea-42c4-b26d-20252fceeeb3");
    private static readonly Guid UuidRoseselsa = Guid.Parse("0cf12d31-fac3-4553-bd80-d6832e7b3931");

    private const ushort VendorMoondrop = 0x001D;

    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<byte> rxBuf = new(256);

    private CancellationTokenSource? sessionCts;
    private DataWriter? nativeWriter;
    private long? bcChannelId;
    private byte ancFeature = 32; // Moondrop: Feature 32 (newer) or 8 (older)
    private bool roseselsaUseAbMate; // Auto-switched if ABMate response arrives
    private byte abMateSeq;
    private long lastAttemptTick;
    private string? lastAttemptMac;
    private bool disposed;

    public MoondropBudsState State { get; private set; } = MoondropBudsState.Disconnected;
    public event Action? Changed;

    public void Start()
    {
        if (disposed) return;
        blueCaster.Changed += OnBlueCasterChanged;
        blueCaster.RfcommDataReceived += OnBlueCasterRfcommData;
        blueCaster.RfcommClosed += OnBlueCasterRfcommClosed;
        OnBlueCasterChanged();
    }

    public static EarbudsBrand DetectBrand(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return EarbudsBrand.Unknown;
        if (name.Contains("moondrop", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("space travel", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("水月雨", StringComparison.OrdinalIgnoreCase))
            return EarbudsBrand.Moondrop;

        if (name.Contains("fiil", StringComparison.OrdinalIgnoreCase))
            return EarbudsBrand.Fiil;

        if (name.Contains("roseselsa", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("cambrian", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("ceramics", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("earfree", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("弱水", StringComparison.OrdinalIgnoreCase))
            return EarbudsBrand.Roseselsa;

        return EarbudsBrand.Unknown;
    }

    public static bool IsSupportedName(string? name) => DetectBrand(name) != EarbudsBrand.Unknown;
    public static bool IsMoondropName(string? name) => IsSupportedName(name);

    private void OnBlueCasterChanged()
    {
        if (disposed) return;
        var bc = blueCaster.State;
        if (!bc.Running || !bc.HasRfcomm || !bc.IsStreaming || string.IsNullOrWhiteSpace(bc.ActiveAddress))
        {
            if (bcChannelId.HasValue) _ = DisconnectAsync();
            return;
        }

        var brand = DetectBrand(bc.ActiveDeviceName);
        if (brand == EarbudsBrand.Unknown)
        {
            if (bcChannelId.HasValue) _ = DisconnectAsync();
            return;
        }

        if (State.Connected && string.Equals(State.MacAddress, bc.ActiveAddress, StringComparison.OrdinalIgnoreCase))
            return;

        long now = Environment.TickCount64;
        if (string.Equals(lastAttemptMac, bc.ActiveAddress, StringComparison.OrdinalIgnoreCase) && now - lastAttemptTick < 12_000)
            return;

        lastAttemptMac = bc.ActiveAddress;
        lastAttemptTick = now;
        _ = ConnectBlueCasterAsync(bc.ActiveAddress, bc.ActiveDeviceName ?? brand.ToString(), brand);
    }

    public void WatchNativeBluetooth(IEnumerable<Core.Models.DeviceInfo> btDevices)
    {
        if (disposed) return;
        if (bcChannelId.HasValue) return; // Managed by BlueCaster right now

        var found = btDevices.FirstOrDefault(d => IsSupportedName(d.Name));
        if (found is null)
        {
            if (State.Connected && !bcChannelId.HasValue) _ = DisconnectAsync();
            return;
        }
        if (State.Connected) return;
        if (!TryExtractAddress(found.Id, out ulong addr)) return;

        var brand = DetectBrand(found.Name);
        string mac = XiaomiBudsService.FormatMac(addr);
        long now = Environment.TickCount64;
        if (string.Equals(lastAttemptMac, mac, StringComparison.OrdinalIgnoreCase) && now - lastAttemptTick < 15_000)
            return;
        lastAttemptMac = mac;
        lastAttemptTick = now;
        _ = ConnectNativeAsync(addr, mac, found.Name, brand);
    }

    public async Task DisconnectAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            sessionCts?.Cancel();
            sessionCts?.Dispose();
            sessionCts = null;
            nativeWriter = null;
            if (bcChannelId is long ch)
            {
                bcChannelId = null;
                _ = blueCaster.CloseRfcommAsync(ch);
            }
            lock (rxBuf) rxBuf.Clear();
            SetState(MoondropBudsState.Disconnected);
        }
        finally { gate.Release(); }
    }

    private static Guid[] CandidateUuids(EarbudsBrand brand) => brand switch
    {
        EarbudsBrand.Moondrop => [UuidGaia, UuidSpp],
        EarbudsBrand.Fiil => [UuidFiil, UuidSpp],
        EarbudsBrand.Roseselsa => [UuidRoseselsa, UuidSpp],
        _ => [UuidSpp]
    };

    private async Task ConnectBlueCasterAsync(string mac, string name, EarbudsBrand brand)
    {
        await gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            sessionCts?.Cancel();
            sessionCts?.Dispose();
            sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var ct = sessionCts.Token;
            _ = Task.Run(() => RunBlueCasterSessionAsync(mac, name, brand, ct), ct);
        }
        finally { gate.Release(); }
    }

    private async Task RunBlueCasterSessionAsync(string mac, string name, EarbudsBrand brand, CancellationToken ct)
    {
        try
        {
            await Task.Delay(700, ct).ConfigureAwait(false);
            long? opened = null;
            Guid usedUuid = UuidSpp;
            foreach (var uuid in CandidateUuids(brand))
            {
                var (ch, err) = await blueCaster.OpenRfcommAsync(mac, uuid.ToString("D"), ct).ConfigureAwait(false);
                if (ch.HasValue)
                {
                    opened = ch.Value;
                    usedUuid = uuid;
                    break;
                }
                Trace.TraceInformation($"{brand} RFCOMM({uuid}) 跳过：{err}");
            }
            if (!opened.HasValue) return;

            bcChannelId = opened.Value;
            roseselsaUseAbMate = usedUuid == UuidSpp && brand == EarbudsBrand.Roseselsa;
            lock (rxBuf) rxBuf.Clear();

            bool initialAnc = brand is EarbudsBrand.Fiil or EarbudsBrand.Roseselsa;
            bool initialLl = brand == EarbudsBrand.Fiil;
            SetState(new MoondropBudsState(true, name, mac, null, null, null, null, initialAnc, brand, null, initialLl));
            Trace.TraceInformation($"{brand} 耳机控制通道已通过高清蓝牙连接：{name} ({mac}, uuid={usedUuid})");

            await SendInitialQueriesAsync(brand, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceInformation($"{brand} 高清控制通道连接结束：{ex.Message}");
        }
    }

    private async Task ConnectNativeAsync(ulong btAddr, string mac, string name, EarbudsBrand brand)
    {
        await gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            sessionCts?.Cancel();
            sessionCts?.Dispose();
            sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var ct = sessionCts.Token;
            _ = Task.Run(() => RunNativeSessionAsync(btAddr, mac, name, brand, ct), ct);
        }
        finally { gate.Release(); }
    }

    private async Task RunNativeSessionAsync(ulong btAddr, string mac, string name, EarbudsBrand brand, CancellationToken ct)
    {
        StreamSocket? socket = null;
        DataWriter? localWriter = null;
        try
        {
            using var dev = await BluetoothDevice.FromBluetoothAddressAsync(btAddr).AsTask(ct).ConfigureAwait(false);
            if (dev is null) return;

            RfcommDeviceService? chosen = null;
            Guid usedUuid = UuidSpp;
            foreach (var guid in CandidateUuids(brand))
            {
                var res = await dev.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(guid), BluetoothCacheMode.Uncached)
                    .AsTask(ct).ConfigureAwait(false);
                if (res.Services.Count > 0)
                {
                    chosen = res.Services[0];
                    usedUuid = guid;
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
            nativeWriter = localWriter;
            roseselsaUseAbMate = usedUuid == UuidSpp && brand == EarbudsBrand.Roseselsa;
            lock (rxBuf) rxBuf.Clear();

            bool initialAnc = brand is EarbudsBrand.Fiil or EarbudsBrand.Roseselsa;
            bool initialLl = brand == EarbudsBrand.Fiil;
            SetState(new MoondropBudsState(true, name, mac, null, null, null, null, initialAnc, brand, null, initialLl));
            Trace.TraceInformation($"{brand} 耳机原生控制通道已连接：{name} ({mac}, uuid={usedUuid})");

            await SendInitialQueriesAsync(brand, ct).ConfigureAwait(false);

            using var reader = new DataReader(socket.InputStream)
            {
                ByteOrder = ByteOrder.BigEndian,
                InputStreamOptions = InputStreamOptions.Partial
            };

            while (!ct.IsCancellationRequested)
            {
                uint n = await reader.LoadAsync(512).AsTask(ct).ConfigureAwait(false);
                if (n == 0) break;
                byte[] chunk = new byte[n];
                reader.ReadBytes(chunk);
                HandleIncomingBytes(brand, chunk);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceInformation($"{brand} 原生控制通道结束：{ex.Message}");
        }
        finally
        {
            nativeWriter = null;
            localWriter?.Dispose();
            socket?.Dispose();
            if (!ct.IsCancellationRequested && State.Connected && !bcChannelId.HasValue)
                SetState(MoondropBudsState.Disconnected);
        }
    }

    private void OnBlueCasterRfcommData(long channelId, byte[] data)
    {
        if (disposed || bcChannelId != channelId || data.Length == 0) return;
        HandleIncomingBytes(State.Brand, data);
    }

    private void OnBlueCasterRfcommClosed(long channelId, string reason)
    {
        if (disposed || bcChannelId != channelId) return;
        bcChannelId = null;
        Trace.TraceInformation($"{State.Brand} 高清控制通道已关闭：{reason}");
        SetState(MoondropBudsState.Disconnected);
    }

    private async Task SendRawAsync(byte[] packet, CancellationToken ct)
    {
        if (bcChannelId is long ch)
        {
            await blueCaster.SendRfcommAsync(ch, packet, ct).ConfigureAwait(false);
            return;
        }
        var w = nativeWriter;
        if (w is null) return;
        w.WriteBytes(packet);
        await w.StoreAsync().AsTask(ct).ConfigureAwait(false);
    }

    private async Task SendInitialQueriesAsync(EarbudsBrand brand, CancellationToken ct)
    {
        switch (brand)
        {
            case EarbudsBrand.Moondrop:
                await SendGaiaAsync(32, 3, [], ct).ConfigureAwait(false); // read ANC (feature 32)
                await Task.Delay(180, ct).ConfigureAwait(false);
                await SendGaiaAsync(13, 1, [], ct).ConfigureAwait(false); // read battery (feature 13)
                await Task.Delay(180, ct).ConfigureAwait(false);
                await SendGaiaAsync(8, 3, [], ct).ConfigureAwait(false);  // fallback older ANC (feature 8)
                break;

            case EarbudsBrand.Fiil:
                // Bluetrum ABMate CMD_DEVICE_INFO (0x27): TLV query Power(0x01), ANC(0x0C), WorkMode(0x08)
                await SendAbMateAsync(0x27, [0x01, 0x00, 0x0C, 0x00, 0x08, 0x00], ct).ConfigureAwait(false);
                break;

            case EarbudsBrand.Roseselsa:
                // Query Soundcore state (01 01) + ANC (06 01)
                await SendSoundcoreAsync(0x01, 0x01, [], ct).ConfigureAwait(false);
                await Task.Delay(180, ct).ConfigureAwait(false);
                await SendSoundcoreAsync(0x06, 0x01, [], ct).ConfigureAwait(false);
                await Task.Delay(180, ct).ConfigureAwait(false);
                // Also query ABMate info in case this model uses RoseLink ABMate firmware
                await SendAbMateAsync(0x27, [0x01, 0x00, 0x0C, 0x00], ct).ConfigureAwait(false);
                break;
        }
    }

    public async Task SetAncAsync(byte mode)
    {
        if (!State.Connected) return;
        try
        {
            var ct = lifetime.Token;
            switch (State.Brand)
            {
                case EarbudsBrand.Moondrop:
                    if (ancFeature == 32)
                    {
                        byte wire = mode switch { 0 => 0x00, 1 => 0x04, 2 => 0x02, _ => 0x00 };
                        await SendGaiaAsync(32, 4, [wire], ct).ConfigureAwait(false);
                        SetState(State with { AncMode = mode });
                        await Task.Delay(300, ct).ConfigureAwait(false);
                        await SendGaiaAsync(32, 3, [], ct).ConfigureAwait(false);
                    }
                    else
                    {
                        byte mask = mode switch { 0 => 0x01, 1 => 0x02, 2 => 0x04, _ => 0x01 };
                        await SendGaiaAsync(8, 4, [mask], ct).ConfigureAwait(false);
                        SetState(State with { AncMode = mode });
                    }
                    break;

                case EarbudsBrand.Fiil:
                    // Bluetrum ABMate COMMAND_ANC_MODE = 0x2C: 0=Off, 1=ANC, 2=Transparency
                    await SendAbMateAsync(0x2C, [mode], ct).ConfigureAwait(false);
                    SetState(State with { AncMode = mode });
                    break;

                case EarbudsBrand.Roseselsa:
                    if (roseselsaUseAbMate)
                    {
                        // RoseLink Bluetrum variant: 00 30 01 00 01 <mode>
                        await SendAbMateAsync(0x30, [mode], ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // Soundcore 08 EE 00 00 00 06 81 0E 00 <soundMode> <ancSub> <transSub> <custom> <chk>
                        // Soundcore soundMode: 0x00 = ANC, 0x01 = Transparency, 0x02 = Normal (Off)
                        byte scMode = mode switch { 1 => 0x00, 2 => 0x01, _ => 0x02 };
                        await SendSoundcoreAsync(0x06, 0x81, [scMode, 0x00, 0x00, 0x00], ct).ConfigureAwait(false);
                        // Also send RoseLink ABMate 0x30 as fallback if headset hasn't replied with 09 FF yet
                        await Task.Delay(120, ct).ConfigureAwait(false);
                        await SendAbMateAsync(0x30, [mode], ct).ConfigureAwait(false);
                    }
                    SetState(State with { AncMode = mode });
                    break;
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"{State.Brand} 降噪切换失败：{ex.Message}");
        }
    }

    public async Task SetLowLatencyAsync(bool enabled)
    {
        if (!State.Connected || State.Brand != EarbudsBrand.Fiil) return;
        try
        {
            // Bluetrum ABMate COMMAND_WORK_MODE = 0x25: 0=Normal, 1=Gaming/LowLatency
            await SendAbMateAsync(0x25, [enabled ? (byte)1 : (byte)0], lifetime.Token).ConfigureAwait(false);
            SetState(State with { LowLatency = enabled });
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"{State.Brand} 低延迟切换失败：{ex.Message}");
        }
    }

    private Task SendGaiaAsync(byte feature, byte cmd, byte[] payload, CancellationToken ct)
    {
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
        return SendRawAsync(pkt, ct);
    }

    private Task SendAbMateAsync(byte cmd, byte[] payload, CancellationToken ct)
    {
        byte seq = (byte)(abMateSeq++ & 0x0F);
        byte[] pkt = new byte[5 + payload.Length];
        pkt[0] = seq;
        pkt[1] = cmd;
        pkt[2] = 0x01; // COMMAND_TYPE_REQUEST
        pkt[3] = 0x00; // frag = 0
        pkt[4] = (byte)payload.Length;
        payload.CopyTo(pkt, 5);
        return SendRawAsync(pkt, ct);
    }

    private Task SendSoundcoreAsync(byte group, byte cmd, byte[] body, CancellationToken ct)
    {
        int totalLen = 10 + body.Length; // 5 header + 2 cmd + 2 len(LE) + body + 1 checksum
        byte[] pkt = new byte[totalLen];
        pkt[0] = 0x08;
        pkt[1] = 0xEE;
        pkt[2] = 0x00;
        pkt[3] = 0x00;
        pkt[4] = 0x00;
        pkt[5] = group;
        pkt[6] = cmd;
        pkt[7] = (byte)(totalLen & 0xFF);
        pkt[8] = (byte)((totalLen >> 8) & 0xFF);
        body.CopyTo(pkt, 9);
        int sum = 0;
        for (int i = 0; i < totalLen - 1; i++) sum += pkt[i];
        pkt[totalLen - 1] = (byte)(sum & 0xFF);
        return SendRawAsync(pkt, ct);
    }

    private void HandleIncomingBytes(EarbudsBrand brand, byte[] chunk)
    {
        lock (rxBuf)
        {
            rxBuf.AddRange(chunk);
            if (brand == EarbudsBrand.Moondrop)
            {
                ParseGaiaFrames(rxBuf);
            }
            else if (brand == EarbudsBrand.Fiil)
            {
                ParseAbMateFrames(rxBuf);
            }
            else if (brand == EarbudsBrand.Roseselsa)
            {
                Trace.TraceInformation($"ROSESELSA RX({chunk.Length}B): {BitConverter.ToString(chunk)}");
                if (rxBuf.Count >= 2 && rxBuf[0] == 0x09 && rxBuf[1] == 0xFF)
                {
                    roseselsaUseAbMate = false;
                    ParseSoundcoreFrames(rxBuf);
                }
                else
                {
                    ParseAbMateFrames(rxBuf);
                }
            }
            if (rxBuf.Count > 1024) rxBuf.Clear();
        }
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

    private void ParseAbMateFrames(List<byte> buf)
    {
        while (buf.Count >= 5)
        {
            byte cmd = buf[1];
            byte type = buf[2];
            int len = buf[4];
            if (type is not (0x01 or 0x02 or 0x03) || len > 240)
            {
                buf.RemoveAt(0);
                continue;
            }
            if (buf.Count < 5 + len) return;

            byte[] payload = buf.GetRange(5, len).ToArray();
            buf.RemoveRange(0, 5 + len);

            if (State.Brand == EarbudsBrand.Roseselsa && type is 0x02 or 0x03)
                roseselsaUseAbMate = true;

            if ((cmd == 0x27 && type == 0x02) || (cmd == 0x28 && type == 0x03))
            {
                ParseAbMateTlvs(payload);
            }
        }
    }

    private void ParseAbMateTlvs(byte[] payload)
    {
        var s = State;
        int i = 0;
        while (i + 2 <= payload.Length)
        {
            byte id = payload[i];
            int len = payload[i + 1];
            if (i + 2 + len > payload.Length) break;

            if (id == 0x01 && len >= 1) // INFO_DEVICE_POWER
            {
                int v0 = payload[i + 2] & 0x7F;
                if (len == 1)
                {
                    if (v0 <= 100) s = s with { LeftBattery = v0, RightBattery = null, CaseBattery = null };
                }
                else
                {
                    int v1 = payload[i + 3] & 0x7F;
                    int? l = v0 <= 100 ? v0 : null;
                    int? r = v1 <= 100 ? v1 : null;
                    int? c = len >= 3 && (payload[i + 4] & 0x7F) <= 100 ? (payload[i + 4] & 0x7F) : s.CaseBattery;
                    s = s with { LeftBattery = l, RightBattery = r, CaseBattery = c };
                }
            }
            else if (id == 0x0C && len >= 1) // INFO_ANC_MODE
            {
                byte anc = payload[i + 2];
                if (anc <= 2) s = s with { AncMode = anc, SupportsAnc = true };
            }
            else if (id == 0x08 && len >= 1) // INFO_WORK_MODE (0=Normal, 1=Gaming/LowLatency)
            {
                s = s with { LowLatency = payload[i + 2] != 0, SupportsLowLatency = true };
            }

            i += 2 + len;
        }
        if (s != State) SetState(s);
    }

    private void ParseSoundcoreFrames(List<byte> buf)
    {
        while (buf.Count >= 10)
        {
            int idx = -1;
            for (int k = 0; k + 1 < buf.Count; k++)
            {
                if (buf[k] == 0x09 && buf[k + 1] == 0xFF) { idx = k; break; }
            }
            if (idx < 0) { buf.Clear(); return; }
            if (idx > 0) buf.RemoveRange(0, idx);
            if (buf.Count < 10) return;

            int totalLen = buf[7] | (buf[8] << 8);
            if (totalLen < 10 || totalLen > 512) { buf.RemoveAt(0); continue; }
            if (buf.Count < totalLen) return;

            byte group = buf[5];
            byte cmd = buf[6];
            byte[] body = buf.GetRange(9, totalLen - 10).ToArray();
            buf.RemoveRange(0, totalLen);

            if (group == 0x06 && (cmd == 0x01 || cmd == 0x81) && body.Length >= 1)
            {
                // Soundcore: 0=ANC, 1=Transparency, 2=Normal(Off)
                byte? anc = body[0] switch { 0x00 => 1, 0x01 => 2, 0x02 => 0, _ => null };
                if (anc.HasValue) SetState(State with { AncMode = anc, SupportsAnc = true });
            }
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
        blueCaster.Changed -= OnBlueCasterChanged;
        blueCaster.RfcommDataReceived -= OnBlueCasterRfcommData;
        blueCaster.RfcommClosed -= OnBlueCasterRfcommClosed;
        sessionCts?.Cancel();
        sessionCts?.Dispose();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
