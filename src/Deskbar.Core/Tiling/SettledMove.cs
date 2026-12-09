using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tiling;

// What the Tiler should do with a window once a drag or resize has settled.
public abstract record MoveOutcome
{
    // The window's centre landed on another window's tile: they trade slots.
    public sealed record Swap(WindowHandle With) : MoveOutcome;

    // The centre is over its own slot, or over no tile at all (a resize that left it in a gap):
    // snap it back where it was.
    public sealed record BackToSlot : MoveOutcome;

    // The window now sits on a different screen: it joins that screen's grid.
    public sealed record JoinScreen(int Screen) : MoveOutcome;

    // Dropped on an EDGE of another tile: it goes beside that tile on that side, and the shape changes
    // (TileArrange.Drop).
    public sealed record Beside(WindowHandle Target, TileArrange.Zone Side) : MoveOutcome;

    // Dropped into its own screen's OPENING (TileLayout.Opening): it moves there, and the place it left closes up.
    public sealed record IntoOpening : MoveOutcome;

    // Dropped in the screen-edge BAND on `Side` of screen `Screen`'s inner area (TileArrange.ScreenBand): it becomes a
    // full-height column or full-width row along that side of the whole screen (TileArrange.DropAtEdge). The screen is
    // named because a band drop on another screen than the window's own has to say which (ruling R6).
    public sealed record AtEdge(int Screen, TileArrange.Zone Side) : MoveOutcome;

    // Dropped in the edge zone on `Side` of screen `Screen`, a screen that holds NO tile: the window takes that half
    // and the other half is kept as the screen's opening (TileArrange.HalfOfEmpty), room for the next window. Petre:
    // "let's also do docking on a half of the screen when the screen is empty". The zones are a tile's drop zones
    // (TileArrange.ZoneOf) laid over the screen's inner area, so a quarter of the screen deep; the middle of an empty
    // screen is still a plain JoinScreen and takes all of it.
    public sealed record IntoHalf(int Screen, TileArrange.Zone Side) : MoveOutcome;
}

// The rule for a settled move, kept out of the Win32 plumbing so it can be tested. It decides by the
// frame's CENTRE rather than by overlap: one point has one answer, where overlap can tie between two
// tiles.
public static class SettledMove
{
    // `slots` are the current tile rectangles on `screenNow`, by the window that holds each one.
    public static MoveOutcome Decide(
        WindowHandle moved,
        WindowRect frame,
        int screenNow,
        TileBoard board,
        IReadOnlyDictionary<WindowHandle, WindowRect> slots) =>
        board.ScreenOf(moved).TryGetValue(out var home) && home == screenNow
            ? Within(moved, frame, slots)
            : new MoveOutcome.JoinScreen(screenNow);

    // KEYBOARD SNAPS AS DIRECTIONS. Petre: "windows + left right keys don't seem to move windows to other screen".
    // Measured in the trace: Win+Left snapped the tile to the left half of its screen (0,0 to 1920,2160), the Tiler
    // put it back into its tile, and that put-back cleared Windows' own "snapped left" state, so the next Win+Left
    // snapped it left AGAIN instead of moving it to the next screen. On a tiled screen the half Windows snaps to is
    // meaningless, so the snap is read as what the key says: a direction. Left or Right when `frame` is the left or
    // right half of `workArea` (within a small tolerance, for DWM's rounding), None for anything else.
    //
    // The tolerance is TIGHT on purpose. Windows' snap is exact (measured: frame 0,0,1920,2160 on a 3840x2160 work
    // area, no gap), while a tile always sits inside the gap. A looser one (1% of the width, the first version) read
    // a right-column tile nudged a few pixels by its app as Win+Right, and from the outer column that would have sent
    // it to the next screen (measured too: a test window the running build tiled, "snapped Right by keyboard").
    public static Maybe<TileArrange.Zone> SnapSide(WindowRect frame, WindowRect workArea)
    {
        const int tolerance = 3;
        bool Near(int a, int b) => Math.Abs(a - b) <= tolerance;
        var middle = workArea.Left + workArea.Width / 2;
        if (!Near(frame.Top, workArea.Top) || !Near(frame.Bottom, workArea.Bottom)) return Maybe<TileArrange.Zone>.None;
        if (Near(frame.Left, workArea.Left) && Near(frame.Right, middle)) return TileArrange.Zone.Left;
        if (Near(frame.Left, middle) && Near(frame.Right, workArea.Right)) return TileArrange.Zone.Right;
        return Maybe<TileArrange.Zone>.None;
    }

    // Where a keyboard snap to `side` takes a tile: a swap with the tile beside it on that side, or, when nothing lies
    // on that side (the tile is at the screen's edge), the screen next door. Back to its slot when there is neither.
    //
    // The neighbour is found by GEOMETRY from `slots`, because a split tree has no columns to count (spec,
    // docs/superpowers/specs/2026-11-19-tiling-split-tree-design.md). The candidates are the tiles lying wholly on that
    // side of this one AND overlapping it vertically. The NEAREST horizontally wins, so a snap never jumps a column;
    // among those, the one whose height spans this tile's vertical middle, else the one nearest to it by height; then
    // slot order. For a grid of columns that is the old rule, "the tile one column over, level with it". For Petre's A
    // and C side by side over a full-width B, Win+Right from A swaps with C, and B has nothing wholly beside it.
    //
    // Horizontal distance comes FIRST because of the gap (task 5 review): in A[L, D[L,L], L] with an 8 px gap the left
    // tile's middle (y 520) falls in the gap between the middle column's rows (8..516 and 524..1032), so neither spans
    // it, while the full-height right tile does. Ranked by height first, Win+Right jumped over the middle column.
    public static MoveOutcome Snapped(
        WindowHandle moved,
        TileArrange.Zone side,
        int home,
        TileBoard board,
        IReadOnlyDictionary<WindowHandle, WindowRect> slots,
        Maybe<int> screenBeyond)
    {
        var order = board.On(home);
        if (!order.Contains(moved) || !slots.TryGetValue(moved, out var mine)) return new MoveOutcome.BackToSlot();

        var middle = (mine.Top + mine.Bottom) / 2;
        bool Spans(WindowRect r) => r.Top <= middle && middle < r.Bottom;
        bool Overlaps(WindowRect r) => r.Top < mine.Bottom && mine.Top < r.Bottom;
        int Height(WindowRect r) => Spans(r) ? 0 : Math.Min(Math.Abs(r.Top - middle), Math.Abs(r.Bottom - middle));
        int Width(WindowRect r) => side == TileArrange.Zone.Left ? mine.Left - r.Right : r.Left - mine.Right;

        // OrderBy is stable, so a full tie keeps slot order.
        return order
            .Where(w => w != moved && slots.ContainsKey(w))
            .Where(w => side == TileArrange.Zone.Left ? slots[w].Right <= mine.Left : slots[w].Left >= mine.Right)
            .Where(w => Overlaps(slots[w]))
            .OrderBy(w => Width(slots[w]))
            .ThenBy(w => Height(slots[w]))
            .Select(w => (MoveOutcome)new MoveOutcome.Swap(w))
            .DefaultIfEmpty(screenBeyond.HasValue ? new MoveOutcome.JoinScreen(screenBeyond.Value) : new MoveOutcome.BackToSlot())
            .First();
    }

    // The same rule judged at a POINT: where the pointer was when a drag by hand ended. Petre, dragging the right
    // tile down to the bottom of the screen: "it still goes back to the right". Held by its title bar and pulled
    // down, the window's centre was below the screen (measured: y 2595 and 2999 on a 2148 px work area), under no
    // tile at all, so it went back. The pointer is where the user is looking and what they meant; the centre is
    // kept for moves made without a mouse (a keyboard snap), which have no pointer to speak of.
    // `screenAt` is the screen the point is on.
    //
    // SCREEN-EDGE BANDS (spec, docs/superpowers/specs/2026-11-19-tiling-split-tree-design.md, "Drops", step 1): a band
    // along each edge of the inner area of the screen under the point (`innerAt`, GridLayout.InnerArea of that
    // screen's work area with its gap) wins over any tile under it, and the window becomes a full-height column or a
    // full-width row of that whole screen (MoveOutcome.AtEdge). The order (ruling R6):
    //   - on the window's own screen: its opening first (an opening along an edge lies under that edge's band, and a
    //     drop there has always filled it), then its OWN slot (back to it), then the band, then the tiles;
    //   - on another screen: the band, then that screen's tiles, then a join at the end.
    // No band when it could change nothing: a tile alone on its own screen has nowhere to go but where it is, and an
    // empty screen has nothing to be beside (it has halves instead, MoveOutcome.IntoHalf, see Across).
    //
    // Why its own slot comes before the band (whole-branch review, item 1): a title bar lies in the top band, so a
    // window nudged by its title bar and let go over its own tile was read as a top band drop. Measured: A in A | B
    // (1920 x 1080, gap 8), let go at (400, 25), gave AtEdge(1, Top) and the two columns became D[A, B]. Before the
    // bands that release was BackToSlot, and it is again. The cost: a stacked tile cannot be sent to the band of an
    // edge its own slot touches by letting go inside that slot; it is let go over a neighbour's part of the band.
    public static MoveOutcome DecideAt(
        WindowHandle moved,
        int x,
        int y,
        int screenAt,
        TileBoard board,
        IReadOnlyDictionary<WindowHandle, WindowRect> slots,
        IReadOnlyDictionary<WindowHandle, WindowRect>? slotsThere = null,
        Maybe<WindowRect> openingHere = default,
        Maybe<WindowRect> innerAt = default) =>
        board.ScreenOf(moved).TryGetValue(out var home) && home == screenAt
            // Over the screen's opening (`openingHere`, the home screen's): into it. No tile lies over an opening.
            ? openingHere.TryGetValue(out var hole) && Contains(hole, x, y) ? new MoveOutcome.IntoOpening()
                : slots.TryGetValue(moved, out var own) && Contains(own, x, y) ? new MoveOutcome.BackToSlot()
                : board.On(home).Count > 1 && Band(innerAt, x, y).TryGetValue(out var side) ? new MoveOutcome.AtEdge(screenAt, side)
                : Zoned(At(moved, x, y, slots), x, y, slots)
            : Across(moved, x, y, screenAt, slotsThere ?? new Dictionary<WindowHandle, WindowRect>(), innerAt);

    // The band under the point, when the screen's inner area is known.
    static Maybe<TileArrange.Zone> Band(Maybe<WindowRect> inner, int x, int y) =>
        inner.Bind(area => TileArrange.ScreenBand(area, x, y));

    static bool Contains(WindowRect r, int x, int y) => r.Left <= x && x < r.Right && r.Top <= y && y < r.Bottom;

    // On ANOTHER screen the same rules, against that screen's tiles (`slotsThere`): the middle of a tile trades
    // places with it across the screens, an edge zone puts the window beside it there. Over no tile at all (a gap,
    // an opening) it joins that screen's grid at the end, as before (Keep fills the opening when there is one).
    // Petre, dragging across: "on the right it only highlighted the right circle", because every drop on another
    // screen joined at the end.
    // A band of that screen comes first, as on the window's own (spec, "Drops", step 1), unless the screen has no tile.
    //
    // AN EMPTY SCREEN (no tile at all) has halves instead (MoveOutcome.IntoHalf): let go in the left, right, top or
    // bottom zone of its inner area and the window takes that half, the other half kept open for the next window;
    // let go in the middle and it joins, so it has the whole screen, as before. The zones are ZoneOf's, a quarter of
    // the inner area deep, the same zones a tile has, so "near the edge" means the same on a tile and on a screen.
    // With the inner area unknown (the screen is not reported) there are no halves and it joins.
    static MoveOutcome Across(WindowHandle moved, int x, int y, int screenAt, IReadOnlyDictionary<WindowHandle, WindowRect> slotsThere,
        Maybe<WindowRect> innerAt) =>
        slotsThere.Count == 0 && Half(innerAt, x, y).TryGetValue(out var half)
            ? new MoveOutcome.IntoHalf(screenAt, half)
            : slotsThere.Count > 0 && Band(innerAt, x, y).TryGetValue(out var side)
            ? new MoveOutcome.AtEdge(screenAt, side)
            : Zoned(At(moved, x, y, slotsThere), x, y, slotsThere) switch
            {
                MoveOutcome.BackToSlot => new MoveOutcome.JoinScreen(screenAt),
                var hit => hit,
            };

    // The half of an empty screen the point is in (its edge zone, TileArrange.ZoneOf on the inner area), or None in
    // the middle or when the inner area is not known.
    static Maybe<TileArrange.Zone> Half(Maybe<WindowRect> inner, int x, int y) =>
        inner.Map(area => TileArrange.ZoneOf(area, x, y)).Where(zone => zone != TileArrange.Zone.Middle);

    // A FLOATED window let go by hand (Tiler.Float.cs): Petre, after Undo on the "opened here" label, "it leaves the
    // window for me to drag around but i can't dock it anymore". He chose that any drag of a floated window docks it,
    // where it is let go, by the rules a tile dragged in from another screen follows (Across): `screenAt` is the
    // screen under the pointer and `slotsThere` its tiles, `innerAt` its inner area. So a band makes a column or row
    // of the whole screen, a tile's edge zone puts it beside that tile, a gap or an opening joins the screen, and an
    // empty screen gives a half or the whole of it.
    //
    // One rule differs, the MIDDLE OF A TILE. A tile from another screen trades places there, but a floated window
    // has no slot to give the other tile, so a swap would push that tile out of the grid. Instead it SPLITS the tile it
    // was let go on: the tile is halved across its longer side, as a new window's landing halves one, and the window
    // takes the half the pointer is in (SplitSide). That is a Beside on that side, so the preview and the drop share
    // TileArrange.Drop with every other edge drop. Chosen over "the nearest edge" because the middle of a tile is,
    // by definition, near no edge: a pointer a few pixels either side of the centre would flip between four answers,
    // where the longer side's halves flip only at the centre line.
    public static MoveOutcome DecideFloating(WindowHandle floated, int x, int y, int screenAt,
        IReadOnlyDictionary<WindowHandle, WindowRect> slotsThere, Maybe<WindowRect> innerAt) =>
        Across(floated, x, y, screenAt, slotsThere, innerAt) switch
        {
            MoveOutcome.Swap swap => new MoveOutcome.Beside(swap.With, SplitSide(slotsThere[swap.With], x, y)),
            var other => other,
        };

    // The half of `tile` the point is in, the tile cut across its longer side: left or right for a tile wider than it
    // is tall (a square one counts as wide), top or bottom for a taller one. A point exactly on the centre line goes
    // right or down, as a point on a shared edge does (At).
    static TileArrange.Zone SplitSide(WindowRect tile, int x, int y) =>
        tile.Width >= tile.Height
            ? x < tile.Left + tile.Width / 2 ? TileArrange.Zone.Left : TileArrange.Zone.Right
            : y < tile.Top + tile.Height / 2 ? TileArrange.Zone.Top : TileArrange.Zone.Bottom;

    // A hit on another tile's EDGE zone puts the window beside it (drop zones, TileArrange); its middle swaps.
    // Only for a drop by hand at the pointer: a window's centre has no aim, so Decide keeps plain swaps.
    static MoveOutcome Zoned(MoveOutcome hit, int x, int y, IReadOnlyDictionary<WindowHandle, WindowRect> slots) =>
        hit is MoveOutcome.Swap swap && TileArrange.ZoneOf(slots[swap.With], x, y) is var zone && zone != TileArrange.Zone.Middle
            ? new MoveOutcome.Beside(swap.With, zone)
            : hit;

    // Same screen: the tile containing the centre decides.
    static MoveOutcome Within(WindowHandle moved, WindowRect frame, IReadOnlyDictionary<WindowHandle, WindowRect> slots) =>
        At(moved, frame.Left + frame.Width / 2, frame.Top + frame.Height / 2, slots);

    // The tile containing the point. Rectangles are half-open (Right and Bottom are exclusive), so a point exactly
    // on a shared edge belongs to the tile on its right/below.
    static MoveOutcome At(WindowHandle moved, int x, int y, IReadOnlyDictionary<WindowHandle, WindowRect> slots)
    {
        var hit = slots.Where(s => s.Value.Left <= x && x < s.Value.Right && s.Value.Top <= y && y < s.Value.Bottom)
            .Select(s => s.Key)
            .Where(w => w != moved)
            .ToList();
        return hit.Count > 0 ? new MoveOutcome.Swap(hit[0]) : new MoveOutcome.BackToSlot();
    }
}
