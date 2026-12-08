using System.Collections.Immutable;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// ASKS GITHUB WHERE EACH DONE TASK'S CHANGE STANDS (task 8470d176; the rules are in RunningChanges). Every Poll it reads
// the board for the recorded pull requests of open tasks, Done or not (an open task shows the merged ring too, task
// 1afbd44f), that have no settled answer (RunningChanges.ToLook): those of
// this build's repository, and those of any other that no deploy report covers yet. With none it asks nothing, so a
// machine without such tasks, or without `gh`, runs nothing; it still tells TaskService which build runs, once, so a
// task decided by reports alone shows its hover line. Otherwise it asks GitHub about each, off the UI thread, and back
// on it hands the whole set of answers to TaskService.Arrived, which pulses the views only when something changed.
//
// TWO KINDS OF LOOK. A pull request of this build's repository is asked with the running commit, and the look answers
// whether that commit holds the merge (the pull request over REST, AskedPullRequests.RestJq, then GitHub's compare). One of another repository is asked with
// none (Maybe.None): there is no running commit of that app to compare with, so the look is the pull request alone and says
// only open, merged or closed. Whether it runs is the session's report (TaskItem.Deployed), which arrives on the board.
//
// THE PACE. Most answers are asked once per Deskbar start: a merged or closed pull request is settled for the life of
// the process (PullRequestArrival.Settled), since the running commit cannot change without a restart. Only an open one
// (a session that marked its task Done before the merge) is asked again every Poll. A minute is soon enough for a task
// that just turned Done to get its ring, and a look is one or two gh calls of about a second each (the pull request, then
// GitHub's compare for this build's repository; measured 2026-11-25). The pull requests of one look are asked ONE AFTER ANOTHER, not all at once: Petre's
// board held 13 links on 9 Done tasks on 2026-11-26, and 26 gh processes at once is a burst for nothing. A look still
// out when the next tick comes makes that tick skip, so a slow or hung gh never piles calls up.
//
// A failure (gh missing, signed out, offline, a local commit GitHub has never seen) leaves that pull request unknown,
// and a failed one draws the full tick as before, where one not asked yet draws the Checking ring (RunningChanges'
// header; the failed keys go to TaskService with every answer). A pull request that keeps failing is asked again only
// after FailureBackoff, not every minute: a Debug build from a commit that was never pushed fails every compare for its
// whole life (GitHub answers 404), and retrying each minute would spend gh calls, and GitHub's hourly limit that the
// sessions share, on an answer that cannot come. The trace says why, once per pull request per run of failures.
//
// BUT ONE FAILURE IS NOT "KEEPS FAILING" (task 5edf0e00, 2026-12-06). Petre, with a screenshot of a task page reading
// "Waits for merge" right above its own thread line "Question settled: Deskbar #987 was merged": the chip is drawn from
// this watch's answers (InboxTabs.HasOpenPullRequest), and a failed look keeps the last answer, here "open". The trace
// showed Deskbar #999's look timing out at 20 s once, 38 s after its merge; with the backoff starting at the first
// failure, that one timeout kept the chip on "Waits for merge" for half an hour. So the backoff starts only once
// FailuresBeforeBackoff looks in a row have failed: a timeout or a refused call is tried again at the next Poll, and
// the never-pushed commit still costs only a few calls before it waits.
//
// The same look also asks, once per repository per run, whether the user may merge there (task 4d890f8c, THE
// REPOSITORY'S PERMISSION below), and a pull request just recorded on a task is looked at at once rather than at the next
// Poll.
//
// Threads: `scheduler` is where the board is read and TaskService is told (the UI thread in the app, a TestScheduler in
// the tests), `background` is where `look` is started (the thread pool unless a test says otherwise), as PullRequestWatch
// does it.
public sealed class RunningChangeWatch : IDisposable
{
    /// <summary>How often the board is read for pull requests without a settled answer.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMinutes(1);

    /// <summary>How long a pull request that keeps failing (<see cref="FailuresBeforeBackoff"/>) waits before it is asked again.</summary>
    public static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How many looks in a row must fail before a pull request waits <see cref="FailureBackoff"/>; until then a failed one
    /// is asked again at the next <see cref="Poll"/> (see the header, task 5edf0e00).
    /// </summary>
    public const int FailuresBeforeBackoff = 3;

    readonly TaskService tasks;
    readonly RunningBuild build;
    readonly Func<PullRequestLink, Maybe<string>, Task<Result<PullRequestArrival>>> look;
    readonly IScheduler scheduler;
    readonly IScheduler background;
    readonly Action<string>? trace;
    readonly SerialDisposable lookCall = new();
    readonly CompositeDisposable subscriptions = new();

    // Every answer so far, keyed by PullRequestLink.Key. Answers are kept for the life of the watch: a task that leaves
    // Done and comes back finds its pull requests already known.
    ImmutableDictionary<string, PullRequestArrival> known = ImmutableDictionary<string, PullRequestArrival>.Empty;

    // When each pull request's last look failed, keyed by PullRequestLink.Key. Once FailuresBeforeBackoff looks in a row
    // have failed (failuresInARow), it is not asked again until FailureBackoff has passed. A success takes it out.
    ImmutableDictionary<string, DateTimeOffset> failedAt = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // How many looks in a row failed for each pull request, keyed by PullRequestLink.Key. A success takes it out.
    ImmutableDictionary<string, int> failuresInARow = ImmutableDictionary<string, int>.Empty;

    // Whether a look is out: a tick that comes meanwhile skips.
    bool looking;

    // Whether the last finished look failed for every pull request it asked (task 8db4c78e): the machine cannot ask
    // GitHub, and TaskService keeps unasked ones on the full disc (RunningChanges.Of's `blind`).
    bool blind;

    /// <param name="build">The build this Deskbar runs (RunningBuild.Of).</param>
    /// <param name="look">
    /// What GitHub says about one pull request (GitHubCli.Arrival in the app), given the running commit for a pull request
    /// of this build's repository and none for another's (see the header).
    /// </param>
    /// <param name="canPush">
    /// Whether GitHub gives the user push access to a pull request's repository (GitHubCli.CanPush in the app; task
    /// 4d890f8c, MergePermissions); none asks nothing (see THE REPOSITORY'S PERMISSION).
    /// </param>
    public RunningChangeWatch(TaskService tasks, RunningBuild build, Func<PullRequestLink, Maybe<string>, Task<Result<PullRequestArrival>>> look,
        IScheduler scheduler, IScheduler? background = null, Action<string>? trace = null, Func<PullRequestLink, Task<Result<bool>>>? canPush = null)
    {
        this.tasks = tasks;
        this.build = build;
        this.look = look;
        this.canPush = canPush;
        this.scheduler = scheduler;
        this.background = background ?? TaskPoolScheduler.Default;
        this.trace = trace;
        subscriptions.Add(Observable.Interval(Poll, scheduler).StartWith(scheduler, 0L).Subscribe(_ => Look()));
        // A pull request just recorded on a task (its session's `gh pr create`) is looked at at once, not at the next
        // minute (task 4d890f8c, see THE REPOSITORY'S PERMISSION). Moved to the scheduler, so the links the hook records
        // together are all on the board when the look reads it, and they make one look; the `looking` gate and newOnly
        // stop a second.
        subscriptions.Add(tasks.PullRequestsAdded.ObserveOn(scheduler).Subscribe(_ => Look(newOnly: true)));
        subscriptions.Add(lookCall);
    }

    readonly Func<PullRequestLink, Task<Result<bool>>>? canPush;

    // When each repository's last permission look failed, and how many failed in a row, keyed by
    // PullRequestLink.Repository: the same backoff as the pull requests' (FailuresBeforeBackoff, FailureBackoff), kept apart
    // so a repository's failure never counts as a pull request's (TaskService's unreachable keys, `blind`).
    ImmutableDictionary<string, DateTimeOffset> permissionFailedAt = ImmutableDictionary<string, DateTimeOffset>.Empty;
    ImmutableDictionary<string, int> permissionFailuresInARow = ImmutableDictionary<string, int>.Empty;

    // THE REPOSITORY'S PERMISSION (task 4d890f8c; the rules are in MergePermissions). Whether the user may merge in a
    // repository is asked here, in the look that already runs for the pull requests of open tasks, so it needs no timer of
    // its own: one `gh api repos/o/r --jq .permissions` per repository whose permission TaskService does not know yet, for
    // the repositories of this look's pull requests, after them in the same one-after-another chain. Once known it is never
    // asked again in this run, so it costs one call per repository per Deskbar start. A failed one is asked again at the
    // next Poll, and after FailuresBeforeBackoff in a row only every FailureBackoff, as a pull request is.
    //
    // AT ONCE WHEN A PULL REQUEST IS RECORDED (newOnly). A session typically opens its pull request and asks a few seconds
    // later; seen in the report that started this, "Wait for the owner to merge [#18]" came right after `gh pr create`. If
    // the facts waited for the next minute, `task ask` would not know them yet, and the question would be raised, chime and
    // blink, then taken back half a minute later. So a newly recorded pull request starts a look straight away, when no
    // look is out and it has not been asked yet: its state and its repository's permission land a second or two later.
    // A look already out when it is recorded leaves it to the next Poll, as before.
    void Look(bool newOnly = false)
    {
        if (looking) return;
        var now = scheduler.Now;
        var toLook = RunningChanges.ToLook(tasks.Board, build, known);
        if (newOnly && !toLook.Any(l => !known.ContainsKey(l.Key) && !failedAt.ContainsKey(l.Key))) return;
        var links = toLook
            .Where(l => !BackingOff(l, now))
            .ToArray();
        var repositories = canPush is null
            ? []
            : MergePermissions.ToAsk(toLook, tasks.CanMerge).Where(r => !PermissionBackingOff(r, now)).ToArray();
        // The pull requests already failing before this look: the trace names only the ones that start failing in it.
        var wasFailing = failedAt.Keys.ToImmutableHashSet();
        // The views learn which build runs before anything is asked (a no-op once they know), so a Done task whose pull
        // requests are still to be asked draws the Checking ring now, not the full disc until the answers land (task
        // 8db4c78e, RunningChanges' header). A task decided by deploy reports alone needs no look, and this gives it its
        // hover line too.
        tasks.Arrived(build, known, failedAt.Keys, blind);
        if (links.Length == 0 && repositories.Length == 0) return;
        looking = true;
        // ONE AFTER ANOTHER (see the header), and each answer handed over AS IT LANDS (task 8db4c78e): at a start the list
        // can be a dozen pull requests at a second or two each, and a task must not wait in Checking for the others.
        // A fault `look` did not turn into a Result would otherwise escape on the dispatcher and leave `looking` set, so
        // nothing would ever be looked at again (as in PullRequestWatch).
        // The repositories' permissions come last in the same chain (task 4d890f8c), each answer handed over as it lands.
        var failures = new List<(PullRequestLink Link, Result<PullRequestArrival> Arrival)>();
        var wasFailingPermission = permissionFailedAt.Keys.ToImmutableHashSet();
        lookCall.Disposable = links.ToObservable()
            .Select(link => Observable.FromAsync(() => look(link, CommitFor(link)))
                .Select(arrival => (Action)(() =>
                {
                    if (arrival.IsFailure) failures.Add((link, arrival));
                    Heard((link, arrival));
                })))
            .Concat(repositories.ToObservable()
                .Select(repository => Observable.FromAsync(() => canPush!(repository))
                    .Select(push => (Action)(() => Permitted(repository, push, wasFailingPermission)))))
            .Concat()
            .SubscribeOn(background)
            .ObserveOn(scheduler)
            .Subscribe(
                answer => answer(),
                error =>
                {
                    looking = false;
                    trace?.Invoke($"running changes: look threw: {error.Message}");
                },
                () =>
                {
                    looking = false;
                    Traced(failures, wasFailing);
                    // Every pull request asked failed: this machine cannot ask GitHub (gh missing, signed out, offline),
                    // so a task that turns Done keeps the full disc rather than a ring until its own look fails too
                    // (RunningChanges' header). The next look with any answer clears it. A look that asked only for
                    // permissions (task 4d890f8c) says nothing about the pull requests, so it leaves `blind` as it was.
                    if (links.Length > 0) blind = failures.Count == links.Length;
                    tasks.Arrived(build, known, failedAt.Keys, blind);
                });
    }

    // One repository's permission answer (task 4d890f8c): a success goes to TaskService (CanMerge) and clears the failure;
    // a failure counts for the backoff, and is traced once per run of failures.
    void Permitted(PullRequestLink repository, Result<bool> push, ImmutableHashSet<string> wasFailing)
    {
        var key = repository.Repository;
        if (push.IsSuccess)
        {
            tasks.Permitted(repository, push.Value);
            permissionFailedAt = permissionFailedAt.Remove(key);
            permissionFailuresInARow = permissionFailuresInARow.Remove(key);
            return;
        }
        permissionFailedAt = permissionFailedAt.SetItem(key, scheduler.Now);
        permissionFailuresInARow = permissionFailuresInARow.SetItem(key, permissionFailuresInARow.GetValueOrDefault(key) + 1);
        if (!wasFailing.Contains(key)) trace?.Invoke($"running changes: could not ask the permissions of {key} ({push.Error})");
    }

    // Whether a repository's permission waits out the backoff, as BackingOff does for a pull request.
    bool PermissionBackingOff(PullRequestLink repository, DateTimeOffset now) =>
        permissionFailedAt.TryGetValue(repository.Repository, out var at)
        && permissionFailuresInARow.GetValueOrDefault(repository.Repository) >= FailuresBeforeBackoff
        && now - at < FailureBackoff;

    // The running commit for a pull request of this build's repository; none for another's, whose look reads its state alone.
    Maybe<string> CommitFor(PullRequestLink link) => build.Builds(link) ? build.Commit : Maybe<string>.None;

    // One answer: a failure is noted for the backoff (and keeps its task on the full disc, RunningChanges' header), a
    // success is known and clears the failure, and the views get the whole set.
    void Heard((PullRequestLink Link, Result<PullRequestArrival> Arrival) answer)
    {
        var key = answer.Link.Key;
        failedAt = answer.Arrival.IsFailure ? failedAt.SetItem(key, scheduler.Now) : failedAt.Remove(key);
        failuresInARow = answer.Arrival.IsFailure ? failuresInARow.SetItem(key, failuresInARow.GetValueOrDefault(key) + 1) : failuresInARow.Remove(key);
        if (answer.Arrival.IsSuccess) known = known.SetItem(key, answer.Arrival.Value);
        tasks.Arrived(build, known, failedAt.Keys, blind);
    }

    // Whether a pull request waits out the backoff: it failed FailuresBeforeBackoff looks in a row, the last of them less
    // than FailureBackoff ago. One or two failures in a row are asked again at the next Poll (the header, task 5edf0e00).
    bool BackingOff(PullRequestLink link, DateTimeOffset now) =>
        failedAt.TryGetValue(link.Key, out var at)
        && failuresInARow.GetValueOrDefault(link.Key) >= FailuresBeforeBackoff
        && now - at < FailureBackoff;

    // The trace line for a look's failures, naming only the pull requests that were not failing before it, so each one's
    // run of failures is traced once. Before task 5edf0e00 one flag stood for the whole watch: while any pull request kept
    // failing, a newly failing one was never traced, and Deskbar #987's stuck "open" left no line to find.
    void Traced(IReadOnlyList<(PullRequestLink Link, Result<PullRequestArrival> Arrival)> failures, ImmutableHashSet<string> wasFailing)
    {
        var fresh = failures.Where(f => !wasFailing.Contains(f.Link.Key)).ToArray();
        if (fresh.Length > 0)
            trace?.Invoke($"running changes: could not look at {string.Join(", ", fresh.Select(f => $"{f.Link.Key} ({f.Arrival.Error})"))}");
    }

    public void Dispose() => subscriptions.Dispose();
}
