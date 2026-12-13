using System.Collections.Immutable;
using System.Reactive.Concurrency;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Deskbar.Hosting;

namespace Deskbar.App.Remote;

// THE SERVER CARRIES OUT THE CLIENT'S ACTS ON A HOSTED SESSION (remote sessions step 5, part A; RemoteHosting.Act hands
// them here, already checked against its book).
//
// A hosted session has no task on this PC, like the manager's session, so a comment takes the road the manager's wakes take
// (ManagerActions.ToRunning): CommentWake.PlanFor over the one session, against a fresh `claude agents` list and this PC's
// own comment inbox, which is where the session's Stop-hook waiter looks.
//   * Inbox: the waiter is alive; the message goes into the inbox and the waiter hands it over within seconds (or the
//     running turn's next Stop does).
//   * Resume: the session does not run; it is resumed with the message as its prompt (`claude --bg --resume <id> <text>`),
//     its old waiter retired first so an orphan cannot claim the next message (task daeaa26c).
//   * StopThenResume: listed, but its waiter lapsed; stopped, then resumed with the message.
// Stop is the Stop button's Esc (ClaudeSessions.StopTurn): `claude stop`, then a bare resume, so the session stays with its
// conversation, idle. End is End's (ClaudeSessions.EndSession): `claude stop` and every Claude process of the session
// killed; the client marks its task's entry ended by the user, so nothing on either PC brings it back on its own (the
// keeper here never adopts a hosted session anyway, RemoteHosting.IsHosted).
//
// KEEP-WARM ROUNDS (part B; Petre's pick B, "this PC decides"). The client judges a hosted session from the facts on its
// row (ClaudeSessions.WarmthOf), budgets the round and sends it here as KeepWarm; this PC only carries it out, the way its
// own keep-warm does (ClaudeSessions.KeepWarm.cs, step 2): KeepWarm.RoadOf against a fresh list, this PC's waiter and inbox.
// When the round's Stop hook has reached the client (or the round timed out) it sends KeepWarmEnd: an unread round message is
// taken back, the reply's call is read here, and a session resumed for the round is stopped again, so a round never holds a
// process, unless real work reached it meanwhile (the client says so, or a message waits in its inbox, or a comment came).
//
// What is not here: the machine-busy pause (its own PR) and the reserve stop (Petre: not for hosted sessions).
//
// Threads: every call comes from the pool (RemoteHosting.Act) and runs on the UI thread (`ui`), where ClaudeSessions lives.
public sealed class HostedSessionActs(ClaudeSessions sessions, CommentInbox inbox,
    Func<Func<Task<Result<HostedActOutcome>>>, Task<Result<HostedActOutcome>>> ui,
    Func<string, Maybe<int>, int> endProcesses, Action<string> trace)
{
    // A SESSION THIS SERVER WOKE MOMENTS AGO TAKES THE NEXT MESSAGE IN ITS INBOX (as CommentWaker's `handed` does on the
    // client, review item 1 of task 3c321bab). Right after a resume the list can still show the session idle, and its old
    // waiter was retired, so it looks lapsed: a second comment would plan a stop and resume and kill the turn the first one
    // started. For Settle after this server resumed or handed a message to a session, a comment goes into its inbox, which
    // the turn's Stop hook reads. UI thread only.
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(60);
    ImmutableDictionary<string, DateTimeOffset> touched = ImmutableDictionary<string, DateTimeOffset>.Empty;

    bool TouchedLately(string sessionId) => touched.TryGetValue(sessionId, out var at) && DateTimeOffset.UtcNow - at < Settle;

    void Touch(string sessionId) =>
        touched = touched.Where(pair => DateTimeOffset.UtcNow - pair.Value < Settle).ToImmutableDictionary().SetItem(sessionId, DateTimeOffset.UtcNow);

    public Task<Result<HostedActOutcome>> Carry(HostedActRequest request) =>
        ui(() => request.Kind switch
        {
            HostedActKind.Comment => Comment(request),
            HostedActKind.Stop => Road(Stop(request)),
            HostedActKind.End => Road(End(request)),
            HostedActKind.KeepWarm => Road(KeepWarmRound(request)),
            HostedActKind.KeepWarmEnd => KeepWarmEnd(request),
            var other => Task.FromResult(Result.Failure<HostedActOutcome>($"unknown act {other}")),
        });

    static async Task<Result<HostedActOutcome>> Road(Task<Result<string>> work) => (await work).Map(road => new HostedActOutcome(road));

    // ---- keep-warm rounds (part B, see the header) ----

    // The rounds under way here, by session: when the round went (this PC's clock, for the reply's read) and whether the
    // session was resumed for it. UI thread only.
    ImmutableDictionary<string, (DateTimeOffset At, bool Resumed)> rounds = ImmutableDictionary<string, (DateTimeOffset, bool)>.Empty;

    async Task<Result<string>> KeepWarmRound(HostedActRequest request)
    {
        var id = request.SessionId;
        if (rounds.ContainsKey(id)) return Result.Failure<string>("a round is already under way on it");
        var listed = await Listed();
        var road = KeepWarm.RoadOf(listed.TryFirst(agent => agent.SessionId == id), () => !inbox.Lapsed(id), () => !inbox.Waiting(id));
        if (road.IsFailure) return Result.Failure<string>(road.Error);
        // Before any await below: a comment that comes during the round goes to the inbox (see Settle), and is seen as real
        // work at the round's end (Touched after the round began).
        Touch(id);
        var at = DateTimeOffset.UtcNow;
        rounds = rounds.SetItem(id, (at, road.Value != KeepWarmRoad.Inbox));
        trace($"hosted acts: keep-warm of {id} by {road.Value}");
        var sent = road.Value switch
        {
            KeepWarmRoad.Inbox => inbox.Deliver(id, request.Text).Map(() => HostedActRoad.Inbox),
            KeepWarmRoad.Resume => await ResumedWith(request, HostedActRoad.Resumed),
            _ => await StopFirst(ShortIdOf(request, listed)) is { IsFailure: true } notStopped
                ? Result.Failure<string>($"its stop failed: {notStopped.Error}")
                : await ResumedWith(request, HostedActRoad.Restarted),
        };
        // Nothing went: no round to end.
        if (sent.IsFailure) rounds = rounds.Remove(id);
        // A ROUND THE CLIENT NEVER ENDS ENDS ITSELF (review of the branch): the client's end can be lost (its question timed
        // out while a restart was under way, the link dropped, it restarted mid-round). Left standing, the round would refuse
        // every later one for this session and leave a session resumed for it running. So once the client's own limit
        // (KeepWarm.ReplyWithin) and a margin have passed, this round is ended here as the client would have ended it.
        else
            _ = Task.Delay(KeepWarm.ReplyWithin + RoundMargin).ContinueWith(_ => ui(() =>
                rounds.TryGetValue(id, out var still) && still.At == at
                    ? KeepWarmEnd(request with { Kind = HostedActKind.KeepWarmEnd, Text = "" })
                    : Task.FromResult(Result.Success(new HostedActOutcome(HostedActRoad.None)))), TaskScheduler.Default);
        return sent;
    }

    // How long past the client's own limit a round waits for the client's end before ending itself.
    static readonly TimeSpan RoundMargin = TimeSpan.FromMinutes(2);

    async Task<Result<HostedActOutcome>> KeepWarmEnd(HostedActRequest request)
    {
        var id = request.SessionId;
        if (!rounds.TryGetValue(id, out var round)) return Result.Failure<HostedActOutcome>("no keep-warm round is under way on it here");
        rounds = rounds.Remove(id);
        // Unread still (the round timed out before the waiter handed it over): taken back, so it never rides a real wake.
        var tookBack = inbox.TakeKeepWarm(id);
        // Read on the pool, more than once: the Stop hook can come before the reply's line is in the file (KeepWarm.ReplyOf).
        var reply = tookBack
            ? Maybe<UsageCall>.None
            : await KeepWarm.ReplyOf(() => sessions.CallAfter(id, request.Folder, round.At), TaskPoolScheduler.Default).ToTask();
        var realWork = request.Text == HostedActKind.KeepRunning || inbox.Waiting(id)
            || touched.TryGetValue(id, out var touchedAt) && touchedAt > round.At;
        if (round.Resumed && !realWork)
        {
            var listed = await Listed();
            var stopped = await sessions.StopNow(ShortIdOf(request, listed));
            stopped.TapError(e => trace($"hosted acts: keep-warm stop of {id} failed: {e}"));
        }
        trace($"hosted acts: keep-warm of {id} ended ({(tookBack ? "taken back unread" : reply.HasValue ? $"wrote {reply.Value.Written}" : "no reply found")}"
            + $"{(round.Resumed ? realWork ? ", left running for real work" : ", stopped again" : "")})");
        return new HostedActOutcome(HostedActRoad.RoundEnded, reply.GetValueOrDefault());
    }

    // STOP AND SEND (Deskbar task 65bc7021; the tick itself is task 060f6502's, CommentWaker.StopAndSend on the client). The
    // user ticked "Stop Claude's turn and send now" and the session runs here in the background: its turn is stopped, or the
    // idle session restarted, and it is resumed with what its inbox still held and then the comment, as a session of the
    // client's own is. Before this the tick never crossed the link, so his comments sat in this PC's inbox ("sent, not read
    // yet" on his page) until the turn ended on its own. Anything else (not listed, not running, a terminal or VS Code
    // window, a session this server woke moments ago, a stop that was refused) takes the unticked road below.
    // ONE STOP AT A TIME PER SESSION (review of the branch, finding 4): every act runs in its own task on the pool and the
    // client sends what is due at once, so two ticked comments can arrive together. The session is put in `stopping`
    // before the first await; a second comment meanwhile skips the stop and goes into the inbox (CommentByRoad counts it
    // as settling), which the resumed turn's Stop hook reads. Only a stop that went through marks the session Touched:
    // a refused one leaves the fallback to plan afresh, so a session whose waiter was retired for the stop reads as lapsed
    // and is restarted, never left with the comment in an inbox nobody reads (finding 1). UI thread only.
    ImmutableHashSet<string> stopping = ImmutableHashSet<string>.Empty;

    async Task<Result<HostedActOutcome>> Comment(HostedActRequest request)
    {
        var id = request.SessionId;
        if (request.StopsTurn && !TouchedLately(id) && !stopping.Contains(id))
        {
            stopping = stopping.Add(id);
            try
            {
                var listed = await Listed();
                if (listed.TryFirst(agent => agent.SessionId == id) is { HasValue: true } row
                    && row.Value is { Background: true, HasProcess: true }
                    && await StopAndSend(request, listed, row.Value) is { HasValue: true } sent)
                    return sent.Value;
            }
            finally { stopping = stopping.Remove(id); }
        }
        return await Road(CommentByRoad(request));
    }

    // The stop and the resume with the comment. None when the stop was refused: the session still runs and the comment
    // takes the unticked road. A resume refused after the stop puts every word back into the inbox, so none is lost, and
    // says so; the session's next resume (a click on the client, or the next comment) reads them.
    async Task<Maybe<Result<HostedActOutcome>>> StopAndSend(HostedActRequest request, IReadOnlyCollection<ClaudeAgent> listed, ClaudeAgent row)
    {
        var id = request.SessionId;
        // Idle as the client judges its own sessions (review of the branch, finding 2): a turn that is over, even with a
        // background job of its own still running (listed Busy, state "done"), and not waiting on a dialog. Such a
        // session's waiter is alive, so it must be retired before the stop.
        var idle = row is { TurnOver: true, WaitsOnPrompt: false };
        // An idle session's waiter is alive and polling: retired BEFORE the stop, or it could claim something put in the
        // inbox while `claude stop` runs and hand it to the process being killed (CommentWaker's STOP AND SEND, task b237f02f).
        if (idle) inbox.Retire(id);
        var stopped = await StopFirst(ShortIdOf(request, listed));
        if (stopped.IsFailure)
        {
            trace($"hosted acts: stop of {id} for a ticked comment failed, the comment takes the usual road: {stopped.Error}");
            return Maybe<Result<HostedActOutcome>>.None;
        }
        // From here a comment arriving within Settle goes into the inbox, which the resumed turn reads, not into a second stop.
        Touch(id);
        inbox.Retire(id);
        // Everything the stopped turn had not read yet goes first, then the comment, then the line saying why the session
        // was stopped (last, so the prompt still opens with a comment's words; SessionBriefing.StoppedForComment).
        var unread = inbox.TakeAfterStop(id);
        var words = unread.Map(text => text.TrimEnd() + "\n\n").GetValueOrDefault("") + request.Text.TrimEnd() + "\n\n"
            + (idle ? SessionBriefing.RestartedForComment : SessionBriefing.StoppedForComment);
        trace($"hosted acts: comment for {id} {(idle ? "restarts the idle session" : "stops its turn")}{(unread.HasValue ? ", with unread messages" : "")}");
        var resumed = await ResumedWith(request with { Text = words }, idle ? HostedActRoad.RestartedForComment : HostedActRoad.StoppedForComment);
        if (resumed.IsFailure)
        {
            // Worded to follow the client's "Not sent to Claude on X: " (finding 8), and saying the words are kept, so he
            // does not comment the same words again.
            var kept = inbox.Deliver(id, words);
            return Maybe.From(Result.Failure<HostedActOutcome>(kept.IsSuccess
                ? $"its turn was stopped, but {resumed.Error}. Your comment is kept there and goes with your next comment, or when the session is resumed."
                : $"its turn was stopped, but {resumed.Error}, and your comment could not be kept there ({kept.Error})."));
        }
        return Maybe.From(Result.Success(new HostedActOutcome(resumed.Value, WithUnread: unread.HasValue)));
    }

    async Task<Result<string>> CommentByRoad(HostedActRequest request)
    {
        var listed = await Listed();
        // FOR THE TURN IT IS IN (part B, HostedAct.TurnAgeMs): a busy pause, or a comment written while it works, goes into
        // its mid-turn file, which its mail hook hands over after the next tool call (CommentInbox.DeliverNow, which itself
        // falls back to the inbox when a waiter registered after the turn began, i.e. the turn ended after all). A session
        // whose turn is over refuses a pause (IntoTurnOnly): a pause must never wake a session that finished on its own. A
        // comment whose turn ended meanwhile goes by the usual road below instead (review of the branch).
        var inTurn = listed.Any(agent => agent.SessionId == request.SessionId && agent is { HasProcess: true, Busy: true });
        if (request.IntoTurnOnly && !inTurn) return Result.Failure<string>("its turn is over");
        if (request.TurnAgeMs is { } age && inTurn)
        {
            Touch(request.SessionId);
            return inbox.DeliverNow(request.SessionId, request.Text, DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(age))
                .Map(() => HostedActRoad.Inbox);
        }
        var session = new TaskSession(request.SessionId, request.Folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);
        // A ticked comment's stop under way counts as settling (see `stopping`): this one waits in the inbox for the resume.
        var settling = TouchedLately(request.SessionId) || stopping.Contains(request.SessionId);
        var plan = settling
            ? new WakePlan.Inbox(request.SessionId)
            : CommentWake.PlanFor([session], listed.ToList(), sessions.TranscriptExists, inbox.Lapsed);
        // Marked before any await, so a comment that arrives while this one's resume is under way sees it.
        if (plan is WakePlan.Inbox or WakePlan.Resume or WakePlan.StopThenResume) Touch(request.SessionId);
        trace($"hosted acts: comment for {request.SessionId} goes by {plan.GetType().Name}");
        return plan switch
        {
            // Not running yet listed as needing the inbox: its orphaned waiter is retired first, so the message waits for
            // the next turn instead of being claimed by nobody (as ManagerActions.ByRoad does).
            WakePlan.Inbox(var id) => Result.Success()
                .Tap(() => { if (!Runs(listed, id) && !settling) inbox.Retire(id); })
                .Bind(() => inbox.Deliver(id, request.Text))
                .Map(() => HostedActRoad.Inbox),
            WakePlan.Resume => await ResumedWith(request, HostedActRoad.Resumed),
            WakePlan.StopThenResume(_, var shortId) => await StopFirst(shortId) is { IsFailure: true } notStopped
                ? Result.Failure<string>($"the session could not be stopped to take the comment: {notStopped.Error}")
                : await ResumedWith(request, HostedActRoad.StoppedAndResumed),
            WakePlan.Nothing(var why) => Result.Failure<string>(why),
            var road => Result.Failure<string>($"no road for {road.GetType().Name}"),
        };
    }

    // Esc: the turn stopped, the session brought back idle with its conversation (no prompt, so no turn and no model call).
    async Task<Result<string>> Stop(HostedActRequest request)
    {
        var listed = await Listed();
        if (!Runs(listed, request.SessionId)) return Result.Failure<string>("Claude is not running on the other PC for this task.");
        var stopped = await StopFirst(ShortIdOf(request, listed));
        if (stopped.IsFailure) return Result.Failure<string>($"Claude's turn could not be stopped: {stopped.Error}");
        inbox.Retire(request.SessionId);
        var back = await sessions.RunAndFind(["--bg", "--resume", request.SessionId], request.Folder, request.SessionId);
        return back.IsSuccess
            ? Result.Success(HostedActRoad.Stopped)
            : Result.Failure<string>($"Claude's turn was stopped, but the session could not be resumed: {back.Error}");
    }

    // End: stopped and killed. A session already gone is ended all the same, as End does for a row with no process.
    async Task<Result<string>> End(HostedActRequest request)
    {
        var listed = await Listed();
        var row = listed.TryFirst(agent => agent.SessionId == request.SessionId);
        var stopped = row.Map(agent => agent.Background).GetValueOrDefault(true)
            ? await sessions.StopNow(ShortIdOf(request, listed))
            : Result.Success();
        var killed = await Task.Run(() => endProcesses(request.SessionId, row.Bind(agent => agent.Pid)));
        inbox.Retire(request.SessionId);
        var hadProcess = row.Map(agent => agent.HasProcess).GetValueOrDefault(false);
        trace($"hosted acts: ended {request.SessionId} (stop {(stopped.IsSuccess ? "ok" : stopped.Error)}, {killed} process tree(s) killed)");
        return hadProcess && killed == 0 && stopped.IsFailure
            ? Result.Failure<string>($"the session could not be ended: {stopped.Error}")
            : Result.Success(HostedActRoad.Ended);
    }

    // The resume that carries the message, its old waiter retired first (see the header).
    async Task<Result<string>> ResumedWith(HostedActRequest request, string road)
    {
        inbox.Retire(request.SessionId);
        var resumed = await sessions.RunAndFind(ClaudeSessions.MessageArguments(request.SessionId, request.Text, chrome: false), request.Folder, request.SessionId);
        return resumed.IsSuccess ? Result.Success(road) : Result.Failure<string>($"the session could not be resumed: {resumed.Error}");
    }

    // StopForResume, not StopNow: it returns only once a resume no longer forks a copy (task 07603ada).
    Task<Result> StopFirst(string shortId) => sessions.StopForResume(shortId);

    // A fresh list, or the last poll's when it cannot be read: the road is judged on what runs now.
    async Task<IReadOnlyCollection<ClaudeAgent>> Listed()
    {
        var fresh = await sessions.ListNow();
        return fresh.IsSuccess ? fresh.Value.ToList() : sessions.LiveAgents;
    }

    static bool Runs(IReadOnlyCollection<ClaudeAgent> listed, string sessionId) =>
        listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess);

    // The list's short id first (a resume can print a new one), then the record's, then the id's first eight characters,
    // which is what `claude --bg` prints.
    static string ShortIdOf(HostedActRequest request, IReadOnlyCollection<ClaudeAgent> listed) =>
        listed.TryFirst(agent => agent.SessionId == request.SessionId).Bind(agent => agent.ShortId)
            .Or(request.ShortId)
            .GetValueOrDefault(request.SessionId[..Math.Min(8, request.SessionId.Length)]);
}
