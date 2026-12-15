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
//     a Sent one turns Read once the server's rows say the inbox is empty (HostedStarts.ReadOnServer, Deskbar task e27d08ab);
//   * a refusal is written on the task, so a comment never vanishes in silence;
//   * an end marks the task's entry ended by the user, as End does here.
// An act that has waited GiveUp (two days) for its server is dropped and said on the task.
//
// What Takes says: the session's server is still paired, and its latest rows still name the session (a server keeps a
// record a week after the session ended, HostedBook.KeepEndedRecord, so a comment then resumes it there), or no rows have come from it since this PC
// started (it may be asleep; the act waits). A connected server that does not offer HostedActs is an older Deskbar: Takes
// says no, and the waker writes HostedNote, which says to update it. A session that joined less than JoinGrace ago is taken
// even before the rows name it, since rows lag a fresh start and the server refuses a session it does not know anyway
// (Deskbar-reports #95). Stop and End answer the specific reason (Refusal), never HostedNote, which speaks of comments.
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
    readonly Action<WakeEntry> recordWake;
    HostedActQueue queue;

    public HostedActSender(TaskService tasks, IRemoteLink link, HostedStarts starts, string stateFolder, IScheduler ui, Action<string> trace,
        Action<WakeEntry>? recordWake = null)
    {
        // Part B: a message the server delivered goes in the wake ledger with its reason, as CommentWaker records its own, so
        // the busy pause sees its pause delivered (BusyCandidate.PauseDelivered) and its carry-on too.
        this.recordWake = recordWake ?? (_ => { });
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
    public bool Takes(TaskSession session) => Refusal(session).HasNoValue;

    // A session that joined this long ago or less goes to its server even when the server's latest rows do not name it yet
    // (Deskbar-reports #95): a session on IT-PC094 ran `task start --on IT-PC094` and `task end-sessions` straight after,
    // and the end was refused here because the rows, sent every few seconds, still predated the new session. The server
    // checks every act against its own book (RemoteHosting.Act) and answers a session it does not know with a refusal,
    // which lands on the task, so letting a new one through costs nothing.
    static readonly TimeSpan JoinGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Why a message, stop or end for this hosted session cannot go to its server, none when it can (see the header). Each
    /// reason is its own sentence (Deskbar-reports #95): Stop and End used to answer CommentWake.HostedNote, which speaks of
    /// comments and says to update the other PC even when both run the same version and the server just had not listed
    /// the session yet.
    /// </summary>
    public Maybe<string> Refusal(TaskSession session) =>
        !session.Host.HasValue
            ? "This session does not run on another PC."
            : link.Servers.FirstOrDefault(s => s.Id == session.Host.Value) is not { } server
                ? "This session ran on a PC that is no longer paired with this one, so Deskbar cannot reach it."
                : server.Status.State == LinkState.Connected && !server.Status.PeerFeatures.Contains(LinkFeatures.HostedActs)
                    ? $"Deskbar on {MachineOf(server.Id)} is too old to take this; update it there."
                    : !starts.Knows(server.Id, session.Id).GetValueOrDefault(true) && ui.Now - session.Joined > JoinGrace
                        ? $"{MachineOf(server.Id)} no longer keeps a record of session {Short(session.Id)}, so it has ended there."
                        : Maybe<string>.None;

    /// <summary>
    /// A message for the hosted session (CommentWaker's WakePlan.Server): queued and sent. <paramref name="comments"/>: the
    /// user's comments it carries, marked once the server says where they went. <paramref name="stopsTurn"/>: the user
    /// ticked "Stop Claude's turn and send now" (HostedAct.StopsTurn, Deskbar task 65bc7021).
    /// </summary>
    public void Comment(Guid taskId, TaskSession session, string message, IReadOnlyCollection<Guid> comments,
        WakeReason reason = WakeReason.UserComment, Maybe<TimeSpan> turnAge = default, bool intoTurnOnly = false, bool stopsTurn = false)
    {
        if (intoTurnOnly) IntoTurn(taskId, session, message, reason, turnAge);
        else Queue(taskId, session, HostedActKind.Comment, message, comments, reason, turnAge, stopsTurn);
    }

    // A MESSAGE ONLY FOR THE TURN RUNNING NOW (a busy pause) IS NEVER QUEUED (review of the branch): queued while the server
    // is away and sent hours later, it would land in some later turn, or as a new turn, and wake a session that finished
    // on its own. So it goes now, to a connected server, once; the server refuses it if the turn has ended. Delivered, it
    // goes in the wake ledger, so the busy pause sees it landed (BusyCandidate.PauseDelivered).
    void IntoTurn(Guid taskId, TaskSession session, string message, WakeReason reason, Maybe<TimeSpan> turnAge)
    {
        if (!CanAsk(session) || turnAge.HasNoValue)
        {
            trace($"hosted acts: {reason} for {session.Id} dropped, its server is not connected or it is not in a turn");
            return;
        }
        Observable.FromAsync(() => Ask(taskId, session, HostedActKind.Comment, message, IntoTurnWithin,
                act => act with { TurnAgeMs = (long)turnAge.Value.TotalMilliseconds, IntoTurnOnly = true }))
            .ObserveOn(ui)
            .Subscribe(answer => answer.Match(
                _ => recordWake(new WakeEntry(ui.Now, session.Id, Maybe.From(taskId), reason, IntoTurn: true)),
                error => trace($"hosted acts: {reason} for {session.Id} not delivered: {error}")));
    }

    static readonly TimeSpan IntoTurnWithin = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A message the server delivered for the session's next turn (Deskbar task 02a17107): the task, the session, when its
    /// act was queued, and how it went (into the inbox, or by a resume), for ClaudeSessions' landing check
    /// (ClaudeSessions.ExpectTurn). Set by the App; none, nothing watches it.
    /// </summary>
    public Action<Guid, string, DateTimeOffset, LandingRoad>? Landing { get; set; }

    // The landing road for a Comment act's answer: the inbox is a hand-over, every road that resumed the session is a
    // resume; anything else (refused, or a road this build does not know) is not watched.
    static Maybe<LandingRoad> LandingRoadOf(string road) => road switch
    {
        HostedActRoad.Inbox => LandingRoad.Handover,
        HostedActRoad.Resumed or HostedActRoad.StoppedAndResumed or HostedActRoad.Restarted
            or HostedActRoad.StoppedForComment or HostedActRoad.RestartedForComment => LandingRoad.Resume,
        _ => Maybe<LandingRoad>.None,
    };

    /// <summary>
    /// What the hosted session's screen waits on, read by its server (HostedActKind.Screen, Deskbar task 02a17107). Unknown
    /// when the server is not connected, does not list LinkFeatures.ReadScreen (an older one), or does not answer in time.
    /// Completes on the UI thread.
    /// </summary>
    public async Task<ScreenWait> ReadScreen(Guid taskId, TaskSession session)
    {
        if (!session.Host.HasValue || link.Servers.FirstOrDefault(s => s.Id == session.Host.Value) is not { } server
            || !server.Offers(LinkFeatures.ReadScreen))
            return ScreenWait.Unknown;
        var answer = await Ask(taskId, session, HostedActKind.Screen, "", ScreenWithin);
        if (answer.IsFailure) trace($"hosted acts: the screen of {session.Id} was not read: {answer.Error}");
        return answer.IsSuccess && answer.Value.Error is null ? ResumeLanding.FromRoad(answer.Value.Road) : ScreenWait.Unknown;
    }

    // `claude logs` on the server takes a few seconds at most; the link adds little.
    static readonly TimeSpan ScreenWithin = TimeSpan.FromSeconds(30);

    /// <summary>The Stop button for a hosted session: its turn stopped on the server, the session kept idle.</summary>
    public Result Stop(Guid taskId, TaskSession session) => Once(taskId, session, HostedActKind.Stop);

    /// <summary>End for a hosted session: stopped and killed on the server, marked ended by the user here once it is.</summary>
    public Result End(Guid taskId, TaskSession session) => Once(taskId, session, HostedActKind.End);

    /// <summary>
    /// The person's answer to the MCP servers' question the hosted session waits on at its start (Deskbar task e0324eb0,
    /// McpQuestion): queued like a stop, once per session while one waits; the server saves it in its folder and respawns
    /// the session (HostedSessionActs.AnswerStart).
    /// </summary>
    public Result AnswerStart(Guid taskId, TaskSession session, McpAnswer answer)
    {
        if (!Takes(session) || !AnswersStart(session.Host.Value)) return Result.Failure(CommentWake.HostedNote);
        // A per-server pick only to a server that knows it (Deskbar task 8495fd3e): an older one would refuse its text.
        if (answer.Picks.HasValue && !AnswersPick(session.Host.Value))
            return Result.Failure($"{MachineOf(session.Host.Value)} runs an older Deskbar that cannot pick servers one by one. Use the question's buttons, or update Deskbar there.");
        if (queue.Waits(session.Id, HostedActKind.AnswerStart)) return Result.Success();
        Queue(taskId, session, HostedActKind.AnswerStart, answer.ActText(HostedActKind.AnswerUse, HostedActKind.AnswerWithout), []);
        return Result.Success();
    }

    /// <summary>Whether the server carries out the MCP servers' answer (LinkFeatures.AnswerStart; connected now).</summary>
    public bool AnswersStart(Guid server) =>
        link.Servers.FirstOrDefault(s => s.Id == server) is { } found && found.Offers(LinkFeatures.AnswerStart);

    /// <summary>
    /// Whether the server also takes a per-server pick and names the waiting servers on its rows (LinkFeatures.
    /// AnswerStartPick, Deskbar task 8495fd3e; connected now).
    /// </summary>
    public bool AnswersPick(Guid server) =>
        link.Servers.FirstOrDefault(s => s.Id == server) is { } found && found.Offers(LinkFeatures.AnswerStartPick);

    /// <summary>
    /// The server answered the MCP servers' act: the task, and whether it worked (McpQuestions.Carried, which lets the
    /// question be asked again after a failure). Set by the App.
    /// </summary>
    public Action<Guid, bool>? StartAnswered { get; set; }

    // A stop or an end is queued once per session while one waits (a second click adds nothing).
    Result Once(Guid taskId, TaskSession session, string kind)
    {
        if (Refusal(session).TryGetValue(out var why)) return Result.Failure(why);
        if (queue.Waits(session.Id, kind)) return Result.Success();
        Queue(taskId, session, kind, "", []);
        return Result.Success();
    }

    void Queue(Guid taskId, TaskSession session, string kind, string text, IReadOnlyCollection<Guid> comments,
        WakeReason reason = WakeReason.UserComment, Maybe<TimeSpan> turnAge = default, bool stopsTurn = false)
    {
        // The tick goes only to a server connected now (Deskbar task 65bc7021), and Send drops it from a resend after
        // StopTickFor. Sent later, the comment could stop a turn he never saw, so it goes unticked, as a comment replayed
        // after a restart here never carries it (CommentWaker.CommentDelivery).
        var act = new HostedAct(Guid.NewGuid(), taskId, session.Id, kind, text)
            { TurnAgeMs = turnAge.HasValue ? (long)turnAge.Value.TotalMilliseconds : null, StopsTurn = stopsTurn && Connected(session.Host.Value) };
        queue = queue.With(new PendingAct(act, session.Host.Value, comments.ToValueList(), ui.Now, ui.Now) { Reason = reason.ToString() });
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

    // How long after it was queued a ticked comment still stops the turn when it is (re)sent (review of the branch,
    // finding 3): the link can drop right after the first send, and the resend after it comes back may be hours later.
    static readonly TimeSpan StopTickFor = TimeSpan.FromMinutes(2);

    async Task Send(PendingAct pending)
    {
        var act = pending.Act.StopsTurn && ui.Now - pending.Queued > StopTickFor ? pending.Act with { StopsTurn = false } : pending.Act;
        var sent = await link.ToServer(pending.Server, act).ConfigureAwait(false);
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
    public Task<Result<HostedActDone>> Ask(Guid taskId, TaskSession session, string kind, string text, TimeSpan within,
        Func<HostedAct, HostedAct>? shape = null)
    {
        if (!CanAsk(session)) return Task.FromResult(Result.Failure<HostedActDone>("the other PC is not connected"));
        var act = (shape ?? (a => a))(new HostedAct(Guid.NewGuid(), taskId, session.Id, kind, text));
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
        if (pending.Act.Kind == HostedActKind.AnswerStart) StartAnswered?.Invoke(taskId, done.Error is null);
        if (done.Error is { } error)
        {
            // Deskbar's own message refused (a pause for a turn that is over, say) is traced, not written on the task: only the
            // user's comment, Stop and End say so there.
            if (pending.Act.Kind == HostedActKind.Comment && pending.Comments.Count == 0) return;
            tasks.Note(taskId, pending.Act.Kind switch
            {
                HostedActKind.Stop => $"Claude's turn on {machine} was not stopped: {error}",
                HostedActKind.End => $"Session {Short(pending.Act.SessionId)} on {machine} was not ended: {error}",
                HostedActKind.AnswerStart => $"Your answer about the project's MCP servers was not carried out on {machine}: {error}",
                _ => $"Not sent to Claude on {machine}: {error}",
            });
            return;
        }
        switch (pending.Act.Kind)
        {
            case HostedActKind.Comment:
                // Into the inbox: sent, its waiter hands it over. By a resume: read, it was the resume's prompt.
                tasks.MarkComments(pending.Comments, done.Road == HostedActRoad.Inbox ? CommentMark.Sent : CommentMark.Read);
                StoppedForComment(taskId, pending, done, machine);
                if (Enum.TryParse<WakeReason>(pending.Reason, out var reason))
                    recordWake(new WakeEntry(ui.Now, pending.Act.SessionId, Maybe.From(taskId), reason, IntoTurn: pending.Act.TurnAgeMs.HasValue));
                // A MESSAGE FOR THE NEXT TURN IS WATCHED UNTIL THAT TURN STARTS (Deskbar task 02a17107): on 2026-12-14 four
                // red-main nudges went into the inboxes of four sessions on IT-PC094 whose screens sat on Claude Code's
                // account picker, and nothing said so for 26 minutes. A hand-over to the inbox or a resume with the message
                // is handed to ClaudeSessions' landing check (the session's hooks reach this PC), which asks the server for
                // the screen when no turn follows. Since the act was QUEUED: the turn can begin on the server before its
                // answer gets here. A message into a running turn (TurnAgeMs) starts nothing of its own and is not watched.
                if (pending.Act.TurnAgeMs is null && LandingRoadOf(done.Road).TryGetValue(out var road))
                    Landing?.Invoke(taskId, pending.Act.SessionId, pending.Queued, road);
                break;
            // The server saved the answer for these servers and respawned the session (HostedSessionActs.AnswerStart).
            case HostedActKind.AnswerStart:
                tasks.Note(taskId, $"{machine} saved your answer for {done.Road} and started the session again.");
                break;
            case HostedActKind.Stop:
                // The turn it ended, as this PC's own Stop button saves it (TaskService.TurnStopped, task 1d876eae): the task's
                // page then ends that turn, which the transcript never does. An older server sends none.
                if (done.StoppedTurn is { Length: > 0 } turn) tasks.TurnStopped(pending.Act.SessionId, turn);
                tasks.Note(taskId, $"Claude's turn on {machine} was stopped. The session waits there for the next comment.");
                break;
            case HostedActKind.End:
                tasks.EndedByUser(taskId, pending.Act.SessionId)
                    .Tap(() => tasks.Note(taskId, $"Session {Short(pending.Act.SessionId)} on {machine} ended by you at {ui.Now.ToLocalTime():HH:mm}. Nothing wakes it again on its own."))
                    .TapError(e => trace($"hosted acts: {pending.Act.SessionId} ended on {machine} but not marked: {e}"));
                break;
        }
    }

    // STOP AND SEND ON THE OTHER PC (Deskbar task 65bc7021): the thread says what the tick did, with the lines a session of
    // this PC gets (CommentWaker's StoppedLine and the rest, named for the machine here). A resume that carried the unread
    // messages emptied the server's inbox, so the task's comments still marked Sent were read with it: marked Read, or they
    // would say "sent, not read yet" for good, since nothing else on this PC can see that inbox (CommentWaker.Unread).
    // A ticked comment that went into the inbox all the same was not stopped for: the server is older than the tick, or it
    // had resumed the session moments before. Said, so he knows the comment waits for the turn's next step.
    void StoppedForComment(Guid taskId, PendingAct pending, HostedActDone done, string machine)
    {
        if (!pending.Act.StopsTurn || pending.Comments.Count == 0) return;
        // Only comments marked Sent before this one was queued (review of the branch, finding 6): one sent into the inbox
        // after the server took it may be answered first, and is still unread there.
        if (done.WithUnread)
            tasks.MarkComments(tasks.Board.Tasks.Where(t => t.Id == taskId).SelectMany(t => t.Comments)
                .Where(c => c.Delivery is { HasValue: true } d && d.Value.Mark == CommentMark.Sent && d.Value.At <= pending.Queued)
                .Select(c => c.Id).ToList(), CommentMark.Read);
        var line = (done.Road, done.WithUnread) switch
        {
            (HostedActRoad.StoppedForComment, false) => $"Stopped Claude's turn on {machine} for your comment. The session reads it now.",
            (HostedActRoad.StoppedForComment, true) => $"Stopped Claude's turn on {machine} for your comment. The session reads it now, with the earlier messages it had not read yet.",
            (HostedActRoad.RestartedForComment, false) => $"Restarted the idle session on {machine} for your comment. It reads it now.",
            (HostedActRoad.RestartedForComment, true) => $"Restarted the idle session on {machine} for your comment. It reads it now, with the earlier messages it had not read yet.",
            // Neutral on purpose (finding 7): the server may be older than the tick, have resumed the session moments ago,
            // have had its stop refused, or the session runs in a window there that Deskbar cannot stop.
            (HostedActRoad.Inbox, _) => $"Claude on {machine} was not stopped for your comment, so it reads it the usual way, at its next step or when it next stops.",
            _ => null,
        };
        if (line is not null) tasks.Note(taskId, line);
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
