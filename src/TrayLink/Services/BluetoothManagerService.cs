using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace TrayLink.Services;

internal sealed record PairedAudioDevice(
    string Id,
    string Name,
    ulong Address,
    string Mac,
    bool Connected,
    int? Rssi,
    int? SampleRateHz);

internal sealed record ScannedBluetoothDevice(string Id, string Name, ulong Address, string Mac, bool IsPaired, int? Rssi);

/// <summary>
/// Built-in Windows Bluetooth device manager: lists paired audio devices,
/// scans & pairs new devices, connects (A2DP kick) / disconnects (IOCTL),
/// and reads live signal strength (RSSI) & audio sample rate.
/// Pure in-process, zero external helper processes.
/// </summary>
internal sealed class BluetoothManagerService(SynchronizationContext ui) : IDisposable
{
    private const string PropConnected = "System.Devices.Aep.IsConnected";
    private const string PropAddress = "System.Devices.Aep.DeviceAddress";
    private const string PropSignal = "System.Devices.Aep.SignalStrength";
    private const string PropIsPaired = "System.Devices.Aep.IsPaired";
    private static readonly string[] QueryProps = [PropConnected, PropAddress, PropSignal, PropIsPaired];

    private DeviceWatcher? scanWatcher;
    private readonly Dictionary<string, ScannedBluetoothDevice> scanned = new(StringComparer.Ordinal);
    private bool disposed;

    public IReadOnlyList<PairedAudioDevice> PairedDevices { get; private set; } = [];
    public IReadOnlyList<ScannedBluetoothDevice> ScannedDevices { get; private set; } = [];
    public bool IsScanning { get; private set; }
    public string? StatusMessage { get; private set; }
    public event Action? Changed;

    public void Start() => _ = RefreshPairedAsync();

    public async Task RefreshPairedAsync()
    {
        if (disposed) return;
        try
        {
            if (!HasWindowsRadio())
            {
                PairedDevices = [];
                Notify();
                return;
            }

            string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var infos = await DeviceInformation.FindAllAsync(selector, QueryProps).AsTask().ConfigureAwait(false);
            var list = new List<PairedAudioDevice>();

            foreach (var info in infos)
            {
                string name = info.Name?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                string? addrText = info.Properties.GetValueOrDefault(PropAddress) as string;
                if (!TryParseMac(addrText, out ulong addr, out string mac)) continue;
                bool connected = info.Properties.GetValueOrDefault(PropConnected) is true;
                int? rssi = info.Properties.GetValueOrDefault(PropSignal) is int sig ? sig : null;

                // Show audio devices or known earbuds/headphones/speakers
                if (!LooksLikeAudio(name) && !connected) continue;
                list.Add(new PairedAudioDevice(info.Id, name, addr, mac, connected, rssi, connected ? ReadActiveSampleRateHz(mac) : null));
            }

            // Dedup by name (prefer connected)
            PairedDevices = list
                .GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.Connected).First())
                .OrderByDescending(d => d.Connected)
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Notify();
        }
        catch (Exception ex)
        {
            Trace.TraceInformation($"读取已配对蓝牙设备跳过：{ex.Message}");
        }
    }

    public void StartScan()
    {
        if (disposed || IsScanning) return;
        if (!HasWindowsRadio())
        {
            StatusMessage = "当前 Windows 蓝牙不可用，请先还原 Windows 蓝牙驱动。";
            Notify();
            return;
        }

        scanned.Clear();
        ScannedDevices = [];
        IsScanning = true;
        StatusMessage = "正在搜索附近蓝牙设备…";
        Notify();

        try
        {
            string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(false);
            var watcher = DeviceInformation.CreateWatcher(selector, QueryProps, DeviceInformationKind.AssociationEndpoint);
            watcher.Added += (_, info) => OnScanned(info);
            watcher.Updated += (_, _) => { };
            watcher.EnumerationCompleted += (_, _) => StopScan("搜索完成");
            watcher.Stopped += (_, _) => StopScan(null);
            scanWatcher = watcher;
            watcher.Start();

            // Auto-stop scan after 15 seconds
            _ = Task.Delay(15_000).ContinueWith(_ =>
            {
                if (IsScanning) StopScan("搜索完成");
            });
        }
        catch (Exception ex)
        {
            IsScanning = false;
            StatusMessage = $"搜索失败：{ex.Message}";
            Notify();
        }
    }

    public void StopScan(string? message = null)
    {
        var w = scanWatcher;
        scanWatcher = null;
        if (w is not null)
        {
            try
            {
                if (w.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    w.Stop();
            }
            catch { }
        }
        IsScanning = false;
        if (message is not null) StatusMessage = message;
        Notify();
    }

    private void OnScanned(DeviceInformation info)
    {
        string name = info.Name?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name)) return;
        string? addrText = info.Properties.GetValueOrDefault(PropAddress) as string;
        if (!TryParseMac(addrText, out ulong addr, out string mac)) return;
        int? rssi = info.Properties.GetValueOrDefault(PropSignal) is int sig ? sig : null;
        bool paired = info.Properties.GetValueOrDefault(PropIsPaired) is true;
        lock (scanned)
        {
            scanned[mac] = new ScannedBluetoothDevice(info.Id, name, addr, mac, paired, rssi);
            ScannedDevices = scanned.Values.OrderByDescending(d => d.Rssi ?? -999).ThenBy(d => d.Name).ToArray();
        }
        Notify();
    }

    public async Task<bool> PairAndConnectAsync(ScannedBluetoothDevice device)
    {
        StatusMessage = $"正在配对 {device.Name}…";
        Notify();
        try
        {
            var info = await DeviceInformation.CreateFromIdAsync(device.Id).AsTask().ConfigureAwait(false);
            var custom = info.Pairing.Custom;
            custom.PairingRequested += (_, args) => args.Accept();
            var result = await custom.PairAsync(DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ProvidePin).AsTask().ConfigureAwait(false);
            bool ok = result.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired;
            StatusMessage = ok ? $"已配对 {device.Name}，正在连接…" : $"配对失败：{result.Status}";
            Notify();
            if (ok)
            {
                await RefreshPairedAsync().ConfigureAwait(false);
                await ConnectAsync(device.Address, device.Name).ConfigureAwait(false);
            }
            return ok;
        }
        catch (Exception ex)
        {
            StatusMessage = $"配对出错：{ex.Message}";
            Notify();
            return false;
        }
    }

    public async Task<bool> ConnectAsync(ulong address, string name)
    {
        StatusMessage = $"正在连接 {name}…";
        Notify();
        bool kicked = await Task.Run(() => KickBluetoothAudioReconnect(address)).ConfigureAwait(false);
        await Task.Delay(1200).ConfigureAwait(false);
        await RefreshPairedAsync().ConfigureAwait(false);
        StatusMessage = kicked ? null : $"已向 {name} 发送连接请求，请确保耳机已开盖";
        Notify();
        return kicked;
    }

    public async Task<bool> DisconnectAsync(ulong address, string name)
    {
        StatusMessage = $"正在断开 {name}…";
        Notify();
        bool ok = await Task.Run(() => DisconnectBluetoothRadioDevice(address)).ConfigureAwait(false);
        await Task.Delay(600).ConfigureAwait(false);
        await RefreshPairedAsync().ConfigureAwait(false);
        StatusMessage = ok ? null : $"断开 {name} 失败";
        Notify();
        return ok;
    }

    public static string FormatSignal(int? rssi) => rssi switch
    {
        null => "",
        >= -55 => $"信号 极强 ({rssi} dBm)",
        >= -68 => $"信号 良好 ({rssi} dBm)",
        >= -80 => $"信号 一般 ({rssi} dBm)",
        _ => $"信号 较弱 ({rssi} dBm)"
    };

    private static bool LooksLikeAudio(string name)
    {
        string[] keys = ["buds", "airpods", "headphone", "headset", "earbud", "speaker", "freebuds", "space travel", "fiil", "cambrian", "sony", "wh-", "wf-", "bose", "jbl", "耳机", "音箱"];
        return keys.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryParseMac(string? text, out ulong addr, out string mac)
    {
        addr = 0;
        mac = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        string hex = new(text.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length < 12) return false;
        hex = hex[^12..].ToUpperInvariant();
        if (!ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out addr)) return false;
        mac = $"{hex[0..2]}:{hex[2..4]}:{hex[4..6]}:{hex[6..8]}:{hex[8..10]}:{hex[10..12]}";
        return true;
    }

    private static int? ReadActiveSampleRateHz(string mac)
    {
        // Standard Windows Bluetooth A2DP playback runs at 48 kHz (or 44.1 kHz).
        // Querying WASAPI mix format safely returns the real endpoint sample rate when active.
        try
        {
            string compact = mac.Replace(":", "");
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
            enumerator.EnumAudioEndpoints(0, 1, out var collection); // eRender, DEVICE_STATE_ACTIVE
            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                collection.Item(i, out var dev);
                dev.GetId(out string id);
                if (id.Contains(compact, StringComparison.OrdinalIgnoreCase))
                {
                    Guid iid = typeof(IAudioClient).GUID;
                    dev.Activate(ref iid, 23, 0, out object obj);
                    var client = (IAudioClient)obj;
                    client.GetMixFormat(out nint fmtPtr);
                    if (fmtPtr != 0)
                    {
                        int rate = Marshal.ReadInt32(fmtPtr, 4); // WAVEFORMATEX.nSamplesPerSec
                        Marshal.FreeCoTaskMem(fmtPtr);
                        if (rate is >= 8000 and <= 384000) return rate;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static bool KickBluetoothAudioReconnect(ulong address)
    {
        try
        {
            // Trigger Windows Bluetooth audio profile activation via KSPROPERTY_ONESHOT_RECONNECT
            string macHex = $"{address:x12}";
            Guid propSet = new("7fa06c40-b8f6-4c7e-8556-e8c33a12e54d");
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
            enumerator.EnumAudioEndpoints(2, 0x09, out var collection); // eAll, ACTIVE | UNPLUGGED
            collection.GetCount(out uint count);
            int kicked = 0;
            for (uint i = 0; i < count; i++)
            {
                collection.Item(i, out var endpoint);
                Guid topoIid = typeof(IDeviceTopology).GUID;
                endpoint.Activate(ref topoIid, 23, 0, out object topoObj);
                var topo = (IDeviceTopology)topoObj;
                topo.GetConnectorCount(out uint cCount);
                for (uint c = 0; c < cCount; c++)
                {
                    topo.GetConnector(c, out var conn);
                    if (conn.GetDeviceIdConnectedTo(out string adapterId) != 0 || string.IsNullOrEmpty(adapterId)) continue;
                    if (!adapterId.Contains(macHex, StringComparison.OrdinalIgnoreCase)) continue;
                    enumerator.GetDevice(adapterId, out var adapterDev);
                    Guid ksIid = typeof(IKsControl).GUID;
                    if (adapterDev.Activate(ref ksIid, 23, 0, out object ksObj) != 0) continue;
                    var ks = (IKsControl)ksObj;
                    var id = new KsIdentifier { Set = propSet, Id = 0, Flags = 1 }; // KSPROPERTY_TYPE_GET
                    if (ks.KsProperty(ref id, (uint)Marshal.SizeOf<KsIdentifier>(), 0, 0, out _) == 0) kicked++;
                }
            }
            return kicked > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool DisconnectBluetoothRadioDevice(ulong address)
    {
        const uint IoctlBthDisconnectDevice = 0x0041_000C;
        var p = new RadioSearchParams { Size = Marshal.SizeOf<RadioSearchParams>() };
        nint find = BluetoothFindFirstRadio(ref p, out nint radio);
        if (find == 0) return false;
        bool ok = false;
        try
        {
            do
            {
                ulong addr = address;
                if (DeviceIoControl(radio, IoctlBthDisconnectDevice, ref addr, 8, 0, 0, out _, 0))
                {
                    ok = true;
                    CloseHandle(radio);
                    break;
                }
                CloseHandle(radio);
            } while (BluetoothFindNextRadio(find, out radio));
        }
        finally { BluetoothFindRadioClose(find); }
        return ok;
    }

    public static bool HasWindowsRadio()
    {
        var p = new RadioSearchParams { Size = Marshal.SizeOf<RadioSearchParams>() };
        nint find = BluetoothFindFirstRadio(ref p, out nint radio);
        if (find == 0) return false;
        CloseHandle(radio);
        BluetoothFindRadioClose(find);
        return true;
    }

    private void Notify()
    {
        if (!disposed) ui.Post(_ => { if (!disposed) Changed?.Invoke(); }, null);
    }

    public void Dispose()
    {
        disposed = true;
        StopScan();
    }

    // ---- Minimal COM / Win32 interop ----
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorClass { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        int GetCount(out uint count);
        int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, uint clsCtx, nint activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        int OpenPropertyStore(uint access, out nint props);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        int Initialize(int shareMode, uint flags, long bufDur, long periodicity, nint fmt, nint sessionGuid);
        int GetBufferSize(out uint frames);
        int GetStreamLatency(out long latency);
        int GetCurrentPadding(out uint frames);
        int IsFormatSupported(int shareMode, nint fmt, out nint closest);
        int GetMixFormat(out nint fmt);
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceTopology
    {
        int GetConnectorCount(out uint count);
        int GetConnector(uint index, out IConnector connector);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IConnector
    {
        int GetType(out int type);
        int GetDataFlow(out int flow);
        int ConnectTo(IConnector connectTo);
        int Disconnect();
        int IsConnected(out bool connected);
        int GetConnectedTo(out IConnector conTo);
        int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        int KsProperty(ref KsIdentifier property, uint propertyLength, nint data, uint dataLength, out uint bytesReturned);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KsIdentifier { public Guid Set; public uint Id; public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RadioSearchParams { public int Size; }

    [DllImport("BluetoothApis.dll", SetLastError = true)]
    private static extern nint BluetoothFindFirstRadio(ref RadioSearchParams p, out nint radio);
    [DllImport("BluetoothApis.dll", SetLastError = true)]
    private static extern bool BluetoothFindNextRadio(nint find, out nint radio);
    [DllImport("BluetoothApis.dll", SetLastError = true)]
    private static extern bool BluetoothFindRadioClose(nint find);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(nint device, uint ioControlCode, ref ulong inBuf, uint inSize, nint outBuf, uint outSize, out uint returned, nint overlapped);
}
