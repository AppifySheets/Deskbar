using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// A parent waits for its subtasks (Deskbar task a23a93e4, SubtaskWait's header): `task done` on a parent with an
// unfinished subtask is refused and leaves the waiting line, StalledTasks leaves such a parent alone, and the last subtask
// to turn Done or closed wakes the parent's session through the watch nudges.
public sealed class SubtaskWaitTests
{
    DateTimeOffset clock = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    readonly MemoryStore store = new();
    readonly Guid ws = Guid.NewGuid();

    static TaskSession Session(string id, DateTimeOffset at) => new(id, @"C:\repos\TaskSpaces", at, Maybe<DateTimeOffset>.None);

    // A Claude parent (session "p") with two subtasks, each with a session of its own, so either can mark itself Done.
    (TaskService Service, TaskItem Parent, TaskItem First, TaskItem Second) Family()
    {
        var s = new TaskService(store, () => clock);
        var parent = s.Create("Parent", ws, Session("p", clock)).Value;
        var first = s.Create("First piece", ws, Session("a", clock)).Value;
        var second = s.Create("Second piece", ws, Session("b", clock)).Value;
        s.SetParent(first.Id, parent.Id);
        s.SetParent(second.Id, parent.Id);
        return (s, parent, first, second);
    }

    static TaskItem Get(TaskService s, Guid id) => s.Board.Tasks.Single(t => t.Id == id);

    // --- Done waits ------------------------------------------------------------------------------

    [Fact]
    public void Done_on_a_parent_with_an_unfinished_subtask_is_refused_and_names_it()
    {
        var (s, parent, first, _) = Family();
        s.MarkDone(first.Id);

        var done = s.MarkDone(parent.Id);

        Assert.True(done.IsFailure);
        Assert.Contains("\"Second piece\"", done.Error);
        Assert.DoesNotContain("First piece", done.Error);
        Assert.Equal(TaskStatus.InProgress, Get(s, parent.Id).Status);
    }

    [Fact]
    public void A_refused_done_puts_the_waiting_line_on_the_parent()
    {
        var (s, parent, _, _) = Family();

        s.MarkDone(parent.Id);

        Assert.Equal(SubtaskWait.Line, Get(s, parent.Id).StatusLine);
    }

    [Fact]
    public void Done_goes_through_once_every_subtask_is_done_or_closed()
    {
        var (s, parent, first, second) = Family();
        s.MarkDone(first.Id);
        s.MarkDone(second.Id);
        Assert.True(s.Close(second.Id).IsSuccess);

        Assert.True(s.MarkDone(parent.Id).IsSuccess);
        Assert.Equal(TaskStatus.Done, Get(s, parent.Id).Status);
    }

    [Fact]
    public void A_task_with_no_subtasks_marks_done_as_before()
    {
        var s = new TaskService(store, () => clock);
        var task = s.Create("Alone", ws, Session("p", clock)).Value;

        Assert.True(s.MarkDone(task.Id).IsSuccess);
        Assert.Equal("", Get(s, task.Id).StatusLine);
    }

    // --- the last one nudges ---------------------------------------------------------------------

    [Fact]
    public void The_last_subtask_turning_done_wakes_the_parent_once()
    {
        var (s, parent, first, second) = Family();
        var heard = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(heard.Add);

        s.MarkDone(first.Id);
        Assert.Empty(heard);

        s.MarkDone(second.Id);
        var nudge = Assert.Single(heard);
        Assert.Equal(parent.Id, nudge.TaskId);
        Assert.Equal(WakeReason.SubtasksFinished, nudge.Reason);
        Assert.Contains("\"First piece\"", nudge.Text);
        Assert.Contains("\"Second piece\"", nudge.Text);

        // Closing a subtask that was already Done finishes nothing new.
        s.Close(second.Id);
        Assert.Single(heard);
    }

    [Fact]
    public void A_subtask_closed_by_hand_counts_as_finished()
    {
        var s = new TaskService(store, () => clock);
        var parent = s.Create("Parent", ws, Session("p", clock)).Value;
        var note = s.AddNote("Buy the cable", ws, parent: parent.Id).Value;
        var heard = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(heard.Add);

        Assert.True(s.Close(note.Id).IsSuccess);

        Assert.Equal(parent.Id, Assert.Single(heard).TaskId);
    }

    [Fact]
    public void A_subtask_moved_out_finishes_nothing()
    {
        var (s, _, first, second) = Family();
        s.MarkDone(first.Id);
        var heard = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(heard.Add);

        s.SetParent(second.Id, Maybe<Guid>.None);

        Assert.Empty(heard);
    }

    [Fact]
    public void A_snoozed_parent_is_not_woken()
    {
        var (s, parent, first, second) = Family();
        s.MarkDone(first.Id);
        Assert.True(s.Snooze(parent.Id, clock.AddHours(3)).IsSuccess);
        var heard = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(heard.Add);

        s.MarkDone(second.Id);

        Assert.Empty(heard);
    }

    [Fact]
    public void A_parent_without_a_session_or_already_done_is_not_woken()
    {
        var s = new TaskService(store, () => clock);
        var note = s.AddNote("Petre's own parent", ws).Value;
        var child = s.Create("Child", ws, Session("a", clock)).Value;
        s.SetParent(child.Id, note.Id);
        var heard = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(heard.Add);

        s.MarkDone(child.Id);

        Assert.Empty(heard);
    }

    // --- StalledTasks leaves a waiting parent alone ------------------------------------------------

    [Fact]
    public void A_parent_waiting_for_its_subtasks_is_not_asked_when_quiet()
    {
        var (s, parent, _, _) = Family();
        s.MarkDone(parent.Id);
        var none = new HashSet<string>();

        var step = StalledTasks.Step(s.Board, none, none, ImmutableDictionary<Guid, DateTimeOffset>.Empty, clock.AddMinutes(30));

        Assert.DoesNotContain(parent.Id, step.Nudge);
    }

    [Fact]
    public void A_waiting_parent_that_rewrites_its_line_still_waits()
    {
        var (s, parent, _, _) = Family();
        s.MarkDone(parent.Id);
        s.SetStatusLine(parent.Id, "Waiting on the two subtask pull requests");
        var none = new HashSet<string>();

        var step = StalledTasks.Step(s.Board, none, none, ImmutableDictionary<Guid, DateTimeOffset>.Empty, clock.AddMinutes(30));

        Assert.True(Get(s, parent.Id).WaitsForSubtasks);
        Assert.DoesNotContain(parent.Id, step.Nudge);
    }

    [Fact]
    public void A_waiting_parent_is_woken_when_its_last_subtask_is_moved_away()
    {
        var (s, parent, first, second) = Family();
        s.MarkDone(first.Id);
        s.MarkDone(parent.Id);
        var heard = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(heard.Add);

        s.SetParent(second.Id, Maybe<Guid>.None);

        Assert.Equal(parent.Id, Assert.Single(heard).TaskId);
    }

    [Fact]
    public void Done_after_the_wait_clears_the_mark()
    {
        var (s, parent, first, second) = Family();
        s.MarkDone(parent.Id);
        s.MarkDone(first.Id);
        s.MarkDone(second.Id);

        Assert.True(s.MarkDone(parent.Id).IsSuccess);
        Assert.False(Get(s, parent.Id).WaitsForSubtasks);
    }

    [Fact]
    public void The_wait_mark_is_stored()
    {
        var dir = Path.Combine(Path.GetTempPath(), "deskbar-subtaskwait-" + Guid.NewGuid().ToString("N"));
        try
        {
            var json = new JsonTaskStore(dir);
            var (s, parent, _, _) = Family();
            s.MarkDone(parent.Id);
            Assert.True(json.Save(s.Board).IsSuccess);

            var loaded = json.Load().Value.Tasks;

            Assert.True(loaded.Single(t => t.Id == parent.Id).WaitsForSubtasks);
            Assert.False(loaded.Single(t => t.Id != parent.Id && t.Title == "First piece").WaitsForSubtasks);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_parent_with_the_line_but_every_subtask_finished_is_asked_as_usual()
    {
        var (s, parent, first, second) = Family();
        s.MarkDone(parent.Id);
        s.MarkDone(first.Id);
        s.MarkDone(second.Id);
        var none = new HashSet<string>();

        var step = StalledTasks.Step(s.Board, none, none, ImmutableDictionary<Guid, DateTimeOffset>.Empty, clock.AddMinutes(30));

        Assert.Contains(parent.Id, step.Nudge);
    }

    // --- A subtask in flight holds the parent too (Deskbar task 9169f018, report #79) ----------------

    // The parent never ran `task done`: it set a line and stopped while its subtasks' sessions work.
    [Fact]
    public void A_parent_whose_subtask_has_a_live_session_is_not_asked_without_a_refused_done()
    {
        var (s, parent, _, _) = Family();
        s.SetStatusLine(parent.Id, "Waiting on the subtasks");
        var none = new HashSet<string>();

        var step = StalledTasks.Step(s.Board, none, none, ImmutableDictionary<Guid, DateTimeOffset>.Empty, clock.AddMinutes(30));

        Assert.False(Get(s, parent.Id).WaitsForSubtasks);
        Assert.DoesNotContain(parent.Id, step.Nudge);
    }

    // A subtask with no live session and nothing queued is work nobody is doing: the parent is asked as usual.
    [Fact]
    public void A_parent_whose_only_unfinished_subtask_nobody_works_on_is_asked_as_usual()
    {
        var s = new TaskService(store, () => clock);
        var parent = s.Create("Parent", ws, Session("p", clock)).Value;
        var idle = s.AddNote("Idle piece", ws, parent: parent.Id).Value;
        var none = new HashSet<string>();

        var step = StalledTasks.Step(s.Board, none, none, ImmutableDictionary<Guid, DateTimeOffset>.Empty, clock.AddMinutes(30));

        Assert.False(SubtaskWait.InFlight(Get(s, idle.Id)));
        Assert.Contains(parent.Id, step.Nudge);
    }

    // A subtask whose start waits in the queue (no session yet, Deskbar's "Waits to start:" line) is in flight.
    [Fact]
    public void A_parent_whose_subtask_waits_to_start_is_not_asked()
    {
        var s = new TaskService(store, () => clock);
        var parent = s.Create("Parent", ws, Session("p", clock)).Value;
        var queued = s.AddNote("Queued piece", ws, parent: parent.Id).Value;
        s.SetStatusLine(queued.Id, UsagePace.StartQueuedLine + "6 task sessions are running");
        var none = new HashSet<string>();

        var step = StalledTasks.Step(s.Board, none, none, ImmutableDictionary<Guid, DateTimeOffset>.Empty, clock.AddMinutes(30));

        Assert.True(SubtaskWait.InFlight(Get(s, queued.Id)));
        Assert.DoesNotContain(parent.Id, step.Nudge);
    }

    // Once every subtask in flight is done, the parent is under the usual rules again (and NowFinished wakes it).
    [Fact]
    public void A_parent_whose_subtasks_all_finished_is_asked_again()
    {
        var (s, parent, first, second) = Family();
        s.MarkDone(first.Id);
        s.MarkDone(second.Id);
        var none = new HashSet<string>();

        Assert.False(SubtaskWait.Waits(s.Board, Get(s, parent.Id)));
        var step = StalledTasks.Step(s.Board, none, none, ImmutableDictionary<Guid, DateTimeOffset>.Empty, clock.AddMinutes(30));
        Assert.Contains(parent.Id, step.Nudge);
    }

    // --- A recurring subtask is not waited on (Deskbar task 10ba2fd2) --------------------------------

    static TaskRepeat Hourly() => new(TaskRepeats.Parse("every 1h").Value, "sonnet", @"C:\repos\TaskSpaces");

    // A Claude parent (session "p") with one recurring subtask that has run once (session "r") and sits in the backlog
    // until its next run: never Done, never closed.
    (TaskService Service, TaskItem Parent, TaskItem Recurring) RecurringFamily()
    {
        var s = new TaskService(store, () => clock);
        var parent = s.Create("Parent", ws, Session("p", clock)).Value;
        var recurring = s.Create("Hourly check", ws, Session("r", clock)).Value;
        s.SetParent(recurring.Id, parent.Id);
        Assert.True(s.SetRepeat(recurring.Id, Hourly()).IsSuccess);
        // Its run ends: a recurring task's Done goes back to the backlog until the next run, not Done.
        Assert.True(s.MarkDone(recurring.Id).IsSuccess);
        Assert.NotEqual(TaskStatus.Done, Get(s, recurring.Id).Status);
        return (s, parent, recurring);
    }

    [Fact]
    public void Done_on_a_parent_whose_only_subtask_is_recurring_goes_through()
    {
        var (s, parent, recurring) = RecurringFamily();

        Assert.False(SubtaskWait.Finished(Get(s, recurring.Id)));
        Assert.Empty(SubtaskWait.Unfinished(s.Board, parent.Id));
        Assert.False(SubtaskWait.HoldsDone(s.Board, parent.Id));
        Assert.True(s.MarkDone(parent.Id).IsSuccess);
        Assert.Equal(TaskStatus.Done, Get(s, parent.Id).Status);
    }

    // Its session is still live, which would make an ordinary subtask in flight: the parent is still asked as usual.
    [Fact]
    public void A_parent_whose_only_subtask_is_recurring_does_not_wait_and_is_asked_as_usual()
    {
        var (s, parent, _) = RecurringFamily();
        var none = new HashSet<string>();

        Assert.False(SubtaskWait.Waits(s.Board, Get(s, parent.Id)));
        var step = StalledTasks.Step(s.Board, none, none, ImmutableDictionary<Guid, DateTimeOffset>.Empty, clock.AddMinutes(30));
        Assert.Contains(parent.Id, step.Nudge);
    }

    // The ordinary subtask beside the recurring one is the last thing the parent waits for: its Done wakes the parent, and
    // the nudge lists the recurring one as recurring, not done.
    [Fact]
    public void The_last_ordinary_subtask_beside_a_recurring_one_wakes_the_parent()
    {
        var (s, parent, _) = RecurringFamily();
        var piece = s.Create("One-off piece", ws, Session("a", clock)).Value;
        s.SetParent(piece.Id, parent.Id);
        Assert.True(s.MarkDone(parent.Id).IsFailure);
        var heard = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(heard.Add);

        s.MarkDone(piece.Id);

        var nudge = Assert.Single(heard);
        Assert.Equal(parent.Id, nudge.TaskId);
        Assert.Contains("\"Hourly check\"", nudge.Text);
        Assert.Contains("(recurring)", nudge.Text);
        Assert.Contains("\"One-off piece\"", nudge.Text);
        Assert.True(s.MarkDone(parent.Id).IsSuccess);
    }

    // The board kept in memory: TaskServiceTests' own fake is private to it.
    sealed class MemoryStore : ITaskStore
    {
        TaskBoard stored = TaskBoard.Empty;
        public Result<TaskBoard> Load() => stored;
        public Result Save(TaskBoard board) { stored = board; return Result.Success(); }
    }
}
