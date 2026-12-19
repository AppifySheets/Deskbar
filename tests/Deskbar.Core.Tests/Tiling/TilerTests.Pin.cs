using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// PINNED TILES through the whole Tiler (Tiler.Lock.cs, TilePin.cs; task 124d6d06 "Pin here: a tile nothing resizes").
// Petre: "one option should be to pin that window there", "not let other windows resize it". A pinned tile keeps its
// exact rectangle while windows arrive and close (a separator dragged by hand along its edge moves it and pins it
// again there, task ea5b8ab0); it is no drop target; and the user
// moving the pinned window itself pins it again where it lands.
public sealed partial class TilerTests
{
    static TileLayout FourColumns => Tree(Across(C(L, 0.25), C(L, 0.25), C(L, 0.25), C(L, 0.25)));

    // Four windows already sitting in four stored columns, so the first fill keeps them in that order.
    void StartFourColumns()
    {
        var cells = GridLayout.Arrange(Area, 4, Gap, FourColumns);
        Enumerable.Range(1, 4).ToList().ForEach(n =>
        {
            Exists(W(n), alpha);
            surface.Frames[W(n)] = cells[n - 1];
        });
        Start(layouts: [new ScreenTileLayout(AreaKey, FourColumns)]);
        Assert.Equal([W(1), W(2), W(3), W(4)], tiler.Board.On(1));
    }

    // W1 | W2 with W1 pinned and W2 used: both edge columns hold a tile to keep, so the newcomer opens a new column at
    // the right edge, which would narrow W1 to a third. Pinned, W1 keeps its exact rectangle and the other two share
    // the right half.
    [Fact]
    public void A_pinned_tile_keeps_its_rectangle_when_a_window_arrives()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        var before = surface.Frames[W(1)];
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);
        Uses(W(2));

        Opens(W(3), alpha);

        Assert.Equal(before, surface.Frames[W(1)]);
        AssertArranged([W(1), W(2), W(3)], Columns([0.5, 0.25, 0.25], [1.0], [1.0], [1.0]));
    }

    // Four columns, the second pinned, the fourth closes: its room goes to the third column, and the pinned one keeps its
    // quarter where it was.
    [Fact]
    public void A_pinned_tile_keeps_its_rectangle_when_a_neighbour_closes()
    {
        StartFourColumns();
        var before = surface.Frames[W(2)];
        Assert.True(tiler.SetTileLocked(W(2), true).IsSuccess);

        Closes(W(4));

        Assert.Equal(before, surface.Frames[W(2)]);
        AssertArranged([W(1), W(2), W(3)], Tree(Across(C(L, 0.25), C(L, 0.25), C(L, 0.5))));
    }

    // W1 | W2 with W1 pinned. W2's left edge, the separator, is dragged 300 px into W1 by hand. That separator is W1's
    // edge too, and the drag is the user's own hand on it (task ea5b8ab0: "pinned window should let me resize it in all
    // directions"), so W1 narrows, W2 widens, and W1 is pinned at its new width: a window arriving next keeps it there.
    // Before, the hold pushed the separator straight back to W1's old edge.
    [Fact]
    public void A_separator_dragged_by_hand_against_a_pinned_tile_resizes_it_and_pins_it_there()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        var slots = Grid(2);
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);
        // The echoes of Start's own placements, so W2's next Settle is read as the user's and not as one of them.
        surface.Placed.Select(p => p.Window).Distinct().ToList().ForEach(w => surface.SettledSubject.OnNext(w));

        surface.MovedByHand.Add(W(2));
        Settles(W(2), slots[1] with { Left = slots[1].Left - 300 });
        surface.MovedByHand.Remove(W(2));

        var narrowed = surface.Frames[W(1)];
        Assert.Equal(slots[1].Left - 300, surface.Frames[W(2)].Left);
        Assert.True(narrowed.Right < slots[0].Right - 250, $"W1 should have narrowed, it is {narrowed}");
        Assert.Equal(Maybe.From(true), tiler.TileLockOf(W(1)));
        Uses(W(2));

        Opens(W(3), alpha);

        Assert.Equal(narrowed, surface.Frames[W(1)]);
    }

    // The same change made by no hand (the app resizing itself) is no drag of the separator: W2 goes back to its slot,
    // and W1 keeps its pinned rectangle.
    [Fact]
    public void A_neighbour_resizing_itself_against_a_pinned_tile_goes_back()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        var slots = Grid(2);
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);

        Settles(W(2), slots[1] with { Left = slots[1].Left - 300 });

        Assert.Equal(slots[0], surface.Frames[W(1)]);
        Assert.Equal(slots[1], surface.Frames[W(2)]);
        Assert.Equal(Maybe.From(true), tiler.TileLockOf(W(1)));
    }

    // A window dropped on the middle of a pinned tile would swap with it, which moves the pinned tile: it goes back to
    // its own slot instead.
    [Fact]
    public void A_window_dropped_on_a_pinned_tile_goes_back()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        var slots = Grid(2);
        Assert.True(tiler.SetTileLocked(W(2), true).IsSuccess);

        DroppedAt(W(1), slots[1].Left + slots[1].Width / 2, slots[1].Top + slots[1].Height / 2, screen: 1);

        Assert.Equal([W(1), W(2)], tiler.Board.On(1));
        Assert.Equal(slots[0], surface.Frames[W(1)]);
        Assert.Equal(slots[1], surface.Frames[W(2)]);
    }

    // The pinned window dragged by hand ITSELF onto another tile: they swap, as any two tiles would, and the pin goes
    // with it to its new place, so a window that arrives next leaves its new rectangle alone.
    [Fact]
    public void A_pinned_window_dragged_by_hand_swaps_and_is_pinned_where_it_lands()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        var slots = Grid(2);
        Assert.True(tiler.SetTileLocked(W(2), true).IsSuccess);

        DroppedAt(W(2), slots[0].Left + slots[0].Width / 2, slots[0].Top + slots[0].Height / 2, screen: 1);

        Assert.Equal([W(2), W(1)], tiler.Board.On(1));
        Assert.Equal(Maybe.From(true), tiler.TileLockOf(W(2)));
        var pinnedAt = surface.Frames[W(2)];
        Uses(W(1));

        Opens(W(3), alpha);

        Assert.Equal(pinnedAt, surface.Frames[W(2)]);
    }

    // Unpinned, the tile is laid out like any other again: the next newcomer's column narrows it to a third.
    [Fact]
    public void An_unpinned_tile_moves_again()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);
        Assert.True(tiler.SetTileLocked(W(1), false).IsSuccess);
        Uses(W(1));
        Uses(W(2));

        Opens(W(3), alpha);

        Assert.Equal(Maybe.From(false), tiler.TileLockOf(W(1)));
        Assert.NotEqual(Grid(2)[0], surface.Frames[W(1)]);
    }

    // A pinned window put in a half from the tile options pill goes there, and is pinned there: the pill's move is the
    // user moving it, as a drag is, so the hold does not push it back to where it was pinned. The newcomer after it
    // lands in a new column at the LEFT edge (TileLanding, rule 3's exception), so the pinned right half keeps its width.
    [Fact]
    public void A_pinned_window_moved_from_the_pill_is_pinned_where_it_lands()
    {
        new[] { 1, 2, 3 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        Assert.True(tiler.SetTileLocked(W(2), true).IsSuccess);

        tiler.PlaceTile(W(2), TilePlace.Right);

        Assert.Equal(TilePlace.Right, tiler.PlaceOf(W(2)));
        Assert.Equal(Maybe.From(true), tiler.TileLockOf(W(2)));
        var pinnedAt = surface.Frames[W(2)];
        Uses(W(1));

        Opens(W(4), alpha);

        Assert.Equal(pinnedAt, surface.Frames[W(2)]);
    }
}
