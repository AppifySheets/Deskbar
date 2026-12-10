using System.Windows.Automation;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// The bar's "running · pending" chip (Deskbar task bb7c200c; FloatingBar.RunChip.cs, ClaudeRuns): an add box's start opens
// nothing, and this chip gathers every task Claude runs or is about to run, whoever it is assigned to, with a list that
// opens the task.
public partial class FloatingBarTaskListTests
{
    static IReadOnlyList<Button> RunChips(ListBar t) =>
        Inside(t.List).OfType<Button>().Where(b => Equals(b.Tag, "task-runs")).ToList();

    [Fact]
    public void The_chip_counts_claudes_tasks_running_and_a_start_in_flight_whoever_they_are_assigned_to() => StaThread.Run(() =>
    {
        var starting = new HashSet<string> { "Fix the login redirect" };
        using var t = Build(knowsActivity: () => true, claudeBusy: task => task.Sessions.Any(s => s.Id == "s1"),
            claudeStarting: task => starting.Contains(task.Title));
        ClaudeLines(t, on: false);
        // A full bar, so every kind has folded into its button (task 700c05fa).
        FillBar(t);
        var busy = t.Tasks.Create("Cache the icon lookups", t.Gepha, Session("s1")).Value.Id;
        var idle = t.Tasks.Create("Quick find typing lag", t.Gepha, Session("s2")).Value.Id;
        new[] { busy, idle }.ToList().ForEach(id => t.Tasks.SetStatus(id, Deskbar.Core.Tasks.TaskStatus.InProgress));
        // A question waits on the user: its kind button counts it, the chip does not.
        var asking = t.Tasks.Create("Strip height", t.Gepha, Session("s3")).Value.Id;
        t.Tasks.Ask(asking, "Is 32 high enough?");
        // The note an add box just started: no session yet, its start in flight.
        t.Tasks.AddNote("Fix the login redirect", t.Gepha);
        t.Bar.UpdateLayout();

        Assert.Equal("1 working · 1 idle · 1 pending", t.Bar.RunChipText);
        Assert.Equal(["Fix the login redirect", "Cache the icon lookups", "Quick find typing lag"], t.Bar.RunsShown.Select(r => r.Title));
        Assert.Equal(["starting", "working", "idle"], t.Bar.RunsShown.Select(r => r.Words));
        Assert.Single(RunChips(t));
        // The question keeps its own button; "working" counts the turn in flight as before (task f32b14d0).
        Assert.Equal(["1 question", "1 working"], t.Bar.TaskKindTexts);

        // The start found its session: the chip follows the next paint.
        starting.Clear();
        t.Tasks.SetStatusLine(busy, "still at it");
        t.Bar.UpdateLayout();
        Assert.Equal("1 working · 1 idle", t.Bar.RunChipText);
    });

    // The busy machine's hold is pending with its reason (task e543e92e): a session paused for the load, its process alive,
    // is not one more "running", and a carry-on held back with no live session still counts, as the Claude card's teal chip
    // counts it.
    [Fact]
    public void A_task_the_busy_machine_holds_is_pending_with_live_session_or_not() => StaThread.Run(() =>
    {
        using var t = Build(knowsActivity: () => true, claudeBusy: task => task.Sessions.Any(s => s.Id == "s1"));
        ClaudeLines(t, on: false);
        var busy = t.Tasks.Create("Cache the icon lookups", t.Gepha, Session("s1")).Value.Id;
        var paused = t.Tasks.Create("Bar blink on window switch", t.Gepha, Session("s2")).Value.Id;
        var carryOn = t.Tasks.Create("Quick find typing lag", t.Gepha, Session("s3")).Value.Id;
        new[] { busy, paused, carryOn }.ToList().ForEach(id => t.Tasks.SetStatus(id, Deskbar.Core.Tasks.TaskStatus.InProgress));
        t.Tasks.SetStatusLine(paused, BusyPause.Line);
        t.Tasks.SessionEnded("s3");
        t.Tasks.SetStatusLine(carryOn, BusyPause.CarryOnLine + CarryOnWait.Joint + "machine busy");
        t.Bar.UpdateLayout();

        Assert.Equal("1 working · 2 pending", t.Bar.RunChipText);
        Assert.Equal(["machine busy", "machine busy", "working"], t.Bar.RunsShown.Select(r => r.Words));
        Assert.Equal(["Cache the icon lookups"], t.Bar.RunsShown.Where(r => r.Phase == RunPhase.Running).Select(r => r.Title));
    });

    // Nothing runs and nothing waits to: no chip, and with no kind button either the row stays hidden.
    [Fact]
    public void With_nothing_running_there_is_no_chip() => StaThread.Run(() =>
    {
        using var t = Build();
        ClaudeLines(t, on: false);
        t.Tasks.AddNote("Book the dentist", t.Gepha);
        t.Bar.UpdateLayout();

        Assert.Equal("", t.Bar.RunChipText);
        Assert.Empty(RunChips(t));
    });

    // The chip counts every assignee, so it stays when "Claude lines on the bar" brings the user's Claude lines back.
    [Fact]
    public void The_chip_shows_with_claude_lines_on_the_bar_too() => StaThread.Run(() =>
    {
        using var t = Build();
        ClaudeLines(t, on: true);
        var id = t.Tasks.Create("Cache the icon lookups", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.SetStatus(id, Deskbar.Core.Tasks.TaskStatus.InProgress);
        t.Bar.UpdateLayout();

        Assert.Equal("1 working", t.Bar.RunChipText);
        Assert.Single(RunChips(t));
    });

    // The list: pending, then running, the last add-box start lit; a line's click opens that task's own window.
    [Fact]
    public void The_list_lights_the_last_add_start_and_a_click_opens_its_window() => StaThread.Run(() =>
    {
        var opened = new List<Guid>();
        Guid added = default;
        using var t = Build(claudeStarting: task => task.Id == added, lastAddStart: () => Maybe.From(added), openTaskWindow: opened.Add);
        ClaudeLines(t, on: false);
        var running = t.Tasks.Create("Cache the icon lookups", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.SetStatus(running, Deskbar.Core.Tasks.TaskStatus.InProgress);
        added = t.Tasks.AddNote("Fix the login redirect", t.Gepha).Value.Id;
        // In the app the start's own pulse repaints the bar (ClaudeSessions.Launch, ClaudeActivityChanges); here a board
        // change stands in for it, now that the start is in flight.
        t.Tasks.SetStatusLine(running, "still at it");
        t.Bar.UpdateLayout();

        var menu = t.Bar.RunList(t.Bar.RunsShown, Maybe.From(added));
        var items = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(["Pending", "", "Running", ""], items.Select(i => i.Header as string ?? ""));
        Assert.False(items[0].IsEnabled);
        Assert.Equal("lit", AutomationProperties.GetItemStatus(items[1]));
        Assert.Equal(nameof(RunPhase.Running), AutomationProperties.GetItemStatus(items[3]));

        items[1].RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
        items[3].RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal([added, running], opened);
    });
}
