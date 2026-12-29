using System.IO;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// WHAT ONE CLICK ON THE MANAGER BUTTON DOES (and the pipe's `task manager`, its twin). Design:
// docs/superpowers/specs/2026-11-25-manager-session-design.md, sections "The button" and "Where it runs and what it is
// told"; the claude flags were measured in docs/superpowers/notes/2026-11-25-manager-session-probes.md.
//
// The manager is a Fable background Claude Code session, one per local calendar day, running in its own folder
// (<state dir>\manager) and coordinating the user's task board. Every rule about it lives in Core (ManagerSession) and is
// tested there; this class joins those rules to the pieces that act:
//
//   1. The list is read FRESH (ClaudeSessions.ListNow), never taken from the last poll: a manager started a moment ago is
//      not in a poll up to fifteen seconds old, and ManagerSession.Next would then resume a session that is running,
//      which starts a forked COPY (probe notes, "Resume"). A list that cannot be read is "cannot tell": nothing starts.
//   2. ManagerSession.Next decides, from the stored ManagerRecord (AppState.Manager), today and that list:
//        * Attach: today's manager (or yesterday's, while it is busy: a new day never stops a turn in flight) is listed;
//        * Resume: today's manager is not listed and its transcript is there: a BARE `claude --bg --resume <full id>`,
//          which keeps every option it was started with (measured), then attach. Its old comment waiter is retired
//          first and the resume carries ManagerSession.ResumedMessage, so it takes a turn whose Stop starts a fresh
//          waiter (task fdfa49d9, ResumeRetiringWaiter);
//        * StartNew: nothing stored, yesterday's, or its transcript gone: `claude stop` on the old one first when it is
//          still listed (idle), then the start (ManagerSession.StartArguments), its id stored with today, then attach;
//        * Claim: the stored manager is not listed (or nothing is stored) but a background session runs in the manager
//          folder, as one does when a start was not listed even within the late wait and so stored nothing
//          (ClaudeSessions.ManagerStartFound). The folder is the
//          manager's identity, so that session is stored as today's and attached; a second manager is never started
//          beside it, since nothing would ever stop it (the keeper leaves the manager folder alone).
//   3. Before every start AND every resume, the folder is created and the briefing (ManagerSession.Briefing) written to
//      manager-briefing.md in it. A resume keeps the saved --append-system-prompt-file, which names this same path, so a
//      Deskbar rebuilt with a new briefing reaches the manager at its next resume, not only at the next day's start.
//   4. The window is ClaudeTaskActions.AttachTo, the one a task's session gets, titled
//      ClaudeStart.AttachTitle(ManagerSession.Name) and opened on the workspace in front (the manager has none of its
//      own). An open one is brought forward. Once it appears, the App pins it to every desktop (App.PinManagerWindows,
//      task f171bca6), and the bar draws it with a violet icon and ring (ManagerSession.IsWindow says which window).
//
// A PENDING CLICK. From the click until the window is attached (or the open failed) a second click does nothing: the
// first start is still finding its session, and a second would start another manager. On a busy machine that search can
// last up to LateListing.HoldsFor (ClaudeSessions.ManagerStartFound): a start Claude Code lists late is no failure, so
// nothing is told meanwhile, and the window opens once the session shows.
//
// FAILURES. Open answers at once; what `claude` says later is told to the user in a message (ClaudeTaskActions.Tell,
// the seam every Claude click uses), since the manager has no task thread to say it in. An untrusted manager folder
// (`claude --bg` fails with "Workspace not trusted", the case on every machine's first start) goes through the same
// offer a task's start makes: a terminal running `claude` in the folder, where the user accepts trust himself. Nothing is
// stored and nothing retried; his next click starts the manager.
//
// THREADS. Open runs on the UI thread (`scheduler` in the app); ClaudeSessions runs `claude` off it and every answer is
// brought back onto `scheduler`, the only thread that touches the state or `pending`. So nothing here locks.
//
// Step 1 ran nothing on a timer: the manager was started, resumed or stopped only by a click. Step 2 adds the EVENT
// WAKES (design docs/superpowers/specs/2026-11-25-manager-event-wakes-design.md, plan
// docs/superpowers/plans/2026-11-25-manager-event-wakes.md), and still no timer of its own: Tick runs on every emission
// of the sessions poll (ClaudeSessions.Live, every 15 seconds), the App wires it.
//
//   * ManagerWakes.Plan (Core, pure) decides from the stored record, the board, the list and the time whether to wake the
//     manager and with what message: a hand-back only (task 6a87df67 dropped the question wakes), at most once per 30
//     minutes, only today's manager and never while it is busy. ManagerWakes.Relay (hand it the questions tasks asked while
//     the user was away, task 7290502b) runs only when given an away reading; the app passes none since task c1c79bff.
//   * The message goes by the roads a comment takes to a task's session (CommentWake.PlanFor): into the manager's inbox
//     when it runs (its waiter wakes it), a BARE resume with the message when it does not run, stop then resume when its
//     waiter lapsed. A resume that fails leaves the message in the inbox, where its next waiter finds it.
//   * The record after the wake is stored (Since moved, Unread set when a task was handed back again, the day's
//     hand-backs when the wake was delivered), but only onto the SAME session:
//     a click that started a new manager meanwhile is not overwritten.
//   * A wake and a click share `pending`, because both may resume the manager and two resumes fork a copy (probe notes).
//     A click during a wake is not dropped: it runs once the wake is done (openAfterWake).
//   * A click clears Unread, which takes the dot off the Manager button.
public sealed class ManagerActions : IDisposable
{
    // ONE PER PROJECT (step 2 of the project assistant design, approved on 2026-12-16; plan
    // docs/superpowers/plans/2026-12-16-project-assistants.md). The app builds one of these for each project
    // (AppState.Projects), its assistant: everything below works for it as it did for the single manager, with its own
    // record (AppState.Assistants), folder (ManagerSession.AssistantFolderIn), name and window title
    // (ManagerSession.AssistantName), briefing (ManagerSession.Briefing with the project) and wakes (AssistantTick). Built
    // without a project it is the single manager of before, reading AppState.Manager: the app no longer builds that one,
    // the tests of the machinery both share still do. The timed sweep, the keeper and the relay went with the single
    // manager ("it sleeps; no timer, no Monitor, no loop").
    readonly Guid? project;

    /// <summary>The project this assistant is for; none for the single manager of before.</summary>
    public Maybe<Guid> Project => project.HasValue ? project.Value : Maybe<Guid>.None;

    // The project's current name, for the assistant's name, title and briefing; the id when the project is gone.
    string ProjectName => project is { } id ? manager.State.Projects.FirstOrDefault(p => p.Id == id)?.Name ?? id.ToString("N")[..8] : "";

    // The day's record: the project's assistant's, or the single manager's.
    ManagerRecord? Record => project is { } id ? manager.State.Assistants?.GetValueOrDefault(id) : manager.State.Manager;

    void Store(ManagerRecord record)
    {
        // Deskbar's cards (Post) that no record of today's holds yet go on every record stored until one of today's does:
        // a new day's start or reuse stores a fresh record without the day before's messages (review finding), and the
        // card must survive that. Each once, by its id.
        if (unstoredPosts.Count > 0)
        {
            record = unstoredPosts.Where(p => record.Messages?.Any(m => m.Id == p.Id) != true).Aggregate(record, ManagerSession.WithMessage);
            if (record.Day == today()) unstoredPosts.Clear();
        }
        if (project is { } id) manager.SetAssistant(id, record);
        else manager.SetManagerSession(record);
    }

    // The name it is started under (-n, --remote-control): the assistant's own, or null for the manager's.
    string? StartName => project is { } id ? ManagerSession.AssistantName(ProjectName, id) : null;

    /// <summary>The window title, by which an open window is found again (ClaudeTaskActions.AttachTo).</summary>
    public string Title => project is { } id ? ManagerSession.AssistantWindowTitle(ProjectName, id) : ManagerSession.WindowTitle;

    // Whether THIS one's terminal window is open: by the project's short id in the title for an assistant (a rename
    // since it opened keeps it), by the fixed title for the manager. Not any assistant's: one assistant's window open
    // says nothing about another's (review of the plan).
    bool OwnWindowOpen => manager.KnownWindows.Any(w => IsOwnWindow(w.ProcessPath, w.Title));

    /// <summary>Whether a window is this one's terminal (see OwnWindowOpen).</summary>
    public bool IsOwnWindow(string? processPath, string? title) =>
        ManagerSession.IsWindow(processPath, title)
        && (project is { } id ? ManagerSession.AssistantMarkOf(title) == Maybe.From(ManagerSession.AssistantMark(id)) : title == ManagerSession.WindowTitle);

    readonly WorkspaceManager manager;
    readonly ClaudeSessions sessions;
    readonly ClaudeTaskActions actions;
    readonly IScheduler scheduler;
    readonly Func<DateOnly> today;
    readonly Action<string>? trace;
    readonly Func<string, string> longPath;
    readonly SerialDisposable opening = new();
    readonly SerialDisposable wakingUp = new();
    readonly SerialDisposable ticks = new();

    // The event wakes' inputs (Tick): the board and the inbox. Null in a rig that tests only the click: Tick then does nothing.
    readonly TaskService? tasks;
    readonly CommentInbox? inbox;

    // THE WAKE LEDGER (WakeLog in the App; Deskbar task ec5efb52, section 1 of
    // docs/superpowers/specs/2026-11-29-usage-watch-design.md). The manager has no task, so its entries carry none: an
    // event wake (Wake) records manager-wake and a message sent from its page (Deliver) records user-message, each
    // stamped when it was issued and written only once it reached the manager. A click that starts the manager records
    // user-start and one that resumes it with its prompt records user-open (Take, Issued); attaching to a running one
    // starts no turn and records nothing. Left out (tests), nothing is recorded.
    readonly Action<WakeEntry> recordWake;

    // The manager's folder (ManagerSession.FolderIn the state dir), and the shim's full path with forward slashes: the
    // allow rule and the briefing must name exactly what the manager runs, and Git Bash wants forward slashes (probes).
    // A path with a space is its short form, or quoted (ShimCommand).
    readonly string folder;

    /// <summary>The assistant's own folder, where its session runs and its page's Run here runs (Deskbar task e9aff00f).</summary>
    public string Folder => folder;
    readonly string shim;

    // The state folder, for the pictures (task d6317e51): a page message's image lines are stored relative to it and
    // reach the manager expanded to full paths (Send), which it may Read like any file (ManagerSession.ReadRules,
    // task a30c951a).
    readonly string stateDir;

    // From a click until its window is attached or its failure told (see the header), and from a wake until it is
    // delivered. Touched only on `scheduler`.
    bool pending;

    // A wake holds `pending`; a click that came meanwhile is run when the wake is done, never dropped (with the attach it
    // asked for: the terminal, or only the page).
    bool waking;
    bool openAfterWake;

    // A usage alert waiting for the next tick (Alert; usage watch step 2). Set from the pipe's thread, taken on `scheduler`,
    // so it is swapped with Interlocked rather than guarded by `pending`. One at a time: an investigation alerts once.
    QueuedAlert? alert;

    // An alert and the wake reason it is recorded under (UsageAlert or MemoryAlert).
    sealed record QueuedAlert(string Message, WakeReason Reason);

    // THE TASK INSPECTOR ON DEMAND (Deskbar task 9a61011a, TaskInspection): 1 once the user asked for an inspection (the
    // pipe's `task manager inspect`, the manager page's Inspect button) and the next tick has not run it yet. Set from any
    // thread, taken on `scheduler`, as `alert` is: the findings read the held messages, which live on the UI thread.
    int inspectAsked;
    // The messages CommentWaker holds for a slot (CommentWaker.HeldWakes), for the inspector's HeldWake finding. None in
    // tests of the click, and then the inspector reports no held message.
    readonly Func<IReadOnlyList<HeldWake>>? heldWakes;

    // THE INSPECTOR'S GITHUB SNAPSHOT (task 9a61011a, TaskInspection's issue checks). `scanIssues` asks GitHub (gh, off
    // the UI thread) for the issues assigned to the user and the unassigned claude issues of the repositories named;
    // `intakeRepos` is Team intake's list, which the scan leaves to the Claude inbox. A scan starts on a tick every
    // TaskInspection.ScanEvery, and at once for an Inspect. `issues` is the last good snapshot, written by the scan's
    // continuation on the thread pool and read on `scheduler`, so it is swapped whole with Volatile; `scanning` is 1 while
    // a scan is out, so two never overlap. Without `scanIssues` (tests of the click) there are no issue findings.
    readonly Func<IReadOnlyList<string>, Task<Result<IssueSnapshot>>>? scanIssues;
    readonly Func<IReadOnlyCollection<string>> intakeRepos;
    IssueSnapshot? issues;
    int scanning;
    DateTimeOffset lastScan = DateTimeOffset.MinValue;

    // THE INSPECTOR'S LOOK AT WORKFLOW RUNS (Deskbar tasks a4dc53da and 08f94ea2, RunHealth): the recent runs of the
    // project's repositories, every RunHealth.ScanEvery. A scan of its own beside `scanIssues`, because it is due more
    // often, asks only for this project's repositories, and must go on while the assistant sleeps with no record for today:
    // a finding is what wakes it. `runs` and `scanningRuns` as `issues` and `scanning`.
    readonly Func<IReadOnlyList<string>, Task<Result<RunSnapshot>>>? scanRuns;
    RunSnapshot? runs;
    int scanningRuns;
    DateTimeOffset lastRunScan = DateTimeOffset.MinValue;
    // When the Inspect being handled began to wait for its fresh scan; null while none waits. `scheduler` only.
    DateTimeOffset? inspectSince;
    // When the user last asked for an Inspect (UTC ticks, written from any thread): a request no tick could take for
    // InspectStale (no manager listed, Claude sessions off) is dropped rather than delivered hours later.
    long inspectAskedAt;
    // The findings already handed to the manager by a sweep, by Finding.Key (TaskInspection.Unreported). `scheduler` only.
    IReadOnlyDictionary<string, DateTimeOffset> reported = new Dictionary<string, DateTimeOffset>();

    /// <summary>An Inspect no tick could deliver within this long is dropped: the user asked for it now, not later.</summary>
    public static readonly TimeSpan InspectStale = TimeSpan.FromMinutes(10);

    /// <summary>How long an Inspect waits for its fresh GitHub snapshot before it goes with the last one it has.</summary>
    public static readonly TimeSpan InspectWait = TimeSpan.FromMinutes(2);

    /// <summary>A snapshot this recent is fresh enough for an Inspect, which then asks GitHub nothing more.</summary>
    public static readonly TimeSpan SnapshotFresh = TimeSpan.FromMinutes(5);
    // An event wake held by the usage pace was traced (Tick), so a hold of an hour writes one line, not one a poll.
    bool wakeHeldTraced;
    bool openAfterWakeAttaches;

    // Whether the click holding `pending` ends in the terminal, and whether a page message's delivery holds it. "Open in
    // terminal" during a page-only open, or during a delivery, is another intent than the work in flight, so it waits and
    // runs after it (Settled) rather than being dropped as a repeat of the same click (review of task 6c4c067f).
    bool openingAttaches;
    bool delivering;

    // PAGE MESSAGES WAITING THEIR TURN (task 6c4c067f). A message sent from the manager's page while a click, a wake or an
    // earlier message holds `pending` waits here and goes out, in order, once that ends (Settled). Never dropped: the user
    // already sees its bubble. Each entry is the text as delivered, its message as stored, and whether Send already marked
    // today's record as the user having written it (Written), so its delivery does not mark it again (StoreOnNewRecord).
    readonly Queue<(string Delivered, ManagerMessage Message, bool WrittenAtSend)> queuedSends = new();
    readonly SerialDisposable sending = new();

    // THE COLD COMPACTION (task a9ca4329, the rule in Core's ManagerCompaction). `compacting` holds `pending` like a wake,
    // so a click or a page message during it waits and runs after it (Settled). `lastResume` is when this class last
    // resumed the manager, for the rule's grace; `compactTried` the last compaction tried, so a failed one is not retried
    // every tick; `nextCompactCheck` spaces the checks out, since each reads 256 KB of transcript on this thread and a
    // manager counts as cold only after an hour anyway.
    bool compacting;
    DateTimeOffset? lastResume;
    string? compactTried;
    DateTimeOffset nextCompactCheck = DateTimeOffset.MinValue;
    readonly SerialDisposable compactingDown = new();

    // The page's Clear (task 3cd6deba): holds `pending` from the click until the new manager is listed or the start failed.
    bool clearing;
    readonly SerialDisposable clearingDown = new();

    /// <summary>How long a full-context clear that failed waits before it is tried again.</summary>
    public static readonly TimeSpan FullClearRetry = TimeSpan.FromMinutes(10);

    /// <summary>How often a tick looks at whether the manager is worth compacting.</summary>
    public static readonly TimeSpan CompactCheckEvery = TimeSpan.FromMinutes(5);

    /// <param name="stateDir">Deskbar's state folder (AppPaths.NewStateDir), so DESKBAR_APPDATA moves the manager too.</param>
    /// <param name="shimPath">The `deskbar.cmd` ControlCommandLine.WriteShim writes in the state folder.</param>
    /// <param name="scheduler">Where answers land: the UI thread in the app.</param>
    /// <param name="today">The local calendar day; the system's unless a test says otherwise.</param>
    /// <param name="longPath">Expands 8.3 short forms when a listed session's folder is compared with the manager's.</param>
    /// <param name="shortPath">The 8.3 short form of a path (ShortPath.Of), for a shim path with a space (ShimCommand).</param>
    public ManagerActions(WorkspaceManager manager, ClaudeSessions sessions, ClaudeTaskActions actions, string stateDir, string shimPath,
        IScheduler scheduler, Func<DateOnly>? today = null, Action<string>? trace = null, Func<string, string>? longPath = null,
        Func<string, string>? shortPath = null, TaskService? tasks = null, CommentInbox? inbox = null,
        Action<WakeEntry>? recordWake = null, Func<IReadOnlyList<HeldWake>>? heldWakes = null,
        Func<IReadOnlyList<string>, Task<Result<IssueSnapshot>>>? scanIssues = null, Func<IReadOnlyCollection<string>>? intakeRepos = null,
        Guid? project = null, Func<IReadOnlyCollection<Guid>>? permissionTasks = null,
        Func<IReadOnlyList<string>, Task<Result<RunSnapshot>>>? scanRuns = null)
    {
        this.project = project;
        this.permissionTasks = permissionTasks ?? (() => []);
        this.scanIssues = scanIssues;
        this.scanRuns = scanRuns;
        this.intakeRepos = intakeRepos ?? (() => []);
        this.heldWakes = heldWakes;
        this.recordWake = recordWake ?? (_ => { });
        this.tasks = tasks;
        this.inbox = inbox;
        // The event wakes' tick: every emission of the sessions poll, brought onto `scheduler` (Tick touches the state).
        // Only with the board and the inbox; without them there is nothing to wake for or with.
        if (tasks is not null && inbox is not null)
            ticks.Disposable = sessions.Live.ObserveOn(scheduler).Subscribe(Tick,
                error => trace?.Invoke($"manager: wakes stopped by {error.Message}"));
        this.longPath = longPath ?? Deskbar.Windows.Control.LongPath.Of;
        this.manager = manager;
        this.sessions = sessions;
        this.actions = actions;
        this.scheduler = scheduler;
        this.today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
        this.trace = trace;
        this.stateDir = stateDir;
        folder = project is { } id ? ManagerSession.AssistantFolderIn(stateDir, id) : ManagerSession.FolderIn(stateDir);
        shim = ShimCommand(shimPath, shortPath ?? Deskbar.Windows.Control.ShortPath.Of);
    }

    /// <summary>
    /// The shim as the manager's allow rule and briefing name it (final review, item 3): the full path with forward
    /// slashes, as measured. A path with a space (a user folder like C:\Users\John Doe) never matches an unquoted rule,
    /// because the model double-quotes it and under dontAsk every call is then denied silently; so such a path becomes
    /// its 8.3 short form, which has no space and was measured to run unquoted. On a volume with short names turned off
    /// the short form is the long one, still spaced; then the path goes in double quotes, the form the model writes,
    /// which a rule carrying the same quotes was measured to match. Both measured in
    /// docs/superpowers/notes/2026-11-25-manager-session-probes.md, "A shim path with a space".
    /// </summary>
    public static string ShimCommand(string shimPath, Func<string, string> shortPath) =>
        (shimPath.Contains(' ') ? shortPath(shimPath) : shimPath).Replace('\\', '/') is var command && command.Contains(' ')
            ? $"\"{command}\""
            : command;

    /// <summary>
    /// The Manager button and `task manager`: attaches to today's manager, resumes it or starts it (see the header).
    /// Answers at once; refused while Claude sessions are off, as "Start Claude on this" is (the terminal profile the
    /// window opens with and the hooks exist only while they are on). A click while one is pending does nothing.
    /// </summary>
    /// <param name="attach">
    /// Whether the click ends in the manager's terminal window (ClaudeTaskActions.AttachTo). Since task 6c4c067f the Manager
    /// button and the manager line open the manager's PAGE in the tasks panel and call this with false: the same steps make
    /// sure today's manager exists (attach to it, resume, start or claim it), and no window opens. True, the default, is
    /// the page's Claude button (task d04cf9f0) and the pipe's `task manager`, which has no panel to look at.
    /// </param>
    public Result Open(bool attach = true)
    {
        if (!manager.State.ClaudeTasksInEffect) return Result.Failure(ClaudeTaskActions.FeatureOff);
        if (pending)
        {
            // A wake is being delivered: the click runs right after it, so it never resumes the manager alongside it. A
            // terminal asked for wins over a page-only open asked for in the same wait.
            if (waking || delivering || compacting || clearing || attach && !openingAttaches)
            {
                openAfterWake = true;
                openAfterWakeAttaches |= attach;
            }
            return Result.Success();
        }
        pending = true;
        openingAttaches = attach;
        // The click is the user looking: whatever a wake brought is read from here on (the dot goes), and so is the
        // manager's answer to their message (task 2c5de076, ManagerQuestion.Seen: the line goes; a question stays).
        if (Record is { Unread: true } unread) Store(unread with { Unread = false });
        ManagerQuestion.Seen(Maybe.From(Record)).Tap(Store);
        // The day is read once, at the click, so a click just before midnight stores the day it was decided on.
        var day = today();
        opening.Disposable = OnScheduler(sessions.ListNow)
            .SelectMany(listed => listed.Match(
                list => Take(ManagerSession.Next(Maybe.From(Record), day, list, TranscriptExists,
                    agent => ManagerSession.IsManager(agent.Folder, folder, longPath), StartFlagsNow), day),
                error => Observable.Return(Result.Failure<ClaudeAgent>(
                    $"Claude Code's list of sessions could not be read, so the manager was not opened:\n\n{error}"))))
            .Subscribe(
                opened =>
                {
                    pending = false;
                    opened.Match(agent => { if (attach) actions.AttachTo(Title, w => IsOwnWindow(w.ProcessPath, w.Title), Maybe<Guid>.None, agent, actions.Tell); }, Failed);
                    Settled();
                },
                error =>
                {
                    pending = false;
                    Failed(error.Message);
                    Settled();
                });
        return Result.Success();
    }

    /// <summary>
    /// A message the user wrote on the manager's page (task 6c4c067f; spec
    /// docs/superpowers/specs/2026-11-28-manager-inbox-page-design.md, "Sending"). It is stored on today's record at once,
    /// so the page draws the user's bubble straight away, the record is marked as the user having written (the question
    /// and any unread answer cleared, Replying set: ManagerQuestion.AfterPrompt, since the waiter road never fires the
    /// prompt hook that does it for a typed line), and the text goes to the manager as ManagerSession.PageMessage by the
    /// first road that fits (Deliver). Answers at once; a failure later is told as Open's are. Refused while Claude sessions
    /// are off, and in a copy built without the comment inbox (the tests of the click alone); blank text does nothing.
    /// </summary>
    /// <param name="openTask">The task whose page was open when the manager's page was opened, named to the manager as
    /// "the current task" (ManagerSession.OpenTaskLine), or none.</param>
    /// <param name="fromDeskbar">Deskbar task e9aff00f: Deskbar wrote it (a merge loop run's reply), so the page draws its
    /// bubble as Deskbar's (ManagerMessage.FromDeskbar); it is delivered as any page message is.</param>
    public Result Send(string text, Maybe<TaskItem> openTask, bool fromDeskbar = false)
    {
        if (!manager.State.ClaudeTasksInEffect) return Result.Failure(ClaudeTaskActions.FeatureOff);
        if (inbox is null) return Result.Failure("The manager cannot be written to in this copy.");
        if (string.IsNullOrWhiteSpace(text)) return Result.Success();
        var words = text.Trim();
        // Pictures pasted on the page (task d6317e51) are stored as image lines relative to the state folder, which is what
        // the page's bubble draws from; the manager gets them with full paths, which it reads without asking (ManagerSession.ReadRules).
        // A voice note's recording line (TaskAudio) stays on the page for its play chip but is taken out of what the manager
        // reads: Claude cannot hear it, and the note's words are already in the message as text.
        var delivered = ManagerSession.PageMessage(TaskImages.Expand(TaskAudio.Strip(words), stateDir), ManagerSession.OpenTaskLine(Maybe.From(words), openTask));
        var message = new ManagerMessage(Guid.NewGuid(), scheduler.Now, words, fromDeskbar);
        // Today's record takes it now. With none (the first message of the day, the page opened before midnight) the
        // record the start makes takes it (Started).
        var writtenAtSend = Record is { } current && current.Day == today();
        if (writtenAtSend)
            Store(Written(ManagerSession.WithMessage(Record!, message), delivered));
        // NO RECORD FOR TODAY YET (Deskbar task 76925d6c; the owner: "my message to manager is gone?"): the message went
        // only into the queue, so the page, still on the day before's record, drew nothing of it while today's manager
        // started (a minute or more), and nothing at all if the start failed. It goes on the stored record at once, the
        // message alone (the day before's question is not touched): the page draws today's messages wherever they sit
        // (ManagerSession.TodaysMessages), the record the start makes takes it once it exists (StoreOnNewRecord), and a busy
        // manager of yesterday's that the new day attaches to keeps it on its own record.
        else if (Record is { } older)
            Store(ManagerSession.WithMessage(older, message));
        queuedSends.Enqueue((delivered, message, writtenAtSend));
        if (!pending) Settled();
        return Result.Success();
    }

    // Deskbar's cards with no record of today's to sit on yet (Post), folded into the records stored until one is (Store).
    readonly List<ManagerMessage> unstoredPosts = [];

    /// <summary>
    /// Deskbar's cards no record holds yet (an assistant still starting, Post): the page draws them with the record's
    /// messages (TasksBoard.ManagerMessages), so the card shows at once, not a minute later.
    /// </summary>
    public IReadOnlyList<ManagerMessage> PendingPosts => unstoredPosts.ToArray();

    /// <summary>
    /// Deskbar task e9aff00f: a card Deskbar writes on the page (the merge loop, MergeLoop.Message), drawn as Deskbar's
    /// bubble and NOT delivered: no model turn reads it or is started by it. It sits on the record as the user's messages
    /// do (the page draws today's wherever they sit, ManagerSession.TodaysMessages); before this assistant has any record
    /// it waits for the first one (Store).
    /// </summary>
    public Result Post(string text)
    {
        var message = new ManagerMessage(Guid.NewGuid(), scheduler.Now, text.Trim(), FromDeskbar: true);
        // Not on today's record (none yet, or the day before's, which a new day's start replaces): kept until one is.
        if (Record is not { } record || record.Day != today()) unstoredPosts.Add(message);
        if (Record is { } current) Store(ManagerSession.WithMessage(current, message));
        return Result.Success();
    }

    // The record once the user's message reached it: AfterPrompt's change, or the record as it was when nothing changed.
    static ManagerRecord Written(ManagerRecord record, string delivered) =>
        ManagerQuestion.AfterPrompt(Maybe.From(record), record.SessionId, Maybe.From(delivered)).GetValueOrDefault(record);

    // `pending` has just been released (or was free): a click that waited on a wake runs first, then the next page message.
    // Each runs under `pending` and comes back here when it ends, so waiting work goes out one at a time, in order.
    void Settled()
    {
        if (pending) return;
        if (openAfterWake)
        {
            var attach = openAfterWakeAttaches;
            openAfterWake = openAfterWakeAttaches = false;
            Open(attach);
            return;
        }
        if (queuedSends.Count == 0) return;
        var (delivered, message, writtenAtSend) = queuedSends.Dequeue();
        Deliver(delivered, message, writtenAtSend);
    }

    // One page message to the manager. The list is read fresh (a poll can be fifteen seconds old, and resuming a manager
    // that runs forks a copy) and ManagerSession.Next says what today's manager is:
    //   * none, or not resumable (StartNew): a new manager started with the message as its FIRST prompt, in place of the
    //     overview (the user asked something of their own), and the message stored on the record the start makes;
    //   * not running (Resume): a bare resume with the message, only once a fresh list says it is gone (ResumedWith);
    //   * running (Attach, Claim): the comment roads over its one session, as a wake (CommentWake.PlanFor): its inbox while
    //     it is busy (never a stop that would kill the turn; its turn's Stop starts a waiter that finds the message at once)
    //     or has a live waiter, else a stop and a resume with the message.
    // A project's assistant woken while it sleeps (AssistantTick) takes this road too, with no page message (null: no
    // bubble is stored), its wake as the first prompt, and its own reason in the ledger. `done` runs when it ends.
    void Deliver(string delivered, ManagerMessage? message, bool writtenAtSend, WakeReason reason = WakeReason.UserMessage, Action? done = null)
    {
        pending = delivering = true;
        var day = today();
        // For the wake ledger: when the message was issued, before any list read, stop or start it waits on.
        var issued = scheduler.Now;
        sending.Disposable = OnScheduler(sessions.ListNow)
            .SelectMany(listed => listed.Match(
                list => Road(ManagerSession.Next(Maybe.From(Record), day, list, TranscriptExists,
                    agent => ManagerSession.IsManager(agent.Folder, folder, longPath), StartFlagsNow), list, day, delivered, message, writtenAtSend),
                error => Observable.Return(Result.Failure(
                    $"Claude Code's list of sessions could not be read, so your message did not reach the manager:\n\n{error}"))))
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .Subscribe(sent =>
            {
                pending = delivering = false;
                // Recorded against today's manager as it stands now: for a new manager started with the message, the
                // session that start made.
                if (sent.IsSuccess && Record is { } reached)
                    recordWake(new WakeEntry(issued, reached.SessionId, Maybe<Guid>.None, reason));
                done?.Invoke();
                // A wake Deskbar sent by itself is traced, never told in a dialog nobody asked for (review finding).
                if (reason == WakeReason.UserMessage) sent.TapError(Failed);
                else sent.TapError(e => trace?.Invoke($"assistant {ProjectName}: the wake did not go out: {e}"));
                Settled();
            });
    }

    IObservable<Result> Road(ManagerStep step, IReadOnlyCollection<ClaudeAgent> listed, DateOnly day, string delivered, ManagerMessage? message,
        bool writtenAtSend) =>
        step switch
        {
            ManagerStep.StartNew start => StopFirst(start.StopFirst)
                .SelectMany(_ => Started(day, delivered))
                .Select(found => found.Tap(_ => StoreOnNewRecord(delivered, message, writtenAtSend)))
                .Select(found => found.IsSuccess ? Result.Success() : Result.Failure(found.Error)),
            // Yesterday's job cleared (task b0a3537d), the message its first turn, as a start makes it; stored on the record
            // the clear made, as a start's message is.
            ManagerStep.Reuse reuse => Reused(reuse, day, delivered)
                .Select(found =>
                {
                    StoreOnNewRecord(delivered, message, writtenAtSend);
                    // Cleared, but its first turn did not start (review of task b0a3537d): the message waits in the cleared
                    // conversation's inbox, where its next turn's waiter finds it, as a wake's failed resume leaves it.
                    return found.IsSuccess ? Result.Success()
                        : Record is { } cleared && cleared.Day == day && cleared.JobId == reuse.JobId && cleared.SessionId != reuse.Conversation
                            ? Waits(cleared.SessionId, delivered, found.Error)
                            : Result.Failure(found.Error);
                }),
            // A message Send could not store (no record for today yet: the page's own Open was still starting the manager)
            // is stored here, on the record that exists by now, so its bubble is drawn and the answer still asks (AfterPrompt).
            ManagerStep.Resume resume => Observable.Defer(() =>
            {
                StoreOnNewRecord(delivered, message, writtenAtSend);
                return ResumedWith(resume.SessionId, delivered);
            }),
            ManagerStep.Attach attach => Observable.Defer(() =>
            {
                StoreOnNewRecord(delivered, message, writtenAtSend);
                return ToRunning(attach.Agent.SessionId, listed, delivered);
            }),
            ManagerStep.Claim claim => Observable.Defer(() =>
            {
                Store(Claimed(claim.Agent, day));
                StoreOnNewRecord(delivered, message, writtenAtSend);
                return ToRunning(claim.Agent.SessionId, listed, delivered);
            }),
            _ => Observable.Return(Result.Failure($"Unknown manager step {step}")),
        };

    // The page message on today's record when Send could not mark it there (no record for today then): a start or a claim
    // the send made, or the one the page's own Open made meanwhile. Once only: a message already on it is not added again.
    // CARRIED OVER, NOT YET WRITTEN (red main after Deskbar #1315, ManagerActionsTests.Send_on_a_new_day_...): a new day's
    // start takes today's messages off the day before's record (Started, ManagerSession.TodaysMessages), so the message
    // can already sit on the new record while nothing has marked that record as the user having written (Replying set,
    // the question cleared): it is marked here without being added twice. A message Send already marked on today's record
    // (writtenAtSend) is left alone, per message and not by the record's Replying flag, which a wake or an earlier
    // message's ended turn may have reset since: marking it again would clear a question or answer that came meanwhile.
    void StoreOnNewRecord(string delivered, ManagerMessage? message, bool writtenAtSend)
    {
        if (message is null || writtenAtSend || Record is not { } record || record.Day != today()) return;
        var present = record.Messages?.Any(m => m.Id == message.Id) == true;
        Store(Written(present ? record : ManagerSession.WithMessage(record, message), delivered));
    }

    // A running manager: the road a comment takes to a task's running session (CommentWake.PlanFor over its one session).
    IObservable<Result> ToRunning(string sessionId, IReadOnlyCollection<ClaudeAgent> listed, string delivered)
    {
        var session = new TaskSession(sessionId, folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);
        // ManagerSession.Road, not PlanFor alone: a manager the click is still starting has no transcript yet (task 302a3760).
        return ManagerSession.Road(session, listed.ToList(), sessions.TranscriptExists, inbox!.Lapsed) switch
        {
            // The waiter's road: the terminal shows only "Deskbar" for it, so the manager is asked to echo the words (task fa99f981).
            WakePlan.Inbox => Observable.Return(inbox.Deliver(sessionId, ManagerSession.ByWaiter(delivered))),
            WakePlan.Resume => ResumedWith(sessionId, delivered),
            WakePlan.StopThenResume => StopFirst(listed.TryFirst(a => a.SessionId == sessionId), thenResumed: true).SelectMany(_ => ResumedWith(sessionId, delivered)),
            WakePlan.Nothing nothing => Observable.Return(Result.Failure(nothing.Why)),
            var road => Observable.Return(Result.Failure($"Unknown wake road {road}")),
        };
    }

    // The step Next chose, ending in the session to attach to, or why there is none.
    IObservable<Result<ClaudeAgent>> Take(ManagerStep step, DateOnly day) => step switch
    {
        ManagerStep.Attach attach => Observable.Return(Result.Success(attach.Agent)),
        // A manager in the folder whose id was never stored (its start was not listed in time): today's from now on.
        ManagerStep.Claim claim => Observable.Return(Result.Success(claim.Agent))
            .Do(_ => Store(Claimed(claim.Agent, day))),
        // The click's resume carries a prompt (ClickResumeArguments' ResumedMessage), so it runs a turn: user-open.
        ManagerStep.Resume resume => Issued(WakeReason.UserOpen, () => Briefed(_ => OnScheduler(() =>
            ResumeRetiringWaiter(resume.SessionId, ManagerSession.ClickResumeArguments(JobOf(resume.SessionId)))))),
        // The click's start runs the overview as its first turn: user-start. Recorded here, not in Started, because a
        // page message's start (Deliver) goes through Started too and records user-message.
        ManagerStep.StartNew start => Issued(WakeReason.UserStart, () => StopFirst(start.StopFirst).SelectMany(_ => Started(day))),
        // A new day's manager from yesterday's job, cleared (task b0a3537d): its first turn runs the overview, as a start's does.
        ManagerStep.Reuse reuse => Issued(WakeReason.UserStart, () => Reused(reuse, day)),
        _ => Observable.Return(Result.Failure<ClaudeAgent>($"Unknown manager step {step}")),
    };

    // One of the click's own wakes (Take), with its wake ledger entry: stamped as the step is issued, before the briefing,
    // stop or CLI call it waits on, and written under the session it reached once it did.
    IObservable<Result<ClaudeAgent>> Issued(WakeReason reason, Func<IObservable<Result<ClaudeAgent>>> step) =>
        Observable.Defer(() =>
        {
            var issued = scheduler.Now;
            return step().Do(reached => reached.Tap(agent => recordWake(new WakeEntry(issued, agent.SessionId, Maybe<Guid>.None, reason))));
        });

    // A new manager: the briefing written, `claude --bg` with the measured flags, and once it is listed, its full id stored
    // with the day of the click, so the next click that day attaches or resumes it rather than starting another.
    // `firstMessage`: a page message that made the start (task 6c4c067f), its first prompt in place of the overview.
    // The page messages of a record of the SAME day are carried onto the new one (its manager's transcript was gone, so a
    // new one started): the user's side of the day's chat stays on the page. Not after the page's Clear (keepMessages
    // false, task 3cd6deba): a cleared manager starts with an empty chat.
    // The new session's id is also its JOB's id (ResumeId), which every later resume goes by, also after a /clear has
    // given the conversation a new one, and the flags it started with (StartedWith), which a new day compares before it
    // reuses the job (task b0a3537d).
    IObservable<Result<ClaudeAgent>> Started(DateOnly day, string? firstMessage = null, bool keepMessages = true) =>
        Briefed(briefing =>
        {
            // Read once, so the record stores the flags the start was really given, even if the setting changes before
            // the session is listed (review of task b0a3537d).
            var asks = Asks;
            return OnScheduler(() => sessions.RunAndFind(ManagerSession.StartArguments(briefing, shim, firstMessage, asks: asks, name: StartName), folder))
                // Since = now: the manager's first turn reads the board, so events are counted from its start (ManagerWakes).
                .Select(found => found.Tap(agent => Store(new ManagerRecord(agent.SessionId, day, scheduler.Now)
                {
                    // When this conversation began, for the timed sweep (task 636e2394, ManagerSweep).
                    Began = scheduler.Now,
                    // A new day's start takes the messages written TODAY off the day before's record (Deskbar task
                    // 76925d6c: Send puts them there until this record exists), so a second message sent while the start
                    // ran stays on the page instead of dropping off until its own delivery stores it again.
                    Messages = !keepMessages || Record is not { } before ? null
                        : before.Day == day ? before.Messages
                        : ManagerSession.TodaysMessages(Maybe.From(before), day, TimeZoneInfo.Local) is { Count: > 0 } todays ? todays : null,
                    ResumeId = agent.SessionId,
                    StartedWith = ManagerSession.StartFlags(briefing, shim, asks, StartName),
                })));
        });

    // Whether the manager is started asking (permission mode default) rather than refused (dontAsk): StartArguments has why.
    bool Asks => manager.State is { ClaudePermissionsInEffect: true, TasksInbox: true };

    // The flags a start would use now (ManagerSession.StartFlags), for Next's reuse of yesterday's job (task b0a3537d). The
    // briefing's path is the one WriteBriefing writes, so it equals what a start passes.
    string StartFlagsNow => ManagerSession.StartFlags(Path.Combine(folder, ManagerSession.BriefingFile), shim, Asks, StartName);

    // The manager's job id for a conversation id the code holds (task b0a3537d): today's record's JobId when the id is its
    // conversation, else the id itself (a manager never cleared, whose job and conversation share one id). Every resume
    // goes through here, because a resume by a cleared conversation's own id starts a job without the manager's flags.
    string JobOf(string sessionId) =>
        Record is { } record && record.SessionId == sessionId ? record.JobId : sessionId;

    static string ShortOf(string id) => id[..Math.Min(8, id.Length)];

    // A manager found running in its folder becomes today's record (ManagerStep.Claim). When it is the record's own job,
    // seen under a conversation the record does not know (a /clear typed in its terminal), the job id and the flags stay,
    // so a later resume still goes by the job and a new day may still reuse it.
    ManagerRecord Claimed(ClaudeAgent agent, DateOnly day) =>
        Record is { } before && agent.ShortId.GetValueOrDefault("") == before.JobShortId
            ? new ManagerRecord(agent.SessionId, day, scheduler.Now) { ResumeId = before.JobId, StartedWith = before.StartedWith, Began = scheduler.Now }
            : new ManagerRecord(agent.SessionId, day, scheduler.Now) { Began = scheduler.Now };

    // --- a new day's manager from yesterday's job (task b0a3537d, ManagerStep.Reuse) ---------------------------------
    //
    // THE USER: "for the manager session, prefer to resume the same session so i don't have a bunch of sessions
    // accumulating in the mobile app with a resume, then clear". Each new manager was a new Remote Control session, so a
    // new entry in the Claude phone app every day and after every Clear. Reusing the job keeps the one entry (the
    // measurements are at ManagerSession.ClearPrompt and ManagerRecord.JobId). The steps, all under the caller's `pending`:
    //   1. The job stopped when it runs (a resume of a running session forks a copy), and a fresh list that no longer runs
    //      it. Not stopped in time: nothing is cleared, and the day's manager starts new instead, as a failed stop did
    //      before this (StopFirst), so the user is never left without one.
    //   2. Its old conversation's waiter retired, the briefing written, and `claude --bg --resume <job> -- /clear`. The
    //      /clear is Claude Code's own command and takes no model turn.
    //   3. The new conversation's id read from the list (the job's row, its sessionId no longer the old one), and today's
    //      record made for it: a fresh record, as a new start makes, with the job id and its flags carried.
    //   4. Its first turn: the /clear took none, so the cleared process has no Stop and no comment waiter. It is stopped
    //      and resumed with the first message (the overview, or the page message that made the start), the road a wake
    //      takes to a manager without a waiter (StopThenResume), which ends in a turn whose Stop starts the waiter.
    //      A failure here is told; the record already names the cleared conversation, so the next click resumes it.

    /// <summary>How many fresh reads of the list, ResumePause apart, the reuse waits for the cleared conversation's id.</summary>
    public const int ClearChecks = 30;

    // `carry`: the timed sweep's clear (task 636e2394) keeps the wake ledger of the record it replaces (see FirstTurn).
    IObservable<Result<ClaudeAgent>> Reused(ManagerStep.Reuse reuse, DateOnly day, string? firstMessage = null, bool carry = false) =>
        // The job is resumed with /clear right after, so its stop waits first (thenResumed, task 07603ada).
        StopFirst(reuse.StopFirst, thenResumed: true)
            .SelectMany(_ => Gone(reuse.Conversation, RestoreChecks, ShortOf(reuse.JobId)))
            .SelectMany(gone => gone ? ClearedJob(reuse) : Observable.Return(Result.Failure<string>("it was still running after its stop")))
            .SelectMany(cleared => cleared.IsSuccess
                ? FirstTurn(reuse, cleared.Value, day, firstMessage, carry)
                // Nothing was cleared, or the clear could not be seen: a new manager, as before this change. The job is
                // stopped once more first, since a clear that ran but was not seen in time left it running, and nothing
                // would stop it once the record names the new manager. Still running after that: nothing starts, as the
                // page's Clear refuses (Cleared), since two managers would then run side by side for good.
                : Observable.Defer(() =>
                    {
                        trace?.Invoke($"manager: job {reuse.JobId} not reused ({cleared.Error}), starting a new manager");
                        return OnScheduler(() => sessions.StopNow(ShortOf(reuse.JobId)));
                    })
                    .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
                    .Do(stopped => stopped.TapError(e => trace?.Invoke($"manager: job {reuse.JobId} not stopped: {e}")))
                    .SelectMany(_ => Gone(reuse.Conversation, RestoreChecks, ShortOf(reuse.JobId)))
                    .SelectMany(gone => gone
                        ? Started(day, firstMessage, keepMessages: false)
                        : Observable.Return(Result.Failure<ClaudeAgent>(
                            "The manager could not be cleared, and it is still running after its stop, so no new one was started. Try again in a moment."))));

    // Step 2, then step 3's wait: the cleared conversation's id.
    IObservable<Result<string>> ClearedJob(ManagerStep.Reuse reuse) =>
        Observable.Defer(() =>
            {
                inbox?.Retire(reuse.Conversation);
                lastResume = scheduler.Now;
                // As a resume does (ResumedWith): a briefing that cannot be written is traced, and the job keeps the last one.
                WriteBriefing().TapError(e => trace?.Invoke($"manager: {e}"));
                trace?.Invoke($"manager: clearing job {reuse.JobId}, conversation {reuse.Conversation}");
                return OnScheduler(() => sessions.RunAndFind(ManagerSession.ClearArguments(reuse.JobId), folder, ShortOf(reuse.JobId)));
            })
            .SelectMany(ran => ran.IsFailure
                ? Observable.Return(Result.Failure<string>(ran.Error))
                : ClearedConversation(ShortOf(reuse.JobId), reuse.Conversation, ClearChecks));

    // Step 3's wait: the job's row running under a conversation other than the old one.
    IObservable<Result<string>> ClearedConversation(string jobShort, string oldConversation, int checks) =>
        OnScheduler(sessions.ListNow).SelectMany(listed =>
            listed.IsSuccess && listed.Value.TryFirst(a => a.ShortId.GetValueOrDefault("") == jobShort && a.HasProcess && a.SessionId != oldConversation)
                is { HasValue: true } row
                ? Observable.Return(Result.Success(row.Value.SessionId))
                : checks > 1 ? Observable.Timer(ResumePause, scheduler).SelectMany(_ => ClearedConversation(jobShort, oldConversation, checks - 1))
                : Observable.Return(Result.Failure<string>("the cleared conversation was not listed in time")));

    // Steps 3 and 4: today's record for the cleared conversation, then its first turn by a stop and a resume with the message.
    // The record keeps the flags the job runs with (Reuse.StartedWith), not the settings' flags of this moment.
    // THE SWEEP CARRIES THE WAKE LEDGER (`carry`, review of task 636e2394). A new day starts its ledger afresh, but a sweep
    // comes every three hours of the same day: a fresh Since would drop the red runs and triage decisions that came in the
    // 30 minutes since the last wake (ManagerWakes.Plan counts from Since), and a fresh HandedBack would nudge a session
    // that stopped twice as a first hand-back instead of naming it to the user. So Since, HandedBack and the relay's marks
    // stay; only the conversation, its messages and Began are new.
    IObservable<Result<ClaudeAgent>> FirstTurn(ManagerStep.Reuse reuse, string conversation, DateOnly day, string? firstMessage, bool carry = false) =>
        Observable.Defer(() =>
        {
            var jobId = reuse.JobId;
            var fresh = new ManagerRecord(conversation, day, scheduler.Now) { ResumeId = jobId, StartedWith = reuse.StartedWith, Began = scheduler.Now };
            Store(carry && Record is { } before && before.Day == day
                ? fresh with { Since = before.Since, HandedBack = before.HandedBack, RelayedThrough = before.RelayedThrough, RelayedQuestions = before.RelayedQuestions }
                : fresh);
            trace?.Invoke($"manager: job {jobId} cleared into conversation {conversation}");
            // Resumed with the first message right after, so the stop waits first (StopForResume, task 07603ada).
            return OnScheduler(() => sessions.StopForResume(ShortOf(jobId)));
        })
        .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
        .SelectMany(_ => Gone(conversation, RestoreChecks))
        .SelectMany(gone => gone
            ? OnScheduler(() => ResumeRetiringWaiter(conversation, [.. ManagerSession.ResumeArguments(reuse.JobId), "--", firstMessage ?? ManagerSession.FirstMessage]))
            : Observable.Return(Result.Failure<ClaudeAgent>("The manager was cleared, but it was still running after the stop before its first turn. Open it again in a moment.")));

    // Yesterday's idle manager is stopped before today's starts, so two managers never run side by side. `claude stop`
    // returns once the process is gone (measured). A stop that fails (the session ended in the second since the list was
    // read, say) does not hold today's manager back; it is traced. A fault the CLI did not turn into a Result is such a
    // failure too, not the end of the click.
    // `which` names it in the trace: yesterday's for a new day's start, today's for the page's Clear (task 3cd6deba).
    // thenResumed: the same session is resumed (or compacted) right after, so the stop waits until a resume no longer
    // forks a copy (ClaudeSessions.StopForResume, task 07603ada). A copy of the manager would lose its saved options,
    // its tool rules and briefing among them. A stop before a NEW session (a new day or Clear that starts fresh) needs
    // no wait.
    IObservable<Unit> StopFirst(Maybe<ClaudeAgent> stale, string which = "yesterday's", bool thenResumed = false) =>
        stale.HasValue
            ? OnScheduler(() => thenResumed ? sessions.StopForResume(ShortIdOf(stale.Value)) : sessions.StopNow(ShortIdOf(stale.Value)))
                .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
                .Do(stopped => stopped.TapError(e => trace?.Invoke($"manager: {which} {stale.Value.SessionId} not stopped: {e}")))
                .Select(_ => Unit.Default)
            : Observable.Return(Unit.Default);

    // The briefing written before a start or a resume (see the header), then `next` with its path; a briefing that cannot
    // be written starts nothing, since the manager would run without its rules.
    IObservable<Result<ClaudeAgent>> Briefed(Func<string, IObservable<Result<ClaudeAgent>>> next) =>
        WriteBriefing().Match(next, error => Observable.Return(Result.Failure<ClaudeAgent>(error)));

    Result<string> WriteBriefing()
    {
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, ManagerSession.BriefingFile);
            File.WriteAllText(path, ManagerSession.Briefing(shim, project.HasValue ? ProjectName : null));
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result.Failure<string>($"The manager's briefing could not be written in {folder}: {e.Message}");
        }
    }

    /// <summary>
    /// THE USAGE ALERT (usage watch step 2, docs/superpowers/specs/2026-11-29-usage-watch-design.md section 4): the usage
    /// investigator's `usage alert`, as ManagerWakes.UsageAlert worded it, queued for the next tick, which delivers it by
    /// the comment roads like any wake (into the inbox while the manager is busy). Fails when there is no manager today,
    /// and then the caller marks the investigation's task urgent: nothing starts a manager for an alert. Safe from any
    /// thread (the pipe calls it).
    /// </summary>
    public Result Alert(string message, WakeReason reason = WakeReason.UsageAlert)
    {
        if (Record is not { } record || record.Day != today()) return Result.Failure("there is no manager session today");
        Interlocked.Exchange(ref alert, new QueuedAlert(message, reason));
        trace?.Invoke($"manager: {WakeLedger.Name(reason)} queued for {record.SessionId}");
        return Result.Success();
    }

    /// <summary>
    /// THE TASK INSPECTOR ON DEMAND (Deskbar task 9a61011a): the pipe's `task manager inspect` and the manager page's
    /// Inspect button. The next tick gathers the findings (TaskInspection.Find) and wakes today's manager with them, into
    /// its inbox while it is busy, keeping its conversation. Fails when there is no manager today: nothing starts one for
    /// an inspection, the user opens it with the Manager button. Safe from any thread.
    /// </summary>
    public Result Inspect()
    {
        if (Record is not { } record || record.Day != today()) return Result.Failure("there is no manager session today; open it with the Manager button first");
        if (tasks is null || inbox is null) return Result.Failure("the task board is not loaded");
        Interlocked.Exchange(ref inspectAskedAt, DateTimeOffset.UtcNow.UtcTicks);
        Interlocked.Exchange(ref inspectAsked, 1);
        trace?.Invoke($"manager: inspection queued for {record.SessionId}");
        return Result.Success();
    }

    // Whether the Inspect the user asked for may go now: none asked, no; a snapshot fresher than SnapshotFresh, or no scan
    // out after the first look, or InspectWait spent, yes (taking the request). The first tick of a request starts the
    // scan. On `scheduler`.
    bool InspectionReady()
    {
        if (Volatile.Read(ref inspectAsked) == 0) return false;
        // Read the clock once (review: two reads of a real clock never compare equal, so the first tick never forced
        // the scan).
        var now = scheduler.Now;
        if (now - new DateTimeOffset(Interlocked.Read(ref inspectAskedAt), TimeSpan.Zero) > InspectStale + InspectWait)
        {
            trace?.Invoke("manager: an inspection nobody could deliver in time was dropped");
            inspectSince = null;
            Interlocked.Exchange(ref inspectAsked, 0);
            return false;
        }
        var first = inspectSince is null;
        inspectSince ??= now;
        var fresh = Volatile.Read(ref issues) is { } snapshot && now - snapshot.At < SnapshotFresh;
        if (!fresh && now - inspectSince.Value < InspectWait && (ScanIssuesIfDue(force: first) || Volatile.Read(ref scanning) == 1))
            return false;
        inspectSince = null;
        return Interlocked.Exchange(ref inspectAsked, 0) == 1;
    }

    // Starts a GitHub scan for the inspector when one is due (every ScanEvery, or `force` for an Inspect) and none is out;
    // true when it started one. The repositories are read from the board here, on `scheduler`; gh runs on the thread pool.
    // A failure keeps the last snapshot and is traced: the next scan tries again.
    bool ScanIssuesIfDue(bool force)
    {
        if (scanIssues is null || tasks is null || Volatile.Read(ref scanning) == 1) return false;
        if (!force && scheduler.Now - lastScan < TaskInspection.ScanEvery) return false;
        lastScan = scheduler.Now;
        var repos = TaskInspection.ScanRepos(tasks.Board, intakeRepos());
        Interlocked.Exchange(ref scanning, 1);
        Task.Run(() => scanIssues(repos)).ContinueWith(done =>
        {
            if (done.IsCompletedSuccessfully && done.Result.IsSuccess) Volatile.Write(ref issues, done.Result.Value);
            else trace?.Invoke($"manager: the inspector's GitHub scan failed: {(done.IsCompletedSuccessfully ? done.Result.Error : done.Exception?.GetBaseException().Message)}");
            Volatile.Write(ref scanning, 0);
        }, TaskScheduler.Default);
        return true;
    }

    // Starts a look at the project's workflow runs when one is due and none is out, as ScanIssuesIfDue does for the issues.
    // No repository to ask about spends the turn too: the next look is ScanEvery away.
    void ScanRunsIfDue(TaskProject mine)
    {
        if (scanRuns is null || tasks is null || Volatile.Read(ref scanningRuns) == 1 || scheduler.Now - lastRunScan < RunHealth.ScanEvery) return;
        lastRunScan = scheduler.Now;
        var repos = TaskInspection.RunRepos(tasks.Board, manager.State.Projects, mine);
        if (repos.Count == 0) return;
        Interlocked.Exchange(ref scanningRuns, 1);
        Task.Run(() => scanRuns(repos)).ContinueWith(done =>
        {
            if (done.IsCompletedSuccessfully && done.Result.IsSuccess) Volatile.Write(ref runs, done.Result.Value);
            else trace?.Invoke($"manager: the look at workflow runs failed: {(done.IsCompletedSuccessfully ? done.Result.Error : done.Exception?.GetBaseException().Message)}");
            Volatile.Write(ref scanningRuns, 0);
        }, TaskScheduler.Default);
    }

    // What the task inspector finds wrong now (TaskInspection.Find), from the board, the repo watch, the held messages,
    // this tick's list and the slots. On `scheduler`: the held messages are read on the UI thread.
    IReadOnlyList<Finding> Findings(IReadOnlyCollection<ClaudeAgent> listed)
    {
        if (tasks is null) return [];
        var slots = sessions.Slots();
        var (running, cap) = (slots.Running, slots.Cap);
        return TaskInspection.Find(new InspectionFacts(tasks.Board, tasks.Watch, listed,
            heldWakes?.Invoke() ?? [], running, cap, tasks.TurnsStarted, tasks.StateOf, scheduler.Now)
            { Issues = Maybe.From(Volatile.Read(ref issues)!), Runs = Maybe.From(Volatile.Read(ref runs)!) });
    }

    /// <summary>
    /// One tick of the sessions poll (see the header): a wake when ManagerWakes.Plan says so, or the record kept current
    /// (Since filled in for a record saved before step 2). Nothing while a click or a wake is under way, while Claude
    /// sessions are off, or with no manager stored. Called on `scheduler`.
    /// </summary>
    public void Tick(IReadOnlyCollection<ClaudeAgent> listed)
    {
        if (pending || tasks is null || inbox is null || !manager.State.ClaudeTasksInEffect) return;
        // A PROJECT'S ASSISTANT IS WOKEN BY ITS PROJECT (step 2, AssistantWakes): before anything that needs a record, since
        // the wake is what starts a sleeping assistant's day. A wake sent ends the tick, as the manager's wakes do.
        if (project is { } own && AssistantTick(own, listed)) return;
        if (Record is not { } record) return;
        // THE QUESTION ANSWERED ON ITS TASK (task 189617bf, ManagerQuestion.SettledOnTask): a manager question asked with
        // --task, an alert's line sending the user to the investigation's task, goes once the user has answered on that
        // task or it closed. Stored first, so everything below works on the record with the line gone, and nothing wakes
        // the manager for it: the user's answer already reached the task's own session. Not while tasks.json failed to load:
        // the board is then empty, and the tied task would read as deleted (review finding).
        if (tasks.LoadProblem.HasNoValue && ManagerQuestion.SettledOnTask(record, tasks.Board) is { HasValue: true } settled)
        {
            trace?.Invoke($"manager: its question about task {record.QuestionTask.ToString()![..8]} was answered there, the line goes");
            Store(settled.Value);
            record = settled.Value;
        }
        // A MANAGER WHOSE CONVERSATION NO LONGER FITS (task c4e6d782, Core's TurnErrorKinds): its last turn ended on
        // "Autocompact is thrashing" or a prompt too long. Waking it, or handing its inbox over (below), only fills it up
        // again, so it is cleared into a fresh manager as the page's Clear does, once per error entry. Not while its
        // window is open: Petre is in it, and the clear would close it under him.
        if (ClearIfFull(record)) return;
        // An inbox nobody claims comes before any new wake (RestartIfUnclaimed, task 348947a6): one more wake into it
        // would only wait with the rest, and the restart hands all of them over at once.
        if (RestartIfUnclaimed(record, listed)) return;
        // A usage alert goes before the planned wakes and outside their gap (ManagerWakes.UsageAlert). The record is kept
        // as it is: the alert moves no Since, so the event wakes keep their own rhythm. A day turned since it was queued
        // drops it; that manager is not today's any more.
        if (Interlocked.Exchange(ref alert, null) is { } waiting)
        {
            if (record.Day == today()) Wake(record, waiting.Message, record, listed, waiting.Reason);
            else trace?.Invoke("manager: usage alert dropped, the manager is yesterday's");
            return;
        }
        // The inspector's GitHub snapshot is kept fresh in the background (ScanIssuesIfDue); a scan never holds a tick.
        ScanIssuesIfDue(force: false);
        // The inspection the user asked for (Inspect, task 9a61011a) goes like an alert: before the planned wakes, outside
        // their gap, by the same roads, the record kept as it is. Not held by the usage pace: the user asked for it now.
        // It first waits, up to InspectWait, for a fresh GitHub snapshot; the ticks meanwhile go on as usual.
        if (InspectionReady())
        {
            if (record.Day != today())
            {
                trace?.Invoke("manager: inspection dropped, the manager is yesterday's");
                return;
            }
            // An assistant inspects its own project's share (TaskInspection.Route).
            var findings = Routed(Findings(listed));
            var slots = sessions.Slots();
            var (running, cap) = (slots.Running, slots.Cap);
            trace?.Invoke($"manager: inspection woke {record.SessionId} with {findings.Count} findings");
            // An Inspect hands every finding, and they count as handed: the next sweep does not repeat them.
            reported = TaskInspection.Unreported(findings, reported, scheduler.Now).Reported;
            Wake(record, TaskInspection.Message(findings, running, cap), record, listed, WakeReason.ManagerInspect);
            return;
        }
        // The manager's own event wakes (ManagerWakes); an assistant's came above (AssistantTick), so it only compacts here.
        if (project.HasValue)
        {
            CompactIfCold(record, listed);
            return;
        }
        switch (ManagerWakes.Plan(record, tasks.Board, listed, today(), scheduler.Now, tasks.RedRuns, tasks.Triaged))
        {
            case ManagerWake.Nothing(var kept) when kept != record:
                Store(kept);
                break;
            // THE RESERVE STOPS THE MANAGER'S EVENT WAKES (usage pacing step 3, section 4 of
            // docs/superpowers/specs/2026-11-29-usage-pacing-design.md). They are Deskbar's own, not Petre's, so while
            // Deskbar's automatic work is stopped (the five-hour or weekly reserve, or the usage watch's hold) the wake waits:
            // nothing is stored, so the next tick plans it again and it goes once the pace lets work through. Otherwise it
            // takes no slot, so the manager stays responsive; its spend still lowers the pace for everything else. Petre's
            // own message to the manager goes another road (SendMessage) and is never held.
            case ManagerWake.Wake when sessions.StopsAutomaticWork():
                if (!wakeHeldTraced) trace?.Invoke($"manager: an event wake of {record.SessionId} waits, Deskbar's own work is stopped by the usage pace");
                wakeHeldTraced = true;
                break;
            case ManagerWake.Wake(var message, var after):
                wakeHeldTraced = false;
                Wake(record, message, after, listed);
                break;
            default:
                // No wake this tick: a quiet moment to compact a manager gone cold (task a9ca4329). The timed sweep (task
                // 636e2394) and the keeper (task 21fa2d8a) that ran here went with step 2 of the project assistant design:
                // "it sleeps; no timer, no loop".
                CompactIfCold(record, listed);
                break;
        }
    }

    // THE ASSISTANT'S WAKES (step 2 of the project assistant design; the rules in Core's AssistantWakes). On every tick:
    // the project's board (TaskProjects.Scope), its pending permission questions and the inspector's stalls routed to it
    // go through AssistantWakes.Plan against the project's watch (AppState.AssistantWatches). A wake:
    //   * waits while Deskbar's own work is stopped by the usage pace, as the manager's event wakes did (nothing stored,
    //     so the next tick plans it again);
    //   * reaches today's running or resumable assistant by the comment roads (Wake), like the manager's wakes;
    //   * STARTS a sleeping one, the day's fresh conversation, by the road a page message takes (Deliver: Next gives a new
    //     start, or yesterday's job cleared), the wake its first prompt. One start at a time across every project
    //     (startingAny), so a morning with news in five projects starts them one after another, not all at once.
    // The watch is stored as the wake goes out, so a failed delivery is not retried every fifteen seconds; the things it
    // named stay on the board and the next new one wakes it again. Answers whether a wake went out (the tick then ends).
    bool AssistantTick(Guid own, IReadOnlyCollection<ClaudeAgent> listed)
    {
        // Not while tasks.json failed to load: the empty board would look like every task closed (review finding, as for
        // SettledOnTask below).
        if (tasks is null || tasks.LoadProblem.HasValue || manager.State.Projects.FirstOrDefault(p => p.Id == own) is not { } mine) return false;
        ScanRunsIfDue(mine);
        var watch = manager.State.AssistantWatches?.GetValueOrDefault(own);
        switch (AssistantWakes.Plan(watch, TaskProjects.Scope(tasks.Board, mine), permissionTasks(),
            AssistantWakes.NotReportedBy((manager.State.AssistantWatches ?? new Dictionary<Guid, AssistantWatch>()).Where(w => w.Key != own).Select(w => w.Value), StallFindings(listed, mine)), scheduler.Now, manager.State.DuetChatId))
        {
            case AssistantWake.Nothing(var store):
                store.Tap(kept => manager.SetAssistantWatch(own, kept));
                return false;
            case AssistantWake.Wake when sessions.StopsAutomaticWork():
                if (!wakeHeldTraced) trace?.Invoke($"assistant {ProjectName}: a wake waits, Deskbar's own work is stopped by the usage pace");
                wakeHeldTraced = true;
                return false;
            case AssistantWake.Wake(var message, var after):
                wakeHeldTraced = false;
                if (Record is { } current && current.Day == today())
                {
                    manager.SetAssistantWatch(own, after);
                    trace?.Invoke($"assistant {ProjectName}: waking {current.SessionId}");
                    // Woken and not yet opened: the Assistant action's dot (ManagerRecord.Unread, review finding).
                    Wake(current, message, current with { Since = scheduler.Now, Unread = true }, listed);
                    return true;
                }
                if (startingAny) return false;
                manager.SetAssistantWatch(own, after);
                startingAny = ownsStart = true;
                trace?.Invoke($"assistant {ProjectName}: starting the day's conversation for a wake");
                Deliver(message, null, writtenAtSend: true, WakeReason.ManagerWake, () =>
                {
                    startingAny = ownsStart = false;
                    // Woken and not yet opened: the Assistant action's dot (ManagerRecord.Unread).
                    if (Record is { } started && started.Day == today()) Store(started with { Unread = true });
                });
                return true;
            default:
                return false;
        }
    }

    // One assistant start at a time across every project (AssistantTick). Every instance runs on the UI thread.
    // `ownsStart`: this instance holds it, so a Dispose mid-start (its project removed) gives it back (review finding).
    static bool startingAny;
    bool ownsStart;

    // The pending permission questions by task (PermissionDesk, from the app); none in tests.
    readonly Func<IReadOnlyCollection<Guid>> permissionTasks;

    // The inspector's findings for the stall wakes, worked out at most once per StallEvery (they read the whole board and
    // the watch), then routed to this project.
    IReadOnlyList<Finding> stallFindings = [];
    DateTimeOffset stallAt = DateTimeOffset.MinValue;

    /// <summary>How often an assistant works out the inspector's findings for its stall wakes.</summary>
    public static readonly TimeSpan StallEvery = TimeSpan.FromMinutes(5);

    IReadOnlyList<Finding> StallFindings(IReadOnlyCollection<ClaudeAgent> listed, TaskProject mine)
    {
        if (scheduler.Now - stallAt >= StallEvery)
        {
            stallFindings = Findings(listed);
            stallAt = scheduler.Now;
        }
        return tasks is null ? [] : TaskInspection.Route(stallFindings, tasks.Board, mine);
    }

    // The findings that are this assistant's (TaskInspection.Route); all of them for the single manager.
    IReadOnlyList<Finding> Routed(IReadOnlyList<Finding> findings) =>
        project is { } id && tasks is not null && manager.State.Projects.FirstOrDefault(p => p.Id == id) is { } mine
            ? TaskInspection.Route(findings, tasks.Board, mine)
            : findings;

    // AN INBOX NOBODY CLAIMS (Deskbar task 348947a6; the measurement and the rule are in Core's InboxPickup.Watch). On
    // 2026-12-15 the manager's turn ended on "Autocompact is thrashing", which runs no Stop hook, so no new waiter. The old
    // waiter's gen file stood and its Claude process ran on, so CommentInbox.Lapsed said the waiter was alive, and three
    // wakes and the user's own page message went into the inbox and stayed there for seven hours while the list read the
    // manager idle. The manager page showed the message sent and nothing after: "manager dead, again".
    //
    // So every tick looks: today's manager listed idle in the background, its inbox unread under the same waiter
    // generation for InboxPickup.Within, means the waiter is gone. Not within Within of Deskbar's own resume (its turn may
    // not show in the list yet), not while the manager's terminal window is open (the stop would close it under the
    // user), and not while a usage limit holds it (the resume would only hit the limit; its first turn after the reset
    // reads the inbox). Then RestartUnclaimed hands the inbox over by a stop and a resume, the way a lapsed waiter's
    // message goes (CommentWake.PlanFor's StopThenResume). True when it started that, so the tick does nothing else.
    bool RestartIfUnclaimed(ManagerRecord record, IReadOnlyCollection<ClaudeAgent> listed)
    {
        var id = record.SessionId;
        var row = listed.TryFirst(agent => agent.SessionId == id);
        var mayLook = record.Day == today()
            && scheduler.Now >= nextUnclaimedRestart
            && !(lastResume is { } resumed && scheduler.Now - resumed < InboxPickup.Within)
            && !OwnWindowOpen
            && !sessions.HeldByLimit(new TaskSession(id, folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None));
        unclaimed = mayLook
            ? InboxPickup.Watch(unclaimed, inbox!.Unread(id), WaiterOf(id), inbox.WrittenAt(id), row, scheduler.Now)
            : Maybe<InboxPickup.Sighting>.None;
        if (!InboxPickup.Overdue(unclaimed, scheduler.Now)) return false;
        var generation = unclaimed.Value.Generation;
        unclaimed = Maybe<InboxPickup.Sighting>.None;
        RestartUnclaimed(id, generation);
        return true;
    }

    // The waiter generation the look goes by, 0 for no waiter at all (Deskbar task a550456f). A message handed to a busy
    // manager waits for the waiter its Stop registers, and when that registration fails (the hook reached a stuck Deskbar, or
    // Deskbar refused it) there is no gen file, so a look that needed one never saw the stranded inbox. No waiter while the
    // manager is idle is as sure a sign that nobody will read it as a dead one.
    Maybe<long> WaiterOf(string id) => inbox!.Generation(id).GetValueOrDefault(0);

    // The first sighting of the manager's inbox unclaimed (RestartIfUnclaimed); touched only on `scheduler`.
    Maybe<InboxPickup.Sighting> unclaimed = Maybe<InboxPickup.Sighting>.None;

    // After a restart that did not go through, no other for this long (Deskbar task a550456f). The failed one put the words
    // back in the inbox with the waiter retired, which looks just like the stranded inbox it started from, so without the
    // pause a manager that `claude stop` cannot stop would be stopped again every half minute.
    static readonly TimeSpan UnclaimedRetry = TimeSpan.FromMinutes(10);
    DateTimeOffset nextUnclaimedRestart = DateTimeOffset.MinValue;

    // The restart itself, under `pending` like a wake, so a click or a page message meanwhile waits and runs after it
    // (Settled). As the hosting PC's own (HostedSessionActs.Unclaimed):
    //   * a fresh list first, and Missed asked again on it: the tick's list can be fifteen seconds old, and a turn the
    //     user started from the phone or the terminal since then reads the inbox at its own Stop;
    //   * the waiter retired BEFORE the take, so a waiter alive after all ends at its next look, and anything it already
    //     claimed is gone from the inbox, so the take finds nothing and nothing is stopped;
    //   * the words taken before the stop, so a stop is spent only on words that are there;
    //   * stopped for a resume (StopFirst, thenResumed) and resumed by the job with the words and RestartedForUnread
    //     (ResumedWith, RestoreChecks: Deskbar stopped it itself, so it waits longer for the list to let go). A resume that
    //     cannot happen leaves the words in the inbox again (Waits), so none is lost.
    void RestartUnclaimed(string id, long generation)
    {
        pending = waking = true;
        var issued = scheduler.Now;
        wakingUp.Disposable = OnScheduler(sessions.ListNow)
            .SelectMany(fresh =>
            {
                var row = fresh.IsSuccess ? fresh.Value.TryFirst(agent => agent.SessionId == id) : Maybe<ClaudeAgent>.None;
                if (!InboxPickup.Missed(inbox!.Unread(id), generation, WaiterOf(id), row))
                    return Observable.Return(Result.Failure("claimed or in a turn by the time the list was read again, so left alone"));
                trace?.Invoke($"manager: the inbox of {id} went unclaimed for {InboxPickup.Within.TotalSeconds:0} s while it was idle, so its waiter is gone; restarting it with the inbox");
                inbox.Retire(id);
                var words = inbox.Take(id);
                if (words.HasNoValue) return Observable.Return(Result.Failure("the inbox was empty once taken"));
                return StopFirst(row, "today's", thenResumed: true)
                    .SelectMany(_ => ResumedWith(id, WithRestartLine(words.Value), RestoreChecks));
            })
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .Subscribe(sent =>
            {
                pending = waking = false;
                // Words put back count as a success of ResumedWith (Waits), so the inbox itself says whether they went out.
                var handedOver = sent.IsSuccess && !inbox!.Unread(id);
                nextUnclaimedRestart = handedOver ? DateTimeOffset.MinValue : scheduler.Now + UnclaimedRetry;
                // A cut-off turn picked up again: the keeper's reason, for the wake ledger.
                if (handedOver) recordWake(new WakeEntry(issued, id, Maybe<Guid>.None, WakeReason.KeeperResume));
                else trace?.Invoke($"manager: its unclaimed inbox was not handed over: {(sent.IsFailure ? sent.Error : "put back")}; next try in {UnclaimedRetry.TotalMinutes:0} min at the earliest");
                Settled();
            });
    }

    // The inbox's words with the line that says why the session was restarted, once: words a failed restart put back have it.
    static string WithRestartLine(string words) =>
        words.Contains(SessionBriefing.RestartedForUnread, StringComparison.Ordinal) ? words.TrimEnd() : words.TrimEnd() + "\n\n" + SessionBriefing.RestartedForUnread;

    // COMPACTING THE MANAGER ONCE IT HAS GONE COLD (task a9ca4329; why cold and not warm, and the arithmetic, are in Core's
    // ManagerCompaction). The steps, all under `pending` so nothing else resumes the manager meanwhile:
    //   1. ManagerCompaction.Plan on the tick's list; at most once per CompactCheckEvery.
    //   2. A fresh list (the tick's can be fifteen seconds old, and a phone message over remote control makes the manager
    //      busy without Deskbar knowing): busy, unreadable or gone from today's record, and nothing is done.
    //   3. Running (listed with a process, idle): `claude stop`, then wait until the list no longer shows it, since a run of
    //      claude against a session that is still listed starts a forked copy (probe notes). Still listed: no compaction,
    //      straight to step 6.
    //   4. Its comment waiter retired, as before every resume (ResumeRetiringWaiter): the compaction takes no turn, so no
    //      Stop starts a new one, and the next message takes the stop-and-resume road (CommentWake.PlanFor).
    //   5. `claude -p --resume <id> /compact --model sonnet` (ClaudeSessions.CompactNow).
    //   6. Running before: the briefing written and a BARE resume (ManagerSession.ResumeArguments), which takes no turn and
    //      costs nothing, so the session runs again with its saved options, remote control included (the phone).
    //      Whether the compaction worked or not: the manager was running and must run again. Only once the list no longer
    //      shows it (Restored), and the bare resume keeps the session's own model: the keeper's Sonnet compactions were
    //      followed by calls on the session's Opus or Fable (measured over every compacted transcript on 2026-11-29).
    void CompactIfCold(ManagerRecord record, IReadOnlyCollection<ClaudeAgent> listed)
    {
        if (scheduler.Now < nextCompactCheck) return;
        nextCompactCheck = scheduler.Now + CompactCheckEvery;
        var session = new TaskSession(record.SessionId, folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);
        var windowOpen = OwnWindowOpen;
        var planned = ManagerCompaction.Plan(record, sessions.TranscriptTail(session), listed, today(), scheduler.Now,
            windowOpen, sessions.HeldByLimit(session), lastResume, compactTried, sessions.CacheSince);
        if (planned.HasNoValue) return;
        var step = planned.Value;
        pending = compacting = true;
        trace?.Invoke($"manager: compacting {step.SessionId}, its last call {step.LastCall.Prompt} tokens at {step.LastCall.At:O}");
        compactingDown.Disposable = OnScheduler(sessions.ListNow)
            .SelectMany(fresh => fresh.IsFailure
                ? Observable.Return(Result.Failure($"the list could not be read: {fresh.Error}"))
                : Compacted(record, session, ManagerCompaction.KeyOf(step.SessionId, step.LastCall), fresh.Value))
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .Subscribe(done =>
            {
                done.TapError(e => trace?.Invoke($"manager: compaction not done: {e}"));
                pending = compacting = false;
                Settled();
            });
    }

    // Steps 2 to 6 above, on a fresh list. `key` (ManagerCompaction.KeyOf) is recorded as tried only once the compaction
    // itself runs (review of task a9ca4329): a pass that stopped earlier, on a busy row or a slow stop, has tried nothing,
    // so the next check may try again.
    //
    // `then` is step 6, given whether the manager was running before: by default the bare resume of a manager that ran
    // (Restored) and nothing for one that did not. A wake that found the manager cold (ColdWake, task dc345fc4) passes a
    // resume WITH its message instead, so the compaction and the wake's turn come from one stop and one resume.
    IObservable<Result> Compacted(ManagerRecord record, TaskSession session, string key, IReadOnlyList<ClaudeAgent> fresh,
        Func<bool, IObservable<Result>>? then = null)
    {
        var after = then ?? (wasRunning => wasRunning ? Restored(record.SessionId) : Observable.Return(Result.Success()));
        if (Record is not { } current || current.SessionId != record.SessionId)
            return Observable.Return(Result.Failure("another manager is today's now"));
        var row = fresh.TryFirst(agent => agent.SessionId == record.SessionId);
        // A manager waiting on a permission question lists as not busy, and a stop would throw the question away (task 1e8c8b98).
        if (row.HasValue && (row.Value.Busy || row.Value.WaitsOnPrompt || !row.Value.HasProcess))
            return Observable.Return(Result.Failure("it is busy, waits on a permission question, or is listed without a process"));
        var running = row.HasValue;
        // The compaction run and the resume after it reuse this id, so the stop waits first (thenResumed, task 07603ada).
        return StopFirst(row, thenResumed: true)
            .SelectMany(_ => running ? Gone(record.SessionId, ResumeChecks) : Observable.Return(true))
            .SelectMany(gone => !gone
                // A stop slower than the checks (review of task a9ca4329): no compaction, since a run of claude against a
                // listed session forks it, but the manager was stopped and must come back, so Restored still runs; it waits
                // longer for the list to let go, and resumes only then.
                ? Observable.Return(Unit.Default)
                    .Do(_ => trace?.Invoke($"manager: {record.SessionId} still listed after its stop, not compacted"))
                    .SelectMany(_ => after(true))
                : Observable.Defer(() =>
                    {
                        compactTried = key;
                        inbox?.Retire(record.SessionId);
                        return OnScheduler(() => sessions.CompactNow(session));
                    })
                    .Do(compacted => trace?.Invoke(compacted.Match(
                        sizes => sizes.Match(
                            s => $"manager: compacted {record.SessionId}, {s.Before} to {s.After} tokens",
                            () => $"manager: compaction of {record.SessionId} wrote no boundary"),
                        error => $"manager: compaction of {record.SessionId} failed: {error}")))
                    // The compaction's own outcome is kept beside the restore's (task 3cd6deba): the page's Compact button
                    // tells the user when it failed, where the cold compaction only traced it.
                    .SelectMany(compacted => after(running)
                        .Select(restored => Result.Combine(
                            compacted.IsSuccess ? Result.Success() : Result.Failure($"the compaction failed: {compacted.Error}"), restored))));
    }

    // --- the page's Compact and Clear buttons (task 3cd6deba) --------------------------------------------------------
    //
    // THE OWNER: "add the clear and compact buttons to the sessions, including the manager". The manager's page has the
    // two buttons a task's session line has (ClaudeTaskActions.CompactSession and ClearSession), done the manager's way:
    //
    //   Compact  today's manager compacted NOW, whatever its size or cache: the cold compaction's own steps (Compacted:
    //            a fresh list, stop if it runs, waiter retired, `claude -p --resume <id> /compact --model sonnet`, a bare
    //            resume once the list lets go), without its rule (ManagerCompaction.Plan), since the user asked. Refused
    //            while the manager is in a turn (Compacted refuses a busy row), and when no manager runs today.
    //   Clear    a NEW manager for today in place of the old one: every manager session listed in its folder stopped
    //            (busy or not: with no Stop button on the manager, Clear is also the way out of a runaway turn), the old
    //            one's waiter retired, and the start the first click of a day makes (Started), whose first turn reads the
    //            board afresh. Today's page messages are NOT carried onto the new record, unlike a start that replaces a
    //            lost transcript: a cleared manager starts with an empty chat, as /clear leaves an empty screen.
    //
    // Both hold `pending` like a wake, so a click, a wake or a page message that comes meanwhile waits and runs after
    // (Settled). A failure is told as the manager's other failures are (Failed: a message, since it has no thread).

    /// <summary>The manager page's Compact (see above). Answers at once; a failure later is told.</summary>
    public Result Compact()
    {
        if (!manager.State.ClaudeTasksInEffect) return Result.Failure(ClaudeTaskActions.FeatureOff);
        if (pending) return Result.Failure(ManagerOccupied);
        if (Record is not { } record || record.Day != today()) return Result.Failure("No manager runs today, so there is nothing to compact.");
        var session = new TaskSession(record.SessionId, folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);
        if (!sessions.TranscriptExists(session)) return Result.Failure("Today's manager has no conversation left to compact.");
        // The stop would close its terminal window and nothing opens it again (review of this change); the cold compaction
        // leaves an open window alone for the same reason (ManagerCompaction.Plan).
        if (OwnWindowOpen)
            return Result.Failure("The manager's window is open, and compacting would close it: close the window first, or type /compact in it.");
        // The cold compaction's "tried" key for this last call, so its own check does not compact the same call again.
        var key = ResumeCompaction.LastCall(sessions.TranscriptTail(session))
            .Map(call => ManagerCompaction.KeyOf(record.SessionId, call))
            .GetValueOrDefault($"{record.SessionId}@button");
        pending = compacting = true;
        trace?.Invoke($"manager: compacting {record.SessionId}, the page's Compact button");
        compactingDown.Disposable = OnScheduler(sessions.ListNow)
            .SelectMany(fresh => fresh.IsFailure
                ? Observable.Return(Result.Failure($"Claude Code's list of sessions could not be read: {fresh.Error}"))
                : Compacted(record, session, key, fresh.Value))
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .Subscribe(done =>
            {
                pending = compacting = false;
                done.TapError(e => actions.Tell($"Deskbar could not compact the manager: {e}."));
                Settled();
            });
        return Result.Success();
    }

    /// <summary>The manager page's Clear (see above). Answers at once; a failure later is told.</summary>
    public Result Clear() => ClearWith(Maybe<string>.None, _ => true);

    // The error entry ClearIfFull last cleared the manager for (task c4e6d782), so the same entry is not cleared twice.
    DateTimeOffset? fullClearedFor;

    // After a full-context clear failed, when it may be tried again (FullClearRetry later).
    DateTimeOffset nextFullClearTry = DateTimeOffset.MinValue;

    // Tick's full-context check (see there): true when a clear started, so the tick does nothing else.
    bool ClearIfFull(ManagerRecord record)
    {
        if (record.Day != today()) return false;
        var session = new TaskSession(record.SessionId, folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);
        if (sessions.LastTurnError(session) is not { HasValue: true, Value: { Kind: TurnErrorKind.ContextFull, At.HasValue: true } error }) return false;
        if (fullClearedFor == error.At.Value) return false;
        if (OwnWindowOpen) return false;
        if (scheduler.Now < nextFullClearTry) return false;
        // As for a task's session: the list may still read it busy right after the turn died.
        if (scheduler.Now - error.At.Value < TurnErrorKinds.RetryAfter) return false;
        fullClearedFor = error.At.Value;
        trace?.Invoke($"manager: {record.SessionId} stopped on a full context ({error.Code}/{error.ApiError}) at {error.At.Value:O}, cleared into a fresh manager");
        // A failure is traced, and the same entry is tried again after FullClearRetry rather than never (review).
        void Retry(string why)
        {
            trace?.Invoke($"manager: the full-context clear did not run: {why}");
            fullClearedFor = null;
            nextFullClearTry = scheduler.Now + FullClearRetry;
        }
        // On the clear's fresh list the manager must still be idle: a page message that started a turn in between is not
        // stopped (review). Its turn then ends on a new entry, error or not, which this check reads afresh.
        bool StillIdle(IReadOnlyCollection<ClaudeAgent> list) =>
            !list.Any(agent => agent.SessionId == record.SessionId && (agent.Busy || agent.WaitsOnPrompt));
        var started = ClearWith(Maybe<string>.None, StillIdle, Retry);
        started.TapError(Retry);
        return started.IsSuccess;
    }

    // The page's Clear, or the timed sweep's (task 636e2394, SweepIfDue): `sweep` is the sweep's message, the cleared
    // conversation's first turn in place of the plain overview. A sweep nobody clicked for fails quietly, into the trace:
    // a dialog out of nowhere every few hours would be worse than a sweep that waits for the next tick.
    // `stillDue` is asked again on the fresh list the clear reads anyway: for the sweep, the manager may have turned busy
    // (a phone message) since the tick's list, and clearing would stop that turn.
    // `quiet` (task c4e6d782, ClearIfFull): a clear nobody clicked that is not the sweep; its failure goes there instead of
    // a dialog, for the same reason as the sweep's.
    Result ClearWith(Maybe<string> sweep, Func<IReadOnlyCollection<ClaudeAgent>, bool> stillDue, Action<string>? quiet = null)
    {
        if (!manager.State.ClaudeTasksInEffect) return Result.Failure(ClaudeTaskActions.FeatureOff);
        if (pending) return Result.Failure(ManagerOccupied);
        pending = clearing = true;
        var day = today();
        var old = Record?.SessionId;
        var oldBegan = Record is { } current ? current.Began ?? current.Since : null;
        trace?.Invoke($"manager: clearing {old ?? "(none)"}, {(sweep.HasValue ? "the timed sweep" : "the page's Clear button")}");
        clearingDown.Disposable = OnScheduler(sessions.ListNow)
            .SelectMany(listed => listed.Match(
                list => !stillDue(list) ? Observable.Return(Result.Failure("a fresh list shows the manager busy, or the user in a conversation with it")) : Cleared(list.Where(agent => agent.SessionId == old || ManagerSession.IsManager(agent.Folder, folder, longPath)).ToList(), old, day,
                    // The job to clear in place of a new start (task b0a3537d), when the record's flags are today's and it is still listed.
                    Maybe.From(Record).Bind(record => ManagerSession.Reusable(record, list,
                            agent => ManagerSession.IsManager(agent.Folder, folder, longPath), StartFlagsNow)
                        .Map(row => new ManagerStep.Reuse(record.JobId, row.SessionId, Maybe<ClaudeAgent>.None, record.StartedWith!))),
                    sweep),
                error => Observable.Return(Result.Failure($"Claude Code's list of sessions could not be read, so the manager was not cleared:\n\n{error}"))))
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .Subscribe(done =>
            {
                pending = clearing = false;
                // A failed sweep may already have stored the cleared conversation's record (FirstTurn), whose fresh Began
                // would put the next try three hours off with the sweep's turn never taken. Its Began goes back, so the
                // sweep is due again after SweepRetry; the conversation it clears then is empty, so nothing is lost.
                if (sweep.HasValue) done.TapError(e =>
                {
                    trace?.Invoke($"manager: the timed sweep did not run: {e}");
                    if (Record is { } after && after.SessionId != old && after.Day == day)
                        Store(after with { Began = oldBegan });
                });
                else if (quiet is not null) done.TapError(quiet);
                else done.TapError(Failed);
                Settled();
            });
        return Result.Success();
    }

    // Clear's steps on a fresh list: the listed managers (`olds`) stopped, then every one of them gone from a fresh list
    // before the new one starts (review of this change). StopFirst only traces a stop that failed, and an old manager left
    // running would never be stopped by anything once the record points at the new one, so the Clear fails instead. With
    // none listed, the new one starts at once.
    // THE JOB CLEARED IN PLACE (task b0a3537d): with `reuse`, the new manager is the same job resumed with /clear (Reused),
    // so the phone app keeps its one entry; the olds are already stopped, so it stops nothing itself. Without it (flags
    // changed, the job gone, a record from before this), a new start as before.
    // `sweep`: the timed sweep's message (task 636e2394), the first turn of the cleared conversation, recorded in the wake
    // ledger as the sweep and not as the user's start.
    IObservable<Result> Cleared(IReadOnlyList<ClaudeAgent> olds, string? old, DateOnly day, Maybe<ManagerStep.Reuse> reuse,
        Maybe<string> sweep) =>
        // Reused, the same job is resumed with /clear next, so its stop waits first (thenResumed, task 07603ada).
        olds.Select(agent => StopFirst(Maybe.From(agent), "today's", thenResumed: reuse.HasValue))
            .Concat()
            .DefaultIfEmpty(Unit.Default)
            .LastAsync()
            .SelectMany(_ => olds.Select(agent => Gone(agent.SessionId, RestoreChecks)).Concat().All(gone => gone))
            .SelectMany(allGone => !allGone
                ? Observable.Return(Result.Failure("The old manager is still running after its stop, so no new one was started. Try again in a moment."))
                // The new manager runs the overview as its first turn: recorded in the wake ledger as the click's start is.
                : Issued(sweep.HasValue ? WakeReason.ManagerSweep : WakeReason.UserStart, () => Observable.Defer(() =>
                    {
                        if (old is not null) inbox?.Retire(old);
                        var first = sweep.GetValueOrDefault();
                        // The sweep only ever clears the one job: a new start would be a new entry in the phone app,
                        // which the user asked never to pile up (task b0a3537d). No job to reuse (its flags changed, say),
                        // no sweep; the next click starts a new manager as it always did.
                        if (sweep.HasValue && reuse.HasNoValue)
                            return Observable.Return(Result.Failure<ClaudeAgent>("there is no manager job to clear (its flags changed or it is gone)"));
                        return reuse.HasValue ? Reused(reuse.Value, day, first, carry: sweep.HasValue) : Started(day, first, keepMessages: false);
                    }))
                    .Select(found => found.IsSuccess ? Result.Success() : Result.Failure(found.Error)));

    /// <summary>The refusal of Compact and Clear while a click, a wake, a message or a compaction holds the manager.</summary>
    internal const string ManagerOccupied = "The manager is busy with another step right now (a wake, a message or a compaction). Try again in a moment.";

    // The manager running again after its compaction (step 6): a bare resume, no turn.
    //
    // ONLY ONCE A FRESH LIST SAYS IT IS GONE (review of task a9ca4329), for the reason ResumedWith gives: the `-p` run of the
    // compaction, or a stop that took its time, can leave the session listed for a moment, and a resume then starts a forked
    // copy. RestoreChecks is longer than ResumeChecks because nobody waits on this one and giving up leaves the manager
    // stopped (the phone loses it until the next wake or click resumes it).
    IObservable<Result> Restored(string sessionId) =>
        Gone(sessionId, RestoreChecks)
            .SelectMany(gone => gone
                ? Observable.Defer(() =>
                    {
                        WriteBriefing().TapError(e => trace?.Invoke($"manager: {e}"));
                        return OnScheduler(() => ResumeRetiringWaiter(sessionId, ManagerSession.ResumeArguments(JobOf(sessionId))));
                    })
                    .Select(found => found.IsSuccess ? Result.Success() : Result.Failure($"not running again after its compaction: {found.Error}"))
                : Observable.Return(Result.Failure("still listed after its compaction, so not resumed (a resume would fork it)")));

    /// <summary>How many fresh reads of the list, ResumePause apart, the restore after a compaction makes before it resumes.</summary>
    public const int RestoreChecks = 30;

    // The wake delivered by the comment roads (CommentWake.PlanFor over the manager's one session), then the record stored.
    void Wake(ManagerRecord record, string message, ManagerRecord after, IReadOnlyCollection<ClaudeAgent> listed,
        WakeReason reason = WakeReason.ManagerWake)
    {
        pending = waking = true;
        // For the wake ledger (Woken): when the wake was issued.
        var issued = scheduler.Now;
        var session = new TaskSession(record.SessionId, folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None);
        // A5 of the limit-resume fix: a manager stopped on a usage limit that has not reset gets the wake in its inbox, not
        // a resume that only hits the limit again; its first turn after the reset reads it there.
        // ManagerSession.Road: a wake reaching a manager still starting (no transcript yet) waits in its inbox (task 302a3760).
        var road = ManagerSession.Road(session, listed.ToList(), sessions.TranscriptExists, inbox!.Lapsed, sessions.HeldByLimit);
        // A manager gone cold with a big conversation is compacted before the wake reaches it (ColdWake, task dc345fc4).
        // Judged first on the tick's list, so a warm or small manager (nearly every wake) takes its road at once, as before.
        var cold = ColdStep(record, session, listed);
        trace?.Invoke(cold.HasValue
            ? $"manager: waking {record.SessionId}, gone cold at {cold.Value.LastCall.Prompt} tokens, so compacted first and resumed with the wake"
            : $"manager: waking {record.SessionId} by {road.GetType().Name}");
        wakingUp.Disposable = (cold.HasValue ? ColdWake(record, session, message) : ByRoad(record, message, road, listed))
            .Catch((Exception e) => Observable.Return(Result.Failure(e.Message)))
            .Subscribe(sent =>
            {
                if (sent.IsSuccess) recordWake(new WakeEntry(issued, record.SessionId, Maybe<Guid>.None, reason));
                Woken(record, after, sent);
            });
    }

    // The wake delivered by the road CommentWake.PlanFor chose (Wake), with no compaction.
    IObservable<Result> ByRoad(ManagerRecord record, string message, WakePlan road, IReadOnlyCollection<ClaudeAgent> listed) =>
        road switch
            {
                // Kept to the inbox while the manager is not running (held by the usage limit): its orphaned waiter is
                // retired first, so the wake waits for the manager's next turn instead of being claimed by nobody.
                WakePlan.Inbox when !listed.Any(agent => agent.SessionId == record.SessionId && agent.HasProcess) =>
                    Observable.Return(Result.Success().Tap(() => inbox!.Retire(record.SessionId)).Bind(() => inbox!.Deliver(record.SessionId, message))),
                WakePlan.Inbox => Observable.Return(inbox!.Deliver(record.SessionId, message)),
                WakePlan.Resume => ResumedWith(record.SessionId, message),
                WakePlan.StopThenResume => StopFirst(listed.TryFirst(a => a.SessionId == record.SessionId), thenResumed: true)
                    .SelectMany(_ => ResumedWith(record.SessionId, message)),
                WakePlan.Nothing nothing => Observable.Return(Result.Failure(nothing.Why)),
                _ => Observable.Return(Result.Failure($"Unknown wake road {road}")),
            };

    // A WAKE THAT FINDS THE MANAGER COLD IS COMPACTED FIRST (task dc345fc4). Measured on 2026-11-29: the manager's last call
    // was at 19:53; from 20:27 an event wake waited on the usage pace, and while a wake is planned, held or not, Tick never
    // reaches its quiet branch, so CompactIfCold did not run when the cache expired at 20:53. At 21:20 the pace let the wake
    // go, the waiter handed it over 86 minutes after the last call, and the manager reloaded 131K on Fable at the 1-hour
    // write price. The waiter road cannot compact, and the resume road had no compaction for the manager either; a task's
    // session already gets this (CommentWaker's compactFirst, task 9368d342).
    //
    // So a wake asks ManagerCompaction.Plan, the cold compaction's own rule, on the tick's list (ColdStep). When it says
    // compact, ColdWake reads the list fresh and asks again (the tick's list can be fifteen seconds old); still cold, the
    // cold compaction's steps run (Compacted: stop, waiter retired, Sonnet compaction) and step 6 resumes the manager WITH
    // the wake instead of bare. The compaction failing, or a stop slower than the checks, still resumes with the wake: the
    // manager was stopped and the wake must reach it. On the fresh list no longer cold (busy now, a turn begun, its window
    // opened), the wake takes the road that list gives, as any wake does. The rule's own guards hold here too: never while
    // the terminal window is open (the stop would close it), never under a usage limit, never twice for one last call.
    Maybe<ManagerCompactionStep> ColdStep(ManagerRecord record, TaskSession session, IReadOnlyCollection<ClaudeAgent> listed) =>
        ManagerCompaction.Plan(record, sessions.TranscriptTail(session), listed, today(), scheduler.Now,
            OwnWindowOpen, sessions.HeldByLimit(session),
            lastResume, compactTried, sessions.CacheSince);

    // The cold wake on a fresh list (see above). Runs under the wake's `pending`, so nothing else resumes the manager meanwhile.
    IObservable<Result> ColdWake(ManagerRecord record, TaskSession session, string message) =>
        OnScheduler(sessions.ListNow).SelectMany(fresh =>
        {
            if (fresh.IsFailure) return Observable.Return(Waits(record.SessionId, message, $"the list could not be read: {fresh.Error}"));
            var list = fresh.Value;
            var step = ColdStep(record, session, list);
            if (step.HasNoValue)
            {
                trace?.Invoke($"manager: {record.SessionId} no longer to compact on a fresh list, the wake goes as it is");
                return ByRoad(record, message,
                    ManagerSession.Road(session, list.ToList(), sessions.TranscriptExists, inbox!.Lapsed, sessions.HeldByLimit), list);
            }
            // The wake's outcome is the resume's, not the compaction's: a failed compaction still resumed with the wake, so
            // it was delivered (Compacted traces the compaction's failure). Never reached, the wake was not delivered.
            // RestoreChecks, not ResumeChecks: Deskbar stopped this manager itself, so it waits longer for the list to let go
            // before the resume that brings it back with the wake (Restored's reason).
            var delivered = Result.Failure("the compaction stopped before the manager was resumed with the wake");
            return Compacted(record, session, ManagerCompaction.KeyOf(step.Value.SessionId, step.Value.LastCall), list,
                    _ => ResumedWith(record.SessionId, message, RestoreChecks).Do(resumed => delivered = resumed))
                .Select(done => done.IsSuccess ? done : delivered.TapError(_ => trace?.Invoke($"manager: cold wake: {done.Error}")));
        });

    // A bare resume with the message (the one form that keeps the manager's saved options, step 1 probes). The briefing is
    // written again first, as before any resume. A resume that did not happen leaves the message in the inbox instead.
    //
    // ONLY ONCE A FRESH LIST SAYS IT IS GONE (post-merge review of #557): resuming a session that is still listed starts a
    // forked COPY, a second Fable manager nobody recorded. The list Tick was given can be stale (a click may have resumed
    // the manager after that poll was read), and right after `claude stop` the session stays listed for about a second
    // (measured, probe notes "dontAsk probes"). So the list is read again here, and while the manager is on it the read
    // is repeated, ResumeChecks times ResumePause apart; still listed after that, the message waits in the inbox, where
    // its next turn's waiter finds it.
    IObservable<Result> ResumedWith(string sessionId, string message, int checks = ResumeChecks) =>
        Gone(sessionId, checks)
            .SelectMany(gone => gone
                ? Observable.Defer(() =>
                    {
                        WriteBriefing().TapError(e => trace?.Invoke($"manager: {e}"));
                        // By the job's id (JobOf, task b0a3537d): after a /clear the conversation's own id would start a job without the manager's flags.
                        return OnScheduler(() => ResumeRetiringWaiter(sessionId, [.. ManagerSession.ResumeArguments(JobOf(sessionId)), "--", message]));
                    })
                    .Select(found => found.IsSuccess ? Result.Success() : Waits(sessionId, message, found.Error))
                : Observable.Return(Waits(sessionId, message, "it is still listed as running")));

    // EVERY RESUME OF THE MANAGER RETIRES ITS COMMENT WAITER FIRST (task fdfa49d9), as a task session's resume has done
    // since task daeaa26c (ClaudeSessions.WakeNow, retireWaiter). The waiter a Stop hook started outlives the Claude
    // process that started it, and its generation stays in the gen file, so after a resume Deskbar still counted it as
    // alive (CommentInbox.Lapsed false) and sent the next page message into the inbox, where the orphan claimed it and
    // printed it to nobody. Measured on 2026-11-28: the Manager button resumed the manager at 11:27 (briefing rewritten,
    // SessionStart with the same id, no turn), the 11:01 waiter claimed "are all sessions awake?" at 11:30 and left it
    // behind as <id>.md.<its generation>, and the manager never saw it; the message after it waited for the next Stop.
    // Retired, the session counts as having no waiter until its first turn's Stop registers one, so a message sent in
    // that gap takes the road for a lapsed waiter (CommentWake.PlanFor) instead of an orphan's inbox. Every resume here
    // carries a prompt (a wake's or a page message's text, or ManagerSession.ResumedMessage on a click), so that first
    // turn comes at once and the gap lasts only as long as it. Without an inbox (a rig without wakes) there is no waiter.
    Task<Result<ClaudeAgent>> ResumeRetiringWaiter(string sessionId, IReadOnlyList<string> arguments)
    {
        inbox?.Retire(sessionId);
        // For the cold compaction's grace (ManagerCompaction.Grace): the turn this resume starts may not be in the poll yet.
        lastResume = scheduler.Now;
        return sessions.RunAndFind(arguments, folder, sessionId);
    }

    /// <summary>How many fresh reads of the list a wake makes, ResumePause apart, before it resumes the manager.</summary>
    public const int ResumeChecks = 5;

    public static readonly TimeSpan ResumePause = TimeSpan.FromSeconds(1);

    // Whether a fresh `claude agents --json` no longer lists the session, read up to `checks` times. A list that cannot be
    // read is "cannot tell", which never resumes. A row listed with no process counts as gone (task 7e59e27c): it runs
    // nothing, so a resume of it starts no copy, and a wake parked for it would wait for a turn that never comes.
    IObservable<bool> Gone(string sessionId, int checks, string? jobShort = null)
    {
        // THE JOB, NOT ONLY THE CONVERSATION (review of task b0a3537d). Every resume goes by the job's id (JobOf), so the
        // check before it must see the job running under ANY conversation: after a /clear typed in the manager's terminal
        // or sent from the phone, the record's conversation no longer runs while the job does, and a resume then would
        // fork a copy. `jobShort` names the job when the caller knows it; otherwise it is today's record's job for this
        // conversation, or the conversation's own short id (a job never cleared).
        var job = jobShort ?? ShortOf(JobOf(sessionId));
        return OnScheduler(sessions.ListNow).SelectMany(listed =>
            listed.IsFailure ? Observable.Return(false)
            : !ClaudeAgents.Runs(listed.Value, sessionId) && !listed.Value.Any(a => a.HasProcess && a.ShortId.GetValueOrDefault("") == job)
                ? Observable.Return(true)
            : checks > 1 ? Observable.Timer(ResumePause, scheduler).SelectMany(_ => Gone(sessionId, checks - 1, job))
            : Observable.Return(false));
    }

    // The wake left in the inbox when it could not be resumed with it. A page message waiting there reaches the manager
    // through the waiter too, so it carries the echo request (ManagerSession.ByWaiter, task fa99f981); a wake stays as it is.
    Result Waits(string sessionId, string message, string why) =>
        inbox!.Deliver(sessionId, ManagerSession.ByWaiter(message)).Tap(() => trace?.Invoke($"manager: not resumed ({why}), the wake waits in its inbox"));

    // After a wake: the record stored onto the same session only (a click may have started another meanwhile). A wake
    // that could not be delivered still moves Since, or every tick would try again; it just sets no dot. Nor does it
    // count its tasks as nudged (task 6a87df67 review): the manager never saw them, so their next stop is a first one,
    // nudged again, not an AGAIN that lights the dot.
    void Woken(ManagerRecord record, ManagerRecord after, Result sent)
    {
        pending = waking = false;
        sent.TapError(e => trace?.Invoke($"manager: wake not delivered: {e}"));
        if (Record is { } current && current.SessionId == record.SessionId && current.Day == record.Day)
            Store(current with
            {
                Since = after.Since,
                Unread = current.Unread || (sent.IsSuccess && after.Unread),
                HandedBack = sent.IsSuccess ? after.HandedBack : current.HandedBack,
                // The relay's mark (task 7290502b) moves like Since, delivered or not: a failed resume leaves the message
                // in the inbox for the next waiter, and retrying on every 15 second tick would only loop on the failure.
                RelayedThrough = after.RelayedThrough,
                RelayedQuestions = after.RelayedQuestions,
            });
        // A click that came during the wake, then any page message that waited on it (task 6c4c067f).
        Settled();
    }

    // An untrusted folder gets the trust offer (ClaudeTaskActions.OfferTrust); anything else is told as it is.
    void Failed(string error)
    {
        trace?.Invoke($"manager: not opened: {error}");
        if (error.Contains("not trusted", StringComparison.OrdinalIgnoreCase)) actions.OfferTrust(folder, error);
        else actions.Tell($"Deskbar could not open the manager session:\n\n{error}");
    }

    // The manager's transcript, looked for as the keeper looks for a task's (worktree project folders included).
    bool TranscriptExists(string sessionId) =>
        sessions.TranscriptExists(new TaskSession(sessionId, folder, DateTimeOffset.MinValue, Maybe<DateTimeOffset>.None));

    // A background session's short id is the first eight characters of its id when the list does not give it (measured).
    static string ShortIdOf(ClaudeAgent agent) =>
        agent.ShortId.GetValueOrDefault(agent.SessionId[..Math.Min(8, agent.SessionId.Length)]);

    // A ClaudeSessions call, started when subscribed and answered on `scheduler`. The scheduler is given to ToObservable,
    // so the answer is handed on as the task completes rather than from a thread-pool continuation.
    IObservable<T> OnScheduler<T>(Func<Task<T>> call) => Observable.Defer(() => call().ToObservable(scheduler));

    public void Dispose()
    {
        if (ownsStart) startingAny = ownsStart = false;
        sending.Dispose();
        compactingDown.Dispose();
        clearingDown.Dispose();
        ticks.Dispose();
        opening.Dispose();
        wakingUp.Dispose();
    }
}
