using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// His message on a Done task puts it back to work at once (Deskbar task f1168835, TaskBoard.ResumedByReply): the board
// changes the status with the comment, before any session is reached, so a session on an offline server or held at the
// reserve no longer leaves the task looking finished.
public sealed class ReplyResumesDoneTests
{
    DateTimeOffset clock = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
    static readonly Maybe<Guid> Free = Maybe<Guid>.None;
    const string Session = "11111111-1111-1111-1111-111111111111";
    TaskBoard board = TaskBoard.Empty;

    Guid Note(string title)
    {
        var id = Guid.NewGuid();
        board = board.AddNote(title, Free, clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    // A task Claude worked on and finished: a note joined by a session, then marked Done.
    Guid Finished(string title)
    {
        var id = Note(title);
        board = board.Join(id, new TaskSession(Session, @"E:\repo", clock, Maybe<DateTimeOffset>.None), clock).Value;
        board = board.SetStatusLine(id, "Finished. Check it and close", clock).Value;
        board = board.MarkDone(id, clock).Value;
        clock = clock.AddMinutes(1);
        return id;
    }

    TaskItem Task(Guid id) => board.Tasks.Single(t => t.Id == id);

    void Comment(Guid id, Maybe<string> sessionId, bool reply = true) =>
        board = board.Comment(id, sessionId, "it does not work yet", clock, Guid.NewGuid(), reply).Value;

    [Fact]
    public void His_message_on_a_done_task_makes_it_in_progress_and_claudes_with_the_working_line()
    {
        var id = Finished("Fix the bar");
        Assert.Equal(TaskStatus.Done, Task(id).Status);

        Comment(id, Maybe<string>.None);

        Assert.Equal(TaskStatus.InProgress, Task(id).Status);
        Assert.Equal(Assignee.Claude, Task(id).Assignee);
        Assert.Equal(TaskBoard.ReopenedLine, Task(id).StatusLine);
        Assert.True(Task(id).AwaitsPickUp);
    }

    // Review of the branch: the briefing is composed from the saved task, so the session must still hear it had been done.
    [Fact]
    public void The_comments_briefing_says_the_task_was_done_until_the_session_starts_a_turn()
    {
        var id = Finished("Fix the bar");
        Comment(id, Maybe<string>.None);

        Assert.Contains("finish it again", SessionBriefing.Commented(Task(id), "is it shipped?"));

        Assert.Same(board, board.TurnStartedOn("33333333-3333-3333-3333-333333333333", clock));
        board = board.TurnStartedOn(Session, clock);

        Assert.False(Task(id).AwaitsPickUp);
        Assert.Equal(TaskStatus.InProgress, Task(id).Status);
        // The reopened line gives way to Deskbar's working line, which the session's own line or its end replaces.
        Assert.Equal(WorkingLine.Line, Task(id).StatusLine);
        Assert.DoesNotContain("finish it again", SessionBriefing.Commented(Task(id), "is it shipped?"));
    }

    [Fact]
    public void Done_again_drops_the_mark()
    {
        var id = Finished("Fix the bar");
        Comment(id, Maybe<string>.None);

        board = board.MarkDone(id, clock).Value;

        Assert.False(Task(id).ReopenedByReply.HasValue);
    }

    [Fact]
    public void The_stall_rules_leave_lapses_after_the_pick_up_window_and_a_close_drops_the_mark()
    {
        var id = Finished("Fix the bar");
        Comment(id, Maybe<string>.None);

        Assert.True(Task(id).AwaitsPickUpAt(clock.AddHours(3)));
        Assert.False(Task(id).AwaitsPickUpAt(clock + TaskItem.PickUpFor));

        // A task with a live session refuses a close, so its session ends first.
        board = board.SessionEnded(Session, clock).Close(id, clock).Value;
        Assert.False(Task(id).ReopenedByReply.HasValue);
    }

    // A recurring task between runs: its comment starts a fresh run (CommentWake.Plan), so it stays Done.
    [Fact]
    public void A_recurring_task_between_runs_stays_done()
    {
        var id = Finished("Hourly sweep");
        board = board.SetRepeat(id, new TaskRepeat(TaskRepeats.Parse("every 1h").Value, "sonnet", @"E:\repo"), clock, TimeZoneInfo.Utc).Value;
        Assert.Equal(TaskStatus.Done, Task(id).Status);

        Comment(id, Maybe<string>.None);

        Assert.Equal(TaskStatus.Done, Task(id).Status);
    }

    [Fact]
    public void A_sessions_comment_deskbars_line_and_the_from_claude_form_leave_a_done_task_done()
    {
        var id = Finished("Fix the bar");

        Comment(id, Maybe<string>.From(Session));
        Comment(id, TaskComment.DeskbarAuthor);
        Comment(id, Maybe<string>.None, reply: false);

        Assert.Equal(TaskStatus.Done, Task(id).Status);
    }

    [Fact]
    public void His_own_note_marked_done_stays_done_since_no_claude_takes_the_message()
    {
        var id = Note("Buy milk");
        board = board.MarkDone(id, clock).Value;

        Comment(id, Maybe<string>.None);

        Assert.Equal(TaskStatus.Done, Task(id).Status);
    }

    [Fact]
    public void A_closed_task_stays_closed_and_an_in_progress_one_keeps_its_line()
    {
        var closed = Finished("Old work");
        board = board.Close(closed, clock).Value;
        Comment(closed, Maybe<string>.None);
        Assert.Equal(TaskStatus.Closed, Task(closed).Status);

        var working = Note("Still going");
        board = board.Join(working, new TaskSession("22222222-2222-2222-2222-222222222222", @"E:\repo", clock, Maybe<DateTimeOffset>.None), clock).Value;
        board = board.SetStatusLine(working, "Building the panel", clock).Value;
        Comment(working, Maybe<string>.None);
        Assert.Equal(TaskStatus.InProgress, Task(working).Status);
        Assert.Equal("Building the panel", Task(working).StatusLine);
    }
}
