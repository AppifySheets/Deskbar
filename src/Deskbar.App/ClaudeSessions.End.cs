using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// END AND END ALL SESSIONS (Deskbar-reports #32; mockup A, picked by Petre on 2026-12-04).
//
// On a colleague's Windows Server 2022 machine one task collected eight sessions that nothing could clear: `task hold`
// stopped a turn and left every session listed, `task stop-claude` found nothing working, and the only way left was Task
// Manager. End is the way: it ends ONE session of a task, process included, whether or not Claude Code's list gives the
// process an id, and marks it ended by the user so nothing brings it back on its own (TaskSession.EndedByUser has who
// honours the mark). The task keeps its status, and Open on the session is the way back.
//
// How a session is ended, in order:
//   1. a keep-warm round on it ends first (as StopNow does), so the round is not left counted as under way;
//   2. `claude stop <short id>` for a background session (or one the list no longer shows, which `claude stop` answers
//      harmlessly): the daemon ends its process and takes it off the list (measured 2026-11-23, StopNow). It is the only
//      thing that takes a row with no process off the list, and such rows are what the report's machine was full of;
//   3. whatever Claude process still runs the session is killed with its whole tree (EndProcesses): the list's pid if it
//      gave one, and every claude.exe whose command line names the session (ClaudeSessionProcess.Runs has the measured
//      command lines). This is what ends a VS Code or terminal session too, whose window then has no Claude in it: the
//      confirm says so before it happens;
//   4. the task's entry is marked (TaskService.EndedByUser), its comment waiter is retired (CommentInbox.Retire, as
//      CommentWaker retires the waiter of a session it stopped), and the thread says what happened.
// A session is marked even when the stop failed, as long as nothing of it still runs: a stop refused for a row with no
// process is the very case End exists for. It is NOT marked when the list showed a process, no kill landed, and nothing
// else ended it either: a background session whose `claude stop` failed, or an interactive one (VS Code, a terminal),
// which `claude stop` cannot reach at all, so only the kill can end it (review of Deskbar-reports #32). The kill misses
// an elevated terminal (no access to its command line or process), Claude installed from npm (it runs as node.exe, not
// claude.exe) and a plain `claude` started by hand (no --session-id on its line). Marking such a session would say
// "ended" over a session that is still working in its window; the thread says to close that window instead.
//
// NOT WHILE DESKBAR RESUMES IT, AND NOTHING RESUMES IT WHILE IT ENDS (review of Deskbar-reports #32). As StopNow and
// StopForComment refuse while Deskbar is waking the session (Waking: the queue's resume in flight, or a click's or a
// comment's wake under way), End refuses too: that resume has already passed its last check and would start the session
// again after the kill, and its SessionStart hook would rejoin the task with a fresh, unmarked entry. A resume that is
// only QUEUED is taken out of the queue, and from the call until the answer the session is held as being woken
// (wakingNow), as StopForComment holds it: the keeper's poll does not queue it again, a click's or a comment's resume is
// refused, and keep-warm leaves it be. After the answer the mark itself keeps them off: the keeper's plan skips a marked
// session, and its re-checks before a queued resume goes out (StillWanted, StillWantedAfterCompaction) refuse one too.
public sealed partial class ClaudeSessions
{
    /// <summary>
    /// Kills every Claude process that runs the session, given its full id and the pid the list gave it (if any), and
    /// answers how many it ended. Nothing by default, so a test that does not hand one in never kills a real process; the
    /// app hands in SessionProcesses.End.
    /// </summary>
    public Func<string, Maybe<int>, int> EndProcesses { get; init; } = (_, _) => 0;

    /// <summary>
    /// Ends a session the paired server runs (remote sessions step 5, part A: HostedActSender.End): the end crosses the
    /// link, and the task's entry is marked once the server answers. Set after construction, because the sender is built
    /// after this; until then, and on a PC with no server, a hosted session cannot be ended from here.
    /// </summary>
    public Func<Guid, TaskSession, Result> EndHosted { get; set; } =
        (_, _) => Result.Failure("This session runs on the other PC, and Deskbar cannot end it from here.");

    /// <summary>
    /// Ends <paramref name="session"/> of task <paramref name="taskId"/> for the user (see the header). The answer is a line
    /// for the thread, which this also writes there; a failure is said in the thread too. Called on the UI thread; the
    /// returned task completes there.
    /// </summary>
    public Task<Result<string>> EndSession(Guid taskId, TaskSession session) => EndSession(taskId, session, forNextRun: false);

    Task<Result<string>> EndSession(Guid taskId, TaskSession session, bool forNextRun)
    {
        // A takeover (ClaudeSessions.EndRun.cs) is Deskbar's act, not the user's: its runner says how it went, once.
        Result<string> Told(Result<string> failure) => forNextRun ? failure : Said(taskId, failure);
        // A session on the paired server (remote sessions step 3) has no process here to stop or kill: the end crosses the
        // link (step 5, part A), and the thread says so now and again once the server has answered (HostedActSender).
        if (session.Hosted)
            return Task.FromResult(EndHosted(taskId, session)
                .Map(() => $"Ending session {session.Id[..Math.Min(8, session.Id.Length)]} on the other PC…")
                .Tap(line => Say(taskId, line))
                .TapError(error => Say(taskId, error)));
        var row = lastLive.TryFirst(agent => agent.SessionId == session.Id);
        var shortId = row.Bind(agent => agent.ShortId).GetValueOrDefault(session.Id[..Math.Min(8, session.Id.Length)]);
        // An interactive session (VS Code, a terminal) is not the daemon's: `claude stop` cannot reach it, the kill does.
        var stops = row.Map(agent => agent.Background).GetValueOrDefault(true);
        var pid = row.Bind(agent => agent.Pid);
        var hadProcess = row.Map(agent => agent.HasProcess).GetValueOrDefault(false);
        // Deskbar's own resume of it is under way (see the header): refused, as StopNow refuses, before anything is stopped.
        if (Waking(session.Id))
        {
            trace?.Invoke($"claude sessions: {session.Id} of task {taskId} not ended, Deskbar is resuming it right now");
            return Task.FromResult(Told(Result.Failure<string>(
                $"Session {shortId} is being resumed by Deskbar right now. End it again in a moment, once it shows as running.")));
        }
        // Held from here until the answer (see the header): out of the queue, and "being woken" so nothing resumes it.
        queue = ImmutableQueue.CreateRange(queue.Where(r => r.Session.Id != session.Id));
        wakingNow = wakingNow.Add(session.Id);
        trace?.Invoke($"claude sessions: ending {session.Id} of task {taskId} for the user (listed {row.HasValue}, process {hadProcess}, stop {stops})");
        return EndRoundFor(session.Id)
            .SelectMany(_ => stops
                ? OffThread(() => cli.Run(["stop", row.HasValue ? shortId : JobShortOf(session.Id)], null, LaunchTimeout))
                : Observable.Return(Result.Success("")))
            // Off the UI thread: reading every claude.exe's command line and killing trees takes a moment.
            .SelectMany(stopped => OffThread(() => Task.FromResult(EndProcesses(session.Id, pid))).Select(killed => (Stopped: stopped, Killed: killed)))
            .Select(ended =>
            {
                // The hold ends with the answer (see the header); from here the mark, if it is set, keeps resumes off.
                wakingNow = wakingNow.Remove(session.Id);
                var at = scheduler.Now.ToLocalTime();
                // The list showed a process and nothing ended it (see the header): a failed `claude stop`, or an
                // interactive session, which only the kill could have ended. Not marked, since it may well still be working.
                if (hadProcess && ended.Killed == 0 && (ended.Stopped.IsFailure || !stops))
                {
                    var why = stops
                        ? ended.Stopped.Error
                        : "its Claude process could not be ended from here. Close the window it runs in, or end Claude there";
                    trace?.Invoke($"claude sessions: {session.Id} was not ended: {why}");
                    return Told(Result.Failure<string>($"Session {shortId} could not be ended: {why}"));
                }
                trace?.Invoke($"claude sessions: {session.Id} ended for the user (stop {(ended.Stopped.IsSuccess ? "ok" : ended.Stopped.Error)}, {ended.Killed} process tree(s) killed)");
                // Whether a run was in flight before this End: only then can the End have ended a recurring task's run.
                var wasRunning = tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { Status: TaskStatus.InProgress };
                return tasks.EndedByUser(taskId, session.Id)
                    // Its comment waiter, if one is left, exits instead of claiming the next comment (as CommentWaker
                    // retires the waiter of a session it stopped). retireWaiter is the app's CommentInbox.Retire.
                    .Tap(() => retireWaiter(session.Id))
                    // A recurring task whose run this ended sleeps until its next run (TaskBoard.RunEndedByUser, Deskbar
                    // task cc981378), so the note says when that is instead of "nothing wakes it".
                    .Map(() => wasRunning && tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { IsBetweenRuns: true, NextRun.HasValue: true } repeating
                        ? $"Session {shortId} ended by you at {at:HH:mm}, which ends this run. The next run starts at {repeating.NextRun.Value.ToLocalTime():HH:mm}."
                        : $"Session {shortId} ended by you at {at:HH:mm}. Nothing wakes it again on its own; Open brings it back.")
                    .Tap(line => { if (!forNextRun) Say(taskId, line); })
                    .TapError(error => { if (!forNextRun) Say(taskId, $"Session {shortId} was stopped, but not marked ended: {error}"); });
            })
            .Catch((Exception e) =>
            {
                // Delivered on the UI thread (OffThread observes there), where wakingNow is kept.
                wakingNow = wakingNow.Remove(session.Id);
                return Observable.Return(Told(Result.Failure<string>($"Session {shortId} could not be ended: {e.Message}")));
            })
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure<string>("Deskbar closed before the session was ended."))
            .ToTask();
    }

    // A failure, said in the task's thread and handed back (as Said does for a click's ClaudeAgent).
    Result<string> Said(Guid taskId, Result<string> failure)
    {
        Say(taskId, failure.Error);
        return failure;
    }
}
