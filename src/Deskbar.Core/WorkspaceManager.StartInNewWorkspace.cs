using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// START SOMETHING IN A THROWAWAY WORKSPACE (Deskbar task 4a37f370). Petre, on the bar's line of taskbar pins: "clicking
// with a ctrl pressed should open a new workspace under the current, temporary which goes after all windows are closed".
//
// So Ctrl+click on a pin (FloatingBar.Pins.cs, OpenPinInNewWorkspace) comes here with the pin's name and a way to start
// it. What happens, in order:
//   1. A workspace right below the one in front, in its group, named after what is started (BreakOutName: cut and made
//      free; a blank name gives "App"). Placed as a break-out's is (BesideCurrent), pinned like the one in front when
//      that one is pinned (PinnedLikeFront, so it is drawn right below it), with its tiling and folder settings
//      (TakeSettings). The group of the one in front is joined as it is; none is made for it, as a break-out makes none.
//   2. The THROWAWAY mark at once (MarkThrowaway, Workspace.BrokenOut): RemoveEmptiedBreakOuts takes the workspace away
//      once its last window has closed or moved out, and renaming it makes it a real one, as for every throwaway. The
//      30s grace covers the wait for the first window, and holds even once a window has come and gone (a splash or an
//      updater before the real window): an app that never opens one here (a single-instance app that
//      only raises the window it already has) leaves an empty workspace that goes when the grace is over.
//   3. The switch into it, BEFORE the start, so a window the app opens on the desktop in front opens here.
//   4. The start, given the new workspace's id so the caller can also expect the app's window into it (an app already
//      running elsewhere may put its new window beside its old ones instead of on the desktop in front).
//
// A start that fails takes the workspace away again at once, rather than leaving you on an empty desktop for the 30s
// grace: nothing was started, so nothing can be in it.
public sealed partial class WorkspaceManager
{
    /// <summary>
    /// A new throwaway workspace right below the one in front, switched into, with <paramref name="start"/> run in it
    /// (see the header). Fails when the workspace cannot be made or switched to, or when the start fails; in the last
    /// two cases the workspace is removed again.
    /// </summary>
    /// <param name="name">What is started (a pin's name), which names the workspace.</param>
    /// <param name="start">Starts the program, given the new workspace's id.</param>
    public Result<Workspace> StartInNewWorkspace(string name, Func<Guid, Result> start)
    {
        var (index, group, pinned) = BesideCurrent();
        // Read before the new workspace exists: its settings are copied from it, and the throwaway records it as where
        // it came from (TaskHomeOf, task 81f2c1ae).
        var front = WorkspaceInFront();
        var named = BreakOutName.For(name, "App", State.Workspaces.Select(w => w.Name));
        trace?.Invoke($"start in new workspace: '{named}' below '{front.Map(w => w.Name).GetValueOrDefault("an unnamed desktop")}'");
        return InsertWorkspace(named, index, group)
            .Map(made => PinnedLikeFront(made, pinned))
            .Map(made => TakeSettings(made, front))
            // holdsThroughGrace, as a chat link's workspace does (review): many apps show a short-lived window first (a
            // splash, an updater) and only then the real one. Without the hold, a sweep that saw the first would count
            // the workspace as having held a window and remove it the moment that window closed, before the real one came.
            .Map(made => MarkThrowaway(made, front, holdsThroughGrace: true))
            .Tap(workspace =>
            {
                // A group of one it joins is put back when it goes (A GROUP OF ONE PETRE MADE STAYS,
                // WorkspaceManager.TaskWorkspace.cs), as a chat link's workspace does.
                if (group is { } joined && State.Workspaces.Count(w => w.GroupId == joined) == 2)
                    keepsGroupOfOne[workspace.Id] = joined;
            })
            .Bind(workspace => Switch(workspace.Id)
                .Bind(() => start(workspace.Id))
                .Map(() => workspace)
                .TapError(error => TakeBackUnused(workspace, error)));
    }

    // Step 3 or 4 failed: the workspace goes again (see the header). RemoveThrowaway is the emptied throwaway's own
    // removal, so a group of one it joined comes back; the grace entries go with it, as RemoveEmptiedBreakOuts drops
    // them. Standing on it, the removal lands you on the workspace you were last on, usually the one you came from (not
    // an unnamed desktop, which the recent-use list does not hold).
    void TakeBackUnused(Workspace workspace, string error)
    {
        trace?.Invoke($"start in new workspace: '{workspace.Name}' taken back, the start failed: {error}");
        RemoveThrowaway(workspace.Id).TapError(e => trace?.Invoke($"start in new workspace: could not remove '{workspace.Name}': {e}"));
        throwawayGraceUntil.Remove(workspace.Id);
        graceHolds.Remove(workspace.Id);
        heldAWindow.Remove(workspace.Id);
    }
}
