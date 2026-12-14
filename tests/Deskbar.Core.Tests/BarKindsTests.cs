using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// The floating bar's kind buttons count Claude tasks by kind instead of drawing them as lines (BarKinds, task a0dabf4c).
// This is the pure mapping from an Inbox mark to a kind, and the counts and words the buttons show.
public class BarKindsTests
{
    [Theory]
    [InlineData(InboxMark.Asks, BarKind.Questions)]
    [InlineData(InboxMark.AsksPermission, BarKind.Questions)]
    [InlineData(InboxMark.WentQuiet, BarKind.Questions)]
    [InlineData(InboxMark.ReadyToMerge, BarKind.ToMerge)]
    [InlineData(InboxMark.WaitsForDeploy, BarKind.ToDeploy)]
    [InlineData(InboxMark.Finished, BarKind.Finished)]
    [InlineData(InboxMark.FinishedNotRunning, BarKind.Finished)]
    [InlineData(InboxMark.DeployUnchecked, BarKind.Finished)]
    [InlineData(InboxMark.Working, BarKind.Working)]
    [InlineData(InboxMark.Idle, BarKind.Working)]
    // Task 4eb1c69b: merged, not running yet, keeps the idle line's kind.
    [InlineData(InboxMark.MergedNotRunning, BarKind.Working)]
    [InlineData(InboxMark.UsageLimit, BarKind.Working)]
    [InlineData(InboxMark.MachineBusy, BarKind.Working)]
    // Task 0a64f87a: a line queued for a free slot is Claude's work too.
    [InlineData(InboxMark.WaitsForSlot, BarKind.Working)]
    // Task 5e98db4d: a task held by hand falls under working as the idle line it wore before did.
    [InlineData(InboxMark.HeldByYou, BarKind.Working)]
    public void A_mark_maps_to_its_kind(InboxMark mark, BarKind kind) => Assert.Equal(kind, BarKinds.KindOf(mark).Value);

    [Theory]
    [InlineData(InboxMark.Note)]
    [InlineData(InboxMark.Closed)]
    [InlineData(InboxMark.Snoozed)]
    public void Notes_closed_and_snoozed_tasks_have_no_kind(InboxMark mark) => Assert.True(BarKinds.KindOf(mark).HasNoValue);

    // Task ac76f81c: the "to merge" button names the merges that turn a red main green.
    [Theory]
    [InlineData(0, "")]
    [InlineData(1, ", 1 fixes red main")]
    [InlineData(2, ", 2 fix red mains")]
    public void The_to_merge_button_names_red_main_fixes(int fixes, string words) =>
        Assert.Equal(words, BarKinds.RedMainWords(fixes));

    [Fact]
    public void Count_orders_by_kind_and_skips_kinds_with_none() =>
        Assert.Equal(
            [new BarKindCount(BarKind.Questions, 2), new BarKindCount(BarKind.Finished, 1), new BarKindCount(BarKind.Working, 1)],
            BarKinds.Count([InboxMark.Working, InboxMark.Finished, InboxMark.Asks, InboxMark.Note, InboxMark.WentQuiet]));

    [Fact]
    public void Count_of_nothing_is_no_buttons() => Assert.Empty(BarKinds.Count([InboxMark.Note, InboxMark.Closed]));

    [Fact]
    public void Questions_read_as_singular_for_one_and_plural_otherwise()
    {
        Assert.Equal("1 question", BarKinds.TextOf(new BarKindCount(BarKind.Questions, 1)));
        Assert.Equal("2 questions", BarKinds.TextOf(new BarKindCount(BarKind.Questions, 2)));
        Assert.Equal("question", BarKinds.WordsOf(BarKind.Questions, 1));
        Assert.Equal("questions", BarKinds.WordsOf(BarKind.Questions, 2));
    }

    [Fact]
    public void A_merge_question_opens_the_question_section_and_working_opens_the_claude_tab()
    {
        // A red main's fix heads the merges (task ac76f81c): the button opens the panel there first.
        Assert.Equal([InboxSection.FixesRedMain, InboxSection.Merges], BarKinds.SectionsOf(BarKind.ToMerge));
        // The working button opens the Claude tab's sections, the busy machine's included (task 635f96d2).
        Assert.Contains(InboxSection.MachineBusy, BarKinds.SectionsOf(BarKind.Working));
        Assert.Equal(InboxTab.Claude, BarKinds.TabOf(BarKind.Working));
        Assert.Equal(InboxTab.NeedsYou, BarKinds.TabOf(BarKind.Questions));
    }

    // Task 700c05fa, option B: the least urgent kind folds first, questions last.
    [Fact]
    public void Kinds_fold_working_first_and_questions_last() =>
        Assert.Equal([BarKind.Working, BarKind.Finished, BarKind.ToDeploy, BarKind.ToMerge, BarKind.Questions], BarKinds.FoldOrder);

    // Nothing folds while the lines fit; else the shortest run of the order that makes them fit; else every kind.
    [Fact]
    public void Kinds_to_fold_is_the_shortest_run_that_fits()
    {
        Assert.Empty(BarKinds.KindsToFold(_ => true));
        Assert.True(BarKinds.KindsToFold(kinds => kinds.Count >= 2).SetEquals([BarKind.Working, BarKind.Finished]));
        Assert.Equal(5, BarKinds.KindsToFold(_ => false).Count);
    }
}
