using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tiling;

// Where the tile options pill can put a tile on its screen (task 44994962).
public enum TilePlace { Whole, Left, Right, Top, Bottom }

// What PlaceTile did: placed it, or left a Whole to the caller, who maximizes the window instead (see PlaceTile).
public enum TilePlaced { Placed, MaximizeInstead }

// THE TILE OPTIONS PILL (task 44994962; the app draws it, FloatingBar.TileOptions.cs). Petre, after a drop near the top
// of an empty screen put his window in its top half: "i can't make it occupy both halves and i want to be able to do
// that. can you bring out a menu, similar to break out and undo, when i'm at the top". He picked a row of buttons from
// the mockup (https://claude.ai/artifact/5AmZnfLgGS2mnjRkQmftUM): Whole screen, the four halves, Break out.
//
// What each button does to the tile's screen:
//   * A HALF (TileArrange.IntoScreenHalf): the window takes exactly that half. Alone on its screen, the other half is
//     kept open for the next window, as a drop in that half of an empty screen does; with others, they share the other
//     half in the arrangement they had.
//   * WHOLE SCREEN, alone on its screen: the one-leaf layout, so any opening goes and the window fills the screen. This
//     is the case the drop could not undo.
//   * WHOLE SCREEN with others on the screen: there is no layout in which one tile has the whole screen and the others
//     still tile there, so the window is MAXIMIZED instead (TilePlaced.MaximizeInstead, the app does it). A maximized
//     tile already gives its slot up and comes back beside its old neighbours when un-maximized (Tiler.cs, SetAside),
//     so this adds no new state.
//
// The layout is stored first and the board kept after, as a drop does (Tiler.cs, Drop has the reason), all inside Run,
// so it is serialised with every other input.
//
// A PINNED window (Tiler.Lock.cs) put somewhere from the pill is pinned again where it lands, as when it is moved by
// hand: its pin comes off for the move (otherwise the re-tile would hold it to its old span and undo the button) and
// goes back on read from the new layout. A pinned NEIGHBOUR is still held, so a half that would resize it is as much
// of a half as the pinned tile leaves room for.
public sealed partial class Tiler
{
    // Puts `window`, a tile of the workspace being looked at, in `where` on its own screen (see the header). A failure
    // when tiling is off or the window is no tile; MaximizeInstead for Whole on a shared screen, which moves nothing.
    public Result<TilePlaced> PlaceTile(WindowHandle window, TilePlace where)
    {
        // Held at start, Run drops every input, so say so rather than report a move that never happens.
        if (disposed || held) return Result.Failure<TilePlaced>("Tiling is not running.");
        if (!Board.ScreenOf(window).TryGetValue(out var number)) return Result.Failure<TilePlaced>("That window is not in a tile.");
        if (where == TilePlace.Whole && Board.On(number).Count > 1) return TilePlaced.MaximizeInstead;
        Run($"place {window.Value:X} {where}", () => Place(window, where));
        return TilePlaced.Placed;
    }

    // Where the window sits now, for lighting the pill's glyph: Whole when its slot is the screen's whole inner area, a
    // half when it is that half (within the gap, since a half's inner edge stops half a gap short of the middle). None
    // when it is no tile here, or sits in no place the pill names (a quarter, a third).
    public Maybe<TilePlace> PlaceOf(WindowHandle window) =>
        Acting().Bind(workspace => Board.ScreenOf(window)
            .Bind(number => surface.Screens().TryFirst(s => s.Number == number))
            .Bind(screen =>
            {
                var order = Board.On(screen.Number);
                var slots = SlotsOf(screen, order, ShownLayout(workspace, screen, order.Count));
                return slots.TryGetValue(window, out var slot)
                    ? PlaceIn(GridLayout.InnerArea(screen.WorkArea, GapOn(screen)), slot, GapOn(screen) + 2)
                    : Maybe<TilePlace>.None;
            }));

    // The named place `slot` fills in `inner`, each edge within `slack` pixels.
    static Maybe<TilePlace> PlaceIn(WindowRect inner, WindowRect slot, int slack)
    {
        bool Near(int a, int b) => Math.Abs(a - b) <= slack;
        var left = Near(slot.Left, inner.Left);
        var right = Near(slot.Right, inner.Right);
        var top = Near(slot.Top, inner.Top);
        var bottom = Near(slot.Bottom, inner.Bottom);
        var halfWide = Near(slot.Width * 2, inner.Width);
        var halfTall = Near(slot.Height * 2, inner.Height);
        return (left, right, top, bottom) switch
        {
            (true, true, true, true) => TilePlace.Whole,
            (true, false, true, true) when halfWide => TilePlace.Left,
            (false, true, true, true) when halfWide => TilePlace.Right,
            (true, true, true, false) when halfTall => TilePlace.Top,
            (true, true, false, true) when halfTall => TilePlace.Bottom,
            _ => Maybe<TilePlace>.None,
        };
    }

    // The move itself, inside Run: read the board afresh (an input queued before this one may have changed it), store
    // the new layout, then keep the new order and re-tile the screen. A failed store keeps nothing, as for a drop.
    void Place(WindowHandle window, TilePlace where)
    {
        // The board of the workspace acted on NOW, not Board (the last evaluate's), so a desktop switch in between cannot
        // write one workspace's board under another (review: as SetFloating's path reads it).
        if (!Acting().TryGetValue(out var workspace) || !boards.TryGetValue(workspace.Id, out var board)) return;
        if (!board.ScreenOf(window).TryGetValue(out var number)
            || !surface.Screens().TryFirst(s => s.Number == number).TryGetValue(out var screen)) return;
        var order = board.On(number);
        var shown = ShownLayout(workspace, screen, order.Count);
        var pin = TakePin(window);
        var (next, layout) = where == TilePlace.Whole
            // Only reached alone on the screen (PlaceTile); a second check costs nothing should the board have changed.
            ? order.Count == 1 ? (order, TileLayout.Automatic(1)) : (order, shown)
            : TileArrange.IntoScreenHalf(order, shown, window, SideOf(where));
        StoreLayout(workspace, KeyOf(screen), layout)
            .Tap(() => trace?.Invoke($"tile: {workspace.Name} screen {number}: {window.Value:X} put in {where} from the options pill, sizes {Show(layout)}"))
            .TapError(error => trace?.Invoke($"tile: {workspace.Name} screen {number}: storing the options pill's {where} failed: {error}"))
            .Tap(() =>
            {
                Keep(workspace, board.Reordered(number, next));
                Retile(workspace, [number]);
            });
        Repinned(window, pin);
    }

    static TileArrange.Zone SideOf(TilePlace where) =>
        where switch
        {
            TilePlace.Left => TileArrange.Zone.Left,
            TilePlace.Right => TileArrange.Zone.Right,
            TilePlace.Top => TileArrange.Zone.Top,
            TilePlace.Bottom => TileArrange.Zone.Bottom,
            _ => TileArrange.Zone.Middle,
        };
}
