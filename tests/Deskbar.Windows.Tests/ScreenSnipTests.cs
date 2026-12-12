using System.Windows;
using Deskbar.App.Voice;
using Deskbar.Windows.Voice;

namespace Deskbar.Windows.Tests;

// A screenshot taken while speaking (Deskbar task 7387962b): where a rectangle dragged on one monitor's overlay lands on
// the picture of both screens (ScreenSnip.AreaOf), and how far that picture is scaled down (ScreenSnip.ScaleFor). The
// overlay itself needs a person's drag and was left to the manual test script (VN26).
public class ScreenSnipTests
{
    // Two 4K screens side by side, the second to the left of the primary, as Windows numbers them (negative x).
    static readonly PixelRect Primary = new(0, 0, 3840, 2160);
    static readonly PixelRect Left = new(-3840, 0, 0, 2160);
    static readonly PixelRect Desktop = new(-3840, 0, 3840, 2160);

    [Fact]
    public void A_drag_on_the_primary_lands_right_of_the_left_screen_on_the_picture()
    {
        var area = ScreenSnip.AreaOf(Desktop, Primary, new Point(0.25, 0.5), new Point(0.5, 0.75));

        Assert.Equal(new Int32Rect(3840 + 960, 1080, 960, 540), area);
    }

    [Fact]
    public void A_drag_made_backwards_is_the_same_area()
    {
        Assert.Equal(
            ScreenSnip.AreaOf(Desktop, Left, new Point(0.1, 0.1), new Point(0.2, 0.3)),
            ScreenSnip.AreaOf(Desktop, Left, new Point(0.2, 0.3), new Point(0.1, 0.1)));
    }

    [Fact]
    public void A_click_outlines_nothing_and_a_drag_past_the_edge_stops_at_it()
    {
        Assert.Null(ScreenSnip.AreaOf(Desktop, Primary, new Point(0.5, 0.5), new Point(0.5005, 0.5005)));
        Assert.Equal(new Int32Rect(3840 + 3456, 0, 384, 216), ScreenSnip.AreaOf(Desktop, Primary, new Point(0.9, -0.2), new Point(1.4, 0.1)));
    }

    [Fact]
    public void The_picture_is_at_most_as_wide_as_a_saved_picture_may_be()
    {
        Assert.Equal(1.0, ScreenSnip.ScaleFor(1920));
        Assert.Equal(4096 / 7680.0, ScreenSnip.ScaleFor(7680));
    }
}
