using System.Collections.Immutable;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// JOB 6: KEEPING WAITING SESSIONS' CACHES WARM (task c7626c04; the rules and their reasons in Core's KeepWarm, the hooks'
// side in KeepWarmDesk and RemoteControl.KeptWarm; design docs/superpowers/specs/2026-11-29-keep-warm-while-held-design.md,
// its last section). What this file does, on every poll (KeepWarmTick):
//
//   1. THE SCAN, every KeepWarm.ScanEvery: the candidates (KeepWarm.Candidates: a task asking the user, or work the cap
//      holds) are taken from the board on the UI thread, each one's transcript tail is read OFF it for its last billed
//      call and its cache's lifetime, and back here each is judged (KeepWarm.Judge). What is kept goes to `keepWarmPlans`
//      and to the desk's status for `keep-warm status`; a verdict that changed is traced once.
//   2. THE ROUND, one at a time: the due plan with the biggest reload that the budget allows (KeepWarm.ByReload, MayCall)
//      goes. The list is read fresh first, as before every resume (a resume of a listed session starts a copy):
//        * listed, idle, with a live comment waiter and nothing in its inbox: the message goes into its inbox, and the
//          waiter hands it over as a new turn, the way a comment reaches it (no second process, no fork);
//        * not listed: `claude --bg --resume <id> <message>`, plain, no flag (a flag forks it and a model change misses
//          the cache; only a session with no job here gets flags, which keep its model: RunResume, FirstResume). A copy it prints is claimed for the task (NoteCopy) and told to the desk;
//        * listed, idle, in the background, with NO live waiter and nothing in its inbox (task 81f679fe: Claude Code's
//          self-update restarts its sessions, which retires their waiters): `claude stop`, then the plain resume above.
//          The stop runs inside the round, while it counts as starting, so a comment arriving meanwhile waits for it
//          (EndRoundFor) instead of resuming beside it. Not while a Deskbar window is open on it (the stop would close
//          it), and not when a wake of its own came while the list was read;
//        * listed any other way (busy, a window's session, or a message waiting): not this round; traced once.
//   3. THE REPLY (KeepWarmReplied, from the desk when the round's Stop hook comes): the reply's call is read from the
//      transcript off the UI thread, ONE trace line says what it read and wrote (a miss shows at once: it read less than
//      half its prompt, and the session is then left cold until its next real turn), the round's estimate is replaced by
//      what it wrote, and a session resumed for the round is stopped (`claude stop`), so a round never holds a process.
//      Not stopped when real work began in it meanwhile: a prompt that is not a round's, a wake of Deskbar's own, or a
//      message that arrived in its inbox during the round (a comment then reaches it through CommentWaker's retry).
//   4. A REPLY THAT NEVER COMES within KeepWarm.ReplyWithin ends the round the same way, traced. A session reached through
//      its inbox goes on retrying the call after that, and is stopped once its cache has expired (StopWhenCold).
//
// A ROUND NEVER COMPACTS. Both roads above bypass the compacting wakes on purpose: the inbox road writes to the inbox
// itself (CommentInbox.Deliver), not through CommentWaker, whose compactFirst seam would turn it into a stop, a compaction
// and a resume; the resume road runs its own plain `claude --bg --resume`, not Wake or WakeWith. A round only goes to a
// session judged warm anyway (KeepWarm.Judge), for which ResumeCompaction would say Leave or WatchWarm, never Compact.
//
// WHILE A ROUND IS UNDER WAY (KeepWarmView) the list every rule reads leaves a resumed session out (it was not running
// before the round and is not after it), and shows a session reached through its inbox idle, as it was: so the round
// holds no slot of the cap, keeps no task busy for the stalled rules, sets no question aside and is never adopted. The
// keeper's queue does not issue a resume of that session meanwhile (Issue).
public sealed partial class ClaudeSessions
{
    readonly KeepWarmDesk? keepWarm;
    readonly CommentInbox? inbox;

    // --- keep-warm state, touched only on `scheduler` ---

    // Every round made (pruned to a day past the five-hour window), its estimate replaced by the measurement once read.
    ImmutableList<KeepWarmRound> keptRounds = ImmutableList<KeepWarmRound>.Empty;

    // What each session's last round wrote, as measured (a copy gets its original's), for the next round's estimate.
    ImmutableDictionary<string, long> keepWarmMeasured = ImmutableDictionary<string, long>.Empty;

    // Sessions whose last round missed the cache, and when: left cold until a real turn began after that.
    ImmutableDictionary<string, DateTimeOffset> keepWarmMissed = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // Since when Deskbar has held work for each session (a queued resume, a wake the cap held, a message in its inbox
    // while it does not run), kept while it stays held, so a held session's rounds are counted from the start of its hold.
    ImmutableDictionary<string, DateTimeOffset> heldSince = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // The wrap_up wakes the cap held back at the last poll (WakeNoteStops).
    ImmutableHashSet<string> wakesHeld = ImmutableHashSet<string>.Empty;

    // The last scan's kept plans, and each session's last verdict (traced when it changes).
    IReadOnlyList<KeepWarmPlan> keepWarmPlans = [];
    ImmutableDictionary<string, string> keepWarmVerdicts = ImmutableDictionary<string, string>.Empty;

    // Rounds not made for a plan (its session listed the wrong way, or its resume failed), by session and the plan's due
    // moment, so one plan is tried once; the next call of the session makes a new plan.
    ImmutableHashSet<(string SessionId, DateTimeOffset NextAt)> keepWarmSkipped = ImmutableHashSet<(string, DateTimeOffset)>.Empty;

    bool keepWarmScanning;
    DateTimeOffset lastKeepWarmScan = DateTimeOffset.MinValue;

    // A round being prepared (its fresh list read, or its resume running) before or while the desk holds it.
    bool keepWarmStarting;

    // Whether the round's session had a message waiting in its inbox when the round went: one that arrived during it is
    // real work, and the session is then left running for it (see the header, step 3).
    bool keepWarmInboxHad;

    // The round being finished (by its issue moment), so its stop is sent once (FinishRound).
    DateTimeOffset? keepWarmFinishing;

    // The round whose reply is being looked for (by its issue moment), so a second Stop hook does not look again and
    // measure it twice (KeepWarmReplied; the look lasts up to KeepWarm.ReplyLineWithin).
    DateTimeOffset? keepWarmReading;

    // A session in a round now (the desk's call, by its id or its copy's).
    bool InKeepWarm(string sessionId) =>
        keepWarm?.InFlight.Map(call => call.Names(sessionId)).GetValueOrDefault(false) ?? false;

    // The list as the rules read it while a round is under way (see the header).
    IReadOnlyList<ClaudeAgent> KeepWarmView(IReadOnlyList<ClaudeAgent> listed) =>
        keepWarm?.InFlight is { HasValue: true } call
            ? call.Value.Resumed
                ? listed.Where(agent => !call.Value.Names(agent.SessionId)).ToList()
                : listed.Select(agent => call.Value.Names(agent.SessionId) ? agent with { Busy = false } : agent).ToList()
            : listed;

    // Every good poll (Heard).
    void KeepWarmTick(DateTimeOffset now)
    {
        if (keepWarm is not { } desk) return;
        // A round past its reply's time is ended (step 4), whatever the setting says now.
        desk.InFlight.Where(call => now - call.IssuedAt >= KeepWarm.ReplyWithin && keepWarmFinishing != call.IssuedAt).Tap(call =>
        {
            trace?.Invoke($"claude sessions: keep-warm of {call.SessionId} (task {call.TaskId}) got no reply within {KeepWarm.ReplyWithin.TotalMinutes:0} minutes");
            FinishRound(call, call.Copy.GetValueOrDefault(call.SessionId));
        });
        if (!manager.State.ClaudeKeepWarmInEffect)
        {
            keepWarmPlans = [];
            desk.Status = KeepWarmStatus.Empty;
            return;
        }
        // Rounds are kept as long as an ask can be (KeepWarmSaved.KeptFor), since its cost limit counts them all.
        keptRounds = keptRounds.RemoveAll(r => now - r.At > KeepWarmSaved.KeptFor);
        ScanKeepWarmIfDue(now);
        // No round while the Claude login is dead (task f106a9d2): every call would only fail.
        if (!LoginDead) StartDueRound(now);
        SaveKeepWarm();
    }

    // Step 1 (see the header).
    void ScanKeepWarmIfDue(DateTimeOffset now)
    {
        if (keepWarmScanning || now - lastKeepWarmScan < KeepWarm.ScanEvery) return;
        keepWarmScanning = true;
        lastKeepWarmScan = now;
        var listedIds = lastLive.Select(agent => agent.SessionId).ToHashSet();
        // Held now: a queued resume, a wake the cap held back, a message in the inbox of a session that does not run, a
        // session stopped at the reserve or paused for the machine, or a message of Deskbar's waiting for a slot.
        // Each keeps the moment it was first seen held, so its rounds count from the start of the hold.
        var latest = tasks.Board.Tasks.Where(t => t.IsOpen && t.IsClaudes).Select(t => SessionToStop(t, lastLive)).Where(s => s.HasValue).Select(s => s.Value.Id);
        // Task 543e147b: a session stopped at the usage reserve waits for its carry-on, so it is held work too.
        // Task 7338026e: so does a task with one of Deskbar's own messages held in CommentWaker for a slot under the pace
        // (TaskService.WaitsForSlot; CommentWaker leaves a task Petre held by hand out of that set, apart from a message it
        // was already releasing when he held it). Measured on
        // 2026-12-10: iam.ge task f7aedb74 had a watch nudge held for a slot from 02:00 (the week at 97%, the cap at 0) and
        // was kept warm only through its low-memory line (BusyPause.Marked, in ReserveStoppedSessions). That line lapses
        // MemoryReap.MaxWait (4 h) after the stop; it went at 06:10, the session left the candidates without a trace line,
        // its cache went cold at about 07:05, and the user's Reevaluate at 09:51 met a 301K context that had to be
        // compacted first. The held nudge was the work the session waited for the whole time.
        var slotted = tasks.Board.Tasks.Where(t => t.IsOpen && t.IsClaudes && tasks.WaitsForSlot(t.Id))
            .Select(t => SessionToStop(t, lastLive)).Where(s => s.HasValue).Select(s => s.Value.Id);
        var held = queue.Select(r => r.Session.Id).Concat(wakesHeld)
            .Concat(latest.Where(id => !listedIds.Contains(id) && (inbox?.Waiting(id) ?? false)))
            .Concat(ReserveStoppedSessions())
            .Concat(slotted)
            .ToHashSet();
        heldSince = held.ToImmutableDictionary(id => id, id => heldSince.TryGetValue(id, out var since) ? since : now);
        // With the list, so the session kept warm is the one the reserve stop and the hold act on (task 7b445bda).
        // Nor one whose session waits on a question at its start (Unbegun, Deskbar-reports #32): a round would resume it into
        // the same question.
        // A hosted session counts too when its server can take a round and sent its facts (part B, ClaudeSessions.Hosted.cs).
        var candidates = KeepWarm.Candidates(tasks.Board, heldSince, lastLive, Unbegun, now, HostedWarmable);
        JudgeOffThread(candidates)
            .TakeUntil(stopping)
            .Subscribe(
                verdicts =>
                {
                    keepWarmScanning = false;
                    Judged(verdicts);
                },
                error =>
                {
                    keepWarmScanning = false;
                    trace?.Invoke($"claude sessions: keep-warm scan threw: {error.Message}");
                });
    }

    // Each candidate judged from its own transcript tail (KeepWarm.JudgeTail, which also refuses a tail that held work
    // depends on), the tails read and parsed off the UI thread. What the rule needs from this class's state is taken here,
    // on `scheduler`, before the work leaves it; the answer comes back on `scheduler`.
    IObservable<IReadOnlyList<(KeepWarmCandidate Candidate, Result<KeepWarmPlan> Verdict)>> JudgeOffThread(IReadOnlyList<KeepWarmCandidate> candidates)
    {
        var now = scheduler.Now;
        var stoppedTurns = StoppedTurns();
        // Taken here, on `scheduler`, for the tails judged off it (task f6fc30fc: a call before an account switch is cold).
        var cacheSince = CacheSince;
        var inputs = candidates.Select(c => (Candidate: c,
                Measured: keepWarmMeasured.TryGetValue(c.Session.Id, out var measured) ? measured : Maybe<long>.None,
                Spent: KeepWarm.SpentOn(keptRounds, c), Missed: Missed(c.Session.Id)))
            .ToList();
        // A hosted candidate is judged here, from its server's facts (no transcript of it is on this PC); the rest off the
        // UI thread from their tails, as before.
        var hosted = inputs.Where(input => input.Candidate.Session.Hosted)
            .ToDictionary(input => input.Candidate.Session.Id, input => JudgeHosted(input.Candidate, input.Measured, input.Spent, input.Missed, now));
        return OffThread(() => Task.FromResult<IReadOnlyList<(KeepWarmCandidate, Result<KeepWarmPlan>)>>(inputs
            .Select(input => (input.Candidate, hosted.TryGetValue(input.Candidate.Session.Id, out var judged) ? judged : KeepWarm.JudgeTail(input.Candidate,
                TranscriptOf(input.Candidate.Session).Map(path => KeepWarmTail(path, stoppedTurns, now)).GetValueOrDefault(Array.Empty<string>()),
                stoppedTurns, input.Measured, input.Spent, input.Missed, now, cacheSince: cacheSince)))
            .ToList()));
    }

    // The transcript's tail, or as far back as its last turn_duration when the tail holds none (Deskbar-reports #209). A turn
    // Deskbar stopped writes no such line, and of 595 finished turns that launched subagents about 5% had a launch more than
    // the tail's 256 KB back, so the tail alone would let a round start those again. A tail that already refuses the round
    // is enough, so a session in the middle of a long turn costs no more than before. Off the UI thread.
    static IReadOnlyList<string> KeepWarmTail(string path, IReadOnlyCollection<string> stoppedTurns, DateTimeOffset now) =>
        ReadTail(path) is var tail && (ClaudeTranscript.HasSubagentCount(tail) || KeepWarm.Blocked(tail, stoppedTurns, now).HasValue)
            ? tail
            : ReadBack(path, ClaudeTranscript.HasSubagentCount);

    // The scan's verdicts: kept plans for the rounds, the status for the pipe, a trace line per verdict that changed.
    void Judged(IReadOnlyList<(KeepWarmCandidate Candidate, Result<KeepWarmPlan> Verdict)> verdicts)
    {
        keepWarmPlans = verdicts.Where(v => v.Verdict.IsSuccess).Select(v => v.Verdict.Value).ToList();
        // KeepWarm.Candidates gives one candidate per session; the first wins should that ever change, never a throw.
        var said = verdicts.DistinctBy(v => v.Candidate.Session.Id)
            .ToImmutableDictionary(v => v.Candidate.Session.Id, v => v.Verdict.IsSuccess ? "kept warm" : v.Verdict.Error);
        said.Where(pair => !keepWarmVerdicts.TryGetValue(pair.Key, out var before) || before != pair.Value).ToList()
            .ForEach(pair => trace?.Invoke($"claude sessions: keep-warm of {pair.Key}: {pair.Value}"));
        keepWarmVerdicts = said;
        var now = scheduler.Now;
        var windowStart = KeepWarm.WindowStart(manager.State.Usage, now);
        keepWarm!.Status = new KeepWarmStatus(
            keepWarmPlans.Select(plan => new KeepWarmStatus.Kept(plan.Candidate.TaskId, plan.Candidate.Title, plan.Candidate.Session.Id, plan.Context,
                plan.NextAt, keptRounds.Count(r => r.TaskId == plan.Candidate.TaskId && r.At >= plan.Candidate.Since), plan.SpentPoints,
                plan.Candidate.Asked ? "asks the user" : "work held behind the cap")).ToList(),
            KeepWarm.Spent(keptRounds, windowStart), windowStart);
    }

    // A miss stands until a real turn began in the session after it (a round's prompt records no turn, RemoteControl.KeptWarm).
    bool Missed(string sessionId) =>
        keepWarmMissed.TryGetValue(sessionId, out var at) && !(tasks.TurnsStarted.TryGetValue(sessionId, out var turn) && turn > at);

    // Step 2 (see the header): the next due round, if none is under way.
    void StartDueRound(DateTimeOffset now)
    {
        if (keepWarm is not { } desk || desk.InFlight.HasValue || keepWarmStarting) return;
        var spent = KeepWarm.Spent(keptRounds, KeepWarm.WindowStart(manager.State.Usage, now));
        var due = KeepWarm.ByReload(keepWarmPlans.Where(plan => plan.Due(now)
                // Not again for the same last call: the round made since is its session's newest call, and the next scan
                // plans from it.
                && !keptRounds.Any(r => r.TaskId == plan.Candidate.TaskId && r.At >= plan.NextAt - KeepWarm.RoundAfter)
                && !keepWarmSkipped.Contains((plan.Candidate.Session.Id, plan.NextAt))
                // Deskbar's own wake of it under way, or a moment ago: it runs, and the next call is a real one.
                && !Waking(plan.Candidate.Session.Id) && !AnsweredWithinGrace(plan.Candidate.Session.Id)));
        if (due.Count == 0) return;
        // The biggest reload first; a smaller round may still fit what the budget has left. A refusal of the window itself
        // (limited, or full) refuses every round, and is traced once per change. From 97% on a first round waits while a
        // session's later round still goes (KeepWarmPlan.Later), so TryFirst may skip past the biggest reload to another.
        var allowed = due.Select(plan => (Plan: plan, May: KeepWarm.MayCall(manager.State.Usage, spent, plan.RoundPoints, now, plan.Later))).ToList();
        if (allowed.TryFirst(a => a.May.IsSuccess) is { HasValue: true } next) StartRound(next.Value.Plan);
        else Hold("keepwarm:budget", $"claude sessions: {due.Count} keep-warm rounds wait: {allowed[0].May.Error}");
    }

    void StartRound(KeepWarmPlan plan)
    {
        // A session on the paired server: the round goes there (part B, ClaudeSessions.Hosted.cs).
        if (plan.Candidate.Session.Hosted)
        {
            HostedRound(plan);
            return;
        }
        keepWarmStarting = true;
        var session = plan.Candidate.Session;
        OffThread(() => cli.Run(AgentsArguments, null, ReadTimeout))
            .Select(read => read.Bind(ClaudeAgents.Parse))
            .Catch((Exception e) => Observable.Return(Result.Failure<IReadOnlyList<ClaudeAgent>>(e.Message)))
            .TakeUntil(stopping)
            .SelectMany(fresh => fresh.IsFailure
                ? Observable.Return((Fresh: fresh, Verdict: Result.Failure<KeepWarmPlan>($"the list could not be read: {fresh.Error}")))
                // THE CANDIDATE AGAIN, RIGHT BEFORE THE CALL (review of the branch): the plan is up to a scan old, and in
                // that time the question may have been answered, the task finished or closed, the ask lapsed or the turn
                // cut off. So the board is asked again for this very task and session, and its tail judged afresh.
                // A session waiting on a question at its start (Unbegun, Deskbar-reports #32) is no candidate either.
                : KeepWarm.Candidates(tasks.Board, heldSince, lastLive, Unbegun, scheduler.Now)
                    .TryFirst(c => c.Session.Id == session.Id && c.TaskId == plan.Candidate.TaskId)
                    .Match(
                        candidate => JudgeOffThread([candidate]).Select(verdicts => (Fresh: fresh, verdicts[0].Verdict)),
                        () => Observable.Return((Fresh: fresh, Verdict: Result.Failure<KeepWarmPlan>("it is no longer a candidate")))))
            .TakeUntil(stopping)
            .Subscribe(
                checkedAgain =>
                {
                    keepWarmStarting = false;
                    // A WAKE THAT CAME WHILE THE LIST WAS READ (review of task 81f679fe): StartDueRound checked these when it
                    // picked the round, but EndRoundFor only knows a round once Begin has run, so a click on Open Claude or a
                    // comment in the seconds since went ahead unguarded. The session's next call is then a real one anyway,
                    // and a Restart's stop would kill the turn the comment started.
                    var road = checkedAgain.Verdict
                        .Ensure(_ => !Waking(session.Id) && !AnsweredWithinGrace(session.Id) && !TakingMessage(session.Id),
                            "a wake of its own came while the round was prepared")
                        .Bind(_ => KeepWarm.RoadOf(
                            checkedAgain.Fresh.Value.TryFirst(agent => agent.SessionId == session.Id),
                            () => inbox is { } box && !box.Lapsed(session.Id) && !EndedOnApiError(session),
                            () => !(inbox?.Waiting(session.Id) ?? false)))
                        // A RESTART NEVER STOPS A SESSION WITH A WINDOW ON IT (review of task 81f679fe): `claude stop` closes a
                        // Deskbar window attached to it (Open Claude's `claude attach`), and nothing would reopen it. The
                        // reserve stop and the machine-busy pause skip such a session for the same reason (WindowOpenOn).
                        .Ensure(chosen => chosen != KeepWarmRoad.Restart || !WindowOpenOn(plan.Candidate.TaskId),
                            "it needs a stop first (no live waiter, or listed without a process), and a window is open on it, which a stop would close");
                    if (road.IsFailure)
                    {
                        keepWarmSkipped = keepWarmSkipped.Add((session.Id, plan.NextAt));
                        trace?.Invoke($"claude sessions: keep-warm of {session.Id} not sent: {road.Error}");
                        return;
                    }
                    if (road.Value == KeepWarmRoad.Inbox) ThroughInbox(checkedAgain.Verdict.Value);
                    else Resume(checkedAgain.Verdict.Value, stopFirst: road.Value == KeepWarmRoad.Restart);
                },
                error =>
                {
                    keepWarmStarting = false;
                    trace?.Invoke($"claude sessions: keep-warm of {session.Id} threw: {error.Message}");
                });
    }

    // A listed idle background session with a live waiter and an empty inbox (KeepWarm.RoadOf): reached through its inbox.
    void ThroughInbox(KeepWarmPlan plan)
    {
        var session = plan.Candidate.Session;
        var box = inbox!;
        var call = new KeepWarmDesk.Call(plan.Candidate.TaskId, session.Id, session.Folder, Resumed: false, scheduler.Now);
        keepWarm!.Begin(call);
        keepWarmInboxHad = false;
        box.Deliver(session.Id, plan.Candidate.Message).Match(
            () => Issued(plan, call, "through its waiter"),
            error =>
            {
                keepWarm!.End();
                keepWarmSkipped = keepWarmSkipped.Add((session.Id, plan.NextAt));
                trace?.Invoke($"claude sessions: keep-warm of {session.Id} not sent: {error}");
            });
    }

    // A session that does not run: resumed with the message, plain (see the header). With `stopFirst` (KeepWarmRoad.Restart)
    // the session runs idle with no live waiter, or Claude Code still lists it with no process (task 81fda3d1), and it is
    // stopped first: a resume of a running session starts a copy, and the stop takes a process-less row off the list.
    void Resume(KeepWarmPlan plan, bool stopFirst)
    {
        var session = plan.Candidate.Session;
        var call = new KeepWarmDesk.Call(plan.Candidate.TaskId, session.Id, session.Folder, Resumed: true, scheduler.Now);
        // Starting until the resume has answered: a wake that ends the round waits for that first (EndRoundFor). The stop
        // of a restart sits inside that window too, so a comment arriving during the stop never resumes beside the round.
        keepWarmStarting = true;
        keepWarm!.Begin(call);
        keepWarmInboxHad = inbox?.Waiting(session.Id) ?? false;
        // As before every resume: a waiter orphaned by the session's ended process must not claim its inbox (task daeaa26c).
        retireWaiter(session.Id);
        Issued(plan, call, stopFirst ? "by a stop and a resume, it had no live waiter or no process" : "by a resume");
        var message = plan.Candidate.Message;
        OffThread(async () =>
            {
                // A stop that fails is no resume either: the session still runs, and a resume would start a copy beside it.
                // A stop that worked waits before the resume, or the resume forks a copy (StopBeforeResume, task 07603ada).
                if (stopFirst && await StopBeforeResume(JobShortOf(session.Id)) is { IsFailure: true } stop)
                    return Result.Failure<string>($"its stop failed: {stop.Error}");
                return await RunResume(["--bg", "--resume", session.Id, message], session);
            })
            .Catch((Exception e) => Observable.Return(Result.Failure<string>(e.Message)))
            .TakeUntil(stopping)
            .Subscribe(resumed =>
            {
                keepWarmStarting = false;
                if (resumed.IsFailure)
                {
                    // Nothing ran, so nothing was spent: the round's estimate comes off the budget again.
                    keptRounds = keptRounds.RemoveAll(r => r.TaskId == call.TaskId && r.At == call.IssuedAt);
                    keepWarmSkipped = keepWarmSkipped.Add((session.Id, plan.NextAt));
                    keepWarm!.End();
                    trace?.Invoke($"claude sessions: keep-warm resume of {session.Id} failed: {resumed.Error}");
                    return;
                }
                // A copy under a new id: the task follows it (NoteCopy), and the desk knows the copy's hooks. No wake goes in
                // the wake ledger for it: a round is not a wake (it takes no slot), and WakeReason has no kind for it.
                NoteCopy(call.TaskId, session, resumed, Maybe<(DateTimeOffset At, WakeReason Reason)>.None);
                ClaudeAgents.ShortIdFromStart(resumed.Value)
                    .Where(printed => IsCopy(session.Id, printed))
                    .Tap(keepWarm!.LearnCopy);
            });
    }

    // The round went: counted against the budget at its estimate until its reply is read.
    void Issued(KeepWarmPlan plan, KeepWarmDesk.Call call, string how)
    {
        keptRounds = keptRounds.Add(new KeepWarmRound(call.TaskId, call.SessionId, call.IssuedAt, plan.RoundPoints));
        trace?.Invoke($"claude sessions: keep-warm of {call.SessionId} (task {call.TaskId}, {plan.Context} tokens) sent {how}");
        // The usage log (task 3206e543): the ping, at its estimate; its cost follows once its reply is read (Measured).
        Log(UsageEventKind.KeepWarm, Maybe.From(call.TaskId), UsageEvents.KeepWarmSent(TitleOf(call.TaskId), plan.RoundPoints));
        // At once, so a restart in the middle of this round knows to stop its session (RestoreKeepWarm).
        SaveKeepWarm();
    }

    // Step 3 (see the header): the round's Stop hook came, under `sessionId` (the session, or its copy).
    void KeepWarmReplied(string sessionId)
    {
        if (keepWarm?.InFlight is not { HasValue: true } inFlight || !inFlight.Value.Names(sessionId)) return;
        var call = inFlight.Value;
        // Once per round: a second Stop while the first one's reads still look for the reply finds them looking already.
        if (keepWarmReading == call.IssuedAt) return;
        keepWarmReading = call.IssuedAt;
        // A hosted round's reply is read on the server, which ends the round and answers with it (EndHostedRound).
        if (IsHostedRound(call))
        {
            FinishRound(call, sessionId);
            return;
        }
        var replier = new TaskSession(sessionId, call.Folder, call.IssuedAt, Maybe<DateTimeOffset>.None);
        // A round through the waiter ends at its Stop, not when its reply is read: the look below lasts up to
        // KeepWarm.ReplyLineWithin, and while the round is in flight the list shows the session idle and the desk claims its
        // hooks, though a comment the waiter hands over meanwhile is real work (review of the branch). Measured does not need
        // the round in flight. A resumed round still waits for the read: its stop could end the process before the process
        // has written the reply's buffered line.
        if (!call.Resumed) FinishRound(call, sessionId);
        // Read on `background` more than once: the Stop hook comes before the reply's line is in the file (KeepWarm.ReplyOf).
        KeepWarm.ReplyOf(() => TranscriptOf(replier).Map(ReadTail).Bind(lines => ResumeCompaction.FirstCallAfter(lines, call.IssuedAt)), background)
            .ObserveOn(scheduler)
            .Catch((Exception e) => Observable.Return(Maybe<UsageCall>.None))
            .TakeUntil(stopping)
            .Subscribe(reply =>
            {
                Measured(call, sessionId, reply);
                if (call.Resumed) FinishRound(call, sessionId);
            });
    }

    // The round's one trace line, its measurement, and a miss (see the header).
    void Measured(KeepWarmDesk.Call call, string replier, Maybe<UsageCall> reply)
    {
        var ids = new[] { call.SessionId, replier }.Distinct().ToList();
        if (reply.HasNoValue)
        {
            trace?.Invoke($"claude sessions: keep-warm of {call.SessionId} replied, but its reply's call was not found in {replier}'s transcript");
            ids.ForEach(id => keepWarmMeasured = keepWarmMeasured.SetItem(id, keepWarmMeasured.TryGetValue(id, out var known) ? known : KeepWarm.LaterRound));
            return;
        }
        var used = reply.Value;
        var missed = KeepWarm.Missed(used);
        trace?.Invoke($"claude sessions: keep-warm of {call.SessionId}{(replier == call.SessionId ? "" : $" (copy {replier})")} task {call.TaskId}: "
            + $"read {used.Read}, wrote {used.Written} of {used.Prompt} tokens{(missed ? ", a MISS: left cold until its next real turn" : "")}");
        ids.ForEach(id => keepWarmMeasured = keepWarmMeasured.SetItem(id, used.Written));
        // Dated at the round's issue, not now: the reply is read up to KeepWarm.ReplyLineWithin after its Stop, and a real
        // turn the waiter began in that time rewarmed the cache, so it must count as after the miss (Missed). A round's own
        // prompt records no turn, so the issue moment is early enough.
        if (missed) ids.ForEach(id => keepWarmMissed = keepWarmMissed.SetItem(id, call.IssuedAt));
        Log(UsageEventKind.KeepWarm, Maybe.From(call.TaskId),
            UsageEvents.KeepWarmCost(TitleOf(call.TaskId), used.Read, used.Written, used.Prompt, KeepWarm.Points(used.Written), missed));
        keptRounds = keptRounds.Select(r => r.TaskId == call.TaskId && r.At == call.IssuedAt ? r with { Points = KeepWarm.Points(used.Written) } : r)
            .ToImmutableList();
    }

    // The round ends: a resumed session is stopped, unless real work began in it meanwhile (see the header).
    void FinishRound(KeepWarmDesk.Call call, string replier)
    {
        // Once per round: a reply that comes while the timeout's stop runs, or a second Stop, finds it finishing already.
        if (keepWarmFinishing == call.IssuedAt) return;
        keepWarmFinishing = call.IssuedAt;
        // A hosted round (part B): the server takes back, measures and stops; this PC measures from its answer.
        if (IsHostedRound(call))
        {
            EndHostedRound(call, replier);
            return;
        }
        if (!call.Resumed)
        {
            // A round that timed out with its message still unread takes it back (review of the branch), so it never rides
            // the session's next wake with real work. After a reply the inbox is empty and this does nothing.
            if (inbox?.TakeKeepWarm(call.SessionId) == true)
                trace?.Invoke($"claude sessions: keep-warm message to {call.SessionId} taken back unread");
            keepWarm?.End();
            // Timed out (step 4), not replied: the waiter may have handed the message over, and the turn still retries. Not
            // while a Deskbar window is open on the session, which a stop would close (as for a Restart, StartRound).
            if (scheduler.Now - call.IssuedAt >= KeepWarm.ReplyWithin)
                StopWhenCold(call.SessionId, () => TranscriptOf(new TaskSession(call.SessionId, call.Folder, call.IssuedAt, Maybe<DateTimeOffset>.None)),
                    () => WindowOpenOn(call.TaskId) || (inbox?.Waiting(call.SessionId) ?? false));
            return;
        }
        var realTurn = tasks.TurnsStarted.TryGetValue(replier, out var turn) && turn > call.IssuedAt;
        var arrived = !keepWarmInboxHad && (inbox?.Waiting(replier) ?? false);
        if (realTurn || arrived || Waking(call.SessionId) || Waking(replier) || AnsweredWithinGrace(call.SessionId) || AnsweredWithinGrace(replier))
        {
            trace?.Invoke($"claude sessions: keep-warm of {call.SessionId} left {replier} running, real work reached it during the round");
            keepWarm?.End();
            return;
        }
        // A session's short id is the first eight characters of its id, also after a resume (measured), but not after a /clear.
        OffThread(() => cli.Run(["stop", JobShortOf(replier)], null, LaunchTimeout))
            .Catch((Exception e) => Observable.Return(Result.Failure<string>(e.Message)))
            .TakeUntil(stopping)
            .Subscribe(stopped =>
            {
                stopped.TapError(e => trace?.Invoke($"claude sessions: keep-warm stop of {replier} failed: {e}"));
                // Ended only now, so the list leaves the session out until it has really gone (KeepWarmView).
                if (keepWarm?.InFlight.Map(c => c.IssuedAt == call.IssuedAt).GetValueOrDefault(false) ?? false) keepWarm!.End();
            });
    }

    // A ROUND LEFT RETRYING IS STOPPED WHEN ITS CACHE EXPIRES (Deskbar task d58aa7c7; the why and the measurements at
    // KeepWarm.UnansweredUntil). The transcript is read now, for when that is, and again then: a retry that got through
    // meanwhile, or any real work, leaves the session alone, and so does `spare` (words waiting in its inbox, which the
    // turn's end hands over). Nothing resumes the session after the stop until real work comes: a round never reads as a
    // turn cut off (ClaudeTranscript.LastEntry). A background command of the session's own is not lost to the stop, since
    // a session that runs one is listed busy and got no round (KeepWarm.RoadOf).
    // Used for this PC's own rounds (FinishRound) and for the ones it carries out for the paired client, on the server
    // where the session runs (HostedSessionActs.KeepWarmEnd). Called on `scheduler`.
    void StopWhenCold(string sessionId, Func<Maybe<string>> transcript, Func<bool> spare)
    {
        // With the session's short id, whose lookup reads files too (JobShortOf).
        var read = OffThread(() => Task.FromResult((Until: transcript().Bind(path => KeepWarm.UnansweredUntil(ReadBack(path))), Short: JobShortOf(sessionId))));
        read.Where(first => first.Until.HasValue)
            .SelectMany(first => Observable.Timer(first.Until.Value, scheduler))
            .SelectMany(_ => read)
            .Where(then => then.Until.HasValue && then.Until.Value <= scheduler.Now && !spare())
            .Do(_ => trace?.Invoke($"claude sessions: keep-warm of {sessionId} still has no answer and its cache has expired; it is stopped"))
            .SelectMany(then => StopNow(then.Short))
            .TakeUntil(stopping)
            .Subscribe(
                stopped => stopped.TapError(e => trace?.Invoke($"claude sessions: keep-warm stop of {sessionId} failed: {e}")),
                error => trace?.Invoke($"claude sessions: keep-warm stop of {sessionId} threw: {error.Message}"));
    }

    // --- across a restart (review of the branch; KeepWarmSaved in Core has the reasons) ------------------------------

    readonly string? keepWarmFile;
    string keepWarmSavedJson = "";

    // At construction, on the UI thread: the rounds, measurements and misses come back, so the five-hour budget and each
    // session's cost limit do not begin afresh, and a session that was resumed for a round still under way when Deskbar
    // went down is stopped. Its hooks are the round's until then (MarkTurn), so its Stop is not heard as a real turn.
    void RestoreKeepWarm()
    {
        if (keepWarmFile is null || keepWarm is not { } desk) return;
        var saved = KeepWarmSaved.Read(keepWarmFile);
        keptRounds = saved.Rounds.ToImmutableList();
        keepWarmMeasured = saved.Measured.ToImmutableDictionary();
        keepWarmMissed = saved.Missed.ToImmutableDictionary();
        if (saved.InFlight is not { } round) return;
        var ids = new[] { round.SessionId }.Concat(round.Copy is { } copy ? [copy] : []).ToList();
        ids.ForEach(id => desk.MarkTurn(id, resumed: true));
        trace?.Invoke($"claude sessions: keep-warm of {round.SessionId} was under way when Deskbar stopped; it is stopped now");
        OffThread(() => Task.WhenAll(ids.Select(id => cli.Run(["stop", JobShortOf(id)], null, LaunchTimeout))))
            .TakeUntil(stopping)
            .Subscribe(_ => { }, error => trace?.Invoke($"claude sessions: keep-warm stop after a restart threw: {error.Message}"));
    }

    // Kept in the file whenever it changed: after each round goes, and on every poll (which catches every other change
    // within one poll). A write that fails is traced; keep-warm then only loses a little accuracy at the next restart.
    void SaveKeepWarm()
    {
        if (keepWarmFile is null || keepWarm is not { } desk) return;
        var now = scheduler.Now;
        var saved = new KeepWarmSaved(keptRounds, keepWarmMeasured, keepWarmMissed,
            desk.InFlight is { HasValue: true, Value: { Resumed: true } call }
                ? new KeepWarmSaved.Round(call.TaskId, call.SessionId, call.Copy.HasValue ? call.Copy.Value : null, call.Folder, call.IssuedAt)
                : null);
        var json = saved.ToJson(now);
        if (json == keepWarmSavedJson) return;
        saved.Write(keepWarmFile, now)
            .Tap(() => keepWarmSavedJson = json)
            .TapError(error => trace?.Invoke($"claude sessions: {error}"));
    }

    // --- a wake that comes during a round (review of the branch) --------------------------------------------------

    /// <summary>How long a wake waits for an inbox round's turn to end, or for a resumed round's resume to answer.</summary>
    static readonly TimeSpan RoundEndsWithin = TimeSpan.FromSeconds(60);

    // A COMMENT, A CLICK OR A STOP DURING A ROUND ends the round first (ResumeNow, ResumeWith, StopNow, StopTurn), then
    // goes on as usual. Without it, a resumed round's process, hidden from the list (KeepWarmView), would get a second
    // resume beside it and start a copy. `id` is the session's full id or its short id. Answers once, on `scheduler`:
    //   * no round on it: at once;
    //   * a resumed round: once its resume has answered (bounded), every process it may run is stopped (`claude stop`
    //     returns once the process is gone, measured), and the round ends. FinishRound then does nothing for it, so no
    //     stop of its own lands on the wake that follows;
    //   * an inbox round: its message taken back if still unread, and the round ends; if the waiter already handed it over,
    //     the round's turn is let finish (its reply ends it, FinishRound), bounded, since the session runs anyway.
    IObservable<System.Reactive.Unit> EndRoundFor(string id)
    {
        if (keepWarm?.InFlight is not { HasValue: true } inFlight || !RoundNames(inFlight.Value, id))
            return Observable.Return(System.Reactive.Unit.Default);
        var call = inFlight.Value;
        var desk = keepWarm;
        bool Over() => desk.InFlight.Map(c => c.IssuedAt != call.IssuedAt).GetValueOrDefault(true);
        trace?.Invoke($"claude sessions: keep-warm of {call.SessionId} ends early, a wake of its own comes");
        if (!call.Resumed)
        {
            if (inbox?.TakeKeepWarm(call.SessionId) == true || Over())
            {
                if (!Over()) desk.End();
                return Observable.Return(System.Reactive.Unit.Default);
            }
            return Until(Over, RoundEndsWithin).Do(_ => { if (!Over()) desk.End(); });
        }
        keepWarmFinishing = call.IssuedAt;
        return Until(() => !keepWarmStarting, RoundEndsWithin)
            .SelectMany(_ =>
            {
                // Read now: the resume's answer may have named its copy meanwhile (LearnCopy).
                var running = desk.InFlight.Where(c => c.IssuedAt == call.IssuedAt).GetValueOrDefault(call);
                var ids = new[] { running.SessionId }.Concat(running.Copy.ToList()).DistinctBy(Some).ToList();
                // Every caller goes on to resume or stop the session (a click's or a comment's resume within a second), so
                // the stop waits until a resume no longer forks a copy (StopBeforeResume, task 07603ada); the stops run
                // side by side, so it is one wait.
                return OffThread(() => Task.WhenAll(ids.Select(id => StopBeforeResume(JobShortOf(id)))))
                    .Catch((Exception e) => Observable.Return(Array.Empty<Result<string>>()));
            })
            .Select(_ =>
            {
                if (!Over()) desk.End();
                return System.Reactive.Unit.Default;
            });
    }

    // A session's short id: the first eight characters of its id (measured), or the short id itself.
    static string Some(string id) => id[..Math.Min(8, id.Length)];

    // The short id `claude stop` takes for a session: its own, or its job's when a /clear began it there (Deskbar task
    // 5d29f42c, ClaudeJobFile.JobOf). Reads files, so off the UI thread.
    string JobShortOf(string id) =>
        Some(System.IO.File.Exists(FirstResume.JobFile(claudeHome, id)) ? id : ClaudeJobFile.JobOf(claudeHome, id).GetValueOrDefault(id));

    // Whether a round is on the session named by its full id or its short id.
    static bool RoundNames(KeepWarmDesk.Call call, string id) =>
        call.Names(id) || call.SessionId.StartsWith(id, StringComparison.OrdinalIgnoreCase)
        || call.Copy.Map(copy => copy.StartsWith(id, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(false);

    // Answers once `done` holds, looked at every second on `scheduler`, or after `within` whatever it says.
    IObservable<System.Reactive.Unit> Until(Func<bool> done, TimeSpan within) =>
        Observable.Interval(TimeSpan.FromSeconds(1), scheduler).StartWith(scheduler, -1L)
            .Where(_ => done())
            .Select(_ => System.Reactive.Unit.Default)
            .Amb(Observable.Timer(within, scheduler).Select(_ => System.Reactive.Unit.Default))
            .Take(1);
}
