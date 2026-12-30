using System.Collections.Immutable;
using System.IO;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App.Remote;

// "RESTART ON" (server-first placement PR 3b; the pure rules are Core's SessionMove, the design is
// docs/superpowers/specs/2026-12-12-server-first-placement-design.md, "Restart on another machine (PR 3b)").
//
// Moves a task's latest session to another machine and resumes it there, with its conversation. One move per task at a
// time. The order is chosen so nothing is lost and nothing runs twice:
//   1. refusals that need nothing slow (no session, the target, a turn under way) come back at once, to the menu or the pipe;
//   2. the work must be on origin: checked by this PC's git for a session here, by the server for a hosted one (the leave
//      act, which also ends it there); refused with the reason, nothing stopped. Toward THIS PC a server's refusal does not
//      stop it (HereAnyway, Deskbar-reports #104): the session is ended there with its folder left as it is, and comes here;
//   3. the session is ended where it runs (End here, the leave act there), so two copies never run;
//   4. the transcript is fetched (from the mirror, caught up once more, for a hosted session) and sent to the target in
//      chunks (TranscriptPut, each answered), or copied into this PC's projects folder for a move here;
//   5. the task's StartOn is set to the target, so its later sessions start there too, and the session is resumed there:
//      through HostedStarts (a resume start pinned to that server) or ClaudeSessions.ResumeWith (here).
// Each step that ends the move says why in the task's thread; the steps that went say where the session went.
//
// After the review of PR 3b: the pushed check reads every folder the session worked in (its transcript's cwd and worktrees,
// SessionMove.WorkFolders), not only the one it joined from; a second restart, or a comment, waits while a restart is on
// its way (Moving, CommentWaker.Moving); the session's entries name the target before its resume is sent (TaskService.
// MovedTo), so the machine it left can neither take it back nor end it; and a move Deskbar stops in the middle of (its own
// exit) is said in the thread at the next start (UnderWay).
//
// A MOVE CARRIES ITS WORK (Deskbar task 203b7362; Core's WorkCarry has the rules). Step 2 no longer refuses work origin
// lacks when both ends can carry it (LinkFeatures.WorkCarry): from here, the folder is packed before the session ends and
// the package goes to the server beside the transcript, applied there before the resume (StartHosted.CarriesWork); from a
// server, the leave act packs it there (HostedActKind.CarryWork) and this PC fetches it (WorkWant), then applies it in the
// session's folder here, or sends it on to the next server. Every source keeps its folder as it was and a backup ref, so an
// apply that refuses loses nothing: the move then goes on without the work and says where it stayed.
//
// A BIG, COLD SESSION IS COMPACTED WHERE IT ARRIVES (Deskbar task 7fa337d4), so nothing here does it: on a server between the
// transcript's placing and the resume (RemoteHosting.Run), on this PC inside ResumeWith, as before any message's wake. A
// warm session is not: its cache survives a move between machines signed in to the same Claude account.
//
// Threads: called on the UI thread (a menu click, the pipe); every await comes back to it, where the tasks live. The
// transcript is read off it, one chunk at a time.
public sealed class SessionMover : IDisposable
{
    // How long the server may take to check its folder and end the session, and to stage one chunk.
    static readonly TimeSpan LeaveWithin = TimeSpan.FromSeconds(90);
    static readonly TimeSpan ChunkWithin = TimeSpan.FromSeconds(60);
    // How long the mirror may take to catch up with an ended session's last bytes.
    static readonly TimeSpan CatchUpWithin = TimeSpan.FromMinutes(2);

    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly IGit git;
    readonly HostedStarts starts;
    readonly HostedTranscripts mirror;
    readonly ClaudeSessions sessions;
    readonly Func<Guid, TaskSession, string, string, TimeSpan, Task<Result<HostedActDone>>> askServer;
    readonly Func<TaskItem, TaskSession, bool> working;
    readonly Func<string?> reposFolder;
    readonly Func<string> model;
    readonly Action? approveAccounts;
    readonly string claudeHome;
    readonly Action<string> trace;
    readonly CompositeDisposable subscriptions = new();
    // The moves under way, on disk while the session may already be ended where it ran and is not yet resumed anywhere
    // (review of PR 3b): one left there at start-up was cut short by Deskbar's own exit, and its thread is told so.
    readonly string underWayFile;
    // The tasks whose move is under way (UI thread), and the chunk each transfer waits on, by its move id (any thread).
    ImmutableHashSet<Guid> moving = [];
    ImmutableDictionary<Guid, TaskCompletionSource<TranscriptPutDone>> chunks = ImmutableDictionary<Guid, TaskCompletionSource<TranscriptPutDone>>.Empty;
    // The part of a server's packed work each fetch waits on, by its ask id (any thread), and where packages wait here.
    ImmutableDictionary<Guid, TaskCompletionSource<WorkPart>> parts = ImmutableDictionary<Guid, TaskCompletionSource<WorkPart>>.Empty;
    readonly string packages;

    /// <param name="askServer">An act for a hosted session, answered by its server (HostedActSender.Ask): the leave act.</param>
    /// <param name="working">Whether Claude is in a turn on the session (ClaudeTaskActions.InTurn).</param>
    /// <param name="claudeHome">This PC's Claude Code folder, whose projects folder a session moved here is resumed from.</param>
    public SessionMover(TaskService tasks, IRemoteLink link, IGit git, HostedStarts starts, HostedTranscripts mirror, ClaudeSessions sessions,
        Func<Guid, TaskSession, string, string, TimeSpan, Task<Result<HostedActDone>>> askServer, Func<TaskItem, TaskSession, bool> working,
        Func<string?> reposFolder, Func<string> model, string claudeHome, string stateFolder, Action<string> trace,
        System.Reactive.Concurrency.IScheduler? ui = null, Action? approveAccounts = null)
    {
        // Deskbar task ca4f20b4: approves the moves between this PC's Claude accounts and the ones the servers reported
        // (ClaudeAccountSwitch.ApproveCarried), run on the pool right before a session moved here resumes (ToHere). None by
        // default (the tests): nothing is approved, as before.
        this.approveAccounts = approveAccounts;
        underWayFile = Path.Combine(stateFolder, "moves-under-way.json");
        packages = Path.Combine(stateFolder, "moves");
        this.tasks = tasks;
        this.link = link;
        this.git = git;
        this.starts = starts;
        this.mirror = mirror;
        this.sessions = sessions;
        this.askServer = askServer;
        this.working = working;
        this.reposFolder = reposFolder;
        this.model = model;
        this.claudeHome = claudeHome;
        this.trace = trace;
        // The server's answer to a chunk, on the link's pool thread: it only completes the wait, whose continuation runs on
        // the UI thread that awaited it.
        subscriptions.Add(link.FromServer.Of<TranscriptPutDone>().Subscribe(m =>
        {
            if (chunks.TryGetValue(m.Message.Move, out var waiting)) waiting.TrySetResult(m.Message);
        }));
        subscriptions.Add(link.FromServer.Of<WorkPart>().Subscribe(m =>
        {
            if (parts.TryGetValue(m.Message.Ask, out var waiting)) waiting.TrySetResult(m.Message);
        }));
        CutShort();
        // The moves a session asked for at the end of its turn are tried every few seconds (RestartAfterTurn). Only with a
        // scheduler on the UI thread, where the tasks live; a copy built without one (tests) never queues one.
        this.ui = ui;
        if (ui is not null)
        {
            subscriptions.Add(Observable.Interval(AfterTurnPoll, ui).Where(_ => !afterTurn.IsEmpty).Subscribe(_ => DueAfterTurn()));
            // Sessions waiting out a busy machine go where there is room (Deskbar task 06a12c6c, below).
            subscriptions.Add(Observable.Interval(BusyMove.Poll, ui).Subscribe(_ => DueBusyMoves()));
        }
    }

    // ---- a session waiting out a busy machine, or a wake waiting for a slot, moves where there is room ----
    // ---- (Deskbar tasks 06a12c6c and b34d2279, Core's BusyMove) ----
    //
    // Every BusyMove.Poll: the sessions that ended their turn to wait out a busy machine (ClaudeSessions.WaitingOutBusy),
    // and the tasks on this PC whose wake waits for a free slot (ClaudeSessions.WaitingForSlot), are looked at, and the first one with somewhere to go (HostedStarts.RoomFor: placement's answer with its own machine
    // skipped) is moved there through the same steps as "Restart on", with three differences (`auto` below): the task is
    // not pinned to the target, a refusal before anything was stopped only goes to the trace (the session keeps waiting
    // where it is, as before this existed), and the resumed session is told it may carry on. One automatic move at a time,
    // so placement's next answer sees the machine the last one went to busier; each task at most once per BusyMove.Cooldown.

    // When each task was last tried (UI thread; memory only: after a restart a waiting session may be tried at once).
    ImmutableDictionary<Guid, DateTimeOffset> busyTried = ImmutableDictionary<Guid, DateTimeOffset>.Empty;

    // The servers an automatic move of a task found unable to build its repository (CannotBuild), and when (UI thread, memory
    // only). Placement skips them for that task, or it would pick the same one, the one with most room, at every try.
    ImmutableDictionary<(Guid Task, Guid Server), DateTimeOffset> unbuildable = ImmutableDictionary<(Guid, Guid), DateTimeOffset>.Empty;

    // Whether an automatic move is under way now.
    bool busyMoving;

    void DueBusyMoves()
    {
        if (busyMoving || ui is null) return;
        var now = ui.Now;
        // Forgotten once the cooldown is over, so the memory does not grow.
        busyTried = busyTried.Where(pair => !BusyMove.Due(pair.Value, now)).ToImmutableDictionary();
        unbuildable = unbuildable.Where(pair => now - pair.Value < BusyMove.CannotBuildFor).ToImmutableDictionary();
        // The sessions waiting out a busy machine first (they were told to stop mid-work), then the tasks whose wake waits
        // for a free slot on this PC (Deskbar task b34d2279, BusyMove's header): the same rules and cooldown for both, one
        // task once even if it is in both lists.
        var next = sessions.WaitingOutBusy().Select(pair => (pair.Task, pair.Session, Why: BusyMove.Why.Busy))
            .Concat(sessions.WaitingForSlot().Select(pair => (pair.Task, pair.Session, Why: BusyMove.Why.Slot)))
            .DistinctBy(item => item.Task.Id)
            .Where(item => !busyTried.ContainsKey(item.Task.Id) && !Moving(item.Task.Id))
            .Select(item => (item.Task, item.Session, item.Why, Target: starts.RoomFor(item.Task, item.Session,
                unbuildable.Keys.Where(key => key.Task == item.Task.Id).Select(key => key.Server))))
            .TryFirst(item => item.Target.HasValue);
        if (next.HasNoValue) return;
        var (task, session, why, target) = next.Value;
        busyTried = busyTried.SetItem(task.Id, now);
        trace(why == BusyMove.Why.Slot
            ? $"session mover: {task.Id}'s wake waits for a free slot on {MachineOf(session)}; {target.Value.Label} has room, so it moves there"
            : $"session mover: {task.Id} waits out a busy {MachineOf(session)}; {target.Value.Label} has room, so it moves there");
        // The target by id, or "here": Resolve takes both, and an id cannot mean another server.
        var begun = Begin(task, target.Value.Server.Match(id => id.ToString(), () => SessionHosting.Here), auto: why);
        if (begun.IsFailure)
        {
            trace($"session mover: {task.Id} stays on {MachineOf(session)}: {begun.Error}");
            return;
        }
        busyMoving = true;
        _ = BusyMoveEnds(begun.Value.Done);
    }

    // Move never faults (it says every failure), so this only waits for it to end.
    async Task BusyMoveEnds(Task done)
    {
        try
        {
            await done;
        }
        finally
        {
            busyMoving = false;
        }
    }

    // ---- a session that moves itself once its turn ends (Deskbar task baf4e710) ----
    //
    // A session on a server that finds its task needs this PC (infisical, production, a browser sign-in) used to park its
    // task with "needs Petre's PC" and wait for him to move it. It can run `task restart <id> --on here` itself, but that
    // is refused while Claude is in a turn, and the session running the command is always in one. So `--after-turn` queues
    // the move: it is tried every AfterTurnPoll and made once the turn has ended, up to AfterTurnWithin; a refusal other
    // than "in a turn" ends it with the reason in the thread, as a move's refusal always lands there. While it is queued,
    // comments wait as they do for a move under way (Moving), or one would start the session's next turn on the server.
    //
    // A MOVE THE SESSION ASKED FOR AND DID NOT GET IS TOLD TO IT (Deskbar-reports #205). It ended its turn counting on the
    // move, and only the task's thread heard that the move had failed, so on 2026-12-25 the task sat idle from the give-up
    // at 07:56 until the stalled ask at 09:34. Now the session gets the reason as a nudge (TellNotMoved), whether the turn
    // outlasted the wait, the move could not begin, or the server refused to let it go.

    static readonly TimeSpan AfterTurnPoll = TimeSpan.FromSeconds(5);
    static readonly TimeSpan AfterTurnWithin = TimeSpan.FromMinutes(30);

    readonly System.Reactive.Concurrency.IScheduler? ui;
    // The queued moves by task: where to, the target's label for the thread's lines ("This PC", not "here"), and until
    // when the turn may take to end (UI thread).
    // Asked: the session itself asked for the move, so it is told when the move fails (TellNotMoved).
    ImmutableDictionary<Guid, (string Where, string Label, DateTimeOffset Until, bool Asked)> afterTurn =
        ImmutableDictionary<Guid, (string, string, DateTimeOffset, bool)>.Empty;

    /// <summary>Whether a session waits for its turn to end to be moved (App's restart holds: the queue is not saved).</summary>
    public bool HasQueuedMoves => !afterTurn.IsEmpty;

    /// <summary>Whether a move is under way now (App's restart holds: a restart would cut it short).</summary>
    public bool MovesUnderWay => !moving.IsEmpty;

    /// <summary>
    /// `task restart &lt;id&gt; --on &lt;where&gt; --after-turn`: the move at once when Claude is not in a turn on the session,
    /// otherwise queued until the turn ends (see above). Every other refusal answers at once, as Restart's does.
    /// <paramref name="byUser"/>: the "Restart on" menu, his click (Deskbar task cb18e0a0), so the thread says he asked
    /// for it, not the session.
    /// </summary>
    // THE MENU WAITS FOR THE TURN TOO (Deskbar task cb18e0a0). "Restart on" used to refuse a session in a turn with
    // SessionMove.InTurnRefusal ("Stop it, or wait for the turn to end, then restart it"), which left him to watch for
    // the turn's end and click again. He asked: "it should take to the other pc once claude's turn is done". So the menu
    // queues the move the way `--after-turn` does, and the same poll makes it once the turn has ended; a refusal at that
    // point (work not pushed, say) lands in the thread with its reason, as every move's does. Clicking another machine
    // while one is queued replaces it (the queue is keyed by task).
    public Result<string> RestartAfterTurn(TaskItem task, string where, bool byUser = false)
    {
        if (ui is null) return Restart(task, where);
        var asked = afterTurn.TryGetValue(task.Id, out var waiting) && waiting.Asked;
        var begun = Begin(task, where);
        // One that was queued already is told by Begin.
        if (begun.IsSuccess && !byUser && !asked) _ = TellIfNotMoved(task.Id, where, begun.Value);
        if (begun.IsSuccess || begun.Error != SessionMove.InTurnRefusal) return begun.Map(b => b.Answer);
        // Said by the target's label ("This PC" or the server's name), not the word typed: "restarts the session on here"
        // read as nonsense in the queued answer (Deskbar-reports #140). Begin got as far as the turn, so the word resolved.
        var session = SessionMove.SessionOf(task).Value;
        var label = SessionMove.Resolve(where, session.Host, link.Servers, ThisPc.Running([])).Map(t => t.Label).GetValueOrDefault(where);
        // A second click on the machine already queued (review of task cb18e0a0): nothing new to say, no second hold sent,
        // and the deadline stays where the first click put it.
        if (afterTurn.TryGetValue(task.Id, out var queued) && queued.Where.Equals(where, StringComparison.OrdinalIgnoreCase))
            return Result.Success($"Queued already: once Claude's turn ends, Deskbar restarts the session on {label}.");
        // His click on another machine replaces the session's own request, and the session still counts on a move.
        afterTurn = afterTurn.SetItem(task.Id, (where, label, ui.Now + AfterTurnWithin, !byUser || queued.Asked));
        trace($"session mover: {task.Id} moves to {label} once its turn ends");
        Say(task.Id, byUser
            ? $"Claude is in a turn, so the session moves to {label} once the turn ends; Deskbar restarts it there with its conversation."
            : $"The session asked to move to {label} once its turn ends; Deskbar restarts it there with its conversation.");
        ServerHold(task.Id, session, "");
        return Result.Success(byUser
            ? $"Queued: once Claude's turn ends, Deskbar restarts the session on {label} with its conversation."
            : $"Queued: once this turn ends, Deskbar restarts the session on {label} with its conversation. "
              + "Commit and push your work if you have not, then end your turn now. A command you left running in the background stops with the move.");
    }

    // THE SERVER HOLDS THE SESSION'S WAITER FOR THE MOVE (Deskbar-reports #140, #141 and #142; CommentInbox.Leaving.cs has
    // the measurement). A session queued here from a server is in its turn, and words that reached its inbox there before
    // the queue (comments sent mid-turn, folded in at its Stop) used to wake it on the server the moment the turn ended,
    // before this PC's poll saw the end: the next turn ran there, and the session took the move for a failure. So the
    // server is told now, and its waiter leaves those words for the leave act, which hands them back for the resume
    // (HostedActDone.Unread, ResumeWithUnread). Only to a server that offers it; an older one is not asked, and the move
    // then waits for whatever turn those words start, as before. Never fails the queue: a hold that did not go is traced.
    //
    // The same act, with its Text, also takes the hold away when the move is off (HostedActKind.ReleaseHold: the queue was
    // dropped, or the move failed), and drops the server's copy of the unread words once the session resumed elsewhere
    // with them (HostedActKind.ForgetUnread).
    void ServerHold(Guid taskId, TaskSession session, string text)
    {
        if (!session.Host.TryGetValue(out var server) || !link.Servers.Find(server).Map(s => s.Offers(LinkFeatures.HoldForMove)).GetValueOrDefault(false))
            return;
        var what = text.Length == 0 ? "hold" : text;
        _ = askServer(taskId, session, HostedActKind.HoldForMove, text, HoldWithin).ContinueWith(held =>
        {
            var said = held.IsFaulted ? held.Exception?.GetBaseException().Message : held.Result.IsFailure ? held.Result.Error : null;
            trace(said is null
                ? $"session mover: {MachineOf(session)} did {what} for {session.Id}'s move"
                : $"session mover: {MachineOf(session)} did not {what} for {session.Id}'s move: {said}");
        }, TaskScheduler.Default);
    }

    // How long the hold's answer may take; it is a file written on the server, so seconds at most.
    static readonly TimeSpan HoldWithin = TimeSpan.FromSeconds(30);

    void DueAfterTurn()
    {
        foreach (var (taskId, (where, label, until, asked)) in afterTurn.ToList())
        {
            var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId);
            if (task is null || !task.IsOpen)
            {
                afterTurn = afterTurn.Remove(taskId);
                // The move is off: the server's hold on the session's waiter goes with it (review of the fix, finding 4).
                if (task is not null) SessionMove.SessionOf(task).Tap(s => ServerHold(taskId, s, HostedActKind.ReleaseHold));
                continue;
            }
            var begun = Begin(task, where);
            var inTurn = begun.IsFailure && begun.Error == SessionMove.InTurnRefusal;
            if (inTurn && ui!.Now < until) continue;
            var why = inTurn ? $"its turn did not end within {AfterTurnWithin.TotalMinutes:0} minutes." : begun.IsFailure ? begun.Error : "";
            if (begun.IsFailure) Say(taskId, $"The session was not restarted on {label}: {why}");
            // Dropped without beginning: the hold goes (a move that began releases it itself when it fails, in Move).
            if (begun.IsFailure) SessionMove.SessionOf(task).Tap(s => ServerHold(taskId, s, HostedActKind.ReleaseHold));
            // Begun: the move's own steps and outcome land in the thread from here, as for any restart.
            afterTurn = afterTurn.Remove(taskId);
            // Last, once nothing says the task is moving any more, so the nudge is not held for a move (CommentWaker.Moving).
            // A move that began tells it by itself (Begin).
            if (asked && begun.IsFailure) SessionMove.SessionOf(task).Tap(s => TellNotMoved(taskId, s, where, label, why));
        }
    }

    // Waits for a move the session asked for to end, and tells it when it was not moved. Move never faults (it says every
    // failure) and takes the task out of `moving` before it completes.
    async Task TellIfNotMoved(Guid taskId, string where, Begun begun)
    {
        var moved = await begun.Done;
        if (moved.IsFailure) TellNotMoved(taskId, begun.Session, where, begun.Label, moved.Error);
    }

    // Only while the session still runs on the machine it asked to leave (`from`, as it was then: a move here names this PC
    // on the board before its resume). One a failed move had already ended is not woken: it may be on its way
    // to the target, and a resume here would run it twice. The thread's line says how to go on then. The nudge takes the
    // watch's road (CommentWaker): into the running turn's inbox, or it wakes the idle session, on its server too, and it is
    // kept across a restart of Deskbar.
    // By machine name: a session on a server would read "This PC" as the server.
    void TellNotMoved(Guid taskId, TaskSession from, string where, string label, string why)
    {
        var session = tasks.Board.Tasks.TryFirst(t => t.Id == taskId)
            .Bind(t => t.Sessions.TryFirst(s => s.Id == from.Id && s.Host == from.Host && s.IsLive));
        if (session.HasNoValue) return;
        trace($"session mover: {session.Value.Id} is told it was not moved to {label}");
        static string Name(string machine) => machine.Equals(SessionMove.HereTarget.Label, StringComparison.OrdinalIgnoreCase) ? Environment.MachineName : machine;
        tasks.SendWatchNudge(new WatchNudge(taskId, SessionMove.NotMoved(taskId, Name(MachineOf(session.Value)), Name(label), where, why)));
    }

    /// <summary>
    /// Whether the task's session is being moved: a move under way here, or its resume waiting for or sent to its target
    /// and not joined yet (HostedStarts.Resuming). Comments wait meanwhile (CommentWaker.Moving): sent now, they would wake
    /// the session on the machine it left, or start a fresh one beside the resume.
    /// </summary>
    public bool Moving(Guid taskId) => moving.Contains(taskId) || afterTurn.ContainsKey(taskId) || starts.Resuming(taskId);

    /// <summary>
    /// The machines the task's latest session can move to now, for the "Restart on" menu; empty for a task with no session,
    /// one whose move is under way, or when no other machine can take it.
    /// </summary>
    public IReadOnlyList<MoveTarget> Targets(TaskItem task) =>
        moving.Contains(task.Id) ? []
        // A restart not sent yet may be replaced (second review of PR 3b): the targets are counted from where the session ran.
        : starts.UnsentResume(task.Id, out var origin) ? SessionMove.SessionOf(task).Map(_ => SessionMove.Targets(origin, link.Servers)).GetValueOrDefault([])
        : starts.Waits(task.Id) ? []
        : SessionMove.SessionOf(task).Map(s => SessionMove.Targets(s.Host, link.Servers)).GetValueOrDefault([]);

    /// <summary>
    /// `task restart &lt;id&gt; --on &lt;where&gt;` and the menu's "Restart on": the refusals that need nothing slow, at once;
    /// otherwise the move begins and the answer says so. Its steps and its end land in the task's thread.
    /// </summary>
    public Result<string> Restart(TaskItem task, string where) => Begin(task, where).Map(begun => begun.Answer);

    // How long `task restart` waits for the move's own checks (report Deskbar-reports #88) before it answers that the move
    // began. Well inside the control client's 30 s reply wait; the checks are git reads, a transcript read and, for a new
    // branch, one push, so they almost always finish well before this.
    static readonly TimeSpan ChecksWithin = TimeSpan.FromSeconds(15);

    /// <summary>
    /// `task restart &lt;id&gt; --on &lt;where&gt;` from the command line (Deskbar-reports #88): as <see cref="Restart"/>, but the
    /// answer waits, up to <see cref="ChecksWithin"/>, for the checks the move makes before it changes anything (the
    /// transcript is here, the work is on origin, the folder can go to the server). A refusal there used to land only in the
    /// thread while the command had already answered "Restarting" with exit 0; now it is the command's failure, the way "Claude
    /// is in a turn" already was. Past the checks, or past the wait, the answer is the usual "Restarting ..." and the rest
    /// lands in the thread as before. The thread still gets the refusal too, for whoever reads the task there.
    /// </summary>
    public async Task<Result<string>> RestartChecked(TaskItem task, string where)
    {
        var begun = Begin(task, where);
        if (begun.IsFailure) return Result.Failure<string>(begun.Error);
        var checks = begun.Value.Checked;
        if (await Task.WhenAny(checks, Task.Delay(ChecksWithin)) != checks) return begun.Value.Answer;
        var passed = await checks;
        return passed.IsSuccess ? begun.Value.Answer : Result.Failure<string>(passed.Error);
    }

    // A move that began: the answer to give at once, and the move's checks (Checked), which complete with success once the
    // move is past every refusal that leaves the session as it was, or with the refusal's sentence (the one the thread gets).
    // Done completes once the move ended, either way, with success or the reason it failed. Session and Label: the session
    // as it was before the move, and the target as the thread names it.
    sealed record Begun(string Answer, Task<Result> Checked, Task<Result> Done, TaskSession Session, string Label);

    // auto: why Deskbar moves it by itself (DueBusyMoves: off a busy machine, or a wake waiting for a slot here); null for his
    // click or a session's own restart.
    Result<Begun> Begin(TaskItem task, string where, BusyMove.Why? auto = null)
    {
        if (moving.Contains(task.Id)) return Result.Failure<Begun>("A move of this task's session is under way already.");
        // A start or a restart on its way to a server (review of PR 3b, finding 3): a second restart now would put the
        // session on two machines. A restart not sent yet is the exception (second review, finding 1): the new one
        // replaces it, so a target that cannot take it is not waited on for good. Its session counts as where it ran.
        var replaces = starts.UnsentResume(task.Id, out var origin);
        if (!replaces && starts.Waits(task.Id))
            return Result.Failure<Begun>("A start of this task is on its way to a server. Wait until it runs there, then restart it.");
        if (!task.IsOpen) return Result.Failure<Begun>("The task is closed; reopen it first.");
        if (SessionMove.SessionOf(task) is not { HasValue: true } found)
            return Result.Failure<Begun>($"The task has no session to restart. Start one where you want it: task start {task.Id} --on {where}");
        var session = replaces ? found.Value with { Host = origin } : found.Value;
        // Only the latest session moves, so another one still running would be left behind, working beside the moved one
        // (second review, finding 2): it is ended first, by him.
        if (task.Sessions.FirstOrDefault(s => s.IsLive && s.Id != session.Id) is { } other)
            return Result.Failure<Begun>($"Session {Short(other.Id)} of this task still runs{(other.Hosted ? $" on {MachineOf(other)}" : "")}. End it first, then restart.");
        // This PC's own machine name means this PC, as "here" does (Deskbar-reports #140): a session on a server that was
        // told to move to DESKTOP-X typed that name and was refused with "No paired server is called DESKTOP-X".
        var target = SessionMove.Resolve(where, session.Host, link.Servers, ThisPc.Running([]));
        if (target.IsFailure) return Result.Failure<Begun>(target.Error);
        if (session.IsLive && working(task, session)) return Result.Failure<Begun>(SessionMove.InTurnRefusal);
        // From a server, that server must be there to check its folder and end the session; from here, the folder must be.
        if (session.Host.TryGetValue(out var from) && !link.Servers.Find(from).Map(s => s.Offers(LinkFeatures.SessionMove)).GetValueOrDefault(false))
            return Result.Failure<Begun>($"{MachineOf(session)} is not connected (or runs an older Deskbar), so its folder cannot be checked and the session cannot leave it now.");
        if (session.Folder.Length == 0 || (!session.Hosted || target.Value.Here) && !Directory.Exists(session.Folder))
            return Result.Failure<Begun>($"The session's folder {session.Folder} is not on this PC any more, so it cannot move {(session.Hosted ? "here" : "from here")}.");
        if (replaces && !starts.Withdraw(task.Id))
            return Result.Failure<Begun>("The waiting restart was sent to its server just now. Wait until it runs there, then restart it.");
        moving = moving.Add(task.Id);
        // Whatever move begins takes the place of one queued for the end of the turn (his "Restart on" a moment after the
        // turn ended, before the poll). Left queued, the next poll would find this one under way, call the queued one
        // failed and take the server's hold away in the middle of the move.
        var askedFor = afterTurn.TryGetValue(task.Id, out var queued) && queued.Asked;
        afterTurn = afterTurn.Remove(task.Id);
        // The line BusyPause reads as waiting goes at once (Deskbar task 06a12c6c): while it stood, a spell ending during the
        // move would send the session a carry-on on the machine it is leaving. A refusal before anything stopped puts it back.
        if (auto.HasValue)
            tasks.SetStatusLine(task.Id, BusyMove.MovingLine(target.Value.Label))
                .TapError(e => trace($"session mover: no status line on {task.Id}: {e}"));
        Noted(task.Id, session.Id, MachineOf(session), target.Value.Label, under: true);
        trace($"session mover: {task.Id} moves {session.Id} from {MachineOf(session)} to {target.Value.Label}");
        // Completed by the move once it is past its last refusal that leaves the session as it was (Passed), or with the
        // refusal; RunContinuationsAsynchronously so a waiting `task restart` never runs inside the move's own step.
        var checks = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = Move(task.Id, session, target.Value, checks, auto, task.StatusLine);
        var begun = new Begun($"Restarting the session on {target.Value.Label}; the steps land in the task's thread.", checks.Task, done, session, target.Value.Label);
        if (askedFor) _ = TellIfNotMoved(task.Id, where, begun);
        return begun;
    }

    // line: the task's status line before an automatic move, put back when the move is refused before anything stopped.
    async Task<Result> Move(Guid taskId, TaskSession session, MoveTarget target, TaskCompletionSource<Result> checks, BusyMove.Why? auto = null, string line = "")
    {
        var from = MachineOf(session);
        try
        {
            var moved = await (session.Hosted ? FromServer(taskId, session, target, checks, auto) : FromHere(taskId, session, target, checks, auto));
            // A move from a server that failed takes away the hold a queued move put on its waiter there, so the session's
            // later Stops are not held for a move that is not coming (review of the fix, finding 4).
            if (moved.IsFailure && session.Hosted) ServerHold(taskId, session, HostedActKind.ReleaseHold);
            var said = moved.Match(
                went => went,
                why => $"The session was not restarted on {target.Label}: {why}");
            Settle(taskId, target, checks, auto, line, moved.Map(_ => said), said);
            // A refusal before Passed is the waiting command's answer, in the thread's words; one after it changes nothing
            // (the checks were already answered with success).
            checks.TrySetResult(moved.IsSuccess ? Result.Success() : Result.Failure(said));
            trace($"session mover: {taskId} from {from} to {target.Label}: {(moved.IsSuccess ? "moved" : moved.Error)}");
            return moved.IsSuccess ? Result.Success() : Result.Failure(moved.Error);
        }
        catch (Exception e)
        {
            // Every step returns a Result; a fault is still said, so a move never ends in silence.
            trace($"session mover: {taskId} failed: {e}");
            Settle(taskId, target, checks, auto, line, Result.Failure<string>(e.Message), $"The session was not restarted on {target.Label}: {e.Message}");
            checks.TrySetResult(Result.Failure($"The session was not restarted on {target.Label}: {e.Message}"));
            return Result.Failure(e.Message);
        }
        finally
        {
            moving = moving.Remove(taskId);
            Noted(taskId, session.Id, from, target.Label, under: false);
        }
    }

    // How a move's end lands. An automatic move refused before anything stopped (Checked not answered yet) left the session
    // as it was, waiting where it is: only the trace hears of it, and its waiting line comes back, or every cooldown would
    // write the same refusal into the thread. Past that point the thread is told, as for any move, and a failed automatic
    // move's line says so in place of "Moving to". Either line only replaces "Moving to": one written meanwhile (his hold,
    // the resume's own "Waits for") stays.
    void Settle(Guid taskId, MoveTarget target, TaskCompletionSource<Result> checks, BusyMove.Why? auto, string line, Result<string> moved, string said)
    {
        if (auto.HasValue && moved.IsFailure && !checks.Task.IsCompleted)
        {
            StillMoving(taskId, target.Label, line);
            return;
        }
        Say(taskId, said);
        if (auto.HasValue && moved.IsFailure) StillMoving(taskId, target.Label, $"Move to {target.Label} failed; see the thread");
    }

    // The task's line becomes `line` only while it still says the automatic move to `to` is under way.
    void StillMoving(Guid taskId, string to, string line)
    {
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { } task && task.StatusLine == BusyMove.MovingLine(to))
            tasks.SetStatusLine(taskId, line).TapError(e => trace($"session mover: no status line on {taskId}: {e}"));
    }

    // ---- from this PC ----

    async Task<Result<string>> FromHere(Guid taskId, TaskSession session, MoveTarget target, TaskCompletionSource<Result> checks, BusyMove.Why? auto)
    {
        if (sessions.TranscriptOf(session) is not { HasValue: true } transcript)
            return Result.Failure<string>("its transcript is not on this PC, so there is no conversation to carry over.");
        // Every folder it worked in must be on origin (review of PR 3b, finding 1): a session that entered a worktree after
        // joining commits there, so the folder it joined from alone says nothing about its work.
        var lines = await Task.Run(() => SessionMove.LinesOf(transcript.Value));
        // Work origin lacks is carried when the server can take it (Deskbar task 203b7362), as long as it is all in the
        // folder the server prepares (SessionMove.CarryFolder); otherwise the move refuses it as before.
        var lastWorktree = await SessionMove.LastWorktree(git, lines, Directory.Exists);
        // A session that last worked in a worktree does not answer for its repo's main checkout (Deskbar-reports #170):
        // changes there are not its work, stay on this PC untouched, and no longer refuse the move. Traced, so a move that
        // went over them can be told from one that saw none. SessionMove.MovingHeld has the reasoning.
        var (held, stays) = SessionMove.MovingHeld(
            await SessionMove.Held(git, SessionMove.WorkFolders(session.Folder, lines), Directory.Exists), lastWorktree);
        stays.ToList().ForEach(s => trace($"session mover: {session.Id} moves from its worktree; set aside: {s.Why}"));
        // The server prepares the one folder that holds work, wherever the session's shell last stood (Deskbar task
        // 4f327f4a: a worktree's change was refused because the last cwd was the main checkout); with none or several,
        // the folder the session last worked in when that is a worktree here, so it resumes on that worktree's branch,
        // otherwise the folder it joined from. SessionMove.SendFolder has the reasoning.
        var folder = SessionMove.SendFolder(held, lastWorktree, session.Folder);
        if (auto.HasValue && await CannotBuild(taskId, folder, target) is { HasValue: true } cannot) return Result.Failure<string>(cannot.Value);
        if (held.Count > 0 && !Carries(target.Server.Value)) return Result.Failure<string>(held[0].Why);
        var carryFrom = SessionMove.CarryFolder(held, folder);
        if (carryFrom.IsFailure) return Result.Failure<string>(carryFrom.Error);
        var carrying = carryFrom.Value.HasValue;
        // A session that stayed in a repo's main checkout (one started there, task 12bb31f2): the checks above found its
        // work on origin, so a checkout on a branch with no upstream, or with stray changes, goes on origin's default
        // branch to a worktree of the task's own on the target (SessionHosting.FreshFolder), as a fresh start does. So does
        // a clean one standing on the default branch itself (task fbaadca1): sent plainly it would queue for the server's
        // one shared remote-<branch> worktree behind any other session of the repo. A main checkout on another branch
        // Folder takes, and every linked worktree, keep Folder's answer (review of PR 1209, finding 3). One rule with a
        // fresh start: SessionHosting.StartFolder.
        //
        // A task's worktree whose branch was never pushed (Deskbar-reports #88: "is on a branch with no upstream; push it
        // first" for a fresh worktree with nothing of its own) gets its branch pushed here first (SessionHosting.Published),
        // since the work checks above already found every commit on origin: the push only gives the server the branch's name.
        //
        // With work to carry, nothing is pushed and the folder is judged as though it were clean and pushed: its changes and
        // commits travel beside it. A branch origin does not have then goes fresh, at origin's default branch in a worktree
        // of the task's own, and the carried commits bring the branch there (WorkCarry.Apply names HEAD after it).
        //
        // Carried work always goes FRESH (review): a worktree of the task's own on the server at origin's default branch,
        // which the carried commits then bring to the session's commit and branch (WorkCarry.Apply). Sent on its branch, a
        // worktree tracking origin/main would land in the server's one shared remote-main worktree and leave it on the
        // session's branch, refusing every later start of main there.
        var read = await SessionHosting.ReadFacts(git, folder);
        var published = carrying ? Result.Success(read) : await SessionHosting.Published(git, folder, read, trace);
        if (published.IsFailure) return Result.Failure<string>(published.Error);
        var hosted = carrying
            ? SessionHosting.FreshFolder(folder, reposFolder(), await SessionHosting.WithDefaultBranch(git, folder, read with { MainCheckout = true }))
            : SessionHosting.StartFolder(folder, reposFolder(), await SessionHosting.WithDefaultBranch(git, folder, published.Value));
        if (hosted.IsFailure) return Result.Failure<string>(hosted.Error);
        // The work packed while the session still stands where it is (it is in no turn: Begin checked), so a failure here
        // refuses with nothing changed. The package waits in this PC's moves folder until it is on the server.
        var carried = Maybe<(string Package, CarriedWork Work)>.None;
        if (carrying)
        {
            var package = Path.Combine(packages, session.Id + ".work.zip");
            var packed = await WorkCarry.Pack(git, carryFrom.Value.Value, package, session.Id);
            if (packed.IsFailure) return Result.Failure<string>(packed.Error);
            carried = packed.Value.Map(work => (package, work));
        }
        // The main checkout's changes the move went over (MovingHeld) are said in the thread once nothing refuses any more
        // (review of the #170 fix): they stay on this PC, and the thread must not read as though the move took them along.
        if (stays.Count > 0)
            Say(taskId, $"Left on this PC, not part of the move: {string.Join(" ", stays.Select(s => SessionMove.WhatStayed(s.Why) + "."))}");
        // Past every refusal that leaves the session as it was: from here on it is ended here, so `task restart` answers now.
        // An automatic move answers only once the end went (Deskbar task 06a12c6c): a session that could not be ended is
        // still here and waiting, which is Move's quiet refusal, not a failed move.
        if (!auto.HasValue) checks.TrySetResult(Result.Success());
        if (session.IsLive)
        {
            var ended = await sessions.EndSession(taskId, session);
            if (ended.IsFailure) return Result.Failure<string>($"it could not be ended here first: {ended.Error}");
        }
        checks.TrySetResult(Result.Success());
        return await ToServer(taskId, session, target, transcript.Value, hosted.Value, folder, "this PC", carried, auto);
    }

    // The server's answer when it packed nothing for the session (RemoteHosting.ServeWork).
    const string NoWorkPacked = "this server packed no work for that session";

    // Why the target cannot restore the packages of the repository in `folder`, none when it can (BuildNeeds, Deskbar-reports
    // #173). Asked for an automatic move only, among the refusals that leave the session as it was, so it goes on waiting
    // where it is and only the trace hears of it (Settle). A server that cannot is left out of the task's next tries, and the
    // task may be tried again at once, so another server with room gets its turn.
    async Task<Maybe<string>> CannotBuild(Guid taskId, string folder, MoveTarget target)
    {
        var why = BuildNeeds.WhyNot(await BuildNeeds.Of(git, folder),
            target.Server.Match(
                id => link.Servers.Find(id).Bind(s => s.Host)
                    .Bind(host => host.EnvironmentNames is { } names ? Maybe.From<IReadOnlyList<string>>(names.ToList()) : Maybe<IReadOnlyList<string>>.None),
                () => Maybe.From(BuildNeeds.NamesHere())),
            target.Label);
        if (why.HasValue && ui is not null && target.Server.TryGetValue(out var server))
        {
            unbuildable = unbuildable.SetItem((taskId, server), ui.Now);
            busyTried = busyTried.Remove(taskId);
        }
        return why;
    }

    // Whether a paired server can take or give a move's work (Deskbar task 203b7362).
    bool Carries(Guid server) => link.Servers.Find(server).Map(s => s.Offers(LinkFeatures.WorkCarry)).GetValueOrDefault(false);

    // ---- from a server ----

    async Task<Result<string>> FromServer(Guid taskId, TaskSession session, MoveTarget target, TaskCompletionSource<Result> checks, BusyMove.Why? auto)
    {
        var from = MachineOf(session);
        var server = session.Host.Value;
        // Every refusal before anything stops (review of PR 3b, finding 6): for another server, the repo as it will clone it.
        // This PC's folder names the repo and the branch; the work itself is the server's, and the leave act checks it is
        // on origin, so this PC's own uncommitted changes and unpushed commits do not count.
        if (auto.HasValue && await CannotBuild(taskId, session.Folder, target) is { HasValue: true } cannot) return Result.Failure<string>(cannot.Value);
        var hosted = Maybe<HostedFolder>.None;
        if (!target.Here)
        {
            var facts = await SessionHosting.ReadFacts(git, session.Folder);
            // A session whose folder here is a main checkout worked on the server in a worktree of its own (it began fresh,
            // task 12bb31f2), never on the main checkout's branch: it resumes on the target the same way, on origin's
            // default branch in a worktree of the task's own, and the main checkout's branch, upstream and changes do not
            // count (review of PR 1209, finding 3). A linked worktree here sends its branch as before.
            // When the work may come along (Deskbar task 203b7362) and this folder's branch is not one origin has under its
            // own name, it goes fresh, as a carrying move from here does (FromHere says why): sent as its upstream's branch
            // (a worktree tracking origin/main), it would take the server's shared remote-main worktree, and with no upstream
            // it would be refused. The carried commits, if any, bring the session's commit and branch to the target.
            var branch = await git.Run(session.Folder, "symbolic-ref", "--quiet", "--short", "HEAD");
            var ownUpstream = branch.IsSuccess && facts.Upstream.Map(u => u == "origin/" + branch.Value.Trim()).GetValueOrDefault(false);
            var folder = facts.MainCheckout || Carries(server) && Carries(target.Server.Value) && !ownUpstream
                ? SessionHosting.FreshFolder(session.Folder, reposFolder(), await SessionHosting.WithDefaultBranch(git, session.Folder, facts with { MainCheckout = true }))
                : SessionHosting.Folder(session.Folder, reposFolder(), facts with { Dirty = false, Ahead = 0 });
            if (folder.IsFailure) return Result.Failure<string>(folder.Error);
            hosted = folder.Value;
        }
        // The folder check is the last refusal this PC makes alone; the leave act below is the server's, which can take
        // LeaveWithin and leaves the session running when it refuses, so `task restart` answers before it. Not for an
        // automatic move (Deskbar task 06a12c6c): nobody waits on its answer, and the server's refusal must still count as
        // one that left the session as it was (Move's quiet refusal), so Checked is answered once the server let it go.
        if (!auto.HasValue) checks.TrySetResult(Result.Success());
        // The server checks every folder the session worked in and ends it (the leave act), or says why not. Sent for an
        // ended session too: its folder may still hold work nobody pushed.
        var carry = Carries(server) && (target.Here || Carries(target.Server.Value));
        var left = await askServer(taskId, session, HostedActKind.Leave, carry ? HostedActKind.CarryWork : "", LeaveWithin);
        var leftAnyway = left.IsFailure && await LeftAnyway(session, server, left.Error);
        if (left.IsFailure && !leftAnyway)
            // To this PC the session comes anyway over the server's refusal to leave work behind (Deskbar-reports #104,
            // HereAnyway). Any other failure (no answer, the link down) may leave it running there, so it still refuses.
            // Never for an automatic move: work left behind is his call, so that session waits where it is.
            return target.Here && SessionMove.IsWorkRefusal(left.Error) && !auto.HasValue
                ? await HereAnyway(taskId, session, from, left.Error)
                : Result.Failure<string>($"{from} did not let it go: {left.Error}");
        // A copy of the words that still waited for it on the server (HostedActDone.Unread, Deskbar-reports #140) goes into
        // its resume message, so a comment that reached it there before the move is read where it moves to. The server
        // keeps them until the move is done (Forgotten, below), so a failure from here on loses none.
        var unread = left.IsSuccess ? Maybe.From(left.Value.Unread).Where(text => !string.IsNullOrWhiteSpace(text)).Map(text => text!) : Maybe<string>.None;
        // An automatic move whose leave act went unanswered and the session ended anyway is past the quiet refusals too.
        checks.TrySetResult(Result.Success());
        // Ended there: the board says so now, not at the server's next rows.
        tasks.SessionEnded(session.Id);
        var transcript = await mirror.CatchUp(taskId, session, CatchUpWithin);
        if (transcript.IsFailure) return Result.Failure<string>($"it was ended on {from}, but {transcript.Error}. Open it there to go on.");
        // The work it packed, fetched here. A leave that went unanswered (LeftAnyway) says nothing of what it packed, so a
        // carrying one is asked anyway, and "packed no work" means there was none.
        var carried = Maybe<(string Package, CarriedWork Work)>.None;
        if (left.IsSuccess ? left.Value.Carried is not null : carry)
        {
            var package = Path.Combine(packages, session.Id + ".work.zip");
            var fetched = await FetchWork(server, taskId, session.Id, package);
            if (fetched.IsSuccess) carried = (package, left.IsSuccess ? left.Value.Carried! : fetched.Value);
            // After an unanswered leave only "none packed" means there was no work; any other failure means it stayed there.
            else if (left.IsSuccess || fetched.Error != NoWorkPacked)
                return target.Here
                    ? Forgotten(taskId, session, unread, await ToHere(taskId, session, transcript.Value, from,
                        SessionMove.ResumeWithoutWork(taskId, from, $"its work did not come from {from} ({fetched.Error})"), unread: unread))
                    : Result.Failure<string>($"it was ended on {from}, but its work did not come from there ({fetched.Error}). " +
                                             $"The work is still in the session's folder on {from}: restart it there to go on.");
        }
        return Forgotten(taskId, session, unread, target.Here
            ? await ToHere(taskId, session, transcript.Value, from, carried: carried, auto: auto, unread: unread)
            : await ToServer(taskId, session, target, transcript.Value, hosted.Value, session.Folder, from, carried, auto, unread));
    }

    // A move that resumed the session elsewhere with its unread words drops the server's copy of them (ForgetUnread); one
    // that failed leaves them there, where a resume on that server reads them as before. Passes the move's result on.
    Result<string> Forgotten(Guid taskId, TaskSession session, Maybe<string> unread, Result<string> moved)
    {
        if (moved.IsSuccess && unread.HasValue) ServerHold(taskId, session, HostedActKind.ForgetUnread);
        return moved;
    }

    // The work a server packed when the session left, a part at a time into `package` (one ask in flight, each answered).
    // The work's own description comes back from inside the package, for a leave whose answer did not say it.
    async Task<Result<CarriedWork>> FetchWork(Guid server, Guid taskId, string sessionId, string package)
    {
        Directory.CreateDirectory(packages);
        await Task.Run(() => File.Delete(package));
        for (var offset = 0L; ;)
        {
            var ask = Guid.NewGuid();
            var waiting = new TaskCompletionSource<WorkPart>(TaskCreationOptions.RunContinuationsAsynchronously);
            ImmutableInterlocked.Update(ref parts, all => all.SetItem(ask, waiting));
            try
            {
                var sent = await link.ToServer(server, new WorkWant(ask, taskId, sessionId, offset));
                if (sent.IsFailure) return Result.Failure<CarriedWork>($"an ask was not sent ({sent.Error})");
                if (await Task.WhenAny(waiting.Task, Task.Delay(ChunkWithin)) != waiting.Task)
                    return Result.Failure<CarriedWork>($"no answer within {ChunkWithin.TotalSeconds:0} seconds");
                var part = waiting.Task.Result;
                if (part.Error is { } error) return Result.Failure<CarriedWork>(error);
                if (part.Offset != offset) return Result.Failure<CarriedWork>($"a part at {part.Offset} came where {offset} was asked");
                var bytes = TranscriptMirror.Decode(part.Data);
                await Task.Run(() =>
                {
                    using var stream = new FileStream(package, FileMode.Append, FileAccess.Write);
                    stream.Write(bytes);
                });
                offset += bytes.Length;
                if (part.Last) break;
                if (bytes.Length == 0) return Result.Failure<CarriedWork>("an empty part that was not the last");
            }
            finally
            {
                ImmutableInterlocked.Update(ref parts, all => all.Remove(ask));
            }
        }
        trace($"session mover: {sessionId}'s work came from its server, {new FileInfo(package).Length} bytes");
        return await Task.Run(() => Result.Try(() =>
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(package);
            using var stream = zip.GetEntry("work.json")!.Open();
            return System.Text.Json.JsonSerializer.Deserialize<CarriedWork>(stream)!;
        }, e => $"the work that came is unreadable: {e.Message}"));
    }

    // "RESTART ON THIS PC" THAT THE SERVER REFUSED (Deskbar-reports #104, Deskbar task b98773f1). Petre, 2026-12-14: "it
    // should start on this pc if remote is fucked up" and "it can't restart on local either". A session waiting on a
    // question at its start on IT-PC094 took no comments, and "Restart on This PC" was refused because its worktree there
    // had uncommitted changes, so the task could run nowhere. The leave act refuses to protect work that would stay behind;
    // toward this PC nothing is lost by going anyway, as long as the server's folder is left as it is: the End act ends the
    // session and, unlike a leave, does not remove the fresh worktree (RemoteHosting.Act), so the changes stay there.
    //
    // Only the server's own NotPushed refusal is overridden (SessionMove.IsWorkRefusal; review finding 4): a link that
    // failed, or a server with no record of the session, may leave it running there, so those still refuse. In order:
    //   1. End there; a refused End starts nothing here.
    //   2. The thread says where the work stayed BEFORE anything starts here (review finding 1), and the refusal is filed.
    //   3. With its conversation mirrored here it resumes here (ToHere), told that its work did NOT reach origin. Only when
    //      the server has no transcript of it (a session that never got going) does a new session start here instead; any
    //      other catch-up failure fails as a move does, and a second Restart on retries (review finding 3).
    //   4. A new session's old hosted entry is marked ended by him (review finding 2), so no server row joins it back beside
    //      the new one and no comment goes to it there.
    async Task<Result<string>> HereAnyway(Guid taskId, TaskSession session, string from, string why)
    {
        // TakeUnread: the words still waiting for it there come back with the answer (Deskbar-reports #140), as a leave's do.
        var ended = await askServer(taskId, session, HostedActKind.End, HostedActKind.TakeUnread, LeaveWithin);
        if (ended.IsFailure)
            return Result.Failure<string>($"{from} did not let it go: {why} It could not be ended there either, so nothing started here: {ended.Error}");
        tasks.SessionEnded(session.Id);
        var stayed = SessionMove.WhatStayed(why);
        Say(taskId, $"{from} did not let session {Short(session.Id)} go ({stayed}). Deskbar ended it there and brings it to this PC anyway; " +
                    $"that work stays in the session's folder on {from}.");
        starts.FileRefusal(taskId, from, why, RefusedAct.Leave);
        var transcript = await mirror.CatchUp(taskId, session, CatchUpWithin);
        if (transcript.IsSuccess)
        {
            var unread = Maybe.From(ended.Value.Unread).Where(text => !string.IsNullOrWhiteSpace(text)).Map(text => text!);
            return Forgotten(taskId, session, unread,
                await ToHere(taskId, session, transcript.Value, from, SessionMove.ResumeAgainstRefusal(taskId, from, stayed), unread: unread));
        }
        if (transcript.Error != HostedTranscripts.NoTranscript)
            return Result.Failure<string>($"it was ended on {from}, but {transcript.Error}. Restart it on this PC again to retry.");
        var fresh = tasks.EndedByUser(taskId, session.Id)
            .Bind(() => tasks.SetStartOn(taskId, SessionHosting.Here))
            // The line it had (waiting on a question on the server) would go into the new session's brief.
            .Bind(() => tasks.SetStatusLine(taskId, $"Started on this PC: {from} would not let its session go."));
        if (fresh.IsFailure) return Result.Failure<string>($"it was ended on {from}, but no session could start here: {fresh.Error}");
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is not { IsOpen: true } task)
            return Result.Failure<string>($"it was ended on {from}, and the task was closed meanwhile, so no session started here.");
        // His click (uncapped): "Restart on" is his act. The pin above keeps it off the servers.
        var started = await sessions.Start(task, session.Folder, capped: false);
        return started.IsFailure
            ? Result.Failure<string>($"it was ended on {from}, which had no conversation of it to bring, and a new session did not start here: {started.Error}")
            : $"{from} had no conversation of session {Short(session.Id)} to bring (it never got going there), so a new session started on this PC. " +
              $"The task's sessions start here from now on (task start {taskId} --on auto undoes that).";
    }

    // A COMMENT FOR A PC THAT STAYS AWAY CONTINUES HERE (Deskbar task b7135fd2; the rule for which comments is Core's
    // HostedActQueue.AwayTooLong, and HostedActSender hands them over). Petre: "other pc not connected means that the
    // session should start or continue on this pc". A move here normally asks the server to check its folder and end the
    // session first (FromServer's leave act); a server that is asleep or switched off answers nothing, so that move was
    // refused and the comment sat for up to two days. This road asks nothing of the server:
    //   1. the checks that need nothing slow: the task is open, no move is under way, the entry still names that server (it
    //      did not move meanwhile), no other session of the task runs, the folder it joined from is on this PC, and this PC
    //      mirrored its conversation (HostedTranscripts.PathOf). Any of these refuses before anything changes, and the
    //      comment keeps waiting for the server as before;
    //   2. ToHere as a move here does, with the copy as mirrored (it cannot be caught up), the comments in the resume
    //      message (SessionMove.ContinuedHereMessage), and the task NOT pinned here: once the PC is back, later sessions
    //      are placed as usual.
    // The session's copy on the server, if that PC only slept, is ended once it connects again (HostedActSender queues an
    // End; its answer leaves the entry that runs here alone). Its work stays in its folder there, as the message says.
    /// <summary>
    /// Continues a hosted session on this PC because its server has been away too long (see above). A failure: refused
    /// before anything changed. A success: the move began, and its task completes with the thread's line, or the failure.
    /// </summary>
    public Result<Task<Result<string>>> ContinueHere(Guid taskId, string sessionId, Guid server, string comments)
    {
        if (moving.Contains(taskId)) return Result.Failure<Task<Result<string>>>("a move of this task's session is under way already");
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is not { IsOpen: true } task)
            return Result.Failure<Task<Result<string>>>("the task is not open");
        if (task.Sessions.LastOrDefault(s => s.Id == sessionId) is not { } session || session.Host != Maybe.From(server))
            return Result.Failure<Task<Result<string>>>("the session no longer runs there");
        if (task.Sessions.FirstOrDefault(s => s.IsLive && s.Id != sessionId) is { } other)
            return Result.Failure<Task<Result<string>>>($"session {Short(other.Id)} of the task runs{(other.Hosted ? $" on {MachineOf(other)}" : "")}");
        if (session.Folder.Length == 0 || !Directory.Exists(session.Folder))
            return Result.Failure<Task<Result<string>>>($"the folder it started from, {session.Folder}, is not on this PC");
        if (mirror.PathOf(session) is not { HasValue: true } mirrored)
            return Result.Failure<Task<Result<string>>>("this PC has no copy of its conversation");
        var from = MachineOf(session);
        moving = moving.Add(taskId);
        Noted(taskId, sessionId, from, "this PC", under: true);
        trace($"session mover: {taskId} continues {sessionId} here, {from} is away");
        return Result.Success(Continue());

        async Task<Result<string>> Continue()
        {
            try
            {
                var went = await ToHere(taskId, session, mirrored.Value, from, SessionMove.ContinuedHereMessage(taskId, from, comments), pin: false);
                trace($"session mover: {taskId} continued here: {(went.IsSuccess ? "resumed" : went.Error)}");
                return went.Map(_ => $"{from} has been out of reach for a while, so session {Short(sessionId)} continues on this PC with " +
                                     $"your comment, from the conversation this PC last had. Any work it did not push stays on {from}; " +
                                     $"its copy there is ended once {from} connects again.");
            }
            catch (Exception e)
            {
                trace($"session mover: {taskId} did not continue here: {e}");
                return Result.Failure<string>(e.Message);
            }
            finally
            {
                moving = moving.Remove(taskId);
                Noted(taskId, sessionId, from, "this PC", under: false);
            }
        }
    }

    // A leave act that went unanswered in time (review of PR 3b) may still have ended the session: a session that was live
    // and that the server's rows now list as ended did leave (a refusal leaves it running). Its rows come every 15 seconds,
    // so they are watched for a little longer. A session already ended before cannot be told apart: that stays a failure.
    async Task<bool> LeftAnyway(TaskSession session, Guid server, string error)
    {
        if (!session.IsLive || !error.StartsWith("no answer", StringComparison.Ordinal)) return false;
        for (var waited = TimeSpan.Zero; waited <= RowsWithin; waited += RowsPoll)
        {
            if (starts.EndedOn(server, session.Id)) return true;
            await Task.Delay(RowsPoll);
        }
        return false;
    }

    static readonly TimeSpan RowsWithin = TimeSpan.FromSeconds(40);
    static readonly TimeSpan RowsPoll = TimeSpan.FromSeconds(2);

    // ---- to a server ----

    // `folder`: this PC's folder the start stands for (the worktree the session last worked in, or the one it joined from).
    // auto: a move off a busy machine (Deskbar task 06a12c6c): the task keeps its StartOn (HostedStarts places a resume on
    // its target whatever the pin says), and the session is told the move was Deskbar's and its wait is over.
    async Task<Result<string>> ToServer(Guid taskId, TaskSession session, MoveTarget target, string transcript, HostedFolder hosted, string folder, string from,
        Maybe<(string Package, CarriedWork Work)> carried = default, BusyMove.Why? auto = null, Maybe<string> unread = default)
    {
        var server = target.Server.Value;
        var sent = await Upload(server, taskId, session.Id, transcript);
        if (sent.IsFailure) return Result.Failure<string>($"it was ended on {from}, but its transcript did not reach {target.Label}: {sent.Error}. Open it on {from} to go on.");
        if (carried.TryGetValue(out var work))
        {
            var went = await Upload(server, taskId, session.Id, work.Package, carriesWork: true);
            await Task.Run(() => Result.Try(() => File.Delete(work.Package)));
            if (went.IsFailure)
                return Result.Failure<string>($"it was ended on {from}, but its work did not reach {target.Label}: {went.Error}. It is still in the session's " +
                                              $"folder on {from}: restart it there to go on.");
        }
        // The model the conversation last ran on goes with it, not the one new sessions start on (Deskbar task 512f8981): a
        // Sonnet session moved as Opus would lose its cache and stay on Opus. That one only when the transcript names none.
        // Read before the look at the board, so nothing is awaited between that look and MovedTo.
        var runsOn = await Task.Run(() => ClaudeSessions.ModelIn(transcript));
        var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId);
        if (task is null || !task.IsOpen) return Result.Failure<string>("the task was closed during the move.");
        // The session's entries name the target before its resume goes (review of PR 3b, findings 2 and 5): the machine it
        // left can no longer take it back or end it, and the target's first calls are known as this task's.
        // StartOn takes the target's pin (SessionMove.PinFor): its name, or its id when the name could mean another server.
        return tasks.MovedTo(taskId, session.Id, server)
            .Bind(() => auto.HasValue ? Result.Success() : tasks.SetStartOn(taskId, target.Word))
            .Map(() => tasks.Board.Tasks.First(t => t.Id == taskId))
            .Tap(pinned => starts.Resume(pinned, folder, hosted,
                session.Id, SessionMove.ResumeArguments(session.Id, SessionMove.ResumeWithUnread(SessionMove.ResumeWithLine(SessionMove.ResumeMessage(taskId, from, target.Label,
                    hosted.Fresh && hosted.Branch is { } branch ? branch : Maybe<string>.None, carried.Map(c => c.Work).GetValueOrDefault(),
                    How(auto, from, target.Label)), taskId,
                    // Only when Deskbar chose the machine: after a "Restart on" the session stays where it was sent.
                    auto.HasValue ? BusyMove.GoBackLine(taskId, target.Label, session.Host.Map(_ => from)) : Maybe<string>.None), taskId, from, unread), runsOn.GetValueOrDefault(model)), server,
                session.Host, carriesWork: carried.HasValue))
            .Tap(_ => MovedLine(auto, taskId, target.Label))
            .Map(_ => auto.HasValue
                ? BusyMove.MovedNote(Short(session.Id), from, target.Label, auto.Value) + carried.Match(c => $" Its work came along ({c.Work.Summary}).", () => "")
                : $"Session {Short(session.Id)} left {from} and is restarting on {target.Label} with its conversation" +
                  carried.Match(c => $" and its work ({c.Work.Summary})", () => "") + ". " +
                  carried.Match(c => c.Work.Stayed.Length > 0 ? c.Work.Stayed + " " : "", () => "") +
                  $"The task's sessions start on {target.Label} from now on (task start {taskId} --on auto undoes that).");
    }

    // The transcript to the server in chunks, one in flight, each answered before the next goes. The file is read a chunk at
    // a time, off the UI thread; a session ended a moment ago no longer writes to it.
    // `carriesWork`: the file is the session's packed work (TranscriptPut.Work), staged beside its transcript there.
    async Task<Result> Upload(Guid server, Guid taskId, string sessionId, string transcript, bool carriesWork = false)
    {
        var move = Guid.NewGuid();
        var length = await Task.Run(() => new FileInfo(transcript).Length);
        var pieces = SessionMove.Chunks(length);
        foreach (var (offset, count) in pieces)
        {
            var data = await Task.Run(() => ReadChunk(transcript, offset, count));
            var waiting = new TaskCompletionSource<TranscriptPutDone>(TaskCreationOptions.RunContinuationsAsynchronously);
            ImmutableInterlocked.Update(ref chunks, all => all.SetItem(move, waiting));
            try
            {
                var put = new TranscriptPut(move, taskId, sessionId, offset, TranscriptMirror.Encode(data), offset + count >= length) { Work = carriesWork };
                var sent = await link.ToServer(server, put);
                if (sent.IsFailure) return Result.Failure($"a chunk was not sent ({sent.Error})");
                var answered = await Task.WhenAny(waiting.Task, Task.Delay(ChunkWithin));
                if (answered != waiting.Task) return Result.Failure($"no answer to a chunk within {ChunkWithin.TotalSeconds:0} seconds");
                var done = waiting.Task.Result;
                if (done.Error is { } error) return Result.Failure(error);
                if (done.Length != offset + count) return Result.Failure($"the server holds {done.Length} bytes where {offset + count} were sent");
            }
            finally
            {
                ImmutableInterlocked.Update(ref chunks, all => all.Remove(move));
            }
        }
        trace($"session mover: {sessionId}'s {(carriesWork ? "work" : "transcript")}, {length} bytes in {pieces.Count} chunks, is on the target");
        return Result.Success();
    }

    static byte[] ReadChunk(string path, long offset, int count)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[count];
        stream.Seek(offset, SeekOrigin.Begin);
        stream.ReadExactly(bytes);
        return bytes;
    }

    // ---- to this PC ----

    // `message`: what it is resumed with; none for a plain move (SessionMove.ResumeMessage), HereAnyway's otherwise.
    // `pin`: whether the task's later sessions start here (his Restart on); ContinueHere's comment for an away server does
    // not pin (Deskbar task b7135fd2), and is resumed as his comment, the wake it carries.
    async Task<Result<string>> ToHere(Guid taskId, TaskSession session, string mirrored, string from, string? message = null,
        Maybe<(string Package, CarriedWork Work)> carried = default, BusyMove.Why? auto = null, bool pin = true, Maybe<string> unread = default)
    {
        var folder = session.Folder;
        // The work came by origin: fetched here, so the session can bring its branch up to date (its message says how). A
        // fetch that fails (offline) only costs that; the session can fetch itself.
        var fetched = await git.Run(folder, "fetch", "origin");
        if (fetched.IsFailure) trace($"session mover: git fetch in {folder} failed: {fetched.Error}");
        // The folder here is the one the session joined from. For a session that began fresh (task 12bb31f2) that is the
        // repo's main checkout, while the folders its transcript names are the server's, which are not on this PC. It
        // resumes in the main checkout as it stands (its branch, upstream and changes are no reason to refuse: the leave
        // act found the work on origin), and its message says to start from origin's default branch in a worktree of its
        // own (review of PR 1209, finding 3).
        var facts = await SessionHosting.ReadFacts(git, folder);
        var startsFrom = facts.MainCheckout
            ? (await SessionHosting.WithDefaultBranch(git, folder, facts)).DefaultBranch
            : Maybe<string>.None;
        var applied = Maybe<CarriedWork>.None;
        if (carried.TryGetValue(out var work))
        {
            var landed = await CarryHere(taskId, folder, facts.MainCheckout, work.Package);
            await Task.Run(() => Result.Try(() => File.Delete(work.Package)));
            if (landed.IsSuccess)
                (folder, applied) = (landed.Value.Folder, landed.Value.Work);
            else
            {
                Say(taskId, $"The work session {Short(session.Id)} brought from {from} did not apply here: {landed.Error}. It stays in the session's folder on " +
                            $"{from}, with a backup in {WorkCarry.BackupRefs}{session.Id} there; the session comes here without it.");
                message ??= SessionMove.ResumeWithoutWork(taskId, from, $"its work did not apply here ({landed.Error})");
            }
        }
        var target = ClaudeTranscript.PathOf(claudeHome, folder, session.Id);
        var copied = await Task.Run(() => Result.Try(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(mirrored, target, overwrite: true);
        }, e => $"its transcript could not be put in {target}: {e.Message}"));
        if (copied.IsFailure) return Result.Failure<string>(copied.Error);
        // The session is this PC's from here on: its entries lose the server (a rejoin would keep it), then it joins as a
        // live session of this PC and is resumed with the message.
        var here = tasks.NewSession(session.Id, folder) with { Host = Maybe<Guid>.None };
        // An automatic move (Deskbar task 06a12c6c) leaves the task unpinned: its later sessions are placed afresh.
        var joined = tasks.MovedHere(taskId, session.Id)
            .Bind(() => auto.HasValue || !pin ? Result.Success() : tasks.SetStartOn(taskId, SessionHosting.Here))
            .Bind(() => tasks.Join(taskId, here));
        if (joined.IsFailure) return Result.Failure<string>(joined.Error);
        // THE SERVER'S ACCOUNT (Deskbar task ca4f20b4): a session started on a server belongs to the account signed in
        // there, which this PC may never have signed in to; without the move approved in .claude.json it stops at its next
        // turn on "This session belongs to another account", which a background session cannot answer. The server's logins
        // came with its rows and were approved then, but every running session here rewrites .claude.json and may have put
        // an older copy back since, so they are approved again now, last before the resume. Never fails the move: a failure
        // is traced inside and costs only the picker.
        if (approveAccounts is { } approve) await Task.Run(approve);
        // Woken as the busy hold's carry-on would have woken it, for an automatic move: Deskbar's own wake, not his.
        var resumed = await sessions.ResumeWith(taskId, here,
            SessionMove.ResumeWithUnread(message ?? SessionMove.ResumeMessage(taskId, from, "this PC", startsFrom, applied.GetValueOrDefault(), How(auto, from, "this PC")),
                taskId, from, unread),
            reason: auto.HasValue ? WakeReason.MachineBusyResume : pin ? WakeReason.UserStart : WakeReason.UserComment);
        if (resumed.IsSuccess) MovedLine(auto, taskId, "this PC");
        return resumed.IsFailure
            ? Result.Failure<string>($"its transcript is here, but the resume failed: {resumed.Error}. Open it to try again.")
            : auto.HasValue
            ? BusyMove.MovedNote(Short(session.Id), from, "this PC", auto.Value) + applied.Match(w => $" Its work came along ({w.Summary}).", () => "")
            : $"Session {Short(session.Id)} left {from} and runs on this PC again, with its conversation" +
              applied.Match(w => $" and its work ({w.Summary}) in {folder}", () => "") + ". " +
              applied.Match(w => w.Stayed.Length > 0 ? w.Stayed + " " : "", () => "") +
              $"The task's sessions start here from now on (task start {taskId} --on auto undoes that).";
    }

    // The work applied in the session's folder here, or, when that is a repo's main checkout (a session that began fresh,
    // task 12bb31f2), in a worktree of the task's own beside it: the person's main checkout is never moved. The folder the
    // session resumes in, and what came.
    async Task<Result<(string Folder, CarriedWork Work)>> CarryHere(Guid taskId, string folder, bool mainCheckout, string package)
    {
        var into = folder;
        if (mainCheckout)
        {
            into = Path.Combine(ClaudeStart.RepoOf(folder).TrimEnd('\\', '/'), ".claude", "worktrees", "moved-" + taskId.ToString("N")[..8]);
            if (!Directory.Exists(into)
                && await git.Run(folder, "worktree", "add", "--detach", into, "HEAD") is { IsFailure: true } added)
                return Result.Failure<(string, CarriedWork)>($"no worktree could be made for it at {into}: {added.Error.Trim()}");
        }
        return (await WorkCarry.Apply(git, into, package)).Map(work => (into, work));
    }

    // ---- words ----

    string MachineOf(TaskSession session) =>
        session.Host.Match(id => link.Servers.Find(id).Map(SessionPlacement.NameOf).GetValueOrDefault("the other PC"), () => "this PC");

    static string Short(string sessionId) => sessionId[..Math.Min(8, sessionId.Length)];

    // How the resume message names the move: his "Restart on", or Deskbar's own off a busy machine.
    static string How(BusyMove.Why? auto, string from, string to) => auto is { } why ? BusyMove.How(from, to, why) : "(Restart on)";

    // The task's line once an automatic move handed its session over (the session writes its own from its next turn on).
    // Only over "Moving to": a resume still waiting for its target has written its own "Waits for" line, which is truer.
    void MovedLine(BusyMove.Why? auto, Guid taskId, string to)
    {
        if (auto.HasValue) StillMoving(taskId, to, BusyMove.MovedLine(to));
    }

    void Say(Guid taskId, string line) =>
        tasks.Note(taskId, line).TapError(e => trace($"session mover: no note on {taskId}: {e}"));

    public void Dispose() => subscriptions.Dispose();

    // ---- moves Deskbar's exit cut short (review of PR 3b) ----

    // Each entry names the Deskbar that wrote it (second review of PR 3b): its process and a run id, so a second Deskbar
    // on the same profile (a test build beside the installed one) neither reports nor overwrites a move still running in
    // the other.
    sealed record UnderWay(Guid TaskId, string SessionId, string From, string To, Guid Run, int Process);

    readonly Guid run = Guid.NewGuid();
    static readonly int ThisProcess = Environment.ProcessId;

    // The file lists the moves under way; a move adds itself as it begins and takes itself out as it ends either way.
    void Noted(Guid taskId, string sessionId, string from, string to, bool under)
    {
        var all = ReadUnderWay().Where(m => !(m.Run == run && m.TaskId == taskId)).ToList();
        if (under) all.Add(new UnderWay(taskId, sessionId, from, to, run, ThisProcess));
        Write(all);
    }

    void Write(IReadOnlyList<UnderWay> all) =>
        Result.Try(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(underWayFile)!);
            File.WriteAllText(underWayFile, System.Text.Json.JsonSerializer.Serialize(all));
        }, e => e.Message).TapError(e => trace($"session mover: {underWayFile} not written: {e}"));

    IReadOnlyList<UnderWay> ReadUnderWay() =>
        Result.Try(() => File.Exists(underWayFile)
                ? System.Text.Json.JsonSerializer.Deserialize<List<UnderWay>>(File.ReadAllText(underWayFile)) ?? []
                : [], e => e.Message)
            .GetValueOrDefault([]);

    // Whether the Deskbar that wrote an entry still runs: another process of the same name with that id.
    static bool Alive(UnderWay move)
    {
        if (move.Process == ThisProcess) return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(move.Process);
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            return !process.HasExited && process.ProcessName == self.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    // At start-up: each move left in the file by a Deskbar that no longer runs was cut short by its exit, and its thread
    // says where to look; a resume already handed to HostedStarts carries on by itself (it is saved there), so its move is
    // not said again. Moves of a Deskbar still running stay in the file, its own.
    void CutShort()
    {
        var all = ReadUnderWay();
        if (all.Count == 0) return;
        var (live, cut) = (all.Where(Alive).ToList(), all.Where(m => !Alive(m)).ToList());
        cut.Where(m => !starts.Resuming(m.TaskId)).ToList().ForEach(m =>
        {
            trace($"session mover: the move of {m.SessionId} from {m.From} to {m.To} was cut short by Deskbar's exit");
            Say(m.TaskId, $"Deskbar stopped while it restarted session {Short(m.SessionId)} from {m.From} on {m.To}, so the move did " +
                $"not finish. The session may have been ended on {m.From}: open it there, or use Restart on again.");
            // An automatic move's "Moving to" would otherwise stand for good: nothing reads it as waiting (Deskbar task 06a12c6c).
            StillMoving(m.TaskId, m.To, $"Move to {m.To} was cut short; see the thread");
        });
        Write(live);
    }
}
