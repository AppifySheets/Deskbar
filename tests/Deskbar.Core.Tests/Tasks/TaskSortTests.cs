using CSharpFunctionalExtensions;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Sorting the tasks panel's lines and the Stats view's money (Deskbar task b6afd4f1, TaskSorts and TaskStats.SpendingOf):
// a sort orders lines inside each group or caption, never across them; a subtask moves with its parent; a task with no
// cost goes last both ways; the Stats view counts what was spent inside its seven days.
public sealed class TaskSortTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);

    static TaskItem Task(string title, decimal? dollars = null, int hoursOld = 1, Guid? parent = null, TaskStatus status = TaskStatus.Backlog,
        params (DateOnly Day, decimal Dollars)[] days) =>
        new TaskItem(Guid.NewGuid(), title, Maybe<Guid>.None, status, "", Maybe<string>.None, Now.AddHours(-hoursOld), Now, Now, [], [])
        {
            ParentId = parent is { } p ? Maybe.From(p) : Maybe<Guid>.None,
            Cost = dollars is { } d ? Maybe.From(CostOf(d, days)) : Maybe<TaskCost>.None,
        };

    static TaskCost CostOf(decimal dollars, (DateOnly Day, decimal Dollars)[] days) =>
        new([new SessionCost("s1", 1, 2, 3, 4, dollars, 1, 10, Now, [new ModelCost("claude-opus-5-5", 10, dollars)],
            days.Length > 0 ? days.Select(d => new DayCost(d.Day, 10, d.Dollars)).ToArray() : [new DayCost(DateOnly.FromDateTime(Now.Date), 10, dollars)])]);

    static IReadOnlyList<string> Titles(IEnumerable<TaskItem> tasks) => tasks.Select(t => t.Title).ToArray();

    // --- the headers' cycles ---

    [Fact]
    public void The_cost_header_goes_costliest_then_cheapest_then_back_to_your_order()
    {
        Assert.Equal(TaskSort.CostliestFirst, TaskSorts.NextOnCost(TaskSort.Own));
        Assert.Equal(TaskSort.CheapestFirst, TaskSorts.NextOnCost(TaskSort.CostliestFirst));
        Assert.Equal(TaskSort.Own, TaskSorts.NextOnCost(TaskSort.CheapestFirst));
        // From a time sort, the cost header starts its own cycle.
        Assert.Equal(TaskSort.CostliestFirst, TaskSorts.NextOnCost(TaskSort.LongestFirst));
    }

    [Fact]
    public void The_age_header_goes_longest_then_most_recent_then_back_to_your_order()
    {
        Assert.Equal(TaskSort.LongestFirst, TaskSorts.NextOnAge(TaskSort.Own));
        Assert.Equal(TaskSort.RecentFirst, TaskSorts.NextOnAge(TaskSort.LongestFirst));
        Assert.Equal(TaskSort.Own, TaskSorts.NextOnAge(TaskSort.RecentFirst));
        Assert.Equal(TaskSort.LongestFirst, TaskSorts.NextOnAge(TaskSort.CostliestFirst));
    }

    // --- the List's groups ---

    [Fact]
    public void Costliest_first_sorts_inside_each_group_and_keeps_the_groups()
    {
        var waiting = new TaskGroup(TaskGroupKind.WaitingOnYou, [Task("w cheap", 5m), Task("w dear", 25m)]);
        var backlog = new TaskGroup(TaskGroupKind.IV, [Task("b mid", 8m), Task("b dear", 39m), Task("b cheap", 1m)]);

        var sorted = TaskSorts.Sorted([waiting, backlog], new HashSet<Guid>(), TaskSort.CostliestFirst);

        Assert.Equal([TaskGroupKind.WaitingOnYou, TaskGroupKind.IV], sorted.Select(g => g.Kind));
        Assert.Equal(["w dear", "w cheap"], Titles(sorted[0].Tasks));
        Assert.Equal(["b dear", "b mid", "b cheap"], Titles(sorted[1].Tasks));
    }

    [Fact]
    public void A_task_with_no_cost_goes_last_whichever_way_the_cost_is_sorted()
    {
        var group = new TaskGroup(TaskGroupKind.IV, [Task("none"), Task("dear", 9m), Task("cheap", 1m)]);

        Assert.Equal(["dear", "cheap", "none"], Titles(TaskSorts.Sorted([group], new HashSet<Guid>(), TaskSort.CostliestFirst)[0].Tasks));
        Assert.Equal(["cheap", "dear", "none"], Titles(TaskSorts.Sorted([group], new HashSet<Guid>(), TaskSort.CheapestFirst)[0].Tasks));
    }

    [Fact]
    public void A_subtask_drawn_under_its_parent_moves_with_it()
    {
        var parent = Task("parent", 2m);
        var child = Task("child", 50m, parent: parent.Id);
        var other = Task("other", 10m);
        var group = new TaskGroup(TaskGroupKind.IV, [parent, child, other]);

        var sorted = TaskSorts.Sorted([group], new HashSet<Guid> { child.Id }, TaskSort.CostliestFirst);

        // The block sorts by the parent's own cost, not the child's, and the child stays right under the parent.
        Assert.Equal(["other", "parent", "child"], Titles(sorted[0].Tasks));
    }

    [Fact]
    public void Longest_first_is_the_oldest_task_first_and_recent_first_the_newest()
    {
        var group = new TaskGroup(TaskGroupKind.IV, [Task("day", hoursOld: 24), Task("hour", hoursOld: 1), Task("week", hoursOld: 168)]);

        Assert.Equal(["week", "day", "hour"], Titles(TaskSorts.Sorted([group], new HashSet<Guid>(), TaskSort.LongestFirst)[0].Tasks));
        Assert.Equal(["hour", "day", "week"], Titles(TaskSorts.Sorted([group], new HashSet<Guid>(), TaskSort.RecentFirst)[0].Tasks));
    }

    [Fact]
    public void Your_order_and_ties_keep_the_order_the_lines_had()
    {
        var group = new TaskGroup(TaskGroupKind.IV, [Task("a", 5m), Task("b", 9m), Task("c", 5m)]);
        var groups = new[] { group };

        Assert.Same(groups, TaskSorts.Sorted(groups, new HashSet<Guid>(), TaskSort.Own));
        Assert.Equal(["a", "c", "b"], Titles(TaskSorts.Sorted(groups, new HashSet<Guid>(), TaskSort.CheapestFirst)[0].Tasks));
    }

    // --- the Inbox's captions ---

    static InboxLine Line(Guid id, InboxSection section, int hoursAgo, bool nested = false, Maybe<Guid>? group = null) =>
        new(id, InboxTab.NeedsYou, section, InboxMark.Asks, Now.AddHours(-hoursAgo), nested, false) { Group = group };

    [Fact]
    public void The_inbox_sorts_each_caption_by_the_time_its_lines_show_and_never_mixes_captions()
    {
        var (q1, q2, m1, m2) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var sections = Enum.GetValues<InboxSection>();
        var (first, second) = (sections[0], sections[1]);
        var view = new InboxView(true, [Line(q1, first, 1), Line(q2, first, 30), Line(m1, second, 2), Line(m2, second, 50)]);

        var sorted = TaskSorts.Sorted(view, TaskSort.LongestFirst, _ => null, _ => false);

        Assert.Equal([q2, q1, m2, m1], sorted.Lines.Select(l => l.Id));
    }

    [Fact]
    public void The_inbox_keeps_each_workspace_run_apart_and_a_subtask_under_its_parent()
    {
        var (a, aChild, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var section = Enum.GetValues<InboxSection>()[0];
        var (deskbar, iam) = (Maybe.From(Guid.NewGuid()), Maybe.From(Guid.NewGuid()));
        var view = new InboxView(true, [Line(a, section, 1, group: deskbar), Line(aChild, section, 99, nested: true, group: deskbar),
            Line(b, section, 5, group: deskbar), Line(c, section, 9, group: iam)]);
        var costs = new Dictionary<Guid, decimal?> { [a] = 1m, [aChild] = 99m, [b] = 7m, [c] = 100m };

        var sorted = TaskSorts.Sorted(view, TaskSort.CostliestFirst, id => costs[id], _ => false);

        // Deskbar's run sorts on its own (b before a's block); iam.ge's dearer line stays in its own run, after it.
        Assert.Equal([b, a, aChild, c], sorted.Lines.Select(l => l.Id));
    }

    // --- Stats: what was spent ---

    [Fact]
    public void Stats_count_what_each_task_spent_inside_the_seven_days_closed_tasks_included()
    {
        var today = DateOnly.FromDateTime(Now.Date);
        var old = Task("woke yesterday", 30m, status: TaskStatus.InProgress, days: [(today.AddDays(-20), 28m), (today.AddDays(-1), 2m)]);
        var closed = Task("finished this week", 12m, status: TaskStatus.Closed, days: [(today.AddDays(-6), 12m)]);
        var outside = Task("last month", 50m, days: [(today.AddDays(-7), 50m)]);
        var none = Task("no sessions");
        var board = new TaskBoard([old, closed, outside, none]);

        var stats = TaskStats.Of(board, Now, TimeZoneInfo.Utc);

        Assert.Equal(14m, stats.SpentThisWeek);
        Assert.Equal(["finished this week", "woke yesterday"], stats.Costliest.Select(s => s.Task.Title));
        Assert.Equal([12m, 2m], stats.Costliest.Select(s => s.Dollars));
    }

    [Fact]
    public void Stats_list_at_most_eight_of_the_costliest()
    {
        var board = new TaskBoard(Enumerable.Range(1, 12).Select(i => Task($"t{i}", i)).ToArray());

        var stats = TaskStats.Of(board, Now, TimeZoneInfo.Utc);

        Assert.Equal(TaskStats.CostliestShown, stats.Costliest.Count);
        Assert.Equal("t12", stats.Costliest[0].Task.Title);
        Assert.Equal(78m, stats.SpentThisWeek);
    }

    // --- the saved state ---

    [Fact]
    public void Column_widths_saved_before_the_cost_column_load_with_its_usual_width()
    {
        var saved = """{"Status":72,"Sessions":70,"Assignee":42,"Age":40,"Workspace":72}""";

        var widths = System.Text.Json.JsonSerializer.Deserialize<TaskColumnWidths>(saved)!;

        Assert.Equal(TaskColumnWidths.DefaultCost, widths.Cost);
        Assert.Equal(TaskColumnWidths.DefaultCost, (TasksPanelState.Default with { Columns = widths with { Cost = 0 } }).ColumnWidths.Cost);
        Assert.Equal(TaskSort.Own, TasksPanelState.Default.Sort);
    }
}
