using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Persistence;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// The tasks panel's Inbox view (Deskbar task 740a2231, slice 1): a fourth view beside List, Matrix and Stats, three tabs
// over the List's own lines, a task opened as a page. Built on the same rig as the rest of TasksBoardTests.
public partial class TasksBoardTests
{
    // Every kind of line the Inbox sorts: a question, a Done task, Claude working and idle, a note.
    static (Guid Asking, Guid Done, Guid Working, Guid Idle, Guid Note) InboxTasks(Board t)
    {
        var note = t.Tasks.AddNote("Book the dentist", Maybe<Guid>.None).Value.Id;
        var working = t.Tasks.Create("Review the diff", t.Gepha, Session("s1")).Value.Id;
        var idle = t.Tasks.Create("Read the extension", t.Gepha, Session("s2")).Value.Id;
        var asking = t.Tasks.Create("Docked bar jumps", t.Gepha, Session("s3")).Value.Id;
        var done = t.Tasks.Create("Lighter terminal", t.Sparrow, Session("s4")).Value.Id;
        t.Tasks.Ask(asking, "Does the bar stay where you put it?");
        t.Tasks.MarkDone(done);
        return (asking, done, working, idle, note);
    }

    // The switch's Inbox, as a click on it calls it.
    static void ChooseInbox(Board t) => t.Window.Actions!.ShowInbox!(true);

    // The Inbox is the default (task 43a11881): a panel state that never left it, which is a fresh profile's, opens on the
    // Inbox. Build() starts these tests on the List (the open helper picks it, as the older tests need), so the fresh
    // state is saved here. The List, once picked, is what the panel opens on.
    [Fact]
    public void A_fresh_panel_state_opens_on_the_inbox() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);
        Assert.True(t.Harness.Manager.SaveTasksPanel(Deskbar.Core.Persistence.TasksPanelState.Default with { Width = Wide }).IsSuccess);

        t.Controller.Show();

        Assert.NotNull(t.Window.InboxShown);
    });

    [Fact]
    public void A_picked_list_is_what_the_panel_opens_on() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);

        t.Controller.Show();

        Assert.Null(t.Window.InboxShown);
        Assert.Contains("Waiting on you", t.Window.Headers);
    });

    [Fact]
    public void The_inbox_is_remembered_once_chosen_and_left_by_list_or_matrix() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);
        t.Controller.Show();

        ChooseInbox(t);
        Assert.NotNull(t.Window.InboxShown);
        Assert.True(t.Harness.Manager.State.TasksPanel!.Inbox);
        // Stats goes over it without forgetting it; Inbox leaves Stats again.
        t.Window.Actions!.ShowStats!();
        Assert.Null(t.Window.InboxShown);
        Assert.True(t.Harness.Manager.State.TasksPanel!.Inbox);
        ChooseInbox(t);
        Assert.NotNull(t.Window.InboxShown);

        t.Window.Actions!.ShowMatrix(false);
        Assert.Null(t.Window.InboxShown);
        Assert.False(t.Harness.Manager.State.TasksPanel!.Inbox);

        ChooseInbox(t);
        t.Window.Actions!.ShowMatrix(true);
        Assert.Null(t.Window.InboxShown);
        Assert.True(t.Window.MatrixShown);
    });

    // Criteria 2 and 3: the three tabs together hold exactly the List's lines, each once, and each count is its lines.
    [Fact]
    public void The_three_tabs_together_hold_the_lists_lines() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: task => task.Title == "Review the diff" ? 1 : 0);
        var k = InboxTasks(t);
        t.Controller.Show();
        var listKeys = t.Window.Keys.ToArray();

        ChooseInbox(t);
        var inbox = t.Window.InboxShown!;

        Assert.True(inbox.Tabbed);
        Assert.Equal(listKeys.Order(), inbox.Lines.Select(l => l.Id).Order());
        Assert.Equal([k.Asking, k.Done], inbox.In(InboxTab.NeedsYou).Select(l => l.Id));
        Assert.Equal([k.Working, k.Idle], inbox.In(InboxTab.Claude).Select(l => l.Id));
        Assert.Equal([k.Note], inbox.In(InboxTab.Notes).Select(l => l.Id));
        Assert.Equal([2, 2, 1], new[] { InboxTab.NeedsYou, InboxTab.Claude, InboxTab.Notes }.Select(inbox.Count));
        // The Inbox draws from the List's rows: the view keeps its groups, and the Matrix setting does not take over.
        Assert.False(t.Window.MatrixShown);
    });

    // A session stopped on the usage limit: Deskbar's own status line says so, and the line moves to the Claude tab's
    // last part.
    [Fact]
    public void A_task_stopped_on_the_usage_limit_is_under_usage_limit() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        var limited = t.Tasks.Create("Store icons", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.SetStatusLine(limited, ClaudeSessions.LimitLine + "Thu 06:00");
        t.Controller.Show();
        ChooseInbox(t);

        var line = Assert.Single(t.Window.InboxShown!.In(InboxTab.Claude));
        Assert.Equal(InboxSection.UsageLimit, line.Section);
        Assert.Equal(InboxMark.UsageLimit, line.Mark);
    });

    // Task ff885580: every wait for the usage gets the limit's mark and section, not the idle pause sign: the 85% reserve
    // stop, a hold until the limits are back, the carry-on after the reserve, and a start or resume the usage keeps back.
    // A start the cap keeps back still waits for a slot.
    // A wait for a slot wears the queue mark since task 0a64f87a (the pause sign before), so the Claude card can count it.
    [Theory]
    [InlineData(ReserveStop.Line + "Tue 18:00", InboxSection.UsageLimit, InboxMark.UsageLimit)]
    [InlineData(ReserveStop.LimitsHeldLine + " (since Mon 19:20)", InboxSection.UsageLimit, InboxMark.UsageLimit)]
    // A carry-on is filed by what holds it now (task f60e7e6f, CarryOnWait): the usage again, the cap, or nothing but
    // its turn in line, which is a wait for a slot and no longer one for the limit.
    [InlineData(ReserveStop.CarryOnLine + CarryOnWait.Joint + "usage pace allows 1 session now, 6 at most", InboxSection.UsageLimit, InboxMark.UsageLimit)]
    [InlineData(ReserveStop.CarryOnLine + CarryOnWait.Joint + "10 task sessions are running, the most Deskbar runs at once", InboxSection.WaitingForSlot, InboxMark.WaitsForSlot)]
    [InlineData(ReserveStop.CarryOnLine, InboxSection.WaitingForSlot, InboxMark.WaitsForSlot)]
    [InlineData(ReserveStop.CarryOnLine + CarryOnWait.Joint + "machine busy", InboxSection.MachineBusy, InboxMark.MachineBusy)]
    [InlineData(ClaudeSessions.ResumeQueuedLine + "usage reserve until the 18:00 reset", InboxSection.UsageLimit, InboxMark.UsageLimit)]
    [InlineData(ClaudeSessions.StartQueuedLine + "usage held (fast-burn) until 20:36", InboxSection.UsageLimit, InboxMark.UsageLimit)]
    [InlineData(ClaudeSessions.ResumeQueuedLine + "usage pace allows 1 session now, 6 at most", InboxSection.UsageLimit, InboxMark.UsageLimit)]
    [InlineData(ClaudeSessions.ResumeQueuedLine + "10 task sessions are running, the most Deskbar runs at once", InboxSection.WaitingForSlot, InboxMark.WaitsForSlot)]
    // The busy machine's holds have their own section and chip since task 635f96d2, apart from both the limit and the cap.
    [InlineData(ClaudeSessions.ResumeQueuedLine + "machine busy", InboxSection.MachineBusy, InboxMark.MachineBusy)]
    [InlineData(BusyPause.Line, InboxSection.MachineBusy, InboxMark.MachineBusy)]
    [InlineData(BusyPause.CarryOnLine + CarryOnWait.Joint + "machine busy", InboxSection.MachineBusy, InboxMark.MachineBusy)]
    [InlineData(BusyPause.CarryOnLine, InboxSection.WaitingForSlot, InboxMark.WaitsForSlot)]
    [InlineData(BusyPause.CarryOnLine + CarryOnWait.Joint + "usage reserve until the 18:00 reset", InboxSection.UsageLimit, InboxMark.UsageLimit)]
    // A plain hold of the owner's has its own section and hand since task 5e98db4d (report #81), idle before.
    [InlineData(ReserveStop.HeldSince + "Mon 19:20: Start anyway or a comment carries on", InboxSection.HeldByYou, InboxMark.HeldByYou)]
    public void A_wait_for_the_usage_is_under_usage_limit_and_others_are_not(string statusLine, InboxSection section, InboxMark mark) => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        var id = t.Tasks.Create("Store icons", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.SetStatusLine(id, statusLine);
        t.Controller.Show();
        ChooseInbox(t);

        var line = Assert.Single(t.Window.InboxShown!.In(InboxTab.Claude));
        Assert.Equal((section, mark), (line.Section, line.Mark));
    });

    // Task 75f36dbb (Petre: "machine is busy an i don't get a chip for it"). The busy machine held the subtasks of one
    // parent, and with "Subtasks" unticked each was folded into the parent and had no line, so the Claude card, which
    // counted lines, showed no chip. Folded held subtasks count on the card now, and the card says how many are folded;
    // the Machine busy section still lists only the lines on show. Ticked again, the same subtasks are lines and none is
    // counted twice.
    [Fact]
    public void Held_subtasks_folded_into_their_parent_still_count_on_the_claude_card() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        var parent = t.Tasks.Create("Check the data", t.Gepha, Session("p", live: false)).Value.Id;
        var queued = t.Tasks.Create("Report 1", t.Gepha, Session("s1", live: false)).Value.Id;
        var paused = t.Tasks.Create("Report 2", t.Gepha, Session("s2", live: false)).Value.Id;
        var limited = t.Tasks.Create("Report 3", t.Gepha, Session("s3", live: false)).Value.Id;
        new[] { queued, paused, limited }.ToList().ForEach(sub => t.Tasks.SetParent(sub, parent));
        t.Tasks.SetStatusLine(queued, ClaudeSessions.StartQueuedLine + "machine busy");
        t.Tasks.SetStatusLine(paused, BusyPause.Line);
        t.Tasks.SetStatusLine(limited, ReserveStop.Line + "Tue 18:00");
        t.Harness.Manager.SaveTasksPanel(t.Harness.Manager.State.TasksPanel! with { HideSubtasks = true });
        t.Controller.Show();
        ChooseInbox(t);

        Assert.DoesNotContain(t.Window.InboxShown!.Lines, l => l.Id == queued || l.Id == paused || l.Id == limited);
        var folded = t.Window.ClaudeHeldShown!;
        Assert.Equal((1, 2, 3), (folded.Limit, folded.Machine, folded.Folded));

        // The parent here is a note-like line (its only session ended), so its subtasks, drawn under it, sit in its tab:
        // they are held all the same, and the card counts them over every tab.
        t.Controller.ShowSubtasks(true);
        Assert.Equal(2, t.Window.InboxShown!.Marked(InboxTab.All, InboxMark.MachineBusy));
        var lined = t.Window.ClaudeHeldShown!;
        Assert.Equal((1, 2, 0), (lined.Limit, lined.Machine, lined.Folded));
    });

    // Task ff885580, review of the branch: without a session list nothing keeps a "Waits to" line current, so a usage
    // reason on one does not give the limit's mark (a leftover line would keep it for good). The reserve stop's line, which
    // the reserve poll keeps, still does.
    [Fact]
    public void Without_a_session_list_a_waiting_line_is_not_under_usage_limit() => StaThread.Run(() =>
    {
        using var t = Build();
        var queued = t.Tasks.Create("Queued", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.SetStatusLine(queued, ClaudeSessions.ResumeQueuedLine + "usage reserve until the 18:00 reset");
        var stopped = t.Tasks.Create("Stopped", t.Gepha, Session("s2")).Value.Id;
        t.Tasks.SetStatusLine(stopped, ReserveStop.Line + "Tue 18:00");
        t.Controller.Show();
        ChooseInbox(t);

        var lines = t.Window.InboxShown!.Lines;
        Assert.NotEqual(InboxMark.UsageLimit, lines.Single(l => l.Id == queued).Mark);
        Assert.NotEqual(InboxSection.UsageLimit, lines.Single(l => l.Id == queued).Section);
        Assert.Equal((InboxSection.UsageLimit, InboxMark.UsageLimit), (lines.Single(l => l.Id == stopped).Section, lines.Single(l => l.Id == stopped).Mark));
    });

    // Task ff885580: the limit's mark has a colour of its own, the usage line's red, so it is not the quiet grey of an idle
    // line nor the amber of a question; its words say it waits.
    [Fact]
    public void The_usage_limit_mark_is_red_and_says_it_waits()
    {
        Assert.Same(InboxLook.UsageRed, InboxMarks.InkOf(InboxMark.UsageLimit));
        Assert.Equal("ceiling", InboxMarks.IconOf(InboxMark.UsageLimit));
        Assert.Equal("Waits for the usage limit", InboxMarks.WordsOf(InboxMark.UsageLimit));
    }

    // Under a search the tabs do not apply: one list of the matches.
    [Fact]
    public void A_search_shows_the_matches_without_tabs() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        t.Controller.Search("dentist");

        Assert.False(t.Window.InboxShown!.Tabbed);
        Assert.Equal([k.Note], t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.Equal([k.Note], DrawnInboxLines(t));
        // The three tab buttons are dimmed while the tabs do not apply.
        Assert.True(ButtonNamed(t.Window.InboxHeaderShown!, "Needs you").Opacity < 1);

        // By id: the first eight characters find the task wherever it is.
        t.Window.ClearSearch();
        t.Controller.Search(k.Done.ToString()[..8]);
        Assert.False(t.Window.InboxShown!.Tabbed);
        Assert.Equal([k.Done], DrawnInboxLines(t));
    });

    // The ids of the Inbox lines drawn now, in order.
    static IReadOnlyList<Guid> DrawnInboxLines(Board t) =>
        Inside(t.Window).OfType<Button>().Where(b => b.Tag is Guid).Select(b => (Guid)b.Tag).ToArray();

    // Criterion 1: the switch is Inbox, List, Matrix (from 780 DIP) and Stats, in the footer while the Inbox shows; List,
    // Matrix and Stats look as before, the toolbar's title line and chip rows back in place.
    [Fact]
    public void The_switch_shows_inbox_list_matrix_and_stats_and_the_old_views_come_back_as_they_were() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);
        t.Controller.Show();
        var headers = t.Window.Headers.ToArray();
        var keys = t.Window.Keys.ToArray();
        var chips = t.Window.FilterLabels.ToArray();
        Assert.True(t.Window.ToolbarTitleShown);
        // The Inbox's one entry is the panel's foot; the toolbar is main's again, with no Inbox chip.
        Assert.True(HasButtonNamed(t.Window.InboxFooterShown!, "Inbox"));
        Assert.False(HasButtonNamed(t.Window.Toolbar, "Inbox"));

        ChooseInbox(t);
        var footer = t.Window.InboxFooterShown!;
        Assert.True(HasButtonNamed(footer, "Inbox") && HasButtonNamed(footer, "List") && HasButtonNamed(footer, "Matrix") && HasButtonNamed(footer, "Stats"));
        Assert.True(HasButtonNamed(footer, "Manager"));
        Assert.False(t.Window.ToolbarTitleShown);
        Assert.True(t.Window.FiltersInSheet);

        Click(ButtonNamed(footer, "List"));
        Assert.Null(t.Window.InboxShown);
        Assert.True(t.Window.ToolbarTitleShown);
        Assert.False(t.Window.FiltersInSheet);
        Assert.Equal(headers, t.Window.Headers);
        Assert.Equal(keys, t.Window.Keys);
        Assert.Equal(chips, t.Window.FilterLabels);
    });

    // The owner, of the Inbox's foot: "put this on the bottom of the list as well". The same row is the panel's foot in
    // List, Matrix and Stats, the view on show on its pill, and its clicks do what the Inbox's foot does.
    [Fact]
    public void The_inbox_foot_is_the_panels_foot_in_every_view() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);
        t.Controller.Show();
        static string On(UIElement foot) =>
            AutomationProperties.GetName(Inside(foot).OfType<Button>().Single(b => AutomationProperties.GetItemStatus(b) == "checked"));

        Assert.True(t.Window.InboxFooterOnShow);
        Assert.Equal("List", On(t.Window.InboxFooterShown!));
        Assert.True(HasButtonNamed(t.Window.InboxFooterShown!, "Manager"));

        Click(ButtonNamed(t.Window.InboxFooterShown!, "Matrix"));
        Assert.True(t.Window.MatrixShown);
        Assert.Equal("Matrix", On(t.Window.InboxFooterShown!));

        Click(ButtonNamed(t.Window.InboxFooterShown!, "Stats"));
        Assert.True(t.Window.StatsShown);
        Assert.Equal("Stats", On(t.Window.InboxFooterShown!));

        Click(ButtonNamed(t.Window.InboxFooterShown!, "Inbox"));
        Assert.NotNull(t.Window.InboxShown);
        Assert.True(t.Harness.Manager.State.TasksPanel!.Inbox);
        Assert.Equal("Inbox", On(t.Window.InboxFooterShown!));

        Click(ButtonNamed(t.Window.InboxFooterShown!, "List"));
        Assert.Null(t.Window.InboxShown);
        Assert.False(t.Window.MatrixShown);
        Assert.False(t.Harness.Manager.State.TasksPanel!.Inbox);
        Assert.Equal("List", On(t.Window.InboxFooterShown!));
    });

    [Fact]
    public void The_footer_offers_the_matrix_only_from_780() => StaThread.Run(() =>
    {
        using var t = Build(width: 460);
        InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        Assert.False(HasButtonNamed(t.Window.InboxFooterShown!, "Matrix"));
        Assert.True(HasButtonNamed(t.Window.InboxFooterShown!, "Stats"));
    });

    // Each tab button says its count, and a click on it shows its lines.
    [Fact]
    public void Each_tab_button_counts_its_lines_and_shows_them() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: task => task.Title == "Review the diff" ? 1 : 0);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        Assert.Equal("Needs you: 2", ButtonNamed(t.Window.InboxHeaderShown!, "Needs you").ToolTip);
        Assert.Equal("Claude: 2. 1 working now", ButtonNamed(t.Window.InboxHeaderShown!, "Claude").ToolTip);
        Assert.Equal("Notes: 1", ButtonNamed(t.Window.InboxHeaderShown!, "Notes").ToolTip);
        Assert.Equal([k.Asking, k.Done], DrawnInboxLines(t));
        Assert.Equal(["Questions", "Finished"], t.Window.Headers);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Claude"));
        Assert.Equal([k.Working, k.Idle], DrawnInboxLines(t));
        Assert.Equal(["Working now", "Idle"], t.Window.Headers);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Notes"));
        Assert.Equal([k.Note], DrawnInboxLines(t));
    });

    // The Claude card counts the lines of its tab that are working, with no cap after it and no "of N" (history in the
    // comment above TasksWindow.TabButton). The tooltip still gives the tab's line count. Idle lines and lines whose resume
    // waits for a slot are in the tab but not in the number, and a working line the workspace scope hides is not either.
    // A line waiting for a slot is counted after the number with the queue mark since task 0a64f87a, as the holds are.
    [Fact]
    public void The_claude_card_counts_the_working_lines_without_a_cap() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: task => task.Title.StartsWith("Working") ? 1 : 0);
        InboxTasks(t);
        IReadOnlyList<string> CardTexts() => Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Claude")).OfType<TextBlock>().Select(b => b.Text).ToArray();
        for (var i = 1; i <= 4; i++) t.Tasks.Create($"Working {i}", t.Gepha, Session($"w{i}"));
        var queued = t.Tasks.Create("Queued resume", t.Gepha, Session("q1")).Value.Id;
        t.Tasks.SetStatusLine(queued, ClaudeSessions.ResumeQueuedLine + "the cap is reached");
        t.Tasks.Create("Working elsewhere", t.Sparrow, Session("w5"));
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.FilterWorkspace(TaskWorkspaceFilter.All);

        // Everywhere: "Working 1" to "Working 4" and "Working elsewhere". "Review the diff" and "Read the extension" are idle.
        Assert.Equal(["5", "1", "Claude"], CardTexts());
        Assert.DoesNotContain(CardTexts(), x => x.Contains('/'));
        // The tab holds more lines than work: 5 working, 2 idle and the queued one, which the card counts apart.
        // Then the held tasks by name (task 55a33d1d), the queued one under its hold.
        Assert.Equal("Claude: 8. 5 working now, 1 waits for a free slot\n\nWaits for a free slot:\n  Queued resume",
            ButtonNamed(t.Window.InboxHeaderShown!, "Claude").ToolTip);
        // Only the Claude card changes.
        Assert.Equal("Notes: 1", ButtonNamed(t.Window.InboxHeaderShown!, "Notes").ToolTip);

        // Under "Sparrow" only: the four working lines of GEPHA are out of the list, so out of the number.
        t.Controller.FilterWorkspace(TaskWorkspaceFilter.On(t.Sparrow));
        Assert.Equal(["1", "Claude"], CardTexts());
        // Under GEPHA: the one working line elsewhere is out.
        t.Controller.FilterWorkspace(TaskWorkspaceFilter.On(t.Gepha));
        Assert.Equal(["4", "1", "Claude"], CardTexts());
    });

    // Task 635f96d2 (the owner's pick A): after the working number the Claude card shows how many of its lines wait for the
    // usage limit and how many the busy machine holds, each with its mark, and the tooltip says both in words. A hold with
    // no lines draws nothing, so the card reads as before.
    [Fact]
    public void The_claude_card_counts_the_limit_and_the_machine_holds_apart() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: task => task.Title == "Review the diff" ? 1 : 0);
        InboxTasks(t);
        IReadOnlyList<string> CardTexts() => Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Claude")).OfType<TextBlock>().Select(b => b.Text).ToArray();
        t.Controller.Show();
        ChooseInbox(t);
        Assert.Equal(["1", "Claude"], CardTexts());
        Assert.Equal("Claude: 2. 1 working now", ButtonNamed(t.Window.InboxHeaderShown!, "Claude").ToolTip);

        new[] { "Store icons", "Docs pass" }.ToList().ForEach(title =>
            t.Tasks.SetStatusLine(t.Tasks.Create(title, t.Gepha, Session(title)).Value.Id, ClaudeSessions.LimitLine + "Thu 06:00"));
        t.Tasks.SetStatusLine(t.Tasks.Create("Paused build", t.Gepha, Session("p1")).Value.Id, BusyPause.Line);

        Assert.Equal(["1", "2", "1", "Claude"], CardTexts());
        // The counts in words, then each hold's tasks by name (task 55a33d1d: the card said how many, never which).
        var tip = (string)ButtonNamed(t.Window.InboxHeaderShown!, "Claude").ToolTip;
        Assert.StartsWith("Claude: 5. 1 working now, 2 wait for the usage limit, 1 waits for the machine\n\n", tip);
        new[] { "Waits for the usage limit:", "Store icons", "Docs pass", "Waits for the machine:", "Paused build" }
            .ToList().ForEach(part => Assert.Contains(part, tip));
        // Each held count is a button of its own that names the tasks a click opens.
        Assert.Contains("Paused build", (string)ButtonNamed(t.Window.InboxHeaderShown!, "Waits for the machine: open its task").ToolTip);
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Claude"));
        Assert.Equal(["Working now", "Idle", "Machine busy", "Usage limit"], t.Window.Headers);
    });

    // A filter that hides lines leaves no "of N" on the Claude card: its number is not a line count. Another card still has it.
    [Fact]
    public void The_claude_card_has_no_of_n_while_a_filter_hides_tasks() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: task => task.Title == "Review the diff" ? 1 : 0);
        InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.FilterWorkspace(TaskWorkspaceFilter.On(t.Sparrow));

        var texts = Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Claude")).OfType<TextBlock>().Select(b => b.Text).ToArray();
        Assert.Equal(["0", "Claude"], texts);
    });

    // Task be98c892: "Pin to top" on a line's menu puts the task under a Pinned caption on top of every tab, while the
    // tab counts stay each tab's own; "Unpin" on the same menu puts it back.
    [Fact]
    public void Pin_to_top_shows_the_task_on_top_of_every_tab_and_Unpin_puts_it_back() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: task => task.Title == "Review the diff" ? 1 : 0);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        // The pin items run once their menu has closed (a BeginInvoke at Input priority), so each menu is clicked, shut,
        // and the dispatcher run, which runs the pin and its redraw, before the view is read.
        void Pick(Guid id, string text)
        {
            var menu = t.Window.OpenMenuFor(id);
            menu.Items.OfType<MenuItem>().Single(i => i.Header is TextBlock b && b.Text == text)
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            t.Window.UpdateLayout();
        }

        Pick(k.Note, TasksWindow.PinToTopText);

        Assert.True(t.Tasks.Board.Tasks.Single(x => x.Id == k.Note).PinnedOnTop);
        Assert.Equal([k.Note, k.Asking, k.Done], DrawnInboxLines(t));
        Assert.Equal(["Pinned", "Questions", "Finished"], t.Window.Headers);
        Assert.Equal("Needs you: 2", ButtonNamed(t.Window.InboxHeaderShown!, "Needs you").ToolTip);
        Assert.Equal("Notes: 1", ButtonNamed(t.Window.InboxHeaderShown!, "Notes").ToolTip);
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Claude"));
        Assert.Equal([k.Note, k.Working, k.Idle], DrawnInboxLines(t));

        Pick(k.Note, TasksWindow.UnpinText);

        Assert.False(t.Tasks.Board.Tasks.Single(x => x.Id == k.Note).PinnedOnTop);
        Assert.Equal([k.Working, k.Idle], DrawnInboxLines(t));
        Assert.Equal(["Working now", "Idle"], t.Window.Headers);
    });

    // The All tab, the row's last card: its count is the other three's added up, and it draws every line of theirs, Needs
    // you's first, then Claude's, then Notes', under their own captions. F2 reaches any of them (Keys are its lines).
    [Fact]
    public void The_all_tab_counts_and_shows_every_line_of_the_other_three() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection, workingOf: task => task.Title == "Review the diff" ? 1 : 0);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        var all = ButtonNamed(t.Window.InboxHeaderShown!, "All");
        Assert.Equal("All: 5", all.ToolTip);
        // The fourth of the five cards in the row, Recent after it (Deskbar task 21476d41).
        var row = (Grid)all.Parent;
        Assert.Equal(5, row.ColumnDefinitions.Count);
        Assert.Equal(3, Grid.GetColumn(all));

        Click(all);
        Assert.Equal(InboxTab.All, t.Window.InboxTabShown);
        // Workspace first, then the sections inside each (task f99d70e7): GEPHA's working, question and idle tasks (working
        // leads since task 03b603f9), then Sparrow's finished one, then the note on no workspace, each workspace's sections
        // under captions of their own.
        Assert.Equal([k.Working, k.Asking, k.Idle, k.Done, k.Note], DrawnInboxLines(t));
        Assert.Equal(["Working now", "Questions", "Idle", "Finished", "Someday"], t.Window.Headers);
        Assert.Equal([k.Working, k.Asking, k.Idle, k.Done, k.Note], t.Window.Keys);

        selection.Select(k.Note);
        Assert.True(t.Window.Press(Key.F2, ModifierKeys.None));
        Assert.NotNull(t.Window.Editor);
    });

    // The Recent tab (Deskbar task 21476d41), the row's last card: every task added in the last week, whichever tab its
    // state puts it in, newest first under the day's caption, so the task just added is the top line.
    [Fact]
    public void The_recent_tab_lists_the_tasks_added_lately_newest_first() => StaThread.Run(() =>
    {
        // Only "Review the diff" runs: with no activity source every live session counts as working (InboxTabs.MarkOf),
        // and the idle task would join the Working now tier.
        using var t = Build(workingOf: task => task.Title == "Review the diff" ? 1 : 0);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        var recent = ButtonNamed(t.Window.InboxHeaderShown!, "Recent");
        Assert.Equal("Recent: 5", recent.ToolTip);
        Assert.Equal(4, Grid.GetColumn(recent));

        Click(recent);
        Assert.Equal(InboxTab.Recent, t.Window.InboxTabShown);
        // InboxTasks made them in this order: the note, working, idle, asking, done. Since task acca670c the tab is one list
        // by his last touch, here when he added each, latest first: running and asking lead nothing.
        Assert.Equal([k.Done, k.Asking, k.Idle, k.Working, k.Note], DrawnInboxLines(t));
        Assert.Equal(["Today"], t.Window.Headers);
        Assert.Equal([k.Done, k.Asking, k.Idle, k.Working, k.Note], t.Window.Keys);
    });

    // DESKBAR TASK 7f5f1401 (Petre: "i added the task and it's missing in recent"). He added a task from the bar while at
    // the panel's Recent tab, and the line hold (TasksBoard.LineHold.cs) kept it out: a thread opened in the List earlier
    // was still in the board's open set, the Inbox list draws no threads, so nothing was open on screen, yet the list held
    // still for as long as he kept touching the panel. In the Inbox only an open page holds the list now.
    [Fact]
    public void A_task_added_elsewhere_shows_in_recent_at_once_with_no_page_open() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        var k = InboxTasks(t);
        t.Controller.Show();
        // A thread opened in the List, then the Inbox: the id stays open on the board, with no page on show.
        t.Controller.Pick(k.Note);
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Recent);
        Assert.Null(t.Window.InboxPageShown);
        TouchPanel(t.Window);

        // The bar's add box goes to the service, not through the panel, so nothing in the panel picks the new task.
        var added = t.Tasks.AddNote("why the limit?", Maybe<Guid>.None).Value.Id;

        // The task just added is his latest touch, so it heads the tab (task acca670c).
        Assert.Equal(added, DrawnInboxLines(t).First());
    });

    // On All every line is on show, so a task shown from outside opens its page without leaving All, and a note added
    // from the panel glows there too.
    [Fact]
    public void All_stays_on_show_for_a_task_shown_from_outside_or_just_added() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.All);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "New"));
        AddInOpenWindow(t, "Pay the rent");
        var added = t.Tasks.Board.Tasks.Single(x => x.Title == "Pay the rent").Id;
        Assert.Equal(InboxTab.All, t.Window.InboxTabShown);
        Assert.True(t.Window.InboxGlowing(added));

        t.Controller.ShowTask(k.Working);
        Assert.Equal(InboxTab.All, t.Window.InboxTabShown);
        Assert.Equal(k.Working, t.Window.InboxPageShown);
    });

    // Criterion 4: the line's menu is the List's, every item, from "⋯" and from a right-click.
    [Fact]
    public void The_dots_and_a_right_click_open_the_lists_whole_menu() => StaThread.Run(() =>
    {
        using var t = Build(startClaude: _ => { });
        var k = InboxTasks(t);
        t.Controller.Show();
        var listMenu = MenuWords(t.Window.OpenMenuFor(k.Note));
        t.Window.OpenedMenu!.IsOpen = false;
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);

        Click(ButtonNamed(LineOf(t.Window, k.Note), "More"));
        var menu = t.Window.OpenedMenu!;
        Assert.Equal(listMenu, MenuWords(menu));
        Assert.Same(ButtonNamed(LineOf(t.Window, k.Note), "More"), menu.PlacementTarget);
        menu.IsOpen = false;

        LineOf(t.Window, k.Note).RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right) { RoutedEvent = UIElement.PreviewMouseRightButtonUpEvent });
        Assert.Equal(listMenu, MenuWords(t.Window.OpenedMenu!));
        t.Window.OpenedMenu!.IsOpen = false;
    });

    // Criterion 5: a note's box closes it with six seconds of Undo; the Close button on a task Claude still works on offers
    // "Stop Claude and close" first.
    [Fact]
    public void A_notes_box_closes_it_with_undo_and_claudes_close_asks_first() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);

        Click(ButtonNamed(LineOf(t.Window, k.Note), "Close"));
        Assert.Equal(TaskStatus.Closed, t.Tasks.Board.Tasks.Single(x => x.Id == k.Note).Status);
        Assert.True(t.Window.IsClosing(k.Note));
        Click(ButtonNamed(LineOf(t.Window, k.Note), "Undo"));
        Assert.NotEqual(TaskStatus.Closed, t.Tasks.Board.Tasks.Single(x => x.Id == k.Note).Status);

        Click(ButtonNamed(LineOf(t.Window, k.Note), TasksWindow.CloseTaskText));
        Assert.True(t.Window.IsClosing(k.Note));
        t.Timers.FireAll();
        Assert.DoesNotContain(k.Note, DrawnInboxLines(t));

        t.Window.ChooseInboxTab(InboxTab.Claude);
        Click(ButtonNamed(LineOf(t.Window, k.Working), TasksWindow.CloseTaskText));
        Assert.Contains(TaskViews.StopClaudeAndClose, MenuWords(t.Window.OpenedMenu!));
        Assert.NotEqual(TaskStatus.Closed, t.Tasks.Board.Tasks.Single(x => x.Id == k.Working).Status);
        t.Window.OpenedMenu!.IsOpen = false;
    });

    // Task d1c64e12 ("add pin button here", on a screenshot of a line's buttons): the line's buttons pin a task to the top
    // and, once it is pinned, unpin it, without going through "⋯".
    [Fact]
    public void A_lines_pin_button_pins_and_unpins_the_task() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.All);

        Click(ButtonNamed(LineOf(t.Window, k.Note), TasksWindow.PinToTopText));
        Assert.True(t.Tasks.Board.Tasks.Single(x => x.Id == k.Note).PinnedOnTop);
        Assert.False(HasButtonNamed(LineOf(t.Window, k.Note), TasksWindow.PinToTopText));

        Click(ButtonNamed(LineOf(t.Window, k.Note), TasksWindow.UnpinText));
        Assert.False(t.Tasks.Board.Tasks.Single(x => x.Id == k.Note).PinnedOnTop);
        Assert.True(HasButtonNamed(LineOf(t.Window, k.Note), TasksWindow.PinToTopText));
    });

    // A finished task's tick is its tick box too: one click closes it, with Undo, and does not open its page.
    [Fact]
    public void A_finished_tasks_tick_closes_it_with_undo() => StaThread.Run(() =>
    {
        // Every session busy but the Done task's: a Done task whose session is busy shows Claude working and has no tick
        // (task 9b7ac449, the test below).
        using var t = Build(workingOf: x => x.Status == TaskStatus.Done ? 0 : 1);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        Click(ButtonNamed(LineOf(t.Window, k.Done), "Close"));
        Assert.Equal(TaskStatus.Closed, t.Tasks.Board.Tasks.Single(x => x.Id == k.Done).Status);
        Assert.True(t.Window.IsClosing(k.Done));
        Assert.Null(t.Window.InboxPageContent);
        Click(ButtonNamed(LineOf(t.Window, k.Done), "Undo"));
        Assert.Equal(TaskStatus.Done, t.Tasks.Board.Tasks.Single(x => x.Id == k.Done).Status);
    });

    // Task 0469ea9b: a finished task he closed on Needs you stays there, struck through, while he works the tab; another
    // tab lets it go, and it does not follow him into All struck through.
    [Fact]
    public void Another_tab_lets_the_finished_lines_he_closed_go() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: x => x.Status == TaskStatus.Done ? 0 : 1);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        TouchPanel(t.Window);

        Click(ButtonNamed(LineOf(t.Window, k.Done), "Close"));
        t.Timers.FireAll();
        Assert.True(t.Window.IsClosing(k.Done));

        t.Window.ChooseInboxTab(InboxTab.All);

        Assert.Equal(InboxTab.All, t.Window.InboxTabShown);
        Assert.DoesNotContain(k.Done, DrawnInboxLines(t));
        Assert.Contains(k.Note, DrawnInboxLines(t));
        Assert.Equal(TaskStatus.Closed, t.Tasks.Board.Tasks.Single(x => x.Id == k.Done).Status);
    });

    // Task 9b7ac449: a Done task whose live session is busy right now shows Claude working, on its line and on its page,
    // in place of the done tick and "Finished. Check it and close". It stays Done, and its tick comes back when the
    // session goes idle.
    [Fact]
    public void A_done_task_whose_session_is_busy_shows_claude_working() => StaThread.Run(() =>
    {
        var busy = true;
        using var t = Build(workingOf: _ => busy ? 1 : 0);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        Assert.False(HasButtonNamed(LineOf(t.Window, k.Done), "Close"));
        Click(LineOf(t.Window, k.Done));
        var words = Inside(t.Window.InboxPageContent!).OfType<TextBlock>().Select(b => b.Text).ToList();
        Assert.Contains("Claude is working", words);
        Assert.DoesNotContain("Finished. Check it and close", words);
        Assert.Equal(TaskStatus.Done, t.Tasks.Board.Tasks.Single(x => x.Id == k.Done).Status);

        Click(ButtonNamed(t.Window.InboxPageContent!, TasksWindow.InboxPageBackText));
        busy = false;
        t.Controller.Refresh();
        Assert.True(HasButtonNamed(LineOf(t.Window, k.Done), "Close"));
    });

    // Criterion 6: the chip opens the move menu, under the chip.
    [Fact]
    public void The_chip_opens_the_move_menu() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        var chip = ButtonNamed(LineOf(t.Window, k.Asking), TasksWindow.PlaceChipName);
        Click(chip);
        Assert.Same(chip, t.Window.OpenedMenu!.PlacementTarget);
        t.Window.OpenedMenu!.IsOpen = false;
        // The pick itself is the List's own (OpenMoveMenu, MoveTo): moved the same way the List's chip moves it.
        t.Window.Actions!.MoveTo(k.Asking, t.Sparrow);
        Assert.Equal(t.Sparrow, t.Tasks.Board.Tasks.Single(x => x.Id == k.Asking).WorkspaceId.Value);
    });

    // Task 9966ab91 ("buttons cover the workspace"), then task a5d67887 ("hovering over the task wraps text, shouldn't. put
    // the chip on the next line"): the line's buttons come out over its right end, so the chip ends the line UNDER the
    // title. With the buttons out (the selected line shows them, as the pointer does), the chip sits wholly left of them,
    // the title keeps the very width and height it had (it does not wrap anew), and the line is no taller than before.
    [Fact]
    public void The_buttons_never_cover_the_chip_and_the_title_does_not_move() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection);
        // A one-row title nearly the line's width: one row is the case where the buttons reach down into the chip's row
        // (asserted below, not assumed), and a title this long would have wrapped had it been narrowed for them.
        const string words = "Clicking on those chips should open that, the two items that are high risk or need your attention today before the lunch break";
        var id = t.Tasks.Create(words, t.Gepha, Session("s1")).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.All);
        t.Window.UpdateLayout();
        var line = t.Window.InboxLineButton(id)!;
        var height = line.ActualHeight;
        // "task-title" is TasksWindow.TitleTag, the tag the Inbox's title carries.
        var title = InboxDescendants(line).OfType<TextBlock>().Single(e => Equals(e.Tag, "task-title"));
        var oneRow = new TextBlock { Text = words, FontSize = title.FontSize, FontWeight = title.FontWeight, FontFamily = title.FontFamily };
        oneRow.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(oneRow.DesiredSize.Width <= title.ActualWidth, $"the title needs {oneRow.DesiredSize.Width} but has {title.ActualWidth}: it is not one row to start with");
        var (titleWidth, titleHeight) = (title.ActualWidth, title.ActualHeight);
        // The chip is on the next row, under the title, not at the end of the title's row.
        var chip = ButtonNamed(line, TasksWindow.PlaceChipName);
        var titleBottom = title.TranslatePoint(new Point(0, title.ActualHeight), line).Y;
        Assert.True(chip.TranslatePoint(new Point(0, chip.ActualHeight / 2), line).Y > titleBottom, "the chip is not under the title");

        selection.Select(id);
        t.Controller.Reveal();
        t.Window.UpdateLayout();
        line = t.Window.InboxLineButton(id)!;
        title = InboxDescendants(line).OfType<TextBlock>().Single(e => Equals(e.Tag, "task-title"));
        var buttons = InboxDescendants(line).OfType<FrameworkElement>().Single(e => Equals(e.Tag, TasksWindow.InboxButtonsTag));
        chip = ButtonNamed(line, TasksWindow.PlaceChipName);

        Assert.Equal(Visibility.Visible, buttons.Visibility);
        var buttonsBottom = buttons.TranslatePoint(new Point(0, buttons.ActualHeight), line).Y;
        Assert.True(chip.TranslatePoint(new Point(0, 0), line).Y < buttonsBottom, "the buttons do not reach the chip's row, so the check below proves nothing");
        var chipRight = chip.TranslatePoint(new Point(chip.ActualWidth, 0), line).X;
        var buttonsLeft = buttons.TranslatePoint(new Point(0, 0), line).X;
        Assert.True(chipRight <= buttonsLeft, $"the chip ends at {chipRight}, under the buttons that start at {buttonsLeft}");
        Assert.Equal(titleWidth, title.ActualWidth, 0.5);
        Assert.Equal(titleHeight, title.ActualHeight, 0.5);
        Assert.Equal(height, line.ActualHeight, 0.5);

        // The buttons go (the selection moves off): the chip is back at the row's right end.
        selection.Clear();
        t.Window.UpdateLayout();
        line = t.Window.InboxLineButton(id)!;
        chip = ButtonNamed(line, TasksWindow.PlaceChipName);
        Assert.True(chip.TranslatePoint(new Point(chip.ActualWidth, 0), line).X > buttonsLeft, "the chip did not go back to the row's right end");
    });

    // Task a5d67887, the other half: a two-row title puts the chip's row below the buttons, so their coming out moves
    // nothing at all, the chip included.
    [Fact]
    public void Under_a_two_row_title_the_buttons_move_nothing() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection);
        const string words = "Clicking on those chips should open that, the two items that are high risk or need your attention today before the lunch break, "
            + "and the three after it that wait on the deploy and on the answer from the other team about the release notes";
        var id = t.Tasks.Create(words, t.Gepha, Session("s1")).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.All);
        t.Window.UpdateLayout();
        var line = t.Window.InboxLineButton(id)!;
        var title = InboxDescendants(line).OfType<TextBlock>().Single(e => Equals(e.Tag, "task-title"));
        Assert.True(title.ActualHeight > title.LineHeight * 1.5, $"the title is {title.ActualHeight} tall: not two rows, so this proves nothing");
        var chip = ButtonNamed(line, TasksWindow.PlaceChipName);
        var before = (Chip: chip.TranslatePoint(new Point(0, 0), line), TitleWidth: title.ActualWidth, TitleHeight: title.ActualHeight, Line: line.ActualHeight);

        selection.Select(id);
        t.Controller.Reveal();
        t.Window.UpdateLayout();
        line = t.Window.InboxLineButton(id)!;
        title = InboxDescendants(line).OfType<TextBlock>().Single(e => Equals(e.Tag, "task-title"));
        chip = ButtonNamed(line, TasksWindow.PlaceChipName);
        var buttons = InboxDescendants(line).OfType<FrameworkElement>().Single(e => Equals(e.Tag, TasksWindow.InboxButtonsTag));

        Assert.Equal(Visibility.Visible, buttons.Visibility);
        Assert.True(chip.TranslatePoint(new Point(0, 0), line).Y >= buttons.TranslatePoint(new Point(0, buttons.ActualHeight), line).Y,
            "the chip's row is not below the buttons");
        Assert.Equal(before.Chip.X, chip.TranslatePoint(new Point(0, 0), line).X, 0.5);
        Assert.Equal(before.TitleWidth, title.ActualWidth, 0.5);
        Assert.Equal(before.TitleHeight, title.ActualHeight, 0.5);
        Assert.Equal(before.Line, line.ActualHeight, 0.5);
    });

    static IEnumerable<DependencyObject> InboxDescendants(DependencyObject node) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(node)).Select(i => VisualTreeHelper.GetChild(node, i))
            .SelectMany(child => new[] { child }.Concat(InboxDescendants(child)));

    // Task c980f8c0 ("clicking a chip should tell the session to refresh, re-fetch, etc and potentially update the status",
    // "in the inbox list as well as the task view"): the state asks the session to recheck. On a line the mark's tile, on
    // the page the tile and the state words, press Reevaluate (Reevaluations hears the task), and the line's tile does not
    // also open the page. A note has no session to ask and a finished task's tile is its Close, so neither has one.
    [Fact]
    public void The_state_asks_the_session_to_recheck_on_the_line_and_the_page() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        var heard = new List<Guid>();
        using var _ = t.Tasks.Reevaluations.Subscribe(heard.Add);
        t.Controller.Show();
        ChooseInbox(t);
        IEnumerable<Button> Rechecks(object scope) =>
            Inside(scope).OfType<Button>().Where(b => AutomationProperties.GetName(b) == TasksWindow.RecheckStateName);

        Click(Assert.Single(Rechecks(LineOf(t.Window, k.Asking))));
        Assert.Equal([k.Asking], heard);
        Assert.Null(t.Window.InboxPageContent);
        Assert.Empty(Rechecks(LineOf(t.Window, k.Done)));
        // The note is under its own tab.
        t.Window.ChooseInboxTab(InboxTab.Notes);
        Assert.Empty(Rechecks(LineOf(t.Window, k.Note)));
        t.Window.ChooseInboxTab(InboxTab.NeedsYou);

        Click(LineOf(t.Window, k.Asking));
        Assert.Equal(k.Asking, t.Window.InboxPageShown);
        var onPage = Rechecks(t.Window.InboxPageContent!).ToList();
        Assert.Equal(2, onPage.Count);
        // One recheck at a time (Deskbar task 8514ef26, TaskService.Reevaluate): a press while the last one is still on
        // its way is folded into it, so each press here comes after the session's turn for the one before has run.
        void RecheckTurnRan() { t.Tasks.TurnStarted("s3"); t.Tasks.TurnEnded("s3"); }
        onPage.ForEach(button => { RecheckTurnRan(); Click(button); });
        Assert.Equal([k.Asking, k.Asking, k.Asking], heard);
    });

    // Review finding on task c980f8c0: a tile that is neither a tick box nor a recheck (a snoozed note's moon) once gave
    // its icon two parents, which threw while the whole Inbox drew. The Snoozed filter lists it: it draws, plain.
    [Fact]
    public void A_snoozed_notes_tile_draws_without_a_recheck() => StaThread.Run(() =>
    {
        using var t = Build();
        var snoozed = t.Tasks.AddNote("Renew the passport", Maybe<Guid>.None).Value.Id;
        Assert.True(t.Tasks.Snooze(snoozed, DateTimeOffset.Now.AddDays(2)).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.Filter(TaskFilter.Snoozed);

        Assert.Equal(InboxMark.Snoozed, t.Window.InboxShown!.Lines.Single().Mark);
        Assert.DoesNotContain(Inside(LineOf(t.Window, snoozed)).OfType<Button>(),
            b => AutomationProperties.GetName(b) == TasksWindow.RecheckStateName);
    });

    // Deskbar task 929c1ed3 ("some clicks on the inbox items ... are missed"): an Inbox line that sat still opens its page
    // on a click right after a line BELOW it changed; a line that moved waits out the half second, as before.
    [Fact]
    public void An_inbox_line_that_did_not_move_opens_right_after_a_change_below_it() => StaThread.Run(() =>
    {
        var clock = ClickStart;
        using var t = Build(clickClock: () => clock);
        // Notes of one workspace, drawn one under the other in the tab on show.
        new[] { "Buy stamps", "Call the bank", "Water the plants", "Return the book" }.ToList().ForEach(title => t.Tasks.AddNote(title, t.Gepha));
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        var lines = t.Window.Keys.ToArray();
        Assert.True(lines.Length >= 3, $"{lines.Length} lines on show");
        clock = clock.AddSeconds(2);

        // The second line is snoozed and leaves its place: the line that was under it slides up into it (moved), the first
        // line stays where it was.
        Assert.True(t.Tasks.Snooze(lines[1], DateTimeOffset.Now.AddDays(2)).IsSuccess);
        Assert.Equal(lines[2], t.Window.Keys[1]);
        Click(LineOf(t.Window, lines[2]));
        Assert.Null(t.Window.InboxPageShown);
        Click(LineOf(t.Window, lines[0]));
        Assert.Equal(lines[0], t.Window.InboxPageShown);
    });

    // Deskbar task 1e599374 ("clicking the pin button does nothing, i think other do nothing too"): a line's own buttons
    // take the line's guard too. Right after a line BELOW it changed, the pin button of a line that sat still pins its
    // task; the same button on the line that slid up waits out the half second. Fails on the whole list's guard.
    [Fact]
    public void A_pin_button_on_a_line_that_did_not_move_pins_right_after_a_change_below_it() => StaThread.Run(() =>
    {
        var clock = ClickStart;
        using var t = Build(clickClock: () => clock);
        new[] { "Buy stamps", "Call the bank", "Water the plants", "Return the book" }.ToList().ForEach(title => t.Tasks.AddNote(title, t.Gepha));
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        var lines = t.Window.Keys.ToArray();
        Assert.True(lines.Length >= 3, $"{lines.Length} lines on show");
        clock = clock.AddSeconds(2);

        Assert.True(t.Tasks.Snooze(lines[1], DateTimeOffset.Now.AddDays(2)).IsSuccess);
        Assert.Equal(lines[2], t.Window.Keys[1]);
        Click(ButtonNamed(LineOf(t.Window, lines[2]), TasksWindow.PinToTopText));
        Assert.False(t.Tasks.Board.Tasks.Single(x => x.Id == lines[2]).PinnedOnTop);
        Click(ButtonNamed(LineOf(t.Window, lines[0]), TasksWindow.PinToTopText));
        Assert.True(t.Tasks.Board.Tasks.Single(x => x.Id == lines[0]).PinnedOnTop);
    });

    // Criterion 7, its list half: a click picks the task and opens its page; a double-click goes to its workspace.
    [Fact]
    public void A_click_opens_the_tasks_page_and_a_double_click_goes_there() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        Click(LineOf(t.Window, k.Asking));
        Assert.Equal(k.Asking, t.Window.InboxPageShown);
        Assert.Equal(k.Asking, selection.Current.Value);

        t.Window.Actions!.ToggleThread(k.Asking);
        PressAndClick(LineOf(t.Window, k.Done), 2);
        Assert.Contains(k.Done, t.WentTo);
    });

    // Criterion 9: the Filter sheet holds every control of the chip rows, and they narrow the Inbox; its button counts them.
    [Fact]
    public void The_filter_sheet_holds_the_chip_rows_and_they_narrow_the_inbox() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        var chips = t.Window.FilterLabels.ToArray();
        ChooseInbox(t);
        Assert.False(t.Window.InboxFilterSheetOpen);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        Assert.True(t.Window.InboxFilterSheetOpen);
        Assert.True(t.Window.FiltersInSheet);
        Assert.Equal(chips, t.Window.FilterLabels);
        foreach (var name in new[] { "Filter: Claude", "Subtasks", "Workspace filter", "Assignee filter" })
            Assert.True(HasButtonNamed(t.Window.InboxHeaderShown!, name), name);
        // "Current workspace" is the header's "This workspace | Everywhere", so the sheet leaves its box out.
        Assert.False(HasButtonNamed(t.Window.InboxHeaderShown!, "Current workspace"));

        Click(ButtonNamed(t.Window.InboxHeaderShown!, $"Filter: {chips.Single(c => c.StartsWith("Done"))}"));
        Assert.Equal([k.Done], t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.True(HasButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        Assert.Contains(Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Filter")).OfType<TextBlock>(), b => b.Text == "Filter · 1");
        // Still open: a click on a chip inside the sheet does not fold it; its button does.
        Assert.True(t.Window.InboxFilterSheetOpen);
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        Assert.False(t.Window.InboxFilterSheetOpen);
    });

    // A press outside the unfolded Filter sheet folds it (a tab, a line), and the control pressed is still there for its
    // click. A press inside it (a chip, a dropdown's button, a pick in the dropdown's menu) keeps it open, a right-click
    // never folds it, and the Filter button still toggles with one press: it folds, it does not fold and open again.
    [Fact]
    public void A_press_outside_the_filter_sheet_folds_it_and_one_inside_keeps_it() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        static void Press(UIElement at) => at.RaiseEvent(ButtonArgs(UIElement.PreviewMouseDownEvent));
        void Open()
        {
            Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
            Assert.True(t.Window.InboxFilterSheetOpen);
        }

        Open();
        Press(ButtonNamed(t.Window.InboxHeaderShown!, "Filter: Claude"));
        Press(ButtonNamed(t.Window.InboxHeaderShown!, "Workspace filter"));
        Assert.True(t.Window.InboxFilterSheetOpen);

        // The Assigned dropdown's menu is a popup: a press on its item never reaches the window (measured, a probe handler on
        // the window did not hear it), so the pick leaves the sheet unfolded.
        var menu = t.Window.OpenAssigneeFilterMenu();
        Press(menu.Items.OfType<MenuItem>().First());
        Assert.True(t.Window.InboxFilterSheetOpen);
        menu.IsOpen = false;
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

        // The Filter button: its press folds nothing by itself, its click folds the sheet once.
        Press(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        Assert.True(t.Window.InboxFilterSheetOpen);
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        Assert.False(t.Window.InboxFilterSheetOpen);

        // A right-click never folds it: its menu opens on its release, from the line it went down on.
        Open();
        t.Window.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right) { RoutedEvent = UIElement.PreviewMouseDownEvent });
        Assert.True(t.Window.InboxFilterSheetOpen);

        // Outside: a tab's press folds it.
        Press(ButtonNamed(t.Window.InboxHeaderShown!, "Needs you"));
        Assert.False(t.Window.InboxFilterSheetOpen);

        // And so does a line's, which is still there to take its click.
        Open();
        Press(LineOf(t.Window, k.Asking));
        Assert.False(t.Window.InboxFilterSheetOpen);
        Click(LineOf(t.Window, k.Asking));
        Assert.Equal(k.Asking, t.Window.InboxPageShown);
    });

    // Task e11a8854 ("it should be clear that there's a filter applied when it's collapsed"): with the sheet folded, a
    // filter that hides tasks shows as a chip under the header, the cards it shrinks say "of N", and the chip's × turns
    // it off. The Claude switch hides the note (no session), so Notes reads "0 of 1". The unfolded sheet shows the
    // filters itself, so the row goes while it is open.
    [Fact]
    public void A_folded_filter_sheet_names_the_filters_that_hide_tasks() => StaThread.Run(() =>
    {
        const string chip = "Clear filter: tasks with a Claude session";
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Assert.False(HasButtonNamed(t.Window.InboxHeaderShown!, chip));

        t.Window.Actions!.FilterClaude(ClaudeSessionFilter.Any);

        Assert.DoesNotContain(k.Note, t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.True(HasButtonNamed(t.Window.InboxHeaderShown!, chip));
        Assert.Contains(Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Notes")).OfType<TextBlock>(), b => b.Text == "of 1");
        Assert.Contains(Inside(t.Window.InboxHeaderShown!).OfType<TextBlock>(), b => b.Text.StartsWith("· ") && b.Text.EndsWith(" hidden"));

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        Assert.False(HasButtonNamed(t.Window.InboxHeaderShown!, chip));
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));

        Click(ButtonNamed(t.Window.InboxHeaderShown!, chip));
        Assert.Equal(ClaudeSessionFilter.Off, t.Window.ClaudeFilterOn);
        Assert.Contains(k.Note, t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.False(HasButtonNamed(t.Window.InboxHeaderShown!, chip));
        Assert.DoesNotContain(Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Notes")).OfType<TextBlock>(), b => b.Text.StartsWith("of "));
    });

    // "This workspace | Everywhere" is the Current workspace checkbox, same memory.
    [Fact]
    public void This_workspace_and_everywhere_are_the_current_workspace_switch() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "This workspace"));
        Assert.True(t.Window.CurrentWorkspaceOn);
        Assert.True(t.Harness.Manager.State.TasksPanel!.CurrentWorkspace);
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Everywhere"));
        Assert.False(t.Window.CurrentWorkspaceOn);
    });

    // Task 6f96cb6e: the scope buttons are named after where you are, the workspace in front and, while it is in one, its
    // group. The group button shows the tasks of every workspace in the group, and a fresh open keeps it.
    [Fact]
    public void The_scope_buttons_name_the_workspace_and_its_group() => StaThread.Run(() =>
    {
        using var t = Build();
        var group = t.Harness.Manager.CreateGroup("IAM.GE", t.Sparrow).Value.Id;
        Assert.True(t.Harness.Manager.MoveIntoGroup(t.Gepha, group).IsSuccess);
        var sparrow = t.Tasks.AddNote("Sparrow note", t.Sparrow).Value.Id;
        var gepha = t.Tasks.AddNote("GEPHA note", t.Gepha).Value.Id;
        var free = t.Tasks.AddNote("Free note", Maybe<Guid>.None).Value.Id;
        SwitchTo(t, t.Sparrow);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);

        Assert.Equal("Sparrow", TextOf(ButtonNamed(t.Window.InboxHeaderShown!, "This workspace")));
        Assert.Equal("IAM.GE", TextOf(ButtonNamed(t.Window.InboxHeaderShown!, "This group")));
        // Under Everywhere a switch moves no line, and the names follow all the same (the Inbox's redraw signature).
        SwitchTo(t, t.Gepha);
        Assert.Equal("GEPHA", TextOf(ButtonNamed(t.Window.InboxHeaderShown!, "This workspace")));
        SwitchTo(t, t.Sparrow);
        Assert.Equal("Sparrow", TextOf(ButtonNamed(t.Window.InboxHeaderShown!, "This workspace")));

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "This group"));
        Assert.True(t.Harness.Manager.State.TasksPanel!.CurrentGroup);
        Assert.False(t.Harness.Manager.State.TasksPanel!.CurrentWorkspace);
        var shown = t.Window.InboxShown!.Lines.Select(l => l.Id).ToArray();
        Assert.Contains(sparrow, shown);
        Assert.Contains(gepha, shown);
        Assert.DoesNotContain(free, shown);

        // A workspace that stands alone has no group button, and the group choice shows its own tasks meanwhile.
        Assert.True(t.Harness.Manager.LeaveGroup(t.Gepha).IsSuccess);
        SwitchTo(t, t.Gepha);
        Assert.Equal("GEPHA", TextOf(ButtonNamed(t.Window.InboxHeaderShown!, "This workspace")));
        Assert.False(HasButtonNamed(t.Window.InboxHeaderShown!, "This group"));
        Assert.Equal([gepha], t.Window.InboxShown!.Lines.Select(l => l.Id).Where(id => id == sparrow || id == gepha || id == free));
    });

    // Deskbar task 314d905f, Petre: "when selecting a workspace group, i want it to only show me the tasks that are waiting on
    // others in that workspace group. and maybe the ones that are pinned as well". With others and Pinned used to list every
    // workspace's tasks whatever the switch said. Everywhere still lists them all, and the other filters still hide no pin.
    [Fact]
    public void A_workspace_or_group_shows_only_its_own_pinned_and_with_others_tasks() => StaThread.Run(() =>
    {
        using var t = Build();
        var group = t.Harness.Manager.CreateGroup("IAM.GE", t.Sparrow).Value.Id;
        var pinnedHere = t.Tasks.AddNote("Pinned in Sparrow", t.Sparrow).Value.Id;
        var pinnedThere = t.Tasks.AddNote("Pinned in GEPHA", t.Gepha).Value.Id;
        var pinnedNowhere = t.Tasks.AddNote("Pinned in no workspace", Maybe<Guid>.None).Value.Id;
        new[] { pinnedHere, pinnedThere, pinnedNowhere }.ToList().ForEach(id => Assert.True(t.Tasks.PinOnTop(id, true).IsSuccess));
        // A thread with someone pins its task, and a question on it puts it under With others.
        Guid WithOthers(string title, Guid workspace, string session, int number)
        {
            var id = t.Tasks.Create(title, workspace, Session(session)).Value.Id;
            Assert.True(t.Tasks.AddIssue(id, new IssueLink("octo-org", "stock", number), IssueSide.Picked).IsSuccess);
            Assert.True(t.Tasks.Ask(id, "Merge it?").IsSuccess);
            return id;
        }
        var othersHere = WithOthers("A colleague waits, Sparrow", t.Sparrow, "s-here", 1);
        var othersThere = WithOthers("A colleague waits, GEPHA", t.Gepha, "s-there", 2);
        SwitchTo(t, t.Sparrow);
        t.Controller.Show();
        ChooseInbox(t);
        Guid[] Under(InboxSection section) => t.Window.InboxShown!.Lines.Where(l => l.Section == section).Select(l => l.Id).Order().ToArray();
        void Holds(Guid[] others, Guid[] pinned)
        {
            Assert.Equal(others.Order().ToArray(), Under(InboxSection.WithOthers));
            Assert.Equal(pinned.Order().ToArray(), Under(InboxSection.Pinned));
        }

        Holds([othersHere, othersThere], [pinnedHere, pinnedThere, pinnedNowhere]);

        // The group holds only Sparrow so far, then GEPHA too; the task on no workspace is in neither.
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "This group"));
        Holds([othersHere], [pinnedHere]);
        Assert.True(t.Harness.Manager.MoveIntoGroup(t.Gepha, group).IsSuccess);
        SwitchTo(t, t.Gepha);
        Holds([othersHere, othersThere], [pinnedHere, pinnedThere]);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "This workspace"));
        Holds([othersThere], [pinnedThere]);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Everywhere"));
        Holds([othersHere, othersThere], [pinnedHere, pinnedThere, pinnedNowhere]);
    });

    // "By workspace" in the Filter sheet (task 522f234d, "make grouping by workspace in the tasks optional"). Ticked by
    // default, the grouping task 5fbb78ea shipped: under Everywhere a section's lines are in runs by workspace. Unticked,
    // they keep the List's order with no group set, so no workspace caption is drawn; the Filter button counts it, and the
    // choice is saved, so a fresh open keeps it. Three notes, Sparrow, GEPHA, Sparrow, added in that order: whichever way
    // the List orders new notes, ungrouped the two Sparrow ones have the GEPHA one between them, and grouped they do not.
    [Fact]
    public void The_by_workspace_checkbox_turns_the_inbox_grouping_off_and_on() => StaThread.Run(() =>
    {
        using var t = Build();
        var first = t.Tasks.AddNote("Sparrow one", t.Sparrow).Value.Id;
        var middle = t.Tasks.AddNote("GEPHA one", t.Gepha).Value.Id;
        var last = t.Tasks.AddNote("Sparrow two", t.Sparrow).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        Guid[] Notes() => t.Window.InboxShown!.Lines.Select(l => l.Id).Where(id => id == first || id == middle || id == last).ToArray();
        bool SparrowsApart() => Notes() is var notes && notes[1] == middle;

        Assert.True(t.Window.ByWorkspaceOn);
        Assert.False(SparrowsApart());
        Assert.All(t.Window.InboxShown!.Lines, l => Assert.NotNull(l.Group));

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "By workspace"));
        Assert.False(t.Window.ByWorkspaceOn);
        Assert.Equal("unchecked", AutomationProperties.GetItemStatus(ButtonNamed(t.Window.InboxHeaderShown!, "By workspace")));
        Assert.True(SparrowsApart());
        Assert.All(t.Window.InboxShown!.Lines, l => Assert.Null(l.Group));
        Assert.Contains(Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Filter")).OfType<TextBlock>(), b => b.Text == "Filter · 1");
        Assert.True(t.Harness.Manager.State.TasksPanel?.UngroupWorkspaces);

        // Under "This workspace" the box still shows, but it changes nothing there, so the Filter button does not count it.
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "This workspace"));
        Assert.True(HasButtonNamed(t.Window.InboxHeaderShown!, "By workspace"));
        Assert.Contains(Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Filter")).OfType<TextBlock>(), b => b.Text == "Filter");
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Everywhere"));

        t.Controller.Hide();
        t.Controller.Show();
        Assert.False(t.Window.ByWorkspaceOn);
        Assert.True(SparrowsApart());

        if (!t.Window.InboxFilterSheetOpen) Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "By workspace"));
        Assert.True(t.Window.ByWorkspaceOn);
        Assert.False(SparrowsApart());
    });

    // Folding a workspace (task 3bec9b6d, "ability to collapse workspaces"): a click on a workspace's caption hides its
    // lines (not drawn, not keys) and leaves the caption with its full count and a "collapsed" status; the fold is saved,
    // so a fresh open keeps it, and a second click shows the lines again.
    [Fact]
    public void A_workspace_caption_folds_its_lines_and_the_fold_is_kept() => StaThread.Run(() =>
    {
        using var t = Build();
        var first = t.Tasks.AddNote("Sparrow one", t.Sparrow).Value.Id;
        var gepha = t.Tasks.AddNote("GEPHA one", t.Gepha).Value.Id;
        var last = t.Tasks.AddNote("Sparrow two", t.Sparrow).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        Button Caption(string name) =>
            Inside(t.Window).OfType<Button>().Single(b => Equals(b.Tag, "task-group") && AutomationProperties.GetName(b) == name);
        bool Drawn(Guid id) => Inside(t.Window).OfType<Button>().Any(b => b.Tag is Guid tag && tag == id);

        Assert.Equal("expanded", AutomationProperties.GetItemStatus(Caption("Sparrow")));
        Assert.True(Drawn(first) && Drawn(last));
        // At the caption's left edge, not centred in it (task 86b4716c): the name starts within the chevron's and the dot's
        // room of the button's left, however wide the panel is.
        t.Window.UpdateLayout();
        var sparrow = Caption("Sparrow");
        var label = Inside(sparrow).OfType<TextBlock>().First(b => b.Text == "Sparrow");
        Assert.InRange(label.TranslatePoint(new Point(0, 0), sparrow).X, 0, 40);
        Assert.True(sparrow.ActualWidth > 200, $"the caption spans the panel, {sparrow.ActualWidth} DIP");

        Click(Caption("Sparrow"));
        Assert.Equal("collapsed", AutomationProperties.GetItemStatus(Caption("Sparrow")));
        Assert.False(Drawn(first) || Drawn(last));
        Assert.True(Drawn(gepha));
        Assert.DoesNotContain(first, t.Window.Keys);
        Assert.Contains(gepha, t.Window.Keys);
        Assert.Contains(Inside(Caption("Sparrow")).OfType<TextBlock>(), b => b.Text == "2");
        // Folded, the caption says what is behind it, section by section (task f99d70e7).
        Assert.Contains(Inside(Caption("Sparrow")).OfType<TextBlock>(), b => b.Text == "Someday 2");
        Assert.Equal([t.Sparrow], t.Harness.Manager.State.InboxFoldedWorkspaces);

        t.Controller.Hide();
        t.Controller.Show();
        t.Window.ChooseInboxTab(InboxTab.Notes);
        Assert.Equal("collapsed", AutomationProperties.GetItemStatus(Caption("Sparrow")));
        Assert.False(Drawn(first));

        Click(Caption("Sparrow"));
        Assert.True(Drawn(first) && Drawn(last));
        Assert.Empty(t.Harness.Manager.State.InboxFoldedWorkspaces);
    });

    // Deskbar task f61c239a, Petre: "give the "with other" section a collapse option". A click on the caption hides the
    // section's lines on every tab and keeps the caption with its count; Pinned below it stays. The fold survives a fresh
    // open and the open page of one of its tasks, and a second click shows the lines again.
    [Fact]
    public void The_with_others_caption_folds_its_lines_and_the_fold_is_kept() => StaThread.Run(() =>
    {
        using var t = Build();
        // A thread with someone pins its task, and a question on it puts it under With others.
        var others = t.Tasks.Create("A colleague waits", t.Sparrow, Session("s-others")).Value.Id;
        Assert.True(t.Tasks.AddIssue(others, new IssueLink("octo-org", "stock", 1), IssueSide.Picked).IsSuccess);
        Assert.True(t.Tasks.Ask(others, "Merge it?").IsSuccess);
        var pinned = t.Tasks.AddNote("Pinned", t.Sparrow).Value.Id;
        Assert.True(t.Tasks.PinOnTop(pinned, true).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.All);
        Button Caption() =>
            Inside(t.Window).OfType<Button>().Single(b => Equals(b.Tag, "task-group") && AutomationProperties.GetName(b) == "With others");
        bool Drawn(Guid id) => Inside(t.Window).OfType<Button>().Any(b => b.Tag is Guid tag && tag == id);

        Assert.Equal("expanded", AutomationProperties.GetItemStatus(Caption()));
        Assert.True(Drawn(others) && Drawn(pinned));

        Click(Caption());
        Assert.Equal("collapsed", AutomationProperties.GetItemStatus(Caption()));
        Assert.False(Drawn(others));
        Assert.True(Drawn(pinned));
        Assert.DoesNotContain(others, t.Window.Keys);
        Assert.Contains(Inside(Caption()).OfType<TextBlock>(), b => b.Text == "1");
        t.Window.ChooseInboxTab(InboxTab.NeedsYou);
        Assert.False(Drawn(others));

        t.Controller.Hide();
        t.Controller.Show();
        Assert.Equal("collapsed", AutomationProperties.GetItemStatus(Caption()));
        t.Controller.ShowTask(others);
        Assert.Equal(others, t.Window.InboxPageShown);
        Assert.Equal([InboxWorkspaceGroups.WithOthersKey], t.Harness.Manager.State.InboxFoldedWorkspaces);
        Click(ButtonNamed(t.Window.InboxPageContent!, TasksWindow.InboxPageBackText));
        Assert.Equal("collapsed", AutomationProperties.GetItemStatus(Caption()));
        Assert.False(Drawn(others));

        Click(Caption());
        Assert.True(Drawn(others));
        Assert.Empty(t.Harness.Manager.State.InboxFoldedWorkspaces);
    });

    // "Open in windows" in the Filter sheet (task 2d8215a1, Petre: "open tasks separately from the inbox, not inside it;
    // as an option, unchecked by default"). Unticked by default, and a line's click opens the page as before. Ticked, a
    // line's click opens the task's own window and the panel stays on its list with the line picked; the bar's click
    // (OpenTask), a Stats line and "Open parent" go to windows too, Stats staying on show. The Filter button does not count
    // it, the choice survives a fresh open, and "Show in the tasks panel" (ShowTask) still opens the page in the panel.
    [Fact]
    public void The_open_in_windows_checkbox_opens_tasks_in_their_own_windows() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection, workingOf: _ => 1);
        var k = InboxTasks(t);
        var parent = t.Tasks.AddNote("Parent brief", t.Sparrow).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);
        try
        {
            // Unticked by default: today's page.
            Assert.False(t.Window.InWindowsOn);
            Click(LineOf(t.Window, k.Asking));
            Assert.Equal(k.Asking, t.Window.InboxPageShown);
            Assert.False(t.Controller.HasWindow(k.Asking));
            Assert.True(t.Window.Press(Key.Escape, ModifierKeys.None));
            Assert.Null(t.Window.InboxPageShown);

            Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
            Click(ButtonNamed(t.Window.InboxHeaderShown!, "Open in windows"));
            Assert.True(t.Window.InWindowsOn);
            Assert.Equal("checked", AutomationProperties.GetItemStatus(ButtonNamed(t.Window.InboxHeaderShown!, "Open in windows")));
            Assert.True(t.Harness.Manager.State.TasksPanel?.TasksInWindows);
            Assert.Contains(Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Filter")).OfType<TextBlock>(), b => b.Text == "Filter");

            // A line's click: its window, the list kept, the line picked.
            Click(LineOf(t.Window, k.Asking));
            Assert.True(t.Controller.HasWindow(k.Asking));
            Assert.Null(t.Window.InboxPageShown);
            Assert.Equal(k.Asking, selection.Current.GetValueOrDefault());
            // The manager's "current task" is the task window used last, as no page is open (OpenInboxPage).
            Assert.Equal(k.Asking, t.Controller.OpenInboxPage.GetValueOrDefault());

            // The bar's click and "Open parent": windows too, and the panel shows no page.
            t.Controller.OpenTask(k.Working);
            Assert.True(t.Controller.HasWindow(k.Working));
            t.Controller.OpenParent(parent);
            Assert.True(t.Controller.HasWindow(parent));
            Assert.Null(t.Window.InboxPageShown);

            // A Stats line: its window, and Stats stays on show.
            t.Window.Actions!.ShowStats!();
            t.Controller.OpenFromStats(k.Note);
            Assert.True(t.Controller.HasWindow(k.Note));
            Assert.Null(t.Window.InboxShown);
            t.Window.Actions!.ShowInbox!(true);

            // Kept across a fresh open.
            t.Controller.Hide();
            t.Controller.Show();
            Assert.True(t.Window.InWindowsOn);

            // "Show in the tasks panel" asks for the panel by name: the page, as before.
            t.Controller.ShowTask(k.Working);
            Assert.Equal(k.Working, t.Window.InboxPageShown);
            Assert.Equal(k.Working, t.Controller.OpenInboxPage.GetValueOrDefault());

            // With a page in the panel, "Open parent" stays in the panel too, like the page's other links.
            t.Controller.OpenParent(parent);
            Assert.Equal(parent, t.Window.InboxPageShown);
        }
        finally
        {
            new[] { k.Asking, k.Working, k.Note, parent }.ToList().ForEach(id => t.Controller.WindowOf(id)?.CloseForGood());
        }
    });

    // The Inbox's Filter sheet has "Claude lines on the bar" (task a0dabf4c): unticked by default, and ticking it saves
    // TasksPanelState.ClaudeLinesOnBar and redraws the box ticked. The test harness's store starts with the lines ON, to
    // keep the bar's older tests in the old look, so this test saves the real default first.
    [Fact]
    public void The_claude_lines_on_the_bar_checkbox_is_off_by_default_and_saves_when_ticked() => StaThread.Run(() =>
    {
        using var t = Build();
        Assert.True(t.Harness.Manager.SaveTasksPanel(TasksPanelState.Default with { Inbox = true }).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        Assert.False(TasksPanelState.Default.ClaudeLinesOnBar);
        Assert.False(t.Window.ClaudeLinesOn);
        Assert.Equal("unchecked", AutomationProperties.GetItemStatus(ButtonNamed(t.Window.InboxHeaderShown!, TasksWindow.ClaudeLinesBoxText)));

        t.Controller.ShowClaudeLinesOnBar(true);
        Assert.True(t.Harness.Manager.State.TasksPanel?.ClaudeLinesOnBar);
        Assert.True(t.Window.ClaudeLinesOn);
        Assert.Equal("checked", AutomationProperties.GetItemStatus(ButtonNamed(t.Window.InboxHeaderShown!, TasksWindow.ClaudeLinesBoxText)));
    });

    // An add box's task the usage reserve's No kept unstarted (task b120db86) is shown in the panel, on its page
    // (TasksBoard.ShowAddedTask, ClaudeTaskSeams.ShowHeldTask), and no window opens, whatever "Open in windows" says. It was
    // the task's own window by default until task bb7c200c, when a start stopped opening anything and Manage's "Open a
    // started task in its own window" (task bf20f870) went with it.
    [Fact]
    public void An_added_task_held_at_the_reserve_shows_in_the_panel_and_opens_no_window() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        try
        {
            Assert.True(t.Controller.ShowAddedTask(k.Working).IsSuccess);
            Assert.False(t.Controller.HasWindow(k.Working));
            Assert.Equal(k.Working, t.Window.InboxPageShown);
            Assert.True(t.Window.Press(Key.Escape, ModifierKeys.None));
            if (!t.Window.InboxFilterSheetOpen) Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
            Click(ButtonNamed(t.Window.InboxHeaderShown!, "Open in windows"));
            Assert.True(t.Window.InWindowsOn);
            Assert.True(t.Controller.ShowAddedTask(k.Note).IsSuccess);
            Assert.False(t.Controller.HasWindow(k.Note));
            Assert.Equal(k.Note, t.Window.InboxPageShown);
            // A task gone from the board is a failure and shows nothing.
            Assert.True(t.Controller.ShowAddedTask(Guid.NewGuid()).IsFailure);
        }
        finally
        {
            new[] { k.Asking, k.Working, k.Note }.ToList().ForEach(id => t.Controller.WindowOf(id)?.CloseForGood());
        }
    });

    // Criterion 12: Snooze from a line hides the task; Snoozed in Filter lists it, and it can be woken.
    [Fact]
    public void Snooze_from_a_line_hides_it_and_snoozed_lists_and_wakes_it() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);

        Click(ButtonNamed(LineOf(t.Window, k.Note), "Snooze"));
        var first = t.Window.OpenedMenu!.Items.OfType<MenuItem>().First(i => i.IsEnabled);
        first.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        t.Window.OpenedMenu!.IsOpen = false;
        // Gone from Notes; since Deskbar task 6dd66a82 its line waits at the bottom of All, under Snoozed, and nowhere else.
        Assert.DoesNotContain(k.Note, t.Window.InboxShown!.In(InboxTab.Notes).Select(l => l.Id));
        Assert.Equal((InboxSection.Snoozed, k.Note), t.Window.InboxShown!.In(InboxTab.All).Select(l => (l.Section, l.Id)).Last());

        t.Controller.Filter(TaskFilter.Snoozed);
        Assert.False(t.Window.InboxShown!.Tabbed);
        Assert.Equal([k.Note], DrawnInboxLines(t));
        Assert.Equal(InboxMark.Snoozed, t.Window.InboxShown!.Lines.Single().Mark);
        t.Window.Actions!.Wake!(k.Note);
        t.Controller.Filter(TaskFilter.Open);
        Assert.Contains(k.Note, t.Window.InboxShown!.In(InboxTab.Notes).Select(l => l.Id));
    });

    // Criterion 13: every state mark has a shape of its own, so the screen in grey still tells them apart.
    [Fact]
    public void The_state_marks_differ_by_shape()
    {
        var shapes = Enum.GetValues<InboxMark>().Select(InboxMarks.ShapeOf).ToArray();
        Assert.Equal(shapes.Length, shapes.Distinct().Count());
    }

    // Waits for merge, through the panel's own wiring: an in-progress Claude task, nothing asked, no turn running, is idle
    // until GitHub's answer says its pull request is open (TaskService.Arrived, as RunningChangeWatch hands it over), then
    // waits for merge under the Claude tab's "Waiting for merge", in a quiet ink, and once it is merged wears the green merged
    // mark (task 4eb1c69b) under Idle, since its change does not run yet.
    [Fact]
    public void A_task_whose_pull_request_is_open_waits_for_merge_then_shows_merged() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        var id = t.Tasks.Create("Contributor change", t.Gepha, Session("s1")).Value.Id;
        var pr = new PullRequestLink("Example", "shop", 41);
        t.Tasks.AddPullRequest(id, pr);
        var build = new RunningBuild("Example", "Deskbar", "2.6.23", new string('a', 40));
        t.Controller.Show();
        ChooseInbox(t);
        InboxLine Line() => t.Window.InboxShown!.Lines.Single(l => l.Id == id);
        Assert.Equal(InboxMark.Idle, Line().Mark);

        t.Tasks.Arrived(build, new Dictionary<string, PullRequestArrival> { [pr.Key] = new(PullRequestState.Open, false) });

        Assert.Equal((InboxSection.WaitingForMerge, InboxTab.Claude, InboxMark.WaitsForMerge), (Line().Section, Line().Tab, Line().Mark));
        Assert.Equal("Waits for merge", InboxMarks.WordsOf(InboxMark.WaitsForMerge));
        Assert.NotSame(InboxLook.Amber, InboxMarks.InkOf(InboxMark.WaitsForMerge));

        t.Tasks.Arrived(build, new Dictionary<string, PullRequestArrival> { [pr.Key] = new(PullRequestState.Merged, false) });

        // Merged and not running yet (task 4eb1c69b): the green merged glyph, still in the Idle section.
        Assert.Equal((InboxSection.Idle, InboxMark.MergedNotRunning), (Line().Section, Line().Mark));
        Assert.Same(InboxLook.Green, InboxMarks.InkOf(InboxMark.MergedNotRunning));
    });

    // THE "WAITING FOR MERGE" CHIP (Deskbar task 4d890f8c). Two tasks whose pull request is open, one whose pull request
    // merged, an idle one with none and a note: only the first two carry the mark, so only they are kept by the chip, and
    // its number is the Claude tab's section's. Neither is pinned or nested, so the two counts are comparable.
    static (Guid First, Guid Second, Guid Merged, Guid Idle, Guid Note) MergeTasks(Board t)
    {
        var first = t.Tasks.Create("Contributor change", t.Gepha, Session("s1")).Value.Id;
        var second = t.Tasks.Create("Second change", t.Gepha, Session("s2")).Value.Id;
        var merged = t.Tasks.Create("Landed change", t.Gepha, Session("s3")).Value.Id;
        var idle = t.Tasks.Create("Read the extension", t.Gepha, Session("s4")).Value.Id;
        var note = t.Tasks.AddNote("Book the dentist", Maybe<Guid>.None).Value.Id;
        var open = new PullRequestLink("Example", "shop", 41);
        var openToo = new PullRequestLink("Example", "shop", 42);
        var landed = new PullRequestLink("Example", "shop", 43);
        t.Tasks.AddPullRequest(first, open);
        t.Tasks.AddPullRequest(second, openToo);
        t.Tasks.AddPullRequest(merged, landed);
        t.Tasks.Arrived(new RunningBuild("Example", "Deskbar", "2.6.23", new string('a', 40)), new Dictionary<string, PullRequestArrival>
        {
            [open.Key] = new(PullRequestState.Open, false),
            [openToo.Key] = new(PullRequestState.Open, false),
            [landed.Key] = new(PullRequestState.Merged, false),
        });
        return (first, second, merged, idle, note);
    }

    const string MergeChip = "Filter: Waiting for merge";

    [Fact]
    public void The_waiting_for_merge_chip_keeps_the_marked_tasks_counts_them_and_is_kept() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        var k = MergeTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        var all = t.Window.InboxShown!.Lines.Select(l => l.Id).Order().ToArray();

        // Off: nothing is hidden, the chip's number is the section's, and its state reads without colour.
        var section = t.Window.InboxShown!.Lines.Count(l => l.Section == InboxSection.WaitingForMerge);
        Assert.Equal(2, section);
        Assert.Equal($"Waiting for merge {section}", t.Window.WaitingForMergeLabel);
        Assert.False(t.Window.WaitingForMergeOn);
        Assert.Equal("unchecked", AutomationProperties.GetItemStatus(ButtonNamed(t.Window.InboxHeaderShown!, MergeChip)));
        Assert.Equal("Only the tasks whose pull request is open and waits for a merge, with nothing asked of you. Kept when the panel opens again",
            ButtonNamed(t.Window.InboxHeaderShown!, MergeChip).ToolTip);
        Assert.Equal(all, t.Window.InboxShown!.Lines.Select(l => l.Id).Order().ToArray());

        Click(ButtonNamed(t.Window.InboxHeaderShown!, MergeChip));
        Assert.True(t.Window.WaitingForMergeOn);
        Assert.Equal("checked", AutomationProperties.GetItemStatus(ButtonNamed(t.Window.InboxHeaderShown!, MergeChip)));
        Assert.Equal(new[] { k.First, k.Second }.Order().ToArray(), t.Window.InboxShown!.Lines.Select(l => l.Id).Order().ToArray());
        Assert.All(t.Window.InboxShown!.Lines, l => Assert.Equal(InboxMark.WaitsForMerge, l.Mark));
        Assert.Equal("Waiting for merge 2", t.Window.WaitingForMergeLabel);
        Assert.True(t.Harness.Manager.State.TasksPanel!.WaitingForMergeOnly);
        Assert.Contains(Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Filter")).OfType<TextBlock>(), b => b.Text == "Filter · 1");

        // Kept across a fresh open.
        t.Controller.Hide();
        t.Controller.Show();
        Assert.True(t.Window.WaitingForMergeOn);
        Assert.Equal(new[] { k.First, k.Second }.Order().ToArray(), t.Window.InboxShown!.Lines.Select(l => l.Id).Order().ToArray());

        // It combines with the other filters: Done holds none of these, and the chip says so.
        t.Controller.Filter(TaskFilter.Done);
        Assert.Empty(t.Window.InboxShown!.Lines);
        Assert.Equal("Waiting for merge 0", t.Window.WaitingForMergeLabel);
        t.Controller.Filter(TaskFilter.Open);

        // A click on it while it is on turns it off, and the saved copy follows.
        if (!t.Window.InboxFilterSheetOpen) Click(ButtonNamed(t.Window.InboxHeaderShown!, "Filter"));
        Click(ButtonNamed(t.Window.InboxHeaderShown!, MergeChip));
        Assert.False(t.Window.WaitingForMergeOn);
        Assert.False(t.Harness.Manager.State.TasksPanel!.WaitingForMergeOnly);
        Assert.Equal(all, t.Window.InboxShown!.Lines.Select(l => l.Id).Order().ToArray());
    });

    // The chip goes by the task's mark wherever the line is drawn: a pinned task, drawn under Pinned and not under the
    // section, is still counted and shown.
    [Fact]
    public void The_waiting_for_merge_chip_shows_a_pinned_task_the_section_does_not_list() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        var k = MergeTasks(t);
        t.Tasks.PinOnTop(k.First, true);
        t.Controller.Show();
        ChooseInbox(t);
        Assert.Equal(InboxSection.Pinned, t.Window.InboxShown!.Lines.Single(l => l.Id == k.First).Section);
        Assert.Equal(1, t.Window.InboxShown!.Lines.Count(l => l.Section == InboxSection.WaitingForMerge));

        t.Window.Actions!.FilterWaitingForMerge!(true);

        Assert.Equal(new[] { k.First, k.Second }.Order().ToArray(), t.Window.InboxShown!.Lines.Select(l => l.Id).Order().ToArray());
        Assert.Equal("Waiting for merge 2", t.Window.WaitingForMergeLabel);
    });

    // Deskbar task 5602b339: a task running on a paired server carries that server's chip on its line, and a click on it
    // lists only the tasks running there (TasksBoard.ShowOnServer), named under the folded sheet with a × that clears it.
    // The same server again shows every task. The machine's name is unknown here (no machineOf), so it reads "the server".
    [Fact]
    public void A_server_chip_lists_only_the_tasks_running_on_that_server() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        var k = InboxTasks(t);
        var server = Guid.NewGuid();
        var hosted = t.Tasks.Create("Runs on the server", t.Gepha, Session("s-hosted") with { Host = server }).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);
        // The Inbox draws only the shown tab's lines, and a task with a live session sits on Claude.
        t.Window.ChooseInboxTab(InboxTab.Claude);
        const string clear = "Clear filter: tasks running on the server";
        Assert.Contains(k.Idle, t.Window.InboxShown!.Lines.Select(l => l.Id));
        // The hosted task has no question, so its line is on the Claude tab; the panel opens on Needs you while
        // InboxTasks puts a task there, and only the chosen tab's lines are drawn.
        t.Window.ChooseInboxTab(InboxTab.Claude);

        // Only the hosted task's line has the chip.
        var chips = Inside(t.Window).OfType<Button>().Where(b => AutomationProperties.GetName(b) == TasksWindow.HostChipName).ToArray();
        Assert.Single(chips);
        Assert.Equal("Runs on the server. Click to list only the tasks running there.", chips[0].ToolTip);
        // And only its line wears the server's cyan ring, with no fill of its own (Deskbar task 01a5a5b8), on the line's
        // inner border so the hover face and the selection fill, both on the button, never cover it.
        var hostedFrame = (Border)t.Window.InboxLineButton(hosted)!.Content;
        Assert.Same(InboxLook.ServerRing, hostedFrame.BorderBrush);
        Assert.Equal(new Thickness(1), hostedFrame.BorderThickness);
        Assert.Null(hostedFrame.Background);
        Assert.Equal(new Thickness(0), ((Border)t.Window.InboxLineButton(k.Idle)!.Content).BorderThickness);

        Click(chips[0]);
        Assert.Equal([hosted], t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.True(HasButtonNamed(t.Window.InboxHeaderShown!, clear));

        // The same server again: every task back.
        t.Controller.ShowOnServer(server);
        Assert.Contains(k.Idle, t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.False(HasButtonNamed(t.Window.InboxHeaderShown!, clear));

        // The × clears it too, and a fresh open never keeps it.
        t.Controller.ShowOnServer(server);
        Click(ButtonNamed(t.Window.InboxHeaderShown!, clear));
        Assert.Contains(k.Idle, t.Window.InboxShown!.Lines.Select(l => l.Id));
        t.Controller.ShowOnServer(server);
        t.Controller.Hide();
        t.Controller.Show();
        Assert.Contains(k.Idle, t.Window.InboxShown!.Lines.Select(l => l.Id));
    });

    // Deskbar task f5789254 ("put this at the top of the chat as well, bright, everywhere"): a task running on a paired
    // server names that server in its page's docked header too, in the bright cyan chip, and a click there lists only the
    // tasks running on it, as the line's chip does. A task running on this PC has no chip in its header.
    [Fact]
    public void A_task_running_on_a_server_names_it_bright_at_the_top_of_its_page() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        var k = InboxTasks(t);
        var server = Guid.NewGuid();
        var hosted = t.Tasks.Create("Runs on the server", t.Gepha, Session("s-hosted") with { Host = server }).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);

        t.Controller.ShowTask(hosted);
        Assert.Equal(hosted, t.Window.InboxPageShown);
        var chip = Assert.Single(Inside(t.Window.InboxPage).OfType<Button>(), b => Equals(b.Tag, TasksWindow.PageServerChipTag));
        Assert.Equal(TasksWindow.HostChipName, AutomationProperties.GetName(chip));
        Assert.Equal("Runs on the server. Click to move it to another machine, or to list the tasks running there.", chip.ToolTip);
        // Named once in the header row (Deskbar task d0db52bd, "two chips"): the machine chip beside the workspace chip does
        // not repeat it. Scoped to the chip's own row, since the session line in the thread below has its own server chip.
        Assert.Single(Inside((FrameworkElement)chip.Parent).OfType<FrameworkElement>(), e => AutomationProperties.GetName(e) == TasksWindow.HostChipName);
        // Bright: the pill's face is the cyan tint, its words the cyan (InboxLook.ServerCyan).
        Assert.Contains(Inside(chip).OfType<Border>(), b => b.Background == InboxLook.ServerFill && b.BorderBrush == InboxLook.ServerCyan);
        Assert.Contains(Inside(chip).OfType<TextBlock>(), b => b.Foreground == InboxLook.ServerCyan);

        // A click opens the machine menu (Deskbar task d2788f42); its last item is the filter the click used to make alone.
        Click(chip);
        var menu = Assert.IsType<ContextMenu>(t.Window.OpenedMenu);
        ClickMenuItem(menu, TasksWindow.ListOnServerText("the server"));
        menu.IsOpen = false;
        PumpInput(t);
        Assert.Equal([hosted], t.Window.InboxShown!.Lines.Select(l => l.Id));

        // A task with no hosted session: no server in its header.
        t.Controller.ShowOnServer(server);
        t.Controller.ShowTask(k.Idle);
        Assert.Equal(k.Idle, t.Window.InboxPageShown);
        Assert.DoesNotContain(Inside(t.Window.InboxPage).OfType<FrameworkElement>(), e => Equals(e.Tag, TasksWindow.PageServerChipTag));
    });

    // Deskbar task d2788f42 ("clicking the chip inside the task should offer me to take it to another server, or local"):
    // the page's server chip offers Move to each other server and to this PC, each running the "Restart on" move with its
    // word; this PC's chip offers the servers. With nowhere to go, the menu says so in a greyed line.
    [Fact]
    public void The_pages_machine_chip_offers_to_move_the_task_to_another_machine() => StaThread.Run(() =>
    {
        var server = Guid.NewGuid();
        var other = Guid.NewGuid();
        var moves = new List<(Guid Task, string Where)>();
        var targets = new List<MoveTarget>();
        using var t = Build(workingOf: _ => 0, servers: () => [server, other],
            machineOf: id => id == server ? Maybe.From("IT-PC094") : id == other ? Maybe.From("IT-PC120") : Maybe<string>.None,
            restartTargets: _ => targets.ToList(),
            restartOn: (task, where) => { moves.Add((task.Id, where)); return Result.Success("moving"); });
        var hosted = t.Tasks.Create("Runs on the server", t.Gepha, Session("s-hosted") with { Host = server }).Value.Id;
        var local = t.Tasks.Create("Runs here", t.Gepha, Session("s-local")).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);

        targets.AddRange([new MoveTarget("IT-PC120", Maybe.From(other), "IT-PC120"), SessionMove.HereTarget]);
        t.Controller.ShowTask(hosted);
        Click(Assert.Single(Inside(t.Window.InboxPage).OfType<Button>(), b => Equals(b.Tag, TasksWindow.PageServerChipTag)));
        var menu = Assert.IsType<ContextMenu>(t.Window.OpenedMenu);
        Assert.Equal(["Move to IT-PC120", "Move to this PC", TasksWindow.ListOnServerText("IT-PC094")], MenuTexts(menu));
        ClickMenuItem(menu, "Move to this PC");
        menu.IsOpen = false;
        PumpInput(t);
        Assert.Equal([(hosted, "here")], moves);

        // This PC's chip offers the servers, and has no filter of its own.
        targets.Clear();
        targets.Add(new MoveTarget("IT-PC094", Maybe.From(server), "IT-PC094"));
        t.Controller.ShowTask(local);
        Click(Assert.Single(Inside(t.Window.InboxPage).OfType<Button>(), b => AutomationProperties.GetName(b) == TasksWindow.LocalMachineChipName));
        menu = Assert.IsType<ContextMenu>(t.Window.OpenedMenu);
        Assert.Equal(["Move to IT-PC094"], MenuTexts(menu));
        ClickMenuItem(menu, "Move to IT-PC094");
        menu.IsOpen = false;
        PumpInput(t);
        Assert.Equal((local, "IT-PC094"), moves[^1]);

        // Nowhere to go: one greyed line says so.
        targets.Clear();
        Click(Assert.Single(Inside(t.Window.InboxPage).OfType<Button>(), b => AutomationProperties.GetName(b) == TasksWindow.LocalMachineChipName));
        menu = Assert.IsType<ContextMenu>(t.Window.OpenedMenu);
        var none = Assert.Single(menu.Items.OfType<MenuItem>());
        Assert.False(none.IsEnabled);
        Assert.Equal(TasksWindow.NowhereToMoveText, ((TextBlock)none.Header).Text);
        menu.IsOpen = false;
    });

    // A machine menu's item, clicked as WPF does; its act runs once the input queue drains (OpenMachineMenu's Later).
    static void ClickMenuItem(ContextMenu menu, string text) =>
        menu.Items.OfType<MenuItem>().Single(i => i.Header is TextBlock b && b.Text == text).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    static void PumpInput(Board t) => t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    static IReadOnlyList<string> MenuTexts(ContextMenu menu) =>
        menu.Items.OfType<MenuItem>().Select(i => i.Header is TextBlock b ? b.Text : i.Header?.ToString() ?? "").ToList();

    // Deskbar-reports #86 (Deskbar task be7c23d5): the page open on a pinned task that runs on this PC was put back into
    // the list under "Only tasks running on" a server (TaskViews.WithOpenPage), so the filter showed a task that never ran
    // there. A machine chip clicked while that page is open lists only the server's tasks; the page is not kept.
    [Fact]
    public void A_server_filter_does_not_keep_an_open_page_of_a_task_running_here() => StaThread.Run(() =>
    {
        var server = Guid.NewGuid();
        using var t = Build(workingOf: _ => 0, servers: () => [server], machineOf: id => id == server ? Maybe.From("IT-PC094") : Maybe<string>.None);
        var k = InboxTasks(t);
        var hosted = t.Tasks.Create("Runs on the server", t.Gepha, Session("s-hosted") with { Host = server }).Value.Id;
        t.Tasks.PinOnTop(k.Idle, true);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(k.Idle);
        Assert.Equal(k.Idle, t.Window.InboxPageShown);

        t.Controller.FilterMachine(Machine.Of(server));

        Assert.Equal([hosted], t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.Null(t.Window.InboxPageShown);

        // The same through a line's or the bar's server chip (ShowOnServer), with the panel already open on the page. The
        // page opened again clears the filter (opening a task lets it past every filter), so the chip turns it on afresh.
        t.Controller.ShowTask(k.Idle);
        Assert.Equal(k.Idle, t.Window.InboxPageShown);
        t.Controller.ShowOnServer(server);
        Assert.Equal([hosted], t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.Null(t.Window.InboxPageShown);

        // A page on a task that runs there stays open under the filter.
        t.Controller.ShowTask(hosted);
        t.Controller.FilterMachine(Machine.Of(server));
        Assert.Equal(hosted, t.Window.InboxPageShown);
    });

    // Deskbar task 5602b339, option B: with a server paired, the workspace row has a chip per machine, this PC first, each
    // counting the tasks running there; a click lists only those, again lists every task. With none paired, no chips.
    [Fact]
    public void The_machine_chips_count_and_filter_the_tasks_by_machine() => StaThread.Run(() =>
    {
        var server = Guid.NewGuid();
        var paired = new List<Guid>();
        using var t = Build(workingOf: _ => 0, servers: () => paired, machineOf: id => id == server ? Maybe.From("IT-PC094") : Maybe<string>.None);
        var k = InboxTasks(t);
        var hosted = t.Tasks.Create("Runs on the server", t.Gepha, Session("s-hosted") with { Host = server }).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);
        var here = TasksWindow.MachineChipName("this PC");
        var there = TasksWindow.MachineChipName("IT-PC094");
        Assert.False(HasButtonNamed(t.Window.InboxHeaderShown!, here));

        // Paired now; on and off again is a redraw that reads the server list afresh.
        paired.Add(server);
        t.Controller.FilterMachine(Machine.Of(server));
        t.Controller.FilterMachine(Machine.Of(server));
        Assert.True(HasButtonNamed(t.Window.InboxHeaderShown!, here));
        Assert.Equal("1 task runs on IT-PC094. Click to list only those.", ButtonNamed(t.Window.InboxHeaderShown!, there).ToolTip);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, there));
        Assert.Equal([hosted], t.Window.InboxShown!.Lines.Select(l => l.Id));
        // On All, where the chip's count holds: the hosted task sits on Claude, not on the tab the Inbox opened on.
        Assert.Equal(InboxTab.All, t.Window.InboxTabShown);
        Assert.Contains(hosted, DrawnInboxLines(t));
        Assert.Equal("checked", AutomationProperties.GetItemStatus(ButtonNamed(t.Window.InboxHeaderShown!, there)));

        Click(ButtonNamed(t.Window.InboxHeaderShown!, here));
        Assert.DoesNotContain(hosted, t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.Contains(k.Idle, t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.DoesNotContain(k.Note, t.Window.InboxShown!.Lines.Select(l => l.Id));

        Click(ButtonNamed(t.Window.InboxHeaderShown!, here));
        Assert.Contains(k.Note, t.Window.InboxShown!.Lines.Select(l => l.Id));
    });

    // Deskbar task 8de0db06, Petre: "give me a filter by person's name that's with others at the top of the bar": a chip per
    // person on a task, and a click lists all of that person's tasks on All in one flat list: the one waiting on him, the
    // one waiting on them and the snoozed one. A pinned task without them is out, and a second click lists every task.
    [Fact]
    public void The_people_chips_count_and_filter_the_tasks_by_person() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        Guid With(string title, Guid workspace, int issue, params TaskPerson[] people)
        {
            var id = t.Tasks.Create(title, workspace, Session($"s-{issue}")).Value.Id;
            Assert.True(t.Tasks.AddIssue(id, new IssueLink("octo-org", "stock", issue), IssueSide.Picked).IsSuccess);
            Assert.True(t.Tasks.AddPeople(id, people).IsSuccess);
            return id;
        }
        var dana = new TaskPerson("dana", Maybe.From("Dana Scully"));
        var fox = new TaskPerson("fox", Maybe.From("Fox Mulder"));
        t.Controller.Show();
        ChooseInbox(t);
        Assert.False(HasButtonNamed(t.Window.InboxHeaderShown!, TasksWindow.PersonChipName("Dana")));

        var asks = With("Waits on him", t.Gepha, 1, dana);
        Assert.True(t.Tasks.Ask(asks, "Merge it?").IsSuccess);
        var waits = With("Waits on them", t.Sparrow, 2, dana, fox);
        Assert.True(t.Tasks.WaitOnOthers(waits, "Dana reviews it").IsSuccess);
        var asleep = With("Snoozed", t.Gepha, 3, dana);
        Assert.True(t.Tasks.Snooze(asleep, DateTimeOffset.Now.AddDays(3)).IsSuccess);
        var foxs = With("Another person's", t.Gepha, 4, fox);
        var pinned = t.Tasks.AddNote("Pinned", t.Gepha).Value.Id;
        Assert.True(t.Tasks.PinOnTop(pinned, true).IsSuccess);
        t.Controller.Hide();
        t.Controller.Show();
        Button Chip(string name) => ButtonNamed(t.Window.InboxHeaderShown!, TasksWindow.PersonChipName(name));
        Assert.Equal("3 tasks with Dana Scully (dana), waiting on you or on them. Click to list only those.", Chip("Dana").ToolTip);

        Click(Chip("Dana"));
        Assert.Equal(InboxTab.All, t.Window.InboxTabShown);
        Assert.Equal(new[] { asks, waits, asleep }.Order(), DrawnInboxLines(t).Order());
        Assert.All(t.Window.InboxShown!.Lines, l => Assert.Null(l.Group));
        Assert.Equal("checked", AutomationProperties.GetItemStatus(Chip("Dana")));

        // Another person's chip takes over, and the row under the header names the filter and clears it.
        Click(Chip("Fox"));
        Assert.Equal(new[] { waits, foxs }.Order(), DrawnInboxLines(t).Order());
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Clear filter: tasks with Fox Mulder"));
        Assert.Contains(pinned, DrawnInboxLines(t));

        // A task without the person, opened from the bar, is shown: the filter gives way.
        Click(Chip("Dana"));
        t.Controller.ShowTask(foxs);
        Assert.Equal(foxs, t.Window.InboxPageShown);
        Assert.Equal("unchecked", AutomationProperties.GetItemStatus(Chip("Dana")));
    });

    // Deskbar task ee0bf0c4: the sessions this PC runs for another PC come after the owner's own lines, in the Claude and
    // All tabs only, read-only. The bar's line opens the panel on them (ShowHosted: the Claude tab); a click unfolds a row
    // into its page, whose Open Claude attaches here and is offered only while the session runs with a short id.
    [Fact]
    public void The_sessions_run_for_another_pc_show_after_the_own_lines_in_the_claude_tab() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        InboxTasks(t);
        var at = new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
        var (running, ended) = (Guid.NewGuid(), Guid.NewGuid());
        var view = new Deskbar.Core.Remote.HostedView("DESKTOP-EUMPUNP",
        [
            new(running, "Server first", "Writing PR 3", Deskbar.Core.Remote.HostedState.Running, true, "aaaaaaaa", null, @"D:\w\a", "o/r", 2L << 30, null, at),
            new(ended, "Old one", "", Deskbar.Core.Remote.HostedState.Ended, false, "bbbbbbbb", null, @"D:\w\b", "o/r", null, null, at),
        ]);
        t.Controller.HostedSessions = () => view;
        var attached = new List<Guid>();
        t.Window.OpenHostedClaude = (line, _) => attached.Add(line.TaskId);
        t.Controller.Show();
        ChooseInbox(t);

        t.Window.ChooseInboxTab(InboxTab.NeedsYou);
        Assert.Empty(t.Window.HostedRowsShown);

        t.Controller.ShowHosted();
        Assert.Equal([running, ended], t.Window.HostedRowsShown);
        // Never keys of the list: the arrow keys and F2 cannot land on another PC's task.
        Assert.DoesNotContain(running, t.Window.Keys);

        // Unfolded, the running one offers Open Claude, which attaches to it; the ended one does not.
        Border Row(string title) => Inside(t.Window).OfType<Border>()
            .First(b => Equals(b.Tag, TasksWindow.HostedRowTag) && AutomationProperties.GetName(b).StartsWith(title));
        void Unfold(string title) => Row(title).RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        Unfold("Server first");
        Click(ButtonNamed(t.Window, TasksWindow.HostedOpenClaudeName));
        Assert.Equal([running], attached);
        Unfold("Server first");
        Unfold("Old one");
        Assert.False(HasButtonNamed(t.Window, TasksWindow.HostedOpenClaudeName));
    });

    // Deskbar task 9f4dc9a5: on the PC that runs them, a chip in the header lists only the hosted sessions, on any tab and
    // without the person's own lines; a second click, or a tab picked, shows the own lines again.
    [Fact]
    public void The_hosted_chip_lists_only_the_sessions_run_for_another_pc() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        InboxTasks(t);
        var at = new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
        var running = Guid.NewGuid();
        var view = new Deskbar.Core.Remote.HostedView("DESKTOP-EUMPUNP",
        [
            new(running, "Server first", "Writing PR 3", Deskbar.Core.Remote.HostedState.Running, true, "aaaaaaaa", null, @"D:\w\a", "o/r", 2L << 30, null, at),
        ]);
        t.Controller.HostedSessions = () => view;
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.NeedsYou);
        Assert.Empty(t.Window.HostedRowsShown);
        Assert.NotEmpty(t.Window.Keys);

        var chip = TasksWindow.HostedChipName("DESKTOP-EUMPUNP");
        Click(ButtonNamed(t.Window.InboxHeaderShown!, chip));
        Assert.True(t.Window.HostedOnlyShown);
        Assert.Equal([running], t.Window.HostedRowsShown);
        Assert.Empty(t.Window.Keys);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, chip));
        Assert.False(t.Window.HostedOnlyShown);
        Assert.Empty(t.Window.HostedRowsShown);
        Assert.NotEmpty(t.Window.Keys);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, chip));
        t.Window.ChooseInboxTab(InboxTab.All);
        Assert.False(t.Window.HostedOnlyShown);
        Assert.NotEmpty(t.Window.Keys);
    });

    // Folded, the sheet names the chip under the header ("Only tasks waiting for a merge"), the Filter button counts it,
    // and the chip's × turns it off through the very action the sheet's chip calls.
    [Fact]
    public void A_folded_sheet_names_the_waiting_for_merge_chip_and_its_cross_turns_it_off() => StaThread.Run(() =>
    {
        const string chip = "Clear filter: tasks waiting for a merge";
        using var t = Build(workingOf: _ => 0);
        var k = MergeTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Assert.False(HasButtonNamed(t.Window.InboxHeaderShown!, chip));

        t.Window.Actions!.FilterWaitingForMerge!(true);

        Assert.False(t.Window.InboxFilterSheetOpen);
        Assert.True(HasButtonNamed(t.Window.InboxHeaderShown!, chip));
        Assert.Contains(Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Filter")).OfType<TextBlock>(), b => b.Text == "Filter · 1");

        Click(ButtonNamed(t.Window.InboxHeaderShown!, chip));

        Assert.False(t.Window.WaitingForMergeOn);
        Assert.False(t.Harness.Manager.State.TasksPanel!.WaitingForMergeOnly);
        Assert.False(HasButtonNamed(t.Window.InboxHeaderShown!, chip));
        Assert.Contains(k.Note, t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.Contains(Inside(ButtonNamed(t.Window.InboxHeaderShown!, "Filter")).OfType<TextBlock>(), b => b.Text == "Filter");
    });

    // With the chip on and no task waiting, the list says so, rather than "Nothing open".
    [Fact]
    public void The_waiting_for_merge_chip_says_so_when_no_task_waits() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        t.Tasks.AddNote("Book the dentist", Maybe<Guid>.None);
        t.Controller.Show();

        t.Window.Actions!.FilterWaitingForMerge!(true);

        Assert.Empty(t.Window.Keys);
        Assert.Equal("No task waits for a merge.", t.Window.EmptyText.Text);
    });

    // Going to a task the chip hides turns it off, as the Claude switch does; a task it admits leaves it on.
    [Fact]
    public void Showing_a_task_the_waiting_for_merge_chip_hides_turns_it_off() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 0);
        var k = MergeTasks(t);
        t.Controller.Show();
        t.Window.Actions!.FilterWaitingForMerge!(true);
        Assert.DoesNotContain(k.Idle, t.Window.Keys);

        t.Controller.ShowTask(k.Second);
        Assert.True(t.Window.WaitingForMergeOn);

        t.Controller.ShowTask(k.Idle);
        Assert.False(t.Window.WaitingForMergeOn);
        Assert.False(t.Harness.Manager.State.TasksPanel!.WaitingForMergeOnly);
        Assert.Contains(k.Idle, t.Window.Keys);
    });

    // The drag is the List's: in Notes a line dragged onto another quadrant's section takes that quadrant's flags.
    [Fact]
    public void A_drag_in_notes_moves_a_line_between_quadrants() => StaThread.Run(() =>
    {
        using var t = Build();
        var plain = t.Tasks.AddNote("Someday thing", t.Gepha).Value.Id;
        var plan = t.Tasks.AddNote("A plan", t.Gepha).Value.Id;
        t.Tasks.SetFlag(plan, TaskFlag.Important, true);
        t.Window.DragMouse = ArrangeMouse.Held;
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        t.Window.UpdateLayout();
        Assert.Equal([plan, plain], DrawnInboxLines(t));

        WindowDrag(t, plain, InLine(t, plan, 0.2));
        t.Window.UpdateLayout();

        Assert.True(t.Tasks.Board.Tasks.Single(x => x.Id == plain).Important);
        Assert.Equal([plain, plan], DrawnInboxLines(t));
    });

    // Edit in place (F2) on a selected Inbox line: the List's editor, in the line.
    [Fact]
    public void F2_edits_the_selected_line_in_place() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        selection.Select(k.Note);

        Assert.True(t.Window.Press(Key.F2, ModifierKeys.None));
        Assert.NotNull(t.Window.Editor);
        Assert.True(t.Window.Editor!.IsDescendantOf(LineOf(t.Window, k.Note)) || Inside(LineOf(t.Window, k.Note)).Contains(t.Window.Editor));
        t.Window.Editor!.Text = "Book the dentist for Monday";
        t.Window.SaveEditor();
        Assert.Equal("Book the dentist for Monday", t.Tasks.Board.Tasks.Single(x => x.Id == k.Note).Title);
    });

    // The time on a line: how long its state has lasted, in the panel's short form.
    [Fact]
    public void A_line_shows_how_long_its_state_has_lasted() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        var since = t.Window.InboxShown!.Lines.Single(l => l.Id == k.Asking).Since;

        Assert.Equal(TaskAge.Format(Start.AddHours(1) - since), t.Window.InboxTimeOf(k.Asking));
    });

    // --- the page --------------------------------------------------------------------------------------------------------

    // Criterion 7: a click opens the page over the list; the arrow and Esc go back to the list where it was scrolled.
    [Fact]
    public void A_click_opens_the_page_and_the_arrow_and_esc_go_back_to_the_same_place() => StaThread.Run(() =>
    {
        using var t = Build();
        var many = Enumerable.Range(0, 30).Select(i => t.Tasks.AddNote($"Errand {i}", t.Gepha).Value.Id).ToArray();
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        t.Window.UpdateLayout();
        t.Window.Rows.Parent.SetValue(FrameworkElement.HeightProperty, 300.0);
        t.Window.UpdateLayout();
        ((ScrollViewer)t.Window.Rows.Parent).ScrollToVerticalOffset(400);
        t.Window.UpdateLayout();
        var offset = t.Window.ScrollOffset;
        Assert.True(offset > 0);
        var id = many[10];

        Click(LineOf(t.Window, id));
        Assert.NotNull(t.Window.InboxPageContent);
        Assert.True(t.Window.ThreadShown(id));
        Click(ButtonNamed(t.Window.InboxPageContent!, TasksWindow.InboxPageBackText));
        Assert.Null(t.Window.InboxPageContent);
        Assert.False(t.Window.ThreadShown(id));
        Assert.Equal(offset, t.Window.ScrollOffset, 1);

        Click(LineOf(t.Window, id));
        Assert.NotNull(t.Window.InboxPageContent);
        Assert.True(t.Window.Press(Key.Escape, ModifierKeys.None));
        Assert.Null(t.Window.InboxPageContent);
        Assert.Equal(offset, t.Window.ScrollOffset, 1);
    });

    // Criterion 8: the page shows every part of the thread the List's open line shows, and a comment with a picture posts
    // from it.
    [Fact]
    public void The_page_shows_the_thread_and_posts_a_comment_with_a_picture() => StaThread.Run(() =>
    {
        var root = ScratchRoot();
        try
        {
            using var t = Build(stateDir: root, sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray(),
                openSession: (_, _) => CSharpFunctionalExtensions.Result.Success());
            var k = InboxTasks(t);
            var sub = t.Tasks.AddNote("A subtask", t.Gepha).Value.Id;
            t.Tasks.SetParent(sub, k.Asking);
            t.Tasks.Comment(k.Asking, Maybe<string>.None, "First word");
            t.Tasks.Comment(k.Asking, "s3", "An answer");
            t.Tasks.Describe(k.Asking, "What to try, in **full**.");
            t.Controller.Show();
            ChooseInbox(t);

            Click(LineOf(t.Window, k.Asking));
            var page = t.Window.InboxPageContent!;
            Assert.Equal(["you", "Claude"], t.Window.CommentAuthors(k.Asking));
            Assert.True(HasButtonNamed(page, TasksWindow.OpenInWindowText));
            Assert.True(HasButtonNamed(page, TasksWindow.OpenClaudeText));
            Assert.Contains(Inside(page).OfType<Border>(), b => Equals(b.Tag, TasksWindow.QuestionBubbleTag));
            Assert.Contains(Inside(page).OfType<RichTextBox>(), b => Equals(b.Tag, "task-description"));
            Assert.Contains(Inside(page).OfType<Button>(), b => AutomationProperties.GetName(b) == $"Subtask {FloatingBar.FirstLine("A subtask")}");
            Assert.NotNull(t.Window.CommentBoxOf(k.Asking));

            Assert.True(t.Window.PasteImages(k.Asking, BitmapData()));
            Assert.True(t.Window.TypeComment(k.Asking, "See this", Key.Enter));
            var posted = t.Tasks.Board.Tasks.Single(x => x.Id == k.Asking).Comments.Last().Markdown;
            Assert.Equal("See this", TaskImages.Split(posted).Text);
            Assert.Single(TaskImages.Split(posted).Images);
            // Still on the page after the post.
            Assert.Equal(k.Asking, t.Window.InboxPageShown);
        }
        finally { System.IO.Directory.Delete(root, true); }
    });

    // Final review F10 (spec docs/superpowers/specs/2026-12-10-task-issue-design.md): the session's brief shows on the
    // task's page under the description, with the heading and date the task window gives it.
    [Fact]
    public void The_page_shows_the_sessions_brief_under_the_description() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Tasks.Describe(k.Asking, "What to try.");
        Assert.True(t.Tasks.SetBrief(k.Asking, "We chose SQLite.").IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);

        Click(LineOf(t.Window, k.Asking));
        var page = t.Window.InboxPageContent!;
        var brief = Assert.Single(Inside(page).OfType<RichTextBox>(), b => Equals(b.Tag, TasksWindow.PageBriefTag));
        Assert.Contains("We chose SQLite.", new System.Windows.Documents.TextRange(brief.Document.ContentStart, brief.Document.ContentEnd).Text);
        Assert.Contains(Inside(page).OfType<TextBlock>(), b => b.Text.StartsWith("Brief · ", StringComparison.Ordinal));
    });

    // Task e0c4fb3f ("that hover text seems redundant"): hovering an Inbox line shows no tooltip of its own, since the
    // line already shows the title. The line's name for screen readers is still the title.
    [Fact]
    public void An_inbox_line_has_no_tooltip_repeating_its_title() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.All);

        var line = LineOf(t.Window, k.Asking);
        Assert.Null(line.ToolTip);
        Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(line)));
    });

    // The thread's row of buttons on the page keeps every button the page's header has no room for (task 36df8809: the
    // header's strip shows the menu's actions as far as they fit, PageButtons), at the narrowest width too.
    [Fact]
    public void The_pages_thread_row_keeps_what_the_header_has_no_room_for_at_the_narrowest_width() => StaThread.Run(() =>
    {
        using var t = Build(width: TasksPanelLayout.MinWidth, sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray());
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Claude);

        Click(LineOf(t.Window, k.Idle));
        var row = Inside(t.Window.InboxPageContent!).OfType<WrapPanel>().Single(p => Equals(p.Tag, TasksWindow.ThreadActionsTag));
        var names = row.Children.OfType<Button>().Select(AutomationProperties.GetName).ToArray();
        Assert.Contains(TasksWindow.OpenInWindowText, names);
        // Open Claude is beside the docked comment box on a page, not in this row (task 625405cc).
        Assert.DoesNotContain(TasksWindow.OpenClaudeText, names);
        Assert.True(HasButtonNamed(DockedBoxFrame(t), TasksWindow.OpenClaudeText));
        // Each of the row's buttons shows exactly when the header does not.
        var header = PageStripShown(t);
        Assert.All(row.Children.OfType<Button>(), b =>
            Assert.Equal(header.Contains(AutomationProperties.GetName(b)) ? Visibility.Collapsed : Visibility.Visible, b.Visibility));
    });

    // Task 57191c84 ("these should be buttons, as with the list"): on a page the thread's row is the Inbox list's icon
    // buttons, not the List look's words. Each keeps its words as its name and at the start of its tooltip, and draws
    // no text of its own.
    [Fact]
    public void The_pages_thread_row_is_icon_buttons_not_words() => StaThread.Run(() =>
    {
        using var t = Build(sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray());
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Claude);

        Click(LineOf(t.Window, k.Idle));
        var row = Inside(t.Window.InboxPageContent!).OfType<WrapPanel>().Single(p => Equals(p.Tag, TasksWindow.ThreadActionsTag));
        var buttons = row.Children.OfType<Button>().ToArray();
        Assert.Contains(TasksWindow.OpenInWindowText, buttons.Select(AutomationProperties.GetName));
        // Open Claude went down beside the docked comment box (task 625405cc), the same icon button.
        buttons = [.. buttons, ButtonNamed(DockedBoxFrame(t), TasksWindow.OpenClaudeText)];
        Assert.All(buttons, b =>
        {
            Assert.Empty(Inside(b).OfType<TextBlock>());
            Assert.StartsWith(AutomationProperties.GetName(b), Assert.IsType<string>(b.ToolTip));
            // A square, as on the list's line.
            var face = Assert.IsType<Border>(b.Content);
            Assert.Equal(face.Width, face.Height);
        });
    });

    // A finished task's page ends with Close task (six seconds of Undo, back on the list) and Not done yet.
    [Fact]
    public void A_finished_pages_close_task_closes_it_with_undo_on_the_list() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, k.Done));
        Assert.True(HasButtonNamed(t.Window.InboxPageContent!, TasksWindow.NotDoneYetText));

        Click(ButtonNamed(t.Window.InboxPageContent!, TasksWindow.CloseTaskPageText));

        Assert.Equal(TaskStatus.Closed, t.Tasks.Board.Tasks.Single(x => x.Id == k.Done).Status);
        Assert.Null(t.Window.InboxPageContent);
        Assert.True(t.Window.IsClosing(k.Done));
        Assert.True(HasButtonNamed(LineOf(t.Window, k.Done), "Undo"));
    });

    // Task 2106492b (Petre, on a finished parent's page after Close task: "can't close because it has a subtask? show the
    // subtask clearly at the top and show me that message inside the task, not only on the list"). The page's header, which
    // is docked and never scrolls, names the open subtask before the click and carries the refusal after it; the subtask's
    // link there opens its page.
    [Fact]
    public void A_finished_parents_page_shows_its_open_subtask_and_the_refusal_at_the_top() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.Create("Headplane logo", t.Gepha, Session("s1")).Value.Id;
        var child = t.Tasks.Create("Privacy page", t.Gepha, Session("s2")).Value.Id;
        // Done before the subtask comes: a parent with an unfinished subtask is refused its Done (task a23a93e4).
        t.Tasks.MarkDone(parent);
        t.Tasks.SetParent(child, Maybe.From(parent));
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(parent);
        Assert.Equal(parent, t.Window.InboxPageShown);

        // In the header: outside the page's scroller, so it is in sight however long the chat is. The subtask in the
        // header's subtask shelf (task f44b6ce4), no refusal yet.
        FrameworkElement Shelf() => Inside(t.Window.InboxPageContent!).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.PageSubtasksTag));
        FrameworkElement Blockers() => Inside(t.Window.InboxPageContent!).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.CloseBlockersTag));
        Assert.DoesNotContain(Ancestors(Shelf()), a => a is ScrollViewer);
        Assert.Contains(Inside(Shelf()).OfType<Button>(), b => Equals(b.Tag, TasksWindow.OpenSubtaskLinkTag) && AutomationProperties.GetName(b) == "Subtask Privacy page");
        Assert.DoesNotContain(Inside(t.Window.InboxPageContent!).OfType<StackPanel>(), p => Equals(p.Tag, TasksWindow.CloseBlockersTag));
        // No "Close task" to click while the subtask is open (task d73038e1); a close from elsewhere is still refused,
        // and the refusal still lands in the header.
        Assert.False(HasButtonNamed(t.Window.InboxPageContent!, TasksWindow.CloseTaskPageText));

        Assert.True(t.Controller.Close(parent).IsFailure);

        Assert.Equal(TaskStatus.Done, t.Tasks.Board.Tasks.Single(x => x.Id == parent).Status);
        Assert.Equal(parent, t.Window.InboxPageShown);
        var refusal = Assert.Single(Inside(Blockers()).OfType<TextBlock>(), b => Equals(b.Tag, TasksWindow.ProblemTag));
        Assert.Equal("Close its open subtask first: \"Privacy page\"", refusal.Text);
        // Once, in the header: the body no longer draws it.
        Assert.Single(Inside(t.Window.InboxPageContent!).OfType<TextBlock>(), b => Equals(b.Tag, TasksWindow.ProblemTag));
        Assert.DoesNotContain(Ancestors(Blockers()), a => a is ScrollViewer);
        // The subtask once on the page, in the shelf.
        Assert.Single(Inside(t.Window.InboxPageContent!).OfType<Button>(), b => Equals(b.Tag, TasksWindow.OpenSubtaskLinkTag));

        Click(Inside(Shelf()).OfType<Button>().Single(b => Equals(b.Tag, TasksWindow.OpenSubtaskLinkTag)));
        Assert.Equal(child, t.Window.InboxPageShown);
    });

    // Task d73038e1 (Petre, with a screenshot of a finished parent's page saying "Finished. Check it and close" above its
    // open subtasks: "task whose subtasks are waiting on me or are in progress shouldn't be closeable"). While a subtask
    // is open, the parent's Inbox line has no tick to click and no Close button, and its page says what it waits for and
    // has no "Close task" row. Once the subtask closes, all of it is back.
    [Fact]
    public void A_finished_parent_with_an_open_subtask_offers_no_close_in_the_inbox() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.Create("Headplane logo", t.Gepha, Session("s1")).Value.Id;
        // Done before the subtask comes: a parent with an unfinished subtask is refused its Done (task a23a93e4).
        t.Tasks.MarkDone(parent);
        var child = t.Tasks.AddNote("Privacy page", t.Gepha, parent: parent).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);

        Assert.False(HasButtonNamed(LineOf(t.Window, parent), "Close"));
        Assert.False(HasButtonNamed(LineOf(t.Window, parent), TasksWindow.CloseTaskText));
        t.Controller.ShowTask(parent);
        Assert.False(HasButtonNamed(t.Window.InboxPageContent!, TasksWindow.CloseTaskPageText));
        Assert.True(HasButtonNamed(t.Window.InboxPageContent!, TasksWindow.NotDoneYetText));
        Assert.Contains(Inside(t.Window.InboxPageContent!).OfType<TextBlock>(), b => b.Text == "Finished. Waits for its open subtask");

        Assert.True(t.Tasks.Close(child).IsSuccess);

        Assert.True(HasButtonNamed(t.Window.InboxPageContent!, TasksWindow.CloseTaskPageText));
        Assert.Contains(Inside(t.Window.InboxPageContent!).OfType<TextBlock>(), b => b.Text == "Finished. Check it and close");
    });

    // Task f44b6ce4 (Petre, on the page of a working parent with five subtasks and a long chat: "this task seems to have
    // subtasks that i can't see and should see at the top"). A parent's page lists every subtask in its docked header,
    // whatever its state: open ones first, a closed one after them, counted in the caption. The scrolling body draws no
    // subtask (no line of it, no link), so each shows once, and a link opens the subtask's page.
    [Fact]
    public void A_working_parents_page_lists_every_subtask_at_the_top_and_none_in_the_body() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.Create("Find what used the limit", t.Gepha, Session("s1")).Value.Id;
        var first = t.Tasks.Create("Compact before resume", t.Gepha, Session("s2")).Value.Id;
        var second = t.Tasks.Create("Deploy check rounds", t.Gepha, Session("s3")).Value.Id;
        var gone = t.Tasks.AddNote("Old probe", t.Gepha).Value.Id;
        new[] { first, second, gone }.ToList().ForEach(c => Assert.True(t.Tasks.SetParent(c, Maybe.From(parent)).IsSuccess));
        Assert.True(t.Tasks.Close(gone).IsSuccess);
        Enumerable.Range(0, 12).ToList().ForEach(i => Assert.True(t.Tasks.Comment(parent, Maybe<string>.None, $"Comment {i}").IsSuccess));
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(parent);
        Assert.Equal(parent, t.Window.InboxPageShown);

        var page = t.Window.InboxPageContent!;
        var shelf = Inside(page).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.PageSubtasksTag));
        Assert.DoesNotContain(Ancestors(shelf), a => a is ScrollViewer);
        Assert.Contains(Inside(shelf).OfType<TextBlock>(), b => b.Text == "3 SUBTASKS · 2 OPEN");
        var links = Inside(page).OfType<Button>().Where(b => Equals(b.Tag, TasksWindow.OpenSubtaskLinkTag)).ToList();
        // Open ones in board order (a newer task goes on top), the closed one last.
        Assert.Equal(["Subtask Deploy check rounds", "Subtask Compact before resume", "Subtask Old probe"], links.Select(AutomationProperties.GetName));
        Assert.All(links, l => Assert.Contains(Ancestors(l), a => ReferenceEquals(a, shelf)));
        // Nothing of the subtasks in the body: no line, no title text outside the shelf.
        var inShelf = Inside(shelf).OfType<TextBlock>().ToHashSet();
        Assert.DoesNotContain(Inside(page).OfType<TextBlock>().Where(b => !inShelf.Contains(b)),
            b => b.Text.Contains("Compact before resume") || b.Text.Contains("Deploy check rounds"));

        Click(links[0]);
        Assert.Equal(second, t.Window.InboxPageShown);
    });

    // Task 35bdee23 (Petre, on a parent's page whose subtasks read "↳ title · Waiting on you": "show chips for subtasks,
    // as in the main inbox"). Each subtask in the page's header leads with the tile of the mark its own Inbox line wears,
    // worked out the way the Inbox works it out: the "?" for one that asks, the note's box for a note, closed for a closed
    // one. The tile replaces the status words after the title, and the link names the mark for a screen reader.
    [Fact]
    public void A_parents_page_shows_each_subtasks_inbox_mark_in_front_of_it() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.Create("Check the lab data", t.Gepha, Session("s1")).Value.Id;
        var asking = t.Tasks.Create("Parse the new layouts", t.Gepha, Session("s2")).Value.Id;
        var note = t.Tasks.AddNote("File papers with no lab", t.Gepha).Value.Id;
        var gone = t.Tasks.AddNote("Old probe", t.Gepha).Value.Id;
        new[] { asking, note, gone }.ToList().ForEach(c => Assert.True(t.Tasks.SetParent(c, Maybe.From(parent)).IsSuccess));
        t.Tasks.Ask(asking, "Which reference range wins?");
        Assert.True(t.Tasks.Close(gone).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(parent);
        Assert.Equal(parent, t.Window.InboxPageShown);

        var links = Inside(t.Window.InboxPageContent!).OfType<Button>().Where(b => Equals(b.Tag, TasksWindow.OpenSubtaskLinkTag)).ToList();
        string TileOf(Button link) => AutomationProperties.GetName(Inside(link).OfType<Border>().Single(b => Equals(b.Tag, TasksWindow.SubtaskTileTag)));
        Assert.Equal(["Asks you", "A note", "Closed"],
            new[] { "Subtask Parse the new layouts", "Subtask File papers with no lab", "Subtask Old probe" }
                .Select(name => TileOf(links.Single(l => AutomationProperties.GetName(l) == name))));
        Assert.Equal("Asks you", AutomationProperties.GetItemStatus(links.Single(l => AutomationProperties.GetName(l) == "Subtask Parse the new layouts")));
        // No status words after a title any more: the tile says the state.
        Assert.DoesNotContain(links.SelectMany(l => Inside(l).OfType<TextBlock>()), b => b.Text.Contains("  · "));
    });

    // Past six subtasks the shelf scrolls them in a box of its own, so the docked header cannot push the chat off the page.
    [Fact]
    public void A_parent_with_many_subtasks_scrolls_them_in_the_header() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.Create("Many children", t.Gepha, Session("s1")).Value.Id;
        Enumerable.Range(1, 8).ToList().ForEach(i =>
            Assert.True(t.Tasks.SetParent(t.Tasks.AddNote($"Child {i}", t.Gepha).Value.Id, Maybe.From(parent)).IsSuccess));
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(parent);

        var shelf = Inside(t.Window.InboxPageContent!).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.PageSubtasksTag));
        var scroller = Assert.Single(Inside(shelf).OfType<ScrollViewer>());
        Assert.True(scroller.MaxHeight < double.PositiveInfinity);
        Assert.Equal(8, Inside(scroller).OfType<Button>().Count(b => Equals(b.Tag, TasksWindow.OpenSubtaskLinkTag)));
    });

    // Task acd0897e (Petre, on a finished parent under Finished that would not close, its open subtasks in other blocks:
    // "parents should show me all children, in different statuses. i can't close this and there's no reason why"). The
    // parent's own Inbox line lists its subtasks, and its text starts with why the close is held. The two open
    // ones are drawn on lines of their own right under the Done parent, in its Finished section, so the list leaves them
    // out (task 1e2cae2b, "one subtask is enough") while the caption still counts them. The closed one is not a link of its
    // own since task 74062a9a ("make it a bit more compact"): closed subtasks fold into one "N closed" link, which opens the
    // parent's page, where every subtask is listed.
    [Fact]
    public void A_finished_parents_line_lists_every_subtask_and_says_why_it_will_not_close() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.Create("Check the lab data", t.Gepha, Session("s1")).Value.Id;
        // Done before the subtasks come: a parent with an unfinished subtask is refused its Done (task a23a93e4).
        t.Tasks.MarkDone(parent);
        var asking = t.Tasks.Create("Parse the new layouts", t.Gepha, Session("s2")).Value.Id;
        var note = t.Tasks.AddNote("File papers with no lab", t.Gepha).Value.Id;
        var gone = t.Tasks.AddNote("Old probe", t.Gepha).Value.Id;
        new[] { asking, note, gone }.ToList().ForEach(c => Assert.True(t.Tasks.SetParent(c, Maybe.From(parent)).IsSuccess));
        t.Tasks.Ask(asking, "Which reference range wins?");
        Assert.True(t.Tasks.Close(gone).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);

        var line = LineOf(t.Window, parent);
        var shelf = Inside(line).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.LineSubtasksTag));
        Assert.Contains(Inside(shelf).OfType<TextBlock>(), b => b.Text == "3 SUBTASKS · 2 OPEN");
        Assert.DoesNotContain(Inside(shelf).OfType<Button>(), b => Equals(b.Tag, TasksWindow.LineSubtaskLinkTag));
        var closed = Inside(shelf).OfType<Button>().Single(b => Equals(b.Tag, TasksWindow.LineSubtasksClosedTag));
        Assert.Contains(Inside(closed).OfType<TextBlock>(), b => b.Text == "1 closed");
        Assert.Equal(30, LineOf(t.Window, note).Margin.Left);
        Assert.Equal(30, LineOf(t.Window, asking).Margin.Left);
        Assert.DoesNotContain(Inside(shelf).OfType<Button>(), b => Equals(b.Tag, TasksWindow.LineSubtasksMoreTag));
        // Why it will not close, on the line itself and not only in the tile's tooltip.
        Assert.Contains(Inside(line).OfType<TextBlock>(), b => Equals(b.Tag, TasksWindow.InboxTextTag) && AutomationProperties.GetName(b) == "Close its 2 open subtasks first");

        Click(closed);
        Assert.Equal(parent, t.Window.InboxPageShown);
    });

    // Past five subtasks the line's list ends in "+N more", which opens the parent's page, where every one is listed.
    // A line without subtasks has no list at all. Subtasks unticked, so the seven fold into the parent's line and have no
    // line of their own under it (task 1e2cae2b: one drawn there is not listed again).
    [Fact]
    public void A_parents_line_lists_five_subtasks_then_more() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Harness.Manager.SaveTasksPanel(t.Harness.Manager.State.TasksPanel! with { HideSubtasks = true });
        var parent = t.Tasks.Create("Many children", t.Gepha, Session("s1")).Value.Id;
        var single = t.Tasks.AddNote("No children", t.Gepha).Value.Id;
        Enumerable.Range(1, 7).ToList().ForEach(i =>
            Assert.True(t.Tasks.SetParent(t.Tasks.AddNote($"Child {i}", t.Gepha).Value.Id, Maybe.From(parent)).IsSuccess));
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.All);

        var shelf = Inside(LineOf(t.Window, parent)).OfType<StackPanel>().Single(p => Equals(p.Tag, TasksWindow.LineSubtasksTag));
        Assert.Contains(Inside(shelf).OfType<TextBlock>(), b => b.Text == "7 SUBTASKS");
        Assert.Equal(TasksWindow.LineShelfCap, Inside(shelf).OfType<Button>().Count(b => Equals(b.Tag, TasksWindow.LineSubtaskLinkTag)));
        var more = Inside(shelf).OfType<Button>().Single(b => Equals(b.Tag, TasksWindow.LineSubtasksMoreTag));
        Assert.Contains(Inside(more).OfType<TextBlock>(), b => b.Text == "+2 more");
        Assert.DoesNotContain(Inside(LineOf(t.Window, single)).OfType<StackPanel>(), p => Equals(p.Tag, TasksWindow.LineSubtasksTag));

        Click(more);
        Assert.Equal(parent, t.Window.InboxPageShown);
    });

    // Task 1e2cae2b (Petre, a screenshot of a parent whose one subtask showed as "SUBTASK" in its line's list and again as
    // the "↳" line right below: "one subtask is enough, you choose which one"). The "↳" line stays, with its buttons; the
    // parent's line has no list, and still says why it will not close.
    [Fact]
    public void A_subtask_drawn_under_its_parent_is_not_listed_on_the_parents_line() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.Create("Refinance product matrix", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.MarkDone(parent);
        var child = t.Tasks.AddNote("Online create rollback empty 500", t.Gepha).Value.Id;
        Assert.True(t.Tasks.SetParent(child, Maybe.From(parent)).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);

        var line = LineOf(t.Window, parent);
        Assert.DoesNotContain(Inside(line).OfType<StackPanel>(), p => Equals(p.Tag, TasksWindow.LineSubtasksTag));
        Assert.Contains(Inside(line).OfType<TextBlock>(), b => Equals(b.Tag, TasksWindow.InboxTextTag) && AutomationProperties.GetName(b) == "Close its open subtask first");
        Assert.Equal(30, LineOf(t.Window, child).Margin.Left);
    });

    // Criterion 11, and Stats: a task shown from outside (a click on the bar, a Stats line) lands on its page, in its tab.
    [Fact]
    public void A_task_shown_from_the_bar_or_stats_lands_on_its_page_in_its_tab() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Assert.Equal(InboxTab.NeedsYou, t.Window.InboxTabShown);

        t.Controller.ShowTask(k.Working);
        Assert.Equal(InboxTab.Claude, t.Window.InboxTabShown);
        Assert.Equal(k.Working, t.Window.InboxPageShown);
        Assert.NotNull(t.Window.InboxPageContent);

        t.Window.Actions!.ShowStats!();
        Assert.Null(t.Window.InboxShown);
        t.Controller.OpenFromStats(k.Note);
        Assert.NotNull(t.Window.InboxShown);
        Assert.Equal(InboxTab.Notes, t.Window.InboxTabShown);
        Assert.Equal(k.Note, t.Window.InboxPageShown);
    });

    // A terminal window coming to the front picks its task, and never switches the tab or the page.
    [Fact]
    public void A_terminal_in_front_never_switches_the_tab_or_the_page() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, k.Asking));

        selection.Select(k.Working);
        t.Controller.Reveal();

        Assert.Equal(InboxTab.NeedsYou, t.Window.InboxTabShown);
        Assert.Equal(k.Asking, t.Window.InboxPageShown);
        // F2 and Esc still act on the page's task.
        Assert.True(t.Window.Press(Key.F2, ModifierKeys.None));
        Assert.True(Inside(t.Window.InboxPageContent!).Contains(t.Window.Editor));
        Assert.True(t.Window.Press(Key.Escape, ModifierKeys.None));
        Assert.Null(t.Window.Editor);
        Assert.True(t.Window.Press(Key.Escape, ModifierKeys.None));
        Assert.Null(t.Window.InboxPageShown);
    });

    // A terminal window coming to the front with no page open (the owner: "let's highlight those inbox issues when
    // selecting claude session / terminal windows, as it's done with the list"): its task's line is lit and scrolled into
    // view, the tab that holds it coming on show first; a tab that holds it already (All too) stays.
    [Fact]
    public void A_terminal_in_front_lights_its_tasks_line_in_the_tab_that_holds_it() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection, workingOf: _ => 1);
        var many = Enumerable.Range(0, 30).Select(i => t.Tasks.Create($"Session {i}", t.Gepha, Session($"m{i}")).Value.Id).ToArray();
        var note = t.Tasks.AddNote("Book the dentist", t.Gepha).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.UpdateLayout();
        var scroller = (ScrollViewer)t.Window.Rows.Parent;
        scroller.SetValue(FrameworkElement.HeightProperty, 300.0);
        t.Window.UpdateLayout();
        Assert.Equal(InboxTab.NeedsYou, t.Window.InboxTabShown);

        // The last line of the Claude tab, far below the fold.
        var claudes = t.Window.InboxShown!.In(InboxTab.Claude).Select(l => l.Id).ToArray();
        Assert.Equal(many.Order(), claudes.Order());
        var id = claudes[^1];
        selection.Select(id);
        t.Controller.Reveal();
        t.Window.UpdateLayout();

        Assert.Equal(InboxTab.Claude, t.Window.InboxTabShown);
        Assert.Null(t.Window.InboxPageShown);
        var line = t.Window.InboxLineButton(id)!;
        Assert.Same(InboxLook.Raised, line.Background);
        var top = line.TranslatePoint(new Point(0, 0), scroller).Y;
        Assert.InRange(top, -0.5, scroller.ViewportHeight - line.ActualHeight + 0.5);

        // A tab that holds the line already stays: Claude for another session, All for the note.
        selection.Select(claudes[0]);
        t.Controller.Reveal();
        Assert.Equal(InboxTab.Claude, t.Window.InboxTabShown);
        t.Window.ChooseInboxTab(InboxTab.All);
        selection.Select(note);
        t.Controller.Reveal();
        Assert.Equal(InboxTab.All, t.Window.InboxTabShown);
        Assert.Same(InboxLook.Raised, t.Window.InboxLineButton(note)!.Background);
    });

    // A subtask in the page opens a page of its own; back returns to its parent's page.
    [Fact]
    public void A_subtask_opens_its_page_and_back_returns_to_the_parent() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.AddNote("Parent errand", t.Gepha).Value.Id;
        var sub = t.Tasks.AddNote("Child errand", t.Gepha).Value.Id;
        t.Tasks.SetParent(sub, parent);
        t.Harness.Manager.SaveTasksPanel(t.Harness.Manager.State.TasksPanel! with { HideSubtasks = true });
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        Click(LineOf(t.Window, parent));

        var subLine = Inside(t.Window.InboxPageContent!).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Subtask Child errand");
        Click(subLine);
        Assert.Equal(sub, t.Window.InboxPageShown);

        Click(ButtonNamed(t.Window.InboxPageContent!, TasksWindow.InboxPageBackText));
        Assert.Equal(parent, t.Window.InboxPageShown);
        Click(ButtonNamed(t.Window.InboxPageContent!, TasksWindow.InboxPageBackText));
        Assert.Null(t.Window.InboxPageShown);
    });

    // The page opens scrolled to its end, where the newest comments and the comment box are.
    [Fact]
    public void A_page_opens_at_its_end() => StaThread.Run(() =>
    {
        using var t = Build(width: 460);
        var k = InboxTasks(t);
        t.Tasks.Describe(k.Asking, string.Join("\n\n", Enumerable.Range(0, 60).Select(i => $"Step {i} of a long brief, long enough to take a line of its own.")));
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.UpdateLayout();

        Click(LineOf(t.Window, k.Asking));
        t.Window.UpdateLayout();

        var (offset, extent) = t.Window.InboxPageScroll;
        Assert.True(extent > 0);
        Assert.Equal(extent, offset, 1);
    });

    // A short page reads like a chat from the bottom up (task 6da6758f, which undid task 5ee182cf's top start): the chat's
    // end sits right above the comment box, docked below the scroller at the bottom edge, and the empty room is above it.
    [Fact]
    public void A_short_page_sits_at_the_bottom_above_the_box() => StaThread.Run(() =>
    {
        using var t = Build(width: 460);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, k.Done));
        t.Window.UpdateLayout();

        var scroller = t.Window.InboxPageScroller!;
        Assert.Equal(0, scroller.ScrollableHeight, 1);
        Assert.True(scroller.ViewportHeight > 200);
        var body = (FrameworkElement)scroller.Content;
        Assert.Equal(VerticalAlignment.Bottom, body.VerticalAlignment);
        Assert.True(body.ActualHeight < scroller.ViewportHeight - 40, $"body {body.ActualHeight} of {scroller.ViewportHeight}: not short");
        // Its own bottom margin is all that stands between the body's end and the view's (top-aligned, it was hundreds),
        // and the empty room is above it.
        var end = body.TranslatePoint(new Point(0, body.ActualHeight), scroller).Y;
        Assert.Equal(scroller.ViewportHeight - body.Margin.Bottom, end, 1);
        // At least the 40 DIP the shortness check leaves, less the 10 DIP bottom margin.
        Assert.True(body.TranslatePoint(new Point(0, 0), scroller).Y > 20, "the body starts at the top: no room above it");
        var box = t.Window.CommentBoxOf(k.Done)!;
        var boxTop = box.TranslatePoint(new Point(0, 0), scroller).Y;
        Assert.True(boxTop >= scroller.ViewportHeight - 1, $"box starts at {boxTop}, the view ends at {scroller.ViewportHeight}");
    });

    // The page's thread in the Inbox's colours; the List's thread keeps its own.
    [Fact]
    public void The_pages_bubbles_take_the_inbox_colours_and_the_lists_keep_theirs() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Tasks.Comment(k.Asking, "s3", "An answer");
        t.Controller.Show();
        t.Controller.ToggleThread(k.Asking);
        static IReadOnlyList<Color> Fills(DependencyObject scope) =>
            Inside(scope).OfType<Border>().Select(b => b.Background).OfType<SolidColorBrush>().Select(b => b.Color).ToArray();
        var inbox = Color.FromRgb(0x1F, 0x25, 0x31);
        // The List's lines and thread, not the whole window: the panel's foot (the Inbox's view switch, in every view) wears
        // the Inbox's colours on its pill by design.
        Assert.DoesNotContain(inbox, Fills(t.Window.Rows));
        t.Controller.ToggleThread(k.Asking);

        ChooseInbox(t);
        Click(LineOf(t.Window, k.Asking));
        Assert.Contains(inbox, Fills((DependencyObject)t.Window.InboxPageContent!));
        Assert.DoesNotContain(Color.FromRgb(0x2B, 0x26, 0x20), Fills((DependencyObject)t.Window.InboxPageContent!));
    });

    // The working mark turns while it is on screen; nothing else does.
    [Fact]
    public void Only_the_working_mark_turns() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: task => task.Title == "Review the diff" ? 1 : 0);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Claude);

        static int Turning(DependencyObject line) => Inside(line).OfType<Canvas>().Count(c => Equals(c.Tag, InboxMarks.TurningTag));
        Assert.Equal(1, Turning(LineOf(t.Window, k.Working)));
        Assert.Equal(0, Turning(LineOf(t.Window, k.Idle)));
    });

    // Task b14e4203: the search row is always on show under the Inbox's header, with no search button to bring it out,
    // and Ctrl+F puts the keyboard in it.
    [Fact]
    public void The_search_row_always_shows_and_ctrl_f_focuses_it() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Assert.True(t.Window.InboxSearchShown);
        Assert.Empty(Inside(t.Window.InboxHeaderShown!).OfType<Button>().Where(b => AutomationProperties.GetName(b) == "Search"));

        Assert.True(t.Window.Press(Key.F, ModifierKeys.Control));
        Assert.True(t.Window.InboxSearchShown);
        Assert.True(t.Window.SearchBox.IsKeyboardFocused);

        // Esc empties it and hands the keyboard back, and the row stays.
        Assert.True(t.Window.Press(Key.Escape, ModifierKeys.None));
        Assert.False(t.Window.SearchBox.IsKeyboardFocused);
        Assert.True(t.Window.InboxSearchShown);
    });

    // Task b14e4203: a task's page hides the empty search row, as it hides the header; Ctrl+F there brings it back, and
    // the list shows it again after Back.
    [Fact]
    public void A_page_hides_the_empty_search_row_until_ctrl_f() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        Click(LineOf(t.Window, k.Asking));
        Assert.Equal(k.Asking, t.Window.InboxPageShown);
        Assert.False(t.Window.InboxSearchShown);

        Assert.True(t.Window.Press(Key.F, ModifierKeys.Control));
        Assert.True(t.Window.InboxSearchShown);
        Assert.True(t.Window.SearchBox.IsKeyboardFocused);
        // Only the row comes back: the Inbox's header and foot stay hidden behind the page (review finding).
        Assert.Equal(Visibility.Collapsed, t.Window.InboxHeader.Visibility);
        Assert.False(t.Window.InboxFooterOnShow);

        // Esc ends the search, a second Esc goes back to the list, where the row shows.
        Assert.True(t.Window.Press(Key.Escape, ModifierKeys.None));
        Assert.True(t.Window.Press(Key.Escape, ModifierKeys.None));
        Assert.Null(t.Window.InboxPageShown);
        Assert.True(t.Window.InboxSearchShown);
    });

    // A pull request's number finds its task in the Inbox, past the tabs.
    [Fact]
    public void Search_by_a_pull_request_number_finds_its_task() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Tasks.AddPullRequest(k.Done, new PullRequestLink("AppifySheets", "Deskbar", 523));
        t.Controller.Show();
        ChooseInbox(t);

        t.Window.SearchBox.Text = "#523";

        Assert.False(t.Window.InboxShown!.Tabbed);
        Assert.Equal([k.Done], DrawnInboxLines(t));
    });

    // Every text colour of the Inbox look reads at 4.5 to 1 or better on what it is drawn on (spec, "The frame").
    [Fact]
    public void Every_inbox_text_colour_has_a_contrast_of_at_least_4_5()
    {
        static double Luminance(Brush brush)
        {
            var c = ((SolidColorBrush)brush).Color;
            static double Channel(byte v) => v / 255.0 is var s && s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        }
        static double Contrast(Brush a, Brush b)
        {
            var (x, y) = (Luminance(a), Luminance(b));
            return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
        }
        var chat = new SolidColorBrush(Color.FromRgb(0x2A, 0x52, 0xB0));
        var lightInk = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6));
        var pairs = new (string Name, Brush Text, Brush Back)[]
        {
            ("ink on background", InboxLook.Ink, InboxLook.Background), ("second ink on background", InboxLook.Ink2, InboxLook.Background),
            ("third ink on background", InboxLook.Ink3, InboxLook.Background), ("amber on background", InboxLook.Amber, InboxLook.Background),
            ("blue on background", InboxLook.Blue, InboxLook.Background), ("violet on background", InboxLook.Violet, InboxLook.Background),
            ("ink on surface", InboxLook.Ink, InboxLook.Surface), ("second ink on surface", InboxLook.Ink2, InboxLook.Surface),
            ("third ink on surface", InboxLook.Ink3, InboxLook.Surface), ("ink on raised", InboxLook.Ink, InboxLook.Raised),
            ("second ink on raised", InboxLook.Ink2, InboxLook.Raised), ("third ink on raised", InboxLook.Ink3, InboxLook.Raised),
            ("amber on raised", InboxLook.Amber, InboxLook.Raised), ("second ink on the sheet", InboxLook.Ink2, InboxLook.Sheet),
            ("ink on the question", InboxLook.Ink, InboxLook.AskFill), ("amber on the question", InboxLook.Amber, InboxLook.AskFill),
            ("background on Close task", InboxLook.Background, InboxLook.Ink), ("bubble text on your bubble", lightInk, chat),
            ("bubble text on Claude's bubble", lightInk, InboxLook.Raised),
        };
        Assert.All(pairs, p => Assert.True(Contrast(p.Text, p.Back) >= 4.5, $"{p.Name}: {Contrast(p.Text, p.Back):0.00}"));
    }

    // `tasks-window inbox` and `list` change only the saved state; the open panel follows them (TasksBoard.ShownStateKey).
    [Fact]
    public void The_open_panel_follows_the_remembered_view_from_the_pipe() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);
        t.Controller.Show();
        var control = new Deskbar.Core.Control.RemoteControl(t.Harness.Manager);

        Assert.Equal(0, control.Execute(["tasks-window", "inbox"]).ExitCode);
        Assert.NotNull(t.Window.InboxShown);
        Assert.Equal(0, control.Execute(["tasks-window", "list"]).ExitCode);
        Assert.Null(t.Window.InboxShown);
    });

    // The tester's M1: the Inbox's Keys are the lines drawn in the tab on show, so F2 with the selection in another tab
    // does nothing, and the panel keeps redrawing.
    [Fact]
    public void F2_with_the_selection_in_another_tab_does_nothing_and_the_panel_still_redraws() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Assert.Equal([k.Asking, k.Done], t.Window.Keys);
        selection.Select(k.Note);

        Assert.False(t.Window.Press(Key.F2, ModifierKeys.None));
        Assert.Null(t.Window.Editor);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Notes"));
        Assert.Equal([k.Note], t.Window.Keys);
        Assert.Equal([k.Note], DrawnInboxLines(t));
        // On show now, F2 edits it.
        Assert.True(t.Window.Press(Key.F2, ModifierKeys.None));
        Assert.NotNull(t.Window.Editor);
    });

    // The tester's L1: a note added from the panel's new-task window shows in its tab, its line drawn and glowing, while the tab on
    // show was another; a task added from the bar's box or by a session leaves the tab alone.
    [Fact]
    public void A_note_added_from_the_panel_shows_in_its_tab_and_glows() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Assert.Equal(InboxTab.NeedsYou, t.Window.InboxTabShown);

        t.Tasks.AddNote("Added elsewhere", Maybe<Guid>.None);
        Assert.Equal(InboxTab.NeedsYou, t.Window.InboxTabShown);

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "New"));
        AddInOpenWindow(t, "Pay the rent");
        var added = t.Tasks.Board.Tasks.Single(x => x.Title == "Pay the rent").Id;

        Assert.Equal(InboxTab.Notes, t.Window.InboxTabShown);
        Assert.Contains(added, DrawnInboxLines(t));
        Assert.True(t.Window.InboxGlowing(added));
        Assert.Null(t.Window.InboxPageShown);
    });

    // L1, the page case: a subtask added from a page's thread keeps the page and the tab as they were.
    [Fact]
    public void A_subtask_added_from_a_page_keeps_the_page_and_the_tab() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, k.Asking));

        Click(ButtonNamed(t.Window.InboxPageContent!, "Add subtask"));
        Assert.True(t.Window.TypeSubtask("A step of it", Key.Enter));

        var sub = t.Tasks.Board.Tasks.Single(x => x.Title == "A step of it");
        Assert.Equal(k.Asking, sub.ParentId.Value);
        Assert.Equal(k.Asking, t.Window.InboxPageShown);
        Assert.NotNull(t.Window.InboxPageContent);
        Assert.Equal(InboxTab.NeedsYou, t.Window.InboxTabShown);
        Assert.Contains(Inside(t.Window.InboxPageContent!).OfType<Button>(), b => AutomationProperties.GetName(b) == "Subtask A step of it");
    });

    // The tester's L2: a task shown from outside replaces the open page, so back goes to the list.
    [Fact]
    public void A_task_shown_from_outside_replaces_the_page_and_back_goes_to_the_list() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Click(LineOf(t.Window, k.Asking));

        t.Controller.ShowTask(k.Note);
        Assert.Equal(k.Note, t.Window.InboxPageShown);

        Click(ButtonNamed(t.Window.InboxPageContent!, TasksWindow.InboxPageBackText));
        Assert.Null(t.Window.InboxPageShown);
        Assert.Null(t.Window.InboxPageContent);
    });

    // L2: parent page, its subtask's page, Open parent (back to the page under it on the stack), then back: the list.
    [Fact]
    public void Open_parent_from_a_subtasks_page_goes_back_to_the_parent_and_then_the_list() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.AddNote("Parent errand", t.Gepha).Value.Id;
        var sub = t.Tasks.AddNote("Child errand", t.Gepha).Value.Id;
        t.Tasks.SetParent(sub, parent);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        Click(LineOf(t.Window, parent));
        Click(Inside(t.Window.InboxPageContent!).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Subtask Child errand"));
        Assert.Equal(sub, t.Window.InboxPageShown);

        t.Controller.OpenParent(parent);
        Assert.Equal(parent, t.Window.InboxPageShown);

        Click(ButtonNamed(t.Window.InboxPageContent!, TasksWindow.InboxPageBackText));
        Assert.Null(t.Window.InboxPageShown);
    });

    // Task 9106eaba (Petre: "subtask of should be at the top of the page, loud and clear, not inside the chat"): a
    // subtask's page names its parent once, in the docked header above the title (ParentBand), never in the scrolling
    // chat, and the band opens the parent's page. A page of a task without a parent has no band.
    [Fact]
    public void A_subtasks_page_names_its_parent_at_the_top_not_in_the_chat() => StaThread.Run(() =>
    {
        using var t = Build();
        var parent = t.Tasks.AddNote("Parent errand", t.Gepha).Value.Id;
        var sub = t.Tasks.AddNote("Child errand", t.Gepha).Value.Id;
        t.Tasks.SetParent(sub, parent);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        Click(LineOf(t.Window, parent));
        Assert.DoesNotContain(Inside(t.Window.InboxPageContent!).OfType<Button>(), b => Equals(b.Tag, TasksWindow.ParentBandTag));
        Click(Inside(t.Window.InboxPageContent!).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Subtask Child errand"));
        Assert.Equal(sub, t.Window.InboxPageShown);

        var parentButtons = Inside(t.Window.InboxPageContent!).OfType<Button>()
            .Where(b => AutomationProperties.GetName(b) == "Parent Parent errand").ToList();
        var band = Assert.Single(parentButtons);
        Assert.Equal(TasksWindow.ParentBandTag, band.Tag);
        Assert.DoesNotContain(band, Inside(t.Window.InboxPageScroller!));
        Assert.Contains("Parent errand", Inside(band).OfType<TextBlock>().Select(b => b.Text));
        // Across the header, not a chip centred on a short title (review): its face is as wide as the button.
        t.Window.UpdateLayout();
        Assert.Equal(band.ActualWidth, ((FrameworkElement)band.Content).ActualWidth, 1.0);

        Click(band);
        Assert.Equal(parent, t.Window.InboxPageShown);
    });

    // Deskbar task 29187cc1 (Petre: "it needs to be linked at the top so i can see the task that fixed it. both tasks
    // should mention eachother"): a fixed task's page shows "Fixed by" in the docked header (FixedByBand), its fixer's page
    // shows "Fixes" with the fixed task (FixesBand), neither inside the scrolling chat, and each opens the other's page.
    [Fact]
    public void A_fixed_task_and_its_fixer_name_each_other_at_the_top_of_their_pages() => StaThread.Run(() =>
    {
        using var t = Build();
        var fixer = t.Tasks.AddNote("Operator thread bug reports", t.Gepha).Value.Id;
        var fixedTask = t.Tasks.AddNote("New message is a plain message", t.Gepha).Value.Id;
        Assert.True(t.Tasks.MarkFixedBy(fixedTask, fixer).IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        Click(LineOf(t.Window, fixedTask));

        var band = Assert.Single(Inside(t.Window.InboxPageContent!).OfType<Button>(), b => Equals(b.Tag, TasksWindow.FixedByBandTag));
        Assert.DoesNotContain(band, Inside(t.Window.InboxPageScroller!));
        Assert.Contains(Inside(band).OfType<TextBlock>().Select(b => b.Text), text => text.StartsWith("Operator thread bug reports", StringComparison.Ordinal));
        Click(band);
        Assert.Equal(fixer, t.Window.InboxPageShown);

        var fixes = Assert.Single(Inside(t.Window.InboxPageContent!).OfType<Border>(), b => Equals(b.Tag, TasksWindow.FixesBandTag));
        Assert.DoesNotContain(fixes, Inside(t.Window.InboxPageScroller!));
        Click(Inside(fixes).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Fixes New message is a plain message"));
        Assert.Equal(fixedTask, t.Window.InboxPageShown);
    });

    // A real click on a workspace in the chip's move menu moves the task.
    [Fact]
    public void A_click_in_the_chips_move_menu_moves_the_task() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        Click(ButtonNamed(LineOf(t.Window, k.Asking), TasksWindow.PlaceChipName));
        var move = t.Window.OpenedMenu!;
        Click(WorkspaceChipMenu.Chips(move).First(c => AutomationProperties.GetName(c) == "Sparrow"));

        Assert.Equal(t.Sparrow, t.Tasks.Board.Tasks.Single(x => x.Id == k.Asking).WorkspaceId.Value);
    });

    // A task's id typed in the window's search box finds it, past the tabs.
    [Fact]
    public void An_id_typed_in_the_search_box_finds_its_task() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);

        Assert.True(t.Window.Press(Key.F, ModifierKeys.Control));
        t.Window.SearchBox.Text = k.Note.ToString()[..8];

        Assert.False(t.Window.InboxShown!.Tabbed);
        Assert.Equal([k.Note], DrawnInboxLines(t));
    });

    // A note just added is followed into the Claude tab once Claude starts on it (Add and start Claude, or Start Claude
    // pressed later on the same selected line).
    [Fact]
    public void A_note_just_added_is_followed_into_the_claude_tab_when_claude_starts() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "New"));
        AddInOpenWindow(t, "Try the faster build");
        var added = t.Tasks.Board.Tasks.Single(x => x.Title == "Try the faster build").Id;
        Assert.Equal(InboxTab.Notes, t.Window.InboxTabShown);

        Assert.True(t.Tasks.Join(added, Session("s9")).IsSuccess);

        Assert.Equal(InboxTab.Claude, t.Window.InboxTabShown);
        Assert.Contains(added, DrawnInboxLines(t));
        Assert.True(t.Window.InboxGlowing(added));
    });

    // The user taking over (a tab button) ends the follow: the tab on show stays.
    [Fact]
    public void A_tab_click_ends_the_follow() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        Click(ButtonNamed(t.Window.InboxHeaderShown!, "New"));
        AddInOpenWindow(t, "Try the faster build");
        var added = t.Tasks.Board.Tasks.Single(x => x.Title == "Try the faster build").Id;

        Click(ButtonNamed(t.Window.InboxHeaderShown!, "Needs you"));
        Assert.True(t.Tasks.Join(added, Session("s9")).IsSuccess);

        Assert.Equal(InboxTab.NeedsYou, t.Window.InboxTabShown);
    });

    // Task d5c3b3a9 (Petre: "open chats automatically take me to the list, shouldn't"): a page opened from a search stays
    // when its session rewrites the status line the search matched. Before, the next redraw had no row for the task and
    // the page went back to the list; back still goes to the list, where the task is no longer a match.
    [Fact]
    public void A_page_stays_when_the_search_stops_matching_its_task() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Tasks.SetStatusLine(k.Working, "764 merged; release builds with the next commit");
        t.Controller.Show();
        ChooseInbox(t);
        // The status line is searched only with the "Text" tick on (task b1db5946).
        t.Controller.SearchInText(true);
        t.Controller.Search("764");
        Click(LineOf(t.Window, k.Working));
        Assert.Equal(k.Working, t.Window.InboxPageShown);

        t.Tasks.SetStatusLine(k.Working, "Released in 2.6.104");

        Assert.Equal(k.Working, t.Window.InboxPageShown);
        Assert.NotNull(t.Window.InboxPageContent);
        Click(ButtonNamed(t.Window.InboxPageContent!, TasksWindow.InboxPageBackText));
        Assert.Null(t.Window.InboxPageShown);
        Assert.DoesNotContain(k.Working, DrawnInboxLines(t));
    });

    // Task b1db5946 ("have a tick near search to include text, search in titles only by default"): the tick starts off,
    // so a word only a status line has finds nothing; clicking it finds the task under the words already typed, says so
    // on the tick, and is saved across opens.
    [Fact]
    public void The_text_tick_widens_the_search_from_titles_to_every_text() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Tasks.SetStatusLine(k.Working, "waiting on the certification");
        t.Controller.Show();
        ChooseInbox(t);
        Assert.False(t.Window.SearchInTextOn);

        t.Controller.Search("certification");
        Assert.DoesNotContain(k.Working, DrawnInboxLines(t));

        Click(t.Window.SearchInTextBox);
        Assert.True(t.Window.SearchInTextOn);
        Assert.True(t.Harness.Manager.State.TasksPanel!.SearchInText);
        Assert.Contains(k.Working, DrawnInboxLines(t));

        Click(t.Window.SearchInTextBox);
        Assert.False(t.Window.SearchInTextOn);
        Assert.DoesNotContain(k.Working, DrawnInboxLines(t));
    });

    // Deskbar task 43592bc5 ("when searching, add a checkbox next to text for searching inside closed as well"): the tick
    // starts off, adds the closed matches after the open ones, does nothing without a search, and is saved.
    [Fact]
    public void The_closed_tick_adds_closed_tasks_to_a_search() => StaThread.Run(() =>
    {
        using var t = Build();
        var open = t.Tasks.AddNote("Invoice for May", t.Gepha).Value.Id;
        var closed = t.Tasks.AddNote("Invoice for April", t.Gepha).Value.Id;
        t.Tasks.Close(closed);
        t.Controller.Show();
        ChooseInbox(t);
        Assert.False(t.Window.SearchInClosedOn);

        t.Window.SearchBox.Text = "invoice";
        Assert.Equal([open], DrawnInboxLines(t));

        Click(t.Window.SearchInClosedBox);
        Assert.True(t.Window.SearchInClosedOn);
        Assert.True(t.Harness.Manager.State.TasksPanel!.SearchInClosed);
        Assert.Equal([open, closed], DrawnInboxLines(t));

        t.Window.SearchBox.Text = "";
        Assert.DoesNotContain(closed, DrawnInboxLines(t));

        t.Window.SearchBox.Text = "invoice";
        Click(t.Window.SearchInClosedBox);
        Assert.Equal([open], DrawnInboxLines(t));
    });

    // Only the latest closed tasks are drawn (TaskViews.ClosedBesideOpen), and the Inbox says so for the tick and for the
    // chip: neither list has section captions, which is where the note first sat, unseen.
    [Fact]
    public void The_inbox_says_how_many_closed_tasks_it_leaves_out() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Tasks.AddNote("Invoice, open", t.Gepha);
        Enumerable.Range(1, TaskViews.ClosedBesideOpen + 3).ToList()
            .ForEach(n => t.Tasks.Close(t.Tasks.AddNote($"Invoice {n}", t.Gepha).Value.Id));
        t.Controller.Show();
        ChooseInbox(t);
        string[] Notes() => t.Window.Rows.Children.OfType<TextBlock>()
            .Where(x => AutomationProperties.GetAutomationId(x) == "task-closed-note").Select(x => x.Text).ToArray();
        var expected = $"Showing the latest {TaskViews.ClosedBesideOpen} of {TaskViews.ClosedBesideOpen + 3} closed";
        Assert.Empty(Notes());

        t.Window.SearchBox.Text = "invoice";
        Assert.Empty(Notes());
        Click(t.Window.SearchInClosedBox);
        Assert.Equal([expected], Notes());

        t.Window.SearchBox.Text = "";
        Assert.Empty(Notes());
        t.Controller.Filter(TaskFilter.OpenAndClosed);
        Assert.Equal([expected], Notes());

        // The oldest closed one is past the cap, and going to it (from Stats, a link) still lists it, under Closed.
        var oldest = t.Tasks.Board.Tasks.Single(x => x.Title == "Invoice 1").Id;
        Assert.DoesNotContain(oldest, DrawnInboxLines(t));
        t.Controller.ShowTask(oldest);
        Assert.Contains(oldest, t.Window.InboxShown!.Lines.Select(l => l.Id));
    });

    // A sort orders the open and the closed lines apart: a task closed just now stays under the open ones.
    [Fact]
    public void A_sort_keeps_closed_tasks_after_the_open_ones() => StaThread.Run(() =>
    {
        using var t = Build();
        var open = t.Tasks.AddNote("Invoice for May", t.Gepha).Value.Id;
        var closed = t.Tasks.AddNote("Invoice for April", t.Gepha).Value.Id;
        t.Tasks.Close(closed);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.SortBy(TaskSort.RecentFirst);

        t.Controller.Filter(TaskFilter.OpenAndClosed);

        Assert.Equal([open, closed], DrawnInboxLines(t));
    });

    // The Open and closed chip in the Inbox: one flat list with the closed task in it, whichever tab was on show.
    [Fact]
    public void Open_and_closed_lists_both_in_the_inbox() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        var closed = t.Tasks.AddNote("Old errand", t.Gepha).Value.Id;
        t.Tasks.Close(closed);
        t.Controller.Show();
        ChooseInbox(t);

        t.Controller.Filter(TaskFilter.OpenAndClosed);

        var lines = DrawnInboxLines(t).ToArray();
        Assert.Equal(new[] { k.Asking, k.Done, k.Working, k.Idle, k.Note, closed }.Order(), lines.Order());
        Assert.Equal(closed, lines[^1]);
    });

    // Review of task d5c3b3a9: words he types on a page (Ctrl+F) that do not find its task are his own ask for another
    // list, so the page leaves for the matches, as before the keep; words that do find it leave the page where it is.
    [Fact]
    public void Words_typed_on_a_page_that_miss_its_task_leave_it_for_the_matches() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Claude);
        Click(LineOf(t.Window, k.Working));

        t.Controller.Search("diff");
        Assert.Equal(k.Working, t.Window.InboxPageShown);

        t.Controller.Search("dentist");
        Assert.Null(t.Window.InboxPageShown);
        Assert.Equal([k.Note], DrawnInboxLines(t));
    });

    // Task d5c3b3a9: a subtask's page shown from outside (the bar, a link) stays when a terminal in front moves the
    // selection to another task. The selection was what kept the subtask from folding into its parent ("Subtasks"
    // unticked), so the next redraw folded it and the page went back to the list.
    [Fact]
    public void A_subtasks_page_stays_when_a_terminal_in_front_moves_the_selection() => StaThread.Run(() =>
    {
        var selection = new TaskSelection();
        using var t = Build(selection: selection);
        var k = InboxTasks(t);
        var parent = t.Tasks.AddNote("Parent errand", t.Gepha).Value.Id;
        var sub = t.Tasks.AddNote("Child errand", t.Gepha).Value.Id;
        t.Tasks.SetParent(sub, parent);
        t.Harness.Manager.SaveTasksPanel(t.Harness.Manager.State.TasksPanel! with { HideSubtasks = true });
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(sub);
        Assert.Equal(sub, t.Window.InboxPageShown);

        selection.Select(k.Working);
        t.Controller.Reveal();
        t.Tasks.SetStatusLine(k.Working, "Reading the diff");

        Assert.Equal(sub, t.Window.InboxPageShown);
        Assert.NotNull(t.Window.InboxPageContent);
    });

    // Task d2851c5d (Petre, on "Add subtask…" in the menu of an Inbox line with a session and subtasks: "add subtask opens
    // the session itself, instead of adding a new subtask"). The menu's item opens the task's page with the subtask box on
    // it, scrolled into view on a chat taller than the page, and Enter adds the subtask. ShowTask drew the list once before
    // it opened the page, and that draw closed the box as one whose thread was gone, so only the page opened.
    [Fact]
    public void Add_subtask_on_an_inbox_lines_menu_opens_its_page_with_the_box_in_view() => StaThread.Run(() =>
    {
        using var t = Build(sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray(),
            openSession: (_, _) => CSharpFunctionalExtensions.Result.Success());
        var parent = t.Tasks.Create("Find what used the limit", t.Gepha, Session("s1")).Value.Id;
        var first = t.Tasks.Create("Compact before resume", t.Gepha, Session("s2")).Value.Id;
        Assert.True(t.Tasks.SetParent(first, Maybe.From(parent)).IsSuccess);
        Enumerable.Range(0, 30).ToList().ForEach(i => Assert.True(t.Tasks.Comment(parent, Maybe<string>.None, $"Comment {i}").IsSuccess));
        // A long description puts the box well below the page's top, so there is page above it for a PageUp to show.
        t.Tasks.Describe(parent, string.Join("\n\n", Enumerable.Range(0, 20).Select(i => $"Paragraph {i} of the brief")));
        t.Controller.Show();
        ChooseInbox(t);
        Assert.Null(t.Window.InboxPageShown);

        t.Window.BeginSubtaskAdd(parent);

        Assert.Equal(parent, t.Window.InboxPageShown);
        var box = t.Window.SubtaskBoxShown;
        Assert.NotNull(box);
        Assert.Contains(box, Inside(t.Window.InboxPageContent!));
        // In the page's view, not out of sight above a page opened at its end.
        var scroller = Inside(t.Window.InboxPageContent!).OfType<ScrollViewer>().First(s => Inside(s).Contains(box));
        Assert.True(scroller.ScrollableHeight > 0, "the chat should be taller than the page");
        var top = box.TranslatePoint(new Point(0, 0), (UIElement)scroller.Content).Y;
        Assert.InRange(top, scroller.VerticalOffset, scroller.VerticalOffset + scroller.ViewportHeight - box.ActualHeight);

        // The page is held at the box only until he scrolls it himself: a PageUp from the box ends the hold, so the page
        // goes up and stays up, where without that KeepPlace snapped it straight back down to the box (the review of task
        // d2851c5d: the scroller is not focusable, so its own key handler, which ends a hold, never runs for a key).
        var held = scroller.VerticalOffset;
        Assert.True(held > 0, "the box should sit below the page's top, or a PageUp proves nothing");
        Assert.True(t.Window.Press(Key.PageUp, ModifierKeys.None));
        scroller.UpdateLayout();
        Assert.True(scroller.VerticalOffset < held, $"PageUp should leave the page above {held}, not {scroller.VerticalOffset}");

        Assert.True(t.Window.TypeSubtask("Usage watch", Key.Enter));
        var added = t.Tasks.Board.Tasks.Single(x => x.Title == "Usage watch");
        Assert.Equal(Maybe.From(parent), added.ParentId);
    });

    // A kind button on the bar (task a0dabf4c, TasksBoard.ShowKind): Stats drawn over the Inbox hides its list, so the
    // press puts Stats away and lands on the kind's tab.
    [Fact]
    public void A_kind_button_pressed_over_stats_shows_the_inbox_on_the_needs_you_tab() => StaThread.Run(() =>
    {
        using var t = Build();
        InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.Actions!.ShowStats!();
        Assert.Null(t.Window.InboxShown);

        t.Controller.ShowKind(BarKind.Finished);

        Assert.False(t.Window.StatsShown);
        Assert.NotNull(t.Window.InboxShown);
        Assert.Equal(InboxTab.NeedsYou, t.Window.InboxTabShown);
    });

    // The bar counts tasks on every workspace, so the press lifts the saved "Current workspace" filter for this look only.
    [Fact]
    public void A_kind_button_lists_a_task_on_another_workspace_without_changing_the_saved_filter() => StaThread.Run(() =>
    {
        using var t = Build();
        var k = InboxTasks(t);
        SwitchTo(t, t.Gepha);
        Assert.True(t.Harness.Manager.SaveTasksPanel((t.Harness.Manager.State.TasksPanel ?? TasksPanelState.Default) with { CurrentWorkspace = true, Inbox = true }).IsSuccess);
        t.Controller.Show();
        Assert.DoesNotContain(k.Done, t.Window.InboxShown!.Lines.Select(l => l.Id));

        t.Controller.ShowKind(BarKind.Finished);

        Assert.Contains(k.Done, t.Window.InboxShown!.Lines.Select(l => l.Id));
        Assert.True(t.Harness.Manager.State.TasksPanel!.CurrentWorkspace);
    });

    // A workspace added to a project while the Inbox is open (task 6ebd2701, Petre: "added BackendAPITasks, but inbox
    // doesn't move it to the correct org immediately without a restart"). The project starts folded, so once the
    // workspace joins it, the workspace's lines go behind the project's line at once, with no restart.
    [Fact]
    public void A_workspace_added_to_a_project_moves_under_it_at_once() => StaThread.Run(() =>
    {
        using var t = Build();
        var gepha = t.Tasks.AddNote("GEPHA one", t.Gepha).Value.Id;
        var sparrow = t.Tasks.AddNote("Sparrow one", t.Sparrow).Value.Id;
        // A project is a bar group now: "Org" starts with GEPHA, and Sparrow joins it below.
        var project = t.Harness.Manager.CreateGroup("Org", t.Gepha).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        bool Drawn(Guid id) => Inside(t.Window).OfType<Button>().Any(b => b.Tag is Guid tag && tag == id);
        Assert.False(Drawn(gepha));
        Assert.True(Drawn(sparrow));

        Assert.True(t.Harness.Manager.MoveIntoGroup(t.Sparrow, project).IsSuccess);

        Assert.False(Drawn(sparrow));
    });

    // A project's name on its Inbox line is in its group's colour (Deskbar task 2f6328f8, Petre pointed at the plain
    // white names). A recolour shows at once, and a group set to "no colour" keeps the plain ink.
    [Fact]
    public void A_projects_name_wears_its_groups_colour() => StaThread.Run(() =>
    {
        using var t = Build();
        t.Tasks.AddNote("GEPHA one", t.Gepha);
        t.Tasks.AddNote("Sparrow one", t.Sparrow);
        var project = t.Harness.Manager.CreateGroup("Org", t.Gepha).Value.Id;
        Assert.True(t.Harness.Manager.SetGroupColor(project, "#19D3B5").IsSuccess);
        t.Controller.Show();
        ChooseInbox(t);
        t.Window.ChooseInboxTab(InboxTab.Notes);
        Color NameColour() => ((SolidColorBrush)Inside(Inside(t.Window).OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == $"inbox-project-{project}"))
            .OfType<TextBlock>().Single(x => x.Text == "Org").Foreground).Color;
        Assert.Equal(Color.FromRgb(0x19, 0xD3, 0xB5), NameColour());

        Assert.True(t.Harness.Manager.SetGroupColor(project, "#FF8A2B").IsSuccess);
        Assert.Equal(Color.FromRgb(0xFF, 0x8A, 0x2B), NameColour());

        Assert.True(t.Harness.Manager.SetGroupColor(project, "none").IsSuccess);
        Assert.Equal(((SolidColorBrush)InboxLook.Ink).Color, NameColour());
    });
}
