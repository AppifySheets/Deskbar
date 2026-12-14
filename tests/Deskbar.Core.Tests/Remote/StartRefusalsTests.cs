using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Remote;

// StartRefusals: a server's refusal of a start filed as a Deskbar task, one open task per cause (Deskbar task b98773f1).
public class StartRefusalsTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    // The refusal that started this (Deskbar task 1ad6d8b4, 2026-12-13): the worktree path carries the task's suffix, so
    // without folding it every task refused for this one cause would file a task of its own.
    [Fact]
    public void One_cause_refused_for_two_tasks_has_one_key()
    {
        var first = StartRefusals.KeyOf("IT-PC094", @"D:\repos\gepha\Starter\.claude\worktrees\remote-main-1ad6d8b4 is in use by another hosted session.");
        var second = StartRefusals.KeyOf("IT-PC094", @"D:\repos\gepha\Starter\.claude\worktrees\remote-main-9f8b98d0 is in use by another hosted session.");

        Assert.Equal(first, second);
        Assert.StartsWith("IT-PC094: ", first);
        Assert.Contains("is in use by another hosted session", first);
    }

    [Fact]
    public void Another_machine_or_other_words_are_another_cause()
    {
        var key = StartRefusals.KeyOf("A", "at its cap");

        Assert.NotEqual(key, StartRefusals.KeyOf("B", "at its cap"));
        Assert.NotEqual(key, StartRefusals.KeyOf("A", "no access to the repo"));
    }

    // Plain words that happen to be hex letters are kept: only runs that hold a digit vary per start.
    [Fact]
    public void Words_that_look_like_hex_but_hold_no_digit_are_kept()
    {
        Assert.Contains("deadbeefcafe", StartRefusals.KeyOf("A", "deadbeefcafe refused 12 times"));
        Assert.DoesNotContain("12", StartRefusals.KeyOf("A", "deadbeefcafe refused 12 times"));
    }

    // Review finding 5: a suffix after "_" and a short commit vary per start too.
    [Fact]
    public void Ids_after_an_underscore_and_short_commits_are_folded()
    {
        Assert.Equal(StartRefusals.KeyOf("A", "task_1ad6d8b4 at 1a2b3c4 failed"), StartRefusals.KeyOf("A", "task_9f8b98d0 at 7e6d5c4 failed"));
    }

    // Review finding 1: the description is stored trimmed, so a key cut where a space falls must still be found.
    [Fact]
    public void A_long_refusal_cut_at_a_space_is_found_again()
    {
        var problem = new string('x', 229) + " tail of a long git error";
        var key = StartRefusals.KeyOf("IT-PC094", problem);
        var board = Board(StartRefusals.Description("IT-PC094", problem, Guid.NewGuid(), "Work", RefusedAct.Start, key));

        Assert.False(key.EndsWith(' '));
        Assert.True(StartRefusals.OpenFor(board, key).HasValue);
    }

    [Theory]
    [InlineData("This PC is busy now (CPU 95%); the start is tried again later.", true)]
    [InlineData("This PC already has 10 Claude sessions in a turn, its cap of 10; the start is tried again later.", true)]
    [InlineData("Deskbar restarted on the server during the start.", true)]
    [InlineData("The start did not finish on the server.", false)]
    [InlineData("Claude tasks are off on this PC.", false)]
    [InlineData(null, false)]
    public void Busy_cap_and_a_restart_mid_start_mean_not_now(string? problem, bool notNow) =>
        Assert.Equal(notNow, StartRefusals.NotNow(problem));

    [Fact]
    public void A_refusal_with_no_words_still_has_a_key()
    {
        Assert.Equal("A: no reason given", StartRefusals.KeyOf("A", "  "));
    }

    [Fact]
    public void The_open_task_filed_for_a_cause_is_found_by_its_key_and_a_closed_one_is_not()
    {
        var key = StartRefusals.KeyOf("A", "at its cap");
        var refused = Guid.NewGuid();
        var filed = Board(StartRefusals.Description("A", "at its cap", refused, "Work", RefusedAct.Start, key));

        Assert.Equal(filed.Tasks[0].Id, StartRefusals.OpenFor(filed, key).Value.Id);
        Assert.True(StartRefusals.OpenFor(filed, StartRefusals.KeyOf("B", "at its cap")).HasNoValue);

        var closed = new TaskBoard(filed.Tasks.Select(t => t with { Status = Deskbar.Core.Tasks.TaskStatus.Closed }).ToArray());
        Assert.True(StartRefusals.OpenFor(closed, key).HasNoValue);
    }

    [Fact]
    public void The_description_names_the_refused_task_the_words_and_what_Deskbar_did()
    {
        var refused = Guid.Parse("1ad6d8b4-0285-409c-a793-8c65d9bd75ae");
        var text = StartRefusals.Description("IT-PC094", "no access to the repo", refused, "Review PR", RefusedAct.Start, "k");

        Assert.Contains("Deskbar task 1ad6d8b4 \"Review PR\"", text);
        Assert.Contains("IT-PC094 said: no access to the repo", text);
        Assert.Contains("started it on this PC", text);
        Assert.EndsWith(StartRefusals.KeyPrefix + "k", text);
        Assert.Contains("put the session back", StartRefusals.Description("IT-PC094", "x", refused, "Review PR", RefusedAct.Resume, "k"));
        Assert.Contains("brought it to this PC anyway", StartRefusals.Description("IT-PC094", "x", refused, "Review PR", RefusedAct.Leave, "k"));
    }

    static TaskBoard Board(string description)
    {
        var made = TaskBoard.Empty.AddNote("A refused to start a task", Maybe<Guid>.None, Now, Guid.NewGuid()).Value;
        return made.Board.Describe(made.Task.Id, description, Now).Value;
    }
}
