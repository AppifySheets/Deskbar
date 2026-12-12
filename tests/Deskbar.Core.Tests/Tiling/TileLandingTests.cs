using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// Where a new window lands on a tiled screen (TileLanding, task 33cb17a9): the right-hand column, the left-hand one
// when the right-hand one holds a window to keep, or a new third-wide column at the right edge. Each case is one of the
// mockup's pictures or a rule the mockup states.
public sealed class TileLandingTests
{
    static WindowHandle W(int n) => new(n);

    static readonly WindowHandle New = W(99);

    static IReadOnlySet<WindowHandle> Keep(params int[] windows) => windows.Select(W).ToHashSet();

    static (IReadOnlyList<WindowHandle> Order, TileLayout Layout, TileLanding.Where Where) Land(
        TileLayout layout, int count, params int[] keep) =>
        TileLanding.Land(Enumerable.Range(1, count).Select(W).ToList(), layout, New, Keep(keep));

    // Picture 1: one window. A right-hand column opens, a third wide, and the window you use goes to two thirds.
    [Fact]
    public void A_lone_window_gets_a_third_wide_column_beside_it()
    {
        var (order, layout, where) = Land(TileLayout.Automatic(1), 1, keep: 1);
        Assert.Equal(TileLanding.Where.NewColumn, where);
        Assert.Equal("A[L 0.666667, L 0.333333]", Text(layout));
        Assert.Equal([W(1), New], order);
    }

    // The same with nothing to keep: one column is never stacked into, so a lone window still gets its column.
    [Fact]
    public void A_lone_window_not_in_use_still_gets_a_column() =>
        Assert.Equal(TileLanding.Where.NewColumn, Land(TileLayout.Automatic(1), 1).Where);

    // Picture 2: a column exists. The newcomer stacks at the bottom of the right-hand column, rows evened; Code (W1, in
    // use) keeps its exact share.
    [Fact]
    public void A_newcomer_stacks_in_the_right_hand_column_and_its_rows_even_out()
    {
        var (order, layout, where) = Land(Tree(Across(C(L, .5), C(Down(C(L, .5), C(L, .5)), .5))), 3, keep: 1);
        Assert.Equal(TileLanding.Where.RightColumn, where);
        Assert.Equal("A[L 0.5, D[L 0.333333, L 0.333333, L 0.333333] 0.5]", Text(layout));
        Assert.Equal([W(1), W(2), W(3), New], order);
    }

    // A right-hand column that is one tile becomes two rows of a half.
    [Fact]
    public void A_single_tile_right_hand_column_is_halved_into_rows()
    {
        var (order, layout, _) = Land(Tree(Across(C(L, .6), C(L, .4))), 2, keep: 1);
        Assert.Equal("A[L 0.6, D[L 0.5, L 0.5] 0.4]", Text(layout));
        Assert.Equal([W(1), W(2), New], order);
    }

    // Picture 3: you work in the right-hand column, so newcomers stack in the left-hand one, and the newcomer's slot is
    // inside that column, before the right-hand windows.
    [Fact]
    public void Working_in_the_right_hand_column_sends_newcomers_to_the_left_hand_one()
    {
        var (order, layout, where) = Land(Tree(Across(C(L, .35), C(L, .65))), 2, keep: 2);
        Assert.Equal(TileLanding.Where.LeftColumn, where);
        Assert.Equal("A[D[L 0.5, L 0.5] 0.35, L 0.65]", Text(layout));
        Assert.Equal([W(1), New, W(2)], order);
    }

    // A middle column is never a landing place: three columns, nothing kept, the right-hand one takes it.
    [Fact]
    public void With_three_columns_the_right_hand_one_takes_the_newcomer()
    {
        var (_, layout, where) = Land(Tree(Across(C(L, 1.0 / 3), C(L, 1.0 / 3), C(L, 1.0 / 3))), 3, keep: 2);
        Assert.Equal(TileLanding.Where.RightColumn, where);
        Assert.Equal("A[L 0.333333, L 0.333333, D[L 0.5, L 0.5] 0.333333]", Text(layout));
    }

    // Both edge columns hold a window to keep (in use, locked or protected): a new column opens at the right edge and
    // every column narrows by the same factor.
    [Fact]
    public void Both_edge_columns_kept_opens_a_new_column_and_narrows_the_others()
    {
        var (order, layout, where) = Land(Tree(Across(C(L, .5), C(L, .5))), 2, 1, 2);
        Assert.Equal(TileLanding.Where.NewColumn, where);
        Assert.Equal("A[L 0.333333, L 0.333333, L 0.333333]", Text(layout));
        Assert.Equal([W(1), W(2), New], order);
    }

    // Both edge columns kept, the right-hand one holding a PINNED tile (task 124d6d06): the new column opens at the LEFT
    // edge, so the Tiler's hold can give the pinned tile its width back (a column beyond it would sit between it and the
    // screen's edge).
    [Fact]
    public void Beside_a_pinned_right_hand_column_the_new_column_opens_at_the_left_edge()
    {
        var (order, layout, where) = TileLanding.Land([W(1), W(2)], Tree(Across(C(L, .5), C(L, .5))), New, Keep(1, 2), Keep(2));
        Assert.Equal(TileLanding.Where.NewLeftColumn, where);
        Assert.Equal("A[L 0.333333, L 0.333333, L 0.333333]", Text(layout));
        Assert.Equal([New, W(1), W(2)], order);
    }

    // Both edge columns pinned: nothing to gain from the left edge, so the new column opens at the right as before.
    [Fact]
    public void With_both_edge_columns_pinned_the_new_column_stays_at_the_right_edge()
    {
        var (order, _, where) = TileLanding.Land([W(1), W(2)], Tree(Across(C(L, .5), C(L, .5))), New, Keep(1, 2), Keep(1, 2));
        Assert.Equal(TileLanding.Where.NewColumn, where);
        Assert.Equal([W(1), W(2), New], order);
    }

    // A full-width stack is one column: the newcomer opens a column beside the whole stack.
    [Fact]
    public void A_full_width_stack_gets_a_column_beside_it()
    {
        var (order, layout, where) = Land(Tree(Down(C(L, .5), C(L, .5))), 2);
        Assert.Equal(TileLanding.Where.NewColumn, where);
        Assert.Equal("A[D[L 0.5, L 0.5] 0.666667, L 0.333333]", Text(layout));
        Assert.Equal([W(1), W(2), New], order);
    }

    // A column with a split inside it (two tiles side by side over a third) still takes newcomers as one column: the
    // newcomer goes below the whole column.
    [Fact]
    public void A_column_with_its_own_splits_takes_the_newcomer_below_all_of_it()
    {
        var right = Down(C(Across(C(L, .5), C(L, .5)), .5), C(L, .5));
        var (order, layout, _) = Land(Tree(Across(C(L, .5), C(right, .5))), 4, keep: 1);
        Assert.Equal("A[L 0.5, D[A[L 0.5, L 0.5] 0.333333, L 0.333333, L 0.333333] 0.5]", Text(layout));
        Assert.Equal([W(1), W(2), W(3), W(4), New], order);
    }

    // An opening nobody filled is closed first (the Tiler fills a kept opening before it lands anything).
    [Fact]
    public void An_unfilled_opening_is_closed_before_landing()
    {
        var (order, layout, _) = Land(Tree(Across(C(L, .5), C(L, .5)), opening: 1), 1);
        Assert.Null(layout.Opening);
        Assert.Equal(2, order.Count);
        Assert.Equal(2, layout.Count);
    }

    // A stored layout for another count is read as the automatic one for the windows the screen has.
    [Fact]
    public void A_layout_for_another_count_is_read_as_the_automatic_one() =>
        Assert.Equal("A[L 0.5, D[L 0.5, L 0.5] 0.5]", Text(Land(TileLayout.Automatic(5), 2, keep: 1).Layout));

    [Fact]
    public void An_empty_screen_is_a_caller_bug() =>
        Assert.Throws<ArgumentException>(() => TileLanding.Land([], TileLayout.Automatic(0), New, Keep()));
}
