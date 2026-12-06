using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Controls.Primitives;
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
    private readonly Action<DeviceInfo, Win32.Rect, bool> openDevice;
    private readonly Action<DeviceInfo, int> wheelDevice;
    private readonly Action openHub;
    private readonly Action openSettings;
    private readonly Action closeMode;
    private readonly Action exitApp;

    private readonly Border frame;
    private readonly WrapPanel strip;
    private readonly DispatcherTimer fullscreenTimer;
    private Point dragStart;
    private bool dragging, dragged, hiddenByFullscreen, positioned;

    public FloatingBarWindow(ThemeService theme, AppConfigService config, TrayViewModel view,
        Func<DeviceInfo, string> extraInfo, Action<DeviceInfo, Win32.Rect, bool> openDevice,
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
        MaxWidth = Math.Min(850, SystemParameters.WorkArea.Width - 20);
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        FontSize = 12;
        UseLayoutRounding = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;

        strip = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        frame = new Border
        {
            Child = strip,
            CornerRadius = new CornerRadius(11),
            Margin = new Thickness(10, 7, 10, 12),
            Effect = new DropShadowEffect { BlurRadius = 17, ShadowDepth = 4, Opacity = .30, Direction = 270 },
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
        MouseRightButtonUp += (_, _) => ShowContextMenu(frame);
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
        Color bg = theme.Light ? Color.FromArgb(249, 248, 249, 251) : Color.FromArgb(245, 32, 34, 39);
        Color border = theme.Light ? Color.FromArgb(48, 38, 40, 51) : Color.FromArgb(65, 231, 235, 250);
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
        if (args.PropertyName == nameof(TrayViewModel.Selected))
            Dispatcher.BeginInvoke(Rebuild);
    }

    private void OnConfigChanged() => Dispatcher.BeginInvoke(Rebuild);

    public void Rebuild()
    {
        strip.Children.Clear();
        var disabled = config.Current.DisabledSlots;
        var items = view.Selected.Values.Where(device => !disabled.Contains(device.Slot))
            .OrderBy(device => device.Slot).ToArray();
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

        foreach (var device in items)
        {
            var alternatives = view.Devices.Where(candidate => candidate.Slot == device.Slot).ToArray();
            var cluster = new StackPanel { Orientation = Orientation.Horizontal };
            if (strip.Children.Count > 0)
                cluster.Children.Add(new Border { Width = 1, Height = 16, VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(theme.Divider), Margin = new Thickness(3, 0, 3, 0) });
            cluster.Children.Add(BuildChip(device, alternatives));
            strip.Children.Add(cluster);
        }
    }

    private FrameworkElement BuildChip(DeviceInfo device, DeviceInfo[] alternatives)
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
        int[] characters = StringInfo.ParseCombiningCharacters(device.Name);
        string shortName = characters.Length > 16 ? device.Name[..characters[15]] + "…" : device.Name;
        row.Children.Add(new TextBlock
        {
            Text = shortName, MaxWidth = 100, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(device.Offline ? theme.Secondary : theme.Ink),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });

        // Rich inline metrics next to the icon & name
        string summary = FormatSummary(device);
        if (!string.IsNullOrEmpty(summary))
        {
            Brush metaBrush = !device.Offline && device.Charging
                ? new SolidColorBrush(Color.FromRgb(34, 197, 94))
                : !device.Offline && device.Battery is <= 20
                    ? new SolidColorBrush(theme.Danger)
                    : new SolidColorBrush(theme.Secondary);
            row.Children.Add(new TextBlock
            {
                Text = summary,
                Foreground = metaBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        if (alternatives.Length > 1)
        {
            var badge = new Border { Margin = new Thickness(5, 0, 0, 0), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(4, 1, 4, 1), Background = new SolidColorBrush(theme.CardHover),
                VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock
                {
                    Text = $"+{alternatives.Length - 1}", Foreground = new SolidColorBrush(theme.Secondary),
                    FontSize = 10, FontWeight = FontWeights.SemiBold
                } };
            row.Children.Add(badge);
        }
        var chip = new Border
        {
            Child = row,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(5, 3, 5, 3),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = device.Details, Margin = new Thickness(1)
        };
        chip.MouseEnter += (_, _) =>
            chip.Background = new SolidColorBrush(theme.CardHover);
        chip.MouseLeave += (_, _) => chip.Background = Brushes.Transparent;
        chip.MouseLeftButtonUp += (_, args) =>
        {
            if (dragged) return;
            args.Handled = true;
            openDevice(device, ScreenBounds(chip), true);
        };
        chip.MouseWheel += (_, args) =>
        {
            if (args.Delta == 0) return;
            args.Handled = true;
            wheelDevice(device, args.Delta);
        };
        chip.MouseRightButtonUp += (_, args) =>
        {
            args.Handled = true;
            ShowContextMenu(chip, alternatives);
        };
        return chip;
    }

    private string FormatSummary(DeviceInfo device)
    {
        var parts = new List<string>();
        if (device.Kind == DeviceKind.PhoneAudio) parts.Add("接收中");
        else if (!string.IsNullOrWhiteSpace(device.ConnectionLabel))
            parts.Add(device.ConnectionLabel);

        if (device.Offline)
        {
            parts.Add("已休眠");
        }
        else
        {
            if (device.Battery is int battery) parts.Add(device.Charging ? $"{battery}% ⚡" : $"{battery}%");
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
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        Rect work = CurrentMonitorWorkArea();
        double maxX = Math.Max(work.Left, work.Right - ActualWidth);
        double maxY = Math.Max(work.Top, work.Bottom - ActualHeight);
        Left = Math.Clamp(Left, work.Left, maxX);
        Top = Math.Clamp(Top, work.Top, maxY);
    }

    private Rect CurrentMonitorWorkArea()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            var info = new Win32.MonitorInfo { Size = (uint)Marshal.SizeOf<Win32.MonitorInfo>() };
            nint monitor = Win32.MonitorFromWindow(hwnd, 2);
            if (monitor != 0 && Win32.GetMonitorInfo(monitor, ref info))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                return new Rect(
                    info.Work.Left / sx,
                    info.Work.Top / sy,
                    (info.Work.Right - info.Work.Left) / sx,
                    (info.Work.Bottom - info.Work.Top) / sy);
            }
        }
        return SystemParameters.WorkArea;
    }

    private void SavePosition()
    {
        try
        {
            config.Save(config.Current with { FloatingX = Math.Round(Left), FloatingY = Math.Round(Top) });
        }
        catch { }
    }

    private void ShowContextMenu(FrameworkElement target, DeviceInfo[]? alternatives = null)
    {
        var menu = Ui.ContextMenu(theme);
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.MousePoint;
        if (alternatives is { Length: > 1 })
        {
            var bounds = ScreenBounds(target);
            menu.Items.Add(new MenuItem { Header = "切换该槽位设备", IsEnabled = false });
            foreach (var listed in alternatives)
            {
                bool selected = view.Selected.GetValueOrDefault(listed.Slot)?.Id == listed.Id;
                menu.Items.Add(Ui.MenuItem(listed.Name, () =>
                {
                    var current = view.Devices.FirstOrDefault(item => item.Id == listed.Id);
                    if (current is not null) openDevice(current, bounds, false);
                }, selected));
            }
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(Ui.MenuItem("锁定浮窗位置", () =>
        {
            try { config.Save(config.Current with { FloatingLocked = !config.Current.FloatingLocked }); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning(ex.Message);
            }
        }, config.Current.FloatingLocked));
        menu.Items.Add(Ui.MenuItem("重置到右下角", () => { ResetToBottomRight(); SavePosition(); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Ui.MenuItem("打开总览", openHub));
        menu.Items.Add(Ui.MenuItem("设置", openSettings));
        menu.Items.Add(Ui.MenuItem("关闭浮窗模式", closeMode));
        menu.Items.Add(new Separator());
        menu.Items.Add(Ui.MenuItem("退出 TrayLink", exitApp));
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
