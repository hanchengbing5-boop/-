using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TrayLink.Core.Config;
using TrayLink.Core.Models;
using TrayLink.Services;

namespace TrayLink.UI.Settings;

internal sealed class DeviceEditor : Window
{
    private static readonly (DeviceKind Kind, string Label)[] Kinds =
    [
        (DeviceKind.Mouse, "鼠标"), (DeviceKind.Keyboard, "键盘"), (DeviceKind.Audio, "耳机或音箱"),
        (DeviceKind.Gamepad, "手柄"), (DeviceKind.Usb, "通用 USB")
    ];

    public DeviceEditor(DeviceInfo device, UserDeviceRuleStore store, ThemeService theme, Action changed, bool renameOnly = false)
    {
        string id = renameOnly ? device.StableAliasKey : (device.UsbInstance is not null ? device.StableUsbKey : throw new ArgumentException("需要 USB 设备", nameof(device)));
        string? legacyId = renameOnly ? device.Id : device.UsbInstance;
        Title = renameOnly ? "重命名设备" : "标记 2.4G 无线设备";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Width = 430;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI");
        FontSize = 13;
        Foreground = new SolidColorBrush(theme.Ink);
        Background = new SolidColorBrush(theme.Surface);
        Ui.ApplyTheme(this, theme);

        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(Ui.Text(Title, 21, true));
        panel.Children.Add(Ui.Text(device.HardwareName ?? device.Name));
        var current = store.FindAny(id, legacyId);
        panel.Children.Add(Ui.Text("显示名称"));
        var name = new TextBox { Text = current?.Name ?? device.Name, MaxLength = 70,
            Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(name);

        var kind = new ComboBox { MinHeight = 29, Margin = new Thickness(0, 0, 0, 8) };
        foreach (var option in Kinds)
            kind.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Kind });
        int index = Array.FindIndex(Kinds, item => item.Kind == (current?.Kind ?? device.Kind));
        kind.SelectedIndex = index < 0 ? Kinds.Length - 1 : index;
        if (!renameOnly)
        {
            panel.Children.Add(Ui.Text("图标类型"));
            panel.Children.Add(kind);
        }
        var status = Ui.Feedback();
        var actions = new WrapPanel();
        var save = Ui.Button(renameOnly ? "保存名称" : "保存 2.4G 标记", () =>
        {
            string text = name.Text.Trim();
            if (text.Length == 0) { status.Text = "请输入显示名称。"; return; }
            Save(new UserDeviceRule(text, renameOnly ? null : Kinds[kind.SelectedIndex].Kind));
        });
        save.IsDefault = true;
        actions.Children.Add(save);
        if (current is not null) actions.Children.Add(Ui.Button(renameOnly ? "恢复识别名称" : "恢复自动识别", () => Save(null)));
        var cancel = Ui.Button("取消", Close);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        panel.Children.Add(actions);
        panel.Children.Add(status);
        Content = panel;
        Loaded += (_, _) => { name.Focus(); name.SelectAll(); };

        void Save(UserDeviceRule? rule)
        {
            try
            {
                store.Save(id, rule, legacyId);
                changed();
                Close();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                status.Text = $"保存失败：{ex.Message}";
            }
        }
    }

    public void RefreshTheme(ThemeService theme)
    {
        Ui.ApplyTheme(this, theme);
        Foreground = new SolidColorBrush(theme.Ink);
        Background = new SolidColorBrush(theme.Surface);
    }
}
