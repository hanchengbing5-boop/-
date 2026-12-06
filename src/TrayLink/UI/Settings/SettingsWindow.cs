using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using TrayLink.Core.Config;
using TrayLink.Core.Models;
using TrayLink.Native;
using TrayLink.Services;
using TrayLink.Tray;

namespace TrayLink.UI.Settings;

internal sealed class SettingsWindow : Window
{
    private readonly TabControl tabs;

    public SettingsWindow(ThemeService theme, AppConfigService config, TrayViewModel view, AppLog log,
        Action enterPin, Action taskbarSettings, Action<DeviceInfo> edit, Func<FrameworkElement> phonePanel)
    {
        Title = "TrayLink 设置";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Width = 622;
        Height = 620;
        MinWidth = 490;
        MinHeight = 450;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");
        FontSize = 13;
        Foreground = new SolidColorBrush(theme.Ink);
        Background = new SolidColorBrush(theme.Surface);
        Ui.ApplyTheme(this, theme);
        SourceInitialized += (_, _) =>
        {
            int dark = theme.Light ? 0 : 1;
            Win32.DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };

        tabs = Ui.Tabs();
        tabs.Margin = new Thickness(18, 13, 18, 15);
        var general = new StackPanel { Margin = new Thickness(0, 0, 5, 0) };
        general.Children.Add(Ui.SettingsSection("Windows 与桌面", out var desktop));
        general.Children.Add(Ui.SettingsSection("托盘槽位", out var trayOptions));
        general.Children.Add(Ui.SettingsSection("输入与快捷操作", out var input));
        var state = Ui.Feedback();
        var startup = AddToggle(desktop, "登录 Windows 后启动", AppConfigService.StartupEnabled);
        startup.Click += (_, _) =>
        {
            bool requested = startup.IsChecked == true;
            if (!Try(() => AppConfigService.SetStartup(requested))) startup.IsChecked = !requested;
        };

        var hub = AddToggle(desktop, "始终显示总览图标", config.Current.AlwaysShowHub);
        var floatingBar = AddToggle(desktop, "桌面常驻浮窗", config.Current.FloatingBar);
        var floatingLocked = AddToggle(desktop, "锁定浮窗位置", config.Current.FloatingLocked);
        var writes = AddToggle(input, "允许修改白名单鼠标的硬件参数", config.Current.HardwareWrites);
        var fallbackAnalog = AddToggle(input, "3.5mm 插孔兼容兜底（无插入检测声卡按名称识别耳机）", config.Current.FallbackAnalogAudio);
        var toggles = new Dictionary<Slot, CheckBox>();
        foreach (var (slot, label) in TraySlotManager.Names.Where(pair => pair.Key != Slot.Hub))
            toggles[slot] = AddToggle(trayOptions, label, !config.Current.DisabledSlots.Contains(slot));

        var pin = new WrapPanel { Margin = new Thickness(0, 3, 0, 13) };
        pin.Children.Add(Ui.Button("开始固定引导", enterPin));
        pin.Children.Add(Ui.Button("打开任务栏设置", taskbarSettings));
        trayOptions.Children.Add(pin);

        var mouseMiddle = AddToggle(input, "鼠标 · 循环切换档位", config.Current.MouseMiddle == MiddleClickAction.CycleMouse);
        var audioMiddle = AddToggle(input, "音频 · 静音 / 取消静音", config.Current.AudioMiddle == MiddleClickAction.ToggleMute);
        input.Children.Add(Ui.Text("指针速度预设（3–4 个互异的 1–20 数值，用空格分隔）", 12));
        var speeds = Ui.Input(string.Join(" ", config.Current.SpeedPresets));
        speeds.MaxLength = 24;
        speeds.Width = 180;
        speeds.HorizontalAlignment = HorizontalAlignment.Left;
        input.Children.Add(speeds);
        general.Children.Add(Ui.PrimaryButton("保存设置", () =>
        {
            var items = speeds.Text.Split([' ', ',', '，', ';'], StringSplitOptions.RemoveEmptyEntries);
            var values = items.Select(part => int.TryParse(part, out int value) ? value : 0).ToArray();
            if (values.Length is < 3 or > 4 || values.Distinct().Count() != values.Length || values.Any(value => value is < 1 or > 20))
            {
                state.Text = "请输入 3 或 4 个互异的 1–20 数值。";
                return;
            }
            if (Try(() => config.Save(config.Current with
            {
                AlwaysShowHub = hub.IsChecked == true,
                FloatingBar = floatingBar.IsChecked == true,
                FloatingLocked = floatingLocked.IsChecked == true,
                DisabledSlots = toggles.Where(pair => pair.Value.IsChecked != true).Select(pair => pair.Key).ToArray(),
                HardwareWrites = writes.IsChecked == true, SpeedPresets = values,
                FallbackAnalogAudio = fallbackAnalog.IsChecked == true,
                MouseMiddle = mouseMiddle.IsChecked == true ? MiddleClickAction.CycleMouse : MiddleClickAction.None,
                AudioMiddle = audioMiddle.IsChecked == true ? MiddleClickAction.ToggleMute : MiddleClickAction.None
            }))) state.Text = "设置已保存。";
        }));
        general.Children.Add(state);
        tabs.Items.Add(new TabItem { Header = "常规", Content = new ScrollViewer { Content = general, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });

        var devicePanel = new DockPanel();
        var devices = Ui.DeviceList();
        devices.ItemsSource = view.Devices;
        devices.MinHeight = 140;
        var deviceActions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var editButton = Ui.Button("标记 / 编辑 2.4G 设备", () =>
        {
            if (devices.SelectedItem is DeviceInfo device && device.UsbInstance is not null) edit(device);
        });
        editButton.IsEnabled = false;
        devices.SelectionChanged += (_, _) => editButton.IsEnabled = devices.SelectedItem is DeviceInfo { UsbInstance: not null };
        devices.MouseDoubleClick += (_, _) =>
        {
            if (devices.SelectedItem is DeviceInfo { UsbInstance: not null } device) edit(device);
        };
        var deviceMenu = Ui.ContextMenu(theme);
        deviceMenu.Items.Add(Ui.MenuItem("标记 / 编辑 2.4G 设备", () =>
        {
            if (devices.SelectedItem is DeviceInfo { UsbInstance: not null } device) edit(device);
        }));
        devices.ContextMenu = deviceMenu;
        devices.ContextMenuOpening += (_, _) => Ui.ApplyTheme(deviceMenu, theme);
        devices.ContextMenuOpening += (_, args) =>
        {
            if (devices.SelectedItem is not DeviceInfo { UsbInstance: not null }) args.Handled = true;
        };
        devices.PreviewMouseRightButtonDown += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject origin &&
                ItemsControl.ContainerFromElement(devices, origin) is ListBoxItem item) item.IsSelected = true;
        };
        deviceActions.Children.Add(editButton);
        DockPanel.SetDock(deviceActions, Dock.Bottom);
        devicePanel.Children.Add(deviceActions);
        devicePanel.Children.Add(devices);
        tabs.Items.Add(new TabItem { Header = "设备", Content = devicePanel });
        System.ComponentModel.PropertyChangedEventHandler update = (_, args) =>
        {
            if (args.PropertyName != nameof(TrayViewModel.Devices)) return;
            string? selected = (devices.SelectedItem as DeviceInfo)?.Id;
            devices.ItemsSource = view.Devices;
            devices.SelectedItem = view.Devices.FirstOrDefault(device => device.Id == selected);
        };
        view.PropertyChanged += update;
        Closed += (_, _) => view.PropertyChanged -= update;

        var logPanel = new DockPanel();
        var logBox = Ui.Input(log.Read());
        logBox.IsReadOnly = true;
        logBox.TextWrapping = TextWrapping.Wrap;
        logBox.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI");
        logBox.VerticalContentAlignment = VerticalAlignment.Top;
        logBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        var logActions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var logStatus = Ui.Feedback();
        logActions.Children.Add(Ui.Button("刷新", () => logBox.Text = log.Read()));
        logActions.Children.Add(Ui.Button("导出日志", () =>
        {
            var dialog = new SaveFileDialog { Filter = "日志文件 (*.log)|*.log|文本文件 (*.txt)|*.txt", FileName = "TrayLink.log" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                File.WriteAllText(dialog.FileName, log.Read());
                logStatus.Text = "日志已导出。";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logStatus.Text = $"导出失败：{ex.Message}";
            }
        }));
        logActions.Children.Add(logStatus);
        DockPanel.SetDock(logActions, Dock.Bottom);
        logPanel.Children.Add(logActions);
        logPanel.Children.Add(logBox);
        var phoneTab = new TabItem { Header = "手机音频" };
        tabs.SelectionChanged += (_, args) =>
        {
            if (args.Source != tabs || tabs.SelectedItem != phoneTab) return;
            phoneTab.Content ??= new ScrollViewer
            {
                Content = PhoneSettings(config, phonePanel()), VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
        };
        tabs.Items.Add(phoneTab);
        tabs.Items.Add(new TabItem { Header = "日志", Content = logPanel });
        Content = tabs;

        bool Try(Action action)
        {
            try { action(); return true; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                state.Text = $"无法保存：{ex.Message}";
                Trace.TraceWarning(state.Text);
                return false;
            }
        }
    }

    public void RefreshTheme(ThemeService theme)
    {
        Ui.ApplyTheme(this, theme);
        Foreground = new SolidColorBrush(theme.Ink);
        Background = new SolidColorBrush(theme.Surface);
        nint hwnd = new WindowInteropHelper(this).Handle;
        int dark = theme.Light ? 0 : 1;
        if (hwnd != 0) Win32.DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
    }

    private static FrameworkElement PhoneSettings(AppConfigService config, FrameworkElement connection)
    {
        var page = new StackPanel { Margin = new Thickness(0, 0, 5, 0) };
        page.Children.Add(Ui.SettingsSection("自动连接", out var options));
        var autoConnect = AddToggle(options, "自动连接上次手机", config.Current.AutoConnectPhoneAudio);
        var autoReconnect = AddToggle(options, "意外断开后自动重连", config.Current.AutoReconnectPhoneAudio);
        var feedback = Ui.Feedback();
        options.Children.Add(feedback);
        page.Children.Add(connection);

        void Sync()
        {
            autoConnect.IsChecked = config.Current.AutoConnectPhoneAudio;
            autoReconnect.IsChecked = config.Current.AutoReconnectPhoneAudio;
        }

        void Save()
        {
            try
            {
                config.Save(config.Current with
                {
                    AutoConnectPhoneAudio = autoConnect.IsChecked == true,
                    AutoReconnectPhoneAudio = autoReconnect.IsChecked == true
                });
                feedback.Text = "";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Sync();
                feedback.Text = "无法保存手机音频设置。";
            }
        }

        autoConnect.Click += (_, _) => Save();
        autoReconnect.Click += (_, _) => Save();
        page.Loaded += (_, _) => { config.Changed += Sync; Sync(); };
        page.Unloaded += (_, _) => config.Changed -= Sync;
        return page;
    }

    private static CheckBox AddToggle(Panel panel, string label, bool value)
    {
        var toggle = Ui.ToggleSwitch(label, value);
        toggle.Margin = new Thickness(0, 2, 0, 4);
        panel.Children.Add(toggle);
        return toggle;
    }
}
