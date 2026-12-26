using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE MEMORY INVESTIGATOR, THE APP'S HALF (Task 7 of the plan for
// docs/superpowers/specs/2026-12-05-memory-investigator-design.md, sections 1 to 6). A sibling of UsageInvestigationActions,
// built the same way. Core holds the rules (MemoryWatch and MemoryInvestigations: the trip and the cooldown's gap;
// MemorySnapshots: the snapshot; MemoryStops: what may be stopped; MemoryInvestigator: the folder, the start arguments and
// the brief); the usage investigator's types carry the records (UsageInvestigation, UsageInvestigations.Decide). This class
// joins them to the pieces that act:
//
//   1. A TRIP. Automatic ones arrive from ClaudeSessions.MemoryTrips (the memory average reached the threshold; Claude Code
//      stopped a command for low memory); `memory investigate [<note>]` makes one by hand. Trip decides by the cooldown
//      (UsageInvestigations.Decide with MemoryInvestigations.Gap for BOTH gaps): a Deskbar line on the open investigation, a
//      new investigation (with a session, or past the day's cap with the snapshot alone), or nothing. While the setting
//      `memory-investigations-per-day` is 0, automatic trips are skipped altogether (the setting's off switch); a trip by
//      hand is the user's own ask and follows the cooldown's rule for it.
//   2. A NEW INVESTIGATION. Its task is added at once in the "Deskbar" workspace (none when none is called that), assigned to
//      Claude and titled after the signal, its record stored in state.json (AppState.MemoryInvestigations). Then, OFF the UI
//      thread, the process list is sampled (several hundred processes, command lines read from their PEBs), the snapshot built
//      and its Markdown written as Deskbar's FIRST line on the task. Only then does the session start, so its first
//      `task show` finds it, through ClaudeSessions.StartInvestigator (which joins it to the task).
//   3. THE STOP of an idle investigator whose question is up, and the record following its session id, are
//      InvestigationKeeper's, shared with the usage investigator (leaveAlone in App.xaml.cs asks both).
//   4. `memory processes` and `memory stop` arrive on the pipe (RemoteControl.Memory.cs). Stop is the only thing in Deskbar
//      that ends a process on the user's machine, so it is the most guarded code here (see Stop).
//
// OWN WAKE REASON. The session is recorded in the wake ledger as WakeReason.MemoryInvestigation (memory-investigation), apart
// from the usage investigator's, so the usage digest does not file its spend as usage investigation. ReserveStop treats it
// as it does the usage one (exempt, counted as now): an investigation must not wait behind the reserve either.
//
// THREADS. Trip, Investigate, Stop and the keeper's tick run on the UI thread (the pipe's requests run there); the snapshot is
// taken on the task pool and the answer brought back with ObserveOn. The pipe dispatches each request through
// Dispatcher.InvokeAsync (App.xaml.cs), and its handlers are synchronous, so Processes() takes its snapshot and Stop its fresh
// sample(s) ON the UI thread: each holds it for one or two samples (about 44 ms each, measured).
public sealed class MemoryInvestigationActions : IDisposable
{
    /// <summary>The workspace an investigation's task is added in, by name (the usage investigator's: both live in "Deskbar").</summary>
    public const string WorkspaceName = UsageInvestigationActions.WorkspaceName;

    const double GiB = 1024d * 1024 * 1024;

    readonly WorkspaceManager manager;
    readonly TaskService tasks;
    readonly ClaudeSessions sessions;
    readonly ClaudeTaskActions actions;
    readonly IProcessMemory processes;
    readonly Func<Maybe<LowMemoryLog>> lowMemoryHeard;
    readonly IScheduler scheduler;
    readonly Action<string>? trace;
    readonly TimeZoneInfo zone;
    readonly int ownProcessId;

    // The investigator's own folder, and the shim as its allow rules and brief name it.
    readonly string folder;
    readonly string shim;

    // The shared keeper (the stop of an idle investigator, the record following its session) and the snapshots and starts in
    // flight, ended on Dispose.
    readonly InvestigationKeeper keeper;
    readonly CompositeDisposable running = new();

    // The stops Deskbar made this run (MemoryStops.CameBackWithin reads them): memory only, a restart forgets them.
    IReadOnlyList<StopRecord> stops = [];

    /// <param name="stateDir">Deskbar's state folder (AppPaths.NewStateDir); the investigator's folder goes under it.</param>
    /// <param name="shimPath">The `deskbar.cmd` ControlCommandLine.WriteShim writes in the state folder.</param>
    /// <param name="scheduler">Where answers land and the tick runs: the UI thread in the app.</param>
    /// <param name="shortPath">The 8.3 short form of a path (ShortPath.Of), for a shim path with a space.</param>
    /// <param name="ownProcessId">Deskbar's own process id (the stop guard refuses it); the running process's by default.</param>
    /// <param name="lowMemoryHeard">Windows' low-memory signals heard lately (LowMemoryListener.Heard), read from any thread; without it the snapshot says Deskbar was not listening.</param>
    public MemoryInvestigationActions(WorkspaceManager manager, TaskService tasks, ClaudeSessions sessions, ClaudeTaskActions actions,
        IProcessMemory processes, string stateDir, string shimPath, IScheduler scheduler,
        Action<string>? trace = null, Func<string, string>? shortPath = null, TimeZoneInfo? zone = null, int? ownProcessId = null,
        Func<Maybe<LowMemoryLog>>? lowMemoryHeard = null)
    {
        this.manager = manager;
        this.tasks = tasks;
        this.sessions = sessions;
        this.actions = actions;
        this.processes = processes;
        this.lowMemoryHeard = lowMemoryHeard ?? (() => Maybe<LowMemoryLog>.None);
        this.scheduler = scheduler;
        this.trace = trace;
        this.zone = zone ?? TimeZoneInfo.Local;
        this.ownProcessId = ownProcessId ?? Environment.ProcessId;
        folder = MemoryInvestigator.FolderIn(stateDir);
        shim = ManagerActions.ShimCommand(shimPath, shortPath ?? Deskbar.Windows.Control.ShortPath.Of);
        keeper = new InvestigationKeeper(() => manager.State.MemoryInvestigations ?? [], manager.SetMemoryInvestigations, tasks, sessions,
            scheduler, trace, "memory investigator");
    }

    /// <summary>
    /// `memory investigate [<note>]`: a trip by hand (UsageTrip.Manual, the note as its summary, "started by hand" without
    /// one so the title never ends at a bare colon), decided by the cooldown and answered at once. Called on the UI thread.
    /// </summary>
    public Result<string> Investigate(string note) =>
        Trip(new UsageTrip(scheduler.Now, UsageTrip.Manual, note.Length > 0 ? note : "started by hand"));

    /// <summary>
    /// Any trip, decided by the cooldown and carried out (the header, item 1). The answer says what Deskbar did, in a line.
    /// Called on the UI thread.
    /// </summary>
    public Result<string> Trip(UsageTrip trip)
    {
        var perDay = manager.State.MemoryInvestigationsPerDayInEffect;
        if (perDay == 0 && trip.Signal != UsageTrip.Manual)
            return Result.Success("Nothing started: memory-investigations-per-day is 0, so automatic memory trips are skipped.");
        var past = UsageInvestigations.Kept(manager.State.MemoryInvestigations ?? [], trip.At);
        return UsageInvestigations.Decide(past, tasks.Board, trip, perDay, zone, MemoryInvestigations.Gap, MemoryInvestigations.Gap) switch
        {
            // One investigation at a time: the open one hears about the new trip (with a fresh look at memory), nothing starts.
            InvestigationStep.AddLine add => FurtherLine(add.TaskId, trip, start: false)
                .Map(() => $"An investigation is open already (task {Short(add.TaskId)}): the trip is a line on it, and no second session starts."),
            // The open one has no session (its start failed, or it was a snapshot only): the line, then its session, so the
            // trip is not swallowed by a task nobody works on. With Claude sessions off it is a line like any other.
            InvestigationStep.StartAgain again when manager.State.ClaudeTasksInEffect => StartedAgain(again.TaskId, trip),
            InvestigationStep.StartAgain again => FurtherLine(again.TaskId, trip, start: false)
                .Map(() => $"An investigation is open already (task {Short(again.TaskId)}): the trip is a line on it, and no second session starts."),
            InvestigationStep.Wait wait => Result.Success($"Nothing started: {wait.Why}."),
            // A session needs Claude sessions on (the hooks that join it and carry its `task ask`); with them off the trip
            // still gets its task and snapshot.
            InvestigationStep.Start when manager.State.ClaudeTasksInEffect => Opened(trip, past, start: true),
            InvestigationStep.Start or InvestigationStep.DigestOnly => Opened(trip, past, start: false),
            var step => Result.Failure<string>($"Unknown investigation step {step}"),
        };
    }

    /// <summary>
    /// `memory processes [<pid>|<name>]`: the snapshot taken now, as the Markdown the investigator reads on its task, or for a
    /// process id or a program's name a closer look at that (ProcessLook) over a sample of its own. On the calling thread
    /// (the pipe dispatches through Dispatcher.InvokeAsync and its handler is synchronous), so the UI thread is held for one sample, about 44 ms.
    /// </summary>
    public Result<string> Processes(string which) =>
        which.Length == 0
            ? Result.Try(() => Snapshot(scheduler.Now, tasks.Board, stops, Average(), stoppedAt: null).Markdown(zone))
            : Result.Try(() => Look(which)).Bind(looked => looked);

    // The closer look: every row judged by the stop guard without approval, as the snapshot's rows are.
    Result<string> Look(string which)
    {
        var (at, board, recent) = (scheduler.Now, tasks.Board, stops);
        var samples = processes.Sample();
        var byPid = samples.GroupBy(p => p.ProcessId).ToDictionary(g => g.Key, g => g.First());
        var commandLineOf = Memoized(processes.CommandLineOf);
        var sessionFileOf = SessionFiles();
        var endBlockOf = Memoized(pid => processes.EndBlockOf(byPid[pid]));
        return ProcessLook.Markdown(which, samples, commandLineOf, board, at,
            id => StoppableWithoutApproval(MemoryStops.Check(id, byPid, commandLineOf, board, ownProcessId, approved: false, recent, at, sessionFileOf, process => endBlockOf(process.ProcessId))),
            sessionFileOf);
    }

    /// <summary>
    /// `memory stop <pid> [--approved] --session <id>`, the only way Deskbar ends a process (spec section 4). EVERYTHING is
    /// checked again here, on this machine's state NOW, whatever the pipe or the snapshot said:
    ///   * the session must be the open memory investigation's (UsageInvestigations.OpenFrom);
    ///   * `--approved` is only a claim. It counts when MemoryStops.Approved holds on the investigation's own thread: the
    ///     latest question there is the investigator's, names the pid, and the user replied after it. A claim that does not
    ///     hold is run as no approval, so the two refusals the user may lift stay in force;
    ///   * the process list is sampled FRESH (never the trip's snapshot, which may be minutes old) and MemoryStops.Check runs
    ///     on it immediately before the stop;
    ///   * the plan's tree goes to IProcessMemory.Stop as the very samples that were judged, and the adapter ends exactly
    ///     those, each by handle with its start time matched, refusing when something new sits under the root or a judged
    ///     process has opened a window since.
    /// A success is kept as a StopRecord (so the same program coming back is not stopped again without the user), written as
    /// a Deskbar line on the investigation's task, traced, and answered in the same words. Called on the UI thread.
    /// </summary>
    public Result<string> Stop(int pid, bool approved, string sessionId)
    {
        var board = tasks.Board;
        return UsageInvestigations.OpenFrom(manager.State.MemoryInvestigations ?? [], board, sessionId, "memory stop")
            .Bind(record => board.Tasks.TryFirst(t => t.Id == record.TaskId).ToResult("the investigation's task is gone")
                .Bind(task => StopChecked(pid, approved, sessionId, task, record.SessionId ?? sessionId)));
    }

    // The fresh sample, the guard and the stop (see Stop).
    Result<string> StopChecked(int pid, bool approved, string sessionId, TaskItem task, string recordSession)
    {
        var now = scheduler.Now;
        var samples = processes.Sample();
        var byPid = samples.GroupBy(p => p.ProcessId).ToDictionary(g => g.Key, g => g.First());
        var earned = approved && MemoryStops.Approved(task, pid, recordSession);
        return MemoryStops.Check(pid, byPid, Memoized(processes.CommandLineOf), tasks.Board, ownProcessId, earned, stops, now, SessionFiles(), processes.EndBlockOf)
            // A claimed approval that is not on the thread must not read as a plain "ask the user" the session already did.
            .MapError(error => approved && !earned
                ? $"{error} (--approved was claimed, but no question of yours that names pid {pid} has a reply from the user after it on this task)"
                : error)
            .Bind(plan => processes.Stop(plan.Tree.Where(byPid.ContainsKey).Select(id => byPid[id]).ToList(), pid)
                .Map(detail => Stopped(task, plan, byPid[pid], detail, now)));
    }

    // A stop that went: kept, written on the task, traced, and the words handed back as the reply.
    string Stopped(TaskItem task, StopPlan plan, ProcessSample process, string detail, DateTimeOffset now)
    {
        // A stop with no owning Claude session is NOT recorded: MemoryStops.SameSession treats an empty id as the prefix of any
        // session, so a "" record would make every same-named process read as "came back" for 30 minutes. (Such a stop was
        // approved by the user anyway, and the came-back rule only guards stops without approval.) The list is also pruned to
        // a little over CameBackWithin, so it does not grow for the run's whole life.
        var kept = stops.Where(s => now - s.At <= MemoryStops.CameBackWithin * 2);
        stops = plan.Owner.HasValue ? [.. kept, new StopRecord(plan.Owner.Value.SessionId, process.Name, now)] : [.. kept];
        var under = plan.Owner.Match(
            o => o.Task.Match(t => $"session {o.SessionId} of task {Short(t.Id)} \"{t.Title}\"", () => $"session {o.SessionId} (no Deskbar task)"),
            () => "no Claude session");
        var words = $"Stopped {process.Name} (pid {process.ProcessId}, {Gb(plan.Bytes)}) under {under} ({detail})";
        tasks.Note(task.Id, words).TapError(e => trace?.Invoke($"memory investigator: stop not written on {task.Id}: {e}"));
        trace?.Invoke($"memory investigator: {words}");
        return words;
    }

    // A further trip on the open investigation: a fresh look at memory off the UI thread, then the line on its task, and with
    // `start` (InvestigationStep.StartAgain, through StartedAgain) the session after it.
    Result FurtherLine(Guid taskId, UsageTrip trip, bool start)
    {
        var (board, recent, average) = (tasks.Board, stops, Average());
        running.Add(Observable.Start(() => Result.Try(() => Snapshot(trip.At, board, recent, average, trip.StoppedAt)), TaskPoolScheduler.Default)
            .ObserveOn(scheduler)
            .Subscribe(snapshot =>
            {
                tasks.Note(taskId, snapshot.Match(
                        s => MemoryInvestigator.FurtherTrip(trip, s, zone),
                        error => $"Tripped again at {TimeZoneInfo.ConvertTime(trip.At, zone).ToString("HH:mm", CultureInfo.InvariantCulture)}: {trip.Signal}, {trip.Summary}. Memory could not be read: {error}"))
                    .TapError(e => trace?.Invoke($"memory investigator: further trip not written on {taskId}: {e}"));
                if (start)
                    // Still open: the snapshot took a while off the UI thread, and the user may have closed the task meanwhile.
                    tasks.Board.Tasks.TryFirst(t => t.Id == taskId && UsageInvestigations.IsOpen(t))
                        .Tap(task => Start(task, trip));
            }));
        return Result.Success();
    }

    // A further trip on an open investigation no session works on (InvestigationStep.StartAgain): the record marked started
    // again (a failed start counts one more restart against UsageInvestigations.Restarts), then the line and the session,
    // on the same task.
    Result<string> StartedAgain(Guid taskId, UsageTrip trip) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId).ToResult($"the investigation's task {Short(taskId)} is gone")
            .Tap(_ =>
            {
                keeper.Update(taskId, record => record with
                {
                    Started = true,
                    StartFailed = false,
                    Restarts = record.Started ? record.Restarts + 1 : record.Restarts,
                    StartedAt = scheduler.Now,
                });
                trace?.Invoke($"memory investigator: {trip.Signal} at {trip.At:O} starts the session of open task {taskId} again");
            })
            .Check(_ => FurtherLine(taskId, trip, start: true))
            .Map(task => $"Task {Short(task.Id)} \"{task.Title}\" holds an investigation no session works on: the trip is a line on it, and Deskbar starts the investigator on {manager.State.MemoryInvestigatorModelInEffect}.");

    // A new investigation: its task and record now, the snapshot and the session after.
    Result<string> Opened(UsageTrip trip, IReadOnlyList<UsageInvestigation> past, bool start)
    {
        var workspace = manager.State.Workspaces
            .TryFirst(w => string.Equals(w.Name, WorkspaceName, StringComparison.OrdinalIgnoreCase))
            .Map(w => w.Id);
        return tasks.AddNote(MemoryInvestigator.Title(trip, zone), workspace)
            .Check(task => tasks.Assign(task.Id, Assignee.Claude))
            .Tap(task =>
            {
                manager.SetMemoryInvestigations([.. past, new UsageInvestigation(task.Id, trip.Signal, trip.At) { Started = start, StartedAt = start ? trip.At : null }], scheduler.Now);
                trace?.Invoke($"memory investigator: {trip.Signal} at {trip.At:O} opened task {task.Id}, {(start ? "with" : "without")} a session");
                CloseReplaced(task, past);
                Gather(task, trip, start);
            })
            .Map(task => start
                ? $"Task {Short(task.Id)} \"{task.Title}\" holds the investigation: Deskbar writes the snapshot on it, then starts the investigator on {manager.State.MemoryInvestigatorModelInEffect}."
                : $"Task {Short(task.Id)} \"{task.Title}\" holds the snapshot. No investigator starts ({(manager.State.ClaudeTasksInEffect ? "the day's investigator sessions are used" : "Claude sessions are off")}).");
    }

    // A new alarm closes the earlier ones still open (MemoryInvestigations.Replaced says which), each with a Deskbar line after.
    // The closes are stamped as Deskbar's own in the status history ("by Deskbar when a newer memory alarm took its place"),
    // not "by you" when a trip lands during a click's pump. A live session is stopped with the task (StopAndClose, which is
    // already past the refusals for unfinished work); without one the task closes directly with `anyway` (its question is
    // still up, which a plain close refuses), because StopAndClose would write "sessions were not stopped" whenever Claude
    // Code's list is unknown, though there is nothing to stop. One that will not close is traced and the rest go on: the
    // new alarm stands whatever an old one does.
    void CloseReplaced(TaskItem added, IReadOnlyList<UsageInvestigation> past)
    {
        using var cause = tasks.Because(new StatusCause(StatusActor.Deskbar) { Why = "when a newer memory alarm took its place" });
        foreach (var old in MemoryInvestigations.Replaced(past, tasks.Board).Where(t => t.Id != added.Id))
        {
            var closed = old.HasLiveSession
                ? actions.StopAndClose(old)
                : tasks.Close(old.Id, anyway: true);
            if (closed.IsFailure)
            {
                // No line: a close that was refused (an open subtask holds it) must not leave a false "Closed by Deskbar".
                trace?.Invoke($"memory investigator: task {old.Id} not closed for the new alarm {added.Id}: {closed.Error}");
                continue;
            }
            // The line after the close (a closed task takes comments), only when it happened.
            tasks.Note(old.Id, $"Closed by Deskbar: a newer memory alarm, task {Short(added.Id)} \"{added.Title}\", took its place.")
                .TapError(e => trace?.Invoke($"memory investigator: replacement not written on {old.Id}: {e}"));
            trace?.Invoke($"memory investigator: closed task {old.Id}, replaced by the new alarm {added.Id}");
        }
    }

    // The snapshot off the UI thread, written on the task back on it, then the session when there is to be one. What the
    // snapshot needs from the UI thread (the board, the stops, the load average) is taken here, before the work leaves it.
    void Gather(TaskItem task, UsageTrip trip, bool start)
    {
        var (board, recent, average) = (tasks.Board, stops, Average());
        running.Add(Observable.Start(() => Result.Try(() => Snapshot(trip.At, board, recent, average, trip.StoppedAt)), TaskPoolScheduler.Default)
            .ObserveOn(scheduler)
            .Subscribe(snapshot =>
            {
                snapshot.Match(
                    s => tasks.Note(task.Id, s.Markdown(zone)).TapError(e => trace?.Invoke($"memory investigator: snapshot not written on {task.Id}: {e}")),
                    error => tasks.Note(task.Id, $"Deskbar could not build the memory snapshot: {error}"));
                if (start) Start(task, trip);
            }));
    }

    // The memory average over the load window (the bar's readings), 0 before the first; the snapshot's "two-minute average".
    double Average() => sessions.MachineLoadNow().Map(load => load.Memory).GetValueOrDefault(0);

    // THE SNAPSHOT (MemorySnapshots.Build over a fresh process sample). Off the UI thread for a trip, so it takes the board and
    // the stops as values. `stoppable` is the stop guard without approval, so every row says whether `memory stop` would
    // accept it. The percentage in use is read now, before the process list; only when Windows gives no reading is it the
    // load average (the bar's readings), which is what it always was before Deskbar-reports #206. `stoppedAt` is the moment
    // of the command's stop, for a trip about one.
    MemorySnapshot Snapshot(DateTimeOffset at, TaskBoard board, IReadOnlyList<StopRecord> recent, double average, DateTimeOffset? stoppedAt)
    {
        var state = new MemoryState(processes.Reading(), lowMemoryHeard(), stoppedAt);
        var samples = processes.Sample();
        var byPid = samples.GroupBy(p => p.ProcessId).ToDictionary(g => g.Key, g => g.First());
        var commandLineOf = Memoized(processes.CommandLineOf);
        var sessionFileOf = SessionFiles();
        var endBlockOf = Memoized(pid => processes.EndBlockOf(byPid[pid]));
        return MemorySnapshots.Build(samples, commandLineOf, board, state.Now.Map(now => now.PercentInUse).GetValueOrDefault(average),
            state.Now.Map(now => now.PhysicalTotal).GetValueOrDefault(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) / GiB, average, at,
            id => StoppableWithoutApproval(MemoryStops.Check(id, byPid, commandLineOf, board, ownProcessId, approved: false, recent, at, sessionFileOf, process => endBlockOf(process.ProcessId))),
            sessionFileOf, state);
    }

    // The guard's verdict as the snapshot's plain Result: the plan itself is not needed there.
    static Result StoppableWithoutApproval(Result<StopPlan> check) => check.IsSuccess ? Result.Success() : Result.Failure(check.Error);

    // One command-line read per process: the snapshot's owner walk and the stop guard pass through the same claude ancestors.
    static Func<int, Maybe<T>> Memoized<T>(Func<int, Maybe<T>> read)
    {
        var cache = new Dictionary<int, Maybe<T>>();
        return pid => cache.TryGetValue(pid, out var known) ? known : cache[pid] = read(pid);
    }

    // What each claude process's own session file says, read once per process for one sample: a session opened in VS Code has
    // no id on its command line, and its file is the only thing that names it (ClaudeSessionFile).
    Func<ProcessSample, Maybe<ClaudeSessionFile>> SessionFiles()
    {
        var textOf = Memoized(processes.SessionFileOf);
        return process => textOf(process.ProcessId).Bind(text => ClaudeSessionFile.For(process, text));
    }

    // The session, once the snapshot is on the task. Its id goes on the record when the start finds it; a start that was not
    // listed in time joins its task later through the poll, and the keeper's tick takes the id from there.
    void Start(TaskItem task, UsageTrip trip)
    {
        var briefed = tasks.Board.Tasks.TryFirst(t => t.Id == task.Id).GetValueOrDefault(task);
        var arguments = Result.Try(() => Directory.CreateDirectory(folder))
            .Map(_ => MemoryInvestigator.StartArguments(manager.State.MemoryInvestigatorModelInEffect, shim,
                MemoryInvestigator.Brief(briefed, trip, shim, zone)));
        if (arguments.IsFailure)
        {
            Failed(task, $"its folder {folder} could not be made: {arguments.Error}");
            return;
        }
        running.Add(Observable.Defer(() => sessions.StartInvestigator(task, folder, arguments.Value, WakeReason.MemoryInvestigation).ToObservable(scheduler))
            .Catch((Exception e) => Observable.Return(Result.Failure<string>(e.Message)))
            .Subscribe(found => found.Match(
                sessionId =>
                {
                    trace?.Invoke($"memory investigator: session {sessionId} started on {task.Id}");
                    keeper.Update(task.Id, record => record with { SessionId = sessionId });
                },
                error => Failed(task, error))));
    }

    // A start that failed: said on the task, where the user looks, marked on the record so the next trip starts the session
    // again (UsageInvestigations.Decide), and an untrusted folder offered for trust as the manager's is (only when
    // TrustRetryingCli could not write the folder's yes itself, or Claude Code refused it all the same), once per
    // investigation: a restart that fails the same way does not ask again. A start Claude Code listed late (LateListing), or
    // one waiting on a question at its start (WaitingAtStart), did start and joins the task, so it is not marked.
    void Failed(TaskItem task, string error)
    {
        trace?.Invoke($"memory investigator: not started on {task.Id}: {error}");
        tasks.Note(task.Id, $"The memory investigator did not start: {error}");
        if (LateListing.Says(error) || WaitingAtStart.Says(error)) return;
        var restarted = (manager.State.MemoryInvestigations ?? []).Any(p => p.TaskId == task.Id && p.Restarts > 0);
        keeper.Update(task.Id, record => record with { StartFailed = true });
        if (!restarted && error.Contains("not trusted", StringComparison.OrdinalIgnoreCase)) actions.OfferTrust(folder, error);
    }

    static string Short(Guid id) => id.ToString()[..8];

    static string Gb(long bytes) => (bytes / GiB).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    public void Dispose()
    {
        keeper.Dispose();
        running.Dispose();
    }
}
