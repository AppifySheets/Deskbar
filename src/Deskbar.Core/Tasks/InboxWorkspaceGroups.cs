using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE INBOX'S LINES GROUPED BY WORKSPACE, pure (Deskbar task 5fbb78ea, "add grouping by workspaces", from a screenshot of
// the Claude tab under "Everywhere": 86 lines stopped on the usage limit, iam.ge and Deskbar lines mixed together, so the
// lines of one workspace could only be found by reading every chip).
//
// WHEN: only while the panel shows every workspace ("Everywhere", TaskWorkspaceFilter.Any) and the tabs apply. Under
// "This workspace" or a workspace picked in the Filter sheet every line is from one workspace, so there is nothing to
// group; a search lists its matches in one list, in the List's order, and stays that way.
//
// HOW: INSIDE each section, never across sections. The sections say what needs doing first (a question before a quiet
// session before a deploy), and that order is the point of the Inbox, so a workspace never pulls a line out of its
// section. Within a section the lines are put into runs, one per workspace, and a section that holds lines of more than
// one workspace gets a small caption over each run (the workspace's dot, its name and its count; TasksWindow.Inbox draws
// it). A section whose lines are all of one workspace gets no captions: the chips already say it, and a caption over a
// single run would only add a line.
//
// THE RUNS' ORDER is the workspaces' order on the bar (the caller passes the workspace ids in that order), with the free
// tasks and those whose workspace is gone last. First appearance was the other candidate (the workspace of the section's
// newest line first); it was not taken because the runs would then trade places every time a line was updated, and the
// eye looks for iam.ge where it was a minute ago. Inside a run the List's order stands (OrderBy is stable).
//
// A BLOCK MOVES WHOLE, as it does between tabs (InboxTabs' header): a subtask drawn under its parent (InboxLine.Nested)
// goes with its parent into the parent's run, even when the subtask itself is on another workspace, and its Group says
// so, so the caption over the run counts and frames the block the way it is drawn.
public static class InboxWorkspaceGroups
{
    /// <summary>
    /// The lines with every section's lines in runs by workspace, each line's <see cref="InboxLine.Group"/> set to its
    /// block's workspace (none for a free task, or one whose workspace is no longer in <paramref name="order"/>). The lines
    /// must be in the order <see cref="InboxTabs.Split"/> left them, sections together.
    /// </summary>
    /// <param name="lines">The Inbox's lines, by section, then the List's order.</param>
    /// <param name="workspaceOf">A task's workspace, none for a free task.</param>
    /// <param name="order">The workspaces in the bar's order.</param>
    public static IReadOnlyList<InboxLine> Arrange(IReadOnlyList<InboxLine> lines, Func<Guid, Maybe<Guid>> workspaceOf, IReadOnlyList<Guid> order)
    {
        var rank = order.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        // A workspace the bar no longer has reads as none, as the line's chip does (TasksBoard.PlaceOf).
        Maybe<Guid> Known(Maybe<Guid> workspace) => workspace.Where(rank.ContainsKey);
        int RankOf(Maybe<Guid> workspace) => workspace.Map(id => rank[id]).GetValueOrDefault(int.MaxValue);
        return BlocksOf(lines)
            .GroupBy(block => block[0].Section)
            .SelectMany(section => section
                .Select(block => (block, workspace: Known(workspaceOf(block[0].Id))))
                .OrderBy(x => RankOf(x.workspace))
                .SelectMany(x => x.block.Select(line => line with { Group = x.workspace })))
            .ToArray();
    }

    // The lines cut into blocks: a line not drawn under a parent starts one, and the nested lines after it join it. A nested
    // line that opens a section (which only a hand-edited file could make) starts a block of its own.
    static IReadOnlyList<IReadOnlyList<InboxLine>> BlocksOf(IReadOnlyList<InboxLine> lines) =>
        lines.Aggregate(new List<List<InboxLine>>(), (blocks, line) =>
        {
            if (line.Nested && blocks.Count > 0 && blocks[^1][0].Section == line.Section) blocks[^1].Add(line);
            else blocks.Add([line]);
            return blocks;
        });

    /// <summary>
    /// The workspace caption to draw over the line at <paramref name="index"/>, none when it continues a run, is not
    /// grouped, or its section holds one workspace only (see the header). The count is the run's lines, subtasks drawn
    /// under a parent not counted, as the section's own caption counts them.
    /// </summary>
    public static Maybe<(Maybe<Guid> Workspace, int Count)> CaptionAt(IReadOnlyList<InboxLine> lines, int index)
    {
        var line = lines[index];
        if (line.Group is not { } group) return Maybe.None;
        var above = index > 0 ? lines[index - 1] : null;
        if (above is not null && above.Section == line.Section && above.Group == group) return Maybe.None;
        var section = lines.Where(l => l.Section == line.Section).ToArray();
        if (section.Select(l => l.Group).Distinct().Count() < 2) return Maybe.None;
        return (group, section.Count(l => l.Group == group && !l.Nested));
    }
}
