# Enumerates HID collection metadata without report I/O.
[CmdletBinding()]
param([Parameter(Mandatory)][string[]] $VidPid)

$ErrorActionPreference = 'Stop'
foreach ($pair in $VidPid) {
    if ($pair -notmatch '^[0-9A-Fa-f]{4}:[0-9A-Fa-f]{4}$') { throw "Expected VID:PID, got $pair" }
}
if (-not ('TrayLink.HidCollectionReader' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TrayLink
{
    public static class HidCollectionReader
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Caps
        {
            public ushort Usage, Page, Input, Output, Feature;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst=17)] public ushort[] Reserved;
            public ushort Links, InButtons, InValues, InIndices, OutButtons, OutValues, OutIndices,
                FeatureButtons, FeatureValues, FeatureIndices;
        }

        public sealed class Row
        {
            public string Id { get; set; }
            public string Collection { get; set; }
            public string Product { get; set; }
            public string Manufacturer { get; set; }
            public string UsagePage { get; set; }
            public string Usage { get; set; }
            public ushort InputBytes { get; set; }
            public ushort OutputBytes { get; set; }
            public ushort FeatureBytes { get; set; }
            public string InputIds { get; set; }
            public string OutputIds { get; set; }
            public string FeatureIds { get; set; }
            public string Error { get; set; }
        }

        private const int HidSuccess = 0x00110000;
        // Both Windows HIDP_*_CAPS structs are 72 bytes and have ReportID at offset 2.
        private const int CapabilityBytes = 72, ReportIdOffset = 2;

        public static IEnumerable<Row> Enumerate(string[] pairs)
        {
            Guid guid = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030");
            char[] paths = new char[0];
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint size;
                if (CM_Get_Device_Interface_List_SizeW(out size, ref guid, null, 0) != 0)
                    throw new InvalidOperationException("Cannot size the present HID interface list");
                paths = new char[size];
                uint result = CM_Get_Device_Interface_ListW(ref guid, null, paths, size, 0);
                if (result == 0) break;
                if (result != 26 || attempt == 2) throw new InvalidOperationException("Cannot enumerate present HID interfaces");
            }

            foreach (string path in new string(paths).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (string pair in pairs)
                {
                    string key = "VID_" + pair.Substring(0, 4) + "&PID_" + pair.Substring(5);
                    if (path.IndexOf(key, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    yield return Read(path, pair.ToUpperInvariant(), path.Split('#')[1]);
                    break;
                }
            }
        }

        private static Row Read(string path, string id, string collection)
        {
            var row = new Row { Id = id, Collection = collection };
            // Desired access zero allows descriptor/attribute queries without opening any I/O stream.
            using (var handle = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                IntPtr data;
                if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out data))
                {
                    row.Error = "Open/descriptor error " + Marshal.GetLastWin32Error();
                    return row;
                }

                try
                {
                    Caps caps;
                    if (HidP_GetCaps(data, out caps) != HidSuccess)
                    {
                        row.Error = "HidP_GetCaps failed";
                        return row;
                    }
                    var text = new System.Text.StringBuilder(128);
                    if (HidD_GetManufacturerString(handle, text, 256)) row.Manufacturer = text.ToString();
                    text.Clear();
                    if (HidD_GetProductString(handle, text, 256)) row.Product = text.ToString();

                    row.UsagePage = caps.Page.ToString("X4"); row.Usage = caps.Usage.ToString("X4");
                    row.InputBytes = caps.Input; row.OutputBytes = caps.Output; row.FeatureBytes = caps.Feature;
                    row.InputIds = ReportIds(data, 0, caps.InButtons, caps.InValues);
                    row.OutputIds = ReportIds(data, 1, caps.OutButtons, caps.OutValues);
                    row.FeatureIds = ReportIds(data, 2, caps.FeatureButtons, caps.FeatureValues);
                }
                finally { HidD_FreePreparsedData(data); }
                return row;
            }
        }

        private static string ReportIds(IntPtr data, int type, ushort buttonCount, ushort valueCount)
        {
            var ids = new SortedSet<string>();
            Collect(data, type, buttonCount, true, ids);
            Collect(data, type, valueCount, false, ids);
            return string.Join(",", ids);
        }

        private static void Collect(IntPtr data, int type, ushort count, bool buttons, SortedSet<string> ids)
        {
            if (count == 0) return;
            IntPtr buffer = Marshal.AllocHGlobal(count * CapabilityBytes);
            try
            {
                ushort actual = count;
                int status = buttons ? HidP_GetButtonCaps(type, buffer, ref actual, data)
                    : HidP_GetValueCaps(type, buffer, ref actual, data);
                if (status != HidSuccess) { ids.Add("?"); return; }
                for (int i = 0; i < actual; i++)
                    ids.Add(Marshal.ReadByte(buffer, i * CapabilityBytes + ReportIdOffset).ToString("X2"));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        [DllImport("cfgmgr32", CharSet=CharSet.Unicode)]
        private static extern uint CM_Get_Device_Interface_List_SizeW(out uint size, ref Guid guid, string id, uint flags);
        [DllImport("cfgmgr32", CharSet=CharSet.Unicode)]
        private static extern uint CM_Get_Device_Interface_ListW(ref Guid guid, string id, [Out] char[] buffer, uint size, uint flags);
        [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("hid", SetLastError=true)] [return:MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
        [DllImport("hid")] [return:MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid", CharSet=CharSet.Unicode)] [return:MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetManufacturerString(SafeFileHandle handle, System.Text.StringBuilder buffer, uint length);
        [DllImport("hid", CharSet=CharSet.Unicode)] [return:MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetProductString(SafeFileHandle handle, System.Text.StringBuilder buffer, uint length);
        [DllImport("hid")] private static extern int HidP_GetCaps(IntPtr data, out Caps caps);
        [DllImport("hid")] private static extern int HidP_GetButtonCaps(int type, IntPtr caps, ref ushort count, IntPtr data);
        [DllImport("hid")] private static extern int HidP_GetValueCaps(int type, IntPtr caps, ref ushort count, IntPtr data);
    }
}
"@
}
[TrayLink.HidCollectionReader]::Enumerate($VidPid)
