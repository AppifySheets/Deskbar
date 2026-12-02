using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE CLOCK OF THE ISSUE WATCH (Deskbar task 4c1efc97; rules in TaskIssues, memory on each task's TaskItem.Issues). The
// shape of RepoWatchPoll, which watches the pull requests: this class only decides WHEN to ask GitHub and hands the
// answers to TaskService.IssueLooked, which remembers, writes the thread lines and wakes the session.
//
// Every minute, and at once at the start, it reads the board for the open issues of open tasks and asks gh about each,
// ONE AFTER ANOTHER (Concat), skipping a tick while a look is still out, so a slow gh never piles calls up. With no such
// issue it asks nothing, so a machine that never uses issues runs no process at all.
//
// WHO "ME" IS: comments without a side marker count as the other side's only when another GitHub login wrote them
// (TaskIssues.FromOtherSide), so the poll needs this machine's own login. It is asked once (`gh api user`) and kept;
// a failure is asked again on the next tick, and no issue is looked at without it, since every unmarked comment of
// one's own would otherwise wake one's own session.
//
// A FAILED LOOK CHANGES NOTHING: gh missing, signed out or offline is traced once per run of failures of an issue and
// skipped; the issue's memory stays as it was, so the next good look tells everything that came meanwhile.
//
// Threads: `scheduler` is where the board is read and TaskService is told (the UI thread in the app, a TestScheduler in
// the tests); `background` is where the lookups are started (the thread pool unless a test says otherwise).
public sealed class IssueWatchPoll : IDisposable
{
    /// <summary>How often the open issues are asked about.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    readonly TaskService tasks;
    readonly Func<IssueLink, Task<Result<IssueFacts>>> look;
    readonly Func<Task<Result<string>>> login;
    readonly IScheduler scheduler;
    readonly IScheduler background;
    readonly Action<string>? trace;
    readonly Func<bool> enabled;
    readonly SerialDisposable lookCall = new();
    readonly CompositeDisposable subscriptions = new();

    bool looking;
    Maybe<string> me = Maybe<string>.None;
    readonly HashSet<string> failing = [];

    /// <param name="look">What GitHub says about one issue (GitHubCli.Issue).</param>
    /// <param name="login">This machine's own GitHub login (GitHubCli.Login).</param>
    /// <param name="enabled">Whether sessions keep their tasks at all (AppState.ClaudeTasksInEffect): a tick asks nothing while it is false.</param>
    public IssueWatchPoll(TaskService tasks, Func<IssueLink, Task<Result<IssueFacts>>> look, Func<Task<Result<string>>> login,
        IScheduler scheduler, IScheduler? background = null, Action<string>? trace = null, Func<bool>? enabled = null)
    {
        this.tasks = tasks;
        this.look = look;
        this.login = login;
        this.scheduler = scheduler;
        this.background = background ?? TaskPoolScheduler.Default;
        this.trace = trace;
        this.enabled = enabled ?? (() => true);
        subscriptions.Add(Observable.Interval(Every, scheduler).StartWith(scheduler, 0L).Subscribe(_ => Look()));
        subscriptions.Add(lookCall);
    }

    /// <summary>A closed issue is asked about on every this-many-th tick only (review finding 3).</summary>
    public const int ClosedEvery = 5;

    // The ticks so far, so a closed issue is asked about on every ClosedEvery-th one (the first tick included).
    long ticks;

    // The issues of open tasks, as (task, issue) pairs, on the board as it stands now: the open ones on every tick, the
    // closed ones too when `withClosed` (review finding 3: an issue closed by a merge can be reopened, or commented on,
    // by the other side, and that must still be heard; asking less often keeps gh's hourly limit for the open ones).
    IReadOnlyList<(Guid TaskId, IssueLink Link)> Watched(bool withClosed) =>
        tasks.Board.Tasks.Where(t => t.IsOpen)
            .SelectMany(t => t.Issues.Where(i => withClosed || !i.Closed).Select(i => (t.Id, i.Link)))
            .ToArray();

    // One tick: the watch list is read HERE, on `scheduler`, so the board is never read from the thread pool the gh
    // calls run on; the list is then fixed for this tick, and a look lands against the board as it stands by then.
    void Look()
    {
        var tick = ticks++;
        if (looking || !enabled()) return;
        var watched = Watched(tick % ClosedEvery == 0);
        if (watched.Count == 0) return;
        looking = true;
        lookCall.Disposable = Me()
            .SelectMany(who => who.HasValue ? Issues(watched, who.Value) : Observable.Empty<Unit>())
            .Subscribe(
                _ => { },
                error =>
                {
                    looking = false;
                    trace?.Invoke($"issue watch: look threw: {error.Message}");
                },
                () => looking = false);
    }

    // The own login, asked only while it is not known yet; a failure leaves it unknown for the next tick.
    IObservable<Maybe<string>> Me() =>
        me.HasValue
            ? Observable.Return(me)
            : Looked("the GitHub login", login)
                .Select(answer =>
                {
                    answer.Tap(who => me = who).TapError(error => trace?.Invoke($"issue watch: cannot tell this machine's GitHub login: {error}"));
                    return me;
                });

    // One look per watched issue, in sequence; each answer applied on `scheduler` against the board as it stands then.
    IObservable<Unit> Issues(IReadOnlyList<(Guid TaskId, IssueLink Link)> watched, string who) =>
        watched.ToObservable()
            .Select(w => Looked(w.Link.Key, () => look(w.Link)).Select(answer => (w.TaskId, w.Link, Answer: answer)))
            .Concat()
            .ObserveOn(scheduler)
            .Select(x =>
            {
                try
                {
                    x.Answer
                        .Tap(facts => tasks.IssueLooked(x.TaskId, x.Link, facts, who))
                        .Tap(() => failing.Remove(x.Link.Key))
                        .TapError(error =>
                        {
                            if (failing.Add(x.Link.Key)) trace?.Invoke($"issue watch: cannot read {x.Link.Key}: {error}");
                        });
                }
                catch (Exception e)
                {
                    trace?.Invoke($"issue watch: applying the look at {x.Link.Key} threw: {e.Message}");
                }
                return Unit.Default;
            });

    // Starts one gh call off the UI thread, as RepoWatchPoll's Looked does: a fault the call did not turn into a Result
    // becomes a failed one here, so it never ends the tick with `looking` left set.
    IObservable<Result<T>> Looked<T>(string what, Func<Task<Result<T>>> call) =>
        Observable.FromAsync(async () =>
            {
                try { return await call(); }
                catch (Exception e) { return Result.Failure<T>($"{what}: {e.Message}"); }
            })
            .SubscribeOn(background);

    public void Dispose() => subscriptions.Dispose();
}
