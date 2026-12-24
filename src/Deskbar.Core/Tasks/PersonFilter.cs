using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE INBOX'S PEOPLE CHIPS (Deskbar task 8de0db06, Petre: "give me a filter by person's name that's with others at the top
// of the bar"): a chip per person he has tasks with, by first name with the count, and a click lists only that person's
// tasks, whoever has the next move. That is what sets it apart from the "With others" section, which holds only the tasks
// where the other side waits on him (InboxTabs): a task waiting on the person, or snoozed, is listed as well.
//
// The people are TaskItem.People, matched by GitHub login and never by name, since two people can share a name and a name
// arrives later than the login (TaskPeople.cs). A task counts only while it is WithOthers: one whose only thread turned out
// to be the user's own other task keeps the people a look once put on it, and nobody else is on it any more.

/// <summary>
/// One person the Inbox can be narrowed to: the login the filter goes by, the short <paramref name="Name"/> on the chip (as
/// long as it takes to tell the people on show apart), the full one for the tooltip, how many tasks the chip lists, and
/// whether it is the filter in force.
/// </summary>
public sealed record PersonChip(string Login, string Name, string Full, int Count, bool On);

/// <summary>The Inbox narrowed to the tasks one other person is on, by GitHub login (see the header).</summary>
public static class PersonFilter
{
    /// <summary>Whether the person is on the task and the task is with others now.</summary>
    public static bool IsWith(TaskItem task, string login) =>
        task.WithOthers && task.People.Any(p => Same(p.Login, login));

    /// <summary>Whether the filter shows the task: every task while it is off (none).</summary>
    public static bool Admits(Maybe<string> login, TaskItem task) => login.Match(l => IsWith(task, l), () => true);

    /// <summary>The board with only the person's tasks; the same board while the filter is off.</summary>
    public static TaskBoard Narrow(TaskBoard board, Maybe<string> login) =>
        login.HasNoValue ? board : new TaskBoard(board.Tasks.Where(t => Admits(login, t)).ToArray());

    /// <summary>
    /// The chips: everyone on a task of <paramref name="board"/> who has at least one task to list, the most tasks first,
    /// then by name. The person picked now (<paramref name="on"/>) keeps a chip with a 0 count too, or there would be
    /// nothing to click the filter off with.
    /// </summary>
    /// <param name="everyone">
    /// The whole board, for the names alone: the tasks the other filters leave may know a person by login only, or be none.
    /// </param>
    /// <param name="count">How many of a board's tasks the panel lists under its other filters.</param>
    public static IReadOnlyList<PersonChip> Chips(TaskBoard board, Maybe<string> on, TaskBoard everyone, Func<TaskBoard, int> count)
    {
        // Only these can match, so each person's count walks a handful of tasks and not the whole board.
        var withOthers = new TaskBoard(board.Tasks.Where(t => t.WithOthers && t.People.Count > 0).ToArray());
        bool IsOn(string login) => on.Map(l => Same(l, login)).GetValueOrDefault(false);
        // One task may know a person's name while another still has the login alone.
        var names = everyone.Tasks.SelectMany(t => t.People).Where(p => p.Name.HasValue)
            .DistinctBy(p => p.Login, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(p => p.Login, StringComparer.OrdinalIgnoreCase);
        var people = withOthers.Tasks.SelectMany(t => t.People)
            .Concat(on.Map(l => new TaskPerson(l, Maybe<string>.None)).ToList())
            .DistinctBy(p => p.Login, StringComparer.OrdinalIgnoreCase)
            .Select(p => names.GetValueOrDefault(p.Login, p))
            .Select(p => (Person: p, Count: count(Narrow(withOthers, p.Login))))
            .Where(x => x.Count > 0 || IsOn(x.Person.Login))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Person.Shown, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.Person.Login, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // The first name while nobody else on show has it, then the whole name, then the name with the login.
        string NameOf(TaskPerson person) =>
            new Func<TaskPerson, string>[] { p => p.First, p => p.Shown }
                .Where(words => people.Count(x => string.Equals(words(x.Person), words(person), StringComparison.OrdinalIgnoreCase)) == 1)
                .Select(words => words(person))
                .FirstOrDefault() ?? person.Full;
        return people.Select(x => new PersonChip(x.Person.Login, NameOf(x.Person), x.Person.Full, x.Count, IsOn(x.Person.Login))).ToArray();
    }

    /// <summary>
    /// The chips split into the first <paramref name="room"/> to draw and the rest for the "+N" menu. The person picked now
    /// is always drawn, in the last drawn place when it would be among the rest.
    /// </summary>
    public static (IReadOnlyList<PersonChip> Drawn, IReadOnlyList<PersonChip> Menu) Split(IReadOnlyList<PersonChip> chips, int room)
    {
        // One person over the room is drawn too: a "+1" would take the place of the very chip it hides.
        if (chips.Count <= room + 1) return (chips, []);
        var picked = chips.Skip(room).Where(c => c.On).ToArray();
        var drawn = chips.Take(room - picked.Length).Concat(picked).ToArray();
        return (drawn, chips.Except(drawn).ToArray());
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
