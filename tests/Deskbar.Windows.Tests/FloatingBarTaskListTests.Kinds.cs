using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// The bar's kind buttons (task a0dabf4c; FloatingBar.KindButtons.cs): by default the bar lists only notes and counts
// Claude's tasks in one small button per kind; AppState.TasksPanel.ClaudeLinesOnBar brings the old lines back. The harness
// store starts with the lines ON (see StubStore), so the older tests in this class keep the look they were written for,
// and the tests here pick the way they test.
public partial class FloatingBarTaskListTests
{
    // The Filter sheet's "Claude lines on the bar" box, as the panel saves it; the bar follows the state pulse.
    static void ClaudeLines(ListBar t, bool on)
    {
        Assert.True(t.Harness.Manager.SaveTasksPanel((t.Harness.Manager.State.TasksPanel ?? TasksPanelState.Default) with { ClaudeLinesOnBar = on }).IsSuccess);
        t.Bar.UpdateLayout();
    }

    static IReadOnlyList<Button> KindButtons(ListBar t) =>
        Inside(t.List).OfType<Button>().Where(b => Equals(b.Tag, "task-kind")).ToList();

    // Two notes, two plain questions (no PR, so InboxMark.Asks) and one finished Claude task.
    static void NotesAndClaudeTasks(ListBar t)
    {
        t.Tasks.AddNote("Book the dentist", t.Gepha);
        t.Tasks.AddNote("Try a nicer font", Maybe<Guid>.None);
        var done = t.Tasks.Create("Lighter terminal", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.SetStatusLine(done, "Done: the terminal is lighter");
        t.Tasks.MarkDone(done);
        var first = t.Tasks.Create("Docked bar jumps", t.Gepha, Session("s2")).Value.Id;
        t.Tasks.Ask(first, "Does the bar stay where you put it?");
        var second = t.Tasks.Create("Strip height", t.Gepha, Session("s3")).Value.Id;
        t.Tasks.Ask(second, "Is 32 high enough?");
        t.Bar.UpdateLayout();
    }

    [Fact]
    public void By_default_the_bar_lists_only_notes_and_counts_claude_tasks_in_kind_buttons() => StaThread.Run(() =>
    {
        using var t = Build();
        ClaudeLines(t, on: false);
        NotesAndClaudeTasks(t);

        Assert.All(t.Bar.TaskListLines, l => Assert.False(l.Claudes));
        Assert.Equal(["Book the dentist", "Try a nicer font"], t.Bar.TaskListLines.Select(l => l.Title).Order());
        Assert.Equal(["2 questions", "1 finished"], t.Bar.TaskKindTexts);
        Assert.Equal(2, KindButtons(t).Count);
    });

    [Fact]
    public void With_claude_lines_on_the_bar_the_same_board_shows_the_claude_lines_and_no_kind_buttons() => StaThread.Run(() =>
    {
        using var t = Build();
        ClaudeLines(t, on: true);
        NotesAndClaudeTasks(t);

        Assert.Contains(t.Bar.TaskListLines, l => l.Claudes);
        // The old waiting block keeps the newest question as a line and folds the rest.
        Assert.Contains(t.Bar.TaskListLines, l => l.Title == "Strip height");
        Assert.Empty(t.Bar.TaskKindTexts);
        Assert.Empty(KindButtons(t));
    });

    [Fact]
    public void Pressing_a_kind_button_opens_that_kind() => StaThread.Run(() =>
    {
        var opened = new List<BarKind>();
        using var t = Build(openKind: opened.Add);
        ClaudeLines(t, on: false);
        NotesAndClaudeTasks(t);

        var buttons = KindButtons(t);
        Click(buttons[0]);
        Assert.Equal([BarKind.Questions], opened);
        Click(buttons[1]);
        Assert.Equal([BarKind.Questions, BarKind.Finished], opened);
    });

    // A Claude task assigned to the user, in progress, with no live session is not at work: the panel lists it among the
    // notes, so the bar keeps it as a line. One with a live session at work is counted as working and is not a line.
    [Fact]
    public void An_idle_claude_task_with_no_live_session_stays_a_line_and_a_working_one_is_counted() => StaThread.Run(() =>
    {
        using var t = Build();
        ClaudeLines(t, on: false);
        var idle = t.Tasks.Create("Idle one", t.Gepha, Session("s1") with { Ended = Start }).Value.Id;
        t.Tasks.SetStatus(idle, Deskbar.Core.Tasks.TaskStatus.InProgress);
        var working = t.Tasks.Create("Working one", t.Gepha, Session("s2")).Value.Id;
        t.Tasks.SetStatus(working, Deskbar.Core.Tasks.TaskStatus.InProgress);
        // The bar lists only tasks assigned to the user (NeedsYou), so both are handed back to him.
        t.Tasks.Assign(idle, Assignee.Me);
        t.Tasks.Assign(working, Assignee.Me);
        t.Bar.UpdateLayout();

        Assert.Contains(t.Bar.TaskListLines, l => l.Id == idle);
        Assert.DoesNotContain(t.Bar.TaskListLines, l => l.Id == working);
        Assert.Equal(["1 working"], t.Bar.TaskKindTexts);
    });

    // Task f32b14d0 ("2 working, but 1/6"): with a session list, "working" counts the turns in flight, as the footer's
    // stepper does. A task of Claude's own with a turn running counts, though the bar never lists it; one of the user's
    // whose live session sits idle leaves the bar with no button (the panel's Claude tab lists it); one of his with a turn
    // running counts; and the idle one with no live session keeps its line among the notes, as before.
    [Fact]
    public void With_a_session_list_working_counts_turns_in_flight_on_any_assignee() => StaThread.Run(() =>
    {
        var busy = new HashSet<string> { "s2", "s3" };
        using var t = Build(knowsActivity: () => true, claudeBusy: task => task.Sessions.Any(s => busy.Contains(s.Id)));
        ClaudeLines(t, on: false);
        var noSession = t.Tasks.Create("No session", t.Gepha, Session("s1") with { Ended = Start }).Value.Id;
        var mineBusy = t.Tasks.Create("Mine, running", t.Gepha, Session("s2")).Value.Id;
        var claudesBusy = t.Tasks.Create("Claude's, running", t.Gepha, Session("s3")).Value.Id;
        var mineQuiet = t.Tasks.Create("Mine, quiet", t.Gepha, Session("s4")).Value.Id;
        var claudesQuiet = t.Tasks.Create("Claude's, quiet", t.Gepha, Session("s5")).Value.Id;
        new[] { noSession, mineBusy, claudesBusy, mineQuiet, claudesQuiet }.ToList()
            .ForEach(id => t.Tasks.SetStatus(id, Deskbar.Core.Tasks.TaskStatus.InProgress));
        new[] { noSession, mineBusy, mineQuiet }.ToList().ForEach(id => t.Tasks.Assign(id, Assignee.Me));
        new[] { claudesBusy, claudesQuiet }.ToList().ForEach(id => t.Tasks.Assign(id, Assignee.Claude));
        t.Bar.UpdateLayout();

        Assert.Equal(["2 working"], t.Bar.TaskKindTexts);
        Assert.Equal([noSession], t.Bar.TaskListLines.Where(l => l.Claudes).Select(l => l.Id));
    });

    // With no session list (the feature off, nothing read yet) the old rules stand: only the user's tasks count, so a task
    // of Claude's own with a live session is not counted, whatever the busy test would say.
    [Fact]
    public void Without_a_session_list_only_the_users_tasks_count() => StaThread.Run(() =>
    {
        using var t = Build(knowsActivity: () => false, claudeBusy: _ => true);
        ClaudeLines(t, on: false);
        var mine = t.Tasks.Create("Mine", t.Gepha, Session("s1")).Value.Id;
        var claudes = t.Tasks.Create("Claude's", t.Gepha, Session("s2")).Value.Id;
        new[] { mine, claudes }.ToList().ForEach(id => t.Tasks.SetStatus(id, Deskbar.Core.Tasks.TaskStatus.InProgress));
        t.Tasks.Assign(mine, Assignee.Me);
        t.Tasks.Assign(claudes, Assignee.Claude);
        t.Bar.UpdateLayout();

        Assert.Equal(["1 working"], t.Bar.TaskKindTexts);
    });

    // A finished task of the user's with a turn in flight (a deploy check, a reply to it) counts under "working" while
    // the turn runs, as its line in the panel shows (InboxTabs.DoneAtWork), and under "finished" once it is over.
    [Fact]
    public void A_finished_task_with_a_turn_in_flight_counts_as_working_until_it_ends() => StaThread.Run(() =>
    {
        var running = true;
        using var t = Build(knowsActivity: () => true, claudeBusy: _ => running);
        ClaudeLines(t, on: false);
        var done = t.Tasks.Create("Lighter terminal", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.SetStatusLine(done, "Done: the terminal is lighter");
        t.Tasks.MarkDone(done);
        t.Bar.UpdateLayout();
        Assert.Equal(["1 working"], t.Bar.TaskKindTexts);

        running = false;
        // The board's pulse repaints the bar here; in the app the session list's own pulse does (ClaudeActivityChanges).
        t.Tasks.SetStatusLine(done, "Done: the terminal is lighter still");
        t.Bar.UpdateLayout();
        Assert.Equal(["1 finished"], t.Bar.TaskKindTexts);
    });
}
