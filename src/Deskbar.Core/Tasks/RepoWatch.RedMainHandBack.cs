using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tasks;

// THE OWNER OF A RED MAIN GIVES BACK WHAT IT DID NOT BREAK (Deskbar-reports #171, 2026-12-21). personalized-health's main
// at e7e5267 failed with a compile error from PR 2039, and that task took the fix. Its fix, PR 2041, got the build past the
// compile error, and six tests showed failing that the build had hidden, each broken by another merge. Deskbar had told
// those merges' tasks to leave main to the owner, so none of them would look, and the owner could not ask them:
// `task red-main share` answered "You own main's fix already". `share` (report #139) worked only from the other side, for
// a task that already knew its merge broke a part.
//
// So `task red-main share` from the OWNER means "others broke a part of this". The rules:
//   * THE OWNER STAYS THE OWNER. One owner is what keeps every task from fixing main at once (RepoWatch.RedMain.cs), and
//     nobody has confirmed yet whose the other failures are. The asked tasks compare the failures with their merges, and
//     one that finds its own runs the same command, which makes it a sharer (RepoWatch.Shared) and tells the owner to
//     leave it that part. What nobody takes stays the owner's.
//   * WHO IS ASKED. The tasks on the waiting list whose pull request is merged, and those whose merge there the watch still
//     follows (ReleaseBlocked puts one on the list only once a red run has tested it): their merge is on the red main. With --pr
//     only the tasks of the pull requests named, on the waiting list or not: the owner has the log and git log open, often
//     knows which merge broke a test, and waking one session is cheaper than waking twenty. A task that cannot own a fix
//     now (closed, Done, between runs, snoozed) is not asked, and the reply says which named ones nobody could be asked for.
//   * THE ASKED TASKS WAIT. One that was not on the waiting list joins it, so it hears when main is green as its text says.
//   * ONCE PER RED HEAD. RedMain.HandedBack keeps who was asked, saved with the red main and emptied when main fails on a
//     newer commit (RedStep), so a second plain `share` does not wake the same sessions for the same failures. --pr asks
//     again, since the owner then has a reason to.
//   * WHERE THE FAILURES ARE. Main's own run may show only the failure that hid the others (the compile error), so the
//     text also names the owner's open pull requests, whose checks show what fails behind it.
//
// Asked by the owner rather than worked out by Deskbar when the failing tests change: the watch sees check names ("build"),
// not tests, so it cannot see that change. The tests are in the run's log, which only the sessions read.
public static partial class RepoWatch
{
    // What every owner is told about failures its merge did not cause (OwnerDuty, StillRedText): the command, in one place.
    const string HandBackHint =
        " If tests fail that another merge broke (a compile error hides them until it is fixed), run task red-main share "
        + "--session <your session id>: Deskbar asks the tasks whose merges are on main to fix their part. Add --pr <numbers, comma "
        + "separated> when you know which pull requests broke them, so only their tasks are asked.";

    /// <summary>
    /// The owner of the red main <paramref name="key"/> asks the tasks whose merges are on it to fix what they broke
    /// (Deskbar-reports #171, `task red-main share` from the owner): every merged waiter not asked at this red head yet, or
    /// with <paramref name="pulls"/> the tasks of those pull requests. The owner keeps the fix; the text is its reply.
    /// </summary>
    static RedMainTaken HandedBack(RepoWatchState state, TaskBoard board, TaskItem owner, string key, RedMain red, IReadOnlyCollection<int> pulls)
    {
        // A waiter told about its open pull request may have merged since; the watch's last sighting says so.
        bool Merged(PullRequestLink link) => state.Seen.TryGetValue(link.Key, out var seen) && seen == PullRequestState.Merged;
        var waiting = red.Told.Where(s => s.Merged || Merged(s.Link)).Select(s => (s.TaskId, s.Link))
            .Concat(state.Following.Where(m => RepositoryOf(m.Link) == key && m.Base == red.Branch && !red.Sharers.Contains(m.TaskId))
                .Select(m => (m.TaskId, m.Link)));
        // Who fixes a part already: those parts are not the owner's to redo, whatever this ask finds.
        var parts = SharerWords(board, red) is { Length: > 0 } sharers ? $" Leave to {sharers} the failures its merge caused: it fixes that part." : "";
        var named = board.Tasks.SelectMany(t => t.PullRequests
            .Where(l => RepositoryOf(l) == key && pulls.Contains(l.Number) && !IsDeployOf(t, l)
                && (Merged(l) || red.Told.Any(s => s.Merged && s.Link.Key == l.Key)))
            .Select(l => (TaskId: t.Id, Link: l)));
        var able = (pulls.Count > 0 ? named : waiting)
            .Where(x => x.TaskId != owner.Id && CanOwn(board, x.TaskId))
            .DistinctBy(x => (x.TaskId, x.Link.Key))
            .ToArray();
        var asked = able.Where(x => pulls.Count > 0 || !red.HandedBack.Contains(x.TaskId)).ToArray();
        // The named pull requests nobody can be asked about, so the owner does not wait for an answer that never comes.
        var unanswered = pulls.Distinct().Order().Where(n => able.All(x => x.Link.Number != n)).Select(n => $"PR #{n}").ToArray();
        var missing = unanswered.Length > 0
            ? $" No other task that can work now has {Joined(unanswered)} merged there (its task is closed, Done or snoozed, or the last poll had not seen it merged: then try again in a minute), so what that broke stays yours."
            : "";
        if (asked.Length == 0)
            return new(state, [], $"You still own main's fix: {RedWords(red)}. "
                + (pulls.Count > 0 ? "Nobody was asked." + missing
                    : able.Length > 0 ? $"Deskbar already asked {TaskWords(board, able.Select(x => x.TaskId))} about the failures at {Short(red.Head)}. "
                        + "To ask a task again, name its pull request with --pr."
                    : "No other task that can work now waits with a merge on this red main, so what nobody fixes yet stays yours. If you know which "
                        + "pull request broke a test, name it with --pr <number>.") + parts);

        // Where the hidden failures show: the owner's fix, if it is open.
        var fixes = RedMainNotices.OpenPulls(owner, state).Select(p => p.Link).Where(l => RepositoryOf(l) == key && !IsDeployOf(owner, l)).ToArray();
        var look = fixes.Length > 0
            ? $"Main's own run may stop before them, so look at the checks of {Joined(fixes.Select(l => $"{l.Label} ({l.Url}/checks)").ToArray())} too"
            : "Look at the newest failed run";
        var who = $"task {owner.Id.ToString()[..8]} \"{owner.Title}\"";
        var nudges = asked
            .GroupBy(x => x.TaskId)
            .Select(g => new WatchNudge(g.Key,
                $"Main is red: {RedWords(red)}. {who} owns its fix and found failures there that another merge caused, so it asks you to "
                + $"check whether {Joined(g.Select(x => x.Link.Label).Distinct().ToArray())} broke one of them, even if Deskbar told you to leave main to it. "
                + $"{look} (gh run view <run id> --log-failed), and compare the failing tests with what your merge changed (git log on those "
                + "tests and the code they test). If your merge broke one, run task red-main share --session <your session id> and fix that part. "
                + "If it broke none, you have nothing to do about it; Deskbar tells you when main is green again.")
            {
                // The owner named this task's pull request, so it most likely has a part to fix: it skips a full pace like
                // the other fixers' news. The ones only asked to look wait their turn.
                MainIsRed = pulls.Count > 0,
            })
            .ToArray();
        var next = red with
        {
            HandedBack = red.HandedBack.Concat(asked.Select(x => x.TaskId)).Distinct().ToValueList(),
            // The green nudge goes to the waiting list, so an asked task joins it; a sharer hears the green as a sharer. An
            // entry from before its pull request merged becomes the merged one, as ReleaseBlocked marks it.
            Told = red.Told
                .Select(s => asked.Any(x => x.TaskId == s.TaskId && x.Link.Key == s.Link.Key) ? s with { Merged = true } : s)
                .Concat(asked.Where(x => !red.Sharers.Contains(x.TaskId)).Select(x => new StoodDown(x.TaskId, x.Link) { Merged = true }))
                .Distinct()
                .ToValueList(),
        };
        return new(state with { RedMains = Updated(state.RedMains, [KeyValuePair.Create(key, next)]) }, nudges,
            $"Deskbar asked {TaskWords(board, asked.Select(x => x.TaskId))} to compare what fails with their merges. You still own main's fix: "
            + $"{RedWords(red)}. Deskbar tells you when a task takes a part; what nobody takes stays yours.{parts}{missing}");
    }

    // The tasks by name, "task 1234abcd \"Title\"", joined.
    static string TaskWords(TaskBoard board, IEnumerable<Guid> ids) =>
        Joined(ids.Distinct()
            .Select(id => board.Tasks.FirstOrDefault(t => t.Id == id))
            .Where(t => t is not null)
            .Select(t => $"task {t!.Id.ToString()[..8]} \"{t.Title}\"")
            .ToArray());
}
