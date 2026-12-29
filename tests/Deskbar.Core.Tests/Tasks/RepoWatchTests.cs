using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The poll rules of the repository watch (Deskbar task c8e6967d): pure functions over a board, the memory and what gh
// said, so no test runs gh or a clock.
public sealed class RepoWatchTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
    const string Repository = "appifysheets/deskbar";

    static readonly PullRequestLink Pr1 = new("AppifySheets", "Deskbar", 1);
    static readonly PullRequestLink Pr2 = new("AppifySheets", "Deskbar", 2);
    static readonly TaskSession Session = new("s1", @"C:\repos\TaskSpaces", Now.AddHours(-1), Maybe<DateTimeOffset>.None);

    // A board of tasks, one per pull request given, each with a session and (as Create makes it) In progress.
    static (TaskBoard Board, IReadOnlyList<Guid> Ids) Board(params PullRequestLink[] links)
    {
        var board = TaskBoard.Empty;
        var ids = new List<Guid>();
        foreach (var link in links)
        {
            var made = board.Create($"Task for {link.Number}", Maybe<Guid>.None, new TaskSession($"s{link.Number}", @"C:\x", Now, Maybe<DateTimeOffset>.None), Now, Guid.NewGuid()).Value;
            board = made.Board.AddPullRequest(made.Task.Id, link, Now).Value;
            ids.Add(made.Task.Id);
        }
        return (board, ids);
    }

    static PullFacts Open(PullRequestLink link, string head, Mergeable mergeable = Mergeable.Mergeable) =>
        new(link, PullRequestState.Open, mergeable, "main", head, Maybe<string>.None);

    static PullFacts Merged(PullRequestLink link) =>
        new(link, PullRequestState.Merged, Mergeable.Unknown, "main", "h2", Maybe.From("merge1"));

    static RepoWatchStep Poll(RepoWatchState state, TaskBoard board, params PullFacts[] facts) =>
        RepoWatch.Poll(state, board, Repository, facts, Now);

    // Deskbar-reports #124: a block is told only once a second poll sees it at the same base head, so a test that wants
    // the rebase nudge polls the same answer twice and reads the second step.
    static RepoWatchStep Twice(RepoWatchState state, TaskBoard board, params PullFacts[] facts) =>
        Poll(Poll(state, board, facts).State, board, facts);

    // Deskbar task cf33474c (the user: "only do rebases if pr is still open AND it can't be rebase and merged from within
    // gh"): a base that merely moves asks for nothing. GitHub's "Rebase and merge" rebases a pull request that is only
    // behind by itself, and GitHub says MERGEABLE, canBeRebased true however far behind it is.
    [Fact]
    public void BaseMoveAloneNudgesNobody()
    {
        var (board, _) = Board(Pr1, Pr2);
        var first = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1"), Open(Pr2, "h1"));
        Assert.Empty(first.Nudges);

        Assert.Empty(Poll(first.State, board, Open(Pr1, "h2"), Open(Pr2, "h2")).Nudges);
    }

    // Deskbar-reports #124: personalized-health #1246 got the rebase nudge twice in one day while GitHub, asked right after
    // each, said MERGEABLE, CLEAN, canBeRebased true. A block one poll sees and the next does not is GitHub recomputing
    // after a move of the base, so it reaches nobody, and neither does one the base moved away from before it was seen twice.
    [Fact]
    public void ABlockSeenOnceIsToldToNobody()
    {
        var (board, _) = Board(Pr1);
        var blip = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1") with { CanBeRebased = false });
        Assert.Empty(blip.Nudges);

        var clear = Poll(blip.State, board, Open(Pr1, "h1"));
        Assert.Empty(clear.Nudges);
        Assert.Empty(clear.State.BlockSeen);
        Assert.False(RepoWatch.RebaseStillDue(clear.State, [Pr1.Key]));

        // Blocked again on the next move of the base, then on the move after: each base head seen only once.
        var next = Poll(clear.State, board, Open(Pr1, "h2") with { CanBeRebased = false });
        Assert.Empty(next.Nudges);
        Assert.Empty(Poll(next.State, board, Open(Pr1, "h3") with { CanBeRebased = false }).Nudges);
    }

    // GitHub still computing between the two looks (UNKNOWN) neither confirms nor forgets the block.
    [Fact]
    public void AnUnknownBetweenTwoBlockedPollsStillConfirms()
    {
        var (board, _) = Board(Pr1);
        var first = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting));
        var unknown = Poll(first.State, board, Open(Pr1, "h1", Mergeable.Unknown));
        Assert.Empty(unknown.Nudges);

        Assert.Single(Poll(unknown.State, board, Open(Pr1, "h1", Mergeable.Conflicting)).Nudges);
    }

    // Commits GitHub cannot replay onto the base one by one block "Rebase and merge" though the pull request is mergeable.
    [Fact]
    public void CommitsGitHubCannotRebaseNudgeOnce()
    {
        var (board, _) = Board(Pr1);
        var blocked = Open(Pr1, "h1") with { CanBeRebased = false };

        var first = Twice(RepoWatchState.Empty, board, blocked);

        var nudge = Assert.Single(first.Nudges);
        Assert.True(nudge.Rebase);
        Assert.Contains("GitHub cannot rebase and merge Deskbar PR #1 by itself: GitHub cannot rebase its commits onto main", nudge.Text);
        Assert.Empty(Poll(first.State, board, blocked).Nudges);
    }

    // Deskbar-reports #150: gepha-geo/intra-db #20 sat on main's tip (its one commit's parent was main's head, MERGEABLE,
    // BLOCKED by a review ruleset) and GitHub still answered canBeRebased false. A rebase there changes nothing, so the
    // flag asks for nothing.
    [Fact]
    public void CannotRebaseWhileOnBaseTipNudgesNobody()
    {
        var (board, _) = Board(Pr1);

        Assert.Empty(Twice(RepoWatchState.Empty, board, Open(Pr1, "h1") with { CanBeRebased = false, SitsOnBaseHead = true }).Nudges);
    }

    // Off the base's tip (behind it, or a merge of main resolved in the branch), the same flag still asks for the rebase.
    [Fact]
    public void CannotRebaseOffBaseTipStillNudges()
    {
        var (board, _) = Board(Pr1);

        var step = Twice(RepoWatchState.Empty, board, Open(Pr1, "h1") with { CanBeRebased = false, SitsOnBaseHead = false });

        Assert.Contains("GitHub cannot rebase its commits onto main", Assert.Single(step.Nudges).Text);
    }

    // Deskbar-reports #61, #71: a squash-only repository (rebaseMergeAllowed false) answers canBeRebased false for every
    // pull request, and its squash button lands a clean one anyway, so that flag asks for nothing there.
    [Fact]
    public void CannotRebaseInSquashOnlyRepositoryNudgesNobody()
    {
        var (board, _) = Board(Pr1);

        Assert.Empty(Poll(RepoWatchState.Empty, board, Open(Pr1, "h1") with { CanBeRebased = false, RebaseMergeAllowed = false }).Nudges);
    }

    // A conflict still blocks a squash-only repository: its merge button cannot land that either.
    [Fact]
    public void ConflictInSquashOnlyRepositoryStillNudges()
    {
        var (board, _) = Board(Pr1);

        var step = Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting) with { CanBeRebased = false, RebaseMergeAllowed = false });

        Assert.Contains("conflicts with main", Assert.Single(step.Nudges).Text);
    }

    // Deskbar-reports #59: a colleague's pull request recorded on the task (viewerDidAuthor false) is never the session's
    // to rebase, even where GitHub really cannot land it.
    [Fact]
    public void SomeoneElsesPullRequestGetsNoRebaseNudge()
    {
        var (board, _) = Board(Pr1);

        Assert.Empty(Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting) with { ViewerDidAuthor = false }).Nudges);
    }

    // A repository that requires branches to be up to date reports BEHIND, and there GitHub will not merge it as it is.
    [Fact]
    public void BehindWhereUpToDateIsRequiredNudges()
    {
        var (board, _) = Board(Pr1);

        var step = Twice(RepoWatchState.Empty, board, Open(Pr1, "h1") with { Behind = true });

        Assert.Contains("requires it to be up to date", Assert.Single(step.Nudges).Text);
    }

    // GitHub answers canBeRebased false while mergeable is still UNKNOWN: that is no answer yet, so nothing fires.
    [Fact]
    public void CannotRebaseWhileUnknownNudgesNothing()
    {
        var (board, _) = Board(Pr1);

        Assert.Empty(Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Unknown) with { CanBeRebased = false }).Nudges);
    }

    // The nudge sends the session to the pull request's own state right before the rebase and the push: the user may merge
    // it while the nudge waits, as happened with Deskbar #918.
    [Fact]
    public void RebaseNudgeSaysToCheckTheStateFirst()
    {
        var (board, _) = Board(Pr1);

        var text = Assert.Single(Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting)).Nudges).Text;

        // Review finding: the check is GraphQL with canBeRebased, which gh pr view cannot show.
        // Deskbar-reports #150: and with where the branch sits, since canBeRebased false on the base's tip is no block.
        Assert.Contains("pullRequest(number: 1) { state mergeable mergeStateStatus canBeRebased baseRef { target { oid } } firstCommit: commits(first: 1)", text);
        Assert.Contains("repository(owner: \"AppifySheets\", name: \"Deskbar\")", text);
        Assert.Contains("If it merged, closed or GitHub can now land it, leave it alone", text);
    }

    // Review finding: in a repository that requires up to date, a BEHIND pull request is a new block at every base head,
    // so a snoozed task is spared it (as it was spared base moves); a conflict still reaches it.
    [Fact]
    public void SnoozedTaskIsNotNudgedForBehindOnly()
    {
        var (board, ids) = Board(Pr1);
        board = board.Snooze(ids[0], Now.AddDays(1), Now).Value;

        Assert.Empty(Twice(RepoWatchState.Empty, board, Open(Pr1, "h1") with { Behind = true }).Nudges);
        Assert.Single(Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting) with { Behind = true }).Nudges);
    }

    // A rebase nudge waiting for delivery is due only while one of its pull requests is still open and still blocked.
    [Fact]
    public void RebaseStillDueOnlyWhileOpenAndBlocked()
    {
        var (board, _) = Board(Pr1);
        var blocked = Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting)).State;
        Assert.True(RepoWatch.RebaseStillDue(blocked, [Pr1.Key]));

        // Merged meanwhile (the user resolved it on GitHub), or GitHub now says it can land it.
        Assert.False(RepoWatch.RebaseStillDue(Poll(blocked, board, Merged(Pr1)).State, [Pr1.Key]));
        Assert.False(RepoWatch.RebaseStillDue(Poll(blocked, board, Open(Pr1, "h1")).State, [Pr1.Key]));
        // Still computing: the memory stays, and so does the nudge.
        Assert.True(RepoWatch.RebaseStillDue(Poll(blocked, board, Open(Pr1, "h1", Mergeable.Unknown)).State, [Pr1.Key]));
        // Never seen (the memory starts empty after a restart): knowing nothing is no reason to drop it.
        Assert.True(RepoWatch.RebaseStillDue(RepoWatchState.Empty, [Pr1.Key]));
    }

    // Deskbar task 8d3eeb72: the stalled ask tells a session waiting on a colleague's merge to snooze its task, since the
    // merge wakes it all the same.
    [Fact]
    public void SnoozedTaskIsToldOfItsMerge()
    {
        var (board, ids) = Board(Pr1);
        board = board.Snooze(ids[0], Now.AddDays(1), Now).Value;
        var open = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1")).State;

        Assert.Equal(ids[0], Assert.Single(Poll(open, board, Merged(Pr1)).Nudges).TaskId);
    }

    [Fact]
    public void SnoozedTaskIsNudgedForAConflict()
    {
        var (board, ids) = Board(Pr1);
        board = board.Snooze(ids[0], Now.AddDays(1), Now).Value;

        var step = Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting));

        Assert.Equal(ids[0], step.Nudges.Single().TaskId);
        Assert.Contains("conflicts with main", step.Nudges.Single().Text);
    }

    [Fact]
    public void ConflictNudgesOncePerBaseHead()
    {
        var (board, _) = Board(Pr1);
        var first = Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting));
        Assert.Single(first.Nudges);

        Assert.Empty(Poll(first.State, board, Open(Pr1, "h1", Mergeable.Conflicting)).Nudges);
        // The base moved and it still conflicts: a new head, a new nudge, once a second poll sees it there too.
        Assert.Empty(Poll(first.State, board, Open(Pr1, "h2", Mergeable.Conflicting)).Nudges);
        var moved = Twice(first.State, board, Open(Pr1, "h2", Mergeable.Conflicting));
        Assert.Single(moved.Nudges);
        Assert.Contains("conflicts with main", moved.Nudges[0].Text);
    }

    // Deskbar-reports #91: the session asked the user about the conflict instead of rebasing, and every move of main
    // repeated the same nudge. While the task's question is open and the head has not moved, the repeat is held.
    [Fact]
    public void ConflictRepeatWaitsWhileTheTaskAsks()
    {
        var (board, ids) = Board(Pr1);
        var first = Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting) with { HeadCommit = "c1" });
        Assert.Single(first.Nudges);

        var asking = board.Ask(ids[0], "Resolve the conflict by dropping main's new code?", Now).Value;
        var moved = Twice(first.State, asking, Open(Pr1, "h2", Mergeable.Conflicting) with { HeadCommit = "c1" });
        Assert.Empty(moved.Nudges);

        // A push the session made (a new head) that still conflicts is told again, question or not.
        var pushed = Twice(moved.State, asking, Open(Pr1, "h3", Mergeable.Conflicting) with { HeadCommit = "c2" });
        Assert.Single(pushed.Nudges);

        // Once the question is answered, the next move of the base nudges as before.
        var answered = Twice(pushed.State, board, Open(Pr1, "h4", Mergeable.Conflicting) with { HeadCommit = "c2" });
        Assert.Single(answered.Nudges);
    }

    // Review finding: GitHub sometimes leaves the head commit out of its answer. An empty head would match every later
    // empty head, so a push could never lift the hold; it never holds instead.
    [Fact]
    public void EmptyHeadNeverHoldsTheRepeat()
    {
        var (board, ids) = Board(Pr1);
        var first = Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting));
        var asking = board.Ask(ids[0], "Drop main's new code?", Now).Value;

        Assert.Single(Twice(first.State, asking, Open(Pr1, "h2", Mergeable.Conflicting)).Nudges);
    }

    // A question asked before the conflict (say, "merge it") never holds the first nudge of a blocked spell, and a clear
    // starts a new spell.
    [Fact]
    public void FirstConflictNudgeReachesATaskThatAsks()
    {
        var (board, ids) = Board(Pr1);
        var asking = board.Ask(ids[0], "Merge it?", Now).Value;

        var first = Twice(RepoWatchState.Empty, asking, Open(Pr1, "h1", Mergeable.Conflicting) with { HeadCommit = "c1" });
        Assert.Single(first.Nudges);

        var clear = Poll(first.State, asking, Open(Pr1, "h2") with { HeadCommit = "c1" });
        Assert.Empty(clear.Nudges);
        Assert.Empty(clear.State.RebaseAsked);
        Assert.Single(Twice(clear.State, asking, Open(Pr1, "h3", Mergeable.Conflicting) with { HeadCommit = "c1" }).Nudges);
    }

    // Review focus 5: GitHub still computing the flag is neither a conflict nor a clear.
    [Fact]
    public void UnknownMergeableNudgesNothing()
    {
        var (board, _) = Board(Pr1);
        var conflicted = Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting)).State;

        var step = Poll(conflicted, board, Open(Pr1, "h1", Mergeable.Unknown));

        Assert.Empty(step.Nudges);
        Assert.Equal(conflicted.ConflictNudged, step.State.ConflictNudged);
    }

    // Deskbar task ce120532: a conflict asks for a rebase, which skips the usage pace (WatchNudge.Rebase); a merge's news
    // does not.
    [Fact]
    public void ConflictNudgeAsksForARebaseAndAMergeDoesNot()
    {
        var (board, _) = Board(Pr1);
        var first = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1")).State;

        Assert.True(Assert.Single(Twice(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting)).Nudges).Rebase);
        Assert.False(Assert.Single(Poll(first, board, Merged(Pr1)).Nudges).Rebase);
    }

    // One task with two pull requests, one merging while the other conflicts in the same poll: the rebase goes as a
    // nudge of its own, so skipping the pace does not take the merge's news along, nor the merge hold the rebase back.
    [Fact]
    public void ARebaseAndAMergeOfOneTaskInOnePollAreTwoNudges()
    {
        var made = TaskBoard.Empty.Create("Two pull requests", Maybe<Guid>.None, Session, Now, Guid.NewGuid()).Value;
        var board = made.Board.AddPullRequest(made.Task.Id, Pr1, Now).Value.AddPullRequest(made.Task.Id, Pr2, Now).Value;
        var first = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1"), Open(Pr2, "h2", Mergeable.Conflicting)).State;

        var step = Poll(first, board, Merged(Pr1), Open(Pr2, "h2", Mergeable.Conflicting));

        Assert.Equal(2, step.Nudges.Count);
        Assert.All(step.Nudges, n => Assert.Equal(made.Task.Id, n.TaskId));
        Assert.Contains("conflicts with main", Assert.Single(step.Nudges, n => n.Rebase).Text);
        Assert.Contains("merged", Assert.Single(step.Nudges, n => !n.Rebase).Text);
    }

    [Fact]
    public void OpenThenMergedIsFollowedAndNudged()
    {
        var (board, ids) = Board(Pr1);
        var seen = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1")).State;

        var step = Poll(seen, board, Merged(Pr1));

        var followed = Assert.Single(step.State.Following);
        // The base branch comes along, where a cancelled run's successor is looked for (task 08bafb3c).
        Assert.Equal(new FollowedMerge(ids[0], Pr1, "merge1", Now) { Base = "main" }, followed);
        Assert.Contains("merged", step.Nudges.Single().Text);
    }

    [Fact]
    public void FirstSeenMergedIsNotFollowed()
    {
        var (board, _) = Board(Pr1);

        var step = Poll(RepoWatchState.Empty, board, Merged(Pr1));

        Assert.Empty(step.State.Following);
        Assert.Empty(step.Nudges);
    }

    [Fact]
    public void DoneTaskIsNotInFlight()
    {
        var (board, ids) = Board(Pr1);
        board = board.SetStatus(ids[0], TaskStatus.Done, Now).Value;

        Assert.Empty(RepoWatch.InFlight(board, RepoWatchState.Empty));
    }

    [Fact]
    public void TaskWithoutSessionIsNotInFlight()
    {
        var (board, _) = Board(Pr1);
        var bare = new TaskBoard(board.Tasks.Select(t => t with { Sessions = [] }).ToArray());

        Assert.Empty(RepoWatch.InFlight(bare, RepoWatchState.Empty));
    }

    [Fact]
    public void ClosedUnmergedLeavesFlight()
    {
        var (board, _) = Board(Pr1);
        Assert.Single(RepoWatch.InFlight(board, RepoWatchState.Empty)[Repository]);
        var seenClosed = RepoWatchState.Empty with { Seen = new Dictionary<string, PullRequestState> { [Pr1.Key] = PullRequestState.Closed } };

        Assert.Empty(RepoWatch.InFlight(board, seenClosed));
    }

    [Fact]
    public void WatchedOnlyWithinFiveMinutesOfSuccess()
    {
        var (board, _) = Board(Pr1);
        var task = board.Tasks.Single();
        var state = RepoWatchState.Empty with
        {
            LastSuccess = new Dictionary<string, DateTimeOffset> { [Repository] = Now },
            Seen = new Dictionary<string, PullRequestState> { [Pr1.Key] = PullRequestState.Open },
        };

        Assert.True(RepoWatch.Watched(state, task, Now.AddMinutes(5)));
        Assert.False(RepoWatch.Watched(state, task, Now.AddMinutes(5).AddSeconds(1)));
        Assert.False(RepoWatch.Watched(RepoWatchState.Empty, task, Now));
    }

    // Review finding on task c8e6967d: a link Seen Merged that nothing follows has no watcher, so the prompt must not say so.
    [Fact]
    public void MergedAndNotFollowedIsNotWatched()
    {
        var (board, ids) = Board(Pr1);
        var task = board.Tasks.Single();
        var merged = RepoWatchState.Empty with
        {
            LastSuccess = new Dictionary<string, DateTimeOffset> { [Repository] = Now },
            Seen = new Dictionary<string, PullRequestState> { [Pr1.Key] = PullRequestState.Merged },
        };

        Assert.False(RepoWatch.Watched(merged, task, Now));
        Assert.True(RepoWatch.Watched(merged with { Following = [new FollowedMerge(ids[0], Pr1, "merge1", Now)] }, task, Now));
    }

    // --- THE PULL REQUEST'S OWN CI (Deskbar task e741a4e0) ---------------------------------------------------------------

    static PullFacts Checked(PullRequestLink link, string headCommit, HeadChecks checks) =>
        Open(link, "h1") with { HeadCommit = headCommit, Checks = checks };

    // Pending, then finished on the same head: the session hears it once, and not again while nothing changes.
    [Fact]
    public void ChecksPassingOnTheSameHeadNudgeOnce()
    {
        var (board, ids) = Board(Pr1);
        var running = Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc1234567", HeadChecks.Pending));
        Assert.Empty(running.Nudges);

        var passed = Poll(running.State, board, Checked(Pr1, "abc1234567", HeadChecks.Success));

        var nudge = Assert.Single(passed.Nudges);
        Assert.Equal(ids[0], nudge.TaskId);
        Assert.False(nudge.Rebase);
        Assert.Contains("The checks on Deskbar PR #1 passed (head abc1234)", nudge.Text);
        Assert.Empty(Poll(passed.State, board, Checked(Pr1, "abc1234567", HeadChecks.Success)).Nudges);
    }

    // A failure names the checks page and the commands that read it once, and says Deskbar watches the next run.
    [Fact]
    public void ChecksFailingNudgeWithWhereToLook()
    {
        var (board, _) = Board(Pr1);
        var running = Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc1234567", HeadChecks.Pending));

        var text = Assert.Single(Poll(running.State, board, Checked(Pr1, "abc1234567", HeadChecks.Failure)).Nudges).Text;

        Assert.Contains("A check failed on Deskbar PR #1 (head abc1234): https://github.com/AppifySheets/Deskbar/pull/1/checks", text);
        Assert.Contains("gh pr checks 1 --repo AppifySheets/Deskbar", text);
        Assert.Contains("start no watch of your own", text);
    }

    // Checks not reported yet (no rollup) count as unfinished: their end is told too.
    [Fact]
    public void ChecksFinishingAfterNoneYetNudge()
    {
        var (board, _) = Board(Pr1);
        var none = Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc1234567", HeadChecks.None));

        Assert.Single(Poll(none.State, board, Checked(Pr1, "abc1234567", HeadChecks.Success)).Nudges);
    }

    // First seen already finished (Deskbar started, or the pull request was put on the task, after its CI ended): nothing,
    // so a restart does not wake every session whose pull request is green.
    [Fact]
    public void ChecksFirstSeenFinishedNudgeNobody()
    {
        var (board, _) = Board(Pr1);

        Assert.Empty(Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc1234567", HeadChecks.Success)).Nudges);
        Assert.Empty(Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc1234567", HeadChecks.Failure)).Nudges);
    }

    // A push is a new head, and its run is told when it ends: also when it already finished by the first poll after the
    // push (review finding: a fast suite, or a push whose workflows all skip, ends inside the minute between polls).
    [Fact]
    public void ChecksOnANewHeadAreToldEvenWhenFinishedByTheFirstPoll()
    {
        var (board, _) = Board(Pr1);
        var running = Poll(RepoWatchState.Empty, board, Checked(Pr1, "aaa", HeadChecks.Pending));

        var pushed = Poll(running.State, board, Checked(Pr1, "bbb", HeadChecks.Success));
        Assert.Contains("head bbb", Assert.Single(pushed.Nudges).Text);
        Assert.Empty(Poll(pushed.State, board, Checked(Pr1, "bbb", HeadChecks.Success)).Nudges);

        var again = Poll(pushed.State, board, Checked(Pr1, "ccc", HeadChecks.Pending));
        Assert.Contains("head ccc", Assert.Single(Poll(again.State, board, Checked(Pr1, "ccc", HeadChecks.Failure)).Nudges).Text);
    }

    // Review finding of task e741a4e0, said directly since Deskbar-reports #146: a pull request whose task left flight
    // loses its checks memory (RepoWatch.Pruned), so when the task comes back, checks that finished meanwhile are not told
    // as news.
    [Fact]
    public void AMemoryOfATaskThatLeftFlightTellsNothing()
    {
        var (board, ids) = Board(Pr1);
        var running = Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc", HeadChecks.Pending));

        var done = board.SetStatus(ids[0], TaskStatus.Done, Now).Value;
        var pruned = RepoWatch.Pruned(running.State, done);
        Assert.False(pruned.ChecksSeen.ContainsKey(Pr1.Key));

        // Back in flight hours later: first seen again, so neither the old head's end nor a new head is told.
        Assert.Empty(RepoWatch.Poll(pruned, board, Repository, [Checked(Pr1, "abc", HeadChecks.Success)], Now.AddHours(3)).Nudges);
        Assert.Empty(RepoWatch.Poll(pruned, board, Repository, [Checked(Pr1, "def", HeadChecks.Failure)], Now.AddHours(3)).Nudges);
        // Nothing to forget: the very same memory comes back, so a tick with nothing to prune stores nothing.
        Assert.Same(running.State, RepoWatch.Pruned(running.State, board));
    }

    // Deskbar-reports #146: a pull request still in flight keeps its memory across any gap between polls (a PC asleep, a
    // run of failed polls, the shared rate limit spent). The age limit of five minutes used to drop it, and the session,
    // told to run no watch of its own, never heard its checks had finished.
    [Fact]
    public void AGapBetweenPollsStillTellsTheChecks()
    {
        var (board, _) = Board(Pr1);
        var running = Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc", HeadChecks.Pending));

        Assert.Single(RepoWatch.Poll(running.State, board, Repository, [Checked(Pr1, "abc", HeadChecks.Success)], Now.AddMinutes(4)).Nudges);
        Assert.Contains("passed", Assert.Single(RepoWatch.Poll(running.State, board, Repository, [Checked(Pr1, "abc", HeadChecks.Success)], Now.AddHours(3)).Nudges).Text);
        // A push during the gap is still a new head, told when its run has ended.
        Assert.Contains("head def", Assert.Single(RepoWatch.Poll(running.State, board, Repository, [Checked(Pr1, "def", HeadChecks.Failure)], Now.AddHours(3)).Nudges).Text);
    }

    // --- THE MEMORY OUTLIVES A RESTART (Deskbar-reports #146 and #152, RepoWatch.Memory.cs) ----------------------------

    // What the previous run saved, taken back into an empty memory as the app does at start.
    static RepoWatchState Restarted(RepoWatchState before, TaskBoard board, DateTimeOffset at) =>
        RepoWatch.Restored(RepoWatchState.Empty, board, WatchMemoryFile.Parse(WatchMemoryFile.Serialize(RepoWatch.Remembered(before, board))), at);

    // #146: the checks finished while Deskbar was off or updating itself. The first poll after the start tells them once.
    [Fact]
    public void ChecksThatFinishedDuringARestartAreTold()
    {
        var (board, ids) = Board(Pr1);
        var running = Poll(RepoWatchState.Empty, board, Checked(Pr1, "4edaf991", HeadChecks.Pending));

        var restarted = Restarted(running.State, board, Now.AddHours(10));
        var passed = RepoWatch.Poll(restarted, board, Repository, [Checked(Pr1, "4edaf991", HeadChecks.Success)], Now.AddHours(10));

        var nudge = Assert.Single(passed.Nudges);
        Assert.Equal(ids[0], nudge.TaskId);
        Assert.Contains("The checks on Deskbar PR #1 passed (head 4edaf99)", nudge.Text);
        Assert.Empty(Poll(passed.State, board, Checked(Pr1, "4edaf991", HeadChecks.Success)).Nudges);
    }

    // A restart that finds the checks finished as they were before it tells nothing: only a change is news.
    [Fact]
    public void ARestartAfterTheChecksWereToldTellsThemNotAgain()
    {
        var (board, _) = Board(Pr1);
        var passed = Poll(Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc", HeadChecks.Pending)).State, board, Checked(Pr1, "abc", HeadChecks.Success));

        Assert.Empty(Poll(Restarted(passed.State, board, Now), board, Checked(Pr1, "abc", HeadChecks.Success)).Nudges);
    }

    // #152: the pull request merged while Deskbar was off. The first poll after the start tells the merge and follows the
    // runs on its merge commit, as if Deskbar had never stopped.
    [Fact]
    public void AMergeDuringARestartIsToldAndFollowed()
    {
        var (board, ids) = Board(Pr1);
        var open = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1"));

        var merged = Poll(Restarted(open.State, board, Now), board, Merged(Pr1));

        Assert.Contains("Deskbar PR #1 merged", Assert.Single(merged.Nudges).Text);
        var followed = Assert.Single(merged.State.Following);
        Assert.Equal((ids[0], "merge1"), (followed.TaskId, followed.MergeCommit));
    }

    // Only pull requests in flight and last seen Open are kept: one merged, or whose task left flight, is not saved.
    [Fact]
    public void OnlyOpenPullRequestsInFlightAreRemembered()
    {
        var (board, ids) = Board(Pr1, Pr2);
        var state = Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc", HeadChecks.Pending), Open(Pr2, "h1")).State;

        Assert.Equal(
            [new RememberedPull(Pr1.Key, "abc", HeadChecks.Pending), new RememberedPull(Pr2.Key, "", HeadChecks.None)],
            RepoWatch.Remembered(state, board).OrderBy(p => p.Key, StringComparer.Ordinal));
        Assert.Equal([Pr2.Key], RepoWatch.Remembered(state, board.SetStatus(ids[0], TaskStatus.Done, Now).Value).Select(p => p.Key));
        Assert.Equal([Pr1.Key], RepoWatch.Remembered(Poll(state, board, Merged(Pr2)).State, board).Select(p => p.Key));
    }

    // A restore never overrides what the watch already holds, and a pull request whose task is gone is harmless: it is
    // not in flight, so it is never asked about and the next save leaves it out.
    [Fact]
    public void ARestoreKeepsWhatTheWatchAlreadyHolds()
    {
        var (board, _) = Board(Pr1);
        var now = Poll(RepoWatchState.Empty, board, Checked(Pr1, "new", HeadChecks.Success)).State;

        var restored = RepoWatch.Restored(now, board, [new RememberedPull(Pr1.Key, "old", HeadChecks.Pending), new RememberedPull("gone/repo#9", "x", HeadChecks.Pending)], Now);

        Assert.Equal("new", restored.ChecksSeen[Pr1.Key].Head);
        Assert.Equal([Pr1.Key], RepoWatch.Remembered(restored, board).Select(p => p.Key));
        Assert.False(restored.ChecksSeen.ContainsKey("gone/repo#9"));
        Assert.False(restored.Seen.ContainsKey("gone/repo#9"));
    }

    // Review finding: a pull request whose task left flight is forgotten, seen Open included, so when the task comes back
    // after the pull request merged meanwhile it is first seen merged and told nothing, also across a restart.
    [Fact]
    public void ATaskBackInFlightIsNotToldAMergeFromWhileItWasAway()
    {
        var (board, ids) = Board(Pr1);
        var open = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1")).State;
        var done = board.SetStatus(ids[0], TaskStatus.Done, Now).Value;

        var pruned = RepoWatch.Pruned(open, done);
        Assert.False(pruned.Seen.ContainsKey(Pr1.Key));
        Assert.Empty(Poll(pruned, board, Merged(Pr1)).Nudges);
        // A file saved before the task left flight is not taken back while it is out of flight.
        var file = RepoWatch.Remembered(open, board);
        Assert.Empty(RepoWatch.Restored(RepoWatchState.Empty, done, file, Now).Seen);
        // A closed link stays seen Closed, which is what keeps it out of flight.
        var closed = open with { Seen = new Dictionary<string, PullRequestState> { [Pr1.Key] = PullRequestState.Closed } };
        Assert.Equal(PullRequestState.Closed, RepoWatch.Pruned(closed, done).Seen[Pr1.Key]);
    }

    // The file reads back what it wrote; a broken entry is skipped.
    [Fact]
    public void TheWatchMemoryFileRoundTrips()
    {
        IReadOnlyList<RememberedPull> pulls = [new(Pr1.Key, "abc", HeadChecks.Failure), new(Pr2.Key, "", HeadChecks.None)];

        Assert.Equal(pulls, WatchMemoryFile.Parse(WatchMemoryFile.Serialize(pulls)));
        // Unknown checks (a newer build's, or a number) keep only "seen Open": no head, so no checks are told again.
        Assert.Equal([new RememberedPull("k", "", HeadChecks.None), new RememberedPull("n", "", HeadChecks.None)],
            WatchMemoryFile.Parse("""[{"Key":"k","Head":"h","Checks":"Later"},{"Key":"","Head":"h","Checks":"Pending"},{"Key":"n","Head":"h","Checks":"2"}]"""));
    }

    // A pass waits for a snoozed task's snooze to end; a failure still reaches it, as a conflict does.
    [Fact]
    public void ASnoozedTaskHearsAFailureButNotAPass()
    {
        var (board, ids) = Board(Pr1);
        board = board.Snooze(ids[0], Now.AddDays(1), Now).Value;
        var running = Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc", HeadChecks.Pending));

        Assert.Empty(Poll(running.State, board, Checked(Pr1, "abc", HeadChecks.Success)).Nudges);
        Assert.Contains("A check failed", Assert.Single(Poll(running.State, board, Checked(Pr1, "abc", HeadChecks.Failure)).Nudges).Text);
    }

    // A failed check re-run goes Pending again on the same head: its end is told again.
    [Fact]
    public void ARerunOnTheSameHeadIsToldAgain()
    {
        var (board, _) = Board(Pr1);
        var failed = Poll(Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc", HeadChecks.Pending)).State, board, Checked(Pr1, "abc", HeadChecks.Failure));
        Assert.Single(failed.Nudges);

        var rerun = Poll(failed.State, board, Checked(Pr1, "abc", HeadChecks.Pending));
        Assert.Empty(rerun.Nudges);
        Assert.Contains("passed", Assert.Single(Poll(rerun.State, board, Checked(Pr1, "abc", HeadChecks.Success)).Nudges).Text);
    }

    // The memory forgets a pull request once it is merged or closed.
    [Fact]
    public void ChecksMemoryForgetsAMergedPullRequest()
    {
        var (board, _) = Board(Pr1);
        var running = Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc", HeadChecks.Pending));
        Assert.True(running.State.ChecksSeen.ContainsKey(Pr1.Key));

        Assert.False(Poll(running.State, board, Merged(Pr1)).State.ChecksSeen.ContainsKey(Pr1.Key));
    }

    // A conflict and passing checks in one poll: the rebase nudge and the checks nudge travel apart (WatchNudge.Rebase).
    [Fact]
    public void ChecksNudgeTravelsApartFromTheRebaseNudge()
    {
        var (board, _) = Board(Pr1);
        // Already conflicting while the checks ran, so this poll is the second to see the block (Deskbar-reports #124).
        var running = Poll(RepoWatchState.Empty, board, Checked(Pr1, "abc", HeadChecks.Pending) with { Mergeable = Mergeable.Conflicting });

        var step = Poll(running.State, board, Checked(Pr1, "abc", HeadChecks.Success) with { Mergeable = Mergeable.Conflicting });

        Assert.Equal(2, step.Nudges.Count);
        Assert.Contains("passed", step.Nudges.Single(n => !n.Rebase).Text);
        Assert.Contains("conflicts with main", step.Nudges.Single(n => n.Rebase).Text);
    }
}
