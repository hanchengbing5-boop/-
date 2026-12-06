using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Input;
using TrayLink.Services;

namespace TrayLink.UI;

internal static class Ui
{
    private static readonly Lazy<ControlTemplate> ButtonTemplate = new(CreateButtonTemplate);

    public static TextBlock Text(string text, double size = 13, bool heading = false, Brush? color = null)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 7), FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal };
        if (color is not null) block.Foreground = color;
        return block;
    }

    public static TextBlock Feedback(Brush? color = null)
    {
        var text = Text("", color: color);
        var style = new Style(typeof(TextBlock));
        var empty = new Trigger { Property = TextBlock.TextProperty, Value = "" };
        empty.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed));
        style.Triggers.Add(empty);
        text.Style = style;
        return text;
    }

    public static Button Button(string label, Action action)
    {
        var button = new Button { Content = label, MinHeight = 30, Padding = new Thickness(10, 3, 10, 3),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 7, 3) };
        button.Template = ButtonTemplate.Value;
        button.SetResourceReference(Control.ForegroundProperty, "TrayLink.Ink");
        button.SetResourceReference(Control.BackgroundProperty, "TrayLink.Card");
        button.SetResourceReference(Control.BorderBrushProperty, "TrayLink.Border");
        button.Cursor = Cursors.Hand;
        button.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(action);
        return button;
    }

    private static ControlTemplate CreateButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetBinding(Border.BorderBrushProperty, new Binding(nameof(Control.BorderBrush)) { RelativeSource = RelativeSource.TemplatedParent });
        border.SetBinding(Border.BackgroundProperty, new Binding(nameof(Control.Background)) { RelativeSource = RelativeSource.TemplatedParent });
        border.SetBinding(Border.PaddingProperty, new Binding(nameof(Control.Padding)) { RelativeSource = RelativeSource.TemplatedParent });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, .78));
        template.Triggers.Add(hover);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, .5));
        template.Triggers.Add(disabled);
        return template;
    }

    public static void ApplyTheme(FrameworkElement element, ThemeService theme)
    {
        element.Resources["TrayLink.Ink"] = new SolidColorBrush(theme.Ink);
        element.Resources["TrayLink.Card"] = new SolidColorBrush(theme.Card);
        element.Resources["TrayLink.Border"] = new SolidColorBrush(theme.Border);
        element.Resources[SystemColors.ControlTextBrushKey] = new SolidColorBrush(theme.Ink);
        element.Resources[SystemColors.WindowTextBrushKey] = new SolidColorBrush(theme.Ink);
        element.Resources[SystemColors.WindowBrushKey] = new SolidColorBrush(theme.Card);
        element.Resources[SystemColors.ControlBrushKey] = new SolidColorBrush(theme.Card);
    }
}
