using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The Inbox's lines grouped by workspace under "Everywhere" (InboxWorkspaceGroups; Deskbar tasks 5fbb78ea and f99d70e7):
// workspace first, in the bar's order, then the sections inside each workspace. The lines are built the way
// InboxTabs.Split leaves them: sections together, the List's order inside each.
public class InboxWorkspaceGroupsTests
{
    static readonly Guid Iam = Guid.NewGuid(), Deskbar = Guid.NewGuid(), Gone = Guid.NewGuid();
    static readonly IReadOnlyList<Guid> BarOrder = [Deskbar, Iam];
    static readonly DateTimeOffset At = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

    readonly Dictionary<Guid, Maybe<Guid>> workspaces = [];

    InboxLine Line(InboxSection section, Maybe<Guid> workspace, bool nested = false)
    {
        var id = Guid.NewGuid();
        workspaces[id] = workspace;
        return new InboxLine(id, InboxTabs.TabOf(section), section, InboxMark.UsageLimit, At, nested, false);
    }

    IReadOnlyList<InboxLine> Arrange(params InboxLine[] lines) =>
        InboxWorkspaceGroups.Arrange(lines, id => workspaces.GetValueOrDefault(id), BarOrder);

    static Maybe<InboxWorkspaceRun>[] Captions(IReadOnlyList<InboxLine> lines, IReadOnlySet<Guid>? folded = null) =>
        lines.Select((_, i) => InboxWorkspaceGroups.CaptionAt(lines, i, folded)).ToArray();

    [Fact]
    public void Workspaces_follow_the_bar_order_and_keep_the_list_order_inside_a_section()
    {
        var i1 = Line(InboxSection.UsageLimit, Iam);
        var d1 = Line(InboxSection.UsageLimit, Deskbar);
        var i2 = Line(InboxSection.UsageLimit, Iam);
        var d2 = Line(InboxSection.UsageLimit, Deskbar);

        var arranged = Arrange(i1, d1, i2, d2);

        Assert.Equal([d1.Id, d2.Id, i1.Id, i2.Id], arranged.Select(l => l.Id));
        Assert.Equal([Deskbar, Deskbar, Iam, Iam], arranged.Select(l => l.Group!.Value.Value));
    }

    // Task f99d70e7: a workspace's lines are one block, whatever their sections, and inside the block the sections keep
    // their order, so Deskbar's question comes before Deskbar's stopped session, both before any of iam.ge's lines.
    [Fact]
    public void A_workspace_is_one_block_with_its_sections_in_order_inside_it()
    {
        var iamQuestion = Line(InboxSection.Questions, Iam);
        var deskbarQuestion = Line(InboxSection.Questions, Deskbar);
        var iamMerge = Line(InboxSection.Merges, Iam);
        var deskbarWorking = Line(InboxSection.WorkingNow, Deskbar);
        var iamLimit = Line(InboxSection.UsageLimit, Iam);

        var arranged = Arrange(iamQuestion, deskbarQuestion, iamMerge, deskbarWorking, iamLimit);

        Assert.Equal([deskbarQuestion.Id, deskbarWorking.Id, iamQuestion.Id, iamMerge.Id, iamLimit.Id], arranged.Select(l => l.Id));
    }

    [Fact]
    public void Pinned_lines_stay_on_top_of_every_workspace_and_are_not_grouped()
    {
        var pinnedIam = Line(InboxSection.Pinned, Iam);
        var pinnedChild = Line(InboxSection.Pinned, Deskbar, nested: true);
        var question = Line(InboxSection.Questions, Deskbar);

        var arranged = Arrange(pinnedIam, pinnedChild, question);

        Assert.Equal([pinnedIam.Id, pinnedChild.Id, question.Id], arranged.Select(l => l.Id));
        Assert.Null(arranged[0].Group);
        Assert.Null(arranged[1].Group);
        Assert.False(InboxWorkspaceGroups.Folded(arranged[0], new HashSet<Guid> { Iam }));
    }

    [Fact]
    public void Free_tasks_and_gone_workspaces_come_last_as_one_block()
    {
        var free = Line(InboxSection.Questions, Maybe<Guid>.None);
        var gone = Line(InboxSection.Idle, Gone);
        var iam = Line(InboxSection.Idle, Iam);

        var arranged = Arrange(free, gone, iam);

        Assert.Equal([iam.Id, free.Id, gone.Id], arranged.Select(l => l.Id));
        Assert.All(arranged.Skip(1), l => Assert.True(l.Group!.Value.HasNoValue));
    }

    [Fact]
    public void A_subtask_drawn_under_its_parent_moves_with_it_into_the_parents_workspace()
    {
        var parent = Line(InboxSection.UsageLimit, Iam);
        var child = Line(InboxSection.UsageLimit, Deskbar, nested: true);
        var deskbar = Line(InboxSection.UsageLimit, Deskbar);

        var arranged = Arrange(parent, child, deskbar);

        Assert.Equal([deskbar.Id, parent.Id, child.Id], arranged.Select(l => l.Id));
        Assert.Equal(Iam, arranged[2].Group!.Value.Value);
    }

    [Fact]
    public void A_caption_opens_each_workspace_and_counts_its_lines_by_section_without_nested_ones()
    {
        var question = Line(InboxSection.Questions, Iam);
        var parent = Line(InboxSection.UsageLimit, Iam);
        var child = Line(InboxSection.UsageLimit, Iam, nested: true);
        var iam = Line(InboxSection.UsageLimit, Iam);
        var deskbar = Line(InboxSection.UsageLimit, Deskbar);

        var arranged = Arrange(question, parent, child, iam, deskbar);
        var captions = Captions(arranged);

        Assert.Equal(Maybe.From(Deskbar), captions[0].Value.Workspace);
        Assert.Equal(1, captions[0].Value.Count);
        Assert.Equal(Maybe.From(Iam), captions[1].Value.Workspace);
        Assert.Equal(3, captions[1].Value.Count);
        Assert.Equal([new InboxSectionCount(InboxSection.Questions, 1), new InboxSectionCount(InboxSection.UsageLimit, 2)], captions[1].Value.Sections);
        Assert.All(captions.Skip(2), c => Assert.True(c.HasNoValue));
    }

    // A section starts again in every workspace, counting only that workspace's lines; inside one workspace it starts once.
    [Fact]
    public void Section_captions_start_again_in_each_workspace_and_count_its_lines_only()
    {
        var d1 = Line(InboxSection.Questions, Deskbar);
        var d2 = Line(InboxSection.Questions, Deskbar);
        var dChild = Line(InboxSection.Questions, Deskbar, nested: true);
        var i1 = Line(InboxSection.Questions, Iam);
        var iMerge = Line(InboxSection.Merges, Iam);

        var arranged = Arrange(d1, d2, dChild, i1, iMerge);
        var sections = arranged.Select((_, i) => InboxWorkspaceGroups.SectionAt(arranged, i)).ToArray();

        Assert.Equal(new InboxSectionCount(InboxSection.Questions, 2), sections[0].Value);
        Assert.True(sections[1].HasNoValue && sections[2].HasNoValue);
        Assert.Equal(new InboxSectionCount(InboxSection.Questions, 1), sections[3].Value);
        Assert.Equal(new InboxSectionCount(InboxSection.Merges, 1), sections[4].Value);
    }

    [Fact]
    public void Ungrouped_section_captions_count_the_whole_section()
    {
        InboxLine[] lines = [Line(InboxSection.Idle, Iam), Line(InboxSection.Idle, Deskbar), Line(InboxSection.Someday, Iam)];

        var sections = lines.Select((_, i) => InboxWorkspaceGroups.SectionAt(lines, i)).ToArray();

        Assert.Equal(new InboxSectionCount(InboxSection.Idle, 2), sections[0].Value);
        Assert.True(sections[1].HasNoValue);
        Assert.Equal(new InboxSectionCount(InboxSection.Someday, 1), sections[2].Value);
    }

    [Fact]
    public void Lines_of_one_workspace_get_no_workspace_caption()
    {
        var arranged = Arrange(Line(InboxSection.Questions, Iam), Line(InboxSection.Idle, Iam), Line(InboxSection.Idle, Iam));

        Assert.All(Captions(arranged), c => Assert.True(c.HasNoValue));
    }

    [Fact]
    public void Lines_not_grouped_get_no_captions()
    {
        InboxLine[] lines = [Line(InboxSection.Idle, Iam), Line(InboxSection.Idle, Deskbar)];

        Assert.All(Captions(lines), c => Assert.True(c.HasNoValue));
    }

    // Folding a workspace (task 3bec9b6d): its lines are folded in every section, its subtasks with them, and a folded
    // workspace that is the only one on show keeps its caption, the only way back to its lines. The count stays the full
    // count, and the sections say what is behind it.
    [Fact]
    public void A_folded_workspace_hides_its_lines_and_keeps_its_caption_even_alone()
    {
        var question = Line(InboxSection.Questions, Iam);
        var idleParent = Line(InboxSection.Idle, Iam);
        var idleChild = Line(InboxSection.Idle, Deskbar, nested: true);
        var idleIam = Line(InboxSection.Idle, Iam);
        var idleDeskbar = Line(InboxSection.Idle, Deskbar);
        var free = Line(InboxSection.Idle, Maybe<Guid>.None);
        var arranged = Arrange(question, idleParent, idleChild, idleIam, idleDeskbar, free);
        var folded = new HashSet<Guid> { Iam, InboxWorkspaceGroups.FoldKey(Maybe<Guid>.None) };

        Assert.Equal([question.Id, idleParent.Id, idleChild.Id, idleIam.Id, free.Id],
            arranged.Where(l => InboxWorkspaceGroups.Folded(l, folded)).Select(l => l.Id));
        var iamAt = arranged.ToList().FindIndex(l => l.Id == question.Id);
        var iamCaption = InboxWorkspaceGroups.CaptionAt(arranged, iamAt, folded).Value;
        Assert.Equal(3, iamCaption.Count);
        Assert.Equal([new InboxSectionCount(InboxSection.Questions, 1), new InboxSectionCount(InboxSection.Idle, 2)], iamCaption.Sections);

        // iam.ge alone: no caption unfolded, a caption with its count once folded.
        var alone = Arrange(Line(InboxSection.Questions, Iam), Line(InboxSection.Idle, Iam));
        Assert.True(InboxWorkspaceGroups.CaptionAt(alone, 0).HasNoValue);
        Assert.Equal(2, InboxWorkspaceGroups.CaptionAt(alone, 0, new HashSet<Guid> { Iam }).Value.Count);
    }

    [Fact]
    public void Lines_not_grouped_are_never_folded()
    {
        InboxLine[] lines = [Line(InboxSection.Idle, Iam), Line(InboxSection.Idle, Maybe<Guid>.None)];

        Assert.All(lines, l => Assert.False(InboxWorkspaceGroups.Folded(l, new HashSet<Guid> { Iam, Guid.Empty })));
    }

    // Deskbar task f61c239a: With others folds under a key of its own, its nested subtasks with it. Pinned and the workspaces
    // below are untouched, a workspace's fold does not hide it, and a search's lines (Matches) are never behind it.
    [Fact]
    public void With_others_folds_by_itself()
    {
        var others = Line(InboxSection.WithOthers, Iam);
        var othersChild = Line(InboxSection.WithOthers, Iam, nested: true);
        var pinned = Line(InboxSection.Pinned, Iam);
        var question = Line(InboxSection.Questions, Iam);
        var arranged = Arrange(others, othersChild, pinned, question);
        var folded = new HashSet<Guid> { InboxWorkspaceGroups.WithOthersKey };

        Assert.Equal([others.Id, othersChild.Id], arranged.Where(l => InboxWorkspaceGroups.Folded(l, folded)).Select(l => l.Id));
        Assert.Equal([InboxWorkspaceGroups.WithOthersKey], InboxWorkspaceGroups.FoldsHiding(arranged[0], folded, GroupOf));
        Assert.Empty(InboxWorkspaceGroups.FoldsHiding(arranged[2], folded, GroupOf));
        Assert.False(InboxWorkspaceGroups.Folded(arranged[0], new HashSet<Guid> { Iam }));
        Assert.False(InboxWorkspaceGroups.Folded(Line(InboxSection.Matches, Iam), folded));
    }

    // Task 0392de7b: the bar's groups over the workspaces. Deskbar and iam.ge in one group, "Other" on its own after them.
    static readonly Guid Family = Guid.NewGuid(), Other = Guid.NewGuid();
    static readonly IReadOnlyList<Guid> GroupedOrder = [Deskbar, Iam, Other];
    static Maybe<Guid> GroupOf(Guid workspace) => workspace == Deskbar || workspace == Iam ? Family : Maybe<Guid>.None;

    IReadOnlyList<InboxLine> ArrangeGrouped(params InboxLine[] lines) =>
        InboxWorkspaceGroups.Arrange(lines, id => workspaces.GetValueOrDefault(id), GroupedOrder);

    [Fact]
    public void A_group_caption_heads_its_first_workspace_and_counts_every_member()
    {
        var iam = Line(InboxSection.Questions, Iam);
        var deskbar = Line(InboxSection.Questions, Deskbar);
        var deskbarChild = Line(InboxSection.Questions, Deskbar, nested: true);
        var other = Line(InboxSection.Idle, Other);
        var arranged = ArrangeGrouped(iam, deskbar, deskbarChild, other);

        var captions = arranged.Select((_, i) => InboxWorkspaceGroups.GroupCaptionAt(arranged, i, GroupOf)).ToArray();

        Assert.Equal([true, false, false, false], captions.Select(c => c.HasValue));
        var run = captions[0].Value;
        Assert.Equal(Family, run.Group);
        Assert.Equal(2, run.Count);
        Assert.Equal([new InboxWorkspaceCount(Deskbar, 1), new InboxWorkspaceCount(Iam, 1)], run.Workspaces);
    }

    [Fact]
    public void One_group_alone_draws_no_group_caption_unless_folded()
    {
        var arranged = ArrangeGrouped(Line(InboxSection.Questions, Iam), Line(InboxSection.Questions, Deskbar));

        Assert.True(InboxWorkspaceGroups.GroupCaptionAt(arranged, 0, GroupOf).HasNoValue);
        Assert.True(InboxWorkspaceGroups.GroupCaptionAt(arranged, 0, GroupOf, new HashSet<Guid> { Family }).HasValue);
    }

    [Fact]
    public void Folding_a_group_hides_every_member_but_not_the_workspace_on_its_own()
    {
        var iam = Line(InboxSection.Questions, Iam);
        var deskbar = Line(InboxSection.Idle, Deskbar);
        var other = Line(InboxSection.Idle, Other);
        var pinned = Line(InboxSection.Pinned, Iam);
        var arranged = ArrangeGrouped(pinned, iam, deskbar, other);
        var folded = new HashSet<Guid> { Family };

        Assert.Equal([deskbar.Id, iam.Id], arranged.Where(l => InboxWorkspaceGroups.Folded(l, folded, GroupOf)).Select(l => l.Id));
        // What unfolds a line: its group's key, and its workspace's as well when that is folded too.
        var iamLine = arranged.Single(l => l.Id == iam.Id);
        Assert.Equal([Family], InboxWorkspaceGroups.FoldsHiding(iamLine, folded, GroupOf));
        Assert.Equal([Iam, Family], InboxWorkspaceGroups.FoldsHiding(iamLine, new HashSet<Guid> { Iam, Family }, GroupOf));
        Assert.Empty(InboxWorkspaceGroups.FoldsHiding(arranged[0], folded, GroupOf));
    }
}
