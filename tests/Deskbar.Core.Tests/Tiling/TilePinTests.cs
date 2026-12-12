using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;
using static Deskbar.Core.Tiling.TilePin;

namespace Deskbar.Core.Tests.Tiling;

// The arithmetic of a pinned tile (TilePin.cs, task 124d6d06 "Pin here: a tile nothing resizes"): where a leaf sits as
// fractions of the screen, and the hold that brings a pinned leaf back to that span by changing shares only.
public class TilePinTests
{
    static PinSpan Span(double left, double top, double right, double bottom) => new(left, top, right, bottom);

    static void Near(PinSpan expected, PinSpan actual)
    {
        Assert.Equal(expected.Left, actual.Left, 9);
        Assert.Equal(expected.Top, actual.Top, 9);
        Assert.Equal(expected.Right, actual.Right, 9);
        Assert.Equal(expected.Bottom, actual.Bottom, 9);
    }

    [Fact]
    public void The_span_of_a_leaf_is_its_edges_as_fractions_of_the_screen()
    {
        var layout = Tree(Across(C(L, 0.5), C(Down(C(L, 0.25), C(L, 0.75)), 0.5)));

        Near(Span(0, 0, 0.5, 1), SpanOf(layout, 0));
        Near(Span(0.5, 0, 1, 0.25), SpanOf(layout, 1));
        Near(Span(0.5, 0.25, 1, 1), SpanOf(layout, 2));
    }

    // A new column narrowed every column to a third; the pinned left half takes its half back and the other two share
    // the rest in the proportions they had.
    [Fact]
    public void A_pinned_column_narrowed_by_a_new_column_takes_its_width_back()
    {
        var narrowed = Tree(Across(C(L, 1 / 3.0), C(L, 1 / 3.0), C(L, 1 / 3.0)));

        var held = Held(narrowed, 0, Span(0, 0, 0.5, 1));

        Assert.Equal("A[L 0.5, L 0.25, L 0.25]", Text(held));
    }

    // Four columns, the second pinned, the fourth closed: its share went to the three left, the pinned one included.
    // Held, the pinned column keeps its quarter at the same place, and the third column takes what the fourth left.
    [Fact]
    public void A_neighbour_closing_hands_its_room_to_the_other_tiles_not_the_pinned_one()
    {
        var afterClose = Tree(Across(C(L, 1 / 3.0), C(L, 1 / 3.0), C(L, 1 / 3.0)));

        var held = Held(afterClose, 1, Span(0.25, 0, 0.5, 1));

        Assert.Equal("A[L 0.25, L 0.25, L 0.5]", Text(held));
    }

    // A split higher up along the same axis only has to CONTAIN the pin: the outer column holding P and X already does,
    // so it keeps its width and Z keeps its share, and only the inner split gives P its width back.
    [Fact]
    public void A_higher_split_along_the_same_axis_only_has_to_contain_the_pin()
    {
        var layout = Tree(Across(
            C(Down(C(Across(C(L, 0.5), C(L, 0.5)), 0.5), C(L, 0.5)), 0.8),
            C(L, 0.2)));

        var held = Held(layout, 0, Span(0, 0, 0.3, 0.5));

        Near(Span(0, 0, 0.3, 0.5), SpanOf(held, 0));
        Near(Span(0.8, 0, 1, 1), SpanOf(held, 3));
    }

    // A first child starts where its split starts: with nothing to its left there is nothing to give the room to, so a
    // pinned span that no longer reaches the edge leaves the layout as it is.
    [Fact]
    public void A_pinned_first_child_cannot_leave_a_gap_before_it()
    {
        var layout = Tree(Across(C(L, 0.6), C(L, 0.4)));

        Assert.Equal(Text(layout), Text(Held(layout, 0, Span(0.2, 0, 0.6, 1))));
    }

    // Holding a layout that already holds the pin changes nothing (the Tiler stores nothing then).
    [Fact]
    public void Holding_a_layout_that_already_holds_the_pin_changes_nothing()
    {
        var layout = Tree(Across(C(L, 0.5), C(Down(C(L, 0.5), C(L, 0.5)), 0.5)));

        Assert.True(Held(layout, 1, SpanOf(layout, 1)).Near(layout));
    }

    // Two pinned halves and a newcomer: holding both would leave the newcomer a sliver, so the second pin is not held in
    // this fit and the newcomer keeps a usable column.
    [Fact]
    public void A_pin_that_leaves_another_tile_no_room_is_not_held()
    {
        var withNewcomer = Tree(Across(C(L, 1 / 3.0), C(L, 1 / 3.0), C(L, 1 / 3.0)));

        var held = HeldAll(withNewcomer, [(0, Span(0, 0, 0.5, 1)), (1, Span(0.5, 0, 1, 1))]);

        Assert.Equal("A[L 0.5, L 0.25, L 0.25]", Text(held));
    }

    // A lone pinned tile spans the whole screen; holding it beside a newcomer would leave the newcomer nothing, so the
    // fit is left as it is.
    [Fact]
    public void A_whole_screen_pin_gives_way_to_a_newcomer()
    {
        var withNewcomer = Tree(Across(C(L, 2 / 3.0), C(L, 1 / 3.0)));

        Assert.True(HeldAll(withNewcomer, [(0, Span(0, 0, 1, 1))]).Near(withNewcomer));
    }

    // The opening of a layout survives a hold: only shares change.
    [Fact]
    public void A_hold_keeps_the_opening()
    {
        var layout = Tree(Across(C(L, 1 / 3.0), C(L, 1 / 3.0), C(L, 1 / 3.0)), opening: 2);

        Assert.Equal(2, Held(layout, 0, Span(0, 0, 0.5, 1)).Opening);
    }
}
