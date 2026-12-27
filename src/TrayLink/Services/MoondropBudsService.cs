using System.Diagnostics;
using System.Globalization;
using TrayLink.Services.Earbuds;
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
    bool SupportsAnc,
    string? BrandName = null,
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
/// Universal multi-brand Bluetooth earbuds &amp; headphones control engine.
/// Pluggable protocols (Apple AirPods/Beats, Huawei/Honor FreeBuds, OPPO/OnePlus/realme,
/// Samsung Galaxy Buds, Sony WF/WH, Edifier, Moondrop GAIA, FIIL/Bluetrum ABMate,
/// ROSESELSA/Anker Soundcore) running over both BlueCaster Hi-Fi RFCOMM and Windows native RFCOMM.
/// </summary>
internal sealed class MoondropBudsService(SynchronizationContext ui, BlueCasterService blueCaster) : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<byte> rxBuf = new(512);

    private CancellationTokenSource? sessionCts;
    private IEarbudsProtocol? activeProtocol;
    private ProtocolSessionContext protoCtx = new();
    private DataWriter? nativeWriter;
    private long? bcChannelId;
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

    public static bool IsSupportedName(string? name) => EarbudsProtocolRegistry.Match(name) is not null;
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

        var proto = EarbudsProtocolRegistry.Match(bc.ActiveDeviceName);
        if (proto is null)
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
        _ = ConnectBlueCasterAsync(bc.ActiveAddress, bc.ActiveDeviceName ?? proto.DisplayName, proto);
    }

    public void WatchNativeBluetooth(IEnumerable<Core.Models.DeviceInfo> btDevices)
    {
        if (disposed || bcChannelId.HasValue) return;

        Core.Models.DeviceInfo? found = null;
        IEarbudsProtocol? proto = null;
        foreach (var d in btDevices)
        {
            var m = EarbudsProtocolRegistry.Match(d.Name);
            if (m is not null) { found = d; proto = m; break; }
        }
        if (found is null || proto is null)
        {
            if (State.Connected && !bcChannelId.HasValue) _ = DisconnectAsync();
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
        _ = ConnectNativeAsync(addr, mac, found.Name, proto);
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
            activeProtocol = null;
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

    private async Task ConnectBlueCasterAsync(string mac, string name, IEarbudsProtocol proto)
    {
        await gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            sessionCts?.Cancel();
            sessionCts?.Dispose();
            sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var ct = sessionCts.Token;
            _ = Task.Run(() => RunBlueCasterSessionAsync(mac, name, proto, ct), ct);
        }
        finally { gate.Release(); }
    }

    private async Task RunBlueCasterSessionAsync(string mac, string name, IEarbudsProtocol proto, CancellationToken ct)
    {
        try
        {
            await Task.Delay(700, ct).ConfigureAwait(false);
            long? opened = null;
            Guid usedUuid = EarbudsProtocolRegistry.UuidSpp;
            foreach (var uuid in proto.CandidateUuids)
            {
                var (ch, err) = await blueCaster.OpenRfcommAsync(mac, uuid.ToString("D"), ct).ConfigureAwait(false);
                if (ch.HasValue) { opened = ch.Value; usedUuid = uuid; break; }
                Trace.TraceInformation($"{proto.DisplayName} RFCOMM({uuid}) 跳过：{err}");
            }
            if (!opened.HasValue) return;

            bcChannelId = opened.Value;
            activeProtocol = proto;
            protoCtx = ProtocolSessionContext.Create(usedUuid);
            lock (rxBuf) rxBuf.Clear();

            SetState(new MoondropBudsState(
                true, name, mac, null, null, null, null,
                proto.SupportsAncByDefault, proto.DisplayName, null, proto.SupportsLowLatencyByDefault));
            Trace.TraceInformation($"{proto.DisplayName} 控制通道已通过高清蓝牙连接：{name} ({mac}, uuid={usedUuid})");

            foreach (var pkt in proto.BuildInitialQueries())
            {
                await SendRawAsync(pkt, ct).ConfigureAwait(false);
                await Task.Delay(180, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceInformation($"{proto.DisplayName} 高清控制通道结束：{ex.Message}");
        }
    }

    private async Task ConnectNativeAsync(ulong btAddr, string mac, string name, IEarbudsProtocol proto)
    {
        await gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            sessionCts?.Cancel();
            sessionCts?.Dispose();
            sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var ct = sessionCts.Token;
            _ = Task.Run(() => RunNativeSessionAsync(btAddr, mac, name, proto, ct), ct);
        }
        finally { gate.Release(); }
    }

    private async Task RunNativeSessionAsync(ulong btAddr, string mac, string name, IEarbudsProtocol proto, CancellationToken ct)
    {
        StreamSocket? socket = null;
        DataWriter? localWriter = null;
        try
        {
            using var dev = await BluetoothDevice.FromBluetoothAddressAsync(btAddr).AsTask(ct).ConfigureAwait(false);
            if (dev is null) return;

            RfcommDeviceService? chosen = null;
            Guid usedUuid = EarbudsProtocolRegistry.UuidSpp;
            foreach (var guid in proto.CandidateUuids)
            {
                var res = await dev.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(guid), BluetoothCacheMode.Uncached)
                    .AsTask(ct).ConfigureAwait(false);
                if (res.Services.Count > 0) { chosen = res.Services[0]; usedUuid = guid; break; }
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
            activeProtocol = proto;
            protoCtx = ProtocolSessionContext.Create(usedUuid);
            lock (rxBuf) rxBuf.Clear();

            SetState(new MoondropBudsState(
                true, name, mac, null, null, null, null,
                proto.SupportsAncByDefault, proto.DisplayName, null, proto.SupportsLowLatencyByDefault));
            Trace.TraceInformation($"{proto.DisplayName} 原生控制通道已连接：{name} ({mac}, uuid={usedUuid})");

            foreach (var pkt in proto.BuildInitialQueries())
            {
                await SendRawAsync(pkt, ct).ConfigureAwait(false);
                await Task.Delay(180, ct).ConfigureAwait(false);
            }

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
                HandleIncomingBytes(chunk);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceInformation($"{proto.DisplayName} 原生控制通道结束：{ex.Message}");
        }
        finally
        {
            nativeWriter = null;
            localWriter?.Dispose();
            socket?.Dispose();
            if (!ct.IsCancellationRequested && State.Connected && !bcChannelId.HasValue)
            {
                activeProtocol = null;
                SetState(MoondropBudsState.Disconnected);
            }
        }
    }

    private void OnBlueCasterRfcommData(long channelId, byte[] data)
    {
        if (disposed || bcChannelId != channelId || data.Length == 0) return;
        HandleIncomingBytes(data);
    }

    private void OnBlueCasterRfcommClosed(long channelId, string reason)
    {
        if (disposed || bcChannelId != channelId) return;
        bcChannelId = null;
        activeProtocol = null;
        Trace.TraceInformation($"{State.BrandName} 高清控制通道已关闭：{reason}");
        SetState(MoondropBudsState.Disconnected);
    }

    private void HandleIncomingBytes(byte[] chunk)
    {
        var proto = activeProtocol;
        if (proto is null) return;
        MoondropBudsState next;
        lock (rxBuf)
        {
            rxBuf.AddRange(chunk);
            next = proto.ParseIncoming(rxBuf, State, protoCtx);
            if (rxBuf.Count > 1024) rxBuf.Clear();
        }
        if (next != State) SetState(next);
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

    public async Task SetAncAsync(byte mode)
    {
        var proto = activeProtocol;
        if (!State.Connected || proto is null) return;
        try
        {
            var packets = proto.BuildSetAnc(mode, protoCtx).ToArray();
            foreach (var pkt in packets)
            {
                await SendRawAsync(pkt, lifetime.Token).ConfigureAwait(false);
                if (packets.Length > 1) await Task.Delay(120, lifetime.Token).ConfigureAwait(false);
            }
            SetState(State with { AncMode = mode });
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"{proto.DisplayName} 降噪切换失败：{ex.Message}");
        }
    }

    public async Task SetLowLatencyAsync(bool enabled)
    {
        var proto = activeProtocol;
        if (!State.Connected || proto is null) return;
        var pkt = proto.BuildSetLowLatency(enabled, protoCtx);
        if (pkt is null) return;
        try
        {
            await SendRawAsync(pkt, lifetime.Token).ConfigureAwait(false);
            SetState(State with { LowLatency = enabled });
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"{proto.DisplayName} 低延迟切换失败：{ex.Message}");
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
