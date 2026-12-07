using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Deskbar.Windows.Monitoring;

namespace Deskbar.App;

// THE "<app> OPENED HERE · Undo" LABEL ON A NEW TILE (task 33cb17a9; FloatingBar.ArrivalFlash.cs shows and hides it).
// Petre picked the label ON the new tile over the screen's strip, from the mockup
// (https://claude.ai/artifact/AR8nmykiwBx2XQEXxc1RLo): the ring, the label and the window sit in one spot, where the eye
// already goes.
//
// Look, as drawn in the mockup: a dark pill (#11141B) with a 1 px edge in the workspace's colour, 13 DIP text, and an
// Undo button filled with that colour. It is a window of its own because it sits over another program's window.
//
// It must not get in the way, so it is:
//   * never activated (ShowActivated false, WS_EX_NOACTIVATE): clicking Undo does not take focus from the window you
//     work in, and showing it never does;
//   * never on the taskbar, in Alt+Tab, in the bar's window list or tiled (ShowInTaskbar false, WS_EX_TOOLWINDOW: the
//     Tiler and the bar only take taskbar candidates);
//   * topmost while it is up, a few seconds at most, so a window raised over the new tile cannot hide it.
// Unlike RingFrame it is NOT click-through: the Undo button has to take the click.
sealed class ArrivalLabel : Window
{
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new QuietWindowPeer(this);

    readonly Button undo;

    public ArrivalLabel(string text, Color colour, Action onUndo)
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
        Title = "Deskbar arrival";
        UseLayoutRounding = true;

        var edge = Frozen(new SolidColorBrush(colour));
        undo = new Button
        {
            Content = "Undo",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = Frozen(new SolidColorBrush(Color.FromRgb(0x11, 0x14, 0x1B))),
            Background = edge,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 4, 12, 4),
            MinHeight = 26,
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = "Put the tiles back as they were and leave this window floating",
            Template = PillButton(),
        };
        undo.Click += (_, _) => onUndo();

        Content = new Border
        {
            Background = Frozen(new SolidColorBrush(Color.FromRgb(0x11, 0x14, 0x1B))),
            BorderBrush = edge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12, 5, 5, 5),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new TextBlock
                    {
                        Text = text,
                        FontSize = 13,
                        Foreground = Frozen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF4, 0xF8))),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 10, 0),
                        MaxWidth = 360,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                    undo,
                },
            },
        };
    }

    // For the tests.
    internal Button UndoButton => undo;

    public nint Handle => new WindowInteropHelper(this).EnsureHandle();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE,
            NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE) | (nint)(NativeMethods.WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
    }

    const long WS_EX_NOACTIVATE = 0x08000000;

    // Centred at the top of `tile` (physical pixels), `insetDip` DIPs down from its top edge. In two steps, both in
    // pixels through SetWindowPos (RingFrame.Place has the reason): first onto the tile's screen, so Windows rescales
    // the label for that screen's DPI, then centred by the size it has there, the inset at that screen's scale too.
    public void Place(NativeMethods.RECT tile, int insetDip)
    {
        var hwnd = Handle;
        const uint flags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER;
        NativeMethods.SetWindowPos(hwnd, 0, tile.Left + insetDip, tile.Top + insetDip, 0, 0, flags);
        UpdateLayout();
        if (!NativeMethods.GetWindowRect(hwnd, out var size)) return;
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        var inset = (int)Math.Round(insetDip * (dpi == 0 ? 96 : dpi) / 96.0);
        var width = size.Right - size.Left;
        NativeMethods.SetWindowPos(hwnd, 0, tile.Left + (tile.Right - tile.Left - width) / 2, tile.Top + inset, 0, 0, flags);
    }

    // A rounded button with no hover chrome from the theme: the fill is the workspace colour, slightly lifted on hover.
    static ControlTemplate PillButton()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(13));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Button.Background))
            { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding(nameof(Button.Padding))
            { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(OpacityProperty, 0.85));
        template.Triggers.Add(hover);
        return template;
    }

    static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
