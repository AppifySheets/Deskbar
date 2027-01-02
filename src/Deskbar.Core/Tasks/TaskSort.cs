namespace Deskbar.Core.Tasks;

// SORTING THE TASKS PANEL'S LINES (Deskbar task b6afd4f1, "Task cost: sortable Cost column in the panel and costliest
// tasks in Stats"). Petre's picks on the task's mockups: option A, "sort inside each group", for the List; then "i want
// sorting in the inbox as well, by that hour as well, not necessarily by cost", built as the Inbox board drew it.
//
//   THE GROUPS STAY. A sort orders the lines INSIDE each group of the List (Waiting on you, Claude working, the
//   quadrants, Done) and inside each caption of the Inbox (Questions, Ready to merge, ..., and the workspace runs under
//   Everywhere), never across them: the panel's first job is to put what needs Petre on top, and a sort that pulled the
//   dearest backlog task above a question would undo that. Option B, one flat list with the groups dropped, was the
//   other choice and was not taken.
//
//   A SUBTASK STAYS UNDER ITS PARENT. The List and the Inbox draw a subtask right under its parent (TaskViews
//   .UnderParents, a line's Nested); the parent and the lines under it are one block, sorted by the parent's own value,
//   and the block keeps its inside order. Sorting the subtasks on their own would tear them from the parent they are
//   drawn under.
//
//   ONE SORT FOR BOTH VIEWS, kept with the panel (TasksPanelState.Sort), so switching between the List and the Inbox
//   keeps it, and so does closing the panel. "Your order" (Own) is the order the lines had before sorting existed: the
//   drag order and the groups' own rules. Ties keep that order too (every sort here is stable).
//
//   WHAT "TIME" IS in each view: the List's Age column (how long ago the task was added, TaskItem.Created), and the
//   Inbox line's time (how long the line has been in the state its mark shows, InboxLine.Since). Each view sorts by the
//   time it shows, so a sorted column always reads in order. Longest first is the oldest time first.
//
//   COST is the dollars the task's sessions spent on it, at API list prices (TaskItem.Cost, task b0fd7957), the figure
//   the List's Cost column and the Inbox line show. A task with no cost recorded (no session, or none counted yet) has
//   no figure and goes after every task that has one, whichever way the cost is sorted: "no figure" is not "cheapest".
//
// While the lines are sorted, dragging a line is off (TasksWindow.DragPress): a drop places a line between two others,
// and in a sorted list the next redraw would move it straight back.

/// <summary>How the tasks panel orders the lines inside each group (List) or caption (Inbox).</summary>
public enum TaskSort
{
    /// <summary>The order the lines have without a sort: the drag order and each group's own rules.</summary>
    Own,
    /// <summary>The oldest time first: the List's age, the Inbox line's time in its state.</summary>
    LongestFirst,
    /// <summary>The newest time first.</summary>
    RecentFirst,
    /// <summary>The highest cost first; tasks with no cost last.</summary>
    CostliestFirst,
    /// <summary>The lowest cost first; tasks with no cost still last.</summary>
    CheapestFirst,
}

public static class TaskSorts
{
    /// <summary>
    /// What a click on the List's Cost header does: from any other sort to costliest first, then cheapest first, then
    /// back to your order.
    /// </summary>
    public static TaskSort NextOnCost(TaskSort sort) => sort switch
    {
        TaskSort.CostliestFirst => TaskSort.CheapestFirst,
        TaskSort.CheapestFirst => TaskSort.Own,
        _ => TaskSort.CostliestFirst,
    };

    /// <summary>What a click on the List's Age header does: longest first, then most recent first, then your order.</summary>
    public static TaskSort NextOnAge(TaskSort sort) => sort switch
    {
        TaskSort.LongestFirst => TaskSort.RecentFirst,
        TaskSort.RecentFirst => TaskSort.Own,
        _ => TaskSort.LongestFirst,
    };

    /// <summary>Whether the sort orders by time (the Age column, the Inbox line's time).</summary>
    public static bool ByTime(TaskSort sort) => sort is TaskSort.LongestFirst or TaskSort.RecentFirst;

    /// <summary>Whether the sort orders by cost.</summary>
    public static bool ByCost(TaskSort sort) => sort is TaskSort.CostliestFirst or TaskSort.CheapestFirst;

    /// <summary>The sort in a few words, for the Inbox's Sort button and the menus: "your order", "longest first".</summary>
    public static string Words(TaskSort sort) => sort switch
    {
        TaskSort.LongestFirst => "longest first",
        TaskSort.RecentFirst => "most recent first",
        TaskSort.CostliestFirst => "costliest first",
        TaskSort.CheapestFirst => "cheapest first",
        _ => "your order",
    };

    /// <summary>A task's cost in dollars, or null while it has none recorded.</summary>
    public static decimal? DollarsOf(TaskItem task) => task.Cost.HasValue ? task.Cost.Value.Dollars : (decimal?)null;

    /// <summary>
    /// The List's groups with each group's lines sorted (see the header): by the task's age for the time sorts, by its
    /// cost for the cost sorts, a subtask drawn under its parent (<paramref name="nested"/>) moving with the parent. Your
    /// order gives the groups back as they are.
    /// </summary>
    public static IReadOnlyList<TaskGroup> Sorted(IReadOnlyList<TaskGroup> groups, IReadOnlySet<Guid> nested, TaskSort sort) =>
        sort == TaskSort.Own
            ? groups
            : groups.Select(g => g with { Tasks = Blocks(g.Tasks, t => nested.Contains(t.Id), t => t.Created, DollarsOf, sort) }).ToArray();

    /// <summary>
    /// The Inbox's lines with each caption's lines sorted (see the header): a run of lines that share a section and a
    /// workspace group (InboxLine.Group, set while the Inbox groups by workspace) is one caption's, and is sorted on its
    /// own, by the line's time (InboxLine.Since) or by its task's cost (<paramref name="dollarsOf"/>, null for none). A
    /// line drawn under its parent (InboxLine.Nested) moves with the parent. Your order gives the view back as it is.
    /// The <paramref name="closed"/> tasks' lines are sorted on their own too.
    /// </summary>
    // CLOSED LINES ARE A RUN OF THEIR OWN (Deskbar task 43592bc5): a search or the Open and closed filter lists everything in
    // one section, so without this "most recent first" put a task closed just now above the open ones.
    public static InboxView Sorted(InboxView view, TaskSort sort, Func<Guid, decimal?> dollarsOf, Func<Guid, bool> closed) =>
        sort == TaskSort.Own
            ? view
            : view with
            {
                Lines = Runs(view.Lines, l => (l.Section, l.Group, closed(l.Id)))
                    .SelectMany(run => Blocks(run, l => l.Nested, l => l.Since, l => dollarsOf(l.Id), sort))
                    .ToArray(),
            };

    /// <summary>
    /// Items in blocks sorted by their head (see the header): an item that is not <paramref name="nested"/> starts a block,
    /// and every nested item after it joins that block. The blocks are ordered by the head's time or cost, stably, and
    /// each keeps its own inside order. An item with no cost goes after every item that has one, both ways.
    /// </summary>
    public static IReadOnlyList<T> Blocks<T>(IReadOnlyList<T> items, Func<T, bool> nested, Func<T, DateTimeOffset> time,
        Func<T, decimal?> cost, TaskSort sort)
    {
        if (sort == TaskSort.Own || items.Count < 2) return items;
        var blocks = items.Aggregate(new List<List<T>>(), (all, item) =>
        {
            if (all.Count == 0 || !nested(item)) all.Add([]);
            all[^1].Add(item);
            return all;
        });
        IEnumerable<List<T>> ordered = sort switch
        {
            TaskSort.LongestFirst => blocks.OrderBy(b => time(b[0])),
            TaskSort.RecentFirst => blocks.OrderByDescending(b => time(b[0])),
            // Those with a figure first (false sorts before true), then by the figure.
            TaskSort.CostliestFirst => blocks.OrderBy(b => cost(b[0]) is null).ThenByDescending(b => cost(b[0]) ?? 0m),
            _ => blocks.OrderBy(b => cost(b[0]) is null).ThenBy(b => cost(b[0]) ?? 0m),
        };
        return ordered.SelectMany(b => b).ToArray();
    }

    // Consecutive items that share a key, in order: the Inbox's captions, each sorted on its own.
    static IEnumerable<IReadOnlyList<T>> Runs<T, TKey>(IReadOnlyList<T> items, Func<T, TKey> key) =>
        items.Aggregate(new List<List<T>>(), (all, item) =>
        {
            if (all.Count == 0 || !EqualityComparer<TKey>.Default.Equals(key(all[^1][0]), key(item))) all.Add([]);
            all[^1].Add(item);
            return all;
        });
}
