using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>How one of Petre's comments reaches the task's Claude session (CommentWake.Plan).</summary>
public abstract record WakePlan
{
    /// <summary>The session runs: the comment goes into its inbox file, which its waiting Stop hook hands it.</summary>
    public sealed record Inbox(string SessionId) : WakePlan;

    /// <summary>The session does not run: it is resumed in the background with the comment as its message.</summary>
    public sealed record Resume(TaskSession Session) : WakePlan;

    /// <summary>A background session whose waiter has lapsed: stopped by its short id, then resumed with the comment.</summary>
    public sealed record StopThenResume(TaskSession Session, string ShortId) : WakePlan
    {
        /// <summary>
        /// The session's turn was over but a background job of its own still ran (Deskbar task 7137cf83, PlanFor): the stop
        /// ends that job, so the resume tells the session (SessionBriefing.RestartedOverJob). An init property rather than a
        /// third positional one, so every `StopThenResume(var session, var shortId)` pattern keeps working.
        /// </summary>
        public bool EndsJob { get; init; }
    }

    /// <summary>No session can take it; the comment stays in the thread, and Why is said there.</summary>
    public sealed record Nothing(string Why) : WakePlan;

    /// <summary>
    /// A recurring task between runs with no session listed (task 0b78269e, spec
    /// docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, "A run ends"): the comment starts a new run, a fresh
    /// session that reads the thread, as "Wake now" does, instead of reaching an old run's session. The comment is
    /// already in the thread, so it needs carrying nowhere.
    /// </summary>
    public sealed record FreshRun : WakePlan;

    /// <summary>
    /// The user's own comment on a task none of whose sessions can be resumed any more (their transcript is gone, or the
    /// folder they ran in, Deskbar task b3da6664): a new session starts on the task, in its folder, and reads the thread,
    /// comment included (ClaudeStart's join line tells a task that had sessions to read it first). Before this the comment
    /// only got "No session of this task can be resumed" in the thread and nothing woke.
    /// </summary>
    public sealed record StartNew : WakePlan;

    /// <summary>
    /// The task's session is waiting on a question at its start, such as approving the project's MCP servers, and none of
    /// the task's sessions runs (WaitingAtStart.Of, Deskbar-reports #32): nothing is sent, nothing is started or resumed,
    /// and the thread says that the session waits (WaitingAtStart.CommentLine, again after ten minutes). Before this, every comment on such a
    /// task started yet another session into the same question.
    /// </summary>
    public sealed record WaitsAtStart(string SessionId) : WakePlan;

    /// <summary>
    /// Deskbar started a session for the task moments ago (LateListing.HoldsFor) and Claude Code has not listed it yet, and
    /// none of the task's sessions runs (Deskbar task 2d7d202f, LateListing's header): nothing is sent, nothing is started or
    /// resumed, and the thread says a session is on its way (LateListing.CommentLine, again after ten minutes). Before this,
    /// a comment in that gap started yet another session, which was listed late in its turn.
    /// </summary>
    public sealed record NotListedYet(string ShortId) : WakePlan;

    /// <summary>
    /// The session runs on the paired server, or ran there last (TaskSession.Hosted), and that server can take the message
    /// (remote sessions step 5, part A; `toServer` in Plan): it crosses the link as a HostedAct, and the server picks the
    /// road (inbox, resume, stop then resume) with these same rules against its own list of sessions.
    /// </summary>
    public sealed record Server(TaskSession Session) : WakePlan;
}

// A COMMENT WAKES ITS SESSION. Design: docs/superpowers/specs/2026-11-24-task-images-design.md, "PR 2: a comment wakes its
// session"; plan docs/superpowers/plans/2026-11-24-comment-wakes-session.md, whose first section lists what was measured.
//
// Petre asked (2026-11-24) that a comment he posts reach the task's session and WAKE it if it is idle, not wait for its
// next turn. Claude Code's documented hook option `asyncRewake` does that: Deskbar's Stop hook keeps a small waiter running
// after each turn, and when the waiter exits 2 its text becomes a new message and the session takes a turn (measured: in
// under 2 seconds; a waiter that fires mid-turn lands at the next step). So the road depends on the session:
//
//   * listed by `claude agents --json` (running), waiter alive: the comment goes into its inbox; the waiter wakes it.
//   * running, waiter lapsed (idle past the hook's month-long timeout): a background session is stopped and resumed with
//     the comment, because resuming one that runs starts a copy (measured 2026-11-23); a terminal or VS Code session
//     cannot be restarted from outside, so its comment waits in the inbox for its next turn.
//   * not running (closed, rebooted, stopped because its task was Done): resumed with the comment.
//   * listed WITHOUT A PROCESS (ClaudeAgent.HasProcess, task daeaa26c): it is not running, whatever the list says, and
//     its inbox may be read by an orphaned waiter that hands the comment to nobody. A background one is stopped (which
//     takes it off the list; harmless on a session with no process) and resumed with the comment; any other is resumed.
//   * no session with a transcript left: nothing to wake, said in the thread.
//
// ONE comment goes to ONE session: the one a double-click goes to (TaskViews.SessionToGoTo: live first, then the one that
// last wrote on the thread, then the newest joined; SessionRank, Deskbar task 34de1617), among those whose transcript still exists (an ended session without one cannot be resumed) and that /clear did
// not replace (its conversation is over; the session id lives on in the new one).
//
// A RECURRING TASK BETWEEN RUNS is asked first (task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md,
// "A run ends"). Its last run is over and its session stopped, so a comment starts a run straight away (FreshRun), as
// "Wake now" does: a fresh session that reads the thread, comment included, rather than the old run's session resumed
// with it. That is the spec's ruling: every run is a fresh session, never one long-lived session woken again (the
// approach it considered and dropped, whose context grows run after run), and a run learns what was said since the last
// one from the thread (ClaudeStart's scheduled-run line tells it to read the thread first). Only while NO session of the
// task is listed: the last run's session can still be there
// (not yet idle for the keeper's StopAfter, or with Petre's window on it), and then it reads the comment by the usual
// road, since a fresh run beside it would put two sessions on one task. A run in progress or waiting on Petre is not
// between runs and takes the usual road too.
//
// A WAKE THAT MUST NOT START A PROCESS goes to the inbox whatever the road would be (`toInbox`, A5 and C3 of the
// limit-resume fix, 2026-11-28). The caller says which: a message Deskbar itself wrote (the stalled ask, a deploy check, a
// watch nudge, the manager's wake) for a session stopped on a usage limit that has not reset, where a resume only hits
// the limit again and writes two more lines on the task; or, for such a message, every session while the cap on running
// sessions is reached. The woken session reads its inbox at its first Stop, once the keeper resumes it. The user's own
// comment never gets this: his comment is his act, and it resumes as before.
//
// A COMMENT THAT MENTIONS @browser (`chrome`, task 3c321bab, ClaudeMentions) asks for the user's own Chrome, which a CLI
// session has only when it started with --chrome. So an idle background session is stopped and resumed with the comment
// (and --chrome, ClaudeSessions.ResumeWith) even while its waiter is alive, as a lapsed one is. A busy one is never
// stopped (it would lose its turn), and a terminal or VS Code session cannot be restarted from outside: both get the
// inbox, and the comment's note tells the session to fall back to the Playwright browser.
//
// A COMMENT TYPED AS THE SESSION'S PROMPT takes the same road (Deskbar-reports #13; CommentWaker passes `chrome` for it):
// the user's comment that opens with a skill Claude Code runs only when typed (ClaudeSkills.UserOnly) can only reach a
// session by a resume, whose prompt it becomes. CommentWaker keeps it out of the inbox the plan may still answer.
//
// A BIG, COLD SESSION IS COMPACTED BEFORE A COMMENT WAKES IT (task 9368d342, after the 64% limit spike of 2026-11-29). A
// session idle past its cache's life resends its whole conversation on its first call, about $4.80 of the limit's worth
// for one question to a 300K Fable session. The resume roads compact such a session first (ClaudeSessions.ResumeWith, the
// rule in ResumeCompaction), but the inbox road cannot: the session's live waiter hands it the comment as its next turn,
// on the conversation as it is. So a listed, idle, BACKGROUND session that `compactFirst` names (ResumeCompaction.VerdictOf
// says Compact) takes the lapsed waiter's road instead, a stop and a resume with the comment, and the resume compacts it
// first. A terminal or VS Code session is left on the inbox road: stopping it would close Petre's window. Asked last, so
// it never overrides `toInbox` (the cap and the usage limit), and only for the session the comment goes to anyway.
//
// A SESSION THE USER ENDED IS NOT WOKEN (Deskbar-reports #32). End and End all sessions put an end to a session for good
// unless the user opens it again (TaskSession.EndedByUser), so no message reaches one: it is left out of the pick
// (Chosen), and a task with nothing left to wake but sessions the user ended says so and starts nothing. On the report's
// machine every comment on such a task resumed or started yet another session, which is how one task collected eight.
//
// A COMMENT ON A TASK WHOSE SESSIONS ARE ALL GONE STARTS A NEW ONE (Deskbar task b3da6664; Petre, on a task page whose
// only session had expired and whose thread said "No session of this task can be resumed, so the comment was not sent to
// Claude" under his "close this task if it's irrelevant": "commenting should wake it up"). Asked only when the caller says
// the message may start a session (`startsNew`: CommentWaker passes it for the user's own comment, the manager's comment
// since Deskbar-reports #168, and a watch nudge that carries StartsNew; never for Deskbar's other messages), on an open
// task that has had a session (a plain note is not asking Claude), none of which is left to resume. The new session reads the thread first, so the comment needs carrying nowhere, as with
// FreshRun. A recurring task between runs keeps FreshRun, asked before this.
//
// A SESSION WAITING ON A QUESTION AT ITS START IS WAITED FOR (Deskbar-reports #32, WaitingAtStart's header). A `claude --bg`
// session that must first have the project's MCP servers approved (or its folder trusted) is listed with no process and
// never writes a transcript, so the pick below finds nothing to resume, nothing runs, and the user's comment started a new
// session (StartNew), which stopped at the same question: eight sessions on one task on the report's machine. So while
// one of the task's sessions waits at its start (`unbegun`: no transcript at all, and a row `now` calls recent, WaitingAtStart.Of)
// and none runs, every message gets WaitsAtStart: nothing is sent, started or resumed, and the caller says so (again after ten minutes). Asked right after FreshRun (which never
// applies here: that session is listed), so it comes before StartNew and before any resume of an older session, which
// would stop at the same question in the same folder. Left out, `unbegun` says no session waits, as before.
//
// A SESSION STARTED MOMENTS AGO AND NOT LISTED YET IS WAITED FOR TOO (Deskbar task 2d7d202f, LateListing's header). `unlisted`
// is the short id of a session Deskbar started for the task whose claim still holds (ClaudeSessions.Unlisted): it has not
// joined the task, so `task.Sessions` does not show it, and every road below would start or resume a second session beside
// it. While one is coming and none of the task's sessions runs, the plan is NotListedYet. Asked right after WaitsAtStart, for
// the same reason. Left out, nothing is coming, as before.
public static class CommentWake
{
    /// <summary>What the thread says when a message finds only sessions the user ended (Deskbar-reports #32).</summary>
    public const string EndedByUserNote =
        "You ended this task's Claude sessions, so the comment was not sent to Claude. Open one of them, or Start Claude on this, to pick the task up again.";

    /// <summary>
    /// What the thread says when the task's session runs on the paired server (TaskSession.Hosted, remote sessions step 3)
    /// and that server cannot take the comment: its Deskbar is older than step 5, or it was unpaired. A server that can
    /// take it gets the comment instead (WakePlan.Server, `toServer`).
    /// </summary>
    public const string HostedNote =
        "This task's Claude session runs on the other PC, whose Deskbar cannot take comments yet (update it there), so this one was not sent.";

    /// <summary>What the thread says when the task's newest session ran on the paired server and ended, and nothing may start.</summary>
    public const string HostedEndedNote =
        "This task's last Claude session ran on the other PC and has ended, so the comment was not sent. Start Claude on this to go on.";

    public static WakePlan Plan(TaskItem task, IReadOnlyList<ClaudeAgent> listed, Func<TaskSession, bool> hasTranscript, Func<string, bool> waiterLapsed,
        Func<TaskSession, bool>? toInbox = null, bool chrome = false, Func<TaskSession, bool>? compactFirst = null, bool startsNew = false,
        Func<TaskSession, bool>? unbegun = null, DateTimeOffset now = default, Maybe<string> unlisted = default,
        Func<TaskSession, bool>? toServer = null, Func<TaskSession, bool>? serverRuns = null, Func<string, bool>? overJob = null) =>
        // A live session on the paired server holds the task: nothing is resumed or started here beside it. The message goes
        // to the server when it can take it (step 5, part A: `toServer`, HostedActs in the app), and the server picks the road.
        // So does one this PC no longer counts live but its server's latest rows still call running (`serverRuns`, Deskbar
        // task 45474ac2; HostedStarts.Runs in the app): those rows are the truth about the server. The Stop button there is a
        // `claude stop` and a bare resume, and on 2026-12-13 the comment sent ten seconds after one found no live hosted
        // entry here and planned StartNew. The server ignored that start (its record of the task still ran,
        // HostedBook.WantsStart), so the thread said "a new one is starting" while nothing started, and the comment, marked
        // read for the new session to find in the thread, reached nobody. The newest such entry, never one the user ended, and
        // only while its server can take the message (review): rows a server left behind when it was unpaired still say
        // running, and must not turn a comment for a newer session of this PC into the hosted note.
        (task.Sessions.FirstOrDefault(session => session is { Hosted: true, IsLive: true })
            ?? task.Sessions.Where(session => session is { Hosted: true, EndedByUser: false, Replaced: false, Moved: false }
                    && serverRuns?.Invoke(session) == true && toServer?.Invoke(session) == true)
                .MaxBy(session => session.Joined)) is { } live
            ? toServer?.Invoke(live) == true ? new WakePlan.Server(live) : new WakePlan.Nothing(HostedNote)
        // The newest session ran on the server and ended: the work since lives there, so an older session of this PC is not
        // the one to wake (review of PR C, finding 6). While the server still keeps its record, it resumes the session with
        // the message there (step 5: `toServer` says so only for a session its rows still name, not one the user ended);
        // otherwise a new start goes the setting's way (HostedStarts) where one may.
        : task.Sessions.MaxBy(session => session.Joined) is { Hosted: true } newest
            ? !newest.EndedByUser && toServer?.Invoke(newest) == true ? new WakePlan.Server(newest)
                : startsNew && task.IsOpen ? new WakePlan.StartNew() : new WakePlan.Nothing(HostedEndedNote)
        // A task that shows only Deskbar's alert about a run that did not start is between runs too (Deskbar task 91dbb922).
        : (task.IsBetweenRuns || RecurringRuns.WithoutAlert(task, now).IsBetweenRuns) && !task.Sessions.Any(session => listed.Any(agent => agent.SessionId == session.Id))
            ? new WakePlan.FreshRun()
            // A session waiting on a question at its start, and none running (see the header, Deskbar-reports #32).
            : unbegun is not null && WaitingAtStart.Of(task, listed, unbegun, now) is { HasValue: true } waiting
                ? new WakePlan.WaitsAtStart(waiting.Value.Id)
            // A session started moments ago and not listed yet, and none running (see the header, task 2d7d202f).
            : unlisted.HasValue && !task.Sessions.Any(session => !session.Replaced && !session.Moved
                  && listed.Any(agent => agent.SessionId == session.Id && agent.HasProcess))
                ? new WakePlan.NotListedYet(unlisted.Value)
            // Nothing left to wake but sessions the user ended (see the header, Deskbar-reports #32): nothing starts.
            : task.Sessions.Any(session => session.EndedByUser) && Chosen(task.Sessions, hasTranscript, task.Comments).HasNoValue
                ? new WakePlan.Nothing(EndedByUserNote)
            // No session left to resume, and a message that may start one (see the header, task b3da6664): a new session.
            // Never beside a session that still runs (review): a session whose worktree was removed under it counts as not
            // resumable (hasTranscript asks for its folder too), yet it may be alive, idle with a live waiter or open in
            // VS Code, and a second session would then work the task beside it.
            : startsNew && task.IsOpen && task.Sessions.Count > 0 && Chosen(task.Sessions, hasTranscript, task.Comments).HasNoValue
              && !task.Sessions.Any(session => !session.Replaced && !session.Moved && listed.Any(agent => agent.SessionId == session.Id && agent.HasProcess))
                ? new WakePlan.StartNew()
            : PlanFor(task.Sessions, listed, hasTranscript, waiterLapsed, toInbox, chrome, compactFirst, task.Comments, overJob);

    /// <summary>
    /// The same roads for sessions that belong to no task: the manager's one session, which Deskbar's event wakes reach
    /// this way (ManagerActions.Tick; docs/superpowers/specs/2026-11-25-manager-event-wakes-design.md).
    /// </summary>
    // `comments`: the task's thread, so that among live sessions the one that last wrote on it (asked the question being
    // answered) takes the comment rather than a session that joined later (SessionRank, Deskbar task 34de1617). None, as for
    // the manager, ranks by the newest joined alone, as before.
    public static WakePlan PlanFor(IReadOnlyList<TaskSession> sessions, IReadOnlyList<ClaudeAgent> listed, Func<TaskSession, bool> hasTranscript,
        Func<string, bool> waiterLapsed, Func<TaskSession, bool>? toInbox = null, bool chrome = false, Func<TaskSession, bool>? compactFirst = null,
        IReadOnlyList<TaskComment>? comments = null, Func<string, bool>? overJob = null) =>
        Chosen(sessions, hasTranscript, comments) is not { HasValue: true } chosen
            ? new WakePlan.Nothing("No session of this task can be resumed, so the comment was not sent to Claude.")
            : toInbox?.Invoke(chosen.Value) == true
                ? new WakePlan.Inbox(chosen.Value.Id)
            : listed.TryFirst(agent => agent.SessionId == chosen.Value.Id) is not { HasValue: true } running
                ? new WakePlan.Resume(chosen.Value)
                : !running.Value.HasProcess
                    ? running.Value is { Background: true, ShortId: { HasValue: true } noProcessId }
                        ? new WakePlan.StopThenResume(chosen.Value, noProcessId.Value)
                        : new WakePlan.Resume(chosen.Value)
                // Never a busy one (final review, I3): stopping it would kill the turn it is in; the waiter its turn's Stop starts
                // finds the inbox at once. Nor one blocked on a prompt (task 1e8c8b98): `claude agents` reports a session that
                // waits on a permission question or a dialog as "waiting", not busy, with state "blocked", and a stop would
                // throw the user's question away mid-turn. The manager asks since that task, and a page message or an event
                // wake reaching it while its card is up must wait in the inbox for the turn's end like any other.
                // A comment with @browser restarts an idle background session even with a live waiter (`chrome` above).
                // A big, cold one too (task 9368d342, see the header): its resume compacts it before the comment reaches it.
                // compactFirst is asked last, since it reads the transcript's tail.
                : running.Value is { Background: true, Busy: false, ShortId: { HasValue: true } shortId }
                    && !running.Value.WaitsOnPrompt
                    && (waiterLapsed(chosen.Value.Id) || chrome || compactFirst?.Invoke(chosen.Value) == true)
                    ? new WakePlan.StopThenResume(chosen.Value, shortId.Value)
                // ITS TURN IS OVER BUT ITS OWN JOB RUNS, AND NO WAITER LISTENS (Deskbar task 7137cf83; the hosting PC's twin is
                // HostedSessionActs' jobOnly, task 9bb5abef). `claude agents` keeps a background session "busy" while a Bash it
                // left running with run_in_background, or a Monitor, goes on after its turn ended, with state "done" or
                // "blocked" (ClaudeAgent.TurnOver). The rule above takes only a row that is not busy, so such a session went to
                // the inbox, where nobody reads until the job ends and that turn's Stop registers a waiter. On 2026-12-18 a
                // requester's session on intra-db#12 ended its turn with `sleep 540` in the background: the reply on the issue
                // and the user's "so" both waited behind it for the whole nine minutes. Its turn is over, so there is no turn
                // to spare: it is stopped and resumed with the message, and EndsJob has the resume say the job ended. Only with
                // the waiter lapsed: a live waiter takes the message at once, job or no job (measured 2026-12-18 on CLI
                // 2.1.352: an asyncRewake Stop hook that exited 2 while the session's `sleep 120` ran started a turn at once).
                // Not for @browser or a cold compaction, which would kill the job for what a live waiter can carry.
                // OPT-IN, BY THE CALLER'S `overJob` (review of the branch): only CommentWaker asks, for a session whose own Stop
                // hook came after its last prompt (ClaudeRunning.TurnEndedByHook). The list is up to 15 s old, and a job's end
                // is exactly what starts a turn by itself, so busy/done in the list alone could stop that new turn; nor does
                // a turn that ended with no Stop hook (an API error, the usage limit) qualify. The manager (ManagerSession.Road)
                // and the hosting PC (HostedSessionActs' jobOnly, which runs first) do not ask: the manager's Monitor on CI
                // must not end for an event wake its inbox can carry.
                : running.Value is { Background: true, Busy: true, TurnOver: true, ShortId: { HasValue: true } jobShortId }
                    && !running.Value.WaitsOnPrompt
                    && waiterLapsed(chosen.Value.Id)
                    && overJob?.Invoke(chosen.Value.Id) == true
                    ? new WakePlan.StopThenResume(chosen.Value, jobShortId.Value) { EndsJob = true }
                    : new WakePlan.Inbox(chosen.Value.Id);

    /// <summary>
    /// The session a message to these sessions goes to (PlanFor's pick, SessionRank): not replaced, not ended by the user
    /// (Deskbar-reports #32), not moved to another task (TaskSession.Moved, Deskbar task 7aeaa377: it works there now, and
    /// this task's comment would land in that other work), with a transcript, live
    /// first, then the last to write on the thread, then the newest joined. CommentWaker asks it too, to judge the session a
    /// waiting message will reach (a typed comment's, TypedDue; a held one's, Released) rather than any of the task's.
    /// </summary>
    public static Maybe<TaskSession> Chosen(IReadOnlyList<TaskSession> sessions, Func<TaskSession, bool> hasTranscript,
        IReadOnlyList<TaskComment>? comments = null) =>
        sessions.Where(s => !s.Replaced && !s.EndedByUser && !s.Moved && !s.Hosted && hasTranscript(s)).OrderByDescending(s => s.IsLive).ThenByLastWord(comments ?? []).TryFirst();
}
