using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// #398: a window that will not go as small as its cell gets a cell its size, and the room comes from the cells beside
// it in the same split that can spare it (GridLayout.Fit). The issue's own case is the first test: three columns, and
// the middle one's window (Edge) will not go narrower than 627 px.
public class GridLayoutMinimumTests
{
    const int Gap = 10;
    static readonly WindowRect Area = new(0, 0, 1536, 800);
    static readonly TileLayout ThreeColumns = Tree(Across(C(L, 1.0 / 3), C(L, 1.0 / 3), C(L, 1.0 / 3)));

    [Fact]
    public void A_column_too_narrow_for_its_window_is_widened_and_its_neighbours_pay_for_it()
    {
        var even = GridLayout.Arrange(Area, 3, Gap, ThreeColumns);
        Assert.True(even[1].Width < 627, $"the case needs a column narrower than the window: {even[1]}");

        var fitted = GridLayout.Arrange(Area, 3, Gap, ThreeColumns, [null, new TileMinimum(627, 0), null]);

        Assert.True(fitted[1].Width >= 627, $"the middle tile is still too narrow: {fitted[1]}");
        // The two neighbours give up the same amount, since they had the same to spare.
        Assert.InRange(fitted[0].Width - fitted[2].Width, -1, 1);
        // Exactly one gap between neighbours, and the outer edges where they were: nothing overlaps, nothing is lost.
        Assert.Equal(Gap, fitted[1].Left - fitted[0].Right);
        Assert.Equal(Gap, fitted[2].Left - fitted[1].Right);
        Assert.Equal(even[0].Left, fitted[0].Left);
        Assert.Equal(even[2].Right, fitted[2].Right);
    }

    // A neighbour with a minimum of its own gives only what it can spare, and the other one gives the rest.
    [Fact]
    public void A_neighbour_never_goes_below_its_own_minimum()
    {
        var fitted = GridLayout.Arrange(Area, 3, Gap, ThreeColumns, [new TileMinimum(480, 0), new TileMinimum(627, 0), null]);

        Assert.True(fitted[0].Width >= 480, $"the left tile was squeezed below its minimum: {fitted[0]}");
        Assert.True(fitted[1].Width >= 627, $"the middle tile is still too narrow: {fitted[1]}");
    }

    // Stacked tiles work the same way down a column.
    [Fact]
    public void A_row_too_short_for_its_window_is_made_taller()
    {
        var stacked = Tree(Down(C(L, 0.5), C(L, 0.5)));

        var fitted = GridLayout.Arrange(Area, 2, Gap, stacked, [new TileMinimum(0, 500), null]);

        Assert.True(fitted[0].Height >= 500, $"the top tile is still too short: {fitted[0]}");
        Assert.Equal(Gap, fitted[1].Top - fitted[0].Bottom);
    }

    // When the minimums cannot all fit, the shares stand: the overlap the window insists on, and nobody else squeezed.
    [Fact]
    public void Minimums_that_cannot_all_fit_leave_the_layout_as_it_was() =>
        Assert.Equal(
            GridLayout.Arrange(Area, 3, Gap, ThreeColumns),
            GridLayout.Arrange(Area, 3, Gap, ThreeColumns, [new TileMinimum(900, 0), new TileMinimum(900, 0), null]));

    [Fact]
    public void No_minimums_is_the_layout_exactly() =>
        Assert.Equal(
            GridLayout.Arrange(Area, 3, Gap, ThreeColumns),
            GridLayout.Arrange(Area, 3, Gap, ThreeColumns, [null, null, null]));

    // The opening holds no window, so the minimums skip it: the second minimum belongs to the window after it.
    [Fact]
    public void The_opening_takes_no_minimum()
    {
        var withOpening = ThreeColumns with { Opening = 1 };

        var fitted = GridLayout.Arrange(Area, 2, Gap, withOpening, [null, new TileMinimum(627, 0)]);

        Assert.Equal(2, fitted.Count);
        Assert.True(fitted[1].Width >= 627, $"the window after the opening did not get its minimum: {fitted[1]}");
    }

    // Task 7086a39e: a window that will go no wider than its cell's share (TileMaximum) gets a cell its width, and what
    // it gives up goes to the cells beside it, in proportion to their size.
    [Fact]
    public void A_column_wider_than_its_window_will_go_gives_the_rest_to_its_neighbours()
    {
        var fitted = GridLayout.Arrange(Area, 3, Gap, ThreeColumns, [], [null, new TileMaximum(300, null), null]);

        Assert.Equal(300, fitted[1].Width);
        Assert.InRange(fitted[0].Width - fitted[2].Width, -1, 1);
        Assert.Equal(Gap, fitted[1].Left - fitted[0].Right);
        Assert.Equal(Gap, fitted[2].Left - fitted[1].Right);
        Assert.Equal(Gap, fitted[0].Left);
        Assert.Equal(Area.Right - Gap, fitted[2].Right);
    }

    // A neighbour with a maximum of its own takes no more than that; the one without takes the rest.
    [Fact]
    public void A_neighbour_never_grows_past_its_own_maximum()
    {
        var fitted = GridLayout.Arrange(Area, 3, Gap, ThreeColumns, [], [new TileMaximum(520, null), new TileMaximum(300, null), null]);

        // Up to half a gap over: the left cell is on the screen's edge (see Room_no_window_can_use_stays_in_the_last_cell).
        Assert.True(fitted[0].Width <= 520 + Gap / 2, $"the left tile grew past its maximum: {fitted[0]}");
        Assert.Equal(300, fitted[1].Width);
        Assert.Equal(Area.Right - Gap, fitted[2].Right);
    }

    // Every window capped: each gets its maximum, and the room nobody can use stays in the last cell.
    [Fact]
    public void Room_no_window_can_use_stays_in_the_last_cell()
    {
        var halves = Tree(Across(C(L, 0.5), C(L, 0.5)));

        var fitted = GridLayout.Arrange(Area, 2, Gap, halves, [], [new TileMaximum(400, null), new TileMaximum(400, null)]);

        // Up to half a gap more: a cell reserves a whole gap for its insets (GridLayout.Cap, as Need), and a cell on the
        // screen's edge only loses half of one.
        Assert.InRange(fitted[0].Width, 400, 400 + Gap / 2);
        Assert.Equal(Area.Right - Gap, fitted[1].Right);
    }

    // A maximum beneath the minimum: the minimum wins.
    [Fact]
    public void A_minimum_wins_over_a_smaller_maximum()
    {
        var fitted = GridLayout.Arrange(Area, 3, Gap, ThreeColumns, [null, new TileMinimum(600, 0), null], [null, new TileMaximum(300, null), null]);

        Assert.True(fitted[1].Width >= 600, $"the middle tile went below its minimum: {fitted[1]}");
    }

    // A maximum on the other axis only: a column's height is left as it was.
    [Fact]
    public void A_height_maximum_in_a_row_of_columns_changes_no_width() =>
        Assert.Equal(
            GridLayout.Arrange(Area, 3, Gap, ThreeColumns),
            GridLayout.Arrange(Area, 3, Gap, ThreeColumns, [], [null, new TileMaximum(null, 300), null]));

    // A split dragged by hand on a screen whose shares no longer say where the tiles are (a capped middle column) moves
    // from what the screen shows: the right column's left edge dragged right makes it narrower and leaves the left
    // column alone. Moved on the shares alone, the right column came out wider and the left one shrank.
    [Fact]
    public void A_drag_beside_a_capped_column_moves_from_what_the_screen_shows()
    {
        var area = new WindowRect(0, 0, 1920, 800);
        TileMaximum?[] caps = [null, new TileMaximum(300, null), null];
        var before = GridLayout.Arrange(area, 3, 0, ThreeColumns, [], caps);
        Assert.Equal(1110, before[2].Left);

        var basis = GridLayout.AsShown(area, 3, 0, ThreeColumns, [], caps);
        var moved = SplitMove.Apply(basis, area, 0, 2, Edges.Left, before[2] with { Left = 1210 }, regroup: false).Value;
        var after = GridLayout.Arrange(area, 3, 0, moved.Layout, [], caps);

        Assert.True(after[2].Width < before[2].Width, $"the dragged column grew: {before[2]} to {after[2]}");
        Assert.Equal(300, after[1].Width);
    }

    // No limits: the layout as it is, so a plain screen's drag is the drag it always was.
    [Fact]
    public void The_layout_as_shown_without_limits_is_the_layout() =>
        Assert.Same(ThreeColumns, GridLayout.AsShown(Area, 3, Gap, ThreeColumns, [null, null, null], []));
}
