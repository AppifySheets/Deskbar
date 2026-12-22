using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// DECIDING WHICH CLAUDE SESSIONS TO WAKE, AND WHICH FINISHED ONES TO STOP (Stops, below). Design: docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md,
// "Keeping open tasks running"; measurements: docs/superpowers/notes/2026-11-23-claude-background-probes.md.
//
// THE RULE. An open task (Backlog, In progress or Waiting on you) whose latest session `claude agents --json` does not
// list is resumed. Done and Closed tasks never are. Petre's words: "if a session has ended and done its work, i will
// mark the task as done". So a finished session on a task that is still open is not a finished task: until he says
// Done, the task is meant to be running, and a session that has gone missing is woken.
//
// ONLY WORK THAT WAS CUT OFF (task 5c939199, 2026-11-30). The rule above woke every missing session, finished or not, with
// a bare resume when its last turn had ended normally. Such a resume runs no turn: it only brings the session back idle
// into Claude Code's daemon, about 350 MB each, where it waits for a reply that may be hours away (54 sessions listed, 7
// busy, on 11-30). Petre: "it would be best to not have running sessions attached to 100 tasks". So now only a session
// whose last turn was CUT OFF (killed mid-work) or stopped on a usage limit is resumed, with the continue message. One that
// finished its turn (waiting on Petre, a merge, CI) stays ended, its task stays open where it is, and whatever needs the
// session later wakes it then: Petre's comment, the merge or deploy watch, the stalled ask and the manager's comment all go
// on the comment roads, which resume an ended session (CommentWake). Opening the task resumes it too (ClaudeTaskActions).
//
// WHY ONLY SESSIONS THE LIST DOES NOT SHOW. Claude Code's own daemon restarts a session that crashed mid-turn by itself
// and sends it a continue (Task 1 note), so a session that is listed is either working, or idle and attachable, and
// either way not ours to touch. Resuming a listed session would start a COPY with a new id (measured). What the daemon
// cannot cover is the daemon being gone: a reboot, a sign-out, a killed daemon or a closed VS Code session. Those leave
// sessions missing from the list, and after the grace below that is the only case left for the keeper.
//
// THIS IS A PURE FUNCTION. It takes the board, the list, a ledger of resumes already made, and two questions it cannot
// answer without touching files (does the transcript still exist, was the last turn cut off), and returns steps.
// Nothing here starts a process or reads a clock ("now" comes in); Task 8 executes the steps, one at a time,
// <see cref="Spacing"/> apart, and records each resume in the ledger.
//
// THE STEPS, per task, for its latest session (the one with the greatest Joined):
//   * any of the task's sessions listed: nothing, ever (final review, item 9).
//   * replaced by /clear (Ruling 19): nothing, ever.
//   * missing from the list for less than <see cref="Settle"/> (Ruling 18): nothing yet.
//   * resumed within <see cref="Grace"/>: nothing. The list may not show the woken session yet, or shows it busy while
//     it is idle (measured, up to 30 s), and a second resume would start a copy.
//   * no folder: a give-up, since `claude --bg --resume` runs in a folder and there is none to run it in.
//   * transcript gone: a give-up; Claude Code keeps sessions 30 days.
//   * already resumed <see cref="MaxResumesInWindow"/> times within <see cref="LoopWindow"/>: a give-up. A session that
//     ends again straight after waking is crashing, and waking it forever helps nobody. A resume the usage limit answered
//     within ResumeLedger.LimitHitWithin is not a crash and does not count (ResumeLedger.Counted): the session waits for
//     the new error's reset instead.
//   * last turn died on a usage limit that has not reset yet (task daeaa26c): nothing yet, see LimitMargin.
//   * last turn died on a dead Claude login (task f106a9d2, ClaudeLogin): nothing until the usage probe answers after it.
//   * last turn finished, not cut off and not on a usage limit (task 5c939199): nothing, see ONLY WORK THAT WAS CUT OFF.
//   * otherwise a resume, with the continue message (or the limit's, after a usage limit).
//
// THE ONE CASE WHERE A LISTED SESSION IS TOUCHED (task daeaa26c, 2026-11-26). A session whose turn died on the usage
// limit stays in the list, idle, and nothing ever wakes it: the daemon does not, since nothing crashed, and Deskbar's
// comment waiter is not running, since a turn that ends on an API error runs no Stop hook (ClaudeTranscript.LastTurnError).
// Petre: "it was dead and waiting for limits". So once the limit has reset, the latest session of an open task that is
// listed as an idle BACKGROUND session and whose transcript still ends on that limit is restarted: `claude stop`, then
// the same resume with the continue message (KeeperStep.Resume.StopFirst). Resuming it without the stop would start a
// copy (measured 2026-11-23); the stop keeps the conversation. An interactive one (a VS Code panel, a terminal) is
// Petre's window and cannot be restarted from outside, so it is only shown as stopped (ClaudeSessions.NoteLimits).
// A give-up is said ONCE and is STICKY: the board shows it as the task waiting on Petre with the reason as its question,
// and a task in that state gets no step at all (no repeat, and no resume either, even after the loop window has passed
// and the ledger's count has fallen). It stays that way until Petre acts on it. The caller (Task 8) must call
// ResumeLedger.Forget(sessionId) when a give-up question is answered or the task otherwise leaves
// WaitingOnYou-with-that-question; otherwise, inside the loop window, the ledger would still hold the old resumes and
// the next poll would give up again at once and overwrite his action.
//
// A RECURRING TASK BETWEEN RUNS IS NEVER WOKEN (task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md,
// "A run ends"). Its `task done` puts it back in Backlog, snoozed until the next run, so to the rule above it looks like
// an open task whose session has gone missing. Resuming it would bring every finished run back two minutes later as an
// idle session, and the next occurrence, which skips while a session of the task is listed, would then skip for good.
// So TaskItem.IsBetweenRuns (a repeat, open, Backlog or Done) gets no step at all: no resume, no restart, no give-up.
// The next run is a FRESH session that the schedule starts. A run that died without marking done is InProgress (or
// waits on Petre), so it is not between runs and is resumed like any open task's session.
//
// NOR IS ONE WAITING ON ITS OWN REPEAT QUESTION (task 0b78269e, final review, item 1). When a run cannot start, the task
// waits on Petre with RecurringRuns.FolderGoneQuestion or StartFailedQuestion. That waiting is about the run that never
// began, not about the last run's session, which had finished; resuming (or restarting) that session would revive an
// old run behind his back. So such a task is treated like a give-up (RepeatAsked below): no resume, no restart, no
// give-up, until setting the repeat again (or turning it off) answers the question. A recurring run waiting on a question
// of its OWN session is still resumed like any open task's.
//
// A session id on two tasks is resumed once, for the task that comes first in the ordering. Listed sessions that no
// task knows (open or closed, any entry) are adopted: one step each.
//
// THE ORDER. Resume and give-up steps first, Waiting on you tasks before In progress before Backlog, within a status the
// tasks marked important first (C3 of the limit-resume fix: with the cap on running sessions only so many go at once, so
// the order decides which wait), then the most recently updated, so the session a person is waiting on to answer comes
// back first. Adopts follow, in the list's order. QueueOrder is the same order, for the app's queue, with what each wake
// costs (pacing step 4, ReloadSpread) between importance and the tiebreak: a start first, then warm sessions before cold
// ones and small conversations before big ones.
public static class SessionKeeper
{
    /// <summary>
    /// Whether a listed session no task knows may be made a task (the app's Adopt step, once it has been listed for
    /// ClaudeSessions.AdoptAfter): not a throwaway, and either heard from as attended or a background session that a
    /// process runs.
    /// </summary>
    // EVERY BACKGROUND CLAUDE GOES ON THE TASKS, WHOEVER STARTED IT (task a1ebbf15: "have deskbar pick up all background
    // claude processes and put on the tasks, even if they were not started by deskbar").
    //
    // Before, only `heardAttended` counted (Ruling 17): the hooks' SessionStart or UserPromptSubmit since Deskbar started,
    // kept in memory only (TaskService.HeardAttended). That ruling guards against `claude -p` runs, which `claude agents`
    // listed as "interactive" (measured 2026-11-23), so the list alone would have adopted every scripted call. But it also
    // left out every background session whose SessionStart Deskbar did not hear, and nothing asked again: measured
    // 2026-11-29, session d60bfab8 "Deskbar: show usage limits", which the manager started while Deskbar was closed, ran
    // for five hours after Deskbar came back and never got a task. A Deskbar update restarts the app on every merge, so any
    // background session started by hand before one is in the same place.
    //
    // A BACKGROUND row cannot be a `claude -p` run: its kind is "background" only for a `claude --bg` job (a scripted run
    // is "interactive", or not listed at all: a `claude -p --resume ... /compact` running on 2026-11-29 was not in the
    // list). So a background row whose process runs (HasProcess, the row has a pid) is someone's background job and is
    // adopted without the hooks' word. One with NO process is not: Claude Code goes on listing a finished background
    // session for days (ClaudeAgent.HasProcess), and adopting those would raise old, finished work as new tasks, and the
    // keeper would then resume them. An interactive row still needs the hooks' word, as before.
    //
    // A THROWAWAY (a session in the temp folder or a job's tmp folder, ThrowawayFolder; task 98a6378a) is never adopted,
    // either way: probes are background sessions too. The manager never reaches here (ClaudeSessions.KeeperView).
    //
    // NOR, WITHOUT THE HOOKS' WORD, A SESSION NAMED AFTER ONE OF DESKBAR'S OWN PROMPTS (SessionBriefing.IsDeskbarPrompt;
    // review of this change). Resuming a session that is still listed starts a COPY with a new id, named after the
    // message it was resumed with, and that copy belongs to the task whose session was resumed, not to a new one. While
    // Deskbar runs it hears the copy's hooks and the copy joins its task; across a Deskbar restart (every merge releases)
    // those hooks went to nobody, and adopting the copy would raise a duplicate In progress task beside the real one.
    // Such a session was started by Deskbar, so leaving it out is no loss for the rule above.
    //
    // WITH ONLY DESKBAR'S OWN SESSIONS ON THE TASKS (ownOnly, AppState.ClaudeOwnSessionsOnlyInEffect; task 00cf2ab1; a user,
    // 2026-12-08: "ignore session which are started in vs code, only show tasks which are started by deskbar"), the hooks'
    // word counts for a BACKGROUND session only: `heardAttended` says a person is at the session, which a session opened in
    // VS Code or a terminal (kind "interactive") always is, and the hooks leave such a session unmarked (RemoteControl.
    // IsLeftOut) once the box is ticked. But one heard as attended just before the box was ticked is still in memory, and
    // would be adopted two minutes later, so the word is ignored for it here too. The second clause (a background session a
    // process runs, task a1ebbf15) is NOT touched: a background session is one Deskbar started or resumed, or one the user
    // started with `claude --bg`, and the owner's rule above stays for it. Off, nothing differs.
    public static bool Adoptable(ClaudeAgent agent, bool heardAttended, bool throwaway, bool ownOnly) =>
        !throwaway && (heardAttended && (!ownOnly || agent.Background)
            || agent is { Background: true, HasProcess: true } && !SessionBriefing.IsDeskbarPrompt(agent.Name));

    /// <summary>
    /// The message a session whose last turn was cut off is resumed with, exactly (Global Constraints). It mirrors what
    /// Claude Code's own daemon sends a session it restarts after a crash (Task 1 note). Here in Core, not in the app's
    /// ClaudeSessions that sends it, so the prompt hook can tell it from Petre's own message (RepliedTasks, task 8bd18246).
    /// </summary>
    public const string ContinueMessage = "Continue from where you left off. Note: this session was resumed by Deskbar after it stopped.";

    /// <summary>
    /// The message a session stopped on the usage limit is resumed with (KeeperStep.Resume.AfterLimit, task e948b383).
    /// The bare ContinueMessage left the limit's own words ("resets 2:10pm") standing in the conversation, and a session
    /// woken early on them waited for that time by itself (session a8c3dd64, 2026-11-28): so it says the limit is over.
    /// </summary>
    public const string LimitContinueMessage =
        "Continue from where you left off. Note: this session was resumed by Deskbar after it stopped on the usage limit. "
        + "The limit is over now, so do " + UsageLimitSigns.ToldMarker + ": carry on with your task.";

    /// <summary>
    /// The message a session stopped on a dead Claude login is resumed with once the login works again
    /// (KeeperStep.Resume.AfterLogin, task f106a9d2). Its transcript ends on Claude Code's "Login expired · Please run
    /// /login", which a session woken with the bare ContinueMessage could take as something it must still ask Petre to do.
    /// </summary>
    public const string LoginContinueMessage =
        "Continue from where you left off. Note: this session was resumed by Deskbar after it stopped because Claude Code's "
        + "login had expired. The login works again now: carry on with your task.";

    /// <summary>
    /// The words both resume messages open with (<see cref="ContinueMessage"/> and <see cref="LimitContinueMessage"/>), so
    /// the prompt hook knows them for Deskbar's (SessionBriefing.DeliveredByDeskbar) and `task new` refuses them as a title.
    /// </summary>
    public const string ResumeOpening = "Continue from where you left off. Note: this session was resumed by Deskbar";

    // THE RESUME NAMES ITS TASK (B1 of the limit-resume fix, 2026-11-28). `claude --bg --resume <id> <message>` often
    // brings the conversation up under a NEW session id (Claude Code's SessionStart source "fork"; the new transcript is a
    // copy re-stamped with the new id). Deskbar's hook then found no task for the new id, the briefing told the copy to
    // create one, and it did, with the same title or with the resume message itself as its title (seven tasks that day were
    // titled "Continue from where you left off..."). Measured: 81 of the 158 conversations written that day existed under
    // two or more session ids, up to 17. So the message the keeper sends ends with a line naming the task by its full id,
    // which the prompt hook reads back (SessionBriefing.TaskNamedIn) to join a copy to its original's task before its turn.

    /// <summary>The line every message of Deskbar's to a resumed session ends with: the task it works on, by its full id.</summary>
    public static string TaskLine(Guid taskId) => $"Your Deskbar task is {taskId}.";

    /// <summary>
    /// The message the keeper resumes a session of <paramref name="taskId"/> with: <see cref="LimitContinueMessage"/> after
    /// a usage limit, else <see cref="ContinueMessage"/>, then <see cref="TaskLine"/> (see the comment above).
    /// </summary>
    public static string Continue(Guid taskId, bool afterLimit, bool afterLogin = false) =>
        (afterLogin ? LoginContinueMessage : afterLimit ? LimitContinueMessage : ContinueMessage) + "\n" + TaskLine(taskId);

    /// <summary>
    /// What a session holding itself on a limit its own replies prove gone is told (UsageLimitSigns.HeldAfterLift). It
    /// carries UsageLimitSigns.ToldMarker, so once it is in the transcript the session counts as told.
    /// </summary>
    public const string HeldNudge =
        "The usage limit you stopped on is over: your requests have been answered since. Do " + UsageLimitSigns.ToldMarker
        + "; carry on with your task now.";

    /// <summary>Within this long of a resume the session is left alone, whatever the list says.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    /// <summary>The window in which resumes are counted for the loop guard.</summary>
    public static readonly TimeSpan LoopWindow = TimeSpan.FromMinutes(10);

    /// <summary>Resumes within <see cref="LoopWindow"/> after which the next is a give-up.</summary>
    public const int MaxResumesInWindow = 3;

    /// <summary>The pause Task 8 leaves between two resumes, so a first poll after a reboot does not wake all at once.</summary>
    public static readonly TimeSpan Spacing = TimeSpan.FromSeconds(5);

    public const string LoopGaveUp =
        "Deskbar stopped resuming this session: it ended again straight after 3 resumes in 10 minutes.";

    public const string TranscriptGone =
        "Claude Code no longer has this session's transcript (it keeps sessions for 30 days), so it cannot be resumed.";

    public const string NoFolder =
        "Deskbar cannot resume this session: Claude Code never said which folder it ran in.";

    // Asked by Task 8 (ClaudeSessions), not by Plan: `claude --bg --resume` itself failed, for example in a folder Claude
    // Code was never told to trust or with `claude` missing. Claude's own message goes into the thread as a comment and
    // this is the question. Sticky like the three above, so a resume that cannot work is tried once, never on a timer
    // (Review Focus 4: one clear message, no retry loop), until Petre acts on the task.
    public const string ResumeFailed =
        "Deskbar could not resume this session. Claude Code's message is in this task's thread.";

    /// <summary>
    /// How long a session must have been missing from the list before the keeper does anything about it (Ruling 18),
    /// and so also how long after Deskbar starts before the first resume: a session never seen since then counts as
    /// missing since then. VS Code restores its Claude panels after a restart and reloads them after an update or a
    /// window reload, and each brings its session back BY ITSELF a little later; resuming in that gap would start a
    /// background copy beside the one VS Code is about to open. Two minutes covers that and costs a reboot's resumes
    /// two minutes.
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long after a usage limit's reset moment a session stopped on it is woken (task daeaa26c). The moment comes
    /// from the API's own answer, but the clock that answered is not this one, and a wake a few seconds early only hits
    /// the limit again and costs a loop-guard resume.
    /// </summary>
    public static readonly TimeSpan LimitMargin = TimeSpan.FromMinutes(2);

    /// <summary>When a session stopped on a usage limit may be woken: its reset moment plus <see cref="LimitMargin"/>.</summary>
    public static DateTimeOffset WakeAfterLimit(DateTimeOffset resetsAt) => resetsAt + LimitMargin;

    /// <param name="absentSince">
    /// Since when a session has been missing from every list that could be read (Ruling 18; ClaudeSessions keeps it).
    /// A session gets no step at all until <see cref="Settle"/> has passed since then. Left out, every session counts as
    /// long gone, which is what the tests of the other rules want.
    /// </param>
    /// <param name="limitedUntil">
    /// When the session's last turn died on a usage limit, that error (ClaudeTranscript.LastTurnError, with its reset
    /// moment); None otherwise, and None for an error that names no reset. Left out, no session is limited.
    /// </param>
    /// <param name="limitLifted">
    /// The latest moment any transcript shows the API answering outside the usage limit (LimitSigns.Lifted, task
    /// e948b383). A session whose limit error is older than that is woken now, before the reset its error named: Petre
    /// lifted the limit early. Left out, only the reset moment wakes.
    /// </param>
    /// <param name="loginBack">
    /// The usage probe's latest good answer (task f106a9d2, ClaudeLogin): a session whose last turn ended on a dead login
    /// (TurnError.Login, passed through <paramref name="limitedUntil"/> like a limit error) is woken once this is later
    /// than its error, and never before. Left out, a login stop is never woken.
    /// </param>
    public static IReadOnlyList<KeeperStep> Plan(
        TaskBoard board,
        IReadOnlyCollection<ClaudeAgent> live,
        ResumeLedger ledger,
        Func<TaskSession, bool> transcriptExists,
        Func<TaskSession, bool> cutOff,
        DateTimeOffset now,
        Func<string, DateTimeOffset>? absentSince = null,
        Func<TaskSession, Maybe<TurnError>>? limitedUntil = null,
        Maybe<DateTimeOffset> limitLifted = default,
        Maybe<DateTimeOffset> loginBack = default)
    {
        var listed = live.Select(agent => agent.SessionId).ToHashSet();
        var missingSince = absentSince ?? (_ => DateTimeOffset.MinValue);
        var limited = limitedUntil ?? (_ => Maybe<TurnError>.None);

        var resumes = board.Tasks
            .Where(task => task.IsClaudes && task.Status is TaskStatus.Backlog or TaskStatus.InProgress or TaskStatus.WaitingOnYou)
            // A recurring task between runs is never woken (task 0b78269e, see the header): its last run is over. Nor is one
            // waiting on its own repeat question: the run it asks about never started (final review, item 1).
            .Where(task => !LeftAlone(task))
            // A task with ANY of its sessions listed is running (final review, item 9). The latest by Joined is not
            // always the one alive: a resumed or rejoined older entry, or a second session started on the task, can be
            // listed while the latest has ended, and waking the ended one would put two sessions on one task.
            .Where(task => !task.Sessions.Any(session => listed.Contains(session.Id)))
            .OrderBy(task => StatusRank(task.Status))
            .ThenByDescending(task => task.Important)
            .ThenByDescending(task => task.UpdatedAt)
            .Select(task => (Task: task, Session: task.Sessions.MaxBy(session => session.Joined)!))
            // Not a task whose latest entry is one its session left for another task (TaskSession.Moved, Deskbar task
            // 7aeaa377): that task's own keeping covers the session. Dropped BEFORE one task per session is kept below,
            // or the task it left could win that pick and the task it is on would never be resumed (review of the branch).
            .Where(pair => !pair.Session.Moved)
            // A session on two tasks belongs to the first in the ordering; the later task is not looked at.
            .DistinctBy(pair => pair.Session.Id)
            // /clear ended that conversation for good (Ruling 19): never resumed, and no give-up either, since nothing
            // went wrong. The fresh session that followed joins the task by its own hook. Nor one the user ended with End
            // (TaskSession.EndedByUser, Deskbar-reports #32): ending it was his act, and only his Open brings it back.
            .Where(pair => !pair.Session.Replaced && !pair.Session.EndedByUser)
            // Nor one on the paired server (TaskSession.Hosted, remote sessions step 3): it is never in this PC's list,
            // and resuming it here would start a second copy on the wrong PC.
            .Where(pair => !pair.Session.Hosted)
            // Ruling 18: missing for less than Settle, it may still come back by itself.
            .Where(pair => now - missingSince(pair.Session.Id) >= Settle)
            .Select(pair => StepFor(pair.Task, pair.Session, ledger, transcriptExists, cutOff, limited, limitLifted, loginBack, now))
            .Where(step => step.HasValue)
            .Select(step => step.Value);

        // The listed session stopped on a usage limit that has since reset (see the header): stopped, then resumed. Only
        // the task's LATEST session, and only when it is the one listed: an older session listed beside an ended latest
        // one is left alone, as the rule above leaves it.
        var restarts = board.Tasks
            .Where(task => task.IsClaudes && task.Status is TaskStatus.Backlog or TaskStatus.InProgress or TaskStatus.WaitingOnYou)
            // Nor restarted: a restart is a resume with a stop before it (task 0b78269e).
            .Where(task => !LeftAlone(task))
            .Where(task => task.Sessions.Count > 0)
            .OrderBy(task => StatusRank(task.Status))
            .ThenByDescending(task => task.Important)
            .ThenByDescending(task => task.UpdatedAt)
            .Select(task => (Task: task, Session: task.Sessions.MaxBy(session => session.Joined)!))
            .Where(pair => !pair.Session.Replaced && !pair.Session.EndedByUser && !pair.Session.Moved && !pair.Session.Hosted)
            .Select(pair => (pair.Task, pair.Session, Agent: live.FirstOrDefault(agent => agent.SessionId == pair.Session.Id)))
            .Where(triple => triple.Agent is { Background: true, Busy: false, ShortId.HasValue: true })
            .DistinctBy(triple => triple.Session.Id)
            .Select(triple => RestartFor(triple.Task, triple.Session, triple.Agent!, ledger, limited, limitLifted, loginBack, now))
            .Where(step => step.HasValue)
            .Select(step => step.Value);

        // Every session id any task holds, closed tasks included: a closed task's session is not a stranger.
        // So is one that stood down on a task for its holder (TaskItem.HandedOver, Deskbar task dc117467): it still runs,
        // and adopted it would become a task of its own.
        var known = board.Tasks.SelectMany(task => task.Sessions.Concat(task.HandedOver)).Select(session => session.Id).ToHashSet();

        var adopts = live
            .DistinctBy(agent => agent.SessionId)
            .Where(agent => !known.Contains(agent.SessionId))
            .Select(agent => (KeeperStep)new KeeperStep.Adopt(agent));

        return resumes.Concat(restarts).Concat(adopts).ToList();
    }

    /// <summary>
    /// How long a finished task's background session must have sat idle, in every list read meanwhile, before
    /// <see cref="Stops"/> names it. One idle read is not enough: a session that has just called `task done` is still
    /// finishing its turn, and between two tool calls a list can catch it idle for a moment.
    /// </summary>
    public static readonly TimeSpan StopAfter = TimeSpan.FromMinutes(1);

    // STOPPING FINISHED SESSIONS (task 87f899ad, 2026-11-23). Petre: "i want to not have a stagnant session", "i don't
    // want to stop sessions that are asking for my feedback, only those that have been finished". A background session
    // stays in Claude Code's daemon until a reboot, about 350 MB a session (measured: 14 sessions, 4.8 GB), and before
    // this nothing ever ended one. "Finished" is the task's word, not the CLI's: the task is Done (the session said
    // `task done`, or Petre marked it) or Closed. A task waiting on Petre is not finished, so a session asking for his
    // feedback is never stopped, and neither is any session of an open task.
    //
    // `claude stop <id>` keeps the conversation (measured 2026-11-23): the session leaves `claude agents --json`, a second
    // stop is harmless, and `claude --bg --resume <id>` brings it back under the same id, idle, without calling the
    // model. So nothing is lost: going to the task resumes it (ClaudeTaskActions), and moving the task back to an open
    // status lets the keeper's Plan resume it like any other open task's session.
    //
    // A session is named only when ALL of these hold:
    //   * one of a Done or Closed task's sessions, and no open task holds the same session id;
    //   * listed as a BACKGROUND session: an interactive one (VS Code, a terminal) is Petre's window, and `claude stop`
    //     only knows background ones anyway;
    //   * idle, and idle in every read for <see cref="StopAfter"/> (<paramref name="idleSince"/>);
    //   * for a DONE task, no window of Deskbar's is attached to it (<paramref name="windowOpen"/>): stopping it would
    //     close the window under Petre while he reads the answer of a Done task he opened (a session marks its own task
    //     Done, often with its report still on screen). Once he closes the window it is stopped.
    //     A CLOSED task's session is stopped window or not, and its window goes with it (task 8556944b, Petre: "can a
    //     claude session window close on its own when a task has been closed?"). Only Petre closes a task, so the close
    //     is his "finished with this", unlike Done. Nothing here closes the window: `claude stop` does, by ending the
    //     `claude attach` the window runs (measured 2026-11-25: a window opened as ClaudeStart.AttachWindow opens one,
    //     on a session stopped while idle, was gone 2 to 4 seconds after the stop). The conversation is kept, and opening
    //     the task again resumes it, so the stop loses nothing. Still only once idle for StopAfter: a turn in flight
    //     finishes first.
    //     "Idle" for a CLOSED task means its turn is over (ClaudeAgent.TurnOver, <paramref name="turnOverSince"/>), not
    //     that the list says idle (task 607af1db). A session that ended its turn with a background job still running,
    //     a Monitor watching a pull request or a Bash left in the background, is listed busy until the job ends, and a
    //     job that never ends kept a Closed task's session alive for good. The close is Petre's "finished with this",
    //     so the job goes with the session. A DONE task's session still waits for the list to say idle: its job may be
    //     the last of its work (a watch it means to see through), and when the job ends the session's next turn ends
    //     idle and is stopped then.
    // A session on two finished tasks is named once, for the first.
    //
    // A RECURRING TASK BETWEEN RUNS counts as finished here too (task 0b78269e, spec
    // docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, "A run ends": "a finished run leaves nothing running").
    // Its run said `task done`, which put the task back in Backlog to sleep until the next run, so without this its
    // session would sit in the daemon until the reboot and the next occurrence would skip while it is listed. It takes
    // the DONE road, not the Closed one: idle in every read for StopAfter, and never while a Deskbar window is attached
    // (Petre has the run open; it stays until he closes it, and the next occurrence skips meanwhile, his rule). Two
    // things keep a run that has just started safe. It is Backlog until its `task join`, so for a few seconds it can look
    // between runs, but its session is busy on its first turn, and an idle read only counts once idle for StopAfter.
    // And "between runs" is exactly TaskItem.IsBetweenRuns, so a run waiting on Petre (WaitingOnYou) is never stopped:
    // it is asking for his feedback. The step says BetweenRuns, so the App can stop it without a line in the thread.
    public static IReadOnlyList<KeeperStep.Stop> Stops(
        TaskBoard board,
        IReadOnlyCollection<ClaudeAgent> live,
        Func<string, DateTimeOffset> idleSince,
        Func<string, DateTimeOffset> turnOverSince,
        Func<TaskItem, bool> windowOpen,
        DateTimeOffset now)
    {
        // Held by a task whose sessions are not ours to stop: an open task, a recurring one between runs excepted.
        var heldOpen = board.Tasks.Where(task => !Stoppable(task)).SelectMany(task => task.Sessions).Select(s => s.Id).ToHashSet();
        return board.Tasks
            .Where(Stoppable)
            .SelectMany(task => live
                .Where(agent => task.Sessions.Any(session => session.Id == agent.SessionId))
                .Select(agent => (Task: task, Agent: agent)))
            .Where(pair => pair.Agent.Background)
            .Where(pair => !heldOpen.Contains(pair.Agent.SessionId))
            // Closed: its turn over for StopAfter, a background job of its own or not. Done: idle for StopAfter.
            .Where(pair => pair.Task.Status == TaskStatus.Closed
                ? pair.Agent.TurnOver && now - turnOverSince(pair.Agent.SessionId) >= StopAfter
                : !pair.Agent.Busy && now - idleSince(pair.Agent.SessionId) >= StopAfter)
            .Where(pair => pair.Task.Status == TaskStatus.Closed || !windowOpen(pair.Task))
            .DistinctBy(pair => pair.Agent.SessionId)
            .Select(pair => new KeeperStep.Stop(pair.Task.Id, pair.Agent) { BetweenRuns = pair.Task.IsBetweenRuns })
            .Concat(StoodDownStops(board, live, idleSince, windowOpen, now))
            .DistinctBy(stop => stop.Agent.SessionId)
            .ToList();
    }

    // A SESSION THAT STOOD DOWN FOR A TASK'S HOLDER (TaskItem.HandedOver, Deskbar task dc117467; review of the branch). In a
    // double start the second session is a background one Deskbar started; once it has handed over it has nothing to do,
    // and since it is in no task's Sessions the rule above never reaches it, so it would sit in the daemon until a reboot.
    // It is stopped on the Done task's road, whatever the status of the task it stood down on: listed as a background
    // session, idle in every read for StopAfter, no Deskbar window attached to that task, and in no task's Sessions (a
    // session that later joined some task is that task's to keep or stop).
    static IEnumerable<KeeperStep.Stop> StoodDownStops(TaskBoard board, IReadOnlyCollection<ClaudeAgent> live,
        Func<string, DateTimeOffset> idleSince, Func<TaskItem, bool> windowOpen, DateTimeOffset now)
    {
        var onATask = board.Tasks.SelectMany(task => task.Sessions).Select(s => s.Id).ToHashSet();
        return board.Tasks
            .SelectMany(task => live
                .Where(agent => task.HandedOver.Any(session => session.Id == agent.SessionId))
                .Select(agent => (Task: task, Agent: agent)))
            .Where(pair => pair.Agent.Background && !onATask.Contains(pair.Agent.SessionId))
            .Where(pair => !pair.Agent.Busy && now - idleSince(pair.Agent.SessionId) >= StopAfter)
            .Where(pair => !windowOpen(pair.Task))
            .Select(pair => new KeeperStep.Stop(pair.Task.Id, pair.Agent) { StoodDown = true });
    }

    // A task whose listed sessions Stops may end: a finished one (Done or Closed), or a recurring one between runs (a
    // Backlog task here goes the Done task's way above, since only Closed takes the other road).
    static bool Stoppable(TaskItem task) => Finished(task) || task.IsBetweenRuns;

    static bool Finished(TaskItem task) => task.Status.IsSettled() || task.Status == TaskStatus.Closed;

    // A recurring task waiting on one of the two questions a run that cannot start asks (RecurringRuns.IsRepeatQuestion;
    // task 0b78269e, final review, item 1). It waits for Petre to set the repeat again, like a give-up waits for him, so
    // the keeper leaves its last run's session down. Only with a repeat: a question is the repeat's only while it repeats.
    static bool RepeatAsked(TaskItem task) =>
        // An alert about a held up run too (RecurringRuns.IsAlert): the next run starts fresh, so the last one stays down.
        task.Repeat.HasValue && task.Status == TaskStatus.WaitingOnYou
        && (RecurringRuns.IsRepeatQuestion(task.Question) || RecurringRuns.IsAlert(task.Question));

    /// <summary>
    /// A recurring task whose last run's session the keeper never wakes (task 0b78269e): one between runs, or one waiting
    /// on its own repeat question (see the header). Plan skips it for resumes and restarts; public so the App's re-check
    /// of a queued resume (ClaudeSessions.StillWanted) applies this same rule instead of a copy of it, and drops a resume
    /// whose task has become one of these since it was queued.
    /// </summary>
    /// A helper too (Deskbar task 2cac9192, TaskItem.IsHelper): its session belongs to the session that started it, so
    /// the keeper never resumes, restarts, gives up on or wakes it; it closes once its session ends (TaskService.HelpersEnded).
    public static bool LeftAlone(TaskItem task) => task.IsBetweenRuns || RepeatAsked(task) || task.IsHelper;

    /// <summary>
    /// Items in the keeper's order (see the header) by the task each belongs to: Waiting on you, In progress, Backlog;
    /// important first within a status; the most recently updated first. Stable, so items of one task keep their order. An
    /// item whose task is gone sorts last. CommentWaker orders its held messages with it; the reload keys of the overload
    /// below do not apply to them. ClaudeSessions's waiting starts have their own order since task 6f5463e6 (StartOrder).
    /// </summary>
    public static IEnumerable<T> QueueOrder<T>(IEnumerable<T> items, Func<T, Maybe<TaskItem>> taskOf) =>
        QueueOrder(items, taskOf, _ => ReloadCost.Start);

    /// <summary>
    /// The same order with what each wake costs between importance and the tiebreak (pacing step 4, ReloadSpread's
    /// header): a start before a resume, a warm session before a cold one, a smaller conversation before a bigger one, one
    /// of unknown size after every known one. ClaudeSessions orders its resume queue with it.
    /// </summary>
    // WHY THESE KEYS COME BEFORE THE TIEBREAK (design section 6). Within a status and importance the most recently updated
    // task decided everything, and after a usage reset that put the biggest, coldest sessions first as often as not. A
    // warm wake costs next to nothing and a small cold one a fraction of a big one, so they go first while the window is
    // tight; the status still outranks cost, so a task waiting on Petre is never passed by a cheap Backlog one.
    public static IEnumerable<T> QueueOrder<T>(IEnumerable<T> items, Func<T, Maybe<TaskItem>> taskOf, Func<T, ReloadCost> reloadOf) =>
        items.Select(item => (Item: item, Task: taskOf(item), Reload: reloadOf(item)))
            .OrderBy(entry => entry.Task.Map(task => StatusRank(task.Status)).GetValueOrDefault(int.MaxValue))
            .ThenByDescending(entry => entry.Task.Map(task => task.Important).GetValueOrDefault(false))
            .ThenByDescending(entry => entry.Reload.IsStart)
            .ThenBy(entry => entry.Reload.Cold)
            .ThenBy(entry => entry.Reload.Prompt ?? long.MaxValue)
            .ThenByDescending(entry => entry.Task.Map(task => task.UpdatedAt).GetValueOrDefault(DateTimeOffset.MinValue))
            .Select(entry => entry.Item);

    static int StatusRank(TaskStatus status) => status switch
    {
        TaskStatus.WaitingOnYou => 0,
        TaskStatus.InProgress => 1,
        _ => 2
    };

    static Maybe<KeeperStep> StepFor(
        TaskItem task, TaskSession session, ResumeLedger ledger,
        Func<TaskSession, bool> transcriptExists, Func<TaskSession, bool> cutOff,
        Func<TaskSession, Maybe<TurnError>> limited, Maybe<DateTimeOffset> lifted, Maybe<DateTimeOffset> loginBack, DateTimeOffset now)
    {
        // Sticky: a task the keeper has given up on gets no step at all, not even a resume once the loop window has
        // passed and the ledger's count has fallen. It waits for Petre; see the comment on Forget.
        if (GivenUp(task) || ledger.Within(session.Id, now, Grace) > 0) return Maybe<KeeperStep>.None;
        // Asked only past the cheap checks above, since it reads the transcript's tail.
        var limit = limited(session);
        // Woken before its usage limit resets, it only hits the limit again (and three of those in ten minutes would end
        // in a loop give-up). It waits, and the first poll after the reset wakes it.
        if (limit.Map(error => !MayWake(error, session, ledger, lifted, loginBack, now)).GetValueOrDefault(false)) return Maybe<KeeperStep>.None;
        // ONLY WORK THAT WAS CUT OFF (task 5c939199, see the header): a session that finished its turn is left ended, and
        // whatever needs it later (a comment, a watch's nudge, the manager) resumes it then. Asked after the limit, since a
        // session stopped on a usage limit is woken after the reset whether or not its transcript reads as cut off. A session
        // whose transcript cannot be read is not cut off (ClaudeTranscript), so it gets no step and no give-up either.
        if (limit.HasNoValue && !cutOff(session)) return Maybe<KeeperStep>.None;
        // The loop guard counts only resumes the usage limit did not answer (ResumeLedger.Counted, A6).
        return string.IsNullOrEmpty(session.Folder) ? GiveUp(task, NoFolder)
            : !transcriptExists(session) ? GiveUp(task, TranscriptGone)
            : ledger.Counted(session.Id, now, LoopWindow) >= MaxResumesInWindow ? GiveUp(task, LoopGaveUp)
            : new KeeperStep.Resume(task.Id, session, SendContinue: true) { AfterLimit = limit.HasValue, AfterLogin = limit.Map(error => error.Login).GetValueOrDefault(false) };
    }

    // The restart of a listed session stopped on a usage limit (see the header). Nothing for one not limited, or limited
    // until later; the same grace and loop guard as a resume, since a restart is a resume with a stop before it.
    static Maybe<KeeperStep> RestartFor(
        TaskItem task, TaskSession session, ClaudeAgent agent, ResumeLedger ledger,
        Func<TaskSession, Maybe<TurnError>> limited, Maybe<DateTimeOffset> lifted, Maybe<DateTimeOffset> loginBack, DateTimeOffset now)
    {
        if (GivenUp(task) || ledger.Within(session.Id, now, Grace) > 0) return Maybe<KeeperStep>.None;
        var limit = limited(session);
        if (!limit.Map(error => MayWake(error, session, ledger, lifted, loginBack, now)).GetValueOrDefault(false)) return Maybe<KeeperStep>.None;
        return string.IsNullOrEmpty(session.Folder) ? GiveUp(task, NoFolder)
            : ledger.Counted(session.Id, now, LoopWindow) >= MaxResumesInWindow ? GiveUp(task, LoopGaveUp)
            : new KeeperStep.Resume(task.Id, session, SendContinue: true) { StopFirst = agent.ShortId, AfterLimit = true, AfterLogin = limit.Value.Login };
    }

    // A session stopped on a usage limit may be woken once the limit has reset (plus LimitMargin), or as soon as a
    // transcript shows the API answering again after the error was written (`lifted`, task e948b383: the limit was lifted
    // before its reset moment, UsageLimitSigns), and only if it has not
    // been woken since the error was written: a wake that worked writes to the transcript, so the same error still last
    // means the wake has not taken effect yet, and a second one would stop a session that is only starting up (the
    // restart's `claude stop` on a resume in progress). The ledger keeps resumes for LoopWindow, so a wake that truly
    // wrote nothing is tried again ten minutes later, not every Grace.
    //
    // A LOGIN STOP (TurnError.Login, task f106a9d2) names no reset and is not over on a usage-limit proof: only the usage
    // probe answering after the error (`loginBack`, ClaudeLogin) shows the login works again.
    static bool MayWake(TurnError error, TaskSession session, ResumeLedger ledger, Maybe<DateTimeOffset> lifted, Maybe<DateTimeOffset> loginBack, DateTimeOffset now) =>
        (error.Login
            ? LiftedSince(error, loginBack)
            : error.ResetsAt.Map(resetsAt => now >= WakeAfterLimit(resetsAt)).GetValueOrDefault(false) || (!error.IgnoreLift && LiftedSince(error, lifted)))
        && error.At.Map(at => ledger.Within(session.Id, now, now - at) == 0).GetValueOrDefault(true);

    /// <summary>
    /// The API has answered outside the usage limit since this error was written (task e948b383), so the limit it names
    /// is over whatever its reset moment says. An error with no timestamp cannot be placed, and waits for its reset.
    /// Public so the app and the tests ask the same question as the wake.
    /// </summary>
    public static bool LiftedSince(TurnError error, Maybe<DateTimeOffset> lifted) =>
        error.At.HasValue && lifted.HasValue && lifted.Value > error.At.Value;

    // --- sessions that stopped on a wrap_up note (task e948b383) ------------------------------------------------------
    //
    // A session warned that the limit was reached often finishes its turn properly and stops (UsageLimitSigns'
    // header). Its Stop hook ran, so Deskbar's comment waiter is alive and a message wakes it, whether it runs in the
    // background, in a VS Code panel or in a terminal; no restart is needed. NoteStopWakes says which sessions to send
    // that message to, and the app sends each one once per stop.
    //
    // WHEN. Its note names no reset, so the moment comes from elsewhere, in this order:
    //   * the API answered outside the limit after the note (limitSigns.Lifted): at once;
    //   * the latest limit error anywhere was written around the note (from NoteErrorReach before it on) and names a
    //     reset after it, so it is this same limit: that reset plus LimitMargin, as for a session that stopped on the
    //     error itself. An older error belongs to an earlier limit, perhaps one lifted since;
    //   * nothing known: NoteStopFallback after the note. The five-hour limit is over by then; a longer one makes the
    //     woken turn hit it, which writes an error with its reset, and the keeper's own rule takes over from there.
    // WHICH. The latest session of an open Claude task, listed and idle, not replaced by /clear, on a task that is not
    // waiting on Petre (a session that asked him something waits for his answer, limit or no limit, and his answer wakes
    // it), not one the keeper has given up on and not a recurring task between runs (LeftAlone). A session missing from
    // the list is the keeper's: it resumes it by its own rule.

    /// <summary>How long before a wrap_up note a limit error may be written and still be taken for the same limit.</summary>
    public static readonly TimeSpan NoteErrorReach = TimeSpan.FromMinutes(15);

    /// <summary>How long after a wrap_up stop with no reset known anywhere its session is woken anyway.</summary>
    public static readonly TimeSpan NoteStopFallback = TimeSpan.FromHours(5);

    /// <summary>The sessions stopped on a wrap_up note that may be woken now (see the comment above).</summary>
    /// <param name="stoppedOnNote">UsageLimitSigns.StoppedOnNote for a session's transcript.</param>
    /// <param name="heldAfterLift">
    /// UsageLimitSigns.HeldAfterLift for a session's transcript: a session that holds itself on a limit its own replies
    /// prove gone. Woken at once, with its own words (NoteStopWake.Held). Left out, none is.
    /// </param>
    public static IReadOnlyList<NoteStopWake> NoteStopWakes(
        TaskBoard board, IReadOnlyCollection<ClaudeAgent> live, Func<TaskSession, Maybe<DateTimeOffset>> stoppedOnNote,
        LimitSigns limitSigns, DateTimeOffset now, Func<TaskSession, Maybe<DateTimeOffset>>? heldAfterLift = null) =>
        Wakeable(board, live)
            .Select(pair => (pair.Task, pair.Session, StoppedAt: stoppedOnNote(pair.Session)))
            .Where(item => item.StoppedAt.HasValue && NoteStopDue(item.StoppedAt.Value, limitSigns, now))
            // Due only because of the proof (not by a reset or the fallback): the app's canary rule applies to it (A3).
            .Select(item => new NoteStopWake(item.Task.Id, item.Session.Id, item.StoppedAt.Value)
            {
                OnProof = !NoteStopDue(item.StoppedAt.Value, limitSigns with { Lifted = Maybe<DateTimeOffset>.None }, now),
            })
            .Concat(Wakeable(board, live)
                .Select(pair => (pair.Task, pair.Session, ErrorAt: (heldAfterLift ?? (_ => Maybe<DateTimeOffset>.None))(pair.Session)))
                .Where(item => item.ErrorAt.HasValue)
                .Select(item => new NoteStopWake(item.Task.Id, item.Session.Id, item.ErrorAt.Value) { Held = true }))
            .DistinctBy(wake => wake.SessionId)
            .ToList();

    // The latest session of each task a wrap_up or self-held wake may reach (see the comment above NoteStopFallback).
    static IEnumerable<(TaskItem Task, TaskSession Session)> Wakeable(TaskBoard board, IReadOnlyCollection<ClaudeAgent> live) =>
        board.Tasks
            .Where(task => task.IsClaudes && task.Status is TaskStatus.Backlog or TaskStatus.InProgress)
            .Where(task => !LeftAlone(task) && !GivenUp(task))
            .Where(task => task.Sessions.Count > 0)
            .Select(task => (Task: task, Session: task.Sessions.MaxBy(session => session.Joined)!))
            .Where(pair => !pair.Session.Replaced && !pair.Session.EndedByUser && !pair.Session.Moved && !pair.Session.Hosted)
            .Where(pair => live.Any(agent => agent.SessionId == pair.Session.Id && !agent.Busy))
            .DistinctBy(pair => pair.Session.Id);

    static bool NoteStopDue(DateTimeOffset stoppedAt, LimitSigns signs, DateTimeOffset now) =>
        signs.LiftedSince(stoppedAt)
        || signs.LatestError
            .Where(error => error.ResetsAt > stoppedAt && error.At >= stoppedAt - NoteErrorReach)
            .Match(error => now >= WakeAfterLimit(error.ResetsAt), () => now >= stoppedAt + NoteStopFallback);

    static Maybe<KeeperStep> GiveUp(TaskItem task, string reason) => new KeeperStep.GiveUp(task.Id, reason);

    static readonly IReadOnlyList<string> GiveUpReasons = [LoopGaveUp, TranscriptGone, NoFolder, ResumeFailed];

    // A give-up shows on the board as the task waiting on Petre with the reason as its question. While it stands, the
    // keeper says nothing more, so a give-up is said once and the session is never woken behind his back. Public so
    // Task 8 (ClaudeSessions) asks the same question when it re-checks a queued resume and when it decides Petre has
    // acted on a give-up, instead of keeping its own copy of the reasons.
    public static bool GivenUp(TaskItem task) =>
        task.Status == TaskStatus.WaitingOnYou && task.Question.Match(q => GiveUpReasons.Contains(q), () => false);
}

/// <summary>What the keeper wants done. Task 8 executes these; the keeper itself does nothing.</summary>
public abstract record KeeperStep
{
    /// <summary>Wake the task's session; <paramref name="SendContinue"/> when its last turn was cut off.</summary>
    public sealed record Resume(Guid TaskId, TaskSession Session, bool SendContinue) : KeeperStep
    {
        /// <summary>
        /// The short id to `claude stop` before the resume: set only for a LISTED idle background session stopped on a
        /// usage limit that has reset (SessionKeeper's header), which a bare resume would copy.
        /// </summary>
        public Maybe<string> StopFirst { get; init; } = Maybe<string>.None;

        /// <summary>The session's last turn died on a usage limit that has since reset; the thread says so.</summary>
        public bool AfterLimit { get; init; }

        /// <summary>
        /// The session's last turn died on a dead Claude login that works again (task f106a9d2). AfterLimit is set too, so
        /// the stop-first restart and the limit's other handling apply; this only changes the words (LoginContinueMessage).
        /// </summary>
        public bool AfterLogin { get; init; }
    }

    /// <summary>Stop trying for this task and tell Petre why, as the task's question.</summary>
    public sealed record GiveUp(Guid TaskId, string Reason) : KeeperStep;

    /// <summary>A live session no task knows: make it a task.</summary>
    public sealed record Adopt(ClaudeAgent Agent) : KeeperStep;

    /// <summary>A finished task's idle background session: `claude stop` it (SessionKeeper.Stops).</summary>
    public sealed record Stop(Guid TaskId, ClaudeAgent Agent) : KeeperStep
    {
        /// <summary>
        /// The task is a recurring one between runs (TaskItem.IsBetweenRuns; task 0b78269e, spec
        /// docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, "A run ends"): the stop ends a finished RUN, not a
        /// finished task. Only a flag; the App uses it to leave the thread alone (Task 7), since a run that stops every
        /// hour would otherwise write a line there every hour.
        /// </summary>
        public bool BetweenRuns { get; init; }

        /// <summary>
        /// The session stood down on this task for its holder (TaskItem.HandedOver, Deskbar task dc117467): the stop ends
        /// a session that has nothing left to do, not the task's work. Only a flag; the App leaves the thread alone, since
        /// "the task is finished" would be wrong there while the holder works on.
        /// </summary>
        public bool StoodDown { get; init; }
    }
}

/// <summary>
/// When each session was last resumed, immutable. Only what the keeper's rules need is kept: nothing older than
/// <see cref="SessionKeeper.LoopWindow"/> before the newest record can change a decision, so <see cref="Record"/>
/// prunes it.
/// </summary>
public sealed record ResumeLedger(IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> Resumes)
{
    public static readonly ResumeLedger Empty = new(new Dictionary<string, IReadOnlyList<DateTimeOffset>>());

    /// <summary>
    /// Resumes the usage limit answered (<see cref="ExcuseLimitHit"/>), per session. They still count for the grace and for
    /// "woken since the error", since they did happen, but not for the loop guard (<see cref="Counted"/>).
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>> Excused { get; init; } =
        new Dictionary<string, IReadOnlySet<DateTimeOffset>>();

    /// <summary>
    /// How soon after a resume a new usage-limit error must be written for the resume to count as the limit holding rather
    /// than the session crashing (A6 of the limit-resume fix). A refused request comes back within a second or two
    /// (measured 2026-11-28: session 8258f03b's prompt was refused within a second); two minutes leaves room for a slow
    /// start of `claude --bg --resume` and the first request after it.
    /// </summary>
    public static readonly TimeSpan LimitHitWithin = TimeSpan.FromMinutes(2);

    public ResumeLedger Record(string sessionId, DateTimeOffset at)
    {
        var kept = Resumes.GetValueOrDefault(sessionId, Array.Empty<DateTimeOffset>())
            .Where(past => past > at - SessionKeeper.LoopWindow)
            .Append(at)
            .ToList();
        var next = Resumes.ToDictionary(pair => pair.Key, pair => pair.Value);
        next[sessionId] = kept;
        // An excused resume that has left the window goes with it, so the map does not grow.
        var excused = Excused.ToDictionary(pair => pair.Key, pair => pair.Value);
        if (excused.TryGetValue(sessionId, out var old)) excused[sessionId] = old.Where(kept.Contains).ToHashSet();
        return this with { Resumes = next, Excused = excused };
    }

    /// <summary>A new ledger without the session: its resumes no longer count, so it can be resumed afresh.</summary>
    public ResumeLedger Forget(string sessionId) =>
        new(Resumes.Where(pair => pair.Key != sessionId).ToDictionary(pair => pair.Key, pair => pair.Value))
        {
            Excused = Excused.Where(pair => pair.Key != sessionId).ToDictionary(pair => pair.Key, pair => pair.Value),
        };

    /// <summary>How many resumes of the session happened in the span ending at <paramref name="now"/>.</summary>
    public int Within(string sessionId, DateTimeOffset now, TimeSpan span) =>
        Resumes.GetValueOrDefault(sessionId, Array.Empty<DateTimeOffset>())
            .Count(at => at > now - span && at <= now);

    /// <summary>
    /// The resumes the loop guard counts: those in the span, less the ones the usage limit answered. A session woken into a
    /// limit that still holds stops again within seconds, and three of those in ten minutes used to end in the sticky
    /// LoopGaveUp, which only Petre could lift, although nothing was wrong with the session (A6 of the limit-resume fix).
    /// </summary>
    public int Counted(string sessionId, DateTimeOffset now, TimeSpan span) =>
        Resumes.GetValueOrDefault(sessionId, Array.Empty<DateTimeOffset>())
            .Count(at => at > now - span && at <= now
                && !(Excused.TryGetValue(sessionId, out var excused) && excused.Contains(at)));

    /// <summary>
    /// The session's last turn died on <paramref name="lastError"/>: every resume of it made at most
    /// <see cref="LimitHitWithin"/> before a usage-limit error (one that names a reset) is excused from the loop guard. An
    /// error that is not a usage limit, or names no moment, excuses nothing: that is a crash, and the guard is for crashes.
    /// The same ledger comes back when nothing changes, so the caller can call this on every poll.
    /// </summary>
    public ResumeLedger ExcuseLimitHit(string sessionId, Maybe<TurnError> lastError)
    {
        if (lastError.HasNoValue || lastError.Value.ResetsAt.HasNoValue || lastError.Value.At.HasNoValue) return this;
        var errorAt = lastError.Value.At.Value;
        var hit = Resumes.GetValueOrDefault(sessionId, Array.Empty<DateTimeOffset>())
            .Where(at => at <= errorAt && errorAt - at <= LimitHitWithin)
            .ToHashSet();
        var already = Excused.GetValueOrDefault(sessionId, new HashSet<DateTimeOffset>());
        if (hit.All(already.Contains)) return this;
        var excused = Excused.ToDictionary(pair => pair.Key, pair => pair.Value);
        excused[sessionId] = already.Union(hit).ToHashSet();
        return this with { Excused = excused };
    }
}

/// <summary>
/// A session that stopped on a wrap_up note (SessionKeeper.NoteStopWakes) and may be woken now; <see cref="StoppedAt"/>
/// is the note's moment, so the app sends one wake per stop.
/// </summary>
public sealed record NoteStopWake(Guid TaskId, string SessionId, DateTimeOffset StoppedAt)
{
    /// <summary>
    /// Not a wrap_up stop but a session holding itself on a limit its own replies prove gone (UsageLimitSigns.HeldAfterLift);
    /// <see cref="StoppedAt"/> is then its limit error's moment.
    /// </summary>
    public bool Held { get; init; }

    /// <summary>
    /// Due only on a proof that the limit is gone (LimitSigns.Lifted), its limit's reset and the fallback still ahead. The
    /// app sends such a wake only as, or after, a canary that the API answered (ClaudeSessions, A3 of the limit-resume fix).
    /// </summary>
    public bool OnProof { get; init; }
}
