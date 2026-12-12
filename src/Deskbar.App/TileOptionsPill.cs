using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tiling;
using Deskbar.Windows.Monitoring;

namespace Deskbar.App;

// THE TILE OPTIONS PILL (task 44994962; FloatingBar.TileOptions.cs decides when it shows, Tiler.Options.cs does the
// moves). Petre picked option A of the mockup (https://claude.ai/artifact/5AmZnfLgGS2mnjRkQmftUM): one row, the app's
// name, five screen glyphs (Whole screen, Left, Right, Top and Bottom half) and Break out. The glyph of the place the
// window is in now is lit, so the pill also shows the current layout. After the glyphs, "Pin here" (or "Unpin" on a
// pinned tile; task 124d6d06, Tiler.Lock.cs): a pinned tile keeps its exact rectangle while the others tile around it.
//
// Built like the arrival label (ArrivalLabel) and for the same reasons: the same dark pill with an edge in the
// workspace's colour, the same outlined Break out, never activated (WS_EX_NOACTIVATE, so a click on it does not take
// focus from the window), never on the taskbar or in Alt+Tab (WS_EX_TOOLWINDOW), and topmost while it is up. Not
// click-through: its buttons take the click.
sealed class TileOptionsPill : Window
{
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new QuietWindowPeer(this);

    static readonly Brush Ink = Frozen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF4, 0xF8)));
    static readonly Brush Dim = Frozen(new SolidColorBrush(Color.FromRgb(0xC8, 0xCC, 0xD6)));
    static readonly Brush Ground = Frozen(new SolidColorBrush(Color.FromRgb(0x11, 0x14, 0x1B)));

    readonly IReadOnlyDictionary<TilePlace, Button> places;
    readonly Button breakOut;
    readonly Button pin;

    // `current` is the place the window is in now (lit), None for none the pill names. `pinned` says whether the tile is
    // pinned now, so the pin button reads "Unpin" rather than "Pin here". `onPlace`, `onBreakOut` and `onPin` run the
    // move; the caller closes the pill.
    public TileOptionsPill(string text, Color colour, Maybe<TilePlace> current, Action<TilePlace> onPlace, Action onBreakOut,
        bool pinned, Action onPin)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.WidthAndHeight;
        // Off screen until Place, so the first Show draws nothing anywhere.
        Left = -32000;
        Top = -32000;
        Title = "Deskbar tile options";
        UseLayoutRounding = true;

        var edge = Frozen(new SolidColorBrush(colour));
        places = Enum.GetValues<TilePlace>()
            .ToDictionary(place => place, place => GlyphButton(place, current.HasValue && current.Value == place, edge, onPlace));

        breakOut = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new Path
                    {
                        Data = BreakOutGlyph.Shape,
                        Stroke = Ink,
                        StrokeThickness = 1.4,
                        Stretch = Stretch.Uniform,
                        Width = 11,
                        Height = 11,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0),
                        SnapsToDevicePixels = true,
                    },
                    new TextBlock { Text = "Break out", VerticalAlignment = VerticalAlignment.Center },
                },
            },
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = Ink,
            Background = Brushes.Transparent,
            BorderBrush = edge,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 3, 11, 3),
            MinHeight = 26,
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = BreakOutGlyph.WindowTooltip,
            Template = ArrivalLabel.PillButton(),
        };
        breakOut.Click += (_, _) => onBreakOut();

        // A plain text button, quieter than Break out (no edge): it changes how the tile behaves, not where it is.
        // Lifted like a lit glyph while the tile is pinned, so the pill shows the pin as it shows the place.
        pin = new Button
        {
            Content = pinned ? FloatingBar.UnpinHeader : FloatingBar.PinHeader,
            FontSize = 12,
            Foreground = Ink,
            Background = pinned ? Frozen(new SolidColorBrush(Color.FromRgb(0x3B, 0x42, 0x52))) : Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(9, 3, 9, 3),
            MinHeight = 26,
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = pinned
                ? "Let the other tiles resize this one again"
                : "Keep this tile's place and size; other windows tile around it",
            Template = ArrivalLabel.PillButton(),
        };
        pin.Click += (_, _) => onPin();

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = Dim,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        places.Values.ToList().ForEach(b => row.Children.Add(b));
        row.Children.Add(pin);
        // A hairline between the layout glyphs and Break out, as in the mockup.
        row.Children.Add(new Border { Width = 1, Height = 16, Background = Dim, Opacity = 0.35, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(breakOut);

        Content = new Border
        {
            Background = Ground,
            BorderBrush = edge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12, 4, 4, 4),
            Child = row,
        };
    }

    // For the tests.
    internal Button PlaceButton(TilePlace place) => places[place];

    internal Button BreakOutButton => breakOut;

    internal Button PinButton => pin;

    public nint Handle => new WindowInteropHelper(this).EnsureHandle();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE,
            NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE) | (nint)(NativeMethods.WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
    }

    const long WS_EX_NOACTIVATE = 0x08000000;

    // Centred on `frame` (the window's visible frame, physical pixels), `topDip` DIPs below its top edge, at the scale
    // of the window's screen: as ArrivalLabel.Place, first onto that screen so Windows rescales the pill, then centred
    // by the size it has there.
    public void Place(NativeMethods.RECT frame, int topDip)
    {
        var hwnd = Handle;
        const uint flags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER;
        NativeMethods.SetWindowPos(hwnd, 0, frame.Left + topDip, frame.Top + topDip, 0, 0, flags);
        UpdateLayout();
        if (!NativeMethods.GetWindowRect(hwnd, out var size)) return;
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        var top = (int)Math.Round(topDip * (dpi == 0 ? 96 : dpi) / 96.0);
        var width = size.Right - size.Left;
        NativeMethods.SetWindowPos(hwnd, 0, frame.Left + (frame.Right - frame.Left - width) / 2, frame.Top + top, 0, 0, flags);
    }

    // One screen glyph: an outlined screen with the part the window would take filled. The lit one (where the window
    // is now) has a lifted background and its fill in the workspace's colour.
    static Button GlyphButton(TilePlace place, bool lit, Brush edge, Action<TilePlace> onPlace)
    {
        const double w = 18, h = 13;
        var fill = lit ? edge : Dim;
        var canvas = new Canvas { Width = w, Height = h };
        canvas.Children.Add(new Rectangle { Width = w, Height = h, RadiusX = 1.5, RadiusY = 1.5, Stroke = fill, StrokeThickness = 1 });
        var (x, y, pw, ph) = place switch
        {
            TilePlace.Left => (1.5, 1.5, 7.0, 10.0),
            TilePlace.Right => (9.5, 1.5, 7.0, 10.0),
            TilePlace.Top => (1.5, 1.5, 15.0, 4.5),
            TilePlace.Bottom => (1.5, 7.0, 15.0, 4.5),
            _ => (1.5, 1.5, 15.0, 10.0),
        };
        var part = new Rectangle { Width = pw, Height = ph, Fill = fill };
        Canvas.SetLeft(part, x);
        Canvas.SetTop(part, y);
        canvas.Children.Add(part);

        var button = new Button
        {
            Content = canvas,
            Width = 30,
            Height = 26,
            Padding = new Thickness(0),
            Background = lit ? Frozen(new SolidColorBrush(Color.FromRgb(0x3B, 0x42, 0x52))) : Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = place switch
            {
                TilePlace.Whole => "Whole screen",
                TilePlace.Left => "Left half",
                TilePlace.Right => "Right half",
                TilePlace.Top => "Top half",
                _ => "Bottom half",
            },
            Template = ArrivalLabel.PillButton(),
        };
        System.Windows.Automation.AutomationProperties.SetName(button, (string)button.ToolTip);
        button.Click += (_, _) => onPlace(place);
        return button;
    }

    static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
