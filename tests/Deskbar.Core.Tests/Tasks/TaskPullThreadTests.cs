using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// PR comment watch, task 3 (docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "Rules"): a task's own pull
// request becomes a watched thread on the task (side Author), so comments others write on it reach the task's session.
// Pull requests recorded before this version are seeded at start, and their first look only learns where the comments
// stand. A deploy pull request is never one. The pure rules are TaskIssuesTests'.
public sealed class TaskPullThreadTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    static readonly PullRequestLink Pr7 = new("o", "r", 7);

    static readonly IssueLink Thread7 = new("o", "r", 7, IssueKind.PullRequest);

    static TaskSession Session(string id) => new(id, @"C:\r", Now, Maybe<DateTimeOffset>.None);

    sealed class MemoryTaskStore(TaskBoard board) : ITaskStore
    {
        public Result<TaskBoard> Load() => board;

        public Result Save(TaskBoard saved) => Result.Success();
    }

    static (TaskBoard Board, Guid Id) Made()
    {
        var made = TaskBoard.Empty.Create("Own work", Maybe<Guid>.None, Session("s1"), Now.AddHours(-1), Guid.NewGuid()).Value;
        return (made.Board, made.Task.Id);
    }

    // A member's comment, after the given moment.
    static IssueComment Member(long id, DateTimeOffset at, string body = "Why the second lock?") =>
        new(id, "q", body, $"https://github.com/o/r/pull/7#issuecomment-{id}", at, "MEMBER");

    [Fact]
    public void Opening_a_pull_request_watches_its_comments()
    {
        var (board, id) = Made();

        var once = board.AddPullRequest(id, Pr7, Now).Value;
        var twice = once.AddPullRequest(id, new PullRequestLink("O", "R", 7), Now.AddMinutes(1)).Value;

        var thread = Assert.Single(twice.Tasks.Single().Issues);
        Assert.Equal(new TaskIssue(Thread7, IssueSide.Author, null, false, Now), thread);
        Assert.Equal("https://github.com/o/r/pull/7", thread.Link.Url);
    }

    // A pull request the task already follows in another role (asked on it) keeps that role.
    [Fact]
    public void A_pull_request_already_followed_keeps_its_thread()
    {
        var (board, id) = Made();

        var asked = board.AddIssue(id, Thread7, IssueSide.Asked, Now).Value.AddPullRequest(id, Pr7, Now).Value;

        Assert.Equal(IssueSide.Asked, Assert.Single(asked.Tasks.Single().Issues).Side);
    }

    // The new sides start like a picked-up issue: from now on, by time, nothing before.
    [Fact]
    public void Author_and_asked_threads_start_now()
    {
        var (board, id) = Made();

        var added = board.AddIssue(id, Thread7, IssueSide.Asked, Now).Value
            .AddIssue(id, new IssueLink("o", "r", 8, IssueKind.PullRequest), IssueSide.Author, Now).Value;

        Assert.All(added.Tasks.Single().Issues, i =>
        {
            Assert.Null(i.LastComment);
            Assert.Equal(Now, i.Since);
        });
    }

    // A deploy pull request is never watched for comments: added as one it brings no thread, and one moved over from
    // the task's own work leaves its thread behind.
    [Fact]
    public void A_deploy_pull_request_has_no_thread()
    {
        var (board, id) = Made();

        Assert.Empty(board.AddDeployPullRequest(id, Pr7, Now).Value.Tasks.Single().Issues);
        Assert.Empty(board.AddPullRequest(id, Pr7, Now).Value.AddDeployPullRequest(id, Pr7, Now).Value.Tasks.Single().Issues);
        // An asked thread on it stays: the session asked there, and a question is not the deploy step.
        Assert.Single(board.AddIssue(id, Thread7, IssueSide.Asked, Now).Value.AddDeployPullRequest(id, Pr7, Now).Value.Tasks.Single().Issues);
    }

    // Review Focus 2: pull requests recorded before this version are seeded once at start, unlooked at, so the first
    // look learns where their comments stand and wakes nobody with what was said long ago. Done and closed tasks are
    // not watched, so they get none.
    [Fact]
    public void Pre_existing_pull_requests_are_seeded()
    {
        var open = TaskBoard.Empty.Create("Open", Maybe<Guid>.None, Session("s1"), Now.AddDays(-2), Guid.NewGuid()).Value;
        var done = open.Board.Create("Done", Maybe<Guid>.None, Session("s2"), Now.AddDays(-2), Guid.NewGuid()).Value;
        var closed = done.Board.Create("Closed", Maybe<Guid>.None, Session("s3"), Now.AddDays(-2), Guid.NewGuid()).Value;
        // The board as an older version saved it: pull requests, no threads.
        var old = new TaskBoard(closed.Board.Tasks.Select(t => t with { PullRequests = [Pr7] }).ToArray())
            .SetStatus(done.Task.Id, TaskStatus.Done, Now.AddDays(-1)).Value
            .Close(closed.Task.Id, Now.AddDays(-1), stoppingClaude: true, anyway: true).Value;
        var tasks = new TaskService(new MemoryTaskStore(old), () => Now);
        Assert.True(tasks.Load().IsSuccess);
        var nudges = new List<WatchNudge>();
        using var _ = tasks.WatchNudges.Subscribe(nudges.Add);

        tasks.SeedOwnPullThreads();

        IReadOnlyList<TaskIssue> Threads(Guid id) => tasks.Board.Tasks.Single(t => t.Id == id).Issues;
        Assert.Equal(new TaskIssue(Thread7, IssueSide.Author, null, false, null), Assert.Single(Threads(open.Task.Id)));
        Assert.Empty(Threads(done.Task.Id));
        Assert.Empty(Threads(closed.Task.Id));
        var lines = tasks.Board.Tasks.Single(t => t.Id == open.Task.Id).Comments.Count;

        tasks.IssueLooked(open.Task.Id, Thread7,
            new IssueFacts(false, "", [Member(1, Now.AddDays(-2)), Member(2, Now.AddDays(-1)), Member(3, Now.AddHours(-1))]), "p");

        Assert.Equal(lines, tasks.Board.Tasks.Single(t => t.Id == open.Task.Id).Comments.Count);
        Assert.Empty(nudges);
        Assert.Equal(3, Assert.Single(Threads(open.Task.Id)).LastComment);
        // Seeding again changes nothing.
        var before = tasks.Board;
        tasks.SeedOwnPullThreads();
        Assert.Same(before, tasks.Board);
    }

    // An asked thread's reply may come after its session ended, so its nudge asks for a new start (read by task 5); a
    // task's own pull request's does not.
    [Fact]
    public void Nudge_starts_new_only_for_asked_threads()
    {
        var tasks = new TaskService(new MemoryTaskStore(TaskBoard.Empty), () => Now);
        Assert.True(tasks.Load().IsSuccess);
        var asking = tasks.Create("Asking", Maybe<Guid>.None, Session("s1")).Value.Id;
        var owning = tasks.Create("Owning", Maybe<Guid>.None, Session("s2")).Value.Id;
        Assert.True(tasks.AddIssue(asking, Thread7, IssueSide.Asked).IsSuccess);
        Assert.True(tasks.AddPullRequest(owning, Pr7).IsSuccess);
        var nudges = new List<WatchNudge>();
        using var _ = tasks.WatchNudges.Subscribe(nudges.Add);
        var facts = new IssueFacts(false, "", [Member(1, Now.AddMinutes(1))]);

        tasks.IssueLooked(asking, Thread7, facts, "p");
        tasks.IssueLooked(owning, Thread7, facts, "p");

        Assert.Equal([true, false], nudges.Select(n => n.StartsNew));
        Assert.Equal([asking, owning], nudges.Select(n => n.TaskId));
    }

    // Whole-branch review, Important 3: only a reply starts a session. News that tells only a state change ("was
    // merged", "was closed", "was reopened") is heard when the session next runs, and starts nothing on its own; a
    // reply on the same thread still does, on a Done task too (spec "The flow" step 7).
    [Fact]
    public void State_only_news_starts_no_session()
    {
        var tasks = new TaskService(new MemoryTaskStore(TaskBoard.Empty), () => Now);
        Assert.True(tasks.Load().IsSuccess);
        var asking = tasks.Create("Asking", Maybe<Guid>.None, Session("s1")).Value.Id;
        Assert.True(tasks.AddIssue(asking, Thread7, IssueSide.Asked).IsSuccess);
        var nudges = new List<WatchNudge>();
        using var _ = tasks.WatchNudges.Subscribe(nudges.Add);

        // The first look only learns where the thread stands (Ruling 5): nothing told.
        tasks.IssueLooked(asking, Thread7, new IssueFacts(false, "", []), "p");
        // Merged, no comment: told, but no start.
        tasks.IssueLooked(asking, Thread7, new IssueFacts(true, "", [], Merged: true), "p");
        // Reopened, no comment: told, but no start.
        tasks.IssueLooked(asking, Thread7, new IssueFacts(false, "", []), "p");
        // A reply on a Done task: told and started.
        Assert.True(tasks.SetStatus(asking, TaskStatus.Done).IsSuccess);
        tasks.IssueLooked(asking, Thread7, new IssueFacts(false, "", [Member(1, Now.AddMinutes(1))]), "p");

        Assert.Equal([false, false, true], nudges.Select(n => n.StartsNew));
    }
}
