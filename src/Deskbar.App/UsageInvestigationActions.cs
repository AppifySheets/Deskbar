using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE USAGE INVESTIGATOR, THE APP'S HALF (step 2 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, sections 4 to
// 6). Core holds the rules (UsageInvestigations: the cooldown, the alert's gate; UsageInvestigator: the folder, the start
// arguments, the brief; UsageDigest: the tables). This class joins them to the pieces that act:
//
//   1. A TRIP. Until the alarm of the design's section 2 is built, the only trip is `usage investigate [<note>]` from the
//      pipe (Investigate). UsageInvestigations.Decide says what it does: a Deskbar line on the open investigation's task,
//      nothing (too soon), or a new investigation, with a session (Start) or, past the day's cap, the digest alone.
//   2. A NEW INVESTIGATION. Its task is added at once in the "Deskbar" workspace (none when no workspace is called that),
//      assigned to Claude and titled after the signal (UsageInvestigations.Title), and its record stored in state.json
//      (AppState.UsageInvestigations), so the reply can name it and a second trip finds it open. Then, off the UI thread,
//      every transcript written since the five-hour window began is read (subagents' files under their session), each
//      call is given the road that woke its turn from the wake ledger (UsageDigest.CallsOf), and the digest's markdown is
//      written as Deskbar's FIRST line on the task. Only then does the session start, so its first `task show` finds it.
//   3. THE SESSION. `claude --bg` in <state dir>\usage-investigator with UsageInvestigator.StartArguments (the model by
//      `usage-investigator-model`, dontAsk with the spec's allow list) and the brief as its first message, through
//      ClaudeSessions.StartInvestigator, which joins it to the task and records usage-investigation in the wake ledger.
//      An untrusted folder (every machine's first start) gets the trust offer the manager's start gets.
//   4. THE STOP (Tick, on every sessions poll; the rule is UsageInvestigations.Ticked). Once the investigation's task waits
//      on the user (its `task ask` is up) and its session is listed with a process and idle in every read for a minute
//      (SessionKeeper.StopAfter, so `usage alert` after the ask is not cut off), Deskbar stops it with `claude stop`: a
//      question can wait hours, and an idle background session holds a process for nothing. While it rests so, the keeper
//      does not resume it (UsageInvestigations.Resting, passed to ClaudeSessions as `leaveAlone`). Petre's answer resumes
//      it by the comment roads like any task session, and a later question is stopped the same way. Each stop traces what
//      the session has cost so far (tokens and dollars from its transcript), so an investigation's own price is on record.
//   5. THE ALERT is not here: `usage alert` arrives on the pipe (RemoteControl.Usage.cs) and goes to ManagerActions.Alert.
//
// THREADS. Investigate runs on the UI thread (the pipe's requests run there) and Tick on `scheduler`, the UI thread in the
// app, so the board and the state are only touched there. The transcripts are read on the task pool and the answer
// brought back with ObserveOn.
public sealed class UsageInvestigationActions : IDisposable
{
    /// <summary>The workspace an investigation's task is added in, by name (no such workspace: the task has none).</summary>
    public const string WorkspaceName = "Deskbar";

    readonly WorkspaceManager manager;
    readonly TaskService tasks;
    readonly ClaudeSessions sessions;
    readonly ClaudeTaskActions actions;
    readonly Func<IReadOnlyList<WakeEntry>> wakeEntries;
    readonly IScheduler scheduler;
    readonly Action<string>? trace;
    readonly TimeZoneInfo zone;

    // The investigator's own folder, the shim as its allow rules and brief name it (ManagerActions.ShimCommand: forward
    // slashes, 8.3 or quoted when the path has a space), and Claude Code's projects folder, where the transcripts are.
    readonly string folder;
    readonly string shim;
    readonly string projectsDir;

    // The digests being gathered and the starts in flight, ended on Dispose; the tick's subscription; the stops in flight,
    // by session id, so a slow `claude stop` is not issued again by the next tick.
    readonly CompositeDisposable running = new();
    readonly SerialDisposable ticks = new();
    readonly HashSet<string> stopping = new(StringComparer.OrdinalIgnoreCase);

    // When each listed session was first seen idle in an unbroken run of reads (Tick), for the minute a stop waits.
    IReadOnlyDictionary<string, DateTimeOffset> idleSince = new Dictionary<string, DateTimeOffset>();

    /// <param name="stateDir">Deskbar's state folder (AppPaths.NewStateDir); the investigator's folder goes under it.</param>
    /// <param name="shimPath">The `deskbar.cmd` ControlCommandLine.WriteShim writes in the state folder.</param>
    /// <param name="claudeHome">The folder holding Claude Code's `projects`, normally %USERPROFILE%\.claude.</param>
    /// <param name="wakeEntries">The wake ledger's entries now (WakeLog.Entries), for each call's cause.</param>
    /// <param name="scheduler">Where answers land and the tick runs: the UI thread in the app.</param>
    /// <param name="shortPath">The 8.3 short form of a path (ShortPath.Of), for a shim path with a space.</param>
    public UsageInvestigationActions(WorkspaceManager manager, TaskService tasks, ClaudeSessions sessions, ClaudeTaskActions actions,
        string stateDir, string shimPath, string claudeHome, Func<IReadOnlyList<WakeEntry>> wakeEntries, IScheduler scheduler,
        Action<string>? trace = null, Func<string, string>? shortPath = null, TimeZoneInfo? zone = null)
    {
        this.manager = manager;
        this.tasks = tasks;
        this.sessions = sessions;
        this.actions = actions;
        this.wakeEntries = wakeEntries;
        this.scheduler = scheduler;
        this.trace = trace;
        this.zone = zone ?? TimeZoneInfo.Local;
        folder = UsageInvestigator.FolderIn(stateDir);
        shim = ManagerActions.ShimCommand(shimPath, shortPath ?? Deskbar.Windows.Control.ShortPath.Of);
        projectsDir = Path.Combine(claudeHome, "projects");
        ticks.Disposable = sessions.Live.ObserveOn(scheduler).Subscribe(Tick,
            error => trace?.Invoke($"usage investigator: ticks stopped by {error.Message}"));
    }

    /// <summary>
    /// `usage investigate [<note>]`: a trip by hand (UsageTrip.Manual, the note as its summary), decided by the cooldown
    /// and answered at once with what Deskbar does about it. The digest and the session follow off the pipe's thread.
    /// Called on the UI thread.
    /// </summary>
    public Result<string> Investigate(string note) =>
        Trip(new UsageTrip(scheduler.Now, UsageTrip.Manual, note.Length > 0 ? note : "asked for by hand"));

    /// <summary>
    /// Any trip, decided by the cooldown (UsageInvestigations.Decide) and carried out: a line on the open investigation,
    /// nothing, or a new investigation with its digest and, under the day's cap, its session. The way in for the alarm of
    /// the design's section 2 (a later step) as well as for `usage investigate`. Called on the UI thread; the answer says
    /// what Deskbar did, in a line.
    /// </summary>
    public Result<string> Trip(UsageTrip trip)
    {
        var past = UsageInvestigations.Kept(manager.State.UsageInvestigations ?? [], trip.At);
        return UsageInvestigations.Decide(past, tasks.Board, trip, manager.State.UsageInvestigationsPerDayInEffect, zone) switch
        {
            // One investigation at a time: the open one hears about the new trip, nothing else starts.
            InvestigationStep.AddLine add => tasks.Note(add.TaskId, UsageInvestigations.FurtherTrip(trip, zone))
                .Map(() => $"An investigation is open already (task {Short(add.TaskId)}): the trip is a line on it, and no second session starts."),
            InvestigationStep.Wait wait => Result.Success($"Nothing started: {wait.Why}."),
            // A session needs Claude sessions on (the hooks that join it and carry its `task ask`); with them off the
            // trip still gets its task and digest.
            InvestigationStep.Start when manager.State.ClaudeTasksInEffect => Opened(trip, past, start: true),
            InvestigationStep.Start or InvestigationStep.DigestOnly => Opened(trip, past, start: false),
            var step => Result.Failure<string>($"Unknown investigation step {step}"),
        };
    }

    // A new investigation (step 2 of the header): its task and record now, the digest and the session after.
    Result<string> Opened(UsageTrip trip, IReadOnlyList<UsageInvestigation> past, bool start)
    {
        var workspace = manager.State.Workspaces
            .TryFirst(w => string.Equals(w.Name, WorkspaceName, StringComparison.OrdinalIgnoreCase))
            .Map(w => w.Id);
        return tasks.AddNote(UsageInvestigations.Title(trip, zone), workspace)
            .Check(task => tasks.Assign(task.Id, Assignee.Claude))
            .Tap(task =>
            {
                manager.SetUsageInvestigations([.. past, new UsageInvestigation(task.Id, trip.Signal, trip.At) { Started = start }], scheduler.Now);
                trace?.Invoke($"usage investigator: {trip.Signal} at {trip.At:O} opened task {task.Id}, {(start ? "with" : "without")} a session");
                Gather(task, trip, start);
            })
            .Map(task => start
                ? $"Task {Short(task.Id)} \"{task.Title}\" holds the investigation: Deskbar writes the digest on it, then starts the investigator on {manager.State.UsageInvestigatorModelInEffect}."
                : $"Task {Short(task.Id)} \"{task.Title}\" holds the digest. No investigator starts ({(manager.State.ClaudeTasksInEffect ? "the day's investigator sessions are used" : "Claude sessions are off")}).");
    }

    // The digest off the UI thread, written on the task back on it, then the session when there is to be one. The board's
    // labels and the reading are taken here, on the UI thread, before the work leaves it.
    void Gather(TaskItem task, UsageTrip trip, bool start)
    {
        var now = trip.At;
        var fiveHour = manager.State.Usage?.FiveHour;
        // The window began five hours before its reset; a reading that is missing or already past its reset says nothing
        // about the current window, so the five hours before the trip stand in for it.
        var windowStart = fiveHour is { } window && window.ResetsAt > now ? window.ResetsAt - UsageDigest.Window : now - UsageDigest.Window;
        var labels = Labels();
        var entries = wakeEntries();
        running.Add(Observable.Start(() => Digest(trip, fiveHour, windowStart, labels, entries), TaskPoolScheduler.Default)
            .ObserveOn(scheduler)
            .Catch((Exception e) => Observable.Return(Result.Failure<string>(e.Message)))
            .Subscribe(digest =>
            {
                digest.Match(
                    markdown => tasks.Note(task.Id, markdown).TapError(e => trace?.Invoke($"usage investigator: digest not written on {task.Id}: {e}")),
                    error => tasks.Note(task.Id, $"Deskbar could not build the usage digest: {error}"));
                if (start) Start(task, trip);
            }));
    }

    // Who each session is, for the digest's tables: a task's sessions by the task's short id and title, today's manager
    // as "manager". A session in neither is labelled by its project folder where it is read (Digest).
    IReadOnlyDictionary<string, string> Labels()
    {
        var byTask = tasks.Board.Tasks
            .SelectMany(t => t.Sessions.Select(s => (s.Id, Label: $"{Short(t.Id)} \"{t.Title}\"")))
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().Label, StringComparer.OrdinalIgnoreCase);
        if (manager.State.Manager is { } record) byTask[record.SessionId] = "manager";
        return byTask;
    }

    // The digest's markdown (UsageDigest.Markdown) from every transcript written since the window began. Off the UI thread.
    Result<string> Digest(UsageTrip trip, UsageWindow? fiveHour, DateTimeOffset windowStart, IReadOnlyDictionary<string, string> labels,
        IReadOnlyList<WakeEntry> entries)
    {
        var read = Transcripts(windowStart);
        var calls = read.SelectMany(t => UsageDigest.CallsOf(t.SessionId, t.Lines, entries, windowStart)).ToList();
        var spending = calls.Select(c => c.SessionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var digestSessions = read.Where(t => spending.Contains(t.SessionId))
            .Select(t => new DigestSession(t.SessionId, labels.TryGetValue(t.SessionId, out var label) ? label : $"no task, {t.Project}", t.Path))
            .ToList();
        var input = new DigestInput(trip.At, Max(trip.At - UsageDigest.Burst, windowStart), fiveHour, Maybe<decimal>.None, [trip],
            digestSessions, calls, Maybe<double>.None);
        return UsageDigest.Markdown(input, zone);
    }

    // Every session that wrote since `since`: its main transcript (<projects>\<project>\<session>.jsonl) with its
    // subagents' (<project>\<session>\subagents\agent-*.jsonl) appended, since a subagent's calls are the session's spend
    // too (ClaudeUsage's header); their lines are sidechain lines, which ClaudeTurns never takes for the session's turns.
    // A folder that cannot be listed, or a file that cannot be read, is left out.
    IReadOnlyList<(string SessionId, string Project, string Path, IReadOnlyList<string> Lines)> Transcripts(DateTimeOffset since)
    {
        var files = Result.Try(() => Directory.EnumerateFiles(projectsDir, "*.jsonl", SearchOption.AllDirectories)
                .Where(path => File.GetLastWriteTimeUtc(path) >= since.UtcDateTime)
                .ToList())
            .TapError(e => trace?.Invoke($"usage investigator: {projectsDir} not listed: {e}"))
            .GetValueOrDefault([]);
        return files
            .Select(path => (Path: path, Owner: OwnerOf(path)))
            .Where(f => f.Owner.HasValue)
            .GroupBy(f => f.Owner.Value.SessionId, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                // The main transcript first (it names the session's path in the tables), its subagents after it.
                var ordered = g.OrderBy(f => f.Owner.Value.Subagent).ToList();
                return (g.Key, ordered[0].Owner.Value.Project, ordered[0].Path,
                    (IReadOnlyList<string>)ordered.SelectMany(f => LinesOf(f.Path)).ToList());
            })
            .ToList();
    }

    // Which session a transcript belongs to, by where it lies under the projects folder; none for anything else.
    Maybe<(string SessionId, string Project, bool Subagent)> OwnerOf(string path)
    {
        var parts = Path.GetRelativePath(projectsDir, path).Split(Path.DirectorySeparatorChar);
        return parts switch
        {
            [var project, var file] => Maybe.From((Path.GetFileNameWithoutExtension(file), project, false)),
            [var project, var session, "subagents", _] => Maybe.From((session, project, true)),
            _ => Maybe<(string, string, bool)>.None,
        };
    }

    // A transcript's lines, read while Claude Code may be writing it (shared read and write).
    IReadOnlyList<string> LinesOf(string path) =>
        Result.Try(() =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return (IReadOnlyList<string>)reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            })
            .TapError(e => trace?.Invoke($"usage investigator: {path} not read: {e}"))
            .GetValueOrDefault([]);

    // The session (step 3 of the header), once the digest is on the task. Its id goes on the record when the start finds
    // it; a start that was not listed in time joins its task later through the poll, and Tick takes the id from there.
    void Start(TaskItem task, UsageTrip trip)
    {
        var briefed = tasks.Board.Tasks.TryFirst(t => t.Id == task.Id).GetValueOrDefault(task);
        var arguments = Result.Try(() => Directory.CreateDirectory(folder))
            .Map(_ => UsageInvestigator.StartArguments(manager.State.UsageInvestigatorModelInEffect, shim, projectsDir, folder,
                UsageInvestigator.Brief(briefed, trip, shim, zone)));
        if (arguments.IsFailure)
        {
            Failed(task, $"its folder {folder} could not be made: {arguments.Error}");
            return;
        }
        running.Add(Observable.Defer(() => sessions.StartInvestigator(task, folder, arguments.Value).ToObservable(scheduler))
            .Catch((Exception e) => Observable.Return(Result.Failure<string>(e.Message)))
            .Subscribe(found => found.Match(
                sessionId =>
                {
                    trace?.Invoke($"usage investigator: session {sessionId} started on {task.Id}");
                    Update(task.Id, record => record with { SessionId = sessionId });
                },
                error => Failed(task, error))));
    }

    // A start that failed: said on the task, where Petre looks, and an untrusted folder offered for trust as the manager's is.
    void Failed(TaskItem task, string error)
    {
        trace?.Invoke($"usage investigator: not started on {task.Id}: {error}");
        // A session Claude Code listed late did start (LateListing), and Tick picks its id up once it is listed: its line
        // goes on the task as it is, not as a failure.
        tasks.Note(task.Id, LateListing.Says(error) ? error : $"The usage investigator did not start: {error}");
        if (error.Contains("not trusted", StringComparison.OrdinalIgnoreCase)) actions.OfferTrust(folder, error);
    }

    // One tick of the sessions poll (step 4 of the header). Called on `scheduler`. Core decides (UsageInvestigations.Ticked:
    // the record's session id, whether a stop is due, when Stopped clears); this keeps the idle clocks and issues the stops.
    void Tick(IReadOnlyCollection<ClaudeAgent> listed)
    {
        var at = scheduler.Now;
        // Each listed idle session keeps the moment it was first seen idle; one seen busy, or not listed, starts over.
        idleSince = listed.Where(agent => !agent.Busy).Select(agent => agent.SessionId).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(id => id, id => idleSince.TryGetValue(id, out var since) ? since : at, StringComparer.OrdinalIgnoreCase);
        var past = manager.State.UsageInvestigations ?? [];
        var ticked = past
            .Select(record => UsageInvestigations.Ticked(record, tasks.Board.Tasks.TryFirst(t => t.Id == record.TaskId), listed,
                id => idleSince.TryGetValue(id, out var since) ? since : at, at))
            .ToList();
        var now = ticked.Select(t => t.Record).ToList();
        if (!now.SequenceEqual(past)) manager.SetUsageInvestigations(now, at);
        // A stop already on its way (a slow `claude stop`) is not issued again by this tick.
        ticked.Where(t => t.Stop.HasValue && stopping.Add(t.Stop.Value.SessionId)).ToList()
            .ForEach(t => tasks.Board.Tasks.TryFirst(task => task.Id == t.Record.TaskId)
                .Match(task => Stop(t.Stop.Value, task), () => stopping.Remove(t.Stop.Value.SessionId)));
    }

    // `claude stop` for an investigator whose question is up, and what it has cost so far in the trace. Stopped goes on the
    // record only once the stop succeeded (review, nit): a refused stop is tried again at a later tick.
    void Stop(ClaudeAgent agent, TaskItem task)
    {
        trace?.Invoke($"usage investigator: stopping {agent.SessionId}, its question on {task.Id} is up");
        var session = task.Sessions.TryFirst(s => string.Equals(s.Id, agent.SessionId, StringComparison.OrdinalIgnoreCase))
            .GetValueOrDefault(new TaskSession(agent.SessionId, folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None));
        running.Add(Observable.Defer(() => sessions.StopNow(ShortIdOf(agent)).ToObservable(scheduler))
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .Subscribe(stopped =>
            {
                stopping.Remove(agent.SessionId);
                stopped.Match(
                    () => Update(task.Id, record => record with { Stopped = true }),
                    e => trace?.Invoke($"usage investigator: {agent.SessionId} not stopped: {e}"));
                TraceCost(session);
            }));
    }

    // The run's tokens and dollars at API prices so far, read from its transcript off the UI thread.
    void TraceCost(TaskSession session)
    {
        if (trace is null) return;
        running.Add(Observable.Start(() => sessions.TranscriptOf(session).Map(path => ClaudeUsage.CallsOf(LinesOf(path))), TaskPoolScheduler.Default)
            .Subscribe(calls => trace(calls.Match(
                found => $"usage investigator: {session.Id} has cost {found.Sum(c => c.Tokens):N0} tokens, ${found.Sum(c => c.Dollars):0.00} in {found.Count} calls",
                () => $"usage investigator: {session.Id}'s transcript not found, its cost unknown")),
                error => trace($"usage investigator: {session.Id}'s cost not read: {error.Message}")));
    }

    // The record of `taskId` changed and stored (the rest as they are).
    void Update(Guid taskId, Func<UsageInvestigation, UsageInvestigation> change) =>
        manager.SetUsageInvestigations(
            (manager.State.UsageInvestigations ?? []).Select(p => p.TaskId == taskId ? change(p) : p).ToList(), scheduler.Now);

    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    static string Short(Guid id) => id.ToString()[..8];

    // A background session's short id is the first eight characters of its id when the list does not give it (measured).
    static string ShortIdOf(ClaudeAgent agent) =>
        agent.ShortId.GetValueOrDefault(agent.SessionId[..Math.Min(8, agent.SessionId.Length)]);

    public void Dispose()
    {
        ticks.Dispose();
        running.Dispose();
    }
}
