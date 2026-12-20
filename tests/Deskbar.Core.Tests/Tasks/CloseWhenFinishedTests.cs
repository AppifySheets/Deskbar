using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// "Close when finished" (Deskbar task 4283d685; the user: "add a button which will close the task after completing the last
// action, close, not done and remove the task from my view, unless it doesn't close for some reason, let's say it has a
// question, then show it again"). The board's rules (TaskBoard.SetCloseWhenFinished, FinishedTurn, FinishedSessions,
// FinishedNow), the views that leave a marked task out (TaskItem.AwaitsFinishedClose, TaskViews) and the file
// (JsonTaskStore's `closeWhenFinished`). The button is TasksWindow.FinishInBox; the poll's safety net is
// ClaudeSessions.FinishedCloseTick.
public sealed class CloseWhenFinishedTests : IDisposable
{
    DateTimeOffset clock = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    static readonly Maybe<Guid> Free = Maybe<Guid>.None;
    const string Session = "11111111-1111-1111-1111-111111111111";
    TaskBoard board = TaskBoard.Empty;
    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-finish-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    Guid Note(string title)
    {
        var id = Guid.NewGuid();
        board = board.AddNote(title, Free, clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    // A task Claude works on: a note with a live session joined, so it is In progress and the session's task.
    Guid Working(string title, string session = Session)
    {
        var id = Note(title);
        board = board.Join(id, new TaskSession(session, @"E:\repo", clock, Maybe<DateTimeOffset>.None), clock).Value;
        clock = clock.AddMinutes(1);
        return id;
    }

    TaskItem Task(Guid id) => board.Tasks.Single(t => t.Id == id);

    bool InOpenView(Guid id) =>
        TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All).SelectMany(g => g.Tasks).Any(t => t.Id == id);

    [Fact]
    public void The_mark_can_be_set_and_cleared_and_setting_what_is_set_returns_the_same_board()
    {
        var id = Working("Fix the bar");

        board = board.SetCloseWhenFinished(id, true).Value;
        Assert.True(Task(id).CloseWhenFinished);
        Assert.Same(board, board.SetCloseWhenFinished(id, true).Value);

        board = board.SetCloseWhenFinished(id, false).Value;
        Assert.False(Task(id).CloseWhenFinished);
    }

    [Fact]
    public void A_closed_task_cannot_be_marked()
    {
        var id = Note("Gone");
        board = board.Close(id, clock).Value;

        Assert.True(board.SetCloseWhenFinished(id, true).IsFailure);
    }

    // "remove the task from my view": out of every open group and out of the open count, at once.
    [Fact]
    public void A_marked_task_leaves_the_open_view_and_its_count()
    {
        var id = Working("Fix the bar");
        Assert.True(InOpenView(id));
        var before = TaskViews.Count(board, TaskFilter.Open, TaskWorkspaceFilter.All);

        board = board.SetCloseWhenFinished(id, true).Value;

        Assert.False(InOpenView(id));
        Assert.Equal(before - 1, TaskViews.Count(board, TaskFilter.Open, TaskWorkspaceFilter.All));
        Assert.True(Task(id).IsOutOfView);
    }

    // "close, not done": the end of the turn closes it, and the mark goes with the close.
    [Fact]
    public void The_turn_end_closes_a_marked_task()
    {
        var id = Working("Fix the bar");
        board = board.SetCloseWhenFinished(id, true).Value;

        board = board.FinishedTurn(Session, clock, paused: false, Guid.NewGuid());

        Assert.Equal(TaskStatus.Closed, Task(id).Status);
        Assert.False(Task(id).CloseWhenFinished);
    }

    // A session that marked its own task Done in that turn is closed too: he asked for closed.
    [Fact]
    public void A_task_its_session_marked_done_is_closed_at_the_turn_end()
    {
        var id = Working("Fix the bar");
        board = board.SetCloseWhenFinished(id, true).Value;
        board = board.MarkDone(id, clock).Value;

        board = board.FinishedTurn(Session, clock, paused: false, Guid.NewGuid());

        Assert.Equal(TaskStatus.Closed, Task(id).Status);
    }

    // "unless it doesn't close for some reason, let's say it has a question, then show it again". The mark stays (Deskbar
    // task 9995a18c: "it shouldn't close if there's still a question"), so the turn end after the question goes closes it.
    [Fact]
    public void A_turn_that_ends_on_a_question_brings_the_task_back_and_keeps_the_mark()
    {
        var id = Working("Fix the bar");
        board = board.SetCloseWhenFinished(id, true).Value;
        board = board.Ask(id, "Which colour?", clock).Value;

        // Back in view the moment it asks, before the turn even ends.
        Assert.True(InOpenView(id));

        board = board.FinishedTurn(Session, clock, paused: false, Guid.NewGuid());

        Assert.Equal(TaskStatus.WaitingOnYou, Task(id).Status);
        Assert.True(Task(id).CloseWhenFinished);
        Assert.True(InOpenView(id));

        // Answered, the next turn end closes it.
        board = board.Answered(Session, clock);
        board = board.FinishedTurn(Session, clock, paused: false, Guid.NewGuid());
        Assert.Equal(TaskStatus.Closed, Task(id).Status);
    }

    // A turn Deskbar itself paused (the machine-busy pause, the usage reserve) is not the end of the work.
    [Fact]
    public void A_paused_turn_leaves_the_mark_for_the_turn_after()
    {
        var id = Working("Fix the bar");
        board = board.SetCloseWhenFinished(id, true).Value;

        Assert.Same(board, board.FinishedTurn(Session, clock, paused: true, Guid.NewGuid()));
        Assert.True(Task(id).CloseWhenFinished);
    }

    [Fact]
    public void A_turn_end_of_an_unmarked_task_changes_nothing()
    {
        Working("Fix the bar");

        Assert.Same(board, board.FinishedTurn(Session, clock, paused: false, Guid.NewGuid()));
    }

    // A close the board refuses even so (an open subtask) brings the task back, with the reason as Deskbar's line.
    [Fact]
    public void A_refused_close_brings_the_task_back_with_the_reason_on_its_thread()
    {
        var id = Working("Parent");
        var child = Note("Child");
        board = board.SetParent(child, id, clock).Value;
        board = board.SetCloseWhenFinished(id, true).Value;

        board = board.FinishedTurn(Session, clock, paused: false, Guid.NewGuid());

        Assert.True(Task(id).IsOpen);
        Assert.False(Task(id).CloseWhenFinished);
        var line = Task(id).Comments.Last();
        Assert.True(line.ByDeskbar);
        Assert.StartsWith(TaskBoard.FinishedCloseRefused, line.Markdown);
    }

    // His own comment means he wants the work to go on; a session's line leaves the mark.
    [Fact]
    public void His_comment_takes_the_mark_back_and_a_sessions_does_not()
    {
        var id = Working("Fix the bar");
        board = board.SetCloseWhenFinished(id, true).Value;

        board = board.Comment(id, Maybe.From(Session), "Working on it", clock, Guid.NewGuid()).Value;
        Assert.True(Task(id).CloseWhenFinished);

        board = board.Comment(id, Maybe<string>.None, "Actually, one more thing", clock, Guid.NewGuid()).Value;
        Assert.False(Task(id).CloseWhenFinished);
    }

    // The last session gone with no turn end heard leaves no turn to wait for.
    [Fact]
    public void The_last_session_ending_closes_a_marked_task()
    {
        var id = Working("Fix the bar");
        board = board.SetCloseWhenFinished(id, true).Value;

        board = board.SessionEnded(Session, clock).FinishedSessions(id, clock, Guid.NewGuid());

        Assert.Equal(TaskStatus.Closed, Task(id).Status);
    }

    [Fact]
    public void A_session_still_live_holds_the_close_after_another_ends()
    {
        var id = Working("Fix the bar");
        board = board.Join(id, new TaskSession("other", @"E:\repo", clock, Maybe<DateTimeOffset>.None), clock).Value;
        board = board.SetCloseWhenFinished(id, true).Value;

        board = board.SessionEnded(Session, clock).FinishedSessions(id, clock, Guid.NewGuid());

        Assert.True(Task(id).IsOpen);
        Assert.True(Task(id).CloseWhenFinished);
    }

    // A close by hand takes the mark with it, so an undo or a reopen never brings back a task that is still hidden.
    [Fact]
    public void A_close_by_hand_drops_the_mark()
    {
        var id = Note("Plain");
        board = board.SetCloseWhenFinished(id, true).Value;

        board = board.Close(id, clock).Value;
        Assert.False(Task(id).CloseWhenFinished);

        board = board.Reopen(id, clock).Value;
        Assert.True(InOpenView(id));
    }

    // Pressed with no turn running, the service settles it at once: no turn end will come.
    [Fact]
    public void Pressed_with_no_turn_running_the_service_closes_at_once()
    {
        var service = new TaskService(new JsonTaskStore(dir), () => clock);
        var id = service.AddNote("Idle", Free).Value.Id;

        Assert.True(service.SetCloseWhenFinished(id, true, turnRunning: false).IsSuccess);

        Assert.Equal(TaskStatus.Closed, service.Board.Tasks.Single(t => t.Id == id).Status);
    }

    [Fact]
    public void Pressed_during_a_turn_the_service_waits_for_its_end()
    {
        var service = new TaskService(new JsonTaskStore(dir), () => clock);
        var id = service.AddNote("Busy", Free).Value.Id;

        Assert.True(service.SetCloseWhenFinished(id, true, turnRunning: true).IsSuccess);

        Assert.True(service.Board.Tasks.Single(t => t.Id == id).IsOpen);
        Assert.True(service.Board.Tasks.Single(t => t.Id == id).CloseWhenFinished);
    }

    // True survives a save and a load, and a task without it is written without the key.
    [Fact]
    public void The_mark_survives_a_save_and_an_unmarked_task_is_written_without_the_key()
    {
        var store = new JsonTaskStore(dir);
        var service = new TaskService(store, () => clock);
        var marked = service.AddNote("Marked", Free).Value.Id;
        service.AddNote("Plain", Free);
        var path = Path.Combine(dir, "tasks.json");

        Assert.DoesNotContain("\"closeWhenFinished\"", File.ReadAllText(path));

        Assert.True(service.SetCloseWhenFinished(marked, true, turnRunning: true).IsSuccess);

        var loaded = store.Load().Value.Tasks;
        Assert.True(loaded.Single(t => t.Id == marked).CloseWhenFinished);
        Assert.False(loaded.Single(t => t.Id != marked).CloseWhenFinished);
    }

    // Deskbar task 25497b6c (Petre: "close when done button closes the conversation if it's inside the inbox strip"): the
    // mark takes the task out of the lists, and the panel's page lost its row with it. The open page's task is put back,
    // mark and all, in the group it has unmarked; with no page open the lists still leave it out.
    [Fact]
    public void A_marked_task_whose_page_is_open_stays_in_the_view_with_its_mark()
    {
        var id = Working("Fix the bar");
        board = board.SetCloseWhenFinished(id, true).Value;
        var listed = TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All);
        Assert.False(InOpenView(id));

        var kept = TaskViews.WithOpenPage(listed, board, id, new HashSet<Guid>()).SelectMany(g => g.Tasks).Single(t => t.Id == id);

        Assert.True(kept.CloseWhenFinished);
        Assert.Same(listed, TaskViews.WithOpenPage(listed, board, Maybe<Guid>.None, new HashSet<Guid>()));
    }
    // ---- a comment Claude has not read yet holds the close (Deskbar task 8a32d629) --------------------------------------
    // The button shows on an idle task now, and the natural moment to press it is right after the last message, before the
    // session has read it. Closing then would drop the request he wanted finished.

    // His comment, posted, then marked Sent at `sentAt`, as CommentWaker marks one it put in a session's inbox.
    Guid SentComment(Guid id, DateTimeOffset sentAt)
    {
        var commentId = Guid.NewGuid();
        board = board.Comment(id, Maybe<string>.None, "One more thing, then close it", clock, commentId).Value;
        board = board.MarkComments([commentId], CommentMark.Sent, sentAt);
        return commentId;
    }

    [Fact]
    public void Pressed_with_his_comment_unread_the_service_waits_for_the_turn_that_reads_it()
    {
        var service = new TaskService(new JsonTaskStore(dir), () => clock);
        var id = service.AddNote("Idle, one message on its way", Free).Value.Id;
        Assert.True(service.Comment(id, Maybe<string>.None, "Do this last thing").IsSuccess);
        var commentId = service.Board.Tasks.Single(t => t.Id == id).Comments.Last().Id;
        service.MarkComments([commentId], CommentMark.Sent);

        Assert.True(service.SetCloseWhenFinished(id, true, turnRunning: false).IsSuccess);

        Assert.True(service.Board.Tasks.Single(t => t.Id == id).IsOpen);
        Assert.True(service.Board.Tasks.Single(t => t.Id == id).CloseWhenFinished);
    }

    [Fact]
    public void A_turn_that_ends_with_his_comment_unread_keeps_the_mark_and_the_next_turn_end_closes()
    {
        var id = Working("Fix the bar");
        var commentId = SentComment(id, clock);
        board = board.SetCloseWhenFinished(id, true).Value;

        board = board.FinishedTurn(Session, clock, paused: false, Guid.NewGuid());
        Assert.True(Task(id).IsOpen);
        Assert.True(Task(id).CloseWhenFinished);

        // The next turn took the comment, and its end is the one that settles the task.
        board = board.MarkComments([commentId], CommentMark.Read, clock);
        board = board.FinishedTurn(Session, clock, paused: false, Guid.NewGuid());
        Assert.Equal(TaskStatus.Closed, Task(id).Status);
    }

    // A Sent mark that never turns Read must not keep a marked task out of view for good.
    [Fact]
    public void A_comment_sent_longer_ago_than_the_limit_no_longer_holds_the_close()
    {
        var id = Working("Fix the bar");
        SentComment(id, clock);
        board = board.SetCloseWhenFinished(id, true).Value;

        Assert.True(Task(id).CommentWaitsForClaude(clock));
        Assert.False(Task(id).CommentWaitsForClaude(clock + TaskItem.UnreadWaitLimit));

        board = board.FinishedTurn(Session, clock + TaskItem.UnreadWaitLimit, paused: false, Guid.NewGuid());
        Assert.Equal(TaskStatus.Closed, Task(id).Status);
    }
    // Review of the branch, finding 1: a comment just posted has no delivery mark until CommentWaker's delivery goes out,
    // which can wait behind others. Pressed in that gap, the task must still wait.
    [Fact]
    public void Pressed_before_his_comment_was_handed_over_the_service_still_waits()
    {
        var service = new TaskService(new JsonTaskStore(dir), () => clock);
        var id = service.AddNote("Idle, message not handed over yet", Free).Value.Id;
        Assert.True(service.Comment(id, Maybe<string>.None, "Do this last thing").IsSuccess);

        Assert.True(service.SetCloseWhenFinished(id, true, turnRunning: false).IsSuccess);

        Assert.True(service.Board.Tasks.Single(t => t.Id == id).IsOpen);
        Assert.True(service.Board.Tasks.Single(t => t.Id == id).CloseWhenFinished);
    }

    // Review of the branch, finding 2: Read means the session's waiter claimed the comment, not that a turn began. A claim
    // after the hooks' last turn end still has its turn to come; one before it was read by that turn.
    [Fact]
    public void A_comment_taken_after_the_last_turn_end_still_awaits_its_turn()
    {
        var id = Working("Fix the bar");
        var commentId = SentComment(id, clock);
        var turnEnded = clock;
        board = board.MarkComments([commentId], CommentMark.Read, clock.AddSeconds(5));
        var now = clock.AddSeconds(10);

        Assert.False(Task(id).CommentWaitsForClaude(now));
        Assert.True(Task(id).CommentAwaitsTurn(now, turnEnded));
        Assert.False(Task(id).CommentAwaitsTurn(now, clock.AddSeconds(8)));
    }

    // ---- pressed on a task that already asks him something (Deskbar task 9995a18c, "clicking close when done does nothing")
    // The press settled at once with no turn running, and settling a task that asks only drops the mark, so the button
    // seemed dead. Now the mark waits for his answer, the answer keeps it, and the turn that answer starts closes the task.

    [Fact]
    public void Pressed_on_a_task_waiting_for_his_answer_the_service_keeps_the_mark()
    {
        var service = new TaskService(new JsonTaskStore(dir), () => clock);
        var id = service.AddNote("Merge the pull request", Free).Value.Id;
        Assert.True(service.Ask(id, "Merge it?").IsSuccess);

        Assert.True(service.SetCloseWhenFinished(id, true, turnRunning: false).IsSuccess);

        var task = service.Board.Tasks.Single(t => t.Id == id);
        Assert.True(task.IsOpen);
        Assert.True(task.CloseWhenFinished);
        // Still in view: it asks him something, which is what he has to see.
        Assert.False(task.IsOutOfView);
    }

    [Fact]
    public void His_answer_to_the_question_keeps_the_mark_and_the_turn_it_starts_closes_the_task()
    {
        var id = Working("Merge the pull request");
        board = board.Ask(id, "Merge it?", clock).Value;
        board = board.SetCloseWhenFinished(id, true).Value;

        board = board.Comment(id, Maybe<string>.None, "Merged", clock, Guid.NewGuid()).Value;
        Assert.True(Task(id).CloseWhenFinished);

        // The session takes the answer, so the task no longer asks: out of view until its turn ends.
        board = board.Answered(Session, clock);
        Assert.True(Task(id).AwaitsFinishedClose);

        board = board.FinishedTurn(Session, clock + TaskItem.UnreadWaitLimit, paused: false, Guid.NewGuid());
        Assert.Equal(TaskStatus.Closed, Task(id).Status);
    }

    // The rule his comment takes the mark back by still holds on a task that asks nothing.
    [Fact]
    public void His_comment_on_a_marked_task_that_asks_nothing_still_takes_the_mark_back()
    {
        var id = Working("Fix the bar");
        board = board.SetCloseWhenFinished(id, true).Value;

        board = board.Comment(id, Maybe<string>.None, "One more thing", clock, Guid.NewGuid()).Value;

        Assert.False(Task(id).CloseWhenFinished);
    }

    // His reply set the question aside while the session works on it (RepliedTasks): it still asks until the session
    // settles it, so a turn that ends without `task answered` or a new ask does not close the task.
    [Fact]
    public void A_question_set_aside_still_holds_the_close()
    {
        var id = Working("Merge the pull request");
        board = board.Ask(id, "Merge it?", clock).Value;
        board = board.SetCloseWhenFinished(id, true).Value;
        board = board.SetQuestionAside(id, "Merge it?", "Working on your reply", clock, Guid.NewGuid());
        Assert.True(Task(id).AsksYou);

        board = board.FinishedTurn(Session, clock + TaskItem.UnreadWaitLimit, paused: false, Guid.NewGuid());

        Assert.True(Task(id).IsOpen);
        Assert.True(Task(id).CloseWhenFinished);
    }

    // Review finding 4: the last session ending before he answers must not lose the mark.
    [Fact]
    public void The_last_session_ending_while_it_asks_keeps_the_mark()
    {
        var id = Working("Merge the pull request");
        board = board.Ask(id, "Merge it?", clock).Value;
        board = board.SetCloseWhenFinished(id, true).Value;

        Assert.Same(board, board.FinishedNow(id, clock, Guid.NewGuid()));
        Assert.True(Task(id).CloseWhenFinished);
    }

    // Review finding 3: with no live session no turn end is coming, so a marked task is not hidden.
    [Fact]
    public void A_marked_task_with_no_live_session_stays_in_view()
    {
        var id = Note("Nobody works on it");
        board = board.SetCloseWhenFinished(id, true).Value;

        Assert.False(Task(id).AwaitsFinishedClose);
        Assert.True(InOpenView(id));
    }

    // Review findings: a question Deskbar settles by itself (here a pull request merged on GitHub) holds the close until a
    // turn that starts after it, so the turn already running when the merge landed does not close the task and stop
    // Claude before the step the merge's wake is for. The woken turn's end closes it.
    [Fact]
    public void A_question_Deskbar_settled_holds_the_close_until_the_turn_it_wakes()
    {
        var service = new TaskService(new JsonTaskStore(dir), () => clock);
        var id = service.AddNote("Merge the pull request", Free).Value.Id;
        Assert.True(service.Join(id, new TaskSession(Session, @"E:\repo", clock, Maybe<DateTimeOffset>.None)).IsSuccess);
        Assert.True(service.Ask(id, "Merge it?").IsSuccess);
        Assert.True(service.SetCloseWhenFinished(id, true, turnRunning: false).IsSuccess);
        service.TurnStarted(Session);
        clock = clock.AddMinutes(1);

        service.SettleQuestion(new Settlement(id, "Merge it?", "Merged.", []));
        var task = service.Board.Tasks.Single(t => t.Id == id);
        Assert.False(task.AsksYou);
        Assert.True(service.AwaitsDeskbarWake(task));

        // The turn that was running ends: held.
        service.TurnEnded(Session);
        Assert.True(service.Board.Tasks.Single(t => t.Id == id).IsOpen);
        Assert.True(service.Board.Tasks.Single(t => t.Id == id).CloseWhenFinished);

        // The woken turn runs and ends: closed.
        clock = clock.AddMinutes(1);
        service.TurnStarted(Session);
        Assert.False(service.AwaitsDeskbarWake(service.Board.Tasks.Single(t => t.Id == id)));
        clock = clock.AddMinutes(1);
        service.TurnEnded(Session);
        Assert.Equal(TaskStatus.Closed, service.Board.Tasks.Single(t => t.Id == id).Status);
    }
}
