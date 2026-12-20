using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Claude;
using Deskbar.Windows.Monitoring;

namespace Deskbar.App;

// DESKBAR REMOVES THE WORKTREES CLOSED TASKS LEFT BEHIND (Deskbar task f3a15645, 2026-12-05). Design:
// docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md. The plan: docs/superpowers/plans/2026-12-05-done-task-cleanup.md, Task 7.
//
// WHY. Every task's session makes a git worktree under <repo>\.claude\worktrees\<topic> with its own bin, obj and
// node_modules, and nothing removed them, so C: filled every few days and Petre asked for a hand cleanup (12-04: 430 of
// 469 Deskbar worktrees). Deskbar now sweeps by fixed rules, with no Claude session and no tokens.
//
// WHAT IS WHERE. The RULES are WorktreeSweep.Judge in Core, a pure function of facts. Reading git's text is GitOutput,
// who owns a worktree is WorktreeOwnership, and what a sweep SAYS is WorktreeReport (all Core, all tested). This class is
// the part that touches the machine: it GATHERS the facts (git through IGit, gh, the process list, transcripts), asks
// Judge, and ACTS on a Remove (end helper processes, move sessions' recorded folder to the repo, git worktree remove,
// branch -D, prune), then says the lines.
//
// WHEN IT RUNS. Once 10 minutes after Deskbar starts and every 6 hours for every known repo (Rx timer), and on Trigger(repo)
// (ClaudeSessions: a Closed task's session was just stopped, or a task was just seen Closed) for that repo only. Neither
// happens while AppState.NoWorktreeCleanup is set, but Run (the `cleanup` verb) always works: a typed command is a
// deliberate request.
//
// ONE SWEEP AT A TIME. A SemaphoreSlim gate holds a sweep. Automatic requests (timer, triggers) do not queue behind it
// one by one: they add their repos to a pending set, and one drain loop runs a follow-up sweep over the whole set once the
// gate is free, so a burst of ten triggers while a sweep runs is ONE follow-up. A timer tick is the "every repo" request.
// Start(dryRun) (the `cleanup` verb) runs its own sweep on the pool, waiting for the gate like any sweep.
//
// THE VERB NEVER WAITS FOR A SWEEP (review finding 1). The control pipe answers one client at a time with a 10 s request
// timeout, so a `cleanup` that held it for a sweep would block every hook and verb. Start only STARTS the sweep and
// returns a sentence; Report() says the last finished sweep's text (kept in memory, from manual and automatic sweeps
// alike), or that one is running, or that none has finished.
//
// THREADS. Start returns at once on the caller's (UI) thread, and the sweeps run on the pool, so nothing
// here touches the UI. TaskService is single-threaded state that belongs to the UI thread, so Refolder and Note go through
// `ui` (the dispatcher scheduler ClaudeSessions already holds) and are awaited. Reading tasks.Board from the pool is a plain
// read of an immutable snapshot.
//
// WHEN IN DOUBT, KEEP. A git or filesystem step that fails keeps the worktree with the reason; the sweep goes on.
// A dry run gathers and judges only: it removes nothing, moves no session, says nothing in any thread.
public sealed class WorktreeCleanup : IDisposable
{
    // The first sweep after Deskbar starts, and the period after that (the spec's "10 minutes after start, every 6 hours").
    static readonly TimeSpan FirstSweep = TimeSpan.FromMinutes(10);
    static readonly TimeSpan Period = TimeSpan.FromHours(6);

    // How long to wait for the UI thread to do a Refolder or a Note before giving up on that step (it never takes more than
    // milliseconds; this only stops a dispatcher that has shut down from hanging a sweep forever).
    static readonly TimeSpan UiWait = TimeSpan.FromSeconds(30);

    // How long `git worktree remove --force` may take (review finding 11).
    static readonly TimeSpan RemoveTimeout = TimeSpan.FromMinutes(10);

    readonly TaskService tasks;
    readonly Func<bool> enabled;
    readonly IGit git;
    readonly Func<TaskSession, Maybe<string>> transcriptOf;
    readonly Func<IReadOnlyCollection<ClaudeAgent>> liveAgents;
    readonly IScheduler ui;
    readonly string claudeHome;
    readonly Action<string>? trace;
    readonly Func<string, string, Task<Result<IReadOnlyList<(int Number, string HeadSha)>>>> mergedHeads;
    readonly Func<string, IReadOnlyList<WorktreeProcess>> processesIn;
    readonly Func<IEnumerable<WorktreeProcess>, int> endProcesses;
    readonly IReadOnlyList<string> deskbarFolders;
    readonly Func<DateTimeOffset> now;

    readonly SemaphoreSlim gate = new(1, 1);
    readonly Subject<string> triggers = new();
    readonly System.Reactive.Disposables.CompositeDisposable subscriptions = new();
    readonly object pendingLock = new();

    // Repos waiting for an automatic sweep; null inside means "every repo" (the timer). draining says a drain loop runs.
    ImmutableHashSet<string> pendingRepos = ImmutableHashSet<string>.Empty;
    bool pendingAll;
    bool draining;
    volatile bool disposed;

    // WorkedIn and Used per transcript path, by (length, last write time): a transcript that has not changed is not read again.
    readonly ConcurrentDictionary<string, (long Length, DateTime Written, IReadOnlyList<string> Roots, IReadOnlyList<(string Root, DateTimeOffset At)> Used)> workedInCache = new();

    // The outcomes of each repo's latest real sweep, by repo key: what KeptLine counts (a triggered sweep of one repo
    // must not erase what the others kept).
    ImmutableDictionary<string, IReadOnlyList<WorktreeOutcome>> latest = ImmutableDictionary<string, IReadOnlyList<WorktreeOutcome>>.Empty;

    // What `cleanup report` says (guarded by pendingLock): when the sweep that is running began (None when none runs; a
    // manual one counts from the moment it was asked for, while it waits for the gate), and the last finished sweep.
    DateTimeOffset? sweepingSince;
    (string Text, DateTimeOffset At, bool DryRun)? lastReport;

    /// <param name="tasks">The board, and where Refolder and Note go (on <paramref name="ui"/>).</param>
    /// <param name="enabled">Whether automatic sweeps run (AppState.NoWorktreeCleanup is off). Run ignores it.</param>
    /// <param name="git">The git runner; a test hands in the real one or a fake.</param>
    /// <param name="transcriptOf">A session's transcript file (ClaudeSessions.TranscriptOf).</param>
    /// <param name="liveAgents">The latest `claude agents` rows (ClaudeSessions.LiveAgents).</param>
    /// <param name="ui">The UI thread's scheduler; a test passes ImmediateScheduler.</param>
    /// <param name="claudeHome">Claude Code's config folder, whose projects\ folder holds the transcripts.</param>
    /// <param name="trace">Where the sweep summary goes (the app's trace).</param>
    /// <param name="background">Where the timer runs; default the thread pool. A test passes a scheduler that never fires.</param>
    /// <param name="mergedHeads">gh's merged pull request heads for a branch (GitHubCli.MergedHeads); a failure keeps the worktree.</param>
    /// <param name="processesIn">Processes running from a folder (FolderProcesses.In).</param>
    /// <param name="endProcesses">Ends helper processes (FolderProcesses.End).</param>
    /// <param name="deskbarFolders">Folders Deskbar's own exe runs from; a worktree holding one is never removed.</param>
    /// <param name="now">The clock; default UtcNow.</param>
    public WorktreeCleanup(TaskService tasks, Func<bool> enabled, IGit git, Func<TaskSession, Maybe<string>> transcriptOf,
        Func<IReadOnlyCollection<ClaudeAgent>> liveAgents, IScheduler ui, string claudeHome, Action<string>? trace = null,
        IScheduler? background = null,
        Func<string, string, Task<Result<IReadOnlyList<(int Number, string HeadSha)>>>>? mergedHeads = null,
        Func<string, IReadOnlyList<WorktreeProcess>>? processesIn = null,
        Func<IEnumerable<WorktreeProcess>, int>? endProcesses = null,
        IReadOnlyList<string>? deskbarFolders = null, Func<DateTimeOffset>? now = null)
    {
        this.tasks = tasks;
        this.enabled = enabled;
        this.git = git;
        this.transcriptOf = transcriptOf;
        this.liveAgents = liveAgents;
        this.ui = ui;
        this.claudeHome = claudeHome;
        this.trace = trace;
        this.mergedHeads = mergedHeads ?? GitHubCli.MergedHeads;
        this.processesIn = processesIn ?? FolderProcesses.In;
        this.endProcesses = endProcesses ?? FolderProcesses.End;
        this.deskbarFolders = deskbarFolders
            ?? new[] { AppContext.BaseDirectory, Path.GetDirectoryName(Environment.ProcessPath) ?? "" }.Where(f => f.Length > 0).ToArray();
        this.now = now ?? (() => DateTimeOffset.UtcNow);

        // The schedule: one tick 10 minutes after start, then every 6 hours, for every repo; and each trigger for its repo.
        subscriptions.Add(Observable.Timer(FirstSweep, Period, background ?? TaskPoolScheduler.Default)
            .Subscribe(_ => Request(null)));
        subscriptions.Add(triggers.Subscribe(repo => Request([repo])));
    }

    /// <summary>Asks for an automatic sweep of one repo (a Closed task's session just stopped, or the task was just seen Closed). Cheap; the sweep runs later, off the caller's thread.</summary>
    public void Trigger(string repo) => triggers.OnNext(repo);

    /// <summary>
    /// The `cleanup` verb: STARTS a sweep over every known repo in the background and returns at once with a sentence
    /// saying so. A dry run only judges. A failure (not a sweep) when one is already running, so the verb cannot pile up
    /// sweeps; `cleanup report` says the result when it is done.
    /// </summary>
    public Result<string> Start(bool dryRun)
    {
        var at = now();
        lock (pendingLock)
        {
            if (sweepingSince is { } since)
                return Result.Failure<string>($"a sweep is already running since {since.ToLocalTime():HH:mm}; `deskbar.cmd cleanup report` shows the result when it is done");
            sweepingSince = at;
        }

        var repos = KnownRepos(tasks.Board, []).Count;
        _ = Task.Run(() => RunManual(dryRun));
        return Result.Success($"started a cleanup{(dryRun ? " (dry run)" : "")} of {repos} repos; `deskbar.cmd cleanup report` shows the result when it is done");
    }

    // The manual sweep's own task: waits for the gate, sweeps, and records the report (or the failure, as the report).
    async Task RunManual(bool dryRun)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Sweep(null, dryRun).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // A sweep that throws is a bug in here; it is traced and the report says so, rather than staying "running".
            trace?.Invoke($"worktree sweep: failed unexpectedly: {e}");
            Finished($"the sweep failed: {e.Message}", dryRun);
        }
        finally
        {
            gate.Release();
        }
    }

    // Records the end of a sweep: the text `cleanup report` will say, and nothing running any more.
    void Finished(string text, bool dryRun)
    {
        lock (pendingLock)
        {
            lastReport = (text, now(), dryRun);
            sweepingSince = null;
        }
    }

    /// <summary>`cleanup report`: the last finished sweep's report with its time and kind, "a sweep is running since HH:mm", or "no sweep has finished yet".</summary>
    public string Report()
    {
        lock (pendingLock)
            return sweepingSince is { } since ? $"a sweep is running since {since.ToLocalTime():HH:mm}"
                : lastReport is { } last
                    ? $"{(last.DryRun ? "Dry run" : "Sweep")} finished {last.At.ToLocalTime():yyyy-MM-dd HH:mm}.\n{last.Text}"
                    : "no sweep has finished yet";
    }

    /// <summary>The overview's "N worktrees kept for you to judge" line from the latest sweeps, None before any or when nothing is.</summary>
    public Maybe<string> KeptLine() =>
        WorktreeReport.KeptLine(latest.Values.SelectMany(o => o), now());

    public void Dispose()
    {
        disposed = true;
        subscriptions.Dispose();
        triggers.Dispose();
    }

    // --- the automatic path --------------------------------------------------------------------------------------------

    // Records what an automatic request wants (null = every repo) and starts the drain loop unless one already runs. A
    // request that comes in while a sweep runs lands in the pending set and is swept by the loop's next round: one
    // follow-up for any number of requests.
    void Request(IReadOnlyCollection<string>? repos)
    {
        if (disposed) return;
        lock (pendingLock)
        {
            if (repos is null) pendingAll = true;
            else pendingRepos = pendingRepos.Union(repos);
            if (draining) return;
            draining = true;
        }
        _ = Task.Run(Drain);
    }

    // Takes everything pending, sweeps it under the gate, and goes round again while more came in meanwhile.
    async Task Drain()
    {
        while (!disposed)
        {
            (bool All, ImmutableHashSet<string> Repos) take;
            lock (pendingLock)
            {
                take = (pendingAll, pendingRepos);
                pendingAll = false;
                pendingRepos = ImmutableHashSet<string>.Empty;
                if (!take.All && take.Repos.IsEmpty)
                {
                    draining = false;
                    return;
                }
            }

            // Switched off: nothing happens by itself (the pending request is simply dropped, the next tick asks again).
            if (!enabled()) continue;
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // `cleanup report` says "running since" for an automatic sweep too.
                lock (pendingLock)
                    sweepingSince ??= now();
                await Sweep(take.All ? null : take.Repos, dryRun: false).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // A sweep that throws is a bug in here, not a reason to stop the schedule. Traced, and the next tick tries again.
                trace?.Invoke($"worktree sweep: failed unexpectedly: {e}");
                Finished($"the sweep failed: {e.Message}", dryRun: false);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    // --- one sweep -------------------------------------------------------------------------------------------------------

    // One sweep over `only` (repo paths) or, when null, every known repo. The caller holds the gate.
    async Task<IReadOnlyList<WorktreeOutcome>> Sweep(IReadOnlyCollection<string>? only, bool dryRun)
    {
        var clock = Stopwatch.StartNew();
        var board = tasks.Board;
        var found = new ConcurrentBag<string>();
        // Repo keys with a session whose transcript could not be read (review finding 6): its owners are unknown, so
        // every worktree of that repo is kept this sweep.
        var unreadable = new ConcurrentBag<string>();
        var owners = WorktreeOwnership.Owners(board, session => WorkedIn(session, found, unreadable));
        // Report Deskbar-reports#52: the latest use of each worktree by an open task's session, peeks included (a shared
        // mirror is used, never owned, by the open tasks that rely on it). The same cached read of each transcript as above;
        // an unreadable one already keeps every worktree of its repo through `unreadable`.
        var openUse = WorktreeOwnership.OpenUse(board, session => transcriptOf(session).Map(p => Read(p).Used)
            .GetValueOrDefault((IReadOnlyList<(string Root, DateTimeOffset At)>)[]));
        var unknownRepos = unreadable.ToHashSet();
        var agents = liveAgents();

        var repos = (only ?? KnownRepos(board, found))
            .Select(Normalised)
            .DistinctBy(WorktreeOwnership.Key)
            .ToArray();

        // Repo after repo, worktree after worktree: git on one repo does not like to be run in parallel with itself, and
        // the work is bound by git and disk, not by the CPU. A foreach because each step awaits (a lambda would not help).
        var outcomes = new List<WorktreeOutcome>();
        foreach (var repo in repos)
        {
            if (disposed) break;
            var ofRepo = await SweepRepo(repo, owners, openUse, agents,unknownRepos.Contains(WorktreeOwnership.Key(repo)), dryRun).ConfigureAwait(false);
            outcomes.AddRange(ofRepo);
            if (!dryRun)
                lock (pendingLock)
                    latest = latest.SetItem(WorktreeOwnership.Key(repo), ofRepo);
        }

        if (!dryRun) await SayLines(WorktreeReport.ChatLines(outcomes, now())).ConfigureAwait(false);
        trace?.Invoke(WorktreeReport.Summary(outcomes, clock.Elapsed, dryRun));
        // What `cleanup report` will say, for manual and automatic sweeps alike.
        Finished(WorktreeReport.Cli(outcomes, now(), dryRun), dryRun);
        return outcomes;
    }

    static string Normalised(string path) => Path.GetFullPath(path.Replace('/', '\\')).TrimEnd('\\');

    // Every repo a task session worked in: the repo of each session's folder (closed tasks included, as RepoWorkspace does)
    // and the repo of each worktree path found in a transcript. Folders that no longer exist are dropped here.
    static IReadOnlyList<string> KnownRepos(TaskBoard board, IEnumerable<string> foundWorktrees) =>
        board.Tasks.SelectMany(t => t.Sessions).Select(s => s.Folder)
            .Concat(foundWorktrees)
            .Where(f => f.Length > 0)
            .Select(ClaudeStart.RepoOf)
            .Select(Normalised)
            .DistinctBy(WorktreeOwnership.Key)
            .Where(Directory.Exists)
            .ToArray();

    // The worktree roots a session worked in, read from its transcript; cached while the file is unchanged. Roots found are
    // also added to `found` (the repos of worktrees seen in transcripts count as known repos).
    //
    // A transcript that cannot be READ (an IO or access error) is not "owns nothing" (review finding 6): the session's repo
    // key goes into `unreadable` and the sweep keeps every worktree of that repo. A transcript that does not exist is not
    // an error: a session that never wrote one worked nowhere.
    IReadOnlyList<string> WorkedIn(TaskSession session, ConcurrentBag<string> found, ConcurrentBag<string> unreadable)
    {
        var (roots, _, ok) = transcriptOf(session).Map(Read)
            .GetValueOrDefault((Roots: (IReadOnlyList<string>)[], Used: (IReadOnlyList<(string Root, DateTimeOffset At)>)[], Readable: true));
        if (!ok && session.Folder.Length > 0)
            unreadable.Add(WorktreeOwnership.Key(ClaudeStart.RepoOf(session.Folder)));
        roots.ToList().ForEach(found.Add);
        return roots;
    }

    // One read of a transcript gives both what the session OWNS (WorkedIn, its worktree cwds) and what it USED (Used, any
    // cwd or tool-call path in a worktree, with times), cached together.
    (IReadOnlyList<string> Roots, IReadOnlyList<(string Root, DateTimeOffset At)> Used, bool Readable) Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return ([], [], true);
            var file = new FileInfo(path);
            if (workedInCache.TryGetValue(path, out var known) && known.Length == file.Length && known.Written == file.LastWriteTimeUtc)
                return (known.Roots, known.Used, true);
            // Open for sharing: the session that owns the transcript may be writing it. Only lines that name a worktree can
            // matter (the cwd or tool-call path of a line outside one is never kept), so the rest are not parsed. A path in
            // a tool call written with JSON-escaped backslashes still contains the word, so the filter holds for both.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
                if (line.Contains("worktrees", StringComparison.OrdinalIgnoreCase))
                    lines.Add(line);
            var roots = WorktreeOwnership.WorkedIn(lines);
            var used = WorktreeOwnership.Used(lines);
            workedInCache[path] = (file.Length, file.LastWriteTimeUtc, roots, used);
            return (roots, used, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ([], [], false);
        }
    }

    // --- one repo --------------------------------------------------------------------------------------------------------

    async Task<IReadOnlyList<WorktreeOutcome>> SweepRepo(string repo, IReadOnlyDictionary<string, IReadOnlyList<WorktreeOwner>> owners,
        IReadOnlyDictionary<string, WorktreeUse> openUse, IReadOnlyCollection<ClaudeAgent> agents, bool ownersUnknown, bool dryRun)
    {
        // A repo whose folder is gone, or that git does not know, is skipped (a project that was deleted, a plain folder).
        if (!Directory.Exists(repo)) return [];
        var common = await git.Run(repo, "rev-parse", "--git-common-dir").ConfigureAwait(false);
        if (common.IsFailure)
        {
            trace?.Invoke($"worktree sweep: {repo} skipped, git does not answer there: {common.Error}");
            return [];
        }

        // One fetch per repo per sweep, so "merged" is judged against the real origin. A failure (offline) only means the
        // judgement uses the last fetch, which can only make a merge look later, never earlier.
        // `-c credential.interactive=never` (review finding 12): a fetch from a background sweep must fail, not pop a
        // credential prompt in front of Petre. (ClaudeCli cannot add environment variables, so GIT_TERMINAL_PROMPT and
        // GCM_INTERACTIVE are not set; its stdin is closed at once, which already stops a terminal prompt.)
        (await git.Run(repo, "-c", "credential.interactive=never", "fetch", "--quiet", "origin").ConfigureAwait(false))
            .TapError(e => trace?.Invoke($"worktree sweep: {repo}: fetch failed, using what is local: {e}"));
        var defaultBranch = await DefaultBranch(repo).ConfigureAwait(false);

        var listed = await git.Run(repo, "worktree", "list", "--porcelain").ConfigureAwait(false);
        if (listed.IsFailure)
        {
            trace?.Invoke($"worktree sweep: {repo} skipped, worktree list failed: {listed.Error}");
            return [];
        }

        // Only the folders under <repo>\.claude\worktrees\: never the main checkout, never a path elsewhere.
        var prefix = WorktreeOwnership.Key(repo) + @"\.CLAUDE\WORKTREES\";
        var candidates = GitOutput.Worktrees(listed.Value)
            .Where(w => WorktreeOwnership.IsWorktree(w.Path) && WorktreeOwnership.Key(w.Path).StartsWith(prefix, StringComparison.Ordinal))
            .ToArray();

        var outcomes = new List<WorktreeOutcome>();
        foreach (var worktree in candidates)
        {
            if (disposed) break;
            outcomes.Add(await Handle(repo, defaultBranch, worktree, owners, openUse, agents,ownersUnknown, dryRun).ConfigureAwait(false));
        }
        return outcomes;
    }

    // origin/HEAD says which branch is the default; without it, main when origin/main exists, else master.
    async Task<string> DefaultBranch(string repo) =>
        (await git.Run(repo, "symbolic-ref", "refs/remotes/origin/HEAD").ConfigureAwait(false)) is { IsSuccess: true } symbolic
        && GitOutput.DefaultBranch(symbolic.Value) is { HasValue: true } named
            ? named.Value
            : (await git.Run(repo, "rev-parse", "--verify", "--quiet", "refs/remotes/origin/main").ConfigureAwait(false)).IsSuccess
                ? "main"
                : "master";

    // --- one worktree ----------------------------------------------------------------------------------------------------

    // Gathers the facts in stages, cheapest first, judging after each: a worktree an earlier rule already keeps never pays
    // for the dearer facts (git status in a big tree, the gh call, the process scan). The order of Judge's rules is the
    // order of the stages, so stopping early gives the same reason the full set of facts would.
    async Task<WorktreeOutcome> Handle(string repo, string defaultBranch, GitWorktree worktree,
        IReadOnlyDictionary<string, IReadOnlyList<WorktreeOwner>> owners, IReadOnlyDictionary<string, WorktreeUse> openUse,
        IReadOnlyCollection<ClaudeAgent> agents, bool ownersUnknown, bool dryRun)
    {
        var path = worktree.Path.Replace('/', '\\');
        var used = WorktreeOwnership.OpenUseOf(openUse, path);
        var at = now();
        // OwnersOf, not a plain key lookup: owner keys stop at the first folder under worktrees\, git may list a nested
        // name (review finding 7).
        var owned = WorktreeOwnership.OwnersOf(owners, path);

        // The outcome for a worktree whose facts could not be gathered: minimal facts, and the verdict is a Keep.
        WorktreeOutcome Unjudged(string reason) =>
            Kept(new WorktreeFacts(path, repo, worktree.Branch, worktree.Locked, false, owned, false, Maybe<DateTimeOffset>.None,
                Maybe<DateTimeOffset>.None, [], false, [], at), new WorktreeVerdict.Keep(reason));

        try
        {
            var (reflog, gitDirFound) = ReflogMoved(path);
            // Fail closed (findings 6 and 8): an unreadable transcript in this repo means an owner may be missing, and a
            // worktree with no owner whose git folder cannot be found has no reflog to say it is quiet. Reading None as
            // "quiet" there would remove a worktree somebody may be working in.
            var doubt = ownersUnknown ? Maybe<string>.From("could not read a session's transcript")
                : owned.Count == 0 && !gitDirFound ? Maybe<string>.From("could not read its git folder")
                : Maybe<string>.None;

            // Stage 0: what needs no git. RealChanges, OnDefaultBranch and Processes hold their "all clear" values for now.
            var facts = new WorktreeFacts(path, repo, worktree.Branch, worktree.Locked, DeskbarRunsHere(path), owned,
                LiveSessionThere(path, owned, agents), OtherActivity(path, owned), reflog, [], true, [],
                Directory.Exists(path) ? Directory.GetCreationTimeUtc(path) : at) { Doubt = doubt, OpenUse = used };
            if (WorktreeSweep.Judge(facts, at) is WorktreeVerdict.Keep keep0) return Kept(facts, keep0);

            // Stage 1: uncommitted work. A failing git status keeps it (it may be a folder that is gone or damaged).
            var status = await git.Run(path, "status", "--porcelain=v1", "-uall").ConfigureAwait(false);
            if (status.IsFailure) return Kept(facts, new WorktreeVerdict.Keep($"git status failed: {status.Error}"));
            facts = facts with { RealChanges = GitOutput.RealChanges(status.Value, EmptyFileIn(path)) };
            if (WorktreeSweep.Judge(facts, at) is WorktreeVerdict.Keep keep1) return Kept(facts, keep1);

            // Stage 1b: ignored files (finding 10). `git worktree remove --force` deletes them, and a `.env` is the only
            // copy of itself. Without -uall, so an ignored folder (bin/, node_modules/) is one `!!` line, not every file.
            var ignored = await git.Run(path, "status", "--ignored", "--porcelain=v1").ConfigureAwait(false);
            if (ignored.IsFailure) return Kept(facts, new WorktreeVerdict.Keep($"git status failed: {ignored.Error}"));
            facts = facts with { IgnoredFiles = GitOutput.IgnoredThatMatter(ignored.Value) };
            if (WorktreeSweep.Judge(facts, at) is WorktreeVerdict.Keep keep1b) return Kept(facts, keep1b);

            // Stage 2: is its work on the default branch.
            facts = facts with { OnDefaultBranch = await OnDefaultBranch(repo, defaultBranch, path, worktree.Branch).ConfigureAwait(false) };
            if (WorktreeSweep.Judge(facts, at) is WorktreeVerdict.Keep keep2) return Kept(facts, keep2);

            // Stage 3: what runs from it. Only now, since the scan walks every process on the machine.
            facts = facts with { Processes = processesIn(path) };
            var verdict = WorktreeSweep.Judge(facts, at);
            return verdict is WorktreeVerdict.Remove remove && !dryRun
                ? await Remove(facts, remove, defaultBranch).ConfigureAwait(false)
                : new WorktreeOutcome(facts, verdict, Maybe<string>.None, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Reading the folder failed (a path too long, a denied folder): keep it, say why.
            return Unjudged($"could not read it: {e.Message}");
        }
        catch (Exception e)
        {
            // Anything else unexpected is this worktree's problem only (finding 3): traced, kept as "failed", and the
            // sweep goes on to the next worktree instead of aborting every repo after it.
            trace?.Invoke($"worktree sweep: {path}: failed unexpectedly: {e}");
            return Unjudged($"failed: {e.Message}");
        }
    }

    static WorktreeOutcome Kept(WorktreeFacts facts, WorktreeVerdict.Keep keep) => new(facts, keep, Maybe<string>.None, 0);

    static bool Under(string folder, string root) =>
        WorktreeOwnership.Key(folder) is var key && WorktreeOwnership.Key(root) is var rootKey
        && (key == rootKey || key.StartsWith(rootKey + "\\", StringComparison.Ordinal));

    // Deskbar's own exe runs from a folder in it (a test build Petre runs): removing it would pull the app out from under itself.
    bool DeskbarRunsHere(string path) => deskbarFolders.Any(f => Under(f, path));

    // A row of the latest `claude agents` list WITH a process whose cwd is the worktree or inside it. A row without a
    // process is a stopped or finished session and does not count. Also live (review finding 5): a row with a process whose
    // session is one of the OWNERS' sessions. Task sessions start at the repo root, so their cwd is not the worktree
    // even while they are working in it.
    static bool LiveSessionThere(string path, IReadOnlyList<WorktreeOwner> owned, IReadOnlyCollection<ClaudeAgent> agents) =>
        owned.SelectMany(o => o.SessionIds).ToHashSet(StringComparer.OrdinalIgnoreCase) is var theirs
        && agents.Any(a => a.HasProcess
            && ((a.Folder.Length > 0 && Under(a.Folder, path)) || theirs.Contains(a.SessionId)));

    // The newest write of a transcript in the worktree's project folder that is not one of the owners' own sessions.
    Maybe<DateTimeOffset> OtherActivity(string path, IReadOnlyList<WorktreeOwner> owned)
    {
        var project = Path.Combine(claudeHome, "projects", ClaudeTranscript.Encode(path));
        if (!Directory.Exists(project)) return Maybe<DateTimeOffset>.None;
        var theirs = owned.SelectMany(o => o.SessionIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new DirectoryInfo(project).EnumerateFiles("*.jsonl")
            .Where(f => !theirs.Contains(Path.GetFileNameWithoutExtension(f.Name)))
            .Select(f => (DateTimeOffset?)new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero))
            .OrderByDescending(t => t)
            .FirstOrDefault() is { } newest
            ? newest
            : Maybe<DateTimeOffset>.None;
    }

    // When the worktree's HEAD last moved: the write time of <git dir>\logs\HEAD, where the worktree's `.git` FILE says the
    // git dir is (`gitdir: <common>\worktrees\<id>`). Found says whether the file could be located at all: a missing `.git`
    // file or reflog is NOT "the branch is quiet" (review finding 8), so the caller keeps a worktree with no owner when it
    // is false. A relative `gitdir:` (git can write one) is resolved against the worktree folder, not the process's cwd.
    static (Maybe<DateTimeOffset> Moved, bool Found) ReflogMoved(string path)
    {
        var dotGit = Path.Combine(path, ".git");
        if (!File.Exists(dotGit)) return (Maybe<DateTimeOffset>.None, false);
        var gitdir = File.ReadLines(dotGit).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.Ordinal))?["gitdir:".Length..].Trim();
        var log = gitdir is { Length: > 0 } ? Path.GetFullPath(Path.Combine(path, gitdir.Replace('/', '\\'), "logs", "HEAD")) : "";
        return log.Length > 0 && File.Exists(log)
            ? (new DateTimeOffset(File.GetLastWriteTimeUtc(log), TimeSpan.Zero), true)
            : (Maybe<DateTimeOffset>.None, false);
    }

    // Work on the default branch: `git cherry` shows no `+` (rebase merges and an empty branch), or a merged pull request's
    // head contains HEAD (squash merges). Anything that fails is "not there": the worktree is kept.
    async Task<bool> OnDefaultBranch(string repo, string defaultBranch, string path, Maybe<string> branch)
    {
        var cherry = await git.Run(path, "cherry", $"origin/{defaultBranch}", "HEAD").ConfigureAwait(false);
        if (cherry.IsSuccess && GitOutput.CherryClean(cherry.Value)) return true;
        if (branch.HasNoValue) return false;

        var heads = await mergedHeads(repo, branch.Value).ConfigureAwait(false);
        if (heads.IsFailure) return false;
        foreach (var (number, sha) in heads.Value)
        {
            // A merged pull request alone is not enough: a commit pushed after the merge would be lost. The local HEAD must
            // be that head commit or an ancestor of it. The head may not be local (a squash merge deletes nothing locally,
            // but a fresh clone has never seen it), so it is fetched from refs/pull/<n>/head first.
            var have = await git.Run(path, "cat-file", "-e", $"{sha}^{{commit}}").ConfigureAwait(false);
            if (have.IsFailure)
                (await git.Run(path, "-c", "credential.interactive=never", "fetch", "--quiet", "origin", $"pull/{number}/head").ConfigureAwait(false)).TapError(_ => { });
            if ((await git.Run(path, "merge-base", "--is-ancestor", "HEAD", sha).ConfigureAwait(false)).IsSuccess) return true;
        }
        return false;
    }

    // --- removing --------------------------------------------------------------------------------------------------------

    // The real removal: end helpers, measure, move sessions to the repo (UI thread), git worktree remove, branch -D, prune.
    // A failing step becomes the outcome's RemoveError (the worktree counts as kept) and the sweep goes on; prune runs anyway,
    // since it tidies git's entry when the folder is already gone.
    async Task<WorktreeOutcome> Remove(WorktreeFacts facts, WorktreeVerdict.Remove verdict, string defaultBranch)
    {
        endProcesses(verdict.EndFirst);
        var bytes = SizeOf(facts.Path);

        // LOOK AGAIN, right before removing (review finding 9). The facts are minutes old by now (the gh call, the process
        // scan, the size count of a huge tree), and a session that was only idle can have written a file since. Anything
        // real that appeared keeps the worktree, with Judge's own wording.
        var again = await git.Run(facts.Path, "status", "--porcelain=v1", "-uall").ConfigureAwait(false);
        if (again.IsFailure) return Kept(facts, new WorktreeVerdict.Keep($"git status failed: {again.Error}"));
        var fresh = facts with { RealChanges = GitOutput.RealChanges(again.Value, EmptyFileIn(facts.Path)) };
        if (WorktreeSweep.Judge(fresh, now()) is WorktreeVerdict.Keep appeared) return Kept(fresh, appeared);

        // The default branch (and main, master) is never deleted (finding 4). A worktree checked out on it is removed, and
        // its line then names only the worktree: Branch goes None in the outcome's facts.
        var deleteBranch = facts.Branch.Where(b => !GitOutput.IsProtectedBranch(b, defaultBranch));
        if (facts.Branch.HasValue && deleteBranch.HasNoValue)
            facts = facts with { Branch = Maybe<string>.None };
        try
        {
            // Before the removal, so a removal that fails half way still leaves a session pointing at the repo, which resumes.
            await OnUi(() => tasks.Refolder(facts.Path, facts.Repo)).ConfigureAwait(false);
        }
        // ArgumentException too (report Deskbar-reports#164): a path the board's sessions carry that Path cannot take used to
        // escape this catch and abandon the removal as "failed unexpectedly". Key now takes an empty folder, but a bad
        // path of another shape should still end here, with the sessions named as the step that failed.
        catch (Exception e) when (e is TimeoutException or InvalidOperationException or ArgumentException)
        {
            return new WorktreeOutcome(facts, verdict, $"the sessions could not be moved to the repo: {e.Message}", bytes);
        }

        // Ten minutes, not GitCli's minute (finding 11): deleting a folder of gigabytes of build output is honestly slow.
        var error = (await git.Run(facts.Repo, RemoveTimeout, "worktree", "remove", "--force", facts.Path).ConfigureAwait(false)).Match(_ => Maybe<string>.None, e => Maybe<string>.From(e));
        if (error.HasNoValue && deleteBranch.HasValue)
            error = (await git.Run(facts.Repo, "branch", "-D", deleteBranch.Value).ConfigureAwait(false)).Match(_ => Maybe<string>.None, e => Maybe<string>.From(e));
        // Prune runs after a failed remove too (finding 11): a remove that timed out or half deleted the folder leaves git's
        // entry behind, and prune tidies the one whose folder is gone.
        (await git.Run(facts.Repo, "worktree", "prune").ConfigureAwait(false)).TapError(e => trace?.Invoke($"worktree sweep: prune in {facts.Repo} failed: {e}"));
        return new WorktreeOutcome(facts, verdict, error, bytes);
    }

    // The check GitOutput.RealChanges uses to let an empty untracked file go (redirect leftovers such as `From`): true when
    // the path, relative to the worktree with git's forward slashes, is a file that exists and has no bytes. A folder, a
    // missing file or one that cannot be read answers false, so it still counts as a change (fail closed).
    static Func<string, bool> EmptyFileIn(string worktree) => relative =>
    {
        try
        {
            var file = new FileInfo(Path.Combine(worktree, relative.Replace('/', Path.DirectorySeparatorChar)));
            return file.Exists && file.Length == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    };

    // Sum of file lengths under a folder. Junctions and symlinks are not followed (a linked node_modules would count twice
    // or loop), unreadable folders are skipped, and a folder that vanishes mid-count just counts what was there.
    static long SizeOf(string path)
    {
        try
        {
            return new DirectoryInfo(path)
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Sum(f => f.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    // --- the UI thread ---------------------------------------------------------------------------------------------------

    // Runs an action on the UI thread and waits for it. With an immediate scheduler (tests) it runs inline.
    async Task OnUi(Action action)
    {
        var done = new TaskCompletionSource();
        ui.Schedule(() =>
        {
            try
            {
                action();
                done.SetResult();
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        await done.Task.WaitAsync(UiWait).ConfigureAwait(false);
    }

    // One chat line per owning task, said as Deskbar's own note on the UI thread.
    async Task SayLines(IReadOnlyList<(Guid TaskId, string Text)> lines)
    {
        try
        {
            await OnUi(() => lines.ToList().ForEach(line =>
                tasks.Note(line.TaskId, line.Text).TapError(e => trace?.Invoke($"worktree sweep: no comment on {line.TaskId}: {e}")))).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or InvalidOperationException)
        {
            trace?.Invoke($"worktree sweep: the chat lines were not said: {e.Message}");
        }
    }
}
