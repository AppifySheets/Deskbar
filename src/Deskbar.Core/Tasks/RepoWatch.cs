using System.Globalization;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tasks;

// DESKBAR WATCHES THE PULL REQUESTS, NOT EVERY SESSION (Deskbar task c8e6967d, 2026-11-27; design:
// docs/superpowers/specs/2026-11-27-repo-watcher-design.md, plan: docs/superpowers/plans/2026-11-27-repo-watch.md).
// Petre: "let one agent per repo take on the role of the watcher. it should monitor pr merges and deploys and report to
// the manager", then, offered a model for it, "do what you like". Deskbar itself is the watcher: no model, no tokens.
//
// Before this, every session with an open pull request ran its own Monitor loop against GitHub and, after the merge,
// waited on the release in another loop. Five features in one repository were five identical loops, and a session that
// forgot to re-arm its loop silently stopped watching. Now Deskbar asks GitHub once a minute per repository that has a
// task in flight, applies the rules in this file, and nudges the task's session through CommentWaker's delivery queue.
//
// This file holds the PURE parts only: the types, the gh answer parsers (this section), and the rules (Poll, Follow).
// State lives in TaskService, the polling schedule and the gh calls in RepoWatchPoll, so every rule here can be tested
// with plain values and no clock, scheduler or gh.
//
// THE GH ANSWERS. One GraphQL query per repository asks, for each in-flight pull request, its state, mergeable flag,
// canBeRebased and mergeStateStatus (whether GitHub can land it itself, task cf33474c), base branch, that base branch's head commit, its merge commit, and its own head commit with that commit's check rollup (task e741a4e0). The merge commit's workflow runs come from
// `gh run list --commit <sha> --json name,status,conclusion,url`. Both parsers fail loudly (Result.Failure) on anything
// unexpected, as RunningChanges.ParseMerge does: a look that cannot be read is a failed look, never a guess.
public static partial class RepoWatch
{
    // ------------------------------------------------------------------------------------------------------------------
    // THE POLL RULES (Poll, InFlight, Watched)
    // ------------------------------------------------------------------------------------------------------------------

    // "owner/repo" lower case: the key of a repository everywhere in RepoWatchState (GitHub's names ignore case).
    static string RepositoryOf(PullRequestLink link) => $"{link.Owner}/{link.Repo}".ToLowerInvariant();

    // The pull requests of a task that keep it in flight (the spec's "In flight"): the task has a Claude session, is open
    // and not Done, is not a recurring task between runs, and each link is not known (Seen) to be closed unmerged. Done
    // ends flight because Done comes LAST in the briefing's order (merged, released, deployed, done); a snoozed task
    // still counts, its pull request can start to conflict all the same.
    static IEnumerable<PullRequestLink> FlightLinks(TaskItem task, RepoWatchState state) =>
        Flying(task)
            ? RunningChanges.Watched(task).Where(l => !(state.Seen.TryGetValue(l.Key, out var seen) && seen == PullRequestState.Closed))
            : [];

    /// <summary>Whether the task's pull requests are in flight, so the watch asks about them (the `gh pr create` hook says so to the session).</summary>
    public static bool Flying(TaskItem task) =>
        task is { IsOpen: true, IsClaudes: true, IsBetweenRuns: false } && task.Status != TaskStatus.Done;

    // A TASK'S DEPLOY PULL REQUESTS (task 1565789d, TaskItem.DeployPullRequests) fly on the same terms as its own, until
    // the session has been told how they ended (DeployPullRequestsEnded, saved on the task). They are asked about in the
    // same query as the task's own pull requests of that repository, but only one rule applies to them (Poll's DEPLOY
    // ENDED): no rebase or conflict nudge, since the branch is CI's, and no following of the merge commit's runs, since
    // what matters after this merge is the deploy, which the session watches. Kept out of FlightLinks, so Covers and
    // Watched (the prompt line's "Deskbar watches your pull request") still speak of the task's own pull requests only.
    static IEnumerable<PullRequestLink> DeployFlightLinks(TaskItem task) =>
        Flying(task)
            ? task.DeployPullRequests.Where(l => !task.DeployPullRequestsEnded.Contains(l.Key))
            : [];

    // Whether the link is one of the task's deploy pull requests rather than its own work.
    static bool IsDeployOf(TaskItem task, PullRequestLink link) => task.DeployPullRequests.Any(p => p.Key == link.Key);

    /// <summary>
    /// The tasks in flight (see FlightLinks and DeployFlightLinks), each with its pull request, grouped by "owner/repo"
    /// lower case: the repositories to ask about, and for each the pull requests to put in one query.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<(TaskItem Task, PullRequestLink Link)>> InFlight(TaskBoard board, RepoWatchState state) =>
        board.Tasks
            .SelectMany(task => FlightLinks(task, state).Concat(DeployFlightLinks(task)).DistinctBy(l => l.Key).Select(link => (Task: task, Link: link)))
            .GroupBy(x => RepositoryOf(x.Link))
            .ToDictionary(g => g.Key, g => (IReadOnlyList<(TaskItem Task, PullRequestLink Link)>)g.ToArray());

    /// <summary>
    /// Whether Deskbar is watching this task's pull request right now: it is in flight in a repository whose last
    /// successful poll was within five minutes. The prompt line tells the session so (and to stop its own loop), and
    /// when gh is missing or signed out the last success ages past five minutes, this turns false and the session
    /// watches for itself again: the fallback of the spec's "The sessions".
    /// </summary>
    // REVIEW FINDING (Deskbar task c8e6967d): a link counts only when something is actually watching it, which is a link
    // last Seen Open (Poll nudges it) or one being followed after its merge (Follow nudges it). A link Seen Merged and not
    // followed (first seen already merged, or its follow ended) has nothing watching it, yet used to count, so the prompt
    // line told the session "Deskbar watches" and to drop its own loop while nobody watched.
    public static bool Watched(RepoWatchState state, TaskItem task, DateTimeOffset now) =>
        FlightLinks(task, state).Any(link => Covers(state, task, link, now));

    /// <summary>
    /// Whether this watch covers <paramref name="link"/> of <paramref name="task"/> right now (see Watched): it is one of
    /// the task's links in flight, last Seen Open or followed after its merge, in a repository polled within five minutes.
    /// A merge of a covered link is told to the session by Poll; TaskService.SettleQuestion tells the others itself
    /// (task ede8dbe8), so a merge that settles a question is told exactly once.
    /// </summary>
    public static bool Covers(RepoWatchState state, TaskItem task, PullRequestLink link, DateTimeOffset now) =>
        // The pull request a merge of the task waits on counts too: Landing (RepoWatch.Stacked.cs) tells its merge.
        (state.Following.Any(m => m.TaskId == task.Id && m.Waiting && m.Carrier?.Key == link.Key) && Flying(task)
            || FlightLinks(task, state).Any(l => l.Key == link.Key)
            && (state.Seen.TryGetValue(link.Key, out var seen) && seen == PullRequestState.Open
                || state.Following.Any(m => m.TaskId == task.Id && m.Link.Key == link.Key)))
        && state.LastSuccess.TryGetValue(RepositoryOf(link), out var at) && now - at <= TimeSpan.FromMinutes(5);

    /// <summary>
    /// One poll of one repository: what gh said (<paramref name="facts"/>, one per pull request asked about) against what
    /// was seen before (<paramref name="state"/>), giving the new memory and the nudges to deliver. See the rules inline.
    /// Everything is judged against the OLD memory and the memory is updated once at the end, so one poll cannot see its
    /// own changes. A task gets at most two nudges per poll, its rebase texts (WatchNudge.Rebase) in one and the rest in
    /// the other, each with its texts joined with a newline; the red main's news (main went red, or green again, task
    /// fdf06e82) comes as nudges of its own.
    /// </summary>
    public static RepoWatchStep Poll(RepoWatchState state, TaskBoard board, string repository, IReadOnlyList<PullFacts> facts, DateTimeOffset now)
    {
        var flying = InFlight(board, state).GetValueOrDefault(repository.ToLowerInvariant(), []);
        // The pull requests only a waiting merge brought into this look (Deskbar-reports #179, RepoWatch.Stacked.cs) speak to
        // that wait alone (Landing, on `asked`): no task holds them, so no other rule here may read them.
        var asked = facts;
        var carriersOnly = CarriersIn(state, repository).Select(l => l.Key).Except(flying.Select(x => x.Link.Key)).ToHashSet();
        facts = facts.Where(f => !carriersOnly.Contains(f.Link.Key)).ToArray();
        // The pull requests this poll sees merged or closed: a task's other deploy pull requests ending in this same poll
        // are not named as still open in its merge text (DeployOpen).
        var endingNow = facts.Where(f => f.State != PullRequestState.Open).Select(f => f.Link.Key).ToHashSet();
        // SEVERAL DEPLOY PULL REQUESTS (task 1565789d, Petre: "it should be able to watch multiple prs actually"). One
        // release can open one per stack, or open #308 and then replace it with #309. Each is told on its own as it ends,
        // and a merge names the task's others that have not ended yet, so the session knows whether the deploy still
        // waits on more. One in another repository ending in the same minute is polled separately and may still be
        // named; its own nudge follows within the minute.
        IReadOnlyList<PullRequestLink> DeployOpen(TaskItem task, PullRequestLink merged) =>
            task.DeployPullRequests
                .Where(p => p.Key != merged.Key && !task.DeployPullRequestsEnded.Contains(p.Key) && !endingNow.Contains(p.Key))
                .ToArray();
        var tasksOf = (PullRequestLink link) => flying.Where(x => x.Link.Key == link.Key).Select(x => x.Task).ToArray();

        // THE RED MAIN (Deskbar task fdf06e82, RepoWatch.RedMain.cs): main's head as this poll saw it starts, carries or ends
        // the repository's red main; then each failure this poll tells on the red branch is given its role, the first failing
        // task the owner when nobody owns the fix yet, the rest told to wait.
        // THE LAST BATCH'S MAIN (Deskbar task ec45a034, review finding): a look now comes in batches (Batches), each with its
        // own reading of main, in order. The red-main rules assume main's head already holds every merge the poll reports
        // (FixLanded, ReleaseBlocked), as one answer guaranteed. The last batch's main is read after every earlier batch's
        // pull requests, so a merge any batch reports is in it; the first batch's main could miss a fix merged seconds later
        // and tell its owner "still red after your fix" about a run that never tested it.
        var mainStep = MainStep(state, board, repository.ToLowerInvariant(), facts.Select(f => f.Main).LastOrDefault(m => m.HasValue),
            flying, facts, f => ChecksFinished(f) && f.Checks == HeadChecks.Failure, now);
        var (red, roles) = FailureRoles(mainStep.Red, board,
            facts.Where(f => ChecksFinished(f) && f.Checks == HeadChecks.Failure).SelectMany(f => tasksOf(f.Link).Select(task => (task, f))));

        // Why a nudge for each task of a pull request, and only those rules that fire. Each text says whether it asks for a
        // rebase (GITHUB CANNOT LAND IT), which travels as a nudge of its own (WatchNudge.Rebase).
        IEnumerable<(TaskItem Task, string Text, bool Rebase, string Key)> Nudges(PullFacts f) =>
            tasksOf(f.Link).SelectMany(task => Texts(f, task).Select(x => (task, x.Text, x.Rebase, f.Link.Key)));

        IEnumerable<(string Text, bool Rebase)> Texts(PullFacts f, TaskItem task)
        {
            var label = f.Link.Label;
            // DEPLOY ENDED (task 1565789d): a deploy pull request is told once, when it is merged or closed, whatever was
            // seen before. "Whatever was seen" matters: the one that started this, personalized-health-stacks #309, was
            // merged 14 seconds BEFORE its session asked Petre to merge it and registered after that, so a rule that
            // waited to see it Open first would have said nothing at all. Being told once is kept on the task
            // (DeployEnded below), so the next poll and a restart leave it alone. Nothing else is said about it: open,
            // draft or not, it waits on whoever merges it, which the session's own question names.
            if (IsDeployOf(task, f.Link))
            {
                if (f.State == PullRequestState.Merged)
                    yield return (DeployMergedText(f.Link, DeployOpen(task, f.Link)), false);
                else if (f.State == PullRequestState.Closed)
                    yield return ($"{label} ({f.Link.Url}), your task's deploy pull request, was closed without merging: find out why and carry on, or ask the user. If a later pull request replaced it, put that one on your task with task pr <url> --deploy unless it is there already.", false);
                yield break;
            }
            // GITHUB CANNOT LAND IT (Deskbar task cf33474c): the one rebase nudge. A base that merely MOVED is no longer a
            // reason to rebase. The user, after a session rebased Deskbar #918 on every move of main, once while it was
            // being merged and once after: "only do rebases if pr is still open AND it can't be rebase and merged from
            // within gh". GitHub's "Rebase and merge" rebases a pull request that is only behind by itself, so a session's
            // rebase there is a wasted CI run and races the user's merge. Measured 2026-12-04: personalized-health #655,
            // 22 commits behind main, answered MERGEABLE, mergeStateStatus CLEAN, canBeRebased true. So the nudge fires only
            // when GitHub itself says it cannot land the pull request (CannotLand): it conflicts, or its commits cannot be
            // rebased one by one, or the repository requires it to be up to date and it is behind.
            // Once per base head, snoozed tasks too (a pull request nobody can merge is the one thing worth resuming for),
            // except when it is only BEHIND (review finding): in a repository that requires up to date, every push to the
            // base is a new head while it stays behind, so a snoozed task's stopped session would be resumed on every move
            // of the base, the very thing the old base-moved rule spared it. Its session hears of it once the snooze ends.
            // UNKNOWN is neither stuck nor clear: GitHub is still computing, so nothing fires until it has an answer.
            // ONLY THE VIEWER'S OWN PULL REQUEST (Deskbar-reports #59): a session recorded a colleague's pull request on its
            // task as a reference, and the watch asked it to rebase and force-push someone else's branch. A pull request
            // the gh account did not author (viewerDidAuthor false) is never the session's to rebase, so it gets no nudge.
            // WHILE THE TASK ASKS THE USER (Deskbar-reports #91): a session told to rebase may find the rebase is not its
            // to make alone (there it would delete code main just added) and ask the user first. Every later move of the
            // base used to repeat the same nudge, seven times in a row, each waking the session for nothing. HeldForAnswer
            // holds the repeat while the task has an open question and the pull request's head is the one the last rebase
            // nudge was about. A push (a new head), a clear, or the question answered lifts the hold. The first nudge of a
            // blocked spell is never held, so a task that asked "merge it" before the conflict still hears of it.
            // SEEN TWICE (Deskbar-reports #124): the block must have been there on the previous poll too, at the same base
            // head (Confirmed). GitHub's flags lag a move of the base: personalized-health #1246 got this nudge twice in one
            // day while every check right after it read MERGEABLE, CLEAN, canBeRebased true, so a single poll had caught
            // GitHub mid-recompute. A real block outlives the minute between polls; a passing one does not.
            if (f.ViewerDidAuthor
                && Confirmed(f)
                && CannotLand(f) is { HasValue: true } why
                && !(task.IsSnoozed && OnlyBehind(f))
                && state.ConflictNudged.GetValueOrDefault(f.Link.Key) != f.BaseHead
                && !HeldForAnswer(f, task))
                yield return (RebaseText(f, why.Value), true);
            // ITS CHECKS FINISHED (Deskbar task e741a4e0): told once per head commit, when this poll finds the checks
            // finished on a head the watch saw pushed or running (ChecksFinished). A pass waits for a snoozed task's
            // snooze to end (its resume briefing reads the checks then), as a BEHIND does above; a failure still
            // reaches it, since only its session can fix it.
            // While main is red, a failure on it says so instead (RedFailureText): the owner fixes main, the others compare.
            if (ChecksFinished(f) && !(task.IsSnoozed && f.Checks == HeadChecks.Success))
                yield return (red.HasValue && roles.TryGetValue((task.Id, f.Link.Key), out var role)
                    ? RedFailureText(f, board, red.Value, role)
                    : ChecksText(f), false);
            // MERGED, only if seen Open before: one first seen already merged (a link recorded late) is left to its
            // session under the old rule, since nothing says it is not already past this. "Seen Open" outlives a restart
            // (watch-memory.json, RepoWatch.Memory.cs, Deskbar-reports #152), so a merge made while Deskbar was off or
            // updating itself is told by the first poll after the start, and its runs are followed as usual.
            // A merge into another branch than the default one is told as what it is (NewMerge, RepoWatch.Stacked.cs).
            if (IsNewMerge(state, f) && NewMerge(state, task, f, facts, now).Text is { HasValue: true } merged)
                yield return (merged.Value, false);
        }

        // The repeat of a rebase nudge THIS task already had at this head, while it waits on the user's answer (#91 above).
        // Per task (review finding): another task on the same pull request that never heard of the block is not held. An
        // empty head (GitHub left the commit out of its answer) never holds, since a push could not lift it.
        bool HeldForAnswer(PullFacts f, TaskItem task) =>
            task.Question.HasValue && f.HeadCommit.Length > 0
            && state.RebaseAsked.TryGetValue(RebaseAskedKey(task.Id, f.Link.Key), out var askedAt) && askedAt == f.HeadCommit;

        // A block this poll sees that the previous poll saw too, at the same base head (BlockSeen). After a restart the
        // memory is empty, so a pull request GitHub cannot land is told a minute later than before, never not at all.
        bool Confirmed(PullFacts f) =>
            CannotLand(f).HasValue && state.BlockSeen.TryGetValue(f.Link.Key, out var seenAt) && seenAt == f.BaseHead;

        // What this poll makes of the merges waiting on another pull request (RepoWatch.Stacked.cs); one whose task left the
        // board is kept as it is, for RepoWatchPoll's Drop.
        var landings = WaitingIn(state, repository)
            .GroupBy(m => (m.TaskId, m.Carrier!.Key))
            .SelectMany(g => board.Tasks.Where(t => t.Id == g.Key.TaskId)
                .SelectMany(t => Landings(state, t, g.ToArray(), asked, now).Select(landing => (Task: t, Landing: landing))))
            .ToArray();

        // THE PULL REQUEST'S OWN CI (Deskbar task e741a4e0). The watch told the merge and the runs on the merge commit, but
        // not the pull request's checks before the merge, so sessions still polled those themselves and spent the shared
        // REST budget doing it. Now a poll that finds the head commit's checks finished (Success or Failure) on the same
        // head the last poll saw unfinished (Pending, or None: checks not reported yet) tells the session once.
        // The guard is a memory of the pull request, kept while it is in flight (RepoWatch.Memory.cs, Deskbar-reports #146):
        // - a pull request first seen with its CI already finished is not told (it would wake every session with a green
        //   pull request the first time it is put on a task); the memory outlives a restart (watch-memory.json), so one
        //   whose CI finished while Deskbar was off or updating IS told, by the first poll after the start;
        // - a push the watch saw (the memory holds another head) is told even when its checks already finished by the
        //   first poll after it (review finding: a 30-second suite, or a push whose workflows all skip, finishes inside
        //   the minute between polls, and the session, told to run no watch of its own, would wait for nothing);
        // - a pull request whose task left flight (Done, closed, between runs) loses its entry (review finding of task
        //   e741a4e0: when the task comes back hours later it is "first seen" again, not told about checks that ended
        //   long ago). That used to be an age limit of five minutes, which also dropped the entry of a pull request still
        //   in flight across a sleep or a run of failed polls, so its checks' end was never told (#146). Now it is said
        //   directly: RepoWatch.Pruned drops entries no longer in flight anywhere on the board, at every tick and below;
        // - a re-run of a failed check goes Pending again on the same head, so its end is told as well;
        // - a failure is told as soon as GitHub's rollup says FAILURE, even while other checks still run: the session can
        //   read the failure and fix it at once.
        bool ChecksFinished(PullFacts f) =>
            f.State == PullRequestState.Open && f.HeadCommit.Length > 0
            && f.Checks is HeadChecks.Success or HeadChecks.Failure
            && state.ChecksSeen.TryGetValue(f.Link.Key, out var was)
            && was.Head.Length > 0
            && (was.Head != f.HeadCommit || was.Checks is HeadChecks.Pending or HeadChecks.None);

        // One nudge per task and kind: the rebase texts apart from the rest, so the rebase nudge can skip the usage pace (WatchNudge.Rebase) without taking a merge's news along with it.
        var nudges = facts
            .SelectMany(Nudges)
            .Concat(landings.Where(x => x.Landing.Text.HasValue).Select(x => (x.Task, Text: x.Landing.Text.Value, Rebase: false, Key: x.Landing.Was.Link.Key)))
            .GroupBy(x => (x.Task.Id, x.Rebase))
            .Select(g => new WatchNudge(g.Key.Id, string.Join("\n", g.Select(x => x.Text)))
            {
                Rebase = g.Key.Rebase,
                PullRequests = g.Select(x => x.Key).Distinct().Order(StringComparer.Ordinal).ToValueList(),
                // A failure that makes the task main's owner, or tells the owner its own checks failed on the red main
                // (FailureRoles' Took and Owns), skips a full usage pace with the rest of the nudge (task b2b6e226).
                MainIsRed = !g.Key.Rebase && g.Any(x => roles.TryGetValue((x.Task.Id, x.Key), out var role) && role is RedRole.Took or RedRole.Owns),
            })
            // The red main's own news (main went red with checks already failing, or green again) goes as nudges of its own.
            .Concat(mainStep.Nudges)
            .ToArray();

        var open = facts.Where(f => f.State == PullRequestState.Open).ToArray();
        // Every pull request in flight on the board, in any repository: the checks memory keeps only these (#146).
        var flyingAnywhere = FlyingKeys(board, state);
        // A deploy pull request's merge is not followed (DEPLOY ENDED above): only the tasks it is their own work for.
        var newMerges = facts.Where(f => IsNewMerge(state, f))
            .SelectMany(f => tasksOf(f.Link).Where(task => !IsDeployOf(task, f.Link)).Select(task => NewMerge(state, task, f, facts, now).Follow))
            .Where(m => m.HasValue).Select(m => m.Value)
            .Where(m => !state.Following.Any(o => o.TaskId == m.TaskId && o.Link.Key == m.Link.Key))
            .ToArray();
        // A clear (GitHub can land it, CanLand) forgets the nudge so a later block at the same head is told again; Unknown
        // leaves the memory exactly as it was. The memory doubles as "this one still needs a rebase" for RebaseStillDue.
        var cleared = open.Where(CanLand).Select(f => f.Link.Key).ToHashSet();
        var nextState = state with
        {
            Seen = Updated(state.Seen, facts.Select(f => KeyValuePair.Create(f.Link.Key, f.State))),
            // Only a confirmed block is written (Deskbar-reports #124): an unconfirmed one written here would make the next
            // poll, the one that confirms it, take it for already told at this base head and say nothing.
            ConflictNudged = Updated(state.ConflictNudged.Where(kv => !cleared.Contains(kv.Key)).ToDictionary(),
                open.Where(Confirmed).Select(f => KeyValuePair.Create(f.Link.Key, f.BaseHead))),
            // Deskbar-reports #124: the blocks this poll saw, for the next poll's Confirmed. Each pull request this poll had
            // an answer for is rewritten (a clear or its end drops it); one whose mergeable is still UNKNOWN keeps what it
            // had, since GitHub has not answered; other repositories' entries stay, as one poll covers one repository.
            BlockSeen = Updated(
                state.BlockSeen.Where(kv => !facts.Any(f => f.Link.Key == kv.Key && !(f.State == PullRequestState.Open && f.Mergeable == Mergeable.Unknown))).ToDictionary(),
                open.Where(f => CannotLand(f).HasValue).Select(f => KeyValuePair.Create(f.Link.Key, f.BaseHead))),
            // Deskbar-reports #91: the head each rebase nudge of this poll was about, for HeldForAnswer. A clear forgets it
            // with ConflictNudged, and so does the pull request's end (it is no longer open, so it is never asked about).
            RebaseAsked = Updated(
                state.RebaseAsked.Where(kv => !cleared.Contains(PullOfAsked(kv.Key)) && !endingNow.Contains(PullOfAsked(kv.Key))).ToDictionary(),
                nudges.Where(n => n.Rebase)
                    .SelectMany(n => n.PullRequests.Select(key => (n.TaskId, Fact: open.FirstOrDefault(f => f.Link.Key == key))))
                    .Where(x => x.Fact is not null)
                    .Select(x => KeyValuePair.Create(RebaseAskedKey(x.TaskId, x.Fact!.Link.Key), x.Fact.HeadCommit))),
            Following =
            [
                .. state.Following.SelectMany(m => landings.FirstOrDefault(x => x.Landing.Was == m) is { Task: not null } x
                    ? x.Landing.Next.HasValue ? [x.Landing.Next.Value] : (FollowedMerge[])[]
                    : [m]),
                .. newMerges,
            ],
            LastSuccess = Updated(state.LastSuccess, [KeyValuePair.Create(repository.ToLowerInvariant(), now)]),
            // Task e741a4e0: each open pull request's head and checks as seen now; a merged or closed one is forgotten, and
            // so is one no longer in flight anywhere on the board (Deskbar-reports #146, RepoWatch.Pruned), which keeps the
            // memory small. Never by age: a pull request still in flight keeps its entry across any gap between polls.
            ChecksSeen = Updated(state.ChecksSeen.Where(kv => !endingNow.Contains(kv.Key) && flyingAnywhere.Contains(kv.Key)).ToDictionary(),
                open.Select(f => KeyValuePair.Create(f.Link.Key, new SeenChecks(f.HeadCommit, f.Checks, now) { Draft = f.Draft, Tests = f.Tests }))),
            // Task fdf06e82: the repository's red main after this poll (gone once main is green), and the breakers left.
            RedMains = red.HasValue
                ? Updated(state.RedMains, [KeyValuePair.Create(repository.ToLowerInvariant(), red.Value)])
                : state.RedMains.Where(kv => kv.Key != repository.ToLowerInvariant()).ToDictionary(),
            Breakers = mainStep.Breakers,
        };
        // The deploy pull requests this poll told the end of, per task, for TaskService.Watched to keep on the tasks.
        var deployEnded = facts
            .Where(f => f.State != PullRequestState.Open)
            .SelectMany(f => tasksOf(f.Link).Where(task => IsDeployOf(task, f.Link)).Select(task => new DeployEnd(task.Id, f.Link.Key)))
            .ToArray();
        return new RepoWatchStep(nextState, nudges) { DeployEnded = deployEnded, Polled = true };
    }

    /// <summary>
    /// What the session hears when its task's deploy pull request is merged (task 1565789d). The merge is the step before
    /// the deploy, not the deploy (on iam.ge Petre still presses "Pull and redeploy" in Portainer after it), so the text
    /// sends the session to the running version rather than calling anything deployed, and asks it to check on a schedule:
    /// the session that started this promised to "confirm once the logs show the new version" and set nothing to do so.
    /// </summary>
    public static string DeployMergedText(PullRequestLink link, IReadOnlyList<PullRequestLink>? stillOpen = null) =>
        $"{link.Label} ({link.Url}), your task's deploy pull request, is merged. "
        + (stillOpen is { Count: > 0 }
            ? $"Not merged yet: {string.Join(", ", stillOpen.Select(p => $"{p.Label} ({p.Url})"))}; Deskbar tells you as each one ends. "
            : "")
        + "The deploy comes next: if a person makes it, "
        + "make sure your question asks for it; then check the running version on a schedule (a cron or a Monitor, not a promise), "
        + "and once it shows the new version: task answered, task deployed, task done, as the briefing says.";

    /// <summary>
    /// The memory with <paramref name="links"/> seen Merged: a merge TaskService.SettleQuestion told the session itself
    /// (task ede8dbe8), so a later Poll that still had the link as Open does not take it for a new merge and tell it again.
    /// </summary>
    public static RepoWatchState SeenMerged(RepoWatchState state, IEnumerable<PullRequestLink> links) =>
        state with { Seen = Updated(state.Seen, links.Select(l => KeyValuePair.Create(l.Key, PullRequestState.Merged))) };

    // ------------------------------------------------------------------------------------------------------------------
    // CAN GITHUB LAND IT? (CannotLand, CanLand, RebaseText, RebaseStillDue; Deskbar task cf33474c)
    // ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Why GitHub's own merge button cannot land this open pull request, so only a session's rebase can; None when it can,
    /// or when GitHub has not said yet (mergeable UNKNOWN, which also answers canBeRebased false, so that flag is only
    /// read once mergeable is known). Merely behind its base is NOT a reason: "Rebase and merge" rebases it by itself,
    /// unless the repository requires it to be up to date first, which GitHub reports as mergeStateStatus BEHIND (a repo
    /// without that rule says CLEAN however far behind it is, measured on personalized-health #655, 22 commits behind).
    /// canBeRebased counts only where the repository allows rebase merging (Deskbar-reports #59, #61, #71): a squash-only
    /// repository answers canBeRebased false for every pull request, however clean, and its squash button lands it anyway.
    /// </summary>
    public static Maybe<string> CannotLand(PullFacts f) =>
        f.State != PullRequestState.Open ? Maybe<string>.None
        : f.Mergeable == Mergeable.Conflicting ? Maybe.From($"it conflicts with {f.BaseRef}")
        : f.Mergeable != Mergeable.Mergeable ? Maybe<string>.None
        : CannotRebase(f) ? Maybe.From($"GitHub cannot rebase its commits onto {f.BaseRef} one by one")
        : f.Behind ? Maybe.From($"it is behind {f.BaseRef} and the repository requires it to be up to date before it merges")
        : Maybe<string>.None;

    // Blocked only because the repository requires it up to date: no conflict, and GitHub could replay its commits.
    static bool OnlyBehind(PullFacts f) => f.Mergeable == Mergeable.Mergeable && !CannotRebase(f) && f.Behind;

    // canBeRebased false is a block only in a repository that merges by rebasing at all. Measured 2026-12-12 through
    // GraphQL: deskbar-site and gpc-backend-api answer rebaseMergeAllowed false (squash only), and every pull request
    // there reads canBeRebased false, merged ones included.
    // ALREADY ON THE BASE'S TIP (Deskbar-reports #150): gepha-geo/intra-db #20, one commit whose parent was main's head
    // (0 behind, MERGEABLE, BLOCKED by a code owner review ruleset that also requires approval of the last push), got the
    // nudge because GitHub answered canBeRebased false. Rebasing onto the tip it already sits on changes nothing, so the
    // nudge could only send its session through a no-op rebase and a pointless force-push. So canBeRebased false does
    // not count while the pull request's first commit has the base's head as its only parent (SitsOnBaseHead).
    // Measured 2026-12-19 on the reporter's other repositories: BLOCKED by itself does not make the flag false
    // (db-scripts #12 and #13, stock #812 read BLOCKED with canBeRebased true), so the rule keys on where the branch
    // sits, not on mergeStateStatus.
    // Why the first commit and not baseRef.compare's behindBy (review findings): compare errors when GitHub cannot
    // resolve refs/pull/N/head, and an error fails the poll of every pull request in the repository; and a branch that
    // merged main in to resolve a conflict reads behindBy 0 while "Rebase and merge" really is blocked and a rebase
    // (which linearises it) is what lands it. Such a branch started on an older base, so its first commit's parent is
    // not the base's head and the nudge stays. Left out on purpose: a branch started on the tip that merged in some
    // OTHER branch with conflicts; rare, and the user's merge button still offers merge or squash there.
    static bool CannotRebase(PullFacts f) => f.RebaseMergeAllowed && !f.CanBeRebased && !f.SitsOnBaseHead;

    // GitHub has said it can land it: open, mergeable known and nothing in CannotLand. Clears the nudge memory.
    static bool CanLand(PullFacts f) => f.State == PullRequestState.Open && f.Mergeable == Mergeable.Mergeable && CannotLand(f).HasNoValue;

    // The rebase nudge. It tells the session to look at the pull request itself right before it rebases and before it
    // pushes, because a nudge can wait in the delivery queue (behind the user's hold, the usage limit) and the user may
    // merge or close it meanwhile: #918 was rebased while it was being merged and once after it had merged.
    // "Onto the latest": by the time the session reads this the base may have moved again.
    static string RebaseText(PullFacts f, string why) =>
        $"GitHub cannot rebase and merge {f.Link.Label} by itself: {why}. Right before you rebase, and again right before you push, "
        // Review finding: gh pr view has no canBeRebased, so a check through it reads MERGEABLE and CLEAN for a pull request
        // GitHub cannot rebase, and the session stood down. The check is the watch's own GraphQL question instead.
        + $"check it is still open and still blocked (gh api graphql -f query='{{ repository(owner: \"{f.Link.Owner}\", name: \"{f.Link.Repo}\") {{ rebaseMergeAllowed pullRequest(number: {f.Link.Number}) {{ state mergeable mergeStateStatus canBeRebased baseRef {{ target {{ oid }} }} {FirstCommitFragment} }} }} }}'): "
        + "blocked is mergeable CONFLICTING, canBeRebased false with mergeable MERGEABLE where rebaseMergeAllowed is true, unless firstCommit's only parent is baseRef's oid (then a rebase changes nothing), or mergeStateStatus BEHIND. "
        + $"If it merged, closed or GitHub can now land it, leave it alone. Otherwise rebase it onto the latest {f.BaseRef}, resolve and push it now, by the repository's own rules.";

    // The CI-finished nudge (Deskbar task e741a4e0). It names the head commit, so a session that pushed again since knows the
    // news is about an older commit. A failure points at the pull request's checks page and the commands that read the
    // failure once: the session looks once, not in a loop. A success says what usually comes next, the user's merge.
    static string ChecksText(PullFacts f)
    {
        var head = f.HeadCommit[..Math.Min(7, f.HeadCommit.Length)];
        var repo = $"{f.Link.Owner}/{f.Link.Repo}";
        return f.Checks == HeadChecks.Failure
            ? $"A check failed on {f.Link.Label} (head {head}): {f.Link.Url}/checks. Read the failure once (gh pr checks {f.Link.Number} --repo {repo}, "
              + "then gh run view <run id> --log-failed), fix it and push; Deskbar tells you when the checks on the new head finish, so start no watch of your own."
            : $"The checks on {f.Link.Label} passed (head {head}). If it now waits only on the user's merge, make sure your question asks for exactly that; Deskbar tells you when it merges.";
    }

    /// <summary>
    /// Whether a rebase nudge about <paramref name="keys"/> (WatchNudge.PullRequests) is still worth delivering: at least one
    /// of them was last seen Open and still blocked (in ConflictNudged, which a clear empties), or has not been seen at all
    /// (the memory starts empty after a restart, and knowing nothing is no reason to drop it). CommentWaker asks this just
    /// before delivery, so a nudge that waited while the user merged the pull request, or while GitHub came to say it can
    /// land it after all, is dropped instead of starting a rebase nobody needs.
    /// </summary>
    public static bool RebaseStillDue(RepoWatchState state, IEnumerable<string> keys) =>
        keys.Any(key => !state.Seen.TryGetValue(key, out var seen)
            || seen == PullRequestState.Open && state.ConflictNudged.ContainsKey(key));

    // RepoWatchState.RebaseAsked's key: the pull request's link key, then the task (a link key holds no '|').
    static string RebaseAskedKey(Guid task, string pull) => $"{pull}|{task}";
    static string PullOfAsked(string key) => key[..key.LastIndexOf('|')];

    // A copy of a dictionary with the updates written over it (the last of a key wins).
    static IReadOnlyDictionary<string, T> Updated<T>(IReadOnlyDictionary<string, T> old, IEnumerable<KeyValuePair<string, T>> updates) =>
        old.Concat(updates).GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.Last().Value);

    // ------------------------------------------------------------------------------------------------------------------
    // FOLLOWING A MERGE (Follow)
    // ------------------------------------------------------------------------------------------------------------------

    // Conclusions that mean the merge commit's run FAILED. "cancelled" is deliberately absent: release.yml cancels an
    // older build when a newer merge lands ("a newer merge cancels the older build"), so a cancelled run is the normal
    // end of a burst of merges, never a reason to wake anybody. "skipped", "neutral" and "stale" are not failures either.
    static readonly IReadOnlySet<string> RedConclusions =
        new HashSet<string> { "failure", "timed_out", "startup_failure", "action_required" };

    // How long a merge commit may show no workflow runs at all before Deskbar decides none will start (a workflow can
    // take a minute or two to appear), and how long Deskbar follows before it gives the merge back to the session.
    static readonly TimeSpan NoRunsAfter = TimeSpan.FromMinutes(10);
    static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(3);

    // A RUN A NEWER MERGE CANCELLED (Deskbar task 08bafb3c). release.yml cancels an older Release run when a newer merge
    // lands, and the newer run releases both commits: so a merge in a burst ends with its own Release "cancelled" and
    // its change shipped by the next one. The follow used to end right there, with "Release (cancelled, a newer run took
    // over). Carry on: released, deployed, done": the session found nothing released yet, and nobody woke it when the
    // newer run did release its commit (seen on PR 792, whose Release run was cancelled: its session sat idle until the
    // manager woke it the next day). Now a cancelled run hands the follow on to the run that took over: the poll asks
    // GitHub for the same workflow's later runs on the merge's base branch (Superseded tells it which), and the follow
    // ends only once that run finished, with its conclusion and link in the nudge.
    //
    // Which later run carries the commit: the oldest of the same workflow and event, started after the cancelled one,
    // that was not itself cancelled (CarrierOf). A run started later on the base branch runs a later commit of it, and a
    // merged pull request's commit stays in its base branch's history, so that run's commit contains the merge. A later
    // run that was cancelled in turn hands on to the next one, as the cancelled run did.

    /// <summary>
    /// The runs on a merge commit a newer run took over, so the poll must look for that run (Deskbar task 08bafb3c): the
    /// cancelled runs, once every run on the commit finished and none failed. Empty otherwise, and then the follow
    /// needs no second look.
    /// </summary>
    public static IReadOnlyList<RunFacts> Superseded(IReadOnlyList<RunFacts> runs) =>
        MainsOwn(runs) is { Count: > 0 } own && own.All(r => r.Finished) && !own.Any(Red)
            ? own.Where(r => r.Conclusion == "cancelled").ToArray()
            : [];

    // The runs on a merge commit without the pull request's own (Deskbar-reports #192, RepoWatch.RedMain.cs's
    // RunEventFragment): when the merge commit is the pull request's own head, gh lists that run on it too, and it may
    // still be going or fail after the merge. The follow is about what main's runs do with the merge.
    static IReadOnlyList<RunFacts> MainsOwn(IReadOnlyList<RunFacts> runs) => runs.Where(r => !OfPullRequest(r.Event)).ToArray();

    // The run that carries a cancelled run's commit, among the later runs the poll found (see the block above): the oldest
    // run of the same workflow and event started after it that was not cancelled too. None while every later run so far
    // was cancelled as well, or before any started.
    //
    // Without a start time on the cancelled run (an answer that lacked it) nothing counts, so the follow ends at its three
    // hours: gh's list holds the workflow's newest runs, older ones too, and "the oldest after it" would then be an
    // unrelated earlier run. The start time is compared with >=, because gh gives whole seconds and two pushes can share
    // one; the link check keeps the cancelled run itself out.
    static Maybe<RunFacts> CarrierOf(RunFacts cancelled, IReadOnlyList<RunFacts> later) =>
        cancelled.CreatedAt is { } cancelledAt
            ? Maybe.From(later
                .Where(r => r.Name == cancelled.Name && r.Event == cancelled.Event && r.Url != cancelled.Url
                    && r.CreatedAt is { } at && at >= cancelledAt)
                .OrderBy(r => r.CreatedAt)
                .FirstOrDefault(r => !(r.Finished && r.Conclusion == "cancelled")))
            : Maybe<RunFacts>.None;

    // A run that finished and failed (RedConclusions).
    static bool Red(RunFacts run) => run.Finished && RedConclusions.Contains(run.Conclusion);

    /// <summary>
    /// One look at the workflow runs on a followed merge commit. Ends the follow (removes it from
    /// <see cref="RepoWatchState.Following"/>) with a nudge when a run failed, when every run finished, when no run
    /// started within ten minutes, or after three hours; otherwise nothing changes. A run a newer merge cancelled
    /// (<see cref="Superseded"/>) counts as finished only once the run that took over finished (Deskbar task 08bafb3c).
    /// </summary>
    /// <param name="usedBefore">
    /// The pages deploy recipes have named for the merge's repository, on any task open or closed (DeployRecipes.UsedBefore;
    /// Deskbar task 30a1e404): the green nudge offers them, so the session can hand the deploy check to Deskbar
    /// (`task deploy-check -`, the URL on stdin) without hunting for the page. None or empty adds nothing.
    /// </param>
    /// <param name="later">
    /// The later runs, on the merge's base branch, of each workflow <see cref="Superseded"/> named (task 08bafb3c): what
    /// the poll found for the runs a newer merge cancelled. None or empty means no run took over yet, so the follow goes
    /// on (up to its three hours).
    /// </param>
    /// <param name="board">
    /// The board, for the red main's owner by name in a red text (task fdf06e82). Without it the text says "another task".
    /// </param>
    public static FollowStep Follow(RepoWatchState state, FollowedMerge merge, IReadOnlyList<RunFacts> onCommit, DateTimeOffset now,
        IReadOnlyList<string>? usedBefore = null, IReadOnlyList<RunFacts>? later = null, TaskBoard? board = null, bool mergeIsEnough = false)
    {
        // The pull request's own runs are not the merge's (report #192, MainsOwn).
        var runs = MainsOwn(onCommit);
        // The pull request whose merge commit it is: the one that carried a stacked merge on, when there is one.
        var label = merge.Merged.Label;
        var repository = $"{merge.Link.Owner}/{merge.Link.Repo}";
        FollowStep Ends(string text, params RedRun[] red) => EndsFollow(state, merge, text, red);
        // A red run also speaks to the repository's red main (task fdf06e82, RedRunOnMain): this task owns its fix, or
        // waits for the task that does, or is kept as the breaker the poll makes the owner once it sees main red.
        FollowStep EndsRed(string text, RedRun red) =>
            RedRunOnMain(state, board, merge, now) is var (withRed, words, owns) ? EndsFollow(withRed, merge, text + words, [red], mainIsRed: owns) : Ends(text, red);

        // A failed run ends the follow at once, even while others still run: the session must look now, and the manager
        // hears of it too (RedRun). Only the first red run is reported, so one broken merge is one message.
        if (runs.FirstOrDefault(Red) is { } failed)
            return EndsRed($"{failed.Name} failed on the merge commit of {label}: {failed.Url}. Look at it; the manager is told too.",
                new RedRun(merge.TaskId, repository, failed.Name, failed.Url, now));

        // The runs a newer merge cancelled, and for each the run that took over (task 08bafb3c), once all runs finished.
        var carriers = Superseded(runs).Select(cancelled => CarrierOf(cancelled, later ?? [])).ToArray();
        // The run that took over failed: that run ships this merge's change too, so the failure is the session's to look at.
        if (carriers.Where(c => c.HasValue).Select(c => c.Value).FirstOrDefault(Red) is { } failedLater)
            return EndsRed($"{failedLater.Name} on the merge commit of {label} was cancelled by a newer merge, and the {failedLater.Name} "
                    + $"run that took over, which carries this merge's commit, failed: {failedLater.Url}. Look at it; the manager is told too.",
                new RedRun(merge.TaskId, repository, failedLater.Name, failedLater.Url, now));

        // Every run finished, none failed, and the run that took over from each cancelled one finished too: the session
        // carries on in the briefing's order.
        if (runs.Count > 0 && runs.All(r => r.Finished) && carriers.All(c => c.HasValue && c.Value.Finished))
            return Ends($"The runs on the merge commit of {label} finished: "
                + string.Join(", ", runs.Select(r => $"{r.Name} ({Describe(r.Conclusion)})"))
                + "."
                + string.Concat(carriers.Select(c => c.Value).DistinctBy(c => c.Url).Select(c =>
                    $" The {c.Name} run that took over carries this merge's commit and finished: {c.Conclusion}, {c.Url}."))
                // Merge is enough in this repository (Deskbar#1409, MergeIsEnough): no deployed step, and no deploy page to offer.
                + (mergeIsEnough
                    ? $" Merge is enough in {repository.ToLowerInvariant()}: no deploy step, so once released (if it has a release step) run task done, unless the task has pull requests in other repositories still to deploy."
                    : " Carry on in the briefing's order: released, deployed, done.")
                + (!mergeIsEnough && usedBefore is { Count: > 0 } pages
                    ? $" Used before in this repository: {string.Join(", ", pages)} (hand one to Deskbar with task deploy-check -, the URL on stdin)."
                    : "")
                + NotDefault(merge));
        // No runs after ten minutes: a repository without workflows on its main branch is normal, so this is information.
        if (runs.Count == 0 && now - merge.Since >= NoRunsAfter)
            return Ends($"{label} merged and no workflow runs started on its merge commit; carry on as the briefing says.{NotDefault(merge)}");
        // Runs that never finish must not be followed forever. A follow that goes on keeps the runs this look saw
        // (RunsSeen, task 6467ebcd), so the task's page can name the run its session waits for (RunWaitOf): the runs on
        // the commit, plus a run that took over from a cancelled one while it still runs (task 08bafb3c).
        // Only for a merge still followed, so a look applied after its follow ended leaves no entry behind.
        IReadOnlyList<RunFacts> seen = [.. runs, .. carriers.Where(c => c.HasValue && !c.Value.Finished).Select(c => c.Value)];
        return GiveUp(state.Following.Contains(merge) ? state with { RunsSeen = Updated(state.RunsSeen, [KeyValuePair.Create(SeenKey(merge), seen)]) } : state,
            merge, now);
    }

    // The end of a follow: the merge leaves Following and the session gets one nudge (and the red runs, if any).
    // mainIsRed: a red run on the merge commit, which skips a full pace (WatchNudge.MainIsRed, task b2b6e226).
    static FollowStep EndsFollow(RepoWatchState state, FollowedMerge merge, string text, RedRun[] red, bool mainIsRed = false) =>
        new(Unfollowed(state, merge), [new WatchNudge(merge.TaskId, text) { MainIsRed = mainIsRed }], red);

    static RepoWatchState Unfollowed(RepoWatchState state, FollowedMerge merge) =>
        state with
        {
            Following = state.Following.Where(m => m != merge).ToArray(),
            // The runs last seen go with the follow (task 6467ebcd): nothing waits on them once it ends.
            RunsSeen = state.RunsSeen.Where(kv => kv.Key != SeenKey(merge)).ToDictionary(),
        };

    // The key of a followed merge in RepoWatchState.RunsSeen: its task and its pull request, as Following tells them apart.
    static string SeenKey(FollowedMerge merge) => $"{merge.TaskId:N}|{merge.Link.Key}";

    // ------------------------------------------------------------------------------------------------------------------
    // WHAT THE SESSION WAITS FOR (task 6467ebcd, RunWaitOf)
    // ------------------------------------------------------------------------------------------------------------------

    // Petre, on a page whose header said "Claude is idle" while its session waited for main's Build run: "i think idle is
    // a wrong status; maybe something like waiting for build run". He picked option A: while Deskbar follows a merge's
    // runs, the page names the run instead of "idle". The follow is exactly that wait: the session was told not to wait
    // on the runs in a loop, and Deskbar wakes it when they finish (Follow), so a merge in Following IS the session
    // waiting on CI, and the follow's end is the session's wake. Nothing is guessed from the status line.

    /// <summary>
    /// What the task's session waits for while Deskbar follows the runs on one of its merges (task 6467ebcd): the words for
    /// the page's header in place of "Claude is idle", and the run to link when a look has seen one still running. None
    /// when no merge of the task is followed. Before any run is seen (they take a minute or two to appear, or the first
    /// look has not come yet) the words say CI; once runs are seen they name the unfinished ones.
    /// </summary>
    public static Maybe<RunWait> RunWaitOf(RepoWatchState state, Guid taskId)
    {
        var followed = state.Following.Where(m => m.TaskId == taskId).ToArray();
        if (followed.Length == 0) return Maybe<RunWait>.None;
        // Runs that go now are named before a merge that waits on another pull request (RepoWatch.Stacked.cs).
        var merges = followed.Where(m => !m.Waiting).ToArray();
        if (merges.Length == 0)
            return new RunWait($"Waits for {LabelsOf(followed)} to merge", Maybe<RunFacts>.None);
        var running = merges
            .SelectMany(m => state.RunsSeen.GetValueOrDefault(SeenKey(m), []).Where(r => !r.Finished).Select(r => (Merge: m, Run: r)))
            .ToArray();
        var names = running.Select(x => x.Run.Name).Where(n => n.Length > 0).Distinct().ToArray();
        return running.Length == 0
            ? new RunWait($"Waits for CI on the merge of {LabelsOf(merges)}", Maybe<RunFacts>.None)
            : new RunWait($"Waits for {(names.Length == 0 ? "CI" : Joined(names))} on the merge of {LabelsOf(running.Select(x => x.Merge))}",
                // The run to link is a named one, so its button never reads " run"; an unnamed one is linked only if alone.
                Maybe.From(running.Select(x => x.Run).FirstOrDefault(r => r.Name.Length > 0) ?? running[0].Run));
    }

    // The pull requests of the followed merges, once each, in a sentence.
    static string LabelsOf(IEnumerable<FollowedMerge> merges) => Joined(merges.Select(m => m.Merged.Label).Distinct().ToArray());

    // "A", "A and B", "A, B and C": names in a sentence.
    static string Joined(IReadOnlyList<string> names) =>
        names.Count <= 1 ? string.Concat(names) : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";

    /// <summary>
    /// The three-hour limit of a follow: after it the follow ends with the nudge that tells the session to check the runs
    /// itself; before it nothing changes. On a red main it ends quietly instead (report #163, Waits below): the task
    /// goes on the red main's waiting list and hears when main is green. Review finding (Deskbar task c8e6967d): a runs
    /// look that kept FAILING (gh signed out, the commit gone) never reached <see cref="Follow"/>, so its limit never came and the merge was looked at, and
    /// failed, every minute for ever. The poll calls this on a failed look, so the limit holds whatever gh says.
    /// </summary>
    public static FollowStep GiveUp(RepoWatchState state, FollowedMerge merge, DateTimeOffset now) =>
        // One waiting on another pull request follows no runs yet, and that one may stay open for days (RepoWatch.Stacked.cs).
        merge.Waiting || now - merge.Since < GiveUpAfter ? new FollowStep(state, [], [])
        // On a red main (report #163): no nudge; the red main's green nudge is the task's one wake.
        : RedMainUnder(state, merge) is { HasValue: true } red ? Waits(Drop(state, merge), merge, red.Value)
        : EndsFollow(state, merge, $"Deskbar stopped following the runs on the merge commit of {merge.Merged.Label} after 3 hours; check them yourself.", []);

    // A GIVE-UP ON A RED MAIN WOKE EVERY WAITING SESSION (Deskbar-reports #163, task dc47def0, 2026-12-20). Main was red, its
    // Build aborting itself on one failing test (a "cancelled" run, which the follow skips while it looks for the run that
    // took over, and none ever finished green). About a dozen merges had landed on it; three hours after each, its follow
    // gave up with "check them yourself", so a dozen cold sessions were woken within minutes, each reloading over 100K
    // tokens to learn the same fact: main is red, and nothing ships until it is green. The red main (RepoWatch.RedMain.cs)
    // already keeps a waiting list (RedMain.Told) whose tasks hear once when main is green, told to carry on after their
    // merge (GreenNudges). So a give-up on a merge whose base branch has a red main ends the follow WITHOUT a nudge and puts
    // the merge on that list (a merged waiter), unless it is there already or its task fixes main (owner or sharer, who
    // hear the green anyway). That green nudge is the wake the session needs: before it there is nothing to do.
    //
    // Considered and rejected (review of this change): following on past three hours while main is red. A follow kept
    // past its limit ended at green with "after 3 hours; check them yourself" (the poll's GiveUp before the look runs after
    // the repository look that already ended the red main), it kept one or two gh REST calls a minute per merge going for
    // the whole red spell, and with no owner on the red main (ReleaseBlocked tells nobody then) every merge still woke at
    // the end, only later.
    //
    // The trade: a merge put on the list here is not told later, when an owner appears, that its release waits on the red
    // main (ReleaseBlocked skips a merged waiter already on the list). Its session sleeps through the red spell and wakes at
    // green; that is the point. The awaited culprit (RedMain.Awaits, snoozed) goes on the list too: GreenNudges never
    // tells Awaits, and the heir rule takes it off the list when it becomes the owner. A merge with no red main on its base
    // gives up at three hours exactly as before.
    static FollowStep Waits(FollowStep dropped, FollowedMerge merge, RedMain red)
    {
        var stood = new StoodDown(merge.TaskId, merge.Link) { Merged = true };
        var listed = red.Fixers.Contains(merge.TaskId) || red.Told.Any(t => t.TaskId == merge.TaskId && t.Link.Key == merge.Link.Key);
        // A waiter told about the pull request while it was open, marked merged now so the green nudge says carry on.
        var told = listed
            ? red with { Told = red.Told.Select(t => t.TaskId == merge.TaskId && t.Link.Key == merge.Link.Key ? t with { Merged = true } : t).Distinct().ToValueList() }
            : red with { Told = red.Told.Append(stood).ToValueList() };
        return dropped with
        {
            State = dropped.State with { RedMains = Updated(dropped.State.RedMains, [KeyValuePair.Create(RepositoryOf(merge.Link), told)]) },
        };
    }

    // The repository's red main, when it is on the branch this merge went into.
    static Maybe<RedMain> RedMainUnder(RepoWatchState state, FollowedMerge merge) =>
        state.RedMains.TryGetValue(RepositoryOf(merge.Link), out var red) && merge.Base.Length > 0 && red.Branch == merge.Base
            ? red
            : Maybe<RedMain>.None;

    /// <summary>
    /// Ends a follow silently, no nudge: its task is no longer open or is Done, so there is nobody to tell (review finding,
    /// Deskbar task c8e6967d: a follow nudge used to reach a Done or Closed task and resume its session for nothing).
    /// </summary>
    public static FollowStep Drop(RepoWatchState state, FollowedMerge merge) => new(Unfollowed(state, merge), [], []);

    static string Describe(string conclusion) => conclusion == "cancelled" ? "cancelled, a newer run took over" : conclusion;

    // ------------------------------------------------------------------------------------------------------------------
    // THE GH ANSWERS (Query, ParseRepository, ParseRuns)
    // ------------------------------------------------------------------------------------------------------------------

    // The pull request's first commit's parents (Deskbar-reports #150, CannotRebase): one parent equal to the base's head
    // means the branch already sits on the base's tip. Aliased, because the query asks for commits(last: 1) too. Plain
    // fields of the pull request, so unlike a compare it cannot fail the request; measured 2026-12-19, cost stays 1.
    const string FirstCommitFragment = "firstCommit: commits(first: 1) { nodes { commit { parents(first: 2) { totalCount nodes { oid } } } } }";

    // One alias per pull request ("p12") so a single request answers them all. The alias is the pull request's number,
    // which is unique within a repository, and ParseRepository finds each link's answer by it.
    static string Alias(PullRequestLink link) => $"p{link.Number}";

    /// <summary>
    /// The GraphQL text asking about every pull request in <paramref name="links"/>, all of one repository (the first
    /// link's): <c>p12: pullRequest(number: 12) { state mergeable canBeRebased mergeStateStatus viewerDidAuthor baseRefName baseRef { target { oid } } mergeCommit { oid } }</c>
    /// inside <c>repository(owner: "...", name: "...")</c>, next to the repository's own rebaseMergeAllowed. Owner and repo are GitHub names (letters, digits, '-', '_',
    /// '.'), which AskedPullRequests' link pattern already guarantees, so nothing here needs escaping.
    /// </summary>
    // THE HEAD COMMIT'S CHECKS (Deskbar task e741a4e0): commits(last: 1) is the pull request's head commit, and its
    // statusCheckRollup the one state GitHub folds all its checks and statuses into. It rides in the same GraphQL request
    // the watch already makes every minute, so watching a pull request's CI costs no REST call at all. Sessions used to
    // poll it themselves with `gh pr checks --watch` or `gh run watch`, on the REST budget the whole account shares (a bare
    // `gh run watch` was measured at about 4,500 calls an hour on 2026-12-11, against a limit of 5,000).
    public static string Query(IReadOnlyList<PullRequestLink> links) =>
        $"{{ repository(owner: \"{links[0].Owner}\", name: \"{links[0].Repo}\") {{ "
        // Whether the repository merges by rebasing at all (Deskbar-reports #61): canBeRebased means nothing where it does not.
        + "rebaseMergeAllowed "
        + string.Join(" ", links.Select(l =>
            // mergedAt and the merge commit's check runs (report #70, RepoWatch.RedMain.cs's Breaking): which tracked merge
            // broke main, when no merge follow is left to say so. GitHub gives a merge commit only once merged, so an open
            // pull request adds nothing but the null.
            $"{Alias(l)}: pullRequest(number: {l.Number}) {{ state mergeable canBeRebased mergeStateStatus viewerDidAuthor baseRefName baseRef {{ target {{ oid }} }} {FirstCommitFragment} "
            + $"createdAt mergedAt mergeCommit {{ oid {ChecksFragment} }} "
            // isDraft and the named check on the head: RepoWatch.TestsHold.cs.
            + $"isDraft commits(last: 1) {{ nodes {{ commit {{ oid statusCheckRollup {{ state{RequiredCheckFragment(l)} }} }} }} }} }}"))
        // Main's head and its checks, once per repository (task fdf06e82, RepoWatch.RedMain.cs).
        + " " + MainQuery
        + " } }";

    // A REPOSITORY WITH MANY PULL REQUESTS IN FLIGHT IS ASKED ABOUT IN BATCHES (Deskbar task ec45a034, 2026-12-20).
    // Query goes to gh as one command-line argument, and each pull request adds about 600 characters to it. Windows caps a
    // command line at 32,767 characters, so past about 55 pull requests gh cannot even start ("The filename or extension
    // is too long"). personalized-health crossed that at 04:15Z on 2026-12-20: every task there carries its merged pull
    // requests too (FlightLinks keeps them for report #70's Breaking), and its whole look failed every minute from then
    // on. No merge, no finished checks and no rebase nudge reached any session in that repository: #1955 merged at 07:17Z,
    // #1956 above it turned CONFLICTING, and its session, told "Deskbar watches your pull request", heard nothing for an
    // hour, until the user asked why it had not rebased. Big queries also took long enough to hit gh's 20-second timeout
    // (personalized-health's "timed out after 20 s" lines in the trace before that).
    // So GitHubCli.Repository asks at most BatchSize pull requests per request, one request after another, and the facts
    // of all of them make up the look as before: one failed batch still fails the whole look, so nothing is dropped
    // silently. 20 keeps a request near 12,000 characters, a third of the limit, and each batch asks for main's head as well
    // (a few hundred characters), which costs little and keeps every batch's answer readable by ParseRepository on its own.
    /// <summary>The most pull requests one <see cref="Query"/> asks about (see the comment above).</summary>
    public const int BatchSize = 20;

    /// <summary>
    /// <paramref name="links"/>, all of one repository, cut into lists of at most <see cref="BatchSize"/> in their order:
    /// one <see cref="Query"/> each. None for no links.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<PullRequestLink>> Batches(IReadOnlyList<PullRequestLink> links) =>
        links.Chunk(BatchSize).Select(batch => (IReadOnlyList<PullRequestLink>)batch).ToArray();

    /// <summary>
    /// The facts of every link in <paramref name="links"/> from the GraphQL answer <paramref name="json"/>. A link whose
    /// alias is missing (or null: GitHub answers null for a pull request it cannot show) fails the whole look, so a
    /// pull request is never dropped silently and then treated as unchanged.
    /// </summary>
    public static Result<IReadOnlyList<PullFacts>> ParseRepository(IReadOnlyList<PullRequestLink> links, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("repository", out var repository)
                || repository.ValueKind != JsonValueKind.Object)
                return Result.Failure<IReadOnlyList<PullFacts>>($"gh gave no repository: {json}");
            // Main's head is read once and put on every fact (PullFacts.Main), so the poll's signature stays one list.
            var main = ParseMain(repository);
            // The repository's rebaseMergeAllowed, put on every fact the same way. Only an explicit false counts, so an
            // answer without the field keeps the old reading of canBeRebased.
            var rebaseAllowed = !(repository.TryGetProperty("rebaseMergeAllowed", out var allowed) && allowed.ValueKind == JsonValueKind.False);
            return links
                .Select(link => repository.TryGetProperty(Alias(link), out var pull) && pull.ValueKind == JsonValueKind.Object
                    ? ParsePull(link, pull).Map(facts => facts with
                    {
                        Main = main,
                        RebaseMergeAllowed = rebaseAllowed,
                        // A merge whose commit is main's head takes main's checks (task 3a29edc2): only those carry the
                        // steps that make a self-aborted run red (RepoWatch.RedMain.cs, MainChecksFragment), so Breaking
                        // still finds the merge that broke main when its run shows cancelled.
                        // Since task b2b6e226 main's last few commits carry steps too (MainFacts.Recent), so a merge a little
                        // below the head is read the same way, and from its OWN checks only: main's Checks borrow a check
                        // the head did not run from a commit below, which must not make a docs-only merge the culprit.
                        MergeChecks = main.HasValue && facts.MergeCommit.HasValue
                            && main.Value.Recent.FirstOrDefault(c => c.Oid == facts.MergeCommit.Value) is { } own
                                ? own.Checks
                            // An answer without history (MainFacts made by hand): the head's checks, as before.
                            : main.HasValue && facts.MergeCommit.HasValue && facts.MergeCommit.Value == main.Value.Head
                                ? main.Value.Checks
                            : facts.MergeChecks,
                    })
                    : Result.Failure<PullFacts>($"gh's answer has nothing for {link.Label}: {json}"))
                .Combine()
                .Map(facts => (IReadOnlyList<PullFacts>)facts.ToArray());
        }
        catch (JsonException e)
        {
            return Result.Failure<IReadOnlyList<PullFacts>>($"gh's answer is not JSON: {e.Message}");
        }
    }

    // A string property, or "" when absent or not a string (GraphQL nulls what it cannot show).
    static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    // baseRef.target.oid, the head commit of the base branch; "" when the branch is gone (a deleted stacked base).
    static string BaseHead(JsonElement pull) =>
        pull.TryGetProperty("baseRef", out var baseRef) && baseRef.ValueKind == JsonValueKind.Object
        && baseRef.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.Object
            ? Text(target, "oid")
            : "";

    // Whether the first commit (FirstCommitFragment) has exactly one parent and it is the base's head. False whenever
    // anything is missing (a deleted base, an older answer shape), which keeps the old reading of canBeRebased.
    static bool SitsOnBaseHead(JsonElement pull) =>
        BaseHead(pull) is { Length: > 0 } head
        && pull.TryGetProperty("firstCommit", out var commits) && commits.ValueKind == JsonValueKind.Object
        && commits.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
        && nodes.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } node
        && node.TryGetProperty("commit", out var commit) && commit.ValueKind == JsonValueKind.Object
        && commit.TryGetProperty("parents", out var parents) && parents.ValueKind == JsonValueKind.Object
        && parents.TryGetProperty("totalCount", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var total) && total == 1
        && parents.TryGetProperty("nodes", out var parentNodes) && parentNodes.ValueKind == JsonValueKind.Array
        && parentNodes.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } parent
        && Text(parent, "oid") == head;

    // commits(last: 1).nodes[0].commit: the pull request's head commit (Deskbar task e741a4e0), None when the answer has
    // no such node (an older answer shape, or GitHub nulling what it cannot show).
    static Maybe<JsonElement> HeadCommitOf(JsonElement pull) =>
        pull.TryGetProperty("commits", out var commits) && commits.ValueKind == JsonValueKind.Object
        && commits.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
        && nodes.EnumerateArray().LastOrDefault() is { ValueKind: JsonValueKind.Object } node
        && node.TryGetProperty("commit", out var commit) && commit.ValueKind == JsonValueKind.Object
            ? Maybe.From(commit)
            : Maybe<JsonElement>.None;

    // The head commit's statusCheckRollup.state, folded (HeadChecks). A null rollup is a commit with no checks yet. An
    // unknown word reads as Pending rather than finished, so a state GitHub adds later can never fake a "CI finished".
    static HeadChecks ChecksOf(JsonElement commit) =>
        commit.TryGetProperty("statusCheckRollup", out var rollup) && rollup.ValueKind == JsonValueKind.Object
            ? Text(rollup, "state").ToUpperInvariant() switch
            {
                "SUCCESS" => HeadChecks.Success,
                "FAILURE" or "ERROR" => HeadChecks.Failure,
                _ => HeadChecks.Pending,
            }
            : HeadChecks.None;

    static Result<PullFacts> ParsePull(PullRequestLink link, JsonElement pull) =>
        Text(pull, "state").ToUpperInvariant() switch
        {
            "OPEN" => Maybe.From(PullRequestState.Open),
            "MERGED" => Maybe.From(PullRequestState.Merged),
            "CLOSED" => Maybe.From(PullRequestState.Closed),
            _ => Maybe<PullRequestState>.None,
        } is { HasValue: true } state
            ? new PullFacts(link, state.Value,
                // Anything but the two known answers is Unknown: GitHub computes the flag lazily and says UNKNOWN meanwhile.
                Text(pull, "mergeable").ToUpperInvariant() switch
                {
                    "MERGEABLE" => Mergeable.Mergeable,
                    "CONFLICTING" => Mergeable.Conflicting,
                    _ => Mergeable.Unknown,
                },
                Text(pull, "baseRefName"), BaseHead(pull),
                pull.TryGetProperty("mergeCommit", out var commit) && commit.ValueKind == JsonValueKind.Object
                && Text(commit, "oid") is { Length: > 0 } sha
                    ? Maybe.From(sha)
                    : Maybe<string>.None)
            {
                // Only an explicit false counts (Deskbar task cf33474c): an answer without the field is read as "GitHub can
                // rebase it", so a missing flag never asks a session for a rebase. CannotLand reads it only once mergeable
                // is known, because GitHub answers false while it is still computing.
                CanBeRebased = !(pull.TryGetProperty("canBeRebased", out var rebase) && rebase.ValueKind == JsonValueKind.False),
                // Only an explicit false (Deskbar-reports #59): an answer without the field still gets its rebase nudge.
                ViewerDidAuthor = !(pull.TryGetProperty("viewerDidAuthor", out var mine) && mine.ValueKind == JsonValueKind.False),
                Behind = Text(pull, "mergeStateStatus").Equals("BEHIND", StringComparison.OrdinalIgnoreCase),
                SitsOnBaseHead = SitsOnBaseHead(pull),
                HeadCommit = HeadCommitOf(pull).Match(commit => Text(commit, "oid"), () => ""),
                Checks = HeadCommitOf(pull).Match(ChecksOf, () => HeadChecks.None),
                Draft = pull.TryGetProperty("isDraft", out var draft) && draft.ValueKind == JsonValueKind.True,
                Tests = OwnTestsOf(link, pull),
                // The merge commit's runs and when it merged (report #70): read only for a merged pull request, so
                // GitHub's test merge of an open one can never look like a merge that broke main.
                // When it was opened (report #80, RepoWatch.RedMain.cs's FixOpen): a pull request opened after the merge that
                // broke main, and green, is that main's fix.
                CreatedAt = DateTimeOffset.TryParse(Text(pull, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var createdAt)
                    ? createdAt
                    : null,
                MergedAt = state.Value == PullRequestState.Merged
                    && DateTimeOffset.TryParse(Text(pull, "mergedAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var mergedAt)
                        ? mergedAt
                        : null,
                MergeChecks = state.Value == PullRequestState.Merged && pull.TryGetProperty("mergeCommit", out var merge) && merge.ValueKind == JsonValueKind.Object
                    ? ChecksOn(merge)
                    : [],
            }
            : Result.Failure<PullFacts>($"gh gave an unknown state for {link.Label}: {Text(pull, "state")}");

    /// <summary>
    /// What `gh run list --json name,status,conclusion,url,createdAt,event` printed, read: each run's name, link, whether
    /// it finished (status "completed") and its conclusion lower case ("" while it runs, since GitHub gives null), plus
    /// when it started and on what event, by which a run a newer merge cancelled finds its successor (task 08bafb3c).
    /// </summary>
    public static Result<IReadOnlyList<RunFacts>> ParseRuns(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? Result.Success<IReadOnlyList<RunFacts>>(document.RootElement.EnumerateArray()
                    .Select(run => new RunFacts(Text(run, "name"), Text(run, "url"),
                        Text(run, "status").Equals("completed", StringComparison.OrdinalIgnoreCase),
                        Text(run, "conclusion").ToLowerInvariant())
                    {
                        CreatedAt = DateTimeOffset.TryParse(Text(run, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                            ? at
                            : null,
                        Event = Text(run, "event"),
                    })
                    .ToArray())
                : Result.Failure<IReadOnlyList<RunFacts>>($"gh's run list is not an array: {json}");
        }
        catch (JsonException e)
        {
            return Result.Failure<IReadOnlyList<RunFacts>>($"gh's answer is not JSON: {e.Message}");
        }
    }
}

/// <summary>GitHub's mergeable flag: Unknown while it is still computing (neither a conflict nor a clear).</summary>
public enum Mergeable { Unknown, Mergeable, Conflicting }

/// <summary>
/// What one poll learned about one pull request: its state, whether it merges cleanly, its base branch and that branch's
/// head commit, and (once merged) its merge commit.
/// </summary>
public sealed record PullFacts(PullRequestLink Link, PullRequestState State, Mergeable Mergeable, string BaseRef, string BaseHead,
    Maybe<string> MergeCommit)
{
    /// <summary>GitHub's canBeRebased: "Rebase and merge" can replay its commits onto the base. Meaningless while Mergeable is Unknown.</summary>
    public bool CanBeRebased { get; init; } = true;

    /// <summary>
    /// The repository's rebaseMergeAllowed (Deskbar-reports #61, #71). False in a squash-only repository, where GitHub
    /// answers canBeRebased false for every pull request, so CannotLand ignores that flag there.
    /// </summary>
    public bool RebaseMergeAllowed { get; init; } = true;

    /// <summary>
    /// GitHub's viewerDidAuthor: the gh account opened this pull request. False for a colleague's pull request recorded on
    /// a task as a reference (Deskbar-reports #59), which the watch never asks a session to rebase.
    /// </summary>
    public bool ViewerDidAuthor { get; init; } = true;

    /// <summary>mergeStateStatus BEHIND: the repository requires it to be up to date before it merges, and it is not.</summary>
    public bool Behind { get; init; }

    /// <summary>
    /// The pull request's first commit has the base's head as its only parent: the branch already sits on the base's tip,
    /// a rebase changes nothing, so canBeRebased false is no reason to ask for one (Deskbar-reports #150).
    /// </summary>
    public bool SitsOnBaseHead { get; init; }

    /// <summary>
    /// The pull request's head commit (its last commit's oid), "" when gh did not say. The checks below are this
    /// commit's, and a push makes a new head, so the CI-finished nudge is told once per head (Deskbar task e741a4e0).
    /// </summary>
    public string HeadCommit { get; init; } = "";

    /// <summary>The head commit's check rollup (statusCheckRollup.state), None when it has no checks (yet).</summary>
    public HeadChecks Checks { get; init; } = HeadChecks.None;

    /// <summary>GitHub's isDraft.</summary>
    public bool Draft { get; init; }

    /// <summary>The check its repository requires before a merge, on the head commit (RepoWatch.TestsHold.cs).</summary>
    public OwnTests Tests { get; init; }

    /// <summary>When it was opened; null when gh did not say (report #80).</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>When it merged; null while open or closed, or when gh did not say (report #70).</summary>
    public DateTimeOffset? MergedAt { get; init; }

    /// <summary>
    /// The merge commit's check runs and statuses, folded as main's are (report #70): empty unless merged. The red main
    /// reads them to find the tracked merge that broke main when no merge follow is left to say so.
    /// </summary>
    public ValueList<MainCheck> MergeChecks { get; init; } = [];

    /// <summary>
    /// The pull requests that have this one's base branch as their head, open or merged (Deskbar-reports #179): asked only
    /// when it just merged into a branch that is not the default one (RepoWatch.NeedTakers), empty otherwise.
    /// </summary>
    public ValueList<Taker> Takers { get; init; } = [];

    /// <summary>
    /// The repository's default branch as the same answer saw it (task fdf06e82): the same on every fact of one poll, read
    /// once by RepoWatch.ParseRepository. None when the answer did not carry it.
    /// </summary>
    public Maybe<MainFacts> Main { get; init; }
}

/// <summary>
/// GitHub's statusCheckRollup state on a pull request's head commit, folded to what the CI-finished nudge needs (Deskbar
/// task e741a4e0): None (no checks, or none reported yet), Pending (PENDING, or EXPECTED: a required check that has not
/// reported), Success, Failure (FAILURE or ERROR).
/// </summary>
public enum HeadChecks { None, Pending, Success, Failure }

/// <summary>One workflow run on a merge commit; <see cref="Conclusion"/> is lower case and "" while it runs.</summary>
public sealed record RunFacts(string Name, string Url, bool Finished, string Conclusion)
{
    /// <summary>When the run started; null when gh did not say. Orders a cancelled run's successors (task 08bafb3c).</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>The event that started the run ("push", "workflow_dispatch", ...); "" when gh did not say.</summary>
    public string Event { get; init; } = "";
}

/// <summary>
/// What a task's session waits for while Deskbar follows its merge's runs (RepoWatch.RunWaitOf, task 6467ebcd): the words
/// the page's header shows, and the run to link, if a look has seen one still running.
/// </summary>
public sealed record RunWait(string Words, Maybe<RunFacts> Run);

/// <summary>A message for the session of a task; Deskbar's watch sent it, so it leaves no line in the task's thread.</summary>
public sealed record WatchNudge(Guid TaskId, string Text)
{
    /// <summary>
    /// It is delivered to a task its session marked Done as well (CommentWaker's StillDue), where the pull request watch's
    /// news stops. The issue watch's news sets it (Deskbar task 4c1efc97, review finding 1): the other side asking for more
    /// after the work was handed over is exactly what a Done task must still hear, and the comment is already remembered
    /// as seen, so a dropped nudge would never come again.
    /// </summary>
    public bool ReachesDone { get; init; }

    /// <summary>
    /// What the wake ledger records for the turn it starts (WakeLedger, Deskbar task ec5efb52). The watch's own news, a
    /// settled deploy question and a folded-in duplicate are all watch-nudge; the keeper's "carry on" after the usage limit
    /// rides this road too and says limit-resume, so the ledger can tell a burst of those apart.
    /// </summary>
    public WakeReason Reason { get; init; } = WakeReason.WatchNudge;

    /// <summary>
    /// It asks the session to rebase its open pull request because GitHub cannot land it by itself (RepoWatch.CannotLand;
    /// a base that merely moved no longer asks, Deskbar task cf33474c). Such a nudge is not held for a slot when the pace
    /// is merely full (CommentWaker's PastFullPace), because that pull request is one the user cannot merge and only a
    /// session can do the rebase (the user, Deskbar task ce120532, 2026-12-01). Measured that morning: the watch saw main move and wrote the nudges,
    /// and 18 to 20 of them sat behind the pace while the user waited to merge Deskbar #856 and asked why nothing rebased.
    /// A pace of 0 (the reserve, the week's reserve, the usage watch's hold, the machine busy) still holds it: there the
    /// reserve stop would kill the woken session, maybe in the middle of its rebase (review finding). The usage limit's
    /// inbox rule and the user's hold apply to it as well.
    /// </summary>
    public bool Rebase { get; init; }

    /// <summary>
    /// It tells a task that main is red and the fix is its own (Deskbar task b2b6e226): the owner told afresh, told its fix
    /// did not turn main green, an heir, or a followed merge whose run failed. Like a rebase nudge it skips a full usage
    /// pace, but not a pace of 0 (CommentWaker's PastFullPace). Measured on 2026-12-18: personalized-health's main went red
    /// at 10:00:05Z, the watch saw it at 10:00:29, and the owner's nudge then waited until 10:11:57 for a free slot, behind
    /// 25 other held messages, while every merge on that repository waited on the red main. Petre picked this on the task.
    /// The waiting tasks' "leave it to the owner" and the green news still wait their turn: nothing waits on those.
    /// </summary>
    public bool MainIsRed { get; init; }

    /// <summary>
    /// The pull requests (PullRequestLink.Key, ordered) the nudge is about: a rebase nudge held for a task is held once per
    /// set of these, so a second pull request's rebase is not dropped as a repeat of the first's (review finding).
    /// A ValueList, not an array: a record compares an array by reference, so two nudges with the same keys were unequal,
    /// which failed DeployPullRequestTests on main and on every pull request after Deskbar 0442d644.
    /// </summary>
    public ValueList<string> PullRequests { get; init; } = [];

    /// <summary>
    /// The sender already counted the wake against the cap (ClaudeSessions.WakeNoteStops calls Woke and only then sends
    /// it), so CommentWaker does not hold it for a slot (usage pacing step 3): it would count the same wake twice and hold
    /// the last of each batch behind its own phantom slot.
    /// </summary>
    public bool SlotTaken { get; init; }

    /// <summary>
    /// Only for a session in the middle of a turn (the machine-busy pause, task c454d19a, BusyPause): it goes into the
    /// session's mid-turn file, which the mail hook hands over after its next tool call, and is dropped when the session is
    /// not in a turn by the time it is delivered. It never starts a turn of its own, so it is never held for a slot.
    /// </summary>
    public bool MidTurnOnly { get; init; }

    /// <summary>
    /// PR comment watch (docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "The flow", step 7): a session that
    /// is not running when this nudge arrives is started again (a capped carry-on start) rather than just missing it.
    /// TaskService.IssueLooked sets it for asked, picked-up and filed threads, where the other side's reply is what the
    /// session was waiting for, often after it ended; not for a task's own pull request (side Author).
    /// </summary>
    public bool StartsNew { get; init; }

    /// <summary>
    /// The other side finished what the task asked on a thread (Deskbar task f1539add, IssueStep.Finished): the one line
    /// (TaskIssues.OutcomeLine) the task is handed to its user with when no session of it can take this nudge, so the task
    /// does not sit "in progress" for ever. Null on every other nudge. Kept in watch-nudges.json with the nudge.
    /// </summary>
    public string? Outcome { get; init; }

    /// <summary>
    /// The thread line written when this nudge starts a new session (StartsNew), in place of CommentWaker's
    /// StartedNewForWatchLine, which speaks of a reply on GitHub. Set by a deploy recipe's match (Deskbar-reports #131,
    /// DeployRecipes.StartedNewLine), whose new session must read in the thread what to finish. Null on every other nudge.
    /// </summary>
    public string? StartedNewLine { get; init; }
}

/// <summary>
/// A merge Deskbar saw happen (the pull request was Open, then Merged) and now follows: until every workflow run on
/// <see cref="MergeCommit"/> finished, or three hours after <see cref="Since"/>.
/// </summary>
public sealed record FollowedMerge(Guid TaskId, PullRequestLink Link, string MergeCommit, DateTimeOffset Since)
{
    /// <summary>
    /// The branch the pull request merged into ("" when unknown): where the run that took over from a cancelled one is
    /// looked for (task 08bafb3c). For a merge another pull request carried on, the branch THAT one merged into.
    /// </summary>
    public string Base { get; init; } = "";

    /// <summary>
    /// For a pull request merged into another feature branch (Deskbar-reports #179, RepoWatch.Stacked.cs): the pull request
    /// that takes that branch on. While <see cref="Waiting"/> it is still to merge; after that <see cref="MergeCommit"/> is
    /// its merge commit. <see cref="Link"/> stays the task's own pull request. Null for every other merge.
    /// </summary>
    public PullRequestLink? Carrier { get; init; }

    /// <summary>Whether it waits for <see cref="Carrier"/> to merge: no runs are followed yet and no limit counts.</summary>
    public bool Waiting { get; init; }

    /// <summary>
    /// The repository's default branch when <see cref="Base"/> is another one (Deskbar-reports #179), so the end of the follow
    /// can say the change may not have shipped; "" for a merge into the default branch.
    /// </summary>
    public string Default { get; init; } = "";

    /// <summary>The pull request whose merge ships the change: the carrier, or the task's own.</summary>
    public PullRequestLink Merged => Carrier ?? Link;
}

/// <summary>
/// The watch's memory, in memory only (a restart starts from <see cref="Empty"/>: a pull request GitHub still cannot
/// land is told again). <see cref="Following"/> is the exception: TaskService saves it to follows.json and takes it back at
/// start (FollowsFile, task 425d78cb), so a restart in the middle of a follow still wakes the session when the runs end.
/// <see cref="Seen"/>: the last state seen per pull request (link key). <see cref="ConflictNudged"/>: per link key, the
/// base head at which two polls in a row said GitHub cannot land the pull request (RepoWatch.CannotLand: a conflict,
/// commits it cannot rebase, or behind where the repository requires up to date; a first sighting is only in
/// <see cref="BlockSeen"/>, Deskbar-reports #124); a clear removes the entry, so it also says which
/// pull requests still need a rebase (RepoWatch.RebaseStillDue). <see cref="LastSuccess"/>: the last successful poll per
/// "owner/repo" lower case. The last head seen per base branch used to be kept too, for a "base moved" nudge that Deskbar
/// task cf33474c removed: a base that merely moved is GitHub's to rebase at the merge, not a session's.
/// </summary>
public sealed record RepoWatchState(
    IReadOnlyDictionary<string, PullRequestState> Seen,
    IReadOnlyDictionary<string, string> ConflictNudged,
    IReadOnlyList<FollowedMerge> Following,
    IReadOnlyDictionary<string, DateTimeOffset> LastSuccess)
{
    /// <summary>
    /// The runs the last look saw on each followed merge (task 6467ebcd), keyed by its task and pull request: what
    /// RepoWatch.RunWaitOf names on the task's page. An entry leaves with its follow.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<RunFacts>> RunsSeen { get; init; } = new Dictionary<string, IReadOnlyList<RunFacts>>();

    /// <summary>
    /// Per open pull request (link key), its head commit and that commit's checks as the last poll saw them (Deskbar task
    /// e741a4e0): the CI-finished nudge fires when a poll finds the checks finished on a head this memory holds as
    /// unfinished, or on a new head (a push the watch saw). An entry leaves once its pull request is seen merged or
    /// closed, or is no longer in flight (RepoWatch.Pruned); never by age (Deskbar-reports #146). Saved with the open
    /// pull requests of Seen to watch-memory.json and taken back at start (RepoWatch.Memory.cs).
    /// </summary>
    public IReadOnlyDictionary<string, SeenChecks> ChecksSeen { get; init; } = new Dictionary<string, SeenChecks>();

    /// <summary>
    /// Per "owner/repo" lower case, its main while it is red (Deskbar task fdf06e82, RepoWatch.RedMain.cs): who owns the
    /// fix and who was told to wait. An entry leaves when main is green again.
    /// </summary>
    public IReadOnlyDictionary<string, RedMain> RedMains { get; init; } = new Dictionary<string, RedMain>();

    /// <summary>
    /// Per "owner/repo|branch" (repository lower case), the last followed merge into that branch whose run failed before
    /// the poll saw main red (task fdf06e82): it owns the fix once the poll does, within an hour. Taken when a red main
    /// starts, cleared when main is seen passing.
    /// </summary>
    public IReadOnlyDictionary<string, Breaker> Breakers { get; init; } = new Dictionary<string, Breaker>();

    /// <summary>
    /// Per task and open pull request ("link key|task id"), the pull request's head commit when the watch last sent that task a rebase nudge about it (Deskbar-reports
    /// #91). While the task has an open question and the head has not moved, a base that moves again does not repeat the
    /// nudge (RepoWatch.HeldForAnswer). An entry leaves when GitHub can land the pull request, or when it ends.
    /// </summary>
    public IReadOnlyDictionary<string, string> RebaseAsked { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Per open pull request (link key), the base head at which the last poll with GitHub's answer saw it blocked
    /// (RepoWatch.CannotLand), told or not (Deskbar-reports #124). The rebase nudge fires only when the next poll sees the
    /// block again at the same base head, so a flag GitHub briefly reports while it recomputes after a move of the base
    /// never reaches a session. An entry leaves when a poll sees the pull request clear, merged or closed.
    /// </summary>
    public IReadOnlyDictionary<string, string> BlockSeen { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Per "owner/repo" lower case, when its current run of failed looks began (Deskbar task a009b01f, RepoWatch.Blind.cs):
    /// set by the first failed look, gone with the next successful one. In memory only: a restart starts every repository
    /// afresh, and the first look after it settles whether the run goes on.
    /// </summary>
    public IReadOnlyDictionary<string, DateTimeOffset> FailingSince { get; init; } = new Dictionary<string, DateTimeOffset>();

    /// <summary>
    /// Per "owner/repo" lower case, when its last look failed (task a009b01f): a failure long after the one before it starts
    /// a new run (RepoWatch.Blind.cs, RunGoesOnWithin). Gone with the next successful look.
    /// </summary>
    public IReadOnlyDictionary<string, DateTimeOffset> LastFailed { get; init; } = new Dictionary<string, DateTimeOffset>();

    /// <summary>
    /// Per "owner/repo" lower case, the tasks told in the current blind spell to watch their pull requests themselves
    /// (RepoWatch.Failed), so none is told twice; the successful look that ends the spell tells them the watch is back.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<Guid>> BlindTold { get; init; } = new Dictionary<string, IReadOnlyList<Guid>>();

    public static readonly RepoWatchState Empty = new(
        new Dictionary<string, PullRequestState>(), new Dictionary<string, string>(), [], new Dictionary<string, DateTimeOffset>());
}

/// <summary>A pull request's head commit and its checks, as the poll at <see cref="At"/> saw them (RepoWatchState.ChecksSeen).</summary>
public sealed record SeenChecks(string Head, HeadChecks Checks, DateTimeOffset At)
{
    /// <summary>Whether it was a draft. Like <see cref="Tests"/> not saved to watch-memory.json: the first poll after a start reads both.</summary>
    public bool Draft { get; init; }

    /// <summary>The check its repository requires before a merge (RepoWatch.TestsHold.cs).</summary>
    public OwnTests Tests { get; init; }
}

/// <summary>
/// The memory after a poll and the nudges it produced, and the deploy pull requests whose end those nudges tell (task
/// 1565789d), which TaskService.Watched keeps on their tasks.
/// </summary>
public sealed record RepoWatchStep(RepoWatchState State, IReadOnlyList<WatchNudge> Nudges)
{
    public IReadOnlyList<DeployEnd> DeployEnded { get; init; } = [];

    /// <summary>
    /// Whether this step is a poll's answer (Poll), not the blind-spell bookkeeping (Recovered, Failed): only after a poll
    /// does TaskService make fix tasks for red mains nobody owns (task adf1e10d's review), so the grace counts from what
    /// that poll saw and a failed look makes none.
    /// </summary>
    public bool Polled { get; init; }
}

/// <summary>A deploy pull request (its PullRequestLink.Key) of a task whose merge or close the session is being told.</summary>
public sealed record DeployEnd(Guid TaskId, string Key);

/// <summary>A workflow run that failed on a followed merge commit; the manager is told (ManagerWakes) after the session is.</summary>
public sealed record RedRun(Guid TaskId, string Repository, string Name, string Url, DateTimeOffset At);

/// <summary>The memory after looking at one followed merge, the nudges it produced and any failed run.</summary>
public sealed record FollowStep(RepoWatchState State, IReadOnlyList<WatchNudge> Nudges, IReadOnlyList<RedRun> Red);
