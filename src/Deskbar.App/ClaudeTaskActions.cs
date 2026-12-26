using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.QuickFind;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// WHAT A CLICK ON A TASK DOES WITH ITS CLAUDE SESSIONS (Task 9). Design:
// docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md, sections "Where the clicks are", "Choosing the
// folder", "The window on a session" and "Ended sessions and transcript retention". Measurements:
// docs/superpowers/notes/2026-11-23-claude-background-probes.md.
//
// Every surface goes through here, so they cannot disagree: the bar's double-click and the tasks window's (both through
// App.GoToTask), the line menus' "Start Claude on this", the thread's session list and its Open buttons, and the control
// pipe's `task go|start|open-session` (Commands). ClaudeSessions below it polls `claude agents --json`, starts and
// resumes sessions; this class decides what a click does with what that list says, and puts the window on a session.
//
// GOING TO A TASK (Go). The task's workspace first, as before this change (a free task stays where Petre is). Then the
// session TaskViews.SessionToGoTo names, judged by the latest list ClaudeSessions read:
//   * listed and background: its terminal window. Only ONE window can be attached to a session: a second `claude attach`
//     takes the session over and the first window closes by itself (measured), so a window already open on it, found
//     by its title, is brought forward; only when there is none is a new one opened (`wt -w new ... claude attach`),
//     through WorkspaceManager.StartIn, which expects the new WindowsTerminal window on the task's workspace (or the
//     one in front for a free task) the way `deskbar.cmd start` places a program it starts;
//   * listed and interactive (VS Code, a terminal Petre sits in): its editor window brought forward, when the window
//     with its folder can be found (EditorFolder.Best, the rule the bar's icon uses); nothing more can be attached;
//   * not listed, transcript gone ("expired"): nothing more, the thread shows it expired;
//   * not listed, transcript there: resumed now (ClaudeSessions.ResumeNow, under the keeper's guards), and attached once
//     the list shows it. A failure has said why in the task's thread by then;
//   * no session (a note): the workspace switch alone. A double-click never starts a session: a note is often an errand.
// With no list at all ("cannot tell": the feature off, or `claude` unreadable) nothing is resumed or attached; only the
// editor window is brought forward, as the bar did before.
//
// The window's title is ClaudeStart.AttachTitle (`<title> · <task id> · Claude`); the "Deskbar Claude" profile keeps it
// (suppressApplicationTitle), so the task's id in it finds the window again, however the task is renamed (OnTask). A window launched a moment ago and not yet
// shown counts as open for AttachPending, so a second click during wt's start does not launch a second attach.
//
// STARTING CLAUDE ON A TASK (Offer for the menus and the thread's button, Start for them and, quiet, for the pipe). A
// task with a running session asks first ("rarely meant"). The folder is ClaudeStart.Folders: exactly one, it starts
// there; several or none, the folder pick window (FolderPickWindow, task 00a32cb6) ends with "Choose a folder…". `claude --bg` runs off the UI thread,
// and the session stays in the background: no terminal is attached to it (task 4bbdcaf7; Petre: "starting a task by
// pressing the play shouldn't open the terminal, just start it"). Open Claude on the task is the way to its window. A
// failure goes into the task's thread in Claude's words.
//
// A CLICKED START TRUSTS ITS FOLDER FIRST (Deskbar task f77ad68c; a colleague's first run: "initial setup is clunky; claude
// session is running without chat understanding; folder selection gets asked 3 or more times"). Every first start in a
// new folder used to fail with "Workspace not trusted", ask whether to open a terminal, and open one running plain
// `claude`, a session with no idea of the task, where the colleague accepted the trust prompt and typed "do it" to an
// answer of "I'm not sure what that refers to". The task meanwhile had no session, so the next try asked for the folder
// again. Picking the folder to start Claude in is the answer to the trust prompt, the rule Petre set for a workspace's
// folder (task 50b61120, ClaudeTrustFile), so a folder picked from the pick list or Windows' folder picker is now marked
// trusted before `claude --bg` runs (Start's `trust`). Nothing else is: not the task's one guessed folder, handed over
// without a list (a freshly cloned repo open in VS Code still meets the prompt that gates its hooks and MCP servers),
// and not a start nobody clicked (the pipe, `task start --anyway`, a subtask's own session, a recurring run), whose
// folder was not the user's choice. When the yes cannot be written (Claude Code never ran here, so it has no .claude.json; the home folder) the start
// still fails as before, and the terminal it offers now runs the TASK'S session (ClaudeStart.TerminalJoin): once the
// trust and sign-in prompts are answered there, it joins the task and starts on it. The pipe's `task start` gets
// neither the window nor the offer (task 43833985): other sessions and the manager run it while Petre works on
// something else, so it is a quiet start, failure in the thread.
//
// A START WITHOUT CLAUDE CODE (task 3641561d). When the start failed because no claude.exe can be found (the seam
// ClaudeInstalled, asked once the failure is in), Petre is asked whether to install it, with the folder he chose named.
// "Yes" opens a terminal there running Claude Code's official installer and then claude itself (ClaudeStart.InstallWindow,
// InstallConsole), where he signs in and trusts the folder; that claude is the task's own session since task f77ad68c,
// so it starts on the task once he has. Nothing is retried on its own: a session cannot start before he has signed in,
// and a retry would only fail again with a second message. "No"
// leaves the reason, with the way to install by hand, in the task's thread. The question is asked whichever way a clicked
// start came (a menu, the thread's button), as the trust question is. A quiet start, which is also what the pipe's
// `task start` is since task 43833985, asks neither: nobody clicked, so its failure goes to the task's thread only.
//
// STOP CLAUDE AND CLOSE (task 37cd7081, StopAndClose). A task Claude is still working on (open, neither Done nor
// waiting on Petre, a live session; task 3cdd0a52) refuses a plain close (TaskBoard.Close): closing ends no session, and a session left running on a closed task
// has nowhere to report. The ticks, the menus' Close and `task close --stop-claude` offer this instead: the task is
// closed first, past the refusal, so the keeper never resumes it, and then each of its sessions the latest list shows
// running in the background gets `claude stop`, which keeps the conversation (measured 2026-11-23: double-click the task
// to resume it). The thread says what happened to each. A VS Code or terminal session cannot be stopped from outside
// (`claude stop` knows only background ones): its window stays open, and its next prompt tells it the task was closed.
// With no list (the feature off, or `claude` unreadable) nothing is stopped and the thread says so.
//
// THREADS. Everything here runs on the UI thread (`scheduler` in the app); the answers of `claude` arrive back on it.
public sealed class ClaudeTaskActions : IDisposable
{
    /// <summary>The asking before a second session on a task (the spec: "a second session on one task is rarely meant").</summary>
    public const string AnotherSessionQuestion = "This task already has a Claude session running. Start another one?";

    /// <summary>The pick window's button (and the Folders submenu's last item) that opens Windows' folder picker.</summary>
    public const string ChooseFolderItem = "Choose a folder…";

    /// <summary>What an untrusted folder's failure adds to Claude's own message, as a Yes/No question.</summary>
    public const string TrustQuestion = "Open a terminal there so you can trust it?";

    /// <summary>
    /// <see cref="TrustQuestion"/> for a task's start (task f77ad68c): the terminal runs the task's own session, which
    /// starts on the task once the folder is trusted, so nothing has to be started again.
    /// </summary>
    public const string TaskTrustQuestion =
        "Open a terminal there? Claude asks you to trust the folder in it, then starts on this task in the same window.";

    /// <summary>The question after a start found no Claude Code (see the header), below the folder it would start in.</summary>
    public const string InstallQuestion =
        "Install it now? A terminal opens there, runs Claude Code's official installer and then starts Claude so you can "
        + "sign in and trust the folder. Claude then starts on this task in the same window.";

    /// <summary>Why nothing starts while the feature is off.</summary>
    public const string FeatureOff =
        "Claude sessions are off. Turn on \"Claude Code sessions keep their tasks in the task list\" in Settings first.";

    // Every window of Windows Terminal belongs to this process, whichever `wt.exe` asked for it, so a new window is
    // expected by this name, not by wt's.
    const string TerminalProcess = "WindowsTerminal";

    // Without Windows Terminal (task abfe1db8) the window is a classic console started on claude.exe, and such a window
    // reports its client, claude.exe, as its owner (measured, see ClaudeStart.AttachConsole).
    const string ConsoleProcess = "claude";

    // How long a window launched on a session counts as on its way: wt takes a second or two to show it (measured),
    // and an attach issued meanwhile would take the session from the window that is still opening.
    static readonly TimeSpan AttachPending = TimeSpan.FromSeconds(10);

    readonly TaskService tasks;
    readonly WorkspaceManager manager;
    readonly ClaudeTaskSeams seams;
    readonly IScheduler scheduler;
    readonly Action<string>? trace;
    readonly Subject<Unit> changed = new();
    readonly IDisposable liveSubscription;

    // Whether this run of Deskbar already asked to install Git or GitHub CLI before a clicked start (task eb28fb28,
    // OfferSetupFirst). Asked once per run: a person who answers No still gets the start, and is not asked at every click.
    bool setupOffered;

    // The latest list ClaudeSessions could read, none before the first.
    Maybe<IReadOnlyCollection<ClaudeAgent>> latest = Maybe<IReadOnlyCollection<ClaudeAgent>>.None;

    // Which listed sessions are working (task 10b49554), stepped with every list ClaudeSessions reads, at the scheduler's
    // clock, with the prompt times the hooks reported (a prompt waives the resume grace). No list arrives while the
    // feature is off, and the record starts over after such a gap (ClaudeActivity.StaleAfter). WorkingCount and
    // SessionsOf read it only while Latest has a list. Written and read on the UI thread (`live` is observed there).
    ClaudeActivity activity = ClaudeActivity.None;

    // Sessions whose window was launched, and when (see AttachPending).
    ImmutableDictionary<string, DateTimeOffset> attaching = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // Sessions the Stop button stopped, and when (task e58a63c4, review finding). After a stop the session still reads as
    // working for a while: ClaudeActivity holds Working for its HoldPolls (about 30 s) and the resumed session can list as
    // busy for up to 30 s more while it is idle. Without this the button stayed that long and a second click ran another
    // stop and resume on an idle session, closing its window again for nothing. The price: a comment that wakes it inside
    // StopHold shows no Stop until the hold is over. UI thread only.
    ImmutableDictionary<string, DateTimeOffset> stoppedAt = ImmutableDictionary<string, DateTimeOffset>.Empty;
    static readonly TimeSpan StopHold = TimeSpan.FromSeconds(90);

    /// <param name="live">ClaudeSessions.Live: every list `claude agents --json` gave that could be read.</param>
    /// <param name="scheduler">Where answers land: the UI thread in the app.</param>
    public ClaudeTaskActions(TaskService tasks, WorkspaceManager manager, IObservable<IReadOnlyCollection<ClaudeAgent>> live,
        ClaudeTaskSeams seams, IScheduler scheduler, Action<string>? trace = null)
    {
        this.tasks = tasks;
        this.manager = manager;
        this.seams = seams;
        this.scheduler = scheduler;
        this.trace = trace;
        liveSubscription = new CompositeDisposable(
            live.Subscribe(list =>
            {
                latest = Maybe.From(list);
                // The Stop hooks' times too (task c33113c5): a session whose turn ended while a background job of its own
                // runs on can stay listed busy/working, and only its Stop hook says it is idle (ClaudeActivity's header).
                // And the sessions with a subagent out (Deskbar task a4094a85): work handed to subagents counts as working.
                // Not one the Stop button just stopped (JustStopped, the same hold Stoppable keeps): the transcript still shows
                // its agents out for a while, and the page would say "agents working" over a session just stopped.
                activity = activity.Next(list, scheduler.Now, tasks.TurnsStarted, tasks.TurnsEnded,
                    list.Select(agent => agent.SessionId).Where(id => seams.BackgroundOf(id).AgentsOut && !JustStopped(id))
                        .ToHashSet(StringComparer.Ordinal));
                changed.OnNext(Unit.Default);
            }),
            // A session starting or stopping to take a message (task 573d3323) changes TakingMessage between two lists, so
            // the lines and the page redraw then too, not only at the next list.
            seams.TakingMessageChanged.Subscribe(_ => changed.OnNext(Unit.Default)),
            // A turn its hooks saw start or end (task 94b4a204) changes what WorkingCount and SessionsOf say by the hooks'
            // word (ClaudeActivity.TurnBeganSinceList), so the header, the marks and the session lines redraw then too.
            tasks.Turns.ObserveOn(scheduler).Subscribe(_ => changed.OnNext(Unit.Default)),
            // A session's permission mode its hooks reported (task 423db406): the task's page redraws its mode pill.
            tasks.ModeChanges.ObserveOn(scheduler).Subscribe(_ => changed.OnNext(Unit.Default)));
    }

    /// <summary>Pulses when the list changes, so a thread showing the sessions' states redraws.</summary>
    public IObservable<Unit> Changed => changed.AsObservable();

    /// <summary>The pipe's three verbs (RemoteControl.Tasks.cs), answered by the methods the clicks use.</summary>
    // A resume they cause is the pipe's in the wake ledger (pipe-go), not the user's click.
    // The pipe's starts write an Unclaimed task's refusal on the task too (SaidOnTask): their reply reaches only the caller.
    public TaskSessionCommands Commands => new(task => Go(task, WakeReason.PipeGo), Folders, (task, folder, model) => SaidOnTask(task.Id, Start(task, folder, model)),
        (task, session) => OpenSession(task, session, WakeReason.PipeGo))
    {
        StopAndClose = StopAndClose,
        // `task stop-claude` (task e58a63c4), the Stop button's twin.
        StopTurn = StopTurn,
        // `task mode <id> <mode>` (task 423db406), the mode menu's twin.
        SwitchMode = SwitchModeOf,
        // `task model <id> <model>` (task 86347515), the model menu's twin.
        SwitchModel = SwitchModelOf,
        // A session's `task subtask` (task fa056b2f) and the pipe's `task start` (task 43833985): the start nobody
        // clicked for, with no window and no message.
        StartQuietly = (task, folder, model) => SaidOnTask(task.Id, Start(task, folder, model, quiet: true)),
        // `task start <id> --anyway` and `task hold <id>` (task baf83d68), the line menu's Start anyway and Hold.
        StartAnyway = (task, folder) => SaidOnTask(task.Id, StartAnyway(task, folder)),
        Hold = (task, untilLimits) => Hold(task, untilLimits),
    };

    // --- start anyway and hold (task baf83d68) ----------------------------------------------------------------------

    /// <summary>
    /// Start anyway, and `task start &lt;id&gt; --anyway`: the task goes NOW, past the usage pace, the reserve, the alarm's
    /// hold and a hold of Petre's own (ClaudeSessions.StartAnyway has how). A task with no session to bring back gets a new
    /// one, started as his click starts one (uncapped), quietly (no window), in its one folder; several or none known is
    /// refused with the folders, as `task start` refuses.
    /// </summary>
    // <paramref name="folder"/>: the one `task start <id> --anyway --folder <path>` gave (task 80d999cf), for a task with
    // no session to bring back and several folders known; otherwise the task's one folder, as before.
    //
    // THE ANSWER SAYS WHAT WENT (task baf83d68, 2026-11-30): the sentence `task start <id> --anyway` replies with, so a
    // caller (the manager above all) can tell a session that came up from one still on its way. See StartedAnywaySaid.
    //
    // <paramref name="byPerson"/>: the line menu's own Start anyway, the person's click (final review of PR 2, M12). On an
    // Unclaimed task (click-made, waiting for Start) it is the way out of a Start whose claim lost: TaskService.
    // StartWithoutClaim clears the mark, the start goes on without claiming, and only once it went is "Started without a
    // claim: another Claude may be working on this thread." written (a refused start puts the mark back, re-review R3).
    // The pipe's twin (`task start <id> --anyway`) passes false and keeps refusing: a session must not override a claim
    // another PC won. Re-review R2: while Start's own claim is still out (ClaimingNow) it is refused too, or the claim's
    // Won would start a second session beside this one, or its Lost write "Not started" on a started task.
    public Result<string> StartAnyway(TaskItem task, Maybe<string> folder = default, bool byPerson = false) =>
        !manager.State.ClaudeTasksInEffect
            ? Result.Failure<string>(FeatureOff)
            // A click-made task waiting for Start (TaskItem.Unclaimed) is refused BEFORE seams.StartAnyway, which lifts the
            // task's holds: they must not go for a start that will not happen (review of Task 5, finding 2). Start anyway is
            // not the press that claims (see Start); the line menu shows this refusal on the line, the pipe's twin writes it
            // on the task (SaidOnTask). The person's own click goes past the claim instead (byPerson, above).
            : Current(task.Id).GetValueOrDefault(task).Unclaimed
                ? !byPerson
                    ? Result.Failure<string>(UnclaimedRefusal)
                    : ClaimingNow(task.Id)
                        ? Result.Failure<string>(ClaimStillOutRefusal)
                        : tasks.StartWithoutClaim(task.Id, () => GoAnyway(task, folder))
            : GoAnyway(task, folder);

    // The roads Start anyway takes once nothing refuses it (task baf83d68): ClaudeSessions.StartAnyway's answer, and for a
    // task with no session to bring back a new one in its folder.
    Result<string> GoAnyway(TaskItem task, Maybe<string> folder) =>
        seams.StartAnyway(task.Id).Bind(went => went switch
            {
                StartedAnyway.NothingToBringBack => folder.Or(() => Folders(task) is [var only] ? only : Maybe<string>.None).Match(
                    where => Start(task, where, quiet: true, clicked: true)
                        // The usage log's line and the footer's mark (task 3206e543), only once the start went.
                        .Tap(() => seams.NewSessionStartedAnyway(task.Id))
                        .Map(() => StartedAnywaySaid.NewSession(where)),
                    () => Result.Failure<string>(RemoteControl.FolderRefusal(Folders(task)))),
                StartedAnyway.WaitingStartWent => Result.Success(StartedAnywaySaid.WaitingStartWent),
                StartedAnyway.AlreadyWorking => Result.Success(StartedAnywaySaid.AlreadyWorking),
                // Its own reevaluate request is among the queued ones already (CommentWaker.Queued), so the rest are ahead.
                _ => Result.Success(StartedAnywaySaid.AskedToCarryOn(Math.Max(0, seams.DeliveriesQueued() - 1))),
            });

    /// <summary>
    /// A new session for the user's comment on a task none of whose sessions can be resumed any more (CommentWake's
    /// StartNew, Deskbar task b3da6664: "commenting should wake it up"). It starts in the task's likeliest folder, the repo
    /// of its latest session (ClaudeStart.Folders), quietly, since the comment box is no click on a terminal: no window
    /// opens, and a start that fails says so in the thread. Uncapped (`clicked`), as his comment's resume is: his comment
    /// is his act. Its first message tells it to read the thread first (ClaudeStart.CarryOn), where the comment is.
    /// </summary>
    // Only where there is one folder, as Start anyway (review): a task whose sessions all recorded a folder has exactly
    // one (its latest session's repo), but one whose sessions recorded none falls through to the workspace's guesses, and
    // taking the first of several silently could start in the wrong repo. A pick list cannot be shown from a comment box,
    // so the refusal names the menu, which can.
    public Result StartForComment(TaskItem task) => StartInOnlyFolder(task, clicked: true);

    /// <summary>
    /// A new session for a colleague's reply on a GitHub thread the task waits on (PR comment watch: a watch nudge with
    /// CommentWaker's MayStartNew) when none of the task's sessions can be resumed. Like <see cref="StartForComment"/>,
    /// quiet and in the task's one folder, but CAPPED: the reply is no act of Petre's.
    /// </summary>
    // Whole-branch review, Important 2: this went through StartForComment, whose `clicked` start is uncapped, so
    // ClaudeSessions.Start recorded a colleague's comment as Petre's own click (WakeReason.UserStart) in the wake ledger
    // and the usage log, and skipped the guards for starts nobody clicked for: a task he held (HeldByYou) and a task a
    // running session already holds (RunningHolder). Capped, the start is a queued-start in the ledger, a hold refuses
    // it (the refusal lands in the thread through CommentWaker), and with no free slot it waits its turn under a
    // "Waits to start" line. CommentWaker already holds such a delivery for a free slot before its plan reaches StartNew
    // (StartsTurn counts StartNew), as it holds every message of Deskbar's, so the queue is the rare case.
    //
    // A START THAT FAILS AFTER IT WAS ACCEPTED (Deskbar task 1a2af3a6, follow-up to Deskbar #1381's review finding 4). This
    // answers at once, and the start can still fail later: the folder gone or untrusted by the time `claude --bg` runs,
    // Claude Code missing, a capped start that waited in the queue and then failed. Such a failure used to reach only the
    // thread, so a task the other side had finished sat "in progress" with nobody on it. Now `failedLater` hears it too
    // (CommentWaker hands the task to its user then), after the thread's usual line, and only for a real failure: the two
    // answers that say the session DID start (WaitingAtStart, LateListing) are not failures to act on.
    public Result StartForReply(TaskItem task, Action<string>? failedLater = null) => StartInOnlyFolder(task, clicked: false, failedLater);

    Result StartInOnlyFolder(TaskItem task, bool clicked, Action<string>? failedLater = null) =>
        Folders(task) is [var only]
            // Only a comment of his own (clicked, StartForComment) may claim an unclaimed task's thread; a GitHub reply
            // (StartForReply) never does, and is refused for such a task (Start, UnclaimedRefusal).
            // Without failedLater the start's failure takes Start's quiet road (a line in the thread), as before.
            ? Start(task, only, quiet: true, clicked: clicked, claim: clicked,
                failed: failedLater is null ? null : error => ReplyStartFailed(task.Id, only, error, failedLater))
            : Result.Failure("Deskbar does not know which folder to start it in. Start Claude on the task from its menu to pick one.");

    // The reply start's later failure (see StartForReply): the thread's line first, exactly as a quiet start without a
    // `failed` callback says it (QuietStartFailed), then the caller's callback for a real failure only.
    void ReplyStartFailed(Guid taskId, string folder, string error, Action<string> failedLater)
    {
        QuietStartFailed(taskId, folder, error);
        // Deskbar shutting down before the session was listed is no failure of the session either (review of task 1a2af3a6):
        // it may be running and finish the task, so the task is not handed over for it.
        if (!WaitingAtStart.Says(error) && !LateListing.Says(error) && error != ClaudeSessions.ClosedBeforeFound) failedLater(error);
    }

    // What a quiet start with no `failed` callback does with its failure (Start's Failed): its line in the thread. A session
    // waiting on a question at its start was started (Deskbar-reports #32), and so was one Claude Code listed late
    // (LateListing): each line says so by itself.
    void QuietStartFailed(Guid taskId, string folder, string error) =>
        Say(taskId, WaitingAtStart.Says(error) || LateListing.Says(error) ? error : $"Could not start a Claude session in {folder}:\n\n{error}");

    /// <summary>
    /// Hold, and `task hold &lt;id&gt;`: the task's session is stopped and held until Petre starts it again
    /// (ClaudeSessions.Hold has how). A refusal answers at once; the stop itself lands a few seconds on, and a failure of it
    /// is said in the task's thread, as the Stop button's is.
    /// </summary>
    public Result Hold(TaskItem task, bool untilLimits = false) =>
        !manager.State.ClaudeTasksInEffect
            ? Result.Failure(FeatureOff)
            // untilLimits: held until the usage limits are back, then carried on by itself (ClaudeSessions.Hold).
            : seams.Hold(task.Id, untilLimits).Tap(holding => Observable.FromAsync(() => holding)
                .ObserveOn(scheduler)
                .Subscribe(
                    held => held.TapError(error => Note(task.Id, $"The task could not be held: {error}")),
                    error => Note(task.Id, $"The task could not be held: {error.Message}")))
                .Bind(_ => Result.Success());

    // The latest list while the feature is on; none while it is off, whatever was read before it was turned off.
    Maybe<IReadOnlyCollection<ClaudeAgent>> Latest =>
        manager.State.ClaudeTasksInEffect ? latest : Maybe<IReadOnlyCollection<ClaudeAgent>>.None;

    // --- going ------------------------------------------------------------------------------------------------------

    /// <summary>A double-click on a line, `Go` in the tasks window and `task go` (see the header).</summary>
    /// <param name="reason">
    /// What the wake ledger records when this resumes the session (WakeLedger, Deskbar task ec5efb52): the user's click
    /// unless `task go` through the pipe asked (pipe-go).
    /// </param>
    // The session is picked ONCE (review of task 6ce93d20): GoesTo reads the latest list, and SwitchTo's COM calls pump
    // the STA queue, so a list arriving during the switch could have made the hold judge one session and Open another.
    public Result Go(TaskItem task, WakeReason reason = WakeReason.UserOpen) =>
        GoesTo(task).Match(
            session => Held(task, session, reason).Bind(() => SwitchTo(task)).Tap(() => Open(task, session, reason)),
            () => SwitchTo(task));

    // The session Go and CanOpen go to (task 6ce93d20, TaskViews.SessionToGoTo(task, opens)): the hooks' order, passing
    // over a session that can neither be shown (listed with a process) nor resumed (its folder and transcript there), so a
    // task Claude runs on in VS Code is not offered Start Claude on this because an older session of it, with no process
    // and its worktree gone, wrote on the thread last. With no list ("cannot tell") the hooks' order alone, as before.
    Maybe<TaskSession> GoesTo(TaskItem task) =>
        Latest is { HasValue: true } listed
            // A session waiting on a question at its start can be opened too (Open attaches to it, Deskbar-reports #32).
            ? TaskViews.SessionToGoTo(task, s => Opens(s, listed.Value))
            : TaskViews.SessionToGoTo(task);

    /// <summary>The thread's Open on one session and `task open-session`: what going to that session does.</summary>
    /// <param name="reason">As <see cref="Go"/>'s: pipe-go for `task open-session`.</param>
    public Result OpenSession(TaskItem task, string sessionId, WakeReason reason = WakeReason.UserOpen) =>
        task.Sessions.TryFirst(s => s.Id == sessionId)
            .ToResult($"The task has no session {sessionId}")
            .Bind(session => Held(task, session, reason).Bind(() => SwitchTo(task)).Tap(() => Open(task, session, reason)));

    // THE USAGE PACE HOLDS THE PIPE'S RESUMES (usage pacing step 3, section 4; ClaudeSessions.ResumeHeld): `task go` and
    // `task open-session` sent by a session or the manager that would resume a session not listed are refused while no
    // slot is free, before anything moves, so the pipe's reply tells the caller. A listed session is only shown, which
    // costs nothing, and Petre's own clicks (UserOpen) are never held.
    // A row with no process is resumed like an unlisted session (task 7e59e27c, Open), so it is held like one.
    // A hosted session is never held here (review of task 44c1afef): opening it attaches over SSH to the server's session
    // and resumes nothing on this PC, so this PC's pace has no say in it.
    Result Held(TaskItem task, TaskSession session, WakeReason reason) =>
        !session.Hosted && Latest is { HasValue: true } listed && !ClaudeAgents.Runs(listed.Value, session.Id) && seams.TranscriptExists(session)
            ? seams.ResumeHeld(reason, task.Id).Match(held => Result.Failure(held), () => Result.Success())
            : Result.Success();

    Result SwitchTo(TaskItem task) => task.WorkspaceId.HasValue ? manager.Switch(task.WorkspaceId.Value) : Result.Success();

    // TASK 0045ddbf, review finding 3: what Open could not open is said in the thread only for the user's own click
    // (UserOpen). The pipe's `task go` and `task open-session` (PipeGo) come from a session or the manager, and a line
    // worded as his click would land in the thread of a task he never touched; for them the trace says it.
    void Open(TaskItem task, TaskSession session, WakeReason reason)
    {
        var tell = reason == WakeReason.UserOpen;
        // A session on the paired server (remote sessions step 3, TaskSession.Hosted) is neither listed nor resumable here:
        // a resume would start a copy of it on this PC. It opens in a terminal here that attaches to it there over SSH
        // (step 7, OpenHosted).
        if (session.Hosted)
        {
            OpenHosted(task, session, tell);
            return;
        }
        if (Latest is not { HasValue: true } listed)
        {
            // No list to go by, so no process to find a console from: the editor window only. Nothing is said in the
            // thread when there is none (review finding 2): with no list Deskbar cannot tell whether the session is
            // interactive at all, and while Claude tasks are turned off a line in the thread is not wanted.
            ToWindow(task, session.Id, session.Folder, Maybe<WindowHandle>.None, tell: false);
            return;
        }
        // TASK 7e59e27c (Petre: "opening the terminal from the task gave me this", a window that printed "Waking session
        // 06834d9d ... Couldn't wake 06834d9d - Can't open - this session is running in another terminal"). Only a row
        // WITH a process is shown at once. Claude Code goes on listing a background session whose process ended, with no
        // pid, and a window attached to that row has `claude attach` wake the session by itself, beside whatever Deskbar is
        // doing to it: that morning Deskbar was taking his comment to it, its 162K conversation compacted first, and the
        // attach's wake collided with it. Such a row is resumed below like an ended session instead
        // (ClaudeSessions.ResumeNow, which joins a wake already under way and waits for it), and the window opens on the
        // running session that comes back.
        if (listed.Value.TryFirst(a => a.SessionId == session.Id && a.HasProcess) is { HasValue: true } agent)
        {
            Shown(task, agent.Value, tell);
            return;
        }
        // DESKBAR-REPORTS #32: a session waiting on a question at its start (WaitingAtStart: listed with no process, recent, and no
        // transcript at all), such as approving the project's MCP servers. A
        // resume would stop at the same question, and with no transcript at all it would be called expired below, so the
        // thread's "Open it to answer" would have opened nothing. Instead a window is attached to its row: `claude attach`
        // is what `claude agents` does on Enter, which is where the question showed on the report's machine. The collision
        // 7e59e27c guards against above needs a wake of Deskbar's under way, and nothing of Deskbar's wakes such a session
        // (CommentWake's WaitsAtStart, keep-warm), so it does not arise here.
        if (listed.Value.TryFirst(a => a.SessionId == session.Id && !a.HasProcess) is { HasValue: true } waiting
            && WaitingAtStart.Waits(session, listed.Value, seams.Unbegun, scheduler.Now))
        {
            trace?.Invoke($"claude actions: {session.Id} waits on a question at its start, a window is attached to it");
            Attach(task, waiting.Value);
            return;
        }
        if (!seams.TranscriptExists(session))
        {
            // Said in the thread as well for his click (task 0045ddbf): CanOpen keeps the menus from offering this, but a
            // double-click on the line still lands here, and a click that does nothing silently reads as a broken Deskbar.
            trace?.Invoke($"claude actions: {session.Id} has expired, nothing to open");
            if (tell) Say(task.Id, ExpiredNothingToOpen);
            return;
        }
        Resume(task, session, reason);
    }

    /// <summary>
    /// Whether going to the task's Claude session (Go, Open Claude) can open anything: the session it goes to
    /// (TaskViews.SessionToGoTo) is listed as running, or can be resumed. Answered by the same steps Open takes, so a
    /// line or menu that offers Open Claude never offers a click that ends in Open's silent "has expired, nothing to
    /// open" (task 6a57f59b). With no list to go by ("cannot tell", the feature off or `claude` unreadable) Open goes to
    /// the session's editor window, so this says yes.
    /// </summary>
    //
    // TASK 6a57f59b (Petre, a screenshot of "background sleep probe" and its thread of "was resumed, but Claude Code did
    // not list it", then "doesn't open claude ... and it's waiting on me"): the session's git worktree had been removed,
    // so since task 0bdf74d0 the session counts as expired (ClaudeSessions.Resumable) and the thread offered Start Claude
    // on this. But the line's orange Claude icon and both lines' "Open Claude" menu items went by IsClaudes alone, so they
    // still offered Open Claude, whose click only wrote a trace line. Every place now asks this instead, and a task whose
    // session cannot come back offers Start Claude on this there, as its thread does.
    //
    // ONE PASS OVER THE SESSIONS (Deskbar task 2241c4ac). The board asks this for every Claude task's line on every redraw,
    // and the 2.6.278 trace put it high in TasksBoard.View. It used to pick the session through GoesTo (sorting the
    // sessions by the thread's last word and trying `Opens` on each until one passed) and then ask `Opens` again of the one
    // picked. With a list the two questions are the same one: GoesTo picks the first session `Opens` passes, falling back
    // to one it did not pass, so the session picked opens exactly when ANY of the task's sessions does. Any needs no
    // order, so neither the sort nor the second ask happen. Without a list GoesTo picks by the hooks' order alone and only
    // a hosted session is judged (by its server), as before.
    public bool CanOpen(TaskItem task) =>
        Latest is { HasValue: true } listed
            ? task.Sessions.Where(s => !s.Moved).Any(s => Opens(s, listed.Value))
            // A hosted session only by its server (OpenHosted): its transcript here is the mirror, which says nothing
            // about whether there is a session to attach to.
            : TaskViews.SessionToGoTo(task).Map(s => !s.Hosted || HostedOpens(s)).GetValueOrDefault(false);

    // Whether Open Claude can open this one session, judged by the latest list: a hosted one by its server; any other one
    // when it runs (task 7e59e27c: running, not merely listed, since Open resumes a row with no process, which needs the
    // transcript), waits on a question at its start (Deskbar-reports #32: Open attaches a window to it), or has its
    // transcript on disk to resume from. GoesTo and CanOpen both go by it, so they never disagree.
    bool Opens(TaskSession session, IReadOnlyCollection<ClaudeAgent> listed) =>
        session.Hosted ? HostedOpens(session)
        : ClaudeAgents.Runs(listed, session.Id)
          || WaitingAtStart.Waits(session, listed, seams.Unbegun, scheduler.Now)
          || seams.TranscriptExists(session);

    // A session on the paired server that Open Claude can attach to over SSH (OpenHosted): its server is paired and its
    // rows still list it running.
    bool HostedOpens(TaskSession session) => seams.HostedAttach(session).IsSuccess;

    // An interactive session's window: the console or terminal its process runs in (`found`, SessionWindow.Of), else the
    // VS Code window showing its folder, as the bar found it before.
    //
    // TASK 0045ddbf (Deskbar-reports #18, "terminal isn't even opening from the task"): this used to look for the editor
    // window only, and did nothing at all when there was none, so a session in a console window (Windows Server 2022 has
    // no Windows Terminal, and Deskbar's own trust terminal runs the task's session since task f77ad68c) could not be
    // opened, and nothing said why. Now a click (`tell`, see Open) that finds nothing, or cannot bring the window forward,
    // says so in the task's thread in one line; every other caller only traces it.
    void ToWindow(TaskItem task, string sessionId, string folder, Maybe<WindowHandle> found, bool tell) =>
        found.Or(() => seams.EditorWindow(folder).Map(hwnd => new WindowHandle(hwnd)))
            .Match(
                window => seams.BringForward(window).TapError(e =>
                {
                    trace?.Invoke($"claude actions: window of {sessionId} not brought forward: {e}");
                    if (tell) Say(task.Id, $"Open Claude found the window of this task's session but could not bring it forward: {e}");
                }),
                () =>
                {
                    trace?.Invoke($"claude actions: no window holds interactive session {sessionId} in {folder}");
                    if (tell) Say(task.Id, NoWindowToOpen(folder));
                });

    // The thread's line when an interactive session's window cannot be found (ToWindow).
    static string NoWindowToOpen(string folder) =>
        $"Open Claude found no window to bring forward: this task's session runs interactively in `{folder}`, and Deskbar "
        + "sees no terminal or VS Code window holding it. Go to it where it was started, or end it there and use Start Claude.";

    // The thread's line when the session Open goes to has ended for good (Open).
    const string ExpiredNothingToOpen =
        "Open Claude had nothing to open: this task's session has ended and Claude Code no longer keeps it. Use Start Claude for a new one.";

    // Resumed off the UI thread; shown once ClaudeSessions finds it listed. A failure was said in the thread there.
    void Resume(TaskItem task, TaskSession session, WakeReason reason) =>
        Observable.FromAsync(() => seams.Resume(task.Id, session, reason))
            .ObserveOn(scheduler)
            .Subscribe(
                woken => woken
                    .Tap(agent => Current(task.Id).Tap(t => Shown(t, agent, reason == WakeReason.UserOpen)))
                    .TapError(e => trace?.Invoke($"claude actions: {session.Id} not resumed: {e}")),
                error => trace?.Invoke($"claude actions: resume of {session.Id} threw: {error.Message}"));

    // A session the list shows, found at once or after a resume: ONE rule for both (final review, item 4), so a resumed
    // session someone sits in is never handed a terminal. Background: the window attached to it. Interactive: the console
    // or terminal its process runs in, else its editor window (ToWindow; `tell` as there).
    //
    // A task the keeper had given up on is running again now (final review, item 3), so the give-up goes: back to In
    // progress with no question, and the session's old resumes forgotten (seams.Forget, ClaudeSessions.Forget), or the
    // loop guard would still count them and give up again on the next poll. A double-click on such a task is Petre acting
    // on it, which is what the give-up was waiting for.
    void Shown(TaskItem task, ClaudeAgent agent, bool tell)
    {
        var current = Current(task.Id).GetValueOrDefault(task);
        if (SessionKeeper.GivenUp(current))
            tasks.SetStatus(current.Id, Deskbar.Core.Tasks.TaskStatus.InProgress)
                .Tap(() => seams.Forget(agent.SessionId))
                .TapError(e => trace?.Invoke($"claude actions: give-up on {current.Id} not cleared: {e}"));
        if (agent.Background) Attach(current, agent);
        // Interactive: the window its process runs in first (task 0045ddbf), then its folder's editor window.
        else ToWindow(current, agent.SessionId,
            current.Sessions.TryFirst(s => s.Id == agent.SessionId).Map(s => s.Folder).GetValueOrDefault(agent.Folder),
            seams.SessionWindow(agent), tell);
    }

    // OPEN CLAUDE ON A HOSTED SESSION (remote sessions step 7, Deskbar task 44c1afef; Petre, 2026-12-13: "so i can't start
    // a terminal window for the remote pc on this pc, right?"). The same window a local background session gets (Attach),
    // titled for the task and expected on its workspace, but running `ssh ... claude attach <short id>` against the server
    // (Core.Remote.SshAttach has the command and where each part comes from). The window open already is found by the
    // task's id in its title, as Attach finds its own, and brought forward; the AttachPending guard keeps a second click
    // during wt's start from attaching twice. A failure goes to the thread and to Petre at once when he clicked, else to the trace.
    void OpenHosted(TaskItem task, TaskSession session, bool tell)
    {
        if (manager.KnownWindows.FirstOrDefault(w => OnTask(manager, w, task)) is { } open)
        {
            seams.BringForward(open.Handle).TapError(e => trace?.Invoke($"claude actions: window on hosted {session.Id} not brought forward: {e}"));
            return;
        }
        if (Launching(session.Id))
        {
            // Traced (review of the branch, finding 2): ReopenHosted calls this too, and would otherwise not know.
            trace?.Invoke($"claude actions: a window on hosted {session.Id} is on its way already, not launched again");
            return;
        }

        var title = ClaudeStart.AttachTitle(task.Title, task.Id);
        var home = seams.Home();
        seams.HostedAttach(session)
            .Tap(target => trace?.Invoke($"claude actions: {session.Id} runs on {target.Host}, attaching over SSH as {target.ShortId}"))
            .Bind(target => Launch(task.WorkspaceId, Core.Remote.SshAttach.Window(target, title, home), Core.Remote.SshAttach.Console(target, title, home))
                .MapError(e => $"Deskbar could not open a terminal on session {target.ShortId} on the other PC:\n\n{e}"))
            .Tap(() => attaching = attaching.SetItem(session.Id, scheduler.Now))
            // Only his own click is answered in the thread (Open's header, task 0045ddbf); a pipe open goes to the trace.
            .TapError(e =>
            {
                if (tell) SayAndTell(task.Id, e);
                else trace?.Invoke($"claude actions: hosted {session.Id} not opened: {e}");
            });
    }

    /// <summary>
    /// Opens the SSH window on a task's hosted session again after the server's hidden attach pushed it off (Deskbar task
    /// c5e26d86, HostedActSender.ReopenWindow): a session takes one `claude attach` at a time, so a Stop or a ticked comment
    /// carried out there through its own attach closes the one Open Claude opened here. As ClaudeSessions.Reopen does for
    /// this PC's sessions, it waits for the old window to go first: opened while that one still shows, OpenHosted would only
    /// bring the dying window forward. Polled each ReopenPoll for at most ClaudeSessions.ReopenWithin; a window that
    /// lingers past that, a task closed meanwhile, or a session no longer the task's (moved, ended) gets nothing, said in
    /// the trace only. The open itself is OpenHosted's, without a click: a failure goes to the trace, never a message box.
    /// </summary>
    public void ReopenHosted(Guid taskId, string sessionId) =>
        Observable.Interval(ReopenPoll, scheduler)
            .Select(_ => Current(taskId))
            // Not while a window launched on the session is still on its way (AttachPending, review of the branch, finding 3):
            // OpenHosted would return without opening, and a window launched seconds ago may not be listed yet. A Stop
            // pressed right after Open Claude can be answered inside those ten seconds.
            .Where(task => task.HasNoValue || !task.Value.IsOpen || !HasWindow(manager, task.Value) && !Launching(sessionId))
            .Take(1)
            .Timeout(ClaudeSessions.ReopenWithin, scheduler)
            .Subscribe(
                task => task
                    .Where(t => t.IsOpen)
                    .Bind(t => t.Sessions.TryFirst(s => s.Id == sessionId && s.Hosted && !s.EndedByUser && !s.Moved && !s.Replaced).Map(s => (Task: t, Session: s)))
                    .Match(
                        found => OpenHosted(found.Task, found.Session, tell: false),
                        () => trace?.Invoke($"claude actions: window on hosted {sessionId} not reopened, its task is closed or no longer runs it there")),
                _ => trace?.Invoke($"claude actions: window on hosted {sessionId} not reopened, a window on its task was still open after {ClaudeSessions.ReopenWithin}"));

    // Whether a window was launched on the session less than AttachPending ago (see `attaching`).
    bool Launching(string sessionId) =>
        attaching.TryGetValue(sessionId, out var launched) && scheduler.Now - launched < AttachPending;

    // How often ReopenHosted looks whether the bumped window has gone. The SSH window closes within a second or two of the
    // bump; a second is the bar's own pace for its windows.
    static readonly TimeSpan ReopenPoll = TimeSpan.FromSeconds(1);

    // The window on a task's background session, titled for the task and opened on its workspace (the one in front for a
    // free task). A launch that fails (wt missing from the PATH, say) is said in the thread AND to Petre at once (final
    // review, item 12): he clicked and no window came, and the thread is not where he is looking.
    void Attach(TaskItem task, ClaudeAgent agent) =>
        AttachTo(ClaudeStart.AttachTitle(task.Title, task.Id), w => OnTask(manager, w, task), task.WorkspaceId, agent, e => SayAndTell(task.Id, e));

    /// <summary>
    /// The window on a background session (see the header): the open one with <paramref name="title"/> brought forward,
    /// else a new one attached to the session and expected on <paramref name="workspace"/> (none: the one in front). One
    /// implementation for a task's session and the manager's (ManagerActions), which has no task and so no thread: a
    /// launch that fails goes to <paramref name="failed"/>, with the reason.
    /// </summary>
    public void AttachTo(string title, Maybe<Guid> workspace, ClaudeAgent agent, Action<string> failed) =>
        AttachTo(title, w => Titled(manager, w, title), workspace, agent, failed);

    // The same, with the rule that tells the window already open: a task's window is found by the task's id in its title
    // (OnTask), the manager's by its fixed title (Titled). The title is the one a new window gets.
    // Internal for the project assistants (ManagerActions.Open): an assistant's window is found by its project's short id,
    // not the exact title, so a project renamed since the window opened does not get a second window (review finding).
    internal void AttachTo(string title, Func<WindowInfo, bool> isOpen, Maybe<Guid> workspace, ClaudeAgent agent, Action<string> failed)
    {
        if (manager.KnownWindows.FirstOrDefault(isOpen) is { } open)
        {
            seams.BringForward(open.Handle).TapError(e => trace?.Invoke($"claude actions: window on {agent.SessionId} not brought forward: {e}"));
            return;
        }
        if (attaching.TryGetValue(agent.SessionId, out var launched) && scheduler.Now - launched < AttachPending) return;

        // A background session's short id is the first eight characters of its id (measured, also after a resume).
        var shortId = agent.ShortId.GetValueOrDefault(agent.SessionId[..Math.Min(8, agent.SessionId.Length)]);
        var claude = seams.Claude();
        Launch(workspace, ClaudeStart.AttachWindow(shortId, agent.Folder, title, claude), ClaudeStart.AttachConsole(shortId, agent.Folder, title, claude))
            .Tap(() => attaching = attaching.SetItem(agent.SessionId, scheduler.Now))
            .TapError(e => failed($"Deskbar could not open a window on session {shortId}:\n\n{e}"));
    }

    /// <summary>
    /// Whether a window Deskbar opened on the task's session is open: the Windows Terminal window titled for the task, as
    /// Attach finds it. ClaudeSessions leaves a finished task's session running while one is (job 5 there), so a stop
    /// never closes the window Petre is reading.
    /// </summary>
    public static bool HasWindow(WorkspaceManager manager, TaskItem task) =>
        manager.KnownWindows.Any(w => OnTask(manager, w, task));

    /// <summary>
    /// Whether the window Deskbar opened on the task's session is the one in <paramref name="front"/> (task 2eeb5589):
    /// Petre is in it, maybe typing, so a usage-limit restart, which closes it, waits until he has left it.
    /// </summary>
    public static bool WindowInFront(WorkspaceManager manager, TaskItem task, WindowHandle front) =>
        manager.KnownWindows.Any(w => w.Handle == front && OnTask(manager, w, task));

    /// <summary>
    /// Opens the window on a task's background session again after a usage-limit restart closed it (task 2eeb5589,
    /// ClaudeSessions.Reopen): the same window a click opens (AttachTo), on the task's workspace, without switching to it.
    /// A launch that fails is said in the task's thread only, never in a message box as a click's is: nobody clicked,
    /// the restart may come overnight, and a modal box shown inside ClaudeSessions' poll would pump the dispatcher and
    /// let the next poll run inside this one.
    /// </summary>
    public void Reopen(TaskItem task, ClaudeAgent agent)
    {
        var current = Current(task.Id).GetValueOrDefault(task);
        AttachTo(ClaudeStart.AttachTitle(current.Title, current.Id), w => OnTask(manager, w, current), current.WorkspaceId, agent, e => Say(current.Id, e));
    }

    /// <summary>
    /// The task a window is on, when it is a window Deskbar opened on a task's session: the open task whose
    /// id the window's title carries (<see cref="ClaudeStart.NamesTask"/>), by the same rule Attach finds it by. The App selects
    /// that task whenever the window comes to the front (task 4846fde1, Petre: "active claude terminal window should
    /// highlight the current task in deskbar"), so the line of the session he is typing into is the one lit on the bar
    /// and in the tasks panel.
    /// </summary>
    /// <remarks>
    /// Only open tasks count, since a closed one is never selected (TaskSelection.KeepOnly). A window an older build
    /// opened carries no id, only the title cut to ClaudeStart.MaxTitle, so two tasks can give it; then the one with a
    /// session is meant (the window is on a session), and with both or neither having one there is no answer, never a
    /// guess that lights the wrong line. A VS Code window is never an answer: one folder holds the sessions of many tasks.
    /// </remarks>
    public Maybe<Guid> TaskOfWindow(WindowHandle window) =>
        manager.KnownWindows.TryFirst(w => w.Handle == window)
            .Bind(info => OnlyOne(tasks.Board.Tasks.Where(t => t.IsOpen && OnTask(manager, info, t)).ToList()))
            .Map(task => task.Id);

    // The one task a window's title names: the only one, else the only one of them with a session, else none.
    static Maybe<TaskItem> OnlyOne(IReadOnlyList<TaskItem> named) =>
        named is [var only] ? only
            : named.Where(t => t.Sessions.Any()).ToList() is [var withSession] ? withSession
            : Maybe<TaskItem>.None;

    // A Windows Terminal window with this title, or the console window Deskbar opens where there is no Windows Terminal
    // (claude.exe's own), as it reads now or read before a rename rule shortened it.
    static bool Titled(WorkspaceManager manager, WindowInfo window, string title) =>
        IsTerminal(window) && TitlesOf(manager, window).Contains(title);

    // A window Deskbar opened on this task's session: a terminal whose title, as it reads now or read before a rename rule
    // shortened it, carries the task's id (ClaudeStart.NamesTask), whatever the task is called now (task 8d3cb8a2: a
    // session renames its task seconds after a clicked start opened the window under the old title).
    //
    // Or, the old rule, a window titled with the task's CURRENT title and no id: what a build before the id opened. Such
    // windows outlive an update of Deskbar, so without this half an open terminal would be lost on the first start of the
    // new build. It finds them only while the task keeps the title it had, which is all it ever did. Once no build
    // without the id is in use this half can go. The manager's window is never one of them, though a task titled exactly
    // "Deskbar manager" gives its title (ManagerSession.WindowTitle): that task would otherwise hold the manager's
    // window as its own (HasWindow keeping its session alive, Open Claude bringing the manager forward).
    static bool OnTask(WorkspaceManager manager, WindowInfo window, TaskItem task) =>
        IsTerminal(window) && TitlesOf(manager, window).Any(t =>
            ClaudeStart.NamesTask(t, task.Id) || (t == ClaudeStart.AttachTitle(task.Title) && t != ManagerSession.WindowTitle));

    static bool IsTerminal(WindowInfo window) =>
        window.ProcessName.Equals(TerminalProcess, StringComparison.OrdinalIgnoreCase)
        || window.ProcessName.Equals(ConsoleProcess, StringComparison.OrdinalIgnoreCase)
        // The console window on a hosted session where there is no Windows Terminal (Core.Remote.SshAttach.Console) runs ssh.exe.
        || window.ProcessName.Equals(Core.Remote.SshAttach.ConsoleProcess, StringComparison.OrdinalIgnoreCase);

    // The window's title now and, when a rename rule changed it, the one it had before.
    static IReadOnlyList<string> TitlesOf(WorkspaceManager manager, WindowInfo window) =>
        manager.OriginalTitle(window.Handle).Map(t => (IReadOnlyList<string>)[window.Title, t]).GetValueOrDefault([window.Title]);

    // A terminal window started for the task: Windows Terminal's when wt.exe is installed, else a console window on
    // claude.exe (task abfe1db8: Windows Server 2022 has no Windows Terminal, and every window here failed with "Could not
    // start wt.exe"). Asked at each launch, like claude.exe's own lookup, so installing Windows Terminal while Deskbar
    // runs takes effect at the next click.
    Result Launch(Maybe<Guid> workspace, ProgramLaunch terminal, ConsoleLaunch console) =>
        seams.HasWindowsTerminal()
            ? Launch(workspace, new LaunchTarget(terminal, TerminalProcess), seams.Launch)
            // The console's ProgramLaunch is only what StartIn names the expectation by (claude.exe's file name); the
            // start itself is the console's, with its title and environment.
            : Launch(workspace, new LaunchTarget(new ProgramLaunch(console.Program, console.Arguments, console.WorkingDirectory), ConsoleProcessOf(console)),
                _ => seams.OpenConsole(console));

    // The process a console window shows as: its own program's (a classic console window reports its client as its owner),
    // so claude for the attach and trust consoles, whether claude.exe came by its full path or by name, and powershell for
    // the install console.
    static string ConsoleProcessOf(ConsoleLaunch console) => System.IO.Path.GetFileNameWithoutExtension(console.Program);

    // Expected on its workspace (the one in front for a free task or the manager) through StartIn, so it lands there like
    // any program `deskbar.cmd start` starts. With no workspace at all (an unnamed desktop in front) it is started where
    // Petre is.
    Result Launch(Maybe<Guid> on, LaunchTarget target, Func<ProgramLaunch, Result<int?>> starter) =>
        on.Or(manager.CurrentWorkspaceId) is { HasValue: true } workspace
            ? manager.StartIn(workspace.Value, target, starter).Bind(_ => Result.Success())
            : starter(target.Launch).Bind(_ => Result.Success());

    // --- starting ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// The folders a new session on the task could start in, the likeliest first (ClaudeStart.Folders): its latest
    /// session's repo, or the repos of its workspace's tasks and VS Code windows.
    /// </summary>
    public IReadOnlyList<string> Folders(TaskItem task) => Folders(task, guessAnyway: false);

    // The sort-out session's folder (SortOutSession) is never a place to start work: tasks it files keep a session there
    // until they move, and a free task's guesses would otherwise offer it. Added to every hidden list that reaches
    // ClaudeStart, on top of the workspace's own "Don't offer this" folders.
    static IReadOnlyCollection<string> WithSortOut(IReadOnlyCollection<string> hidden) =>
        [.. hidden, SortOutSession.FolderIn(AppPaths.NewStateDir)];


    // guessAnyway: the workspace's guesses even while it has a folder of its own (ClaudeStart.NewTaskFolders), for a
    // skill the folder lacks (SkillFolders).
    IReadOnlyList<string> Folders(TaskItem task, bool guessAnyway) =>
        ClaudeStart.Folders(task, tasks.Board, ClaudeStart.EditorRepos(seams.EditorFolderNames(task.WorkspaceId), tasks.Board),
            seams.WorkspaceFolder(task.WorkspaceId), WithSortOut(seams.HiddenFolders(task.WorkspaceId)), guessAnyway,
            neverStartIn: [SortOutSession.FolderIn(AppPaths.NewStateDir)],
            // Folders another group's workspace is home to stay out of the guesses (Deskbar task 1afff19c).
            foreign: seams.ForeignFolders(task.WorkspaceId));

    /// <summary>
    /// The folders a task not added yet would start in, on <paramref name="workspace"/> under <paramref name="parent"/>
    /// (ClaudeStart.NewTaskFolders): what the add box lists the skills of (task 3a872301).
    /// </summary>
    public IReadOnlyList<string> NewTaskFolders(Maybe<Guid> workspace, Maybe<Guid> parent) =>
        ClaudeStart.NewTaskFolders(workspace, parent, tasks.Board,
            ClaudeStart.EditorRepos(seams.EditorFolderNames(workspace), tasks.Board), seams.WorkspaceFolder(workspace),
            // The guesses even while the workspace has a folder (task fe32c1a1): the add box lists the skills of every
            // repo the workspace knows, and a task titled with one starts where it is (SkillFolders); whether Enter
            // starts Claude (EnterStartsClaude) only asks whether there is any folder, which the guesses do not change.
            WithSortOut(seams.HiddenFolders(workspace)), guessAnyway: true, foreign: seams.ForeignFolders(workspace));

    /// <summary>
    /// What the row menu's Folders submenu lists for <paramref name="workspace"/> (Deskbar task fe32c1a1): its own folder
    /// first when it has one, then every guess "Don't offer this" has not hidden, guessed even while the folder is set,
    /// so "Always start here" can move the folder to another of them.
    /// </summary>
    public IReadOnlyList<string> OfferedFolders(Guid workspace) =>
        ClaudeStart.NewTaskFolders(Maybe.From(workspace), Maybe<Guid>.None, tasks.Board,
            ClaudeStart.EditorRepos(seams.EditorFolderNames(Maybe.From(workspace)), tasks.Board),
            seams.WorkspaceFolder(Maybe.From(workspace)), WithSortOut(seams.HiddenFolders(Maybe.From(workspace))), guessAnyway: true,
            foreign: seams.ForeignFolders(Maybe.From(workspace)));

    /// <summary>
    /// Whether a plain Enter in an add box starts Claude on the note it adds (task 64c9eb8f; Petre: "switch enter vs
    /// ctrl+enter"; before it Enter only added and Ctrl+Enter started Claude). Yes while sessions keep their tasks, Claude
    /// Code is installed, and a task on <paramref name="workspace"/> under <paramref name="parent"/> has a folder to start
    /// in (<see cref="NewTaskFolders"/>, the very list <see cref="OfferInBackground"/> then starts in, or offers as the
    /// pick list when it holds several: a workspace with several repos needs the pick either way). No, Enter only adds, as
    /// Ctrl+Enter does: with sessions off the start would be refused with a message box after every add, without Claude
    /// Code every add would offer to install it (both settings default to on, so this is the case for anyone who never
    /// installed it), and on a workspace with no folder (a personal one, say) every add would open the folder pick list.
    /// The play button still asks in all three cases, since a press on it is a request for Claude.
    /// </summary>
    public bool EnterStartsClaude(Maybe<Guid> workspace, Maybe<Guid> parent) =>
        manager.State.ClaudeTasksInEffect && seams.ClaudeInstalled() && NewTaskFolders(workspace, parent).Count > 0;

    /// <summary>
    /// Starts the sort-out session on a task (sort-out session design; the add boxes' "Sort it out" target and the line's
    /// "Sort it out again"): a short Sonnet session (SortOutSession.Model) in the sort-out folder under the state directory,
    /// which joins the task like any session, asks the user through it when it must, and then hands the task off to a
    /// fresh session in the right repo (`task hand-off`). The returned task completes once Claude has answered the start,
    /// on the UI thread: success with the session found (or one that started but waits on a question or was listed late),
    /// or the failure, which has been written to the task's thread (a refusal before anything launched, SortOutRefused)
    /// and, for a start Claude itself failed, told in a message box too (SortOutStartFailed).
    /// </summary>
    //
    // IN ORDER:
    //   1. the sort-out folder (SortOutSession.FolderIn) is made if it is missing. It is Deskbar's own scratch folder, tied
    //      to no workspace and holding nothing; keeping the session's cwd there keeps it out of every repo.
    //   2. the task is flagged and its ended session entries are marked moved, in one save (TaskService.SortOut). Before
    //      the start, so the session's first prompt finds the flag and is briefed as a sort-out session
    //      (RemoteControl.SortOutStart), and so no poll before the new session joins clears the flag on "Sort it out
    //      again" (TaskBoard.SortOut has the why).
    //   3. the start goes through Start, as every task's start does, for its refusals (Claude sessions off, a closed task,
    //      a batch's subtask). `quiet` with our own `failed` (SortOutStartFailed): a clicked start's failure path
    //      (StartFailed) would open the trust terminal or the install terminal with the task's join line, and that
    //      terminal's session would join the task and do the work in the sort-out folder once step 4 has taken the flag
    //      back. A sort-out start reports its failure instead. `quiet` also skips the Git/GitHub CLI setup offer, which a
    //      session that never runs git does not need. `trust`: the folder is marked trusted for Claude Code first, the call a picked folder gets
    //      (seams.TrustFolder, ClaudeTrustFile). Start keeps that for a folder the user picked, never one an agent named on
    //      the pipe; this one is Deskbar's own and named by nobody, and without the trust `claude --bg` refuses to run in
    //      it on every machine's first sort-out. `background`: no terminal is attached, it is a short session the user
    //      meets through the task's questions. Not `clicked`, so it goes through the capped path (spec step 8: the
    //      sort-out start and the hand-off's start both wait for a free slot, the usage reserve and the login, like any
    //      start nobody holds the button for).
    //   4. a start that failed, at once or once Claude answered, takes the flag back (TaskService.SortOutFailed), so
    //      triage is not left skipping a task nothing will sort out, and "Sort it out again" can try once more. Not for the
    //      two answers that say the session DID start, waiting on a question or listed late
    //      (SortOutSession.StartErrorTakesFlagBack): that session is the sort-out session and needs the flag for its
    //      hand-off.
    public Task<Result> StartSortOut(Guid taskId)
    {
        var folder = SortOutSession.FolderIn(AppPaths.NewStateDir);
        var started = Current(taskId).ToResult($"Task {taskId.ToString()[..8]} is not on the board any more.")
            .Check(_ => Result.Try(() => System.IO.Directory.CreateDirectory(folder), e => $"Could not make the sort-out folder {folder}: {e.Message}"))
            .Check(_ => tasks.SortOut(taskId));
        if (started.IsFailure) return Task.FromResult(SortOutRefused(taskId, started.Error));
        var done = new TaskCompletionSource<Result>();
        var refused = Start(Current(taskId).GetValueOrDefault(started.Value), folder, Maybe.From(SortOutSession.Model),
            quiet: true, failed: error => done.TrySetResult(SortOutStartFailed(taskId, folder, error)),
            background: true, trust: true, went: () => done.TrySetResult(Result.Success()));
        return refused.IsFailure ? Task.FromResult(SortOutRefused(taskId, refused.Error)) : done.Task;
    }

    /// <summary>
    /// Whether a sort-out session could start now (final review, M1): Claude sessions on and Claude Code installed. The add
    /// boxes offer the "Sort it out" target only then, since a pick that can only be refused is a dead end.
    /// </summary>
    public bool CanStartSortOut => manager.State.ClaudeTasksInEffect && seams.ClaudeInstalled();

    // A sort-out start refused before anything launched (final review, M1): Claude sessions off, the folder not made, the
    // flag not set, a batch's subtask, a closed task. It used to take the flag back silently; now the reason goes to the
    // task's thread, as every other start failure's does, so the user sees why nothing is sorting the task out. No message
    // box: the user's click is on the add box or a line menu, and the thread is where the task's story is told. A task no
    // longer on the board has no thread to write to.
    Result SortOutRefused(Guid taskId, string error)
    {
        Say(taskId, $"The sort-out session did not start: {error}");
        return SortOutFailed(taskId, error);
    }

    // What `claude` answered a sort-out start that did not find its session (StartSortOut, steps 3 and 4), on the UI thread.
    // A session that started but waits on a question at its start, or was only listed late, did start: its line goes to the
    // thread as it is (the question one in a message box too, as StartFailed tells it, since Petre must answer it) and the
    // flag stays. Anything else is a real failure: written to the thread and told, never with a terminal (see step 3), and
    // the flag goes back.
    Result SortOutStartFailed(Guid taskId, string folder, string error)
    {
        if (!SortOutSession.StartErrorTakesFlagBack(error))
        {
            Say(taskId, error);
            if (WaitingAtStart.Says(error)) seams.Tell(error);
            return Result.Success();
        }
        Say(taskId, $"Could not start the sort-out session in {folder}:\n\n{error}");
        seams.Tell($"Deskbar could not start the sort-out session in {folder}:\n\n{error}");
        return SortOutFailed(taskId, error);
    }

    // A failed sort-out start (StartSortOut, step 4): the flag goes back (TaskService.SortOutFailed, which leaves the Moved
    // marks of step 2 in place, see TaskBoard.SortOutFailed), and the failure is passed on as it was.
    Result SortOutFailed(Guid taskId, string error)
    {
        tasks.SortOutFailed(taskId).TapError(e => trace?.Invoke($"claude actions: sort-out flag of {taskId} not taken back: {e}"));
        return Result.Failure(error);
    }

    // --- a workspace's folder, chosen (Deskbar task 50b61120) -----------------------------------------------------------
    //
    // Petre: "Add an option to set the folder for the claude workflows, which should also run claude and add permissions
    // on that choice". The folder is Workspace.Folder (task 6edcc65a). The row menu's "Folder…" (FloatingBar.ClaudeFolder.cs)
    // lands in ChooseWorkspaceFolder, and a folder given in the New workspace dialog in SetUpFolder. Together they:
    //   1. store the folder on the workspace (WorkspaceManager.SetWorkspaceFolder; the dialog's create already has), so a
    //      task there with no session yet starts in it (ClaudeStart.NewTaskFolders);
    //   2. trust it for Claude Code (seams.TrustFolder, ClaudeTrust): picking the folder for this purpose is Petre
    //      answering the trust prompt, and without the yes a background session there cannot start at all. Off the UI
    //      thread, since the file is a few hundred kilobytes and may be busy;
    //   3. ONLY when the trust could not be written (the file busy or missing, the home folder, or the write threw), open
    //      a terminal running plain `claude` there, on that workspace, the window the trust offer opens, so Claude Code's
    //      own prompt asks him there, which is what Deskbar did before. A trust that WAS written opens nothing (task
    //      e143f762): that terminal was a session with no task, a plain `claude` nobody asked for, left open on every
    //      pick. The folder is stored and trusted, so the next task started on the workspace runs there by itself.
    // A trust that fails is not told on its own: the terminal is the fallback and says it better. Only a terminal that
    // cannot open is told, since then nothing else would show. With Claude tasks off, the menu item says so and does
    // nothing, as "Start Claude on this" does; a folder from the dialog is stored as before and nothing more happens.

    /// <summary>
    /// The row menu's "Folder…": Windows' folder picker, and on a pick the folder stored on the workspace and
    /// <see cref="SetUpFolder"/>. A cancel changes nothing.
    /// </summary>
    public void ChooseWorkspaceFolder(Guid workspaceId)
    {
        if (!manager.State.ClaudeTasksInEffect)
        {
            seams.Tell(FeatureOff);
            return;
        }
        seams.PickFolder().Tap(folder => manager.SetWorkspaceFolder(workspaceId, folder)
            .Tap(() => SetUpFolder(workspaceId, folder))
            .TapError(seams.Tell));
    }

    // --- changing the offered folders (Deskbar task fe32c1a1) -----------------------------------------------------------
    //
    // Petre: "offered folders should allow changing, possibly through right click on the workspace", with a screenshot of
    // the pick list offering E:\repos\TaskSpaces and Deskbar's own AppData folder, the second there only because one
    // session on a task of that workspace had once run in it. He picked, of three designs:
    //   * "Always start here": the folder becomes the workspace's folder (Workspace.Folder), and from then on a task there
    //     with no session yet starts in it at once, with no pick list (ClaudeStart.NewTaskFolders guesses nothing while
    //     the workspace has a folder);
    //   * "Don't offer this": the folder joins Workspace.HiddenFolders and the guesses leave it out for good.
    // Both are in the folder pick window (PickList: a box to untick, and a button, since task 00a32cb6; a right-click on
    // the old pick list's folder until then) and on the row menu's Folders submenu
    // (FloatingBar.ClaudeFolder.cs). A free task's pick acts on the workspace in front, the one whose folder and
    // editors it was offered (App: WorkspaceFolder and EditorFolderNames read that one too); with none in front (an
    // unnamed desktop) the right-click does nothing, since there is no workspace to remember it on.
    //
    // "Always start here" trusts the folder in Claude Code in the background, as "Folder…" does, but opens no terminal:
    // the folders offered are ones sessions already ran in or editors have open, so the trust is there or the start's
    // own untrusted-folder question asks for it, and a pick list's start opens a window of its own anyway.

    /// <summary>"Always start here" (see above): <paramref name="folder"/> becomes the workspace's folder, trusted in the background.</summary>
    public Result KeepWorkspaceFolder(Guid workspaceId, string folder) =>
        // Trusted only while Claude tasks are on, as ChooseWorkspaceFolder refuses to with them off: the folder is still
        // stored, which is a setting, but nothing is written into Claude Code's own file for a feature that is off.
        manager.SetWorkspaceFolder(workspaceId, folder).Tap(() =>
        {
            if (manager.State.ClaudeTasksInEffect)
                Observable.Start(() => seams.TrustFolder(folder), seams.Background)
                    .Subscribe(
                        trusted => trusted.TapError(e => trace?.Invoke($"workspace folder: trust of {folder} not written: {e}")),
                        error => trace?.Invoke($"workspace folder: trust of {folder} failed: {error.Message}"));
        });

    /// <summary>"Don't offer this" (see above): <paramref name="folder"/> leaves the workspace's guessed folders.</summary>
    public Result HideWorkspaceFolder(Guid workspaceId, string folder) => manager.HideWorkspaceFolder(workspaceId, folder);

    // The workspace a task's pick list remembers a choice on: its own, or the one in front for a free task (see above).
    Maybe<Guid> FolderHome(TaskItem task) => task.WorkspaceId.Or(manager.CurrentWorkspaceId);

    /// <summary>
    /// Trusts <paramref name="folder"/> for Claude Code in the background; only when that trust could not be written does it
    /// open a terminal running plain `claude` in the folder on the workspace, where Claude Code asks for the trust itself.
    /// A terminal that cannot open is told. Nothing while Claude tasks are off.
    /// </summary>
    public void SetUpFolder(Guid workspaceId, string folder)
    {
        if (!manager.State.ClaudeTasksInEffect || string.IsNullOrWhiteSpace(folder)) return;
        Observable.Start(() => seams.TrustFolder(folder), seams.Background)
            .ObserveOn(scheduler)
            .Subscribe(
                // Written: done, nothing opens (task e143f762). Not written: the terminal is the fallback.
                trusted => trusted.TapError(e =>
                {
                    trace?.Invoke($"workspace folder: trust of {folder} not written: {e}");
                    UntrustedFolderTerminal(workspaceId, folder);
                }),
                // A write that threw wrote nothing either, so it gets the same fallback rather than a dead-end message.
                error =>
                {
                    trace?.Invoke($"workspace folder: trust of {folder} failed: {error.Message}");
                    UntrustedFolderTerminal(workspaceId, folder);
                });
    }

    // The fallback of a trust that was not written (SetUpFolder): plain `claude` in the folder, whose own prompt asks for
    // the trust. Plain, with no first message, because no task is behind a folder pick. Only a failure to open is told.
    void UntrustedFolderTerminal(Guid workspaceId, string folder) => TrustTerminal(folder, workspaceId).TapError(seams.Tell);

    // A TASK TITLED WITH A SKILL STARTS WHERE THAT SKILL IS (task 3a872301). "/refresh-pr 245" is a project's skill, and
    // a session started in another of the workspace's repos would not have it. So the folders Claude Code is known NOT
    // to have that skill in (SkillCatalog, from the add box's lists) are dropped; a folder never asked stays, since it
    // may well have it. When that would leave none (the skill is gone everywhere), the folders stay as they were, and
    // the session says it does not know the skill.
    //
    // A WORKSPACE WITH A FOLDER (task fe32c1a1) offers only that folder, so "/refresh-pr 245" on a workspace whose folder
    // lacks the skill would start there and not know it. When the folders given have no folder with the skill, the
    // workspace's guesses are asked too (ClaudeStart.Folders with guessAnyway), the list "Always start here" took away.
    IReadOnlyList<string> SkillFolders(TaskItem task, IReadOnlyList<string> folders)
    {
        if (ClaudeSkills.SkillOf(task.Title) is not { HasValue: true } skill) return folders;
        IReadOnlyList<string> Having(IEnumerable<string> candidates) =>
            candidates.Where(folder => seams.SkillsKept(folder).Map(skills => skills.Contains(skill.Value)).GetValueOrDefault(true)).ToList();
        return Having(folders) is { Count: > 0 } having
            ? having
            : Having(Folders(task, guessAnyway: true)) is { Count: > 0 } elsewhere
                ? elsewhere
                : folders;
    }

    /// <summary>
    /// "Stop Claude and close" (see the header): closes the task past the live-session refusal, then stops each of its
    /// running background sessions. The close is the answer; each stop lands in the task's thread later.
    /// </summary>
    public Result StopAndClose(TaskItem task)
    {
        // Read before the close: the live entries are what was running when Petre chose to stop it.
        var live = task.Sessions.Where(s => s.IsLive).Select(s => s.Id).ToHashSet();
        var listed = Latest.Map(list => list.Where(agent => live.Contains(agent.SessionId)).ToList());
        // A session hosted on a paired server (Deskbar task e88e67d0, bug 1) is never in this PC's `claude agents` list, so
        // the stops below never reached it and it ran on there after the close. It is ended the way End ends it (EndOne,
        // ClaudeSessions.EndSession sends it to its server), and the server's answer marks it ended by you in the thread.
        var hosted = task.Sessions.Where(s => s is { IsLive: true, Hosted: true }).ToList();
        return tasks.Close(task.Id, stoppingClaude: true).Tap(() => hosted.ForEach(session => EndOne(task.Id, session))).Tap(() => listed.Match(
            agents =>
            {
                agents.Where(agent => agent.Background).ToList().ForEach(agent => StopAfterClose(task.Id, agent));
                if (agents.Any(agent => !agent.Background))
                    Note(task.Id, "Claude's window is still open: a VS Code or terminal session cannot be stopped from Deskbar. Its next message tells it the task is closed.");
            },
            () => Note(task.Id, "Claude's sessions were not stopped: Deskbar cannot read Claude Code's list of sessions right now.")));
    }

    // `claude stop <short id>` off the UI thread (ClaudeSessions.StopNow), its answer back on it, said in the thread.
    void StopAfterClose(Guid taskId, ClaudeAgent agent)
    {
        var shortId = agent.ShortId.GetValueOrDefault(agent.SessionId[..Math.Min(8, agent.SessionId.Length)]);
        var at = scheduler.Now;
        trace?.Invoke($"claude sessions: stopping {agent.SessionId}, its task {taskId} was closed with Stop Claude and close");
        Observable.FromAsync(() => seams.Stop(shortId))
            .ObserveOn(scheduler)
            .Subscribe(
                stopped => Note(taskId, stopped.IsSuccess
                    ? $"Claude stopped by Deskbar at {at.ToLocalTime():HH:mm}, when the task was closed. Double-click the task to resume it."
                    : $"Claude could not be stopped: {stopped.Error}"),
                error => Note(taskId, $"Claude could not be stopped: {error.Message}"));
    }

    /// <summary>
    /// END AND END ALL SESSIONS (Deskbar-reports #32; ClaudeSessions.End.cs has how a session is ended). Ends the session
    /// <paramref name="only"/> names (its full id or the first characters of it, as the session lines show it), or every
    /// session of the task that may still run: live by the hooks' word, or listed by Claude Code, and not ended by the
    /// user already. A named session is ended even when it looks ended, since a process the list lost may still run it.
    /// The answer is how many ends were started; each one's outcome lands in the task's thread once it is done. Refused
    /// with the reason when there is nothing to end or the name matches no session (or more than one).
    /// </summary>
    public Result<int> EndSessions(TaskItem task, Maybe<string> only = default)
    {
        var chosen = only.HasValue
            ? NamedSession(task, only.Value).Map(session => (IReadOnlyList<TaskSession>)[session])
            : Endable(task) is { Count: > 0 } endable
                ? Result.Success(endable)
                : Result.Failure<IReadOnlyList<TaskSession>>("No session of this task is running, so there is nothing to end.");
        // An end refused at once (a hosted one whose server cannot take it, a session Deskbar is resuming right now) is not
        // counted (Deskbar-reports #95): `task end-sessions` answered "Ending 1 session" over a refusal, and nothing ended.
        // When every end was refused, the answer is the refusals themselves, so the caller is told why instead of success.
        return chosen
            .Map(sessions => sessions.Select(session => EndOne(task.Id, session)).ToList())
            .Bind(outcomes => outcomes.Count(refused => refused.HasNoValue) is var started and > 0
                ? Result.Success(started)
                : Result.Failure<int>(string.Join(" ", outcomes.Select(refused => refused.GetValueOrDefault("")).Distinct())));
    }

    /// <summary>
    /// The sessions End all sessions ends (<see cref="EndSessions"/> without a name): live, or listed by Claude Code, and not
    /// ended by the user already. The menus count them for their label and offer the item only when there is one.
    /// </summary>
    public IReadOnlyList<TaskSession> Endable(TaskItem task) =>
        task.Sessions
            .Where(s => !s.EndedByUser && !s.Replaced && !s.Moved && (s.IsLive || Latest.Map(list => list.Any(a => a.SessionId == s.Id)).GetValueOrDefault(false)))
            .ToList();

    // The session a name means: its full id, or the one session whose id starts with it.
    static Result<TaskSession> NamedSession(TaskItem task, string name) =>
        task.Sessions.Where(s => s.Id.StartsWith(name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList() switch
        {
            [var one] => one,
            [] => Result.Failure<TaskSession>($"No session of this task is called {name}."),
            _ => Result.Failure<TaskSession>($"More than one session of this task starts with {name}; give more of its id."),
        };

    // One End through the seam; its outcome is said in the thread by ClaudeSessions.EndSession. The answer is the refusal
    // when the seam refused at once (its task already done and failed: a hosted end whose server cannot take it, or a session
    // Deskbar is resuming right now, both decided before anything runs), and none when the end was started. A local end that
    // fails later, after `claude stop` or the kill, is said in the thread only, as before.
    Maybe<string> EndOne(Guid taskId, TaskSession session)
    {
        trace?.Invoke($"claude actions: ending session {session.Id} of task {taskId} at the user's word");
        // Called here rather than inside Observable.FromAsync, so a refusal can be seen at once; a throw from the seam is
        // still caught and said in the thread, as FromAsync's onError said it before.
        Task<Result<string>> ending;
        try { ending = seams.EndSession(taskId, session); }
        catch (Exception e) { ending = Task.FromException<Result<string>>(e); }
        if (ending.IsCompletedSuccessfully && ending.Result.IsFailure)
        {
            trace?.Invoke($"claude actions: session {session.Id} not ended: {ending.Result.Error}");
            return ending.Result.Error;
        }
        Observable.FromAsync(() => ending)
            .ObserveOn(scheduler)
            .Subscribe(
                ended => ended.TapError(e => trace?.Invoke($"claude actions: session {session.Id} not ended: {e}")),
                error => Note(taskId, $"Session {ShortOf(session.Id)} could not be ended: {error.Message}"));
        return Maybe<string>.None;
    }

    /// <summary>
    /// THE STOP BUTTON (task e58a63c4; Petre: "add a stop button to the task which will stop the session, similar to what
    /// esc does in terminal"). Ends the turn each of the task's working background sessions is on, leaving the session
    /// idle with its conversation, as Esc does (ClaudeSessions.StopTurn has how, and what it costs). The answer is whether
    /// the stop was started; how each one went lands in the task's thread once `claude` has answered, a few seconds on.
    /// Refused, with the reason, when nothing of the task is working, or when only a VS Code or terminal session is: Deskbar
    /// does not know which process that is, and its own window's Esc does it.
    /// </summary>
    public Result StopTurn(TaskItem task)
    {
        TraceStopCaller(task);
        // A hosted session working on the task (by the server's rows, seams.HostedBusy) is stopped on the server (step 5,
        // part A). Held for StopHold as a local stop is, so the button does not offer it again before the rows catch up.
        var hosted = HostedStoppable(task).ToList();
        if (hosted.Count > 0)
        {
            var now = scheduler.Now;
            hosted.ForEach(session => stoppedAt = stoppedAt.SetItem(session.Id, now));
            return hosted.Select(session => seams.HostedStop(task.Id, session))
                .Aggregate(Result.Success(), (all, one) => Result.Combine(all, one))
                .Tap(() => Note(task.Id, "Stopping Claude's turn on the other PC…"));
        }
        if (Latest.GetValueOrDefault() is not { } list)
            return Result.Failure("Deskbar cannot read Claude Code's list of sessions right now, so it cannot tell what to stop.");
        var working = Stoppable(task, list).ToList();
        if (working.Count == 0)
            return Result.Failure(list.Any(agent => !agent.Background && IsWorkingOn(task, agent))
                ? "Claude runs in a VS Code or terminal window on this task: press Esc there to stop it."
                : task.Sessions.Any(s => JustStopped(s.Id))
                    ? "Claude's turn on this task was stopped a moment ago."
                    : "Claude is not working on this task right now.");
        working.ForEach(pair => StopTurnOf(task.Id, pair.Session, pair.Agent));
        return Result.Success();
    }

    // WHO ASKED FOR THE STOP (Deskbar task 6ce166f1). On 2026-12-15 two hosted turns were stopped (12:01:34 and 12:04:00,
    // "hosted acts: stop ... queued") and the owner is sure he pressed nothing. The trace could not say why: no `task
    // stop-claude` came through the pipe and neither task was in a batch, so it had to be one of the Stop controls (the
    // page's disc beside send, a list or Inbox line's Stop, the line menu's Stop Claude) or a path nobody knows about,
    // and none of them writes a line. So every stop writes its caller here, one line, as the Deskbar frames of the call
    // stack: a click's lambda carries the name of the method that built the control (`<LineButtonsOf>b__…` is the Inbox
    // line, `StopInBox` the page's disc, a menu's builder for Stop Claude), and the pipe and the batch show as
    // RemoteControl frames. Built only while the trace is on (trace is null otherwise) and stops are rare, so walking
    // the stack costs nothing that matters. Leave it in until a stop nobody pressed has been explained.
    void TraceStopCaller(TaskItem task)
    {
        if (trace is null) return;
        var frames = new System.Diagnostics.StackTrace(1, false).GetFrames()
            .Select(f => f.GetMethod())
            .Where(m => m?.DeclaringType is { } type && type != typeof(ClaudeTaskActions)
                && (type.Namespace ?? "").StartsWith("Deskbar", StringComparison.Ordinal))
            .Take(6)
            .Select(m => $"{m!.DeclaringType!.Name}.{m.Name}");
        trace($"claude actions: stop asked for task {task.Id} from {string.Join(" < ", frames)}");
    }

    /// <summary>
    /// Whether the Stop button has something to stop on this task (<see cref="StopTurn"/>): a live background session of it
    /// that the list says is working. Asked by the lines and the thread to show the button only then.
    /// </summary>
    public bool CanStopTurn(TaskItem task) => HostedStoppable(task).Any() || Latest.GetValueOrDefault() is { } list && Stoppable(task, list).Any();

    // The task's live hosted sessions the server's rows say are working, and that the button did not just stop.
    IEnumerable<TaskSession> HostedStoppable(TaskItem task) =>
        task.Sessions.Where(s => s is { Hosted: true, IsLive: true } && seams.HostedBusy(s.Id) && !JustStopped(s.Id));

    // ---- THE SESSION'S PERMISSION MODE ON THE TASK'S PAGE (Deskbar task 423db406) ----------------------------------------
    //
    // The page shows the mode of the running session it follows as a pill at the right end of its comment box's tick row
    // ("⏵⏵ Auto mode ▾", TasksWindow.SessionMode.cs; first the terminal's footer line under the box, look A picked on 2026-12-07,
    // a pill since task afeee4ef), and a click opens a menu of modes. Which mode: the session's hooks' word
    // (TaskService.ModeOf), else the transcript's last (ChatProgress.Mode, after a restart until the next hook). A switch is
    // offered only where Deskbar can make it: a background session it can attach to, with a process, no question waiting
    // in it, and NO Deskbar terminal window open on it. The owner chose that last rule ("A, and leave an open window
    // alone"): Claude Code lets one window attach at a time, so the hidden attach would close his window; the pill then
    // has no caret and its tooltip says to press Shift+Tab there instead.

    /// <summary>The pill's tooltip says this when the session is not a background one: a VS Code panel or a terminal of its own.</summary>
    public const string ModeInTerminal = "in VS Code or a terminal: press Shift+Tab there";

    /// <summary>The pill's tooltip says this while a Deskbar terminal window is open on the session (see above).</summary>
    public const string ModeWindowOpen = "a terminal window is open on it: press Shift+Tab there";

    /// <summary>
    /// The pill's tooltip says this while a permission question or a dialog waits in the session: Shift+Tab would land in the dialog
    /// (in a permission dialog it picks an answer), so nothing is pressed until it is answered.
    /// </summary>
    public const string ModeQuestionWaits = "a question waits in the session: answer it first";

    /// <summary>The pill's tooltip says this with no list of sessions to judge by (the feature off, `claude` unreadable).</summary>
    public const string ModeNoList = "Deskbar cannot read Claude Code's sessions now";

    // Sessions a switch is under way in, and the mode each is heading for. UI thread only.
    ImmutableDictionary<string, SessionMode> modeSwitches = ImmutableDictionary<string, SessionMode>.Empty;

    /// <summary>
    /// What the page of <paramref name="task"/> shows of the running session <paramref name="sessionId"/>'s mode, or null
    /// when neither its hooks nor its transcript (<paramref name="fromTranscript"/>) have named one.
    /// </summary>
    public SessionModeView? ModeOf(TaskItem task, string sessionId, Maybe<SessionMode> fromTranscript) =>
        tasks.ModeOf(sessionId).Or(fromTranscript) is { HasValue: true } mode
            ? new SessionModeView(mode.Value, ModeBlocked(task, sessionId),
                modeSwitches.TryGetValue(sessionId, out var heading) ? heading : Maybe<SessionMode>.None)
            : null;

    // The agent to attach to when the page can switch this session's mode, or why it cannot (the pill's tooltip).
    Result<ClaudeAgent> ModeAgent(TaskItem task, string sessionId) =>
        Latest.GetValueOrDefault() is not { } list ? Result.Failure<ClaudeAgent>(ModeNoList)
        : list.TryFirst(agent => agent.SessionId == sessionId) is not { HasValue: true } listed
          || !listed.Value.Background || listed.Value.ShortId.HasNoValue || !listed.Value.HasProcess ? Result.Failure<ClaudeAgent>(ModeInTerminal)
        : listed.Value.WaitsOnPrompt ? Result.Failure<ClaudeAgent>(ModeQuestionWaits)
        : HasWindow(manager, task) ? Result.Failure<ClaudeAgent>(ModeWindowOpen)
        : listed.Value;

    Maybe<string> ModeBlocked(TaskItem task, string sessionId) =>
        ModeAgent(task, sessionId) is { IsFailure: true } blocked ? blocked.Error : Maybe<string>.None;

    /// <summary>
    /// Switches the running background session <paramref name="sessionId"/> of <paramref name="task"/> to
    /// <paramref name="wanted"/> through a hidden `claude attach` (ModeSwitch, ClaudeTaskSeams.Attach). A refusal comes back
    /// at once; how the switch went lands later: the pill shows the new mode, or the task's thread says why not.
    /// </summary>
    public Result SwitchMode(TaskItem task, string sessionId, SessionMode wanted)
    {
        if (modeSwitches.ContainsKey(sessionId)) return Result.Failure("A mode switch is already under way in this session.");
        // Not beside Remote Control's hidden attach on the same session (task c1c2d155): the second attach would take it.
        if (remoteControlSwitches.Contains(sessionId)) return Result.Failure("Remote Control is being turned on in this session: try again in a moment.");
        if (modelSwitches.ContainsKey(sessionId)) return Result.Failure("The model is being changed in this session: try again in a moment.");
        var found = ModeAgent(task, sessionId);
        if (found.IsFailure) return Result.Failure($"The mode cannot be changed from here: {found.Error}.");
        var agent = found.Value;
        modeSwitches = modeSwitches.SetItem(sessionId, wanted);
        changed.OnNext(Unit.Default);
        trace?.Invoke($"claude actions: mode switch on task {task.Id}, session {sessionId}, to {wanted}");
        var shortId = agent.ShortId.Value;
        var folder = agent.Folder.Length > 0 ? agent.Folder : null;
        // A dialog that opens in the session from now on stops the presses (ModeSwitch's header): the hooks mark it on the UI
        // thread, the loop reads it from the pool, and TaskService keeps it in an immutable map for that.
        var began = tasks.Now;
        Observable.FromAsync(() => Task.Run(async () =>
            {
                // The attach is ended whatever happens, so the session is never left with a hidden client on it.
                var attached = seams.Attach(shortId, folder);
                if (attached.IsFailure) return new ModeSwitchEnd(Result.Failure<SessionMode>(attached.Error), Maybe<SessionMode>.None);
                using var terminal = attached.Value;
                return await ModeSwitch.To(terminal, wanted, delay => Task.Delay(delay), () => tasks.DialogOpenedSince(sessionId, began));
            }))
            .ObserveOn(scheduler)
            .Subscribe(
                switched => ModeSwitched(task.Id, sessionId, wanted, switched),
                error => ModeSwitched(task.Id, sessionId, wanted, new ModeSwitchEnd(Result.Failure<SessionMode>(error.Message), Maybe<SessionMode>.None)));
        return Result.Success();
    }

    /// <summary>
    /// `task mode &lt;id&gt; &lt;mode&gt;` (task 423db406): <see cref="SwitchMode"/> on the task's running session. With more
    /// than one running, the one that joined last, which is the one its page most likely follows.
    /// </summary>
    public Result SwitchModeOf(TaskItem task, SessionMode wanted) =>
        Latest.GetValueOrDefault() is not { } list
            ? Result.Failure($"The mode cannot be changed from here: {ModeNoList}.")
            : task.Sessions
                .Where(session => list.Any(agent => agent.SessionId == session.Id && agent.HasProcess))
                .OrderByDescending(session => session.Joined)
                .TryFirst()
                .ToResult("No session of this task is running now.")
                .Bind(session => SwitchMode(task, session.Id, wanted));

    // A switch ended: the mode it reached is the session's mode now (the hooks would say so only at its next one), and a
    // failure says why in the task's thread, the way the Stop button's does.
    void ModeSwitched(Guid taskId, string sessionId, SessionMode wanted, ModeSwitchEnd switched)
    {
        modeSwitches = modeSwitches.Remove(sessionId);
        // The last mode the footer showed is the session's mode now, whether or not it is the one picked: a failure after
        // some presses took leaves it there (review of the branch), and the hooks would say so only at the next one.
        switched.Last.Tap(last => tasks.ModeHeard(sessionId, last));
        switched.Outcome.TapError(error => Note(taskId, $"Could not switch Claude to {SessionModes.Name(wanted).ToLowerInvariant()} mode: {error}."));
        trace?.Invoke($"claude actions: mode switch in session {sessionId} to {wanted}: {(switched.Outcome.IsSuccess ? "done" : switched.Outcome.Error)}");
        changed.OnNext(Unit.Default);
    }

    // ---- the session's model on the task's page (Deskbar task 86347515) ------------------------------------------------
    //
    // The pill at the left end of the comment box's foot row (TasksWindow.SessionModel.cs). The name is the transcript's word
    // (SessionModels); the switch goes through a hidden attach (ModelSwitch), under the mode switch's rules: a background session
    // with a process, no question waiting in it, and no terminal window of the owner's on it, which the attach would close. A
    // hosted session's switch is its server's (HostedActSender.SwitchModel).

    /// <summary>The model pill's tooltip says this when the session is a VS Code panel's or a terminal's own.</summary>
    public const string ModelInTerminal = "in VS Code or a terminal: type /model there";

    /// <summary>The model pill's tooltip says this while a terminal window is open on the session.</summary>
    public const string ModelWindowOpen = "a terminal window is open on it: type /model there";

    /// <summary>The model pill's tooltip says this while the session has no process to switch.</summary>
    public const string ModelAsleep = "the session is not running: a comment wakes it";

    // Sessions whose model is being changed, here or on their server, and the family each is heading for. UI thread only.
    ImmutableDictionary<string, string> modelSwitches = ImmutableDictionary<string, string>.Empty;

    // The model a switch landed on, until the transcript names it too. In the middle of a turn Claude Code writes nothing about
    // a switch before the next reply (measured 2.1.355), and until then the transcript's last word is the old model. Bounded
    // (ModelLandedFor), so a session put on yet another model somewhere else is not misnamed for long. UI thread only.
    ImmutableDictionary<string, (string Name, DateTimeOffset At)> modelLanded = ImmutableDictionary<string, (string Name, DateTimeOffset At)>.Empty;
    static readonly TimeSpan ModelLandedFor = TimeSpan.FromMinutes(10);

    // See modelLanded. A hosted switch lands on a family's name alone ("Sonnet"), which "Sonnet 5.6" in the transcript answers.
    string ModelShown(string sessionId, string fromTranscript)
    {
        if (!modelLanded.TryGetValue(sessionId, out var landed)) return fromTranscript;
        if (fromTranscript != landed.Name && !fromTranscript.StartsWith(landed.Name + " ", StringComparison.Ordinal) && tasks.Now - landed.At < ModelLandedFor)
            return landed.Name;
        modelLanded = modelLanded.Remove(sessionId);
        return fromTranscript;
    }

    /// <summary>
    /// What the page of <paramref name="task"/> shows of the session <paramref name="sessionId"/>'s model, or null while its
    /// transcript (<paramref name="fromTranscript"/>) has named none.
    /// </summary>
    public SessionModelView? ModelOf(TaskItem task, string sessionId, Maybe<string> fromTranscript) =>
        fromTranscript.TryGetValue(out var name)
            ? new SessionModelView(ModelShown(sessionId, name), ModelBlocked(task, sessionId),
                modelSwitches.TryGetValue(sessionId, out var heading) ? heading : Maybe<string>.None)
            : null;

    // Why the session's model cannot be changed from here now, or none.
    Maybe<string> ModelBlocked(TaskItem task, string sessionId)
    {
        if (task.Sessions.TryFirst(s => s.Id == sessionId) is not { HasValue: true } found || !found.Value.IsLive) return ModelAsleep;
        // An SSH window on a hosted session counts too: the server's attach would close it (RemoteControlOn).
        if (HasWindow(manager, task)) return ModelWindowOpen;
        if (found.Value.Host.HasValue) return seams.HostedModelBlocked(found.Value);
        if (Latest.GetValueOrDefault() is not { } list) return ModeNoList;
        if (list.TryFirst(agent => agent.SessionId == sessionId) is not { HasValue: true } listed || !listed.Value.HasProcess) return ModelAsleep;
        return !listed.Value.Background || listed.Value.ShortId.HasNoValue ? ModelInTerminal
            : listed.Value.WaitsOnPrompt ? ModeQuestionWaits
            : Maybe<string>.None;
    }

    /// <summary>
    /// Puts the running session <paramref name="sessionId"/> of <paramref name="task"/> on the newest model of
    /// <paramref name="wanted"/>'s family, that session only. A refusal comes back at once; how it went lands later: the
    /// transcript names the new model, which the pill shows, or the task's thread says why not.
    /// </summary>
    public Result SwitchModel(TaskItem task, string sessionId, ModelChoice wanted)
    {
        if (modelSwitches.ContainsKey(sessionId)) return Result.Failure("The model is already being changed in this session.");
        // One hidden attach per session: a second would take it from the first (task c1c2d155).
        if (modeSwitches.ContainsKey(sessionId)) return Result.Failure("A mode switch is under way in this session: try again in a moment.");
        if (remoteControlSwitches.Contains(sessionId)) return Result.Failure("Remote Control is being turned on in this session: try again in a moment.");
        if (ModelBlocked(task, sessionId).TryGetValue(out var why)) return Result.Failure($"The model cannot be changed from here: {why}.");
        var session = task.Sessions.First(s => s.Id == sessionId);
        Task<Result<string>> work;
        if (session.Host.HasValue)
            // Asked on the UI thread, as HostedActSender's Ask wants; the server does the waiting.
            work = seams.HostedSwitchModel(task.Id, session, wanted).Map(() => wanted.Name);
        else
        {
            var agent = Latest.Value.First(a => a.SessionId == sessionId);
            var shortId = agent.ShortId.Value;
            var folder = agent.Folder.Length > 0 ? agent.Folder : null;
            // A dialog the hooks hear open from now on stops the keys, as it stops ModeSwitch's.
            var began = tasks.Now;
            work = Task.Run(async () =>
            {
                // The attach is ended whatever happens, so the session is never left with a hidden client on it.
                var attached = seams.Attach(shortId, folder);
                if (attached.IsFailure) return Result.Failure<string>(attached.Error);
                using var terminal = attached.Value;
                return await ModelSwitch.To(terminal, wanted, delay => Task.Delay(delay), () => tasks.DialogOpenedSince(sessionId, began));
            });
        }
        modelSwitches = modelSwitches.SetItem(sessionId, wanted.Name);
        changed.OnNext(Unit.Default);
        trace?.Invoke($"claude actions: model switch on task {task.Id}, session {sessionId}, to {wanted.Name}");
        Observable.FromAsync(() => work)
            .ObserveOn(scheduler)
            .Subscribe(
                switched => ModelSwitched(task.Id, sessionId, wanted, switched),
                error => ModelSwitched(task.Id, sessionId, wanted, Result.Failure<string>(error.Message)));
        return Result.Success();
    }

    // A switch ended. A success needs no word in the thread: the pill shows it.
    void ModelSwitched(Guid taskId, string sessionId, ModelChoice wanted, Result<string> switched)
    {
        modelSwitches = modelSwitches.Remove(sessionId);
        switched.Tap(name => modelLanded = modelLanded.SetItem(sessionId, (name, tasks.Now)));
        switched.TapError(error => Note(taskId, $"Could not switch Claude to {wanted.Name}: {error.TrimEnd('.')}."));
        trace?.Invoke($"claude actions: model switch in session {sessionId} to {wanted.Name}: {(switched.IsSuccess ? "done" : switched.Error)}");
        changed.OnNext(Unit.Default);
    }

    /// <summary>`task model &lt;id&gt; &lt;model&gt;` (task 86347515): <see cref="SwitchModel"/> on the task's running session, the one that joined last if there are more.</summary>
    public Result SwitchModelOf(TaskItem task, ModelChoice wanted) =>
        // One that can be switched comes first, so a sleeping session that joined later does not hide the running one. With none,
        // the refusal says why for the newest.
        task.Sessions.Where(s => s.IsLive).OrderBy(s => ModelBlocked(task, s.Id).HasValue).ThenByDescending(s => s.Joined).TryFirst()
            .ToResult("No session of this task is running now.")
            .Bind(session => SwitchModel(task, session.Id, wanted));

    // ---- Remote Control on (Deskbar task c1c2d155) ------------------------------------------------------------------

    // Sessions Remote Control is being turned on in, here or on their server. UI thread only.
    ImmutableHashSet<string> remoteControlSwitches = ImmutableHashSet<string>.Empty;

    /// <summary>
    /// Phone on a session's line in the task window (Deskbar task c1c2d155, Core's SessionRemoteControl has the why and the
    /// measurements): Remote Control turned on in the running session <paramref name="sessionId"/> of
    /// <paramref name="task"/>, so Petre carries on from the Claude app on his phone. A refusal comes back at once; how it
    /// went lands in the task's thread a few seconds on, with the session's claude.ai link when it worked. A session of
    /// this PC goes through a hidden `claude attach`, as the mode switch does; a hosted one through its server
    /// (HostedActSender.RemoteControlOn). A session that has it on already only gets its link said again.
    /// </summary>
    public Result RemoteControlOn(TaskItem task, string sessionId)
    {
        if (task.Sessions.TryFirst(s => s.Id == sessionId) is not { HasValue: true } found)
            return Result.Failure($"The task has no session {sessionId}.");
        var session = found.Value;
        if (!session.IsLive) return Result.Failure("This session has ended: Remote Control can only be turned on in a running one.");
        if (remoteControlSwitches.Contains(sessionId)) return Result.Failure("Remote Control is already being turned on in this session.");
        // One hidden attach per session (review of the branch): a second takes the session from the first, whose keys then
        // go nowhere. The mode switch refuses the other way round.
        if (modeSwitches.ContainsKey(sessionId)) return Result.Failure("A mode switch is under way in this session: try again in a moment.");
        if (modelSwitches.ContainsKey(sessionId)) return Result.Failure("The model is being changed in this session: try again in a moment.");
        // A terminal window open on the task, this PC's or an SSH one on a hosted session's server: Petre types it there.
        // The hidden attach would take the session from that window (one attach at a time), and the server's would close
        // his SSH terminal for good.
        if (HasWindow(manager, task)) return Result.Failure("A terminal window is open on this session: type /remote-control there.");
        var shortId = ShortOf(sessionId);
        Task<Result<string>> work;
        if (session.Host.HasValue)
            // Asked on the UI thread, as HostedActSender's Ask wants; the server does the waiting.
            work = seams.HostedRemoteControl(task.Id, session);
        else
        {
            // The same checks as the mode switch's (ModeAgent): a background session with a process, no question on its
            // screen for a key to answer, and no terminal window of Petre's on it, where he can type /remote-control himself.
            if (Latest.GetValueOrDefault() is not { } list) return Result.Failure($"Remote Control cannot be turned on from here: {ModeNoList}.");
            if (list.TryFirst(agent => agent.SessionId == sessionId) is not { HasValue: true } listed || !listed.Value.Background
                || !listed.Value.HasProcess)
                return Result.Failure("Remote Control cannot be turned on from here: the session is not running in the background now. "
                    + "Comment on the task to wake it, or type /remote-control in its terminal.");
            if (listed.Value.WaitsOnPrompt) return Result.Failure($"Remote Control cannot be turned on from here: {ModeQuestionWaits}.");
            var agentShort = ShortIdOf(listed.Value);
            var began = tasks.Now;
            var folder = listed.Value.Folder.Length > 0 ? listed.Value.Folder : null;
            work = Task.Run(async () =>
            {
                // On already: its link, and not a key typed (a second /remote-control would open the disconnect dialog).
                if (seams.BridgeLink(agentShort).TryGetValue(out var already)) return Result.Success(already);
                // The attach is ended whatever happens, so the session is never left with a hidden client on it.
                var attached = seams.Attach(agentShort, folder);
                if (attached.IsFailure) return Result.Failure<string>($"the session could not be attached to ({attached.Error})");
                using var terminal = attached.Value;
                // A dialog the hooks hear open from now on stops the typing (SessionRemoteControl.TurnOn), as ModeSwitch's
                // presses stop; TaskService keeps the mark in an immutable map, so the pool may read it.
                return await SessionRemoteControl.TurnOn(terminal, delay => Task.Delay(delay), () => tasks.DialogOpenedSince(sessionId, began));
            });
        }
        remoteControlSwitches = remoteControlSwitches.Add(sessionId);
        trace?.Invoke($"claude actions: Remote Control on for task {task.Id}, session {sessionId}");
        Observable.FromAsync(() => work)
            .ObserveOn(scheduler)
            .Subscribe(
                on => RemoteControlTurnedOn(task.Id, sessionId, shortId, on),
                error => RemoteControlTurnedOn(task.Id, sessionId, shortId, Result.Failure<string>(error.Message)));
        return Result.Success();
    }

    // How it went, in the task's thread: the link to open on the phone, or why not.
    void RemoteControlTurnedOn(Guid taskId, string sessionId, string shortId, Result<string> on)
    {
        remoteControlSwitches = remoteControlSwitches.Remove(sessionId);
        trace?.Invoke($"claude actions: Remote Control in session {sessionId}: {(on.IsSuccess ? on.Value : on.Error)}");
        Note(taskId, on.Match(
            link => $"Remote Control is on for session {shortId}. Carry on from the Code tab of the Claude app on your phone, "
                    + $"or open [the session on claude.ai]({link}).",
            error => $"Could not turn on Remote Control for session {shortId}: {error}."));
    }

    /// <summary>
    /// `task remote-control &lt;id&gt; [session]` (Deskbar task c1c2d155), Phone's twin on the pipe: <see cref="RemoteControlOn"/>
    /// on the session named, or with none the task's live session that joined last.
    /// </summary>
    public Result RemoteControlOf(TaskItem task, Maybe<string> sessionId) =>
        sessionId.Match(
            id => RemoteControlOn(task, task.Sessions.TryFirst(s => s.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))
                .Map(s => s.Id).GetValueOrDefault(id)),
            () => task.Sessions.Where(s => s.IsLive).OrderByDescending(s => s.Joined).TryFirst()
                .ToResult("No session of this task is running now.")
                .Bind(session => RemoteControlOn(task, session.Id)));

    // The task's live sessions that are listed, running in the background (the only kind `claude stop` reaches) and
    // working by ClaudeActivity's rule, the same one the line's halo uses, so the button shows while the halo spins, except
    // for StopHold after the button stopped it (stoppedAt).
    IEnumerable<(TaskSession Session, ClaudeAgent Agent)> Stoppable(TaskItem task, IReadOnlyCollection<ClaudeAgent> list) =>
        task.Sessions.Where(s => s.IsLive && activity.Working.Contains(s.Id) && !JustStopped(s.Id))
            .SelectMany(s => list.Where(agent => agent.SessionId == s.Id && agent.Background).Take(1).Select(agent => (Session: s, Agent: agent)));

    bool IsWorkingOn(TaskItem task, ClaudeAgent agent) =>
        task.Sessions.Any(s => s.IsLive && s.Id == agent.SessionId) && activity.Working.Contains(agent.SessionId);

    bool JustStopped(string sessionId) =>
        stoppedAt.TryGetValue(sessionId, out var at) && scheduler.Now - at < StopHold;

    // One session's stop and bare resume (ClaudeSessions.StopTurn), its answer back on the UI thread and said in the thread.
    void StopTurnOf(Guid taskId, TaskSession session, ClaudeAgent agent)
    {
        // Held from the click (see stoppedAt), old entries dropped as they go by so the map stays small.
        var now = scheduler.Now;
        stoppedAt = stoppedAt.Where(pair => now - pair.Value < StopHold).ToImmutableDictionary().SetItem(session.Id, now);
        var shortId = agent.ShortId.GetValueOrDefault(agent.SessionId[..Math.Min(8, agent.SessionId.Length)]);
        trace?.Invoke($"claude actions: the Stop button on task {taskId}, session {agent.SessionId}");
        Observable.FromAsync(() => seams.StopTurn(taskId, session, shortId))
            .ObserveOn(scheduler)
            .Subscribe(
                stopped => Note(taskId, stopped.IsSuccess
                    ? "Stopped Claude's turn. The session is idle and waits for your next comment."
                    : stopped.Error),
                error => Note(taskId, $"Claude's turn could not be stopped: {error.Message}"));
    }

    // --- the session line's Compact and Clear (task 3cd6deba) ------------------------------------------------------
    //
    // THE OWNER: "add the clear and compact buttons to the sessions, including the manager". Claude Code's /compact and
    // /clear, offered on each session line of a task's thread (and on the manager's page, ManagerActions), because a
    // background session has no prompt to type them into, and a session typed into by hand bypasses Deskbar.
    //
    //   Compact  the session's conversation summarised, the session kept (same id), as /compact does. A running idle
    //            background session is stopped, compacted and resumed idle; an ended one is compacted and stays ended,
    //            so the next comment or click resumes it small (ClaudeSessions.CompactSession has the steps).
    //   Clear    a fresh conversation on the task, as /clear does, but briefed: /clear in a terminal leaves a session that
    //            no longer knows its task, while the task here carries its own state (the description, the thread, the
    //            status line), so Clear stops the session if it runs in the background and starts a NEW background session
    //            on the task in the same folder, with the task as its first message (Start, the "Start Claude on this"
    //            road). The old session stays in the thread's list as ended and can still be opened (its line's Open),
    //            so nothing is lost and no confirmation is asked.
    //
    // Both refuse, with the reason on the task's line, a session Claude is in a turn in (Stop first: neither kills a turn
    // in flight) and one in a VS Code or terminal window (Deskbar does not know its process: /compact or /clear there).
    // "In a turn" is ClaudeAgent.TurnOver's rule overruled by the Stop hook (task c33113c5, ClaudeActivity's header), the
    // halo's and the Stop button's (review of this change): a session busy
    // only on a background job of its own, such as a pull request watch, has its turn over and shows no Stop, so it is
    // NOT refused; that job ends with the stop. ClaudeSessions checks again on a fresh list, since the poll can be fifteen
    // seconds old. The outcome lands in the task's thread, like the Stop button's.
    //
    // CLEAR IS PER TASK, ON ITS LATEST SESSION (review of this change). The button is drawn on the task's newest session
    // line only (TasksWindow.SessionLine), and the click stops EVERY listed session of the task before the fresh one
    // starts (ClaudeSessions.StopTaskSessions); a stop that fails starts nothing. A second Clear within ClearHold of the
    // first is refused, so a double click cannot start two fresh sessions before the first has joined.

    /// <summary>How long after a Clear another Clear on the same task is refused (see above).</summary>
    public static readonly TimeSpan ClearHold = TimeSpan.FromMinutes(2);

    // When each task was last cleared (ClearHold), on the UI thread.
    ImmutableDictionary<Guid, DateTimeOffset> clearedAt = ImmutableDictionary<Guid, DateTimeOffset>.Empty;

    /// <summary>
    /// The session line's Compact (see above): refused with the reason, or started; ClaudeSessions says in the thread that
    /// it started, and how it went lands there once `claude` has answered, twenty seconds to a few minutes on.
    /// </summary>
    public Result CompactSession(TaskItem task, string sessionId) =>
        Reachable(task, sessionId, "/compact").Bind(found =>
        {
            var shortId = ShortOf(sessionId);
            trace?.Invoke($"claude actions: the Compact button on task {task.Id}, session {sessionId}");
            Observable.FromAsync(() => seams.Compact(task.Id, found.Session))
                .ObserveOn(scheduler)
                .Subscribe(
                    compacted => Note(task.Id, compacted.Match(
                        done => done.Sizes.Match(
                            s => $"Compacted session {shortId}: its conversation went from {Thousands(s.Before)} to {Thousands(s.After)} tokens"
                                 + (done.Resumed ? ", and it is idle again." : "."),
                            () => $"Session {shortId} had nothing to compact."),
                        error => error)),
                    error => Note(task.Id, $"The conversation could not be compacted: {error.Message}"));
            return Result.Success();
        });

    /// <summary>
    /// The session line's Clear (see above): every listed session of the task stopped, then a new background session
    /// started on the task in this session's folder. Refused with the reason; the start's own failures are told as a
    /// "Start Claude on this" click's are. <paramref name="askPastReserve"/> is the session line's own button (task
    /// 7b445bda, Core's ReserveAsk): inside the usage reserve it asks Petre first, after every refusal below has had its
    /// say and before anything is stopped, so a Clear that would be refused anyway asks nothing, and No leaves the old
    /// session as it was. The pipe's `task clear-session` leaves it false: no one is at the desktop to ask.
    /// <paramref name="failed"/> marks a clear nobody clicked (task c4e6d782: a session whose conversation no longer fits,
    /// ClaudeSessions.TurnErrors.cs): its fresh session starts under the cap like any start Deskbar chose, and a failure
    /// that comes after this returns (the stop, or the start) is handed to it as well as told in the thread.
    /// </summary>
    public Result ClearSession(TaskItem task, string sessionId, bool askPastReserve = false, Action<string>? failed = null)
    {
        if (!manager.State.ClaudeTasksInEffect) return Result.Failure(FeatureOff);
        if (!Current(task.Id).GetValueOrDefault(task).IsOpen) return Result.Failure(RemoteControl.ClosedTaskRefusal);
        var now = scheduler.Now;
        if (clearedAt.TryGetValue(task.Id, out var at) && now - at < ClearHold)
            return Result.Failure("This task was cleared a moment ago; its fresh session is starting.");
        return Reachable(task, sessionId, "/clear", needsTranscript: false)
            .Ensure(found => System.IO.Directory.Exists(found.Session.Folder),
                "The session's folder is gone, so a fresh session cannot start there. Use Start Claude on this to pick a folder.")
            .Ensure(_ => !askPastReserve || seams.GoPastReserve(task, OwnWork.Start), TasksBoard.NotPastReserve)
            .Bind(found =>
            {
                var shortId = ShortOf(sessionId);
                clearedAt = clearedAt.Where(pair => now - pair.Value < ClearHold).ToImmutableDictionary().SetItem(task.Id, now);
                trace?.Invoke($"claude actions: the Clear button on task {task.Id}, session {sessionId}");
                Observable.FromAsync(() => seams.StopTaskSessions(task.Id))
                    .ObserveOn(scheduler)
                    .Subscribe(
                        stopped =>
                        {
                            if (stopped.IsFailure)
                            {
                                // Nothing started, so the hold goes and another Clear may try once the reason is dealt with.
                                clearedAt = clearedAt.Remove(task.Id);
                                Note(task.Id, $"Not cleared: {stopped.Error}");
                                failed?.Invoke(stopped.Error);
                                return;
                            }
                            Note(task.Id, $"Cleared: session {shortId} stays in the list, ended, and a fresh session starts on the task in {found.Session.Folder}.");
                            Current(task.Id).Tap(t => Start(t, found.Session.Folder, quiet: failed is not null, failed: failed, background: true, clicked: failed is null)
                                .TapError(e =>
                                {
                                    Note(task.Id, $"No fresh session started: {e}");
                                    failed?.Invoke(e);
                                }));
                        },
                        error =>
                        {
                            clearedAt = clearedAt.Remove(task.Id);
                            Note(task.Id, $"Not cleared: {error.Message}");
                            failed?.Invoke(error.Message);
                        });
                return Result.Success();
            });
    }

    // The session a Compact or Clear acts on, with its listed row when it runs in the background, or why it cannot be
    // reached: no list to tell by, a turn in flight, a VS Code or terminal window, a session with no transcript left.
    Result<(TaskSession Session, Maybe<ClaudeAgent> Agent)> Reachable(TaskItem task, string sessionId, string command, bool needsTranscript = true)
    {
        if (task.Sessions.TryFirst(s => s.Id == sessionId) is not { HasValue: true } found)
            return Result.Failure<(TaskSession, Maybe<ClaudeAgent>)>($"The task has no session {sessionId}");
        if (Latest.GetValueOrDefault() is not { } list)
            return Result.Failure<(TaskSession, Maybe<ClaudeAgent>)>("Deskbar cannot read Claude Code's list of sessions right now, so it cannot tell whether the session is working.");
        var agent = list.TryFirst(a => a.SessionId == sessionId);
        // A row listed in a turn whose Stop hook came after its last prompt is not refused (task c33113c5): the page shows
        // it idle with no Stop button, so "press Stop first" would leave nothing to press (ClaudeActivity's header).
        var inTurn = agent.HasValue && !agent.Value.TurnOver
            && !ClaudeRunning.TurnEndedByHook(sessionId, tasks.TurnsStarted, tasks.TurnsEnded);
        if (agent.HasValue && (inTurn || activity.Working.Contains(sessionId)))
            return Result.Failure<(TaskSession, Maybe<ClaudeAgent>)>("Claude is working in this session: press Stop first, or wait for its turn to end.");
        if (agent.HasValue && !agent.Value.Background)
            return Result.Failure<(TaskSession, Maybe<ClaudeAgent>)>($"This session runs in a VS Code or terminal window: type {command} there.");
        if (needsTranscript && !agent.HasValue && !seams.TranscriptExists(found.Value))
            return Result.Failure<(TaskSession, Maybe<ClaudeAgent>)>("This session's conversation has expired: there is nothing left to compact.");
        return (found.Value, agent);
    }

    static string ShortOf(string sessionId) => sessionId[..Math.Min(8, sessionId.Length)];

    // A background session's short id is the first eight characters of its id when the list does not give it (measured).
    static string ShortIdOf(ClaudeAgent agent) => agent.ShortId.GetValueOrDefault(ShortOf(agent.SessionId));

    static string Thousands(long tokens) => $"{Math.Round(tokens / 1000.0):0}K";

    /// <summary>The refusal of a start nobody pressed, on a task whose thread waits for Start's claim (see Start).</summary>
    public const string UnclaimedRefusal =
        "This task waits for Start: pressing Start in Deskbar claims its GitHub thread first, so nothing else starts it.";

    /// <summary>
    /// <paramref name="started"/> as it is, with an <see cref="UnclaimedRefusal"/> also written on the task: for the pipe's
    /// starts (`task start`, `task start --anyway`, a session's `task subtask`), whose reply reaches only the agent that
    /// asked, so without it the person never learns why nothing started (review of Task 5, finding 2). Not for the paths
    /// that already show a refusal where the person looks (the line menu, ClearSession, the recurring runner, CommentWaker),
    /// so a refusal is never written twice.
    /// </summary>
    public Result SaidOnTask(Guid taskId, Result started) => started.TapError(error => SayUnclaimed(taskId, error));

    /// <inheritdoc cref="SaidOnTask(Guid, Result)"/>
    public Result<T> SaidOnTask<T>(Guid taskId, Result<T> started) => started.TapError(error => SayUnclaimed(taskId, error));

    void SayUnclaimed(Guid taskId, string error)
    {
        if (error == UnclaimedRefusal) Note(taskId, $"Not started. {UnclaimedRefusal}");
    }

    // Click-made tasks whose claim is out (ClaimThenStart), touched on the UI thread only: a second press while the gh calls
    // run joins the first instead of claiming twice, and the first one's start is the one that goes.
    readonly HashSet<Guid> claiming = [];

    /// <summary>
    /// Whether Start's claim for the task is still out (re-review R2 of the task issue button): the line menu leaves Start
    /// anyway out meanwhile, and StartAnyway refuses with <see cref="ClaimStillOutRefusal"/>.
    /// </summary>
    public bool ClaimingNow(Guid taskId) => claiming.Contains(taskId);

    /// <summary>Why Start anyway is refused while Start's claim on the task's thread is still out.</summary>
    public const string ClaimStillOutRefusal = "Start's claim on this task's GitHub thread is still out: wait for its line, then press Start or Start anyway again.";

    // Start's claim for an Unclaimed task (see Start): ClaudeInbox.ClaimForStart on the thread the task holds as Picked, then
    // on Won the mark cleared (TaskService.Claimed) and `start` run, which is Start again with the same arguments, now
    // past the claim. Lost, Pending and Failed start nothing and leave the mark, so pressing Start again tries again; each
    // writes a Deskbar line on the task. A task with no Picked thread has nothing to claim: its mark is cleared and it starts.
    Result ClaimThenStart(TaskItem task, Func<Result> start)
    {
        var thread = task.Issues.Where(i => i.Side == IssueSide.Picked).Select(i => i.Link).TryFirst();
        if (thread.HasNoValue) return tasks.Claimed(task.Id).Bind(start);
        if (!claiming.Add(task.Id)) return Result.Success();
        trace?.Invoke($"claude actions: task {task.Id} claims {thread.Value.Key} before its start");
        // Said at once (review of Task 5, finding 6): the gh calls take seconds, and without a line the press looked like
        // nothing. A second press while the claim is out returns above and writes nothing more.
        Note(task.Id, $"Claiming {thread.Value.Label} before the start.");
        Observable.FromAsync(() => seams.ClaimForStart(task.Id, thread.Value))
            .ObserveOn(scheduler)
            .Subscribe(
                outcome =>
                {
                    claiming.Remove(task.Id);
                    AfterClaim(task.Id, thread.Value, outcome, start)
                        .TapError(e => trace?.Invoke($"claude actions: task {task.Id} after its claim: {e}"));
                },
                error =>
                {
                    claiming.Remove(task.Id);
                    Note(task.Id, $"Not started: the claim on {thread.Value.Label} failed: {error.Message}");
                });
        return Result.Success();
    }

    // What a claim's outcome does to the task (task issue spec, "The button" step 4). The copy is the plan's (Task 5 brief).
    // A start refused after a won claim (the task closed meanwhile, the feature turned off) is said on the task too: the
    // press that led here has long returned, so nobody else would see it.
    Result AfterClaim(Guid id, IssueLink thread, ClaimOutcome outcome, Func<Result> start) =>
        outcome switch
        {
            ClaimOutcome.Won => tasks.Claimed(id).Bind(start).TapError(e => Note(id, $"Not started: {e}")),
            ClaimOutcome.Lost lost => tasks.Note(id, $"Not started: {lost.Winner}'s Claude took this thread first."),
            ClaimOutcome.Pending => tasks.Note(id, "Claim posted; press Start again in a minute once GitHub shows it."),
            ClaimOutcome.Failed failed => tasks.Note(id, $"Not started: the claim on {thread.Label} failed: {failed.Why}"),
            _ => Result.Failure($"an unknown claim outcome {outcome}"),
        };

    void Note(Guid taskId, string markdown) =>
        tasks.Note(taskId, markdown).TapError(e => trace?.Invoke($"claude sessions: no comment on {taskId}: {e}"));

    /// <summary>Whether a session of the task is running (listed; the hooks' word while there is no list).</summary>
    // Whether a process runs one of the task's sessions (ClaudeAgents.Runs over the latest list), for Start's question;
    // with no list, the hooks' word, as HasRunningSession has it.
    bool RunsNow(TaskItem task) =>
        Latest.Match(list => task.Sessions.Any(s => ClaudeAgents.Runs(list, s.Id)), () => task.HasLiveSession);

    // A session on a server is never in this PC's list, so the board's word counts for it. One that was ended, replaced or
    // moved on holds nothing, even while Claude Code goes on listing its row (Deskbar task 91dbb922).
    public bool HasRunningSession(TaskItem task) =>
        task.Sessions.Where(RecurringRuns.StillTheTasks).Any(s => s.Hosted
            ? s.IsLive
            : Latest.Match(list => list.Any(a => a.SessionId == s.Id), () => s.IsLive));

    /// <summary>What a recurring task's last run is doing (RecurringRuns.PresenceOf), for its next run's start.</summary>
    /// <param name="lastSign">ClaudeSessions.LastSignOf; asked only when a session is there.</param>
    public RunPresence RunPresenceOf(TaskItem task, Func<TaskItem, Maybe<DateTimeOffset>> lastSign, bool windowOpen) =>
        HasRunningSession(task) is var held && !held
            ? RunPresence.None
            // Nothing says yet what the sessions do (no `claude agents` list since the start, or the server's first rows
            // still on their way): left alone, since "not known to work" must never end a run in the middle of its work.
            : !KnowsActivity || task.Sessions.Any(s => s is { Hosted: true, IsLive: true } && seams.HostedUnheard(s)) ? RunPresence.Working
            : RecurringRuns.PresenceOf(task, held, WorkingCount(task) > 0, BackgroundWaitOf(task) is not null, windowOpen, lastSign(task), scheduler.Now);

    /// <summary>
    /// "Start Claude on this" from a line's menu, the line's Start Claude button and the play button on a task's thread
    /// and page (see the header): asks first on a task with a running session, then starts in the one folder, or opens
    /// the folder pick window, modal, and starts in what it answers (task 00a32cb6). A refusal is told (a message box
    /// in the app).
    /// </summary>
    // IN THE BACKGROUND, NO TERMINAL (task 4bbdcaf7; Petre, with a screenshot of the terminal a play press had opened
    // beside the task's own window: "starting a task by pressing the play shouldn't open the terminal, just start it").
    // Until then this start attached a terminal to the new session once Claude had started it, although every one of its
    // buttons already said "a background session" in its tooltip; only the add boxes' start (OfferInBackground, task
    // 7b17a573) ran without one. Now no clicked start attaches a terminal, and unlike an add box's start it opens no task
    // window either: the task is already in front of Petre, on the line or the page he pressed. For the few seconds until
    // `claude --bg` answers and the list shows the session, the start button is gone from the panel's line and thread
    // (TaskRowView.Starting) and the task's own window says Claude is starting; then the line shows the session working.
    // A failure is told as before (StartFailed). Open Claude on the task is the way to its terminal.
    public void Offer(Guid id) => Offer(id, fromAddBox: false);

    /// <summary>
    /// <see cref="Offer"/> for the add boxes' Enter (Ctrl+Enter until task 64c9eb8f) and play button (task 7b17a573; Petre: "only start a task and
    /// don't open a terminal. confirm it has started as a mild notification, don't even take me away from my current
    /// thread"). Everything is Offer's (the refusals, the folder pick list when there are several, the session in the
    /// background with no terminal attached), and it opens nothing (Deskbar task bb7c200c): the bar's "running · pending"
    /// chip lists the task, lit as the last add-box start (<see cref="LastAddStart"/>). A failed start is still told the
    /// loud way, as Offer's is, since it needs Petre: nothing runs and nothing else would say so.
    /// </summary>
    public void OfferInBackground(Guid id) => Offer(id, fromAddBox: true);

    /// <summary>
    /// <see cref="OfferInBackground"/>, and once the start has gone off, the task's own window opened and brought to
    /// the front (Deskbar task 567c28f9; Petre: "two more buttons for adding a note and adding a task AND opening its
    /// window"): the add rows' open-in-window button. What every add-box start did from task 2d3ccb8d until task bb7c200c,
    /// now only when that button asks for it. The window opens as soon as the start has gone off, not once Claude has
    /// answered. A held start (the reserve's No) shows the task in the panel as OfferInBackground does; a refused start,
    /// or one that offered the Git/gh setup instead, opens nothing.
    /// </summary>
    /// <param name="id">The task.</param>
    /// <param name="opened">Run just before the window opens, so the bar's add row keeps the keyboard off a window that
    /// is about to take it; not run when no window opens.</param>
    public void OfferInBackgroundAndOpen(Guid id, Action? opened = null) => Offer(id, fromAddBox: true, openWindow: true, opened);

    /// <summary>
    /// The task the last add-box start was for (<see cref="OfferInBackground"/>, once its folder was chosen and the usage
    /// reserve let it go): the bar's "running · pending" chip lights it in its list (FloatingBar.RunChip.cs, task bb7c200c).
    /// </summary>
    public Maybe<Guid> LastAddStart { get; private set; }

    // `fromAddBox` is the add box's start (OfferInBackground): it is remembered for the chip (LastAddStart), and when the
    // usage reserve's No keeps the task unstarted it is shown in the panel (ShowHeldTask). Both kinds of start run in the
    // background. `openWindow` (OfferInBackgroundAndOpen) opens the task's window once the start has gone off, running
    // `opened` just before.
    void Offer(Guid id, bool fromAddBox, bool openWindow = false, Action? opened = null)
    {
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == id) is not { } task) return;
        if (!manager.State.ClaudeTasksInEffect)
        {
            seams.Tell(FeatureOff);
            return;
        }
        // Final review, item 12: refused up front, before any question or pick list (see Start).
        if (!task.IsOpen)
        {
            seams.Tell(RemoteControl.ClosedTaskRefusal);
            return;
        }
        // THE FOLDER FIRST, THE QUESTIONS AFTER IT (Deskbar task 27fd078f; Petre, of the usage reserve's box on a task
        // whose workspace has no folder of its own: "yes doesn't start it"). The two questions below used to come before
        // the folder pick, so on a workspace with several folders, or none, the pick list was opened at the pointer the
        // moment a modal box had closed. In the trace each of his three Yes answers was followed by nothing at all: no
        // pick, no start, no failure. A menu opened from a click, with no box between, is how the pick list has always
        // worked. A box opened from a pick list's item is fine too, as "Choose a folder…" opens Windows' folder picker
        // the same way (a menu item's Click runs once its menu has closed). So the pick comes first and the boxes follow it.
        // With one folder nothing changes, since the pick answers at once and the boxes open straight from the click as
        // before. The pick list's own trace lines (PickList) say whether it opened and how it closed, should this return.
        //
        // The user's own click: not held by the cap (C3 of the limit-resume fix).
        PickFolder(task, (folder, picked) =>
        {
            // The task as the board has it now: the pick list can stay open a while, and a session may have joined meanwhile.
            var now = Current(task.Id).GetValueOrDefault(task);
            // Inside the usage reserve his start asks first (task 7b445bda, ReserveAsk); No starts nothing. Before the
            // second session's question (review): that one reads whether a session runs now, which the reserve box, left
            // open, can outlast.
            // From an add box (background) the task was added before this is asked, so No keeps it as a plain note
            // (Deskbar task b120db86; Petre: "no should still create a task, but not start it"). An add box's start does
            // not select or scroll to the note it adds (task 7b17a573), so on No nothing showed where it went and it read
            // as dropped: the tasks panel shows it (ShowHeldTask), with no session on it. It was the task's own window
            // until task bb7c200c; a start that goes opens nothing now, and a No is an answer to a box Petre is looking
            // at, so the panel coming forward is expected, where a window of its own was one more thing to close.
            //
            // NO QUEUES IT (Deskbar task 6ea4e6fb; Petre: "when i add new tasks and deskbar tells me not to start them
            // because of the limit and i say no, they should be added to the tasks that will be picked up automatically
            // and should show under the limited tasks which will start as soon as limits lift"). Since task b120db86 an add
            // box's No left a plain task that nothing would ever start, so every task added past the line had to be found
            // and started again by hand once the window reset. Now No hands it to the capped start "Start when there's
            // room" uses (OfferWhenRoom, the same folder): inside the reserve the pace is 0, so it joins the start queue
            // under "Waits to start: usage reserve until the HH:mm reset", which the Inbox files under Usage limit and the
            // Claude card counts with the ceiling mark (InboxMarks.WaitsForLimit), and ReleaseStarts starts it once the
            // usage lets work go. Yes still goes now, as his wake past the reserve. "Start Claude on this" from a menu keeps
            // its No: there the task already sits on the board, and starting nothing is what that box promised.
            if (!seams.GoPastReserve(now, fromAddBox ? OwnWork.AddAndStart : OwnWork.Start))
            {
                if (!fromAddBox) return;
                trace?.Invoke($"claude actions: task {task.Id} added past the reserve, the user said no, so it waits for the usage in {folder}");
                Told(Start(now, folder, quiet: true, failed: error => QueuedStartFailed(task.Id, folder, error), trust: picked, claim: true));
                // The panel still comes forward on it (task b120db86): an answer to a box he is looking at, and the task's
                // line there now shows its "Waits to start" reason.
                seams.ShowHeldTask(task.Id);
                return;
            }
            // Asked only when a process runs one of its sessions (task 6ce93d20, review of the branch). A row Claude Code
            // goes on listing after its process ended runs nothing, so "a Claude session running" would be untrue, and
            // Start is offered at all only when no session of the task can be opened (CanOpen), the case that row is.
            // HasRunningSession, which counts such rows, stays as it is for the recurring runner.
            if (RunsNow(now) && !seams.Confirm(AnotherSessionQuestion)) return;
            // NOTHING OPENS (Deskbar task bb7c200c; Petre: "starting a new task shouldn't open a new window immediately.
            // let it start in the bg and show me a separate chip for all tasks that are running AND are pending so i can
            // interact with the newly added task"). From task 2d3ccb8d to here an add box's start opened the task's own
            // window at this point, on top of the desktop in front, because once Claude joined the task left the bar and
            // the window was the only place it showed; Settings could swap it for the tasks panel (task bf20f870). Both
            // are gone. The bar's "running · pending" chip (FloatingBar.RunChip.cs, ClaudeRuns) counts it from this
            // moment (ClaudeSessions.Starting), whoever it is assigned to, and its list lights the task remembered here.
            if (fromAddBox) LastAddStart = task.Id;
            // Always in the background (task 4bbdcaf7, see Offer): no clicked start attaches a terminal any more.
            // UNLESS PETRE ASKED FOR THE WINDOW (Deskbar task 567c28f9, OfferInBackgroundAndOpen): the add row's "open its
            // window" button. The window opens once the start has gone off (Start's `launched`): after the folder pick,
            // so a pick list is never covered by it, after the reserve and the second-session questions, and never for
            // a start that did not go (a refusal, or the Git/gh setup offered first). Not after Claude answers: that
            // takes seconds, by which time Petre may be elsewhere, so the window opens at once and shows the start as
            // the task's page does, as every add-box start's window did from task 2d3ccb8d until task bb7c200c. A start
            // that then fails is told as any start's failure is, with the window there to look at.
            // `opened` is told first, so the add row knows the keyboard is the window's before its activation runs.
            Told(Start(task, folder, background: true, clicked: true, trust: picked, claim: true, launched: openWindow
                ? () =>
                {
                    opened?.Invoke();
                    seams.OpenTaskWindow(task.Id);
                }
                : null));
        });
    }

    /// <summary>
    /// "Start when there's room" on a note's menu (Deskbar task a535cefa): the same folder pick as <see cref="Offer"/>,
    /// then a start that waits its turn instead of going at once.
    /// </summary>
    //
    // WHY (Deskbar task a535cefa; Petre: "there are tasks that haven't started but everything was favorable for them").
    // A note never starts on its own: Deskbar only starts what someone asked it to, and a note is only asked for once
    // Petre clicks Start. He picked B of three: a per-note choice to start it once there is room, rather than every note
    // starting by itself (115 notes were open, among them reminders and phases that must run in order) or the flags
    // deciding it (a flag says what matters to him, not that the note is ready for Claude).
    //
    // HOW. No new flag, no new sweep: this is the capped start every start nobody clicked for already takes
    // (ClaudeSessions.Start with capped, as `task start <id>` through the pipe is, which is this item's twin). With a free
    // slot it launches now. Without one it joins the start queue under a "Waits to start: <why>" status line, which says
    // what holds it (the usage pace, the reserve, a busy machine, the cap), survives a restart (RequeueStart) and goes in
    // StartOrder once a slot frees (ReleaseStarts, every poll). Start anyway and Hold on the line's menu then apply to it
    // as to any waiting start.
    //
    // What differs from Offer, each on purpose:
    //   * no usage reserve question (ReserveAsk): Offer asks because a click means "now" and the reserve makes that
    //     costly; here waiting for room is the point, and the reserve holds the queue by itself (the pace is 0 inside it);
    //   * no "another session is running" question: the item is only offered on a note, a task no session has joined;
    //   * quiet: when it goes, it opens no window and no terminal, since Petre is busy with something else by then;
    //   * but a FAILURE is told the loud way, as Offer's is (StartFailed: the message box, the trust terminal for an
    //     untrusted folder, the install offer without Claude Code). A quiet start's failure is only a comment in the
    //     thread, and the "Waits to start" line is gone by then, so the note would look as if nothing had been asked
    //     (review of the branch). He asked for this start, so a start that cannot go needs him, whenever it fails.
    // A folder he picked from the list is trusted before the start, as Offer's is (task f77ad68c): it is his own pick.
    public void OfferWhenRoom(Guid id)
    {
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == id) is not { } task) return;
        if (!manager.State.ClaudeTasksInEffect)
        {
            seams.Tell(FeatureOff);
            return;
        }
        if (!task.IsOpen)
        {
            seams.Tell(RemoteControl.ClosedTaskRefusal);
            return;
        }
        PickFolder(task, (folder, picked) =>
        {
            trace?.Invoke($"claude actions: task {task.Id} starts in {folder} when there is room");
            Told(Start(Current(task.Id).GetValueOrDefault(task), folder, quiet: true, failed: error => QueuedStartFailed(task.Id, folder, error),
                trust: picked, claim: true));
        });
    }

    /// <summary>
    /// The folder half of <see cref="Offer"/>: the task's one folder goes to <paramref name="chosen"/> at once; several, or
    /// none, open the folder pick window (<see cref="FolderPickWindow"/>, through the AskFolder seam), modal, and
    /// <paramref name="chosen"/> gets the pick before this returns. A pick window closed without a pick calls nothing.
    /// </summary>
    // Split out of Offer for recurring tasks (task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md,
    // "A run starts"): a repeat set from the menu records its folder with "the same folder pick Start Claude shows", so the
    // two cannot drift apart. A task titled with a skill keeps only the folders that have it (SkillFolders, task 3a872301),
    // for the repeat's pick as much as for Start Claude's.
    //
    // Returned the pick list's ContextMenu until task 00a32cb6, for the callers to hold the bar's fade and hand the
    // keyboard back on its Closed. The pick is a modal window now and has answered by the time this returns, as the one
    // folder case always had, so there is nothing to hand back and the callers take the one path they had for that case.
    public void PickFolder(TaskItem task, Action<string> chosen) => PickFolder(task, (folder, _) => chosen(folder));

    // The same, also telling whether the user PICKED the folder (true: a folder of the pick window, "Always start here",
    // or Windows' folder picker behind "Choose a folder…") or whether it was the task's one folder, handed over unseen
    // (false). Offer trusts only a picked folder before its start (task f77ad68c, see the header): a guess nobody looked
    // at, such as a freshly cloned repo open in VS Code, still meets Claude Code's own trust prompt, whose point is to
    // gate that repo's hooks and MCP servers.
    void PickFolder(TaskItem task, Action<string, bool> chosen)
    {
        var folders = SkillFolders(task, Folders(task));
        if (folders is [var only])
        {
            chosen(only, false);
            return;
        }
        PickList(task, folders, folder => chosen(folder, true));
    }

    // THE PICK WINDOW (Deskbar task 00a32cb6; FolderPickWindow's header has the design). What its controls do is decided
    // here, on the workspace a choice is remembered on (FolderHome: the task's own, or the one in front for a free task):
    //   * a tick taken off is "Don't offer this" (HideWorkspaceFolder), a tick put back on a hidden folder offers it
    //     again (WorkspaceManager.ShowWorkspaceFolder), both at once, while the window stays open;
    //   * "Always start here" stores the folder as the workspace's (KeepWorkspaceFolder), and the window then answers
    //     with it, so the start goes there as the right-click's item did;
    //   * "Choose a folder…" is Windows' folder picker, as it always was.
    // With no workspace to remember a choice on, the window is a plain pick: no boxes, no "Always start here".
    void PickList(TaskItem task, IReadOnlyList<string> folders, Action<string> chosen)
    {
        var home = FolderHome(task);
        var own = home.HasValue ? seams.WorkspaceFolder(Maybe.From(home.Value)) : Maybe<string>.None;
        // Hidden folders through the same skill filter as the offered ones (review): a task titled with a skill is not
        // offered a folder without it, hidden or not.
        var hidden = home.HasValue ? SkillFolders(task, seams.HiddenFolders(Maybe.From(home.Value)).ToList()).ToList() : [];
        // Traced (Deskbar task 27fd078f): a start that ends in the pick left no line at all before, so a pick that never
        // showed and one closed without a pick could not be told apart. A pick traces itself (chosen ends in Offer's
        // start, whose start writes its own lines).
        trace?.Invoke($"claude actions: folder pick for task {task.Id}, {folders.Count} folder(s), {hidden.Count} hidden");
        var picked = seams.AskFolder(new FolderPick(
            task.Title,
            folders,
            hidden,
            own,
            CanForget: home.HasValue,
            Forget: folder => home.HasValue ? HideWorkspaceFolder(home.Value, folder) : Result.Success(),
            Offer: folder => home.HasValue ? manager.ShowWorkspaceFolder(home.Value, folder) : Result.Success(),
            // Offered again too (review): a folder he made the workspace's own must not stay hidden, or a later Clear
            // folder would drop it from the list without a word.
            AlwaysHere: folder => home.HasValue
                ? manager.ShowWorkspaceFolder(home.Value, folder).Bind(() => KeepWorkspaceFolder(home.Value, folder))
                : Result.Success(),
            Browse: seams.PickFolder));
        trace?.Invoke($"claude actions: folder pick for task {task.Id} closed, {(picked.HasValue ? "picked " + picked.Value : "nothing picked")}");
        picked.Tap(chosen);
    }

    /// <summary>The choices on a folder of the Folders submenu (Deskbar task fe32c1a1), and the pick window's button.</summary>
    public const string AlwaysStartHereItem = FolderPickWindow.AlwaysHereText;

    /// <inheritdoc cref="AlwaysStartHereItem"/>
    public const string DontOfferItem = "Don't offer this";

    static bool SameFolder(string a, string b) =>
        string.Equals(ClaudeStart.FolderKey(a), ClaudeStart.FolderKey(b), StringComparison.OrdinalIgnoreCase);

    void Told(Result result) => result.TapError(seams.Tell);

    /// <summary>
    /// Starts a background session on the task in the folder (ClaudeSessions.Start), and opens a terminal on it once it
    /// is found only when neither <paramref name="background"/> nor <paramref name="quiet"/> is set. Answers at once; what `claude` says comes later, into the task's thread when it fails.
    ///
    /// <paramref name="quiet"/> is the start nobody clicked for (task fa056b2f: a session's `task subtask` starts the
    /// subtask's own session at once, RemoteControl.SessionSubtask; task 43833985: `task start` through the pipe, run by
    /// other sessions and the manager, RemoteControl.TaskStart). Petre is busy with something else, so it opens no
    /// window on the session and shows no message: the session runs in the background, shows in the tasks panel's
    /// Claude block, and Open Claude on its line attaches to it. A failure goes to the task's thread only.
    ///
    /// <paramref name="failed"/>, on a quiet start, takes that failure instead of the thread: Claude's words, on the UI
    /// thread, and nothing else is said. A recurring task's scheduled run (RecurringRunner; task 0b78269e, spec
    /// docs/superpowers/specs/2026-11-26-recurring-tasks-design.md) gives one, because its failure is a note of its own
    /// plus a question that holds the next runs back, and the line here would say the same thing twice.
    ///
    /// <paramref name="background"/> is a start Petre asked for that he does not want a terminal for: every start through
    /// <see cref="Offer"/> since task 4bbdcaf7 (the menus, the line's button, the play buttons; before it only the add
    /// boxes' Enter and play button, task 7b17a573, through <see cref="OfferInBackground"/>) and a session line's Clear.
    /// Like <paramref name="quiet"/> it attaches no terminal, but a failure is told as a clicked start's is. For an add
    /// box, the bar's "running · pending" chip shows the task (task bb7c200c, <see cref="LastAddStart"/>).
    /// Left false, the started session gets its terminal: nothing passes that today but the tests.
    /// </summary>
    //
    // `clicked` is the user's own click in Deskbar (a menu's "Start Claude on this", an add box's Enter or play button;
    // Offer): it starts at once whatever the cap on running task sessions. Every other start (a recurring run, a
    // subtask's own session, `task start` through the pipe) leaves it false and waits for a free slot (ClaudeSessions.Start,
    // C3 of the limit-resume fix).
    //
    // `trust` (task f77ad68c) is a folder the user picked for this start (Offer, from the pick list or the folder picker):
    // it is marked trusted for Claude Code before `claude --bg` runs. Not `clicked`, which `task start --anyway` and
    // recurring runs also pass: a folder an agent names on the pipe must never get trusted on its say-so.
    //
    // `launched` (Deskbar task 567c28f9, Offer's open-in-window start) runs once the start has really gone off, past the
    // refusals and the setup offer, and before Claude has answered.
    //
    // `went` (StartSortOut) runs once Claude has answered the start with its session found, on the UI thread. Only then:
    // a failure goes the usual way (to `failed` on a quiet start), where the caller can tell a real failure from the two
    // that say the session did start (WaitingAtStart, LateListing), and a refusal is returned here at once.
    public Result Start(TaskItem task, string folder, Maybe<string> model = default, bool quiet = false, Action<string>? failed = null,
        bool background = false, bool clicked = false, bool trust = false, Action? launched = null, Action? went = null,
        bool claim = false)
    {
        if (!manager.State.ClaudeTasksInEffect) return Result.Failure(FeatureOff);
        // A closed task takes no session (TaskBoard refuses the join), so `claude --bg` would run for nothing (final
        // review, item 12). Judged on the task as the board has it now, not as the caller last saw it.
        if (!Current(task.Id).GetValueOrDefault(task).IsOpen) return Result.Failure(RemoteControl.ClosedTaskRefusal);
        // A SUBTASK OF A BATCH TAKES NO SESSION OF ITS OWN (TaskItem.Batch, Deskbar task efab8102): its batch's session builds
        // it. Every start comes through here (a click, the pipe's `task start`, a subtask's own session, the comment waker's
        // fresh start, a recurring run), so one refusal covers them; the board refuses the join as well (TaskBoard.Join).
        if (tasks.Board.BatchOf(task.Id) is { HasValue: true } batch)
            return Result.Failure(TaskBoard.BatchSubtaskRefusal(task.Id, batch.Value));
        // A CLICK-MADE TASK CLAIMS ITS THREAD FIRST (task issue spec docs/superpowers/specs/2026-12-10-task-issue-design.md,
        // "The button" step 4, and "A click-made task not yet started"). The Start a Deskbar task button made this task on a
        // thread the Claude inbox could hand to another PC, and started nothing (TaskItem.Unclaimed). Only Start pressed in
        // Deskbar may claim it: the entry points that pass `claim` (Offer, OfferInBackground, OfferInBackgroundAndOpen and
        // the reserve's No inside it, OfferWhenRoom, StartForComment). Every other way in (the pipe's `task start`, a GitHub
        // reply's StartForReply, a session's subtask start, a recurring run, a cleared session's fresh start, the inbox) is
        // refused for such a task: none of them is the person's press, and a link someone else wrote must never start a
        // session. The claim is asynchronous (gh calls), so this returns at once and ClaimThenStart runs this very start
        // again once the claim is won and the mark cleared; Lost, Pending and Failed write a line on the task instead.
        // The rerun carries every argument of this call, `went` included, so a caller waiting for the session to answer
        // (StartSortOut) still hears about the start that goes after the claim.
        if (Current(task.Id).GetValueOrDefault(task) is { Unclaimed: true } unclaimed)
            return claim
                ? ClaimThenStart(unclaimed, () => Start(unclaimed, folder, model, quiet, failed, background, clicked, trust, launched, went))
                : Result.Failure(UnclaimedRefusal);
        // A start someone asked for, on a machine missing Git or GitHub CLI: the setup is offered first (task eb28fb28), and
        // on Yes its window becomes this task's session, so nothing starts here.
        if (!quiet && OfferSetupFirst(task, folder)) return Result.Success();
        void Failed(string error)
        {
            if (quiet && failed is not null) failed(error);
            else if (quiet) QuietStartFailed(task.Id, folder, error);
            else StartFailed(task.Id, folder, error, trust);
        }
        // A picked folder is trusted first (see the header, task f77ad68c), off the UI thread like every other write of
        // the trust (the file is a few hundred kilobytes and may be busy), and only then runs `claude --bg`, so the start
        // reads the yes. A folder already trusted is only read. A trust that cannot be written is traced and the start
        // goes ahead anyway: its own "not trusted" failure then offers the terminal, as before (StartFailed's `trusted`).
        // BACK ON THE UI THREAD BEFORE THE START (review): ClaudeSessions.Start's synchronous part touches state that
        // lives on the UI thread alone (its launching set, the board through EndHold), so it must never run on the pool
        // thread the trust was written on.
        var trusted = trust
            ? Observable.Start(() => TrustBeforeStart(folder), seams.Background).ObserveOn(scheduler)
            : Observable.Return(Unit.Default);
        trusted
            .SelectMany(_ => Observable.FromAsync(() => (clicked ? seams.StartUncapped ?? seams.Start : seams.Start)(task, folder, model)))
            .ObserveOn(scheduler)
            .Subscribe(
                started => started.Match(
                    sessionId =>
                    {
                        ClearGiveUp(task.Id);
                        // A background start (task 7b17a573) is never attached: the terminal is what Petre asked not
                        // to get (an add box's task window opened in Offer, before the start). A quiet one gets neither; a
                        // clicked one gets its terminal.
                        // A start that went to the paired server (Remote.HostedStarts.Sent) has no session here to attach to.
                        if (!background && sessionId != Remote.HostedStarts.Sent) Current(task.Id).Where(_ => !quiet).Tap(t =>
                            Attach(t, new ClaudeAgent(sessionId, Maybe<string>.None, folder, Background: true, Busy: false, Name: "")));
                        went?.Invoke();
                    },
                    Failed),
                error => Failed(error.Message));
        launched?.Invoke();
        return Result.Success();
    }

    // The trust a picked folder gets before its start (see Start). Off the UI thread. It never throws: ClaudeTrustFile
    // turns the failures it expects into a Result, and anything else is caught here, so "the start goes ahead anyway"
    // holds whatever the file does. A failure only leaves a trace line.
    Unit TrustBeforeStart(string folder)
    {
        try
        {
            seams.TrustFolder(folder).TapError(e => trace?.Invoke($"claude actions: trust of {folder} before a start not written: {e}"));
        }
        catch (Exception e)
        {
            trace?.Invoke($"claude actions: trust of {folder} before a start failed: {e.Message}");
        }
        return Unit.Default;
    }

    // A fresh session now works on a task the keeper had given up on (task 6a57f59b; Petre, of a task whose session could
    // not be resumed because its worktree was gone: "and it's waiting on me"). The give-up's question ("Deskbar could not
    // resume this session...") kept the task in Waiting on you, though the start had answered it: back to In progress,
    // as a resumed session does in Shown. Any other question stays, since it is the session's own and still open.
    void ClearGiveUp(Guid taskId) =>
        Current(taskId).Where(SessionKeeper.GivenUp).Tap(given =>
            tasks.SetStatus(given.Id, Deskbar.Core.Tasks.TaskStatus.InProgress)
                .TapError(e => trace?.Invoke($"claude actions: give-up on {given.Id} not cleared after a start: {e}")));

    // No Claude Code at all comes first (see the header): the install question instead of the failure. Otherwise Claude's
    // words in the thread; an untrusted folder (measured: "Workspace not trusted. Run `claude` in <folder> once
    // and accept the trust prompt, then retry.") is asked on the task instead (Deskbar task 9b507251, TrustQuestion, see
    // AskTrust); only a task already waiting on another question still gets the message box offering the terminal in which
    // Petre can trust it, running the task's own session (task f77ad68c). Any other failure
    // (`claude` missing from the PATH, say) is also told to him at once (final review, item 12): Start answered
    // "under way" a moment ago, and a failure that only reaches the thread looks like nothing happened.
    // A start that waited in the queue and then failed (OfferWhenRoom, the add box's No at the reserve): told the loud way
    // as StartFailed does, unless the task was closed, deleted or held while it waited (second review of task 6ea4e6fb).
    // Those answers come when the queue lets the start go, hours later inside the reserve, and a "could not start" box then
    // would be about a task Petre ticked off or held himself, so it says nothing: the task shows what happened to it.
    void QueuedStartFailed(Guid taskId, string folder, string error)
    {
        if (Current(taskId) is not { HasValue: true } task || !task.Value.IsOpen || ReserveStop.IsHeld(task.Value.StatusLine))
        {
            trace?.Invoke($"claude actions: the waiting start of task {taskId} ended unsaid, its task was closed, deleted or held: {error}");
            return;
        }
        StartFailed(taskId, folder, error);
    }

    // `trusted`: the start had just written the folder's trust (Start's `trust`). Refused as untrusted all the same, the
    // write did not reach the file Claude reads (review of Deskbar task 9b507251: `.claude.json` busy, missing or in another
    // config folder), so asking again would only bring the same question back: the terminal is offered instead.
    void StartFailed(Guid taskId, string folder, string error, bool trusted = false)
    {
        if (!seams.ClaudeInstalled())
        {
            OfferInstall(taskId, folder, error);
            return;
        }
        // DESKBAR-REPORTS #32: the session DID start, and waits on a question at its start, such as approving the project's
        // MCP servers (WaitingAtStart.StartedLine says which session, in which folder, and how to answer). "Could not start
        // a Claude session" in front of it would be untrue, so its own words go to the thread and the message box alone.
        if (WaitingAtStart.Says(error))
        {
            Say(taskId, error);
            seams.Tell(error);
            return;
        }
        // The session started and Claude Code only listed it late (LateListing): its claim joins it to the task when it
        // shows up, so nothing needs Petre and no message box interrupts him. The thread keeps the line, as it is.
        if (LateListing.Says(error))
        {
            Say(taskId, error);
            return;
        }
        var untrusted = error.Contains("not trusted", StringComparison.OrdinalIgnoreCase);
        // AN UNTRUSTED FOLDER IS ASKED ON THE TASK (Deskbar task 9b507251, TrustQuestion): Yes trusts it and starts again
        // (AnswerTrust), No leaves the task unstarted; no message box. The question carries Claude's words, so the thread
        // gets no separate "Could not start" line. Only while the task waits on no other question: a session's own `task
        // ask` or a hand-over must not be replaced, so such a task still gets the terminal's message box below.
        if (untrusted && !trusted && AskTrust(taskId, folder, error)) return;
        Say(taskId, $"Could not start a Claude session in {folder}:\n\n{error}");
        if (!untrusted)
        {
            seams.Tell($"Deskbar could not start a Claude session in {folder}:\n\n{error}");
            return;
        }
        if (!seams.OfferTrustTerminal($"{error}\n\n{TaskTrustQuestion}")) return;
        Current(taskId).Tap(task => TrustTerminal(folder, task.WorkspaceId, ClaudeStart.TerminalJoin(taskId))
            .TapError(e => SayAndTell(taskId, e)));
    }

    // The trust question asked on the task (TrustQuestion), when the task waits on no other question; false when it was
    // not asked, so the caller falls back to the terminal's message box.
    bool AskTrust(Guid taskId, string folder, string error)
    {
        if (Current(taskId) is not { HasValue: true } task || !task.Value.IsOpen || task.Value.Question.HasValue) return false;
        return tasks.Ask(taskId, Core.Tasks.TrustQuestion.Text(folder, error), TaskComment.DeskbarAuthor, Core.Tasks.TrustQuestion.Options)
            .Tap(() => trace?.Invoke($"claude actions: task {taskId} asks whether to trust {folder}"))
            .TapError(e => trace?.Invoke($"claude actions: trust question on {taskId} not asked: {e}"))
            .IsSuccess;
    }

    /// <summary>
    /// A click on an answer button (TasksBoard's deskbarAnswer): a value when the task asks the trust question and the
    /// option is one of its two buttons, none for any other question or words, which go on as the person's comment.
    /// Yes settles the question and starts the task again in the question's folder with <c>trust</c>, so the folder is
    /// written trusted before `claude --bg` runs (Start, TrustBeforeStart); the button is Petre's pick of that folder.
    /// No settles it and starts nothing.
    /// <para>
    /// Settling hands a task to Claude in progress (TaskBoard.SettleQuestion), which fits a question a live session waits
    /// on, not a task that has none (review of Deskbar task 9b507251). So No, and a Yes whose start fails, put it back in
    /// the backlog and on Petre (Unstarted). The restart is quiet, as a start already clicked once: no terminal attached
    /// (no clicked start attaches one, task 4bbdcaf7) and no setup offer again; its failure goes the loud way, StartFailed,
    /// with `trusted`, so a trust that was not written offers the terminal instead of the same question.
    /// </para>
    /// </summary>
    public Maybe<Result> AnswerTrust(Guid taskId, string option) =>
        Current(taskId).Bind(task => Core.Tasks.TrustQuestion.Chosen(task, option).Bind(yes => Core.Tasks.TrustQuestion.FolderOf(task).Map(folder =>
        {
            tasks.SettleQuestion(new Settlement(task.Id, task.Question.Value, yes ? Core.Tasks.TrustQuestion.Trusted(folder) : Core.Tasks.TrustQuestion.Declined, []));
            if (!yes)
            {
                Unstarted(task.Id);
                return Result.Success();
            }
            // Settled first, so the start finds the task waiting on nothing.
            return Start(Current(task.Id).GetValueOrDefault(task), folder, quiet: true, background: true, clicked: true, trust: true, claim: true,
                    failed: error =>
                    {
                        Unstarted(task.Id);
                        StartFailed(task.Id, folder, error, trusted: true);
                    })
                .TapError(_ => Unstarted(task.Id));
        })));

    // A task left with no session after the trust question: back in the backlog, on Petre.
    void Unstarted(Guid taskId) =>
        tasks.SetStatus(taskId, Deskbar.Core.Tasks.TaskStatus.Backlog)
            .Bind(() => tasks.Assign(taskId, Assignee.Me))
            .TapError(e => trace?.Invoke($"claude actions: task {taskId} not put back unstarted after the trust question: {e}"));

    /// <summary>
    /// The untrusted folder's offer without a task, for the manager session (ManagerActions): Claude's words and
    /// <see cref="TrustQuestion"/> asked as a message, and on yes a terminal running `claude` in the folder on the
    /// workspace in front, where Petre answers the trust prompt himself. Nothing is retried: the next click starts it.
    /// A terminal that does not open is told to him at once, since there is no thread to say it in.
    /// </summary>
    public void OfferTrust(string folder, string error)
    {
        if (!seams.OfferTrustTerminal($"{error}\n\n{TrustQuestion}")) return;
        TrustTerminal(folder, Maybe<Guid>.None).TapError(seams.Tell);
    }

    // The trust terminal itself, on the workspace given (the one in front when none); a failure carries its reason. With
    // a first message (a task's start, ClaudeStart.TerminalJoin) the claude in it is that task's session; without one it
    // is plain claude.
    Result TrustTerminal(string folder, Maybe<Guid> workspace, string? firstMessage = null)
    {
        var claude = seams.Claude();
        return Launch(workspace, ClaudeStart.TrustWindow(folder, claude, firstMessage), ClaudeStart.TrustConsole(folder, claude, firstMessage))
            .MapError(e => $"Deskbar could not open a terminal in {folder}:\n\n{e}");
    }

    /// <summary>A failure said to Petre at once (seams.Tell: a message box in the app), for the manager's click.</summary>
    public void Tell(string message) => seams.Tell(message);

    /// <summary>
    /// Whether the session is working, for `task overview` (TaskSessionCommands.Busy); none when it is not listed, and
    /// while there is no list (the feature off, or `claude` unreadable).
    /// </summary>
    // ClaudeActivity's word, not the row's raw Busy (task c33113c5): a session busy only on a background job of its own,
    // or one whose Stop hook ended its turn while the list still says working, read busy to the manager while its page
    // showed it idle. Now the overview and the page say the same.
    public Maybe<bool> Busy(string sessionId) =>
        Latest.Bind(list => list.TryFirst(agent => agent.SessionId == sessionId)).Map(agent => activity.Working.Contains(agent.SessionId));

    /// <summary>
    /// Whether a session runs, by the latest `claude agents` list: false only for a row listed WITHOUT a process
    /// (ClaudeAgent.HasProcess, task 7e59e27c), true for one with a process, and none for a session the list does not
    /// show or while there is no list. A session missing from the list keeps the board's word because the list is a poll
    /// up to 15 seconds old: a holder that started or joined since is not in it yet (review of the branch: the double
    /// start of 2026-12-04 was ten seconds apart), and one that really ended is ended by the next poll's Reconcile. `task join` asks it before a newcomer stands down for a task's holder (Deskbar task
    /// dc117467): the board keeps a session listed without a pid live (Reconcile counts any row), and Deskbar-reports #36
    /// showed tasks holding several such sessions nothing could reach, so the board's word alone could hand the user's
    /// words to a session that will never read them.
    /// </summary>
    public Maybe<bool> Running(string sessionId) =>
        Latest.Bind(list => list.TryFirst(agent => agent.SessionId == sessionId)).Map(agent => agent.HasProcess);

    // Claude Code is not installed: asked first, and on "Yes" the install window opens in the folder on the task's
    // workspace, like the trust window. "No" keeps the reason in the thread, since he chose not to act on it now.
    // Since task eb28fb28 the window installs every tool that is missing (ToolSetup), Git and GitHub CLI before Claude Code,
    // so one window leaves the machine ready; with Claude Code the only one missing it is the install window of task
    // 3641561d as it was.
    void OfferInstall(Guid taskId, string folder, string error)
    {
        var missing = WithClaude(seams.MissingTools());
        var others = missing.Where(tool => tool != SetupTool.ClaudeCode).ToList();
        var question = others.Count == 0
            ? InstallQuestion
            : $"Install it now, with {ToolSetup.Names(others)}, which Deskbar's sessions also use? {SetupWindowSays(missing)}";
        if (!seams.OfferInstall($"Claude Code is not installed on this computer, so Deskbar could not start a session in {folder}.\n\n{question}"))
        {
            Say(taskId, $"Could not start a Claude session in {folder}:\n\n{error}");
            return;
        }
        // The claude the window runs after the install is the task's own session (task f77ad68c, ClaudeStart.InstallScriptFor).
        var join = ClaudeStart.TerminalJoin(taskId);
        Current(taskId).Tap(task => Launch(task.WorkspaceId, ClaudeStart.SetupWindow(folder, missing, null, join), ClaudeStart.SetupConsole(folder, missing, null, join))
            .TapError(e => SayAndTell(taskId, $"Deskbar could not open a terminal to install {ToolSetup.Names(missing)} in {folder}:\n\n{e}")));
    }

    // The start found no claude.exe, so Claude Code is missing whatever the seam says (a test's seam may list nothing).
    static IReadOnlyList<SetupTool> WithClaude(IReadOnlyList<SetupTool> missing) =>
        missing.Contains(SetupTool.ClaudeCode) ? missing : [.. missing, SetupTool.ClaudeCode];

    // GIT OR GITHUB CLI MISSING BEFORE A CLICKED START (task eb28fb28, Petre's pick A). Claude Code is there, so the start
    // itself could run, but a session without Git cannot do its work (and Claude Code on Windows runs its shell through
    // Git's bash), and without gh Deskbar cannot follow its pull requests. So before the first such start of this run he
    // is asked whether to install what is missing. Yes opens the setup window in the start's folder, which installs them,
    // signs in to GitHub when gh was installed, and then runs claude there on the task's join line, so that window is the
    // task's session and nothing else is started. No goes on with the start as if nothing had been asked, and the question
    // is not asked again until Deskbar restarts (setupOffered). A window that will not open is said in the thread and the
    // start goes ahead. Claude Code itself missing is not this path: that start fails, and StartFailed offers the install
    // of everything (OfferInstall), as before.
    bool OfferSetupFirst(TaskItem task, string folder)
    {
        if (setupOffered) return false;
        var missing = seams.MissingTools();
        if (missing.Count == 0 || missing.Contains(SetupTool.ClaudeCode)) return false;
        setupOffered = true;
        var verb = missing.Count == 1 ? "is" : "are";
        var uses = string.Join("\n", missing.Select(tool => $"{ToolSetup.Name(tool)}: {ToolSetup.Purpose(tool)}"));
        if (!seams.OfferInstall($"{ToolSetup.Names(missing)} {verb} not installed on this computer. Deskbar's Claude sessions use:\n\n{uses}\n\n"
                + $"Install now? {SetupWindowSays(missing)}\n\nNo starts the session without {(missing.Count == 1 ? "it" : "them")}; Settings lists them to install later."))
            return false;
        var join = ClaudeStart.TerminalJoin(task.Id);
        var claude = seams.Claude();
        // The task as the board has it now: it may have moved workspace while the folder pick list was open (review).
        var on = Current(task.Id).GetValueOrDefault(task).WorkspaceId;
        var opened = Launch(on, ClaudeStart.SetupWindow(folder, missing, claude, join), ClaudeStart.SetupConsole(folder, missing, claude, join));
        opened.TapError(e => Say(task.Id, $"Deskbar could not open a terminal to install {ToolSetup.Names(missing)} in {folder}, so the session starts without them:\n\n{e}"));
        return opened.IsSuccess;
    }

    // What the setup window does, for the questions above: installs per user, then the sign-ins that only the person can do.
    static string SetupWindowSays(IReadOnlyList<SetupTool> missing) =>
        "A terminal opens there and installs "
        + (missing.Count == 1 ? "it" : "them")
        + " for your Windows account only, with no administrator rights. "
        + (missing.Contains(SetupTool.GitHubCli) ? "It then asks you to sign in to GitHub, and " : "Then ")
        + (missing.Contains(SetupTool.ClaudeCode) ? "Claude asks you to sign in and trust the folder, and starts on this task in the same window." : "Claude starts on this task in the same window.");

    /// <summary>
    /// Settings' "Install what is missing" (task eb28fb28, ManageWindow.Tools.cs): the setup window for every tool that
    /// cannot be found, in the user's home folder on the workspace in front, with no task. With Claude Code among them it
    /// ends on claude for the sign-in; without, it only installs. Nothing missing opens nothing. A window that will not
    /// open is the failure, for Settings to say.
    /// </summary>
    public Result InstallTools()
    {
        var missing = seams.MissingTools();
        if (missing.Count == 0) return Result.Success();
        // One setup a run: a clicked start after this asks nothing, since the window is already installing (review).
        setupOffered = true;
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var claude = missing.Contains(SetupTool.ClaudeCode) ? null : seams.Claude();
        return Launch(Maybe<Guid>.None, ClaudeStart.SetupWindow(folder, missing, claude), ClaudeStart.SetupConsole(folder, missing, claude))
            .MapError(e => $"Deskbar could not open a terminal to install {ToolSetup.Names(missing)}:\n\n{e}");
    }

    // --- a command's Run button --------------------------------------------------------------------------------------

    // THE RUN BUTTON (Deskbar task 5b367f87; CommandRun in Core has the whole story and how one run goes). A click runs the
    // command in a new terminal on the task's workspace, in the folder its session works in, and the answer is the run's
    // end: one value, the reply its output makes (CommandRun.Reply), which TasksBoard posts as the user's comment on the
    // task. A run nobody lets finish (the window closed mid-run, so exit.txt never comes) is given up after RunGivenUp
    // with no reply, so no timer outlives a day.

    static readonly TimeSpan RunPoll = TimeSpan.FromSeconds(1);
    static readonly TimeSpan RunGivenUp = TimeSpan.FromHours(12);

    /// <summary>
    /// Runs <paramref name="run"/> for the task: writes its scripts into a new run folder, opens the terminal on the task's
    /// workspace, and answers with the run's end, the reply its output makes, which comes once when the command ends (and
    /// never for a run given up). A failure says why no window opened.
    /// </summary>
    public Result<IObservable<string>> RunCommand(Guid taskId, CommandToRun run)
    {
        if (Current(taskId) is not { HasValue: true } found) return Result.Failure<IObservable<string>>($"No task with id {taskId}");
        var task = found.Value;
        // RUN HERE (Deskbar task 385a564c, PageRuns has the story): no terminal, the output on the task's page as it comes.
        if (run.InPage) return RunInPage(task, run);
        // ON THE SESSION'S MACHINE (server-first placement PR 3b, Petre's call 3): the session the command was written for runs
        // on a paired server, so the command runs there, headless, in that session's folder, and its output comes back over
        // the link (seams.RunHosted, the app's RemoteRunSender). The reply is the same one a run here makes.
        if (RunSessionOf(task) is { HasValue: true, Value.Hosted: true } hosted) return RunHostedMirrored(task, hosted.Value, run);
        var folder = RunFolderOf(task);
        var tools = seams.RunTools();
        var runFolder = seams.NewRunFolder();
        return Result.Try(() =>
            {
                System.IO.Directory.CreateDirectory(runFolder);
                CommandRun.Files(run, folder, runFolder, tools).ToList()
                    .ForEach(file => System.IO.File.WriteAllBytes(System.IO.Path.Combine(runFolder, file.Name), CommandRun.BytesOf(file)));
            }, e => $"Deskbar could not write the command's script into {runFolder}: {e.Message}")
            .Bind(() => Launch(task.WorkspaceId, CommandRun.Window(folder, runFolder, run.Command, tools), CommandRun.Console(folder, runFolder, run.Command, tools))
                .MapError(e => $"Deskbar could not open a terminal to run the command:\n\n{e}"))
            .Tap(() => FollowRun(task))
            .Map(() => Ended(runFolder, run));
    }

    // THE CLICK FOLLOWS ITS TERMINAL (Deskbar task 000c12d3; Petre: "pressing run moves the window to a workspace other
    // than the current, which is correct, but doesn't change the workspace and i have to fish for where to go"). The run's
    // terminal opens on the task's workspace (Launch, StartIn), which is right, so the click goes there with it, as Go
    // does for a line's double-click. Only once the window was started: a launch that failed leaves Petre where he is,
    // looking at the message that says why. A free task's terminal opens on the workspace in front, so there is nothing to
    // switch to (SwitchTo does nothing without a workspace). A switch that fails only costs the follow, never the run.
    void FollowRun(TaskItem task) =>
        SwitchTo(task).TapError(e => trace?.Invoke($"claude actions: could not switch to the workspace of {task.Id} after a run: {e}"));

    // THE MIRROR OF A RUN ON THE SERVER (Deskbar task 3cd9ec44; CommandRun.MirrorScript has the story). The command runs on
    // the server as before; its output, as each piece comes over the link, is appended to output.txt in a run folder here,
    // and a read-only terminal on the task's workspace prints it as it grows. Its end, exit.txt or failed.txt, is written
    // after the last piece. A window that cannot open leaves the run as it was, headless with the reply at the end; the
    // folder goes a minute after the run ends, by when the window, polling four times a second, has read it all.
    static readonly TimeSpan MirrorKept = TimeSpan.FromMinutes(1);

    Result<IObservable<string>> RunHostedMirrored(TaskItem task, TaskSession session, CommandToRun run)
    {
        var mirrorFolder = seams.NewRunFolder();
        var output = System.IO.Path.Combine(mirrorFolder, CommandRun.OutputFile);
        // Never let a file the mirror could not write break the run itself: the mirror is only a view of it.
        void Write(string what, Action write)
        {
            try { write(); }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
            {
                trace?.Invoke($"claude actions: the mirror of a run for {task.Id} could not write {what}: {e.Message}");
            }
        }
        // An end file is written beside its name and moved into place, so the window never finds it empty (review).
        void End(string name, string text) => Write(name, () =>
        {
            var path = System.IO.Path.Combine(mirrorFolder, name);
            System.IO.File.WriteAllText(path + ".tmp", text, new System.Text.UTF8Encoding(false));
            System.IO.File.Move(path + ".tmp", path);
        });
        var mirror = new RunMirror(
            text => Write(CommandRun.OutputFile, () => System.IO.File.AppendAllText(output, text, new System.Text.UTF8Encoding(false))),
            code => End(CommandRun.ExitFile, code.ToString()),
            why => End(CommandRun.FailedFile, why));
        // RUN OVER SSH (Deskbar task 3cd9ec44, the Run button's right-click): the view is the SSH terminal itself, opened
        // once the server has written the scripts and said how to start them; nothing is mirrored.
        // The login is worked out first, so a server with no known address fails before anything is sent.
        if (run.OverSsh)
            return seams.HostedSsh(session)
                .MapError(e => $"Deskbar cannot open an SSH terminal for this command:\n\n{e}")
                .Bind(target => seams.RunHosted(task.Id, session, run, RunMirror.None with { Attend = remote => scheduler.Schedule(() => OpenOverSsh(task, session, run, target, remote)) }));
        var made = Result.Try(() => System.IO.Directory.CreateDirectory(mirrorFolder), e => e.Message);
        return seams.RunHosted(task.Id, session, run, made.IsSuccess ? mirror : RunMirror.None)
            .Tap(_ =>
            {
                var server = seams.HostedServerName(session);
                var tools = seams.RunTools();
                var title = CommandRun.MirrorTitle(run.Command, server);
                made.Bind(_ => Result.Try(() => System.IO.File.WriteAllBytes(System.IO.Path.Combine(mirrorFolder, CommandRun.MirrorFile),
                        CommandRun.BytesOf(CommandRun.MirrorScript(run, server, mirrorFolder, Environment.ProcessId))), e => e.Message))
                    .Bind(() => Launch(task.WorkspaceId, CommandRun.MirrorWindow(Home, mirrorFolder, title, tools), CommandRun.MirrorConsole(Home, mirrorFolder, title, tools)))
                    // The mirror's window is the run's view, so the click follows it as it follows a local run's (FollowRun).
                    .Tap(() => FollowRun(task))
                    .TapError(e => trace?.Invoke($"claude actions: no mirror window for a run on {server} for {task.Id}: {e}"));
            })
            .TapError(_ => DeleteLater(mirrorFolder, TimeSpan.Zero))
            .Map(ended => ended.Finally(() => DeleteLater(mirrorFolder, MirrorKept)));
    }

    // The terminal of a run over SSH: logs in to the session's server as Open Claude does and runs the command line the
    // server gave. One that cannot open says so on the task at once (the server would give the run up only minutes later).
    void OpenOverSsh(TaskItem task, TaskSession session, CommandToRun run, Core.Remote.SshAttachTarget target, string remote)
    {
        var title = CommandRun.MirrorTitle(run.Command, seams.HostedServerName(session));
        Launch(task.WorkspaceId, Core.Remote.SshAttach.RunWindow(target, remote, title, Home), Core.Remote.SshAttach.RunConsole(target, remote, title, Home))
            // Seconds after the click, once the server answered, but still the view the click asked for (FollowRun).
            .Tap(() => FollowRun(task))
            .TapError(e => SayAndTell(task.Id, $"Deskbar could not open the SSH terminal for the command:\n\n{e}"));
    }

    // RUN HERE (Deskbar task 385a564c; PageRuns has the story). The run is shown on the task's page (PageRuns.Shared) and
    // answers, as every run does, with the reply its output makes, once, when it ends.
    //   A hosted session's command goes to its server as Run sends it (seams.RunHosted), with the pieces that come over
    //   the link handed to the page instead of to a mirror window. A server that can stop a run (LinkFeatures.RunStop,
    //   Deskbar-reports #129) gives the page its Stop through the mirror (RunMirror.Stoppable): it ends the run there with
    //   its process tree, and no reply goes to the session. An older server's run gets no Stop, as before.
    //   A command for a session on this PC runs headless here through the runner a server uses for a hosted session's
    //   command (seams.RunHeadless, Remote.HostedCommandRuns by default): the same wrapper scripts, no window, stdin closed.
    //   Stop disposes that run, which kills its process tree and deletes its folder (HostedCommandRuns' finally); a
    //   stopped run sends no reply.
    // Every change of the page's run is scheduled on the UI scheduler, as PageRuns wants.
    Result<IObservable<string>> RunInPage(TaskItem task, CommandToRun run)
    {
        var page = PageRuns.Shared.Start(task.Id, run);
        ClickTrace.Write($"run here: task {task.Id.ToString()[..8]}, {CommandRun.NameOf(run.Shell)}, {run.Command.Length} characters");
        if (RunSessionOf(task) is { HasValue: true, Value.Hosted: true } hosted)
            return seams.RunHosted(task.Id, hosted.Value, run, new RunMirror(
                    text => scheduler.Schedule(() => page.Append(text)),
                    code => scheduler.Schedule(() => page.End(code)),
                    why => scheduler.Schedule(() => page.Fail(why)),
                    Stoppable: stop => scheduler.Schedule(() => page.StopWith(stop))))
                .TapError(page.Fail);
        return Result.Success(Headless(page, RunFolderOf(task), run));
    }

    /// <summary>
    /// Deskbar task e9aff00f: Run here on a project assistant's page (its merge loop card), keyed by ManagerSession.PageId:
    /// headless on this PC in <paramref name="folder"/> (the assistant's own), its output on the page as it comes, and,
    /// as every run answers, the reply its output makes, once, when it ends.
    /// </summary>
    public IObservable<string> RunOnPage(Guid page, string folder, CommandToRun run)
    {
        ClickTrace.Write($"run here: page {page.ToString()[..8]}, {CommandRun.NameOf(run.Shell)}, {run.Command.Length} characters");
        return Headless(PageRuns.Shared.Start(page, run), folder, run);
    }

    // A run on this PC with no window, shown in its page run (RunInPage's road for a session on this PC, and RunOnPage's).
    IObservable<string> Headless(PageRun page, string folder, CommandToRun run)
    {
        var headless = seams.RunHeadless ?? new Remote.HostedCommandRuns(seams.RunTools, message => trace?.Invoke(message)).Run;
        var request = new Deskbar.Hosting.HostedRunRequest(run.Shell.ToString(), run.Command, folder, run.Private);
        return Observable.Create<string>(observer =>
        {
            var output = new System.Text.StringBuilder();
            var subscription = new SerialDisposable();
            subscription.Disposable = headless(request).ObserveOn(scheduler).Subscribe(piece =>
                {
                    if (piece.Text.Length > 0)
                    {
                        output.Append(piece.Text);
                        page.Append(piece.Text);
                    }
                    if (piece.ExitCode is not { } code) return;
                    page.End(code);
                    observer.OnNext(CommandRun.ReplyOf(run, output.ToString(), code));
                    observer.OnCompleted();
                },
                e =>
                {
                    page.Fail($"It did not run: {e.Message}");
                    observer.OnError(e);
                },
                () =>
                {
                    // Ended with no exit code: nothing to reply with.
                    page.Fail("It ended without saying how.");
                    observer.OnCompleted();
                });
            page.StopWith(() =>
            {
                subscription.Dispose();
                observer.OnCompleted();
            });
            return subscription;
        });
    }

    static void DeleteLater(string folder, TimeSpan after) =>
        _ = Task.Delay(after).ContinueWith(_ => Result.Try(() => System.IO.Directory.Delete(folder, recursive: true)), TaskScheduler.Default);

    /// <summary>
    /// The Run button's hover text for a command on the task: the shell it will run in on this machine, the folder, and
    /// that the output goes back to the session. The click is the approval, so this is what it approves.
    /// </summary>
    /// <remarks>
    /// Empty for a run over SSH on a task whose session is not on a server: there is nothing to log in to, and the Run
    /// button's right-click offers that item only when its hover text is not empty (MarkdownBlocks.RunButton).
    /// </remarks>
    public string DescribeRun(Guid taskId, CommandToRun run) =>
        Current(taskId).Bind(RunSessionOf).Where(session => session.Hosted).Match(
            hosted => seams.DescribeHostedRun(hosted, run),
            () => run.OverSsh ? "" : DescribeLocalRun(taskId, run));

    string DescribeLocalRun(Guid taskId, CommandToRun run) =>
        $"Run in {CommandRun.NameOf(CommandRun.ShellOn(run.Shell, seams.RunTools()))}, " +
        (run.InPage
            ? "with no window: the output shows on this page, above the comment box, as it comes. A prompt for a key gets none: use Run for a command that asks\n"
            : "in a new terminal\n") +
        $"Folder: {Current(taskId).Map(RunFolderOf).GetValueOrDefault(Home)}\n" +
        (run.Private
            ? "Private: only the exit code goes back to the session; the output stays in the terminal"
            : "The output goes back to the session when it ends");

    // The folder a task's command runs in: the folder its session works in (the latest live one, else the latest one),
    // where the session wrote the command for; else where a new session on it would start; else the user's home.
    // A folder that is gone (a removed worktree) is passed over.
    // The session a task's command is for: its latest live session, else its latest one (as RunFolderOf orders them). When
    // that one runs on a paired server, the command runs there (RunCommand).
    static Maybe<TaskSession> RunSessionOf(TaskItem task) =>
        task.Sessions.OrderByDescending(s => s.IsLive).ThenByDescending(s => s.Joined).TryFirst();

    string RunFolderOf(TaskItem task) =>
        task.Sessions.OrderByDescending(s => s.IsLive).ThenByDescending(s => s.Joined).Select(s => s.Folder)
            .Concat(Folders(task))
            .TryFirst(System.IO.Directory.Exists)
            .GetValueOrDefault(Home);

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // The run's end: exit.txt appearing with a number in it (the wrapper writes it after the output is complete), read
    // once a second; then the output, read as the window showed it, made into the reply. The run folder goes when it ends
    // or is given up. A private run (Deskbar-reports #82) wrote no output.txt and replies with its exit code alone.
    static IObservable<string> Ended(string runFolder, CommandToRun run) =>
        Observable.Interval(RunPoll)
            .Select(_ => TextOf(System.IO.Path.Combine(runFolder, CommandRun.ExitFile)))
            .Where(exit => exit.HasValue && int.TryParse(exit.Value.Trim(), out _))
            .Take(1)
            .Select(exit => CommandRun.ReplyOf(run,
                run.Private ? "" : TextOf(System.IO.Path.Combine(runFolder, CommandRun.OutputFile)).GetValueOrDefault(""),
                CommandRun.ExitCodeOf(exit.Value)))
            .Timeout(RunGivenUp, Observable.Empty<string>())
            .Finally(() => Result.Try(() => System.IO.Directory.Delete(runFolder, recursive: true)));

    // A file's text, by the mark at its start (the wrapper writes UTF-8 with none; its earlier Tee-Object wrote UTF-16 in
    // Windows PowerShell), read
    // while the wrapper may still hold it; None while it is not there or cannot be read yet.
    static Maybe<string> TextOf(string path)
    {
        try
        {
            if (!System.IO.File.Exists(path)) return Maybe<string>.None;
            using var stream = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
            using var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            return Maybe<string>.None;
        }
    }

    // --- the thread -------------------------------------------------------------------------------------------------

    /// <summary>
    /// The task's sessions as its thread lists them (TaskViews.SessionList), working or idle by the same rule as the
    /// panel's halos and its working part (ClaudeActivity, task 10b49554), so the thread never contradicts the line.
    /// </summary>
    // A session the list cannot show at work yet counts as working (task 94b4a204, TaskViews.SessionList's `waking`): one
    // Deskbar is taking a message to (ClaudeSessions.TakingMessage, from the ask through any compaction to two polls after
    // the resume), or one whose turn its hooks saw begin after the last list (ClaudeActivity.TurnBeganSinceList). Without
    // this the page said "Session ended" under a session that was already writing, for up to a poll after each resume.
    public IReadOnlyList<SessionView> SessionsOf(TaskItem task) =>
        TaskViews.SessionList(task, Latest, seams.TranscriptExists, Latest.HasValue ? activity.Working : null,
            Latest.HasValue ? Waking : null, seams.HostedBusy);

    // See SessionsOf. TurnsStarted and TurnsEnded are immutable snapshots, read fresh on every call, so the page's 2-second
    // poll (InboxTranscript) picks up a prompt hook between two lists.
    bool Waking(string sessionId) =>
        seams.TakingMessage(sessionId) || TurnBegan(sessionId);

    /// <summary>
    /// How many of the task's live sessions are working (ClaudeActivity, task 10b49554: busy with the turn in flight, held
    /// through one quiet list), for the tasks panel's session halos (tasks panel plan, Task 8) and for which part of the
    /// Claude working block its line sits in. 0 before the first list and while the feature is off (Latest).
    /// </summary>
    //
    // A live session whose turn its hooks saw begin after the last list counts too (task 94b4a204; task 67585e3c folded
    // in): Petre answered a question with "b" at 11:37:41 and at 11:37:44 the page's header said "Claude is idle" over a
    // chat already showing "Working", the list not read since his prompt. Only the hooks' half of Waking: a message being
    // taken to a session (TakingMessage) stays apart, for the halo reason TakingMessage(TaskItem) gives.
    //
    // A session on the paired server (TaskSession.Hosted, Deskbar task 5602b339) is never in this PC's list, so
    // activity.Working never holds it, and TurnBegan only covers it until the next list is read. Counted by the list alone
    // it showed idle a few seconds into every turn: the tasks panel put its task under IDLE while the task's page, which
    // goes by the server's rows (SessionsOf, TaskViews.SessionList's hostedBusy), said "Working" (Deskbar task c19e78c1).
    // So it is working here by the same rule the page uses: the server's latest rows say busy, or its hooks saw a turn
    // begin. A session that moved to another task is left out, as SessionList shows it over.
    public int WorkingCount(TaskItem task) =>
        Latest.HasValue
            ? task.Sessions.Count(s => s.IsLive && (s.Hosted
                ? !s.Moved && (seams.HostedBusy(s.Id) || TurnBegan(s.Id))
                : activity.Working.Contains(s.Id) || TurnBegan(s.Id)))
            : 0;

    /// <summary>
    /// Whether a move must wait for this session's turn to end (SessionMover's `working`). For a session of this PC, what its
    /// line on the task's page says (SessionsOf). For one on a server, the server's busy row is overruled by its Stop hook
    /// (ClaudeRunning.HostedInTurn, Deskbar-reports #205), so a background command of its own does not hold the move, but only
    /// where its transcript ends on a finished turn too.
    /// </summary>
    // Why the transcript as well: a move ends the session, so a wrong "over" cuts a turn off. The hooks alone can be wrong
    // twice: a prompt hook sent while the link was down is lost, so an old Stop outlives the turn that followed it, and a
    // Stop hook of the user's own or a plugin's may continue the turn after Deskbar marked it over (ClaudeRunning's KNOWN
    // UNDERCOUNT). The mirrored transcript shows both turns running. It is read only once everything else says over.
    // Only the move asks this. The page, the Stop button, the stalled ask and the busy pause still go by the row alone.
    public bool InTurn(TaskItem task, TaskSession session) =>
        session is { Hosted: true, Moved: false }
            ? session.IsLive && (Waking(session.Id) || seams.HostedBusy(session.Id)
                && (seams.HostedCommentOnItsWay(session.Id)
                    || ClaudeRunning.HostedInTurn(session.Id, serverBusy: true, tasks.TurnsStarted, tasks.TurnsEnded, scheduler.Now)
                    || !seams.TranscriptTurnOver(session)))
            : SessionsOf(task).Any(view => view.Id == session.Id && view.State == SessionState.Working);

    bool TurnBegan(string sessionId) => activity.TurnBeganSinceList(sessionId, tasks.TurnsStarted, tasks.TurnsEnded, scheduler.Now);

    /// <summary>
    /// What an idle live session of the task waits on, in the page's words (Deskbar task a4094a85, BackgroundWork.WaitWords):
    /// "Command is running" or "Watching, wakes by itself"; null when none waits on a job of its own, or one is working.
    /// </summary>
    public string? BackgroundWaitOf(TaskItem task) =>
        Latest.HasValue && WorkingCount(task) == 0
            ? task.Sessions.Where(s => s.IsLive).Select(s => seams.BackgroundOf(s.Id).WaitWords).FirstOrDefault(words => words is not null)
            : null;

    /// <summary>
    /// Whether the task works by its sessions' subagents alone (Deskbar task a4094a85, ClaudeActivity.ThroughAgents): some
    /// live session of it is working, and each working one is so only through its subagents, with no turn of its own
    /// begun since the list and no message being taken to it. The page's header then says "Claude's agents are working".
    /// </summary>
    // A session on the paired server (TaskSession.Hosted) is never in this PC's list, so its subagents are never read here:
    // it counts working by WorkingCount's rule (the server's rows), and a working one keeps the plain "Claude is working".
    public bool WorksThroughAgents(TaskItem task)
    {
        if (!Latest.HasValue || TakingMessage(task)) return false;
        var working = task.Sessions.Where(s => s.IsLive && (s.Hosted
            ? !s.Moved && (seams.HostedBusy(s.Id) || TurnBegan(s.Id))
            : activity.Working.Contains(s.Id) || TurnBegan(s.Id))).ToList();
        return working.Count > 0 && working.All(s => !s.Hosted && activity.ThroughAgents.Contains(s.Id) && !TurnBegan(s.Id));
    }

    /// <summary>
    /// Whether Deskbar is taking a message to one of the task's sessions right now, live or not (task 573d3323,
    /// ClaudeSessions.TakingMessage): the task's mark counts it as Claude working. False before the first list and while
    /// the feature is off (Latest), as WorkingCount.
    /// </summary>
    // Petre wrote on a finished task whose session had ended, and while Deskbar compacted and resumed it the list could not
    // show it busy yet, so the page kept its done tick for a minute or two. Apart from WorkingCount on purpose (review
    // finding): the session squares give their halos to the first WorkingCount LIVE squares, so a non-live session in that
    // count would put a halo on an idle live session's square.
    public bool TakingMessage(TaskItem task) => Latest.HasValue && task.Sessions.Any(s => seams.TakingMessage(s.Id));

    /// <summary>
    /// What Deskbar is doing to one of the task's sessions while it cannot run yet (Deskbar task 05ff383d, ClaudeWakeStep):
    /// a compaction before its resume wins over a plain wake, since it is the long one. None when nothing is under way, and
    /// before the first list (Latest), as TakingMessage. The task's page shows it as its working line.
    /// </summary>
    // A hosted session at work comes first (Deskbar task ec5f971a, review of the branch): the panel drops Deskbar's own
    // steps for a live page, so a local session being woken beside a busy hosted one would otherwise blank the line.
    public Maybe<ClaudeWakeStep> WakeStep(TaskItem task) =>
        Latest.HasValue
            ? HostedTurn(task) is { HasValue: true } hosted ? hosted : OwnWakeStep(task)
            : Maybe<ClaudeWakeStep>.None;

    Maybe<ClaudeWakeStep> OwnWakeStep(TaskItem task) =>
        // A session that moved to another task is that task's to show (review of the branch).
        task.Sessions
            .Where(s => !s.Moved)
            .Select(s => seams.WakeStep(s.Id))
            .Where(step => step.HasValue)
            .Select(step => step.Value)
            .OrderBy(step => step.Words == ClaudeWakeStep.CompactingWords ? 0 : 1)
            .TryFirst();

    // A session on the paired server at work by the same rule as the page's session line and the header (WorkingCount):
    // the server's latest rows say busy, or its hooks saw a turn begin. A message the server just took for it counts too
    // (ClaudeSessions.AwaitsTurn, from HostedActSender's answer), so the line shows the moment his comment is there, not
    // at the server's next rows (Deskbar task ec5f971a: "if it's working, say so at the bottom, without delaying").
    // The words are the board's to set, since only it knows the server's name.
    Maybe<ClaudeWakeStep> HostedTurn(TaskItem task) =>
        task.Sessions
            .Where(s => s is { IsLive: true, Hosted: true, Moved: false }
                && (seams.HostedBusy(s.Id) || TurnBegan(s.Id) || seams.AwaitsTurn(s.Id)))
            .Select(s => new ClaudeWakeStep("", Maybe<DateTimeOffset>.None) { Server = s.Host })
            .TryFirst();

    /// <summary>
    /// Whether a start of the task is in flight (task ef2b68c9, ClaudeSessions.Starting): asked for, its session not yet
    /// found. The task's window shows "Claude is starting" in place of "Start Claude on this" meanwhile, since a second
    /// click there would only get the same session (ClaudeSessions.Launch). Pulses Changed when it flips, through
    /// TakingMessageChanged.
    /// </summary>
    public bool Starting(TaskItem task) => seams.Starting(task.Id);

    /// <summary>The same by the task's id, for the pipe's `task hand-off` (TaskSessionCommands.Starting, final review M3).</summary>
    public bool Starting(Guid taskId) => seams.Starting(taskId);

    /// <summary>
    /// Whether there is a list to tell working from idle by (task 10b49554): none before the first read, while the feature
    /// is off, or while `claude` cannot be read. The tasks panel then keeps the Claude working block whole rather than
    /// showing every task idle, since nothing says they are.
    /// </summary>
    public bool KnowsActivity => Latest.HasValue;

    /// <summary>
    /// Where one session stands by the latest list (task 6c4c067f, the manager's page): listed and busy is Working, listed
    /// is Idle, not listed (or no list: the feature off, nothing read yet) is Ended. The manager has no task, so its page
    /// asks by its session id where a task's page asks by its task (SessionsOf).
    /// </summary>
    public SessionState StateOf(string sessionId) =>
        Latest.Bind(list => list.TryFirst(agent => agent.SessionId == sessionId))
            .Map(agent => agent.Busy ? SessionState.Working : SessionState.Idle)
            .GetValueOrDefault(SessionState.Ended);

    // --- helpers ----------------------------------------------------------------------------------------------------

    Maybe<TaskItem> Current(Guid id) => tasks.Board.Tasks.TryFirst(t => t.Id == id);

    void Say(Guid taskId, string markdown) =>
        tasks.Note(taskId, markdown)
            .TapError(e => trace?.Invoke($"claude actions: no comment on {taskId}: {e}"));

    void SayAndTell(Guid taskId, string markdown)
    {
        Say(taskId, markdown);
        seams.Tell(markdown);
    }

    public void Dispose()
    {
        liveSubscription.Dispose();
        changed.OnCompleted();
    }
}

/// <summary>
/// What ClaudeTaskActions needs from outside, so its tests start no `claude`, no terminal and no real window:
/// starting and resuming a session (ClaudeSessions), starting a program (ProgramStarter), the editor window of a folder
/// and bringing a window forward (the bar's rules), whether a transcript still exists, and the folder names of the
/// VS Code windows on a workspace. The four at the end are the questions a click may ask Petre, which the app answers
/// with message boxes and Windows' folder picker.
/// </summary>
public sealed record ClaudeTaskSeams(
    Func<TaskItem, string, Maybe<string>, Task<Result<string>>> Start,
    Func<Guid, TaskSession, WakeReason, Task<Result<ClaudeAgent>>> Resume,
    Func<ProgramLaunch, Result<int?>> Launch,
    Func<string, Maybe<nint>> EditorWindow,
    Func<WindowHandle, Result> BringForward,
    Func<TaskSession, bool> TranscriptExists,
    Func<Maybe<Guid>, IEnumerable<string>> EditorFolderNames)
{
    /// <summary>
    /// The folder the user gave a workspace (Workspace.Folder, task 6edcc65a), which a task on it with no session yet
    /// starts in ahead of every guessed folder; the one in front for a free task, as EditorFolderNames. None by default,
    /// so a test that does not care sees the folders exactly as before.
    /// </summary>
    public Func<Maybe<Guid>, Maybe<string>> WorkspaceFolder { get; init; } = _ => Maybe<string>.None;

    /// <summary>
    /// The folders "Don't offer this" hid on a workspace (Workspace.HiddenFolders, Deskbar task fe32c1a1), read for the
    /// same workspace as <see cref="WorkspaceFolder"/>. None by default, so a test that does not care sees every guess.
    /// </summary>
    public Func<Maybe<Guid>, IReadOnlyCollection<string>> HiddenFolders { get; init; } = _ => [];

    /// <summary>
    /// The folders whose home is another group's workspace (Deskbar task 1afff19c, MisfiledTasks.ForeignFolders), left
    /// out of a workspace's guesses (never out of a subtask's parent repo). A free task (no workspace) gets none: its
    /// guesses come from free tasks, which no workspace's home speaks for. None by default, so a test that does not care
    /// sees every guess.
    /// </summary>
    public Func<Maybe<Guid>, IReadOnlyCollection<string>> ForeignFolders { get; init; } = _ => [];

    /// <summary>
    /// Marks a folder trusted in Claude Code's own .claude.json (ClaudeTrustFile), for a workspace's chosen folder
    /// (Deskbar task 50b61120). Refused by default, so a test that does not hand one in never writes the real file.
    /// </summary>
    public Func<string, Result> TrustFolder { get; init; } = _ => Result.Failure("No way to trust a folder");

    /// <summary>
    /// Why a resume for this reason waits for the usage pace now (ClaudeSessions.ResumeHeld, usage pacing step 3), or none.
    /// Never held by default, so a test that does not hand one in resumes as before.
    /// </summary>
    public Func<WakeReason, Guid, Maybe<string>> ResumeHeld { get; init; } = (_, _) => Maybe<string>.None;

    /// <summary>
    /// Whether Deskbar is taking a message to this session right now (ClaudeSessions.TakingMessage, task 573d3323), which
    /// TakingMessage(TaskItem) reads for the task's working mark. Never by default, so a test that does not hand one in counts by the list alone.
    /// </summary>
    public Func<string, bool> TakingMessage { get; init; } = _ => false;

    /// <summary>
    /// Whether the paired server's latest rows say this hosted session is busy (HostedStarts.Busy, Deskbar task 5602b339),
    /// for its state on the task page (TaskViews.SessionList). Never by default: a test that does not hand one in, and a
    /// PC with no server, show a live hosted session idle.
    /// </summary>
    public Func<string, bool> HostedBusy { get; init; } = _ => false;

    /// <summary>Whether a session's transcript ends on a finished turn (ClaudeSessions.TranscriptTurnOver). No by default: a turn is not known over.</summary>
    public Func<TaskSession, bool> TranscriptTurnOver { get; init; } = _ => false;

    /// <summary>Whether a comment for a hosted session waits for its server's answer (HostedActSender.CommentOnItsWay).</summary>
    public Func<string, bool> HostedCommentOnItsWay { get; init; } = _ => false;

    /// <summary>Whether a hosted session's server is connected and has not sent its rows yet (HostedStarts.Unheard).</summary>
    public Func<TaskSession, bool> HostedUnheard { get; init; } = _ => false;

    /// <summary>
    /// The Stop button for a session the paired server runs (HostedActSender.Stop, remote sessions step 5, part A): the stop
    /// crosses the link and the server stops the turn there. Refused by default: a test that does not hand one in, and a
    /// PC with no server, cannot stop a hosted session.
    /// </summary>
    public Func<Guid, TaskSession, Result> HostedStop { get; init; } =
        (_, _) => Result.Failure("Claude runs on the other PC for this task, and Deskbar cannot stop it from here.");

    /// <summary>
    /// What a waiting session's transcript shows still running (ClaudeSessions.BackgroundOf, Deskbar task a4094a85): a
    /// subagent out counts the session working. Nothing by default, so a test that does not hand one in counts by the turn.
    /// </summary>
    public Func<string, SessionBackground> BackgroundOf { get; init; } = _ => SessionBackground.None;

    /// <summary>
    /// What Deskbar is doing to a session that cannot run yet (ClaudeSessions.WakeStepOf, Deskbar task 05ff383d): compacting
    /// it before a resume, or waking it. WakeStep(TaskItem) reads it for the chat's working line. None by default.
    /// </summary>
    public Func<string, Maybe<ClaudeWakeStep>> WakeStep { get; init; } = _ => Maybe<ClaudeWakeStep>.None;

    /// <summary>
    /// Whether a message the server just took for this hosted session has not started a turn yet (ClaudeSessions.AwaitsTurn,
    /// Deskbar task ec5f971a): the chat's working line counts it at work meanwhile. Never by default.
    /// </summary>
    public Func<string, bool> AwaitsTurn { get; init; } = _ => false;

    /// <summary>
    /// Whether a start of the task is in flight (ClaudeSessions.Starting, task ef2b68c9), which Starting(TaskItem) reads.
    /// Never by default, so a test that does not hand one in always offers the Start button as before.
    /// </summary>
    public Func<Guid, bool> Starting { get; init; } = _ => false;

    /// <summary>
    /// Whether a session has not begun, it has no transcript at all (ClaudeSessions.Unbegun, Deskbar-reports #32): with "listed with no process" it is a
    /// session waiting on a question at its start (WaitingAtStart.Waits), which Open attaches a window to. Never by default,
    /// so a test that does not hand one in opens as before.
    /// </summary>
    public Func<TaskSession, bool> Unbegun { get; init; } = _ => false;

    /// <summary>
    /// The window an interactive session runs in, found from its process (SessionWindow.Of, task 0045ddbf): the console or
    /// terminal window owned by the session's process or the nearest one above it. None by default, so a test that does
    /// not hand one in finds an interactive session by its editor window only, as before.
    /// </summary>
    public Func<ClaudeAgent, Maybe<WindowHandle>> SessionWindow { get; init; } = _ => Maybe<WindowHandle>.None;

    /// <summary>
    /// Pulses when TakingMessage or Starting changes (ClaudeSessions.TakingMessageChanged). Silent by default.
    /// </summary>
    public IObservable<Unit> TakingMessageChanged { get; init; } = Observable.Never<Unit>();

    /// <summary>
    /// Where the trust write runs: the task pool in the app, so the menu click does not wait on the file. The tests hand
    /// in an immediate scheduler.
    /// </summary>
    public IScheduler Background { get; init; } = TaskPoolScheduler.Default;

    /// <summary>
    /// The start for the user's own click (C3 of the limit-resume fix): not held by the cap on running task sessions,
    /// since the click is his act (ClaudeSessions.Start with capped false). None, a click starts through Start like any
    /// other, which is what the tests that do not care see.
    /// </summary>
    public Func<TaskItem, string, Maybe<string>, Task<Result<string>>>? StartUncapped { get; init; }

    /// <summary>
    /// Start's claim on a click-made task's thread (ClaudeInbox.ClaimForStart; task issue spec, "The button" step 4). The
    /// app hands in the inbox's; by default the claim fails and nothing starts, which no test that does not care reaches,
    /// since only an Unclaimed task claims.
    /// </summary>
    public Func<Guid, IssueLink, Task<ClaimOutcome>> ClaimForStart { get; init; } =
        (_, _) => Task.FromResult<ClaimOutcome>(new ClaimOutcome.Failed("this Deskbar has no Claude inbox to claim with"));

    /// <summary>A Yes/No question (the second session's); no means no.</summary>
    public Func<string, bool> Confirm { get; init; } = _ => false;

    /// <summary>
    /// Whether Petre's own act on a task goes ahead (task 7b445bda, ReserveAsk): inside the usage reserve the App asks him
    /// first and answers his Yes or No; outside it, yes without asking. Yes by default, which is what the tests that do
    /// not care see.
    /// </summary>
    public Func<TaskItem, OwnWork, bool> GoPastReserve { get; init; } = (_, _) => true;

    /// <summary>Windows' folder picker; none when cancelled.</summary>
    public Func<Maybe<string>> PickFolder { get; init; } = () => Maybe<string>.None;

    /// <summary>
    /// The folder pick for a task with several folders, or none (Deskbar task 00a32cb6): the App's
    /// <see cref="FolderPickWindow.Ask"/>, modal, answering with the folder chosen. None by default, as if every pick were
    /// cancelled, so a test that does not hand one in never opens a window.
    /// </summary>
    public Func<FolderPick, Maybe<string>> AskFolder { get; init; } = _ => Maybe<string>.None;

    /// <summary>
    /// The skills Claude Code last listed for a folder (SkillCatalog.Kept), for a task titled with a skill (task
    /// 3a872301); none for a folder never asked, which is the default.
    /// </summary>
    public Func<string, Maybe<IReadOnlyList<string>>> SkillsKept { get; init; } = _ => Maybe<IReadOnlyList<string>>.None;

    /// <summary>The untrusted folder's message with its Yes/No question; yes opens the terminal.</summary>
    public Func<string, bool> OfferTrustTerminal { get; init; } = _ => false;

    /// <summary>
    /// The question after a start found no Claude Code (ClaudeTaskActions.InstallQuestion under the reason); yes opens the
    /// install window. No by default.
    /// </summary>
    public Func<string, bool> OfferInstall { get; init; } = _ => false;

    /// <summary>
    /// Whether claude.exe can be found (ClaudeLocator.Find in the app, asked fresh each time); yes by default, so a failed
    /// start is reported as before unless the app says Claude Code is missing.
    /// </summary>
    public Func<bool> ClaudeInstalled { get; init; } = () => true;

    /// <summary>
    /// The tools Deskbar's sessions need that cannot be found (ToolLocator.Missing in the app, asked fresh each time; task
    /// eb28fb28). None by default, so a test that does not hand one in sees a machine with everything installed.
    /// </summary>
    public Func<IReadOnlyList<SetupTool>> MissingTools { get; init; } = () => [];

    /// <summary>
    /// `claude stop <short id>` (ClaudeSessions.StopNow), for "Stop Claude and close" (task 37cd7081). Refused by default,
    /// so a test that does not hand one in stops nothing.
    /// </summary>
    public Func<string, Task<Result>> Stop { get; init; } = _ => Task.FromResult(Result.Failure("No way to stop a session"));

    /// <summary>
    /// End for one session (ClaudeSessions.EndSession, Deskbar-reports #32): stops it, kills what still runs it and marks it
    /// ended by the user; the answer is the thread's line. Refused by default, so a test that does not hand one in ends nothing.
    /// </summary>
    public Func<Guid, TaskSession, Task<Result<string>>> EndSession { get; init; } =
        (_, _) => Task.FromResult(Result.Failure<string>("No way to end a session"));

    /// <summary>
    /// The Stop button (task e58a63c4, ClaudeSessions.StopTurn): ends a background session's turn and resumes it idle, given
    /// the task, the session and its short id. Refused by default, so a test that does not hand one in stops nothing.
    /// </summary>
    public Func<Guid, TaskSession, string, Task<Result>> StopTurn { get; init; } =
        (_, _, _) => Task.FromResult(Result.Failure("No way to stop a turn"));

    /// <summary>
    /// A hidden `claude attach` on a background session, given its short id and folder (task 423db406, the app's
    /// ClaudeAttach), for switching its permission mode. Called off the UI thread. Refused by default, so a test that does
    /// not hand one in attaches to nothing.
    /// </summary>
    public Func<string, string?, Result<IAttachedTerminal>> Attach { get; init; } =
        (_, _) => Result.Failure<IAttachedTerminal>("No way to attach to a session");

    /// <summary>
    /// The claude.ai link of a background session's Remote Control bridge, by its short id, from its job's state.json
    /// (Deskbar task c1c2d155, SessionRemoteControl.BridgeLink), or none. Called off the UI thread. None by default.
    /// </summary>
    public Func<string, Maybe<string>> BridgeLink { get; init; } = _ => Maybe<string>.None;

    /// <summary>
    /// Phone for a session the paired server runs (Deskbar task c1c2d155, HostedActSender.RemoteControlOn): the link, or
    /// why not. Called on the UI thread. Refused by default: a test that does not hand one in, and a PC with no server.
    /// </summary>
    public Func<Guid, TaskSession, Task<Result<string>>> HostedRemoteControl { get; init; } =
        (_, _) => Task.FromResult(Result.Failure<string>("Claude runs on the other PC for this task, and Deskbar cannot reach it from here"));

    /// <summary>
    /// Why the model of a session the paired server runs cannot be changed from here now, or none (Deskbar task 86347515,
    /// HostedActSender.ModelBlocked). Called on the UI thread, at each draw of the pill. Blocked by default.
    /// </summary>
    public Func<TaskSession, Maybe<string>> HostedModelBlocked { get; init; } = _ => "Claude runs on the other PC for this task";

    /// <summary>The model menu for a session the paired server runs (Deskbar task 86347515, HostedActSender.SwitchModel). Called on the UI thread. Refused by default.</summary>
    public Func<Guid, TaskSession, ModelChoice, Task<Result>> HostedSwitchModel { get; init; } =
        (_, _, _) => Task.FromResult(Result.Failure("Claude runs on the other PC for this task"));

    /// <summary>
    /// Start anyway (task baf83d68, ClaudeSessions.StartAnyway): which road it took, NothingToBringBack when the task has no
    /// session to bring back. Refused by default, so a test that does not hand one in starts nothing this way.
    /// </summary>
    public Func<Guid, Result<StartedAnyway>> StartAnyway { get; init; } = _ => Result.Failure<StartedAnyway>("No way to start a task anyway");

    /// <summary>
    /// The user's own deliveries in CommentWaker's one-at-a-time queue now plus the one being delivered (CommentWaker.Queued):
    /// a user's request goes ahead of the manager's and Deskbar's, so these are what Start anyway's request, itself one of
    /// them, waits behind. None by default.
    /// </summary>
    public Func<int> DeliveriesQueued { get; init; } = () => 0;

    /// <summary>
    /// Start anyway started a new session (ClaudeSessions.NewSessionStartedAnyway, task 3206e543): the usage log's line and
    /// the footer's "anyway" mark, told only after the start went. Nothing by default.
    /// </summary>
    public Action<Guid> NewSessionStartedAnyway { get; init; } = _ => { };

    /// <summary>
    /// Hold (task baf83d68, ClaudeSessions.Hold): the refusal at once, else the hold landing. Refused by default, so a test
    /// that does not hand one in holds nothing.
    /// </summary>
    public Func<Guid, bool, Result<Task<Result>>> Hold { get; init; } = (_, _) => Result.Failure<Task<Result>>("No way to hold a task");

    /// <summary>
    /// The Compact button (task 3cd6deba, ClaudeSessions.CompactSession): `/compact` on one session of the task, stopped
    /// first and resumed idle after when it runs in the background. Answers the sizes before and after and whether it was
    /// resumed. Refused by default, so a test that does not hand one in compacts nothing.
    /// </summary>
    public Func<Guid, TaskSession, Task<Result<SessionCompaction>>> Compact { get; init; } =
        (_, _) => Task.FromResult(Result.Failure<SessionCompaction>("No way to compact a session"));

    /// <summary>
    /// The Clear button's stop (task 3cd6deba, ClaudeSessions.StopTaskSessions): every listed session of the task stopped
    /// and gone from the list, or the reason the fresh session must not start. Refused by default.
    /// </summary>
    public Func<Guid, Task<Result>> StopTaskSessions { get; init; } = _ => Task.FromResult(Result.Failure("No way to stop the task's sessions"));

    /// <summary>A refusal or a failure said to Petre at once (the feature is off, `claude` or `wt` missing).</summary>
    public Action<string> Tell { get; init; } = _ => { };

    /// <summary>
    /// An add box's task the usage reserve's No kept unstarted (task b120db86, ClaudeTaskActions.OfferInBackground): the
    /// tasks panel on it (the app's TasksBoard.ShowAddedTask), so it does not read as dropped. A start that goes shows
    /// nothing since task bb7c200c (the bar's "running · pending" chip lists it); until then this also opened the task's
    /// own window for every add-box start (task 2d3ccb8d). Nothing by default.
    /// </summary>
    public Action<Guid> ShowHeldTask { get; init; } = _ => { };

    /// <summary>
    /// The task's own window, opened and brought to the front (the app's TasksBoard.OpenWindow), once a start from the
    /// add rows' open-in-window button has gone off (Deskbar task 567c28f9, ClaudeTaskActions.OfferInBackgroundAndOpen). Nothing by default.
    /// </summary>
    public Action<Guid> OpenTaskWindow { get; init; } = _ => { };

    /// <summary>
    /// Forget a session's past resumes (ClaudeSessions.Forget), when a click brings back a task the keeper had given up
    /// on; nothing by default.
    /// </summary>
    public Action<string> Forget { get; init; } = _ => { };

    /// <summary>
    /// The `claude` a terminal window runs (attach, trust): the app gives claude.exe's full path when ClaudeLocator finds
    /// it, so the window works where the PATH does not lead to claude (task dbe25323); the bare name by default.
    /// </summary>
    public Func<string> Claude { get; init; } = () => "claude";

    /// <summary>
    /// Where Open Claude on a session the paired server runs logs in to attach to it (remote sessions step 7,
    /// Core.Remote.SshAttach): the server's host, login and claude.exe path, and the session's short id. A failure says
    /// why it cannot be opened (the server is no longer paired, or its rows no longer list the session). The app builds it
    /// from the link (ServerLink) and HostedStarts' rows; none by default.
    /// </summary>
    public Func<TaskSession, Result<Core.Remote.SshAttachTarget>> HostedAttach { get; init; } =
        _ => Result.Failure<Core.Remote.SshAttachTarget>("This task's Claude session runs on the other PC, and Deskbar cannot reach it from here.");

    /// <summary>The folder a terminal on another PC's session starts in here: the user's profile folder.</summary>
    public Func<string> Home { get; init; } = () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// Whether Windows Terminal is installed (ClaudeStart.HasWindowsTerminal): the windows on sessions open in it when it
    /// is, and in a console window of their own (OpenConsole) when it is not (task abfe1db8, Windows Server 2022). Yes by
    /// default.
    /// </summary>
    public Func<bool> HasWindowsTerminal { get; init; } = () => true;

    /// <summary>
    /// Starts a console window on claude.exe (DetachedLauncher.StartConsole) for a machine without Windows Terminal; the
    /// answer is the new process's id. Refused by default.
    /// </summary>
    public Func<ConsoleLaunch, Result<int?>> OpenConsole { get; init; } = _ => Result.Failure<int?>("No console launcher");

    /// <summary>
    /// The programs a command's Run button needs (Deskbar task 5b367f87, CommandRun): the PowerShell that drives the run and
    /// Git Bash when it is installed. The app asks ToolLocator at each run; Windows PowerShell and no Git Bash by default.
    /// </summary>
    public Func<RunTools> RunTools { get; init; } = () => new RunTools("powershell.exe", Maybe<string>.None);

    /// <summary>
    /// The folder a command's run files go in (a new one each run). %TEMP%\Deskbar\runs\&lt;id&gt; by default; the tests
    /// give their own.
    /// </summary>
    public Func<string> NewRunFolder { get; init; } = () =>
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Deskbar", "runs", Guid.NewGuid().ToString("N")[..12]);

    /// <summary>
    /// A command's Run button when the task's session runs on a paired server (server-first placement PR 3b): sent there and
    /// run headless in the session's folder, answered with the same reply a run here makes (the app's RemoteRunSender). The
    /// default refuses, as a copy with no link cannot reach a server.
    /// </summary>
    public Func<Guid, TaskSession, CommandToRun, RunMirror, Result<IObservable<string>>> RunHosted { get; init; } =
        (_, _, _, _) => Result.Failure<IObservable<string>>("This session runs on another PC, and this copy of Deskbar cannot run commands there.");

    /// <summary>
    /// Where Run over SSH logs in for a hosted session (Deskbar task 3cd9ec44): its server's host and login, with no short
    /// id, since no session is attached to. The default refuses, as a copy with no link knows no server.
    /// </summary>
    public Func<TaskSession, Result<Core.Remote.SshAttachTarget>> HostedSsh { get; init; } =
        _ => Result.Failure<Core.Remote.SshAttachTarget>("This task's Claude session runs on another PC, and Deskbar cannot reach it from here.");

    /// <summary>The name of the server a hosted session runs on, for the mirror window of a run there (RemoteRunSender.NameOf).</summary>
    public Func<TaskSession, string> HostedServerName { get; init; } = _ => "the PC this session runs on";

    /// <summary>
    /// Runs a command headless on this PC for "Run here" (Deskbar task 385a564c, ClaudeTaskActions.RunInPage): its output
    /// in pieces as it comes, the last with the exit code; a subscription is a run, and disposing it stops the run. Null,
    /// the default, is Remote.HostedCommandRuns with RunTools, the runner a server uses for a hosted session's command.
    /// </summary>
    public Func<Deskbar.Hosting.HostedRunRequest, IObservable<Deskbar.Hosting.HostedRunPiece>>? RunHeadless { get; init; }

    /// <summary>The Run button's hover text for a hosted session's command: where it runs and how (RemoteRunSender.Describe).</summary>
    public Func<TaskSession, CommandToRun, string> DescribeHostedRun { get; init; } =
        (_, run) => $"Run on the session's PC, in {CommandRun.NameOf(run.Shell)}, without a window";
}

/// <summary>
/// The sentences `task start &lt;id&gt; --anyway` replies with (task baf83d68), one per road ClaudeSessions.StartAnyway
/// takes. Each says plainly whether a session is up or on its way, since the board shows a session asked to carry on as
/// ended until its turn in CommentWaker's queue comes: on 2026-11-30 the manager could not tell 22 queued sessions from
/// ones that never started.
/// </summary>
public static class StartedAnywaySaid
{
    public const string WaitingStartWent = "Its waiting start went now: a new session is starting.";

    public const string AlreadyWorking = "Its session is already working, so nothing else was started.";

    public static string NewSession(string folder) => $"A new session is starting in {folder}.";

    // Measured 2026-11-30 (trace, 20:09 to 20:15 local): a warm session takes a few seconds, and a cold one about 40
    // seconds, most of it the compaction Deskbar runs before resuming a long conversation.
    //
    // Review of this change: it promises no more than is known when the reply is written. The request may still find no
    // session to resume (the thread then says so), or land in the inbox of a terminal or VS Code session, and a session
    // alive but idle shows idle on the board, not ended. So: asked, how many are ahead, and where a failure shows.
    public static string AskedToCarryOn(int ahead) =>
        (ahead == 0
            ? "Its session is asked to carry on; nothing is ahead of it."
            : $"Its session is asked to carry on and waits its turn: Deskbar brings sessions up one at a time, and {ahead} "
              + $"{(ahead == 1 ? "is" : "are")} ahead of it. Each takes a few seconds, or about 40 seconds when its conversation "
              + "is compacted first, and until then the board may still show the session ended.")
        + " If no session can be reached, the task's thread says so.";
}
