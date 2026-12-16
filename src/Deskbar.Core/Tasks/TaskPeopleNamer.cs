using CSharpFunctionalExtensions;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;

namespace Deskbar.Core.Tasks;

// THE PEOPLE ON TASKS GET THEIR NAMES (Deskbar task 6808d744). Most people go on a task by login only: the issue watch
// reads who opened, was assigned to or wrote on a thread (TaskPeople.OfLook) and cannot wait on a gh call there. The inbox
// line should still say "Lika Sagharadze", not "sagharadzemaiko", so this class watches the board and, for every login on
// a task without a name, asks GitHub for the profile name through the app's one PersonNames cache, then writes what it
// learnt onto every task that names the login (TaskService.NamePerson). A login whose profile has no name is asked once
// per run (PersonNames keeps that answer).
//
// A FAILED CALL (gh signed out, offline, a deleted account) is not kept by PersonNames, by design (the traps file: never
// cache a failure that can succeed later). Asked again on every board change, it would start a gh process every 10
// seconds for the rest of the run (review finding 1), so this class keeps its own next try per login, backing off from
// FirstRetry and doubling up to LastRetry. Only this class reads or writes that map, always on `scheduler`.
//
// PACE: the board changes often (every status line, every comment), so the board is read at most once per Every, and
// never while a round of calls is still out (Concat). The board is read on `scheduler` (the UI thread in the app), the
// calls run on the thread pool (Task.Run: gh's process starts before its first await), and the names are applied on
// `scheduler` again.
public sealed class TaskPeopleNamer : IDisposable
{
    /// <summary>How often, at most, the board is read for people without a name.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    /// <summary>How long a login waits after its first failed call, doubling after each further one.</summary>
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);

    /// <summary>The longest a login waits between failed calls.</summary>
    public static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(30);

    readonly IDisposable subscription;
    readonly TaskService tasks;
    readonly PersonNames names;
    readonly IScheduler scheduler;

    // Per login whose last call failed: when it may be asked again, and how long the wait after the next failure is.
    readonly Dictionary<string, (DateTimeOffset At, TimeSpan Wait)> retry = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="tasks">The board and its changes; names go back through TaskService.NamePerson.</param>
    /// <param name="names">The app's cache of profile names (PersonNames), shared with the inbox's takes.</param>
    /// <param name="scheduler">Where the board is read and the names are applied (the UI thread in the app).</param>
    /// <param name="trace">Optional trace for a round that threw.</param>
    public TaskPeopleNamer(TaskService tasks, PersonNames names, IScheduler scheduler, Action<string>? trace = null)
    {
        this.tasks = tasks;
        this.names = names;
        this.scheduler = scheduler;
        subscription = tasks.Changed
            .StartWith(Unit.Default)
            .Sample(Every, scheduler)
            .ObserveOn(scheduler)
            .Select(_ => Unnamed())
            .Where(logins => logins.Count > 0)
            .Select(logins => Observable.FromAsync(() => Task.Run(() => names.Learn(logins))).Select(_ => logins))
            .Concat()
            .ObserveOn(scheduler)
            .Subscribe(Apply, error => trace?.Invoke($"people namer: stopped, a round threw: {error.Message}"));
    }

    // Every login some task names without a profile name, each once, unless its profile is known to have no name or it
    // waits out a failed call. One already learnt WITH a name (by a take) is kept: Learn skips it, Apply writes it on.
    IReadOnlyList<string> Unnamed() =>
        tasks.Board.Tasks
            .SelectMany(t => t.People)
            .Where(p => p.Name.HasNoValue)
            .Select(p => p.Login)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(login => !(names.Knows([login]) && names.Of(login).HasNoValue) && !(retry.TryGetValue(login, out var next) && next.At > scheduler.Now))
            .ToArray();

    // A round's answers: a learnt name goes onto the tasks; a login still unknown failed, and waits longer before its next try.
    void Apply(IReadOnlyList<string> logins) =>
        logins.ToList().ForEach(login =>
        {
            if (names.Knows([login]))
            {
                retry.Remove(login);
                names.Of(login).Tap(name => tasks.NamePerson(login, name));
                return;
            }
            var wait = retry.TryGetValue(login, out var last) ? TimeSpan.FromTicks(Math.Min(last.Wait.Ticks * 2, LastRetry.Ticks)) : FirstRetry;
            retry[login] = (scheduler.Now + wait, wait);
        });

    public void Dispose() => subscription.Dispose();
}
