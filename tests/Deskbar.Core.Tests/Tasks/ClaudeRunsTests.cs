using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The bar's "running · pending" chip (Deskbar task bb7c200c, ClaudeRuns): which tasks it counts, under which phase and
// words, in which order, and what it says.
public class ClaudeRunsTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    static TaskItem Task(string title, TaskStatus status = TaskStatus.InProgress, bool live = true, DateTimeOffset? joined = null,
        DateTimeOffset? updated = null) =>
        new(Guid.NewGuid(), title, Maybe<Guid>.None, status, "", Maybe<string>.None, T0, updated ?? T0, T0,
            live ? [new TaskSession("s-" + title, "C:/repo", joined ?? T0, Maybe<DateTimeOffset>.None)] : [], [])
        {
            Assignee = Assignee.Claude,
        };

    static Maybe<RunEntry> Entry(TaskItem task, InboxMark mark, bool starting = false, bool slot = false, bool busy = false) =>
        ClaudeRuns.EntryOf(task, mark, starting, slot, busy);

    [Fact]
    public void A_live_session_runs_working_or_idle_by_its_turn()
    {
        var task = Task("Cache the icon lookups");

        Assert.Equal((RunPhase.Running, "working"), Entry(task, InboxMark.Working, busy: true).Map(e => (e.Phase, e.Words)).Value);
        Assert.Equal((RunPhase.Running, "idle"), Entry(task, InboxMark.Idle).Map(e => (e.Phase, e.Words)).Value);
    }

    [Fact]
    public void A_start_in_flight_is_pending_even_on_a_note_or_a_task_that_asks()
    {
        var note = Task("Fix the login redirect", TaskStatus.Backlog, live: false);
        var asking = Task("Asks something", TaskStatus.WaitingOnYou);

        Assert.Equal((RunPhase.Pending, "starting"), Entry(note, InboxMark.Note, starting: true).Map(e => (e.Phase, e.Words)).Value);
        Assert.Equal(RunPhase.Pending, Entry(asking, InboxMark.Asks, starting: true).Value.Phase);
    }

    [Fact]
    public void A_start_held_for_a_slot_or_the_usage_limit_is_pending()
    {
        var held = Task("Rename the settings page", TaskStatus.Backlog, live: false);
        var limited = Task("Usage pacing step 3");

        Assert.Equal("waiting for a slot", Entry(held, InboxMark.Note, slot: true).Value.Words);
        Assert.Equal("usage limit", Entry(limited, InboxMark.UsageLimit).Value.Words);
        Assert.Equal(RunPhase.Pending, Entry(limited, InboxMark.UsageLimit).Value.Phase);
    }

    // The machine hold is pending, live session or not, and says so (task e543e92e): a paused session is not "running,
    // idle", and a carry-on the machine keeps back is not "waiting for a slot" though CommentWaker holds it for one.
    [Fact]
    public void A_task_the_busy_machine_holds_is_pending_and_says_machine_busy()
    {
        var paused = Task("Bar blink on window switch");
        var carryOn = Task("Quick find typing lag", live: false);

        Assert.Equal((RunPhase.Pending, "machine busy"), Entry(paused, InboxMark.MachineBusy).Map(e => (e.Phase, e.Words)).Value);
        Assert.Equal((RunPhase.Pending, "machine busy"), Entry(carryOn, InboxMark.MachineBusy, slot: true).Map(e => (e.Phase, e.Words)).Value);
    }

    // Task 0a64f87a: the queued mark alone is pending and says "waiting for a slot".
    [Fact]
    public void A_line_with_the_waits_for_slot_mark_is_pending_and_waiting_for_a_slot()
    {
        var queued = Task("Rename the settings page", TaskStatus.Backlog, live: false);

        Assert.Equal((RunPhase.Pending, "waiting for a slot"), Entry(queued, InboxMark.WaitsForSlot).Map(e => (e.Phase, e.Words)).Value);
    }

    // Task 5e98db4d: a task held by hand is Held, with a live session or none, says "held by you", is listed after the
    // running ones and counts as "held" last in the chip's words. A start just pressed on it is still the newer news.
    [Fact]
    public void A_task_held_by_hand_is_held_with_or_without_a_session_and_counted_last()
    {
        var alive = Task("Held with a session");
        var cold = Task("Held before it started", TaskStatus.Backlog, live: false);

        Assert.Equal((RunPhase.Held, "held by you"), Entry(alive, InboxMark.HeldByYou).Map(e => (e.Phase, e.Words)).Value);
        Assert.Equal((RunPhase.Held, "held by you"), Entry(cold, InboxMark.HeldByYou).Map(e => (e.Phase, e.Words)).Value);
        Assert.Equal(RunPhase.Pending, Entry(cold, InboxMark.HeldByYou, starting: true).Value.Phase);
        var held = Entry(alive, InboxMark.HeldByYou).Value;
        var idle = Entry(Task("Sits"), InboxMark.Idle).Value;
        var pending = Entry(Task("Waits", TaskStatus.Backlog, live: false), InboxMark.Note, slot: true).Value;
        Assert.Equal("1 idle · 1 pending · 1 held", ClaudeRuns.TextOf([held, idle, pending]));
        Assert.Equal([RunPhase.Pending, RunPhase.Running, RunPhase.Held], ClaudeRuns.Order([held, idle, pending]).Select(e => e.Phase));
    }

    // Anything waiting on Petre already has its kind button, so the chip leaves it out, live session or not.
    [Theory]
    [InlineData(InboxMark.Asks)]
    [InlineData(InboxMark.AsksPermission)]
    [InlineData(InboxMark.WentQuiet)]
    [InlineData(InboxMark.ReadyToMerge)]
    [InlineData(InboxMark.WaitsForDeploy)]
    [InlineData(InboxMark.Finished)]
    [InlineData(InboxMark.FinishedNotRunning)]
    [InlineData(InboxMark.DeployUnchecked)]
    public void A_task_waiting_on_you_is_not_counted(InboxMark mark) =>
        Assert.False(Entry(Task("Waits on you"), mark, slot: true).HasValue);

    [Fact]
    public void A_closed_snoozed_sessionless_or_idle_done_task_is_not_counted()
    {
        Assert.False(Entry(Task("Closed", TaskStatus.Closed), InboxMark.Working, starting: true).HasValue);
        Assert.False(Entry(Task("Snoozed") with { SnoozedUntil = T0.AddDays(1) }, InboxMark.Working, starting: true).HasValue);
        Assert.False(Entry(Task("A note", TaskStatus.Backlog, live: false), InboxMark.Note).HasValue);
        Assert.False(Entry(Task("Ended session", live: false), InboxMark.Idle).HasValue);
        // A Done task counts only while a turn is in flight on it (its line wears the working mark, InboxTabs.DoneAtWork).
        Assert.False(Entry(Task("Done, idle", TaskStatus.Done), InboxMark.Idle).HasValue);
        Assert.Equal(RunPhase.Running, Entry(Task("Done, at work", TaskStatus.Done), InboxMark.Working, busy: true).Value.Phase);
    }

    // Pending first, then running; in each the newest first: a pending task by its last change, a running one by its
    // newest session's join. So the start Petre just made is at the top of the list.
    [Fact]
    public void The_list_puts_pending_first_and_the_newest_on_top()
    {
        var oldRun = Entry(Task("Old run", joined: T0), InboxMark.Idle).Value;
        var newRun = Entry(Task("New run", joined: T0.AddMinutes(5)), InboxMark.Working, busy: true).Value;
        var oldWait = Entry(Task("Old wait", TaskStatus.Backlog, live: false, updated: T0.AddMinutes(1)), InboxMark.Note, slot: true).Value;
        var justStarted = Entry(Task("Just started", TaskStatus.Backlog, live: false, updated: T0.AddMinutes(9)), InboxMark.Note, starting: true).Value;

        var order = ClaudeRuns.Order([oldRun, oldWait, newRun, justStarted]).Select(e => e.Title).ToArray();

        Assert.Equal(["Just started", "Old wait", "New run", "Old run"], order);
    }

    [Fact]
    public void The_chip_says_working_idle_and_pending_apart_and_leaves_out_a_part_that_is_zero()
    {
        var working = Entry(Task("Works"), InboxMark.Working, busy: true).Value;
        var idle = Entry(Task("Sits"), InboxMark.Idle).Value;
        var pending = Entry(Task("Waits", TaskStatus.Backlog, live: false), InboxMark.Note, slot: true).Value;

        // The mix: all three parts, in that order.
        Assert.Equal("1 working · 3 idle · 2 pending", ClaudeRuns.TextOf([idle, pending, idle, working, idle, pending]));
        // The reported case (task 2586d3a2): four sessions alive, none at work, so no "working" part to disagree with the card.
        Assert.Equal("4 idle", ClaudeRuns.TextOf([idle, idle, idle, idle]));
        Assert.Equal("1 working", ClaudeRuns.TextOf([working]));
        Assert.Equal("2 pending", ClaudeRuns.TextOf([pending, pending]));
        Assert.Equal("2 working · 1 pending", ClaudeRuns.TextOf([working, working, pending]));
        Assert.Equal("", ClaudeRuns.TextOf([]));
    }
}
