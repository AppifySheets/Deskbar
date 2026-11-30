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
            limitHeld: turn, holdAsks: true, handBackAtCap: true, turnHeld: turn);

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
            holdAsks: true, handBackAtCap: true, turnHeld: turn);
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

    // Usage pacing step 3 (section 4 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md): at the cap the PACE holds,
    // which can last hours, no ask is sent (its session could not get a slot to answer) and a quiet task is handed
    // straight back to Petre instead. An ask already standing is handed back after its answer time as usual.
    [Fact]
    public void At_the_cap_under_the_pace_a_quiet_task_is_handed_back_at_once_instead_of_asked()
    {
        var board = Claudes(TaskBoard.Empty, id1);

        Assert.Empty(StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(14), holdAsks: true, handBackAtCap: true).HandedBack);

        var held = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(15), holdAsks: true, handBackAtCap: true);
        Assert.Empty(held.Nudge);
        Assert.Equal([id1], held.HandedBack);
        Assert.Equal(Assignee.Me, Get(held.Board, id1).Assignee);

        var asked = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, At(15));
        var later = StalledTasks.Step(asked.Board, Nobody, Nobody, asked.LastBusy, At(15) + StalledTasks.Answer, asked.Nudged,
            holdAsks: true, handBackAtCap: true);
        Assert.Equal([id1], later.HandedBack);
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

        // Quiet for another 15 minutes after the answer: asked again, not handed back.
        var again = StalledTasks.Step(step.Board, Nobody, Nobody, step.LastBusy, At(31), step.Nudged);
        Assert.Equal([id1], again.Nudge);
        Assert.Equal(Assignee.Claude, Get(again.Board, id1).Assignee);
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
}
