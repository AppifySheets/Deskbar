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
            var into = landed.Contains(front.Handle) ? front.Handle : landed[0];
            return SwitchInto(into, workspace.Id)
                .Bind(() => failed)
                .Map(() => workspace);
        });
    }

    // Where a new workspace beside the one in front goes: right below it, in its group. At the end, ungrouped, when the
    // desktop in front is not a workspace (an unnamed desktop) or cannot be read.
    (int Index, Guid? Group) BesideCurrent() =>
        desktops.CurrentDesktop()
            .Map(here => State.Workspaces.Select((w, i) => (w, i)).FirstOrDefault(x => x.w.DesktopId == here))
            .Map(x => x.w is null ? (State.Workspaces.Count, (Guid?)null) : (x.i + 1, x.w.GroupId))
            .GetValueOrDefault((State.Workspaces.Count, null));
}
