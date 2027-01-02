using System.Collections.Immutable;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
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
//   * StopThenResume: listed, but its waiter lapsed, or big and gone cold; stopped, then resumed with the message.
// A resume that carries a comment compacts a big, cold session first (CompactedFirst), as this PC does for its own.
// Stop is the Stop button's Esc (ClaudeSessions.StopTurn): `claude stop`, then a bare resume, so the session stays with its
// conversation, idle; a comment that arrives while it runs waits for it to finish (`escapes`). End is End's (ClaudeSessions.EndSession): `claude stop` and every Claude process of the session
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
    Func<string, Maybe<int>, int> endProcesses, ScreenPresser presser,
    Func<string, string?, Result<IAttachedTerminal>> attach, Func<string, Maybe<string>> bridgeLink, Action<string> trace,
    Func<DateTimeOffset>? clock = null)
{
    // The PC's clock; `clock` only in tests, which move Settle on without waiting for it.
    DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    // A SESSION THIS SERVER WOKE MOMENTS AGO TAKES THE NEXT MESSAGE IN ITS INBOX (as CommentWaker's `handed` does on the
    // client, review item 1 of task 3c321bab). Right after a resume the list can still show the session idle, and its old
    // waiter was retired, so it looks lapsed: a second comment would plan a stop and resume and kill the turn the first one
    // started. For Settle after this server resumed or handed a message to a session, a comment goes into its inbox, which
    // the turn's Stop hook reads. UI thread only.
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(60);
    ImmutableDictionary<string, DateTimeOffset> touched = ImmutableDictionary<string, DateTimeOffset>.Empty;

    bool TouchedLately(string sessionId) => touched.TryGetValue(sessionId, out var at) && Now - at < Settle;

    void Touch(string sessionId) =>
        touched = touched.Where(pair => Now - pair.Value < Settle).ToImmutableDictionary().SetItem(sessionId, Now);

    // ONLY A TURN THIS SERVER STARTED SPARES A SESSION FROM A TICKED COMMENT'S STOP (Deskbar task 1f44bfaa). `touched` also
    // counts every comment handed into the inbox or the mid-turn file, and in a quick exchange one lands every few seconds:
    // on 2026-12-13 at 15:23:03 UTC the ticked "and then messages is separate from doctor chats?" reached session 4df6dc3b
    // 16 s after the comment before it had been handed over at its Stop hook, so TouchedLately held, the stop was skipped and
    // the comment went into the running turn's mid-turn file like an unticked one. A handover starts nothing a stop could
    // cut short, and the stop takes whatever is still unread with it (CommentInbox.TakeAfterStop). What the guard is for is
    // a resume or stop of this server's own a moment ago: the list may not show that session as running yet, and a second
    // stop would kill the turn that just began. `resumed` holds only those. UI thread only.
    ImmutableDictionary<string, DateTimeOffset> resumed = ImmutableDictionary<string, DateTimeOffset>.Empty;

    bool ResumedLately(string sessionId) => resumed.TryGetValue(sessionId, out var at) && Now - at < Settle;

    // A resume or a stop of this server's own: counts as Touch too, so the next comment still settles into the inbox.
    void MarkResumed(string sessionId)
    {
        Touch(sessionId);
        resumed = resumed.Where(pair => Now - pair.Value < Settle).ToImmutableDictionary().SetItem(sessionId, Now);
    }

    // Neither: a stop that was refused changed nothing, so the next comment is planned afresh instead of settling.
    void Unmark(string sessionId)
    {
        touched = touched.Remove(sessionId);
        resumed = resumed.Remove(sessionId);
    }

    public Task<Result<HostedActOutcome>> Carry(HostedActRequest request) =>
        ui(() => request.Kind switch
        {
            HostedActKind.Comment => Beginning(request.SessionId, () => Comment(request)),
            HostedActKind.Stop => Stopped(request, Stop(request)),
            HostedActKind.End => Ended(request),
            HostedActKind.HoldForMove => Task.FromResult(HoldForMove(request)),
            HostedActKind.KeepWarm => Beginning(request.SessionId, () => Road(KeepWarmRound(request))),
            HostedActKind.KeepWarmEnd => KeepWarmEnd(request),
            HostedActKind.AnswerStart => Road(AnswerStart(request)),
            HostedActKind.Screen => Screen(request),
            HostedActKind.ScreenPress => ScreenPress(request),
            HostedActKind.RemoteControl => RemoteControlOn(request),
            HostedActKind.SwitchModel => SwitchModel(request),
            var other => Task.FromResult(Result.Failure<HostedActOutcome>($"unknown act {other}")),
        });

    // ---- when a resume under way has begun its turn (Deskbar task 9edfdc92, the resume burst) ----

    // A COMMENT THAT WENT INTO THE INBOX WHILE A RESUME WAS UNDER WAY BELONGS TO THE TURN AFTER IT. A burst of comments the
    // client sends on reconnect runs here side by side: the first resumes the session, and the next, finding it settling
    // (Settle, `stopping`), goes into its inbox, which the resumed turn's Stop hook hands over as a turn of its own. The
    // server's wake ledger stamped both as they arrived, before the resumed turn began, so that turn took the later entry
    // and the hand-over's turn read as typed (RemoteHosting.RecordWake has the whole story).
    //
    // So:
    //   * every act that may resume a session runs inside Beginning, which lists it in `beginning` while it runs (a
    //     Comment, a keep-warm round, the pickup net's restart, Unclaimed);
    //   * every resume notes when `claude --bg --resume` returned (`launched`, ResumedWith): its turn has begun by then. Not
    //     when the act returns: RunAndFind then reads `claude agents` until the session is listed, up to twelve seconds
    //     more, in which a short turn can end and its Stop hook hand the inbox over (review of the branch, finding 1);
    //   * a comment put into the inbox (CommentByRoad's Inbox road) takes along, at the delivery itself, the acts of its
    //     session under way then and the count of the session's sweeps (`sweeps`), and its outcome carries TurnBegun
    //     (AfterBegun): once those acts have ended, the session's last resume launch. RemoteHosting.RecordWake stamps the
    //     wake at that launch when it is later than the comment's arrival, so the entry falls after the resumed turn began
    //     and before the hand-over's turn begins. A launch before the arrival changes nothing: that turn had begun already.
    //   * Unless a resume took the inbox's words into its own prompt after the delivery: a stop and resume awaits its stop
    //     before it takes them (ResumedWithStranded, StopAndSend, Unclaimed), so a comment put into the inbox meanwhile is
    //     read by the resumed turn itself, and its arrival, before that turn began, is the right stamp. Each such take adds
    //     to `sweeps`; a count that moved since the delivery makes TurnBegun none.
    // A ticked comment typed in after an Esc (TypedAfterEsc) begins its turn without a resume, so the moment its typing
    // went in counts as a launch too. Still stamped at arrival: a comment into a running turn (TurnAgeMs), which lands in
    // that turn by its mid-turn file.

    // The acts under way here that may resume a session, by session id; each task ends with its act. UI thread only.
    ImmutableDictionary<string, ImmutableList<Task>> beginning = ImmutableDictionary<string, ImmutableList<Task>>.Empty;

    // How many times a resume of each session took what its inbox held into its prompt. UI thread only.
    ImmutableDictionary<string, long> sweeps = ImmutableDictionary<string, long>.Empty;

    // When `claude --bg --resume` last returned for each session, kept for Settle. Written off the UI thread (RunAndFind's
    // `launched`), so under its own lock.
    readonly object launchGate = new();
    ImmutableDictionary<string, DateTimeOffset> launched = ImmutableDictionary<string, DateTimeOffset>.Empty;

    void Launched(string sessionId)
    {
        lock (launchGate)
            launched = launched.Where(pair => Now - pair.Value < Settle).ToImmutableDictionary()
                .SetItem(sessionId, Now);
    }

    Maybe<DateTimeOffset> LastLaunch(string sessionId)
    {
        lock (launchGate) return launched.TryGetValue(sessionId, out var at) ? Maybe.From(at) : Maybe<DateTimeOffset>.None;
    }

    // A resume took the inbox's words along (see above). UI thread only.
    void Swept(string sessionId) => sweeps = sweeps.SetItem(sessionId, sweeps.GetValueOrDefault(sessionId) + 1);

    // Runs an act that may resume the session, listed in `beginning` until it ends, a faulted one too, so a comment waiting
    // on it is never held for good.
    async Task<Result<HostedActOutcome>> Beginning(string sessionId, Func<Task<Result<HostedActOutcome>>> work)
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        beginning = beginning.SetItem(sessionId, beginning.GetValueOrDefault(sessionId, []).Add(mine.Task));
        try { return await work(); }
        finally
        {
            mine.TrySetResult();
            var left = beginning.GetValueOrDefault(sessionId, []).Remove(mine.Task);
            beginning = left.IsEmpty ? beginning.Remove(sessionId) : beginning.SetItem(sessionId, left);
        }
    }

    // What TurnBegun is for a comment just put into the inbox: none when no act that may resume the session is under way
    // (its own act is listed too, so none means it runs outside Carry); otherwise AfterBegun. Called at the delivery itself.
    Task<Maybe<DateTimeOffset>>? TurnBegunAfter(string sessionId) =>
        beginning.GetValueOrDefault(sessionId, []) is { IsEmpty: false } underWay
            ? AfterBegun(sessionId, underWay, sweeps.GetValueOrDefault(sessionId))
            : null;

    // Once the acts under way at the delivery have ended: the session's last resume launch, or none when a resume took the
    // inbox's words along since (the count moved) or none was launched. Started on the UI thread, and continues there, so
    // `sweeps` is read there. Its own act is among those it waits for: the wait is only ever awaited after that act ended.
    async Task<Maybe<DateTimeOffset>> AfterBegun(string sessionId, IReadOnlyList<Task> underWay, long sweptAtDelivery)
    {
        await Task.WhenAll(underWay);
        return sweeps.GetValueOrDefault(sessionId) != sweptAtDelivery ? Maybe<DateTimeOffset>.None : LastLaunch(sessionId);
    }

    static async Task<Result<HostedActOutcome>> Road(Task<Result<string>> work) => (await work).Map(road => new HostedActOutcome(road));

    // A Stop's outcome carries the turn it ended (`stoppedTurns`, HostedActDone.StoppedTurn, task 1d876eae).
    async Task<Result<HostedActOutcome>> Stopped(HostedActRequest request, Task<Result<string>> work) =>
        (await work).Map(road => new HostedActOutcome(road, StoppedTurn: stoppedTurns.GetValueOrDefault(request.SessionId)));

    // The turn each session's last Stop here ended, by session id (task 1d876eae): read in Escape once `claude stop` has
    // returned, before the bare resume, as the client's own Stop button reads it (ClaudeSessions.StopTurnNow). A second
    // Stop of the same Esc (`escapes`) answers with the same id. UI thread only.
    ImmutableDictionary<string, string> stoppedTurns = ImmutableDictionary<string, string>.Empty;

    // ---- keep-warm rounds (part B, see the header) ----

    // The rounds under way here, by session: when the round went (this PC's clock, for the reply's read) and whether the
    // session was resumed for it. UI thread only.
    ImmutableDictionary<string, (DateTimeOffset At, bool Resumed)> rounds = ImmutableDictionary<string, (DateTimeOffset, bool)>.Empty;

    async Task<Result<string>> KeepWarmRound(HostedActRequest request)
    {
        var id = request.SessionId;
        if (rounds.ContainsKey(id)) return Result.Failure<string>("a round is already under way on it");
        // A session being compacted for a comment is about to be resumed with it: nothing to keep warm, and a round's
        // resume would run beside that one.
        if (compacting.Contains(id)) return Result.Failure<string>("it is being compacted before a comment wakes it");
        // An Esc under way owns the session's stop and resume (see `escapes`): a round's own would run beside it.
        if (escapes.ContainsKey(id)) return Result.Failure<string>("its turn is being stopped");
        var listed = await Listed();
        var road = KeepWarm.RoadOf(listed.TryFirst(agent => agent.SessionId == id), () => !inbox.Lapsed(id), () => !inbox.Waiting(id));
        if (road.IsFailure) return Result.Failure<string>(road.Error);
        // Before any await below: a comment that comes during the round goes to the inbox (see Settle), and is seen as real
        // work at the round's end (Touched after the round began). A round that resumes or restarts the session marks it
        // resumed (see `resumed`, review of task 1f44bfaa's branch): a ticked comment during the round's own stop and resume
        // would otherwise stop it again and resume it a second time beside the round's.
        if (road.Value == KeepWarmRoad.Inbox) Touch(id); else MarkResumed(id);
        var at = Now;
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
        // Handed over and not answered: Claude Code may go on retrying it past the cache's expiry (Deskbar task d58aa7c7). A
        // resumed round needs none of this, it is stopped right above. Spared while an act of this server's stops, compacts or
        // resumes the session, or did moments ago: a comment taken into a resume's prompt is in neither the inbox nor the
        // transcript yet, and a stop then would lose it (review of the branch).
        if (!round.Resumed && !tookBack && reply.HasNoValue)
            sessions.StopHostedWhenCold(id, request.Folder, () => inbox.Waiting(id) || ResumedLately(id)
                || beginning.ContainsKey(id) || stopping.Contains(id) || compacting.Contains(id) || escapes.ContainsKey(id));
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
        // An Esc under way finishes first (see `escapes`): its resume has no prompt, so planning now would put this comment
        // into an inbox nothing reads. Its outcome does not matter here; the plan below reads the session as it is after it.
        // Guarded (review of the branch, finding 3): an Esc that faulted is no reason for the comment to fail as well.
        if (escapes.TryGetValue(id, out var escape))
            try { await escape; }
            catch (Exception e) { trace($"hosted acts: the Esc of {id} the comment waited for failed: {e.Message}"); }
        if (request.StopsTurn && !ResumedLately(id) && !stopping.Contains(id) && !compacting.Contains(id))
        {
            stopping = stopping.Add(id);
            try
            {
                var listed = await Listed();
                // Asked again after the await (review of task c3b6dee9's branch, finding 2a): comments that waited for one
                // Esc all go on at once, and an unticked one among them may have resumed the session meanwhile. Stopping it
                // now would kill the turn that comment just started; this one settles into its inbox instead.
                if (!ResumedLately(id)
                    && listed.TryFirst(agent => agent.SessionId == id) is { HasValue: true } row
                    && row.Value is { Background: true, HasProcess: true }
                    && await StopAndSend(request, listed, row.Value) is { HasValue: true } sent)
                    return sent.Value;
            }
            finally { stopping = stopping.Remove(id); }
        }
        // An inbox delivery's TurnBegun, taken at the delivery itself (see Beginning's block above), or the moment of a
        // resume that followed a compaction (CompactedFirst). None for every other road.
        Task<Maybe<DateTimeOffset>>? turnBegun = null;
        var road = await CommentByRoad(request, after => turnBegun = after);
        return road.Map(taken => new HostedActOutcome(taken, TurnBegun: turnBegun));
    }

    // The stop and the resume with the comment. None when the stop was refused: the session still runs and the comment
    // takes the unticked road. A resume refused after the stop puts every word back into the inbox, so none is lost, and
    // says so; the session's next resume (a click on the client, or the next comment) reads them.
    async Task<Maybe<Result<HostedActOutcome>>> StopAndSend(HostedActRequest request, IReadOnlyCollection<ClaudeAgent> listed, ClaudeAgent row)
    {
        var id = request.SessionId;
        var endsBefore = ends.GetValueOrDefault(id);
        // Idle as the client judges its own sessions (review of the branch, finding 2): a turn that is over, even with a
        // background job of its own still running (listed Busy, state "done"), and not waiting on a dialog. Such a
        // session's waiter is alive, so it must be retired before the stop.
        // Or brought back by an Esc moments ago (EscapedLately): idle with no waiter, though listed busy for a while.
        var idle = row is { TurnOver: true, WaitsOnPrompt: false } || EscapedLately(id);
        // A REAL ESC FIRST (Deskbar task e139c2a4, ClaudeSessions.EscapedKeys): a hidden attach presses Esc on the turn and
        // types the words, so the process, its background jobs and its waiter live on and nothing is retired or resumed.
        // Not on a dialog, where typing would answer it. Only when it cannot be done does the `claude stop` road below run.
        // Nor for an idle session that is big and gone cold: typed in, the words would resend the whole conversation, so it is
        // stopped and compacted like an unticked comment's (CompactedFirst). Not while its inbox holds something, as there.
        var cold = idle && !inbox.Waiting(id) && sessions.CompactsFirst(SessionOf(request));
        if (!row.WaitsOnPrompt && !cold && await TypedAfterEsc(request, listed, SessionBriefing.EscapedForComment) is { HasValue: true } typed) return typed;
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
        MarkResumed(id);
        inbox.Retire(id);
        // Big and gone cold: compacted before anything is taken from the inbox (CompactedFirst). Ended meanwhile, the
        // comment is refused like one for any ended session.
        var compacted = await CompactedFirst(request, endsBefore);
        if (compacted.IsFailure) return Maybe.From(Result.Failure<HostedActOutcome>(compacted.Error));
        if (compacted.Value.Back)
            return Maybe.From(inbox.Deliver(id, request.Text).Map(() => new HostedActOutcome(HostedActRoad.Inbox, TurnBegun: compacted.Value.TurnBegun)));
        // A keep-warm round's "reply OK" still unread (an Inbox-road round a moment ago) is taken back first, so it never
        // rides the comment's resume and contradicts it (review of task 1f44bfaa's branch). Only a lone round message goes.
        inbox.TakeKeepWarm(id);
        // Everything the stopped turn had not read yet goes first, then the comment, then the line saying why the session
        // was stopped (last, so the prompt still opens with a comment's words; SessionBriefing.StoppedForComment).
        var unread = inbox.TakeAfterStop(id);
        // Its resume reads what the inbox held (see Beginning's block).
        if (unread.HasValue) Swept(id);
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
        return Maybe.From(Result.Success(new HostedActOutcome(resumed.Value, WithUnread: unread.HasValue, TurnBegun: compacted.Value.TurnBegun)));
    }

    // The Esc road of StopAndSend, and of a comment right after a Stop's real Esc: none when the Esc could not be pressed
    // or the words never went in, and the caller's `claude stop` road runs. NOTHING IS TAKEN FROM THE INBOX here (review of
    // the branch, finding 2): the process lives, so its waiter or mail hook may be handing those words over right now
    // (CommentInbox.TakeAfterStop is safe only once the process is gone); its own hooks hand them over in the typed turn.
    async Task<Maybe<Result<HostedActOutcome>>> TypedAfterEsc(HostedActRequest request, IReadOnlyCollection<ClaudeAgent> listed, string closing)
    {
        var id = request.SessionId;
        var escaped = await sessions.EscapedKeys(ShortIdOf(request, listed), request.Folder);
        if (escaped.IsFailure) return Maybe<Result<HostedActOutcome>>.None;
        Result<bool> typed;
        using (var keys = escaped.Value)
            typed = await keys.Type(request.Text.TrimEnd() + "\n\n" + closing);
        if (typed.IsFailure)
        {
            trace($"hosted acts: the comment for {id} could not be typed in, `claude stop` instead: {typed.Error}");
            return Maybe<Result<HostedActOutcome>>.None;
        }
        // From here a comment arriving within Settle goes into the inbox, which the typed turn reads at its Stop.
        MarkResumed(id);
        // The typed turn has begun: it stands for a resume's launch, for a comment that went into the inbox meanwhile
        // (Deskbar task 9edfdc92, see Beginning's block).
        Launched(id);
        trace($"hosted acts: comment for {id} typed in{(typed.Value ? "" : ", its turn not seen")}");
        return Maybe.From(Result.Success(new HostedActOutcome(HostedActRoad.EscapedForComment)));
    }

    // When each session's Stop was done by a real Esc (Escape), for a comment right after it (CommentByRoad). UI thread only.
    ImmutableDictionary<string, DateTimeOffset> keyEscaped = ImmutableDictionary<string, DateTimeOffset>.Empty;

    async Task<Result<string>> CommentByRoad(HostedActRequest request, Action<Task<Maybe<DateTimeOffset>>?> delivered)
    {
        var endsBefore = ends.GetValueOrDefault(request.SessionId);
        var listed = await Listed();
        // FOR THE TURN IT IS IN (part B, HostedAct.TurnAgeMs): a busy pause, or a comment written while it works, goes into
        // its mid-turn file, which its mail hook hands over after the next tool call (CommentInbox.DeliverNow, which itself
        // falls back to the inbox when a waiter registered after the turn began, i.e. the turn ended after all). A session
        // whose turn is over refuses a pause (IntoTurnOnly): a pause must never wake a session that finished on its own. A
        // comment whose turn ended meanwhile goes by the usual road below instead (review of the branch).
        //
        // IN A TURN MEANS THE TURN, NOT THE SESSION'S OWN JOB (Deskbar task 9bb5abef). The list keeps a background session
        // "busy" for as long as a job of its own runs on after its turn ended (a Monitor watching CI, a Bash left in the
        // background; ClaudeAgent.TurnOver has the measurement), with its state "done". Counted busy here, a comment for
        // such a session went into the mid-turn file, which only the mail hook after a tool call reads, and a session whose
        // turn is over makes no tool call: on 2026-12-13 a session that ended its turn with a 30-minute Monitor running and
        // no waiter took "dude" into that file at 09:53 and read it only at 10:07, after "hey" had restarted it. TurnOver
        // sends such a comment by the usual road below, where a live waiter takes it at once and a lapsed one means a resume.
        // A session an Esc brought back moments ago is in no turn, however busy the list calls it (EscapedLately).
        var escaped = EscapedLately(request.SessionId);
        // Nor is one being compacted: `claude agents` lists the `claude -p` run doing it under the session's id, busy and with
        // a process (measured 2026-12-22), but that run reads no mid-turn file.
        var inTurn = !escaped && !compacting.Contains(request.SessionId) && listed.Any(agent => agent.SessionId == request.SessionId && agent is { HasProcess: true, TurnOver: false });
        if (request.IntoTurnOnly && !inTurn) return Result.Failure<string>("its turn is over");
        if (request.TurnAgeMs is { } age && inTurn)
        {
            Touch(request.SessionId);
            return inbox.DeliverNow(request.SessionId, request.Text, Now - TimeSpan.FromMilliseconds(age))
                .Map(() => HostedActRoad.Inbox);
        }
        var session = SessionOf(request);
        // A ticked comment's stop under way counts as settling (see `stopping`): this one waits in the inbox for the resume.
        // So does a compaction before a resume, which can outlast Settle (see `compacting`).
        var settling = TouchedLately(request.SessionId) || stopping.Contains(request.SessionId) || compacting.Contains(request.SessionId);
        var row = listed.TryFirst(agent => agent.SessionId == request.SessionId);
        // ITS TURN IS OVER BUT ITS OWN JOB RUNS, AND NO WAITER LISTENS (Deskbar task 9bb5abef, the review of its branch).
        // CommentWake.PlanFor never stops a busy session, to spare the turn it is in, so such a row gets the inbox, where
        // nobody reads until the job's next event starts a turn and that turn's Stop registers a waiter: the 2026-12-13
        // session's Monitor ran for 30 minutes, and the comments waited with it. Its turn is over, so there is no turn to
        // spare: it is stopped and resumed with the comment like an idle session whose waiter lapsed. The stop ends the
        // job, which the resume's closing line tells the session (SessionBriefing.RestartedForComment), so it can start its
        // watch again. Only with the waiter lapsed: a live one takes the comment from the inbox at once, job or no job.
        var jobOnly = !settling && row is { HasValue: true, Value: { Background: true, HasProcess: true, Busy: true, TurnOver: true, WaitsOnPrompt: false, ShortId.HasValue: true } }
            && inbox.Lapsed(request.SessionId);
        // A SESSION THAT HAS NOT BEGUN KEEPS THE COMMENT FOR ITS FIRST TURN (Deskbar task deeb36dd, 2026-12-14). A session
        // waiting on a question at its start (the MCP servers', HostedBook's THE WAITING CASE) is listed here but has
        // written no transcript yet, so PlanFor found nothing it could resume and answered "No session of this task can be
        // resumed, so the comment was not sent to Claude": wrong, since the session is there and only waits, and the
        // comment was dropped. On the report's task the person asked "what is going on" twice and got that line each time.
        // For a session the last poll judged waiting (RemoteHosting's lastWaiting, HostedBook.WaitsAtStart: listed with no
        // process, no transcript written by its job, its job not final and begun within a day) the comment goes into its inbox instead: once
        // the question is answered the session begins, and its first turn's Stop hook hands the comment over. No resume and
        // no stop: either would start the session into the same question. Nor a pickup watch, whose stop and resume would
        // do the same. Not every row without a transcript (review): an ended session stays listed with no process, and its
        // inbox would be read by nobody, so that one keeps the plain refusal.
        // The poll's verdict (request.WaitsAtStart) is the whole test, with no "and no transcript here" on top (Deskbar task
        // 64568c3b): a session moved to this PC waits at its start WITH a transcript, the copy of its conversation, and
        // the poll already checked that nothing in it is newer than the job. With the extra check, a comment to such a
        // session went to PlanFor, whose resume starts it into the same question. The verdict is up to one poll old, so
        // the row as listed now must still have no process: a session that began since the poll has one, and a comment to
        // it must not go into an inbox it may never read (review of the branch).
        var unbegun = !settling && request.WaitsAtStart && row is { HasValue: true, Value.HasProcess: false };
        // AFTER AN ESC (Deskbar task c3b6dee9, review of the branch, finding 1): the bare resume leaves the session idle with
        // its waiter retired, but `claude agents` reports a session just resumed as busy for up to 30 s (ClaudeAgents), and
        // PlanFor never stops a busy one: the comment would go into an inbox nobody reads. So within Settle of the Esc the
        // session is stopped and resumed with the comment, as one whose waiter lapsed. Not once a comment resumed it since
        // (settling): that turn reads the inbox at its Stop.
        // AFTER A REAL ESC (Deskbar task e139c2a4, review of the branch, finding 5): the session is idle with its process,
        // its jobs and no waiter from that turn (Esc ends a turn without its Stop hook). The comment is typed in, not sent
        // by `claude stop` and a resume, which would kill what the Esc spared; only when typing fails does the plan go on.
        if (!settling && keyEscaped.TryGetValue(request.SessionId, out var keyAt) && Now - keyAt < Settle
            && row is { HasValue: true, Value: { Background: true, HasProcess: true, WaitsOnPrompt: false } }
            && await TypedAfterEsc(request, listed, SessionBriefing.TypedForComment) is { HasValue: true } typedIn)
            return typedIn.Value.Map(outcome => outcome.Road);
        var afterEscape = !settling && escaped
            && row is { HasValue: true, Value: { Background: true, HasProcess: true, WaitsOnPrompt: false, ShortId.HasValue: true } };
        var plan = settling || unbegun
            ? new WakePlan.Inbox(request.SessionId)
            : afterEscape
                ? new WakePlan.StopThenResume(session, row.Value.ShortId.Value)
            : jobOnly
                ? new WakePlan.StopThenResume(session, row.Value.ShortId.Value)
                // A big, cold, idle session is stopped and resumed even with a live waiter, so CompactedFirst can compact it
                // (Deskbar task 1a65ab5d, as CommentWaker does for this PC's own). Not while its inbox still holds something:
                // the waiter may be handing that over now, and the stop would kill the turn it starts (CommentWaker.Restrained).
                : CommentWake.PlanFor([session], listed.ToList(), sessions.TranscriptExists, inbox.Lapsed,
                    compactFirst: big => !inbox.Waiting(big.Id) && sessions.CompactsFirst(big));
        // Whether the mid-turn file can still be read by its own turn: a session listed with a process and in a turn, or
        // one held mid-turn by a permission question (listed "waiting", so not Busy, yet its turn goes on once answered).
        // Only otherwise are its words stranded, and folded into the inbox ahead of this comment (review of the branch).
        var midTurnLive = row is { HasValue: true, Value.HasProcess: true } && (!row.Value.TurnOver || row.Value.WaitsOnPrompt);
        // Marked before any await, so a comment that arrives while this one's resume is under way sees it.
        // A resume marks the session resumed as well (see `resumed`): a ticked comment right after it spares the new turn.
        if (plan is WakePlan.Resume or WakePlan.StopThenResume) MarkResumed(request.SessionId);
        else if (plan is WakePlan.Inbox) Touch(request.SessionId);
        trace($"hosted acts: comment for {request.SessionId} goes by {plan.GetType().Name}{(unbegun ? " (the session has not begun: it waits at its start)" : "")}");
        return plan switch
        {
            // Not running yet listed as needing the inbox: its orphaned waiter is retired first, so the message waits for
            // the next turn instead of being claimed by nobody (as ManagerActions.ByRoad does).
            WakePlan.Inbox(var id) => Result.Success()
                .Tap(() => { if (!Runs(listed, id) && !settling) inbox.Retire(id); })
                // With no turn left to read it (midTurnLive above), anything in the mid-turn file is stranded: it goes into
                // the inbox ahead of this comment and the waiter hands both over at once (Deskbar task 9bb5abef).
                .Bind(() => midTurnLive ? inbox.Deliver(id, request.Text) : inbox.DeliverAfterTurn(id, request.Text))
                // When a resume under way has begun its turn, for this comment's wake (Deskbar task 9edfdc92).
                .Tap(() => delivered(TurnBegunAfter(id)))
                // An idle session's waiter is trusted to claim it at once; WatchPickup checks that it did (task 2a40fdf5).
                .Tap(() => WatchPickup(request, settling || unbegun, row))
                .Map(() => HostedActRoad.Inbox),
            WakePlan.Resume => await ResumedWithStranded(request, HostedActRoad.Resumed, delivered, endsBefore),
            // Its waiter is retired before the stop: a cold session's is alive, and would claim a comment that arrives
            // during the stop for the process being killed (as in StopAndSend). A lapsed one's retire changes nothing.
            WakePlan.StopThenResume(_, var shortId) => await StopRetired(request.SessionId, shortId) is { IsFailure: true } notStopped
                ? NotStopped(request, notStopped.Error)
                : await ResumedWithStranded(jobOnly ? request with { Text = request.Text.TrimEnd() + "\n\n" + SessionBriefing.RestartedForComment } : request,
                    HostedActRoad.StoppedAndResumed, delivered, endsBefore),
            WakePlan.Nothing(var why) => Result.Failure<string>(why),
            var road => Result.Failure<string>($"no road for {road.GetType().Name}"),
        };
    }

    // ---- a hand-over nobody claimed (Deskbar task 2a40fdf5; InboxPickup in Core has the measurement and the rule) ----

    // After a message went into the inbox of an idle background session whose waiter looked alive, look again
    // InboxPickup.Within later. Nothing to watch for a session that is settling (this server resumed or stopped it a moment
    // ago, and the turn under way reads its inbox at its Stop), one whose waiter has lapsed (the plan did not trust the
    // inbox to begin with), or one that is not idle in the background with a short id (Missed's own conditions, asked of
    // the hand-over's row with nothing unread yet in question). Fire and forget, as the keep-warm round's own end is: a
    // restart of Deskbar forgets the watch, and the next comment plans afresh.
    void WatchPickup(HostedActRequest request, bool settling, Maybe<ClaudeAgent> row)
    {
        var id = request.SessionId;
        var handedTo = inbox.Generation(id);
        // A waiter held for a queued move (CommentInbox.Leaving.cs) leaves the inbox on purpose: not a missed pickup, which
        // would stop and restart the session here for the words its move takes along.
        if (settling || inbox.Lapsed(id) || handedTo.Map(g => inbox.HeldForMove(id, g)).GetValueOrDefault(false)
            || !InboxPickup.Missed(unread: true, handedTo, handedTo, row)) return;
        Observable.Timer(InboxPickup.Within)
            .SelectMany(_ => Observable.FromAsync(() => ui(() => Beginning(id, () => Unclaimed(request, handedTo)))))
            .Subscribe(
                outcome => outcome.TapError(e => trace($"hosted acts: {id} had an unclaimed inbox, and its restart failed: {e}")),
                e => trace($"hosted acts: the pickup check of {id} failed: {e.Message}"));
    }

    // The look itself, on the UI thread. Still unclaimed under the same waiter, and the session still idle: the waiter is
    // dead, so the session is stopped and resumed with what its inbox holds, the way StopAndSend restarts an idle one.
    //   * Retired BEFORE the take, so a waiter that is alive after all (slower than any measured) ends at its next look;
    //     anything it already claimed is gone from the inbox, the take finds nothing, and nothing is stopped.
    //   * The take comes before the stop, so a stop is only spent on words that are really there; a comment arriving
    //     during the stop counts as settling (`stopping`), goes into the inbox and is read at the resumed turn's Stop.
    //   * A stop or a resume that fails puts the words back, so none is lost; the waiter is retired by then, so the next
    //     comment finds the session lapsed and takes the stop-and-resume road with them (ResumedWithStranded).
    async Task<Result<HostedActOutcome>> Unclaimed(HostedActRequest request, Maybe<long> handedTo)
    {
        var id = request.SessionId;
        var nothing = Result.Success(new HostedActOutcome(HostedActRoad.None));
        if (!inbox.Unread(id)) return nothing;
        var listed = await Listed();
        // Checked after the list's await: a ticked comment's stop or a resume of this server's may have started meanwhile.
        if (stopping.Contains(id) || compacting.Contains(id) || ResumedLately(id) || escapes.ContainsKey(id)) return nothing;
        var row = listed.TryFirst(agent => agent.SessionId == id);
        if (!InboxPickup.Missed(inbox.Unread(id), handedTo, inbox.Generation(id), row)) return nothing;
        trace($"hosted acts: the inbox of {id} went unclaimed for {InboxPickup.Within.TotalSeconds:0} s while it was idle, so its waiter is gone; restarting it with the inbox");
        stopping = stopping.Add(id);
        try
        {
            inbox.Retire(id);
            // A keep-warm round's lone "reply OK" is not worth a restart, and must not ride one (as in StopAndSend).
            inbox.TakeKeepWarm(id);
            var words = inbox.Take(id);
            if (words.HasNoValue) return nothing;
            // Its resume reads what the inbox held (see Beginning's block).
            Swept(id);
            var stopped = await StopFirst(row.Value.ShortId.Value);
            if (stopped.IsFailure)
            {
                inbox.Deliver(id, words.Value);
                return Result.Failure<HostedActOutcome>($"its stop failed, the words are back in its inbox: {stopped.Error}");
            }
            MarkResumed(id);
            var resumed = await ResumedWith(request with { Text = words.Value.TrimEnd() + "\n\n" + SessionBriefing.RestartedForUnread },
                HostedActRoad.StoppedAndResumed);
            if (resumed.IsFailure) inbox.Deliver(id, words.Value);
            return resumed.Map(road => new HostedActOutcome(road));
        }
        finally { stopping = stopping.Remove(id); }
    }

    // ESC UNDER WAY, BY SESSION (Deskbar task c3b6dee9). The Stop act's whole run, its stop and its prompt-less resume, so a
    // comment arriving meanwhile can wait for it (Comment) and the pickup net and keep-warm rounds can leave it alone.
    //
    // Why a wait and not the Settle mark the Stop act used to set (MarkResumed, review of task 1f44bfaa's branch): Settle
    // means "a turn this server started will read the inbox at its Stop". Esc resumes the session with NO prompt, so no turn
    // runs, no Stop hook registers a waiter, and nothing ever reads that inbox. On 2026-12-14 at 08:23 UTC the user pressed
    // Stop on a session hosted on IT-PC094 and sent a ticked "stop" a moment later: the Stop act stopped the turn, the ticked
    // comment found the session "resumed lately", skipped its own stop, went into the inbox, and WatchPickup skipped it as
    // settling too. The page said "sent, not read yet" until someone typed in the session's terminal three minutes later.
    // Waiting for the Esc instead lets the comment plan against what is really there afterwards: an idle session whose waiter
    // was retired, which a ticked comment restarts with its words (StopAndSend, idle) and an unticked one stops and resumes
    // with them (CommentWake.PlanFor, waiter lapsed). Comments that waited go on together; the ones after the first
    // settle behind it (`stopping`, and ResumedLately asked again after the list), so the session is not stopped twice
    // beside the Esc's own resume, which is what the mark was for. A comment planned just BEFORE the Esc began is not
    // covered: as before, it takes the road it planned. UI thread only.
    ImmutableDictionary<string, Task<Result<string>>> escapes = ImmutableDictionary<string, Task<Result<string>>>.Empty;

    // Esc: the turn stopped, the session brought back idle with its conversation (no prompt, so no turn and no model call).
    // Registered in `escapes` before its first await and removed once it is over, whatever the outcome.
    Task<Result<string>> Stop(HostedActRequest request)
    {
        var id = request.SessionId;
        if (escapes.TryGetValue(id, out var already)) return already;
        var escape = Escape(request);
        // A stop that finished without awaiting anything is already complete: nothing to register.
        if (escape.IsCompleted) return escape;
        escapes = escapes.SetItem(id, escape);
        return Forgotten(id, escape);
    }

    // The Esc's result, once `escapes` no longer holds it (still on the UI thread: the await resumes on its context).
    async Task<Result<string>> Forgotten(string sessionId, Task<Result<string>> escape)
    {
        try { return await escape; }
        finally { escapes = escapes.Remove(sessionId); }
    }

    // When each session's Esc brought it back idle, for EscapedLately. UI thread only.
    ImmutableDictionary<string, DateTimeOffset> escaped = ImmutableDictionary<string, DateTimeOffset>.Empty;

    bool EscapedLately(string sessionId) => escaped.TryGetValue(sessionId, out var at) && Now - at < Settle;

    async Task<Result<string>> Escape(HostedActRequest request)
    {
        // A ticked comment's stop or the pickup net's restart is under way (review of the branch, finding 2b): a second stop
        // beside it would fork the session or kill the turn it is starting. Refused as the local Stop button refuses one
        // while a resume is in flight (ClaudeSessions.StopTurnNow).
        if (stopping.Contains(request.SessionId))
            return Result.Failure<string>("Deskbar is handing the session a comment right now. Try again in a moment.");
        // No turn runs while a compaction does, and a stop would end the compaction the waiting comment needs.
        if (compacting.Contains(request.SessionId))
            return Result.Failure<string>("Deskbar is compacting the session before it hands it a comment. Try again in a moment.");
        var listed = await Listed();
        if (!Runs(listed, request.SessionId)) return Result.Failure<string>("Claude is not running on the other PC for this task.");
        // A REAL ESC FIRST (Deskbar task e139c2a4, ClaudeSessions.EscapedKeys): the turn ends and the process, its jobs and
        // its waiter stay, so nothing is resumed or retired. The turn it ended is read as below, the process still running.
        var session = new TaskSession(request.SessionId, request.Folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);
        // Not `escaped` (EscapedLately): that one sends a comment right after it through `claude stop` and a resume, which
        // would kill what this Esc spared; `keyEscaped` types it in instead (CommentByRoad). The stopped turn is recorded
        // only when there was one (review of the branch, finding 5): on an idle session no Esc is pressed.
        var keys = await sessions.EscapedKeysWithTurn(ShortIdOf(request, listed), request.Folder);
        if (keys.IsSuccess)
        {
            keys.Value.Keys.Dispose();
            if (keys.Value.StoppedTurn)
            {
                var ended = await Task.Run(() => sessions.LastTurnIdOf(session));
                stoppedTurns = ended.HasValue ? stoppedTurns.SetItem(request.SessionId, ended.Value) : stoppedTurns.Remove(request.SessionId);
                keyEscaped = keyEscaped.Where(pair => Now - pair.Value < Settle).ToImmutableDictionary().SetItem(request.SessionId, Now);
            }
            return Result.Success(HostedActRoad.Stopped);
        }
        var stopped = await StopFirst(ShortIdOf(request, listed));
        if (stopped.IsFailure) return Result.Failure<string>($"Claude's turn could not be stopped: {stopped.Error}");
        // The process is gone, so the transcript's last turn is the one stopped. Read on the pool: it reads the whole file.
        var turn = await Task.Run(() => sessions.LastTurnIdOf(session));
        stoppedTurns = turn.HasValue ? stoppedTurns.SetItem(request.SessionId, turn.Value) : stoppedTurns.Remove(request.SessionId);
        inbox.Retire(request.SessionId);
        var back = await sessions.ResumeAndFind(["--bg", "--resume", request.SessionId], session);
        if (back.IsSuccess)
            escaped = escaped.Where(pair => Now - pair.Value < Settle).ToImmutableDictionary().SetItem(request.SessionId, Now);
        return back.IsSuccess
            ? Result.Success(HostedActRoad.Stopped)
            : Result.Failure<string>($"Claude's turn was stopped, but the session could not be resumed: {back.Error}");
    }

    // A QUEUED MOVE HOLDS THE SESSION'S WAITER (Deskbar-reports #140, #141 and #142; CommentInbox.Leaving.cs has the
    // measurement). The client queued `task restart --after-turn` for this session, so its waiter here must not wake it
    // with what is already in its inbox: that turn would run here, and the move would wait for it to end.
    // Its Text says which of three: none marks the session (above); ReleaseHold takes the mark away, the move being off;
    // ForgetUnread drops the words a move took a copy of, once the session resumed on the other machine (LinkMessages).
    Result<HostedActOutcome> HoldForMove(HostedActRequest request)
    {
        var id = request.SessionId;
        switch (request.Text)
        {
            case HostedActKind.ReleaseHold:
                inbox.Unmark(id);
                trace($"hosted acts: {id}'s move is off; its waiter hands its inbox over again");
                return new HostedActOutcome(HostedActRoad.Held);
            case HostedActKind.ForgetUnread:
                inbox.Forget(id);
                trace($"hosted acts: {id} resumed on the other machine with its unread words; the copy here is gone");
                return new HostedActOutcome(HostedActRoad.Held);
            default:
                return inbox.MarkLeaving(id)
                    .Tap(() => trace($"hosted acts: {id} is leaving once its turn ends; its waiter holds its inbox for the move"))
                    .Map(() => new HostedActOutcome(HostedActRoad.Held));
        }
    }

    // An End, and for one a leave made (or a HereAnyway, HostedActKind.TakeUnread) a COPY of the words that still waited for
    // the session here, read once it no longer runs and handed back for its resume on the other machine (Deskbar-reports
    // #140). The words stay until the client says ForgetUnread, so a move that fails later loses none. An unread keep-warm
    // round's message is not his and goes first, as in ResumedWithStranded. A plain End leaves the inbox as it always did.
    // The leaving mark goes either way, after the read: the session it held has left.
    async Task<Result<HostedActOutcome>> Ended(HostedActRequest request)
    {
        var ended = await End(request);
        if (ended.IsFailure || request.Text != HostedActKind.TakeUnread)
        {
            inbox.Unmark(request.SessionId);
            return ended.Map(road => new HostedActOutcome(road));
        }
        inbox.TakeKeepWarm(request.SessionId);
        var unread = inbox.UnreadCopy(request.SessionId).Map(SessionMove.CutUnread);
        inbox.Unmark(request.SessionId);
        if (unread.HasValue) trace($"hosted acts: {request.SessionId} left with {unread.Value.Length} characters it had not read; a copy goes with it");
        return new HostedActOutcome(ended.Value, Unread: unread.HasValue ? unread.Value : null);
    }

    // End: stopped and killed. A session already gone is ended all the same, as End does for a row with no process.
    async Task<Result<string>> End(HostedActRequest request)
    {
        // A compaction under way for a comment, or the stop before it, must not be followed by its resume (CompactedFirst,
        // `ends`): the session is over. The kill below takes the compaction's own process too, which names the session on its command line.
        compacting = compacting.Remove(request.SessionId);
        ends = ends.SetItem(request.SessionId, ends.GetValueOrDefault(request.SessionId) + 1);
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
        var session = new TaskSession(request.SessionId, request.Folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);
        var began = false;
        var resumed = await sessions.ResumeAndFind(ClaudeSessions.MessageArguments(request.SessionId, request.Text, chrome: false), session,
            launched: () => { began = true; Launched(request.SessionId); });
        // NOTHING STARTED, SO NOTHING SETTLES (Deskbar task 16693cca). The callers mark the session resumed before this
        // runs. Left on after a refused resume, the mark sent every comment of the next minute (Settle) into an inbox no
        // turn would read: on 2026-12-22 a second comment, ten seconds after a refused one, said it was sent and woke nobody. A
        // resume that was launched and only not listed in time keeps the mark: its turn runs, and a second would be a copy.
        // So does one `claude` ran out of time on: it may have handed the session to its daemon before it was ended.
        if (resumed.IsFailure && !began && !Deskbar.Windows.Claude.ClaudeCli.TimedOut(resumed.Error)) Unmark(request.SessionId);
        return resumed.IsSuccess ? Result.Success(road) : Result.Failure<string>($"the session could not be resumed: {resumed.Error}");
    }

    // A COMMENT'S RESUME CARRIES WHAT WAITED BEFORE IT (Deskbar task 9bb5abef). Words can be stranded here for a session
    // that is not running or whose waiter lapsed: a comment put in the mid-turn file during a turn whose end registered
    // no waiter (on 2026-12-13 Deskbar's control pipe was stuck for a while as that turn ended, so the Stop's waiter never
    // registered and the file was never folded), or one left in the inbox with nobody to read it. A resume with only the
    // new comment woke the session, which answered that one and read the older ones only after its first tool call, by
    // the mail hook: "the session awoke after I sent a message, but my message was read later". So they are taken first
    // and go ahead of the new comment, oldest first, as StopAndSend does for a ticked comment. Taken only once nothing can
    // still read them: the Resume road runs for a session with no process, StopThenResume after its stop has returned,
    // and the old waiter is retired before the take (ResumedWith retires it again, which is harmless). A resume that
    // fails puts the stranded words back into the inbox, so the next resume or the next waiter still reads them; the
    // comment itself fails as before and the client says so on the task.
    // A big, cold session is compacted before the take (CompactedFirst), so what arrives during it goes along too.
    // `delivered` is told when the resume went, after a compaction (HostedActOutcome.TurnBegun).
    async Task<Result<string>> ResumedWithStranded(HostedActRequest request, string road, Action<Task<Maybe<DateTimeOffset>>?> delivered, long endsBefore)
    {
        inbox.Retire(request.SessionId);
        var compacted = await CompactedFirst(request, endsBefore);
        if (compacted.IsFailure) return Result.Failure<string>(compacted.Error);
        if (compacted.Value.TurnBegun is { } begun) delivered(begun);
        if (compacted.Value.Back) return inbox.Deliver(request.SessionId, request.Text).Map(() => HostedActRoad.Inbox);
        // An unread keep-warm round's message is not a stranded word of his: taken back, not carried (as in StopAndSend).
        inbox.TakeKeepWarm(request.SessionId);
        var stranded = inbox.TakeAfterStop(request.SessionId);
        // Its resume reads what the inbox held (see Beginning's block).
        if (stranded.HasValue) Swept(request.SessionId);
        trace($"hosted acts: resume of {request.SessionId} for a comment{(stranded.HasValue ? ", with earlier words it had not read" : "")}");
        var resumed = await ResumedWith(request with { Text = stranded.Map(text => text.TrimEnd() + "\n\n").GetValueOrDefault("") + request.Text }, road);
        if (resumed.IsFailure) stranded.Tap(text => inbox.Deliver(request.SessionId, text));
        return resumed;
    }

    // A BIG, COLD SESSION IS COMPACTED BEFORE A COMMENT RESUMES IT (Deskbar task 1a65ab5d), by the rule this PC's own wakes
    // follow (ResumeCompaction, ClaudeSessions.WakeWith). Without it, a deploy notice on 2026-12-22 at 01:08 resumed hosted
    // session 6f2b42d0 after 102 idle minutes, and its first call wrote 180K tokens to the cache. Only for a comment: a
    // keep-warm round goes to a session judged warm, and an Esc's resume follows a turn that ran a moment ago.
    //
    // A compaction takes 20 to 60 seconds and may take five minutes (ResumeCompaction.Timeout), so for as long as it runs
    // the session is in `compacting`:
    //   * another comment settles into the inbox instead of resuming a second copy, and goes along with the resume, since
    //     the inbox is taken after the compaction;
    //   * a Stop and a keep-warm round are refused with the reason;
    //   * an End, one during the stop before the compaction too, drops the resume that would follow: it counts in `ends`,
    //     and the caller gives the count from before its stop (`endsBefore`).
    // After it the list is read again, as ClaudeSessions.CompactBeforeWake does. A session brought back meanwhile (its
    // window opened, say) is not resumed, which would start a copy: idle in the background it is stopped once more, since
    // its waiter was retired and nothing there would read an inbox; otherwise (Back) the comment goes into the inbox for
    // the turn it is in. A list that cannot be read resumes, as this server does without a compaction.
    //
    // THE WAKE LEDGER: the compaction is a turn of its own, whose entry CompactHosted writes. The resumed turn's entry must
    // then be stamped after it, not as the act arrived: TurnBegun carries that moment to RemoteHosting.RecordWake, for a
    // comment left in the inbox (Back) as well.
    // UI thread only.
    ImmutableHashSet<string> compacting = ImmutableHashSet<string>.Empty;

    // How many times each session was ended here, so a resume prepared before an End can tell (see above). UI thread only.
    ImmutableDictionary<string, long> ends = ImmutableDictionary<string, long>.Empty;

    // What CompactedFirst found: whether the session came back by itself, and, if a compaction ran, when it was over.
    sealed record Prepared(bool Back, Task<Maybe<DateTimeOffset>>? TurnBegun);

    async Task<Result<Prepared>> CompactedFirst(HostedActRequest request, long endsBefore)
    {
        var id = request.SessionId;
        compacting = compacting.Add(id);
        try
        {
            if (ends.GetValueOrDefault(id) != endsBefore) return Result.Failure<Prepared>(EndedMeanwhile);
            var ran = await sessions.CompactHosted(SessionOf(request), request.TaskId is { } task ? Maybe.From(task) : Maybe<Guid>.None,
                Maybe.From(request.Wake!).Bind(WakeLedger.ReasonNamed).GetValueOrDefault(WakeReason.UserComment));
            var fresh = ran ? await sessions.ListNow() : Result.Failure<IReadOnlyList<ClaudeAgent>>("nothing was compacted");
            var row = fresh.Map(list => list.TryFirst(agent => agent.SessionId == id && agent.HasProcess)).GetValueOrDefault();
            var restopped = ends.GetValueOrDefault(id) == endsBefore && row is { HasValue: true, Value: { Background: true, TurnOver: true, WaitsOnPrompt: false, ShortId: { HasValue: true } shortId } }
                && (await StopFirst(shortId.Value)).IsSuccess;
            if (ends.GetValueOrDefault(id) != endsBefore) return Result.Failure<Prepared>(EndedMeanwhile);
            // Again from here: the compaction may have used up the Settle that began before it.
            MarkResumed(id);
            var back = row.HasValue && !restopped;
            if (row.HasValue) trace($"hosted acts: {id} came back while it was being compacted, {(back ? "the comment goes into its inbox" : "stopped again for the resume")}");
            return new Prepared(back, ran ? Task.FromResult(Maybe.From(Now)) : null);
        }
        finally { compacting = compacting.Remove(id); }
    }

    const string EndedMeanwhile = "the session was ended before the comment reached it";

    static TaskSession SessionOf(HostedActRequest request) =>
        new(request.SessionId, request.Folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);

    // The stop before a comment's resume was refused, so the session still runs, with its waiter retired for the stop. The
    // words stay in its inbox, and the marks go, so the next comment finds a lapsed waiter and carries them along
    // (ResumedWithStranded) instead of settling behind a resume that never came. Said as StopAndSend says it.
    Result<string> NotStopped(HostedActRequest request, string error)
    {
        Unmark(request.SessionId);
        return Result.Failure<string>($"the session could not be stopped to take the comment: {error}"
            + (inbox.Deliver(request.SessionId, request.Text).IsSuccess
                ? ". Your comment is kept there and goes with your next comment, or when the session is resumed."
                : ""));
    }

    Task<Result> StopRetired(string sessionId, string shortId)
    {
        inbox.Retire(sessionId);
        return StopFirst(shortId);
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

    // ---- the answer to the MCP servers' question a session waits on at its start (Deskbar task e0324eb0) ----

    // The person answered McpQuestion on the client: this PC writes the answer into the session's folder, where Claude
    // Code's own dialog writes it (McpApprovalFile, the measurements in McpApproval's header), and respawns the session so it
    // starts with the same id and prompt. Only for a session listed here with no process, which is how one waiting at its
    // start is listed (HostedBook's THE WAITING CASE): a session that runs has been answered in a terminal already, and
    // writing then would change a setting nobody asked about. The road it answers with is the names answered for, which the
    // client puts in the thread (HostedActSender.Answered).
    async Task<Result<string>> AnswerStart(HostedActRequest request)
    {
        // The two buttons' words, or a per-server pick (Deskbar task 8495fd3e, McpAnswer.ActText).
        if (!McpAnswer.FromActText(request.Text, HostedActKind.AnswerUse, HostedActKind.AnswerWithout).TryGetValue(out var answer))
            return Result.Failure<string>($"no answer in \"{request.Text}\"");
        var listed = await Listed();
        if (listed.TryFirst(agent => agent.SessionId == request.SessionId) is not { HasValue: true, Value.HasProcess: false })
            return Result.Failure<string>(McpQuestion.NoLongerWaits);
        var answered = await Task.Run(() => McpApprovalFile.Answer(request.Folder, answer));
        if (answered.IsFailure) return Result.Failure<string>(answered.Error);
        trace($"hosted acts: MCP servers {string.Join(", ", answered.Value)} answered ({McpQuestion.Words(answer)}) in {request.Folder}, respawning {request.SessionId}");
        return (await sessions.Respawn(ShortIdOf(request, listed)))
            .Map(() => string.Join(", ", answered.Value))
            .MapError(e => $"the answer was saved, but the session did not start again: {e}");
    }

    // The list's short id first (a resume can print a new one), then the record's, then the id's first eight characters,
    // which is what `claude --bg` prints.
    // ---- the screen (Deskbar task 02a17107) ----

    // A message for the session started no turn within ResumeLanding.Wait, as the client sees by the session's hooks, or
    // the session has waited on a dialog for a while (the client's waiting watch, from HostedRow.Waiting, task a1580e20),
    // and the client asks what its screen waits on, to say it on the task (ClaudeSessions.Landing.cs on the client). Read
    // here with `claude logs <short id>`, as the client reads a session of its own; the road is ResumeLanding.RoadOf,
    // "unknown" when nothing is recognised or the screen could not be read. Since task a1580e20 the answer carries the
    // screen's last lines too (ScreenDialog.ForWire), so the client can put the dialog's own words and answers on the task;
    // an older client ignores them. Read only: nothing on the session is touched.
    async Task<Result<HostedActOutcome>> Screen(HostedActRequest request)
    {
        var listed = await Listed();
        var screen = await sessions.ReadScreenText(ShortIdOf(request, listed));
        var wait = screen.IsSuccess ? ResumeLanding.ScreenQuestion(screen.Value) : ScreenWait.Unknown;
        trace($"hosted acts: screen of {request.SessionId} read: {wait}{(screen.IsFailure ? $" (not read: {screen.Error})" : "")}");
        return new HostedActOutcome(ResumeLanding.RoadOf(wait), Screen: screen.IsSuccess ? ScreenDialog.ForWire(screen.Value) : null);
    }

    // ---- an answer pressed in the dialog on the screen (Deskbar task a1580e20) ----

    // The person clicked an answer of the screen question on the client's task (ScreenQuestions there): pressed here as
    // this PC presses one for a session of its own (ScreenPresser: the screen read again, a hidden attach, arrow keys with
    // the screen read after each, Enter once the cursor rests on the answer), only while the dialog the client read is up
    // (ScreenPick.On). The answer carries the screen after the press, where the client looks for a dialog that followed.
    // The press waits seconds between keys, so it runs on the pool, never holding the UI thread.
    async Task<Result<HostedActOutcome>> ScreenPress(HostedActRequest request)
    {
        if (!ScreenPick.FromActText(request.Text).TryGetValue(out var pick)) return Result.Failure<HostedActOutcome>($"no answer in \"{request.Text}\"");
        // One press per session at a time (review of task a1580e20's branch): a client that gave up waiting can see the
        // dialog still up mid-press and ask again, and a second hidden attach beside the first would fight it for the session.
        if (pressing.Contains(request.SessionId)) return Result.Failure<HostedActOutcome>("an answer is already being pressed in that session.");
        // Nor beside Remote Control's hidden attach (task c1c2d155), which the press's attach would take the session from.
        if (switching.Contains(request.SessionId)) return Result.Failure<HostedActOutcome>(SwitchUnderWay);
        pressing = pressing.Add(request.SessionId);
        try
        {
            return await PressNow(request, pick);
        }
        finally
        {
            pressing = pressing.Remove(request.SessionId);
        }
    }

    // The sessions a press is under way in. UI thread only (Carry's `ui`; the awaits come back to it).
    ImmutableHashSet<string> pressing = ImmutableHashSet<string>.Empty;

    async Task<Result<HostedActOutcome>> PressNow(HostedActRequest request, ScreenPick pick)
    {
        var listed = await Listed();
        var shortId = ShortIdOf(request, listed);
        trace($"hosted acts: pressing \"{pick.Options[pick.Target]}\" on {request.SessionId}");
        var pressed = await Task.Run(() => presser.Press(shortId, request.Folder, pick));
        trace($"hosted acts: press on {request.SessionId}: {(pressed.IsSuccess ? "done" : pressed.Error)}");
        return pressed.Map(after => new HostedActOutcome(HostedActRoad.Pressed, Screen: ScreenDialog.ForWire(after)));
    }

    // ---- Remote Control on (Deskbar task c1c2d155) ----

    // The client's person pressed Phone on the session's line in the task window: Remote Control is turned on here as this
    // PC turns it on for a session of its own (ClaudeTaskActions.RemoteControlOn, SessionRemoteControl): a bridge the job's
    // state.json already names gives its link without a key typed, otherwise /remote-control goes into a hidden attach. Only
    // a background session with a process here, and not while a question waits on its screen (a key would answer it). The
    // typing waits seconds, so it runs on the pool, never holding the UI thread; one per session at a time, as a press.
    async Task<Result<HostedActOutcome>> RemoteControlOn(HostedActRequest request)
    {
        if (switching.Contains(request.SessionId)) return Result.Failure<HostedActOutcome>(SwitchUnderWay);
        // One hidden attach per session (review of the branch): not beside a press of an answer, whose keys it would take.
        if (pressing.Contains(request.SessionId)) return Result.Failure<HostedActOutcome>("an answer is being pressed in that session: try again in a moment.");
        // The list shows a compaction's own `claude -p` run as the session with a process (see `compacting`), and an attach by
        // the job's short id would wake the stopped session beside it.
        if (compacting.Contains(request.SessionId)) return Result.Failure<HostedActOutcome>("the session is being compacted before a comment wakes it: try again in a moment.");
        switching = switching.Add(request.SessionId);
        try
        {
            var listed = await Listed();
            if (listed.TryFirst(agent => agent.SessionId == request.SessionId) is not { HasValue: true } found || !found.Value.HasProcess)
                return Result.Failure<HostedActOutcome>("the session is not running on that PC now: comment on the task to wake it, then try again.");
            if (found.Value.WaitsOnPrompt)
                return Result.Failure<HostedActOutcome>("a question waits in the session: answer it first.");
            var shortId = ShortIdOf(request, listed);
            var folder = request.Folder.Length > 0 ? request.Folder : null;
            trace($"hosted acts: Remote Control on for {request.SessionId}");
            var on = await Task.Run(async () =>
            {
                if (bridgeLink(shortId).TryGetValue(out var already)) return Result.Success(already);
                var attached = attach(shortId, folder);
                if (attached.IsFailure) return Result.Failure<string>($"the session could not be attached to ({attached.Error})");
                using var terminal = attached.Value;
                // No hook here tells of a dialog in a hosted session, so only the screen checks in TurnOn guard the keys.
                return await SessionRemoteControl.TurnOn(terminal, delay => Task.Delay(delay), () => false);
            });
            trace($"hosted acts: Remote Control on {request.SessionId}: {(on.IsSuccess ? on.Value : on.Error)}");
            return on.Map(link => new HostedActOutcome(HostedActRoad.RemoteControlOn, Link: link));
        }
        finally
        {
            switching = switching.Remove(request.SessionId);
        }
    }

    // The person picked a model on the session's page (Deskbar task 86347515): the picker is worked here as this PC works it for a
    // session of its own (ClaudeTaskActions.SwitchModel, ModelSwitch), under the rules Remote Control has above.
    async Task<Result<HostedActOutcome>> SwitchModel(HostedActRequest request)
    {
        if (!SessionModels.FromName(request.Text).TryGetValue(out var model)) return Result.Failure<HostedActOutcome>($"this server does not know the model {request.Text}");
        if (switching.Contains(request.SessionId)) return Result.Failure<HostedActOutcome>(SwitchUnderWay);
        if (pressing.Contains(request.SessionId)) return Result.Failure<HostedActOutcome>("an answer is being pressed in that session: try again in a moment");
        if (compacting.Contains(request.SessionId)) return Result.Failure<HostedActOutcome>("the session is being compacted before a comment wakes it: try again in a moment");
        switching = switching.Add(request.SessionId);
        try
        {
            var listed = await Listed();
            if (listed.TryFirst(agent => agent.SessionId == request.SessionId) is not { HasValue: true } found || !found.Value.HasProcess)
                return Result.Failure<HostedActOutcome>("the session is not running on that PC now: comment on the task to wake it, then try again");
            if (found.Value.WaitsOnPrompt) return Result.Failure<HostedActOutcome>(ModelSwitch.QuestionWaits);
            var shortId = ShortIdOf(request, listed);
            var folder = request.Folder.Length > 0 ? request.Folder : null;
            trace($"hosted acts: {request.SessionId} to {model.Name}");
            var switched = await Task.Run(async () =>
            {
                var attached = attach(shortId, folder);
                if (attached.IsFailure) return Result.Failure<string>($"the session could not be attached to ({attached.Error})");
                using var terminal = attached.Value;
                // No hook here tells of a dialog in a hosted session, so only the screen checks in ModelSwitch guard the keys.
                return await ModelSwitch.To(terminal, model, delay => Task.Delay(delay));
            });
            trace($"hosted acts: {request.SessionId} to {model.Name}: {(switched.IsSuccess ? switched.Value : switched.Error)}");
            return switched.Map(_ => new HostedActOutcome(HostedActRoad.ModelSwitched));
        }
        finally
        {
            switching = switching.Remove(request.SessionId);
        }
    }

    const string SwitchUnderWay = "Deskbar is already switching something in that session (Remote Control or its model): try again in a moment.";

    // The sessions Remote Control is being turned on in, or whose model is being changed: one hidden attach per session. UI thread only (Carry's `ui`; the awaits come back to it).
    ImmutableHashSet<string> switching = ImmutableHashSet<string>.Empty;

    static string ShortIdOf(HostedActRequest request, IReadOnlyCollection<ClaudeAgent> listed) =>
        listed.TryFirst(agent => agent.SessionId == request.SessionId).Bind(agent => agent.ShortId)
            .Or(request.ShortId)
            .GetValueOrDefault(request.SessionId[..Math.Min(8, request.SessionId.Length)]);
}
