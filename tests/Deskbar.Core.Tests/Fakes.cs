using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Goals;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// In-memory desktop "shell": desktops exist, windows sit on desktops, switches recorded.
public sealed class FakeDesktops : IVirtualDesktopService
{
    public List<DesktopInfo> Desktops { get; } = [];
    public Dictionary<WindowHandle, Guid> WindowPlacements { get; } = [];
    public List<Guid> Switches { get; } = [];
    public Subject<Guid> CurrentChangedSubject { get; } = new();
    public Subject<Guid> DestroyedSubject { get; } = new();

    // Every id Remove was asked for, and whether Remove announces it through Destroyed on its own
    // (inside the call, as Windows may do) or leaves the test to fire it.
    public List<Guid> Removed { get; } = [];
    public bool AnnounceRemovals { get; set; }

    // Fix round 1: lets tests force MoveWindow to fail for a specific handle, so
    // WorkspaceManager's failure-propagation path can be exercised on demand.
    public HashSet<WindowHandle> RejectMoveFor { get; } = [];

    // Lets a test make the shell refuse to list or create desktops.
    public bool FailGetDesktops { get; set; }
    public bool ThrowOnGetDesktops { get; set; }
    public bool FailCreate { get; set; }

    // The real service refuses a move to a desktop that no longer exists; the fake only does when asked.
    public bool RefuseMoveToMissingDesktop { get; set; }

    public Result Initialize() => Result.Success();
    // How often the desktop list was asked for, so a test can say "Windows was not asked" (PlacementCache).
    public int GetDesktopsCalls { get; private set; }
    public Result<IReadOnlyList<DesktopInfo>> GetDesktops()
    {
        GetDesktopsCalls++;
        return ThrowOnGetDesktops ? throw new InvalidOperationException("list threw (test)") : FailGetDesktops ? Result.Failure<IReadOnlyList<DesktopInfo>>("list refused (test)") : Result.Success<IReadOnlyList<DesktopInfo>>(Desktops.ToList());
    }
    public Result<DesktopInfo> Create(string name)
    {
        if (FailCreate) return Result.Failure<DesktopInfo>("create refused (test)");
        var d = new DesktopInfo(Guid.NewGuid(), name);
        Desktops.Add(d);
        return d;
    }
    public Result Rename(Guid id, string name) =>
        Result.SuccessIf(Desktops.RemoveAll(d => d.Id == id) > 0, "missing").Tap(() => Desktops.Add(new DesktopInfo(id, name)));
    public Result Switch(Guid id) { Switches.Add(id); return Result.Success(); }
    public Result Remove(Guid id)
    {
        Removed.Add(id);
        Desktops.RemoveAll(d => d.Id == id);
        if (AnnounceRemovals) DestroyedSubject.OnNext(id);
        return Result.Success();
    }

    // Every remove-with-fallback asked for, and a switch to make it fail on demand. The fake lands on the
    // fallback the way Windows does (current desktop follows), without raising CurrentChanged, as Switch above.
    public List<(Guid Removed, Guid Fallback)> RemovesWithFallback { get; } = [];
    public bool RejectFallbackRemove { get; set; }
    public Result Remove(Guid id, Guid fallback)
    {
        RemovesWithFallback.Add((id, fallback));
        if (RejectFallbackRemove) return Result.Failure("fallback remove rejected (test)");
        Desktops.RemoveAll(d => d.Id == id);
        CurrentDesktopId = fallback;
        if (AnnounceRemovals) DestroyedSubject.OnNext(id);
        return Result.Success();
    }
    // #89 needs the ORDER of two moves to be observable: the screen move has to happen before the
    // desktop move, because moving a window to another desktop cloaks it and a cloaked window's
    // rectangle is not reliably writable.
    public Action<WindowHandle, Guid>? OnMoveWindow { get; set; }

    public Result MoveWindow(WindowHandle w, Guid id)
    {
        if (RejectMoveFor.Contains(w)) return Result.Failure("move rejected (test)");
        if (RefuseMoveToMissingDesktop && Desktops.All(d => d.Id != id)) return Result.Failure($"Desktop {id} no longer exists.");
        OnMoveWindow?.Invoke(w, id);
        WindowPlacements[w] = id;
        return Result.Success();
    }
    // Runs inside every DesktopOf call, before it answers: the real call is cross-process COM, which pumps the STA
    // thread's message queue, so a WinEvent can be handled in the middle of it. Tests use this to deliver one there.
    public Action<WindowHandle>? OnDesktopOf { get; set; }

    public Result<Guid> DesktopOf(WindowHandle w)
    {
        OnDesktopOf?.Invoke(w);
        return WindowPlacements.TryGetValue(w, out var id) ? id : Result.Failure<Guid>("not placed");
    }
    public IObservable<Guid> CurrentChanged => CurrentChangedSubject.AsObservable();
    public IObservable<Guid> Destroyed => DestroyedSubject.AsObservable();

    public HashSet<WindowHandle> PinnedWindows { get; } = [];
    public Guid CurrentDesktopId { get; set; } = Guid.NewGuid();

    public Result Pin(WindowHandle w) { PinnedWindows.Add(w); return Result.Success(); }
    public Result Unpin(WindowHandle w) { PinnedWindows.Remove(w); return Result.Success(); }
    public Result<bool> IsPinned(WindowHandle w) => PinnedWindows.Contains(w);
    public Result<Guid> CurrentDesktop() => CurrentDesktopId;
}

public sealed class FakeMonitor : IWindowMonitor
{
    public Subject<WindowEvent> Subject { get; } = new();
    public List<WindowInfo> InitialWindows { get; } = [];

    // Lets a test say "this window already had focus when Deskbar started".
    public Maybe<WindowHandle> ForegroundWindow { get; set; } = Maybe<WindowHandle>.None;

    // Handles the test has destroyed. Everything else is alive, including a window a test has taken
    // out of InitialWindows to stand for a tray-minimise -- which is the distinction the repair turns
    // on, so the fake has to be able to express both.
    public HashSet<WindowHandle> Dead { get; } = [];

    public Result Start() => Result.Success();
    public IObservable<WindowEvent> Events => Subject.AsObservable();
    // How many times the whole-list Snapshot ran; the 5s repair must never be one of them.
    public int SnapshotCount { get; private set; }
    public IReadOnlyList<WindowInfo> Snapshot() { SnapshotCount++; return InitialWindows.ToList(); }

    // Every handle SnapshotOf was asked about, so a test can see the repair skip the windows it knows.
    public List<WindowHandle> SnapshotOfAsked { get; } = [];
    public IReadOnlyList<WindowInfo> SnapshotOf(Func<WindowHandle, bool> wanted) =>
        InitialWindows.Where(w =>
        {
            var take = wanted(w.Handle);
            if (take) SnapshotOfAsked.Add(w.Handle);
            return take;
        }).ToList();

    public bool IsAlive(WindowHandle window) => !Dead.Contains(window);

    // Listed means "in InitialWindows", which is what Snapshot answers from: a test hides a window by
    // taking it out of that list, exactly as the shell drops a hidden window from its own.
    public bool IsListed(WindowHandle window) => InitialWindows.Any(w => w.Handle == window);

    // Handles the shell has cloaked. A window on another desktop is in here too; what tells the leftover
    // frame apart is that the fake desktops cannot place it.
    public HashSet<WindowHandle> ShellCloaked { get; } = [];
    public bool IsCloakedByShell(WindowHandle window) => ShellCloaked.Contains(window);
    public Maybe<WindowHandle> Foreground() => ForegroundWindow;
}

public sealed class FakeTitles : IWindowTitles
{
    public Dictionary<WindowHandle, string> Titles { get; } = [];

    // Fix round 1: lets tests force Set to fail for a specific handle (e.g. simulating
    // a hung/closed window WM_SETTEXT failure) without touching the recorded title.
    public HashSet<WindowHandle> RejectSetFor { get; } = [];

    public Result Set(WindowHandle w, string title)
    {
        if (RejectSetFor.Contains(w)) return Result.Failure("set rejected (test)");
        Titles[w] = title;
        return Result.Success();
    }
    public Result<string> Get(WindowHandle w) => Titles.TryGetValue(w, out var t) ? t : "";
}

public sealed class FakeStore : IPersistenceStore
{
    public AppState Stored { get; set; } = AppState.Empty;
    public int SaveCount { get; private set; }

    // Finding 1: lets tests simulate a corrupt state.json (JsonPersistenceStore.Load()
    // returning failure) without touching the filesystem.
    public bool FailLoad { get; set; }

    public Result<AppState> Load() => FailLoad ? Result.Failure<AppState>("corrupt state.json (test)") : Stored;
    public Result Save(AppState state) { Stored = state; SaveCount++; return Result.Success(); }
}

public sealed class FakeActivator : IWindowActivator
{
    public List<WindowHandle> Activated { get; } = [];
    public List<WindowHandle> Minimized { get; } = [];
    // What the OS would answer for IsIconic RIGHT NOW. Set by tests; deliberately NOT fed from
    // the Minimize calls above, so a test can describe the state the bug actually lives in --
    // a window already put away, with the bar still saying it is the active one.
    public HashSet<WindowHandle> Iconic { get; } = [];
    public Result Activate(WindowHandle w) { Activated.Add(w); return Result.Success(); }
    public Result Minimize(WindowHandle w) { Minimized.Add(w); return Result.Success(); }
    public bool IsMinimized(WindowHandle w) => Iconic.Contains(w);

    // Every window this was asked to close, in the order it was asked.
    public List<WindowHandle> Closed { get; } = [];
    // ...and the ones that ignore the request, the way an app with unsaved work does: it puts up a
    // "save changes?" dialog and stays there. Set by tests; they come back as survivors, which is
    // exactly what the real WindowActivator reports when its wait runs out.
    public HashSet<WindowHandle> Stubborn { get; } = [];
    public IReadOnlyList<WindowHandle> CloseAll(IReadOnlyList<WindowHandle> windows)
    {
        Closed.AddRange(windows);
        return windows.Where(Stubborn.Contains).ToList();
    }

    public Result Close(WindowHandle window)
    {
        Closed.Add(window);
        return Result.Success();
    }

    // Every EndProcess call, with whether it was asked for every instance of the exe, and separately the
    // calls that asked to wait for the processes to be gone.
    public List<(WindowHandle Window, bool EveryInstance)> Ended { get; } = [];
    public List<WindowHandle> Awaited { get; } = [];

    // What the test says happens to the world when the processes go. The real OS forgets a dead window's
    // desktop at once, so a test can make this clear the placements and prove that a caller read them first.
    public Action? WhenEnded { get; set; }

    public Result EndProcess(WindowHandle window, bool everyInstance, bool awaitExit)
    {
        Ended.Add((window, everyInstance));
        if (awaitExit) Awaited.Add(window);
        WhenEnded?.Invoke();
        return Result.Success();
    }
}

// Flashing taskbar buttons. Tests push handles through Subject to mean "this window's button
// just flashed", which is what the shell hook reports -- repeatedly, and with no matching
// "stopped" notification.
public sealed class FakeAttention : IAttentionMonitor
{
    public Subject<WindowHandle> Subject { get; } = new();
    public Result Start() => Result.Success();
    public IObservable<WindowHandle> Flashed => Subject.AsObservable();
}

// Who started whom (#94). Tests build the chain child-first with Chain(); anything not in it reads as
// a process that has gone, which is what the real ProcessTree reports for one it cannot open.
public sealed class FakeProcessTree : IProcessTree
{
    public Dictionary<int, ProcessFacts> Processes { get; } = [];

    public void Chain(params (string Name, int Pid)[] chain) =>
        chain.Select((p, i) => (p, parent: i + 1 < chain.Length ? chain[i + 1].Pid : 0)).ToList()
            .ForEach(x => Processes[x.p.Pid] = new ProcessFacts(x.p.Pid, x.p.Name, x.parent));

    public Maybe<ProcessFacts> Of(int processId) =>
        Processes.TryGetValue(processId, out var facts) ? facts : Maybe<ProcessFacts>.None;

    // Command lines by pid, for the hidden-session tier; a pid not here reads as unreadable.
    public Dictionary<int, string> CommandLines { get; } = [];

    public Maybe<string> CommandLineOf(int processId) =>
        CommandLines.TryGetValue(processId, out var line) ? line : Maybe<string>.None;
}

// Monitor numbers, minimised state and z-order, as the OS would report them. Tests set Facts
// directly; the default is Empty, which reads as "no screen information available" and leaves
// ordering and the restore fallback inert.
public sealed class FakeScreenLayout : IScreenLayout
{
    public ScreenFacts Facts { get; set; } = ScreenFacts.Empty;
    public int SnapshotCount { get; private set; }

    public ScreenFacts Snapshot() { SnapshotCount++; return Facts; }

    // #89, moving a window to another monitor. Rects holds where each window "is"; Moved records
    // every write, so a test can assert both that the move happened and where it landed.
    public Dictionary<WindowHandle, WindowRect> Rects { get; } = [];
    public List<(WindowHandle Window, WindowRect Rect)> Moved { get; } = [];
    // Set to make the OS refuse, which is an ordinary outcome: an elevated window cannot be moved
    // by an unelevated process.
    public bool RefuseMoves { get; set; }

    public Maybe<WindowRect> RectOf(WindowHandle window) =>
        Rects.TryGetValue(window, out var rect) ? rect : Maybe<WindowRect>.None;

    // #89: mayChangeShowState is false for a window on another desktop, where un-maximizing it in order
    // to move it would drag the desktop. Recorded so a test can assert the caller withholds it.
    public List<bool> ShowStateAllowed { get; } = [];

    public Result MoveTo(WindowHandle window, WindowRect rect, bool mayChangeShowState)
    {
        ShowStateAllowed.Add(mayChangeShowState);
        if (RefuseMoves) return Result.Failure("refused");
        Moved.Add((window, rect));
        Rects[window] = rect;
        return Result.Success();
    }

    // The quiet move (no raise, no show-state change). Recorded apart from Moved, so a test can tell which was used.
    public List<(WindowHandle Window, WindowRect Rect)> Nudged { get; } = [];

    public Result Nudge(WindowHandle window, WindowRect rect)
    {
        if (RefuseMoves) return Result.Failure("refused");
        Nudged.Add((window, rect));
        Rects[window] = rect;
        return Result.Success();
    }

    // Display number -> monitor identity (IScreenLayout.MonitorIds), for the kept-clear screens. Empty unless a test
    // names its monitors.
    public Dictionary<int, string> Ids { get; } = [];

    public IReadOnlyDictionary<int, string> MonitorIds() => Ids;

    // Front-to-back, which is the order EnumWindows reports and therefore the order the real
    // ScreenLayout indexes.
    public static ScreenFacts On(int primary, params (WindowHandle Window, int Monitor)[] frontToBack) =>
        new(frontToBack.ToDictionary(x => x.Window, x => x.Monitor),
            new HashSet<WindowHandle>(),
            frontToBack.Select((x, i) => (x.Window, i)).ToDictionary(x => x.Window, x => x.i),
            primary);
}

// The tiling surface (ITileSurface) as a test describes it. Windows have frames and screens because the test
// says so; Place records the call and moves the frame to what was asked, unless the test pinned a minimum size
// for that window, which is how an app that will not shrink into its slot is described.
public sealed class FakeTileSurface : ITileSurface
{
    // One 1920x1040 work area at 100% scaling unless a test says otherwise. The monitor's bounds default to the
    // work area: a fake screen has no taskbar, and only the bounds' identity matters (tile sizes are kept by them).
    public List<TileScreen> ScreenList { get; } = [Screen(1, new WindowRect(0, 0, 1920, 1040))];

    // A screen whose monitor bounds are its work area, which is what every test means unless it says otherwise.
    public static TileScreen Screen(int number, WindowRect workArea, int dpi = 96) => new(number, workArea, dpi, workArea);

    // Which screen each window is on; a window not in here is on the first screen.
    public Dictionary<WindowHandle, int> ScreenOfWindow { get; } = [];
    public Dictionary<WindowHandle, WindowRect> Frames { get; } = [];
    public HashSet<WindowHandle> Maximized { get; } = [];
    public HashSet<WindowHandle> Minimized { get; } = [];
    public HashSet<WindowHandle> CannotTile { get; } = [];

    // Place fails for these, the way it does for a window that closed between the question and the move.
    public HashSet<WindowHandle> RefusePlace { get; } = [];

    // Place throws once for these and then forgets them, to prove one exception does not deafen the Tiler.
    public HashSet<WindowHandle> ThrowOnPlace { get; } = [];

    // The smallest size each window agrees to, by width and height.
    public Dictionary<WindowHandle, (int Width, int Height)> MinimumSize { get; } = [];

    // The largest width each window agrees to (a task window in the Inbox look, task 7086a39e); it keeps its left edge.
    public Dictionary<WindowHandle, int> MaximumWidth { get; } = [];

    public List<(WindowHandle Window, WindowRect Frame)> Placed { get; } = [];
    public List<WindowHandle> Rounded { get; } = [];
    public List<IReadOnlySet<WindowHandle>> Watched { get; } = [];

    public Subject<WindowHandle> SettledSubject { get; } = new();
    public Subject<Unit> ScreensChangedSubject { get; } = new();

    public IReadOnlyList<TileScreen> Screens() => ScreenList.ToList();
    public int ScreenOf(WindowHandle window) => ScreenOfWindow.TryGetValue(window, out var screen) ? screen : ScreenList[0].Number;
    // How often the per-window questions were asked, so a test can prove a pulse read no windows at all.
    public int CanTileCalls { get; private set; }
    public int FrameReads { get; private set; }

    public bool CanTile(WindowHandle window) { CanTileCalls++; return !CannotTile.Contains(window); }
    public bool IsMaximized(WindowHandle window) => Maximized.Contains(window);
    public bool IsMinimized(WindowHandle window) => Minimized.Contains(window);

    // Windows still moving: dragged by hand, or moved within the last quiet interval. A test puts a window in
    // here to stand for "the user has it under the pointer", and takes it out before its Settled.
    public HashSet<WindowHandle> Settling { get; } = [];
    public bool IsSettling(WindowHandle window) => Settling.Contains(window);

    // Windows whose last settle the test says was by hand (a button down during it). A test adds a window here
    // before its Settled to stand for a drag, and leaves it out for an app or Deskbar moving it.
    public HashSet<WindowHandle> MovedByHand { get; } = [];
    public bool ByHand(WindowHandle window) => MovedByHand.Contains(window);

    public Maybe<WindowRect> VisibleFrameOf(WindowHandle window)
    {
        FrameReads++;
        return Frames.TryGetValue(window, out var frame) ? frame : Maybe<WindowRect>.None;
    }

    // Place reports success for these but moves nothing, once, and then forgets them: SetWindowPos sent while
    // Windows was moving the window itself (the work area changing under it), measured on 2026-11-21.
    public HashSet<WindowHandle> IgnorePlaceOnce { get; } = [];

    public Result Place(WindowHandle window, WindowRect visibleFrame)
    {
        if (ThrowOnPlace.Remove(window)) throw new InvalidOperationException("place threw (test)");
        if (RefusePlace.Contains(window)) return Result.Failure("place refused (test)");
        Placed.Add((window, visibleFrame));
        if (IgnorePlaceOnce.Remove(window)) return Result.Success();
        var placed = MinimumSize.TryGetValue(window, out var min)
            ? visibleFrame with
            {
                Right = visibleFrame.Left + Math.Max(visibleFrame.Width, min.Width),
                Bottom = visibleFrame.Top + Math.Max(visibleFrame.Height, min.Height),
            }
            : visibleFrame;
        Frames[window] = MaximumWidth.TryGetValue(window, out var max) && placed.Width > max
            ? placed with { Right = placed.Left + max }
            : placed;
        return Result.Success();
    }

    public List<(int X, int Y)> PointerMoves { get; } = [];
    public void MovePointer(int x, int y) => PointerMoves.Add((x, y));

    // RoundCorners throws once for these and then forgets them, the way a DWM call on a dying window can.
    public HashSet<WindowHandle> ThrowOnRound { get; } = [];

    public void RoundCorners(WindowHandle window)
    {
        if (ThrowOnRound.Remove(window)) throw new InvalidOperationException("round corners threw (test)");
        Rounded.Add(window);
    }
    // The thread of every Watch call, because the real surface's hook is heard only on the thread that installs it
    // (TileSurface.Watch): a test can prove the Tiler calls Watch where it was told to, whatever thread the event
    // that led to it came in on.
    public List<int> WatchThreads { get; } = [];

    public void Watch(IReadOnlySet<WindowHandle> windows)
    {
        Watched.Add(windows.ToHashSet());
        WatchThreads.Add(Environment.CurrentManagedThreadId);
    }

    // Un-maximizes the window the way Windows would once its asynchronous restore lands: it is no longer maximized.
    // Its frame is left alone, so a test settles it where it wants, as the real restore leaves it at its old place.
    public List<WindowHandle> Restored { get; } = [];

    // True: the restore has not landed yet, so the window stays maximized after Restore (Windows restores
    // asynchronously). For a test that needs the Tiler's own un-maximize still in flight (its `restoring` set).
    public bool RestoreLandsLater { get; set; }

    public void Restore(WindowHandle window)
    {
        Restored.Add(window);
        if (!RestoreLandsLater) Maximized.Remove(window);
    }

    public IObservable<WindowHandle> Settled => SettledSubject.AsObservable();
    public IObservable<Unit> ScreensChanged => ScreensChangedSubject.AsObservable();

    // A drag in progress: a test raises Moving with the window's frame where the drag has it now.
    public Subject<WindowHandle> MovingSubject { get; } = new();
    public IObservable<WindowHandle> Moving => MovingSubject.AsObservable();

    // Where the pointer is; None (the default) stands for "Windows will not say", so every older test keeps the
    // centre rule it was written against.
    public Maybe<(int X, int Y)> PointerAt { get; set; } = Maybe<(int X, int Y)>.None;

    // Run when the Tiler asks where the pointer is, which it does in the middle of judging a drop: a test uses it to
    // change the world at exactly that moment (a store about to fail, for one).
    public Action? OnPointer { get; set; }

    public Maybe<(int X, int Y)> Pointer()
    {
        OnPointer?.Invoke();
        return PointerAt;
    }

    // Every "bring these up behind that one", in order.
    public List<(WindowHandle Front, IReadOnlyList<WindowHandle> Windows)> Raised { get; } = [];
    public void RaiseBehind(WindowHandle front, IReadOnlyList<WindowHandle> windows) => Raised.Add((front, windows.ToList()));

    // Every preview asked for, in order; an empty one is a hide.
    public List<IReadOnlyList<TilePreview>> Previews { get; } = [];
    public void Preview(IReadOnlyList<TilePreview> tiles) => Previews.Add(tiles.ToList());
}

// goals.json in memory (goals plan, Task 3). LoadFails makes Load fail with that text, the way an unreadable
// goals.json does; SaveFails makes every Save fail (a full disk) while still counting it.
public sealed class FakeGoalStore : IGoalStore
{
    public GoalBoard Stored { get; set; } = GoalBoard.Empty;
    public int Saves { get; private set; }
    public Maybe<string> LoadFails { get; set; } = Maybe<string>.None;
    public bool SaveFails { get; set; }

    public Result<GoalBoard> Load() => LoadFails.HasValue ? Result.Failure<GoalBoard>(LoadFails.Value) : Stored;

    public Result Save(GoalBoard board)
    {
        Saves++;
        if (SaveFails) return Result.Failure("save failed");
        Stored = board;
        return Result.Success();
    }
}

