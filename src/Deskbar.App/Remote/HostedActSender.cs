using System.Collections.Immutable;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App.Remote;

// THE CLIENT SENDS ITS COMMENTS, STOPS AND ENDS TO A HOSTED SESSION (remote sessions step 5, part A; design
// docs/superpowers/specs/2026-12-07-remote-sessions-design.md, "Task to session").
//
// Petre, on a task whose session ran on the server, under "comments do not reach it there yet": "shit, why not?". Until
// now a hosted session could talk to its task (step 4) and the task could not talk back. Now:
//   * CommentWaker asks Takes for a task's hosted session, and when it does, plans WakePlan.Server and hands the message
//     here (Comment) instead of writing CommentWake.HostedNote;
//   * Stop (ClaudeTaskActions.StopTurn) and End (ClaudeSessions.EndSession) hand theirs here too.
// Each becomes a HostedAct in a queue (HostedActQueue), saved to remote\acts.json so a restart of this PC keeps it, and goes
// to the server that runs the session as soon as that server is connected and offers LinkFeatures.HostedActs; again every
// minute until its HostedActDone comes back. The server picks the road (RemoteHosting.Act, HostedSessionActs), and the
// answer says which:
//   * a comment that went into the inbox is marked Sent, one that resumed the session Read, as CommentWaker marks its own;
//   * a refusal is written on the task, so a comment never vanishes in silence;
//   * an end marks the task's entry ended by the user, as End does here.
// An act that has waited GiveUp (two days) for its server is dropped and said on the task.
//
// What Takes says: the session's server is still paired, and its latest rows still name the session (a server keeps a
// record a day after the session ended, so a comment then resumes it there), or no rows have come from it since this PC
// started (it may be asleep; the act waits). A connected server that does not offer HostedActs is an older Deskbar: Takes
// says no, and the waker writes HostedNote, which says to update it.
//
// Threads: everything on the UI thread (`ui`): the queue, the tasks, the link's messages observed there.
public sealed class HostedActSender : IDisposable
{
    static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly HostedStarts starts;
    readonly IScheduler ui;
    readonly Action<string> trace;
    readonly string path;
    readonly CompositeDisposable subscriptions = new();
    HostedActQueue queue;

    public HostedActSender(TaskService tasks, IRemoteLink link, HostedStarts starts, string stateFolder, IScheduler ui, Action<string> trace)
    {
        this.tasks = tasks;
        this.link = link;
        this.starts = starts;
        this.ui = ui;
        this.trace = trace;
        path = Path.Combine(stateFolder, "acts.json");
        queue = Load(path, trace);
        subscriptions.Add(link.FromServer.Of<HostedActDone>().ObserveOn(ui).Subscribe(m => Answered(m.Server, m.Message)));
        // On every change of the link (a server connecting) and every Tick: send what is due, drop what waited too long.
        subscriptions.Add(link.Changed.Select(_ => System.Reactive.Unit.Default)
            .Merge(Observable.Interval(Tick, ui).Select(_ => System.Reactive.Unit.Default))
            .ObserveOn(ui).Subscribe(_ => Pump()));
    }

    /// <summary>Whether a message, stop or end for this hosted session can go to its server (see the header).</summary>
    public bool Takes(TaskSession session) =>
        session.Host.HasValue
        && link.Servers.FirstOrDefault(s => s.Id == session.Host.Value) is { } server
        && !(server.Status.State == LinkState.Connected && !server.Status.PeerFeatures.Contains(LinkFeatures.HostedActs))
        && starts.Knows(server.Id, session.Id).GetValueOrDefault(true);

    /// <summary>
    /// A message for the hosted session (CommentWaker's WakePlan.Server): queued and sent. <paramref name="comments"/>: the
    /// user's comments it carries, marked once the server says where they went.
    /// </summary>
    public void Comment(Guid taskId, TaskSession session, string message, IReadOnlyCollection<Guid> comments) =>
        Queue(taskId, session, HostedActKind.Comment, message, comments);

    /// <summary>The Stop button for a hosted session: its turn stopped on the server, the session kept idle.</summary>
    public Result Stop(Guid taskId, TaskSession session) => Once(taskId, session, HostedActKind.Stop);

    /// <summary>End for a hosted session: stopped and killed on the server, marked ended by the user here once it is.</summary>
    public Result End(Guid taskId, TaskSession session) => Once(taskId, session, HostedActKind.End);

    // A stop or an end is queued once per session while one waits (a second click adds nothing).
    Result Once(Guid taskId, TaskSession session, string kind)
    {
        if (!Takes(session)) return Result.Failure(CommentWake.HostedNote);
        if (queue.Waits(session.Id, kind)) return Result.Success();
        Queue(taskId, session, kind, "", []);
        return Result.Success();
    }

    void Queue(Guid taskId, TaskSession session, string kind, string text, IReadOnlyCollection<Guid> comments)
    {
        var act = new HostedAct(Guid.NewGuid(), taskId, session.Id, kind, text);
        queue = queue.With(new PendingAct(act, session.Host.Value, comments.ToValueList(), ui.Now, ui.Now));
        Save();
        trace($"hosted acts: {kind} {act.Id:N} queued for {session.Id} of task {taskId} on {MachineOf(session.Host.Value)}");
        // Said on the task while the server is away, so a comment is not taken for lost.
        if (!Connected(session.Host.Value) && kind == HostedActKind.Comment && comments.Count > 0)
            tasks.Note(taskId, $"{MachineOf(session.Host.Value)} is not connected; the comment goes as soon as it is.");
        Pump();
    }

    // Sends what is due to the servers that can take it, and says on their tasks what waited too long.
    void Pump()
    {
        var (kept, expired) = queue.Expire(ui.Now);
        if (expired.Count > 0)
        {
            queue = kept;
            Save();
            expired.ToList().ForEach(p => tasks.Note(p.Act.TaskId,
                $"Not sent to Claude on {MachineOf(p.Server)}: it was not reachable for two days. Comment again to try once more."));
        }
        var due = queue.Due(ui.Now, Connected);
        if (due.Count == 0) return;
        queue = queue.Sent(due.Select(p => p.Act.Id).ToList(), ui.Now);
        Save();
        due.ToList().ForEach(p => _ = Send(p));
    }

    async Task Send(PendingAct pending)
    {
        var sent = await link.ToServer(pending.Server, pending.Act).ConfigureAwait(false);
        // Not sent: it is still queued, and goes again after Resend.
        if (sent.IsFailure) trace($"hosted acts: {pending.Act.Id:N} not sent: {sent.Error}");
    }

    // Connected and able to take acts.
    bool Connected(Guid server) =>
        link.Servers.FirstOrDefault(s => s.Id == server) is { } found && found.Offers(LinkFeatures.HostedActs);

    // ---- keep-warm rounds (part B): asked and answered, never queued ----

    // A round that waits for a sleeping server is no round: the cache it would keep is gone by then. So a keep-warm act goes
    // only to a connected server, is not saved, and its answer completes the caller's task directly. UI thread only.
    ImmutableDictionary<Guid, TaskCompletionSource<Result<HostedActDone>>> asked =
        ImmutableDictionary<Guid, TaskCompletionSource<Result<HostedActDone>>>.Empty;

    /// <summary>Whether a keep-warm round can go to this hosted session's server now: connected, and offering acts.</summary>
    public bool CanAsk(TaskSession session) => session.Host.HasValue && Connected(session.Host.Value);

    /// <summary>
    /// A keep-warm act (HostedActKind.KeepWarm or KeepWarmEnd) for a hosted session, answered by its server within
    /// <paramref name="within"/>, or a failure. Completes on the UI thread.
    /// </summary>
    public Task<Result<HostedActDone>> Ask(Guid taskId, TaskSession session, string kind, string text, TimeSpan within)
    {
        if (!CanAsk(session)) return Task.FromResult(Result.Failure<HostedActDone>("the other PC is not connected"));
        var act = new HostedAct(Guid.NewGuid(), taskId, session.Id, kind, text);
        var answer = new TaskCompletionSource<Result<HostedActDone>>(TaskCreationOptions.RunContinuationsAsynchronously);
        asked = asked.SetItem(act.Id, answer);
        _ = link.ToServer(session.Host.Value, act).ContinueWith(sent =>
        {
            // A send that threw counts as one that failed, so the caller does not wait out the whole limit for nothing.
            if (sent.IsFaulted) answer.TrySetResult(Result.Failure<HostedActDone>($"not sent: {sent.Exception?.GetBaseException().Message}"));
            else if (sent.Result.IsFailure) answer.TrySetResult(Result.Failure<HostedActDone>($"not sent: {sent.Result.Error}"));
        }, TaskScheduler.Default);
        // Unanswered in time: failed, and forgotten. A late answer then finds nothing waiting and is dropped.
        Observable.Timer(within, ui).Subscribe(_ =>
        {
            asked = asked.Remove(act.Id);
            answer.TrySetResult(Result.Failure<HostedActDone>($"no answer from the other PC within {within.TotalSeconds:0} seconds"));
        });
        return answer.Task;
    }

    void Answered(Guid server, HostedActDone done)
    {
        if (asked.TryGetValue(done.Id, out var waiting))
        {
            asked = asked.Remove(done.Id);
            waiting.TrySetResult(done.Error is { } refused ? Result.Failure<HostedActDone>(refused) : Result.Success(done));
            return;
        }
        var (rest, act) = queue.Answered(done.Id);
        if (act.HasNoValue)
        {
            trace($"hosted acts: an answer to {done.Id:N} that nothing waits for, dropped");
            return;
        }
        queue = rest;
        Save();
        var pending = act.Value;
        var machine = MachineOf(server);
        var taskId = pending.Act.TaskId;
        trace($"hosted acts: {pending.Act.Kind} {done.Id:N} answered by {machine}: {done.Road} {done.Error}");
        if (done.Error is { } error)
        {
            tasks.Note(taskId, pending.Act.Kind switch
            {
                HostedActKind.Stop => $"Claude's turn on {machine} was not stopped: {error}",
                HostedActKind.End => $"Session {Short(pending.Act.SessionId)} on {machine} was not ended: {error}",
                _ => $"Not sent to Claude on {machine}: {error}",
            });
            return;
        }
        switch (pending.Act.Kind)
        {
            case HostedActKind.Comment:
                // Into the inbox: sent, its waiter hands it over. By a resume: read, it was the resume's prompt.
                tasks.MarkComments(pending.Comments, done.Road == HostedActRoad.Inbox ? CommentMark.Sent : CommentMark.Read);
                break;
            case HostedActKind.Stop:
                tasks.Note(taskId, $"Claude's turn on {machine} was stopped. The session waits there for the next comment.");
                break;
            case HostedActKind.End:
                tasks.EndedByUser(taskId, pending.Act.SessionId)
                    .Tap(() => tasks.Note(taskId, $"Session {Short(pending.Act.SessionId)} on {machine} ended by you at {ui.Now.ToLocalTime():HH:mm}. Nothing wakes it again on its own."))
                    .TapError(e => trace($"hosted acts: {pending.Act.SessionId} ended on {machine} but not marked: {e}"));
                break;
        }
    }

    static string Short(string sessionId) => sessionId[..Math.Min(8, sessionId.Length)];

    string MachineOf(Guid server) =>
        link.Servers.Find(server).Match(s => s.Status.PeerMachine ?? "the other PC", () => "the other PC");

    // ---- the file ----

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    static HostedActQueue Load(string path, Action<string> trace)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<HostedActQueue>(File.ReadAllText(path), Json) ?? HostedActQueue.Empty : HostedActQueue.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            trace($"hosted acts: {path} could not be read, starting empty: {e.Message}");
            return HostedActQueue.Empty;
        }
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(queue, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"hosted acts: {path} could not be written: {e.Message}");
        }
    }

    public void Dispose() => subscriptions.Dispose();
}
