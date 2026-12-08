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
//   * SetFloating takes a window out of tiling until it closes or Deskbar restarts: Undo on the label, "Float this
//     window" on the bar's window icon menu and `deskbar.cmd float <hwnd> on|off`. A floating window never Qualifies
//     (Tiler.cs), so the next evaluate sees it leave its screen like a closed tile, and Tiler.Rejoin.cs puts the
//     screen's layout from before its arrival back when nothing else changed since. That is the Undo: no second record
//     of the layout, the rejoin memory already is one. The window stays where it is, on top, now free.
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
    // re-evaluate at once: floating takes the window off its screen and gives the layout back, tiling again lets it
    // arrive like a new window.
    public Result SetFloating(WindowHandle window, bool on)
    {
        if (disposed) return Result.Failure("Tiling is not running.");
        if (on && !Board.ScreenOf(window).HasValue && !floating.Contains(window)) return Result.Failure("That window is not in a tile.");
        floating = on ? floating.Append(window).ToHashSet() : floating.Where(w => w != window).ToHashSet();
        var where = Acting().Map(w => w.Name).GetValueOrDefault("?");
        trace?.Invoke($"tile: {where}: {window.Value:X} {(on ? "floats" : "tiles again")}");
        Refresh();
        return Result.Success();
    }

    // A window that is gone stops floating: its handle may be handed to another window.
    void ForgetFloating(WindowHandle window) =>
        floating = floating.Contains(window) ? floating.Where(w => w != window).ToHashSet() : floating;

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
