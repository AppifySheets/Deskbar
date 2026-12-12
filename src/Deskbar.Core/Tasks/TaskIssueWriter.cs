using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// What Deskbar last wrote to a task's own GitHub issue (TaskItem.BriefingSync): the hash of the title and body it sent
/// (TaskIssueBody.Hash over both, so a rename and a body change are each seen), the title (what the rename rule compares),
/// whether the task was finished (Done or Closed) as far as the issue's open or closed state goes, and when the last
/// title or body write landed (what the ten-minute gap counts from).
/// </summary>
public sealed record BriefingSync(string Hash, string Title, bool Finished, DateTimeOffset At);

/// <summary>
/// The gh calls TaskIssueWriter makes, one delegate each (GitHubCli's in the app, a fake in the tests): the signed-in
/// login, the organisations where it is an admin, a repository's visibility, the creation of a public repository's private
/// companion (answering the grants that failed), and the issue's creation, edit and open or closed state.
/// </summary>
public sealed record TaskIssuePorts(
    Func<Task<Result<string>>> Login,
    Func<Task<Result<IReadOnlySet<string>>>> AdminOrgs,
    Func<string, Task<Result<RepoKind>>> Visibility,
    Func<string, string, Task<Result<IReadOnlyList<string>>>> CreateCompanion,
    Func<string, string, string, Task<Result<IssueLink>>> Create,
    Func<IssueLink, string, string, Task<Result>> Edit,
    Func<IssueLink, bool, bool, Task<Result>> SetState);

// THE TASK ISSUE'S WRITER (spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "Which repository, and when the
// issue is opened", "Keeping it current"). Every task in a switched-on GitHub repository gets its own issue, a briefing
// that Deskbar keeps: this class opens it, rewrites its title and body when the task changes, and closes or reopens it
// when the task finishes or comes back. The rules of WHICH repository are TaskIssueRepos'; the body is TaskIssueBody's;
// this class only decides WHEN to ask GitHub, and records what it wrote on the task (TaskService.BriefingWritten), so a
// restart does not write an unchanged task again.
//
// ONE TICK A MINUTE, skipped while the last is still out, while sessions do not keep their tasks (`enabled`), and while gh
// cannot tell the login. The login and the admin organisations are asked once per run (a failure is asked again next
// tick, never cached); "mine" is an owner equal to the login or one of those organisations, case ignored. Visibility is
// asked once per repository per run and only for a repository that could be on (its switch says on, or it has none and
// its owner is mine), so a client's repositories never cost a call; a good answer is kept for the writer's lifetime, a
// failure asked again next tick. Then, in this order:
//   1. FINISHED CHANGED: a task whose Done-or-Closed differs from its BriefingSync.Finished gets its issue closed
//      (completed for Done, not planned for Closed) or reopened. Only a change of the TASK acts: an issue someone reopens
//      on GitHub while the task stays done is left open.
//   2. EDITS: a rename goes out at once; any other change of the rendered body waits until EditGap has passed since the
//      last write. Oldest write first, so a task held by the budget goes first next time.
//   3. ONE CREATION: the oldest-created open task that wants an issue (TaskIssueRepos.Wants). For a public repository the
//      issue goes to its private "-tasks" companion, created when missing; a failed creation is remembered for the run
//      (not retried until Deskbar starts again) and says so once on the task. One a tick, so a backfill of the open tasks
//      goes out one issue a minute and stays clear of GitHub's limits on content creation.
// EVERY WRITE (create, edit, state, companion) counts against HourlyWrites over the last hour, kept in memory (a restart
// resets it); a write it holds waits for a later tick. The spec's reason: GitHub's secondary limit counts edits too.
//
// AN EXISTING ISSUE is kept from its own link, not from the task's current sessions: the code repository is the link's
// owner/repo, or, when the link's repository ends in "-tasks" and the repository without that suffix is public, that
// one (the issue then lives in the companion). It is edited and closed only while that code repository is on and not
// Missing. Switching a repository off stops edits; nothing is ever deleted.
//
// FAILURES: a failed write is retried when the task next changes (its hash or its finished state), not on every tick, as
// the spec says; a restart forgets that. A task gets at most one line per run for failed writes, through TaskService.Note,
// plus one for a companion that could not be made and one naming grants that failed. gh missing or signed out writes no
// line at all: the tick ends at the login.
//
// Threads: `scheduler` is where the board is read, the writer's memory kept and TaskService told (the UI thread in the
// app, a TestScheduler in the tests); `background` is where the gh calls are started (the thread pool unless a test says
// otherwise), as IssueWatchPoll does.
public sealed class TaskIssueWriter : IDisposable
{
    /// <summary>How often the board is compared with what was written.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    /// <summary>The least time between two body writes of one task; a rename, a close and a reopen do not wait for it.</summary>
    public static readonly TimeSpan EditGap = TimeSpan.FromMinutes(10);

    /// <summary>The most gh writes in any hour, for the whole board.</summary>
    public const int HourlyWrites = 60;

    static readonly TimeSpan Window = TimeSpan.FromHours(1);

    // Room for the minute's timer and the gh call: a write is stamped when its answer lands, a moment after its tick began,
    // so the tick ten minutes on (or sixty, for the budget) would otherwise fall just short and the gap would become eleven.
    static readonly TimeSpan Drift = TimeSpan.FromSeconds(5);

    const string CompanionSuffix = "-tasks";

    // What a task with an issue but no BriefingSync is taken to have on GitHub: nothing written yet, and open (an issue is
    // opened open). The title "" makes the first look edit it at once.
    static readonly BriefingSync Unwritten = new("", "", false, DateTimeOffset.UnixEpoch);

    readonly TaskService tasks;
    readonly TaskIssuePorts gh;
    readonly Func<string, Maybe<string>> originOf;
    readonly Func<IssueRepoSwitches> switches;
    readonly IScheduler scheduler;
    readonly IScheduler background;
    readonly Action<string>? trace;
    readonly Func<bool> enabled;
    readonly SerialDisposable tickCall = new();
    readonly CompositeDisposable subscriptions = new();

    bool busy;
    Maybe<string> login = Maybe<string>.None;
    Maybe<IReadOnlySet<string>> admins = Maybe<IReadOnlySet<string>>.None;
    // Lower-case "owner/repo" to what GitHub said it is: good answers only, kept for the run.
    readonly Dictionary<string, RepoKind> kinds = [];
    // Companions ("owner/repo-tasks") that could not be made, or turned out public, with why: not tried again this run.
    readonly Dictionary<string, string> failedCompanions = [];
    // Per task, the state (hash and finished) its last write failed on: that write waits until the task changes.
    readonly Dictionary<Guid, string> failedWrites = [];
    // The lines already written this run, "task id:kind", so each kind of failure is said once per task per run.
    readonly HashSet<string> told = [];
    // When each write of the last hour was started, oldest first.
    readonly Queue<DateTimeOffset> writes = new();
    // Each session folder's origin, read once per tick (GitOrigin.OfFolder reads .git/config on the UI thread) and
    // forgotten at the next, so a folder that becomes a checkout, or changes its remote, counts from the next tick.
    readonly Dictionary<string, Maybe<string>> origins = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="gh">The gh calls (GitHubCli's in the app).</param>
    /// <param name="originOf">A session folder's GitHub "owner/repo", or none (GitOrigin.OfFolder).</param>
    /// <param name="switches">The user's switches, read fresh every tick (AppState.TaskIssueSwitches).</param>
    /// <param name="enabled">Whether sessions keep their tasks at all (AppState.ClaudeTasksInEffect): a tick asks nothing while it is false.</param>
    public TaskIssueWriter(TaskService tasks, TaskIssuePorts gh, Func<string, Maybe<string>> originOf, Func<IssueRepoSwitches> switches,
        IScheduler scheduler, IScheduler? background = null, Action<string>? trace = null, Func<bool>? enabled = null)
    {
        this.tasks = tasks;
        this.gh = gh;
        this.originOf = originOf;
        this.switches = switches;
        this.scheduler = scheduler;
        this.background = background ?? TaskPoolScheduler.Default;
        this.trace = trace;
        this.enabled = enabled ?? (() => true);
        subscriptions.Add(Observable.Interval(Every, scheduler).StartWith(scheduler, 0L).Subscribe(_ => Tick()));
        subscriptions.Add(tickCall);
    }

    // A task's issue as this tick sees it: where it is, the code repository it belongs to, and what would be written now.
    sealed record Kept(TaskItem Task, IssueLink Link, BriefingSync Stored, string Title, string Body, string Hash, bool Finished);

    // The task that gets an issue this tick: its code repository, where the issue goes, and what it says.
    sealed record Opening(TaskItem Task, string Repo, RepoKind Kind, string Target, string Title, string Body, string Hash);

    void Tick()
    {
        if (busy || !enabled()) return;
        busy = true;
        origins.Clear();
        tickCall.Disposable = Learn("the GitHub login", login, gh.Login, who => login = who)
            .SelectMany(known => known
                ? Learn("the admin organisations", admins, gh.AdminOrgs, orgs => admins = Maybe.From(orgs))
                : Observable.Return(false))
            .SelectMany(known => known
                ? Observable.Defer(LearnKinds).SelectMany(_ => Observable.Defer(Writes))
                : Observable.Return(Unit.Default))
            .Subscribe(
                _ => { },
                error =>
                {
                    busy = false;
                    trace?.Invoke($"task issues: tick threw: {error.Message}");
                },
                () => busy = false);
    }

    // Asks for something only while it is not known; a failure leaves it unknown for the next tick. True once known.
    IObservable<bool> Learn<T>(string what, Maybe<T> known, Func<Task<Result<T>>> call, Action<T> keep) =>
        known.HasValue
            ? Observable.Return(true)
            : Called(what, call)
                .ObserveOn(scheduler)
                .Select(answer => answer
                    .Tap(keep)
                    .TapError(error => trace?.Invoke($"task issues: cannot tell {what}: {error}"))
                    .IsSuccess);

    Maybe<string> OriginOf(string folder) =>
        origins.TryGetValue(folder, out var known) ? known : origins[folder] = originOf(folder);

    bool Mine(string owner) =>
        login.HasValue && string.Equals(owner, login.Value, StringComparison.OrdinalIgnoreCase)
        || admins.HasValue && admins.Value.Contains(owner.ToLowerInvariant());

    // WHAT MANAGE SHOWS (spec "Which repository, and when the issue is opened", the switches). Read-only views of what this
    // run has already learned from gh; they never call gh, so Manage can ask on the UI thread at any moment. None means
    // "not known yet": the login, the admin organisations or the repository's visibility has not been learned (a repository
    // is asked about only while it could be on, so one switched off by hand may stay unknown for good).

    /// <summary>What GitHub said the repository ("owner/repo", any case) is, once asked; none until then.</summary>
    public Maybe<RepoKind> KnownKind(string repo) =>
        kinds.TryGetValue(repo.ToLowerInvariant(), out var kind) ? kind : Maybe<RepoKind>.None;

    /// <summary>
    /// Whether the repository is on as the writer would treat it now: Missing is off whatever the switches say, an explicit
    /// switch of the repository or its owner is the user's word (no facts needed), and otherwise the default, which needs
    /// the visibility and whether the owner is mine. None while that is not known.
    /// </summary>
    public Maybe<bool> EffectiveOn(string repo)
    {
        var key = repo.ToLowerInvariant();
        var now = switches();
        var owner = key.Split('/')[0];
        var explicitSwitch = now.Repos.ContainsKey(key) || now.Owners.ContainsKey(owner);
        return kinds.TryGetValue(key, out var kind)
            ? kind != RepoKind.Missing && TaskIssueRepos.IsOn(key, kind, now, Mine)
            : explicitSwitch ? TaskIssueRepos.IsOn(key, RepoKind.Private, now, Mine) : Maybe<bool>.None;
    }

    /// <summary>
    /// Whether an owner is on by itself: its switch, else (once the login and the admin organisations are known) whether it
    /// is mine, which switches its private repositories on by default. None while that is not known.
    /// </summary>
    public Maybe<bool> OwnerOn(string owner) =>
        switches().Owners.TryGetValue(owner.ToLowerInvariant(), out var on) ? on
        : login.HasValue && admins.HasValue ? Mine(owner)
        : Maybe<bool>.None;

    /// <summary>
    /// The repositories the open tasks work in, lower case and distinct (TaskIssueRepos.RepoOf over each open task's
    /// sessions). Reads session folders' git config, so it is for the UI thread, called when Manage draws.
    /// </summary>
    public IReadOnlyList<string> OpenTaskRepos() =>
        tasks.Board.Tasks
            .Where(t => t.Status is not (TaskStatus.Done or TaskStatus.Closed))
            .Select(t => TaskIssueRepos.RepoOf(t, CachedOriginOf))
            .Where(r => r.HasValue)
            .Select(r => r.Value)
            .Distinct()
            .Order()
            .ToArray();

    // Manage redraws on every state change, so the git config of each session folder is read once and a FOUND origin is
    // kept for the run (UI thread only). A folder with no origin is never kept: it may become a checkout later (the
    // project's rule of never caching a failure that can succeed).
    readonly Dictionary<string, string> foundOrigins = new(StringComparer.OrdinalIgnoreCase);

    Maybe<string> CachedOriginOf(string folder) =>
        foundOrigins.TryGetValue(folder, out var known)
            ? known
            : originOf(folder).Tap(origin => foundOrigins[folder] = origin);

    // Whether a repository could be on whatever GitHub says it is: TaskIssueRepos.IsOn with the kind that defaults on.
    bool CouldBeOn(string repo, IssueRepoSwitches now) => TaskIssueRepos.IsOn(repo, RepoKind.Private, now, Mine);

    // Whether a repository is on, as far as this run knows it: asked, not Missing, and IsOn. Unknown counts as off.
    bool IsOn(string repo, IssueRepoSwitches now) =>
        kinds.TryGetValue(repo, out var kind) && kind != RepoKind.Missing && TaskIssueRepos.IsOn(repo, kind, now, Mine);

    static IssueLink? BriefingLink(TaskItem task) => task.Issues.FirstOrDefault(i => i.Side == IssueSide.Briefing)?.Link;

    static string RepoKey(IssueLink link) => $"{link.Owner}/{link.Repo}".ToLowerInvariant();

    // The repository without its "-tasks" suffix, when the link's repository has one: a candidate for the code repository.
    static Maybe<string> Stripped(string repo) =>
        repo.EndsWith(CompanionSuffix, StringComparison.Ordinal) && repo.Length > CompanionSuffix.Length && !repo.EndsWith("/" + CompanionSuffix, StringComparison.Ordinal)
            ? repo[..^CompanionSuffix.Length]
            : Maybe<string>.None;

    // The code repository an existing issue belongs to, read from its own link (see the top): none while this run does
    // not know enough to say.
    Maybe<string> CodeRepoOf(IssueLink link)
    {
        var repo = RepoKey(link);
        if (Stripped(repo).TryGetValue(out var stripped))
        {
            if (!kinds.TryGetValue(stripped, out var strippedKind)) return Maybe<string>.None;
            if (strippedKind == RepoKind.Public) return stripped;
        }
        return kinds.ContainsKey(repo) ? repo : Maybe<string>.None;
    }

    // Every repository this tick may need the visibility of and does not know yet, asked one after another. A wanting
    // task's code repository and an issue's own repository are asked only when they could be on; the suffix-less
    // candidate of a "-tasks" issue is asked when either could be, since only its answer tells which one is the code
    // repository.
    IObservable<Unit> LearnKinds()
    {
        var now = switches();
        var wanted = tasks.Board.Tasks
            .Where(TaskIssueRepos.Wants)
            .Select(t => TaskIssueRepos.RepoOf(t, OriginOf))
            .Where(r => r.HasValue && CouldBeOn(r.Value, now))
            .Select(r => r.Value);
        var kept = tasks.Board.Tasks
            .Select(BriefingLink)
            .OfType<IssueLink>()
            .Select(RepoKey)
            .SelectMany(repo => AskedFor(repo, now));
        var unknown = wanted.Concat(kept).Distinct().Where(r => !kinds.ContainsKey(r)).ToArray();
        return unknown.ToObservable()
            .Select(repo => Called($"the visibility of {repo}", () => gh.Visibility(repo))
                .ObserveOn(scheduler)
                .Do(answer => answer
                    .Tap(kind => kinds[repo] = kind)
                    .TapError(error => trace?.Invoke($"task issues: cannot tell what {repo} is: {error}"))))
            .Concat()
            .ToList()
            .Select(_ => Unit.Default);
    }

    // The repositories an existing issue's repository needs the visibility of (see LearnKinds).
    IReadOnlyList<string> AskedFor(string repo, IssueRepoSwitches now)
    {
        var own = CouldBeOn(repo, now);
        var candidate = Stripped(repo).Where(stripped => own || CouldBeOn(stripped, now));
        return [.. candidate.HasValue ? new[] { candidate.Value } : [], .. own ? new[] { repo } : []];
    }

    // This tick's writes, decided now on `scheduler` from the board as it stands, then made one after another.
    IObservable<Unit> Writes()
    {
        var now = switches();
        var board = tasks.Board;
        var briefings = board.Tasks
            .Select(t => (Task: t, Link: BriefingLink(t)))
            .Where(x => x.Link is not null)
            .ToDictionary(x => x.Task.Id, x => x.Link!);
        var context = (Maybe<string> codeRepo) => new BodyContext(login.Value, codeRepo,
            id => briefings.TryGetValue(id, out var link) ? link : Maybe<IssueLink>.None);

        var kept = board.Tasks
            .Select(t => (Task: t, Link: BriefingLink(t)))
            .Where(x => x.Link is not null)
            .Select(x => (x.Task, Link: x.Link!, Code: CodeRepoOf(x.Link!)))
            .Where(x => x.Code.HasValue && IsOn(x.Code.Value, now))
            .Select(x => Rendered(x.Task, x.Link, board, context(x.Code.Value == RepoKey(x.Link) ? Maybe<string>.None : x.Code.Value)))
            .Where(k => !Failed(k.Task.Id, Key(k.Hash, k.Finished)))
            .ToArray();

        var states = kept
            .Where(k => k.Finished != k.Stored.Finished)
            .OrderBy(k => k.Task.Created)
            .Select(SetState);
        var edits = kept
            .Where(k => k.Title != k.Stored.Title || (k.Hash != k.Stored.Hash && scheduler.Now - k.Stored.At >= EditGap - Drift))
            .OrderBy(k => k.Stored.At)
            .ThenBy(k => k.Task.Created)
            .Select(Edit);
        var opening = NextOpening(board, now, context);

        return states.Concat(edits)
            .Concat(opening.HasValue ? [Open(opening.Value)] : [])
            .ToArray()
            .ToObservable()
            .Concat()
            .ToList()
            .Select(_ => Unit.Default);
    }

    Kept Rendered(TaskItem task, IssueLink link, TaskBoard board, BodyContext context)
    {
        var body = TaskIssueBody.Render(task, board, context);
        return new Kept(task, link, task.BriefingSync.GetValueOrDefault(Unwritten), task.Title, body, HashOf(task.Title, body), Finished(task));
    }

    static bool Finished(TaskItem task) => task.Status is TaskStatus.Done or TaskStatus.Closed;

    // The title and the body together, so the stored hash tells a rename from nothing and a body change from nothing.
    static string HashOf(string title, string body) => TaskIssueBody.Hash(title + "\n" + body);

    static string Key(string hash, bool finished) => $"{hash}|{finished}";

    bool Failed(Guid id, string key) => failedWrites.TryGetValue(id, out var failed) && failed == key;

    // The oldest-created open task that wants an issue and can have one now. A task whose public repository's companion
    // failed this run is passed over; it is told why once, here, without any call to GitHub.
    Maybe<Opening> NextOpening(TaskBoard board, IssueRepoSwitches now, Func<Maybe<string>, BodyContext> context) =>
        board.Tasks
            .Where(TaskIssueRepos.Wants)
            .OrderBy(t => t.Created)
            .Select(t => (Task: t, Repo: TaskIssueRepos.RepoOf(t, OriginOf)))
            .Where(x => x.Repo.HasValue && IsOn(x.Repo.Value, now))
            .Select(x => (x.Task, Repo: x.Repo.Value, Kind: kinds[x.Repo.Value]))
            .Select(x => (x.Task, x.Repo, x.Kind, Target: TaskIssueRepos.Target(x.Repo, x.Kind)))
            .Where(x => !failedCompanions.TryGetValue(x.Target, out var why) || PassedOver(x.Task.Id, why))
            .Select(x =>
            {
                var body = TaskIssueBody.Render(x.Task, board, context(x.Kind == RepoKind.Public ? x.Repo : Maybe<string>.None));
                return new Opening(x.Task, x.Repo, x.Kind, x.Target, x.Task.Title, body, HashOf(x.Task.Title, body));
            })
            .Where(o => !Failed(o.Task.Id, Key(o.Hash, false)))
            .Select(o => Maybe.From(o))
            .FirstOrDefault(Maybe<Opening>.None);

    // Tells a task once that its companion could not be made; always false, so the task is passed over.
    bool PassedOver(Guid id, string why)
    {
        Line(id, "companion", why);
        return false;
    }

    // 1. Close (completed for Done, not planned for Closed) or reopen; the record then carries the new finished state.
    IObservable<Unit> SetState(Kept k) =>
        Write($"the state of {k.Link.Key}", () => Valueless(gh.SetState(k.Link, k.Finished, k.Task.Status == TaskStatus.Done)), answer => answer
            .Tap(() => Wrote(k.Task.Id, sync => sync with { Finished = k.Finished }))
            .Tap(() => trace?.Invoke($"task issues: {(k.Finished ? "closed" : "reopened")} {k.Link.Key}"))
            .TapError(error => Refused(k.Task.Id, Key(k.Hash, k.Finished),
                $"Could not {(k.Finished ? "close" : "reopen")} the GitHub issue [{k.Link.Label}]({k.Link.Url}): {FirstLine(error)}")));

    // 2. The title and body as they render now; the record then carries their hash, the title and this moment.
    IObservable<Unit> Edit(Kept k) =>
        Write($"an edit of {k.Link.Key}", () => Valueless(gh.Edit(k.Link, k.Title, k.Body)), answer => answer
            .Tap(() => Wrote(k.Task.Id, sync => sync with { Hash = k.Hash, Title = k.Title, At = scheduler.Now }))
            .Tap(() => trace?.Invoke($"task issues: edited {k.Link.Key}"))
            .TapError(error => Refused(k.Task.Id, Key(k.Hash, k.Finished),
                $"Could not update the GitHub issue [{k.Link.Label}]({k.Link.Url}): {FirstLine(error)}")));

    // 3. The companion first when the repository is public, then the issue.
    IObservable<Unit> Open(Opening o) =>
        (o.Kind == RepoKind.Public ? Companion(o) : Observable.Return(true))
            .SelectMany(ready => ready ? Create(o) : Observable.Return(Unit.Default));

    IObservable<Unit> Create(Opening o) =>
        Write($"the issue of task {o.Task.Id:N} in {o.Target}", () => gh.Create(o.Target, o.Title, o.Body), answer => answer
            .Tap(link =>
            {
                tasks.AddIssue(o.Task.Id, link, IssueSide.Briefing);
                tasks.BriefingWritten(o.Task.Id, new BriefingSync(o.Hash, o.Title, false, scheduler.Now));
                failedWrites.Remove(o.Task.Id);
                trace?.Invoke($"task issues: opened {link.Key} for task {o.Task.Id:N}");
            })
            .TapError(error => Refused(o.Task.Id, Key(o.Hash, false), $"No GitHub issue: could not open it in {o.Target}: {FirstLine(error)}")));

    // Whether the companion of a public repository is there to write to: known private, or created now. Its visibility is
    // asked when unknown (a failure is asked again next tick); missing, it is created (one write); public, or a creation
    // that fails, is remembered for the run and told on the task.
    IObservable<bool> Companion(Opening o) =>
        (kinds.TryGetValue(o.Target, out var known)
            ? Observable.Return(Maybe.From(known))
            : Called($"the visibility of {o.Target}", () => gh.Visibility(o.Target))
                .ObserveOn(scheduler)
                .Select(answer => answer
                    .Tap(kind => kinds[o.Target] = kind)
                    .TapError(error => trace?.Invoke($"task issues: cannot tell what {o.Target} is: {error}"))
                    .Map(kind => Maybe.From(kind))
                    .GetValueOrDefault(Maybe<RepoKind>.None)))
        .SelectMany(kind => !kind.HasValue
            ? Observable.Return(false)
            : kind.Value switch
            {
                RepoKind.Private => Observable.Return(true),
                RepoKind.Public => Observable.Return(CompanionFailed(o, $"No GitHub issue: {o.Target} is public, so the task's issue is not written there.")),
                _ => MakeCompanion(o),
            });

    IObservable<bool> MakeCompanion(Opening o)
    {
        var made = false;
        return Write($"the creation of {o.Target}", () => gh.CreateCompanion(o.Target, o.Repo), answer => answer
                .Tap(failedGrants =>
                {
                    made = true;
                    kinds[o.Target] = RepoKind.Private;
                    trace?.Invoke($"task issues: created {o.Target}");
                    if (failedGrants.Count > 0)
                        Line(o.Task.Id, "grants", $"Created {o.Target} for the task's issue, but could not give read access to: {string.Join(", ", failedGrants.Select(FirstLine))}");
                })
                .TapError(error => CompanionFailed(o, $"No GitHub issue: could not create {o.Target}: {FirstLine(error)}")))
            .Select(_ => made);
    }

    // Remembers a companion that cannot be written to for the run and tells the task; false, so nothing is opened.
    bool CompanionFailed(Opening o, string why)
    {
        failedCompanions[o.Target] = why;
        Line(o.Task.Id, "companion", why);
        trace?.Invoke($"task issues: {why}");
        return false;
    }

    // One write: counted against the hour's budget when it starts (a held one does nothing and waits for a later tick),
    // started off the UI thread, and its answer applied on `scheduler`. Applying never ends the tick: a throw is traced.
    IObservable<Unit> Write<T>(string what, Func<Task<Result<T>>> call, Action<Result<T>> landed) =>
        Observable.Defer(() => Spend()
            ? Called(what, call)
                .ObserveOn(scheduler)
                .Select(answer =>
                {
                    try { landed(answer); }
                    catch (Exception e) { trace?.Invoke($"task issues: applying {what} threw: {e.Message}"); }
                    return Unit.Default;
                })
            : Observable.Return(Unit.Default).Do(_ => trace?.Invoke($"task issues: {what} waits: {HourlyWrites} writes in the last hour")));

    // Takes one write from the last hour's budget, or says there is none left.
    bool Spend()
    {
        var at = scheduler.Now;
        while (writes.Count > 0 && writes.Peek() <= at - Window + Drift) writes.Dequeue();
        if (writes.Count >= HourlyWrites) return false;
        writes.Enqueue(at);
        return true;
    }

    // Stores the task's record with one change, starting from what is stored now (an earlier write of this tick included).
    void Wrote(Guid id, Func<BriefingSync, BriefingSync> change)
    {
        var stored = tasks.Board.Tasks.FirstOrDefault(t => t.Id == id)?.BriefingSync.GetValueOrDefault(Unwritten) ?? Unwritten;
        tasks.BriefingWritten(id, change(stored));
        failedWrites.Remove(id);
    }

    // A write GitHub refused: it waits until the task changes, and the task hears about it once this run.
    void Refused(Guid id, string key, string line)
    {
        failedWrites[id] = key;
        Line(id, "write", line);
        trace?.Invoke($"task issues: task {id:N}: {line}");
    }

    void Line(Guid id, string kind, string text)
    {
        if (told.Add($"{id:N}:{kind}")) tasks.Note(id, text);
    }

    static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? text.Trim();

    // Starts one gh call off the UI thread, as IssueWatchPoll's Looked does: a fault the call did not turn into a Result
    // becomes a failed one here, so it never ends the tick with `busy` left set.
    IObservable<Result<T>> Called<T>(string what, Func<Task<Result<T>>> call) =>
        Observable.FromAsync(async () =>
            {
                try { return await call(); }
                catch (Exception e) { return Result.Failure<T>($"{what}: {e.Message}"); }
            })
            .SubscribeOn(background);

    // A gh call that answers a bare Result, as one that answers a value, so every write goes through one Write.
    static async Task<Result<Unit>> Valueless(Task<Result> call) => (await call).Map(() => Unit.Default);

    public void Dispose() => subscriptions.Dispose();
}
