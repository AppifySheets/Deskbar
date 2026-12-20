using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A RED MAIN NOBODY CAN OWN GETS A TASK OF ITS OWN, STARTED AT ONCE (Deskbar task adf1e10d, 2026-12-20). Petre asked
// whether a red main is handed to the responsible session at once. Mostly it is (RepoWatch.RedMain.cs): the poll that
// sees main red makes the breaking merge's task the owner, or the task whose merged pull request failed the same check,
// or the first task whose own pull request had already failed. But when none of them fits (a person merged, the merging
// task is already closed or Done, and no pull request is failing), the red main had no owner and nobody was told. A task
// took it only when its own pull request failed next, and the manager heard of it only through the inspector's "red main
// nobody takes" finding, 30 minutes on and only in the three-hourly sweep. Offered "wake the manager after 30 minutes",
// "start a fix task at once" or "leave it", he picked "Start a fix task at once".
//
// So, once a red main has had no owner and nobody awaited for FixTaskAfter, Deskbar makes a task for Claude to fix it and
// starts its session in the background (TaskService.StartRedMainFixes, the app's StartQuietly, as `task subtask` does):
//   * WHY A SHORT GRACE, NOT ZERO. A merge's follow can see its own red run just after the poll saw main red (the
//     "known gap" in RepoWatch.RedMain.cs: the poll runs before the follow in a tick), and a pull request whose checks are
//     still running when main goes red often fails a minute later and takes the fix (FailureRoles). Both know more than
//     a fresh session does. Two minutes lets those land; after that the fix task is made.
//   * WHERE. On the workspace of, and related to, the newest task that has a pull request in that repository (an
//     ANCHOR), and started in the repo folder of that task's latest session: the session that knew where that work is.
//     A repository no task has worked in gets no fix task (Deskbar would not know which folder to start it in); the
//     inspector's finding still reports it.
//   * ONCE PER RED MAIN. RedMain.FixTask records it and is saved with the red main (RedMainsFile), so neither the next
//     poll nor a restart makes a second one. Until its session joins, the red main awaits it (RedMain.Awaits), so no
//     failing pull request takes the fix from under it; once it has joined, the poll makes it the owner (MainStep's
//     carried branch). Closed or marked Done before main is green, it is not replaced: the inspector reports the red
//     main again, and Petre decides.
//   * AWAITED FOR A WHILE, NOT FOR EVER (review finding): RepoWatch.FixTaskWait, 15 minutes after it was made, then the
//     usual rules may hand the fix to a failing pull request again. A culprit found later (a merge's follow, `task red-main
//     take`) still takes it from the fix task, and the fix task is told so once (RepoWatch.Released); at green an awaited
//     fix task hears it too. A red seen afresh after a gap in polling keeps it rather than making another.
//   * ONLY AFTER A POLL'S ANSWER (RepoWatchStep.Polled), and only a fresh red main: the watch must have looked at the
//     repository within FixTaskFresh, since a saved red main of a repository nobody polls any more can be days stale and
//     long green (InboxProjects.RedMainFreshFor says the same).
public static partial class RepoWatch
{
    /// <summary>How long a red main goes without an owner or an awaited task before Deskbar makes a task to fix it.</summary>
    public static readonly TimeSpan FixTaskAfter = TimeSpan.FromMinutes(2);

    // How recent the watch's last look at the repository must be for its red main to get a fix task (see above).
    static readonly TimeSpan FixTaskFresh = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The red mains that need a task of their own now (see the comment above): no owner, none awaited, no fix task made
    /// yet, red for at least <see cref="FixTaskAfter"/>, the repository looked at lately, and a task to anchor it on, with
    /// the new task's title, description and folder.
    /// </summary>
    public static IReadOnlyList<RedMainFixWanted> FixTasksWanted(RepoWatchState state, TaskBoard board, DateTimeOffset now) =>
        state.RedMains
            .Where(kv => kv.Value.Owner.HasNoValue && kv.Value.Awaits.HasNoValue && kv.Value.FixTask.HasNoValue)
            .Where(kv => now - kv.Value.At >= FixTaskAfter)
            .Where(kv => state.LastSuccess.TryGetValue(kv.Key, out var last) && now - last <= FixTaskFresh)
            .Select(kv => Anchor(board, kv.Key).Map(anchor => Wanted(kv.Key, kv.Value, anchor.Task, anchor.Link, anchor.Folder)))
            .Where(wanted => wanted.HasValue)
            .Select(wanted => wanted.Value)
            .OrderBy(wanted => wanted.Repository, StringComparer.Ordinal)
            .ToArray();

    /// <summary>The watch's memory once <paramref name="taskId"/> is the fix task of the repository's red main: made, and awaited until its session joins.</summary>
    public static RepoWatchState WithFixTask(RepoWatchState state, string repository, Guid taskId) =>
        state.RedMains.TryGetValue(repository, out var red)
            ? state with { RedMains = Updated(state.RedMains, [KeyValuePair.Create(repository, red with { FixTask = taskId, Awaits = taskId })]) }
            : state;

    // The task the fix task is filed beside: the newest task with a pull request in the repository and a session with a
    // folder, one still under way (Flying) first. The folder is the repo of its latest session, not a worktree, which is
    // deleted after its merge (ClaudeStart.Folders does the same).
    static Maybe<(TaskItem Task, PullRequestLink Link, string Folder)> Anchor(TaskBoard board, string repository) =>
        board.Tasks
            .Select(task => (Task: task, Link: task.PullRequests.LastOrDefault(l => RepositoryOf(l) == repository),
                Session: task.Sessions.Where(s => s.Folder != "").OrderByDescending(s => s.Joined).FirstOrDefault()))
            .Where(x => x.Link is not null && x.Session is not null)
            .OrderByDescending(x => Flying(x.Task))
            .ThenByDescending(x => x.Task.IsOpen)
            .ThenByDescending(x => x.Session!.Joined)
            .Select(x => Maybe.From((x.Task, x.Link!, ClaudeStart.RepoOf(x.Session!.Folder))))
            .FirstOrDefault();

    static RedMainFixWanted Wanted(string repository, RedMain red, TaskItem anchor, PullRequestLink link, string folder) =>
        new(repository, anchor, folder,
            $"Fix red {red.Branch} in {link.Owner}/{link.Repo}",
            $"{red.Branch} of {link.Owner}/{link.Repo} is red: {RedWords(red)}. Deskbar started this task because no task could own "
            + "the fix: the merge that broke it is not one a task under way made, and no task's pull request had failed. Once this "
            + "session has joined, Deskbar makes this task the owner of the fix and tells the other tasks' sessions to leave the "
            + "failure to it.\n\n"
            + "First check that the fix is still needed: main may be green again, or another task may own the fix by now (your "
            + "briefing names it; then say so here and leave it to that task). Then find what broke it (gh run view <run id> "
            + $"--log-failed, and git log on the failing tests and the code they test). {OwnerDuty(red.Branch)}");
}

/// <summary>
/// A red main that needs a task of its own (RepoWatch.FixTasksWanted, Deskbar task adf1e10d): the repository ("owner/repo"
/// lower case), the task it is filed beside (its workspace, and related to it), the repo folder its session starts in, and
/// the new task's title and description.
/// </summary>
public sealed record RedMainFixWanted(string Repository, TaskItem Anchor, string Folder, string Title, string Description);

/// <summary>A fix task Deskbar made for a red main, and the folder its session is to start in (TaskService.RedMainFixStarts).</summary>
public sealed record RedMainFixStart(TaskItem Task, string Folder);
