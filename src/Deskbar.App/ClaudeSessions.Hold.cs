using System.Collections.Immutable;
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
//     it is. A task with no session to bring back answers false here, and ClaudeTaskActions starts a new one uncapped.
public sealed partial class ClaudeSessions
{
    /// <summary>
    /// Holds the task's session by hand (see the header): its turn stopped and the session left ended, the task marked
    /// ReserveStop.HeldLine. The outer result is the refusal, said at once (a closed task, one no Claude works on, a
    /// session in a window Deskbar cannot stop); the inner task completes on the UI thread once the stop has landed. A task
    /// already held answers success and changes nothing.
    /// </summary>
    public Result<Task<Result>> Hold(Guid taskId)
    {
        if (Current(taskId) is not { HasValue: true } found || !found.Value.IsOpen)
            return Result.Failure<Task<Result>>(Deskbar.Core.Control.RemoteControl.ClosedTaskRefusal);
        var task = found.Value;
        // A task with only a waiting start has no session yet (IsClaudes is false) but has a start to hold.
        if (!task.IsClaudes && !pendingStarts.Any(pending => pending.TaskId == taskId))
            return Result.Failure<Task<Result>>("No Claude session works on this task, so there is nothing to hold.");
        if (task.StatusLine == ReserveStop.HeldLine) return Result.Success(Task.FromResult(Result.Success()));
        var latest = LatestSession(task);
        var agent = latest.Bind(session => lastLive.TryFirst(a => a.SessionId == session.Id));
        // A session typed in a VS Code panel or a terminal is Petre's window; `claude stop` cannot reach it.
        if (agent is { HasValue: true, Value: { HasProcess: true, Background: false } })
            return Result.Failure<Task<Result>>("Its session runs in a VS Code panel or a terminal, which Deskbar cannot stop. Stop it there.");
        return Result.Success(Holding(taskId, latest, agent));
    }

    // The hold itself, once Hold found nothing to refuse.
    async Task<Result> Holding(Guid taskId, Maybe<TaskSession> latest, Maybe<ClaudeAgent> agent)
    {
        // A start still waiting for a slot is dropped: the hold says "not now". Its caller hears why.
        pendingStarts.Where(pending => pending.TaskId == taskId).ToList()
            .ForEach(pending => pending.Done.TrySetResult(Result.Failure<string>("The task was held before its start went.")));
        pendingStarts = ImmutableQueue.CreateRange(pendingStarts.Where(pending => pending.TaskId != taskId));
        // Out of the keeper's queue, so a queued resume does not bring it back.
        queue = ImmutableQueue.CreateRange(queue.Where(resume => resume.TaskId != taskId));
        // A background session with a process is stopped and left ended (StopForReserve: `claude stop` without the Stop
        // button's bare resume). One already ended, or never listed, needs only the line.
        if (latest.HasValue && agent is { HasValue: true, Value: { HasProcess: true, Background: true, ShortId: { HasValue: true } shortId } })
        {
            trace?.Invoke($"claude sessions: {latest.Value.Id} (task {taskId}) held by the user, stopping its turn");
            var stopped = await StopForReserve(taskId, latest.Value, shortId.Value);
            if (stopped.IsFailure) return Result.Failure($"The session could not be stopped: {stopped.Error}");
            // Out of the reserve stop's plan for its grace, so a list read before the stop landed does not see it still in
            // a turn and take the line straight back (ReserveStop's ClearLine).
            reserveStopped = reserveStopped.SetItem(latest.Value.Id, scheduler.Now);
        }
        return tasks.SetStatusLine(taskId, ReserveStop.HeldLine)
            .Tap(() => Say(taskId, HeldNote(taskId)));
    }

    /// <summary>
    /// Whether a task line's menu offers Hold: an open Claude task with a session or a waiting start to hold, not held
    /// already, and not a session in a window Deskbar cannot stop. The same tests Hold refuses on, so the item shows only
    /// where it would act.
    /// </summary>
    public bool CanHold(TaskItem task) =>
        task.IsOpen && task.StatusLine != ReserveStop.HeldLine
        && (pendingStarts.Any(pending => pending.TaskId == task.Id)
            || task.IsClaudes && LatestSession(task) is { HasValue: true } latest
               && !lastLive.Any(agent => agent.SessionId == latest.Value.Id && agent.HasProcess && !agent.Background));

    /// <summary>
    /// Whether a task line's menu offers Start anyway: an open task Deskbar is holding back, by Petre's hold
    /// (ReserveStop.HeldLine), the 85% reserve stop (ReserveStop.Line), or the pace or the cap (a queued start or resume).
    /// Read from Deskbar's own status lines only, as the Inbox's "Waiting for a slot" is, never from a session's.
    /// </summary>
    public bool WaitsToGo(TaskItem task) =>
        task.IsOpen
        && (task.StatusLine == ReserveStop.HeldLine
            || task.StatusLine.StartsWith(ReserveStop.Line, StringComparison.Ordinal)
            || task.StatusLine.StartsWith(ResumeQueuedLine, StringComparison.Ordinal)
            || task.StatusLine.StartsWith(StartQueuedLine, StringComparison.Ordinal)
            || pendingStarts.Any(pending => pending.TaskId == task.Id));

    /// <summary>The thread's line for a hold: what holds it and the two ways back.</summary>
    internal static string HeldNote(Guid taskId) =>
        "Held by you: the turn was stopped and nothing of Deskbar's wakes the session. It carries on when you start it again "
        + $"(Start anyway on its menu, or `task start {taskId.ToString()[..8]} --anyway`) or comment on it.";

    /// <summary>
    /// Starts or resumes the task now, past the pace and every hold (see the header). True when something went: a waiting
    /// start, a session asked to carry on, or one already working; false when the task has no session to bring back, so
    /// the caller starts a new one.
    /// </summary>
    public Result<bool> StartAnyway(Guid taskId)
    {
        if (Current(taskId) is not { HasValue: true } found || !found.Value.IsOpen)
            return Result.Failure<bool>(Deskbar.Core.Control.RemoteControl.ClosedTaskRefusal);
        var task = found.Value;
        // A start waiting for a slot goes now, as Petre's own start (recorded as user-start, so the reserve leaves it).
        if (pendingStarts.TryFirst(pending => pending.TaskId == taskId) is { HasValue: true } waiting)
        {
            pendingStarts = ImmutableQueue.CreateRange(pendingStarts.Where(pending => pending.TaskId != taskId));
            ClearStartLine(task);
            trace?.Invoke($"claude sessions: the waiting start of task {taskId} goes now, started anyway");
            Launch(task, waiting.Value.Folder, waiting.Value.Model, WakeReason.UserStart)
                .Subscribe(result => waiting.Value.Done.TrySetResult(result), error => waiting.Value.Done.TrySetResult(Result.Failure<string>(error.Message)));
            return Result.Success(true);
        }
        // Deskbar's own lines about the wait go (held by hand, stopped at the reserve, waiting to resume): the session is
        // coming back now, or a new one is about to start, and writes its own. A session's own line is left alone. First,
        // so a task held before it ever had a session (Hold took its waiting start) loses its line too when the caller
        // starts it fresh.
        if (task.StatusLine == ReserveStop.HeldLine || ReserveMarked(task)
            || task.StatusLine.StartsWith(ResumeQueuedLine, StringComparison.Ordinal))
            tasks.SetStatusLine(taskId, "").TapError(e => trace?.Invoke($"claude sessions: status line not cleared on {taskId}: {e}"));
        if (!task.IsClaudes || LatestSession(task) is not { HasValue: true } latest) return Result.Success(false);
        // Already in a turn: nothing to start.
        if (lastLive.TryFirst(agent => agent.SessionId == latest.Value.Id) is { HasValue: true, Value: { HasProcess: true, TurnOver: false } })
            return Result.Success(true);
        queue = ImmutableQueue.CreateRange(queue.Where(resume => resume.TaskId != taskId));
        trace?.Invoke($"claude sessions: task {taskId} started anyway, its session {latest.Value.Id} is asked to reevaluate it");
        return tasks.Reevaluate(taskId).Map(() => true);
    }
}
