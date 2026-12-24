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
// HOW: WORKSPACE FIRST, THEN THE SECTIONS (task f99d70e7, Petre: "i'd rather have all workspace tasks together, then
// grouped by to merge, etc"). Each workspace's lines are one block, and inside the block the sections (Questions, To
// merge, To deploy, ...) keep the order InboxTabs.Split gave them, so within a workspace a question still comes before a
// merge. The first version (5fbb78ea) did it the other way round, workspaces as runs INSIDE each section, to keep the
// urgency order across the whole tab; with ten workspaces that scattered one workspace's lines over every section, and a
// busy workspace (17 Deskbar questions) can be folded away now (3bec9b6d), which is what the global order was protecting.
// The cost, accepted on the mockup: a question in a workspace low on the bar sits under a busy one unless that is folded.
//
// THE BLOCKS' ORDER is the workspaces' order on the bar (the caller passes the workspace ids in that order), with the free
// tasks and those whose workspace is gone last, as one block. "Most urgent workspace first" was offered on the mockup and
// not taken: the blocks would trade places whenever a task changed state, and the eye looks for iam.ge where it was a
// minute ago. Inside a block the sections' order stands, and inside a section the List's order (OrderBy is stable).
//
// PINNED STAYS ON TOP OF EVERYTHING: a pinned line means "keep it at the top of the Inbox", and inside its workspace's
// block it would not be. So the Pinned section is left out of the grouping: its lines keep no Group, are drawn under the
// Pinned caption above the first workspace, and are never folded with their workspace.
//
// A BLOCK MOVES WHOLE, as it does between tabs (InboxTabs' header): a subtask drawn under its parent (InboxLine.Nested)
// goes with its parent into the parent's workspace, even when the subtask itself is on another workspace, and its Group
// says so, so the caption over the workspace counts and frames the block the way it is drawn.
public static class InboxWorkspaceGroups
{
    /// <summary>
    /// The lines with every workspace's lines together, in the bar's order, the sections kept in their order inside each
    /// workspace; each line's <see cref="InboxLine.Group"/> set to its block's workspace (none for a free task, or one whose
    /// workspace is no longer in <paramref name="order"/>). Pinned lines stay first and get no Group. The lines must be in
    /// the order <see cref="InboxTabs.Split"/> left them, sections together.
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
        var blocks = BlocksOf(lines);
        // The pinned blocks first, as Split left them and ungrouped (see the header).
        var pinned = blocks.Where(block => InboxTabs.IsPinned(block[0].Section)).SelectMany(block => block);
        // Every other block by its workspace's place on the bar. OrderBy is stable, so inside one workspace the blocks keep
        // Split's order, which is by section, then the List's order: the sections come out in their order per workspace.
        var grouped = blocks.Where(block => !InboxTabs.IsPinned(block[0].Section))
            .Select(block => (block, workspace: Known(workspaceOf(block[0].Id))))
            .OrderBy(x => RankOf(x.workspace))
            .SelectMany(x => x.block.Select(line => line with { Group = x.workspace }));
        return pinned.Concat(grouped).ToArray();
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

    // FOLDING A WORKSPACE (task 3bec9b6d, "ability to collapse workspaces"): a click on a workspace's caption hides its
    // lines, in every tab at once (Petre's pick, B of that mockup). Since the workspace is one block now (task f99d70e7),
    // that is one caption per tab, over all of the workspace's sections. The caption stays, with its full count and, while
    // folded, a summary of what is behind it ("Questions 2, To merge 1"), so the folded lines are one click away and the
    // counts never lie. The set of folded workspaces is AppState.InboxFoldedWorkspaces; these read it the same way for
    // the drawing and the tests.

    /// <summary>
    /// The key a block folds under: its workspace's id, or <see cref="Guid.Empty"/> for the block of free tasks and tasks
    /// whose workspace is gone, which has no id of its own.
    /// </summary>
    public static Guid FoldKey(Maybe<Guid> workspace) => workspace.GetValueOrDefault(Guid.Empty);

    // FOLDING "WITH OTHERS" (Deskbar task f61c239a, Petre: "give the "with other" section a collapse option so that i can
    // [...] go down and see other things and not have the "with others" standing the way"). The section is drawn above every
    // workspace, on every tab, so a long one pushes the rest of the list down. Its caption folds as a workspace's does, and
    // the fold is kept in the same set (AppState.InboxFoldedWorkspaces) under a fixed id of its own, which no workspace or
    // group has: both of those get fresh Guids. Stuck and Pinned do not fold: nobody asked for it, and Stuck is what a
    // session cannot move without.

    /// <summary>The key the With others section folds under. Written to state.json, so it must never change.</summary>
    public static readonly Guid WithOthersKey = new("0f61c239-a000-4000-8000-000077697468");

    /// <summary>The key a section folds under by its own caption, whatever workspace its lines are in: only With others has one.</summary>
    public static Maybe<Guid> SectionFoldKey(InboxSection section) =>
        section == InboxSection.WithOthers ? WithOthersKey : Maybe<Guid>.None;

    /// <summary>
    /// Whether the line is hidden because its block's workspace is folded, or its section is (<see cref="SectionFoldKey"/>).
    /// Any other line with no Group (the Inbox not grouped by workspace: one workspace on show, a search, or "By workspace"
    /// unticked; or a pinned line) never is, so nothing stays hidden where there is no caption to unfold it from. A search
    /// puts every line in Matches, so it finds the lines of a folded With others too.
    /// </summary>
    public static bool Folded(InboxLine line, IReadOnlySet<Guid> folded) =>
        FoldedBySection(line, folded) || (line.Group is { } group && folded.Contains(FoldKey(group)));

    /// <summary>Whether the line is hidden by its section's own fold; the section's caption is then still drawn.</summary>
    public static bool FoldedBySection(InboxLine line, IReadOnlySet<Guid> folded) =>
        SectionFoldKey(line.Section) is { HasValue: true, Value: var key } && folded.Contains(key);

    /// <summary>
    /// The workspace caption to draw over the line at <paramref name="index"/>: none when the line continues its block, is
    /// not grouped, or the lines hold one workspace only (the chips already say which, and a caption would only add a
    /// line). A folded workspace keeps its caption even when it is the only one, since its lines are not drawn and the
    /// caption is the only way back to them. The count is the block's lines, subtasks drawn under a parent not counted, as
    /// the section captions count them, folded or not; the sections are the block's, in order, each with its count.
    /// </summary>
    public static Maybe<InboxWorkspaceRun> CaptionAt(IReadOnlyList<InboxLine> lines, int index, IReadOnlySet<Guid>? folded = null)
    {
        var line = lines[index];
        if (line.Group is not { } group) return Maybe.None;
        var above = index > 0 ? lines[index - 1] : null;
        if (above is not null && above.Group == group) return Maybe.None;
        var several = lines.Where(l => l.Group is not null).Select(l => l.Group).Distinct().Count() > 1;
        if (!several && !(folded?.Contains(FoldKey(group)) ?? false)) return Maybe.None;
        // The block is contiguous (Arrange made it so, and TaskSorts only reorders inside a section of it).
        var block = lines.Skip(index).TakeWhile(l => l.Group == group).Where(l => !l.Nested).ToArray();
        return new InboxWorkspaceRun(group, block.Length,
            block.GroupBy(l => l.Section).Select(s => new InboxSectionCount(s.Key, s.Count())).ToArray());
    }

    /// <summary>
    /// The section caption to draw over the line at <paramref name="index"/>, with its count: none when the line continues
    /// the section of the line above in the same workspace. Grouped, a section starts again in every workspace that has
    /// lines in it, and counts only that workspace's; ungrouped, it is the one caption over the section's lines. Subtasks
    /// drawn under a parent are not counted.
    /// </summary>
    public static Maybe<InboxSectionCount> SectionAt(IReadOnlyList<InboxLine> lines, int index)
    {
        var line = lines[index];
        var above = index > 0 ? lines[index - 1] : null;
        if (above is not null && above.Section == line.Section && above.Group == line.Group) return Maybe.None;
        var count = lines.Skip(index).TakeWhile(l => l.Section == line.Section && l.Group == line.Group).Count(l => !l.Nested);
        return new InboxSectionCount(line.Section, count);
    }

    // THE BAR'S GROUPS OVER THE WORKSPACES (task 0392de7b, Petre: "give those workspaces their groups too, collapsible, so
    // i'd collapse GPH and everything would collapse inside it"). The bar puts workspaces in groups (AppState.Groups, one
    // colour, caption and bracket each); the Inbox's blocks come in the bar's order, so a group's members are already
    // next to each other, and a caption over them folds them all at once. The fold is kept in the same set as the
    // workspaces' (AppState.InboxFoldedWorkspaces), under the group's id: a group's id and a workspace's id are both
    // fresh Guids and never meet, and a group that is gone leaves a key nothing reads, as a gone workspace does.
    //
    // `groupOf` gives a workspace's group, none for a workspace on its own; the caller reads it off the bar's order
    // (WorkspaceChipMenu.Entries), the same walk the blocks were ordered by.

    // The group a line's block sits in: none for a line outside every workspace block, and for a workspace on its own.
    static Maybe<Guid> GroupOfLine(InboxLine line, Func<Guid, Maybe<Guid>> groupOf) =>
        line.Group is { HasValue: true, Value: var workspace } ? groupOf(workspace) : Maybe<Guid>.None;

    /// <summary>
    /// Whether the line is hidden because its workspace is folded, or the group its workspace is in is folded
    /// (task 0392de7b). A line with no Group never is, as in <see cref="Folded(InboxLine, IReadOnlySet{Guid})"/>.
    /// </summary>
    public static bool Folded(InboxLine line, IReadOnlySet<Guid> folded, Func<Guid, Maybe<Guid>> groupOf) =>
        Folded(line, folded) || (GroupOfLine(line, groupOf) is { HasValue: true, Value: var group } && folded.Contains(group));

    /// <summary>
    /// The keys whose fold hides the line, its section's or the workspace's and its group's, those of them in <paramref name="folded"/>:
    /// what to unfold so the line is drawn again (a task just added, or the one whose page is open).
    /// </summary>
    public static IReadOnlyList<Guid> FoldsHiding(InboxLine line, IReadOnlySet<Guid> folded, Func<Guid, Maybe<Guid>> groupOf)
    {
        // A line in a section that folds by itself is above every workspace, so no other fold can hide it.
        if (line.Group is not { } workspace) return SectionFoldKey(line.Section).ToList().Where(folded.Contains).ToArray();
        var group = GroupOfLine(line, groupOf);
        var keys = group.HasValue ? new[] { FoldKey(workspace), group.Value } : [FoldKey(workspace)];
        return keys.Where(folded.Contains).ToArray();
    }

    /// <summary>
    /// The group caption to draw over the line at <paramref name="index"/> (task 0392de7b): none when the line's
    /// workspace is in no group, or the line above is in the same group. Drawn only while the grouped lines hold more
    /// than one top-level unit (a group, a workspace on its own, the free tasks): a group button showing one group's
    /// workspaces would otherwise draw one caption over everything. A folded group keeps its caption whatever, since it
    /// is the only way back to its lines. The count is the group's lines, subtasks drawn under a parent not counted; the
    /// workspaces are the group's, in order, each with its count, for the summary a folded caption shows.
    /// </summary>
    /// <param name="alwaysCaption">A group whose caption is drawn whatever the count of units: a project's line
    /// (InboxProjects), which carries counts, a do-next list and actions of its own and is the only way to fold it again.</param>
    public static Maybe<InboxGroupRun> GroupCaptionAt(IReadOnlyList<InboxLine> lines, int index, Func<Guid, Maybe<Guid>> groupOf,
        IReadOnlySet<Guid>? folded = null, Func<Guid, bool>? alwaysCaption = null)
    {
        var line = lines[index];
        if (GroupOfLine(line, groupOf) is not { HasValue: true, Value: var group }) return Maybe.None;
        if (index > 0 && GroupOfLine(lines[index - 1], groupOf) == group) return Maybe.None;
        // The top-level units: a group by its id, any other block by its own fold key, told apart by the flag.
        var units = lines.Where(l => l.Group is not null)
            .Select(l => GroupOfLine(l, groupOf) is { HasValue: true, Value: var g } ? (true, g) : (false, FoldKey(l.Group!.Value)))
            .Distinct().Count();
        if (units < 2 && !(folded?.Contains(group) ?? false) && !(alwaysCaption?.Invoke(group) ?? false)) return Maybe.None;
        var block = lines.Skip(index).TakeWhile(l => GroupOfLine(l, groupOf) == group).Where(l => !l.Nested).ToArray();
        return new InboxGroupRun(group, block.Length,
            block.GroupBy(l => l.Group!.Value).Select(w => new InboxWorkspaceCount(w.Key, w.Count())).ToArray());
    }
}

/// <summary>
/// A group's caption over its workspaces' blocks (task 0392de7b): the group, how many lines its workspaces hold, and each
/// workspace with its count, in order, for the summary a folded caption shows.
/// </summary>
public sealed record InboxGroupRun(Guid Group, int Count, IReadOnlyList<InboxWorkspaceCount> Workspaces);

/// <summary>One workspace's lines in a group's caption: the workspace and how many lines its block holds.</summary>
public sealed record InboxWorkspaceCount(Maybe<Guid> Workspace, int Count);

/// <summary>A section's caption: the section and how many lines it holds (subtasks under a parent not counted).</summary>
public sealed record InboxSectionCount(InboxSection Section, int Count);

/// <summary>
/// A workspace's caption over its block (task f99d70e7): the workspace (none for free tasks and gone workspaces), how many
/// lines the block holds, and its sections with their counts, in order, for the summary a folded caption shows.
/// </summary>
public sealed record InboxWorkspaceRun(Maybe<Guid> Workspace, int Count, IReadOnlyList<InboxSectionCount> Sections);
