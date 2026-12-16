using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core;

// The task-issue switches of state.json (AppState.TaskIssueSwitches; spec docs/superpowers/specs/2026-12-10-task-issue-design.md).
// Like the team intake setting beside it (WorkspaceManager.Inbox.cs), a change goes through Persist, so it is saved at once
// and StateChanged tells whoever shows it to redraw.
public sealed partial class WorkspaceManager
{
    /// <summary>
    /// Switches task issues on or off for an owner ("owner") or a repository ("owner/repo"), any case; None clears the switch
    /// so the default applies again. A key that is neither form is refused and changes nothing, and a switch set to the value
    /// it already has writes nothing.
    /// </summary>
    public Result SetTaskIssueSwitch(string ownerOrRepo, Maybe<bool> on) =>
        TaskIssueRepos.SwitchKey(ownerOrRepo)
            .Tap(key =>
            {
                var next = TaskIssueRepos.With(State.TaskIssueSwitches, key, on);
                if (!ReferenceEquals(next, State.TaskIssueSwitches)) Persist(State with { TaskIssueSwitches = next });
            });
}

// The merge-is-enough repositories of state.json (AppState.MergeIsEnoughRepos, Deskbar#1409, Tasks/MergeIsEnough.cs), set by
// `repo set <owner/name> --merge-is-enough|--no-merge-is-enough`. Through Persist like the switches above.
public sealed partial class WorkspaceManager
{
    /// <summary>
    /// Switches "merge is enough" on or off for one "owner/name" (any case, stored lower case). A name that is not one is
    /// refused and changes nothing; a switch already as asked writes nothing.
    /// </summary>
    public Result SetMergeIsEnough(string repo, bool on) =>
        MergeIsEnough.Key(repo)
            .Tap(key =>
            {
                var next = MergeIsEnough.With(State.MergeIsEnoughRepos, key, on);
                if (!ReferenceEquals(next, State.MergeIsEnoughRepos)) Persist(State with { MergeIsEnoughRepos = next });
            });
}
