using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// THE TILE OPTIONS PILL (task 44994962, Tiler.Options.cs). Petre, after a drop near the top of an empty screen left his
// window in its top half: "i can't make it occupy both halves and i want to be able to do that". These drive the whole
// Tiler through the shared harness (TilerTests.cs) and the empty-screen helpers (TilerTests.Float.cs).
public sealed partial class TilerTests
{
    // The case that started it: W1 dropped in the top zone of the empty screen 2 takes its top half beside an opening;
    // Whole screen from the pill gives it both halves.
    [Fact]
    public void Whole_screen_gives_a_lone_tile_in_half_of_a_screen_the_whole_of_it()
    {
        StartWithEmptySecondScreen();
        DroppedAt(W(1), (Area2.Left + Area2.Right) / 2, 60, screen: 2);
        Assert.Equal("D[L 0.5, L 0.5] open 1", Text(StoredOnScreen2().GetValueOrThrow()));
        Assert.Equal(TilePlace.Top, tiler.PlaceOf(W(1)));

        var placed = tiler.PlaceTile(W(1), TilePlace.Whole);

        Assert.Equal(TilePlaced.Placed, placed.Value);
        // The one-leaf layout is the automatic one, which the manager may keep as no stored layout at all.
        Assert.Equal("L", StoredOnScreen2().Map(Text).GetValueOrDefault("L"));
        AssertArranged([W(1)], TileLayout.Automatic(1), Area2, screen: 2);
        Assert.Equal(TilePlace.Whole, tiler.PlaceOf(W(1)));
    }

    // A lone tile put in a half keeps the other half open for the next window, as a drop in that half does.
    [Fact]
    public void A_half_for_a_lone_tile_keeps_the_other_half_open()
    {
        StartWithEmptySecondScreen();
        DroppedAt(W(1), (Area2.Left + Area2.Right) / 2, 520, screen: 2);

        tiler.PlaceTile(W(1), TilePlace.Right);

        Assert.Equal(Text(TileArrange.HalfOfEmpty(TileArrange.Zone.Right)), Text(StoredOnScreen2().GetValueOrThrow()));
        Assert.Equal(TilePlace.Right, tiler.PlaceOf(W(1)));
    }

    // Three tiles: W1 put in the right half takes exactly half the screen, and the other two share the left half.
    [Fact]
    public void A_half_with_others_on_the_screen_is_exactly_half_of_it()
    {
        new[] { 1, 2, 3 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();

        tiler.PlaceTile(W(1), TilePlace.Right);

        Assert.Equal(TilePlace.Right, tiler.PlaceOf(W(1)));
        Assert.True(surface.Frames[W(1)].Left >= (Area.Left + Area.Right) / 2);
        Assert.True(surface.Frames[W(2)].Right <= (Area.Left + Area.Right) / 2);
        Assert.True(surface.Frames[W(3)].Right <= (Area.Left + Area.Right) / 2);
    }

    // Whole screen with others on the screen has no layout; the caller maximizes instead, and nothing moves.
    [Fact]
    public void Whole_screen_with_others_on_the_screen_asks_for_a_maximize_and_moves_nothing()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        var before = surface.Frames[W(1)];

        var placed = tiler.PlaceTile(W(1), TilePlace.Whole);

        Assert.Equal(TilePlaced.MaximizeInstead, placed.Value);
        Assert.Equal(before, surface.Frames[W(1)]);
    }

    // A window that is no tile is refused.
    [Fact]
    public void A_window_that_is_no_tile_is_refused()
    {
        Start();

        Assert.True(tiler.PlaceTile(W(9), TilePlace.Left).IsFailure);
        Assert.False(tiler.PlaceOf(W(9)).HasValue);
    }
}

public sealed class TileArrangeScreenHalfTests
{
    // A | B, A put in the right half: B takes the left half, A the right, half each.
    [Fact]
    public void Into_screen_half_swaps_two_columns_and_keeps_them_even()
    {
        WindowHandle a = new(1), b = new(2);

        var (order, layout) = TileArrange.IntoScreenHalf([a, b], TileLayout.Automatic(2), a, TileArrange.Zone.Right);

        Assert.Equal([b, a], order);
        Assert.Equal("A[L 0.5, L 0.5]", Text(layout));
    }

    // A | B | C, C put in the left half: always half, though the root already splits across (a band drop would give a
    // third: half of the outer child's share).
    [Fact]
    public void Into_screen_half_is_half_whatever_the_root_splits()
    {
        WindowHandle a = new(1), b = new(2), c = new(3);
        var three = TileLayout.Normal(new TileBranch(Axis.Across,
            Enumerable.Repeat(new TileChild(TileLeaf.Instance, 1 / 3.0), 3).ToValueList()), null);

        var (order, layout) = TileArrange.IntoScreenHalf([a, b, c], three, c, TileArrange.Zone.Left);

        Assert.Equal([c, a, b], order);
        Assert.Equal("A[L 0.5, L 0.25, L 0.25]", Text(layout));
    }
}
