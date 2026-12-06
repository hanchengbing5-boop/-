using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TrayLink.Core.Config;
using TrayLink.Core.Models;
using TrayLink.Native;
using TrayLink.Services;

namespace TrayLink.UI.Overlay;

internal sealed class FloatingBarWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;

    private readonly ThemeService theme;
    private readonly AppConfigService config;
    private readonly TrayViewModel view;
    private readonly Func<DeviceInfo, string> extraInfo;
    private readonly Action<DeviceInfo, Win32.Rect> openDevice;
    private readonly Action<DeviceInfo, int> wheelDevice;
    private readonly Action openHub;
    private readonly Action openSettings;
    private readonly Action closeMode;
    private readonly Action exitApp;

    private readonly Border frame;
    private readonly StackPanel strip;
    private readonly DispatcherTimer fullscreenTimer;
    private Point dragStart;
    private bool dragging, dragged, hiddenByFullscreen, positioned;

    public FloatingBarWindow(ThemeService theme, AppConfigService config, TrayViewModel view,
        Func<DeviceInfo, string> extraInfo, Action<DeviceInfo, Win32.Rect> openDevice,
        Action<DeviceInfo, int> wheelDevice, Action openHub, Action openSettings, Action closeMode, Action exitApp)
    {
        this.theme = theme;
        this.config = config;
        this.view = view;
        this.extraInfo = extraInfo;
        this.openDevice = openDevice;
        this.wheelDevice = wheelDevice;
        this.openHub = openHub;
        this.openSettings = openSettings;
        this.closeMode = closeMode;
        this.exitApp = exitApp;

        Title = "TrayLink 浮窗";
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        FontSize = 12;
        UseLayoutRounding = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;

        strip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        frame = new Border
        {
            Child = strip,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 4, 7, 4),
            SnapsToDevicePixels = true
        };
        Content = frame;

        fullscreenTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        fullscreenTimer.Tick += (_, _) => CheckFullscreen();

        SourceInitialized += (_, _) => ApplyWindowStyles();
        Loaded += (_, _) =>
        {
            ApplyTheme();
            Rebuild();
            RestorePosition();
            view.PropertyChanged += OnViewChanged;
            config.Changed += OnConfigChanged;
            fullscreenTimer.Start();
        };
        Closed += (_, _) =>
        {
            fullscreenTimer.Stop();
            view.PropertyChanged -= OnViewChanged;
            config.Changed -= OnConfigChanged;
        };
        SizeChanged += (_, _) =>
        {
            if (positioned && !dragging) ClampToWorkArea();
        };
        PreviewMouseLeftButtonDown += OnMouseDown;
        PreviewMouseMove += OnMouseMove;
        PreviewMouseLeftButtonUp += OnMouseUp;
        MouseRightButtonUp += (_, _) => ShowContextMenu();
    }

    public void RefreshTheme()
    {
        ApplyTheme();
        Rebuild();
    }

    private void ApplyWindowStyles()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        long exStyle = Win32.GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        Win32.SetWindowLongPtr(hwnd, GwlExStyle, new nint(exStyle | WsExToolWindow | WsExNoActivate));
        int dark = theme.Light ? 0 : 1;
        Win32.DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
    }

    private void ApplyTheme()
    {
        Ui.ApplyTheme(this, theme);
        Foreground = new SolidColorBrush(theme.Ink);
        Color bg = theme.Light ? Color.FromArgb(232, 246, 246, 248) : Color.FromArgb(228, 30, 32, 36);
        Color border = theme.Light ? Color.FromArgb(90, 0, 0, 0) : Color.FromArgb(72, 255, 255, 255);
        frame.Background = new SolidColorBrush(bg);
        frame.BorderBrush = new SolidColorBrush(border);
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            int dark = theme.Light ? 0 : 1;
            Win32.DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        }
    }

    private void OnViewChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(TrayViewModel.Devices) or nameof(TrayViewModel.Selected))
            Dispatcher.BeginInvoke(Rebuild);
    }

    private void OnConfigChanged() => Dispatcher.BeginInvoke(Rebuild);

    public void Rebuild()
    {
        strip.Children.Clear();
        var disabled = config.Current.DisabledSlots;
        var items = view.Devices
            .Where(device => device.Slot != Slot.Hub && !disabled.Contains(device.Slot))
            .OrderBy(device => device.Slot)
            .ThenBy(device => device.Name)
            .ToArray();

        if (items.Length == 0)
        {
            var empty = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 2, 4, 2) };
            empty.Children.Add(new System.Windows.Shapes.Path
            {
                Data = DeviceIcon.Shape(DeviceKind.Hub),
                Stroke = new SolidColorBrush(theme.Secondary),
                StrokeThickness = 1.5, Width = 14, Height = 14, Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center
            });
            empty.Children.Add(new TextBlock
            {
                Text = "TrayLink · 无外设",
                Foreground = new SolidColorBrush(theme.Secondary),
                VerticalAlignment = VerticalAlignment.Center
            });
            empty.Cursor = Cursors.Hand;
            empty.MouseLeftButtonUp += (_, args) =>
            {
                if (dragged) return;
                args.Handled = true;
                openHub();
            };
            strip.Children.Add(empty);
            return;
        }

        for (int i = 0; i < items.Length; i++)
        {
            if (i > 0)
            {
                strip.Children.Add(new Border
                {
                    Width = 1, Height = 16, Margin = new Thickness(6, 0, 6, 0),
                    Background = new SolidColorBrush(theme.Light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(45, 255, 255, 255)),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            strip.Children.Add(BuildChip(items[i]));
        }
    }

    private FrameworkElement BuildChip(DeviceInfo device)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        // Device icon + connection badge dot
        var iconGrid = new Grid { Width = 18, Height = 18, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        iconGrid.Children.Add(new System.Windows.Shapes.Path
        {
            Data = DeviceIcon.Shape(device.Kind),
            Stroke = new SolidColorBrush(device.Offline ? theme.Secondary : theme.Ink),
            Opacity = device.Offline ? 0.55 : 1.0,
            StrokeThickness = 1.55, Width = 16, Height = 16, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        });
        var badgeBrush = device.Offline
            ? new SolidColorBrush(Color.FromRgb(148, 163, 184))
            : DeviceIcon.Badge(device.Connection);
        iconGrid.Children.Add(new Ellipse
        {
            Width = 6, Height = 6, Fill = badgeBrush,
            Stroke = frame.Background, StrokeThickness = 0.8,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom
        });
        row.Children.Add(iconGrid);

        // Name
        string shortName = device.Name.Length > 18 ? device.Name[..17] + "…" : device.Name;
        row.Children.Add(new TextBlock
        {
            Text = shortName,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(device.Offline ? theme.Secondary : theme.Ink),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });

        // Rich inline metrics next to the icon & name
        string summary = FormatSummary(device);
        if (!string.IsNullOrEmpty(summary))
        {
            Brush metaBrush = !device.Offline && device.Battery is <= 20
                ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
                : new SolidColorBrush(theme.Secondary);
            row.Children.Add(new TextBlock
            {
                Text = summary,
                Foreground = metaBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var chip = new Border
        {
            Child = row,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(5, 3, 5, 3),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = device.Details
        };
        chip.MouseEnter += (_, _) =>
            chip.Background = new SolidColorBrush(theme.Light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(26, 255, 255, 255));
        chip.MouseLeave += (_, _) => chip.Background = Brushes.Transparent;
        chip.MouseLeftButtonUp += (_, args) =>
        {
            if (dragged) return;
            args.Handled = true;
            openDevice(device, ScreenBounds(chip));
        };
        chip.MouseWheel += (_, args) =>
        {
            if (args.Delta == 0) return;
            args.Handled = true;
            wheelDevice(device, args.Delta);
        };
        return chip;
    }

    private string FormatSummary(DeviceInfo device)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(device.ConnectionLabel))
            parts.Add(device.ConnectionLabel);

        if (device.Offline)
        {
            parts.Add("已休眠");
        }
        else
        {
            if (device.Battery is int battery) parts.Add($"{battery}%");
            if (device.Dpi is int dpi) parts.Add($"{dpi} DPI");
            else
            {
                string extra = extraInfo(device);
                if (!string.IsNullOrWhiteSpace(extra)) parts.Add(extra);
            }
            if (device.Muted) parts.Add("静音");
            else if (device.Volume is int volume) parts.Add($"{volume}%");
            if (device.CanEject) parts.Add("可弹出");
        }
        return string.Join(" · ", parts);
    }

    private Win32.Rect ScreenBounds(FrameworkElement element)
    {
        Point topLeft = element.PointToScreen(new Point(0, 0));
        Point bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
        return new Win32.Rect
        {
            Left = (int)Math.Round(topLeft.X),
            Top = (int)Math.Round(topLeft.Y),
            Right = (int)Math.Round(bottomRight.X),
            Bottom = (int)Math.Round(bottomRight.Y)
        };
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        dragged = false;
        if (config.Current.FloatingLocked) return;
        dragStart = e.GetPosition(this);
        dragging = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!dragging || e.LeftButton != MouseButtonState.Pressed) return;
        Point current = e.GetPosition(this);
        if (!dragged && (Math.Abs(current.X - dragStart.X) > 4 || Math.Abs(current.Y - dragStart.Y) > 4))
        {
            dragged = true;
            CaptureMouse();
        }
        if (dragged)
        {
            Left += current.X - dragStart.X;
            Top += current.Y - dragStart.Y;
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (dragged)
        {
            ClampToWorkArea();
            SavePosition();
            e.Handled = true;
        }
    }

    private void RestorePosition()
    {
        UpdateLayout();
        if (config.Current.FloatingX is double x && config.Current.FloatingY is double y)
        {
            Left = x;
            Top = y;
        }
        else
        {
            ResetToBottomRight();
        }
        positioned = true;
        ClampToWorkArea();
    }

    private void ResetToBottomRight()
    {
        Rect work = SystemParameters.WorkArea;
        Left = work.Right - ActualWidth - 12;
        Top = work.Bottom - ActualHeight - 10;
    }

    private void ClampToWorkArea()
    {
        Rect work = SystemParameters.WorkArea;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        double maxX = Math.Max(work.Left, work.Right - ActualWidth);
        double maxY = Math.Max(work.Top, work.Bottom - ActualHeight);
        Left = Math.Clamp(Left, work.Left, maxX);
        Top = Math.Clamp(Top, work.Top, maxY);
    }

    private void SavePosition()
    {
        try
        {
            config.Save(config.Current with { FloatingX = Math.Round(Left), FloatingY = Math.Round(Top) });
        }
        catch { }
    }

    private void ShowContextMenu()
    {
        var menu = new ContextMenu();
        var reset = new MenuItem { Header = "重置到右下角" };
        reset.Click += (_, _) =>
        {
            ResetToBottomRight();
            SavePosition();
        };
        var lockItem = new MenuItem { Header = "锁定浮窗位置", IsCheckable = true, IsChecked = config.Current.FloatingLocked };
        lockItem.Click += (_, _) =>
        {
            try { config.Save(config.Current with { FloatingLocked = !config.Current.FloatingLocked }); } catch { }
        };
        var hub = new MenuItem { Header = "打开总览" };
        hub.Click += (_, _) => openHub();
        var settings = new MenuItem { Header = "设置" };
        settings.Click += (_, _) => openSettings();
        var close = new MenuItem { Header = "关闭浮窗模式" };
        close.Click += (_, _) => closeMode();
        var exit = new MenuItem { Header = "退出 TrayLink" };
        exit.Click += (_, _) => exitApp();

        menu.Items.Add(reset);
        menu.Items.Add(lockItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(hub);
        menu.Items.Add(settings);
        menu.Items.Add(close);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);
        menu.IsOpen = true;
    }

    private void CheckFullscreen()
    {
        nint fg = Win32.GetForegroundWindow();
        if (fg == 0 || fg == new WindowInteropHelper(this).Handle) return;
        var cls = new StringBuilder(64);
        _ = Win32.GetClassName(fg, cls, cls.Capacity);
        string className = cls.ToString();
        bool isDesktop = className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
        bool fullscreen = false;
        if (!isDesktop && Win32.GetWindowRect(fg, out var winRect))
        {
            var info = new Win32.MonitorInfo { Size = (uint)Marshal.SizeOf<Win32.MonitorInfo>() };
            nint monitor = Win32.MonitorFromWindow(fg, 2);
            if (Win32.GetMonitorInfo(monitor, ref info))
            {
                fullscreen = winRect.Left <= info.Monitor.Left && winRect.Top <= info.Monitor.Top &&
                    winRect.Right >= info.Monitor.Right && winRect.Bottom >= info.Monitor.Bottom;
            }
        }
        if (fullscreen && !hiddenByFullscreen)
        {
            hiddenByFullscreen = true;
            Visibility = Visibility.Hidden;
        }
        else if (!fullscreen && hiddenByFullscreen)
        {
            hiddenByFullscreen = false;
            Visibility = Visibility.Visible;
        }
    }
}
