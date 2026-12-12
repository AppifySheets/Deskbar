using System.Windows;
using System.Windows.Controls;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// Deskbar task 6f2f02d7: a docked bar whose rows are taller than the screen clipped its last rows with no sign. The rows
// now sit in a BarRowsPanel inside a RowsAreaPanel: the rows get only the height the rest of the area leaves, everything
// under the first row scrolls, and the row in front is brought into view. These build the two panels alone, ten rows of
// 20 DIP and a 30 DIP stand-in for the window list under them, so every number below is plain arithmetic.
public class BarRowsPanelTests
{
    static (RowsAreaPanel area, BarRowsPanel rows, Border under) Build()
    {
        var rows = new BarRowsPanel();
        Enumerable.Range(0, 10).ToList().ForEach(i => rows.Children.Add(new Border { Height = 20, Tag = i }));
        var under = new Border { Height = 30 };
        var area = new RowsAreaPanel();
        area.Children.Add(rows);
        area.Children.Add(under);
        return (area, rows, under);
    }

    static void Lay(RowsAreaPanel area, double height)
    {
        area.Measure(new Size(200, height));
        area.Arrange(new Rect(0, 0, 200, double.IsPositiveInfinity(height) ? area.DesiredSize.Height : height));
        area.UpdateLayout();
    }

    static double TopOf(UIElement row, UIElement panel) => row.TranslatePoint(new Point(0, 0), panel).Y;

    [Fact]
    public void Rows_taller_than_the_area_get_the_height_left_and_the_list_under_them_stays_in_sight() => StaThread.Run(() =>
    {
        var (area, rows, under) = Build();
        Lay(area, 150);

        // 200 DIP of rows, 150 of area, 30 of it for the list under them: the rows get 120 and overflow by 80.
        Assert.Equal(200, rows.FullHeight);
        Assert.Equal(120, rows.RenderSize.Height);
        Assert.Equal(80, rows.Overflow);
        Assert.Equal(120, TopOf(under, area));
        // Unscrolled: the four rows past the cut are counted, none above.
        Assert.Equal(0, rows.HiddenAbove);
        Assert.Equal(4, rows.HiddenBelow);
    });

    [Fact]
    public void The_row_in_front_is_scrolled_into_view_and_the_first_row_stays_put() => StaThread.Run(() =>
    {
        var (area, rows, _) = Build();
        Lay(area, 150);

        var last = (Border)rows.Children[9];
        rows.KeepInView(last, "last");
        area.UpdateLayout();

        // The smallest scroll that shows the last row whole: its foot on the panel's foot.
        Assert.Equal(80, rows.Offset);
        Assert.Equal(100, TopOf(last, rows));
        // The first row (the pinned row on the bar) never moves; rows scrolled under it are clipped away.
        Assert.Equal(0, TopOf(rows.Children[0], rows));
        Assert.NotNull(rows.Children[4].Clip);
        Assert.Equal(0, rows.Children[4].Clip!.Bounds.Height);
        Assert.Null(rows.Children[5].Clip);
        Assert.Equal(4, rows.HiddenAbove);
        Assert.Equal(0, rows.HiddenBelow);
    });

    [Fact]
    public void A_scroll_by_hand_stays_until_another_row_comes_in_front() => StaThread.Run(() =>
    {
        var (area, rows, _) = Build();
        Lay(area, 150);
        rows.KeepInView((Border)rows.Children[9], "last");
        area.UpdateLayout();

        rows.ScrollTo(0);
        area.UpdateLayout();
        // The same row in front, the same overflow: the bar's pass after every layout must not undo the scroll.
        rows.KeepInView((Border)rows.Children[9], "last");
        area.UpdateLayout();
        Assert.Equal(0, rows.Offset);
        Assert.Null(rows.Children[1].Clip);

        // Another row in front does bring it into view.
        rows.KeepInView((Border)rows.Children[7], "seventh");
        area.UpdateLayout();
        Assert.Equal(40, rows.Offset);
    });

    // Review of this change: a long window list under the rows on a short screen left the rows less than the first row's
    // height, and the first row carries Start, search and the bar's buttons. It keeps its height whatever is left.
    [Fact]
    public void The_first_row_keeps_its_height_when_the_list_under_the_rows_takes_nearly_all_of_it() => StaThread.Run(() =>
    {
        var (area, rows, under) = Build();
        under.Height = 140;
        Lay(area, 150);
        Assert.Equal(20, rows.RenderSize.Height);
        Assert.Equal(0, TopOf(rows.Children[0], rows));
    });

    // Review of this change: the row in front can be taller than the band under the first row (its titled window list).
    // Brought into view, it shows its top, not its foot.
    [Fact]
    public void A_row_in_front_taller_than_the_band_shows_its_top() => StaThread.Run(() =>
    {
        var (area, rows, _) = Build();
        var tall = (Border)rows.Children[6];
        tall.Height = 150;
        Lay(area, 150);
        rows.KeepInView(tall, "tall");
        area.UpdateLayout();
        // Row 6 starts at 120 unscrolled; its top lands right under the first row's foot (20).
        Assert.Equal(100, rows.Offset);
        Assert.Equal(20, TopOf(tall, rows));
    });

    [Fact]
    public void Rows_that_fit_and_a_floating_bar_never_scroll() => StaThread.Run(() =>
    {
        var (area, rows, under) = Build();
        Lay(area, 400);
        Assert.Equal(0, rows.Overflow);
        Assert.Equal(200, rows.RenderSize.Height);
        Assert.Equal(200, TopOf(under, area));
        Assert.False(rows.ClipToBounds);

        // A floating bar sizes to its content: the area is measured with no height limit and the rows get all of it.
        Lay(area, double.PositiveInfinity);
        Assert.Equal(0, rows.Overflow);
        Assert.Equal(230, area.DesiredSize.Height);
    });
}
