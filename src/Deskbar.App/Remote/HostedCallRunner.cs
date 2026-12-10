using System.Collections.Immutable;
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
    // The task records last sent to the server, by task (UI thread only); emptied on every new connection, so all go again.
    ImmutableDictionary<Guid, string> mirrored = ImmutableDictionary<Guid, string>.Empty;

    // What a prepared call is: run these arguments, answer this at once (a repeat, a refusal), or drop it (too late).
    sealed record Prepared(Maybe<IReadOnlyList<string>> Args, Maybe<ControlReply> Answer);

    // One unit of work, in arrival order: a live call, or a batch of the outbox to replay.
    sealed record Work(Maybe<(ProxyCall Call, DateTimeOffset Arrived)> Live, Maybe<OutboxEntries> Replay);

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
        subscriptions.Add(link.FromServer.OfType<ProxyCall>()
            .Select(call => new Work((call, DateTimeOffset.Now), Maybe<OutboxEntries>.None))
            .Merge(link.FromServer.OfType<OutboxEntries>().Select(batch => new Work(Maybe<(ProxyCall, DateTimeOffset)>.None, batch)))
            .Select(work => Observable.FromAsync(() => work.Live.HasValue ? Handle(work.Live.Value.Call, work.Live.Value.Arrived) : Replay(work.Replay.Value)))
            .Concat()
            .Subscribe(_ => { }, e => trace($"hosted calls: stopped: {e}")));

        // Each new connection to a server that keeps an outbox: say where this PC stands, so the server sends what waits,
        // and send every mirrored task again (the server may have restarted without them).
        subscriptions.Add(link.Changed
            .Select(_ => link.Client.State == LinkState.Connected && link.Client.PeerFeatures.Contains(LinkFeatures.HostedOutbox))
            .DistinctUntilChanged()
            .Where(up => up)
            .ObserveOn(ui)
            .Subscribe(connected =>
            {
                mirrored = ImmutableDictionary<Guid, string>.Empty;
                if (link.Client.PeerId is { } server) Ask(applied.SeqOf(server));
                _ = MirrorTasks();
            }));
        subscriptions.Add(tasks.Changed.Throttle(MirrorQuiet, ui).ObserveOn(ui).Subscribe(changed => _ = MirrorTasks()));
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---- live calls (part A) ----

    async Task Handle(ProxyCall call, DateTimeOffset arrived)
    {
        try
        {
            var prepared = await Observable.Start(() => Prepare(call, arrived, replay: false), ui);
            var reply = prepared.Answer.HasValue
                ? prepared.Answer
                : prepared.Args.HasValue
                    ? Maybe.From(await run(prepared.Args.Value).ConfigureAwait(false))
                    : Maybe<ControlReply>.None;
            if (reply.HasNoValue) return;
            if (prepared.Args.HasValue) await Observable.Start(() => Ran(call.Id, reply.Value), ui);
            var sent = await link.ToServer(new ProxyReply(call.Id, reply.Value.ExitCode, reply.Value.Output)).ConfigureAwait(false);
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
    Prepared Prepare(ProxyCall call, DateTimeOffset arrived, bool replay)
    {
        if (!replay && DateTimeOffset.Now > arrived + call.Budget)
        {
            trace($"hosted calls: {call.Id:N} of {call.SessionId} waited here past its budget; not run");
            return new(Maybe<IReadOnlyList<string>>.None, Maybe<ControlReply>.None);
        }
        PruneReplies();
        if (replies.TryGetValue(call.Id, out var before)) return new(Maybe<IReadOnlyList<string>>.None, before.Reply);
        if (applied.HasRun(call.Id)) return new(Maybe<IReadOnlyList<string>>.None, replay ? Maybe<ControlReply>.None : ControlReply.Fail("This call already ran."));
        if (link.Client.PeerId is not { } server)
            return Refuse("this PC does not know the server's id yet");

        var sessions = tasks.Board.Tasks.SelectMany(t => t.Sessions.Select(s => (Task: t.Id, Session: s))).Where(p => p.Session.Id == call.SessionId).ToList();
        var known = sessions.Any(p => p.Session.Host.HasValue && p.Session.Host.Value == server);
        var listed = starts.Runs(call.TaskId, call.SessionId);
        var first = starts.Waits(call.TaskId) && sessions.All(p => p.Session.Hosted);
        if (!(known || listed || first))
            return Refuse($"session {call.SessionId} is not one this PC sent to {link.Client.PeerMachine ?? "this server"}");

        tasks.RunsOn(call.SessionId, server);
        if (!known) starts.JoinEarly(call.TaskId, call.SessionId);
        var folder = tasks.Board.Tasks.SelectMany(t => t.Sessions).Where(s => s.Id == call.SessionId).MaxBy(s => s.Joined)?.Folder ?? "";
        return new(Maybe.From(HostedCallArgs.Translate(call.Args, folder)), Maybe<ControlReply>.None);

        Prepared Refuse(string why)
        {
            trace($"hosted calls: {call.Id:N} refused: {why}");
            return new(Maybe<IReadOnlyList<string>>.None, ControlReply.Fail($"The PC that owns this task refused the call: {why}."));
        }
    }

    // A call this PC ran: its reply for repeats within the hour, its id on disk for replays (V6).
    void Ran(Guid id, ControlReply reply)
    {
        replies = replies.SetItem(id, (reply, DateTimeOffset.Now));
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
    async Task Replay(OutboxEntries batch)
    {
        if (link.Client.PeerId is not { } server) return;
        foreach (var entry in batch.Entries.OrderBy(e => e.Seq))
        {
            try
            {
                var skip = await Observable.Start(() => entry.Seq <= applied.SeqOf(server), ui);
                if (skip) continue;
                var prepared = await Observable.Start(() => Prepare(entry.Call, entry.At, replay: true), ui);
                if (prepared.Args.HasValue)
                {
                    var reply = await run(prepared.Args.Value).ConfigureAwait(false);
                    await Observable.Start(() => Told(entry, reply), ui);
                }
                else if (prepared.Answer is { HasValue: true, Value.ExitCode: not ControlReply.Ok } refused)
                    trace($"hosted calls: outbox entry {entry.Seq} not applied: {refused.Value.Output}");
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
        await Observable.Start(() => Ask(applied.SeqOf(server)), ui);
    }

    // What a replayed entry answered goes on the task, since the session that made the call was told "queued" long ago: a
    // refusal says what was refused and why; a stop-check's nudge says what Deskbar would have told the session.
    void Told(OutboxEntry entry, ControlReply reply)
    {
        var what = string.Join(' ', entry.Call.Args.TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).Take(3));
        var note = entry.Kind == OutboxKind.StopCheck
            ? BlockReason(reply.Output).Map(reason => $"While this PC was away the session stopped, and Deskbar would have told it: {reason}")
            : reply.ExitCode != ControlReply.Ok
                ? Maybe.From($"While this PC was away the session's `{what}` was refused: {reply.Output}")
                : Maybe<string>.None;
        note.Tap(text => tasks.Note(entry.Call.TaskId, text).TapError(e => trace($"hosted calls: no note on {entry.Call.TaskId}: {e}")));
    }

    // The reason of a Stop hook's "block" answer ({"decision":"block","reason":"..."}), none for any other answer.
    static Maybe<string> BlockReason(string output)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(output) is System.Text.Json.Nodes.JsonObject o
                   && (string?)o["decision"] == "block" && (string?)o["reason"] is { Length: > 0 } reason
                ? reason
                : Maybe<string>.None;
        }
        catch (JsonException)
        {
            return Maybe<string>.None;
        }
    }

    // "Applied up to seq; send what follows." On the pool; a failure is traced, and the next Welcome asks again.
    void Ask(long seq) =>
        _ = Task.Run(async () =>
        {
            var sent = await link.ToServer(new OutboxFrom(seq)).ConfigureAwait(false);
            if (sent.IsFailure) trace($"hosted calls: outbox position {seq} not sent: {sent.Error}");
        });

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(appliedPath)!);
            DurableFile.Write(appliedPath, JsonSerializer.Serialize(applied, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"hosted calls: {appliedPath} not written: {e.Message}");
        }
    }

    // ---- the mirror (part B) ----

    // Every task a hosted session of the connected server works for, or a start waits for, sent to the server as `task show`
    // prints it, when that text changed since it was last sent. The server answers the session's reads and its SessionStart
    // from it while this PC is away. Started on the UI thread; the texts are read through `run`, behind the gate.
    async Task MirrorTasks()
    {
        try
        {
            if (link.Client.State != LinkState.Connected || !link.Client.PeerFeatures.Contains(LinkFeatures.HostedOutbox)
                || link.Client.PeerId is not { } server)
                return;
            var ids = tasks.Board.Tasks
                .Where(t => starts.Waits(t.Id) || t.Sessions.Any(s => s.IsLive && s.Host.HasValue && s.Host.Value == server))
                .Select(t => t.Id)
                .ToList();
            foreach (var id in ids)
            {
                var shown = await run(["task", "show", id.ToString("D")]).ConfigureAwait(false);
                if (shown.ExitCode != ControlReply.Ok) continue;
                var changed = await Observable.Start(() =>
                {
                    if (mirrored.TryGetValue(id, out var last) && last == shown.Output) return false;
                    mirrored = mirrored.SetItem(id, shown.Output);
                    return true;
                }, ui);
                if (!changed) continue;
                var sent = await link.ToServer(new HostedTask(id, shown.Output)).ConfigureAwait(false);
                if (sent.IsFailure) trace($"hosted calls: task {id} not mirrored: {sent.Error}");
            }
        }
        catch (Exception e)
        {
            trace($"hosted calls: the mirror failed: {e}");
        }
    }

    public void Dispose() => subscriptions.Dispose();
}
