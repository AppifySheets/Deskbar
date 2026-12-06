using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Abstractions;

// The ONLY doorway to the undocumented virtual-desktop COM API (spec: isolate the risk).
// Every method returns Result: desktops vanish, windows close mid-move, and the COM
// layer can be entirely unsupported after an OS update -- all expected, none fatal.
public interface IVirtualDesktopService
{
    // Probes COM support once at startup. Failure => app runs in "compatibility mode":
    // UI still lists workspaces but shows a banner and attempts no desktop operations.
    Result Initialize();

    // Every desktop Windows has, in Windows' order. MAY ANSWER FROM A MOMENT AGO (PlacementCache keeps the
    // list and refreshes it off the UI thread), which is right for drawing the bar and wrong for a decision
    // that destroys or creates something because a desktop is ABSENT from the list: those ask
    // GetDesktopsNow, below.
    Result<IReadOnlyList<DesktopInfo>> GetDesktops();

    // The same list, always asked of Windows right now. For the callers that act on an absence: re-creating
    // a workspace's desktop, forgetting a workspace whose desktop closed, start-up reconciliation. A service
    // that keeps no memory answers both the same way, hence the default.
    Result<IReadOnlyList<DesktopInfo>> GetDesktopsNow() => GetDesktops();

    // Pulses when a refresh of the desktop list found it different from the one handed out before, so the
    // bar can draw again with the new list. May pulse on any thread. A service that keeps no memory never
    // hands out an old list, so it never needs to say so.
    IObservable<System.Reactive.Unit> DesktopsChanged => System.Reactive.Linq.Observable.Never<System.Reactive.Unit>();

    Result<DesktopInfo> Create(string name);
    Result Rename(Guid desktopId, string name);
    Result Switch(Guid desktopId);
    Result Remove(Guid desktopId);

    // Remove, and land on `fallbackDesktopId` instead of wherever Windows would pick. The windows still
    // on the removed desktop go there too, in the same step.
    Result Remove(Guid desktopId, Guid fallbackDesktopId);
    Result MoveWindow(WindowHandle window, Guid desktopId);
    Result<Guid> DesktopOf(WindowHandle window);

    // Pin = "this window exists on ALL desktops" (Windows-native). Per-window and
    // user-decided (spec: RDP manager always pinned; Beeper "when I say"). Pin state
    // lives in the OS only -- nothing persisted, nothing to reconcile after reboot.
    Result Pin(WindowHandle window);
    Result Unpin(WindowHandle window);
    Result<bool> IsPinned(WindowHandle window);

    // The desktop the user is looking at right now -- the overview needs it to mark
    // the current workspace and to skip a no-op Switch when jumping.
    Result<Guid> CurrentDesktop();

    // Fires with the new desktop's id whenever the user switches by ANY means
    // (our UI, Win+Ctrl+arrows, Task View) -- keeps the tray menu checkmark honest.
    IObservable<Guid> CurrentChanged { get; }

    // Fires with the id of a desktop that Windows has destroyed, by ANY means (Task View's close
    // button, our own Remove, another program). The event alone is only a hint: a subscriber that
    // would lose something on it must ask GetDesktops() again before acting.
    IObservable<Guid> Destroyed { get; }
}
