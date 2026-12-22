using System.Reactive.Concurrency;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The clock of the issue watch (IssueWatchPoll): which threads it asks about, when, and that a failed look changes
// nothing. The rules are TaskIssuesTests'. The PR comment watch (docs/superpowers/specs/2026-12-09-pr-comment-watch-
// design.md, "How long, and how often") made it ask each repository once a tick which threads changed, and look only at
// those after the first tick.
public sealed class IssueWatchPollTests
{
    static readonly DateTimeOffset Made = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
    static readonly IssueLink Issue3 = new("octo-org", "briefs", 3);
    static readonly IssueLink Issue7 = new("octo-org", "briefs", 7);
    static readonly IssueLink Pull5 = new("octo-org", "shop", 5, IssueKind.PullRequest);
    static readonly PullRequestLink OwnPull9 = new("octo-org", "shop", 9);
    static readonly TimeSpan Tick = IssueWatchPoll.Every;

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    sealed class Poll : IDisposable
    {
        public TestScheduler Clock { get; } = new();
        public List<string> Looks { get; } = [];
        public int LoginCalls { get; private set; }
        public Result<IssueFacts> Answer { get; set; } = Result.Failure<IssueFacts>("gh is signed out");
        public Result<string> Login { get; set; } = "jane";
        public bool Enabled { get; set; } = true;
        // What the fake `changed` answers (the numbers that moved), and every call it got: "owner/repo" and the since.
        public Result<IReadOnlyList<int>> Changes { get; set; } = Result.Success<IReadOnlyList<int>>([]);
        public List<(string Repository, DateTimeOffset Since)> ChangedCalls { get; } = [];
        public List<WatchNudge> Nudges { get; } = [];
        public List<string> Traces { get; } = [];
        public TaskService Tasks { get; }
        public Guid TaskId { get; }
        public IssueWatchPoll Watcher { get; }

        // One task with issue octo-org/briefs#3 filed on it; `arrange` adds more to the board (the task's id given).
        public Poll(bool closedIssue = false, bool closedTask = false, Func<TaskBoard, Guid, TaskBoard>? arrange = null, bool anotherPcIsMain = false)
        {
            Clock.AdvanceTo(Made.UtcTicks);
            var made = TaskBoard.Empty.Create("Shop task", Maybe<Guid>.None, new TaskSession("s1", @"C:\briefs", Made, Maybe<DateTimeOffset>.None), Made, Guid.NewGuid()).Value;
            TaskId = made.Task.Id;
            var board = made.Board.AddIssue(TaskId, Issue3, IssueSide.Filed, Made).Value;
            if (closedIssue) board = board.RememberIssue(TaskId, new TaskIssue(Issue3, IssueSide.Filed, 0, true)).Value;
            if (closedTask) board = board.Close(TaskId, Made, stoppingClaude: true, anyway: true).Value;
            if (arrange != null) board = arrange(board, TaskId);
            Tasks = new TaskService(new MemoryStore { Stored = board }, () => Clock.Now);
            Tasks.Load();
            Tasks.WatchNudges.Subscribe(Nudges.Add);
            Watcher = new IssueWatchPoll(Tasks,
                link =>
                {
                    Looks.Add(link.Key);
                    return System.Threading.Tasks.Task.FromResult(Answer);
                },
                (owner, repo, since) =>
                {
                    ChangedCalls.Add(($"{owner}/{repo}", since));
                    return System.Threading.Tasks.Task.FromResult(Changes);
                },
                () =>
                {
                    LoginCalls++;
                    return System.Threading.Tasks.Task.FromResult(Login);
                },
                Clock, Scheduler.Immediate, trace: Traces.Add, enabled: () => Enabled, anotherPcIsMain: () => anotherPcIsMain);
        }

        // The first tick runs at once; this lets it (and anything it scheduled) happen.
        public void First() => Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        public void Next() => Clock.AdvanceBy(Tick.Ticks);

        public void Dispose() => Watcher.Dispose();
    }

    static Result<IReadOnlyList<int>> Numbers(params int[] numbers) => Result.Success<IReadOnlyList<int>>(numbers);

    // A tick's start as the poll reads it: the TestScheduler runs work scheduled for "now" one tick (100 ns) later, so
    // the first tick starts a hair after Made. Within a second is the tick meant; a minute off would be the wrong one.
    static void AssertAbout(DateTimeOffset expected, DateTimeOffset actual) =>
        Assert.InRange(actual, expected, expected + TimeSpan.FromSeconds(1));

    static IssueFacts Said(params IssueComment[] comments) => new(false, "", comments);

    static IssueComment Executor(long id, string text) => new(id, "jane", TaskIssues.ExecutorMarker + "\n" + text, $"https://github.com/octo-org/briefs/issues/3#issuecomment-{id}", null, "MEMBER");

    [Fact]
    public void It_looks_at_once_and_then_every_minute_while_the_thread_changes()
    {
        using var poll = new Poll { Answer = Said(), Changes = Numbers(3) };
        poll.First();
        Assert.Equal(["octo-org/briefs#3"], poll.Looks);
        poll.Next();
        Assert.Equal(2, poll.Looks.Count);
    }

    [Fact]
    public void A_new_comment_from_the_other_side_wakes_the_session_once()
    {
        using var poll = new Poll { Answer = Said(Executor(9, "Which shop?")), Changes = Numbers(3) };
        poll.First();
        poll.Next();
        Assert.Contains("Which shop?", Assert.Single(poll.Nudges).Text);
    }

    [Fact]
    public void The_login_is_asked_once_and_again_only_after_a_failure()
    {
        using var poll = new Poll { Answer = Said(), Login = Result.Failure<string>("offline"), Changes = Numbers(3) };
        poll.First();
        Assert.Empty(poll.Looks);
        poll.Login = "jane";
        poll.Next();
        poll.Next();
        Assert.Equal(2, poll.Looks.Count);
        Assert.Equal(2, poll.LoginCalls);
    }

    // The first tick after start knows nothing of what changed while Deskbar was not running, so it looks at every
    // watched thread, and asks no repository what changed (there is no "since" yet). Later ticks look only at news.
    [Fact]
    public void First_tick_looks_at_every_thread_once()
    {
        using var poll = new Poll(arrange: (board, id) => board.AddIssue(id, Issue7, IssueSide.Picked, Made).Value
            .AddIssue(id, Pull5, IssueSide.Asked, Made).Value) { Answer = Said() };
        poll.First();
        Assert.Equal(["octo-org/briefs#3", "octo-org/briefs#7", "octo-org/shop#5"], poll.Looks.Order());
        Assert.Empty(poll.ChangedCalls);
        poll.Next();
        Assert.Equal(3, poll.Looks.Count);
    }

    [Fact]
    public void Later_tick_looks_only_at_changed_threads()
    {
        using var poll = new Poll(arrange: (board, id) => board.AddIssue(id, Issue7, IssueSide.Picked, Made).Value) { Answer = Said(), Changes = Numbers(7) };
        poll.First();
        poll.Looks.Clear();
        poll.Next();
        Assert.Equal(["octo-org/briefs#7"], poll.Looks);
        // Since the first tick's start (Made), less two minutes for the clocks of this machine and GitHub to differ.
        var call = Assert.Single(poll.ChangedCalls);
        Assert.Equal("octo-org/briefs", call.Repository);
        AssertAbout(Made - TimeSpan.FromMinutes(2), call.Since);
    }

    [Fact]
    public void One_changed_call_per_repository()
    {
        using var poll = new Poll(arrange: (board, id) => board.AddIssue(id, Issue7, IssueSide.Picked, Made).Value
            .AddIssue(id, Pull5, IssueSide.Asked, Made).Value) { Answer = Said() };
        poll.First();
        poll.Next();
        Assert.Equal(["octo-org/briefs", "octo-org/shop"], poll.ChangedCalls.Select(c => c.Repository).Order());
        poll.Next();
        Assert.Equal(4, poll.ChangedCalls.Count);
        // The second good tick asks from its own start: the first tick's start plus a minute.
        Assert.All(poll.ChangedCalls.Skip(2), c => AssertAbout(Made + Tick - TimeSpan.FromMinutes(2), c.Since));
    }

    // Review focus 5: a failed "what changed" looks at nothing in that repository, and the next good tick asks from the
    // same old since, so whatever changed meanwhile is still in its answer.
    [Fact]
    public void Failed_repository_look_rechecks_all_later()
    {
        using var poll = new Poll { Answer = Said(), Changes = Result.Failure<IReadOnlyList<int>>("offline") };
        poll.First();
        poll.Next();
        Assert.Single(poll.Looks);
        poll.Changes = Numbers(3);
        poll.Next();
        Assert.Equal(2, poll.Looks.Count);
        AssertAbout(Made - TimeSpan.FromMinutes(2), poll.ChangedCalls.Last().Since);
    }

    // A task's own pull request is watched only while the task is not Done; one it asked on still is.
    [Fact]
    public void Done_task_own_pull_request_is_not_watched()
    {
        using var poll = new Poll(arrange: (board, id) => board.AddPullRequest(id, OwnPull9, Made).Value
            .AddIssue(id, Pull5, IssueSide.Asked, Made).Value
            .SetStatus(id, TaskStatus.Done, Made).Value) { Answer = Said(), Changes = Numbers(3, 5, 9) };
        poll.First();
        poll.Next();
        Assert.DoesNotContain("octo-org/shop#9", poll.Looks);
        Assert.Contains("octo-org/shop#5", poll.Looks);
    }

    // Whole-branch review, Minor 2: a task's own pull request that closed stays on the watch list while its task is open
    // and not Done, so one closed and then reopened is heard again. With the per-repository question it costs a look only
    // on a tick where GitHub names it as changed; a quiet closed pull request is never looked at.
    [Fact]
    public void A_closed_own_pull_request_is_looked_at_when_it_changes()
    {
        var own = new IssueLink(OwnPull9.Owner, OwnPull9.Repo, OwnPull9.Number, IssueKind.PullRequest);
        using var poll = new Poll(arrange: (board, id) => board.AddPullRequest(id, OwnPull9, Made).Value
            .RememberIssue(id, new TaskIssue(own, IssueSide.Author, 0, true)).Value) { Answer = Said() };
        poll.First();
        poll.Looks.Clear();
        // Nothing changed: no look.
        poll.Next();
        Assert.DoesNotContain("octo-org/shop#9", poll.Looks);
        // GitHub names it (reopened, or a comment on it): looked at.
        poll.Changes = Numbers(9);
        poll.Next();
        Assert.Contains("octo-org/shop#9", poll.Looks);
    }

    // Reopened and then commented on, the own pull request's reply reaches the session (no reopen line of its own: an
    // own pull request tells neither its close nor a reopen, TaskIssues.Step).
    [Fact]
    public void A_reopened_own_pull_request_hears_its_comments()
    {
        var own = new IssueLink(OwnPull9.Owner, OwnPull9.Repo, OwnPull9.Number, IssueKind.PullRequest);
        using var poll = new Poll(arrange: (board, id) => board.AddPullRequest(id, OwnPull9, Made).Value
            .RememberIssue(id, new TaskIssue(own, IssueSide.Author, 0, true)).Value) { Answer = Said(), Changes = Numbers(9) };
        poll.First();
        poll.Answer = Said(new IssueComment(11, "q", "Why the second lock?", "https://github.com/octo-org/shop/pull/9#issuecomment-11", Made, "MEMBER"));
        poll.Next();
        Assert.Contains("Why the second lock?", Assert.Single(poll.Nudges).Text);
    }

    // A Done task's own pull requests are not seeded at start; reopened, the next tick seeds its thread (no restart
    // needed) and looks at it once although GitHub says nothing changed, so the thread learns where its comments stand
    // before the next comment, which would otherwise only seed it and wake nobody.
    [Fact]
    public void A_reopened_task_gets_its_own_pull_request_watched_again()
    {
        using var poll = new Poll(arrange: (board, id) =>
        {
            var done = board.AddPullRequest(id, OwnPull9, Made).Value.SetStatus(id, TaskStatus.Done, Made).Value;
            return new TaskBoard([.. done.Tasks.Select(t => t with { Issues = t.Issues.Where(i => i.Side != IssueSide.Author).ToArray() })]);
        }) { Answer = Said() };
        poll.First();
        Assert.DoesNotContain("octo-org/shop#9", poll.Looks);
        Assert.True(poll.Tasks.SetStatus(poll.TaskId, TaskStatus.InProgress).IsSuccess);
        poll.Next();
        Assert.Contains("octo-org/shop#9", poll.Looks);
        Assert.Contains(poll.Tasks.Board.Tasks.Single().Issues, i => i.Side == IssueSide.Author && i.LastComment != null);
    }

    // A failed look at one thread is retried on the next tick although GitHub says nothing changed in it: until a look
    // succeeds the thread does not know where its comments stand.
    [Fact]
    public void A_failed_thread_look_is_tried_again_on_the_next_tick()
    {
        using var poll = new Poll();
        poll.First();
        poll.Answer = Said();
        poll.Next();
        Assert.Equal(2, poll.Looks.Count);
        poll.Next();
        Assert.Equal(2, poll.Looks.Count);
    }

    [Fact]
    public void A_failed_look_changes_nothing()
    {
        using var poll = new Poll();
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Single(poll.Looks);
        Assert.Empty(poll.Nudges);
        Assert.Equal(0, poll.Tasks.Board.Tasks.Single().Issues.Single().LastComment);
    }

    // Review finding 1: an issue's news reaches a task its session already marked Done (the other side asks for more
    // after the work was handed over), where the pull request watch's nudges stop.
    [Fact]
    public void An_issue_nudge_reaches_a_done_task()
    {
        using var poll = new Poll { Answer = Said(Executor(9, "Which shop?")) };
        poll.First();
        Assert.True(Assert.Single(poll.Nudges).ReachesDone);
    }

    // Task 4 review, fix round 1: a thread that already had a good look and then fails one has lost its change from
    // `changed` (the repository's since moved past it), so it is looked at again on the next tick whatever `changed`
    // says, and the comment that moved it is still told.
    [Fact]
    public void A_known_thread_whose_look_fails_is_looked_at_again_next_tick()
    {
        using var poll = new Poll { Answer = Said() };
        poll.First();
        poll.Answer = Result.Failure<IssueFacts>("offline");
        poll.Changes = Numbers(3);
        poll.Next();
        poll.Answer = Said(Executor(9, "Which shop?"));
        poll.Changes = Numbers();
        poll.Next();
        Assert.Equal(3, poll.Looks.Count);
        Assert.Contains("Which shop?", Assert.Single(poll.Nudges).Text);
    }

    // Review finding 3, now without a slower tick: a closed issue stays watched, and a reopen or a late comment moves its
    // updated_at like any other change, so it is looked at on the tick that hears of it and not otherwise.
    [Fact]
    public void A_closed_issue_is_looked_at_when_it_changes()
    {
        // GitHub still says closed (an open answer would be a reopen).
        using var poll = new Poll(closedIssue: true) { Answer = new IssueFacts(true, "completed", []) };
        poll.First();
        Assert.Single(poll.Looks);
        poll.Next();
        poll.Next();
        Assert.Single(poll.Looks);
        poll.Changes = Numbers(3);
        poll.Next();
        Assert.Equal(2, poll.Looks.Count);
    }

    [Fact]
    public void A_closed_tasks_open_thread_is_watched_and_a_new_comment_reopens_it()
    {
        using var poll = new Poll(closedTask: true) { Answer = Said() };
        poll.First();
        Assert.Equal(["octo-org/briefs#3"], poll.Looks);
        Assert.False(poll.Tasks.Board.Tasks.Single().IsOpen);
        poll.Changes = Numbers(3);
        poll.Answer = Said(Executor(11, "One more question."));
        poll.Next();
        Assert.True(poll.Tasks.Board.Tasks.Single().IsOpen);
        Assert.Single(poll.Nudges);
    }

    // Many closed tasks' threads after a start: a few per tick, after the open task's.
    [Fact]
    public void Closed_tasks_threads_join_a_few_at_a_time_after_the_open_tasks()
    {
        using var poll = new Poll(arrange: (board, _) => Enumerable.Range(100, IssueWatchPoll.ClosedPerTick + 2)
            .Aggregate(board, (b, n) => WithClosedTask(b, n, IssueSide.Filed))) { Answer = Said() };
        poll.First();
        Assert.Equal("octo-org/briefs#3", poll.Looks[0]);
        Assert.Equal(1 + IssueWatchPoll.ClosedPerTick, poll.Looks.Count);
        poll.Next();
        Assert.Equal(3 + IssueWatchPoll.ClosedPerTick, poll.Looks.Count);
        poll.Next();
        Assert.Equal(3 + IssueWatchPoll.ClosedPerTick, poll.Looks.Count);
    }

    [Fact]
    public void A_closed_tasks_failed_look_waits_before_the_next()
    {
        using var poll = new Poll(closedTask: true);
        poll.First();
        poll.Next();
        poll.Next();
        Assert.Single(poll.Looks);
        poll.Clock.AdvanceBy(IssueWatchPoll.ClosedRetry.Ticks);
        Assert.Equal(2, poll.Looks.Count);
    }

    // The main PC's inbox may take a picked-up thread again; a filed one is this PC's alone.
    [Fact]
    public void Another_main_pc_gets_the_closed_tasks_picked_up_threads()
    {
        using var poll = new Poll(closedTask: true, arrange: (board, _) => WithClosedTask(board, 100, IssueSide.Picked), anotherPcIsMain: true) { Answer = Said() };
        poll.First();
        Assert.Equal(["octo-org/briefs#3"], poll.Looks);
    }

    static TaskBoard WithClosedTask(TaskBoard board, int number, IssueSide side)
    {
        var made = board.AddNote($"Closed {number}", Maybe<Guid>.None, Made, Guid.NewGuid()).Value;
        return made.Board.AddIssue(made.Task.Id, new IssueLink("octo-org", "briefs", number), side, Made).Value.Close(made.Task.Id, Made).Value;
    }

    // Found closed on GitHub, the thread leaves the list: nothing more is asked about it.
    [Fact]
    public void A_closed_tasks_thread_is_let_go_once_it_closes()
    {
        using var poll = new Poll(closedTask: true) { Answer = Said() with { Closed = true, StateReason = "completed" } };
        poll.First();
        Assert.Single(poll.Looks);
        poll.Next();
        poll.Next();
        Assert.Single(poll.Looks);
        Assert.Empty(poll.ChangedCalls);
        Assert.Empty(poll.Nudges);
    }

    [Fact]
    public void A_closed_task_with_a_closed_thread_and_a_switched_off_watch_ask_nothing()
    {
        using (var closedTask = new Poll(closedIssue: true, closedTask: true) { Answer = Said() })
        {
            closedTask.First();
            closedTask.Next();
            Assert.Empty(closedTask.Looks);
            Assert.Empty(closedTask.ChangedCalls);
        }
        using var off = new Poll { Answer = Said(), Enabled = false };
        off.First();
        off.Next();
        Assert.Empty(off.Looks);
        Assert.Empty(off.ChangedCalls);
        Assert.Equal(0, off.LoginCalls);
    }
}
