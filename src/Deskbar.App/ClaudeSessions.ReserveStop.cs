using System.Collections.Immutable;
using System.IO;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE RESERVE STOP, the App's half (Deskbar task 543e147b; the rules and the reasons are in Core's ReserveStop). Once a
// poll, after the pace has been worked out:
//
//   * The candidates are the session of every open Claude task that is running (SessionToStop: the one the list shows in
//     a process, else the latest joined; task 7b445bda), as the list shows it now: background or not, busy in a turn or
//     not, whether its subagents still write after its turn ended (SubagentsWroteWithin), the task's status line, and when Petre's own action last woke it (the wake ledger), which keeps
//     it running only when that came after the window entered the reserve (reserveSince, task baf83d68). A session
//     inside a keep-warm round is left out: its turn is the round's ping (task c7626c04), and ending the round is the
//     keep-warm code's business.
//   * Stop: `claude stop`, the first half of the Stop button's road (StopForReserve says why without its bare resume). On
//     success the task carries ReserveStop.Line with the reset time and its thread says why; while it does, the keeper
//     leaves the session alone (LeftForReserve) and keep-warm counts it as held work, so its cache is kept warm within
//     keep-warm's own budget and rules. On failure the trace says so and the next poll tries again.
//   * CarryOn: a watch nudge with WakeReason.ReserveResume. It is Deskbar's own delivery, so the pace holds it in
//     CommentWaker until a slot is free (usage pacing step 3), except after an account switch (STOPPED FOR AN ACCOUNT NO
//     LONGER SIGNED IN, below). The line becomes ReserveStop.CarryOnLine.
//   * ClearLine: the line is taken back, so the session's own status line shows again.
//
// `reserveStopping` keeps a session out of the plan while its stop is in flight, and `reserveStopped` for StoppedGrace
// after it; `carriedOn` remembers when this run of Deskbar handed out each carry-on, so it is neither sent twice nor left
// waiting once the ledger shows it delivered.
public sealed partial class ClaudeSessions
{
    ImmutableHashSet<string> reserveStopping = ImmutableHashSet<string>.Empty;
    ImmutableDictionary<string, DateTimeOffset> reserveStopped = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>How long a session the reserve stopped is left out of the plan, while the list catches up with the stop.</summary>
    static readonly TimeSpan StoppedGrace = TimeSpan.FromMinutes(2);
    ImmutableDictionary<string, DateTimeOffset> carriedOn = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // When this run of Deskbar first saw the window inside the reserve, and the reset of the window it belongs to; null
    // before that and once that window has reset (see ReserveStopTick).
    (DateTimeOffset Since, DateTimeOffset Until)? reserveSince;

    // STOPPED FOR AN ACCOUNT NO LONGER SIGNED IN (Deskbar task 7e9980b9, Deskbar-reports #215). On 2026-12-30 at 01:10:12 the
    // week reserve stopped the four sessions that were running; 21 seconds later the user switched to an account at 0%.
    // Their carry-ons then went through the usage pace, which gave the empty window 2 sessions and soon 1 (an even sum
    // over five hours, at a rate it had yet to learn), so two of them waited 13 and 16 minutes behind the others. The
    // user's words: "tasks are being held after a fresh claude limit, after i changed the subscription".
    //
    // The pace decides who may START next and by design never cuts a running turn short; these turns were cut only because
    // the old account ran low. So after a switch the tasks stopped until then get their carry-ons without waiting for the
    // pace's slots (CommentWaker.SkipsPace asks CarriesPastPace). What still holds one: a pace of 0 (the new account's own
    // reserve, the usage alarm's hold, the busy machine), the user's own hold, the cold-wake line, and the setting's
    // ceiling, so a long list of stopped tasks comes back as slots under claude-max-sessions free up.
    //
    // By task id, in memory only: after a restart in between, the carry-ons go at the pace's speed as they did before.
    ImmutableHashSet<Guid> stoppedByOldAccount = ImmutableHashSet<Guid>.Empty;

    // Whether a task waits on the reserve stop's record: stopped, or told to carry on and not yet seen working.
    static bool AwaitsCarryOn(TaskItem task) =>
        ReserveStop.StoppedForLimits(task.StatusLine) || task.StatusLine.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal);

    // The account changed (AccountSwitched): every task stopped for the limits until now was stopped for the old one. One
    // whose stop is still running has no line yet; StopAndMark adds it when the stop lands.
    void NoteStoppedByOldAccount() =>
        stoppedByOldAccount = tasks.Board.Tasks.Where(task => task.IsOpen && AwaitsCarryOn(task)).Select(task => task.Id).ToImmutableHashSet();

    /// <summary>
    /// Whether the task's reserve carry-on goes without waiting for a slot under the usage pace: the limits of an account no
    /// longer signed in stopped it, and fewer sessions run than the setting allows (claude-max-sessions). The caller still
    /// asks whether the pace is 0 (StopsAutomaticWork). Called on the UI thread.
    /// </summary>
    // Only once the new account's five-hour window has been read: the switch dropped the old reading, and until the probe
    // answers nobody knows whether the new account is inside its own reserve. Nor while the pace climbs back out of a busy
    // spell: that climb is about the machine, which an account switch does nothing for.
    public bool CarriesPastPace(Guid taskId) =>
        stoppedByOldAccount.Contains(taskId)
        && manager.State.Usage?.FiveHour is not null
        && !UsagePace.ClimbsBackAfterBusy(CurrentPace())
        && Running() < manager.State.ClaudeMaxSessionsInEffect;

    void ReserveStopTick(IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset now)
    {
        var decision = CurrentPace();
        // The reserve is asked with the usage watch's hold left out (UsagePace.Reserve): a hold makes the pace's own mode
        // Held, and the stop must still fire when the window passes the line during a burst. A stop's note quotes the
        // reserve's reason, not the hold's.
        var reserve = UsagePace.Reserve(PaceInputNow());
        var inReserve = reserve.HasValue;
        var usage = manager.State.Usage;
        // WHEN THE RESERVE BEGAN (task baf83d68, Petre's "1a"): only a wake of his made after this moment keeps a session
        // running inside the reserve (Core's ReserveStop, ONLY WHAT HE WAKES INSIDE THE RESERVE). It is the first poll of
        // this run of Deskbar that found the window inside the reserve, and it stands until THAT WINDOW RESETS, not merely
        // until one poll finds it outside: the answer flickers near the line (a fresh meter reading pulls the reckoned
        // estimate back to 84.6%, or the reserve shrinks toward the reset), and forgetting it then would move it to the next poll
        // inside, so a session Petre answered inside the reserve a minute before would count as woken before it and be
        // stopped (review of the branch). The window is the week's while the week's reserve holds, else the five hours'.
        // Memory only: after a restart inside the reserve it starts again at the first poll, so a session Petre woke inside
        // the reserve just before the restart can be stopped once and is told to carry on after the reset; the other way
        // round (a session running unstopped) is the failure this exists to prevent.
        // ANOTHER WINDOW (task baf83d68, Petre switches accounts or resets the limits by hand): once the window is out of the
        // reserve and the reading names a reset that is not this moment's window's, the moment belongs to a window that is
        // gone, so it is forgotten too. Otherwise a new account reaching the reserve before the old reset would count every
        // wake since the OLD account crossed the line as made inside the reserve. Inside the reserve it stays, and so does
        // the same window flickering out of it (the review case above): only a different reset forgets it.
        if (reserveSince is { } began && (now >= began.Until || (!inReserve && !ReserveStop.StillTheWindow(began.Until, usage))))
            reserveSince = null;
        // A reset already behind (a reading from the window before, the reckoning past it) gives five hours from now, so the
        // moment is not forgotten on the very next poll.
        if (inReserve && reserveSince is null)
            reserveSince = (now, (reserve.Value.Mode == PaceMode.WeekReserve ? usage?.SevenDay?.ResetsAt : usage?.FiveHour?.ResetsAt) is { } reset
                && reset > now ? reset : now + UsageReckoning.Window);
        var ownSince = reserveSince?.Since ?? now;
        // Grouped once per tick (BySession): each candidate below reads only its own session's entries.
        var entries = BySession(WakeEntries());
        var candidates = tasks.Board.Tasks
            // Not a helper (Deskbar task 2cac9192): its starter decides when it runs, and Deskbar never writes into it.
            .Where(task => task.IsClaudes && task.IsOpen && !task.IsHelper)
            .Select(task => (Task: task, Session: SessionToStop(task, listed)))
            .Where(pair => pair.Session.HasValue && !InKeepWarm(pair.Session.Value.Id))
            .Select(pair => (pair.Task, Session: pair.Session.Value, Agent: listed.TryFirst(agent => agent.SessionId == pair.Session.Value.Id)))
            .Select(item => new ReserveCandidate(item.Task.Id, item.Session.Id,
                item.Agent.Map(agent => agent.Background).GetValueOrDefault(false),
                item.Agent.Map(agent => agent.HasProcess && !agent.TurnOver).GetValueOrDefault(false),
                item.Task.StatusLine,
                // A Deskbar terminal attached to the session (`claude attach`) is where Petre types, and a prompt typed
                // there leaves no wake in the ledger: an open window counts as his own work, now.
                WindowOpenOn(item.Task.Id) ? Maybe.From(now) : ReserveStop.ExemptWakeAt(entries[item.Session.Id], item.Session.Id, now, TurnEndedOf(item.Session.Id)),
                carriedOn.ContainsKey(item.Session.Id),
                carriedOn.TryGetValue(item.Session.Id, out var sentAt)
                    && LatestWake(entries[item.Session.Id], item.Session.Id, entry => entry.Reason == WakeReason.ReserveResume && entry.At >= sentAt).HasValue,
                // Subagents still writing after its turn ended go on spending (task 7b445bda, WORK THAT OUTLIVES THE TURN
                // in Core's ReserveStop). Only looked up for a running background session whose turn is over: in a turn it
                // is stopped anyway, and nothing else can be. And only while it is listed busy, as it is as long as a subagent
                // or a Workflow of its runs: once the last one reported and the short turn that took the report is over, the
                // session is idle while that helper's file is still fresh, and stopping it would save nothing (task b67fb992).
                SubagentsWorking: item.Agent.Map(agent => agent.HasProcess && agent.Background && agent.Busy && agent.TurnOver).GetValueOrDefault(false)
                    && SubagentsWroteWithin(item.Session, ReserveStop.SubagentsWithin, now),
                // Waits on the user or is done (task ebe5e4c6): no carry-on once the reserve is over, only the line taken back.
                Rests: ReserveStop.Rests(item.Task),
                // A priority task (Deskbar task 861bbb5a) answers to the 5% line, not the reserve (ReserveStop.Plan).
                Priority: item.Task.Priority))
            .ToList();
        // Only a running session can need a stop and only a marked task needs anything else, so most polls end here.
        reserveStopped = reserveStopped.Where(pair => now - pair.Value < StoppedGrace).ToImmutableDictionary();
        // The pace a priority task sees (Deskbar task 861bbb5a, UsagePace.PriorityTarget): its stop line is 5 points short of
        // either window's end, and a priority stop's note quotes that line rather than the ordinary reserve's.
        var priority = UsagePace.PriorityTarget(PaceInputNow());
        var inPriorityReserve = priority.Mode is PaceMode.Reserve or PaceMode.WeekReserve;
        var priorityTasks = candidates.Where(c => c.Priority).Select(c => c.TaskId).ToHashSet();
        ReserveStop.Plan(inReserve, ReserveStop.MayCarryOn(decision.Pace, decision.Left), ownSince, candidates, reserveStopping.Union(reserveStopped.Keys),
                inPriorityReserve, ReserveStop.MayCarryOn(priority.Pace, priority.Left))
            .ToList()
            .ForEach(step => TakeReserveStep(step, listed,
                priorityTasks.Contains(step.TaskId) && inPriorityReserve ? priority : reserve.GetValueOrDefault(decision), usage, now));
        // A task that works again, rests or closed no longer waits for the carry-on the old account's stop owed it.
        if (!stoppedByOldAccount.IsEmpty)
            stoppedByOldAccount = stoppedByOldAccount.Intersect(tasks.Board.Tasks.Where(task => task.IsOpen && AwaitsCarryOn(task)).Select(task => task.Id));
        // A session whose task no longer carries the carry-on line is forgotten.
        carriedOn = carriedOn
            .Where(pair => tasks.Board.Tasks.Any(task => task.IsOpen && task.StatusLine.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal)
                && SessionToStop(task, listed).Map(session => session.Id == pair.Key).GetValueOrDefault(false)))
            .ToImmutableDictionary();
    }

    // The task's session the reserve stop and the hold act on: the one running in a process, not merely the latest joined
    // (task 7b445bda; Core's ReserveStop.SessionToStop says why).
    static Maybe<TaskSession> SessionToStop(TaskItem task, IReadOnlyCollection<ClaudeAgent> listed) =>
        ReserveStop.SessionToStop(task.Sessions, listed);

    // Whether one of the session's subagents wrote to its transcript within `within` (task 7b445bda). Claude Code keeps a
    // subagent's transcript beside the session's own, in <session id>\subagents\*.jsonl, and a Workflow's agents' one folder
    // per run below that (SubagentFiles, Deskbar task b67fb992), and appends to it on each of the subagent's calls, so a
    // recent write means a subagent is spending now. A Monitor or a background shell job writes
    // nothing there, so a session only waiting on one is left alone. A file that cannot be read counts as quiet: a
    // missed stop is caught on a later poll, a wrong one would stop work for nothing.
    bool SubagentsWroteWithin(TaskSession session, TimeSpan within, DateTimeOffset now)
    {
        if (TranscriptOf(session).GetValueOrDefault() is not { } transcript) return false;
        try
        {
            return SubagentFiles.WritesOf(transcript).Any(wrote => now - wrote <= within);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // When the session's hooks last heard a Stop that ended a turn, for ReserveStop.ExemptWakeAt (task b99ae6c5): a message
    // of Deskbar's that landed in the turn running since does not take that turn away from the wake that started it. Used
    // by the reserve stop here and by the machine-busy pause (ClaudeSessions.MachineBusy.cs), which share the exemption.
    Maybe<DateTimeOffset> TurnEndedOf(string sessionId) =>
        tasks.TurnsEnded.TryGetValue(sessionId, out var ended) ? Maybe.From(ended) : Maybe<DateTimeOffset>.None;

    // Takes any sequence, so the ticks can hand it one session's entries out of BySession rather than the whole ledger.
    static Maybe<DateTimeOffset> LatestWake(IEnumerable<WakeEntry> entries, string sessionId, Func<WakeEntry, bool> which) =>
        entries.Where(entry => entry.SessionId == sessionId && which(entry))
            .Select(entry => entry.At)
            .OrderByDescending(at => at)
            .TryFirst();

    // THE WAKE LEDGER BY SESSION, for the per-candidate reads of the reserve stop and the busy pause (task 68ad3647).
    // Both ticks run on the UI thread on every session read, and each scanned the whole ledger (7,447 entries on Petre's PC
    // on 2026-12-20) two to four times per open Claude task, sorting the matches each time: dotnet-trace put the busy pause
    // at 0.52 s and the reserve stop at 0.23 s of every 60. Every one of those reads filters by session id first, so
    // grouping once per tick gives the same answers from a handful of entries each.
    static ILookup<string, WakeEntry> BySession(IReadOnlyList<WakeEntry> entries) => entries.ToLookup(entry => entry.SessionId);

    void TakeReserveStep(ReserveStep step, IReadOnlyCollection<ClaudeAgent> listed, PaceDecision decision, UsageReading? usage,
        DateTimeOffset now)
    {
        switch (step)
        {
            case ReserveStep.Stop stop:
                StopAtReserve(stop, listed, decision, usage);
                break;
            case ReserveStep.CarryOn carryOn:
                carriedOn = carriedOn.SetItem(carryOn.SessionId, now);
                // Held by Petre until the limits are back (LimitsHeldLine, task baf83d68), or stopped at the reserve by
                // Deskbar: the same carry-on, worded for which it was. Read before the line below replaces it.
                var byHand = tasks.Board.Tasks.Any(task => task.Id == carryOn.TaskId
                    && task.StatusLine.StartsWith(ReserveStop.LimitsHeldLine, StringComparison.Ordinal));
                // SENT AGAIN AFTER A RESTART (Core's Step: a CarryOnLine this run did not send). The line no longer says
                // which kind of stop it was, so the session gets words true of both, and the thread, which said it before
                // the restart, is not told twice (review of the branch: it read "the reserve is over" for a hand hold).
                var again = tasks.Board.Tasks.Any(task => task.Id == carryOn.TaskId
                    && task.StatusLine.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal));
                trace?.Invoke($"claude sessions: {carryOn.SessionId} (task {carryOn.TaskId}) was "
                    + (again ? "told to carry on before a restart, told again"
                        : byHand ? "held by the user until the usage limits were back, which they are" : "stopped at the usage reserve, which is over")
                    + "; told to carry on (paced)");
                if (!again)
                    Say(carryOn.TaskId, byHand
                        ? "The usage limits are back, so the hold lifts and the session is told to carry on as soon as the pace has a slot for it."
                        : CarriesPastPace(carryOn.TaskId)
                            ? "The Claude account changed and the new one is out of the reserve, so it is told to carry on without waiting for the pace."
                            : "The usage reserve is over, so it is told to carry on as soon as the pace has a slot for it.");
                tasks.SetStatusLine(carryOn.TaskId, ReserveStop.CarryOnLine)
                    .TapError(e => trace?.Invoke($"claude sessions: no status line on {carryOn.TaskId}: {e}"));
                tasks.SendWatchNudge(new WatchNudge(carryOn.TaskId,
                        again ? ReserveStop.CarryOnAgainMessage : byHand ? ReserveStop.LimitsCarryOnMessage : ReserveStop.CarryOnMessage)
                    { Reason = WakeReason.ReserveResume });
                break;
            case ReserveStep.LetRest rest:
                // NOTHING TO CARRY ON (Core's ReserveStop, task ebe5e4c6): the task waits on the user or is done, so a
                // carry-on would only reload a cold session. The line goes, and the thread says why once: a line still
                // standing is what Core reads as "stopped", so taking it back is also what keeps this from repeating.
                carriedOn = carriedOn.Remove(rest.SessionId);
                tasks.Board.Tasks.TryFirst(task => task.Id == rest.TaskId)
                    .Where(task => ReserveStop.StoppedForLimits(task.StatusLine)
                        || task.StatusLine.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal))
                    .Tap(task =>
                    {
                        trace?.Invoke($"claude sessions: {rest.SessionId} (task {rest.TaskId}) was stopped for the usage limits, "
                            + $"which allow work again, but its task is {task.Status}; not told to carry on");
                        Say(task.Id, task.Status == TaskStatus.Done
                            ? "The usage limits allow work again. The task is done, so its session is not told to carry on."
                            : "The usage limits allow work again. The task waits on you, so its session is not told to carry on: your answer wakes it.");
                        tasks.SetStatusLine(task.Id, "")
                            .TapError(e => trace?.Invoke($"claude sessions: status line not cleared on {task.Id}: {e}"));
                    });
                break;
            case ReserveStep.ClearLine clear:
                carriedOn = carriedOn.Remove(clear.SessionId);
                tasks.Board.Tasks.TryFirst(task => task.Id == clear.TaskId)
                    .Where(task => ReserveStop.StoppedForLimits(task.StatusLine)
                        || task.StatusLine.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal)
                        || ReserveStop.IsHeld(task.StatusLine))
                    .Tap(task => tasks.SetStatusLine(task.Id, "")
                        .TapError(e => trace?.Invoke($"claude sessions: status line not cleared on {task.Id}: {e}")));
                break;
        }
    }

    // The Stop button's road, then the line and the note. The reset named is the window the reserve is in: the week's for
    // the weekly reserve, else the five-hour one's.
    void StopAtReserve(ReserveStep.Stop stop, IReadOnlyCollection<ClaudeAgent> listed, PaceDecision decision, UsageReading? usage)
    {
        var agent = listed.TryFirst(a => a.SessionId == stop.SessionId);
        var session = tasks.Board.Tasks.TryFirst(task => task.Id == stop.TaskId).Bind(task => task.Sessions.TryFirst(s => s.Id == stop.SessionId));
        if (agent.Bind(a => a.ShortId).HasNoValue || session.HasNoValue)
        {
            Hold($"reserve:{stop.SessionId}", $"claude sessions: {stop.SessionId} works inside the usage reserve but has no short id to stop it by");
            return;
        }
        var week = decision.Mode == PaceMode.WeekReserve;
        var resetsAt = week ? usage?.SevenDay?.ResetsAt : usage?.FiveHour?.ResetsAt;
        var when = resetsAt is { } at ? Clock(at) : "the reset";
        reserveStopping = reserveStopping.Add(stop.SessionId);
        trace?.Invoke($"claude sessions: {stop.SessionId} (task {stop.TaskId}) works inside the usage reserve ({decision.Why}), stopping its turn");
        _ = StopAndMark(stop, session.Value, agent.Value.ShortId.Value, ReserveStop.StoppedNote(decision.Why, week, when), ReserveStop.Line + when);
    }

    // The stop completes on the UI thread, so the line and the note are written there too, before the keeper's next poll
    // could see the session missing (it waits SessionKeeper.Settle first). The session stays out of the plan for
    // StoppedGrace after the stop, so a list read before the stop landed cannot stop it a second time.
    //
    // A KNOWN GAP, a few seconds wide: a comment of Petre's delivered while `claude stop` runs goes into the inbox of the
    // still-listed session, and is read only when the carry-on resumes it. A comment before the stop began is no problem:
    // its delivery records his wake, which exempts the session from the stop (ExemptWakeAt).
    async Task StopAndMark(ReserveStep.Stop stop, TaskSession session, string shortId, string note, string line)
    {
        var generation = accountGeneration;
        var result = await StopForReserve(stop.TaskId, session, shortId);
        reserveStopping = reserveStopping.Remove(stop.SessionId);
        if (result.IsFailure)
        {
            trace?.Invoke($"claude sessions: the reserve stop of {stop.SessionId} failed, tried again next poll: {result.Error}");
            return;
        }
        reserveStopped = reserveStopped.SetItem(stop.SessionId, scheduler.Now);
        // Whose limits stopped it: the old account's when the switch came while `claude stop` ran, the new one's otherwise,
        // also for a task the old account had stopped before (STOPPED FOR AN ACCOUNT NO LONGER SIGNED IN, above).
        stoppedByOldAccount = generation == accountGeneration
            ? stoppedByOldAccount.Remove(stop.TaskId)
            : stoppedByOldAccount.Add(stop.TaskId);
        tasks.SetStatusLine(stop.TaskId, line)
            .TapError(e => trace?.Invoke($"claude sessions: no status line on {stop.TaskId}: {e}"));
        Say(stop.TaskId, note);
    }

    // THE STOP ITSELF: the first half of the Stop button's road (StopTurnNow), `claude stop`, WITHOUT the bare resume
    // after it. The session is left ended, not idle, for three reasons:
    //   * keep-warm (task c7626c04) keeps an ended session warm by resuming it with its round's message and stopping it
    //     after the reply; a listed idle session with no comment waiter is one it cannot reach (its header, step 2);
    //   * the carry-on after the reserve reaches an ended session as a resume with the message (CommentWaker), paced;
    //   * an ended session runs nothing: a Monitor or a build of its own ends with the process, so nothing wakes it inside
    //     the reserve.
    // The keeper would resume an open task's missing session; LeftForReserve keeps it away while the task carries
    // ReserveStop.Line or CarryOnLine. The stopped turn is saved (TaskService.TurnStopped) as the Stop button saves it, so a later
    // resume reads it as finished and never sends a second "continue" beside the carry-on.
    Task<Result> StopForReserve(Guid taskId, TaskSession session, string shortId)
    {
        if (Waking(session.Id))
            return Task.FromResult(Result.Failure("Deskbar is resuming this session right now"));
        // Out of the queue, so the queue does not wake it after the stop.
        queue = ImmutableQueue.CreateRange(queue.Where(r => r.Session.Id != session.Id));
        return OffThread(async () =>
            {
                var stopped = await cli.Run(["stop", shortId], null, LaunchTimeout);
                if (stopped.IsFailure) return (Stop: Result.Failure(stopped.Error), Turn: Maybe<string>.None);
                // Read once the process is gone, so the transcript's last turn is the one that was stopped (StopTurnNow).
                var turn = LastTurnIdOf(session);
                retireWaiter(session.Id);
                return (Stop: Result.Success(), Turn: turn);
            })
            .Catch((Exception e) => Observable.Return((Stop: Result.Failure(e.Message), Turn: Maybe<string>.None)))
            .Select(answer =>
            {
                answer.Turn.Tap(turn => tasks.TurnStopped(session.Id, turn));
                return answer.Stop;
            })
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure("Deskbar closed before the turn was stopped."))
            .ToTask();
    }

    /// <summary>
    /// Whether the keeper leaves the task's session alone: it was stopped at the usage reserve and has not worked since
    /// (ReserveStop.Line, or CarryOnLine while its carry-on waits for a slot). The carry-on, or Petre's own comment, is the
    /// one road back. Covering CarryOnLine matters (review of the branch): a bare keeper resume would take the slot ahead
    /// of the held carry-on, and the carry-on would then land in the inbox of an idle session no waiter reads.
    /// </summary>
    bool LeftForReserve(Guid taskId) => tasks.Board.Tasks.Any(task => task.Id == taskId && ReserveMarked(task));

    // A task the reserve stopped, or Petre held by hand (ReserveStop.HeldLine, task baf83d68), or whose session waits out a
    // busy machine (BusyPause's lines, task c454d19a): the keeper leaves its session alone, the stalled rules leave the task
    // with Claude, and keep-warm keeps its cache warm, so the carry-on finds it warm however long the spell lasts.
    /// <summary>
    /// Whether Deskbar itself asked the session to stop for now (Deskbar task 4283d685): a machine-busy pause sent and not
    /// yet answered with "carry on" (busyTold), or its task carries one of the reserve's or the busy hold's lines
    /// (ReserveMarked). A turn such a session ends is not the end of its work, so "Close when finished" waits for the next.
    /// </summary>
    public bool PausedByDeskbar(string sessionId) =>
        busyTold.ContainsKey(sessionId) || tasks.Board.TaskOf(sessionId).Map(ReserveMarked).GetValueOrDefault(false);

    // THE SAFETY NET FOR "CLOSE WHEN FINISHED" (Deskbar task 4283d685). The Stop hook settles a marked task at its turn end
    // (TaskService.TurnEnded), but not one Deskbar had paused (PausedByDeskbar), and a pause can be dropped without a
    // "carry on" ever coming (CommentWaker drops a pause whose turn already ended; busyTold keeps it for a while). A task left
    // marked with no turn to come would stay out of view for good, so each poll settles any marked task whose live sessions
    // all have their last turn ended by their hooks' own word, and that nothing holds any more. Only the hooks' maps are
    // read, never the session list: a session the hooks have not reported since Deskbar started is left to its own Stop.
    //
    // Not while one of his comments still waits for its turn (Deskbar task 8a32d629, TaskItem.CommentAwaitsTurn): the
    // button can be pressed on an idle task right after the last message, and that message's turn has not begun yet. That
    // covers a comment taken by the session's waiter after its last turn end too (taken, no turn yet). Nor while Deskbar
    // is taking a message to one of its sessions (a resume in flight), for the same reason.
    //
    // Nor while a session of it has subagents out (Deskbar task a4094a85, BackgroundOf): its turn ended by launching them,
    // so its work is not done, and settling here would let the keeper stop the session a minute later and end them. When
    // the last one reports, the session takes a turn, and that turn's Stop hook settles the task the normal way.
    void FinishedCloseTick() =>
        tasks.Board.Tasks
            .Where(task => task.AwaitsFinishedClose && task.HasLiveSession)
            .Where(task => !task.CommentAwaitsTurn(scheduler.Now, LastTurnEnd(task)) && !task.Sessions.Any(s => TakingMessage(s.Id)))
            // Nor while a question Deskbar settled by itself (a merge, the running build, a deploy check's match) waits for
            // the turn its wake starts (Deskbar task 9995a18c, TaskService.AwaitsDeskbarWake): the mark now outlives a
            // question, and closing here would cut off the step that wake is for. That turn's end settles it (FinishedTurn).
            .Where(task => !tasks.AwaitsDeskbarWake(task))
            .Where(task => task.Sessions.Where(s => s.IsLive)
                .All(s => TurnOverByHooks(s.Id) && !PausedByDeskbar(s.Id) && !BackgroundOf(s.Id).AgentsOut))
            .Select(task => task.Id)
            .ToList()
            .ForEach(tasks.SettleFinishedClose);

    // The latest turn end the hooks reported for any of the task's live sessions; the tick only asks this of a task whose
    // live sessions all have one (TurnOverByHooks), so MinValue is only a fallback.
    DateTimeOffset LastTurnEnd(TaskItem task) =>
        task.Sessions.Where(s => s.IsLive)
            .Select(s => tasks.TurnsEnded.TryGetValue(s.Id, out var ended) ? ended : DateTimeOffset.MinValue)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();

    // The session's last turn ended by its hooks: an end is recorded, and no turn started after it.
    bool TurnOverByHooks(string sessionId) =>
        tasks.TurnsEnded.TryGetValue(sessionId, out var ended)
        && !(tasks.TurnsStarted.TryGetValue(sessionId, out var started) && started > ended);

    static bool ReserveMarked(TaskItem task) =>
        ReserveStop.StoppedForLimits(task.StatusLine)
        || task.StatusLine.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal)
        || ReserveStop.IsHeld(task.StatusLine)
        || BusyPause.Marked(task.StatusLine);

    /// <summary>
    /// Whether Petre held the task by hand, either kind (ReserveStop.HeldByHand): Deskbar's own messages for it wait
    /// (CommentWaker), a start nobody clicked for is refused, and his comment or start lifts it (EndHold).
    /// </summary>
    public bool HeldByYou(Guid taskId) => tasks.Board.Tasks.Any(task => task.Id == taskId && task.IsOpen && ReserveStop.HeldByHand(task.StatusLine));

    /// <summary>
    /// Whether an open task's session waits for the usage limits to allow work again: stopped at the reserve, held by hand
    /// until the limits are back (ReserveStop.StoppedForLimits), or told to carry on and not yet delivered (CarryOnLine).
    /// The usage meter counts it as work that waits (ReadUsageIfDue, task baf83d68), so it keeps reading every
    /// UsageMeter.WhileWaiting while nothing runs, and an account switch or a reset by hand is seen within minutes, not at
    /// the old window's reset. A plain hold is left out: it waits for Petre, not for the limits, so reading for it would
    /// only cost.
    /// </summary>
    bool StoppedForLimitsWait() =>
        tasks.Board.Tasks.Any(task => task.IsOpen && task.IsClaudes
            && (ReserveStop.StoppedForLimits(task.StatusLine) || task.StatusLine.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal)));

    /// <summary>
    /// The latest sessions of open tasks stopped at the reserve and not working since: keep-warm counts them as held work,
    /// and the stalled rules leave their tasks with Claude, since each waits for its carry-on.
    /// </summary>
    IEnumerable<string> ReserveStoppedSessions() =>
        tasks.Board.Tasks
            .Where(task => task.IsOpen && ReserveMarked(task))
            // The session the stop acted on (task 7b445bda), so keep-warm warms that one and not an older copy.
            .Select(task => SessionToStop(task, lastLive))
            .Where(session => session.HasValue)
            .Select(session => session.Value.Id);
}
