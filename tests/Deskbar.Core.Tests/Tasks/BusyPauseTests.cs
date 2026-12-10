using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The soft pause (BusyPause, task c454d19a): while the machine is busy a working background session is told once per spell
// to finish its step and wait; once its turn ends its task carries BusyPause.Line; once the machine calms down it is told to
// carry on, paced; once it works again the line goes.
public sealed class BusyPauseTests
{
    static readonly DateTimeOffset Spell = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    static readonly Guid TaskA = Guid.Parse("c454d19a-d97c-4d5a-a30e-d438e93ce367");
    static readonly IReadOnlySet<string> None = ImmutableHashSet<string>.Empty;

    static BusyCandidate Candidate(bool background = true, bool inTurn = true, string line = "building", DateTimeOffset? own = null,
        DateTimeOffset? told = null, bool landed = true, bool sent = false, bool delivered = false, bool pauseTurn = false,
        bool done = false, bool finished = false) =>
        new(TaskA, "s1", background, inTurn, line, own is { } at ? Maybe.From(at) : Maybe<DateTimeOffset>.None,
            told is { } t ? Maybe.From(t) : Maybe<DateTimeOffset>.None, told.HasValue && landed, sent, delivered, pauseTurn, done,
            Finished: finished);

    static IReadOnlyList<BusyStep> Plan(BusyCandidate candidate, bool busy = true, bool mayCarryOn = false, IReadOnlySet<string>? inFlight = null,
        bool finishedMayCarryOn = false) =>
        BusyPause.Plan(busy ? Maybe.From(Spell) : Maybe<DateTimeOffset>.None, mayCarryOn, [candidate], inFlight ?? None,
            finishedMayCarryOn: finishedMayCarryOn);

    [Fact]
    public void A_working_background_session_is_told_to_pause_while_the_machine_is_busy() =>
        Assert.Equal([new BusyStep.Pause(TaskA, "s1")], Plan(Candidate()));

    [Fact]
    public void Nothing_is_paused_while_the_machine_is_calm() =>
        Assert.Empty(Plan(Candidate(), busy: false, mayCarryOn: true));

    [Fact]
    public void It_is_told_once_per_spell() =>
        Assert.Empty(Plan(Candidate(told: Spell.AddMinutes(1))));

    // A new spell after a calm one tells it again.
    [Fact]
    public void A_new_spell_tells_it_again() =>
        Assert.Equal([new BusyStep.Pause(TaskA, "s1")], Plan(Candidate(told: Spell.AddHours(-1))));

    [Fact]
    public void An_interactive_session_is_never_paused() =>
        Assert.Empty(Plan(Candidate(background: false)));

    // Petre woke it (or has its terminal open) after the spell began: his choice, it runs.
    [Fact]
    public void A_session_Petre_woke_during_the_spell_keeps_running() =>
        Assert.Empty(Plan(Candidate(own: Spell.AddMinutes(3))));

    [Fact]
    public void A_wake_of_his_from_before_the_spell_does_not_cover_it() =>
        Assert.Equal([new BusyStep.Pause(TaskA, "s1")], Plan(Candidate(own: Spell.AddMinutes(-10))));

    [Fact]
    public void Once_its_turn_ends_its_task_is_marked() =>
        Assert.Equal([new BusyStep.Mark(TaskA, "s1")], Plan(Candidate(inTurn: false, told: Spell.AddMinutes(1))));

    // Deskbar-reports #20 (2026-12-03): four paused sessions ended their turns with a background build or a Monitor still
    // running, so `claude agents` went on listing them busy/working. Read from the list alone they were in a turn for good,
    // never marked and never told to carry on. The App now asks ClaudeRunning.InTurn, where the Stop hook after the last
    // prompt wins: the task is marked, and once the machine is calm the session is told to carry on.
    [Fact]
    public void A_paused_session_waiting_on_its_own_background_job_is_marked_then_carried_on()
    {
        var row = new ClaudeAgent("s1", "s1", @"E:\repos\X", true, true, "") { State = Maybe.From("working") };
        var started = new Dictionary<string, DateTimeOffset> { ["s1"] = Spell.AddMinutes(-3) };
        var ended = new Dictionary<string, DateTimeOffset> { ["s1"] = Spell.AddMinutes(2) };
        var inTurn = ClaudeRunning.InTurn(row, started, ended);

        Assert.Equal([new BusyStep.Mark(TaskA, "s1")], Plan(Candidate(inTurn: inTurn, told: Spell.AddMinutes(1))));
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1")], Plan(Candidate(inTurn: inTurn, line: BusyPause.Line), busy: false, mayCarryOn: true));
    }

    // After a Deskbar restart no hook has been heard, so the list decides, and a session waiting on its own background job
    // reads as in a turn. Its latest wake is still the pause (PauseTurn), so that turn is not work: once calm it is told to
    // carry on all the same, and the line does not stand for good.
    [Fact]
    public void Calm_again_a_marked_session_in_the_pauses_own_turn_is_told_to_carry_on()
    {
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1")], Plan(Candidate(line: BusyPause.Line, pauseTurn: true), busy: false, mayCarryOn: true));
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1")], Plan(Candidate(line: BusyPause.CarryOnLine, pauseTurn: true), busy: false, mayCarryOn: true));
        Assert.Empty(Plan(Candidate(line: BusyPause.Line, pauseTurn: true), busy: false, mayCarryOn: false));
    }

    // It waits for "carry on" even when the spell ended before its turn did.
    [Fact]
    public void It_is_marked_even_when_the_spell_ended_first() =>
        Assert.Equal([new BusyStep.Mark(TaskA, "s1")], Plan(Candidate(inTurn: false, told: Spell.AddMinutes(1)), busy: false, mayCarryOn: true));

    // CommentWaker dropped the message because the turn ended first: the session finished on its own, nothing waits.
    [Fact]
    public void A_pause_that_never_landed_marks_nothing() =>
        Assert.Empty(Plan(Candidate(inTurn: false, told: Spell.AddMinutes(1), landed: false)));

    // The reserve stop stopped it, or Petre held it, after it was told to pause: their line stays.
    [Fact]
    public void Another_record_on_the_task_is_never_overwritten()
    {
        Assert.Empty(Plan(Candidate(inTurn: false, told: Spell, line: ReserveStop.Line + "Sun 19:10")));
        Assert.Empty(Plan(Candidate(inTurn: false, told: Spell, line: ReserveStop.HeldLine)));
    }

    [Fact]
    public void A_session_never_told_is_not_marked() =>
        Assert.Empty(Plan(Candidate(inTurn: false)));

    [Fact]
    public void A_marked_session_waits_while_the_machine_is_busy() =>
        Assert.Empty(Plan(Candidate(inTurn: false, line: BusyPause.Line, told: Spell)));

    [Fact]
    public void Calm_again_a_marked_session_is_told_to_carry_on() =>
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1")], Plan(Candidate(inTurn: false, line: BusyPause.Line), busy: false, mayCarryOn: true));

    // The pace is 0 for another reason (the reserve, a hold): the carry-on waits.
    [Fact]
    public void The_carry_on_waits_while_Deskbars_own_work_may_not_go() =>
        Assert.Empty(Plan(Candidate(inTurn: false, line: BusyPause.Line), busy: false, mayCarryOn: false));

    [Fact]
    public void A_carry_on_already_sent_is_not_sent_again() =>
        Assert.Empty(Plan(Candidate(inTurn: false, line: BusyPause.CarryOnLine, sent: true), busy: false, mayCarryOn: true));

    // After a Deskbar restart nothing in memory says it was sent: sent again, never left waiting for good.
    [Fact]
    public void A_carry_on_line_from_before_a_restart_is_sent_again() =>
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1")], Plan(Candidate(inTurn: false, line: BusyPause.CarryOnLine), busy: false, mayCarryOn: true));

    [Fact]
    public void A_delivered_carry_on_takes_the_line_back() =>
        Assert.Equal([new BusyStep.ClearLine(TaskA, "s1")],
            Plan(Candidate(inTurn: false, line: BusyPause.CarryOnLine, sent: true, delivered: true), busy: false, mayCarryOn: true));

    // Working again while marked (Petre commented): the line goes, even while the machine is still busy.
    [Fact]
    public void Working_again_takes_the_line_back() =>
        Assert.Equal([new BusyStep.ClearLine(TaskA, "s1")], Plan(Candidate(line: BusyPause.Line, own: Spell.AddMinutes(2))));

    // Review of the branch: a pause folded into the inbox at the turn's end starts a turn of its own. That turn is the
    // session reading "wait": the line stays, and it is not told again. Once calm it is told to carry on even so
    // (Deskbar-reports #20): the carry-on is read at that turn's Stop, and after a restart that "turn" may be only a
    // background job the list calls working.
    [Fact]
    public void The_turn_the_pause_itself_started_keeps_the_line()
    {
        Assert.Empty(Plan(Candidate(line: BusyPause.Line, pauseTurn: true)));
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1")], Plan(Candidate(line: BusyPause.Line, pauseTurn: true), busy: false, mayCarryOn: true));
    }

    [Fact]
    public void A_marked_session_working_again_during_the_spell_is_not_told_again() =>
        Assert.Empty(Plan(Candidate(pauseTurn: true)));

    // A session that ended its step with `task done` waits for nothing: never marked, and a line it carries goes.
    [Fact]
    public void A_Done_task_is_never_marked_or_carried_on()
    {
        Assert.Empty(Plan(Candidate(inTurn: false, told: Spell, done: true)));
        Assert.Equal([new BusyStep.ClearLine(TaskA, "s1")], Plan(Candidate(inTurn: false, line: BusyPause.Line, done: true), busy: false, mayCarryOn: true));
    }

    // Review of the branch: the pause lands inside Petre's own turn and must not take its reserve exemption away.
    [Fact]
    public void The_pause_does_not_stand_in_front_of_the_wake_that_started_the_turn()
    {
        var comment = new WakeEntry(Spell, "s1", Maybe.From(TaskA), WakeReason.UserComment);
        var pause = new WakeEntry(Spell.AddMinutes(5), "s1", Maybe.From(TaskA), WakeReason.MachineBusyPause);

        Assert.Equal(Maybe.From(Spell), ReserveStop.ExemptWakeAt([comment, pause], "s1", Spell.AddMinutes(6)));
    }

    [Fact]
    public void A_session_in_flight_is_left_alone() =>
        Assert.Empty(Plan(Candidate(), inFlight: ImmutableHashSet.Create("s1")));

    [Fact]
    public void The_lines_count_as_marked_and_nothing_else_does()
    {
        Assert.True(BusyPause.Marked(BusyPause.Line));
        Assert.True(BusyPause.Marked(BusyPause.CarryOnLine));
        Assert.False(BusyPause.Marked("Waiting for review"));
    }

    // Deskbar task d2952322: told at 11:28:58, Deskbar restarted at 11:30:20, the turn ended after it, and the new run had
    // no memory of the pause, so the task was never marked and never told to carry on. The ledger is on disk.
    static WakeEntry Wake(string session, WakeReason reason, DateTimeOffset at) => new(at, session, Maybe.From(TaskA), reason);

    [Fact]
    public void A_pause_nothing_followed_is_taken_up_after_a_restart()
    {
        var pause = Spell.AddMinutes(1);
        var entries = new[] { Wake("s1", WakeReason.UserStart, Spell), Wake("s1", WakeReason.MachineBusyPause, pause) };

        Assert.Equal([KeyValuePair.Create("s1", pause)], BusyPause.Unanswered(entries, Spell.AddMinutes(3)));
    }

    // The carry-on, a comment or a stall ask after the pause: the pause is no longer the last word.
    [Fact]
    public void A_pause_followed_by_another_wake_is_not_taken_up()
    {
        var entries = new[] { Wake("s1", WakeReason.MachineBusyPause, Spell), Wake("s1", WakeReason.StallAsk, Spell.AddMinutes(20)) };

        Assert.Empty(BusyPause.Unanswered(entries, Spell.AddMinutes(30)));
    }

    // The ledger's entries need not come in time order (WakeLedger's header): the latest by time decides.
    [Fact]
    public void The_latest_wake_decides_whatever_the_order()
    {
        var entries = new[] { Wake("s1", WakeReason.MachineBusyPause, Spell.AddMinutes(5)), Wake("s1", WakeReason.UserComment, Spell) };

        Assert.Equal([KeyValuePair.Create("s1", Spell.AddMinutes(5))], BusyPause.Unanswered(entries, Spell.AddMinutes(6)));
    }

    [Fact]
    public void A_pause_older_than_RecoverFor_is_left()
    {
        var entries = new[] { Wake("s1", WakeReason.MachineBusyPause, Spell) };

        Assert.Empty(BusyPause.Unanswered(entries, Spell + BusyPause.RecoverFor + TimeSpan.FromMinutes(1)));
    }

    // The earlier run marked it before the restart (its note is on the thread after the pause): not taken up again, so a
    // line the session wrote since is not overwritten. Petre's own words, or a note from before the pause, do not count.
    [Fact]
    public void A_pause_the_earlier_run_marked_is_known_by_its_note()
    {
        var pause = Spell.AddMinutes(1);
        TaskItem With(params TaskComment[] comments) =>
            new(TaskA, "task", Guid.NewGuid(), Deskbar.Core.Tasks.TaskStatus.InProgress, "", Maybe<string>.None, Spell, Spell, Spell, [], comments);
        TaskComment Note(string? by, DateTimeOffset at) => new(Guid.NewGuid(), by is null ? Maybe<string>.None : Maybe.From(by), at, BusyPause.MarkNote);

        Assert.True(BusyPause.MarkedSince(With(Note(TaskComment.DeskbarAuthor, pause.AddMinutes(2))), pause));
        Assert.False(BusyPause.MarkedSince(With(Note(TaskComment.DeskbarAuthor, Spell)), pause));
        Assert.False(BusyPause.MarkedSince(With(Note(null, pause.AddMinutes(2))), pause));
        Assert.False(BusyPause.MarkedSince(With(), pause));
    }

    // Taken up as told, the turn's end marks the task, and once calm (and measured) the carry-on goes.
    [Fact]
    public void A_pause_taken_up_is_marked_and_then_carried_on()
    {
        var told = Spell.AddMinutes(1);

        Assert.Equal([new BusyStep.Mark(TaskA, "s1")], Plan(Candidate(inTurn: false, told: told, pauseTurn: true), busy: false, mayCarryOn: true));
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1")], Plan(Candidate(inTurn: false, line: BusyPause.Line, pauseTurn: true), busy: false, mayCarryOn: true));
    }

    // --- finished tasks (Deskbar task c200edf4) ----------------------------------------------------------------------------
    // 2026-12-08: an iam.ge task whose pull request had merged and deployed, its session answering a problem report, was
    // told to pause at 00:01 and 00:07 and marked twice. Petre: "for a finished task, it shouldn't be limited by resources".

    [Fact]
    public void A_finished_tasks_session_is_never_told_to_pause() =>
        Assert.Empty(Plan(Candidate(finished: true), finishedMayCarryOn: true));

    // Paused before its pull request merged: told to carry on while the machine is still busy, without a Mark first.
    [Fact]
    public void A_finished_task_whose_pause_landed_is_carried_on_at_once_without_a_mark() =>
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1")],
            Plan(Candidate(inTurn: false, told: Spell.AddMinutes(1), finished: true), finishedMayCarryOn: true));

    [Fact]
    public void A_finished_task_already_marked_is_carried_on_while_the_machine_is_busy() =>
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1")],
            Plan(Candidate(inTurn: false, line: BusyPause.Line, finished: true), finishedMayCarryOn: true));

    // The usage still holds it (the reserve, the watch's hold): marked as before, carried on once the usage allows.
    [Fact]
    public void A_finished_task_waits_when_the_usage_holds_Deskbars_work()
    {
        Assert.Equal([new BusyStep.Mark(TaskA, "s1")], Plan(Candidate(inTurn: false, told: Spell.AddMinutes(1), finished: true)));
        Assert.Empty(Plan(Candidate(inTurn: false, line: BusyPause.Line, finished: true)));
    }

    // Unfinished work still waits out the spell, whatever the usage allows.
    [Fact]
    public void An_unfinished_task_still_waits_out_the_spell() =>
        Assert.Empty(Plan(Candidate(inTurn: false, line: BusyPause.Line), finishedMayCarryOn: true));

    // A low-memory stop waits for memory to have room even on a finished task: Claude Code would only stop it again.
    [Fact]
    public void A_finished_task_waiting_on_a_low_memory_stop_still_waits_for_room() =>
        Assert.Empty(Plan(Candidate(inTurn: false, line: BusyPause.ReapLine, finished: true) with { Reaped = Maybe.From(Spell) },
            finishedMayCarryOn: true));

    // --- priority tasks (Deskbar task 861bbb5a) --------------------------------------------------------------------------

    // Deskbar task 861bbb5a: the busy machine does not pause a priority task's working session.
    [Fact]
    public void A_priority_session_is_not_paused_while_the_machine_is_busy() =>
        Assert.Empty(Plan(Candidate() with { Priority = true }));

    // Deskbar task 861bbb5a: the same session without the mark is paused.
    [Fact]
    public void The_same_session_without_priority_is_paused_while_the_machine_is_busy() =>
        Assert.Equal([new BusyStep.Pause(TaskA, "s1")], Plan(Candidate() with { Priority = false }));
}
