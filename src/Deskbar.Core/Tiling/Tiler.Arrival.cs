using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tiling;

// A NEW WINDOW SPLITS THE TILE YOU LAST USED (docs/superpowers/specs/2026-11-19-tiling-predictable-placement-design.md,
// "Change 2"). A window used to join the end of its screen, and the grid was rebuilt from the new count, so every
// tile could move when one window opened. Now a window that arrives takes half of ONE tile and no other tile moves:
//
//   1. A minimized tile coming back goes to its old place (Tiler.Minimize.cs, unchanged).
//   2. The screen: an EMPTY one first (since 2026-12-09, task e4c54e09), then the screen of the tile used last (since
//      2026-12-07, task 33cb17a9), with the FEWEST-windows rule of 2026-12-04 (task c32c28bc) as the last resort; see
//      ScreenFor and FewestWindows. Not when a
//      by-hand move AIMED the window at a screen (a drop on one screen's half of a bar row): that screen is kept. The
//      same for a window restored from minimized that arrives (it had no remembered place): it keeps the screen
//      Windows restored it to (`unminimized`).
//   3. On that screen: all of it when it is empty; its opening (TileLayout.Opening, room kept for the next window)
//      when it has one; otherwise a split of the tile the user last activated THERE (TileArrival.Choose picks the tile
//      and the side). An opening on another screen is left for a later window (Petre picked that, option B).
//   4. Otherwise (no tile used on that screen, or the second and later windows of one evaluate) it splits the largest
//      tile there. TileArrival.Choose does that fallback too, also when the last-used tile is too small.
//
// From 2026-11-22 to 2026-12-04 (docs/superpowers/specs/2026-11-22-tile-lock-and-other-screens-design.md) step 2 was
// different: a window split the tile last used on THAT tile's screen, and went to another screen only for a kept
// opening or an empty one. The fewest-windows rule replaced it. What stays from that spec: a LOCKED tile is never split
// (Tiler.Lock.cs). When every tile of the target screen is locked the window splits the largest unlocked tile of
// another screen, and only when nothing anywhere is unlocked is the lock ignored for that one window.
//
// Since 2026-11-23 (docs/superpowers/specs/2026-11-23-split-recent-app-windows-last-design.md) a PROTECTED tile is
// treated like a locked one, but softer: the three latest windows of an app marked "split last" (VS Code) are never the
// tile last used that gets split, and they send the window to another screen when every tile here is protected or
// locked; they are split only when no free tile is left anywhere, the oldest first (Tiler.SplitLast.cs).
//
// "Last used" is the order windows were activated in, kept for every window and filtered when a target is picked:
// a new window usually activates itself BEFORE it joins the board, and once it has joined it is the last-used tile
// like any other. Activations Windows hands out by itself do not count: when a tile closes or is minimized,
// Windows activates whatever is next in z-order, which can be a tile on another screen the user never touched. An
// activation whose Windows event time (WindowEvent.Time) lies within HandOutWindowMs of a tile leaving, before or
// after it, is that hand-out.
//
// Which arrivals split: a window that appeared on the workspace or became tileable there (Evaluate), and one
// brought from another workspace (OnWindowMoved). Not a window dragged by hand (the drop rules decide it), not a
// window re-homed because its screen went away, and not the first fill (TileBoard.FirstFill orders by position).
public sealed partial class Tiler
{
    // How many activations are remembered. The target is the first one still on the board, so a short list is
    // plenty; it only has to outlast the floating windows and dialogs activated since the last tile.
    const int UsedKept = 32;

    // How close in time an activation and a tile leaving must be for the activation to be Windows' hand-out rather
    // than the user's. A person cannot close a tile and then click another one within a quarter of a second, while
    // Windows activates the next window in z-order within milliseconds of the close or minimize. Both times are
    // Windows' own event times (WindowEvent.Time), so it does not matter how late either event reaches the Tiler,
    // or whether the mouse kept moving in between. The value is to be checked live against the trace.
    const uint HandOutWindowMs = 250;

    // Windows in the order they were last activated, most recent first, each with the Windows event time of that
    // activation (0 when the event did not come from a WinEvent). Read by LastUsed, written by NoteUsed and NoteLeft,
    // and a window that disappears is taken off.
    IReadOnlyList<(WindowHandle Window, uint Time)> used = [];

    // The Windows event time of the last tile that left a grid (NoteLeft). None until a tile first leaves.
    Maybe<uint> leftAt = Maybe<uint>.None;

    // A window was activated (OnWindowEvent, before RaiseTogether). It goes to the front of the list, unless the
    // activation is within HandOutWindowMs of a tile leaving: then Windows activated it by itself after the close or
    // minimize, and the user's choice of tile stands. This covers an activation that FOLLOWS the leave; one that came
    // first is dropped by NoteLeft. Every window is recorded, tiles or not; LastUsed filters.
    void NoteUsed(WindowHandle window, uint time)
    {
        if (leftAt.TryGetValue(out var left) && Near(time, left))
        {
            trace?.Invoke($"tile: {window.Value:X} activated {Apart(time, left)} ms from a tile leaving, handed out by Windows, not counted as used");
            return;
        }
        used = used.Where(u => u.Window != window).Prepend((window, time)).Take(UsedKept).ToList();
    }

    // A tile is leaving its grid: it closed (Disappeared), went to the tray (Hidden) or was minimized. Called from
    // OnWindowEvent with that event's time, before the evaluate that takes it off the board, and only for a window on
    // the board. Moves between screens and windows re-homed when a screen goes are not leaves here: Windows activates
    // nothing for them. The time is saved, so an activation that follows within HandOutWindowMs is ignored
    // (NoteUsed), and every listed activation within HandOutWindowMs of it is dropped, which covers the hand-out
    // activation that ARRIVED BEFORE the leave (Windows can raise it before the window's own event reaches us).
    //
    // Known imprecision, accepted: the time tells only that the two happened together, not who caused the
    // activation. If the user clicks tile A and a tile closes or minimizes BY ITSELF within a quarter of a second,
    // A's activation is dropped too, and the target falls back to the window used before A.
    //
    // A leave with no event time (0, not from a WinEvent) matches nothing, so it changes nothing either: it must not
    // overwrite the time of a real leave just before it, or that leave's hand-out activation would count as the user's
    // (final review, M3).
    void NoteLeft(WindowHandle window, uint time)
    {
        if (time == 0) return;
        leftAt = time;
        var dropped = used.Where(u => Near(u.Time, time)).ToList();
        used = used.Where(u => !Near(u.Time, time)).ToList();
        dropped.ForEach(u => trace?.Invoke($"tile: {u.Window.Value:X} was activated {Apart(u.Time, time)} ms from {window.Value:X} leaving, handed out by Windows, not counted as used"));
    }

    // Two Windows event times within HandOutWindowMs of each other, in either order. The GetTickCount clock wraps, so
    // the difference is taken both ways with unsigned wrap-around. 0 is "not from a WinEvent" and never matches.
    static bool Near(uint a, uint b) =>
        a != 0 && b != 0 && (unchecked(a - b) <= HandOutWindowMs || unchecked(b - a) <= HandOutWindowMs);

    // How far apart two event times are, for the trace.
    static uint Apart(uint a, uint b) => Math.Min(unchecked(a - b), unchecked(b - a));

    // A window that disappeared is no longer anyone's target; its handle may be recycled for another window.
    void ForgetUsed(WindowHandle window) =>
        used = used.Where(u => u.Window != window).ToList();

    // The tile a new window splits: the most recently activated window that is on `board`, is not the arriving
    // window itself and is not maximized (a maximized tile covers its screen, and halving it would be invisible).
    // A floating or pinned window is never on the board, so activating one leaves the target as it was.
    Maybe<WindowHandle> LastUsed(TileBoard board, WindowHandle except) =>
        used.Select(u => u.Window)
            .Where(w => w != except && board.ScreenOf(w).HasValue && !surface.IsMaximized(w))
            .TryFirst();

    // Places windows that just arrived on the workspace's board. `board` already holds them, each on the screen it
    // opened on (Reconciled or TileBoard.Join put it at the end there); they are taken off and placed again, one at a
    // time in the order given, so each later one sees the earlier ones in their new places (a second newcomer stacks
    // below the first in the landing column).
    //
    // Layouts are stored here, before the caller hands the board to Keep, so the re-tile lays the new shape out. An
    // opening is filled HERE as well (step 3), so nothing later fills it twice.
    //
    // AN AIMED ARRIVAL STAYS ON ITS SCREEN. A window a by-hand move aimed at a screen (a drop on one screen's half of
    // the row, WorkspaceManager.TakeAimedScreen) has that screen as its own, whatever it opened on; the screen rule
    // never carries it to another one. Petre: "let's respect which monitor i put it to". On its screen it lands in the
    // landing column like any other newcomer.
    TileBoard Arrived(Workspace workspace, TileBoard board, IReadOnlyList<WindowHandle> arrivals)
    {
        if (arrivals.Count == 0) return board;
        var screens = surface.Screens().ToDictionary(s => s.Number);
        // Taken (and so forgotten) here, once per arrival: the aim decides this arrival and no later one. A window
        // restored from minimized counts as aimed at its own screen (KeptScreenOf).
        var aimed = arrivals.ToDictionary(w => w, KeptScreenOf);
        var own = arrivals.ToDictionary(w => w,
            w => aimed[w].GetValueOrDefault(board.ScreenOf(w).GetValueOrDefault(surface.ScreenOf(w))));
        var without = arrivals.Aggregate(board, (b, w) => b.Leave(w));
        // The tile the user last activated, anywhere on this workspace: its screen is where every free arrival of this
        // evaluate goes (step 2).
        var recent = LastUsed(without, arrivals[0]);
        aimed.Where(a => a.Value.HasValue).ToList()
            .ForEach(a => trace?.Invoke($"tile: {workspace.Name}: {a.Key.Value:X} was dropped on screen {a.Value.Value}, it stays there"));
        // For the empty-screen rule (ScreenFor, step 0): which arrivals are NEW (never a tile before), and which screens
        // hold something of this workspace the board does not show. Asked once per evaluate, and only when it matters.
        var fresh = arrivals.Where(w => !tiledBefore.Contains(w)).ToHashSet();
        var occupied = fresh.Count == 0 ? new Dictionary<int, string>() : OccupiedOffBoard(workspace, arrivals);
        // Each arrival is remembered with the screen as it was before it (Joining, Tiler.Rejoin.cs), so the window
        // leaving again puts that layout back. That is also what Undo on the arrival label does (Float).
        return arrivals.Aggregate(without, (b, window) => Joining(workspace, b, window,
            () => Arrive(workspace, screens, b, window, own[window], recent, aimed[window].HasValue,
                fresh.Contains(window), occupied)));
    }

    // Every window that has been a tile on any workspace's board (or was set aside there as maximized) since this Deskbar
    // started, filled by every Keep (Tiler.cs) and forgotten when the window closes (its handle may be recycled). A
    // window NOT in here is new to tiling: it just opened, or it was never tileable before. Only a new window may take an
    // empty screen (ScreenFor, step 0); a window coming back from floating, from the tray or from being maximized is
    // not new, and the empty-screen rule would carry it away from where the user left it (review of task e4c54e09).
    // Kept for every workspace at once, on purpose: a tile of one workspace moved to another is not a new window either.
    readonly HashSet<WindowHandle> tiledBefore = [];

    // The screens that hold something of `workspace` the board does not show, so that a screen with no tile is not
    // EMPTY for ScreenFor's step 0 (review of task e4c54e09):
    //   - a MINIMIZED tile remembers its place there (`away`, Tiler.Minimize.cs). Filling the screen would cost it that
    //     place when it is restored: it would come back beside the newcomer instead of where it was. Counted only while
    //     the window still lives on the workspace: an entry outlives a tile moved to an untiled workspace or hidden to
    //     the tray (a hidden window has no desktop), and would keep the screen from ever being empty again;
    //   - a visible window of the workspace is there that is not a tile: floated (Tiler.Float.cs: Undo on the arrival
    //     label floats a newcomer that took an empty screen, and the next one must not fill that screen again), one
    //     that cannot tile, or one maximized (also `aside`).
    // Pinned windows do not count: they show on every workspace, so they live on none (LivesOn), and the bar's own
    // windows are among them. The arrivals themselves are left out: each sits on the screen it opened on until placed.
    //
    // A window TOO SMALL TO SEE does not count either (task d5bcab67, Petre: "why was the window opened in the busy
    // screen? another was free"). Edge went beside the Chrome tile on screen 1 while screen 2 looked empty. Screen 2
    // held an Explorer "Run" box (#32770) of the workspace, crushed to 4 px wide the night before by the tasks panel
    // clearing its strip (TasksPanelClear, fixed in the same change). Nothing of it showed, yet it made screen 2
    // "occupied". A visible frame narrower or shorter than SliverPx is no window the user sees, so it holds no screen.
    // A window whose frame cannot be read still counts, as before: not knowing is not the same as seeing nothing.
    //
    // Each screen maps to the window that holds it, in words, so ScreenFor can trace why it passed a screen with no
    // tile over (the line this report lacked: the trace said where Edge went, never why screen 2 was not empty).
    Dictionary<int, string> OccupiedOffBoard(Workspace workspace, IReadOnlyList<WindowHandle> arrivals) =>
        away.Where(a => a.Value.Workspace == workspace.Id && LivesOn(a.Key, workspace))
            .Select(a => (Screen: a.Value.Screen, Why: $"minimized tile {a.Key.Value:X} keeps its place there"))
            .Concat(manager.KnownWindows.Select(w => w.Handle)
                .Where(h => !arrivals.Contains(h) && monitor.IsListed(h) && !surface.IsMinimized(h) && LivesOn(h, workspace)
                    && !IsSliver(h))
                .Select(h => (Screen: surface.ScreenOf(h), Why: $"{h.Value:X} of the workspace is there, not a tile")))
            .GroupBy(o => o.Screen)
            .ToDictionary(g => g.Key, g => g.First().Why);

    // How small a visible frame may be, in physical pixels on either side, before it is no window anyone sees. Windows'
    // own minimum for a captioned window is far above this; a frame this thin was squeezed by someone, not opened so.
    const int SliverPx = 32;

    // A window whose visible frame is narrower or shorter than SliverPx (see OccupiedOffBoard). False when the frame
    // cannot be read.
    bool IsSliver(WindowHandle window) =>
        surface.VisibleFrameOf(window).Map(f => f.Width < SliverPx || f.Height < SliverPx).GetValueOrDefault(false);

    // The window whose restore from minimized raised the evaluate running now (set and cleared around it by
    // HandleWindowEvent). Petre: "i had a chrome window in the deskbar workspace minimized in the left screen; i
    // clicked on it and it moved to the right screen". It had been minimized since before this Deskbar started, so
    // there was no remembered place (Tiler.Minimize.cs) and the restore arrived like a new window. A restored window is
    // not new: the user knows which screen it was on, so it is treated as aimed at the screen Windows restored it to.
    Maybe<WindowHandle> unminimized = Maybe<WindowHandle>.None;

    // The screen an arrival must stay on: the one a by-hand move aimed it at (taken from the manager, so one drop
    // decides one arrival), or, for a window just restored from minimized, the screen it is on.
    //
    // A third kind of window keeps its screen too (task c32c28bc, WorkspaceManager.KeptClear.cs): one that opened on a
    // KEPT-CLEAR screen whose app is allowed there (the teleprompter opening on its screen). Free to move, the screen
    // rule would carry it off a screen it belongs on.
    Maybe<int> KeptScreenOf(WindowHandle window) =>
        manager.TakeAimedScreen(window)
            .Or(() => unminimized == window ? surface.ScreenOf(window) : Maybe<int>.None)
            .Or(() => surface.ScreenOf(window) is var s && manager.KeptClearScreenNumbers().Contains(s) && manager.MayStayOn(window, s)
                ? Maybe<int>.From(s) : Maybe<int>.None);

    // The tile last used among those on screen `number` (LastUsed's rules otherwise): the tile the landing column keeps
    // clear of (TileLanding, rule 2).
    Maybe<WindowHandle> LastUsedOn(TileBoard board, WindowHandle except, int number) =>
        used.Select(u => u.Window)
            .Where(w => w != except && board.ScreenOf(w) == number && !surface.IsMaximized(w))
            .TryFirst();

    // One window's arrival. First the screen: an `aimed` window (dropped on a screen or restored from minimized,
    // KeptScreenOf) keeps its own; a window that is free to move goes to the screen you work on (ScreenFor). Then, on
    // that screen only: all of it when it is empty, its kept opening when it has one, and otherwise the landing column
    // (Landed, TileLanding).
    TileBoard Arrive(Workspace workspace, IReadOnlyDictionary<int, TileScreen> screens, TileBoard board,
        WindowHandle window, int own, Maybe<WindowHandle> recent, bool aimed, bool fresh, IReadOnlyDictionary<int, string> occupied)
    {
        var target = aimed ? own : ScreenFor(workspace, screens, board, window, recent, own, fresh, occupied);
        // What the screen looks like before, for the arrival notice (Tiler.Float.cs); only a free arrival is announced.
        var before = aimed ? new Dictionary<WindowHandle, WindowRect>() : SlotsBefore(workspace, screens, board, target, window);
        // An aimed window never takes the "empty screen" path: its screen is its own whatever it holds, and an empty one
        // is joined by Landed anyway. Lazy (Or with a function), so an opening is never filled when the empty screen
        // already answered.
        var placed = (aimed ? Maybe<TileBoard>.None : IntoEmptyScreen(workspace, screens, board, window, target))
            .Or(() => IntoOpeningOn(workspace, screens, board, window, target,
                aimed ? "the screen it stays on" : "the screen you work on"))
            .GetValueOrDefault(() => Landed(workspace, screens, board, window, target));
        if (!aimed) Announce(workspace, screens, target, before, placed, window);
        return placed;
    }

    // THE SCREEN YOU WORK ON (task 33cb17a9, 2026-12-07), for a window free to move, AFTER AN EMPTY SCREEN (task
    // e4c54e09, 2026-12-09):
    //
    //   0. for a NEW window only (`fresh`: never a tile before, see tiledBefore), an EMPTY screen: no tile of this
    //      workspace on it, nothing else of the workspace there either (`occupied`, OccupiedOffBoard: a minimized tile
    //      remembering its place, a floated, untileable or maximized window), not kept clear (Takes), and not a screen
    //      that just came back (InGrace: its windows are still on their way back to it, one at a time). The screen the
    //      window opened on first when it is one of them, then the lowest number. The window then takes all of it
    //      (IntoEmptyScreen, in Arrive);
    //   1. the screen of the tile you used last on this workspace (`recent`);
    //   2. with no such tile, the screen the window opened on (`own`);
    //   3. a screen that cannot take it (kept clear, not reported, or showing only a maximized window of the workspace
    //      with no tile) is passed over, and with both passed over, the fewest-windows rule picks (FewestWindows).
    //
    // Steps 1 to 3 replaced the fewest-windows rule of 2026-12-04 (task c32c28bc) as the first answer. Petre on that
    // rule: "new windows appear randomly and i can't follow what just happened"; on his trace that day 14 of 31
    // newcomers went to a screen he was not working on. The rule stays as the last resort, where it still beats guessing.
    //
    // Step 0 came two days later, from a screenshot of five tiles on one screen with the other screen empty, Edge having
    // just landed among the five: "another screen is empty, this is crammed and browser opened in this". The 12-07 rule
    // had left the empty screen alone on purpose (a test said so); Petre's report overrules that. An empty screen is
    // not a random place to land: the window fills it whole, the arrival flash shows it there, and the tile you work
    // in does not shrink. Only the first newcomer takes it; once it holds a tile, steps 1 to 3 decide again. A window
    // dropped on a screen or restored from minimized (`aimed` in Arrive) still never comes here.
    int ScreenFor(Workspace workspace, IReadOnlyDictionary<int, TileScreen> screens, TileBoard board,
        WindowHandle window, Maybe<WindowHandle> recent, int own, bool fresh, IReadOnlyDictionary<int, string> occupied)
    {
        // Asked once: each answer is an EnumDisplayDevices sweep.
        var clear = manager.KeptClearScreenNumbers();
        bool Takes(int n) =>
            screens.ContainsKey(n) && !clear.Contains(n)
            && !(board.On(n).Count == 0 && aside.Any(w => surface.ScreenOf(w) == n));
        var recentScreen = recent.Bind(board.ScreenOf);
        // Step 0. The board is the one this evaluate's earlier arrivals were placed on, so only the first newcomer
        // takes an empty screen.
        var empty = screens.Keys
            .Where(n => fresh && board.On(n).Count == 0 && !occupied.ContainsKey(n) && Takes(n) && !InGrace(KeyOf(screens[n])))
            .OrderBy(n => n == own ? 0 : 1)
            .ThenBy(n => n)
            .TryFirst();
        // With no empty screen, each screen that has no tile yet was passed over says why, so the trace answers "another
        // screen was free" on its own (task d5bcab67).
        if (fresh && empty.HasNoValue)
            screens.Keys.Where(n => board.On(n).Count == 0).Order().ToList()
                .ForEach(n => trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived, screen {n} has no tile but is not empty: {WhyNotEmpty(n)}"));
        string WhyNotEmpty(int n) =>
            occupied.TryGetValue(n, out var why) ? why
            : clear.Contains(n) ? "kept clear"
            : !Takes(n) ? "shows only a maximized window"
            : InGrace(KeyOf(screens[n])) ? "it just came back, its windows are returning"
            : "unknown";
        return empty
            .Tap(n => trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived, screen {n} is empty, it goes there"))
            .Or(() => recentScreen.Where(Takes)
                .Tap(n => trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived, it goes to screen {n}, where {recent.Value.Value:X} was used last")))
            .Or(() => Takes(own) && recentScreen.HasNoValue
                ? Maybe.From(own).Tap(n => trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived, no tile used yet, it stays on screen {n} where it opened"))
                : Maybe<int>.None)
            .GetValueOrDefault(() => FewestWindows(workspace, screens, board, window, recentScreen, own));
    }

    // The last resort of ScreenFor: the screen with the fewest windows of this workspace, counting its tiles on the
    // board and any maximized window of the workspace set aside there (`aside`: off the board, but it is a window the
    // user sees on that screen). On a tie, the screen of the tile last used anywhere (`recentScreen`), then the screen
    // the window opened on (`own`), then the lowest screen number. With no screen reported at all, its own (Landed
    // traces that and joins the end there).
    //
    // A BLOCKED screen comes after all the others, whatever its count: one that shows only a maximized window, or whose
    // every tile is locked or protected (BlockedReason), and that keeps no opening to fill. A KEPT-CLEAR screen comes
    // after every other one, blocked ones included: a new window goes there only when every screen is kept clear.
    int FewestWindows(Workspace workspace, IReadOnlyDictionary<int, TileScreen> screens, TileBoard board,
        WindowHandle window, Maybe<int> recentScreen, int own)
    {
        var guarded = ProtectedAmong(board);
        var clear = manager.KeptClearScreenNumbers();
        var counts = screens.Keys.Order()
            .Select(n => (Number: n, Windows: board.On(n).Count + aside.Count(w => surface.ScreenOf(w) == n),
                KeptClear: clear.Contains(n),
                Blocked: BlockedReason(board, n, guarded) is not null && !HasOpening(workspace, screens[n], board.On(n).Count)))
            .ToList();
        var chosen = counts
            .OrderBy(c => c.KeptClear)
            .ThenBy(c => c.Blocked)
            .ThenBy(c => c.Windows)
            .ThenBy(c => recentScreen == c.Number ? 0 : c.Number == own ? 1 : 2)
            .ThenBy(c => c.Number)
            .Select(c => c.Number)
            .TryFirst()
            .GetValueOrDefault(own);
        // One line per arrival with every screen's count, so "why did it go there" is answered from the trace alone.
        trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived, windows per screen {string.Join(", ", counts.Select(c => $"{c.Number}:{c.Windows}{(c.KeptClear ? " (kept clear)" : c.Blocked ? " (blocked)" : "")}"))}, it goes to screen {chosen}");
        return chosen;
    }

    // The screen's stored layout keeps an opening for the `windows` it holds (what IntoOpeningOn fills).
    bool HasOpening(Workspace workspace, TileScreen screen, int windows) =>
        StoredOn(workspace.Id, KeyOf(screen)).TryGetValue(out var stored) && stored.HasOpeningFor(windows);

    // Step 3, an empty target: screen `number` holds nothing of this workspace, so the window takes all of it. Empty means no tile on the
    // board there AND no maximized window of this workspace set aside there (`aside`): such a window is off the board but
    // fills the screen, and a tile laid there would sit under it or over it.
    Maybe<TileBoard> IntoEmptyScreen(Workspace workspace, IReadOnlyDictionary<int, TileScreen> screens, TileBoard board,
        WindowHandle window, int number)
    {
        if (!screens.ContainsKey(number) || board.On(number).Count > 0 || aside.Any(w => surface.ScreenOf(w) == number))
            return Maybe<TileBoard>.None;
        trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived, took empty screen {number}");
        return board.Join(number, window);
    }

    // Why screen `number` cannot take a split, or null when it can: it shows only a maximized window of the workspace
    // (set aside, off the board), or every tile on it is locked (pinned, Tiler.Lock.cs), protected or still being restored from maximized, with
    // at least one locked or protected. Read by FewestWindows, to rank such a screen after every screen that can take
    // the window.
    string? BlockedReason(TileBoard board, int number, IReadOnlySet<WindowHandle> guarded)
    {
        var here = board.On(number);
        return here.Count == 0
            ? aside.Any(w => surface.ScreenOf(w) == number) ? "shows only a maximized window" : null
            : here.Any(w => pins.ContainsKey(w) || guarded.Contains(w))
              && here.All(w => pins.ContainsKey(w) || guarded.Contains(w) || surface.IsMaximized(w))
                ? here.Any(guarded.Contains) ? "has no free tile (protected or locked)" : "has every tile locked"
                : null;
    }

    // Step 3: the screen's opening, when its stored layout keeps one for the windows it has. Filled the way Keep's
    // IntoOpenings fills one (TileArrange.Filled), the layout stored first. None when the screen has no opening.
    Maybe<TileBoard> IntoOpeningOn(Workspace workspace, IReadOnlyDictionary<int, TileScreen> screens, TileBoard board,
        WindowHandle window, int number, string where)
    {
        if (!screens.TryGetValue(number, out var screen)) return Maybe<TileBoard>.None;
        var order = board.On(number);
        if (!StoredOn(workspace.Id, KeyOf(screen)).TryGetValue(out var stored) || !stored.HasOpeningFor(order.Count))
            return Maybe<TileBoard>.None;

        var (next, filled) = TileArrange.Filled(order, stored, window);
        var into = board.Into(number, next);
        if (!into.ScreenOf(window).HasValue) return Maybe<TileBoard>.None;
        StoreLayout(workspace, KeyOf(screen), filled)
            .Tap(() => trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived on screen {number}, took the opening at slot {stored.Opening} on {where}"))
            .TapError(error => trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived on screen {number}, storing the filled opening failed: {error}"));
        return into;
    }

    // Step 4: the landing column (TileLanding). What it keeps clear of: the tile you used last on this screen, the
    // screen's locked tiles (Tiler.Lock.cs), the latest windows of a split-last app (Tiler.SplitLast.cs) and any tile
    // still being restored from maximized (it covers the screen until its restore lands). Laid out with the layout the
    // screen shows now (ShownLayout), which is what the user sees.
    //
    // The window joins the end of the screen instead in three cases, each traced: the screen is not reported (unplugged
    // mid-evaluate), it is empty (nothing to land beside), or its grid does not fit the work area (SlotsOf is empty,
    // controller ruling 1), where RetileScreen's too-small guard then skips the screen as it always has.
    TileBoard Landed(Workspace workspace, IReadOnlyDictionary<int, TileScreen> screens, TileBoard board,
        WindowHandle window, int number)
    {
        if (!screens.TryGetValue(number, out var screen))
        {
            trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived on screen {number}, which is not reported, joined the end");
            return board.Join(number, window);
        }
        var order = board.On(number);
        if (order.Count == 0)
        {
            trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived on screen {number}, which was empty, joined it");
            return board.Join(number, window);
        }
        var layout = ShownLayout(workspace, screen, order.Count);
        if (SlotsOf(screen, order, layout).Count == 0)
        {
            trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived on screen {number}, the grid does not fit the work area, joined the end");
            return board.Join(number, window);
        }

        var lastUsed = LastUsedOn(board, window, number);
        var keep = order.Where(surface.IsMaximized)
            .Concat(LockedAmong(order))
            .Concat(ProtectedAmong(board).Where(order.Contains))
            .Concat(lastUsed.HasValue ? [lastUsed.Value] : Array.Empty<WindowHandle>())
            .ToHashSet();
        var (next, landed, where) = TileLanding.Land(order, layout, window, keep, LockedAmong(order));
        var into = board.Into(number, next);
        // Into hands the board back unchanged when the order does not fit; the window must never be lost from the board
        // for that, so it joins the end instead.
        if (!into.ScreenOf(window).HasValue)
        {
            trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived on screen {number}, landing {where} made no room, joined the end");
            return board.Join(number, window);
        }
        StoreLayout(workspace, KeyOf(screen), landed)
            .Tap(() => trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived on screen {number}, landed in {Describe(where)}{(lastUsed.HasValue ? $" (used last: {lastUsed.Value.Value:X})" : "")}, sizes {Show(landed)}"))
            .TapError(error => trace?.Invoke($"tile: {workspace.Name}: {window.Value:X} arrived on screen {number}, storing the landing failed: {error}"));
        return into;
    }

    // TileLanding's rule in words, for the trace.
    static string Describe(TileLanding.Where where) =>
        where switch
        {
            TileLanding.Where.RightColumn => "the right-hand column",
            TileLanding.Where.LeftColumn => "the left-hand column, the right-hand one holds a tile to keep",
            TileLanding.Where.NewLeftColumn => "a new column at the left edge, the right-hand column holds a pinned tile",
            _ => "a new column at the right edge"
        };
}
