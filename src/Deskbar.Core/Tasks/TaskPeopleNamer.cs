using CSharpFunctionalExtensions;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;

namespace Deskbar.Core.Tasks;

// THE PEOPLE ON TASKS GET THEIR NAMES (Deskbar task 6808d744). Most people go on a task by login only: the issue watch
// reads who wrote on a thread (TaskPeople.Commenters) and the PostToolUse hook reads who an issue was filed for
// (TaskPeople.FiledFor), and neither can wait on a gh call. The inbox line should still say "Lika Sagharadze", not
// "sagharadzemaiko", so this class watches the board and, for every login on a task without a name, asks GitHub for the
// profile name through the app's one PersonNames cache, then writes what it learnt onto every task that names the login
// (TaskService.NamePerson). A login whose profile has no name is asked once per run (PersonNames keeps that answer); a
// failed call is not kept, so the next board change asks again.
//
// PACE: the board changes often (every status line, every comment), so the board is read at most once per Every, and
// never while a round of calls is still out (Concat). The board is read on `scheduler` (the UI thread in the app), the
// calls run wherever their tasks run, and the names are applied on `scheduler` again.
public sealed class TaskPeopleNamer : IDisposable
{
    /// <summary>How often, at most, the board is read for people without a name.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    readonly IDisposable subscription;

    /// <param name="tasks">The board and its changes; names go back through TaskService.NamePerson.</param>
    /// <param name="names">The app's cache of profile names (PersonNames), shared with the inbox's takes.</param>
    /// <param name="scheduler">Where the board is read and the names are applied (the UI thread in the app).</param>
    /// <param name="trace">Optional trace for a round that threw.</param>
    public TaskPeopleNamer(TaskService tasks, PersonNames names, IScheduler scheduler, Action<string>? trace = null) =>
        subscription = tasks.Changed
            .StartWith(Unit.Default)
            .Sample(Every, scheduler)
            .ObserveOn(scheduler)
            .Select(_ => Unnamed(tasks))
            .Where(logins => logins.Count > 0)
            .Select(logins => Observable.FromAsync(() => names.Learn(logins)).Select(_ => logins))
            .Concat()
            .ObserveOn(scheduler)
            .Subscribe(
                logins => logins.ToList().ForEach(login => names.Of(login).Tap(name => tasks.NamePerson(login, name))),
                error => trace?.Invoke($"people namer: stopped, a round threw: {error.Message}"));

    // Every login some task names without a profile name, each once.
    static IReadOnlyList<string> Unnamed(TaskService tasks) =>
        tasks.Board.Tasks
            .SelectMany(t => t.People)
            .Where(p => p.Name.HasNoValue)
            .Select(p => p.Login)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public void Dispose() => subscription.Dispose();
}
