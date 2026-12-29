using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// STALLED TASKS (spec docs/superpowers/specs/2026-11-23-stalled-claude-tasks-design.md). Petre: "i want the tasks that
// haven't had any progress from claude and are still open to reappear for me to act upon". A Claude task no session has
// been busy on for 15 minutes is handed back to him; a busy session takes it back.
public sealed class StalledTasksTests
{
    static readonly DateTimeOffset t0 = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);
    static readonly Guid ws = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid id1 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    static readonly Guid id2 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    static readonly ImmutableDictionary<Guid, DateTimeOffset> NoneBusy = ImmutableDictionary<Guid, DateTimeOffset>.Empty;
    static readonly IReadOnlySet<string> Nobody = new HashSet<string>();
    static readonly IReadOnlySet<string> S1Works = new HashSet<string> { "s1" };

    static TaskSession Session(string id) => new(id, @"C:\repos\TaskSpaces", t0, Maybe<DateTimeOffset>.None);

    // A Claude task created at t0, In progress and Claude's.
    static TaskBoard Claudes(TaskBoard board, Guid id, string session = "s1") =>
        board.Create("Tasks redesign", ws, Session(session), t0, id).Value.Board;

    static TaskItem Get(TaskBoard board, Guid id) => board.Tasks.Single(t => t.Id == id);

    static DateTimeOffset At(int minutes) => t0.AddMinutes(minutes);

    // Two polls: the one that asks the quiet task's session (task 8710ac09), and the one StalledTasks.Answer later that
    // hands it back because nothing was heard. The busy sets are the same for both.
    static StalledStep Unanswered(TaskBoard board, IReadOnlySet<string> busy, IReadOnlySet<string> working,
        ImmutableDictionary<Guid, DateTimeOffset> lastBusy, DateTimeOffset at)
    {
        var asked = StalledTasks.Step(board, busy, working, lastBusy, at);
        return StalledTasks.Step(asked.Board, busy, working, asked.LastBusy, at + StalledTasks.Answer, asked.Nudged);
    }

    [Fact]
    public void Quiet_for_15_minutes_hands_the_task_back()
    {
        var step = Unanswered(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));

        Assert.Equal(Assignee.Me, Get(step.Board, id1).Assignee);
        Assert.True(Get(step.Board, id1).HandedBack.HasValue);
        Assert.Equal([id1], step.HandedBack);
        Assert.Empty(step.TakenBack);
    }

    // DESKBAR FOLLOWS THE MERGE (Deskbar task c8e6967d, spec 2026-11-27-repo-watcher-design.md): a task whose merge commit's
    // runs Deskbar follows is quiet on purpose, so it is neither asked nor handed back.
    [Fact]
    public void FollowedMergeGetsNoStalledNudge()
    {
        var board = Claudes(TaskBoard.Empty, id1);

        var step = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(30), following: new HashSet<Guid> { id1 });

        Assert.Empty(step.Nudge);
        Assert.Same(board, step.Board);
    }

    [Fact]
    public void FollowedMergeIsNotHandedBack()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        Assert.Equal([id1], asked.Nudge);

        var later = StalledTasks.Step(asked.Board, Nobody, Nobody, asked.LastBusy, At(15) + StalledTasks.Answer, asked.Nudged,
            following: new HashSet<Guid> { id1 });

        Assert.Empty(later.HandedBack);
        Assert.Equal(Assignee.Claude, Get(later.Board, id1).Assignee);
    }

    // Review Focus 3: a restart forgets the follow (it is in memory only), so the same quiet task is asked again.
    [Fact]
    public void WithoutFollowTheStalledNudgeReturns()
    {
        var step = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(30), following: new HashSet<Guid>());

        Assert.Equal([id1], step.Nudge);
    }

    // A4 of the limit-resume fix (2026-11-28): the ask went to limit-stopped sessions every 15 minutes all through the
    // limit. A task whose latest session waits for the usage limit is neither asked nor handed back, and its clock restarts
    // so it gets a fresh 15 minutes once the limit lifts.
    [Fact]
    public void A_task_waiting_for_the_usage_limit_is_neither_asked_nor_handed_back()
    {
        var held = new HashSet<string> { "s1" };
        var board = Claudes(TaskBoard.Empty, id1);

        var quiet = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(30), limitHeld: held);
        Assert.Empty(quiet.Nudge);
        Assert.Same(board, quiet.Board);
        Assert.Equal(At(30), quiet.LastBusy[id1]);

        // An ask made before the limit stopped it is dropped, not turned into a hand-back.
        var asked = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(15));
        var later = StalledTasks.Step(asked.Board, Nobody, Nobody, asked.LastBusy, At(15) + StalledTasks.Answer, asked.Nudged, limitHeld: held);
        Assert.Empty(later.HandedBack);
        Assert.Empty(later.Nudged);
        Assert.Equal(Assignee.Claude, Get(later.Board, id1).Assignee);

        // After the limit: quiet is counted from the last poll that saw it held.
        Assert.Empty(StalledTasks.Step(later.Board, Nobody, Nobody, later.LastBusy, At(30), later.Nudged).Nudge);
        Assert.Equal([id1], StalledTasks.Step(later.Board, Nobody, Nobody, later.LastBusy, At(20) + StalledTasks.Answer + StalledTasks.After, later.Nudged).Nudge);
    }

    // Task 5c939199 (2026-11-30): tasks handed back while their killed sessions sat in the keeper's queue stayed under
    // "Went quiet" for hours, although nothing waited on Petre. Once the keeper itself will resume the session in turn
    // (turnHeld), the handed-back task is Claude's again, waiting its turn, with its UpdatedAt (its queue place) kept.
    [Fact]
    public void A_handed_back_task_whose_session_waits_its_turn_goes_back_to_Claude()
    {
        var handedBack = Unanswered(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        Assert.Equal(Assignee.Me, Get(handedBack.Board, id1).Assignee);
        var updated = Get(handedBack.Board, id1).UpdatedAt;
        var turn = new HashSet<string> { "s1" };

        var step = StalledTasks.Step(handedBack.Board, Nobody, Nobody, handedBack.LastBusy, At(40), handedBack.Nudged,
            limitHeld: turn, holdAsks: true, askInTurn: true, turnHeld: turn);

        Assert.Equal(Assignee.Claude, Get(step.Board, id1).Assignee);
        Assert.False(Get(step.Board, id1).HandedBack.HasValue);
        Assert.Equal(updated, Get(step.Board, id1).UpdatedAt);
        Assert.Equal([id1], step.WaitsItsTurn);
        Assert.Empty(step.TakenBack);
        Assert.Empty(step.HandedBack);
        Assert.Empty(step.Nudge);

        // While it waits it is neither asked nor handed back again, even at the cap under the pace, and even when the
        // caller passes turnHeld alone.
        var waiting = StalledTasks.Step(step.Board, Nobody, Nobody, step.LastBusy, At(90), step.Nudged,
            holdAsks: true, askInTurn: true, turnHeld: turn);
        Assert.Same(step.Board, waiting.Board);
        Assert.Empty(waiting.WaitsItsTurn);
    }

    // Review of the branch: a session held only for the ask (limitHeld: a click's wake, the settle window after a restart)
    // is not its turn coming, so the handed-back task stays with Petre. So does one whose session nothing holds.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_handed_back_task_whose_session_is_not_waiting_its_turn_stays_with_Petre(bool heldForTheAsk)
    {
        var handedBack = Unanswered(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));

        var step = StalledTasks.Step(handedBack.Board, Nobody, Nobody, handedBack.LastBusy, At(40), handedBack.Nudged,
            limitHeld: heldForTheAsk ? new HashSet<string> { "s1" } : null, turnHeld: new HashSet<string> { "another" });

        Assert.Same(handedBack.Board, step.Board);
        Assert.Equal(Assignee.Me, Get(step.Board, id1).Assignee);
        Assert.Empty(step.WaitsItsTurn);
    }

    // Once the keeper has resumed it and the session goes quiet again, the usual rule asks it.
    [Fact]
    public void A_task_back_from_its_turn_is_asked_again_when_quiet()
    {
        var handedBack = Unanswered(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        var waiting = StalledTasks.Step(handedBack.Board, Nobody, Nobody, handedBack.LastBusy, At(40), handedBack.Nudged,
            turnHeld: new HashSet<string> { "s1" });

        var quietAgain = StalledTasks.Step(waiting.Board, Nobody, Nobody, waiting.LastBusy, At(40) + StalledTasks.After, waiting.Nudged);

        Assert.Equal([id1], quietAgain.Nudge);
    }

    // Review of the limit-resume fix: at the cap on running task sessions no ask is sent (it could only wait unread in a
    // dead session's inbox) and nothing is handed back; the next poll under the cap asks as usual.
    [Fact]
    public void At_the_cap_a_quiet_task_is_neither_asked_nor_handed_back()
    {
        var board = Claudes(TaskBoard.Empty, id1);

        var held = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(30), holdAsks: true);
        Assert.Empty(held.Nudge);
        Assert.Same(board, held.Board);

        var asked = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(15));
        var later = StalledTasks.Step(asked.Board, Nobody, Nobody, asked.LastBusy, At(15) + StalledTasks.Answer, asked.Nudged, holdAsks: true);
        Assert.Empty(later.HandedBack);
        Assert.Equal(Assignee.Claude, Get(later.Board, id1).Assignee);

        Assert.Equal([id1], StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(31)).Nudge);
    }

    // Deskbar task bb52a87a (2026-11-30): at the cap under the PACE, which can last hours, a quiet task used to be handed
    // straight back to Petre unasked, and 30 tasks with merged pull requests sat under "Went quiet" for it. Now it is asked
    // as anywhere else: the ask waits its turn for a slot in CommentWaker, and the task stays Claude's. An ask already
    // standing is handed back after its answer time as usual.
    [Fact]
    public void At_the_cap_under_the_pace_a_quiet_task_is_asked_in_turn_and_stays_with_Claude()
    {
        var board = Claudes(TaskBoard.Empty, id1);

        var quiet = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(15), holdAsks: true, askInTurn: true);
        Assert.Equal([id1], quiet.Nudge);
        Assert.Empty(quiet.HandedBack);
        Assert.Same(board, quiet.Board);
        Assert.Equal(At(15), quiet.Nudged[id1]);

        var asked = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(15));
        var later = StalledTasks.Step(asked.Board, Nobody, Nobody, asked.LastBusy, At(15) + StalledTasks.Answer, asked.Nudged,
            holdAsks: true, askInTurn: true);
        Assert.Equal([id1], later.HandedBack);
        Assert.True(Get(later.Board, id1).HandBackAsked);
    }

    // Deskbar task bb52a87a: while a wake of Deskbar's for the task waits in CommentWaker for a slot (waitsForSlot), the task
    // waits its turn: it is neither asked again nor handed back, however long the wait, and the Answer of an ask standing
    // for it counts from the poll the wait ended, so its session gets the whole five minutes once the ask reaches it.
    [Fact]
    public void A_task_whose_wake_waits_for_a_slot_is_neither_asked_nor_handed_back_and_its_answer_counts_from_the_release()
    {
        var slot = new HashSet<Guid> { id1 };
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15), holdAsks: true, askInTurn: true);

        var waiting = StalledTasks.Step(asked.Board, Nobody, Nobody, asked.LastBusy, At(90), asked.Nudged,
            holdAsks: true, askInTurn: true, waitsForSlot: slot);
        Assert.Empty(waiting.HandedBack);
        Assert.Empty(waiting.Nudge);
        Assert.Same(asked.Board, waiting.Board);
        Assert.Equal(At(90), waiting.Nudged[id1]);
        Assert.Equal(At(90), waiting.LastBusy[id1]);

        // The ask went at 90: four minutes on it still stands, and once its Answer has passed unanswered it comes to Petre.
        var delivered = StalledTasks.Step(waiting.Board, Nobody, Nobody, waiting.LastBusy, At(94), waiting.Nudged, holdAsks: true, askInTurn: true);
        Assert.Empty(delivered.HandedBack);
        var unanswered = StalledTasks.Step(delivered.Board, Nobody, Nobody, delivered.LastBusy, At(90) + StalledTasks.Answer, delivered.Nudged,
            holdAsks: true, askInTurn: true);
        Assert.Equal([id1], unanswered.HandedBack);
    }

    // A session's word while its ask waited still answers it: the wait refreshes only an ask still standing.
    [Fact]
    public void A_word_from_the_session_while_its_ask_waits_answers_the_ask()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15), holdAsks: true, askInTurn: true);
        var answered = asked.Board.SetStatusLine(id1, "Waits on CI", At(16)).Value;

        var step = StalledTasks.Step(answered, Nobody, Nobody, asked.LastBusy, At(20), asked.Nudged,
            holdAsks: true, askInTurn: true, waitsForSlot: new HashSet<Guid> { id1 });

        Assert.Empty(step.Nudged);
    }

    // A HAND-BACK MADE WITHOUT AN ASK GETS ITS ONE ASK (Deskbar task bb52a87a). Every hand-back stored before the change
    // lacks the HandBackAsked mark: the task goes back to Claude with its UpdatedAt kept, and its session is asked. When
    // the session says nothing, the task comes back to Petre marked, and is not asked again.
    static TaskBoard HandedBackUnasked(TaskBoard board, Guid id, Func<TaskItem, TaskItem>? also = null) =>
        new(board.Tasks.Select(t => t.Id == id
            ? (also ?? (x => x))(t with { Assignee = Assignee.Me, HandedBack = At(15), HandBackAsked = false, UpdatedAt = At(15) })
            : t).ToArray());

    [Fact]
    public void A_task_handed_back_without_an_ask_is_taken_back_and_asked_once()
    {
        var board = HandedBackUnasked(Claudes(TaskBoard.Empty, id1), id1);

        var step = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(120), holdAsks: true, askInTurn: true);

        Assert.Equal([id1], step.Unasked);
        Assert.Equal([id1], step.Nudge);
        Assert.Equal(Assignee.Claude, Get(step.Board, id1).Assignee);
        Assert.False(Get(step.Board, id1).HandedBack.HasValue);
        Assert.Equal(At(15), Get(step.Board, id1).UpdatedAt);
        Assert.Empty(step.TakenBack);

        // Unanswered: back to Petre, marked, and left there.
        var unanswered = StalledTasks.Step(step.Board, Nobody, Nobody, step.LastBusy, At(120) + StalledTasks.Answer, step.Nudged);
        Assert.Equal([id1], unanswered.HandedBack);
        Assert.True(Get(unanswered.Board, id1).HandBackAsked);
        var after = StalledTasks.Step(unanswered.Board, Nobody, Nobody, unanswered.LastBusy, At(300), unanswered.Nudged);
        Assert.Same(unanswered.Board, after.Board);
        Assert.Empty(after.Nudge);
        Assert.Empty(after.Unasked);
    }

    // A hand-back that already followed an ask (the mark) stays with Petre: the one ask was made.
    [Fact]
    public void A_task_handed_back_after_its_ask_is_not_asked_again()
    {
        var handedBack = Unanswered(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        Assert.True(Get(handedBack.Board, id1).HandBackAsked);

        var step = StalledTasks.Step(handedBack.Board, Nobody, Nobody, handedBack.LastBusy, At(200), handedBack.Nudged);

        Assert.Same(handedBack.Board, step.Board);
        Assert.Empty(step.Unasked);
        Assert.Empty(step.Nudge);
    }

    // Left alone: a snoozed task, one Petre held by hand, one whose session waits for the usage limit, and any at the cap
    // with pacing off (no ask can be made there).
    [Theory]
    [InlineData("snoozed")]
    [InlineData("held by you")]
    [InlineData("usage limit")]
    [InlineData("plain cap")]
    public void A_task_handed_back_without_an_ask_is_left_alone_when_it_cannot_or_must_not_be_asked(string why)
    {
        var board = HandedBackUnasked(Claudes(TaskBoard.Empty, id1), id1, t => why switch
        {
            "snoozed" => t with { SnoozedUntil = At(600) },
            "held by you" => t with { StatusLine = ReserveStop.HeldLine },
            _ => t,
        });

        var step = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(120),
            limitHeld: why == "usage limit" ? new HashSet<string> { "s1" } : null,
            holdAsks: why == "plain cap");

        Assert.Same(board, step.Board);
        Assert.Empty(step.Unasked);
        Assert.Empty(step.Nudge);
    }

    // One whose wake already waits for a slot is taken back without an ask of its own: that wake reaches its session in turn.
    [Fact]
    public void A_task_handed_back_without_an_ask_whose_wake_waits_for_a_slot_is_taken_back_without_another_ask()
    {
        var board = HandedBackUnasked(Claudes(TaskBoard.Empty, id1), id1);

        var step = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(120), holdAsks: true, askInTurn: true,
            waitsForSlot: new HashSet<Guid> { id1 });

        Assert.Equal([id1], step.Unasked);
        Assert.Empty(step.Nudge);
        Assert.Equal(Assignee.Claude, Get(step.Board, id1).Assignee);
    }

    [Fact]
    public void Quiet_for_14_minutes_keeps_it_with_Claude()
    {
        var board = Claudes(TaskBoard.Empty, id1);

        var step = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(14));

        Assert.Same(board, step.Board);
        Assert.Empty(step.HandedBack);
    }

    [Fact]
    public void A_busy_session_keeps_it_with_Claude_and_restarts_the_clock()
    {
        var board = Claudes(TaskBoard.Empty, id1);

        var busy = StalledTasks.Step(board, S1Works, S1Works, NoneBusy, At(60));
        Assert.Same(board, busy.Board);
        Assert.Equal(At(60), busy.LastBusy[id1]);

        var tenLater = StalledTasks.Step(busy.Board, Nobody, Nobody, busy.LastBusy, At(70));
        Assert.Equal(Assignee.Claude, Get(tenLater.Board, id1).Assignee);

        var fifteenLater = Unanswered(tenLater.Board, Nobody, Nobody, tenLater.LastBusy, At(75));
        Assert.Equal(Assignee.Me, Get(fifteenLater.Board, id1).Assignee);
    }

    [Fact]
    public void After_a_restart_a_task_quiet_for_an_hour_comes_back_on_the_first_poll()
    {
        var step = Unanswered(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(60));

        Assert.Equal(Assignee.Me, Get(step.Board, id1).Assignee);
    }

    [Fact]
    public void A_status_line_update_counts_as_progress()
    {
        var board = Claudes(TaskBoard.Empty, id1).SetStatusLine(id1, "Halfway", At(10)).Value;

        var step = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(20));

        Assert.Equal(Assignee.Claude, Get(step.Board, id1).Assignee);
    }

    [Fact]
    public void A_handed_back_task_goes_back_to_Claude_when_its_session_works()
    {
        var handed = Unanswered(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));

        var step = StalledTasks.Step(handed.Board, S1Works, S1Works, handed.LastBusy, At(21));

        Assert.Equal(Assignee.Claude, Get(step.Board, id1).Assignee);
        Assert.True(Get(step.Board, id1).HandedBack.HasNoValue);
        Assert.Equal([id1], step.TakenBack);
    }

    [Fact]
    public void A_task_Petre_assigned_to_himself_stays_his_when_the_session_works()
    {
        var board = Claudes(TaskBoard.Empty, id1).Assign(id1, Assignee.Me, t0).Value;

        var step = StalledTasks.Step(board, S1Works, S1Works, NoneBusy, At(1));

        Assert.Same(board, step.Board);
    }

    [Fact]
    public void Notes_and_tasks_waiting_on_Petre_are_left_alone()
    {
        var board = Claudes(TaskBoard.Empty, id1).Ask(id1, "OK?", t0).Value
            .AddNote("Dishwasher tablets", Maybe<Guid>.None, t0, id2).Value.Board
            .Assign(id2, Assignee.Claude, t0).Value;

        var step = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(120));

        Assert.Same(board, step.Board);
        Assert.Equal(TaskStatus.WaitingOnYou, Get(step.Board, id1).Status);
    }

    // Final review, Important 1: right after a Deskbar restart every listed session is inside the busy grace. Busy inside
    // the grace must still keep a task with Claude (it only must not TAKE one back), or every task being worked on would
    // bounce onto the bar and off again on each restart.
    [Fact]
    public void Busy_inside_the_grace_keeps_the_task_with_Claude_but_takes_nothing_back()
    {
        var board = Claudes(TaskBoard.Empty, id1);

        var restarted = StalledTasks.Step(board, busy: S1Works, Nobody, NoneBusy, At(60));
        Assert.Same(board, restarted.Board);
        Assert.Equal(At(60), restarted.LastBusy[id1]);

        var handed = Unanswered(board, Nobody, Nobody, NoneBusy, At(60));
        var resumed = StalledTasks.Step(handed.Board, busy: S1Works, Nobody, handed.LastBusy, At(66));
        Assert.Equal(Assignee.Me, Get(resumed.Board, id1).Assignee);
    }

    // Final review, Important 2: a session that moved to another task leaves an ENDED entry on the old one. That entry
    // is not working on the old task, so it neither keeps it with Claude nor takes it back.
    [Fact]
    public void A_session_that_moved_to_another_task_does_not_count_on_the_old_one()
    {
        var board = Claudes(TaskBoard.Empty, id1)
            .Create("Next thing", ws, Session("s1"), At(1), id2).Value.Board;
        Assert.False(Get(board, id1).HasLiveSession);

        var step = Unanswered(board, S1Works, S1Works, NoneBusy, At(30));
        Assert.Equal(Assignee.Me, Get(step.Board, id1).Assignee);
        Assert.Equal(Assignee.Claude, Get(step.Board, id2).Assignee);

        var later = StalledTasks.Step(step.Board, S1Works, S1Works, step.LastBusy, At(36), step.Nudged);
        Assert.Equal(Assignee.Me, Get(later.Board, id1).Assignee);
    }

    [Fact]
    public void The_clock_forgets_tasks_it_no_longer_watches()
    {
        var busy = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), S1Works, S1Works, NoneBusy, At(1));
        var closed = busy.Board.Close(id1, At(2), stoppingClaude: true).Value;

        var step = StalledTasks.Step(closed, Nobody, Nobody, busy.LastBusy, At(3));

        Assert.False(step.LastBusy.ContainsKey(id1));
    }

    // ASK BEFORE HANDING BACK (task 8710ac09). Petre: "notify the session and if the session is still not responding, then
    // ask the task to wait on me ... otherwise, it's just a session that's waiting for something else, not me necessarily".

    [Fact]
    public void Quiet_for_15_minutes_asks_the_session_and_keeps_the_task_with_Claude()
    {
        var board = Claudes(TaskBoard.Empty, id1);

        var step = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(15));

        Assert.Same(board, step.Board);
        Assert.Equal([id1], step.Nudge);
        Assert.Equal(At(15), step.Nudged[id1]);
        Assert.Empty(step.HandedBack);
    }

    [Fact]
    public void An_unanswered_ask_hands_the_task_back_only_after_the_answer_time()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));

        var early = StalledTasks.Step(asked.Board, Nobody, Nobody, asked.LastBusy, At(19), asked.Nudged);
        Assert.Equal(Assignee.Claude, Get(early.Board, id1).Assignee);
        Assert.Empty(early.Nudge);   // asked once, not on every poll

        var late = StalledTasks.Step(early.Board, Nobody, Nobody, early.LastBusy, At(20), early.Nudged);
        Assert.Equal(Assignee.Me, Get(late.Board, id1).Assignee);
        Assert.Equal([id1], late.HandedBack);
        Assert.False(late.Nudged.ContainsKey(id1));
    }

    [Fact]
    public void A_status_line_after_the_ask_answers_it_and_restarts_the_clock()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        var answered = asked.Board.SetStatusLine(id1, "Waiting on CI run, about 10 minutes", At(16)).Value;

        var step = StalledTasks.Step(answered, Nobody, Nobody, asked.LastBusy, At(25), asked.Nudged);
        Assert.Equal(Assignee.Claude, Get(step.Board, id1).Assignee);
        Assert.False(step.Nudged.ContainsKey(id1));

        // Quiet after the answer: asked again, not handed back. Since Deskbar task ac886ef1 the second ask in a row waits 30
        // minutes from the answer rather than 15 (StalledTasks.Backoff).
        var early = StalledTasks.Step(step.Board, Nobody, Nobody, step.LastBusy, At(31), step.Nudged, streaks: asked.Streaks);
        Assert.Empty(early.Nudge);
        var again = StalledTasks.Step(early.Board, Nobody, Nobody, early.LastBusy, At(46), early.Nudged, streaks: early.Streaks);
        Assert.Equal([id1], again.Nudge);
        Assert.Equal(Assignee.Claude, Get(again.Board, id1).Assignee);
    }

    // DESKBAR TASK AC886EF1 (reports #51, #54, #64, #66, #75 in Deskbar-reports): a session that answers each ask with its
    // status line, as the ask tells it to, was woken every 15 minutes until its wait was over. Each answered ask in a row now
    // doubles the wait before the next, up to StalledTasks.MaxAfter.
    [Fact]
    public void Each_answered_ask_in_a_row_doubles_the_wait_before_the_next_up_to_four_hours()
    {
        var board = Claudes(TaskBoard.Empty, id1);
        var step = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(15));
        Assert.Equal([id1], step.Nudge);
        var asks = new List<DateTimeOffset> { At(15) };
        var now = At(15);
        // The session answers a minute after each ask with the same status line; Deskbar polls every minute after that.
        while (asks.Count < 8)
        {
            now = now.AddMinutes(1);
            board = step.Board.SetStatusLine(id1, $"Waiting on the morning data check at 07:00 (answer {asks.Count})", now).Value;
            step = StalledTasks.Step(board, Nobody, Nobody, step.LastBusy, now, step.Nudged, streaks: step.Streaks);
            while (step.Nudge.Count == 0)
            {
                now = now.AddMinutes(1);
                step = StalledTasks.Step(step.Board, Nobody, Nobody, step.LastBusy, now, step.Nudged, streaks: step.Streaks);
            }
            asks.Add(now);
        }

        // Minutes from each answer (a minute after the ask) to the next ask: 30, 50 (inside the prompt cache's hour, Deskbar
        // task 4cbb78e6), 120, then four hours each time.
        var waits = asks.Zip(asks.Skip(1), (a, b) => (b - a).TotalMinutes - 1).ToArray();
        Assert.Equal([30d, 50d, 120d, 240d, 240d, 240d, 240d], waits);
        Assert.Equal(Assignee.Claude, Get(step.Board, id1).Assignee);
        Assert.Equal(8, step.Streaks[id1].Count);
    }

    // A session that went back to work long enough to push its next ask past the streak's window is asked after the
    // plain 15 minutes again once it goes quiet: the back-off is for answers in a row, not for a task that once waited.
    [Fact]
    public void Real_work_between_asks_starts_the_streak_over()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        var answered = asked.Board.SetStatusLine(id1, "Waiting on CI", At(16)).Value;
        var first = StalledTasks.Step(answered, Nobody, Nobody, asked.LastBusy, At(16), asked.Nudged, streaks: asked.Streaks);
        // The session works from minute 20 to minute 80, then goes quiet.
        var began = StalledTasks.Step(first.Board, S1Works, S1Works, first.LastBusy, At(20), first.Nudged, streaks: first.Streaks);
        var worked = StalledTasks.Step(began.Board, S1Works, S1Works, began.LastBusy, At(80), began.Nudged, streaks: began.Streaks);
        Assert.Empty(worked.Nudge);

        var quiet = StalledTasks.Step(worked.Board, Nobody, Nobody, worked.LastBusy, At(95), worked.Nudged, streaks: worked.Streaks);

        Assert.Equal([id1], quiet.Nudge);
        Assert.Equal(1, quiet.Streaks[id1].Count);
    }

    // DESKBAR TASK 8D3EEB72 (report #210). A session on the server waited for a colleague's merge and was asked "for 15
    // minutes" every 78 minutes: Claude Code ended its idle process about an hour after each answer, which stamps the task,
    // and by then the streak had lapsed on elapsed time alone. Nothing had worked, so the waits must go on growing.
    [Fact]
    public void An_idle_session_ended_by_Claude_Code_does_not_start_the_streak_over()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        var answered = asked.Board.SetStatusLine(id1, "Until a colleague merges it", At(16)).Value;
        // Hosted and live, the task is not asked at all; the end of the process at minute 78 puts it back under the rule.
        var ended = new TaskBoard([Get(answered, id1) with { UpdatedAt = At(78) }]);

        var early = StalledTasks.Step(ended, Nobody, Nobody, asked.LastBusy, At(107), asked.Nudged, streaks: asked.Streaks);
        Assert.Empty(early.Nudge);
        var second = StalledTasks.Step(early.Board, Nobody, Nobody, early.LastBusy, At(108), early.Nudged, streaks: early.Streaks);

        Assert.Equal([id1], second.Nudge);
        Assert.Equal(2, second.Streaks[id1].Count);
        Assert.Equal(TimeSpan.FromMinutes(30), second.Streaks[id1].Waited);
    }

    // A short turn of the session's own (a notice about a job, say) is not work that starts the streak over.
    [Fact]
    public void A_short_turn_between_asks_keeps_the_streak()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        var answered = asked.Board.SetStatusLine(id1, "Waiting on CI", At(16)).Value;
        var began = StalledTasks.Step(answered, S1Works, S1Works, asked.LastBusy, At(40), asked.Nudged, streaks: asked.Streaks);
        var still = StalledTasks.Step(began.Board, S1Works, S1Works, began.LastBusy, At(42), began.Nudged, streaks: began.Streaks);
        var rests = StalledTasks.Step(still.Board, Nobody, Nobody, still.LastBusy, At(43), still.Nudged, streaks: still.Streaks);
        // Another short one later: the two are not added up to one long one.
        var again = StalledTasks.Step(rests.Board, S1Works, S1Works, rests.LastBusy, At(60), rests.Nudged, streaks: rests.Streaks);

        var next = StalledTasks.Step(again.Board, Nobody, Nobody, again.LastBusy, At(90), again.Nudged, streaks: again.Streaks);

        Assert.Equal([id1], next.Nudge);
        Assert.Equal(2, next.Streaks[id1].Count);
    }

    // New work (the user's words, a merge's news) starts it over at once, however short its turn and wherever it runs: a
    // hosted session is never seen busy here.
    [Fact]
    public void New_work_starts_the_streak_over()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        var answered = asked.Board.SetStatusLine(id1, "Waiting on CI", At(16)).Value;

        var next = StalledTasks.Step(answered, Nobody, Nobody, asked.LastBusy, At(31), asked.Nudged, streaks: asked.Streaks,
            workGiven: new Dictionary<string, DateTimeOffset> { ["s1"] = At(16) });

        Assert.Equal([id1], next.Nudge);
        Assert.Equal(1, next.Streaks[id1].Count);
    }

    // The snooze's end is the wake the session chose, so it is asked a plain 15 minutes after it, not hours later.
    [Fact]
    public void A_snooze_ends_the_streak()
    {
        var streaks = ImmutableDictionary<Guid, AskStreak>.Empty.Add(id1, new AskStreak(At(0), 5));
        var snoozed = new TaskBoard([Get(Claudes(TaskBoard.Empty, id1), id1) with { SnoozedUntil = At(60) }]);

        var asleep = StalledTasks.Step(snoozed, Nobody, Nobody, NoneBusy, At(30), streaks: streaks);
        var over = StalledTasks.Step(asleep.Board, Nobody, Nobody, asleep.LastBusy, At(75), asleep.Nudged, streaks: asleep.Streaks);

        Assert.Equal([id1], over.Nudge);
        Assert.Equal(1, over.Streaks[id1].Count);
    }

    // A handed-back task starts over: taken back and quiet again, it is asked after 15 minutes.
    [Fact]
    public void A_hand_back_ends_the_streak()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        var handed = StalledTasks.Step(asked.Board, Nobody, Nobody, asked.LastBusy, At(20), asked.Nudged, streaks: asked.Streaks);

        Assert.Equal([id1], handed.HandedBack);
        Assert.False(handed.Streaks.ContainsKey(id1));
    }

    // Report #75: a task snoozed for a week was still asked every 15 minutes. A snoozed task is neither asked nor handed
    // back, and once the snooze ends (TaskBoard.WakeDue stamps UpdatedAt) it gets a full 15 minutes from then.
    [Fact]
    public void A_snoozed_task_is_neither_asked_nor_handed_back_until_its_snooze_ends()
    {
        var snoozed = Claudes(TaskBoard.Empty, id1).Snooze(id1, At(24 * 60), At(1)).Value;

        var quiet = StalledTasks.Step(snoozed, Nobody, Nobody, NoneBusy, At(60));
        Assert.Empty(quiet.Nudge);
        Assert.Same(snoozed, quiet.Board);

        // An ask that stood before the snooze is not handed back while it lasts.
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        var putOff = asked.Board.Snooze(id1, At(24 * 60), At(15)).Value;
        var later = StalledTasks.Step(putOff, Nobody, Nobody, asked.LastBusy, At(30), asked.Nudged);
        Assert.Empty(later.HandedBack);

        var woken = snoozed.WakeDue(At(24 * 60));
        Assert.Empty(StalledTasks.Step(woken, Nobody, Nobody, quiet.LastBusy, At(24 * 60 + 14)).Nudge);
        Assert.Equal([id1], StalledTasks.Step(woken, Nobody, Nobody, quiet.LastBusy, At(24 * 60 + 15)).Nudge);
    }

    // A snooze whose end has passed counts as over even if the app's timer has not cleared it yet.
    [Fact]
    public void A_snooze_past_its_end_no_longer_holds_the_ask()
    {
        var snoozed = Claudes(TaskBoard.Empty, id1).Snooze(id1, At(10), At(1)).Value;

        Assert.Equal([id1], StalledTasks.Step(snoozed, Nobody, Nobody, NoneBusy, At(30)).Nudge);
    }

    // Report #120 (Deskbar task 8514ef26): a task snoozed for hours was asked within a minute of its snooze's end, because
    // the poll ran before TaskBoard.WakeDue stamped UpdatedAt and saw the task quiet since before the snooze. The end
    // itself counts as the last word, so the session gets its full 15 minutes from then even before WakeDue runs.
    [Fact]
    public void A_snooze_that_just_ended_gives_a_full_wait_before_the_ask()
    {
        var snoozed = Claudes(TaskBoard.Empty, id1).Snooze(id1, At(180), At(1)).Value;

        Assert.Empty(StalledTasks.Step(snoozed, Nobody, Nobody, NoneBusy, At(181)).Nudge);
        Assert.Empty(StalledTasks.Step(snoozed, Nobody, Nobody, NoneBusy, At(194)).Nudge);
        Assert.Equal([id1], StalledTasks.Step(snoozed, Nobody, Nobody, NoneBusy, At(195)).Nudge);
    }

    [Fact]
    public void The_same_status_line_set_again_after_the_ask_answers_it()
    {
        var board = Claudes(TaskBoard.Empty, id1);
        var asked = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(15));
        var heard = ImmutableDictionary<Guid, DateTimeOffset>.Empty.SetItem(id1, At(16));

        var step = StalledTasks.Step(asked.Board, Nobody, Nobody, asked.LastBusy, At(25), asked.Nudged, heard);

        Assert.Equal(Assignee.Claude, Get(step.Board, id1).Assignee);
        Assert.Empty(step.HandedBack);
    }

    [Fact]
    public void Waking_and_stopping_without_a_word_is_no_answer_but_busy_holds_the_hand_back_off()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));

        var working = StalledTasks.Step(asked.Board, S1Works, S1Works, asked.LastBusy, At(21), asked.Nudged);
        Assert.Equal(Assignee.Claude, Get(working.Board, id1).Assignee);
        Assert.True(working.Nudged.ContainsKey(id1));

        var stopped = StalledTasks.Step(working.Board, Nobody, Nobody, working.LastBusy, At(22), working.Nudged);
        Assert.Equal(Assignee.Me, Get(stopped.Board, id1).Assignee);
    }

    [Fact]
    public void An_ask_or_done_after_the_ask_leaves_the_task_where_the_session_put_it()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        var waiting = asked.Board.Ask(id1, "Merge the pull request", At(16)).Value;

        var step = StalledTasks.Step(waiting, Nobody, Nobody, asked.LastBusy, At(30), asked.Nudged);

        Assert.Same(waiting, step.Board);
        Assert.Empty(step.Nudged);
    }

    // A SESSION WAITING ON ITS OWN JOB (Deskbar task 8a915875, option B). A session that ended its turn (Stop hook after its
    // last prompt) while a background job of its own runs stays listed busy. It used to count
    // as busy, so its task never went quiet. Now it is passed as ownJob: not busy for this rule, and asked after 50 minutes
    // (an hour until Deskbar task 4cbb78e6 moved it inside the prompt cache's hour).
    [Fact]
    public void A_session_waiting_on_its_own_job_is_asked_after_50_minutes_not_after_15()
    {
        var board = Claudes(TaskBoard.Empty, id1);

        var early = StalledTasks.Step(board, S1Works, S1Works, NoneBusy, At(15), ownJob: S1Works);
        Assert.Empty(early.Nudge);
        // Not worked: the clock does not restart while the session only waits on its job.
        Assert.False(early.LastBusy.ContainsKey(id1));

        var justBefore = StalledTasks.Step(early.Board, S1Works, S1Works, early.LastBusy, At(49), ownJob: S1Works);
        Assert.Empty(justBefore.Nudge);

        var due = StalledTasks.Step(justBefore.Board, S1Works, S1Works, justBefore.LastBusy, At(50), ownJob: S1Works);
        Assert.Equal([id1], due.Nudge);
        Assert.Equal([id1], due.OnOwnJob);
    }

    // The own-job wait counts from the last time the session was in a turn, as the 15 minutes do.
    [Fact]
    public void The_own_job_wait_counts_from_the_end_of_the_last_turn()
    {
        var inTurn = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), S1Works, S1Works, NoneBusy, At(10));
        Assert.Equal(At(10), inTurn.LastBusy[id1]);

        var before = StalledTasks.Step(inTurn.Board, S1Works, S1Works, inTurn.LastBusy, At(59), ownJob: S1Works);
        Assert.Empty(before.Nudge);
        Assert.Equal(At(10), before.LastBusy[id1]);

        var after = StalledTasks.Step(before.Board, S1Works, S1Works, before.LastBusy, At(60), ownJob: S1Works);
        Assert.Equal([id1], after.Nudge);
    }

    // Before the fix: the same session, listed busy and passed without ownJob, was never asked at all.
    [Fact]
    public void Without_own_job_a_busy_session_still_holds_its_task()
    {
        var step = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), S1Works, S1Works, NoneBusy, At(120));

        Assert.Empty(step.Nudge);
        Assert.Empty(step.OnOwnJob);
    }

    // The ask wakes the session with a prompt, so a session that answers is in a turn again; one that stays on its job and
    // says nothing within Answer is handed back, since waiting on its own job no longer holds the hand-back off.
    [Fact]
    public void An_asked_session_still_waiting_on_its_job_is_handed_back_after_the_answer_window()
    {
        var asked = StalledTasks.Step(Claudes(TaskBoard.Empty, id1), S1Works, S1Works, NoneBusy, At(60), ownJob: S1Works);
        Assert.Equal([id1], asked.Nudge);

        var later = StalledTasks.Step(asked.Board, S1Works, S1Works, asked.LastBusy, At(60) + StalledTasks.Answer, asked.Nudged,
            ownJob: S1Works);

        Assert.Equal([id1], later.HandedBack);
        Assert.Equal(Assignee.Me, Get(later.Board, id1).Assignee);
    }

    // A handed-back task is taken back when its session WORKS again; a session only waiting on its own job does not.
    [Fact]
    public void A_handed_back_task_is_not_taken_back_by_a_session_waiting_on_its_own_job()
    {
        var handed = Unanswered(Claudes(TaskBoard.Empty, id1), Nobody, Nobody, NoneBusy, At(15));
        Assert.Equal(Assignee.Me, Get(handed.Board, id1).Assignee);

        var step = StalledTasks.Step(handed.Board, S1Works, S1Works, handed.LastBusy, At(30), handed.Nudged, ownJob: S1Works);

        Assert.Empty(step.TakenBack);
        Assert.Equal(Assignee.Me, Get(step.Board, id1).Assignee);
    }

    // A task with two sessions, one in a turn and one waiting on its job, is worked: the one in a turn keeps it.
    [Fact]
    public void A_session_in_a_turn_keeps_the_task_when_another_waits_on_its_job()
    {
        var board = Claudes(TaskBoard.Empty, id1).Join(id1, Session("s2"), t0).Value;
        var both = new HashSet<string> { "s1", "s2" };

        var step = StalledTasks.Step(board, both, both, NoneBusy, At(120), ownJob: S1Works);

        Assert.Empty(step.Nudge);
        Assert.Equal(At(120), step.LastBusy[id1]);
    }

    // One session idle with nothing running and one on its own job: the job will wake the task, so it gets the own-job wait.
    [Fact]
    public void An_idle_session_beside_one_on_its_own_job_still_gives_the_own_job_wait()
    {
        var board = Claudes(TaskBoard.Empty, id1).Join(id1, Session("s2"), t0).Value;

        var early = StalledTasks.Step(board, S1Works, S1Works, NoneBusy, At(30), ownJob: S1Works);
        Assert.Empty(early.Nudge);

        var notYet = StalledTasks.Step(early.Board, S1Works, S1Works, early.LastBusy, At(49), ownJob: S1Works);
        Assert.Empty(notYet.Nudge);

        var due = StalledTasks.Step(notYet.Board, S1Works, S1Works, notYet.LastBusy, At(50), ownJob: S1Works);
        Assert.Equal([id1], due.Nudge);
    }

    // DESKBAR TASK 4CBB78E6: an ask arriving just after the prompt cache's hour rewrote the whole live conversation. Every
    // wait shorter than four hours that was an hour or close to it now ends inside the hour; the longer steps stay as they
    // were, cold by design.
    [Fact]
    public void No_ask_waits_between_50_minutes_and_the_cache_hour()
    {
        Assert.Equal(TimeSpan.FromMinutes(50), StalledTasks.AfterOwnJob);
        Assert.Equal(
            [15d, 30d, 50d, 120d, 240d, 240d],
            Enumerable.Range(0, 6).Select(n => StalledTasks.Backoff(n).TotalMinutes).ToArray());
    }

    // The trace's "waited on a job of its own for 50 minutes" is for quiet asks only: a task handed back before every
    // hand-back carried its ask gets its one ask at once, and is not reported as having had the hour (review of the branch).
    [Fact]
    public void A_one_time_ask_is_not_reported_as_an_hour_on_its_own_job()
    {
        var legacy = HandedBackUnasked(Claudes(TaskBoard.Empty, id1), id1);

        var step = StalledTasks.Step(legacy, S1Works, S1Works, NoneBusy, At(20), ownJob: S1Works);

        Assert.Equal([id1], step.Unasked);
        Assert.Equal([id1], step.Nudge);
        Assert.Empty(step.OnOwnJob);
    }

    // DESKBAR TASK 94286255 (report #177): a session watching a main branch with its own background command answered the same
    // ask four times in three hours. Its answer now holds while that command runs.
    static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Watcher = Runs("watch1");

    static IReadOnlyDictionary<string, IReadOnlySet<string>> Runs(params string[] jobs) =>
        new Dictionary<string, IReadOnlySet<string>> { ["s1"] = jobs.ToHashSet() };

    static StalledStep OnOwnJobStep(TaskBoard board, StalledStep? before, int minutes, IReadOnlyDictionary<string, IReadOnlySet<string>>? jobs,
        int? heardAt = null, int? workGivenAt = null) =>
        StalledTasks.Step(board, S1Works, S1Works, before?.LastBusy ?? NoneBusy, At(minutes), before?.Nudged,
            heard: heardAt is { } heard ? new Dictionary<Guid, DateTimeOffset> { [id1] = At(heard) } : null,
            ownJob: S1Works, streaks: before?.Streaks, jobs: jobs,
            workGiven: workGivenAt is { } given ? new Dictionary<string, DateTimeOffset> { ["s1"] = At(given) } : null);

    [Fact]
    public void An_answered_ask_is_not_repeated_while_the_same_job_runs()
    {
        var board = Claudes(TaskBoard.Empty, id1);
        var asked = OnOwnJobStep(board, null, 50, Watcher);
        Assert.Equal([id1], asked.Nudge);
        Assert.Equal(TimeSpan.FromMinutes(50), asked.Streaks[id1].Waited);

        var hours = Enumerable.Range(1, 48).Aggregate(asked, (step, n) =>
        {
            var next = OnOwnJobStep(board, step, 50 + n * 30, Watcher, heardAt: 51);
            Assert.Empty(next.Nudge);
            Assert.Empty(next.HandedBack);
            return next;
        });

        // The job is over: a full wait from then, and it is asked again.
        var ended = 50 + 48 * 30;
        Assert.Empty(OnOwnJobStep(board, hours, ended + 49, Runs(), heardAt: 51).Nudge);
        Assert.Equal([id1], OnOwnJobStep(board, hours, ended + 50, Runs(), heardAt: 51).Nudge);
    }

    // Its answer was about the job it had then, so another job does not carry it on, nor does a transcript nobody could read.
    [Fact]
    public void Another_job_or_an_unknown_one_is_asked_about_as_usual()
    {
        var board = Claudes(TaskBoard.Empty, id1);
        var asked = OnOwnJobStep(board, null, 50, Watcher);

        Assert.Equal([id1], OnOwnJobStep(board, asked, 101, Runs("other"), heardAt: 51).Nudge);
        Assert.Equal([id1], OnOwnJobStep(board, asked, 101, null, heardAt: 51).Nudge);
    }

    // One failed read of the transcript only holds the clock from the last good one; it does not set off an ask.
    [Fact]
    public void One_poll_without_the_job_does_not_ask()
    {
        var board = Claudes(TaskBoard.Empty, id1);
        var watching = OnOwnJobStep(board, OnOwnJobStep(board, null, 50, Watcher), 300, Watcher, heardAt: 51);

        var blind = OnOwnJobStep(board, watching, 301, null, heardAt: 51);

        Assert.Empty(blind.Nudge);
        Assert.Empty(OnOwnJobStep(board, blind, 400, Watcher, heardAt: 51).Nudge);
    }

    // A running job is no answer by itself: a session that says nothing still has its task handed back.
    [Fact]
    public void An_unanswered_ask_hands_the_task_back_though_the_job_runs()
    {
        var board = Claudes(TaskBoard.Empty, id1);

        Assert.Equal([id1], OnOwnJobStep(board, OnOwnJobStep(board, null, 50, Watcher), 55, Watcher).HandedBack);
    }

    // New work after the answer: a dev server left running must not keep what came of it out of sight.
    [Fact]
    public void New_work_after_the_answer_ends_it()
    {
        var board = Claudes(TaskBoard.Empty, id1);
        var asked = OnOwnJobStep(board, null, 50, Watcher);

        Assert.Empty(OnOwnJobStep(board, asked, 120, Watcher, heardAt: 51, workGivenAt: 40).Nudge);
        Assert.Equal([id1], OnOwnJobStep(board, asked, 120, Watcher, heardAt: 51, workGivenAt: 60).Nudge);
    }

    // A CI watch that ended beside a dev server: what came of it may be the user's move, so the ask comes again.
    [Fact]
    public void One_of_the_jobs_ending_ends_the_answer()
    {
        var board = Claudes(TaskBoard.Empty, id1);
        var asked = OnOwnJobStep(board, null, 50, Runs("server", "ci"));

        Assert.Empty(OnOwnJobStep(board, asked, 120, Runs("server", "ci", "later"), heardAt: 51).Nudge);
        Assert.Equal([id1], OnOwnJobStep(board, asked, 120, Runs("server"), heardAt: 51).Nudge);
    }

    // A change somebody else made to the task is not the session saying what it waits on.
    [Fact]
    public void Only_the_sessions_own_status_line_is_the_answer()
    {
        var board = Claudes(TaskBoard.Empty, id1);
        var asked = OnOwnJobStep(board, null, 50, Watcher);
        var touched = new TaskBoard([Get(board, id1) with { UpdatedAt = At(51) }]);

        Assert.Equal([id1], OnOwnJobStep(touched, asked, 120, Watcher).Nudge);
    }

    // The ask after a snooze is the wake the session snoozed for, its watcher running or not.
    [Fact]
    public void The_end_of_a_snooze_asks_though_the_job_runs()
    {
        var board = Claudes(TaskBoard.Empty, id1);
        var asked = OnOwnJobStep(board, null, 50, Watcher);
        var snoozed = OnOwnJobStep(new TaskBoard([Get(board, id1) with { SnoozedUntil = At(200) }]), asked, 60, Watcher, heardAt: 51);
        Assert.Empty(snoozed.Nudge);

        var over = new TaskBoard([Get(board, id1) with { UpdatedAt = At(200) }]);
        Assert.Empty(OnOwnJobStep(over, snoozed, 249, Watcher, heardAt: 51).Nudge);
        Assert.Equal([id1], OnOwnJobStep(over, snoozed, 250, Watcher, heardAt: 51).Nudge);
    }

    // remote sessions step 3
    [Fact]
    public void A_task_whose_latest_session_runs_on_the_paired_server_is_neither_asked_nor_handed_back()
    {
        var plain = Claudes(TaskBoard.Empty, id1);
        var hosted = new TaskBoard([Get(plain, id1) with { Sessions = [Get(plain, id1).Sessions.Single() with { Host = Guid.NewGuid() }] }]);

        Assert.Equal([id1], StalledTasks.Step(plain, Nobody, Nobody, NoneBusy, At(30)).Nudge);

        var step = StalledTasks.Step(hosted, Nobody, Nobody, NoneBusy, At(30));
        Assert.Empty(step.Nudge);
        Assert.Same(hosted, step.Board);
        Assert.Empty(Unanswered(hosted, Nobody, Nobody, NoneBusy, At(15)).HandedBack);
    }
}
