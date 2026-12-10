using System.Collections.Immutable;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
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
    // How long an answered call's id is remembered, so a repeat of it runs nothing. PR B makes this durable.
    static readonly TimeSpan RememberRan = TimeSpan.FromHours(1);

    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly HostedStarts starts;
    readonly Func<IReadOnlyList<string>, Task<ControlReply>> run;
    readonly IScheduler ui;
    readonly Action<string> trace;
    readonly CompositeDisposable subscriptions = new();
    // The calls run lately, with their answers (UI thread only).
    ImmutableDictionary<Guid, (ControlReply Reply, DateTimeOffset At)> ran = ImmutableDictionary<Guid, (ControlReply, DateTimeOffset)>.Empty;

    // What a prepared call is: run these arguments, answer this at once (a repeat, a refusal), or drop it (too late).
    sealed record Prepared(Maybe<IReadOnlyList<string>> Args, Maybe<ControlReply> Answer);

    public HostedCallRunner(TaskService tasks, IRemoteLink link, HostedStarts starts, Func<IReadOnlyList<string>, Task<ControlReply>> run,
        IScheduler ui, Action<string> trace)
    {
        this.tasks = tasks;
        this.link = link;
        this.starts = starts;
        this.run = run;
        this.ui = ui;
        this.trace = trace;
        subscriptions.Add(link.FromServer.OfType<ProxyCall>()
            .Select(call => (Call: call, Arrived: DateTimeOffset.Now))
            .Select(c => Observable.FromAsync(() => Handle(c.Call, c.Arrived)))
            .Concat()
            .Subscribe(_ => { }, e => trace($"hosted calls: stopped: {e}")));
    }

    async Task Handle(ProxyCall call, DateTimeOffset arrived)
    {
        try
        {
            var prepared = await Observable.Start(() => Prepare(call, arrived), ui);
            var reply = prepared.Answer.HasValue
                ? prepared.Answer
                : prepared.Args.HasValue
                    ? Maybe.From(await run(prepared.Args.Value).ConfigureAwait(false))
                    : Maybe<ControlReply>.None;
            if (reply.HasNoValue) return;
            if (prepared.Args.HasValue) await Observable.Start(() => Remember(call.Id, reply.Value), ui);
            var sent = await link.ToServer(new ProxyReply(call.Id, reply.Value.ExitCode, reply.Value.Output)).ConfigureAwait(false);
            if (sent.IsFailure) trace($"hosted calls: the answer to {call.Id:N} was not sent: {sent.Error}");
        }
        catch (Exception e)
        {
            // Not expected; one call's failure must not stop the ones after it (Concat would end with the error).
            trace($"hosted calls: {call.Id:N} of {call.SessionId} failed: {e}");
        }
    }

    // On the UI thread: the checks, the hosted context and the translated arguments.
    Prepared Prepare(ProxyCall call, DateTimeOffset arrived)
    {
        if (DateTimeOffset.Now > arrived + call.Budget)
        {
            trace($"hosted calls: {call.Id:N} of {call.SessionId} waited here past its budget; not run");
            return new(Maybe<IReadOnlyList<string>>.None, Maybe<ControlReply>.None);
        }
        Prune();
        if (ran.TryGetValue(call.Id, out var before)) return new(Maybe<IReadOnlyList<string>>.None, before.Reply);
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

    void Remember(Guid id, ControlReply reply) => ran = ran.SetItem(id, (reply, DateTimeOffset.Now));

    void Prune()
    {
        var cut = DateTimeOffset.Now - RememberRan;
        ran = ran.RemoveRange(ran.Where(r => r.Value.At < cut).Select(r => r.Key));
    }

    public void Dispose() => subscriptions.Dispose();
}
