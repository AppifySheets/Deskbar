using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// PARKED WORKSPACES (Deskbar task 878ffef8, the workspace half of TaskWindowParking; its header has the why). A task window
// whose task does not need Petre now leaves its workspace for its group's Parked workspace, and comes back when the task
// asks him something. This half finds that workspace, or makes it.
//
// ONE PER GROUP. Petre, on the task: "shared per group", "iam.ge group gets one, deskbar another". So the iam.ge group's
// task windows park together in "iam.ge parked", made as the group's last row, and the Deskbar group's in "Deskbar
// parked". A workspace in no group gets one of its own, right below it and in no group: no group is made for it, since
// that would change a layout he made by hand (the throwaway beside the workspace in front makes one, because he asked
// for "in the group with the current"; nobody asked for that here).
//
// WHAT IT IS. A throwaway (MarkThrowaway: Workspace.BrokenOut plus the grace period), so RemoveEmptiedBreakOuts takes it
// away once its last window has gone back or closed, exactly as it takes an emptied break-out, with the same guards; and
// marked Workspace.Parking, which is how the next window to park finds it, how TasksBoard tells a parked window from one
// elsewhere, and how the switcher leaves it out (ByRecentUse). BrokenOutFrom is the workspace the first window came
// from (OriginOf), so a task added while standing in it goes there instead of into the Parked workspace (TaskHomeOf).
// A rename makes it a proper workspace (RenameWorkspace clears Parking with BrokenOut).
//
// NOTHING COPIED. Unlike a break-out it takes no tiling and no folder from where its windows came from: it holds task
// windows only, and nobody works in it.
public sealed partial class WorkspaceManager
{
    /// <summary>
    /// The Parked workspace for task windows leaving <paramref name="workspaceId"/>: its group's, or for a workspace in no
    /// group its own, found or made (see the header). Fails for an unknown workspace, for one that is a Parked workspace
    /// itself, and when the workspace cannot be made.
    /// </summary>
    public Result<Workspace> ParkingFor(Guid workspaceId) =>
        Workspace(workspaceId)
            .Ensure(source => !source.Parking, "That workspace is a Parked workspace already.")
            // Never from a throwaway (review of task 878ffef8): a break-out, a task's own workspace or a link's holds
            // what Petre took there on purpose, and the window leaving would empty it, which removes it.
            .Ensure(source => !source.BrokenOut, "Task windows do not park from a throwaway workspace.")
            .Bind(source => ParkingOf(source) is { HasValue: true } found ? Result.Success(found.Value) : NewParking(source))
            .Tap(HoldForArrival);

    // A Parked workspace found may have just emptied (its last window went back) and so be removable at the next sweep,
    // which can run inside the move about to happen (COM pumps messages): the move would then find no desktop. So every
    // answer, found or made, is held as a new one is, through the grace period, even once a window has arrived (review
    // of task 878ffef8; the hold a chat link's workspace takes, MarkThrowaway's holdsThroughGrace).
    void HoldForArrival(Workspace parking)
    {
        throwawayGraceUntil[parking.Id] = now() + ThrowawayGrace;
        graceHolds.Add(parking.Id);
    }

    /// <summary>Whether the workspace is a Parked workspace (Workspace.Parking).</summary>
    public bool IsParking(Guid workspaceId) => State.Workspaces.Any(w => w.Id == workspaceId && w.Parking);

    // The source's Parked workspace when it has one with a desktop: the group's, else the one made below it, found by
    // the origin it was made with (OriginOf, the same answer MarkThrowaway records).
    Maybe<Workspace> ParkingOf(Workspace source)
    {
        var origin = OriginOf(Maybe.From(source));
        return State.Workspaces.TryFirst(w => w.Parking && w.DesktopId is not null
            && (source.GroupId is { } group ? w.GroupId == group : w.GroupId is null && w.BrokenOutFrom == origin));
    }

    // A new Parked workspace for the source: named after its group (or itself), placed as the group's last row (or right
    // below it), marked a throwaway and a Parked workspace in one persist.
    Result<Workspace> NewParking(Workspace source)
    {
        var label = source.GroupId is { } group
            ? State.Groups.TryFirst(g => g.Id == group).Map(g => g.Name).GetValueOrDefault(source.Name)
            : source.Name;
        var name = BreakOutName.For($"{label} parked", "Parked", State.Workspaces.Select(w => w.Name));
        var index = ParkingIndex(source);
        trace?.Invoke($"parked workspace: '{name}' for '{source.Name}'{(source.GroupId is null ? "" : $" in group '{label}'")}");
        var made = InsertWorkspace(name, index, source.GroupId)
            .Map(workspace => MarkThrowaway(workspace, Maybe.From(source), parking: true));
        // A group of one Petre made gets its member back when this one goes (A GROUP OF ONE PETRE MADE STAYS, in
        // WorkspaceManager.TaskWorkspace.cs): its removal would otherwise leave a group of one, which is dissolved.
        if (made.IsSuccess && source.GroupId is { } joined && State.Workspaces.Count(w => w.GroupId == joined) == 2)
            keepsGroupOfOne[made.Value.Id] = joined;
        return made;
    }

    // Where a new Parked workspace goes in the stored list: after the group's last member, or right after the source
    // when it is in no group. The stored order is the bar's order, so this is "the group's last row".
    int ParkingIndex(Workspace source)
    {
        var indexed = State.Workspaces.Select((w, i) => (w, i)).ToList();
        var after = source.GroupId is { } group
            ? indexed.Where(x => x.w.GroupId == group).Select(x => x.i).DefaultIfEmpty(-1).Max()
            : indexed.Where(x => x.w.Id == source.Id).Select(x => x.i).DefaultIfEmpty(-1).Max();
        return after < 0 ? State.Workspaces.Count : after + 1;
    }
}
