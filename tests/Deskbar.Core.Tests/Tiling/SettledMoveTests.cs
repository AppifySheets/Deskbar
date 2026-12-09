using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// Where a window goes when a drag or resize settles. Screen 1 holds A on the left and B on the right.
public class SettledMoveTests
{
    static readonly WindowHandle A = new(1);
    static readonly WindowHandle B = new(2);

    static readonly TileBoard Board = TileBoard.Empty.Join(1, A).Join(1, B);

    static readonly IReadOnlyDictionary<WindowHandle, WindowRect> Slots = new Dictionary<WindowHandle, WindowRect>
    {
        [A] = new(0, 0, 500, 600),
        [B] = new(500, 0, 1000, 600),
    };

    static MoveOutcome Decide(WindowHandle moved, WindowRect frame, int screenNow) =>
        SettledMove.Decide(moved, frame, screenNow, Board, Slots);

    [Fact]
    public void Centre_over_another_tile_swaps() =>
        Assert.Equal(new MoveOutcome.Swap(B), Decide(A, new(450, 100, 950, 500), 1));

    [Fact]
    public void Centre_over_its_own_slot_goes_back() =>
        Assert.IsType<MoveOutcome.BackToSlot>(Decide(A, new(10, 10, 400, 500), 1));

    // A resize that left the centre (x=-250) outside every tile.
    [Fact]
    public void Centre_in_no_tile_goes_back() =>
        Assert.IsType<MoveOutcome.BackToSlot>(Decide(A, new(-400, 0, -100, 600), 1));

    [Fact]
    public void Another_screen_joins_it() =>
        Assert.Equal(new MoveOutcome.JoinScreen(2), Decide(A, new(2000, 0, 2400, 600), 2));

    // --- keyboard snaps on a split tree -------------------------------------------------------------------------
    //
    // Win+Left / Win+Right swap with the tile beside, found by GEOMETRY: a tree has no columns to count, so the
    // neighbour is the nearest tile lying wholly on that side and spanning the moved tile's vertical middle. The shape
    // is Petre's after the drop that made the tree necessary: A and C side by side on top, B full width below.
    static readonly WindowHandle C = new(3);

    static readonly TileBoard Stacked = TileBoard.Empty.Join(1, A).Join(1, C).Join(1, B);

    static readonly IReadOnlyDictionary<WindowHandle, WindowRect> StackedSlots = new Dictionary<WindowHandle, WindowRect>
    {
        [A] = new(0, 0, 500, 300),
        [C] = new(500, 0, 1000, 300),
        [B] = new(0, 300, 1000, 600),
    };

    static MoveOutcome Snap(WindowHandle moved, TileArrange.Zone side, Maybe<int> beyond = default) =>
        SettledMove.Snapped(moved, side, 1, Stacked, StackedSlots, beyond);

    [Fact]
    public void A_snap_swaps_with_the_tile_wholly_on_that_side() =>
        Assert.Equal(new MoveOutcome.Swap(C), Snap(A, TileArrange.Zone.Right));

    [Fact]
    public void A_snap_with_nothing_on_that_side_goes_to_the_screen_beyond() =>
        Assert.Equal(new MoveOutcome.JoinScreen(2), Snap(A, TileArrange.Zone.Left, Maybe.From(2)));

    // B spans the whole width: no tile lies wholly beside it, and there is no screen beyond.
    [Fact]
    public void A_full_width_tile_with_no_screen_beyond_goes_back() =>
        Assert.IsType<MoveOutcome.BackToSlot>(Snap(B, TileArrange.Zone.Right));

    // With gaps, a tile's middle can fall in the gap between two tiles beside it. Then the nearer one by height wins,
    // and on a tie the first in slot order, as the column rule did.
    [Fact]
    public void A_middle_in_a_gap_picks_the_nearest_tile_by_height()
    {
        var board = TileBoard.Empty.Join(1, A).Join(1, B).Join(1, C);
        var slots = new Dictionary<WindowHandle, WindowRect>
        {
            [A] = new(8, 8, 496, 296),
            [B] = new(8, 304, 496, 592),
            [C] = new(504, 8, 992, 592),
        };

        Assert.Equal(new MoveOutcome.Swap(A), SettledMove.Snapped(C, TileArrange.Zone.Left, 1, board, slots, Maybe<int>.None));
        Assert.Equal(new MoveOutcome.Swap(B),
            SettledMove.Snapped(C, TileArrange.Zone.Left, 1, board, new Dictionary<WindowHandle, WindowRect>(slots) { [C] = new(504, 100, 992, 592) }, Maybe<int>.None));
    }

    // Task 5 review: with a gap, the left tile's middle (y 520 on 1920x1040, gap 8) falls in the gap between the middle
    // column's rows (8..516 and 524..1032), so neither row spans it, while the full-height right tile does. A snap must
    // still take the NEAREST column: the middle one, never jump over it. Its two rows tie on height (4 px each), so the
    // first in slot order, the top row, wins.
    static readonly WindowHandle D = new(4);

    static readonly TileBoard ThreeColumns = TileBoard.Empty.Join(1, A).Join(1, B).Join(1, C).Join(1, D);

    static readonly IReadOnlyDictionary<WindowHandle, WindowRect> ThreeColumnSlots =
        new[] { A, B, C, D }
            .Zip(GridLayout.Arrange(new WindowRect(0, 0, 1920, 1040), 4, 8,
                Tree(Across(C3(L, 1.0 / 3), C3(Down(C3(L, .5), C3(L, .5)), 1.0 / 3), C3(L, 1.0 / 3)))))
            .ToDictionary(p => p.First, p => p.Second);

    static TileChild C3(TileNode node, double share) => new(node, share);

    [Fact]
    public void A_snap_right_with_a_gap_takes_the_stacked_column_beside_it_not_the_one_beyond() =>
        Assert.Equal(new MoveOutcome.Swap(B), SettledMove.Snapped(A, TileArrange.Zone.Right, 1, ThreeColumns, ThreeColumnSlots, Maybe<int>.None));

    [Fact]
    public void A_snap_left_with_a_gap_takes_the_stacked_column_beside_it_not_the_one_beyond() =>
        Assert.Equal(new MoveOutcome.Swap(B), SettledMove.Snapped(D, TileArrange.Zone.Left, 1, ThreeColumns, ThreeColumnSlots, Maybe<int>.None));

    // --- screen-edge bands (spec, "Drops", step 1) -----------------------------------------------------------------
    //
    // A drop by hand in the band along an edge of the inner area of the screen under the pointer makes the window a
    // full-height column or full-width row on that side of the whole screen. Screen 1 is A | B on 1000 x 600 with no
    // gap, so the inner area is the work area; the bands are 60 px deep at the sides and 36 px at the top and bottom.
    static readonly WindowRect Inner = new(0, 0, 1000, 600);

    // x 990 is over B's tile, but in the right band, which wins over any tile under it.
    [Fact]
    public void DecideAt_in_the_right_band_is_AtEdge() =>
        Assert.Equal(new MoveOutcome.AtEdge(1, TileArrange.Zone.Right),
            SettledMove.DecideAt(A, 990, 300, 1, Board, Slots, innerAt: Inner));

    [Fact]
    public void DecideAt_off_the_bands_is_judged_by_the_tiles_as_before()
    {
        Assert.Equal(new MoveOutcome.Swap(B), SettledMove.DecideAt(A, 750, 300, 1, Board, Slots, innerAt: Inner));
        Assert.Equal(new MoveOutcome.Beside(B, TileArrange.Zone.Right), SettledMove.DecideAt(A, 900, 300, 1, Board, Slots, innerAt: Inner));
    }

    // The home screen reads the opening FIRST (ruling R6): an opening along the left edge lies under the left band,
    // and a drop there fills the opening, as it did before bands existed.
    [Fact]
    public void DecideAt_opening_wins_over_a_band()
    {
        var slots = new Dictionary<WindowHandle, WindowRect> { [A] = new(200, 0, 600, 600), [B] = new(600, 0, 1000, 600) };

        Assert.IsType<MoveOutcome.IntoOpening>(
            SettledMove.DecideAt(A, 10, 300, 1, Board, slots, openingHere: new WindowRect(0, 0, 200, 600), innerAt: Inner));
        // Past the opening, in the band of another edge and over the NEIGHBOUR's tile: the band. (Over A's own slot it
        // would be BackToSlot, see the nudge test below.)
        Assert.Equal(new MoveOutcome.AtEdge(1, TileArrange.Zone.Top),
            SettledMove.DecideAt(A, 800, 10, 1, Board, slots, openingHere: new WindowRect(0, 0, 200, 600), innerAt: Inner));
    }

    // A title-bar nudge restacked the screen (whole-branch review, item 1). Measured: A in A | B on 1920 x 1080 with
    // an 8 px gap, let go at (400, 25), over A's OWN slot and inside the top band, gave AtEdge(1, Top), and the two
    // columns became D[A, B]. Before the bands that release was BackToSlot, and it is again: on the home screen a
    // pointer inside the dragged window's own slot is checked after the opening and before the band. Over the
    // neighbour, the top band still wins.
    [Fact]
    public void DecideAt_a_nudge_inside_its_own_slot_goes_back_even_in_a_band()
    {
        var area = new WindowRect(0, 0, 1920, 1080);
        var slots = new[] { A, B }.Zip(GridLayout.Arrange(area, 2, 8)).ToDictionary(p => p.First, p => p.Second);
        var inner = GridLayout.InnerArea(area, 8);

        Assert.IsType<MoveOutcome.BackToSlot>(SettledMove.DecideAt(A, 400, 25, 1, Board, slots, innerAt: inner));
        Assert.Equal(new MoveOutcome.AtEdge(1, TileArrange.Zone.Top), SettledMove.DecideAt(A, 1400, 25, 1, Board, slots, innerAt: inner));
    }

    // On ANOTHER screen the band is read first, against that screen's inner area, and names that screen.
    [Fact]
    public void DecideAt_in_a_band_of_another_screen_is_AtEdge_there()
    {
        var there = new Dictionary<WindowHandle, WindowRect> { [C] = new(1000, 0, 2000, 600) };

        Assert.Equal(new MoveOutcome.AtEdge(2, TileArrange.Zone.Left),
            SettledMove.DecideAt(A, 1010, 300, 2, Board, Slots, there, innerAt: new WindowRect(1000, 0, 2000, 600)));
    }

    // An empty screen has nothing to be beside, so it has no bands; it has HALVES instead (MoveOutcome.IntoHalf).
    // CHANGED on purpose: this drop, 10 px inside the left edge, was a plain join that took the whole screen. Petre:
    // "let's also do docking on a half of the screen when the screen is empty".
    [Fact]
    public void DecideAt_near_the_left_edge_of_an_empty_screen_takes_its_left_half() =>
        Assert.Equal(new MoveOutcome.IntoHalf(2, TileArrange.Zone.Left),
            SettledMove.DecideAt(A, 1010, 300, 2, Board, Slots, new Dictionary<WindowHandle, WindowRect>(), innerAt: new WindowRect(1000, 0, 2000, 600)));

    // The halves are a tile's drop zones laid over the screen's inner area (TileArrange.ZoneOf): a quarter deep, the
    // nearer edge winning. The 1000 x 600 screen 2 at x 1000: x 1800 is in the right quarter, y 560 in the bottom
    // one, and (1500, 300) is the middle, which joins and so takes the whole screen as before.
    [Fact]
    public void DecideAt_on_an_empty_screen_reads_its_zones_and_the_middle_joins()
    {
        var none = new Dictionary<WindowHandle, WindowRect>();
        var screen2 = new WindowRect(1000, 0, 2000, 600);

        Assert.Equal(new MoveOutcome.IntoHalf(2, TileArrange.Zone.Right), SettledMove.DecideAt(A, 1800, 300, 2, Board, Slots, none, innerAt: screen2));
        Assert.Equal(new MoveOutcome.IntoHalf(2, TileArrange.Zone.Bottom), SettledMove.DecideAt(A, 1500, 560, 2, Board, Slots, none, innerAt: screen2));
        Assert.Equal(new MoveOutcome.JoinScreen(2), SettledMove.DecideAt(A, 1500, 300, 2, Board, Slots, none, innerAt: screen2));
        // Without the inner area (a screen the surface does not report) there are no halves: a join, as before.
        Assert.Equal(new MoveOutcome.JoinScreen(2), SettledMove.DecideAt(A, 1010, 300, 2, Board, Slots, none));
    }

    // --- a floated window let go by hand (Tiler.Float.cs, SettledMove.DecideFloating) --------------------------------
    //
    // C floats (on no screen of the board) and is let go over screen 1, A | B, by the rules for a window from another
    // screen; the middle of a tile splits it across its longer side instead of swapping.
    static readonly WindowHandle Floated = new(9);

    [Fact]
    public void A_floated_window_on_a_tiles_edge_goes_beside_it_and_in_a_band_makes_a_column()
    {
        Assert.Equal(new MoveOutcome.Beside(B, TileArrange.Zone.Right), SettledMove.DecideFloating(Floated, 900, 300, 1, Slots, Inner));
        Assert.Equal(new MoveOutcome.AtEdge(1, TileArrange.Zone.Left), SettledMove.DecideFloating(Floated, 10, 300, 1, Slots, Inner));
    }

    // A and B are 500 x 600, taller than wide: the middle splits them top and bottom, by which half the pointer is in.
    // A wide tile splits left and right.
    [Fact]
    public void A_floated_window_on_the_middle_of_a_tile_splits_it_across_its_longer_side()
    {
        Assert.Equal(new MoveOutcome.Beside(B, TileArrange.Zone.Top), SettledMove.DecideFloating(Floated, 750, 280, 1, Slots, Inner));
        Assert.Equal(new MoveOutcome.Beside(B, TileArrange.Zone.Bottom), SettledMove.DecideFloating(Floated, 750, 320, 1, Slots, Inner));

        var wide = new Dictionary<WindowHandle, WindowRect> { [A] = new(0, 0, 1000, 600) };
        Assert.Equal(new MoveOutcome.Beside(A, TileArrange.Zone.Left), SettledMove.DecideFloating(Floated, 480, 300, 1, wide, Inner));
        Assert.Equal(new MoveOutcome.Beside(A, TileArrange.Zone.Right), SettledMove.DecideFloating(Floated, 520, 300, 1, wide, Inner));
    }

    // Over no tile of a screen that has some (a gap): it joins that screen. On an empty one: a half, or all of it.
    [Fact]
    public void A_floated_window_over_no_tile_joins_and_on_an_empty_screen_takes_a_half()
    {
        var gapped = new Dictionary<WindowHandle, WindowRect> { [A] = new(0, 0, 400, 600), [B] = new(600, 0, 1000, 600) };
        Assert.Equal(new MoveOutcome.JoinScreen(1), SettledMove.DecideFloating(Floated, 500, 300, 1, gapped, Inner));

        var none = new Dictionary<WindowHandle, WindowRect>();
        Assert.Equal(new MoveOutcome.IntoHalf(1, TileArrange.Zone.Left), SettledMove.DecideFloating(Floated, 100, 300, 1, none, Inner));
        Assert.Equal(new MoveOutcome.JoinScreen(1), SettledMove.DecideFloating(Floated, 500, 300, 1, none, Inner));
    }

    // A tile alone on its screen has nowhere to go but where it is: no band, back to its slot.
    [Fact]
    public void DecideAt_a_lone_tile_in_a_band_of_its_own_screen_goes_back()
    {
        var alone = TileBoard.Empty.Join(1, A);

        Assert.IsType<MoveOutcome.BackToSlot>(
            SettledMove.DecideAt(A, 990, 300, 1, alone, new Dictionary<WindowHandle, WindowRect> { [A] = Inner }, innerAt: Inner));
    }
}
