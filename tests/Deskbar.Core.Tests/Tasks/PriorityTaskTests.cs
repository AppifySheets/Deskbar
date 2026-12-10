using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Priority tasks (Deskbar task 861bbb5a, "ability to prioritize tasks, even if they're waiting on free resources or ai
// limits"): the board's rule (TaskBoard.SetPriority, TaskBoard.Close) and the file (JsonTaskStore's `priority`). The pipe's
// `task priority` is in RemoteControlTaskTests; the usage and queue rules are in UsagePaceTests, ReserveStopTests,
// BusyPauseTests and StartOrderTests.
public sealed class PriorityTaskTests : IDisposable
{
    DateTimeOffset clock = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
    static readonly Maybe<Guid> Free = Maybe<Guid>.None;
    TaskBoard board = TaskBoard.Empty;
    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-priority-" + Guid.NewGuid().ToString("N"));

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

    // Deskbar task 861bbb5a: set and clear.
    [Fact]
    public void Priority_can_be_set_and_cleared()
    {
        var id = Note("Urgent fix");

        board = board.SetPriority(id, true, clock).Value;
        Assert.True(Task(id).Priority);

        board = board.SetPriority(id, false, clock).Value;
        Assert.False(Task(id).Priority);
    }

    // Deskbar task 861bbb5a: a closed task has nothing left to start.
    [Fact]
    public void Priority_cannot_be_set_on_a_closed_task()
    {
        var id = Note("Done already");
        board = board.Close(id, clock).Value;

        Assert.True(board.SetPriority(id, true, clock).IsFailure);
    }

    // Deskbar task 861bbb5a: setting what is set returns the same board, so nothing is saved.
    [Fact]
    public void Setting_what_is_set_returns_the_same_board()
    {
        var id = Note("Plain");

        Assert.Same(board, board.SetPriority(id, false, clock).Value);

        board = board.SetPriority(id, true, clock).Value;
        Assert.Same(board, board.SetPriority(id, true, clock).Value);
    }

    // Deskbar task 861bbb5a: closing drops the mark.
    [Fact]
    public void Closing_a_task_drops_its_priority()
    {
        var id = Note("Will close");
        board = board.SetPriority(id, true, clock).Value;

        board = board.Close(id, clock).Value;

        Assert.False(Task(id).Priority);
    }

    // Deskbar task 861bbb5a: true survives a save and a load, and a task without it is written without the key.
    [Fact]
    public void Priority_survives_a_save_and_an_ordinary_task_is_written_without_the_key()
    {
        var store = new JsonTaskStore(dir);
        var service = new TaskService(store, () => clock);
        var priority = service.AddNote("Urgent", Free).Value.Id;
        service.AddNote("Plain", Free);
        var path = Path.Combine(dir, "tasks.json");

        Assert.DoesNotContain("\"priority\"", File.ReadAllText(path));

        Assert.True(service.SetPriority(priority, true).IsSuccess);

        var loaded = store.Load().Value.Tasks;
        Assert.True(loaded.Single(t => t.Id == priority).Priority);
        Assert.False(loaded.Single(t => t.Id != priority).Priority);
        Assert.Equal(1, File.ReadAllText(path).Split("\"priority\"").Length - 1);

        Assert.True(service.SetPriority(priority, false).IsSuccess);
        Assert.DoesNotContain("\"priority\"", File.ReadAllText(path));
    }
}
