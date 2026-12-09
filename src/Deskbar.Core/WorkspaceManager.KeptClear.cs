using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// THE KEPT-CLEAR SCREENS (task c32c28bc, Domain/KeptClearScreen.cs has Petre's words). A screen marked from its strip's
// right-click menu, or with `deskbar.cmd keep-clear <screen> on`, takes no new window unless the window's app is allowed
// there:
//
//   - A new window that opens on such a screen is moved to the screen of the window used last (the most recent one
//     NOT on a kept-clear screen), or else to the primary screen, or else to the lowest-numbered screen that is not
//     kept clear (KeepNewWindowOff, from OnAppeared). The move is MoveWindowToMonitor's private overload, without
//     taking the focus, and the window then stays under watch for ScreenWatch, against an app that restores its own
//     saved bounds after showing (WatchKeptOff, on the resync tick), exactly as a start that named a screen is.
//   - In a tiled workspace you are standing on, the manager leaves the window to the Tiler, whose screen rule (ScreenFor)
//     never picks a kept-clear screen (Tiler.Arrival.cs). Both acting on one arrival made it jump twice, to two
//     different screens when the screen used last was not the emptiest (review, 2026-12-04).
//   - What Petre puts there himself stays, and teaches: a window dragged there by hand (its move-size loop ends on the
//     screen, NoteMovedByHand) or dropped on that screen from the bar or a strip (the public MoveWindowToMonitor,
//     DroppedOnScreen). Its app is then allowed there, so the next window of the app (the teleprompter opening
//     again) is left alone.
//   - Marking a screen allows the apps of the windows already on it: they are what he wants there.
//   - A window shown again (back from the tray) raises Appeared again but is not new, and is left where it is.
//
// Everything is traced with a "keep-clear:" prefix, so "why did that window jump" is answered from the trace.
public sealed partial class WorkspaceManager
{
    // Display number -> monitor identity of every connected screen (IScreenLayout.MonitorIds). Empty without a layout.
    IReadOnlyDictionary<int, string> ConnectedMonitorIds() =>
        screenLayout?.MonitorIds() ?? new Dictionary<int, string>();

    // Every stored entry that is connected now, with its display number. An entry found by its exact monitor path comes
    // first and claims its screen; only then is an entry with no exact match found by its model (KeptClearScreen
    // .ByModelAmong), and never on a screen an exact entry already claimed. Two entries can still land on one screen
    // (two by model); KeptClearByScreen keeps the first, and SetKeptClear's off removes them all.
    IReadOnlyList<(KeptClearScreen Entry, int Screen)> ResolvedKeptClear(IReadOnlyDictionary<int, string> connected)
    {
        var exact = State.KeptClearScreens
            .Select(entry => (Entry: entry, Screen: entry.ExactlyAmong(connected)))
            .ToList();
        var claimed = exact.Where(e => e.Screen.HasValue).Select(e => e.Screen.Value).ToHashSet();
        var byModel = exact
            .Where(e => e.Screen.HasNoValue)
            .Select(e => (e.Entry, Screen: e.Entry.ByModelAmong(connected)))
            .Where(e => e.Screen.HasValue && !claimed.Contains(e.Screen.Value));
        return exact.Where(e => e.Screen.HasValue).Concat(byModel)
            .Select(e => (e.Entry, e.Screen.Value))
            .ToList();
    }

    // The connected kept-clear screens, by display number. One EnumDisplayDevices sweep, so callers ask once per
    // decision. Empty at once when nothing is marked, which is the usual case and costs no sweep at all.
    IReadOnlyDictionary<int, KeptClearScreen> KeptClearByScreen() =>
        State.KeptClearScreens.Count == 0
            ? new Dictionary<int, KeptClearScreen>()
            : ResolvedKeptClear(ConnectedMonitorIds())
                .GroupBy(k => k.Screen)
                .ToDictionary(g => g.Key, g => g.First().Entry);

    // The display numbers of the connected kept-clear screens, for the Tiler's fewest-windows rule and the strip menu.
    public IReadOnlySet<int> KeptClearScreenNumbers() => KeptClearByScreen().Keys.ToHashSet();

    // Every connected screen Windows names a monitor for, with whether it is kept clear and its allowed apps, in
    // display-number order: `deskbar.cmd keep-clear` with no arguments.
    public IReadOnlyList<(int Screen, string MonitorId, bool KeptClear, IReadOnlyList<string> Allowed)> KeptClearOverview()
    {
        var clear = KeptClearByScreen();
        return ConnectedMonitorIds().OrderBy(c => c.Key)
            .Select(c => (c.Key, c.Value, clear.ContainsKey(c.Key),
                clear.TryGetValue(c.Key, out var entry) ? entry.AllowedApps : (IReadOnlyList<string>)[]))
            .ToList();
    }

    // The display number of the screen with this rectangle (rcMonitor), for the strip menu: a strip knows its screen's
    // rectangle, not its number. None when no connected screen has it.
    public Maybe<int> ScreenNumberAt(MonitorBounds bounds) =>
        (screenLayout?.Snapshot().MonitorPlacement ?? new Dictionary<int, MonitorBounds>())
            .Where(p => p.Value == bounds).Select(p => p.Key).TryFirst();

    // The apps allowed on kept-clear screen `screen` (empty when it is not kept clear), for the strip menu and the pipe.
    public IReadOnlyList<string> AllowedOnScreen(int screen) =>
        KeptClearByScreen().TryGetValue(screen, out var entry) ? entry.AllowedApps : [];

    // Whether `window` may stay on `screen`: the screen is not kept clear, or the window's app is allowed there. For the
    // Tiler, which keeps an allowed window on its kept-clear screen instead of sending it by the fewest-windows rule.
    public bool MayStayOn(WindowHandle window, int screen) =>
        !KeptClearByScreen().TryGetValue(screen, out var entry)
        || ProcessNameOf(window).Map(entry.Allows).GetValueOrDefault(false);

    // The strip menu's "Keep new windows off this screen" and `deskbar.cmd keep-clear <screen> on|off`. On remembers the
    // screen's monitor, with the apps of the windows on it now allowed (what is there already is what he wants there);
    // off forgets every entry found on that screen, with their allowed apps. Refused for a screen Windows reports no
    // monitor identity for.
    public Result SetKeptClear(int screen, bool on)
    {
        var connected = ConnectedMonitorIds();
        if (!connected.TryGetValue(screen, out var monitorId))
            return Result.Failure($"Screen {screen} is not connected, or Windows names no monitor for it.");
        var here = ResolvedKeptClear(connected).Where(k => k.Screen == screen).Select(k => k.Entry).ToList();
        var others = State.KeptClearScreens.Where(k => !here.Any(h => ReferenceEquals(h, k))).ToList();
        var unique = KeptClearScreen.ModelIsUniqueAmong(monitorId, connected);
        if (!on)
        {
            if (here.Count == 0) return Result.Success();
            Persist(State with { KeptClearScreens = others });
            trace?.Invoke($"keep-clear: screen {screen} ({monitorId}) is no longer kept clear");
            return Result.Success();
        }
        // Already kept clear by this very monitor: nothing to do.
        if (here.Any(h => h.MonitorId.Equals(monitorId, StringComparison.OrdinalIgnoreCase))) return Result.Success();
        // Kept clear only through an entry found by its model (a wireless monitor back with another instance part):
        // that entry takes this monitor's own path now, keeping its allowed apps, so the mark holds by the exact path.
        if (here.Count > 0)
        {
            var rebound = here[0] with { MonitorId = monitorId, ModelIsUnique = unique };
            Persist(State with { KeptClearScreens = [.. others, rebound] });
            trace?.Invoke($"keep-clear: screen {screen} was kept clear by its model ({here[0].MonitorId}), now by its own monitor ({monitorId})");
            return Result.Success();
        }
        var already = AppsOnScreen(screen);
        Persist(State with { KeptClearScreens = [.. others, new KeptClearScreen(monitorId, already, unique)] });
        trace?.Invoke($"keep-clear: screen {screen} ({monitorId}) is kept clear, allowed: {(already.Count == 0 ? "none" : string.Join(", ", already))}");
        return Result.Success();
    }

    // `deskbar.cmd keep-clear <screen> allow|disallow <app>` and the strip menu's list of allowed apps (unticking one
    // disallows it). Only on a screen that is kept clear.
    public Result SetAllowedOnScreen(int screen, string processName, bool allowed)
    {
        if (!KeptClearByScreen().TryGetValue(screen, out var entry))
            return Result.Failure($"Screen {screen} is not kept clear.");
        var without = entry.AllowedApps.Where(a => !a.Equals(processName, StringComparison.OrdinalIgnoreCase)).ToList();
        var next = entry with { AllowedApps = allowed ? [.. without, processName] : without };
        Persist(State with { KeptClearScreens = State.KeptClearScreens.Select(k => ReferenceEquals(k, entry) ? next : k).ToList() });
        trace?.Invoke($"keep-clear: {processName} is {(allowed ? "allowed" : "no longer allowed")} on screen {screen}");
        return Result.Success();
    }

    // The process names of the known windows (not Deskbar's own) on `screen`, wherever their desktop: the rectangle is
    // read per window (RectOf answers for a window on another desktop too), so a teleprompter left on another
    // workspace is allowed as well. Distinct, without case.
    IReadOnlyList<string> AppsOnScreen(int screen)
    {
        if (screenLayout?.Snapshot().MonitorPlacement is not { } placement) return [];
        return knownWindows.Values
            .Where(w => !IsOurs(w.Handle) && ScreenOfWindow(w.Handle, placement) == screen)
            .Select(w => w.ProcessName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // The screen a window is on, read from its rectangle (the restored one for a minimized window), as
    // WatchStartedScreens reads it. Null when the window is gone or off every screen.
    int? ScreenOfWindow(WindowHandle window, IReadOnlyDictionary<int, MonitorBounds> placement) =>
        screenLayout?.RectOf(window).Map(rect => MonitorMove.MonitorOf(rect, placement)).GetValueOrDefault();

    // Adds the window's app to the allowed list of kept-clear screen `screen`, when that screen is kept clear and the
    // app is not on it yet. `why` names the gesture, for the trace.
    void AllowHere(WindowInfo window, int screen, string why)
    {
        if (IsOurs(window.Handle)) return;
        if (!KeptClearByScreen().TryGetValue(screen, out var entry) || entry.Allows(window.ProcessName)) return;
        trace?.Invoke($"keep-clear: {window.ProcessName} 0x{window.Handle.Value:X} was {why} screen {screen}, its app is allowed there now");
        SetAllowedOnScreen(screen, window.ProcessName, true);
    }

    // The user dropped `window` on screen `screen` (the public MoveWindowToMonitor: a bar row's screen half, a strip,
    // a pinned row, the drop across a row's hairline). The window is no longer watched off a kept-clear screen, and
    // when that screen is kept clear its app is allowed there.
    void DroppedOnScreen(WindowHandle window, int screen)
    {
        keptOff.Remove(window);
        if (State.KeptClearScreens.Count == 0 || !knownWindows.TryGetValue(window, out var info)) return;
        AllowHere(info, screen, "dropped on");
    }

    // A move-size loop ended (WindowEventKind.Moved: the user dragged the window by its title bar or resized it). Ending
    // on a kept-clear screen allows its app there, and ends any watch keeping it off. Windows that Deskbar or the app
    // itself moves run no move-size loop, so they never teach this.
    void NoteMovedByHand(WindowInfo window)
    {
        keptOff.Remove(window.Handle);
        if (State.KeptClearScreens.Count == 0 || screenLayout?.Snapshot().MonitorPlacement is not { } placement) return;
        if (ScreenOfWindow(window.Handle, placement) is { } screen) AllowHere(window, screen, "dragged by hand onto");
    }

    // Windows moved off a kept-clear screen, watched until the time given (ScreenWatch after the move). Also read by
    // MoveWindowToMonitor, which does not give such a window the focus.
    readonly Dictionary<WindowHandle, DateTimeOffset> keptOff = [];

    // Windows that went to the tray (OnHidden): their next Appeared is a window shown again, not a new one.
    readonly HashSet<WindowHandle> hiddenBefore = [];

    // From OnAppeared, after every placement tier: a new window on a kept-clear screen whose app is not allowed there
    // goes to another screen (see the file's header for which). Left alone: a window shown again from the tray,
    // Deskbar's own windows, a window whose start named a screen (a bookmark that opens on screen n is his choice,
    // PutOnStartedScreen already moved it), a window in the tiled workspace you are on (the Tiler places it), and every
    // window when no screen is kept clear (one count, no sweep).
    void KeepNewWindowOff(WindowInfo window)
    {
        if (hiddenBefore.Remove(window.Handle)) return;
        if (State.KeptClearScreens.Count == 0 || screenLayout is null || IsOurs(window.Handle)) return;
        if (startedScreens.ContainsKey(window.Handle)) return;
        if (InTiledWorkspaceHere(window.Handle))
        {
            trace?.Invoke($"keep-clear: {window.ProcessName} 0x{window.Handle.Value:X} opened in the tiled workspace you are on, the Tiler places it");
            return;
        }
        MoveOffKeptClear(window, "opened on");
    }

    // Whether the window lives in a tiled workspace whose desktop is the one you are standing on: the Tiler's arrival
    // (Tiler.Arrival.cs) decides its screen then.
    bool InTiledWorkspaceHere(WindowHandle window) =>
        WorkspaceOf(window).Map(w => w.Tiled && w.DesktopId is { } desk && desktops.CurrentDesktop().Map(c => c == desk).GetValueOrDefault(false))
            .GetValueOrDefault(false);

    // Moves `window` off the kept-clear screen it is on, when it is on one and its app is not allowed there. True when a
    // move was made (or held for later by MoveWindowToMonitor's pending queue).
    bool MoveOffKeptClear(WindowInfo window, string why)
    {
        var clear = KeptClearByScreen();
        if (clear.Count == 0 || screenLayout?.Snapshot() is not { MonitorPlacement: { } placement } facts) return false;
        if (ScreenOfWindow(window.Handle, placement) is not { } on || !clear.TryGetValue(on, out var entry)) return false;
        if (entry.Allows(window.ProcessName))
        {
            trace?.Invoke($"keep-clear: {window.ProcessName} 0x{window.Handle.Value:X} {why} screen {on}, its app is allowed there, it stays");
            return false;
        }
        return TargetOffKeptClear(window.Handle, placement, facts.PrimaryMonitor, clear.Keys.ToHashSet()).Match(
            target =>
            {
                trace?.Invoke($"keep-clear: {window.ProcessName} 0x{window.Handle.Value:X} {why} kept-clear screen {on}, moving it to screen {target}");
                // Watched from BEFORE the move, so the move itself already knows not to give it the focus. The watch
                // starts with the first move and is not extended by a repeat, so an app that keeps putting its window
                // back cannot hold it for longer than ScreenWatch.
                keptOff.TryAdd(window.Handle, now() + ScreenWatch);
                // The private overload: Deskbar's move, not a drop, so it allows nothing.
                MoveWindowToMonitor(window.Handle, target, announce: true)
                    .TapError(error => trace?.Invoke($"keep-clear: moving 0x{window.Handle.Value:X} to screen {target} failed: {error}"));
                return true;
            },
            () =>
            {
                trace?.Invoke($"keep-clear: {window.ProcessName} 0x{window.Handle.Value:X} {why} kept-clear screen {on}, every screen is kept clear, it stays");
                return false;
            });
    }

    // Where a window moved off a kept-clear screen goes: the screen of the window used most recently that is on a screen
    // NOT kept clear (the screen Petre is working on), else the primary screen when it is not kept clear, else the
    // lowest-numbered screen that is not. None when every connected screen is kept clear.
    Maybe<int> TargetOffKeptClear(WindowHandle window, IReadOnlyDictionary<int, MonitorBounds> placement,
        Maybe<int> primary, IReadOnlySet<int> clear) =>
        lastUsed
            .Where(u => u.Key != window && knownWindows.ContainsKey(u.Key) && !IsOurs(u.Key))
            .OrderByDescending(u => u.Value)
            .Select(u => ScreenOfWindow(u.Key, placement))
            .Where(s => s is { } n && !clear.Contains(n))
            .Select(s => Maybe<int>.From(s!.Value))
            .FirstOrDefault(Maybe<int>.None)
            .Or(() => primary.Bind(p => placement.ContainsKey(p) && !clear.Contains(p) ? Maybe<int>.From(p) : Maybe<int>.None))
            .Or(() => placement.Keys.Where(n => !clear.Contains(n)).Order().TryFirst());

    // On the resync tick: a window moved off a kept-clear screen that came back to one by itself within ScreenWatch (an
    // app restoring its saved bounds) is moved off again, traced. A window he dragged or dropped back meanwhile has
    // left the watch (NoteMovedByHand, DroppedOnScreen), and its app is allowed. Free when nothing is watched.
    void WatchKeptOff()
    {
        if (keptOff.Count == 0) return;
        keptOff.Where(k => k.Value < now() || !IsKnown(k.Key)).Select(k => k.Key).ToList()
            .ForEach(window => keptOff.Remove(window));
        keptOff.Keys.Where(w => !pendingMonitor.ContainsKey(w)).ToList()
            .ForEach(w => MoveOffKeptClear(knownWindows[w], "drifted back to"));
    }
}
