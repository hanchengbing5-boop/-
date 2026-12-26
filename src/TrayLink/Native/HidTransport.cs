using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TrayLink.Core.Models;

namespace TrayLink.Native;

internal readonly record struct HidIdentity(ushort Vid, ushort Pid, ushort UsagePage, ushort Usage)
{
    public bool Matches(DeviceInfo device) => device.UsbInstance is not null && Vid > 0 && Pid > 0 &&
        device.Vid == Vid && device.Pid == Pid && UsagePage >= 0xFF00 && Usage > 0;
}

internal sealed class HidTransport : IDisposable
{
    private const int HidSuccess = 0x00110000;
    private readonly FileStream stream;
    private readonly byte[] input;
    private readonly int outputLength;

    private HidTransport(SafeFileHandle handle, Capabilities caps)
    {
        stream = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 1, isAsync: true);
        input = new byte[caps.InputLength];
        outputLength = caps.OutputLength;
    }

    internal readonly record struct HidEndpoint(string Path, ushort UsagePage, ushort Usage, int InputLength, int OutputLength, int FeatureLength);

    public static IReadOnlyList<HidEndpoint> Enumerate(DeviceInfo device)
    {
        var results = new List<HidEndpoint>();
        if (device.UsbInstance is null || device.Vid is not ushort vid || device.Pid is not ushort pid) return results;
        Guid guid = Pnp.HidInterface;
        nint set = SetupDiGetClassDevs(in guid, null, 0, 0x12);
        if (set == -1) return results;
        try
        {
            for (uint index = 0; ; index++)
            {
                var item = new InterfaceData { Size = Marshal.SizeOf<InterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, 0, in guid, index, ref item)) break;
                var dev = new DeviceData { Size = Marshal.SizeOf<DeviceData>() };
                SetupDiGetDeviceInterfaceDetail(set, ref item, 0, 0, out int needed, 0);
                if (needed is <= 4 or > 32768) continue;
                nint detail = Marshal.AllocHGlobal(needed);
                try
                {
                    Marshal.WriteInt32(detail, nint.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailWithDevice(set, ref item, detail, needed, out _, ref dev) ||
                        !UnderDevice(dev.Node, device.UsbInstance)) continue;
                    string? path = Marshal.PtrToStringUni(detail + sizeof(int));
                    if (path is null) continue;
                    using var handle = CreateFile(path, 0, 3u, 0, 3u, 0, 0);
                    if (handle.IsInvalid) continue;
                    var attr = new Attributes { Size = Marshal.SizeOf<Attributes>() };
                    if (!HidD_GetAttributes(handle, ref attr) || attr.Vid != vid || attr.Pid != pid) continue;
                    if (!HidD_GetPreparsedData(handle, out nint data)) continue;
                    try
                    {
                        if (HidP_GetCaps(data, out var caps) == HidSuccess)
                            results.Add(new HidEndpoint(path, caps.UsagePage, caps.Usage, caps.InputLength, caps.OutputLength, caps.FeatureLength));
                    }
                    finally { HidD_FreePreparsedData(data); }
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return results;
    }

    public static HidTransport? Open(DeviceInfo device, HidIdentity identity, byte inputReport, byte outputReport, int? expectedLength = null)
    {
        if (!identity.Matches(device)) return null;
        Guid guid = Pnp.HidInterface;
        nint set = SetupDiGetClassDevs(in guid, null, 0, 0x12);
        if (set == -1) return null;
        try
        {
            for (uint index = 0; ; index++)
            {
                var item = new InterfaceData { Size = Marshal.SizeOf<InterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, 0, in guid, index, ref item)) return null;
                var dev = new DeviceData { Size = Marshal.SizeOf<DeviceData>() };
                SetupDiGetDeviceInterfaceDetail(set, ref item, 0, 0, out int needed, 0);
                if (needed is <= 4 or > 32768) continue;
                nint detail = Marshal.AllocHGlobal(needed);
                try
                {
                    Marshal.WriteInt32(detail, nint.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailWithDevice(set, ref item, detail, needed, out _, ref dev) ||
                        !UnderDevice(dev.Node, device.UsbInstance!)) continue;
                    string? path = Marshal.PtrToStringUni(detail + sizeof(int));
                    if (path is null) continue;
                    var handle = CreateFile(path, 0xC0000000, 3, 0, 3, 0x40000000, 0);
                    if (handle.IsInvalid || !Matches(handle, identity, inputReport, outputReport, expectedLength, out var caps))
                    {
                        handle.Dispose();
                        continue;
                    }
                    try { return new HidTransport(handle, caps); }
                    catch { handle.Dispose(); throw; }
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    private static bool UnderDevice(uint node, string root)
    {
        for (int i = 0; i < 12; i++)
        {
            if (string.Equals(Pnp.Id(node), root, StringComparison.OrdinalIgnoreCase)) return true;
            if (Pnp.CM_Get_Parent(out node, node, 0) != 0) return false;
        }
        return false;
    }

    private static bool Matches(SafeFileHandle handle, HidIdentity identity, byte inputReport, byte outputReport, int? expectedLength, out Capabilities caps)
    {
        caps = default;
        var attributes = new Attributes { Size = Marshal.SizeOf<Attributes>() };
        if (!HidD_GetAttributes(handle, ref attributes) || attributes.Vid != identity.Vid || attributes.Pid != identity.Pid ||
            !HidD_GetPreparsedData(handle, out nint data)) return false;
        try
        {
            if (HidP_GetCaps(data, out caps) != HidSuccess || caps.UsagePage != identity.UsagePage || caps.Usage != identity.Usage ||
                caps.InputLength is < 2 or > 1024 || caps.OutputLength is < 2 or > 1024) return false;
            if (expectedLength is int exact && (caps.InputLength != exact || caps.OutputLength != exact)) return false;
            bool inputOk = inputReport == 0 || HidP_InitializeReportForID(0, inputReport, data, new byte[caps.InputLength], caps.InputLength) == HidSuccess;
            bool outputOk = outputReport == 0 || HidP_InitializeReportForID(1, outputReport, data, new byte[caps.OutputLength], caps.OutputLength) == HidSuccess;
            return inputOk && outputOk;
        }
        finally { HidD_FreePreparsedData(data); }
    }

    public async Task<byte[]?> ExchangeAsync(byte[] request, Func<byte[], bool> match, CancellationToken token, int timeoutMs = 650)
    {
        if (request.Length > outputLength) return null;
        byte[] output = new byte[outputLength];
        request.CopyTo(output, 0);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        try
        {
            await stream.WriteAsync(output, timeout.Token).ConfigureAwait(false);
            while (true)
            {
                int read = await stream.ReadAsync(input, timeout.Token).ConfigureAwait(false);
                if (read == 0) return null;
                var response = input[..read];
                if (match(response)) return response;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return null;
        }
    }

    public void Dispose() => stream.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceData { public int Size; public Guid Guid; public uint Flags; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceData { public int Size; public Guid Guid; public uint Node; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Attributes { public int Size; public ushort Vid, Pid, Version; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Capabilities
    {
        public ushort Usage, UsagePage, InputLength, OutputLength, FeatureLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort LinkCollectionNodes, InputButtonCaps, InputValueCaps, InputIndices,
            OutputButtonCaps, OutputValueCaps, OutputIndices, FeatureButtonCaps, FeatureValueCaps, FeatureIndices;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetupDiGetClassDevs(in Guid guid, string? enumerator, nint parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(nint set, nint device, in Guid guid, uint index, ref InterfaceData data);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(nint set, ref InterfaceData iface, nint detail, int size, out int needed, nint device);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailWithDevice(nint set, ref InterfaceData iface, nint detail, int size,
        out int needed, ref DeviceData device);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint mode, uint attributes, nint template);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetAttributes(SafeFileHandle device, ref Attributes attributes);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out nint data);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_FreePreparsedData(nint data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(nint data, out Capabilities caps);
    [DllImport("hid.dll")]
    private static extern int HidP_InitializeReportForID(int type, byte report, nint data, [Out] byte[] buffer, uint length);
}
