using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// OPEN A TASK IN A THROWAWAY WORKSPACE (Deskbar task fdbc8832). Petre: "add a button that will open that task in a new,
// throwaway workspace that doesn't disrupt my current workspace; as a sibling workspace, in the group with the current.
// if current isn't grouped, group it". He then picked, on the task (2026-12-10): the button on every line's "⋯" menu,
// on the line's strip and in the task page's header; only the task's page goes in; and you go with it.
//
// This half makes the workspace. The App's half (TasksBoard.OpenInNewWorkspace) then opens the task's page, or takes the
// one already open, and moves it in through the path every task window takes to its workspace (App.BringTaskWindowHere:
// wait for the shell to place a new window, move it, switch into it). The page is a Deskbar window, so it is moved
// without placement memory, as every task window is.
//
// What the workspace gets, in order:
//   1. A GROUP for the workspace in front, when it has none: a new group named after it (free among the group names),
//      in the colour it already wears (CreateGroup keeps the row's colour). "In the group with the current" needs a
//      group to be in. An unnamed desktop in front has no workspace to group, so the new one goes at the end, ungrouped,
//      as a break-out's does there (BesideCurrent).
//   2. The workspace itself, right below the one in front and in its group (BesideCurrent), named after the task
//      (BreakOutName: cut and made free; a blank title gives "Task").
//   3. The tiling and folder settings of the workspace in front (TakeSettings, the break-out's copy, task 1c19c921), so
//      the page comes up the way Petre works there.
//   4. The THROWAWAY mark (Workspace.BrokenOut, task 8299224a), set at once. Closing the task's page, or moving it out,
//      empties the workspace and RemoveEmptiedBreakOuts takes it away; renaming it makes it permanent. Removing it from a
//      group of two dissolves that group (WithoutMember), so a group made in step 1 only for it goes with it.
//
// A GROUP OF ONE PETRE MADE STAYS. CreateGroup makes groups of one on purpose ("a group has to be created from
// somewhere"), so the workspace in front may already be alone in a group of his. The throwaway joins it, and its removal
// would then leave a group of one, which WithoutMember dissolves (review of this change). So such a group is noted when
// the throwaway joins it (keepsGroupOfOne) and put back after the removal (RemoveThrowaway). Live-only: after a restart
// the note is gone and the removal dissolves the group as it always did.
//
// WHY A GRACE PERIOD. A break-out marks its workspace after its windows are in, and RemoveEmptiedBreakOuts only removes
// one seen holding a window during this run (heldAWindow), so a workspace still waiting for its first window is never
// taken. Here the page arrives later, once the shell has placed it (up to about two seconds), and the move can fail (the
// page closed meanwhile, a desktop refused it). Without a way out, such a workspace would never have held a window and
// would stay forever, empty. So it counts as having held one once ThrowawayGrace has passed since it was made: long
// enough for the page to arrive, short enough that a failed open does not leave a row behind for long. Live-only, like
// heldAWindow: after a restart the mark alone is left, and the old rule (wait for a window) holds.
public sealed partial class WorkspaceManager
{
    // See WHY A GRACE PERIOD above.
    static readonly TimeSpan ThrowawayGrace = TimeSpan.FromSeconds(30);

    // Throwaway workspaces made for a task page this run, and when each stops waiting for its first window.
    readonly Dictionary<Guid, DateTimeOffset> throwawayGraceUntil = [];

    // Throwaways that joined a group of one already there, by the group (see A GROUP OF ONE PETRE MADE STAYS above).
    readonly Dictionary<Guid, Guid> keepsGroupOfOne = [];

    /// <summary>
    /// A new throwaway workspace for a task, right below the workspace in front and in its group, a group made for the
    /// one in front when it had none (see the header). Nothing moves and nothing switches: the caller brings the task's
    /// page in. Fails when the workspace cannot be made; a group made for it is then taken apart again.
    /// </summary>
    /// <param name="title">The task's title, which names the workspace.</param>
    public Result<Workspace> NewThrowawayBesideCurrent(string title) =>
        NewThrowaway(title, WorkspaceInFront(), () => BesideCurrent().Index);

    /// <summary>
    /// A new throwaway workspace for a task's OWN WORKSPACE (Deskbar task 683b662c, TaskItem.OwnWorkspace): the same as
    /// <see cref="NewThrowawayBesideCurrent"/>, but right below <paramref name="anchor"/>, the task's own workspace, and in
    /// its group (one made for it when it has none), whichever desktop is in front. An anchor that names no workspace
    /// (a task on none, or one deleted since) falls back to below the workspace in front. Nothing moves and nothing
    /// switches: the caller brings the task's windows in.
    /// </summary>
    public Result<Workspace> NewThrowawayBelow(Guid anchor, string title) =>
        State.Workspaces.TryFirst(w => w.Id == anchor) is { HasValue: true } found
            ? NewThrowaway(title, found, () => State.Workspaces.Select((w, i) => (w.Id, i)).Where(x => x.Id == anchor).Select(x => x.i + 1).DefaultIfEmpty(State.Workspaces.Count).First())
            : NewThrowawayBesideCurrent(title);

    // The two doors' one body: `front` is the workspace the new one goes below and takes its group and settings from (the
    // one in front, or a task's own); `index` says where it goes, read after step 1, which may have persisted a new state.
    Result<Workspace> NewThrowaway(string title, Maybe<Workspace> front, Func<int> index)
    {
        var name = BreakOutName.For(title, "Task", State.Workspaces.Select(w => w.Name));
        // Step 1: the group, made only when the workspace in front is in none.
        var madeGroup = front.HasValue && front.Value.GroupId is null;
        var group = madeGroup
            ? CreateGroup(BreakOutName.For(front.Value.Name, "Group", State.Groups.Select(g => g.Name)), front.Value.Id).Map(g => (Guid?)g.Id)
            : Result.Success(front.HasValue ? front.Value.GroupId : null);
        if (group.IsFailure) return Result.Failure<Workspace>(group.Error);
        // Step 2, read after step 1, which may have persisted a new state.
        var at = index();
        trace?.Invoke($"task workspace: '{name}' below '{front.Map(w => w.Name).GetValueOrDefault("an unnamed desktop")}'" +
                      (madeGroup ? ", grouping it" : ""));
        var made = InsertWorkspace(name, at, group.Value)
            .Map(workspace => TakeSettings(workspace, front))
            .Map(workspace => MarkThrowaway(workspace, front));
        // A group made for a workspace that never came is undone: the one in front leaves it, which dissolves it.
        if (made.IsFailure && madeGroup) LeaveGroup(front.Value.Id);
        // A group of one that was already there is noted, so the removal puts it back (see the header).
        if (made.IsSuccess && !madeGroup && group.Value is { } joined && State.Workspaces.Count(w => w.GroupId == joined) == 2)
            keepsGroupOfOne[made.Value.Id] = joined;
        return made;
    }

    // The workspace on the desktop in front, asked of Windows as BesideCurrent asks, so the two agree.
    Maybe<Workspace> WorkspaceInFront() =>
        desktops.CurrentDesktop()
            .Map(here => State.Workspaces.TryFirst(w => w.DesktopId == here))
            .GetValueOrDefault(Maybe<Workspace>.None);

    // Step 4: the throwaway mark on the record as it stands now, and the grace period started.
    //
    // The grace BEFORE the mark (review of task e8344117): Persist pulses the bar, whose rebuild makes COM calls that pump
    // messages, so a window event can run RemoveEmptiedBreakOuts in the middle of it. A marked workspace in neither
    // heldAWindow nor throwawayGraceUntil counts as restored from an earlier run (MayRemoveEmptied), and once the run is
    // a few minutes old it would go there and then, empty, before its window had a chance to arrive.
    //
    // `holdsThroughGrace`: the grace holds the workspace even after it has held a window (a chat link's, see
    // WorkspaceManager.LinkWorkspace.cs: its task window may leave before the browser's window has appeared).
    //
    // `from`: the workspace that was in front, recorded as Workspace.BrokenOutFrom so a task added while standing in
    // the throwaway goes there instead (TaskHomeOf, task 81f2c1ae). None for an unnamed desktop.
    //
    // `parking`: the workspace is also its group's Parked workspace (Workspace.Parking, task 878ffef8), set in the same
    // persist so no reader ever sees a parked workspace that is not yet marked one.
    Workspace MarkThrowaway(Workspace made, Maybe<Workspace> from, bool holdsThroughGrace = false, bool parking = false)
    {
        throwawayGraceUntil[made.Id] = now() + ThrowawayGrace;
        if (holdsThroughGrace) graceHolds.Add(made.Id);
        var origin = OriginOf(from);
        Persist(State with { Workspaces = State.Workspaces.Select(w => w.Id == made.Id ? w with { BrokenOut = true, BrokenOutFrom = origin, Parking = parking } : w).ToList() });
        return State.Workspaces.FirstOrDefault(w => w.Id == made.Id) ?? made with { BrokenOut = true, BrokenOutFrom = origin, Parking = parking };
    }

    // An emptied throwaway's removal (RemoveEmptiedBreakOuts): RemoveWorkspace, then a group of one it had joined is put
    // back as it was, with the one member it had before (see A GROUP OF ONE PETRE MADE STAYS above).
    Result RemoveThrowaway(Guid workspaceId)
    {
        var kept = keepsGroupOfOne.Remove(workspaceId, out var groupId)
            ? State.Groups.FirstOrDefault(g => g.Id == groupId)
            : null;
        var members = kept is null
            ? []
            : State.Workspaces.Where(w => w.GroupId == kept.Id && w.Id != workspaceId).Select(w => w.Id).ToList();
        return RemoveWorkspace(workspaceId).Tap(() =>
        {
            if (kept is null || members.Count == 0 || State.Groups.Any(g => g.Id == kept.Id)) return;
            trace?.Invoke($"task workspace: group '{kept.Name}' kept for the workspace it had before");
            Persist(State with
            {
                Groups = [.. State.Groups, kept],
                Workspaces = State.Workspaces.Select(w => members.Contains(w.Id) ? w with { GroupId = kept.Id } : w).ToList(),
            });
        });
    }

    // Whether an emptied throwaway may go (RemoveEmptiedBreakOuts): it held a window this run; or it was made this run
    // for a task page or a chat link and its grace period is over (see WHY A GRACE PERIOD above); or it was marked by an
    // earlier run and this run has been going for AfterStartGrace (see THROWAWAYS FROM AN EARLIER RUN below).
    //
    // Every throwaway made this run is in heldAWindow (a break-out, marked only once its windows are in) or in
    // throwawayGraceUntil (MarkThrowaway), so one in neither was marked before this run started.
    //
    // Two exceptions keep one: a workspace whose grace holds through its window (graceHolds) while that grace runs, and
    // one whose removal already failed this run (removalFailed), so a failure is traced once and not retried every 5s.
    bool MayRemoveEmptied(Guid workspaceId) =>
        !removalFailed.Contains(workspaceId)
        && !(graceHolds.Contains(workspaceId) && throwawayGraceUntil.TryGetValue(workspaceId, out var held) && now() < held)
        && (heldAWindow.Contains(workspaceId)
            || (throwawayGraceUntil.TryGetValue(workspaceId, out var until)
                ? now() >= until
                : startedAt is { } started && now() >= started + AfterStartGrace));

    // Throwaways whose grace period holds them even after they have held a window (MarkThrowaway's holdsThroughGrace).
    readonly HashSet<Guid> graceHolds = [];

    // Throwaways whose removal failed this run: kept until the next start, as they were before task e8344117.
    readonly HashSet<Guid> removalFailed = [];

    // THROWAWAYS FROM AN EARLIER RUN (Deskbar task e8344117). Petre: "throwaway workspaces that are still there after
    // deskbar restart may not be deleted". heldAWindow is live-only, so a throwaway restored from state.json used to be
    // removable only once it had been seen holding a window in this run. One whose windows closed while Deskbar was not
    // running (a restart of Deskbar, a reboot after which the app was not opened again) never held one again, and stayed
    // on the bar, empty, until deleted by hand.
    //
    // So a restored throwaway still waits for its windows, but only for this long after Start: long enough for a reboot's
    // sign-in to bring back the apps that restore their windows on their own (a browser, an editor), and for the window
    // list to settle. Past it, an empty one goes at the next sweep (the 5s RepairWindowList) through the same guards as
    // any emptied throwaway: its desktop must be in Windows' list and no window may be waiting to be adopted. A window of
    // its app that comes back later finds the workspace gone and opens where it opens, which for a throwaway is fine.
    static readonly TimeSpan AfterStartGrace = TimeSpan.FromMinutes(3);

    // When Start ran, on this manager's clock. Null before it, so nothing restored can go before the state is loaded.
    DateTimeOffset? startedAt;
}
