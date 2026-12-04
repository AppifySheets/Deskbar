using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;

namespace Deskbar.Windows.Monitoring;

using static NativeMethods;

// Petre: "sort icons in workspaces by monitors, first icons from monitor1, then monitor2, etc.
// and i want to have the monitor number on the icon", plus "can you also identify which window
// is minimized, vs not? or which one is on top?"
//
// All three facts come from one sweep. Cheap next to what an overview build already costs: this
// is user32 calls only, while WindowsByWorkspace makes a DesktopOf COM call per window.
public sealed class ScreenLayout : IScreenLayout
{
    public ScreenFacts Snapshot()
    {
        var (numbers, primary, placement, workAreas) = MonitorNumbers();

        // EnumWindows hands back windows FRONT TO BACK, so the index in this list is the
        // z-order outright -- no extra call needed. (Enumerate() filters to taskbar candidates
        // but preserves the order it walked them in.)
        var zOrder = TopLevelWindows.Enumerate()
            .Select((hwnd, index) => (hwnd, index))
            .ToDictionary(x => new WindowHandle(x.hwnd), x => x.index);

        var monitorOf = new Dictionary<WindowHandle, int>();
        var minimized = new HashSet<WindowHandle>();

        zOrder.Keys.ToList().ForEach(window =>
        {
            // MONITOR_DEFAULTTONEAREST rather than DEFAULTTONULL: a window dragged mostly off
            // screen still belongs SOMEWHERE, and "nearest" is the same answer Windows itself
            // uses when it has to pick.
            var handle = MonitorFromWindow(window.Value, MONITOR_DEFAULTTONEAREST);
            if (numbers.TryGetValue(handle, out var number)) monitorOf[window] = number;
            if (IsIconic(window.Value)) minimized.Add(window);
        });

        return new ScreenFacts(monitorOf, minimized, zOrder, primary, placement, workAreas);
    }

    // #89. Physical pixels, not DIPs: this is what SetWindowPos speaks, and MonitorMove does its
    // arithmetic in the same units as the monitor bounds that came out of GetMonitorInfoEx above, so
    // nothing here converts anything. The app is per-monitor-DPI-aware, which is what makes that
    // true across screens at different scales.
    //
    // A MINIMIZED window answers with its RESTORE rectangle instead, and that is #107: GetWindowRect on
    // a minimized window reports the iconic rectangle, off at -32000,-32000, so every calculation built
    // on it is nonsense. The trace said so in one line: `asked 0,0 237x39, now -32000,-32000`. Where a
    // minimized window "is" can only sensibly mean where it will come back, which is what rcNormalPosition
    // holds -- and it is the same answer MonitorFromWindow gives, so the bar's grouping and this agree.
    public Maybe<WindowRect> RectOf(WindowHandle window) =>
        IsIconic(window.Value)
            ? RestoreRectOf(window)
            : GetWindowRect(window.Value, out var rect)
                ? new WindowRect(rect.Left, rect.Top, rect.Right, rect.Bottom)
                : Maybe<WindowRect>.None;

    // rcNormalPosition, converted out of workspace coordinates into the screen coordinates every other
    // rectangle in this codebase is in.
    static Maybe<WindowRect> RestoreRectOf(WindowHandle window)
    {
        var placement = new WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(window.Value, ref placement)) return Maybe<WindowRect>.None;

        var (dx, dy) = WorkspaceOffset();
        var rect = placement.rcNormalPosition;
        return new WindowRect(rect.Left + dx, rect.Top + dy, rect.Right + dx, rect.Bottom + dy);
    }

    // What separates workspace coordinates from screen coordinates: the primary monitor's work-area
    // origin. Zero with the taskbar at the bottom, which is why ignoring this works on most machines and
    // is still wrong -- a taskbar at the top or left would land every restored window off by its height.
    //
    // Point (0,0) IS the primary monitor's origin by definition, so no search is needed to find it.
    static (int X, int Y) WorkspaceOffset()
    {
        var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        var primary = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTONEAREST);
        return GetMonitorInfo(primary, ref info) ? (info.rcWork.Left, info.rcWork.Top) : (0, 0);
    }

    public Result MoveTo(WindowHandle window, WindowRect rect, bool mayChangeShowState)
    {
        // A maximized window has to come down first. Its rectangle is the monitor's while it is
        // maximized, so SetWindowPos on it is accepted and then ignored, and the window snaps back to
        // the old monitor the moment anything restores it. Restore, move, maximize again: it ends up
        // maximized on the new screen, which is what the gesture asked for.
        //
        // AND THE RESTORE HAS TO HAVE HAPPENED before the move, which is what this got wrong when #89
        // shipped. ShowWindowAsync POSTS the request to the window's own thread and returns
        // immediately, so SetWindowPos ran while the window was still maximized, was ignored, and the
        // re-maximize put it back exactly where it started. Petre: "i drag the vscode window in ec
        // workspace to the left and it does nothing", and the trace showed the rectangle unchanged:
        //
        //   monitor move did not take: 20D06 screen 2->1, asked -3747,229 3747x2160, now 787,405
        //
        // So it is waited for. Still ShowWindowAsync rather than ShowWindow, because a synchronous
        // call into a hung window's thread would freeze the bar with it: this way a window that never
        // comes down costs a bounded wait and the move is simply reported as not taken, and the
        // caller's retry picks it up.
        // A MINIMIZED window is moved by writing its RESTORE rectangle and nothing else (#107). It stays
        // minimized: the drag said which screen it belongs on, not that it should come back up, and
        // restoring it would be a state change nobody asked for. SetWindowPos cannot do this job at all --
        // it writes the iconic position, which nothing reads.
        //
        // Also the one monitor move that is safe on another desktop whatever `mayChangeShowState` says,
        // since it changes no show state: showCmd is written back exactly as it was read.
        if (IsIconic(window.Value))
            return MoveRestoreRect(window, rect);

        var maximized = IsZoomed(window.Value) && mayChangeShowState;
        if (maximized)
        {
            ShowWindowAsync(window.Value, SW_RESTORE);
            if (!WaitUntil(() => !IsZoomed(window.Value)))
                return Result.Failure("that window would not come out of maximized state.");
        }

        // RAISED to the front of the stack, not left where it was. Petre: "when moving, move it to the
        // topmost window, not background." He is right, and the first version had this backwards: a
        // window you have just deliberately sent to another screen is a window you want to look at, and
        // one that arrives underneath whatever was already there looks like nothing happened -- the same
        // failure as the move not being visible at all.
        //
        // SWP_NOACTIVATE stays, so it comes to the front WITHOUT taking focus. Raising and activating
        // are different things: this runs from a drop with the pointer over the bar, and on a deferred
        // move it runs as you arrive at a workspace, where the app has already decided which window
        // focus belongs to (RestoreLastActive). Stealing it here would fight that.
        var moved = SetWindowPos(window.Value, HWND_TOP, rect.Left, rect.Top, rect.Width, rect.Height,
            SWP_NOACTIVATE);

        // Waited for as well, and for the reverse of the reason above: the caller VERIFIES the move by
        // reading the rectangle back, and a maximize still in flight would have it read the restored
        // rectangle and conclude the move had not taken. Which screen it maximizes on follows the
        // rectangle it was in, so the order here is the whole trick.
        if (maximized)
        {
            ShowWindowAsync(window.Value, SW_MAXIMIZE);
            WaitUntil(() => IsZoomed(window.Value));
            // Raised again after the maximize, which decides its own z-order: without this a maximized
            // window arrives on the new screen behind whatever was already there.
            SetWindowPos(window.Value, HWND_TOP, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
        }

        // A dead handle, a window belonging to an elevated process, or one that simply refuses to be
        // moved. All the same outcome to the caller, and all ordinary: the bar reports the message and
        // nothing else changes.
        return moved
            ? Result.Success()
            : Result.Failure("Windows would not move that window.");
    }

    // Whether the shell decides this window's size: maximized (IsZoomed) or snapped (IsWindowArranged, which covers
    // Snap layouts, Win+arrow and Win+Shift+Up, and for which IsZoomed is false). Such a window is not "restored" in
    // Microsoft's own sense, and code that moves restored windows must leave it alone: moving a snapped window
    // [0,0,1920,2112] down to [0,48,1920,2160] breaks the snap and puts its bottom under the taskbar (task 9 review).
    public static bool IsShellArranged(WindowHandle window) =>
        IsZoomed(window.Value) || NativeMethods.IsWindowArranged(window.Value);

    // See IScreenLayout.Nudge. SWP_NOZORDER is the whole difference from MoveTo: the window keeps its place in the
    // stack, so a window moved off a new strip's band does not jump in front of the one being worked in (task 9 review).
    // SWP_NOACTIVATE as well, so focus stays where it is.
    public Result Nudge(WindowHandle window, WindowRect rect) =>
        SetWindowPos(window.Value, 0, rect.Left, rect.Top, rect.Width, rect.Height, SWP_NOZORDER | SWP_NOACTIVATE)
            ? Result.Success()
            : Result.Failure("Windows would not move that window.");

    // The minimized case: read the placement, replace rcNormalPosition, write it back. showCmd travels
    // unchanged, so the window is exactly as minimized afterwards as it was before.
    static Result MoveRestoreRect(WindowHandle window, WindowRect rect)
    {
        var placement = new WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(window.Value, ref placement))
            return Result.Failure("Windows would not report that window's placement.");

        var (dx, dy) = WorkspaceOffset();
        placement.rcNormalPosition = new RECT
        {
            Left = rect.Left - dx,
            Top = rect.Top - dy,
            Right = rect.Right - dx,
            Bottom = rect.Bottom - dy,
        };

        return SetWindowPlacement(window.Value, ref placement)
            ? Result.Success()
            : Result.Failure("Windows would not move that window.");
    }

    // A bounded wait for something ANOTHER process's UI thread has to do. 300ms in 15ms steps, which is
    // generous for a window that is answering and short enough not to be noticed on a deliberate drop.
    //
    // False means it never happened, which the caller turns into "not taken" rather than into an error:
    // the move is queued and tried again a second later, so a window that was merely busy still ends up
    // where the drop asked.
    static bool WaitUntil(Func<bool> settled)
    {
        for (var waited = 0; waited < 300; waited += 15)
        {
            if (settled()) return true;
            Thread.Sleep(15);
        }
        return settled();
    }

    // Every connected screen's rectangle (rcMonitor, physical pixels), in display-number order, for the screen strips
    // (Deskbar.App's ScreenStrips): one strip per value. From MonitorNumbers on purpose, the sweep that fills
    // ScreenFacts.MonitorPlacement and so Overview.Screens, because the bar finds a strip's screen number by comparing
    // the strip's rectangle with those values (==). A second enumeration of its own could disagree, by a screen it
    // reads and this one skips (a device name with no number), and a strip whose screen has no number lists nothing
    // and takes no drop. Cheap enough for the 1 s timer: user32 calls only, no window walk.
    public static IReadOnlyList<MonitorBounds> Screens() =>
        MonitorNumbers().Placement.OrderBy(p => p.Key).Select(p => p.Value).ToList();

    // HMONITOR -> the number Windows shows under Display Settings > Identify.
    //
    // Read out of szDevice ("\\.\DISPLAY1", "\\.\DISPLAY2", ...) rather than taken from the
    // enumeration ORDER, which carries no guarantee whatsoever. Measured on Petre's two-monitor
    // setup while designing this: DISPLAY1 sits at x=-3840 (left) and DISPLAY2 at x=0 and is
    // PRIMARY -- so enumeration order and device number happen to agree there, and so does
    // plain left-to-right position. They would NOT agree on a layout whose primary is not
    // leftmost, and this is the reading that still matches what his screen says when he presses
    // Identify.
    // ...and, in the same sweep, WHERE each display sits. The geometry is what orders the icon
    // groups now (see MonitorArrangement): Petre asked for "my left monitor first, my right
    // monitor next... from top left to the right and down", and enumeration order cannot answer
    // that -- his own DISPLAY1 is the LEFT screen while DISPLAY2 is the primary on the right.
    //
    // rcMonitor, not rcWork: the taskbar's cutout has nothing to do with which screen is further
    // left, and rcWork would make two identically-placed screens differ for no reason.
    //
    // Internal so TileSurface numbers screens with THIS method rather than a copy of it: the bar and
    // the tiling grid must agree on which screen is which, and two numberings would drift apart.
    //
    // WorkAreas is rcWork for the same displays, and it is a SEPARATE answer on purpose: Placement is
    // where a screen is, WorkAreas is where a window may be put on it (ScreenFacts.MonitorWorkAreas).
    internal static (Dictionary<nint, int> Numbers, Maybe<int> Primary, Dictionary<int, MonitorBounds> Placement,
        Dictionary<int, MonitorBounds> WorkAreas) MonitorNumbers()
    {
        var numbers = new Dictionary<nint, int>();
        var placement = new Dictionary<int, MonitorBounds>();
        var workAreas = new Dictionary<int, MonitorBounds>();
        var primary = Maybe<int>.None;
        // The delegate is only used for the duration of this call -- unlike the WinEvent hook
        // in WindowMonitor, EnumDisplayMonitors is synchronous, so there is nothing for the GC
        // to collect out from under us.
        EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref RECT _, nint _) =>
        {
            var info = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfoEx(monitor, ref info) || Number(info.szDevice) is not { } number) return true;
            numbers[monitor] = number;
            placement[number] = new MonitorBounds(
                info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
            workAreas[number] = new MonitorBounds(
                info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
            // Asked of Windows rather than assumed to be display 1. Measured on the setup this
            // was built against: the PRIMARY there is DISPLAY2, not DISPLAY1 -- so "main
            // monitor" and "monitor 1" are genuinely different questions.
            if ((info.dwFlags & MONITORINFOF_PRIMARY) != 0) primary = number;
            return true;
        }, 0);
        return (numbers, primary, placement, workAreas);
    }

    // Display number -> the attached monitor's device interface path (NativeMethods.DISPLAY_DEVICE has the shape), for
    // the kept-clear screens (WorkspaceManager.KeptClear.cs). Numbered by the same "\\.\DISPLAYn" reading MonitorNumbers
    // uses, so a number here is a number there; only displays MonitorNumbers also reports are kept. A display whose
    // monitor reports no path is left out, and a kept-clear entry then simply finds no screen.
    public IReadOnlyDictionary<int, string> MonitorIds()
    {
        var connected = MonitorNumbers().Placement.Keys.ToHashSet();
        return Enumerable.Range(0, 32)
            .Select(i => Adapter((uint)i))
            .TakeWhile(a => a.HasValue)
            .Select(a => (Number: Number(a.Value.DeviceName), Id: MonitorIdOn(a.Value.DeviceName)))
            .Where(m => m.Number is { } n && connected.Contains(n) && !string.IsNullOrEmpty(m.Id))
            .GroupBy(m => m.Number!.Value)
            .ToDictionary(g => g.Key, g => g.First().Id);
    }

    static DISPLAY_DEVICE BlankDevice() => new() { cb = System.Runtime.InteropServices.Marshal.SizeOf<DISPLAY_DEVICE>() };

    // The adapter output at `index`, or None past the last one (the enumeration ends at the first refusal).
    static Maybe<DISPLAY_DEVICE> Adapter(uint index)
    {
        var device = BlankDevice();
        return EnumDisplayDevices(null, index, ref device, 0) ? device : Maybe<DISPLAY_DEVICE>.None;
    }

    // The device interface path of the first ACTIVE monitor on adapter output `adapterName`, or "" when it reports none.
    // Walked rather than index 0, because some drivers list a stale, inactive monitor first on an output, and the
    // kept-clear setting would then key on the wrong path (review, 2026-12-04). Capped like the adapter walk.
    static string MonitorIdOn(string adapterName) =>
        Enumerable.Range(0, 32)
            .Select(index => (Ok: EnumDisplayDevicesAt(adapterName, (uint)index, out var monitor), Monitor: monitor))
            .TakeWhile(m => m.Ok)
            .Where(m => (m.Monitor.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0)
            .Select(m => m.Monitor.DeviceID)
            .FirstOrDefault("");

    static bool EnumDisplayDevicesAt(string adapterName, uint index, out DISPLAY_DEVICE monitor)
    {
        monitor = BlankDevice();
        return EnumDisplayDevices(adapterName, index, ref monitor, EDD_GET_DEVICE_INTERFACE_NAME);
    }

    // "\\.\DISPLAY12" -> 12. Null for anything that does not end in digits, which is not a
    // shape Windows produces but is cheaper to tolerate than to assume away.
    static int? Number(string device)
    {
        var digits = new string(device.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var value) ? value : null;
    }
}
