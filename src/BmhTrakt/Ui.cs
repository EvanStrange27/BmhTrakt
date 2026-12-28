using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Drawing = System.Drawing;
using DrawingColor = System.Drawing.Color;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace BmhTrakt;

internal sealed class Ui
{
    private static readonly Dictionary<string, ImageSource> ServiceIcons = new(StringComparer.Ordinal);
    private readonly bool dark;
    private readonly bool highContrast;
    public Brush Canvas { get; }
    public Brush Surface { get; }
    public Brush Text { get; }
    public Brush Muted { get; }
    public Brush Border { get; }
    public Brush Outline { get; }
    public Brush Accent { get; }
    public Brush OnAccent { get; }
    public Brush AccentText { get; }
    public Brush Tint { get; }
    public Brush Success { get; }
    public Brush Warning { get; }
    public Brush Danger { get; }

    public Ui() : this(IsDark(), SystemParameters.HighContrast) { }

    internal Ui(bool dark, bool highContrast)
    {
        this.dark = dark;
        this.highContrast = highContrast;
        if (highContrast)
        {
            Canvas = Surface = SystemColors.WindowBrush;
            Text = Muted = Border = Outline = Success = Warning = Danger = SystemColors.WindowTextBrush;
            Accent = SystemColors.HighlightBrush;
            OnAccent = SystemColors.HighlightTextBrush;
            AccentText = Text;
            Tint = Surface;
            return;
        }

        Canvas = Hex(dark ? 0x17171C : 0xF5F5F9);
        Surface = Hex(dark ? 0x232329 : 0xFFFFFF);
        Text = Hex(dark ? 0xF4F4F7 : 0x20202B);
        Muted = Hex(dark ? 0xB4B4C1 : 0x606072);
        Border = Hex(dark ? 0x414149 : 0xDFDFE8);
        Outline = Hex(dark ? 0x878695 : 0x8B899A);
        Accent = Hex(dark ? 0x7057DA : 0x6044CC);
        OnAccent = Brushes.White;
        AccentText = Hex(dark ? 0xC3B9FF : 0x5841BF);
        Tint = Hex(dark ? 0x383352 : 0xEDEAFE);
        Success = Hex(dark ? 0x66DDB0 : 0x147452);
        Warning = Hex(dark ? 0xFFC477 : 0x92520A);
        Danger = Hex(dark ? 0xFF968F : 0xBB293A);
    }

    private static bool IsDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
    }

    private static Brush Hex(int color)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color));
        brush.Freeze();
        return brush;
    }

    private static DrawingColor MenuColor(Brush brush)
    {
        var color = ((SolidColorBrush)brush).Color;
        return DrawingColor.FromArgb(color.R, color.G, color.B);
    }

    private sealed class MenuColors(Ui ui) : Forms.ProfessionalColorTable
    {
        public override DrawingColor ToolStripDropDownBackground => MenuColor(ui.Surface);
        public override DrawingColor ImageMarginGradientBegin => ToolStripDropDownBackground;
        public override DrawingColor ImageMarginGradientMiddle => ToolStripDropDownBackground;
        public override DrawingColor ImageMarginGradientEnd => ToolStripDropDownBackground;
        public override DrawingColor MenuItemSelected => MenuColor(ui.Tint);
        public override DrawingColor MenuItemBorder => MenuItemSelected;
        public override DrawingColor MenuBorder => MenuColor(ui.Border);
        public override DrawingColor SeparatorDark => MenuBorder;
        public override DrawingColor SeparatorLight => MenuBorder;
    }

    internal sealed class MenuRenderer(Ui ui) : Forms.ToolStripProfessionalRenderer(new MenuColors(ui))
    {
        protected override void OnRenderItemCheck(Forms.ToolStripItemImageRenderEventArgs e)
        {
            // The system glyph can exceed the check margin at fractional display scales.
            var bounds = e.ImageRectangle;
            float size = Math.Min(bounds.Width, bounds.Height);
            if (size <= 0) return;
            float x = bounds.Left + bounds.Width / 2f;
            float y = bounds.Top + bounds.Height / 2f;
            using var pen = new Drawing.Pen(MenuColor(ui.AccentText), size * .12f)
            {
                StartCap = Drawing2D.LineCap.Round,
                EndCap = Drawing2D.LineCap.Round,
                LineJoin = Drawing2D.LineJoin.Round
            };
            var state = e.Graphics.Save();
            try
            {
                e.Graphics.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
                e.Graphics.DrawLines(pen, new Drawing.PointF[]
                {
                    new(x - .34f * size, y),
                    new(x - .11f * size, y + .23f * size),
                    new(x + .34f * size, y - .25f * size)
                });
            }
            finally { e.Graphics.Restore(state); }
        }
    }

    public static void StyleMenu(Forms.ContextMenuStrip menu)
    {
        var ui = new Ui();
        menu.ForeColor = MenuColor(ui.Text);
        menu.Renderer = SystemParameters.HighContrast ? new Forms.ToolStripSystemRenderer() : new MenuRenderer(ui);
        int gap = Math.Max(4, menu.Font.Height / 4);
        menu.Padding = new Forms.Padding(0, gap, 0, gap);
        foreach (Forms.ToolStripItem item in menu.Items)
            if (item is Forms.ToolStripMenuItem) item.Padding = new Forms.Padding(gap, gap, gap * 2, gap);
    }

    public void Apply(Window window)
    {
        window.FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        window.FontSize = 14;
        window.UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
        window.Background = Canvas;
        window.Foreground = Text;
        var resources = window.Resources;
        resources["Canvas"] = Canvas;
        resources["Surface"] = Surface;
        resources["Ink"] = Text;
        resources["Secondary"] = Muted;
        resources["Divider"] = Border;
        resources["Outline"] = Outline;
        resources["Accent"] = Accent;
        resources["OnAccent"] = OnAccent;
        resources["AccentText"] = AccentText;
        resources["Tint"] = Tint;
        resources["SegmentTrack"] = highContrast ? Canvas : Hex(dark ? 0x35353F : 0xE4E4ED);
        resources["SegmentBorder"] = highContrast ? Text : Brushes.Transparent;
        resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/BmhTrakt;component/Controls.xaml", UriKind.Relative)
        });
        window.SourceInitialized += (_, _) =>
        {
            ScaleForText(window, new Windows.UI.ViewManagement.UISettings().TextScaleFactor);
            if (dark && !highContrast)
            {
                int enabled = 1;
                // DWMWA_USE_IMMERSIVE_DARK_MODE. Older Windows versions ignore it.
                DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(window).Handle, 20, ref enabled, sizeof(int));
            }
        };
    }

    // WPF handles display DPI. Windows also offers a separate text-size setting.
    // Grow the controls with the text and keep virtualized lists in a bounded viewport.
    internal static void ScaleForText(Window window, double factor)
    {
        if (factor <= 1 || window.Content is not FrameworkElement content) return;
        var area = SystemParameters.WorkArea;
        double minimumWidth = window.MinWidth, minimumHeight = window.MinHeight;
        window.MinWidth = Math.Min(area.Width, minimumWidth * factor);
        window.MinHeight = Math.Min(area.Height, minimumHeight * factor);
        window.Width = Math.Min(area.Width, window.Width * factor);
        if (double.IsFinite(window.MaxHeight)) window.MaxHeight = Math.Min(area.Height, window.MaxHeight * factor);
        if (double.IsFinite(window.Height)) window.Height = Math.Min(area.Height, window.Height * factor);
        content.LayoutTransform = new ScaleTransform(factor, factor);

        bool wide = minimumWidth * factor > area.Width;
        bool tall = minimumHeight * factor > area.Height;
        if (!wide && !tall) return;
        window.Content = null;
        if (wide) content.Width = minimumWidth;
        if (tall) content.Height = minimumHeight;
        window.Content = new ScrollViewer
        {
            Content = content, Focusable = false,
            HorizontalScrollBarVisibility = wide ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = tall ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
        };
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public Window Window(string title, double width, double height, Panel body, bool scrollable = true)
    {
        var area = SystemParameters.WorkArea;
        var window = new Window
        {
            Title = title, Width = Math.Min(width, area.Width),
            Height = scrollable ? double.NaN : Math.Min(height, area.Height),
            SizeToContent = scrollable ? SizeToContent.Height : SizeToContent.Manual,
            MaxHeight = scrollable ? Math.Min(height, area.Height) : double.PositiveInfinity,
            MinWidth = Math.Min(460, Math.Min(width, area.Width)),
            MinHeight = scrollable ? 0 : Math.Min(350, area.Height),
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = scrollable ? Scroll(body) : body
        };
        Apply(window);
        return window;
    }

    public static ScrollViewer Scroll(UIElement content) => new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = content,
        Focusable = false
    };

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
            string file = service switch { "IMDb" => "IMDb.png", "豆瓣" => "Douban.ico", "BmhTrakt" => "Sync.ico", _ => "Trakt.png" };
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
        Margin = new Thickness(0, 3, 0, 5), FontWeight = size >= 16 ? FontWeights.SemiBold : FontWeights.Normal
    };

    public Border Card(UIElement content) => new()
    {
        Child = content, Background = Surface, BorderBrush = Border, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12), Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 7, 0, 9)
    };

    public TextBlock Symbol(string glyph, int size = 16) => new()
    {
        Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        FontSize = size, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };

    public Button Button(string content, RoutedEventHandler? click = null, bool primary = false)
    {
        var button = new Button
        {
            Content = content, Padding = new Thickness(13, 6, 13, 6),
            Margin = new Thickness(0, 3, 8, 3), MinHeight = 34,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = primary ? OnAccent : Text, Background = primary ? Accent : Surface,
            BorderBrush = primary ? Accent : Border, BorderThickness = new Thickness(1), Cursor = Cursors.Hand
        };
        if (click is not null) button.Click += click;
        return button;
    }

    public TextBox Input(string initial = "", bool multi = false) => new()
    {
        Text = initial, Foreground = Text, Background = Surface, BorderBrush = Outline, CaretBrush = Text,
        Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 4, 0, 7),
        MinHeight = multi ? 85 : 34, AcceptsReturn = multi,
        VerticalContentAlignment = multi ? VerticalAlignment.Top : VerticalAlignment.Center,
        TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap,
        VerticalScrollBarVisibility = multi ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
    };

    public Grid Search(TextBox input, string placeholder)
    {
        AutomationProperties.SetName(input, placeholder);
        input.Padding = new Thickness(32, 6, 32, 6);
        input.Margin = new Thickness(0);
        var glass = Symbol("\uE721", 14);
        glass.Margin = new Thickness(11, 0, 0, 0);
        glass.Foreground = Muted;
        glass.HorizontalAlignment = HorizontalAlignment.Left;
        var hint = Label(placeholder, muted: true);
        hint.Margin = new Thickness(33, 0, 6, 0);
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.TextWrapping = TextWrapping.NoWrap;
        hint.TextTrimming = TextTrimming.CharacterEllipsis;
        hint.IsHitTestVisible = false;
        var clear = Button("", (_, _) => { input.Clear(); input.Focus(); });
        clear.Content = Symbol("\uE711", 11);
        clear.Background = clear.BorderBrush = Brushes.Transparent;
        clear.Margin = new Thickness(0, 0, 4, 0);
        clear.Padding = new Thickness(0);
        clear.Width = clear.MinHeight = clear.Height = 26;
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        clear.ToolTip = "清除搜索 (Esc)";
        AutomationProperties.SetName(clear, "清除搜索");
        void Refresh()
        {
            hint.Visibility = input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            clear.Visibility = input.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        Refresh();
        input.TextChanged += (_, _) => Refresh();
        input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || input.Text.Length == 0) return;
            input.Clear();
            e.Handled = true;
        };
        return new Grid { Children = { input, glass, hint, clear } };
    }

    public bool Confirm(Window? owner, string title, string message, string accept,
        string cancel = "取消", bool destructive = false) =>
        Prompt(owner, title, message, accept, cancel, destructive);

    public void Inform(string title, string message) => Prompt(null, title, message, "关闭", null, false);

    private bool Prompt(Window? owner, string title, string message, string accept, string? cancel, bool destructive)
    {
        var body = Body();
        var dialog = Window("爆米花同步", 445, 560, body);
        dialog.ResizeMode = ResizeMode.NoResize;
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            dialog.ShowInTaskbar = false;
        }
        body.Children.Add(Label(title, 20));
        body.Children.Add(Label(message));
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 15, 0, 0) };
        if (cancel is not null)
        {
            var back = Button(cancel);
            back.IsCancel = true;
            back.MinWidth = 80;
            buttons.Children.Add(back);
        }
        var action = Button(accept, (_, _) => dialog.DialogResult = true, !destructive);
        action.Margin = new Thickness(0, 3, 0, 3);
        action.MinWidth = 80;
        action.IsDefault = action.IsCancel = cancel is null;
        if (destructive) action.Foreground = Danger;
        buttons.Children.Add(action);
        body.Children.Add(buttons);
        dialog.ContentRendered += (_, _) => buttons.Children[0].Focus();
        return dialog.ShowDialog() == true;
    }
}
