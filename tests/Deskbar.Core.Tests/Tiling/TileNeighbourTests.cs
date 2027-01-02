using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;

namespace Deskbar.Core.Tests.Tiling;

// The geometry of a tile jump (TileNeighbour), for the shapes a hand-made layout has and the automatic grid does not.
public class TileNeighbourTests
{
    static TileNeighbour.Tile T(int n, int left, int top, int right, int bottom, int recency = int.MaxValue) =>
        new(new WindowHandle(n), new WindowRect(left, top, right, bottom), recency);

    static long? On(WindowRect from, TileDirection direction, params TileNeighbour.Tile[] tiles) =>
        TileNeighbour.On(from, direction, tiles).TryGetValue(out var t) ? t.Window.Value : null;

    // From a bottom tile, the right column split lower: the top one reaches into our height and was used last, but the
    // bottom one is the one beside us.
    [Fact]
    public void A_tile_wholly_beside_beats_a_more_recent_one_that_only_reaches_in() =>
        Assert.Equal(2, On(new WindowRect(0, 500, 500, 1000), TileDirection.Right,
            T(1, 510, 0, 1000, 600, recency: 0), T(2, 510, 610, 1000, 1000)));

    [Fact]
    public void The_nearest_column_wins_over_a_more_recent_far_one() =>
        Assert.Equal(1, On(new WindowRect(0, 0, 300, 1000), TileDirection.Right,
            T(1, 310, 0, 600, 1000), T(2, 610, 0, 1000, 1000, recency: 0)));

    // The space beside is kept open; the only tile further right is above it.
    [Fact]
    public void A_diagonal_tile_is_taken_when_nothing_is_beside() =>
        Assert.Equal(1, On(new WindowRect(0, 510, 500, 1000), TileDirection.Right, T(1, 510, 0, 1000, 500)));

    [Fact]
    public void A_screen_level_with_this_one_comes_before_a_nearer_diagonal_one()
    {
        var home = new WindowRect(0, 0, 1000, 1000);
        var level = (new WindowRect(1200, 0, 2200, 1000), (IReadOnlyList<TileNeighbour.Tile>)[T(1, 1200, 0, 2200, 1000)]);
        var diagonal = (new WindowRect(1000, 1000, 2000, 2000), (IReadOnlyList<TileNeighbour.Tile>)[T(2, 1000, 1000, 2000, 2000)]);

        var found = TileNeighbour.Across(home, home, TileDirection.Right, [diagonal, level]);

        Assert.Equal(1, found.Value.Window.Value);
    }

    [Fact]
    public void A_screen_without_tiles_is_passed_over()
    {
        var home = new WindowRect(0, 0, 1000, 1000);
        var found = TileNeighbour.Across(home, home, TileDirection.Right,
            [(new WindowRect(1000, 0, 2000, 1000), []), (new WindowRect(2000, 0, 3000, 1000), [T(1, 2000, 0, 3000, 1000)])]);

        Assert.Equal(1, found.Value.Window.Value);
    }
}
