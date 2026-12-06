using System.Diagnostics;
using System.Runtime.InteropServices;
using TrayLink.Core.Models;
using TrayLink.Native;
using static TrayLink.Native.CoreAudio;

namespace TrayLink.Services;

internal sealed record AudioOutput(string Id, string Name, string? Container, IReadOnlyList<AudioJackInfo> Jacks,
    int? Volume, bool Muted, bool Default);

internal sealed class AudioJackService(SynchronizationContext ui, Func<bool>? fallbackAnalog = null) : IDisposable
{
    private IMMDeviceEnumerator? enumerator;
    private EndpointNotifications? notifications;
    private readonly Dictionary<string, VolumeSubscription> volumes = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> peripheralContainers = new(StringComparer.OrdinalIgnoreCase);
    private System.Threading.Timer? debounce;
    private bool disposed, trackDefaultVolume;
    private int scanQueued;
    private bool firstScan = true;
    public IReadOnlyList<AudioOutput> Outputs { get; private set; } = [];
    public event Action? Changed;

    public void Start()
    {
        try
        {
            enumerator = Create<IMMDeviceEnumerator>(Enumerator);
            notifications = new EndpointNotifications(QueueScan);
            int hr = enumerator.RegisterEndpointNotificationCallback(notifications);
            if (hr < 0) Trace.TraceWarning($"音频端点通知注册失败：0x{hr:X8}");
            QueueScan();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            Trace.TraceWarning($"Core Audio 不可用：{ex.Message}");
        }
    }

    public void TrackPeripheralVolumes(IEnumerable<DeviceInfo> devices)
    {
        var containers = devices.Where(device => device.Kind == DeviceKind.Audio)
            .Select(device => device.Container).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (peripheralContainers.SetEquals(containers)) return;
        peripheralContainers = containers;
        QueueScan();
    }

    public void TrackDefaultVolume(bool track)
    {
        if (track == trackDefaultVolume) return;
        trackDefaultVolume = track;
        QueueScan();
    }

    public void Refresh() => QueueScan();

    private void QueueScan()
    {
        if (disposed) return;
        if (firstScan)
        {
            if (Interlocked.Exchange(ref scanQueued, 1) != 0) return;
            ui.Post(_ =>
            {
                Interlocked.Exchange(ref scanQueued, 0);
                if (!disposed) Scan();
            }, null);
            return;
        }
        debounce ??= new System.Threading.Timer(_ =>
        {
            if (disposed || Interlocked.Exchange(ref scanQueued, 1) != 0) return;
            ui.Post(_ =>
            {
                Interlocked.Exchange(ref scanQueued, 0);
                if (!disposed) Scan();
            }, null);
        }, null, Timeout.Infinite, Timeout.Infinite);
        debounce.Change(200, Timeout.Infinite);
    }

    private void Scan()
    {
        if (enumerator is null || enumerator.EnumAudioEndpoints(0, 1, out var collection) < 0) return;
        List<AudioOutput> outputs = [];
        var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string? defaultId = DefaultId(1);
            if (collection.GetCount(out uint count) < 0) return;
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var endpoint) < 0) continue;
                try
                {
                    if (endpoint.GetId(out string id) < 0) continue;
                    string? name = null, container = null;
                    if (endpoint.OpenPropertyStore(0, out var store) >= 0)
                    {
                        try
                        {
                            name = ReadProperty(store, FriendlyName);
                            container = ReadProperty(store, Pnp.ContainerId);
                        }
                        finally { Release(store); }
                    }
                    var endpointJacks = ReadJacks(endpoint);
                    if (endpointJacks.Count == 0 && fallbackAnalog?.Invoke() == true &&
                        (container is null || !peripheralContainers.Contains(container)) &&
                        name is not null &&
                        (name.Contains("耳机", StringComparison.OrdinalIgnoreCase) ||
                         name.Contains("Headphone", StringComparison.OrdinalIgnoreCase) ||
                         name.Contains("Headset", StringComparison.OrdinalIgnoreCase)))
                    {
                        endpointJacks.Add(new AudioJackInfo("模拟输出（推测）", 0, "3.5mm"));
                    }
                    VolumeSubscription? volume = null;
                    if (endpointJacks.Count > 0 || trackDefaultVolume && id == defaultId ||
                        container is not null && peripheralContainers.Contains(container))
                    {
                        tracked.Add(id);
                        volume = GetVolume(id, endpoint);
                    }
                    outputs.Add(new AudioOutput(id, name ?? "音频输出", container,
                        endpointJacks, volume?.Level(), volume?.Muted() ?? false, id == defaultId));
                }
                catch (COMException ex)
                {
                    Trace.TraceWarning($"读取音频端点失败：{ex.Message}");
                }
                finally { Release(endpoint); }
            }
        }
        finally { Release(collection); }

        foreach (string id in volumes.Keys.Except(tracked, volumes.Comparer).ToArray())
        {
            volumes[id].Dispose();
            volumes.Remove(id);
        }

        int jacks = outputs.Sum(output => output.Jacks.Count);
        if (firstScan || Outputs.Count != outputs.Count || Outputs.Sum(output => output.Jacks.Count) != jacks)
            Trace.TraceInformation($"音频输出 {outputs.Count} 个，确认已插入的模拟插孔 {jacks} 个。");
        firstScan = false;
        Outputs = outputs;
        Changed?.Invoke();
    }

    private string? DefaultId(int role)
    {
        if (enumerator?.GetDefaultAudioEndpoint(0, role, out var endpoint) != 0) return null;
        try { return endpoint!.GetId(out var id) >= 0 ? id : null; }
        finally { Release(endpoint); }
    }

    private VolumeSubscription? GetVolume(string id, IMMDevice endpoint)
    {
        if (volumes.TryGetValue(id, out var existing)) return existing;
        var volume = Activate<IAudioEndpointVolume>(endpoint);
        if (volume is null) return null;
        var subscription = new VolumeSubscription(volume, new VolumeNotifications((level, mute) => ui.Post(_ =>
        {
            if (disposed || !volumes.ContainsKey(id)) return;
            int index = Outputs.ToList().FindIndex(output => output.Id == id);
            if (index < 0 || Outputs[index].Volume == level && Outputs[index].Muted == mute) return;
            var snapshot = Outputs.ToArray();
            snapshot[index] = snapshot[index] with { Volume = level, Muted = mute };
            Outputs = snapshot;
            Changed?.Invoke();
        }, null)));
        volumes.Add(id, subscription);
        return subscription;
    }

    private static string? ReadProperty(IPropertyStore store, Pnp.PropertyKey key)
    {
        int hr = store.GetValue(in key, out var property);
        try
        {
            if (hr < 0 || property.Value == 0) return null;
            if (property.Type == 31) return Marshal.PtrToStringUni(property.Value);
            if (property.Type != 72) return null;
            var id = Marshal.PtrToStructure<Guid>(property.Value);
            return id == Guid.Empty || id == new Guid("00000000-0000-0000-FFFF-FFFFFFFFFFFF") ? null : id.ToString();
        }
        finally { PropVariantClear(ref property); }
    }

    private static List<AudioJackInfo> ReadJacks(IMMDevice device)
    {
        List<AudioJackInfo> result = [];
        var topology = Activate<IDeviceTopology>(device);
        if (topology is null) return result;
        try
        {
            if (topology.GetConnectorCount(out uint count) < 0) return result;
            for (uint i = 0; i < count; i++)
            {
                if (topology.GetConnector(i, out var connector) < 0) continue;
                IConnector? remote = null;
                IKsJackDescription? description = null;
                IKsJackDescription2? capabilities = null;
                try
                {
                    if (connector.GetConnectedTo(out remote) < 0 || remote is not IPart part) continue;
                    description = Activate<IKsJackDescription>(part);
                    capabilities = Activate<IKsJackDescription2>(part);
                    if (description is null || capabilities is null || description.GetJackCount(out uint jacks) < 0) continue;
                    for (uint j = 0; j < jacks; j++)
                    {
                        if (description.GetJackDescription(j, out var jack) < 0 || jack.IsConnected == 0 ||
                            jack.ConnectionType is not (1 or 4 or 7) || jack.PortConnection is not (0 or 2) ||
                            capabilities.GetJackDescription2(j, out var flags) < 0 || (flags.Capabilities & 1) == 0)
                            continue;
                        string location = jack.GeoLocation switch
                        {
                            1 or 7 => "后面板", 2 => "前面板", 3 => "左侧", 4 => "右侧",
                            5 => "顶部", 6 => "底部", _ => "模拟输出插孔"
                        };
                        result.Add(new AudioJackInfo(location, jack.Color, jack.ConnectionType == 1 ? "3.5mm" : "模拟线路"));
                    }
                }
                finally
                {
                    Release(capabilities);
                    Release(description);
                    Release(remote);
                    Release(connector);
                }
            }
        }
        finally { Release(topology); }

        return result;
    }

    public bool SetVolume(string id, int value) =>
        volumes.TryGetValue(id, out var volume) && volume.SetLevel(Math.Clamp(value, 0, 100));

    public bool ToggleMute(string id) =>
        volumes.TryGetValue(id, out var volume) && volume.ToggleMute();

    public bool SetDefault(string id)
    {
        if (!Outputs.Any(output => output.Id == id)) return false;
        IPolicyConfig? config = null;
        string? previousConsole = DefaultId(0);
        try
        {
            config = Create<IPolicyConfig>(PolicyClient);
            if (config.SetDefaultEndpoint(id, 0) < 0) return false;
            if (config.SetDefaultEndpoint(id, 1) >= 0) return true;
            if (previousConsole is not null) config.SetDefaultEndpoint(previousConsole, 0);
            return false;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            Trace.TraceWarning($"切换默认音频设备失败：{ex.Message}");
            return false;
        }
        finally { Release(config); }
    }

    public void Dispose()
    {
        disposed = true;
        debounce?.Dispose();
        debounce = null;
        if (notifications is not null) enumerator?.UnregisterEndpointNotificationCallback(notifications);
        foreach (var item in volumes.Values) item.Dispose();
        volumes.Clear();
        Release(enumerator);
        enumerator = null;
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class EndpointNotifications(Action callback) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string id, uint state) { callback(); return 0; }
        public int OnDeviceAdded(string id) { callback(); return 0; }
        public int OnDeviceRemoved(string id) { callback(); return 0; }
        public int OnDefaultDeviceChanged(int flow, int role, string? id) { if (flow == 0) callback(); return 0; }
        public int OnPropertyValueChanged(string id, Pnp.PropertyKey key)
        {
            if (key == FriendlyName || key == Pnp.ContainerId) callback();
            return 0;
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class VolumeNotifications(Action<int, bool> callback) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(nint data)
        {
            if (data != 0)
                callback((int)Math.Round(BitConverter.Int32BitsToSingle(Marshal.ReadInt32(data, 20)) * 100),
                    Marshal.ReadInt32(data, 16) != 0);
            return 0;
        }
    }

    private sealed class VolumeSubscription : IDisposable
    {
        private readonly IAudioEndpointVolume volume;
        private readonly VolumeNotifications callback;
        private readonly bool registered;

        public VolumeSubscription(IAudioEndpointVolume volume, VolumeNotifications callback)
        {
            this.volume = volume;
            this.callback = callback;
            registered = volume.RegisterControlChangeNotify(callback) >= 0;
        }

        public int? Level() => volume.GetMasterVolumeLevelScalar(out float result) >= 0 ? (int)Math.Round(result * 100) : null;
        public bool Muted() => volume.GetMute(out int mute) >= 0 && mute != 0;
        public bool SetLevel(int level) => volume.SetMasterVolumeLevelScalar(level / 100f, 0) >= 0;
        public bool ToggleMute() => volume.GetMute(out int mute) >= 0 && volume.SetMute(mute == 0 ? 1 : 0, 0) >= 0;
        public void Dispose()
        {
            if (registered) volume.UnregisterControlChangeNotify(callback);
            Release(volume);
        }
    }
}
