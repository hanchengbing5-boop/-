using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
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
        Action enterPin, Action taskbarSettings, Action<DeviceInfo> edit)
    {
        Title = "TrayLink 设置";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Width = 610;
        Height = 590;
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

        tabs = new TabControl { Margin = new Thickness(16), Background = new SolidColorBrush(theme.Surface),
            BorderBrush = new SolidColorBrush(theme.Border), Foreground = Foreground };
        var general = new StackPanel { Margin = new Thickness(16) };
        var state = Ui.Feedback();
        var startup = AddToggle(general, "登录 Windows 后启动", AppConfigService.StartupEnabled);
        startup.Click += (_, _) =>
        {
            bool requested = startup.IsChecked == true;
            if (!Try(() => AppConfigService.SetStartup(requested))) startup.IsChecked = !requested;
        };

        var hub = AddToggle(general, "始终显示总览图标", config.Current.AlwaysShowHub);
        var floatingBar = AddToggle(general, "启用浮窗模式（桌面常驻状态条，图标旁显示完整信息）", config.Current.FloatingBar);
        var floatingLocked = AddToggle(general, "锁定浮窗位置（防止误拖拽）", config.Current.FloatingLocked);
        var writes = AddToggle(general, "允许修改白名单鼠标的硬件参数", config.Current.HardwareWrites);
        general.Children.Add(Ui.Text("托盘槽位", 15, true));
        var toggles = new Dictionary<Slot, CheckBox>();
        foreach (var (slot, label) in TraySlotManager.Names.Where(pair => pair.Key != Slot.Hub))
            toggles[slot] = AddToggle(general, label, !config.Current.DisabledSlots.Contains(slot));

        var pin = new WrapPanel { Margin = new Thickness(0, 3, 0, 13) };
        pin.Children.Add(Ui.Button("开始固定引导", enterPin));
        pin.Children.Add(Ui.Button("打开任务栏设置", taskbarSettings));
        general.Children.Add(pin);

        general.Children.Add(Ui.Text("中键快捷操作", 15, true));
        var mouseMiddle = AddToggle(general, "鼠标 · 循环切换档位", config.Current.MouseMiddle == MiddleClickAction.CycleMouse);
        var audioMiddle = AddToggle(general, "音频 · 静音 / 取消静音", config.Current.AudioMiddle == MiddleClickAction.ToggleMute);
        general.Children.Add(Ui.Text("系统指针速度预设（3 或 4 个互异的 1–20 数值，以空格分隔）"));
        var speeds = new TextBox { Text = string.Join(" ", config.Current.SpeedPresets), Padding = new Thickness(6, 3, 6, 3),
            MaxLength = 24, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        general.Children.Add(speeds);
        general.Children.Add(Ui.Button("保存设置", () =>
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
                MouseMiddle = mouseMiddle.IsChecked == true ? MiddleClickAction.CycleMouse : MiddleClickAction.None,
                AudioMiddle = audioMiddle.IsChecked == true ? MiddleClickAction.ToggleMute : MiddleClickAction.None
            }))) state.Text = "设置已保存。";
        }));
        general.Children.Add(state);
        tabs.Items.Add(new TabItem { Header = "常规", Content = new ScrollViewer { Content = general, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });

        var devicePanel = new DockPanel { Margin = new Thickness(16) };
        var deviceText = new FrameworkElementFactory(typeof(TextBlock));
        deviceText.SetBinding(TextBlock.TextProperty, new Binding(nameof(DeviceInfo.Details)));
        deviceText.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        var devices = new ListBox
        {
            ItemTemplate = new DataTemplate { VisualTree = deviceText },
            ItemsSource = view.Devices,
            MinHeight = 140,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(devices, ScrollBarVisibility.Disabled);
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
        var editMenu = new MenuItem { Header = "标记 / 编辑 2.4G 设备" };
        editMenu.Click += (_, _) =>
        {
            if (devices.SelectedItem is DeviceInfo { UsbInstance: not null } device) edit(device);
        };
        devices.ContextMenu = new ContextMenu();
        devices.ContextMenu.Items.Add(editMenu);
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

        var logPanel = new DockPanel { Margin = new Thickness(16) };
        var logBox = new TextBox { IsReadOnly = true, Text = log.Read(), TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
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
        Foreground = tabs.Foreground = new SolidColorBrush(theme.Ink);
        Background = tabs.Background = new SolidColorBrush(theme.Surface);
        tabs.BorderBrush = new SolidColorBrush(theme.Border);
        nint hwnd = new WindowInteropHelper(this).Handle;
        int dark = theme.Light ? 0 : 1;
        if (hwnd != 0) Win32.DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
    }

    private static CheckBox AddToggle(Panel panel, string label, bool value)
    {
        var toggle = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 4, 0, 8) };
        panel.Children.Add(toggle);
        return toggle;
    }
}
