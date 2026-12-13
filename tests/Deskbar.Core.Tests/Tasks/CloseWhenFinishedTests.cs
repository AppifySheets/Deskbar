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

    // "unless it doesn't close for some reason, let's say it has a question, then show it again".
    [Fact]
    public void A_turn_that_ends_on_a_question_brings_the_task_back_and_drops_the_mark()
    {
        var id = Working("Fix the bar");
        board = board.SetCloseWhenFinished(id, true).Value;
        board = board.Ask(id, "Which colour?", clock).Value;

        // Back in view the moment it asks, before the turn even ends.
        Assert.True(InOpenView(id));

        board = board.FinishedTurn(Session, clock, paused: false, Guid.NewGuid());

        Assert.Equal(TaskStatus.WaitingOnYou, Task(id).Status);
        Assert.False(Task(id).CloseWhenFinished);
        Assert.True(InOpenView(id));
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
}
