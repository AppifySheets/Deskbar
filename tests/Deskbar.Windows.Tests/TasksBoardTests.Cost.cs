using System.Windows;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// The tasks panel's cost and sorting (Deskbar task b6afd4f1, Petre's picks on the task's mockups): a Cost column on the
// List's full line whose header sorts each group, the Age header likewise, the Inbox's Sort button over each caption with
// the cost under each line's time, and the Stats view's costliest tasks. The rules themselves are TaskSortTests' (Core).
public partial class TasksBoardTests
{
    // A cost of these dollars, all spent on the day the rig's clock stands at, so the Stats view's seven days hold it.
    static TaskCost Dollars(decimal dollars)
    {
        var day = DateOnly.FromDateTime(Start.ToLocalTime().DateTime);
        return new TaskCost([new SessionCost("s1", 1, 2, 3, 4, dollars, 1, 10, Start,
            [new ModelCost("claude-opus-5-5", 10, dollars)], [new DayCost(day, 10, dollars)])]);
    }

    static string? CostShown(TasksWindow window, Guid id) =>
        Inside(LineOf(window, id)).OfType<TextBlock>().FirstOrDefault(b => Equals(b.Tag, TasksWindow.CostTag))?.Text;

    [Fact]
    public void A_full_line_shows_its_cost_and_the_cost_header_sorts_inside_each_group() => StaThread.Run(() =>
    {
        using var t = Build();
        var cheap = t.Tasks.AddNote("Cheap note", Maybe<Guid>.None).Value.Id;
        var none = t.Tasks.AddNote("Note with no sessions", Maybe<Guid>.None).Value.Id;
        var dear = t.Tasks.AddNote("Dear note", Maybe<Guid>.None).Value.Id;
        var asking = t.Tasks.Create("Asks a question", t.Gepha, Session("s1")).Value.Id;
        t.Tasks.Ask(asking, "Which one?");
        t.Tasks.RecordCosts([(cheap, Dollars(1.5m)), (dear, Dollars(39.2m)), (asking, Dollars(0.5m))]);
        t.Controller.Show();
        var notes = new[] { cheap, none, dear };
        var before = t.Window.Keys.Where(notes.Contains).ToArray();

        Assert.Equal("$1.50", CostShown(t.Window, cheap));
        Assert.Equal("$39.20", CostShown(t.Window, dear));
        Assert.Null(CostShown(t.Window, none));
        Assert.Equal("Cost", t.Window.SortHeaderText(TaskColumn.Cost));

        t.Window.ClickSortHeader(TaskColumn.Cost);

        Assert.Equal(TaskSort.CostliestFirst, t.Harness.Manager.State.TasksPanel!.Sort);
        Assert.Equal("Cost ▼", t.Window.SortHeaderText(TaskColumn.Cost));
        // The question stays on top, though it cost the least: the groups stay, each sorted inside itself.
        Assert.Equal(asking, t.Window.Keys[0]);
        Assert.Equal([dear, cheap, none], t.Window.Keys.Where(notes.Contains));

        t.Window.ClickSortHeader(TaskColumn.Cost);
        Assert.Equal("Cost ▲", t.Window.SortHeaderText(TaskColumn.Cost));
        Assert.Equal([cheap, dear, none], t.Window.Keys.Where(notes.Contains));

        // A third click gives his own order back.
        t.Window.ClickSortHeader(TaskColumn.Cost);
        Assert.Equal(TaskSort.Own, t.Harness.Manager.State.TasksPanel!.Sort);
        Assert.Equal("Cost", t.Window.SortHeaderText(TaskColumn.Cost));
        Assert.Equal(before, t.Window.Keys.Where(notes.Contains));

        // A cost read while the panel is open reaches its line, though nothing else on it changed.
        t.Tasks.RecordCosts([(none, Dollars(7m))]);
        Assert.Equal("$7.00", CostShown(t.Window, none));
    });

    [Fact]
    public void The_age_header_sorts_and_shares_its_sort_with_the_cost_header() => StaThread.Run(() =>
    {
        using var t = Build();
        // The rig's task clock moves a minute a task, so the first note is the oldest.
        var oldest = t.Tasks.AddNote("Oldest", Maybe<Guid>.None).Value.Id;
        var middle = t.Tasks.AddNote("Middle", Maybe<Guid>.None).Value.Id;
        var newest = t.Tasks.AddNote("Newest", Maybe<Guid>.None).Value.Id;
        t.Controller.Show();
        var notes = new[] { oldest, middle, newest };

        t.Window.ClickSortHeader(TaskColumn.Age);
        Assert.Equal("Age ▼", t.Window.SortHeaderText(TaskColumn.Age));
        Assert.Equal([oldest, middle, newest], t.Window.Keys.Where(notes.Contains));

        t.Window.ClickSortHeader(TaskColumn.Age);
        Assert.Equal([newest, middle, oldest], t.Window.Keys.Where(notes.Contains));

        // The Cost header takes over from the Age header: one sort at a time.
        t.Window.ClickSortHeader(TaskColumn.Cost);
        Assert.Equal("Age", t.Window.SortHeaderText(TaskColumn.Age));
        Assert.Equal(TaskSort.CostliestFirst, t.Harness.Manager.State.TasksPanel!.Sort);
    });

    [Fact]
    public void The_inbox_sort_menu_sorts_each_caption_and_a_line_shows_its_cost_beside_its_time() => StaThread.Run(() =>
    {
        using var t = Build();
        var cheap = t.Tasks.Create("Cheap question", t.Gepha, Session("s1")).Value.Id;
        var dear = t.Tasks.Create("Dear question", t.Gepha, Session("s2")).Value.Id;
        t.Tasks.Ask(cheap, "One?");
        t.Tasks.Ask(dear, "Two?");
        t.Tasks.RecordCosts([(cheap, Dollars(2m)), (dear, Dollars(25.69m))]);
        t.Controller.Show();
        ChooseInbox(t);
        var questions = new[] { cheap, dear };

        var cost = Inside(LineOf(t.Window, dear)).OfType<TextBlock>().Single(b => Equals(b.Tag, TasksWindow.InboxCostTag));
        Assert.Equal("$25.69", cost.Text);

        var menu = t.Window.OpenSortMenu();
        var costliest = menu.Items.OfType<MenuItem>().Single(i => i.Header is TextBlock { Text: "Costliest first" });
        costliest.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.IsOpen = false;
        // A redraw waits while a menu is open; closing it lets the held one through.
        t.Window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

        Assert.Equal(TaskSort.CostliestFirst, t.Harness.Manager.State.TasksPanel!.Sort);
        Assert.Equal([dear, cheap], t.Window.InboxShown!.Lines.Select(l => l.Id).Where(questions.Contains));
        // The button says the sort in force.
        Assert.True(HasButtonNamed(t.Window, TasksWindow.SortButtonName));
        Assert.Contains(Inside(ButtonNamed(t.Window, TasksWindow.SortButtonName)).OfType<TextBlock>(), b => b.Text.StartsWith("Costliest"));
    });

    [Fact]
    public void While_sorted_a_line_cannot_be_dragged() => StaThread.Run(() =>
    {
        using var t = Build();
        var first = t.Tasks.AddNote("First", Maybe<Guid>.None).Value.Id;
        t.Tasks.AddNote("Second", Maybe<Guid>.None);
        t.Controller.Show();

        t.Window.DragPress(first, new Point(10, 10));
        Assert.True(t.Window.DragArmed);
        t.Window.DragRelease();

        t.Window.ClickSortHeader(TaskColumn.Age);
        t.Window.DragPress(first, new Point(10, 10));
        Assert.False(t.Window.DragArmed);
    });

    // The slim line has no header to show or undo a sort, so the slim List keeps its own order and its drags under any
    // sort (review of this change); the sort is still saved, for the full List and the Inbox.
    [Fact]
    public void A_slim_list_keeps_its_own_order_and_its_drags_under_a_sort() => StaThread.Run(() =>
    {
        using var t = Build(width: TasksPanelLayout.SlimBelow - 1);
        var first = t.Tasks.AddNote("First", Maybe<Guid>.None).Value.Id;
        t.Tasks.AddNote("Second", Maybe<Guid>.None);
        t.Tasks.AddNote("Third", Maybe<Guid>.None);
        t.Controller.Show();
        var before = t.Window.Keys.ToArray();

        t.Window.Actions!.SortBy!(TaskSort.LongestFirst);

        Assert.Equal(TaskSort.LongestFirst, t.Harness.Manager.State.TasksPanel!.Sort);
        Assert.Equal(before, t.Window.Keys);
        t.Window.DragPress(first, new Point(10, 10));
        Assert.True(t.Window.DragArmed);
        t.Window.DragRelease();
    });

    [Fact]
    public void Stats_list_the_costliest_tasks_of_the_seven_days() => StaThread.Run(() =>
    {
        using var t = Build();
        var cheap = t.Tasks.AddNote("Cheap", Maybe<Guid>.None).Value.Id;
        var dear = t.Tasks.AddNote("Dear", Maybe<Guid>.None).Value.Id;
        t.Tasks.AddNote("No sessions", Maybe<Guid>.None);
        t.Tasks.RecordCosts([(cheap, Dollars(3m)), (dear, Dollars(142.41m))]);
        t.Controller.Show();

        t.Window.Actions!.ShowStats!();

        Assert.Equal([dear, cheap], t.Window.StatsCostliest);
        Assert.Contains(Inside(t.Window).OfType<TextBlock>(), b => Equals(b.Tag, TasksWindow.StatsDollarsTag) && b.Text == "$142.41");
        Assert.Contains(Inside(t.Window).OfType<TextBlock>(), b => b.Text == "$145");
    });
}
