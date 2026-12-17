using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// TaskPickup decides which of Claude's backlog tasks Deskbar starts by itself (Deskbar task 54139aa1). Each test is a
// board and the titles pickup would start, in the order it would start them.
public class TaskPickupTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    // A Claude task in the backlog that never had a session, the kind pickup starts; `rank` is its place in its quadrant.
    static TaskItem Claudes(string title, double rank = 0, int createdMinutesAgo = 60) =>
        new(Guid.NewGuid(), title, Maybe<Guid>.None, TaskStatus.Backlog, "", Maybe<string>.None, Now.AddMinutes(-createdMinutesAgo),
            Now.AddMinutes(-createdMinutesAgo), Now.AddMinutes(-createdMinutesAgo), [], Array.Empty<TaskComment>())
        { Assignee = Assignee.Claude, Rank = rank };

    static TaskSession Live(string id) => new(id, @"E:\repos\X", Now.AddHours(-1), Maybe<DateTimeOffset>.None);
    static TaskSession Ended(string id) => new(id, @"E:\repos\X", Now.AddHours(-2), Now.AddHours(-1));

    static IReadOnlyList<string> Picked(params TaskItem[] tasks) =>
        TaskPickup.Candidates(new TaskBoard(tasks)).Select(task => task.Title).ToList();

    [Fact]
    public void A_claude_task_with_no_session_in_the_backlog_is_picked_up()
    {
        Assert.Equal(["filed"], Picked(Claudes("filed")));
    }

    [Fact]
    public void A_note_of_the_users_is_never_picked_up()
    {
        // "my tasks are notes, not tasks, let's differentiate": treat hernia, a declaration.
        Assert.Empty(Picked(Claudes("treat hernia") with { Assignee = Assignee.Me }));
    }

    [Fact]
    public void A_task_that_had_a_session_or_is_not_in_the_backlog_is_left_alone()
    {
        Assert.Empty(Picked(
            Claudes("had one") with { Sessions = [Ended("s1")] },
            Claudes("waiting on him") with { Status = TaskStatus.WaitingOnYou },
            Claudes("in progress") with { Status = TaskStatus.InProgress },
            Claudes("done") with { Status = TaskStatus.Done },
            Claudes("closed") with { Status = TaskStatus.Closed }));
    }

    [Fact]
    public void A_held_snoozed_recurring_or_already_queued_task_is_left_alone()
    {
        Assert.Empty(Picked(
            Claudes("held") with { StatusLine = ReserveStop.HeldLine },
            Claudes("snoozed") with { SnoozedUntil = Now.AddHours(3) },
            Claudes("recurring") with { Repeat = new TaskRepeat(new RepeatSchedule.Daily(new TimeOnly(9, 0)), "sonnet", @"E:\repos\X") },
            Claudes("queued") with { StatusLine = UsagePace.StartQueuedLine + "3 task sessions are running" }));
    }

    [Fact]
    public void A_task_whose_line_says_it_was_skipped_for_its_folder_is_tried_again()
    {
        Assert.Equal(["no folder"], Picked(Claudes("no folder") with { StatusLine = TaskPickup.NoFolderLine }));
    }

    [Fact]
    public void Tasks_go_in_board_order_quadrant_I_first_then_the_users_order()
    {
        var picked = Picked(
            Claudes("IV second", rank: 2),
            Claudes("IV first", rank: 1),
            Claudes("I", rank: 5) with { Important = true, Urgent = true });

        Assert.Equal(["I", "IV first", "IV second"], picked);
    }

    [Fact]
    public void A_filed_task_waits_while_the_task_it_was_filed_from_is_being_worked_on()
    {
        // The operator-thread case: the filing session went on to fix most of what it filed itself.
        var filer = Claudes("operator thread reports") with { Status = TaskStatus.InProgress, Sessions = [Live("s1")] };
        var filed = Claudes("messages page counters") with { Related = [filer.Id] };

        Assert.Empty(Picked(filer, filed));
    }

    [Fact]
    public void A_filed_task_goes_once_its_filer_hands_back_or_its_session_is_gone()
    {
        var handedBack = Claudes("handed back") with { Status = TaskStatus.WaitingOnYou, Sessions = [Live("s1")] };
        var abandoned = Claudes("abandoned") with { Status = TaskStatus.InProgress, Sessions = [Ended("s2")] };
        var fromHandedBack = Claudes("from handed back", rank: 1) with { Related = [handedBack.Id] };
        var fromAbandoned = Claudes("from abandoned", rank: 2) with { Related = [abandoned.Id] };

        Assert.Equal(["from handed back", "from abandoned"], Picked(handedBack, abandoned, fromHandedBack, fromAbandoned));
    }

    [Fact]
    public void A_subtask_waits_for_its_parent_and_for_its_older_siblings()
    {
        // The GPH warehouse phases: filed in order, each building on the one before.
        var parent = Claudes("warehouse") with { Status = TaskStatus.WaitingOnYou };
        var first = Claudes("phase 1a", rank: 3, createdMinutesAgo: 30) with { ParentId = parent.Id };
        var second = Claudes("phase 1c", rank: 1, createdMinutesAgo: 20) with { ParentId = parent.Id };
        var third = Claudes("phase 2", rank: 2, createdMinutesAgo: 10) with { ParentId = parent.Id };

        Assert.Equal(["phase 1a"], Picked(parent, first, second, third));
        // Phase 1a finished: 1c goes next, 2 still waits.
        Assert.Equal(["phase 1c"], Picked(parent, first with { Status = TaskStatus.Done }, second, third));
        // The parent worked on again holds them all.
        Assert.Empty(Picked(parent with { Status = TaskStatus.InProgress, Sessions = [Live("s1")] }, first, second, third));
    }

    [Fact]
    public void An_older_sibling_nobody_will_start_does_not_hold_the_next_one_back()
    {
        // A note of his, a held task, or one left for a start by hand is not worked on, so it holds nothing back.
        var parent = Claudes("parent") with { Status = TaskStatus.WaitingOnYou };
        var note = Claudes("his note", createdMinutesAgo: 30) with { ParentId = parent.Id, Assignee = Assignee.Me };
        var held = Claudes("held", createdMinutesAgo: 25) with { ParentId = parent.Id, StatusLine = ReserveStop.HeldLine };
        var byHand = Claudes("by hand", createdMinutesAgo: 20) with { ParentId = parent.Id, StartsByHand = true };
        var next = Claudes("next", createdMinutesAgo: 10) with { ParentId = parent.Id };

        Assert.Equal(["next"], Picked(parent, note, held, byHand, next));
    }

    [Fact]
    public void An_older_recurring_sibling_that_has_run_does_not_hold_the_next_one_back()
    {
        // Deskbar task a9e0a070: the overseer's recurring "Hourly data check" had sessions from its runs and goes back to
        // the backlog between them, so it never finishes. It held the voice player subtask filed beside it back all day.
        var parent = Claudes("overseer") with { Status = TaskStatus.InProgress, Sessions = [Ended("s0")] };
        var hourly = Claudes("hourly data check", createdMinutesAgo: 3000) with
        {
            ParentId = parent.Id,
            Sessions = [Ended("s1"), Ended("s2")],
            Repeat = new TaskRepeat(new RepeatSchedule.Daily(new TimeOnly(9, 0)), "sonnet", @"E:\repos\X"),
        };
        var voice = Claudes("voice player too narrow", createdMinutesAgo: 300) with { ParentId = parent.Id };

        Assert.Equal(["voice player too narrow"], Picked(parent, hourly, voice));
    }

    [Fact]
    public void A_subtask_left_for_a_start_by_hand_is_not_picked_up()
    {
        // `task subtask --no-start`: the user asked for the piece to wait.
        Assert.Empty(Picked(Claudes("wait for me") with { StartsByHand = true }));
    }

    [Fact]
    public void A_subtask_of_a_batch_is_left_to_its_parents_session()
    {
        var batch = Claudes("batch") with { Batch = true, Status = TaskStatus.WaitingOnYou };

        Assert.Empty(Picked(batch, Claudes("part") with { ParentId = batch.Id }));
    }

    // SAY WHY IT WAITS (Deskbar task 33dbf200): a held task's status line names the task pickup waits for, and the line
    // goes once the hold lifts. Never over a line pickup did not write.
    static Maybe<string> Wanted(TaskItem task, params TaskItem[] others) =>
        TaskPickup.WantedLine(new TaskBoard([task, .. others]), task);

    [Fact]
    public void A_task_held_for_a_related_task_being_worked_on_says_whom_it_waits_for()
    {
        // The iam.ge case: a report task the filer linked to the open width sweep sat with an empty line for an hour.
        var sweep = Claudes("go through all pages, resize them to different sizes and catch what breaks") with { Status = TaskStatus.InProgress, Sessions = [Live("s1")] };
        var report = Claudes("Thread page head and reply buttons crowd a phone") with { Related = [sweep.Id] };

        var line = Wanted(report, sweep);

        Assert.True(line.HasValue);
        Assert.StartsWith(TaskPickup.WaitsLinePrefix + "\"go through all pages", line.Value);
        Assert.True(TaskPickup.IsPickupLine(line.Value));
        // Written once: the same line again changes nothing.
        Assert.Equal(Maybe<string>.None, Wanted(report with { StatusLine = line.Value }, sweep));
    }

    [Fact]
    public void A_subtask_held_for_an_older_sibling_names_the_oldest()
    {
        var parent = Claudes("warehouse") with { Status = TaskStatus.WaitingOnYou };
        var first = Claudes("phase 1a", createdMinutesAgo: 30) with { ParentId = parent.Id };
        var second = Claudes("phase 1c", createdMinutesAgo: 20) with { ParentId = parent.Id };
        var third = Claudes("phase 2", createdMinutesAgo: 10) with { ParentId = parent.Id };

        Assert.Equal(TaskPickup.WaitsLine(first), Wanted(third, parent, first, second).GetValueOrDefault(""));
        // The oldest needs no line: it is not held.
        Assert.Equal(Maybe<string>.None, Wanted(first, parent, second, third));
    }

    [Fact]
    public void The_line_goes_once_the_hold_lifts_or_the_task_is_started()
    {
        var sweep = Claudes("sweep") with { Status = TaskStatus.InProgress, Sessions = [Live("s1")] };
        var report = Claudes("report") with { Related = [sweep.Id], StatusLine = TaskPickup.WaitsLine(sweep) };

        Assert.Equal("", Wanted(report, sweep with { Status = TaskStatus.WaitingOnYou }).GetValueOrDefault("unchanged"));
        Assert.Equal("", Wanted(report with { Status = TaskStatus.InProgress, Sessions = [Live("s2")] }, sweep).GetValueOrDefault("unchanged"));
    }

    [Fact]
    public void A_line_pickup_did_not_write_is_never_touched()
    {
        var sweep = Claudes("sweep") with { Status = TaskStatus.InProgress, Sessions = [Live("s1")] };

        Assert.Equal(Maybe<string>.None, Wanted(Claudes("report") with { Related = [sweep.Id], StatusLine = "a session's own words" }, sweep));
        Assert.Equal(Maybe<string>.None, Wanted(Claudes("free") with { StatusLine = "his note" }));
        // A task pickup does not hold keeps its empty line.
        Assert.Equal(Maybe<string>.None, Wanted(Claudes("free")));
    }

    [Fact]
    public void A_held_task_with_the_waits_line_still_starts_once_free()
    {
        var sweep = Claudes("sweep") with { Status = TaskStatus.Done };

        Assert.Equal(["report"], Picked(sweep, Claudes("report") with { Related = [sweep.Id], StatusLine = TaskPickup.WaitsLine(sweep) }));
    }

    [Fact]
    public void A_long_holder_title_is_cut_short()
    {
        var line = TaskPickup.WaitsLine(Claudes(new string('x', 100)));

        Assert.Contains(new string('x', 39) + "\u2026", line);
        Assert.DoesNotContain(new string('x', 40), line);
    }

    [Fact]
    public void A_session_joining_turns_a_pickup_line_into_the_working_line()
    {
        Assert.Equal(WorkingLine.Line, WorkingLine.For(TaskPickup.WaitsLine(Claudes("sweep"))).GetValueOrDefault(""));
        Assert.Equal(WorkingLine.Line, WorkingLine.For(TaskPickup.NoFolderLine).GetValueOrDefault(""));
    }
}
