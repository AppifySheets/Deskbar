using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The Inbox's people chips (Deskbar task 8de0db06, PersonFilter.cs): who gets one, what it is called and what it lists.
public class PersonFilterTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

    static TaskPerson P(string login, string? name = null) => new(login, name is null ? Maybe<string>.None : Maybe.From(name));

    // A board of one task per list of people, each task with a thread taken from someone.
    static TaskBoard Board(params TaskPerson[][] tasks) =>
        tasks.Select((people, i) => (people, i)).Aggregate(TaskBoard.Empty, (board, x) =>
        {
            var id = Guid.NewGuid();
            return board.AddNote($"Task {x.i}", Maybe<Guid>.None, Now, id).Value.Board
                .AddIssue(id, new IssueLink("octo-org", "stock", x.i + 1), IssueSide.Picked, Now).Value
                .AddPeople(id, x.people).Value;
        });

    static IReadOnlyList<PersonChip> Chips(TaskBoard board, string? on = null) =>
        PersonFilter.Chips(board, on is null ? Maybe<string>.None : Maybe.From(on), board, b => b.Tasks.Count);

    [Fact]
    public void Everyone_on_a_task_gets_a_chip_by_first_name_the_most_tasks_first()
    {
        var chips = Chips(Board([P("fox", "Fox Mulder")], [P("dana", "Dana Scully"), P("walter")], [P("DANA")]));

        Assert.Equal(["Dana 2", "Fox 1", "walter 1"], chips.Select(c => $"{c.Name} {c.Count}"));
        Assert.Equal("Dana Scully (dana)", chips[0].Full);
        Assert.All(chips, c => Assert.False(c.On));
    }

    [Fact]
    public void Two_people_with_one_first_name_are_told_apart()
    {
        Assert.Equal(["Dana Barrett", "Dana Scully", "Fox"],
            Chips(Board([P("scully", "Dana Scully"), P("barrett", "Dana Barrett"), P("fox", "Fox Mulder")])).Select(c => c.Name));
        Assert.Equal(["Dana Scully (dana1)", "Dana Scully (dana2)"],
            Chips(Board([P("dana2", "Dana Scully"), P("dana1", "Dana Scully")])).Select(c => c.Name));
    }

    [Fact]
    public void The_filter_keeps_only_the_persons_tasks_whatever_the_logins_case()
    {
        var board = Board([P("dana")], [P("fox")], [P("Dana"), P("fox")]);

        Assert.Equal(["Task 0", "Task 2"], PersonFilter.Narrow(board, Maybe.From("DANA")).Tasks.Select(t => t.Title));
        Assert.Same(board, PersonFilter.Narrow(board, Maybe<string>.None));
    }

    // A task that is with nobody now (its thread was the user's own other task) keeps its people, but is not with them.
    [Fact]
    public void A_task_with_no_thread_with_others_is_with_nobody()
    {
        var id = Guid.NewGuid();
        var board = TaskBoard.Empty.AddNote("Alone", Maybe<Guid>.None, Now, id).Value.Board.AddPeople(id, [P("dana")]).Value;

        Assert.False(PersonFilter.IsWith(Assert.Single(board.Tasks), "dana"));
        Assert.Empty(Chips(board));
    }

    [Fact]
    public void The_person_picked_keeps_a_chip_with_nothing_left_to_list()
    {
        // The other filters leave none of her tasks (an empty board): the name still comes from the whole one.
        var chip = Assert.Single(PersonFilter.Chips(TaskBoard.Empty, Maybe.From("dana"), Board([P("dana", "Dana Scully")], [P("fox")]), b => b.Tasks.Count));

        Assert.Equal(("Dana", 0, true), (chip.Name, chip.Count, chip.On));
        Assert.Equal("gone", Assert.Single(Chips(TaskBoard.Empty, on: "gone")).Name);
    }

    [Fact]
    public void People_over_the_room_go_behind_the_menu_but_never_the_one_picked()
    {
        PersonChip Chip(int i, bool on = false) => new($"p{i}", $"P{i}", $"P{i}", 1, on);
        var six = Enumerable.Range(0, 6).Select(i => Chip(i, on: i == 5)).ToArray();

        var (drawn, rest) = PersonFilter.Split(six, 3);
        Assert.Equal(["p0", "p1", "p5"], drawn.Select(c => c.Login));
        Assert.Equal(["p2", "p3", "p4"], rest.Select(c => c.Login));
        // One over is drawn: its "+1" would take the same place.
        Assert.Empty(PersonFilter.Split(six, 5).Menu);
    }
}
