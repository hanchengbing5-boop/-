using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TrayLink.Native;

internal sealed class MessageWindow : SynchronizationContext, IDisposable
{
    private const uint WorkMessage = 0x8002;
    private const string WindowClass = "TrayLink.NativeMessages";
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> work = new();
    private readonly WindowProcedure procedure;
    private readonly Func<uint, nint, nint, bool> message;
    private readonly Action<Exception> fault;
    private readonly nint module = GetModuleHandle(null);

    public MessageWindow(Func<uint, nint, nint, bool> message, Action<Exception> fault)
    {
        this.message = message;
        this.fault = fault;
        procedure = Dispatch;
        var definition = new WindowClassDefinition
        {
            Procedure = Marshal.GetFunctionPointerForDelegate(procedure),
            Instance = module,
            ClassName = WindowClass
        };
        if (RegisterClass(ref definition) == 0) throw new Win32Exception();
        Handle = CreateWindowEx(0, WindowClass, "TrayLink.Messages", 0x80000000, 0, 0, 0, 0, 0, 0, module, 0);
        if (Handle != 0) return;
        int error = Marshal.GetLastWin32Error();
        UnregisterClass(WindowClass, module);
        throw new Win32Exception(error);
    }

    public nint Handle { get; private set; }
    internal Func<Message, bool>? KeyboardFilter { get; set; }

    public override void Post(SendOrPostCallback callback, object? state)
    {
        work.Enqueue((callback, state));
        Win32.PostMessage(Handle, WorkMessage, 0, 0);
    }

    public void Enqueue(Action action) => Post(static state => ((Action)state!).Invoke(), action);

    private nint Dispatch(nint hwnd, uint id, nint wParam, nint lParam)
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            if (id == WorkMessage)
            {
                if (work.TryDequeue(out var pending)) pending.Callback(pending.State);
                return 0;
            }
            if (message(id, wParam, lParam)) return 0;
        }
        catch (Exception ex)
        {
            fault(ex);
            return 0;
        }
        finally { SetSynchronizationContext(previous); }
        return DefWindowProc(hwnd, id, wParam, lParam);
    }

    public int Run()
    {
        while (true)
        {
            int status = GetMessage(out var next, 0, 0, 0);
            if (status == -1) throw new Win32Exception();
            if (status == 0) return (int)next.WParam;
            if (next.Id is >= 0x100 and <= 0x109 && KeyboardFilter?.Invoke(next) == true) continue;
            TranslateMessage(in next);
            DispatchMessage(in next);
        }
    }

    public void Dispose()
    {
        nint hwnd = Handle;
        Handle = 0;
        if (hwnd != 0) DestroyWindow(hwnd);
        UnregisterClass(WindowClass, module);
        work.Clear();
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowProcedure(nint window, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassDefinition
    {
        public uint Style;
        public nint Procedure;
        public int ExtraClass, ExtraWindow;
        public nint Instance, Icon, Cursor, Background, MenuName;
        public string ClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Win32.Point Point;
        public uint Reserved;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? module);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClass(ref WindowClassDefinition definition);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string className, nint instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(uint extendedStyle,
        string className, string name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameters);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern int GetMessage(out Message message, nint window, uint first, uint last);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(in Message message);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DispatchMessage(in Message message);
    [DllImport("user32.dll")] internal static extern void PostQuitMessage(int exitCode);
}
