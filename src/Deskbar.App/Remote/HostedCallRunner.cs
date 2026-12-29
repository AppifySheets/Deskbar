using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.IO;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Persistence;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App.Remote;

// THE CLIENT RUNS WHAT A HOSTED SESSION REPORTS (remote sessions step 4, plan
// docs/superpowers/plans/2026-12-10-remote-sessions-step4.md, PR A item 4).
//
// A session the paired server runs for one of this PC's tasks makes its hook calls and task commands on the server, and
// the server carries each one here (ProxyCall). This class runs it through the same entry the pipe uses (RemoteControl.
// Execute, behind the one gate App.RunControl keeps, review V2), so every rule the hooks and commands have (the Stop
// hook's checks, `task done`'s refusals, the briefings) runs once, here, against the task. The answer goes back
// (ProxyReply) and the server hands it to the session.
//
// Before running a call:
// - A call this PC could not start within its budget of receiving it is dropped: by then the server has answered the
//   session itself and told it the command may have to be checked (review V8). Measured on this PC's clock from the
//   moment the call arrived, never against a moment the server named: the clocks need not agree (review of PR A, 1).
// - A call already run (the same id) gets its first answer again and runs nothing (PR B's outbox repeats calls).
// - Only a session this PC sent to the server is accepted (review V11): one already on a task as the server's, one the
//   server's latest rows say it runs for the task, or the first call of a start still waiting here.
// - TaskService is told the session runs on the server (RunsOn), so every entry a handler makes for it carries the
//   server's id (review V1), and its first call joins it to its task (HostedStarts.JoinEarly), so its SessionStart is
//   briefed as the task's session rather than offered a task.
// - The server's folders become this PC's (HostedCallArgs.Translate).
//
// Several servers (docs/superpowers/specs/2026-12-12-server-first-placement-design.md, PR 1): every call carries the server
// it came from. It is checked against that server (a session is accepted only from the server that runs it), answered to
// that server, and its outbox position is kept per server (HostedApplied already was). Each server that connects is asked
// for its outbox and sent the mirror of the tasks its sessions work for.
//
// Threads: calls arrive on the link's receive loop and are handled one at a time, in order (Concat), each checked on the
// UI thread (the board and HostedStarts live there) and run through `run`, which waits its turn at the gate without
// blocking whatever thread it is entered on and then posts to the dispatcher.
public sealed class HostedCallRunner : IDisposable
{
    // How long an answered call's reply is kept in memory, so a repeat of it gets the same answer without running. Its id
    // is kept far longer, on disk (HostedApplied), which is what stops a replay running it again.
    static readonly TimeSpan RememberReplies = TimeSpan.FromHours(1);
    // How quiet the board must be before the mirror is sent: one burst of changes sends each task once.
    static readonly TimeSpan MirrorQuiet = TimeSpan.FromSeconds(2);
    // How often every mirrored task is read again whether or not its record changed (Deskbar task 0a237a4a). Between sweeps
    // a board change reads only the tasks whose TaskItem is a new instance; a sweep catches what a task's `task show` takes
    // from the rest of the board (its order, its parent's or duplicate's title, its subtasks, the start queue's waitsToStart).
    static readonly TimeSpan MirrorSweep = TimeSpan.FromMinutes(5);

    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly HostedStarts starts;
    readonly Func<IReadOnlyList<string>, Task<ControlReply>> run;
    readonly IScheduler ui;
    readonly Action<string> trace;
    readonly string appliedPath;
    readonly CompositeDisposable subscriptions = new();
    // The live calls answered lately, with their answers (UI thread only).
    ImmutableDictionary<Guid, (ControlReply Reply, DateTimeOffset At)> replies = ImmutableDictionary<Guid, (ControlReply, DateTimeOffset)>.Empty;
    // What this PC applied, per server, and the ids of the calls it ran (UI thread only; applied.json).
    HostedApplied applied;
    // The task records last sent to each server, by server and task (UI thread only); a server's are emptied on each new
    // connection to it, so all go again.
    ImmutableDictionary<(Guid Server, Guid Task), string> mirrored = ImmutableDictionary<(Guid Server, Guid Task), string>.Empty;
    // The TaskItem each mirrored task was read from last, by server and task (UI thread only), emptied with `mirrored`.
    // The board is immutable and replaces only the tasks a change touches, so the same instance means the task itself did
    // not change and its `task show` need not run again until the next sweep (Deskbar task 0a237a4a: every board change
    // used to read every hosted task, about 1,000 `task show` calls an hour on the UI thread, in bursts of one per task).
    ImmutableDictionary<(Guid Server, Guid Task), TaskItem> readFrom = ImmutableDictionary<(Guid Server, Guid Task), TaskItem>.Empty;

    // What a prepared call is: run these arguments, answer this at once (a repeat, a refusal), or drop it (too late).
    sealed record Prepared(Maybe<IReadOnlyList<string>> Args, Maybe<ControlReply> Answer);

    // One unit of work, in arrival order: a live call, or a batch of the outbox to replay, and the server it came from.
    sealed record Work(Guid Server, Maybe<(ProxyCall Call, DateTimeOffset Arrived)> Live, Maybe<OutboxEntries> Replay);

    public HostedCallRunner(TaskService tasks, IRemoteLink link, HostedStarts starts, Func<IReadOnlyList<string>, Task<ControlReply>> run,
        string stateFolder, IScheduler ui, Action<string> trace)
    {
        this.tasks = tasks;
        this.link = link;
        this.starts = starts;
        this.run = run;
        this.ui = ui;
        this.trace = trace;
        appliedPath = Path.Combine(stateFolder, "applied.json");
        applied = DurableFile.Read(appliedPath, text => JsonSerializer.Deserialize<HostedApplied>(text, Json) ?? HostedApplied.Empty,
            HostedApplied.Empty, trace).GetValueOrDefault(HostedApplied.Empty).Pruned(DateTimeOffset.Now);

        // Live calls and outbox batches share one queue, so they run in the order they came. The server sends no live call
        // while entries wait for this PC (review V4), so a replay never runs behind a newer live call.
        subscriptions.Add(link.FromServer.Of<ProxyCall>()
            .Select(m => new Work(m.Server, (m.Message, DateTimeOffset.Now), Maybe<OutboxEntries>.None))
            .Merge(link.FromServer.Of<OutboxEntries>().Select(m => new Work(m.Server, Maybe<(ProxyCall, DateTimeOffset)>.None, m.Message)))
            .Select(work => Observable.FromAsync(() => work.Live.HasValue
                ? Handle(work.Server, work.Live.Value.Call, work.Live.Value.Arrived)
                : Replay(work.Server, work.Replay.Value)))
            .Concat()
            .Subscribe(_ => { }, e => trace($"hosted calls: stopped: {e}")));

        // Each new connection to a server that keeps an outbox: say where this PC stands, so the server sends what waits,
        // and send every mirrored task again (the server may have restarted without them).
        // StartWith: a connection made before this subscription (the link starts early in App) counts too (review of PR B,
        // finding 2); the server also sends what waits on its own, so a lost ask costs half a minute, not the outbox.
        // Per server: the set of servers up now against the set up before, so each one that has just come up counts once.
        subscriptions.Add(link.Changed.StartWith(Unit.Default)
            .Select(_ => OutboxServers())
            .Scan((Before: ImmutableHashSet<Guid>.Empty, Now: ImmutableHashSet<Guid>.Empty), (seen, now) => (seen.Now, now))
            .Select(seen => seen.Now.Except(seen.Before))
            .Where(arrived => arrived.Count > 0)
            .ObserveOn(ui)
            .Subscribe(arrived =>
            {
                mirrored = mirrored.RemoveRange(mirrored.Keys.Where(k => arrived.Contains(k.Server)));
                readFrom = readFrom.RemoveRange(readFrom.Keys.Where(k => arrived.Contains(k.Server)));
                arrived.ToList().ForEach(server => Ask(server, applied.SeqOf(server)));
                _ = MirrorTasks(sweep: true);
            }));
        // Sample, not Throttle: a board that changes every second still sends the mirror every MirrorQuiet. Only the tasks
        // the change touched are read (readFrom); the sweep below reads the rest now and then.
        subscriptions.Add(tasks.Changed.Sample(MirrorQuiet, ui).ObserveOn(ui).Subscribe(changed => _ = MirrorTasks(sweep: false)));
        subscriptions.Add(Observable.Interval(MirrorSweep, ui).Subscribe(tick => _ = MirrorTasks(sweep: true)));
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // The servers connected now that keep an outbox (and so take the mirror). Safe from any thread.
    ImmutableHashSet<Guid> OutboxServers() =>
        link.Servers.Where(s => s.Offers(LinkFeatures.HostedOutbox)).Select(s => s.Id).ToImmutableHashSet();

    // A server's machine for a message, as before several servers: its Welcome's name, else the fallback.
    string MachineOf(Guid server, string fallback) =>
        link.Servers.Find(server).Match(s => s.Status.PeerMachine ?? fallback, () => fallback);

    // ---- live calls (part A) ----

    async Task Handle(Guid server, ProxyCall call, DateTimeOffset arrived)
    {
        try
        {
            var prepared = await Observable.Start(() => Prepare(server, call, arrived, replay: false), ui);
            // A run's answer names the calling session's folder as the server knows it (HostedCallArgs.ReplyForServer,
            // Deskbar task 54972e42): its `task show` must not send it to a folder only this PC has.
            var reply = prepared.Answer.HasValue
                ? prepared.Answer
                : prepared.Args.HasValue
                    ? Maybe.From(ForServer(await run(prepared.Args.Value).ConfigureAwait(false), call))
                    : Maybe<ControlReply>.None;
            if (reply.HasNoValue) return;
            // The id goes on disk only for a call answered late (review of PR B, finding 5): one the server may have given
            // up on and queued, so the replay must skip it. A call answered in time is never queued, and writing every
            // hook's id (one per tool call) would grow applied.json and fsync it on the UI thread for each.
            // The send below may wait up to PictureCarryingLink.ReplyWait for a task picture the answer names, so that wait
            // counts towards "late" too.
            var late = DateTimeOffset.Now + Core.Remote.PictureCarryingLink.ReplyWait - arrived > call.Budget / 2;
            if (prepared.Args.HasValue) await Observable.Start(() => Ran(call.Id, reply.Value, late), ui);
            // The answer goes back to the server the call came from, the one whose session waits for it.
            // Measured before it goes (HostedCallFallback.Fitted, "AN ANSWER TOO BIG FOR THE LINK"): an answer over the
            // link's frame would make the server cut the whole link, and the session would only hear its PC is away.
            // A Stop hook answered with a nudge names its wake (ControlReply.Wake), so the server's ledger records it beside
            // the session's transcript (report Deskbar-reports #166). A repeat of the call carries it again; the server
            // records it only for the answer that resolves its call (HostedCalls.Resolve), never twice.
            var full = new ProxyReply(call.Id, reply.Value.ExitCode, reply.Value.Output)
            {
                Wake = reply.Value.Wake is { } wake ? WakeLedger.Name(wake) : null,
            };
            var fitted = HostedCallFallback.Fitted(full, call.Args);
            if (!ReferenceEquals(fitted, full)) trace($"hosted calls: the answer to {call.Id:N} ({string.Join(' ', call.Args.Take(2))}) is too big for the link; a short failure goes instead");
            var sent = await link.ToServer(server, fitted).ConfigureAwait(false);
            if (sent.IsFailure) trace($"hosted calls: the answer to {call.Id:N} was not sent: {sent.Error}");
        }
        catch (Exception e)
        {
            // Not expected; one call's failure must not stop the ones after it (Concat would end with the error).
            trace($"hosted calls: {call.Id:N} of {call.SessionId} failed: {e}");
        }
    }

    // On the UI thread: the checks, the hosted context and the translated arguments. A replay has no budget: it is applied
    // whenever this PC gets it, and its answer goes on the task, not to the session.
    Prepared Prepare(Guid server, ProxyCall call, DateTimeOffset arrived, bool replay)
    {
        if (!replay && DateTimeOffset.Now > arrived + call.Budget)
        {
            trace($"hosted calls: {call.Id:N} of {call.SessionId} waited here past its budget; not run");
            return new(Maybe<IReadOnlyList<string>>.None, Maybe<ControlReply>.None);
        }
        PruneReplies();
        if (replies.TryGetValue(call.Id, out var before)) return new(Maybe<IReadOnlyList<string>>.None, before.Reply);
        if (applied.HasRun(call.Id)) return new(Maybe<IReadOnlyList<string>>.None, replay ? Maybe<ControlReply>.None : ControlReply.Fail("This call already ran."));

        var sessions = tasks.Board.Tasks.SelectMany(t => t.Sessions.Select(s => (Task: t.Id, Session: s))).Where(p => p.Session.Id == call.SessionId).ToList();
        var known = sessions.Any(p => p.Session.Host.HasValue && p.Session.Host.Value == server);
        var listed = starts.Runs(call.TaskId, call.SessionId, server);
        var first = starts.WaitsFor(call.TaskId, server) && sessions.All(p => p.Session.Hosted);
        // The conversation a /clear began in a session this server runs for the task (Deskbar task 5d29f42c): its SessionStart
        // comes right after the SessionEnd that marked the old one replaced, before the server's rows can name the new id.
        // The server may still file the session under the id the task had before it was made anew (TaskItem.FormerIds).
        var cleared = tasks.Board.Tasks
            .TryFirst(t => t.IsOpen && (t.Id == call.TaskId || t.FormerIds.Contains(call.TaskId)))
            .Where(t => t.Sessions.MaxBy(s => s.Joined) is { ReplacedAt.HasValue: true, Host: { HasValue: true } host } && host.Value == server);
        var afterClear = cleared.Map(t => DateTimeOffset.Now - t.Sessions.MaxBy(s => s.Joined)!.ReplacedAt.Value <= TaskBoard.ClearedWithin).GetValueOrDefault(false);
        if (!(known || listed || first || afterClear))
            return Refuse($"session {call.SessionId} is not one this PC sent to {MachineOf(server, "this server")}");
        // A session that continued on this PC while this server was away (Deskbar task b7135fd2, SessionMover.ContinueHere):
        // its entry names this PC, and the copy the server still lists is ended once it is back. Its calls meanwhile would
        // write that copy's lines and notes on the task and name the server as the session's host again (review finding 1).
        if (!known && sessions.Any(p => !p.Session.Hosted))
            return Refuse($"session {call.SessionId} continues on this PC now; its copy on {MachineOf(server, "this server")} is ended");

        tasks.RunsOn(call.SessionId, server);
        // A cleared session's successor takes its place with the task's status kept, as one on this PC does
        // (TaskService.JoinAfterClear): /clear on a Done task is not its work starting again.
        if (!known && !first && cleared.HasValue)
            tasks.Rejoin(cleared.Value.Id, tasks.NewSession(call.SessionId, cleared.Value.Sessions.MaxBy(s => s.Joined)!.Folder))
                .TapError(e => trace($"hosted calls: {call.SessionId} did not take the cleared session's place on {cleared.Value.Id}: {e}"));
        else if (!known) starts.JoinEarly(call.TaskId, call.SessionId, server);
        var folder = tasks.Board.Tasks.SelectMany(t => t.Sessions).Where(s => s.Id == call.SessionId).MaxBy(s => s.Joined)?.Folder ?? "";
        // The session's id goes along as its `--caller-session`, as a session on this PC sends its own (ControlArguments.
        // WithCallerSession): the server took the session's off before sending the call. Read by `task restart`, which waits
        // for the turn to end when the caller is the session it would move (Deskbar-reports #108). Only for `task`, `report`,
        // `project` and `goal` (ControlArguments.AboutTheCallerSession), and RemoteControl.Execute takes it off again before any handler sees the arguments.
        return new(Maybe.From(ControlArguments.WithCallerSession(HostedCallArgs.Translate(call.Args, folder), call.SessionId)), Maybe<ControlReply>.None);

        Prepared Refuse(string why)
        {
            trace($"hosted calls: {call.Id:N} refused: {why}");
            return new(Maybe<IReadOnlyList<string>>.None, ControlReply.Fail($"The PC that owns this task refused the call: {why}."));
        }
    }

    // The answer with the caller's own session entry naming its folder on the server the call came from (see Handle).
    static ControlReply ForServer(ControlReply reply, ProxyCall call) =>
        reply with { Output = HostedCallArgs.ReplyForServer(reply.Output, call.SessionId, HostedCallArgs.ServerFolder(call.Args)) };

    // A call this PC ran: its reply for repeats within the hour, and, when it was late, its id on disk for replays (V6).
    void Ran(Guid id, ControlReply reply, bool durable)
    {
        replies = replies.SetItem(id, (reply, DateTimeOffset.Now));
        if (!durable) return;
        applied = applied.WithRun(id, DateTimeOffset.Now);
        Save();
    }

    void PruneReplies()
    {
        var cut = DateTimeOffset.Now - RememberReplies;
        replies = replies.RemoveRange(replies.Where(r => r.Value.At < cut).Select(r => r.Key));
    }

    // ---- the outbox (part B) ----

    // A batch of what the session reported while this PC was away, applied in seq order through the same checks and
    // handlers as a live call. After each entry the seq (and the call's id) is on disk before the next runs, so a crash
    // between two entries repeats neither (V6). Then the server is told where this PC stands, and sends the next batch.
    async Task Replay(Guid server, OutboxEntries batch)
    {
        foreach (var entry in batch.Entries.OrderBy(e => e.Seq))
        {
            try
            {
                var skip = await Observable.Start(() => entry.Seq <= applied.SeqOf(server), ui);
                if (skip) continue;
                var prepared = await Observable.Start(() => Prepare(server, entry.Call, entry.At, replay: true), ui);
                // Run, or the answer it already had: a call that ran live but too late for the server, which queued it, has
                // its reply remembered, and a refusal there must still reach the task (review of PR B, finding 3); so does
                // a refusal of the entry itself (a session this PC no longer knows).
                var reply = prepared.Args.HasValue
                    ? Maybe.From(await run(prepared.Args.Value).ConfigureAwait(false))
                    : prepared.Answer;
                if (reply.HasValue) await Observable.Start(() => Told(entry, reply.Value), ui);
            }
            catch (Exception e)
            {
                trace($"hosted calls: outbox entry {entry.Seq} failed: {e}");
            }
            await Observable.Start(() =>
            {
                applied = applied.WithRun(entry.Call.Id, DateTimeOffset.Now).WithSeq(server, entry.Seq);
                Save();
            }, ui);
        }
        await Observable.Start(() => Ask(server, applied.SeqOf(server)), ui);
    }

    // A refusal of a replayed entry goes on the task, since the session that made the call was told "queued" long ago and
    // will never see the answer: what was refused and why. (A Notes comment wakes no session: TaskService.Note.)
    void Told(OutboxEntry entry, ControlReply reply)
    {
        if (reply.ExitCode == ControlReply.Ok) return;
        var what = string.Join(' ', entry.Call.Args.TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).Take(3));
        tasks.Note(entry.Call.TaskId, $"While this PC was away the hosted session's `{what}` was queued, and refused here on its return: {reply.Output}")
            .TapError(e => trace($"hosted calls: no note on {entry.Call.TaskId}: {e}"));
    }

    // "Applied up to seq; send what follows", to one server. On the pool; a failure is traced, and the next Welcome asks again.
    void Ask(Guid server, long seq) =>
        _ = Task.Run(async () =>
        {
            var sent = await link.ToServer(server, new OutboxFrom(seq)).ConfigureAwait(false);
            if (sent.IsFailure) trace($"hosted calls: outbox position {seq} not sent: {sent.Error}");
        });

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(appliedPath)!);
            applied = applied.Pruned(DateTimeOffset.Now);
            DurableFile.Write(appliedPath, JsonSerializer.Serialize(applied, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"hosted calls: {appliedPath} not written: {e.Message}");
        }
    }

    // ---- the mirror (part B) ----

    // Every task a hosted session of a connected server works for, or a start waits for, sent to that server as `task show`
    // prints it, when that text changed since it was last sent to it. The server answers the session's reads and its SessionStart
    // from it while this PC is away. Started on the UI thread; the texts are read through `run`, behind the gate.
    // Each `task show` runs RemoteControl on the UI thread, so a task is read only when it could have changed: its TaskItem
    // is a new instance since it was last read for this server (readFrom), or `sweep` asks for every task (the periodic
    // sweep, a new connection). A board change that touched no hosted task reads nothing.
    async Task MirrorTasks(bool sweep)
    {
        // One at a time (review of PR B): two runs interleaved could send an older text after a newer one. A run asked for
        // while one is going runs once that one ends, as a sweep if any of the runs asked for meanwhile was one.
        if (!mirroring.Wait(0))
        {
            Interlocked.Or(ref mirrorAgain, sweep ? AgainSweep : AgainChanged);
            // The run may have released and read mirrorAgain between the Wait and the Or (its finally runs on a pool
            // thread), which would leave the flag set with no run to see it. Try once more: still held means the run's
            // finally has yet to read the flag; free means take the run here, with every request waiting.
            if (!mirroring.Wait(0)) return;
            sweep |= (Interlocked.Exchange(ref mirrorAgain, 0) & AgainSweep) != 0;
        }
        try
        {
            foreach (var server in OutboxServers())
            {
                // Read on the UI thread: the board and the waiting starts live there.
                // Each task is taken with the instance it is read from, recorded in readFrom once its text is read. A task
                // that changes after this read is a new instance again, so the next run reads it once more.
                var due = await Observable.Start(() => tasks.Board.Tasks
                    .Where(t => starts.WaitsFor(t.Id, server) || t.Sessions.Any(s => s.IsLive && s.Host.HasValue && s.Host.Value == server))
                    .Where(t => sweep || !readFrom.TryGetValue((server, t.Id), out var last) || !ReferenceEquals(last, t))
                    .Select(t => (t.Id, Item: t))
                    .ToList(), ui);
                foreach (var (id, item) in due)
                {
                    var shown = await run(["task", "show", id.ToString("D")]).ConfigureAwait(false);
                    if (shown.ExitCode != ControlReply.Ok) continue;
                    var changed = await Observable.Start(() =>
                    {
                        readFrom = readFrom.SetItem((server, id), item);
                        if (mirrored.TryGetValue((server, id), out var last) && last == shown.Output) return false;
                        mirrored = mirrored.SetItem((server, id), shown.Output);
                        return true;
                    }, ui);
                    if (!changed) continue;
                    var sent = await link.ToServer(server, new HostedTask(id, shown.Output)).ConfigureAwait(false);
                    if (sent.IsFailure)
                    {
                        trace($"hosted calls: task {id} not mirrored to {server}: {sent.Error}");
                        // Forget it was sent, so the next run reads and sends it again rather than waiting for a change or
                        // the sweep (the record and the instance were both marked done before the send).
                        await Observable.Start(() =>
                        {
                            mirrored = mirrored.Remove((server, id));
                            readFrom = readFrom.Remove((server, id));
                        }, ui);
                    }
                }
            }
        }
        catch (Exception e)
        {
            trace($"hosted calls: the mirror failed: {e}");
        }
        finally
        {
            mirroring.Release();
            var again = Interlocked.Exchange(ref mirrorAgain, 0);
            if (again != 0) ui.Schedule(() => _ = MirrorTasks(sweep: (again & AgainSweep) != 0));
        }
    }

    readonly SemaphoreSlim mirroring = new(1, 1);
    // The runs asked for while one was going, as flags: any (AgainChanged) and whether one of them was a sweep.
    int mirrorAgain;
    const int AgainChanged = 1;
    const int AgainSweep = 2;

    public void Dispose() => subscriptions.Dispose();
}
