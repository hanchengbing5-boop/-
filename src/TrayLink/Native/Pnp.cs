using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace TrayLink.Native;

internal static class Pnp
{
    private const string Cfg = "cfgmgr32.dll";
    private const uint Present = 0x100, BufferSmall = 0x1A;
    internal static readonly Guid HidInterface = new("4D1E55B2-F16F-11CF-88CB-001111000030");
    internal static readonly Guid UsbInterface = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");
    internal static readonly PropertyKey ContainerId = new(new("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);
    private static readonly PropertyKey LocalMachineContainer = new(ContainerId.Format, 4);
    private static readonly PropertyKey BusReportedDeviceDesc = new(new("540B947E-8B40-45BC-A8A2-6A0B894CBDA2"), 4);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct PropertyKey(Guid Format, uint Id);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceBroadcast { public int Size, Type, Reserved; public Guid Class; public ushort Name; }

    [DllImport("user32.dll", EntryPoint = "RegisterDeviceNotificationW", SetLastError = true)]
    private static extern nint RegisterDeviceNotification(nint hwnd, ref DeviceBroadcast filter, uint flags);
    [DllImport("user32.dll")] internal static extern bool UnregisterDeviceNotification(nint handle);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_ID_List_SizeW(out uint size, string? filter, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_ID_ListW(string? filter, [Out] char[] buffer, uint length, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] internal static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport(Cfg)] internal static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_IDW(uint node, StringBuilder buffer, uint length, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type, [Out] byte[] data, ref uint length, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Get_DevNode_PropertyW(uint node, in PropertyKey key, out uint type, [Out] byte[] data, ref uint length, uint flags);
    [DllImport(Cfg, CharSet = CharSet.Unicode)] private static extern uint CM_Request_Device_EjectW(uint node, out uint veto, StringBuilder detail, uint length, uint flags);

    internal static nint Register(nint hwnd, Guid guid)
    {
        var filter = new DeviceBroadcast { Size = Marshal.SizeOf<DeviceBroadcast>(), Type = 5, Class = guid };
        return RegisterDeviceNotification(hwnd, ref filter, 0);
    }

    internal static string[] PresentIds(string? enumerator = null)
    {
        uint flags = Present | (enumerator is null ? 0u : 1u);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Check(CM_Get_Device_ID_List_SizeW(out uint size, enumerator, flags));
            var buffer = new char[checked((int)size)];
            uint result = CM_Get_Device_ID_ListW(enumerator, buffer, size, flags);
            if (result == BufferSmall) continue;
            Check(result);
            return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }

        throw new InvalidOperationException("PnP 快照在枚举期间连续变化。");
    }

    internal static string Id(uint node)
    {
        var buffer = new StringBuilder(256);
        return CM_Get_Device_IDW(node, buffer, (uint)buffer.Capacity, 0) == 0 ? buffer.ToString() : "";
    }

    internal static string? Text(uint node, uint property)
    {
        byte[] buffer = new byte[512];
        uint size = (uint)buffer.Length;
        uint result = CM_Get_DevNode_Registry_PropertyW(node, property, out _, buffer, ref size, 0);
        if (result == BufferSmall && size <= 32768)
        {
            buffer = new byte[size];
            result = CM_Get_DevNode_Registry_PropertyW(node, property, out _, buffer, ref size, 0);
        }
        return result == 0 ? Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0') : null;
    }

    internal static string? Container(uint node)
    {
        byte[]? value = Property(node, ContainerId, out uint type);
        if (value?.Length != 16 || type != 13) return null;
        Guid guid = new(value);
        return guid == Guid.Empty || guid == new Guid("00000000-0000-0000-FFFF-FFFFFFFFFFFF") ? null : guid.ToString();
    }

    internal static bool IsInLocalMachineContainer(uint node) =>
        Property(node, LocalMachineContainer, out uint type) is [0xFF] && type == 0x11;

    internal static string? BusReportedName(uint node)
    {
        byte[]? bytes = Property(node, BusReportedDeviceDesc, out uint type);
        return type == 0x12 && bytes is { Length: > 2 }
            ? Encoding.Unicode.GetString(bytes).TrimEnd('\0').Trim() : null;
    }

    internal static byte[]? Property(uint node, in PropertyKey key, out uint type)
    {
        var buffer = new byte[64];
        uint size = (uint)buffer.Length;
        uint result = CM_Get_DevNode_PropertyW(node, key, out type, buffer, ref size, 0);
        if (result == BufferSmall && size <= 32768)
        {
            buffer = new byte[size];
            result = CM_Get_DevNode_PropertyW(node, key, out type, buffer, ref size, 0);
        }
        return result == 0 ? buffer[..(int)size] : null;
    }

    internal static string? Eject(string id)
    {
        if (CM_Locate_DevNodeW(out uint node, id, 0) != 0) return "该 USB 设备已断开。";
        var detail = new StringBuilder(260);
        uint result = CM_Request_Device_EjectW(node, out uint veto, detail, (uint)detail.Capacity, 0);
        if (result == 0) return null;
        return $"Windows 拒绝弹出（0x{result:X}，否决类型 {veto}）。{(detail.Length > 0 ? $"占用来源：{detail}" : "")}";
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new Win32Exception($"Configuration Manager 返回 0x{result:X}。");
    }
}
