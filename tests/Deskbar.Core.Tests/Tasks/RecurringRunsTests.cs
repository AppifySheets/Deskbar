using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The sweep's decision (task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, plan task 4).
// RecurringRuns.Plan is pure: the board, the clock and two questions about the machine (is a session of the task listed,
// does the folder exist) go in, a decision per task that needs one comes out. Nothing here touches a disk or a process.
public sealed class RecurringRunsTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
    static readonly Guid Ws = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    static readonly TaskRepeat Hourly = new(TaskRepeats.Parse("every 1h").Value, "sonnet", @"C:\repos\TaskSpaces");

    // A repeating task whose run was due `due` ago (negative: due later; null: no next run yet), in the given status.
    static TaskItem Repeating(TimeSpan? due = null, TaskStatus status = TaskStatus.Backlog, Maybe<string> question = default) =>
        TaskBoard.Empty.AddNote("check the deploy", Ws, Now.AddDays(-1), Guid.NewGuid()).Value.Board.Tasks.Single() with
        {
            Repeat = Hourly,
            NextRun = due is { } d ? Now - d : Maybe<DateTimeOffset>.None,
            Status = status,
            Question = question,
        };

    static IReadOnlyList<RunDecision> Plan(TaskItem task, bool running = false, bool folderExists = true) =>
        RecurringRuns.Plan(new TaskBoard([task]), Now, _ => running, _ => folderExists);

    [Fact]
    public void A_due_task_between_runs_starts_with_its_repeat()
    {
        var task = Repeating(TimeSpan.FromMinutes(1));

        var start = Assert.IsType<RunDecision.Start>(Assert.Single(Plan(task)));

        Assert.Equal(task.Id, start.TaskId);
        Assert.Equal(Hourly, start.Repeat);
    }

    [Fact]
    public void A_task_whose_run_is_later_gets_nothing() =>
        Assert.Empty(Plan(Repeating(TimeSpan.FromMinutes(-5))));

    // Deskbar-reports #118: an occurrence that finds the last run still going is dropped out loud (Overrun), not with a
    // trace line only.
    [Fact]
    public void A_due_task_with_a_listed_session_overruns() =>
        Assert.IsType<RunDecision.Overrun>(Assert.Single(Plan(Repeating(TimeSpan.Zero), running: true)));

    [Fact]
    public void A_due_task_in_progress_overruns() =>
        Assert.IsType<RunDecision.Overrun>(Assert.Single(Plan(Repeating(TimeSpan.Zero, TaskStatus.InProgress))));

    // A task waiting on its user stays quiet, even while its session is still listed: the question already says more.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_due_task_waiting_is_skipped_without_a_word(bool running) =>
        Assert.IsType<RunDecision.Skip>(Assert.Single(Plan(Repeating(TimeSpan.Zero, TaskStatus.WaitingOnYou), running)));

    // The report's case: an hourly subtask whose 07:42 run is still working when 08:42 comes. The decision carries the time
    // skipped, when the run began (the live session's first join) and the open parent to tell.
    [Fact]
    public void An_overrun_carries_the_time_skipped_the_run_start_and_the_parent()
    {
        var parent = TaskBoard.Empty.AddNote("oversee the checks", Ws, Now.AddDays(-1), Guid.NewGuid()).Value.Board.Tasks.Single();
        var began = Now.AddHours(-2);
        var task = Repeating(TimeSpan.FromMinutes(3), TaskStatus.InProgress) with
        {
            ParentId = parent.Id,
            Sessions = [new TaskSession("s1", Hourly.Folder, Now.AddMinutes(-30), Maybe<DateTimeOffset>.None) { FirstJoined = began }],
        };

        var overrun = Assert.IsType<RunDecision.Overrun>(Assert.Single(
            RecurringRuns.Plan(new TaskBoard([parent, task]), Now, _ => true, _ => true)));

        Assert.Equal(Now.AddMinutes(-3), overrun.Due);
        Assert.Equal(began, overrun.Since.Value);
        Assert.Equal(parent.Id, overrun.TellParent.Value);
    }

    // The parent hears of a run's FIRST skip only; the later skips of the same run leave their line on the thread and no
    // more. A skip note from an EARLIER run (before this run began) does not count.
    [Fact]
    public void The_parent_is_told_once_per_run()
    {
        var parent = TaskBoard.Empty.AddNote("oversee the checks", Ws, Now.AddDays(-1), Guid.NewGuid()).Value.Board.Tasks.Single();
        var began = Now.AddHours(-2);
        var note = (DateTimeOffset at) => new TaskComment(Guid.NewGuid(), Maybe.From(TaskComment.DeskbarAuthor), at,
            RecurringRuns.OverrunNote(at, Maybe.From(began), at, Utc));
        var task = Repeating(TimeSpan.Zero, TaskStatus.InProgress) with
        {
            ParentId = parent.Id,
            Sessions = [new TaskSession("s1", Hourly.Folder, began, Maybe<DateTimeOffset>.None)],
        };
        var decide = (TaskItem t) => Assert.IsType<RunDecision.Overrun>(Assert.Single(
            RecurringRuns.Plan(new TaskBoard([parent, t]), Now, _ => true, _ => true)));

        Assert.True(decide(task with { Comments = [note(began.AddHours(-5))] }).TellParent.HasValue);
        Assert.False(decide(task with { Comments = [note(Now.AddHours(-1))] }).TellParent.HasValue);
    }

    // Review of the branch: with no known start (In progress by hand with no session, a listed row of a session the board
    // already ended) there is no "this run" to count skips in, so the parent is never woken: it would be, every hour.
    [Fact]
    public void An_overrun_with_no_known_start_tells_no_task()
    {
        var parent = TaskBoard.Empty.AddNote("oversee the checks", Ws, Now.AddDays(-1), Guid.NewGuid()).Value.Board.Tasks.Single();
        var byHand = Repeating(TimeSpan.Zero, TaskStatus.InProgress) with { ParentId = parent.Id };
        var staleRow = Repeating(TimeSpan.Zero) with
        {
            ParentId = parent.Id,
            Sessions = [new TaskSession("s1", Hourly.Folder, Now.AddHours(-3), Now.AddHours(-2))],
        };

        Assert.All(RecurringRuns.Plan(new TaskBoard([parent, byHand, staleRow]), Now, t => t.Id == staleRow.Id, _ => true),
            decision =>
            {
                var overrun = Assert.IsType<RunDecision.Overrun>(decision);
                Assert.False(overrun.Since.HasValue);
                Assert.False(overrun.TellParent.HasValue);
            });
    }

    // Review of the branch: a parent that repeats itself and sleeps between its own runs is written to, not woken, since a
    // message to it would start it an unscheduled run.
    [Fact]
    public void A_parent_between_its_own_runs_is_marked_to_be_written_to()
    {
        var parent = Repeating(TimeSpan.FromMinutes(-30));
        var task = Repeating(TimeSpan.Zero, TaskStatus.InProgress) with
        {
            ParentId = parent.Id,
            Sessions = [new TaskSession("s1", Hourly.Folder, Now.AddHours(-2), Maybe<DateTimeOffset>.None)],
        };

        var overrun = Assert.IsType<RunDecision.Overrun>(Assert.Single(
            RecurringRuns.Plan(new TaskBoard([parent, task]), Now, t => t.Id == task.Id, _ => true)));

        Assert.True(parent.IsBetweenRuns);
        Assert.Equal(parent.Id, overrun.TellParent.Value);
        Assert.True(overrun.ParentBetweenRuns);
    }

    // No parent, or a closed one: the thread line is all there is.
    [Fact]
    public void An_overrun_without_an_open_parent_tells_no_task()
    {
        var closed = TaskBoard.Empty.AddNote("old overseer", Ws, Now.AddDays(-1), Guid.NewGuid()).Value.Board.Tasks.Single() with
        {
            Status = TaskStatus.Closed,
        };
        var live = new TaskSession("s1", Hourly.Folder, Now.AddHours(-2), Maybe<DateTimeOffset>.None);
        var orphan = Repeating(TimeSpan.Zero) with { Sessions = [live] };
        var underClosed = Repeating(TimeSpan.Zero) with { ParentId = closed.Id, Sessions = [live with { Id = "s2" }] };

        Assert.All(RecurringRuns.Plan(new TaskBoard([closed, orphan, underClosed]), Now, _ => true, _ => true),
            decision => Assert.False(Assert.IsType<RunDecision.Overrun>(decision).TellParent.HasValue));
    }

    // The thread line names the time skipped and how long the run has gone on, in the user's zone; a day other than
    // today's is named, so a run that went past midnight reads right.
    [Fact]
    public void The_overrun_note_names_the_times_and_the_length()
    {
        var tbilisi = TimeZoneInfo.CreateCustomTimeZone("UTC+4", TimeSpan.FromHours(4), "UTC+4", "UTC+4");

        Assert.Equal("Scheduled run of 16:00 skipped: the run that began at 13:57 is still going, 2h 03m so far.",
            RecurringRuns.OverrunNote(Now, Maybe.From(Now.AddMinutes(-123)), Now, tbilisi));
        Assert.Equal("Scheduled run of 16:00 skipped: the run that began at 15:15 is still going, 45m so far.",
            RecurringRuns.OverrunNote(Now, Maybe.From(Now.AddMinutes(-45)), Now, tbilisi));
        Assert.Equal("Scheduled run of 12:00 skipped: the run that began at Wed 22:00 is still going, 14h 00m so far.",
            RecurringRuns.OverrunNote(Now, Maybe.From(Now.AddHours(-14)), Now, Utc));
        Assert.Equal("Scheduled run of 12:00 skipped: the last run still counts as going (a session of it is listed, or it is In progress).",
            RecurringRuns.OverrunNote(Now, Maybe<DateTimeOffset>.None, Now, Utc));
    }

    // A session that merely ended (a crash, a reboot) is resumed by the keeper in its turn, so the run is still in flight.
    [Fact]
    public void A_due_task_in_progress_whose_session_merely_ended_overruns() =>
        Assert.IsType<RunDecision.Overrun>(Assert.Single(Plan(Repeating(TimeSpan.Zero, TaskStatus.InProgress) with
        {
            Sessions = [new TaskSession("s1", Hourly.Folder, Now.AddHours(-2), Now.AddHours(-1))],
        })));

    // Deskbar task cc981378: every session of the run ended by the user (or cleared, or moved to another task). Nothing
    // resumes any of them, so skipping would skip every later occurrence for good: a fresh run starts instead.
    [Fact]
    public void A_due_task_in_progress_whose_sessions_the_user_ended_starts_a_fresh_run()
    {
        var ended = new TaskSession("s1", Hourly.Folder, Now.AddHours(-2), Now.AddHours(-1)) { EndedByUserAt = Now.AddHours(-1) };
        var cleared = new TaskSession("s2", Hourly.Folder, Now.AddHours(-2), Now.AddHours(-1)) { ReplacedAt = Now.AddHours(-1) };
        var task = Repeating(TimeSpan.Zero, TaskStatus.InProgress) with { Sessions = [ended, cleared] };

        Assert.True(RecurringRuns.RunIsOver(task));
        Assert.IsType<RunDecision.Start>(Assert.Single(Plan(task)));
    }

    // Every run joins a fresh session and the earlier runs' sessions stay on the task, merely ended: only the latest says
    // whether this run can go on (review of the branch; the live overseer had a dozen such sessions).
    [Fact]
    public void A_due_task_whose_latest_session_the_user_ended_starts_despite_earlier_runs_sessions()
    {
        var earlier = new TaskSession("s0", Hourly.Folder, Now.AddHours(-5), Now.AddHours(-4));
        var ended = new TaskSession("s1", Hourly.Folder, Now.AddHours(-2), Now.AddHours(-1)) { EndedByUserAt = Now.AddHours(-1) };
        var task = Repeating(TimeSpan.Zero, TaskStatus.InProgress) with { Sessions = [earlier, ended] };

        Assert.IsType<RunDecision.Start>(Assert.Single(Plan(task)));
        // The other way round, the latest merely ended: the keeper resumes it, so the run is still in flight.
        Assert.IsType<RunDecision.Overrun>(Assert.Single(Plan(task with { Sessions = [earlier with { Joined = Now.AddHours(-1) }, ended with { Joined = Now.AddHours(-3) }] })));
    }

    [Fact]
    public void A_due_task_that_is_done_between_runs_starts() =>
        Assert.IsType<RunDecision.Start>(Assert.Single(Plan(Repeating(TimeSpan.Zero, TaskStatus.Done))));

    [Fact]
    public void A_closed_task_gets_nothing_however_late() =>
        Assert.Empty(Plan(Repeating(TimeSpan.FromDays(3), TaskStatus.Closed)));

    [Fact]
    public void A_due_task_whose_folder_is_gone_says_so_once()
    {
        var task = Repeating(TimeSpan.Zero);

        var gone = Assert.IsType<RunDecision.FolderGone>(Assert.Single(Plan(task, folderExists: false)));
        Assert.Equal(Hourly.Folder, gone.Folder);

        // Once it has said so it is waiting with the question, and the next sweep leaves it be.
        var asked = Repeating(TimeSpan.Zero, TaskStatus.WaitingOnYou, RecurringRuns.FolderGoneQuestion);
        Assert.IsType<RunDecision.Skip>(Assert.Single(Plan(asked, folderExists: false)));
    }

    [Fact]
    public void A_task_without_a_next_run_is_scheduled()
    {
        var task = Repeating();

        var schedule = Assert.IsType<RunDecision.Schedule>(Assert.Single(Plan(task)));

        Assert.Equal(task.Id, schedule.TaskId);
    }

    [Fact]
    public void Six_missed_hours_make_one_run()
    {
        var task = Repeating(TimeSpan.FromHours(6));
        var board = new TaskBoard([task]);

        Assert.IsType<RunDecision.Start>(Assert.Single(RecurringRuns.Plan(board, Now, _ => false, _ => true)));

        var after = board.RunStarted(task.Id, Now, Utc).Value;

        Assert.Empty(RecurringRuns.Plan(after, Now, _ => false, _ => true));
        Assert.Equal(Now.AddHours(1), after.Tasks.Single().NextRun.Value);
    }
}
