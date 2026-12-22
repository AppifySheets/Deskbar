using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Deskbar.App;

// THE BREAK-OUT BUTTON'S LOOK (Deskbar task 5cdf68d4, WorkspaceManager.BreakOut.cs has the move). One small square with
// a window and an arrow leaving it, the glyph of the mockup Petre picked ("A: after the name"), drawn as a Path rather
// than a font glyph so it is the same on every machine and scales with the strip. Used twice: after a screen strip's
// name tag (the whole screen) and at the right edge of a strip tab while the pointer is on it (that one window).
//
// A Border with its own click rather than a Button: the strips forward every press to the bar's press bookkeeping
// (FloatingBar.NoteStripPress), and a Button nested in a tab's IconButton would also have to stand off that button's
// click and orphan-release handling. The Border handles its press, so the tab's Click never runs. The tab's DRAG is
// another matter: it listens on the tab's Preview events, which reach the tab before this Border, so StripTab tells
// the drag to stand down while a press is on the button (FloatingBar.pressOnBreakOut).
static class BreakOutGlyph
{
    // The window (a square) and the arrow leaving its top-right corner, in a 16 x 16 box, as in the mockup's SVG.
    // Internal for the "opened here" label's Break out button (ArrivalLabel, task ac32dd7a), which draws it in its pill.
    internal static readonly Geometry Shape = Frozen(Geometry.Parse("M1.5,4.5 H11.5 V14.5 H1.5 Z M8,1.5 H14.5 V8 M14.5,1.5 L7.5,8.5"));

    // The ink at rest and under the pointer, and the hover fill: the strip's quiet grey, white, and one step above the
    // strip's surface, as the mockup drew them.
    static readonly Brush InkRest = Frozen(new SolidColorBrush(Theme.Paint(Color.FromRgb(0xCF, 0xD3, 0xDA))));
    static readonly Brush InkHot = Theme.Bright;
    static readonly Brush FillHot = Frozen(new SolidColorBrush(Theme.Paint(Color.FromRgb(0x33, 0x36, 0x3F))));

    public const string Tooltip = "Move this screen's windows to a new workspace";
    public const string WindowTooltip = "Break out to a new workspace";

    // A `size`-DIP square button that runs `click` on a left click. `tooltip` says what it moves.
    public static Border Button(double size, string tooltip, Action click)
    {
        var path = new Path
        {
            Data = Shape,
            Stroke = InkRest,
            StrokeThickness = 1.4,
            Stretch = Stretch.Uniform,
            Width = Math.Round(size * 0.55),
            Height = Math.Round(size * 0.55),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
        };
        var button = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(3),
            // Transparent, not null, so the whole square answers the pointer and not only the strokes.
            Background = Brushes.Transparent,
            Child = path,
            ToolTip = tooltip,
            Cursor = Cursors.Hand,
        };
        // A click is a press AND its release on the button. Without a capture the release only reaches the button while
        // the pointer is over it, so IsMouseOver would let a press made elsewhere (the name tag) and released here count
        // as a click (review of the first draft). Leaving forgets the press.
        var pressed = false;
        button.MouseEnter += (_, _) => (button.Background, path.Stroke) = (FillHot, InkHot);
        button.MouseLeave += (_, _) =>
        {
            (button.Background, path.Stroke) = (Brushes.Transparent, InkRest);
            pressed = false;
        };
        // Handled on the press as well as the release, so neither travels on to a tab or the strip underneath.
        button.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            pressed = true;
        };
        button.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!pressed) return;
            pressed = false;
            click();
        };
        return button;
    }

    static T Frozen<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze) freezable.Freeze();
        return freezable;
    }
}
