using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using static Deskbar.Core.Tiling.TilePin;

namespace Deskbar.Core.Tiling;

// PINNED TILES. Petre, on task 44994962: "one option should be to pin that window there", "not let other windows
// resize it". A pinned tile keeps its exact rectangle. New windows and closing windows tile around it in the rest of
// its screen and never resize it. A separator the user drags by hand along its edge DOES move it, from either side
// (task ea5b8ab0, "pinned window should let me resize it in all directions"): until then it was put back at the
// pinned edge, so a boundary shared with a neighbour could not be moved from the neighbour's side. Set from the bar's window icon menu ("Pin here" / "Unpin", FloatingBar.Tiling.cs) and from the control pipe
// (`pin-tile <hwnd> on|off`, with `lock-tile` kept as its old name).
//
// This replaced the LOCKED tile of docs/superpowers/specs/2026-11-22-tile-lock-and-other-screens-design.md ("Don't
// split this tile"), which only kept a new window from halving the tile and left every other move alone. What the pin
// keeps from it: a pinned tile is never the tile an arrival splits (Tiler.Arrival.cs adds the pinned tiles to the set
// TileArrival.Choose and TileLanding skip, and BlockedReason ranks a screen of only pinned tiles last).
//
// HOW THE RECTANGLE IS KEPT. Pinning reads the tile's span off the layout the screen shows (TilePin.SpanOf: its edges
// as fractions of the screen's inner area). Every fit of a screen's layout (LayoutOn, Tiler.Resize.cs, which every
// re-tile and every Settled goes through) then holds each pinned tile on that screen to its span (TilePin.HeldAll),
// and a held layout that differs from the fit is stored, so a drop, an arrival or a minimized tile's spot read later
// sees what the screen shows. TilePin's header says what the hold can and cannot keep.
//
// What the pin does NOT stop, on purpose:
//   - the user moving or resizing the pinned window ITSELF by hand. That is a new place for the pin: OnSettled takes
//     the pin off for that Settled and puts it back read from where the window ended up (Repinned).
//   - the user dragging a NEIGHBOUR's edge where it is the pinned tile's edge too (the separator between them). When
//     MovedASplit (Tiler.Resize.cs) moves a split by hand, the pins of the tiles whose span that move changed come off
//     for the re-tile (TakePins) and go back on where the drag left them (RepinnedAll). Closing or making an opening,
//     and every other change, still holds them.
//   - "Even out tiles" and "Reset to grid": both still run, and the hold then keeps the pinned tile as close to its
//     span as the new shape allows.
// What it refuses: a pinned tile is no drop target. A window dropped on it to swap, or on its edge to split it, goes
// back to its slot (Checked, Tiler.cs), and the drag's preview shows that too.
//
// Kept by window handle, in memory only, as the lock was: forgotten when the window closes (HandleWindowEvent's
// Disappeared calls ForgetLock) because Windows reuses handles, and when Deskbar restarts. A pinned window that is
// minimized, maximized or floated keeps its pin, and it is held again once the window is a tile again.
//
// Neither public method goes through Run: pinning moves nothing (the span is read from where the tile is now), and
// unpinning only stops holding it. The map is swapped whole rather than changed in place, so a call that lands while
// an evaluate is pumping messages leaves that evaluate reading one consistent map.
public sealed partial class Tiler
{
    // The pinned windows and the span each is held to. Replaced, never mutated, for the reason in the file header.
    IReadOnlyDictionary<WindowHandle, PinSpan> pins = new Dictionary<WindowHandle, PinSpan>();

    // None when the window is not a tile of the workspace being looked at (not on the current board), so the menu
    // hides its item; otherwise whether it is pinned.
    public Maybe<bool> TileLockOf(WindowHandle window) =>
        Board.ScreenOf(window).HasValue ? pins.ContainsKey(window) : Maybe<bool>.None;

    // Pins or unpins a tile. Pinning needs the window to be a tile now, on a screen Windows reports, and takes the span
    // it has there; unpinning always succeeds, so a stale "off" from the pipe is harmless. Moves nothing.
    public Result SetTileLocked(WindowHandle window, bool on)
    {
        if (disposed) return Result.Failure("Tiling is not running.");
        var where = Acting().Map(w => w.Name).GetValueOrDefault("?");
        if (!on)
        {
            pins = Without(window);
            trace?.Invoke($"tile: {where}: {window.Value:X} unpinned");
            return Result.Success();
        }
        if (!Board.ScreenOf(window).HasValue) return Result.Failure("That window is not in a tile.");
        return SpanNow(window)
            .ToResult("That window's tile could not be read.")
            .Tap(span =>
            {
                pins = With(window, span);
                trace?.Invoke($"tile: {where}: {window.Value:X} pinned at {Show(span)}");
            })
            .Bind(_ => Result.Success());
    }

    // A window that is gone takes its pin with it: its handle may be handed to another window.
    void ForgetLock(WindowHandle window) => pins = Without(window);

    // The pinned tiles among `windows`, for the arrival's skip set.
    IReadOnlySet<WindowHandle> LockedAmong(IEnumerable<WindowHandle> windows) => windows.Where(pins.ContainsKey).ToHashSet();

    bool IsPinned(WindowHandle window) => pins.ContainsKey(window);

    // `layout`, fitted for `windows` (in slot order) on one screen, with every pinned tile among them held to its span.
    // Unchanged when none of them is pinned.
    TileLayout PinsHeld(TileLayout layout, IReadOnlyList<WindowHandle> windows) =>
        HeldAll(layout, windows
            .Select((w, slot) => (Window: w, Slot: slot))
            .Where(p => pins.ContainsKey(p.Window))
            .Select(p => (TileArrange.LeafOf(layout, p.Slot, windows.Count), pins[p.Window]))
            .ToList());

    // Before a Settled by hand of the window itself: its pin comes off for the move (so the re-tiles the move makes do
    // not push it back), handed to Repinned afterwards. None when it was not pinned.
    Maybe<PinSpan> TakePin(WindowHandle window)
    {
        if (!pins.TryGetValue(window, out var span)) return Maybe<PinSpan>.None;
        pins = Without(window);
        return span;
    }

    // After that Settled: a window that was pinned is pinned again where it is now, so a move or resize by hand is a new
    // place for the pin. When its new place cannot be read (it left the board: dropped on another workspace, minimized,
    // maximized) it keeps the span it had.
    void Repinned(WindowHandle window, Maybe<PinSpan> taken, string how = "moved by hand")
    {
        if (!taken.TryGetValue(out var before)) return;
        var after = SpanNow(window).GetValueOrDefault(before);
        pins = With(window, after);
        if (after != before)
            trace?.Invoke($"tile: {window.Value:X} {how}, pinned again at {Show(after)}");
    }

    // The pins of the pinned windows among `windows`, taken off for one split moved by hand by ANOTHER tile on their
    // screen (MovedASplit): the separator that tile drags is these tiles' edge too, and the user's drag of it is a new
    // place for their pins, as a drag of the pinned window's own edge is. Handed back by RepinnedAll after the re-tile.
    IReadOnlyDictionary<WindowHandle, PinSpan> TakePins(IEnumerable<WindowHandle> windows)
    {
        var taken = windows.Where(pins.ContainsKey).ToDictionary(w => w, w => pins[w]);
        pins = pins.Where(p => !taken.ContainsKey(p.Key)).ToDictionary();
        return taken;
    }

    // After a resize by hand: each pin TakePins took is pinned again where its tile is now. A tile whose edge the drag
    // did not touch reads the span it had, so nothing changes for it.
    void RepinnedAll(IReadOnlyDictionary<WindowHandle, PinSpan> taken) =>
        taken.ToList().ForEach(p => Repinned(p.Key, p.Value, "had its edge dragged by hand"));

    // Where the tile of `window` sits now, as a span of its screen: its leaf in the layout the screen shows. None when it
    // is not on the board of the workspace being looked at, or its screen is not reported.
    Maybe<PinSpan> SpanNow(WindowHandle window)
    {
        if (!Acting().TryGetValue(out var workspace) || !Board.ScreenOf(window).TryGetValue(out var number))
            return Maybe<PinSpan>.None;
        if (!surface.Screens().TryFirst(s => s.Number == number).TryGetValue(out var screen))
            return Maybe<PinSpan>.None;
        var order = Board.On(number);
        var layout = ShownLayout(workspace, screen, order.Count);
        var leaf = TileArrange.LeafOf(layout, order.ToList().IndexOf(window), order.Count);
        return leaf >= 0 && leaf < layout.Count ? SpanOf(layout, leaf) : Maybe<PinSpan>.None;
    }

    IReadOnlyDictionary<WindowHandle, PinSpan> Without(WindowHandle window) =>
        pins.ContainsKey(window) ? pins.Where(p => p.Key != window).ToDictionary() : pins;

    IReadOnlyDictionary<WindowHandle, PinSpan> With(WindowHandle window, PinSpan span) =>
        pins.Where(p => p.Key != window).Append(new KeyValuePair<WindowHandle, PinSpan>(window, span)).ToDictionary();

    // A span in the trace, as percentages of the screen.
    static string Show(PinSpan span) =>
        $"{span.Left:P0}-{span.Right:P0} across, {span.Top:P0}-{span.Bottom:P0} down";
}
