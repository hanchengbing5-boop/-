using System.Runtime.InteropServices;

namespace TrayLink.Native;

internal sealed class TrayWheelHook : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmMouseWheel = 0x020A;
    private readonly Func<int, int, int, bool> onWheel;
    private readonly LowLevelMouseProc proc;
    private nint hook;

    public TrayWheelHook(Func<int, int, int, bool> onWheel)
    {
        this.onWheel = onWheel;
        proc = Callback;
        hook = SetWindowsHookEx(WhMouseLl, proc, GetModuleHandle(null), 0);
    }

    private nint Callback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && wParam == WmMouseWheel)
        {
            var info = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
            nint tray = Win32.FindWindow("Shell_TrayWnd", null);
            if (tray != 0 && Win32.GetWindowRect(tray, out var rect) &&
                info.Pt.X >= rect.Left && info.Pt.X < rect.Right &&
                info.Pt.Y >= rect.Top && info.Pt.Y < rect.Bottom)
            {
                int delta = (short)((info.MouseData >> 16) & 0xFFFF);
                if (delta != 0 && onWheel(info.Pt.X, info.Pt.Y, delta))
                    return 1;
            }
        }
        return CallNextHookEx(hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (hook == 0) return;
        UnhookWindowsHookEx(hook);
        hook = 0;
    }

    private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public Win32.Point Pt;
        public uint MouseData, Flags, Time;
        public nuint ExtraInfo;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? module);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
}
