using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// A THROWAWAY IS NOT A HOME FOR TASKS (Deskbar task 81f2c1ae). Petre: "don't add a breakout workspace as a workspace
// selectable for the task; use the same workspace as the one that we broke out from".
//
// A throwaway (Workspace.BrokenOut: a break-out, a task's own workspace, a link's workspace) goes away once its last
// window closes. A task filed on one was freed with it (TaskService.Prune), and a note added from the bar while standing
// in one went there by default, since "the workspace in front" was the throwaway. Now:
//   - The task workspace menu (WorkspaceChipMenu.Entries) leaves throwaways out.
//   - Wherever the task list means "the workspace I am in" (the add box's default, the new-task window's, the "This
//     workspace" filter and its button's name), it asks TaskWorkspaceId, which is CurrentWorkspaceId with a throwaway
//     taken back to where it came from (TaskHomeOf).
//   - A link clicked in the tasks panel while standing in a throwaway opens there, with no switch to the task's
//     workspace (InThrowaway, task 54daae76).
// A rename makes a throwaway a proper workspace (RenameWorkspace clears BrokenOut), and from then on it is a home like
// any other.
public sealed partial class WorkspaceManager
{
    /// <summary>
    /// The workspace in front as the task list sees it: <see cref="CurrentWorkspaceId"/>, except that a throwaway is
    /// taken back to the workspace it came from (<see cref="TaskHomeOf"/>).
    /// </summary>
    public Maybe<Guid> TaskWorkspaceId => CurrentWorkspaceId.Bind(TaskHomeOf);

    /// <summary>
    /// Whether the workspace in front is a throwaway (<see cref="Workspace.BrokenOut"/>): a break-out, a task's own
    /// workspace or a link's, not yet renamed. False on an unnamed desktop and on a proper workspace.
    /// </summary>
    /// <remarks>
    /// Asked by the tasks panel before a link click switches to the task's workspace (Deskbar task 54daae76, Petre: "if
    /// i've broken out to a new temporary workspace, links in the inbox strip chat should open in that breakout
    /// workspace"). A throwaway is where he went to focus on one thing; a link clicked there opens there.
    /// </remarks>
    public bool InThrowaway =>
        CurrentWorkspaceId
            .Bind(id => State.Workspaces.TryFirst(w => w.Id == id))
            .Map(w => w.BrokenOut)
            .GetValueOrDefault(false);

    /// <summary>
    /// Where a task belongs when <paramref name="workspaceId"/> is the place in question: the workspace itself, unless
    /// it is a throwaway (<see cref="Workspace.BrokenOut"/>), then the workspace it came from, followed while that is a
    /// throwaway too. A throwaway with no origin on record (made by an older build, or its origin since removed) falls
    /// back to the nearest proper workspace above it in its group, where BesideCurrent put it; with none, None (no
    /// workspace), which is also the answer for a throwaway made on an unnamed desktop. An id that names no workspace
    /// comes back as it is.
    /// </summary>
    public Maybe<Guid> TaskHomeOf(Guid workspaceId) => TaskHomeOf(workspaceId, State.Workspaces.Count);

    // `hops` bounds the walk: origins only ever point at workspaces that existed before, so a cycle cannot be made, but a
    // state.json edited by hand could hold one, and this runs on every draw.
    Maybe<Guid> TaskHomeOf(Guid workspaceId, int hops) =>
        State.Workspaces.FirstOrDefault(w => w.Id == workspaceId) switch
        {
            null or { BrokenOut: false } => workspaceId,
            _ when hops <= 0 => Maybe<Guid>.None,
            { BrokenOutFrom: { } from } when State.Workspaces.Any(w => w.Id == from) => TaskHomeOf(from, hops - 1),
            var throwaway => ProperAboveInGroup(throwaway),
        };

    // The fallback of TaskHomeOf: the nearest workspace above `throwaway` in the stored order that shares its group and is
    // not a throwaway itself. None when it is in no group, or the first proper one of it.
    Maybe<Guid> ProperAboveInGroup(Workspace throwaway) =>
        throwaway.GroupId is { } group
            ? State.Workspaces
                .TakeWhile(w => w.Id != throwaway.Id)
                .Where(w => w.GroupId == group && !w.BrokenOut)
                .Select(w => w.Id)
                .TryLast()
            : Maybe<Guid>.None;

    // Workspace.BrokenOutFrom for a throwaway made with `from` in front: `from`'s own home (TaskHomeOf), or null for an
    // unnamed desktop. The home, not `from` itself: a break-out of the last window of an earlier break-out removes that
    // one at once (BreakOut's RemoveEmptiedBreakOuts), and an origin naming it would point at nothing (review of task
    // 81f2c1ae). So no chain is ever recorded, and the walk in TaskHomeOf is only for state written otherwise.
    Guid? OriginOf(Maybe<Workspace> from) =>
        from.HasValue && TaskHomeOf(from.Value.Id).TryGetValue(out var home) ? home : null;
}
