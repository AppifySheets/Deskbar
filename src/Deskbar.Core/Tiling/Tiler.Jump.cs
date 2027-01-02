using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tiling;

// JUMPING TO THE TILE BESIDE THE ACTIVE ONE (Deskbar task 5b3106be). Petre: "i have tiled in some of my workspaces and i
// think jumping to those tiled windows could be earier first, before starting to move the mouse". A global shortcut per
// direction (HotkeyService, TileShortcuts) and `deskbar.cmd tile-jump` ask here which window is next; the app activates
// it and puts the pointer in its middle (App.JumpToTile). This only reads: it moves nothing, so it needs no Run.
//
// Where the jump starts from:
//   a tile              its slot. Slots rather than frames, because an app that will not take its slot's size overlaps
//                       its neighbour, and the neighbour would then not lie past its edge.
//   a maximized window  its whole screen, so a jump leaves that screen. The tiles beneath it are not in any direction.
//   any other window    the middle of it: a floating window sits over the grid, and the tiles past its middle are the
//                       ones to go to. With none that way, the tile beneath it, so the grid can always be reached.
//   no window           (the desktop or the bar has the focus) the tile used last, whatever the direction.
//
// Where it can land: every tile of the workspace, and, on a screen with no tiles, its maximized window (the one used last, of several). A
// maximized window on a screen that has tiles is left out: activating any tile brings all of them up over it
// (RaiseTogether), so it is not what that screen shows once you have jumped.
public sealed partial class Tiler
{
    // The window a jump in `direction` goes to. None when nothing lies that way; a failure when the workspace in front is
    // not tiled, which is worth saying to a script and is silent for a key.
    public Result<Maybe<WindowHandle>> TileBeside(TileDirection direction)
    {
        if (disposed || held || !Acting().TryGetValue(out var workspace))
            return Result.Failure<Maybe<WindowHandle>>("The workspace in front is not tiled.");

        var board = Board;
        var screens = surface.Screens();
        var order = used.Select((u, i) => (u.Window, i)).ToDictionary(u => u.Window, u => u.i);
        var tiles = screens.ToDictionary(s => s.Number, s => JumpTargets(workspace, board, s, order));
        var all = tiles.Values.SelectMany(t => t).ToList();

        return monitor.Foreground()
            .Bind(front => JumpStart(front, screens, tiles))
            .Match(
                start => TileNeighbour.On(start.From, direction, tiles[start.Screen.Number].Where(t => t.Window != start.Window))
                    .Or(() => TileNeighbour.Across(start.From, start.Screen.Bounds, direction,
                        screens.Where(s => s.Number != start.Screen.Number).Select(s => (s.Bounds, tiles[s.Number]))))
                    .Or(() => start.Beneath),
                () => all.OrderBy(t => t.Recency).TryFirst())
            .Map(t => t.Window);
    }

    // `Beneath` is the tile under a window that is no tile itself, the last resort of a jump from it.
    sealed record JumpFrom(WindowHandle Window, WindowRect From, TileScreen Screen, Maybe<TileNeighbour.Tile> Beneath);

    Maybe<JumpFrom> JumpStart(WindowHandle front, IReadOnlyList<TileScreen> screens,
        IReadOnlyDictionary<int, IReadOnlyList<TileNeighbour.Tile>> tiles)
    {
        var number = Board.ScreenOf(front).GetValueOrDefault(() => surface.ScreenOf(front));
        if (!screens.TryFirst(s => s.Number == number).TryGetValue(out var screen)) return Maybe<JumpFrom>.None;
        if (surface.IsMaximized(front)) return new JumpFrom(front, screen.WorkArea, screen, Maybe<TileNeighbour.Tile>.None);
        if (tiles[number].TryFirst(t => t.Window == front).TryGetValue(out var own))
            return new JumpFrom(front, own.Slot, screen, Maybe<TileNeighbour.Tile>.None);
        return surface.VisibleFrameOf(front).Map(frame =>
        {
            var (x, y) = MiddleOf(frame);
            return new JumpFrom(front, new WindowRect(x, y, x + 1, y + 1), screen,
                tiles[number].TryFirst(t => t.Slot.Left <= x && x < t.Slot.Right && t.Slot.Top <= y && y < t.Slot.Bottom));
        });
    }

    // What a jump can land on, on one screen (the header).
    IReadOnlyList<TileNeighbour.Tile> JumpTargets(Workspace workspace, TileBoard board, TileScreen screen,
        IReadOnlyDictionary<WindowHandle, int> order)
    {
        int Recency(WindowHandle w) => order.TryGetValue(w, out var at) ? at : int.MaxValue;
        var windows = board.On(screen.Number);
        if (windows.Count == 0)
            return aside.Where(w => surface.ScreenOf(w) == screen.Number)
                .Select(w => new TileNeighbour.Tile(w, screen.WorkArea, Recency(w)))
                .OrderBy(t => t.Recency)
                .Take(1)
                .ToList();
        var slots = SlotsOf(screen, windows, ShownLayout(workspace, screen, windows.Count));
        return windows
            // No slots at all when the screen is too small for its tiles (SlotsOf): then where each window is.
            .Select(w => (Window: w, Slot: slots.TryGetValue(w, out var slot) ? slot : surface.VisibleFrameOf(w)))
            .Where(t => t.Slot.HasValue)
            .Select(t => new TileNeighbour.Tile(t.Window, t.Slot.Value, Recency(t.Window)))
            .ToList();
    }

    static (int X, int Y) MiddleOf(WindowRect r) => (r.Left + r.Width / 2, r.Top + r.Height / 2);
}
