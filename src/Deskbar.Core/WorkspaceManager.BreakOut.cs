using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// BREAK OUT TO A NEW WORKSPACE (Deskbar task 5cdf68d4). Petre: "new button at the top of the screen, on the bar, which
// will take the current screen to a new workspace it creates so that i can have that focused on a dedicated
// workspace", then "it should only take one of the screens", "the other should be empty on the new workspace; layout
// should follow", and "i also want to be able to convert each window to its own workspace ... right clicking on the
// icon anywhere should give me a break out to new workspace".
//
// Two doors, one move:
//   - BreakOutScreen: the button after a screen strip's name tag, and `deskbar.cmd break-out-screen <screen>`. Every
//     window of the workspace in front that is on that screen.
//   - BreakOutWindow: "Break out to a new workspace" on a window icon's menu (the bar's icons and the strips' tabs share
//     that menu), the button at a strip tab's right edge, and `deskbar.cmd break-out <hwnd>`. One window, wherever it is.
//
// What the move does, in order:
//   1. Makes a workspace right below the one in front, in the same group (so it lands where the eye already is), named
//      after the window in front (BreakOutName: its title, cut, made free among the taken names). No dialog: one click.
//   2. Moves the windows there through Assign, the door every by-hand move takes, so placement memory, the container
//      tier and the tiler all hear it exactly as they hear a drop on a row. No screen is aimed: a window keeps its own
//      rectangle on its own screen, maximized or not, because moving a window to another desktop leaves its geometry
//      alone ("layout should follow"). The other screens of the new workspace stay empty.
//   3. Goes with them (Petre picked "A: go with them"): SwitchInto lands you IN the window that was in front, instead of
//      whatever the arrival's own focus restore would pick.
//
// Windows pinned to every desktop are left out of a screen's break-out: they are on the new workspace anyway, and
// moving one would unpin it (Assign's rule), which nobody asked for. A single window that is pinned is broken out
// as asked, and unpinned on the way, as any explicit move to one workspace does.
public sealed partial class WorkspaceManager
{
    // One window into a workspace of its own, and you with it.
    public Result<Workspace> BreakOutWindow(WindowHandle window) =>
        knownWindows.TryGetValue(window, out var info)
            ? BreakOut([info], info)
            : Result.Failure<Workspace>("Window no longer exists.");

    // Every window of the workspace in front that is on screen `screen` (a display number, as the strips and
    // `keep-clear` number them), into a workspace of their own, and you with them. `front` is the window the strip
    // shows as in front on that screen, which names the workspace and is the one you land in; when it is not given or
    // not among them (the pipe gives none), the window you are in is used if it is there, then the one last active on
    // this desktop, then the first found.
    public Result<Workspace> BreakOutScreen(int screen, WindowHandle? front = null)
    {
        var windows = WindowsOnScreenHere(screen);
        if (windows.Count == 0)
            return Result.Failure<Workspace>($"Screen {screen} has no windows of this workspace to break out.");

        // The first of the preferred windows that is among them, else the first found.
        var inFront = new[] { front is { } given ? Maybe.From(given) : Maybe<WindowHandle>.None, activeWindow, LastActiveHere() }
            .Where(c => c.HasValue)
            .Select(c => windows.FirstOrDefault(w => w.Handle == c.Value))
            .FirstOrDefault(w => w is not null) ?? windows[0];
        return BreakOut(windows, inFront);
    }

    // The window last active on the desktop in front, as the ledger remembers it.
    Maybe<WindowHandle> LastActiveHere() =>
        desktops.CurrentDesktop().TryGetValue(out var here) && lastActiveByDesktop.TryGetValue(here, out var last)
            ? last
            : Maybe<WindowHandle>.None;

    // The known windows on the desktop in front whose rectangle is on `screen`, pinned ones left out (see the header).
    // Read per window from the OS, a handful of calls for one click.
    IReadOnlyList<WindowInfo> WindowsOnScreenHere(int screen)
    {
        if (screenLayout?.Snapshot().MonitorPlacement is not { } placement) return [];
        if (!desktops.CurrentDesktop().TryGetValue(out var here)) return [];
        return knownWindows.Values
            .Where(w => !desktops.IsPinned(w.Handle).GetValueOrDefault(false))
            .Where(w => desktops.DesktopOf(w.Handle).Map(d => d == here).GetValueOrDefault(false))
            .Where(w => ScreenOfWindow(w.Handle, placement) == screen)
            .ToList();
    }

    // Steps 1 to 3 of the header. A window that cannot be moved does not stop the others; the switch happens as long as
    // one of them landed, and the reply still names what failed.
    //
    // Internal, with an optional `name`, for the chat link's own break-out (subtask 05724df6), which picks its windows
    // and its name itself. A given name is made free among the taken ones as a window's title is.
    internal Result<Workspace> BreakOut(IReadOnlyList<WindowInfo> windows, WindowInfo front, string? name = null)
    {
        var (index, group) = BesideCurrent();
        name = BreakOutName.For(name ?? front.Title, front.ProcessName, State.Workspaces.Select(w => w.Name));
        trace?.Invoke($"break-out: {windows.Count} window(s) into new workspace '{name}', front 0x{front.Handle.Value:X}");
        return InsertWorkspace(name, index, group).Bind(workspace =>
        {
            var moves = windows.Select(w => (Window: w.Handle, Moved: Assign(w, workspace.Id, monitor: null, follows: false))).ToList();
            var landed = moves.Where(m => m.Moved.IsSuccess).Select(m => m.Window).ToList();
            var failed = Result.Combine(moves.Select(m => m.Moved));
            // Nothing moved (an elevated window refuses the move): take the empty workspace away again, or every retry
            // would leave another one behind (review of the first draft).
            if (landed.Count == 0)
            {
                DeleteWorkspaceIfEmpty(workspace.Id);
                return Result.Failure<Workspace>(failed.Error);
            }
            // A throwaway until it is renamed (task 8299224a, see "Throwaway" below). Marked only now that a window is
            // in it, so the emptiness check, which runs on every close, can never catch it between its creation and
            // its first window.
            // Marked on the record as it stands NOW, not the one InsertWorkspace returned: the moves above may have changed
            // it (the tiler, for one), and writing the older copy back would undo that (review).
            Persist(State with { Workspaces = State.Workspaces.Select(w => w.Id == workspace.Id ? w with { BrokenOut = true } : w).ToList() });
            heldAWindow.Add(workspace.Id);
            var marked = State.Workspaces.FirstOrDefault(w => w.Id == workspace.Id) ?? workspace with { BrokenOut = true };
            var into = landed.Contains(front.Handle) ? front.Handle : landed[0];
            var switched = SwitchInto(into, workspace.Id);
            // Breaking out the last window of an earlier break-out empties that one: it goes now, after the switch, so
            // you are already off it.
            RemoveEmptiedBreakOuts();
            return switched
                .Bind(() => failed)
                .Map(() => marked);
        });
    }

    // THROWAWAY (Deskbar task 8299224a). Petre: "when i close the last window in the broken-out workspace, it should
    // remove the workspace with it; unless i've renamed the workspace and made it a proper thing, not a throwaway".
    //
    // A break-out's workspace carries Workspace.BrokenOut until it is renamed. Whenever a window closes (OnDisappeared),
    // a by-hand move takes one somewhere else (AssignWindow), a break-out takes the last one into a newer workspace, and
    // on the 5s sweep (RepairWindowList, which also catches a close whose event was dropped and a last window gone to
    // the tray), every marked workspace with nothing left in it is removed through RemoveWorkspace, the path Delete takes
    // for an empty one. Standing on it, you land on the workspace you were last on, usually the one it was broken out of.
    //
    // "Nothing left" is the overview's row, as for Delete (DeleteWorkspaceIfEmpty has the reasoning), Deskbar's own
    // windows INCLUDED: unlike Delete nobody asked for this removal, so a task window broken out on its own keeps its
    // workspace (review: without that, breaking out a Deskbar window undid itself at once). Removing a desktop that
    // still has windows on it moves them onto another one without a word, so these guards hold the decision back:
    //   - its desktop must be in Windows' desktop list as this round reads it. A desktop missing from it (not in the
    //     list yet, or gone already) is a question nobody can answer this round, not an empty workspace;
    //   - the window list must be complete: while a listed window is not in it yet (its show event dropped under load,
    //     or the closing window's successor not seen yet), nothing is decided, and the sweep that adopts it decides;
    //   - the workspace must have held a window during this run (heldAWindow). After a reboot the desktops are made
    //     again empty, and a break-out must wait for its windows to come back, not go at the first close anywhere;
    //   - nothing is decided while an app restart is under way (RestartApp, HoldBreakOuts): its windows close and come
    //     back as new ones, and the folder tier puts them back into this workspace only while it exists.
    //
    // A window minimised to the tray has left the row, so a workspace whose last window went to the tray counts as
    // empty, as it does for Delete, and goes at the next sweep. Only workspaces Deskbar made this way are touched: one
    // made by hand, by an older build's break-out, or by the chat link's "Open in a new workspace" is never removed here.
    //
    // Never throws: OnDisappeared runs inside the window event subscription, and a throw there would end it. Never runs
    // inside itself: its COM calls pump messages, and a window event pumped mid-removal would remove the same desktop
    // a second time.
    void RemoveEmptiedBreakOuts()
    {
        if (removingBreakOuts || now() < breakOutsHeldUntil) return;
        var marked = State.Workspaces.Where(w => w.BrokenOut && w.DesktopId is not null).Select(w => w.Id).ToList();
        if (marked.Count == 0) return;

        removingBreakOuts = true;
        try
        {
            if (!desktops.GetDesktops().TryGetValue(out var live)) return;
            if (!WindowsByWorkspace().TryGetValue(out var overview)) return;
            var rows = overview.Workspaces
                .Where(g => marked.Contains(g.Workspace.Id))
                .Where(g => live.Any(d => d.Id == g.Workspace.DesktopId))
                .ToList();
            rows.Where(g => g.Running.Count > 0).ToList().ForEach(g => heldAWindow.Add(g.Workspace.Id));
            var empty = rows
                .Where(g => g.Running.Count == 0 && heldAWindow.Contains(g.Workspace.Id))
                .Select(g => g.Workspace)
                .ToList();
            if (empty.Count == 0) return;
            // Only now, with a removal in sight: a window Windows lists that the list has not taken in yet may be in
            // one of these. SnapshotOf looks up only those, so this costs one enumeration.
            if (monitor.SnapshotOf(handle => !knownWindows.ContainsKey(handle)).Any(w => !IsOursByProcess(w)))
            {
                trace?.Invoke("break-out emptied: a window is not in the list yet, deciding at the next sweep");
                return;
            }
            empty.ForEach(w =>
            {
                trace?.Invoke($"break-out emptied: removing workspace '{w.Name}'");
                RemoveWorkspace(w.Id).TapError(e => trace?.Invoke($"break-out emptied: could not remove '{w.Name}': {e}"));
                heldAWindow.Remove(w.Id);
            });
        }
        catch (Exception ex)
        {
            trace?.Invoke($"break-out emptied: check failed: {ex.Message}");
        }
        finally
        {
            removingBreakOuts = false;
        }
    }

    bool removingBreakOuts;

    // The marked workspaces seen holding a window during this run (see the guards above). Live-only on purpose: what
    // a workspace held before a restart of Deskbar or of Windows says nothing about whether its windows are back yet.
    readonly HashSet<Guid> heldAWindow = [];

    // While an app restart closes its windows and starts it again (RestartApp), emptied break-outs are left alone for
    // this long, so the windows that come back have their workspace to go to. Generous on purpose: an editor restoring a
    // dozen windows takes a while, and the cost of waiting is only an empty workspace that goes at the next close after.
    static readonly TimeSpan BreakOutHold = TimeSpan.FromSeconds(60);
    DateTimeOffset breakOutsHeldUntil = DateTimeOffset.MinValue;

    void HoldBreakOuts() => breakOutsHeldUntil = now() + BreakOutHold;

    // Where a new workspace beside the one in front goes: right below it, in its group. At the end, ungrouped, when the
    // desktop in front is not a workspace (an unnamed desktop) or cannot be read.
    (int Index, Guid? Group) BesideCurrent() =>
        desktops.CurrentDesktop()
            .Map(here => State.Workspaces.Select((w, i) => (w, i)).FirstOrDefault(x => x.w.DesktopId == here))
            .Map(x => x.w is null ? (State.Workspaces.Count, (Guid?)null) : (x.i + 1, x.w.GroupId))
            .GetValueOrDefault((State.Workspaces.Count, null));
}
