using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tasks;

// THE CLOCK OF THE REPOSITORY WATCH (Deskbar task c8e6967d; spec docs/superpowers/specs/2026-11-27-repo-watcher-design.md,
// plan docs/superpowers/plans/2026-11-27-repo-watch.md, rules in RepoWatch, memory in TaskService). RepoWatch holds the
// rules as pure functions and TaskService the memory; this class only decides WHEN to ask GitHub and hands the answers
// over, the shape of RunningChangeWatch.
//
// Every minute, and at once at the start, it reads the board for the repositories that have a task in flight
// (RepoWatch.InFlight), asks GitHub about each repository's pull requests in ONE query, and gives the answer to
// RepoWatch.Poll through TaskService.Watched, which stores the memory and announces the nudges. Then, for each merge the
// watch follows (TaskService.Watch.Following), it asks for the workflow runs on the merge commit and gives the answer to
// RepoWatch.Follow through TaskService.Followed. With nothing in flight it asks nothing, so a machine without such tasks,
// or without `gh`, runs no process at all.
//
// ONE AFTER ANOTHER, and one look at a time: the repositories and merges of a tick are asked in sequence (Concat), never
// all at once, and a tick that comes while a look is still out is skipped, so a slow or hung gh never piles calls up
// (the reasoning of RunningChangeWatch's header; Petre's gh limit is shared with every session).
//
// A FAILED LOOK CHANGES NOTHING the watch knows about the pull requests. gh missing, signed out, offline or an answer that
// cannot be read is traced (once per run of failures of a repository, not every minute) and skipped: the repository's
// LastSuccess is not renewed, so after five minutes TaskService.IsWatched turns false and the sessions' prompt line drops
// "Deskbar watches your pull request" (the spec's fallback, Review Focus 2). A dropped sentence tells a waiting session
// nothing, though, so the run of failures is also counted (RepoWatch.Failed, task a009b01f): five minutes into it the
// sessions relying on the watch are told outright to watch for themselves, and the look that ends it tells them it is back.
//
// Threads: `scheduler` is where the board is read and TaskService is told (the UI thread in the app, a TestScheduler in
// the tests); `background` is where the lookups are started (the thread pool unless a test says otherwise).
public sealed class RepoWatchPoll : IDisposable
{
    /// <summary>How often the board is read for repositories with a task in flight.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    readonly TaskService tasks;
    readonly Func<string, IReadOnlyList<PullRequestLink>, Task<Result<IReadOnlyList<PullFacts>>>> lookRepository;
    readonly Func<PullRequestLink, string, Task<Result<IReadOnlyList<RunFacts>>>> lookRuns;
    readonly Func<PullRequestLink, string, RunFacts, Task<Result<IReadOnlyList<RunFacts>>>> lookLater;
    readonly Func<PullRequestLink, string, Task<Result<IReadOnlyList<Taker>>>> lookTakers;
    readonly Func<PullRequestLink, Task<Result<IReadOnlyList<RecentCommit>>>> lookHistory;
    readonly IScheduler scheduler;
    readonly IScheduler background;
    readonly Action<string>? trace;
    readonly Func<bool> enabled;
    readonly SerialDisposable lookCall = new();
    readonly CompositeDisposable subscriptions = new();

    // Whether a look is out: a tick that comes meanwhile skips.
    bool looking;

    // Whether CI news (Heard) came while a look was out: that look may have asked GitHub before the run finished, so one
    // more look follows as soon as it ends, instead of the news waiting for the next minute's tick.
    bool lookAgain;

    // CI news that asks for a look (Heard). Throttled on `scheduler`, so a burst of runs finishing together (one push
    // starts several workflows) makes one look, not one per run.
    readonly Subject<Unit> early = new();

    /// <summary>How long CI news waits for more news before its look starts (see <see cref="Heard"/>).</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    // The repositories (and merges) whose last look failed, so a trace line is written on the first failure of a run only.
    readonly HashSet<string> failing = [];

    /// <param name="lookRepository">What GitHub says about the given pull requests of one "owner/repo" (GitHubCli.Repository).</param>
    /// <param name="lookRuns">The workflow runs on a merge commit of a pull request's repository (GitHubCli.Runs).</param>
    /// <param name="enabled">Whether sessions keep their tasks at all (AppState.ClaudeTasksInEffect): a tick asks nothing while it is false.</param>
    /// <param name="lookLater">
    /// The later runs of a cancelled run's workflow on a base branch (GitHubCli.LaterRuns, Deskbar task 08bafb3c): asked when
    /// a newer merge cancelled a run on a followed merge commit (RepoWatch.Superseded), so the follow can wait for the run
    /// that took over. Without it no later run is ever found, and such a follow ends at its three-hour limit.
    /// </param>
    /// <param name="lookTakers">
    /// The pull requests whose head is a given branch (GitHubCli.Takers, Deskbar-reports #179): asked once when a pull request
    /// merged into a branch that is not the default one (RepoWatch.NeedTakers). Without it none is ever found, and such a
    /// merge's own runs are followed.
    /// </param>
    /// <param name="lookHistory">
    /// Main's last hundred commits with their checks (GitHubCli.MainHistory, Deskbar-reports #222): asked only when a saved red
    /// main's commit is older than the commits the look has (RepoWatch.NeedsHistory). Without it the history reads as empty.
    /// </param>
    public RepoWatchPoll(TaskService tasks,
        Func<string, IReadOnlyList<PullRequestLink>, Task<Result<IReadOnlyList<PullFacts>>>> lookRepository,
        Func<PullRequestLink, string, Task<Result<IReadOnlyList<RunFacts>>>> lookRuns,
        IScheduler scheduler, IScheduler? background = null, Action<string>? trace = null, Func<bool>? enabled = null,
        Func<PullRequestLink, string, RunFacts, Task<Result<IReadOnlyList<RunFacts>>>>? lookLater = null,
        Func<PullRequestLink, string, Task<Result<IReadOnlyList<Taker>>>>? lookTakers = null,
        Func<PullRequestLink, Task<Result<IReadOnlyList<RecentCommit>>>>? lookHistory = null)
    {
        this.tasks = tasks;
        this.lookRepository = lookRepository;
        this.lookRuns = lookRuns;
        this.lookLater = lookLater ?? ((_, _, _) => Task.FromResult(Result.Success<IReadOnlyList<RunFacts>>([])));
        this.lookTakers = lookTakers ?? ((_, _) => Task.FromResult(Result.Success<IReadOnlyList<Taker>>([])));
        this.lookHistory = lookHistory ?? (_ => Task.FromResult(Result.Success<IReadOnlyList<RecentCommit>>([])));
        this.scheduler = scheduler;
        this.background = background ?? TaskPoolScheduler.Default;
        this.trace = trace;
        this.enabled = enabled ?? (() => true);
        subscriptions.Add(Observable.Interval(Every, scheduler).StartWith(scheduler, 0L).Subscribe(_ => Look()));
        subscriptions.Add(early.Throttle(Settle, scheduler).Subscribe(_ => Look()));
        subscriptions.Add(lookCall);
    }

    /// <summary>
    /// GitHub's webhook said a run finished (Deskbar task 4c8b43d7, CiNewsClient): when its repository has a pull request
    /// in flight or a followed merge, the watch looks now instead of at the next minute's tick. The news itself decides
    /// nothing: the look asks GitHub, and the same rules as every tick run on that answer (CiNews's header says why).
    /// News about any other repository is ignored here. Call it on `scheduler`, the thread the board is read on.
    /// </summary>
    public void Heard(CiNews news)
    {
        if (!enabled() || !Watches(news.Repository)) return;
        trace?.Invoke($"repo watch: CI news for {news.Repository} ({news.Name} {news.Conclusion}), looking now");
        if (looking) lookAgain = true;
        else early.OnNext(Unit.Default);
    }

    // Whether a look would ask GitHub anything about this repository: a pull request of it in flight, or a followed merge
    // in it. Repository names compare without case, as GitHub's do.
    bool Watches(string repository) =>
        RepoWatch.InFlight(tasks.Board, tasks.Watch).Keys.Any(key => string.Equals(key, repository, StringComparison.OrdinalIgnoreCase))
        || Following().Any(m => string.Equals($"{m.Link.Owner}/{m.Link.Repo}", repository, StringComparison.OrdinalIgnoreCase));

    // One tick: the repositories first, then the followed merges, all on the board as it stands now.
    void Look()
    {
        // Forget the sightings of pull requests no longer in flight first (Deskbar-reports #146, RepoWatch.Pruned): this
        // runs every minute, even when no repository is polled or the watch is off, so a task that leaves flight loses its
        // entries within the minute (review finding: not behind `enabled`).
        tasks.PruneWatch();
        if (looking || !enabled()) return;
        looking = true;
        lookCall.Disposable = Repositories()
            .Concat(Observable.Defer(Merges))
            .Subscribe(
                _ => { },
                error =>
                {
                    Ended();
                    trace?.Invoke($"repo watch: look threw: {error.Message}");
                },
                Ended);
    }

    // One look per repository with a task in flight. The LOOKS run one after another (Concat waits for each look to
    // finish before it starts the next), but the answers are applied through ObserveOn(scheduler), which only queues them:
    // Concat does not wait for that hop, so the next look may start before the previous answer has been applied. That is
    // harmless, since each answer is applied against whatever TaskService holds when its turn on `scheduler` comes.
    // Review finding (Deskbar task c8e6967d): this comment used to say each answer was applied before the next look began.
    //
    // A Poll that throws for one repository is traced and the tick goes on with the rest (the same review finding): an
    // exception inside the Select would otherwise end the whole observable and skip every repository after it.
    IObservable<Unit> Repositories() =>
        Observable.Defer(() => Repositories(tasks.Board, tasks.Watch));

    // The board and the memory as they stood when the tick began, since the looks run off the thread those live on.
    IObservable<Unit> Repositories(TaskBoard board, RepoWatchState watch) =>
        RepoWatch.InFlight(board, watch).ToObservable()
            .Select(group => Looked(group.Key, () => LookRepository(board, watch, group.Key,
                    // The pull requests a stacked merge waits on ride in the same query (RepoWatch.Stacked.cs).
                    [.. group.Value.Select(x => x.Link).Concat(RepoWatch.CarriersIn(watch, group.Key)).DistinctBy(l => l.Key)]))
                .Select(answer => (Repository: group.Key, Answer: answer)))
            .Concat()
            .ObserveOn(scheduler)
            .Select(x =>
            {
                try
                {
                    x.Answer
                        // A blind spell ends with this look (Deskbar task a009b01f): the sessions told to watch for themselves hear
                        // that the watch is back. Before Poll, so a Poll that throws cannot leave the spell going (review finding).
                        .Tap(() => tasks.Watched(RepoWatch.Recovered(tasks.Watch, tasks.Board, x.Repository)))
                        .Tap(facts => tasks.Watched(RepoWatch.Poll(tasks.Watch, tasks.Board, x.Repository, facts, scheduler.Now)))
                        .Tap(() => failing.Remove(x.Repository))
                        .TapError(error =>
                        {
                            Failed(x.Repository, error);
                            // Looks that keep failing tell the sessions relying on the watch to watch for themselves (task a009b01f).
                            tasks.Watched(RepoWatch.Failed(tasks.Watch, tasks.Board, x.Repository, error, scheduler.Now));
                        });
                }
                catch (Exception e)
                {
                    trace?.Invoke($"repo watch: applying the look at {x.Repository} threw: {e.Message}");
                }
                return Unit.Default;
            });

    // One look at a repository: its pull requests, then, for each that just merged into a branch other than the default one
    // (RepoWatch.NeedTakers, Deskbar-reports #179), the pull requests that take that branch on. When THAT cannot be read the
    // merge is left out of this answer and stays unseen, so the next minute tries again: guessing either way would
    // announce a deploy that is not coming, or hold a task on nothing. The repository's other pull requests are not held up.
    async Task<Result<IReadOnlyList<PullFacts>>> LookRepository(TaskBoard board, RepoWatchState watch, string repository, IReadOnlyList<PullRequestLink> links)
    {
        var answer = await lookRepository(repository, links);
        if (answer.IsFailure) return answer;
        // A saved red main whose commit is out of sight: main may have been green since (RepoWatch.RedMainHistory.cs).
        // When that cannot be read the whole look fails, as one failed batch does, and the next minute asks again: without
        // the history this answer would hand the fix of a main that may be green to some task, or start one for it.
        if (RepoWatch.NeedsHistory(watch, repository, answer.Value))
            answer = (await lookHistory(links[0])).Map(history => RepoWatch.WithHistory(answer.Value, history));
        if (answer.IsFailure) return answer;
        var stacked = RepoWatch.NeedTakers(watch, board, repository, answer.Value).Select(f => f.Link.Key).ToHashSet();
        return stacked.Count == 0
            ? answer
            : Result.Success(await answer.Value.Aggregate(Task.FromResult<IReadOnlyList<PullFacts>>([]), async (soFar, f) =>
            {
                var done = await soFar;
                if (!stacked.Contains(f.Link.Key)) return [.. done, f];
                var takers = await lookTakers(f.Link, f.BaseRef)
                    .TapError(error => trace?.Invoke($"repo watch: could not read what takes {f.BaseRef} on for {f.Link.Key}: {error}"));
                return takers.IsSuccess ? [.. done, f with { Takers = takers.Value.ToValueList() }] : done;
            }));
    }

    // One look per followed merge, on the memory as it stands after the repositories' answers. A merge whose task is no
    // longer open or is Done is dropped first, with no look and no nudge (RepoWatch.Drop). A look that FAILS still runs
    // the three-hour limit (RepoWatch.GiveUp), so a follow whose runs cannot be read does not go on for ever. A merge that
    // throws is traced and the rest still get their look, as for the repositories.
    IObservable<Unit> Merges() =>
        Observable.Defer(() =>
        {
            // So is one waiting on another pull request whose own left the task (`task pr --remove`): its repository may no
            // longer be asked about, and with no limit on the wait nothing else would end it (RepoWatch.Stacked.cs).
            Following().Where(m => !IsLive(m.TaskId) || m.Waiting && !Holds(m)).ToList().ForEach(m => tasks.Followed(RepoWatch.Drop(tasks.Watch, m)));
            // A follow already past its three-hour limit ends BEFORE its look (task 425d78cb review): one taken back from
            // follows.json after Deskbar was off overnight would otherwise wake its session with day-old "finished" news, or
            // record a day-old failure as a fresh red run. RepoWatch.GiveUp changes nothing for a follow inside its limit.
            Following().ToList().ForEach(m => tasks.Followed(RepoWatch.GiveUp(tasks.Watch, m, scheduler.Now)));
            // One waiting on another pull request (RepoWatch.Stacked.cs) has no runs to look at yet.
            return Following().Where(m => !m.Waiting).ToObservable()
                .Select(merge => Looked(merge.Link.Key, () => LookMerge(merge))
                    .Select(answer => (Merge: merge, Answer: answer)))
                .Concat()
                .ObserveOn(scheduler)
                .Select(x =>
                {
                    try
                    {
                        x.Answer
                            // The pages deploy recipes named for this repository before (task 30a1e404), offered in the green nudge;
                            // the board names a red main's owner in a red text (task fdf06e82).
                            .Tap(look => tasks.Followed(RepoWatch.Follow(tasks.Watch, x.Merge, look.Runs, scheduler.Now,
                                DeployRecipes.UsedBefore(tasks.Board, $"{x.Merge.Link.Owner}/{x.Merge.Link.Repo}"), look.Later, tasks.Board,
                                // Merge is enough there (Deskbar#1409): the green nudge says done follows, not the deploy.
                                MergeIsEnough.Covers(tasks.MergeIsEnoughRepos(), x.Merge.Link))))
                            .Tap(() => failing.Remove(x.Merge.Link.Key))
                            .TapError(error =>
                            {
                                Failed(x.Merge.Link.Key, error);
                                tasks.Followed(RepoWatch.GiveUp(tasks.Watch, x.Merge, scheduler.Now));
                            });
                    }
                    catch (Exception e)
                    {
                        trace?.Invoke($"repo watch: applying the look at {x.Merge.Link.Key} threw: {e.Message}");
                    }
                    return Unit.Default;
                });
        });

    IReadOnlyList<FollowedMerge> Following() => tasks.Watch.Following;

    // One look at a followed merge: the runs on its merge commit, then (Deskbar task 08bafb3c) only when a newer merge
    // cancelled some of them (RepoWatch.Superseded), the later runs of each cancelled workflow on the merge's base branch,
    // one workflow after another like every other look here. Later is null when nothing was cancelled, so Follow reads
    // the commit's runs alone. Either lookup failing fails the whole look, and the poll's failure path (trace, the
    // three-hour limit) takes it, as for a failed runs look.
    async Task<Result<MergeLook>> LookMerge(FollowedMerge merge)
    {
        var runs = await lookRuns(merge.Link, merge.MergeCommit);
        if (runs.IsFailure) return Result.Failure<MergeLook>(runs.Error);
        var cancelled = RepoWatch.Superseded(runs.Value).DistinctBy(r => (r.Name, r.Event)).ToArray();
        if (cancelled.Length == 0) return new MergeLook(runs.Value, null);
        var later = await cancelled.Aggregate(
            Task.FromResult(Result.Success<IReadOnlyList<RunFacts>>([])),
            async (soFar, run) => await soFar is { IsSuccess: true } found
                ? (await lookLater(merge.Link, merge.Base, run)).Map(more => (IReadOnlyList<RunFacts>)[.. found.Value, .. more])
                : await soFar);
        return later.Map(found => new MergeLook(runs.Value, found));
    }

    // What one look at a followed merge found: the runs on its commit, and the later runs of the cancelled workflows (null
    // when none was cancelled).
    sealed record MergeLook(IReadOnlyList<RunFacts> Runs, IReadOnlyList<RunFacts>? Later);

    // Whether the task of a followed merge can still be told anything: it is open and not Done.
    bool IsLive(Guid taskId) =>
        tasks.Board.Tasks.Any(t => t.Id == taskId && t is { IsOpen: true } && t.Status != TaskStatus.Done);

    // Whether the task still has the merged pull request as its own.
    bool Holds(FollowedMerge merge) =>
        tasks.Board.Tasks.Any(t => t.Id == merge.TaskId && t.PullRequests.Any(p => p.Key == merge.Link.Key));

    // Starts one gh look off the UI thread. A fault `look` did not turn into a Result would otherwise end the whole tick
    // and leave `looking` set (RunningChangeWatch's header), so it becomes a failed look here.
    IObservable<Result<T>> Looked<T>(string what, Func<Task<Result<T>>> look) =>
        Observable.FromAsync(async () =>
            {
                try { return await look(); }
                catch (Exception e) { return Result.Failure<T>($"{what}: {e.Message}"); }
            })
            .SubscribeOn(background);

    void Failed(string what, string error)
    {
        if (failing.Add(what)) trace?.Invoke($"repo watch: could not look at {what}: {error}");
    }

    // A look ended, well or not. CI news that came during it asks for one more (lookAgain, Heard), through the same
    // throttle as fresh news.
    void Ended()
    {
        looking = false;
        if (!lookAgain) return;
        lookAgain = false;
        early.OnNext(Unit.Default);
    }

    public void Dispose()
    {
        subscriptions.Dispose();
        early.Dispose();
    }
}
