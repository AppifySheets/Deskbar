using System.Collections.Immutable;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// KEEPING THE TASK BOARD IN STEP WITH CLAUDE CODE'S OWN LIST OF LIVE SESSIONS. Design:
// docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md, sections "Which sessions are live", "Every live
// session has a task", "Keeping open tasks running", "Starting a session from a task" and "The setting". Measurements:
// docs/superpowers/notes/2026-11-23-claude-background-probes.md.
//
// Every rule lives in Core and is tested there: ClaudeAgents reads the list, TaskService.Reconcile makes the board agree
// with it, SessionKeeper.Plan decides what to wake, give up on or adopt, ClaudeStart writes the first message. This class
// is the one place that does those things at the right moment, and it has three jobs, all about the same list:
//
//   1. THE POLL. While sessions keep tasks (AppState.ClaudeTasksInEffect) it reads `claude agents --json` every
//      Poll (15 s), the first time as soon as the feature is on. Each good read is reconciled into the board, published
//      on Live, and handed to the keeper. A read that fails or that cannot be parsed means "cannot tell" (Global
//      Constraints): nothing is ended, nothing resumed, nothing adopted, and any resume waiting in the queue is dropped,
//      because the list it was decided on can no longer be vouched for. The task board then shows what the hooks last
//      said, which is the spec's fallback; the trace says so once per run of failures (Ruling 12), not every 15 s.
//
//   2. THE KEEPER'S STEPS. An Adopt makes a task for a session no task knows, on the workspace of the editor window
//      showing its folder (workspaceOfFolder, the rule `task new` uses), but only once the session has been listed for
//      AdoptAfter (2 minutes, Ruling 11): a session started by hand joins or creates its own task on its first turn,
//      through its SessionStart hook, and adopting it within the first poll left an empty duplicate task beside the
//      real one. A GiveUp asks Petre through the task. A Resume
//      goes into a queue that is drained ONE AT A TIME, SessionKeeper.Spacing (5 s) apart, because after a reboot there
//      can be twenty at once and each `claude.exe` takes hundreds of MB (Review Focus 2). Before each queued resume is
//      issued, the list is read AGAIN (final review, item 2; see Issue) and the resume checked against the CURRENT board
//      and that fresh list: the task must still be open, the session must still be its latest, and the session must NOT
//      be listed, because resuming a listed session starts a COPY with a new id (Task 1 note). Anything else drops it
//      (Review Focus 5: Petre closed the task meanwhile), and a fresh read that fails drops the whole queue.
//      With the automatic resume off (AppState.ClaudeResume) only the adoption runs, and the reconcile, as the spec asks.
//
//      THE CAP (limit-resume fix, 2026-11-28: 132 resumes in nine minutes used up the five-hour limit in six). Every
//      resume, wrap_up wake and start Deskbar makes on its own goes only while fewer task sessions run than
//      AppState.ClaudeMaxSessions allows (ClaudeRunning counts them); the rest wait in order and go as slots free. The
//      user's own click (ResumeNow, a clicked Start) and his own comment are not held. A wake made on a proof that the
//      usage limit is gone goes to one canary session first (see the field `canary`).
//      Since usage pacing step 3 the number is the PACE, not the setting (ClaudeSessions.Pace.cs, Core's UsagePace):
//      what the five-hour window can afford until it resets, under the setting, and 0 inside the reserve kept for Petre.
//
//      COMPACTING FIRST (task c14566d4, 2026-11-29: 21 limit resumes of big sessions used 40% of a five-hour window). A
//      queued resume of a session whose conversation is big and whose prompt cache has gone cold compacts it first, on
//      Sonnet, inside the same slot (Compact; the rule and its measurements are in Core's ResumeCompaction). Only the
//      keeper's queued resumes do this: a click or a comment is a person waiting for an answer, and is not made to wait
//      the twenty seconds to a minute a compaction takes.
//
//      THE WAITS (Rulings 17 and 18). Nothing is resumed in the first SessionKeeper.Settle (2 minutes) after this class
//      starts watching (built at Deskbar's start, or the feature turned on), and a session must have been missing from
//      the good reads for that long before it is: VS Code brings sessions back by itself after a restart or a reload.
//      A stranger is adopted only when its hooks have said since Deskbar started that a person is at it
//      (TaskService.WasAttended), since the list shows a `claude -p` run as "interactive", OR when it is a background
//      session a process runs, which no scripted run can be (task a1ebbf15, SessionKeeper.Adoptable); never in a
//      throwaway folder. When the list cannot be read
//      at all, ListProblem says why, for Manage (Ruling 20).
//
//   3. STARTING A SESSION FROM A TASK (Start). `claude --bg "<first message>"` in the folder, the short id read from what
//      it prints, then the full id found in the list and the task JOINED HERE, not left to the session's SessionStart
//      hook: a background session's hooks can arrive late (Task 1 note), and a join that waits on them leaves the task
//      without its session for that long. The two-minute wait before adoption also covers the few seconds in which the
//      new session is listed but Deskbar does not yet know its short id.
//
//   A RESUME THAT FAILS (an untrusted folder, `claude` missing) is not tried again on a timer (Review Focus 4, Ruling 10):
//   Claude's own message goes into the task's thread, and the task waits on Petre with SessionKeeper.ResumeFailed as
//   its question, which the keeper treats as a sticky give-up until he acts on the task.
//
// THREADS. Every `claude` call runs on `background` (the thread pool in the app), so a slow or hung CLI never stalls the
// bar; its answer comes back on `scheduler`, which in the app is the UI thread, and that is the only thread that touches
// TaskService or this class's fields. So nothing here locks. Tests pass a virtual-time scheduler and an immediate
// `background`, which makes every call and every timer exact.
//
//   4. RESUMING ONE SESSION NOW, AT A CLICK (ResumeNow, Task 9): going to a task whose session has ended. It is the
//      keeper's resume under the same guards, not a second way round them: the list is read FRESH first, and a session
//      it shows is handed back as it is, never resumed (that would start a COPY); a session already being woken (the
//      queue's in flight, or another click's) or woken within SessionKeeper.Grace is not resumed again either, only
//      looked for in the list; one waiting in the queue is taken out of it and woken now; and the resume goes into the
//      ledger like any other, so the keeper's grace and loop guard count it. A big, cold session is compacted before a
//      click's resume as before the keeper's (task 9368d342, WakeNow), since the user's first message would otherwise
//      read the whole cold conversation.
//
//   5. STOPPING FINISHED SESSIONS (task 87f899ad; SessionKeeper.Stops has the rule and its reasons). On every good read,
//      a Done or Closed task's background session that has been idle for SessionKeeper.StopAfter, for a Done task only
//      with no window of Deskbar's attached to it, and for a Closed task idle or busy only on a background job of its
//      own (task 607af1db, ClaudeAgent.TurnOver), is sent `claude stop <short id>`, which keeps its conversation
//      (measured) and closes a Closed task's attached window with it (task 8556944b, measured). The task's
//      thread says so. A stop is sent once; while the session is still listed it is not sent again for StopRetry, so a
//      stop that fails is traced and retried now and then, never every poll. Going to the task resumes it (job 4).
//
//   6. KEEPING WAITING SESSIONS' CACHES WARM (task c7626c04, ClaudeSessions.KeepWarm.cs; the rules in Core's KeepWarm).
//
// NOTHING HERE OPENS A WINDOW OR A TERMINAL. Putting a window on a session is the caller's (ClaudeTaskActions, Task 9).
public sealed partial class ClaudeSessions : IDisposable
{
    // Said when Deskbar shuts down before Claude Code lists a session it launched (LaunchOnce). The session may well be
    // running, so a caller that acts on a real failure (ClaudeTaskActions.ReplyStartFailed, Deskbar task 1a2af3a6) skips it.
    public const string ClosedBeforeFound = "Deskbar closed before the session was found.";

    /// <summary>How often `claude agents --json` is read while the feature is on.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The message a session whose last turn was cut off is resumed with, exactly (Global Constraints). It mirrors what
    /// Claude Code's own daemon sends a session it restarts after a crash (Task 1 note).
    /// </summary>
    // Kept in Core (SessionKeeper) so the prompt hook can tell it from Petre's own message (RepliedTasks, task 8bd18246).
    public const string ContinueMessage = SessionKeeper.ContinueMessage;

    // A list read normally answers in well under a second; ten covers a cold start of the CLI without letting a hung
    // one hold the next poll back for long (a read in flight makes the next tick skip, see Read).
    static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    // `claude --bg` and `claude --bg --resume` hand the session to the daemon and return within a few seconds (measured).
    static readonly TimeSpan LaunchTimeout = TimeSpan.FromSeconds(30);

    // After `claude --bg` returns, the daemon lists the new session within a second or two (measured); Start looks for
    // it this many times, this far apart, about ten seconds in all, before it says it could not find it.
    const int FindAttempts = 6;
    static readonly TimeSpan FindPause = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a session no task knows must have been listed before it gets a task of its own (Ruling 11). A session
    /// started by hand joins its own task on its first turn; two minutes leaves room for that turn.
    /// </summary>
    public static readonly TimeSpan AdoptAfter = TimeSpan.FromMinutes(2);

    static readonly IReadOnlyList<string> AgentsArguments = ["agents", "--json"];

    // A stop sent to a session that the list still shows after this long is sent again (job 5). `claude stop` answers
    // in about a second and the session leaves the list at once (measured), so a session still listed this long after
    // has not stopped; ten minutes keeps a stop that keeps failing to a trace line now and then, and StopTries ends it.
    static readonly TimeSpan StopRetry = TimeSpan.FromMinutes(10);

    // How many stops one listed session gets before Deskbar leaves it alone (Deskbar task 63f7757d). Seen on 2026-11-29 and
    // still on 2026-12-06: `claude agents --json` went on listing two background sessions as "working" for days after
    // their tasks were finished. Neither had a process (no pid in the row, none on the machine), and the daemon's own
    // record of each (~/.claude/jobs/<short id>/state.json) said "done", with one scheduled wakeup (session_cron) still
    // counted in flight that never fired. `claude stop <short id>` answered "stopped" with exit 0 and changed nothing, so
    // every retry looked like a success: the finished task got "Stopped, since the task is finished" every ten minutes
    // (926 lines on one task in a week) and its repos were swept again each time. Such a row costs nothing, since a row
    // with no process takes no slot from the cap (ClaudeRunning.Working needs HasProcess). So a row with no process still
    // listed after this many stops is traced once and not stopped again (GiveUpStopping). Its record goes, and it starts
    // from nothing, once it leaves the list, gains a process or is woken (StopRecordStands). A row with a process is
    // retried every StopRetry for as long as it is listed, as before.
    const int StopTries = 2;

    readonly TaskService tasks;
    readonly WorkspaceManager manager;
    readonly IClaudeCli cli;
    readonly IClaudeTerminal? terminal;
    // The wait after a `claude stop` that a resume follows (StopBeforeResume, task 07603ada). The app waits
    // ClaudeStart.ResumeAfterStop; the tests pass one that returns at once and records that it ran.
    readonly Func<Task> settleAfterStop;
    readonly IScheduler scheduler;
    readonly IScheduler background;
    readonly Func<string, Maybe<Guid>> workspaceOfFolder;
    readonly Func<TaskItem, bool> windowOpen;

    // Whether a session's folder is a throwaway's (the temp folder or a job's tmp folder, ThrowawayFolder): such a session
    // is never adopted (SessionKeeper.Adoptable). Until task a1ebbf15 the hooks alone kept probes out, by never marking
    // them attended; now a background session is adopted without the hooks' word, so the keeper has to ask itself.
    readonly Func<string, bool> throwaway;

    // Whether this PC runs a listed session for a task on the paired PC (remote sessions step 3, RemoteHosting): such a
    // session has no task here and is never adopted onto one. By its ids, never its folder (HostedBook.IsHosted).
    readonly Func<ClaudeAgent, bool> hosted;

    // Where a start goes when the task's repo runs its sessions on the paired server (remote sessions step 3,
    // HostedStarts.Take): the start's own task, or none to start here. Its last argument starts it here after all.
    readonly Func<TaskItem, string, Maybe<string>, bool, Func<Task<Result<string>>>, Maybe<Task<Result<string>>>> toServer;

    // Tasks the keeper's resumes leave alone (the constructor's `leaveAlone`): a usage investigator resting after its stop.
    readonly Func<Guid, bool> leaveAlone;
    // Where a Closed task's repos are announced for the worktree sweep (ClaudeSessions.Worktrees.cs); left out, nothing is.
    readonly Action<string> repoClosed;
    // THE WAKE LEDGER (WakeLog in the App; Deskbar task ec5efb52, section 1 of
    // docs/superpowers/specs/2026-11-29-usage-watch-design.md). The roads this class owns record here once their call went
    // out: the keeper's resume (limit-resume or keeper-resume), a click's or the pipe's resume (user-open, pipe-go), a
    // message's resume (ResumeWith, with the reason its caller gives, CommentWaker) and a start (user-start, queued-start,
    // recurring). A compaction run before a wake is a turn of its own and gets an entry stamped when the wake was issued
    // (RunCompaction); the resume after it gets one stamped when it goes (ResumeRecorded). A resume with no prompt starts
    // no turn and records nothing. Left out (tests), nothing is recorded.
    readonly Action<WakeEntry> recordWake;

    // TASK 2eeb5589 (Petre: "after the limit claude reaches, deskbar should auto resume all sessions that were stopped
    // due to the limit"). On 2026-11-27 the five-hour limit stopped a session whose Deskbar window was open, and it waited
    // 17 minutes past the reset because a restart used to be skipped while a window was attached (`claude stop` closes
    // it, measured 2026-11-25). Now the restart goes ahead and the window is opened again on the woken session, with two
    // seams for it: whether that window is the one in FRONT (Petre is in it, maybe typing, so the restart waits until he
    // leaves it rather than closing it under his hands), and how to open the window again (ClaudeTaskActions.Reopen).
    readonly Func<TaskItem, bool> windowInFront;
    readonly Action<TaskItem, ClaudeAgent> reopenWindow;

    // Restarted sessions whose window the restart closed, by session id, with their task and when the restart answered.
    // Each poll opens the window again once the woken session is listed and the old window has gone (it closes a moment
    // after the stop, and a window still found by its title would only be brought forward and then close). An entry
    // not reopened within ReopenWithin is dropped: by then the session is not coming back listed, and a window opened
    // much later would surprise Petre more than help.
    ImmutableDictionary<string, (Guid TaskId, DateTimeOffset At)> reopen = ImmutableDictionary<string, (Guid, DateTimeOffset)>.Empty;

    /// <summary>How long after a restart its closed window may still be opened again (see <c>reopen</c>).</summary>
    public static readonly TimeSpan ReopenWithin = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Opens the Deskbar window on the session again once it has gone (the <c>reopen</c> bookkeeping, as after a limit
    /// restart): a screen answer pressed through a hidden attach while that window was open pushed it off (Deskbar task
    /// e326bbe7, ScreenQuestions). A window that stays, because the press never attached, is left alone, and the entry lapses
    /// after ReopenWithin. UI thread only.
    /// </summary>
    public void ReopenWindowOf(Guid taskId, string sessionId) => reopen = reopen.SetItem(sessionId, (taskId, scheduler.Now));

    // CommentInbox.Retire in the app: called right before every resume, so a comment waiter orphaned by the session's
    // ended process exits instead of claiming the next comment meant for the woken session (task daeaa26c).
    readonly Action<string> retireWaiter;
    readonly string claudeHome;
    readonly Action<string>? trace;

    readonly ReplaySubject<IReadOnlyCollection<ClaudeAgent>> live = new(1);
    // The same lists with the moment each was asked for (Deskbar task 38c80a1e, AgentsRead): the list comes back through
    // this (UI) scheduler, so a held-up thread can hand it on minutes after it was read.
    readonly ReplaySubject<AgentsRead> liveRead = new(1);
    readonly Subject<System.Reactive.Unit> stopping = new();
    readonly SerialDisposable readCall = new();
    readonly SerialDisposable resumeCall = new();
    readonly SerialDisposable drainTimer = new();
    readonly CompositeDisposable subscriptions = new();

    // --- state, touched only on `scheduler` ---

    // Resumes made, for the keeper's grace and loop guard. A resume is recorded the moment it is ISSUED, failed or not,
    // so a session that cannot be woken still counts toward the guard.
    ResumeLedger ledger = ResumeLedger.Empty;

    // Resumes waiting their turn, in the keeper's order, and whether one is being issued or waited for.
    ImmutableQueue<KeeperStep.Resume> queue = ImmutableQueue<KeeperStep.Resume>.Empty;
    bool draining;
    DateTimeOffset lastIssued;

    // The session whose resume has been issued and not yet answered: it counts as queued, so a poll in the meantime
    // cannot queue it again (Ruling 13).
    Maybe<string> inFlight = Maybe<string>.None;

    // When each recent resume ANSWERED; a session is not resumed again within SessionKeeper.Grace of that (Settled).
    ImmutableDictionary<string, DateTimeOffset> answered = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // What the latest resume of each session failed with, while it is the latest answer (a success removes it). A click
    // within the grace of a FAILED resume hands this back instead of looking for the session in the list: nothing was
    // started, so the look could only end in "was resumed, but Claude Code did not list it", which is untrue (task
    // 0bdf74d0: five clicks on a session whose worktree was gone put five of those under the real reason).
    ImmutableDictionary<string, string> failedWith = ImmutableDictionary<string, string>.Empty;

    // The wake a click has under way for each session, resume and look together (WakeNow), for the clicks after it to share.
    ImmutableDictionary<string, IObservable<Result<ClaudeAgent>>> clickWakes =
        ImmutableDictionary<string, IObservable<Result<ClaudeAgent>>>.Empty;

    // The list wait under way for each session (LookFor). A click that comes while one runs shares it, so however many
    // clicks there are, one answer comes back and the thread gets at most one "did not list it".
    ImmutableDictionary<string, IObservable<Result<ClaudeAgent>>> looking =
        ImmutableDictionary<string, IObservable<Result<ClaudeAgent>>>.Empty;

    // The latest list that could be read. Empty until the first good read; used to re-check a queued resume (the queue is
    // empty until a good read has filled it), to count what runs, and by RunningHolder, where a session it does not show
    // keeps the board's word, so before the first read a capped start goes by the board as the pipe's `task start` does.
    IReadOnlyCollection<ClaudeAgent> lastLive = [];

    // Whether a list read is in flight: a tick that comes while one is skips, so a hung CLI never piles reads up.
    bool reading;

    // Whether the last read failed: the trace line is written on the first failure of a run, not on every poll.
    bool unreadable;

    // When each listed session was first seen in an unbroken run of good reads; a session that leaves the list is
    // forgotten, so one that comes back starts its two minutes again (AdoptAfter).
    ImmutableDictionary<string, DateTimeOffset> firstSeen = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // Sessions given up on (by the keeper, or here after a failed resume), so the ledger can forget them once Petre has
    // acted (ForgetAnswered).
    ImmutableHashSet<string> givenUp = ImmutableHashSet<string>.Empty;

    // The usage-limit stops already said in their task's thread (NoteLimits), by session and the limit's reset moment, so
    // each is said once a run; a limit hit again after a wake has a new reset moment and is said again.
    ImmutableHashSet<(string SessionId, DateTimeOffset ResetsAt)> limitNoted = ImmutableHashSet<(string, DateTimeOffset)>.Empty;

    // WHAT EVERY RECENT TRANSCRIPT SAYS ABOUT THE USAGE LIMIT (task e948b383, UsageLimitSigns). While some open task's
    // session is stopped on the limit, the transcripts written since the earliest such stop are read off the UI thread,
    // at most every LimitScanEvery, for proof that the API answers again (Petre lifted the limit early) and for the
    // latest limit error's reset. The answer is used by the next poll: the keeper wakes a session whose error is older
    // than the proof (SessionKeeper.Plan's limitLifted), and NoteStopWakes wakes sessions that stopped on a wrap_up note.
    LimitSigns limitSigns = LimitSigns.None;
    bool limitScanRunning;
    DateTimeOffset lastLimitScan = DateTimeOffset.MinValue;

    // WHAT EACH TASK COST (task b0fd7957, TaskCost.cs). Every CostScanEvery the transcripts of the tasks whose cost is due
    // (TaskCosts.Due: open, closed within a day, or never counted) are read off the UI thread, incrementally (UsageReader),
    // and the costs recorded on the tasks (TaskService.RecordCosts, which saves only when one moved). costless holds closed
    // tasks whose sessions left nothing to count, so the scan stops looking for them until Deskbar restarts; it is
    // consulted for closed tasks only, so a task reopened since is counted again.
    readonly UsageReader usage = new();
    bool costScanRunning;
    DateTimeOffset lastCostScan = DateTimeOffset.MinValue;
    readonly HashSet<Guid> costless = [];

    // THE PROBE (task e948b383, UsageLimitProbe; Petre: "deskbar should basically poll if there's still a limit and resume
    // if not"). While a session is stopped on the limit and no proof of a lift since is known, Claude is asked every
    // UsageLimitProbe.ProbeEvery with the smallest request; an answer is a proof as good as a transcript's, kept here as
    // the moment the probe was sent. Both are dropped once no session is stopped on the limit.
    //
    // It is also the usage meter now (ReadUsageIfDue): lastProbe is when it was last sent this run, none before the
    // first, which UsageMeter.Due reads as "Deskbar started"; probeIds are the session ids it ran under lately, which the
    // list leaves out (WithoutProbes).
    bool probeRunning;
    Maybe<DateTimeOffset> lastProbe = Maybe<DateTimeOffset>.None;
    ImmutableDictionary<string, DateTimeOffset> probeIds = ImmutableDictionary<string, DateTimeOffset>.Empty;
    Maybe<DateTimeOffset> probeLifted = Maybe<DateTimeOffset>.None;

    /// <summary>
    /// What the last attempt to read the usage meter came to, none before the first (UsageAttempt, Deskbar-reports #31):
    /// the bar's "5h ?" and its tooltip, `deskbar usage` and the debug dump say it, so a machine that shows no limits tells
    /// why. In memory only; set from the probe's callback and read on the UI thread, one reference swapped whole.
    /// </summary>
    public UsageAttempt? LastUsageAttempt { get; private set; }

    // The latest proof the limit is gone, from the transcripts or the probe, whichever is later, and only while no session
    // has hit the limit since (LimitSigns.Proof, A2 of the limit-resume fix): stateless, so it holds across restarts.
    Maybe<DateTimeOffset> LimitLifted => limitSigns.Proof(LimitSigns.Later(limitSigns.Lifted, probeLifted));

    // THE CANARY (A3 of the limit-resume fix, 2026-11-28). A proof can be wrong, and a wrong one used to wake every stopped
    // session at once: 132 resumes into a limit that still held. So a wake made on a proof (its limit's reset is still
    // ahead) goes to ONE session first, the canary, and no other proof-based wake is queued until the canary's transcript
    // shows a real reply written after its wake (UsageLimitSigns.AnsweredSince). Then canaryProved holds the moment that was
    // seen, and wakes on a proof go freely while no session has hit the limit since (LimitSigns.Proof). A canary that hits
    // the limit again is refuted the existing way (RefuteLiftWakes), and its new error voids the proof (A2); one that shows
    // neither within SessionKeeper.LoopWindow is let go, and another canary may go. Wakes at or after the reset moment plus
    // its margin are not on a proof and need no canary. In memory: after a Deskbar restart the first proof-based wake is a
    // canary again, which costs one session's wait.
    //
    // TRACKED BY TASK, NOT BY SESSION (review of the fix). A resume often comes up as a FORK under a new session id, and
    // the reply, or the new limit error, is then written to the copy's transcript, which joins the task through the prompt
    // hook (RemoteControl.Prompted) or the resume's claim (NoteCopy). So the canary is answered when ANY session of its task
    // shows a real reply after the wake, and refuted when the task's LATEST session ends on a limit error newer than it.
    // Its clock starts when its resume is ISSUED (IssuedAt), not when it was queued: a canary waiting in the queue behind
    // the cap never times out, so a second canary cannot go while the first has not even been woken.
    Maybe<(Guid TaskId, string SessionId, Maybe<DateTimeOffset> IssuedAt)> canary = Maybe<(Guid, string, Maybe<DateTimeOffset>)>.None;
    Maybe<DateTimeOffset> canaryProved = Maybe<DateTimeOffset>.None;

    // HOLD-BACKS ARE TRACED ONCE PER CHANGE (C3 of the limit-resume fix), not every poll: the keys traced at the last poll,
    // and those held at this one. A key that is no longer held is dropped, so the same hold coming back is traced again.
    ImmutableHashSet<string> holdsTraced = ImmutableHashSet<string>.Empty;
    ImmutableHashSet<string> holdsNow = ImmutableHashSet<string>.Empty;

    // WRONG PROOFS (second review, finding A; UsageLimitProbe's header). liftWakes: per session, the reset its error named
    // and when it was queued for a wake BEFORE that reset, so on a proof. refutedResets: resets a session hit again after
    // such a wake, which proofs no longer lift (TurnError.IgnoreLift). Both in memory only: a Deskbar restart trusts proofs
    // again, which costs at most one more wasted wake.
    ImmutableDictionary<string, (DateTimeOffset ResetsAt, DateTimeOffset At)> liftWakes = ImmutableDictionary<string, (DateTimeOffset, DateTimeOffset)>.Empty;
    ImmutableHashSet<DateTimeOffset> refutedResets = ImmutableHashSet<DateTimeOffset>.Empty;

    // Whether a scan has landed since the current run of limit stops began (review finding 3). Until then limitSigns is
    // empty, and a wrap_up stop judged on it alone would fall to the five-hour fallback although the scan might find the
    // error that names a later reset.
    bool limitScanLanded;

    /// <summary>How often the transcripts are read for the usage limit's signs while a session is stopped on it.</summary>
    public static readonly TimeSpan LimitScanEvery = TimeSpan.FromSeconds(30);

    // Per transcript path, its signs as of the file's length and write time (read off the UI thread, so concurrent).
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, TranscriptLimitSigns Signs)> limitSignsByFile = new();

    // The wrap_up stops already woken (NoteStopWakes), by session and the note's moment: one wake per stop. A wake that
    // worked writes a release note and a new turn, so the stop is gone; one that did not is not repeated this run.
    ImmutableHashSet<(string SessionId, DateTimeOffset StoppedAt)> noteStopWoken = ImmutableHashSet<(string, DateTimeOffset)>.Empty;

    // Sessions Start launched whose full id is not yet known, by short id, with the task and folder they belong to. A
    // list that shows one (Start's own search or a poll) joins it to its task.
    ImmutableDictionary<string, StartClaim> claims = ImmutableDictionary<string, StartClaim>.Empty;

    // Copy: the session is a copy a RESUME started (NoteCopy), which rejoins its task keeping the task's status, as the
    // prompt hook joins one (RemoteControl.Prompted): a comment that resumed a Done task's session must not reopen it.
    // Wake: for a fresh start, when it was issued and why (the wake ledger), recorded once the session joins its task.
    // At: when the claim was made, so a fresh start's claim holds its task for LateListing.HoldsFor (Unlisted, task 2d7d202f).
    sealed record StartClaim(Guid TaskId, string Folder, bool Copy = false)
    {
        public Maybe<(DateTimeOffset At, WakeReason Reason)> Wake { get; init; }
        public DateTimeOffset At { get; init; }
    }

    /// <summary>
    /// The short id of a session Deskbar started for the task that Claude Code has not listed yet, while its claim still
    /// holds the task (LateListing.HoldsFor; Deskbar task 2d7d202f, LateListing's header). A capped start launches nothing
    /// meanwhile (Start), and a comment starts and resumes nothing (CommentWaker.Unlisted, WakePlan.NotListedYet). A resume's
    /// copy (StartClaim.Copy) is left out: the session it came from is on the task already, and the roads judge that one.
    /// </summary>
    public Maybe<string> Unlisted(Guid taskId) =>
        claims.TryFirst(claim => claim.Value.TaskId == taskId && !claim.Value.Copy && LateListing.Holds(claim.Value.At, scheduler.Now))
            .Map(claim => claim.Key);

    // Sessions a click is resuming right now (ResumeNow), apart from the queue's one in flight so neither ends the
    // other's turn: both count as queued, so no poll queues them meanwhile.
    ImmutableHashSet<string> wakingNow = ImmutableHashSet<string>.Empty;

    // A SESSION TAKING A MESSAGE COUNTS AS WORKING AT ONCE (task 573d3323, 2026-11-30). Petre wrote on a finished task whose
    // session had ended; Deskbar compacted the cold conversation and then resumed it with his message, and for that whole
    // minute or two the task's page kept the done tick and "Finished. Check it and close". The working mark waits for the
    // session list (ClaudeActivity), which can only say "working" once the resumed session is listed busy, the next poll
    // after the resume (up to Poll later). So a message's resume is marked here from the moment it is asked for:
    //   * ResumeWith counts the session as having a message in flight from its first line, before it reads the list, and
    //     pulses TakingMessageChanged so the panel redraws;
    //   * a resume that went out leaves a tail of MessageTail, two polls, so the line does not fall back to the tick
    //     between the resume and the first list that shows the session busy (ClaudeActivity then holds it);
    //   * a resume that did not go out (the session runs already, the list could not be read, a failure) leaves no tail:
    //     the message went to the session's inbox, or nowhere, and nothing is at work on it.
    // Per session an in-flight COUNT and a tail END, not one stamp (review finding): a second message delivered while the
    // first's tail runs is refused ("resumed a moment ago"), and with one stamp its refusal wiped the first's tail. Here a
    // refusal only takes its own count back and never shortens a tail another message left.
    // Only the MARK reads this (ClaudeTaskActions.TakingMessage, through ClaudeTaskSeams.TakingMessage); the keeper, the
    // cap and the queue go on by wakingNow and the ledger as before. On `scheduler` (the UI thread), as wakingNow.
    ImmutableDictionary<string, (int InFlight, DateTimeOffset TailUntil)> takingMessage =
        ImmutableDictionary<string, (int InFlight, DateTimeOffset TailUntil)>.Empty;
    readonly Subject<System.Reactive.Unit> takingMessageChanged = new();

    /// <summary>How long a message's resume that went out still counts as working (see takingMessage): two polls.</summary>
    public static readonly TimeSpan MessageTail = Poll + Poll;

    // RULING 18: when this class started watching (built, or the feature turned on), and since when each session that
    // a good read listed has been missing from every good read after it. The keeper acts on a session only once it has
    // been missing for SessionKeeper.Settle; one never listed since watching began counts as missing since then, which
    // is what keeps the first two minutes after a start free of resumes. A failed read changes neither: it says
    // nothing about who is listed.
    DateTimeOffset watchingSince;
    // When this run's first list read succeeded (SettledForStarts); none before it.
    DateTimeOffset? firstGoodRead;
    ImmutableDictionary<string, DateTimeOffset> goneSince = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // Job 5: since when each listed session has been idle in every good read; one seen busy, or gone from the list, is
    // dropped, so its minute starts again. And when a stop was sent to each session the list still shows.
    ImmutableDictionary<string, DateTimeOffset> idleSince = ImmutableDictionary<string, DateTimeOffset>.Empty;
    // The same for a turn being over (ClaudeAgent.TurnOver: idle, or busy only on a background job of its own), the
    // clock a Closed task's session is stopped by (task 607af1db, SessionKeeper.Stops).
    ImmutableDictionary<string, DateTimeOffset> turnOverSince = ImmutableDictionary<string, DateTimeOffset>.Empty;
    // Per session the list still shows: when the last stop was sent, how many were sent, whether a stop's success has
    // been said in its task's thread, and whether Deskbar gave up on it (StopTries, Deskbar task 63f7757d).
    ImmutableDictionary<string, StopsSent> stopSent = ImmutableDictionary<string, StopsSent>.Empty;

    // RULING 20: why the list cannot be read, in one line, for Manage to show under the resume box; none after a good
    // read and while the feature is off.
    readonly BehaviorSubject<Maybe<string>> listProblem = new(Maybe<string>.None);

    // The manager session's folder, or none; see the constructor.
    readonly string? managerFolder;
    readonly Func<string, string> longPath;

    // The listed sessions the keeper may adopt, resume or stop: everyone but the manager. `live` and the tasks'
    // reconcile keep the full list, since the manager's click reads it.
    IReadOnlyList<ClaudeAgent> KeeperView(IReadOnlyList<ClaudeAgent> listed) =>
        managerFolder is null ? listed : ManagerSession.Others(listed, managerFolder, longPath);

    /// <param name="scheduler">Where answers land and timers run: the UI thread in the app.</param>
    /// <param name="workspaceOfFolder">The workspace of the editor window showing a folder, or none, for adopted sessions.</param>
    /// <param name="claudeHome">The folder that holds Claude Code's `projects`, normally %USERPROFILE%\.claude.</param>
    /// <param name="background">Where `claude` runs and transcripts are read: the thread pool unless a test says otherwise.</param>
    /// <param name="windowOpen">
    /// Whether a window of Deskbar's is attached to the task's session (ClaudeTaskActions.HasWindow); a finished task's
    /// session is not stopped while one is (job 5). Left out, none ever is.
    /// </param>
    /// <param name="managerFolder">
    /// The manager session's folder (ManagerSession.FolderIn). A session listed there is Petre's manager, started,
    /// resumed and stopped only by his click, so the keeper neither adopts nor stops it. None, nothing is left out.
    /// </param>
    /// <param name="longPath">Expands 8.3 short forms when comparing folders; the file system's answer unless a test says otherwise.</param>
    /// <param name="windowInFront">
    /// Whether Petre is at the window of Deskbar's on the task's session (task 2eeb5589): in the App, it is in front and
    /// the machine had input in the last two minutes. A session stopped on a usage limit is not restarted while he is,
    /// since the restart closes that window. Left out, nobody ever is.
    /// </param>
    /// <param name="reopenWindow">
    /// Opens the window on a task's background session again (ClaudeTaskActions.Reopen), after a limit restart closed it
    /// (task 2eeb5589). Left out, nothing is opened.
    /// </param>
    /// <param name="throwaway">
    /// Whether a session's folder is a throwaway's (ThrowawayFolder.Is, task 98a6378a); such a session is never adopted.
    /// Left out, no folder is.
    /// </param>
    /// <param name="toServer">
    /// Places a start (remote sessions step 3, server-first placement PR 3: HostedStarts.Take, SessionPlacement in Core): to
    /// a server, kept waiting for one, or none for this PC. The bool is whether it is the user's own click (an uncapped start),
    /// which goes here at once when no server has room. Left out, every start is this PC's.
    /// </param>
    /// <param name="hosted">
    /// Whether a listed session is one this PC runs for the paired PC (remote sessions step 3); never adopted. Left out,
    /// none is.
    /// </param>
    /// <param name="leaveAlone">
    /// Tasks whose missing session the keeper must not resume (usage watch step 2, UsageInvestigations.Resting): a usage
    /// investigator Deskbar stopped while its question is up waits for Petre's answer, which resumes it by the comment
    /// roads. Without this the keeper resumed it two minutes after every stop. Left out, no task is.
    /// </param>
    public ClaudeSessions(TaskService tasks, WorkspaceManager manager, IClaudeCli cli, IScheduler scheduler,
        Func<string, Maybe<Guid>> workspaceOfFolder, string claudeHome, IScheduler? background = null, Action<string>? trace = null,
        Func<TaskItem, bool>? windowOpen = null, string? managerFolder = null, Func<string, string>? longPath = null,
        Func<string, bool>? folderExists = null, Action<string>? retireWaiter = null,
        Func<TaskItem, bool>? windowInFront = null, Action<TaskItem, ClaudeAgent>? reopenWindow = null,
        Func<string, bool>? throwaway = null, Action<WakeEntry>? recordWake = null, Func<ClaudeAgent, bool>? hosted = null,
        Func<TaskItem, string, Maybe<string>, bool, Func<Task<Result<string>>>, Maybe<Task<Result<string>>>>? toServer = null,
        KeepWarmDesk? keepWarm = null, CommentInbox? inbox = null, string? keepWarmFile = null,
        Func<Guid, bool>? leaveAlone = null, bool triageNewTasks = false, Action<string>? repoClosed = null,
        string? waitingStartsFile = null, Func<Task>? settleAfterStop = null, IClaudeTerminal? terminal = null)
    {
        // The hidden attach that presses Esc and types (task e139c2a4, EscapedKeys); none keeps every stop on `claude stop`.
        this.terminal = terminal;
        this.settleAfterStop = settleAfterStop ?? (() => Task.Delay(ClaudeStart.ResumeAfterStop));
        // Where the waiting starts' folders are kept across a restart (WaitingStartsSaved, task 6ea4e6fb); none keeps them
        // in memory only, as before. Read once here: RequeueStart needs them at the first poll after the restart.
        this.waitingStartsFile = waitingStartsFile;
        savedStartFolders = waitingStartsFile is null ? new Dictionary<Guid, string>() : WaitingStartsSaved.Read(waitingStartsFile);
        this.leaveAlone = leaveAlone ?? (_ => false);
        this.repoClosed = repoClosed ?? (_ => { });
        this.recordWake = recordWake ?? (_ => { });
        // Where keep-warm's state is kept across a restart (KeepWarmSaved); none keeps it in memory only.
        this.keepWarmFile = keepWarmFile;
        // Task c7626c04 (ClaudeSessions.KeepWarm.cs): the desk the hooks share, and the inbox a round reaches a live,
        // idle session through. Without the desk no round is ever made, since the hooks could not stay out of its way.
        this.keepWarm = keepWarm;
        this.inbox = inbox;
        if (keepWarm is not null) subscriptions.Add(keepWarm.Replied.ObserveOn(scheduler).Subscribe(KeepWarmReplied));
        this.throwaway = throwaway ?? (_ => false);
        this.hosted = hosted ?? (_ => false);
        this.toServer = toServer ?? ((_, _, _, _, _) => Maybe<Task<Result<string>>>.None);
        this.windowInFront = windowInFront ?? (_ => false);
        this.reopenWindow = reopenWindow ?? ((_, _) => { });
        this.retireWaiter = retireWaiter ?? (_ => { });
        this.folderExists = folderExists ?? Directory.Exists;
        this.managerFolder = managerFolder;
        this.longPath = longPath ?? Deskbar.Windows.Control.LongPath.Of;
        this.windowOpen = windowOpen ?? (_ => false);
        this.tasks = tasks;
        this.manager = manager;
        this.cli = cli;
        this.scheduler = scheduler;
        this.background = background ?? TaskPoolScheduler.Default;
        this.workspaceOfFolder = workspaceOfFolder;
        this.claudeHome = claudeHome;
        this.trace = trace;
        lastIssued = scheduler.Now - SessionKeeper.Spacing;
        watchingSince = scheduler.Now;
        // The reckoning's readings and the rate of the window before, from the run before (Deskbar task 4ac85cbd).
        RestoreReckoning();

        // The poll, alive only while the feature is in effect: turning it on reads at once (StartWith), off stops the
        // timer (Switch to Never). StateChanged can pulse from the virtual-desktop thread, so the setting is read there
        // and only its CHANGES are moved onto the scheduler. Turning it on starts the watch afresh (Ruling 18: nothing
        // was read while it was off, so nobody's absence is known); turning it off clears Manage's line (Ruling 20).
        subscriptions.Add(manager.StateChanged
            .Select(_ => manager.State.ClaudeTasksInEffect)
            .StartWith(manager.State.ClaudeTasksInEffect)
            .DistinctUntilChanged()
            .ObserveOn(scheduler)
            .Do(on =>
            {
                if (on) StartWatching();
                else listProblem.OnNext(Maybe<string>.None);
            })
            .Select(on => on ? Observable.Interval(Poll, scheduler).StartWith(scheduler, 0L) : Observable.Never<long>())
            .Switch()
            .Subscribe(_ => Read()));
        subscriptions.Add(readCall);
        subscriptions.Add(backgroundRead);
        subscriptions.Add(turnSeedReading);
        subscriptions.Add(resumeCall);
        subscriptions.Add(drainTimer);
        // Task c7626c04: keep-warm's rounds and measurements come back, and a round cut by the restart is ended.
        RestoreKeepWarm();
        // Task d425527d: each new task is sorted into the open ones by a cheap triage call (ClaudeSessions.Triage.cs). Off
        // unless the app asks for it, so a test that adds tasks runs no `claude -p` it did not plan for.
        if (triageNewTasks) WatchNewTasks();
    }

    /// <summary>Every list `claude agents --json` gave that could be read, latest first to a new subscriber.</summary>
    public IObservable<IReadOnlyCollection<ClaudeAgent>> Live => live.AsObservable();

    /// <summary>
    /// Live's lists, each with when it was asked for (Deskbar task 38c80a1e). The hosting server judges its records by it
    /// (HostedBook.Seen's readAt), so a list that arrives late does not end a session that started after it was read.
    /// </summary>
    public IObservable<AgentsRead> LiveRead => liveRead.AsObservable();

    /// <summary>
    /// Whether Deskbar is taking a message to this session right now (task 573d3323, see takingMessage): from the moment
    /// ResumeWith is asked, through any compaction, until MessageTail after the resume went out. The working mark counts it.
    /// </summary>
    public bool TakingMessage(string sessionId) =>
        takingMessage.TryGetValue(sessionId, out var held) && (held.InFlight > 0 || held.TailUntil > scheduler.Now);

    // THE SESSIONS BEING COMPACTED BEFORE A WAKE (Deskbar task 05ff383d, ClaudeWakeStep): per session how many compactions
    // run (a click's and a message's can overlap) and when the first began, for the working line's clock. Set and cleared
    // by CompactBeforeWake on `scheduler`, as takingMessage; each change pulses TakingMessageChanged, so the page redraws.
    ImmutableDictionary<string, (int Running, DateTimeOffset Since)> compactingSessions =
        ImmutableDictionary<string, (int Running, DateTimeOffset Since)>.Empty;

    /// <summary>
    /// What Deskbar is doing to this session while it cannot run yet (Deskbar task 05ff383d): compacting its conversation
    /// before a resume, or waking it (a click's, a message's or the keeper's resume in flight, and a message's tail after
    /// it); none otherwise. The chat's working line says it, since the session's own transcript cannot until it runs.
    /// </summary>
    public Maybe<ClaudeWakeStep> WakeStepOf(string sessionId) =>
        compactingSessions.TryGetValue(sessionId, out var compacting)
            ? Maybe.From(new ClaudeWakeStep(ClaudeWakeStep.CompactingWords, Maybe.From(compacting.Since)))
            : Waking(sessionId) || TakingMessage(sessionId)
                ? Maybe.From(new ClaudeWakeStep(ClaudeWakeStep.WakingWords, Maybe<DateTimeOffset>.None))
                : Maybe<ClaudeWakeStep>.None;

    // One compaction of the session began or ended (see compactingSessions).
    void CompactingStarts(string sessionId)
    {
        var held = compactingSessions.TryGetValue(sessionId, out var running) ? running : (Running: 0, Since: scheduler.Now);
        compactingSessions = compactingSessions.SetItem(sessionId, (held.Running + 1, held.Since));
        Pulse();
    }

    void CompactingEnds(string sessionId)
    {
        if (!compactingSessions.TryGetValue(sessionId, out var running)) return;
        compactingSessions = running.Running > 1
            ? compactingSessions.SetItem(sessionId, (running.Running - 1, running.Since))
            : compactingSessions.Remove(sessionId);
        Pulse();
    }

    /// <summary>
    /// Pulses when a session starts or stops taking a message, so the marks redraw (see takingMessage), and when a task's
    /// start goes in flight or ends (Starting, task ef2b68c9), so its window's Start button comes and goes. Always from a
    /// fresh turn of `scheduler`, never from inside ResumeWith (see Pulse).
    /// </summary>
    public IObservable<System.Reactive.Unit> TakingMessageChanged => takingMessageChanged.AsObservable();

    // One more message in flight to the session (see takingMessage).
    void MessageStarts(string sessionId)
    {
        var held = takingMessage.GetValueOrDefault(sessionId);
        takingMessage = Unexpired().SetItem(sessionId, held with { InFlight = held.InFlight + 1 });
        Pulse();
    }

    // One message's ResumeWith answered: its count taken back, and a tail of MessageTail when its resume went out. A tail
    // only ever grows, so a refused message never shortens the one an earlier message left (see takingMessage).
    void MessageAnswered(string sessionId, bool resumed)
    {
        var held = takingMessage.GetValueOrDefault(sessionId);
        var tail = resumed && scheduler.Now + MessageTail > held.TailUntil ? scheduler.Now + MessageTail : held.TailUntil;
        takingMessage = Unexpired().SetItem(sessionId, (Math.Max(0, held.InFlight - 1), tail));
        Pulse();
    }

    // The entries with nothing in flight and their tail over left out, so the dictionary does not grow for the app's life.
    ImmutableDictionary<string, (int InFlight, DateTimeOffset TailUntil)> Unexpired() =>
        takingMessage.RemoveRange(takingMessage
            .Where(pair => pair.Value.InFlight == 0 && pair.Value.TailUntil <= scheduler.Now)
            .Select(pair => pair.Key));

    // The pulse goes out on a later turn of `scheduler` (review finding): its subscribers redraw the tasks panel, and a
    // redraw that threw inside ResumeWith would fail a delivery whose message had already gone out (CommentWaker would
    // then put it in the inbox too, so the session read it twice) or leave the count up for good.
    void Pulse() => scheduler.Schedule(() => takingMessageChanged.OnNext(System.Reactive.Unit.Default));

    /// <summary>
    /// Why `claude agents --json` cannot be read right now, in one line (Ruling 20: `claude` missing from the PATH, a
    /// failed or unparseable read), or none once a read works again and while the feature is off. Manage shows it under
    /// the resume box. Pulses on `scheduler` (the UI thread in the app), the current value first to a new subscriber.
    /// </summary>
    public IObservable<Maybe<string>> ListProblem => listProblem.DistinctUntilChanged();

    /// <summary>
    /// Petre acted on a session the keeper gave up on (ClaudeTaskActions: a double-click that brought it back): its
    /// resumes no longer count, so the loop guard judges it afresh.
    /// </summary>
    public void Forget(string sessionId)
    {
        ledger = ledger.Forget(sessionId);
        givenUp = givenUp.Remove(sessionId);
        failedWith = failedWith.Remove(sessionId);
    }

    /// <summary>
    /// Starts a background session on the task in <paramref name="folder"/> with the task as its first message, joins
    /// the task to it and returns its full session id. A failure carries Claude's own words: an untrusted folder makes
    /// `claude --bg` exit 1 with the reason on stderr (measured), and that reason is what Petre needs to see. Called on
    /// the UI thread; the returned task completes there.
    /// </summary>
    //
    // The start always names a model (ClaudeStart.Arguments): the one given for this session (`task start --model`),
    // otherwise the setting (AppState.ClaudeTaskModelInEffect, read here on the UI thread), never Claude Code's own
    // default. The resumes below pass none, because a session wakes with the model it was started on (measured).
    /// <summary>
    /// Whether Claude Code listed this skill in this folder (SkillCatalog.Kept, task 3a872301). Only then does a task
    /// titled "/<skill> ..." start by running it; no by default.
    /// </summary>
    public Func<string, string, bool> KnowsSkill { get; set; } = (_, _) => false;

    //
    // THE CAP (C3 of the limit-resume fix). <paramref name="capped"/> is every start the user did not click for: a
    // recurring run, a subtask's own session, a start through the pipe (`task start`, which sessions and the manager run).
    // Such a start goes at once only while fewer than AppState.ClaudeMaxSessions task sessions run (ClaudeRunning) and no
    // other capped start waits; otherwise it WAITS its turn in `pendingStarts`, its task's status line says so
    // (StartQueuedLine), and the returned task completes once it has gone and been found (ReleaseStarts, every poll). The
    // user's own click (ClaudeTaskActions' menus and add boxes, through ClaudeTaskSeams.StartUncapped) passes false and
    // goes at once: it is his act.
    //
    // ONE HELD START PER TASK (review of the fix): a recurring run held longer than RecurringRunner.StartingFor and then a
    // comment, or `task start` sent twice, would otherwise queue two starts and put two sessions on one task. A task with a
    // start already waiting gets that same start back.
    //
    // HELD STARTS LIVE IN MEMORY ONLY. Closing Deskbar ends them quietly (Dispose), never as a failure: a failure would
    // reach RecurringRunner.Failed and ask StartFailedQuestion for a start nothing refused. Their "Waits to start" line is
    // taken back at the next run's first good poll (Heard). A recurring occurrence held across a restart is therefore
    // skipped until its next run: RunStarted had already moved NextRun on when the start was asked for.
    //
    // NOT CAPPED: a click's resume (ResumeNow). A resume with no message brings the session back idle without a model call,
    // so it spends nothing until the user types in it. `task go` and `task open-session` through the pipe ARE held by the
    // pace since usage pacing step 3 (ResumeHeld): a session or the manager sends them, and a cut-off session resumed that
    // way is told to continue, which reloads its whole context.
    //
    // THE WAKE LEDGER'S REASON (WakeLedger): an uncapped start is the user's click (user-start); a capped one is a run of a
    // recurring task when the task repeats (recurring), and otherwise a start nobody clicked for (queued-start).
    public Task<Result<string>> Start(TaskItem task, string folder, Maybe<string> model = default, bool capped = true)
    {
        if (capped && pendingStarts.TryFirst(pending => pending.TaskId == task.Id) is { HasValue: true } already)
            return already.Value.Done.Task;
        var reason = !capped ? WakeReason.UserStart : task.Repeat.HasValue ? WakeReason.Recurring : WakeReason.QueuedStart;
        // ONE START IN FLIGHT PER TASK (task ef2b68c9, see `launching`): a start asked for while the task's last one is
        // still going gets that one's session, here before the queue as much as in Launch, so a capped start cannot wait
        // its turn and launch a second session once the first is found.
        if (launching.TryGetValue(task.Id, out var going)) return AlreadyStarting(task.Id, going, reason);
        // A START WHOSE SESSION IS NOT LISTED YET STILL HOLDS THE TASK (Deskbar task 2d7d202f, LateListing's header): the
        // guard above ends with the start's wait, and a slow machine lists the session later, so a start nobody clicked for
        // launches nothing for LateListing.HoldsFor after it. His click (uncapped) goes: the late line tells him to start again.
        if (capped && Unlisted(task.Id) is { HasValue: true } coming) return StillComing(task.Id, coming.Value, reason);
        // A TASK A RUNNING SESSION HOLDS GETS NO SECOND ONE (task fedb7f9c, see RunningHolder): a start nobody clicked for
        // answers with the session already on it, whether a slot is free or not. His click (uncapped) asked first
        // (ClaudeTaskActions.AnotherSessionQuestion) and goes on.
        if (capped && RunningHolder(task.Id) is { HasValue: true } holder) return AlreadyHeld(task.Id, holder.Value, reason);
        // A TASK HE HELD STARTS NOTHING OF DESKBAR'S (task baf83d68, review of PR 2): a capped start is a start nobody
        // clicked for (a recurring run, a subtask's session, the manager's or a session's plain `task start`), and the
        // hold says "not now" to all of them. Without this one launched at once on a free slot, or wrote "Waits to start"
        // over the hold and launched later, and its turn then took the hold's line back. Refused with how to go past it;
        // a recurring run is dropped quietly instead (HeldStartDropped), so RecurringRunner does not ask its start-failed
        // question about a run that only waits for him. His own click (uncapped) goes on: it is his act.
        if (capped && HeldByYou(task.Id))
            return HeldStartDropped(reason, ReserveStop.HeldStartRefusal(task.Id));
        // A START FOR A SERVER (remote sessions step 3; server-first placement PR 3, HostedStarts and SessionPlacement): when
        // placement sends the start to a server, or keeps it waiting for one, it leaves this PC's path here, before the
        // queue and the cap, which pace this PC's own sessions only. A folder no server can have, and a start placed on
        // this PC (at once or once it overflows here later), go through StartHere with its cap and busy hold.
        if (toServer(task, folder, model, !capped, () => StartHere(task, folder, model, capped, reason)) is { HasValue: true } sent)
        {
            // HIS CLICK SENT TO A SERVER TAKES A WAITING LOCAL START'S PLACE (review finding 6), as StartHere does: left in
            // the queue, the local start would launch a second session once a slot freed. Its caller hears how this went.
            // Pickup's own line ("waits for", "no one folder") goes with any start, as LaunchOnce takes it back for a start
            // here (Deskbar task 33dbf200): left, the board would go on saying "Start goes now" while the start is sent.
            Current(task.Id).Tap(ClearStartLine);
            if (!capped)
            {
                TakeOutWaitingStart(task.Id, sent.Value);
                // His start lifts his hold (second review, finding 3), as Launch does for a start here: the hold line
                // would otherwise outlive the start he made, and a later check would read it as "held".
                EndHold(task.Id);
            }
            // The windows hear it at once (Deskbar task 0ea9c4b1): the start is now Starting (StartsOnServer), so the Inbox
            // draws the task on top now rather than when the server's session joins. Launch pulses for a start here.
            Pulse();
            return sent.Value;
        }
        return StartHere(task, folder, model, capped, reason);
    }

    /// <summary>
    /// Whether this run's first good list read has settled (SessionKeeper.Settle after it): from then on the running count
    /// and the load are known. HostedStarts asks its restored starts again only then (second review, finding 1).
    /// </summary>
    public bool SettledForStarts() => firstGoodRead is { } at && scheduler.Now - at >= SessionKeeper.Settle;

    /// <summary>
    /// A start that waited for a server when the app closed, asked for again (HostedStarts' restore): placed afresh through
    /// Start, as his click if it was one. A failure is said in the task's thread, as RequeueStart's restored starts do
    /// (second review, finding 6): nobody else is listening for it.
    /// </summary>
    public void RestartSaved(TaskItem task, string folder, bool clicked) =>
        Start(task, folder, capped: !clicked).ToObservable()
            .ObserveOn(scheduler)
            .TakeUntil(stopping)
            .Subscribe(went => went.TapError(error => Say(task.Id, $"The start that waited for a server since before Deskbar restarted failed: {error}")));

    /// <summary>
    /// This PC's road for a start sent to a server before a restart, when placement later puts it here (HostedStarts'
    /// HereAgain): StartHere as its first start went, capped unless it was his click. A failure is said in the thread.
    /// </summary>
    public Task<Result<string>> StartSavedHere(TaskItem task, string folder, bool clicked)
    {
        var went = StartHere(task, folder, Maybe<string>.None, capped: !clicked,
            !clicked ? task.Repeat.HasValue ? WakeReason.Recurring : WakeReason.QueuedStart : WakeReason.UserStart);
        went.ToObservable()
            .ObserveOn(scheduler)
            .TakeUntil(stopping)
            .Subscribe(result => result.TapError(error => Say(task.Id, $"The start that was sent to a server before Deskbar restarted did not start here: {error}")));
        return went;
    }

    // A waiting local start of the task leaves the queue for a start that went another way (a server), and its caller, if
    // any is still listening, hears that start's result. Its "Waits to start" line is HostedStarts' to replace.
    void TakeOutWaitingStart(Guid taskId, Task<Result<string>> instead)
    {
        if (pendingStarts.TryFirst(pending => pending.TaskId == taskId) is not { HasValue: true } waiting) return;
        pendingStarts = ImmutableQueue.CreateRange(pendingStarts.Where(pending => pending.TaskId != taskId));
        instead.ContinueWith(result => waiting.Value.Done.TrySetResult(result.IsCompletedSuccessfully
            ? result.Result
            : Result.Failure<string>("The start did not go.")), TaskContinuationOptions.ExecuteSynchronously);
    }

    // The rest of Start, on this PC: his click taking a waiting start's place, then a free slot or the queue.
    Task<Result<string>> StartHere(TaskItem task, string folder, Maybe<string> model, bool capped, WakeReason reason)
    {
        // HIS CLICK TAKES A WAITING START'S PLACE (task baf83d68, item 8): with waiting starts now outliving a restart, his
        // own start on a task whose start waits would otherwise put a second session on it once the queue let the first
        // go. The waiting one leaves the queue and its line goes, and its caller, if any is still listening, hears how his
        // start went, since that is the start it asked for.
        if (!capped && pendingStarts.TryFirst(pending => pending.TaskId == task.Id) is { HasValue: true } waiting)
        {
            // Its "Waits to start" line goes in Launch, read from the board then rather than from this snapshot, which a
            // caller may have taken before the start was queued (a confirm dialog, a folder pick list).
            pendingStarts = ImmutableQueue.CreateRange(pendingStarts.Where(pending => pending.TaskId != task.Id));
            var went = Launch(task, folder, model, reason);
            went.ContinueWith(result => waiting.Value.Done.TrySetResult(result.IsCompletedSuccessfully
                ? result.Result
                : Result.Failure<string>("The start did not go.")), TaskContinuationOptions.ExecuteSynchronously);
            return went;
        }
        // Task f106a9d2: nor while the Claude login is dead (LoginHoldsStarts); his click (uncapped) still goes.
        // A priority task (Deskbar task 861bbb5a) goes past the queue, the cap and the reserve up to its own 5% floor
        // (PriorityRuns), as his click does.
        if (!capped || PriorityRuns(task) || (pendingStarts.IsEmpty && FreeSlots() > 0 && !ReserveHoldsStarts() && !LoginHoldsStarts())) return Launch(task, folder, model, reason);
        var done = new TaskCompletionSource<Result<string>>();
        pendingStarts = pendingStarts.Enqueue(new PendingStart(task.Id, folder, model, done, reason, scheduler.Now));
        tasks.SetStatusLine(task.Id, StartQueuedLine + StartHeldBecause())
            .TapError(e => trace?.Invoke($"claude sessions: no status line on {task.Id}: {e}"));
        trace?.Invoke($"claude sessions: the start of task {task.Id} waits its turn, {Running()} task sessions are running, the cap is {Cap}");
        return done.Task;
    }

    // The start itself: `claude --bg` in the folder, then the session found and joined (Launched). Counted as running from
    // the moment it goes (ClaudeRunning's "woken within the grace"), keyed by its task since its session id is not known yet.
    // `reason` and the moment it goes are carried to the join (StartClaim.Wake) for the wake ledger.
    //
    // A START THAT GOES TAKES BACK DESKBAR'S WAITING LINES (task baf83d68, review of PR 2). Every start, however it went
    // (a slot was free, ReleaseStarts, his click, Start anyway), takes a "Waits to start" line back, read from the board
    // as it is now: a line left over from before a restart would otherwise make RequeueStart queue a second start of a
    // task that already has its session. His own start (user-start) takes his hold back too: starting the task is what
    // the hold's line asks for. Capped starts never reach a held task (Start refuses them, and the pipe's plain
    // `task start` refuses before it gets here, RemoteControl.TaskStart).
    //
    // ONE START IN FLIGHT PER TASK (Deskbar task ef2b68c9; Petre, a task page listing two sessions joined in the same
    // minute: "why 2 sessions?"). Measured on 2026-12-01: the add box's play button started task f6ebbe9c in the
    // background at 06:01:14 and opened the task's window (Offer, task 2d3ccb8d), which showed "No Claude session yet" and
    // the "Start Claude on this" button, since `claude --bg` takes a few seconds to answer and the list longer to show the
    // session. A click on that button at 06:01:17 found no running session to ask about (Offer's HasRunningSession reads the
    // list) and launched a second session, with a terminal. So a start of a task whose start is still going (from here
    // until Launched has found the session or given up) launches nothing: its caller gets the first start's result, the
    // same session. A clicked start attaches no terminal to it any more (task 4bbdcaf7, ClaudeTaskActions.Offer): the
    // session stays in the background, as the first start's did. `Starting` tells the windows, so the button is not offered meanwhile (TaskRowView.Starting).
    // Never faults: an error is a failed Result, as Launch's callers already took a faulted start.
    Task<Result<string>> Launch(TaskItem task, string folder, Maybe<string> model, WakeReason reason)
    {
        if (launching.TryGetValue(task.Id, out var going)) return AlreadyStarting(task.Id, going, reason);
        // Registered BEFORE the launch is subscribed, so a launch that ends at once (in the tests, on an immediate
        // scheduler) still finds its own entry to take out (LaunchEnded).
        var done = new TaskCompletionSource<Result<string>>();
        launching = launching.SetItem(task.Id, done.Task);
        // When the launch began, before `claude --bg` runs (Deskbar task 517b54c2, AwaitsFirstTurn): a fresh session's first
        // prompt hook usually lands before the list shows it, so a turn is compared with this time, not the launch's end.
        var began = scheduler.Now;
        Pulse();
        LaunchOnce(task, folder, model, reason).Subscribe(
            result => LaunchEnded(task.Id, done, result, began),
            error => LaunchEnded(task.Id, done, Result.Failure<string>(error.Message), began));
        return done.Task;
    }

    // A start asked for while the task's start is in flight (see Launch): told in the trace, answered by that start.
    Task<Result<string>> AlreadyStarting(Guid taskId, Task<Result<string>> going, WakeReason reason)
    {
        trace?.Invoke($"claude sessions: task {taskId} is already starting a session, so this start ({reason}) gets that one");
        return going;
    }

    // A start asked for while the task's last start waits for its session to be listed (see Start, task 2d7d202f): nothing is
    // launched. Answered with LateListing's marker, so every caller says it in the thread only, as it says the late line.
    Task<Result<string>> StillComing(Guid taskId, string shortId, WakeReason reason)
    {
        trace?.Invoke($"claude sessions: task {taskId} waits for its started session {shortId} to be listed, so this start ({reason}) launches nothing");
        return Task.FromResult(Result.Failure<string>(LateListing.StillComingLine(shortId)));
    }

    // A START ON A TASK A RUNNING SESSION ALREADY HOLDS (Deskbar task fedb7f9c). Measured on 2026-11-29: the manager's
    // `task start a7604100` waited behind the cap, a session (52f88929) began work on the task meanwhile, and at 06:24 the
    // waiting start's turn came and launched a second session (44d73f70) on a task whose first one was live and busy. The
    // newcomer noticed and stopped itself, but only after paying its whole start-up. The pipe's `task start` refuses a held
    // task (RemoteControl.TaskStart, Deskbar-reports #29), yet only at the moment it is asked; a start that queued before any
    // session was on the task was never asked again when its turn came. So Start asks for a capped start, and ReleaseStarts
    // asks again as each waiting start's turn comes.
    //
    // The holder is TaskBoard.Holder's: the earliest-joined live session on the open task that a process runs. A session
    // the list shows WITHOUT a process (a finished background session Claude Code still lists, ClaudeAgent.HasProcess)
    // takes no turn until something resumes it, so it holds nothing and the start goes, as before. One the list does not
    // show keeps the board's word, as ClaudeTaskActions.Running has it: the list is a poll old, and in ReleaseStarts the
    // same poll's Reconcile has just ended every board session the list leaves out.
    Maybe<TaskSession> RunningHolder(Guid taskId) =>
        tasks.Board.Holder(taskId, "", session =>
            lastLive.TryFirst(agent => agent.SessionId == session.Id).Map(agent => agent.HasProcess).GetValueOrDefault(true));

    // Answered as AlreadyStarting answers a start in flight: with the session that is already on the task, so a caller
    // that awaits the start (the pipe's quiet start, RecurringRunner, Start when there's room, a start back after a
    // restart) hears success and says nothing. Told in the trace only: the task shows its session, and a thread line for
    // a start that was not needed would only be noise.
    Task<Result<string>> AlreadyHeld(Guid taskId, TaskSession holder, WakeReason reason)
    {
        trace?.Invoke($"claude sessions: task {taskId} already has a running session ({holder.Id}), so this start ({reason}) launches nothing");
        return Task.FromResult(Result.Success(holder.Id));
    }

    // The start's own end (see Launch): it leaves `launching`, only if the entry is still its own, the windows hear it,
    // then its callers do.
    void LaunchEnded(Guid taskId, TaskCompletionSource<Result<string>> done, Result<string> result, DateTimeOffset began)
    {
        if (launching.TryGetValue(taskId, out var going) && going == done.Task) launching = launching.Remove(taskId);
        // A start that went (its session found, or only listed late: the claim still joins it) waits for its first turn
        // in the Inbox's Starting section (AwaitsFirstTurn). A start that failed outright has nothing to wait for.
        if (result.IsSuccess || LateListing.Says(result.Error)) AwaitFirstTurn(taskId, began);
        Pulse();
        done.TrySetResult(result);
    }

    // THE GAP BETWEEN "STARTING" AND "WORKING NOW" (Deskbar task 517b54c2; Petre: "just added a task to deskbar; appeared
    // at the top as pending and disappeared immediately", then "when i add a task it goes from the top, pending, to under
    // it, starting, working, question, etc." and "i want that progression in the inbox"). `launching` ends the moment the
    // list shows the new session, but the Inbox only calls the task Working now once a turn of that session is seen (the
    // list's busy flag or the session's first UserPromptSubmit hook, ClaudeTaskActions.WorkingCount). In between the line
    // fell to wherever an idle or sessionless task goes (Idle, Not started, or a day under Recent), below every running
    // line and every question, and came back on top a few seconds later: from where he sat, it vanished. So a start that
    // went keeps its task under Starting until its first turn is seen, for at most FirstTurnWait from the launch, and only
    // out of those quiet sections (InboxTabs.ForStarting): a question, a permission prompt or a hold still shows where it
    // belongs. A turn counts from when the launch began, since the first prompt hook usually lands before the list shows
    // the session (ClaudeActivity.TurnBeganSinceList measured 11:04:30 against a join at 11:04:36). Only the Inbox reads
    // this (TasksBoard's `freshStart`), never the Start button, the run chip or `task hand-off`, which go by `Starting`:
    // a session waiting on a question at its start (WaitingAtStart) must stay offered there.
    ImmutableDictionary<Guid, DateTimeOffset> firstTurnAwaited = ImmutableDictionary<Guid, DateTimeOffset>.Empty;

    /// <summary>How long a start that went is kept under the Inbox's Starting while no turn of it is seen.</summary>
    internal static readonly TimeSpan FirstTurnWait = TimeSpan.FromSeconds(90);

    // `began` is when the launch began (Launch), the time a turn must be at or after to count as this start's.
    void AwaitFirstTurn(Guid taskId, DateTimeOffset began)
    {
        // Entries whose wait has run out are dropped here, so the map holds only the starts of the last FirstTurnWait.
        var now = scheduler.Now;
        firstTurnAwaited = firstTurnAwaited.RemoveRange(firstTurnAwaited.Where(e => now - e.Value >= FirstTurnWait).Select(e => e.Key))
            .SetItem(taskId, began);
        // One redraw when the wait runs out, so a session that never began a turn (or whose turn no hook reported) leaves
        // Starting by itself rather than at the next unrelated repaint.
        scheduler.Schedule(FirstTurnWait, Pulse);
    }

    /// <summary>
    /// Whether the task's last start went and no turn of its sessions has been seen since (see the comment above
    /// <c>firstTurnAwaited</c>), for at most <see cref="FirstTurnWait"/>; only while the task is in progress with no
    /// question, so a task that asks or finishes leaves Starting at once. The Inbox draws such a task under Starting.
    /// </summary>
    public bool AwaitsFirstTurn(TaskItem task) =>
        firstTurnAwaited.TryGetValue(task.Id, out var since)
        && scheduler.Now - since < FirstTurnWait
        && task.Status == TaskStatus.InProgress && task.Question.HasNoValue
        && !task.Sessions.Any(session => tasks.TurnsStarted.TryGetValue(session.Id, out var turn) && turn >= since);

    /// <summary>
    /// Whether a start of the task is in flight (see Launch): asked for, and its session not yet found or given up on.
    /// The task's window leaves "Start Claude on this" out meanwhile (TaskRowView.Starting); the change pulses
    /// TakingMessageChanged, so the windows redraw.
    /// </summary>
    // A start sent to a server counts too (Deskbar task 0ea9c4b1, StartsOnServer): it never enters `launching`.
    public bool Starting(Guid taskId) => launching.ContainsKey(taskId) || StartsOnServer(taskId);

    /// <summary>
    /// Whether a start of the task is under way to a paired server (HostedStarts.Starts, Deskbar task 0ea9c4b1), which
    /// <see cref="Starting"/> counts as a start in flight. Left unset (tests, a PC never paired), none is.
    /// </summary>
    public Func<Guid, bool> StartsOnServer { get; set; } = _ => false;

    // The starts in flight, by task (see Launch), each with the result its callers wait for. UI thread only.
    ImmutableDictionary<Guid, Task<Result<string>>> launching = ImmutableDictionary<Guid, Task<Result<string>>>.Empty;

    IObservable<Result<string>> LaunchOnce(TaskItem task, string folder, Maybe<string> model, WakeReason reason) =>
        Observable.Defer(() =>
            {
                Current(task.Id).Tap(ClearStartLine);
                if (reason == WakeReason.UserStart) EndHold(task.Id);
                Woke(StartKey(task.Id));
                // Pickup's own lines ("no one folder", task 54139aa1; "waits for", task 33dbf200) are not part of the brief:
                // the start just taken back said them.
                var briefed = TaskPickup.IsPickupLine(task.StatusLine) ? task with { StatusLine = "" } : task;
                return Observable.Return((Arguments: ClaudeStart.Arguments(briefed, model.GetValueOrDefault(manager.State.ClaudeTaskModelInEffect),
                    ClaudeSkills.SkillOf(task.Title).Map(skill => KnowsSkill(folder, skill)).GetValueOrDefault(false),
                    // Only asks a session to shorten a long typed title when the user chose that (task 07485e7f).
                    manager.State.ClaudeShortensTitlesInEffect), Issued: scheduler.Now));
            })
            .SelectMany(prepared => OffThread(() => RunStart(prepared.Arguments, folder)).Select(run => (run, prepared.Issued)))
            .Do(started => { if (started.run.WithoutBypass) trace?.Invoke($"claude sessions: task {task.Id} start retried without {ClaudeStart.BypassInCycle}, because this machine has not accepted the bypass disclaimer ({(started.run.Launched.IsSuccess ? "the retry started" : "the retry failed too")})"); })
            .SelectMany(started => Launched(task, folder, started.run.Launched, (started.Issued, reason)))
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure<string>(ClosedBeforeFound));

    // A task's `claude --bg` start, tried once more without ClaudeStart.BypassInCycle when Claude Code refuses that flag
    // because this machine never accepted the bypass disclaimer (ClaudeStart.BypassRefused, task 99dd709f). Without the
    // retry no task could start on such a machine. Runs off the UI thread (OffThread); WithoutBypass tells the caller,
    // back on the UI thread, to note the second try in the trace. Any other failure, and a retry's own failure, go on as
    // they are.
    async Task<(Result<string> Launched, bool WithoutBypass)> RunStart(IReadOnlyList<string> arguments, string folder)
    {
        var first = await cli.Run(arguments, folder, LaunchTimeout);
        if (first.IsSuccess || !ClaudeStart.BypassRefused(first.Error) || !arguments.Contains(ClaudeStart.BypassInCycle))
            return (first, false);
        return (await cli.Run(ClaudeStart.WithoutBypass(arguments), folder, LaunchTimeout), true);
    }

    /// <summary>
    /// The usage investigator's start (usage watch step 2, UsageInvestigationActions): `claude` with
    /// <paramref name="arguments"/> (UsageInvestigator.StartArguments: its model, its tool lists, its brief) in its own
    /// <paramref name="folder"/>, then found and joined to its <paramref name="task"/> as Start's sessions are, so it is
    /// that task's session from then on (its hooks, its comments, the keeper). Uncapped (section 4 of the design: the
    /// investigation is about the spend, so it must not wait behind the sessions it looks into), and recorded in the wake
    /// ledger as <paramref name="reason"/> (usage-investigation, or memory-investigation for the memory investigator), so its own cost is told apart in the next digest. Called on the UI thread; the
    /// returned task completes there with the session id.
    /// </summary>
    public Task<Result<string>> StartInvestigator(TaskItem task, string folder, IReadOnlyList<string> arguments,
        WakeReason reason = WakeReason.UsageInvestigation) =>
        Observable.Defer(() =>
            {
                Woke(StartKey(task.Id));
                return Observable.Return(scheduler.Now);
            })
            .SelectMany(issued => OffThread(() => cli.Run(arguments, folder, LaunchTimeout)).Select(launched => (Launched: launched, Issued: issued)))
            .SelectMany(started => Launched(task, folder, started.Launched, (started.Issued, reason)))
            .Catch((Exception e) => Observable.Return(Result.Failure<string>(e.Message)))
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure<string>(ClosedBeforeFound))
            .ToTask();

    /// <summary>The status line a start waiting for a free slot puts on its task (see Start), before the reason.</summary>
    internal const string StartQueuedLine = UsagePace.StartQueuedLine;

    // A START HE HELD, DROPPED (task baf83d68, review of PR 2). A recurring run's caller is RecurringRunner, which treats a
    // failure as a start Claude could not make: it says "Could not start a scheduled run" and asks StartFailedQuestion,
    // which stops the later runs. A run that only waits for his hold is not that, so it is never completed, as Dispose
    // leaves its starts (the header's HELD STARTS LIVE IN MEMORY ONLY): the runner's StartingFor lapses and this
    // occurrence is skipped, as one held across a restart is. Any other caller hears `why`.
    static Task<Result<string>> HeldStartDropped(WakeReason reason, string why) =>
        reason == WakeReason.Recurring
            ? new TaskCompletionSource<Result<string>>().Task
            : Task.FromResult(Result.Failure<string>(why));

    // A waiting start of a task he held: its caller hears it as Start's refusal (HeldStartDropped), a recurring one not at
    // all.
    static void DropHeldStart(PendingStart pending)
    {
        if (pending.Reason != WakeReason.Recurring)
            pending.Done.TrySetResult(Result.Failure<string>("The task was held before its start went."));
    }

    // A capped start waiting for a free slot, with what Start was given and the task its caller awaits.
    // Asked: when it was asked for, StartOrder's last key (task 6f5463e6); a start back after a restart carries its task's
    // Created, the nearest record of that (RequeueStart).
    sealed record PendingStart(Guid TaskId, string Folder, Maybe<string> Model, TaskCompletionSource<Result<string>> Done, WakeReason Reason, DateTimeOffset Asked);

    ImmutableQueue<PendingStart> pendingStarts = ImmutableQueue<PendingStart>.Empty;

    // Whether starts wait in memory (above: closing Deskbar ends them quietly and skips a recurring run). An update
    // installing by itself does not restart while any does (App.RestartIfAway).
    internal bool HoldsStarts => !pendingStarts.IsEmpty;

    // THE CAP'S BOOKKEEPING (C2 and C3). When Deskbar last woke or started each session (or "start:<task id>" for a start
    // whose session is not known yet), for ClaudeRunning: a session woken within the grace counts as running until the
    // list shows it. Entries older than the grace go on the next wake.
    ImmutableDictionary<string, DateTimeOffset> wokenAt = ImmutableDictionary<string, DateTimeOffset>.Empty;

    void Woke(string key)
    {
        var now = scheduler.Now;
        wokenAt = wokenAt.Where(pair => now - pair.Value < SessionKeeper.Grace).ToImmutableDictionary().SetItem(key, now);
    }

    // A start's key ("start:<task id>") stands in for a session id that was not known yet. Once the id is known the entry
    // moves to it with its own time, so the grace is not restarted: ClaudeRunning then counts the session once, as the
    // listed one, instead of as that session and the key. A start that failed has no session, so its key goes.
    static string StartKey(Guid taskId) => $"start:{taskId}";

    void StartKnown(Guid taskId, string sessionId)
    {
        if (wokenAt.TryGetValue(StartKey(taskId), out var at))
            wokenAt = wokenAt.Remove(StartKey(taskId)).SetItem(sessionId, at);
    }

    void StartFailed(Guid taskId) => wokenAt = wokenAt.Remove(StartKey(taskId));

    // The effective cap: the usage pace under the setting (ClaudeSessions.Pace.cs, UsagePace), the setting itself while
    // pacing is off or nothing was read.
    int Cap => CurrentPace().Pace;

    // How many more may start or wake now: the cap less the task sessions running (the manager left out, KeeperView). The
    // hooks' turn marks go along (task 777a8519): a session whose Stop came after its last prompt is idle even when the
    // list still calls it busy/working, so it no longer holds a slot for as long as a background job of its own runs.
    int FreeSlots() => ClaudeRunning.FreeSlots(Cap, Running());

    // How many task sessions run now, as the cap counts them (ClaudeRunning). The trace lines print this measured count
    // since task f9b7a6cc: they used to print the cap in its place, so "10 task sessions are running" was the limit, not
    // a measurement, and could not show the cap being passed by the user's own starts.
    int Running() => ClaudeRunning.Count(KeeperView(lastLive.ToList()), wokenAt, scheduler.Now, tasks.TurnsStarted, tasks.TurnsEnded);

    // The same count for a server's cap and load report (server-first placement PR 2, RemoteHosting and HostLoadReporter): the
    // sessions in a turn, hosted ones included (they are in this PC's `claude agents` list). Read off the UI thread: every
    // input is an immutable snapshot swapped whole.
    internal int SessionsInTurn() => Running();

    // Whether a listed session is in a turn, for Compact's and Clear's "press Stop first" refusals (task c33113c5): listed
    // in a turn (not TurnOver) and no Stop hook since its last prompt, the rule the page's working mark and its Stop button
    // follow (ClaudeActivity's header). A session whose turn ended while a background job of its own runs on can stay
    // listed busy/working; refusing it would ask for a Stop the page no longer offers. Safe off the UI thread: TurnsStarted
    // and TurnsEnded are immutable snapshots.
    bool InTurn(ClaudeAgent agent) =>
        !agent.TurnOver && !ClaudeRunning.TurnEndedByHook(agent.SessionId, tasks.TurnsStarted, tasks.TurnsEnded);

    /// <summary>
    /// The task sessions running now as the cap counts them, and the cap (task f9b7a6cc): the bar's footer shows these,
    /// "8/10". The Inbox's Claude card showed them too until it counted working lines instead (the pace moves the cap on
    /// every poll, and this count follows the cap's rules, not the lines' marks). Running can pass the cap, since the
    /// user's own starts, clicks and comments are not held.
    /// </summary>
    // Started anyway counted apart (task 3206e543, ClaudeSessions.UsageLog.cs), never more than the running count.
    public ClaudeSlots Slots()
    {
        var running = Running();
        var anyway = RunningAnyway();
        return new(running, Cap, Math.Min(running, anyway.Count), string.Join(", ", anyway.Select(TitleOf)));
    }

    /// <summary>
    /// Whether the cap on running task sessions is reached (C3 of the limit-resume fix): a message Deskbar wrote then goes
    /// to its session's inbox instead of resuming it (CommentWaker). The user's own comment is not held.
    /// </summary>
    public bool AtCap() => FreeSlots() == 0;

    /// <summary>
    /// A message went into the inbox of a listed, idle session with a live waiter (CommentWaker): its waiter wakes it in a
    /// moment, so it counts as running for the cap until the list shows it busy (ClaudeRunning).
    /// </summary>
    public void NoteWoken(string sessionId) => Woke(sessionId);

    // Every poll: the waiting starts go, in StartOrder's order, while slots are free: a task that never had a session
    // first, then the important ones, then the order they were asked in (task 6f5463e6: the keeper's QueueOrder, used here
    // before, put the most recently updated first, and under a pace of 1 a start asked for at 15:02 watched two later ones
    // go ahead of it). A task closed or gone meanwhile is answered with the refusal and leaves the queue; the status line
    // Start wrote is taken back as the start goes.
    void ReleaseStarts()
    {
        if (pendingStarts.IsEmpty)
        {
            // The queue the reserve held has drained: the one-a-minute pacing after it ends (ReserveHoldsStarts).
            if (lastInReserve is not null && !InReserve().HasValue) (lastInReserve, lastReserveRelease) = (null, null);
            return;
        }
        // A task closed or gone while its start waited leaves the queue now, not when a slot frees (second review of task
        // 6ea4e6fb): inside the reserve no slot frees for hours, and its "Waits to start" line would stay on a closed task
        // meanwhile. Its caller hears the closed-task refusal, which the add box and Start when there's room keep quiet
        // about (ClaudeTaskActions.QueuedStartFailed).
        var gone = pendingStarts.Where(pending => Current(pending.TaskId) is not { HasValue: true } task || !task.Value.IsOpen).ToList();
        gone.ForEach(pending =>
        {
            Current(pending.TaskId).Tap(ClearStartLine);
            pending.Done.TrySetResult(Result.Failure<string>(Deskbar.Core.Control.RemoteControl.ClosedTaskRefusal));
        });
        if (gone.Count > 0) pendingStarts = ImmutableQueue.CreateRange(pendingStarts.Where(pending => !gone.Contains(pending)));
        // A session began work on the task while its start waited (task fedb7f9c, RunningHolder): the start leaves the
        // queue now and launches nothing, its "Waits to start" line goes, and its caller gets that session. Every poll, not
        // only when a slot frees: inside the reserve none frees for hours, and the line would sit meanwhile on a task a
        // session works on. Taken out before StartOrder and the loop below, so it never takes a slot from the next start.
        var held = pendingStarts
            .Select(pending => (Pending: pending, Holder: RunningHolder(pending.TaskId)))
            .Where(pair => pair.Holder.HasValue)
            .ToList();
        // ONE THREAD LINE SAYS SO (review of the branch): the holder may be a terminal left at its prompt, not working, and
        // if it then closes nothing starts the task. Its caller heard "under way" long ago, so the thread is the only place
        // that can tell why the start never came. Start's own immediate answer (AlreadyHeld) needs none: its caller is
        // still listening.
        held.ForEach(pair =>
        {
            Current(pair.Pending.TaskId).Tap(ClearStartLine);
            Say(pair.Pending.TaskId, $"The start that waited for a slot launched nothing: session {pair.Holder.Value.Id[..Math.Min(8, pair.Holder.Value.Id.Length)]} is already running on this task. Start it again if that session ends without the work done.");
            pair.Pending.Done.TrySetResult(AlreadyHeld(pair.Pending.TaskId, pair.Holder.Value, pair.Pending.Reason).Result);
        });
        if (held.Count > 0) pendingStarts = ImmutableQueue.CreateRange(pendingStarts.Where(pending => held.All(pair => pair.Pending != pending)));
        // A start of a task that a server has, or that waits for one (HostedStarts.Waits, review finding 6), leaves the queue
        // and launches nothing: the server's session, or the waiting placement, is the task's start.
        var elsewhere = pendingStarts.Where(pending => WaitsForServer(pending.TaskId)).ToList();
        elsewhere.ForEach(pending => pending.Done.TrySetResult(Result.Success(Remote.HostedStarts.Sent)));
        if (elsewhere.Count > 0) pendingStarts = ImmutableQueue.CreateRange(pendingStarts.Where(pending => !elsewhere.Contains(pending)));
        pendingStarts = ImmutableQueue.CreateRange(StartOrder.Of(pendingStarts, pending => Current(pending.TaskId), pending => pending.Asked));
        // A priority start (Deskbar task 861bbb5a) sorts to the head (StartOrder) and goes while PriorityRuns lets it, slot
        // or not; the others go as before, one per free slot outside the reserve.
        while (!pendingStarts.IsEmpty
               && (PriorityRuns(pendingStarts.Peek().TaskId) || (FreeSlots() > 0 && !ReserveHoldsStarts() && !LoginHoldsStarts())))
        {
            pendingStarts = pendingStarts.Dequeue(out var next);
            var task = Current(next.TaskId);
            task.Tap(ClearStartLine);
            if (task.HasNoValue || !task.Value.IsOpen)
            {
                next.Done.TrySetResult(Result.Failure<string>(Deskbar.Core.Control.RemoteControl.ClosedTaskRefusal));
                continue;
            }
            // Held by him since it was queued (task baf83d68): Hold takes its task's waiting start out, so this is only a
            // safety net, and it ends the start as Start's refusal does.
            if (HeldByYou(next.TaskId))
            {
                DropHeldStart(next);
                continue;
            }
            trace?.Invoke($"claude sessions: the waiting start of task {next.TaskId} goes, a slot is free");
            NoteReserveRelease();
            // Launch never faults (its errors are failed Results), so the result is all there is to pass on.
            Launch(task.Value, next.Folder, next.Model, next.Reason)
                .ContinueWith(went => next.Done.TrySetResult(went.Result), TaskContinuationOptions.ExecuteSynchronously);
        }
        if (!pendingStarts.IsEmpty)
            Hold("cap:starts", $"claude sessions: {pendingStarts.Count()} starts wait their turn, {Running()} task sessions are running, the cap is {Cap}");
    }

    /// <summary>The status line a resume the cap holds puts on its task (NoteQueuedResumes), before the reason.</summary>
    internal const string ResumeQueuedLine = UsagePace.ResumeQueuedLine;

    /// <summary>
    /// The status line a task carries while its big, cold session is compacted before a click or a message resumes it
    /// (CompactBeforeWake, task a19a4516). Taken back once the compaction ends.
    /// </summary>
    internal const string CompactingLine = "Compacting the conversation before resuming";

    // THE TASK LINE SAYS "COMPACTING" WHILE IT RUNS (task a19a4516; Petre picked "status line only", no Shift+click skip).
    // A click on a big, cold session compacts it first (task 9368d342), and that takes 20 to 60 seconds in which the click
    // shows nothing: the thread's announcement is seen only with the task's page open. So CompactBeforeWake puts
    // CompactingLine on the task for the compaction and gives the line it had back afterwards, unless something wrote
    // another one meanwhile. A "Waits to resume" line is not given back: the wake took the session out of the queue, so
    // NoteQueuedResumes would only take it back again on the next poll. Keyed by task, holding the line it had before.
    // In memory only: a CompactingLine no compaction here stands behind (Deskbar closed during one) is taken back on the
    // next poll (ClearStaleCompactingLines).
    //
    // Deskbar's own RECORD lines are never covered (KeepsItsLine, review of the branch). The reserve's and the busy
    // machine's "Told to carry on" lines are what their carry-on memory is pruned against every poll (carriedOn,
    // busyCarriedOn): hidden for the 20 to 60 seconds of a compaction, that memory went, and once the line came back the
    // next poll sent a second "carry on". The same goes, more mildly, for a hold, a reserve stop, a limit stop and a
    // queued start, which the keeper, keep-warm and the Inbox read off the line. Those tasks keep their line; the thread's
    // announcement still says the compaction runs.
    //
    // Counted per task: two sessions of one task can compact at once (a click on an older session while a comment wakes
    // the latest), and the line goes back only when the last of them ends, to what it was before the first began.
    ImmutableDictionary<Guid, (int Running, string Before)> compactingLines =
        ImmutableDictionary<Guid, (int Running, string Before)>.Empty;

    // Whether a task's line is a record Deskbar reads back and must not be covered by CompactingLine (see above).
    static bool KeepsItsLine(TaskItem task) =>
        ReserveMarked(task)
        || task.StatusLine.StartsWith(LimitLine, StringComparison.Ordinal)
        || task.StatusLine.StartsWith(StartQueuedLine, StringComparison.Ordinal);

    // Puts CompactingLine on an open task, keeping the line it had (on `scheduler`). A second compaction of the same task
    // while one runs only counts itself in: the saved line stays the first one's, not CompactingLine. A "Waits to resume"
    // line is saved as empty (see above).
    void ShowCompacting(Guid taskId)
    {
        if (compactingLines.TryGetValue(taskId, out var running))
        {
            compactingLines = compactingLines.SetItem(taskId, (running.Running + 1, running.Before));
            return;
        }
        Current(taskId)
            .Where(task => task.IsOpen && !KeepsItsLine(task))
            .Tap(task =>
            {
                compactingLines = compactingLines.SetItem(taskId,
                    (1, task.StatusLine.StartsWith(ResumeQueuedLine, StringComparison.Ordinal) ? "" : task.StatusLine));
                tasks.SetStatusLine(taskId, CompactingLine)
                    .TapError(e => trace?.Invoke($"claude sessions: no compacting line on {taskId}: {e}"));
            });
    }

    // A compaction ended (done, failed or dropped). When it was the task's last one, the task gets its old line back, if
    // it still shows CompactingLine: a line something else wrote meanwhile stands. A task ShowCompacting left alone (a
    // record line, a closed task) has no entry, so nothing happens.
    void EndCompacting(Guid taskId)
    {
        if (!compactingLines.TryGetValue(taskId, out var running)) return;
        if (running.Running > 1)
        {
            compactingLines = compactingLines.SetItem(taskId, (running.Running - 1, running.Before));
            return;
        }
        compactingLines = compactingLines.Remove(taskId);
        Current(taskId)
            .Where(task => task.IsOpen && task.StatusLine == CompactingLine)
            .Tap(task => tasks.SetStatusLine(task.Id, running.Before)
                .TapError(e => trace?.Invoke($"claude sessions: compacting line not taken back on {task.Id}: {e}")));
    }

    // Every poll: a CompactingLine with no compaction behind it was left by a Deskbar that closed during one. Open tasks
    // only, as in NoteQueuedResumes (task f9b7a6cc). The line it had before is lost with that process, so it goes empty.
    void ClearStaleCompactingLines() =>
        tasks.Board.Tasks
            .Where(task => task.IsOpen && task.StatusLine == CompactingLine && !compactingLines.ContainsKey(task.Id))
            .ToList()
            .ForEach(task => tasks.SetStatusLine(task.Id, "")
                .TapError(e => trace?.Invoke($"claude sessions: stale compacting line not cleared on {task.Id}: {e}")));

    // A RESUME THE CAP HOLDS SAYS SO (task 777a8519). After the 23:10 reset on 2026-11-28 a session waited an hour behind
    // the cap with nothing on its task to say why: Deskbar takes its "Stopped on the usage limit until ..." line back at the
    // reset (ClearLimitLines), so the task only looked asleep, and Petre asked "why sleeping?". Now every poll, while the
    // cap is reached, each task with a resume in the queue gets ResumeQueuedLine and the reason; the line is taken back
    // from any task whose resume is no longer queued (it went, was dropped, or the queue emptied on an unreadable list).
    // A queued task keeps its line while a freed slot lets the queue move, rather than losing it and getting it back each
    // time the cap is reached again. Only an empty line or one already Deskbar's is written, never the session's own, and
    // only when the text changes, so a long wait costs one save per task rather than one per poll. The resume in flight
    // has left the queue already, so its line goes on the next poll, unless its session has written its own by then.
    void NoteQueuedResumes()
    {
        var queued = queue.Select(resume => resume.TaskId).ToHashSet();
        // Pacing step 4: with a free slot, what holds the queue can be the reload spread (ClaudeSessions.Reloads.cs); its
        // line goes on the queued cold resumes' tasks only, since a warm one is never held by it.
        var spread = AtCap() ? Maybe<(string Reason, IReadOnlySet<Guid> Tasks)>.None : SpreadReason();
        var line = ResumeQueuedLine + spread.Map(held => held.Reason).GetValueOrDefault(HeldBecause("runs"));
        var lined = spread.Map(held => held.Tasks).GetValueOrDefault(queued);
        tasks.Board.Tasks
            // Open tasks only: a closed task's line cannot be set (TaskService refuses it), and trying again on every poll
            // wrote "status line not cleared ... The task is closed." into the trace 74 times in twenty minutes (task
            // f9b7a6cc). A closed task is not listed among the Claude lines anyway; reopened, it is cleared on the next poll.
            .Where(task => task.IsOpen && task.StatusLine.StartsWith(ResumeQueuedLine, StringComparison.Ordinal) && !queued.Contains(task.Id))
            .ToList()
            .ForEach(task => tasks.SetStatusLine(task.Id, "")
                .TapError(e => trace?.Invoke($"claude sessions: status line not cleared on {task.Id}: {e}")));
        // A WAITING START'S LINE FOLLOWS THE REASON TOO (task baf83d68, item 5). Start writes "Waits to start: " and the
        // reason once, when it queues; since the reason names what holds it and how many run ("usage pace allows 1 session now, 6 at most",
        // UsagePace.QueuedReason), a line written once would go stale for hours. So every poll each waiting start's line
        // is written again when its words changed, as the resumes' below are. Only a line that is still Start's own.
        if (!pendingStarts.IsEmpty)
        {
            var waiting = pendingStarts.Select(pending => pending.TaskId).ToHashSet();
            var startLine = StartQueuedLine + StartHeldBecause();
            tasks.Board.Tasks
                .Where(task => waiting.Contains(task.Id) && task.IsOpen && task.StatusLine != startLine
                    && task.StatusLine.StartsWith(StartQueuedLine, StringComparison.Ordinal))
                .ToList()
                .ForEach(task => tasks.SetStatusLine(task.Id, startLine)
                    .TapError(e => trace?.Invoke($"claude sessions: no status line on {task.Id}: {e}")));
        }
        if (queue.IsEmpty || (!AtCap() && spread.HasNoValue)) return;
        tasks.Board.Tasks
            .Where(task => lined.Contains(task.Id) && task.IsOpen && task.StatusLine != line
                // A "Working on it" line a session that ended never replaced is Deskbar's too (WorkingLine, task 4d3c26c6).
                && (task.StatusLine.Length == 0 || WorkingLine.Is(task.StatusLine) || task.StatusLine.StartsWith(ResumeQueuedLine, StringComparison.Ordinal)))
            .ToList()
            .ForEach(task => tasks.SetStatusLine(task.Id, line)
                .TapError(e => trace?.Invoke($"claude sessions: no status line on {task.Id}: {e}")));
    }

    /// <summary>
    /// The folders a task's session may start in (the App's ClaudeTaskActions.Folders), for RequeueStart. None known (the
    /// tests' default): a waiting start left over from before a restart cannot be put back, and its line is taken back.
    /// </summary>
    public Func<TaskItem, IReadOnlyList<string>> FoldersOf { get; set; } = _ => [];

    // A WAITING START OUTLIVES A RESTART (task baf83d68, item 8). The task's "Waits to start" line, saved in tasks.json, is
    // all that is left of a start that waited when Deskbar closed. With one folder to start in it goes back in the queue,
    // as the start nobody clicked for it was (recurring for a repeating task, queued-start otherwise), and waits its turn
    // behind the pace and the cap as before; ReleaseStarts lets it go. Nobody awaits it any more (the pipe's caller and
    // RecurringRunner went with the old process), so a failure of it is said in the thread here, on `scheduler`, and not
    // once Deskbar is closing. The model it was asked for was in memory only, so it starts on the default model. With
    // several folders, or none, the start cannot be guessed: the line goes and the thread says so, so Petre can start it
    // again.
    //
    // THE SAVED FOLDER FIRST (task 6ea4e6fb, WaitingStartsSaved): the folder the start was asked for, kept in
    // waiting-starts.json while it waited, wins over the folders known now, as long as it still exists. Only a start with
    // no saved folder (one queued before this file existed, or a file that could not be written) falls back to the one
    // known folder, and is dropped without one.
    //
    // A SORT-OUT START (final review, M2; ClaudeTaskActions.StartSortOut) goes back as it was asked for: in the sort-out
    // folder, on SortOutSession.Model, never in a folder guessed for the task (the guesses leave the sort-out folder out on
    // purpose, ClaudeTaskActions.Folders, so they would start the sort-out session in some repo, on the default model). A
    // failure takes the flag back by the same rule StartSortOut's has (SortOutSession.StartErrorTakesFlagBack), so triage
    // is not left skipping a task nothing will sort out.
    void RequeueStart(TaskItem task)
    {
        if (task.SortingOut)
        {
            RequeueSortOutStart(task);
            return;
        }
        var saved = savedStartFolders.TryGetValue(task.Id, out var kept) && folderExists(kept) ? Maybe.From(kept) : Maybe<string>.None;
        if (saved.Or(() => FoldersOf(task) is [var only] ? Maybe.From(only) : Maybe<string>.None) is not { HasValue: true } known)
        {
            ClearStartLine(task);
            Say(task.Id, "The start that waited for a slot when Deskbar closed was dropped: its folder is not known. Start it again.");
            return;
        }
        var folder = known.Value;
        var done = new TaskCompletionSource<Result<string>>();
        done.Task.ToObservable()
            .ObserveOn(scheduler)
            .TakeUntil(stopping)
            .Subscribe(went => went.TapError(error => Say(task.Id, $"The start that waited since before Deskbar restarted failed: {error}")));
        pendingStarts = pendingStarts.Enqueue(new PendingStart(task.Id, folder, Maybe<string>.None, done,
            task.Repeat.HasValue ? WakeReason.Recurring : WakeReason.QueuedStart, task.Created));
        trace?.Invoke($"claude sessions: the start of task {task.Id} waited when Deskbar closed, back in the queue for {folder}");
    }

    // RequeueStart's sort-out half (see there). The folder is made again if it went (it is Deskbar's own scratch folder);
    // one that cannot be made drops the start as a real failure would.
    void RequeueSortOutStart(TaskItem task)
    {
        var folder = SortOutSession.FolderIn(AppPaths.NewStateDir);
        var made = Result.Try(() => System.IO.Directory.CreateDirectory(folder), e => $"Could not make the sort-out folder {folder}: {e.Message}");
        if (made.IsFailure)
        {
            ClearStartLine(task);
            SortOutRequeueFailed(task.Id, made.Error);
            return;
        }
        var done = new TaskCompletionSource<Result<string>>();
        done.Task.ToObservable()
            .ObserveOn(scheduler)
            .TakeUntil(stopping)
            .Subscribe(went => went.TapError(error =>
            {
                // A session that waits on a question at its start, or was listed late, did start: only its line is said.
                if (!SortOutSession.StartErrorTakesFlagBack(error)) Say(task.Id, error);
                else SortOutRequeueFailed(task.Id, error);
            }));
        pendingStarts = pendingStarts.Enqueue(new PendingStart(task.Id, folder, Maybe.From(SortOutSession.Model), done,
            WakeReason.QueuedStart, task.Created));
        trace?.Invoke($"claude sessions: the sort-out start of task {task.Id} waited when Deskbar closed, back in the queue for {folder}");
    }

    // A sort-out start back after a restart that failed (RequeueSortOutStart): said in the thread, and the flag taken back
    // (TaskService.SortOutFailed, which keeps it while a session is live on the task).
    void SortOutRequeueFailed(Guid taskId, string error)
    {
        Say(taskId, $"The sort-out start that waited since before Deskbar restarted failed: {error}");
        tasks.SortOutFailed(taskId).TapError(e => trace?.Invoke($"claude sessions: sort-out flag of {taskId} not taken back: {e}"));
    }

    readonly string? waitingStartsFile;
    readonly IReadOnlyDictionary<Guid, string> savedStartFolders;
    // What waiting-starts.json was last written with, so a poll whose queue did not change writes nothing.
    string? savedStartsJson;

    // Every poll, after the queue has moved (RequeueStart, ReleaseStarts): the waiting starts' folders, by task, written
    // to waiting-starts.json when they changed since the last write (WaitingStartsSaved, task 6ea4e6fb). A start queued
    // and the app closed before the next poll (a few seconds) is not saved; it falls back to RequeueStart's old rule.
    void SaveWaitingStarts()
    {
        if (waitingStartsFile is null) return;
        var folders = pendingStarts.GroupBy(pending => pending.TaskId).ToDictionary(group => group.Key, group => group.First().Folder);
        var json = WaitingStartsSaved.ToJson(folders);
        if (json == savedStartsJson) return;
        WaitingStartsSaved.Write(waitingStartsFile, folders)
            .Tap(() => savedStartsJson = json)
            .TapError(e => trace?.Invoke($"claude sessions: {e}"));
    }

    // Pickup's own lines go the same way ("no one folder", task 54139aa1; "waits for", task 33dbf200; ClaudeSessions.Pickup.cs):
    // every start, by hand or not, takes them back, so the session's first message and the board do not go on saying the
    // task was never started.
    void ClearStartLine(TaskItem task)
    {
        if (!task.StatusLine.StartsWith(StartQueuedLine, StringComparison.Ordinal) && !TaskPickup.IsPickupLine(task.StatusLine)) return;
        tasks.SetStatusLine(task.Id, "")
            .TapError(e => trace?.Invoke($"claude sessions: status line not cleared on {task.Id}: {e}"));
    }

    Maybe<TaskItem> Current(Guid taskId) => tasks.Board.Tasks.TryFirst(t => t.Id == taskId);

    /// <summary>
    /// Resumes one session now, for a click on its task (Task 9; see the header, job 4), and answers it as the list
    /// shows it once it runs, so the caller can attach a window to it. A session the fresh list already shows comes back
    /// at once, untouched. A failure carries the reason, and has been said in the task's thread too (a failed resume as
    /// the keeper's own is), so a click that opened nothing has its reason where Petre looks. Called on the UI thread;
    /// the returned task completes there.
    /// </summary>
    /// <paramref name="reason"/>: what the wake ledger records once the resume went out (WakeLedger): the user's click
    /// (user-open) unless the pipe asked (pipe-go).
    // A keep-warm round on the session ends first (task c7626c04, EndRoundFor): a resumed round runs a process the list
    // does not show, and a resume beside it would start a copy.
    public Task<Result<ClaudeAgent>> ResumeNow(Guid taskId, TaskSession session, WakeReason reason = WakeReason.UserOpen) =>
        EndRoundFor(session.Id)
            .SelectMany(_ => OffThread(() => cli.Run(AgentsArguments, null, ReadTimeout)))
            .SelectMany(read => read.Bind(ClaudeAgents.Parse).Match(
                // Listed WITH a process (task 7e59e27c, ClaudeAgents.Runs): a row with none is an ended session, woken here
                // like an unlisted one, so the window attaches to a running process and never wakes it by itself.
                list => list.TryFirst(agent => agent.SessionId == session.Id && agent.HasProcess) is { HasValue: true } listed
                    ? Observable.Return(Result.Success(listed.Value))
                    : WakeNow(taskId, session, reason),
                // Cannot tell (Global Constraints): nothing is resumed on a list that could not be read.
                error => Observable.Return(Said(taskId, Result.Failure<ClaudeAgent>(
                    $"Claude Code's list of sessions could not be read, so the session was not resumed:\n\n{error}")))))
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure<ClaudeAgent>("Deskbar closed before the session was resumed."))
            .ToTask();

    /// <summary>
    /// A comment wakes its session (plan docs/superpowers/plans/2026-11-24-comment-wakes-session.md, Task 5): resumes a
    /// session that does not run, with <paramref name="message"/> (Petre's comment, SessionBriefing.Commented) as the
    /// message it wakes to, from its own folder. A session the fresh list shows, or one being resumed already or a moment
    /// ago, is NOT resumed (a copy would start, or the message would be lost to the resume in flight): that is a failure,
    /// and the caller (CommentWaker) puts the comment in its inbox instead. Called on the UI thread.
    /// <paramref name="chrome"/>: the comment mentions @browser (task 3c321bab, ClaudeMentions), so the session is resumed
    /// with --chrome, which gives it Claude in Chrome's tools (the user's own Chrome); a CLI session has them only then.
    /// <paramref name="reason"/>: what the wake ledger records once the resume went out (ResumeRecorded), the reason the
    /// comment waker's delivery carries.
    /// </summary>
    // A keep-warm round on the session ends first (task c7626c04, EndRoundFor), as for ResumeNow.
    // From the call until its answer the session counts as taking the message (task 573d3323, takingMessage), so the task's
    // mark says Claude is working while the list is read and the cold conversation compacted, not only once the list
    // shows the resumed session busy. Counted before anything else; the pulse redraws the panel a moment later.
    public Task<Result> ResumeWith(Guid taskId, TaskSession session, string message, bool chrome = false, WakeReason reason = WakeReason.UserComment)
    {
        MessageStarts(session.Id);
        return EndRoundFor(session.Id)
            .SelectMany(_ => OffThread(() => cli.Run(AgentsArguments, null, ReadTimeout)))
            .SelectMany(read => read.Bind(ClaudeAgents.Parse).Match(
                // Running means listed with a process (task 7e59e27c, ClaudeAgents.Runs): a row with none is resumed.
                list => ClaudeAgents.Runs(list, session.Id) || Waking(session.Id) || AnsweredWithinGrace(session.Id)
                    ? Observable.Return(Result.Failure("The session is running or being resumed already."))
                    : WakeWith(taskId, session, message, chrome, reason),
                error => Observable.Return(Result.Failure($"Claude Code's list of sessions could not be read: {error}"))))
            // A fault the CLI did not turn into a Result is a failure (the caller then uses the inbox), never a crash.
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure("Deskbar closed before the session was resumed."))
            // Kept for MessageTail when the resume went out with the message, dropped when it did not (see takingMessage).
            .Do(result => MessageAnswered(session.Id, result.IsSuccess))
            .ToTask();
    }

    /// <summary>
    /// `claude stop <short id>` now, for a background session whose comment waiter lapsed (CommentWake.StopThenResume):
    /// the stop returns once the process is gone (measured 2026-11-23). A resume right after it still starts a copy
    /// (measured 2026-12-06, task 07603ada), so a caller that resumes uses <see cref="StopForResume"/>.
    /// </summary>
    public Task<Result> StopNow(string shortId) => StopNow(shortId, thenResumed: false);

    /// <summary>
    /// <see cref="StopNow(string)"/> for a stop the caller resumes straight after (the comment waker's StopThenResume):
    /// it returns only once a resume no longer forks a copy (StopBeforeResume, task 07603ada).
    /// </summary>
    public Task<Result> StopForResume(string shortId) => StopNow(shortId, thenResumed: true);

    Task<Result> StopNow(string shortId, bool thenResumed) =>
        // Not while Deskbar is waking that session itself or has just woken it (task daeaa26c review, item 1): a keeper
        // restart at a limit's reset is when the manager tends to comment, and the comment's stop would kill the session
        // the restart has just started. Refused, the caller's resume is refused too (Waking) and the comment goes to the
        // inbox, which the restarted session's first Stop hook reads.
        BeingWoken(shortId)
            ? Task.FromResult(Result.Failure("Deskbar is waking this session already."))
            // A keep-warm round on it ends first (task c7626c04, EndRoundFor), so this stop never cuts the round's turn
            // in the middle with the round still counted as under way.
            : EndRoundFor(ConversationIn(shortId))
            .SelectMany(_ => OffThread(() => thenResumed ? StopBeforeResume(shortId) : cli.Run(["stop", shortId], null, LaunchTimeout)))
            .Select(stopped => stopped.IsSuccess ? Result.Success() : Result.Failure(stopped.Error))
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure("Deskbar closed before the session was stopped."))
            .ToTask();

    /// <summary>
    /// The stop for the user's comment posted with "Stop Claude's turn and send now" ticked (task 060f6502, CommentWaker's
    /// STOP AND SEND): `claude stop` as <see cref="StopNow"/> does, then the resume with the comment is the waker's. Two
    /// things of the Stop button's (StopTurnNow) come with it, for the same reasons:
    ///   * the stopped turn is saved on the task (TaskService.TurnStopped), so the cut-off rule counts it as finished.
    ///     Should the resume with the comment then fail, the keeper does not resume the session with "continue" and carry
    ///     on with the very work the user stopped.
    ///   * a Deskbar window attached to the session, which the stop closes, opens again once it is listed (reopen).
    /// Refused as StopNow refuses, while Deskbar is waking the session or has just woken it; the waker then sends the comment
    /// the unticked way, at the turn's next tool call.
    /// </summary>
    // HELD WHILE IT STOPS (review of the branch, finding 4). From the call until the stop has answered, the session is
    // "being woken" (wakingNow) and out of the queue, as StopTurnNow holds it: a poll in between sees the row with no
    // process and a transcript ending on a cut-off turn, and without the hold the keeper would queue a "continue" resume,
    // or a click would wake it, and the comment's resume after it would be refused while the session carried on with
    // the very work the user stopped. The hold ends in the answer, after the stopped turn is recorded, so the keeper
    // then reads that turn as finished and the waker's resume, which follows at once, is the one that goes. Counted as
    // running for the cap meanwhile (Woke), as every wake is.
    public Task<Result> StopForComment(Guid taskId, TaskSession session, string shortId)
    {
        if (BeingWoken(shortId) || Waking(session.Id)) return Task.FromResult(Result.Failure("Deskbar is waking this session already."));
        queue = ImmutableQueue.CreateRange(queue.Where(r => r.Session.Id != session.Id));
        wakingNow = wakingNow.Add(session.Id);
        Woke(session.Id);
        // Asked now, on the UI thread before the stop closes it (as StopTurnNow does).
        var hadWindow = WindowOpenOn(taskId);
        trace?.Invoke($"claude sessions: stopping the turn of {session.Id} ({shortId}) for task {taskId}, for the user's comment");
        return EndRoundFor(session.Id)
            .SelectMany(_ => OffThread(async () =>
            {
                // The waker resumes it with the comment straight after, so the stop waits for that (StopBeforeResume).
                var stopped = await StopBeforeResume(shortId);
                // Read once the process is gone (`claude stop` returns then), so the transcript's last turn is the stopped one.
                return stopped.IsSuccess
                    ? (Stop: Result.Success(), Turn: LastTurnIdOf(session))
                    : (Stop: Result.Failure(stopped.Error), Turn: Maybe<string>.None);
            }))
            .Catch((Exception e) => Observable.Return((Stop: Result.Failure(e.Message), Turn: Maybe<string>.None)))
            .Select(answer =>
            {
                wakingNow = wakingNow.Remove(session.Id);
                if (answer.Stop.IsFailure) return answer.Stop;
                answer.Turn.Tap(turn => tasks.TurnStopped(session.Id, turn));
                if (hadWindow) reopen = reopen.SetItem(session.Id, (taskId, scheduler.Now));
                return answer.Stop;
            })
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure("Deskbar closed before the session was stopped."))
            .ToTask();
    }

    /// <summary>
    /// A REAL ESC (task e139c2a4, IClaudeTerminal has the measurement): a hidden `claude attach` presses Esc on the turn,
    /// if one is under way, and is handed back at the prompt for the caller to type into and then dispose. The process,
    /// its conversation and its background jobs all go on, as after Esc in a terminal. Failure when there is no terminal,
    /// the attach did not draw, the screen shows a dialog (typing there would answer it), or the Esc was not seen to take;
    /// the caller then takes its `claude stop` road. Runs on the pool; reads no state of this class but the trace.
    /// </summary>
    public async Task<Result<IClaudeKeyboard>> EscapedKeys(string shortId, string? folder) =>
        (await EscapedKeysWithTurn(shortId, folder)).Map(escaped => escaped.Keys);

    /// <summary>
    /// <see cref="EscapedKeys"/> for the user's ticked comment or "Stop and send" press (CommentWaker's STOP AND SEND), with
    /// what <see cref="StopForComment"/> does around its stop: refused while Deskbar wakes the session, held out of the
    /// queue while it runs, the stopped turn saved (TaskService.TurnStopped) and a Deskbar window on the task, which the
    /// hidden attach bumps (a session takes one attach at a time), opened again. Success hands the keys back at the prompt
    /// together with whether a turn was stopped; the caller types the words and disposes them.
    /// </summary>
    public Task<Result<(IClaudeKeyboard Keys, bool StoppedTurn)>> EscapeForComment(Guid taskId, TaskSession session, string shortId)
    {
        if (terminal is null) return Task.FromResult(Result.Failure<(IClaudeKeyboard, bool)>("no terminal to type into"));
        if (BeingWoken(shortId) || Waking(session.Id)) return Task.FromResult(Result.Failure<(IClaudeKeyboard, bool)>("Deskbar is waking this session already."));
        queue = ImmutableQueue.CreateRange(queue.Where(r => r.Session.Id != session.Id));
        wakingNow = wakingNow.Add(session.Id);
        Woke(session.Id);
        var hadWindow = WindowOpenOn(taskId);
        trace?.Invoke($"claude sessions: pressing Esc on {session.Id} ({shortId}) for task {taskId}, for the user's comment");
        return EndRoundFor(session.Id)
            .SelectMany(_ => OffThread(async () =>
            {
                // Whether a turn was under way is asked before the Esc ends it (InTurn turns false once it took).
                var attached = await EscapedKeysWithTurn(shortId, session.Folder);
                return attached.IsSuccess && attached.Value.StoppedTurn
                    ? (Keys: attached, Turn: LastTurnIdOf(session))
                    : (Keys: attached, Turn: Maybe<string>.None);
            }))
            .Catch((Exception e) => Observable.Return((Keys: Result.Failure<(IClaudeKeyboard Keys, bool StoppedTurn)>(e.Message), Turn: Maybe<string>.None)))
            .Select(answer =>
            {
                wakingNow = wakingNow.Remove(session.Id);
                if (answer.Keys.IsFailure) return answer.Keys;
                answer.Turn.Tap(turn => tasks.TurnStopped(session.Id, turn));
                // The window is reopened only once the caller has typed and closed the hidden attach (review of the
                // branch, finding 4): the process never died, so a poll in between would reopen it at once, and its attach
                // would bump the hidden one in the middle of the typing.
                return hadWindow
                    ? answer.Keys.Map(escaped => (Keys: (IClaudeKeyboard)new ThenAfter(escaped.Keys,
                        () => reopen = reopen.SetItem(session.Id, (taskId, scheduler.Now))), escaped.StoppedTurn))
                    : answer.Keys;
            })
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure<(IClaudeKeyboard, bool)>("Deskbar closed before the session was stopped."))
            .ToTask();
    }

    // Keys that run something once they are disposed (EscapeForComment's reopen), on the disposing thread.
    sealed class ThenAfter(IClaudeKeyboard keys, Action after) : IClaudeKeyboard
    {
        public bool InTurn => keys.InTurn;
        public Task<Result> Escape() => keys.Escape();
        public Task<Result<bool>> Type(string words) => keys.Type(words);
        public void Dispose()
        {
            keys.Dispose();
            after();
        }
    }

    /// <summary><see cref="EscapedKeys"/> with whether its Esc stopped a turn (the screen showed one before the Esc).</summary>
    public async Task<Result<(IClaudeKeyboard Keys, bool StoppedTurn)>> EscapedKeysWithTurn(string shortId, string? folder)
    {
        if (terminal is null) return Result.Failure<(IClaudeKeyboard, bool)>("no terminal to type into");
        Result<IClaudeKeyboard> attached;
        try { attached = await terminal.Attach(shortId, folder); }
        catch (Exception e) { attached = Result.Failure<IClaudeKeyboard>(e.Message); }
        if (attached.IsFailure)
        {
            trace?.Invoke($"claude sessions: no hidden attach to {shortId}, `claude stop` instead: {attached.Error}");
            return Result.Failure<(IClaudeKeyboard, bool)>(attached.Error);
        }
        var keys = attached.Value;
        var inTurn = keys.InTurn;
        var escaped = await keys.Escape();
        if (escaped.IsSuccess) return Result.Success((keys, inTurn));
        keys.Dispose();
        trace?.Invoke($"claude sessions: the Esc into {shortId} failed, `claude stop` instead: {escaped.Error}");
        return Result.Failure<(IClaudeKeyboard, bool)>(escaped.Error);
    }

    /// <summary>
    /// THE STOP BUTTON (task e58a63c4; Petre: "add a stop button to the task which will stop the session, similar to what
    /// esc does in terminal"). Ends the turn a background session is working on and leaves the session idle, its
    /// conversation kept, waiting for the next comment, which is what Esc does in a terminal. Called on the UI thread; the
    /// returned task completes there, with the reason when it did not work.
    ///
    /// Why not a real Esc: a background session's console belongs to Claude Code's daemon, and a key written into it
    /// never reached the session (measured 2026-11-29 with WriteConsoleInputW, Esc and a plain letter alike). The daemon's
    /// own interrupt goes over authenticated pipes in a protocol nobody documents. So it is done with two commands that
    /// are documented: `claude stop` ends the process (the conversation stays), and `claude --bg --resume <id>` with no
    /// message brings it back idle (measured: "idle, send a prompt to start"), no model call made.
    ///
    /// Two things make that equal to Esc rather than a restart:
    ///   * THE RESUME CARRIES NO "CONTINUE". A stop mid-reply leaves the transcript ending on the prompt (measured), which
    ///     the cut-off rule reads as "no reply yet". The resume here is always the bare one, and the stopped turn's id is
    ///     saved on the task (TaskService.TurnStopped), so CutOff counts it as finished for every later resume too: the
    ///     keeper's after a reboot, or a restart at a limit's reset.
    ///   * NOTHING ELSE RESUMES IT IN BETWEEN. From the click until the resume has answered, the session is "being woken"
    ///     (wakingNow, the ledger): the keeper, a comment's wake and a click all leave it alone, as they do for WakeNow.
    ///
    /// What it costs, and Esc does not: the session's own background jobs (a Monitor, a build it started with
    /// run_in_background) end with the process, and `claude stop` closes a Deskbar window attached to it, which is
    /// opened again once the woken session is listed (the reopen bookkeeping, as after a limit restart).
    /// Refused while a resume of the session is in flight, since the stop would kill what that resume is starting.
    /// </summary>
    // A keep-warm round on the session ends first (task c7626c04, EndRoundFor): its stop and resume would otherwise run
    // beside the round's process.
    public async Task<Result> StopTurn(Guid taskId, TaskSession session, string shortId)
    {
        if (InKeepWarm(session.Id)) await EndRoundFor(session.Id).ToTask();
        return await StopTurnNow(taskId, session, shortId);
    }

    // What StopTurnNow's road answers in place of a resume's output when the Esc did it (EscapedKeys): nothing was resumed.
    const string Escaped = "escaped";

    Task<Result> StopTurnNow(Guid taskId, TaskSession session, string shortId)
    {
        if (Waking(session.Id))
            return Task.FromResult(Result.Failure("Deskbar is resuming this session right now. Try again in a moment."));
        // Held from here until the resume answers (see above). Out of the queue too, so the queue does not wake it after.
        queue = ImmutableQueue.CreateRange(queue.Where(r => r.Session.Id != session.Id));
        ledger = ledger.Record(session.Id, scheduler.Now);
        wakingNow = wakingNow.Add(session.Id);
        // Counted as running for the cap until the list shows it again (ClaudeRunning), as every wake is.
        Woke(session.Id);
        // Asked now, on the UI thread before the stop closes it (task 2eeb5589 does the same for a restart).
        var hadWindow = WindowOpenOn(taskId);
        trace?.Invoke($"claude sessions: stopping the turn of {session.Id} ({shortId}) for task {taskId}, the Stop button");
        return OffThread(async () =>
            {
                // A REAL ESC FIRST (task e139c2a4, EscapedKeys): the turn ends, the process and its background jobs stay,
                // and there is nothing to resume. The hidden attach is closed at once. Only when it cannot be done does the
                // road below stop the process and resume it bare.
                var escaped = await EscapedKeysWithTurn(shortId, session.Folder);
                if (escaped.IsSuccess)
                {
                    escaped.Value.Keys.Dispose();
                    return (Stop: Result.Success(), Turn: escaped.Value.StoppedTurn ? LastTurnIdOf(session) : Maybe<string>.None,
                        Resume: Result.Success(Escaped));
                }
                // Waits before the bare resume below, or the resume forks a copy (StopBeforeResume, task 07603ada).
                var stopped = await StopBeforeResume(shortId);
                if (stopped.IsFailure)
                    return (Stop: Result.Failure(stopped.Error), Turn: Maybe<string>.None, Resume: Result.Failure<string>(stopped.Error));
                // Read once the process is gone (`claude stop` returns then, measured 2026-11-23), so the transcript holds
                // everything it will: its last turn is the one that was stopped.
                var turn = LastTurnIdOf(session);
                retireWaiter(session.Id);
                return (Stop: Result.Success(), Turn: turn, Resume: await RunResume(["--bg", "--resume", session.Id], session));
            })
            // A fault the CLI did not turn into a Result is a failure like any other, never a dispatcher crash.
            .Catch((Exception e) => Observable.Return((Stop: Result.Failure(e.Message), Turn: Maybe<string>.None, Resume: Result.Failure<string>(e.Message))))
            .Select(answer =>
            {
                wakingNow = wakingNow.Remove(session.Id);
                if (answer.Stop.IsFailure) return Result.Failure($"Claude's turn could not be stopped: {answer.Stop.Error}");
                answer.Turn.Tap(turn => tasks.TurnStopped(session.Id, turn));
                // From here the session is left alone for the grace, as after any resume Deskbar makes (WakeNow).
                var now = scheduler.Now;
                answered = answered.Where(pair => pair.Value + SessionKeeper.Grace > now).ToImmutableDictionary().SetItem(session.Id, now);
                if (answer.Resume.IsFailure)
                {
                    // Stopped but not back. Said once, by the Stop button's note on the failure returned here (not also by
                    // Answered, which would put a second comment saying the same in the thread). Kept for a click within
                    // the grace, as Answered keeps it (WakeNow). The keeper does not resume it: the stopped turn counts as
                    // finished (task 5c939199, only cut-off work is resumed), so it stays ended until a comment, a click or
                    // a watch's nudge wakes it.
                    failedWith = failedWith.SetItem(session.Id, answer.Resume.Error);
                    return Result.Failure($"Claude's turn was stopped, but the session could not be resumed: {answer.Resume.Error}");
                }
                failedWith = failedWith.Remove(session.Id);
                // The Esc resumed nothing, so there is no copy to note and the session's Chrome stays as it was. Its hidden
                // attach bumped a Deskbar window on the task all the same (IClaudeTerminal), which is opened again below.
                if (answer.Resume.Value != Escaped)
                {
                    Chromed(session.Id, false);
                    // A bare resume with no prompt starts no turn, so the wake ledger has nothing to record (ResumeRecorded).
                    NoteCopy(taskId, session, answer.Resume, Maybe<(DateTimeOffset At, WakeReason Reason)>.None);
                }
                if (hadWindow) reopen = reopen.SetItem(session.Id, (taskId, now));
                return Result.Success();
            })
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure("Deskbar closed before Claude's turn was stopped."))
            .ToTask();
    }

    /// <summary>
    /// THE COMPACT BUTTON (task 3cd6deba; the owner: "add the clear and compact buttons to the sessions, including the
    /// manager"). Does what typing /compact in the session's own terminal does: the conversation is summarised and the
    /// session goes on from the summary, under the same id. Called on the UI thread; the returned task completes there,
    /// with the sizes before and after (none when Claude Code wrote no boundary: nothing to compact), or the reason.
    ///
    /// A background session cannot be typed into (StopTurn has the measurement), so it is done with the two commands the
    /// keeper's compaction already uses (task c14566d4, ResumeCompaction):
    ///   1. A FRESH LIST, never the poll's (review of this change: a poll can be fifteen seconds old, and a `-p` run against
    ///      a session that is listed starts a forked copy, the manager's probe notes). Listed in a VS Code or terminal
    ///      window, or in a turn (ClaudeAgent.TurnOver false), or a list that cannot be read: refused, nothing done.
    ///   2. RUNNING (listed, in the background, its turn over): `claude stop`, then fresh lists until it no longer shows
    ///      the session (Gone, RestoreChecks reads). Still listed: nothing is compacted and nothing resumed, the session
    ///      is evidently still there. A background job of its own (a watch, a build) ends with the stop.
    ///   3. Its comment waiter retired, as before every resume: the compaction takes no turn, so no Stop hook registers a
    ///      new one, and the next comment takes the stop-and-resume road (CommentWake.PlanFor).
    ///   4. `claude -p --resume &lt;id&gt; /compact --model sonnet` in the session's folder, the boundary read back.
    ///   5. RUNNING before: once a fresh list no longer shows it (the `-p` run can linger a moment, or someone opened the
    ///      session by hand meanwhile, and then it is left as it is), the bare `claude --bg --resume &lt;id&gt;`, no message
    ///      and no model call, so it is idle again with every option it was started with, as the Stop button leaves it. A
    ///      Deskbar window attached to it, which the stop closed, opens again once it is listed (the reopen bookkeeping,
    ///      as after StopTurn). An ENDED session stays ended: it costs nothing as it is, and the next comment or click
    ///      resumes it from the summary.
    ///
    /// From the click until the answer EVERY session of the task is held as "being woken" (wakingNow), so the keeper, a
    /// comment's wake, a click and the Stop button all leave them alone, as they do for StopTurn. The task's other
    /// sessions are held too because the keeper resumes a task's latest session whenever none of its sessions is listed,
    /// which is the case while this one is stopped (review of this change). Refused while a resume of it is in flight or
    /// within the grace after one, which may not be in any list yet.
    /// </summary>
    public Task<Result<SessionCompaction>> CompactSession(Guid taskId, TaskSession session)
    {
        if (Waking(session.Id) || AnsweredWithinGrace(session.Id))
            return Task.FromResult(Result.Failure<SessionCompaction>("Deskbar is resuming this session right now, or did a moment ago. Try again in a minute."));
        var held = Hold(taskId, session.Id);
        var at = scheduler.Now;
        // Counted as running for the cap until the list shows it again (ClaudeRunning), as every wake is.
        Woke(session.Id);
        // Asked now, on the UI thread before a stop closes it (as StopTurn does); used only when it was running.
        var hadWindow = WindowOpenOn(taskId);
        Say(taskId, $"Compacting session {session.Id[..Math.Min(8, session.Id.Length)]}'s conversation, as /compact does. It takes from twenty seconds to a few minutes.");
        trace?.Invoke($"claude sessions: compacting {session.Id} for task {taskId}, the Compact button");
        return OffThread(async () =>
            {
                var listed = (await cli.Run(AgentsArguments, null, ReadTimeout)).Bind(ClaudeAgents.Parse);
                if (listed.IsFailure) return Refused($"Claude Code's list of sessions could not be read: {listed.Error}");
                var row = listed.Value.TryFirst(agent => agent.SessionId == session.Id);
                if (row.HasValue && !row.Value.Background) return Refused("this session runs in a VS Code or terminal window: type /compact there");
                if (row.HasValue && InTurn(row.Value)) return Refused("Claude is working in this session: press Stop first, or wait for its turn to end");
                // Running means listed WITH a process (task 7e59e27c): a row Claude Code goes on listing after the process
                // ended runs nothing, so it is not stopped and not resumed afterwards, and an ended session stays ended.
                var running = row.HasValue && row.Value.HasProcess;
                if (running)
                {
                    // The compaction run and the resume both resume this id, so the stop waits first (StopBeforeResume).
                    var stopped = await StopBeforeResume(row.Value.ShortId.GetValueOrDefault(session.Id[..Math.Min(8, session.Id.Length)]));
                    if (stopped.IsFailure) return Refused($"the session could not be stopped first: {stopped.Error}");
                    if (!await Gone(session.Id, RestoreChecks))
                        return Refused("the session was still listed after its stop, so it was neither compacted nor resumed (a run against it would fork a copy)");
                }
                retireWaiter(session.Id);
                var ran = await cli.Run(ResumeCompaction.Arguments(session.Id), session.Folder, ResumeCompaction.Timeout);
                var compacted = ran.Map(_ => TranscriptOf(session).Map(ReadTail).Bind(lines => ResumeCompaction.Boundary(lines, at)));
                // Whether the compaction worked or not, a session that was running must run again (step 5), but only once
                // no list shows it; still listed, it runs already (opened by hand), and a resume would fork it.
                var resume = running && await Gone(session.Id, RestoreChecks)
                    ? Maybe.From(await RunResume(["--bg", "--resume", session.Id], session))
                    : Maybe<Result<string>>.None;
                return (Compacted: compacted, Running: running, Resume: resume);
            })
            // A fault the CLI did not turn into a Result is a failure like any other, never a dispatcher crash.
            .Catch((Exception e) => Observable.Return(Refused(e.Message)))
            .Select(answer =>
            {
                wakingNow = wakingNow.Except(held);
                var now = scheduler.Now;
                trace?.Invoke($"claude sessions: {session.Id} " + answer.Compacted.Match(
                    sizes => sizes.Match(s => $"compacted by the button, {s.Item1} to {s.Item2} tokens", () => "compaction by the button wrote no boundary"),
                    error => $"not compacted by the button: {error}"));
                if (answer.Resume.HasValue)
                {
                    // Resumed by Deskbar: counted as a resume for the loop guard, and left alone for the grace (WakeNow).
                    ledger = ledger.Record(session.Id, now);
                    answered = answered.Where(pair => pair.Value + SessionKeeper.Grace > now).ToImmutableDictionary().SetItem(session.Id, now);
                    var resume = answer.Resume.Value;
                    if (resume.IsFailure)
                    {
                        // Stopped but not back: kept for a click within the grace, as StopTurn keeps it. The keeper resumes
                        // it only if its last turn reads as cut off (task 5c939199); an idle session's does not, so it stays
                        // ended until something wakes it.
                        failedWith = failedWith.SetItem(session.Id, resume.Error);
                        return answer.Compacted.IsSuccess
                            ? Result.Failure<SessionCompaction>($"The conversation was compacted, but the session could not be resumed: {resume.Error}")
                            : Result.Failure<SessionCompaction>($"The conversation was not compacted ({answer.Compacted.Error}), and the session could not be resumed: {resume.Error}");
                    }
                    failedWith = failedWith.Remove(session.Id);
                    Chromed(session.Id, false);
                    // A bare resume starts no turn, so no wake ledger entry (ResumeRecorded's rule), as after StopTurn.
                    NoteCopy(taskId, session, resume, Maybe<(DateTimeOffset At, WakeReason Reason)>.None);
                    if (hadWindow) reopen = reopen.SetItem(session.Id, (taskId, now));
                }
                return answer.Compacted.IsSuccess
                    ? Result.Success(new SessionCompaction(answer.Compacted.Value, answer.Resume.HasValue))
                    : Result.Failure<SessionCompaction>($"The conversation could not be compacted: {answer.Compacted.Error}");
            })
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure<SessionCompaction>("Deskbar closed before the session was compacted."))
            .ToTask();
    }

    // A refusal from inside CompactSession's off-thread steps, in the shape its answer takes.
    static (Result<Maybe<(long, long)>> Compacted, bool Running, Maybe<Result<string>> Resume) Refused(string why) =>
        (Result.Failure<Maybe<(long, long)>>(why), false, Maybe<Result<string>>.None);

    // Every session of the task (and `sessionId`) held as being woken, and out of the queue, from a Compact's or a Clear's
    // click until its answer (see CompactSession). Answers the ids it added, which the answer takes out again: one already
    // held by another wake stays that wake's to release.
    ImmutableHashSet<string> Hold(Guid taskId, string sessionId)
    {
        var ids = Current(taskId).Map(task => task.Sessions.Select(s => s.Id)).GetValueOrDefault([]).Append(sessionId).ToHashSet();
        queue = ImmutableQueue.CreateRange(queue.Where(r => !ids.Contains(r.Session.Id)));
        var held = ids.Where(id => !wakingNow.Contains(id)).ToImmutableHashSet();
        wakingNow = wakingNow.Union(held);
        return held;
    }

    /// <summary>
    /// THE CLEAR BUTTON's stop (task 3cd6deba, ClaudeTaskActions.ClearSession): before a fresh session starts on the task,
    /// every one of its sessions a FRESH list shows is stopped, and the list is read until none is shown, so the fresh
    /// session never works beside an old one (review of this change: a stale poll, a stop refused, or a resume in flight
    /// each left two sessions on the task). Refused, and nothing stopped, while Deskbar is resuming one of them or did
    /// within the grace, when one runs in a VS Code or terminal window or is in a turn, or when the list cannot be read.
    /// A failure means the caller must NOT start the fresh session. Called on the UI thread; completes there.
    /// </summary>
    public Task<Result> StopTaskSessions(Guid taskId)
    {
        var ids = Current(taskId).Map(task => task.Sessions.Select(s => s.Id).ToList()).GetValueOrDefault([]);
        if (ids.Any(id => Queued(id) || AnsweredWithinGrace(id)))
            return Task.FromResult(Result.Failure("Deskbar is resuming a session of this task right now, or did a moment ago. Try again in a minute."));
        var held = ids.Count == 0 ? ImmutableHashSet<string>.Empty : Hold(taskId, ids[0]);
        trace?.Invoke($"claude sessions: stopping the sessions of task {taskId} for the Clear button");
        return OffThread(async () =>
            {
                var listed = (await cli.Run(AgentsArguments, null, ReadTimeout)).Bind(ClaudeAgents.Parse);
                if (listed.IsFailure) return Result.Failure($"Claude Code's list of sessions could not be read: {listed.Error}");
                var rows = listed.Value.Where(agent => ids.Contains(agent.SessionId)).ToList();
                if (rows.Any(agent => !agent.Background)) return Result.Failure("A session of this task runs in a VS Code or terminal window: type /clear there.");
                if (rows.Any(InTurn)) return Result.Failure("Claude is working on this task: press Stop first, or wait for its turn to end.");
                foreach (var agent in rows)
                {
                    var stopped = await cli.Run(["stop", agent.ShortId.GetValueOrDefault(agent.SessionId[..Math.Min(8, agent.SessionId.Length)])], null, LaunchTimeout);
                    if (stopped.IsFailure) return Result.Failure($"Session {agent.SessionId[..Math.Min(8, agent.SessionId.Length)]} could not be stopped: {stopped.Error}");
                }
                foreach (var agent in rows)
                    if (!await Gone(agent.SessionId, RestoreChecks))
                        return Result.Failure($"Session {agent.SessionId[..Math.Min(8, agent.SessionId.Length)]} was still listed after its stop.");
                rows.ForEach(agent => retireWaiter(agent.SessionId));
                return Result.Success();
            })
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .Select(answer =>
            {
                wakingNow = wakingNow.Except(held);
                return answer;
            })
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure("Deskbar closed before the sessions were stopped."))
            .ToTask();
    }

    /// <summary>How many fresh reads of the list, GonePause apart, the Compact and Clear buttons wait for a stopped session to leave it.</summary>
    public const int RestoreChecks = 30;

    static readonly TimeSpan GonePause = TimeSpan.FromSeconds(1);

    // Whether a fresh `claude agents --json` no longer lists the session, read up to `checks` times (off the UI thread).
    // A list that cannot be read is "cannot tell", which compacts nothing. Right after `claude stop` a session stays
    // listed for about a second (measured, the manager's probe notes "dontAsk probes").
    async Task<bool> Gone(string sessionId, int checks)
    {
        var listed = (await cli.Run(AgentsArguments, null, ReadTimeout)).Bind(ClaudeAgents.Parse);
        if (listed.IsFailure) return false;
        // Gone means no process runs it (task 7e59e27c, ClaudeAgents.Runs): a stopped session Claude Code goes on listing
        // with no pid is as stopped as one it dropped.
        if (!ClaudeAgents.Runs(listed.Value, sessionId)) return true;
        if (checks <= 1) return false;
        await Task.Delay(GonePause);
        return await Gone(sessionId, checks - 1);
    }

    // THE STOP BEFORE A RESUME (task 07603ada): `claude stop`, then, when it worked, the wait (ClaudeStart.ResumeAfterStop)
    // that keeps the resume after it from forking a copy. A resume sent within a second or so of the stop starts a copy
    // under a new id whose saved options are only `--model opus`, so the session loses its model and its 400K window.
    // Every road that stops a session and then resumes or compacts it stops through here, never with a bare
    // cli.Run(["stop", ...]); a stop that nothing resumes (End, the reserve's stop, a finished task's) needs no wait.
    // Off the UI thread, like every cli call.
    async Task<Result<string>> StopBeforeResume(string shortId)
    {
        var stopped = await cli.Run(["stop", shortId], null, LaunchTimeout);
        if (stopped.IsSuccess) await settleAfterStop();
        return stopped;
    }

    // EVERY RESUME OF A TASK'S SESSION ON THIS PC GOES THROUGH HERE (Deskbar task 512f8981), never with a bare
    // cli.Run(["--bg", "--resume", ...]): `bare` runs as it is while Claude Code has a job of the session here, whose saved
    // options it comes back with, and carries a task session's options and the model it last ran on when there is none
    // (FirstResume says why). A transcript that names no model leaves the resume bare, as before. The bypass flag gets
    // the same second try as a start's (RunStart). Off the UI thread, like every cli call.
    //
    // A session a /clear began has no job named after it but runs in the cleared one's (Deskbar task 5d29f42c,
    // ClaudeJobFile.JobOf), so its resume names that job; by its own id it would become a second job beside it.
    async Task<Result<string>> RunResume(IReadOnlyList<string> bare, TaskSession session)
    {
        var hasJob = File.Exists(FirstResume.JobFile(claudeHome, session.Id));
        if (!hasJob && ClaudeJobFile.JobOf(claudeHome, session.Id) is { HasValue: true } job)
        {
            trace?.Invoke($"claude sessions: {session.Id} was begun by a /clear in job {job.Value}, so its resume goes by that id");
            ImmutableInterlocked.Update(ref clearedJobs, jobs => jobs.SetItem(session.Id, job.Value));
            return await cli.Run(bare.Select((word, i) => i > 0 && bare[i - 1] == "--resume" ? job.Value : word).ToList(), session.Folder, LaunchTimeout);
        }
        var model = hasJob ? Maybe<string>.None : TranscriptOf(session).Bind(ModelIn);
        if (model.HasNoValue) return await cli.Run(bare, session.Folder, LaunchTimeout);
        trace?.Invoke($"claude sessions: {session.Id} has no job here, so its resume names its options, on {model.Value}");
        var (launched, withoutBypass) = await RunStart(FirstResume.WithOptions(bare, model.Value), session.Folder);
        if (withoutBypass) trace?.Invoke($"claude sessions: {session.Id} resume retried without {ClaudeStart.BypassInCycle}, because this machine has not accepted it");
        return launched;
    }

    // The job each cleared session was last resumed in, by the conversation's id (RunResume). Written off the UI thread.
    ImmutableDictionary<string, string> clearedJobs = ImmutableDictionary<string, string>.Empty;

    // Whether the short id a resume printed is another session's, so the resume started a copy. A cleared session's resume
    // prints its job's id ("backgrounded · f53dcf38" for conversation f7e74a86, measured 2026-12-29), which is no copy.
    bool IsCopy(string sessionId, string printed) =>
        !sessionId.StartsWith(printed, StringComparison.OrdinalIgnoreCase)
        && !(clearedJobs.TryGetValue(sessionId, out var job) && job.StartsWith(printed, StringComparison.OrdinalIgnoreCase));

    // The turns the Stop button ended (TaskSession.StoppedTurn), from every session on the board, not only the one being
    // resumed: a resume can bring a conversation back under a NEW session id (NoteCopy), and that copy's transcript ends
    // on the same entry. Read on `scheduler`.
    IReadOnlyCollection<string> StoppedTurns() =>
        tasks.Board.Tasks.SelectMany(t => t.Sessions).Where(s => s.StoppedTurn.HasValue).Select(s => s.StoppedTurn.Value).ToHashSet();

    // The id of the transcript's last turn (ClaudeTranscript.LastTurnId), read in full rather than from the tail: after a
    // stop mid-reply the last entries are the request's own records, which can be bigger than TailBytes. None when there
    // is no transcript or it cannot be read; the stop is then not remembered, and a later resume may tell the session to
    // continue, as before the button existed. Off the UI thread.
    // Public for a hosted session's stop on a server (HostedSessionActs.Escape, task 1d876eae), which sends the id to the client.
    public Maybe<string> LastTurnIdOf(TaskSession session)
    {
        try
        {
            if (TranscriptOf(session).GetValueOrDefault() is not { } path) return Maybe<string>.None;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return ClaudeTranscript.LastTurnId(reader.ReadToEnd().Split('\n'));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<string>.None;
        }
    }

    // Runs on `scheduler` (inside ResumeNow's SelectMany), so it may touch the state. A click's wake; a message's (a
    // comment, ResumeWith, with --chrome for an @browser mention) is WakeWith's since task 9368d342, which compacts a
    // big, cold session first.
    IObservable<Result<ClaudeAgent>> WakeNow(Guid taskId, TaskSession session, WakeReason reason)
    {
        // Another click is waking it right now: this one shares that wake and its answer, so it neither looks for the
        // session before the resume has answered (a look begun then could end first and call a good resume a failure)
        // nor says anything of its own (review of task 0bdf74d0).
        if (clickWakes.TryGetValue(session.Id, out var underWay))
            return underWay;

        // Woken a moment ago, but that resume FAILED: nothing runs, so there is nothing to look for. Its reason is in the
        // thread already and the task asks about it, so the failure is handed back and nothing more is said. Once the
        // grace has passed, a click tries again.
        if (!Waking(session.Id) && AnsweredWithinGrace(session.Id) && failedWith.TryGetValue(session.Id, out var failure))
            return Observable.Return(Result.Failure<ClaudeAgent>(failure));

        // Already being woken, or woken a moment ago and not listed yet: a second resume would start a copy.
        if (Waking(session.Id) || AnsweredWithinGrace(session.Id))
            return LookFor(taskId, session.Id);

        // The pipe's `task go` and `task open-session` go through the usage pace (ClaudeSessions.Pace.cs, ResumeHeld):
        // ClaudeTaskActions refused already when no slot was free, and this is the last word for one taken since.
        if (ResumeHeld(reason, taskId) is { HasValue: true } held)
        {
            trace?.Invoke($"claude sessions: {session.Id} not resumed for the pipe, no free slot under the pace");
            return Observable.Return(Result.Failure<ClaudeAgent>(held.Value));
        }

        // Waiting its turn in the queue: woken now instead, so the queue does not wake it a second time.
        queue = ImmutableQueue.CreateRange(queue.Where(r => r.Session.Id != session.Id));
        var at = scheduler.Now;
        ledger = ledger.Record(session.Id, at);
        wakingNow = wakingNow.Add(session.Id);
        // Counted as running for the cap until the list shows it (ClaudeRunning). The click itself is not capped.
        Woke(session.Id);
        // A BIG, COLD SESSION IS COMPACTED FIRST (task 9368d342, Petre's comment on it: "any interaction i have with the
        // task that may cause it to spend a lot of tokens should go through the keeper"). The resume itself carries no
        // message, but he opens the session to type in it, and his first message would read the whole cold conversation.
        // The same steps as WakeWith: verdict off the UI thread (before the compaction, which appends to the transcript
        // and would hide how the last turn ended), the thread told why the window is slow (ClickAnnouncement), the list
        // read again after it. A session brought back meanwhile (opened by hand, say) is not resumed, which would start a
        // copy: it is looked for instead, so the click still gets its window. A compaction that fails still resumes.
        // The turns the Stop button ended (task e58a63c4), read here on `scheduler` where the board is (CutOff).
        var stoppedTurns = StoppedTurns();
        // Taken on `scheduler` for the verdict off it (task f6fc30fc: a call before an account switch is cold).
        var cacheSince = CacheSince;
        var wake = OffThread(() =>
            {
                // Read here, on `background`, for the reason given in Heard.
                var cutOff = CutOff(session, stoppedTurns);
                retireWaiter(session.Id);
                return Task.FromResult((CutOff: cutOff, Verdict: CompactionVerdict(session, at, cacheSince)));
            })
            .SelectMany(prepared => prepared.Verdict.Verdict == ResumeCompaction.Verdict.Compact
                ? CompactBeforeWake(taskId, session, at, reason, prepared.Verdict.Prompt, ResumeCompaction.ClickAnnouncement)
                    .Select(compacted => (prepared.CutOff, Compacted: compacted))
                : Observable.Return((prepared.CutOff, Compacted: Result.Success(NoCompaction))))
            // ResumedAt: the moment the resume itself goes, after any compaction, for the wake ledger (ResumeRecorded).
            .SelectMany(prepared =>
            {
                if (prepared.Compacted.IsFailure)
                    return Observable.Return((prepared.CutOff, Compaction: NoCompaction, Resume: Maybe<Result<string>>.None, ResumedAt: at));
                var resumedAt = scheduler.Now;
                return OffThread(() => RunResume(ResumeArguments(taskId, session.Id, prepared.CutOff), session))
                    .Select(resumed => (prepared.CutOff, Compaction: prepared.Compacted.Value, Resume: Maybe.From(resumed), ResumedAt: resumedAt));
            })
            // A fault the CLI did not turn into a Result is a failure like any other (Ruling 13), not a dispatcher crash.
            .Catch((Exception e) => Observable.Return((CutOff: false, Compaction: NoCompaction, Resume: Maybe.From(Result.Failure<string>(e.Message)), ResumedAt: at)))
            .SelectMany(answer =>
            {
                wakingNow = wakingNow.Remove(session.Id);
                // From this answer on, the session is left alone for Grace, as after the queue's own resume (Settled).
                var now = scheduler.Now;
                answered = answered.Where(pair => pair.Value + SessionKeeper.Grace > now).ToImmutableDictionary().SetItem(session.Id, now);
                // Compacted, then found running again (or the list unreadable): nothing was resumed and nothing failed that
                // Petre must fix, so no thread line and no ResumeFailed question; the click looks for it as it is.
                if (answer.Resume.HasNoValue)
                {
                    trace?.Invoke($"claude sessions: {session.Id} was not resumed at the click after the compaction, it is looked for instead");
                    return LookFor(taskId, session.Id);
                }
                var result = answer.Resume.Value;
                // A click's resume carries no --chrome, so the process it started has no Claude in Chrome (task 3c321bab,
                // RunsWithChrome): the next @browser comment stops it and resumes it with the flag.
                if (result.IsSuccess) Chromed(session.Id, false);
                Answered(taskId, session.Id, answer.CutOff, result, compacted: answer.Compaction.Sizes);
                // A click's resume carries a prompt only for a cut-off session (ResumeArguments); a bare one starts no turn.
                ResumeRecorded(taskId, session, reason, answer.ResumedAt, prompted: answer.CutOff, result);
                return result.IsSuccess
                    ? LookFor(taskId, session.Id)
                    : Observable.Return(Result.Failure<ClaudeAgent>(result.Error));
            });

        // A click's wake is shared with the clicks that come while it runs (above), and leaves `clickWakes` once answered.
        var shared = wake
            .Finally(() => clickWakes = clickWakes.Remove(session.Id))
            .Replay(1)
            .RefCount();
        clickWakes = clickWakes.SetItem(session.Id, shared);
        return shared;
    }

    // A MESSAGE'S WAKE (ResumeWith: a comment, or one of Deskbar's own messages), on `scheduler` like WakeNow. Three steps,
    // the session held as being woken (wakingNow) across all of them, so the keeper, a click, a stop (StopNow) or the next
    // message neither resumes nor stops it meanwhile:
    //   1. off the UI thread: the cut-off check, the orphaned waiter retired (task daeaa26c), and the compaction verdict;
    //   2. for a big session gone cold only (task 9368d342, ResumeCompaction.VerdictOf): the thread says it is being
    //      compacted and why the reply is slow, `claude -p --resume <id> /compact` runs, and the list is read again, as
    //      after the keeper's compaction (PrepareDone). A session brought back meanwhile is NOT resumed, which would start
    //      a copy: the message goes back to the caller, which keeps it in the session's inbox (CommentWaker.Strand);
    //   3. `claude --bg --resume <id> <message>`. Done once the command ran: the message went with it, and waiting for the
    //      list would call a late listing a failure (final review of the comment wake, I4).
    // A compaction that fails or times out still resumes with the message (RunCompaction only traces it), so the message
    // is never lost to it. Not capped, as before: a comment is the user's own act, and Deskbar's messages are kept to the
    // inbox at the cap by the caller (CommentWaker's ToInbox). The compaction runs inside the session's "woken" stamp
    // (Woke), stamped again after it, so the cap counts the session as running throughout.
    // `chrome`: the message mentions @browser (task 3c321bab), so the resume carries --chrome (MessageArguments).
    // `reason`: the wake ledger's, written once the resume went out (ResumeRecorded); a compaction first has its own entry.
    IObservable<Result> WakeWith(Guid taskId, TaskSession session, string message, bool chrome, WakeReason reason)
    {
        // Waiting its turn in the queue: woken now instead, so the queue does not wake it a second time.
        queue = ImmutableQueue.CreateRange(queue.Where(r => r.Session.Id != session.Id));
        var at = scheduler.Now;
        ledger = ledger.Record(session.Id, at);
        wakingNow = wakingNow.Add(session.Id);
        Woke(session.Id);
        // A carry-on that skips the pace after an account switch counts its cold reload (ClaudeSessions.Reloads.cs, header).
        if (reason == WakeReason.ReserveResume && stoppedByOldAccount.Contains(taskId)) Admit(session.Id, taskId, at);
        // The turns the Stop button ended (task e58a63c4), read here on `scheduler` where the board is (CutOff).
        var stoppedTurns = StoppedTurns();
        // Taken on `scheduler` for the verdict off it (task f6fc30fc: a call before an account switch is cold).
        var cacheSince = CacheSince;
        return OffThread(() =>
            {
                // Read here, on `background`, for the reason given in Heard; before the compaction, which appends to the
                // transcript and would hide how the last turn ended.
                var cutOff = CutOff(session, stoppedTurns);
                retireWaiter(session.Id);
                return Task.FromResult((CutOff: cutOff, Verdict: CompactionVerdict(session, at, cacheSince)));
            })
            .SelectMany(prepared => prepared.Verdict.Verdict == ResumeCompaction.Verdict.Compact
                ? CompactBeforeWake(taskId, session, at, reason, prepared.Verdict.Prompt, ResumeCompaction.Announcement).Select(compacted => (prepared.CutOff, Compacted: compacted))
                : Observable.Return((prepared.CutOff, Compacted: Result.Success(NoCompaction))))
            // ResumedAt: the moment the resume itself goes, after any compaction, for the wake ledger (ResumeRecorded).
            .SelectMany(prepared =>
            {
                if (prepared.Compacted.IsFailure)
                    return Observable.Return((prepared.CutOff, Compaction: NoCompaction, Resume: Maybe<Result<string>>.None, Why: prepared.Compacted.Error, ResumedAt: at));
                var resumedAt = scheduler.Now;
                return OffThread(() => RunResume(MessageArguments(session.Id, message, chrome), session))
                    .Select(resumed => (prepared.CutOff, Compaction: prepared.Compacted.Value, Resume: Maybe.From(resumed), Why: "", ResumedAt: resumedAt));
            })
            // A fault the CLI did not turn into a Result is a failure like any other (Ruling 13), not a dispatcher crash.
            .Catch((Exception e) => Observable.Return((CutOff: false, Compaction: NoCompaction, Resume: Maybe.From(Result.Failure<string>(e.Message)), Why: "", ResumedAt: at)))
            .Select(answer =>
            {
                wakingNow = wakingNow.Remove(session.Id);
                // From this answer on, the session is left alone for Grace, as after the queue's own resume (Settled).
                var now = scheduler.Now;
                answered = answered.Where(pair => pair.Value + SessionKeeper.Grace > now).ToImmutableDictionary().SetItem(session.Id, now);
                // Compacted but not resumed: no ResumeFailed question (nothing failed that Petre must fix), the caller keeps
                // the message in the inbox, where the session that came back reads it at its next stop.
                if (answer.Resume.HasNoValue)
                {
                    trace?.Invoke($"claude sessions: {session.Id} was not resumed with its message after the compaction, {answer.Why}");
                    return Result.Failure($"The session was compacted but not resumed: {answer.Why}.");
                }
                var result = answer.Resume.Value;
                // Whether the process this resume started has Claude in Chrome (task 3c321bab, RunsWithChrome).
                if (result.IsSuccess) Chromed(session.Id, chrome);
                Answered(taskId, session.Id, answer.CutOff, result, withMessage: true, compacted: answer.Compaction.Sizes);
                // A message's resume always carries its prompt, the message.
                ResumeRecorded(taskId, session, reason, answer.ResumedAt, prompted: true, result);
                return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
            });
    }

    // Step 2 of WakeWith and of WakeNow (task 9368d342), on `scheduler`: what the compaction did, or a failure when the
    // session must not be resumed after it (listed again, or the list could not be read: "cannot tell" resumes nothing, as
    // in ResumeWith). `announce` is the thread's line for the wake: ResumeCompaction.Announcement for a message,
    // ClickAnnouncement for a click.
    IObservable<Result<Compaction>> CompactBeforeWake(Guid taskId, TaskSession session, DateTimeOffset at, WakeReason reason, long prompt, Func<long, string> announce)
    {
        // Said BEFORE it runs, so the minute with no reply is explained while it passes (the task's ask, 2026-11-29).
        Say(taskId, announce(prompt));
        // And on the task's line for as long as it runs (task a19a4516): the thread is seen only with the page open, the
        // line wherever the task shows. Taken back however the compaction ends, on `scheduler` (OffThread observes there).
        ShowCompacting(taskId);
        // And on the task's page, as its working line (Deskbar task 05ff383d, WakeStepOf): the session is not live meanwhile,
        // so its transcript cannot say that anything is at work.
        CompactingStarts(session.Id);
        return OffThread(() => RunCompaction(session, at, prompt, new WakeEntry(at, session.Id, Maybe.From(taskId), reason)))
            .Finally(() =>
            {
                EndCompacting(taskId);
                CompactingEnds(session.Id);
            })
            .SelectMany(compaction =>
            {
                trace?.Invoke($"claude sessions: {session.Id} {compaction.Trace}");
                // The cap counts a woken session as running for a while from its stamp; the compaction used that up, so
                // the stamp starts again here and covers the resume that follows (as PrepareDone).
                Woke(session.Id);
                return OffThread(() => cli.Run(AgentsArguments, null, ReadTimeout))
                    .Select(read => read.Bind(ClaudeAgents.Parse)
                        .MapError(error => $"the list could not be read: {error}")
                        // Running again, that is with a process (task 7e59e27c): an ended row still listed is resumed.
                        .Ensure(fresh => !ClaudeAgents.Runs(fresh, session.Id), "the list shows it again")
                        .Map(_ => compaction));
            });
    }

    // Looks for the session in the list (Listed), or joins the look already under way for it. The shared look leaves
    // `looking` once it ends, on `scheduler` like every other field change here, so the next click after it starts afresh.
    IObservable<Result<ClaudeAgent>> LookFor(Guid taskId, string sessionId)
    {
        if (looking.TryGetValue(sessionId, out var underWay)) return underWay;
        var look = Listed(taskId, sessionId, FindAttempts)
            .Finally(() => looking = looking.Remove(sessionId))
            .Replay(1)
            .RefCount();
        looking = looking.SetItem(sessionId, look);
        return look;
    }

    // Being resumed right now: the queue's one in flight, or a click's.
    bool Waking(string sessionId) => inFlight.Map(id => id == sessionId).GetValueOrDefault(false) || wakingNow.Contains(sessionId);

    // Reads the list until it shows the session, a pause between reads (about ten seconds in all, as Start's Find).
    // Not found in time is said in the task's thread, so a click that opened nothing has its reason where Petre looks.
    //
    // TASK 7e59e27c: found means listed WITH a process (ClaudeAgents.Runs). The ended row a resume is bringing back is
    // listed with none until the new process shows, and handing that row to the caller would attach a window whose
    // `claude attach` wakes the session itself, beside the resume. And while the session is still being woken (Waking:
    // another click's resume, or a message's, whose big cold conversation is compacted first, 35 seconds on 2026-12-01),
    // a read that does not find it spends no attempt: the look waits for that wake to answer, however long its
    // compaction takes (it has its own timeout), and only then counts the ten seconds for the list to show the session.
    //
    // DESKBAR-REPORTS #32, deliberately NOT applied here: a resumed session has a transcript, and `claude --bg --resume` often
    // forks it to a new id (NoteCopy), leaving the original row listed with no process, so "listed with no process after the
    // resume" cannot be told from a session waiting on a question. Only a START wait says so (Found; WaitingAtStart's header).
    IObservable<Result<ClaudeAgent>> Listed(Guid taskId, string sessionId, int attemptsLeft) =>
        OffThread(() => cli.Run(AgentsArguments, null, ReadTimeout))
            .SelectMany(read => FailedMeanwhile(sessionId) is { HasValue: true } failed
                // The resume this look waited on (another click's, or the queue's) failed while it looked: nothing will
                // be listed, its reason is in the thread already, and "was resumed" would be untrue (review of 0bdf74d0).
                ? Observable.Return(Result.Failure<ClaudeAgent>(failed.Value))
                : read.Bind(ClaudeAgents.Parse)
                    .Map(list => list.TryFirst(agent => agent.SessionId == sessionId && agent.HasProcess))
                    .GetValueOrDefault(Maybe<ClaudeAgent>.None) is { HasValue: true } found
                ? Observable.Return(Result.Success(found.Value))
                : Waking(sessionId)
                    ? Observable.Timer(FindPause, scheduler).SelectMany(_ => Listed(taskId, sessionId, attemptsLeft))
                : attemptsLeft > 1
                    ? Observable.Timer(FindPause, scheduler).SelectMany(_ => Listed(taskId, sessionId, attemptsLeft - 1))
                    : Observable.Return(Said(taskId, Result.Failure<ClaudeAgent>(
                        $"Session {sessionId} was resumed, but Claude Code did not list it within {FindAttempts * FindPause.TotalSeconds:0} seconds, so no window was opened on it."))));

    // The session's latest resume answered with a failure and none is under way now. Runs on `scheduler`.
    Maybe<string> FailedMeanwhile(string sessionId) =>
        !Waking(sessionId) && failedWith.TryGetValue(sessionId, out var error) ? error : Maybe<string>.None;

    // A click's failure, said in the task's thread and handed back.
    Result<ClaudeAgent> Said(Guid taskId, Result<ClaudeAgent> failure)
    {
        Say(taskId, failure.Error);
        return failure;
    }

    public void Dispose()
    {
        // Starts still waiting for a slot end QUIETLY (see Start): their tasks are never completed, so no caller hears a
        // failure (a recurring run would ask StartFailedQuestion for a start nothing refused). Deskbar is closing, and the
        // callers' subscriptions go with it.
        pendingStarts = ImmutableQueue<PendingStart>.Empty;
        stopping.OnNext(System.Reactive.Unit.Default);
        subscriptions.Dispose();
        live.OnCompleted();
        liveRead.OnCompleted();
        listProblem.OnCompleted();
        takingMessageChanged.OnCompleted();
    }

    // --- the poll ---------------------------------------------------------------------------------------------------

    void Read()
    {
        if (reading) return;
        reading = true;
        // When the list is asked for, before the CLI runs: whatever the list says, it says as of no earlier than this.
        var askedAt = scheduler.Now;
        // Task e01a7608: the transcripts whose tails Heard asks about, taken here on the UI thread, are read in the same
        // background step once the list is in (WarmTails, ClaudeSessions.TailWarm.cs), each changed one once, so Heard
        // finds its tail answers cached instead of reading the files on the dispatcher. After the CLI run, so the
        // files are as fresh as they can be when Heard looks.
        var warm = TailsToWarm();
        // The error path matters (Ruling 13): a fault the CLI did not turn into a Result would otherwise be an unhandled
        // exception on the dispatcher, and `reading` would stay set, so no list would ever be read again.
        readCall.Disposable = OffThread(async () =>
        {
            var listed = await cli.Run(AgentsArguments, null, ReadTimeout).ConfigureAwait(false);
            WarmTails(warm, askedAt);
            return listed;
        }).Subscribe(
            read =>
            {
                reading = false;
                Heard(read, askedAt);
            },
            error =>
            {
                reading = false;
                trace?.Invoke($"claude sessions: list read threw: {error.Message}");
                if (manager.State.ClaudeTasksInEffect) listProblem.OnNext(Problem(error.Message));
            });
    }

    // Ruling 18: a fresh watch. Nobody's absence is known yet, so every session counts as missing from now.
    void StartWatching()
    {
        watchingSince = scheduler.Now;
        goneSince = ImmutableDictionary<string, DateTimeOffset>.Empty;
    }

    // Since when a session has been missing from the good reads (Ruling 18): the read that first missed it after it was
    // listed, and never before the watch began.
    DateTimeOffset AbsentSince(string sessionId) =>
        goneSince.TryGetValue(sessionId, out var gone) && gone > watchingSince ? gone : watchingSince;

    // Ruling 20: Manage's line. One line, since Claude's message can run to several.
    static Maybe<string> Problem(string error) =>
        $"Claude Code's list of sessions cannot be read, so nothing is resumed: {string.Join(" ", error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))}";

    void Heard(Result<string> read, DateTimeOffset askedAt)
    {
        // Turned off while the read was out: its answer is not wanted.
        if (!manager.State.ClaudeTasksInEffect) return;

        var parsed = read.Bind(ClaudeAgents.Parse);
        if (parsed.IsFailure)
        {
            // Cannot tell. Not even the queue is trusted: it was decided on a list that is now unconfirmed. Said once
            // per run of failures (Ruling 12): `claude` missing fails every 15 s, and one line says all there is to say.
            ForgetCanaryIfQueuedOnly(queue.Select(r => r.Session.Id));
            queue = ImmutableQueue<KeeperStep.Resume>.Empty;
            if (!unreadable) trace?.Invoke($"claude sessions: list not read, tasks keep what the hooks said: {parsed.Error}");
            unreadable = true;
            listProblem.OnNext(Problem(parsed.Error));
            return;
        }

        if (unreadable) trace?.Invoke("claude sessions: list read again");
        unreadable = false;
        firstGoodRead ??= scheduler.Now;
        listProblem.OnNext(Maybe<string>.None);
        // The usage probe's own session is never one of ours to count, keep, adopt or stop (WithoutProbes).
        // Nor is a keep-warm round's (task c7626c04, KeepWarmView): it takes no slot, keeps no task busy and is not adopted.
        var listed = KeepWarmView(WithoutProbes(parsed.Value));
        var now = scheduler.Now;
        // Ruling 18: a session the last good read listed and this one does not has been missing since now; one listed
        // again is no longer missing. Entries older than Settle say no more than the watch's start does, so they go.
        var listedIds = listed.Select(agent => agent.SessionId).ToHashSet();
        goneSince = goneSince
            .Where(pair => !listedIds.Contains(pair.Key) && pair.Value > now - SessionKeeper.Settle)
            .Concat(lastLive.Select(agent => agent.SessionId).Distinct()
                .Where(id => !listedIds.Contains(id) && !goneSince.ContainsKey(id))
                .Select(id => KeyValuePair.Create(id, now)))
            .ToImmutableDictionary();
        lastLive = listed;
        // Deskbar task f3a15645: a task newly seen Closed has its repos swept (ClaudeSessions.Worktrees.cs).
        SweepNewlyClosed();
        // Each listed session keeps the moment it was first seen; one that left the list is forgotten.
        firstSeen = listed.Select(agent => agent.SessionId).Distinct()
            .ToImmutableDictionary(id => id, id => firstSeen.TryGetValue(id, out var seen) ? seen : now);
        // Sessions Start launched join their tasks first, so the keeper sees them known and does not adopt them.
        Claim(listed);
        tasks.Reconcile(listed);
        // Stalled tasks (spec docs/superpowers/specs/2026-11-23-stalled-claude-tasks-design.md): a Claude task no session
        // has worked on for 15 minutes goes back to Petre, and back to Claude once its session works again. Any session
        // listed busy keeps its task with Claude; only one listed for BusyGrace takes a task back, because a session just
        // resumed reports busy for up to 30 seconds while idle (and right after a Deskbar restart every session is inside
        // the grace, which must not hand a busy one's task back). An unreadable list never gets here (see above), so
        // "cannot tell" moves nothing.
        var busy = listed.Where(agent => agent.Busy).ToArray();
        // Deskbar task 8a915875: a session listed busy whose Stop hook came after its last prompt (ClaudeRunning.
        // TurnEndedByHook, the rule the cap and the working mark already use) only waits on a background job of its own.
        // The stalled step does not count it busy, and asks its task after StalledTasks.AfterOwnJob instead of After,
        // since the job wakes it when it fires (StalledTasks' header). Not by the list's TurnOver alone: with no Stop heard
        // there may be no waiter to read the ask (StalledTasks' header).
        var turnStarted = tasks.TurnsStarted;
        var turnEnded = tasks.TurnsEnded;
        var ownJob = busy
            .Where(agent => ClaudeRunning.TurnEndedByHook(agent.SessionId, turnStarted, turnEnded))
            .Select(agent => agent.SessionId).ToHashSet();
        tasks.Stalled(
            busy.Select(agent => agent.SessionId).ToHashSet(),
            busy.Where(agent => now - firstSeen[agent.SessionId] >= StalledTasks.BusyGrace).Select(agent => agent.SessionId).ToHashSet(),
            // A4 of the limit-resume fix: a task whose latest session waits for the usage limit is not stalled, it waits.
            // Task a7604100: nor is one the keeper still owes a wake after the limit (KeeperOwedSessions).
            // Task 543e147b: nor is one stopped at the usage reserve, which waits for its carry-on.
            LimitHeldSessions().Union(KeeperOwedSessions(listed)).Union(ReserveStoppedSessions()).ToHashSet(),
            // Task 5c939199: a task already handed back to the user goes back to Claude to wait its turn only when the keeper
            // itself will resume its session (its own queue or limit case, not a click or the settle window), or it waits
            // for the reserve's carry-on.
            turnHeld: KeeperOwedSessions(listed, turnOnly: true).Union(ReserveStoppedSessions()).ToHashSet(),
            // C3: at the cap no stalled ask is sent, since its session could not get a slot to answer. Under the usage pace
            // that can last hours, so there the ask is still made and waits its turn for a slot in CommentWaker, and the task
            // stays Claude's meanwhile (Deskbar task bb52a87a; it used to go straight back to Petre unasked).
            holdAsks: AtCap(),
            // ...and only when the pace, not the plain setting, holds the slots: with pacing off the old rule stands.
            askInTurn: CurrentPace() is { Binds: true, Mode: not (PaceMode.Off or PaceMode.NoReading) },
            ownJob: ownJob,
            // Which commands and Monitors those still have running, as the last poll read their transcripts: a session that said
            // it waits on one is not asked again while it runs (Deskbar task 94286255).
            jobs: ownJob.ToDictionary(id => id, id => BackgroundOf(id).WaitJobs),
            // The deploy checks are not held by the busy machine (Deskbar task c200edf4, UsagePace.BesideBusy): while it is
            // what holds the pace they wait only for the slots the usage would leave; otherwise for the cap, as the asks.
            holdDeployChecks: CurrentPace().Mode == PaceMode.Busy ? FreeSlotsBesideBusy() <= 0 : AtCap());
        // Held starts live in memory only, so a "Waits to start" line no waiting start stands behind was left by a run before
        // a Deskbar restart (ReleaseStarts, StartAnyway and Hold all take the line back in the same step that takes the start
        // out). Since task baf83d68 (item 8, "a held start keeps its place over a Deskbar restart") the line IS the record:
        // RequeueStart puts the start back in the queue where its task has one folder to start in, and only a task with
        // several or none loses its line, with a word in its thread, so it does not claim a start that will never come.
        tasks.Board.Tasks
            // Open tasks only, as in NoteQueuedResumes (task f9b7a6cc): a closed task's line cannot be set, and every poll
            // would trace the refusal again.
            .Where(task => task.IsOpen && task.StatusLine.StartsWith(StartQueuedLine, StringComparison.Ordinal) && !pendingStarts.Any(p => p.TaskId == task.Id))
            // Oldest task first (task 6f5463e6). StartOrder sorts by when each start was asked for, and that moment was
            // in memory only, so a start that comes back here is dated by when its task was made (RequeueStart), the
            // nearest record of who has waited longest; being earlier than now, it also stays ahead of a start asked for
            // between the restart and this poll.
            .OrderBy(task => task.Created)
            .ToList()
            .ForEach(RequeueStart);
        ForgetAnswered();
        // A6: a resume the usage limit answered within two minutes is the limit holding, not a crash, so it leaves the
        // loop guard's count (ResumeLedger.ExcuseLimitHit). Asked of every session the ledger holds; LastTurnError is cached.
        ledger = ledger.Resumes.Keys.ToList().Aggregate(ledger, (kept, id) =>
            SessionById(id).Map(session => kept.ExcuseLimitHit(id, LastTurnError(session))).GetValueOrDefault(kept));
        holdsTraced = holdsNow;
        holdsNow = ImmutableHashSet<string>.Empty;
        CheckCanary(now);
        CheckWarmGuesses(now);

        // With the resume off, the keeper is still asked (for its adoptions), but told every transcript exists, so it
        // reads no files for steps nobody will take.
        var resuming = manager.State.ClaudeResumeInEffect;
        // The manager is left out of what the keeper sees: it is never adopted as a task nor stopped as a finished one.
        var keeperView = KeeperView(listed);
        RefuteLiftWakes();
        SessionKeeper.Plan(tasks.Board, keeperView, ledger,
                resuming ? Resumable : _ => true,
                // Task 5c939199: the keeper resumes only a session whose last turn was cut off (or stopped on a usage limit).
                // Read here from the transcript's TAIL, cached until the file changes (LastTurnCutOff), as LimitError is.
                // The continue message itself is still decided on the whole file when the resume is ISSUED, off the UI
                // thread (Issue): a transcript can run to tens of MB and this runs on every poll.
                // Task c4e6d782: less the errors ActOnTurnErrors deals with (KeeperCutOff, ClaudeSessions.TurnErrors.cs).
                resuming ? KeeperCutOff : _ => true,
                scheduler.Now,
                // Ruling 18: no step for a session missing less than SessionKeeper.Settle.
                AbsentSince,
                // Task daeaa26c: a session stopped on a usage limit waits for the reset, then is woken (a listed one is
                // stopped first). Read from the transcript's tail, cached until the file changes (LastTurnError).
                // Task f106a9d2: a session stopped on a dead login is handed over the same way (KeeperError)...
                resuming ? KeeperError : null,
                // Task e948b383: or sooner, once a transcript shows the API answering again after its error.
                resuming ? LimitLifted : Maybe<DateTimeOffset>.None,
                // ...and woken once the usage probe has answered after its error (ClaudeSessions.Login.cs).
                resuming && !LoginDead ? loginBackAt : Maybe<DateTimeOffset>.None)
            // A task the caller leaves alone (a resting usage investigator, `leaveAlone`) gets no resume, nor the give-up
            // that only follows resumes.
            .Where(step => step switch
            {
                // Task 543e147b: nor does a session stopped at the usage reserve; its carry-on brings it back (LeftForReserve).
                KeeperStep.Resume resume => !leaveAlone(resume.TaskId) && !LeftForReserve(resume.TaskId),
                KeeperStep.GiveUp giveUp => !leaveAlone(giveUp.TaskId) && !LeftForReserve(giveUp.TaskId),
                _ => true,
            })
            .ToList()
            .ForEach(step => Take(step, resuming));
        // The queue keeps the keeper's order across polls (C3): a resume queued now for a task waiting on the user goes
        // ahead of one queued earlier for a Backlog task, since only so many go at once under the cap. Within a status and
        // importance, what each wake costs comes next (pacing step 4, ClaudeSessions.Reloads.cs): warm before cold, small
        // before big.
        queue = ImmutableQueue.CreateRange(SessionKeeper.QueueOrder(queue, resume => Current(resume.TaskId), resume => ReloadOf(resume.Session.Id)));
        // Starts waiting for a slot go before the queued resumes: each was asked for (C3).
        ReleaseStarts();
        // Then, with no start waiting and a slot free, the next of Claude's backlog tasks nobody started (task 54139aa1,
        // ClaudeSessions.Pickup.cs): after the queue, since a start somebody asked for goes before one Deskbar chose.
        PickUp();
        // ...and the folders of those still waiting are kept for a restart (task 6ea4e6fb).
        SaveWaitingStarts();
        NoteLimits(listed, now, resuming);
        // Task f106a9d2: the same for sessions stopped on a dead Claude login (ClaudeSessions.Login.cs).
        NoteLogins(listed, resuming);
        // Task c4e6d782: every other red line Claude Code wrote (a server error, a full context, anything only Petre can
        // fix) is retried, cleared into a fresh session or put to him (ClaudeSessions.TurnErrors.cs).
        ActOnTurnErrors(listed, now, resuming);
        // Task 777a8519: a resume the cap holds says so on its task, and the line goes once it is no longer queued. After
        // NoteLimits, which takes back a "Stopped on the usage limit" line at the reset, so the poll that clears that line
        // writes this one at once instead of one poll later.
        NoteQueuedResumes();
        // Task a19a4516: a "Compacting" line no compaction stands behind, left by a Deskbar that closed during one.
        ClearStaleCompactingLines();
        // Task e948b383: sessions that stopped on a wrap_up note are told to carry on, and the signs read for the next poll.
        WakeNoteStops(keeperView, now, resuming);
        // Task 543e147b: inside the usage reserve, running turns of Deskbar's own work are stopped too, and told to carry
        // on once it is over (ClaudeSessions.ReserveStop.cs).
        ReserveStopTick(listed, now);
        // Task c454d19a: while the machine is busy, working background sessions are asked once to finish their step and
        // wait, and told to carry on, paced, once it calms down (ClaudeSessions.MachineBusy.cs).
        BusyPauseTick(listed, now);
        // Task 4283d685: a task marked "Close when finished" whose turn is over by its hooks' word and that nothing holds is
        // settled, in case its turn end came while Deskbar had paused it (ClaudeSessions.ReserveStop.cs, FinishedCloseTick).
        FinishedCloseTick();
        // Task f60e7e6f: a carry-on either of the two above wrote, or one from earlier, says what holds it now, so the Inbox
        // files it by that and not by the hold that ended (ClaudeSessions.Pace.cs, Core's CarryOnWait).
        NoteCarryOnWaits();
        // Task 3206e543: the usage log's waits and goes, read from the lines every road above has written by now, and the
        // starts past the pace brought up to date (ClaudeSessions.UsageLog.cs).
        NoteUsageLogTick(now);
        ScanLimitSignsIfDue(now, resuming);
        // The usage meter (step 1 of the usage pacing design): the probe, when the meter's schedule says a reading is due.
        // After the limit scan, which drops an old proof once no session is stopped on the limit. First a look at which
        // Claude account is signed in (Deskbar task c8971750, ClaudeSessions.Account.cs): a switch made outside Deskbar
        // (/login, `claude auth login`) drops the old account's reading and owes a new one, which the call below sends.
        AccountMayHaveChanged();
        ReadUsageIfDue(now, resuming);
        // Usage pacing step 2 (ClaudeSessions.Reckoning.cs): one busy sample a poll, the manager included, and the
        // transcripts summed for the dead reckoning when due. Nothing decides on it yet.
        var busyNow = ClaudeRunning.Count(lastLive.ToList(), wokenAt, now, tasks.TurnsStarted, tasks.TurnsEnded);
        SampleBusy(now, busyNow);
        ReckonIfDue(now, busyNow > 0);
        // Task c7626c04: waiting sessions' caches kept warm, after the meter (the budget reads its last reading) and after
        // the queues and the wakes above, which say whose work the cap holds.
        KeepWarmTick(now);
        // Task b0fd7957: what each task's sessions spent, kept on the task.
        ScanCostsIfDue(now);
        // Task 2eeb5589: windows a limit restart closed come back once their woken session is listed.
        Reopen(listed, now);

        // Job 5: finished tasks' idle sessions are stopped. Asked after the keeper's steps, on the same board and list.
        idleSince = listed.Where(agent => !agent.Busy).Select(agent => agent.SessionId).Distinct()
            .ToImmutableDictionary(id => id, id => idleSince.TryGetValue(id, out var since) ? since : now);
        turnOverSince = listed.Where(agent => agent.TurnOver).Select(agent => agent.SessionId).Distinct()
            .ToImmutableDictionary(id => id, id => turnOverSince.TryGetValue(id, out var since) ? since : now);
        stopSent = stopSent.Where(pair => StopRecordStands(pair, listed)).ToImmutableDictionary();
        SessionKeeper.Stops(tasks.Board, keeperView,
                id => idleSince.TryGetValue(id, out var since) ? since : now,
                id => turnOverSince.TryGetValue(id, out var since) ? since : now,
                windowOpen, now)
            // Not while it is being resumed (a click on the Done task), and not again while a stop sent is on its way.
            .Where(stop => !Queued(stop.Agent.SessionId) && !AnsweredWithinGrace(stop.Agent.SessionId))
            .Where(stop => !stopSent.TryGetValue(stop.Agent.SessionId, out var sent) || (!sent.GaveUp && now - sent.At >= StopRetry))
            // Deskbar task 63f7757d: a session still listed after StopTries stops is given up on, with one trace line.
            .Where(stop => !GiveUpStopping(stop, now))
            .ToList()
            .ForEach(Stop);

        // What the waiting sessions still have running (Deskbar task a4094a85, ClaudeSessions.Background.cs), read off the
        // thread for the next list's working marks.
        ReadBackground(listed, now);
        // A session listed working that no hook has spoken for since Deskbar started gets its turn's end from its
        // transcript (Deskbar task d9e8af73, ClaudeSessions.TurnSeed.cs), so a restart does not count it as running.
        SeedTurnEnds(listed);
        // A resume with a prompt that has not started its turn in time is said on its task (Deskbar task 9a55bc0f,
        // ClaudeSessions.Landing.cs).
        CheckLanding(listed, askedAt);
        // A background session waiting on a dialog nobody heard of is asked on its task (task bf518019, ClaudeSessions.Landing.cs).
        CheckWaiting(listed, askedAt);
        live.OnNext(listed);
        liveRead.OnNext(new AgentsRead(listed, askedAt));
        Drain();
    }

    // `claude stop <short id>` off the UI thread. The short id is what the stop takes (`claude --bg` prints it, and it is
    // the first eight characters of the session id, also after a resume: measured). Success is said in the task's
    // thread, so the session shown as ended there has its reason; a failure is traced only, and retried after StopRetry.
    // A recurring task's run that is over (KeeperStep.Stop.BetweenRuns; task 0b78269e, spec
    // docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, "A run ends") is stopped the same way, but its stop is
    // only traced: every run ends in one, so an hourly job would add a line to the thread every hour, and the task is not
    // finished, so the line would also be wrong. The next run starts fresh; nothing needs resuming.
    void Stop(KeeperStep.Stop stop)
    {
        var sessionId = stop.Agent.SessionId;
        var shortId = stop.Agent.ShortId.GetValueOrDefault(sessionId[..Math.Min(8, sessionId.Length)]);
        var at = scheduler.Now;
        var sent = stopSent.TryGetValue(sessionId, out var before)
            ? before with { At = at, Tries = before.Tries + 1 }
            : new StopsSent(at, 1, stop.Agent.HasProcess);
        stopSent = stopSent.SetItem(sessionId, sent);
        trace?.Invoke($"claude sessions: stopping {sessionId}, its task {stop.TaskId} is {(stop.StoodDown ? "held by the session it stood down for" : stop.BetweenRuns ? "between runs" : "finished")}{(sent.Tries > 1 ? $" (stop {sent.Tries})" : "")}");
        OffThread(() => cli.Run(["stop", shortId], null, LaunchTimeout))
            .TakeUntil(stopping)
            .Subscribe(
                result => result
                    .Tap(() =>
                    {
                        // A stood-down session's stop (Deskbar task dc117467) and a recurring task's stop between runs are
                        // only traced: the task is not finished. They mark nothing, so a later stop of the same listed
                        // session as a finished task's still says so.
                        if (stop.BetweenRuns || stop.StoodDown) return;
                        // Deskbar task 63f7757d: said and swept once per record. A stop Claude Code answers with success
                        // may leave the session listed (see StopTries), and its retry is no second event. No record means
                        // the list no longer shows the session (pruned each poll): said as usual.
                        var current = stopSent.TryGetValue(sessionId, out var record) ? Maybe<StopsSent>.From(record) : Maybe<StopsSent>.None;
                        if (current.Map(r => r.Said).GetValueOrDefault(false)) return;
                        current.Tap(r => stopSent = stopSent.SetItem(sessionId, r with { Said = true }));
                        Say(stop.TaskId, "Stopped, since the task is finished. Open the task to resume it.");
                        // Deskbar task f3a15645: a Closed task's worktree is free of its session now, so its repos are swept.
                        SweepAfterStop(stop.TaskId);
                    })
                    .TapError(e => trace?.Invoke($"claude sessions: stop of {sessionId} failed: {e}")),
                error => trace?.Invoke($"claude sessions: stop of {sessionId} threw: {error.Message}"));
    }

    // Deskbar task 63f7757d: true once a row with no process has had StopTries stops and is due another (the list still
    // shows it a StopRetry after the last). The first time, the give-up is recorded and traced, once; the caller's filter
    // keeps it from coming here again while the record stands. A row WITH a process is never given up on: it holds memory
    // and may take a slot from the cap, so its stop goes on being retried every StopRetry, as before this task, and only
    // its thread line is kept to one (Said).
    bool GiveUpStopping(KeeperStep.Stop stop, DateTimeOffset now)
    {
        var sessionId = stop.Agent.SessionId;
        if (stop.Agent.HasProcess || !stopSent.TryGetValue(sessionId, out var sent) || sent.Tries < StopTries) return false;
        stopSent = stopSent.SetItem(sessionId, sent with { GaveUp = true });
        trace?.Invoke($"claude sessions: gave up stopping {sessionId} (task {stop.TaskId}): `claude agents` still lists it with no "
            + $"process after {sent.Tries} stops, the last at {sent.At:HH:mm:ss}; not stopped again until it leaves the list, gains a "
            + "process or is woken");
        return true;
    }

    // Deskbar task 63f7757d: a session's stop record stands while the list shows it as it was when the first stop went: the
    // same session, with or without a process as then, and not woken by Deskbar since the last stop. A ghost row resumed
    // in place keeps its session id and only gains a process (the test rig's Woken, task 7e59e27c), so without the last
    // two checks a given-up ghost brought back to life would never be stopped again once its task was finished again.
    bool StopRecordStands(KeyValuePair<string, StopsSent> pair, IReadOnlyCollection<ClaudeAgent> listed) =>
        listed.Any(agent => agent.SessionId == pair.Key && agent.HasProcess == pair.Value.HadProcess)
        && !(wokenAt.TryGetValue(pair.Key, out var woken) && woken > pair.Value.At);

    // One listed session's stops (see the field stopSent, StopTries and StopRecordStands). HadProcess is the row's
    // ClaudeAgent.HasProcess at the first stop.
    sealed record StopsSent(DateTimeOffset At, int Tries, bool HadProcess, bool Said = false, bool GaveUp = false);

    void Take(KeeperStep step, bool resuming)
    {
        switch (step)
        {
            // Only a session listed for AdoptAfter: before that it may still join its own task (Ruling 11). And only one
            // SessionKeeper.Adoptable allows: whose hooks have said, since Deskbar started, that a person is at it (Ruling
            // 17: `claude agents` lists a `claude -p` run as "interactive", so the list alone would adopt every scripted
            // call), or a background session a process runs, whoever started it and whether or not Deskbar heard its
            // hooks (task a1ebbf15). Never a throwaway's. With only Deskbar's own sessions on the tasks (task 00cf2ab1) the
            // hooks' word counts for a background session alone, so a session the user opened by hand is not adopted.
            // Not while a keep-warm round resumed a session in that folder (task c7626c04, KeepWarmDesk.HoldsAdoptionIn):
            // a session there may be the round's copy, which joins the round's task instead.
            // A session another task's session started (Deskbar task 2cac9192, StartedSessions) becomes that task's helper
            // at once, under the name the list gives it, without the two minutes an ordinary adoption waits: its starter
            // is known, so there is no task of its own it might still join. Its hooks usually got there first.
            case KeeperStep.Adopt started when tasks.WasStarted(started.Agent.SessionId) && !hosted(started.Agent):
                tasks.TakeStarted(started.Agent.SessionId, started.Agent.Folder, started.Agent.Name);
                break;
            case KeeperStep.Adopt adopt when ListedFor(adopt.Agent.SessionId) >= AdoptAfter
                && !(keepWarm?.HoldsAdoptionIn(adopt.Agent.Folder, (a, b) => Deskbar.Core.Control.FolderPath.Same(a, b, longPath)) ?? false)
                && !hosted(adopt.Agent)
                && SessionKeeper.Adoptable(adopt.Agent, tasks.WasAttended(adopt.Agent.SessionId), throwaway(adopt.Agent.Folder), manager.State.ClaudeOwnSessionsOnlyInEffect):
                tasks.Adopt(adopt.Agent, workspaceOfFolder(adopt.Agent.Folder))
                    .TapError(e => trace?.Invoke($"claude sessions: {adopt.Agent.SessionId} not adopted: {e}"));
                break;
            case KeeperStep.GiveUp giveUp when resuming:
                tasks.Ask(giveUp.TaskId, giveUp.Reason, TaskComment.DeskbarAuthor)
                    .Tap(() => LatestSessionOf(giveUp.TaskId).Tap(id => givenUp = givenUp.Add(id)))
                    .TapError(e => trace?.Invoke($"claude sessions: give-up not asked on {giveUp.TaskId}: {e}"));
                break;
            // A restart (StopFirst) never while the window of Deskbar's on the task is in front: `claude stop` closes it
            // (measured 2026-11-25), and in front Petre may be typing in it. A window open behind others no longer holds the
            // restart back (task 2eeb5589): the session was woken 17 minutes late waiting for Petre to notice. Wake notes
            // the window and Reopen opens it again on the woken session.
            // A wake on a proof goes only as the canary, or after the canary answered (A3; MayWakeOnProof).
            case KeeperStep.Resume resume when resuming && !Queued(resume.Session.Id) && !(resume.StopFirst.HasValue && WindowInFrontOn(resume.TaskId))
                && (!OnProof(resume) || MayWakeOnProof(resume.Session, resume.TaskId)):
                queue = queue.Enqueue(resume);
                NoteLiftWake(resume);
                break;
        }
    }

    // A resume after a usage limit whose reset (plus its margin) is still ahead: made on a proof that the limit is gone.
    bool OnProof(KeeperStep.Resume resume) =>
        resume.AfterLimit
        && LimitError(resume.Session).Bind(error => error.ResetsAt).Map(resetsAt => scheduler.Now < SessionKeeper.WakeAfterLimit(resetsAt)).GetValueOrDefault(false);

    // THE CANARY'S GATE (A3, see the field `canary`). True when a wake on a proof may go now: the canary has answered and no
    // session has hit the limit since, or no canary is out, in which case this session BECOMES the canary. False while
    // another session is the canary; the hold is traced once per change.
    // `sentNow`: the wake goes at once (a wrap_up wake), so its clock starts now; a queued resume's starts when it is
    // issued (Wake).
    bool MayWakeOnProof(TaskSession session, Guid taskId, bool sentNow = false)
    {
        if (limitSigns.Proof(canaryProved).HasValue) return true;
        if (canary.HasValue)
        {
            if (canary.Value.SessionId == session.Id) return true;
            Hold($"canary:{session.Id}", $"claude sessions: wake of {session.Id} on a proof waits for the canary on task {canary.Value.TaskId} to be answered");
            return false;
        }
        canary = Maybe.From<(Guid, string, Maybe<DateTimeOffset>)>((taskId, session.Id, sentNow ? Maybe.From(scheduler.Now) : Maybe<DateTimeOffset>.None));
        trace?.Invoke($"claude sessions: {session.Id} (task {taskId}) is the canary for the proof that the usage limit is gone; other wakes on the proof wait for its answer");
        return true;
    }

    // Before each poll's steps: the canary's task answered (the limit is gone), hit the limit again, or showed neither
    // within the loop window of its wake. Each ends it; only the first lets the other wakes on a proof go. A canary not
    // issued yet (held in the queue) is left alone.
    void CheckCanary(DateTimeOffset now)
    {
        if (canary.HasNoValue || canary.Value.IssuedAt.HasNoValue) return;
        var (taskId, sessionId, issued) = canary.Value;
        var at = issued.Value;
        var task = Current(taskId);
        // Every session of the task, the fork the resume may have started among them (see the field).
        var answered = task.Map(t => t.Sessions.Any(session =>
                UsageLimitSigns.AnsweredSince(TranscriptOf(session).Map(ReadTail).GetValueOrDefault(Array.Empty<string>()), at)))
            .GetValueOrDefault(false);
        var refused = task.Bind(LatestSession).Bind(LastTurnError)
            .Where(error => error.ResetsAt.HasValue).Bind(error => error.At).Map(errorAt => errorAt > at).GetValueOrDefault(false);
        if (answered)
        {
            trace?.Invoke($"claude sessions: the canary on task {taskId} was answered after its wake, the usage limit is gone; other wakes on the proof may go");
            canaryProved = now;
            canary = Maybe<(Guid, string, Maybe<DateTimeOffset>)>.None;
        }
        else if (refused)
        {
            trace?.Invoke($"claude sessions: the canary on task {taskId} hit the usage limit again, the proof was wrong");
            canary = Maybe<(Guid, string, Maybe<DateTimeOffset>)>.None;
        }
        else if (now - at >= SessionKeeper.LoopWindow)
        {
            trace?.Invoke($"claude sessions: the canary on task {taskId} ({sessionId}) showed no answer within {SessionKeeper.LoopWindow.TotalMinutes:0} minutes, another may go");
            canary = Maybe<(Guid, string, Maybe<DateTimeOffset>)>.None;
        }
    }

    // The canary left the queue without being issued (dropped, or the queue emptied): it is no canary, and the next wake
    // on a proof may be one.
    void ForgetCanaryIfQueuedOnly(IEnumerable<string> sessionIds)
    {
        var ids = sessionIds.ToHashSet();
        if (canary.Map(c => c.IssuedAt.HasNoValue && ids.Contains(c.SessionId)).GetValueOrDefault(false))
            canary = Maybe<(Guid, string, Maybe<DateTimeOffset>)>.None;
    }

    // A hold-back, traced once per change (see `holdsTraced`).
    void Hold(string key, string line)
    {
        if (!holdsTraced.Contains(key) && !holdsNow.Contains(key)) trace?.Invoke(line);
        holdsNow = holdsNow.Add(key);
    }

    /// <summary>
    /// Whether the session is stopped on a usage limit whose reset, plus SessionKeeper.LimitMargin, is still ahead (A4 and
    /// A5 of the limit-resume fix). A wake Deskbar authors for such a session goes to its inbox, and its task is not stalled.
    /// </summary>
    /// A session stopped on a dead Claude login is held the same way until the probe sees the login work (HeldByLogin,
    /// task f106a9d2).
    public bool HeldByLimit(TaskSession session) =>
        LimitedUntil(session).Map(resetsAt => scheduler.Now < SessionKeeper.WakeAfterLimit(resetsAt)).GetValueOrDefault(false)
        || HeldByLogin(session);

    // The latest sessions of open Claude tasks that are held by the usage limit (A4).
    IReadOnlySet<string> LimitHeldSessions() =>
        tasks.Board.Tasks
            .Where(task => task.IsClaudes && task.IsOpen)
            .Select(LatestSession)
            .Where(session => session.HasValue && HeldByLimit(session.Value))
            .Select(session => session.Value.Id)
            .ToHashSet();

    // THE STALLED ASK WAITS FOR THE KEEPER'S WAKE (task a7604100, 2026-11-29). LimitHeldSessions holds a task only while
    // its limit's reset is still AHEAD. When the reset passes while Deskbar is not running (the PC was off over the 04:10
    // reset and came on at 10:00), the first poll finds every limit-stopped session past its reset but not yet woken: the
    // keeper has not queued it yet (a fresh watch waits SessionKeeper.Settle), and its task has been quiet for nine hours.
    // The stalled ask then went out at once (05:59:04 UTC, measured in the transcripts of three sessions) and woke those
    // sessions itself: before the keeper, outside the cap and its order (holdAsks only stops asks AT the cap, and nothing
    // was running yet), and with "what are you waiting on?" instead of the message saying the limit is over.
    //
    // So a session is also held while the keeper still owes it a wake:
    //   * its last turn still ends on a usage limit (LimitError), the automatic resume is on, and the keeper will act on
    //     it, which is exactly two layouts (SessionKeeper.Plan): the latest session is listed as a BACKGROUND session (the
    //     keeper stops and restarts it), or none of the task's sessions is listed at all (the keeper resumes it). An
    //     interactive latest session (a VS Code panel, a terminal) is the user's window, which the keeper never restarts;
    //     and a task with an OLDER session still listed while the latest is not gets no step from the keeper at all (its
    //     resume path skips any task with a listed session). Holding either would keep its task from ever being asked or
    //     handed back to the user (review of this branch), so both are left to the stalled ask as before;
    //   * or its resume is waiting in the queue, being issued, or was answered within SessionKeeper.Grace.
    // A held task's quiet clock is held at now (StalledTasks.Step), so the woken session gets a full StalledTasks.After
    // from its resume before anyone asks it anything.
    // turnOnly (task 5c939199): only the sessions whose resume the KEEPER itself will make in turn, for the take-back of a
    // went-quiet task (StalledTasks.Step's turnHeld): the keeper's own queue and the resume it has in flight, and the
    // limit case it acts on once the reset is behind it. Not a click's wake (wakingNow, and the answered grace it leaves:
    // Open Claude, Compact), which is Petre opening the session, not its turn; and not KeeperStillSettling, a window in
    // which a session may come back by itself and which the keeper may never step at all (a /clear'd latest session, a
    // session another task claims first). Those still hold the ask and the hand-back as before, they only do not take a
    // task away from Petre (review of the branch).
    IReadOnlySet<string> KeeperOwedSessions(IReadOnlyList<ClaudeAgent> listed, bool turnOnly = false)
    {
        var resuming = manager.State.ClaudeResumeInEffect;
        var listedIds = listed.Select(agent => agent.SessionId).ToHashSet();
        var background = listed.Where(agent => agent.Background).Select(agent => agent.SessionId).ToHashSet();
        // Whether the keeper will wake this task's latest session once the limit is behind it (see above).
        bool KeeperWillWake(TaskItem task, TaskSession latest) =>
            background.Contains(latest.Id) || !task.Sessions.Any(session => listedIds.Contains(session.Id));
        // THE SAME RACE WITHOUT A LIMIT (task baf83d68, 2026-11-30). Every claude process was killed at 23:15 the night
        // before, and Deskbar was off from 02:29 to 09:54. At 09:54:51, seventeen seconds into the new run, the stalled
        // rule found cfdf98dd, aa019e57 and 966be91e quiet for seven hours, their sessions not listed and already marked
        // ended by the run before (so the first poll brought no news to restart their quiet clocks), and since the pace
        // held the slots it handed all three straight back to Petre ("not sent, no free slot, so the task goes to you"),
        // under "Went quiet". Their last turns ended on the kill, not on a limit, so the rule above did not cover them, and
        // the keeper had not queued their resumes yet because a fresh watch gives every missing session
        // SessionKeeper.Settle first (Ruling 18). Two minutes later it did queue them (34 queued resumes), but the tasks
        // already sat with Petre. So a task NONE of whose sessions is listed, the one layout in which the keeper resumes a
        // session without a limit (SessionKeeper.Plan skips any task with a listed session), is also owed while its latest
        // session is inside Settle: since watching began for one never listed (AbsentSince answers watchingSince), since
        // it went missing for one that left the list. Once Settle is over the keeper has queued it (Queued above), issued
        // it (AnsweredWithinGrace), or given it up, and the stalled rule decides as before. (Not a listed row with no pid:
        // the keeper restarts such a session only on a limit, so holding it would only delay the ask; review of the branch.)
        bool KeeperStillSettling(TaskItem task, TaskSession latest) =>
            !task.Sessions.Any(session => listedIds.Contains(session.Id))
            && scheduler.Now - AbsentSince(latest.Id) < SessionKeeper.Settle;
        return tasks.Board.Tasks
            .Where(task => task.IsClaudes && task.IsOpen)
            .Select(task => (Task: task, Latest: LatestSession(task)))
            .Where(pair => pair.Latest.HasValue)
            .Where(pair => (turnOnly ? KeeperQueued(pair.Latest.Value.Id) : Queued(pair.Latest.Value.Id) || AnsweredWithinGrace(pair.Latest.Value.Id))
                || (resuming && KeeperWillWake(pair.Task, pair.Latest.Value) && KeeperError(pair.Latest.Value).HasValue)
                || (!turnOnly && resuming && KeeperStillSettling(pair.Task, pair.Latest.Value)))
            .Select(pair => pair.Latest.Value.Id)
            .ToHashSet();
    }

    Maybe<TaskSession> SessionById(string sessionId) =>
        tasks.Board.Tasks.SelectMany(t => t.Sessions).TryFirst(s => s.Id == sessionId);

    // A transcript's tail, or nothing when it cannot be read.
    static IReadOnlyList<string> ReadTail(string path)
    {
        try
        {
            return Tail(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // The conversation the last list showed in a job, or the short id itself, which is then its start: after a /clear the
    // two differ, and everything here is kept by the conversation's id (Deskbar task 5d29f42c).
    string ConversationIn(string shortId) =>
        lastLive.TryFirst(agent => agent.ShortId.Map(id => id == shortId).GetValueOrDefault(false)).Map(agent => agent.SessionId).GetValueOrDefault(shortId);

    bool BeingWoken(string shortId) =>
        queue.Select(r => r.Session.Id).Concat(inFlight.ToList()).Concat(wakingNow).Concat(answered.Keys)
            .Any(id => id.StartsWith(ConversationIn(shortId), StringComparison.OrdinalIgnoreCase) && (Queued(id) || AnsweredWithinGrace(id)));

    bool WindowOpenOn(Guid taskId) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId).Map(windowOpen).GetValueOrDefault(false);

    bool WindowInFrontOn(Guid taskId) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId).Map(windowInFront).GetValueOrDefault(false);

    // TASK 2eeb5589: the window a limit restart closed (see the field `reopen`), opened again on the woken session once
    // the list shows it and the old window has gone. A task closed meanwhile, or a session the list shows interactive (a
    // person took it into a VS Code panel), gets no window; an entry past ReopenWithin is dropped with a trace line.
    void Reopen(IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset now)
    {
        var expired = reopen.Where(pair => now - pair.Value.At > ReopenWithin).Select(pair => pair.Key).ToList();
        // The trace names which of the two waits ran out: the woken session never listed, or listed with the old window
        // still open (it lingered, or something attached to the session again).
        expired.ForEach(id => trace?.Invoke(listed.Any(agent => agent.SessionId == id)
            ? $"claude sessions: window on {id} not reopened, a window on its task was still open after {ReopenWithin}"
            : $"claude sessions: window on {id} not reopened, the session was not listed within {ReopenWithin}"));
        reopen = reopen.RemoveRange(expired);
        reopen
            .Select(pair => (SessionId: pair.Key, Task: tasks.Board.Tasks.TryFirst(t => t.Id == pair.Value.TaskId && t.IsOpen),
                // Running again, not merely listed (task 7e59e27c): the poll right after a stop can still show the old row
                // with no process, and a window attached to that row wakes the session itself beside the wake under way.
                Agent: listed.TryFirst(agent => agent.SessionId == pair.Key && agent.HasProcess)))
            .Where(item => item.Agent.HasValue && (item.Task.HasNoValue || !windowOpen(item.Task.Value)))
            .ToList()
            .ForEach(item =>
            {
                reopen = reopen.Remove(item.SessionId);
                if (item.Task.HasValue && item.Agent.Value.Background) reopenWindow(item.Task.Value, item.Agent.Value);
            });
    }

    // SHOWN AS STOPPED (task daeaa26c). A session whose turn died on the usage limit is still listed, idle, and its hooks
    // never said it ended, so the board went on showing it live with its last status line ("PR 574 open, CI running")
    // for the eight hours until the limit reset. Once per stop, the open task's thread gets a line saying it stopped and
    // when the limit resets, and its status line, which the bar shows, says the same until the session writes its own
    // again after it wakes. A status line already saying exactly that is the same stop said before a Deskbar restart,
    // so nothing is repeated.
    //
    // The line is Deskbar's, so Deskbar takes it back (review, item 4): once the session is no longer stopped on the
    // limit (it was woken, or Petre typed in it) or the reset has passed, a status line still saying exactly this is
    // cleared, and the session writes its own again.
    void NoteLimits(IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset now, bool resuming)
    {
        ClearLimitLines(now);
        tasks.Board.Tasks
            .Where(task => task.IsClaudes && task.Status is TaskStatus.Backlog or TaskStatus.InProgress or TaskStatus.WaitingOnYou)
            .Where(task => !SessionKeeper.GivenUp(task))
            .Select(task => (Task: task, Session: LatestSession(task)))
            .Where(pair => pair.Session is { HasValue: true, Value.Replaced: false, Value.EndedByUser: false, Value.Moved: false })
            .Select(pair => (pair.Task, Session: pair.Session.Value, ResetsAt: LimitedUntil(pair.Session.Value)))
            .Where(item => item.ResetsAt.HasValue && now < SessionKeeper.WakeAfterLimit(item.ResetsAt.Value))
            .Where(item => !limitNoted.Contains((item.Session.Id, item.ResetsAt.Value)))
            .ToList()
            .ForEach(item =>
            {
                limitNoted = limitNoted.Add((item.Session.Id, item.ResetsAt.Value));
                var when = Clock(item.ResetsAt.Value);
                var status = LimitLine + when;
                if (item.Task.StatusLine == status) return;
                // An interactive session (a VS Code panel, a terminal) cannot be restarted from outside (SessionKeeper's
                // header), so its line says what Petre can do instead of promising a wake. A background one with a
                // Deskbar window open on it is restarted like any other (task 2eeb5589), and its window opened again.
                var interactive = listed.Any(agent => agent.SessionId == item.Session.Id && !agent.Background);
                Say(item.Task.Id,
                    interactive ? $"Stopped on the usage limit, which resets at {when}. It runs in a window Deskbar cannot restart, so type in it once the limit has reset."
                    : resuming && windowOpen(item.Task) ? $"Stopped on the usage limit. Deskbar resumes it once the limit resets at {when}, or sooner if it is lifted, and opens its window again."
                    : resuming ? $"Stopped on the usage limit. Deskbar resumes it once the limit resets at {when}, or sooner if it is lifted."
                    : $"Stopped on the usage limit, which resets at {when}.");
                tasks.SetStatusLine(item.Task.Id, status)
                    .TapError(e => trace?.Invoke($"claude sessions: no status line on {item.Task.Id}: {e}"));
            });
    }

    // THE WRAP_UP STOPS (task e948b383, SessionKeeper.NoteStopWakes): a session that finished its turn after Claude Code
    // warned it about the limit has a live comment waiter, so it is woken with a message on the watch's quiet road, once
    // per stop, and the thread says so in one line.
    //
    // A SELF-HELD SESSION (UsageLimitSigns.HeldAfterLift) rides the same road, with its own words. It needs no scan (its
    // own replies are the proof), so it is woken even while the wrap_up stops wait for the first scan to land. Not one the
    // keeper resumed within the loop window: a session woken with LimitContinueMessage that then finishes its turn has a
    // reply after its error too, and was told already.
    void WakeNoteStops(IReadOnlyCollection<ClaudeAgent> keeperView, DateTimeOffset now, bool resuming)
    {
        if (!resuming) return;
        var due = SessionKeeper.NoteStopWakes(tasks.Board, keeperView,
                limitScanLanded ? StoppedOnLimitNote : _ => Maybe<DateTimeOffset>.None,
                limitSigns with { Lifted = LimitLifted }, now,
                session => HeldAfterLift(session, now))
            .Where(wake => !noteStopWoken.Contains((wake.SessionId, wake.StoppedAt)))
            .Where(wake => !wake.Held || ledger.Within(wake.SessionId, now, SessionKeeper.LoopWindow) == 0)
            .ToList();
        // C3: only as many as there are free slots under the cap; the rest are NOT marked woken, so a later poll sends
        // them. Take stops pulling once it has enough, so the canary rule below (A3: a wake due only on a proof goes as the
        // canary, or once the canary was answered) is asked only of wakes that will be sent, and never names a canary that
        // the cap then holds back.
        var free = FreeSlots();
        // A priority task's wake (Deskbar task 861bbb5a, PriorityRuns) takes no slot: the priority wakes the canary rule lets
        // go are taken first, every one of them, and only then do the others share the free slots, lazily as before, so the
        // rule is still asked only of wakes that go and a priority wake it turns away frees no slot for another (review).
        var priorityTasks = due.Where(wake => PriorityRuns(wake.TaskId)).Select(wake => wake.TaskId).ToHashSet();
        var priorityWakes = due
            .Where(wake => priorityTasks.Contains(wake.TaskId))
            .Where(wake => !wake.OnProof || SessionById(wake.SessionId).Map(session => MayWakeOnProof(session, wake.TaskId, sentNow: true)).GetValueOrDefault(false))
            .ToList();
        var sent = priorityWakes.Concat(due
                .Where(wake => !priorityTasks.Contains(wake.TaskId))
                .Where(wake => !wake.OnProof || SessionById(wake.SessionId).Map(session => MayWakeOnProof(session, wake.TaskId, sentNow: true)).GetValueOrDefault(false))
                .Take(free)
                .ToList())
            .ToList();
        // The wakes the cap holds back are work held for their sessions, which keep-warm may keep warm (task c7626c04).
        wakesHeld = due.Select(wake => wake.SessionId).Except(sent.Select(wake => wake.SessionId)).ToImmutableHashSet();
        if (sent.Count - priorityWakes.Count == free && due.Count > sent.Count)
            Hold("cap:notes", $"claude sessions: {due.Count - sent.Count} sessions stopped on the usage limit wait for a free slot to be told to carry on, {Running()} task sessions are running, the cap is {Cap}");
        sent
            .ForEach(wake =>
            {
                noteStopWoken = noteStopWoken.Add((wake.SessionId, wake.StoppedAt));
                // Counted as running for the cap until the list shows it working (ClaudeRunning).
                Woke(wake.SessionId);
                trace?.Invoke(wake.Held
                    ? $"claude sessions: {wake.SessionId} holds itself on the usage limit of {wake.StoppedAt:O} although its requests go through, told to carry on"
                    : $"claude sessions: {wake.SessionId} stopped on the usage limit's wrap_up note at {wake.StoppedAt:O}, told to carry on");
                Say(wake.TaskId, wake.Held
                    ? "It was waiting for the usage limit to reset, but its own requests have gone through since, so it was told to carry on."
                    : "The usage limit it stopped on is over, so it was told to carry on.");
                // Recorded as limit-resume when it is delivered (CommentWaker, WakeLedger), the road this nudge rides.
                // Its slot was counted just above (Woke), so the waker does not hold it for another (SlotTaken).
                tasks.SendWatchNudge(new WatchNudge(wake.TaskId, wake.Held ? HeldNudge : NoteStopNudge) { Reason = WakeReason.LimitResume, SlotTaken = true });
            });
    }

    /// <summary>What a session holding itself on a limit its own replies prove gone is told (SessionKeeper.HeldNudge).</summary>
    public const string HeldNudge = SessionKeeper.HeldNudge;

    /// <summary>What a session that stopped on a wrap_up note is told once the limit is over (task e948b383).</summary>
    public const string NoteStopNudge =
        "The usage limit you stopped on is over. Carry on with your task from where you stopped.";

    // A wake for a limit whose reset is still ahead was made on a proof the limit is gone: remembered, so the same limit
    // hit again after it refutes the proof (RefuteLiftWakes).
    void NoteLiftWake(KeeperStep.Resume resume)
    {
        if (!resume.AfterLimit) return;
        var now = scheduler.Now;
        LimitError(resume.Session)
            .Where(error => error.ResetsAt.Map(resetsAt => now < SessionKeeper.WakeAfterLimit(resetsAt)).GetValueOrDefault(false))
            .Tap(error => liftWakes = liftWakes.SetItem(resume.Session.Id, (error.ResetsAt.Value, now)));
    }

    // Before each poll's plan: a session woken on a proof whose transcript ends on a NEWER error naming the same reset
    // refutes the proof for that reset. A session no longer stopped on that limit is forgotten.
    void RefuteLiftWakes()
    {
        var checkedWakes = liftWakes
            .Select(pair => (pair.Key, pair.Value, Error: tasks.Board.Tasks.SelectMany(t => t.Sessions).FirstOrDefault(s => s.Id == pair.Key) is { } session
                ? LastTurnError(session) : Maybe<TurnError>.None))
            .ToList();
        checkedWakes
            .Where(w => w.Error.HasValue && w.Error.Value.ResetsAt == w.Value.ResetsAt && w.Error.Value.At.Map(at => at > w.Value.At).GetValueOrDefault(false))
            .ToList()
            .ForEach(w =>
            {
                if (!refutedResets.Contains(w.Value.ResetsAt))
                    trace?.Invoke($"claude sessions: {w.Key} hit the usage limit again after a wake on a proof; proofs no longer lift the limit resetting {w.Value.ResetsAt:O}");
                refutedResets = refutedResets.Add(w.Value.ResetsAt);
            });
        // Kept while the session still ends on an error with that reset (refuted or not yet answered); dropped otherwise.
        liftWakes = checkedWakes
            .Where(w => w.Error.HasValue && w.Error.Value.ResetsAt == w.Value.ResetsAt && !refutedResets.Contains(w.Value.ResetsAt)
                || (w.Error.HasNoValue && scheduler.Now - w.Value.At < SessionKeeper.LoopWindow))
            .ToImmutableDictionary(w => w.Key, w => w.Value);
        refutedResets = refutedResets.Where(resetsAt => scheduler.Now < SessionKeeper.WakeAfterLimit(resetsAt)).ToImmutableHashSet();
    }

    // Starts a read of the transcripts' usage-limit signs when one is due: some open task's latest session is stopped on
    // the limit (an error whose reset is still ahead, or a wrap_up note), none is running, and the last was
    // LimitScanEvery ago. With no such session the signs are dropped, so an old proof never wakes a later stop.
    void ScanLimitSignsIfDue(DateTimeOffset now, bool resuming)
    {
        var since = resuming ? EarliestLimitStop(now) : Maybe<DateTimeOffset>.None;
        if (since.HasNoValue)
        {
            limitSigns = LimitSigns.None;
            probeLifted = Maybe<DateTimeOffset>.None;
            limitScanLanded = false;
            return;
        }
        if (limitScanRunning || now - lastLimitScan < LimitScanEvery) return;
        limitScanRunning = true;
        lastLimitScan = now;
        var from = since.Value;
        OffThread(() => Task.FromResult(ReadLimitSigns(from, now)))
            .Subscribe(
                signs =>
                {
                    limitScanRunning = false;
                    if (signs.Lifted != limitSigns.Lifted) trace?.Invoke($"claude sessions: the API answered outside the usage limit at {signs.Lifted.Map(at => at.ToString("O")).GetValueOrDefault("(never)")}");
                    limitSigns = signs;
                    limitScanLanded = true;
                },
                error =>
                {
                    limitScanRunning = false;
                    trace?.Invoke($"claude sessions: usage limit signs not read: {error.Message}");
                });
    }

    /// <summary>
    /// How often the transcripts are read for what each task cost (task b0fd7957). Five minutes, not one: a recorded cost
    /// saves tasks.json and redraws everything that watches the board, and while sessions work a cost moves every scan.
    /// </summary>
    public static readonly TimeSpan CostScanEvery = TimeSpan.FromMinutes(5);

    // Counts what each due task's sessions spent (see the fields above). The board is taken here, on the UI thread; the
    // transcript lookups and reads run off it, since the first scan after a start reads every due transcript whole (tens
    // of megabytes for a long session) and looks for the transcripts of old closed tasks across every project folder.
    void ScanCostsIfDue(DateTimeOffset now)
    {
        if (costScanRunning || now - lastCostScan < CostScanEvery) return;
        var board = tasks.Board.Tasks;
        var due = board.Where(t => TaskCosts.Due(t, now) && (t.IsOpen || !costless.Contains(t.Id))).ToArray();
        if (due.Length == 0) return;
        costScanRunning = true;
        lastCostScan = now;
        OffThread(() => Task.FromResult(CostsOf(board, due, now, TimeZoneInfo.Local)))
            .Subscribe(
                found =>
                {
                    costScanRunning = false;
                    costless.UnionWith(found.Costless);
                    tasks.RecordCosts(found.Costs);
                },
                error =>
                {
                    costScanRunning = false;
                    trace?.Invoke($"claude sessions: task costs not read: {error.Message}");
                });
    }

    // Off the UI thread: the due tasks' costs from their sessions' transcripts (TaskCosts.CostsOf, which gives each call
    // to one session and one task). A closed task that got nothing comes back in Costless. Afterwards the reader keeps
    // only the files of tasks the next scan reads again.
    (IReadOnlyList<(Guid Id, TaskCost Cost)> Costs, IReadOnlyList<Guid> Costless) CostsOf(
        IReadOnlyList<TaskItem> board, IReadOnlyList<TaskItem> due, DateTimeOffset now, TimeZoneInfo zone)
    {
        // TranscriptToRead: a hosted session's calls count for its task from the mirrored copy (remote sessions step 6).
        var transcripts = due.SelectMany(t => t.Sessions).DistinctBy(s => s.Id).ToDictionary(s => s.Id, TranscriptToRead);
        IReadOnlyList<UsageCall> CallsOf(string sessionId) =>
            transcripts.TryGetValue(sessionId, out var path) && path.HasValue ? usage.CallsOf(path.Value) : [];
        var costs = TaskCosts.CostsOf(board, due, CallsOf, zone);
        usage.Retain(due.Where(t => t.IsOpen || t.UpdatedAt > now - TaskCosts.SettleAfterClose)
            .SelectMany(t => t.Sessions).Select(s => transcripts.GetValueOrDefault(s.Id))
            .Where(path => path.HasValue).Select(path => path.Value).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var costed = costs.Select(c => c.Id).ToHashSet();
        return (costs, due.Where(t => !t.IsOpen && !costed.Contains(t.Id)).Select(t => t.Id).ToArray());
    }

    // THE USAGE METER (step 1 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md; UsageMeter, UsageLimitProbe).
    // Every poll asks UsageMeter.Due whether to read, and when it says so the probe is sent: one tiny Haiku request that
    // both proves a limit gone (its answer, as before) and reads the account's meter (its rate_limit_event line). The
    // reading is merged with the last and kept in state.json (WorkspaceManager.RecordUsage), where the bar's usage line
    // and `deskbar.cmd usage` read it. Nothing is decided on it yet: the cap is unchanged until the design's step 3.
    //
    // What the schedule is told: whether a session stopped on the limit waits for a proof (the probe's old and only job:
    // some waiting stop not yet covered by a proof, second review finding B, leaving out stops whose reset proofs no longer
    // lift, finding A); whether any Claude session runs, the manager included and the probe itself left out; and whether
    // a start or resume waits for a slot. It runs in the temp folder, where no project's settings apply (it reads none
    // anyway, see UsageLimitProbe), and off the UI thread like every other claude call.
    void ReadUsageIfDue(DateTimeOffset now, bool resuming)
    {
        if (probeRunning) return;
        var limitWait = resuming && LimitStops(now).Any(stop => !stop.Refuted && !LimitLifted.Map(at => at > stop.At).GetValueOrDefault(false));
        var runs = ClaudeRunning.Count(lastLive.ToList(), wokenAt, now, tasks.TurnsStarted, tasks.TurnsEnded) > 0;
        // Deskbar's own messages held for a slot (CommentWaker, usage pacing step 3) wait too, and so do sessions stopped for
        // the usage limits (StoppedForLimitsWait, task baf83d68): with every session stopped and nothing running, nothing
        // else would read, and an account switch or a reset by hand would go unseen until the old window's reset.
        // Sessions stopped on a dead login wait too (task f106a9d2): the probe's next good answer is what wakes them.
        // So does a dead login with no stop on the board (review of the branch: the manager hit it, or the stopped tasks
        // closed), or nothing would notice the login working again and the bar's red line would stay.
        var waits = !queue.IsEmpty || !pendingStarts.IsEmpty || HeldDeliveries() > 0 || StoppedForLimitsWait() || LoginStops().Count > 0 || LoginDead;
        // A reading owed for an account switch (ClaudeSessions.Account.cs) goes ahead of the schedule, running or not.
        var reason = owedReading.Or(() => UsageMeter.Due(new UsageSchedule(now, lastProbe, manager.State.Usage, runs, waits, limitWait)));
        if (reason.HasNoValue) return;
        probeRunning = true;
        lastProbe = now;
        owedReading = Maybe<string>.None;
        // The account this probe reads (task c8971750): an answer after a switch is the old account's, or straddles it.
        var generation = accountGeneration;
        // The probe runs under an id chosen here (UsageLimitProbe, "ITS OWN SESSION ID"), remembered for ProbeKept so the
        // list leaves it out while it runs and for a while after, in case the daemon goes on listing it.
        var sessionId = Guid.NewGuid().ToString();
        probeIds = probeIds.Where(pair => now - pair.Value < ProbeKept).ToImmutableDictionary().SetItem(sessionId, now);
        OffThread(() => cli.Run(UsageLimitProbe.Arguments(sessionId), Path.GetTempPath(), UsageLimitProbe.Timeout))
            .Subscribe(
                output =>
                {
                    probeRunning = false;
                    // Sent before the Claude account changed (task c8971750): nothing of its answer is the new account's,
                    // neither the reading nor a lift nor the login's state, so it is dropped and the reading the switch
                    // owes goes now instead of at the next poll.
                    if (generation != accountGeneration)
                    {
                        trace?.Invoke("claude sessions: a usage probe sent before the Claude account changed was dropped");
                        ReadUsageIfDue(scheduler.Now, manager.State.ClaudeResumeInEffect);
                        return;
                    }
                    var text = output.Match(value => value, error => error);
                    // The lift first, as the probe always did, so nothing the meter does below can lose it. Kept as a proof
                    // only when the probe was sent for a waiting stop (review of the meter): an answer to a reading sent for
                    // any other reason would otherwise sit in probeLifted until the next poll's limit scan cleared it, and
                    // the keeper plans that poll before the scan. Such an answer proves nothing the keeper needs: a stop
                    // after it is later than the proof, and a stop before it would have made limitWait true.
                    var answered = UsageLimitProbe.Answered(output);
                    if (limitWait)
                    {
                        trace?.Invoke(answered
                            ? $"claude sessions: the usage limit probe was answered, the limit is gone (sent {now:O})"
                            : $"claude sessions: the usage limit probe was not answered: {Clip(text)}".ReplaceLineEndings(" "));
                        if (answered) probeLifted = now;
                    }
                    // Should the CLI ever run it under another id than the one asked for, the id its output names is left
                    // out of the list too.
                    UsageMeter.SessionId(text).Where(id => id != sessionId).Tap(id => probeIds = probeIds.SetItem(id, now));
                    // The reading. Guarded: the refused event's shape is not measured yet, and a throw here would be an
                    // unhandled exception on the dispatcher.
                    try
                    {
                        NoteUsage(UsageMeter.Parse(text, scheduler.Now), text, reason.Value, output.IsFailure);
                    }
                    catch (Exception ex)
                    {
                        trace?.Invoke($"claude sessions: usage reading threw {ex.GetType().Name}: {ex.Message}; output: {Clip(text)}".ReplaceLineEndings(" "));
                        LastUsageAttempt = UsageAttempt.Failure(scheduler.Now, reason.Value, $"reading the output threw {ex.GetType().Name}: {ex.Message}");
                    }
                    // What the answer says about the Claude login (task f106a9d2): dead on "authentication_failed", working
                    // when it read the meter or reached the API.
                    // Stamped with `now`, when the probe was SENT, as probeLifted is (review of the branch): a login that
                    // dies while the probe runs would otherwise be "working" after the sessions that failed on it.
                    NoteLogin(now, text, answered || LastUsageAttempt?.Outcome == UsageAttemptOutcome.Read);
                },
                error =>
                {
                    probeRunning = false;
                    trace?.Invoke($"claude sessions: the usage limit probe failed: {error.Message}");
                    LastUsageAttempt = UsageAttempt.Failure(scheduler.Now, reason.Value, error.Message);
                    // A switch while it ran still owes its reading (task c8971750): sent now rather than at the next poll.
                    if (generation != accountGeneration) ReadUsageIfDue(scheduler.Now, manager.State.ClaudeResumeInEffect);
                });
    }

    // A reading landed (or did not): kept in state.json, and one trace line either way. The event line itself is traced
    // whenever a window does not allow requests, or the output had an event but no window could be read from it: that is
    // the refused shape the design's step 1 has to measure (UsageMeter's header), so it goes on record whole.
    // `failed`: the CLI call itself failed (ClaudeCli.Run's Failure: Claude Code not found, a timeout, a non-zero exit),
    // which UsageAttempt tells apart from an answer that only lacked the event (review of Deskbar-reports #31's fix).
    void NoteUsage(Maybe<UsageReading> reading, string output, string reason, bool failed)
    {
        var now = scheduler.Now;
        // Kept first, so the bar, `usage` and the dump can say what came of it even should a step below throw.
        LastUsageAttempt = UsageAttempt.Of(now, reason, output, reading.HasValue, failed);
        reading.Match(
            read =>
            {
                var kept = UsageMeter.Merge(manager.State.Usage, read);
                // The usage log (task 3206e543): a reading that moved a whole percent, reset a window or changed whether
                // the limit holds. Not every minute's same figure.
                if (UsageEvents.ReadingMoved(manager.State.Usage, kept))
                    Log(UsageEventKind.Reading, Maybe<Guid>.None, UsageEvents.Reading(kept, Estimate?.Percent, TimeZoneInfo.Local));
                // The dead reckoning's readings (ClaudeSessions.Reckoning.cs) take the fresh five-hour window only. Noted
                // before the reading is stored, so the reckoning's memory goes into state.json in the same write.
                NoteReckoningReading(read.FiveHour);
                manager.RecordUsage(kept, read.FiveHour is null ? null : ReckoningMemory());
                trace?.Invoke($"claude sessions: usage read ({reason}): {UsageMeter.TraceText(kept, now, TimeZoneInfo.Local)}");
            },
            () => trace?.Invoke($"claude sessions: usage not read ({reason}): {(UsageMeter.EventLine(output).HasValue ? "the event named no window" : $"no rate_limit_event in: {Clip(output)}")}".ReplaceLineEndings(" ")));
        var refused = reading.Map(read => read.FiveHour is { Allows: false } || read.SevenDay is { Allows: false }).GetValueOrDefault(true);
        if (refused) UsageMeter.EventLine(output).Tap(line => trace?.Invoke($"claude sessions: usage event as printed: {line}"));
    }

    // The probe's output for the trace, cut to its last ClipTo characters: with --verbose its init line alone runs to
    // a couple of thousand (its tools, agents and plugins), and what matters is at the end.
    static string Clip(string text) => text.Length <= ClipTo ? text : "..." + text[^ClipTo..];
    const int ClipTo = 2000;

    // How long a probe's session id stays left out of the list after it was sent: the probe takes a few seconds, its
    // timeout is a minute, and this leaves room for the daemon to go on listing it a little after it ended.
    static readonly TimeSpan ProbeKept = TimeSpan.FromMinutes(10);

    // The list without the usage probe's own session (UsageLimitProbe's header): `claude agents` lists a running probe as a
    // busy interactive session, which would otherwise hold a slot of the cap (ClaudeRunning), count as a running session
    // for the meter's own schedule, and be offered to the keeper and the stalled tasks as a stranger.
    IReadOnlyList<ClaudeAgent> WithoutProbes(IReadOnlyList<ClaudeAgent> listed) =>
        probeIds.IsEmpty ? listed : listed.Where(agent => !probeIds.ContainsKey(agent.SessionId)).ToList();

    // The earliest moment an open task's latest session stopped on the usage limit and is still waiting: its limit error
    // (reset still ahead) or its wrap_up note. None when no session is stopped on the limit.
    //
    // Only stops something would act on count (review finding 4), or a stop nobody wakes would keep the scan and the probe
    // going for days: an error stop on a task the keeper may wake (open, not given up, not a recurring task between runs),
    // and a wrap_up stop NoteStopWakes may wake (not waiting on Petre, not woken already this run). Never older than
    // LimitLookBack, which bounds how far back the scan reads files.
    Maybe<DateTimeOffset> EarliestLimitStop(DateTimeOffset now) =>
        LimitStops(now)
            .Select(stop => stop.At < now - LimitLookBack ? now - LimitLookBack : stop.At)
            .OrderBy(at => at)
            .TryFirst();

    // Every waiting limit stop EarliestLimitStop considers, with whether its reset is one proofs no longer lift.
    IReadOnlyList<(DateTimeOffset At, bool Refuted)> LimitStops(DateTimeOffset now) =>
        tasks.Board.Tasks
            .Where(task => task.IsClaudes && task.IsOpen && task.Status is TaskStatus.Backlog or TaskStatus.InProgress or TaskStatus.WaitingOnYou)
            .Where(task => !SessionKeeper.LeftAlone(task) && !SessionKeeper.GivenUp(task))
            .Select(task => (Task: task, Session: LatestSession(task)))
            .Where(pair => pair.Session is { HasValue: true, Value.Replaced: false, Value.EndedByUser: false, Value.Moved: false })
            .Select(pair => LimitError(pair.Session.Value)
                .Where(error => error.ResetsAt.Map(resetsAt => now < SessionKeeper.WakeAfterLimit(resetsAt)).GetValueOrDefault(false))
                .Bind(error => error.At.Map(at => (At: at, Refuted: error.IgnoreLift)))
                .Or(() => pair.Task.Status == TaskStatus.WaitingOnYou
                    ? Maybe<(DateTimeOffset At, bool Refuted)>.None
                    : StoppedOnLimitNote(pair.Session.Value).Where(at => !noteStopWoken.Contains((pair.Session.Value.Id, at))).Map(at => (At: at, Refuted: false))))
            .Where(stop => stop.HasValue)
            .Select(stop => stop.Value)
            .ToList();

    // The furthest back a limit stop is looked at from: a week, the longest limit measured ("seven_day"), and a day more.
    static readonly TimeSpan LimitLookBack = TimeSpan.FromDays(8);

    // Reads the signs of every transcript written since `since` (less a minute, for clocks), each file cached by its
    // length and write time. Runs off the UI thread. Only the top level of each project folder: a subagent's transcript
    // lives in a subfolder and its replies count for nothing here (UsageLimitSigns skips isSidechain).
    LimitSigns ReadLimitSigns(DateTimeOffset since, DateTimeOffset now)
    {
        var after = (since - TimeSpan.FromMinutes(1)).UtcDateTime;
        var files = ProjectFolders()
            .SelectMany(folder =>
            {
                try
                {
                    return new DirectoryInfo(folder).EnumerateFiles("*.jsonl").Where(file => file.LastWriteTimeUtc >= after).ToList();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return [];
                }
            })
            .ToList();
        return LimitSigns.Of(files.Select(SignsOf).Where(signs => signs.HasValue).Select(signs => signs.Value));
    }

    Maybe<TranscriptLimitSigns> SignsOf(FileInfo file)
    {
        try
        {
            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            if (limitSignsByFile.TryGetValue(file.FullName, out var known) && known.Length == length && known.Written == written) return known.Signs;
            var signs = UsageLimitSigns.Read(Tail(file.FullName));
            limitSignsByFile[file.FullName] = (length, written, signs);
            return signs;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<TranscriptLimitSigns>.None;
        }
    }

    // WHETHER THE SESSION HOLDS ITSELF ON A LIMIT THAT IS GONE (UsageLimitSigns.HeldAfterLift), cached like LastTurnError.
    // The cache keeps the error (its moment and reset) and the clock is applied on each ask: only a reset still ahead holds.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, Maybe<LimitErrorSign> Error)> heldStops = new();

    Maybe<DateTimeOffset> HeldAfterLift(TaskSession session, DateTimeOffset now)
    {
        try
        {
            if (TranscriptOf(session).GetValueOrDefault() is not { } path) return Maybe<DateTimeOffset>.None;
            var file = new FileInfo(path);
            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            var error = heldStops.TryGetValue(path, out var known) && known.Length == length && known.Written == written
                ? known.Error
                : UsageLimitSigns.HeldAfterLift(Tail(path));
            heldStops[path] = (length, written, error);
            return error.Where(e => e.ResetsAt > now).Map(e => e.At);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<DateTimeOffset>.None;
        }
    }

    // WHETHER THE SESSION STOPPED ON A WRAP_UP NOTE (UsageLimitSigns.StoppedOnNote), cached like LastTurnError.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, Maybe<DateTimeOffset> At)> noteStops = new();

    Maybe<DateTimeOffset> StoppedOnLimitNote(TaskSession session)
    {
        try
        {
            if (TranscriptOf(session).GetValueOrDefault() is not { } path) return Maybe<DateTimeOffset>.None;
            var file = new FileInfo(path);
            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            if (noteStops.TryGetValue(path, out var known) && known.Length == length && known.Written == written) return known.At;
            var at = UsageLimitSigns.StoppedOnNote(Tail(path));
            noteStops[path] = (length, written, at);
            return at;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<DateTimeOffset>.None;
        }
    }

    // The status line NoteLimits writes, before the time. The tasks panel's Inbox reads it too (TasksBoard.Inbox.cs): it is
    // how a line knows its session is stopped on the usage limit.
    internal const string LimitLine = "Stopped on the usage limit until ";

    // Clears the line NoteLimits wrote once it no longer holds: the open task's latest session is not stopped on a limit
    // any more, or the reset has passed. Only a status line still exactly Deskbar's is touched, never the session's own.
    void ClearLimitLines(DateTimeOffset now) =>
        tasks.Board.Tasks
            .Where(task => task.StatusLine.StartsWith(LimitLine, StringComparison.Ordinal))
            .Where(task => LatestSession(task)
                .Map(session => LimitedUntil(session).Map(resetsAt => now >= SessionKeeper.WakeAfterLimit(resetsAt)).GetValueOrDefault(true))
                .GetValueOrDefault(true))
            .ToList()
            .ForEach(ClearLimitLine);

    void ClearLimitLine(TaskItem task)
    {
        if (!task.StatusLine.StartsWith(LimitLine, StringComparison.Ordinal)) return;
        tasks.SetStatusLine(task.Id, "")
            .TapError(e => trace?.Invoke($"claude sessions: status line not cleared on {task.Id}: {e}"));
    }

    // A reset moment as "Thu 06:00", in this machine's time zone. Always with the day, so the same reset reads the same
    // whatever the time now is: NoteLimits compares the status line with it to tell a stop it has already said (review,
    // item 4: "06:00" before midnight and "Thu 06:00" after it made a restarted Deskbar say it twice).
    static string Clock(DateTimeOffset at) =>
        at.ToLocalTime().ToString("ddd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    TimeSpan ListedFor(string sessionId) =>
        firstSeen.TryGetValue(sessionId, out var seen) ? scheduler.Now - seen : TimeSpan.Zero;

    // A give-up stays until Petre acts on its task (answers, sets a status, closes it). Once its task no longer waits on
    // him with the keeper's question, the session's resumes are forgotten so the keeper judges it afresh; without this,
    // the old resumes inside the loop window would make the next poll give up again at once and undo what he did.
    void ForgetAnswered()
    {
        var answered = givenUp.Where(id => !StillGivenUp(id)).ToList();
        answered.ForEach(id => ledger = ledger.Forget(id));
        givenUp = givenUp.Except(answered);
    }

    bool StillGivenUp(string sessionId) =>
        tasks.Board.Tasks.Any(t => LatestSession(t).Map(s => s.Id == sessionId).GetValueOrDefault(false) && SessionKeeper.GivenUp(t));

    // --- the resume queue -------------------------------------------------------------------------------------------

    // Issues the next resume once SessionKeeper.Spacing has passed since the last one AND that one has answered, so two
    // are never in flight at once.
    void Drain()
    {
        if (draining || queue.IsEmpty) return;
        draining = true;
        var wait = lastIssued + SessionKeeper.Spacing - scheduler.Now;
        drainTimer.Disposable = scheduler.Schedule(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Issue);
    }

    // THE FRESH LIST (final review, item 2). The queue was decided on a poll up to minutes old (five seconds a step, after
    // a reboot twenty steps), and in that time VS Code may have brought the session back by itself, or Petre opened it.
    // Resuming a listed session starts a COPY (Global Constraints), so right before each resume the list is read again,
    // off the UI thread (about 230 ms, measured 2026-11-23, and it writes nothing to ~/.claude.json), and the resume
    // goes only if that list does not show the session. A read that fails is "cannot tell": the resume and the rest of
    // the queue are dropped, as a failed poll drops them; the next good poll queues them again.
    void Issue()
    {
        // THE CAP (C3 and C4 of the limit-resume fix): the next resume goes only while fewer task sessions run than
        // AppState.ClaudeMaxSessions allows. Otherwise it stays queued, in order, and the next poll's Drain tries again, so
        // with a hundred stopped sessions on the board the first poll after a start resumes at most the cap, then one
        // more each time a running session finishes its turn. Traced once per change (Hold).
        // A PRIORITY TASK'S RESUME GOES FIRST, AND PAST THE CAP (Deskbar task 861bbb5a, ClaudeSessions.Priority.cs): the first
        // queued resume whose task PriorityRuns lets go, still wanted and not in a keep-warm round, leaves the queue and goes,
        // slot or not, ahead of the queue's order and the reload spread. Taken out by itself rather than moved to the head,
        // so a priority resume that is no longer wanted never lets the ordinary one behind it past the cap (review).
        var priority = TakePriorityResume();
        if (priority.HasNoValue && FreeSlots() == 0)
        {
            draining = false;
            Hold("cap:resumes", $"claude sessions: {queue.Count()} queued resumes wait, {Running()} task sessions are running, the cap is {Cap}");
            return;
        }
        // A keep-warm round is under way on the next session (task c7626c04): it waits for the next poll, by when the round
        // is over. Issued now, its fresh list would show the session running and drop the resume, or start a copy.
        if (priority.HasNoValue && !queue.IsEmpty && InKeepWarm(queue.Peek().Session.Id))
        {
            draining = false;
            return;
        }
        // Pacing step 4 (ClaudeSessions.Reloads.cs): a cold resume goes only while the reload spread has room for it.
        var next = priority.HasValue ? priority : NextAdmitted();
        if (next.HasNoValue)
        {
            draining = false;
            return;
        }

        var resume = next.Value;
        // Counts as queued while the list is read, so a poll meanwhile cannot queue it a second time.
        inFlight = resume.Session.Id;
        resumeCall.Disposable = OffThread(() => cli.Run(AgentsArguments, null, ReadTimeout))
            .Subscribe(
                read => Rechecked(resume, read.Bind(ClaudeAgents.Parse)),
                error => Dropped(resume, $"the list read threw: {error.Message}", wholeQueue: true));
    }

    void Rechecked(KeeperStep.Resume resume, Result<IReadOnlyList<ClaudeAgent>> fresh)
    {
        if (fresh.IsFailure) Dropped(resume, $"the list could not be read: {fresh.Error}", wholeQueue: true);
        // A restart (StopFirst) expects its session listed; only one that is working again is left alone.
        else if (resume.StopFirst.HasNoValue && fresh.Value.Any(agent => agent.SessionId == resume.Session.Id)) Dropped(resume, "the list shows it again", wholeQueue: false);
        else if (resume.StopFirst.HasValue && fresh.Value.Any(agent => agent.SessionId == resume.Session.Id && agent.Busy)) Dropped(resume, "it is working again", wholeQueue: false);
        else if (!StillWanted(resume)) Dropped(resume, "no longer wanted", wholeQueue: false);
        else Wake(resume);
    }

    // A queued resume that does not go: the queue moves on (or is emptied, when the list cannot be read).
    void Dropped(KeeperStep.Resume resume, string why, bool wholeQueue)
    {
        inFlight = Maybe<string>.None;
        draining = false;
        ForgetCanaryIfQueuedOnly(wholeQueue ? queue.Select(r => r.Session.Id).Append(resume.Session.Id) : [resume.Session.Id]);
        if (wholeQueue) queue = ImmutableQueue<KeeperStep.Resume>.Empty;
        trace?.Invoke($"claude sessions: queued resume of {resume.Session.Id} dropped, {why}");
        Drain();
    }

    void Wake(KeeperStep.Resume resume)
    {
        var session = resume.Session;
        var at = scheduler.Now;
        ledger = ledger.Record(session.Id, at);
        lastIssued = at;
        // Pacing step 4: a cold reload counts in the spread and against the pace from its issue.
        Admit(session.Id, resume.TaskId, at);
        inFlight = session.Id;
        Woke(session.Id);
        // The canary's clock starts at its ISSUE, not at the poll that chose it (A3, the field `canary`).
        if (canary.Map(c => c.SessionId == session.Id).GetValueOrDefault(false))
            canary = Maybe.From<(Guid, string, Maybe<DateTimeOffset>)>((resume.TaskId, session.Id, Maybe.From(at)));
        // Task 2eeb5589: a restart closes the window of Deskbar's on the session, so whether one was open is asked now,
        // on the UI thread before the stop, and a restart that worked opens it again (Reopen).
        var hadWindow = resume.StopFirst.HasValue && WindowOpenOn(resume.TaskId);
        // TWO STEPS, the queue's slot held across both (task c14566d4). The first, off the UI thread: the cut-off check,
        // the stop of a restart and, for a big session gone cold, the compaction (Compact). A compaction can take minutes,
        // and in that time VS Code may bring the session back, Petre may close the task, and the woken-session stamp the
        // cap counts by (Woke, good for SessionKeeper.Grace) runs out; so after one that ran, PrepareDone reads the list
        // again and re-checks the resume before the second step, the resume itself (Resumed).
        // The turns the Stop button ended, read here on `scheduler` where the board is (CutOff).
        var stoppedTurns = StoppedTurns();
        // Taken on `scheduler` for the compaction's verdict off it (task f6fc30fc: a call before an account switch is cold).
        var cacheSince = CacheSince;
        resumeCall.Disposable = OffThread(async () =>
            {
                // Read here, on `background`, for the reason given in Heard. Before the compaction, which appends to the
                // transcript and would hide how the last turn ended.
                var cutOff = CutOff(session, stoppedTurns);
                // Task 5c939199 (review of the branch): the keeper resumes only work that was cut off, and Plan judged that
                // from the transcript's tail. The whole file can say otherwise (a turn the Stop button ended, whose last
                // records outgrow the tail). Then the resume does not go, nothing is stopped or compacted (a paid /compact
                // only to bring a session back idle), and the answer is cached for Plan (NoteFinished) so the next poll does
                // not queue it again. A restart and a wake after a usage limit go regardless, as Plan decides them on the limit.
                if (!cutOff && !resume.AfterLimit && resume.StopFirst.HasNoValue)
                {
                    NoteFinished(session);
                    return (CutOff: cutOff, Stop: Result.Success(), Compaction: NoCompaction, Finished: true);
                }
                // A restart (task daeaa26c): the listed session is stopped first, since resuming one that runs starts a
                // copy. A stop that fails is no resume either, for the same reason; the ledger already counts it, so the
                // grace and the loop guard space out the next try.
                // The stop waits before the compaction and the resume that follow it (StopBeforeResume, task 07603ada).
                if (resume.StopFirst.HasValue && await StopBeforeResume(resume.StopFirst.Value) is { IsFailure: true } stop)
                    return (CutOff: cutOff, Stop: Result.Failure(stop.Error), Compaction: NoCompaction, Finished: false);
                retireWaiter(session.Id);
                // Task c14566d4: after the stop (a session must not be running while it is compacted), before the resume.
                return (CutOff: cutOff, Stop: Result.Success(), Compaction: await Compact(session, at, cacheSince,
                    new WakeEntry(at, session.Id, Maybe.From(resume.TaskId), KeeperReason(resume))), Finished: false);
            })
            .Subscribe(
                prepared =>
                {
                    if (prepared.Finished)
                    {
                        // No resume, so no reload: taken back out of the spread.
                        Unadmit(session.Id, at);
                        Dropped(resume, "its last turn finished, so it stays ended", wholeQueue: false);
                    }
                    else PrepareDone(resume, at, hadWindow, prepared.CutOff, prepared.Stop, prepared.Compaction);
                },
                error => WakeThrew(session.Id, error));
    }

    // The first step's answer, on the UI thread. A failed stop ends the wake as before; no compaction goes straight on to
    // the resume; one that ran is followed by a fresh list and the re-check (StillWantedAfterCompaction) first.
    void PrepareDone(KeeperStep.Resume resume, DateTimeOffset at, bool hadWindow, bool cutOff, Result stop, Compaction compaction)
    {
        var session = resume.Session;
        if (compaction.Trace.Length > 0) trace?.Invoke($"claude sessions: {session.Id} {compaction.Trace}");
        if (stop.IsFailure)
        {
            // No resume, so no reload: taken back out of the spread.
            Unadmit(session.Id, at);
            Settled(session.Id);
            trace?.Invoke($"claude sessions: restart of {session.Id} not made, its stop failed: {stop.Error}");
            Drain();
            return;
        }
        if (!compaction.Ran)
        {
            Resumed(resume, at, hadWindow, cutOff, compaction);
            return;
        }
        // The cap counts a woken session as running for Grace from its stamp; the compaction used that up, so the stamp
        // starts again here and covers the resume that follows (review of task c14566d4, item 1).
        Woke(session.Id);
        resumeCall.Disposable = OffThread(() => cli.Run(AgentsArguments, null, ReadTimeout))
            .Subscribe(
                read =>
                {
                    var wanted = read.Bind(ClaudeAgents.Parse)
                        .MapError(error => $"the list could not be read: {error}")
                        .Bind(fresh => StillWantedAfterCompaction(resume, fresh));
                    if (wanted.IsSuccess) Resumed(resume, at, hadWindow, cutOff, compaction);
                    else NotResumedAfterCompaction(session.Id, wanted.Error);
                },
                error => WakeThrew(session.Id, error));
    }

    // The re-check after a compaction (review of task c14566d4, item 2): the task is still open, not given up or left alone,
    // the session is still its latest, and the fresh list does not show it, whether it was a restart or not (a restart's
    // session was stopped before the compaction, so a listed one was opened since). Not StillWanted itself: a restart's
    // "still stopped on the limit" reads the transcript's last turn, which the compaction has just written past.
    Result StillWantedAfterCompaction(KeeperStep.Resume resume, IReadOnlyList<ClaudeAgent> fresh) =>
        !manager.State.ClaudeResumeInEffect ? Result.Failure("the resume was turned off")
        : fresh.Any(agent => agent.SessionId == resume.Session.Id) ? Result.Failure("the list shows it again")
        : tasks.Board.Tasks.TryFirst(t => t.Id == resume.TaskId)
            .Map(t => t.Status is TaskStatus.Backlog or TaskStatus.InProgress or TaskStatus.WaitingOnYou
                && !SessionKeeper.GivenUp(t)
                && !SessionKeeper.LeftAlone(t)
                // Not one the user ended meanwhile (Deskbar-reports #32), read off the board as it is now: a resume
                // queued before End must not go after it, or its SessionStart hook rejoins the task and drops the mark.
                && LatestSession(t).Map(s => s.Id == resume.Session.Id && !s.EndedByUser).GetValueOrDefault(false))
            .GetValueOrDefault(false)
            ? Result.Success()
            : Result.Failure("its task no longer wants it");

    // A compacted session that is not resumed after all: the compaction did no harm (it is the same conversation, shorter),
    // and the next poll decides about the session afresh.
    void NotResumedAfterCompaction(string sessionId, string why)
    {
        Settled(sessionId);
        trace?.Invoke($"claude sessions: {sessionId} was compacted but not resumed, {why}");
        Drain();
    }

    // The wake ledger's reason for one of the keeper's resumes: limit-resume after a usage limit, keeper-resume otherwise.
    static WakeReason KeeperReason(KeeperStep.Resume resume) => resume.AfterLimit ? WakeReason.LimitResume : WakeReason.KeeperResume;

    // The second step: the resume itself, off the UI thread, then its answer. `at`: when Wake issued it. The wake ledger's
    // entry (ResumeRecorded) is stamped as this step begins, after any compaction, and written once the resume went out.
    void Resumed(KeeperStep.Resume resume, DateTimeOffset at, bool hadWindow, bool cutOff, Compaction compaction)
    {
        var session = resume.Session;
        var resumedAt = scheduler.Now;
        resumeCall.Disposable = OffThread(() => RunResume(ResumeArguments(resume.TaskId, session.Id, cutOff, resume.AfterLimit, resume.AfterLogin), session))
            .Subscribe(
                result =>
                {
                    // The queue is freed BEFORE the answer is acted on, so nothing Answered does can leave it stuck.
                    Settled(session.Id);
                    // The keeper's resume carries no --chrome, so the process it starts has no Claude in Chrome.
                    if (result.IsSuccess) Chromed(session.Id, false);
                    if (result.IsSuccess && hadWindow) reopen = reopen.SetItem(session.Id, (resume.TaskId, scheduler.Now));
                    Answered(resume.TaskId, session.Id, cutOff, result, resume.AfterLimit, compacted: compaction.Sizes, afterLogin: resume.AfterLogin);
                    // The keeper's resume carries a prompt (Continue) only after a limit or for a cut-off session
                    // (ResumeArguments); a bare one starts no turn.
                    ResumeRecorded(resume.TaskId, session, KeeperReason(resume), resumedAt, prompted: cutOff || resume.AfterLimit, result);
                    if (result.IsSuccess && compaction.WatchWarm) warmGuesses = warmGuesses.SetItem(session.Id, (session, scheduler.Now));
                    Drain();
                },
                error => WakeThrew(session.Id, error));
    }

    // Ruling 13: a fault is traced, not thrown onto the dispatcher, and the queue moves on. The ledger already holds this
    // resume, so the keeper's grace and loop guard still apply to the session.
    void WakeThrew(string sessionId, Exception error)
    {
        Settled(sessionId);
        // A fault says nothing about whether claude started (a kill that failed, say), so an older failure is forgotten
        // and a click within the grace looks for the session instead of handing that back.
        failedWith = failedWith.Remove(sessionId);
        trace?.Invoke($"claude sessions: resume of {sessionId} threw: {error.Message}");
        Drain();
    }

    // --- compacting before a resume (task c14566d4, the rule and its measurements in Core's ResumeCompaction) -----------

    // What the compaction before a resume did: whether `claude -p ... /compact` ran at all (then the resume is re-checked
    // first, PrepareDone), the conversation's size before and after (none when it did not run or wrote no boundary), and a
    // line for the trace (empty when it was not wanted, so a quiet resume adds nothing). WatchWarm: not compacted because
    // judged still warm, so the resume's first call is checked for that guess (CheckWarmGuesses).
    sealed record Compaction(bool Ran, Maybe<(long Before, long After)> Sizes, string Trace, bool WatchWarm = false);

    static readonly Compaction NoCompaction = new(false, Maybe<(long, long)>.None, "");
    static readonly Compaction WarmGuess = NoCompaction with { WatchWarm = true };

    // Runs OFF the UI thread, inside the queue's slot (Wake), so it touches no field: it reads the transcript, maybe runs
    // `claude -p --resume <id> /compact`, and reads the transcript again for the boundary it wrote. `at` is when the resume
    // was issued, on the scheduler's clock: the session counts as cold against it, and the boundary must be no older.
    // Nothing here can stop the resume: a compaction that fails or times out (ClaudeCli ends the process first) only
    // says so in the trace, and the resume goes as it always did.
    // `wake`: the wake ledger's entry for the compaction, should one run (RunCompaction).
    // `cacheSince`: CacheSince, taken on the UI thread before the step left it.
    async Task<Compaction> Compact(TaskSession session, DateTimeOffset at, DateTimeOffset? cacheSince, WakeEntry wake) =>
        CompactionVerdict(session, at, cacheSince) switch
        {
            (ResumeCompaction.Verdict.Compact, var prompt) => await RunCompaction(session, at, prompt, wake),
            (ResumeCompaction.Verdict.WatchWarm, _) => WarmGuess,
            _ => NoCompaction,
        };

    // The first half of Compact, off the UI thread too: the verdict for a resume issued at `at`, and the conversation's
    // size (ResumeCompaction.SizeOf: the last billed call's prompt plus what refused wakes added since, task d0f0c630) for
    // the trace and, before a message's wake, the thread's Announcement. No transcript, no compaction.
    // `cacheSince`: when the Claude account last changed (CacheSince, task f6fc30fc), taken on the UI thread by the caller,
    // since this runs off it: a last call before it is cold however recent, so a big session is compacted first.
    (ResumeCompaction.Verdict Verdict, long Prompt) CompactionVerdict(TaskSession session, DateTimeOffset at, DateTimeOffset? cacheSince)
    {
        if (TranscriptOf(session).GetValueOrDefault() is not { } path) return (ResumeCompaction.Verdict.Leave, 0);
        var lines = ReadBack(path);
        var size = ResumeCompaction.SizeOf(lines);
        return (ResumeCompaction.VerdictOf(size, ResumeCompaction.CacheLifeOf(lines), at, cacheSince: cacheSince), size.Prompt);
    }

    // THE TRANSCRIPT AS FAR BACK AS ITS SIZE NEEDS (task d0f0c630). The tail (TailBytes) is enough while it holds the last
    // billed call or a compaction, the anchor ResumeCompaction.SizeOf counts from. Refused wakes during a usage hold can
    // append more than that after the last call (51d42e54: 1.18 MB of hook output and request copies), and then the tail
    // alone says nothing about the size. So the window grows from the end, four times larger each step, until it holds the
    // anchor, reaches the file's start, or reaches ReadBackLimit. Measured over the 300 newest transcripts on 2026-11-29,
    // 12% had no anchor in their tail, at 0.3 to 6.2 MB, so the steps keep the usual cost to a few MB. The limit matters
    // because CompactsFirst runs on the UI thread (the comment waker), and transcripts of 134 MB exist: a window that
    // reaches it with no anchor is a conversation that big, and SizeOf counts it as big, which it is. Nothing when the
    // file cannot be read.
    const long ReadBackLimit = 32L * 1024 * 1024;

    static IReadOnlyList<string> ReadBack(string path) => ReadBack(path, ResumeCompaction.HasAnchor);

    /// <summary>The model a transcript's session last ran on (FirstResume.ModelOf), read as far back as it takes. Off the UI thread.</summary>
    internal static Maybe<string> ModelIn(string path) => FirstResume.ModelOf(ReadBack(path, lines => FirstResume.ModelOf(lines).HasValue));

    // `enough`: whether the lines read so far hold what the caller looks for.
    static IReadOnlyList<string> ReadBack(string path, Func<IReadOnlyList<string>, bool> enough)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            IReadOnlyList<string> From(long window) =>
                Window(stream, window) is var lines && (window >= stream.Length || window >= ReadBackLimit || enough(lines))
                    ? lines
                    : From(Math.Min(window * 4, ReadBackLimit));
            return From(TailBytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // The stream's last `bytes` as lines, the first piece dropped when the window starts inside the file (as Tail does).
    // The stream stays open for the next, larger window.
    static IReadOnlyList<string> Window(FileStream stream, long bytes)
    {
        var start = Math.Max(0, stream.Length - bytes);
        stream.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, leaveOpen: true);
        var lines = reader.ReadToEnd().Split('\n');
        return start > 0 ? lines.Skip(1).ToList() : lines;
    }

    /// <summary>
    /// Whether a message waking this session now would compact it first (ResumeCompaction.VerdictOf says Compact): asked by
    /// the comment waker for a listed idle background session with a live waiter, which is then stopped and resumed with the
    /// message instead of handed it by the waiter (CommentWake.Plan, task 9368d342). Reads the transcript's tail, so it is
    /// asked only for the one session a message is about to reach.
    /// </summary>
    public bool CompactsFirst(TaskSession session) =>
        CompactionVerdict(session, scheduler.Now, CacheSince).Verdict == ResumeCompaction.Verdict.Compact;

    // The second half of Compact: `claude -p --resume <id> /compact` in the session's folder, and the boundary it wrote.
    // THE WAKE LEDGER (WakeLedger; review of its branch): the compaction is a turn of its own, with its own Stop, run for
    // the wake that asked for it, so it gets that wake's entry (`wake`, stamped when the wake was issued) once the command
    // ran. The resume after it gets a second entry, stamped when the resume goes (ResumeRecorded): one entry before both
    // would be spent on the compaction, and the resumed turn would read as typed. Off the UI thread: WakeLog.Record locks.
    async Task<Compaction> RunCompaction(TaskSession session, DateTimeOffset at, long prompt, WakeEntry wake)
    {
        var ran = await cli.Run(ResumeCompaction.Arguments(session.Id), session.Folder, ResumeCompaction.Timeout);
        if (ran.IsFailure) return new(true, Maybe<(long, long)>.None, $"was not compacted before its resume ({prompt} tokens): {ran.Error}");
        recordWake(wake);
        var sizes = TranscriptOf(session).Map(ReadTail).Bind(lines => ResumeCompaction.Boundary(lines, at));
        var compaction = new Compaction(true, sizes, sizes.HasValue
            ? $"compacted before its resume, {sizes.Value.Before} to {sizes.Value.After} tokens"
            : $"compaction before its resume wrote no boundary ({prompt} tokens), claude said: {ran.Value}");
        // The usage log (task 3206e543): a compaction is a turn of its own and costs the window; the wake it ran for follows.
        Log(UsageEventKind.Compact, wake.TaskId,
            UsageEvents.Compacted(wake.TaskId.Map(TitleOf).GetValueOrDefault("the manager"), compaction.Trace));
        return compaction;
    }

    /// <summary>
    /// The session's transcript tail, read further back when the tail holds no billed call or compaction (ReadBack, task
    /// d0f0c630), or no lines when there is none or it cannot be read: for a rule that reads the session's last call (the
    /// manager's compaction, task a9ca4329, ManagerCompaction.Plan).
    /// </summary>
    public IReadOnlyList<string> TranscriptTail(TaskSession session) =>
        TranscriptOf(session).Map(ReadBack).GetValueOrDefault(Array.Empty<string>());

    /// <summary>
    /// `claude -p --resume &lt;id&gt; /compact --model sonnet` now, for a STOPPED session outside the keeper's queue: the
    /// manager, compacted once it has gone cold (task a9ca4329; the caller stops it first and resumes it after). Answers
    /// the sizes before and after from the compact_boundary it wrote, or none when it wrote none (Claude Code had nothing
    /// to compact); a run that failed or timed out is a failure. Called on the UI thread; the task completes there.
    /// </summary>
    public Task<Result<Maybe<(long Before, long After)>>> CompactNow(TaskSession session)
    {
        var at = scheduler.Now;
        return OffThread(() => cli.Run(ResumeCompaction.Arguments(session.Id), session.Folder, ResumeCompaction.Timeout))
            .Select(ran => ran.Map(_ => TranscriptOf(session).Map(ReadTail).Bind(lines => ResumeCompaction.Boundary(lines, at))))
            .Catch((Exception e) => Observable.Return(Result.Failure<Maybe<(long, long)>>(e.Message)))
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure<Maybe<(long, long)>>("Deskbar closed before the session was compacted."))
            .ToTask();
    }

    // RESUMES JUDGED WARM, CHECKED (task c14566d4, Petre: what if the 1-hour cache rule changes?). A big session resumed
    // without compacting because its cache was judged still alive is watched, per session id, from the resume's answer
    // until its first call shows whether the cache really was there (ResumeCompaction.WasCold), or WatchWarmFor passes
    // (a copy under a new id writes its calls elsewhere). Only a wrong guess is traced, once, so a change on Anthropic's
    // side shows in the log instead of silently costing reloads.
    ImmutableDictionary<string, (TaskSession Session, DateTimeOffset At)> warmGuesses =
        ImmutableDictionary<string, (TaskSession, DateTimeOffset)>.Empty;

    // Every poll, on the UI thread, like CheckCanary: one tail read per watched resume, and there are few.
    void CheckWarmGuesses(DateTimeOffset now) =>
        warmGuesses.ToList().ForEach(entry =>
        {
            var (session, at) = entry.Value;
            var first = TranscriptOf(session).Map(ReadTail).Bind(lines => ResumeCompaction.FirstCallAfter(lines, at));
            if (first.HasNoValue && now - at < ResumeCompaction.WatchWarmFor) return;
            warmGuesses = warmGuesses.Remove(entry.Key);
            if (first.HasValue && ResumeCompaction.WasCold(first.Value))
                trace?.Invoke($"claude sessions: {entry.Key} was guessed warm and was cold: its resume's first call wrote "
                    + $"{first.Value.Written} tokens and read {first.Value.Read}; the cache lifetime ResumeCompaction reads may be wrong");
        });

    // The resume in flight has answered (or failed): the next may go, and for Grace from NOW the session is left alone.
    // `claude --bg --resume` can take up to its timeout, longer than the keeper's grace counted from the ISSUE, and a
    // list read before the answer does not show the woken session yet; resuming it again would start a copy (Ruling 13).
    void Settled(string sessionId)
    {
        draining = false;
        inFlight = Maybe<string>.None;
        var now = scheduler.Now;
        answered = answered.Where(pair => pair.Value + SessionKeeper.Grace > now).ToImmutableDictionary().SetItem(sessionId, now);
    }

    // The first queued resume of a priority task Deskbar may wake now (Deskbar task 861bbb5a, Issue), taken out of the queue,
    // or none. One no longer wanted stays where it is, for NextWanted to drop in its turn as it drops any other.
    Maybe<KeeperStep.Resume> TakePriorityResume()
    {
        var found = queue.TryFirst(resume => PriorityRuns(resume.TaskId) && !InKeepWarm(resume.Session.Id) && StillWanted(resume));
        if (found.HasValue) queue = ImmutableQueue.CreateRange(queue.Where(resume => resume != found.Value));
        return found;
    }

    // The next queued resume that is still wanted; the ones that are not are dropped on the way.
    Maybe<KeeperStep.Resume> NextWanted()
    {
        while (!queue.IsEmpty)
        {
            queue = queue.Dequeue(out var head);
            if (StillWanted(head)) return head;
            ForgetCanaryIfQueuedOnly([head.Session.Id]);
            trace?.Invoke($"claude sessions: queued resume of {head.Session.Id} dropped");
        }
        return Maybe<KeeperStep.Resume>.None;
    }

    // The re-check before a queued resume goes out (Review Focus 5, Global Constraints): the setting is still on, the
    // task is still open and not given up, the session is still its latest, the latest list does not show it, and its
    // last resume did not answer within the grace (Ruling 13, see Settled).
    // A recurring task the keeper leaves alone (SessionKeeper.LeftAlone: between runs, or waiting on its own repeat
    // question; task 0b78269e, final review) is dropped too: it may have become one while its resume waited in the queue,
    // and the keeper's own rule is asked rather than a copy of it.
    bool StillWanted(KeeperStep.Resume resume) =>
        manager.State.ClaudeResumeInEffect
        // Not while the Claude login is dead (task f106a9d2, review of the branch): the resume, and the compaction before
        // it, would only fail. The keeper plans it again once the login works.
        && !LoginDead
        && !AnsweredWithinGrace(resume.Session.Id)
        && tasks.Board.Tasks.TryFirst(t => t.Id == resume.TaskId)
            .Map(t => t.Status is TaskStatus.Backlog or TaskStatus.InProgress or TaskStatus.WaitingOnYou
                && !SessionKeeper.GivenUp(t)
                && !SessionKeeper.LeftAlone(t)
                // Not one the user ended since it was queued (Deskbar-reports #32), read off the board as it is now: the
                // resume would start the session again, and its SessionStart hook would rejoin the task and drop the mark.
                && LatestSession(t).Map(s => s.Id == resume.Session.Id && !s.EndedByUser).GetValueOrDefault(false)
                // A restart: its window still not in front (task 2eeb5589), and still stopped on the limit (Petre may have
                // typed in it since).
                && (resume.StopFirst.HasNoValue || (!windowInFront(t) && (LimitedUntil(resume.Session).HasValue || LoginError(resume.Session).HasValue))))
            .GetValueOrDefault(false)
        && (resume.StopFirst.HasValue
            ? lastLive.All(agent => agent.SessionId != resume.Session.Id || !agent.Busy)
            : lastLive.All(agent => agent.SessionId != resume.Session.Id));

    // `compacted`: the conversation was compacted before this resume (task c14566d4, Compact), from and to these sizes.
    void Answered(Guid taskId, string sessionId, bool cutOff, Result<string> result, bool afterLimit = false, bool withMessage = false,
        Maybe<(long Before, long After)> compacted = default, bool afterLogin = false)
    {
        // Kept for a click within the grace (WakeNow), so it hands this back instead of looking for a session that never started.
        failedWith = result.IsSuccess ? failedWith.Remove(sessionId) : failedWith.SetItem(sessionId, result.Error);
        if (result.IsSuccess)
        {
            // The thread's header already names Deskbar and the time (task aa42794f, "too much bla bla"), so the line
            // says only what happened. A resume that carried a message (a comment, a stalled ask; ResumeWith) was not told
            // to continue: it woke to that message, whatever its last turn was (2026-11-28: every stalled ask's resume
            // said "Its last turn was cut off, so it was told to continue", which was untrue).
            Say(taskId, (withMessage ? "Resumed with the message sent to it."
                : afterLogin ? ClaudeLogin.ResumedNote
                : afterLimit ? "Resumed, since the usage limit it stopped on is over. It was told to continue."
                : cutOff ? "Resumed. Its last turn was cut off, so it was told to continue." : "Resumed.")
                + compacted.Map(sizes => " " + ResumeCompaction.Note(sizes.Before, sizes.After)).GetValueOrDefault(""));
            if (afterLimit)
            {
                tasks.Board.Tasks.TryFirst(t => t.Id == taskId).Tap(ClearLimitLine);
                // Forgotten as said (second review): should the woken session hit the same limit again, NoteLimits says so
                // and puts the status line back, instead of leaving the line it just cleared empty.
                limitNoted = limitNoted.Where(noted => noted.SessionId != sessionId).ToImmutableHashSet();
            }
            // Task f106a9d2: the same for a login stop's line (ClaudeSessions.Login.cs).
            if (afterLogin) LoginWoken(taskId, sessionId);
            return;
        }

        // Review Focus 4, Ruling 10: an untrusted folder or a missing `claude`. Claude's own words go to the thread, and
        // the task waits on Petre with the sticky ResumeFailed question, so the keeper tries nothing more until he acts;
        // remembered as given up, so the ledger forgets the session once he has (ForgetAnswered).
        Say(taskId, $"Could not resume this session:\n\n{result.Error}");
        tasks.Ask(taskId, SessionKeeper.ResumeFailed, TaskComment.DeskbarAuthor)
            .Tap(() => givenUp = givenUp.Add(sessionId))
            .TapError(e => trace?.Invoke($"claude sessions: failed resume not asked on {taskId}: {e}"));
    }

    void Say(Guid taskId, string markdown) =>
        tasks.Note(taskId, markdown)
            .TapError(e => trace?.Invoke($"claude sessions: no comment on {taskId}: {e}"));


    // A session stopped on the usage limit is told the limit is over (SessionKeeper.LimitContinueMessage, task e948b383).
    // Either message ends naming the task (SessionKeeper.Continue, B1 of the limit-resume fix), so a copy the resume starts
    // under a new id joins the task at its first prompt (RemoteControl.Prompted).
    // SESSIONS RUNNING WITH --chrome (task 3c321bab, review item 4). A comment with @browser restarts an idle background
    // session with --chrome (CommentWake.Plan's `chrome`), which ends whatever ran in the background of its turn (a PR
    // watch, a build). A session Deskbar itself last resumed with --chrome has the tools already, so CommentWaker asks
    // here and leaves it running. Every resume Deskbar makes updates it; a restart Deskbar did not make (the user's own
    // `claude --resume`) is not seen, and then the comment's note tells the session to fall back to Playwright.
    // Touched on `scheduler` (WakeNow's answer, the queue's resume) and read on the UI thread: one immutable set, swapped.
    ImmutableHashSet<string> withChrome = ImmutableHashSet<string>.Empty;

    void Chromed(string sessionId, bool chrome) =>
        withChrome = chrome ? withChrome.Add(sessionId) : withChrome.Remove(sessionId);

    /// <summary>Whether Deskbar's last resume of this session started it with --chrome (task 3c321bab).</summary>
    public bool RunsWithChrome(string sessionId) => withChrome.Contains(sessionId);

    // A resume that carries a message (a comment, ResumeWith), with --chrome when the comment mentions @browser.
    internal static IReadOnlyList<string> MessageArguments(string sessionId, string message, bool chrome) =>
        chrome ? ["--bg", "--chrome", "--resume", sessionId, message] : ["--bg", "--resume", sessionId, message];

    // `afterLogin`: the session stopped on a dead Claude login (task f106a9d2), told so (SessionKeeper.LoginContinueMessage).
    static IReadOnlyList<string> ResumeArguments(Guid taskId, string sessionId, bool cutOff, bool afterLimit = false, bool afterLogin = false) =>
        afterLimit || cutOff ? ["--bg", "--resume", sessionId, SessionKeeper.Continue(taskId, afterLimit, afterLogin)] : ["--bg", "--resume", sessionId];

    // THE WAKE LEDGER'S ENTRY FOR A RESUME (WakeLedger; review of its branch), the one funnel every resume answer goes
    // through. Three rules, each from a review finding:
    // - Stamped when the resume itself went (`resumedAt`), after any compaction, which has its own entry (RunCompaction).
    // - Only a resume that carries a prompt starts a turn (`prompted`). A bare `claude --bg --resume <id>` brings the
    //   session up idle, so an entry for it would claim the user's next typed turn.
    // - When the resume came up under a new id (NoteCopy), its turn runs in the copy's transcript, so the entry is
    //   written under the copy's id once the copy joins (JoinStarted), and NOT under the resumed id: there it would be
    //   the last entry before that session's next typed turn and claim it.
    // Written only when the resume went out; a failed one has nothing to attribute (its message is stranded and
    // recorded as it lands in the inbox, CommentWaker).
    void ResumeRecorded(Guid taskId, TaskSession session, WakeReason reason, DateTimeOffset resumedAt, bool prompted, Result<string> resumed)
    {
        var wake = prompted ? Maybe.From((At: resumedAt, Reason: reason)) : Maybe<(DateTimeOffset At, WakeReason Reason)>.None;
        var copied = NoteCopy(taskId, session, resumed, wake);
        if (resumed.IsSuccess && !copied) wake.Tap(w => recordWake(new WakeEntry(w.At, session.Id, Maybe.From(taskId), w.Reason)));
        // A prompted resume should start its turn within seconds; CheckLanding says so on the task when it does not
        // (Deskbar task 9a55bc0f: seven resumes sat on Claude Code's account picker for an hour while the thread read
        // "Resumed with the message sent to it.").
        if (resumed.IsSuccess && prompted) ExpectLanding(taskId, session.Id, resumedAt);
    }

    // A COPY STARTED BY A RESUME (B5 of the limit-resume fix). `claude --bg --resume <id>` often brings the conversation up
    // under a NEW session id and job (SessionStart source "fork", measured 2026-11-28: 81 of 158 conversations that day
    // lived under two or more ids). When what the resume printed has the start's "backgrounded · <short id>" line and that
    // short id is not the resumed session's own first eight characters, the copy is claimed for the task, as Start claims a
    // session it started, so the next poll joins it even if its hooks come late. What a resume prints was never measured
    // (only a start's line was), so output without that line changes nothing.
    // `wake`: the resume's wake ledger entry when it started a turn (ResumeRecorded). That turn runs in the copy's
    // transcript, so the claim carries the entry and the join records it under the copy's id (JoinStarted).
    // True when a copy was claimed.
    bool NoteCopy(Guid taskId, TaskSession session, Result<string> resumed, Maybe<(DateTimeOffset At, WakeReason Reason)> wake)
    {
        if (resumed.IsFailure) return false;
        var printed = ClaudeAgents.ShortIdFromStart(resumed.Value);
        if (printed.HasNoValue || !IsCopy(session.Id, printed.Value)) return false;
        claims = claims.SetItem(printed.Value, new StartClaim(taskId, session.Folder, Copy: true) { Wake = wake, At = scheduler.Now });
        trace?.Invoke($"claude sessions: the resume of {session.Id} started a copy, {printed.Value}; it is claimed for task {taskId}");
        return true;
    }

    // Waiting in the queue, or being resumed right now.
    bool Queued(string sessionId) =>
        queue.Any(r => r.Session.Id == sessionId) || inFlight.Map(id => id == sessionId).GetValueOrDefault(false) || wakingNow.Contains(sessionId);

    // In the keeper's own queue, or the keeper's resume in flight (Drain sets inFlight for its own resumes only), so not a
    // click's wake (wakingNow). Task 5c939199: what the take-back of a went-quiet task counts as its turn coming.
    // Only an entry still wanted (StillWanted): at the cap the queue is not drained, so an entry Issue would drop (automatic
    // resume turned off, the task given up or left alone, a newer session) can sit in it for hours, and counting it would
    // keep a task from Petre for a resume that never comes (review of the branch).
    bool KeeperQueued(string sessionId) =>
        queue.Any(r => r.Session.Id == sessionId && StillWanted(r)) || inFlight.Map(id => id == sessionId).GetValueOrDefault(false);

    bool AnsweredWithinGrace(string sessionId) =>
        answered.TryGetValue(sessionId, out var at) && at + SessionKeeper.Grace > scheduler.Now;

    // --- transcripts ------------------------------------------------------------------------------------------------

    // Where a session's transcript is: under the folder it joined from, or, for a session that went on into a git
    // worktree, under that worktree's project folder (ClaudeTranscript.Candidates has the measurement). Used by the
    // keeper (expired means give up), by the thread's session list (expired means no Open, through the App's
    // TranscriptExists seam) and by CutOff, so all three find the same file.
    //
    // A found path is remembered per session, so the search over every project folder runs once per session rather than
    // on every poll. A miss is NOT remembered as an answer (CLAUDE.md, "never cache a lookup failure that can succeed
    // later"): a session that has just started has no file yet. Only the costly sweep is spaced out after a miss (task
    // df64db4f, below). A remembered path that has since gone is looked for afresh.
    // Concurrent, because CutOff runs off the UI thread when a resume is issued.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> transcriptFound = new();

    // TASK df64db4f ("deskbar is stalling while resources aren't used"), measured 2026-12-12 on Petre's PC: the UI thread
    // of 2.6.212 ran at about 70% of one core for 24 minutes (800 of its 1,088 CPU seconds, so about 3% of the 32-thread
    // machine, which reads as idle in Task Manager), and pipe commands and clicks queued behind it. 12 of 19 busy stack
    // samples were here: a session with no transcript on this PC paid Directory.GetDirectories over 1,098 project folders
    // plus a File.Exists in each, 50 to 65 ms, and paid it again on EVERY ask, because a miss is not remembered. The board
    // asks per row on every refresh (CanOpen, GoesTo through Unbegun and TranscriptExists), the login and limit checks ask
    // per open task on every `claude` list, so a handful of misses (closed tasks, sessions that ran on another PC) cost
    // seconds a minute.
    //
    // So the sweep over every project folder runs at most once per SweepEvery for a session that missed. The cheap,
    // likely places are still tried on every ask: the remembered path, and the joined folder's own project folder, where
    // a session that has just started writes its file. So a new session is still found the moment its file appears, which
    // is what "never cache a lookup failure that can succeed later" protects; only a session that went on into another
    // folder (a worktree) can be found up to SweepEvery late, and nothing that reads a transcript is that urgent.
    static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(30);

    // When each missing session's last sweep found nothing, on `scheduler`'s clock. Concurrent for CutOff, as above.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> sweptInVain = new();

    // TASK 68ad3647 ("Deskbar UI thread: the next stalls after the redraw fix"), measured 2026-12-20 on Petre's PC with
    // dotnet-trace on 2.6.278: TranscriptOf held the UI thread 0.94 s of every 60, all of it in File.Exists, none in the
    // sweep above. The calls are many and cheap: the board and the bar ask CanOpen per row on every redraw, and the
    // keeper, the busy pause and the reserve stop ask per open task on every session read. Most of them are hits (366 of
    // the 436 open tasks' sessions on this PC have a transcript), each re-checking a file it found a moment ago.
    // So a remembered path seen on disk within ConfirmFor is taken without asking the disk. The cost is that a transcript
    // deleted (its worktree removed) still counts as there for up to ConfirmFor; everything that acts on that (the
    // keeper's "expired", Open versus Start Claude) runs on polls far slower than that. A miss is untouched: it still asks
    // the disk on every call, so a session that has just started is found the moment its file is written.
    static readonly TimeSpan ConfirmFor = TimeSpan.FromSeconds(5);

    // When each remembered path (transcriptFound) was last seen on disk, on `scheduler`'s clock. Concurrent, as above.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> transcriptConfirmed = new();

    public Maybe<string> TranscriptOf(TaskSession session)
    {
        // TASK e7bad4ac ("deskbar is super slow and unresponsive, after a remote server?"): a session on a paired server
        // (TaskSession.Hosted) writes its transcript on THAT machine, never here, so every lookup for it was a miss, and
        // before df64db4f each miss swept all 1,098 project folders on the UI thread, on every row of every repaint. Even
        // with the 30-second spacing a hosted session still cost one sweep (50 to 65 ms) per SweepEvery for nothing.
        // So it is answered at once, with no disk touched: "no transcript here" is the true answer for as long as the
        // session runs there, and it is the same answer a miss gave, so Unbegun, CanOpen and the rest read it as before.
        if (session.Hosted) return Maybe<string>.None;
        var now = scheduler.Now;
        // A path seen on disk within ConfirmFor is taken without asking the disk again (task 68ad3647, see ConfirmFor).
        if (transcriptFound.TryGetValue(session.Id, out var known)
            && ((transcriptConfirmed.TryGetValue(session.Id, out var confirmed) && now - confirmed < ConfirmFor) || File.Exists(known)))
            return Confirmed(session.Id, known, now);
        var own = ClaudeTranscript.PathOf(claudeHome, session.Folder, session.Id);
        if (File.Exists(own)) return Found(session, own);
        if (sweptInVain.TryGetValue(session.Id, out var swept) && now - swept < SweepEvery) return Maybe<string>.None;
        // Candidates puts `own` first; it was tried just above, so the sweep skips it.
        var found = ClaudeTranscript.Candidates(claudeHome, session.Folder, session.Id, ProjectFolders())
            .Skip(1)
            .TryFirst(File.Exists);
        if (found.HasNoValue) sweptInVain[session.Id] = now;
        return found.Match(path => Found(session, path), () => Maybe<string>.None);
    }

    // Remembers where a session's transcript is and forgets that a sweep once missed it.
    Maybe<string> Found(TaskSession session, string path)
    {
        transcriptFound[session.Id] = path;
        sweptInVain.TryRemove(session.Id, out _);
        return Confirmed(session.Id, path, scheduler.Now);
    }

    // Notes when a remembered path was last seen on disk (or taken on that sighting's word), for ConfirmFor. A path taken
    // on its word keeps the old sighting's time, so the disk is asked again once ConfirmFor has run out.
    Maybe<string> Confirmed(string sessionId, string path, DateTimeOffset now)
    {
        if (!transcriptConfirmed.TryGetValue(sessionId, out var at) || now - at >= ConfirmFor) transcriptConfirmed[sessionId] = now;
        return path;
    }

    public bool TranscriptExists(TaskSession session) => TranscriptOf(session).HasValue;

    // A HOSTED SESSION'S TRANSCRIPT, FOR READING ONLY (remote sessions step 6, Remote.HostedTranscripts). TranscriptOf stays
    // none for a hosted session: everything that acts on a session by its transcript (the keeper's "expired", keep-warm,
    // the reserve stop, compaction, Unbegun) must keep leaving it alone, since the server decides those for its own
    // sessions. What only READS a transcript (the page's chat and Terminal tab, the task's cost, the usage investigation, the
    // family text) asks TranscriptToRead, which gives the mirror's copy for a hosted session. Set by the App once the
    // mirror is built; none until then, as before.
    public Func<TaskSession, Maybe<string>>? HostedTranscript { get; set; }

    /// <summary>
    /// Where to READ a session's transcript: TranscriptOf for a session of this PC, the mirrored copy for one on a paired
    /// server (HostedTranscript), none while it has none.
    /// </summary>
    public Maybe<string> TranscriptToRead(TaskSession session) =>
        session.Hosted ? HostedTranscript?.Invoke(session) ?? Maybe<string>.None : TranscriptOf(session);

    // --- sessions waiting on a question at their start (Deskbar-reports #32) ----------------------------------------
    //
    // The rule and its measurements are in Core's WaitingAtStart, which holds no memory: a session waits at its start when
    // it is listed with no process, recent, and has NO transcript at all. (An earlier version also kept a "mark" for a
    // resumed session whose transcript did not grow; it swallowed comments on forked resumes and is gone, see the header.)

    /// <summary>
    /// Whether the session has not begun (WaitingAtStart): it has no transcript at all (Deskbar-reports #32). Only part of the
    /// rule: WaitingAtStart.Waits and Of add "listed with no process" and "recent". CommentWaker, keep-warm and Open ask it
    /// through those.
    /// </summary>
    public bool Unbegun(TaskSession session) => !TranscriptExists(session);

    // The end of a START wait that found no row with a process (Found): the line to say. When the session is listed with no
    // process, recent, and has no transcript (WaitingAtStart.AtWaitEnd), it waits on a question at its start and
    // `waitingLine` says so. Otherwise (a resume, which passes none, or any other row) `notListed`, as before.
    // Runs on `scheduler`.
    string GaveUpWaiting(Maybe<ClaudeAgent> row, string folder, string notListed, string? waitingLine)
    {
        var now = scheduler.Now;
        var transcript = row.Map(agent => TranscriptExists(new TaskSession(agent.SessionId, folder, now, Maybe<DateTimeOffset>.None)));
        if (waitingLine is null || !WaitingAtStart.AtWaitEnd(row, transcript.GetValueOrDefault(false), now)) return notListed;
        trace?.Invoke($"claude sessions: {row.Value.SessionId} is listed with no process and has no transcript after the wait, so it waits on a question at its start (Deskbar-reports #32)");
        return waitingLine;
    }

    /// <summary>
    /// Whether a session can be resumed at all: its transcript is there AND the folder it ran in still is (task 0bdf74d0).
    /// `claude --bg --resume` runs in that folder, so a session whose git worktree was removed after its work merged can
    /// never come back, however often it is clicked. Such a session counts as expired everywhere this is the seam (the
    /// thread, the keeper, a comment's wake): the thread then offers Start Claude on this instead of an Open that fails.
    /// A session with no folder recorded ("") is judged on its transcript alone, as before.
    /// </summary>
    public bool Resumable(TaskSession session) =>
        (string.IsNullOrEmpty(session.Folder) || folderExists(session.Folder)) && TranscriptExists(session);

    // Directory.Exists in the app; tests pass their own, since their sessions' folders are made-up paths.
    readonly Func<string, bool> folderExists;

    // The folders under <claudeHome>\projects, or none when it cannot be listed (no Claude Code yet, or no access): then
    // only the joined folder's own path is tried, which is how this behaved before.
    IEnumerable<string> ProjectFolders()
    {
        try
        {
            return Directory.GetDirectories(Path.Combine(claudeHome, "projects"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // WHETHER THE LAST TURN DIED ON AN API ERROR (ClaudeTranscript.LastTurnError, task daeaa26c). Asked on every poll for
    // each open task's latest session (the keeper, NoteLimits) and for each comment (CommentWaker), so it reads only the
    // transcript's last TailBytes, and remembers the answer per file until the file's length or write time changes. The
    // last user or assistant entry always lies in the tail unless it is itself longer than the tail; then the tail holds
    // no whole entry at all and the answer is "no error", the side that changes nothing. Unreadable is "no error" too.
    const int TailBytes = 256 * 1024;

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, Maybe<TurnError> Error)> turnErrors = new();

    // LastTurnCutOff's answers per transcript (task 5c939199): whether the tail reads as cut off, and the last turn's id for
    // the Stop button's check, until the file's length or write time changes.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, bool CutOff, Maybe<string> Turn)> cutOffs = new();

    public Maybe<TurnError> LastTurnError(TaskSession session)
    {
        try
        {
            if (TranscriptOf(session).GetValueOrDefault() is not { } path) return Maybe<TurnError>.None;
            // Length and write time are taken BEFORE the content (review, item 3): taken after, an entry appended between
            // the two reads would be cached as "no error" under the new length, and never read again while the session
            // sits there.
            var file = new FileInfo(path);
            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            if (turnErrors.TryGetValue(path, out var known) && known.Length == length && known.Written == written) return known.Error;
            var error = ClaudeTranscript.LastTurnError(Tail(path));
            turnErrors[path] = (length, written, error);
            return error;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<TurnError>.None;
        }
    }

    // TASK 5c939199: whether the session's last turn was cut off (killed mid-work), for the keeper's Plan, which resumes only
    // such a session. Read from the transcript's tail and cached until the file changes, as LastTurnError is, so a poll reads
    // no file twice. A turn Petre stopped with the Stop button counts as finished (StoppedTurns, task e58a63c4), checked
    // against the cached last turn's id on every call, since a stop changes the board, not the file. Two safe-side answers:
    // a tail with no whole user or assistant entry in a file longer than the tail (one entry over TailBytes, a huge tool
    // result) is taken as cut off, so a killed session is not left ended for want of a read; and an unreadable or missing
    // transcript is not cut off, since there is nothing to continue.
    // The whole file read at Issue said the last turn finished (task 5c939199): remembered for this length and write time,
    // so Plan's tail answer agrees until the transcript changes. Off the UI thread; the dictionary is concurrent.
    void NoteFinished(TaskSession session)
    {
        try
        {
            if (TranscriptOf(session).GetValueOrDefault() is not { } path) return;
            var file = new FileInfo(path);
            cutOffs[path] = (file.Length, file.LastWriteTimeUtc, false, Maybe<string>.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not remembered: the next poll may queue it once more and this check drops it again.
        }
    }

    bool LastTurnCutOff(TaskSession session)
    {
        try
        {
            if (TranscriptOf(session).GetValueOrDefault() is not { } path) return false;
            // Length and write time BEFORE the content, as in LastTurnError (an append between the reads is read next time).
            var file = new FileInfo(path);
            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            if (!cutOffs.TryGetValue(path, out var known) || known.Length != length || known.Written != written)
            {
                var tail = Tail(path);
                var turn = ClaudeTranscript.LastTurnId(tail);
                // The no-whole-entry fallback only for a session the Stop button never stopped: a stop mid-reply leaves the
                // request's own records last, which can outgrow the tail (LastTurnIdOf), and that turn is finished.
                known = (length, written, ClaudeTranscript.WasCutOff(tail) || (turn.HasNoValue && length > TailBytes && session.StoppedTurn.HasNoValue), turn);
                cutOffs[path] = known;
            }
            return known.CutOff && !known.Turn.Map(id => StoppedTurns().Contains(id)).GetValueOrDefault(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A HOSTED SESSION'S LIMIT, READ FROM ITS MIRROR (Deskbar task 9c6fceac, HostedLimitResume). LastTurnError above reads
    // only this PC's transcripts (TranscriptOf is none for a hosted session, on purpose: nothing here may act on one by its
    // transcript). These two only READ the mirrored copy (TranscriptToRead), for HostedStarts, which starts a task again
    // once the limit its hosted session stopped on lifts. HostedStarts asks once a minute on the UI thread, for every
    // ended hosted session that is a task's last, so the limit is cached by the file's length and write time, as
    // LastTurnError's is (an ended session's mirror no longer changes, so each is parsed once). The lift proof reads only
    // live sessions, once per server per round.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, Maybe<TurnError> Error)> hostedLimits = new();

    /// <summary>The usage-limit error a hosted session's last turn died on, from its mirror; none for any other end.</summary>
    public Maybe<TurnError> HostedLimitOf(TaskSession session)
    {
        if (!session.Hosted) return Maybe<TurnError>.None;
        try
        {
            if (TranscriptToRead(session).Where(File.Exists).GetValueOrDefault() is not { } path) return Maybe<TurnError>.None;
            // Length and write time before the content, as in LastTurnError.
            var file = new FileInfo(path);
            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            if (hostedLimits.TryGetValue(path, out var known) && known.Length == length && known.Written == written) return known.Error;
            var error = ClaudeTranscript.LastTurnError(Tail(path)).Where(e => e.ResetsAt.HasValue);
            hostedLimits[path] = (length, written, error);
            return error;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<TurnError>.None;
        }
    }

    /// <summary>
    /// Whether a hosted session's mirror shows the API answering it after <paramref name="at"/> with no limit error since
    /// (UsageLimitSigns.AnsweredSince): the account on its server works then.
    /// </summary>
    public bool HostedAnsweredSince(TaskSession session, DateTimeOffset at) =>
        session.Hosted && HostedTail(session).Map(lines => UsageLimitSigns.AnsweredSince(lines, at)).GetValueOrDefault(false);

    Maybe<IReadOnlyList<string>> HostedTail(TaskSession session)
    {
        try
        {
            return TranscriptToRead(session).Where(File.Exists).Map(Tail);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<IReadOnlyList<string>>.None;
        }
    }

    /// <summary>The moment the usage limit the session's last turn died on resets; None when it did not die on one.</summary>
    public Maybe<DateTimeOffset> LimitedUntil(TaskSession session) => LastTurnError(session).Bind(error => error.ResetsAt);

    // The error itself, for the keeper, only when it is a usage limit (it names a reset).
    Maybe<TurnError> LimitError(TaskSession session) =>
        LastTurnError(session)
            .Where(error => error.ResetsAt.HasValue)
            .Map(error => refutedResets.Contains(error.ResetsAt.Value) ? error with { IgnoreLift = true } : error);

    /// <summary>
    /// The session's last turn ended on an API error, so no Stop hook ran and no comment waiter can be alive for it
    /// (CommentWaker treats its waiter as lapsed).
    /// </summary>
    public bool EndedOnApiError(TaskSession session) => LastTurnError(session).HasValue;

    // The file's last TailBytes as lines. A tail that starts inside the file starts inside a line (maybe inside a
    // character), so that first piece is dropped: it is not a whole entry.
    static IReadOnlyList<string> Tail(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, stream.Length - TailBytes);
        stream.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        var lines = reader.ReadToEnd().Split('\n');
        return start > 0 ? lines.Skip(1).ToList() : lines;
    }

    // Shared for reading and writing, since nothing promises Claude Code has let go of the file. An unreadable file is
    // "not cut off": the session is resumed without the continue message rather than not at all.
    // `stoppedTurns` (StoppedTurns): a turn the Stop button ended counts as finished (ClaudeTranscript.WasCutOff), so a
    // resume does not tell the session to carry on with what Petre stopped (task e58a63c4).
    bool CutOff(TaskSession session, IReadOnlyCollection<string> stoppedTurns)
    {
        try
        {
            if (TranscriptOf(session).GetValueOrDefault() is not { } path) return false;
            using var stream = new FileStream(path,
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return ClaudeTranscript.WasCutOff(reader.ReadToEnd().Split('\n'), stoppedTurns);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // --- starting ---------------------------------------------------------------------------------------------------

    IObservable<Result<string>> Launched(TaskItem task, string folder, Result<string> launched, (DateTimeOffset At, WakeReason Reason) wake) =>
        launched
            .Bind(output => ClaudeAgents.ShortIdFromStart(output).ToResult($"Claude did not say which session it started: {output}"))
            .Tap(shortId => claims = claims.SetItem(shortId, new StartClaim(task.Id, folder) { Wake = Maybe.From(wake), At = scheduler.Now }))
            .TapError(_ => StartFailed(task.Id))
            .Match(shortId => Find(task.Id, shortId, folder), error => Observable.Return(Result.Failure<string>(error)));

    // Reads the list until it shows the session, and joins it to its task. Still claimed when it is not found in time,
    // so the poll joins it when it does appear (and the session's own hook may too).
    //
    // DESKBAR-REPORTS #32: a session listed with no process at the end of the wait, which has written no transcript, is not
    // "not listed": it waits on a question at its start (approving the project's MCP servers, say; WaitingAtStart). The
    // failure then says that (WaitingAtStart.StartedLine), and the claim stays, so the poll still joins it to the task
    // (Claim matches a listed row with or without a process), as before.
    IObservable<Result<string>> Find(Guid taskId, string shortId, string folder) =>
        // Not listed in time is no failure (LateListing): the claim joins the session when the list shows it, so the
        // line's marker tells ClaudeTaskActions to say it in the thread only, with no message box.
        Found(shortId, folder, FindAttempts,
                LateListing.Line(shortId, folder, FindAttempts * FindPause.TotalSeconds),
                WaitingAtStart.StartedLine(shortId, folder))
            // Deskbar task e0324eb0: a session waiting at its start puts the MCP servers' question on its task
            // (McpQuestions.AskHere), so it can be answered there without a terminal. The task comes from the start, not
            // from the claim: the poll usually joins the waiting row during the wait and takes the claim away (review).
            .Do(found =>
            {
                if (found.IsFailure && WaitingAtStart.Says(found.Error)) StartWaits?.Invoke(taskId, folder);
            })
            .Select(found => found.Bind(agent => JoinStarted(shortId, agent)));

    /// <summary>
    /// A task's start found its session waiting on a question at its start (WaitingAtStart): the task and the folder. The
    /// App asks the MCP servers' question on the task (McpQuestions.AskHere, Deskbar task e0324eb0). Called on the UI thread.
    /// </summary>
    public Action<Guid, string>? StartWaits { get; set; }

    // Reads the list until it shows the session named by `id` (its short id, or its full id: Matches takes either), a
    // pause between reads, about ten seconds in all. Shared by a task's start (Find) and the manager's (RunAndFind). Only
    // a row with a process (task 7e59e27c): a resumed manager's old row, listed with no pid until the resume comes up,
    // would otherwise be "found" on the first read and attached to.
    // Given up, the last read's row decides the words (GaveUpWaiting, Deskbar-reports #32): `waitingLine` for a recent row
    // with no process and no transcript, `notListed` otherwise (and always when `waitingLine` is null, as for the manager's
    // resume, whose session has a transcript). A list that cannot be read has no row.
    // `pause` is the wait between reads: FindPause unless given (the manager's late wait reads less often, ManagerLatePause).
    // `deadline`, when given, also ends the search: no read starts after it. The manager's late wait goes by it rather than
    // by a count, because on the slow machine it is for a read can take its whole ReadTimeout, and counted reads would then
    // hold the click three times as long as LateListing.HoldsFor (review of this change).
    IObservable<Result<ClaudeAgent>> Found(string id, string folder, int attemptsLeft, string notListed, string? waitingLine,
        TimeSpan? pause = null, DateTimeOffset? deadline = null) =>
        OffThread(() => cli.Run(AgentsArguments, null, ReadTimeout))
            .Select(read => read.Bind(ClaudeAgents.Parse).GetValueOrDefault(Array.Empty<ClaudeAgent>()))
            .SelectMany(list => list.TryFirst(agent => Matches(agent, id) && agent.HasProcess) is { HasValue: true } found
                ? Observable.Return(Result.Success(found.Value))
                : attemptsLeft > 1 && (deadline is null || scheduler.Now + (pause ?? FindPause) < deadline)
                    ? Observable.Timer(pause ?? FindPause, scheduler).SelectMany(_ => Found(id, folder, attemptsLeft - 1, notListed, waitingLine, pause, deadline))
                    : Observable.Return(Result.Failure<ClaudeAgent>(
                        GaveUpWaiting(list.TryFirst(agent => Matches(agent, id)), folder, notListed, waitingLine))));

    /// <summary>
    /// The manager session's start and resume (ManagerActions; docs/superpowers/specs/2026-11-25-manager-session-design.md):
    /// runs `claude` with <paramref name="arguments"/> in <paramref name="folder"/> and answers the session as the list
    /// shows it once it does. A start names its session by the short id `claude --bg` prints; a resume passes the
    /// <paramref name="sessionId"/> it woke, since what a resume prints is not the start's line. No task is claimed and
    /// none joined: the manager has no task of its own. A failure carries Claude's own words (an untrusted folder's
    /// reason, say). Called on the UI thread; the returned task completes there.
    /// </summary>
    /// <param name="launched">
    /// Told, off the UI thread, the moment `claude` returned having done what it was asked, before the list is read for
    /// the session (Deskbar task 9edfdc92: a resume's turn has begun by then, while the find can take seconds more).
    /// </param>
    public Task<Result<ClaudeAgent>> RunAndFind(IReadOnlyList<string> arguments, string folder, string? sessionId = null, Action? launched = null) =>
        RunAndFind(() => cli.Run(arguments, folder, LaunchTimeout), folder, sessionId, launched);

    /// <summary>
    /// RunAndFind for the resume of a task's session hosted here (HostedSessionActs): <paramref name="bare"/> goes through
    /// RunResume, so a session with no job here keeps its model (task 512f8981) and a cleared one its job (task 5d29f42c).
    /// </summary>
    public Task<Result<ClaudeAgent>> ResumeAndFind(IReadOnlyList<string> bare, TaskSession session, Action? launched = null) =>
        RunAndFind(() => RunResume(bare, session), session.Folder, session.Id, launched);

    Task<Result<ClaudeAgent>> RunAndFind(Func<Task<Result<string>>> run, string folder, string? sessionId, Action? launched) =>
        OffThread(run)
            .Do(result => { if (result.IsSuccess) launched?.Invoke(); })
            .SelectMany(ran => ran
                .Bind(output => sessionId is not null
                    ? Result.Success(sessionId)
                    : ClaudeAgents.ShortIdFromStart(output).ToResult($"Claude did not say which session it started: {output}"))
                // A START (no session id given) listed with no process and no transcript at the end is waiting on a question
                // (Deskbar-reports #32). A resume has its old transcript, so it keeps the old wording.
                .Match(id => sessionId is null
                        ? ManagerStartFound(id, folder)
                        : Found(id, folder, FindAttempts,
                            $"Claude started session {id}, but did not list it within {FindAttempts * FindPause.TotalSeconds:0} seconds, so no window was opened on it.",
                            null),
                    error => Observable.Return(Result.Failure<ClaudeAgent>(error))))
            // A fault the CLI did not turn into a Result is a failure like any other, never a dispatcher crash.
            .Catch((Exception e) => Observable.Return(Result.Failure<ClaudeAgent>(e.Message)))
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure<ClaudeAgent>(ClosedBeforeFound))
            .ToTask();

    // A MANAGER START CLAUDE CODE LISTS LATE (Deskbar task "would this be reported automatically?", 2026-12-14). On a busy
    // machine `claude --bg` printed the new manager's short id, so the session existed, but `claude agents --json` had not
    // listed it after the usual wait (FindAttempts reads, about twelve seconds). The click then showed a modal box, "Deskbar
    // could not open the manager session: Claude started session ..., but did not list it within 12 seconds", which said a
    // start that worked had failed, and opened no window once the session did show. A task's start stopped treating this
    // as a failure long ago (LateListing, task 2d7d202f); the manager's was left out because it has no task and no claim.
    //
    // So a manager start reads the list the usual way first, and when the session is simply not listed yet (not waiting on
    // a question at its start: that keeps WaitingAtStart.ManagerLine and its box, since it needs the user), it keeps
    // reading, ManagerLatePause apart, until LateListing.HoldsFor has passed since the start. Found then, it is answered
    // exactly as a prompt find is: ManagerActions stores it as today's manager and attaches when the click asked for a
    // window. The click's `pending` stays held all that while, so another click or a wake cannot start a second manager
    // beside the late one. Only after HoldsFor does the user hear about it, and the words say what the next click does
    // (ManagerStep.Claim takes over a session running in the manager folder).
    //
    // The late wait checks the waiting-at-start case once more at its end, with the same rule, because a session can be
    // listed with no process for the first time during it.
    IObservable<Result<ClaudeAgent>> ManagerStartFound(string id, string folder) => Observable.Defer(() =>
    {
        // The late wait ends HoldsFor after the search began, however long each read takes.
        var deadline = scheduler.Now + LateListing.HoldsFor;
        var notListedYet = $"Claude started session {id}, but did not list it within {FindAttempts * FindPause.TotalSeconds:0} seconds.";
        var waiting = WaitingAtStart.ManagerLine(id, folder);
        return Found(id, folder, FindAttempts, notListedYet, waiting)
            .SelectMany(first => first.IsFailure && first.Error == notListedYet
                ? Observable.Defer(() =>
                {
                    trace?.Invoke($"claude sessions: manager start {id} not listed after {FindAttempts * FindPause.TotalSeconds:0} s, still looking for up to {LateListing.HoldsFor.TotalMinutes:0} minutes");
                    return Found(id, folder, int.MaxValue, ManagerNotListedLine(id), waiting, ManagerLatePause, deadline);
                })
                : Observable.Return(first));
    });

    // The late wait's reads: one every ManagerLatePause until the deadline, LateListing.HoldsFor after the search began.
    // Five seconds apart, since each read runs `claude agents --json` on a machine that is already slow, and the window
    // coming a few seconds later than it could matters less than adding to its load.
    internal static readonly TimeSpan ManagerLatePause = TimeSpan.FromSeconds(5);

    // What the user is told when even the late wait did not find the manager's session. The session may still show later,
    // and the next click takes it over then (ManagerStep.Claim) rather than starting a second manager.
    static string ManagerNotListedLine(string id) =>
        $"Claude started session {id}, but Claude Code had not listed it after {LateListing.HoldsFor.TotalMinutes:0} minutes, so no window "
        + "was opened on it. A busy computer can cause this. Click Manager again in a while: once the session is listed, the click "
        + "opens it instead of starting another.";

    /// <summary>
    /// `claude agents --json` read now, for the manager's click, which must not decide on a list up to a poll old: a
    /// manager started a moment ago is not in the last poll yet, and resuming it would start a COPY. Also answers while
    /// the poll is off. A read that fails or cannot be parsed is a failure ("cannot tell"). Called on the UI thread; the
    /// returned task completes there.
    /// </summary>
    public Task<Result<IReadOnlyList<ClaudeAgent>>> ListNow() =>
        OffThread(() => cli.Run(AgentsArguments, null, ReadTimeout))
            .Select(read => read.Bind(ClaudeAgents.Parse))
            .Catch((Exception e) => Observable.Return(Result.Failure<IReadOnlyList<ClaudeAgent>>(e.Message)))
            .TakeUntil(stopping)
            .DefaultIfEmpty(Result.Failure<IReadOnlyList<ClaudeAgent>>("Deskbar closed before the sessions were read."))
            .ToTask();

    /// <summary>
    /// `claude respawn <id>` (Deskbar task e0324eb0): restarts a background session with the same session id and its
    /// original prompt. Used once the project's MCP servers are answered for a session that waited on that question at its
    /// start (McpQuestions, HostedSessionActs.AnswerStart): measured with CLI 2.1.346, the respawned session reads the new
    /// settings.local.json and runs at once. Called on the UI thread; the returned task completes there.
    /// </summary>
    public Task<Result> Respawn(string shortId) =>
        OffThread(() => cli.Run(["respawn", shortId], null, LaunchTimeout))
            .Select(run => run.Bind(_ => Result.Success()))
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .ToTask();

    static bool Matches(ClaudeAgent agent, string shortId) =>
        agent.ShortId.Map(id => id == shortId).GetValueOrDefault(false) || agent.SessionId.StartsWith(shortId, StringComparison.OrdinalIgnoreCase);

    // Every claimed session the list shows joins its task (the poll's half of Start).
    void Claim(IReadOnlyCollection<ClaudeAgent> listed) =>
        claims.Keys.ToList().ForEach(shortId => listed.TryFirst(agent => Matches(agent, shortId)).Tap(agent => JoinStarted(shortId, agent)));

    // Joins a started session to its task, once: a poll may have joined it already, and then the id is all that is left.
    Result<string> JoinStarted(string shortId, ClaudeAgent agent)
    {
        if (!claims.TryGetValue(shortId, out var claim)) return agent.SessionId;
        claims = claims.Remove(shortId);
        // A fresh start's session takes the task up (Join: In progress, Claude's); a resume's copy only comes back to it
        // (Rejoin keeps the status; StartClaim.Copy).
        var session = tasks.NewSession(agent.SessionId, claim.Folder);
        if (!claim.Copy) StartKnown(claim.TaskId, agent.SessionId);
        // The wake ledger's entry for a fresh start or a resume's copy, now that its session id is known (StartClaim.Wake).
        // Recorded whether or not the join below works: the session started and its turn runs either way, and a turn with
        // no entry would read as typed.
        claim.Wake.Tap(wake => recordWake(new WakeEntry(wake.At, agent.SessionId, Maybe.From(claim.TaskId), wake.Reason)));
        // The session's own `task join` came first and it stood down for the task's holder (Deskbar task dc117467,
        // TaskBoard.HandOver; review finding 5: on a busy machine the list can show a fresh start only after the session
        // has run its first commands). Recording it now would make it a second live session on the task it just left.
        if (tasks.Board.HandedOverOn(claim.TaskId, agent.SessionId))
        {
            trace?.Invoke($"claude sessions: started session {agent.SessionId} not joined: it stood down for the task's holder");
            return agent.SessionId;
        }
        // The task went under a batch while its start was on the way (TaskItem.Batch, task efab8102; review of the branch,
        // finding 5): the board refuses the join, and a session no task knows would be adopted as a task of its own. It
        // stands down for the batch's session instead, as a join onto the subtask would (TaskService.JoinOrHandOver).
        if (tasks.Board.BatchOf(claim.TaskId).HasValue)
            return tasks.JoinOrHandOver(claim.TaskId, session)
                .Map((Maybe<TaskService.HandedOver> _) => agent.SessionId)
                .TapError(e => trace?.Invoke($"claude sessions: started session {agent.SessionId} not joined: {e}"));
        return (claim.Copy ? tasks.Rejoin(claim.TaskId, session) : tasks.Join(claim.TaskId, session))
            .Map(() => agent.SessionId)
            .TapError(e => trace?.Invoke($"claude sessions: started session {agent.SessionId} not joined: {e}"));
    }

    // --- helpers ----------------------------------------------------------------------------------------------------

    // Not an entry its session left for another task (TaskSession.Moved, Deskbar task 7aeaa377): the busy pause, the limit
    // lines and the keeper's owed set read this, and each would otherwise act on, or write into, the task the session left.
    static Maybe<TaskSession> LatestSession(TaskItem task) => task.Sessions.Where(s => !s.Moved).OrderByDescending(s => s.Joined).TryFirst();

    Maybe<string> LatestSessionOf(Guid taskId) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId).Bind(LatestSession).Map(s => s.Id);

    // Runs `work` on `background` and brings its answer back onto `scheduler`, where the state lives.
    IObservable<T> OffThread<T>(Func<Task<T>> work) =>
        Observable.FromAsync(work).SubscribeOn(background).ObserveOn(scheduler);
}

/// <summary>
/// What the Compact button did (task 3cd6deba, ClaudeSessions.CompactSession): the conversation's size before and after
/// (none when Claude Code wrote no boundary: nothing to compact), and whether the session was resumed idle after it (it
/// was running) or left ended.
/// </summary>
public sealed record SessionCompaction(Maybe<(long Before, long After)> Sizes, bool Resumed);
