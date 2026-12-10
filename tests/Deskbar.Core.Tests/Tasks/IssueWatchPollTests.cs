using System.Reactive.Concurrency;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The clock of the issue watch (IssueWatchPoll): which issues it asks about, when, and that a failed look changes
// nothing. The rules are TaskIssuesTests'.
public sealed class IssueWatchPollTests
{
    static readonly DateTimeOffset Made = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
    static readonly IssueLink Issue3 = new("octo-org", "briefs", 3);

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
        public List<WatchNudge> Nudges { get; } = [];
        public List<string> Traces { get; } = [];
        public TaskService Tasks { get; }
        public Guid TaskId { get; }
        public IssueWatchPoll Watcher { get; }

        public Poll(bool closedIssue = false, bool closedTask = false)
        {
            Clock.AdvanceTo(Made.UtcTicks);
            var made = TaskBoard.Empty.Create("Shop task", Maybe<Guid>.None, new TaskSession("s1", @"C:\briefs", Made, Maybe<DateTimeOffset>.None), Made, Guid.NewGuid()).Value;
            TaskId = made.Task.Id;
            var board = made.Board.AddIssue(TaskId, Issue3, IssueSide.Filed, Made).Value;
            if (closedIssue) board = board.RememberIssue(TaskId, new TaskIssue(Issue3, IssueSide.Filed, 0, true)).Value;
            if (closedTask) board = board.Close(TaskId, Made, stoppingClaude: true, anyway: true).Value;
            Tasks = new TaskService(new MemoryStore { Stored = board }, () => Clock.Now);
            Tasks.Load();
            Tasks.WatchNudges.Subscribe(Nudges.Add);
            Watcher = new IssueWatchPoll(Tasks,
                link =>
                {
                    Looks.Add(link.Key);
                    return System.Threading.Tasks.Task.FromResult(Answer);
                },
                () =>
                {
                    LoginCalls++;
                    return System.Threading.Tasks.Task.FromResult(Login);
                },
                Clock, Scheduler.Immediate, trace: Traces.Add, enabled: () => Enabled);
        }

        public void Dispose() => Watcher.Dispose();
    }

    static IssueFacts Said(params IssueComment[] comments) => new(false, "", comments);

    static IssueComment Executor(long id, string text) => new(id, "jane", TaskIssues.ExecutorMarker + "\n" + text, $"https://github.com/octo-org/briefs/issues/3#issuecomment-{id}", null, "MEMBER");

    [Fact]
    public void It_looks_at_once_and_then_every_minute()
    {
        using var poll = new Poll { Answer = Said() };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Equal(["octo-org/briefs#3"], poll.Looks);
        poll.Clock.AdvanceBy(IssueWatchPoll.Every.Ticks);
        Assert.Equal(2, poll.Looks.Count);
    }

    [Fact]
    public void A_new_comment_from_the_other_side_wakes_the_session_once()
    {
        using var poll = new Poll { Answer = Said(Executor(9, "Which shop?")) };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        poll.Clock.AdvanceBy(IssueWatchPoll.Every.Ticks);
        Assert.Contains("Which shop?", Assert.Single(poll.Nudges).Text);
    }

    [Fact]
    public void The_login_is_asked_once_and_again_only_after_a_failure()
    {
        using var poll = new Poll { Answer = Said(), Login = Result.Failure<string>("offline") };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Empty(poll.Looks);
        poll.Login = "jane";
        poll.Clock.AdvanceBy(IssueWatchPoll.Every.Ticks);
        poll.Clock.AdvanceBy(IssueWatchPoll.Every.Ticks);
        Assert.Equal(2, poll.Looks.Count);
        Assert.Equal(2, poll.LoginCalls);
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
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.True(Assert.Single(poll.Nudges).ReachesDone);
    }

    // Review finding 3: a closed issue is still asked about, every fifth minute, so a reopen or a late comment is heard.
    [Fact]
    public void A_closed_issue_is_asked_every_fifth_minute()
    {
        // GitHub still says closed (an open answer would be a reopen, asked about every minute from then on).
        using var poll = new Poll(closedIssue: true) { Answer = new IssueFacts(true, "completed", []) };
        poll.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Single(poll.Looks);
        poll.Clock.AdvanceBy(IssueWatchPoll.Every.Ticks * 4);
        Assert.Single(poll.Looks);
        poll.Clock.AdvanceBy(IssueWatchPoll.Every.Ticks);
        Assert.Equal(2, poll.Looks.Count);
    }

    [Fact]
    public void Closed_tasks_and_a_switched_off_watch_ask_nothing()
    {
        using (var closedTask = new Poll(closedTask: true) { Answer = Said() })
        {
            closedTask.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
            Assert.Empty(closedTask.Looks);
        }
        using var off = new Poll { Answer = Said(), Enabled = false };
        off.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Empty(off.Looks);
        Assert.Equal(0, off.LoginCalls);
    }
}
