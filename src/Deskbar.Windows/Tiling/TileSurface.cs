using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using Deskbar.Windows.Monitoring;
using Microsoft.Win32;

namespace Deskbar.Windows.Tiling;

using static NativeMethods;

// The Windows half of tiling: what the windows are like, where they are, moving them, and hearing them move.
// Every decision about WHEN and WHERE lives in the Tiler (Deskbar.Core.Tiling); this class answers questions
// and does what it is told. See ITileSurface for what each member promises.
//
// Threading: construct it, call Watch and subscribe to ScreensChanged on the UI thread. The LOCATIONCHANGE
// hook is out of context, so Windows delivers its callbacks through the message queue of the thread that
// installed it, and the debounce timers run on the dispatcher captured at construction; both have to be the
// UI thread for Settled to arrive where the Tiler expects it.
//
// All geometry is physical pixels. The app is per-monitor DPI aware, so GetWindowRect, the DWM frame bounds and
// the monitors' work areas all agree without any conversion here.
public sealed class TileSurface : ITileSurface, IDisposable
{
    // The quiet interval before a watched window counts as settled. Long enough to swallow the stream of
    // LOCATIONCHANGE events a drag or an animated maximize produces, short enough that the grid answers a drop
    // before the user has looked away.
    static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(150);

    // How many movability answers to hold before the dead ones are swept out (see Movable).
    const int MovableCacheSweepAt = 256;

    readonly Func<WindowHandle, bool> isOurs;
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    readonly Subject<WindowHandle> settled = new();

    // CRITICAL, as in WindowMonitor: the hook delegate lives in a field. A delegate the GC collects while the
    // hook is installed leaves user32 calling freed memory, which takes the process down.
    readonly WinEventProc callback;
    nint hook;

    // The watched windows, a COPY of what Watch was given (the Tiler may reuse or change its own set).
    IReadOnlySet<WindowHandle> watched = new HashSet<WindowHandle>();

    // One restartable timer per watched window that has moved and not yet settled.
    readonly Dictionary<WindowHandle, DispatcherTimer> quiet = [];

    // The windows whose current (or last settled) change had a mouse button down at one of its location
    // changes: the "by hand" half of the resize test (ITileSurface.ByHand). Remembered from the MOVES, because
    // a drag ends with the button released, so at the quiet tick the button is always up. Cleared when the
    // window's NEXT change starts (its first location change with no timer pending), never when Settled is
    // raised: the Tiler asks ByHand while it handles that Settled, and the answer must still be there.
    readonly HashSet<WindowHandle> byHand = [];

    // The answer to "does this window accept SetWindowPos from us", per hwnd, for the window's life. CanTile
    // is asked of every known window on each structural event, and the probe is a SetWindowPos, which sends
    // the window messages and waits for its thread to answer; the answer cannot change (a window does not
    // become elevated or stop being elevated), so it is asked once. The cheap style bits are NOT cached: an
    // app can change those at any time, and reading them is a few user32 calls.
    readonly Dictionary<nint, bool> movable = [];

    // Set by Dispose (final review, item 3). After it, Watch is a no-op, so nothing can put the LOCATIONCHANGE
    // hook back (a Tiler that outlived this surface, a refresh landing during logoff), and Place fails, so
    // nothing is moved during a logoff either.
    bool disposed;

    public TileSurface(Func<WindowHandle, bool> isOurs)
    {
        this.isOurs = isOurs;
        callback = OnLocationChange;
    }

    // Whether a mouse button is down right now, asked before a quiet window is reported as settled. The one
    // seam in this class: a test cannot press a button on the machine running it, so it substitutes this.
    internal Func<bool> ButtonsDown { get; init; } = MouseButtonDown;

    // Whether the LOCATIONCHANGE hook is installed right now. For tests: a hook is the one thing a disposed
    // surface must never put back.
    internal bool IsHooked => hook != 0;

    public IObservable<WindowHandle> Settled => settled.AsObservable();

    // --- While a tile is being dragged (ITileSurface.Moving, Pointer, Preview; Tiler.Drag.cs) ------------------

    // At most one Moving per window per this interval. A drag raises a location change per pixel, and each Moving
    // may place the tiles beside a dragged separation; about 30 a second keeps the neighbours visibly following
    // without asking every app to redraw at the pointer's full rate.
    static readonly TimeSpan MovingEvery = TimeSpan.FromMilliseconds(33);

    readonly Subject<WindowHandle> moving = new();
    readonly Dictionary<WindowHandle, long> lastMoving = [];
    readonly TilePreviewOverlay preview = new();

    public IObservable<WindowHandle> Moving => moving.AsObservable();

    // Physical pixels: the app is per-monitor DPI aware (Deskbar.App's manifest), so GetCursorPos is not scaled.
    public Maybe<(int X, int Y)> Pointer() =>
        GetCursorPos(out var point) ? (point.X, point.Y) : Maybe<(int X, int Y)>.None;

    // Physical pixels for the same reason as Pointer. A refusal (the secure desktop is up) leaves the pointer where it
    // is, which is all there is to do about it.
    public void MovePointer(int x, int y)
    {
        if (!ButtonsDown()) SetCursorPos(x, y);
    }

    public void Preview(IReadOnlyList<TilePreview> tiles)
    {
        if (disposed) return;
        preview.Show(tiles);
    }

    // Raised from Restart, only while a button is down, throttled per window.
    void RaiseMoving(WindowHandle window)
    {
        var now = Environment.TickCount64;
        if (lastMoving.TryGetValue(window, out var at) && now - at < MovingEvery.TotalMilliseconds) return;
        lastMoving[window] = now;
        moving.OnNext(window);
    }

    // A screen plugged in or out or rearranged (DisplaySettingsChanged), or a work area changed without the
    // display settings changing at all: the taskbar moved, resized or auto-hid, an app bar docked
    // (WM_SETTINGCHANGE with SPI_SETWORKAREA). Both only say "something changed"; the Tiler asks Screens()
    // again for what.
    public IObservable<Unit> ScreensChanged => DisplaySettingsChanged().Merge(WorkAreaChanged());

    // --- Screens ---------------------------------------------------------------------------------------------

    // Numbered by ScreenLayout.MonitorNumbers, the same method the bar's monitor badges come from, so "screen 2"
    // means one screen to the bar and to the grid (controller ruling: one numbering, not a copy of it).
    public IReadOnlyList<TileScreen> Screens() =>
        ScreenLayout.MonitorNumbers().Numbers
            .Select(m => (Number: m.Value, Areas: AreasOf(m.Key), Dpi: DpiOf(m.Key)))
            .Where(m => m.Areas.HasValue)
            .Select(m => new TileScreen(m.Number, m.Areas.Value.Work, m.Dpi, m.Areas.Value.Bounds))
            .OrderBy(s => s.Number)
            .ToList();

    // MONITOR_DEFAULTTONEAREST, as ScreenLayout does: a window dragged mostly off screen still belongs to the
    // screen nearest it. 0 only if that monitor is not among the numbered ones, which would mean the monitors
    // changed between the two calls; 0 is no display number, so the Tiler treats it as no known screen until
    // ScreensChanged has it ask again.
    public int ScreenOf(WindowHandle window) =>
        ScreenLayout.MonitorNumbers().Numbers.TryGetValue(
            MonitorFromWindow(window.Value, MONITOR_DEFAULTTONEAREST), out var number) ? number : 0;

    // The work area and the whole monitor (TileScreen.Bounds, what tile sizes are kept by) from ONE
    // GetMonitorInfo, so the two always describe the same monitor at the same moment and the bounds contain the
    // work area.
    static Maybe<(WindowRect Work, WindowRect Bounds)> AreasOf(nint monitor)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        return GetMonitorInfo(monitor, ref info)
            ? (RectOf(info.rcWork), RectOf(info.rcMonitor))
            : Maybe<(WindowRect, WindowRect)>.None;
    }

    static WindowRect RectOf(RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);

    // The monitor's effective DPI, which is what scales the gap. 96 (100%) if Windows will not say, which only
    // makes the gap the unscaled default rather than failing the screen.
    static int DpiOf(nint monitor) =>
        GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpi, out _) == 0 ? (int)dpi : 96;

    // --- Which windows tile ------------------------------------------------------------------------------------

    // Cheapest questions first, the probe last and cached (see `movable`). Decided by the window's own styles,
    // never by a rule file (spec, "Which windows tile").
    public bool CanTile(WindowHandle window) =>
        IsWindow(window.Value)
        && !isOurs(window)
        // An owned window is a dialog, a palette or a find bar: it belongs with its owner, not in a slot.
        && GetWindow(window.Value, GW_OWNER) == 0
        // A tool window is not on the taskbar or in Alt+Tab either; Windows itself does not count it as an app.
        && ((long)GetWindowLongPtr(window.Value, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) == 0
        // No resizable border, no slot: a fixed-size window would sit in its tile with a hole around it.
        && ((long)GetWindowLongPtr(window.Value, GWL_STYLE) & WS_THICKFRAME) != 0
        && Movable(window);

    // A zero-size, zero-move SetWindowPos changes nothing, but an elevated window refuses it from a process that
    // is not elevated (UIPI), which is exactly the window the grid could never place.
    bool Movable(WindowHandle window)
    {
        if (movable.TryGetValue(window.Value, out var known)) return known;

        // A hung window is not probed and not cached: the probe would freeze our UI thread with it, and "hung"
        // is a state that ends, so caching "no" would keep a window out of the grid for its whole life. CLAUDE.md:
        // never cache a lookup failure that can succeed later.
        if (IsHungAppWindow(window.Value)) return false;

        // Swept rather than evicted by age: an hwnd stays valid for its window's life, and the dead ones are the
        // only entries that can never be asked about again.
        if (movable.Count > MovableCacheSweepAt)
            movable.Keys.Where(h => !IsWindow(h)).ToList().ForEach(h => movable.Remove(h));

        return movable[window.Value] = SetWindowPos(window.Value, 0, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    public bool IsMaximized(WindowHandle window) => IsZoomed(window.Value);
    public bool IsMinimized(WindowHandle window) => IsIconic(window.Value);

    // A window has a quiet timer from its first LOCATIONCHANGE until it settles (OnQuiet) or stops being watched
    // (Forget), and the timer keeps running while a button is down. So "has a timer" is exactly "moved within
    // the last quiet interval, or held by a button": the window the Tiler must not place (ITileSurface).
    public bool IsSettling(WindowHandle window) => quiet.ContainsKey(window);

    // See `byHand`: set from the moves of the change, so it still answers after the button came up for the drop.
    public bool ByHand(WindowHandle window) => byHand.Contains(window);

    // --- Where windows are, and moving them ---------------------------------------------------------------------

    // None for a window that has gone, and for a MINIMIZED one: its rectangles are the iconic ones, off at
    // -32000,-32000 (#107), and there is no visible frame to report. A maximized window answers with the frame
    // it is maximized to, which is where it visibly is.
    public Maybe<WindowRect> VisibleFrameOf(WindowHandle window) =>
        !IsWindow(window.Value) || IsIconic(window.Value)
            ? Maybe<WindowRect>.None
            : FrameOf(window.Value);

    // DWM's extended frame bounds, or the window rectangle if DWM will not answer for this window (then the
    // window has no invisible border DWM knows of, and the two are the same thing as far as placing goes).
    static Maybe<WindowRect> FrameOf(nint hwnd) =>
        DwmGetWindowAttributeRect(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var frame, Marshal.SizeOf<RECT>()) == 0
            ? new WindowRect(frame.Left, frame.Top, frame.Right, frame.Bottom)
            : WindowRectOf(hwnd);

    static Maybe<WindowRect> WindowRectOf(nint hwnd) =>
        GetWindowRect(hwnd, out var r) ? new WindowRect(r.Left, r.Top, r.Right, r.Bottom) : Maybe<WindowRect>.None;

    // SYNCHRONOUS, and that is load-bearing: the Tiler reads VisibleFrameOf the moment this returns and keeps
    // it as the window's accepted frame, which is its guard against moving a window in a loop. So plain
    // SetWindowPos, never SWP_ASYNCWINDOWPOS and never a deferred placement.
    //
    // SWP_NOZORDER | SWP_NOACTIVATE: a re-tile never raises a tile over a maximized window and never takes focus.
    public Result Place(WindowHandle window, WindowRect visibleFrame)
    {
        if (disposed) return Result.Failure("tiling has stopped.");
        if (!IsWindow(window.Value)) return Result.Failure("that window has gone.");
        // The Tiler never asks this of a maximized or minimized window; refused anyway, because SetWindowPos on
        // one writes a rectangle that a restore then throws away.
        if (IsZoomed(window.Value) || IsIconic(window.Value)) return Result.Failure("that window is maximized or minimized.");
        // SetWindowPos waits for the window's thread to answer; a hung one would freeze ours with it.
        if (IsHungAppWindow(window.Value)) return Result.Failure("that window is not responding.");

        // Placed twice at most. The border is measured BEFORE the move, at the DPI of the screen the window is
        // on now; a window moved onto a screen at another scale comes out with a different border (and a
        // per-monitor aware app may resize itself as it crosses), so its frame misses the slot by a few pixels.
        // A second pass, measured where it now is, puts it right. A window that still misses after that is
        // insisting on its own size, which the Tiler sees in its read-back and handles.
        return PlaceOnce(window.Value, visibleFrame)
            .Tap(() =>
            {
                if (FrameOf(window.Value).GetValueOrDefault() != visibleFrame) PlaceOnce(window.Value, visibleFrame);
            });
    }

    static Result PlaceOnce(nint hwnd, WindowRect wanted)
    {
        if (!WindowRectOf(hwnd).TryGetValue(out var outerNow) || !FrameOf(hwnd).TryGetValue(out var visibleNow))
            return Result.Failure("Windows would not report that window's rectangle.");

        var outer = FrameCompensation.Outer(wanted, outerNow, visibleNow);
        // A dead handle or an elevated window: ordinary, and the Tiler carries on with the rest.
        return SetWindowPos(hwnd, 0, outer.Left, outer.Top, outer.Width, outer.Height, SWP_NOZORDER | SWP_NOACTIVATE)
            ? Result.Success()
            : Result.Failure("Windows would not move that window.");
    }

    // Un-maximizes a window when tiling is turned on over it. ShowWindowAsync, never ShowWindow: the window belongs
    // to another process, and a synchronous call would wait on that process's thread (CLAUDE.md, "ShowWindowAsync
    // is asynchronous"). The Tiler expects exactly that: the window is still maximized when this returns, and its
    // Settled, once it has restored, is what puts it into its slot.
    public void Restore(WindowHandle window) => _ = ShowWindowAsync(window.Value, SW_RESTORE);

    // Windows 11's rounded corners, asked for once as a window joins a grid. Windows 10 has no such attribute and
    // answers with an error, which is ignored: square corners there are simply what Windows 10 looks like.
    // Each window placed directly behind `front` (hWndInsertAfter = front), SWP_NOACTIVATE so focus stays where the
    // user put it, and no move or size. Done in reverse so the list's first window ends up nearest the front.
    // A refusal (an elevated window, one that just closed) is ordinary and skipped.
    public void RaiseBehind(WindowHandle front, IReadOnlyList<WindowHandle> windows)
    {
        if (disposed) return;
        windows.Reverse().ToList().ForEach(w =>
            SetWindowPos(w.Value, front.Value, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE));
    }

    public void RoundCorners(WindowHandle window)
    {
        var preference = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(window.Value, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
    }

    // --- Hearing windows move ----------------------------------------------------------------------------------

    // One LOCATIONCHANGE hook, present only while the set is not empty. That is how tiling costs nothing while
    // the desktop being looked at is not tiled: the Tiler passes an empty set and the
    // hook goes away (spec, "Keeping it tidy").
    public void Watch(IReadOnlySet<WindowHandle> windows)
    {
        // Disposed: the hook is gone for good (see `disposed`).
        if (disposed) return;

        // A copy, never the caller's set: the Tiler may reuse or change the one it passed.
        watched = windows.ToHashSet();

        // A window no longer watched has no business settling: its pending timer is dropped, and its remembered
        // hand with it (nobody will ask, and the set must not grow with every window that ever tiled).
        quiet.Keys.Where(w => !watched.Contains(w)).ToList().ForEach(Forget);
        byHand.RemoveWhere(w => !watched.Contains(w));
        lastMoving.Keys.Where(w => !watched.Contains(w)).ToList().ForEach(w => lastMoving.Remove(w));

        if (watched.Count > 0 && hook == 0)
            // Fails only if Windows is out of resources; then nothing settles until the next Watch tries again.
            hook = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, 0, callback, 0, 0,
                WINEVENT_OUTOFCONTEXT);
        else if (watched.Count == 0 && hook != 0)
            Unhook();
    }

    void OnLocationChange(nint hookHandle, uint @event, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // FIRST LINE, and it has to be: this hook fires for every move of every object on the machine (every
        // window, the caret on each keystroke, the cursor), continuously through any drag, and it runs on the
        // UI thread. Anything that is not a watched window's own event leaves here, before any allocation or
        // any further call.
        if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || !watched.Contains(new WindowHandle(hwnd))) return;

        // No managed exception may escape a native callback: it would unwind through user32's frames and take
        // the process down (WindowMonitor's invariant). Losing one restart is harmless; the next event restarts it.
        try
        {
            Restart(new WindowHandle(hwnd));
        }
        catch (Exception)
        {
        }
    }

    // Each move restarts the window's quiet timer, so it fires only once the window has been still for Quiet.
    // Runs only for watched windows (the callback's filter has already turned everything else away), so the
    // button check below is two GetAsyncKeyState calls per move of a tiled window, nothing per other window.
    void Restart(WindowHandle window)
    {
        if (!quiet.TryGetValue(window, out var timer))
        {
            // No timer pending: this move STARTS a new change, so the hand of the previous one (already settled
            // and already handled by the Tiler) no longer applies. A put-back after a drag is not a second drag.
            byHand.Remove(window);
            timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = Quiet };
            timer.Tick += (_, _) => OnQuiet(window, timer);
            quiet[window] = timer;
        }
        // A button down at ANY move of the change makes the whole change by hand. Asked here, while the drag is
        // still going on, because by the quiet tick the button that did it has been released. Either button,
        // so AltSnap's right-drag resize counts.
        if (ButtonsDown())
        {
            byHand.Add(window);
            // The drag is still going on: the Tiler moves the tiles beside a separation, or previews a move.
            RaiseMoving(window);
        }
        timer.Stop();
        timer.Start();
    }

    // Quiet for the interval. Still not settled while a mouse button is down: a slow drag that pauses mid-way
    // is not a drop, and acting on it would yank the window out from under the pointer. The timer runs again
    // instead and the question is asked after another interval.
    void OnQuiet(WindowHandle window, DispatcherTimer timer)
    {
        timer.Stop();
        if (ButtonsDown())
        {
            timer.Start();
            return;
        }
        Forget(window);
        // A window that closed while it was settling has nothing left to say.
        if (IsWindow(window.Value)) settled.OnNext(window);
    }

    void Forget(WindowHandle window)
    {
        if (!quiet.Remove(window, out var timer)) return;
        timer.Stop();
    }

    // Both buttons, because either can hold a drag (and GetAsyncKeyState reads the physical buttons, so swapped
    // buttons are covered by asking both).
    //
    // AND ALT. Petre: "when i dragged with alt drag, it behaved differently". AltSnap (his settings, measured in
    // %APPDATA%\AltSnap\AltSnap.ini: Hotkeys=A4 A5, the left and right Alt keys; LMB=Move, RMB=Resize) takes the
    // click with a low-level mouse hook and swallows it, and a swallowed click never reaches the async key state.
    // So during an Alt-drag no button read as down: the drag settled at every pause, was put back mid-drag three
    // times, and the backstop then gave up on the window ("put back 3 times in 2s" in the trace). Alt held is what
    // is left of an Alt-drag that the surface can see, so it counts as a drag in progress, like a button.
    static bool MouseButtonDown() =>
        (GetAsyncKeyState(VK_LBUTTON) & KeyDownBit) != 0 || (GetAsyncKeyState(VK_RBUTTON) & KeyDownBit) != 0
        || (GetAsyncKeyState(VK_LMENU) & KeyDownBit) != 0 || (GetAsyncKeyState(VK_RMENU) & KeyDownBit) != 0;

    const int VK_LMENU = 0xA4, VK_RMENU = 0xA5;

    void Unhook()
    {
        UnhookWinEvent(hook);
        hook = 0;
    }

    // --- Screens changing ----------------------------------------------------------------------------------------

    // SystemEvents raises on its own thread, not ours, so each event is posted to the UI thread's dispatcher:
    // the Tiler's entry points all run there. SystemEvents' event is STATIC, so the handler is removed when the
    // subscription ends or it would outlive this class.
    IObservable<Unit> DisplaySettingsChanged() =>
        Observable.FromEventPattern<EventHandler, EventArgs>(
                h => SystemEvents.DisplaySettingsChanged += h,
                h => SystemEvents.DisplaySettingsChanged -= h)
            .Select(_ => Unit.Default)
            .ObserveOn(new DispatcherSynchronizationContext(dispatcher));

    // WM_SETTINGCHANGE is broadcast to top-level windows only, so this listens through a window of its own: a
    // 0x0 one that is never shown, as ShellHookAttentionMonitor's is. Not a message-only window (HWND_MESSAGE),
    // which broadcasts never reach. It exists only while someone is subscribed, and on the subscribing thread,
    // which has to be the UI thread (it needs a message loop).
    // REFUSED, task c1e6c1ae: the listener is a window, and on 2026-11-25, with the desktop heap full, Windows would not
    // make it. The Win32Exception went to the Tiler's subscriber as OnError, which has no error handler, so Rx rethrew it
    // on the dispatcher and the app died (RefusedWindow has the event log). Now a refused listener is asked for again
    // after RetryListener, on the thread that subscribed (the UI thread, see the class header; an HwndSource belongs to
    // the thread that makes it), and the work area goes unwatched in between. Display changes keep arriving through
    // DisplaySettingsChanged meanwhile. Only a refusal the app can live through is retried; anything else still fails
    // the subscription as before.
    static IObservable<Unit> WorkAreaChanged() =>
        Observable.Defer(() => SynchronizationContext.Current is { } ui
            ? RetriedWhenRefused(WorkAreaListener(), RetryListener, new SynchronizationContextScheduler(ui), Diagnostics.RefusedWindow.Survivable)
            // No context to come back to (never the case on the UI thread): as it always was.
            : WorkAreaListener());

    // How long a refused work-area listener waits before it is asked for again.
    static readonly TimeSpan RetryListener = TimeSpan.FromSeconds(30);

    // `source` subscribed to again `wait` after each refusal the app can live through, on `retryOn`; any other error
    // passes through. The wait's timer completes, and Repeat subscribes again; `source` itself never completes (a
    // listener runs until disposed), so nothing repeats except after a refusal. Internal for the tests, which drive it
    // on a TestScheduler (TileSurfaceRefusedListenerTests).
    internal static IObservable<T> RetriedWhenRefused<T>(IObservable<T> source, TimeSpan wait, IScheduler retryOn, Func<Exception, bool> survivable) =>
        source
            .Catch((System.ComponentModel.Win32Exception refused) => survivable(refused)
                ? Observable.Timer(wait, retryOn).SelectMany(_ => Observable.Empty<T>())
                : Observable.Throw<T>(refused))
            .Repeat();

    static IObservable<Unit> WorkAreaListener() =>
        Observable.Create<Unit>(observer =>
        {
            var listener = new HwndSource(new HwndSourceParameters("Deskbar tiling work-area listener")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0, // not WS_VISIBLE: created, never shown
            });

            nint OnMessage(nint hwnd, int msg, nint wparam, nint lparam, ref bool handled)
            {
                if (msg == WM_SETTINGCHANGE && wparam == SPI_SETWORKAREA) observer.OnNext(Unit.Default);
                return 0;
            }

            listener.AddHook(OnMessage);
            return Disposable.Create(() =>
            {
                listener.RemoveHook(OnMessage);
                listener.Dispose();
            });
        });

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        watched = new HashSet<WindowHandle>();
        if (hook != 0) Unhook();
        quiet.Values.ToList().ForEach(t => t.Stop());
        quiet.Clear();
        byHand.Clear();
        lastMoving.Clear();
        preview.Dispose();
        settled.OnCompleted();
        moving.OnCompleted();
    }
}
