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
// WHAT IS WATCHED (PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "How long, and how
// often"): the threads of open tasks, issues and pull requests alike, closed ones included (a reopen or a late comment
// must still be heard), and some of a closed task's (below). One exception: a task's OWN pull request (side Author) is watched only while the task is not
// Done; after that RepoWatch reports the merge and nobody needs its comments. A closed own pull request stays on the list
// (whole-branch review, Minor 2): one closed and reopened must be heard again, and with the per-repository question
// below a quiet closed one costs no look, only one GitHub names as changed does. Done can
// arrive at any time, so this is decided per tick from the board. Each tick starts by seeding the own pull requests of
// open tasks that have no thread yet (TaskService.SeedOwnPullThreads, which writes nothing when there is nothing to
// seed), so a Done task reopened gets its thread back without a restart.
//
// ONE QUESTION PER REPOSITORY, THEN ONLY THE THREADS THAT MOVED. A look at a thread costs two gh calls, and the board
// held 117 own pull requests when this was written, so one look per thread per minute would eat most of the login's
// 5,000 hourly calls. Instead, every minute, each repository with a watched thread is asked once which of its issues and
// pull requests changed since its last good look (`changed`: GitHub's updated_at, which a comment, a close, a reopen and
// a merge all move), and only those threads are looked at. The rest of the rules:
//   - The first tick after start knows nothing of what happened while Deskbar was not running: it asks no repository
//     and looks at every watched thread (a thread's own memory then tells what it missed).
//   - "Since" is the START of the repository's last good tick less Overlap, so a change made while that tick was out,
//     or stamped by a GitHub clock a little behind this one, is still in the answer. Telling a thread twice costs only a
//     look: TaskIssues.Step remembers the newest comment id and tells nothing it has seen.
//   - A failed `changed` looks at nothing in that repository this tick and leaves the last good start as it was, so the
//     next good answer covers the gap.
//   - A thread is also looked at, changed or not, until it has had one good look since it joined the watch list (new on
//     the board, its task reopened): a thread that has not learned where its comments stand would otherwise only learn
//     it from the comment that moves it next, and wake nobody with that comment.
//   - A thread whose LAST look failed (gh's answer, or applying it) is looked at again on the next tick, changed or not,
//     even if an earlier look was good: the repository's since has already moved past the change that picked it, so
//     `changed` may never name it again, and the comment that moved it would wait for the next one.
//
// Looks go ONE AFTER ANOTHER (Concat), repository by repository, skipping a tick while one is still out, so a slow gh
// never piles calls up. With no watched thread it asks nothing, so a machine that never uses issues runs no process.
//
// A CLOSED TASK STILL HEARS ITS OPEN THREADS (Deskbar task b33b9d9f, Petre: "if there's new activity on the issue after i
// close the task, my task should reawaken, even from closed"). TaskBoard.FollowsAfterClose says which: the threads it picked up
// or filed that GitHub still had open at the last look. What a look finds new there reopens the task
// (TaskService.IssueLooked). A thread found closed leaves the list for good. They never hold up the open tasks' news:
//   - The open tasks' threads go first in a tick, and of the closed tasks' threads with no good look yet only
//     ClosedPerTick join each tick, so a start with hundreds of them spreads the looks over the next minutes.
//   - One whose look failed (its repository deleted, say) is asked again after ClosedRetry, not every minute. Its own
//     memory on the task is untouched, so the later look tells what came meanwhile.
//   - While ANOTHER PC of this login is the main one, a picked-up thread of a closed task is left to that PC, whose inbox may
//     take it (InboxRules.LeftOverSince): otherwise one comment would start a session on each PC.
//
// WHO "ME" IS: comments without a side marker count as the other side's only when another GitHub login wrote them
// (TaskIssues.FromOtherSide), so the poll needs this machine's own login. It is asked once (`gh api user`) and kept;
// a failure is asked again on the next tick, and no thread is looked at without it, since every unmarked comment of
// one's own would otherwise wake one's own session.
//
// A FAILED LOOK CHANGES NOTHING: gh missing, signed out or offline is traced once per run of failures of a thread (or of
// a repository's question) and skipped; the thread's memory stays as it was, so the next good look tells everything
// that came meanwhile.
//
// Threads: `scheduler` is where the board is read, the poll's own memory kept and TaskService told (the UI thread in the
// app, a TestScheduler in the tests); `background` is where the gh calls are started (the thread pool unless a test says
// otherwise).
public sealed class IssueWatchPoll : IDisposable
{
    /// <summary>How often the repositories with watched threads are asked what changed.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How far before the last good tick's start the next "what changed" asks from: room for this machine's clock and
    /// GitHub's to differ, and for a change stamped while that tick was out. A repeat costs one look and tells nothing twice.
    /// </summary>
    public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(2);

    /// <summary>How many threads of closed tasks that have had no good look yet join the watch list per tick.</summary>
    public const int ClosedPerTick = 10;

    /// <summary>How long a closed task's thread whose look failed is left alone.</summary>
    public static readonly TimeSpan ClosedRetry = TimeSpan.FromMinutes(30);

    readonly TaskService tasks;
    readonly Func<IssueLink, Task<Result<IssueFacts>>> look;
    readonly Func<string, string, DateTimeOffset, Task<Result<IReadOnlyList<int>>>> changed;
    readonly Func<Task<Result<string>>> login;
    readonly IScheduler scheduler;
    readonly IScheduler background;
    readonly Action<string>? trace;
    readonly Func<bool> enabled;
    readonly SerialDisposable lookCall = new();
    readonly CompositeDisposable subscriptions = new();

    bool looking;
    Maybe<string> me = Maybe<string>.None;
    readonly Guid? machineId;
    // Threads (Watch.Key) and repositories (lower-case "owner/repo") whose last look failed: traced once per run.
    readonly HashSet<string> failing = [];
    readonly HashSet<string> failingRepositories = [];
    // Per repository, the start of its last good tick: what the next "what changed" asks from (less Overlap).
    readonly Dictionary<string, DateTimeOffset> lastGood = [];
    // The watched threads (Watch.Key) that have had a good look since they joined the watch list; one that leaves the
    // list is forgotten here, so coming back it is looked at once again.
    readonly HashSet<string> known = [];
    // The closed tasks' threads (Watch.Key) whose last look failed, and when they may be looked at again (ClosedRetry).
    readonly Dictionary<string, DateTimeOffset> closedRetryAt = [];
    readonly Func<bool> anotherPcIsMain;

    /// <param name="look">What GitHub says about one issue or pull request (GitHubCli.Issue).</param>
    /// <param name="changed">The numbers of a repository's issues and pull requests updated since the given time (GitHubCli.Changed).</param>
    /// <param name="login">This machine's own GitHub login (GitHubCli.Login).</param>
    /// <param name="enabled">Whether sessions keep their tasks at all (AppState.ClaudeTasksInEffect): a tick asks nothing while it is false.</param>
    /// <param name="machineId">This PC's id (WorkspaceManager.MachineId), so a click-made task waiting for Start is not told
    /// of this PC's own claim on its thread (TaskIssues.Step, re-review R4 of the task issue button).</param>
    /// <param name="anotherPcIsMain">Whether another PC of this login is the main one (AppState.MainPcId), whose inbox takes the
    /// threads this PC's closed tasks picked up.</param>
    public IssueWatchPoll(TaskService tasks, Func<IssueLink, Task<Result<IssueFacts>>> look,
        Func<string, string, DateTimeOffset, Task<Result<IReadOnlyList<int>>>> changed, Func<Task<Result<string>>> login,
        IScheduler scheduler, IScheduler? background = null, Action<string>? trace = null, Func<bool>? enabled = null, Guid? machineId = null,
        Func<bool>? anotherPcIsMain = null)
    {
        this.anotherPcIsMain = anotherPcIsMain ?? (() => false);
        this.machineId = machineId;
        this.tasks = tasks;
        this.look = look;
        this.changed = changed;
        this.login = login;
        this.scheduler = scheduler;
        this.background = background ?? TaskPoolScheduler.Default;
        this.trace = trace;
        this.enabled = enabled ?? (() => true);
        subscriptions.Add(Observable.Interval(Every, scheduler).StartWith(scheduler, 0L).Subscribe(_ => Look()));
        subscriptions.Add(lookCall);
    }

    // One watched thread on one task. The key tells the same thread on two tasks apart: each task remembers it on its own.
    sealed record Watch(Guid TaskId, IssueLink Link)
    {
        public string Key => $"{TaskId:N} {Link.Key}";
    }

    // The watched threads of one repository (lower-case "owner/repo"), with the spelling gh is asked in.
    sealed record Repository(string Key, string Owner, string Repo, IReadOnlyList<Watch> Threads);

    // Whether a thread of this task is watched now (the rules at the top): an own pull request only while the task is
    // not Done, closed or not (a reopen must be heard), everything else while the task is open; of a closed task only the
    // open threads with someone else at their other end.
    bool Watched(TaskItem task, TaskIssue thread) =>
        task.IsOpen
            ? thread.Side != IssueSide.Author || task.Status != TaskStatus.Done
            : !(thread.Side == IssueSide.Picked && anotherPcIsMain()) && tasks.Board.FollowsAfterClose(task, thread);

    // The watched threads of the open tasks, or of the closed ones.
    IReadOnlyList<Watch> Watches(bool open) =>
        tasks.Board.Tasks.Where(t => t.IsOpen == open)
            .SelectMany(t => t.Issues.Where(i => Watched(t, i)).Select(i => new Watch(t.Id, i.Link)))
            .ToArray();

    // The closed tasks' threads this tick: those with a good look behind them, and the next few without one.
    IReadOnlyList<Watch> ClosedWatches() =>
        Watches(open: false).ToLookup(w => known.Contains(w.Key)) is var closed
            ? [.. closed[true], .. closed[false].Where(w => !closedRetryAt.TryGetValue(w.Key, out var at) || at <= scheduler.Now).Take(ClosedPerTick)]
            : [];

    // The watched threads on the board as it stands now, the open tasks' first, grouped by repository.
    IReadOnlyList<Repository> Repositories() =>
        Watches(open: true).Concat(ClosedWatches())
            .GroupBy(w => $"{w.Link.Owner}/{w.Link.Repo}".ToLowerInvariant())
            .Select(g => new Repository(g.Key, g.First().Link.Owner, g.First().Link.Repo, g.ToArray()))
            .ToArray();

    // One tick: the watch list is read HERE, on `scheduler`, so the board is never read from the thread pool the gh
    // calls run on; the list is then fixed for this tick, and a look lands against the board as it stands by then.
    void Look()
    {
        if (looking || !enabled()) return;
        var start = scheduler.Now;
        Seed();
        var repositories = Repositories();
        // A thread that left the watch list is forgotten, so it is looked at once again if it comes back. So is a
        // repository with no watched thread left: coming back days later it starts afresh with a look at each of its
        // threads, instead of asking GitHub for every change since a since long gone.
        known.IntersectWith(repositories.SelectMany(r => r.Threads).Select(w => w.Key));
        lastGood.Keys.Except(repositories.Select(r => r.Key)).ToList().ForEach(key => lastGood.Remove(key));
        if (repositories.Count == 0) return;
        looking = true;
        lookCall.Disposable = Me()
            .ObserveOn(scheduler)
            .SelectMany(who => who.HasValue
                ? repositories.ToObservable().Select(r => Step(r, start, who.Value)).Concat()
                : Observable.Empty<Unit>())
            .Subscribe(
                _ => { },
                error =>
                {
                    looking = false;
                    trace?.Invoke($"issue watch: look threw: {error.Message}");
                },
                () => looking = false);
    }

    // The own pull requests of open tasks that have no thread yet become one (a Done task reopened, for one); a failure
    // to save is traced and the tick goes on with the board as it is.
    void Seed()
    {
        try { tasks.SeedOwnPullThreads(); }
        catch (Exception e) { trace?.Invoke($"issue watch: seeding own pull requests threw: {e.Message}"); }
    }

    // One repository's part of a tick: which of its threads to look at, then those looks. Runs on `scheduler`.
    IObservable<Unit> Step(Repository repository, DateTimeOffset start, string who) =>
        Picked(repository, start).SelectMany(threads => Threads(threads, who));

    // The threads to look at: all of them on the repository's first good tick, else those GitHub says changed and those
    // with no good look yet; none when GitHub could not say. A good answer moves the repository's since to this tick.
    IObservable<IReadOnlyList<Watch>> Picked(Repository repository, DateTimeOffset start) =>
        lastGood.TryGetValue(repository.Key, out var last)
            ? Looked($"the changes in {repository.Key}", () => changed(repository.Owner, repository.Repo, last - Overlap))
                .ObserveOn(scheduler)
                .Select(answer => answer
                    .Tap(_ =>
                    {
                        lastGood[repository.Key] = start;
                        failingRepositories.Remove(repository.Key);
                    })
                    .Map(numbers => numbers.ToHashSet())
                    .Map(moved => (IReadOnlyList<Watch>)repository.Threads.Where(w => moved.Contains(w.Link.Number) || !known.Contains(w.Key)).ToArray())
                    .TapError(error =>
                    {
                        if (failingRepositories.Add(repository.Key)) trace?.Invoke($"issue watch: cannot ask {repository.Key} what changed: {error}");
                    })
                    .GetValueOrDefault([]))
            : Observable.Defer(() =>
            {
                lastGood[repository.Key] = start;
                return Observable.Return(repository.Threads);
            });

    // One look per picked thread, in sequence; each answer applied on `scheduler` against the board as it stands then.
    IObservable<Unit> Threads(IReadOnlyList<Watch> threads, string who) =>
        threads.ToObservable()
            .Select(w => Looked(w.Link.Key, () => look(w.Link)).Select(answer => (Watch: w, Answer: answer)))
            .Concat()
            .ObserveOn(scheduler)
            .Select(x =>
            {
                try
                {
                    x.Answer
                        .Tap(facts => tasks.IssueLooked(x.Watch.TaskId, x.Watch.Link, facts, who, machineId))
                        .Tap(() => known.Add(x.Watch.Key))
                        .Tap(() => failing.Remove(x.Watch.Link.Key))
                        .Tap(() => closedRetryAt.Remove(x.Watch.Key))
                        .TapError(error =>
                        {
                            // Unseen again: the repository's since has moved past the change that picked this thread,
                            // so `changed` may never name it again; out of `known`, it is looked at on the next tick.
                            known.Remove(x.Watch.Key);
                            if (tasks.Board.Tasks.Any(t => t.Id == x.Watch.TaskId && !t.IsOpen)) closedRetryAt[x.Watch.Key] = scheduler.Now + ClosedRetry;
                            if (failing.Add(x.Watch.Link.Key)) trace?.Invoke($"issue watch: cannot read {x.Watch.Link.Key}: {error}");
                        });
                }
                catch (Exception e)
                {
                    // The answer was not applied either (IssueLooked threw), so the same holds as for a failed look.
                    known.Remove(x.Watch.Key);
                    trace?.Invoke($"issue watch: applying the look at {x.Watch.Link.Key} threw: {e.Message}");
                }
                return Unit.Default;
            });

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
