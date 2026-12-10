using System.Collections.Concurrent;
using System.IO;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Persistence;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Claude;

namespace Deskbar.App.Remote;

// THE SERVER RUNS SESSIONS FOR THE PAIRED CLIENT (remote sessions step 3, plan
// docs/superpowers/plans/2026-12-10-remote-sessions-step3.md, PR B; design docs/superpowers/specs/2026-12-07-remote-sessions-design.md).
//
// The client sends StartHosted for a task; this PC finds or makes its own clone of the task's repo under its work root,
// a worktree on the task's branch when the client's folder was one, trusts the folder, and runs `claude` there with the
// arguments the client built. After every poll of `claude agents` it sends HostedRows, every record it keeps, so the
// client sees starting, running, ended and refused.
//
// The start is idempotent by task id (plan, R2): the record is written as starting before any work, so the client's
// re-sends find it and change nothing; an ended or refused record is replaced by a new start. Nothing here answers a
// StartHosted directly: the rows are the answer.
//
// A hosted session has no task on this PC. It is known by its ids, never its folder (R4), and HostedFor/IsHosted let
// the hooks, the pipe's task commands and the keeper leave it alone until step 4 connects it to its task on the client.
//
// Threads: StartHosted arrives on the link's pool thread and is handed to the pool at once (IRemoteLink.FromClient).
// The book is guarded by gate; git and claude run outside it. Git work is serialised per clone folder.
public sealed class RemoteHosting : IDisposable
{
    // A first clone of a big repo over a slow link honestly takes minutes; fetch and the rest are quicker.
    static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(10);
    static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(3);
    // `claude --bg` returns once the job is spawned; ClaudeSessions allows 30 s for the same call, this a little more.
    static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    // How long a hook from a session this PC does not know yet waits for a launch in flight to name it (HostedFor).
    static readonly TimeSpan LaunchWait = TimeSpan.FromSeconds(8);
    // How deep under the work root clones are looked for: <root>\<owner>\<repo> is two, a client path may add one.
    const int ScanDepth = 3;

    readonly WorkspaceManager manager;
    readonly IRemoteLink link;
    readonly IClaudeCli claude;
    readonly IGit git;
    readonly Func<Maybe<string>> busyHold;
    readonly Action<string> trace;
    readonly string path;
    readonly object gate = new();
    readonly ConcurrentDictionary<string, SemaphoreSlim> cloneLocks = new(StringComparer.OrdinalIgnoreCase);
    readonly CompositeDisposable subscriptions = new();
    HostedBook book;
    // `claude --bg` calls running now: while one is, a hook from an unknown session may be its session (HostedFor).
    int launching;

    /// <param name="stateFolder">The remote state folder (…\Deskbar\remote); the records are kept in hosted.json there.</param>
    /// <param name="live">Each successful poll of `claude agents` on this PC (ClaudeSessions.Live).</param>
    /// <param name="busyHold">The machine-busy hold's reason while it holds (ClaudeSessions.BusyHold).</param>
    public RemoteHosting(WorkspaceManager manager, IRemoteLink link, IClaudeCli claude, IGit git, string stateFolder,
        IObservable<IReadOnlyCollection<ClaudeAgent>> live, Func<Maybe<string>> busyHold, Action<string> trace)
    {
        this.manager = manager;
        this.link = link;
        this.claude = claude;
        this.git = git;
        this.busyHold = busyHold;
        this.trace = trace;
        path = Path.Combine(stateFolder, "hosted.json");
        book = Load(path, trace);

        subscriptions.Add(link.FromClient.OfType<StartHosted>()
            .Subscribe(start => _ = Task.Run(() => Start(start))));
        subscriptions.Add(live.Subscribe(Polled));
    }

    /// <summary>The paired client's name when this PC hosts the session with this id (TaskSessionCommands.HostedFor).</summary>
    public Maybe<string> HostedFor(string sessionId)
    {
        // A hook can come from a hosted session before `claude --bg` has returned its short id. Only then, and only while
        // a launch is in flight, the answer waits for it, bounded; every other session is answered at once.
        if (!Known(sessionId) && Volatile.Read(ref launching) > 0)
            SpinWait.SpinUntil(() => Volatile.Read(ref launching) == 0 || Known(sessionId), LaunchWait);
        return Known(sessionId) ? (link.Server.PeerMachine ?? "the paired PC") : Maybe<string>.None;
    }

    /// <summary>Whether a listed session is one this PC hosts (the keeper's adoption exclusion).</summary>
    public bool IsHosted(ClaudeAgent agent) =>
        Book.IsHosted(agent.SessionId, agent.ShortId.GetValueOrDefault());

    bool Known(string sessionId) => Book.IsHosted(sessionId, null);

    HostedBook Book
    {
        get { lock (gate) return book; }
    }

    // ---- a start ----

    async Task Start(StartHosted start)
    {
        try
        {
            if (!Record(start)) return;
            await SendRows().ConfigureAwait(false);
            var outcome = await Run(start).ConfigureAwait(false);
            Change(start.TaskId, s => outcome.Match(
                ran => s with { State = HostedState.Running, ShortId = ran.ShortId, Folder = ran.Folder, Problem = null, Since = DateTimeOffset.Now },
                problem => s with { State = HostedState.Refused, Problem = problem, Since = DateTimeOffset.Now }));
            trace($"remote hosting: {start.TaskId} {(outcome.IsSuccess ? $"running as {outcome.Value.ShortId} in {outcome.Value.Folder}" : $"refused: {outcome.Error}")}");
        }
        catch (Exception e)
        {
            // Not expected (every step returns a Result), but a start must never stay "starting" for the client.
            trace($"remote hosting: {start.TaskId} start failed: {e}");
            Change(start.TaskId, s => s with { State = HostedState.Refused, Problem = $"The start failed on the server: {e.Message}", Since = DateTimeOffset.Now });
        }
        await SendRows().ConfigureAwait(false);
    }

    // Writes the start's record before any work, or leaves a live record alone. Whether there is work to do. A start the
    // settings or the machine refuse is recorded as refused with the reason, so the client shows it.
    bool Record(StartHosted start)
    {
        lock (gate)
        {
            if (!book.WantsStart(start.TaskId)) return false;
            var refusal = Refusal(start);
            book = book.With(new HostedSession(start.TaskId, refusal.HasValue ? HostedState.Refused : HostedState.Starting,
                null, null, "", start.Title, refusal.GetValueOrDefault(), DateTimeOffset.Now));
            Save();
            return refusal.HasNoValue;
        }
    }

    Maybe<string> Refusal(StartHosted start) =>
        !manager.State.RemoteServer ? "This PC no longer runs sessions for another PC."
        : string.IsNullOrWhiteSpace(manager.State.RemoteWorkRoot) ? "This PC has no folder for repos set (remote work-root)."
        : !Directory.Exists(manager.State.RemoteWorkRoot) ? $"The folder for repos, {manager.State.RemoteWorkRoot}, does not exist on this PC."
        : !manager.State.ClaudeTasksInEffect ? "Claude tasks are off on this PC."
        // A background start is what this runs; its short id is read from what `claude --bg` prints.
        : start.Arguments.FirstOrDefault() != "--bg" ? "The start is not a background session start."
        : busyHold().Map(reason => $"This PC is busy now ({reason}); the start is tried again later.");

    sealed record Ran(string Folder, string ShortId);

    async Task<Result<Ran>> Run(StartHosted start)
    {
        var root = Path.GetFullPath(manager.State.RemoteWorkRoot!);
        var plan = HostedClones.Resolve(root, start.Folder, Clones(root), p => Directory.Exists(p) || File.Exists(p));
        if (plan.IsFailure) return Result.Failure<Ran>(plan.Error);

        var cloneLock = cloneLocks.GetOrAdd(plan.Value.CloneFolder, _ => new SemaphoreSlim(1, 1));
        await cloneLock.WaitAsync().ConfigureAwait(false);
        Result<string> folder;
        try
        {
            folder = await Prepare(plan.Value, start.TaskId).ConfigureAwait(false);
        }
        finally
        {
            cloneLock.Release();
        }
        if (folder.IsFailure) return Result.Failure<Ran>(folder.Error);

        // Claude Code refuses `--bg` in a folder it was never told to trust (spike notes, 2026-12-10). A failure here is
        // only traced: the start then fails with Claude's own words, which say more than ours would.
        ClaudeTrustFile.Accept(ClaudeTrustFile.DefaultPath, folder.Value).TapError(e => trace($"remote hosting: trust {folder.Value}: {e}"));

        Interlocked.Increment(ref launching);
        try
        {
            var started = await claude.Run(start.Arguments, folder.Value, StartTimeout).ConfigureAwait(false);
            // The same retry a local start makes (ClaudeStart.BypassRefused): this PC may never have accepted the disclaimer.
            if (started.IsFailure && start.Arguments.Contains(ClaudeStart.BypassInCycle) && ClaudeStart.BypassRefused(started.Error))
                started = await claude.Run(ClaudeStart.WithoutBypass(start.Arguments), folder.Value, StartTimeout).ConfigureAwait(false);
            // The short id goes into the book before launching drops, so a hook waiting in HostedFor finds it.
            return started
                .Bind(stdout => ClaudeAgents.ShortIdFromStart(stdout).ToResult($"claude started but printed no session id: {stdout}"))
                .Map(shortId => new Ran(folder.Value, shortId))
                .Tap(ran => Change(start.TaskId, s => s with { ShortId = ran.ShortId, Folder = ran.Folder }));
        }
        finally
        {
            Interlocked.Decrement(ref launching);
        }
    }

    // The clone made or brought up to date, and for a branch its worktree; the folder to start in.
    async Task<Result<string>> Prepare(HostedClones.Plan plan, Guid taskId)
    {
        var clone = plan.CloneFolder;
        if (plan.CloneFirst)
        {
            var parent = Path.GetDirectoryName(clone)!;
            Directory.CreateDirectory(parent);
            var cloned = await git.Run(parent, CloneTimeout, "clone", "--", plan.CloneUrl, clone).ConfigureAwait(false);
            if (cloned.IsFailure) return Result.Failure<string>($"git clone {plan.CloneUrl} failed: {cloned.Error}");
        }
        else
        {
            var fetched = await git.Run(clone, FetchTimeout, "fetch", "--prune", "origin").ConfigureAwait(false);
            if (fetched.IsFailure) return Result.Failure<string>($"git fetch in {clone} failed: {fetched.Error}");
        }
        // The main checkout is started in as it is: the person may be working in it, so it is fetched, never moved.
        if (!plan.Worktree.TryGetValue(out var worktree)) return clone;
        var (branch, folder) = worktree;
        var remote = $"refs/remotes/origin/{branch}";

        if ((await git.Run(clone, "rev-parse", "--verify", "--quiet", remote).ConfigureAwait(false)).IsFailure)
            return Result.Failure<string>($"origin has no branch {branch}: push it from the other PC first.");

        if (Directory.Exists(folder))
        {
            // A worktree from an earlier start is used again only while nothing else is in it (plan, R10).
            if (Book.Sessions.Any(s => s.TaskId != taskId && s.State is HostedState.Starting or HostedState.Running
                    && string.Equals(s.Folder, folder, StringComparison.OrdinalIgnoreCase)))
                return Result.Failure<string>($"{folder} is in use by another hosted session.");
            var status = await git.Run(folder, "status", "--porcelain").ConfigureAwait(false);
            if (status.IsFailure) return Result.Failure<string>($"git status in {folder} failed: {status.Error}");
            if (status.Value.Length > 0) return Result.Failure<string>($"{folder} has changes nobody committed; clean it up on this PC first.");
            var forward = await git.Run(folder, "merge", "--ff-only", remote).ConfigureAwait(false);
            return forward.IsSuccess ? folder : Result.Failure<string>($"{folder} cannot be brought up to origin/{branch}: {forward.Error}");
        }

        // A branch of that name on this PC is reset to origin's only when that loses nothing: it must be behind or equal.
        var local = $"refs/heads/{branch}";
        if ((await git.Run(clone, "rev-parse", "--verify", "--quiet", local).ConfigureAwait(false)).IsSuccess
            && (await git.Run(clone, "merge-base", "--is-ancestor", local, remote).ConfigureAwait(false)).IsFailure)
            return Result.Failure<string>($"This PC's branch {branch} has commits origin lacks; push or drop them on this PC first.");

        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        var added = await git.Run(clone, FetchTimeout, "worktree", "add", "--track", "-B", branch, folder, remote).ConfigureAwait(false);
        return added.IsSuccess ? folder : Result.Failure<string>($"git worktree add for {branch} failed: {added.Error}");
    }

    // The clones under the root, read from their .git\config files (no process per folder), a few levels deep. A clone is
    // not looked into, nor a hidden folder.
    static IReadOnlyCollection<HostedClones.Clone> Clones(string root)
    {
        IEnumerable<HostedClones.Clone> Under(string folder, int depth)
        {
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(folder).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                yield break;
            }
            foreach (var child in children.Where(c => !Path.GetFileName(c).StartsWith('.')))
            {
                if (Directory.Exists(Path.Combine(child, ".git")))
                {
                    if (GitOrigin.OfFolder(child).TryGetValue(out var repo)) yield return new HostedClones.Clone(child, repo);
                }
                else if (depth > 1)
                    foreach (var below in Under(child, depth - 1)) yield return below;
            }
        }
        return Under(root, ScanDepth).ToList();
    }

    // ---- rows ----

    // After every poll: running records learn their session id and busy state or end, stuck starts are refused, old
    // records go; then the client is sent every record.
    void Polled(IReadOnlyCollection<ClaudeAgent> agents)
    {
        var listed = agents.Select(a => (ShortId: a.ShortId.GetValueOrDefault(), a.SessionId, a.Busy)).ToList();
        lock (gate)
        {
            var next = book.Seen(listed, DateTimeOffset.Now);
            if (next != book)
            {
                book = next;
                Save();
            }
        }
        _ = SendRows();
    }

    async Task SendRows()
    {
        if (link.Server.State != LinkState.Connected) return;
        var sent = await link.ToClient(Book.Rows()).ConfigureAwait(false);
        if (sent.IsFailure) trace($"remote hosting: rows not sent: {sent.Error}");
    }

    void Change(Guid taskId, Func<HostedSession, HostedSession> f)
    {
        lock (gate)
        {
            book = book.Change(taskId, f);
            Save();
        }
    }

    // ---- the file ----

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // Under gate. A failed write is traced and the book kept in memory: the next change writes it again.
    void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            DurableFile.Write(path, JsonSerializer.Serialize(book, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"remote hosting: {path} not written: {e.Message}");
        }
    }

    static HostedBook Load(string path, Action<string> trace)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<HostedBook>(File.ReadAllText(path), Json) ?? HostedBook.Empty : HostedBook.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            trace($"remote hosting: {path} not read, starting empty: {e.Message}");
            return HostedBook.Empty;
        }
    }

    public void Dispose() => subscriptions.Dispose();
}
