using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// THE USAGE INVESTIGATOR'S PURE HALF (step 2 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, sections 4 to 6):
// the cooldown that decides what a trip does, the one alert an investigation may send, and the session's start arguments
// and brief. The App half (UsageInvestigationActions) only carries these out.
public sealed class UsageInvestigationTests
{
    static readonly DateTimeOffset t0 = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);
    static readonly Guid id1 = Guid.Parse("11111111-0000-0000-0000-000000000001");
    static readonly Guid id2 = Guid.Parse("22222222-0000-0000-0000-000000000002");
    const string Session = "aaaaaaaa-1111-2222-3333-444444444444";

    static DateTimeOffset At(int minutes) => t0.AddMinutes(minutes);

    static TaskItem Task(Guid id, TaskStatus status = TaskStatus.InProgress, string title = "Usage alarm 09:00: by hand") =>
        new(id, title, Maybe<Guid>.None, status, "", Maybe<string>.None, t0, t0, t0, [], []);

    // A task that was closed (done or closed) at `at`, with the status log that says so.
    static TaskItem Ended(Guid id, DateTimeOffset at, TaskStatus to = TaskStatus.Done) =>
        Task(id, to) with { StatusLog = [new StatusChange(at, TaskStatus.InProgress, to)], UpdatedAt = at };

    static TaskBoard Board(params TaskItem[] tasks) => new(tasks);

    static UsageInvestigation Record(Guid id, string signal = "burst", int at = 0, bool started = true) =>
        new(id, signal, At(at)) { Started = started, SessionId = started ? Session : null };

    static UsageTrip Trip(int at, string signal = "burst") => new(At(at), signal, "18 points in 15 minutes");

    static InvestigationStep Decide(IReadOnlyList<UsageInvestigation> past, TaskBoard board, UsageTrip trip, int perDay = 4) =>
        UsageInvestigations.Decide(past, board, trip, perDay, TimeZoneInfo.Utc);

    // --- the cooldown (section 5) ---

    [Fact]
    public void A_first_trip_starts_an_investigation() =>
        Assert.IsType<InvestigationStep.Start>(Decide([], Board(), Trip(0)));

    // One at a time: while an investigation's task is open, any signal adds a line to it, by hand too.
    [Theory]
    [InlineData("burst")]
    [InlineData("pace")]
    [InlineData(UsageTrip.Manual)]
    public void An_open_investigation_takes_a_line_instead_of_a_second_session(string signal)
    {
        var step = Decide([Record(id1)], Board(Task(id1, TaskStatus.WaitingOnYou)), Trip(5, signal));

        Assert.Equal(id1, Assert.IsType<InvestigationStep.AddLine>(step).TaskId);
    }

    // --- a question left waiting (Deskbar task e8bdad42) ---
    // 2026-12-08: the 17:52 alarm's question stayed up for four days, and twenty trips of 9 and 10 December became lines on
    // its task, none of them looked at. Past WaitingTakesLines a trip is a new burst with its own investigation.

    // A task waiting on the user since `asked` minutes past t0.
    static TaskItem Waiting(Guid id, int asked) =>
        Task(id, TaskStatus.WaitingOnYou) with { WaitingSince = At(asked), Raised = At(asked) };

    [Fact]
    public void A_question_up_for_less_than_the_hour_still_takes_the_trip_as_a_line()
    {
        var lines = (int)UsageInvestigations.WaitingTakesLines.TotalMinutes;

        var step = Decide([Record(id1)], Board(Waiting(id1, 10)), Trip(10 + lines - 1, "pace"));

        Assert.Equal(id1, Assert.IsType<InvestigationStep.AddLine>(step).TaskId);
    }

    [Theory]
    [InlineData("burst")]
    [InlineData("pace")]
    [InlineData(UsageTrip.Manual)]
    public void A_question_left_waiting_past_the_hour_lets_a_trip_start_its_own_investigation(string signal)
    {
        var lines = (int)UsageInvestigations.WaitingTakesLines.TotalMinutes;

        Assert.IsType<InvestigationStep.Start>(Decide([Record(id1)], Board(Waiting(id1, 10)), Trip(10 + lines, signal)));
    }

    // Days later, as on 9 December: the waiting task's last change (a Deskbar line, a keep-warm turn) is no end of it, so
    // it holds no trip back for the gaps.
    [Fact]
    public void A_question_left_waiting_holds_no_gap_however_recently_its_task_changed()
    {
        var task = Waiting(id1, 10) with { UpdatedAt = At(24 * 60) };

        Assert.IsType<InvestigationStep.Start>(Decide([Record(id1)], Board(task), Trip(24 * 60 + 1)));
    }

    // The day's cap still counts the waiting one's session: past it the new burst gets its digest alone.
    [Fact]
    public void A_question_left_waiting_past_the_hour_gives_the_digest_alone_when_the_cap_is_reached()
    {
        var others = Enumerable.Range(0, 3).Select(i => Record(Guid.NewGuid(), at: i + 1)).ToList();
        var past = others.Prepend(Record(id1)).ToList();
        var board = Board([Waiting(id1, 10), .. others.Select(o => Ended(o.TaskId, At(5)))]);

        Assert.IsType<InvestigationStep.DigestOnly>(Decide(past, board, Trip(120)));
    }

    // The memory investigator shares the rule, with its 30-minute gaps.
    [Fact]
    public void A_question_left_waiting_past_the_hour_starts_a_memory_investigation_too() =>
        Assert.IsType<InvestigationStep.Start>(UsageInvestigations.Decide([Record(id1)], Board(Waiting(id1, 10)), Trip(71), 4,
            TimeZoneInfo.Utc, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30)));

    // A restored question (set aside, then put back) counts from its restore, as RepliedTasks.AskedAt does.
    [Fact]
    public void A_restored_question_counts_from_its_restore()
    {
        var task = Waiting(id1, 0) with { Raised = At(100) };

        Assert.IsType<InvestigationStep.AddLine>(Decide([Record(id1)], Board(task), Trip(130)));
    }

    // At work, an investigation takes the trips however long it has been open.
    [Fact]
    public void An_investigation_at_work_takes_the_trip_as_a_line_however_long_it_has_been_open() =>
        Assert.IsType<InvestigationStep.AddLine>(Decide([Record(id1)], Board(Task(id1)), Trip(24 * 60)));

    [Fact]
    public void The_same_signal_waits_an_hour_after_the_last_one_closed()
    {
        var past = new[] { Record(id1) };
        var board = Board(Ended(id1, At(10)));

        Assert.IsType<InvestigationStep.Wait>(Decide(past, board, Trip(69)));
        Assert.IsType<InvestigationStep.Start>(Decide(past, board, Trip(71)));
    }

    [Fact]
    public void Another_signal_waits_a_quarter_of_an_hour()
    {
        var past = new[] { Record(id1, "burst") };
        var board = Board(Ended(id1, At(10), TaskStatus.Closed));

        Assert.IsType<InvestigationStep.Wait>(Decide(past, board, Trip(24, "pace")));
        Assert.IsType<InvestigationStep.Start>(Decide(past, board, Trip(26, "pace")));
    }

    [Fact]
    public void Decide_with_gaps_waits_inside_the_given_gap()
    {
        var past = new[] { Record(id1) };
        var board = Board(Ended(id1, At(10)));

        Assert.IsType<InvestigationStep.Wait>(UsageInvestigations.Decide(past, board, Trip(30), 4, TimeZoneInfo.Utc,
            TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30)));
        Assert.IsType<InvestigationStep.Start>(UsageInvestigations.Decide(past, board, Trip(30), 4, TimeZoneInfo.Utc,
            TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15)));
    }

    // --- an open investigation no session works on (Deskbar task e69d3fcc) ---
    // 2026-11-29: the 15:41 start failed on an untrusted folder, and the 16:25 trips became lines on a task nobody read.

    // A record whose start failed: no session id, the failure marked, `restarts` restarts behind it.
    static UsageInvestigation FailedStart(Guid id, int restarts = 0) =>
        new(id, "burst", At(0)) { Started = true, StartFailed = true, Restarts = restarts };

    [Fact]
    public void A_trip_on_an_investigation_whose_start_failed_starts_its_session_again()
    {
        var step = Decide([FailedStart(id1)], Board(Task(id1)), Trip(5));

        Assert.Equal(id1, Assert.IsType<InvestigationStep.StartAgain>(step).TaskId);
    }

    // A start still in flight (or listed late) has no session id yet either, but is not a failure: a second start would
    // put two investigators on one task.
    [Fact]
    public void A_start_in_flight_takes_a_line_not_a_second_start() =>
        Assert.IsType<InvestigationStep.AddLine>(Decide([new UsageInvestigation(id1, "burst", At(0)) { Started = true, StartedAt = At(0) }], Board(Task(id1)), Trip(1)));

    // A start that never reported back (the app closed before its session was found, or a late-listed session died) is
    // gone once StartGrace has passed: it must not read as in flight for the two days the record is kept.
    [Fact]
    public void A_start_that_never_reported_back_is_started_again_after_the_grace()
    {
        var record = new UsageInvestigation(id1, "burst", At(0)) { Started = true, StartedAt = At(0) };
        var grace = (int)UsageInvestigations.StartGrace.TotalMinutes;

        Assert.IsType<InvestigationStep.AddLine>(Decide([record], Board(Task(id1)), Trip(grace - 1)));
        Assert.IsType<InvestigationStep.StartAgain>(Decide([record], Board(Task(id1)), Trip(grace)));
    }

    [Fact]
    public void A_start_that_failed_after_its_restarts_takes_lines_only() =>
        Assert.IsType<InvestigationStep.AddLine>(Decide([FailedStart(id1, UsageInvestigations.Restarts)], Board(Task(id1)), Trip(5)));

    // A session joined the task after all (a start that failed late, a session started by hand): it is not started again.
    [Fact]
    public void A_failed_start_whose_task_has_a_session_takes_a_line()
    {
        var task = Task(id1) with { Sessions = [new TaskSession(Session, @"C:\state\usage-investigator", At(1), Maybe<DateTimeOffset>.None)] };

        Assert.IsType<InvestigationStep.AddLine>(Decide([FailedStart(id1)], Board(task), Trip(5)));
    }

    // A digest only (the day's cap was reached) gets its session once the cap allows one: on the next day, or by hand.
    [Fact]
    public void A_digest_only_investigation_starts_its_session_when_the_cap_allows()
    {
        var digest = new UsageInvestigation(id1, "burst", At(0)) { Started = false };
        var full = Enumerable.Range(0, 4).Select(i => Record(Guid.NewGuid(), at: -(i + 1))).ToList();

        Assert.IsType<InvestigationStep.AddLine>(Decide([.. full, digest], Board(Task(id1)), Trip(5)));
        Assert.IsType<InvestigationStep.StartAgain>(Decide([.. full, digest], Board(Task(id1)), Trip(5, UsageTrip.Manual)));
        Assert.IsType<InvestigationStep.StartAgain>(Decide([digest], Board(Task(id1)), Trip(5)));
    }

    // A trip by hand is Petre's own ask: no gap holds it back.
    [Fact]
    public void A_trip_by_hand_skips_the_gaps() =>
        Assert.IsType<InvestigationStep.Start>(Decide([Record(id1)], Board(Ended(id1, At(10))), Trip(11, UsageTrip.Manual)));

    // A deleted task counts as closed when its investigation started.
    [Fact]
    public void A_deleted_task_counts_from_the_investigations_start()
    {
        var past = new[] { Record(id1, at: 0) };

        Assert.IsType<InvestigationStep.Wait>(Decide(past, Board(), Trip(30)));
        Assert.IsType<InvestigationStep.Start>(Decide(past, Board(), Trip(61)));
    }

    [Fact]
    public void Past_the_days_cap_a_trip_gets_its_digest_only()
    {
        // Two sessions started today and long closed; a cap of two leaves the third a digest.
        var past = new[] { Record(id1, at: -300), Record(id2, "pace", at: -200) };
        var board = Board(Ended(id1, At(-290)), Ended(id2, At(-190)));

        Assert.IsType<InvestigationStep.DigestOnly>(Decide(past, board, Trip(0), perDay: 2));
        Assert.IsType<InvestigationStep.Start>(Decide(past, board, Trip(0), perDay: 3));
        // A digest-only investigation does not count against the cap.
        Assert.IsType<InvestigationStep.Start>(Decide([.. past.Take(1), Record(id2, "pace", at: -200, started: false)], board, Trip(0), perDay: 2));
        // By hand, the cap is no bar either.
        Assert.IsType<InvestigationStep.Start>(Decide(past, board, Trip(0, UsageTrip.Manual), perDay: 2));
    }

    [Fact]
    public void A_cap_of_none_gives_every_trip_a_digest_only() =>
        Assert.IsType<InvestigationStep.DigestOnly>(Decide([], Board(), Trip(0), perDay: 0));

    [Fact]
    public void Records_older_than_two_days_are_dropped()
    {
        var kept = UsageInvestigations.Kept([Record(id1, at: -(60 * 49)), Record(id2, at: -60)], t0);

        Assert.Equal([id2], kept.Select(k => k.TaskId));
    }

    // --- the task's title and a further trip's line ---

    [Fact]
    public void The_title_names_the_local_time_and_the_numbers() =>
        Assert.Equal("Usage alarm 09:04: 18 points in 15 minutes", UsageInvestigations.Title(Trip(4), TimeZoneInfo.Utc));

    [Fact]
    public void A_further_trip_says_when_which_signal_and_how_much() =>
        Assert.Equal("Tripped again at 09:20: pace, 18 points in 15 minutes.", UsageInvestigations.FurtherTrip(Trip(20, "pace"), TimeZoneInfo.Utc));

    // --- the one alert (section 4, "Telling the manager") ---

    [Fact]
    public void The_investigators_session_may_alert_once_while_its_task_is_open()
    {
        var record = Record(id1);

        Assert.Equal(record, UsageInvestigations.AlertFrom([record], Board(Task(id1, TaskStatus.WaitingOnYou)), Session.ToUpperInvariant()).Value);
    }

    [Fact]
    public void Another_session_may_not_alert()
    {
        var refused = UsageInvestigations.AlertFrom([Record(id1)], Board(Task(id1)), "bbbbbbbb-0000-0000-0000-000000000000");

        Assert.Contains("only for Deskbar's usage investigator", refused.Error);
    }

    [Fact]
    public void A_second_alert_is_refused() =>
        Assert.Contains("already sent its usage alert",
            UsageInvestigations.AlertFrom([Record(id1) with { Alerted = true }], Board(Task(id1)), Session).Error);

    [Fact]
    public void A_closed_investigation_may_not_alert() =>
        Assert.Contains("done or closed",
            UsageInvestigations.AlertFrom([Record(id1)], Board(Ended(id1, At(5))), Session).Error);

    // --- the session: its start and its brief (section 4) ---

    [Fact]
    public void The_start_runs_lean_and_narrow()
    {
        var args = UsageInvestigator.StartArguments("sonnet", @"C:\State\deskbar.cmd", @"C:\Users\u\.claude\projects",
            @"C:\State\usage-investigator", "the brief");

        Assert.Equal(["--bg", "--model", "sonnet"], args.Take(3));
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal("dontAsk", args[args.ToList().IndexOf("--permission-mode") + 1]);
        Assert.Contains("Bash(C:/State/deskbar.cmd usage alert:*)", args);
        Assert.Contains("Bash(C:/State/deskbar.cmd task ask:*)", args);
        Assert.Contains("Bash(C:/State/deskbar.cmd usage)", args);
        // The hold (usage watch section 3): read it, and let go of it when the user picks that option.
        Assert.Contains("Bash(C:/State/deskbar.cmd usage-hold:*)", args);
        Assert.Contains("Bash(claude agents --json)", args);
        Assert.Contains(ManagerSession.PicturesRule(@"C:\Users\u\.claude\projects"), args);
        Assert.Contains("--disallowedTools", args);
        // The brief is the last word, after `--`, so nothing in it reads as an option.
        Assert.Equal(["--", "the brief"], args.TakeLast(2));
        // Editing is disallowed, and nothing on the allow list (between --allowedTools and --disallowedTools) edits.
        var list = args.ToList();
        var allowed = list.Skip(list.IndexOf("--allowedTools") + 1).TakeWhile(a => a != "--disallowedTools").ToList();
        var disallowed = list.Skip(list.IndexOf("--disallowedTools") + 1).TakeWhile(a => a != "--").ToList();
        Assert.Contains("Edit", disallowed);
        Assert.Contains("Write", disallowed);
        Assert.DoesNotContain(allowed, a => a.StartsWith("Edit", StringComparison.Ordinal) || a.StartsWith("Write", StringComparison.Ordinal));
    }

    [Fact]
    public void The_brief_names_the_task_the_shim_and_both_endings()
    {
        var brief = UsageInvestigator.Brief(Task(id1, title: "Usage alarm 09:00: 18 points"), Trip(0), "C:/State/deskbar.cmd", TimeZoneInfo.Utc);

        Assert.Contains("task 11111111 \"Usage alarm 09:00: 18 points\"", brief);
        Assert.Contains("tripped burst at 09:00", brief);
        Assert.Contains("C:/State/deskbar.cmd task show 11111111", brief);
        Assert.Contains("task done --session <id>", brief);
        Assert.Contains("task ask - --session <id>", brief);
        Assert.Contains("usage alert - --session <id>", brief);
        Assert.Contains("at most three numbered options", brief);
        Assert.Contains("Never stop, resume or message another session", brief);
        // Letting go of the hold is an option it may offer and, once chosen, carry out (usage watch section 3).
        Assert.Contains("C:/State/deskbar.cmd usage-hold off", brief);
    }

    [Fact]
    public void The_session_start_line_carries_the_session_id() =>
        Assert.Contains($"--session {Session}", UsageInvestigator.SessionStartLine(Session));

    [Fact]
    public void Only_the_investigators_own_folder_is_the_investigators()
    {
        var folder = UsageInvestigator.FolderIn(@"C:\State");

        Assert.True(UsageInvestigator.IsInvestigator(@"C:\State\usage-investigator", folder, p => p));
        Assert.False(UsageInvestigator.IsInvestigator(@"C:\State\manager", folder, p => p));
        // A copy without an investigator matches nothing.
        Assert.False(UsageInvestigator.IsInvestigator(@"C:\State\usage-investigator", "", p => p));
    }

    // --- the stop and the rest after it (review of the branch, bugs 1 and 2, risk 5) ---

    static ClaudeAgent Agent(string id = Session, bool busy = false, bool process = true) =>
        new(id, Maybe<string>.None, @"C:\State\usage-investigator", true, busy, "Deskbar usage investigator") { HasProcess = process };

    static TaskItem Waiting(params TaskSession[] sessions) =>
        Task(id1, TaskStatus.WaitingOnYou) with { Sessions = sessions.Length > 0 ? sessions : [Live(Session)] };

    static TaskSession Live(string id, int joined = 0) => new(id, @"C:\State\usage-investigator", At(joined), Maybe<DateTimeOffset>.None);

    static TaskSession Gone(string id, int joined = 0) => Live(id, joined) with { Ended = At(joined + 1) };

    // Idle since `idleFrom`, read at `now` (minutes from t0).
    static InvestigationTick Tick(UsageInvestigation record, TaskItem? task, int idleFrom, int now, params ClaudeAgent[] listed) =>
        UsageInvestigations.Ticked(record, Maybe.From(task!), listed, _ => At(idleFrom), At(now));

    [Fact]
    public void A_waiting_investigator_idle_for_a_minute_is_stopped()
    {
        var tick = Tick(Record(id1), Waiting(), idleFrom: 0, now: 1, Agent());

        Assert.Equal(Session, tick.Stop.Value.SessionId);
    }

    // Bug 2: one idle read can fall between `task ask` and `usage alert`.
    [Fact]
    public void An_idle_moment_is_not_enough() =>
        Assert.True(UsageInvestigations.Ticked(Record(id1), Waiting(), [Agent()], _ => At(0), At(0).AddSeconds(30)).Stop.HasNoValue);

    [Fact]
    public void A_working_or_unwaiting_investigator_is_not_stopped()
    {
        Assert.True(Tick(Record(id1), Waiting(), 0, 5, Agent(busy: true)).Stop.HasNoValue);
        Assert.True(Tick(Record(id1), Task(id1) with { Sessions = [Live(Session)] }, 0, 5, Agent()).Stop.HasNoValue);
        // Listed without a process: nothing to stop.
        Assert.True(Tick(Record(id1), Waiting(), 0, 5, Agent(process: false)).Stop.HasNoValue);
        Assert.True(Tick(Record(id1), Waiting(), 0, 5).Stop.HasNoValue);
    }

    [Fact]
    public void Once_stopped_it_is_not_stopped_again_until_it_works()
    {
        var stopped = Record(id1) with { Stopped = true };

        Assert.True(Tick(stopped, Waiting(), 0, 5, Agent()).Stop.HasNoValue);
        Assert.True(Tick(stopped, Waiting(), 0, 5, Agent()).Record.Stopped);
        // Petre's answer resumed it: seen working, the stop is over, and its next question may be stopped in turn.
        Assert.False(Tick(stopped, Waiting(), 0, 5, Agent(busy: true)).Record.Stopped);
        // Or the task stopped waiting.
        Assert.False(Tick(stopped, Task(id1) with { Sessions = [Live(Session)] }, 0, 5).Record.Stopped);
    }

    // Risk 5: a resume can bring the conversation up under a new id, which joins the task; the record follows it, since
    // `usage alert` is accepted only from the record's id. An ended entry leaves the record's id as it is.
    [Fact]
    public void The_records_session_follows_the_tasks_live_one()
    {
        const string resumed = "bbbbbbbb-0000-0000-0000-000000000000";

        Assert.Equal(resumed, Tick(Record(id1), Waiting(Gone(Session), Live(resumed, 3)), 0, 5).Record.SessionId);
        Assert.Equal(Session, Tick(Record(id1), Waiting(Gone(Session)), 0, 5).Record.SessionId);
        // A start not found in time: the id comes from the task.
        Assert.Equal(Session, Tick(Record(id1) with { SessionId = null }, Waiting(Gone(Session)), 0, 5).Record.SessionId);
    }

    [Fact]
    public void A_digest_only_or_deleted_investigation_is_left_as_it_is()
    {
        var digest = Record(id1, started: false);

        Assert.Equal(digest, Tick(digest, Waiting(), 0, 5, Agent()).Record);
        Assert.True(Tick(Record(id1), null, 0, 5, Agent()).Stop.HasNoValue);
    }

    // Bug 1: the keeper resumed the stopped investigator two minutes after every stop.
    [Fact]
    public void A_stopped_investigator_rests_while_its_question_is_up()
    {
        var stopped = Record(id1) with { Stopped = true };

        Assert.True(UsageInvestigations.Resting([stopped], Board(Waiting()), id1));
        Assert.False(UsageInvestigations.Resting([Record(id1)], Board(Waiting()), id1));
        Assert.False(UsageInvestigations.Resting([stopped], Board(Task(id1)), id1));
        Assert.False(UsageInvestigations.Resting([stopped], Board(Waiting(), Task(id2, TaskStatus.WaitingOnYou)), id2));
    }

    // --- the manager's wake ---

    [Fact]
    public void The_alert_wake_names_the_finding_and_the_task()
    {
        var wake = ManagerWakes.UsageAlert("the stall nudge woke 6 waiting sessions, 14 points", Task(id1, title: "Usage alarm 09:00: 18 points"));

        Assert.StartsWith($"{ManagerWakes.Prefix} Usage alert: the stall nudge woke 6 waiting sessions, 14 points", wake);
        Assert.Contains("Usage alarm 09:00: 18 points", wake);
        Assert.Contains("do not answer it yourself", wake);
    }
}
