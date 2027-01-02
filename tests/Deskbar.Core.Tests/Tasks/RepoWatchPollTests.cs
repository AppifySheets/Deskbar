using System.Reactive.Concurrency;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The clock of the repository watch (Deskbar task c8e6967d, RepoWatchPoll): what it asks, when, and that a failed look
// changes nothing. The rules themselves are tested in RepoWatchTests and RepoWatchFollowTests.
public sealed class RepoWatchPollTests
{
    static readonly DateTimeOffset Made = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
    static readonly PullRequestLink Pr1 = new("AppifySheets", "Deskbar", 1);

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    sealed class Poll : IDisposable
    {
        public TestScheduler Clock { get; } = new();
        public List<string> Repositories { get; } = [];
        public List<string> Runs { get; } = [];
        public Func<IReadOnlyList<PullRequestLink>, Result<IReadOnlyList<PullFacts>>> Answer { get; set; } = _ => Result.Failure<IReadOnlyList<PullFacts>>("gh is signed out");
        public Result<IReadOnlyList<RunFacts>> RunAnswer { get; set; } = Result.Failure<IReadOnlyList<RunFacts>>("gh is signed out");
        // The later runs of a cancelled run's workflow (task 08bafb3c), and what was asked for: "link@base:workflow/event".
        public Result<IReadOnlyList<RunFacts>> LaterAnswer { get; set; } = Result.Success<IReadOnlyList<RunFacts>>([]);
        public List<string> Later { get; } = [];
        public List<WatchNudge> Nudges { get; } = [];
        public TaskService Tasks { get; }
        public RepoWatchPoll Watcher { get; }

        // One Claude task with a session and the one pull request, so it is in flight.
        public Poll(bool withTask = true, PullRequestLink? other = null)
        {
            Clock.AdvanceTo(Made.UtcTicks);
            var board = TaskBoard.Empty;
            if (withTask)
            {
                var made = board.Create("Watched", Maybe<Guid>.None, new TaskSession("s1", @"C:\x", Made, Maybe<DateTimeOffset>.None), Made, Guid.NewGuid()).Value;
                board = made.Board.AddPullRequest(made.Task.Id, Pr1, Made).Value;
            }
            // A second task on a pull request of another repository, so a tick has two repositories to look at.
            if (other is not null)
            {
                var made = board.Create("Other", Maybe<Guid>.None, new TaskSession("s2", @"C:\y", Made, Maybe<DateTimeOffset>.None), Made, Guid.NewGuid()).Value;
                board = made.Board.AddPullRequest(made.Task.Id, other, Made).Value;
            }
            Tasks = new TaskService(new MemoryStore { Stored = board }, () => Clock.Now);
            Tasks.Load();
            Tasks.WatchNudges.Subscribe(Nudges.Add);
            Watcher = new RepoWatchPoll(Tasks,
                (repository, links) =>
                {
                    Repositories.Add($"{repository}:{string.Join(",", links.Select(l => l.Number))}");
                    return System.Threading.Tasks.Task.FromResult(Answer(links));
                },
                (link, sha) =>
                {
                    Runs.Add($"{link.Key}@{sha}");
                    return System.Threading.Tasks.Task.FromResult(RunAnswer);
                },
                Clock, Scheduler.Immediate,
                lookLater: (link, baseBranch, run) =>
                {
                    Later.Add($"{link.Key}@{baseBranch}:{run.Name}/{run.Event}");
                    return System.Threading.Tasks.Task.FromResult(LaterAnswer);
                });
        }

        public void Dispose() => Watcher.Dispose();
    }

    static Result<IReadOnlyList<PullFacts>> Open(IReadOnlyList<PullRequestLink> links, string head) =>
        Result.Success<IReadOnlyList<PullFacts>>([.. links.Select(l => new PullFacts(l, PullRequestState.Open, Mergeable.Mergeable, "main", head, Maybe<string>.None))]);

    // CI news (Deskbar task 4c8b43d7): GitHub's webhook, through the relay, says a run finished.
    static CiNews News(string repository) =>
        new(repository, "run", "CI", "feat/x", "abc", "failure", "https://github.com/x/runs/1", [1]);

    [Fact]
    public void NewsForAWatchedRepositoryLooksWithinSeconds()
    {
        using var poll = new Poll { Answer = links => Open(links, "h1") };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Single(poll.Repositories);

        // A burst of three runs finishing together, named in GitHub's own case: one look, a few seconds later.
        Enumerable.Range(0, 3).ToList().ForEach(_ => poll.Watcher.Heard(News("AppifySheets/Deskbar")));
        poll.Clock.AdvanceBy(RepoWatchPoll.Settle.Ticks + 1);

        Assert.Equal(2, poll.Repositories.Count);
    }

    [Fact]
    public void NewsForAnotherRepositoryAsksNothing()
    {
        using var poll = new Poll { Answer = links => Open(links, "h1") };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        poll.Watcher.Heard(News("AppifySheets/personalized-health"));
        poll.Clock.AdvanceBy(RepoWatchPoll.Settle.Ticks * 2);

        Assert.Single(poll.Repositories);
    }

    [Fact]
    public void PollLooksEachInFlightRepositoryOnce()
    {
        using var poll = new Poll { Answer = links => Open(links, "h1") };

        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal(["appifysheets/deskbar:1"], poll.Repositories);
        Assert.True(poll.Tasks.IsWatched(poll.Tasks.Board.Tasks.Single()));

        // The next minute asks again, once; the base did not move, so nothing is nudged.
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);
        Assert.Equal(2, poll.Repositories.Count);
        Assert.Empty(poll.Nudges);
    }

    [Fact]
    public void NothingInFlightAsksNothing()
    {
        using var poll = new Poll(withTask: false);

        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks * 3);

        Assert.Empty(poll.Repositories);
    }

    // Review Focus 2: a failed look records nothing, so the repository is never counted as watched.
    [Fact]
    public void FailedLookChangesNothing()
    {
        using var poll = new Poll();

        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks * 2);

        Assert.NotEmpty(poll.Repositories);
        Assert.Empty(poll.Tasks.Watch.LastSuccess);
        Assert.False(poll.Tasks.IsWatched(poll.Tasks.Board.Tasks.Single()));
        Assert.Empty(poll.Nudges);
    }

    // Deskbar task cf33474c: a base move alone nudges nobody, a conflict that starts between polls does.
    [Fact]
    public void ConflictBetweenPollsNudgesTheTaskAndABaseMoveDoesNot()
    {
        var head = "h1";
        var mergeable = Mergeable.Mergeable;
        using var poll = new Poll
        {
            Answer = links => Result.Success<IReadOnlyList<PullFacts>>([.. links.Select(l => new PullFacts(l, PullRequestState.Open, mergeable, "main", head, Maybe<string>.None))]),
        };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        head = "h2";
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);
        Assert.Empty(poll.Nudges);

        mergeable = Mergeable.Conflicting;
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);
        // Deskbar-reports #124: one look at a block is not enough, the next poll must see it too.
        Assert.Empty(poll.Nudges);
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);

        Assert.Single(poll.Nudges);
        Assert.Contains("conflicts with main", poll.Nudges[0].Text);
    }

    // Review finding on task c8e6967d: a follow nudge must not reach a task that turned Done meanwhile; its follow ends
    // silently and no further look is made at its runs.
    [Fact]
    public void FollowOfADoneTaskEndsWithoutANudge()
    {
        var merged = false;
        using var poll = new Poll
        {
            Answer = links => merged
                ? Result.Success<IReadOnlyList<PullFacts>>([new PullFacts(Pr1, PullRequestState.Merged, Mergeable.Unknown, "main", "h2", Maybe.From("merge1"))])
                : Open(links, "h1"),
            RunAnswer = Result.Success<IReadOnlyList<RunFacts>>([new RunFacts("Release", "https://x/1", false, "")]),
        };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        merged = true;
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);
        Assert.Single(poll.Tasks.Watch.Following);
        var nudgesBefore = poll.Nudges.Count;
        var runLooks = poll.Runs.Count;

        Assert.True(poll.Tasks.SetStatus(poll.Tasks.Board.Tasks.Single().Id, TaskStatus.Done).IsSuccess);
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);

        Assert.Empty(poll.Tasks.Watch.Following);
        Assert.Equal(nudgesBefore, poll.Nudges.Count);
        Assert.Equal(runLooks, poll.Runs.Count);
    }

    // Review finding on task c8e6967d: a runs look that keeps failing still gives the follow up after three hours.
    [Fact]
    public void FollowWhoseRunLookKeepsFailingGivesUpAfterThreeHours()
    {
        var merged = false;
        using var poll = new Poll
        {
            Answer = links => merged
                ? Result.Success<IReadOnlyList<PullFacts>>([new PullFacts(Pr1, PullRequestState.Merged, Mergeable.Unknown, "main", "h2", Maybe.From("merge1"))])
                : Open(links, "h1"),
        };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        merged = true;
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);
        Assert.Single(poll.Tasks.Watch.Following);

        poll.Clock.AdvanceBy(TimeSpan.FromHours(3).Ticks + RepoWatchPoll.Every.Ticks);

        Assert.Empty(poll.Tasks.Watch.Following);
        Assert.Contains("after 3 hours", poll.Nudges[^1].Text);
    }

    // Task 425d78cb review: a follow taken back from follows.json after Deskbar was off for longer than the limit ends with
    // "check them yourself" before any look, never with the day-old news that its runs finished.
    [Fact]
    public void ARestoredFollowPastTheLimitGivesUpWithoutLooking()
    {
        using var poll = new Poll
        {
            Answer = links => Open(links, "h1"),
            RunAnswer = Result.Success<IReadOnlyList<RunFacts>>([new RunFacts("Release", "https://x/1", true, "success")]),
        };
        var taskId = poll.Tasks.Board.Tasks.Single().Id;
        poll.Tasks.RestoreFollows([new FollowedMerge(taskId, Pr1, "merge1", poll.Clock.Now - TimeSpan.FromHours(4)) { Base = "main" }]);

        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Empty(poll.Tasks.Watch.Following);
        Assert.Empty(poll.Runs);
        Assert.Contains("after 3 hours", Assert.Single(poll.Nudges).Text);
    }

    // Review finding on task c8e6967d: a poll that throws for one repository must not skip the rest of the tick.
    [Fact]
    public void ARepositoryWhoseApplyThrowsDoesNotSkipTheOthers()
    {
        var other = new PullRequestLink("AppifySheets", "Portal", 5);
        var traced = new List<string>();
        using var poll = new Poll(other: other);
        poll.Answer = links => links[0].Key == Pr1.Key
            // An open fact without its link makes RepoWatch.Poll throw while it applies this repository's answer; the look
            // itself (RepoWatch.NeedTakers) reads only merged ones.
            ? Result.Success<IReadOnlyList<PullFacts>>([new PullFacts(null!, PullRequestState.Open, Mergeable.Mergeable, "main", "h1", Maybe<string>.None)])
            : Open(links, "h1");
        poll.Watcher.Dispose();
        using var watcher = new RepoWatchPoll(poll.Tasks,
            (repository, links) => System.Threading.Tasks.Task.FromResult(poll.Answer(links)),
            (link, sha) => System.Threading.Tasks.Task.FromResult(poll.RunAnswer),
            poll.Clock, Scheduler.Immediate, trace: traced.Add);

        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.True(poll.Tasks.Watch.LastSuccess.ContainsKey("appifysheets/portal"));
        Assert.Contains(traced, line => line.Contains("appifysheets/deskbar") && line.Contains("threw"));
    }

    // Deskbar-reports #222: a saved red main whose commit is out of sight makes the poll read main's history, and the pass it
    // finds there ends the red main. Green again, the next minute asks for no history. One that cannot be read decides
    // nothing and does not count as a look, so the red main stays as it was and the next minute asks again.
    [Fact]
    public void ASavedRedMainOutOfSightReadsMainsHistoryUntilItIsRead()
    {
        var asked = new List<string>();
        var signedOut = true;
        var build = new MainCheck("build", "https://x/build", CheckState.Passed);
        using var poll = new Poll();
        poll.Answer = links => Open(links, "h1").Map(facts => (IReadOnlyList<PullFacts>)facts
            .Select(f => f with { Main = new MainFacts("main", "docs0001", []) { Recent = [new RecentCommit("docs0001", [])] } }).ToArray());
        poll.Watcher.Dispose();
        poll.Tasks.RestoreRedMains(new Dictionary<string, RedMain>
        {
            ["appifysheets/deskbar"] = new RedMain("main", "bad00001", ["build"], "https://x/red", Made) { Head = "bad00001" },
        });
        using var watcher = new RepoWatchPoll(poll.Tasks,
            (repository, links) => System.Threading.Tasks.Task.FromResult(poll.Answer(links)),
            (link, sha) => System.Threading.Tasks.Task.FromResult(poll.RunAnswer),
            poll.Clock, Scheduler.Immediate,
            lookHistory: link =>
            {
                asked.Add(link.Key);
                return System.Threading.Tasks.Task.FromResult(signedOut ? Result.Failure<IReadOnlyList<RecentCommit>>("gh is signed out") : Result.Success<IReadOnlyList<RecentCommit>>(
                    [new RecentCommit("docs0001", []), new RecentCommit("good0001", [build]), new RecentCommit("bad00001", [build with { State = CheckState.Failed }])]));
            });

        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Single(poll.Tasks.Watch.RedMains);
        Assert.False(poll.Tasks.Watch.LastSuccess.ContainsKey("appifysheets/deskbar"));
        Assert.Empty(poll.Nudges);
        signedOut = false;
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);
        Assert.Empty(poll.Tasks.Watch.RedMains);
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);

        Assert.Equal([Pr1.Key, Pr1.Key], asked);
    }

    [Fact]
    public void FollowedMergeRunsAreLooked()
    {
        var merged = false;
        using var poll = new Poll
        {
            Answer = links => merged
                ? Result.Success<IReadOnlyList<PullFacts>>([new PullFacts(Pr1, PullRequestState.Merged, Mergeable.Unknown, "main", "h2", Maybe.From("merge1"))])
                : Open(links, "h1"),
            RunAnswer = Result.Success<IReadOnlyList<RunFacts>>([new RunFacts("Release", "https://x/1", true, "success")]),
        };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        merged = true;
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);

        Assert.Equal([$"{Pr1.Key}@merge1"], poll.Runs);
        Assert.Equal(2, poll.Nudges.Count);
        Assert.Contains("merged", poll.Nudges[0].Text);
        Assert.Contains("finished", poll.Nudges[1].Text);
        Assert.Empty(poll.Tasks.Watch.Following);
        // Nothing was cancelled, so no second look (task 08bafb3c).
        Assert.Empty(poll.Later);
    }

    // Deskbar task 08bafb3c: a merge whose Release a newer merge cancelled is followed until the run that took over
    // finishes. The poll asks for the workflow's later runs on the pull request's base branch, by the cancelled run's event.
    [Fact]
    public void ACancelledRunIsFollowedToTheRunThatTookOver()
    {
        var merged = false;
        var pushed = Made.AddSeconds(-30);
        using var poll = new Poll
        {
            Answer = links => merged
                ? Result.Success<IReadOnlyList<PullFacts>>([new PullFacts(Pr1, PullRequestState.Merged, Mergeable.Unknown, "main", "h2", Maybe.From("merge1"))])
                : Open(links, "h1"),
            RunAnswer = Result.Success<IReadOnlyList<RunFacts>>(
                [new RunFacts("Release", "https://x/1", true, "cancelled") { CreatedAt = pushed, Event = "push" }]),
        };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        merged = true;
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);

        // The newer run has not finished yet: no nudge but the merge's, and the follow goes on.
        Assert.Equal([$"{Pr1.Key}@main:Release/push"], poll.Later);
        Assert.Single(poll.Nudges);
        Assert.Single(poll.Tasks.Watch.Following);

        poll.LaterAnswer = Result.Success<IReadOnlyList<RunFacts>>(
            [new RunFacts("Release", "https://x/2", true, "success") { CreatedAt = pushed.AddMinutes(1), Event = "push" }]);
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);

        Assert.Equal(2, poll.Nudges.Count);
        Assert.Contains("The Release run that took over carries this merge's commit and finished: success, https://x/2.", poll.Nudges[1].Text);
        Assert.Empty(poll.Tasks.Watch.Following);
    }

    // A failed look for the later runs fails the merge's look: traced, and the follow goes on toward its three hours.
    [Fact]
    public void AFailedLookForLaterRunsChangesNothing()
    {
        var merged = false;
        using var poll = new Poll
        {
            Answer = links => merged
                ? Result.Success<IReadOnlyList<PullFacts>>([new PullFacts(Pr1, PullRequestState.Merged, Mergeable.Unknown, "main", "h2", Maybe.From("merge1"))])
                : Open(links, "h1"),
            RunAnswer = Result.Success<IReadOnlyList<RunFacts>>([new RunFacts("Release", "https://x/1", true, "cancelled") { Event = "push" }]),
            LaterAnswer = Result.Failure<IReadOnlyList<RunFacts>>("gh is signed out"),
        };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        merged = true;
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);

        Assert.Single(poll.Nudges);
        Assert.Single(poll.Tasks.Watch.Following);
    }

    // Deskbar task a009b01f: looks that keep failing for five minutes tell the task's session, once, to watch its pull
    // request itself, and the bar's list names the repository; nothing is said before the five minutes.
    [Fact]
    public void LooksFailingForFiveMinutesTellTheSessionOnce()
    {
        using var poll = new Poll();
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks * 4);
        Assert.Empty(poll.Nudges);
        Assert.Empty(poll.Tasks.BlindWatch);

        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);
        var nudge = Assert.Single(poll.Nudges);
        Assert.Equal(poll.Tasks.Board.Tasks.Single().Id, nudge.TaskId);
        Assert.Contains("cannot read GitHub for appifysheets/deskbar", nudge.Text);
        Assert.Contains("gh is signed out", nudge.Text);
        Assert.Equal("appifysheets/deskbar", Assert.Single(poll.Tasks.BlindWatch).Repository);

        // An hour more of failed looks tells nobody again.
        poll.Clock.AdvanceBy(TimeSpan.FromHours(1).Ticks);
        Assert.Single(poll.Nudges);
    }

    // Deskbar task a009b01f: the first look that works again tells the session the watch is back, and the bar's line goes.
    [Fact]
    public void TheLookThatWorksAgainSaysTheWatchIsBack()
    {
        var failing = true;
        using var poll = new Poll
        {
            Answer = links => failing ? Result.Failure<IReadOnlyList<PullFacts>>("gh timed out") : Open(links, "h1"),
        };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks + RepoWatchPoll.Every.Ticks * 6);
        Assert.Single(poll.Nudges);

        failing = false;
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);

        Assert.Equal(2, poll.Nudges.Count);
        Assert.Contains("again", poll.Nudges[1].Text);
        Assert.Empty(poll.Tasks.BlindWatch);
        Assert.Empty(poll.Tasks.Watch.FailingSince);
        Assert.Empty(poll.Tasks.Watch.BlindTold);
        Assert.True(poll.Tasks.IsWatched(poll.Tasks.Board.Tasks.Single()));
    }

    // Deskbar task a009b01f: a failed look or two between good ones is common and tells nobody, and a good look starts the
    // count afresh, so short failures spread over an hour never add up to a blind spell.
    [Fact]
    public void ShortFailuresBetweenGoodLooksTellNobody()
    {
        var minute = 0;
        using var poll = new Poll
        {
            // Every third look works.
            Answer = links => minute++ % 3 == 0 ? Open(links, "h1") : Result.Failure<IReadOnlyList<PullFacts>>("gh timed out"),
        };

        poll.Clock.AdvanceBy(TimeSpan.FromHours(1).Ticks);

        Assert.Empty(poll.Nudges);
        Assert.Empty(poll.Tasks.BlindWatch);
    }

    // Deskbar task a009b01f: a task that opens a pull request in a repository already blind is told on the next failed look.
    [Fact]
    public void APullRequestOpenedDuringABlindSpellIsToldToo()
    {
        using var poll = new Poll();
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks + RepoWatchPoll.Every.Ticks * 6);
        Assert.Single(poll.Nudges);

        Assert.True(poll.Tasks.Create("Later", Maybe<Guid>.None, new TaskSession("s3", @"C:\z", Made, Maybe<DateTimeOffset>.None)) is { IsSuccess: true });
        var later = poll.Tasks.Board.Tasks.Single(t => t.Title == "Later");
        Assert.True(poll.Tasks.AddPullRequest(later.Id, new PullRequestLink("AppifySheets", "Deskbar", 2)).IsSuccess);
        poll.Clock.AdvanceBy(RepoWatchPoll.Every.Ticks);

        Assert.Equal(2, poll.Nudges.Count);
        Assert.Equal(later.Id, poll.Nudges[1].TaskId);
    }

    // Review finding on task a009b01f: a failure after a long gap with no looks (the PC slept, the watch was off) starts a
    // new run, so it does not count from the run before the gap and tell the session at once.
    [Fact]
    public void AFailureAfterAGapStartsANewRun()
    {
        using var poll = new Poll { Answer = links => Result.Failure<IReadOnlyList<PullFacts>>("gh timed out") };
        // One failed look, then the watch makes no look for an hour.
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        var state = poll.Tasks.Watch;
        Assert.Single(state.FailingSince);
        var later = poll.Clock.Now + TimeSpan.FromHours(1);

        var step = RepoWatch.Failed(state, poll.Tasks.Board, "AppifySheets/Deskbar", "gh timed out", later);

        Assert.Empty(step.Nudges);
        Assert.Equal(later, step.State.FailingSince["appifysheets/deskbar"]);
        Assert.Empty(RepoWatch.Blind(state, poll.Tasks.Board, later));
    }
}
