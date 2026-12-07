using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace BmhTrakt;

internal sealed class Ui
{
    private static readonly Dictionary<string, ImageSource> ServiceIcons = new(StringComparer.Ordinal);
    public Brush Canvas { get; }
    public Brush Surface { get; }
    public Brush Text { get; }
    public Brush Muted { get; }
    public Brush Border { get; }
    public Brush Accent { get; } = Hex(0x6D28D9);

    public Ui()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        bool dark = key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        Canvas = Hex(dark ? 0x161420 : 0xF4F2FA);
        Surface = Hex(dark ? 0x211E2C : 0xFFFFFF);
        Text = Hex(dark ? 0xF6F3FC : 0x201933);
        Muted = Hex(dark ? 0xC2B9D5 : 0x625674);
        Border = Hex(dark ? 0x3D3751 : 0xE1DBEE);
        if (SystemParameters.HighContrast)
        {
            Canvas = Surface = SystemColors.WindowBrush;
            Text = Muted = SystemColors.WindowTextBrush;
            Border = SystemColors.WindowTextBrush;
            Accent = SystemColors.HighlightBrush;
        }
    }

    private static Brush Hex(int color) => new SolidColorBrush(Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color));

    public Window Window(string title, double width, double height, Panel body, bool scrollable = true)
    {
        UIElement content = scrollable ? new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body
        } : body;
        return new Window
        {
            Title = title, Width = width, Height = scrollable ? double.NaN : height,
            SizeToContent = scrollable ? SizeToContent.Height : SizeToContent.Manual, MaxHeight = height,
            MinWidth = Math.Min(460, width), WindowStartupLocation = WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"), FontSize = 14,
            Background = Canvas, Foreground = Text, Content = content
        };
    }

    public StackPanel Body() => new() { Margin = new Thickness(26, 22, 26, 24) };
    public StackPanel Row() => new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };

    public StackPanel ServiceHeading(string service)
    {
        var row = Row();
        var icon = ServiceIcon(service);
        icon.Margin = new Thickness(0, 0, 8, 0);
        row.Children.Add(icon);
        row.Children.Add(Label(service, 17));
        return row;
    }

    public Image ServiceIcon(string service, double height = 22)
    {
        if (!ServiceIcons.TryGetValue(service, out var source))
        {
            string file = service switch { "IMDb" => "IMDb.png", "豆瓣" => "Douban.ico", _ => "Trakt.png" };
            var uri = new Uri(Path.Combine(AppContext.BaseDirectory, file));
            source = file.EndsWith(".ico", StringComparison.Ordinal)
                ? new IconBitmapDecoder(uri, BitmapCreateOptions.None, BitmapCacheOption.OnLoad)
                    .Frames.OrderByDescending(frame => frame.PixelWidth).First()
                : new BitmapImage(uri);
            source.Freeze();
            ServiceIcons.Add(service, source);
        }
        var image = new Image { Width = height, Height = height, Source = source,
            Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        return image;
    }

    public TextBlock Label(string text, int size = 14, bool muted = false) => new()
    {
        Text = text, FontSize = size, Foreground = muted ? Muted : Text, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 3, 0, 5), FontWeight = size >= 18 ? FontWeights.SemiBold : FontWeights.Normal
    };

    public Border Card(UIElement content) => new()
    {
        Child = content, Background = Surface, BorderBrush = Border, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Margin = new Thickness(0, 7, 0, 9)
    };

    public Button Button(string content, RoutedEventHandler? click = null, bool primary = false)
    {
        var button = new Button
        {
            Content = content, Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(0, 3, 8, 3), MinHeight = 34,
            Foreground = primary ? Brushes.White : Text, Background = primary ? Accent : Surface,
            BorderBrush = primary ? Accent : Border, BorderThickness = new Thickness(1), Cursor = System.Windows.Input.Cursors.Hand
        };
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(7));
        border.SetBinding(System.Windows.Controls.Border.BackgroundProperty, new System.Windows.Data.Binding("Background")
            { RelativeSource = new(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetBinding(System.Windows.Controls.Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush")
            { RelativeSource = new(System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetValue(System.Windows.Controls.Border.BorderThicknessProperty, new Thickness(1));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.MarginProperty, new Thickness(12, 6, 12, 6));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.81));
        template.Triggers.Add(hover);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.42));
        template.Triggers.Add(disabled);
        button.Template = template;
        if (click is not null) button.Click += click;
        return button;
    }

    public TextBox Input(string initial = "", bool multi = false) => new()
    {
        Text = initial, Foreground = Text, Background = Surface, BorderBrush = Border, Padding = new Thickness(8),
        Margin = new Thickness(0, 4, 0, 7), MinHeight = multi ? 85 : 34, AcceptsReturn = multi,
        TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap,
        VerticalScrollBarVisibility = multi ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
    };
}
