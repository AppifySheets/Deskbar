using System.Globalization;
using System.Collections.Immutable;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// PETRE'S COMMENT REACHES THE TASK'S CLAUDE SESSION, waking it if it is idle. Plan:
// docs/superpowers/plans/2026-11-24-comment-wakes-session.md, Task 5; the roads are CommentWake's (in Core), the inbox is
// CommentInbox's, and the waiter that reads it is claude-hold-hook.cmd (ClaudeSkill.WaitScript).
//
// For each of Petre's own comments (TaskService.Commented, which leaves out a session's comments, Deskbar's own lines and
// his command run from inside a session), on a task that has had a Claude session:
//
//   1. the latest `claude agents --json` (ClaudeSessions.Live, a replay of the last read; the first comment after a start
//      waits for the first read rather than guessing),
//   2. CommentWake.Plan picks the session and the road,
//   3. Inbox: the message is appended to its inbox file; its waiter wakes it, or its next turn's waiter finds it.
//      Resume: it is resumed with the message (ClaudeSessions.ResumeWith), and a resume refused because the list shows
//      it running after all falls back to the inbox, so the comment is never dropped.
//      StopThenResume: `claude stop`, which returns once the process is gone (measured 2026-11-23), then the same resume.
//      Nothing: one line of Deskbar's in the thread saying why.
//      FreshRun: a recurring task between runs with no session listed starts a run now (startRun, RecurringRunner.RunNow;
//      task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md), even one that never had a session.
//      StartNew: the user's own comment on a task none of whose sessions can be resumed starts a new session in the task's
//      folder (startNew, ClaudeTaskActions.StartForComment; Deskbar task b3da6664), which reads the thread first. So
//      does the reply on a GitHub thread the task asked on, picked up or filed (a watch nudge with MayStartNew, PR comment
//      watch), and the manager's comment (Deskbar-reports #168), each after it waited for a slot like Deskbar's other
//      messages.
//
// HELD FOR A SLOT (usage pacing step 3, section 4 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md). A message
// Deskbar wrote (anything not ByUser: a watch nudge, deploy check or notice, the manager's comment, a set-aside question to
// write afresh) that would START A TURN needs a free slot under the pace, as a resume does. Without one it waits HERE, in
// `held`, and goes when a slot frees (Released, on every list, in the keeper's order), through the same queue as
// everything else. It no longer goes into the inbox: an idle session with a live waiter reads its inbox at once and
// starts a turn, so the inbox was never a hold, and the pace would not have been a brake. A message for a busy session
// still goes into its inbox (its turn is already counted, and it reads it at its Stop), and so does one for a session
// held by the usage limit (A5: the keeper's resume after the reset reads it). "Busy" is the cap's rule, the hooks over the
// list (ClaudeRunning.InTurn), and a message held while its session was idle goes, free slot or not, once that session
// is in a turn again (Released; Deskbar-reports #20). The stalled ask is held like the rest (Deskbar
// task bb52a87a): it used to send its task straight back to Petre instead, unasked, and that is how 30 tasks with merged
// pull requests ended up under "Went quiet" on 2026-11-30. Which tasks have a message held is reported to TaskService
// (WaitingForSlot) on every change, so the stall rule takes them for waiting their turn rather than quiet, and the panel
// shows them under "Waiting for a slot". Held messages live in memory; closing Deskbar drops them, except a held comment,
// which the next start sends again (below). The stall rule's ask then comes again from the board.
// A held manager's comment says so in the thread once (SaysHeld, HeldLine, task de3fbdb6), so it never looks delivered. The
// manager's comment that relays the user's own words ("The user says:", ManagerSession.RelaysUser) is not held at all.
//
// ONE AT A TIME, THE USER'S OWN FIRST, AND KEPT ACROSS A RESTART (Deskbar task 42d9a932). Deliveries go one after another,
// but the next one is picked when its turn comes: the user's own act ahead of everything else (Queue, Next). A comment,
// the user's or the manager's, is written to comment-queue.json as it joins the queue and taken out once it has gone or
// given up (PendingComments, Park, Finished), and a start queues again whatever the last run left there (Replay).
// Deskbar's own messages are not written down: their senders send them again, or they are not worth a wake that late.
//
// A plain note (no session ever) is skipped without a word: Petre commenting on his own note is not asking Claude.
// The message is SessionBriefing.Commented, with pasted pictures' paths made absolute (TaskService.ExpandImages).
sealed class CommentWaker : IDisposable
{
    readonly TaskService tasks;
    readonly IObservable<IReadOnlyCollection<ClaudeAgent>> live;
    readonly Func<TaskSession, bool> hasTranscript;
    readonly Func<TaskSession, bool> endedOnApiError;
    readonly CommentInbox inbox;
    // ClaudeSessions.ResumeWith: the task, the session, the message, whether it carries --chrome, and the wake ledger's
    // reason, which ClaudeSessions records itself once the resume went out (it alone sees a compaction before it and a
    // copy started under a new id).
    readonly Func<Guid, TaskSession, string, bool, WakeReason, Task<Result>> resumeWith;
    readonly Func<string, Task<Result>> stop;
    // The stop for a comment posted with "Stop Claude's turn and send now" (task 060f6502, ClaudeSessions.StopForComment):
    // the task, the session and its short id. None, the plain `stop` above.
    readonly Func<Guid, TaskSession, string, Task<Result>> stopForComment;
    // The real Esc for a ticked comment (Deskbar task e139c2a4, ClaudeSessions.EscapeForComment): a hidden attach presses Esc
    // and types the words, so the session, its jobs and an attached terminal live on. None: never tried.
    readonly Func<Guid, TaskSession, string, Task<Result<(IClaudeKeyboard Keys, bool StoppedTurn)>>>? escapeForComment;
    readonly Action<string>? trace;
    // The task's id, and whether the user asked for the run himself (his comment), which starts it uncapped.
    readonly Func<Guid, bool, Result>? startRun;
    // A new session on a task whose sessions can no longer be resumed, for the user's own comment (WakePlan.StartNew,
    // Deskbar task b3da6664; ClaudeTaskActions.StartForComment in the App). None, such a comment says why in the thread,
    // as before. The flag is the delivery's ByUser, as startRun's: true for his comment, which starts uncapped (his act);
    // false for a watch nudge's reply on GitHub (PR comment watch, whole-branch review Important 2) and for the manager's
    // comment (Deskbar-reports #168), which start capped
    // (ClaudeTaskActions.StartForReply), so a hold or a running session on the task stops it and the wake ledger records
    // it as a start nobody clicked for (queued-start), not his click (user-start).
    // The third argument (Deskbar task 1a2af3a6) is called when a start that was accepted fails LATER (its folder gone or
    // untrusted, Claude Code missing, a capped start that waited in the queue and then failed). Only the reply's start
    // (StartForReply) calls it; the user's comment start keeps its own failure line in the thread and nothing more.
    readonly Func<TaskItem, bool, Action<string>, Result>? startNew;
    // Whether a comment's opening skill is one the task's sessions have (task 29bdd158); none, no comment asks for a skill.
    readonly Func<TaskItem, string, Task<bool>>? knowsSkill;
    // Whether such a skill is one Claude Code runs only when typed (ClaudeSkills.UserOnly; Deskbar-reports #13). None, never.
    readonly Func<TaskItem, string, bool>? userOnlySkill;
    readonly Func<TaskItem, string, Maybe<string>> skillFileOf;
    // Whether a session is stopped on a usage limit that has not reset (ClaudeSessions.HeldByLimit; A5 of the limit-resume
    // fix). None, no session is.
    readonly Func<TaskSession, bool> heldByLimit;
    // How many more of Deskbar's own starts or wakes may go now under the pace (ClaudeSessions.FreeSlotsNow; C3 of the
    // limit-resume fix, usage pacing step 3). None, always one: nothing is held.
    readonly Func<int> freeSlots;
    bool AtCap() => freeSlots() <= 0;

    // Why the usage holds Deskbar's own messages now, in the pace's words (ClaudeSessions.MessagesHeldByUsage, which asks
    // the usage alone in a busy spell; Deskbar task a70d8864): ReportHeld reads it to tell a message the usage holds from
    // one waiting for a slot. None, the usage does not hold them.
    readonly Func<Maybe<string>> messagesHeldByUsage;

    // Whether the pace is 0 (UsagePace's PaceDecision.Stops: the reserves, the usage watch's hold, the machine busy) rather
    // than merely full. ClaudeSessions.StopsAutomaticWork in the app.
    readonly Func<bool> paceStopped;

    // Whether a delivery goes without waiting for a slot under the pace: the manager's relay of the user's words always
    // (PastPace), a rebase nudge only while the pace is above 0 (PastFullPace, task ce120532).
    // A PRIORITY TASK'S MESSAGES SKIP THE PACE TOO (Deskbar task 861bbb5a, TaskItem.Priority): Petre marked the task so its
    // session would not wait for free resources or the usage reserve, so Deskbar's own messages to it go whatever the
    // pace, the machine-busy hold or the 85% reserve say, read when each one goes. priorityRuns (ClaudeSessions.PriorityRuns)
    // already says no under his own hold, a lost login and the last 5% of either usage window; his hold is checked here
    // again on its own road, and Claude's own limit keeps sending the message to the inbox (heldByLimit), as for any task.
    // A CARRY-ON THE OLD ACCOUNT'S LIMITS OWE goes past a full pace too (Deskbar task 7e9980b9, ClaudeSessions.CarriesPastPace,
    // which has the why). Read when it goes, not set on the nudge, so a carry-on already waiting here when the user
    // switches accounts goes as well, and each one counts the sessions the ones before it woke.
    bool SkipsPace(Delivery delivery) =>
        delivery.PastPace
        || (delivery.PastFullPace || delivery.Reason == WakeReason.ReserveResume && carriesPastPace(delivery.TaskId)) && !paceStopped()
        || priorityRuns(delivery.TaskId);
    // Whether a task's reserve carry-on skips a full pace now (above). None, no task's does.
    readonly Func<Guid, bool> carriesPastPace;
    // Whether a task is a priority task Deskbar may wake now (above). None, no task is.
    readonly Func<Guid, bool> priorityRuns;

    // THE BUSY MACHINE DOES NOT HOLD A FINISHED TASK OR A DEPLOY CHECK (Deskbar task c200edf4; UsagePace.BesideBusy has
    // the why). Petre, 2026-12-08: "for a finished task, it shouldn't be limited by resources. same for the version check".
    // Measured the night before: an iam.ge task with its pull request merged and deployed had a repository watch nudge wait
    // five minutes behind the machine-busy pace of 0, with 23 messages held. Such a delivery (PastBusy: the deploy checks
    // and notices; or any message to a task TaskService.Finished calls finished, read when it goes, so one held before the
    // merge goes too) is held only by the slots the usage would leave if the machine were calm (freeSlotsBesideBusy). The
    // usage reserve, the watch's hold, the usage limit's inbox rule and Petre's own hold still hold it. Outside a busy spell
    // those slots are freeSlots' own, so nothing here changes then.
    readonly Func<int> freeSlotsBesideBusy;
    readonly Func<Guid, bool> finished;
    bool PastBusy(Delivery delivery) => delivery.PastBusy || finished(delivery.TaskId);
    bool AtCapFor(Delivery delivery) => PastBusy(delivery) ? freeSlotsBesideBusy() <= 0 : AtCap();

    // A COLD SESSION'S WAKE WAITS PAST THE SETTING'S LINE (Deskbar task 7b445bda, Petre's pick "A: hold cold wakes past 85%",
    // 2026-12-11; UsagePace.ColdWakeHeld has the why and the measurements). ClaudeSessions.ColdWakeHeld in the app: why a
    // wake that would reload this session cold waits now, none when it may go. Asked only for Deskbar's own messages that
    // would start a turn (Deliver, Released): his comments, his Reevaluate presses and the manager's relay of his words
    // (PastPace) go as before, and a message into a turn already running wakes nothing, so it is not held either. None,
    // never.
    readonly Func<string, Maybe<string>> coldWakeHeld;

    // Why Deskbar's own delivery waits for being cold past the line, for the session its plan wakes; none when it goes.
    Maybe<string> HeldCold(Delivery delivery, Maybe<string> sessionId) =>
        // A priority task's (Deskbar task 861bbb5a, priorityRuns) is not held either: its mark says it runs to the last 5%.
        delivery.ByUser || delivery.PastPace || priorityRuns(delivery.TaskId) ? Maybe<string>.None : sessionId.Bind(coldWakeHeld);

    // The session a plan would wake (a resume, a stop and resume, or a live waiter's inbox); none for a new session, a
    // fresh run or nothing, which reload no conversation.
    static Maybe<string> WokenBy(WakePlan plan) =>
        plan switch
        {
            WakePlan.Resume(var session) => session.Id,
            WakePlan.StopThenResume(var session, _) => session.Id,
            WakePlan.Inbox(var sessionId) => sessionId,
            _ => Maybe<string>.None,
        };

    // The session a held message for this task would reach (CommentWake.Chosen), for Released, which has no plan yet.
    Maybe<string> ChosenSession(Guid taskId) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId)
            .Bind(task => CommentWake.Chosen(task.Sessions, hasTranscript, task.Comments))
            .Map(session => session.Id);
    // Whether Petre held the task by hand (ClaudeSessions.HeldByYou, `task hold`; task baf83d68). Deskbar's own messages
    // for such a task are held here whatever the slots say, and released only once the hold is gone; his own comment, and
    // the manager's relay of his words, still go and end the hold. None, no task is held.
    readonly Func<Guid, bool> heldByYou;
    // Ends that hold (ClaudeSessions.EndHold; review of PR 2 of task baf83d68) when his comment or the manager's relay of
    // his words goes to the task, so the hold does not outlast the very wake that ended it. None, nothing is ended.
    readonly Action<Guid> endHold;
    // Tells the cap a session's waiter is about to wake it (ClaudeSessions.NoteWoken). None, nothing is told.
    readonly Action<string> woke;
    // Whether Deskbar last resumed a session with --chrome (ClaudeSessions.RunsWithChrome; task 3c321bab). None, never.
    readonly Func<string, bool> runsWithChrome;
    // Whether a message waking this session would compact it first (ClaudeSessions.CompactsFirst, task 9368d342): a big
    // conversation gone cold. Such a session, listed idle in the background with a live waiter, is stopped and resumed with
    // the message (which compacts it first) instead of handed it by the waiter, which cannot compact. None, never.
    readonly Func<TaskSession, bool> compactFirst;
    // The wake ledger (WakeLog in the App, Deskbar task ec5efb52, section 1 of the usage watch design): every message this
    // waker puts in a session's inbox is recorded with its delivery's Reason as it lands (Into). A message that goes by a
    // resume is recorded by ClaudeSessions, which is handed the Reason. None, nothing is.
    readonly Action<WakeEntry> recordWake;
    // When each session's live waiter was last handed something (the Inbox road), so an @browser comment, or one that
    // would compact the session, right after does not stop the turn that message is starting (review item 1 of task
    // 3c321bab). UI thread only.
    ImmutableDictionary<string, DateTimeOffset> handed = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // How long after a hand-off to a live waiter a session counts as possibly busy, whatever the list says: the list is a
    // replay of a poll up to about 15 s old (ClaudeSessions.Poll), so its Busy can lag the turn the waiter just woke.
    static readonly TimeSpan HandedLately = TimeSpan.FromSeconds(60);
    readonly IDisposable subscription;

    // --- held, sent, read (Deskbar task 3fa342e8) ---------------------------------------------------------------------
    //
    // Petre: "no should send it and have session see it when the limits are back. each message i send should have a clear
    // indication for whether it's been sent and read by the session or not". Two parts here, the third (the marks on the
    // page) is ChatThread's.
    //
    // HELD UNTIL THE LIMITS ARE BACK. No to the reserve question (ReserveAsk) used to leave his comment in the box, unsent.
    // Now it is posted with the Held mark (TaskService.Comment's `held`), and its delivery carries WaitsForLimits: while
    // InReserve says usage is inside the reserve it waits in `held`, like Deskbar's own messages waiting for a slot, and
    // Released lets it go the first list after the reserve is over (not for a slot: it is his comment, which skips the pace
    // once it goes). Send now under it (TaskService.SendNow) takes the Held mark off and lets it go at once (SendHeld). A
    // restart keeps it held: the queue's file keeps its entry (Park), and Replay reads the mark again.
    //
    // SENT AND READ. Every road a comment takes says where it went, by the comment's id (TaskService.MarkComments, which
    // moves a mark only forward and only on his own comments):
    //   * into a session's inbox or mid-turn file (Into): Sent. Nobody has taken it yet.
    //   * by a resume that went out (Resumed), or a new session or run started for it: Read. The resume's prompt is the
    //     comment; a new session reads the thread first (ClaudeStart.CarryOn).
    //   * a Sent comment becomes Read once nothing waits in any of its task's sessions' inboxes or mid-turn files (Unread,
    //     on every list and before each new comment lands): the waiter claims the inbox by renaming it away, and the mail
    //     hook claims the mid-turn file the same way, each only to hand the words to the session at once. Deskbar has no
    //     callback from the waiter, which by design never calls back after it registers (CommentInbox's header), so the
    //     empty inbox is the witness. Words Deskbar took out itself (a stranded comment's retry, a stop and send) went by a
    //     resume, which marks them Read too.
    // Nothing else is marked: a comment on a task no session works on, one Nothing could deliver, or one of the manager's.

    // Whether usage is inside the reserve now (ClaudeSessions.InReserve in the App, the reserve the question asks about):
    // his held comment waits while it is. None, never: a held comment goes at once. A constructor argument, not an init
    // property: Replay runs in the constructor, before an initializer would have set it, and a held comment queued again
    // after a restart would go at once inside the reserve (CI caught it, Deskbar task 3fa342e8).
    readonly Func<bool> inReserve;
    bool InReserve() => inReserve();

    // Send now on held comments, by the delivery let go: merged into the one queue like Released.
    readonly System.Reactive.Subjects.Subject<Delivery> sentNow = new();

    // Whether his comment is still held on the board: Send now takes the mark off, so a delivery queued with WaitsForLimits
    // before that click goes on instead of waiting again.
    // Looked up on any task, not only the delivery's: a comment on a batch's subtask is delivered under the batch's id.
    bool StillHeld(Delivery delivery) =>
        delivery.CommentId.TryGetValue(out var commentId)
        && tasks.Board.Tasks.Any(t => t.Comments.Any(c => c.Id == commentId && c.Held));

    // Send now: a held delivery of that comment leaves `held` and goes through the queue at once. One still in the queue
    // needs nothing: its turn reads the mark, which is gone (StillHeld). One the waker holds nowhere (review of the
    // branch: a Released that ran while Claude tasks were off, a replay that dropped it) is queued afresh from the board,
    // so Send now never only takes the mark off and leaves the words undelivered.
    void SendHeld(Guid commentId)
    {
        var found = held.Where(h => h.CommentId.HasValue && h.CommentId.Value == commentId).ToList();
        if (found.Count == 0)
        {
            bool queued;
            lock (queueGate)
                queued = queuedByUser.Concat(queuedRest).Any(q => q.CommentId.HasValue && q.CommentId.Value == commentId);
            if (queued) return;
            tasks.Board.Tasks.TryFirst(t => t.Comments.Any(c => c.Id == commentId))
                .Tap(task =>
                {
                    trace?.Invoke($"comment waker: a held comment on {task.Id} the waker no longer had goes now, the user sent it");
                    sentNow.OnNext(CommentDelivery(task.Id, task.Comments.First(c => c.Id == commentId)) with { WaitsForLimits = false });
                });
            return;
        }
        held = held.RemoveRange(found);
        found.Where(h => h.HeldAs is { }).ToList().ForEach(h => heldSince = heldSince.Remove(h.HeldAs!.Value));
        ReportHeld();
        found.ForEach(h =>
        {
            trace?.Invoke($"comment waker: a held comment on {h.TaskId} goes now, the user sent it");
            sentNow.OnNext(h with { WaitsForLimits = false, HeldAs = null });
        });
    }

    // The comment a delivery carries, as a list for MarkComments; none for Deskbar's own messages. A "Stop and send" press
    // carries the comments it was pressed for (Delivery.Carries), so a resume marks them Read and the server's answer for
    // a hosted session marks them, and writes its stop line, as it does for a ticked comment (HostedActSender).
    static IReadOnlyCollection<Guid> CommentOf(Delivery delivery) =>
        delivery.CommentId.TryGetValue(out var commentId) ? [commentId] : delivery.Carries;

    // STOP AND SEND ON A WAITING COMMENT (Deskbar task 7db38826, TaskService.StopAndSend). His comments sit "sent, not
    // read yet" in the session's inbox or mid-turn file while a long turn runs; the press asks for what the tick under the
    // comment box does (STOP AND SEND, task 060f6502), after the fact. So it is a delivery with StopsTurn set, the user's
    // act, and it takes exactly the ticked comment's roads: a background session here is stopped (or restarted when idle)
    // and resumed with everything it had not read (UnreadAfterStop), and a hosted one has the stop carried out by its server
    // (HostedSessionActs.StopAndSend). A session Deskbar cannot stop (a VS Code or terminal window) gets the line saying
    // so (NotStoppable), and its words wait where they are.
    // The press's own words go after the unread ones (WithUnread) and are worded as his comment (SessionBriefing.Commented),
    // so the prompt opens as a comment's does whichever way it goes. They ask for the waiting messages, and stand alone when
    // nothing was left unread (the turn took them at a tool call while the stop ran), so a lone press still reads well.
    // Only the stop road, though (IsPress): anywhere else the press goes nowhere and says so, rather than adding its pointer
    // to the inbox or resuming a session with the pointer alone (DeliverOnce).
    // No CommentId: nothing new is kept in the queue's file (PendingComments), the comments it is about were already
    // delivered there, and a restart forgets a press, which is his to repeat.
    Delivery StopAndSendNow(Guid taskId) =>
        new(taskId, "a stop and send", task => SessionBriefing.Commented(task, StopAndSendWords))
        {
            ByUser = true,
            StopsTurn = true,
            MidTurn = true,
            Reason = WakeReason.UserComment,
            IsPress = true,
            Carries = tasks.Board.Tasks.Where(t => t.Id == taskId).SelectMany(t => t.Comments)
                .Where(TaskService.WaitsForClaude)
                .Select(c => c.Id).ToList(),
            Unsent = PressNotStoppedLine,
        };

    // Whether a comment is still his and marked "sent, not read yet" (a press's Carries, DeliverOnce).
    bool StillWaits(Guid commentId) =>
        tasks.Board.Tasks.SelectMany(t => t.Comments).Any(c => c.Id == commentId && TaskService.WaitsForClaude(c));

    // The thread's line for a press that found no turn to stop (DeliverOnce).
    internal const string PressNotStoppedLine =
        "Nothing was stopped: no session of this task runs in the background where Deskbar can stop it. Your messages wait for it as they were.";

    // The press's words to the session (StopAndSendNow), as his comment.
    internal const string StopAndSendWords =
        "(Stop and send) Read my messages on this task that you have not read yet, before anything else. "
        + "They are above; if none are, they are the latest of mine in the task's thread.";

    // Read: the comment went by a resume or a start that reads it at once; with it, whatever else of the task's was
    // waiting and has now been taken (Unread).
    void MarkRead(Guid taskId, Delivery delivery)
    {
        tasks.MarkComments(CommentOf(delivery), CommentMark.Read);
        Unread(taskId);
    }

    // A task's Sent comments become Read once none of its sessions has anything waiting in its inbox or mid-turn file (see
    // SENT AND READ above). A task with no Sent comment costs no file look.
    void Unread(Guid taskId) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId)
            .Map(task => task.Comments.Where(c => c.Delivery is { HasValue: true } d && d.Value.Mark == CommentMark.Sent).Select(c => c.Id).ToArray())
            .Where(sent => sent.Length > 0)
            // A hosted session's inbox is on the server, never here (step 5, part A): its comments stay Sent, as the server
            // answered, instead of turning Read for an inbox this PC cannot see. The server's rows say when that inbox is
            // empty, and HostedStarts.ReadOnServer marks them Read then (Deskbar task e27d08ab).
            .Where(_ => !ReadersOf(taskId).Any(session => session is { Hosted: true, IsLive: true } || inbox.Waiting(session.Id)))
            .Tap(sent => tasks.MarkComments(sent, CommentMark.Read));

    // The sessions whose inboxes a task's comments can wait in: its own, and its batch's when it is a batch's subtask (review
    // of the branch): such a comment goes to the batch's session (DeliverOnce), while the subtask's own sessions stood down,
    // so looking only at those would mark it read while it still waits in the batch session's inbox.
    IEnumerable<TaskSession> ReadersOf(Guid taskId) =>
        tasks.Board.Tasks.Where(t => t.Id == taskId).SelectMany(t => t.Sessions)
            .Concat(tasks.Board.BatchOf(taskId).Map(batch => batch.Sessions).GetValueOrDefault([]));

    // On every list: every open task with a Sent comment is looked at (Unread).
    void UnreadAll() =>
        tasks.Board.Tasks
            .Where(t => t.IsOpen && t.Comments.Any(c => c.Delivery is { HasValue: true } d && d.Value.Mark == CommentMark.Sent))
            .Select(t => t.Id)
            .ToList()
            .ForEach(Unread);

    /// <summary>
    /// Whether a session has not begun (ClaudeSessions.Unbegun, Deskbar-reports #32): it has no transcript at all. With "listed with no process" it makes a
    /// session waiting on a question at its start (WaitingAtStart.Of), for which CommentWake.Plan answers WaitsAtStart and
    /// nothing is started or resumed on the task. None by default, so no session waits and every road is as before.
    /// </summary>
    public Func<TaskSession, bool>? Unbegun { get; init; }

    /// <summary>
    /// A message found the task's session waiting on a question at its start (WakePlan.WaitsAtStart): the task and the
    /// session's folder. The App asks the MCP servers' question on the task (McpQuestions.AskHere, Deskbar task e0324eb0).
    /// </summary>
    public Action<Guid, string>? StartWaits { get; set; }

    /// <summary>
    /// The short id of a session Deskbar started for a task moments ago that Claude Code has not listed yet
    /// (ClaudeSessions.Unlisted, Deskbar task 2d7d202f): while one is coming and none of the task's sessions runs,
    /// CommentWake.Plan answers NotListedYet and nothing is started or resumed beside it. None by default, as before.
    /// </summary>
    public Func<Guid, Maybe<string>>? Unlisted { get; init; }

    /// <summary>
    /// Whether the paired server can take a message for this hosted session (HostedActSender.Takes, remote sessions step 5,
    /// part A): CommentWake.Plan then answers WakePlan.Server, and <see cref="ToServer"/> carries it. None, never: a hosted
    /// session's comment gets CommentWake.HostedNote, as before step 5.
    /// </summary>
    public Func<TaskSession, bool>? ToServerTakes { get; init; }

    /// <summary>
    /// Whether the paired server's latest rows say this hosted session of the task runs there (HostedStarts.Runs; Deskbar
    /// task 45474ac2): CommentWake.Plan then sends the message to it even when this PC no longer counts the entry live, as
    /// after the Stop button's stop and resume there, instead of starting a new session the server would ignore. None,
    /// never: only the live entry counts, as before.
    /// </summary>
    public Func<Guid, TaskSession, bool>? ServerRuns { get; init; }

    /// <summary>
    /// Sends a message to a hosted session's server (HostedActSender.Comment): the task, the session, the message as
    /// composed here, the user's comments it carries (marked once the server answers where they went), and last whether the
    /// user ticked "Stop Claude's turn and send now" (Delivery.StopsTurn, Deskbar task 65bc7021), which the server carries out.
    /// </summary>
    public Action<Guid, TaskSession, string, IReadOnlyCollection<Guid>, WakeReason, Maybe<TimeSpan>, bool, bool>? ToServer { get; init; }

    /// <summary>
    /// Whether the server's rows say this hosted session is busy in a turn (HostedStarts.Busy, part B). None, never: no
    /// message for a hosted session goes into its turn.
    /// </summary>
    public Func<string, bool>? ToServerInTurn { get; init; }

    /// <summary>
    /// Whether the task's session is being moved to another machine ("Restart on", server-first placement PR 3b,
    /// SessionMover.Moving): its messages wait until it runs there (review of PR 3b, finding 2). Sent meanwhile, a message
    /// would resume the session on the machine it left, or start a fresh one beside the resume. None, never.
    /// </summary>
    public Func<Guid, bool>? Moving { get; init; }

    /// <summary>
    /// Deskbar's own message went into the inbox of an idle session with a live waiter (Deskbar task 02a17107): the task,
    /// the session and the moment just before the hand-over, for ClaudeSessions.ExpectTurn, which says on the task when
    /// no turn follows. None, nothing watches it.
    /// </summary>
    public Action<Guid, string, DateTimeOffset>? HandedOver { get; init; }

    // How long ago a hosted session's running turn began, by its hooks here, when the server's rows say it is in one.
    Maybe<TimeSpan> HostedTurnAge(TaskSession session) =>
        ToServerInTurn?.Invoke(session.Id) == true && TurnRunning(session.Id) is { HasValue: true } began
            ? DateTimeOffset.UtcNow - began.Value
            : Maybe<TimeSpan>.None;

    // When the thread was last told each session waits at its start (WakePlan.WaitsAtStart), so a run of comments, or
    // Deskbar's own messages, does not write the same line each time. It is said again for a comment that arrives at least
    // WaitsLineEvery after the last time, so a user who comes back to a task that still waits is told it still does. UI
    // thread only, like `handed`. In memory only: after a restart of Deskbar the line may be said once more, which is harmless.
    ImmutableDictionary<string, DateTimeOffset> toldWaitsAtStart = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // How long after the last "waits at its start" line the next comment gets it again.
    static readonly TimeSpan WaitsLineEvery = TimeSpan.FromMinutes(10);

    // startRun: a run of a recurring task between runs, started now (RecurringRunner.RunNow in the App; task 0b78269e,
    // spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, "A run ends"). CommentWake.Plan answers FreshRun
    // for such a task when none of its sessions is listed, and the comment then starts a fresh run that reads the thread,
    // as "Wake now" does. Without one (tests that do not need it), such a comment starts nothing and the thread says so.
    //
    // knowsSkill (task 29bdd158, "add /skills support to comments"): whether a skill is one Claude Code lists where one of
    // the task's sessions works: the repo's, the user's or a plugin's, never a built-in command (SkillCatalog.Runs). Wider
    // than the comment box's "/" list, which shows the repo's own only (Deskbar-reports #22: a user skill typed by hand
    // went as plain words and ran only when the model chose to).
    // It is awaited, not read from what happens to be kept, so a comment pasted whole, posted before the list had loaded,
    // or sent through the pipe is judged the same way (the first ask in a folder takes about 3 s). A comment that opens
    // with such a skill ("/iam-logs mails 14 and 15") is delivered with the request to run it (SessionBriefing.Commented,
    // skill). Without one, for any other skill, or when the ask fails, the comment goes as plain words, as it always did.
    //
    // userOnlySkill (Deskbar-reports #13, Deskbar task 969cf0a2): whether that skill's file says Claude Code runs it only
    // when the user types it (ClaudeSkills.UserOnly). The user's own comment opening with such a skill goes as the session's
    // typed prompt, by a resume, instead of as a request its Skill tool would refuse (TYPED, below Deliver).
    //
    // skillFileOf (Deskbar-reports #22, Deskbar task 48275e6a): the file such a skill is written in. A session a resume
    // cannot reach (a terminal or VS Code window) is told to follow that file itself (SessionBriefing.Commented,
    // skillFile), since the user typed the command. None, or no file found: it is told the skill did not run, as before.
    public CommentWaker(TaskService tasks, Func<bool> enabled, IObservable<IReadOnlyCollection<ClaudeAgent>> live, Func<TaskSession, bool> hasTranscript,
        Func<TaskSession, bool> endedOnApiError, CommentInbox inbox, Func<Guid, TaskSession, string, bool, WakeReason, Task<Result>> resumeWith, Func<string, Task<Result>> stop,
        Action<string>? trace = null, Func<Guid, bool, Result>? startRun = null, Func<TaskItem, string, Task<bool>>? knowsSkill = null,
        Func<TaskSession, bool>? heldByLimit = null, Func<int>? freeSlots = null, Action<string>? woke = null,
        Func<string, bool>? runsWithChrome = null, Func<TaskSession, bool>? compactFirst = null, Action<WakeEntry>? recordWake = null,
        Func<Guid, bool>? heldByYou = null, Action<Guid>? endHold = null, Func<TaskItem, string, bool>? userOnlySkill = null,
        PendingComments? pending = null, Func<bool>? paceStopped = null, Func<TaskItem, string, Maybe<string>>? skillFileOf = null,
        Func<TaskItem, bool, Action<string>, Result>? startNew = null, Func<Guid, TaskSession, string, Task<Result>>? stopForComment = null,
        Func<int>? freeSlotsBesideBusy = null, Func<Guid, bool>? finished = null,
        Func<string, bool>? cardHeld = null, Func<string, DateTimeOffset, bool>? answeredOnCardSince = null,
        Func<bool>? inReserve = null, Func<Guid, bool>? priorityRuns = null, Func<string, Maybe<string>>? coldWakeHeld = null,
        PendingNudges? pendingNudges = null, Func<Maybe<string>>? messagesHeldByUsage = null,
        Func<Guid, TaskSession, string, Task<Result<(IClaudeKeyboard Keys, bool StoppedTurn)>>>? escapeForComment = null,
        Func<Guid, bool>? carriesPastPace = null)
    {
        // Deskbar task 7e9980b9 (SkipsPace). None: every reserve carry-on waits for a slot under the pace.
        this.carriesPastPace = carriesPastPace ?? (_ => false);
        // Deskbar task e139c2a4 (the real Esc in STOP AND SEND). None: every ticked comment takes `claude stop`.
        this.escapeForComment = escapeForComment;
        // Deskbar task a70d8864 (ReportHeld). None: the usage never holds the messages, so every held one waits for a slot.
        this.messagesHeldByUsage = messagesHeldByUsage ?? (() => Maybe<string>.None);
        this.inReserve = inReserve ?? (() => false);
        // Deskbar task 861bbb5a (SkipsPace). None: no task is a priority task, and every message waits its turn.
        this.priorityRuns = priorityRuns ?? (_ => false);
        // Deskbar task 7b445bda (HeldCold). None: no wake is ever held for being cold.
        this.coldWakeHeld = coldWakeHeld ?? (_ => Maybe<string>.None);
        // Deskbar task 6dd2fd82 (AnswersDialog). None: no card is ever held or answered, so his comment always stops a dialog.
        this.cardHeld = cardHeld ?? (_ => false);
        this.answeredOnCardSince = answeredOnCardSince ?? ((_, _) => false);
        // Deskbar task c200edf4 (PastBusy above). None: the same slots as freeSlots, and no task is finished.
        this.finished = finished ?? (_ => false);
        this.stopForComment = stopForComment ?? ((_, _, shortId) => stop(shortId));
        this.startNew = startNew;
        this.skillFileOf = skillFileOf ?? ((_, _) => Maybe<string>.None);
        this.paceStopped = paceStopped ?? (() => false);
        // The queue's file (Deskbar task 42d9a932): comments waiting for their turn survive a restart. None, they do not.
        this.pending = pending;
        // The watch nudges' file (Deskbar task 2d78c194), the same for Deskbar's own watch nudges.
        this.pendingNudges = pendingNudges;
        this.userOnlySkill = userOnlySkill;
        this.heldByYou = heldByYou ?? (_ => false);
        this.endHold = endHold ?? (_ => { });
        this.recordWake = recordWake ?? (_ => { });
        this.runsWithChrome = runsWithChrome ?? (_ => false);
        this.woke = woke ?? (_ => { });
        this.compactFirst = compactFirst ?? (_ => false);
        this.heldByLimit = heldByLimit ?? (_ => false);
        this.freeSlots = freeSlots ?? (() => 1);
        this.freeSlotsBesideBusy = freeSlotsBesideBusy ?? this.freeSlots;
        this.tasks = tasks;
        this.live = live;
        this.hasTranscript = hasTranscript;
        this.endedOnApiError = endedOnApiError;
        this.inbox = inbox;
        this.resumeWith = resumeWith;
        this.stop = stop;
        this.trace = trace;
        this.startRun = startRun;
        this.knowsSkill = knowsSkill;
        // One comment at a time, in order, each with the latest list (Take(1) of the replay).
        // Only while sessions keep their tasks (AppState.ClaudeTasksInEffect): otherwise there is no waiter and no list.
        // REEVALUATE (task 3dd07539) rides the same roads: a press of a task's Reevaluate button (TaskService.Reevaluations)
        // is delivered exactly as a comment is, with SessionBriefing.Reevaluate as its message, in the same one-at-a-time
        // queue, so a press and a comment never race each other into one session.
        // The skill a comment opens with counts only when Claude Code lists it where the task's sessions run (knowsSkill,
        // awaited in Deliver through Compose). Only a comment that opens with "/name" asks at all.
        // The user's own comment is his act (ByUser): it resumes its session whatever the limit says. The manager's comment
        // is not his: it waits in the inbox of a session held by the limit, like Deskbar's own messages (A5), and for a
        // slot under the pace, and the thread says so (SaysHeld). One that opens with "The user says:" relays his own words
        // (ManagerSession.RelaysUser, task de3fbdb6), so it skips the pace as his comment would (PastPace) and is recorded
        // as manager-relay, which the reserve stop leaves running. It is still not his act: a session stopped on a usage
        // limit gets it in its inbox (A5), where the keeper's resume after the reset reads it, and a refused resume is not
        // retried past the cap (Strand remembers only ByUser). The manager can fan one instruction out to many tasks.
        // Nor does it lift a task he held (task 7b445bda): it waits for the hold to go, as Deskbar's own messages do.
        // Each comment is written to the queue's file as it joins the queue (PendingComments, QUEUED AGAIN AFTER A RESTART
        // below), so a restart before its turn does not lose it.
        var comments = tasks.Commented.Select(commented => CommentDelivery(commented.TaskId, commented.Comment, commented.StopsTurn));
        var reevaluations = tasks.Reevaluations.Select(taskId => new Delivery(taskId, "a reevaluate request",
            // With the task's merge-is-enough repositories (Deskbar#1409), so the deployed step is skipped where the merge ends it.
            task => SessionBriefing.Reevaluate(task, tasks.MergeIsEnoughOf(task)))
        {
            // A press of Reevaluate is the user's click, so it is his act like his comment.
            ByUser = true,
            Reason = WakeReason.Reevaluate,
            // CommentWake's own words name a comment, which a press of Reevaluate is not.
            Unsent = "No session of this task can be resumed, so Claude was not asked to reevaluate it.",
        });
        // A STALLED TASK'S ASK (task 8710ac09) rides them too: a Claude task quiet for 15 minutes (TaskService.StalledNudges)
        // has its session asked whether it waits on Petre (SessionBriefing.StalledNudge), and only a session that does not
        // answer has its task handed to him (StalledTasks). When no session can be reached at all, nobody can answer, so
        // the task is handed to him at once (TaskService.NudgeUndelivered) instead of after the answer's five minutes.
        var stalled = tasks.StalledNudges.Select(taskId => new Delivery(taskId, "a stalled task's ask",
            task => SessionBriefing.StalledNudge(task, tasks.MergeIsEnoughOf(task), tasks.StalledAskOf(taskId)))
        {
            Unsent = "No session of this task could be reached to ask whether it waits on you, so it came to you.",
            Reason = WakeReason.StallAsk,
            Undelivered = () => tasks.NudgeUndelivered(taskId),
            // With no free slot under the pace it waits its turn like Deskbar's other messages (Deskbar task bb52a87a), once
            // per task, and is dropped when its turn comes if the session answered meanwhile or the task moved on.
            HeldOnce = "stalled",
            StillDue = () => tasks.StillAsked(taskId),
        });
        // A SET-ASIDE QUESTION WRITTEN AFRESH (task 0cac3082) rides them too: a session whose turn ended with its question
        // still set aside is asked to look at the facts and ask again (SessionBriefing.Regenerate) instead of having the old
        // text put back. When no session can be reached, the old question comes back to Petre at once
        // (TaskService.RegenerateUndelivered), so it is never left hidden.
        var regenerations = tasks.Regenerations.Select(taskId => new Delivery(taskId, "a request to write the question afresh", SessionBriefing.Regenerate)
        {
            Unsent = "No session of this task could be asked to write its question afresh, so the question came back as it was.",
            Reason = WakeReason.Regenerate,
            Undelivered = () => tasks.RegenerateUndelivered(taskId),
            // Dropped when it is no longer due (TaskService.IsRegenerating): the grace already put the old question back,
            // or the session asked or answered meanwhile, while this waited behind another delivery.
            StillDue = () => tasks.IsRegenerating(taskId),
            HeldOnce = "regenerate",
        });
        // A DEPLOY ANOTHER TASK REPORTED (task 43765c61, DeployNotices) rides them too: the session of a task whose merged
        // pull request may be in that deploy is asked to check and report it (SessionBriefing.DeployNotice). Deskbar
        // already wrote why in the thread (TaskService.MarkDeployed); a task no session can be reached on just keeps that line.
        var deploys = tasks.DeployNoticed.Select(notice => new Delivery(notice.TaskId, "a deploy notice",
            task => SessionBriefing.DeployNotice(task, notice))
        {
            Unsent = "No session of this task could be reached to tell it about that deploy.",
            Reason = WakeReason.DeployNotice,
            // Dropped when the task reported the deploy, finished or was put aside while this waited behind another delivery.
            StillDue = () => tasks.StillWaitsOnDeploy(notice),
            // A version check: the busy machine does not hold it (Deskbar task c200edf4).
            PastBusy = true,
        });
        // A NUDGE FROM DESKBAR'S REPOSITORY WATCH (task c8e6967d, RepoWatch) rides them too: GitHub cannot land the task's
        // pull request by itself (task cf33474c), it merged, or the runs on its merge commit finished. Quiet: it leaves no line in the
        // thread, delivered or not, because a minute-by-minute watch would otherwise fill every thread with its own news.
        // A kept nudge no session can take waits for one (WaitForSession, Deskbar task 5f6b6e46), and the thread says so once;
        // any other just misses it, and the stalled ask and the briefing's own rules still cover it.
        // Built by WatchDelivery below. A nudge worth keeping gets an id of its own and is written to watch-nudges.json as it
        // joins the queue (Deskbar task 2d78c194, PendingNudges), so a restart before it goes does not lose it.
        var watched = tasks.WatchNudges.Select(nudge => WatchDelivery(nudge, KeepsAcrossRestart(nudge) ? Guid.NewGuid() : Maybe<Guid>.None));
        // A QUESTION WAITING ON A DEPLOY (task 6a4104c0, DeployWaits) rides them too: on a schedule that backs off from 15
        // minutes to once a day, the idle session of a task waiting on the user for a deploy is woken to check whether its
        // change runs yet (SessionBriefing.DeployCheck). Quiet like the watch's nudges, since it comes back on a schedule
        // and a line per check would fill the thread. Dropped when the question was answered or the deploy reported while
        // it waited behind another delivery.
        var deployChecks = tasks.DeployChecks.Select(taskId => new Delivery(taskId, "a deploy check", SessionBriefing.DeployCheck)
        {
            Quiet = true,
            Reason = WakeReason.DeployCheck,
            StillDue = () => tasks.StillWaitsOnDeployCheck(taskId),
            // A version check: the busy machine does not hold it (Deskbar task c200edf4).
            PastBusy = true,
            // It comes back on a schedule: one held for a task is enough.
            HeldOnce = "deploy-check",
            // Review finding: a terminal or VS Code session whose waiter has lapsed only gets the inbox, nobody reads it
            // until the user types there, and every slot would add one more identical check. Skipped
            // instead; DeployWaits tries again after RetryAfter, and the user sees the question meanwhile.
            NotIntoLapsedInbox = true,
        });
        // A STRANDED COMMENT'S RETRY (task 777a8519, Strand below) rides them too, once its session can take it: every list
        // ClaudeSessions reads is looked at, and the retries join the same one-at-a-time queue.
        var retries = live.SelectMany(Retry);
        // Deskbar's own messages held for a slot go as slots free (usage pacing step 3, Released), on every list.
        var released = live.SelectMany(Released);
        // A typed comment whose session was busy goes once it is idle (Deskbar-reports #13, TypedDue), on every list.
        var typedRetries = live.SelectMany(TypedDue);
        // A user's comment its session took but never started a turn with is delivered again by a restart (task 9174d637,
        // NotPickedUp), on every list.
        var unpicked = live.SelectMany(NotPickedUp);
        // THE USER'S OWN GO FIRST (Deskbar task 42d9a932). Everything still goes one at a time (Concat), so no two
        // deliveries race into one session, but WHICH delivery goes next is chosen when the previous one has finished,
        // not when it arrived: each arrival only puts its delivery in `queued` (Queue) and adds one turn to the Concat,
        // and each turn takes the next delivery by Next's rule, the user's own act (his comment, his Reevaluate press, a
        // retry of his stranded comment) ahead of everything Deskbar or the manager wrote, oldest first within each.
        // Measured 2026-11-30: the manager fanned one instruction out to about forty tasks at 19:48:32, each delivery that
        // compacted its session took about 40 seconds, and the user's comment at 19:48:54 waited fourteenth in line until
        // a restart dropped it. One arrival, one turn, so every delivery still gets exactly one.
        subscription = comments.Merge(reevaluations).Merge(stalled).Merge(regenerations).Merge(deploys).Merge(watched).Merge(deployChecks)
            .Merge(retries).Merge(released).Merge(typedRetries).Merge(unpicked).Merge(replayed)
            // Messages a retired waiter left unread (Deskbar task 9beb03dc, Orphaned).
            .Merge(leftovers)
            // His held comment sent now (Deskbar task 3fa342e8, SendHeld).
            .Merge(sentNow)
            // "Stop and send" beside his waiting comment (Deskbar task 7db38826, StopAndSendNow).
            .Merge(tasks.StopsAndSends.Select(StopAndSendNow))
            .Where(_ => enabled())
            // A helper's session (Deskbar task 2cac9192, TaskItem.IsHelper) gets nothing Deskbar wrote on its own: no watch
            // nudge, stalled ask, deploy check or carry-on. Petre's own comment on it still goes, since that is him asking.
            .Where(delivery => delivery.ByUser || !tasks.Board.Tasks.Any(t => t.Id == delivery.TaskId && t.IsHelper))
            .Do(Queue)
            .Select(_ => Observable.Defer(() => Next() is not { } delivery
                ? Observable.Empty<System.Reactive.Unit>()
                // Counted as under way while it runs, so `--anyway` can say how many are ahead of it (Queued, below).
                : Turn(AtHome(live.Take(1), delivery).SelectMany(listed => Observable.FromAsync(() => Deliver(delivery, listed)))
                    // One delivery that throws must not end the waker for the rest of the run (final review, I5): it is
                    // traced, and the comments after it still go. With the top of its stack (task 80d999cf), so the next
                    // fault names where it happened rather than only what it was.
                    .Catch((Exception e) =>
                    {
                        trace?.Invoke($"comment waker: {delivery.What} on {delivery.TaskId} was not delivered: {e.Message} at {TopOf(e)}");
                        return Observable.Empty<System.Reactive.Unit>();
                    })
                    // Its turn is over: the comment leaves the queue's file (PendingComments), unless the turn parked it
                    // in memory to go later (Finished). On completion only, after the Catch, never on disposal: Deskbar
                    // closing mid-delivery (a resume under way, "Deskbar closed before the session was resumed") leaves it
                    // there to go again at the next start. AT LEAST ONCE, on purpose: that resume may already have
                    // launched `claude` with the comment, and then the session reads it twice, which costs far less than
                    // the comment the restart of 2026-11-30 dropped.
                    .Do(_ => { }, () => Finished(delivery)))))
            .Concat()
            .Subscribe(_ => { }, error =>
            {
                // A stopped waker delivers nothing more, and what it had queued stays queued (review of task baf83d68's
                // Queued): it reports no queue from now on, so `--anyway` does not count one that is no longer moving.
                stopped = true;
                trace?.Invoke($"comment waker: stopped by {error.Message}");
            });
        // HELD, SENT, READ (Deskbar task 3fa342e8, above): Send now lets a held comment go, and every list turns the Sent
        // comments whose inboxes were claimed into Read. Both on the UI thread, where the board's sources and `live` emit.
        marks = new System.Reactive.Disposables.CompositeDisposable(
            tasks.SentNow.Subscribe(SendHeld),
            // A task's page that shows a Sent comment waiting under its working line asks on its own 2-second poll (Deskbar
            // task a34f181d, TaskService.CheckRead), so the comment goes into the chat as Claude takes it, not up to a list later.
            tasks.ReadChecks.Subscribe(Unread),
            live.Subscribe(_ => UnreadAll(), error => trace?.Invoke($"comment waker: read marks stopped by {error.Message}")));
        Replay();
    }

    readonly IDisposable marks;

    // A WATCH NUDGE AS A DELIVERY (task c8e6967d), from the watch (TaskService.WatchNudges) or from the file after a restart
    // (Replay, Deskbar task 2d78c194). `nudgeId`: its entry in watch-nudges.json, None for one not kept (KeepsAcrossRestart).
    Delivery WatchDelivery(WatchNudge nudge, Maybe<Guid> nudgeId = default) => new(nudge.TaskId, "a watch nudge", task => SessionBriefing.WatchNudge(task, nudge.Text))
    {
        // Its entry in watch-nudges.json (PendingNudges), and the nudge itself to write there (Queue).
        NudgeId = nudgeId,
        Nudge = nudge,
        Quiet = true,
        // Watch-nudge, or limit-resume for the keeper's "carry on" (WatchNudge.Reason).
        Reason = nudge.Reason,
        // PR COMMENT WATCH: the issue watch's news on an asked, picked-up or filed thread (WatchNudge.StartsNew) starts a
        // new session when none is left to resume, instead of being just missed (DeliverOnce's startsNew). Like every
        // message of Deskbar's it is held for a slot first (StartsTurn counts StartNew), so that start is capped as a
        // queued one is.
        MayStartNew = nudge.StartsNew,
        // The same news held twice for one task is delivered once. A rebase nudge (WatchNudge.Rebase) is only held
        // behind the user's hold, and there one per task is enough: a later block at a new base head asks for the same
        // rebase, onto whatever the base is by the time it goes.
        // Keyed on its pull requests (WatchNudge.PullRequests), so another pull request's rebase is held beside it.
        HeldOnce = nudge.Rebase ? "watch-rebase:" + string.Join(",", nudge.PullRequests) : "watch:" + nudge.Text,
        // A PULL REQUEST GITHUB CANNOT LAND WAITS ON THE SESSION (Deskbar tasks ce120532, cf33474c; WatchNudge.Rebase): the rebase nudge
        // skips a full pace, but not a pace of 0 (PastFullPace). The usage limit's inbox rule still applies.
        // A red main's owner news goes the same way (WatchNudge.MainIsRed, task b2b6e226): every merge waits on its fix.
        PastFullPace = nudge.Rebase || nudge.MainIsRed,
        // The machine-busy pause (task c454d19a, WatchNudge.MidTurnOnly) rides the running turn and starts none, so it
        // takes no slot and goes into the mid-turn file, or nowhere.
        SlotTaken = nudge.SlotTaken || nudge.MidTurnOnly,
        MidTurn = nudge.MidTurnOnly,
        MidTurnOnly = nudge.MidTurnOnly,
        // Review finding (task c8e6967d): dropped when the task turned Done or was closed while this waited behind
        // another delivery. A nudge reaching a finished task resumes its session for nothing.
        // An issue's news (WatchNudge.ReachesDone, task 4c1efc97) still reaches a Done task.
        StillDue = () => tasks.Board.Tasks.Any(t => t.Id == nudge.TaskId && t is { IsOpen: true } && (t.Status != Deskbar.Core.Tasks.TaskStatus.Done || nudge.ReachesDone)
            // A reserve carry-on (WakeReason.ReserveResume) is due only while its task still carries the carry-on line
            // (task baf83d68, review of the hold-until-limits branch). A hold placed while it waited for a slot replaces
            // that line, and the hold's own carry-on comes later in other words: without this the old one, kept back by
            // the hold, went out beside the new one once the limits were back, so the session was told twice.
            && (nudge.Reason != WakeReason.ReserveResume || t.StatusLine.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal)))
            // A REBASE NUDGE IS DUE ONLY WHILE ONE OF ITS PULL REQUESTS IS STILL OPEN AND STILL BLOCKED (Deskbar task
            // cf33474c, RepoWatch.RebaseStillDue). It can wait here behind the user's hold or the usage limit while the
            // user merges the pull request, or while GitHub comes to say it can land it after all; #918 was rebased once
            // after it had merged. A nudge with no pull requests named (a test's, or an older sender's) is left alone.
            && (!nudge.Rebase || nudge.PullRequests.Count == 0 || Deskbar.Core.Tasks.RepoWatch.RebaseStillDue(tasks.Watch, nudge.PullRequests)),
    };

    // WHICH WATCH NUDGES OUTLIVE A RESTART (Deskbar task 2d78c194, PendingNudges): the watch's own news (WakeReason.WatchNudge:
    // the end of a followed merge's runs, an issue's news, a settled deploy question, a folded-in duplicate). None of it is
    // sent twice, so one lost to a restart is lost for good, and the session waits for it. Not kept:
    //   * a rebase nudge (WatchNudge.Rebase): the repository watch's memory starts empty after a restart, so its second
    //     poll (a block is told once two polls see it, Deskbar-reports #124) tells a pull request GitHub still cannot land
    //     again; kept as well, the session would be told twice.
    //   * a mid-turn-only nudge (the machine-busy pause): it speaks to a turn the restart has ended.
    //   * the keepers' carry-ons (limit-resume, reserve-resume, machine-busy-resume) and any nudge whose sender counted
    //     its slot (SlotTaken): their senders keep what they sent in memory and send it again after a restart (ReserveStop's
    //     "SENT AGAIN AFTER A RESTART", BusyPause's CarryOnLine, ClaudeSessions.NoteStopWakes), in other words, so a kept
    //     copy would not be caught by HeldOnce and the session would be told to carry on twice (review of the branch).
    // A repeating subtask's skipped time (WakeReason.RepeatSkipped, Deskbar-reports #118) is kept too: the parent hears of a
    // run's first skip only, and the folded line already on the subtask's thread stops a later skip from telling it again,
    // so a copy lost to a restart would never be sent at all.
    static bool KeepsAcrossRestart(WatchNudge nudge) =>
        nudge.Reason is WakeReason.WatchNudge or WakeReason.RepeatSkipped && !nudge.Rebase && !nudge.MidTurnOnly && !nudge.SlotTaken;

    // --- the queue: the user's own first (THE USER'S OWN GO FIRST, above) --------------------------------------------

    // Deliveries that have arrived and not yet had their turn, the user's own apart from the rest. Under `queueGate`:
    // arrivals come on the UI thread, while Next can run where the previous delivery finished (AtHome's comment).
    ImmutableQueue<Delivery> queuedByUser = ImmutableQueue<Delivery>.Empty;
    ImmutableQueue<Delivery> queuedRest = ImmutableQueue<Delivery>.Empty;
    readonly object queueGate = new();

    void Queue(Delivery delivery)
    {
        // Written down as it joins, so a restart before its turn does not lose it (PendingComments). Before it is queued,
        // so its turn cannot be over (and its entry removed) before the entry exists. A comment queued again after a
        // restart, or released from a hold, is already there, and keeps the moment it first joined (At), so it cannot
        // outlive KeptFor by being carried from start to start.
        if (delivery.CommentId.TryGetValue(out var commentId))
            pending?.Add(new PendingComments.Entry(delivery.TaskId, commentId, delivery.At.GetValueOrDefault(DateTimeOffset.UtcNow)));
        // A watch nudge worth keeping the same way, whole, in its own file (Deskbar task 2d78c194, PendingNudges).
        if (delivery.NudgeId.TryGetValue(out var nudgeId) && delivery.Nudge is { } nudge)
            pendingNudges?.Add(new PendingNudges.Entry(nudgeId, delivery.At.GetValueOrDefault(DateTimeOffset.UtcNow), nudge));
        lock (queueGate)
        {
            if (delivery.ByUser) queuedByUser = queuedByUser.Enqueue(delivery);
            else queuedRest = queuedRest.Enqueue(delivery);
        }
    }

    // COMMENTS PARKED IN MEMORY KEEP THEIR ENTRY (review of the branch). A turn can end with the comment still waiting
    // here rather than delivered: held for a slot under the pace (Hold), or a typed skill waiting for its session to go
    // idle (WaitTyped). Both lists live in memory, so their entry in the queue's file stays until the comment really goes
    // (its later turn, from Released or TypedDue, ends without parking it) or gives up (WaitTyped, TypedDue). Park marks
    // it during the turn; Finished, at the turn's end, keeps or removes the entry. Under `queueGate`.
    // A KEPT WATCH NUDGE (Deskbar task 2d78c194, NudgeId) is parked and finished exactly like a comment: held for a slot,
    // or behind the user's hold, it keeps its entry in watch-nudges.json until its later turn ends without parking it. The
    // two kinds of id share `parked`; each is a fresh Guid, so they cannot collide.
    ImmutableHashSet<Guid> parked = ImmutableHashSet<Guid>.Empty;

    // The id a delivery's entry is kept under, in either file: its comment's, else its watch nudge's, else none.
    static Maybe<Guid> KeptAs(Delivery delivery) => delivery.CommentId.HasValue ? delivery.CommentId : delivery.NudgeId;

    void Park(Delivery delivery) => KeptAs(delivery).Tap(id => { lock (queueGate) parked = parked.Add(id); });

    // Its turn is over: the entry leaves its file, unless the turn parked it to go later.
    void Finished(Delivery delivery) => KeptAs(delivery).Tap(id =>
    {
        bool kept;
        lock (queueGate)
        {
            kept = parked.Contains(id);
            parked = parked.Remove(id);
        }
        if (kept) return;
        Forget(delivery, id);
        // A HELD COMMENT WHOSE TURN ENDED WITHOUT GOING ON (Deskbar task 59ccae86, review of the branch). Every road that hands
        // it to a session moves the mark on (Sent or Read), and Hold parks it, so a comment still marked Held here took a
        // dead end: no session left to take it (WakePlan.Nothing), a batch with no session, a refused start, a failed inbox
        // write. Nothing holds it any more, so the mark comes off, as DeliverOnce already does for a task with no session.
        // Left on, the page would go on saying "held until the limits are back", and ReplayHeldOrphans would queue it again
        // at every start, writing the same dead end's line in the thread each time.
        if (delivery.CommentId.TryGetValue(out var commentId) && StillHeld(delivery)) OnHome(() => tasks.Unhold(commentId));
    });

    // Runs on the waker's home thread, the UI thread, which the board's changes need (they redraw WPF): at once when already
    // there or when there is no home (tests), else posted to it. Finished can run where the delivery's last await ended.
    void OnHome(Action act)
    {
        if (home is null || Environment.CurrentManagedThreadId == homeThread) act();
        else home.Post(_ => act(), null);
    }

    // A parked comment or nudge that gave up for good leaves its file.
    void GaveUp(Delivery delivery) => KeptAs(delivery).Tap(id => Forget(delivery, id));

    void Forget(Delivery delivery, Guid id)
    {
        if (delivery.CommentId.HasValue) pending?.Remove(id);
        else pendingNudges?.Remove(id);
    }

    // The delivery whose turn it is: the oldest of the user's own, else the oldest of the rest. None only if the queues are
    // empty, which one turn per arrival never leaves them at a turn.
    Delivery? Next()
    {
        lock (queueGate)
        {
            if (!queuedByUser.IsEmpty)
            {
                queuedByUser = queuedByUser.Dequeue(out var mine);
                return mine;
            }
            if (queuedRest.IsEmpty) return null;
            queuedRest = queuedRest.Dequeue(out var next);
            return next;
        }
    }

    // HOW MANY ARE AHEAD OF THE USER'S OWN REQUEST (task baf83d68). `task start <id> --anyway` asks a session to carry
    // on through TaskService.Reevaluate, which reaches this waker as the user's own delivery (ByUser) and joins the queue
    // synchronously, in Queue. Since the user's own go first (THE USER'S OWN GO FIRST, above), it waits only behind the
    // user's own queued before it and the one delivery under way, whoever's that is, never behind the manager's or
    // Deskbar's. On 2026-11-30 the manager's 24 starts showed "claude: ended" for minutes while their requests went through
    // one by one, each cold session compacted first, and the board could not say so; the reply of `--anyway` now can.
    int underWay;

    // Set once the waker has stopped on an error (the Subscribe above); Queued is then zero.
    volatile bool stopped;

    // One turn that has a delivery, counted as under way until it completes, fails or is disposed.
    IObservable<T> Turn<T>(IObservable<T> turn) => Observable.Defer(() =>
    {
        Interlocked.Increment(ref underWay);
        return turn.Finally(() => Interlocked.Decrement(ref underWay));
    });

    /// <summary>
    /// The user's own deliveries waiting for their turn plus the one delivery under way (see underWay): what a request of
    /// the user's that has just joined counts among, with everything it waits behind.
    /// </summary>
    public int Queued
    {
        get
        {
            if (stopped) return 0;
            lock (queueGate) return queuedByUser.Count() + Volatile.Read(ref underWay);
        }
    }

    // --- queued again after a restart (Deskbar task 42d9a932; PendingComments in Core has the measurement) -------------

    readonly PendingComments? pending;
    // The watch nudges' file (Deskbar task 2d78c194): kept nudges waiting for their turn survive a restart. None, they do not.
    readonly PendingNudges? pendingNudges;
    readonly System.Reactive.Subjects.Subject<Delivery> replayed = new();

    // At the start, every comment the last run queued and never finished with goes into the queue again, the user's own
    // first and each oldest first (the first one queued takes the first turn at once, before the rest are queued, so the
    // order is set here as well as by Next): the user's comment as his, the manager's as the manager's, worded as a fresh
    // delivery would be. It says nothing in the thread a second time: a held comment's line (SaysHeld) and a typed one's
    // (TypedSince, set to when it first joined) were written by the run that queued it. Dropped,
    // with a trace line, are one older than PendingComments.KeptFor, one whose task is gone or closed, and one whose comment
    // was deleted. Its turn comes once the first list of sessions is read (AtHome's `live.Take(1)`), as for any comment.
    void Replay()
    {
        ReplayComments();
        ReplayNudges();
    }

    void ReplayComments()
    {
        if (pending is null)
        {
            ReplayHeldOrphans(new HashSet<Guid>());
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var found = pending.Read()
            .Select(entry => (Entry: entry, Comment: tasks.Board.Tasks.FirstOrDefault(t => t.Id == entry.TaskId && t.IsOpen)?.Comments
                .FirstOrDefault(c => c.Id == entry.CommentId)))
            .ToList();
        // A comment of his still held until the limits are back (Deskbar task 3fa342e8, review) is never too old: the week's
        // reserve can hold it for days, and it shows Held on the task, so dropping it would leave a promise nobody keeps.
        var dropped = found.Where(f => f.Comment is null || now - f.Entry.At > PendingComments.KeptFor && !f.Comment.Held).ToList();
        dropped.ForEach(f =>
        {
            trace?.Invoke($"comment waker: a comment on {f.Entry.TaskId} queued before the restart is not sent again, "
                + (f.Comment is null ? "its task or comment is gone" : "it is more than a day old"));
            pending.Remove(f.Entry.CommentId);
        });
        found.Except(dropped)
            .OrderBy(f => f.Comment!.ByManager)
            .ThenBy(f => f.Entry.At)
            .Select(f => CommentDelivery(f.Entry.TaskId, f.Comment!) with { At = f.Entry.At, SaysHeld = false, TypedSince = f.Entry.At })
            .ToList()
            .ForEach(delivery =>
            {
                trace?.Invoke($"comment waker: a comment on {delivery.TaskId} queued before the restart goes again");
                replayed.OnNext(delivery);
            });
        // Only the ones replayed above: a dropped entry whose comment is held on another open task still counts as lost.
        ReplayHeldOrphans(found.Except(dropped).Select(f => f.Entry.CommentId).ToHashSet());
    }

    // A HELD COMMENT THE QUEUE'S FILE NEVER GOT (Deskbar task 59ccae86). The file is written when a delivery joins the queue
    // (Queue), but the Held mark is written earlier, with the comment itself (TaskService.Comment's `held`). On 2026-12-15 at
    // 22:41:56 the user answered No to the reserve question 19 ms after Deskbar had begun to shut down for an update: the
    // comment was saved with its Held mark, the delivery never joined the queue, and the next run's Replay, which read only
    // the file, did not know about it. The page went on saying "held until the limits are back" for two hours after the
    // limits were back, until Send now found nothing held ("the waker no longer had") and sent it.
    // So at the start every comment of his still marked Held on an open task, and not already replayed from the file
    // (`replayedIds`), is queued again from the board as well. The mark is the promise the page shows, so it is what
    // counts. Its delivery carries WaitsForLimits (CommentDelivery reads the mark), so it waits in `held` while usage is
    // inside the reserve and goes once it is out, as if it had never been lost. Never too old, for the same reason as a
    // held one from the file. Queue writes its entry to the file, so a later restart finds it the ordinary way.
    void ReplayHeldOrphans(IReadOnlySet<Guid> replayedIds) =>
        tasks.Board.Tasks
            .Where(t => t.IsOpen)
            .SelectMany(t => t.Comments.Where(c => c.Held && !replayedIds.Contains(c.Id)).Select(c => (Task: t, Comment: c)))
            .OrderBy(f => f.Comment.At)
            .Select(f => CommentDelivery(f.Task.Id, f.Comment) with { At = f.Comment.At, SaysHeld = false, TypedSince = f.Comment.At })
            .ToList()
            .ForEach(delivery =>
            {
                trace?.Invoke($"comment waker: a held comment on {delivery.TaskId} that was never queued goes into the queue, still held until the limits are back");
                replayed.OnNext(delivery);
            });

    // THE WATCH NUDGES A RESTART CUT OFF (Deskbar task 2d78c194, PendingNudges) go again after the comments, oldest first,
    // as the watch sent them (WatchDelivery, under the id they were kept as, so their turn takes the same entry out). Dropped,
    // with a trace line, are one older than PendingNudges.KeptFor and one whose task is gone or closed; a nudge whose task
    // turned Done meanwhile is dropped at its turn by StillDue, as before the restart. A nudge held for a slot is held again
    // at its turn if the pace still says so, and keeps its entry while it waits.
    void ReplayNudges()
    {
        if (pendingNudges is null) return;
        var now = DateTimeOffset.UtcNow;
        var entries = pendingNudges.Read();
        var dropped = entries
            .Where(e => now - e.At > PendingNudges.KeptFor || !tasks.Board.Tasks.Any(t => t.Id == e.Nudge.TaskId && t.IsOpen))
            .ToList();
        dropped.ForEach(e =>
        {
            trace?.Invoke($"comment waker: a watch nudge on {e.Nudge.TaskId} queued before the restart is not sent again, "
                + (now - e.At > PendingNudges.KeptFor ? "it is more than a day old" : "its task is gone or closed"));
            pendingNudges.Remove(e.Id);
        });
        entries.Except(dropped)
            .OrderBy(e => e.At)
            .Select(e => WatchDelivery(e.Nudge, e.Id) with { At = e.At })
            .ToList()
            .ForEach(delivery =>
            {
                trace?.Invoke($"comment waker: a watch nudge on {delivery.TaskId} queued before the restart goes again");
                replayed.OnNext(delivery);
            });
    }

    // A comment of the user's or the manager's as a delivery (TaskService.Commented, or Replay after a restart).
    // `stopsTurn`: the user ticked "Stop Claude's turn and send now" (task 060f6502, STOP AND SEND in DeliverOnce). A
    // replay after a restart never carries it: the turn it was meant to stop is over by then.
    // THE WORDS AS THEY ARE WHEN IT GOES (Deskbar task 3fa342e8, review): a comment held until the limits are back can wait
    // hours, and he may edit it meanwhile (Edit under his bubble). The words are read from the board when the delivery is
    // composed, so the edited text goes, as it would after a restart; a comment gone from the board keeps the words it had.
    Delivery CommentDelivery(Guid taskId, TaskComment comment, bool stopsTurn = false)
    {
        string Words() => tasks.Board.Tasks.SelectMany(t => t.Comments).FirstOrDefault(c => c.Id == comment.Id)?.Markdown ?? comment.Markdown;
        return CommentDeliveryOf(taskId, comment, stopsTurn, Words);
    }

    Delivery CommentDeliveryOf(Guid taskId, TaskComment comment, bool stopsTurn, Func<string> words) =>
        new(taskId, comment.ByManager ? "the manager's comment" : "a comment",
            task => SessionBriefing.Commented(task, tasks.ExpandImages(words()), comment.ByManager, related: tasks.RelatedSince(task.Id)))
        {
            CommentId = comment.Id,
            ByUser = !comment.ByManager,
            PastPace = comment.ByManager && ManagerSession.RelaysUser(comment.Markdown),
            SaysHeld = comment.ByManager,
            Reason = !comment.ByManager ? WakeReason.UserComment
                : ManagerSession.RelaysUser(comment.Markdown) ? WakeReason.ManagerRelay
                : WakeReason.ManagerComment,
            // A comment that mentions @browser wakes its session with --chrome (task 3c321bab, ClaudeMentions).
            Chrome = ClaudeMentions.WantsBrowser(comment.Markdown),
            // A comment reaches a session in the middle of a turn at its next tool call (task 7bd78518, MidTurn).
            MidTurn = true,
            StopsTurn = stopsTurn && !comment.ByManager,
            // Posted with No to the reserve question, or queued again after a restart while still held (Deskbar task 3fa342e8).
            WaitsForLimits = comment.Held,
            Compose = async task => SessionBriefing.Commented(task, tasks.ExpandImages(words()), comment.ByManager,
                await KnownSkill(task, words()), related: tasks.RelatedSince(task.Id)),
            // The user's own comment that opens with a skill Claude Code runs only when typed goes as the session's typed
            // prompt (TYPED, below Deliver; Deskbar-reports #13). Not the manager's: it is not the user typing, and the flag
            // is there to keep a model from starting the skill on its own.
            Typing = comment.ByManager ? null : async task => (await UserOnlySkill(task, words()))
                .Map(_ => SessionBriefing.Typed(tasks.ExpandImages(words()))),
            NotTyped = task => SessionBriefing.Commented(task, tasks.ExpandImages(words()),
                skill: ClaudeSkills.SkillOf(words().TrimStart()), userOnly: true,
                skillFile: ClaudeSkills.SkillOf(words().TrimStart()).Bind(name => SkillFileOf(task, name)),
                // The tasks linked as related since the session's last turn (Deskbar-reports #158).
                related: tasks.RelatedSince(task.Id)),
        };

    // EVERY DELIVERY RUNS ON THE THREAD THE WAKER WAS BUILT ON, Deskbar's UI thread (task 80d999cf). Deliver touches the
    // task board, whose changes redraw WPF, so it must run there. The sources emit on the UI thread, and Deliver's own
    // awaits come back to the dispatcher. What did not: `Observable.FromAsync(() => Deliver(...))` reports a Deliver that
    // really awaited (a resume, a stop, a skill lookup) through a ContinueWith on TaskScheduler.Current with no scheduler
    // of its own, which on the dispatcher is the thread pool (System.Reactive 7, StartAsync and ToObservable, read in the
    // decompiled source). Concat then subscribes the NEXT queued delivery on that pool thread, and `live` replays its last
    // list at once there, so Deliver started off the UI thread. A delivery that fails before its first await fails
    // synchronously, so the whole queue behind it went the same way in milliseconds. Measured 2026-11-30 at 15:04:36: right
    // after a reevaluate request resumed session 2280b891, the manager's six queued comments each failed with "The calling
    // thread must be STA" and were lost (7bd78518, 1009ec15, 643193f1 among them).
    //
    // So every delivery that comes up off the home thread is moved back to it before it starts. That is the ordinary
    // case for any delivery queued behind one that awaited, not a fault, and the trace line says so. A delivery already on
    // the home thread goes straight on with no extra hop, and a waker built with no synchronization context (some tests)
    // has nowhere to move back to.
    readonly SynchronizationContext? home = SynchronizationContext.Current;
    readonly int homeThread = Environment.CurrentManagedThreadId;

    IObservable<T> AtHome<T>(IObservable<T> source, Delivery delivery) =>
        Observable.Defer(() =>
        {
            if (home is null || Environment.CurrentManagedThreadId == homeThread) return source;
            trace?.Invoke($"comment waker: {delivery.What} on {delivery.TaskId} goes on the UI thread, queued behind a delivery "
                + $"that finished on thread {Environment.CurrentManagedThreadId}");
            return source.ObserveOn(home);
        });

    // The top three frames of an exception's stack, for the trace's line on a failed delivery.
    static string TopOf(Exception e) =>
        string.Join(" < ", (e.StackTrace ?? "").Split('\n').Select(frame => frame.Trim()).Where(frame => frame.Length > 0).Take(3));

    // What goes to a task's session: its task, what it is (for the trace) and its words, made from the task as it stands
    // when it is delivered.
    // Unsent, when set, is the thread's line in place of CommentWake's when no session can take it.
    // Undelivered, when set, runs when no session can take it, before the thread's line.
    // StillDue, when set, is asked just before delivery; false drops the delivery without a word.
    // Compose, when set, makes the words in place of Message where they need an await (a comment's skill, task 29bdd158).
    sealed record Delivery(Guid TaskId, string What, Func<TaskItem, string> Message)
    {
        // Why it is held for the reset rather than for a slot (task 7b445bda, HeldCold), set by Hold; null when it waits for
        // a slot, or is not held. Released re-checks only these against the line.
        public string? ColdReason { get; init; }
        public Func<TaskItem, Task<string>>? Compose { get; init; }
        public string? Unsent { get; init; }
        public Action? Undelivered { get; init; }
        public Func<bool>? StillDue { get; init; }
        // Quiet: when no session can take it, write no thread line (a watch nudge, task c8e6967d).
        public bool Quiet { get; init; }
        // NotIntoLapsedInbox: dropped, not appended, when the plan is the inbox of a session whose waiter has lapsed, or of
        // one that does not run (the deploy check, task 6a4104c0, which comes back on a schedule and would pile up there).
        public bool NotIntoLapsedInbox { get; init; }
        // ByUser: the user's own act (his comment, his Reevaluate press). Everything else is a message Deskbar wrote, which
        // never resumes a session held by the usage limit (A5 of the limit-resume fix): it goes to the inbox instead.
        public bool ByUser { get; init; }
        // PastPace: not the user's act, yet never held for a slot under the pace: the manager's comment relaying his own
        // words (task de3fbdb6, ManagerSession.RelaysUser). The usage limit's inbox rule (A5) still applies to it.
        public bool PastPace { get; init; }
        // PastFullPace: skips the pace only while the pace is above 0 and merely full (SkipsPace); a pace of 0 (the
        // reserve, the week's reserve, the usage watch's hold, the machine busy) holds it like any other message of
        // Deskbar's. The rebase nudge (task ce120532): woken inside the reserve, its session would be stopped by the
        // reserve stop on the next poll, maybe in the middle of its rebase (review finding).
        public bool PastFullPace { get; init; }
        // PastBusy: the machine-busy hold does not hold it (Deskbar task c200edf4, PastBusy above): it waits only for the
        // slots the usage would leave if the machine were calm. The deploy check and the deploy notice: a session reads a
        // version page, which does not load the machine. Messages to a finished task get the same without the flag.
        public bool PastBusy { get; init; }
        // SaysHeld: when held for a slot, one line in the thread says so (HeldLine). Only the manager's comment: the other
        // held messages are Quiet, or are often dropped unsent later (a regenerate request after its grace, a deploy notice
        // no longer due), and a line there would promise a delivery that never comes.
        public bool SaysHeld { get; init; }
        // Chrome: the comment mentions @browser (task 3c321bab, ClaudeMentions), so an idle background session is restarted
        // for it, and the resume that delivers it (a retry's too, Stranded.Chrome) carries --chrome, which gives the session
        // Claude in Chrome's tools. Later resumes by the keeper do not; a later @browser comment restarts it again.
        public bool Chrome { get; init; }
        // Retrying: set on a stranded comment's retry (Unstranded, task 777a8519), what Strand remembered, so a retry that
        // fails again keeps its first moment and counts one more attempt instead of starting over.
        public Stranded? Retrying { get; init; }
        // HeldOnce: a key for messages that say the same thing each time; while one with the same key waits for a slot on
        // the same task, another is not held beside it. Null: every one is held.
        public string? HeldOnce { get; init; }
        // SlotTaken: its sender already counted it against the cap (WatchNudge.SlotTaken), so it is never held.
        public bool SlotTaken { get; init; }
        // HeldAs: the place in the held queue of a message released and held again, so it keeps its turn.
        public long? HeldAs { get; init; }
        // MidTurn: a comment (the user's or the manager's) that, on the Inbox road to a session whose turn is running,
        // goes into its mid-turn file, which the mail hook hands over after the session's next tool call (task 7bd78518,
        // CommentInbox.DeliverNow, RemoteControl.ClaudeMail). Deskbar's own messages are written for a turn of their own
        // and keep waiting for the turn's end.
        public bool MidTurn { get; init; }
        // StopsTurn: the user's comment posted with "Stop Claude's turn and send now" ticked (task 060f6502). To a
        // background session in a turn, it goes by a stop and a resume, with everything still unread put before it (STOP
        // AND SEND in DeliverOnce), instead of waiting for the turn's next tool call or its end.
        public bool StopsTurn { get; init; }
        // WaitsForLimits: his comment posted with No to the reserve question (Deskbar task 3fa342e8, HELD UNTIL THE LIMITS ARE
        // BACK): held while usage is inside the reserve and the comment still carries its Held mark (StillHeld).
        public bool WaitsForLimits { get; init; }
        // ResumedLine: the thread's line once a resume with it went out, in place of the road's own (a comment not picked
        // up, Restart). Written only after the resume answered, so the thread never claims a restart that did not happen
        // (Deskbar task 6dd2fd82: the line said "Deskbar restarted the session" while the words sat in its inbox).
        public string? ResumedLine { get; init; }
        // Typing: when it gives words, they are the session's TYPED PROMPT (Deskbar-reports #13, TYPED below Deliver): the
        // delivery goes only by a resume, never into an inbox, where a waiter would hand them over as a hook's words and
        // no slash command runs. NotTyped: the words for a session a resume cannot reach (a terminal or VS Code window).
        // TypedSince: when a typed delivery first had to wait for its session to go idle, so the wait ends after TypedFor.
        public Func<TaskItem, Task<Maybe<string>>>? Typing { get; init; }
        public Func<TaskItem, string>? NotTyped { get; init; }
        public DateTimeOffset? TypedSince { get; init; }
        // TypedTries: how many of its resumes were refused, so a session that keeps refusing is not stopped all day.
        public int? TypedTries { get; init; }
        // CommentId: set on a comment of the user's or the manager's (CommentDelivery), whose place in the queue is written
        // to the queue's file until its turn is over, so a restart before then does not lose it (Deskbar task 42d9a932,
        // PendingComments). None on everything else, which its sender sends again or which is not worth it.
        public Maybe<Guid> CommentId { get; init; }
        // Carries: the comments a delivery without a CommentId of its own is about, for their marks (CommentOf): a "Stop
        // and send" press carries his comments still marked Sent (Deskbar task 7db38826, StopAndSendNow). Empty otherwise.
        public IReadOnlyCollection<Guid> Carries { get; init; } = [];
        // IsPress: a "Stop and send" press (StopAndSendNow), which only ever takes the stop road (DeliverOnce).
        public bool IsPress { get; init; }
        // At: when such a comment, or a kept watch nudge, first joined the queue, set only on one queued again after a restart.
        public Maybe<DateTimeOffset> At { get; init; }
        // NudgeId: set on a watch nudge worth keeping across a restart (Deskbar task 2d78c194, KeepsAcrossRestart): its entry
        // in watch-nudges.json (PendingNudges), parked and finished as a comment's is. Nudge: the nudge itself, written there.
        public Maybe<Guid> NudgeId { get; init; }
        public WatchNudge? Nudge { get; init; }
        // MidTurnOnly: only into a running turn's mid-turn file (WatchNudge.MidTurnOnly, the machine-busy pause); dropped
        // when the session is not in a turn, since it asks a working session to stop working and must not start a turn.
        public bool MidTurnOnly { get; init; }
        // MayStartNew: besides the user's own comment, this delivery may start a new session when none of the task's is
        // left to resume (WakePlan.StartNew). Only a watch nudge carrying WatchNudge.StartsNew (PR comment watch, spec
        // docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "The flow" steps 7 and 11): the reply on a thread
        // the session asked on, picked up or filed is what it ended its turn to wait for, often after it ended.
        public bool MayStartNew { get; init; }
        // Reason: what the wake ledger records when this is handed to a session (WakeLedger, Deskbar task ec5efb52).
        // Required, so a new kind of delivery cannot forget to say why it wakes a session.
        public required WakeReason Reason { get; init; }
    }

    // A message let go from the held queue stops counting as waiting for a slot once its delivery is over, whatever came of
    // it (Deskbar task bb52a87a, `releasing`): delivered, held again (then `held` counts it), dropped, or failed. The finally
    // runs on the UI thread, where Deliver's awaits come back.
    async Task<System.Reactive.Unit> Deliver(Delivery delivery, IReadOnlyCollection<ClaudeAgent> listed)
    {
        try { return await DeliverOnce(delivery, listed); }
        finally { Delivered(delivery); }
    }

    // The thread line for a comment on a subtask of a batch that has no session yet (DeliverOnce, task efab8102).
    internal const string BatchHasNoSessionLine =
        "This subtask belongs to a batch, whose own session builds it, and the batch has no session yet, so nothing read your comment. Start Claude on the batch, or move this task out of it.";

    async Task<System.Reactive.Unit> DeliverOnce(Delivery delivery, IReadOnlyCollection<ClaudeAgent> listed)
    {
        var taskId = delivery.TaskId;
        // A COMMENT ON A SUBTASK OF A BATCH GOES TO THE BATCH'S SESSION (TaskItem.Batch, Deskbar task efab8102). The subtask has
        // no session of its own (its sessions stood down for the batch, TaskBoard.SetParent), so below it would be a plain
        // note and the user's words would reach nobody; and only the batch's session builds it. The words are composed for
        // the subtask, so they still name it ("The user commented on task ..."), and go by the batch's roads: its inbox, or a
        // resume of its session. A skill only typing runs (Typing) is not typed into the batch's session, since it was not
        // typed there: it goes as words. Only a comment (the user's or the manager's, CommentDelivery) is carried; Deskbar's
        // own messages about the subtask are about a session it no longer has, and fall to the note rule below.
        // A "Stop and send" press (IsPress, Deskbar task 7db38826) is carried the same way: the comments it is about wait in
        // the batch session's inbox, so that is the session to stop.
        if ((delivery.CommentId.HasValue || delivery.IsPress) && tasks.Board.BatchOf(taskId) is { HasValue: true } batch
            && tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { } subtask)
        {
            // A batch with no session yet has nobody to take it (review of the branch, finding 4): said on the subtask, not
            // lost in silence, since the subtask cannot get a session of its own either.
            if (batch.Value.Sessions.Count == 0 && !batch.Value.IsBetweenRuns)
            {
                trace?.Invoke($"comment waker: {delivery.What} on {taskId} not sent, its batch {batch.Value.Id} has no session");
                if (!delivery.Quiet) tasks.Note(taskId, BatchHasNoSessionLine);
                return System.Reactive.Unit.Default;
            }
            trace?.Invoke($"comment waker: {delivery.What} on {taskId} goes to its batch {batch.Value.Id}");
            var composeForSubtask = delivery.Compose;
            return await DeliverOnce(delivery with
            {
                TaskId = batch.Value.Id,
                Message = _ => delivery.Message(subtask),
                Compose = composeForSubtask is null ? null : _ => composeForSubtask(subtask),
                Typing = null,
                NotTyped = null,
            }, listed);
        }
        // A recurring task between runs passes even with no session at all (task 0b78269e): one that has never run has
        // none, and the comment still starts its first run (FreshRun below). Any other task without a session is a plain
        // note, which has nothing to wake.
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is not { } task || (task.Sessions.Count == 0 && !task.IsBetweenRuns))
        {
            // His held comment on a task no session can take any more (Deskbar task 3fa342e8, review): nothing will send it,
            // so it does not go on saying it waits for the limits.
            if (StillHeld(delivery)) delivery.CommentId.Tap(commentId => tasks.Unhold(commentId));
            // A kept watch nudge released after the task's last session left it (WaitForSession; review of the branch)
            // waits for the next session that joins, as the thread said it would, instead of being dropped here. Only one
            // that waited before (At: released, or replayed after a restart); fresh news for a task that never had a session
            // is a plain note's, with nobody to wake, as before.
            if (delivery.NudgeId.HasValue && delivery.At.HasValue && (delivery.StillDue?.Invoke() ?? true)
                && tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { } sessionlessTask)
                WaitForSession(sessionlessTask, delivery, "the task has no session");
            // The other side finished and the task has no session to tell (Deskbar task f1539add): it goes to its user.
            FinishedWithoutSession(delivery, "the task has no session");
            return System.Reactive.Unit.Default;
        }
        // A delivery that waited in the queue can be moot by now (StillDue, set by the regenerate request only).
        if (delivery.StillDue is { } due && !due())
        {
            trace?.Invoke($"comment waker: {delivery.What} on {taskId} dropped, no longer due");
            return System.Reactive.Unit.Default;
        }
        // WAITS FOR A MOVE (server-first placement PR 3b, Moving): nothing is planned for a session on its way to another
        // machine. The thread says so once, and Released lets the message go once the session runs there.
        if (Moving?.Invoke(taskId) == true)
        {
            // The same nudge once (HeldOnce, as Hold does): a sender that sends again on a schedule must not pile up copies.
            if (delivery.HeldOnce is { } once && movingHeld.Any(h => h.TaskId == taskId && h.HeldOnce == once))
            {
                trace?.Invoke($"comment waker: {delivery.What} on {taskId} not held again, the same one waits for the move");
                return System.Reactive.Unit.Default;
            }
            trace?.Invoke($"comment waker: {delivery.What} on {taskId} waits, the task's session is moving to another machine");
            movingHeld = movingHeld.Add(delivery);
            Park(delivery);
            if (!delivery.Quiet) tasks.Note(taskId, MovingLine(delivery.What));
            return System.Reactive.Unit.Default;
        }
        // HELD UNTIL THE LIMITS ARE BACK (Deskbar task 3fa342e8, above): his comment posted with No to the reserve question
        // waits while usage is inside the reserve, before anything else is planned for it. Released lets it go once the
        // reserve is over, and Send now (SendHeld, or the mark gone, StillHeld) at once.
        if (delivery.WaitsForLimits && StillHeld(delivery) && InReserve())
        {
            trace?.Invoke($"comment waker: {delivery.What} on {taskId} waits until usage is out of the reserve, the user said no to sending it now");
            Hold(delivery);
            return System.Reactive.Unit.Default;
        }
        // A typed comment's words are the comment itself, and only a resume carries them (TYPED, below Deliver).
        var typed = delivery.Typing is { } typing ? await typing(task) : Maybe<string>.None;
        var message = typed.HasValue ? typed.Value : delivery.Compose is { } compose ? await compose(task) : delivery.Message(task);
        // A stranded comment's retry whose inbox another reader emptied first has nothing left to carry (Unstranded).
        if (message.Trim().Length == 0) return System.Reactive.Unit.Default;
        // A WAITER CAN BE GONE WHILE ITS GEN FILE SAYS IT IS ALIVE (task daeaa26c). A turn that ends on an API error, the
        // usage limit above all, runs no Stop hook, so no waiter is started after it, and the one before it may be the
        // very waiter whose comment woke the session for that turn. The gen file still names that waiter, good for a
        // month, so the comment went into an inbox nobody read (session 152ba85d, 2026-11-26: two of the manager's
        // comments waited there for an hour, until Petre typed in its window). So a session whose last turn ended on an
        // API error counts as lapsed: a background one is stopped and resumed with the comment, and anything else gets
        // the inbox as before. Woken before a usage limit resets, the turn hits the limit again, but the comment is then
        // in the conversation, and the keeper resumes the session once the limit resets (SessionKeeper's header).
        bool Lapsed(string sessionId) =>
            inbox.Lapsed(sessionId) || task.Sessions.Any(session => session.Id == sessionId && endedOnApiError(session));
        // A5 of the limit-resume fix (2026-11-28): a message of Deskbar's for a session stopped on a usage limit that has not
        // reset goes to its inbox, never through a stop and resume, which only hit the limit again and wrote "Resumed..." and
        // "Stopped on the usage limit" on the task every time. The keeper's resume after the reset reads it at its first Stop.
        // C3 put Deskbar's messages in the inbox at the cap too; since usage pacing step 3 they wait for a slot here
        // instead (HELD FOR A SLOT in the header), below, once the plan says whether the message would start a turn.
        bool ToInbox(TaskSession session) => !delivery.ByUser && heldByLimit(session);
        // A typed comment restarts an idle background session as an @browser comment does (CommentWake's `chrome`): only a
        // resume can carry a typed prompt.
        // Only the user's own comment may start a new session when none is left to resume (WakePlan.StartNew, task
        // b3da6664): not his Reevaluate press, not any of Deskbar's own messages.
        // THE MANAGER'S COMMENT MAY TOO (Deskbar-reports #168, the user's choice). The timed sweep and the inspector's
        // findings (MergedUnfinished, say) reach a went-quiet task as the manager's comment. On a task whose only session
        // ended, here or on the paired server after it dropped its record, that comment got "was not sent" in the thread,
        // the manager never learned it, and the same finding came back every 24 hours to the same end. Now it starts a new
        // session there, which reads the thread, comment included, and carries on. It starts CAPPED (ByUser is false for
        // the manager's comment, so ClaudeTaskActions.StartForReply): a hold or a session already on the task refuses it,
        // and the wake ledger does not count it as the user's click. Its relay of the user's own words (ManagerRelay) counts
        // as well: those are words the user meant for the task.
        // NOT ON A SETTLED OR SNOOZED TASK (review of the branch): the manager's own "any news?" on a task that is Done,
        // waits on others, or that the user snoozed would start a whole session that only reads the thread to stop again.
        // Such a task keeps the old "was not sent" line. A relay is the user's words, and goes whatever the status.
        // Nor while a session joined the task only moments ago (review): a start's `launching` guard ends at the join, but the
        // new session's transcript may not be written yet (ClaudeSessions.TranscriptOf caches no miss) and the list it is
        // judged by is up to a poll old, so a second comment in that gap would start a second session. Such a comment then
        // gets the old line instead, and the session that just joined reads the thread anyway.
        // PR COMMENT WATCH: a watch nudge with MayStartNew (the reply on a thread the session asked on, picked up or filed)
        // may start one too, through the same start and under the same two guards.
        var startsNew = startNew is not null
            && (delivery.Reason is WakeReason.UserComment or WakeReason.ManagerRelay || delivery.MayStartNew
                || (delivery.Reason == WakeReason.ManagerComment && !task.Status.IsSettled() && !task.IsSnoozed))
            // Not one that moved on to another task (Deskbar task 3dba7cb0, review finding 2): it will never read this thread.
            && !task.Sessions.Any(session => !session.Moved && tasks.Now - session.Joined < JustJoined);
        // Unbegun (Deskbar-reports #32): a session of the task waiting on a question at its start makes the plan WaitsAtStart.
        // Unlisted (task 2d7d202f): a session started moments ago and not listed yet makes the plan NotListedYet.
        var planned = Restrained(CommentWake.Plan(task, listed.ToList(), hasTranscript, Lapsed, ToInbox, delivery.Chrome || typed.HasValue, compactFirst, startsNew, Unbegun, tasks.Now,
                Unlisted?.Invoke(task.Id) ?? Maybe<string>.None, ToServerTakes,
                ServerRuns is { } runs ? session => runs(task.Id, session) : null,
                // A session busy only on its own job may be stopped over it, once its Stop hook says the turn ended (Deskbar
                // task 7137cf83, CommentWake.PlanFor's overJob).
                id => ClaudeRunning.TurnEndedByHook(id, tasks.TurnsStarted, tasks.TurnsEnded)),
            delivery, Lapsed, typed.HasValue);
        // STOP AND SEND (task 060f6502): only a plan StopAndSend itself turned takes its road below, never one CommentWake
        // made a StopThenResume already (a lapsed waiter, a row with no process, @browser, compact first): those are not
        // a turn being stopped, and keep their own road even when the box was ticked (review of the branch, finding 2).
        var plan = StopAndSend(delivery, task, listed, planned);
        var stopsTurn = !ReferenceEquals(plan, planned);
        // Stopped because the session waits on a dialog nobody can answer in the background (Deskbar task 6dd2fd82): its
        // prompt and the thread say so, rather than that the user cut a turn short.
        var underDialog = stopsTurn && plan is WakePlan.StopThenResume(var stoppedSession, _)
            && listed.Any(agent => agent.SessionId == stoppedSession.Id && AnswersDialog(delivery, agent));
        if (delivery.StopsTurn && !stopsTurn) NotStoppable(taskId, planned, listed);
        // A "STOP AND SEND" PRESS ONLY EVER STOPS (Deskbar task 7db38826, review of the branch, findings 3 to 5). Its own
        // words are only a pointer to the comments already waiting, so on any road but the stop they would add a message
        // to the inbox per press, or resume or start a session with the pointer alone and mark the waiting comments read
        // while their words still sit in the old inbox. So a press that does not stop goes nowhere and says why, unless
        // NotStoppable just did. A hosted session's press goes to its server, which stops it or leaves it in the inbox.
        // And a press whose comments were all read meanwhile (a double click, a press that waited in the queue) stops
        // nothing: the turn already took them.
        if (delivery.IsPress && !delivery.Carries.Any(StillWaits))
        {
            trace?.Invoke($"comment waker: a stop and send on {taskId} found nothing waiting any more");
            return System.Reactive.Unit.Default;
        }
        if (delivery.IsPress && !stopsTurn && plan is not WakePlan.Server)
        {
            trace?.Invoke($"comment waker: a stop and send on {taskId} had no turn to stop ({plan.GetType().Name})");
            if (!(planned is WakePlan.Inbox(var shown) && listed.Any(agent => agent.SessionId == shown && agent is { Background: false, HasProcess: true } && InTurn(agent))))
                tasks.Note(taskId, PressNotStoppedLine);
            return System.Reactive.Unit.Default;
        }
        // THE MACHINE-BUSY PAUSE (task c454d19a, MidTurnOnly): only into a running turn, the way a comment reaches one (the
        // Inbox case below, with a live waiter and a turn running). A session whose turn ended meanwhile is not woken to be
        // told to wait: the message is dropped, and BusyPause has nothing to carry on for it either.
        // A hosted session's turn is the server's rows' word (ToServerInTurn) and its hooks' here (TurnRunning): the pause goes
        // to the server for the turn it is in (part B), and the server refuses it if that turn has ended meanwhile.
        if (delivery.MidTurnOnly
            && !(plan is WakePlan.Inbox(var midTurnSession) && !Lapsed(midTurnSession)
                && listed.Any(agent => agent.SessionId == midTurnSession && agent.HasProcess)
                && MidTurnSince(midTurnSession, listed).HasValue)
            && !(plan is WakePlan.Server(var hostedInTurn) && HostedTurnAge(hostedInTurn).HasValue))
        {
            trace?.Invoke($"comment waker: {delivery.What} on {taskId} dropped, its session is not in a turn");
            return System.Reactive.Unit.Default;
        }
        // HELD BY HAND (task baf83d68, `task hold`): Deskbar's own message for a task Petre held waits here whatever the
        // slots say, even one whose sender counted its slot (SlotTaken): the hold means nothing of Deskbar's wakes it.
        // Released (below) skips it until the hold is gone. His own comment goes on.
        // THE MANAGER'S RELAY WAITS TOO (task 7b445bda, his "ask me first" on 2026-12-01). It used to go on and lift the
        // hold as his comment does. On 2026-11-30 at 23:20 the manager held a task at his word and, two seconds later,
        // posted his "stop" words on it as a relay, which lifted the very hold it had just put on. Now only his own
        // comment or Start anyway lifts a hold; the relay waits here, says so in the thread (HeldByYouLine), and goes once
        // the hold is gone (Released lets a relay go without waiting for a slot, as it skips the pace).
        if (!delivery.ByUser && heldByYou(taskId))
        {
            trace?.Invoke($"comment waker: {delivery.What} on {taskId} waits, the task is held by the user");
            // A manager's comment says so in the thread, in the hold's own words rather than the pace's (HeldByYouLine).
            if (delivery.SaysHeld && delivery.HeldAs is null) tasks.Note(taskId, HeldByYouLine(delivery.What));
            Hold(delivery with { SaysHeld = false });
            return System.Reactive.Unit.Default;
        }
        // HIS ROAD ENDS HIS HOLD (review of PR 2): the hold's note promises that his comment carries the task on, and it
        // does go through above; the hold's line goes with it here, as it goes, and not only when a later poll happens to
        // see the session in its turn (ReserveStop's ClearLine, which a short turn between two polls slips past).
        // Only his own road: the manager's relay no longer lifts it (above).
        if (delivery.ByUser && heldByYou(taskId)) endHold(taskId);
        // A finished task's message and a deploy check wait only for the slots beside the busy machine (AtCapFor, PastBusy).
        if (!delivery.ByUser && !SkipsPace(delivery) && !delivery.SlotTaken && AtCapFor(delivery) && StartsTurn(plan, listed, Lapsed))
        {
            Hold(delivery);
            return System.Reactive.Unit.Default;
        }
        // A COLD SESSION'S WAKE WAITS PAST THE SETTING'S LINE (task 7b445bda, coldWakeHeld above), free slot or not, even one
        // whose sender counted its slot (SlotTaken): a slot says nothing about what the wake costs. Held like one waiting for
        // a slot; Released lets it go once the window has reset below the line, or the session was woken warm meanwhile.
        if (StartsTurn(plan, listed, Lapsed) && HeldCold(delivery, WokenBy(plan)) is { HasValue: true } cold)
        {
            Hold(delivery, cold);
            return System.Reactive.Unit.Default;
        }
        // TYPED, AND THE ROAD IS THE INBOX (Deskbar-reports #13). A background session that is busy (or was handed something a
        // moment ago, Restrained) is not stopped, since that would kill its turn: the comment waits here until it is idle
        // (TypedDue), then goes by a stop and a resume. A session in a terminal or VS Code window cannot be restarted from
        // outside, so it gets the comment as words: told to follow the skill's file itself, since the user typed the command
        // (Deskbar-reports #22, skillFileOf), or, with no file found, why the skill cannot run (SessionBriefing.Commented).
        if (typed.HasValue && plan is WakePlan.Inbox(var typedInto))
        {
            if (listed.Any(agent => agent.SessionId == typedInto && agent is { Background: true, HasProcess: true }))
            {
                WaitTyped(delivery);
                return System.Reactive.Unit.Default;
            }
            message = delivery.NotTyped?.Invoke(task) ?? message;
            typed = Maybe<string>.None;
        }
        switch (plan)
        {
            case WakePlan.Inbox(var sessionId) when delivery.NotIntoLapsedInbox && Lapsed(sessionId):
                trace?.Invoke($"comment waker: {delivery.What} on {taskId} skipped, session {sessionId} only has a lapsed inbox");
                break;
            // Nor into the inbox of a session that does not run (unlisted, or listed with no process). The cap or a usage
            // limit sends it there (ToInbox), and DeployWaits holds the slot in both already, so this is mostly the race
            // where the cap filled between that poll and this delivery (Restrained's resume already under way is the other
            // road here). Parked, the check waited unread with its waiter retired, and every later slot was skipped by the
            // case above (2026-11-29, 13:50 to 14:21). Skipped instead, it is tried again (DeployWaits.RetryAfter).
            case WakePlan.Inbox(var sessionId) when delivery.NotIntoLapsedInbox && !listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess):
                trace?.Invoke($"comment waker: {delivery.What} on {taskId} skipped, session {sessionId} does not run, so nothing would read its inbox");
                break;
            case WakePlan.Inbox(var sessionId):
            {
                // Where a comment goes (task 7bd78518, Into's `turnBegan`): decided before `handed` below takes this one.
                var midTurn = delivery.MidTurn && !Lapsed(sessionId) && listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess)
                    ? MidTurnSince(sessionId, listed)
                    : Maybe<DateTimeOffset>.None;
                // Review of the limit-resume fix: a message kept to the inbox (ToInbox) can be for a session that does not
                // run at all, unlisted or listed with no process. An orphaned waiter of its ended process would claim it
                // and hand it to nobody (task daeaa26c), so that waiter is retired first: the message then stays until the
                // session is resumed and its first Stop hook's waiter reads it.
                if (!listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess)) inbox.Retire(sessionId);
                // A live waiter wakes an idle listed session with it in a moment: counted as running for the cap until the
                // list shows it busy (ClaudeSessions.NoteWoken, ClaudeRunning).
                // "Idle" by the cap's rule (InTurn, as StartsTurn): a session listed busy on a background job of its own,
                // its Stop heard, is woken by its waiter as surely as an idle one (Deskbar-reports #20, review).
                else if (listed.Any(agent => agent.SessionId == sessionId && !InTurn(agent)) && !Lapsed(sessionId)) woke(sessionId);
                // Remembered for an @browser comment that follows (Restrained): the waiter may be starting a turn with it.
                if (!Lapsed(sessionId)) handed = handed.SetItem(sessionId, DateTimeOffset.UtcNow);
                // A stranded comment's retry that lands back in a lapsed inbox stays remembered (task 777a8519), or it would
                // sit there unread again, which is the very thing the retry is for.
                if (delivery.Retrying is not null && Lapsed(sessionId)) Strand(taskId, sessionId, message, delivery);
                // A retry's words were recorded when they first landed (Strand), so they are not recorded again.
                else
                {
                    // Into a turn already running (task b99ae6c5): the mid-turn file, or the inbox of a session in a turn
                    // by the cap's rule (InTurn). Marked so in the wake ledger, so the reserve stop does not let it take
                    // that turn away from the wake that started it (ReserveStop.ExemptWakeAt).
                    var intoTurn = midTurn.HasValue
                        || listed.Any(agent => agent.SessionId == sessionId && InTurn(agent));
                    var handedAt = tasks.Now;
                    Into(taskId, sessionId, message, delivery.Reason, recorded: delivery.Retrying is null, turnBegan: midTurn,
                        intoTurn: intoTurn, comment: CommentOf(delivery));
                    // Into the inbox of a running session with a live waiter: that waiter takes it within seconds and ends.
                    if (midTurn.HasNoValue && !Lapsed(sessionId) && listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess))
                        waiterTook = waiterTook.SetItem(sessionId, DateTimeOffset.UtcNow);
                    // The user's own comment handed to an idle session's live waiter is expected to start a turn within
                    // PickupWithin; NotPickedUp checks on every list that it did (task 9174d637).
                    // A session waiting on a question whose card is still on the task's page (AnswersDialog, Deskbar task
                    // 6dd2fd82) is not watched for a pickup: no turn can come before the card is answered, and the restart
                    // a minute later would only put the words back here. The thread says where to answer instead.
                    var underCard = listed.Any(agent => agent.SessionId == sessionId && agent.WaitsOnPrompt) && cardHeld(sessionId);
                    if (underCard && delivery.ByUser && !delivery.Quiet && delivery.Retrying is null)
                        tasks.Note(taskId, DialogCardLine);
                    // Idle here means its turn is over, by the list or its Stop hook (InTurn), not "not busy" (Deskbar task
                    // 7137cf83): a session whose own background command still runs is listed busy, and was never watched, so a
                    // waiter that looked alive but was gone left his comment unread until the command ended.
                    if (delivery.ByUser && delivery.Retrying is null && midTurn.HasNoValue && !Lapsed(sessionId) && !underCard
                        && listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess && !InTurn(agent)))
                        AwaitPickup(taskId, sessionId, message, delivery);
                    // DESKBAR'S OWN MESSAGE handed to an idle session's live waiter is expected to start a turn too (Deskbar
                    // task 02a17107, Deskbar-reports #116: four red-main nudges sat behind Claude Code's account picker for
                    // 26 minutes and nothing said so). ClaudeSessions watches it with the resume's rules (ResumeLanding) and
                    // says on the task what the screen waits on when no turn comes. Stamped with the moment before the
                    // hand-over (handedAt), since the waiter may start the turn before this line runs. The user's own
                    // comments have AwaitPickup above; a session in a turn reads it at its Stop, which needs no watch.
                    if (!delivery.ByUser && delivery.Retrying is null && midTurn.HasNoValue && !Lapsed(sessionId) && !underCard
                        && listed.Any(agent => agent.SessionId == sessionId && agent is { HasProcess: true, Busy: false } && !InTurn(agent)))
                        HandedOver?.Invoke(taskId, sessionId, handedAt);
                    // The user's own message into an inbox nothing reads, of an idle window (task 9884f7ec): said, not
                    // left silent. See UnwakeableLine.
                    // The inbox's own word (review of the branch), not the waker's Lapsed, which also counts a session
                    // whose last turn ended on an API error while its waiter still polls and will wake it.
                    if (delivery.ByUser && !delivery.Quiet && midTurn.HasNoValue && inbox.Lapsed(sessionId)
                        && listed.Any(agent => agent.SessionId == sessionId && agent is { HasProcess: true, Background: false } && !InTurn(agent)))
                        TellUnwakeable(taskId, sessionId);
                }
                break;
            }
            case WakePlan.Resume(var session):
                SayResumed(taskId, delivery, await Resumed(taskId, session, message, delivery, typed.HasValue));
                break;
            // STOP AND SEND (task 060f6502, StopAndSend below): the session is in a turn, so its waiter is not retired
            // first (a waiter alive in a turn has nothing to claim: the comment is not in the inbox yet, and the mid-turn
            // file is never a waiter's). Stopped, the words the turn never read go first and the comment after them. A
            // stop refused (Deskbar resumed the session moments ago, or `claude stop` failed) leaves the turn running, and
            // the comment then takes the road it would have taken unticked, its next tool call, planned afresh.
            // AN IDLE SESSION (task b237f02f) takes this road too, but its waiter is ALIVE and polling, so it is retired
            // BEFORE the stop, as the unticked StopThenResume below does (task 9368d342; review of the branch, finding 2).
            // Retired after, it could claim something put in the inbox moments earlier (a watch nudge, the manager's
            // relay) while `claude stop` runs, and hand it to the process being killed, where nothing gets it back:
            // awaitingPickup holds only the user's own comments. A stop refused then finds the session lapsed, and the
            // unticked road below restarts it or strands the comment for a retry, either of which keeps every word.
            case WakePlan.StopThenResume(var session, var shortId) when stopsTurn:
            {
                // A REAL ESC FIRST (Deskbar task e139c2a4; Petre: "in the terminal i could press escape and that would stop
                // claude's turn and push my messages, but ... the terminal fully died when i pressed stop and send"). A
                // hidden `claude attach` presses Esc on the turn and types the words, as he would in a terminal: the process,
                // its background jobs and its waiter live on, so nothing is retired. Not for a dialog (typing there would
                // answer it; its road below closes it on purpose) and not for a typed command, which must be the whole
                // prompt of a resume to run as a skill.
                // NOTHING IS TAKEN FROM THE INBOX on this road (review of the branch, findings 1 and 2): the process lives,
                // so a waiter or mail hook may be handing those words over right now (CommentInbox.TakeAfterStop is safe
                // only once the process is gone), and the session's own hooks hand them over in the turn the typing
                // starts. Only the comment is typed, so a failed typing loses nothing and the road below finds all as it was.
                if (escapeForComment is not null && !underDialog && typed.HasNoValue)
                {
                    Result<(IClaudeKeyboard Keys, bool StoppedTurn)> escaped;
                    try { escaped = await escapeForComment(taskId, session, shortId); }
                    catch (Exception e) { escaped = Result.Failure<(IClaudeKeyboard, bool)>(e.Message); }
                    if (escaped.IsSuccess)
                    {
                        Result<bool> typedIn;
                        var stoppedTurnByEsc = escaped.Value.StoppedTurn;
                        // Disposed before the line below, so a window the hidden attach bumped is reopened only after it.
                        using (var keys = escaped.Value.Keys)
                            typedIn = await keys.Type(WithUnread(Maybe<string>.None, message,
                                stoppedTurnByEsc ? SessionBriefing.EscapedForComment : SessionBriefing.TypedForComment));
                        if (typedIn.IsSuccess)
                        {
                            trace?.Invoke($"comment waker: typed a comment for {taskId} into {shortId} after {(stoppedTurnByEsc ? "an Esc" : "no turn")}");
                            // Read as the typed turn starts, as a resume's prompt is (Resumed).
                            MarkRead(taskId, delivery);
                            // As the stop road's line below: said once the words went in.
                            tasks.Note(taskId, !typedIn.Value ? TypedUnseenLine
                                : delivery.ResumedLine ?? (stoppedTurnByEsc ? StoppedLine : TypedLine));
                            break;
                        }
                        trace?.Invoke($"comment waker: the comment for {taskId} could not be typed into {shortId}, `claude stop` instead: {typedIn.Error}");
                    }
                }
                // An idle session is restarted rather than stopped (task b237f02f, StopAndSend): the same road, other words.
                var restarted = Restarted(session.Id, listed);
                if (restarted) inbox.Retire(session.Id);
                Result stoppedTurn;
                try { stoppedTurn = await stopForComment(taskId, session, shortId); }
                catch (Exception e) { stoppedTurn = Result.Failure(e.Message); }
                if (stoppedTurn.IsFailure)
                {
                    trace?.Invoke($"comment waker: stop of {shortId} for a comment on {taskId} failed: {stoppedTurn.Error}");
                    // A dialog stop refused is not tried again for DialogStopBackoff (AnswersDialog), or the fallback below
                    // would plan the same stop round and round, and every retry of a stranded comment would stop it again.
                    if (underDialog) dialogStopRefused = dialogStopRefused.SetItem(session.Id, tasks.Now);
                    // A restart or a stranded comment's retry is quiet (review of Deskbar task 6dd2fd82): its retries would
                    // otherwise write the same line on every list.
                    if (!delivery.Quiet && delivery.Retrying is null)
                        tasks.Note(taskId, underDialog
                            ? $"Claude waits on a question dialog in the background and could not be stopped ({stoppedTurn.Error}), so your message waits for it. Deskbar tries again in a few minutes."
                            : restarted
                            ? $"The idle session could not be restarted ({stoppedTurn.Error}), so your comment goes to it the usual way."
                            : $"Claude's turn could not be stopped ({stoppedTurn.Error}), so your comment reaches it at its next step.");
                    // The words already composed go on as they are (review, finding 1): Compose takes the inbox for a
                    // restart or a stranded comment's retry, and run again it would find it empty and lose them. A typed
                    // comment keeps its Typing, which only reads.
                    // A press (IsPress) has nothing of its own to deliver: the line above said the stop failed, and its
                    // comments still wait where they were.
                    if (delivery.IsPress) return System.Reactive.Unit.Default;
                    var composed = message;
                    return await DeliverOnce(delivery with { StopsTurn = false, Compose = typed.HasValue ? delivery.Compose : _ => Task.FromResult(composed) }, listed);
                }
                inbox.Retire(session.Id);
                // A TYPED COMMENT (a skill Claude Code runs only when typed, Deskbar-reports #13) must stay the whole
                // prompt, or the skill does not run (review, finding 1): it goes alone, and what the turn had not read
                // stays where it is, for the resumed turn's mail hook or its Stop to hand over.
                var unread = typed.HasValue ? Maybe<string>.None : UnreadAfterStop(session.Id);
                var words = typed.HasValue ? message : WithUnread(unread, message,
                    underDialog ? SessionBriefing.DialogStoppedForComment
                    : restarted ? SessionBriefing.RestartedForComment
                    : SessionBriefing.StoppedForComment);
                // Said once the resume has answered (review, finding 3), so the thread never claims a read that did not
                // happen. Refused, the words wait in the inbox (Resumed, Strand), and a click that resumes the session
                // has them delivered (Retry), so the line says that.
                var resumed = await Resumed(taskId, session, words, delivery, typed.HasValue);
                // A delivery with its own line for a resume that went out (ResumedLine, a comment not picked up) says that
                // one instead; a quiet one with none (a watch nudge cannot get here, but a retry can) still gets the road's.
                tasks.Note(taskId, resumed.IsSuccess
                    ? delivery.ResumedLine ?? (underDialog, restarted, unread.HasValue) switch
                    {
                        (true, _, true) => DialogStoppedWithUnreadLine,
                        (true, _, false) => DialogStoppedLine,
                        (false, true, true) => RestartedWithUnreadLine,
                        (false, true, false) => RestartedLine,
                        (false, false, true) => StoppedWithUnreadLine,
                        (false, false, false) => StoppedLine,
                    }
                    : (restarted ? "The idle session was stopped" : "Claude's turn was stopped")
                      + $", but the session could not be resumed with your comment ({resumed.Error}). "
                      + "It waits for the session: double-click the task to resume it.");
                break;
            }
            case WakePlan.StopThenResume(var session, var shortId):
                // A stop that throws is a stop that failed (review of task 777a8519's branch): the resume is still asked,
                // and refuses, so the words go back to the inbox rather than out of the waker with the fault.
                // Its waiter is retired before the stop (task 9368d342): on the compact-first road it is still alive, and
                // a waiter outliving its process would claim the inbox and hand the words to nobody (task daeaa26c).
                inbox.Retire(session.Id);
                Result stopped;
                try { stopped = await stop(shortId); }
                catch (Exception e) { stopped = Result.Failure(e.Message); }
                stopped.TapError(e => trace?.Invoke($"comment waker: stop of {shortId} failed: {e}"));
                // The stopped process's waiter outlives it (CommentInbox.Retire). An @browser restart stops a session whose
                // waiter is alive (review item 2 of task 3c321bab): were the resume refused, the comment would go to the
                // inbox and that orphan would claim it for nobody. Retired here, the inbox waits for the next real waiter,
                // and the session counts as lapsed, so a refused comment is retried (Strand, Retry).
                if (stopped.IsSuccess) inbox.Retire(session.Id);
                // A session stopped over its own background job (Deskbar task 7137cf83, EndsJob) is told the job ended, so
                // it can start it again if it still needs it rather than wait on a command that is gone.
                var jobPlan = plan as WakePlan.StopThenResume;
                // Never after a typed slash command (review of the branch): the line would become part of the skill's arguments.
                var resumeWith = jobPlan is { EndsJob: true } && typed.HasNoValue ? message.TrimEnd() + "\n\n" + SessionBriefing.RestartedOverJob : message;
                SayResumed(taskId, delivery, await Resumed(taskId, session, resumeWith, delivery, typed.HasValue));
                break;
            // REMOTE SESSIONS STEP 5, PART A: the session runs on the paired server (or ran there last, and the server still
            // keeps it). The message crosses the link, and the server picks the road with these same rules against its own
            // list (HostedSessionActs). HostedActSender marks the comment Sent or Read once the server says where it went,
            // and writes a refusal on the task. The usage pace and keep-warm for such sessions are the server's (part B),
            // so nothing is held here (StartsTurn says no for this plan).
            // A message that may land mid-turn (a comment, a busy pause) carries the turn's age when the session is in one,
            // so the server puts it into the mid-turn file, as CommentWaker does here (part B).
            case WakePlan.Server(var hostedSession):
                var turnAge = delivery.MidTurn || delivery.MidTurnOnly ? HostedTurnAge(hostedSession) : Maybe<TimeSpan>.None;
                trace?.Invoke($"comment waker: {delivery.What} on {taskId} goes to the server for {hostedSession.Id}{(turnAge.HasValue ? ", into its turn" : "")}");
                // STOP AND SEND FOR A HOSTED SESSION (Deskbar task 65bc7021): the tick crosses the link with the comment and
                // the server stops the turn (HostedSessionActs.StopAndSend). Before this it was dropped here, so a ticked
                // comment sat in the server's inbox, "sent, not read yet", until the turn ended on its own.
                ToServer?.Invoke(taskId, hostedSession, message, CommentOf(delivery), delivery.Reason, turnAge, delivery.MidTurnOnly, delivery.StopsTurn);
                break;
            case WakePlan.Nothing(var why):
                delivery.Undelivered?.Invoke();
                // The other side finished and no session can take it (Deskbar task f1539add): the task goes to its user,
                // and a kept nudge still waits below for a session that may join later.
                FinishedWithoutSession(delivery, why);
                // A kept watch nudge (NudgeId) waits for a session of the task instead of being lost (WaitForSession).
                if (delivery.NudgeId.HasValue)
                {
                    WaitForSession(task, delivery, why);
                    break;
                }
                // Where the task's session went, when it moved on to another task (Deskbar task 3dba7cb0): the line names
                // and links that task. Not under the user's End (EndedByUserNote): he ended this task's sessions himself.
                if (!delivery.Quiet)
                    tasks.Note(taskId, why == CommentWake.EndedByUserNote
                        ? delivery.Unsent ?? why
                        : WithMovedOn(delivery.Unsent ?? why, tasks.Board.MovedOnTo(taskId)));
                break;
            // A SESSION WAITING ON A QUESTION AT ITS START (Deskbar-reports #32, WaitingAtStart): nothing is sent, started or
            // resumed, since any of those would stop at the same question (eight sessions on one task on the report's
            // machine). Undelivered as Nothing is (a stalled ask hands the task to the user, a retry's words go back to the
            // inbox), and the thread says so at most once per WaitsLineEvery (ten minutes) per waiting session, not once per comment, so a run of comments or
            // Deskbar's own messages does not fill it with the same line. A quiet delivery (a watch nudge) says nothing.
            case WakePlan.WaitsAtStart(var waitingId):
                delivery.Undelivered?.Invoke();
                trace?.Invoke($"comment waker: {delivery.What} on {taskId} not sent, session {waitingId} waits on a question at its start");
                // Asked on the task, so the person can answer it there (Deskbar task e0324eb0); asked once, whatever comes.
                if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId)?.Sessions.FirstOrDefault(s => s.Id == waitingId) is { } waitingSession)
                    StartWaits?.Invoke(taskId, waitingSession.Folder);
                if (!delivery.Quiet && !(toldWaitsAtStart.TryGetValue(waitingId, out var toldAt) && tasks.Now - toldAt < WaitsLineEvery))
                {
                    toldWaitsAtStart = toldWaitsAtStart.SetItem(waitingId, tasks.Now);
                    tasks.Note(taskId, WaitingAtStart.CommentLine(waitingId));
                }
                break;
            // A SESSION STARTED MOMENTS AGO AND NOT LISTED YET (task 2d7d202f, LateListing's header): as WaitsAtStart, nothing
            // is sent, started or resumed beside it, the message is undelivered, and the thread says so at most once per
            // WaitsLineEvery per coming session (the same dictionary: the ids are short ones here, full ones there).
            case WakePlan.NotListedYet(var comingId):
                delivery.Undelivered?.Invoke();
                trace?.Invoke($"comment waker: {delivery.What} on {taskId} not sent, session {comingId} was started for it and is not listed yet");
                if (!delivery.Quiet && !(toldWaitsAtStart.TryGetValue(comingId, out var toldComingAt) && tasks.Now - toldComingAt < WaitsLineEvery))
                {
                    toldWaitsAtStart = toldWaitsAtStart.SetItem(comingId, tasks.Now);
                    tasks.Note(taskId, LateListing.CommentLine(comingId));
                }
                break;
            // A recurring task between runs (see startRun at the constructor): the comment is already in the thread, which
            // the new run reads, so nothing is carried. A run that cannot start says why in the thread, as Nothing does.
            case WakePlan.FreshRun:
                // A stranded comment's retry carries words taken out of an inbox: they go back there (Unstranded).
                // So do a retired waiter's leftovers (Orphaned; review of the branch): the run reads the thread, not the inbox.
                if (delivery.Retrying is not null || delivery.Reason == WakeReason.LeftInInbox) delivery.Undelivered?.Invoke();
                (startRun?.Invoke(taskId, delivery.ByUser) ?? Result.Failure("Deskbar cannot start runs yet"))
                    .Tap(() => trace?.Invoke($"comment waker: {delivery.What} on {taskId} starts a run of the recurring task"))
                    // The run reads the thread first (Deskbar task 3fa342e8): the comment counts as read.
                    .Tap(() => MarkRead(taskId, delivery))
                    .TapError(e => tasks.Note(taskId, $"No run was started for {delivery.What} between runs: {e}"));
                break;
            // No session of the task is left to resume (task b3da6664): the user's comment starts a new one, which reads
            // the thread first (ClaudeStart.CarryOn), so nothing is carried here either. A typed skill goes as words in
            // the thread then: no resume is there to type it. The start answers at once; a start that then fails says so
            // in the thread itself (ClaudeTaskActions.Start, quiet), and one refused here says why at once.
            // A watch nudge that may start one (MayStartNew, PR comment watch) takes the same road: the reply is in the
            // thread already (TaskService.IssueLooked wrote it there), so the new session reads it first; only the words
            // of the thread's line say it was the reply on GitHub, not a comment of the user's, and the start is capped
            // (ByUser false: StartForReply in the App), since a colleague's reply is no click of the user's.
            case WakePlan.StartNew:
                // So do a retired waiter's leftovers (Orphaned; review of the branch): the run reads the thread, not the inbox.
                if (delivery.Retrying is not null || delivery.Reason == WakeReason.LeftInInbox) delivery.Undelivered?.Invoke();
                // A start accepted here can still fail later (Deskbar task 1a2af3a6): the folder gone or untrusted by the time
                // `claude --bg` runs, Claude Code missing, or a capped start that waited in the queue and then failed. The
                // start says so in the thread itself; for a nudge saying the other side finished, the task is then handed
                // to its user as when the start is refused at once (FinishedWithoutSession is a no-op for any other
                // delivery), or it would sit "in progress" with nobody working on it.
                (startNew?.Invoke(task, delivery.ByUser, error => FinishedWithoutSession(delivery, error))
                    ?? Result.Failure("Deskbar cannot start sessions yet"))
                    .Tap(() => trace?.Invoke($"comment waker: {delivery.What} on {taskId} starts a new session, none is left to resume"))
                    // The new session reads the thread first (ClaudeStart.CarryOn; Deskbar task 3fa342e8): read.
                    .Tap(() => MarkRead(taskId, delivery))
                    .Tap(() => tasks.Note(taskId, delivery.Reason == WakeReason.UserComment
                        ? StartedNewLineFor(tasks.Board.MovedOnTo(taskId))
                        // The manager's comment (Deskbar-reports #168) says whose comment the new session is for.
                        : ByManager(delivery) ? StartedNewForManagerLine
                        : delivery.Nudge?.StartedNewLine ?? StartedNewForWatchLine))
                    .TapError(e => tasks.Note(taskId, delivery.Reason == WakeReason.UserComment
                        ? $"No session of this task can be resumed, and no new one could be started for the comment: {e}"
                        : ByManager(delivery) ? $"No session of this task can be resumed, and no new one could be started for the manager's comment: {e}"
                        : $"No session of this task can be resumed, and no new one could be started for the reply on GitHub: {e}"))
                    // The other side finished and the start was refused (Deskbar task f1539add): the task goes to its user.
                    .TapError(e => FinishedWithoutSession(delivery, e));
                break;
        }
        return System.Reactive.Unit.Default;
    }

    // STOP AND SEND (task 060f6502; the user: "my messages should have a way to override what claude is doing. a checkbox
    // next to it that will do what escape would in the terminal, stop current work and have my last messages considered").
    // A comment reaches a working session at its next tool call (MidTurn, task 7bd78518), but a tool call can run for half
    // an hour (a `gh run watch`, a build), and then the comment waits as long; the user's screenshot of 2026-12-04 had four
    // of them waiting behind one watch. In a terminal Esc ends the turn and the next thing typed goes at once. So a
    // comment posted with "Stop Claude's turn and send now" ticked takes the lapsed waiter's road, a stop and a resume with
    // the comment (CommentWake's StopThenResume), when the road would otherwise be the inbox of a session that is:
    //   * listed in the background with a process: `claude stop` reaches only those. A VS Code or terminal session cannot
    //     be stopped from outside; the box shows the tick there too (task b237f02f), and a busy one says so (NotStoppable);
    //   * idle or in a turn, either (task b237f02f, below).
    // Every other road is left as it is: a session that does not run is resumed with the comment already, and a plan of
    // Nothing, FreshRun or StartNew has no turn to stop.
    // The resume carries everything the stopped turn had not read yet (WithUnread), so "my last messages" are read too.
    //
    // AN IDLE SESSION IS RESTARTED TOO (task b237f02f). The tick first stopped only a session in a turn, on the reasoning
    // that an idle one's waiter hands the comment over within a second. On 2026-12-04 one did not: session 85833709 sat
    // idle with a live waiter, the waiter took the user's "so?" and no turn came, and only a minute later did NotPickedUp
    // restart the session. The user then asked for the tick to stay under the box all the time, so ticked on an idle
    // background session it now means "restart it with my comment now": the same stop and resume, worded as a restart in
    // the thread and the prompt (Restarted, below), since there was no turn to cut off. A busy session is told its turn
    // was stopped (SessionBriefing.StoppedForComment), an idle one that it was restarted (RestartedForComment).
    //
    // A session blocked on a permission question or a dialog is stopped too: the user ticked the box to override what it
    // is doing, which in a terminal Esc does by dismissing that question (review, finding 6). Words a waiter already handed
    // over but no turn has taken yet ride with the resume (UnreadAfterStop), since the stop drops what Claude Code held for
    // the session; on the idle road that is exactly the comment its waiter took and never acted on.
    //
    // A SESSION UNDER A DIALOG IS STOPPED FOR HIS COMMENT, TICKED OR NOT (Deskbar task 6dd2fd82). A background session
    // waiting on an AskUserQuestion dialog or a permission prompt is never stopped by the plan (CommentWake, task
    // 1e8c8b98), so an unticked comment went to its inbox. Its waiter handed the words over, and Claude Code queued them
    // behind the open dialog, where they answer nothing and start no turn. Measured 2026-12-09: the user answered a
    // 37-hour-old dialog on an iam.ge task with a comment at 01:32; NotPickedUp's restart a minute later met the same rule
    // and put the words back into the inbox, and the session sat until his next comment at 14:58, which he happened to
    // tick. In the background nobody can answer that dialog except by stopping it, so his own act (a comment, a Reevaluate
    // press, or the restart of one not picked up) now takes the stop and send road whenever the session waits on a
    // prompt, and the resume tells the session its dialog closed unanswered (SessionBriefing.DialogStoppedForComment).
    // Deskbar's own messages and the manager's still wait in the inbox for the turn's end (1e8c8b98 stands for them):
    // only the user may throw his own question away. Nor his, while the question's card is still on the task's page, or
    // after a refused stop for a while (AnswersDialog's own rules).
    WakePlan StopAndSend(Delivery delivery, TaskItem task, IReadOnlyCollection<ClaudeAgent> listed, WakePlan plan) =>
        plan is WakePlan.Inbox(var sessionId)
        && listed.TryFirst(agent => agent.SessionId == sessionId) is { HasValue: true } row
        && row.Value is { Background: true, HasProcess: true, ShortId: { HasValue: true } shortId }
        && (delivery.StopsTurn || AnswersDialog(delivery, row.Value))
        && task.Sessions.TryFirst(session => session.Id == sessionId) is { HasValue: true } session
            ? Traced(new WakePlan.StopThenResume(session.Value, shortId.Value), AnswersDialog(delivery, row.Value)
                ? $"comment waker: {delivery.What} on {task.Id} stops {sessionId}, which waits on a dialog nobody can answer, and goes at once"
                : Working(row.Value)
                ? $"comment waker: a comment on {task.Id} stops the turn of {sessionId} and goes at once"
                : $"comment waker: a comment on {task.Id} restarts the idle session {sessionId} and goes at once")
            : plan;

    // Whether this delivery stops its session because the session waits on a dialog (see STOP AND SEND's last part): the
    // user's own act, to a session listed as waiting on a prompt.
    // Not while the question can still be answered on the task's page (review of the branch, finding 3): the desk holds
    // the session's dialog or permission card for about a day (PermissionDesk.HeldFor), and while it does task 1e8c8b98
    // stands for his comment too, which then waits for the turn's end and says where to answer (DialogCardLine). On
    // 2026-12-09 the card had expired: the dialog was 37 hours old. Nor when a card was answered within the last list's
    // age (finding 4): the row may still say "waiting" for a turn that already has its answer and works again.
    // Nor within DialogStopBackoff of a refused stop of the same session: the comment then goes the plan's way, the inbox.
    bool AnswersDialog(Delivery delivery, ClaudeAgent agent) =>
        delivery.ByUser && agent.WaitsOnPrompt && !cardHeld(agent.SessionId)
        && !answeredOnCardSince(agent.SessionId, tasks.Now - AnsweredLately)
        && !(dialogStopRefused.TryGetValue(agent.SessionId, out var refusedAt) && tasks.Now - refusedAt < DialogStopBackoff);

    // Whether the session waits on a dialog that his comment may not stop now: its card is still on the page, or a stop
    // for it was refused within DialogStopBackoff (AnswersDialog). Retry leaves its stranded words alone meanwhile.
    bool DialogHolds(string sessionId, IReadOnlyCollection<ClaudeAgent> listed) =>
        listed.Any(agent => agent.SessionId == sessionId && agent.WaitsOnPrompt)
        && (cardHeld(sessionId) || (dialogStopRefused.TryGetValue(sessionId, out var refusedAt) && tasks.Now - refusedAt < DialogStopBackoff));

    // Whether the desk holds a card for the session (PermissionDesk.Asks), and whether its dialog was answered on a card
    // at or after a moment (PermissionDesk.AnsweredOnCardSince), App's PermissionDesk.
    readonly Func<string, bool> cardHeld;
    readonly Func<string, DateTimeOffset, bool> answeredOnCardSince;

    // Older than this, the list's "waiting" no longer stands for a dialog answered on its card: a list is up to 15 s old.
    static readonly TimeSpan AnsweredLately = TimeSpan.FromSeconds(30);

    // When a stop for a dialog was last refused, per session (UI thread only, as `stranded`), and for how long after it
    // the dialog rule leaves that session alone.
    ImmutableDictionary<string, DateTimeOffset> dialogStopRefused = ImmutableDictionary<string, DateTimeOffset>.Empty;
    internal static readonly TimeSpan DialogStopBackoff = TimeSpan.FromMinutes(3);

    // The thread's line when his comment waits for a session whose question card is still on the task's page.
    internal const string DialogCardLine = "Claude waits on a question shown on this task's page. Answer it there; your comment reaches the session once that turn goes on.";

    // In a turn for STOP AND SEND's words: the cap's rule (InTurn: the hooks over the list), not MidTurnSince, whose minute
    // after a waiter took something would call a session working whose turn had not begun (review, finding 5); or waiting
    // on a permission question, which the stop dismisses as Esc would.
    bool Working(ClaudeAgent agent) => InTurn(agent) || agent.WaitsOnPrompt;

    // Whether the stop and send to this session restarts an idle one rather than stopping a turn (task b237f02f): asked
    // of the same list StopAndSend read, so the thread's words match the road the trace named.
    bool Restarted(string sessionId, IReadOnlyCollection<ClaudeAgent> listed) =>
        !listed.Any(agent => agent.SessionId == sessionId && Working(agent));

    WakePlan Traced(WakePlan plan, string line)
    {
        trace?.Invoke(line);
        return plan;
    }

    // What a session whose turn the user stopped had not read (STOP AND SEND), oldest first: words its live waiter was
    // handed that no turn has taken yet (awaitingPickup; the stop drops Claude Code's own hold on them, review finding 5),
    // then a claim the stop cut short, the mid-turn file and the inbox (CommentInbox.TakeAfterStop). Asked only once the
    // stop worked, so nothing is taken out from under a running session.
    Maybe<string> UnreadAfterStop(string sessionId)
    {
        var handedOver = awaitingPickup.TryGetValue(sessionId, out var handover) && !HookedTurn(sessionId, handover.At)
            ? handover.Messages
            : [];
        awaitingPickup = awaitingPickup.Remove(sessionId);
        var parts = handedOver.Concat(inbox.TakeAfterStop(sessionId).Map(text => new[] { text }).GetValueOrDefault([])).Select(part => part.Trim()).Where(part => part.Length > 0).ToList();
        return parts.Count == 0 ? Maybe<string>.None : string.Join("\n\n", parts);
    }

    // The message the stopped session is resumed with: the unread words, then the comment, then the line saying the turn
    // was stopped (SessionBriefing.StoppedForComment, last so the prompt still opens with a comment's words). Should the
    // resume be refused, all of it goes into the inbox together (Resumed, Strand), so none of it is lost.
    // `restarted`: the session was idle, so its last line says it was restarted, not that a turn was cut off (task b237f02f).
    // `closing`: the last line, which says why the session was stopped (a cut-off turn, an idle restart, a dialog).
    static string WithUnread(Maybe<string> unread, string message, string closing) =>
        unread.Map(text => text.TrimEnd() + "\n\n").GetValueOrDefault("") + message.TrimEnd() + "\n\n" + closing;

    // A ticked comment whose turn cannot be stopped from here says why, once, when the reason is one the user can act on:
    // a session in a VS Code or terminal window, working (the box shows the tick for a background session of the task,
    // and the comment may still reach another). Anything else needs no line: an idle session reads the comment at once,
    // and one that does not run is resumed with it.
    void NotStoppable(Guid taskId, WakePlan planned, IReadOnlyCollection<ClaudeAgent> listed)
    {
        if (planned is WakePlan.Inbox(var sessionId)
            && listed.Any(agent => agent.SessionId == sessionId && agent is { Background: false, HasProcess: true } && InTurn(agent)))
            tasks.Note(taskId, NotStoppableLine);
    }

    internal const string NotStoppableLine = "This session runs in a VS Code or terminal window, which Deskbar cannot stop, so your comment reaches it at its next step. Press Esc in that window to stop it now.";

    // The thread's lines for a stop and send (WithUnread).
    internal const string StoppedLine = "Stopped Claude's turn for your comment. The session reads it now.";
    internal const string StoppedWithUnreadLine = "Stopped Claude's turn for your comment. The session reads it now, with the earlier messages it had not read yet.";

    // The same when the words were typed into the idle session by the real Esc's hidden attach (Deskbar task e139c2a4):
    // there was no turn to stop and nothing was restarted.
    internal const string TypedLine = "Sent your comment straight into the idle session. It reads it now.";
    // Typed, but the screen never showed the turn it should have started: said, so he looks rather than sends it again.
    internal const string TypedUnseenLine = "Typed your comment into Claude's session, but Deskbar did not see its turn begin. Open the session to check it went in.";

    // The same for an idle session the tick restarted (task b237f02f): there was no turn to stop.
    internal const string RestartedLine = "Restarted the idle session for your comment. It reads it now.";
    internal const string RestartedWithUnreadLine = "Restarted the idle session for your comment. It reads it now, with the earlier messages it had not read yet.";

    // The same for a session stopped because it waited on a dialog nobody could answer (Deskbar task 6dd2fd82).
    internal const string DialogStoppedLine = "Claude was waiting on a question dialog in the background, where nobody can answer it, so Deskbar stopped that turn. The session reads your message now.";
    internal const string DialogStoppedWithUnreadLine = "Claude was waiting on a question dialog in the background, where nobody can answer it, so Deskbar stopped that turn. The session reads your message now, with the earlier messages it had not read yet.";

    // The thread's line when a comment starts a new session (WakePlan.StartNew, task b3da6664), in place of the old "No
    // session of this task can be resumed, so the comment was not sent to Claude".
    // Worded as on its way (review): the start answers at once and may still fail, which it then says in the thread itself.
    internal const string StartedNewLine = "No session of this task could be resumed, so a new one is starting for the comment. It reads the thread first.";

    // A TASK WHOSE SESSION MOVED ON (Deskbar task 3dba7cb0). Its only session left it for another task (TaskSession.Moved),
    // so a comment no longer reaches that session (CommentWake.Chosen) and starts a new one instead, and a Reevaluate press
    // reaches nobody. On 2026-12-07, before the move was marked, Petre's eleven comments on the plan task went to the moved
    // session and its answer stayed on its own task, so the page he wrote on showed no reply and no hint where it was.
    // The thread's line therefore says where the session went, with a link, rather than "could not be resumed", which
    // read as if something had broken.
    //
    // A Reevaluate press on such a task still starts nothing (WakePlan.StartNew is for a comment, the user's or since
    // Deskbar-reports #168 the manager's, never for the button, task b3da6664): the button means "have this task's session look again" and there is no such session. The line says so
    // and points at Start Claude, one click, instead.
    // The same line for a watch nudge that started one (Delivery.MayStartNew, PR comment watch): the news is the reply on
    // a GitHub thread the task waits on, already written in the thread above this line.
    internal const string StartedNewForWatchLine = "No session of this task could be resumed, so a new one is starting for the reply on GitHub. It reads the thread first.";

    // The same line for the manager's comment that started one (Deskbar-reports #168, startsNew in DeliverOnce).
    internal const string StartedNewForManagerLine = "No session of this task could be resumed, so a new one is starting for the manager's comment. It reads the thread first.";

    // A delivery of the manager's comment, plain or relaying the user's words (CommentDeliveryOf's Reason).
    static bool ByManager(Delivery delivery) => delivery.Reason is WakeReason.ManagerComment or WakeReason.ManagerRelay;

    internal static string StartedNewLineFor(Maybe<TaskItem> movedTo) =>
        movedTo.Map(to => $"This task's session moved on to {TaskService.LinkTo(to)}, so a new session is starting here for your comment. It reads the thread first.")
            .GetValueOrDefault(StartedNewLine);

    // A line that says a message reached no session, with where the task's session went when it moved on (see above).
    internal static string WithMovedOn(string line, Maybe<TaskItem> movedTo) =>
        movedTo.Map(to => $"{line} This task's session moved on to {TaskService.LinkTo(to)}; Start Claude on this task to pick it up here.")
            .GetValueOrDefault(line);

    // How recently a session must have joined for a comment not to start another beside it (startsNew in DeliverOnce):
    // longer than a list poll (about 15 s) plus the moment a new session takes to write its first transcript line.
    static readonly TimeSpan JustJoined = TimeSpan.FromMinutes(2);

    // AN @browser RESTART HELD BACK (task 3c321bab). The plan stops a live session for an @browser comment only on the
    // chrome road (its waiter is alive), and that road is turned back into the inbox when the restart would do harm or
    // nothing: Deskbar last resumed the session with --chrome (it has the tools; a restart would only end its background
    // work, review item 4), or its waiter was handed something lately or still holds something (the turn that message
    // starts may not show as busy yet, and a stop would kill it, review item 1). A lapsed session keeps its restart.
    // The same stop is made for a session the message would compact first (task 9368d342, compactFirst), and the same
    // guard holds it back: a turn its waiter may have just started is never killed to save tokens. "Already has Chrome"
    // does not hold that restart back, since the compaction is still worth it.
    // A typed comment (Deskbar-reports #13) is never held back for "it already has Chrome": the restart is what types it.
    WakePlan Restrained(WakePlan plan, Delivery delivery, Func<string, bool> lapsed, bool typed = false) =>
        plan is WakePlan.StopThenResume(var session, _) && !lapsed(session.Id)
        && (inbox.Waiting(session.Id)
            || (handed.TryGetValue(session.Id, out var at) && DateTimeOffset.UtcNow - at < HandedLately)
            || (delivery.Chrome && runsWithChrome(session.Id) && !compactFirst(session) && !typed))
            ? new WakePlan.Inbox(session.Id)
            : plan;

    // A resume that did not happen (the session runs after all, or Claude refused) leaves the comment in its inbox,
    // where the session's next waiter finds it.
    // A typed comment's resume that did not happen waits for the next list instead (WaitTyped): in the inbox, its words
    // would reach the session as a hook's text, where no slash command runs.
    // Answers how the resume went (STOP AND SEND says so in the thread); every other caller ignores it.
    async Task<Result> Resumed(Guid taskId, TaskSession session, string message, Delivery delivery, bool typed = false)
    {
        // A resume whose call threw is a resume that did not happen: the comment goes to the inbox like any other refusal.
        // The wake ledger's entry for a resume that went out is ClaudeSessions' to write (the field `resumeWith`).
        Result result;
        try { result = await resumeWith(taskId, session, message, delivery.Chrome, delivery.Reason); }
        catch (Exception e) { result = Result.Failure(e.Message); }
        trace?.Invoke($"comment waker: {session.Id} {(result.IsSuccess ? "resumed with the comment" : typed ? $"not resumed ({result.Error}), the typed comment waits for the next list" : $"not resumed ({result.Error}), the comment waits in its inbox")}");
        if (result.IsFailure && typed) WaitTyped(delivery with { TypedTries = (delivery.TypedTries ?? 0) + 1 });
        else if (result.IsFailure) Strand(taskId, session.Id, message, delivery);
        // The resume's prompt is the comment (Deskbar task 3fa342e8): read as the session starts.
        else MarkRead(taskId, delivery);
        return result;
    }

    // The delivery's own line for a resume that went out (ResumedLine), once it has: nothing when the resume was refused
    // (the words wait in the inbox for a retry, Strand) or when the delivery has no such line.
    void SayResumed(Guid taskId, Delivery delivery, Result resumed)
    {
        if (resumed.IsSuccess && delivery.ResumedLine is { } line) tasks.Note(taskId, line);
    }

    // A STRANDED COMMENT (task 777a8519). A comment whose resume was refused goes to the inbox, on the promise that the
    // session's next Stop starts a waiter that reads it. Measured 2026-11-29, 00:10 to 00:12: two sessions were brought
    // back by a click (Reevaluate) with NO message, and the user's comments seconds later were refused ("Deskbar is waking
    // this session already") and put in the inbox. A resume with no message brings the session up idle, so no turn ran,
    // no Stop came, no waiter started, and the comments sat unread until the user typed into the window by hand. So a
    // comment parked this way is remembered (`stranded`), and every list after it (Retry) looks at its session: once it
    // is listed with a process, idle, with no live waiter (CommentInbox.Lapsed) and something in its inbox, that inbox
    // is taken out and delivered again through the usual roads, which for such a session is a stop and a resume with it.
    // A session whose waiter came back (a turn ended) reads the inbox itself, so it is forgotten then, and so is one whose
    // inbox emptied, whose task closed, that waited a day, or whose retries failed MaxAttempts times.
    // ONLY THE USER'S OWN (his comment, his Reevaluate press) is remembered, or a retry of it. Deskbar's own messages carry
    // a StillDue a retry cannot keep (a nudge for a task gone Done, a question since answered), so a moot one would stop
    // and resume a session for nothing; they keep the old promise of the next waiter. A user's retry takes the whole
    // inbox, so any of Deskbar's waiting beside his words goes with them.
    // A retry's words landing back in the inbox were recorded in the wake ledger when they first landed, so they are not
    // recorded again (review of the ledger's branch): twenty failed retries would otherwise be twenty entries, each one
    // handing the next typed turn to the comment.
    // A DEPLOY CHECK IS NOT PARKED EITHER (NotIntoLapsedInbox; Deskbar task f75b93a4): its session did not take it, and in the
    // inbox it would count as made in the wake ledger, so the next one would come up to a day later. DeployWaits tries again.
    void Strand(Guid taskId, string sessionId, string message, Delivery delivery)
    {
        if (delivery.NotIntoLapsedInbox)
        {
            trace?.Invoke($"comment waker: {delivery.What} on {taskId} skipped, session {sessionId} could not be resumed with it");
            return;
        }
        Into(taskId, sessionId, message, delivery.Reason, recorded: delivery.Retrying is null, comment: CommentOf(delivery));
        if (!delivery.ByUser && delivery.Retrying is null) return;
        var parked = delivery.Retrying is { } retried
            ? retried with { Attempts = retried.Attempts + 1 }
            : new Stranded(taskId, delivery.ByUser, DateTimeOffset.UtcNow, 0) { Chrome = delivery.Chrome, Reason = delivery.Reason };
        stranded = stranded.SetItem(sessionId, stranded.TryGetValue(sessionId, out var known)
            ? known with
            {
                ByUser = known.ByUser || parked.ByUser, Since = Min(known.Since, parked.Since), Attempts = Math.Max(known.Attempts, parked.Attempts),
                Chrome = known.Chrome || parked.Chrome,
                // The retry is recorded as the user's own when any parked message was his (it carries the whole inbox),
                // else as the latest parked.
                Reason = parked.ByUser || !known.ByUser ? parked.Reason : known.Reason,
            }
            : parked);
    }

    static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    // What Strand remembers per session: the task, whether any parked message was the user's own (his comment is not
    // held back by the cap or the limit, so neither is its retry), when the first was parked, and how many retries have
    // failed since. UI thread only (`live` emits on the scheduler, and Deliver's awaits come back to the dispatcher).
    // Chrome: one of the parked messages mentions @browser (task 3c321bab), so the retry's resume carries --chrome too.
    // Reason: the wake ledger's reason for the retry (WakeLedger, Deskbar task ec5efb52), the parked message's own.
    internal sealed record Stranded(Guid TaskId, bool ByUser, DateTimeOffset Since, int Attempts)
    {
        public bool Chrome { get; init; }
        public WakeReason Reason { get; init; } = WakeReason.UserComment;
    }

    ImmutableDictionary<string, Stranded> stranded = ImmutableDictionary<string, Stranded>.Empty;

    /// <summary>How long a stranded comment is retried before it is left to the session's next waiter.</summary>
    static readonly TimeSpan StrandedFor = TimeSpan.FromDays(1);

    /// <summary>
    /// How many failed retries a stranded comment gets (review of task 777a8519's branch): a session that stays idle
    /// while every stop or resume is refused would otherwise be stopped and listed again on every poll for a day.
    /// Twenty polls is about five minutes, well past the 30 s grace that refuses a stop right after a wake.
    /// </summary>
    const int MaxAttempts = 20;

    // Every list (ClaudeSessions.Live): the stranded comments whose session can take them now become deliveries in the one
    // queue, so they never race a comment posted meanwhile. Entries that no longer need it are dropped first.
    IEnumerable<Delivery> Retry(IReadOnlyCollection<ClaudeAgent> listed)
    {
        var now = DateTimeOffset.UtcNow;
        stranded = stranded
            .Where(pair => now - pair.Value.Since < StrandedFor && pair.Value.Attempts < MaxAttempts && inbox.Lapsed(pair.Key) && inbox.Waiting(pair.Key)
                && tasks.Board.Tasks.Any(t => t.Id == pair.Value.TaskId && t.IsOpen))
            .ToImmutableDictionary();
        var due = stranded
            .Where(pair => listed.Any(agent => agent.SessionId == pair.Key && agent is { HasProcess: true, Busy: false }))
            // Not a session under a dialog that his comment may not stop yet (DialogHolds): the retry would only go back
            // into the inbox and spend one of its MaxAttempts on every list.
            .Where(pair => !DialogHolds(pair.Key, listed))
            // A priority task's (Deskbar task 861bbb5a) goes past the cap, never past Claude's own limit.
            .Where(pair => pair.Value.ByUser || ((!AtCap() || priorityRuns(pair.Value.TaskId)) && !HeldByLimit(pair.Value.TaskId, pair.Key)))
            .ToList();
        stranded = stranded.RemoveRange(due.Select(pair => pair.Key));
        return due.Select(pair => Unstranded(pair.Key, pair.Value));
    }

    // --- messages a retired waiter left unread (Deskbar task 9beb03dc) ----------------------------------------------------

    // A WAITER RETIRED WITH MESSAGES STILL IN ITS INBOX. Measured on 2026-12-11, task 861bbb5a: its session asked for a
    // deploy and stopped at 11:48:03, in the same second the user's update to 2.6.202 restarted Deskbar. Its waiter
    // registered with the new Deskbar at 11:48:21, yet no client was holding after that, so the deploy settle (11:59), the
    // stalled ask (12:14) and the manager's comment (12:48) all went into its inbox because a waiter was on the books. At
    // 12:48 its Claude process ended, the minute sweep retired the waiter at 12:49 (CommentInbox.RetireOrphan), and nothing
    // looked at the inbox again: a delivery only ever acts when a new message arrives, so the four messages sat there for a
    // day under "Asleep, a comment wakes it", and the task was "Went quiet".
    //
    // So the sweep calls Orphaned for every waiter it retires (App.xaml.cs, the orphan sweep), and when the inbox still holds
    // something and an open task has the session, the inbox is taken and delivered through the one queue like any other
    // message: with the waiter retired and the process gone, the plan is a resume with the words. It is Deskbar's own
    // message (ByUser false) even when the user's comment is among the words, as the stranded comment's retry counts the
    // inbox by its first owner: the user's comments already took their own road when they arrived, and this is the late
    // pickup of whatever went into a dead waiter's inbox. So it waits for a slot under the usage pace like the nudges in it
    // would have, and is dropped when its turn comes if a new waiter has taken over meanwhile (a resume by the user, a
    // typed turn) or the inbox emptied. Quiet: the thread already shows what each message said.
    readonly System.Reactive.Subjects.Subject<Delivery> leftovers = new();

    /// <summary>
    /// A waiter of <paramref name="sessionId"/> was retired because its Claude process had gone (the orphan sweep): what
    /// its inbox still holds is delivered by a resume. Nothing when the inbox is empty or no open task has the session.
    /// </summary>
    public void Orphaned(string sessionId)
    {
        if (!inbox.Waiting(sessionId)) return;
        // Only a task the session still works for: one it moved on from, or that /clear or the user ended it on, would hand
        // its words to another of the task's sessions (review of the branch).
        if (tasks.Board.Tasks.FirstOrDefault(t => t.IsOpen && t.Sessions.Any(session => session.Id == sessionId
                && !session.Moved && !session.Replaced && !session.EndedByUser)) is not { } task) return;
        trace?.Invoke($"comment waker: {sessionId}'s waiter was retired with messages in its inbox, so the session is resumed with them");
        var taken = Maybe<string>.None;
        leftovers.OnNext(new Delivery(task.Id, "messages left in a retired waiter's inbox", _ => "")
        {
            Reason = WakeReason.LeftInInbox,
            Quiet = true,
            // One per task while it waits for a slot: a second sweep retiring the same session's next waiter finds the same
            // inbox, and the first delivery takes all of it.
            HeldOnce = "left-in-inbox:" + sessionId,
            // Due while the waiter stays retired and there is something to carry, in the inbox or already taken. The words
            // are taken in Compose, which runs BEFORE the delivery can be held for a slot (DeliverOnce), so a held one keeps
            // them here in `taken` across the hold and adds what arrived meanwhile when it goes (review of the branch: a
            // held delivery that checked only the inbox was dropped with the words). Should a new waiter take over while
            // it waits (the user resumed the session, a typed turn), the taken words go back to its inbox for it to read.
            StillDue = () =>
            {
                if (!Open(task.Id)) return false;
                if (inbox.Lapsed(sessionId)) return taken.HasValue || inbox.Waiting(sessionId);
                PutBack();
                return false;
            },
            Compose = _ =>
            {
                var more = inbox.Take(sessionId);
                taken = string.Join("\n\n", new[] { taken, more }.Where(part => part.HasValue).Select(part => part.Value)) is { Length: > 0 } all
                    ? Maybe.From(all)
                    : Maybe<string>.None;
                return Task.FromResult(taken.GetValueOrDefault(""));
            },
            Undelivered = PutBack,
        });

        void PutBack()
        {
            taken.Tap(text => inbox.Deliver(sessionId, text));
            taken = Maybe<string>.None;
        }
    }

    // --- a comment taken but not picked up (task 9174d637) ---------------------------------------------------------------

    // A COMMENT THE SESSION TOOK BUT NEVER ACTED ON (task 9174d637, Petre: "session should say why it's idle after i've
    // given it a response or continue"). Measured 2026-12-03 on task eb28fb28: his "a" went into the inbox of an idle
    // session whose waiter was alive, the waiter handed it over, and Claude Code queued it (the transcript's
    // `queue-operation enqueue` at the same second) but never started a turn with it. /login had been run in that session
    // two minutes before; no hook came after it, a keep-warm 21 minutes later got no answer, and the process ended an hour
    // later. Deskbar never looked again, so the page said "Claude is idle" over an answered question.
    //
    // So a comment of HIS handed to an idle session's live waiter is remembered (AwaitPickup), and every list looks at it
    // (NotPickedUp): a turn that began or ended since (the prompt hook fires for a waiter's wake too, measured on this very
    // session's keep-warm rounds), or the list showing the session busy, means it was picked up. Past PickupWithin with
    // neither, it was not:
    //   * a background session (or one with no process left) is stopped and resumed with his words, the stranded
    //     comment's road (Unstranded): its waiter is retired first, so the plan sees a lapsed waiter and stops it, which
    //     also ends the copy stuck in Claude Code's queue, so he never gets two answers. The words go back into the
    //     inbox first when the waiter had taken them.
    //   * a session in a terminal or VS Code window cannot be restarted from outside, so the thread and the header tell him
    //     to type into it.
    // Either way the page's header says it in place of "Claude is idle" (TaskService.NotPickedUp), until the session takes
    // a turn after it or the task closes. Only his own comments: Deskbar's messages keep their own roads and retries.
    // In memory only, as `stranded` is: a restart of Deskbar forgets a hand-over it was watching.

    /// <summary>How long a comment handed to a live waiter may go without a turn before it counts as not picked up. A
    /// waiter's wake starts a turn in under two seconds (measured 2026-11-24); the list is up to 15 s old.</summary>
    internal static readonly TimeSpan PickupWithin = TimeSpan.FromMinutes(1);

    /// <summary>How long the header's line about a comment not picked up may stand at most: a restart whose resume is
    /// refused every time, or one whose session came back under a new id no hook names, must not leave it for good.</summary>
    internal static readonly TimeSpan UnpickedFor = TimeSpan.FromMinutes(15);

    // One hand-over being watched: the task, the words of each comment as they went into the inbox (oldest first), when
    // the first went (the tasks' clock, which the turn hooks are stamped with), and the wake reason and @browser flag for a
    // restart.
    sealed record Handover(Guid TaskId, ImmutableList<string> Messages, DateTimeOffset At, WakeReason Reason, bool Chrome);

    // What a task's header says while a hand-over stays not picked up, per session, and since when (a turn after Since
    // ends it). InWindow: the session runs in a terminal or VS Code window, so the line goes when that window does.
    sealed record Unpicked(Guid TaskId, DateTimeOffset Since, string Words, bool InWindow);

    // UI thread only, as `stranded` (Deliver's awaits come back to the dispatcher, and `live` emits on it).
    ImmutableDictionary<string, Handover> awaitingPickup = ImmutableDictionary<string, Handover>.Empty;
    ImmutableDictionary<string, Unpicked> unpickedSessions = ImmutableDictionary<string, Unpicked>.Empty;

    // A second comment before the first was picked up joins it: a restart carries both, and the first's time still counts.
    void AwaitPickup(Guid taskId, string sessionId, string message, Delivery delivery) =>
        awaitingPickup = awaitingPickup.SetItem(sessionId, awaitingPickup.TryGetValue(sessionId, out var earlier) && earlier.TaskId == taskId
            ? earlier with { Messages = earlier.Messages.Add(message), Chrome = earlier.Chrome || delivery.Chrome }
            : new Handover(taskId, [message], tasks.Now, delivery.Reason, delivery.Chrome));

    // Whether the session's hooks say it took a turn at or after `since` (a prompt, the waiter's wake included, or a Stop).
    bool HookedTurn(string sessionId, DateTimeOffset since) =>
        (tasks.TurnsStarted.TryGetValue(sessionId, out var began) && began >= since)
        || (tasks.TurnsEnded.TryGetValue(sessionId, out var ended) && ended >= since);

    // Whether the session took a turn at or after `since`, by its hooks or the list. By the list only a turn counts, not
    // "busy" (Deskbar task 7137cf83): a session whose own background command runs is listed busy with its turn over
    // (ClaudeAgent.TurnOver), and counting that as picked up ended the watch at the first list, with the comment unread.
    bool TookTurn(string sessionId, DateTimeOffset since, IReadOnlyCollection<ClaudeAgent> listed) =>
        HookedTurn(sessionId, since) || listed.Any(agent => agent.SessionId == sessionId && InTurn(agent));

    bool Open(Guid taskId) => tasks.Board.Tasks.Any(t => t.Id == taskId && t.IsOpen);

    // Whether the header's line for this session has served its purpose: the task closed, ANY session of the task took a
    // turn since (a resume often brings the conversation up under a new session id, which the task then carries; review
    // of the branch), the window it asked him to type in is gone, or it stood UnpickedFor.
    bool LineDone(string sessionId, Unpicked line, IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset now) =>
        !Open(line.TaskId)
        || now - line.Since >= UnpickedFor
        || (line.InWindow && !listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess))
        || tasks.Board.Tasks.Where(t => t.Id == line.TaskId).SelectMany(t => t.Sessions).Select(s => s.Id).Append(sessionId)
            .Any(id => TookTurn(id, line.Since, listed));

    // Every list (see the section's header): picked-up hand-overs and finished header lines go, late hand-overs are
    // restarted or told, and the header is reported.
    IEnumerable<Delivery> NotPickedUp(IReadOnlyCollection<ClaudeAgent> listed)
    {
        if (awaitingPickup.IsEmpty && unpickedSessions.IsEmpty) return [];
        var now = tasks.Now;
        unpickedSessions = unpickedSessions.Where(pair => !LineDone(pair.Key, pair.Value, listed, now)).ToImmutableDictionary();
        awaitingPickup = awaitingPickup.Where(pair => Open(pair.Value.TaskId) && !TookTurn(pair.Key, pair.Value.At, listed)).ToImmutableDictionary();
        var late = awaitingPickup.Where(pair => now - pair.Value.At >= PickupWithin).ToList();
        awaitingPickup = awaitingPickup.RemoveRange(late.Select(pair => pair.Key));
        var restarts = late.Select(pair => Unpick(pair.Key, pair.Value, listed, now)).Where(d => d.HasValue).Select(d => d.Value).ToList();
        ReportUnpicked();
        return restarts;
    }

    // One late hand-over: told (a session Deskbar cannot stop) or turned into a restart (any other), see the header.
    Maybe<Delivery> Unpick(string sessionId, Handover handed, IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset now)
    {
        var when = handed.At.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        // A running session Deskbar cannot stop: a terminal or VS Code window, or a background one listed without the short
        // id a stop needs (the plan would put the words back into a waiterless inbox, and the retries would go round).
        if (listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess && (!agent.Background || agent.ShortId.HasNoValue)))
        {
            trace?.Invoke($"comment waker: the comment handed to {sessionId} at {when} started no turn, and its window cannot be restarted from outside");
            tasks.Note(handed.TaskId, NotPickedUpInWindowLine(when));
            unpickedSessions = unpickedSessions.SetItem(sessionId, new Unpicked(handed.TaskId, now, NotPickedUpInWindowWords(when), InWindow: true));
            return Maybe<Delivery>.None;
        }
        trace?.Invoke($"comment waker: the comment handed to {sessionId} at {when} started no turn, so the session is restarted with it");
        unpickedSessions = unpickedSessions.SetItem(sessionId, new Unpicked(handed.TaskId, now, NotPickedUpRestartWords(when), InWindow: false));
        return Restart(sessionId, handed, when);
    }

    // THE RESTART (review of the branch): nothing is touched until its turn in the queue comes, so a late turn that picks
    // the comment up meanwhile drops it (StillDue) and nothing is doubled. Then, in Compose, just before the plan:
    //   * the waiter is retired, so the plan sees a lapsed waiter and stops the session rather than trusting the inbox;
    //   * whatever waits in the inbox or the mid-turn file is taken (a later comment of his can be there, the mid-turn
    //     file when it came within HandedLately of the hand-over), and his handed words that are not among it go first:
    //     those are the ones the waiter took into Claude Code's queue, which the stop ends. Words still there are not
    //     doubled, and words the waiter took are never lost to a later comment sitting in the inbox.
    // A refused resume puts the words back and strands them (Retrying, so Strand retries them as any stranded comment).
    Delivery Restart(string sessionId, Handover handed, string when)
    {
        var taken = Maybe<string>.None;
        return new Delivery(handed.TaskId, "a comment not picked up", _ => "")
        {
            ByUser = true,
            Chrome = handed.Chrome,
            Reason = handed.Reason,
            // Stamped on the wall clock, as Strand stamps every other stranded comment: Retry ages them by it (StrandedFor),
            // and handed.At is the tasks' clock, which is not the same clock in tests.
            Retrying = new Stranded(handed.TaskId, ByUser: true, DateTimeOffset.UtcNow, 0) { Chrome = handed.Chrome, Reason = handed.Reason },
            Quiet = true,
            StillDue = () => Open(handed.TaskId) && !HookedTurn(sessionId, handed.At),
            Compose = _ =>
            {
                inbox.Retire(sessionId);
                var left = inbox.Take(sessionId).GetValueOrDefault("");
                var words = string.Join("\n\n", handed.Messages.Where(message => !left.Contains(message.Trim(), StringComparison.Ordinal))
                    .Append(left).Where(text => text.Trim().Length > 0));
                taken = words;
                return Task.FromResult(words);
            },
            // Said once the resume went out (Deskbar task 6dd2fd82), not here before the plan: on 2026-12-09 the plan put
            // the words back into the inbox of a session under a dialog, and the thread still said it had restarted it.
            ResumedLine = NotPickedUpRestartLine(when),
            Undelivered = () => taken.Tap(text => inbox.Deliver(sessionId, text)),
        };
    }

    // The header's words per task (the newest when two sessions of one task have one), for TaskService.NotPickedUp.
    void ReportUnpicked() => tasks.NotPickedUp(unpickedSessions.Values.GroupBy(u => u.TaskId)
        .ToDictionary(group => group.Key, group => group.OrderByDescending(u => u.Since).First().Words));

    // The thread's line and the header's words for a comment not picked up (task 9174d637), `when` its local time.
    internal static string NotPickedUpRestartLine(string when) =>
        $"Your comment at {when} reached the session, but it started no turn within a minute, so Deskbar restarted the session with your comment.";

    internal static string NotPickedUpRestartWords(string when) => $"Your comment at {when} was not picked up, restarting the session";

    internal static string NotPickedUpInWindowLine(string when) =>
        $"Your comment at {when} reached the session, but it started no turn within a minute. The session runs in a terminal or VS Code window, which Deskbar cannot restart: type anything there to wake it.";

    internal static string NotPickedUpInWindowWords(string when) => $"Your comment at {when} was not picked up: type anything in its terminal";

    // --- a window nothing can wake (task 9884f7ec) ------------------------------------------------------------------

    // A SESSION IN A WINDOW WITH NO WAITER. Measured on 2026-12-05 (task 4a2aae40, session 9fcaeab3): a click resumed the
    // session in a terminal with no message, so no turn ran and no waiter started, and the user's Reevaluate and two
    // comments went into its inbox and sat there while the thread said only "Asked Claude to reevaluate the task". A
    // terminal or VS Code session cannot be stopped and resumed from outside, so the plan's inbox is the only road there
    // (CommentWake.PlanFor). Since that task a waiter also starts on SessionStart (ClaudeHooks.Sync's `startWaiter`), so a
    // session started by a current Deskbar and Claude Code has one. This line is for the rest: a session started before
    // that, while Deskbar was not running, or by an older Claude Code. The words stay in the inbox (the next waiter hands
    // them over), and the thread says how to wake the session now. At most once per WaitsLineEvery per session, as the
    // waiting-at-start line, so a run of comments does not repeat it.
    void TellUnwakeable(Guid taskId, string sessionId)
    {
        trace?.Invoke($"comment waker: {sessionId} runs in a window with no waiter, so the message waits in its inbox");
        if (toldUnwakeable.TryGetValue(sessionId, out var toldAt) && tasks.Now - toldAt < WaitsLineEvery) return;
        toldUnwakeable = toldUnwakeable.SetItem(sessionId, tasks.Now);
        tasks.Note(taskId, UnwakeableLine);
    }

    // When the thread last said UnwakeableLine for each session. UI thread only, as `stranded`.
    ImmutableDictionary<string, DateTimeOffset> toldUnwakeable = ImmutableDictionary<string, DateTimeOffset>.Empty;

    internal const string UnwakeableLine =
        "Claude's session is idle in a terminal or VS Code window that Deskbar cannot wake from here, so your message waits for its next turn: type anything in that window and Claude reads it.";

    // --- held for a slot (usage pacing step 3; HELD FOR A SLOT in the header) ------------------------------------------

    // Whether delivering by this plan would start a turn now: a resume (with or without a stop first), or the inbox of a
    // listed idle session whose waiter is alive, which reads it at once. A busy session's inbox is read at its Stop, inside
    // a turn already counted; a lapsed or dead inbox starts nothing; a fresh run of a recurring task goes through the
    // capped start, which holds it there.
    // "Idle" is the cap's own rule (ClaudeRunning.InTurn, Deskbar-reports #20), not the list's Busy: a session that ended its
    // turn with a background build or a Monitor still running is listed busy until that job ends, but its Stop hook started
    // a waiter, which reads the inbox at once and starts a turn. Judged by Busy, such a message went straight out at the
    // cap, a turn nothing counted.
    bool StartsTurn(WakePlan plan, IReadOnlyCollection<ClaudeAgent> listed, Func<string, bool> lapsed) =>
        plan switch
        {
            WakePlan.Resume or WakePlan.StopThenResume or WakePlan.StartNew => true,
            WakePlan.Inbox(var sessionId) => !lapsed(sessionId) && listed.Any(agent => agent.SessionId == sessionId && agent.HasProcess && !InTurn(agent)),
            _ => false,
        };

    // Whether a listed session is in a turn, by the hooks as well as the list, as the cap counts it (ClaudeRunning.InTurn).
    bool InTurn(ClaudeAgent agent) => ClaudeRunning.InTurn(agent, tasks.TurnsStarted, tasks.TurnsEnded);

    // Whether the session a message to this task would reach (CommentWake.Chosen) is in a turn now (InTurn). A message for
    // it then goes into its inbox and is read at that turn's Stop: no new turn, so no slot to wait for (Released).
    // Whether a message for the task would now go to a server (Deskbar task b34d2279, Released's offHere), judged as
    // CommentWake.Plan judges WakePlan.Server: a live hosted session, or the newest session hosted and not ended by the user,
    // and in either case a server that takes the message. Not through Chosen: it leaves hosted sessions out on purpose, and
    // TaskService.MovedTo keeps the moved session's id and only sets its host. A server that cannot take it would make the
    // plan a StartNew (held again at the cap) or Nothing, so such a task stays held here as before.
    bool ChosenHosted(Guid taskId) =>
        tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { } task
        && (task.Sessions.FirstOrDefault(session => session is { Hosted: true, IsLive: true })
            ?? task.Sessions.MaxBy(session => session.Joined)) is { Hosted: true } hosted
        && (hosted.IsLive || !hosted.EndedByUser)
        && ToServerTakes?.Invoke(hosted) == true;

    /// <summary>
    /// Whether a message of Deskbar's for the task waits in the queue for one of this PC's slots, and only for that (Deskbar
    /// task b34d2279, ClaudeSessions.WaitingForSlot): in `held`, not let go yet (`releasing`: one on its way may be resuming
    /// the session right now, and a move would cut that fresh turn), not one that skips the pace (a relay goes without a
    /// slot anyway), not one held for the limits or cold (the usage holds those, and a server spends the same account).
    /// UI thread only, as `held`.
    /// </summary>
    public bool HeldForSlot(Guid taskId) =>
        !releasing.Values.Any(entry => entry.TaskId == taskId)
        && held.Any(h => h.TaskId == taskId && !h.WaitsForLimits && h.ColdReason is null && !SkipsPace(h));

    bool ChosenInTurn(Guid taskId, IReadOnlyCollection<ClaudeAgent> listed) =>
        tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { } task
        && CommentWake.Chosen(task.Sessions, hasTranscript, task.Comments)
            .Map(session => listed.Any(agent => agent.SessionId == session.Id && InTurn(agent)))
            .GetValueOrDefault(false);

    // Deskbar's messages waiting for a slot, each with its place in line. UI thread only.
    ImmutableList<Delivery> held = ImmutableList<Delivery>.Empty;
    // The messages waiting for their task's session to finish moving (Moving), apart from `held`: no slot lets them go, only
    // the move's end (Released). Kept in the queue's file meanwhile (Park), so a restart sends them again.
    ImmutableList<Delivery> movingHeld = ImmutableList<Delivery>.Empty;
    long heldSequence;

    // A WATCH NUDGE NO SESSION CAN TAKE WAITS FOR ONE (Deskbar task 5f6b6e46). The watch remembers its news as seen before it
    // sends the nudge (the comment watch advances LastComment and writes the comment to the thread first), so a nudge whose
    // plan was Nothing was never sent again: quiet, it left no line either, and Finished took its entry out of
    // watch-nudges.json. That happened on the author side of a pull request (WatchNudge.StartsNew is false there), on a task
    // whose sessions the user ended, and on a task whose last session ran on the paired server and ended. Now a kept nudge
    // (NudgeId) is parked here with a snapshot of the task's sessions (SessionsKey) and keeps its entry in watch-nudges.json
    // (Park), so a restart parks it again. Released lets it go once the task's sessions changed (a new one joined, one was
    // opened again, one went live or ended), and DeliverOnce plans it afresh: a session that can take it gets it, and one
    // that still cannot parks it again, until the next change. Changes only, so a plan that stays Nothing is not retried on
    // every list. Dropped once no longer due (the task closed, or Done for news that stops there) or older than
    // PendingNudges.KeptFor, as a replayed one is. The thread says once that news waits (NoSessionForNudgeLine), since the
    // user otherwise cannot see that Claude was not told. UI thread only, as `held` is.
    sealed record Sessionless(Delivery Delivery, string Sessions, DateTimeOffset Since);

    ImmutableList<Sessionless> sessionless = ImmutableList<Sessionless>.Empty;

    internal const string NoSessionForNudgeLine =
        "Deskbar's watch has news for this task, and no Claude session of it can take it now. It waits, and goes to the next session that runs on the task.";

    // What changes when a session can take a message again: who the task's sessions are, what state each is in, and the
    // plan's other inputs about them (review of the branch): whether its transcript and folder are there (hasTranscript, a
    // restored worktree), and for a hosted one whether its server can take the message and still runs it (ToServerTakes,
    // ServerRuns, a link that came back).
    string SessionsKey(TaskItem task) =>
        string.Join(";", task.Sessions.OrderBy(s => s.Id, StringComparer.Ordinal)
            .Select(s => $"{s.Id}:{s.IsLive}:{s.EndedByUser}:{s.Replaced}:{s.Moved}:{s.Hosted}:{hasTranscript(s)}"
                + (s.Hosted ? $":{ToServerTakes?.Invoke(s) == true}:{ServerRuns?.Invoke(task.Id, s) == true}" : "")));

    // THE OTHER SIDE FINISHED, AND NO SESSION TOOK THE NEWS (Deskbar task f1539add, WatchNudge.Outcome). The issue watch's
    // nudge for a finished thread may start a session (StartsNew); when the task has no session, none can be resumed and
    // none could be started (the Claude features off, no folder, the start refused), nobody would ever finish the task,
    // and it would sit "in progress" for good. So it is handed to its user with the outcome (TaskService.
    // FinishedWithoutSession: waiting on them, the outcome as status line and question). Only for a nudge still due, so a
    // task finished or closed meanwhile is left alone; TaskService leaves alone a task already waiting on its user.
    void FinishedWithoutSession(Delivery delivery, string why)
    {
        if (delivery.Nudge?.Outcome is not { } outcome || !(delivery.StillDue?.Invoke() ?? true)) return;
        // A session that joined moments ago reads the thread anyway (startsNew's JustJoined guard in DeliverOnce): it is the
        // one to finish the task, so the user is not asked over its head.
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == delivery.TaskId)?.Sessions.Any(s => !s.Moved && tasks.Now - s.Joined < JustJoined) == true) return;
        trace?.Invoke($"comment waker: {delivery.What} on {delivery.TaskId} says the other side finished, and no session took it ({why}): handed to the user");
        tasks.FinishedWithoutSession(delivery.TaskId, outcome)
            .TapError(e => trace?.Invoke($"comment waker: {delivery.TaskId} not handed to the user: {e}"));
    }

    void WaitForSession(TaskItem task, Delivery delivery, string why)
    {
        // The same news once per task (HeldOnce, as Hold does). Not parked, so its turn's end takes its entry out.
        if (delivery.HeldOnce is { } once && sessionless.Any(h => h.Delivery.TaskId == task.Id && h.Delivery.HeldOnce == once))
        {
            trace?.Invoke($"comment waker: {delivery.What} on {task.Id} not held again, the same one waits for a session");
            return;
        }
        var told = sessionless.Any(h => h.Delivery.TaskId == task.Id);
        sessionless = sessionless.Add(new Sessionless(delivery, SessionsKey(task), delivery.At.GetValueOrDefault(DateTimeOffset.UtcNow)));
        Park(delivery);
        trace?.Invoke($"comment waker: {delivery.What} on {task.Id} waits for a session of the task: {why}");
        // Said once while news waits for the task, and not again for one a restart replayed (At set): it was said then.
        if (!told && !delivery.At.HasValue) tasks.Note(task.Id, NoSessionForNudgeLine);
    }

    // Every list (Released): the waiting nudges no longer due, or too old, give up; those whose task's sessions changed go.
    IReadOnlyList<Delivery> SessionsChanged()
    {
        var now = DateTimeOffset.UtcNow;
        var gone = sessionless.Where(h => h.Delivery.StillDue is { } due && !due() || now - h.Since > PendingNudges.KeptFor).ToList();
        gone.ForEach(h =>
        {
            trace?.Invoke($"comment waker: {h.Delivery.What} on {h.Delivery.TaskId} dropped while it waited for a session, "
                + (now - h.Since > PendingNudges.KeptFor ? "it is more than a day old" : "no longer due"));
            GaveUp(h.Delivery);
        });
        var going = sessionless.Except(gone)
            .Where(h => tasks.Board.Tasks.TryFirst(t => t.Id == h.Delivery.TaskId).Map(t => SessionsKey(t) != h.Sessions).GetValueOrDefault(false))
            .ToList();
        sessionless = sessionless.RemoveRange(gone).RemoveRange(going);
        going.ForEach(h => trace?.Invoke($"comment waker: {h.Delivery.What} on {h.Delivery.TaskId} goes, the task's sessions changed"));
        // With the moment it first waited (At), as a replayed one has (review of the branch): parked again, it keeps its age,
        // so KeptFor still ends it, and the thread is not told a second time.
        return going.Select(h => h.Delivery with { At = h.Since }).ToList();
    }

    /// <summary>
    /// The usage log (task 3206e543, Core's UsageLog): each message held for a slot, let go, or dropped while held, in
    /// words, so `deskbar.cmd usage log` shows why the manager's comment took twenty minutes to arrive. Set by the App;
    /// none, nothing is logged.
    /// </summary>
    public UsageLog? UsageLog { get; set; }

    // When each held message was first held, by its place in line, so its "goes" line can say how long it waited. A
    // message released and held again keeps its first time (it keeps its place, HeldAs). UI thread only.
    ImmutableDictionary<long, DateTimeOffset> heldSince = ImmutableDictionary<long, DateTimeOffset>.Empty;

    // A task's title for a log line (ClaudeSessions.LogTitle), the id's start for one gone.
    string LogTitleOf(Guid taskId) =>
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId).Map(t => ClaudeSessions.LogTitle(t.Title)).GetValueOrDefault($"task {taskId.ToString()[..8]}");

    void LogMessage(Guid taskId, string text) =>
        UsageLog?.Record(new UsageEvent(DateTimeOffset.UtcNow, UsageEventKind.Message, Maybe.From(taskId), text));

    // How long the message in this place has waited since it was first held. Its time is forgotten once it is delivered
    // or dropped (Delivered, Released), not when it is let go: one let go and held again keeps its first time.
    TimeSpan Waited(Delivery delivery) =>
        delivery.HeldAs is { } place && heldSince.TryGetValue(place, out var since) ? DateTimeOffset.UtcNow - since : TimeSpan.Zero;

    /// <summary>How many of Deskbar's own messages wait here for a slot (the bar's "4 wait", ClaudeSessions.Waiting).</summary>
    // Not those of a task he held (review of PR 2): they wait for him, not for a slot, and a hold never ends by itself, so
    // counting them kept the usage meter reading every few minutes, and the bar's "N wait" up, for as long as it lasted.
    // Nor his own comment held until the limits are back (Deskbar task 3fa342e8, review): it is not one of Deskbar's
    // messages waiting for a slot, and the reserve's end, not a slot, lets it go.
    // Nor one held for the reset (ColdReason, task 7b445bda): it takes no slot when one frees, so counted it kept pickup and
    // every queued start behind a wait of hours (ClaudeSessions.Waiting).
    public int HeldCount => held.Count(h => !heldByYou(h.TaskId) && !h.WaitsForLimits && h.ColdReason is null);

    /// <summary>
    /// The messages HeldCount counts, each with its task, what it is and how long it has waited, for the task inspector
    /// (Deskbar task 9a61011a, TaskInspection's HeldWake). UI thread only, as `held` and `heldSince` are.
    /// </summary>
    public IReadOnlyList<HeldWake> HeldWakes() =>
        held.Where(h => !heldByYou(h.TaskId) && !h.WaitsForLimits && h.ColdReason is null)
            .Select(h => new HeldWake(h.TaskId, h.What, Waited(h)))
            .ToList();

    // `cold`: why it waits when the setting's line holds it (HeldCold) rather than a slot, for the usage log and the trace.
    void Hold(Delivery delivery, Maybe<string> cold = default)
    {
        if (delivery.HeldOnce is { } key && held.Any(h => h.TaskId == delivery.TaskId && h.HeldOnce == key))
        {
            trace?.Invoke($"comment waker: {delivery.What} on {delivery.TaskId} not held again, the same one waits for a slot");
            return;
        }
        // Said in the thread the first time it is held (task de3fbdb6): the manager's comment held at 21:26 on 2026-11-29
        // showed in the thread like any delivered comment, so the user took it as sent and asked why it woke nothing.
        // Only for SaysHeld (the manager's comment), and not when a released message is held again in its old place
        // (HeldAs already set). A restart sends a held comment again (Replay), and a held watch nudge worth keeping too
        // (Deskbar task 2d78c194, ReplayNudges); other held nudges (a stalled ask, a deploy check) their senders send again.
        // HELD FIRST, SAID AFTER (task 80d999cf). On 2026-11-30 the note went into the thread, then the board's redraw for it
        // threw (the delivery ran off the UI thread, see AtHome) before the message was held: the thread said "waits for a
        // free slot" while nothing waited, and the manager's comments on six tasks were never delivered.
        var placed = delivery with { HeldAs = delivery.HeldAs ?? ++heldSequence, ColdReason = cold.GetValueOrDefault() };
        held = held.Add(placed);
        ReportHeld();
        // The usage log. The first time, why it waits: for a slot, or for Petre when he held the task (review of PR 1:
        // that one was logged as waiting for a slot, "(0 messages wait)", since HeldCount leaves held-by-you tasks out). A
        // released message held again in its old place keeps its first time, and its line says the slot it went for was
        // taken, so the second "goes" line that follows reads as what it is.
        if (delivery.HeldAs is null)
        {
            heldSince = heldSince.SetItem(placed.HeldAs!.Value, DateTimeOffset.UtcNow);
            // His comment held until the limits are back (Deskbar task 3fa342e8) is not a message held for a slot, and the
            // usage log's words would say it was; its own trace line in DeliverOnce says why it waits.
            if (!delivery.WaitsForLimits)
                LogMessage(delivery.TaskId, heldByYou(delivery.TaskId)
                    ? UsageEvents.MessageHeldByYou(delivery.What, LogTitleOf(delivery.TaskId))
                    : cold.HasValue ? UsageEvents.MessageHeldCold(delivery.What, LogTitleOf(delivery.TaskId), cold.Value)
                    : UsageEvents.MessageHeld(delivery.What, LogTitleOf(delivery.TaskId), HeldCount));
        }
        else if (!delivery.WaitsForLimits) LogMessage(delivery.TaskId, UsageEvents.MessageHeldAgain(delivery.What, LogTitleOf(delivery.TaskId)));
        // Its entry in the queue's file stays while it is held (Park, Finished).
        Park(delivery);
        if (delivery.SaysHeld && delivery.HeldAs is null)
            tasks.Note(delivery.TaskId, cold.Map(_ => ColdHeldLine(delivery.What)).GetValueOrDefault(() => HeldLine(delivery.What)));
        if (!delivery.WaitsForLimits)
            trace?.Invoke($"comment waker: {delivery.What} on {delivery.TaskId} waits "
                + cold.Map(why => $"for the reset, {why}").GetValueOrDefault("for a free slot under the usage pace") + $", {held.Count} held");
    }

    // Tells TaskService which tasks have a message waiting here for a slot (Deskbar task bb52a87a, TaskService.WaitingForSlot):
    // the stall rule takes them for waiting their turn, not for quiet, and the panel shows them under "Waiting for a slot".
    // Not a task Petre held by hand: its messages wait for him, not for a slot, as in HeldCount. Called after every change
    // to `held`, and on every list (Released), since a hold by hand can end with `held` unchanged.
    // A message released for a slot still counts until Deliver has finished with it (review of the branch): it waits in the
    // one-at-a-time queue behind earlier deliveries, and a resume that compacts first can take minutes. Were it dropped from
    // the report at release, the stall rule would stop dating a standing ask from now, hand the task back after Answer
    // with the asked mark, and Deliver would then drop the ask as no longer due: a session never asked, marked as asked.
    // Nor his own comment held until the limits are back (Deskbar task 3fa342e8): it waits for the reserve to end, not a slot.
    // WHICH OF THEM THE USAGE HOLDS (Deskbar task a70d8864, TaskService.WakeHeldByUsage). On 2026-12-15 the week at 99%
    // held eight iam.ge tasks' wakes here, and the panel filed them all under "Waiting for a slot", which read as Deskbar
    // idling while nothing ran. So each held message also says what holds it: one held cold (ColdReason) waits for the
    // reset while the line still holds it cold, asked afresh (HeldCold), since ColdReason is only rewritten when Deliver
    // holds it again and would keep a past reset's words once the window reset under a full cap (review of the branch);
    // any other, and a cold one no longer cold, waits for the usage when messagesHeldByUsage names a usage reason
    // (UsagePace.IsUsageReason: the alarm, the reserve, the week reserve, the pace's own sum), for a slot otherwise (the
    // cap, starts and resumes ahead, the busy machine alone). A task counts as held by the usage only when every message of it that
    // waits does: one released message, or one only a slot holds, keeps it under "Waiting for a slot", since that one goes
    // as soon as a slot frees. Read afresh on every list (Released calls this each time), so the panel follows the pace
    // from the reserve to the cap and back.
    void ReportHeld()
    {
        var waiting = held.Where(h => !heldByYou(h.TaskId) && !h.WaitsForLimits).ToList();
        var usage = messagesHeldByUsage().Where(UsagePace.IsUsageReason);
        var releasingTasks = releasing.Values.Select(r => r.TaskId).ToHashSet();
        var byUsage = waiting
            .GroupBy(h => h.TaskId)
            .Where(group => !releasingTasks.Contains(group.Key))
            .Select(group => (TaskId: group.Key, Words: group
                .Select(h => (h.ColdReason is null ? Maybe<string>.None : HeldCold(h, ChosenSession(h.TaskId))).Or(usage)).ToList()))
            .Where(item => item.Words.All(words => words.HasValue))
            // The first message's words: they are the same pace's words for all but a cold one, which waits longer anyway.
            .ToImmutableDictionary(item => item.TaskId, item => item.Words[0].Value);
        tasks.WaitingForSlot(waiting.Select(h => h.TaskId).Concat(releasingTasks), byUsage);
    }

    // The messages Released let go that Deliver has not finished yet, by their place in the held queue (HeldAs), with when
    // they were let go. Deliver takes each out as it ends; one the queue never delivers (the feature turned off on the way)
    // lapses after ReleasingFor, so it cannot keep its task "waiting for a slot" for good. UI thread only.
    ImmutableDictionary<long, (Guid TaskId, DateTimeOffset Since)> releasing = ImmutableDictionary<long, (Guid TaskId, DateTimeOffset Since)>.Empty;
    static readonly TimeSpan ReleasingFor = TimeSpan.FromMinutes(30);

    void Delivered(Delivery delivery)
    {
        if (delivery.HeldAs is not { } place || !releasing.ContainsKey(place)) return;
        releasing = releasing.Remove(place);
        // Deliver calls this in a finally, also when DeliverOnce found no slot and held the message again in its old
        // place (review of PR 1): it keeps its first time then, so its next "goes" line counts from when it was first held.
        if (!held.Any(h => h.HeldAs == place)) heldSince = heldSince.Remove(place);
        ReportHeld();
    }

    // The thread's line for a message held because he held its task (task baf83d68), from its What.
    internal static string HeldByYouLine(string what) =>
        $"{char.ToUpperInvariant(what[0])}{what[1..]} has not reached the session yet: the task is held by you, and it goes once you Start it anyway or comment.";

    // The thread's line for a message held for a slot, from its What ("the manager's comment").
    // The thread's line for one held for the reset (task 7b445bda, HeldCold): the wait is hours, not a slot's minutes.
    internal static string ColdHeldLine(string what) =>
        $"{char.ToUpperInvariant(what[0])}{what[1..]} has not reached the session yet: the session's cache has expired and usage is past the reserve, so it waits for the five-hour reset.";

    // The thread's line for a message waiting for its session's move (Moving).
    internal static string MovingLine(string what) =>
        $"{char.ToUpperInvariant(what[0])}{what[1..]} has not reached the session yet: the session is moving to another machine, and it goes once the session runs there.";

    internal static string HeldLine(string what) =>
        $"{char.ToUpperInvariant(what[0])}{what[1..]} has not reached the session yet: it waits for a free slot under the usage pace.";

    // Every list: held messages whose task is closed or gone are dropped, and as many as there are free slots go back into
    // the one queue, in the keeper's order (SessionKeeper.QueueOrder: waiting on you, in progress, backlog; important
    // first), oldest first within that. One that finds no slot when its turn comes (another took it) is held again in its
    // old place.
    IEnumerable<Delivery> Released(IReadOnlyCollection<ClaudeAgent> listed)
    {
        // The messages whose task's session has finished moving (Moving) go back into the queue, slot or not: DeliverOnce
        // plans each afresh against where the session runs now, and holds it for a slot there if it must.
        var moved = movingHeld.Where(h => Moving?.Invoke(h.TaskId) != true).ToList();
        movingHeld = movingHeld.RemoveRange(moved);
        moved.ForEach(h => trace?.Invoke($"comment waker: {h.What} on {h.TaskId} goes, the session's move is over"));
        // Watch nudges that waited for a session of their task go once its sessions changed (WaitForSession), slot or not:
        // DeliverOnce plans each afresh, and holds it for a slot if it must.
        moved = moved.Concat(SessionsChanged()).ToList();
        // A task closed or gone: its messages are dropped, and the usage log says so (review of PR 1: they left no line).
        var closed = held.Where(h => !tasks.Board.Tasks.Any(t => t.Id == h.TaskId && t.IsOpen)).ToList();
        closed.ForEach(h =>
        {
            LogMessage(h.TaskId, UsageEvents.MessageDropped(h.What, LogTitleOf(h.TaskId), Waited(h), "its task closed"));
            if (h.HeldAs is { } place) heldSince = heldSince.Remove(place);
            // Its entry in its file goes with it (Deskbar task 2d78c194), so a restart does not read it back for nothing.
            GaveUp(h);
        });
        held = held.RemoveRange(closed);
        // One no longer due goes now rather than when its turn comes (Deskbar task bb52a87a): while it is held its task counts
        // as waiting for a slot, so a stall ask the session has answered meanwhile would keep the task out of the quiet
        // rule, and under "Waiting for a slot", for as long as the pace holds. Deliver would drop it anyway.
        var moot = held.Where(h => h.StillDue is { } due && !due()).ToList();
        moot.ForEach(h =>
        {
            trace?.Invoke($"comment waker: {h.What} on {h.TaskId} dropped while it waited for a slot, no longer due");
            LogMessage(h.TaskId, UsageEvents.MessageDropped(h.What, LogTitleOf(h.TaskId), Waited(h), "no longer due"));
            if (h.HeldAs is { } place) heldSince = heldSince.Remove(place);
            GaveUp(h);
        });
        held = held.RemoveRange(moot);
        var lapsed = releasing.Where(pair => DateTimeOffset.UtcNow - pair.Value.Since > ReleasingFor).Select(pair => pair.Key).ToArray();
        releasing = releasing.RemoveRange(lapsed);
        heldSince = heldSince.RemoveRange(lapsed.Where(place => !held.Any(h => h.HeldAs == place)));
        ReportHeld();
        // HIS HELD COMMENTS GO ONCE THE LIMITS ARE BACK (Deskbar task 3fa342e8, above), free slot or not: once it goes it is
        // his comment like any other, which skips the pace. One whose Held mark is gone (Send now) goes too. They are kept
        // out of the slot rules below, which are for Deskbar's own messages.
        var reserve = InReserve();
        var limitsBack = held.Where(h => h.WaitsForLimits && (!reserve || !StillHeld(h))).ToList();
        held = held.RemoveRange(limitsBack);
        limitsBack.ForEach(h =>
        {
            trace?.Invoke($"comment waker: a held comment on {h.TaskId} goes, {(reserve ? "the user sent it" : "usage is out of the reserve")}");
            if (h.HeldAs is { } place) heldSince = heldSince.Remove(place);
        });
        if (limitsBack.Count > 0) ReportHeld();
        var stillHeld = held.Where(h => h.WaitsForLimits).ToList();
        var free = freeSlots();
        // A manager's relay of his words (PastPace) held only by his hold (task 7b445bda) goes as soon as the hold is gone,
        // free slot or not: it skips the pace, as it would have had the task not been held.
        // A rebase nudge held while the pace was 0 goes the same way once the pace is above 0 again (SkipsPace).
        // Not one the setting's line holds cold (task 7b445bda, HeldCold): it stays held, rather than going only to be held
        // again by Deliver, a "held again" line in the usage log on every list until the reset.
        // Only the ones Deliver held cold (ColdReason): one held for a slot gets its plan when it goes, and Deliver holds it
        // cold then if its plan wakes a cold session, with the right words in the usage log (review of the branch).
        var coldHeld = held.Where(h => h.ColdReason is not null && HeldCold(h, ChosenSession(h.TaskId)).HasValue).ToList();
        // A rebase nudge or a red main's owner news (PastFullPace) skips the pace but not the line: one held cold goes with intoTurn below, or waits.
        // In the keeper's order: carry-ons after an account switch (carriesPastPace) can be more than the ceiling has room for.
        var relays = SessionKeeper.QueueOrder(held.Where(h => SkipsPace(h) && !heldByYou(h.TaskId) && !coldHeld.Contains(h)).OrderBy(h => h.HeldAs),
            h => tasks.Board.Tasks.TryFirst(t => t.Id == h.TaskId)).ToList();
        // INTO A TURN ALREADY RUNNING (Deskbar-reports #20, 2026-12-03). A message held while its session was idle stayed
        // held after the user's comments woke that session: two watch nudges waited behind a pace of 0 while the very
        // session they were for worked. A session in a turn reads its inbox at that turn's Stop, inside a turn the cap
        // already counts, so its messages go now, free slot or not (DeliverOnce's StartsTurn agrees: no hold for them).
        var intoTurn = held.Where(h => !stillHeld.Contains(h) && !relays.Contains(h) && !heldByYou(h.TaskId) && ChosenInTurn(h.TaskId, listed)).ToList();
        // A cold-held one waits whatever the slots say, unless its session is in a turn now (intoTurn: it wakes nothing).
        var waitsCold = coldHeld.Where(h => !intoTurn.Contains(h)).ToList();
        // MOVED OFF THIS PC (Deskbar task b34d2279): a message held for one of this PC's slots whose task's session now runs
        // on a server (SessionMover moved it there because this PC had no slot and the server had room) goes now, slot or
        // not. DeliverOnce plans it afresh, for the server (WakePlan.Server, which this PC's cap never holds), and holds it
        // again if it must. Without this it would wait for a slot here, for a session that is no longer here.
        var offHere = held.Where(h => !stillHeld.Contains(h) && !relays.Contains(h) && !intoTurn.Contains(h) && !heldByYou(h.TaskId)
            && !coldHeld.Contains(h) && ChosenHosted(h.TaskId)).ToList();
        // BESIDE THE BUSY MACHINE (Deskbar task c200edf4, PastBusy above): with no slot free because the machine is busy,
        // the messages it does not hold (a finished task's, a deploy check) go on the slots the usage would leave. Outside a
        // spell freeSlotsBesideBusy is freeSlots, so this adds nothing then.
        var besideBusy = free > 0 ? 0 : Math.Max(0, freeSlotsBesideBusy());
        var letGo = limitsBack.Select(h => h with { HeldAs = null }).Concat(moved).ToList();
        if (held.IsEmpty || free <= 0 && besideBusy <= 0 && relays.Count == 0 && intoTurn.Count == 0 && offHere.Count == 0) return letGo;
        // A task Petre held by hand keeps its messages until the hold is gone (task baf83d68), whatever slots are free.
        var bySlot = SessionKeeper.QueueOrder(held.Where(h => !stillHeld.Contains(h) && !relays.Contains(h) && !intoTurn.Contains(h) && !offHere.Contains(h) && !heldByYou(h.TaskId) && !waitsCold.Contains(h))
                    .Where(h => free > 0 || PastBusy(h)).OrderBy(h => h.HeldAs), h => tasks.Board.Tasks.TryFirst(t => t.Id == h.TaskId))
            .Take(free > 0 ? free : besideBusy).ToList();
        var going = relays.Concat(intoTurn).Concat(offHere).Concat(bySlot).ToList();
        held = held.RemoveRange(going);
        var now = DateTimeOffset.UtcNow;
        releasing = releasing.SetItems(going.Select(h => KeyValuePair.Create(h.HeldAs!.Value, (h.TaskId, now))));
        ReportHeld();
        going.ForEach(h =>
        {
            var turn = intoTurn.Contains(h);
            trace?.Invoke($"comment waker: {h.What} on {h.TaskId} goes, {(turn ? "its session is in a turn" : offHere.Contains(h) ? "its session runs on a server now" : "a slot is free")}");
            LogMessage(h.TaskId, turn
                ? UsageEvents.MessageGoesIntoTurn(h.What, LogTitleOf(h.TaskId), Waited(h))
                : UsageEvents.MessageGoes(h.What, LogTitleOf(h.TaskId), Waited(h)));
        });
        return letGo.Concat(going).ToList();
    }

    bool HeldByLimit(Guid taskId, string sessionId) =>
        tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId)?.Sessions.FirstOrDefault(s => s.Id == sessionId) is { } session && heldByLimit(session);

    // The retry of one stranded inbox: its words are taken out of the inbox as the delivery goes (Compose), so a waiter
    // that started meanwhile and this can never both deliver them, and are put back if no session can take them now.
    Delivery Unstranded(string sessionId, Stranded parked)
    {
        var taken = Maybe<string>.None;
        return new Delivery(parked.TaskId, "a stranded comment", _ => "")
        {
            ByUser = parked.ByUser,
            Chrome = parked.Chrome,
            Reason = parked.Reason,
            Retrying = parked,
            Quiet = true,
            // Still lapsed and still waiting when its turn in the queue comes; otherwise the waiter has it or will.
            StillDue = () => inbox.Lapsed(sessionId) && inbox.Waiting(sessionId),
            Compose = _ =>
            {
                taken = inbox.Take(sessionId);
                return Task.FromResult(taken.GetValueOrDefault(""));
            },
            Undelivered = () => taken.Tap(text => inbox.Deliver(sessionId, text)),
        };
    }

    // The skill a comment opens with, when knowsSkill says the task's sessions have it (task 29bdd158). An ask that throws
    // counts as no: the comment still goes, as plain words, rather than not at all.
    async Task<Maybe<string>> KnownSkill(TaskItem task, string markdown)
    {
        if (knowsSkill is null || ClaudeSkills.SkillOf(markdown.TrimStart()) is not { HasValue: true } named) return Maybe<string>.None;
        try
        {
            return await knowsSkill(task, named.Value) ? named : Maybe<string>.None;
        }
        catch (Exception e)
        {
            trace?.Invoke($"comment waker: could not tell whether /{named.Value} is a skill of {task.Id}: {e.Message}");
            return Maybe<string>.None;
        }
    }

    // The skill a comment opens with, when the task's sessions have it (KnownSkill) AND its file says Claude Code runs it
    // only when typed (userOnlySkill, ClaudeSkills.UserOnly; Deskbar-reports #13). A read that throws counts as no: the
    // comment then goes with the Skill tool request, as before this check existed.
    async Task<Maybe<string>> UserOnlySkill(TaskItem task, string markdown)
    {
        if (userOnlySkill is null || await KnownSkill(task, markdown) is not { HasValue: true } named) return Maybe<string>.None;
        try
        {
            return userOnlySkill(task, named.Value) ? named : Maybe<string>.None;
        }
        catch (Exception e)
        {
            trace?.Invoke($"comment waker: could not read whether /{named.Value} runs only when typed: {e.Message}");
            return Maybe<string>.None;
        }
    }

    // The file a typed-only skill is written in (skillFileOf). A read that throws counts as none: the session is then told
    // the skill did not run, which is what it was told before the file was looked for.
    Maybe<string> SkillFileOf(TaskItem task, string skill)
    {
        try
        {
            return skillFileOf(task, skill);
        }
        catch (Exception e)
        {
            trace?.Invoke($"comment waker: could not find the file of /{skill}: {e.Message}");
            return Maybe<string>.None;
        }
    }

    // --- typed comments waiting for an idle session (Deskbar-reports #13) ---------------------------------------------
    //
    // A typed comment (Delivery.Typing) can only go by a resume, and a background session is never stopped in the middle
    // of a turn. So one whose session is busy, or was handed something a moment ago, or whose resume was refused, waits
    // here, and every list (TypedDue) sends it again once none of the task's sessions is listed busy; Deliver then plans
    // it afresh, which for an idle background session is a stop and a resume with the comment as its prompt. In memory
    // only, like the slot holds: closing Deskbar drops it. It gives up, with a line in the thread, after TypedFor or
    // TypedMaxTries refused resumes, and silently when its task is closed. UI thread only.
    ImmutableList<Delivery> typedWaits = ImmutableList<Delivery>.Empty;

    /// <summary>How long a typed comment waits for its session to go idle before the thread says it did not run.</summary>
    static readonly TimeSpan TypedFor = TimeSpan.FromDays(1);

    /// <summary>How many refused resumes a typed comment gets, as MaxAttempts for a stranded one.</summary>
    const int TypedMaxTries = MaxAttempts;

    void WaitTyped(Delivery delivery)
    {
        var since = delivery.TypedSince ?? DateTimeOffset.UtcNow;
        if (DateTimeOffset.UtcNow - since >= TypedFor || delivery.TypedTries >= TypedMaxTries)
        {
            tasks.Note(delivery.TaskId, TypedGaveUpLine);
            GaveUp(delivery);
            return;
        }
        // Said in the thread the first time it waits (review of the branch): a comment that used to reach a busy session
        // at once now waits, and without a line it would look delivered while nothing happens.
        if (delivery.TypedSince is null) tasks.Note(delivery.TaskId, TypedWaitsLine);
        // Two typed comments on one task both wait, and go back into the queue in the order they came.
        typedWaits = typedWaits.Add(delivery with { TypedSince = since });
        // Its entry in the queue's file stays while it waits (Park, Finished).
        Park(delivery);
        trace?.Invoke($"comment waker: {delivery.What} on {delivery.TaskId} is a typed skill and waits for its session to be idle");
    }

    // The thread's line when a typed comment first waits (WaitTyped).
    internal const string TypedWaitsLine =
        "The comment's skill runs only when typed as the session's prompt, so it goes once the session has finished the turn it is in.";

    // The thread's line when a typed comment gives up (WaitTyped).
    internal const string TypedGaveUpLine =
        "The comment's skill did not run: it runs only when typed as the session's prompt, and its session did not become free to take it.";

    // Every list: typed comments whose task is closed are dropped, those past TypedFor say so, and those whose session is
    // not listed busy go back into the one queue, oldest first. ONLY THE SESSION IT GOES TO counts, picked as
    // CommentWake.PlanFor picks it (review of the branch: judging every session of the task, and any words left in an
    // inbox, could hold it all day behind an old session or a lapsed inbox nobody reads). Deliver then plans it afresh;
    // a session Restrained still holds back (handed something a moment ago) only puts it back here for the next list.
    IEnumerable<Delivery> TypedDue(IReadOnlyCollection<ClaudeAgent> listed)
    {
        if (typedWaits.IsEmpty) return [];
        var now = DateTimeOffset.UtcNow;
        typedWaits = typedWaits.Where(d => tasks.Board.Tasks.Any(t => t.Id == d.TaskId && t.IsOpen)).ToImmutableList();
        var expired = typedWaits.Where(d => now - (d.TypedSince ?? now) >= TypedFor).ToList();
        expired.ForEach(d =>
        {
            tasks.Note(d.TaskId, TypedGaveUpLine);
            GaveUp(d);
        });
        typedWaits = typedWaits.RemoveRange(expired);
        bool Free(Guid taskId) =>
            tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { } task
            // The session CommentWake.PlanFor would pick (SessionRank: live, then the last to write on the thread, then the
            // newest joined), so the typed comment waits on the session it will reach.
            && CommentWake.Chosen(task.Sessions, hasTranscript, task.Comments) is var chosen
            && !chosen.Map(session => listed.Any(agent => agent.SessionId == session.Id && agent.Busy)).GetValueOrDefault(false);
        var due = typedWaits.Where(d => Free(d.TaskId)).ToList();
        typedWaits = typedWaits.RemoveRange(due);
        return due;
    }

    // Recorded in the wake ledger as it lands (WakeLedger): a session that is busy reads it at its next Stop, and the
    // ledger's rule gives it to the turn that begins after this, not to the one running now. Stamped BEFORE the delivery,
    // since a live waiter may hand the words over and start that turn before Deliver returns. `recorded`: false for a
    // stranded retry's words landing again (Strand).
    // `turnBegan`, when the session's turn is running (MidTurnSince; only for a MidTurn delivery to a running session with
    // a live waiter, task 7bd78518): the message goes into its mid-turn file instead, for the mail hook. The
    // live waiter is required because only its registration at the turn's end folds that file into the inbox when no tool
    // call comes first. The list's Busy is the second witness, against a turn that ended with no Stop hook (an Esc, an API
    // error): the hooks alone would call it running until the next prompt, and a comment would wait in the mid-turn file
    // where the live waiter of a typed turn does not look. The list is up to about 15 s old, so a comment in the first
    // seconds of a turn goes to the inbox, which is the old way, and one in the seconds after such an end still goes to
    // the mid-turn file, read at the next turn's first tool call or at its end. The ledger records it as landing now, so
    // the turn after it is charged to it as before; a mid-turn hand-over starts no turn of its own.
    // `intoTurn`: the session was in a turn when the words landed (task b99ae6c5, WakeEntry.IntoTurn), so the entry is marked
    // as one that did not start the turn running now.
    // `comment`: his comment among the words (Deskbar task 3fa342e8), marked Sent once they are written. Before they are,
    // the task's earlier Sent comments are read if their inboxes are empty now (Unread): otherwise the new words would
    // fill the inbox again and keep those marked unread until the next claim.
    void Into(Guid taskId, string sessionId, string message, WakeReason reason, bool recorded = true, Maybe<DateTimeOffset> turnBegan = default,
        bool intoTurn = false, IReadOnlyCollection<Guid>? comment = null)
    {
        var landed = DateTimeOffset.UtcNow;
        Unread(taskId);
        (turnBegan.TryGetValue(out var began) ? inbox.DeliverNow(sessionId, message, began) : inbox.Deliver(sessionId, message))
            .Tap(() => trace?.Invoke($"comment waker: a comment is in {sessionId}'s {(turnBegan.HasValue ? "mid-turn file" : "inbox")}"))
            .Tap(() => { if (recorded) recordWake(new WakeEntry(landed, sessionId, Maybe.From(taskId), reason, intoTurn)); })
            .Tap(() => tasks.MarkComments(comment ?? [], CommentMark.Sent))
            .TapError(e => tasks.Note(taskId, e));
    }

    // Since when a session counts as in the middle of a turn, for a comment (task 7bd78518): its hooks say a turn runs
    // (TurnRunning) and the list shows it busy (Into's comment says why both), or Deskbar put a message into its live
    // waiter's inbox within HandedLately (waiterTook). In that last case the list may not show the turn yet (it is up to
    // about 15 s old) and the prompt hook may not have come, but the waiter takes the message and ends, so the inbox has
    // no reader until the turn's Stop: a follow-up put there waited for the turn's end, while one a few seconds later went
    // to the mid-turn file and arrived first (review of the branch). The moment of the hand-off is the turn's start for
    // DeliverNow's check: a waiter registered after it means that turn has ended.
    Maybe<DateTimeOffset> MidTurnSince(string sessionId, IReadOnlyCollection<ClaudeAgent> listed) =>
        listed.Any(agent => agent.SessionId == sessionId && agent.Busy) && TurnRunning(sessionId) is { HasValue: true } running
            ? running
            : waiterTook.TryGetValue(sessionId, out var took) && DateTimeOffset.UtcNow - took < HandedLately
                ? took
                : Maybe<DateTimeOffset>.None;

    // When Deskbar last put a message into each session's inbox while its waiter was alive (MidTurnSince). UI thread only.
    ImmutableDictionary<string, DateTimeOffset> waiterTook = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // When the session's running turn began, by its hooks: a prompt (TaskService.TurnsStarted, UserPromptSubmit) with no
    // Stop after it (TurnsEnded). None when it is between turns, or Deskbar has seen no prompt of it since it started.
    // Both are written on the UI thread, as this runs, so they agree with each other here.
    Maybe<DateTimeOffset> TurnRunning(string sessionId) =>
        tasks.TurnsStarted.TryGetValue(sessionId, out var began)
        && !(tasks.TurnsEnded.TryGetValue(sessionId, out var ended) && ended >= began)
            ? began
            : Maybe<DateTimeOffset>.None;

    public void Dispose()
    {
        subscription.Dispose();
        marks.Dispose();
    }
}
