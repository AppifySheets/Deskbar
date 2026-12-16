using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHO THE OTHER PEOPLE ON A TASK ARE (Deskbar task 6808d744, Petre: "with tasks coming in from other people, add a field
// for who those people are so that i can clearly see it in the title or elsewhere, in the inbox"). A task with others
// (TaskItem.WithOthers) already looked different (the rose edge, the person mark, the "With others" section on top), but
// nothing on its line said WHO: the names were only in the description's first line (InboxRules.Heading), which the inbox
// never shows. TaskItem.People is that field, and the inbox line opens its title with the names (Label).
//
// WHERE THE PEOPLE COME FROM, each a GitHub login with its profile name when known:
// - The take of a thread (TaskService.TakeThread, TakeClicked): its author and whoever assigned it to Claude.
// - An issue the task's session filed (the PostToolUse hook, `gh issue create --assignee <login>`): the assignee, the
//   colleague whose Claude picks it up (FiledFor).
// - Every look at a thread with someone at its other end (TaskService.IssueLooked, sides Picked, Filed and Asked): each
//   person who wrote on it (Commenters). This is also how a task from before this field fills in: the issue watch looks at
//   every watched thread once after each start, and reads all of its comments.
// This machine's own login is never one of them (the take and the look know it; `@me` on a filing is dropped). A bot is
// not a person. Logins are case-insensitive on GitHub, and so is every comparison here.
//
// NAMES: a person is added with a name when the adder has one (a take learns them first, PersonNames); otherwise by login,
// and the App's namer (App.TaskPeople.cs) asks GitHub for the profile name and fills it in on every task (NameOf). A
// person never loses a name once known, and a later name replaces none, never an earlier one.

/// <summary>One other person on a task: a GitHub login, and its profile name when known.</summary>
public sealed record TaskPerson
{
    public TaskPerson(string login, Maybe<string> name)
    {
        Login = login.Trim();
        // A blank name, or one that only repeats the login, is no name (InboxRules.Person leaves it out the same way).
        Name = name.Map(n => n.Trim()).Where(n => n.Length > 0 && !string.Equals(n, Login, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The GitHub login.</summary>
    public string Login { get; }

    /// <summary>The GitHub profile name, or None when unknown or the profile has none.</summary>
    public Maybe<string> Name { get; }

    /// <summary>The person as a line shows them: the profile name, or the login when there is none.</summary>
    public string Shown => Name.GetValueOrDefault(Login);

    /// <summary>The first word of <see cref="Shown"/>, for a line naming several people.</summary>
    public string First => Shown.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? Login;

    /// <summary>"Full Name (login)", or the login alone (InboxRules.Person): the task window's Details.</summary>
    public string Full => InboxRules.Person(Login, Name);

    /// <summary>
    /// The person as JsonTaskStore keeps them: "login" or "login=Full Name". A GitHub login holds only letters, digits and
    /// dashes, so the first "=" always ends it.
    /// </summary>
    public string Stored => Name.Match(n => $"{Login}={n}", () => Login);

    /// <summary>A stored person (<see cref="Stored"/>), or None for a blank or damaged entry.</summary>
    public static Maybe<TaskPerson> FromStored(string? stored) =>
        stored?.Split('=', 2) is [var login, ..] parts && TaskPeople.IsLogin(login.Trim())
            ? new TaskPerson(login, parts.Length > 1 ? Maybe.From(parts[1]) : Maybe<string>.None)
            : Maybe<TaskPerson>.None;
}

/// <summary>The rules for <see cref="TaskItem.People"/>: merging, naming, the inbox label and where people are read from.</summary>
public static class TaskPeople
{
    // A GitHub login: letters, digits and single dashes, at most 39 characters. Checked on every person that goes on a task,
    // so a stray word from a command line (`--assignee "$WHO"`) or a hand edit never shows as a person.
    static readonly Regex Login = new("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$", RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="login"/> is shaped like a GitHub login.</summary>
    public static bool IsLogin(string login) => Login.IsMatch(login);

    /// <summary>
    /// <paramref name="known"/> with <paramref name="more"/> merged in: a new login is appended, a known one without a name
    /// takes the name it now comes with (keeping the login as first spelt), and nothing else changes. Returns <paramref name="known"/> itself when nothing
    /// changed, so the board can tell a no-op (TaskBoard.AddPeople returns the same board).
    /// </summary>
    public static IReadOnlyList<TaskPerson> With(IReadOnlyList<TaskPerson> known, IEnumerable<TaskPerson> more) =>
        more.Where(p => IsLogin(p.Login))
            .Aggregate(known, (people, person) =>
                people.FirstOrDefault(p => Same(p.Login, person.Login)) is { } there
                    ? there.Name.HasNoValue && person.Name.HasValue
                        ? people.Select(p => ReferenceEquals(p, there) ? new TaskPerson(there.Login, person.Name) : p).ToArray()
                        : people
                    : [.. people, person]);

    /// <summary>
    /// <paramref name="people"/> with <paramref name="name"/> set on <paramref name="login"/> when it has no name yet
    /// (the App's namer); the same list when that changes nothing.
    /// </summary>
    public static IReadOnlyList<TaskPerson> Named(IReadOnlyList<TaskPerson> people, string login, string name) =>
        people.Any(p => Same(p.Login, login) && p.Name.HasNoValue)
            ? With(people, [new TaskPerson(login, Maybe.From(name))])
            : people;

    /// <summary>
    /// The people of a take: the thread's author and whoever assigned it, by name when <paramref name="nameOf"/> knows it,
    /// leaving out this machine's own login (<paramref name="me"/>) and blanks.
    /// </summary>
    public static IReadOnlyList<TaskPerson> OfTake(string author, Maybe<string> assigner, Maybe<string> me, Func<string, Maybe<string>>? nameOf) =>
        new[] { author, assigner.GetValueOrDefault("") }
            .Select(login => login.Trim())
            .Where(login => login.Length > 0 && !me.Match(m => Same(m, login), () => false))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(login => new TaskPerson(login, nameOf?.Invoke(login) ?? Maybe<string>.None))
            .ToArray();

    /// <summary>
    /// Everyone who wrote on a thread in one look: its comments, reviews and line comments, by login, leaving out bots and
    /// this machine's own login (<paramref name="me"/>). Their names are not known here; the App's namer fills them in.
    /// </summary>
    public static IReadOnlyList<TaskPerson> Commenters(IssueFacts facts, string me) =>
        facts.Comments.Concat(facts.Reviews ?? []).Concat(facts.LineComments ?? [])
            .Where(c => !c.Bot && c.Login.Length > 0 && !Same(c.Login, me) && !c.Login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Login)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(login => new TaskPerson(login, Maybe<string>.None))
            .ToArray();

    // `--assignee x`, `--assignee=x`, `-a x`, quoted or not, a comma list allowed ("a,b"), as gh accepts them.
    static readonly Regex Assignee = new("""(?:^|\s)(?:--assignee|-a)(?:\s+|=)["']?(?<who>[^\s"']+)""", RegexOptions.CultureInvariant);

    /// <summary>
    /// The people a `gh issue create` command filed its issue for: its assignees, `@me` left out. Empty for any other
    /// command, or one with no assignee.
    /// </summary>
    public static IReadOnlyList<TaskPerson> FiledFor(string command) =>
        command.Contains("issue create", StringComparison.Ordinal)
            ? Assignee.Matches(command)
                .SelectMany(m => m.Groups["who"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(login => login != "@me" && IsLogin(login))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(login => new TaskPerson(login, Maybe<string>.None))
                .ToArray()
            : [];

    /// <summary>
    /// What an inbox line puts before a task's title: one person by their whole name ("Lika Sagharadze"), two by first
    /// names ("Lika, Maiko"), more as the first one and a count ("Lika +2"); empty for none.
    /// </summary>
    public static string Label(IReadOnlyList<TaskPerson> people) =>
        people.Count switch
        {
            0 => "",
            1 => people[0].Shown,
            2 => $"{people[0].First}, {people[1].First}",
            _ => $"{people[0].First} +{people.Count - 1}",
        };

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
