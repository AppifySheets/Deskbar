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

    // Commits GitHub cannot replay onto the base one by one block "Rebase and merge" though the pull request is mergeable.
    [Fact]
    public void CommitsGitHubCannotRebaseNudgeOnce()
    {
        var (board, _) = Board(Pr1);
        var blocked = Open(Pr1, "h1") with { CanBeRebased = false };

        var first = Poll(RepoWatchState.Empty, board, blocked);

        var nudge = Assert.Single(first.Nudges);
        Assert.True(nudge.Rebase);
        Assert.Contains("GitHub cannot rebase and merge Deskbar #1 by itself: GitHub cannot rebase its commits onto main", nudge.Text);
        Assert.Empty(Poll(first.State, board, blocked).Nudges);
    }

    // A repository that requires branches to be up to date reports BEHIND, and there GitHub will not merge it as it is.
    [Fact]
    public void BehindWhereUpToDateIsRequiredNudges()
    {
        var (board, _) = Board(Pr1);

        var step = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1") with { Behind = true });

        Assert.Contains("requires it to be up to date", Assert.Single(step.Nudges).Text);
    }

    // GitHub answers canBeRebased false while mergeable is still UNKNOWN: that is no answer yet, so nothing fires.
    [Fact]
    public void CannotRebaseWhileUnknownNudgesNothing()
    {
        var (board, _) = Board(Pr1);

        Assert.Empty(Poll(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Unknown) with { CanBeRebased = false }).Nudges);
    }

    // The nudge sends the session to the pull request's own state right before the rebase and the push: the user may merge
    // it while the nudge waits, as happened with Deskbar #918.
    [Fact]
    public void RebaseNudgeSaysToCheckTheStateFirst()
    {
        var (board, _) = Board(Pr1);

        var text = Assert.Single(Poll(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting)).Nudges).Text;

        // Review finding: the check is GraphQL with canBeRebased, which gh pr view cannot show.
        Assert.Contains("pullRequest(number: 1) { state mergeable mergeStateStatus canBeRebased }", text);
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

        Assert.Empty(Poll(RepoWatchState.Empty, board, Open(Pr1, "h1") with { Behind = true }).Nudges);
        Assert.Single(Poll(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting) with { Behind = true }).Nudges);
    }

    // A rebase nudge waiting for delivery is due only while one of its pull requests is still open and still blocked.
    [Fact]
    public void RebaseStillDueOnlyWhileOpenAndBlocked()
    {
        var (board, _) = Board(Pr1);
        var blocked = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting)).State;
        Assert.True(RepoWatch.RebaseStillDue(blocked, [Pr1.Key]));

        // Merged meanwhile (the user resolved it on GitHub), or GitHub now says it can land it.
        Assert.False(RepoWatch.RebaseStillDue(Poll(blocked, board, Merged(Pr1)).State, [Pr1.Key]));
        Assert.False(RepoWatch.RebaseStillDue(Poll(blocked, board, Open(Pr1, "h1")).State, [Pr1.Key]));
        // Still computing: the memory stays, and so does the nudge.
        Assert.True(RepoWatch.RebaseStillDue(Poll(blocked, board, Open(Pr1, "h1", Mergeable.Unknown)).State, [Pr1.Key]));
        // Never seen (the memory starts empty after a restart): knowing nothing is no reason to drop it.
        Assert.True(RepoWatch.RebaseStillDue(RepoWatchState.Empty, [Pr1.Key]));
    }

    [Fact]
    public void SnoozedTaskIsNudgedForAConflict()
    {
        var (board, ids) = Board(Pr1);
        board = board.Snooze(ids[0], Now.AddDays(1), Now).Value;

        var step = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting));

        Assert.Equal(ids[0], step.Nudges.Single().TaskId);
        Assert.Contains("conflicts with main", step.Nudges.Single().Text);
    }

    [Fact]
    public void ConflictNudgesOncePerBaseHead()
    {
        var (board, _) = Board(Pr1);
        var first = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting));
        Assert.Single(first.Nudges);

        Assert.Empty(Poll(first.State, board, Open(Pr1, "h1", Mergeable.Conflicting)).Nudges);
        // The base moved and it still conflicts: a new head, a new nudge.
        var moved = Poll(first.State, board, Open(Pr1, "h2", Mergeable.Conflicting));
        Assert.Single(moved.Nudges);
        Assert.Contains("conflicts with main", moved.Nudges[0].Text);
    }

    // Review focus 5: GitHub still computing the flag is neither a conflict nor a clear.
    [Fact]
    public void UnknownMergeableNudgesNothing()
    {
        var (board, _) = Board(Pr1);
        var conflicted = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting)).State;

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

        Assert.True(Assert.Single(Poll(RepoWatchState.Empty, board, Open(Pr1, "h1", Mergeable.Conflicting)).Nudges).Rebase);
        Assert.False(Assert.Single(Poll(first, board, Merged(Pr1)).Nudges).Rebase);
    }

    // One task with two pull requests, one merging while the other conflicts in the same poll: the rebase goes as a
    // nudge of its own, so skipping the pace does not take the merge's news along, nor the merge hold the rebase back.
    [Fact]
    public void ARebaseAndAMergeOfOneTaskInOnePollAreTwoNudges()
    {
        var made = TaskBoard.Empty.Create("Two pull requests", Maybe<Guid>.None, Session, Now, Guid.NewGuid()).Value;
        var board = made.Board.AddPullRequest(made.Task.Id, Pr1, Now).Value.AddPullRequest(made.Task.Id, Pr2, Now).Value;
        var first = Poll(RepoWatchState.Empty, board, Open(Pr1, "h1"), Open(Pr2, "h1")).State;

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
}
