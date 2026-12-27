using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace TrayLink.Services;

internal sealed record XiaomiBudsState(
    bool Connected,
    bool Authenticated,
    bool Connecting,
    string? Transport,
    string? DeviceName,
    string? MacAddress,
    string? Firmware,
    int? LeftBattery,
    int? RightBattery,
    int? CaseBattery,
    bool LeftCharging,
    bool RightCharging,
    bool CaseCharging,
    byte? AncMode,
    byte? AncStrength,
    byte? TransparencyStrength,
    byte? EqPreset,
    bool? WearingDetection,
    bool? DoubleConnection,
    bool? AdaptiveSound,
    bool? AutoAnswer,
    bool? AdaptiveAnc,
    bool? CustomizedAnc,
    byte[]? Gestures,
    string? Error)
{
    public static readonly XiaomiBudsState Disconnected = new(
        false, false, false, null, null, null, null,
        null, null, null, false, false, false,
        null, null, null, null,
        null, null, null, null, null, null, null, null);

    public int? MinBudBattery => (LeftBattery, RightBattery) switch
    {
        (int l, int r) => Math.Min(l, r),
        (int l, null) => l,
        (null, int r) => r,
        _ => CaseBattery
    };

    public bool AnyBudCharging => LeftCharging || RightCharging;

    public string BatterySummary
    {
        get
        {
            var parts = new List<string>(3);
            if (LeftBattery is int l) parts.Add(LeftCharging ? $"左{l}%⚡" : $"左{l}%");
            if (RightBattery is int r) parts.Add(RightCharging ? $"右{r}%⚡" : $"右{r}%");
            if (CaseBattery is int c) parts.Add(CaseCharging ? $"盒{c}%⚡" : $"盒{c}%");
            return string.Join(" · ", parts);
        }
    }
}

internal sealed class XiaomiBudsService : IDisposable
{
    public const string ServiceUuidString = "0000fd2d-0000-1000-8000-00805f9b34fb";
    private static readonly Guid ServiceGuid = Guid.Parse(ServiceUuidString);

    private readonly SynchronizationContext ui;
    private readonly BlueCasterService blueCaster;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim sessionGate = new(1, 1);

    private CancellationTokenSource? sessionCts;
    private Func<byte[], CancellationToken, Task>? sendRaw;
    private byte nextSeq;
    private string? activeMac;
    private long lastAttemptTick;
    private string? lastAttemptKey;
    private bool disposed;

    public XiaomiBudsState State { get; private set; } = XiaomiBudsState.Disconnected;
    public event Action? Changed;

    public XiaomiBudsService(SynchronizationContext ui, BlueCasterService blueCaster)
    {
        this.ui = ui;
        this.blueCaster = blueCaster;
        this.blueCaster.Changed += OnBlueCasterChanged;
    }

    public static bool IsXiaomiBudsName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.Contains("buds", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("redmi", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("xiaomi", StringComparison.OrdinalIgnoreCase));

    public void Start()
    {
        if (disposed) return;
        OnBlueCasterChanged();
    }

    private void OnBlueCasterChanged()
    {
        if (disposed) return;
        var bc = blueCaster.State;
        if (bc.Running && bc.IsStreaming && bc.StreamInfo?.IsLeAudio != true &&
            bc.ActiveAddress is string mac && IsXiaomiBudsName(bc.ActiveDeviceName))
        {
            if (State.Connected || State.Connecting) return;
            if (!CanAttemptAutoConnect($"bc:{mac}")) return;
            _ = ConnectBlueCasterAsync(mac, bc.ActiveDeviceName ?? "Xiaomi Buds");
        }
        else if (State.Transport == "BlueCaster" && (State.Connected || State.Connecting))
        {
            _ = DisconnectAsync();
        }
    }

    public void WatchNativeBluetooth(IEnumerable<Core.Models.DeviceInfo> btDevices)
    {
        if (disposed) return;
        var found = btDevices.FirstOrDefault(d => IsXiaomiBudsName(d.Name));
        if (found is null)
        {
            if (State.Transport == "Windows 蓝牙" && (State.Connected || State.Connecting))
                _ = DisconnectAsync();
            return;
        }
        if (State.Connected || State.Connecting || blueCaster.State.IsStreaming) return;
        if (!TryExtractAddressFromDeviceId(found.Id, out ulong addr)) return;
        if (!CanAttemptAutoConnect($"win:{addr:X12}")) return;
        _ = ConnectNativeAsync(addr, found.Name);
    }

    private bool CanAttemptAutoConnect(string key)
    {
        long now = Environment.TickCount64;
        if (string.Equals(lastAttemptKey, key, StringComparison.OrdinalIgnoreCase) && now - lastAttemptTick < 12_000)
            return false;
        lastAttemptKey = key;
        lastAttemptTick = now;
        return true;
    }

    private static bool TryExtractAddressFromDeviceId(string id, out ulong addr)
    {
        addr = 0;
        string hex = new(id.Where(Uri.IsHexDigit).ToArray());
        return hex.Length >= 12 && ulong.TryParse(hex.AsSpan(hex.Length - 12, 12), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr);
    }

    public Task ConnectBlueCasterAsync(string mac, string name) =>
        StartSessionAsync(mac.ToUpperInvariant(), name, preferBlueCaster: true);

    public Task ConnectNativeAsync(ulong bluetoothAddress, string name) =>
        StartSessionAsync(FormatMac(bluetoothAddress), name, preferBlueCaster: false);

    public async Task DisconnectAsync()
    {
        await sessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            sessionCts?.Cancel();
            sessionCts?.Dispose();
            sessionCts = null;
            sendRaw = null;
            activeMac = null;
            SetState(XiaomiBudsState.Disconnected);
        }
        finally { sessionGate.Release(); }
    }

    private async Task StartSessionAsync(string mac, string name, bool preferBlueCaster)
    {
        if (disposed) return;
        await sessionGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            sessionCts?.Cancel();
            sessionCts?.Dispose();
            sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var ct = sessionCts.Token;
            activeMac = mac;
            nextSeq = 0;

            SetState(XiaomiBudsState.Disconnected with
            {
                Connecting = true,
                DeviceName = name,
                MacAddress = mac,
                Transport = preferBlueCaster ? "BlueCaster" : "Windows 蓝牙"
            });

            _ = Task.Run(() => RunSessionAsync(mac, name, preferBlueCaster, ct), ct);
        }
        finally { sessionGate.Release(); }
    }

    private async Task RunSessionAsync(string mac, string name, bool preferBlueCaster, CancellationToken ct)
    {
        long? bcChannel = null;
        StreamSocket? nativeSocket = null;
        DataWriter? nativeWriter = null;
        var incoming = Channel.CreateUnbounded<byte[]>();

        void OnBcData(long ch, byte[] data)
        {
            if (bcChannel == ch) incoming.Writer.TryWrite(data);
        }
        void OnBcClosed(long ch, string reason)
        {
            if (bcChannel == ch) incoming.Writer.TryComplete(new IOException($"BlueCaster RFCOMM 关闭：{reason}"));
        }

        try
        {
            string transportLabel;
            if (preferBlueCaster && blueCaster.State.Running && blueCaster.State.HasRfcomm)
            {
                // Give newly established A2DP stream 1.5s to settle before opening RFCOMM
                await Task.Delay(1500, ct).ConfigureAwait(false);
                var (ch, err) = await blueCaster.OpenRfcommAsync(mac, ServiceUuidString, ct).ConfigureAwait(false);
                if (ch is long channelId)
                {
                    bcChannel = channelId;
                    transportLabel = "BlueCaster";
                    blueCaster.RfcommDataReceived += OnBcData;
                    blueCaster.RfcommClosed += OnBcClosed;
                    sendRaw = async (bytes, token) =>
                    {
                        string? sendErr = await blueCaster.SendRfcommAsync(channelId, bytes, token).ConfigureAwait(false);
                        if (sendErr is "rfcomm.no_channel" or "rfcomm.timeout")
                            throw new IOException($"BlueCaster 发送失败：{sendErr}");
                    };
                }
                else
                {
                    SetState(State with { Connecting = false, Error = $"BlueCaster 打开通道失败：{err}" });
                    return;
                }
            }
            else
            {
                if (!TryParseMac(mac, out ulong btAddr))
                {
                    SetState(State with { Connecting = false, Error = "蓝牙地址格式无效" });
                    return;
                }
                using var btDev = await BluetoothDevice.FromBluetoothAddressAsync(btAddr).AsTask(ct).ConfigureAwait(false);
                if (btDev is null)
                {
                    SetState(State with { Connecting = false, Error = "未找到蓝牙设备" });
                    return;
                }
                var servicesResult = await btDev.GetRfcommServicesForIdAsync(
                    RfcommServiceId.FromUuid(ServiceGuid), BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
                if (servicesResult.Services.Count == 0)
                {
                    SetState(State with { Connecting = false, Error = "未找到小米控制服务 (0xFD2D)" });
                    return;
                }
                using var svc = servicesResult.Services[0];
                nativeSocket = new StreamSocket();
                await nativeSocket.ConnectAsync(svc.ConnectionHostName, svc.ConnectionServiceName, SocketProtectionLevel.PlainSocket)
                    .AsTask(ct).ConfigureAwait(false);
                nativeWriter = new DataWriter(nativeSocket.OutputStream) { ByteOrder = ByteOrder.BigEndian };
                transportLabel = "Windows 蓝牙";

                var socketCopy = nativeSocket;
                var writerCopy = nativeWriter;
                sendRaw = async (bytes, token) =>
                {
                    writerCopy.WriteBytes(bytes);
                    await writerCopy.StoreAsync().AsTask(token).ConfigureAwait(false);
                };

                _ = Task.Run(async () =>
                {
                    using var reader = new DataReader(socketCopy.InputStream)
                    {
                        ByteOrder = ByteOrder.BigEndian,
                        InputStreamOptions = InputStreamOptions.Partial
                    };
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            uint n = await reader.LoadAsync(1024).AsTask(ct).ConfigureAwait(false);
                            if (n == 0) break;
                            byte[] buf = new byte[n];
                            reader.ReadBytes(buf);
                            incoming.Writer.TryWrite(buf);
                        }
                        incoming.Writer.TryComplete();
                    }
                    catch (Exception ex)
                    {
                        incoming.Writer.TryComplete(ex);
                    }
                }, ct);
            }

            SetState(State with { Connected = true, Connecting = false, Transport = transportLabel, Error = null });

            // ---- SAFER+ mutual authentication handshake ----
            var decoder = new FrameDecoder();
            byte[] challengePayload = new byte[17];
            challengePayload[0] = 0x01;
            RandomNumberGenerator.Fill(challengePayload.AsSpan(1));
            byte[] startFrame = EncodeFrame(0xC4, 0x50, NextSeq(), challengePayload);
            await sendRaw!(startFrame, ct).ConfigureAwait(false);

            bool authenticated = false;
            bool confirmSent = false;
            bool answeredPeer = false;
            var authDeadline = DateTimeOffset.UtcNow.AddSeconds(20);
            var nextRetry = DateTimeOffset.UtcNow.AddSeconds(2);
            byte[]? pendingFrame = startFrame;

            while (!authenticated && !ct.IsCancellationRequested)
            {
                if (DateTimeOffset.UtcNow >= authDeadline)
                    throw new TimeoutException("小米耳机认证超时");

                if (pendingFrame is not null && DateTimeOffset.UtcNow >= nextRetry)
                {
                    await sendRaw!(pendingFrame, ct).ConfigureAwait(false);
                    nextRetry = DateTimeOffset.UtcNow.AddSeconds(confirmSent ? 5 : 2);
                }

                using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tick.CancelAfter(250);
                try
                {
                    if (!await incoming.Reader.WaitToReadAsync(tick.Token).ConfigureAwait(false)) break;
                    while (incoming.Reader.TryRead(out var chunk))
                    {
                        foreach (var msg in decoder.Push(chunk))
                        {
                            if (msg.Opcode == 0x50)
                            {
                                if (msg.Type == 0x04)
                                {
                                    if (!confirmSent)
                                    {
                                        confirmSent = true;
                                        byte[] confirmFrame = EncodeFrame(0xC4, 0x51, NextSeq(), [0x01, 0x00]);
                                        await sendRaw!(confirmFrame, ct).ConfigureAwait(false);
                                        pendingFrame = confirmFrame;
                                        nextRetry = DateTimeOffset.UtcNow.AddSeconds(5);
                                    }
                                }
                                else if (msg.Payload.Length >= 17)
                                {
                                    pendingFrame = null;
                                    byte[] answer = SaferPlus.ComputeResponse(msg.Payload[1..17]);
                                    byte[] reply = new byte[17];
                                    reply[0] = 0x01;
                                    answer.CopyTo(reply, 1);
                                    await sendRaw!(EncodeFrame(0x04, 0x50, msg.Seq, reply), ct).ConfigureAwait(false);
                                    answeredPeer = true;
                                }
                            }
                            else if (msg.Opcode == 0x51)
                            {
                                if (msg.Type == 0x04)
                                {
                                    pendingFrame = null;
                                    if (answeredPeer) authenticated = true;
                                }
                                else
                                {
                                    byte status = msg.Payload.Length > 1 ? msg.Payload[1] : (byte)0;
                                    await sendRaw!(EncodeFrame(0x04, 0x51, msg.Seq, [0x01]), ct).ConfigureAwait(false);
                                    if (status != 0) throw new InvalidOperationException($"耳机拒绝认证 (0x{status:X2})");
                                    authenticated = true;
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }

            if (!authenticated) return;

            SetState(State with { Authenticated = true });
            Trace.TraceInformation($"小米耳机已认证：{name} ({mac}) via {transportLabel}");

            // Query initial state & configs
            await sendRaw!(EncodeFrame(0xC4, 0x02, NextSeq(), [0xFF, 0xFF, 0xFF, 0xFF]), ct).ConfigureAwait(false);
            await sendRaw!(EncodeFrame(0xC4, 0x09, NextSeq(), [0xFF, 0xFF, 0xFF, 0xFF]), ct).ConfigureAwait(false);
            foreach (byte cfgId in new byte[] { 0x07, 0x02, 0x04, 0x29, 0x03, 0x25, 0x3B, 0x0B })
                await sendRaw!(EncodeFrame(0xC4, 0xF3, NextSeq(), [0x00, cfgId]), ct).ConfigureAwait(false);

            // Main read loop
            await foreach (var chunk in incoming.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                foreach (var msg in decoder.Push(chunk))
                    await HandleMessageAsync(msg, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceInformation($"小米耳机连接结束：{ex.Message}");
            if (!ct.IsCancellationRequested)
                SetState(XiaomiBudsState.Disconnected with { Error = ex.Message });
        }
        finally
        {
            blueCaster.RfcommDataReceived -= OnBcData;
            blueCaster.RfcommClosed -= OnBcClosed;
            if (bcChannel is long ch) await blueCaster.CloseRfcommAsync(ch).ConfigureAwait(false);
            nativeWriter?.Dispose();
            nativeSocket?.Dispose();
            sendRaw = null;
            if (!ct.IsCancellationRequested && State.Connected)
                SetState(XiaomiBudsState.Disconnected);
        }
    }

    private async Task HandleMessageAsync(RawMessage msg, CancellationToken ct)
    {
        var s = State;
        switch (msg.Opcode)
        {
            case 0x02: // GET_DEVICE_INFO
                s = DecodeDeviceInfo(msg.Payload, s);
                SetState(s);
                break;
            case 0x09: // GET_DEVICE_RUN_INFO
                s = DecodeRunInfo(msg.Payload, s);
                SetState(s);
                break;
            case 0x0E: // REPORT_STATUS (must ACK)
                s = DecodeReportStatus(msg.Payload, s);
                if (sendRaw is not null)
                    await sendRaw(EncodeFrame(0x04, 0x0E, msg.Seq, []), ct).ConfigureAwait(false);
                SetState(s);
                break;
            case 0xF3: // GET_CONFIG
                s = DecodeConfig(msg.Payload, s);
                SetState(s);
                break;
            case 0xF4: // NOTIFY_CONFIG (must ACK)
                s = DecodeNotifyConfig(msg.Payload, s);
                if (sendRaw is not null)
                    await sendRaw(EncodeFrame(0x04, 0xF4, msg.Seq, []), ct).ConfigureAwait(false);
                SetState(s);
                break;
        }
    }

    // ---- Public control commands ----

    public Task SetAncAsync(byte mode) =>
        SendCommandAsync(EncodeFrame(0xC4, 0x08, NextSeq(), [0x02, 0x04, mode]),
            () => SetState(State with { AncMode = mode }));

    public async Task SetStrengthAsync(byte target, byte mode)
    {
        await SendCommandAsync(EncodeFrame(0xC4, 0xF2, NextSeq(), [0x04, 0x00, 0x0B, target, mode])).ConfigureAwait(false);
        await SendCommandAsync(EncodeFrame(0xC4, 0xF3, NextSeq(), [0x00, 0x0B])).ConfigureAwait(false);
    }

    public async Task SetEqPresetAsync(byte preset)
    {
        await SendCommandAsync(EncodeFrame(0xC4, 0xF2, NextSeq(), [0x03, 0x00, 0x07, preset]),
            () => SetState(State with { EqPreset = preset })).ConfigureAwait(false);
        await SendCommandAsync(EncodeFrame(0xC4, 0xF3, NextSeq(), [0x00, 0x07])).ConfigureAwait(false);
    }

    public async Task SetBoolConfigAsync(byte configId, bool value)
    {
        await SendCommandAsync(EncodeFrame(0xC4, 0xF2, NextSeq(), [0x03, 0x00, configId, value ? (byte)1 : (byte)0])).ConfigureAwait(false);
        await SendCommandAsync(EncodeFrame(0xC4, 0xF3, NextSeq(), [0x00, configId])).ConfigureAwait(false);
    }

    public async Task SetGestureAsync(byte interaction, bool left, byte value)
    {
        byte l = left ? value : (byte)0xFF;
        byte r = left ? (byte)0xFF : value;
        await SendCommandAsync(EncodeFrame(0xC4, 0xF2, NextSeq(), [0x05, 0x00, 0x02, interaction, l, r])).ConfigureAwait(false);
        await SendCommandAsync(EncodeFrame(0xC4, 0xF3, NextSeq(), [0x00, 0x02])).ConfigureAwait(false);
    }

    private async Task SendCommandAsync(byte[] frame, Action? optimistic = null)
    {
        var sender = sendRaw;
        if (sender is null || !State.Authenticated) return;
        try
        {
            await sender(frame, lifetime.Token).ConfigureAwait(false);
            optimistic?.Invoke();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"发送小米耳机指令失败：{ex.Message}");
        }
    }

    // ---- TLV Decoders ----

    private static XiaomiBudsState DecodeDeviceInfo(byte[] payload, XiaomiBudsState s)
    {
        int i = 0;
        while (i + 1 < payload.Length)
        {
            int len = payload[i];
            byte index = payload[i + 1];
            if (index == 0x01 && i + 6 <= payload.Length)
            {
                byte b0 = payload[i + 2], b1 = payload[i + 3];
                s = s with { Firmware = $"{(b0 >> 4) & 0xF}.{b0 & 0xF}.{(b1 >> 4) & 0xF}.{b1 & 0xF}" };
            }
            else if (index == 0x07 && i + 5 <= payload.Length)
            {
                s = ApplyBattery(payload.AsSpan(i + 2, 3), s);
            }
            i += len + 1;
        }
        return s;
    }

    private static XiaomiBudsState DecodeRunInfo(byte[] payload, XiaomiBudsState s)
    {
        int i = 0;
        while (i + 1 < payload.Length)
        {
            int len = payload[i];
            byte index = payload[i + 1];
            if (index == 0x09 && i + 2 < payload.Length) s = s with { AncMode = payload[i + 2] };
            else if (index == 0x0A && i + 2 < payload.Length) s = s with { WearingDetection = payload[i + 2] == 0x00 };
            i += len + 1;
        }
        return s;
    }

    private static XiaomiBudsState DecodeReportStatus(byte[] payload, XiaomiBudsState s)
    {
        int i = 0;
        while (i + 1 < payload.Length)
        {
            int len = payload[i];
            byte index = payload[i + 1];
            if (index == 0x00 && i + 5 <= payload.Length) s = ApplyBattery(payload.AsSpan(i + 2, 3), s);
            else if (index == 0x04 && i + 2 < payload.Length) s = s with { AncMode = payload[i + 2] };
            i += len + 1;
        }
        return s;
    }

    private static XiaomiBudsState DecodeConfig(byte[] payload, XiaomiBudsState s)
    {
        if (payload.Length < 4) return s;
        return payload[2] switch
        {
            0x07 => s with { EqPreset = payload[3] },
            0x04 => s with { DoubleConnection = payload[3] == 1 },
            0x29 => s with { AdaptiveSound = payload[3] == 1 },
            0x03 => s with { AutoAnswer = payload[3] == 1 },
            0x25 => s with { AdaptiveAnc = payload[3] == 1 },
            0x3B => s with { CustomizedAnc = payload[3] == 1 },
            0x0B when payload.Length >= 5 => payload[3] switch
            {
                1 => s with { AncStrength = payload[4] },
                2 => s with { TransparencyStrength = payload[4] },
                _ => s
            },
            0x02 => DecodeGestures(payload, s),
            _ => s
        };
    }

    private static XiaomiBudsState DecodeGestures(byte[] payload, XiaomiBudsState s)
    {
        byte[] g = s.Gestures is { Length: 8 } prev ? (byte[])prev.Clone() : [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        int i = 3;
        while (i + 2 < payload.Length)
        {
            int slot = payload[i] switch { 0x04 => 0, 0x01 => 2, 0x02 => 4, 0x03 => 6, _ => -1 };
            if (slot >= 0)
            {
                g[slot] = payload[i + 1];
                g[slot + 1] = payload[i + 2];
            }
            i += 3;
        }
        return s with { Gestures = g };
    }

    private static XiaomiBudsState DecodeNotifyConfig(byte[] payload, XiaomiBudsState s)
    {
        int i = 0;
        while (i + 2 < payload.Length)
        {
            int len = payload[i];
            byte index = payload[i + 2];
            if (index == 0x0B && i + 4 < payload.Length) s = s with { AncMode = payload[i + 3] };
            i += len + 1;
        }
        return s;
    }

    private static XiaomiBudsState ApplyBattery(ReadOnlySpan<byte> data, XiaomiBudsState s)
    {
        static (int? Pct, bool Charging) Parse(byte v) => v == 0xFF ? (null, false) : (v & 0x7F, (v & 0x80) != 0);
        var (l, lc) = Parse(data[0]);
        var (r, rc) = Parse(data[1]);
        var (c, cc) = Parse(data[2]);
        return s with
        {
            LeftBattery = l, LeftCharging = lc,
            RightBattery = r, RightCharging = rc,
            CaseBattery = c, CaseCharging = cc
        };
    }

    // ---- Framing ----

    private byte NextSeq() => nextSeq++;

    private static byte[] EncodeFrame(byte msgType, byte opcode, byte seq, byte[] payload)
    {
        bool isResponse = (msgType & 0x40) == 0;
        int bodyLen = payload.Length + (isResponse ? 2 : 1);
        var buf = new byte[3 + 1 + 1 + 2 + bodyLen + 1];
        buf[0] = 0xFE; buf[1] = 0xDC; buf[2] = 0xBA;
        buf[3] = msgType;
        buf[4] = opcode;
        buf[5] = (byte)((bodyLen >> 8) & 0xFF);
        buf[6] = (byte)(bodyLen & 0xFF);
        int pos = 7;
        if (isResponse) buf[pos++] = 0x00;
        buf[pos++] = seq;
        payload.CopyTo(buf, pos);
        buf[^1] = 0xEF;
        return buf;
    }

    private readonly record struct RawMessage(byte Type, byte Opcode, byte Seq, byte[] Payload);

    private sealed class FrameDecoder
    {
        private readonly List<byte> buf = new(256);

        public IEnumerable<RawMessage> Push(byte[] chunk)
        {
            buf.AddRange(chunk);
            var list = new List<RawMessage>();
            while (buf.Count >= 8)
            {
                int header = FindHeader();
                if (header < 0)
                {
                    if (buf.Count > 2) buf.RemoveRange(0, buf.Count - 2);
                    break;
                }
                if (header > 0) buf.RemoveRange(0, header);
                if (buf.Count < 8) break;

                byte type = buf[3];
                byte opcode = buf[4];
                int bodyLen = (buf[5] << 8) | buf[6];
                int totalLen = 7 + bodyLen + 1;
                if (bodyLen is < 1 or > 1024)
                {
                    buf.RemoveAt(0);
                    continue;
                }
                if (buf.Count < totalLen) break;
                if (buf[totalLen - 1] != 0xEF)
                {
                    buf.RemoveAt(0);
                    continue;
                }

                bool isResponse = (type & 0x40) == 0;
                int seqIdx = isResponse ? 8 : 7;
                if (seqIdx >= totalLen - 1)
                {
                    buf.RemoveRange(0, totalLen);
                    continue;
                }
                byte seq = buf[seqIdx];
                int payloadStart = seqIdx + 1;
                int payloadLen = (totalLen - 1) - payloadStart;
                byte[] payload = payloadLen > 0 ? buf.GetRange(payloadStart, payloadLen).ToArray() : [];
                list.Add(new RawMessage(type, opcode, seq, payload));
                buf.RemoveRange(0, totalLen);
            }
            return list;
        }

        private int FindHeader()
        {
            for (int i = 0; i <= buf.Count - 3; i++)
                if (buf[i] == 0xFE && buf[i + 1] == 0xDC && buf[i + 2] == 0xBA) return i;
            return -1;
        }
    }

    // ---- SAFER+ Authentication (exact port of Gadgetbridge / XiaomayEarbudsWin) ----

    private static class SaferPlus
    {
        private const uint Pattern = 0x9999;
        private static readonly byte[] Seq = [0x11, 0x22, 0x33, 0x33, 0x22, 0x11, 0x11, 0x22, 0x33, 0x33, 0x22, 0x11, 0x11, 0x22, 0x33, 0x33];
        private static readonly int[,] Coeff =
        {
            {2,1,1,1,4,2,1,1,2,2,4,2,4,4,16,8},
            {2,1,1,1,4,2,1,1,1,1,2,1,2,2,8,4},
            {1,1,4,2,2,2,4,2,16,8,4,4,2,1,1,1},
            {1,1,4,2,1,1,2,1,8,4,2,2,2,1,1,1},
            {16,8,2,2,4,2,4,4,1,1,4,2,1,1,2,1},
            {8,4,1,1,2,1,2,2,1,1,4,2,1,1,2,1},
            {2,2,4,2,4,4,16,8,2,1,1,1,4,2,1,1},
            {1,1,2,1,2,2,8,4,2,1,1,1,4,2,1,1},
            {4,2,4,4,16,8,2,2,1,1,2,1,1,1,4,2},
            {2,1,2,2,8,4,1,1,1,1,2,1,1,1,4,2},
            {4,4,16,8,1,1,2,1,4,2,1,1,4,2,2,2},
            {2,2,8,4,1,1,2,1,4,2,1,1,2,1,1,1},
            {1,1,2,1,1,1,4,2,4,4,16,8,2,2,4,2},
            {1,1,2,1,1,1,4,2,2,2,8,4,1,1,2,1},
            {4,2,1,1,2,1,1,1,4,2,2,2,16,8,4,4},
            {4,2,1,1,2,1,1,1,2,1,1,1,8,4,2,2}
        };

        private static readonly byte[,] Bias = new byte[16, 16];
        private static readonly byte[] ExpTab = new byte[256];
        private static readonly byte[] LogTab = new byte[256];

        static SaferPlus()
        {
            for (int i = 0; i < 16; i++)
                for (int j = 0; j < 16; j++)
                {
                    int exp = 17 * (i + 2) + (j + 1);
                    int inner = PowMod(45, exp, 257);
                    Bias[i, j] = (byte)(PowMod(45, inner, 257) % 256);
                }

            for (int i = 0; i < 256; i++)
                ExpTab[i] = i == 128 ? (byte)0 : (byte)(PowMod(45, i, 257) % 256);

            LogTab[0] = 128;
            for (int i = 0; i < 256; i++)
            {
                int exp = PowMod(45, i, 257);
                if (exp != 256) LogTab[exp] = (byte)i;
            }
        }

        public static byte[] ComputeResponse(byte[] challenge)
        {
            byte[] keyInit = (byte[])challenge.Clone();
            keyInit[15] ^= 6;
            byte[] reg = new byte[17];
            keyInit.CopyTo(reg, 0);
            byte xor = 0;
            for (int i = 0; i < 16; i++) xor ^= keyInit[i];
            reg[16] = xor;

            byte[,] keys = new byte[17, 16];
            for (int i = 0; i < 16; i++) keys[0, i] = keyInit[i];
            for (int k = 1; k < 17; k++)
            {
                for (int i = 0; i < 17; i++)
                    reg[i] = (byte)((reg[i] >> 5) | (reg[i] << 3));
                for (int i = 0; i < 16; i++)
                    keys[k, i] = unchecked((byte)(reg[(k + i) % 17] + Bias[k - 1, i]));
            }

            byte[] c = (byte[])Seq.Clone();
            byte[] copy = new byte[16];
            for (int r = 0; r < 8; r++)
            {
                if (r == 2)
                    for (int i = 0; i < 16; i++) c[i] = XorOrAdd(c[i], Seq[i], i);
                for (int i = 0; i < 16; i++) c[i] = XorOrAdd(c[i], keys[r * 2, i], i);
                for (int i = 0; i < 16; i++) c[i] = PatternBit(i) ? ExpTab[c[i]] : LogTab[c[i]];
                for (int i = 0; i < 16; i++)
                    c[i] = PatternBit(i) ? unchecked((byte)(keys[r * 2 + 1, i] + c[i])) : (byte)(keys[r * 2 + 1, i] ^ c[i]);
                c.CopyTo(copy, 0);
                for (int i = 0; i < 16; i++)
                {
                    int sum = 0;
                    for (int j = 0; j < 16; j++) sum += Coeff[i, j] * (sbyte)copy[j];
                    c[i] = (byte)(sum & 0xFF);
                }
            }
            for (int i = 0; i < 16; i++)
                c[i] = PatternBit(i) ? (byte)(keys[16, i] ^ c[i]) : unchecked((byte)(keys[16, i] + c[i]));
            return c;
        }

        private static bool PatternBit(int i) => (Pattern & (1u << i)) != 0;
        private static byte XorOrAdd(byte a, byte b, int i) => PatternBit(i) ? (byte)(a ^ b) : unchecked((byte)(a + b));
        private static int PowMod(int b, int e, int mod)
        {
            long res = 1, bv = b % mod;
            while (e > 0)
            {
                if ((e & 1) == 1) res = (res * bv) % mod;
                bv = (bv * bv) % mod;
                e >>= 1;
            }
            return (int)res;
        }
    }

    public static string FormatMac(ulong addr) =>
        $"{(addr >> 40) & 0xFF:X2}:{(addr >> 32) & 0xFF:X2}:{(addr >> 24) & 0xFF:X2}:{(addr >> 16) & 0xFF:X2}:{(addr >> 8) & 0xFF:X2}:{addr & 0xFF:X2}";

    public static bool TryParseMac(string mac, out ulong addr)
    {
        addr = 0;
        string[] parts = mac.Trim().Split(':');
        if (parts.Length != 6) return false;
        foreach (string p in parts)
        {
            if (p.Length != 2 || !byte.TryParse(p, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                return false;
            addr = (addr << 8) | b;
        }
        return true;
    }

    private void SetState(XiaomiBudsState next)
    {
        State = next;
        if (!disposed) ui.Post(_ => { if (!disposed) Changed?.Invoke(); }, null);
    }

    public void Dispose()
    {
        disposed = true;
        blueCaster.Changed -= OnBlueCasterChanged;
        sessionCts?.Cancel();
        sessionCts?.Dispose();
        lifetime.Cancel();
        lifetime.Dispose();
        sessionGate.Dispose();
    }
}
