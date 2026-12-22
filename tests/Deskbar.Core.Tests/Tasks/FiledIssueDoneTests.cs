using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task f1539add: when the other side finishes an issue this task filed (a "Done from our side" comment carrying
// <!-- deskbar:done -->, or the issue closed by another login), the asker's session is started to report the outcome and
// finish the task, and when no session can take it the task is handed to its user with the outcome.
public sealed class FiledIssueDoneTests
{
    static readonly DateTimeOffset clock = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
    static readonly IssueLink Issue5 = new("octo-org", "briefs", 5);

    // The comment the BackendAPITasks README asks the answering side to end an issue with.
    static readonly string DoneBody =
        "**Done from our side.** The date field ships in [api #12](https://github.com/o/api/pull/12), in production as 1.4.2.\n"
        + "Please tell Lika and close this issue; nothing else is coming here unless you ask.\n\n"
        + "*opus5.5*\n\n"
        + TaskIssues.DoneMarker + "\n"
        + TaskIssues.BusinessMarker;

    static IssueComment Comment(long id, string login, string body) =>
        new(id, login, body, $"https://github.com/octo-org/briefs/issues/5#issuecomment-{id}", null, "MEMBER");

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // A task that filed Issue5, its service, and the watch nudges it sends.
    static (TaskService Service, Guid Id, List<WatchNudge> Nudges) Filed(IssueSide side = IssueSide.Filed)
    {
        var made = TaskBoard.Empty.Create("Ask the backend", Maybe<Guid>.None, new TaskSession("s1", @"C:\briefs", clock, Maybe<DateTimeOffset>.None), clock, Guid.NewGuid()).Value;
        var board = made.Board.AddIssue(made.Task.Id, Issue5, side, clock).Value;
        var service = new TaskService(new MemoryStore { Stored = board }, () => clock);
        service.Load();
        var nudges = new List<WatchNudge>();
        service.WatchNudges.Subscribe(nudges.Add);
        return (service, made.Task.Id, nudges);
    }

    [Fact]
    public void The_done_marker_counts_near_the_end_only()
    {
        Assert.True(TaskIssues.HasDoneMarker(DoneBody));
        // The first line is the side marker's place (MarkerOf), never the done marker's.
        Assert.False(TaskIssues.HasDoneMarker(TaskIssues.DoneMarker + "\nAll done.\nOne\nTwo\nThree\nFour"));
        Assert.True(TaskIssues.HasDoneMarker("All done.\n" + TaskIssues.DoneMarker));
        // Quoted deep inside a long comment, it is nobody's word.
        Assert.False(TaskIssues.HasDoneMarker("Start\n" + TaskIssues.DoneMarker + "\nOne\nTwo\nThree\nFour\nFive"));
        Assert.False(TaskIssues.HasDoneMarker("Still working on it.\n" + TaskIssues.BusinessMarker));
        Assert.False(TaskIssues.HasDoneMarker(""));
    }

    [Fact]
    public void A_person_never_reads_the_done_marker()
    {
        var text = TaskIssues.Text(Comment(1, "petre", DoneBody));
        Assert.DoesNotContain("deskbar:", text);
        Assert.StartsWith("**Done from our side.**", text);
    }

    [Fact]
    public void A_done_comment_from_the_other_side_finishes_a_filed_issue()
    {
        var step = TaskIssues.Step(new TaskIssue(Issue5, IssueSide.Filed, 10, false), new IssueFacts(false, "", [Comment(11, "petre", DoneBody)]), "lika");
        Assert.True(step.Finished);
        Assert.Equal(11, step.DoneComment.Value.Id);
        Assert.StartsWith("Done on briefs issue #5: Done from our side.", TaskIssues.OutcomeLine(Issue5, step));
    }

    [Fact]
    public void A_plain_reply_finishes_nothing()
    {
        var step = TaskIssues.Step(new TaskIssue(Issue5, IssueSide.Filed, 10, false),
            new IssueFacts(false, "", [Comment(11, "petre", "Which shop?\n" + TaskIssues.BusinessMarker)]), "lika");
        Assert.False(step.Finished);
        Assert.Contains("Deskbar watches this issue for you", TaskIssues.Nudge(Issue5, step));
    }

    [Fact]
    public void A_close_finishes_a_filed_issue_only_when_another_login_closed_it()
    {
        var issue = new TaskIssue(Issue5, IssueSide.Filed, 10, false);
        Assert.True(TaskIssues.Step(issue, new IssueFacts(true, "completed", []) { ClosedBy = "petre" }, "lika").Finished);
        // GitHub did not say who: counted as the other side's.
        Assert.True(TaskIssues.Step(issue, new IssueFacts(true, "completed", []), "lika").Finished);
        // This login's own close is the asker's Claude closing after the Done comment.
        Assert.False(TaskIssues.Step(issue, new IssueFacts(true, "completed", []) { ClosedBy = "Lika" }, "lika").Finished);
        // An issue already seen closed is not finished again.
        Assert.False(TaskIssues.Step(issue with { Closed = true }, new IssueFacts(true, "completed", []) { ClosedBy = "petre" }, "lika").Finished);
    }

    [Fact]
    public void Only_the_asking_sides_hear_that_the_work_is_finished()
    {
        // A picked-up issue is this side's own work: a done marker on it is no news to finish on.
        Assert.False(TaskIssues.Step(new TaskIssue(Issue5, IssueSide.Picked, 10, false),
            new IssueFacts(false, "", [Comment(11, "lika", "Done.\n" + TaskIssues.DoneMarker + "\n" + TaskIssues.BusinessMarker)]), "petre").Finished);
        // An asked thread hears the marker, but not a bare close: the thread is someone else's own work.
        var asked = new TaskIssue(Issue5, IssueSide.Asked, 10, false);
        Assert.True(TaskIssues.Step(asked, new IssueFacts(false, "", [Comment(11, "petre", DoneBody)]), "lika").Finished);
        Assert.False(TaskIssues.Step(asked, new IssueFacts(true, "completed", []) { ClosedBy = "petre" }, "lika").Finished);
    }

    [Fact]
    public void Parse_reads_who_closed_the_issue()
    {
        var closed = TaskIssues.Parse("{\"state\":\"closed\",\"state_reason\":\"completed\",\"closed_by\":{\"login\":\"petre\"}}", "").Value;
        Assert.Equal("petre", closed.ClosedBy);
        Assert.Equal("", TaskIssues.Parse("{\"state\":\"open\",\"closed_by\":null}", "").Value.ClosedBy);
    }

    [Fact]
    public void A_done_comment_starts_the_askers_session_with_the_outcome()
    {
        var (service, id, nudges) = Filed();

        service.IssueLooked(id, Issue5, new IssueFacts(false, "", [Comment(11, "petre", DoneBody)]), "lika");

        var nudge = Assert.Single(nudges);
        Assert.True(nudge.StartsNew);
        Assert.StartsWith("Done on briefs issue #5:", nudge.Outcome);
        Assert.Contains("task done", nudge.Text);
        Assert.Contains("gh issue close", nudge.Text);
        Assert.Contains(TaskIssues.BusinessMarker, nudge.Text);
        Assert.DoesNotContain("Deskbar watches this issue for you", nudge.Text);
        // A session started for it reads only the thread, so the thread says what to do too.
        Assert.Contains(service.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown.StartsWith("The other side has finished") && c.Markdown.Contains("task done"));
        Assert.True(service.Board.Tasks.Single().Issues.Single().FinishTold);
    }

    [Fact]
    public void A_close_after_the_done_comment_does_not_finish_the_thread_again()
    {
        var (service, id, nudges) = Filed();
        service.IssueLooked(id, Issue5, new IssueFacts(false, "", [Comment(11, "petre", DoneBody)]), "lika");

        // GitHub closes it on a merge, under the merger's login.
        service.IssueLooked(id, Issue5, new IssueFacts(true, "completed", [Comment(11, "petre", DoneBody)]) { ClosedBy = "petre" }, "lika");

        Assert.Equal(2, nudges.Count);
        Assert.False(nudges[1].StartsNew);
        Assert.Null(nudges[1].Outcome);
    }

    [Fact]
    public void A_reopened_thread_can_be_finished_again()
    {
        var told = new TaskIssue(Issue5, IssueSide.Filed, 11, true, FinishTold: true);
        var reopened = TaskIssues.Step(told, new IssueFacts(false, "", []), "lika");
        Assert.False(reopened.Issue.FinishTold);
        Assert.True(TaskIssues.Step(reopened.Issue, new IssueFacts(true, "completed", []) { ClosedBy = "petre" }, "lika").Finished);
    }

    [Fact]
    public void A_close_by_the_other_side_starts_the_askers_session_too()
    {
        var (service, id, nudges) = Filed();
        service.IssueLooked(id, Issue5, new IssueFacts(false, "", []), "lika");

        service.IssueLooked(id, Issue5, new IssueFacts(true, "completed", []) { ClosedBy = "petre" }, "lika");

        var nudge = Assert.Single(nudges);
        Assert.True(nudge.StartsNew);
        Assert.Equal("briefs issue #5 was closed as completed by the other side", nudge.Outcome);
        // The session is not told to close what is already closed.
        Assert.DoesNotContain("gh issue close", nudge.Text);
    }

    [Fact]
    public void A_task_already_done_is_not_started_again_for_its_issues_close()
    {
        var (service, id, nudges) = Filed();
        service.IssueLooked(id, Issue5, new IssueFacts(false, "", []), "lika");
        Assert.True(service.SetStatus(id, TaskStatus.Done).IsSuccess);

        service.IssueLooked(id, Issue5, new IssueFacts(true, "completed", []) { ClosedBy = "petre" }, "lika");

        var nudge = Assert.Single(nudges);
        Assert.False(nudge.StartsNew);
        Assert.Null(nudge.Outcome);
    }

    [Fact]
    public void Finished_without_a_session_hands_the_task_to_its_user_with_the_outcome()
    {
        var (service, id, _) = Filed();

        Assert.True(service.FinishedWithoutSession(id, "Done on briefs#5: shipped").IsSuccess);

        var task = service.Board.Tasks.Single();
        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal("Done on briefs#5: shipped", task.StatusLine);
        Assert.Contains("Done on briefs#5: shipped", task.Question.Value);
        // Asked again (a replayed nudge), it leaves the open question as it is.
        Assert.True(service.FinishedWithoutSession(id, "Done on briefs#5: shipped").IsFailure);
        // And once the user moved it back to work without closing it, a replay does not ask the same thing again.
        Assert.True(service.SetStatus(id, TaskStatus.InProgress).IsSuccess);
        Assert.True(service.FinishedWithoutSession(id, "Done on briefs#5: shipped").IsFailure);
        Assert.Equal(TaskStatus.InProgress, service.Board.Tasks.Single().Status);
    }

    [Fact]
    public void A_done_task_is_not_handed_back_to_its_user()
    {
        var (service, id, _) = Filed();
        Assert.True(service.SetStatus(id, TaskStatus.Done).IsSuccess);

        Assert.True(service.FinishedWithoutSession(id, "Done on briefs#5: shipped").IsFailure);
        Assert.Equal(TaskStatus.Done, service.Board.Tasks.Single().Status);
    }
}
