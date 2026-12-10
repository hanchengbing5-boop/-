using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TrayLink.Native;
using TrayLink.Services;

namespace TrayLink.UI.Flyouts;

internal sealed class FlyoutWindow : Window
{
    private readonly ThemeService theme;
    private readonly Border frame;
    private readonly ScrollViewer scroll;
    private Win32.Rect anchor;
    private bool closing;
    private long shownAt;

    public FlyoutWindow(ThemeService theme, string title)
    {
        this.theme = theme;
        Title = title;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Width = 396;
        SizeToContent = SizeToContent.Height;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        FontSize = 13;
        UseLayoutRounding = true;
        Foreground = new SolidColorBrush(theme.Ink);
        Background = new SolidColorBrush(theme.Surface);
        scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        frame = new Border { Child = scroll, Padding = new Thickness(16), BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(theme.Border), Background = new SolidColorBrush(theme.Surface) };
        Content = frame;
        KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            Close();
        };
        Closing += (_, _) => closing = true;
        Deactivated += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            if (!closing && !IsActive && Environment.TickCount64 - shownAt > 220) Close();
        }));
        SourceInitialized += (_, _) => ApplyBackdrop();
        SizeChanged += (_, _) => Reposition();
    }

    public void SetBody(UIElement body) => scroll.Content = body;

    public void ShowAt(Win32.Rect icon)
    {
        anchor = icon;
        shownAt = Environment.TickCount64;
        Opacity = 0;
        Show();
        Reposition();
        Opacity = 1;
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0) Win32.SetForegroundWindow(hwnd);
        Activate();
    }

    private void ApplyBackdrop()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        int dark = theme.Light ? 0 : 1;
        Win32.DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) return;
        int corner = 2, backdrop = 3;
        Win32.DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int));
        if (Win32.DwmSetWindowAttribute(hwnd, 38, ref backdrop, sizeof(int)) != 0) return;
        var margins = new Win32.Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        if (Win32.DwmExtendFrameIntoClientArea(hwnd, in margins) != 0) return;
        if (HwndSource.FromHwnd(hwnd) is { CompositionTarget: { } composition })
            composition.BackgroundColor = Colors.Transparent;
        Background = Brushes.Transparent;
        frame.Background = Brushes.Transparent;
        frame.CornerRadius = new CornerRadius(8);
    }

    private void Reposition()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || !Win32.GetWindowRect(hwnd, out var window)) return;
        var info = new Win32.MonitorInfo { Size = (uint)Marshal.SizeOf<Win32.MonitorInfo>() };
        nint monitor = Win32.MonitorFromRect(ref anchor, 2);
        if (!Win32.GetMonitorInfo(monitor, ref info)) return;

        uint targetDpi = Win32.GetDpiForWindow(hwnd);
        if (Win32.GetDpiForMonitor(monitor, 0, out uint monitorDpi, out _) == 0)
            targetDpi = monitorDpi;
        double scale = Math.Max(targetDpi, 96) / 96d;
        double heightLimit = Math.Max(120, (info.Work.Height - 24) / scale);
        if (MaxHeight != heightLimit) MaxHeight = heightLimit;
        double widthLimit = Math.Max(180, (info.Work.Width - 16) / scale);
        if (MaxWidth != widthLimit) MaxWidth = widthLimit;
        int gap = (int)Math.Round(8 * scale);
        int width = (int)Math.Round(Math.Min(ActualWidth, widthLimit) * scale);
        int height = (int)Math.Round(Math.Min(ActualHeight, heightLimit) * scale);
        if (width == 0 || height == 0) return;
        int x = anchor.X - width / 2, y = anchor.Top - height - gap;
        if (anchor.Right <= info.Work.Left)
        {
            x = anchor.Right + gap;
            y = anchor.Y - height / 2;
        }
        else if (anchor.Left >= info.Work.Right)
        {
            x = anchor.Left - width - gap;
            y = anchor.Y - height / 2;
        }
        else if (anchor.Bottom <= info.Work.Top || anchor.Y - info.Monitor.Top < 32 * scale)
        {
            y = anchor.Bottom + gap;
        }

        x = Math.Clamp(x, info.Work.Left, Math.Max(info.Work.Left, info.Work.Right - width));
        y = Math.Clamp(y, info.Work.Top, Math.Max(info.Work.Top, info.Work.Bottom - height));
        if (window.Left != x || window.Top != y)
            Win32.SetWindowPos(hwnd, 0, x, y, 0, 0, 0x0015);
    }
}
