using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// A CLOSED TASK COMES BACK WHEN ITS THREAD GOES ON (Deskbar task b33b9d9f; TaskBoard.FollowsAfterClose and
// TaskService.IssueLooked hold the rules). The user closes a task whose GitHub issue is still open; something new on the
// issue reopens that same task and wakes its session.
public sealed class ClosedTaskReawakensTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset ClosedAt = Start.AddHours(1);
    static readonly IssueLink Issue16 = new("octo-org", "backend-tasks", 16);
    static readonly IssueLink Pull7 = new("octo-org", "backend-tasks", 7, IssueKind.PullRequest);
    const string Me = "me-login";
    const string Colleague = "colleague-login";

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    static IssueComment Comment(long id, string login, string body, DateTimeOffset? at = null, bool bot = false) =>
        new(id, login, body, $"https://github.com/octo-org/backend-tasks/issues/16#issuecomment-{id}", at ?? ClosedAt.AddMinutes(30), bot ? "NONE" : "MEMBER", bot);

    static readonly IssueComment First = Comment(10, Colleague, "The endpoint fails for new accounts.", Start);

    static IssueFacts Open(params IssueComment[] comments) => new(false, "", [First, .. comments]);

    // A task with a session that ended, on a thread looked at once while the task was open, then closed by the user at
    // ClosedAt. `arrange` changes the board before the service loads it. The clock then stands an hour after the close.
    static (TaskService Service, Guid Id, List<WatchNudge> Nudges) Closed(IssueSide side = IssueSide.Picked, IssueLink? link = null,
        Func<TaskBoard, Guid, TaskBoard>? arrange = null, bool session = true, DateTimeOffset? now = null)
    {
        var id = Guid.NewGuid();
        var board = session
            ? TaskBoard.Empty.Create("Loan limit endpoint returns 500", Maybe<Guid>.None, new TaskSession("s1", @"C:\backend", Start, Start.AddMinutes(20)), Start, id).Value.Board
            : TaskBoard.Empty.AddNote("Loan limit endpoint returns 500", Maybe<Guid>.None, Start, id).Value.Board;
        var on = link ?? Issue16;
        board = board.AddIssue(id, on, side, Start).Value;
        board = board.RememberIssue(id, board.Tasks[0].Issues[0] with { LastComment = 10 }).Value;
        board = board.Close(id, ClosedAt, stoppingClaude: true, anyway: true).Value;
        var service = new TaskService(new MemoryStore { Stored = arrange?.Invoke(board, id) ?? board }, () => now ?? ClosedAt.AddHours(1));
        service.Load();
        var nudges = new List<WatchNudge>();
        service.WatchNudges.Subscribe(nudges.Add);
        return (service, id, nudges);
    }

    static TaskItem Task(TaskService service, Guid id) => service.Board.Tasks.Single(t => t.Id == id);

    [Theory]
    [InlineData(IssueSide.Picked)]
    [InlineData(IssueSide.Filed)]
    public void A_comment_after_the_close_reopens_the_task_and_wakes_its_session(IssueSide side)
    {
        var (service, id, nudges) = Closed(side);

        service.IssueLooked(id, Issue16, Open(Comment(11, Colleague, "It fails again since this morning.")), Me);

        var task = Task(service, id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.True(task.Assignee.IsClaude);
        Assert.Equal("colleague-login answered on backend-tasks issue #16; Claude picks it up next.", task.StatusLine);
        Assert.Contains(task.Comments, c => c.ByDeskbar && c.Markdown == TaskIssues.ReawakenedNote(Issue16));
        Assert.Contains(task.Comments, c => c.Markdown.Contains("It fails again since this morning."));
        var nudge = Assert.Single(nudges);
        Assert.True(nudge.StartsNew);
        Assert.StartsWith(TaskIssues.ReawakenedHint, nudge.Text);
        Assert.Contains("It fails again since this morning.", nudge.Text);

        // Told once: the same answer again changes nothing, and closing it again keeps it closed.
        service.IssueLooked(id, Issue16, Open(Comment(11, Colleague, "It fails again since this morning.")), Me);
        Assert.Single(nudges);
        Assert.True(service.Close(id, stoppingClaude: true).IsSuccess);
        service.IssueLooked(id, Issue16, Open(Comment(11, Colleague, "It fails again since this morning.")), Me);
        Assert.Equal(TaskStatus.Closed, Task(service, id).Status);
    }

    [Fact]
    public void A_task_without_a_session_to_wake_comes_back_to_the_users_backlog()
    {
        var (note, noteId, _) = Closed(session: false);
        note.IssueLooked(noteId, Issue16, Open(Comment(11, Colleague, "Still broken.")), Me);
        Assert.Equal(TaskStatus.Backlog, Task(note, noteId).Status);
        Assert.Equal("New on backend-tasks issue #16 after you closed this", Task(note, noteId).StatusLine);

        // The user ended its only session with End: nothing would pick the task up, so it does not say Claude will.
        var (ended, endedId, _) = Closed(arrange: (b, id) => b.EndedByUser(id, "s1", ClosedAt).Value);
        ended.IssueLooked(endedId, Issue16, Open(Comment(11, Colleague, "Still broken.")), Me);
        Assert.Equal(TaskStatus.Backlog, Task(ended, endedId).Status);
    }

    [Fact]
    public void An_issue_closed_on_GitHub_brings_nothing_back()
    {
        var (service, id, nudges) = Closed();

        service.IssueLooked(id, Issue16, Open(Comment(11, Colleague, "Works, closing.")) with { Closed = true, StateReason = "completed" }, Me);

        var task = Task(service, id);
        Assert.Equal(TaskStatus.Closed, task.Status);
        Assert.Empty(task.Comments);
        Assert.Empty(nudges);
        // Remembered as closed, so the watch lets the thread go.
        Assert.False(service.Board.FollowsAfterClose(task, task.Issues.Single()));
    }

    [Fact]
    public void Bots_and_a_last_word_of_ones_own_before_the_close_bring_nothing_back()
    {
        var (service, id, nudges) = Closed();
        IssueComment[] before =
        [
            Comment(11, "ci[bot]", "Build passed.", bot: true),
            Comment(12, Me, "Thanks, closing this on my side.", ClosedAt.AddMinutes(-1)),
        ];

        service.IssueLooked(id, Issue16, Open(before), Me);
        Assert.Equal(TaskStatus.Closed, Task(service, id).Status);
        Assert.Empty(nudges);

        // The user's own comment written after the close is new activity.
        service.IssueLooked(id, Issue16, Open([.. before, Comment(13, Me, "It is back, look again.")]), Me);
        Assert.Equal(TaskStatus.InProgress, Task(service, id).Status);
        Assert.Single(nudges);
    }

    [Fact]
    public void A_pull_request_marked_ready_after_the_close_reopens_the_task()
    {
        var (service, id, nudges) = Closed(link: Pull7, arrange: (b, id) =>
            b.RememberIssue(id, b.Tasks[0].Issues[0] with { Draft = true, Requested = false, Head = "aaa" }).Value);
        var draft = Open() with { PullRead = true, Draft = true, Head = "bbb", HeadBy = Colleague, Author = Colleague };

        // A push alone does not.
        service.IssueLooked(id, Pull7, draft, Me);
        Assert.Equal(TaskStatus.Closed, Task(service, id).Status);

        service.IssueLooked(id, Pull7, draft with { Draft = false }, Me);
        Assert.Equal(TaskStatus.InProgress, Task(service, id).Status);
        Assert.True(Assert.Single(nudges).StartsNew);
    }

    // An older build closed the task and stopped looking: what was written since is only learned, and what comes after counts.
    [Fact]
    public void A_task_closed_by_an_older_build_only_learns_where_its_thread_stands_first()
    {
        var (service, id, nudges) = Closed(arrange: (b, id) => b.RememberIssue(id, b.Tasks[0].Issues[0] with { HeardClosed = false }).Value, now: ClosedAt.AddDays(20));

        service.IssueLooked(id, Issue16, Open(Comment(11, Colleague, "Written weeks ago.")), Me);
        Assert.Equal(TaskStatus.Closed, Task(service, id).Status);
        Assert.Empty(nudges);

        service.IssueLooked(id, Issue16, Open(Comment(11, Colleague, "Written weeks ago."), Comment(12, Colleague, "Written today.", ClosedAt.AddDays(20))), Me);
        Assert.Equal(TaskStatus.InProgress, Task(service, id).Status);
        Assert.DoesNotContain("Written weeks ago.", Assert.Single(nudges).Text);
    }

    // A question asked while Deskbar was off for the very update that brought this is not lost.
    [Fact]
    public void A_comment_of_the_last_day_counts_on_that_first_look_too()
    {
        var (service, id, nudges) = Closed(arrange: (b, id) => b.RememberIssue(id, b.Tasks[0].Issues[0] with { HeardClosed = false }).Value);
        service.IssueLooked(id, Issue16, Open(Comment(11, Colleague, "Asked during the update.")), Me);
        Assert.Equal(TaskStatus.InProgress, Task(service, id).Status);
        Assert.Single(nudges);
    }

    // Closing a recurring task ends its schedule; a comment must not start it again.
    [Fact]
    public void A_recurring_task_stays_closed()
    {
        var (service, id, _) = Closed();
        var recurring = Task(service, id) with { Repeat = new TaskRepeat(TaskRepeats.Parse("daily 09:00").Value, "", @"C:\backend") };
        Assert.False(service.Board.FollowsAfterClose(recurring, recurring.Issues.Single()));
    }

    [Theory]
    [InlineData(IssueSide.Asked)]
    [InlineData(IssueSide.Author)]
    [InlineData(IssueSide.Briefing)]
    public void Threads_the_task_neither_picked_up_nor_filed_are_not_followed_after_a_close(IssueSide side)
    {
        var (service, id, _) = Closed(side, side == IssueSide.Author ? Pull7 : Issue16);
        Assert.False(service.Board.FollowsAfterClose(Task(service, id), Task(service, id).Issues.Single()));
    }

    // One comment brings back one task: not a closed one whose thread another task has taken over since.
    [Fact]
    public void Only_the_latest_task_on_the_thread_hears_it()
    {
        var second = Guid.NewGuid();
        var (service, id, _) = Closed(arrange: (b, _) => b.AddNote("Taken again", Maybe<Guid>.None, ClosedAt.AddMinutes(1), second).Value.Board
            .AddIssue(second, Issue16, IssueSide.Picked, ClosedAt.AddMinutes(1)).Value);
        Assert.False(service.Board.HearsAfterClose(Task(service, id), Issue16));

        Assert.True(service.Close(second).IsSuccess);
        Assert.False(service.Board.HearsAfterClose(Task(service, id), Issue16));
        Assert.True(service.Board.HearsAfterClose(Task(service, second), Issue16));
    }

    // The inbox leaves such a thread to its closed task instead of making a second one.
    [Fact]
    public void The_inbox_does_not_take_a_thread_its_closed_task_still_hears()
    {
        var (service, id, _) = Closed();
        var thread = new InboxThread(Issue16, "Loan limit", "", Colleague, "MEMBER", ClosedAt.AddMinutes(30), Intake: false);

        Assert.IsType<InboxStep.Skip>(InboxRules.Decide(thread, service.Board, new HashSet<string>()));

        var older = service.Board.RememberIssue(id, Task(service, id).Issues.Single() with { HeardClosed = false }).Value;
        Assert.IsType<InboxStep.TakeAgain>(InboxRules.Decide(thread, older, new HashSet<string>()));
    }
}
