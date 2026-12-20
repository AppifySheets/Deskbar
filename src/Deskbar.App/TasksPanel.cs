using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Geometry;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Monitoring;

namespace Deskbar.App;

// THE TASKS PANEL'S APP BAR, AND ITS ORDER BEHIND THE BAR'S. The tasks window docks as a full-height panel just
// inside the docked bar, registered with the shell as a second app bar so maximized windows, Snap and new windows
// keep clear of it (spec docs/superpowers/specs/2026-11-23-tasks-panel-design.md, "Where it docks", "Keeping the bar
// outside", "Instrumentation"). This class owns that registration and the window's place; it does not build the
// window's content, pin it to every desktop or keep it out of tiling (the App does, Task 6).
//
// THE ORDER IS THE WHOLE POINT. The shell places a NEWER registration inside an older one on the same edge, so the bar
// stays the outer strip only while the panel registers after it, and that has to hold every time the bar's app bar
// registers again: its 1 s guard, Explorer restarting, a dock after undock, minimize or a display change. The bar
// announces each of those through FloatingBar.Strip (BarStrip notices, AppBar.RegisteredOnLastDock), and the panel
// answers each with Undock then DockWith, a fresh registration of its own, newer than the bar's again. The shell's
// plain position notice (ABN_POSCHANGED) only re-asks, without giving the registration up: the bar does the same and
// does not announce it, so neither side's re-ask can set off the other's for ever.
//
// A NOTICE IS ANSWERED ON THE DISPATCHER, never inside it. The bar sends it from the end of its own dock, and a
// panel that registered right there would be docking in the middle of the bar's dock. Queued instead, and a burst
// (a display change lets the strip go and docks it again before the queue runs) is answered once, with the latest:
// `pending` holds the newest notice not yet answered, and only the notice that finds it empty queues an answer.
//
// WHAT "SHOWN" MEANS. IsShown and Shown are the USER's word: open since Show, closed since Hide. The panel can be open
// and still not on screen, while the bar itself is gone (minimized or closed, BarStrip.Gone) or before the bar has
// docked at all; it comes back by itself on the next notice with an edge. A bar that only floats (undocked) keeps the
// panel on screen, docked by the floating rule (see Answer). Shutdown is not the user
// closing it either, so the saved state still says "open" and the next start opens it again.
//
// THE SEAMS, as ScreenStrip has them, so no test registers a real app bar (that reserves a strip of the real screen
// and moves every maximized window on it). Set by an object initializer, which runs AFTER the constructor; that is
// safe even though FloatingBar.Strip replays its last notice inside the constructor's Subscribe, because the answer is
// queued and runs only once the initializer is done.
internal sealed class TasksPanel : IDisposable
{
    // SetWindowPos' "out of the topmost band". FloatingBar and ScreenStrip have their own; they are one value.
    static readonly nint HwndNoTopmost = -2;

    // MonitorFromPoint's "no monitor" flag: an empty answer instead of the nearest screen. See MonitorOf.
    const uint MonitorDefaultToNull = 0;

    readonly Window window;
    readonly Func<BarStrip, PanelPlacement> placementOf;
    readonly IDisposable subscription;

    // The user's open or closed, for the bar's "on" look and for the saved state. Starts with the current value, so a
    // late subscriber learns where things stand; says only changes after that.
    readonly BehaviorSubject<bool> shown = new(false);

    // The edge the panel docks on (see Edge). Right until the bar's first notice: Petre's bar docks right.
    readonly BehaviorSubject<PanelEdge> edge = new(PanelEdge.Right);

    // The width the panel last docked at, DIPs (see DockedWidth). None until the first dock.
    readonly BehaviorSubject<Maybe<double>> dockedWidth = new(Maybe<double>.None);

    // Reserves a strip `thickness` physical pixels wide on the edge of the screen (physical pixels, Right and Bottom
    // exclusive) and returns the rectangle the shell granted. Registers first when not registered. AppBar.Dock in the
    // app; a recording fake in the tests.
    internal Func<PanelEdge, WindowRect, int, WindowRect> DockWith { get; init; }

    // Gives the strip back (ABM_REMOVE). Safe when nothing is held: AppBar.Remove does nothing then.
    internal Action Undock { get; init; }

    // The screen's scale (1.5 at 150%), from the screen itself with GetDpiForMonitor, for the reason MonitorBounds
    // gives (a window's own DPI can be stale just after a show). NaN when the screen cannot be read right now (it dropped
    // out for a moment, as a waking screen does): the dock then waits rather than convert at a guessed scale, for the
    // reason ScreenStrip.Scale gives. Faked in the tests.
    internal Func<WindowRect, double> ScaleOf { get; init; }

    // The screen's work area (rcWork), physical pixels, for the guard. An EMPTY rectangle when the screen cannot be
    // read right now, which the guard reads as "no verdict": never judge the panel's strip by another screen's work area
    // (the docked bar once moved to the primary on exactly that, FloatingBar.DockGuard.cs). Faked in the tests.
    internal Func<WindowRect, WindowRect> WorkAreaOf { get; init; }

    // The time the guard reads, UTC. Faked in the tests to step over the settle time without waiting for it.
    internal Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;

    // The tray's hidden-icons flyout the BAR believes is in front (FloatingBar.OverflowInFront), or 0. The bar is the one
    // that hears the foreground changes and the chevron's own press, so the panel asks it rather than keeping a second
    // copy of that knowledge. 0 by default, so a panel nobody wires never steps aside; the App passes the bar's. A test
    // hands a window of its own. See ReclaimTopmost.
    internal Func<nint> OverflowInFront { get; init; } = () => 0;

    // The bar's own window handle, or 0. The panel's place in the topmost band is DIRECTLY BEHIND the bar, never over it
    // (see BehindTheBar). 0 by default, so a panel nobody wires simply takes the top of the band as before; the App passes
    // the bar's. A test hands a window of its own.
    internal Func<nint> BarWindow { get; init; } = () => 0;

    // The window that covers the panel's screen full screen right now (TopLevelWindows.CoveringWindow, the floating
    // bar's own test, measured on Petre's machine), or 0 for none. Asked only when the panel comes back on screen and,
    // after that, on the 1 s tick while it believes a full-screen window it found that way is still up. See Dock and
    // ReclaimTopmost. Faked in the tests.
    internal Func<nint, nint> CoveringWindow { get; init; } = hwnd => TopLevelWindows.CoveringWindow(hwnd) ?? 0;

    // THE WINDOWS THAT MAY BE UNDER THE STRIP, each with where it is now (physical pixels), for ClearUnder (task cafaae24,
    // "tasks should reclaim space from other windows"). Only restored windows: the shell resizes maximized ones to the new
    // work area by itself, a snapped one is the shell's to size, a minimized one's rectangle is the -32000 nonsense, and
    // one in a tile is the Tiler's (it re-lays its grid when the work area changes). Deskbar's own windows are left out.
    // The App answers with the bar's known windows filtered that way (ScreenStrips.ClearUnder has the same list and its
    // reasons); empty by default, so a panel nobody wires never moves anything. Faked in the tests.
    internal Func<IReadOnlyList<(WindowHandle Window, WindowRect Rect)>> RestoredWindows { get; init; } = () => [];

    // Puts one of those windows somewhere else WITHOUT raising it or taking the focus: IScreenLayout.Nudge in the app, for
    // the reason ScreenStrips.ClearUnder gives (a window moved for nobody's asking must not jump in front of the one being
    // worked in). Faked in the tests.
    internal Func<WindowHandle, WindowRect, Result> Nudge { get; init; } = (_, _) => Result.Success();

    // Whether tracing is on, asked BEFORE a line is built, and where the lines go: ClickTrace in the app (the one switch,
    // %APPDATA%\Deskbar\trace.on, and the log %TEMP%\deskbar-trace.log, CLAUDE.md "Instrumentation"), a list in the tests.
    internal Func<bool> Tracing { get; init; } = () => ClickTrace.On;
    internal Action<string> Trace { get; init; } = ClickTrace.Write;

    // THE SAME MACHINE FOR A SECOND STRIP (task f171bca6, the manager's window docked "next to the tasks or next to the bar
    // if tasks are not available"). ManagerDock runs a second TasksPanel on a placeholder window just inside this one: the
    // order rules, the guard, the scale and the clearing of windows under a new strip are all this class's, so the dock
    // gets them by being one. These four settings are where the two differ; each defaults to the tasks panel's own.
    //
    //   Name        what the trace calls it.
    //   ClampWidth  the width rule, DIPs (the width asked for, the screen's width): the panel's minimum and half the screen.
    //   OnTop       whether the window sits in the topmost band behind the bar. The dock's placeholder does not: it is
    //               click-through and the manager's terminal sits over it, so it never needs to climb over anything.
    internal string Name { get; init; } = "tasks panel";
    internal Func<double, double, double> ClampWidth { get; init; } = TasksPanelLayout.Clamp;
    internal bool OnTop { get; init; } = true;

    // RESERVE OR COVER (task 4c4a78ce, the owner: "manager should have a checkbox for whether it's on top of other windows
    // or has other windows readjust their sizes; it should be off by default, meaning it should cover the windows"). True,
    // the default and the tasks panel's only mode, is everything above: an app bar, so the shell shrinks the work area and
    // maximized windows, Snap and new windows keep clear. False is COVERING: no registration at all, and the window takes
    // the same strip the app bar would have been granted, worked out from the screen's work area instead (CoverRect), at
    // the same place in the topmost band, over the windows there, which keep their size. Only the manager's panel ever
    // covers (TasksBoard.SetManagerMakesRoom).
    //
    // What covering turns off, each for its reason: the registration and its shell notices (nothing is registered); the
    // move of restored windows off the strip (ClearUnder: they are meant to stay under it); and the guard's judgement of
    // the work area (Held: the work area always reaches under a covering panel, so it would "repair" for ever). The guard
    // instead keeps the window on the strip as it moves (KeepCovering): an app bar inside it that changes width re-docks in
    // place and announces nothing, and only a registered panel hears the shell's position notice about it.
    bool reserves = true;
    internal bool Reserves => reserves;

    // The strip the shell had granted when "Make room" was unticked, used as the covering strip by that one dock. It is the
    // rectangle CoverRect works out once the shell has given the room back, but the work area read right after ABM_REMOVE
    // can still exclude the panel's own strip, which would put it one panel width further in for a tick (review finding).
    WindowRect? coverFromGrant;

    // THE SHELL'S FULL-SCREEN NOTICE, SECONDHAND. A covering panel holds no registration, so the shell never sends it
    // ABN_FULLSCREENAPP (StepAside); the bar's app bar hears it for the screen both dock on (FloatingBar.FullScreenAppOpen).
    // Without it the panel had only its own look (CoveringWindow), which a topmost overlay in front of a full-screen
    // window defeats, and it climbed back over the video every second (review finding). Read on the 1 s tick.
    internal Func<bool> BarFullScreen { get; init; } = () => false;

    // Every registration made afresh, with the bar's notice it was placed by: what a strip inside this one answers, so it
    // registers again AFTER this one and stays inside it (ManagerDock, which merges this with the bar's own notices). Said
    // after the window is placed, on the dispatcher; never for an in-place re-ask, which keeps the order.
    readonly Subject<BarStrip> registered = new();
    internal IObservable<BarStrip> Registered => registered.AsObservable();

    // The strip the shell granted, physical pixels, while one is held; None once it is given back, refused or shut down.
    // A late subscriber gets the current value at once. ManagerDock puts the manager's terminal on it.
    readonly BehaviorSubject<Maybe<WindowRect>> grantedStrip = new(Maybe<WindowRect>.None);
    internal IObservable<Maybe<WindowRect>> Granted => grantedStrip.AsObservable();

    // The bar's notice the last answer placed the panel by, for Registered.
    BarStrip? lastNotice;

    // Created on the first real dock and kept, like the bar's: its hook on the window's message loop goes in once.
    AppBar? appBar;

    // The newest notice not yet answered (see the top of this file). Swapped with Interlocked, so the one that finds it
    // empty is the one that queues the answer, whichever thread the bar's stream speaks on.
    BarStrip? pending;

    // Where the panel docks while the bar's strip stands, and the bar's edge for the trace; null before the bar's first
    // notice and while the bar is gone (minimized or closed). `barEdge` is "floating" while the bar floats.
    PanelPlacement? placement;
    string? barEdge;

    // The width the user chose, DIPs, unclamped: it is clamped only when docking, against the screen it docks on, so a
    // width chosen on a wide screen comes back whole after a stay on a narrow one.
    double width = TasksPanelLayout.DefaultWidth;

    // The user's open (see the top of this file).
    bool wanted;

    // Holding, or trying to hold, a registration: set by every dock, cleared only when the strip is given back. The guard
    // and the shell's re-ask act only while it is set.
    bool docking, docked;

    // Explorer restarted (TaskbarCreated): every app bar was forgotten, and the panel waits for the bar to register
    // first rather than register on its own and end up outside it. Neither the shell's re-ask nor the guard docks
    // meanwhile; the bar's next notice ends the wait, and so does RetryEvery passing, in case that notice came before the
    // panel heard TaskbarCreated (the order two windows hear a broadcast in is the shell's, not ours).
    bool awaitingBar;
    DateTime awaitingSince = DateTime.MinValue;

    // The shell said a full-screen window is up (ABN_FULLSCREENAPP): out of the topmost band until it closes, and
    // ReclaimTopmost leaves it there meanwhile.
    bool fullScreenOpen;

    // A full-screen window the panel FOUND as it came back on screen (Dock), rather than heard of from the shell. The
    // shell says ABN_FULLSCREENAPP only when the full-screen state CHANGES, so a panel that registers while a video is
    // already full screen (the bar minimized and restored meanwhile, or the panel opened then) hears nothing, and would
    // show itself topmost over the video (final review, Minor 2). While this is set, ReclaimTopmost asks CoveringWindow
    // again each tick and puts the panel back on top once nothing covers the screen, in case the shell's "closed"
    // notice never comes for a state it never told this registration about. The shell's own notice, either way, wins.
    bool fullScreenFound;

    // Sitting directly behind the tray's overflow (see ReclaimTopmost), for the trace's once-per-change line.
    bool belowOverflow;

    bool shutDown, windowClosed;

    // What the shell granted at the last dock, physical pixels; null while nothing is granted.
    WindowRect? granted;

    // The strip the windows under it were last moved out of (ClearUnder), physical pixels; null while the panel holds
    // nothing, so the next dock that takes a strip clears it again.
    WindowRect? clearedFor;

    // The guard's two clocks, the docked bar's (FloatingBar.SettleFor, RetryEvery), and how often it has repaired.
    DateTime lastDocked = DateTime.MinValue;
    DateTime lastRepair = DateTime.MinValue;
    int repairs;

    // The last geometry line written, so it is written again only when it changes.
    string lastGeometry = "";

    // `placementOf` turns the bar's notice into where the panel docks; the app's rule is TasksPanelPlacement.For, and
    // it is the default.
    public TasksPanel(Window window, IObservable<BarStrip> barStrip, Func<BarStrip, PanelPlacement>? placementOf = null)
    {
        this.window = window;
        this.placementOf = placementOf ?? (s => TasksPanelPlacement.For(s.Edge, s.Screen, s.SeamRight, s.MiddleX));

        // The real seams; a test's object initializer replaces them after this runs.
        DockWith = (edge, screen, thickness) =>
            WindowRectOf(OwnAppBar().Dock(edge == PanelEdge.Left ? AppBar.Edge.Left : AppBar.Edge.Right,
                new AppBar.Rect(screen.Left, screen.Top, screen.Right, screen.Bottom), thickness));
        Undock = () => appBar?.Remove();
        ScaleOf = ScaleOfScreen;
        WorkAreaOf = WorkAreaOfScreen;

        // A window closed by a path that forgot Shutdown still gives its strip back, as ScreenStrip.OnClosed does.
        window.Closed += (_, _) =>
        {
            windowClosed = true;
            Shutdown();
        };

        subscription = barStrip.Subscribe(Queue);
    }

    // The user's open or closed (see the top of this file).
    public bool IsShown => wanted;

    // Standing behind a full-screen window right now, because the shell said one is up (StepAside) or because the panel
    // found one as it showed (ShowOnTop). The board asks before it brings the panel forward (TasksBoard.Arrived): a
    // `tasks-window show` while a video played used to dock the panel behind the video and then, 40 ms later, raise and
    // activate it over the video, where it stayed until the next 1 s tick (manual step 64n, measured 2026-11-25).
    internal bool BehindFullScreen => fullScreenOpen;

    public IObservable<bool> Shown => shown.AsObservable();

    // THE EDGE THE PANEL DOCKS ON, for its width grip (Task 6, spec "The panel window"): the grip sits on the edge facing
    // the windows, the left one when the panel docks on the right and the right one when it docks on the left, so the
    // window has to know which. Each notice from the bar that places the panel says it (Answer), the bar's edge for a
    // docked bar and the nearer edge for a floating one; a late subscriber gets the current one at once, and only a
    // change is said again. A notice that the bar went away keeps the last edge: the panel is hidden then, and docks on
    // the edge the next notice gives.
    public IObservable<PanelEdge> Edge => edge.DistinctUntilChanged();

    // THE WIDTH THE PANEL ACTUALLY DOCKS AT, in DIPs of the screen it docks on (tasks panel plan, Task 8 fix round 1). The
    // width asked for (Show, SetWidth) is the user's and is kept whole; each dock clamps it to half of THAT screen
    // (TasksPanelLayout.Clamp), so after a move to a smaller screen, a resolution or a scale change the panel is drawn
    // narrower than the saved width. The lines (slim below 850) and the Matrix switch (from 780) must follow what is
    // drawn, so the board reads this rather than the saved width. Every dock and re-dock sets it: a notice from the bar
    // (another screen, a display change), a width from the grip, the shell's re-ask, the guard. None before the first
    // dock, and the board then falls back to the saved width. A late subscriber gets the current value at once; after
    // that only a change is said, so a re-dock at the same width redraws nothing. It is the clamped width, not the shell's
    // granted rectangle over the scale, which rounds to whole pixels and could put 850 at 849.7, a slim line.
    public IObservable<Maybe<double>> DockedWidth => dockedWidth.DistinctUntilChanged();

    // Opens the panel `widthDips` wide. Docks at once when the bar's strip stands; otherwise remembers it, and the bar's
    // next notice with an edge docks it. Opening one already on screen at another width re-docks it at the new one.
    public void Show(double widthDips)
    {
        if (shutDown) return;
        var resize = docked && widthDips != width;
        width = widthDips;
        SetWanted(true);
        // Not while waiting for the bar after an Explorer restart: the in-place AppBar.Dock would register (Registered is
        // false then) before the bar has. The width is kept; the bar's notice docks at it.
        if (resize && !awaitingBar) _ = Dock(fresh: false, "width");
        else if (!docked) _ = Dock(fresh: true, "shown");
    }

    // Closes the panel: the strip goes back to the shell and the window hides. The user's word, so a notice from the
    // bar does not bring it back; only Show does.
    public void Hide()
    {
        if (shutDown) return;
        SetWanted(false);
        if (docked) GiveBack("hidden");
        else if (window.IsVisible) window.Hide();
    }

    // A new width from the drag grip, at the drag's end (spec "The panel window"). Re-docks once, IN PLACE: the
    // registration stays, so the order with the bar is unchanged, exactly as the bar's own re-dock after a width drag.
    public void SetWidth(double widthDips)
    {
        width = widthDips;
        // Not while waiting for the bar after an Explorer restart, for the reason Show gives.
        if (docked && !shutDown && !awaitingBar) _ = Dock(fresh: false, "width");
    }

    // Switches between reserving and covering (see `reserves`). A panel on screen docks again at once, afresh: from covering
    // to reserving it registers (newer than the bar's and the tasks panel's, so still inside them), and from reserving to
    // covering Dock gives the registration up first, so the windows the shell had pushed aside get their room back. Closed,
    // it only remembers, and its next Show docks the new way.
    internal void SetReserves(bool value)
    {
        if (reserves == value || shutDown) return;
        reserves = value;
        coverFromGrant = value ? null : granted;
        Say(() => $"{Name}: {(value ? "makes room for itself" : "covers the windows under it")}");
        // A strip cleared under the old registration says nothing about the new one, so the next reserving dock clears again.
        clearedFor = null;
        if (docked && !awaitingBar) _ = Dock(fresh: true, value ? "makes room" : "covers");
    }

    // THE 1 S GUARD, the docked bar's (FloatingBar.KeepDockedStrip) for the panel: the shell can stop holding a strip
    // without saying so. On the same two clocks: never within SettleFor of a dock, at most once every RetryEvery. It
    // judges the OUTCOME, the screen's work area against the strip the shell granted, and when the work area reaches
    // under the panel it registers afresh (Undock, DockWith), which also puts it behind the bar again.
    public void Keep()
    {
        if (!docked || docking || shutDown || placement is not { } at) return;
        // A covering panel holds no registration, so there is nothing for the shell to take back and no clock to wait on:
        // it only follows the strip, on every tick (see `reserves`).
        if (!reserves)
        {
            KeepCovering(at);
            return;
        }
        var now = Clock();
        if (awaitingBar)
        {
            if (now - awaitingSince < FloatingBar.RetryEvery) return;
            awaitingBar = false;
            Say(() => $"{Name}: no word from the bar since Explorer restarted, the guard takes over");
        }

        if (now - lastDocked < FloatingBar.SettleFor || now - lastRepair < FloatingBar.RetryEvery) return;
        if (Held(at) is not false) return;

        lastRepair = now;
        if (Dock(fresh: true, "guard").IsFailure) return;
        repairs++;
        Say(() => $"{Name}: taken back by the guard ({repairs} so far)");
    }

    // THE COVERING PANEL'S GUARD, on the same 1 s tick: the strip it covers is worked out from the work area (CoverRect),
    // and the work area moves without a word to an unregistered window. The tasks panel inside it closes, or is dragged
    // wider and re-docks in place (neither announces a registration), the taskbar changes size, a screen strip comes or
    // goes. So each tick works the strip out again and docks onto it when it differs from where the window is. Cheap (one
    // GetMonitorInfo), and with no loop: a covering panel does not change the work area it reads. A dock that was refused
    // (nothing granted) is tried again here too.
    void KeepCovering(PanelPlacement at)
    {
        var scale = ScaleOf(at.Screen);
        if (!(scale > 0) || double.IsInfinity(scale)) return;
        // No verdict while the screen's work area cannot be read (a screen waking, a display change before the bar's
        // notice), as Held gives none: a dock now would only be refused and hide the panel, every tick (review finding).
        var work = WorkAreaOf(at.Screen);
        if (work.Width <= 0 || work.Height <= 0) return;
        var thickness = (int)Math.Round(ClampWidth(width, at.Screen.Width / scale) * scale);
        if (granted is { } now && CoverRect(at.Edge, work, thickness) == now) return;
        _ = Dock(fresh: false, "the work area moved");
    }

    // WHERE A COVERING PANEL GOES: the strip `thickness` wide against the work area's edge on the panel's side, the work
    // area's full height. The work area is what the shell leaves once every app bar has its strip, so its edge is the inner
    // edge of whatever is registered there (the tasks panel, else the bar, else the screen's own edge) and its top and
    // bottom are below the screen strip and above the taskbar: the same rectangle the shell grants an app bar registered
    // after those (measured 2026-12-04 on the left screen: granted -1998,322 to -1008,2446, the work area's right edge
    // -1008 and its top 322). Empty when the work area cannot be read, which Dock refuses.
    internal static WindowRect CoverRect(PanelEdge edge, WindowRect work, int thickness) =>
        work.Width <= 0 || work.Height <= 0 ? new WindowRect(0, 0, 0, 0)
        : edge == PanelEdge.Left ? new WindowRect(work.Left, work.Top, Math.Min(work.Left + thickness, work.Right), work.Bottom)
        : new WindowRect(Math.Max(work.Right - thickness, work.Left), work.Top, work.Right, work.Bottom);

    // Topmost is a shared band (CLAUDE.md): the taskbar and the Start menu climb over anything in it when activated, so
    // the App re-asserts it on the 1 s timer beside the bar's. Not while a full-screen window is up. SWP_NOACTIVATE is
    // the load-bearing flag: without it this would take the focus from whatever was just clicked.
    //
    // NOT OVER THE TRAY'S OVERFLOW. The hidden-icons flyout anchors at the chevron in the corner of the screen the bar is
    // docked on and can reach past the bar's inner edge onto the panel. Climbing over it every second made the bar's
    // half of it unclickable, flicker and close by itself (FloatingBar.StepBelowOverflow has the measurement), and the
    // panel would do the same to the part over it. So while the overflow the bar knows of is in front, visible and over
    // the panel, the panel sits directly behind it instead, with the bar's own step (FloatingBar.StepBehindOverflow), and
    // comes back on top on the first tick after the flyout has gone.
    //
    // A full-screen window the panel found by itself as it came back (fullScreenFound) is asked about again here: while
    // it still covers the screen the panel stays behind it, and once it has gone the panel climbs back on top, the shell's
    // notice or not.
    internal void ReclaimTopmost()
    {
        if (!OnTop || !window.IsVisible) return;
        // Not over one of Deskbar's own menus: an open menu has no owner window, so this would cover it (OwnMenus).
        if (OwnMenus.AnyOpen) return;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        // Behind a window covering the panel's screen, whether the panel found it as it came back, the shell said so,
        // or neither. Task b488e2e9: a screen strip sat over a full-screen Remote Desktop window with no full-screen
        // notice ever traced while it was up (ScreenStrip.StepBelowCover), and the panel answered the shell the same
        // way, so it looks on every tick now too, as the floating bar does.
        if (StepBehindCovering(hwnd, CoveringWindow(hwnd))) return;
        if (fullScreenFound)
        {
            fullScreenFound = false;
            fullScreenOpen = false;
            Say(() => $"{Name}: the full-screen window it found has gone, back on top");
        }
        // A covering panel takes the bar's word for a full-screen app (BarFullScreen), on this tick, as a registered one
        // would have taken the shell's at once.
        if (!reserves && BarFullScreen() is var barSays && barSays != fullScreenOpen)
        {
            Say(() => barSays ? $"{Name}: the bar says a full-screen app is up, steps aside" : $"{Name}: the bar says the full-screen app has gone");
            StepAside(barSays);
        }
        if (fullScreenOpen) return;
        var overflow = OverflowInFront();
        var behind = FloatingBar.StepBehindOverflow(hwnd, overflow);
        if (behind != belowOverflow)
        {
            belowOverflow = behind;
            Say(() => behind ? $"{Name}: steps below the tray overflow {overflow:X}" : $"{Name}: back on top of the tray overflow");
        }
        if (behind) return;
        NativeMethods.SetWindowPos(hwnd, BehindTheBar(), 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        // Then any of Deskbar's own tooltips back over the panel and the bar: an open tooltip has no owner window, so the
        // bar's climb and this one just covered it (task d4695a97, OwnToolTips).
        OwnToolTips.Lift();
    }

    // WHERE IN THE TOPMOST BAND THE PANEL GOES: directly behind the bar, so the bar is never under its own panel.
    //
    // Docked, the two never overlap (the panel is a strip just inside the bar's), so the order between them shows nowhere.
    // FLOATING, they do: the panel docks on the edge of the screen nearer the bar (TasksPanelPlacement, "bar floats"),
    // which is exactly where a bar parked near that edge sits, full height. Both re-assert the top of the band on the
    // App's 1 s timer, the bar first and the panel after it, so the panel used to land over the bar on every tick, and
    // the bar sat behind its own tasks' window (task 4836eca2). Taking the place right behind the bar instead of the top
    // of the band puts the panel above everything the bar is above, and below the bar itself.
    //
    // Inserting after a topmost window keeps the panel topmost. Inserting after one that is NOT topmost would take the
    // panel out of the band, so the bar's place is used only while the bar is on screen and in the band; otherwise (the
    // bar hidden, minimized, or stepped below a full-screen window on its own screen) the panel takes the top of the band
    // as it always did.
    nint BehindTheBar() =>
        BarWindow() is var bar and not 0 && NativeMethods.IsWindowVisible(bar) && TopLevelWindows.IsTopmost(bar)
            ? bar
            : NativeMethods.HWND_TOPMOST;

    // Gives the strip back for good: the app exiting, or the window closing. Unsubscribes, so a notice still queued does
    // nothing; calls Undock whatever the state (AppBar.Remove does nothing when nothing is held), so nothing stays
    // registered; safe twice and after Hide. Not the user closing the panel (see the top of this file).
    public void Shutdown()
    {
        if (shutDown) return;
        shutDown = true;
        subscription.Dispose();
        var held = docked;
        Undock();
        docked = false;
        granted = null;
        clearedFor = null;
        awaitingBar = false;
        if (!windowClosed && window.IsVisible) window.Hide();
        if (held) Say(() => $"{Name}: strip given back (shutdown)");
        grantedStrip.OnNext(Maybe<WindowRect>.None);
        shown.OnCompleted();
        edge.OnCompleted();
        dockedWidth.OnCompleted();
        registered.OnCompleted();
        grantedStrip.OnCompleted();
    }

    public void Dispose() => Shutdown();

    // The shell's plain position notice (ABN_POSCHANGED: something on an edge moved): ask again, WITHOUT giving the
    // registration up, as the bar does (FloatingBar.OnShellMovedStrips). Queued, because it arrives inside the shell's
    // own message. Not while waiting for the bar after an Explorer restart. Internal so a test can send it.
    //
    // One re-dock queued at a time, as the bar does (FloatingBar.OnShellMovedStrips has the 2026-12-14 crash this
    // stops): a notice arriving while one is queued is answered by that one. The flag clears before the dock.
    internal void OnShellMoved()
    {
        if (shellRedockQueued) return;
        shellRedockQueued = true;
        window.Dispatcher.BeginInvoke(new Action(() =>
        {
            shellRedockQueued = false;
            if (docked && !awaitingBar && !shutDown) _ = Dock(fresh: false, "position changed");
        }));
    }

    bool shellRedockQueued;

    // Explorer restarted (TaskbarCreated): wait for the bar (see `awaitingBar`). The panel must not answer it by itself:
    // registering now could put it before the bar's own re-registration, and so outside the bar. Internal so a test can
    // send it.
    internal void OnExplorerRestarted()
    {
        // A covering panel has no registration to put back in order, so it does not wait for the bar (its guard keeps it
        // on the strip meanwhile). Its app bar object can still hear the restart if it once reserved.
        if (!docked || shutDown || !reserves) return;
        awaitingBar = true;
        awaitingSince = Clock();
        Say(() => $"{Name}: Explorer restarted, waiting for the bar to register first");
    }

    // The shell's full-screen notice (AppBar's onFullScreen): out of the topmost band while a full-screen window is up,
    // and back when it closes, as the bar does (FloatingBar.OnFullScreenApp). It steps aside; it does not hide, move or
    // undock, so the work area stays put. Internal so a test can send it.
    internal void StepAside(bool fullScreen)
    {
        if (!OnTop) return;
        fullScreenOpen = fullScreen;
        // The shell's word replaces whatever the panel found by looking (see fullScreenFound).
        fullScreenFound = false;
        var hwnd = new WindowInteropHelper(window).Handle;
        // Directly behind the covering window when one is on the panel's screen: HWND_NOTOPMOST alone puts the panel at
        // the top of the ordinary band, ABOVE an ordinary full-screen window (Remote Desktop, a browser in F11).
        if (hwnd == 0 || StepBehindCovering(hwnd, CoveringWindow(hwnd))) return;
        NativeMethods.SetWindowPos(hwnd, fullScreen ? HwndNoTopmost : BehindTheBar(), 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    // A notice from the bar arrives (on any thread): keep it as the newest, and queue an answer unless one is queued
    // already, which will read this newest one when it runs.
    void Queue(BarStrip notice)
    {
        if (Interlocked.Exchange(ref pending, notice) is null)
            window.Dispatcher.BeginInvoke(new Action(Answer));
    }

    // The answer, on the dispatcher, to the newest notice. Three kinds (BarStrip.Gone):
    //   * with an edge: the bar's app bar has just registered (or moved to another edge or screen), so the panel, if
    //     open, registers afresh behind it;
    //   * no edge, Gone: the bar went away (minimized or closed), so the panel gives its strip back and hides, still
    //     open, until the next notice with an edge;
    //   * no edge, not Gone: the bar floats (undocked, or let go by the display readjustment, which docks again right
    //     after). The panel docks by the floating rule, TasksPanelPlacement.For with no edge: the edge of the bar's
    //     screen nearer the bar's middle, as the only app bar there. A fresh registration all the same, so if the bar
    //     docks on that edge afterwards, its own notice puts the panel behind it again. A floating bar dragged elsewhere
    //     sends no notice, so the panel stays on the edge it took when the bar undocked: accepted, Petre always docks
    //     the bar (the coordinator's ruling on the task 5 report).
    void Answer()
    {
        if (Interlocked.Exchange(ref pending, null) is not { } notice || shutDown) return;
        barEdge = notice.Edge ?? (notice.Gone ? null : "floating");
        if (notice is { Edge: null, Gone: true })
        {
            placement = null;
            if (docked) GiveBack("the bar went away");
            return;
        }

        placement = placementOf(notice);
        lastNotice = notice;
        edge.OnNext(placement.Edge);
        awaitingBar = false;
        if (wanted) _ = Dock(fresh: true, notice.Edge is null ? "bar floats" : "bar registered");
    }

    // Reserves the panel's strip and puts the window in what the shell granted. `fresh` gives the registration up
    // first, so the dock registers anew and is newer than the bar's (every path that follows a registration of the
    // bar's, and the guard); otherwise the registration stays and the shell is only asked again (a width change, the
    // shell's position notice). Nothing to do before the bar's first notice, or while the bar is gone.
    Result Dock(bool fresh, string reason)
    {
        if (docking || shutDown || placement is not { } at) return Result.Success();
        docking = true;
        try
        {
            // The guard gives the shell SettleFor from here before it judges the work area.
            lastDocked = Clock();
            docked = true;
            if (fresh) Undock();

            var scale = ScaleOf(at.Screen);
            if (!(scale > 0) || double.IsInfinity(scale))
                return Refuse($"the screen {Format(at.Screen)} cannot be read right now");

            // The width clamped to the panel's minimum and half of THIS screen, in this screen's DIPs, then its pixels.
            var dips = ClampWidth(width, at.Screen.Width / scale);
            var thickness = (int)Math.Round(dips * scale);
            // Reserving, the shell grants the strip; covering, it is worked out from the work area and nothing registers
            // (see `reserves`; a switch to covering came in `fresh`, so the registration was given up just above).
            var got = reserves ? DockWith(at.Edge, at.Screen, thickness)
                : coverFromGrant is { } grantedBefore && grantedBefore.Width == thickness ? grantedBefore
                : CoverRect(at.Edge, WorkAreaOf(at.Screen), thickness);
            coverFromGrant = null;
            if (got.Width <= 0 || got.Height <= 0)
                return Refuse(reserves ? $"the shell granted no room on {Format(at.Screen)}" : $"the work area of {Format(at.Screen)} cannot be read right now");

            granted = got;
            // Said before the window is placed and shown, so a board redrawing for a new width (slim lines, the Matrix
            // switch) has done so by the time the window appears at it.
            dockedWidth.OnNext(Maybe.From(dips));
            PlaceAt(got, at.Screen, scale);
            if (!window.IsVisible) ShowOnTop();
            grantedStrip.OnNext(Maybe.From(got));
            if (fresh && lastNotice is { } placedBy) registered.OnNext(placedBy);

            Say(() => $"{Name}: docked ({reason}), {at.Edge} edge, {thickness} px{(!reserves ? ", covering" : fresh ? ", registered afresh" : "")}");
            TraceGeometry();
            // Only a strip the shell reserved pushes the windows under it aside; a covering panel is meant to lie over them.
            if (reserves) ClearUnder(at, got, scale);
            return Result.Success();
        }
        finally
        {
            docking = false;
        }
    }

    // Shows the docked window at the top of the topmost band, UNLESS a full-screen window already covers its screen: the
    // shell does not say so to a registration made while one is up (see fullScreenFound), so the panel looks for itself,
    // with the floating bar's test, and shows behind it instead. The window is already in its strip (PlaceAt), so the
    // screen asked about is the one it docks on.
    void ShowOnTop()
    {
        // A window kept out of the topmost band (OnTop false, the manager dock's placeholder) is only shown.
        if (!OnTop)
        {
            window.Topmost = false;
            window.Show();
            return;
        }
        var hwnd = new WindowInteropHelper(window).Handle;
        var covered = CoveringWindow(hwnd);
        window.Topmost = covered == 0;
        window.Show();
        // Show puts a topmost window at the very top of the band, over a floating bar it overlaps; the panel's place is
        // right behind the bar (BehindTheBar), so it goes there at once rather than on the next 1 s tick.
        if (covered == 0)
            NativeMethods.SetWindowPos(hwnd, BehindTheBar(), 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        if (!StepBehindCovering(hwnd, covered)) return;
        fullScreenOpen = true;
        fullScreenFound = true;
        Say(() => $"{Name}: shown behind the full-screen window {covered:X} already up");
    }

    // Out of the topmost band and just behind `covered`, as the floating bar's StepAsideIfCovered does and for its
    // reason: leaving the band is enough under a topmost player, and an ordinary window (a browser in F11) needs the panel
    // put directly behind it as well. False, and nothing done, for 0 (nothing covers the screen).
    static bool StepBehindCovering(nint hwnd, nint covered)
    {
        if (covered == 0) return false;
        NativeMethods.SetWindowPos(hwnd, HwndNoTopmost, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        if (!TopLevelWindows.IsTopmost(covered))
            NativeMethods.SetWindowPos(hwnd, covered, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        return true;
    }

    // A dock that did not happen. The window hides, because a panel shown with no strip reserved sits topmost over the
    // windows the shell has let back under it (as ScreenStrip.KeepStrip hides after a refusal). Left `docked`, so the
    // guard tries again on its own clock (Held is false with nothing granted).
    Result Refuse(string why)
    {
        granted = null;
        grantedStrip.OnNext(Maybe<WindowRect>.None);
        clearedFor = null;
        if (window.IsVisible) window.Hide();
        Say(() => $"{Name}: dock refused: {why}");
        TraceGeometry();
        return Result.Failure(why);
    }

    // Gives the strip back (ABM_REMOVE), then hides the window: in that order, so a window is never left gone with its
    // strip still reserved. The window stays alive and docks again on the next Show or notice.
    void GiveBack(string why)
    {
        Undock();
        docked = false;
        granted = null;
        grantedStrip.OnNext(Maybe<WindowRect>.None);
        clearedFor = null;
        awaitingBar = false;
        // Forgotten with the registration the shell said it to; the next show looks again (ShowOnTop).
        fullScreenOpen = false;
        fullScreenFound = false;
        if (window.IsVisible) window.Hide();
        Say(() => $"{Name}: strip given back ({why})");
        TraceGeometry();
    }

    // Windows' invisible resize border, in DIPs: a restored window flush against the panel reaches this far under it
    // without anything of it being covered (7 px at 100% on Windows 11), so TasksPanelClear leaves such a window alone.
    const double InvisibleBorderDips = 8;

    // THE WINDOWS UNDER A STRIP THE PANEL HAS JUST TAKEN (task cafaae24, "tasks should reclaim space from other windows").
    // The shell resizes maximized windows to the new work area, but a restored window stays where it was with its edge
    // under the panel: Petre's screenshot showed a terminal's lines cut off by it. So each such window is moved off the
    // strip, sideways and size kept where there is room, narrowed where there is not (TasksPanelClear has the rule).
    //
    // ONCE PER STRIP TAKEN, like ScreenStrips.ClearUnder: when the panel comes on screen, moves to another screen or edge,
    // or grows. A re-dock onto a strip no bigger than the one last cleared (the bar's guard, the shell's re-ask, a
    // narrower width) moves nothing, because a window under the panel by then was put there by hand, and moving it back
    // every time would fight the person dragging it. Each move, and each window that would not move (an elevated
    // process, a handle that died), is traced, so "why did my window jump" has its answer in the log.
    void ClearUnder(PanelPlacement at, WindowRect strip, double scale)
    {
        // A strip the shell placed partly off its screen is not cleared for, and not remembered as cleared either, so the
        // correct strip that follows still clears (TasksPanelClear, task d5bcab67).
        if (!TasksPanelClear.StripOnScreen(at.Screen, strip))
        {
            Say(() => $"{Name}: strip {Format(strip)} is not inside its screen {Format(at.Screen)}, nothing moved off it");
            return;
        }
        if (clearedFor is { } last && Contains(last, strip)) return;
        clearedFor = strip;
        var work = WorkAreaOf(at.Screen);
        var tolerance = (int)Math.Ceiling(InvisibleBorderDips * scale);
        RestoredWindows()
            .SelectMany(w => TasksPanelClear.Clear(w.Rect, at.Edge, at.Screen, strip, work, tolerance) is { } to
                ? [(w.Window, From: w.Rect, To: to)]
                : Array.Empty<(WindowHandle Window, WindowRect From, WindowRect To)>())
            .ToList()
            .ForEach(move => Nudge(move.Window, move.To)
                .Tap(() => Say(() => $"{Name}: moved {move.Window.Value:X} from {Format(move.From)} to {Format(move.To)}, off the strip"))
                .TapError(error => Say(() => $"{Name}: could not move {move.Window.Value:X} off the strip: {error}")));
    }

    static bool Contains(WindowRect outer, WindowRect inner) =>
        inner.Left >= outer.Left && inner.Right <= outer.Right && inner.Top >= outer.Top && inner.Bottom <= outer.Bottom;

    void SetWanted(bool value)
    {
        if (wanted == value) return;
        wanted = value;
        shown.OnNext(value);
    }

    // Whether the shell holds the strip: false with nothing granted, or when the work area reaches under the granted
    // strip (StripHeld's rule, for the panel's edge); null when the screen cannot be read, for no verdict.
    bool? Held(PanelPlacement at)
    {
        if (granted is not { } g) return false;
        var work = WorkAreaOf(at.Screen);
        if (work.Width <= 0 || work.Height <= 0) return null;
        return at.Edge == PanelEdge.Left ? work.Left >= g.Right : work.Right <= g.Left;
    }

    // Moves the window, in physical pixels, exactly onto the granted rectangle, the way ScreenStrip.PlaceAt does and
    // for its reason: first onto the screen's scale (ScaleHop), so Windows' rescale on arrival does not resize it, then
    // the final rectangle. Pixels, never Left/Top/Width/Height, which are DIPs at the WINDOW's scale.
    void PlaceAt(WindowRect rect, WindowRect screen, double scale)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        if (NativeMethods.GetWindowRect(hwnd, out var now)
            && ScaleHop.Target(rect.Left / scale, rect.Top / scale, now.Right - now.Left, now.Bottom - now.Top,
                (int)NativeMethods.GetDpiForWindow(hwnd),
                new MiddleDrag.Screen(screen.Left, screen.Top, screen.Right, screen.Bottom, (int)Math.Round(scale * 96))) is { } hop)
            NativeMethods.SetWindowPos(hwnd, 0, hop.Left, hop.Top, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

        NativeMethods.SetWindowPos(hwnd, 0, rect.Left, rect.Top, rect.Width, rect.Height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    // One event line, built only when tracing is on.
    void Say(Func<string> line)
    {
        if (Tracing()) Trace(line());
    }

    // The granted rectangle and the bar's edge, written only when it differs from the last one written, so the log stays
    // readable with tracing on all day. Two app bars in a fixed order is the state that needs this line when it goes
    // wrong (spec "Instrumentation").
    void TraceGeometry()
    {
        if (!Tracing()) return;
        var line = $"{Name} geometry: granted {(granted is { } g ? Format(g) : "nothing")}"
                   + $"{(placement is { } at ? $" on the {at.Edge} edge of {Format(at.Screen)}" : "")}, bar {barEdge ?? "gone"}";
        if (line == lastGeometry) return;
        lastGeometry = line;
        Trace(line);
    }

    static string Format(WindowRect r) => $"{r.Left},{r.Top} to {r.Right},{r.Bottom} ({r.Width}x{r.Height})";

    // The app bar on the panel's window, made on the first real dock. Its one notice callback carries two different
    // events, told apart by Registered: AppBar.Hook clears Registered BEFORE it reports TaskbarCreated, and reports
    // ABN_POSCHANGED only while registered. So a notice with Registered false is Explorer restarting, which the panel
    // must not answer by itself (OnExplorerRestarted), and one with Registered true is a plain re-ask (OnShellMoved).
    AppBar OwnAppBar() =>
        appBar ??= new AppBar(new WindowInteropHelper(window).EnsureHandle(),
            onPositionChanged: () =>
            {
                if (appBar?.Registered == true) OnShellMoved();
                else OnExplorerRestarted();
            },
            onFullScreen: StepAside);

    static WindowRect WindowRectOf(AppBar.Rect r) => new(r.L, r.T, r.R, r.B);

    // The screen with exactly this rectangle and its work area, or null when Windows has none right now. Found from the
    // screen's centre with "no monitor" as the fallback, then the rectangle compared: the nearest-screen answer is the
    // one that once moved the docked bar to the primary (ScreenStrip.OwnMonitor has the same rule and the story).
    static (nint Handle, NativeMethods.RECT Work)? MonitorOf(WindowRect screen)
    {
        var monitor = NativeMethods.MonitorFromPoint(
            new NativeMethods.POINT { X = screen.Left + screen.Width / 2, Y = screen.Top + screen.Height / 2 }, MonitorDefaultToNull);
        if (monitor == 0) return null;
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        return NativeMethods.GetMonitorInfo(monitor, ref info)
               && (info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom) == (screen.Left, screen.Top, screen.Right, screen.Bottom)
            ? (monitor, info.rcWork)
            : null;
    }

    static double ScaleOfScreen(WindowRect screen) =>
        MonitorOf(screen) is { } own && NativeMethods.GetDpiForMonitor(own.Handle, NativeMethods.MDT_EFFECTIVE_DPI, out var dpi, out _) == 0 && dpi > 0
            ? dpi / 96.0
            : double.NaN;

    static WindowRect WorkAreaOfScreen(WindowRect screen) =>
        MonitorOf(screen) is { } own
            ? new WindowRect(own.Work.Left, own.Work.Top, own.Work.Right, own.Work.Bottom)
            : new WindowRect(0, 0, 0, 0);
}
