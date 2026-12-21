using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A PULL REQUEST RED WITH MAIN SAYS SO ON ITS TASK (Deskbar-reports #169, 2026-12-20). personalized-health's pull request
// 1998, a CSS-only fix, went red on CI. Its one failing test was main's own red test, which another task owned, and that
// task's fix pull request was green and waited only for Petre's merge. The repository watch told the session to compare
// the failures and leave main's alone if they were the same (RepoWatch.RedFailureText, RedRole.Waits). The session did
// that right, but said so only in its terminal and its status line, so Petre saw a task with a red pull request and asked
// why its session ignored its CI.
//
// The watch already knows the whole story: the task is on the red main's waiting list (RedMain.Told) with that pull
// request, its checks are red (RepoWatchState.ChecksSeen), and the red main has an owner whose fix pull requests the
// watch follows. So the task itself shows it, where Petre looks:
//   * the Inbox line leads with "Red with main · fix Deskbar #1994 waits for your merge" in the problem orange
//     (TasksWindow.InboxText, beside RedMainFixes' "Fixes red main" on the owner's line);
//   * the task's page carries a band naming the owner task, one click from its merge ask (TasksWindow.RedWithMainBand),
//     so merging the fix reads as what unblocks this one.
// After main is green the watch already wakes every waiting session with the command that reruns its checks on the
// fixed main (RepoWatch.GreenNudges, gh pr update-branch --rebase), and the waiting list is dropped with the red main,
// so the line and the band go away by themselves.
//
// The words say "red with main", not "red from main's failure": only the session can compare the two failures (the watch
// told it to), and a session that found a failure of its own fixes it and pushes, after which the new head's checks are
// no longer red and the line goes. A pull request whose checks are running or green shows nothing.
//
// A MERGED TASK WAITING FOR ITS RELEASE SAYS WHICH TASK IT WAITS ON (Deskbar-reports #172). About twenty merged tasks each
// read "release waits for the red main" in words of their own, and none named the task that fixed it, so the board showed
// twenty waits for one blocker. The watch has them on the same waiting list, marked merged (StoodDown.Merged,
// RepoWatch.ReleaseBlocked), so they get the same line and band, reading "Release waits on red main · fix ...". A task with
// both an open red pull request and a merged one shows the open one, since that is the one the user sees red.
//
// Pure, from the watch's memory (TaskService.Watch) and the board; the app asks it once per row.

/// <summary>
/// A task's open pull request that is red while its repository's main is red, and the task fixing main: the red main's
/// repository ("owner/repo" lower case), the task's pull request, the red main, the fixing task (the owner, or the task it
/// is handed to next), that task's open pull requests and whether it waits only on the user's merge.
/// </summary>
public sealed record RedMainWait(string Repository, PullRequestLink Pull, RedMain Red, TaskItem Fixer, IReadOnlyList<RedMainFixPull> Fixes, bool WaitsOnMerge)
{
    /// <summary>The task's pull request is merged, and its release waits for main to be green (Deskbar-reports #172).</summary>
    public bool Merged { get; init; }
}

public static class RedMainWaits
{
    /// <summary>
    /// The red main <paramref name="task"/> waits on, if any: a red main whose waiting list holds one of the task's pull
    /// requests, either last seen open with failed checks or merged with its release waiting (only while the task itself is
    /// still at work), and whose owner (or awaited task) is another task still at work. With more than one, an open red pull
    /// request before a merged one, then the first by repository, so the line is stable.
    /// </summary>
    public static Maybe<RedMainWait> Of(TaskItem task, RepoWatchState watch, TaskBoard board) =>
        watch.RedMains
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => (Repository: kv.Key, Red: kv.Value, FixerId: kv.Value.Owner.HasValue ? kv.Value.Owner : kv.Value.Awaits))
            .Where(x => x.FixerId.HasValue && x.FixerId.Value != task.Id)
            .Select(x => (x.Repository, x.Red, Fixer: board.Tasks.TryFirst(t => t.Id == x.FixerId.Value),
                // The task's pull request on the waiting list, still open and red as the watch last saw it.
                Pull: x.Red.Told
                    // Still one of the task's own: a pull request moved to another task leaves its entry behind (review).
                    .Where(s => s.TaskId == task.Id && task.PullRequests.Any(l => l.Key == s.Link.Key)
                        && (s.Merged ? RepoWatch.Flying(task) : RedAndOpen(s.Link, watch)))
                    .OrderBy(s => s.Merged)
                    .TryFirst()))
            // Only a fixer still at work (RepoWatch.Flying): the red main outlives restarts (RedMainsFile), and pointing
            // at a done or closed task would send the user to a task that fixes nothing.
            .Where(x => x.Pull.HasValue && x.Fixer.HasValue && RepoWatch.Flying(x.Fixer.Value))
            .Select(x => (x.Repository, x.Pull, x.Red, x.Fixer, Fixes: FixesIn(x.Repository, x.Fixer.Value, watch)))
            .Select(x => new RedMainWait(x.Repository, x.Pull.Value.Link, x.Red, x.Fixer.Value, x.Fixes, WaitsOnMerge(x.Fixer.Value, x.Fixes))
                { Merged = x.Pull.Value.Merged })
            .OrderBy(wait => wait.Merged)
            .TryFirst();

    /// <summary>
    /// What the lines and bands read from the watch, as one comparable string: each waiting pull request with whether it
    /// is red and open now, and the checks of every pull request in the red repository (the fixes among them). TaskService.StoreWatch repaints the board when it changes,
    /// since a waiting pull request going from red to running (its session pushed) changes no owner or waiting list, which
    /// is all the red mains' own key (RedFixesOf) reads (review finding).
    /// </summary>
    public static string SignatureOf(RepoWatchState watch) =>
        string.Join(';', watch.RedMains.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv =>
            $"{kv.Key}:" + string.Join(',', kv.Value.Told.Select(t => $"{t.TaskId}{t.Link.Key}{(t.Merged ? "m" : RedAndOpen(t.Link, watch) ? "!" : "")}"))
            // Every pull request's checks in the red repository, the fixes among them: only while main is red, and only a
            // change of checks (a few a minute at most) repaints.
            + ":" + string.Join(',', watch.ChecksSeen.Where(c => c.Key.StartsWith(kv.Key + "#", StringComparison.Ordinal))
                .Select(c => $"{c.Key}={c.Value.Checks}").Order(StringComparer.Ordinal))));

    // The fixer's open pull requests in the red main's repository only: one of its pull requests in another repository
    // is not this main's fix, and a green one there must not be named as it (review finding).
    static IReadOnlyList<RedMainFixPull> FixesIn(string repository, TaskItem fixer, RepoWatchState watch) =>
        RedMainNotices.OpenPulls(fixer, watch)
            .Where(p => $"{p.Link.Owner}/{p.Link.Repo}".ToLowerInvariant() == repository)
            .ToArray();

    // RedMainNotices.WaitsOnMerge's rule over the fixes in this repository: the fixer waits on the user, with a green one
    // and none red.
    static bool WaitsOnMerge(TaskItem fixer, IReadOnlyList<RedMainFixPull> fixes) =>
        fixer.Status == TaskStatus.WaitingOnYou
        && fixes.Any(p => p.Checks == HeadChecks.Success)
        && fixes.All(p => p.Checks != HeadChecks.Failure);

    /// <summary>
    /// The line's words: "Red with main · fix Deskbar #1994 waits for your merge" when the fixer waits only on the user's
    /// merge of a green pull request, "Red with main · fix Deskbar #1994 is open" while it is open but not green yet, or
    /// "Red with main · task 1234abcd fixes it" while the fixer has no pull request open. A merged one opens with "Release
    /// waits on red main" instead.
    /// </summary>
    public static string WordsOf(RedMainWait wait) =>
        (wait.Merged ? "Release waits on red main · " : "Red with main · ") + (FixPull(wait) is { HasValue: true } fix
            ? $"fix {fix.Value.Label} {(wait.WaitsOnMerge ? "waits for your merge" : "is open")}"
            : $"task {wait.Fixer.Id.ToString()[..8]} fixes it");

    /// <summary>
    /// The fix pull request to name: the fixer's green one when it waits on the merge, else its first open one; None when
    /// it has none open.
    /// </summary>
    public static Maybe<PullRequestLink> FixPull(RedMainWait wait) =>
        wait.Fixes.Where(p => p.Checks == HeadChecks.Success).Concat(wait.Fixes).Select(p => p.Link).TryFirst();

    // Open, and its head's checks failed, as the watch last saw them.
    static bool RedAndOpen(PullRequestLink link, RepoWatchState watch) =>
        watch.Seen.TryGetValue(link.Key, out var state) && state == PullRequestState.Open
        && watch.ChecksSeen.TryGetValue(link.Key, out var seen) && seen.Checks == HeadChecks.Failure;
}
