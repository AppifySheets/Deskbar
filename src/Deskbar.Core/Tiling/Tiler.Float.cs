using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tiling;

// SEEING WHAT A NEW WINDOW DID, AND TAKING IT BACK (task 33cb17a9, option A of "D"). Petre: "i can't follow what just
// happened". The landing column (TileLanding) makes WHERE predictable; this half makes it visible:
//
//   * Arrivals announces every newcomer the Tiler placed by its own rule: the window, its screen, and every tile's
//     rectangle on that screen before and after. The app (ArrivalFlash) rings the newcomer, draws a dashed outline
//     where each moved tile was sliding to where it is, and puts "<app> opened here · Break out · Undo" on the new
//     tile. The rectangles are the SLOTS the Tiler computed (SlotsOf), not read back from Windows: the windows move a moment
//     later, and the flash shows where they are going, which is the point.
//   * Not announced: an AIMED arrival (dropped on a screen by hand, restored from minimized, allowed on a kept-clear
//     screen; Tiler.Arrival.cs, KeptScreenOf), a window coming back to its remembered place, and the first fill when
//     tiling starts. The user put those there, so nothing about them needs following.
//
//   * SetFloating takes a window out of tiling: Undo on the label, "Float this window" on the bar's window icon menu
//     and `deskbar.cmd float <hwnd> on|off`. A floating window never Qualifies (Tiler.cs), so the next evaluate sees
//     it leave its screen like a closed tile, and Tiler.Rejoin.cs puts the screen's layout from before its arrival
//     back when nothing else changed since. That is the Undo: no second record of the layout, the rejoin memory
//     already is one. The window stays where it is, on top, now free.
//   * A DRAG BY HAND DOCKS IT AGAIN (DockFloating). Petre, after Undo: "it leaves the window for me to drag around but
//     i can't dock it anymore". He chose that ANY drag of a floated window docks it: let go with the mouse, it stops
//     floating and goes into the tiles where it was let go, by the rules for a tile dragged in from another screen
//     (SettledMove.DecideFloating has them, and the one place they differ, the middle of a tile). So the floating
//     windows that live on the workspace are watched like tiles (Keep), and while one is dragged the landing preview shows
//     where it will go (Tiler.Drag.cs, PreviewFloating), decided by the same FloatDropAt the drop uses. A move without
//     the mouse (the app moving itself, a keyboard snap, Deskbar's own Place echoing back) leaves it floating, and so
//     does a drop it cannot take (maximized, minimized, on another workspace, the pointer on no screen).
//     Otherwise it floats until it closes, `float off` tiles it again, or Deskbar restarts.
//
// Kept by window handle in memory only, and forgotten when the window disappears, for the reasons Tiler.Lock.cs gives
// for locks (a handle is recycled; a restart forgets). Swapped whole, never mutated, for the same reason too.
public sealed partial class Tiler
{
    // The floating windows (see the header). Replaced, never mutated.
    IReadOnlySet<WindowHandle> floating = new HashSet<WindowHandle>();

    readonly Subject<TileArrivalNotice> arrivals = new();

    // One notice per newcomer the Tiler placed by its own rule, raised on the UI thread during the evaluate that placed
    // it (before the windows have finished moving).
    public IObservable<TileArrivalNotice> Arrivals => arrivals.AsObservable();

    // Whether the window floats by the user's choice: false for any window not set floating.
    public bool IsFloating(WindowHandle window) => floating.Contains(window);

    // For the bar's "Float this window": None when the window is neither a tile of the workspace being looked at nor
    // floating (the menu hides its item), otherwise whether it floats.
    public Maybe<bool> FloatOf(WindowHandle window) =>
        floating.Contains(window) ? true : Board.ScreenOf(window).HasValue ? false : Maybe<bool>.None;

    // Floats a window (out of tiling) or tiles it again. Floating needs the window to be a tile now or floating already,
    // so the pipe cannot fill the set with handles of windows that never tiled; tiling again always succeeds. Both
    // re-evaluate at once: floating takes the window off its screen and gives the layout back (and the evaluate's Keep
    // starts watching it, so a drag can dock it, DockFloating), tiling again lets it arrive like a new window.
    public Result SetFloating(WindowHandle window, bool on)
    {
        if (disposed) return Result.Failure("Tiling is not running.");
        if (on && !Board.ScreenOf(window).HasValue && !floating.Contains(window)) return Result.Failure("That window is not in a tile.");
        floating = on ? floating.Append(window).ToHashSet() : floating.Where(w => w != window).ToHashSet();
        // Where it is now is what its next drag is compared with (MovedAfloat); tiled again, that is forgotten.
        NoteFloatFrame(window);
        var where = Acting().Map(w => w.Name).GetValueOrDefault("?");
        trace?.Invoke($"tile: {where}: {window.Value:X} {(on ? "floats" : "tiles again")}");
        Refresh();
        return Result.Success();
    }

    // A window that is gone stops floating: its handle may be handed to another window. Its remembered frame goes too.
    void ForgetFloating(WindowHandle window)
    {
        floating = floating.Contains(window) ? floating.Where(w => w != window).ToHashSet() : floating;
        NoteFloatFrame(window);
    }

    // A RESIZE IS NOT A DOCK (review of this change). The surface's ByHand is true for ANY change made with a mouse
    // button down, so dragging a floated window's border, or AltSnap's right-drag resize, was read as a drag and docked
    // the window on release, and floating a window to size it freely stopped working. Double-clicking the title bar of a
    // maximized floating window to restore it was read as one too: the second click is a button down, and the pointer
    // sits in the screen's top band, so it docked as a full-width row.
    //
    // So each floated window's frame is remembered, with whether it was maximized: when it is floated (SetFloating) and
    // after each of its Settled (OnSettled, step 1a). A change by hand docks only when it is a MOVE from that frame
    // (SettledResize.Classify finds no edge moved alone, the test a tile's drag uses to tell a resize from a move) and
    // the window was not maximized at its last Settled (a restore from maximized is no drag). The preview asks the same
    // (MovedAfloat), so a border drag shows no landing rectangle either. Replaced whole, never mutated; an entry exists
    // only while its window floats.
    IReadOnlyDictionary<WindowHandle, FloatFrame> floatFrames = new Dictionary<WindowHandle, FloatFrame>();

    // A floated window's frame at its last Settled, or when it was floated, and whether it was maximized then.
    sealed record FloatFrame(WindowRect Frame, bool Maximized);

    // Remembers where `window` is now while it floats, or forgets it once it does not (tiled again, docked, gone). A
    // window with no frame to read (minimized) keeps what was remembered before: minimizing changes nothing about where
    // it was.
    void NoteFloatFrame(WindowHandle window) =>
        floatFrames = !floating.Contains(window)
            ? floatFrames.Where(f => f.Key != window).ToDictionary(f => f.Key, f => f.Value)
            : surface.VisibleFrameOf(window).TryGetValue(out var frame) && !surface.IsMinimized(window)
                ? floatFrames.Where(f => f.Key != window).Append(KeyValuePair.Create(window, new FloatFrame(frame, surface.IsMaximized(window))))
                    .ToDictionary(f => f.Key, f => f.Value)
                : floatFrames;

    // Whether `frame`, reached by hand, is a MOVE of the floated window (see `floatFrames`): not maximized at its last
    // Settled, and no edge moved on its own since. A window with nothing remembered (its frame could not be read when it
    // was floated) cannot be told apart, so it does not dock this once; its Settled remembers the frame, and the next
    // drag can.
    bool MovedAfloat(WindowHandle window, WindowRect frame) =>
        floatFrames.TryGetValue(window, out var before)
        && !before.Maximized
        && SettledResize.Classify(before.Frame, frame, byHand: true) == Edges.None;

    // The floated windows that live on `workspace`: the ones Keep watches, so a drag of one can dock it. LivesOn is two
    // COM calls per window, and there are only ever a handful (each floated by the user, one at a time).
    IReadOnlyList<WindowHandle> FloatingOn(Workspace workspace) =>
        floating.Where(w => LivesOn(w, workspace)).ToList();

    // Whether a floated window could take a tile at all if it docked now: it would tile but for floating
    // (TileableAfloat: on the taskbar, not minimized, living on this workspace, movable), and it is not maximized
    // (a maximized window gives up its slot, so it has none to dock into; dragged to the top of the screen, Windows
    // maximizes it, and that is no dock either). The drop and the preview both ask it.
    bool Dockable(WindowHandle window, Workspace workspace) =>
        TileableAfloat(window, workspace) && !surface.IsMaximized(window);

    // Where a floated window let go at (x, y) docks: decided against the screen under the point, its tiles as they are
    // shown now and its inner area (SettledMove.DecideFloating), then Checked as every drop is. None when the point is on
    // no screen the surface reports. The drop (DockFloating) and the preview (Tiler.Drag.cs) both come here, so the
    // rectangle shown while dragging is where the window goes.
    Maybe<MoveOutcome> FloatDropAt(Workspace workspace, IReadOnlyDictionary<int, TileScreen> screens, WindowHandle window, int x, int y) =>
        ScreenAt(screens.Values, x, y)
            .Map(on => Checked(SettledMove.DecideFloating(window, x, y, on, SlotsOn(workspace, screens, on), InnerOf(screens, on))));

    // A floated window's Settled (OnSettled, step 1a). Let go by hand with the pointer known, on the workspace being
    // tiled, Dockable, and MOVED rather than resized or restored from maximized (MovedAfloat): it stops floating and is dropped where the pointer is (Drop, the same code a tile's drop
    // runs). Anything else: it stays floating, and the trace says why.
    //
    // It docks AIMED, never as an arrival: Drop puts it on the board through Keep, so the next evaluate finds it on the
    // board already and does not hand it to Arrived. No landing column re-places it and no "opened here" notice is raised
    // for it, exactly as for a tile dragged in from another screen (A_tile_dragged_by_hand_to_another_screen_goes_where_
    // it_was_dropped_not_into_a_split). Its old `given` is dropped first: what it was given before it floated says
    // nothing about where it is now, and left in, it could read the new slot as one it already "accepted".
    //
    // Should the drop not take it after all (a layout store that failed, so nothing was changed), it floats again rather
    // than being left neither floating nor on the board, where the next evaluate would take it for a new window.
    void DockFloating(WindowHandle window)
    {
        if (!surface.ByHand(window) || !surface.Pointer().TryGetValue(out var pointer))
        {
            trace?.Invoke($"tile: {window.Value:X} floats and was moved without the mouse, it stays floating");
            return;
        }
        if (!Acting().TryGetValue(out var workspace) || !boards.TryGetValue(workspace.Id, out var board)
            || !Dockable(window, workspace) || !surface.VisibleFrameOf(window).TryGetValue(out var frame))
        {
            trace?.Invoke($"tile: {window.Value:X} floats and was let go by hand, but cannot take a tile here (not tiled, another workspace, maximized or minimized), it stays floating");
            return;
        }
        if (!MovedAfloat(window, frame))
        {
            trace?.Invoke($"tile: {window.Value:X} floats and was resized or restored from maximized by hand, not moved, it stays floating");
            return;
        }
        var screens = surface.Screens().ToDictionary(s => s.Number);
        if (!FloatDropAt(workspace, screens, window, pointer.X, pointer.Y).TryGetValue(out var outcome))
        {
            trace?.Invoke($"tile: {window.Value:X} floats and was let go at {pointer.X},{pointer.Y}, on no screen, it stays floating");
            return;
        }

        floating = floating.Where(w => w != window).ToHashSet();
        given.Remove(window);
        trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} floated, let go by hand at {pointer.X},{pointer.Y}: {outcome}, it tiles again");
        Drop(workspace, board, screens, window, frame, outcome, surface.ScreenOf(window), new Dictionary<WindowHandle, WindowRect>());
        if (Board.ScreenOf(window).HasValue) return;
        floating = floating.Append(window).ToHashSet();
        trace?.Invoke($"tile: {window.Value:X} could not be docked, it floats again");
    }

    // Every tile's slot on screen `number` as it is laid out now, without `window`: what Announce compares against. Read
    // BEFORE the arrival is placed, because placing it stores the new layout over the one the screen shows. Empty for a
    // screen that is not reported or holds nothing.
    IReadOnlyDictionary<WindowHandle, WindowRect> SlotsBefore(Workspace workspace, IReadOnlyDictionary<int, TileScreen> screens,
        TileBoard board, int number, WindowHandle window) =>
        screens.TryGetValue(number, out var screen) && board.On(number).Where(w => w != window).ToList() is { Count: > 0 } was
            ? SlotsOf(screen, was, ShownLayout(workspace, screen, was.Count))
            : new Dictionary<WindowHandle, WindowRect>();

    // Raises the notice for `window`, which `after` placed on a screen; `before` is SlotsBefore of screen `target`, read
    // before the placement (a window that ended up on another screen, which only happens when its screen was not
    // reported, is announced with no tiles before). A throw in a subscriber must not cost the evaluate, so it is caught
    // and traced here (Guarded would otherwise forget the whole context).
    void Announce(Workspace workspace, IReadOnlyDictionary<int, TileScreen> screens, int target,
        IReadOnlyDictionary<WindowHandle, WindowRect> before, TileBoard after, WindowHandle window)
    {
        if (!after.ScreenOf(window).TryGetValue(out var number) || !screens.TryGetValue(number, out var screen)) return;
        var now = after.On(number);
        var notice = new TileArrivalNotice(workspace.Id, window, number,
            number == target ? before : new Dictionary<WindowHandle, WindowRect>(),
            SlotsOf(screen, now, ShownLayout(workspace, screen, now.Count)));
        try { arrivals.OnNext(notice); }
        catch (Exception ex) { trace?.Invoke($"tile: arrival notice for {window.Value:X} threw {ex.GetType().Name}: {ex.Message}"); }
    }
}

// What a newcomer did to its screen (Tiler.Arrivals): the window, the screen it landed on, and each tile's rectangle on
// that screen before it came (`Before`, without the newcomer) and after (`After`, with it). A tile in both whose
// rectangle differs is one the newcomer moved or shrank.
public sealed record TileArrivalNotice(
    Guid Workspace, WindowHandle Window, int Screen,
    IReadOnlyDictionary<WindowHandle, WindowRect> Before, IReadOnlyDictionary<WindowHandle, WindowRect> After)
{
    // The tiles that moved: in both, at a different rectangle, the newcomer excluded.
    public IReadOnlyList<(WindowHandle Window, WindowRect From, WindowRect To)> Moved =>
        Before.Where(b => b.Key != Window && After.TryGetValue(b.Key, out var to) && to != b.Value)
            .Select(b => (b.Key, b.Value, After[b.Key]))
            .ToList();
}
