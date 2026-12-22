using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// WAITING ON OTHERS (Deskbar task 99d102ec, Deskbar-reports #137; TaskStatus.WaitingOnOthers' comment has the rules). A
// session whose own side of a colleague's thread is finished sets its task to Waiting on others; the task leaves the
// user's view (the owner's pick B: "out of view, like a snooze"), the other side's comment brings it back to In progress
// and wakes the session, and the thread closing makes it Done without waking anyone.
public sealed class WaitingOnOthersTests
{
    static readonly DateTimeOffset clock = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
    static readonly IssueLink Issue16 = new("octo-org", "backend-tasks", 16);
    static readonly IssueLink OwnPull = new("octo-org", "api", 212, IssueKind.PullRequest);
    const string Me = "me-login";
    const string Colleague = "colleague-login";

    static IssueComment Comment(long id, string login, string body) =>
        new(id, login, body, $"https://github.com/octo-org/backend-tasks/issues/16#issuecomment-{id}", null, "MEMBER");

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // A task with a live session that picked up the colleague's Issue16 (or carries only its own pull request, when
    // `side` is Author), its service after one quiet look at the thread, and the watch nudges it sends.
    static (TaskService Service, Guid Id, List<WatchNudge> Nudges) Picked(IssueSide side = IssueSide.Picked)
    {
        var made = TaskBoard.Empty.Create("Loan limit endpoint returns 500", Maybe<Guid>.None,
            new TaskSession("s1", @"C:\backend", clock, Maybe<DateTimeOffset>.None), clock, Guid.NewGuid()).Value;
        var link = side == IssueSide.Author ? OwnPull : Issue16;
        var board = made.Board.AddIssue(made.Task.Id, link, side, clock).Value;
        var service = new TaskService(new MemoryStore { Stored = board }, () => clock);
        service.Load();
        // The first look only learns where the thread's comments stand.
        service.IssueLooked(made.Task.Id, link, new IssueFacts(false, "", [Comment(10, Colleague, "The endpoint fails for new accounts.")]), Me);
        var nudges = new List<WatchNudge>();
        service.WatchNudges.Subscribe(nudges.Add);
        return (service, made.Task.Id, nudges);
    }

    static TaskItem Task(TaskService service, Guid id) => service.Board.Tasks.Single(t => t.Id == id);

    [Fact]
    public void Waiting_puts_the_task_out_of_view_with_the_sessions_words()
    {
        var (service, id, _) = Picked();

        Assert.True(service.WaitOnOthers(id, "They confirm the fix in PR 212 and close the issue").IsSuccess);

        var task = Task(service, id);
        Assert.Equal(TaskStatus.WaitingOnOthers, task.Status);
        Assert.Equal("They confirm the fix in PR 212 and close the issue", task.StatusLine);
        Assert.True(task.IsOutOfView);
        Assert.True(task.Status.IsSettled());
        // Deskbar's line names the thread it waits on and what ends the wait.
        Assert.Contains(task.Comments, c => c.ByDeskbar && c.Markdown.Contains("backend-tasks issue #16") && c.Markdown.Contains("wakes its session"));
    }

    [Fact]
    public void Waiting_needs_an_open_thread_with_someone_at_its_other_end()
    {
        // A task's own pull request has nobody else at its other end: nothing would ever bring the task back.
        var (service, id, _) = Picked(IssueSide.Author);

        var refused = service.WaitOnOthers(id, "They review it");

        Assert.True(refused.IsFailure);
        Assert.Equal(TaskBoard.NoThreadWithOthers, refused.Error);
        Assert.Equal(TaskStatus.InProgress, Task(service, id).Status);
        // By hand too.
        Assert.True(service.Board.SetStatus(id, TaskStatus.WaitingOnOthers, clock).IsFailure);
    }

    [Fact]
    public void A_closed_thread_is_nothing_to_wait_on()
    {
        var (service, id, _) = Picked();
        service.IssueLooked(id, Issue16, new IssueFacts(true, "completed", [Comment(10, Colleague, "The endpoint fails for new accounts.")]), Me);

        Assert.Equal(TaskBoard.NoThreadWithOthers, service.WaitOnOthers(id, "They confirm").Error);
    }

    [Fact]
    public void A_question_still_open_is_settled_first()
    {
        var (service, id, _) = Picked();
        Assert.True(service.Ask(id, "A or B?", "s1").IsSuccess);

        Assert.Equal(TaskBoard.StillAsks, service.WaitOnOthers(id, "They confirm").Error);
        Assert.Equal(TaskStatus.WaitingOnYou, Task(service, id).Status);
    }

    [Fact]
    public void Their_comment_brings_it_back_and_wakes_the_session()
    {
        var (service, id, nudges) = Picked();
        service.WaitOnOthers(id, "They confirm the fix");

        service.IssueLooked(id, Issue16, new IssueFacts(false, "", [
            Comment(10, Colleague, "The endpoint fails for new accounts."),
            Comment(11, Colleague, "Works now, but the limit shows in cents.")]), Me);

        var task = Task(service, id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.True(task.Assignee.IsClaude);
        Assert.StartsWith($"{Colleague} answered on backend-tasks issue #16", task.StatusLine);
        Assert.False(task.IsOutOfView);
        var nudge = Assert.Single(nudges);
        Assert.True(nudge.StartsNew);
    }

    // Deskbar-reports #143: on a colleague's pull request the other side can answer without a word. A draft assigned to
    // the user waits until its author marks it ready, asks for the review again or pushes; each brings it back and
    // starts the session, as a comment does.
    static readonly IssueLink TheirPull = new("octo-org", "db-scripts", 12, IssueKind.PullRequest);

    static IssueFacts Pull(bool draft = true, string head = "aaa", params string[] requested) =>
        new(false, "", []) { Draft = draft, Author = Colleague, Assignees = [Me], AssigneesRead = true, PullRead = true, Head = head, RequestedReviewers = requested };

    static (TaskService Service, Guid Id, List<WatchNudge> Nudges) WaitingOnTheirDraft(bool draft = true)
    {
        var made = TaskBoard.Empty.Create("scripts issue #12 Add the index scripts", Maybe<Guid>.None,
            new TaskSession("s1", @"C:\db-scripts", clock, Maybe<DateTimeOffset>.None), clock, Guid.NewGuid()).Value;
        var board = made.Board.AddIssue(made.Task.Id, TheirPull, IssueSide.Picked, clock).Value;
        var service = new TaskService(new MemoryStore { Stored = board }, () => clock);
        service.Load();
        service.IssueLooked(made.Task.Id, TheirPull, Pull(draft), Me);
        Assert.True(service.WaitOnOthers(made.Task.Id, "Its author marks it ready for review").IsSuccess);
        var nudges = new List<WatchNudge>();
        service.WatchNudges.Subscribe(nudges.Add);
        return (service, made.Task.Id, nudges);
    }

    [Theory]
    [InlineData("ready", "is ready for review")]
    [InlineData("requested", "asks for your review")]
    [InlineData("pushed", "has new commits")]
    public void Their_pull_request_moving_without_a_word_brings_it_back(string move, string line)
    {
        // A push counts on a pull request out of draft only, so that case waits on a ready one.
        var (service, id, nudges) = WaitingOnTheirDraft(draft: move != "pushed");

        service.IssueLooked(id, TheirPull, move switch
        {
            "ready" => Pull(draft: false),
            "requested" => Pull(requested: Me),
            _ => Pull(draft: false, head: "bbb"),
        }, Me);

        var task = Task(service, id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.Contains(line, task.StatusLine);
        Assert.True(Assert.Single(nudges).StartsNew);
    }

    [Fact]
    public void Nothing_moving_keeps_it_waiting_and_quiet()
    {
        var (service, id, nudges) = WaitingOnTheirDraft();

        service.IssueLooked(id, TheirPull, Pull(), Me);

        Assert.Equal(TaskStatus.WaitingOnOthers, Task(service, id).Status);
        Assert.Empty(nudges);
    }

    // Review of the first cut: work-in-progress pushes to a draft, a push of this login's own and a bot's rebase are not
    // the other side's move.
    [Fact]
    public void A_push_to_a_draft_its_own_or_a_bots_keeps_it_waiting()
    {
        var (draftService, draftId, draftNudges) = WaitingOnTheirDraft();
        draftService.IssueLooked(draftId, TheirPull, Pull(head: "bbb"), Me);
        Assert.Equal(TaskStatus.WaitingOnOthers, Task(draftService, draftId).Status);
        Assert.Empty(draftNudges);

        var (ownService, ownId, ownNudges) = WaitingOnTheirDraft(draft: false);
        ownService.IssueLooked(ownId, TheirPull, Pull(draft: false, head: "bbb") with { HeadBy = Me.ToUpperInvariant() }, Me);
        Assert.Equal(TaskStatus.WaitingOnOthers, Task(ownService, ownId).Status);
        Assert.Empty(ownNudges);

        var (botService, botId, botNudges) = WaitingOnTheirDraft(draft: false);
        botService.IssueLooked(botId, TheirPull, Pull(draft: false, head: "bbb") with { HeadBy = "dependabot[bot]", HeadByBot = true }, Me);
        Assert.Equal(TaskStatus.WaitingOnOthers, Task(botService, botId).Status);
        Assert.Empty(botNudges);
    }

    // A push to a colleague's pull request while the session still works on it is no news: it reads the pull request as
    // it stands when it next looks.
    [Fact]
    public void A_push_to_a_task_not_waiting_wakes_nobody()
    {
        var (service, id, nudges) = WaitingOnTheirDraft();
        Assert.True(service.SetStatus(id, TaskStatus.InProgress).IsSuccess);

        service.IssueLooked(id, TheirPull, Pull(head: "bbb"), Me);

        Assert.Empty(nudges);
    }

    [Fact]
    public void The_thread_closing_makes_it_done_and_wakes_nobody()
    {
        var (service, id, nudges) = Picked();
        service.WaitOnOthers(id, "They confirm the fix");

        service.IssueLooked(id, Issue16, new IssueFacts(true, "completed", [Comment(10, Colleague, "The endpoint fails for new accounts.")]) { ClosedBy = Colleague }, Me);

        Assert.Equal(TaskStatus.Done, Task(service, id).Status);
        Assert.Empty(nudges);
        // The close is still said on the task, as for any watched thread.
        Assert.Contains(Task(service, id).Comments, c => c.ByDeskbar && c.Markdown.Contains("closed"));
    }

    [Fact]
    public void A_close_with_a_last_comment_brings_it_back_to_read_the_comment()
    {
        var (service, id, nudges) = Picked();
        service.WaitOnOthers(id, "They confirm the fix");

        service.IssueLooked(id, Issue16, new IssueFacts(true, "completed", [
            Comment(10, Colleague, "The endpoint fails for new accounts."),
            Comment(11, Colleague, "Confirmed, thanks. One more: the export has the same bug.")]) { ClosedBy = Colleague }, Me);

        Assert.Equal(TaskStatus.InProgress, Task(service, id).Status);
        Assert.Single(nudges);
    }

    // Review finding 1: a remark on the task's own pull request is not the colleague's answer.
    [Fact]
    public void A_comment_on_its_own_pull_request_leaves_it_waiting()
    {
        var made = TaskBoard.Empty.Create("Loan limit endpoint returns 500", Maybe<Guid>.None,
            new TaskSession("s1", @"C:\backend", clock, Maybe<DateTimeOffset>.None), clock, Guid.NewGuid()).Value;
        var board = made.Board.AddIssue(made.Task.Id, Issue16, IssueSide.Picked, clock).Value
            .AddIssue(made.Task.Id, OwnPull, IssueSide.Author, clock).Value;
        var service = new TaskService(new MemoryStore { Stored = board }, () => clock);
        service.Load();
        var id = made.Task.Id;
        service.IssueLooked(id, Issue16, new IssueFacts(false, "", []), Me);
        service.IssueLooked(id, OwnPull, new IssueFacts(false, "", []), Me);
        Assert.True(service.WaitOnOthers(id, "They confirm the fix").IsSuccess);

        service.IssueLooked(id, OwnPull, new IssueFacts(false, "", [Comment(20, "reviewer-login", "Nit: rename this.")]), Me);

        Assert.Equal(TaskStatus.WaitingOnOthers, Task(service, id).Status);
    }

    // Review finding 2: a close that does not end the wait (another thread with someone is still open) starts nothing.
    [Fact]
    public void A_close_while_another_thread_is_open_keeps_it_waiting_and_quiet()
    {
        var made = TaskBoard.Empty.Create("Two asks", Maybe<Guid>.None,
            new TaskSession("s1", @"C:\backend", clock, Maybe<DateTimeOffset>.None), clock, Guid.NewGuid()).Value;
        var other = new IssueLink("octo-org", "infra", 88);
        var board = made.Board.AddIssue(made.Task.Id, Issue16, IssueSide.Filed, clock).Value
            .AddIssue(made.Task.Id, other, IssueSide.Filed, clock).Value;
        var service = new TaskService(new MemoryStore { Stored = board }, () => clock);
        service.Load();
        var id = made.Task.Id;
        service.IssueLooked(id, Issue16, new IssueFacts(false, "", []), Me);
        service.IssueLooked(id, other, new IssueFacts(false, "", []), Me);
        var nudges = new List<WatchNudge>();
        service.WatchNudges.Subscribe(nudges.Add);
        service.WaitOnOthers(id, "Both teams confirm");

        service.IssueLooked(id, Issue16, new IssueFacts(true, "completed", []) { ClosedBy = Colleague }, Me);

        Assert.Equal(TaskStatus.WaitingOnOthers, Task(service, id).Status);
        Assert.Empty(nudges);
    }

    [Fact]
    public void The_users_comment_takes_it_back_to_work()
    {
        var (service, id, _) = Picked();
        service.WaitOnOthers(id, "They confirm the fix");

        var board = service.Board.Comment(id, Maybe<string>.None, "Also check the export", clock, Guid.NewGuid()).Value;

        Assert.Equal(TaskStatus.InProgress, board.Tasks.Single(t => t.Id == id).Status);
    }

    [Fact]
    public void A_waiting_task_is_not_claude_at_work_nor_unfinished()
    {
        var (service, id, _) = Picked();
        service.WaitOnOthers(id, "They confirm the fix");
        var task = Task(service, id);

        // Its session is still live, yet nothing is left for it to do until they answer.
        Assert.True(task.HasLiveSession);
        Assert.False(TaskBoard.ClaudeStillWorking(task));
        Assert.False(TaskBoard.Unfinished(task, merged: false));
        Assert.False(TaskViews.AtWork(task));
    }

    [Fact]
    public void Only_its_own_filter_and_alls_bottom_list_it()
    {
        var (service, id, _) = Picked();
        service.WaitOnOthers(id, "They confirm the fix");
        var board = service.Board;
        IReadOnlyList<Guid> Ids(TaskFilter filter) =>
            TaskViews.Grouped(board, filter, TaskWorkspaceFilter.All).SelectMany(g => g.Tasks).Select(t => t.Id).ToArray();

        Assert.DoesNotContain(id, Ids(TaskFilter.Open));
        Assert.DoesNotContain(id, Ids(TaskFilter.InProgress));
        Assert.Equal([id], Ids(TaskFilter.WaitingOnOthers));
        Assert.Equal(0, TaskViews.Count(board, TaskFilter.Open, TaskWorkspaceFilter.All));
        Assert.Equal(1, TaskViews.Count(board, TaskFilter.WaitingOnOthers, TaskWorkspaceFilter.All));
        Assert.Equal(TaskFilter.WaitingOnOthers, TaskViews.FilterListing(Task(service, id)));
        Assert.False(InboxTabs.TabsApply(TaskFilter.WaitingOnOthers, searchBlank: true, foundById: false));

        // The Inbox as the panel builds it (TasksBoard.View): the open groups, then Waiting on others, then Snoozed.
        var (awake, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All), pins: true);
        var listed = awake.Concat(TaskViews.Grouped(board, TaskFilter.WaitingOnOthers, TaskWorkspaceFilter.All))
            .Concat(TaskViews.Grouped(board, TaskFilter.Snoozed, TaskWorkspaceFilter.All)).ToArray();
        var inbox = InboxTabs.Split(listed, nested, board, _ => false);

        var line = inbox.Lines.Single(l => l.Id == id);
        Assert.Equal(InboxSection.WaitingOnOthers, line.Section);
        Assert.Equal(InboxMark.WaitsOnOthers, line.Mark);
        Assert.Equal(InboxTab.All, line.Tab);
        new[] { InboxTab.NeedsYou, InboxTab.Claude, InboxTab.Notes }.ToList()
            .ForEach(tab => Assert.DoesNotContain(id, inbox.In(tab).Select(l => l.Id)));
        Assert.Contains(id, inbox.In(InboxTab.All).Select(l => l.Id));
        Assert.Equal(("Waiting on others", "back when they answer"), InboxTabs.CaptionOf(InboxSection.WaitingOnOthers));
    }

    [Fact]
    public void Its_first_threads_pin_does_not_lift_it_to_the_top()
    {
        var (service, id, _) = Picked();
        service.WaitOnOthers(id, "They confirm the fix");

        // A thread with someone pins the task (TaskBoard.AddIssue); waiting, it still goes out of view.
        Assert.True(Task(service, id).PinnedOnTop);
        Assert.False(InboxTabs.KeepsPinAsleep(Task(service, id)));
    }

    [Fact]
    public void The_status_has_its_words_everywhere()
    {
        Assert.Equal("Waiting on others", TaskViews.StatusName(TaskStatus.WaitingOnOthers));
        Assert.Equal("Waiting on others", TaskStatusLog.What(new StatusChange(clock, TaskStatus.Done, TaskStatus.WaitingOnOthers)));
    }
}
