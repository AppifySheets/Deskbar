using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Evergreen tasks (Deskbar task 8e5b3ab2, "evergreen tasks - they shouldn't close or offer me such an option"): the board's
// rule (TaskBoard.SetEvergreen, MarkDone, SetStatus, SetCloseWhenFinished, Close), the subtask wait (SubtaskWait), the quiet
// rule (StalledTasks) and the file (JsonTaskStore's `evergreen`).
public sealed class EvergreenTaskTests : IDisposable
{
    DateTimeOffset clock = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
    static readonly Maybe<Guid> Free = Maybe<Guid>.None;
    TaskBoard board = TaskBoard.Empty;
    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-evergreen-" + Guid.NewGuid().ToString("N"));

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

    TaskItem Task(Guid id) => board.Tasks.Single(t => t.Id == id);

    [Fact]
    public void Evergreen_can_be_set_and_cleared_and_setting_what_is_set_returns_the_same_board()
    {
        var id = Note("Hourly round");

        Assert.Same(board, board.SetEvergreen(id, false, clock).Value);
        board = board.SetEvergreen(id, true, clock).Value;
        Assert.True(Task(id).Evergreen);
        Assert.Same(board, board.SetEvergreen(id, true, clock).Value);

        board = board.SetEvergreen(id, false, clock).Value;
        Assert.False(Task(id).Evergreen);
    }

    [Fact]
    public void Evergreen_cannot_be_set_on_a_closed_task_but_can_be_cleared()
    {
        var id = Note("Round");
        board = board.SetEvergreen(id, true, clock).Value;
        board = board.Close(id, clock).Value;

        // Closing keeps the mark, so an Undo of the close brings back an evergreen task; it can still come off.
        Assert.True(Task(id).Evergreen);
        board = board.SetEvergreen(id, false, clock).Value;
        Assert.False(Task(id).Evergreen);
        Assert.True(board.SetEvergreen(id, true, clock).IsFailure);
    }

    // The heart of it: the session's `task done` is refused, with what to do instead, and the task stays where it was.
    [Fact]
    public void Done_is_refused_and_the_task_stays_in_progress()
    {
        var id = Note("Round");
        board = board.SetStatus(id, TaskStatus.InProgress, clock).Value;
        board = board.SetEvergreen(id, true, clock).Value;

        var done = board.MarkDone(id, clock);

        Assert.True(done.IsFailure);
        Assert.Equal(TaskBoard.EvergreenNotDone, done.Error);
        Assert.Equal(TaskStatus.InProgress, Task(id).Status);
    }

    [Fact]
    public void Done_by_hand_is_refused_too_but_other_statuses_are_not()
    {
        var id = Note("Round");
        board = board.SetEvergreen(id, true, clock).Value;

        Assert.True(board.SetStatus(id, TaskStatus.Done, clock).IsFailure);
        Assert.True(board.SetStatus(id, TaskStatus.WaitingOnYou, clock).IsSuccess);
        Assert.True(board.SetStatus(id, TaskStatus.Backlog, clock).IsSuccess);
    }

    // Petre: "let it still be closeable from the menu". Every close goes through TaskBoard.Close, which evergreen leaves be.
    [Fact]
    public void Close_still_works()
    {
        var id = Note("Round");
        board = board.SetEvergreen(id, true, clock).Value;

        board = board.Close(id, clock).Value;

        Assert.Equal(TaskStatus.Closed, Task(id).Status);
    }

    [Fact]
    public void Close_when_finished_is_refused_and_an_earlier_mark_goes_when_evergreen_goes_on()
    {
        var id = Note("Round");
        board = board.SetCloseWhenFinished(id, true).Value;

        board = board.SetEvergreen(id, true, clock).Value;

        Assert.False(Task(id).CloseWhenFinished);
        Assert.True(board.SetCloseWhenFinished(id, true).IsFailure);
        // Clearing is always allowed.
        Assert.True(board.SetCloseWhenFinished(id, false).IsSuccess);
    }

    // The screenshot: a standing task Claude had marked Done. Marking it evergreen puts it back In progress.
    [Fact]
    public void A_done_task_marked_evergreen_goes_back_in_progress()
    {
        var id = Note("Round");
        board = board.SetStatus(id, TaskStatus.Done, clock).Value;

        board = board.SetEvergreen(id, true, clock).Value;

        Assert.Equal(TaskStatus.InProgress, Task(id).Status);
        Assert.True(Task(id).Evergreen);
    }

    [Fact]
    public void An_evergreen_parent_never_waits_for_its_subtasks_and_an_evergreen_subtask_never_holds_its_parent()
    {
        var parent = Note("Parent");
        var child = Note("Child");
        board = board.SetParent(child, Maybe<Guid>.From(parent), clock).Value;

        // An evergreen parent: its done is refused for being evergreen, never turned into a wait for the child.
        board = board.SetEvergreen(parent, true, clock).Value;
        Assert.False(SubtaskWait.HoldsDone(board, parent));
        board = board.SetEvergreen(parent, false, clock).Value;
        Assert.True(SubtaskWait.HoldsDone(board, parent));

        // An evergreen child never finishes, so it does not hold the parent's done, as a repeating one does not.
        board = board.SetEvergreen(child, true, clock).Value;
        Assert.Empty(SubtaskWait.Unfinished(board, parent));
        Assert.True(board.MarkDone(parent, clock).IsSuccess);
    }

    [Fact]
    public void Turning_evergreen_on_drops_a_subtask_wait_and_its_line()
    {
        var parent = Note("Parent");
        var child = Note("Child");
        board = board.SetParent(child, Maybe<Guid>.From(parent), clock).Value;
        board = board.WaitForSubtasks(parent, clock).Value;
        Assert.Equal(SubtaskWait.Line, Task(parent).StatusLine);

        board = board.SetEvergreen(parent, true, clock).Value;

        Assert.False(Task(parent).WaitsForSubtasks);
        Assert.Equal("", Task(parent).StatusLine);
    }

    [Fact]
    public void Evergreen_survives_a_save_and_an_ordinary_task_is_written_without_the_key()
    {
        var store = new JsonTaskStore(dir);
        var service = new TaskService(store, () => clock);
        var evergreen = service.AddNote("Round", Free).Value.Id;
        service.AddNote("Plain", Free);
        var path = Path.Combine(dir, "tasks.json");

        Assert.DoesNotContain("\"evergreen\"", File.ReadAllText(path));

        Assert.True(service.SetEvergreen(evergreen, true).IsSuccess);

        var loaded = store.Load().Value.Tasks;
        Assert.True(loaded.Single(t => t.Id == evergreen).Evergreen);
        Assert.False(loaded.Single(t => t.Id != evergreen).Evergreen);

        Assert.True(service.SetEvergreen(evergreen, false).IsSuccess);
        Assert.DoesNotContain("\"evergreen\"", File.ReadAllText(path));
    }

    // TaskService.MarkDone must not turn the refusal into "waits for its subtasks" (the screenshot's "Finished. Waits for its
    // open subtask" came from a Done parent): the refusal is the answer, and the task is untouched.
    [Fact]
    public void The_service_refuses_done_without_marking_a_subtask_wait()
    {
        var store = new JsonTaskStore(dir);
        var service = new TaskService(store, () => clock);
        var parent = service.AddNote("Round", Free).Value.Id;
        var child = service.AddNote("Piece", Free).Value.Id;
        Assert.True(service.SetParent(child, Maybe<Guid>.From(parent)).IsSuccess);
        Assert.True(service.SetEvergreen(parent, true).IsSuccess);

        var done = service.MarkDone(parent);

        Assert.True(done.IsFailure);
        Assert.Equal(TaskBoard.EvergreenNotDone, done.Error);
        Assert.False(service.Board.Tasks.Single(t => t.Id == parent).WaitsForSubtasks);
    }
    // Review finding 1: a batch's Done finishes its subtasks, but never an evergreen one.
    [Fact]
    public void A_batch_done_leaves_an_evergreen_subtask_open()
    {
        var batch = Note("Batch");
        var child = Note("Standing piece");
        board = board.SetParent(child, Maybe<Guid>.From(batch), clock).Value;
        board = board.SetBatch(batch, true, clock).Value;
        board = board.SetStatus(child, TaskStatus.InProgress, clock).Value;
        board = board.SetEvergreen(child, true, clock).Value;

        board = board.MarkDone(batch, clock).Value;

        Assert.Equal(TaskStatus.Done, Task(batch).Status);
        Assert.Equal(TaskStatus.InProgress, Task(child).Status);
    }

    // Review finding 2: taking the repeat off an evergreen task between runs leaves it open, not Done.
    [Fact]
    public void Clearing_the_repeat_of_an_evergreen_task_between_runs_puts_it_in_progress()
    {
        var id = Note("Round");
        var zone = TimeZoneInfo.Utc;
        board = board.SetRepeat(id, new TaskRepeat(TaskRepeats.Parse("every 1h").Value, "sonnet", @"C:\repos\TaskSpaces"), clock, zone).Value;
        board = board.SetEvergreen(id, true, clock).Value;
        // A run's done between runs (the repeat's own path) puts it in Backlog until the next run.
        board = board.MarkDone(id, clock, zone).Value;
        Assert.True(Task(id).IsBetweenRuns);

        board = board.ClearRepeat(id, clock).Value;

        Assert.Equal(TaskStatus.InProgress, Task(id).Status);
        Assert.False(Task(id).Repeat.HasValue);
    }
}
