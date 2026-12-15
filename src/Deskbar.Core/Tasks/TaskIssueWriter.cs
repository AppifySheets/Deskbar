using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>
/// What Deskbar last wrote to a task's own GitHub issue (TaskItem.BriefingSync): the hash of the title and body it sent
/// (TaskIssueBody.Hash over both, so a rename and a body change are each seen), the title (what the rename rule compares),
/// whether the task was finished (Done or Closed) as far as the issue's open or closed state goes, and when the last
/// title or body write landed (what the ten-minute gap counts from).
/// </summary>
public sealed record BriefingSync(string Hash, string Title, bool Finished, DateTimeOffset At)
{
    const string CreatingPrefix = "creating:";

    /// <summary>
    /// The "creating" mark (final review F4, ruling R6): stored on the task BEFORE the writer asks GitHub to open its
    /// issue in <paramref name="target"/>, so a create whose answer never arrived (a gh timeout after GitHub made the
    /// issue, or Deskbar closing mid-call) is known at the next try, which then looks for that issue before it opens
    /// another. A sentinel hash, so it survives tasks.json as any record does and never equals a rendered hash.
    /// </summary>
    public static BriefingSync Creating(string target, string title, DateTimeOffset at) => new(CreatingPrefix + target, title, false, at);

    /// <summary>The repository ("owner/repo", lower case) a create was started in and never answered, when this is that mark.</summary>
    public Maybe<string> CreatingIn => Hash.StartsWith(CreatingPrefix, StringComparison.Ordinal) ? Hash[CreatingPrefix.Length..] : Maybe<string>.None;
}

/// <summary>
/// What a companion repository's creation did besides creating it: how many read grants it tried (each one a write that
/// counts against the writer's hourly budget) and those that failed, each as "team or login: first line of the error".
/// </summary>
public sealed record CompanionGrants(int Tried, IReadOnlyList<string> Failed);

/// <summary>
/// The gh calls TaskIssueWriter makes, one delegate each (GitHubCli's in the app, a fake in the tests): the signed-in
/// login, a repository's visibility, the creation of a public repository's private companion, the issue's creation, edit
/// and open or closed state, and the two reads that look for an issue an earlier create may have opened (the issues the
/// login opened in a repository, and one issue), both with bodies.
/// </summary>
public sealed record TaskIssuePorts(
    Func<Task<Result<string>>> Login,
    Func<string, Task<Result<RepoKind>>> Visibility,
    Func<string, string, Task<Result<CompanionGrants>>> CreateCompanion,
    Func<string, string, string, Task<Result<IssueLink>>> Create,
    Func<IssueLink, string, string, Task<Result>> Edit,
    Func<IssueLink, bool, bool, Task<Result>> SetState,
    Func<string, string, Task<Result<IReadOnlyList<FoundIssue>>>> CreatedBy,
    Func<IssueLink, Task<Result<FoundIssue>>> Read);

// THE TASK ISSUE'S WRITER (spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "Which repository, and when the
// issue is opened", "Keeping it current"). Every task in a switched-on GitHub repository gets its own issue, a briefing
// that Deskbar keeps: this class opens it, rewrites its title and body when the task changes, and closes or reopens it
// when the task finishes or comes back. The rules of WHICH repository are TaskIssueRepos'; the body and the title are
// TaskIssueBody's; this class only decides WHEN to ask GitHub, and records what it wrote on the task
// (TaskService.BriefingWritten), so a restart does not write an unchanged task again.
//
// ONE TICK A MINUTE, skipped while the last is still out, while sessions do not keep their tasks (`enabled`), and while gh
// cannot tell the login. The login is asked once per run (a failure is asked again next tick, never cached); "mine" is an
// owner equal to the login, case ignored, and nothing else (final review F1: an organisation the login administers is
// on only by a switch). Visibility is asked once per repository per run and only for a repository that could be on (its
// switch says on, or its owner's switch says on, or it has neither and its owner is mine), so a client's repositories
// never cost a call; a good answer is kept for the writer's lifetime, a failure asked again next tick. Then, in this order
// (final review F8: the opening goes before body edits, so a full budget spent on edits never starves a new issue):
//   1. FINISHED CHANGED: a task whose Done-or-Closed differs from its BriefingSync.Finished gets its issue closed
//      (completed for Done, not planned for Closed) or reopened. Only a change of the TASK acts: an issue someone reopens
//      on GitHub while the task stays done is left open.
//   2. RENAMES: a changed title goes out at once, with the body as it renders now.
//   3. ONE OPENING: the oldest-created open task that wants an issue (TaskIssueRepos.Wants). For a public repository the
//      issue goes to its private "-tasks" companion, created when missing. One a tick, so a backfill of the open tasks
//      goes out one issue a minute and stays clear of GitHub's limits on content creation. Before it creates, the writer
//      stores the "creating" mark (BriefingSync.Creating); a task that carries one, or holds a Filed thread in the
//      target repository (an older build recorded its own briefing as Filed), first has that issue looked for, and one
//      whose trailing hidden marker names the task is ADOPTED instead of opened again (final review F4, ruling R6).
//   4. BODY EDITS: any other change of the rendered body waits until EditGap has passed since the last write. Oldest
//      write first, so a task held by the budget goes first next time. A task finished on the board and in the record
//      is not even rendered: its issue is closed and its body froze at the close (renames and state changes still act).
// EVERY WRITE (create, edit, state, companion and each of its grants) counts against HourlyWrites over the last hour,
// kept in memory (a restart resets it); a write it holds waits for a later tick. The spec's reason: GitHub's secondary
// limit counts edits too. The reads that look for an earlier issue count against it as well (PR 1's parked minor: they
// are gh calls against the same limit); a look the budget holds waits for a later tick and creates nothing.
//
// AN EXISTING ISSUE is kept from its own link, not from the task's current sessions: the code repository is the link's
// owner/repo, or, when the link's repository ends in "-tasks" and the repository without that suffix is public, that
// one (the issue then lives in the companion). It is edited and closed only while that code repository is on and not
// Missing. Switching a repository off stops edits; nothing is ever deleted.
//
// FAILURES (final review F5, ruling R7): a failed write is held while the task stays as it was AND for EditGap after the
// failure, then tried again; a change of the task tries again at once; a restart forgets it. A create refused because of
// the repository itself (issues disabled, archived, HTTP 403, 404 or 410 that is not a rate limit) marks that repository
// for the run, as a companion that could not be made does: no task tries it again until Deskbar restarts, and only the
// task that found out hears why. An edit or a state change refused for the same reasons marks its repository the same
// way (PR 1's parked minor): no issue there is written again this run. That line has its own kind, "refused", so a
// "write" line an earlier failure left on the task cannot swallow it. A task gets at most one line per run per kind of failure, through
// TaskService.FoldedNote: settled as written, since none of them asks anything of the user. gh missing or signed out
// writes no line at all: the tick ends at the login.
//
// Threads: `scheduler` is where the board is read, the writer's memory kept and TaskService told (the UI thread in the
// app, a TestScheduler in the tests); `background` is where the gh calls are started (the thread pool unless a test says
// otherwise), as IssueWatchPoll does.
public sealed class TaskIssueWriter : IDisposable
{
    /// <summary>How often the board is compared with what was written.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The least time between two body writes of one task, and how long a failed write is held before it is tried again;
    /// a rename, a close and a reopen do not wait for it.
    /// </summary>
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

    // A create error that is about the repository, not the moment (final review F5): GitHub answers 410 "Issues are
    // disabled", 403 for an archived repository or one the login may not write to, 404 for one it cannot see. A secondary
    // rate limit is also a 403, and it IS about the moment, so it never counts.
    static readonly Regex Refusal = new(@"HTTP (?:403|404|410)\b|issues (?:are|has been) disabled|archived",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // A read that found nothing to read: the issue or the repository is gone (404, or 410 for issues switched off).
    static readonly Regex Gone = new(@"HTTP (?:404|410)\b", RegexOptions.CultureInvariant);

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
    // Lower-case "owner/repo" to what GitHub said it is: good answers only, kept for the run.
    readonly Dictionary<string, RepoKind> kinds = [];
    // Repositories no issue is opened in this run, with why: a companion ("owner/repo-tasks") that could not be made or
    // turned out public, and a repository that refused a create (final review F5). Not tried again until a restart.
    readonly Dictionary<string, string> failedTargets = [];
    // Per task, the state (hash and finished) its last write failed on and when: that write waits until the task changes
    // or EditGap has passed (final review F5).
    readonly Dictionary<Guid, (string Key, DateTimeOffset At)> failedWrites = [];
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

    // A task's issue as this tick sees it: where it is, what was stored, and what would be written now.
    sealed record Kept(TaskItem Task, IssueLink Link, BriefingSync Stored, string Title, string Body, string Hash, bool Finished)
    {
        // Finished on the board and in the record: the issue is closed and its body froze at the close.
        public bool Frozen => Finished && Stored.Finished;
    }

    // The task that gets an issue this tick: its code repository, where the issue goes, what it says, and where an issue
    // an earlier create may have opened is to be looked for (a Filed thread in the target, the repository a "creating"
    // mark names), when anywhere.
    sealed record Opening(TaskItem Task, string Repo, RepoKind Kind, string Target, string Title, string Body, string Hash,
        IReadOnlyList<IssueLink> Filed, Maybe<string> Mark, Func<IssueLink, string> BodyAt);

    void Tick()
    {
        if (busy || !enabled()) return;
        busy = true;
        origins.Clear();
        tickCall.Disposable = Learn("the GitHub login", login, gh.Login, who => login = who)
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

    // The gh login's own account, and nothing else (final review F1). An organisation, even one the login administers,
    // is on only by a switch: a colleague's or a client's organisation must never start getting issues because the login
    // happens to be one of its admins.
    bool Mine(string owner) => login.HasValue && string.Equals(owner, login.Value, StringComparison.OrdinalIgnoreCase);

    // WHAT MANAGE SHOWS (spec "Which repository, and when the issue is opened", the switches). Read-only views of what this
    // run has already learned from gh; they never call gh, so Manage can ask on the UI thread at any moment. None means
    // "not known yet": the login or the repository's visibility has not been learned (a repository is asked about only
    // while it could be on, so one switched off by hand may stay unknown for good).

    /// <summary>What GitHub said the repository ("owner/repo", any case) is, once asked; none until then.</summary>
    public Maybe<RepoKind> KnownKind(string repo) =>
        kinds.TryGetValue(repo.ToLowerInvariant(), out var kind) ? kind : Maybe<RepoKind>.None;

    /// <summary>
    /// Whether the repository is on as the writer would treat it now: Missing is off whatever the switches say; a
    /// repository switch is the user's word (no facts needed), and so is an owner switch that says off (off for its
    /// private and public repositories alike); otherwise the visibility is needed, since an owner's switch or the default
    /// covers private repositories only (final review F2). None while that is not known.
    /// </summary>
    public Maybe<bool> EffectiveOn(string repo)
    {
        var key = repo.ToLowerInvariant();
        var now = switches();
        var owner = key.Split('/')[0];
        return kinds.TryGetValue(key, out var kind) ? kind != RepoKind.Missing && TaskIssueRepos.IsOn(key, kind, now, Mine)
            : now.Repos.TryGetValue(key, out var own) ? own
            : now.Owners.TryGetValue(owner, out var theirs) && !theirs ? false
            : Maybe<bool>.None;
    }

    /// <summary>
    /// Whether an owner's private repositories are on by default: its switch, else (once the login is known) whether it is
    /// the login itself. None while that is not known. A public repository is on only by its own switch whatever this says.
    /// </summary>
    public Maybe<bool> OwnerOn(string owner) =>
        switches().Owners.TryGetValue(owner.ToLowerInvariant(), out var on) ? on
        : login.HasValue ? Mine(owner)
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

    /// <summary>
    /// The repositories the open tasks have pull requests in, their own and their deploy pull requests alike, lower case
    /// and distinct. Manage lists them beside <see cref="OpenTaskRepos"/> (task 6d442b00): a deploy repository such as
    /// stock-deploy is worked on only through pull requests opened from another checkout, so it never shows as a session's
    /// folder, and Petre missed it from the list. Listing it does not make the writer file there: a task's issue still goes
    /// to the repository its session runs in (TaskIssueRepos.RepoOf). Reads only the board, so it is cheap.
    /// </summary>
    public IReadOnlyList<string> PullRequestRepos() =>
        tasks.Board.Tasks
            .Where(t => t.Status is not (TaskStatus.Done or TaskStatus.Closed))
            .SelectMany(t => t.PullRequests.Concat(t.DeployPullRequests))
            .Select(pr => pr.Repository)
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
    // Only the suffix decides, not who made the repository: a private "x-tasks" that happens to sit beside a public "x"
    // (made by hand, for something else) is treated as x's companion, so its issues are kept while x is on. Accepted: the
    // writer only ever edits issues it opened itself, which carry the task's link, so nothing of anyone else's is touched.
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

    // This tick's writes, decided now on `scheduler` from the board as it stands, then made one after another in the
    // order the top gives: states, renames, the one opening, body edits.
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
            .Where(k => k.HasValue)
            .Select(k => k.Value)
            .Where(k => !Failed(k.Task.Id, Key(k.Hash, k.Finished)))
            .Where(k => !failedTargets.ContainsKey(RepoKey(k.Link)))
            .ToArray();

        var states = kept
            .Where(k => k.Finished != k.Stored.Finished)
            .OrderBy(k => k.Task.Created)
            .Select(SetState);
        var renames = kept
            .Where(k => k.Title != k.Stored.Title)
            .OrderBy(k => k.Stored.At)
            .ThenBy(k => k.Task.Created)
            .Select(Edit);
        var opening = NextOpening(board, now, context);
        var bodyEdits = kept
            .Where(k => k.Title == k.Stored.Title && !k.Frozen && k.Hash != k.Stored.Hash && scheduler.Now - k.Stored.At >= EditGap - Drift)
            .OrderBy(k => k.Stored.At)
            .ThenBy(k => k.Task.Created)
            .Select(Edit);

        return states.Concat(renames)
            .Concat(opening.HasValue ? [Open(opening.Value)] : [])
            .Concat(bodyEdits)
            .ToArray()
            .ToObservable()
            .Concat()
            .ToList()
            .Select(_ => Unit.Default);
    }

    // The task's issue as it would be written now, or none for a task finished on the board and in the record whose
    // title did not change: nothing will be written for it, so its body is not rendered (final review, rendering cost).
    Maybe<Kept> Rendered(TaskItem task, IssueLink link, TaskBoard board, BodyContext context)
    {
        var stored = task.BriefingSync.GetValueOrDefault(Unwritten);
        var title = TaskIssueBody.Title(task);
        var finished = Finished(task);
        if (finished && stored.Finished && title == stored.Title) return Maybe<Kept>.None;
        var body = TaskIssueBody.Render(task, board, context with { Self = link });
        return new Kept(task, link, stored, title, body, HashOf(title, body), finished);
    }

    static bool Finished(TaskItem task) => task.Status is TaskStatus.Done or TaskStatus.Closed;

    // The title and the body together, so the stored hash tells a rename from nothing and a body change from nothing.
    // Line ends are made "\n" first: an issue read back from GitHub may carry "\r\n" where Deskbar wrote "\n".
    static string HashOf(string title, string body) => TaskIssueBody.Hash(title + "\n" + body.Replace("\r\n", "\n"));

    static string Key(string hash, bool finished) => $"{hash}|{finished}";

    // A write that failed on this very state less than EditGap ago (final review F5): held. A changed task, or the gap
    // passed, tries again.
    bool Failed(Guid id, string key) =>
        failedWrites.TryGetValue(id, out var failed) && failed.Key == key && scheduler.Now - failed.At < EditGap - Drift;

    // The oldest-created open task that wants an issue and can have one now. A task whose target failed this run (its
    // companion could not be made, or the repository refused a create) is passed over without a word: the task that
    // found out was told once, and saying it again on every task would bury the board in the same line.
    Maybe<Opening> NextOpening(TaskBoard board, IssueRepoSwitches now, Func<Maybe<string>, BodyContext> context) =>
        board.Tasks
            .Where(TaskIssueRepos.Wants)
            .OrderBy(t => t.Created)
            .Select(t => (Task: t, Repo: TaskIssueRepos.RepoOf(t, OriginOf)))
            .Where(x => x.Repo.HasValue && IsOn(x.Repo.Value, now))
            .Select(x => (x.Task, Repo: x.Repo.Value, Kind: kinds[x.Repo.Value]))
            .Select(x => (x.Task, x.Repo, x.Kind, Target: TaskIssueRepos.Target(x.Repo, x.Kind)))
            .Where(x => !failedTargets.ContainsKey(x.Target))
            .Select(x =>
            {
                var title = TaskIssueBody.Title(x.Task);
                var body = TaskIssueBody.Render(x.Task, board, context(x.Kind == RepoKind.Public ? x.Repo : Maybe<string>.None));
                // Every Filed thread in the target, not the first: a task may hold several (PR 1's parked minor).
                var filed = x.Task.Issues.Where(i => i.Side == IssueSide.Filed && RepoKey(i.Link) == x.Target).Select(i => i.Link).ToArray();
                return new Opening(x.Task, x.Repo, x.Kind, x.Target, title, body, HashOf(title, body),
                    filed, x.Task.BriefingSync.Bind(s => s.CreatingIn),
                    self => TaskIssueBody.Render(x.Task, board, context(x.Kind == RepoKind.Public ? x.Repo : Maybe<string>.None) with { Self = self }));
            })
            .Where(o => !Failed(o.Task.Id, Key(o.Hash, false)))
            .Select(o => Maybe.From(o))
            .FirstOrDefault(Maybe<Opening>.None);

    // 1. Close (completed for Done, not planned for Closed) or reopen; the record then carries the new finished state.
    // A repository an earlier write of this tick found refusing is skipped at the moment the write would start (the list
    // of this tick's writes was made before that was known).
    IObservable<Unit> SetState(Kept k) =>
        Observable.Defer(() => failedTargets.ContainsKey(RepoKey(k.Link)) ? Observable.Return(Unit.Default)
            : Write($"the state of {k.Link.Key}", () => Valueless(gh.SetState(k.Link, k.Finished, k.Task.Status == TaskStatus.Done)), answer => answer
                .Tap(() => Wrote(k.Task.Id, sync => sync with { Finished = k.Finished }))
                .Tap(() => trace?.Invoke($"task issues: {(k.Finished ? "closed" : "reopened")} {k.Link.Key}"))
                .TapError(error => RefusedWrite(k.Task.Id, Key(k.Hash, k.Finished), k.Link, error,
                    $"Could not {(k.Finished ? "close" : "reopen")} the GitHub issue [{k.Link.Label}]({k.Link.Url}): {FirstLine(error)}"))));

    // 2 and 4. The title and body as they render now; the record then carries their hash, the title and this moment.
    IObservable<Unit> Edit(Kept k) =>
        Observable.Defer(() => failedTargets.ContainsKey(RepoKey(k.Link)) ? Observable.Return(Unit.Default)
            : Write($"an edit of {k.Link.Key}", () => Valueless(gh.Edit(k.Link, k.Title, k.Body)), answer => answer
                .Tap(() => Wrote(k.Task.Id, sync => sync with { Hash = k.Hash, Title = k.Title, At = scheduler.Now }))
                .Tap(() => trace?.Invoke($"task issues: edited {k.Link.Key}"))
                .TapError(error => RefusedWrite(k.Task.Id, Key(k.Hash, k.Finished), k.Link, error,
                    $"Could not update the GitHub issue [{k.Link.Label}]({k.Link.Url}): {FirstLine(error)}"))));

    // 3. The companion first when the repository is public, then a look for an issue an earlier create may have opened
    // (only when the task gives a reason to look), then the issue: adopted when found, created when not.
    IObservable<Unit> Open(Opening o) =>
        (o.Kind == RepoKind.Public ? Companion(o) : Observable.Return(true))
            .SelectMany(ready => !ready
                ? Observable.Return(Unit.Default)
                // A look is started only when the budget has room for ALL its reads AND the create after it: a clean look is
                // not remembered, so one that took the last free unit and left the create held would repeat every tick and
                // starve the create (review of task 7).
                : !HasRoom(LookReads(o) + (LookReads(o) > 0 ? 1 : 0)) ? Observable.Return(LookHeld(o))
                : Earlier(o).SelectMany(found => found.IsFailure
                    ? Observable.Return(found.Error == BudgetHeld ? LookHeld(o) : LookFailed(o, found.Error))
                    : found.Value.TryGetValue(out var issue)
                        ? Observable.Return(Adopt(o, issue))
                        : Create(o)));

    // WHERE AN EARLIER CREATE MAY HAVE LANDED (final review F4). A Filed thread in the target is read first (an older
    // build recorded its own briefing so); then, for a task carrying the "creating" mark, the issues the login opened in
    // the repository the mark names are listed. An issue counts only when its body's TRAILING hidden marker names this task
    // (TaskIssueBody.CarriesMarker). A read that says the issue or repository is gone found nothing; any other failure is a
    // failure, and nothing is created on it: a second issue is worse than a minute's wait.
    IObservable<Result<Maybe<FoundIssue>>> Earlier(Opening o)
    {
        var id = o.Task.Id;
        // Every Filed thread in the target, one after another, until one carries the marker (or a read fails).
        var filed = o.Filed.Aggregate(Observable.Return(Result.Success(Maybe<FoundIssue>.None)), (previous, link) => previous.SelectMany(so =>
            so.IsFailure || so.Value.HasValue
                ? Observable.Return(so)
                : Looked($"issue {link.Key}", () => gh.Read(link), found => CarriesMarker(found, id) ? found : Maybe<FoundIssue>.None)));
        return filed.SelectMany(first => first.IsFailure || first.Value.HasValue || !o.Mark.TryGetValue(out var markRepo)
            ? Observable.Return(first)
            : Looked($"the issues {login.Value} opened in {markRepo}", () => gh.CreatedBy(markRepo, login.Value),
                list => list.TryFirst(found => CarriesMarker(found, id))));
    }

    static bool CarriesMarker(FoundIssue found, Guid id) => TaskIssueBody.CarriesMarker(found.Body, id);

    // One read of the look: off the UI thread, answered on `scheduler`; a gone issue or repository is "nothing found".
    // Each read takes one from the hour's budget when it starts; with none left it does not run and answers BudgetHeld.
    const string BudgetHeld = "the hour's budget of gh writes is spent";

    IObservable<Result<Maybe<FoundIssue>>> Looked<T>(string what, Func<Task<Result<T>>> call, Func<T, Maybe<FoundIssue>> match) =>
        Observable.Defer(() => !Spend()
            ? Observable.Return(Result.Failure<Maybe<FoundIssue>>(BudgetHeld))
            : Called(what, call)
                .ObserveOn(scheduler)
                .Select(answer => answer.IsSuccess ? Result.Success(match(answer.Value))
                    : Gone.IsMatch(answer.Error) ? Result.Success(Maybe<FoundIssue>.None)
                    : Result.Failure<Maybe<FoundIssue>>(answer.Error)));

    // The look failed: nothing is opened, the task is held as a failed write is (tried again in EditGap, or at once when
    // it changes), and only the trace says so: it is GitHub being slow or offline, nothing the user can act on.
    Unit LookFailed(Opening o, string error)
    {
        failedWrites[o.Task.Id] = (Key(o.Hash, false), scheduler.Now);
        trace?.Invoke($"task issues: task {o.Task.Id:N}: cannot look for its earlier issue in {o.Target}: {error}");
        return Unit.Default;
    }

    // The look was held by the hour's budget: it waits for a later tick, as a held write does, and nothing is created.
    Unit LookHeld(Opening o)
    {
        trace?.Invoke($"task issues: task {o.Task.Id:N}: the look for its earlier issue in {o.Target} waits: {HourlyWrites} writes in the last hour");
        return Unit.Default;
    }

    // ADOPTION (final review F4): the issue is the task's own already. A Filed entry becomes Briefing (TaskBoard
    // ResideIssue, since AddIssue does nothing for a key the task lists); a new entry starts unlooked-at from now, so the
    // comments written on it before wake nobody. The record is then what the issue holds, written at the epoch: the next
    // tick compares it with the task and edits, closes or reopens as needed, and the gap does not hold that first edit.
    Unit Adopt(Opening o, FoundIssue found)
    {
        var id = o.Task.Id;
        var link = found.Link;
        (o.Task.Issues.Any(i => i.Link.Key == link.Key)
                ? tasks.ResideIssue(id, link, IssueSide.Briefing)
                : tasks.AddIssue(id, link, IssueSide.Briefing, since: scheduler.Now))
            .TapError(error => trace?.Invoke($"task issues: could not record {link.Key} as task {id:N}'s issue: {error}"));
        tasks.BriefingWritten(id, new BriefingSync(HashOf(found.Title, found.Body), found.Title, found.Closed, DateTimeOffset.UnixEpoch))
            .TapError(error => trace?.Invoke($"task issues: could not record what {link.Key} holds on task {id:N}: {error}"));
        failedWrites.Remove(id);
        trace?.Invoke($"task issues: adopted {link.Key} for task {id:N} instead of opening another");
        return Unit.Default;
    }

    // The issue itself. The "creating" mark is stored once the budget lets the write go and before gh is asked (final
    // review F4), so a lost answer is looked for next time instead of opening a second issue.
    //
    // THE BUTTON (spec, "The button"): a new issue has no address until it exists, so the body it is created with has no
    // button. Right after the create, one more edit writes the body with the button, a second budgeted write. Its hash is
    // the one stored once it lands, so the next pass finds nothing to do. When that edit fails, the stored hash stays the
    // button-less one and the normal hash-changed edit carries the button after EditGap.
    IObservable<Unit> Create(Opening o)
    {
        IssueLink? opened = null;
        return Write($"the issue of task {o.Task.Id:N} in {o.Target}", () => gh.Create(o.Target, o.Title, o.Body), answer => answer
            .Tap(link =>
            {
                opened = link;
                tasks.AddIssue(o.Task.Id, link, IssueSide.Briefing)
                    .TapError(error => trace?.Invoke($"task issues: could not record {link.Key} as task {o.Task.Id:N}'s issue: {error}"));
                tasks.BriefingWritten(o.Task.Id, new BriefingSync(o.Hash, o.Title, false, scheduler.Now))
                    .TapError(error => trace?.Invoke($"task issues: could not record what was written to {link.Key}: {error}"));
                failedWrites.Remove(o.Task.Id);
                trace?.Invoke($"task issues: opened {link.Key} for task {o.Task.Id:N}");
            })
            .TapError(error => CreateRefused(o, error)),
            before: () => tasks.BriefingWritten(o.Task.Id, BriefingSync.Creating(o.Target, o.Title, scheduler.Now))
                .TapError(error => trace?.Invoke($"task issues: could not mark task {o.Task.Id:N} as being opened: {error}"))
            )
            .SelectMany(_ => opened is { } link ? AddButton(o, link) : Observable.Return(Unit.Default));
    }

    // The edit right after a create that puts the issue's own button atop its body.
    IObservable<Unit> AddButton(Opening o, IssueLink link)
    {
        var body = o.BodyAt(link);
        var hash = HashOf(o.Title, body);
        return Write($"the button on {link.Key}", () => Valueless(gh.Edit(link, o.Title, body)), answer => answer
            .Tap(() => Wrote(o.Task.Id, sync => sync with { Hash = hash, Title = o.Title, At = scheduler.Now }))
            .TapError(error => trace?.Invoke($"task issues: could not put the button on {link.Key}: {FirstLine(error)}")));
    }

    // A refused create (final review F5): when the error is about the repository itself, the target is marked for the run
    // and the task that found out is told once; no other task tries it, and none is told. Otherwise it is an ordinary
    // failed write, held for EditGap or until the task changes.
    void CreateRefused(Opening o, string error)
    {
        if (!RefusingRepository(o.Task.Id, Key(o.Hash, false), o.Target, error,
                $"No GitHub issue: {o.Target} refuses new issues ({FirstLine(error)}), so Deskbar opens none there until it restarts."))
            Refused(o.Task.Id, Key(o.Hash, false), $"No GitHub issue: could not open it in {o.Target}: {FirstLine(error)}");
    }

    // An edit or a state change GitHub refused: about the repository (archived, 403, 404, 410) it marks the repository for
    // the run as a create's refusal does, otherwise it is an ordinary failed write (PR 1's parked minor).
    void RefusedWrite(Guid id, string key, IssueLink link, string error, string line)
    {
        var target = RepoKey(link);
        if (!RefusingRepository(id, key, target, error,
                $"No GitHub issue update: {target} refuses edits ({FirstLine(error)}), so Deskbar writes none there until it restarts."))
            Refused(id, key, line);
    }

    // When the error is about the repository itself (not a rate limit), marks it for the run, holds the task, says the
    // line once under its own kind ("refused", so no earlier "write" line swallows it) and answers true.
    bool RefusingRepository(Guid id, string key, string target, string error, string why)
    {
        if (!Refusal.IsMatch(error) || error.Contains("rate limit", StringComparison.OrdinalIgnoreCase)) return false;
        failedTargets[target] = why;
        failedWrites[id] = (key, scheduler.Now);
        Line(id, "refused", why);
        trace?.Invoke($"task issues: {why}");
        return true;
    }

    // Whether the companion of a public repository is there to write to: known private, or created now. Its visibility is
    // asked when unknown (a failure is asked again next tick); missing, it is created (one write, plus one per grant);
    // public, or a creation that fails, is remembered for the run and told on the task.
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
                .Tap(grants =>
                {
                    made = true;
                    kinds[o.Target] = RepoKind.Private;
                    // Each grant was a write too (final review, minors): charged after the fact, since they happened.
                    Charge(grants.Tried);
                    trace?.Invoke($"task issues: created {o.Target} ({grants.Tried} grants)");
                    if (grants.Failed.Count > 0)
                        Line(o.Task.Id, "grants", $"Created {o.Target} for the task's issue, but could not give read access to: {string.Join(", ", grants.Failed.Select(FirstLine))}");
                })
                .TapError(error => CompanionFailed(o, $"No GitHub issue: could not create {o.Target}: {FirstLine(error)}")))
            .Select(_ => made);
    }

    // Remembers a companion that cannot be written to for the run and tells the task; false, so nothing is opened.
    bool CompanionFailed(Opening o, string why)
    {
        failedTargets[o.Target] = why;
        Line(o.Task.Id, "companion", why);
        trace?.Invoke($"task issues: {why}");
        return false;
    }

    // One write: counted against the hour's budget when it starts (a held one does nothing and waits for a later tick),
    // `before` run on `scheduler` once the budget lets it go, started off the UI thread, and its answer applied on
    // `scheduler`. Applying never ends the tick: a throw is traced.
    IObservable<Unit> Write<T>(string what, Func<Task<Result<T>>> call, Action<Result<T>> landed, Action? before = null) =>
        Observable.Defer(() =>
        {
            if (!Spend())
                return Observable.Return(Unit.Default).Do(_ => trace?.Invoke($"task issues: {what} waits: {HourlyWrites} writes in the last hour"));
            before?.Invoke();
            return Called(what, call)
                .ObserveOn(scheduler)
                .Select(answer =>
                {
                    try { landed(answer); }
                    catch (Exception e) { trace?.Invoke($"task issues: applying {what} threw: {e.Message}"); }
                    return Unit.Default;
                });
        });

    // How many reads the look for an earlier issue makes at most: one per Filed thread, one for the "creating" mark's list.
    static int LookReads(Opening o) => o.Filed.Count + (o.Mark.HasValue ? 1 : 0);

    // Whether the last hour's budget has room for this many more calls.
    bool HasRoom(int count)
    {
        Forget();
        return writes.Count + count <= HourlyWrites;
    }

    void Forget()
    {
        var at = scheduler.Now;
        while (writes.Count > 0 && writes.Peek() <= at - Window + Drift) writes.Dequeue();
    }

    // Takes one write from the last hour's budget, or says there is none left.
    bool Spend()
    {
        var at = scheduler.Now;
        Forget();
        if (writes.Count >= HourlyWrites) return false;
        writes.Enqueue(at);
        return true;
    }

    // Counts writes that already happened (a companion's grants), even past the budget: the next writes then wait.
    void Charge(int count) => Enumerable.Range(0, Math.Max(0, count)).ToList().ForEach(_ => writes.Enqueue(scheduler.Now));

    // Stores the task's record with one change, starting from what is stored now (an earlier write of this tick included).
    void Wrote(Guid id, Func<BriefingSync, BriefingSync> change)
    {
        var stored = tasks.Board.Tasks.FirstOrDefault(t => t.Id == id)?.BriefingSync.GetValueOrDefault(Unwritten) ?? Unwritten;
        tasks.BriefingWritten(id, change(stored))
            .TapError(error => trace?.Invoke($"task issues: could not record a write on task {id:N}: {error}"));
        failedWrites.Remove(id);
    }

    // A write GitHub refused: it waits until the task changes or EditGap passes, and the task hears about it once this run.
    void Refused(Guid id, string key, string line)
    {
        failedWrites[id] = (key, scheduler.Now);
        Line(id, "write", line);
        trace?.Invoke($"task issues: task {id:N}: {line}");
    }

    // A line on the task, folded as it is written (TaskService.FoldedNote, final review F5): it tells, it asks nothing.
    void Line(Guid id, string kind, string text)
    {
        if (told.Add($"{id:N}:{kind}"))
            tasks.FoldedNote(id, text).TapError(error => trace?.Invoke($"task issues: could not write a line on task {id:N}: {error}"));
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
