using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tiling;

// WHICH TILE IS NEXT in a direction: pure geometry over the slots, so it is tested without a Tiler.
//
// On one screen, of the tiles that start at or past the edge you leave by:
//   1. Those beside you (they share some of your height going sideways, of your width going up or down) come before
//      those only diagonal to you. A diagonal one is taken when a space kept open is all there is beside you.
//   2. The nearest edge wins, so a jump never skips a tile.
//   3. Several can start at that same edge: a tall tile with a stack beside it. Of those lying WHOLLY beside you, the
//      one used last is taken, so Right and then Left brings you back to where you were. When you only half overlap
//      them, the one you share the most with is taken instead, because going right from a bottom tile should not land
//      on the top one just because that was used more recently.
// With none on the screen you are on, the nearest screen in that direction that has tiles is asked the same question
// (`Across`), screens level with yours first.
public static class TileNeighbour
{
    // A tile, where it is, and how recently it was used: 0 is the last one, int.MaxValue never.
    public sealed record Tile(WindowHandle Window, WindowRect Slot, int Recency);

    // How much of the shorter of the two sides must be shared to count as wholly beside. Not 1: a window that will not
    // shrink, or the half gap at a separation, leaves tiles of one row a few pixels apart.
    const double WhollyBeside = 0.9;

    public static Maybe<Tile> On(WindowRect from, TileDirection direction, IEnumerable<Tile> tiles) =>
        tiles
            .Select(t => (Tile: t, Distance: Distance(from, t.Slot, direction), Shared: Shared(from, t.Slot, direction)))
            .Where(c => c.Distance >= 0)
            .OrderBy(c => c.Shared > 0 ? 0 : 1)
            // Diagonal tiles: the least sideways first. Shared is minus the room between for those.
            .ThenByDescending(c => Math.Min(c.Shared, 0))
            .ThenBy(c => c.Distance)
            .ThenBy(c => IsWhollyBeside(from, c.Tile.Slot, c.Shared, direction) ? 0 : 1)
            .ThenBy(c => IsWhollyBeside(from, c.Tile.Slot, c.Shared, direction) ? c.Tile.Recency : 0)
            .ThenByDescending(c => c.Shared)
            // Never used and level: the top or left one, so the answer is always the same.
            .ThenBy(c => Across(c.Tile.Slot, direction).Start)
            .Select(c => c.Tile)
            .TryFirst();

    // The tile entered on another screen. `screens` are the other screens with their bounds and tiles.
    public static Maybe<Tile> Across(WindowRect from, WindowRect home, TileDirection direction,
        IEnumerable<(WindowRect Bounds, IReadOnlyList<Tile> Tiles)> screens) =>
        screens
            .Where(s => s.Tiles.Count > 0 && Distance(home, s.Bounds, direction) >= 0)
            .OrderBy(s => Shared(home, s.Bounds, direction) > 0 ? 0 : 1)
            .ThenBy(s => Distance(home, s.Bounds, direction))
            // Two screens side by side above one wide one: the one over the tile.
            .ThenByDescending(s => Shared(from, s.Bounds, direction))
            .Select(s => On(from, direction, s.Tiles))
            .FirstOrDefault(found => found.HasValue);

    // From the edge you leave by to the edge you arrive at; negative when `to` does not lie past that edge.
    static int Distance(WindowRect from, WindowRect to, TileDirection direction) =>
        direction switch
        {
            TileDirection.Left => from.Left - to.Right,
            TileDirection.Right => to.Left - from.Right,
            TileDirection.Up => from.Top - to.Bottom,
            _ => to.Top - from.Bottom,
        };

    // How many pixels of height (going sideways) or width (going up or down) the two share; zero or less when they
    // share none, and then it is minus the room between them.
    static int Shared(WindowRect a, WindowRect b, TileDirection direction) =>
        (Across(a, direction), Across(b, direction)) is var (x, y)
            ? Math.Min(x.End, y.End) - Math.Max(x.Start, y.Start)
            : 0;

    static bool IsWhollyBeside(WindowRect from, WindowRect to, int shared, TileDirection direction) =>
        (Across(from, direction), Across(to, direction)) is var (x, y)
        && shared >= WhollyBeside * Math.Min(x.End - x.Start, y.End - y.Start);

    // The extent across the direction of travel.
    static (int Start, int End) Across(WindowRect r, TileDirection direction) =>
        direction is TileDirection.Left or TileDirection.Right ? (r.Top, r.Bottom) : (r.Left, r.Right);
}
