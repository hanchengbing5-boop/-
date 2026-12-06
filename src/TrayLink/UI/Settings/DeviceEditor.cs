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

    public DeviceEditor(DeviceInfo device, UserDeviceRuleStore store, ThemeService theme, Action changed)
    {
        string id = device.StableUsbKey;
        string? legacyId = device.UsbInstance;
        Title = "标记 2.4G 无线设备";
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
        var name = Ui.Input(current?.Name ?? device.Name);
        name.MaxLength = 70;
        name.Margin = new Thickness(0, 0, 0, 10);
        panel.Children.Add(name);
        var kind = Ui.ComboBox();
        kind.Margin = new Thickness(0, 0, 0, 7);
        foreach (var option in Kinds)
            kind.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Kind });
        int index = Array.FindIndex(Kinds, item => item.Kind == (current?.Kind ?? device.Kind));
        kind.SelectedIndex = index < 0 ? Kinds.Length - 1 : index;
        panel.Children.Add(Ui.Text("图标类型"));
        panel.Children.Add(kind);
        var status = Ui.Feedback();
        var actions = new WrapPanel();
        var save = Ui.PrimaryButton("保存 2.4G 标记", () =>
        {
            string text = name.Text.Trim();
            if (text.Length == 0) { status.Text = "请输入显示名称。"; return; }
            Save(new UserDeviceRule(text, Kinds[kind.SelectedIndex].Kind));
        });
        save.IsDefault = true;
        actions.Children.Add(save);
        if (current is not null) actions.Children.Add(Ui.SecondaryButton("恢复自动识别", () => Save(null)));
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
