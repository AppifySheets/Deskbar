using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Pinned tasks (task be98c892, "add pinned tasks, which will always show at the top of the inbox"): the board's rule
// (TaskBoard.PinOnTop), where the Inbox draws a pinned line (InboxTabs.Split, the Pinned section on every tab) and the
// file (JsonTaskStore's `pinnedOnTop`). The pipe's `task pin` and `task unpin` are in RemoteControlTaskTests.
public sealed class PinnedOnTopTests : IDisposable
{
    DateTimeOffset clock = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    static readonly Maybe<Guid> Free = Maybe<Guid>.None;
    TaskBoard board = TaskBoard.Empty;
    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-pinned-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    Guid Note(string title)
    {
        var id = Guid.NewGuid();
        board = board.AddNote(title, Free, clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    Guid Claudes(string title, string session)
    {
        var id = Guid.NewGuid();
        board = board.Create(title, Free, new TaskSession(session, @"C:\repos\Example", clock, Maybe<DateTimeOffset>.None), clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    void Change(Func<TaskBoard, Result<TaskBoard>> change)
    {
        board = change(board).Value;
        clock = clock.AddMinutes(1);
    }

    TaskItem Task(Guid id) => board.Tasks.Single(t => t.Id == id);

    // As TasksBoard.View hands the Inbox over: the pins apply while the tabs do, and each task's group before the nesting
    // goes along for the tab a line under a pinned parent counts in (task c3cceeb0).
    InboxView Inbox(TaskFilter filter = TaskFilter.Open, bool tabbed = true)
    {
        var grouped = TaskViews.Grouped(board, filter, TaskWorkspaceFilter.All);
        var ownKinds = grouped.SelectMany(g => g.Tasks.Select(t => (t.Id, g.Kind))).ToDictionary(x => x.Id, x => x.Kind);
        var (listed, nested) = TaskViews.UnderParents(grouped, pins: tabbed);
        return InboxTabs.Split(listed, nested, board, _ => false, tabbed: tabbed, ownKinds: ownKinds);
    }

    // --- the board -------------------------------------------------------------------------------------------------------

    [Fact]
    public void Pinning_marks_the_task_and_changes_nothing_else()
    {
        var id = Note("Weekly plan");
        var before = Task(id);

        Change(b => b.PinOnTop(id, true, clock));

        var after = Task(id);
        Assert.True(after.PinnedOnTop);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.Rank, after.Rank);
        Assert.Equal(before.Raised, after.Raised);
        // Not progress: a stall ask standing on the task stays, and the line's time stays (review finding).
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal((before.Important, before.Urgent), (after.Important, after.Urgent));
    }

    [Fact]
    public void Pinning_twice_or_unpinning_an_unpinned_task_returns_the_same_board()
    {
        var id = Note("Weekly plan");
        Assert.Same(board, board.PinOnTop(id, false, clock).Value);
        Change(b => b.PinOnTop(id, true, clock));
        Assert.Same(board, board.PinOnTop(id, true, clock).Value);
    }

    [Fact]
    public void A_closed_task_cannot_be_pinned_but_a_pin_left_on_one_comes_off()
    {
        var closed = Note("Old");
        Change(b => b.Close(closed, clock));
        Assert.True(board.PinOnTop(closed, true, clock).IsFailure);

        var pinned = Note("Pinned, then closed");
        Change(b => b.PinOnTop(pinned, true, clock));
        Change(b => b.Close(pinned, clock));
        Change(b => b.PinOnTop(pinned, false, clock));
        Assert.False(Task(pinned).PinnedOnTop);
    }

    [Fact]
    public void An_unknown_task_is_refused()
    {
        Assert.True(board.PinOnTop(Guid.NewGuid(), true, clock).IsFailure);
    }

    // --- the Inbox -------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_pinned_line_is_on_top_of_every_tab_and_counted_only_in_its_own()
    {
        var asking = Claudes("Docked bar jumps", "s1");
        Change(b => b.Ask(asking, "Does the bar stay?", clock));
        var note = Note("Try a new font");
        var pinned = Note("Weekly plan");
        Change(b => b.PinOnTop(pinned, true, clock));

        var view = Inbox();

        // Every tab but Recent (Deskbar task 21476d41), which shows no Pinned section: its top line is the task just added.
        Assert.All(Enum.GetValues<InboxTab>().Where(tab => tab != InboxTab.Recent), tab =>
        {
            var first = view.In(tab)[0];
            Assert.Equal(pinned, first.Id);
            Assert.Equal(InboxSection.Pinned, first.Section);
        });
        // Its own tab is the one its state gives it: a note's, Notes.
        var line = view.Lines.Single(l => l.Id == pinned);
        Assert.Equal(InboxTab.Notes, line.Tab);
        Assert.Equal(InboxMark.Note, line.Mark);
        // Needs you holds the pinned note on top, but counts only its own question.
        Assert.Equal([pinned, asking], view.In(InboxTab.NeedsYou).Select(l => l.Id));
        Assert.Equal(1, view.Count(InboxTab.NeedsYou));
        Assert.Equal(2, view.Count(InboxTab.Notes));
        Assert.Equal(3, view.Count(InboxTab.All));
        // In Notes it is drawn once, on top, not again in its quadrant.
        Assert.Equal([pinned, note], view.In(InboxTab.Notes).Select(l => l.Id));
    }

    // Deskbar task f196b3b9 ("where there are other people or their deskbars involved, i want those tasks different
    // colored, and pinned at the top"): the first thread with someone at its other end (picked, filed, asked) pins an open
    // task, which the Inbox draws in the With others section above the user's own pins, on every tab but Recent; it
    // still counts in the tab its own state gives it, and unpinned it goes back there and stays unpinned.
    [Fact]
    public void A_task_with_others_is_pinned_above_the_pins_and_unpinned_goes_back_to_its_own_section()
    {
        var mine = Note("Weekly plan");
        Change(b => b.PinOnTop(mine, true, clock));
        var asked = Claudes("tools issue #4 Add the car's number", "s1");
        Change(b => b.AddIssue(asked, new IssueLink("octo-org", "briefs", 4), IssueSide.Picked, clock));
        Change(b => b.Ask(asked, "Which field?", clock));
        Assert.True(Task(asked).PinnedOnTop);
        var filed = Note("Asked a colleague for the key");
        Change(b => b.AddIssue(filed, new IssueLink("octo-org", "briefs", 5), IssueSide.Filed, clock));
        Assert.True(Task(filed).WithOthers);
        Assert.True(Task(filed).PinnedOnTop);
        // The task's own pull request and its briefing thread are this side's own: no others, no pin.
        var own = Note("Own work");
        Change(b => b.AddIssue(own, new IssueLink("octo-org", "briefs", 6, IssueKind.PullRequest), IssueSide.Author, clock));
        Change(b => b.AddIssue(own, new IssueLink("octo-org", "tasks", 7), IssueSide.Briefing, clock));
        Assert.False(Task(own).WithOthers);
        Assert.False(Task(own).PinnedOnTop);

        var view = Inbox();

        Assert.All(Enum.GetValues<InboxTab>().Where(tab => tab != InboxTab.Recent), tab =>
            Assert.Equal(InboxSection.WithOthers, view.In(tab)[0].Section));
        var line = view.Lines.Single(l => l.Id == asked);
        Assert.Equal((InboxSection.WithOthers, InboxTab.NeedsYou, InboxMark.Asks), (line.Section, line.Tab, line.Mark));
        Assert.Equal(InboxSection.Pinned, view.Lines.Single(l => l.Id == mine).Section);
        // Pinned with others but waiting on nobody (Deskbar task d696b5fd): it sits where its state puts it, a note among
        // the notes, and comes up only while it waits on the user.
        Assert.Equal(InboxSection.Someday, view.Lines.Single(l => l.Id == filed).Section);

        Change(b => b.PinOnTop(asked, false, clock));
        // A later thread with others does not pin it again: the user's unpin holds.
        Change(b => b.AddIssue(asked, new IssueLink("octo-org", "briefs", 8), IssueSide.Filed, clock));
        Assert.False(Task(asked).PinnedOnTop);
        Assert.Equal(InboxSection.Questions, Inbox().Lines.Single(l => l.Id == asked).Section);
    }

    // Deskbar task 8592d581 ("why with others?"): a session that fixed a problem report comments on the report's issue in
    // the private AppifySheets/Deskbar-reports repo, and the hook puts that issue on its task as Asked. Nobody waits
    // there, so the thread neither pins the task nor counts it as with others, and finished it is a plain finished line.
    [Fact]
    public void A_problem_report_thread_is_not_with_others_and_pins_nothing()
    {
        var fix = Claudes("Rebase nudge on a blocked pull request", "s1");
        Change(b => b.AddIssue(fix, new IssueLink("appifysheets", "deskbar-reports", 150), IssueSide.Asked, clock));
        Assert.False(Task(fix).WithOthers);
        Assert.False(Task(fix).PinnedOnTop);
        Assert.Empty(TaskBoard.OpenThreadsWithOthers(Task(fix)));
        // A colleague's thread in any other repository of the same owner still is.
        Change(b => b.AddIssue(fix, new IssueLink("AppifySheets", "Deskbar", 151), IssueSide.Asked, clock));
        Assert.True(Task(fix).WithOthers);
        Assert.True(Task(fix).PinnedOnTop);
    }

    // Deskbar task 67e79615 ("is this waiting on others?"): a session consulting another of the user's own tasks comments on
    // that task's briefing issue, and the hook puts it on its task as Asked. Only the user's own task is at the far end, so
    // the thread neither pins the task nor counts it as with others. Either order: the briefing first, as in the report, or
    // the asked thread first and the briefing issue opened after it.
    [Fact]
    public void Another_tasks_briefing_issue_is_not_with_others_and_pins_nothing()
    {
        var store = Claudes("Store apps", "s1");
        var signIn = Claudes("Offer more ways to sign in", "s2");
        var issue = new IssueLink("AppifySheets", "personalized-health", 1833);
        Change(b => b.AddIssue(store, issue, IssueSide.Briefing, clock));
        Change(b => b.AddIssue(signIn, issue, IssueSide.Asked, clock));
        Assert.False(Task(signIn).WithOthers);
        Assert.False(Task(signIn).PinnedOnTop);
        Assert.Empty(TaskBoard.OpenThreadsWithOthers(Task(signIn)));
        // The store task's own briefing is untouched, and a colleague's thread still counts.
        Assert.False(Task(store).Issues.Single().OwnTask);
        Change(b => b.AddIssue(signIn, new IssueLink("AppifySheets", "personalized-health", 1900), IssueSide.Asked, clock));
        Assert.True(Task(signIn).WithOthers);

        var later = Claudes("Merge two accounts", "s3");
        var laterIssue = new IssueLink("AppifySheets", "personalized-health", 1950);
        Change(b => b.AddIssue(later, laterIssue, IssueSide.Asked, clock));
        Assert.True(Task(later).WithOthers);
        Change(b => b.AddIssue(store, laterIssue, IssueSide.Briefing, clock));
        Assert.False(Task(later).WithOthers);
        // Its pin came with the thread and stays: a stored pin cannot tell the thread's from the user's own.
        Assert.True(Task(later).PinnedOnTop);
    }

    // The same reading on load, for a thread stored before TaskIssue.OwnTask existed, and the mark survives a round trip.
    [Fact]
    public void A_stored_thread_on_another_tasks_briefing_reads_as_own_on_load()
    {
        var store = Claudes("Store apps", "s1");
        var signIn = Claudes("Offer more ways to sign in", "s2");
        var issue = new IssueLink("AppifySheets", "personalized-health", 1833);
        Change(b => b.AddIssue(store, issue, IssueSide.Briefing, clock));
        Change(b => b.AddIssue(signIn, issue, IssueSide.Asked, clock));
        var unmarked = board.Tasks.Select(t => t with { Issues = t.Issues.Select(i => i with { OwnTask = false }).ToArray() });

        var loaded = JsonTaskStore.Loaded(unmarked);

        Assert.False(loaded.Tasks.Single(t => t.Id == signIn).WithOthers);
        var row = JsonTaskStore.TaskOfRow(JsonTaskStore.RowOf(loaded.Tasks.Single(t => t.Id == signIn)));
        Assert.True(row.Issues.Single().OwnTask);
    }

    [Fact]
    public void A_pinned_task_that_asks_keeps_its_mark_and_counts_under_Needs_you()
    {
        var asking = Claudes("Docked bar jumps", "s1");
        Change(b => b.Ask(asking, "Does the bar stay?", clock));
        Change(b => b.PinOnTop(asking, true, clock));

        var view = Inbox();

        var line = view.Lines.Single();
        Assert.Equal(InboxSection.Pinned, line.Section);
        Assert.Equal(InboxTab.NeedsYou, line.Tab);
        Assert.Equal(InboxMark.Asks, line.Mark);
        Assert.Equal(1, view.Count(InboxTab.NeedsYou));
        Assert.Equal(0, view.Count(InboxTab.Notes));
        Assert.Equal([asking], view.In(InboxTab.Notes).Select(l => l.Id));
    }

    [Fact]
    public void A_pinned_parent_brings_its_subtasks_with_it()
    {
        var parent = Note("Launch");
        var child = Note("Write the notes");
        Change(b => b.SetParent(child, parent, clock));
        Change(b => b.PinOnTop(parent, true, clock));

        var view = Inbox();

        Assert.Equal([(parent, InboxSection.Pinned), (child, InboxSection.Pinned)],
            view.In(InboxTab.Claude).Select(l => (l.Id, l.Section)));
        Assert.True(view.Lines.Single(l => l.Id == child).Nested);
    }

    // Task c3cceeb0: a subtask Claude is working on comes up from the Claude block to sit under its pinned parent, on
    // every tab, and still counts in the Claude tab, the one its own state gives it, not in its parent's Notes.
    [Fact]
    public void A_pinned_parent_takes_a_working_subtask_which_counts_in_its_own_tab()
    {
        var parent = Note("Launch");
        var working = Claudes("Write the notes", "s1");
        Change(b => b.SetParent(working, parent, clock));
        Change(b => b.PinOnTop(parent, true, clock));

        var view = Inbox();

        Assert.All(Enum.GetValues<InboxTab>().Where(tab => tab != InboxTab.Recent), tab =>
            Assert.Equal([(parent, InboxSection.Pinned), (working, InboxSection.Pinned)], view.In(tab).Take(2).Select(l => (l.Id, l.Section))));
        var line = view.Lines.Single(l => l.Id == working);
        Assert.True(line.Nested);
        Assert.Equal(InboxTab.Claude, line.Tab);
        Assert.Equal(1, view.Count(InboxTab.Claude));
        Assert.Equal(1, view.Count(InboxTab.Notes));
        // Drawn once: under its parent, not again in the Claude tab's own sections.
        Assert.Single(view.In(InboxTab.Claude), l => l.Id == working);
    }

    // Without the tabs (a search, Closed, Snoozed) there is no Pinned section, and so no pin to gather the family: the
    // working subtask stays in the Claude block as in the List.
    [Fact]
    public void Without_the_tabs_a_pinned_parent_leaves_a_working_subtask_where_it_was()
    {
        var parent = Note("Launch");
        var working = Claudes("Write the notes", "s1");
        Change(b => b.SetParent(working, parent, clock));
        Change(b => b.PinOnTop(parent, true, clock));

        Assert.False(Inbox(tabbed: false).Lines.Single(l => l.Id == working).Nested);
    }

    [Fact]
    public void Several_pinned_lines_keep_the_lists_order()
    {
        var first = Note("First");
        var second = Note("Second");
        Change(b => b.PinOnTop(second, true, clock));
        Change(b => b.PinOnTop(first, true, clock));
        var listed = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All)).Groups
            .SelectMany(g => g.Tasks).Select(t => t.Id).ToArray();

        Assert.Equal(listed, Inbox().In(InboxTab.NeedsYou).Select(l => l.Id));
    }

    [Fact]
    public void Without_the_tabs_a_pin_changes_nothing()
    {
        var plain = Note("Plain");
        var pinned = Note("Weekly plan");
        Change(b => b.PinOnTop(pinned, true, clock));

        var view = Inbox(tabbed: false);

        Assert.All(view.Lines, l => Assert.Equal(InboxSection.Matches, l.Section));
        Assert.Equal(2, view.Lines.Count);
        Assert.Contains(view.Lines, l => l.Id == plain);
    }

    [Fact]
    public void A_snoozed_pinned_task_stays_hidden()
    {
        var pinned = Note("Weekly plan");
        Change(b => b.PinOnTop(pinned, true, clock));
        Change(b => b.Snooze(pinned, clock.AddHours(1), clock));

        Assert.Empty(Inbox().Lines);
    }

    [Fact]
    public void The_pinned_section_has_its_caption()
    {
        Assert.Equal(("Pinned", "kept on top"), InboxTabs.CaptionOf(InboxSection.Pinned));
    }

    // --- the service and the file ----------------------------------------------------------------------------------------

    [Fact]
    public void The_pin_survives_a_save_and_a_task_never_pinned_is_written_without_the_field()
    {
        var store = new JsonTaskStore(dir);
        var service = new TaskService(store, () => clock);
        var pinned = service.AddNote("Weekly plan", Free).Value.Id;
        service.AddNote("Plain", Free);

        Assert.True(service.PinOnTop(pinned, true).IsSuccess);

        var loaded = store.Load().Value.Tasks;
        Assert.True(loaded.Single(t => t.Id == pinned).PinnedOnTop);
        Assert.False(loaded.Single(t => t.Id != pinned).PinnedOnTop);
        Assert.Equal(1, CountOf(File.ReadAllText(Path.Combine(dir, "tasks.json")), "pinnedOnTop"));

        Assert.True(service.PinOnTop(pinned, false).IsSuccess);
        Assert.False(store.Load().Value.Tasks.Single(t => t.Id == pinned).PinnedOnTop);
        Assert.DoesNotContain("pinnedOnTop", File.ReadAllText(Path.Combine(dir, "tasks.json")));
    }

    [Fact]
    public void A_wrong_typed_pin_reads_as_not_pinned_and_does_not_fail_the_file()
    {
        Directory.CreateDirectory(dir);
        var id = Guid.NewGuid();
        File.WriteAllText(Path.Combine(dir, "tasks.json"),
            $$"""{"version":2,"tasks":[{"id":"{{id}}","title":"t","status":"Backlog","created":"2026-11-25T10:00:00Z","updatedAt":"2026-11-25T10:00:00Z","pinnedOnTop":"yes"}]}""");

        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess);
        Assert.False(loaded.Value.Tasks.Single().PinnedOnTop);
    }

    static int CountOf(string text, string word) => text.Split(word).Length - 1;
}
