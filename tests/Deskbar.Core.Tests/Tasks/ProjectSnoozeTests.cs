using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Snoozing a project with all its tasks (Deskbar task c6dc34b6, Petre: "make orgs snoozable, along with all their tasks.
// i'd hide eurocredit, gepha on the weekends"). These pin the rules of ProjectSnoozes (the weekend window, which end wins,
// Wake now skipping the weekend, the sweep's first and later passes) and of the board's side (TaskBoard.SnoozeProject,
// WakeProject, and the Woken exception: a task asleep with its project stays hidden when its session asks).
public sealed class ProjectSnoozeTests
{
    // Every time here is on a UTC+4 clock (Tbilisi), with no daylight saving, so the wall clock is easy to read.
    static readonly TimeSpan Plus4 = TimeSpan.FromHours(4);
    static TimeSpan OffsetAt(DateTime _) => Plus4;
    static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, Plus4);
    // December 2026: the 18th is a Friday, the 19th Saturday, the 20th Sunday, the 21st Monday.

    static readonly Guid euro = Guid.Parse("e0000000-0000-0000-0000-000000000001");
    static readonly Guid services = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    static readonly Guid other = Guid.Parse("a0000000-0000-0000-0000-000000000002");
    static readonly TaskProject project = new(euro, "EuroCredit", [services]);

    DateTimeOffset clock = At(18, 10);
    TaskBoard board = TaskBoard.Empty;

    Guid Note(string title, Guid workspace)
    {
        var id = Guid.NewGuid();
        board = board.AddNote(title, workspace, clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    Guid Claudes(string title, Guid workspace)
    {
        var id = Guid.NewGuid();
        board = board.Create(title, workspace, new TaskSession(Guid.NewGuid().ToString(), @"C:\repos\x", clock, Maybe<DateTimeOffset>.None), clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    TaskItem Get(Guid id) => board.Tasks.Single(t => t.Id == id);

    // One sweep, as the app runs it: the board takes the sleeps and wakes, the snoozes are what is saved.
    IReadOnlyDictionary<Guid, ProjectSnooze> Sweep(IReadOnlyDictionary<Guid, ProjectSnooze> snoozes)
    {
        var sweep = ProjectSnoozes.Sweep([project], snoozes, sleep => board.Takes(sleep).Count > 0, clock, OffsetAt);
        board = board.SleepProjects(sweep.Sleeps, sweep.Wakes, clock);
        return sweep.Snoozes;
    }

    // --- the weekend window -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(18, 23, false)] // Friday night: not yet
    [InlineData(19, 0, true)]   // Saturday 00:00
    [InlineData(20, 15, true)]  // Sunday afternoon
    [InlineData(21, 8, true)]   // Monday 08:00, before the morning hour
    [InlineData(21, 9, false)]  // Monday 09:00: awake again
    [InlineData(22, 3, false)]  // Tuesday
    public void The_weekend_runs_from_Saturday_midnight_to_Monday_morning(int day, int hour, bool asleep)
    {
        var end = ProjectSnoozes.WeekendEnd(At(day, hour), OffsetAt);
        Assert.Equal(asleep, end.HasValue);
        if (asleep) Assert.Equal(At(21, 9), end.Value);
    }

    [Fact]
    public void The_later_end_wins_and_Wake_now_skips_only_this_weekend()
    {
        var snooze = new ProjectSnooze(Weekends: true);
        Assert.Equal(At(21, 9), ProjectSnoozes.SleepsUntil(snooze, At(19, 12), OffsetAt).Value);
        // A once-only time past the weekend wins over it.
        Assert.Equal(At(22, 9), ProjectSnoozes.SleepsUntil(ProjectSnoozes.Snoozed(snooze, At(22, 9)), At(19, 12), OffsetAt).Value);

        // With the switch off, Wake now skips no weekend, so turning it on later that weekend still puts it to sleep.
        Assert.Null(ProjectSnoozes.Woken(new ProjectSnooze(Until: At(22, 9)), At(19, 12), OffsetAt).Skip);
        var woken = ProjectSnoozes.Woken(snooze, At(19, 12), OffsetAt);
        Assert.True(woken.Weekends);
        Assert.False(ProjectSnoozes.SleepsUntil(woken, At(20, 12), OffsetAt).HasValue);
        // Next weekend it sleeps again.
        Assert.Equal(At(28, 9), ProjectSnoozes.SleepsUntil(woken, At(26, 1), OffsetAt).Value);
    }

    // --- the tasks ----------------------------------------------------------------------------------------------------

    [Fact]
    public void A_sleeping_project_takes_its_open_tasks_and_only_its_own()
    {
        var mine = Note("credit report", services);
        var working = Claudes("proxy", services);
        var elsewhere = Note("groceries", other);

        clock = At(19, 0, 1);
        Sweep(new Dictionary<Guid, ProjectSnooze> { [euro] = new(Weekends: true) });

        Assert.Equal(At(21, 9), Get(mine).SnoozedUntil.Value);
        Assert.Equal(euro, Get(mine).SleepsWithProject.Value);
        // A task in progress goes too: the org is put away for the weekend.
        Assert.True(Get(working).IsSnoozed);
        Assert.False(Get(elsewhere).IsSnoozed);
    }

    [Fact]
    public void A_question_on_a_task_asleep_with_its_project_does_not_wake_it_but_one_snoozed_alone_still_wakes()
    {
        var withProject = Claudes("proxy", services);
        var alone = Claudes("alone", other);
        board = board.Snooze(alone, clock.AddDays(3), clock).Value;
        Sweep(new Dictionary<Guid, ProjectSnooze> { [euro] = new(Until: clock.AddDays(3)) });

        board = board.Ask(withProject, "which bank?", clock).Value;
        board = board.Ask(alone, "which bank?", clock).Value;

        Assert.Equal(TaskStatus.WaitingOnYou, Get(withProject).Status);
        Assert.True(Get(withProject).IsSnoozed);
        Assert.False(Get(alone).IsSnoozed);
    }

    [Fact]
    public void A_task_woken_by_hand_stays_awake_and_a_new_task_joins_the_sleep()
    {
        var first = Note("first", services);
        var snoozes = Sweep(new Dictionary<Guid, ProjectSnooze> { [euro] = new(Until: clock.AddDays(1)) });
        board = board.Wake(first, clock).Value;
        clock = clock.AddMinutes(5);
        var later = Note("later", services);

        snoozes = Sweep(snoozes);

        Assert.False(Get(first).IsSnoozed);
        Assert.True(Get(later).IsSnoozed);
        Assert.Equal(euro, Get(later).SleepsWithProject.Value);

        // The new one woken by hand stays awake too (review finding).
        clock = clock.AddMinutes(1);
        board = board.Wake(later, clock).Value;
        clock = clock.AddSeconds(30);
        Sweep(snoozes);
        Assert.False(Get(later).IsSnoozed);
    }

    [Fact]
    public void A_subtask_woken_with_its_parent_loses_the_project_mark()
    {
        var parent = Note("parent", services);
        var child = Note("child", services);
        board = board.SetParent(child, parent, clock).Value;
        Sweep(new Dictionary<Guid, ProjectSnooze> { [euro] = new(Until: clock.AddDays(1)) });

        board = board.Wake(parent, clock).Value;

        Assert.False(Get(child).IsSnoozed);
        Assert.False(Get(child).SleepsWithProject.HasValue);
    }

    [Fact]
    public void Waking_the_project_wakes_what_slept_with_it_and_leaves_a_task_snoozed_on_its_own()
    {
        var slept = Note("slept", services);
        var ownLonger = Note("own", services);
        var ownUntil = clock.AddDays(10);
        board = board.Snooze(ownLonger, ownUntil, clock).Value;
        var snoozes = Sweep(new Dictionary<Guid, ProjectSnooze> { [euro] = new(Until: clock.AddDays(1)) });
        Assert.False(Get(ownLonger).SleepsWithProject.HasValue);

        snoozes = Sweep(new Dictionary<Guid, ProjectSnooze> { [euro] = ProjectSnoozes.Woken(snoozes[euro], clock, OffsetAt) });

        Assert.False(Get(slept).IsSnoozed);
        Assert.False(Get(slept).SleepsWithProject.HasValue);
        Assert.Equal(ownUntil, Get(ownLonger).SnoozedUntil.Value);
        Assert.Empty(snoozes);
    }

    [Fact]
    public void A_sweep_with_nothing_to_do_returns_the_same_board()
    {
        Note("task", services);
        var snoozes = Sweep(new Dictionary<Guid, ProjectSnooze> { [euro] = new(Until: clock.AddDays(1)) });
        var before = board;
        Sweep(snoozes);
        Assert.Same(before, board);
    }

    [Fact]
    public void The_mark_survives_the_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "deskbar-project-snooze-" + Guid.NewGuid().ToString("N"));
        try
        {
            var id = Note("kept", services);
            Sweep(new Dictionary<Guid, ProjectSnooze> { [euro] = new(Until: clock.AddDays(1)) });
            var store = new JsonTaskStore(dir);
            Assert.True(store.Save(board).IsSuccess);
            var loaded = store.Load().Value.Tasks.Single(t => t.Id == id);
            Assert.Equal(euro, loaded.SleepsWithProject.Value);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // --- tasks marked with a project id that is gone (TaskBoard.RemarkProjectSleepers) ---------------------------------

    static readonly Guid goneProject = Guid.Parse("d0000000-0000-0000-0000-000000000001");

    // A task put to sleep by hand-built marks: asleep until a day from now with the given project mark.
    Guid Asleep(string title, Guid workspace, Guid? mark)
    {
        var id = Note(title, workspace);
        board = new TaskBoard(board.Tasks.Select(t => t.Id == id
            ? t with { SnoozedUntil = clock.AddDays(1), SleepsWithProject = mark is { } m ? m : Maybe<Guid>.None }
            : t).ToArray());
        return id;
    }

    static Maybe<Guid> InEuro(Guid workspace) => workspace == services ? euro : Maybe<Guid>.None;
    static readonly IReadOnlySet<Guid> projects = new HashSet<Guid> { euro };

    // Protects: tasks that slept with an old project id (the upgrade from Settings' list) never being woken by the new one.
    [Fact]
    public void A_task_marked_with_a_gone_project_gets_the_mark_of_the_project_its_workspace_is_in()
    {
        var id = Asleep("old mark", services, goneProject);

        var moved = board.RemarkProjectSleepers(InEuro, projects);

        Assert.Equal(euro, moved.Tasks.Single(t => t.Id == id).SleepsWithProject.Value);
        Assert.Equal(Get(id).SnoozedUntil, moved.Tasks.Single(t => t.Id == id).SnoozedUntil);
    }

    // Protects: a task of a live project being re-marked.
    [Fact]
    public void A_task_marked_with_a_current_project_is_left_alone()
    {
        Asleep("current", services, euro);

        Assert.Same(board, board.RemarkProjectSleepers(InEuro, projects));
    }

    // Protects: a task whose workspace is in no project losing the only thing that wakes it (its mark and own time stay).
    [Fact]
    public void A_task_in_no_project_keeps_its_old_mark()
    {
        var id = Asleep("loose", other, goneProject);

        var moved = board.RemarkProjectSleepers(InEuro, projects);

        Assert.Equal(goneProject, moved.Tasks.Single(t => t.Id == id).SleepsWithProject.Value);
    }

    // Protects: a save and a refresh on every sweep when nothing moves.
    [Fact]
    public void Nothing_to_move_returns_the_same_board()
    {
        Note("awake", services);
        Asleep("unmarked", services, null);

        Assert.Same(board, board.RemarkProjectSleepers(InEuro, projects));
    }

    // The upgrade case end to end on the pure parts: the snooze kept its applied marks, one task still carries the old id and
    // one was woken by hand (no mark, no snooze). After the re-mark the sweep takes nothing, so the woken task stays awake.
    // Protects: the sweep putting a hand-woken task back to sleep after the migration.
    [Fact]
    public void A_task_woken_by_hand_is_not_put_back_to_sleep_after_the_remark()
    {
        clock = At(19, 0, 1);
        var until = At(21, 9);
        var marked = Asleep("still marked", services, goneProject);
        board = new TaskBoard(board.Tasks.Select(t => t.Id == marked ? t with { SnoozedUntil = until } : t).ToArray());
        var woken = Note("woken by hand", services);
        // Applied at the woken task's creation, as it would have been: a task CREATED after the last sweep joins the sleep by design.
        var applied = new ProjectSnooze(Weekends: true, AppliedUntil: until, AppliedAt: clock);

        board = board.RemarkProjectSleepers(InEuro, projects);
        var sweep = ProjectSnoozes.Sweep([project], new Dictionary<Guid, ProjectSnooze> { [euro] = applied }, sleep => board.Takes(sleep).Count > 0, clock, OffsetAt);
        board = board.SleepProjects(sweep.Sleeps, sweep.Wakes, clock);

        Assert.Equal(euro, Get(marked).SleepsWithProject.Value);
        Assert.False(Get(woken).IsSnoozed);
    }
}
