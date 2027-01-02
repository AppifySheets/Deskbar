using System.IO;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// WHAT THE SERVER READS FROM A HOSTED SESSION'S TRANSCRIPT FOR THE CLIENT'S KEEP-WARM (remote sessions step 5, part B;
// Petre's pick B, "this PC decides": the client judges and budgets every round, the server only carries it out).
//
// The transcript of a session this PC runs for the paired client exists only here, so the facts keep-warm judges by are
// read here and sent on the session's row (RemoteHosting.SendRows): its last billed call, its cache's lifetime and whether a
// round must not go now (KeepWarm.Blocked). After a round, the reply's call is read here too (HostedSessionActs).
//
// Thread-safe: only the transcript file is read, at its own path under the claude home (no sweep of the project folders, no
// cache), so RemoteHosting calls it on the pool. The client's stopped turns are not known here; a turn it stopped with
// `claude stop` therefore reads as cut off, and the round waits for the session's next real turn, which errs on the safe
// side. One that ended on an Esc's marker goes over by its id instead, for the client to judge (KeepWarm.Interrupted).
public sealed partial class ClaudeSessions
{
    /// <summary>The keep-warm facts of a hosted session, or none when its transcript is not at its own path here.</summary>
    public Maybe<HostedWarmth> WarmthOf(string sessionId, string folder) =>
        HostedPath(sessionId, folder).Map(path =>
        {
            var tail = KeepWarmTail(path, [], DateTimeOffset.Now);
            var last = ResumeCompaction.LastCall(tail);
            var now = DateTimeOffset.Now;
            // A hosted session runs on THIS PC's Claude account, so this PC's switch is the one that turns its cache cold
            // (task f6fc30fc; the client's own switch does not touch it, ClaudeAccountSwitch). Said as a block, so the
            // client's JudgeHosted refuses the round. State is an immutable snapshot, so reading it on the pool is safe.
            var switched = manager.State.UsageAccountSince is { } since && last.HasValue && last.Value.At < since
                ? $"its cache was this server's Claude account's before the switch at {since.ToLocalTime():ddd HH:mm}"
                : null;
            return new HostedWarmth(last.GetValueOrDefault(), (long)ResumeCompaction.CacheLifeOf(tail).TotalMilliseconds,
                switched ?? KeepWarm.Blocked(tail, [], now).GetValueOrDefault())
            {
                // The call's age, not only its moment: the client's clock may not agree with this one (LastAgoMs).
                LastAgoMs = last.HasValue ? (long)Math.Max(0, (now - last.Value.At).TotalMilliseconds) : null,
                InterruptedTurn = ClaudeTranscript.InterruptedTurn(tail).GetValueOrDefault(),
            };
        });

    /// <summary>The first billed call a hosted session made after <paramref name="since"/> (a keep-warm round's reply).</summary>
    public Maybe<UsageCall> CallAfter(string sessionId, string folder, DateTimeOffset since) =>
        HostedTail(sessionId, folder).Bind(tail => ResumeCompaction.FirstCallAfter(tail, since));

    /// <summary>
    /// A round on a hosted session ended with no answer: the session is stopped once its cache has expired, if Claude Code
    /// still retries the round then (StopWhenCold), unless <paramref name="spare"/> says so. Called on the UI thread.
    /// </summary>
    public void StopHostedWhenCold(string sessionId, string folder, Func<bool> spare) =>
        StopWhenCold(sessionId, () => HostedPath(sessionId, folder), spare);

    /// <summary>
    /// This PC's machine-busy state for the paired client (part B, the busy pause decided on the server): how long its busy
    /// spell has lasted, why, and whether it is still measuring. Read on the pool by RemoteHosting: `load` and the settings are
    /// immutable values swapped whole on the UI thread, so a read sees one or the other, never half of one.
    /// </summary>
    public HostedLoad LoadNow()
    {
        var settings = manager.State.BusySettings;
        var state = load;
        var now = scheduler.Now;
        return new HostedLoad(
            settings.On && state.BusySince.TryGetValue(out var since) ? (long)Math.Max(0, (now - since).TotalMilliseconds) : null,
            state.Why, state.Measuring(now, settings.Window));
    }

    /// <summary>
    /// Compacts a hosted session that is big and gone cold, before HostedSessionActs resumes it with a comment (Deskbar task
    /// 1a65ab5d): the verdict and the run are Compact's, as for this PC's own sessions. Answers whether the compaction ran, so
    /// the caller reads the list again; one that failed or timed out ran too, and never stops the resume. The session does
    /// not run now. <paramref name="reason"/> is the comment's, for the wake ledger. Called on the UI thread; completes there.
    /// </summary>
    public async Task<bool> CompactHosted(TaskSession session, Maybe<Guid> taskId, WakeReason reason) =>
        (await CompactUnlessClosing(session, taskId, reason)).GetValueOrDefault(false);

    // CompactHosted's run, with none when Deskbar closed during it: its `claude` may then still be writing the transcript.
    Task<Maybe<bool>> CompactUnlessClosing(TaskSession session, Maybe<Guid> taskId, WakeReason reason)
    {
        var at = scheduler.Now;
        // Taken here, on the UI thread, for the verdict off it. This PC's account is the one a hosted session runs on.
        var cacheSince = CacheSince;
        return OffThread(() => Compact(session, at, cacheSince, new WakeEntry(at, session.Id, taskId, reason)))
            .Catch((Exception e) => Observable.Return(new Compaction(true, Maybe<(long, long)>.None, $"was not compacted before its resume: {e.Message}")))
            .Do(compaction => { if (compaction.Ran) trace?.Invoke($"claude sessions: hosted {session.Id} {compaction.Trace}"); })
            .Select(compaction => Maybe.From(compaction.Ran))
            .TakeUntil(stopping)
            .DefaultIfEmpty(Maybe<bool>.None)
            .ToTask();
    }

    /// <summary>
    /// Compacts a session just moved to this PC, before RemoteHosting resumes it in <paramref name="folder"/> (Deskbar task
    /// 7fa337d4): CompactHosted, on the transcript the move put there. A session that ran on this PC before may have an
    /// older copy remembered in another folder (TranscriptOf), so the new one is remembered first, or the verdict would
    /// judge the old conversation. Answers whether a compaction ran, or a failure when Deskbar closed during it, after which
    /// the session must not be resumed. Called on the UI thread; completes there.
    /// </summary>
    // QueuedStart: the server cannot tell his "Restart on" from a move Deskbar made, and nobody clicked on this PC.
    public async Task<Result<bool>> CompactMoved(Guid taskId, string sessionId, string folder)
    {
        var session = new TaskSession(sessionId, folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);
        HostedPath(sessionId, folder).Tap(path => { Found(session, path); });
        return (await CompactUnlessClosing(session, taskId, WakeReason.QueuedStart)).ToResult(HostedBook.RestartedMidStart);
    }

    Maybe<IReadOnlyList<string>> HostedTail(string sessionId, string folder) => HostedPath(sessionId, folder).Map(ReadTail);

    Maybe<string> HostedPath(string sessionId, string folder) =>
        Maybe.From(ClaudeTranscript.PathOf(claudeHome, folder, sessionId)).Where(File.Exists);

    // ---- THE CLIENT'S SIDE: KEEP-WARM ROUNDS FOR HOSTED SESSIONS (part B) ----
    //
    // A task whose session runs on the paired server is a keep-warm candidate like any other (asking the user, or held), as
    // long as its server is connected and has sent the facts to judge it by (HostedWarmable). It is judged from those facts
    // instead of a transcript tail here (JudgeHosted), budgeted with every other round, and the round goes to the server as
    // a KeepWarm act (HostedRound). The session's hooks reach this PC as for any hosted session, so the desk hears the round's
    // Stop as usual; then, or when the round times out, FinishRound ends it on the server (EndHostedRound), which answers with
    // the reply's call, and the round is measured with it here (Measured), as a local round is.

    // ---- THE CLIENT'S SIDE: THE BUSY PAUSE BY THE SERVER'S LOAD (part B, BusyPauseTick) ----

    /// <summary>The server's busy state as it last reported it (HostedStarts.LoadOf); none for a server that sent none.</summary>
    public Func<Guid, Maybe<(Maybe<DateTimeOffset> Spell, string Why, bool Measuring)>> HostedLoadOf { get; set; } =
        _ => Maybe<(Maybe<DateTimeOffset>, string, bool)>.None;

    /// <summary>Whether the server's latest rows say this hosted session is busy in a turn (HostedStarts.Busy).</summary>
    public Func<string, bool> HostedBusy { get; set; } = _ => false;

    // A turn began by the session's hooks and has not ended (they reach this PC for a hosted session too).
    bool HookTurn(string sessionId) =>
        tasks.TurnsStarted.TryGetValue(sessionId, out var began) && !(tasks.TurnsEnded.TryGetValue(sessionId, out var ended) && ended >= began);

    /// <summary>The facts the server sent for a hosted session (HostedStarts.WarmthOf); none until they come.</summary>
    public Func<TaskSession, Maybe<HostedWarmth>> HostedWarmthOf { get; set; } = _ => Maybe<HostedWarmth>.None;

    /// <summary>Whether a keep-warm act can go to the session's server now (HostedActSender.CanAsk).</summary>
    public Func<TaskSession, bool> CanAskHosted { get; set; } = _ => false;

    /// <summary>A keep-warm act for a hosted session, answered by its server (HostedActSender.Ask).</summary>
    public Func<Guid, TaskSession, string, string, TimeSpan, Task<Result<HostedActDone>>> AskHosted { get; set; } =
        (_, _, _, _, _) => Task.FromResult(Result.Failure<HostedActDone>("no paired server"));

    // How long a round's start or end may wait for the server's answer: the end reads the reply for up to ReplyLineWithin
    // there, and a resume takes up to a minute.
    static readonly TimeSpan HostedAnswerWithin = TimeSpan.FromSeconds(90);

    bool HostedWarmable(TaskSession session) => session.Hosted && CanAskHosted(session) && HostedWarmthOf(session).HasValue;

    // A hosted candidate judged from its server's facts: what blocks it there first, then the same rule as a local one.
    Result<KeepWarmPlan> JudgeHosted(KeepWarmCandidate candidate, Maybe<long> measured, double spent, bool missed, DateTimeOffset now) =>
        HostedWarmthOf(candidate.Session) is { HasValue: true } facts
            ? Maybe.From(facts.Value.Blocked!).Or(() => KeepWarm.Interrupted(Maybe.From(facts.Value.InterruptedTurn!), StoppedTurns())) is { HasValue: true, Value: var why }
                ? Result.Failure<KeepWarmPlan>(why)
                : KeepWarm.Judge(candidate, facts.Value.Last.AsMaybe(), facts.Value.CacheLife, measured, spent, missed, now)
            : Result.Failure<KeepWarmPlan>("the other PC has sent nothing to judge it by");

    // The hosted round under way: its issue moment and the session (with its Host), so its end goes to the same server.
    (DateTimeOffset IssuedAt, TaskSession Session)? hostedRound;

    bool IsHostedRound(KeepWarmDesk.Call call) => hostedRound is { } round && round.IssuedAt == call.IssuedAt;

    // Step 2 for a hosted session: judged again on the board right before the call (as StartRound does), then sent.
    void HostedRound(KeepWarmPlan plan)
    {
        var session = plan.Candidate.Session;
        var now = scheduler.Now;
        var again = KeepWarm.Candidates(tasks.Board, heldSince, lastLive, Unbegun, now, HostedWarmable)
            .TryFirst(c => c.Session.Id == session.Id && c.TaskId == plan.Candidate.TaskId)
            .ToResult("it is no longer a candidate")
            .Bind(candidate => JudgeHosted(candidate,
                keepWarmMeasured.TryGetValue(session.Id, out var measured) ? measured : Maybe<long>.None,
                KeepWarm.SpentOn(keptRounds, candidate), Missed(session.Id), now));
        if (again.IsFailure)
        {
            keepWarmSkipped = keepWarmSkipped.Add((session.Id, plan.NextAt));
            trace?.Invoke($"claude sessions: keep-warm of {session.Id} on the other PC not sent: {again.Error}");
            return;
        }
        var call = new KeepWarmDesk.Call(plan.Candidate.TaskId, session.Id, session.Folder, Resumed: false, now);
        keepWarmStarting = true;
        keepWarm!.Begin(call);
        hostedRound = (call.IssuedAt, session);
        Issued(again.Value, call, "to the other PC");
        Observable.FromAsync(() => AskHosted(call.TaskId, session, HostedActKind.KeepWarm, again.Value.Candidate.Message, HostedAnswerWithin))
            .ObserveOn(scheduler)
            .Catch((Exception e) => Observable.Return(Result.Failure<HostedActDone>(e.Message)))
            .TakeUntil(stopping)
            .Subscribe(answer =>
            {
                keepWarmStarting = false;
                if (answer.IsSuccess)
                {
                    trace?.Invoke($"claude sessions: keep-warm of {session.Id} went on the other PC by {answer.Value.Road}");
                    return;
                }
                trace?.Invoke($"claude sessions: keep-warm of {session.Id} on the other PC failed: {answer.Error}");
                keepWarmSkipped = keepWarmSkipped.Add((session.Id, plan.NextAt));
                // Already ended and measured (its Stop came before this answer, review of the branch): the round ran and
                // was counted, and its end already went to the server.
                if (keepWarmFinishing == call.IssuedAt) return;
                // Nothing ran, so nothing was spent: the round's estimate comes off the budget again, as for a failed resume.
                keptRounds = keptRounds.RemoveAll(r => r.TaskId == call.TaskId && r.At == call.IssuedAt);
                hostedRound = null;
                if (keepWarm!.InFlight.Map(c => c.IssuedAt == call.IssuedAt).GetValueOrDefault(false)) keepWarm.End();
                // The answer may only have been lost (a timeout during a restart there, the link dropping): the server may
                // still hold the round, so it is told to end it. A server with no round refuses, which is fine; one that
                // never hears this ends the round itself after a while (HostedSessionActs.RoundMargin).
                _ = AskHosted(call.TaskId, session, HostedActKind.KeepWarmEnd, "", HostedAnswerWithin);
            });
    }

    // Steps 3 and 4 for a hosted round (from FinishRound, once per round): the server ends it and answers with the reply's
    // call. Real work seen here (a turn of its own began, Deskbar is waking it) keeps the session running there.
    void EndHostedRound(KeepWarmDesk.Call call, string replier)
    {
        var session = hostedRound!.Value.Session;
        hostedRound = null;
        var realWork = tasks.TurnsStarted.TryGetValue(replier, out var turn) && turn > call.IssuedAt || Waking(call.SessionId);
        Observable.FromAsync(() => AskHosted(call.TaskId, session, HostedActKind.KeepWarmEnd, realWork ? HostedActKind.KeepRunning : "", HostedAnswerWithin))
            .ObserveOn(scheduler)
            .Catch((Exception e) => Observable.Return(Result.Failure<HostedActDone>(e.Message)))
            .TakeUntil(stopping)
            .Subscribe(answer =>
            {
                answer.Match(
                    done => Measured(call, replier, done.Reply.AsMaybe()),
                    error => trace?.Invoke($"claude sessions: keep-warm end of {call.SessionId} on the other PC failed: {error}"));
                if (keepWarm?.InFlight.Map(c => c.IssuedAt == call.IssuedAt).GetValueOrDefault(false) ?? false) keepWarm!.End();
            });
    }
}
