using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace TrayLink.Services;

internal sealed record BlueCasterProfile(string Name, string DeviceAddress, string DeviceName, string Codec, string Quality);
internal sealed record BlueCasterDevice(string Address, string Name, bool LeAudio, string[] Codecs, bool Saved = true, int? Rssi = null);
internal sealed record BlueCasterAdapter(string InstanceId, string DisplayName, string DeviceName, string DriverService, bool IsWinUsb);
internal sealed record BlueCasterStreamInfo(string Codec, int BitrateKbps, int SampleRate, int Bits, bool IsLeAudio);

internal sealed record BlueCasterState(
    bool Running,
    string? ServerVersion,
    bool HasRfcomm,
    bool Scanning,
    string StreamState,
    string? ActiveProfile,
    string? ActiveAddress,
    string? ActiveDeviceName,
    BlueCasterStreamInfo? StreamInfo,
    int? Volume,
    int? Battery,
    IReadOnlyList<BlueCasterProfile> Profiles,
    IReadOnlyList<BlueCasterDevice> Devices,
    IReadOnlyList<BlueCasterAdapter> Adapters)
{
    public static readonly BlueCasterState Offline = new(
        false, null, false, false, "idle", null, null, null, null, null, null, [], [], []);

    public bool IsStreaming => string.Equals(StreamState, "streaming", StringComparison.OrdinalIgnoreCase);

    public string CodecSummary => StreamInfo is null
        ? ""
        : StreamInfo.Bits > 0
            ? $"{StreamInfo.Codec} · {StreamInfo.BitrateKbps} kbps · {StreamInfo.SampleRate / 1000.0:0.#} kHz / {StreamInfo.Bits}-bit"
            : $"{StreamInfo.Codec} · {StreamInfo.BitrateKbps} kbps";

    public string ShortCodec => StreamInfo is null
        ? ""
        : $"{StreamInfo.Codec} · {StreamInfo.BitrateKbps}k";
}

internal sealed class BlueCasterService(SynchronizationContext ui) : IDisposable
{
    private const int MaxFrameBytes = 4 * 1024 * 1024;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<(JsonElement? Result, string? ErrorCode)>> pending = new();
    private readonly string? userSid = ResolveCurrentUserSid();

    private NamedPipeClientStream? pipe;
    private Process? managedProcess;
    private string? lastCustomMac, lastCustomName;
    private long nextRequestId = 1;
    private bool managedCore;
    private bool disposed;

    public BlueCasterState State { get; private set; } = BlueCasterState.Offline;
    public event Action? Changed;
    public event Action<long, byte[]>? RfcommDataReceived;
    public event Action<long, string>? RfcommClosed;

    public void Start()
    {
        if (disposed) return;
        _ = Task.Run(() => ConnectionLoopAsync(lifetime.Token));
    }

    public static string? FindExecutable(string fileName)
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "BlueCaster", fileName),
            Path.Combine(@"D:\chatgg\BlueCaster\BlueCaster-3.1.9", fileName),
            Path.Combine(@"D:\chatgg\BlueCaster", fileName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlueCaster", fileName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BlueCaster", fileName),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    public bool LaunchCoreSilently()
    {
        string? exe = FindExecutable("bluecaster-core.exe");
        if (exe is null) return false;
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // Classic-rear instance mode: zero tray icon, zero child agent, auto-exits when parent PID ends
            psi.Environment["BLUECASTER_INSTANCE"] = "classic-rear";
            psi.Environment["BLUECASTER_CLASSIC_PARENT"] = Environment.ProcessId.ToString();
            var proc = Process.Start(psi);
            managedProcess = proc;
            managedCore = proc is not null;
            if (proc is not null)
            {
                _ = Task.Run(async () =>
                {
                    // Rapid sweep during startup before icon stabilizes
                    for (int i = 0; i < 20 && !disposed && !proc.HasExited; i++)
                    {
                        SuppressAllBlueCasterTrayIcons();
                        await Task.Delay(200).ConfigureAwait(false);
                    }
                    // Periodic watchdog: catch any tray icon re-added on connect/reconnect/explorer restart
                    while (!disposed && !proc.HasExited)
                    {
                        SuppressAllBlueCasterTrayIcons();
                        await Task.Delay(2000).ConfigureAwait(false);
                    }
                });
            }
            return managedCore;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"启动内置 Hi-Fi 引擎失败：{ex.Message}");
            return false;
        }
    }

    public static bool OpenBlueCasterUi()
    {
        string? exe = FindExecutable("bluecaster.exe");
        if (exe is null) return false;
        try
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"打开 BlueCaster 窗口失败：{ex.Message}");
            return false;
        }
    }

    public Task<bool> StartStreamAsync(string profileName) =>
        SendBoolRequestAsync("stream.start", new { profile = profileName });

    public Task<bool> StartCustomStreamAsync(string mac, string? deviceName, string codec, string quality = "hq")
    {
        lastCustomMac = mac.ToUpperInvariant();
        lastCustomName = deviceName;
        return SendBoolRequestAsync("stream.start_custom", new
        {
            device = mac,
            device_name = deviceName,
            codec,
            quality,
            source = "loopback"
        });
    }

    public Task<bool> StopStreamAsync() =>
        SendBoolRequestAsync("stream.stop", null);

    public Task<bool> ScanDevicesAsync(int seconds = 10) =>
        SendBoolRequestAsync("device.scan", new { seconds = Math.Clamp(seconds, 3, 60) });

    public Task<bool> AssignWinUsbAsync(string instanceId) =>
        SendBoolRequestAsync("adapter.assign_winusb", new { instance_id = instanceId });

    public Task<bool> RestoreDriverAsync(string instanceId) =>
        SendBoolRequestAsync("adapter.restore_driver", new { instance_id = instanceId });

    public Task<bool> SetVolumeAsync(int volume0To127) =>
        SendBoolRequestAsync("stream.set_volume", new { volume = Math.Clamp(volume0To127, 0, 127) });

    public Task<bool> StepVolumeAsync(int delta) =>
        SendBoolRequestAsync("stream.volume_step", new { delta = Math.Clamp(delta, -127, 127) });

    public async Task<(long? ChannelId, string? ErrorCode)> OpenRfcommAsync(string address, string uuid, CancellationToken ct)
    {
        var (result, err) = await SendRequestAsync("rfcomm.open", new { address, uuid }, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
        if (err is not null || result is null) return (null, err ?? "ipc.failed");
        if (result.Value.TryGetProperty("channel_id", out var ch) && ch.TryGetInt64(out long id))
            return (id, null);
        return (null, "rfcomm.missing_channel_id");
    }

    public async Task<string?> SendRfcommAsync(long channelId, byte[] data, CancellationToken ct)
    {
        var (_, err) = await SendRequestAsync("rfcomm.send", new
        {
            channel_id = channelId,
            data = Convert.ToBase64String(data)
        }, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        return err;
    }

    public async Task CloseRfcommAsync(long channelId)
    {
        try
        {
            await SendRequestAsync("rfcomm.close", new { channel_id = channelId }, TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task<bool> SendBoolRequestAsync(string method, object? parameters)
    {
        var (_, err) = await SendRequestAsync(method, parameters, TimeSpan.FromSeconds(10), lifetime.Token).ConfigureAwait(false);
        return err is null;
    }

    private async Task<(JsonElement? Result, string? ErrorCode)> SendRequestAsync(string method, object? parameters, TimeSpan timeout, CancellationToken ct)
    {
        var current = pipe;
        if (current is null || !current.IsConnected) return (null, "ipc.offline");

        long id = Interlocked.Increment(ref nextRequestId);
        var tcs = new TaskCompletionSource<(JsonElement?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;

        try
        {
            object payload = parameters is null
                ? new { type = "request", id, method }
                : new { type = "request", id, method, @params = parameters };
            await WriteFrameAsync(current, payload, ct).ConfigureAwait(false);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            cts.CancelAfter(timeout);
            using var reg = cts.Token.Register(() => tcs.TrySetResult((null, "ipc.timeout")));
            return await tcs.Task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            return (null, "ipc.write_failed");
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    private async Task ConnectionLoopAsync(CancellationToken ct)
    {
        bool autoLaunched = false;
        while (!ct.IsCancellationRequested && !disposed)
        {
            NamedPipeClientStream? connected = null;
            try
            {
                connected = await TryConnectPipeAsync(ct).ConfigureAwait(false);
                if (connected is null)
                {
                    if (!autoLaunched && FindExecutable("bluecaster-core.exe") is not null)
                    {
                        autoLaunched = true;
                        if (LaunchCoreSilently())
                        {
                            Trace.TraceInformation("TrayLink 已静默启动无托盘内置音频引擎。");
                            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                            continue;
                        }
                    }
                    SetState(BlueCasterState.Offline);
                    await Task.Delay(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
                    continue;
                }

                pipe = connected;
                await WriteFrameAsync(connected, new { type = "hello", protocol = 1, client = "TrayLink/1.3.0" }, ct).ConfigureAwait(false);

                string? serverVersion = null;
                bool hasRfcomm = false;

                while (!ct.IsCancellationRequested && connected.IsConnected)
                {
                    using var doc = await ReadFrameAsync(connected, ct).ConfigureAwait(false);
                    if (doc is null) break;
                    var root = doc.RootElement;
                    string? type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

                    if (type == "welcome")
                    {
                        serverVersion = root.TryGetProperty("server", out var sv) ? sv.GetString() : null;
                        if (root.TryGetProperty("features", out var feat) && feat.ValueKind == JsonValueKind.Array)
                            hasRfcomm = feat.EnumerateArray().Any(f => f.GetString() == "rfcomm");
                        Trace.TraceInformation($"已连接 BlueCaster 核心：{serverVersion} (rfcomm={hasRfcomm})");
                    }
                    else if (type == "reject")
                    {
                        Trace.TraceWarning($"BlueCaster IPC 拒绝连接：{root}");
                        break;
                    }
                    else if (type == "snapshot" && root.TryGetProperty("state", out var snap))
                    {
                        SetState(ParseSnapshot(snap, serverVersion, hasRfcomm));
                    }
                    else if (type == "event" && root.TryGetProperty("event", out var ev))
                    {
                        HandleEvent(ev);
                    }
                    else if (type == "response" && root.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out long respId))
                    {
                        if (pending.TryRemove(respId, out var waiter))
                        {
                            string? errCode = null;
                            if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
                                errCode = errEl.TryGetProperty("code", out var c) ? c.GetString() ?? "ipc.error" : "ipc.error";
                            JsonElement? resClone = root.TryGetProperty("result", out var resEl) && resEl.ValueKind != JsonValueKind.Null
                                ? resEl.Clone() : null;
                            waiter.TrySetResult((resClone, errCode));
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Trace.TraceInformation($"BlueCaster 连接中断：{ex.Message}");
            }
            finally
            {
                pipe = null;
                connected?.Dispose();
                FailAllPending("ipc.disconnected");
                SetState(BlueCasterState.Offline);
            }

            try { await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void HandleEvent(JsonElement ev)
    {
        string? kind = ev.TryGetProperty("kind", out var k) ? k.GetString() : null;
        if (kind is null) return;

        if (kind == "rfcomm_data" && ev.TryGetProperty("value", out var rd))
        {
            if (rd.TryGetProperty("channel_id", out var ch) && ch.TryGetInt64(out long id) &&
                rd.TryGetProperty("data", out var d) && d.GetString() is string b64)
            {
                try { RfcommDataReceived?.Invoke(id, Convert.FromBase64String(b64)); }
                catch { }
            }
            return;
        }
        if (kind == "rfcomm_closed" && ev.TryGetProperty("value", out var rc))
        {
            if (rc.TryGetProperty("channel_id", out var ch) && ch.TryGetInt64(out long id))
            {
                string reason = rc.TryGetProperty("reason", out var r) ? r.GetString() ?? "closed" : "closed";
                RfcommClosed?.Invoke(id, reason);
            }
            return;
        }

        var s = State;
        if (kind == "stream" && ev.TryGetProperty("value", out var sv))
        {
            SetState(ApplyStream(s, sv));
        }
        else if (kind == "devices" && ev.TryGetProperty("value", out var dv))
        {
            SetState(s with { Devices = ParseDevices(dv) });
        }
        else if (kind == "adapter" && ev.TryGetProperty("value", out var av))
        {
            SetState(s with { Adapters = ParseAdapters(av) });
        }
        else if (kind == "scanning" && ev.TryGetProperty("value", out var scv) && scv.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            SetState(s with { Scanning = scv.GetBoolean() });
        }
        else if (kind == "profiles" && ev.TryGetProperty("value", out var pv))
        {
            var profiles = pv.TryGetProperty("profiles", out var list) ? ParseProfiles(list) : ParseProfiles(pv);
            SetState(RecomputeActiveDevice(s with { Profiles = profiles }));
        }
    }

    private BlueCasterState ParseSnapshot(JsonElement snap, string? version, bool hasRfcomm)
    {
        var profiles = snap.TryGetProperty("profiles", out var pEl) ? ParseProfiles(pEl) : [];
        var devices = snap.TryGetProperty("devices", out var dEl) ? ParseDevices(dEl) : [];
        var adapters = snap.TryGetProperty("adapter", out var aEl) ? ParseAdapters(aEl) : [];
        bool scanning = snap.TryGetProperty("scanning", out var scEl) && scEl.ValueKind == JsonValueKind.True;
        var state = new BlueCasterState(true, version, hasRfcomm, scanning, "idle", null, null, null, null, null, null, profiles, devices, adapters);
        if (snap.TryGetProperty("stream", out var sEl))
            state = ApplyStream(state, sEl);
        return state;
    }

    private BlueCasterState ApplyStream(BlueCasterState current, JsonElement stream)
    {
        string streamState = stream.TryGetProperty("state", out var st) ? st.GetString() ?? "idle" : "idle";
        string? profile = stream.TryGetProperty("profile", out var pf) && pf.ValueKind == JsonValueKind.String ? pf.GetString() : null;
        int? volume = TryGetInt(stream, "volume");
        int? battery = TryGetInt(stream, "battery");

        BlueCasterStreamInfo? info = null;
        if (stream.TryGetProperty("info", out var infoEl) && infoEl.ValueKind == JsonValueKind.Object)
        {
            string codec = TryGetStr(infoEl, "codec") ?? "";
            int kbps = TryGetInt(infoEl, "bitrate_kbps") ?? 0;
            int rate = TryGetInt(infoEl, "sample_rate") ?? 0;
            int bits = TryGetInt(infoEl, "bits") ?? 0;
            bool isLe = infoEl.TryGetProperty("le", out var le) && le.ValueKind == JsonValueKind.Object;
            if (!string.IsNullOrWhiteSpace(codec))
                info = new BlueCasterStreamInfo(codec, kbps, rate, bits, isLe);
        }

        return RecomputeActiveDevice(current with
        {
            StreamState = streamState,
            ActiveProfile = profile,
            StreamInfo = info,
            Volume = volume,
            Battery = battery
        });
    }

    private static int? TryGetInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : null;

    private static string? TryGetStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private BlueCasterState RecomputeActiveDevice(BlueCasterState current)
    {
        if (string.IsNullOrWhiteSpace(current.ActiveProfile))
        {
            if (current.IsStreaming && !string.IsNullOrWhiteSpace(lastCustomMac))
                return current with { ActiveAddress = lastCustomMac, ActiveDeviceName = lastCustomName ?? "蓝牙耳机" };
            return current with { ActiveAddress = null, ActiveDeviceName = null };
        }

        var match = current.Profiles.FirstOrDefault(p => string.Equals(p.Name, current.ActiveProfile, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            return current with { ActiveAddress = match.DeviceAddress, ActiveDeviceName = match.DeviceName };

        string baseName = current.ActiveProfile.Split(" | ", 2, StringSplitOptions.TrimEntries)[0];
        var dev = current.Devices.FirstOrDefault(d => string.Equals(d.Name, baseName, StringComparison.OrdinalIgnoreCase))
            ?? current.Devices.FirstOrDefault(d => baseName.StartsWith(d.Name, StringComparison.OrdinalIgnoreCase));
        if (dev is not null)
            return current with { ActiveAddress = dev.Address, ActiveDeviceName = dev.Name };

        var profByDev = current.Profiles.FirstOrDefault(p => string.Equals(p.DeviceName, baseName, StringComparison.OrdinalIgnoreCase));
        return current with
        {
            ActiveAddress = profByDev?.DeviceAddress ?? lastCustomMac,
            ActiveDeviceName = profByDev?.DeviceName ?? lastCustomName ?? baseName
        };
    }

    private static IReadOnlyList<BlueCasterProfile> ParseProfiles(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Array) return [];
        var list = new List<BlueCasterProfile>();
        foreach (var item in el.EnumerateArray())
        {
            string? name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
            string? addr = item.TryGetProperty("device_address", out var a) ? a.GetString() : null;
            string? devName = item.TryGetProperty("device_name", out var dn) ? dn.GetString() : null;
            string codec = item.TryGetProperty("codec", out var c) ? c.GetString() ?? "auto" : "auto";
            string quality = item.TryGetProperty("quality", out var q) ? q.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(addr))
                list.Add(new BlueCasterProfile(name, addr.ToUpperInvariant(), devName ?? name, codec, quality));
        }
        return list;
    }

    private static IReadOnlyList<BlueCasterAdapter> ParseAdapters(JsonElement adapterObj)
    {
        if (adapterObj.ValueKind != JsonValueKind.Object || !adapterObj.TryGetProperty("adapters", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<BlueCasterAdapter>();
        foreach (var item in arr.EnumerateArray())
        {
            string? id = TryGetStr(item, "instance_id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            string disp = TryGetStr(item, "display_name") ?? id;
            string devName = TryGetStr(item, "device_name") ?? disp;
            string svc = TryGetStr(item, "driver_service") ?? "";
            bool isWinUsb = string.Equals(svc, "WinUSB", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(TryGetStr(item, "driver"), "winusb", StringComparison.OrdinalIgnoreCase);
            list.Add(new BlueCasterAdapter(id, disp, devName, svc, isWinUsb));
        }
        return list;
    }

    private static IReadOnlyList<BlueCasterDevice> ParseDevices(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Array) return [];
        var list = new List<BlueCasterDevice>();
        foreach (var item in el.EnumerateArray())
        {
            string? addr = item.TryGetProperty("address", out var a) ? a.GetString() : null;
            string? name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
            bool le = item.TryGetProperty("le_audio", out var l) && l.ValueKind == JsonValueKind.True;
            bool saved = !item.TryGetProperty("saved", out var sv) || sv.ValueKind != JsonValueKind.False;
            int? rssi = TryGetInt(item, "rssi");
            string[] codecs = item.TryGetProperty("codecs", out var cs) && cs.ValueKind == JsonValueKind.Array
                ? cs.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).Cast<string>().ToArray()
                : [];
            if (!string.IsNullOrWhiteSpace(addr))
                list.Add(new BlueCasterDevice(addr.ToUpperInvariant(), string.IsNullOrWhiteSpace(name) ? addr.ToUpperInvariant() : name, le, codecs, saved, rssi));
        }
        return list;
    }

    private async Task<NamedPipeClientStream?> TryConnectPipeAsync(CancellationToken ct)
    {
        foreach (string name in CandidatePipeNames())
        {
            if (!File.Exists($@"\\.\pipe\{name}")) continue;
            var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await client.ConnectAsync(1500, ct).ConfigureAwait(false);
                return client;
            }
            catch
            {
                client.Dispose();
            }
        }
        return null;
    }

    private IEnumerable<string> CandidatePipeNames()
    {
        // Only connect to our own zero-tray classic-rear engine pipe
        if (!string.IsNullOrWhiteSpace(userSid)) yield return $"bluecaster-{userSid}-classic-rear";
    }

    private async Task WriteFrameAsync(NamedPipeClientStream stream, object payload, CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)json.Length);
        json.CopyTo(frame, 4);

        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { writeGate.Release(); }
    }

    private static async Task<JsonDocument?> ReadFrameAsync(NamedPipeClientStream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false)) return null;
        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (len is <= 0 or > MaxFrameBytes) return null;
        byte[] body = new byte[len];
        if (!await ReadExactAsync(stream, body, ct).ConfigureAwait(false)) return null;
        return JsonDocument.Parse(body);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    private void SetState(BlueCasterState next)
    {
        if (Equals(State, next)) return;
        bool restoredZero = next.IsStreaming && (State.Volume is null || !State.IsStreaming) && next.Volume == 0;
        State = next;
        SuppressAllBlueCasterTrayIcons();
        if (restoredZero) _ = SetVolumeAsync(70); // Avoid silent playback when AVRCP restores 0% after stream starts
        if (!disposed) ui.Post(_ => { if (!disposed) Changed?.Invoke(); }, null);
    }

    private static void SuppressAllBlueCasterTrayIcons()
    {
        try
        {
            var pids = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName("bluecaster-core"))
            {
                try { pids.Add((uint)p.Id); }
                finally { p.Dispose(); }
            }
            if (pids.Count == 0) return;

            EnumWindows((hWnd, _) =>
            {
                GetWindowThreadProcessId(hWnd, out uint pid);
                if (!pids.Contains(pid)) return true;
                var sb = new StringBuilder(64);
                if (GetClassNameW(hWnd, sb, sb.Capacity) > 0 && sb.ToString() == "tray_icon_app")
                {
                    for (uint id = 0; id <= 32; id++)
                    {
                        var nid = new NotifyIconDeleteData
                        {
                            cbSize = (uint)Marshal.SizeOf<NotifyIconDeleteData>(),
                            hWnd = hWnd,
                            uID = id
                        };
                        Shell_NotifyIconW(2, ref nid);
                    }
                }
                return true;
            }, 0);
        }
        catch { }
    }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDeleteData
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconDeleteData lpData);

    private void FailAllPending(string errorCode)
    {
        foreach (var key in pending.Keys.ToArray())
            if (pending.TryRemove(key, out var tcs))
                tcs.TrySetResult((null, errorCode));
    }

    private static string? ResolveCurrentUserSid()
    {
        try { return WindowsIdentity.GetCurrent().User?.Value; }
        catch { return null; }
    }

    public void Dispose()
    {
        disposed = true;
        SuppressAllBlueCasterTrayIcons();
        if (managedCore && pipe is { IsConnected: true } current)
        {
            try
            {
                WriteFrameAsync(current, new { type = "request", id = Interlocked.Increment(ref nextRequestId), method = "app.quit" }, CancellationToken.None)
                    .Wait(TimeSpan.FromMilliseconds(500));
            }
            catch { }
        }
        if (managedProcess is { HasExited: false } proc)
        {
            try
            {
                if (!proc.WaitForExit(800)) proc.Kill(entireProcessTree: true);
            }
            catch { }
            finally { proc.Dispose(); }
        }
        lifetime.Cancel();
        pipe?.Dispose();
        FailAllPending("ipc.disposed");
        lifetime.Dispose();
        writeGate.Dispose();
    }
}
