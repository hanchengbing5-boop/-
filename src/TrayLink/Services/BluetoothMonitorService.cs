using System.Diagnostics;
using System.Runtime.InteropServices;
using TrayLink.Core.Interfaces;
using TrayLink.Core.Models;
using TrayLink.Native;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace TrayLink.Services;

internal sealed class BluetoothMonitorService(SynchronizationContext ui) : IDeviceMonitor
{
    private const string Connected = "System.Devices.Aep.IsConnected", Address = "System.Devices.Aep.DeviceAddress",
        Container = "System.Devices.Aep.ContainerId", Name = "System.ItemNameDisplay",
        Major = "System.Devices.Aep.Bluetooth.Cod.Major", Minor = "System.Devices.Aep.Bluetooth.Cod.Minor",
        AppearanceCategory = "System.Devices.Aep.Bluetooth.Le.Appearance.Category",
        AppearanceSubcategory = "System.Devices.Aep.Bluetooth.Le.Appearance.Subcategory",
        BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    private static readonly string[] Properties = [Connected, Address, Container, Name, Major, Minor,
        AppearanceCategory, AppearanceSubcategory, BatteryKey];
    private static readonly Pnp.PropertyKey BatteryProperty = new(new("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), 2);

    private readonly Dictionary<string, Peer> peers = new(StringComparer.Ordinal);
    private readonly List<DeviceWatcher> watchers = [];
    private readonly CancellationTokenSource lifetime = new();
    private System.Threading.Timer? timer;
    private bool disposed;
    public IReadOnlyList<DeviceInfo> Devices { get; private set; } = [];
    public event Action? Changed;

    private sealed class Peer(DeviceInformation info, bool le)
    {
        public DeviceInformation Info { get; } = info;
        public bool Le { get; } = le;
        public CancellationTokenSource? Probe { get; set; }
        public int? Battery { get; set; }
        public string? Container { get; set; }
        public DeviceKind? Kind { get; set; }
        public bool Connected => Info.Properties.TryGetValue(BluetoothMonitorService.Connected, out var value) && value is true;
        public string Address => Value<string>(Info, BluetoothMonitorService.Address) ?? Info.Id;
    }

    public void Start()
    {
        StartWatcher(false);
        StartWatcher(true);
        timer = new System.Threading.Timer(_ => ui.Post(_ =>
        {
            if (disposed) return;
            foreach (var peer in peers.Values.Where(peer => peer.Connected)) Probe(peer);
        }, null), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
    }

    private void StartWatcher(bool le)
    {
        try
        {
            string selector = le ? BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)
                : BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var watcher = DeviceInformation.CreateWatcher(selector, Properties, DeviceInformationKind.AssociationEndpoint);
            watcher.Added += (sender, info) => Post(() =>
            {
                if (!watchers.Contains(sender)) return;
                Remove(info.Id, publish: false);
                var peer = new Peer(info, le);
                peers[info.Id] = peer;
                Probe(peer);
                Publish();
            });
            watcher.Updated += (sender, update) => Post(() =>
            {
                if (!watchers.Contains(sender) || !peers.TryGetValue(update.Id, out var peer)) return;
                bool wasConnected = peer.Connected;
                peer.Info.Update(update);
                if (peer.Connected && !wasConnected) Probe(peer);
                if (wasConnected && !peer.Connected)
                {
                    peer.Probe?.Cancel();
                    peer.Battery = null;
                }
                Publish();
            });
            watcher.Removed += (sender, update) => Post(() => { if (watchers.Contains(sender)) Remove(update.Id); });
            watcher.Stopped += (sender, args) => Post(() =>
            {
                if (!watchers.Remove(sender)) return;
                foreach (string id in peers.Where(pair => pair.Value.Le == le).Select(pair => pair.Key).ToArray())
                    Remove(id, publish: false);
                Publish();
                if (sender.Status == DeviceWatcherStatus.Aborted) _ = RestartAsync(le, lifetime.Token);
            });
            watchers.Add(watcher);
            try { watcher.Start(); }
            catch { watchers.Remove(watcher); throw; }
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Trace.TraceWarning($"蓝牙 {(le ? "LE" : "经典")} 监听不可用：{ex.Message}");
        }
    }

    private async Task RestartAsync(bool le, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
            Post(() => StartWatcher(le));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void Probe(Peer peer)
    {
        if (!peer.Connected || peer.Probe is not null) return;
        var probe = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        probe.CancelAfter(TimeSpan.FromSeconds(10));
        peer.Probe = probe;
        var snapshot = (Id: peer.Info.Id, peer.Address, peer.Le, PnpBattery: Number(peer.Info, BatteryKey));
        _ = RunProbeAsync(peer, snapshot, probe);
    }

    private async Task RunProbeAsync(Peer peer, (string Id, string Address, bool Le, int? PnpBattery) snapshot,
        CancellationTokenSource probe)
    {
        int? battery = null;
        string? container = null;
        DeviceKind? kind = null;
        try
        {
            var pnp = await Task.Run(() => ReadPnp(snapshot.Address, snapshot.Le, probe.Token), probe.Token);
            (battery, container) = pnp;
            battery = Percent(snapshot.PnpBattery) ?? battery;
            if (snapshot.Le)
            {
                using var device = await BluetoothLEDevice.FromIdAsync(snapshot.Id).AsTask(probe.Token);
                if (device is not null && device.ConnectionStatus == BluetoothConnectionStatus.Connected)
                {
                    var appearance = device.Appearance;
                    if (appearance is not null) kind = AppearanceKind(appearance.Category, appearance.SubCategory);
                    battery = await ReadGattBattery(device, probe.Token) ?? battery;
                }
            }
        }
        catch (OperationCanceledException) when (probe.IsCancellationRequested) { }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            Trace.TraceInformation($"蓝牙设备电量暂不可用：{ex.Message}");
        }
        finally
        {
            if (peer.Probe == probe)
            {
                peer.Probe = null;
                if (!disposed && peers.GetValueOrDefault(snapshot.Id) == peer && peer.Connected)
                {
                    peer.Battery = battery ?? peer.Battery;
                    peer.Container = container ?? peer.Container;
                    peer.Kind = kind ?? peer.Kind;
                    Publish();
                }
            }
            probe.Dispose();
        }
    }

    private static (int? Battery, string? Container) ReadPnp(string address, bool le, CancellationToken token)
    {
        string normalized = NormalizeAddress(address);
        if (normalized.Length != 12 || !normalized.All(Uri.IsHexDigit)) return (null, null);
        int? battery = null;
        string? container = null;
        foreach (string id in Pnp.PresentIds(le ? "BTHLE" : "BTHENUM")
                     .Where(id => id.Contains(normalized, StringComparison.OrdinalIgnoreCase)))
        {
            token.ThrowIfCancellationRequested();
            if (Pnp.CM_Locate_DevNodeW(out uint node, id, 0) != 0) continue;
            container ??= Pnp.Container(node);
            byte[]? value = Pnp.Property(node, BatteryProperty, out uint type);
            if (value is { Length: > 0 }) battery ??= Percent(type switch
            {
                3 when value.Length == 1 => value[0],
                7 when value.Length == 4 => BitConverter.ToInt32(value),
                _ => null
            });
        }
        return (battery, container);
    }

    private static async Task<int?> ReadGattBattery(BluetoothLEDevice device, CancellationToken token)
    {
        var services = await device.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Cached).AsTask(token);
        try
        {
            if (services.Status != GattCommunicationStatus.Success) return null;
            foreach (var service in services.Services)
            {
                var chars = await service.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Cached).AsTask(token);
                if (chars.Status != GattCommunicationStatus.Success) continue;
                foreach (var characteristic in chars.Characteristics)
                {
                    var read = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(token);
                    if (read.Status != GattCommunicationStatus.Success || read.Value.Length != 1) continue;
                    using var reader = DataReader.FromBuffer(read.Value);
                    return Percent(reader.ReadByte());
                }
            }
            return null;
        }
        finally
        {
            foreach (var service in services.Services) service.Dispose();
        }
    }

    private void Publish()
    {
        if (!HasWindowsBluetoothRadio())
        {
            if (Devices.Count > 0)
            {
                Devices = [];
                Changed?.Invoke();
            }
            return;
        }
        var snapshot = peers.Values.Where(peer => peer.Connected).GroupBy(peer => NormalizeAddress(peer.Address),
            StringComparer.OrdinalIgnoreCase).Select(group =>
            {
                var rows = group.ToArray();
                var named = rows.OrderBy(peer => peer.Le).First();
                string name = string.IsNullOrWhiteSpace(named.Info.Name) ? "蓝牙设备" : named.Info.Name;
                DeviceKind kind = rows.Select(peer => Classify(peer, name)).FirstOrDefault(candidate => candidate != DeviceKind.Bluetooth, DeviceKind.Bluetooth);
                int? battery = rows.Select(peer => peer.Le ? peer.Battery ?? Percent(Number(peer.Info, BatteryKey))
                    : Percent(Number(peer.Info, BatteryKey)) ?? peer.Battery).FirstOrDefault(value => value.HasValue);
                string? container = rows.Select(peer => peer.Container ?? ContainerValue(peer.Info)).FirstOrDefault(id => id is not null);
                bool hasClassic = rows.Any(peer => !peer.Le);
                return (Device: new DeviceInfo($"bluetooth:{group.Key}", name, kind, ConnectionType.Bluetooth, Battery: battery, Container: container), HasClassic: hasClassic);
            })
            .GroupBy(item => (item.Device.Kind, Name: item.Device.Name.Trim()), (k, g) =>
            {
                var list = g.OrderByDescending(x => x.HasClassic).ThenBy(x => x.Device.Id, StringComparer.Ordinal).ToArray();
                var primary = list[0].Device;
                int? mergedBat = list.Select(x => x.Device.Battery).FirstOrDefault(b => b.HasValue);
                return mergedBat != primary.Battery ? primary with { Battery = mergedBat } : primary;
            })
            .OrderBy(device => device.Id, StringComparer.Ordinal).ToArray();
        if (Devices.SequenceEqual(snapshot)) return;
        if (Devices.Count != snapshot.Length) Trace.TraceInformation($"已连接蓝牙外设 {snapshot.Length} 个。");
        Devices = snapshot;
        Changed?.Invoke();
    }

    private static DeviceKind Classify(Peer peer, string name)
    {
        int? major = Number(peer.Info, Major), minor = Number(peer.Info, Minor);
        if (major == 4) return DeviceKind.Audio;
        if (major == 5 && minor is int code)
        {
            if ((code & 0x20) != 0) return DeviceKind.Mouse;
            if ((code & 0x10) != 0) return DeviceKind.Keyboard;
            if ((code & 0x0f) is 1 or 2) return DeviceKind.Gamepad;
        }
        var appearance = peer.Kind ?? AppearanceKind(Number(peer.Info, AppearanceCategory), Number(peer.Info, AppearanceSubcategory));
        if (appearance.HasValue) return appearance.Value;
        if (Matches(name, "mouse", "鼠标", "trackball")) return DeviceKind.Mouse;
        if (Matches(name, "keyboard", "键盘")) return DeviceKind.Keyboard;
        if (Matches(name, "gamepad", "xbox", "dualsense", "手柄")) return DeviceKind.Gamepad;
        if (Matches(name, "headphone", "headset", "airpods", "speaker", "earbud", "buds", "耳机", "音箱")) return DeviceKind.Audio;
        return DeviceKind.Bluetooth;
    }

    private static bool HasWindowsBluetoothRadio()
    {
        var p = new RadioSearchParams { Size = Marshal.SizeOf<RadioSearchParams>() };
        nint find = BluetoothFindFirstRadio(ref p, out nint radio);
        if (find == 0) return false;
        CloseHandle(radio);
        BluetoothFindRadioClose(find);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RadioSearchParams { public int Size; }
    [DllImport("BluetoothApis.dll", SetLastError = true)]
    private static extern nint BluetoothFindFirstRadio(ref RadioSearchParams p, out nint radio);
    [DllImport("BluetoothApis.dll", SetLastError = true)]
    private static extern bool BluetoothFindRadioClose(nint find);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    private static DeviceKind? AppearanceKind(int? category, int? subcategory) =>
        (category, subcategory) switch
        {
            (15, 1) => DeviceKind.Keyboard, (15, 2) => DeviceKind.Mouse,
            (15, 3 or 4) => DeviceKind.Gamepad, (33 or 34 or 37, _) => DeviceKind.Audio, _ => null
        };

    private static bool Matches(string text, params string[] values) => values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));
    private static string NormalizeAddress(string address) => address.Replace(":", "").Replace("-", "");
    private static int? Percent(int? level) => level is >= 0 and <= 100 ? level : null;
    private static T? Value<T>(DeviceInformation info, string key) where T : class => info.Properties.GetValueOrDefault(key) as T;
    private static int? Number(DeviceInformation info, string key) => info.Properties.GetValueOrDefault(key) switch
    {
        byte value => value, ushort value => value, uint value when value <= int.MaxValue => (int)value, int value => value, _ => null
    };
    private static string? ContainerValue(DeviceInformation info) => info.Properties.GetValueOrDefault(Container) switch
    {
        Guid guid when guid != Guid.Empty => guid.ToString(),
        string text when Guid.TryParse(text, out var guid) && guid != Guid.Empty => guid.ToString(),
        _ => null
    };

    private void Post(Action action) => ui.Post(_ => { if (!disposed) action(); }, null);

    private void Remove(string id, bool publish = true)
    {
        if (!peers.Remove(id, out var peer)) return;
        peer.Probe?.Cancel();
        if (publish) Publish();
    }

    public void Dispose()
    {
        disposed = true;
        timer?.Dispose();
        lifetime.Cancel();
        foreach (var watcher in watchers)
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) watcher.Stop();
        }
        watchers.Clear();
        peers.Clear();
        lifetime.Dispose();
    }
}
