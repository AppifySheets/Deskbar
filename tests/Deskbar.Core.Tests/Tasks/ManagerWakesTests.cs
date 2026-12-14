using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// DESKBAR WAKES THE MANAGER (docs/superpowers/specs/2026-11-25-manager-event-wakes-design.md): batched, at most once per
// 30 minutes, only for a hand-back (task 6a87df67 dropped the questions), never while the manager is busy, only today's
// manager.
public sealed class ManagerWakesTests
{
    static readonly DateOnly today = new(2026, 11, 25);
    static readonly DateTimeOffset t0 = new(2026, 11, 25, 9, 0, 0, TimeSpan.Zero);
    const string Manager = "aaaaaaaa-1111-2222-3333-444444444444";
    static readonly Guid id1 = Guid.Parse("11111111-0000-0000-0000-000000000001");
    static readonly Guid id2 = Guid.Parse("22222222-0000-0000-0000-000000000002");

    static ManagerRecord Record(DateTimeOffset? since = null, IReadOnlyList<Guid>? handedBack = null) =>
        new(Manager, today, since ?? t0, HandedBack: handedBack);

    static DateTimeOffset At(double minutes) => t0.AddMinutes(minutes);

    static TaskItem Task(Guid id, string title, TaskStatus status = TaskStatus.InProgress) =>
        new(id, title, Maybe<Guid>.None, status, "", Maybe<string>.None, t0.AddDays(-1), t0.AddDays(-1), t0.AddDays(-1), [], []);

    // A Claude task handed back to the user at `at`, with the status line its session left.
    static TaskItem HandedBack(Guid id, DateTimeOffset at, string statusLine = "PR 512 green, ready to merge") =>
        Task(id, "Tasks redesign") with { HandedBack = at, StatusLine = statusLine };

    static TaskItem Waiting(Guid id, DateTimeOffset since, string question = "Merge PR 512?") =>
        Task(id, "Bar blink", TaskStatus.WaitingOnYou) with { Question = question, WaitingSince = since };

    static TaskBoard Board(params TaskItem[] tasks) => new(tasks);

    static ClaudeAgent Agent(bool busy) => new(Manager, Manager[..8], @"C:\state\manager", true, busy, ManagerSession.Name);

    static ManagerWake Plan(ManagerRecord record, TaskBoard board, DateTimeOffset now, IReadOnlyCollection<ClaudeAgent>? listed = null,
        IReadOnlyList<RedRun>? red = null) =>
        ManagerWakes.Plan(record, board, listed ?? [], today, now, red);

    static RedRun Red(Guid id, DateTimeOffset at) => new(id, "AppifySheets/Deskbar", "Release", "https://example.test/runs/1", at);

    // Deskbar task c8e6967d: a red run on a followed merge commit wakes the manager, once per gap, with its own instruction.
    [Fact]
    public void RedRunWakesTheManager()
    {
        var plan = Assert.IsType<ManagerWake.Wake>(Plan(Record(), Board(Task(id1, "Tasks redesign")), At(30), red: [Red(id1, At(10))]));

        Assert.Contains("Failed runs on merge commits:", plan.Message);
        Assert.Contains("- AppifySheets/Deskbar: Release https://example.test/runs/1, task 11111111 \"Tasks redesign\"", plan.Message);
        Assert.Contains("Tell the user in one line only if several tasks are blocked by it; the task's session was nudged.", plan.Message);
        Assert.StartsWith(ManagerWakes.Prefix, plan.Message);
    }

    [Fact]
    public void OldRedRunWakesNothing()
    {
        var record = Record(since: At(20));
        Assert.Equal(new ManagerWake.Nothing(record), Plan(record, Board(Task(id1, "Tasks redesign")), At(60), red: [Red(id1, At(10))]));
    }

    [Fact]
    public void RedRunWaitsForTheGap()
    {
        var record = Record();
        Assert.Equal(new ManagerWake.Nothing(record), Plan(record, Board(Task(id1, "Tasks redesign")), At(29), red: [Red(id1, At(10))]));
    }

    // Deskbar task d425527d: what the triage of new tasks did since the last wake wakes the manager, once per gap.
    static TriageDecision Sorted(DateTimeOffset at, bool applied = true) =>
        new(id1, TriageKind.Duplicate, id2, "same symptom", applied, at);

    [Fact]
    public void TriageWakesTheManager()
    {
        var board = Board(Task(id1, "Bar flickers", TaskStatus.Closed), Task(id2, "Bar blinks"));
        var plan = Assert.IsType<ManagerWake.Wake>(ManagerWakes.Plan(Record(), board, [], today, At(30), triage: [Sorted(At(10))]));

        Assert.Contains("New tasks Deskbar's triage sorted", plan.Message);
        Assert.Contains("- 11111111 \"Bar flickers\" is now a duplicate of 22222222 \"Bar blinks\": same symptom", plan.Message);
        Assert.Contains("Undo one only if it is clearly wrong", plan.Message);
    }

    [Fact]
    public void A_triage_suggestion_is_reported_as_one()
    {
        var board = Board(Task(id1, "Bar flickers"), Task(id2, "Bar blinks"));
        var plan = Assert.IsType<ManagerWake.Wake>(ManagerWakes.Plan(Record(), board, [], today, At(30), triage: [Sorted(At(10), applied: false)]));

        Assert.Contains("- 11111111 \"Bar flickers\" looks a duplicate of 22222222 \"Bar blinks\": same symptom", plan.Message);
        Assert.DoesNotContain("Undo one only", plan.Message);
    }

    [Fact]
    public void TriageWaitsForTheGapAndOldOnesWakeNothing()
    {
        var board = Board(Task(id1, "Bar flickers"), Task(id2, "Bar blinks"));
        var record = Record(since: At(20));
        Assert.Equal(new ManagerWake.Nothing(record), ManagerWakes.Plan(record, board, [], today, At(45), triage: [Sorted(At(25))]));
        Assert.Equal(new ManagerWake.Nothing(record), ManagerWakes.Plan(record, board, [], today, At(60), triage: [Sorted(At(10))]));
    }

    [Fact]
    public void Yesterdays_manager_is_never_woken()
    {
        var record = Record() with { Day = today.AddDays(-1) };
        Assert.Equal(new ManagerWake.Nothing(record), Plan(record, Board(HandedBack(id1, At(10))), At(60)));
    }

    [Fact]
    public void A_record_without_since_takes_now_and_does_not_wake()
    {
        var record = new ManagerRecord(Manager, today);
        var plan = Plan(record, Board(HandedBack(id1, At(-60))), At(60));
        Assert.Equal(new ManagerWake.Nothing(record with { Since = At(60) }), plan);
    }

    // ManagerQuestion.AfterPrompt tells a wake from the user's reply by this prefix, so every wake must start with it.
    [Fact]
    public void A_wakes_message_starts_with_the_prefix()
    {
        var plan = Assert.IsType<ManagerWake.Wake>(Plan(Record(), Board(HandedBack(id1, At(10))), At(30)));
        Assert.StartsWith(ManagerWakes.Prefix, plan.Message);
    }

    [Fact]
    public void A_hand_back_after_since_wakes_with_its_status_line()
    {
        var plan = Assert.IsType<ManagerWake.Wake>(Plan(Record(), Board(HandedBack(id1, At(10))), At(30)));
        Assert.Contains("11111111 \"Tasks redesign\"", plan.Message);
        Assert.Contains("PR 512 green, ready to merge", plan.Message);
    }

    [Fact]
    public void A_hand_back_before_since_does_not_wake() =>
        Assert.IsType<ManagerWake.Nothing>(Plan(Record(), Board(HandedBack(id1, At(-5))), At(60)));

    [Fact]
    public void A_task_taken_back_by_a_busy_session_is_not_reported() =>
        // TakeBack clears HandedBack, so a session that went back to work is no event.
        Assert.IsType<ManagerWake.Nothing>(Plan(Record(), Board(Task(id1, "Tasks redesign")), At(60)));

    [Fact]
    public void Within_thirty_minutes_of_since_it_waits()
    {
        var record = Record();
        Assert.Equal(new ManagerWake.Nothing(record), Plan(record, Board(HandedBack(id1, At(10))), At(29)));
    }

    [Fact]
    public void A_busy_manager_is_not_woken_and_keeps_since()
    {
        var record = Record();
        Assert.Equal(new ManagerWake.Nothing(record), Plan(record, Board(HandedBack(id1, At(10))), At(90), [Agent(busy: true)]));
    }

    [Fact]
    public void An_idle_listed_manager_is_woken() =>
        Assert.IsType<ManagerWake.Wake>(Plan(Record(), Board(HandedBack(id1, At(10))), At(90), [Agent(busy: false)]));

    // Task 6a87df67: "tasks do it themselves already on the bar". A waiting task's question is on the bar and in the tasks
    // panel, so a question never wakes the manager, however old, and is not carried along with a hand-back either.
    [Fact]
    public void A_question_never_wakes_however_old() =>
        // Asked at 09:10, two hours old at 11:10: before 6a87df67 this woke the manager.
        Assert.IsType<ManagerWake.Nothing>(Plan(Record(), Board(Waiting(id1, At(10))), At(600)));

    [Fact]
    public void A_question_is_not_carried_along_with_a_hand_back()
    {
        // Two hours old by minute 60 (the old trigger) and asked after since (the old "new questions" rider).
        var aged = Waiting(id2, At(-90), "Merge PR 512?");
        var fresh = Waiting(Guid.Parse("33333333-0000-0000-0000-000000000003"), At(20), "Ship it?");
        var wake = Assert.IsType<ManagerWake.Wake>(Plan(Record(), Board(HandedBack(id1, At(10)), aged, fresh), At(60)));
        Assert.DoesNotContain("22222222", wake.Message);
        Assert.DoesNotContain("33333333", wake.Message);
        Assert.DoesNotContain("Merge PR 512?", wake.Message);
    }

    [Fact]
    public void An_answered_or_closed_task_is_not_reported()
    {
        var answered = Waiting(id2, At(-60)) with { Status = TaskStatus.InProgress };
        var closed = HandedBack(id1, At(10)) with { Status = TaskStatus.Closed };
        Assert.IsType<ManagerWake.Nothing>(Plan(Record(), Board(answered, closed), At(60)));
    }

    [Fact]
    public void A_snoozed_task_is_not_reported() =>
        Assert.IsType<ManagerWake.Nothing>(Plan(Record(), Board(HandedBack(id1, At(10)) with { SnoozedUntil = At(600) }), At(60)));

    [Fact]
    public void A_first_hand_back_moves_since_and_remembers_it_without_the_dot()
    {
        // The nudge is the manager's own work, with nothing for the user, so the Manager button gets no dot.
        var wake = Assert.IsType<ManagerWake.Wake>(Plan(Record(), Board(HandedBack(id1, At(10))), At(45)));
        Assert.Equal(Record(At(45), [id1]), wake.Record);
    }

    [Fact]
    public void A_repeat_hand_back_lights_the_dot_and_a_lit_dot_stays()
    {
        var again = Assert.IsType<ManagerWake.Wake>(Plan(Record(handedBack: [id1]), Board(HandedBack(id1, At(10))), At(45)));
        Assert.True(again.Record.Unread);
        // A later first hand-back does not put out a dot the user has not seen yet.
        var lit = Record(handedBack: [id1]) with { Unread = true };
        var next = Assert.IsType<ManagerWake.Wake>(Plan(lit, Board(HandedBack(id2, At(10))), At(45)));
        Assert.True(next.Record.Unread);
    }

    [Fact]
    public void A_second_hand_back_today_says_do_not_nudge()
    {
        var wake = Assert.IsType<ManagerWake.Wake>(Plan(Record(handedBack: [id1]), Board(HandedBack(id1, At(10))), At(45)));
        Assert.Contains("handed back AGAIN today. Do not nudge", wake.Message);
        Assert.DoesNotContain("PR 512 green", wake.Message);
        Assert.Equal([id1], wake.Record.HandedBack);
    }

    // Deskbar task a72cc5e5: a task handed back because no session of it could be reached is not one a comment wakes, so
    // the wake says UNREACHED and not to nudge it, with the old line, instead of the status line to nudge on.
    [Fact]
    public void A_hand_back_no_session_could_take_says_unreached_and_do_not_nudge()
    {
        var unreached = HandedBack(id1, At(10)) with { StatusLine = StalledTasks.UnreachedLine("PR 512 green") };

        var wake = Assert.IsType<ManagerWake.Wake>(Plan(Record(), Board(unreached), At(45)));

        Assert.Contains("UNREACHED, no session of it can be reached, so a comment wakes nothing. Do not nudge; list it for the user. PR 512 green", wake.Message);
        Assert.DoesNotContain("status line \"", wake.Message);
    }

    // ---- the relay while away (task 7290502b, ManagerWakes.Relay) -----------------------------------------------------
    //
    // The user's pick: tasks' questions go to the manager, for the phone, only while they are away from the PC (30
    // minutes without input, or the screen locked). At the desk the bar shows them and nothing is repeated (6a87df67).

    // A task waiting on the user with `question`, asked at `at` (TaskBoard.Ask sets Raised on every ask).
    static TaskItem Asked(Guid id, DateTimeOffset at, string question = "Merge [PR 512](https://example.test/pull/512)?") =>
        Task(id, "Bar blink", TaskStatus.WaitingOnYou) with { Question = question, Raised = at, WaitingSince = at };

    static ManagerWake Relay(ManagerRecord record, TaskBoard board, DateTimeOffset now, TimeSpan idle, bool locked = false) =>
        ManagerWakes.Relay(record, board, today, now, idle, locked);

    [Fact]
    public void At_the_desk_no_question_is_relayed()
    {
        var record = Record();
        Assert.Equal(new ManagerWake.Nothing(record), Relay(record, Board(Asked(id1, At(50))), At(60), TimeSpan.FromMinutes(29)));
    }

    [Fact]
    public void Away_for_30_minutes_the_new_questions_go_to_the_manager()
    {
        var record = Record(since: At(55));
        var wake = Assert.IsType<ManagerWake.Wake>(Relay(record, Board(Asked(id1, At(40))), At(60), TimeSpan.FromMinutes(30)));

        Assert.StartsWith(ManagerWakes.Prefix, wake.Message);
        Assert.Contains("no keyboard or mouse for 30 minutes", wake.Message);
        Assert.Contains("- 11111111 \"Bar blink\": Merge [PR 512](https://example.test/pull/512)?", wake.Message);
        Assert.Contains($"starting \"{ManagerSession.QuoteMarker}\"", wake.Message);
        Assert.Contains("Not with task ask", wake.Message);
        // The relay keeps its own mark and leaves the event wakes' rhythm alone (it is not held by MinGap either: Since
        // was five minutes ago).
        Assert.Equal(At(60), wake.Record.RelayedThrough);
        Assert.Equal(At(55), wake.Record.Since);
    }

    [Fact]
    public void A_question_asked_before_the_last_input_is_not_relayed()
    {
        var record = Record();
        // Last input at minute 20 (40 minutes before 60); the question came at minute 10, while the user was at the desk.
        Assert.Equal(new ManagerWake.Nothing(record), Relay(record, Board(Asked(id1, At(10))), At(60), TimeSpan.FromMinutes(40)));
    }

    [Fact]
    public void A_locked_screen_counts_as_away_at_once()
    {
        // Locked at minute 57 (the last input); the question came at minute 58.
        var wake = Assert.IsType<ManagerWake.Wake>(Relay(Record(), Board(Asked(id1, At(58))), At(60), TimeSpan.FromMinutes(3), locked: true));
        Assert.Contains("the screen is locked", wake.Message);
    }

    [Fact]
    public void A_relayed_question_is_not_relayed_again_but_a_new_ask_is()
    {
        var record = Record() with { RelayedThrough = At(45) };
        Assert.Equal(new ManagerWake.Nothing(record), Relay(record, Board(Asked(id1, At(40))), At(60), TimeSpan.FromMinutes(50)));

        var wake = Assert.IsType<ManagerWake.Wake>(Relay(record, Board(Asked(id1, At(40)), Asked(id2, At(50), "Pick A or B")), At(60), TimeSpan.FromMinutes(50)));
        Assert.Contains("22222222", wake.Message);
        Assert.DoesNotContain("11111111", wake.Message);
    }

    // The review's bug: Raised moves when a session re-asks the same words or a set-aside question is restored. The same
    // question must not reach the phone again; a changed one must.
    [Fact]
    public void The_same_question_asked_again_is_not_relayed_twice()
    {
        var first = Assert.IsType<ManagerWake.Wake>(Relay(Record(), Board(Asked(id1, At(40))), At(42), TimeSpan.FromMinutes(45)));
        Assert.Equal([ManagerWakes.RelayKey(Asked(id1, At(40)))], first.Record.RelayedQuestions);

        // Re-asked with the same words at minute 50: nothing.
        Assert.IsType<ManagerWake.Nothing>(Relay(first.Record, Board(Asked(id1, At(50))), At(52), TimeSpan.FromMinutes(55)));
        // Re-asked with new words: relayed, and the old key is dropped.
        var changed = Assert.IsType<ManagerWake.Wake>(Relay(first.Record, Board(Asked(id1, At(50), "Merge PR 513?")), At(52), TimeSpan.FromMinutes(55)));
        Assert.Contains("Merge PR 513?", changed.Message);
        Assert.Equal([ManagerWakes.RelayKey(Asked(id1, At(50), "Merge PR 513?"))], changed.Record.RelayedQuestions);
    }

    [Fact]
    public void The_relay_key_is_stable_across_processes()
    {
        // FNV-1a over the trimmed question, not string.GetHashCode (randomised per process): the key is stored.
        Assert.Equal(ManagerWakes.RelayKey(Asked(id1, At(1), " Ship it? ")), ManagerWakes.RelayKey(Asked(id1, At(9), "Ship it?")));
        Assert.Equal("11111111000000000000000000000001:cbf29ce484222325", ManagerWakes.RelayKey(Asked(id1, At(1), "")));
    }

    [Fact]
    public void A_dialog_question_is_marked_as_needing_the_PC()
    {
        var wake = Assert.IsType<ManagerWake.Wake>(
            Relay(Record(), Board(Asked(id1, At(40), $"{DialogQuestion.Lead} Pick A or B")), At(60), TimeSpan.FromMinutes(45)));
        Assert.Contains("waits in a dialog: only the PC can answer it", wake.Message);
    }

    [Fact]
    public void A_burst_waits_for_its_last_question_unless_the_first_has_waited_long()
    {
        var record = Record();
        // The newest is 30 seconds old and the oldest 2 minutes: wait.
        Assert.Equal(new ManagerWake.Nothing(record),
            Relay(record, Board(Asked(id1, At(58)), Asked(id2, At(59.5))), At(60), TimeSpan.FromMinutes(45)));
        // The oldest has waited 5 minutes: go, with both.
        var wake = Assert.IsType<ManagerWake.Wake>(Relay(record, Board(Asked(id1, At(55)), Asked(id2, At(59.5))), At(60), TimeSpan.FromMinutes(45)));
        Assert.Contains("11111111", wake.Message);
        Assert.Contains("22222222", wake.Message);
    }

    [Fact]
    public void Snoozed_tasks_and_yesterdays_manager_relay_nothing()
    {
        var record = Record();
        Assert.Equal(new ManagerWake.Nothing(record),
            Relay(record, Board(Asked(id1, At(40)) with { SnoozedUntil = At(600) }), At(60), TimeSpan.FromMinutes(45)));
        var yesterday = Record() with { Day = today.AddDays(-1) };
        Assert.Equal(new ManagerWake.Nothing(yesterday), Relay(yesterday, Board(Asked(id1, At(40))), At(60), TimeSpan.FromMinutes(45)));
    }

    [Fact]
    public void A_question_keeps_its_lines_and_a_failed_input_reading_counts_as_away()
    {
        // GetLastInputInfo failing reads as TimeSpan.MaxValue (InputActivity); that must not overflow.
        var wake = Assert.IsType<ManagerWake.Wake>(
            Relay(Record(), Board(Asked(id1, At(40), "Pick one:\n1. Ship it\n2. Wait")), At(60), TimeSpan.MaxValue));
        Assert.Contains("Pick one:\n  1. Ship it\n  2. Wait", wake.Message);
        Assert.Contains("no input for a long time", wake.Message);
    }
}
