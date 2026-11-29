using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// Task 1789d0e3: a task named by its id in plain text ("Deploy recipes (30a1e404)") is found so the markdown can draw it
// as a link that opens the task. Only ids standing alone, and only those the board knows exactly one task by.
public class TaskMentionsTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);
    static readonly Guid First = Guid.Parse("c423da8b-1111-4222-8333-444455556666");
    static readonly Guid Second = Guid.Parse("30a1e404-aaaa-4bbb-8ccc-ddddeeeeffff");
    // Two tasks whose ids share their first eight characters: the short form names neither.
    static readonly Guid TwinA = Guid.Parse("77777777-0000-4000-8000-000000000001");
    static readonly Guid TwinB = Guid.Parse("77777777-0000-4000-8000-000000000002");

    static TaskBoard Board() =>
        new[] { (First, "Deploy checks by a short session\nmore"), (Second, "Deploy recipes"), (TwinA, "Twin A"), (TwinB, "Twin B") }
            .Aggregate(TaskBoard.Empty, (board, t) => board.AddNote(t.Item2, Maybe<Guid>.None, Now, t.Item1).Value.Board);

    static IReadOnlyList<TaskMentions.Found> In(string text) => TaskMentions.In(text, TaskMentions.On(Board()));

    [Fact]
    public void Finds_each_short_id_the_board_knows_with_where_it_stands()
    {
        var text = "Two subtasks: \"Deploy checks\" (c423da8b) and \"Deploy recipes\" (30a1e404).";
        var found = In(text);
        Assert.Equal([First, Second], found.Select(f => f.Task.Id));
        Assert.All(found, f => Assert.Equal(8, f.Length));
        Assert.Equal("c423da8b", text.Substring(found[0].Start, found[0].Length));
        Assert.Equal("30a1e404", text.Substring(found[1].Start, found[1].Length));
    }

    [Fact]
    public void Finds_a_whole_id_as_one_mention()
    {
        var found = In($"see {Second} for it");
        Assert.Equal(Second, Assert.Single(found).Task.Id);
        Assert.Equal(36, found[0].Length);
    }

    [Fact]
    public void An_id_ending_a_sentence_is_still_one() =>
        Assert.Equal(Second, Assert.Single(In("It waits on 30a1e404.")).Task.Id);

    [Fact]
    public void Takes_upper_case_too() =>
        Assert.Equal(First, Assert.Single(In("task C423DA8B")).Task.Id);

    // An id with no task, an id two tasks share, and every place an id-looking run is part of something bigger: a
    // longer hash, a piece of a GUID nobody has, a path segment, a URL fragment, a word with letters stuck to it.
    [Theory]
    [InlineData("deadbeef is no task")]
    [InlineData("77777777 names two tasks")]
    [InlineData("commit c423da8b9f0 is longer")]
    [InlineData("guid c423da8b-0000-4000-8000-000000000000 is no task")]
    [InlineData("path tasks/c423da8b here")]
    [InlineData("path c423da8b/plan.md here")]
    [InlineData(@"C:\Deskbar\task-images\c423da8b-1111-4222-8333-444455556666\x.png")]
    [InlineData(@"inbox\c423da8b-1111-4222-8333-444455556666.gen")]
    [InlineData("file c423da8b.png here")]
    [InlineData("anchor #c423da8b here")]
    [InlineData("word xc423da8b here")]
    [InlineData("")]
    public void Leaves_alone_what_is_not_exactly_one_task_standing_alone(string text) =>
        Assert.Empty(In(text));
}
