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
//   1b. Gives it the settings of the workspace the windows come from (Deskbar task 1c19c921, Petre: "breakout to new
//      workspace should copy the current workspace tiling and folder settings"): whether it is tiled and whether a
//      closed tile keeps its space, its folder and the folders it does not offer. See TakeSettings for what is left.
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
        var (index, group, pinned) = BesideCurrent();
        // Read BEFORE anything moves: once the window is on the new workspace, WorkspaceOf names that one.
        var source = SettingsSource(front);
        name = BreakOutName.For(name ?? front.Title, front.ProcessName, State.Workspaces.Select(w => w.Name));
        trace?.Invoke($"break-out: {windows.Count} window(s) into new workspace '{name}', front 0x{front.Handle.Value:X}");
        // The settings go on before the switch into the new workspace: the Tiler acts only on the workspace in front, so
        // it first looks at this one when SwitchInto lands there, and finds it already tiled. It also sees it was BORN
        // tiled (Tiler.knownLast), so a window broken out maximized stays maximized instead of being restored as if the
        // user had just turned tiling on there.
        return InsertWorkspace(name, index, group).Map(made => PinnedLikeFront(made, pinned)).Map(made => TakeSettings(made, source)).Bind(workspace =>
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
            // heldAWindow BEFORE the mark, for the reason MarkThrowaway gives: a sweep pumped inside Persist must not take
            // a marked workspace in neither set for one restored from an earlier run.
            heldAWindow.Add(workspace.Id);
            // Where the windows came from, so a task added while standing here goes there (TaskHomeOf, task 81f2c1ae).
            var origin = OriginOf(source);
            Persist(State with { Workspaces = State.Workspaces.Select(w => w.Id == workspace.Id ? w with { BrokenOut = true, BrokenOutFrom = origin } : w).ToList() });
            var marked = State.Workspaces.FirstOrDefault(w => w.Id == workspace.Id) ?? workspace with { BrokenOut = true, BrokenOutFrom = origin };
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
    //     again empty, and a break-out must wait for its windows to come back, not go at the first close anywhere.
    //     One made for a task's page or a chat link (WorkspaceManager.TaskWorkspace.cs, LinkWorkspace.cs) also may go
    //     once its grace period is over, so a window that never arrived does not leave it behind, and one restored from
    //     an earlier run may go once this run is a few minutes old, so a throwaway whose windows closed while Deskbar was
    //     not running does not stay for ever (task e8344117; MayRemoveEmptied has both);
    //   - nothing is decided while an app restart is under way (RestartApp, HoldBreakOuts): its windows close and come
    //     back as new ones, and the folder tier puts them back into this workspace only while it exists.
    //
    // A window minimised to the tray has left the row, so a workspace whose last window went to the tray counts as
    // empty, as it does for Delete, and goes at the next sweep. Only workspaces Deskbar made this way are touched: a
    // break-out, a task page's workspace and, since task e8344117, a chat link's "Open in a new workspace". One made by
    // hand, by an older build's break-out, or by an older build's link is never removed here.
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
                .Where(g => g.Running.Count == 0 && MayRemoveEmptied(g.Workspace.Id))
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
                RemoveThrowaway(w.Id).TapError(e =>
                {
                    trace?.Invoke($"break-out emptied: could not remove '{w.Name}': {e}");
                    // Kept for the rest of this run (MayRemoveEmptied), as a failed removal always was: without it the
                    // id would count as restored and be tried again on every sweep.
                    removalFailed.Add(w.Id);
                });
                heldAWindow.Remove(w.Id);
                throwawayGraceUntil.Remove(w.Id);
                graceHolds.Remove(w.Id);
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

    // The workspace whose settings a break-out copies: the one the window in front comes from. For a screen's break-out
    // that is the workspace in front, since every window of it is there. For one window broken out from another row (its
    // icon menu on the bar works on any row) it is that row: the folder and the grid belong with the window's work, not
    // with whatever desktop happens to be in front. A window pinned to every desktop is in every workspace, so the one
    // in front answers for it. A window on an unnamed desktop has no workspace and nothing is copied, for the same reason
    // the front one is not asked: its work is not that workspace's.
    Maybe<Workspace> SettingsSource(WindowInfo front) =>
        desktops.IsPinned(front.Handle).GetValueOrDefault(false)
            ? desktops.CurrentDesktop()
                .Map(here => State.Workspaces.TryFirst(w => w.DesktopId == here))
                .GetValueOrDefault(Maybe<Workspace>.None)
            : WorkspaceOf(front.Handle);

    // Copies `source`'s tiling and folder settings onto the workspace just made, in one persist, and returns the
    // workspace as stored. What is copied:
    //   Tiled, TileKeepsSpace   "I work in a grid here", and how that grid behaves when a tile closes.
    //   Folder                  where a Claude session for a task on the new workspace starts.
    //   HiddenFolders           the guessed folders the user already said not to offer.
    // What is NOT copied, on purpose:
    //   TileLayouts             one split tree per screen, shaped around the source's windows. The new workspace holds
    //                           only some of them (one screen's, or one window), so the source's tree would leave empty
    //                           openings; it starts from the automatic grid instead.
    //   Name, colour, pinned, folded, bookmarks and the group: the name is the window's, the colour follows position,
    //                           and the group is already the source's (BesideCurrent). The rest were not asked for.
    // ReposFolder is left alone too: InsertWorkspace moves it when a folder is given, but copying a folder is not the
    // user choosing where new workspaces are offered one, so the folder is set here and not passed to InsertWorkspace.
    Workspace TakeSettings(Workspace made, Maybe<Workspace> source)
    {
        if (source.HasNoValue) return made;
        var from = source.Value;
        var copied = made with
        {
            Tiled = from.Tiled,
            TileKeepsSpace = from.TileKeepsSpace,
            Folder = from.Folder,
            HiddenFolders = from.HiddenFolders,
        };
        // A plain source (untiled, no folder) changes nothing: skip the write.
        if (copied == made) return made;
        trace?.Invoke($"break-out: '{made.Name}' takes '{from.Name}' settings (tiled {from.Tiled}, folder {from.Folder ?? "none"})");
        Persist(State with { Workspaces = State.Workspaces.Select(w => w.Id == made.Id ? copied : w).ToList() });
        return copied;
    }

    // Where a new workspace beside the one in front goes: right below it, in its group. At the end, ungrouped, when the
    // desktop in front is not a workspace (an unnamed desktop) or cannot be read.
    //
    // `Pinned` says the one in front is PINNED (Deskbar task 421eec24). The bar draws pinned rows at the top while the
    // stored list keeps them where they were (DrawnBlocks), so a workspace stored right after a pinned one but not
    // pinned itself is drawn wherever that stored place falls among the other rows. Petre's pinned messengers sat
    // third from the end of his list: Beeper broken out of it was drawn under BTC, among the rows his docked bar had no
    // room for and clips, and he asked "i can't see the active beeper workspace, is it invisible". A break-out pins the
    // new one too (PinnedLikeFront), which draws it in the pinned block right below its source. A link's workspace
    // (WorkspaceManager.LinkWorkspace.cs) does not. It was written when a link's workspace was never removed by itself,
    // so its pin would have stayed on every screen's strip; it is a throwaway now (task e8344117), and still unpinned,
    // because nobody asked for that change.
    //
    // Moving it to the top of the stored list instead was tried and dropped in review: a row with no colour of its own
    // takes its colour from its stored place (LaneColour), so every such row would change colour while the throwaway
    // lived. Kept at its old place, only the rows after it shift, as for any break-out.
    (int Index, Guid? Group, bool Pinned) BesideCurrent() =>
        desktops.CurrentDesktop()
            .Map(here => State.Workspaces.Select((w, i) => (w, i)).FirstOrDefault(x => x.w.DesktopId == here))
            .Map(x => x.w is null ? (State.Workspaces.Count, (Guid?)null, false) : (x.i + 1, x.w.GroupId, x.w.Pinned))
            .GetValueOrDefault((State.Workspaces.Count, null, false));

    // Pins a workspace just made beside a pinned one (see BesideCurrent), returning the record as stored. A pinned
    // workspace is never grouped (SetWorkspacePinned), so the new one, which took its group, has none to leave.
    // Not pinned by anything else: once it is renamed into a real workspace, the row menu unpins it like any other.
    Workspace PinnedLikeFront(Workspace made, bool pinned)
    {
        if (!pinned) return made;
        var marked = made with { Pinned = true };
        Persist(State with { Workspaces = State.Workspaces.Select(w => w.Id == made.Id ? marked : w).ToList() });
        return State.Workspaces.FirstOrDefault(w => w.Id == made.Id) ?? marked;
    }
}
