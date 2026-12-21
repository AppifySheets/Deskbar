using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// NOTHING BUT THE FIX MERGES ONTO A RED MAIN (Deskbar-reports #172, 2026-12-20). iam.ge's main went red twice in one day,
// and both times the merge loops kept going: 26 pull requests over four loops landed on the red main. None of them could
// release, each one's failure hid behind the first, and about twenty tasks then waited for the same green. The watch knew
// all along that main was red and which task fixed it (RepoWatchState.RedMains); the loop and the merge commands never
// asked it. The user: "fix this once and for all".
//
// So both ask here before they offer or make a merge:
//   * `task merge-commands` and `project merge-commands` (MergeCommands.Text) give no command for a held pull request and
//     list it apart, under why it waits;
//   * the Merge loop's script (MergeLoop.Script) asks right before EACH merge, through `task red-main holds <pull>`, since
//     a loop runs for many minutes and main can go red halfway through it. A held one is printed as HELD and skipped.
//
// WHAT IS NOT HELD: a pull request of a task that fixes this red main (its owner, a sharer, or the task the fix is
// awaited from). That merge is what turns main green. Which of a fixer's pull requests is the fix is not known, so all of
// them in this repository may merge, as RedMainFixes takes any merge ask of the owner for the fix.
//
// HELD UNTIL GREEN, not until the fix merges: the red main stays in the watch's memory while the fix's run builds, and a
// merge landing in between would cancel that run or hide what still fails.
//
// Also not held: a pull request whose base is another branch (a stacked one, a release branch), when the caller knows the
// base. The loop asks GitHub for it; the watch's memory has none, so merge-commands holds by repository alone.
//
// NEVER HELD FOR GOOD (review findings):
//   * only a red main the watch saw lately holds (InboxProjects.RedMainFreshFor, the red chip's own rule), so a record
//     saved days ago in a repository nobody polls any more holds nothing. Right after a restart no repository was looked
//     at yet, and Deskbar restarts itself while loops run: until the first look a saved red main holds when that look is
//     coming, that is when a task in flight has a pull request there;
//   * a red main ends only when its red check passes, so one whose fix renamed or deleted the job would hold every merge
//     from then on. HasFaded sees that and lets go (RedMain.Faded).
// The user can still merge a held one by hand on GitHub; nothing here blocks GitHub itself.
public static partial class RepoWatch
{
    /// <summary>
    /// Why <paramref name="pull"/> should not merge now: its repository's main is red and it is not a pull request of a
    /// task fixing it. The words name the failure and the task that fixes it; none when it may merge.
    /// <paramref name="baseBranch"/> is the branch it merges into, when known: another branch than the red one holds nothing.
    /// </summary>
    public static Maybe<string> HeldByRedMain(PullRequestLink pull, RepoWatchState watch, TaskBoard board, DateTimeOffset now,
        Maybe<string> baseBranch = default) =>
        watch.RedMains.TryGetValue(pull.Repository, out var red) && !red.Faded
        && (baseBranch.HasNoValue || baseBranch.Value == red.Branch)
        && (watch.LastSuccess.TryGetValue(pull.Repository, out var last)
            ? now - last <= InboxProjects.RedMainFreshFor
            : board.Tasks.Any(t => Flying(t) && t.PullRequests.Any(l => l.Repository == pull.Repository)))
        && !FixersOf(red, board).Any(t => IsOf(t, pull))
            ? $"{red.Branch} is red: {RedWords(red)}; {FixWords(pull.Repository, red, watch, board)}"
            : Maybe<string>.None;

    // One of the task's pull requests, or one its open merge question names: a fix opened by hand can be asked about without
    // being recorded on the task (review finding).
    static bool IsOf(TaskItem task, PullRequestLink pull) =>
        task.PullRequests.Concat(AskedPullRequests.AsksMerge(task) ? AskedPullRequests.In(task.Question.GetValueOrDefault("")) : [])
            .Any(l => l.Key == pull.Key);

    // Whether the red check is gone from main (see above): main's last commits passed something, nothing there failed or is
    // still running, and none of their checks, skipped ones included, is one of the red ones. A skipped or cancelled red
    // check is still there by name, so a docs-only merge does not fade it.
    static bool HasFaded(RedMain red, MainFacts main) =>
        main.Checks.Any(c => c.State == CheckState.Passed)
        && main.Checks.All(c => c.State is CheckState.Passed or CheckState.Other && !red.Checks.Any(n => Overlaps(c.Name, n) || Covers(c.Name, n)));

    // Every task on the board that fixes this red main: the owner, the sharers, and the one awaited while nobody owns it.
    static IReadOnlyList<TaskItem> FixersOf(RedMain red, TaskBoard board) =>
        red.Fixers.Concat(red.Awaits.ToList()).Distinct()
            .Select(id => board.Tasks.FirstOrDefault(t => t.Id == id))
            .Where(t => t is not null)
            .Select(t => t!)
            .ToArray();

    // Who fixes it, with the fix's open pull requests in this repository when there are any, so the reader can go and
    // merge that one first. Only tasks still at work are named (Flying): a saved red main can keep a finished owner.
    static string FixWords(string repository, RedMain red, RepoWatchState watch, TaskBoard board) =>
        FixersOf(red, board).Where(Flying).ToArray() is { Length: > 0 } fixers
            ? Joined(fixers.Select(t => $"task {t.Id.ToString()[..8]} \"{t.Title.ReplaceLineEndings(" ")}\"").ToArray())
              + (fixers.Length == 1 ? " fixes it" : " fix it")
              + (fixers.SelectMany(t => RedMainNotices.OpenPulls(t, watch)).Where(p => p.Link.Repository == repository)
                    .Select(p => p.Link.Url).Distinct().ToArray() is { Length: > 0 } fixes ? $" in {Joined(fixes)}" : "")
            : "no task fixes it yet";
}
