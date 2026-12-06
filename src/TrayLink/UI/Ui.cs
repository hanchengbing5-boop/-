using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using CommunityToolkit.Mvvm.Input;
using TrayLink.Services;
using TrayLink.Core.Models;

namespace TrayLink.UI;

internal static class Ui
{
    private const string Ink = "TrayLink.Ink", Accent = "TrayLink.Accent", AccentForeground = "TrayLink.AccentForeground",
        AccentHover = "TrayLink.AccentHover", Surface = "TrayLink.Surface", Card = "TrayLink.Card",
        CardHover = "TrayLink.CardHover", BorderColor = "TrayLink.Border", Divider = "TrayLink.Divider",
        Secondary = "TrayLink.Secondary", Danger = "TrayLink.Danger";

    private static readonly Lazy<ControlTemplate> SecondaryTemplate = new(() => ButtonTemplate(6, Card, CardHover, Ink, true));
    private static readonly Lazy<ControlTemplate> PrimaryTemplate = new(() => ButtonTemplate(6, Accent, AccentHover, AccentForeground, false));
    private static readonly Lazy<ControlTemplate> PillTemplate = new(() => ButtonTemplate(16, Card, CardHover, Ink, true));
    private static readonly Lazy<ControlTemplate> SelectedPillTemplate = new(() => ButtonTemplate(16, Accent, AccentHover, AccentForeground, false));
    private static readonly Lazy<ControlTemplate> IconTemplate = new(() => ButtonTemplate(6, null, CardHover, Ink, false));
    private static readonly Lazy<ControlTemplate> SliderTemplate = new(CreateSliderTemplate);
    private static readonly Lazy<ControlTemplate> ToggleTemplate = new(CreateToggleTemplate);
    private static readonly Lazy<ControlTemplate> InputTemplate = new(CreateInputTemplate);
    private static readonly Lazy<ControlTemplate> ComboTemplate = new(CreateComboTemplate);
    private static readonly Lazy<ControlTemplate> MenuTemplate = new(CreateMenuTemplate);
    private static readonly Lazy<Style> ComboItemStyle = new(() => SelectionStyle(typeof(ComboBoxItem), ComboBoxItem.IsHighlightedProperty));
    private static readonly Lazy<Style> MenuItemStyle = new(CreateMenuItemStyle);
    private static readonly Lazy<Style> SeparatorStyle = new(CreateSeparatorStyle);
    private static readonly Lazy<Style> FeedbackStyle = new(() =>
    {
        var style = new Style(typeof(TextBlock));
        SetWhen(style.Triggers, TextBlock.TextProperty, "", UIElement.VisibilityProperty, Visibility.Collapsed);
        return style;
    });

    public static Geometry Pencil { get; } = FrozenGeometry("M3,12 L3,15 6,15 14.4,6.6 11.4,3.6 Z M10,5 L13,8");
    public static Geometry Gear { get; } = FrozenGeometry("M8,2 L10,2 10.5,4 12.4,4.9 14.4,4 16,6 14.7,7.7 14.7,10.3 16,12 14.4,14 12.4,13.1 10.5,14 10,16 8,16 7.5,14 5.6,13.1 3.6,14 2,12 3.3,10.3 3.3,7.7 2,6 3.6,4 5.6,4.9 7.5,4 Z M11.2,9 A2.2,2.2 0 1 0 6.8,9 A2.2,2.2 0 1 0 11.2,9");

    public static TextBlock Text(string text, double size = 13, bool heading = false, Brush? color = null)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 7), FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal };
        if (color is not null) block.Foreground = color;
        return block;
    }

    public static TextBlock Feedback(Brush? color = null)
    {
        var text = Text("", 12, color: color);
        text.Style = FeedbackStyle.Value;
        return text;
    }

    public static Button Button(string label, Action action) => SecondaryButton(label, action);
    public static Button SecondaryButton(string label, Action action) => CommandButton(label, action, SecondaryTemplate.Value, Ink);
    public static Button PrimaryButton(string label, Action action) => CommandButton(label, action, PrimaryTemplate.Value, AccentForeground);
    public static Button PillButton(string label, bool isSelected, Action action)
    {
        var button = CommandButton(label, action, PillTemplate.Value, Ink);
        SetPillSelected(button, isSelected);
        button.Padding = new Thickness(10, 3, 10, 3);
        return button;
    }

    public static void SetPillSelected(Button button, bool selected)
    {
        button.Template = selected ? SelectedPillTemplate.Value : PillTemplate.Value;
        button.SetResourceReference(Control.ForegroundProperty, selected ? AccentForeground : Ink);
        button.SetValue(AutomationProperties.ItemStatusProperty, selected ? "已选中" : "");
    }

    public static Button IconButton(Geometry geometry, string tooltip, Action action)
    {
        var icon = new Path { Data = geometry, StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform, Width = 15, Height = 15 };
        icon.SetResourceReference(Shape.StrokeProperty, Ink);
        var button = CommandButton(icon, action, IconTemplate.Value, Ink);
        button.Width = button.Height = button.MinHeight = 28;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(3, 0, 0, 0);
        button.ToolTip = tooltip;
        AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private static Button CommandButton(object content, Action action, ControlTemplate template, string foreground)
    {
        var button = new Button { Content = content, MinHeight = 30, Padding = new Thickness(11, 3, 11, 3),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 6, 2),
            Template = template, Cursor = Cursors.Hand, Command = new RelayCommand(action) };
        button.SetResourceReference(Control.ForegroundProperty, foreground);
        return button;
    }

    public static Slider Slider(double minimum, double maximum, double value, double tick = 1)
    {
        return new Slider { Minimum = minimum, Maximum = maximum, Value = value, TickFrequency = tick,
            IsSnapToTickEnabled = true, IsMoveToPointEnabled = true, Height = 26, Template = SliderTemplate.Value };
    }

    public static CheckBox ToggleSwitch(string label, bool enabled)
    {
        var toggle = new CheckBox { Content = label, IsChecked = enabled, Template = ToggleTemplate.Value,
            Cursor = Cursors.Hand, MinHeight = 26 };
        toggle.SetResourceReference(Control.ForegroundProperty, Ink);
        return toggle;
    }

    public static TextBox Input(string value = "")
    {
        var input = new TextBox { Text = value, Template = InputTemplate.Value, MinHeight = 31,
            Padding = new Thickness(8, 4, 8, 4), VerticalContentAlignment = VerticalAlignment.Center };
        input.SetResourceReference(Control.ForegroundProperty, Ink);
        input.SetResourceReference(TextBoxBase.CaretBrushProperty, Ink);
        input.SetResourceReference(TextBoxBase.SelectionBrushProperty, Accent);
        return input;
    }

    public static ComboBox ComboBox()
    {
        var combo = new ComboBox { Template = ComboTemplate.Value, ItemContainerStyle = ComboItemStyle.Value,
            MinHeight = 32, MaxDropDownHeight = 220, Padding = new Thickness(9, 3, 8, 3) };
        combo.SetResourceReference(Control.ForegroundProperty, Ink);
        return combo;
    }

    public static ContextMenu ContextMenu(ThemeService theme)
    {
        var menu = new ContextMenu { Template = MenuTemplate.Value, MinWidth = 176 };
        menu.Resources[typeof(MenuItem)] = MenuItemStyle.Value;
        menu.Resources[System.Windows.Controls.MenuItem.SeparatorStyleKey] = SeparatorStyle.Value;
        ApplyTheme(menu, theme);
        return menu;
    }

    public static MenuItem MenuItem(string label, Action action, bool? check = null) =>
        new() { Header = label, IsCheckable = check.HasValue, IsChecked = check == true, Command = new RelayCommand(action) };

    private static ControlTemplate ButtonTemplate(double radius, string? background, string hover, string foreground, bool outlined)
    {
        var border = Rounded(radius, background, outlined ? BorderColor : null);
        border.Name = "Frame";
        FromParent(border, Border.PaddingProperty, nameof(Control.Padding));
        var content = Presenter();
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        border.AppendChild(content);
        var template = Template(typeof(Button), border);
        SetWhen(template.Triggers, UIElement.IsMouseOverProperty, true, Border.BackgroundProperty, Resource(hover), "Frame");
        SetWhen(template.Triggers, ButtonBase.IsPressedProperty, true, UIElement.OpacityProperty, .83, "Frame");
        SetWhen(template.Triggers, UIElement.IsKeyboardFocusedProperty, true, Border.BorderBrushProperty,
            Resource(outlined ? Accent : foreground), "Frame");
        SetWhen(template.Triggers, UIElement.IsKeyboardFocusedProperty, true, Border.BorderThicknessProperty, new Thickness(1), "Frame");
        SetWhen(template.Triggers, UIElement.IsEnabledProperty, false, UIElement.OpacityProperty, .45);
        return template;
    }

    private static ControlTemplate CreateSliderTemplate()
    {
        var frame = new FrameworkElementFactory(typeof(Grid));
        frame.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
        var rail = Rounded(2, Divider);
        rail.SetValue(FrameworkElement.HeightProperty, 4d);
        rail.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        frame.AppendChild(rail);
        var track = new FrameworkElementFactory(typeof(FluentTrack), "PART_Track");
        FromParent(track, Track.MinimumProperty, nameof(System.Windows.Controls.Slider.Minimum));
        FromParent(track, Track.MaximumProperty, nameof(System.Windows.Controls.Slider.Maximum));
        FromParent(track, Track.ValueProperty, nameof(System.Windows.Controls.Slider.Value), BindingMode.TwoWay);
        FromParent(track, Track.IsDirectionReversedProperty, nameof(System.Windows.Controls.Slider.IsDirectionReversed));
        frame.AppendChild(track);
        var template = Template(typeof(Slider), frame);
        SetWhen(template.Triggers, UIElement.IsEnabledProperty, false, UIElement.OpacityProperty, .45);
        return template;
    }

    public sealed class FluentTrack : Track
    {
        public FluentTrack()
        {
            DecreaseRepeatButton = TrackButton(System.Windows.Controls.Slider.DecreaseLarge, Accent);
            IncreaseRepeatButton = TrackButton(System.Windows.Controls.Slider.IncreaseLarge, null);
            var outer = Rounded(9, Card, BorderColor);
            outer.Name = "Ring";
            outer.SetValue(UIElement.RenderTransformOriginProperty, new Point(.5, .5));
            var core = Rounded(4, Accent);
            core.SetValue(FrameworkElement.WidthProperty, 8d);
            core.SetValue(FrameworkElement.HeightProperty, 8d);
            core.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            core.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            outer.AppendChild(core);
            var thumbTemplate = Template(typeof(Thumb), outer);
            SetWhen(thumbTemplate.Triggers, UIElement.IsMouseOverProperty, true, UIElement.RenderTransformProperty,
                new ScaleTransform(1.12, 1.12), "Ring");
            SetWhen(thumbTemplate.Triggers, Thumb.IsDraggingProperty, true, Border.BorderBrushProperty, Resource(Accent), "Ring");
            Thumb = new Thumb { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand, Template = thumbTemplate };
        }

        private static RepeatButton TrackButton(RoutedCommand command, string? color)
        {
            var area = new FrameworkElementFactory(typeof(Grid));
            area.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
            var rail = Rounded(2, color);
            rail.SetValue(FrameworkElement.HeightProperty, 4d);
            rail.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            area.AppendChild(rail);
            var button = new RepeatButton { Focusable = false, IsTabStop = false, Command = command,
                Template = Template(typeof(RepeatButton), area) };
            button.SetBinding(ButtonBase.CommandTargetProperty, new Binding
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Slider), 1)
            });
            return button;
        }
    }

    private static ControlTemplate CreateToggleTemplate()
    {
        var row = new FrameworkElementFactory(typeof(DockPanel));
        row.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
        var track = Rounded(10, Card, BorderColor);
        track.Name = "Switch";
        track.SetValue(FrameworkElement.WidthProperty, 40d);
        track.SetValue(FrameworkElement.HeightProperty, 20d);
        track.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 0));
        track.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var dot = Rounded(6, Secondary);
        dot.Name = "Dot";
        dot.SetValue(FrameworkElement.WidthProperty, 10d);
        dot.SetValue(FrameworkElement.HeightProperty, 10d);
        dot.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        dot.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        dot.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 4, 0));
        track.AppendChild(dot);
        row.AppendChild(track);
        row.AppendChild(Presenter());
        var template = Template(typeof(CheckBox), row);
        var selected = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, Resource(Accent), "Switch"));
        selected.Setters.Add(new Setter(Border.BorderBrushProperty, Resource(Accent), "Switch"));
        selected.Setters.Add(new Setter(Border.BackgroundProperty, Resource(AccentForeground), "Dot"));
        selected.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right, "Dot"));
        template.Triggers.Add(selected);
        SetWhen(template.Triggers, UIElement.IsMouseOverProperty, true, UIElement.OpacityProperty, .83, "Switch");
        SetWhen(template.Triggers, UIElement.IsKeyboardFocusedProperty, true, Border.BorderBrushProperty, Resource(Secondary), "Switch");
        SetWhen(template.Triggers, UIElement.IsEnabledProperty, false, UIElement.OpacityProperty, .45);
        return template;
    }

    private static ControlTemplate CreateInputTemplate()
    {
        var frame = Rounded(6, Card, BorderColor);
        frame.Name = "Frame";
        FromParent(frame, Border.PaddingProperty, nameof(Control.Padding));
        frame.AppendChild(new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost"));
        var template = Template(typeof(TextBox), frame);
        SetWhen(template.Triggers, UIElement.IsKeyboardFocusWithinProperty, true, Border.BorderBrushProperty, Resource(Accent), "Frame");
        SetWhen(template.Triggers, UIElement.IsEnabledProperty, false, UIElement.OpacityProperty, .48);
        return template;
    }

    private static ControlTemplate CreateComboTemplate()
    {
        var root = new FrameworkElementFactory(typeof(Grid));
        var toggle = new FrameworkElementFactory(typeof(ToggleButton));
        toggle.SetValue(UIElement.FocusableProperty, false);
        toggle.SetValue(Control.TemplateProperty, ButtonTemplateForCombo());
        FromParent(toggle, ToggleButton.IsCheckedProperty, nameof(System.Windows.Controls.ComboBox.IsDropDownOpen), BindingMode.TwoWay);
        root.AppendChild(toggle);
        var label = new FrameworkElementFactory(typeof(ContentPresenter));
        label.SetValue(UIElement.IsHitTestVisibleProperty, false);
        label.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 28, 0));
        label.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        FromParent(label, ContentPresenter.ContentProperty, nameof(System.Windows.Controls.ComboBox.SelectionBoxItem));
        FromParent(label, ContentPresenter.ContentTemplateProperty, nameof(System.Windows.Controls.ComboBox.SelectionBoxItemTemplate));
        FromParent(label, ContentPresenter.ContentTemplateSelectorProperty, nameof(ItemsControl.ItemTemplateSelector));
        root.AppendChild(label);

        var popup = new FrameworkElementFactory(typeof(Popup), "PART_Popup");
        popup.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
        popup.SetValue(Popup.AllowsTransparencyProperty, true);
        popup.SetValue(Popup.VerticalOffsetProperty, 3d);
        FromParent(popup, Popup.IsOpenProperty, nameof(System.Windows.Controls.ComboBox.IsDropDownOpen), BindingMode.TwoWay);
        popup.SetBinding(Popup.PlacementTargetProperty, new Binding { RelativeSource = RelativeSource.TemplatedParent });
        var sheet = Rounded(8, Surface, BorderColor);
        sheet.SetValue(Border.PaddingProperty, new Thickness(4));
        FromParent(sheet, FrameworkElement.MinWidthProperty, nameof(FrameworkElement.ActualWidth));
        var scroll = ItemScroll();
        FromParent(scroll, FrameworkElement.MaxHeightProperty, nameof(System.Windows.Controls.ComboBox.MaxDropDownHeight));
        sheet.AppendChild(scroll);
        popup.AppendChild(sheet);
        root.AppendChild(popup);
        var template = Template(typeof(ComboBox), root);
        SetWhen(template.Triggers, UIElement.IsEnabledProperty, false, UIElement.OpacityProperty, .48);
        return template;
    }

    private static ControlTemplate ButtonTemplateForCombo()
    {
        var border = Rounded(6, Card, BorderColor);
        border.Name = "Frame";
        var chevron = new FrameworkElementFactory(typeof(Path));
        chevron.SetValue(Path.DataProperty, FrozenGeometry("M1,1 L5,5 9,1"));
        chevron.SetResourceReference(Shape.StrokeProperty, Secondary);
        chevron.SetValue(Shape.StrokeThicknessProperty, 1.4);
        chevron.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 0));
        chevron.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        chevron.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(chevron);
        var template = Template(typeof(ToggleButton), border);
        SetWhen(template.Triggers, UIElement.IsMouseOverProperty, true, Border.BackgroundProperty, Resource(CardHover), "Frame");
        SetWhen(template.Triggers, ToggleButton.IsCheckedProperty, true, Border.BorderBrushProperty, Resource(Accent), "Frame");
        return template;
    }

    private static ControlTemplate CreateMenuTemplate()
    {
        var frame = Rounded(8, Surface, BorderColor);
        frame.SetValue(Border.PaddingProperty, new Thickness(4));
        frame.AppendChild(ItemScroll());
        return Template(typeof(ContextMenu), frame);
    }

    private static Style CreateMenuItemStyle()
    {
        var frame = Rounded(5, null);
        frame.Name = "Row";
        frame.SetValue(Border.PaddingProperty, new Thickness(8, 5, 9, 5));
        var stack = new FrameworkElementFactory(typeof(DockPanel));
        var mark = new FrameworkElementFactory(typeof(TextBlock), "Mark");
        mark.SetValue(TextBlock.TextProperty, "");
        mark.SetValue(FrameworkElement.WidthProperty, 19d);
        mark.SetResourceReference(TextBlock.ForegroundProperty, Accent);
        stack.AppendChild(mark);
        stack.AppendChild(Presenter("Header"));
        frame.AppendChild(stack);
        var template = Template(typeof(MenuItem), frame);
        SetWhen(template.Triggers, System.Windows.Controls.MenuItem.IsHighlightedProperty, true, Border.BackgroundProperty, Resource(CardHover), "Row");
        SetWhen(template.Triggers, System.Windows.Controls.MenuItem.IsCheckedProperty, true, TextBlock.TextProperty, "✓", "Mark");
        SetWhen(template.Triggers, UIElement.IsEnabledProperty, false, UIElement.OpacityProperty, .45);
        return Styled(typeof(MenuItem), template);
    }

    private static Style CreateSeparatorStyle()
    {
        var line = Rounded(0, Divider);
        line.SetValue(FrameworkElement.HeightProperty, 1d);
        line.SetValue(FrameworkElement.MarginProperty, new Thickness(6, 3, 6, 3));
        return Styled(typeof(Separator), Template(typeof(Separator), line));
    }

    private static Style SelectionStyle(Type type, DependencyProperty highlight)
    {
        var frame = Rounded(5, null);
        frame.Name = "Row";
        frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        frame.SetValue(Border.PaddingProperty, new Thickness(8, 5, 8, 5));
        frame.AppendChild(Presenter());
        var template = Template(type, frame);
        SetWhen(template.Triggers, highlight, true, Border.BackgroundProperty, Resource(CardHover), "Row");
        SetWhen(template.Triggers, Selector.IsSelectedProperty, true, Border.BackgroundProperty, Resource(CardHover), "Row");
        SetWhen(template.Triggers, UIElement.IsKeyboardFocusedProperty, true, Border.BorderBrushProperty, Resource(Accent), "Row");
        var style = Styled(type, template);
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
        return style;
    }

    private static FrameworkElementFactory ItemScroll()
    {
        var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
        scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroll.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        return scroll;
    }

    private static Style Styled(Type type, ControlTemplate template)
    {
        var style = new Style(type);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Resource(Ink)));
        return style;
    }

    private static FrameworkElementFactory Rounded(double radius, string? fill, string? border = null)
    {
        var frame = new FrameworkElementFactory(typeof(Border));
        frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        if (fill is null) frame.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        else frame.SetResourceReference(Border.BackgroundProperty, fill);
        if (border is not null)
        {
            frame.SetResourceReference(Border.BorderBrushProperty, border);
            frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        }
        return frame;
    }

    private static FrameworkElementFactory Presenter(string source = "Content")
    {
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.ContentSourceProperty, source);
        content.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        return content;
    }

    private static ControlTemplate Template(Type type, FrameworkElementFactory root) => new(type) { VisualTree = root };

    private static DynamicResourceExtension Resource(string name) => new(name);

    private static void FromParent(FrameworkElementFactory element, DependencyProperty property, string path, BindingMode mode = BindingMode.OneWay) =>
        element.SetBinding(property, new Binding(path) { RelativeSource = RelativeSource.TemplatedParent, Mode = mode });

    private static void SetWhen(TriggerCollection triggers, DependencyProperty property, object value,
        DependencyProperty target, object result, string? part = null)
    {
        var trigger = new Trigger { Property = property, Value = value };
        trigger.Setters.Add(new Setter(target, result, part));
        triggers.Add(trigger);
    }

    private static Geometry FrozenGeometry(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    private static readonly Lazy<ControlTemplate> TabsTemplate = new(CreateTabsTemplate);
    private static readonly Lazy<Style> TabStyle = new(CreateTabStyle);
    private static readonly Lazy<Style> DeviceItemStyle = new(CreateDeviceItemStyle);
    private static readonly Lazy<DataTemplate> DeviceTemplate = new(CreateDeviceTemplate);

    public static TabControl Tabs()
    {
        var tabs = new TabControl { Template = TabsTemplate.Value, ItemContainerStyle = TabStyle.Value };
        tabs.SetResourceReference(Control.ForegroundProperty, Ink);
        return tabs;
    }

    public static ListBox DeviceList()
    {
        var list = new ListBox { Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(0), ItemTemplate = DeviceTemplate.Value, ItemContainerStyle = DeviceItemStyle.Value,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        list.SetResourceReference(Control.ForegroundProperty, Ink);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        return list;
    }

    public static Border SettingsSection(string title, out StackPanel fields)
    {
        fields = new StackPanel();
        fields.Children.Add(Text(title, 16, true));
        var card = new Border { Child = fields, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 9), Padding = new Thickness(13, 10, 13, 10) };
        card.SetResourceReference(Border.BackgroundProperty, Card);
        card.SetResourceReference(Border.BorderBrushProperty, BorderColor);
        return card;
    }

    private static ControlTemplate CreateTabsTemplate()
    {
        var stack = new FrameworkElementFactory(typeof(DockPanel));
        var bar = new FrameworkElementFactory(typeof(TabPanel));
        bar.SetValue(Panel.IsItemsHostProperty, true);
        bar.SetValue(DockPanel.DockProperty, Dock.Top);
        bar.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 0, 11));
        stack.AppendChild(bar);
        var content = Presenter("SelectedContent");
        content.Name = "PART_SelectedContentHost";
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        stack.AppendChild(content);
        return Template(typeof(TabControl), stack);
    }

    private static Style CreateTabStyle()
    {
        var frame = Rounded(7, null);
        frame.Name = "Tab";
        frame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        frame.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 5, 0));
        frame.SetValue(Border.PaddingProperty, new Thickness(15, 7, 15, 5));
        var vertical = new FrameworkElementFactory(typeof(StackPanel));
        var content = Presenter("Header");
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        vertical.AppendChild(content);
        var underline = Rounded(1, Accent);
        underline.Name = "Underline";
        underline.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 4, 0, 0));
        underline.SetValue(FrameworkElement.HeightProperty, 2d);
        underline.SetValue(FrameworkElement.WidthProperty, 16d);
        underline.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        underline.SetValue(UIElement.VisibilityProperty, Visibility.Hidden);
        vertical.AppendChild(underline);
        frame.AppendChild(vertical);
        var template = Template(typeof(TabItem), frame);
        SetWhen(template.Triggers, UIElement.IsMouseOverProperty, true, Border.BackgroundProperty, Resource(CardHover), "Tab");
        SetWhen(template.Triggers, TabItem.IsSelectedProperty, true, Border.BackgroundProperty, Resource(Card), "Tab");
        SetWhen(template.Triggers, TabItem.IsSelectedProperty, true, UIElement.VisibilityProperty, Visibility.Visible, "Underline");
        SetWhen(template.Triggers, UIElement.IsKeyboardFocusedProperty, true, Border.BorderBrushProperty, Resource(Accent), "Tab");
        var style = Styled(typeof(TabItem), template);
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
        return style;
    }

    private static Style CreateDeviceItemStyle()
    {
        var frame = Rounded(8, Card, BorderColor);
        frame.Name = "Row";
        frame.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 0, 6));
        frame.SetValue(Border.PaddingProperty, new Thickness(11, 8, 11, 8));
        frame.AppendChild(Presenter());
        var template = Template(typeof(ListBoxItem), frame);
        SetWhen(template.Triggers, UIElement.IsMouseOverProperty, true, Border.BackgroundProperty, Resource(CardHover), "Row");
        SetWhen(template.Triggers, ListBoxItem.IsSelectedProperty, true, Border.BorderBrushProperty, Resource(Accent), "Row");
        SetWhen(template.Triggers, ListBoxItem.IsSelectedProperty, true, Border.BackgroundProperty, Resource(CardHover), "Row");
        return Styled(typeof(ListBoxItem), template);
    }

    private static DataTemplate CreateDeviceTemplate()
    {
        var content = new FrameworkElementFactory(typeof(DeviceListRow));
        content.SetBinding(DeviceListRow.DeviceProperty, new Binding());
        return new DataTemplate { VisualTree = content };
    }

    public sealed class DeviceListRow : DockPanel
    {
        public static readonly DependencyProperty DeviceProperty = DependencyProperty.Register(
            nameof(Device), typeof(DeviceInfo), typeof(DeviceListRow),
            new PropertyMetadata(null, (owner, args) => ((DeviceListRow)owner).Build(args.NewValue as DeviceInfo)));

        public DeviceInfo? Device
        {
            get => (DeviceInfo?)GetValue(DeviceProperty);
            set => SetValue(DeviceProperty, value);
        }

        private void Build(DeviceInfo? device)
        {
            Children.Clear();
            if (device is null) return;
            var icon = new Path { Data = DeviceIcon.Shape(device.Kind), Width = 23, Height = 23,
                StrokeThickness = 1.65, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 11, 0),
                VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(Shape.StrokeProperty, Ink);
            Children.Add(icon);
            var text = new StackPanel();
            var name = Text(device.Name, heading: true);
            name.Margin = new Thickness(0);
            text.Children.Add(name);
            var line = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
            line.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = DeviceIcon.Badge(device.Connection),
                Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            string subtitle = string.Join(" · ", new[]
            {
                device.ConnectionLabel, device.Offline ? "已休眠" : device.Kind == DeviceKind.PhoneAudio ? "接收中" : null,
                device.Jack?.Location, !device.Offline && device.Battery is int battery ? $"电量 {battery}%" : null,
                device.Dpi is int dpi && !device.Offline ? $"{dpi} DPI" : null,
                device.Vid is ushort vid && device.Pid is ushort pid ? $"{vid:X4}:{pid:X4}" : null
            }.Where(part => !string.IsNullOrWhiteSpace(part)));
            var meta = Text(subtitle, 12);
            meta.Margin = new Thickness(0);
            meta.SetResourceReference(TextBlock.ForegroundProperty, Secondary);
            line.Children.Add(meta);
            text.Children.Add(line);
            Children.Add(text);
        }
    }

    public static void ApplyTheme(FrameworkElement element, ThemeService theme)
    {
        var colors = new (object Key, Color Color)[]
        {
            (Ink, theme.Ink), (Secondary, theme.Secondary), (Surface, theme.Surface), (Card, theme.Card),
            (CardHover, theme.CardHover), (BorderColor, theme.Border), (Divider, theme.Divider),
            (Accent, theme.Accent), (AccentForeground, theme.AccentForeground), (AccentHover, theme.AccentHover), (Danger, theme.Danger),
            (SystemColors.ControlTextBrushKey, theme.Ink), (SystemColors.WindowTextBrushKey, theme.Ink),
            (SystemColors.WindowBrushKey, theme.Surface), (SystemColors.ControlBrushKey, theme.Card)
        };
        foreach (var (key, color) in colors)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            element.Resources[key] = brush;
        }
    }
}
