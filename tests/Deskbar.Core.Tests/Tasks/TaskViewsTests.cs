using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The tasks window's grouping and filters, pure (TaskViews; docs/superpowers/specs/2026-11-22-tasks-board-design.md,
// "The window"). The window itself is tested in Deskbar.Windows.Tests (TasksBoardTests); these pin the rules it draws.
public class TaskViewsTests
{
    DateTimeOffset clock = new(2026, 11, 22, 10, 0, 0, TimeSpan.Zero);
    static readonly Guid ws = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid other = Guid.Parse("22222222-2222-2222-2222-222222222222");
    static readonly Maybe<Guid> Free = Maybe<Guid>.None;

    TaskBoard board = TaskBoard.Empty;

    Guid Note(string title, Maybe<Guid> workspace)
    {
        var id = Guid.NewGuid();
        board = board.AddNote(title, workspace, clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    Guid Claudes(string title, Maybe<Guid> workspace, string session = "s1")
    {
        var id = Guid.NewGuid();
        board = board.Create(title, workspace, Session(session), clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    TaskSession Session(string id) => new(id, @"C:\repos\TaskSpaces", clock, Maybe<DateTimeOffset>.None);

    void Change(Func<TaskBoard, Result<TaskBoard>> change)
    {
        board = change(board).Value;
        clock = clock.AddMinutes(1);
    }

    string Title(Guid id) => board.Tasks.Single(t => t.Id == id).Title;

    // Each group as "Kind: title, title", so two lists of groups compare by value. Task 12: the open view is Waiting on
    // you, then Covey's quadrants I to IV (TaskGroupKind), as the bar.
    IReadOnlyList<string> Shown(TaskFilter filter, TaskWorkspaceFilter where) =>
        TaskViews.Grouped(board, filter, where).Select(g => $"{g.Kind}: {string.Join(", ", g.Tasks.Select(t => t.Title))}").ToList();

    // "Current workspace" (task ed1a01fc) names no workspace of its own: it resolves to the workspace in front each time,
    // to none on a desktop with no name, and every other filter resolves to itself.
    [Fact]
    public void The_current_workspace_filter_resolves_to_the_workspace_in_front()
    {
        Note("here", ws);
        Note("there", other);
        Note("nowhere", Free);

        Assert.Equal(["IV: here"], Shown(TaskFilter.Open, TaskWorkspaceFilter.Current.Resolved(ws)));
        Assert.Equal(["IV: there"], Shown(TaskFilter.Open, TaskWorkspaceFilter.Current.Resolved(other)));
        Assert.Equal(["IV: nowhere"], Shown(TaskFilter.Open, TaskWorkspaceFilter.Current.Resolved(Free)));
        Assert.Equal(TaskWorkspaceFilter.On(other), TaskWorkspaceFilter.On(other).Resolved(ws));
        Assert.Equal(TaskWorkspaceFilter.All, TaskWorkspaceFilter.All.Resolved(ws));
        Assert.True(TaskWorkspaceFilter.Current.FollowsCurrent);
        Assert.False(TaskWorkspaceFilter.Current.Resolved(ws).FollowsCurrent);
        Assert.NotEqual(TaskWorkspaceFilter.On(Free), TaskWorkspaceFilter.Current);
    }

    // The Inbox's group button (task 6f96cb6e) resolves to every workspace of the group of the one in front, keeping that
    // workspace for the add box; with no group (a workspace on its own, an unnamed desktop) it shows what Current would.
    [Fact]
    public void The_current_group_filter_resolves_to_the_workspaces_of_the_group_in_front()
    {
        var third = Guid.NewGuid();
        var group = Guid.NewGuid();
        Note("here", ws);
        Note("there", other);
        Note("elsewhere", third);
        Note("nowhere", Free);

        var resolved = TaskWorkspaceFilter.CurrentGroup.Resolved(ws, group, [ws, other]);
        // Both notes of the group, in whatever order quadrant IV keeps them (a new note goes on top).
        Assert.Equal(["here", "there"], TaskViews.Grouped(board, TaskFilter.Open, resolved).SelectMany(g => g.Tasks).Select(t => t.Title).Order());
        Assert.Equal(Maybe.From(ws), resolved.Workspace);
        Assert.Equal(Maybe.From(group), resolved.Group);
        Assert.Equal(["IV: elsewhere"], Shown(TaskFilter.Open, TaskWorkspaceFilter.CurrentGroup.Resolved(third, Free, [])));
        Assert.Equal(["IV: nowhere"], Shown(TaskFilter.Open, TaskWorkspaceFilter.CurrentGroup.Resolved(Free, Free, [])));
        // The overload without a group reads it as Current, and the other filters ignore the group they are given.
        Assert.Equal(["IV: here"], Shown(TaskFilter.Open, TaskWorkspaceFilter.CurrentGroup.Resolved(ws)));
        Assert.Equal(["IV: here"], Shown(TaskFilter.Open, TaskWorkspaceFilter.Current.Resolved(ws, group, [ws, other])));
        Assert.Equal(TaskWorkspaceFilter.All, TaskWorkspaceFilter.All.Resolved(ws, group, [ws, other]));
        Assert.True(TaskWorkspaceFilter.CurrentGroup.Follows);
        // A resolved group prints apart from the same workspace on its own, which the panel's line hold compares.
        Assert.NotEqual($"{TaskWorkspaceFilter.On(ws)}", $"{resolved}");
    }

    // Deskbar task 5fcddb3a: a task being sorted out has no workspace because Claude is still finding it one, so a
    // workspace or group filter must not hide it. Once it is filed, or the sort-out is over, the filter counts again.
    [Fact]
    public void A_task_being_sorted_out_shows_under_every_workspace_until_it_is_filed()
    {
        var group = Guid.NewGuid();
        var plain = new TaskItem(Guid.NewGuid(), "A task", Free, TaskStatus.Backlog, "", Maybe<string>.None, clock, clock, clock, [], []);
        var sorting = plain with { SortingOut = true };
        TaskWorkspaceFilter[] narrowed = [TaskWorkspaceFilter.On(ws), TaskWorkspaceFilter.CurrentGroup.Resolved(ws, group, [ws, other])];

        Assert.All(narrowed, f => Assert.True(f.Admits(sorting)));
        Assert.All(narrowed, f => Assert.False(f.Admits(plain)));
        // Filed elsewhere, flag or no flag: its workspace decides.
        Assert.All(narrowed, f => Assert.False(f.Admits(sorting with { WorkspaceId = Guid.NewGuid() })));
        // Closed with the flag still on (Close keeps it): it is not in every workspace's Closed list.
        Assert.All(narrowed, f => Assert.False(f.Admits(sorting with { Status = TaskStatus.Closed })));
        Assert.True(TaskWorkspaceFilter.On(Free).Admits(sorting));
    }

    // Task 93fa0b9b: the task Claude is at work on (a live session, in progress) sits in the Claude working block right
    // after Waiting on you; the Done one keeps its quadrant place.
    [Fact]
    public void The_open_view_is_waiting_then_done_then_claude_working_then_the_quadrants()
    {
        var note = Note("Dishwasher tablets", Free);
        var working = Claudes("DurableFile move guard", ws, "s1");
        var asking = Claudes("Tasks redesign", ws, "s2");
        var done = Claudes("Store screenshots", ws, "s3");
        var closed = Note("Old errand", Free);
        Change(b => b.Ask(asking, "OK to restart?", clock));
        Change(b => b.MarkDone(done, clock));
        Change(b => b.Close(closed, clock));

        Assert.Equal(
            [
                $"WaitingOnYou: {Title(asking)}, {Title(done)}",
                $"ClaudeWorking: {Title(working)}",
                $"IV: {Title(note)}",
            ],
            Shown(TaskFilter.Open, TaskWorkspaceFilter.All));
        // A status filter narrows the pinned block as it narrows a quadrant.
        Assert.Equal([$"WaitingOnYou: {Title(asking)}"], Shown(TaskFilter.WaitingOnYou, TaskWorkspaceFilter.All));
        Assert.Equal([$"WaitingOnYou: {Title(done)}"], Shown(TaskFilter.Done, TaskWorkspaceFilter.All));
        Assert.Equal([$"ClaudeWorking: {Title(working)}"], Shown(TaskFilter.InProgress, TaskWorkspaceFilter.All));
    }

    // Task 12 (Ruling 28): each quadrant is a group of its own, in Covey's order, captioned in his words; a status filter
    // keeps the quadrants, showing only that status in each.
    [Fact]
    public void The_quadrants_are_groups_of_their_own_and_a_status_filter_keeps_them()
    {
        var a = Note("a", Free);
        var b = Note("b", Free);
        var c = Note("c", Free);
        var d = Claudes("d", ws);
        Change(x => x.SetFlag(a, TaskFlag.Important, true, clock));
        Change(x => x.SetFlag(b, TaskFlag.Urgent, true, clock));
        Change(x => x.SetFlag(c, TaskFlag.Important, true, clock));
        Change(x => x.SetFlag(c, TaskFlag.Urgent, true, clock));

        // d has a live session, so it is in the Claude working block (task 93fa0b9b), which a status filter keeps too.
        Assert.Equal(["ClaudeWorking: d", "I: c", "II: a", "III: b"], Shown(TaskFilter.Open, TaskWorkspaceFilter.All));
        Assert.Equal(["I: c", "II: a", "III: b"], Shown(TaskFilter.Backlog, TaskWorkspaceFilter.All));
        Assert.Equal(["ClaudeWorking: d"], Shown(TaskFilter.InProgress, TaskWorkspaceFilter.All));
        Assert.Equal("I  Urgent and important", TaskViews.GroupName(TaskGroupKind.I));
        Assert.Equal("II  Important, not urgent", TaskViews.GroupName(TaskGroupKind.II));
        Assert.Equal("III  Urgent, not important", TaskViews.GroupName(TaskGroupKind.III));
        Assert.Equal("IV  Not urgent, not important", TaskViews.GroupName(TaskGroupKind.IV));
        Assert.Equal("Waiting on you", TaskViews.GroupName(TaskGroupKind.WaitingOnYou));
        Assert.Equal(Quadrant.II, TaskViews.QuadrantOf(TaskGroupKind.II).Value);
        Assert.True(TaskViews.QuadrantOf(TaskGroupKind.Closed).HasNoValue);
    }

    // The Matrix (Ruling 28): four cells, I to IV, always, each its quadrant's open tasks in their order, with the tasks
    // waiting on Petre on top of their own quadrant's cell (pinned, as everywhere).
    [Fact]
    public void The_matrix_has_four_cells_with_waiting_tasks_on_top_of_their_own()
    {
        var a = Note("a", Free);
        var b = Note("b", Free);
        var w = Note("w", Free);
        Note("closed", Free);
        Change(x => x.SetFlag(a, TaskFlag.Important, true, clock));
        Change(x => x.SetFlag(w, TaskFlag.Important, true, clock));
        var d = Note("d", Free);
        Change(x => x.SetStatus(w, TaskStatus.WaitingOnYou, clock));
        Change(x => x.SetStatus(d, TaskStatus.Done, clock));
        Change(x => x.Close(board.Tasks.Single(t => t.Title == "closed").Id, clock));

        var cells = TaskViews.Matrix(board, TaskFilter.Open, TaskWorkspaceFilter.All);

        // A Done task is pinned too (task eefb986a): on top of its own cell, under the questions.
        Assert.Equal([Quadrant.I, Quadrant.II, Quadrant.III, Quadrant.IV], cells.Select(c => c.Quadrant));
        Assert.Equal([[], ["w", "a"], [], ["d", "b"]], cells.Select(c => c.Tasks.Select(t => t.Title).ToArray()));
        Assert.Equal([[], ["a"], [], ["b"]], TaskViews.Matrix(board, TaskFilter.Backlog, TaskWorkspaceFilter.All).Select(c => c.Tasks.Select(t => t.Title).ToArray()));
        Assert.All(TaskViews.Matrix(board, TaskFilter.Closed, TaskWorkspaceFilter.All), c => Assert.Empty(c.Tasks));
    }

    [Fact]
    public void A_group_lists_its_tasks_newest_raised_first()
    {
        Note("first", Free);
        Note("second", Free);
        Note("third", Free);

        Assert.Equal(["IV: third, second, first"], Shown(TaskFilter.Open, TaskWorkspaceFilter.All));
    }

    [Fact]
    public void Closed_tasks_show_only_under_their_filter_the_latest_closed_first()
    {
        var a = Note("a", Free);
        var b = Note("b", Free);
        Note("open", Free);
        Change(x => x.Close(b, clock));
        Change(x => x.Close(a, clock));

        Assert.Equal(["IV: open"], Shown(TaskFilter.Open, TaskWorkspaceFilter.All));
        Assert.Equal(["Closed: a, b"], Shown(TaskFilter.Closed, TaskWorkspaceFilter.All));
    }

    // Deskbar task 43592bc5 ("give me a filter, that will give me closed tasks alongside the open ones"): every task once,
    // the open ones first and a snoozed one included, under the workspace filter like any other status, and counted so.
    [Fact]
    public void Open_and_closed_lists_every_task_the_closed_ones_last()
    {
        var closed = Note("closed", ws);
        Note("open", ws);
        var asleep = Note("asleep", ws);
        Note("elsewhere", other);
        Change(b => b.Close(closed, clock));
        Change(b => b.Snooze(asleep, clock.AddDays(1), clock));

        Assert.Equal(["IV: open", "Snoozed: asleep", "Closed: closed"], Shown(TaskFilter.OpenAndClosed, TaskWorkspaceFilter.On(ws)));
        Assert.Equal(3, TaskViews.Count(board, TaskFilter.OpenAndClosed, TaskWorkspaceFilter.On(ws)));
        Assert.All(board.Tasks, t => Assert.True(TaskViews.Lists(TaskFilter.OpenAndClosed, t)));
    }

    [Fact]
    public void Beside_open_tasks_only_the_latest_closed_are_kept_and_all_are_counted()
    {
        Note("open", Free);
        new[] { "first", "second", "third" }.ToList().ForEach(title =>
        {
            var id = Note(title, Free);
            clock = clock.AddMinutes(1);
            Change(b => b.Close(id, clock));
        });

        var (groups, closed) = TaskViews.LatestClosed(TaskViews.Grouped(board, TaskFilter.OpenAndClosed, TaskWorkspaceFilter.All), most: 2);

        Assert.Equal(3, closed);
        Assert.Equal(["open", "third", "second"], groups.SelectMany(g => g.Tasks).Select(t => t.Title));
    }

    [Fact]
    public void A_status_filter_shows_that_status_alone()
    {
        Note("note", Free);
        var asking = Claudes("asking", ws);
        Change(b => b.Ask(asking, "?", clock));

        Assert.Equal(["WaitingOnYou: asking"], Shown(TaskFilter.WaitingOnYou, TaskWorkspaceFilter.All));
        Assert.Equal(["IV: note"], Shown(TaskFilter.Backlog, TaskWorkspaceFilter.All));
        Assert.Empty(Shown(TaskFilter.Done, TaskWorkspaceFilter.All));
    }

    [Fact]
    public void The_workspace_filter_takes_all_one_workspace_or_none()
    {
        Note("here", ws);
        Note("there", other);
        Note("nowhere", Free);

        Assert.Equal(["IV: nowhere, there, here"], Shown(TaskFilter.Open, TaskWorkspaceFilter.All));
        Assert.Equal(["IV: here"], Shown(TaskFilter.Open, TaskWorkspaceFilter.On(ws)));
        Assert.Equal(["IV: nowhere"], Shown(TaskFilter.Open, TaskWorkspaceFilter.On(Free)));
    }

    [Fact]
    public void Counts_follow_the_workspace_filter()
    {
        Note("here", ws);
        var asking = Claudes("asking", other);
        Change(b => b.Ask(asking, "?", clock));
        var gone = Note("gone", ws);
        Change(b => b.Close(gone, clock));

        Assert.Equal(2, TaskViews.Count(board, TaskFilter.Open, TaskWorkspaceFilter.All));
        Assert.Equal(1, TaskViews.Count(board, TaskFilter.WaitingOnYou, TaskWorkspaceFilter.All));
        Assert.Equal(1, TaskViews.Count(board, TaskFilter.Open, TaskWorkspaceFilter.On(ws)));
        Assert.Equal(1, TaskViews.Count(board, TaskFilter.Closed, TaskWorkspaceFilter.On(ws)));
        Assert.Equal(0, TaskViews.Count(board, TaskFilter.WaitingOnYou, TaskWorkspaceFilter.On(ws)));
    }

    // The session a click on a Claude task would open (spec, "Going to a session": the one waiting on Petre, else the
    // most recent). Nothing records which session asked, and while a task waits it is a live session that asked, so
    // a live session comes first, the latest joined; with none live, the latest joined.
    [Fact]
    public void The_session_to_go_to_is_the_latest_live_one_else_the_latest()
    {
        var id = Claudes("work", ws, "old");
        clock = clock.AddMinutes(5);
        Change(b => b.Join(id, Session("live"), clock));
        Assert.Equal("live", TaskViews.SessionToGoTo(board.Tasks.Single(t => t.Id == id)).Value.Id);

        // The later one ends: the older one, still live, comes first.
        board = board.SessionEnded("live", clock);
        Assert.Equal("old", TaskViews.SessionToGoTo(board.Tasks.Single(t => t.Id == id)).Value.Id);

        // Both ended: the latest joined.
        board = board.SessionEnded("old", clock.AddMinutes(1));
        Assert.Equal("live", TaskViews.SessionToGoTo(board.Tasks.Single(t => t.Id == id)).Value.Id);
    }

    // Task 6ce93d20: told which sessions the click can open, it passes over one it cannot (no process, nothing to resume)
    // for the next in the same order, so a task running in VS Code is not sent to a dead session of it. One it CAN open
    // keeps its place even when another runs (review: SessionRank's asker keeps the click), and with none it can open
    // the order above stands.
    [Fact]
    public void The_session_to_go_to_passes_over_one_the_click_cannot_open()
    {
        var id = Claudes("work", ws, "vscode");
        clock = clock.AddMinutes(5);
        Change(b => b.Join(id, Session("ended-process"), clock));
        var task = board.Tasks.Single(t => t.Id == id);
        Assert.Equal("ended-process", TaskViews.SessionToGoTo(task).Value.Id);

        Assert.Equal("vscode", TaskViews.SessionToGoTo(task, s => s.Id == "vscode").Value.Id);
        Assert.Equal("ended-process", TaskViews.SessionToGoTo(task, _ => true).Value.Id);
        Assert.Equal("ended-process", TaskViews.SessionToGoTo(task, _ => false).Value.Id);
    }

    // Task 9: the thread's session list (spec, "Task history"). Newest joined first; Working or Idle while `claude agents`
    // lists it (by its Busy); a session it does not list is Ended while its transcript is there and Expired once Claude
    // Code has deleted it.
    [Fact]
    public void The_session_list_is_newest_first_with_its_states()
    {
        var id = Claudes("work", ws, "oldest");
        Change(b => b.Join(id, Session("gone"), clock));
        Change(b => b.Join(id, Session("idle"), clock));
        Change(b => b.Join(id, Session("busy"), clock));
        var task = board.Tasks.Single(t => t.Id == id);
        IReadOnlyCollection<ClaudeAgent> listed =
        [
            new("busy", Maybe.From("busy"), @"C:\repos\TaskSpaces", true, true, ""),
            new("idle", Maybe.From("idle"), @"C:\repos\TaskSpaces", true, false, ""),
        ];

        var list = TaskViews.SessionList(task, Maybe.From(listed), s => s.Id != "gone");

        Assert.Equal(["busy:Working", "idle:Idle", "gone:Expired", "oldest:Ended"], list.Select(s => $"{s.Id}:{s.State}"));
        Assert.Equal(task.Sessions.Single(s => s.Id == "busy").Joined, list[0].Joined);
    }

    // Task 94b4a204: a session Deskbar knows to be at work (`waking`: a message being taken to it, or a turn its hooks saw
    // begin after the last list) is Working although the list does not show it yet, or shows it idle; the rest as before.
    [Fact]
    public void A_waking_session_is_working_before_the_list_shows_it()
    {
        var id = Claudes("work", ws, "asleep");
        Change(b => b.Join(id, Session("resumed"), clock));
        Change(b => b.Join(id, Session("listed"), clock));
        var task = board.Tasks.Single(t => t.Id == id);
        IReadOnlyCollection<ClaudeAgent> listed = [new("listed", Maybe.From("listed"), @"C:\repos\TaskSpaces", true, false, "")];

        var list = TaskViews.SessionList(task, Maybe.From(listed), _ => true, waking: s => s is "resumed" or "listed");

        Assert.Equal(["listed:Working", "resumed:Working", "asleep:Ended"], list.Select(s => $"{s.Id}:{s.State}"));
    }

    // A session on the paired server (Deskbar task 5602b339) is never in this PC's list, so it is Working or Idle by the
    // server's rows (`hostedBusy`) while live, and Ended, never Expired, once over: its transcript is on the server.
    [Fact]
    public void A_hosted_session_is_working_or_idle_by_the_server_rows_and_never_expired()
    {
        var server = Guid.NewGuid();
        var id = Claudes("work", ws, "local");
        Change(b => b.Join(id, Session("hosted-busy") with { Host = server }, clock));
        Change(b => b.Join(id, Session("hosted-idle") with { Host = server }, clock));
        Change(b => b.Join(id, Session("hosted-over") with { Host = server }, clock));
        board = board.SessionEnded("hosted-over", clock);
        var task = board.Tasks.Single(t => t.Id == id);
        IReadOnlyCollection<ClaudeAgent> listed = [new("local", Maybe.From("local"), @"C:\repos\TaskSpaces", true, false, "")];

        var list = TaskViews.SessionList(task, Maybe.From(listed), _ => false, hostedBusy: s => s == "hosted-busy");

        Assert.Equal(["hosted-over:Ended", "hosted-idle:Idle", "hosted-busy:Working", "local:Idle"], list.Select(s => $"{s.Id}:{s.State}"));
        Assert.Equal(server, list.Single(s => s.Id == "hosted-busy").Host.Value);
        Assert.Equal(Maybe<Guid>.None, list.Single(s => s.Id == "local").Host);
    }

    // Without a list the hooks' word stands alone: `waking` is not asked (ClaudeTaskActions passes none then anyway).
    [Fact]
    public void Without_a_list_waking_is_not_asked()
    {
        var id = Claudes("work", ws, "ended");
        board = board.SessionEnded("ended", clock);
        var task = board.Tasks.Single(t => t.Id == id);

        var list = TaskViews.SessionList(task, Maybe<IReadOnlyCollection<ClaudeAgent>>.None, _ => true, waking: _ => true);

        Assert.Equal(["ended:Ended"], list.Select(s => $"{s.Id}:{s.State}"));
    }

    // Without a list ("cannot tell": the feature is off, or `claude` could not be read) the hooks' word stands: a session
    // they call live is Idle (nothing says it works), an ended one Ended or Expired by its transcript.
    [Fact]
    public void Without_a_list_the_session_list_takes_the_hooks_word()
    {
        var id = Claudes("work", ws, "live");
        Change(b => b.Join(id, Session("ended"), clock));
        board = board.SessionEnded("ended", clock);
        var task = board.Tasks.Single(t => t.Id == id);

        var list = TaskViews.SessionList(task, Maybe<IReadOnlyCollection<ClaudeAgent>>.None, _ => true);

        Assert.Equal(["ended:Ended", "live:Idle"], list.Select(s => $"{s.Id}:{s.State}"));
    }

    // Tasks panel plan, Task 8: how many of a task's sessions Claude is working in right now, for the slim line's halo.
    // Only a LIVE session the latest list shows Busy counts: one the hooks ended does not, even if the list still has it
    // busy for a moment, and with no list ("cannot tell") nothing does.
    [Fact]
    public void The_working_count_is_the_live_sessions_the_list_shows_busy()
    {
        var id = Claudes("work", ws, "busy");
        Change(b => b.Join(id, Session("idle"), clock));
        Change(b => b.Join(id, Session("ended"), clock));
        board = board.SessionEnded("ended", clock);
        var task = board.Tasks.Single(t => t.Id == id);
        IReadOnlyCollection<ClaudeAgent> listed =
        [
            new("busy", Maybe.From("busy"), @"C:\repos\TaskSpaces", true, true, ""),
            new("idle", Maybe.From("idle"), @"C:\repos\TaskSpaces", true, false, ""),
            new("ended", Maybe.From("ended"), @"C:\repos\TaskSpaces", true, true, ""),
            new("elsewhere", Maybe.From("elsewhere"), @"C:\repos\TaskSpaces", true, true, ""),
        ];

        Assert.Equal(1, TaskViews.WorkingCount(task, Maybe.From(listed)));
        Assert.Equal(0, TaskViews.WorkingCount(task, Maybe<IReadOnlyCollection<ClaudeAgent>>.None));
    }

    [Fact]
    public void A_note_has_no_session_to_go_to()
    {
        var id = Note("note", ws);

        Assert.True(TaskViews.SessionToGoTo(board.Tasks.Single(t => t.Id == id)).HasNoValue);
    }

    // Review: the bar shows a description's first line as text, without markdown markers.
    [Theory]
    [InlineData("**Use** the _November_ `invoice`", "Use the November invoice")]
    [InlineData("- a list item\nsecond", "a list item")]
    [InlineData("# A heading", "A heading")]
    [InlineData("> quoted words", "quoted words")]
    [InlineData("1. first step", "first step")]
    [InlineData("see [the docs](https://example.com/x) now", "see the docs now")]
    [InlineData("\n\n  __bold__ and *italic*", "bold and italic")]
    [InlineData("snake_case_name stays", "snake_case_name stays")]
    [InlineData("", "")]
    // Images in tasks: an image line is never the first line shown, and a description of images alone reads "image".
    [InlineData("![image](task-images/t/1.png)\nFix it", "Fix it")]
    [InlineData("![image](task-images/t/1.png)", "image")]
    public void The_first_line_of_markdown_is_plain_text(string markdown, string expected) =>
        Assert.Equal(expected, TaskViews.PlainFirstLine(markdown));

    // Task 08cdb052: the bar shows a question's link as its words, keeps a bare address and every line, and leaves a
    // question without markdown exactly as it was written.
    [Theory]
    [InlineData("Merge [Deskbar #490](https://github.com/AppifySheets/Deskbar/pull/490): CI is green", "Merge Deskbar PR #490: CI is green")]
    [InlineData("Open https://claude.ai/code/artifact/abc to check", "Open https://claude.ai/code/artifact/abc to check")]
    [InlineData("Merge **[PR 1](https://x.test/1)** and\n[PR 2](https://x.test/2)", "Merge PR 1 and\nPR 2")]
    [InlineData("Try `deskbar.cmd help`, then say", "Try deskbar.cmd help, then say")]
    [InlineData("Add an \"Open\" item, or leave it? (yes/no)", "Add an \"Open\" item, or leave it? (yes/no)")]
    [InlineData("", "")]
    public void Inline_markdown_is_plain_text(string markdown, string expected) =>
        Assert.Equal(expected, TaskViews.PlainInline(markdown));

    // Task 93fa0b9b (Petre: "tasks that have a working claude session should sit after waiting on me tasks"). The Claude
    // working block holds the open tasks with a live session that are neither waiting on Petre nor Done, in quadrant
    // order and each quadrant's manual order. A session that ends sends its task back to its quadrant; a snoozed task stays
    // out of view; a waiting one stays in Waiting on you.
    [Fact]
    public void Claude_working_sits_after_waiting_in_quadrant_order_and_leaves_when_the_session_ends()
    {
        var plain = Claudes("plain", ws, "s1");
        var urgent = Claudes("urgent", ws, "s2");
        var asking = Claudes("asking", ws, "s3");
        var snoozed = Claudes("snoozed", ws, "s4");
        var note = Note("note", Free);
        Change(b => b.SetFlag(urgent, TaskFlag.Important, true, clock));
        Change(b => b.SetFlag(urgent, TaskFlag.Urgent, true, clock));
        Change(b => b.Ask(asking, "Merge it?", clock));
        Change(b => b.Snooze(snoozed, clock.AddHours(2), clock));

        Assert.Equal(["WaitingOnYou: asking", "ClaudeWorking: urgent, plain", "IV: note"], Shown(TaskFilter.Open, TaskWorkspaceFilter.All));
        Assert.True(TaskViews.AtWork(board.Tasks.Single(t => t.Id == plain)));
        Assert.False(TaskViews.AtWork(board.Tasks.Single(t => t.Id == asking)));
        Assert.Equal("Claude working", TaskViews.GroupName(TaskGroupKind.ClaudeWorking));
        Assert.True(TaskViews.QuadrantOf(TaskGroupKind.ClaudeWorking).HasNoValue);

        // The session ends: the task is no longer at work and goes back to its quadrant, at its own rank (the note, added
        // after it, went on top of IV).
        board = board.SessionEnded("s1", clock);
        Assert.Equal(["WaitingOnYou: asking", "ClaudeWorking: urgent", "IV: note, plain"], Shown(TaskFilter.Open, TaskWorkspaceFilter.All));
    }

    // A subtask Claude is at work on stays in the Claude working block unless its parent is there too, as a question stays
    // in Waiting on you; a plain subtask is drawn under a parent in the block.
    [Fact]
    public void A_working_subtask_nests_only_under_a_working_parent()
    {
        Assert.False(TaskViews.NestsUnder(TaskGroupKind.ClaudeWorking, TaskGroupKind.IV));
        Assert.False(TaskViews.NestsUnder(TaskGroupKind.ClaudeWorking, TaskGroupKind.WaitingOnYou));
        Assert.True(TaskViews.NestsUnder(TaskGroupKind.ClaudeWorking, TaskGroupKind.ClaudeWorking));
        Assert.True(TaskViews.NestsUnder(TaskGroupKind.IV, TaskGroupKind.ClaudeWorking));
    }

    // The Matrix keeps every task in its own quadrant's cell, waiting first, then the ones Claude is at work on, then the rest.
    [Fact]
    public void A_matrix_cell_lists_waiting_then_claude_working_then_the_rest()
    {
        var note = Note("note", Free);
        var working = Claudes("working", ws, "s1");
        var asking = Claudes("asking", ws, "s2");
        var older = Note("older", Free);
        Change(b => b.Ask(asking, "OK?", clock));

        var cell = TaskViews.Matrix(board, TaskFilter.Open, TaskWorkspaceFilter.All).Single(c => c.Quadrant == Quadrant.IV);
        Assert.Equal(["asking", "working", "older", "note"], cell.Tasks.Select(t => t.Title));
    }

    // --- working, then idle (task 10b49554, option B of the mockup) ------------------------------------------------

    // Each group as Shown does, with a busy test splitting the Claude working block.
    IReadOnlyList<string> ShownBusy(TaskFilter filter, Func<TaskItem, bool> busy) =>
        TaskViews.Grouped(board, filter, TaskWorkspaceFilter.All, busy: busy)
            .Select(g => $"{g.Kind}: {string.Join(", ", g.Tasks.Select(t => t.Title))}").ToList();

    // With a busy test, the block's tasks a session is working on come first, then the idle ones in their own group, each
    // in quadrant order; a group with nothing in it is left out, as every group is.
    [Fact]
    public void A_busy_test_splits_the_Claude_block_into_working_then_idle()
    {
        var note = Note("note", Free);
        var idle = Claudes("idle", ws, "s1");
        var urgentIdle = Claudes("urgent idle", ws, "s2");
        var working = Claudes("working", ws, "s3");
        Change(b => b.SetFlag(urgentIdle, TaskFlag.Urgent, true, clock));
        bool Busy(TaskItem t) => t.Id == working;

        Assert.Equal(["ClaudeWorking: working", "ClaudeIdle: urgent idle, idle", "IV: note"], ShownBusy(TaskFilter.Open, Busy));
        // Quadrant order inside each part: the urgent one (III) before the plain ones (IV, the newest on top).
        Assert.Equal(["ClaudeIdle: urgent idle, working, idle"], ShownBusy(TaskFilter.InProgress, _ => false));
        Assert.Equal(["ClaudeWorking: urgent idle, working, idle"], ShownBusy(TaskFilter.InProgress, _ => true));
        Assert.Equal("Claude idle", TaskViews.GroupName(TaskGroupKind.ClaudeIdle));
        Assert.True(TaskViews.QuadrantOf(TaskGroupKind.ClaudeIdle).HasNoValue);
        // Without a test, the block is one group, as before.
        Assert.Equal(["ClaudeWorking: urgent idle, working, idle", "IV: note"], Shown(TaskFilter.Open, TaskWorkspaceFilter.All));
    }

    // A subtask in either part stays in its own part unless its parent is in the same one: under a parent across the
    // divider it would sit on the wrong side of it.
    [Fact]
    public void A_subtask_of_the_Claude_block_nests_only_in_its_own_part()
    {
        Assert.True(TaskViews.NestsUnder(TaskGroupKind.ClaudeIdle, TaskGroupKind.ClaudeIdle));
        Assert.False(TaskViews.NestsUnder(TaskGroupKind.ClaudeIdle, TaskGroupKind.ClaudeWorking));
        Assert.False(TaskViews.NestsUnder(TaskGroupKind.ClaudeWorking, TaskGroupKind.ClaudeIdle));
        Assert.False(TaskViews.NestsUnder(TaskGroupKind.ClaudeIdle, TaskGroupKind.IV));
        Assert.True(TaskViews.NestsUnder(TaskGroupKind.IV, TaskGroupKind.ClaudeIdle));
    }
}
