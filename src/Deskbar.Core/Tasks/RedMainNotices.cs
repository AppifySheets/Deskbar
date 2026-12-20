using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHICH RED MAINS A SESSION MUST HEAR ABOUT WHEN IT TAKES A TASK UP (Deskbar task cc516790). On 2026-12-14 Deskbar's main
// was red for almost three hours. Its red-main record (RepoWatchState.RedMains) had an owner, and that owner's two fix
// pull requests had been open with green CI since 19:00; they only waited on the user's merge. At 21:34 a new task, "why
// are mains red?", started a session that never looked at the task list (one prose line in a long briefing asked it to),
// rebuilt both fixes and opened a third pull request that was closed unmerged 15 minutes later. Nothing told it the main
// already had an owner, because the red-main nudges go only to tasks whose own merges or pull requests the watch follows.
//
// So the briefing (SessionStart, `task join`, `task family`) now carries the red mains that concern the task as data, not
// as a rule to remember: which main, since when, which task owns the fix, and the owner's open pull requests with their
// CI. Pure: the state comes in, nothing here calls GitHub.

/// <summary>
/// A red main a task's session should know about: the repository ("owner/repo" lower case), its record, the task that owns
/// the fix (or, while nobody owns it, the task it is handed to next, RedMain.Awaits), and that task's open pull requests
/// with their checks as the watch last saw them.
/// </summary>
public sealed record RedMainNotice(string Repository, RedMain Red, TaskItem Owner, IReadOnlyList<RedMainFixPull> Pulls)
{
    /// <summary>The tasks in flight that fix a part of this red main alongside the owner (RedMain.Sharers, Deskbar-reports #139).</summary>
    public IReadOnlyList<TaskItem> Sharers { get; init; } = [];

    /// <summary>Whether the owner only waits on the user's merge (RedMainNotices.WaitsOnMerge).</summary>
    public bool WaitsOnMerge { get; init; }
}

/// <summary>One open pull request of a red main's owner, with its head's checks (None when the watch has not seen them lately).</summary>
public sealed record RedMainFixPull(PullRequestLink Link, HeadChecks Checks);

public static class RedMainNotices
{
    /// <summary>
    /// The red mains that concern <paramref name="task"/>, owned by another task: those whose owner is in the same
    /// workspace, and those in a repository the task has a pull request in. A task that owns a red main itself hears about
    /// it from the watch's own nudge, so its own is left out; so is a red main nobody owns or awaits yet, since then there
    /// is nobody to defer to. Ordered by repository so the text is stable.
    /// </summary>
    public static IReadOnlyList<RedMainNotice> For(TaskItem task, RepoWatchState watch, TaskBoard board)
    {
        // The repositories of the task's own pull requests, as the watch keys them ("owner/repo" lower case).
        var ownRepos = task.PullRequests.Select(RepositoryOf).ToHashSet();
        return watch.RedMains
            .Select(kv => (Repository: kv.Key, Red: kv.Value, OwnerId: kv.Value.Owner.HasValue ? kv.Value.Owner : kv.Value.Awaits))
            // A task fixing a part of it (a sharer, report #139) hears about it from the watch too, as the owner does.
            .Where(x => x.OwnerId.HasValue && x.OwnerId.Value != task.Id && !x.Red.Sharers.Contains(task.Id))
            .Select(x => (x.Repository, x.Red, Owner: board.Tasks.TryFirst(t => t.Id == x.OwnerId.Value)))
            // Only an owner still at work (RepoWatch.Flying: open, Claude's, not done, not between runs). The red mains
            // outlive restarts (RedMainsFile), and a repository with nothing in flight is not polled, so a record can keep
            // a done or closed owner for days; telling a session to wait on that task would stall it (review finding).
            .Where(x => x.Owner.HasValue && RepoWatch.Flying(x.Owner.Value) && Concerns(task, x.Owner.Value, x.Repository, ownRepos))
            .OrderBy(x => x.Repository, StringComparer.Ordinal)
            .Select(x => new RedMainNotice(x.Repository, x.Red, x.Owner.Value, OpenPulls(x.Owner.Value, watch))
            {
                WaitsOnMerge = WaitsOnMerge(x.Owner.Value, watch),
                Sharers = x.Red.Sharers
                    .Where(id => id != x.Owner.Value.Id)
                    .Select(id => board.Tasks.FirstOrDefault(t => t.Id == id))
                    .Where(t => t is not null && RepoWatch.Flying(t))
                    .Select(t => t!)
                    .ToArray(),
            })
            .ToArray();
    }

    /// <summary>
    /// Whether a red main's owner waits only on the user: its task is waiting on them, and it has an open pull request whose
    /// checks the watch saw pass, with none failing. That is the case where main stays red because a merge is pending, not
    /// because nobody is fixing it, which is what the owner's line on the board says (RedMainFixes.WordsOf).
    /// </summary>
    public static bool WaitsOnMerge(TaskItem owner, RepoWatchState watch)
    {
        var pulls = OpenPulls(owner, watch);
        return owner.Status == TaskStatus.WaitingOnYou
            && pulls.Any(p => p.Checks == HeadChecks.Success)
            && pulls.All(p => p.Checks != HeadChecks.Failure);
    }

    // Same workspace as the owner (a new task in Deskbar's workspace asking about Deskbar's main), or a pull request of its
    // own in the red repository (its merge will land on that main).
    static bool Concerns(TaskItem task, TaskItem owner, string repository, IReadOnlySet<string> ownRepos) =>
        (task.WorkspaceId.HasValue && owner.WorkspaceId.HasValue && task.WorkspaceId.Value == owner.WorkspaceId.Value)
        || ownRepos.Contains(repository);

    /// <summary>
    /// The owner's pull requests the watch last saw open, with their checks; one it has not seen is left out, since it may
    /// long be merged. Also the fix a waiting task's line names (RedMainWaits, Deskbar-reports #169).
    /// </summary>
    public static IReadOnlyList<RedMainFixPull> OpenPulls(TaskItem owner, RepoWatchState watch) =>
        owner.PullRequests
            .Where(link => watch.Seen.TryGetValue(link.Key, out var state) && state == PullRequestState.Open)
            .Select(link => new RedMainFixPull(link,
                watch.ChecksSeen.TryGetValue(link.Key, out var seen) ? seen.Checks : HeadChecks.None))
            .ToArray();

    static string RepositoryOf(PullRequestLink link) => $"{link.Owner}/{link.Repo}".ToLowerInvariant();
}
