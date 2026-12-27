using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using TrayLink.Core.Models;
using TrayLink.Services;

namespace TrayLink.UI.Overlay;

/// <summary>
/// Phone-style bottom-right connection popup card for Bluetooth earbuds
/// (shows codec, L/R/Case split batteries, and quick ANC/Transparency toggles).
/// </summary>
internal sealed class BudsConnectPopup : Window
{
    private readonly BlueCasterService blueCaster;
    private readonly XiaomiBudsService xiaomi;
    private readonly MoondropBudsService moondrop;
    private readonly ThemeService theme;
    private readonly DispatcherTimer dismissTimer;

    private readonly TextBlock titleText;
    private readonly TextBlock subtitleText;
    private readonly Grid batteryGrid;
    private readonly TextBlock leftPct, rightPct, casePct;
    private readonly Border leftCard, rightCard, caseCard;
    private readonly WrapPanel ancRow;
    private readonly Dictionary<byte, Button> ancButtons = [];
    private bool closing;

    public BudsConnectPopup(BlueCasterService blueCaster, XiaomiBudsService xiaomi, MoondropBudsService moondrop, ThemeService theme)
    {
        this.blueCaster = blueCaster;
        this.xiaomi = xiaomi;
        this.moondrop = moondrop;
        this.theme = theme;

        Title = "TrayLink 耳机连接弹窗";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Width = 336;
        SizeToContent = SizeToContent.Height;
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        UseLayoutRounding = true;
        Ui.ApplyTheme(this, theme);

        var body = new StackPanel();

        // Header: icon + title + close button
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var icon = new Path
        {
            Data = DeviceIcon.Shape(DeviceKind.Audio),
            Stroke = new SolidColorBrush(theme.Ink),
            StrokeThickness = 1.7,
            Width = 22,
            Height = 22,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);

        var closeBtn = Ui.SecondaryButton("×", CloseAnimated);
        closeBtn.MinHeight = 24;
        closeBtn.Width = 26;
        closeBtn.Padding = new Thickness(0);
        closeBtn.Margin = new Thickness(6, 0, 0, 0);
        closeBtn.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(closeBtn, Dock.Right);
        header.Children.Add(closeBtn);

        var titles = new StackPanel();
        titleText = Ui.Text("蓝牙耳机已连接", 15, true);
        titleText.Margin = new Thickness(0, 0, 0, 2);
        subtitleText = Ui.Text("", 11.5, color: new SolidColorBrush(theme.Secondary));
        subtitleText.Margin = new Thickness(0);
        titles.Children.Add(titleText);
        titles.Children.Add(subtitleText);
        header.Children.Add(titles);
        body.Children.Add(header);

        // Split battery cards (L / R / Case)
        batteryGrid = new Grid { Margin = new Thickness(0, 4, 0, 8) };
        batteryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        batteryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        batteryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        batteryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        batteryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        (leftCard, leftPct) = MakeBatteryTile("左耳", theme);
        (rightCard, rightPct) = MakeBatteryTile("右耳", theme);
        (caseCard, casePct) = MakeBatteryTile("充电盒", theme);
        Grid.SetColumn(leftCard, 0);
        Grid.SetColumn(rightCard, 2);
        Grid.SetColumn(caseCard, 4);
        batteryGrid.Children.Add(leftCard);
        batteryGrid.Children.Add(rightCard);
        batteryGrid.Children.Add(caseCard);
        body.Children.Add(batteryGrid);

        // Quick ANC pills
        ancRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        foreach (var (code, label) in new (byte, string)[] { (0, "关闭降噪"), (1, "降噪"), (2, "通透") })
        {
            byte c = code;
            var btn = Ui.PillButton(label, false, () =>
            {
                if (xiaomi.State.Authenticated) _ = xiaomi.SetAncAsync(c);
                else if (moondrop.State.SupportsAnc) _ = moondrop.SetAncAsync(c);
                ResetTimer();
            });
            ancButtons[c] = btn;
            ancRow.Children.Add(btn);
        }
        body.Children.Add(ancRow);

        var card = new Border
        {
            Child = body,
            Background = new SolidColorBrush(theme.Surface),
            BorderBrush = new SolidColorBrush(theme.Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(12, 10, 14, 14),
            Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 4, Opacity = .32, Direction = 270 }
        };
        Content = card;

        dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5.0) };
        dismissTimer.Tick += (_, _) => CloseAnimated();

        MouseEnter += (_, _) => dismissTimer.Stop();
        MouseLeave += (_, _) => ResetTimer();

        Loaded += (_, _) =>
        {
            blueCaster.Changed += Sync;
            xiaomi.Changed += Sync;
            moondrop.Changed += Sync;
            Sync();
            PositionBottomRight();
            PlayEnterAnimation();
            dismissTimer.Start();
        };
        Closed += (_, _) =>
        {
            dismissTimer.Stop();
            blueCaster.Changed -= Sync;
            xiaomi.Changed -= Sync;
            moondrop.Changed -= Sync;
        };
    }

    public void RefreshAndExtend()
    {
        Sync();
        ResetTimer();
    }

    private void ResetTimer()
    {
        if (closing) return;
        dismissTimer.Stop();
        dismissTimer.Start();
    }

    private void Sync()
    {
        var bc = blueCaster.State;
        var xm = xiaomi.State;
        var md = moondrop.State;

        string name = xm.DeviceName ?? md.DeviceName ?? bc.ActiveDeviceName ?? "蓝牙耳机";
        titleText.Text = name;

        var subParts = new List<string> { "已连接" };
        if (bc.IsStreaming && !string.IsNullOrWhiteSpace(bc.CodecSummary))
            subParts.Add(bc.CodecSummary);
        else if (!string.IsNullOrWhiteSpace(xm.Transport))
            subParts.Add(xm.Transport);
        else if (md.Connected)
            subParts.Add("水月雨控制已就绪");
        subtitleText.Text = string.Join(" · ", subParts);

        bool hasXmSplit = xm.LeftBattery.HasValue || xm.RightBattery.HasValue || xm.CaseBattery.HasValue;
        bool hasMdSplit = md.LeftBattery.HasValue || md.RightBattery.HasValue || md.CaseBattery.HasValue;
        if (hasXmSplit)
        {
            batteryGrid.Visibility = Visibility.Visible;
            leftPct.Text = xm.LeftBattery is int l ? (xm.LeftCharging ? $"{l}% ⚡" : $"{l}%") : "--";
            rightPct.Text = xm.RightBattery is int r ? (xm.RightCharging ? $"{r}% ⚡" : $"{r}%") : "--";
            casePct.Text = xm.CaseBattery is int c ? (xm.CaseCharging ? $"{c}% ⚡" : $"{c}%") : "--";
            leftCard.Opacity = xm.LeftBattery.HasValue ? 1.0 : 0.45;
            rightCard.Opacity = xm.RightBattery.HasValue ? 1.0 : 0.45;
            caseCard.Opacity = xm.CaseBattery.HasValue ? 1.0 : 0.45;
        }
        else if (hasMdSplit)
        {
            batteryGrid.Visibility = Visibility.Visible;
            leftPct.Text = md.LeftBattery is int l ? $"{l}%" : "--";
            rightPct.Text = md.RightBattery is int r ? $"{r}%" : "--";
            casePct.Text = md.CaseBattery is int c ? $"{c}%" : "--";
            leftCard.Opacity = md.LeftBattery.HasValue ? 1.0 : 0.45;
            rightCard.Opacity = md.RightBattery.HasValue ? 1.0 : 0.45;
            caseCard.Opacity = md.CaseBattery.HasValue ? 1.0 : 0.45;
        }
        else if (bc.Battery is int totalBat)
        {
            batteryGrid.Visibility = Visibility.Visible;
            leftPct.Text = $"{totalBat}%";
            rightPct.Text = $"{totalBat}%";
            casePct.Text = "--";
            leftCard.Opacity = rightCard.Opacity = 1.0;
            caseCard.Opacity = 0.45;
        }
        else
        {
            batteryGrid.Visibility = Visibility.Collapsed;
        }

        bool showAnc = xm.Authenticated || md.SupportsAnc;
        byte? curAnc = xm.Authenticated ? xm.AncMode : md.SupportsAnc ? md.AncMode : null;
        ancRow.Visibility = showAnc ? Visibility.Visible : Visibility.Collapsed;
        if (showAnc)
        {
            foreach (var (code, btn) in ancButtons)
                Ui.SetPillSelected(btn, curAnc == code);
        }
    }

    private void PositionBottomRight()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width;
        Top = area.Bottom - ActualHeight;
    }

    private void PlayEnterAnimation()
    {
        Opacity = 0;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        BeginAnimation(OpacityProperty, fade);
        double targetTop = Top;
        Top = targetTop + 16;
        var slide = new DoubleAnimation(targetTop + 16, targetTop, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        BeginAnimation(TopProperty, slide);
    }

    private void CloseAnimated()
    {
        if (closing) return;
        closing = true;
        dismissTimer.Stop();
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }

    private static (Border Card, TextBlock Value) MakeBatteryTile(string label, ThemeService theme)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var lbl = Ui.Text(label, 11, color: new SolidColorBrush(theme.Secondary));
        lbl.HorizontalAlignment = HorizontalAlignment.Center;
        lbl.Margin = new Thickness(0, 0, 0, 2);
        var val = Ui.Text("--", 14, true);
        val.HorizontalAlignment = HorizontalAlignment.Center;
        val.Margin = new Thickness(0);
        stack.Children.Add(lbl);
        stack.Children.Add(val);
        var card = new Border
        {
            Child = stack,
            Background = new SolidColorBrush(theme.Card),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 7, 6, 7)
        };
        return (card, val);
    }
}
