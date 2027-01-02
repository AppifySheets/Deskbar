using System.Collections.Immutable;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tasks;

// ONE TASK FIXES A RED MAIN, THE OTHERS WAIT FOR IT (Deskbar task fdf06e82, 2026-12-12). Petre: "red mains tracked by
// deskbar so that not all tasks have to fix them, or tell me what to do".
//
// What happened before this: a test broke on main (seven times between 2026-12-01 and 12-11, measured from main's check
// history). The task whose merge broke it was told by the merge follow ("Look at it"), the manager was told, and then
// every other task with an open pull request rebased onto main, saw its own checks fail on the same test, and was told
// "A check failed ... fix it and push". So each session fixed main's test inside its own pull request: Deskbar #969
// carried a fix for a test it had not touched, the manager opened two tasks for one red main (7607dc6b and its duplicate
// ddb3964d), and the fixes conflicted with each other once the first merged.
//
// Now the watch keeps one RED MAIN per repository (RepoWatchState.RedMains) and gives it ONE OWNER:
//   * THE SIGNAL is the default branch's head commit, read in the query the watch already makes each minute (no extra
//     call): main is red when one of its check runs FAILED. A cancelled run is not red (release.yml cancels an older
//     build when a newer merge lands, and GitHub's rollup then says FAILURE for a commit nothing is wrong with, measured
//     on 2a15de1c and 36656eb8 on 2026-12-12), nor is a skipped one. So the rollup state is not used, only the runs.
//   * THE OWNER is the task whose merge's runs went red (the merge follow sees it, RepoWatch.Follow), since it has the
//     context; when main went red without a followed merge (a person merged, or the follow had ended), the task whose
//     tracked merged pull request's merge commit failed the same check (Breaking, report #70), and only when there is
//     none, the first task whose own pull request had already failed, or else fails next, takes it. An owner that leaves flight (closed, Done)
//     gives it up to the first task told to wait. Known gap, accepted: in one tick the poll runs before the follow, so a
//     pull request failing in the very poll that first sees main red can take the fix before the breaking merge's run is
//     read; that merge's task is then told who owns it. One owner either way, which is what matters. The owner is told to fix main in a pull request of its own off main, so the fix can merge
//     before everybody else's work.
//   * EVERY OTHER TASK whose pull request on main fails while main is red is told that main is red, which task owns the
//     fix, and to leave main's failure alone if its failure is the same one (only its session can compare the two; a
//     different failure it still fixes). Those whose checks had already failed before the watch saw main red are told
//     the same at once, so a session already busy on main's test stops.
//   * MAIN GOES GREEN when a check that failed passes on a later head, nothing fails there and no other check that failed
//     is still running (StillRunning). A docs-only merge that skips the build does not count: the test has not run. Then everyone who was told to wait, and the owner, hears
//     it once, and the waiting ones are told how to rerun their checks on the fixed main (gh pr update-branch --rebase,
//     which GitHub does on its side, so the session needs no local rebase).
//
// SAVED, NOT IN MEMORY ONLY (Deskbar task 53e2e06b, 2026-12-15). Until then the red main lived in memory like the rest of
// the watch, on the theory that "while main is red, no release ships, so the auto-update does not restart Deskbar in the
// middle of one". That holds for Deskbar's own repository only. A red main in iam.ge or CRM2Alta.API stays red for hours
// while Deskbar merges and releases itself several times, and every restart dropped the red main with its waiting list
// (Told). Measured on 2026-12-14: iam.ge main went red at 18:54Z and its fix merged at 21:17Z; afterwards seven tasks
// still named the red main or an older fix (fix PR 1284, long merged) in their status lines, because the "main is green
// again" nudge only goes to the waiting list, and the list was gone. Their sessions had been told "Deskbar tells you when
// main is green again" and waited for a nudge nothing would send. Every restart also saw main "just went red" and told
// the owner afresh (problem report #80). So the red mains are written to redmains.json whenever they change and read back
// at start (RedMainsFile, TaskService.RestoreRedMains), and a red main not seen for a while is no longer thrown away (see
// MainStep's freshness). A red check that never runs on main again (a renamed workflow) keeps main red, since green needs
// the same check to pass; the next red on other checks starts afresh and takes the waiting list along.
public static partial class RepoWatch
{
    // How long a breaker (a followed merge whose run failed before the poll saw main red, RepoWatchState.Breakers) waits
    // for the poll to see main red and make it the owner. A failed run on main is on main's head within a minute or two;
    // an hour covers a burst of merges whose newer head is still building.
    static readonly TimeSpan BreakerFor = TimeSpan.FromHours(1);

    // The check runs of main's head that failed.
    static IReadOnlyList<MainCheck> FailedOn(MainFacts main) => main.Checks.Where(c => c.State == CheckState.Failed).ToArray();

    // THE COMMIT A CHECK RAN ON (task b2b6e226's review). main.Checks can hold a check from a commit below the head (the
    // head did not run it, MainOf), and three rules must not mistake the head for that commit:
    //   * the red main's Head (and so the texts' "failed on main at ...", and the stale red's "same head" test in RedStep)
    //     is the newest commit whose run FAILED, not a docs-only commit on top of it, or a restart would see the red afresh
    //     and tell the owner again (report #80's repeat);
    //   * redNow (MainStep) is main's head failing ITS OWN run: a merge sitting on a red run it is not part of was not
    //     tested by that run (task 60b2b3bd's plain wait text);
    //   * a fix "landed and main is still red" only when a failed run ran on the fix's merge commit or above it
    //     (FixLanded): a fix whose Build has not been registered yet, or that touches no path the Build runs on, borrows
    //     the old red run, which says nothing about the fix.
    static string RanOn(MainFacts main, MainCheck check) => check.Commit is { Length: > 0 } oid ? oid : main.Head;

    // The newest commit with a failed run: FailedOn keeps the head's own checks first, then the borrowed ones newest first.
    static string RedAt(MainFacts main, IReadOnlyList<MainCheck> failed) => RanOn(main, failed[0]);

    // How far below the head a commit is in main's last commits (MainFacts.Recent): 0 for the head, MaxValue for one older
    // than those (or for any commit but the head in an answer without history).
    static int Depth(MainFacts main, string oid) =>
        oid == main.Head ? 0
        : main.Recent.Select((c, i) => (c.Oid, i)).FirstOrDefault(x => x.Oid == oid) is { Oid: not null } found ? found.i
        : int.MaxValue;

    // Whether one of main's failed runs tested this merge commit: it ran on that commit or one above it.
    static bool FailedAtOrAbove(MainFacts main, string mergeCommit) =>
        FailedOn(main).Any(c => Depth(main, RanOn(main, c)) <= Depth(main, mergeCommit));

    // Main is green again for this red main: nothing failed on the head, one of the checks that went red passed since, and
    // none of them is still running.
    // Or it was green in between, further down than the last few commits reach (GreenBelow, RepoWatch.RedMainHistory.cs).
    static bool GreenFor(RedMain red, MainFacts main) =>
        FailedOn(main).Count == 0
        && (PassedSince(red, main).Count > 0 && !StillRunning(red, main) || GreenBelow(red, main).Count > 0);

    // WHETHER A RED CHECK HAS YET TO FINISH (Deskbar task c866d227, 2026-12-25). Main red on "core" and "windows", and a fix
    // whose run passed "core" with "windows" still going: the running "windows" hides its own failure on the commit below
    // (MainOf), so nothing looks failed, and the pass of "core" alone would call main green before "windows" has its say.
    // Not "every red check must pass": one that was renamed, removed, skipped or cancelled never passes under its name, and
    // would keep main red for good. A running or queued check run ends by itself (GitHub cancels one no runner takes), but a
    // job WAITING for a person to approve its environment can sit there for weeks, so it holds nothing (AwaitsApproval).
    // Overlaps, not Covers: a matrix leg sharing one value with the red one can still fail on what the red one failed on.
    // A run on a commit before main FIRST went red did not test what broke it. Measured from Since, not from Head as
    // PassedSince does (review finding): Head moves to the newest failure, and "windows" failed at the first red commit and
    // repeated there has yet to finish even when "core" failed later, on a commit that did not run "windows".
    static bool StillRunning(RedMain red, MainFacts main) =>
        main.Checks.Any(c => c is { State: CheckState.Running, AwaitsApproval: false } && red.Checks.Any(n => Overlaps(c.Name, n))
            && Depth(main, RanOn(main, c)) <= Depth(main, red.Since));

    // The red main's checks that passed on a commit containing the red one: on that commit itself (its run repeated) or on
    // one above it. Requiring the same check is what keeps a docs-only merge (build skipped) from calling main green. "The
    // same check" reads a matrix job's changing name (Covers, below).
    // Why the commit counts (Deskbar-reports #204, 2026-12-24): main.Checks can borrow a check from below the red commit.
    // personalized-health's main went red at 603b4fd on "Tests (L6.2)". While the fix 985e424 still ran its own "Tests
    // (L6.2)", that running check hid the red one of the same name below it (MainOf), but not the wider "Tests (L3.1, L5.1,
    // L6.2)" that had passed on 4bfd756, the commit BEFORE the break. That old pass covered the red check with no failure
    // in sight, and the owner was told main was green.
    // A red commit that is no longer among the recent ones is older than all of them (Depth), so any pass there is above it.
    // "Above" is the place in main's history, which means "contains" where main is linear (rebase or squash merges). With merge
    // commits GitHub can list a branch's commit above one it does not contain; Depth has that limit everywhere it is used.
    static IReadOnlyList<MainCheck> PassedSince(RedMain red, MainFacts main) =>
        main.Checks
            .Where(c => c.State == CheckState.Passed && red.Checks.Any(n => Covers(c.Name, n)) && Depth(main, RanOn(main, c)) <= Depth(main, red.Head))
            .ToArray();

    // A MATRIX JOB RENAMES ITSELF FROM RUN TO RUN (Deskbar-reports #160 and #161, 2026-12-19). personalized-health's Build
    // runs its tests as a matrix job named after the levels a push touches: run 50536979067 on f8f43ae failed
    // "tests / Tests (L6.2)", and the green run 50539525178 on 9920c6a, which carried PRs 1921 and 1923 and released them,
    // passed "tests / Tests (L3.1, L5.1, L6.2)". Matched by exact name, that green was not a pass of the red check, so the
    // red main stayed, and half an hour after those merges (OntoWait) both tasks were told they merged onto a red main and
    // their release waits, after they had already heard that the green run released them.
    // So a check name is read as a job and its matrix values, the comma-separated list in a trailing " (...)":
    //   * a passed run COVERS a red one (green, the green text, Breaking's "main was green after it", and a check a head
    //     did not run being taken from below, MainOf) when it is the same name, or the same job whose values include every
    //     value of the red one: "Tests (L3.1, L5.1, L6.2)" tested L6.2, "Tests (L3.1)" did not, so that one stays red;
    //   * a failure is THE SAME CHECK as a red one (Breaking's culprit and its "failed none of them", a stale red seen
    //     afresh) when it is the same name, or the same job sharing at least one matrix value: "Tests (L6.2)" and
    //     "Tests (L3.1, L6.2)" failed the same level, while an ordinary os matrix's "build (ubuntu-latest)" and
    //     "build (windows-latest)" are separate legs, and a flaky one must not make its merge the culprit of the other
    //     (review finding: "same job, whatever its values" did exactly that).
    // A name without a trailing list is its own job with no values, and is covered or overlapped only by itself.
    static (string Job, IReadOnlySet<string> Values) JobOf(string name) =>
        name.EndsWith(')') && name.LastIndexOf(" (", StringComparison.Ordinal) is var open && open > 0
            ? (name[..open], name[(open + 2)..^1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal))
            : (name, new HashSet<string>(StringComparer.Ordinal));

    // Whether a run of `ran` tested what `red` tested: the same name, or the same job with at least its matrix values.
    static bool Covers(string ran, string red) =>
        ran == red || JobOf(ran) is var r && JobOf(red) is var o && r.Job == o.Job && o.Values.Count > 0 && o.Values.IsSubsetOf(r.Values);

    // Whether two failed runs failed the same check: the same name, or the same job with a matrix value in common.
    static bool Overlaps(string a, string b) =>
        a == b || JobOf(a) is var x && JobOf(b) is var y && x.Job == y.Job && x.Values.Overlaps(y.Values);

    // A task can own main's fix: open, a Claude task, not Done, not between runs (Flying), and not snoozed (nobody would
    // work on it until the snooze ends).
    static bool CanOwn(TaskBoard board, Guid id) =>
        board.Tasks.FirstOrDefault(t => t.Id == id) is { } task && Flying(task) && !task.IsSnoozed;

    // A task that is still work to do: on the board, open and not Done.
    static bool Unfinished(TaskBoard board, Guid id) =>
        board.Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true } task && task.Status != TaskStatus.Done;

    // HOW LONG A FIX TASK IS WAITED FOR (Deskbar task adf1e10d, review finding). Awaited, it keeps every failing pull
    // request from taking the fix (FailureRoles) and tells merged work to wait for it (ReleaseBlocked). A start that never
    // comes (the anchor's folder gone, a start queued behind the cap all evening) would block the fix for as long as the
    // task stays open, where before this change the first failing pull request took it. So it is awaited for FixTaskWait
    // after it was made; after that the usual rules hand the fix on, and it still owns it if it can when nobody else does.
    static readonly TimeSpan FixTaskWait = TimeSpan.FromMinutes(15);

    // A fix task that may be awaited or handed the fix: unfinished, and either able to own it or still within FixTaskWait.
    static bool Awaitable(TaskBoard board, Guid id, DateTimeOffset now) =>
        Unfinished(board, id) && (CanOwn(board, id) || board.Tasks.First(t => t.Id == id).Created is var made && now - made <= FixTaskWait);

    // A FIX TASK WHOSE FIX WENT TO ANOTHER TASK HEARS IT, ONCE (review finding). While it was awaited, the merge follow
    // (RedRunOnMain), a culprit found later or `task red-main take` can make another task the owner, and those only tell
    // the previous Owner. Its briefing names the owner only within one workspace (RedMainNotices.Concerns), so without this
    // its session would go on fixing the same red main. Told once its session is under way, and marked so (FixTaskReleased).
    static RedMainStep Released(TaskBoard board, RedMainStep step) =>
        step.Red.HasValue && step.Red.Value is var red && red.FixTask.HasValue && !red.FixTaskReleased && red.Owner.HasValue
        && red.Owner.Value != red.FixTask.Value && IsFlying(board, red.FixTask.Value)
            ? step with
            {
                Red = red with { FixTaskReleased = true },
                Nudges = [.. step.Nudges, new WatchNudge(red.FixTask.Value,
                    $"Main is red: {RedWords(red)}, and {OwnerWords(board, red)} owns its fix now, so leave the fix to it. Deskbar started "
                    + "your task only because no task could own it. Say so on your task and mark it done, unless you found something "
                    + "that task needs (then tell it on its task).")],
            }
            : step;

    static bool IsFlying(TaskBoard board, Guid id) => board.Tasks.FirstOrDefault(t => t.Id == id) is { } task && Flying(task);

    static string Short(string sha) => sha[..Math.Min(7, sha.Length)];

    // "build failed on main at 1234567 (https://...)": what main's red looks like, for every text below.
    static string RedWords(RedMain red) =>
        $"{Joined(red.Checks)} failed on {red.Branch} at {Short(red.Head)} ({red.Url})";

    // The owner by name for the other tasks; the awaited culprit (snoozed, report #70) while it cannot own it yet; "one
    // task" while nobody owns it.
    // The sharers (report #139) are named after it, so a waiting task knows each of them fixes a part.
    static string OwnerWords(TaskBoard board, RedMain red) =>
        ((red.Owner.HasValue ? red.Owner : red.Awaits) is { HasValue: true } id && board.Tasks.FirstOrDefault(t => t.Id == id.Value) is { } owner
            ? $"task {owner.Id.ToString()[..8]} \"{owner.Title}\""
            : "one task")
        + (SharerWords(board, red) is { Length: > 0 } sharers ? $" (with {sharers} fixing a part of it)" : "");

    // The sharers still in flight, by name: "task 1234abcd \"Title\"", joined; "" when there are none.
    static string SharerWords(TaskBoard board, RedMain red) =>
        Joined(red.Sharers
            .Where(id => red.Owner.HasNoValue || id != red.Owner.Value)
            .Select(id => board.Tasks.FirstOrDefault(t => t.Id == id))
            .Where(t => t is not null && Flying(t))
            .Select(t => $"task {t!.Id.ToString()[..8]} \"{t.Title}\"")
            .ToArray());

    // What the owner is asked to do. The fix goes in a pull request of its own so it can merge first: a fix carried inside
    // a feature pull request waits on that feature's review, and the other tasks wait with it.
    static string OwnerDuty(string branch) =>
        $"Fix main's failure in a pull request of its own off {branch} (gh pr create puts it on your task), so it can merge before "
        + "anything else. Deskbar tells the other tasks' sessions to leave it to you, and tells you when main is green again."
        + HandBackHint;

    // HELD WHILE THE OWNER ASKS THE USER (Deskbar task 78a8fdf9, 2026-12-14). The red main lives in memory, so every
    // Deskbar restart (each auto-update) sees main "just went red" again and tells the owner afresh. FixOpen below covers
    // an owner whose fix waits on a merge; it did not cover one waiting on the user's answer. On 2026-12-13 CRM2Alta.API's
    // task 23a5b50e, asking the user which registry should hold the missing 9.0-ocr image, heard "Main is red ... you own
    // its fix" for the same 545bf16 a few minutes after every release (2.6.229 to 2.6.237), answered "still the same" each
    // time, and four of those wakes reloaded a cold session of 86K to 121K tokens.
    // A task with an open question can do nothing until the user answers, so its owner nudge is not sent while it asks:
    // the text is kept on the red main (RedMain.Held) and sent once the question is gone, or dropped when main is green.
    // A restart while still asking holds it again, so the session hears it at most once per answer. Only the owner's
    // nudge is held; the waiting tasks' "leave it to the owner" text is unchanged.
    static bool Asking(TaskBoard board, Guid id) => board.Tasks.FirstOrDefault(t => t.Id == id) is { } task && task.Question.HasValue;

    // THE CULPRIT'S FIX IS ALREADY OPEN (Deskbar-reports #80, task 5abce182, 2026-12-13). The red main lives in memory, so
    // every Deskbar restart sees main "just went red" again and tells the owner afresh. On 2026-12-12 that was each
    // auto-update: CRM2Alta.API's task 23a5b50e heard "Main is red ... you own its fix" five times between 19:50 and
    // 21:55, each a minute after a release (2.6.213 to 2.6.217), while its fix, EuroCredit.CRM2Alta.API #319, was open off
    // main, green and waiting only on Petre's merge.
    // So the task whose merge broke main (Breaking) is not told while it has a pull request of its own open on the red
    // branch, OPENED AFTER that merge, whose checks PASSED. Both conditions matter (review finding): a pull request that
    // merely exists may be the task's next feature, and then nobody would ever tell it that it owns main's fix. One opened
    // after the break sits on a main that fails, so passing the checks means it carries the fix. Pending is not enough:
    // the owner is told, and a later restart holds once the checks have passed. It stays the owner either way.
    // Only here, in a red seen afresh: an heir (MainStep's carried branch) was never told it owns anything, and a task
    // that owns by a breaker or by failing first has no breaking merge to date its pull request against.
    // Only pull requests the gh account opened count (ViewerDidAuthor): a colleague's recorded as a reference fixes nothing.
    static bool FixOpen(IReadOnlyList<(TaskItem Task, PullRequestLink Link)> flying, IReadOnlyList<PullFacts> facts, Guid owner, string branch,
        DateTimeOffset brokeAt) =>
        facts.Any(f => f.State == PullRequestState.Open && f.BaseRef == branch && f.ViewerDidAuthor && f.Checks == HeadChecks.Success
            && f.CreatedAt > brokeAt
            && flying.Any(x => x.Task.Id == owner && x.Link.Key == f.Link.Key && !IsDeployOf(x.Task, f.Link)));

    // THE OWNER'S FIX MERGED AND MAIN IS STILL RED (Deskbar-reports #122, task 66341b34, 2026-12-16). personalized-health's
    // main went red at 10:45Z on 2026-12-15; task dbbac091 owned the fix, and its fix, PR 1370, merged at 16:54Z. The Build
    // that carried it (run 49601799826 on 13f83627) was red again, on four other L6.2 tests. Nothing told the owner: the
    // red main was simply carried to the newer red head (the same check name, "Build"), the owner was still in flight, and
    // the merge follow never saw red either, because that Build aborts itself (a cancelled run with a failed step, task
    // 3a29edc2) and the follow skips cancelled runs while it looks for the run that took over. So dbbac091's line kept
    // saying "Red-main fix merged; waiting for main's Build", while every other session's briefing told it to leave main
    // to dbbac091. Main stayed red until another merge happened to fix it at 17:53Z.
    //
    // Now a poll that sees main red, with a pull request of the owner's merged on the red branch AFTER main went red,
    // tells the owner once per such merge that main is still red after it. Main's head at any poll after a merge contains
    // that merge (main's history only grows), so a failed check on it means the fix did not make main green. Comparing the
    // failing tests with what the fix fixed needs the run's logs, which only the owner's session reads, so the text asks
    // it to: the owner keeps the fix (it has the context, and is in flight to be woken), and fixes what still fails in
    // another pull request. A fix the owner did not open (ViewerDidAuthor) is not its fix; a merge before main went red
    // cannot be one.
    static IReadOnlyList<PullFacts> FixLanded(RedMain red, Guid owner, IReadOnlyList<(TaskItem Task, PullRequestLink Link)> flying,
        IReadOnlyList<PullFacts> facts, MainFacts main) =>
        facts
            .Where(f => f.State == PullRequestState.Merged && f.BaseRef == red.Branch && f.ViewerDidAuthor && f.MergedAt is { } at && at > red.At
                // A failed run that tested the fix (task b2b6e226's review, RanOn): not an older red run a commit that ran
                // nothing borrowed. Without a known merge commit the fix is taken to be older than main's last commits.
                && FailedAtOrAbove(main, f.MergeCommit.GetValueOrDefault(""))
                // Opened after main went red too (review finding), as FixOpen dates its pull request: a feature the
                // owner opened before is no fix. Merges the owner already heard about as its own are in Landed (below).
                && f.CreatedAt is { } opened && opened > red.At
                && !red.Landed.Contains(f.Link.Key)
                && flying.Any(x => x.Task.Id == owner && x.Link.Key == f.Link.Key && !IsDeployOf(x.Task, f.Link)))
            .DistinctBy(f => f.Link.Key)
            .OrderBy(f => f.Link.Key, StringComparer.Ordinal)
            .ToArray();

    // What the owner hears when its fix merged and main is still red (report #122). The status line is named because it
    // was the visible symptom: "waiting for main's Build" for a Build that had already failed.
    static string StillRedText(RedMain red, IReadOnlyList<PullFacts> landed, string sharers = "") =>
        $"Main is still red after your fix: {Joined(landed.Select(f => f.Link.Label).ToArray())} merged into {red.Branch}, and the run "
        + $"on {Short(red.Head)}, which carries it, failed: {RedWords(red)}. Compare these failures with what your fix fixed "
        + "(gh run view <run id> --log-failed). You still own main's fix, and the other tasks still leave it to you: fix what "
        // Not "even when another merge caused it" any more (Deskbar task 60b2b3bd): the merges that landed on the red main
        // are told how to take what they broke (OntoHint), so the owner leaves that to them once one does.
        + $"fails now in another pull request of its own off {red.Branch}. If a failure is new and a merge that landed on the red "
        + "main caused it, its task is told how to take it (task red-main take): leave it to that task once it does; until then "
        + "it stays yours. Update your task's "
        + "status line, which no longer waits for main's build."
        // Report #139: a failure a sharer's merge caused is that task's to fix, not the owner's to redo.
        + (sharers.Length > 0 ? $" Leave to {sharers} the failures its merge caused: it fixes that part (task red-main share)." : "")
        // Report #171: a fix that lands can bare failures of other merges, which no task was asked about.
        + HandBackHint;

    // A TASK WHOSE MERGE WAITS ON THE RED MAIN (Deskbar-reports #123, task 66341b34). The user: Deskbar should be
    // "reporting to all tasks that depend on those releases". While personalized-health's main was red for seven hours on
    // 2026-12-15, more than ten merges landed on it and none of them released; the tasks that merged them were never told
    // so, since the red main only spoke to tasks whose own checks failed (FailureRoles) or whose merge's run the follow
    // saw fail (RedRunOnMain), and that Build aborts itself, so the follow saw "cancelled" and kept looking for the run that
    // took over, for up to three hours.
    //
    // So every poll with a red main also looks for the merged pull requests of tasks in flight that wait on it: merged on
    // the red branch at or after main went red (their change sits on a red main), or still followed by the watch (merged
    // just before, its runs not finished). Each is told once that main is red, who owns the fix, and that its release
    // waits for the green, and goes on the waiting list as a merged waiter (StoodDown.Merged), so the green nudge tells it
    // to carry on after its merge (GreenNudges). Not the owner or the awaited culprit (the fix is theirs), not a pull
    // request someone else opened, not a deploy pull request (a deploy is not released from main). A snoozed task goes on
    // the list without the red nudge, so it hears the green; a task already nudged in this poll hears no second message.
    //
    // A MERGE ONTO A RED MAIN CAN BREAK IT AGAIN (Deskbar task 60b2b3bd, 2026-12-18). personalized-health's main had been
    // red since 07:10Z, owned by task 9ba1060d, on tests that changed from run to run. At 09:55Z thirteen merges landed in
    // one burst; each was told at once that it merged onto the red main and to leave main's failure to 9ba1060d, since a
    // merge after the red "cannot have broken it". The run that carried the burst (50271019561, Build aborts itself) then
    // failed on a NEW test, EnumBadgeTests, broken by PR 1781's SymptomSeverity enum (task 45fc8be9). The red main was
    // carried to that head with its old owner, so 9ba1060d fixed another task's break (PR 1784) and 45fc8be9, which had
    // the context, was never asked to look. A merge after the red cannot have caused the FIRST red, but it can cause what
    // fails now.
    // So a merge onto the red main is told only once main's head is red again (redNow): main's head at that poll contains
    // every merge the same answer reports merged, so the run that is red there tested it. The text then asks it to
    // compare what fails with what its merge changed, and to take or share the fix if its merge broke it (OntoHint). Still
    // one message per merge, only later: while main's head is still building (or cancelled by a newer merge) it waits a
    // poll; should main go green first it is never told, and its own follow carries on as on a green main.
    static (Maybe<RedMain> Red, IReadOnlyList<WatchNudge> Nudges) ReleaseBlocked(RepoWatchState state, TaskBoard board, string repository,
        RedMain red, IReadOnlyList<(TaskItem Task, PullRequestLink Link)> flying, IReadOnlyList<PullFacts> facts, IReadOnlySet<Guid> nudgedNow,
        bool redNow = true, DateTimeOffset? now = null)
    {
        // NOBODY OWNS THE FIX YET (review finding): "leave it to the owner" would name nobody, and a merged waiter on the
        // list could then be handed the fix by the heir rule though its merge came after the red (task 3a29edc2). Told
        // once an owner or an awaited culprit exists, since this runs every poll.
        if (red.Owner.HasNoValue && red.Awaits.HasNoValue) return (red, []);
        var followed = state.Following
            .Where(m => RepositoryOf(m.Link) == repository && m.Base == red.Branch)
            .Select(m => (m.TaskId, m.Link.Key))
            .ToHashSet();
        // A MERGE THE RED RUN CARRIED (Deskbar-reports #135): one merged BEFORE main went red and still followed is in the
        // run that went red, when the workflow cancels older runs for newer merges (personalized-health's Build, which also
        // aborts itself, so its follow sees "cancelled" and never ends red). It may be the merge that broke main, so it is
        // told how to take the fix, not that it merged onto a red main.
        var carried = facts
            .Where(f => f.State == PullRequestState.Merged && f.BaseRef == red.Branch && f.MergedAt is { } at && at < red.At)
            .Select(f => f.Link.Key)
            .ToHashSet();
        // WHEN A MERGE ONTO THE RED MAIN IS TOLD (task 60b2b3bd, review findings): once main's head is red (redNow), or
        // once OntoWait has passed since it merged. A head that never runs the red check again (a docs-only merge last in a
        // burst skips the build) must not leave the merge untold, its release silently waiting; then it hears the plain
        // "its release waits", without the hint, since no red run is known to have tested it.
        bool Due(PullFacts f) => redNow || now is not { } at || f.MergedAt is not { } merged || at - merged >= OntoWait;
        var due = facts.Where(f => f.State == PullRequestState.Merged && f.BaseRef == red.Branch && Due(f)).Select(f => f.Link.Key).ToHashSet();
        var blocked = facts
            .Where(f => f.State == PullRequestState.Merged && f.BaseRef == red.Branch && f.ViewerDidAuthor)
            .SelectMany(f => flying
                .Where(x => x.Link.Key == f.Link.Key && !IsDeployOf(x.Task, f.Link)
                    && (f.MergedAt is { } at && at >= red.At || followed.Contains((x.Task.Id, f.Link.Key))))
                .Select(x => new StoodDown(x.Task.Id, x.Link) { Merged = true }))
            .Where(s => s.TaskId != red.Owner.GetValueOrDefault() && s.TaskId != red.Awaits.GetValueOrDefault() && !red.Sharers.Contains(s.TaskId)
                // A waiter told about its OPEN pull request, which has merged since (review finding): it was told to compare
                // a pull request's failure, never that its merge may have broken main, so it is told now as a merge onto
                // the red main. Its entry is marked merged below in the same poll, so it hears this once.
                && !red.Told.Any(t => t.TaskId == s.TaskId && t.Link.Key == s.Link.Key && (t.Merged || !due.Contains(t.Link.Key))))
            .DistinctBy(s => (s.TaskId, s.Link.Key))
            // A merge onto the red main waits until a red run on main's head has tested it (task 60b2b3bd, above): only
            // then can it be told whether what fails may be its own. One the red run already carried is told at once.
            .Where(s => due.Contains(s.Link.Key) || carried.Contains(s.Link.Key))
            .ToArray();
        // A waiter told about its open pull request, which merged since (review finding): at green it is told to carry on
        // after its merge, not to rerun a merged pull request's checks. Marked when it is due (above), the poll it is told.
        red = red with { Told = red.Told.Select(t => !t.Merged && due.Contains(t.Link.Key) ? t with { Merged = true } : t).Distinct().ToValueList() };
        if (blocked.Length == 0) return (red, []);
        var owner = OwnerWords(board, red);
        var nudges = blocked
            .Where(s => !nudgedNow.Contains(s.TaskId) && board.Tasks.FirstOrDefault(t => t.Id == s.TaskId) is { IsSnoozed: false })
            .GroupBy(s => s.TaskId)
            .Select(g => (g, Carried: g.Where(s => carried.Contains(s.Link.Key)).Select(s => s.Link.Label).Distinct().ToArray(),
                Onto: g.Where(s => !carried.Contains(s.Link.Key)).Select(s => s.Link.Label).Distinct().ToArray()))
            .Select(x => new WatchNudge(x.g.Key,
                $"Main is red: {RedWords(red)}, and {owner} owns its fix. "
                + (x.Onto.Length > 0 ? $"{Joined(x.Onto)} merged onto that red {red.Branch}, {(redNow ? "and the run that is red now carries it, " : "")}so its release waits until main is green again. " : "")
                + (x.Carried.Length > 0 ? $"{Joined(x.Carried)} merged just before main went red, so the run that went red may carry it, and its release waits until main is green again. " : "")
                + "Leave main's failure to that task "
                + "and say on your task's status line that it waits for the red main; Deskbar tells you when main is green again."
                // Carried: the run that went red may hold it (report #135). Only onto the red main: the run that is red now
                // tested it, and what fails may have changed since main first went red (task 60b2b3bd).
                + (x.Carried.Length > 0 ? TakeHint(owner) : redNow ? OntoHint(owner, red) : ""))
            {
                PullRequests = x.g.Select(s => s.Link.Key).Distinct().Order(StringComparer.Ordinal).ToValueList(),
            })
            .ToArray();
        // Distinct: a waiter whose open pull request merged is on Told already, marked merged above.
        return (red with { Told = red.Told.Concat(blocked).Distinct().ToValueList() }, nudges);
    }

    /// <summary>
    /// What one poll does to the repository's red main (Deskbar task fdf06e82): starts one when main's head has a failed
    /// check (the owner a breaker from the merge follow, if one is waiting), carries it to a newer red head, ends it when
    /// main is green again, and drops an owner that left flight. The nudges are for the owner a breaker gave, the tasks
    /// whose checks had already failed when main went red, and (at green) everyone who was told to wait.
    /// </summary>
    static RedMainStep MainStep(RepoWatchState state, TaskBoard board, string repository, Maybe<MainFacts> main,
        IReadOnlyList<(TaskItem Task, PullRequestLink Link)> flying, IReadOnlyList<PullFacts> facts, Func<PullFacts, bool> toldNow, DateTimeOffset now)
    {
        // The red main's own step, then the merged work it holds back (report #123, ReleaseBlocked): a red main still there
        // after this poll tells each task whose merge waits on it, once, and puts it on the waiting list for the green.
        var step = Released(board, RedStep(state, board, repository, main, flying, facts, toldNow, now));
        if (step.Red.HasNoValue) return step;
        // redNow: main's head failed in this poll, so the run that is red tested every merge this answer reports (task 60b2b3bd).
        // Its OWN run (task b2b6e226's review, RanOn): a red run borrowed from below the head did not test the head's merge.
        var redNow = main.HasValue && FailedOn(main.Value).Any(c => RanOn(main.Value, c) == main.Value.Head);
        var (red, blocked) = ReleaseBlocked(state, board, repository, step.Red.Value, flying, facts, step.Nudges.Select(n => n.TaskId).ToHashSet(), redNow, now);
        return new(red, [.. step.Nudges, .. blocked], step.Breakers);
    }

    static RedMainStep RedStep(RepoWatchState state, TaskBoard board, string repository, Maybe<MainFacts> main,
        IReadOnlyList<(TaskItem Task, PullRequestLink Link)> flying, IReadOnlyList<PullFacts> facts, Func<PullFacts, bool> toldNow, DateTimeOffset now)
    {
        var known = state.RedMains.TryGetValue(repository, out var saved) ? Maybe.From(saved) : Maybe<RedMain>.None;
        if (main.HasNoValue) return new(known, [], state.Breakers);
        var head = main.Value;
        var failed = FailedOn(head);
        // A RED MAIN NOT SEEN LATELY (the repository was not polled for half an hour: Deskbar restarted, the PC slept, gh
        // failed, or no task there was in flight). It used to be dropped whatever main looked like now (review finding:
        // "an entry left from yesterday would tell green again to long-gone waiters"), and that dropped the waiting list
        // with it, so tasks still waiting on main never heard it turn green (task 53e2e06b). The waiters' worry is answered
        // where they are told: GreenNudges and the heir only reach tasks still in flight, and a waiter in flight still
        // waits. What is left of the finding is "a new, different red carried without its owner": so a stale red main is
        // the same red only while main's head is the one it was last seen red at (a restart's minute, a night asleep with
        // nothing merged) and fails one of its checks. Red at a newer head (review finding: in a one-check repository a
        // red main left from last week would swallow this week's red on the same "build", and Breaking, dating the break
        // from the old At, would never find this week's culprit) or on other checks starts afresh, with its own owner and
        // nudges, and takes the old waiting list along (they still wait for a green main). Green or still running is the
        // same red main either way. A default branch that changed name drops it (review finding: saved, it would
        // otherwise sit on the old branch for good and keep every red on the new one from being seen).
        var fresh = state.LastSuccess.TryGetValue(repository, out var last) && now - last <= RedMainFresh;
        var afresh = known.HasValue
            && (known.Value.Branch != head.Branch
                || !fresh && failed.Count > 0 && (RedAt(head, failed) != known.Value.Head || !failed.Any(c => known.Value.Checks.Any(k => Overlaps(c.Name, k)))));
        var was = afresh ? Maybe<RedMain>.None : known;
        var earlier = afresh ? known.Value.Told : [];
        // A main seen passing with nothing failing clears its branch's breaker (review finding): a merge whose run failed
        // while main's head had moved on, and whose failure never showed on main, must not own an unrelated red an hour later.
        var breakers = failed.Count == 0 && head.Checks.Any(c => c.State == CheckState.Passed)
            ? state.Breakers.Where(kv => kv.Key != BreakerKey(repository, head.Branch)).ToDictionary()
            : state.Breakers;

        if (was.HasValue)
        {
            var red = was.Value;
            if (GreenFor(red, head)) return new(Maybe<RedMain>.None, GreenNudges(board, red, head), breakers);
            var carried = red with
            {
                // A newer red head: the latest failure is the one to look at. The checks add up, so main is green only once
                // one of them passes with nothing failing and none of them still running.
                // The commit whose run failed (RedAt), not a docs-only commit on top of it (task b2b6e226's review).
                Head = failed.Count > 0 ? RedAt(head, failed) : red.Head,
                Url = failed.Count > 0 ? failed[0].Url : red.Url,
                Checks = red.Checks.Concat(failed.Select(c => c.Name)).Distinct().ToValueList(),
                // Failed on a newer commit: what fails may have changed, so the owner may ask the others again (report #171).
                HandedBack = failed.Count > 0 && RedAt(head, failed) != red.Head ? [] : red.HandedBack,
                // Whether it still holds merges back (RepoWatch.RedMainHold.cs): not once its check is gone from main.
                Faded = HasFaded(red, head),
            };
            if (carried.Owner.HasValue && IsFlying(board, carried.Owner.Value))
            {
                var ownerId = carried.Owner.Value;
                // THE OWNER'S FIX LANDED AND MAIN IS STILL RED (report #122): told once per fix; the newer news replaces a
                // held nudge, since it says everything the older one did. Nothing landed: a held nudge goes out as before.
                var landed = failed.Count > 0 ? FixLanded(carried, ownerId, flying, facts, head) : [];
                var marked = carried with { Landed = carried.Landed.Concat(landed.Select(f => f.Link.Key)).Distinct().ToValueList() };
                var text = landed.Count > 0 ? Maybe.From(StillRedText(marked, landed, SharerWords(board, marked))) : carried.Held;
                return text.HasNoValue ? new(marked, [], breakers)
                    // An owner asking the user hears it once the question is answered (HeldWhileAsking).
                    : Asking(board, ownerId) ? new(marked with { Held = text }, [], breakers)
                    : new(marked with { Held = Maybe<string>.None }, [new WatchNudge(ownerId, text.Value) { MainIsRed = true }], breakers);
            }
            // The owner left flight (closed, Done, between runs), or nobody owned it: the task whose merge broke main takes
            // the fix if one can be found now (report #70: its task may have been snoozed when main went red), or else a
            // task already told to wait (review finding: the waiting ones were told to push nothing, so no fresh failure
            // would ever hand it on).
            var culprit = Breaking(flying, facts, red.Branch, carried.Checks, now, red.At);
            // A culprit that cannot own it yet (snoozed) is waited for (review finding): Owner stays empty with Awaits naming
            // it, so no unrelated task takes the fix meanwhile, and this branch hands it over the poll its snooze ends.
            if (culprit.HasValue && !CanOwn(board, culprit.Value.TaskId))
                return new(carried with { Owner = Maybe<Guid>.None, Awaits = culprit.Value.TaskId }, [], breakers);
            // A sharer (report #139) comes before the waiting tasks: it already works on main's red.
            var sharer = carried.Sharers.Where(id => CanOwn(board, id)).Select(id => (Guid?)id).FirstOrDefault();
            // THE FIX TASK DESKBAR STARTED (task adf1e10d, FixTasksWanted) comes after the culprit and a sharer, which know
            // the merge, and before the tasks told to wait, which were told to push nothing about it. Its session takes a
            // minute or so to join: until then it is awaited (Awaits), so neither a waiting task nor the first new failure
            // (FailureRoles) takes the fix from under it. One that was closed or marked Done is not awaited any more, and
            // no second one is made for the same red main (FixTask stays set).
            var fixTask = carried.FixTask.Where(id => Awaitable(board, id, now));
            var fixer = fixTask.Where(id => CanOwn(board, id));
            if (culprit.HasNoValue && sharer is null && fixTask.HasValue && fixer.HasNoValue)
                return new(carried with { Owner = Maybe<Guid>.None, Awaits = fixTask.Value }, [], breakers);
            var heir = culprit.HasValue ? culprit.Value.TaskId
                : sharer ?? (fixer.HasValue ? fixer.Value : carried.Told.FirstOrDefault(s => CanOwn(board, s.TaskId))?.TaskId);
            if (heir is not { } next) return new(carried with { Owner = Maybe<Guid>.None, Awaits = Maybe<Guid>.None }, [], breakers);
            var inherited = carried with
            {
                Owner = next, Awaits = Maybe<Guid>.None, Held = Maybe<string>.None, Told = carried.Told.Where(s => s.TaskId != next).ToValueList(),
                Sharers = carried.Sharers.Where(id => id != next).ToValueList(),
                // Its merges it waited with were never a fix (review finding): FixLanded must not call them "your fix".
                Landed = carried.Landed.Concat(carried.Told.Where(s => s.TaskId == next && s.Merged).Select(s => s.Link.Key)).Distinct().ToValueList(),
            };
            var heirText = culprit.HasValue
                ? $"Main is still red: {RedWords(inherited)}, and {BrokeWords(culprit.Value.Merge)}, so you own its fix. {OwnerDuty(head.Branch)}"
                : fixer.HasValue && fixer.Value == next
                ? $"Main is red: {RedWords(inherited)}. Deskbar started your task to fix it, since no task could own the fix, and your "
                  + $"task owns it now. {OwnerDuty(head.Branch)}"
                : $"Main is still red: {RedWords(inherited)}, and no task owns its fix any more, so you do now. {OwnerDuty(head.Branch)}";
            // The sharers left (report #139) keep their parts, so the heir leaves those to them.
            heirText += SharerWords(board, inherited) is { Length: > 0 } left ? $" Leave to {left} the failures its merge caused: it fixes that part." : "";
            // An heir that is asking the user hears it once the question is answered (HeldWhileAsking).
            return Asking(board, next)
                ? new(inherited with { Held = heirText }, [], breakers)
                : new(inherited, [new WatchNudge(next, heirText) { MainIsRed = true }], breakers);
        }

        if (failed.Count == 0) return new(was, [], breakers);

        // Main just went red. A merge whose run failed a little earlier (the follow saw it before this poll saw main) owns it.
        var breaker = breakers.TryGetValue(BreakerKey(repository, head.Branch), out var b) && now - b.At <= BreakerFor && CanOwn(board, b.TaskId)
            ? Maybe.From(b.TaskId)
            : Maybe<Guid>.None;
        // The other merges the breaker's red run carried (report #135, Breaker.Others) wait for the breaker's fix.
        // Whether or not the breaker can own it (review finding: a snoozed breaker must not lose the waiting list it promised).
        var carriedToo = breakers.TryGetValue(BreakerKey(repository, head.Branch), out var kept) && now - kept.At <= BreakerFor
            ? kept.Others.Where(s => IsFlying(board, s.TaskId)).ToArray()
            : [];
        // The tasks whose own pull request on this branch had already failed, and is not being told of a failure in this
        // same poll (Poll's failure text covers those).
        var alreadyFailing = facts
            .Where(f => f.State == PullRequestState.Open && f.BaseRef == head.Branch && f.Checks == HeadChecks.Failure && !toldNow(f))
            .SelectMany(f => flying.Where(x => x.Link.Key == f.Link.Key && !IsDeployOf(x.Task, f.Link) && !x.Task.IsSnoozed))
            .DistinctBy(x => (x.Task.Id, x.Link.Key))
            .ToArray();
        // Without a breaker (a person merged, the follow had ended, or Deskbar restarted while main was red), the task whose
        // tracked merge failed the same check owns it (report #70, Breaking); only when there is none does the first of
        // the already-failing tasks take the fix (review finding: telling them all to wait left main with nobody fixing it).
        // A culprit that cannot own the fix yet (snoozed) is awaited rather than passed over (review finding): handing the
        // fix to the first failing task then would be the report's mistake again, and nothing would hand it back later.
        var suspect = breaker.HasValue ? Maybe<(Guid TaskId, PullFacts Merge)>.None : Breaking(flying, facts, head.Branch, failed.Select(c => c.Name).ToArray(), now, now);
        var broke = suspect.HasValue && CanOwn(board, suspect.Value.TaskId) ? suspect : Maybe<(Guid TaskId, PullFacts Merge)>.None;
        // A red seen afresh (a newer red head after a gap in polling) keeps the fix task Deskbar made for the older one
        // (task adf1e10d's review: dropping it made a second task while the first still worked): awaited, and handed the
        // fix the next poll, when nothing else here owns it; recorded either way, so no second one is made.
        var earlierFix = afresh ? known.Value.FixTask.Where(id => Awaitable(board, id, now)) : Maybe<Guid>.None;
        var suspectAwaits = suspect.HasValue && broke.HasNoValue ? Maybe.From(suspect.Value.TaskId) : Maybe<Guid>.None;
        var firstFailing = alreadyFailing.Select(x => x.Task.Id).Where(id => CanOwn(board, id)).Select(id => Maybe.From(id)).FirstOrDefault();
        var owner = breaker.HasValue ? breaker : broke.HasValue ? broke.Value.TaskId : suspectAwaits.HasValue || earlierFix.HasValue ? Maybe<Guid>.None : firstFailing;
        var awaits = owner.HasNoValue && suspectAwaits.HasNoValue ? earlierFix : suspectAwaits;
        var waiting = alreadyFailing.Where(x => x.Task.Id != owner.GetValueOrDefault() && x.Task.Id != awaits.GetValueOrDefault()).ToArray();
        var started = new RedMain(head.Branch, RedAt(head, failed), failed.Select(c => c.Name).Distinct().ToValueList(), failed[0].Url, now)
        {
            Head = RedAt(head, failed),
            Owner = owner,
            Awaits = awaits,
            FixTask = earlierFix,
            // The tasks waiting on an older red main seen afresh (above) keep waiting, now for this one's green.
            Told = waiting.Select(x => new StoodDown(x.Task.Id, x.Link))
                .Concat(carriedToo.Where(s => s.TaskId != owner.GetValueOrDefault() && s.TaskId != awaits.GetValueOrDefault()))
                .Concat(earlier.Where(s => IsFlying(board, s.TaskId) && s.TaskId != owner.GetValueOrDefault() && s.TaskId != awaits.GetValueOrDefault()))
                .Distinct()
                .ToValueList(),
        };
        // The culprit whose fix is already open is not told (report #80, FixOpen): after a restart this branch runs again for
        // a main that has been red for hours.
        var fixOpen = broke.HasValue && broke.Value.Merge.MergedAt is { } brokeAt && FixOpen(flying, facts, broke.Value.TaskId, head.Branch, brokeAt);
        var ownerNudge = owner
            .Where(_ => !fixOpen)
            .Map(id => new WatchNudge(id, breaker.HasValue
                ? $"Main is red: {RedWords(started)}, the failure your merge's run found. You own its fix. {OwnerDuty(head.Branch)}{OwnerCheck}"
                : broke.HasValue
                ? $"Main is red: {RedWords(started)}, and {BrokeWords(broke.Value.Merge)}, so you own its fix. {OwnerDuty(head.Branch)}{OwnerCheck}"
                : $"Main is red: {RedWords(started)}, and no task owned its fix yet, so you do; your pull request's checks failed earlier, "
                  + $"maybe on the same failure. {OwnerDuty(head.Branch)}") { MainIsRed = true })
            .ToList();
        var waitNudges = waiting
            .GroupBy(x => x.Task.Id)
            .Select(g => new WatchNudge(g.Key,
                $"Main is red: {RedWords(started)}, and {OwnerWords(board, started)} owns its fix. The checks on {Joined(g.Select(x => x.Link.Label).Distinct().ToArray())} "
                + "failed earlier: if that failure is main's, leave it alone and start no watch; Deskbar tells you when main is green again. "
                + "A failure of your own you still fix as usual.")
            {
                PullRequests = g.Select(x => x.Link.Key).Distinct().Order(StringComparer.Ordinal).ToValueList(),
            });
        // HELD WHILE ASKING (task 78a8fdf9): an owner whose task has an open question keeps its nudge on the red main
        // instead of hearing it now; the carried branch above sends it the poll after the question is answered.
        var held = ownerNudge.Where(n => Asking(board, n.TaskId)).Select(n => n.Text).Select(Maybe.From).FirstOrDefault();
        return new(started with { Held = held }, [.. ownerNudge.Where(n => !Asking(board, n.TaskId)), .. waitNudges], breakers.Where(kv => kv.Key != BreakerKey(repository, head.Branch)).ToDictionary());
    }

    // THE MERGE THAT BROKE MAIN, READ FROM GITHUB (report #70, 2026-12-12). The breaker above exists only while a merge
    // follow is running, in memory. CRM2Alta.API's main went red at 38f81c2, the merge of its #316 on 2026-12-11, before
    // Deskbar tracked red mains at all; when 2.6.206 first saw main red there was no breaker, so the first task whose pull
    // request failed took the fix: d70e5ff8, whose pull request had nothing to do with it, while 23a5b50e, the task that
    // merged #316 and was already asking the user about the missing image, was never told. Yet the poll already asks about
    // #316 every minute, since a merged pull request of an open task stays in flight. So the query now also reads each
    // merged pull request's mergedAt and merge commit's checks, and this picks the task whose merge most likely broke main:
    //   * a merge on this branch whose merge commit FAILED one of the checks that are red on main now, merged within
    //     BreakingFor (a merge from weeks ago that failed a then-fixed "build" is not today's red);
    //   * after the last tracked merge whose merge commit PASSED one of those checks and failed none of them (main was
    //     green after that one, so nothing merged before it broke main; review finding: a merge that passed "build" but
    //     failed "publish" is the culprit of a main red on both, not proof of a green main);
    //   * the EARLIEST such merge, since later merges onto a red main fail the same check without being the cause
    //     (CRM2Alta's #317, 545bf16, the next morning). Only that earliest one, and its task whether or not it can own the
    //     fix right now: a snoozed one is awaited by MainStep (RedMain.Awaits), never passed over for a later merge that
    //     only inherited the red. A task between runs or closed is not in flight, so its merge is not asked about at all.
    // A merge nobody tracks (a person's, or a task long closed) is not seen, so its successors can still be picked: one
    // that failed the same check is a far better guess than a pull request that is still open.
    //
    // redSince is when main was first seen red (RedMain.At; now for a red seen afresh): a merge after it landed on a main
    // that was already red, so it cannot have broken it (task 3a29edc2). This matters most for a run that aborts itself:
    // only main's head carries the steps that make it red (MainChecksFragment), so once a later merge sits on top, the
    // merge that really broke main reads only "cancelled" and the later one, failing the same test, would look like the
    // first to fail. Known gap: a red seen afresh after a restart, with two such merges already on main, still names the
    // later one.
    static Maybe<(Guid TaskId, PullFacts Merge)> Breaking(IReadOnlyList<(TaskItem Task, PullRequestLink Link)> flying,
        IReadOnlyList<PullFacts> facts, string branch, IReadOnlyCollection<string> red, DateTimeOffset now, DateTimeOffset redSince)
    {
        var merged = facts
            .Where(f => f.State == PullRequestState.Merged && f.BaseRef == branch && f.MergedAt is { } at && now - at <= BreakingFor
                && at <= redSince)
            .DistinctBy(f => f.Link.Key)
            .ToArray();
        var greenAfter = merged
            // A pass covers a red check, a failure overlaps one (JobOf, reports #160 and #161).
            .Where(f => f.MergeChecks.Any(c => c.State == CheckState.Passed && red.Any(n => Covers(c.Name, n)))
                && !f.MergeChecks.Any(c => c.State == CheckState.Failed && red.Any(n => Overlaps(c.Name, n))))
            .Select(f => f.MergedAt!.Value)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();
        return merged
            .Where(f => f.MergedAt!.Value > greenAfter && f.MergeChecks.Any(c => c.State == CheckState.Failed && red.Any(n => Overlaps(c.Name, n))))
            .OrderBy(f => f.MergedAt!.Value)
            .Take(1)
            .SelectMany(f => flying
                .Where(x => x.Link.Key == f.Link.Key && !IsDeployOf(x.Task, f.Link))
                .Select(x => Maybe.From((x.Task.Id, f))))
            .FirstOrDefault();
    }

    // How far back Breaking looks for the merge that broke main (report #70): a red main is fixed within days, and a
    // merged pull request of a task left open for weeks must not own a red it had no part in.
    static readonly TimeSpan BreakingFor = TimeSpan.FromDays(7);

    // What the task whose merge broke main is told (report #70): which merge, so its session can check the claim at once.
    static string BrokeWords(PullFacts merge) =>
        $"the run on your merge of {merge.Link.Label} ({Short(merge.MergeCommit.GetValueOrDefault(""))}) failed the same check";

    // How recent the repository's last poll must be for its red main to be carried whatever main looks like now (see
    // MainStep): polls come each minute, so half an hour rides out gh trouble. Older, a red on other checks starts afresh.
    static readonly TimeSpan RedMainFresh = TimeSpan.FromMinutes(30);

    // The key of a breaker: per repository AND branch, so a stacked pull request's red run (its base a feature branch)
    // cannot overwrite main's breaker (review finding).
    static string BreakerKey(string repository, string branch) => $"{repository}|{branch}";

    // Main is green again: everyone told to wait, and the owner, hears it once. Only tasks still in flight.
    // A MERGED PULL REQUEST WAITED TOO (task 53e2e06b): a task whose merge's run failed on the red main (RedRunOnMain,
    // StoodDown.Merged) has nothing to rerun; its change is on the green main, and what follows its merge (main's build,
    // the release, the deploy) goes on from here, so it is told that instead of the update-branch command. Both end
    // with the status line, which on 2026-12-14 still named the red main on a dozen tasks after it was fixed.
    const string StatusLineToo = " Update your task's status line if it still names the red main.";

    static IReadOnlyList<WatchNudge> GreenNudges(TaskBoard board, RedMain red, MainFacts head)
    {
        // The checks that passed, by the name they ran under now (a matrix job's may differ from the red one's, Covers).
        // The pass further down when that is what ended it: the last few commits may hold no pass of the red check at all.
        var passing = GreenBelow(red, head) is { Count: > 0 } below ? below : PassedSince(red, head);
        var passed = Joined(passing.Select(c => c.Name).Distinct().ToArray());
        // The commit whose run passed (RanOn, task b2b6e226's review): a docs-only head on top of it ran nothing.
        var at = passing.FirstOrDefault() is { } pass ? RanOn(head, pass) : head.Head;
        var green = $"Main is green again: {passed} passed on {red.Branch} at {Short(at)}.";
        var waiting = red.Told
            .Where(s => IsFlying(board, s.TaskId))
            .GroupBy(s => s.TaskId)
            .Select(g => new WatchNudge(g.Key, green + " " + string.Join(" ", g
                    .GroupBy(s => s.Link.Key)
                    .Select(l => (Link: l.First().Link, Merged: l.Any(s => s.Merged)))
                    .Select(x => x.Merged
                        ? $"{x.Link.Label} is merged, so the green {red.Branch} carries it: carry on with what follows its merge (its release or deploy), "
                          + "as your briefing says."
                        : $"If {x.Link.Label} is still open and failed only on main's failure, rerun its checks on the fixed {red.Branch}: "
                          + $"gh pr update-branch {x.Link.Number} --repo {x.Link.Owner}/{x.Link.Repo} --rebase (GitHub rebases it on its side; pull before you work on the branch again). "
                          + "Deskbar tells you when its checks finish."))
                + StatusLineToo)
            {
                PullRequests = g.Select(s => s.Link.Key).Distinct().Order(StringComparer.Ordinal).ToValueList(),
            });
        var owner = red.Owner.HasValue && IsFlying(board, red.Owner.Value) && red.Told.All(s => s.TaskId != red.Owner.Value)
            ? [new WatchNudge(red.Owner.Value, green + " You owned its fix: if your fix is not what turned it green (a flaky test, another merge), "
                + "say so on your task, and carry on as the briefing says." + StatusLineToo)]
            : Array.Empty<WatchNudge>();
        // The sharers (report #139) fixed a part of it; each hears it once, unless it is also waiting.
        var sharers = red.Sharers
            .Where(id => (red.Owner.HasNoValue || id != red.Owner.Value) && IsFlying(board, id) && red.Told.All(s => s.TaskId != id))
            .Distinct()
            .Select(id => new WatchNudge(id, green + " You fixed a part of it: if your fix is not what turned that part green, say so on "
                + "your task, and carry on as the briefing says." + StatusLineToo));
        // The fix task Deskbar started (task adf1e10d) that was never handed the fix (still awaited) hears it too.
        var fixTask = red.FixTask
            .Where(id => (red.Owner.HasNoValue || id != red.Owner.Value) && !red.FixTaskReleased && IsFlying(board, id) && red.Told.All(s => s.TaskId != id))
            .Select(id => new WatchNudge(id, green + " Deskbar started your task to fix it, and nothing is left to fix: say so on your task "
                + "and mark it done." + StatusLineToo))
            .ToList();
        return [.. waiting, .. owner, .. sharers, .. fixTask];
    }

    // What a task whose pull request just failed is to the red main: it took the fix in this poll, it already owned it,
    // or it waits for the owner.
    enum RedRole { Took, Owns, Waits, Shares }

    /// <summary>
    /// The red main's say on the failures Poll tells in this poll (Deskbar task fdf06e82): for each task and pull request
    /// whose checks just failed on the red branch, whether it owns main's fix (it already did, or nobody did and it can)
    /// or should leave main's failure to the owner, and the red main with its owner and waiting list updated. Taken in
    /// the order given, so the first failing task becomes the owner and the rest wait.
    /// </summary>
    static (Maybe<RedMain> Red, IReadOnlyDictionary<(Guid, string), RedRole> Roles) FailureRoles(Maybe<RedMain> red, TaskBoard board,
        IEnumerable<(TaskItem Task, PullFacts Facts)> failing)
    {
        if (red.HasNoValue) return (red, new Dictionary<(Guid, string), RedRole>());
        var (next, roles) = failing
            .Where(x => x.Facts.BaseRef == red.Value.Branch && !IsDeployOf(x.Task, x.Facts.Link))
            .Aggregate((Red: red.Value, Roles: ImmutableDictionary<(Guid, string), RedRole>.Empty), (acc, x) =>
            {
                var key = (x.Task.Id, x.Facts.Link.Key);
                // Not while a culprit is awaited (report #70): the fix is that task's once its snooze ends.
                if (acc.Red.Owner.HasNoValue && acc.Red.Awaits.HasNoValue && CanOwn(board, x.Task.Id))
                    return (acc.Red with { Owner = x.Task.Id, Sharers = acc.Red.Sharers.Where(id => id != x.Task.Id).ToValueList() },
                        acc.Roles.SetItem(key, RedRole.Took));
                if (acc.Red.Owner.HasValue && acc.Red.Owner.Value == x.Task.Id)
                    return (acc.Red, acc.Roles.SetItem(key, RedRole.Owns));
                // A sharer (report #139) fixes a part of main's red, so it is not put on the waiting list.
                if (acc.Red.Sharers.Contains(x.Task.Id))
                    return (acc.Red, acc.Roles.SetItem(key, RedRole.Shares));
                var stood = new StoodDown(x.Task.Id, x.Facts.Link);
                return (acc.Red with { Told = acc.Red.Told.Contains(stood) ? acc.Red.Told : acc.Red.Told.Append(stood).ToValueList() },
                    acc.Roles.SetItem(key, RedRole.Waits));
            });
        return (Maybe.From(next), roles);
    }

    // The failure text while main is red (Deskbar task fdf06e82), in place of ChecksText's "fix it and push".
    static string RedFailureText(PullFacts f, TaskBoard board, RedMain red, RedRole role)
    {
        var failedOn = $"A check failed on {f.Link.Label} (head {Short(f.HeadCommit)}): {f.Link.Url}/checks.";
        if (role == RedRole.Shares)
            return $"{failedOn} Main is red as well: {RedWords(red)}. You fix a part of it alongside {OwnerWords(board, red with { Sharers = [] })}: "
                + $"compare your failure with main's once (gh pr checks {f.Link.Number} --repo {f.Link.Owner}/{f.Link.Repo}, then gh run view <run id> --log-failed). "
                + "A failure your merge caused, or one of the pull request's own, you fix here as usual; one the owner's merge caused you leave to it.";
        return role != RedRole.Waits
            ? $"{failedOn} Main is red too: {RedWords(red)}, and {(role == RedRole.Took ? "no task owned its fix yet, so you do" : "you own its fix")}. "
              + OwnerDuty(red.Branch) + $" A failure of {f.Link.Label}'s own you fix here as usual."
            : $"{failedOn} Main is red as well: {RedWords(red)}, and {OwnerWords(board, red)} owns that fix. "
              + $"Compare your failure with main's once (gh pr checks {f.Link.Number} --repo {f.Link.Owner}/{f.Link.Repo}, then gh run view <run id> --log-failed): "
              + "if it is the same failure, leave it alone and start no watch; Deskbar tells you when main is green again. "
              + "If it is a different failure, fix it and push as usual.";
    }

    /// <summary>
    /// What a failed run on a followed merge means for the repository's red main (Deskbar task fdf06e82), and the words it
    /// adds to the follow's red text. Main already red on that branch: with no owner, or this task as owner, the task owns
    /// the fix; with another owner it is told to leave it and is remembered for green. Main not seen red yet (the poll
    /// reads main's head, which in a burst of merges may still be building): the task is kept as a breaker, which the poll
    /// makes the owner once it sees main red. Owns: the task owns the fix, shares it, or is the breaker the poll will make
    /// the owner, so its news skips a full usage pace (WatchNudge.MainIsRed, task b2b6e226); a task told to leave the fix
    /// to another waits its turn.
    /// </summary>
    static (RepoWatchState State, string Words, bool Owns) RedRunOnMain(RepoWatchState state, TaskBoard? board, FollowedMerge merge, DateTimeOffset now)
    {
        var repository = RepositoryOf(merge.Link);
        if (state.RedMains.TryGetValue(repository, out var red) && red.Branch == merge.Base)
        {
            // Review finding: a snoozed or closed task cannot own the fix; it waits like any other, and an heir is found later.
            if (red.Owner.HasNoValue && (board is null || CanOwn(board, merge.TaskId)) || red.Owner.HasValue && red.Owner.Value == merge.TaskId)
                return (state with { RedMains = Updated(state.RedMains, [KeyValuePair.Create(repository, red with
                    {
                        Owner = merge.TaskId, Awaits = Maybe<Guid>.None,
                        // An owner is no sharer (report #139); a sharer that ends up owning it leaves the list.
                        Sharers = red.Sharers.Where(id => id != merge.TaskId).ToValueList(),
                        // The merge that made it the owner is not its fix (review finding), so FixLanded skips it.
                        Landed = red.Landed.Append(merge.Link.Key).Distinct().ToValueList(),
                    })]) },
                    $" Main is red with it ({RedWords(red)}) and you own its fix. {OwnerDuty(red.Branch)}{OwnerCheck}", true);
            // A sharer's merge (report #139) is most likely its fix for its part: it stays a sharer, not a waiter, and is
            // told to check whether its part still fails.
            // Its merge goes on Landed (review finding): should it inherit the whole fix, FixLanded must not tell it again.
            if (red.Sharers.Contains(merge.TaskId))
                return (state with { RedMains = Updated(state.RedMains, [KeyValuePair.Create(repository,
                        red with { Landed = red.Landed.Append(merge.Link.Key).Distinct().ToValueList() })]) },
                    $" Main is red with it ({RedWords(red)}). You fix a part of main's red alongside "
                    + $"{(board is null ? "the owner" : OwnerWords(board, red with { Sharers = [] }))}: compare what fails (gh run view <run id> --log-failed) "
                    + "with your part. If your part still fails, your fix did not fix it: fix it in another pull request. What the owner's merge caused, leave to it.", true);
            // Merged (task 53e2e06b): its green nudge says to carry on after the merge, not to rerun a pull request's checks.
            var stood = new StoodDown(merge.TaskId, merge.Link) { Merged = true };
            var told = red with { Told = red.Told.Contains(stood) ? red.Told : red.Told.Append(stood).ToValueList() };
            var owner = board is null ? "another task" : OwnerWords(board, red);
            // A merge followed since before main was seen red may be the one that broke it (report #135): the run that went
            // red may carry it along with the owner's. One followed only after main was red landed on a red main already.
            return (state with { RedMains = Updated(state.RedMains, [KeyValuePair.Create(repository, told)]) },
                $" Main was red already ({RedWords(red)}) and {owner} owns its fix: "
                + "if this is the same failure, leave it to that task; Deskbar tells you when main is green again."
                // One followed only after main was red landed on a red main, but its run failed, and that failure may be a new
                // one its merge caused (task 60b2b3bd): it is asked to compare, and to take or share what is its own.
                + (merge.Since <= red.At ? TakeHint(owner) : OntoHint(owner, red)), false);
        }
        if (merge.Base.Length == 0) return (state, "", false);
        // A RUN THAT CARRIES SEVERAL MERGES (report #135): every follow of the merges that run carried ends red with it, one
        // after another, before the poll has seen main red. The first one stays the breaker (it used to be the last, which
        // was no better a guess) and the later ones are kept on it, so they join the waiting list once it owns the fix and
        // hear when main is green. Each is told who takes the fix and how to take it if its own merge broke main. A breaker
        // older than BreakerFor is no longer waited on, so the new merge replaces it.
        var key = BreakerKey(repository, merge.Base);
        // A first breaker whose task cannot own the fix (snoozed, closed, Done) gives way to this one (review finding: the
        // old last-wins rule did, and keeping it would leave main with no owner), and hands on the merges kept with it.
        if (state.Breakers.TryGetValue(key, out var stale) && now - stale.At <= BreakerFor && stale.TaskId != merge.TaskId
            && board is not null && !CanOwn(board, stale.TaskId))
            return (state with { Breakers = Updated(state.Breakers, [KeyValuePair.Create(key, new Breaker(merge.TaskId, merge.Base, now)
                {
                    Others = stale.Others.Where(s => s.TaskId != merge.TaskId).ToValueList(),
                })]) }, "", true);
        if (state.Breakers.TryGetValue(key, out var first) && now - first.At <= BreakerFor && first.TaskId != merge.TaskId)
        {
            var other = new StoodDown(merge.TaskId, merge.Link) { Merged = true };
            var kept = first with { Others = first.Others.Contains(other) ? first.Others : first.Others.Append(other).ToValueList() };
            var firstWords = board?.Tasks.FirstOrDefault(t => t.Id == first.TaskId) is { } breaking
                ? $"task {breaking.Id.ToString()[..8]} \"{breaking.Title}\""
                : "another task";
            return (state with { Breakers = Updated(state.Breakers, [KeyValuePair.Create(key, kept)]) },
                $" The merge of {firstWords} failed on {merge.Base} just before this one, so that task takes main's fix once Deskbar sees "
                + $"main red, and the others leave it to that task; Deskbar tells you when main is green again.{TakeHint(firstWords)}", false);
        }
        // The same task again (a second merge of its own) keeps its first breaker, and the time it started.
        return state.Breakers.TryGetValue(key, out var mine) && now - mine.At <= BreakerFor && mine.TaskId == merge.TaskId
            ? (state, "", true)
            : (state with { Breakers = Updated(state.Breakers, [KeyValuePair.Create(key, new Breaker(merge.TaskId, merge.Base, now))]) }, "", true);
    }

    // ONE RUN, SEVERAL MERGES (Deskbar-reports #135, task 301bd60c, 2026-12-17). personalized-health's main Build run
    // 49907859764 ran on 45c33972, the merge of PR 1544, and failed one L6.2 test that expected the Dark theme. Its
    // workflow cancels an older run when a newer merge lands, so that one run tested ten merges (dcde19ce..45c33972), and
    // the test was broken by PR 1535 ("light is the default look for new accounts"), not by PR 1544, which only touched
    // ReadingDiff. Deskbar gave the fix to PR 1544's task, because its follow ended red first. The session that owned
    // PR 1535 noticed on its own.
    //
    // Which merge broke a test needs the run's log (the failing test) and each merge's diff, which only the sessions have
    // (they read logs with gh and diffs with git). So Deskbar still names one owner at once (one owner is what keeps
    // every task from fixing main, task fdf06e82), but tells it the run may carry other merges and to check that its own
    // broke it (OwnerCheck), and tells each other task whose merge that run carried how to take the fix when its merge
    // did (TakeHint, `task red-main take`, TakeRedMain). The previous owner then hears it may leave main's failure alone.
    const string OwnerCheck =
        " One run can carry several merges (a newer merge cancels the older runs, and the run that is left tests them all), so "
        + "check first that yours broke it: find the failing tests (gh run view <run id> --log-failed) and whether your merge "
        + "changed those tests or the code they test (git log on those files). If another merge broke all of them, say so on your "
        + "task and leave the fix to that task: Deskbar tells the other tasks it follows whose merges the run carried how to take "
        + "it (task red-main take). Until one does, the fix stays yours. If yours broke one and another merge broke another, "
        + "fix yours; that task can fix its part alongside you (task red-main share).";

    // What a task whose merge the red run carried, and which is not the owner, is told (report #135). The run may also
    // have failed on more than one thing, each broken by another merge (report #139), so "take" is for a merge that broke
    // all of what fails and "share" for one that broke a part of it.
    static string TakeHint(string owner) =>
        " The run may carry several merges, so check whether yours broke it: find the failing tests (gh run view <run id> "
        + "--log-failed) and whether your merge changed those tests or the code they test (git log on those files). If yours broke "
        + $"all of them, the fix is yours: run task red-main take --session <your session id>, and Deskbar tells {owner} to leave it "
        + "to you. If yours broke only some of them and the owner's merge broke the others, run task red-main share --session "
        + $"<your session id> instead: you fix your part and {owner} keeps its own.";

    // How long a merge onto the red main waits for a red run on main's head to test it before it is told anyway (task
    // 60b2b3bd's review): a Build takes minutes, and a head that skips the build never turns red.
    static readonly TimeSpan OntoWait = TimeSpan.FromMinutes(30);

    // What a task whose merge landed on a main that was already red is told (Deskbar task 60b2b3bd): its merge cannot have
    // caused the first red, but the run that is red now tested it, and a merge onto a red main can break another test (PR
    // 1781's new enum on personalized-health, 2026-12-18). Main's first red head is named, so the session can tell whether
    // the failures changed since; the same failures as then are not its own.
    static string OntoHint(string owner, RedMain red) =>
        $" Your merge landed after main went red, but the run that is red now tested it, and what fails may have changed since main "
        + $"first went red at {Short(red.Since)}: compare the failing tests (gh run view <run id> --log-failed) with what your merge changed "
        + "(git log on those tests and the code they test). If your merge broke all of what fails now, the fix is yours: run task "
        + $"red-main take --session <your session id>, and Deskbar tells {owner} to leave it to you. If it broke only some of it, run "
        + "task red-main share --session <your session id> instead and fix that part.";

    // RED MAIN WITH MORE THAN ONE CAUSE (Deskbar-reports #139, task 8fd4af32, 2026-12-18). Main's run 50104397080 failed
    // two tests broken by two different merges: ProfileNotesLinkTests (task d4941857's merge) and PersonChartsMemoryTests
    // (PR 1671, task 068594fe, the owner Deskbar named). d4941857's session found its merge broke a failing test and ran
    // `task red-main take`, which made it the owner and told 068594fe to "close any fix of your own for it that has not
    // merged". That fix, PR 1674, covered the other test, and d4941857's PR 1675 covered only its own: closing 1674 would
    // have left main red. `take` assumed one cause per red run.
    //
    // Which merge broke which failing test is only known to the sessions (the run's log and each merge's diff), so the
    // session says which case it found: `take` when its merge broke everything that fails (report #135's case: the
    // owner's merge broke nothing), `share` when it broke a part and another merge the rest. A sharer joins
    // RedMain.Sharers: it fixes its part, the owner keeps the fix and its own part, and neither is told to drop a fix.
    // And because a session can only see its own half, the owner that a `take` displaces is no longer told to close its
    // fix outright: it is told to keep it, and run `share`, if its merge broke one of the failures too.

    /// <summary>
    /// A task takes main's fix, or a part of it, because its session found that its own merge broke main
    /// (Deskbar-reports #135 and #139, `task red-main take` and `task red-main share`): the red main in one of the task's
    /// repositories (by its pull requests; <paramref name="repository"/> picks one when there are several).
    /// <para>
    /// Take (<paramref name="share"/> false): this task becomes the owner, the previous owner joins the waiting list and is
    /// told to leave the failure to this task unless its own merge broke a part of it, in which case it shares.
    /// </para>
    /// <para>
    /// Share: this task joins the red main's sharers and fixes its part; the owner keeps the rest and hears so. With no
    /// owner, sharing is taking.
    /// </para>
    /// <para>
    /// Share by the owner itself (report #171): the tasks whose merges are on the red main are asked to fix what they broke
    /// (HandedBack); <paramref name="pulls"/>, only the owner's to give, narrows that to the tasks of those pull requests.
    /// </para>
    /// The text is what the session reads: what main's red is and its duty. Refused when no red main Deskbar knows of is in
    /// the task's repositories, or the task is not in flight.
    /// </summary>
    public static Result<RedMainTaken> TakeRedMain(RepoWatchState state, TaskBoard board, Guid taskId, Maybe<string> repository, bool share = false,
        IReadOnlyCollection<int>? pulls = null)
    {
        if (board.Tasks.FirstOrDefault(t => t.Id == taskId) is not { } task)
            return Result.Failure<RedMainTaken>($"There is no task {taskId}.");
        if (!Flying(task))
            return Result.Failure<RedMainTaken>("Only a task under way can own main's fix: this one is closed, Done or between runs.");
        var mine = task.PullRequests.Select(RepositoryOf).ToHashSet();
        var reds = state.RedMains
            // A red main it owns already counts without a pull request there (report #171, review finding): the fix task Deskbar
            // starts has none yet, and its duty names this command.
            .Where(kv => (mine.Contains(kv.Key) || kv.Value.Owner.HasValue && kv.Value.Owner.Value == taskId) && repository.Map(r => string.Equals(r.Trim(), kv.Key, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(true))
            .ToArray();
        var verb = share ? "share" : "take";
        if (reds.Length == 0)
            return Result.Failure<RedMainTaken>(repository.HasValue
                ? $"Deskbar knows of no red main in {repository.Value}, among your task's pull requests' repositories."
                : "Deskbar knows of no red main in your task's pull requests' repositories. If main went red only a minute ago, "
                  + "try again once the next poll has seen it.");
        if (reds.Length > 1)
            return Result.Failure<RedMainTaken>("Main is red in more than one of your task's repositories; name the one your merge broke: "
                + $"task red-main {verb} --repo <owner/name> --session <id> ({string.Join(", ", reds.Select(kv => kv.Key).Order(StringComparer.Ordinal))}).");
        var (key, red) = (reds[0].Key, reds[0].Value);
        if (red.Owner.HasValue && red.Owner.Value == taskId)
            return Result.Success(share ? HandedBack(state, board, task, key, red, pulls ?? []) : new RedMainTaken(state, [], $"You own main's fix already: {RedWords(red)}. {OwnerDuty(red.Branch)}"));
        if (pulls is { Count: > 0 })
            return Result.Failure<RedMainTaken>("--pr names the pull requests the owner of main's fix asks about, and your task does not own it. "
                + "To fix the part your own merge broke, run task red-main share without --pr.");
        // Sharing with nobody to share with is taking: someone must own the rest of the fix. A culprit awaited while
        // snoozed (RedMain.Awaits) counts as that someone (review finding): it owns the rest once its snooze ends.
        return share && (red.Owner.HasValue || red.Awaits.HasValue)
            ? Shared(state, board, task, key, red)
            : Taken(state, board, task, key, red);
    }

    // `task red-main take`: the task owns the whole fix from now on (report #135).
    static Result<RedMainTaken> Taken(RepoWatchState state, TaskBoard board, TaskItem task, string key, RedMain red)
    {
        var taskId = task.Id;
        var before = red.Owner;
        // The previous owner waits like any other task now, with its pull request in that repository (the one that made
        // it the owner, as a rule), so the green nudge reaches it; merged as the watch last saw it.
        var stood = before
            .Bind(id => Maybe.From(board.Tasks.FirstOrDefault(t => t.Id == id)))
            .Bind(t => Maybe.From(t.PullRequests.LastOrDefault(l => RepositoryOf(l) == key)))
            .Map(link => new StoodDown(before.Value, link) { Merged = state.Seen.TryGetValue(link.Key, out var seen) && seen == PullRequestState.Merged });
        var taken = red with
        {
            Owner = taskId, Awaits = Maybe<Guid>.None, Held = Maybe<string>.None,
            Told = red.Told.Where(s => s.TaskId != taskId).Concat(stood.ToList()).Distinct().ToValueList(),
            // A sharer that takes the whole fix is the owner now, no longer a sharer.
            Sharers = red.Sharers.Where(id => id != taskId && id != before.GetValueOrDefault()).ToValueList(),
            // The taker's merges so far broke main or waited on it; none of them is its fix (FixLanded).
            // Only merged ones (review finding): a fix it opened before taking must still hear if main stays red after it.
            Landed = red.Landed.Concat(task.PullRequests.Where(l => RepositoryOf(l) == key
                && state.Seen.TryGetValue(l.Key, out var seen) && seen == PullRequestState.Merged).Select(l => l.Key)).Distinct().ToValueList(),
        };
        var who = $"task {task.Id.ToString()[..8]} \"{task.Title}\"";
        // Report #139: the taker only knows that its merge broke a failing test, not that nothing else broke the others,
        // so the previous owner is not told to close its fix outright. It keeps it, and shares, if its own merge broke one.
        var told = before
            .Where(id => id != taskId && IsFlying(board, id))
            .Map(id => new WatchNudge(id, $"{who} took main's fix: its session found that its merge broke main ({RedWords(taken)}). "
                + "Compare what fails (gh run view <run id> --log-failed) with what your merge changed. If your merge broke none of it, "
                + "leave main's failure to that task and close any fix of your own for it that has not merged; Deskbar tells you when "
                + "main is green again. If your merge broke one of the failing tests too (one run can fail on more than one thing), keep "
                + $"your fix for that part and run task red-main share --session <your session id>, so Deskbar knows you fix it alongside {who}."
                + StatusLineToo))
            .ToList();
        // The sharers keep their parts; they hear who owns the rest now (review finding), and the taker hears of them.
        var sharerNudges = taken.Sharers
            .Where(id => IsFlying(board, id))
            .Select(id => new WatchNudge(id, $"{who} owns main's fix now ({RedWords(taken)}). Keep fixing the part your merge caused, "
                + $"and leave the rest to {who}."))
            .ToList();
        var sharers = SharerWords(board, taken);
        return Result.Success(new RedMainTaken(state with { RedMains = Updated(state.RedMains, [KeyValuePair.Create(key, taken)]) }, [.. told, .. sharerNudges],
            $"You own main's fix now: {RedWords(taken)}. {OwnerDuty(red.Branch)}"
            + (sharers.Length > 0 ? $" Leave to {sharers} the failures its merge caused: it fixes that part." : "")
            + before.Where(id => id != taskId).Map(_ => " The task that owned it before is told to leave it to you unless its own merge "
                + "broke a part of it too, in which case it fixes that part alongside you (task red-main share).").GetValueOrDefault("")));
    }

    // `task red-main share` (report #139): the task fixes the part of main's red its merge broke; the owner keeps the rest.
    static Result<RedMainTaken> Shared(RepoWatchState state, TaskBoard board, TaskItem task, string key, RedMain red)
    {
        var owner = red.Owner.HasValue ? red.Owner.Value : red.Awaits.Value;
        var ownerWords = board.Tasks.FirstOrDefault(t => t.Id == owner) is { } o ? $"task {o.Id.ToString()[..8]} \"{o.Title}\"" : "the owner";
        var duty = $"Fix the failures your merge caused in a pull request of its own off {red.Branch} (gh pr create puts it on your task), "
            + $"and leave the other failures to {ownerWords}. Keep a fix of yours that is already open for them. Deskbar tells you when main is green again.";
        if (red.Sharers.Contains(task.Id) && red.Told.All(s => s.TaskId != task.Id))
            return Result.Success(new RedMainTaken(state, [], $"You fix a part of main's red already: {RedWords(red)}. {duty}"));
        var shared = red with
        {
            Sharers = red.Sharers.Append(task.Id).Distinct().ToValueList(),
            // It fixes now, it does not wait: "leave it to the owner" and the waiter's green nudge are not for it any more.
            Told = red.Told.Where(s => s.TaskId != task.Id).ToValueList(),
        };
        var who = $"task {task.Id.ToString()[..8]} \"{task.Title}\"";
        // An awaited culprit is snoozed and hears nothing now; it hears of the sharers when it takes the fix (the heir text).
        var told = red.Owner.HasValue && IsFlying(board, owner)
            ? [new WatchNudge(owner, $"{who} fixes a part of main's red: its session found that its merge broke some of what fails "
                + $"({RedWords(shared)}). You still own main's fix: fix the failures your merge caused, and leave the ones {who}'s merge caused "
                + "to it; do not close or redo its fix. If you already fixed those too in a pull request, say so on your task.")]
            : Array.Empty<WatchNudge>();
        return Result.Success(new RedMainTaken(state with { RedMains = Updated(state.RedMains, [KeyValuePair.Create(key, shared)]) }, told,
            $"You fix a part of main's red now, alongside {ownerWords}, which owns the rest and is told so: {RedWords(shared)}. {duty}"));
    }

    // ------------------------------------------------------------------------------------------------------------------
    // THE GH ANSWER FOR MAIN (MainQuery, ParseMain)
    // ------------------------------------------------------------------------------------------------------------------

    // The default branch's head commit and its check runs and statuses, asked once per repository in the same request as
    // the pull requests. detailsUrl / targetUrl is the page of the failed job, which the texts link.
    const string MainQuery = "defaultBranchRef { name target { oid ... on Commit { " + MainChecksFragment + " " + RecentFragment + " } } }";

    // A PULL REQUEST'S OWN RUN IS NOT MAIN'S (Deskbar-reports #192, 2026-12-22). A commit's checks are those of every run
    // on that sha, whatever started it. personalized-health's #2142 merged while its "Pull request tests" run (51036103873)
    // still went, and its merge commit was the pull request's own head, 7035fc8f, so that run's checks sat on main's
    // history. It failed at 10:59Z, three minutes after main's Build on the commit above, 33d75222, had passed. Its job
    // "Tests passed" exists in the pull request workflow alone, so the head's Build did not cover it, MainOf borrowed the
    // failure from below, and the session was told that main was red and that it owned the fix.
    // So each check also says which event its workflow run came from, and ChecksOn leaves out those of a pull request
    // (OfPullRequest): main is judged by the runs on main. A pass there does not count either: it is no proof that main
    // is green. A merge queue's run (merge_group) tests the very commit main gets, so it counts, and a check no
    // workflow made (workflowRun null: another app's) says nothing of its event and counts as before. The merge follow
    // leaves the same runs out (RepoWatch.MainsOwn).
    // The cost, measured 2026-12-23 on personalized-health with 20 merged pull requests: 2 points with it and without.
    const string RunEventFragment = "checkSuite { workflowRun { event } }";

    // Whether a run's event is a pull request's: pull_request, pull_request_target, pull_request_review(_comment).
    static bool OfPullRequest(string runEvent) => runEvent.StartsWith("pull_request", StringComparison.Ordinal);

    // The event of the workflow run a check belongs to; "" for a commit status or a check no workflow made.
    static string RunEventOf(JsonElement check) =>
        check.TryGetProperty("checkSuite", out var suite) && suite.ValueKind == JsonValueKind.Object
        && suite.TryGetProperty("workflowRun", out var run) && run.ValueKind == JsonValueKind.Object
            ? Text(run, "event")
            : "";

    // A HEAD THAT DID NOT RUN THE BUILD (Deskbar task b2b6e226, 2026-12-18). personalized-health's Build runs only on a
    // push that touches src/ or its workflows. At 08:37:57Z the owner's red-main fix (#1749, 48b489f6) merged, and two
    // seconds later a rules-only merge (#1752, 6d89721f, .claude/skills/.../rules.md) landed on top of it. The Build on
    // 48b489f6 failed at 08:46 (a new failure, its tests job aborting itself), but main's HEAD was 6d89721f, which ran
    // no Build at all, so the watch, reading the head's checks only, saw nothing fail. The red main from 07:56 was carried
    // unchanged, FixLanded never ran, and the owner heard nothing until the next Build, on 47082006 at 10:00, went red:
    // main was red and unowned for 74 minutes while a dozen merges landed on it.
    //
    // So the poll also reads the last few commits of the branch (RecentFragment), and a check the head did not run takes
    // its state from the nearest of those that did (ParseMain): "is main's Build red" means "is the newest Build on main
    // red". A docs-only head on a red Build is red; one on a green Build is green, the same as before. Each commit's own
    // checks stay apart (MainFacts.Recent), so a merged pull request is only ever judged by its own merge commit's runs
    // (ParseRepository's MergeChecks): the docs-only merge must not be blamed for the run below it.
    //
    // THE COST, MEASURED 2026-12-19 on personalized-health with 15 pull requests in the same query: the query cost 1
    // point; adding history(first: 4) with contexts(first: 20) made it 2, with contexts(first: 15) it stays 1. The most
    // checks one commit carried in the watched repositories was 7 (personalized-health), so 15 is room enough. The head is
    // the first of the four, so three commits below it are read: a burst of docs-only merges deeper than that is not
    // looked through, which is accepted (it was one commit on 12-18).
    const string RecentFragment =
        "history(first: 4) { nodes { oid statusCheckRollup { contexts(first: 15) { nodes { __typename "
        + "... on CheckRun { name status conclusion detailsUrl " + RunEventFragment + " steps(first: 50) { nodes { conclusion } } } "
        + "... on StatusContext { context state targetUrl } } } } } }";

    // A RUN THAT ABORTS ITSELF (Deskbar task 3a29edc2, problem report #85). personalized-health's Build ends a failing
    // run with an "Abort the run" step that cancels the whole run, so the job whose Test step failed finishes with the
    // conclusion CANCELLED, not FAILURE (runs 49083336923 and 49087526052 on 2026-12-13: Test step FAILURE, its job and
    // the run CANCELLED). A cancelled check is not red (see the header), so main stayed "not red" and no task took the fix.
    // Now main's head also asks for each check run's steps, and a cancelled check run with a FAILED step is red
    // (CheckOf). A run cancelled only by concurrency (release.yml's newer merge) has its running step CANCELLED and no
    // failed one, measured on Deskbar's own cancelled "plan" and "build" runs the same day, so it stays not red.
    //
    // Only main's head asks for steps. Steps are one connection per check run, and GitHub's GraphQL cost counts those:
    // asking them on every tracked merged pull request's merge commit too took one poll from 1 point to 8 (15 merged pull
    // requests, measured 2026-12-13), every minute per repository. Main's head alone stays at 1. The merge commit that
    // broke main is, under rebase merging, main's head itself, so ParseRepository hands such a merge main's step-aware
    // checks for free, and Breaking still finds it.
    const string MainChecksFragment =
        "statusCheckRollup { contexts(first: 50) { nodes { __typename "
        + "... on CheckRun { name status conclusion detailsUrl " + RunEventFragment + " steps(first: 50) { nodes { conclusion } } } "
        + "... on StatusContext { context state targetUrl } } } }";

    // A commit's check runs and statuses, as ChecksOn reads them: main's head above, and each merged pull request's merge
    // commit in RepoWatch.Query (report #70, Breaking).
    const string ChecksFragment =
        "statusCheckRollup { contexts(first: 50) { nodes { __typename "
        + "... on CheckRun { name status conclusion detailsUrl " + RunEventFragment + " } ... on StatusContext { context state targetUrl } } } }";

    /// <summary>
    /// The default branch from the repository object of the GraphQL answer (Deskbar task fdf06e82); None when the answer
    /// has no defaultBranchRef (an older answer shape, an empty repository). A commit with no checks gives no checks,
    /// which is never red.
    /// </summary>
    static Maybe<MainFacts> ParseMain(JsonElement repository) =>
        repository.TryGetProperty("defaultBranchRef", out var branch) && branch.ValueKind == JsonValueKind.Object
        && branch.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.Object
        && Text(branch, "name") is { Length: > 0 } name
            ? Maybe.From(MainOf(name, Text(target, "oid"), ChecksOn(target), RecentOf(target)))
            : Maybe<MainFacts>.None;

    // Main as the red main judges it (task b2b6e226, RecentFragment): the head's own checks, then each check the head did
    // not run, taken from the nearest commit below it that ran it. Recent keeps every commit's own checks, the head's
    // first, for the merged pull requests (ParseRepository). An answer without history (an older shape) gives the head's
    // checks alone, as before.
    static MainFacts MainOf(string branch, string head, ValueList<MainCheck> own, IReadOnlyList<RecentCommit> below) =>
        new(branch, head, own
            // Each borrowed check names its commit (MainCheck.Commit): the red main's head, the green text, whether a merge
            // is carried by the red run and whether the head itself is red all depend on WHICH commit ran it (review of
            // task b2b6e226: without it a commit that ran nothing was named as the one that failed).
            // Nearest first, and only a check nothing nearer covers (Covers, reports #160 and #161): a head that passed
            // "Tests (L3.1, L5.1, L6.2)" ran the L6.2 tests, so an older red "Tests (L6.2)" below it is not borrowed.
            .Concat(below.SelectMany(c => c.Checks.Select(check => check with { Commit = c.Oid }))
                .Aggregate(ImmutableList<MainCheck>.Empty,
                    // Never covered by a check of its own commit (review finding): an include: leg such as "test (ubuntu, true)"
                    // runs beside "test (ubuntu)", and passing it says nothing of the other leg's failure in the same run.
                    (taken, c) => own.Concat(taken).Any(o => o.Name == c.Name || o.Commit != c.Commit && Covers(o.Name, c.Name)) ? taken : taken.Add(c)))
            .ToValueList())
        {
            Recent = below.Prepend(new RecentCommit(head, own)).ToValueList(),
        };

    // The commits below main's head from history(first: 4), newest first, each with its own checks. History's first node
    // is the head itself, which is left out here (MainOf puts the head first with the checks asked for it above).
    static IReadOnlyList<RecentCommit> RecentOf(JsonElement commit) =>
        commit.TryGetProperty("history", out var history) && history.ValueKind == JsonValueKind.Object
        && history.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
            ? nodes.EnumerateArray()
                .Where(n => n.ValueKind == JsonValueKind.Object && Text(n, "oid") is { Length: > 0 } oid && oid != Text(commit, "oid"))
                .Select(n => new RecentCommit(Text(n, "oid"), ChecksOn(n)))
                .ToArray()
            : [];

    // A commit's checks but a pull request's own (RunEventFragment, report #192).
    static ValueList<MainCheck> ChecksOn(JsonElement commit) =>
        CheckNodes(commit).Where(n => !OfPullRequest(RunEventOf(n))).Select(CheckOf).ToValueList();

    // The check runs and statuses in a commit's rollup, as the answer has them; none without a rollup.
    static IReadOnlyList<JsonElement> CheckNodes(JsonElement commit) =>
        commit.TryGetProperty("statusCheckRollup", out var rollup) && rollup.ValueKind == JsonValueKind.Object
        && rollup.TryGetProperty("contexts", out var contexts) && contexts.ValueKind == JsonValueKind.Object
        && contexts.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
            ? nodes.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Object).ToArray()
            : [];

    // One check run or commit status, folded. Failed is the follow's red conclusions (RedConclusions), plus a cancelled
    // check run with a failed step (a run that aborted itself, task 3a29edc2); any other cancelled one,
    // skipped, neutral and stale are Other, never red. An unknown word is Other too, so a state GitHub adds later can
    // neither fake a red main nor a green one.
    static MainCheck CheckOf(JsonElement node) =>
        Text(node, "__typename") == "StatusContext"
            ? new MainCheck(Text(node, "context"), Text(node, "targetUrl"), Text(node, "state").ToUpperInvariant() switch
            {
                "SUCCESS" => CheckState.Passed,
                "FAILURE" or "ERROR" => CheckState.Failed,
                "PENDING" or "EXPECTED" => CheckState.Running,
                _ => CheckState.Other,
            })
            : new MainCheck(Text(node, "name"), Text(node, "detailsUrl"),
                !Text(node, "status").Equals("COMPLETED", StringComparison.OrdinalIgnoreCase) ? CheckState.Running
                : Text(node, "conclusion").ToLowerInvariant() is var conclusion && conclusion == "success" ? CheckState.Passed
                : RedConclusions.Contains(conclusion) ? CheckState.Failed
                // Cancelled with a failed step: the run aborted itself after a failure (task 3a29edc2, MainChecksFragment).
                // Only main's head carries steps, so elsewhere this never fires.
                : conclusion == "cancelled" && FailedStep(node) ? CheckState.Failed
                : CheckState.Other)
            {
                AwaitsApproval = Text(node, "status").Equals("WAITING", StringComparison.OrdinalIgnoreCase),
                CancelledUnread = Text(node, "conclusion").Equals("cancelled", StringComparison.OrdinalIgnoreCase) && !node.TryGetProperty("steps", out _),
            };

    // Whether one of a check run's steps ended in a red conclusion (RedConclusions). An answer without steps has none.
    static bool FailedStep(JsonElement checkRun) =>
        checkRun.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Object
        && steps.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
        && nodes.EnumerateArray().Any(n => n.ValueKind == JsonValueKind.Object && RedConclusions.Contains(Text(n, "conclusion").ToLowerInvariant()));
}

/// <summary>The repository's default branch as one poll saw it: its name, head commit and that commit's checks (task fdf06e82).</summary>
public sealed record MainFacts(string Branch, string Head, ValueList<MainCheck> Checks)
{
    /// <summary>
    /// The head and the few commits below it, newest first, each with ITS OWN checks (task b2b6e226). <see cref="Checks"/>
    /// is main as the red main judges it, where a check the head did not run comes from the nearest commit below that ran
    /// it; a merged pull request is judged by its own merge commit's entry here, never by those borrowed checks.
    /// </summary>
    public ValueList<RecentCommit> Recent { get; init; } = [];

    /// <summary>
    /// Main's last hundred commits, newest first, each with its own checks. Empty in an ordinary poll: asked for only when a
    /// red main's commit is no longer among <see cref="Recent"/> (RepoWatch.NeedsHistory). Only RepoWatch.GreenBelow reads it.
    /// </summary>
    public ValueList<RecentCommit> History { get; init; } = [];
}

/// <summary>One commit near main's head and the check runs and statuses on that commit itself (task b2b6e226).</summary>
public sealed record RecentCommit(string Oid, ValueList<MainCheck> Checks);

/// <summary>One check run or commit status on main's head; <see cref="Url"/> is the failed job's page.</summary>
public sealed record MainCheck(string Name, string Url, CheckState State)
{
    /// <summary>
    /// The commit the check ran on when it is not main's head (task b2b6e226, MainOf): a check the head did not run, taken
    /// from a commit below it. Empty for the head's own checks and for a merge commit's (RepoWatch.RanOn reads it).
    /// </summary>
    public string Commit { get; init; } = "";

    /// <summary>
    /// The job waits for a person to approve its environment (GitHub's status WAITING). Its state is Running, since it has
    /// not finished, but nothing says when it will, so a green main does not wait for it (RepoWatch.StillRunning).
    /// </summary>
    public bool AwaitsApproval { get; init; }

    /// <summary>
    /// Cancelled, in an answer that did not ask for its steps: it may have failed first and then aborted its own run (task
    /// 3a29edc2), which only the steps tell. Its state is Other. RepoWatch.GreenBelow does not look past one.
    /// </summary>
    public bool CancelledUnread { get; init; }
}

/// <summary>A check on main's head, folded: still running, passed, failed (a red conclusion), or anything else (cancelled, skipped).</summary>
public enum CheckState { Running, Passed, Failed, Other }

/// <summary>
/// A repository's main while it is red (Deskbar task fdf06e82, RepoWatchState.RedMains): the branch, the head it was first
/// seen red at, the checks that failed, the latest failed job's page and when it went red. <see cref="Owner"/> is the one
/// task that fixes it; <see cref="Told"/> the tasks (and their pull requests) told to leave it, which hear when it is green.
/// </summary>
public sealed record RedMain(string Branch, string Since, ValueList<string> Checks, string Url, DateTimeOffset At)
{
    /// <summary>The latest head seen red, the one the texts name.</summary>
    public string Head { get; init; } = "";

    public Maybe<Guid> Owner { get; init; }

    /// <summary>
    /// While nobody owns the fix: the task whose merge broke main but cannot own it yet, snoozed (report #70). No other task
    /// takes the fix meanwhile; it is handed to this one the poll it can.
    /// </summary>
    public Maybe<Guid> Awaits { get; init; }

    /// <summary>
    /// The owner's nudge, kept back while its task has an open question to the user (task 78a8fdf9); sent the poll the
    /// question is gone, and dropped when main is green or the fix changes hands.
    /// </summary>
    public Maybe<string> Held { get; init; }

    public ValueList<StoodDown> Told { get; init; } = [];

    /// <summary>
    /// The tasks that fix a PART of this red main alongside the owner (Deskbar-reports #139, `task red-main share`): the
    /// red run failed on more than one thing, and each of these found that its own merge broke one of them. They are not
    /// told to leave main's failure to the owner, their merge asks stand out as fixes (RedMainFixes), they hear when main
    /// is green, and the first of them still in flight inherits the whole fix when the owner leaves.
    /// </summary>
    public ValueList<Guid> Sharers { get; init; } = [];

    /// <summary>Everyone fixing this red main: the owner, if any, then the sharers.</summary>
    public IReadOnlyList<Guid> Fixers => [.. Owner.ToList(), .. Sharers.Where(id => Owner.HasNoValue || id != Owner.Value)];

    /// <summary>
    /// The owner's merged pull requests (by key) it was already told did not turn main green (report #122, FixLanded): one
    /// "main is still red after your fix" per fix, however many polls see main red afterwards.
    /// </summary>
    public ValueList<string> Landed { get; init; } = [];

    /// <summary>
    /// The task Deskbar made and started to fix this red main because no task could own it (Deskbar task adf1e10d,
    /// RepoWatch.FixTasksWanted): made once per red main, awaited (Awaits) until its session has joined, then the owner.
    /// </summary>
    public Maybe<Guid> FixTask { get; init; }

    /// <summary>
    /// The tasks the owner has asked to fix what their merges broke (Deskbar-reports #171, RepoWatch.HandedBack), while main
    /// fails at <see cref="Head"/>: a plain `task red-main share` asks each once per red head.
    /// </summary>
    public ValueList<Guid> HandedBack { get; init; } = [];

    /// <summary>
    /// The last look found main passing with nothing failed or running, and none of the red checks on its recent commits (a
    /// renamed or deleted job, RepoWatch.HasFaded): the record stays, but it no longer holds merges back (report #172).
    /// Not saved: the next look works it out again.
    /// </summary>
    public bool Faded { get; init; }

    /// <summary>Whether the fix task was told that another task owns the fix now (RepoWatch.Released), so it is told once.</summary>
    public bool FixTaskReleased { get; init; }
}

/// <summary>
/// A task told to leave main's failure to the owner, with the pull request it was told about; <see cref="Merged"/> when it
/// was told about its merge's failed run (RedRunOnMain), so the green nudge has nothing of the pull request's to rerun.
/// </summary>
public sealed record StoodDown(Guid TaskId, PullRequestLink Link)
{
    public bool Merged { get; init; }
}

/// <summary>A followed merge whose run failed before the poll saw main red: it becomes the owner when the poll does (task fdf06e82).</summary>
public sealed record Breaker(Guid TaskId, string Base, DateTimeOffset At)
{
    /// <summary>
    /// The other followed merges whose runs failed on the same branch after this one, before the poll saw main red (report
    /// #135: one run that carries several merges ends every one of their follows red). They join the waiting list when the
    /// breaker becomes the owner, so they hear when main is green.
    /// </summary>
    public ValueList<StoodDown> Others { get; init; } = [];
}

/// <summary>What `task red-main take` did (RepoWatch.TakeRedMain): the watch's memory after it, the nudge to the previous owner, and the reply.</summary>
public sealed record RedMainTaken(RepoWatchState State, IReadOnlyList<WatchNudge> Nudges, string Text);

/// <summary>What one poll did to a repository's red main: the red main after it, the nudges, and the breakers left.</summary>
sealed record RedMainStep(Maybe<RedMain> Red, IReadOnlyList<WatchNudge> Nudges, IReadOnlyDictionary<string, Breaker> Breakers);
