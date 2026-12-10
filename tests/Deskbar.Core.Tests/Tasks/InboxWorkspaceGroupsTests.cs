using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The Inbox's lines grouped by workspace under "Everywhere" (InboxWorkspaceGroups; Deskbar task 5fbb78ea). The lines are
// built the way InboxTabs.Split leaves them: sections together, the List's order inside each.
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

    [Fact]
    public void Runs_follow_the_bar_order_inside_a_section_and_keep_the_list_order_inside_a_run()
    {
        var i1 = Line(InboxSection.UsageLimit, Iam);
        var d1 = Line(InboxSection.UsageLimit, Deskbar);
        var i2 = Line(InboxSection.UsageLimit, Iam);
        var d2 = Line(InboxSection.UsageLimit, Deskbar);

        var arranged = Arrange(i1, d1, i2, d2);

        Assert.Equal([d1.Id, d2.Id, i1.Id, i2.Id], arranged.Select(l => l.Id));
        Assert.Equal([Deskbar, Deskbar, Iam, Iam], arranged.Select(l => l.Group!.Value.Value));
    }

    [Fact]
    public void A_workspace_never_pulls_a_line_out_of_its_section()
    {
        var question = Line(InboxSection.Questions, Iam);
        var limit = Line(InboxSection.UsageLimit, Deskbar);
        var working = Line(InboxSection.WorkingNow, Deskbar);

        var arranged = Arrange(question, working, limit);

        Assert.Equal([question.Id, working.Id, limit.Id], arranged.Select(l => l.Id));
    }

    [Fact]
    public void Free_tasks_and_gone_workspaces_come_last_as_none()
    {
        var free = Line(InboxSection.Idle, Maybe<Guid>.None);
        var gone = Line(InboxSection.Idle, Gone);
        var iam = Line(InboxSection.Idle, Iam);

        var arranged = Arrange(free, gone, iam);

        Assert.Equal([iam.Id, free.Id, gone.Id], arranged.Select(l => l.Id));
        Assert.All(arranged.Skip(1), l => Assert.True(l.Group!.Value.HasNoValue));
    }

    [Fact]
    public void A_subtask_drawn_under_its_parent_moves_with_it_into_the_parents_run()
    {
        var parent = Line(InboxSection.UsageLimit, Iam);
        var child = Line(InboxSection.UsageLimit, Deskbar, nested: true);
        var deskbar = Line(InboxSection.UsageLimit, Deskbar);

        var arranged = Arrange(parent, child, deskbar);

        Assert.Equal([deskbar.Id, parent.Id, child.Id], arranged.Select(l => l.Id));
        Assert.Equal(Iam, arranged[2].Group!.Value.Value);
    }

    [Fact]
    public void Captions_open_each_run_of_a_mixed_section_and_count_its_lines_without_nested_ones()
    {
        var parent = Line(InboxSection.UsageLimit, Iam);
        var child = Line(InboxSection.UsageLimit, Iam, nested: true);
        var iam = Line(InboxSection.UsageLimit, Iam);
        var deskbar = Line(InboxSection.UsageLimit, Deskbar);

        var arranged = Arrange(parent, child, iam, deskbar);
        var captions = arranged.Select((_, i) => InboxWorkspaceGroups.CaptionAt(arranged, i)).ToArray();

        Assert.Equal((Maybe.From(Deskbar), 1), captions[0].Value);
        Assert.Equal((Maybe.From(Iam), 2), captions[1].Value);
        Assert.All(captions.Skip(2), c => Assert.True(c.HasNoValue));
    }

    [Fact]
    public void A_section_of_one_workspace_gets_no_captions()
    {
        var arranged = Arrange(Line(InboxSection.Idle, Iam), Line(InboxSection.Idle, Iam), Line(InboxSection.Questions, Deskbar));

        Assert.All(arranged.Select((_, i) => InboxWorkspaceGroups.CaptionAt(arranged, i)), c => Assert.True(c.HasNoValue));
    }

    [Fact]
    public void Lines_not_grouped_get_no_captions()
    {
        InboxLine[] lines = [Line(InboxSection.Idle, Iam), Line(InboxSection.Idle, Deskbar)];

        Assert.All(lines.Select((_, i) => InboxWorkspaceGroups.CaptionAt(lines, i)), c => Assert.True(c.HasNoValue));
    }

    // Folding a workspace (task 3bec9b6d): its lines are folded in every section, its subtasks with them, and a folded
    // workspace alone in its section keeps its caption, the only way back to its lines. The count stays the full count.
    [Fact]
    public void A_folded_workspace_hides_its_lines_everywhere_and_keeps_its_caption_even_alone()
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
        // Questions holds iam.ge only: no caption unfolded, a caption with its count once folded.
        Assert.True(InboxWorkspaceGroups.CaptionAt(arranged, 0).HasNoValue);
        Assert.Equal((Maybe.From(Iam), 1), InboxWorkspaceGroups.CaptionAt(arranged, 0, folded).Value);
        var idleIamAt = arranged.ToList().FindIndex(l => l.Id == idleParent.Id);
        Assert.Equal((Maybe.From(Iam), 2), InboxWorkspaceGroups.CaptionAt(arranged, idleIamAt, folded).Value);
    }

    [Fact]
    public void Lines_not_grouped_are_never_folded()
    {
        InboxLine[] lines = [Line(InboxSection.Idle, Iam), Line(InboxSection.Idle, Maybe<Guid>.None)];

        Assert.All(lines, l => Assert.False(InboxWorkspaceGroups.Folded(l, new HashSet<Guid> { Iam, Guid.Empty })));
    }
}
