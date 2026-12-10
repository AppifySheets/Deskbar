using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The reserve stop (ReserveStop, task 543e147b): inside the usage reserve, a background task session working without a
// wake of Petre's behind it is stopped; its task carries ReserveStop.Line until the session works again; once the reserve
// is over and Deskbar's own work may go, an idle stopped session is told to carry on.
public sealed class ReserveStopTests
{
    // The moment the window entered the reserve (the Plan's ownSince); it began 14:10 UTC in the fixtures' story.
    static readonly DateTimeOffset WindowStart = new(2026, 11, 29, 14, 10, 0, TimeSpan.Zero);
    static readonly DateTimeOffset Now = WindowStart.AddHours(4).AddMinutes(30);
    static readonly Guid TaskA = Guid.Parse("543e147b-c1da-48f3-a9b2-a3007d934051");
    static readonly IReadOnlySet<string> None = ImmutableHashSet<string>.Empty;
    const string Marked = ReserveStop.Line + "Sun 19:10";

    static ReserveCandidate Candidate(bool background = true, bool inTurn = true, string line = "working on it",
        DateTimeOffset? ownWakeAt = null, bool sent = false, bool delivered = false, bool subagents = false, bool rests = false) =>
        new(TaskA, "s1", background, inTurn, line, ownWakeAt is { } at ? Maybe.From(at) : Maybe<DateTimeOffset>.None, sent, delivered, subagents,
            rests);

    static IReadOnlyList<ReserveStep> Plan(ReserveCandidate candidate, bool inReserve = true, bool mayResume = false,
        IReadOnlySet<string>? busy = null) =>
        ReserveStop.Plan(inReserve, mayResume, WindowStart, [candidate], busy ?? None);

    [Fact]
    public void A_working_background_session_is_stopped_inside_the_reserve() =>
        Assert.Equal([new ReserveStep.Stop(TaskA, "s1")], Plan(Candidate()));

    [Fact]
    public void Nothing_is_stopped_outside_the_reserve() =>
        Assert.Empty(Plan(Candidate(), inReserve: false, mayResume: true));

    // Petre's own work keeps the reserve: his comment woke it after the window entered the reserve.
    [Fact]
    public void A_session_Petre_woke_inside_the_reserve_keeps_running() =>
        Assert.Empty(Plan(Candidate(ownWakeAt: WindowStart.AddHours(4))));

    // Task baf83d68, Petre's "1a": a wake of his from before the window entered the reserve no longer covers the session.
    // On 2026-11-29 his answers between 22:53 and 23:12 woke a dozen builds, the window crossed 85% at 23:11, and none
    // was stopped because each one's latest wake was his. Now they are; what he wakes once past the line still runs.
    [Fact]
    public void An_own_wake_before_the_reserve_began_does_not_count() =>
        Assert.Equal([new ReserveStep.Stop(TaskA, "s1")], Plan(Candidate(ownWakeAt: WindowStart.AddMinutes(-1))));

    // Deskbar cannot stop a session typed in a VS Code panel or a terminal, and it is Petre's anyway.
    [Fact]
    public void An_interactive_session_is_never_stopped() =>
        Assert.Empty(Plan(Candidate(background: false)));

    // Idle costs nothing: only turns are stopped.
    [Fact]
    public void An_idle_session_is_left_alone() =>
        Assert.Empty(Plan(Candidate(inTurn: false)));

    // Something woke a stopped session again without Petre (its own Monitor): stopped again.
    [Fact]
    public void A_stopped_session_working_again_on_its_own_is_stopped_again() =>
        Assert.Equal([new ReserveStep.Stop(TaskA, "s1")], Plan(Candidate(line: Marked)));

    // Petre commented on a stopped task inside the reserve: it works for him, and the line is no longer true.
    [Fact]
    public void A_stopped_session_Petre_woke_has_its_line_taken_back() =>
        Assert.Equal([new ReserveStep.ClearLine(TaskA, "s1")], Plan(Candidate(line: Marked, ownWakeAt: WindowStart.AddHours(4))));

    [Fact]
    public void A_stopped_session_working_after_the_reserve_has_its_line_taken_back() =>
        Assert.Equal([new ReserveStep.ClearLine(TaskA, "s1")], Plan(Candidate(line: Marked), inReserve: false, mayResume: true));

    [Fact]
    public void A_stopped_idle_session_is_told_to_carry_on_after_the_reserve() =>
        Assert.Equal([new ReserveStep.CarryOn(TaskA, "s1")], Plan(Candidate(inTurn: false, line: Marked), inReserve: false, mayResume: true));

    [Fact]
    public void A_stopped_session_waits_while_still_inside_the_reserve() =>
        Assert.Empty(Plan(Candidate(inTurn: false, line: Marked)));

    // Out of the reserve but the pace is still 0 (the usage watch's hold): the carry-on would only wait, so it is not sent.
    [Fact]
    public void A_carry_on_waits_while_Deskbars_own_work_is_held() =>
        Assert.Empty(Plan(Candidate(inTurn: false, line: Marked), inReserve: false, mayResume: false));

    // NOTHING TO CARRY ON (task ebe5e4c6): a stopped task that waits on Petre or is done is not told to carry on once the
    // reserve is over, which would only reload a cold session; its line is taken back instead.
    [Fact]
    public void A_stopped_task_that_waits_on_Petre_is_let_rest_after_the_reserve() =>
        Assert.Equal([new ReserveStep.LetRest(TaskA, "s1")], Plan(Candidate(inTurn: false, line: Marked, rests: true), inReserve: false, mayResume: true));

    [Fact]
    public void A_hold_until_the_limits_are_back_on_a_waiting_task_is_let_rest_too() =>
        Assert.Equal([new ReserveStep.LetRest(TaskA, "s1")],
            Plan(Candidate(inTurn: false, line: ReserveStop.LimitsHeldLine + " (since 19:20)", rests: true), inReserve: false, mayResume: true));

    // A carry-on told before a restart and not yet delivered, whose task has come to wait on Petre since: let rest as well.
    [Fact]
    public void A_carry_on_not_yet_sent_this_run_on_a_waiting_task_is_let_rest() =>
        Assert.Equal([new ReserveStep.LetRest(TaskA, "s1")], Plan(Candidate(inTurn: false, line: ReserveStop.CarryOnLine, rests: true), inReserve: false, mayResume: true));

    // The rest of the rules do not change for such a task: it waits inside the reserve, and a turn of its inside the
    // reserve is still stopped.
    [Fact]
    public void A_waiting_task_is_otherwise_treated_as_before()
    {
        Assert.Empty(Plan(Candidate(inTurn: false, line: Marked, rests: true)));
        Assert.Empty(Plan(Candidate(inTurn: false, line: Marked, rests: true), inReserve: false, mayResume: false));
        Assert.Equal([new ReserveStep.Stop(TaskA, "s1")], Plan(Candidate(rests: true)));
        Assert.Equal([new ReserveStep.ClearLine(TaskA, "s1")], Plan(Candidate(line: Marked, rests: true), inReserve: false, mayResume: true));
    }

    // Which tasks rest: waiting on Petre with the last word not his, or done. His reply after the question makes the task
    // carry on as before (NOT ONCE HE HAS REPLIED); a session's comment after his reply makes the last word its own again.
    static TaskItem Board(Deskbar.Core.Tasks.TaskStatus status, params TaskComment[] comments) =>
        new(TaskA, "t", Maybe<Guid>.None, status, Marked, Maybe.From("Merge PR 1?"), Now.AddDays(-1), Now.AddHours(-1),
            Now.AddDays(-1), [new TaskSession("s1", @"E:\repos\X", Now.AddDays(-1), Maybe<DateTimeOffset>.None)], comments);

    [Theory]
    [InlineData(Deskbar.Core.Tasks.TaskStatus.WaitingOnYou, true)]
    [InlineData(Deskbar.Core.Tasks.TaskStatus.Done, true)]
    [InlineData(Deskbar.Core.Tasks.TaskStatus.InProgress, false)]
    [InlineData(Deskbar.Core.Tasks.TaskStatus.Backlog, false)]
    public void Waiting_and_done_tasks_rest(Deskbar.Core.Tasks.TaskStatus status, bool rests) =>
        Assert.Equal(rests, ReserveStop.Rests(Board(status)));

    [Fact]
    public void A_waiting_task_Petre_replied_on_does_not_rest()
    {
        var reply = new TaskComment(Guid.NewGuid(), Maybe<string>.None, Now.AddHours(-3), "yes");
        var answer = new TaskComment(Guid.NewGuid(), Maybe.From("s1"), Now.AddHours(-2), "on it");

        Assert.False(ReserveStop.Rests(Board(Deskbar.Core.Tasks.TaskStatus.WaitingOnYou, reply)));
        Assert.True(ReserveStop.Rests(Board(Deskbar.Core.Tasks.TaskStatus.WaitingOnYou, reply, answer)));
    }

    // A stop or a carry-on already in flight for the session: nothing more this poll.
    [Fact]
    public void A_session_already_in_hand_is_skipped() =>
        Assert.Empty(Plan(Candidate(), busy: ImmutableHashSet.Create("s1")));

    // TWO KINDS OF HOLD (task baf83d68, Petre's pick "a" on 2026-12-01): a hold until the limits are back is carried on
    // exactly as a stop at the reserve is, once usage is out of the reserve and the pace has a slot.
    const string LimitsHeld = ReserveStop.LimitsHeldLine + " (since 19:20)";

    [Fact]
    public void A_hold_until_the_limits_are_back_is_carried_on_once_they_are() =>
        Assert.Equal([new ReserveStep.CarryOn(TaskA, "s1")], Plan(Candidate(inTurn: false, line: LimitsHeld), inReserve: false, mayResume: true));

    [Fact]
    public void A_hold_until_the_limits_are_back_waits_while_they_still_limit()
    {
        Assert.Empty(Plan(Candidate(inTurn: false, line: LimitsHeld)));
        Assert.Empty(Plan(Candidate(inTurn: false, line: LimitsHeld), inReserve: false, mayResume: false));
    }

    [Fact]
    public void A_hold_until_the_limits_are_back_has_its_line_taken_back_once_the_session_works() =>
        Assert.Equal([new ReserveStep.ClearLine(TaskA, "s1")], Plan(Candidate(line: LimitsHeld), inReserve: false, mayResume: true));

    // A plain hold never lifts with the limits, in either of its wordings, old or with the moment it was placed.
    [Theory]
    [InlineData(ReserveStop.HeldLine)]
    [InlineData(ReserveStop.LegacyHeldLine)]
    [InlineData("Held by you since Mon 19:20: Start anyway or a comment carries on")]
    public void A_plain_hold_is_never_carried_on(string line)
    {
        Assert.True(ReserveStop.IsHeld(line));
        Assert.False(ReserveStop.StoppedForLimits(line));
        Assert.Empty(Plan(Candidate(inTurn: false, line: line), inReserve: false, mayResume: true));
    }

    [Fact]
    public void The_two_kinds_of_hold_are_told_apart()
    {
        Assert.Equal("Held by you since Mon 19:20: Start anyway or a comment carries on", ReserveStop.HeldSinceLine("Mon 19:20"));
        Assert.False(ReserveStop.IsHeld(LimitsHeld));
        Assert.True(ReserveStop.StoppedForLimits(LimitsHeld));
        // Both kinds are his hold (HeldByHand); a stop at the reserve is Deskbar's, not his.
        Assert.True(ReserveStop.HeldByHand(LimitsHeld));
        Assert.True(ReserveStop.HeldByHand(ReserveStop.HeldSinceLine("Mon 19:20")));
        Assert.False(ReserveStop.HeldByHand(Marked));
        Assert.True(ReserveStop.StoppedForLimits(Marked));
        // The session's own line that only starts like a hold is neither.
        Assert.False(ReserveStop.IsHeld("Held by you since Monday, waiting on the review"));
    }

    // Only a line Deskbar wrote is ever read as a stop; the session's own words are never touched.
    [Fact]
    public void A_line_that_only_mentions_the_reserve_is_not_a_stop() =>
        Assert.Empty(Plan(Candidate(inTurn: false, line: "Waiting: stopped at the usage reserve until later"), inReserve: false, mayResume: true));

    // The carry-on waits for a slot: sent once, not again on every poll.
    [Fact]
    public void A_carry_on_already_sent_is_not_sent_again() =>
        Assert.Empty(Plan(Candidate(inTurn: false, line: ReserveStop.CarryOnLine, sent: true), inReserve: false, mayResume: true));

    // After a Deskbar restart the held carry-on is gone with the memory: it is sent again rather than lost.
    [Fact]
    public void A_carry_on_line_after_a_restart_is_sent_again() =>
        Assert.Equal([new ReserveStep.CarryOn(TaskA, "s1")],
            Plan(Candidate(inTurn: false, line: ReserveStop.CarryOnLine), inReserve: false, mayResume: true));

    // Delivered, and its turn was over before a poll saw it working: the ledger's entry still takes the line back.
    [Fact]
    public void A_delivered_carry_on_takes_its_line_back() =>
        Assert.Equal([new ReserveStep.ClearLine(TaskA, "s1")],
            Plan(Candidate(inTurn: false, line: ReserveStop.CarryOnLine, sent: true, delivered: true), inReserve: false, mayResume: true));

    [Fact]
    public void A_carry_on_line_on_a_working_session_is_taken_back() =>
        Assert.Equal([new ReserveStep.ClearLine(TaskA, "s1")],
            Plan(Candidate(line: ReserveStop.CarryOnLine, sent: true), inReserve: false, mayResume: true));

    [Fact]
    public void Petres_own_reasons_are_his_clicks_comments_and_messages_only()
    {
        Assert.Contains(WakeReason.UserComment, ReserveStop.OwnReasons);
        Assert.Contains(WakeReason.UserStart, ReserveStop.OwnReasons);
        Assert.DoesNotContain(WakeReason.WatchNudge, ReserveStop.OwnReasons);
        Assert.DoesNotContain(WakeReason.ManagerComment, ReserveStop.OwnReasons);
        Assert.DoesNotContain(WakeReason.ReserveResume, ReserveStop.OwnReasons);
        // Task de3fbdb6: the manager relaying his own words skips the pace, so the reserve stop must leave its turn running.
        Assert.Contains(WakeReason.ManagerRelay, ReserveStop.OwnReasons);
    }

    static WakeEntry Wake(int minutes, WakeReason reason, string session = "s1") =>
        new(WindowStart.AddMinutes(minutes), session, Maybe.From(TaskA), reason);

    // Only the LATEST wake counts: Petre's start does not cover a later watch nudge's turn (review of the branch).
    [Fact]
    public void A_later_automatic_wake_takes_the_exemption_away() =>
        Assert.True(ReserveStop.ExemptWakeAt([Wake(10, WakeReason.UserStart), Wake(150, WakeReason.WatchNudge)], "s1", Now).HasNoValue);

    static WakeEntry IntoTurn(int minutes, WakeReason reason) => Wake(minutes, reason) with { IntoTurn = true };

    // Task b99ae6c5, measured 2026-12-08: the user's comment resumed a session the reserve had stopped, the stop's own held
    // carry-on went into that turn 12 seconds later, and the next poll stopped the user's turn. A message of Deskbar's that
    // landed in the running turn does not take it away from the wake that started it.
    [Fact]
    public void A_message_landing_in_the_users_turn_leaves_it_exempt() =>
        Assert.Equal(WindowStart.AddMinutes(150),
            ReserveStop.ExemptWakeAt([Wake(150, WakeReason.UserComment), IntoTurn(151, WakeReason.ReserveResume)], "s1", Now).Value);

    // So does a Stop heard BEFORE the message landed: that was the end of an earlier turn, not of the one it landed in.
    [Fact]
    public void A_stop_before_the_message_landed_does_not_end_its_turn() =>
        Assert.Equal(WindowStart.AddMinutes(150),
            ReserveStop.ExemptWakeAt([Wake(150, WakeReason.UserComment), IntoTurn(152, WakeReason.WatchNudge)], "s1", Now,
                Maybe.From(WindowStart.AddMinutes(151))).Value);

    // Once the turn it landed in has ended, the message counts again: the waiter wakes the next turn with it, and that turn
    // is Deskbar's own work, which the reserve stops.
    [Fact]
    public void Once_that_turn_ended_the_message_owns_the_next_one() =>
        Assert.True(ReserveStop.ExemptWakeAt([Wake(150, WakeReason.UserComment), IntoTurn(151, WakeReason.ReserveResume)], "s1", Now,
            Maybe.From(WindowStart.AddMinutes(160))).HasNoValue);

    // Only Deskbar's own messages stand aside: the user's own words landing in a turn of Deskbar's still say he wants it
    // running, as before.
    [Fact]
    public void The_users_words_landing_in_a_turn_still_exempt_it() =>
        Assert.Equal(WindowStart.AddMinutes(151),
            ReserveStop.ExemptWakeAt([Wake(150, WakeReason.WatchNudge), IntoTurn(151, WakeReason.ManagerRelay)], "s1", Now).Value);

    // An unmarked automatic wake (a resume, which starts a turn of its own) still takes the exemption away.
    [Fact]
    public void A_turn_deskbar_started_is_still_stopped() =>
        Assert.True(ReserveStop.ExemptWakeAt([Wake(150, WakeReason.UserComment), IntoTurn(151, WakeReason.WatchNudge),
            Wake(152, WakeReason.ReserveResume)], "s1", Now).HasNoValue);

    [Fact]
    public void A_latest_own_wake_exempts_the_session() =>
        Assert.Equal(WindowStart.AddMinutes(150),
            ReserveStop.ExemptWakeAt([Wake(10, WakeReason.WatchNudge), Wake(150, WakeReason.UserComment), Wake(200, WakeReason.Parked, "s2")], "s1", Now).Value);

    // The usage investigator runs exactly when usage spikes, on purpose: its wake counts as now, so a reserve that began
    // after it was started (task baf83d68's "1a") still leaves it running.
    [Fact]
    public void The_usage_investigator_is_exempt() =>
        Assert.Equal(Now, ReserveStop.ExemptWakeAt([Wake(10, WakeReason.UsageInvestigation)], "s1", Now).Value);

    [Fact]
    public void The_memory_investigator_is_exempt() =>
        Assert.Equal(Now, ReserveStop.ExemptWakeAt([Wake(10, WakeReason.MemoryInvestigation)], "s1", Now).Value);

    [Fact]
    public void A_session_with_no_wake_is_not_exempt() =>
        Assert.True(ReserveStop.ExemptWakeAt([Wake(10, WakeReason.UserComment, "s2")], "s1", Now).HasNoValue);

    // A reading that dips just under the line must not give stop, carry-on, stop again.
    [Theory]
    [InlineData(2, 30.0, true)]
    [InlineData(2, 4.0, false)]
    [InlineData(0, 30.0, false)]
    [InlineData(3, null, true)]
    public void A_carry_on_needs_a_slot_and_a_margin_above_the_reserve(int pace, double? left, bool may) =>
        Assert.Equal(may, ReserveStop.MayCarryOn(pace, left));

    [Fact]
    public void The_note_carries_the_paces_reason_and_the_reset() =>
        Assert.Equal("Stopped at the usage reserve: the five-hour window is at 86%, inside the 15% kept for you. Deskbar tells it to carry on after the reset at Sun 19:10, or sooner as the reserve shrinks toward it.",
            ReserveStop.StoppedNote("the five-hour window is at 86%, inside the 15% kept for you", false, "Sun 19:10"));

    // Task 7b445bda: on 2026-11-30 a session's background subagents went on writing for 23 minutes after its turn ended.
    // Subagents still writing count as working inside the reserve.
    [Fact]
    public void A_session_whose_subagents_write_after_its_turn_ended_is_stopped_inside_the_reserve() =>
        Assert.Equal([new ReserveStep.Stop(TaskA, "s1")], Plan(Candidate(inTurn: false, subagents: true)));

    [Fact]
    public void Subagents_of_a_session_Petre_woke_inside_the_reserve_keep_running() =>
        Assert.Empty(Plan(Candidate(inTurn: false, subagents: true, ownWakeAt: WindowStart.AddHours(4))));

    [Fact]
    public void Writing_subagents_are_left_alone_outside_the_reserve() =>
        Assert.Empty(Plan(Candidate(inTurn: false, subagents: true), inReserve: false, mayResume: true));

    static TaskSession Session(string id, int joinedHour) =>
        new(id, "E:/repos/x", new DateTimeOffset(2026, 11, 28, joinedHour, 0, 0, TimeSpan.Zero), Maybe<DateTimeOffset>.None);

    static ClaudeAgent Listed(string id, bool process) =>
        new(id, Maybe.From(id[..2]), "E:/repos/x", true, true, "") { HasProcess = process };

    // Task 918365a8 on 2026-11-30: three sessions on record, the running one joined first. The latest by Joined had
    // ended the day before, so the stop and the hold looked at a session with no process.
    [Fact]
    public void The_session_running_in_a_process_is_the_one_to_stop_even_if_it_joined_first() =>
        Assert.Equal("first", ReserveStop.SessionToStop([Session("first", 11), Session("copy", 13), Session("later", 15)],
            [Listed("first", process: true)]).Value.Id);

    // After `claude stop` the session stays listed without a process: still the one followed, through its carry-on.
    [Fact]
    public void A_listed_session_without_a_process_comes_before_one_not_listed() =>
        Assert.Equal("first", ReserveStop.SessionToStop([Session("first", 11), Session("later", 15)],
            [Listed("first", process: false)]).Value.Id);

    [Fact]
    public void With_nothing_listed_the_latest_joined_is_the_one() =>
        Assert.Equal("later", ReserveStop.SessionToStop([Session("first", 11), Session("later", 15)], []).Value.Id);

    [Fact]
    public void Of_two_running_sessions_the_latest_joined_is_the_one() =>
        Assert.Equal("later", ReserveStop.SessionToStop([Session("first", 11), Session("later", 15)],
            [Listed("first", process: true), Listed("later", process: true)]).Value.Id);

    [Fact]
    public void The_reserve_resume_reason_has_its_name() =>
        Assert.Equal("reserve-resume", WakeLedger.Name(WakeReason.ReserveResume));

    // ANOTHER WINDOW (task baf83d68): after an account switch or a reset by hand the reading names another reset, so the
    // moment the old window entered the reserve is forgotten; the same window, either the five hours' or the week's, keeps it.
    [Fact]
    public void Only_the_same_window_keeps_the_moment_the_reserve_began()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var until = now.AddHours(2);
        UsageReading Reading(DateTimeOffset fiveHour, DateTimeOffset week) =>
            new(new UsageWindow(0.4, fiveHour, "allowed", now), new UsageWindow(0.5, week, "allowed", now));

        Assert.True(ReserveStop.StillTheWindow(until, Reading(until.AddSeconds(30), now.AddDays(3))));
        Assert.True(ReserveStop.StillTheWindow(until, Reading(now.AddHours(5), until)));
        // The account switch of 2026-12-01: the five hours reset at 18:00 on the old account, 21:00 on the new one.
        Assert.False(ReserveStop.StillTheWindow(until, Reading(until.AddHours(3), now.AddDays(3))));
        Assert.False(ReserveStop.StillTheWindow(until, null));
    }

    // Deskbar task 7aeaa377: a session that moved to another task is never this task's to stop, even while it runs (it runs
    // for that task); on 2026-12-02 the task it had left took seven reserve stops for it.
    [Fact]
    public void A_session_that_moved_to_another_task_is_never_the_one_to_stop()
    {
        var moved = Session("moved", 15) with { MovedAt = new DateTimeOffset(2026, 11, 28, 16, 0, 0, TimeSpan.Zero) };

        Assert.Equal("first", ReserveStop.SessionToStop([Session("first", 11), moved], [Listed("moved", process: true)]).Value.Id);
        Assert.True(ReserveStop.SessionToStop([moved], [Listed("moved", process: true)]).HasNoValue);
    }

    // --- priority tasks (Deskbar task 861bbb5a) --------------------------------------------------------------------------

    static IReadOnlyList<ReserveStep> PlanPriority(ReserveCandidate candidate, bool inReserve, bool inPriorityReserve, bool priorityMayResume = false) =>
        ReserveStop.Plan(inReserve, mayResume: false, WindowStart, [candidate], None, inPriorityReserve, priorityMayResume);

    // Deskbar task 861bbb5a: inside the 85% reserve but short of the last 5%, a priority task's turn runs on.
    [Fact]
    public void A_priority_session_is_not_stopped_at_the_ordinary_reserve() =>
        Assert.Empty(PlanPriority(Candidate() with { Priority = true }, inReserve: true, inPriorityReserve: false));

    // Deskbar task 861bbb5a: inside the last 5% it is stopped like any other.
    [Fact]
    public void A_priority_session_is_stopped_inside_the_last_five_percent() =>
        Assert.Equal([new ReserveStep.Stop(TaskA, "s1")],
            PlanPriority(Candidate() with { Priority = true }, inReserve: true, inPriorityReserve: true));

    // Deskbar task 861bbb5a: an ordinary task is stopped at the reserve as before, whatever the priority line says.
    [Fact]
    public void An_ordinary_session_is_still_stopped_at_the_ordinary_reserve() =>
        Assert.Equal([new ReserveStep.Stop(TaskA, "s1")], PlanPriority(Candidate(), inReserve: true, inPriorityReserve: false));

    // Deskbar task 861bbb5a: a priority session stopped at the reserve before it was marked is told to carry on once the
    // 5% line allows, though the ordinary reserve still holds.
    [Fact]
    public void A_priority_session_stopped_at_the_reserve_carries_on_past_it() =>
        Assert.Equal([new ReserveStep.CarryOn(TaskA, "s1")],
            PlanPriority(Candidate(inTurn: false, line: Marked) with { Priority = true }, inReserve: true, inPriorityReserve: false,
                priorityMayResume: true));

    // Deskbar task 861bbb5a, review: his hold until the limits are back wins over the mark. Under the priority line but
    // still inside the ordinary reserve, a priority session he held that way is not told to carry on.
    [Fact]
    public void A_priority_session_held_by_hand_until_the_limits_are_back_is_not_carried_on() =>
        Assert.Empty(PlanPriority(Candidate(inTurn: false, line: ReserveStop.LimitsHeldLine) with { Priority = true }, inReserve: true,
            inPriorityReserve: false, priorityMayResume: true));
}
