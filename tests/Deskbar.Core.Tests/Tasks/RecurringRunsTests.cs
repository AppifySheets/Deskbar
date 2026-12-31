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

    static IReadOnlyList<RunDecision> Plan(TaskItem task, RunPresence last = RunPresence.None, bool folderExists = true) =>
        RecurringRuns.Plan(new TaskBoard([task]), Now, _ => last, _ => folderExists);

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
    public void A_due_task_whose_last_run_works_overruns() =>
        Assert.IsType<RunDecision.Overrun>(Assert.Single(Plan(Repeating(TimeSpan.Zero, TaskStatus.InProgress), RunPresence.Working)));

    // Deskbar task 91dbb922 (Deskbar-reports #190, #148): a finished run's session that never closed, a run gone quiet In
    // progress and a run waiting on an answer no longer hold the schedule: the new run takes over.
    [Theory]
    [InlineData(TaskStatus.Backlog)]
    [InlineData(TaskStatus.InProgress)]
    [InlineData(TaskStatus.WaitingOnYou)]
    public void A_due_task_whose_last_run_does_nothing_is_taken_over(TaskStatus status) =>
        Assert.IsType<RunDecision.TakeOver>(Assert.Single(Plan(Repeating(TimeSpan.Zero, status), RunPresence.Idle)));

    [Theory]
    [InlineData("which branch?")]
    [InlineData(RecurringRuns.StartFailedQuestion)]
    public void An_open_question_holds_no_run_back(string question) =>
        Assert.IsType<RunDecision.Start>(Assert.Single(Plan(Repeating(TimeSpan.Zero, TaskStatus.WaitingOnYou, question))));

    [Fact]
    public void A_task_the_user_holds_is_skipped_and_its_session_left() =>
        Assert.IsType<RunDecision.Skip>(Assert.Single(Plan(
            Repeating(TimeSpan.Zero) with { StatusLine = ReserveStop.LimitsHeldLine }, RunPresence.Idle)));

    // The run before never got its turn (the cap, the usage reserve): said, and not started twice.
    [Fact]
    public void A_run_due_while_the_last_start_still_waits_is_told()
    {
        var line = UsagePace.StartQueuedLine + "8 sessions run";

        var waits = Assert.IsType<RunDecision.StartWaits>(Assert.Single(Plan(Repeating(TimeSpan.Zero) with { StatusLine = line })));

        Assert.Equal(line, waits.Line);
    }

    // Deskbar paused the run itself and carries it on: neither ended nor doubled, and the user hears of it.
    [Fact]
    public void A_run_paused_for_the_limits_or_the_machine_is_left_and_told()
    {
        Assert.IsType<RunDecision.StartWaits>(Assert.Single(Plan(
            Repeating(TimeSpan.Zero, TaskStatus.InProgress) with { StatusLine = ReserveStop.Line + "14:00" })));
        Assert.IsType<RunDecision.StartWaits>(Assert.Single(Plan(
            Repeating(TimeSpan.Zero, TaskStatus.InProgress) with { StatusLine = BusyPause.Line }, RunPresence.Idle)));
    }

    // The user asked for the run (Wake now, a comment): no hold and no queue stands in its way.
    [Theory]
    [InlineData(ReserveStop.LimitsHeldLine)]
    [InlineData(UsagePace.StartQueuedLine)]
    public void A_run_the_user_asks_for_goes_past_a_hold_and_a_queue(string line) =>
        Assert.IsType<RunDecision.Start>(Assert.Single(RecurringRuns.Plan(
            new TaskBoard([Repeating(TimeSpan.Zero) with { StatusLine = line }]), Now, _ => RunPresence.None, _ => true, _ => true)));

    // --- what the last run is doing ---

    [Theory]
    // working, waits on its own job, window open, minutes since its last sign (-1: not known) -> what it counts as
    [InlineData(true, false, false, 5, RunPresence.Working)]
    [InlineData(true, false, false, 45, RunPresence.Idle)]
    [InlineData(true, false, false, -1, RunPresence.Working)]
    [InlineData(false, true, false, 5, RunPresence.Working)]
    [InlineData(false, true, false, 45, RunPresence.Idle)]
    [InlineData(false, false, false, 5, RunPresence.Idle)]
    [InlineData(false, false, false, 1, RunPresence.Working)]
    [InlineData(false, false, true, 5, RunPresence.Working)]
    [InlineData(false, false, true, 45, RunPresence.Idle)]
    public void A_run_going_counts_as(bool working, bool job, bool window, int silent, RunPresence expected) =>
        Assert.Equal(expected, RecurringRuns.PresenceOf(Repeating(TimeSpan.Zero, TaskStatus.InProgress), true, working, job, window,
            silent < 0 ? Maybe<DateTimeOffset>.None : Now.AddMinutes(-silent), Now));

    // A finished run that left a monitor behind is finished all the same (the ghost of Deskbar-reports #190).
    [Fact]
    public void A_finished_run_with_a_job_left_running_is_idle() =>
        Assert.Equal(RunPresence.Idle, RecurringRuns.PresenceOf(Repeating(TimeSpan.Zero), true, false, true, false, Now, Now));

    [Fact]
    public void A_takeover_ends_the_live_the_listed_and_the_latest_sessions_only()
    {
        TaskSession Of(string id, int joinedHoursAgo, bool live) =>
            new(id, Hourly.Folder, Now.AddHours(-joinedHoursAgo), live ? Maybe<DateTimeOffset>.None : Now.AddHours(-joinedHoursAgo));
        var task = Repeating(TimeSpan.Zero) with
        {
            Sessions = [Of("old", 9, false), Of("listed", 8, false), Of("live", 7, true),
                Of("ended", 6, false) with { EndedByUserAt = Now }, Of("latest", 1, false)],
        };

        Assert.Equal(["listed", "live", "latest"], RecurringRuns.SessionsToEnd(task, s => s.Id is "listed" or "ended").Select(s => s.Id));
    }

    // --- alerts on the board ---

    static (TaskBoard Board, Guid Id) Running(DateTimeOffset joined)
    {
        var task = Repeating(TimeSpan.FromHours(-1));
        return (new TaskBoard([task]).Join(task.Id, new TaskSession("s1", Hourly.Folder, joined, Maybe<DateTimeOffset>.None), joined).Value, task.Id);
    }

    static string Alert => RecurringRuns.OverrunAlert(Now, Maybe.From(Now.AddHours(-2)), Now, Utc);

    [Fact]
    public void An_alert_goes_when_the_run_it_is_about_finishes()
    {
        var (board, id) = Running(Now.AddHours(-2));
        board = board.Ask(id, Alert, Now, (TaskComment.DeskbarAuthor, Guid.NewGuid())).Value;
        Assert.Equal(TaskStatus.WaitingOnYou, board.Tasks.Single().Status);

        var done = board.MarkDone(id, Now.AddMinutes(5), Utc).Value.Tasks.Single();

        Assert.True(done.IsBetweenRuns);
        Assert.False(done.Question.HasValue);
        Assert.All(done.Comments, c => Assert.True(c.Settled.HasValue));
    }

    [Fact]
    public void An_alert_goes_when_a_new_session_joins_or_the_run_is_ended()
    {
        var (board, id) = Running(Now.AddHours(-2));
        board = board.Ask(id, Alert, Now).Value;

        var joined = board.Join(id, new TaskSession("s2", Hourly.Folder, Now, Maybe<DateTimeOffset>.None), Now).Value.Tasks.Single();
        var ended = board.EndedByUser(id, "s1", Now).Value.Tasks.Single();

        Assert.Equal(TaskStatus.InProgress, joined.Status);
        Assert.False(joined.Question.HasValue);
        Assert.True(ended.IsBetweenRuns);
        Assert.False(ended.Question.HasValue);
    }

    // The user's point 1: an unanswered question stays in front of them while the runs go on.
    [Fact]
    public void A_question_of_an_earlier_run_survives_a_later_runs_done()
    {
        var (board, id) = Running(Now.AddHours(-2));
        board = board.Ask(id, "which branch?", Now.AddHours(-1)).Value.EndedByUser(id, "s1", Now).Value
            .Join(id, new TaskSession("s2", Hourly.Folder, Now, Maybe<DateTimeOffset>.None), Now).Value;

        var done = board.MarkDone(id, Now.AddMinutes(5), Utc).Value.Tasks.Single();
        Assert.Equal(TaskStatus.WaitingOnYou, done.Status);
        Assert.Equal("which branch?", done.Question.Value);
        Assert.True(done.NextRun.Value > Now.AddMinutes(5));

        // Answered meanwhile: the run that read the answer ends it.
        var answered = board.Comment(id, Maybe<string>.None, "main", Now.AddMinutes(1), Guid.NewGuid()).Value;
        Assert.True(answered.MarkDone(id, Now.AddMinutes(5), Utc).Value.Tasks.Single().IsBetweenRuns);
    }

    // Deskbar-reports #216: the case above, after that done. The run has finished though the task still waits on the user, so
    // its session is not kept warm and the next run ends it without the "no longer working" line.
    static (TaskBoard Board, Guid Id) FinishedUnderAnOldQuestion()
    {
        var (board, id) = Running(Now.AddHours(-3));
        return (board.Ask(id, "which branch?", Now.AddHours(-2)).Value.EndedByUser(id, "s1", Now.AddHours(-1)).Value
            .Join(id, new TaskSession("s2", Hourly.Folder, Now.AddHours(-1), Maybe<DateTimeOffset>.None), Now.AddHours(-1)).Value
            .MarkDone(id, Now.AddMinutes(-55), Utc).Value, id);
    }

    static IReadOnlyList<KeepWarmCandidate> Warm(TaskBoard board, string? held = null) =>
        KeepWarm.Candidates(board, held is null ? new Dictionary<string, DateTimeOffset>() : new Dictionary<string, DateTimeOffset> { [held] = Now });

    static RunDecision.TakeOver TakenOver(TaskBoard board) =>
        Assert.IsType<RunDecision.TakeOver>(Assert.Single(RecurringRuns.Plan(board, Now.AddHours(2), _ => RunPresence.Idle, _ => true)));

    [Fact]
    public void A_finished_run_under_an_older_question_is_not_kept_warm_and_is_taken_over_as_finished()
    {
        var (board, _) = FinishedUnderAnOldQuestion();
        var task = board.Tasks.Single();

        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.True(RecurringRuns.RunFinished(task));
        Assert.Empty(Warm(board));
        Assert.True(TakenOver(board).Finished);
        // A watch it left behind is no work any more, as for a task between runs.
        Assert.Equal(RunPresence.Idle, RecurringRuns.PresenceOf(task, true, false, waitsOnOwnJob: true, false, Now, Now));
        // Work Deskbar holds for the session still keeps it warm.
        Assert.False(Assert.Single(Warm(board, held: "s2")).Asked);
    }

    [Fact]
    public void A_run_is_not_finished_before_its_done_nor_once_something_new_began()
    {
        var (board, id) = FinishedUnderAnOldQuestion();
        // The next run joins: that one has not finished.
        var next = board.Join(id, new TaskSession("s3", Hourly.Folder, Now, Maybe<DateTimeOffset>.None), Now).Value;
        // The finished session asks something of its own.
        var askedAgain = board.Ask(id, "and which tag?", Now).Value;
        // The user writes: his words are for that session.
        var replied = board.Comment(id, Maybe<string>.None, "main", Now, Guid.NewGuid()).Value;

        Assert.All([next, askedAgain, replied], b =>
        {
            Assert.False(RecurringRuns.RunFinished(b.Tasks.Single()));
            Assert.True(Assert.Single(Warm(b)).Asked);
            Assert.False(TakenOver(b).Finished);
        });
    }

    // Deskbar's own question about a run that could not start comes after the last run's done, and is not that run's either.
    [Fact]
    public void A_finished_run_is_not_kept_warm_for_a_start_that_failed()
    {
        var (board, id) = Running(Now.AddHours(-1));

        Assert.Empty(Warm(board.MarkDone(id, Now.AddMinutes(-30), Utc).Value.Ask(id, RecurringRuns.StartFailedQuestion, Now).Value));
    }

    // Review of the branch: the start message is nobody's reply, and an alert is no question to set aside.
    [Fact]
    public void A_scheduled_start_is_known_and_an_alert_is_never_set_aside()
    {
        var (board, id) = Running(Now.AddHours(-2));
        var task = board.Tasks.Single();
        Assert.True(ClaudeStart.IsScheduledRun(ClaudeStart.FirstMessage(task)));
        Assert.False(ClaudeStart.IsScheduledRun(ClaudeStart.FirstMessage(task with { Repeat = Maybe<TaskRepeat>.None })));
        Assert.False(ClaudeStart.IsScheduledRun("why does it say This is a scheduled run of a recurring task ("));

        var prompted = System.Collections.Immutable.ImmutableDictionary<string, DateTimeOffset>.Empty.Add("s1", Now.AddMinutes(1));
        Assert.Empty(RepliedTasks.SetAside(board.Ask(id, Alert, Now).Value, new HashSet<string> { "s1" }, prompted));
        Assert.Single(RepliedTasks.SetAside(board.Ask(id, "which branch?", Now).Value, new HashSet<string> { "s1" }, prompted));
    }

    // Neither an alert nor an earlier run's question is called the session's own in its prompt line.
    [Fact]
    public void The_prompt_line_leaves_a_question_that_is_not_the_sessions()
    {
        var (board, id) = Running(Now.AddHours(-1));
        string Line(TaskBoard b) => SessionBriefing.Prompt("s1", b.Tasks.Single(), Maybe<TaskItem>.None);

        Assert.Contains("your question", Line(board.Ask(id, "which branch?", Now).Value));
        Assert.DoesNotContain("task answered", Line(board.Ask(id, Alert, Now).Value));
        Assert.Contains("an earlier run's", Line(board.Ask(id, "which branch?", Now.AddHours(-2)).Value));
    }

    // The run's own question still goes with its done, as before.
    [Fact]
    public void A_question_the_run_asked_itself_goes_with_its_done()
    {
        var (board, id) = Running(Now.AddHours(-1));

        Assert.True(board.Ask(id, "which branch?", Now).Value.MarkDone(id, Now, Utc).Value.Tasks.Single().IsBetweenRuns);
    }

    [Fact]
    public void The_alerts_read_and_are_known_as_alerts()
    {
        Assert.StartsWith("A scheduled run was skipped. The 12:00 run did not start: the run that began at 10:00 is still working, 2h 00m so far.", Alert);
        Assert.True(RecurringRuns.IsAlert(Alert));
        Assert.True(RecurringRuns.IsAlert(RecurringRuns.NotEndedAlert(Now, "no answer", Now, Utc)));
        Assert.True(RecurringRuns.IsAlert(RecurringRuns.StartWaitsAlert(Now, "Waits to start: 8 sessions run", Now, Utc)));
        Assert.False(RecurringRuns.IsAlert("which branch?"));
        Assert.False(RecurringRuns.IsRepeatQuestion(Alert));
    }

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
            RecurringRuns.Plan(new TaskBoard([parent, task]), Now, _ => RunPresence.Working, _ => true)));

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
            RecurringRuns.Plan(new TaskBoard([parent, t]), Now, _ => RunPresence.Working, _ => true)));

        Assert.True(decide(task with { Comments = [note(began.AddHours(-5))] }).TellParent.HasValue);
        Assert.False(decide(task with { Comments = [note(Now.AddHours(-1))] }).TellParent.HasValue);
    }

    // Review of the branch: with no known start (a start still in flight) there is no "this run" to count skips in, so the parent is never woken: it would be, every hour.
    [Fact]
    public void An_overrun_with_no_known_start_tells_no_task()
    {
        var parent = TaskBoard.Empty.AddNote("oversee the checks", Ws, Now.AddDays(-1), Guid.NewGuid()).Value.Board.Tasks.Single();
        var staleRow = Repeating(TimeSpan.Zero) with
        {
            ParentId = parent.Id,
            Sessions = [new TaskSession("s1", Hourly.Folder, Now.AddHours(-3), Now.AddHours(-2))],
        };

        Assert.All(RecurringRuns.Plan(new TaskBoard([parent, staleRow]), Now, _ => RunPresence.Working, _ => true),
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
            RecurringRuns.Plan(new TaskBoard([parent, task]), Now, t => t.Id == task.Id ? RunPresence.Working : RunPresence.None, _ => true)));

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

        Assert.All(RecurringRuns.Plan(new TaskBoard([closed, orphan, underClosed]), Now, _ => RunPresence.Working, _ => true),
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

    // A session that merely ended (a crash, a reboot) is one the keeper would resume, so it is ended for good first.
    [Fact]
    public void A_due_task_in_progress_whose_session_merely_ended_is_taken_over() =>
        Assert.IsType<RunDecision.TakeOver>(Assert.Single(Plan(Repeating(TimeSpan.Zero, TaskStatus.InProgress) with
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
        // The other way round, the latest merely ended: the keeper would resume it, so it is ended first.
        Assert.IsType<RunDecision.TakeOver>(Assert.Single(Plan(task with { Sessions = [earlier with { Joined = Now.AddHours(-1) }, ended with { Joined = Now.AddHours(-3) }] })));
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

        Assert.IsType<RunDecision.Start>(Assert.Single(RecurringRuns.Plan(board, Now, _ => RunPresence.None, _ => true)));

        var after = board.RunStarted(task.Id, Now, Utc).Value;

        Assert.Empty(RecurringRuns.Plan(after, Now, _ => RunPresence.None, _ => true));
        Assert.Equal(Now.AddHours(1), after.Tasks.Single().NextRun.Value);
    }
}
