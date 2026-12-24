using CSharpFunctionalExtensions;
using Deskbar.Core.Goals;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The tasks panel's Inbox view, its three tabs (InboxTabs; Deskbar task 740a2231). The input is always what the List
// draws (TaskViews.Grouped, then UnderParents), so these tests build the List's groups the way TasksBoard.View does and
// check where each line lands. The window itself is tested in Deskbar.Windows.Tests.
public class InboxTabsTests
{
    DateTimeOffset clock = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
    static readonly Maybe<Guid> Free = Maybe<Guid>.None;
    const string LimitLine = "Stopped on the usage limit until Thu 06:00";

    TaskBoard board = TaskBoard.Empty;

    Guid Note(string title)
    {
        var id = Guid.NewGuid();
        board = board.AddNote(title, Free, clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    Guid Claudes(string title, string session, bool live = true)
    {
        var id = Guid.NewGuid();
        board = board.Create(title, Free, new TaskSession(session, @"C:\repos\Example", clock, live ? Maybe<DateTimeOffset>.None : clock), clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    void Change(Func<TaskBoard, Result<TaskBoard>> change)
    {
        board = change(board).Value;
        clock = clock.AddMinutes(1);
    }

    TaskItem Task(Guid id) => board.Tasks.Single(t => t.Id == id);

    static bool Limited(TaskItem task) => task.StatusLine.StartsWith("Stopped on the usage limit until ", StringComparison.Ordinal);

    // The Inbox over the List's groups, as TasksBoard.View hands them over: grouped, then each subtask under its parent.
    InboxView Inbox(Func<TaskItem, bool>? busy = null, Func<TaskItem, bool>? hollow = null, TaskFilter filter = TaskFilter.Open, bool tabbed = true)
    {
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, filter, TaskWorkspaceFilter.All, busy: busy, hollow: hollow));
        return InboxTabs.Split(listed, nested, board, Limited, busy, hollow, tabbed);
    }

    IReadOnlyList<Guid> Listed(Func<TaskItem, bool>? busy = null, TaskFilter filter = TaskFilter.Open) =>
        TaskViews.UnderParents(TaskViews.Grouped(board, filter, TaskWorkspaceFilter.All, busy: busy)).Groups.SelectMany(g => g.Tasks).Select(t => t.Id).ToArray();

    static IReadOnlyList<(InboxSection, Guid)> Sections(InboxView view, InboxTab tab) => view.In(tab).Select(l => (l.Section, l.Id)).ToArray();

    // A board with one task of every kind the List groups: a question, a Done task, Claude working and idle, a note in
    // each quadrant, a handed-back task, and one stopped on the usage limit.
    (Guid Asking, Guid Done, Guid Working, Guid Idle, Guid Quiet, Guid Limited, Guid DoFirst, Guid Plan, Guid Quick, Guid Someday) EveryKind()
    {
        var asking = Claudes("Docked bar jumps", "s1");
        Change(b => b.Ask(asking, "Does the bar stay?", clock));
        var done = Claudes("Lighter terminal", "s2");
        Change(b => b.MarkDone(done, clock));
        var working = Claudes("Review the diff", "s3");
        var idle = Claudes("Read the extension", "s4");
        var quiet = Claudes("Measure the strip", "s5");
        board = board.HandBack(quiet, clock);
        var limited = Claudes("Store icons", "s6");
        Change(b => b.SetStatusLine(limited, LimitLine, clock));
        var doFirst = Note("Pay the bill");
        Change(b => b.SetFlag(doFirst, TaskFlag.Important, true, clock));
        Change(b => b.SetFlag(doFirst, TaskFlag.Urgent, true, clock));
        var plan = Note("Launch checklist");
        Change(b => b.SetFlag(plan, TaskFlag.Important, true, clock));
        var quick = Note("Call the shop");
        Change(b => b.SetFlag(quick, TaskFlag.Urgent, true, clock));
        var someday = Note("Try a new font");
        return (asking, done, working, idle, quiet, limited, doFirst, plan, quick, someday);
    }

    bool Busy(TaskItem task) => task.Title is "Review the diff";

    [Fact]
    public void Every_listed_line_is_in_exactly_one_tab()
    {
        EveryKind();
        var parent = Note("Parent note");
        var child = Note("Its subtask");
        Change(b => b.SetParent(child, parent, clock));

        var view = Inbox(Busy);

        var inTabs = new[] { InboxTab.NeedsYou, InboxTab.Claude, InboxTab.Notes }.SelectMany(tab => view.In(tab)).Select(l => l.Id).ToArray();
        Assert.Equal(Listed(Busy).Order(), inTabs.Order());
        Assert.Equal(inTabs.Length, inTabs.Distinct().Count());
    }

    [Fact]
    public void Each_tabs_count_is_its_number_of_lines()
    {
        EveryKind();

        var view = Inbox(Busy);

        Assert.Equal(3, view.Count(InboxTab.NeedsYou));
        Assert.Equal(3, view.Count(InboxTab.Claude));
        Assert.Equal(4, view.Count(InboxTab.Notes));
        Assert.All(Enum.GetValues<InboxTab>(), tab => Assert.Equal(view.In(tab).Count, view.Count(tab)));
    }

    // The Claude card's number: the lines of the tab whose mark is Working. Idle and stopped-on-the-limit lines are in the
    // tab (Count 6) but not in it, and a line that is not in the tab is not in its number.
    [Fact]
    public void A_tabs_working_number_counts_only_its_lines_with_the_working_mark()
    {
        EveryKind();
        for (var i = 1; i <= 3; i++) Claudes($"Busy {i}", $"b{i}");

        var view = Inbox(t => t.Title is "Review the diff" or "Busy 1" or "Busy 2" or "Busy 3");

        Assert.Equal(6, view.Count(InboxTab.Claude));
        Assert.Equal(4, view.Working(InboxTab.Claude));
        Assert.Equal(0, view.Working(InboxTab.Notes));
        Assert.Equal(view.Lines.Count(l => l.Mark == InboxMark.Working), view.Working(InboxTab.All));
    }

    [Fact]
    public void A_tab_with_nothing_working_has_a_working_number_of_zero()
    {
        EveryKind();

        Assert.Equal(0, Inbox(_ => false).Working(InboxTab.Claude));
    }

    // The All tab (the owner: "let's add all tasks here as well"): every line of the other three, each once, Needs you's
    // first, then Claude's, then Notes', each in its own tab's order; its count is theirs added up. No line is sorted
    // INTO All: each line's own tab stays one of the three. Since task 03b603f9 the working and pending lines come first,
    // above Needs you's (A_starting_task_and_the_working_and_pending_lines_lead_the_claude_and_all_tabs).
    [Fact]
    public void All_holds_the_other_tabs_lines_in_their_order_and_counts_them()
    {
        EveryKind();
        var parent = Note("Parent note");
        var child = Note("Its subtask");
        Change(b => b.SetParent(child, parent, clock));

        var view = Inbox(Busy);

        var three = new[] { InboxTab.NeedsYou, InboxTab.Claude, InboxTab.Notes };
        static bool OnTop(InboxLine l) => l.Section is InboxSection.Starting or InboxSection.WorkingNow or InboxSection.WaitingForSlot;
        var claude = view.In(InboxTab.Claude);
        Assert.Equal(claude.Where(OnTop).Concat(view.In(InboxTab.NeedsYou)).Concat(claude.Where(l => !OnTop(l))).Concat(view.In(InboxTab.Notes)).Select(l => l.Id),
            view.In(InboxTab.All).Select(l => l.Id));
        Assert.Equal(three.Sum(tab => view.Count(tab)), view.Count(InboxTab.All));
        Assert.Equal(Listed(Busy).Count, view.Count(InboxTab.All));
        Assert.DoesNotContain(view.Lines, l => l.Tab == InboxTab.All);
        // A subtask still follows its parent in All, as in Notes.
        var ids = view.In(InboxTab.All).Select(l => l.Id).ToList();
        Assert.Equal(ids.IndexOf(parent) + 1, ids.IndexOf(child));
    }

    // The tab a task's line is brought on show in: the tab on show while it holds the line (All always does), else the
    // line's own tab; none for a task the Inbox has no line for.
    [Fact]
    public void The_tab_to_show_a_line_in_keeps_a_tab_that_holds_it()
    {
        var k = EveryKind();
        var view = Inbox(Busy);

        Assert.Equal(InboxTab.Claude, view.TabToShow(k.Working, InboxTab.NeedsYou).Value);
        Assert.Equal(InboxTab.Claude, view.TabToShow(k.Working, InboxTab.Claude).Value);
        Assert.Equal(InboxTab.All, view.TabToShow(k.Working, InboxTab.All).Value);
        Assert.Equal(InboxTab.Notes, view.TabToShow(k.Someday, InboxTab.Claude).Value);
        Assert.False(view.TabToShow(Guid.NewGuid(), InboxTab.All).HasValue);
    }

    [Fact]
    public void Needs_you_holds_the_questions_then_went_quiet_then_finished()
    {
        var k = EveryKind();

        Assert.Equal([(InboxSection.Questions, k.Asking), (InboxSection.WentQuiet, k.Quiet), (InboxSection.Finished, k.Done)],
            Sections(Inbox(Busy), InboxTab.NeedsYou));
    }

    // Task 1f6ae26e: a task that only waits for his deploy asks for less than a question or a quiet session, so it sits
    // below both, under its own caption, and above Finished. It is asked first here, so the List's order (oldest ask
    // first) would have put it at the top of the questions.
    [Fact]
    public void A_task_waiting_for_the_deploy_sits_below_the_questions_and_went_quiet()
    {
        var deploy = Claudes("Manager panel", "s0");
        Change(b => b.Ask(deploy, "Install v2.6.86, which has the panel.", clock, deploy: true));
        var k = EveryKind();
        var view = Inbox(Busy);

        Assert.Equal([(InboxSection.Questions, k.Asking), (InboxSection.WentQuiet, k.Quiet), (InboxSection.Deploys, deploy), (InboxSection.Finished, k.Done)],
            Sections(view, InboxTab.NeedsYou));
        Assert.Equal(InboxMark.WaitsForDeploy, view.Lines.Single(l => l.Id == deploy).Mark);
        Assert.Equal(("To deploy", "merged, not running yet"), InboxTabs.CaptionOf(InboxSection.Deploys));
    }

    // Answer buttons make a merged task's ask a real question (DeployWait.Waits), so it stays with the questions.
    [Fact]
    public void A_merged_task_asking_with_answer_buttons_stays_a_question()
    {
        var merged = Claudes("Portal stack", "s0");
        Change(b => b.Ask(merged, "Redeploy now or after the demo?", clock, options: ["Now", "After the demo"]));
        var view = Inbox(hollow: t => t.Id == merged);

        Assert.Equal([(InboxSection.Questions, merged)], Sections(view, InboxTab.NeedsYou));
    }

    [Fact]
    public void Finished_keeps_full_discs_before_rings()
    {
        var ring = Claudes("Merged, not running", "s1");
        Change(b => b.MarkDone(ring, clock));
        var disc = Claudes("Running here", "s2");
        Change(b => b.MarkDone(disc, clock));
        var view = Inbox(hollow: t => t.Id == ring);

        Assert.Equal([disc, ring], view.In(InboxTab.NeedsYou).Select(l => l.Id));
        Assert.Equal([InboxMark.Finished, InboxMark.FinishedNotRunning], view.In(InboxTab.NeedsYou).Select(l => l.Mark));
    }

    // StalledTasks hands a quiet task back: In progress and the user's. With its session live it is in the List's Claude
    // idle part, with none in its quadrant; the Inbox puts it under "Went quiet" either way.
    [Fact]
    public void A_handed_back_task_leaves_the_claude_block_or_its_quadrant_for_went_quiet()
    {
        var live = Claudes("Live but quiet", "s1");
        var ended = Claudes("Ended and quiet", "s2", live: false);
        Change(b => b.SetStatus(ended, TaskStatus.InProgress, clock));
        board = board.HandBack(live, clock).HandBack(ended, clock);
        Assert.True(Task(live).HandedBack.HasValue);
        Assert.True(Task(ended).HandedBack.HasValue);

        var view = Inbox(_ => false);

        Assert.Equal(new[] { live, ended }.Order(), view.In(InboxTab.NeedsYou).Select(l => l.Id).Order());
        Assert.All(view.In(InboxTab.NeedsYou), l => Assert.Equal(InboxSection.WentQuiet, l.Section));
        Assert.All(view.In(InboxTab.NeedsYou), l => Assert.Equal(InboxMark.WentQuiet, l.Mark));
        Assert.Empty(view.In(InboxTab.Claude));
        Assert.Empty(view.In(InboxTab.Notes));
    }

    [Fact]
    public void Claude_holds_working_then_idle_then_the_usage_limit()
    {
        var k = EveryKind();

        Assert.Equal([(InboxSection.WorkingNow, k.Working), (InboxSection.Idle, k.Idle), (InboxSection.UsageLimit, k.Limited)],
            Sections(Inbox(Busy), InboxTab.Claude));
    }

    // Task f9b7a6cc: a task whose resume or start the cap holds back runs nothing, so it leaves the working and idle lines
    // for "Waiting for a slot". A held resume's task has a live session (the Claude working block); a held start's task
    // has none yet (its quadrant). Both land in the Claude tab, right under Working now since task 03b603f9 (pending
    // with working on top), above Idle and the usage limit.
    [Fact]
    public void A_task_held_by_the_cap_waits_for_a_slot_under_working_and_above_idle()
    {
        var k = EveryKind();
        var heldResume = Claudes("Resume held", "s7");
        Change(b => b.SetStatusLine(heldResume, "Waits to resume: 10 task sessions are running", clock));
        var heldStart = Note("Start held");
        Change(b => b.SetStatusLine(heldStart, "Waits to start: 10 task sessions are running", clock));
        static bool Waits(TaskItem task) => task.StatusLine.StartsWith("Waits to ", StringComparison.Ordinal);
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, busy: Busy));

        var view = InboxTabs.Split(listed, nested, board, Limited, Busy, waitsForSlot: Waits);

        Assert.Equal([(InboxSection.WorkingNow, k.Working), (InboxSection.WaitingForSlot, heldResume), (InboxSection.WaitingForSlot, heldStart),
                (InboxSection.Idle, k.Idle), (InboxSection.UsageLimit, k.Limited)],
            Sections(view, InboxTab.Claude));
        Assert.Equal(("Waiting for a slot", "starts when one frees"), InboxTabs.CaptionOf(InboxSection.WaitingForSlot));
        // Without the test (the bar's lines, a caller that does not know the cap) nothing moves: the held resume is idle.
        Assert.Equal(InboxSection.Idle, Inbox(Busy).In(InboxTab.Claude).Single(l => l.Id == heldResume).Section);
    }

    // Task 635f96d2 ("held tasks should be differentiated for why they're being hold - ai limit vs computer resources"): a
    // task the machine-busy hold keeps back leaves Idle (a landed pause), Waiting for a slot (a start queued with "machine
    // busy", which the slot test reads too) and its quadrant for "Machine busy", below the cap's slot and above the usage
    // limit, with the chip mark. The usage limit keeps its own section and mark, and the card counts the two apart.
    [Fact]
    public void A_task_the_busy_machine_holds_sits_under_machine_busy_apart_from_the_usage_limit()
    {
        var k = EveryKind();
        var paused = Claudes("Paused for the machine", "s7");
        Change(b => b.SetStatusLine(paused, BusyPause.Line, clock));
        var told = Claudes("Told to carry on", "s8");
        Change(b => b.SetStatusLine(told, BusyPause.CarryOnLine + CarryOnWait.Joint + "machine busy", clock));
        var capped = Claudes("Resume held by the cap", "s9");
        Change(b => b.SetStatusLine(capped, UsagePace.ResumeQueuedLine + "10 task sessions are running", clock));
        var queued = Note("Start held by the machine");
        Change(b => b.SetStatusLine(queued, UsagePace.StartQueuedLine + "machine busy", clock));
        static bool Waits(TaskItem task) => task.StatusLine.StartsWith("Waits to ", StringComparison.Ordinal);
        static bool Machine(TaskItem task) => MachineLoadReport.WaitsForMachine(task.StatusLine, readsQueue: true);
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, busy: Busy));

        var view = InboxTabs.Split(listed, nested, board, Limited, Busy, waitsForSlot: Waits, waitsForMachine: Machine);

        // The sections in order; inside Machine busy the List's own order stands, which these tests do not pin.
        // Waiting for a slot sits right under Working now since task 03b603f9.
        Assert.Equal([InboxSection.WorkingNow, InboxSection.WaitingForSlot, InboxSection.Idle,
                InboxSection.MachineBusy, InboxSection.MachineBusy, InboxSection.MachineBusy, InboxSection.UsageLimit],
            view.In(InboxTab.Claude).Select(l => l.Section));
        Assert.Equal([k.Working, capped, k.Idle], view.In(InboxTab.Claude).Take(3).Select(l => l.Id));
        Assert.Equal(new[] { paused, told, queued }.Order(), view.In(InboxTab.Claude).Where(l => l.Section == InboxSection.MachineBusy).Select(l => l.Id).Order());
        Assert.Equal(k.Limited, view.In(InboxTab.Claude).Last().Id);
        Assert.All(view.Lines.Where(l => l.Section == InboxSection.MachineBusy), l => Assert.Equal(InboxMark.MachineBusy, l.Mark));
        Assert.Equal(("Machine busy", "carries on when the load drops"), InboxTabs.CaptionOf(InboxSection.MachineBusy));
        Assert.Equal(InboxTab.Claude, InboxTabs.TabOf(InboxSection.MachineBusy));
        // The card's counts: one working, one on the usage limit, three held by the machine; the cap's wait in neither.
        Assert.Equal(1, view.Working(InboxTab.Claude));
        Assert.Equal(1, view.Marked(InboxTab.Claude, InboxMark.UsageLimit));
        Assert.Equal(3, view.Marked(InboxTab.Claude, InboxMark.MachineBusy));
        Assert.Equal(0, view.Marked(InboxTab.NeedsYou, InboxMark.MachineBusy));
        Assert.Equal(3, view.Marked(InboxTab.All, InboxMark.MachineBusy));
        // Without the test (a caller that does not know the hold) nothing moves: the paused task is idle as before.
        Assert.Equal(InboxSection.Idle, Inbox(Busy).In(InboxTab.Claude).Single(l => l.Id == paused).Section);
    }

    // A pause sent mid-turn leaves the session working until its step is over, and a session typed into by hand runs
    // anyway: while the list shows it working its line spins under Working now, whatever the hold's line says. With no
    // busy test (the bar before its first list) the line decides. A limit stop outranks the machine, as MarkOf asks it first.
    [Fact]
    public void A_held_task_whose_session_works_anyway_keeps_the_working_mark()
    {
        var paused = Claudes("Review the diff", "s1");
        Change(b => b.SetStatusLine(paused, BusyPause.Line, clock));
        var both = Claudes("Limit and machine", "s2");
        Change(b => b.SetStatusLine(both, LimitLine, clock));
        static bool Machine(TaskItem task) => task.StatusLine == BusyPause.Line || task.Title == "Limit and machine";

        Assert.Equal(InboxMark.Working, InboxTabs.MarkOf(Task(paused), Limited, Busy, waitsForMachine: Machine));
        Assert.Equal(InboxMark.MachineBusy, InboxTabs.MarkOf(Task(paused), Limited, waitsForMachine: Machine));
        Assert.Equal(InboxMark.UsageLimit, InboxTabs.MarkOf(Task(both), Limited, Busy, waitsForMachine: Machine));
    }

    // Task 0a64f87a: a start or resume queued for a free slot wears the WaitsForSlot mark. A working session keeps Working;
    // the usage limit and the busy machine outrank it.
    [Fact]
    public void A_task_queued_for_a_slot_wears_the_waits_for_slot_mark_below_the_two_holds()
    {
        var queued = Claudes("Queued resume", "s1");
        var both = Claudes("Limit and queue", "s2");
        Change(b => b.SetStatusLine(both, LimitLine, clock));
        var machine = Claudes("Machine and queue", "s3");
        static bool Slot(TaskItem task) => true;
        static bool Machine(TaskItem task) => task.Title == "Machine and queue";

        Assert.Equal(InboxMark.WaitsForSlot, InboxTabs.MarkOf(Task(queued), Limited, waitsForSlot: Slot));
        Assert.Equal(InboxMark.Working, InboxTabs.MarkOf(Task(queued), Limited, busy: _ => true, waitsForSlot: Slot));
        Assert.Equal(InboxMark.UsageLimit, InboxTabs.MarkOf(Task(both), Limited, waitsForSlot: Slot));
        Assert.Equal(InboxMark.MachineBusy, InboxTabs.MarkOf(Task(machine), Limited, waitsForMachine: Machine, waitsForSlot: Slot));
    }

    // Task 0a64f87a: a not-started Claude task whose start is queued is "waits for slot", not the not-started ring, and the
    // Claude card counts it.
    [Fact]
    public void A_not_started_claude_task_queued_for_a_slot_sits_under_waiting_for_a_slot_and_is_counted()
    {
        var claudes = Note("Rename the guard");
        Change(b => b.Assign(claudes, Assignee.Claude, clock));
        Change(b => b.SetStatusLine(claudes, UsagePace.StartQueuedLine + "6 task sessions are running", clock));
        static bool Waits(TaskItem task) => task.StatusLine.StartsWith("Waits to ", StringComparison.Ordinal);
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, busy: Busy));

        var view = InboxTabs.Split(listed, nested, board, Limited, Busy, waitsForSlot: Waits);

        var line = view.Lines.Single(l => l.Id == claudes);
        Assert.Equal(InboxSection.WaitingForSlot, line.Section);
        Assert.Equal(InboxMark.WaitsForSlot, line.Mark);
        Assert.Equal(1, view.Marked(InboxTab.Claude, InboxMark.WaitsForSlot));
    }

    // Task 5e98db4d (report #81): a task Petre held by hand wears the HeldByYou mark and sits under "Held by you" after the
    // usage limit, whether it had a session (once idle) or none (once not started), so the Claude card can count it. A hold
    // until the limits are back stays the usage's, and a held session he typed into keeps the working mark.
    [Fact]
    public void A_task_held_by_hand_wears_the_held_mark_and_sits_under_held_by_you()
    {
        var k = EveryKind();
        var idle = Claudes("Held with a session", "s7");
        Change(b => b.SetStatusLine(idle, ReserveStop.HeldSinceLine("Sat 22:26"), clock));
        var fresh = Note("Held before it started");
        Change(b => b.Assign(fresh, Assignee.Claude, clock));
        Change(b => b.SetStatusLine(fresh, ReserveStop.HeldLine, clock));
        var limits = Claudes("Held until the limits", "s8");
        Change(b => b.SetStatusLine(limits, ReserveStop.LimitsHeldLine + " (since Mon 19:20)", clock));
        static bool Stopped(TaskItem task) => Limited(task) || ReserveStop.StoppedForLimits(task.StatusLine);
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, busy: Busy));

        var view = InboxTabs.Split(listed, nested, board, Stopped, Busy);

        Assert.Equal(new[] { idle, fresh }.Order(), view.In(InboxTab.Claude).Where(l => l.Section == InboxSection.HeldByYou).Select(l => l.Id).Order());
        Assert.All(view.Lines.Where(l => l.Section == InboxSection.HeldByYou), l => Assert.Equal(InboxMark.HeldByYou, l.Mark));
        Assert.Equal(InboxSection.HeldByYou, view.In(InboxTab.Claude).Last().Section);
        var limitsLine = view.Lines.Single(l => l.Id == limits);
        Assert.Equal((InboxSection.UsageLimit, InboxMark.UsageLimit), (limitsLine.Section, limitsLine.Mark));
        Assert.Equal(2, view.Marked(InboxTab.All, InboxMark.HeldByYou));
        Assert.Equal(("Held by you", "Start anyway or a comment carries on"), InboxTabs.CaptionOf(InboxSection.HeldByYou));
        Assert.Equal(InboxTab.Claude, InboxTabs.TabOf(InboxSection.HeldByYou));
        Assert.Equal(InboxMark.Working, InboxTabs.MarkOf(Task(idle), Stopped, busy: _ => true));
        Assert.Equal(k.Limited, view.In(InboxTab.Claude).Single(l => l.Section == InboxSection.UsageLimit && l.Id != limits).Id);
    }

    [Fact]
    public void Without_a_busy_test_every_live_task_is_working_as_in_the_list()
    {
        var a = Claudes("One", "s1");
        var b = Claudes("Two", "s2");

        var view = Inbox();

        Assert.All(view.In(InboxTab.Claude), l => Assert.Equal(InboxSection.WorkingNow, l.Section));
        Assert.All(view.In(InboxTab.Claude), l => Assert.Equal(InboxMark.Working, l.Mark));
        Assert.Equal(new[] { a, b }.Order(), view.In(InboxTab.Claude).Select(l => l.Id).Order());
    }

    [Fact]
    public void The_quadrants_become_the_notes_sections_in_order()
    {
        var k = EveryKind();

        Assert.Equal(
            [(InboxSection.DoFirst, k.DoFirst), (InboxSection.Plan, k.Plan), (InboxSection.QuickOnes, k.Quick), (InboxSection.Someday, k.Someday)],
            Sections(Inbox(Busy), InboxTab.Notes));
        Assert.Equal(("Do first", "urgent and important"), InboxTabs.CaptionOf(InboxSection.DoFirst));
        Assert.Equal(("Someday", "neither"), InboxTabs.CaptionOf(InboxSection.Someday));
    }

    // Task 72358c2f: a task assigned to Claude that no session has taken up (a session's `later`, a subtask started with
    // --no-start) is not a note. It wears its own mark and sits last in the Claude tab, under "Not started"; the notes he
    // writes himself stay in Notes.
    [Fact]
    public void Claudes_task_with_no_session_is_not_started_not_a_note()
    {
        var mine = Note("Call the bank");
        var claudes = Note("Rename the guard");
        Change(b => b.Assign(claudes, Assignee.Claude, clock));

        var view = Inbox(_ => false);

        Assert.Equal(InboxMark.NotStarted, view.Lines.Single(l => l.Id == claudes).Mark);
        Assert.Equal((InboxSection.NotStarted, claudes), Sections(view, InboxTab.Claude).Last());
        Assert.DoesNotContain(view.In(InboxTab.Notes), l => l.Id == claudes);
        Assert.Equal(InboxMark.Note, view.Lines.Single(l => l.Id == mine).Mark);
        Assert.Contains(view.In(InboxTab.Notes), l => l.Id == mine);
        Assert.Equal(("Not started", "Claude's, no session yet"), InboxTabs.CaptionOf(InboxSection.NotStarted));
    }

    // Task 03b603f9 (Petre: "put working and pending at the top, not bottom in the inbox, so when i add a task, it's at the
    // top of the list immediately"): a task whose start is in flight leaves Not started for Starting, and Starting, Working
    // now and Waiting for a slot head the Claude tab and the All tab, above every question.
    [Fact]
    public void A_starting_task_and_the_working_and_pending_lines_lead_the_claude_and_all_tabs()
    {
        var k = EveryKind();
        var added = Note("Just added");
        Change(b => b.Assign(added, Assignee.Claude, clock));
        var queued = Note("Start held");
        Change(b => b.SetStatusLine(queued, "Waits to start: 10 task sessions are running", clock));
        static bool Waits(TaskItem task) => task.StatusLine.StartsWith("Waits to ", StringComparison.Ordinal);
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, busy: Busy));

        var view = InboxTabs.Split(listed, nested, board, Limited, Busy, waitsForSlot: Waits, starting: t => t.Id == added);

        var top = new[] { (InboxSection.Starting, added), (InboxSection.WorkingNow, k.Working), (InboxSection.WaitingForSlot, queued) };
        Assert.Equal(top, Sections(view, InboxTab.Claude).Take(3));
        Assert.Equal(top, Sections(view, InboxTab.All).Take(3));
        // Needs you keeps its own order, the question first.
        Assert.Equal(k.Asking, view.In(InboxTab.NeedsYou).First().Id);
        Assert.Equal(InboxTab.Claude, view.Lines.Single(l => l.Id == added).Tab);
        Assert.Equal(("Starting", "a session is on its way"), InboxTabs.CaptionOf(InboxSection.Starting));
        // Without the test the same task is not started, last in the Claude tab, as before.
        var before = InboxTabs.Split(listed, nested, board, Limited, Busy, waitsForSlot: Waits);
        Assert.Equal((InboxSection.NotStarted, added), Sections(before, InboxTab.Claude).Last());
    }

    // Deskbar task 517b54c2 ("appeared at the top as pending and disappeared immediately"): a start that went, whose first
    // turn is not seen yet (`freshStart`), stays under Starting instead of falling to Not started, but never over news: a
    // question keeps its own section even with the same test saying yes for it.
    [Fact]
    public void A_fresh_start_stays_under_starting_out_of_quiet_sections_but_never_over_a_question()
    {
        var k = EveryKind();
        var added = Note("Just added");
        Change(b => b.Assign(added, Assignee.Claude, clock));
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, busy: Busy));

        var view = InboxTabs.Split(listed, nested, board, Limited, Busy, freshStart: t => t.Id == added || t.Id == k.Asking);

        Assert.Equal((InboxSection.Starting, added), Sections(view, InboxTab.Claude).First());
        Assert.Equal(InboxSection.Questions, view.Lines.Single(l => l.Id == k.Asking).Section);
        Assert.True(InboxTabs.QuietBeforeFirstTurn(InboxSection.NotStarted));
        Assert.False(InboxTabs.QuietBeforeFirstTurn(InboxSection.Permissions));
        Assert.False(InboxTabs.QuietBeforeFirstTurn(InboxSection.UsageLimit));
    }

    // A subtask drawn under its parent goes where the parent goes, even when its own state would put it elsewhere; its
    // mark still says its own state.
    [Fact]
    public void A_nested_subtask_stays_with_its_parent()
    {
        var parent = Claudes("Parent at work", "s1");
        var child = Note("Plain subtask");
        Change(b => b.SetParent(child, parent, clock));

        var view = Inbox(_ => true);

        Assert.Equal([parent, child], view.In(InboxTab.Claude).Select(l => l.Id));
        var line = view.In(InboxTab.Claude)[1];
        Assert.True(line.Nested);
        Assert.Equal(InboxMark.Note, line.Mark);
        Assert.Empty(view.In(InboxTab.Notes));
    }

    [Theory]
    [InlineData(TaskFilter.Open, true, false, true)]
    [InlineData(TaskFilter.WaitingOnYou, true, false, true)]
    [InlineData(TaskFilter.Open, false, false, false)]
    [InlineData(TaskFilter.Open, true, true, false)]
    [InlineData(TaskFilter.Closed, true, false, false)]
    [InlineData(TaskFilter.Snoozed, true, false, false)]
    [InlineData(TaskFilter.OpenAndClosed, true, false, false)]
    public void Tabs_apply_unless_words_an_id_closed_or_snoozed(TaskFilter filter, bool searchBlank, bool foundById, bool tabbed) =>
        Assert.Equal(tabbed, InboxTabs.TabsApply(filter, searchBlank, foundById));

    [Fact]
    public void Without_tabs_the_lines_are_in_the_lists_order()
    {
        EveryKind();

        var view = Inbox(Busy, tabbed: false);

        Assert.False(view.Tabbed);
        Assert.Equal(Listed(Busy), view.Lines.Select(l => l.Id));
        Assert.All(view.Lines, l => Assert.Equal(InboxSection.Matches, l.Section));
    }

    [Fact]
    public void Closed_lines_carry_the_closed_mark()
    {
        var closed = Note("Old errand");
        Change(b => b.Close(closed, clock));

        var view = Inbox(filter: TaskFilter.Closed, tabbed: false);

        Assert.Equal(InboxMark.Closed, Assert.Single(view.Lines).Mark);
    }

    [Fact]
    public void Each_state_has_its_mark()
    {
        var k = EveryKind();
        var ended = Claudes("Session ended", "s9", live: false);
        Change(b => b.SetStatus(ended, TaskStatus.InProgress, clock));
        InboxMark Mark(Guid id) => InboxTabs.MarkOf(Task(id), Limited, Busy);

        Assert.Equal(InboxMark.Asks, Mark(k.Asking));
        Assert.Equal(InboxMark.Finished, Mark(k.Done));
        Assert.Equal(InboxMark.Working, Mark(k.Working));
        Assert.Equal(InboxMark.Idle, Mark(k.Idle));
        Assert.Equal(InboxMark.WentQuiet, Mark(k.Quiet));
        Assert.Equal(InboxMark.UsageLimit, Mark(k.Limited));
        Assert.Equal(InboxMark.Note, Mark(k.Someday));
        // A Claude task with no live session is idle, not a note: the empty box is for a task no session ever worked on.
        Assert.Equal(InboxMark.Idle, Mark(ended));
    }

    [Fact]
    public void A_question_the_keeper_asked_because_it_gave_up_is_went_quiet()
    {
        var task = Claudes("Could not restart", "s1");
        Change(b => b.Ask(task, SessionKeeper.LoopGaveUp, clock));
        Assert.True(SessionKeeper.GivenUp(Task(task)));

        Assert.Equal(InboxMark.WentQuiet, InboxTabs.MarkOf(Task(task), Limited));
        // It is still a question in "Needs you", where every question is.
        Assert.Equal(InboxSection.Questions, Inbox().Lines.Single(l => l.Id == task).Section);
    }

    // Task 9b7ac449 (Petre, a finished parent's page reading "Finished. Waits for its 9 open subtasks" while its session
    // was at work on a probe): a Done task whose live session is busy right now shows Claude working, not the done tick.
    // Only on the session list's word: without a busy test (the bar, before the first list) a Done task stays finished,
    // since a live session alone is how every Done task sits until its session ends.
    [Fact]
    public void A_done_task_whose_session_is_busy_shows_claude_working()
    {
        var done = Claudes("Find what used the limit", "s1");
        Change(b => b.MarkDone(done, clock));
        var idle = Claudes("Lighter terminal", "s2");
        Change(b => b.MarkDone(idle, clock));
        var ended = Claudes("Session ended", "s3", live: false);
        Change(b => b.MarkDone(ended, clock));
        bool BusyOne(TaskItem t) => t.Id == done;

        Assert.Equal(InboxMark.Working, InboxTabs.MarkOf(Task(done), Limited, BusyOne));
        Assert.Equal(InboxMark.Finished, InboxTabs.MarkOf(Task(idle), Limited, BusyOne));
        // No live session and the busy test says no: finished.
        Assert.Equal(InboxMark.Finished, InboxTabs.MarkOf(Task(ended), Limited, BusyOne));
        // No busy test at all: finished, as before.
        Assert.Equal(InboxMark.Finished, InboxTabs.MarkOf(Task(done), Limited));
        // Working outranks the ring a change not running yet wears, and the unchecked deploy's mark.
        Assert.Equal(InboxMark.Working, InboxTabs.MarkOf(Task(done), Limited, BusyOne, hollow: _ => true));
        Assert.Equal(InboxMark.Working, InboxTabs.MarkOf(Task(done), Limited, BusyOne, hollow: _ => true, @unchecked: _ => true));
        // The line stays among the finished tasks, so it does not jump section at every turn.
        Assert.Equal(InboxSection.Finished, Inbox(BusyOne).Lines.Single(l => l.Id == done).Section);
        Assert.Equal(InboxMark.Working, Inbox(BusyOne).Lines.Single(l => l.Id == done).Mark);
    }

    // Task 6664f5e3 ("working shouldn't be closed"): a finished task's session ran `task done`, moved to a new task and kept
    // working, so the page's chat said "Working" over "Finished. Check it and close". The page takes its chat's word: a
    // turn under way turns each finished mark to Working, and leaves every other mark alone.
    [Theory]
    [InlineData(InboxMark.Finished)]
    [InlineData(InboxMark.FinishedNotRunning)]
    [InlineData(InboxMark.DeployUnchecked)]
    public void A_finished_page_whose_chat_shows_a_turn_shows_claude_working(InboxMark finished)
    {
        Assert.Equal(InboxMark.Working, InboxTabs.WithTurnUnderWay(finished, turnUnderWay: true));
        Assert.Equal(finished, InboxTabs.WithTurnUnderWay(finished, turnUnderWay: false));
    }

    [Theory]
    [InlineData(InboxMark.Asks)]
    [InlineData(InboxMark.WaitsForDeploy)]
    [InlineData(InboxMark.ReadyToMerge)]
    [InlineData(InboxMark.UsageLimit)]
    [InlineData(InboxMark.Idle)]
    [InlineData(InboxMark.Closed)]
    [InlineData(InboxMark.Snoozed)]
    public void A_turn_under_way_leaves_every_mark_but_the_finished_ones(InboxMark mark) =>
        Assert.Equal(mark, InboxTabs.WithTurnUnderWay(mark, turnUnderWay: true));

    // Task 01ef5f52: a page that waits for his merge while its session rebases the pull request keeps the merge mark and
    // shows a Working chip beside it, whether the session list or the followed chat is the one that says so.
    [Theory]
    [InlineData(InboxMark.Asks)]
    [InlineData(InboxMark.ReadyToMerge)]
    [InlineData(InboxMark.WaitsForDeploy)]
    [InlineData(InboxMark.WentQuiet)]
    public void A_mark_that_outranks_working_shows_the_working_chip_while_claude_works(InboxMark mark)
    {
        Assert.True(InboxTabs.WorksBehindMark(mark, sessionWorking: true, turnUnderWay: false));
        Assert.True(InboxTabs.WorksBehindMark(mark, sessionWorking: false, turnUnderWay: true));
        Assert.False(InboxTabs.WorksBehindMark(mark, sessionWorking: false, turnUnderWay: false));
    }

    // The Working mark says it already; a permission card holds the session; a snoozed or closed task was put away; a
    // finished mark turns to Working itself (WithTurnUnderWay); Idle and the waits below Working have the session list's word.
    [Theory]
    [InlineData(InboxMark.Working)]
    [InlineData(InboxMark.AsksPermission)]
    [InlineData(InboxMark.Snoozed)]
    [InlineData(InboxMark.Closed)]
    [InlineData(InboxMark.Finished)]
    [InlineData(InboxMark.Idle)]
    [InlineData(InboxMark.WaitsForMerge)]
    [InlineData(InboxMark.UsageLimit)]
    public void Other_marks_show_no_working_chip(InboxMark mark) =>
        Assert.False(InboxTabs.WorksBehindMark(mark, sessionWorking: true, turnUnderWay: true));

    // Task 573d3323 (Petre: "working session shows the chip for done, when it should say working immediately"): he wrote on
    // a finished task whose session had ended, and while Deskbar compacted the cold conversation and resumed it with his
    // message, no session was live and the page kept the done tick. The busy test counts a session Deskbar is taking a
    // message to (ClaudeTaskActions.WorkingCount, ClaudeSessions.TakingMessage), live or not, and its yes is enough.
    [Fact]
    public void A_done_task_whose_ended_session_is_taking_a_message_shows_claude_working()
    {
        var ended = Claudes("Audit resumed sessions", "s1", live: false);
        Change(b => b.MarkDone(ended, clock));
        bool TakingMessage(TaskItem t) => t.Id == ended;

        Assert.Equal(InboxMark.Working, InboxTabs.MarkOf(Task(ended), Limited, TakingMessage));
        // The line stays among the finished tasks, as for a live session at work.
        Assert.Equal(InboxSection.Finished, Inbox(TakingMessage).Lines.Single(l => l.Id == ended).Section);
        // Once the message is taken and the list has its say, the tick comes back.
        Assert.Equal(InboxMark.Finished, InboxTabs.MarkOf(Task(ended), Limited, _ => false));
    }

    [Fact]
    public void Since_is_when_the_state_began()
    {
        var k = EveryKind();
        DateTimeOffset Since(Guid id) => InboxTabs.SinceOf(Task(id), InboxTabs.MarkOf(Task(id), Limited, Busy));

        Assert.Equal(Task(k.Asking).WaitingSince.GetValueOrDefault(Task(k.Asking).Raised), Since(k.Asking));
        Assert.Equal(Task(k.Quiet).HandedBack.Value, Since(k.Quiet));
        Assert.Equal(Task(k.Done).Raised, Since(k.Done));
        Assert.Equal(Task(k.Working).UpdatedAt, Since(k.Working));
        Assert.Equal(Task(k.Someday).Created, Since(k.Someday));
    }

    [Fact]
    public void A_line_with_a_link_is_marked()
    {
        var a = Note("One");
        var b = Note("Two");
        var c = Note("Three");
        Change(x => x.Relate(a, b, clock));

        var view = Inbox();

        Assert.True(view.Lines.Single(l => l.Id == a).Linked);
        Assert.True(view.Lines.Single(l => l.Id == b).Linked);
        Assert.False(view.Lines.Single(l => l.Id == c).Linked);
    }

    [Fact]
    public void Filters_on_counts_each_filter_once()
    {
        Assert.Equal(0, InboxTabs.FiltersOn(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.All, TaskAssigneeFilter.All, TaskGoalFilter.All, false, false));
        // "This workspace" is the header's own switch, not a filter in the sheet.
        Assert.Equal(0, InboxTabs.FiltersOn(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.Current, TaskAssigneeFilter.All, TaskGoalFilter.All, false, false));
        Assert.Equal(6, InboxTabs.FiltersOn(TaskFilter.Done, ClaudeSessionFilter.Idle, TaskWorkspaceFilter.On(Guid.NewGuid()), TaskAssigneeFilter.Me,
            TaskGoalFilter.NoGoal, true, true));
        Assert.Equal(1, InboxTabs.FiltersOn(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.On(Free), TaskAssigneeFilter.All, TaskGoalFilter.All, false, false));
        // "By workspace" unticked (task 522f234d) counts only under Everywhere, the one place the Inbox groups by workspace.
        Assert.Equal(1, InboxTabs.FiltersOn(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.All, TaskAssigneeFilter.All, TaskGoalFilter.All, false, true));
        Assert.Equal(0, InboxTabs.FiltersOn(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.Current, TaskAssigneeFilter.All, TaskGoalFilter.All, false, true));
    }

    // Task e11a8854: the chips under the folded Filter name the filters that HIDE tasks, in the sheet's order. Folded
    // subtasks and the "By workspace" box arrange lines and get no chip, and neither does the header's own switch.
    [Fact]
    public void Hiding_names_only_the_filters_that_hide_tasks()
    {
        Assert.Empty(InboxTabs.Hiding(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.Current, TaskAssigneeFilter.All, TaskGoalFilter.All));
        Assert.Equal([InboxFilter.Claude],
            InboxTabs.Hiding(TaskFilter.Open, ClaudeSessionFilter.Any, TaskWorkspaceFilter.All, TaskAssigneeFilter.All, TaskGoalFilter.All));
        Assert.Equal([InboxFilter.Status, InboxFilter.Claude, InboxFilter.Workspace, InboxFilter.Assignee, InboxFilter.Goal],
            InboxTabs.Hiding(TaskFilter.Done, ClaudeSessionFilter.Idle, TaskWorkspaceFilter.On(Free), TaskAssigneeFilter.Me, TaskGoalFilter.NoGoal));
        // This morning's "Filter · 2": the Claude switch and folded subtasks, of which only the switch hides a task.
        Assert.Equal(2, InboxTabs.FiltersOn(TaskFilter.Open, ClaudeSessionFilter.Any, TaskWorkspaceFilter.All, TaskAssigneeFilter.All, TaskGoalFilter.All, true, false));
    }

    // Deskbar task 5602b339: the server filter hides tasks too, so it is counted and named, right after the merge chip.
    [Fact]
    public void The_server_filter_hides_tasks_and_comes_after_the_merge_chip()
    {
        Assert.Equal([InboxFilter.Claude, InboxFilter.WaitingForMerge, InboxFilter.Host],
            InboxTabs.Hiding(TaskFilter.Open, ClaudeSessionFilter.Any, TaskWorkspaceFilter.All, TaskAssigneeFilter.All, TaskGoalFilter.All,
                waitingForMerge: true, onServer: true));
        Assert.Equal(1, InboxTabs.FiltersOn(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.All, TaskAssigneeFilter.All, TaskGoalFilter.All,
            false, false, onServer: true));
    }

    // Deskbar task 8de0db06: a person's chip hides tasks too, so it is counted and named, right after the server filter.
    [Fact]
    public void The_person_filter_hides_tasks_and_comes_after_the_server_filter()
    {
        Assert.Equal([InboxFilter.Host, InboxFilter.Person],
            InboxTabs.Hiding(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.All, TaskAssigneeFilter.All, TaskGoalFilter.All,
                onServer: true, withPerson: true));
        Assert.Equal(1, InboxTabs.FiltersOn(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.All, TaskAssigneeFilter.All, TaskGoalFilter.All,
            false, false, withPerson: true));
    }

    // Deskbar task 4d890f8c: the "Waiting for merge" chip hides tasks as the Claude switch does, so it is counted in
    // "Filter · N" and named under the folded sheet, right after the switch, as it is drawn in the sheet.
    [Fact]
    public void The_waiting_for_merge_chip_hides_tasks_and_comes_right_after_the_Claude_switch()
    {
        Assert.Equal([InboxFilter.WaitingForMerge],
            InboxTabs.Hiding(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.All, TaskAssigneeFilter.All, TaskGoalFilter.All, waitingForMerge: true));
        Assert.Equal([InboxFilter.Status, InboxFilter.Claude, InboxFilter.WaitingForMerge, InboxFilter.Workspace, InboxFilter.Assignee, InboxFilter.Goal],
            InboxTabs.Hiding(TaskFilter.Done, ClaudeSessionFilter.Idle, TaskWorkspaceFilter.On(Free), TaskAssigneeFilter.Me, TaskGoalFilter.NoGoal, waitingForMerge: true));
        Assert.Equal(1, InboxTabs.FiltersOn(TaskFilter.Open, ClaudeSessionFilter.Off, TaskWorkspaceFilter.All, TaskAssigneeFilter.All, TaskGoalFilter.All, false, false, waitingForMerge: true));
        Assert.Equal(7, InboxTabs.FiltersOn(TaskFilter.Done, ClaudeSessionFilter.Idle, TaskWorkspaceFilter.On(Free), TaskAssigneeFilter.Me,
            TaskGoalFilter.NoGoal, true, true, waitingForMerge: true));
    }

    // The chip's test is the mark, the one the Claude tab's section is made from: on a board whose lines are neither pinned
    // nor nested, the tasks the chip keeps are exactly the lines under "Waiting for merge".
    [Fact]
    public void The_waiting_for_merge_chip_keeps_exactly_the_tasks_of_the_Claude_tabs_section()
    {
        EveryKind();
        var live = WithPullRequest("Live and idle", "s7", OpenPr);
        var ended = WithPullRequest("Session ended", "s8", OpenPr, live: false);
        WithPullRequest("Merged already", "s9", MergedPr);
        WithPullRequest("Not asked yet", "s10", UnknownPr);
        bool Waits(TaskItem t) => InboxTabs.MarkOf(t, Limited, Busy, waitsForMerge: WaitsForMerge) == InboxMark.WaitsForMerge;

        var section = InboxWithMerges(Busy, WaitsForMerge).Lines.Where(l => l.Section == InboxSection.WaitingForMerge).Select(l => l.Id).Order().ToArray();
        var kept = WaitingForMergeOnly.Narrow(board, on: true, Waits).Tasks.Select(t => t.Id).Order().ToArray();

        Assert.Equal(new[] { live, ended }.Order().ToArray(), section);
        Assert.Equal(section, kept);
    }

    // The other half, said out loud: the chip goes by the mark wherever the line is drawn. A pinned task waiting for a merge
    // is drawn under Pinned, not under the section, and the chip still counts and shows it.
    [Fact]
    public void The_waiting_for_merge_chip_keeps_a_pinned_task_the_section_does_not_list()
    {
        var id = WithPullRequest("Pinned and waiting", "s1", OpenPr);
        Change(b => b.PinOnTop(id, true, clock));
        bool Waits(TaskItem t) => InboxTabs.MarkOf(t, Limited, _ => false, waitsForMerge: WaitsForMerge) == InboxMark.WaitsForMerge;

        Assert.DoesNotContain(InboxWithMerges(_ => false, WaitsForMerge).Lines, l => l.Section == InboxSection.WaitingForMerge);
        Assert.Equal([id], WaitingForMergeOnly.Narrow(board, on: true, Waits).Tasks.Select(t => t.Id));
    }

    [Fact]
    public void A_task_the_inbox_lists_names_its_tab()
    {
        var k = EveryKind();
        var view = Inbox(Busy);

        Assert.Equal(InboxTab.NeedsYou, view.TabOf(k.Asking).Value);
        Assert.Equal(InboxTab.Claude, view.TabOf(k.Limited).Value);
        Assert.Equal(InboxTab.Notes, view.TabOf(k.Plan).Value);
        Assert.True(view.TabOf(Guid.NewGuid()).HasNoValue);
    }

    // --- a permission question (Allow / Deny from a task's page) ---------------------------------------------------------

    // The task whose session waits on a permission question leads Needs you, in a section of its own, with the shield,
    // whatever its group: working, idle or even waiting on a question of its own.
    [Fact]
    public void A_permission_question_leads_needs_you_with_its_own_mark()
    {
        var kinds = EveryKind();
        bool Asks(TaskItem task) => task.Id == kinds.Working || task.Id == kinds.Asking;
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, busy: Busy));

        var view = InboxTabs.Split(listed, nested, board, Limited, Busy, asksPermission: Asks);

        // Since Deskbar task d696b5fd it is drawn under Stuck, on top of every tab, and still counts under Needs you.
        var needsYou = view.In(InboxTab.NeedsYou);
        Assert.Equal(InboxSection.Stuck, needsYou[0].Section);
        Assert.Equal(InboxSection.Stuck, needsYou[1].Section);
        Assert.Equal(new[] { kinds.Asking, kinds.Working }.Order(), needsYou.Take(2).Select(l => l.Id).Order());
        Assert.All(needsYou.Take(2), l => Assert.Equal(InboxMark.AsksPermission, l.Mark));
        Assert.All(needsYou.Take(2), l => Assert.Equal(InboxTab.NeedsYou, l.Tab));
        Assert.Equal(new[] { kinds.Asking, kinds.Working }.Order(), view.In(InboxTab.Claude).Take(2).Select(l => l.Id).Order());
        Assert.Equal(("Asks permission", "a yes or a no"), InboxTabs.CaptionOf(InboxSection.Permissions));
    }

    // Closed and snoozed keep their own marks: no question can be answered from them.
    [Fact]
    public void A_closed_task_keeps_its_mark()
    {
        var id = Claudes("Closed one", "s9");
        Change(b => b.Close(id, clock, stoppingClaude: true));

        Assert.Equal(InboxMark.Closed, InboxTabs.MarkOf(Task(id), Limited, asksPermission: _ => true));
    }

    [Fact]
    public void Without_a_question_nothing_changes()
    {
        EveryKind();
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, busy: Busy));

        Assert.Equal(Inbox(Busy).Lines, InboxTabs.Split(listed, nested, board, Limited, Busy, asksPermission: _ => false).Lines);
    }

    // WAITS FOR MERGE: a task whose pull request is open and waits for the repository owner's merge, with nothing asked
    // of the user and Claude not at work on it. The pull request's state is what GitHub last said (TaskService.StateOf);
    // here a plain dictionary stands in for it.
    static readonly PullRequestLink OpenPr = new("Example", "shop", 41);
    static readonly PullRequestLink MergedPr = new("Example", "shop", 42);
    static readonly PullRequestLink UnknownPr = new("Example", "shop", 43);

    static Maybe<PullRequestState> StateOf(PullRequestLink link) =>
        link.Key == OpenPr.Key ? PullRequestState.Open : link.Key == MergedPr.Key ? PullRequestState.Merged : Maybe<PullRequestState>.None;

    static bool WaitsForMerge(TaskItem task) => InboxTabs.HasOpenPullRequest(task, StateOf);

    InboxView InboxWithMerges(Func<TaskItem, bool>? busy = null, Func<TaskItem, bool>? waitsForMerge = null)
    {
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, busy: busy));
        return InboxTabs.Split(listed, nested, board, Limited, busy, waitsForMerge: waitsForMerge);
    }

    Guid WithPullRequest(string title, string session, PullRequestLink link, bool live = true)
    {
        var id = Claudes(title, session, live);
        Change(b => b.AddPullRequest(id, link, clock));
        return id;
    }

    [Fact]
    public void Only_an_open_pull_request_of_the_task_itself_waits_for_merge()
    {
        var open = WithPullRequest("Open one", "s1", OpenPr);
        var merged = WithPullRequest("Merged one", "s2", MergedPr);
        var unknown = WithPullRequest("Not asked yet", "s3", UnknownPr);
        var none = Claudes("No pull request", "s4");
        var deployOnly = Claudes("Deploy pull request only", "s5");
        Change(b => b.AddDeployPullRequest(deployOnly, OpenPr, clock));

        Assert.True(WaitsForMerge(Task(open)));
        Assert.False(WaitsForMerge(Task(merged)));
        Assert.False(WaitsForMerge(Task(unknown)));
        Assert.False(WaitsForMerge(Task(none)));
        Assert.False(WaitsForMerge(Task(deployOnly)));
    }

    // The page header's pull request chip says the state in words (Deskbar task 86d66fb9): no answer yet is the bare label.
    [Fact]
    public void The_pull_request_chip_is_the_bare_label_when_GitHub_has_not_been_heard()
    {
        Assert.Equal("shop PR #41", InboxTabs.PullRequestChipLabel(OpenPr, Maybe<PullRequestState>.None));
    }

    [Theory]
    [InlineData(PullRequestState.Open, "shop PR #41 \u00b7 open")]
    [InlineData(PullRequestState.Merged, "shop PR #41 \u00b7 merged")]
    [InlineData(PullRequestState.Closed, "shop PR #41 \u00b7 closed")]
    public void The_pull_request_chip_says_the_state_in_words(PullRequestState state, string expected)
    {
        Assert.Equal(expected, InboxTabs.PullRequestChipLabel(OpenPr, Maybe.From(state)));
    }

    [Fact]
    public void An_idle_task_with_an_open_pull_request_waits_for_merge_in_the_claude_tab()
    {
        var k = EveryKind();
        var live = WithPullRequest("Live and idle", "s7", OpenPr);
        var ended = WithPullRequest("Session ended", "s8", OpenPr, live: false);

        var view = InboxWithMerges(Busy, WaitsForMerge);

        Assert.Equal(InboxMark.WaitsForMerge, InboxTabs.MarkOf(Task(live), Limited, Busy, waitsForMerge: WaitsForMerge));
        Assert.All(new[] { live, ended }, id => Assert.Equal(InboxMark.WaitsForMerge, view.Lines.Single(l => l.Id == id).Mark));
        // After Working now, before Idle: the ended session's task leaves its quadrant (Notes) for the section too.
        Assert.Equal([(InboxSection.WorkingNow, k.Working), (InboxSection.WaitingForMerge, live), (InboxSection.WaitingForMerge, ended),
                (InboxSection.Idle, k.Idle), (InboxSection.UsageLimit, k.Limited)],
            Sections(view, InboxTab.Claude));
        Assert.Equal(("Waiting for merge", "pull request open, nothing asked"), InboxTabs.CaptionOf(InboxSection.WaitingForMerge));
        Assert.Equal(InboxTab.Claude, InboxTabs.TabOf(InboxSection.WaitingForMerge));
        Assert.Equal(Task(live).UpdatedAt, InboxTabs.SinceOf(Task(live), InboxMark.WaitsForMerge));
    }

    [Fact]
    public void A_session_at_work_on_a_task_with_an_open_pull_request_still_shows_working()
    {
        var working = WithPullRequest("Review the diff", "s1", OpenPr);

        var view = InboxWithMerges(Busy, WaitsForMerge);

        Assert.Equal((InboxSection.WorkingNow, InboxMark.Working), view.Lines.Single(l => l.Id == working) switch { var l => (l.Section, l.Mark) });
    }

    // Nothing changes for a task that waits on the user: a merge only he can do keeps its own glyph, any other question the bubble.
    [Fact]
    public void A_task_waiting_on_the_user_keeps_its_mark_whatever_its_pull_request()
    {
        var merge = WithPullRequest("Asks for the merge", "s1", OpenPr);
        Change(b => b.Ask(merge, "Merge [shop #41](https://github.com/Example/shop/pull/41): CI is green", clock));
        var question = WithPullRequest("Asks a question", "s2", OpenPr);
        Change(b => b.Ask(question, "Blue or green?", clock));

        var view = InboxWithMerges(_ => false, WaitsForMerge);

        Assert.Equal(InboxMark.ReadyToMerge, view.Lines.Single(l => l.Id == merge).Mark);
        Assert.Equal(InboxMark.Asks, view.Lines.Single(l => l.Id == question).Mark);
        // Task fc4c01dd: the merge ask has its own section, the question stays among the questions.
        Assert.Equal(InboxSection.Merges, view.Lines.Single(l => l.Id == merge).Section);
        Assert.Equal(InboxSection.Questions, view.Lines.Single(l => l.Id == question).Section);
    }

    // Task fc4c01dd ("merged should be separate from questions"): a question that only asks for his merge sits under "To
    // merge", below the questions and the quiet sessions and above "To deploy", the bar's order of kinds. It is asked
    // first here, so the List's order (oldest ask first) would have put it at the top of the questions.
    [Fact]
    public void A_merge_ask_sits_in_its_own_section_between_went_quiet_and_the_deploys()
    {
        var merge = Claudes("Headplane ACL", "m0");
        Change(b => b.Ask(merge, "Merge [shop #41](https://github.com/Example/shop/pull/41): CI is green", clock));
        var deploy = Claudes("Manager panel", "d0");
        Change(b => b.Ask(deploy, "Install v2.6.86, which has the panel.", clock, deploy: true));
        var k = EveryKind();
        var view = Inbox(Busy);

        Assert.Equal([(InboxSection.Questions, k.Asking), (InboxSection.WentQuiet, k.Quiet), (InboxSection.Merges, merge),
            (InboxSection.Deploys, deploy), (InboxSection.Finished, k.Done)], Sections(view, InboxTab.NeedsYou));
        Assert.Equal(InboxMark.ReadyToMerge, view.Lines.Single(l => l.Id == merge).Mark);
        Assert.Equal(InboxTab.NeedsYou, InboxTabs.TabOf(InboxSection.Merges));
        Assert.Equal(("To merge", "a pull request waits for you"), InboxTabs.CaptionOf(InboxSection.Merges));
    }

    // Deskbar task ac76f81c: the merge that turns a red main green heads the merges, in a section of its own, and the
    // owner's count is the open tasks told to wait for it, the owner and closed ones left out.
    [Fact]
    public void A_red_mains_fix_heads_the_merges_and_counts_the_open_tasks_waiting()
    {
        var plain = Claudes("Ordinary merge", "m0");
        Change(b => b.Ask(plain, "Merge [shop #41](https://github.com/Example/shop/pull/41): CI is green", clock));
        var fix = Claudes("Fix red main", "m1");
        Change(b => b.Ask(fix, "Merge [shop #44](https://github.com/Example/shop/pull/44): turns main green", clock));
        var waiter = Claudes("Waits for green", "w0");
        var closed = Claudes("Gone", "w1");
        Change(b => b.Close(closed, clock, stoppingClaude: true, anyway: true));
        var red = new RedMain("main", "abc", ["Build"], "https://example.com/run", clock)
        {
            Owner = fix,
            Told = [new StoodDown(waiter, OpenPr), new StoodDown(waiter, MergedPr), new StoodDown(closed, OpenPr), new StoodDown(fix, OpenPr)],
        };
        var watch = RepoWatchState.Empty with { RedMains = new Dictionary<string, RedMain> { ["example/shop"] = red } };

        var fixes = RedMainFixes.Of(watch, board);
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All));
        var view = InboxTabs.Split(listed, nested, board, Limited, fixesRedMain: t => fixes.ContainsKey(t.Id));

        Assert.Equal(new RedMainFix("example/shop", 1), Assert.Single(fixes).Value);
        Assert.Equal("Fixes red main · 1 task waits", RedMainFixes.WordsOf(fixes[fix]));
        var merges = view.In(InboxTab.NeedsYou).Where(l => l.Mark == InboxMark.ReadyToMerge).Select(l => (l.Section, l.Id)).ToArray();
        Assert.Equal([(InboxSection.FixesRedMain, fix), (InboxSection.Merges, plain)], merges);
        Assert.Equal(InboxTab.NeedsYou, InboxTabs.TabOf(InboxSection.FixesRedMain));
        // Without the test, the fix is an ordinary merge, as before.
        Assert.Equal(InboxSection.Merges, Inbox().Lines.Single(l => l.Id == fix).Section);
    }

    [Fact]
    public void A_red_main_nobody_owns_yet_has_no_fix()
    {
        var red = new RedMain("main", "abc", ["Build"], "https://example.com/run", clock);
        var watch = RepoWatchState.Empty with { RedMains = new Dictionary<string, RedMain> { ["example/shop"] = red } };

        Assert.Empty(RedMainFixes.Of(watch, board));
        Assert.Equal("Fixes red main", RedMainFixes.WordsOf(new RedMainFix("example/shop", 0)));
        Assert.Equal("Fixes red main · 3 tasks wait", RedMainFixes.WordsOf(new RedMainFix("example/shop", 3)));
    }

    [Fact]
    public void A_merged_or_unknown_pull_request_or_no_answer_leaves_the_task_idle()
    {
        var merged = WithPullRequest("Merged one", "s1", MergedPr);
        var unknown = WithPullRequest("Not asked yet", "s2", UnknownPr);
        var open = WithPullRequest("Open one", "s3", OpenPr);

        var view = InboxWithMerges(_ => false, WaitsForMerge);
        var without = InboxWithMerges(_ => false);

        Assert.Equal(InboxMark.Idle, view.Lines.Single(l => l.Id == merged).Mark);
        Assert.Equal(InboxMark.Idle, view.Lines.Single(l => l.Id == unknown).Mark);
        Assert.All(without.Lines, l => Assert.Equal(InboxMark.Idle, l.Mark));
        Assert.All(without.Lines, l => Assert.Equal(InboxSection.Idle, l.Section));
        Assert.Equal(InboxMark.Idle, InboxTabs.MarkOf(Task(open), Limited, _ => false));
    }

    // A pinned task waiting for merge is drawn under Pinned and counts in the Claude tab, where its own section is.
    [Fact]
    public void A_pinned_task_waiting_for_merge_counts_in_the_claude_tab()
    {
        var id = WithPullRequest("Pinned and waiting", "s1", OpenPr);
        Change(b => b.PinOnTop(id, true, clock));

        var line = InboxWithMerges(_ => false, WaitsForMerge).Lines.Single(l => l.Id == id);

        Assert.Equal((InboxSection.Pinned, InboxTab.Claude, InboxMark.WaitsForMerge), (line.Section, line.Tab, line.Mark));
    }

    // PINNED TASKS NEVER HIDE (Deskbar task 5fb35a17): Grouped's keep, the panel's pinned tasks, lets a task past the
    // workspace, assignee and status filters, and nothing else past them; without it the filters decide as before.
    [Fact]
    public void A_kept_pinned_task_shows_past_the_workspace_assignee_and_status_filters()
    {
        var pinned = Note("Pinned, in no workspace");
        var other = Note("Not pinned, in no workspace");
        Change(b => b.PinOnTop(pinned, true, clock));
        var elsewhere = TaskWorkspaceFilter.On(Maybe.From(Guid.NewGuid()));
        IReadOnlyList<Guid> Listed(Func<TaskItem, bool>? keep) =>
            TaskViews.Grouped(board, TaskFilter.Done, elsewhere, TaskAssigneeFilter.Claude, keep: keep).SelectMany(g => g.Tasks).Select(t => t.Id).ToArray();

        Assert.Empty(Listed(null));
        Assert.Equal([pinned], Listed(t => t.PinnedOnTop));
        Assert.DoesNotContain(other, Listed(t => t.PinnedOnTop));
    }

    // THE WORKSPACE SWITCH NARROWS THE PINS (Deskbar task 314d905f): InboxTabs.KeepsPin, what the panel passes as that keep,
    // holds a pin past the other filters only where the workspace or the group on show holds the task.
    [Fact]
    public void A_pin_is_kept_only_in_the_workspace_or_group_on_show()
    {
        var (here, sibling, elsewhere, group) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var note = Note("Pinned");
        Change(b => b.PinOnTop(note, true, clock));
        var pinned = board.Tasks.Single(t => t.Id == note);
        TaskItem On(Guid workspace) => pinned with { WorkspaceId = Maybe.From(workspace) };
        var ofGroup = TaskWorkspaceFilter.CurrentGroup.Resolved(Maybe.From(here), Maybe.From(group), [here, sibling]);

        Assert.True(InboxTabs.KeepsPin(On(sibling), ofGroup));
        Assert.False(InboxTabs.KeepsPin(On(elsewhere), ofGroup));
        Assert.False(InboxTabs.KeepsPin(pinned, ofGroup));
        Assert.False(InboxTabs.KeepsPin(On(sibling), TaskWorkspaceFilter.On(Maybe.From(here))));
        Assert.True(InboxTabs.KeepsPin(On(elsewhere), TaskWorkspaceFilter.All));
        Assert.False(InboxTabs.KeepsPin(On(here) with { PinnedOnTop = false }, ofGroup));
    }

    // ALL HOLDS THE SNOOZED TASKS AT ITS BOTTOM (Deskbar task 6dd66a82, Petre: "let All filter include snoozed as well; at
    // the bottom, in a separate section, called snoozed"). The panel appends the Snoozed group after the nesting
    // (TasksBoard.View); this builds the groups the same way.
    InboxView InboxWithSnoozed()
    {
        var (awake, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All), pins: true);
        var listed = awake.Concat(TaskViews.Grouped(board, TaskFilter.Snoozed, TaskWorkspaceFilter.All)).ToArray();
        return InboxTabs.Split(listed, nested, board, Limited);
    }

    [Fact]
    public void A_snoozed_task_is_last_in_all_under_snoozed_and_in_no_other_tab()
    {
        var kinds = EveryKind();
        var snoozed = Note("Renew the domain");
        Change(b => b.Snooze(snoozed, clock.AddDays(3), clock));

        var inbox = InboxWithSnoozed();

        Assert.Equal((InboxSection.Snoozed, snoozed), Sections(inbox, InboxTab.All)[^1]);
        Assert.Equal(InboxTab.All, inbox.TabOf(snoozed).Value);
        new[] { InboxTab.NeedsYou, InboxTab.Claude, InboxTab.Notes }.ToList()
            .ForEach(tab => Assert.DoesNotContain(snoozed, inbox.In(tab).Select(l => l.Id)));
        // All shows it but no card counts it (Deskbar task a371fff4: "also don't include in all"), Notes (where its quadrant
        // would put it awake) included.
        Assert.True(inbox.Lines.Single(l => l.Id == snoozed).Asleep);
        Assert.Equal(inbox.Count(InboxTab.NeedsYou) + inbox.Count(InboxTab.Claude) + inbox.Count(InboxTab.Notes), inbox.Count(InboxTab.All));
        Assert.Equal(InboxMark.Snoozed, inbox.Lines.Single(l => l.Id == snoozed).Mark);
        Assert.Equal(("Snoozed", "back when the snooze ends"), InboxTabs.CaptionOf(InboxSection.Snoozed));
        Assert.Contains(kinds.Someday, inbox.In(InboxTab.Notes).Select(l => l.Id));
    }

    // NO CARD COUNTS A TASK OF A SLEEPING PROJECT (Deskbar task a371fff4, Petre: "don't include snoozed tasks or
    // projects"): the panel hands WithAsleep the tasks filed under a project asleep now, awake ones included. Their lines
    // stay, in their tabs, where they were; only the counts, the held and working numbers too, leave them out.
    [Fact]
    public void A_line_of_a_sleeping_project_is_drawn_but_counted_in_no_tab()
    {
        var kinds = EveryKind();
        var before = InboxWithSnoozed();
        var asleep = new HashSet<Guid> { kinds.Asking, kinds.Working };

        var inbox = before.WithAsleep(asleep);

        Assert.Equal(before.Lines.Select(l => (l.Id, l.Tab, l.Section)), inbox.Lines.Select(l => (l.Id, l.Tab, l.Section)));
        Assert.Contains(kinds.Asking, inbox.In(InboxTab.NeedsYou).Select(l => l.Id));
        Assert.Equal(before.Count(InboxTab.NeedsYou) - 1, inbox.Count(InboxTab.NeedsYou));
        Assert.Equal(before.Count(InboxTab.Claude) - 1, inbox.Count(InboxTab.Claude));
        Assert.Equal(before.Count(InboxTab.All) - 2, inbox.Count(InboxTab.All));
        Assert.Equal(before.Working(InboxTab.Claude) - 1, inbox.Working(InboxTab.Claude));
        Assert.Same(before, before.WithAsleep(new HashSet<Guid>()));
    }

    // UNDER THE SNOOZED FILTER THE CARDS COUNT THE MATCHES (review finding on Deskbar task a371fff4): the tabs do not apply
    // there, every line is snoozed, and skipping asleep lines made every card read 0 beside the list.
    [Fact]
    public void Without_tabs_a_snoozed_line_still_counts()
    {
        var snoozed = Note("Renew the domain");
        Change(b => b.Snooze(snoozed, clock.AddDays(3), clock));

        var inbox = InboxTabs.Split(TaskViews.Grouped(board, TaskFilter.Snoozed, TaskWorkspaceFilter.All), new HashSet<Guid>(), board, Limited, tabbed: false);

        Assert.True(inbox.Lines.Single(l => l.Id == snoozed).Asleep);
        Assert.Equal(1, inbox.Count(InboxTab.All));
    }

    // A pin does not lift a snoozed task to the top: the snooze put it away, so it waits under Snoozed with the others.
    [Fact]
    public void A_pinned_snoozed_task_stays_under_snoozed()
    {
        var snoozed = Note("Pinned, then snoozed");
        Change(b => b.PinOnTop(snoozed, true, clock));
        Change(b => b.Snooze(snoozed, clock.AddDays(1), clock));

        var line = InboxWithSnoozed().Lines.Single(l => l.Id == snoozed);

        Assert.Equal((InboxSection.Snoozed, InboxTab.All), (line.Section, line.Tab));
    }

    // Grouped by workspace, each workspace ends with its own snoozed lines (Petre: "at the bottom of each workspace, not at
    // the bottom of the inbox").
    [Fact]
    public void Grouped_by_workspace_each_workspace_ends_with_its_snoozed_lines()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var awakeFirst = Note("Awake, first");
        var asleepFirst = Note("Asleep, first");
        var awakeSecond = Note("Awake, second");
        var asleepSecond = Note("Asleep, second");
        Change(b => b.Snooze(asleepFirst, clock.AddDays(1), clock));
        Change(b => b.Snooze(asleepSecond, clock.AddDays(1), clock));
        var workspaceOf = new Dictionary<Guid, Guid> { [awakeFirst] = first, [asleepFirst] = first, [awakeSecond] = second, [asleepSecond] = second };

        var arranged = InboxWorkspaceGroups.Arrange(InboxWithSnoozed().Lines, id => Maybe.From(workspaceOf[id]), [first, second]);

        Assert.Equal([(awakeFirst, InboxSection.Someday, first), (asleepFirst, InboxSection.Snoozed, first),
            (awakeSecond, InboxSection.Someday, second), (asleepSecond, InboxSection.Snoozed, second)],
            arranged.Select(l => (l.Id, l.Section, l.Group!.Value.Value)));
    }

    // The Recent tab leaves a snoozed task out: put away is not recent work.
    [Fact]
    public void Recent_leaves_the_snoozed_lines_out()
    {
        var snoozed = Note("Added and snoozed");
        Change(b => b.Snooze(snoozed, clock.AddDays(1), clock));

        var recent = InboxRecent.With(InboxWithSnoozed(), id => board.Tasks.TryFirst(t => t.Id == id), _ => [], clock, TimeZoneInfo.Utc);

        Assert.DoesNotContain(snoozed, recent.Recent.Select(l => l.Id));
    }

    // A SNOOZED TASK WITH OTHERS LEAVES THE TOP (Deskbar task a5dbeef0, Petre on a task waiting on a colleague: "should be
    // out of my view, until [they respond] but easily searchable in its own project"). Its pin came from the thread with
    // someone and only lifts it while they wait on him; asleep it waits on them, so the panel's keep (KeptPinned, which asks
    // InboxTabs.KeepsPinAsleep) lets it go to All's Snoozed section, while a plain pinned task keeps 074a1efc's rule.
    [Fact]
    public void A_snoozed_task_with_others_waits_under_snoozed_while_a_plain_pinned_one_stays_on_top()
    {
        var withOthers = Note("WEB-367 re-review, waits on a colleague");
        var mine = Note("Pinned, then snoozed");
        Change(b => b.AddIssue(withOthers, new IssueLink("octo-org", "stock", 749), IssueSide.Picked, clock));
        Change(b => b.PinOnTop(withOthers, true, clock));
        Change(b => b.PinOnTop(mine, true, clock));
        Change(b => b.Snooze(withOthers, clock.AddDays(1), clock));
        Change(b => b.Snooze(mine, clock.AddDays(1), clock));
        // What TasksBoard.View does: keep the pinned tasks KeepsPinAsleep allows, then append the snoozed ones not kept.
        bool Kept(TaskItem t) => t.PinnedOnTop && InboxTabs.KeepsPinAsleep(t);
        var (awake, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, keep: Kept), pins: true);
        var snoozed = TaskViews.Grouped(board, TaskFilter.Snoozed, TaskWorkspaceFilter.All)
            .Select(g => g with { Tasks = g.Tasks.Where(t => !Kept(t)).ToArray() }).Where(g => g.Tasks.Count > 0);

        var lines = InboxTabs.Split(awake.Concat(snoozed).ToArray(), nested, board, Limited).Lines;

        Assert.Equal((InboxSection.Snoozed, InboxTab.All), lines.Where(l => l.Id == withOthers).Select(l => (l.Section, l.Tab)).Single());
        Assert.Equal((InboxSection.Pinned, InboxTab.All), lines.Where(l => l.Id == mine).Select(l => (l.Section, l.Tab)).Single());
        Assert.True(InboxTabs.KeepsPinAsleep(board.Tasks.Single(t => t.Id == mine)));
        Assert.False(InboxTabs.KeepsPinAsleep(board.Tasks.Single(t => t.Id == withOthers)));
    }

    // Its family goes out of view with it (Deskbar task a5dbeef0): with Subtasks unticked, an awake subtask of a snoozed task
    // with others folds as any snoozed parent's does (task 4c01747c), though the parent, pinned, sits in the Snoozed group.
    [Fact]
    public void An_awake_subtask_of_a_snoozed_task_with_others_folds()
    {
        var parent = Note("WEB-367 re-review, waits on a colleague");
        Change(b => b.AddIssue(parent, new IssueLink("octo-org", "stock", 749), IssueSide.Picked, clock));
        Change(b => b.PinOnTop(parent, true, clock));
        Change(b => b.Snooze(parent, clock.AddDays(1), clock));
        var child = Note("db-scripts: default questions");
        Change(b => b.SetParent(child, parent, clock));
        bool Kept(TaskItem t) => t.PinnedOnTop && InboxTabs.KeepsPinAsleep(t);
        var (awake, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, keep: Kept), pins: true);
        var listed = awake.Concat(TaskViews.Grouped(board, TaskFilter.Snoozed, TaskWorkspaceFilter.All)).ToArray();
        Assert.Contains(child, listed.SelectMany(g => g.Tasks).Select(t => t.Id));

        var folded = TaskViews.FoldSubtasks(listed, nested, snoozedFamily: TaskViews.UnderSnoozedParent(board, TaskWorkspaceFilter.All, TaskAssigneeFilter.All), pins: true);

        Assert.DoesNotContain(child, folded.SelectMany(g => g.Tasks).Select(t => t.Id));
        Assert.Contains(parent, folded.SelectMany(g => g.Tasks).Select(t => t.Id));
    }

    // A PINNED TASK STAYS ON TOP WHILE SNOOZED (Deskbar task 074a1efc): the panel's keep takes in a snoozed pinned task, so
    // it keeps its line in the Pinned section with the moon mark, counted under All alone; a snoozed task that is not pinned stays out of view.
    [Fact]
    public void A_kept_snoozed_pinned_task_stays_in_the_pinned_section()
    {
        var pinned = Note("Pinned, then snoozed");
        var other = Note("Snoozed, not pinned");
        Change(b => b.PinOnTop(pinned, true, clock));
        Change(b => b.Snooze(pinned, clock.AddDays(1), clock));
        Change(b => b.Snooze(other, clock.AddDays(1), clock));
        var (listed, nested) = TaskViews.UnderParents(
            TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, keep: t => t.PinnedOnTop), pins: true);

        var lines = InboxTabs.Split(listed, nested, board, Limited).Lines;

        // Its tab is All alone, so it adds to no other tab's count.
        Assert.Equal([(pinned, InboxSection.Pinned, InboxMark.Snoozed, InboxTab.All)], lines.Select(l => (l.Id, l.Section, l.Mark, l.Tab)).ToArray());
        Assert.DoesNotContain(pinned, Listed());
    }
}
