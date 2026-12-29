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
//      nothing (too soon), or a new investigation, with a session (Start) or, past the day's cap, the digest alone. An open
//      investigation no session works on (its start failed, or it was a digest only) gets the line AND its session started
//      again (StartedAgain), so it cannot swallow the trips that follow.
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
//   4. THE STOP (InvestigationKeeper.Tick, on every sessions poll; the rule is UsageInvestigations.Ticked). Once the investigation's task waits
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
public sealed partial class UsageInvestigationActions : IDisposable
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

    // The digests being gathered and the starts in flight, ended on Dispose.
    readonly CompositeDisposable running = new();

    // Step 4 of the header: the stop of an investigator whose question is up and the record that follows its session. It is
    // shared with the memory investigator, so it lives in InvestigationKeeper; it subscribes to the sessions poll itself.
    readonly InvestigationKeeper keeper;

    // The usage audit's half (UsageInvestigationActions.Audit.cs): the usage log's lines now (readings, keep-warm pings,
    // compactions), the way to open a task's page for the bar's clicks, and the keeper that stops the audit's explainer once
    // its question is up, over its own records (AppState.UsageExplainers).
    readonly Func<IReadOnlyList<UsageEvent>> usageEvents;
    readonly Action<Guid> openTask;
    readonly InvestigationKeeper explainers;

    /// <param name="stateDir">Deskbar's state folder (AppPaths.NewStateDir); the investigator's folder goes under it.</param>
    /// <param name="shimPath">The `deskbar.cmd` ControlCommandLine.WriteShim writes in the state folder.</param>
    /// <param name="claudeHome">The folder holding Claude Code's `projects`, normally %USERPROFILE%\.claude.</param>
    /// <param name="wakeEntries">The wake ledger's entries now (WakeLog.Entries), for each call's cause.</param>
    /// <param name="scheduler">Where answers land and the tick runs: the UI thread in the app.</param>
    /// <param name="shortPath">The 8.3 short form of a path (ShortPath.Of), for a shim path with a space.</param>
    /// <param name="usageEvents">The usage log's lines now (UsageLog.Events), for the audit's readings and corrections.</param>
    /// <param name="openTask">Opens a task's page (TasksBoard.OpenTask), for an audit asked for from the bar.</param>
    public UsageInvestigationActions(WorkspaceManager manager, TaskService tasks, ClaudeSessions sessions, ClaudeTaskActions actions,
        string stateDir, string shimPath, string claudeHome, Func<IReadOnlyList<WakeEntry>> wakeEntries, IScheduler scheduler,
        Action<string>? trace = null, Func<string, string>? shortPath = null, TimeZoneInfo? zone = null,
        Func<IReadOnlyList<UsageEvent>>? usageEvents = null, Action<Guid>? openTask = null)
    {
        this.usageEvents = usageEvents ?? (() => []);
        this.openTask = openTask ?? (_ => { });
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
        keeper = new InvestigationKeeper(() => manager.State.UsageInvestigations ?? [], manager.SetUsageInvestigations, tasks, sessions,
            scheduler, trace, "usage investigator");
        explainers = new InvestigationKeeper(() => manager.State.UsageExplainers ?? [], manager.SetUsageExplainers, tasks, sessions,
            scheduler, trace, "usage explainer");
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
            InvestigationStep.AddLine add => Line(add.TaskId, trip),
            // The open one has no session (its start failed, or it was a digest only): the line, and its session started
            // now, so the trip is not swallowed by a task nobody works on. With Claude sessions off it is a line like any
            // other.
            InvestigationStep.StartAgain again when manager.State.ClaudeTasksInEffect => StartedAgain(again.TaskId, trip),
            InvestigationStep.StartAgain again => Line(again.TaskId, trip),
            InvestigationStep.Wait wait => Result.Success($"Nothing started: {wait.Why}."),
            // A session needs Claude sessions on (the hooks that join it and carry its `task ask`); with them off the
            // trip still gets its task and digest.
            InvestigationStep.Start when manager.State.ClaudeTasksInEffect => Opened(trip, past, start: true),
            InvestigationStep.Start or InvestigationStep.DigestOnly => Opened(trip, past, start: false),
            var step => Result.Failure<string>($"Unknown investigation step {step}"),
        };
    }

    // A further trip on the open investigation: a Deskbar line with its numbers, nothing else.
    Result<string> Line(Guid taskId, UsageTrip trip) =>
        tasks.Note(taskId, UsageInvestigations.FurtherTrip(trip, zone))
            .Map(() => $"An investigation is open already (task {Short(taskId)}): the trip is a line on it, and no second session starts.");

    // A further trip on an open investigation no session works on (InvestigationStep.StartAgain): the line, the record
    // marked started again (a failed start counts one more restart against UsageInvestigations.Restarts), then the session,
    // on the same task. Its digest is already on the task; the new trip's numbers are the line and the brief.
    Result<string> StartedAgain(Guid taskId, UsageTrip trip) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId).ToResult($"the investigation's task {Short(taskId)} is gone")
            .Check(_ => tasks.Note(taskId, UsageInvestigations.FurtherTrip(trip, zone)))
            .Tap(task =>
            {
                keeper.Update(taskId, record => record with
                {
                    Started = true,
                    StartFailed = false,
                    Restarts = record.Started ? record.Restarts + 1 : record.Restarts,
                    StartedAt = scheduler.Now,
                });
                trace?.Invoke($"usage investigator: {trip.Signal} at {trip.At:O} starts the session of open task {taskId} again");
                Start(task, trip);
            })
            .Map(task => $"Task {Short(task.Id)} \"{task.Title}\" holds an investigation no session works on: the trip is a line on it, and Deskbar starts the investigator on {manager.State.UsageInvestigatorModelInEffect}.");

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
                manager.SetUsageInvestigations([.. past, new UsageInvestigation(task.Id, trip.Signal, trip.At) { Started = start, StartedAt = start ? trip.At : null }], scheduler.Now);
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
        // The digest's burst is not cut at the reset: a trip just after one counted minutes from before it too (report #201).
        var burstStart = now - UsageDigest.Burst;
        var since = burstStart < windowStart ? burstStart : windowStart;
        // ONE RATE (reports #159 and #201): the trip's, which the alarm and the task's title were counted at, for the audit
        // and the digest alike. A trip by hand has none and takes the one the alarm counts at now; with no sum made yet the
        // audit works one out (UsageAudit.RateOf) and the digest takes that.
        var known = trip.Rate ?? (sessions.Estimate is { } estimate ? UsageReckoning.Counting(estimate.Rate) : null);
        var labels = Labels();
        var entries = wakeEntries();
        // The usage audit of the same window goes under the digest (UsageInvestigationActions.Audit.cs), so the investigator
        // and the audit button read the same numbers: Deskbar's own against the user's, and what was avoidable.
        var range = new AuditRange(windowStart, now, fiveHour is { } whole && whole.ResetsAt > now);
        var events = usageEvents();
        var who = SessionsByTask();
        var title = UsageAudits.Title(range, now, zone);
        running.Add(Observable.Start(() =>
                {
                    var read = Transcripts(since);
                    var report = Result.Try(() => Audited(range, events, who, entries, read, known));
                    var rate = known ?? report.Match(r => r.Rate, _ => UsageReckoning.Default);
                    return (Digest: Digest(trip, fiveHour, since, burstStart, labels, who, entries, events, read, rate),
                        Audit: report.Map(r => UsageAudit.Markdown(r, title, zone)));
                }, TaskPoolScheduler.Default)
            .ObserveOn(scheduler)
            .Catch((Exception e) => Observable.Return((Digest: Result.Failure<string>(e.Message), Audit: Result.Failure<string>(e.Message))))
            .Subscribe(written =>
            {
                written.Digest.Match(
                    markdown => tasks.Note(task.Id, markdown).TapError(e => trace?.Invoke($"usage investigator: digest not written on {task.Id}: {e}")),
                    error => tasks.Note(task.Id, $"Deskbar could not build the usage digest: {error}"));
                // The audit is a second line, never in the way: a failure is only traced; the digest is what the brief reads first.
                written.Audit.Match(
                    markdown => tasks.Note(task.Id, markdown).TapError(e => trace?.Invoke($"usage investigator: audit not written on {task.Id}: {e}")),
                    error => trace?.Invoke($"usage investigator: no audit on {task.Id}: {error}"));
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
        // Each project's assistant (step 2 of the project assistant design), by its project's name.
        (manager.State.Assistants ?? new Dictionary<Guid, Core.Tasks.ManagerRecord>()).ToList()
            .ForEach(kv => byTask[kv.Value.SessionId] = $"assistant {manager.State.Projects.FirstOrDefault(p => p.Id == kv.Key)?.Name ?? kv.Key.ToString("N")[..8]}");
        return byTask;
    }

    // The digest's markdown (UsageDigest.Markdown) from every transcript written since the window or the burst began, the earlier. Off the UI thread.
    Result<string> Digest(UsageTrip trip, UsageWindow? fiveHour, DateTimeOffset since, DateTimeOffset burstStart,
        IReadOnlyDictionary<string, string> labels, IReadOnlyDictionary<string, (string Label, Maybe<Guid> TaskId)> who,
        IReadOnlyList<WakeEntry> entries, IReadOnlyList<UsageEvent> events, IReadOnlyList<(string SessionId, string Project, string Path, IReadOnlyList<string> Lines)> read,
        ReckoningRate rate)
    {
        var calls = UsageDigest.Once(read.SelectMany(t => UsageDigest.CallsOf(t.SessionId, t.Lines, entries, since)));
        var spending = calls.Select(c => c.SessionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var digestSessions = read.Where(t => spending.Contains(t.SessionId))
            .Select(t => new DigestSession(t.SessionId, labels.TryGetValue(t.SessionId, out var label) ? label : $"no task, {t.Project}", t.Path))
            .ToList();
        // The usage log names the keep-warm pings, as in the audit under the digest: the ledger calls them "typed" (report #211).
        var input = new DigestInput(trip.At, burstStart, fiveHour, rate, [trip],
            digestSessions, UsageAudit.WithKeepWarm(calls, AuditSessions(read, calls, who), events), Maybe<double>.None);
        return UsageDigest.Markdown(input, zone);
    }

    // Every session that wrote since `since`: its main transcript (<projects>\<project>\<session>.jsonl) with its
    // helper agents' (its subagents, its Workflow runs' agents and its compactions, SubagentFiles) appended, since their calls are the session's
    // spend too (ClaudeUsage's header), without the lines that would read as turns of the session's (SubagentFiles.WithoutTurns).
    // A folder that cannot be listed, or a file that cannot be read, is left out.
    IReadOnlyList<(string SessionId, string Project, string Path, IReadOnlyList<string> Lines)> Transcripts(DateTimeOffset since)
    {
        var files = Result.Try(() => Directory.EnumerateFiles(projectsDir, SubagentFiles.Pattern, SearchOption.AllDirectories)
                .Where(SubagentFiles.Holds)
                .Where(path => File.GetLastWriteTimeUtc(path) >= since.UtcDateTime)
                .ToList())
            .TapError(e => trace?.Invoke($"usage investigator: {projectsDir} not listed: {e}"))
            .GetValueOrDefault([]);
        return files
            .Select(path => (Path: path, Owner: SubagentFiles.OwnerOf(projectsDir, path)))
            .Where(f => f.Owner.HasValue)
            .GroupBy(f => f.Owner.Value.SessionId, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                // The main transcript first (it names the session's path in the tables), its helpers after it. A session
                // that only waited on its helpers since `since` has no main transcript in the listing: it is added then,
                // because its turns say which wake the helpers' calls belong to.
                var ordered = g.OrderBy(f => f.Owner.Value.Subagent).Select(f => (f.Path, f.Owner.Value.Project, f.Owner.Value.Subagent)).ToList();
                var project = ordered[0].Project;
                var main = Path.Combine(projectsDir, project, g.Key + ".jsonl");
                var paths = (ordered[0].Subagent && File.Exists(main) ? [(Path: main, Subagent: false)] : Array.Empty<(string Path, bool Subagent)>())
                    .Concat(ordered.Select(f => (f.Path, f.Subagent))).ToList();
                var lines = paths.SelectMany(f => f.Subagent ? SubagentFiles.WithoutTurns(keeper.LinesOf(f.Path)) : keeper.LinesOf(f.Path)).ToList();
                return (g.Key, project, paths[0].Path, (IReadOnlyList<string>)lines);
            })
            // Oldest first, so a call a fork copied stays with the session that made it (UsageDigest.Once).
            .OrderBy(t => File.GetCreationTimeUtc(t.Item3))
            .ToList();
    }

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
                    keeper.Update(task.Id, record => record with { SessionId = sessionId });
                },
                error => Failed(task, error))));
    }

    // A start that failed: said on the task, where Petre looks, marked on the record so the next trip starts the session
    // again (UsageInvestigations.Decide), and an untrusted folder offered for trust as the manager's is, once per
    // investigation: a restart that fails the same way does not ask again.
    void Failed(TaskItem task, string error)
    {
        trace?.Invoke($"usage investigator: not started on {task.Id}: {error}");
        // A session Claude Code listed late did start (LateListing), and Tick picks its id up once it is listed: its line
        // goes on the task as it is, not as a failure. So does one waiting on a question at its start (WaitingAtStart): it
        // joins the task, and its line says how to answer it; a second start would only put a second session beside it.
        var late = LateListing.Says(error) || WaitingAtStart.Says(error);
        tasks.Note(task.Id, late ? error : $"The usage investigator did not start: {error}");
        if (late) return;
        var restarted = (manager.State.UsageInvestigations ?? []).Any(p => p.TaskId == task.Id && p.Restarts > 0);
        keeper.Update(task.Id, record => record with { StartFailed = true });
        if (!restarted && error.Contains("not trusted", StringComparison.OrdinalIgnoreCase)) actions.OfferTrust(folder, error);
    }

    static string Short(Guid id) => id.ToString()[..8];

    public void Dispose()
    {
        keeper.Dispose();
        explainers.Dispose();
        running.Dispose();
    }
}
