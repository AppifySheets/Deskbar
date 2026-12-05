using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE KEEPER OF AN INVESTIGATOR'S RECORDS, shared by the usage investigator (UsageInvestigationActions) and the memory
// investigator (MemoryInvestigationActions; spec 2026-12-05-memory-investigator-design.md, section 5). It is the part of
// the usage investigator that was never about usage: the stop of an investigator whose question is up, and the record that
// follows its session. It was extracted from UsageInvestigationActions unchanged in behaviour (the words of the trace
// lines differ only by `tracePrefix`, "usage investigator" or "memory investigator").
//
//   TICK, on every sessions poll (the rule is UsageInvestigations.Ticked): the record's session id follows the task, and
//   once the investigation's task waits on the user (its `task ask` is up) and its session is listed with a process and
//   idle in every read for a minute (SessionKeeper.StopAfter, so an alert sent after the ask is not cut off), Deskbar stops
//   it with `claude stop`: a question can wait hours, and an idle background session holds a process for nothing. While it
//   rests so, the sessions' keeper does not resume it (UsageInvestigations.Resting, passed to ClaudeSessions as
//   `leaveAlone`). The user's answer resumes it by the comment roads like any task session.
//
//   COST: each stop traces what the session has cost so far (tokens and dollars from its transcript), so an
//   investigation's own price is on record.
//
// WHICH RECORDS: the two investigators keep their own lists (AppState.UsageInvestigations, AppState.MemoryInvestigations),
// so the keeper takes them as a getter and a saver. It subscribes to `sessions.Live` itself.
//
// THREADS: Tick runs on `scheduler`, the UI thread in the app, so the board and the state are only touched there. The
// transcripts are read on the task pool and the answer brought back with ObserveOn.
public sealed class InvestigationKeeper : IDisposable
{
    readonly Func<IReadOnlyList<UsageInvestigation>> records;
    readonly Action<IReadOnlyList<UsageInvestigation>, DateTimeOffset> save;
    readonly TaskService tasks;
    readonly ClaudeSessions sessions;
    readonly IScheduler scheduler;
    readonly Action<string>? trace;
    readonly string tracePrefix;

    // The stops in flight and the cost reads, ended on Dispose; the tick's subscription; the stops in flight, by session
    // id, so a slow `claude stop` is not issued again by the next tick.
    readonly CompositeDisposable running = new();
    readonly SerialDisposable ticks = new();
    readonly HashSet<string> stopping = new(StringComparer.OrdinalIgnoreCase);

    // When each listed session was first seen idle in an unbroken run of reads (Tick), for the minute a stop waits.
    IReadOnlyDictionary<string, DateTimeOffset> idleSince = new Dictionary<string, DateTimeOffset>();

    /// <param name="records">The investigator's records now (AppState.UsageInvestigations or AppState.MemoryInvestigations).</param>
    /// <param name="save">Stores the records (WorkspaceManager.SetUsageInvestigations or SetMemoryInvestigations).</param>
    /// <param name="scheduler">Where the tick runs and answers land: the UI thread in the app.</param>
    /// <param name="tracePrefix">What each trace line starts with, "usage investigator" or "memory investigator".</param>
    public InvestigationKeeper(Func<IReadOnlyList<UsageInvestigation>> records, Action<IReadOnlyList<UsageInvestigation>, DateTimeOffset> save,
        TaskService tasks, ClaudeSessions sessions, IScheduler scheduler, Action<string>? trace, string tracePrefix)
    {
        this.records = records;
        this.save = save;
        this.tasks = tasks;
        this.sessions = sessions;
        this.scheduler = scheduler;
        this.trace = trace;
        this.tracePrefix = tracePrefix;
        ticks.Disposable = sessions.Live.ObserveOn(scheduler).Subscribe(Tick,
            error => trace?.Invoke($"{tracePrefix}: ticks stopped by {error.Message}"));
    }

    /// <summary>The record of <paramref name="taskId"/> changed and stored (the rest as they are).</summary>
    public void Update(Guid taskId, Func<UsageInvestigation, UsageInvestigation> change) =>
        save(records().Select(p => p.TaskId == taskId ? change(p) : p).ToList(), scheduler.Now);

    // One tick of the sessions poll. Called on `scheduler`. Core decides (UsageInvestigations.Ticked: the record's session id,
    // whether a stop is due, when Stopped clears); this keeps the idle clocks and issues the stops.
    void Tick(IReadOnlyCollection<ClaudeAgent> listed)
    {
        var at = scheduler.Now;
        // Each listed idle session keeps the moment it was first seen idle; one seen busy, or not listed, starts over.
        idleSince = listed.Where(agent => !agent.Busy).Select(agent => agent.SessionId).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(id => id, id => idleSince.TryGetValue(id, out var since) ? since : at, StringComparer.OrdinalIgnoreCase);
        var past = records();
        var ticked = past
            .Select(record => UsageInvestigations.Ticked(record, tasks.Board.Tasks.TryFirst(t => t.Id == record.TaskId), listed,
                id => idleSince.TryGetValue(id, out var since) ? since : at, at))
            .ToList();
        var now = ticked.Select(t => t.Record).ToList();
        if (!now.SequenceEqual(past)) save(now, at);
        // A stop already on its way (a slow `claude stop`) is not issued again by this tick.
        ticked.Where(t => t.Stop.HasValue && stopping.Add(t.Stop.Value.SessionId)).ToList()
            .ForEach(t => tasks.Board.Tasks.TryFirst(task => task.Id == t.Record.TaskId)
                .Match(task => Stop(t.Stop.Value, task), () => stopping.Remove(t.Stop.Value.SessionId)));
    }

    // `claude stop` for an investigator whose question is up, and what it has cost so far in the trace. Stopped goes on the
    // record only once the stop succeeded (review, nit): a refused stop is tried again at a later tick.
    void Stop(ClaudeAgent agent, TaskItem task)
    {
        trace?.Invoke($"{tracePrefix}: stopping {agent.SessionId}, its question on {task.Id} is up");
        // The agent's own folder stands in for a session the task does not list yet: it is where its transcript is.
        var session = task.Sessions.TryFirst(s => string.Equals(s.Id, agent.SessionId, StringComparison.OrdinalIgnoreCase))
            .GetValueOrDefault(new TaskSession(agent.SessionId, agent.Folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None));
        running.Add(Observable.Defer(() => sessions.StopNow(ShortIdOf(agent)).ToObservable(scheduler))
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .Subscribe(stopped =>
            {
                stopping.Remove(agent.SessionId);
                stopped.Match(
                    () => Update(task.Id, record => record with { Stopped = true }),
                    e => trace?.Invoke($"{tracePrefix}: {agent.SessionId} not stopped: {e}"));
                TraceCost(session);
            }));
    }

    // The run's tokens and dollars at API prices so far, read from its transcript off the UI thread.
    void TraceCost(TaskSession session)
    {
        if (trace is null) return;
        running.Add(Observable.Start(() => sessions.TranscriptOf(session).Map(path => ClaudeUsage.CallsOf(LinesOf(path))), TaskPoolScheduler.Default)
            .Subscribe(calls => trace(calls.Match(
                found => $"{tracePrefix}: {session.Id} has cost {found.Sum(c => c.Tokens):N0} tokens, ${found.Sum(c => c.Dollars):0.00} in {found.Count} calls",
                () => $"{tracePrefix}: {session.Id}'s transcript not found, its cost unknown")),
                error => trace($"{tracePrefix}: {session.Id}'s cost not read: {error.Message}")));
    }

    /// <summary>A transcript's lines, read while Claude Code may be writing it (shared read and write). A failure is traced and reads as none.</summary>
    public IReadOnlyList<string> LinesOf(string path) =>
        Result.Try(() =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return (IReadOnlyList<string>)reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            })
            .TapError(e => trace?.Invoke($"{tracePrefix}: {path} not read: {e}"))
            .GetValueOrDefault([]);

    // A background session's short id is the first eight characters of its id when the list does not give it (measured).
    static string ShortIdOf(ClaudeAgent agent) =>
        agent.ShortId.GetValueOrDefault(agent.SessionId[..Math.Min(8, agent.SessionId.Length)]);

    public void Dispose()
    {
        ticks.Dispose();
        running.Dispose();
    }
}
