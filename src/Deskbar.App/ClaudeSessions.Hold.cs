using System.Collections.Immutable;
using System.Reactive.Disposables;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// HOLD AND START ANYWAY (Deskbar task baf83d68, items 4 and 5 of PR 2, which Petre approved on 2026-11-30 with "okay").
// Two verbs, each with a twin on a task line's menu, and both named in the manager's briefing so the manager may use them
// when Petre tells it to:
//
//   * `task hold <id>` ("a verb to stop the session too, to hold it rather"): the task's session is held the way the 85%
//     reserve stop holds one, by the same machinery (ClaudeSessions.ReserveStop.cs). Its turn, if any, is stopped at once
//     with `claude stop` and the session is left ENDED, not resumed idle as the Stop button does: an ended session runs
//     nothing of its own, keep-warm can still reach it, and any later message reaches it as a resume. The task carries
//     ReserveStop.HeldLine, which is the record (tasks.json, so a restart keeps the hold): while it stands the keeper
//     does not resume the session (LeftForReserve), the stalled rules leave the task with Claude, keep-warm counts it as
//     held work (ReserveStoppedSessions), and Deskbar's own messages for it wait in CommentWaker (HeldByYou). Unlike the
//     reserve's line it never ends by itself: no carry-on follows. A waiting start is dropped with the hold, since the
//     hold says "not now". A session in a VS Code panel or a terminal is refused: Deskbar cannot stop it, Petre can.
//   * `task start <id> --anyway` ("add that verb", the command-line side of Start anyway): starts or resumes the task
//     NOW, past the usage pace, the reserve, the alarm's hold and Petre's own hold, as his own click does. A waiting start
//     goes at once; a task with a session has its Deskbar line taken back (held, stopped at the reserve, or waiting to
//     resume), leaves the keeper's queue, and is asked to reevaluate itself (TaskService.Reevaluate), which is Petre's
//     own road through CommentWaker (never held by the pace, recorded as his wake, so the reserve stop leaves the turn
//     running) and tells the session to check where its task stands and carry on. A session already working is left as
//     it is. A task with no session to bring back answers NothingToBringBack here, and ClaudeTaskActions starts a new one
//     uncapped.
//
// WHAT WENT IS SAID (task baf83d68, 2026-11-30). StartAnyway answers which of its four roads it took (StartedAnyway), and
// ClaudeTaskActions turns that into the sentence `task start <id> --anyway` replies with. Before, the verb answered only
// "fine": at 16:09 UTC the manager started 24 tasks anyway, every call exited 0, and two minutes later the board still
// showed most of them "claude: ended". They were not lost: each was asked to reevaluate, and CommentWaker brings sessions
// up one at a time, each cold one compacted first (about 40 seconds), so the 22 deliveries took six minutes (trace,
// 20:09:43 to 20:15 local). The manager could not tell "queued" from "never started", so the reply now says which.
public sealed partial class ClaudeSessions
{
    /// <summary>
    /// Holds the task's session by hand (see the header): its turn stopped and the session left ended, the task marked
    /// ReserveStop.HeldLine. The outer result is the refusal, said at once (a closed task, one no Claude works on, a
    /// session in a window Deskbar cannot stop); the inner task completes on the UI thread once the stop has landed. A task
    /// already held answers success and changes nothing.
    /// </summary>
    public Result<Task<Result>> Hold(Guid taskId, bool untilLimits = false)
    {
        if (Current(taskId) is not { HasValue: true } found || !found.Value.IsOpen)
            return Result.Failure<Task<Result>>("The task is closed, so there is nothing to hold.");
        var task = found.Value;
        // A hold until the limits are back while nothing limits would be carried on at the next poll (TWO KINDS OF HOLD in
        // Core's ReserveStop): refused, with the plain hold named.
        if (untilLimits && !LimitsHoldBack())
            return Result.Failure<Task<Result>>(ReserveStop.LimitsHoldRefusal);
        // Only a waiting start, no session: nothing would ever carry a limits hold on (review of the branch).
        if (untilLimits && (!task.IsClaudes || SessionToStop(task, lastLive).HasNoValue))
            return Result.Failure<Task<Result>>(ReserveStop.LimitsHoldNoSessionRefusal);
        // Already held this way (for the limits, a reserve stop counts: it lifts the same way): nothing changes. Held the
        // other way with its session ended: only the line and the thread change (Petre picking the other kind). A session
        // that runs again under such a line (his comment woke it, or a keep-warm round) goes the whole way below, so its
        // turn is really stopped (review of the branch: the line alone said "stopped" over a running turn).
        if (untilLimits ? ReserveStop.StoppedForLimits(task.StatusLine) : ReserveStop.IsHeld(task.StatusLine))
            return Result.Success(Task.FromResult(Result.Success()));
        if ((ReserveStop.IsHeld(task.StatusLine) || ReserveStop.StoppedForLimits(task.StatusLine)) && !Running(task))
            return Result.Success(Task.FromResult(Mark(taskId, untilLimits)));
        // A task with only a waiting start has no session yet (IsClaudes is false) but has a start to hold.
        if (!task.IsClaudes && !pendingStarts.Any(pending => pending.TaskId == taskId))
            return Result.Failure<Task<Result>>("No Claude session works on this task, so there is nothing to hold.");
        var latest = SessionToStop(task, lastLive);
        var agent = latest.Bind(session => lastLive.TryFirst(a => a.SessionId == session.Id));
        // A session typed in a VS Code panel or a terminal is Petre's window; `claude stop` cannot reach it.
        if (agent is { HasValue: true, Value: { HasProcess: true, Background: false } })
            return Result.Failure<Task<Result>>("Its session runs in a VS Code panel or a terminal, which Deskbar cannot stop. Stop it there.");
        // A WAKE IN FLIGHT (review of PR 2): a resume Deskbar has sent and the list does not show yet (the keeper's, a
        // comment's) would come up after the hold, unstopped, and its turn would take the hold's line straight back while
        // the thread said the turn was stopped. Refused for the few seconds until the list shows it; then Hold stops it.
        if (latest.HasValue && Waking(latest.Value.Id))
            return Result.Failure<Task<Result>>("Its session is being woken right now. Hold it again in a few seconds, once it shows as running.");
        return Result.Success(Holding(taskId, latest, agent, untilLimits));
    }

    // Whether something limits Deskbar's own work now, so a hold until the limits are back would hold: the window is
    // inside a reserve, or the pace gives no carry-on (ReserveStop.MayCarryOn: no slot, or the window too close to the
    // line). The same two tests ReserveStopTick plans its carry-ons with, so the hold lifts exactly when this turns false.
    //
    // The machine-busy pause (PaceMode.Busy, task c454d19a) gives a pace of 0 too, but it is not a usage limit: a hold
    // taken then would lift when the CPU settles, not when the limits are back (review of the branch), so it does not count.
    bool LimitsHoldBack()
    {
        var decision = CurrentPace();
        return UsagePace.Reserve(PaceInputNow()).HasValue
            || decision.Mode != PaceMode.Busy && !ReserveStop.MayCarryOn(decision.Pace, decision.Left);
    }

    // Whether the task's session runs in a process now (SessionToStop's pick, as the list shows it).
    bool Running(TaskItem task) =>
        SessionToStop(task, lastLive)
            .Bind(session => lastLive.TryFirst(agent => agent.SessionId == session.Id))
            .Map(agent => agent.HasProcess)
            .GetValueOrDefault(false);

    // The line of a hold of either kind, stamped with the moment it is placed (TWO KINDS OF HOLD in Core's ReserveStop).
    string HoldLine(bool untilLimits) =>
        untilLimits ? $"{ReserveStop.LimitsHeldLine} (since {Clock(scheduler.Now)})" : ReserveStop.HeldSinceLine(Clock(scheduler.Now));

    // A held task turned into the other kind of hold: its session is ended already, so the line and the thread say so.
    Result Mark(Guid taskId, bool untilLimits) =>
        tasks.SetStatusLine(taskId, HoldLine(untilLimits))
            .Tap(() => trace?.Invoke($"claude sessions: task {taskId} now held {(untilLimits ? "until the usage limits are back" : "until the user lifts it")}"))
            .Tap(() => Say(taskId, untilLimits ? LimitsHeldNote : HeldNote(taskId)));

    // The hold itself, once Hold found nothing to refuse.
    //
    // THE LINE GOES ON FIRST (review of PR 2). The stop takes seconds, and the poll runs meanwhile: with the line written
    // only after it, a poll in between saw a "Waits to start" line with no waiting start behind it and queued that start
    // again (RequeueStart), on the task being held. So the waiting start, the keeper's resume and the line all change in
    // this one step on the UI thread, and the stop follows. The reserve stop's grace (reserveStopped) is set before the
    // stop too, so a poll that still lists the session in its turn does not take the new line straight back (ReserveStop's
    // ClearLine). A stop that fails gives both back: the session works on, and the hold would only be a line that lies.
    async Task<Result> Holding(Guid taskId, Maybe<TaskSession> latest, Maybe<ClaudeAgent> agent, bool untilLimits)
    {
        // A start still waiting for a slot is dropped: the hold says "not now". Its caller hears why, a recurring run's
        // never does (DropHeldStart).
        pendingStarts.Where(pending => pending.TaskId == taskId).ToList().ForEach(DropHeldStart);
        pendingStarts = ImmutableQueue.CreateRange(pendingStarts.Where(pending => pending.TaskId != taskId));
        // Out of the keeper's queue, so a queued resume does not bring it back.
        queue = ImmutableQueue.CreateRange(queue.Where(resume => resume.TaskId != taskId));
        var stops = latest.HasValue && agent is { HasValue: true, Value: { HasProcess: true, Background: true, ShortId.HasValue: true } };
        if (stops) reserveStopped = reserveStopped.SetItem(latest.Value.Id, scheduler.Now);
        var marked = tasks.SetStatusLine(taskId, HoldLine(untilLimits));
        if (marked.IsFailure)
        {
            if (stops) reserveStopped = reserveStopped.Remove(latest.Value.Id);
            return marked;
        }
        // A background session with a process is stopped and left ended (StopForReserve: `claude stop` without the Stop
        // button's bare resume). One already ended, or never listed, needs only the line.
        if (stops)
        {
            trace?.Invoke($"claude sessions: {latest.Value.Id} (task {taskId}) held by the user, stopping its turn");
            var stopped = await StopForReserve(taskId, latest.Value, agent.Value.ShortId.Value);
            if (stopped.IsFailure)
            {
                reserveStopped = reserveStopped.Remove(latest.Value.Id);
                EndHold(taskId);
                return Result.Failure($"The session could not be stopped, so the task is not held: {stopped.Error}");
            }
        }
        Say(taskId, untilLimits ? LimitsHeldNote : HeldNote(taskId));
        return Result.Success();
    }

    /// <summary>
    /// Ends Petre's hold on a task (ReserveStop.HeldLine) when something of his goes to it (task baf83d68, review of PR 2):
    /// his comment (CommentWaker, which lets it through a hold), or his own start (Launch). Not the manager's relay of his
    /// words any more (task 7b445bda): on 2026-11-30 a relay two seconds after a hold lifted it, so a relay now waits for
    /// the hold to go. Before this only the reserve stop's ClearLine took the line back, on seeing the session in a turn, so a
    /// short turn between two polls, or one inside the stop's grace, left the task "held" for good: his comment had woken
    /// it, yet Deskbar's own messages for it kept waiting. Only Deskbar's hold line; any other line is left alone.
    /// </summary>
    public void EndHold(Guid taskId)
    {
        if (!HeldByYou(taskId)) return;
        trace?.Invoke($"claude sessions: the hold on task {taskId} ends, the user woke it");
        tasks.SetStatusLine(taskId, "").TapError(e => trace?.Invoke($"claude sessions: hold line not cleared on {taskId}: {e}"));
    }

    /// <summary>
    /// Whether a task line's menu offers Hold: an open Claude task with a session or a waiting start to hold, not held
    /// already, and not a session in a window Deskbar cannot stop. The same tests Hold refuses on, so the item shows only
    /// where it would act.
    /// </summary>
    public bool CanHold(TaskItem task, bool untilLimits = false) =>
        task.IsOpen
        // Not already held this way. Held the other way, or stopped at the reserve, it can be (Hold changes the kind).
        && (untilLimits ? !ReserveStop.StoppedForLimits(task.StatusLine) : !ReserveStop.IsHeld(task.StatusLine))
        && (ReserveStop.IsHeld(task.StatusLine) || ReserveStop.StoppedForLimits(task.StatusLine)
            // A waiting start alone can be held plainly, never until the limits (LimitsHoldNoSessionRefusal).
            || !untilLimits && pendingStarts.Any(pending => pending.TaskId == task.Id)
            || task.IsClaudes && SessionToStop(task, lastLive) is { HasValue: true } latest
               && !lastLive.Any(agent => agent.SessionId == latest.Value.Id && agent.HasProcess && !agent.Background))
        // Last, since it works the pace out: asked only of the lines that pass the cheap tests (every row, every draw), and
        // once per draw inside a DrawPass.
        && (!untilLimits || LimitsHoldBackInPass());

    // ONE PACE PER DRAW (Deskbar task 2a1368dd, "deskbar is sluggish, why?"). CanHold with untilLimits is asked for every
    // row of every redraw, and each answer worked the pace out twice (CurrentPace and Reserve both build PaceInputNow,
    // which walks every keep-warm round and formats the alarm's hold line). Measured with dotnet-trace on 2026-12-20 with
    // 2,754 keep-warm rounds and about 200 rows: 1.9 of every 30 seconds of the UI thread. The answer is the same for every
    // row of one draw, so a draw opens a pass (TasksBoard.View and RefreshTaskWindows, through the drawPass the App hands
    // it) and the first row's answer serves the rest. Outside a pass, and for the act itself (Hold refuses on
    // LimitsHoldBack directly), it is worked out afresh as before. Passes nest; the answer is dropped when the outermost ends.
    int drawPasses;
    Maybe<bool> limitsHoldBackThisPass = Maybe<bool>.None;

    /// <summary>
    /// Opens a draw pass: until it is disposed, CanHold's "until the limits" test works the pace out once and reuses
    /// it. Called on the UI thread by the board's redraws; nests.
    /// </summary>
    public IDisposable DrawPass()
    {
        drawPasses++;
        return Disposable.Create(() =>
        {
            if (--drawPasses == 0) limitsHoldBackThisPass = Maybe<bool>.None;
        });
    }

    bool LimitsHoldBackInPass()
    {
        if (drawPasses == 0) return LimitsHoldBack();
        if (limitsHoldBackThisPass.HasNoValue) limitsHoldBackThisPass = LimitsHoldBack();
        return limitsHoldBackThisPass.Value;
    }

    /// <summary>
    /// Whether a task line's menu offers Start anyway: an open task Deskbar is holding back, by Petre's hold
    /// (ReserveStop.HeldLine), the 85% reserve stop (ReserveStop.Line), or the pace or the cap (a queued start or resume).
    /// Read from Deskbar's own status lines only, as the Inbox's "Waiting for a slot" is, never from a session's.
    /// </summary>
    public bool WaitsToGo(TaskItem task) =>
        task.IsOpen
        && (ReserveStop.IsHeld(task.StatusLine)
            || ReserveStop.StoppedForLimits(task.StatusLine)
            || task.StatusLine.StartsWith(ResumeQueuedLine, StringComparison.Ordinal)
            || task.StatusLine.StartsWith(StartQueuedLine, StringComparison.Ordinal)
            || pendingStarts.Any(pending => pending.TaskId == task.Id));

    /// <summary>The thread's line for a hold: what holds it and the two ways back.</summary>
    internal static string HeldNote(Guid taskId) =>
        // Names Start anyway itself (task 80d999cf): "start it again" read as a plain `task start`, which a hold refuses.
        "Held by you: the turn was stopped and nothing of Deskbar's wakes the session. It carries on when you choose Start "
        + $"anyway on its menu (`task start {taskId.ToString()[..8]} --anyway`) or comment on it. A plain start does not lift it. "
        // Says that the limits do not lift it (TWO KINDS OF HOLD in Core's ReserveStop), so a hold meant for the limits is
        // not left standing for hours by mistake, as "make it better" was on 2026-11-30.
        + "The usage limits coming back do not lift it either: for that, hold it until the limits are back.";

    /// <summary>The thread's line for a hold until the usage limits are back: what holds it and what lifts it.</summary>
    internal const string LimitsHeldNote =
        "Held by you until the usage limits are back: the turn was stopped, and Deskbar tells the session to carry on once "
        + "usage is out of the reserve and the pace has a slot for it. Start anyway or your own comment carries it on sooner.";

    /// <summary>
    /// Starts or resumes the task now, past the pace and every hold (see the header), and says which road it took
    /// (StartedAnyway): a waiting start launched, a session already working, a session asked to carry on (queued behind
    /// CommentWaker's other deliveries), or no session to bring back, so the caller starts a new one.
    /// </summary>
    /// <summary>
    /// Start anyway's fourth road, once the caller's new session has gone (ClaudeTaskActions.StartAnyway): the usage log's
    /// line, with the pace now, and the mark that counts the session apart on the footer.
    /// </summary>
    public void NewSessionStartedAnyway(Guid taskId)
    {
        Log(UsageEventKind.Anyway, Maybe.From(taskId),
            UsageEvents.StartedAnyway(TitleOf(taskId), "it had no session to bring back, so a new one started", CurrentPace()));
        MarkStartedAnyway(taskId);
    }

    public Result<StartedAnyway> StartAnyway(Guid taskId)
    {
        if (Current(taskId) is not { HasValue: true } found || !found.Value.IsOpen)
            return Result.Failure<StartedAnyway>(Deskbar.Core.Control.RemoteControl.ClosedTaskRefusal);
        var task = found.Value;
        // THE USAGE LOG (task 3206e543): each road below is a line saying the task went past the pace and what held the pace
        // then, and all but "already working" mark the task so the footer counts its session apart ("8/6 +6 anyway").
        var paceThen = CurrentPace();
        void Went(string road, bool mark)
        {
            Log(UsageEventKind.Anyway, Maybe.From(taskId), UsageEvents.StartedAnyway(TitleOf(taskId), road, paceThen));
            if (mark) MarkStartedAnyway(taskId);
        }
        // A start waiting for a slot goes now, as Petre's own start (recorded as user-start, so the reserve leaves it).
        if (pendingStarts.TryFirst(pending => pending.TaskId == taskId) is { HasValue: true } waiting)
        {
            // Its "Waits to start" line goes in Launch, which as his start (user-start) ends a hold too.
            pendingStarts = ImmutableQueue.CreateRange(pendingStarts.Where(pending => pending.TaskId != taskId));
            trace?.Invoke($"claude sessions: the waiting start of task {taskId} goes now, started anyway");
            // Launch never faults (its errors are failed Results), so the result is all there is to pass on.
            Launch(task, waiting.Value.Folder, waiting.Value.Model, WakeReason.UserStart)
                .ContinueWith(went => waiting.Value.Done.TrySetResult(went.Result), TaskContinuationOptions.ExecuteSynchronously);
            Went("its waiting start goes now", mark: true);
            return Result.Success(StartedAnyway.WaitingStartWent);
        }
        // No session to bring back: the caller starts a new one, uncapped, and Launch ends the hold as it goes. Nothing is
        // taken back here (review of PR 2), since the caller may still refuse (no single folder to start in), and the
        // task would then have lost its hold for a start that never went.
        // Not logged or marked here (review of PR 1): the caller may still refuse, and the log would then say a start went
        // that never did. ClaudeTaskActions.StartAnyway calls NewSessionStartedAnyway once its start has gone.
        if (!task.IsClaudes || SessionToStop(task, lastLive) is not { HasValue: true } latest)
            return Result.Success(StartedAnyway.NothingToBringBack);
        // Already in a turn: nothing to start, and nothing holds it any more.
        if (lastLive.TryFirst(agent => agent.SessionId == latest.Value.Id) is { HasValue: true, Value: { HasProcess: true, TurnOver: false } })
        {
            EndHold(taskId);
            Went("its session was already working, so only its hold, if any, was lifted", mark: false);
            return Result.Success(StartedAnyway.AlreadyWorking);
        }
        queue = ImmutableQueue.CreateRange(queue.Where(resume => resume.TaskId != taskId));
        trace?.Invoke($"claude sessions: task {taskId} started anyway, its session {latest.Value.Id} is asked to reevaluate it");
        // Deskbar's own lines about the wait go once the reevaluation is on its way (held by hand, stopped at the reserve,
        // waiting to resume): the session is coming back and writes its own. Not "Told to carry on" (CarryOnLine): its
        // carry-on is already on its way through CommentWaker, and the session's turn takes that line back. A session's
        // own line is left alone.
        // Never folded into a pending recheck (TaskService.Reevaluate's fold): the queue entry is already gone above.
        return tasks.Reevaluate(taskId, fold: false)
            .Tap(() =>
            {
                if (Current(taskId) is { HasValue: true } now
                    && (ReserveStop.IsHeld(now.Value.StatusLine)
                        || ReserveStop.StoppedForLimits(now.Value.StatusLine)
                        || now.Value.StatusLine.StartsWith(ResumeQueuedLine, StringComparison.Ordinal)))
                    tasks.SetStatusLine(taskId, "").TapError(e => trace?.Invoke($"claude sessions: status line not cleared on {taskId}: {e}"));
            })
            .Tap(() => Went("its session is asked to carry on, after the messages already on their way", mark: true))
            .Map(() => StartedAnyway.AskedToCarryOn);
    }
}

/// <summary>
/// Which road ClaudeSessions.StartAnyway took (task baf83d68), so `task start &lt;id&gt; --anyway` can say whether a session
/// came up or is still on its way (ClaudeTaskActions.StartAnyway words it).
/// </summary>
public enum StartedAnyway
{
    /// <summary>The task has no session to bring back; the caller starts a new one.</summary>
    NothingToBringBack,
    /// <summary>A start that waited for a slot was launched now.</summary>
    WaitingStartWent,
    /// <summary>The task's session was already in a turn; only its hold, if any, was lifted.</summary>
    AlreadyWorking,
    /// <summary>
    /// The task's session was asked to reevaluate it (TaskService.Reevaluate). The request joins CommentWaker's
    /// one-at-a-time queue, so the session comes up once the deliveries ahead of it are through.
    /// </summary>
    AskedToCarryOn,
}
